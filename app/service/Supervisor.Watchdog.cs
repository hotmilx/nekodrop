// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{
    const uint DeviceNotifyCallback = 2;
    const uint PbtApmResumeAutomatic = 0x0012;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    static extern uint PowerRegisterSuspendResumeNotification(
        uint flags,
        [In] ref DeviceNotifySubscribeParameters recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    readonly object _powerLock = new();
    readonly SemaphoreSlim _wakeSignal = new(0, 1);
    DeviceNotifyCallbackRoutine? _powerCallback;
    IntPtr _powerNotifyHandle;
    long _powerResumeTicks;

    void RegisterPowerNotification()
    {
        lock (_powerLock)
        {
            if (_cts.IsCancellationRequested || _powerNotifyHandle != IntPtr.Zero) return;
            var callback = new DeviceNotifyCallbackRoutine(OnPowerEvent);
            _powerCallback = callback;
            var parameters = new DeviceNotifySubscribeParameters
            {
                Callback = Marshal.GetFunctionPointerForDelegate(callback),
                Context = IntPtr.Zero,
            };
            try
            {
                var rc = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, ref parameters, out var handle);
                if (rc != 0)
                {
                    _powerCallback = null;
                    Say($"power: could not register suspend/resume notification (error {rc}); using watchdog fallback");
                    return;
                }
                _powerNotifyHandle = handle;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                _powerCallback = null;
                Say($"power: could not register suspend/resume notification ({e.Message}); using watchdog fallback");
            }
        }
    }

    void UnregisterPowerNotification()
    {
        lock (_powerLock)
        {
            var handle = _powerNotifyHandle;
            _powerNotifyHandle = IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
                try { PowerUnregisterSuspendResumeNotification(handle); }
                catch (Exception e) { Say("power: could not unregister suspend/resume notification: " + e.Message); }
            }
            _powerCallback = null;
        }
    }

    uint OnPowerEvent(IntPtr context, uint type, IntPtr setting)
    {
        if (type == PbtApmResumeAutomatic)
        {
            Volatile.Write(ref _powerResumeTicks, DateTime.UtcNow.Ticks);
            if (_wakeSignal.CurrentCount == 0)
            {
                try { _wakeSignal.Release(); }
                catch (SemaphoreFullException) { }
            }
        }
        return 0;
    }

    async Task Watchdog(CancellationToken ct)
    {
        try { await WatchdogLoop(ct); }
        finally { UnregisterPowerNotification(); }
    }

    async Task WatchdogLoop(CancellationToken ct)
    {
        var lastRound = DateTime.UtcNow;
        var lastWakeHandledAt = DateTime.MinValue;
        bool wakePending = false;
        var wakeSince = DateTime.MinValue;
        int wakeGen = -1;
        while (!ct.IsCancellationRequested)
        {
            try { await _wakeSignal.WaitAsync(2000, ct); }
            catch (OperationCanceledException) { break; }
            // A 2 s wait that took far longer (fallback) or an OS resume notification:
            // Windows slept. Keep wakePending sticky only while _launchGate is busy,
            // and drop it if a fresh post-wake launch has already started so a radio
            // in Starting after resume is never restarted a second time.
            var roundNow = DateTime.UtcNow;
            var powerResumeTicks = Interlocked.Exchange(ref _powerResumeTicks, 0);
            DateTime? wakeMark = null;
            if (powerResumeTicks != 0)
            {
                var resumeAt = new DateTime(powerResumeTicks, DateTimeKind.Utc);
                if (resumeAt - lastWakeHandledAt > TimeSpan.FromSeconds(5)) wakeMark = resumeAt;
            }
            if (wakeMark is null && roundNow - lastRound > TimeSpan.FromSeconds(30) &&
                roundNow - lastWakeHandledAt > TimeSpan.FromSeconds(5))
                wakeMark = lastRound;
            if (wakeMark is DateTime wakeBoundary)
            {
                DateTime startedAt;
                int gen;
                RadioState state;
                bool wanted, cardOffBus;
                lock (_lock)
                {
                    startedAt = _startedAt;
                    gen = _launchGen;
                    state = State;
                    wanted = _wanted;
                    cardOffBus = _cfg.CardOffBus;
                }
                // Discard wake notifications while off/idle (except #338 off-bus recovery check).
                if (((wanted && state != RadioState.Off) || (!wanted && cardOffBus)) && startedAt <= wakeBoundary)
                {
                    wakePending = true;
                    wakeSince = wakeBoundary;
                    wakeGen = gen;
                }
            }
            lastRound = roundNow;
            if (wakePending)
            {
                lock (_lock)
                    if ((!_wanted && !_cfg.CardOffBus) ||
                        (_wanted && State == RadioState.Off) ||
                        _launchGen != wakeGen ||
                        (_startedAt != DateTime.MaxValue && _startedAt > wakeSince))
                        wakePending = false;
            }
            if (!_wanted)
            {
                // Sleep or a fast-startup shutdown may have cut the card's power and revived it.
                if (wakePending && _cfg.CardOffBus)
                    Stop("Windows woke from sleep; checking the card again", giveBack: true, background: true);
                wakePending = false;
                RecheckReturnedWifi(WlanBackup.NativeInterfacePresent);
                continue;
            }
            bool retained;
            lock (_lock)
            {
                // The launch gate owner is reconciling awdld; a missing endpoint is expected.
                if (_stationModeEpoch == _wifiEpoch) continue;
                retained = _stationRetained && _cfg.Mode == NetMode.Off;
                if (retained && (wakePending || !LiveStation()))
                {
                    wakePending = false;
                    Stop("retained station is no longer available", giveBack: true, background: true);
                    continue;
                }
            }
            if (retained)
            {
                if (DateTime.UtcNow - _probeAt >= TimeSpan.FromSeconds(15))
                {
                    _probeAt = DateTime.UtcNow;
                    try { await ProbeGateway(); } catch (Exception e) { Say("gateway probe: " + e.Message); }
                }
                continue;
            }
            if (wakePending && State is RadioState.On or RadioState.Error or RadioState.Starting && _launchGate.CurrentCount > 0)
            {
                wakePending = false;
                Say("Windows woke from sleep; restarting the radio");
                _restarts = 0;
                lock (_lock) { _probeFails = 0; _rejoinAsked = false; }
                lastWakeHandledAt = DateTime.UtcNow;
                Relaunch(_channel == 0 ? _cfg.StartChannel : _channel);
                lastRound = DateTime.UtcNow;
                continue;
            }
            // Snapshots: Relaunch swaps the processes on another thread (Codex review #11).
            var radio = _radio;
            var awdld = _awdld;
            var radioDown = radio is null || radio.HasExited;
            var awdldDown = State is RadioState.On or RadioState.Error && (awdld is null || awdld.HasExited);
            // A radio that never says "ready" would hold Starting for good (Codex review #12).
            var startStuck = State == RadioState.Starting && _launchGate.CurrentCount > 0 &&
                             DateTime.UtcNow - _startedAt > TimeSpan.FromSeconds(60);
            if (_scanBusy && DateTime.UtcNow - _scanStartedAt > TimeSpan.FromSeconds(30))
                lock (_lock) { _scanBusy = false; _scanPending = []; }
            // A radio that gave up after the 10 s launch wait (MT7922 #239: 24 s locking
            // DMA pages, then "bring-up failed") left Starting held until the 60 s limit.
            var startFailed = State == RadioState.Starting && radio is not null && radio.HasExited;
            if ((radioDown || awdldDown || startStuck) && (State != RadioState.Starting || startStuck || startFailed) &&
                _launchGate.CurrentCount > 0)
            {
                bool firmwareFault;
                lock (_lock)
                {
                    firmwareFault = _earlyFirmwareError;
                    if (firmwareFault) _holdFirmwareRetry = true;
                }
                if (firmwareFault)
                {
                    Stop("firmware error during startup; restoring the Windows driver", giveBack: true);
                    lock (_lock)
                    {
                        State = RadioState.Error;
                        _detail = "The Wi-Fi firmware stopped during startup. Select Retry to try again.";
                    }
                    Publish();
                    continue;
                }
                // Off the PCIe bus (#338): seven more starts could not bring it back, and
                // the vendor's driver froze Windows on it. Only a power cut helps.
                if (OffBus(_detail))
                {
                    lock (_lock)
                    {
                        _holdFirmwareRetry = true;
                        _cfg.CardOffBus = true;
                        _cfg.Save();
                    }
                    Stop("the card is off the PCIe bus", giveBack: true);
                    continue;
                }
                // Out of contiguous DMA memory (#30): six restarts 2.7 s apart all failed
                // the same way, while a start 16 s or 90 s later worked. Back off 5, 10, 20,
                // 30, 30 s before each restart, so Windows has time to free memory; every
                // other failure restarts at once as before.
                // The MT7902 reports the same transient condition using a different
                // diagnostic (#52): it needs lockable pages below 4 GiB.
                var dmaShortage = _detail.Contains("out of DMA memory", StringComparison.OrdinalIgnoreCase) ||
                                  _detail.Contains("DMA memory below 4 GiB: only", StringComparison.OrdinalIgnoreCase) ||
                                  // MT7921/MT7922 (#239): 391 pages at one start, 43874 four seconds later.
                                  _detail.Contains("lockable 4 KiB pages below 4 GiB", StringComparison.OrdinalIgnoreCase);
                if (dmaShortage && _restarts < 5)
                {
                    if (_retryAt == DateTime.MinValue)
                    {
                        var wait = TimeSpan.FromSeconds(Math.Min(30, 5 << _restarts));
                        _retryAt = DateTime.UtcNow + wait;
                        Say($"the radio found no contiguous DMA memory; trying again in {wait.TotalSeconds:0} s");
                        continue;
                    }
                    if (DateTime.UtcNow < _retryAt) continue;
                }
                _retryAt = DateTime.MinValue;
                if (++_restarts > 5)
                {
                    if (dmaShortage) lock (_lock) _dmaHoldUntil = DateTime.UtcNow + TimeSpan.FromSeconds(60);
                    Say("the radio keeps failing; giving the card back");
                    Stop("too many failures", giveBack: true);
                    lock (_lock) { State = RadioState.Error; _detail = "the radio keeps failing"; }
                    Publish();
                    continue;
                }
                Say(startStuck ? "the radio never became ready; restarting" : "a daemon stopped; restarting");
                Relaunch(_channel == 0 ? _cfg.StartChannel : _channel);
            }
            else if (State == RadioState.On && DateTime.UtcNow - _startedAt > TimeSpan.FromMinutes(2))
            {
                _restarts = 0;
            }
            // Wi-Fi down for a while: look for a known network to join.
            var now = DateTime.UtcNow;
            var mtk = Chip.Traits.SlowScan;
            // A full MT792x scan takes the radio away from AWDL for ~10 seconds
            // (#54, #56). Don't start automatic retries during a transfer; if
            // no network joins, back off instead of breaking sync every 40 s.
            // An explicit Wi-Fi scan or connect is still available in the UI.
            var scanDelay = mtk ? Math.Min(300, 30 << Math.Min(_mtkBackgroundScans, 4)) : 30;
            if (EffectiveMode() == NetMode.Concurrent && State == RadioState.On && !_userOff && _wifi != "connected" &&
                !_scanBusy && now - _wifiDownSince > TimeSpan.FromSeconds(20) &&
                now - _scanAt > TimeSpan.FromSeconds(scanDelay) &&
                (!mtk || (now - _lastUse > TimeSpan.FromSeconds(10) &&
                          _known.All().Any(k => k is { HasKey: true, AutoConnect: true }))) &&
                !Wlan.WiredUp())
            {
                if (mtk && _mtkBackgroundScans < 4) _mtkBackgroundScans++;
                WifiScan(background: true);
            }
            lock (_lock)
            {
                now = DateTime.UtcNow;
                var quick = _quickReleaseAt != DateTime.MinValue && now >= _quickReleaseAt;
                if (quick) _quickReleaseAt = DateTime.MinValue;
                if (_wanted && EffectiveMode() == NetMode.OnDemand && State == RadioState.On &&
                    ((quick && _cfg.QuickReleaseOnDemand) || now - _lastUse > TimeSpan.FromSeconds(_cfg.IdleSeconds)))
                {
                    var quickHandBack = quick && _cfg.QuickReleaseOnDemand;
                    _passiveWake.BeginHandBack(Stopwatch.GetTimestamp(), quickHandBack);
                    Stop(quickHandBack ? "transfer done (quick release)" : "idle", giveBack: true, background: true);
                    continue;
                }
            }
            bool quietFallback;
            (int Move, int Radio) generation;
            lock (_lock)
            {
                generation = (_moveGen, _launchGen);
                quietFallback = _launchGate.CurrentCount > 0 && QuietChannelFallback(DateTime.UtcNow, out _);
            }
            if (quietFallback)
            {
                var moved = Relaunch(149, prepareChannelMove: () =>
                {
                    var now = DateTime.UtcNow;
                    if (!QuietChannelFallback(now, out var silence)) return null;
                    return StageAutomaticChannelLearning(_cfg, 149, generation, (_moveGen, _launchGen), () =>
                    {
                        _peerChannel = 149;
                        _peerChannelSince = DateTime.UtcNow;
                        ++_moveGen;
                        Say($"channel 44: no AWDL frame for {silence.TotalSeconds:0} s; back to 149, which every peer visits (#186)");
                    });
                });
                if (moved) continue;
            }
            if (DateTime.UtcNow - _probeAt >= TimeSpan.FromSeconds(15))
            {
                _probeAt = DateTime.UtcNow;
                try { await ProbeGateway(); } catch (Exception e) { Say("gateway probe: " + e.Message); }
            }
        }
    }

    void RecheckReturnedWifi(Func<string, bool> interfacePresent)
    {
        WifiReconnect reconnect;
        lock (_lock)
        {
            if (_cts.IsCancellationRequested || _wanted || _stoppingEpoch == _wifiEpoch ||
                _wifiReconnect is not { } pending || pending.Epoch != _wifiEpoch ||
                !pending.Completion.IsCompleted || pending.Confirmed) return;
            reconnect = pending;
        }

        // The OEM driver may finish enumerating after the reconnect task returned.
        // Probe without the state lock; a manual wake may start a newer generation.
        if (!interfacePresent(reconnect.InstanceId)) return;
        lock (_lock)
        {
            if (_cts.IsCancellationRequested || _wanted || reconnect.Epoch != _wifiEpoch ||
                !ReferenceEquals(_wifiReconnect, reconnect)) return;
            _wifiReconnect = reconnect with { PresentOnRecheck = true };
        }
        Say("Wi-Fi: Windows WLAN interface appeared after the reconnect attempt");
    }

    /* ----------------------------------------------------------- gateway probe */

    StationDns? _stationDns;
    DateTime _probeAt = DateTime.MinValue, _connectedAt = DateTime.MaxValue, _scanStartedAt = DateTime.MinValue;
    System.Net.IPAddress? _probeGateway;
    DateTime _rejoinAt = DateTime.MinValue;
    /// <summary>Until when the station is paused for AirDrop ("event: wifi-yield"), plus a grace period.</summary>
    DateTime _yieldUntil = DateTime.MinValue;
    static readonly TimeSpan YieldGrace = TimeSpan.FromSeconds(30);
    int _probeFails;
    bool _gatewayAnswered, _rejoinAsked;
    /// <summary>Gateways that answered a ping at least once since the service started.
    /// A rejoin or a radio restart used to forget it, so a link that came back
    /// broken was never judged again (long idle: no internet until a reboot).</summary>
    readonly HashSet<System.Net.IPAddress> _pingingGateways = [];

    /// <summary>
    /// The link can look connected while nothing comes back from the access
    /// point (hardware, 2026-11-17: Windows lost the internet with the station
    /// still "connected"). Every 15 s the gateway on the "nekodrop" adapter is
    /// pinged; four misses in a row (a minute) make the station join again, and
    /// four more after that restart the radio. A gateway that never answered a
    /// ping since the join is not judged (some routers drop ICMP).
    /// </summary>
    async Task ProbeGateway()
    {
        bool connected, wanted;
        Wlan.Network? station;
        int stationVersion;
        Guid? stationTapId;
        lock (_lock)
        {
            // Not judged when the user turned Wi-Fi off or no station is set up (round 2 #11).
            wanted = (_stationRetained || EffectiveMode() == NetMode.Concurrent && State == RadioState.On) &&
                     !_userOff && _staSsid != "";
            connected = wanted && _wifi == "connected";
            station = _runningStationConnected ? _runningStation : null;
            stationVersion = _stationVersion;
            stationTapId = _cfg.StationTapId;
        }
        if (!wanted)
        {
            _connectedAt = DateTime.MaxValue;
            _probeFails = 0;
            _gatewayAnswered = _rejoinAsked = false;
            return;
        }
        if (!connected)
        {
            _connectedAt = DateTime.MaxValue;
            // A rejoin that never gets the link back escalates on its own clock (round 2 #10).
            if (_rejoinAsked && DateTime.UtcNow - _rejoinAt > TimeSpan.FromSeconds(90))
            {
                Say("Wi-Fi did not come back after joining again; restarting the radio");
                _probeFails = 0;
                _rejoinAsked = false;
                _ = Task.Run(() => Relaunch(_channel == 0 ? _cfg.StartChannel : _channel));
                return;
            }
            // The rejoin we asked for disconnects briefly: keep the episode, so a
            // join that stays broken still escalates (Codex review #15).
            if (!_rejoinAsked)
            {
                _probeFails = 0;
                _gatewayAnswered = false;
            }
            return;
        }
        if (_connectedAt == DateTime.MaxValue) _connectedAt = DateTime.UtcNow;
        if (DateTime.UtcNow - _connectedAt < TimeSpan.FromSeconds(20)) return; /* DHCP first */
        lock (_lock)
            if (DateTime.UtcNow < _yieldUntil) return; /* paused for AirDrop, not judged */
        var adapter = stationTapId is Guid tapId ? StationTap.Find(tapId) : null;
        var props = adapter?.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
            ? adapter.GetIPProperties() : null;
        static bool V4(System.Net.IPAddress a) =>
            a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.Equals(System.Net.IPAddress.Any);
        var gateway = props?.GatewayAddresses.Select(g => g.Address).FirstOrDefault(V4);
        var source = props?.UnicastAddresses.Select(u => u.Address).FirstOrDefault(V4);
        if (gateway is null || source is null)
        {
            // No DHCP gateway long after the join is a failure too (Codex review #18).
            if (DateTime.UtcNow - _connectedAt > TimeSpan.FromSeconds(90)) Failed("no gateway from DHCP");
            return;
        }
        if (!gateway.Equals(_probeGateway))
        {
            // Another network or router: its ICMP behaviour is learned afresh (Codex review #19).
            _probeGateway = gateway;
            _gatewayAnswered = false;
            _probeFails = 0;
        }
        (_stationDns ??= new StationDns(Say)).Check(adapter!, source, _connectedAt);
        var answered = false;
        for (int i = 0; i < 3 && !answered; i++)
            answered = await Task.Run(() => Icmp.Ping(source, gateway, 1000));
        if (answered)
        {
            if (_probeFails >= 4) Say($"the gateway {gateway} answers again");
            _probeFails = 0;
            _gatewayAnswered = true;
            _pingingGateways.Add(gateway);
            _rejoinAsked = false;
            if (station is not null)
                lock (_lock)
                    if (!_stationRecorded && stationVersion == _stationVersion && _wanted && !_userOff &&
                        _runningStationConnected && _wifi == "connected" &&
                        ReferenceEquals(station, _net) && ReferenceEquals(station, _runningStation))
                    {
                        // Authentication alone is not success: DHCP/TAP and the
                        // source-bound IPv4 gateway also have to work. Routers
                        // that filter ICMP keep working but do not get a new rank.
                        bool manual = ReferenceEquals(station, _pendingManualSuccess);
                        _known.ConfirmConnection(station.Ssid, manual, DateTime.UtcNow);
                        if (manual) _pendingManualSuccess = null;
                        _stationRecorded = true;
                        _failedAccessPoints.Remove((station.Ssid, station.Bssid.ToUpperInvariant(), station.Channel));
                    }
            return;
        }
        /* A router that drops ICMP is not judged; one that answered before is. */
        if (!_gatewayAnswered && !_pingingGateways.Contains(gateway)) return;
        Failed($"the gateway {gateway} does not answer", rememberedOnly: !_gatewayAnswered);
    }
}
