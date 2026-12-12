// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{
    /// <summary>What nekodrop-radio-mtk says when every register reads 0xffffffff (mtk_dev.cpp, kOffBus).</summary>
    internal const string OffBusMarker = "the card stopped answering on PCIe";
    const string OffBusDetail = "The Wi-Fi card stopped responding (it is off the PCIe bus). Shut the PC down, " +
                                "unplug its power for a minute, then start it again.";

    internal static bool OffBus(string text) => text.Contains(OffBusMarker, StringComparison.Ordinal);

    /// <summary>
    /// For a card last seen off the PCIe bus (#338): asks the radio whether it answers
    /// again. Only a clear "still off" (or a probe that hangs) keeps the vendor driver away.
    /// </summary>
    bool StillOffBus(Card.Info card)
    {
        if (!_cfg.CardOffBus) return false;
        if (card.Profile.Chip == ChipKind.Mt792x)
        {
            try
            {
                var info = new ProcessStartInfo(Path.Combine(_root, "radio", card.Profile.Module().ExeName), "--probe")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var probe = Process.Start(info)!;
                var output = probe.StandardOutput.ReadToEndAsync();
                var error = probe.StandardError.ReadToEndAsync();
                if (!probe.WaitForExit(8000))
                {
                    try { probe.Kill(true); } catch (Exception) { }
                    Say("the card was off the PCIe bus and the check did not finish");
                    return true;
                }
                if (OffBus(output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult())) return true;
            }
            catch (Exception e) { Say("could not check whether the card answers again: " + e.Message); }
        }
        lock (_lock)
        {
            _cfg.CardOffBus = false;
            _holdFirmwareRetry = false;
            _cfg.Save();
        }
        return false;
    }

    bool EnsureVendorDriver(bool reconnect = false, bool resetCard = true, int epoch = -1, Task? tapRelease = null)
    {
        lock (_lock) _vendorDriverReturned = false;
        if (_takenCard is { } taken && DeferPendingBind(taken, epoch)) return false;
        var card = Card.Find(_takenCard?.InstanceId);
        if (card is null)
        {
            if (_takenCard is null) return true; // No card had been taken.
            Say("Wi-Fi: the PCI card being returned is not present");
            return false;
        }
        // USB adapters without a custom proxy INF stay on their native driver (e.g. WinUSB).
        if (card.Profile.Bus == CardCatalog.UsbBus && string.IsNullOrEmpty(card.Profile.ProxyInfName))
        {
            lock (_lock) { _vendorDriverReturned = true; _takenCard = null; }
            return true;
        }
        // Ours (running or not), or left with no driver by a failed bind: the vendor's driver goes back on.
        var ours = Card.BoundToProxy(card);
        if (!ours && card.InfPath != "")
        {
            if (reconnect && resetCard)
            {
                try
                {
                    Card.Restart(card.InstanceId);
                    Say($"Wi-Fi: restarted the Wi-Fi device ({Path.GetFileName(card.InfPath)})");
                }
                catch (Exception e) { Say("Wi-Fi: " + e.Message); }
            }
            return ConfirmVendorDriver(card, card.InfPath, reconnect, epoch, tapRelease,
                                       reconnect && resetCard ? null : card);
        }
        if (ours && StillOffBus(card))
        {
            Say("not giving the card back: it is off the PCIe bus, and Windows can freeze loading the vendor driver on it (#338). " +
                "Shut the PC down, unplug its power for a minute, then start it again");
            lock (_lock) { State = RadioState.Error; _detail = OffBusDetail; }
            return false;
        }
        var vendor = card.Profile.VendorName;
        if (_cfg.VendorInf == "" || !File.Exists(_cfg.VendorInf))
        {
            // Nothing recorded: the card may never have been on the vendor's
            // driver here (it had none, and Windows put the proxy on as soon as
            // setup added it), or service.json was lost. Look in the driver store.
            var found = Card.FindVendorInfInStore(card.Profile);
            if (found != "")
            {
                Say($"no {vendor} INF on record; giving the card to {Path.GetFileName(found)} from the driver store");
                lock (_lock) { _cfg.VendorInf = found; _cfg.Save(); }
                _noVendorDriverSaid = null;
            }
            else
            {
                // Said once per card, not on every mode change.
                if (_noVendorDriverSaid != card.InstanceId)
                    Say($"cannot give the card back: {vendor}'s Wi-Fi driver is not installed on this PC (none in the driver store), " +
                        $"so Windows has no driver to take the card. Install the Wi-Fi driver from your PC maker or Windows Update; " +
                        $"until then the card stays with nekodrop");
                _noVendorDriverSaid = card.InstanceId;
                return false;
            }
        }
        var fullInf = Path.GetFullPath(_cfg.VendorInf);
        var infDir = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF"));
        var infRoot = infDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullInf.StartsWith(infRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(fullInf), infDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(fullInf), @"^[a-z0-9][a-z0-9._-]*\.inf$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
            Path.GetFileName(fullInf).Contains("..", StringComparison.Ordinal) ||
            (File.GetAttributes(fullInf) & FileAttributes.ReparsePoint) != 0)
        {
            Say($"refusing untrusted VendorInf path: {_cfg.VendorInf}");
            return false;
        }
        // An earlier build recorded the proxy's own INF as Intel's (issue #12):
        // binding it again would keep Windows without Wi-Fi.
        try
        {
            if (File.ReadAllText(fullInf).Contains(card.Profile.ProxyInfStem, StringComparison.OrdinalIgnoreCase))
            {
                Say($"{Path.GetFileName(fullInf)} on record is nekodrop's own driver, not {vendor}'s; " +
                    $"run Start menu > nekodrop - restore Windows Wi-Fi to get {vendor}'s driver back");
                lock (_lock) { _cfg.VendorInf = ""; _cfg.Save(); }
                return false;
            }
        }
        catch (IOException) { }
        try
        {
            Say($"giving the card back to {Path.GetFileName(fullInf)}");
            var bindWatch = Stopwatch.StartNew();
            Card.Bind(card.HardwareId, fullInf);
            Say($"Wi-Fi: driver binding returned after {bindWatch.ElapsedMilliseconds} ms");
            if (DeferPendingBind(card, epoch)) return false;
            var confirmed = ConfirmVendorDriver(card, fullInf, reconnect, epoch, tapRelease,
                                                restartAfterBind: reconnect && resetCard && Chip.Traits.FinishScanBeforeStop);
            if (confirmed && !reconnect)
                _ = Task.Run(() => WlanBackup.Restore(Say, TimeSpan.FromSeconds(60), card.InstanceId));
            // The vendor driver comes back with the wake settings at their defaults (#412).
            if (confirmed) _ = Task.Run(() => WlanWake.Sync(Say, card.InstanceId, TimeSpan.FromSeconds(30)));
            return confirmed;
        }
        catch (Exception e) { Say("giving the card back failed: " + e.Message); return false; }
    }

    bool ConfirmVendorDriver(Card.Info target, string inf, bool reconnect, int epoch, Task? tapRelease,
                             Card.Info? observed = null, bool restartAfterBind = false)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            if (epoch >= 0 && epoch != Volatile.Read(ref _wifiEpoch)) return false;
            observed ??= Card.Find(target.InstanceId);
            if (Card.VendorDriverStarted(observed, target.InstanceId, inf))
            {
                if (restartAfterBind)
                {
                    restartAfterBind = false;
                    Say("Wi-Fi: restarting the MT792x device after an unclean radio shutdown");
                    Card.Restart(target.InstanceId);
                    elapsed.Restart();
                    observed = null;
                    continue;
                }
                CancellationToken token;
                lock (_lock)
                {
                    if (epoch >= 0 && epoch != _wifiEpoch) return false;
                    token = _wifiCancel.Token;
                }
                var reconnectAllowed = true;
                if (_windowsRadioBeforeTake is { } saved &&
                    string.Equals(saved.InstanceId, target.InstanceId, StringComparison.OrdinalIgnoreCase))
                    reconnectAllowed = RestoreWindowsRadio(target.InstanceId, saved.Enabled, token) && saved.Enabled;

                lock (_lock)
                {
                    if (token.IsCancellationRequested || (epoch >= 0 && epoch != _wifiEpoch)) return false;
                    _vendorDriverReturned = true;
                    _takenCard = null;
                    _windowsRadioBeforeTake = null;
                }
                if (reconnect)
                {
                    // PCI bind and TAP lease release overlap; native DHCP must follow both.
                    tapRelease?.GetAwaiter().GetResult();
                    if (epoch < 0 || epoch == Volatile.Read(ref _wifiEpoch))
                    {
                        if (reconnectAllowed)
                            ReconnectWindowsWifi(target.InstanceId, resetOnFailure: true, epoch: epoch);
                        else
                            _ = Task.Run(() => WlanBackup.Restore(Say, TimeSpan.FromSeconds(60), target.InstanceId, token));
                    }
                }
                return true;
            }
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(5)) break;
            Thread.Sleep(100);
            observed = null;
        } while (true);
        Say($"Wi-Fi: no started {Path.GetFileName(inf)} on {target.InstanceId}; observed " +
            $"{Path.GetFileName(observed?.InfPath)}, service {observed?.Service}, problem {observed?.Problem}");
        return false;
    }

    bool RestoreWindowsRadio(string instanceId, bool enabled, CancellationToken token)
    {
        // A started PnP device can precede the WLAN interface, whose GUID can change after a rebind.
        var elapsed = Stopwatch.StartNew();
        var state = enabled ? "On" : "Off";
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (Card.NetworkInterfaceId(instanceId) is Guid wlan && !token.IsCancellationRequested &&
                    Wlan.TryRestoreSoftwareRadio(wlan, enabled))
                {
                    Say($"Wi-Fi: restored Windows software radio to {state}");
                    return true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // The native driver's registry key can still be changing as it starts.
            }
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(15) || token.WaitHandle.WaitOne(250)) break;
        }
        if (!token.IsCancellationRequested) Say($"Wi-Fi: could not restore Windows software radio to {state}; skipping reconnect");
        return false;
    }

    bool DeferPendingBind(Card.Info card, int epoch)
    {
        if (Card.PendingBind(card.HardwareId) is not { } pending) return false;
        Say("Wi-Fi: the previous Windows driver bind is still running");
        if (epoch >= 0)
        {
            lock (_lock) if (epoch == _wifiEpoch) _handBackBindRetryEpoch = epoch;
            _ = RetryHandBackAfterBind(pending, epoch);
        }
        return true;
    }

    async Task RetryHandBackAfterBind(Task pending, int epoch)
    {
        try { await pending.WaitAsync(_cts.Token); }
        catch (Exception) { /* A failed bind also needs the vendor driver restored. */ }
        try { await _launchGate.WaitAsync(_cts.Token); }
        catch (OperationCanceledException) { return; }
        try
        {
            lock (_lock)
                if (epoch == _wifiEpoch && !_wanted)
                    Stop("previous driver bind finished", giveBack: true, background: true);
        }
        finally { _launchGate.Release(); }
    }

    /// <summary>Gives the card back, then asks Windows to join its default saved Wi-Fi.</summary>
    void ReconnectWindowsWifi(string instanceId, bool resetOnFailure = false, int epoch = -1)
    {
        if (string.IsNullOrEmpty(instanceId)) return;
        var preferred = _net?.Ssid;
        if (string.IsNullOrWhiteSpace(preferred))
        {
            // Taking the card can make Wlan.Current fail on some adapters even
            // though Windows was connected a moment ago (the log then says
            // "cannot read the current connection"). Without a preferred SSID
            // ConnectDefault picks the first saved auto-connect profile, which
            // can be an out-of-range network instead of the one the user was
            // actually using. Fall back to the most recently used saved
            // network instead, which is what Windows would have chosen.
            var remembered = _known.All();
            preferred = remembered.FirstOrDefault(e => e.AutoConnect && !e.Hidden)?.Ssid
                     ?? remembered.FirstOrDefault(e => e.AutoConnect)?.Ssid;
            if (!string.IsNullOrEmpty(preferred))
                Say($"Wi-Fi: no current network read; preferring the last used \"{preferred}\"");
        }
        if (_userOff)
        {
            Say("Wi-Fi: not reconnecting after AirDrop: Wi-Fi was disconnected in nekodrop");
            return;
        }
        CancellationToken token;
        string? hardwareMac;
        lock (_lock)
        {
            if (epoch >= 0 && epoch != _wifiEpoch) return;
            token = _wifiCancel.Token;
            hardwareMac = TapMac.HardwareMac(_cfg, instanceId);
        }
        var task = Task.Run(() =>
        {
            if (token.IsCancellationRequested) return false;
            var ok = WlanBackup.RestoreAndConnect(Say, instanceId, preferred, token, hardwareMac);
            // A newer start/stop has taken over the card. Never run a PnP
            // restart from an old session: it would reset the card while the
            // next session is binding it.
            if (token.IsCancellationRequested || (epoch >= 0 && epoch != Volatile.Read(ref _wifiEpoch))) return false;
            // Fast path failed to reach IPv4 Internet. Keep the clean-stop
            // shortcut for the common case, but do not leave the card in a
            // degraded state: retry once through the full PnP reset.
            if (!ok && resetOnFailure)
            {
                Say("Wi-Fi: fast path did not reach IPv4 Internet; retrying with a PnP device restart");
                try
                {
                    var card = Card.Find();
                    if (card is { InfPath: not "" } && string.Equals(card.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase) &&
                        !Card.BoundToProxy(card))
                    {
                        Card.Restart(card.InstanceId);
                        if (token.IsCancellationRequested || (epoch >= 0 && epoch != Volatile.Read(ref _wifiEpoch))) return false;
                        WlanBackup.RestoreAndConnect(Say, instanceId, preferred, token, hardwareMac);
                    }
                }
                catch (Exception e) { Say("Wi-Fi: PnP fallback failed: " + e.Message); }
            }
            if (token.IsCancellationRequested) return false;
            var nativePresent = WlanBackup.NativeInterfacePresent(instanceId);
            if (token.IsCancellationRequested) return false;
            if (!nativePresent) Say("Wi-Fi: waiting for Windows to enumerate the WLAN interface before automatic AirDrop wake");
            return nativePresent;
        });
        lock (_lock)
        {
            _wifiReconnect = new(epoch, instanceId, task);
        }
    }
}
