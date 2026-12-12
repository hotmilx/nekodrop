// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

/// <summary>
/// Owns the card and the two daemons: the user-mode radio (nekodrop-radio for
/// Intel, nekodrop-radio-rtl for Realtek RTL8852CE) and awdld (winawdl's AWDL
/// daemon). Channel policy, after
/// ForbiddenItlwm 0.6.0: start on 6, where every country allows AWDL; when a
/// peer's channel sequence names 44 or 149 and its country is known, restart
/// there (the move waits until nothing is transferring); fall back to 6 if
/// the 5 GHz channel stays passive.
/// </summary>
public sealed partial class Supervisor : IDisposable
{
    public enum RadioState { Off, Starting, On, Error }

    readonly string _root = AppContext.BaseDirectory;
    readonly object _lock = new();
    readonly ServiceConfig _cfg = ServiceConfig.Load();
    /// <summary>The card being driven, for the settings ("Intel AX200"), "" when none was found.</summary>
    string _cardLabel = "";
    Process? _radio, _awdld;
    int _channel;
    /// <summary>The network last read from Windows; once the card is ours the WLAN service sees nothing.</summary>
    Wlan.Network? _net;
    string _wifi = "";
    /* Wi-Fi management (the list, connect, forget, auto-connect) */
    readonly KnownNetworks _known = KnownNetworks.Load();
    List<WifiSelection.AccessPoint> _scan = [], _scanPending = [];
    bool _scanBusy, _wantBootScan, _channelOpen;
    /// <summary>The running radio process is in the middle of a Wi-Fi scan (its own scan-started /
    /// scan-done lines, whatever the launch generation): KillDaemons waits for it on MT792x.</summary>
    bool _radioScanning;
    int _launchGen;
    DateTime _scanAt = DateTime.MinValue, _wifiDownSince = DateTime.UtcNow;
    bool _userChose, _userOff;
    string _staSsid = "", _wifiError = "";
    enum JoinOrigin { Inherited, Manual, Automatic }
    (string Ssid, string? Password, bool? Auto, JoinOrigin Origin, bool Retry)? _pendingConnect;
    readonly Dictionary<(string Ssid, string Bssid, int Channel), DateTime> _failedAccessPoints = [];
    Wlan.Network? _runningStation;
    Wlan.Network? _pendingManualSuccess;
    JoinOrigin _joinOrigin, _runningJoinOrigin;
    bool _wifiJoinQueued, _stationRecorded, _runningStationConnected, _runningUserChose;
    int _stationVersion;
    int _pendingScans; // scans that missed the pending network so far
    int _mtkBackgroundScans; // repeated MT792x off-channel scans while Wi-Fi is down
    string? _mtkBackgroundScanSsid;
    readonly HashSet<string> _hiddenProbed = [];
    static readonly TimeSpan StaleScan = TimeSpan.FromSeconds(20);
    string _detail = "";
    volatile bool _wanted;
    int _queuedStart = -1, _stoppingEpoch = -1;
    int _quitHandBackEpoch = -1, _handBackBindRetryEpoch = -1;
    bool _wakeAfterQuitHandBack;
    int _stationModeEpoch = -1;
    long _awdlPipeVersion;
    bool _stationRetained, _awdlAttached, _awdlHe80;
    bool _vendorDriverReturned, _modeNeedsSave;
    /// <summary>The card already told that its vendor has no driver in the store (said once).</summary>
    string? _noVendorDriverSaid;
    Card.Info? _takenCard;
    // Keep the snapshot across radio restarts while Windows does not own this card.
    (string InstanceId, bool Enabled)? _windowsRadioBeforeTake;
    /// <summary>The give-back task restores Windows' profiles and may retry through PnP.</summary>
    sealed record WifiReconnect(int Epoch, string InstanceId, Task<bool> Completion, bool PresentOnRecheck = false)
    {
        public bool Confirmed => PresentOnRecheck || (Completion.IsCompletedSuccessfully && Completion.Result);
    }
    WifiReconnect? _wifiReconnect;
    /// <summary>Invalidates a give-back task when a new start/stop begins.</summary>
    int _wifiEpoch;
    /// <summary>Cancels a give-back task's DHCP/connect wait when the card changes hands.</summary>
    CancellationTokenSource _wifiCancel = new();
    bool _earlyFirmwareError, _holdFirmwareRetry;
    DateTime _lastUse = DateTime.UtcNow, _lastData = DateTime.UtcNow, _startedAt;
    long _rxToUs, _rxAwdl;
    DateTime _lastAwdlHeard = DateTime.MinValue;
    int _restarts;
    /// <summary>When the next restart may run after the radio found no contiguous DMA memory (#30).</summary>
    DateTime _retryAt = DateTime.MinValue;
    /// <summary>After giving up on DMA memory, automatic wake-ups wait until then (#94).</summary>
    DateTime _dmaHoldUntil = DateTime.MinValue;
    CancellationTokenSource _cts = new();

    public RadioState State { get; private set; } = RadioState.Off;
    public event Action<JsonObject>? Changed;
    public event Action<string>? Log;

    public NetMode Mode => _cfg.Mode;

    /// <summary>
    /// What the card can do, read when the service starts and whenever the card
    /// is taken: the 2 s watchdog and the 15 s gateway probe ask it, and must
    /// not enumerate PCI devices each time. Before a card is seen (or with none)
    /// it is the Intel set, so those paths behave exactly as before the catalog.
    /// </summary>
    AdapterProfile _profile = CardCatalog.ActiveProfiles[0];
    /// <summary>The card's chip module: every card-specific behaviour below asks it (Radio/RadioBackends.cs).</summary>
    IChipModule Chip => _profile.Module();
    AdapterCapabilities _caps = AdapterCapabilities.IntelDefault;

    /// <summary>
    /// The mode the card can run: the user's choice, except Concurrent on a
    /// card whose radio has no station, which runs on demand. For every Intel
    /// card this is _cfg.Mode. The snapshot keeps reporting the user's choice.
    /// </summary>
    NetMode EffectiveMode()
    {
        var mode = CardCatalog.EffectiveMode(_cfg.Mode, _caps);
        /* Concurrent mode cannot join this Wi-Fi (#97): Windows keeps the card, AirDrop runs on demand. */
        return mode == NetMode.Concurrent && _fallbackReason != "" ? NetMode.OnDemand : mode;
    }

    /// <summary>Why Concurrent mode runs on demand this session ("" when it does not): an unsupported network's reason.</summary>
    string _fallbackReason = "";
    static readonly TimeSpan UnsupportedMemory = TimeSpan.FromDays(7);

    /// <summary>The experimental options this card acts on, by their setting names in the snapshot.</summary>
    JsonArray SupportedOptions()
    {
        var supported = CardCatalog.SupportedOptions(_profile);
        return new JsonArray(Enum.GetValues<RadioOptions>()
            .Where(o => o != RadioOptions.None && supported.HasFlag(o))
            .Select(o => (JsonNode)JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(o.ToString()))!).ToArray());
    }

    public JsonObject Snapshot()
    {
        lock (_lock)
        {
            return new JsonObject
            {
                ["event"] = "state",
                ["radio"] = State.ToString().ToLowerInvariant(),
                ["mode"] = _cfg.Mode.ToString().ToLowerInvariant(),
                ["modeChanging"] = _queuedStart == _wifiEpoch || _stoppingEpoch == _wifiEpoch || _stationModeEpoch == _wifiEpoch,
                ["stationRetained"] = _stationRetained,
                // What the card actually runs (#32): an RTL8852CE set to Concurrent runs
                // on demand, and the client's Bluetooth wake-up has to know that.
                ["effectiveMode"] = EffectiveMode().ToString().ToLowerInvariant(),
                ["channel"] = _channel,
                ["country"] = _cfg.Country,
                ["fastUnlock"] = _cfg.FastUnlock,
                ["coexPlan"] = _cfg.CoexPlan,
                ["pinChannel"] = _cfg.PinChannel,
                ["highThroughput"] = _cfg.HighThroughput,
                ["dataPlaneAccel"] = _cfg.DataPlaneAccel,
                ["stationWifi6"] = _cfg.StationWifi6,
                // The experimental options this card's radio acts on; Settings greys out the rest.
                ["supportedOptions"] = SupportedOptions(),
                ["keepWindowsMac"] = _cfg.KeepWindowsMac,
                ["quickReleaseOnDemand"] = _cfg.QuickReleaseOnDemand,
                ["idleSeconds"] = _cfg.IdleSeconds,
                ["card"] = _cardLabel,
                ["manualCard"] = _cfg.ManualCard,
                ["manualModel"] = _cfg.ManualModel,
                ["wifi"] = _wifi,
                ["stationTapId"] = _runningStation is null ? null : _cfg.StationTapId?.ToString(),
                ["detail"] = _detail,
                ["deaf"] = State == RadioState.On && _rxDeaf.Deaf,
                ["ssid"] = _staSsid,
                ["scanning"] = _scanBusy,
                ["wifiError"] = _wifiError,
                ["concurrentFallback"] = _fallbackReason,
                ["networks"] = new JsonArray(_scan.GroupBy(ap => ap.Ssid, StringComparer.Ordinal)
                    .Select(g => g.FirstOrDefault(ap => _runningStationConnected && _runningStation is { } active &&
                                      ap.Ssid == active.Ssid && ap.Bssid.Equals(active.Bssid, StringComparison.OrdinalIgnoreCase))
                                 ?? WifiSelection.ForName(g, _known.SelectionProfile(g.Key)) ?? g.MaxBy(ap => ap.Dbm)!)
                    .OrderByDescending(ap => ap.Dbm).Select(ap =>
                    {
                        var known = _known.Find(ap.Ssid);
                        return (JsonNode)new JsonObject
                        {
                            ["ssid"] = ap.Ssid, ["bssid"] = ap.Bssid, ["channel"] = ap.Channel,
                            ["dbm"] = ap.Dbm, ["security"] = ap.Security,
                            ["saved"] = known is { HasKey: true }, ["auto"] = known?.AutoConnect ?? false,
                            ["connected"] = ap.Ssid == _staSsid && _wifi == "connected",
                        };
                    }).ToArray()),
                ["known"] = new JsonArray(_known.All().Select(k =>
                    (JsonNode)new JsonObject { ["ssid"] = k.Ssid, ["auto"] = k.AutoConnect, ["hidden"] = k.Hidden }).ToArray()),
            };
        }
    }

    void Publish() => Changed?.Invoke(Snapshot());

    /// <summary>Called once when the service starts.</summary>
    public void Boot()
    {
        // A config the radio never read (it deletes it once read) holds the
        // Wi-Fi key: never leave one behind across a restart.
        try { File.Delete(Path.Combine(ServiceConfig.Folder, "run", "sta.conf")); } catch (Exception) { }
        SayHeader();
        _ = Task.Run(WarnIfAirDropPortsReserved);
        _ = Task.Run(SetTapMetric);
        if (!_cfg.PausedAfterQuit && EffectiveMode() == NetMode.Concurrent) Start("boot (concurrent mode)");
        else
        {
            EnsureVendorDriver();
            // Networks lost by an earlier version or a card re-detected outside nekodrop.
            if (Card.Find() is { } target)
            {
                _ = Task.Run(() => WlanBackup.Restore(Say, TimeSpan.FromSeconds(30), target.InstanceId, _cts.Token));
                if (!Card.BoundToProxy(target))
                    _ = Task.Run(() => WlanWake.Sync(Say, target.InstanceId, TimeSpan.FromSeconds(30), _cts.Token));
            }
        }
        RegisterPowerNotification();
        _ = Task.Run(() => Watchdog(_cts.Token));
    }

    DateTime _quickReleaseAt = DateTime.MinValue;
    readonly PassiveWakeGate _passiveWake = new();

    // The watchdog owns an active recovery. Opening the window or receiving a
    // Bluetooth wake must not restart its attempt counter.
    internal static bool WakeCanStart(bool retry, bool retryHold, bool stopping, bool recovering, bool backoff) =>
        !stopping && (retry || (!retryHold && !recovering && !backoff));

    /// <summary>The client wants AirDrop now (opened the window, a phone nearby is sharing).</summary>
    public void Wake(bool retry = false, bool fromBle = false)
    {
        lock (_lock)
        {
            if (_cfg.PausedAfterQuit || _cfg.Mode == NetMode.Off) return;
            var now = DateTime.UtcNow;
            var stopping = _stoppingEpoch == _wifiEpoch && _quitHandBackEpoch != _wifiEpoch;
            var watchdogRecovering = _wanted && State == RadioState.Error;
            var backoff = (_retryAt != DateTime.MinValue && now < _retryAt) || now < _dmaHoldUntil;
            if (!WakeCanStart(retry, _holdFirmwareRetry, stopping, watchdogRecovering, backoff)) return;
            if (fromBle && !retry)
            {
                var recovering = _stoppingEpoch == _wifiEpoch ||
                    (!_wanted && State == RadioState.Error && !_vendorDriverReturned) ||
                    (_wifiReconnect is { } reconnect && reconnect.Epoch == _wifiEpoch && !reconnect.Confirmed);
                if (!_passiveWake.Observe(Stopwatch.GetTimestamp(), recovering)) return;
            }
            // A passive advertisement can request a radio session. Repeated
            // advertisements during that session are not AirDrop activity.
            if (!fromBle) _lastUse = now;
            if (!fromBle) _quickReleaseAt = DateTime.MinValue;
            // Start and a watchdog hand-back share the same state lock.
            Start(fromBle ? "woken by BLE" : "woken by the client", wake: true);
        }
    }

    public void Touch()
    {
        lock (_lock)
        {
            _quickReleaseAt = DateTime.MinValue;
            _lastUse = DateTime.UtcNow;
        }
    }

    /// <summary>An AirDrop transfer finished: release the card soon when on-demand quick release is on (#96).</summary>
    public void TransferDone()
    {
        lock (_lock)
        {
            if (EffectiveMode() == NetMode.OnDemand && State == RadioState.On && _cfg.QuickReleaseOnDemand)
                _quickReleaseAt = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        }
    }

    public void Start(string why) => Start(why, wake: false);

    internal static bool CanSkipStart(bool restart, bool wanted, bool startPending, bool stationModePending, RadioState state) =>
        !restart && wanted && (startPending || stationModePending || state is RadioState.On or RadioState.Starting);

    void Start(string why, bool wake, bool restart = false)
    {
        int epoch;
        lock (_lock)
        {
            if (_cts.IsCancellationRequested || _cfg.PausedAfterQuit || (wake && _cfg.Mode == NetMode.Off)) return;
            if (_quitHandBackEpoch == _wifiEpoch)
            {
                // A quick reopen can request Wi-Fi before the native driver has finished starting.
                _wakeAfterQuitHandBack |= wake;
                return;
            }
            // A window or BLE wake can arrive while the retained station is still waiting
            // for the new awdld to attach. Keep that radio generation and its TAP alive.
            if (CanSkipStart(restart, _wanted, _queuedStart == _wifiEpoch, _stationModeEpoch == _wifiEpoch, State)) return;
            if (wake) _lastUse = DateTime.UtcNow;
            _wanted = true;
            ++_launchGen;
            Monitor.PulseAll(_lock);
            _queuedStart = epoch = ++_wifiEpoch;
            _wifiCancel.Cancel();
            _wifiCancel = new();
            _holdFirmwareRetry = false;
            _restarts = 0;
            _retryAt = DateTime.MinValue;
        }
        // The peer's last channel even without a country (#4: the country only
        // arrives after the move, so every start sat on channel 6 first). On a
        // passive channel the radio waits for a beacon before transmitting, and
        // the 30 s check below falls back to the start channel.
        // A pin wins over everything: a peer's channel must not move the radio away
        // from the channel the user chose (Config.PinChannel).
        var startChannel = _cfg.PinChannel != 0 ? _cfg.PinChannel
            : _cfg.PeerChannel != 0 ? _cfg.PeerChannel : _cfg.StartChannel;
        _ = Task.Run(() => Launch(startChannel, epoch, why));
    }

    public void Stop(string why, bool giveBack) => Stop(why, giveBack, background: false);

    internal static bool CanSkipModeStop(bool wanted, bool stopPending, bool vendorReturned, RadioState state, bool daemonsStopped) =>
        !wanted && (stopPending || (vendorReturned && state == RadioState.Off && daemonsStopped));

    void Stop(string why, bool giveBack, bool background, bool resetCard = false)
    {
        int epoch;
        lock (_lock)
        {
            if (background)
            {
                if (_cts.IsCancellationRequested) return;
                if (CanSkipModeStop(_wanted, _stoppingEpoch == _wifiEpoch, _vendorDriverReturned, State,
                                    _radio is null && _awdld is null)) return;
            }
            _wanted = false;
            _stationRetained = false;
            ++_launchGen; // Ignore firmware output from this session even if a new start arrives before it exits.
            Monitor.PulseAll(_lock);
            _wifiJoinQueued = false;
            _runningStation = null;
            _runningStationConnected = false;
            _pendingManualSuccess = null;
            _stationVersion++;
            bool finishingQuit = _quitHandBackEpoch == _wifiEpoch;
            _stoppingEpoch = epoch = ++_wifiEpoch;
            if (finishingQuit) _quitHandBackEpoch = epoch;
            _wifiCancel.Cancel();
            _wifiCancel = new();
        }
        if (background)
            _ = Task.Run(() =>
            {
                try { StopDevices(why, giveBack, epoch, resetCard); }
                catch (Exception e)
                {
                    lock (_lock)
                        if (epoch == _wifiEpoch)
                        {
                            State = RadioState.Error;
                            _detail = e.Message;
                            _vendorDriverReturned = false;
                        }
                    Say("mode: card hand-back failed: " + e.Message);
                    Publish();
                }
            });
        else StopDevices(why, giveBack, epoch, resetCard);
    }

    void StopDevices(string why, bool giveBack, int epoch, bool resetCard)
    {
        // Serialized with launches (round 2 #7): a launch in progress sees
        // _wanted false at its next check and returns; then the card goes back.
        _launchGate.Wait();
        try
        {
            if (epoch != Volatile.Read(ref _wifiEpoch)) return;
            Say($"stopping: {why}");
            // A give-back task from the previous session may still be waiting
            // for DHCP or its PnP fallback. Do not let it touch the card while
            // this stop is binding the vendor driver: that used to add a second
            // restart and a full extra 12 s to the hand-back.
            WaitForWifiReconnect("before stopping");
            if (epoch != Volatile.Read(ref _wifiEpoch)) return;
            var sw = Stopwatch.StartNew();
            bool cleanRadio = KillDaemons();
            bool restored = true;
            Say($"timing: radio stopped in {sw.ElapsedMilliseconds} ms (clean={cleanRadio})");
            if (giveBack && epoch == Volatile.Read(ref _wifiEpoch))
            {
                // The disconnected TAP used to keep its router-assigned IPv4
                // address and the only default route. Windows then joined Wi-Fi
                // with APIPA only (no Internet, and sometimes a password
                // prompt after the stale lease expired). Release it before the
                // vendor driver comes back, so Windows' Wi-Fi gets the lease.
                // It is independent of the PCI bind; run both concurrently.
                var releaseWatch = Stopwatch.StartNew();
                var releaseTask = Task.Run(() =>
                {
                    var result = ReleaseStationTap();
                    return (Result: result, ElapsedMs: releaseWatch.ElapsedMilliseconds);
                });
                restored = EnsureVendorDriver(reconnect: true, resetCard: resetCard || !cleanRadio, epoch: epoch, tapRelease: releaseTask);
                var release = releaseTask.GetAwaiter().GetResult();
                if (release.Result is not null)
                    Say(release.Result == ""
                        ? $"Wi-Fi: released the station TAP address and default route ({release.ElapsedMs} ms)"
                        : "Wi-Fi: could not release the TAP address: " + release.Result);
            }
            lock (_lock)
            {
                if (epoch != _wifiEpoch) return;
                State = restored ? RadioState.Off : RadioState.Error;
                _detail = restored ? "" : _cfg.CardOffBus ? OffBusDetail : "The radio stopped, but Windows' Wi-Fi driver has not been confirmed.";
                _wifi = ""; _channel = 0;
            }
        }
        finally
        {
            lock (_lock)
            {
                if (_stoppingEpoch == epoch) _stoppingEpoch = -1;
                if (_quitHandBackEpoch == epoch && _handBackBindRetryEpoch != epoch)
                {
                    _quitHandBackEpoch = -1;
                    bool wake = _wakeAfterQuitHandBack;
                    _wakeAfterQuitHandBack = false;
                    if (epoch == _wifiEpoch && !_cfg.PausedAfterQuit) ResumeAfterQuit(wake);
                }
            }
            _launchGate.Release();
        }
        Publish();
    }

    /// <summary>One more failed probe: four in a row rejoin, four more restart the radio.</summary>
    void Failed(string why, bool rememberedOnly = false)
    {
        _probeFails++;
        lock (_lock)
            if (_stationRetained && _cfg.Mode == NetMode.Off && _stationModeEpoch != _wifiEpoch && _probeFails >= 4)
            {
                Stop("retained station: " + why, giveBack: true, background: true);
                return;
            }
        if (_probeFails == 4)
        {
            Say($"{why} for a minute; joining Wi-Fi again");
            _rejoinAsked = true;
            _rejoinAt = DateTime.UtcNow;
            RadioCommand("rejoin");
        }
        else if (_probeFails >= 8)
        {
            Say($"{why} after joining again; restarting the radio");
            _probeFails = 0;
            _rejoinAsked = false;
            // Judged only from an earlier answer: one full recovery, then this
            // gateway is treated as one that drops ICMP, so a router that later
            // stopped answering pings does not restart the radio every 2 minutes.
            if (rememberedOnly && _probeGateway is not null) _pingingGateways.Remove(_probeGateway);
            _ = Task.Run(() => Relaunch(_channel == 0 ? _cfg.StartChannel : _channel));
        }
    }

    /* ------------------------------------------------------- Wi-Fi management */

    bool IsCooling(WifiSelection.AccessPoint ap, DateTime now) =>
        _failedAccessPoints.TryGetValue(ap.Key, out var until) && now < until;

    public void Dispose() => Shutdown("service stopped", giveBack: EffectiveMode() != NetMode.Concurrent);

    internal void Shutdown(string why, bool giveBack)
    {
        // The service host stops the worker before it disposes its singleton.
        // Only the first call should hand the physical card back.
        lock (_lock)
        {
            if (_cts.IsCancellationRequested) return;
            giveBack |= _cfg.PausedAfterQuit || _quitHandBackEpoch == _wifiEpoch || _stationRetained || _stationModeEpoch == _wifiEpoch;
            _cts.Cancel();
        }
        UnregisterPowerNotification();
        Stop(why, giveBack);
        FlushLogs();
    }
}
