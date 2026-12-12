// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{

    /// <summary>Waits for the previous give-back task before taking or releasing the card.</summary>
    void WaitForWifiReconnect(string why)
    {
        Task? task;
        lock (_lock) task = _wifiReconnect?.Completion;
        if (task is null || task.IsCompleted) return;
        Say($"Wi-Fi: waiting for the previous reconnect before {why}");
        try
        {
            if (!task.Wait(TimeSpan.FromSeconds(20)))
                Say("Wi-Fi: the previous reconnect is still running after 20 s; continuing with the card");
        }
        catch (AggregateException e)
        {
            Say("Wi-Fi: the previous reconnect failed: " + e.GetBaseException().Message);
        }
    }

    /// <summary>One launch at a time: the watchdog, a wake, a mode change and a channel move
    /// used to start radios concurrently and kill each other's (hardware, 2026-11-17).</summary>
    readonly SemaphoreSlim _launchGate = new(1, 1);

    void Launch(int channel, int epoch, string why)
    {
        _launchGate.Wait();
        try
        {
            if (epoch != Volatile.Read(ref _wifiEpoch)) return;
            Say($"starting: {why}");
            LaunchLocked(channel, epoch);
        }
        finally
        {
            bool completed;
            lock (_lock)
            {
                completed = _queuedStart == epoch;
                if (completed) _queuedStart = -1;
            }
            _launchGate.Release();
            if (completed) Publish();
        }
    }

    bool LaunchLocked(int requestedChannel, int epoch, Func<Action?>? prepareChannelMove = null)
    {
        if (!_wanted || epoch != Volatile.Read(ref _wifiEpoch)) return false;
        WaitForWifiReconnect("taking the card");
        int channel, gen, moveGeneration;
        Action? commitChannelMove = null;
        lock (_lock)
        {
            if (!_wanted || epoch != _wifiEpoch) return false;
            // Recheck the automatic move under the launch gate, before teardown.
            if (prepareChannelMove is not null && (_stationRetained || _stationModeEpoch == _wifiEpoch ||
                (commitChannelMove = prepareChannelMove()) is null)) return false;
            moveGeneration = _moveGen;
            channel = Chip.ChannelFor(
                _cfg.PinChannel != 0 ? _cfg.PinChannel : requestedChannel, _cfg.Country);
            State = RadioState.Starting; _channel = channel; _detail = "";
            _stationRetained = _awdlAttached = false;
            _earlyFirmwareError = false;
            // A scan the old radio never finished must not block auto-connect forever (Codex review #29).
            _scanBusy = false;
            _wantBootScan = false;
            _mtkBackgroundScanSsid = null;
            _channelOpen = false;
            _hiddenProbed.Clear();
            gen = ++_launchGen;
            _runningStation = null;
            _runningStationConnected = false;
            _stationRecorded = false;
            _stationVersion++;
            _scanPending = [];
        }
        Publish();
        try
        {
            if (!KillDaemons() && Chip.Traits.FinishScanBeforeStop)
            {
                // A relaunch after a failed MT792x reset can leave the radio
                // hearing nothing. Let Windows recover the card first.
                if (epoch == Volatile.Read(ref _wifiEpoch))
                    Stop("MT792x radio shutdown failed", giveBack: true, background: true, resetCard: true);
                return false;
            }
            lock (_lock) _radioScanning = false;
            string? staConf = null;
            Guid? stationTapId = null;
            Wlan.Network? stationNet = null;
            if (EffectiveMode() == NetMode.Concurrent)
            {
                var why = "";
                var card = Card.Find();
                var cardFree = card is not null && !Card.TakenByProxy(card);
                var nativeInterface = cardFree ? card?.NetworkInterfaceId : null;
                if (nativeInterface is Guid profileInterface)
                {
                    try
                    {
                        var imported = _known.ImportFromWindows(profileInterface);
                        if (imported > 0) Say($"Wi-Fi: imported {imported} saved network(s) from Windows");
                    }
                    catch (Exception e) { Say("Wi-Fi: could not read Windows' saved networks: " + e.Message); }
                }
                if (card is not null && nativeInterface is Guid id && TapMac.WindowsWifiMac(id) is { } windowsMac)
                {
                    lock (_lock)
                        if (_cfg.WindowsMac != windowsMac || _cfg.WindowsMacCard != card.InstanceId)
                        {
                            _cfg.WindowsMac = windowsMac;
                            _cfg.WindowsMacCard = card.InstanceId;
                            _cfg.Save();
                        }
                }
                // The user's choice wins over what Windows was connected to.
                var fresh = nativeInterface.HasValue && !_userChose && !_userOff
                    ? Wlan.Current(out why, interfaceId: nativeInterface) : null;
                // Not beside a wired connection: that left two default routes (issue #1).
                var wired = fresh is null && _net is null && !_userChose && Wlan.WiredUp();
                string? knownBad = null;
                lock (_lock)
                    if (fresh is not null && _cfg.UnsupportedNetworks.TryGetValue(fresh.Ssid, out var bad))
                    {
                        if (DateTime.UtcNow - bad.SeenUtc < UnsupportedMemory) knownBad = bad.Reason;
                        else { _cfg.UnsupportedNetworks.Remove(fresh.Ssid); _cfg.Save(); }
                    }
                if (knownBad is not null)
                {
                    Say($"Wi-Fi: \"{fresh!.Ssid}\" cannot be joined beside AirDrop ({knownBad}); Windows keeps the card and AirDrop runs on demand");
                    lock (_lock) { _fallbackReason = knownBad; _wanted = false; State = RadioState.Off; }
                    Publish();
                    return false;
                }
                if (wired) Say("Wi-Fi: a wired connection is up; not joining a saved network on its own");
                // If Windows is already in the middle of connecting at boot, wait briefly
                // instead of cutting it off; never call WlanConnect across saved profiles
                // (blocked cold start for 6 minutes with 23 profiles, #4).
                if (nativeInterface.HasValue && !wired && !_userChose && !_userOff && fresh is null && _net is null && Wlan.IsConnecting(nativeInterface))
                {
                    var end = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                    while (DateTime.UtcNow < end && _wanted && fresh is null)
                    {
                        Thread.Sleep(250);
                        fresh = Wlan.Current(out why, interfaceId: nativeInterface);
                        if (fresh is null && !Wlan.IsConnecting(nativeInterface)) break;
                    }
                }
                // Windows is on a network the station can never join (802.1X, WEP): taking the
                // card left the whole PC offline (#352).
                if (fresh is not null && Wlan.Unjoinable(fresh) is { } unjoinable)
                {
                    Say($"Wi-Fi: {why}; Windows keeps the card and AirDrop runs on demand");
                    lock (_lock) { _fallbackReason = unjoinable; _wanted = false; State = RadioState.Off; }
                    Publish();
                    return false;
                }
                if (fresh is not null)
                {
                    lock (_lock) { _net = fresh; _joinOrigin = JoinOrigin.Inherited; _pendingManualSuccess = null; }
                    _known.Remember(fresh.Ssid, fresh.Passphrase, fresh.PskHex, fresh.Open);
                    // A card whose station joins only 5 GHz (MT7902): Windows' 2.4 GHz access
                    // point is no use, so the radio looks for the network's 5 GHz one by name.
                    if (!_caps.StationOn24GHz && fresh.Channel <= 14)
                    {
                        Say($"Wi-Fi: Windows was on \"{fresh.Ssid}\" at 2.4 GHz; this card joins 5 GHz only, so nekodrop scans for its 5 GHz access point");
                        _net = null;
                        lock (_lock) { _pendingConnect = (fresh.Ssid, null, null, JoinOrigin.Inherited, false); _wantBootScan = true; }
                    }
                }
                var net = _userOff ? null : _net;
                lock (_lock) _staSsid = net?.Ssid ?? "";
                if (net is not null && (net.Open || net.Passphrase is not null || net.PskHex is not null))
                {
                    if (StationTap.Find(out var radioId) is { } tap && Guid.TryParse(tap.Id, out var tapId))
                    {
                        stationTapId = tapId;
                        string? staMac;
                        lock (_lock) staMac = TapMac.StationMac(_cfg, card?.InstanceId);
                        staConf = Wlan.WriteStaConfig(net, radioId, _cfg.DataPlaneAccel, _cfg.StationWifi6, staMac);
                        stationNet = net;
                        // Windows' static IPv4 setup, if the user set one, goes to the TAP too (#225).
                        WlanIpv4.ApplyToStation(Say, tapId);
                        Say($"Wi-Fi: joining \"{net.Ssid}\" ({net.Security}, channel {net.Channel}) beside AirDrop" +
                            (staMac is not null ? " (using Windows' Wi-Fi MAC address)" : ""));
                    }
                    else
                    {
                        const string error = "a dedicated TAP-Windows adapter was not found";
                        lock (_lock) { _wifi = "failed"; _wifiError = error; }
                        Say("Wi-Fi: " + error);
                    }
                }
                else if (net is null && !wired && !_userOff && !_userChose &&
                         why is "Wi-Fi is not connected" or "no WLAN interface" or "" &&
                         _known.All().Any(k => k.HasKey && k.AutoConnect))
                {
                    // Saved networks were imported into _known: start AirDrop at once and
                    // let the radio scan and join the strongest one in range (#4).
                    Say("Wi-Fi: Windows is not connected; AirDrop starts now and nekodrop will scan for a saved network");
                    lock (_lock) { _wifi = ""; _wantBootScan = true; }
                }
                else if (!string.IsNullOrEmpty(why))
                {
                    Say($"Wi-Fi: {why}; AirDrop runs without it");
                    var notConnected = why is "Wi-Fi is not connected" or "no WLAN interface" or "WLAN service unavailable";
                    lock (_lock) _wifi = notConnected ? "" : "unsupported: " + why;
                }
            }
            // Stop may have run meanwhile: never take the card or start a radio for it (Codex review #10).
            if (!_wanted || gen != Volatile.Read(ref _launchGen)) return false;
            lock (_lock) _vendorDriverReturned = false;
            TakeCard();
            if (!_wanted || gen != Volatile.Read(ref _launchGen)) return false;
            if (EffectiveMode() == NetMode.Concurrent) EnsureTapMac();
            if (ReleaseStationTap(keep: stationTapId) is { Length: > 0 } tapError)
                Say("Wi-Fi: could not release the previous TAP address: " + tapError);
            CardCatalog.RadioLaunch launch;
            Process radio;
            lock (_lock)
            {
                if (!_wanted || epoch != _wifiEpoch || gen != _launchGen ||
                    (commitChannelMove is not null && _moveGen != moveGeneration)) return false;
                channel = Chip.ChannelFor(
                    _cfg.PinChannel != 0 ? _cfg.PinChannel : requestedChannel, _cfg.Country);
                _channel = channel;
                _startedAt = DateTime.UtcNow;
                // The radio counts AWDL frames from 0 again; without this a restart
                // hid every frame until the old count was passed (#186).
                _rxAwdl = 0;
                _rxToUs = 0;
                _connectedAt = DateTime.MaxValue;
                launch = CardCatalog.BuildRadioLaunch(_profile, channel, _cfg.Country, staConf, true, _cfg.FastUnlock,
                    _cfg.CoexPlan, btCoexBalanced: true, highThroughput: _cfg.HighThroughput,
                    ax201SofChannel149Test20MHz: _cfg.Ax201SofChannel149Test20MHz ?? true);
                _runningStation = stationNet;
                if (stationTapId.HasValue && _cfg.StationTapId != stationTapId)
                {
                    _cfg.StationTapId = stationTapId;
                    _cfg.Save();
                }
                _runningJoinOrigin = ReferenceEquals(stationNet, _net) ? _joinOrigin : JoinOrigin.Inherited;
                _runningUserChose = _userChose;
                radio = _radio = Spawn(launch.ExePath ?? Path.Combine(_root, "radio", launch.ExeName), launch.Args, line => OnRadioLine(line, gen));
                if (channel == requestedChannel) commitChannelMove?.Invoke();
            }
            lock (_lock)
                if (_visiblePanels.Count != 0 && Chip.Traits.PanelHints) RadioCommand("panel-open");
            // A ready line, a process exit or a stop request wakes this launch immediately.
            void RadioExited(object? sender, EventArgs args) { lock (_lock) Monitor.PulseAll(_lock); }
            radio.Exited += RadioExited;
            try
            {
                radio.EnableRaisingEvents = true;
                var wait = Stopwatch.StartNew();
                lock (_lock)
                    while (_wanted && gen == _launchGen && State == RadioState.Starting && !radio.HasExited)
                    {
                        var left = TimeSpan.FromSeconds(10) - wait.Elapsed;
                        if (left <= TimeSpan.Zero) break;
                        Monitor.Wait(_lock, left);
                    }
            }
            finally { radio.Exited -= RadioExited; }
            if (!_wanted || gen != Volatile.Read(ref _launchGen)) return false;
            if (radio.HasExited) throw new InvalidOperationException("the radio exited during bring-up: " + _detail);
            _awdlHe80 = launch.AwdlHe80Override ?? _cfg.HighThroughput;
            StartAwdld(channel);
            return true;
        }
        catch (Exception e)
        {
            try { File.Delete(Path.Combine(ServiceConfig.Folder, "run", "sta.conf")); } catch (Exception) { }
            if (gen != Volatile.Read(ref _launchGen)) return false;
            if (Chip.Traits.RestoreDriverOnFailedStart)
            {
                KillDaemons();
                try { EnsureVendorDriver(); }
                catch (Exception restoreError) { Say($"{_profile.FamilyName} driver restore failed: " + restoreError.Message); }
            }
            var bind = e as CardBindException ?? e.InnerException as CardBindException;
            Say("start failed: " + (bind?.Message ?? e.Message));
            lock (_lock)
            {
                // Windows refusing the driver is not cured by retrying: no restart loop
                // (it ran five times, each time leaving the card without a driver).
                if (bind is not null) _wanted = false;
                State = _wanted || bind is not null ? RadioState.Error : RadioState.Off;
                _detail = bind?.Message ?? e.Message;
            }
            Publish();
            return false;
        }
    }

    /// <summary>Whether the awdld at <paramref name="exe"/> accepts the high-throughput
    /// flags. The released binary does; one built from the pinned winawdl source does
    /// not, and launched with -H it prints its usage and exits. The probe passes -H and -M
    /// before an unknown -Z, so awdld stops at the first option it does not know before it
    /// touches the card: "unknown option -- H" (or M) means it lacks them. The released
    /// usage line does not list -H, so only that complaint counts; a probe that fails or
    /// prints anything else keeps the flags, as before. The answer is cached.</summary>
    static bool AwdldTakesHighThroughput(string exe)
    {
        lock (_probeLock)
        {
            if (_awdldTakesHighThroughput is { } known) return known;
            bool takes = true;
            try
            {
                var info = new ProcessStartInfo(exe, "-H -M 1500 -Z")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var probe = Process.Start(info);
                if (probe is not null)
                {
                    var err = probe.StandardError.ReadToEndAsync();
                    var outp = probe.StandardOutput.ReadToEndAsync();
                    if (!probe.WaitForExit(2000))
                    {
                        try { probe.Kill(true); } catch (Exception) { }
                    }
                    string said = err.GetAwaiter().GetResult() + outp.GetAwaiter().GetResult();
                    takes = !said.Contains("option -- H", StringComparison.Ordinal) &&
                            !said.Contains("option -- M", StringComparison.Ordinal);
                }
            }
            catch (Exception) { }
            _awdldTakesHighThroughput = takes;
            return takes;
        }
    }
    static readonly object _probeLock = new();
    void StartAwdld(int channel)
    {
        string exe = Path.Combine(_root, "awdl", "awdld.exe");
        string[] args = ["-c", channel.ToString()];
        if (_awdlHe80)
        {
            if (AwdldTakesHighThroughput(exe)) args = ["-c", channel.ToString(), "-H", "-M", "1500"];
            else Say("awdld does not take -H/-M (built from source?): starting without high throughput");
        }
        if (Chip.Traits.SingleStream) args = [.. args, "-s", "1"];
        if (_cfg.StableAwdlAddress)
        {
            if (AwdldTakesFixedAddress(exe)) args = [.. args, "-a", StableAwdlMac()];
            else Say("awdld does not take -a (built from source?): the AWDL address changes every run");
        }
        if (!_caps.SupportsHotMacRotation)
        {
            if (AwdldTakesNoRotation(exe)) args = [.. args, "-R"];
            else Say("awdld does not take -R (built from source?): hot MAC rotation cannot be disabled");
        }
        _awdldRxData = -1;
        _awdldUnicastRx = -1;
        var awdld = Spawn(exe, args, OnAwdldLine);
        _awdld = awdld;
        _ = Task.Run(() => SetAwdlMetricAsync(awdld, _cts.Token));
    }

    /// <summary>
    /// The AWDL address this machine uses for this boot (#142): a random one per run
    /// changes the link-local IPv6 address, and every peer's neighbour and mDNS caches
    /// then point at an address that no longer exists. Derived from the MachineGuid, the
    /// system volume serial and the boot time, so it stays the same while Windows runs
    /// and differs on the next boot: Apple devices rotate their AWDL address for the same
    /// reason, and a PC that never changes it could be followed. 64-bit FNV-1a over the
    /// three, locally administered and unicast, never a real card's address.
    /// </summary>
    static string StableAwdlMac()
    {
        if (_stableAwdlMac is { } known) return known;
        var input = new System.Text.StringBuilder();
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            input.Append(key?.GetValue("MachineGuid") as string ?? "");
        }
        catch (Exception) { }
        uint serial = 0;
        try
        {
            if (!GetVolumeInformation(@"C:\", null, 0, out serial, out _, out _, null, 0))
                serial = 0;
        }
        catch (Exception) { }
        input.Append(serial.ToString("x8"));
        /* Boot time: the same for every start of awdld in this Windows session. */
        long bootSeconds = (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).Ticks /
                           TimeSpan.TicksPerSecond;
        input.Append(bootSeconds.ToString("x16"));
        ulong hash = 14695981039346656037UL;
        foreach (char c in input.ToString()) hash = (hash ^ (byte)c) * 1099511628211UL;
        string mac = $"02:{(hash >> 32) & 0xff:x2}:{(hash >> 24) & 0xff:x2}:{(hash >> 16) & 0xff:x2}:" +
                     $"{(hash >> 8) & 0xff:x2}:{hash & 0xff:x2}";
        _stableAwdlMac = mac;
        return mac;
    }
    static string? _stableAwdlMac;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        SetLastError = true)]
    static extern bool GetVolumeInformation(string root, System.Text.StringBuilder? label, int labelSize,
        out uint serial, out uint maxComponent, out uint flags, System.Text.StringBuilder? fs, int fsSize);

    static bool? _awdldTakesFixedAddress;
    static readonly object _fixedAddressProbeLock = new();
    static bool AwdldTakesFixedAddress(string exe)
    {
        lock (_fixedAddressProbeLock)
        {
            if (_awdldTakesFixedAddress is { } known) return known;
            bool takes = true;
            try
            {
                var info = new ProcessStartInfo(exe, "-a 02:00:00:00:00:00 -Z")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var probe = Process.Start(info);
                if (probe is not null)
                {
                    var err = probe.StandardError.ReadToEndAsync();
                    var outp = probe.StandardOutput.ReadToEndAsync();
                    if (!probe.WaitForExit(2000))
                    {
                        try { probe.Kill(true); } catch (Exception) { }
                    }
                    string said = err.GetAwaiter().GetResult() + outp.GetAwaiter().GetResult();
                    /* -Z is a deliberately unknown option, so every awdld prints
                     * "option -- Z"; only "option -- a" says the flag is missing. */
                    takes = !said.Contains("option -- a", StringComparison.Ordinal);
                }
            }
            catch (Exception) { }
            _awdldTakesFixedAddress = takes;
            return takes;
        }
    }
    static bool? _awdldTakesNoRotation;
    static readonly object _noRotationProbeLock = new();
    static bool AwdldTakesNoRotation(string exe)
    {
        lock (_noRotationProbeLock)
        {
            if (_awdldTakesNoRotation is { } known) return known;
            bool takes = true;
            try
            {
                var info = new ProcessStartInfo(exe, "-R -Z")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var probe = Process.Start(info);
                if (probe is not null)
                {
                    var err = probe.StandardError.ReadToEndAsync();
                    var outp = probe.StandardOutput.ReadToEndAsync();
                    if (!probe.WaitForExit(2000))
                    {
                        try { probe.Kill(true); } catch (Exception) { }
                    }
                    string said = err.GetAwaiter().GetResult() + outp.GetAwaiter().GetResult();
                    /* -Z is a deliberately unknown option, so every awdld prints
                     * "option -- Z"; only "option -- R" says the flag is missing. */
                    takes = !said.Contains("option -- R", StringComparison.Ordinal);
                }
            }
            catch (Exception) { }
            _awdldTakesNoRotation = takes;
            return takes;
        }
    }
    static bool? _awdldTakesHighThroughput;

    void TakeCard()
    {
        var card = Card.Find() ?? throw new InvalidOperationException(
            "no supported Wi-Fi card found (Settings > Wi-Fi card lets you choose the model by hand)");
        _takenCard = card;
        if (Card.PendingBind(card.HardwareId) is not null)
            throw new InvalidOperationException("Windows is still changing the Wi-Fi driver");
        _profile = card.Profile;
        _cardLabel = $"{card.Profile.VendorName} {card.Profile.FamilyName}";
        _caps = card.Profile.Capabilities;
        if (card.Profile.Bus == CardCatalog.UsbBus && string.IsNullOrEmpty(card.Profile.ProxyInfName)) return;
        if (card.Started && Card.TakenByOurProxy(card)) return;
        // Only the vendor's INF is the one to give the card back to, never the proxy's (issue #12).
        // Not checked against the vendor's provider names: OEM repackages of
        // Intel's driver carry other names, and refusing them would leave the
        // card with no driver to go back to.
        if (card.InfPath != "" && !Card.BoundToProxy(card))
        {
            lock (_lock) { _cfg.VendorInf = card.InfPath; _cfg.Save(); }
        }
        // Windows' saved networks live under its WLAN interface, which goes away
        // with the card and may come back with a new GUID: put back any that
        // went missing, then back them all up before taking the card.
        if (!Card.BoundToProxy(card))
        {
            WlanBackup.Restore(Say, TimeSpan.Zero, card.InstanceId);
            WlanBackup.Save(Say, card);
            // A static IPv4 setup is kept by interface GUID too (#225).
            if (card.NetworkInterfaceId is Guid wifi) WlanIpv4.Save(Say, wifi);
            // So are its wake settings (#412). Mostly copied at boot and after each
            // hand-back; this late copy only catches changes made in between.
            _ = Task.Run(() => WlanWake.Save(Say, card.InstanceId));
            if (_windowsRadioBeforeTake is not { } saved ||
                !string.Equals(saved.InstanceId, card.InstanceId, StringComparison.OrdinalIgnoreCase))
            {
                _windowsRadioBeforeTake = null;
                if (EffectiveMode() == NetMode.OnDemand && card.NetworkInterfaceId is Guid wlan &&
                    Wlan.SoftwareRadioEnabled(wlan) is bool enabled)
                {
                    _windowsRadioBeforeTake = (card.InstanceId, enabled);
                    Say($"Wi-Fi: Windows software radio was {(enabled ? "On" : "Off")} before AirDrop");
                }
            }
        }
        var inf = Path.Combine(_root, "driver", card.Profile.ProxyInfName);
        Say($"taking the card from {Path.GetFileName(card.InfPath)}");
        try { Card.Bind(card.HardwareId, inf); }
        catch (CardBindException e)
        {
            // A failed bind can leave the card with no driver at all, and so
            // Windows without Wi-Fi (issue #3): give it straight back.
            Say("taking the card failed: " + e.Message);
            EnsureVendorDriver();
            throw;
        }
        // The proxy's device interface appears once the UMDF host has started.
        for (int i = 0; i < 300; i++)
        {
            if (!_wanted) return;
            var now = Card.Find(card.InstanceId);
            if (now is { Started: true } && Card.PendingBind(card.HardwareId) is null && Card.TakenByProxy(now)) return;
            Thread.Sleep(100);
        }
        // Bound but never started (issue #12: Windows 10, then "register proxy not
        // openable (error 259)" in a loop with the card held): say why, give it back.
        var after = Card.Find(card.InstanceId);
        var state = after is null ? "the card disappeared"
            : $"driver service '{after.Service}', provider '{after.Provider}', INF {Path.GetFileName(after.InfPath)}, " +
              $"Device Manager problem code {after.Problem}";
        Say("the register proxy did not start: " + state);
        EnsureVendorDriver();
        throw new CardBindException($"the register proxy was bound but did not start ({state})", new TimeoutException());
    }

    Process Spawn(string exe, IEnumerable<string> args, Action<string> onLine)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("cannot start " + exe);
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        return p;
    }

    /// <summary>
    /// Stops awdld and the radio. A forced stop or a failed radio shutdown
    /// means the caller must keep the PnP restart as the fallback.
    /// </summary>
    /// <summary>Tracks whether the radio process is scanning, before the launch-generation check,
    /// so a radio being replaced still reports the end of its scan.</summary>
    void NoteRadioScan(string text)
    {
        if (!text.StartsWith("event: scan-", StringComparison.Ordinal)) return;
        bool started = text.StartsWith("event: scan-started", StringComparison.Ordinal);
        if (!started && !text.StartsWith("event: scan-done", StringComparison.Ordinal) &&
            !text.StartsWith("event: scan-interrupted", StringComparison.Ordinal)) return;
        lock (_lock)
        {
            _radioScanning = started;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>
    /// MT7921/MT7922 (#284, #66): wait for the current scan to collect its results and
    /// return to the AWDL channel before telling the radio to quit. If a scan starts
    /// after this check, the radio still completes its current command and returns home.
    /// </summary>
    void WaitForRadioScan(TimeSpan limit)
    {
        var wait = Stopwatch.StartNew();
        lock (_lock)
        {
            if (!_radioScanning || _radio is not { HasExited: false }) return;
            Say("stopping: waiting for the radio's Wi-Fi scan to finish first");
            while (_radioScanning && _radio is { HasExited: false })
            {
                var left = limit - wait.Elapsed;
                if (left <= TimeSpan.Zero)
                {
                    Say($"stopping: the scan did not finish in {limit.TotalSeconds:0} s; stopping the radio anyway");
                    return;
                }
                Monitor.Wait(_lock, left < TimeSpan.FromMilliseconds(500) ? left : TimeSpan.FromMilliseconds(500));
            }
            Say($"stopping: scan finished after {wait.ElapsedMilliseconds} ms");
        }
    }

    bool KillDaemons()
    {
        bool clean = true;
        // Keep the AWDL client alive until mtkradio finishes its last MCU
        // command, returns from a scan, and resets the card.
        var mtk = Chip.Traits.FinishScanBeforeStop;
        if (mtk) WaitForRadioScan(TimeSpan.FromSeconds(15));
        foreach (var p in mtk ? new[] { _radio, _awdld } : new[] { _awdld, _radio })
        {
            try
            {
                if (p is { HasExited: false })
                {
                    // MT7921/MT7922 must finish MtkDevice::close() -> dma_disable(true) +
                    // wfsys_reset() BEFORE the process exits and frees its AWE physical pages,
                    // otherwise live WFDMA or stale firmware state can corrupt memory or wedge
                    // the vendor driver on reboot (#54, #72).
                    // IwxDevice::stop() similarly resets the Intel firmware and DMA. A hard
                    // kill skips it and leaves the card in a degraded AWDL state; Windows then
                    // joins Wi-Fi but transfers at a fraction of the link rate.
                    // RTL8922AE also needs its orderly HAXI/DMA and firmware power-down
                    // before handing the card back to the Windows driver.
                    var stop = Chip.Traits.Stop;
                    if (ReferenceEquals(p, _radio) && stop is RadioStop.Quit or RadioStop.QuitCheckExit)
                    {
                        try
                        {
                            p.StandardInput.WriteLine("quit");
                            p.StandardInput.Flush();
                            p.StandardInput.Close();
                        }
                        catch (Exception) { }
                        int timeoutMs = mtk ? 12000 : 6000;
                        if (p.WaitForExit(timeoutMs))
                        {
                            if (stop == RadioStop.QuitCheckExit && p.ExitCode != 0)
                            {
                                clean = false;
                                Say($"WARNING: {_profile.Chip} radio shutdown reported exit code {p.ExitCode}");
                            }
                            continue;
                        }
                        clean = false;
                        Say($"WARNING: {_profile.Chip} radio did not exit within {timeoutMs / 1000} s after quit; forcing termination");
                    }
                    // winawdl_radio exits on its own once _awdld drops the pipe client:
                    // give it a moment to finish StopRxLoop() and HAXI DMA quiesce.
                    if (ReferenceEquals(p, _radio) && stop == RadioStop.ExitsOnPipeClose)
                    {
                        if (p.WaitForExit(3000))
                        {
                            clean &= p.ExitCode == 0;
                            continue;
                        }
                    }
                    p.Kill();
                    p.WaitForExit(5000);
                    if (ReferenceEquals(p, _radio)) clean = false;
                }
                else if (ReferenceEquals(p, _radio) && p is not null)
                {
                    // It exited before Stop() reached it. A clean radio exit is
                    // only trustworthy when the process reported success.
                    clean &= p.ExitCode == 0;
                }
            }
            catch (InvalidOperationException) { if (ReferenceEquals(p, _radio)) clean = false; }
        }
        // Not disposed: the watchdog reads HasExited on its own snapshot of these,
        // which throws on a disposed Process and would end the watchdog for good.
        lock (_lock) _awdld = _radio = null;
        return clean;
    }
}
