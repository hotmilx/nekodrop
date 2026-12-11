// SPDX-License-Identifier: GPL-2.0-only
using System.Text.RegularExpressions;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{
    /* awdld warns for every frame it does not parse, several a second (issue #1):
       the first is logged, then one count a minute. */
    readonly object _noiseLock = new();
    DateTime _noiseAt = DateTime.MinValue;
    int _noiseCount;

    void OnAwdldLine(string line)
    {
        if (line.Contains("unhandled frame", StringComparison.Ordinal))
        {
            string? summary = null;
            lock (_noiseLock)
            {
                var now = DateTime.UtcNow;
                if (_noiseAt == DateTime.MinValue) { _noiseAt = now; summary = line + " (repeats are counted once a minute)"; }
                else
                {
                    _noiseCount++;
                    if (now - _noiseAt >= TimeSpan.FromMinutes(1))
                    {
                        summary = $"{_noiseCount} more unhandled frames";
                        _noiseCount = 0;
                        _noiseAt = now;
                    }
                }
            }
            if (summary is not null) Say("awdld: " + summary);
            return;
        }
        Say("awdld: " + line);
        var m = AwdldRxData.Match(line);
        var u = AwdldUnicastRx.Match(line);
        lock (_lock)
        {
            bool unicastKnown = u.Success && long.TryParse(u.Groups[1].Value, out var unicast) && SetUnicastLocked(unicast);
            if (m.Success && long.TryParse(m.Groups[1].Value, out var data))
            {
                if (_awdldRxData >= 0 && data > _awdldRxData)
                {
                    _lastData = DateTime.UtcNow;
                    if (!unicastKnown) _lastUse = DateTime.UtcNow;
                }
                _awdldRxData = data;
            }
        }
    }

    /// <summary>Takes awdld's unicast count, refreshing the last use when it moved (caller holds _lock).</summary>
    bool SetUnicastLocked(long unicast)
    {
        if (_awdldUnicastRx >= 0 && unicast > _awdldUnicastRx) _lastUse = DateTime.UtcNow;
        _awdldUnicastRx = unicast;
        return true;
    }

    static readonly Regex AwdldRxData =
        new(@"\| rx action \d+, data (\d+)", RegexOptions.CultureInvariant);
    long _awdldRxData = -1, _awdldUnicastRx = -1;
    static readonly Regex AwdldUnicastRx =
        new(@"\| unicast rx (\d+) \|", RegexOptions.CultureInvariant);

    internal static bool? ParseClientAttachment(string text) => RadioControlParser.ParseClientAttachment(text);
    internal static long? ParseAwdlCount(string text) => RadioControlParser.ParseAwdlCount(text);
    internal static string NormalizeRadioLine(string line) => RadioControlParser.NormalizeRadioLine(line);

    // A failed write of learned settings must not escape the asynchronous
    // process output handler and terminate the service while it owns the card.
    internal static void SaveLearnedRadioSettings(string source, Action save, Action<string> log)
    {
        try { save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"could not save settings learned from the radio ({source}, 0x{e.HResult:X8}): {e.Message}");
        }
    }

    readonly TxStallDetector _txStall = new();
    DateTime _txStallRestartAt = DateTime.MinValue;
    bool _avoid5GHz;
    static readonly TimeSpan TxStallCooldown = AwdlChannelPolicy.TxStallCooldown;

    /// <summary>The channel to restart on after a stall, or 0 to leave the radio alone.</summary>
    internal static int TxStallChannel(int channel, int startChannel, int pinChannel, bool again) =>
        AwdlChannelPolicy.TxStallChannel(channel, startChannel, pinChannel, again);

    readonly RxDeafDetector _rxDeaf = new();

    void OnRadioLine(string line, int generation)
    {
        Say("radio: " + line);
        var text = NormalizeRadioLine(line);
        NoteRadioScan(text);
        var events = RadioControlParser.ParseLine(line);
        foreach (var ev in events)
            DispatchRadioEvent(ev, generation);
    }

    void DispatchRadioEvent(RadioControlEvent ev, int generation)
    {
        // Off-bus fault applies even from a stopping radio so the card is not handed back unchecked (#338).
        if (ev is RadioFaultEvent { Kind: "off_bus" })
        {
            lock (_lock)
                if (!_cfg.CardOffBus) { _cfg.CardOffBus = true; _cfg.Save(); }
            return;
        }
        if (generation != Volatile.Read(ref _launchGen)) return;

        switch (ev)
        {
            case RadioFactoryMacEvent macEv:
                lock (_lock)
                    if (_wanted && generation == _launchGen && _takenCard is { } card &&
                        card.Profile.Module().Traits.ReportsFirmwareMac &&
                        (_cfg.HardwareMac != macEv.Mac || _cfg.HardwareMacCard != card.InstanceId))
                    {
                        _cfg.HardwareMac = macEv.Mac;
                        _cfg.HardwareMacCard = card.InstanceId;
                        SaveLearnedRadioSettings("hardware-mac", _cfg.Save, Say);
                    }
                break;

            case RadioClientEvent clientEv:
                lock (_lock)
                {
                    if (generation != _launchGen) return;
                    _awdlAttached = clientEv.Attached;
                    ++_awdlPipeVersion;
                    Monitor.PulseAll(_lock);
                }
                break;

            case RadioReadyEvent:
            {
                bool bootScan, bootBackground;
                lock (_lock)
                {
                    if (!_wanted || generation != _launchGen) return;
                    _txStall.Reset();
                    _rxDeaf.Reset();
                    if (State != RadioState.On) _lastUse = DateTime.UtcNow;
                    State = RadioState.On;
                    if (_cfg.CardOffBus) { _cfg.CardOffBus = false; _cfg.Save(); }
                    Monitor.PulseAll(_lock);
                    bootScan = _wantBootScan;
                    bootBackground = _pendingConnect is null;
                    _wantBootScan = false;
                    if (bootScan) _wifiDownSince = DateTime.MinValue;
                }
                Publish();
                if (bootScan) WifiScan(background: bootBackground);
                break;
            }

            case RadioFaultEvent { Kind: "bringup_failed" } bringup:
                lock (_lock) _detail = bringup.Detail;
                break;

            case RadioFaultEvent { Kind: "early_firmware" }:
                lock (_lock)
                    if (Chip.Traits.EarlyFirmwareFault &&
                        DateTime.UtcNow - _startedAt <= TimeSpan.FromSeconds(30))
                        _earlyFirmwareError = true;
                break;

            case RadioStatsEvent stats:
                HandleRadioStats(stats, generation);
                break;

            case RadioPeerEvent peer:
                HandlePeerEvent(peer, generation);
                break;

            case RadioChannelStateEvent chState:
                HandleChannelState(chState, generation);
                break;

            case RadioWifiYieldEvent yieldEv:
                lock (_lock) _yieldUntil = DateTime.UtcNow + (yieldEv.On ? YieldGrace * 2 : YieldGrace);
                break;

            case RadioWifiEvent wifiEv:
                HandleWifiEvent(wifiEv, generation);
                break;

            case RadioBssEvent bss:
                lock (_lock)
                    if (generation == _launchGen && _wanted)
                        _scanPending.Add(new(bss.Ssid, bss.Bssid, bss.Channel, bss.Dbm, bss.Security));
                break;

            case RadioScanEvent scan:
                HandleScanEvent(scan, generation);
                break;
        }
    }

    void HandleRadioStats(RadioStatsEvent stats, int generation)
    {
        if (stats is { TxSubmitted: { } submitted, TxDone: { } done, TxFailed: { } failed })
        {
            int restartOn = 0;
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                if (_wanted && generation == _launchGen && State == RadioState.On && _txStall.Observe(submitted, done, failed, now))
                {
                    _txStall.Reset();
                    var again = now - _txStallRestartAt < TxStallCooldown;
                    restartOn = TxStallChannel(_channel, _cfg.StartChannel, _cfg.PinChannel, again);
                    if (restartOn != 0) _txStallRestartAt = now;
                    if (again && restartOn != 0)
                    {
                        _avoid5GHz = true;
                        ++_moveGen;
                        _peerChannel = 0;
                        _cfg.PeerChannel = 0;
                        SaveLearnedRadioSettings("transmit stall", _cfg.Save, Say);
                        Say($"radio: transmit stalled again on channel {_channel}; staying on channel {restartOn}");
                    }
                    else if (!again)
                    {
                        Say($"radio: transmit stalled: {submitted - done - failed} frames without a TX status for {TxStallDetector.Limit.TotalSeconds:0} s; restarting the radio");
                    }
                    else Say("radio: transmit stalled again within two minutes of a restart; leaving it");
                }
            }
            if (restartOn != 0) _ = Task.Run(() => Relaunch(restartOn));
        }
        if (stats.RxToUs is not null || stats.RxAwdl is not null)
        {
            lock (_lock)
            {
                if (generation == _launchGen)
                {
                    var now = DateTime.UtcNow;
                    if (stats.RxToUs is { } toUs)
                    {
                        if (toUs > _rxToUs) { _lastData = now; _lastUse = now; }
                        _rxToUs = toUs;
                    }
                    if (stats.RxAwdl is { } awdl)
                    {
                        if (awdl > _rxAwdl) _lastAwdlHeard = now;
                        _rxAwdl = awdl;
                    }
                }
            }
        }

        if (stats.RxFrames is { } heard)
        {
            bool changed;
            lock (_lock)
            {
                changed = generation == _launchGen && State == RadioState.On && Chip.Kind == ChipKind.Mt792x &&
                          _rxDeaf.Observe(heard, _channel, DateTime.UtcNow);
                if (changed)
                    Say(_rxDeaf.Deaf
                        ? "radio: the card is running but has not received a single frame; if there is Wi-Fi nearby it is stuck: " +
                          "shut the PC down, cut its power for a minute, then start it again (#403)"
                        : "radio: the card receives frames again");
            }
            if (changed) Publish();
        }
    }

    void HandlePeerEvent(RadioPeerEvent peer, int generation)
    {
        if (peer.Country is { Length: 2 } country && country != _cfg.Country)
        {
            lock (_lock)
            {
                _cfg.Country = country;
                SaveLearnedRadioSettings(peer.Source, _cfg.Save, Say);
            }
            Publish();
        }
        if (peer.Sequence is { } seq && seq.Contains(149))
            Saw149(peer.Source);

        if (peer.Channel is 44 or 149)
        {
            var ch = peer.Channel.Value;
            int moveGen;
            lock (_lock)
            {
                if (_cfg.PinChannel != 0 || generation != _launchGen) return;
                if (ch == 149) Saw149(peer.Source);
                if (_avoid5GHz) return;
                if (_peerChannel != ch)
                {
                    _peerChannel = ch;
                    _peerChannelSince = DateTime.UtcNow;
                }
                moveGen = ++_moveGen;
                if (_channel == ch)
                {
                    _cfg.PeerChannel = ch;
                    SaveLearnedRadioSettings(peer.Source, _cfg.Save, Say);
                    return;
                }
            }
            _ = Task.Run(() => MoveWhenIdle(ch, (moveGen, generation)));
        }
    }

    void HandleChannelState(RadioChannelStateEvent chState, int generation)
    {
        if (chState.Active)
        {
            lock (_lock) _channelOpen = true;
            return;
        }
        int passiveCh;
        lock (_lock)
        {
            if (_cfg.PinChannel != 0 || generation != _launchGen) return;
            passiveCh = _channel;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            int moveGen;
            lock (_lock)
            {
                if (_cfg.PinChannel != 0 || !PassiveChannelFallback(generation, passiveCh)) return;
                moveGen = _moveGen;
            }
            var backTo = _cfg.StartChannel;
            Relaunch(backTo, prepareChannelMove: () =>
            {
                if (!PassiveChannelFallback(generation, passiveCh)) return null;
                return StageAutomaticChannelLearning(_cfg, 0, (moveGen, generation), (_moveGen, _launchGen), () =>
                {
                    _peerChannel = 0;
                    ++_moveGen;
                    Say($"channel {passiveCh} stayed passive: back to {backTo}");
                });
            });
        });
    }

    void HandleWifiEvent(RadioWifiEvent wifiEv, int generation)
    {
        if (wifiEv.State == "unsupported")
        {
            var reason = wifiEv.UnsupportedReason ?? "";
            string ssid;
            bool fallback;
            lock (_lock)
            {
                ssid = _staSsid;
                _wifiError = "unsupported-network:" + reason;
                fallback = !_userChose && ssid != "" && EffectiveMode() == NetMode.Concurrent;
                if (fallback)
                {
                    _cfg.UnsupportedNetworks[ssid] = new UnsupportedNetwork { Reason = reason, SeenUtc = DateTime.UtcNow };
                    SaveLearnedRadioSettings("wifi-unsupported", _cfg.Save, Say);
                    _fallbackReason = reason;
                }
            }
            Say($"Wi-Fi: \"{ssid}\" cannot be joined beside AirDrop ({reason})" +
                (fallback ? "; giving the card back to Windows, AirDrop runs on demand" : ""));
            if (fallback) _ = Task.Run(() => Stop("unsupported Wi-Fi security", giveBack: true));
            Publish();
            return;
        }

        var value = wifiEv.State;
        string? rescan = null;
        lock (_lock)
        {
            if (generation != _launchGen || !_wanted) return;
            _runningStationConnected = value == "connected";
            Monitor.PulseAll(_lock);
            if (_wifi != value)
            {
                _stationVersion++;
                _stationRecorded = false;
            }
            if (value == "connected")
            {
                if (_wifi != "connected") _connectedAt = DateTime.UtcNow;
                _wifiDownSince = DateTime.MaxValue;
                _wifiError = "";
                _mtkBackgroundScans = 0;
            }
            else
            {
                _connectedAt = DateTime.MaxValue;
                if (_wifi == "connected" || _wifiDownSince == DateTime.MaxValue) _wifiDownSince = DateTime.UtcNow;
            }
            _wifi = value;
            if (value == "failed" && _runningStation is { } failed && ReferenceEquals(failed, _net))
            {
                var now = DateTime.UtcNow;
                var key = (failed.Ssid, failed.Bssid.ToUpperInvariant(), failed.Channel);
                if (failed.Bssid != "" && (!_failedAccessPoints.TryGetValue(key, out var until) || until <= now))
                    _failedAccessPoints[key] = now + WifiSelection.FailedApCooldown;
                if (_runningJoinOrigin != JoinOrigin.Automatic && !_userOff && !_scanBusy &&
                    _pendingConnect is null && now - _scanAt > StaleScan)
                {
                    _pendingConnect = (failed.Ssid, null, null, _runningJoinOrigin, true);
                    rescan = failed.Ssid;
                }
            }
        }
        Publish();
        if (rescan is { } retry)
        {
            Say($"Wi-Fi: joining \"{retry}\" failed; scanning for it again");
            WifiScan(retry);
        }
    }

    void HandleScanEvent(RadioScanEvent scan, int generation)
    {
        if (scan.Frames is { } scanned)
        {
            lock (_lock)
                if (generation == _launchGen) _rxDeaf.Scanned(scanned);
        }
        if (scan.State == "done")
        {
            lock (_lock)
            {
                if (generation != _launchGen || !_wanted) return;
                var on24 = _caps.StationOn24GHz;
                _scan = _scanPending.Where(ap => WifiSelection.Supports(ap, on24)).ToList();
                _scanPending = [];
                _scanBusy = false;
                _mtkBackgroundScanSsid = null;
                _scanAt = DateTime.UtcNow;
                foreach (var key in _failedAccessPoints.Where(p => p.Value <= _scanAt).Select(p => p.Key).ToArray())
                    _failedAccessPoints.Remove(key);
            }
            Publish();
            _ = Task.Run(AfterScan);
        }
        else if (scan.State == "interrupted")
        {
            string? pendingSsid = null;
            lock (_lock)
            {
                _scanPending = [];
                _scanBusy = false;
                _scanAt = DateTime.UtcNow;
                if (_mtkBackgroundScanSsid is { } hidden) _hiddenProbed.Remove(hidden);
                _mtkBackgroundScanSsid = null;
                if (scan.Reason == "air-drop")
                {
                    pendingSsid = _pendingConnect?.Ssid;
                }
                else if (_pendingConnect is not null)
                {
                    _pendingConnect = null;
                    _pendingScans = 0;
                    _wifiError = "could not return to the AirDrop channel during the scan";
                }
            }
            Publish();
            if (pendingSsid is not null) WifiScan(pendingSsid);
        }
    }
}
