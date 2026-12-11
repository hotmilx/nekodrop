// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{

    public void ClientQuit()
    {
        lock (_lock)
        {
            if (_cts.IsCancellationRequested) return;
            SetQuitPause(true);
            _wakeAfterQuitHandBack = false;
            _quickReleaseAt = DateTime.MinValue;
            Stop("desktop app quit", giveBack: true, background: true);
            _quitHandBackEpoch = _stoppingEpoch;
        }
    }

    public void ClientOpened()
    {
        lock (_lock)
        {
            if (_cts.IsCancellationRequested || !_cfg.PausedAfterQuit) return;
            SetQuitPause(false);
            ResumeAfterQuit(wake: false);
        }
    }

    void SetQuitPause(bool pause)
    {
        if (_cfg.PausedAfterQuit == pause) return;
        _cfg.PausedAfterQuit = pause;
        try { _cfg.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Say("could not save the desktop app pause state: " + e.Message);
        }
    }

    internal static bool ShouldResumeAfterQuit(NetMode mode, bool wake) =>
        mode == NetMode.Concurrent || (mode == NetMode.OnDemand && wake);

    void ResumeAfterQuit(bool wake)
    {
        if (ShouldResumeAfterQuit(EffectiveMode(), wake)) Start("desktop app reopened", wake);
    }

    /* Clicking the mode that is already running is a no-op (#227): the window sends a mode
     * on every click, and the old path ran Stop("mode changed", giveBack: true), handing the
     * card back to Windows and dropping Wi-Fi for a dozen seconds.
     * Only skip while the radio really is working in that mode. A radio that "keeps failing"
     * gave the card back and only sets State = Error (#153), so it must still get the call;
     * so must an On-Demand radio that handed the card back, a pending fallback, a held
     * firmware retry, and a selection whose networks were reported unsupported. */
    internal static bool ModeSelectionNoop(NetMode requested, NetMode configured, NetMode effective, RadioState state,
                                           bool wanted, bool userOff, string fallbackReason, bool holdFirmwareRetry,
                                           int unsupportedNetworks) =>
        requested == configured && configured == effective && state == RadioState.On && wanted && !userOff &&
        fallbackReason.Length == 0 && !holdFirmwareRetry && unsupportedNetworks == 0;

    internal static bool KeepUserWifiOff(NetMode selected, bool userOff) => userOff && selected == NetMode.Concurrent;

    public void SetMode(NetMode mode)
    {
        lock (_lock)
        {
            if (_cts.IsCancellationRequested) return;
            var previous = EffectiveMode();
            if (ModeSelectionNoop(mode, _cfg.Mode, previous, State, _wanted, _userOff, _fallbackReason,
                                  _holdFirmwareRetry, _cfg.UnsupportedNetworks.Count))
                return;
            _modeNeedsSave |= _cfg.Mode != mode || _cfg.UnsupportedNetworks.Count != 0;
            _cfg.Mode = mode;
            /* Choosing a mode is the way back after a firmware error too (#153): the hold
             * waits for "Retry", which the window does not offer once the mode changed. */
            _holdFirmwareRetry = false;
            /* Choosing a mode tries again: the router may have been changed to WPA2-AES. */
            _fallbackReason = "";
            _cfg.UnsupportedNetworks.Clear();
            /* "Disconnect" in nekodrop's Wi-Fi list is about its own station in Concurrent mode.
             * Left set after switching to On-Demand or Off it stopped every hand-back from
             * reconnecting Windows' Wi-Fi until the service restarted (#334). */
            _userOff = KeepUserWifiOff(mode, _userOff);
            if (_modeNeedsSave) { _cfg.Save(); _modeNeedsSave = false; }
            // Register this selection under the same lock as its configuration.
            // A later request can supersede the hardware work waiting for the launch gate.
            var selected = EffectiveMode();
            if (!_cfg.PausedAfterQuit && !QueueStationMode(previous, selected))
            {
                if (selected == NetMode.Concurrent)
                    Start("mode changed", wake: false, restart: previous != NetMode.Concurrent && _wanted);
                else Stop("mode changed", giveBack: true, background: true);
            }
        }
        // The state event carries the selected mode and the actual radio state separately.
        // Keep reading the control pipe while a physical bind or hand-back completes.
        Publish();
        Say($"mode: {mode}");
    }

    bool LiveStation() => _wanted && !_userOff && _runningStation is not null &&
        _runningStationConnected && _wifi == "connected" && _cfg.StationTapId.HasValue && _radio is { HasExited: false };

    internal static bool CanSwitchAwdl(NetMode previous, NetMode selected, bool liveModeSwitch, bool liveStation,
        bool retainedOrPending, bool activeAwdl) => liveModeSwitch && liveStation && selected switch
        {
            NetMode.Off => retainedOrPending || previous == NetMode.Concurrent && activeAwdl,
            NetMode.Concurrent => retainedOrPending,
            _ => false
        };

    // Called under _lock. A mode epoch invalidates older requests; the radio generation
    // stays unchanged because the same process still reports station and pipe events.
    bool QueueStationMode(NetMode previous, NetMode selected)
    {
        bool pending = _stationModeEpoch == _wifiEpoch;
        if (!CanSwitchAwdl(previous, selected, Chip.Traits.LiveStationModeSwitch, LiveStation(),
                _stationRetained || pending, _launchGate.CurrentCount > 0 && _queuedStart != _wifiEpoch &&
                State == RadioState.On && _awdlAttached && _awdld is { HasExited: false }))
            return false;
        if (pending && previous == selected || !pending && _stationRetained && selected == NetMode.Off) return true;
        int epoch = _stationModeEpoch = ++_wifiEpoch;
        ++_moveGen;
        Monitor.PulseAll(_lock);
        _ = Task.Run(() => SwitchStationMode(selected, epoch));
        return true;
    }

    void SwitchStationMode(NetMode selected, int epoch)
    {
        _launchGate.Wait();
        int generation = -1;
        try
        {
            Guid? tapId;
            lock (_lock)
            {
                if (epoch != _wifiEpoch || _cts.IsCancellationRequested) return;
                generation = _launchGen;
                tapId = LiveStation() ? _cfg.StationTapId : null;
            }
            if (tapId is not Guid id || !StationTap.HasIpv4Gateway(id))
                throw new InvalidOperationException("the station TAP has no usable IPv4 address and gateway");
            bool resume = selected == NetMode.Concurrent;
            bool changedEndpoint = false;
            long pipeVersion;
            Process? stopping = null;
            lock (_lock)
            {
                if (epoch != _wifiEpoch || _cts.IsCancellationRequested) return;
                pipeVersion = _awdlPipeVersion;
                if (!resume && _awdld is { HasExited: false } endpoint)
                {
                    changedEndpoint = true;
                    stopping = endpoint;
                    endpoint.Kill();
                }
                else if (resume && _awdld is not { HasExited: false })
                {
                    if (_awdlAttached) throw new InvalidOperationException("the previous AWDL pipe client has not detached");
                    changedEndpoint = true;
                    StartAwdld(_channel);
                }
            }
            if (stopping is not null)
            {
                if (!stopping.WaitForExit(3000)) throw new TimeoutException("awdld did not exit");
                _awdld = null;
            }
            var wait = Stopwatch.StartNew();
            bool Confirmed() => AwdlPipeConfirmed(resume, _awdlAttached, changedEndpoint, pipeVersion, _awdlPipeVersion);
            lock (_lock)
            {
                // A subsequent warm request uses this same radio generation. Finish the
                // current pipe exchange before releasing the gate, even if its intent changed.
                // Otherwise an old, buffered "client connected" can acknowledge a new daemon.
                while (generation == _launchGen && LiveStation() && !Confirmed())
                {
                    var left = TimeSpan.FromSeconds(5) - wait.Elapsed;
                    if (left <= TimeSpan.Zero) break;
                    Monitor.Wait(_lock, left);
                }
                if (epoch != _wifiEpoch || generation != _launchGen || _cts.IsCancellationRequested) return;
            }
            // The lease or its default route may disappear while awdld changes clients.
            bool tapReady = StationTap.HasIpv4Gateway(id);
            lock (_lock)
            {
                if (epoch != _wifiEpoch || generation != _launchGen || _cts.IsCancellationRequested) return;
                if (!tapReady || _cfg.StationTapId != id)
                    throw new InvalidOperationException("the original station TAP lost its IPv4 address or gateway");
                if (!LiveStation() || !Confirmed() || resume && _awdld is not { HasExited: false })
                    throw new InvalidOperationException("the radio did not confirm the AWDL pipe change with a live station");
                _stationRetained = !resume;
                State = resume ? RadioState.On : RadioState.Off;
                _detail = "";
            }
            Say(resume ? "MT7925: AirDrop resumed on the existing station radio" :
                "MT7925: AirDrop paused; the existing station radio and TAP remain connected");
        }
        catch (Exception e)
        {
            lock (_lock)
            {
                if (epoch != _wifiEpoch || generation != _launchGen || _cts.IsCancellationRequested) return;
                Say("MT7925: AWDL mode change failed: " + e.Message);
                if (EffectiveMode() == NetMode.Off) Stop("station pause unavailable", giveBack: true, background: true);
                else Start("AWDL resume unavailable", wake: false, restart: true);
            }
        }
        finally
        {
            lock (_lock) if (_stationModeEpoch == epoch) _stationModeEpoch = -1;
            _launchGate.Release();
            Publish();
        }
    }

    internal static bool AwdlPipeConfirmed(bool resume, bool attached, bool changedEndpoint,
        long previousVersion, long version) => attached == resume && (!changedEndpoint || version > previousVersion);

    /// <summary>
    /// Cleans up any legacy TAP NetworkAddress override left by v2.3.5/v2.3.6 (#96).
    /// Windows' Wi-Fi MAC is now carried in sta.conf (`mac=...`) and translated at
    /// the TAP boundary so factory OUI MACs work without tap-windows6 rejecting them.
    /// </summary>
    void EnsureTapMac()
    {
        bool applied;
        lock (_lock) applied = _cfg.TapMacApplied;
        if (!applied) return;
        var why = TapMac.ResetLegacy();
        if (why == "") lock (_lock) { _cfg.TapMacApplied = false; _cfg.Save(); }
        Say(why == "" ? "Wi-Fi: reset legacy TAP MAC override (air MAC translation is used instead)"
                      : "Wi-Fi: could not reset legacy TAP MAC override: " + why);
    }

    // A newer dedicated adapter can appear while the previous station still has a lease.
    string? ReleaseStationTap(Guid? keep = null)
    {
        Guid? saved;
        lock (_lock) saved = _cfg.StationTapId;
        if (saved is not Guid id || id == keep) return null;
        var why = TapNet.Release(id);
        if (why == "")
            lock (_lock)
                if (_cfg.StationTapId == id) { _cfg.StationTapId = null; _cfg.Save(); }
        return why;
    }

    void SetBoolOption(Func<ServiceConfig, bool> read, Action<ServiceConfig, bool> write, bool on,
                       string label, bool relaunch = true, Action? afterWriteLocked = null)
    {
        bool shouldRelaunch;
        int relaunchCh;
        lock (_lock)
        {
            if (read(_cfg) == on) return;
            write(_cfg, on);
            afterWriteLocked?.Invoke();
            _cfg.Save();
            shouldRelaunch = relaunch && State is RadioState.On or RadioState.Starting && _queuedStart != _wifiEpoch;
            relaunchCh = _channel == 0 ? _cfg.StartChannel : _channel;
        }
        Say($"{label}: {(on ? "on" : "off")}");
        if (shouldRelaunch) _ = Task.Run(() => Relaunch(relaunchCh));
        Publish();
    }

    /// <summary>Concurrent mode shows the router Windows' Wi-Fi MAC address (#96); a running radio restarts.</summary>
    public void SetKeepWindowsMac(bool on) =>
        SetBoolOption(c => c.KeepWindowsMac, (c, v) => c.KeepWindowsMac = v, on, "Wi-Fi: use Windows' MAC address");

    /// <summary>In on-demand mode, give the Wi-Fi card back a few seconds after a transfer completes (#96).</summary>
    public void SetQuickReleaseOnDemand(bool on) =>
        SetBoolOption(c => c.QuickReleaseOnDemand, (c, v) => c.QuickReleaseOnDemand = v, on,
                      "on-demand quick release after transfer", relaunch: false,
                      afterWriteLocked: () => { if (!on) _quickReleaseAt = DateTime.MinValue; });

    /// <summary>Seconds without AirDrop activity before on-demand mode gives the card back (#96).</summary>
    public void SetIdleSeconds(int seconds)
    {
        seconds = Math.Clamp(seconds, 15, 600);
        lock (_lock)
        {
            if (_cfg.IdleSeconds == seconds) return;
            _cfg.IdleSeconds = seconds;
            _cfg.Save();
        }
        Say($"on-demand idle timeout: {seconds} s");
        Publish();
    }

    /// <summary>Experimental fast unlock of a passive 5 GHz channel (#11); a running radio restarts to take it.</summary>
    public void SetFastUnlock(bool on) =>
        SetBoolOption(c => c.FastUnlock, (c, v) => c.FastUnlock = v, on, "experimental fast passive-channel unlock");

    /// <summary>Experimental coexistence plan (ForbiddenItlwm PR #30); a running radio restarts to take it.</summary>
    public void SetCoexPlan(bool on) =>
        SetBoolOption(c => c.CoexPlan, (c, v) => c.CoexPlan = v, on, "experimental coexistence plan");

    /// <summary>Keep AirDrop on this channel instead of following peers (0 = automatic).</summary>
    public void SetPinChannel(int channel)
    {
        if (channel is not (0 or 6 or 44 or 149)) channel = 0;
        bool shouldRelaunch;
        int relaunchCh;
        lock (_lock)
        {
            if (_cfg.PinChannel == channel) return;
            _cfg.PinChannel = channel;
            _avoid5GHz = false;
            ++_moveGen;
            _peerChannel = 0;
            if (channel != 0) _cfg.PeerChannel = 0;
            _cfg.Save();
            shouldRelaunch = State is RadioState.On or RadioState.Starting && _queuedStart != _wifiEpoch;
            relaunchCh = channel != 0 ? channel : (_channel == 0 ? _cfg.StartChannel : _channel);
        }
        Say(channel == 0 ? "AirDrop channel: automatic" : $"AirDrop channel pinned to {channel}");
        if (shouldRelaunch) _ = Task.Run(() => Relaunch(relaunchCh));
        Publish();
    }

    /// <summary>Experimental high-throughput mode (AWDL HE80 TLV 12 + MTU 1500, #65); a running daemon restarts to take it.</summary>
    public void SetHighThroughput(bool on) =>
        SetBoolOption(c => c.HighThroughput, (c, v) => c.HighThroughput = v, on,
                      "experimental high-throughput mode (HE80 + MTU 1500)");

    /// <summary>Experimental station data-plane acceleration (sta.conf ba=1, and one FIFO TAP writer thread: tap_writers=1).</summary>
    public void SetDataPlaneAccel(bool on) =>
        SetBoolOption(c => c.DataPlaneAccel, (c, v) => c.DataPlaneAccel = v, on,
                      "experimental data-plane acceleration");

    /// <summary>Experimental Wi-Fi 6 for nekodrop's own Wi-Fi connection (sta.conf he=1).</summary>
    public void SetStationWifi6(bool on) =>
        SetBoolOption(c => c.StationWifi6, (c, v) => c.StationWifi6 = v, on,
                      "experimental Wi-Fi 6 for the station");

    /// <summary>
    /// The user's manual card choice (Settings): a PCI or USB hardware ID and a
    /// CardCatalog.ManualModels key, or "" and "" for automatic. Used only for a
    /// card the catalog does not recognize by its ID. Returns "" or why not.
    /// </summary>
    public string SetManualCard(string hardwareId, string model)
    {
        hardwareId = hardwareId.Trim();
        if (hardwareId == "") model = "";
        else if (CardCatalog.ManualProfile(hardwareId, model) is null) return "this model does not fit this card";
        lock (_lock)
        {
            _cfg.ManualCard = hardwareId;
            _cfg.ManualModel = model;
            _vendorDriverReturned = false;
            _cfg.Save();
            Card.Manual = (hardwareId, model);
        }
        Say(hardwareId == "" ? "card: automatic detection" : $"card: {hardwareId} chosen in settings as {model}");
        if (Card.Find() is { } c) { _profile = c.Profile; _caps = c.Profile.Capabilities; _cardLabel = $"{c.Profile.VendorName} {c.Profile.FamilyName}"; }
        else _cardLabel = "";
        if (_wanted) _ = Task.Run(() => Relaunch(_channel == 0 ? _cfg.StartChannel : _channel));
        Publish();
        return "";
    }
}
