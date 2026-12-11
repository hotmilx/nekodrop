// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop.Service;

static class ModeTransitionSelfTest
{
    public static List<string> Run()
    {
        var failures = new List<string>();
        void Check(bool ok, string why) { if (!ok) failures.Add("mode transition: " + why); }

        Check(!Supervisor.WakeCanStart(retry: false, retryHold: false, stopping: false, recovering: true, backoff: false),
              "radio failure: a passive wake does not restart an active watchdog recovery");
        Check(!Supervisor.WakeCanStart(retry: true, retryHold: true, stopping: true, recovering: false, backoff: false),
              "radio failure: even Retry waits for a normal driver hand-back to finish");
        Check(Supervisor.WakeCanStart(retry: true, retryHold: true, stopping: false, recovering: false, backoff: true),
              "radio failure: an explicit Retry can start the radio after hand-back");
        Check(Supervisor.WakeCanStart(retry: false, retryHold: false, stopping: false, recovering: false, backoff: false),
              "radio failure: healthy idle wake is unchanged");

        // #286: TX status stopped (760606 submitted, 760411 done) and nothing moved for a minute.
        var stall = new TxStallDetector();
        var t0 = new DateTime(2026, 12, 5, 18, 56, 40, DateTimeKind.Utc);
        Check(!stall.Observe(760606, 760411, t0), "tx stall: not on the first sample");
        Check(!stall.Observe(760606, 760411, t0.AddSeconds(10)), "tx stall: not before 15 s");
        Check(stall.Observe(760606, 760411, t0.AddSeconds(15)), "tx stall: after 15 s with 195 frames stuck");
        stall.Reset();
        Check(!stall.Observe(760606, 760411, t0.AddSeconds(20)), "tx stall: starts over after a reset");
        var idle = new TxStallDetector();
        Check(!idle.Observe(1000, 990, t0) && !idle.Observe(1000, 990, t0.AddMinutes(5)), "tx stall: a few frames waiting is not a stall");
        var busy = new TxStallDetector();
        Check(!busy.Observe(5000, 4000, t0) && !busy.Observe(5200, 4100, t0.AddSeconds(20)), "tx stall: status still arriving is not a stall");
        var completedWithFails = new TxStallDetector();
        Check(!completedWithFails.Observe(760303, 760234, 69, t0) &&
              !completedWithFails.Observe(760303, 760234, 69, t0.AddMinutes(5)),
              "tx stall: accumulated failed completions do not count as frames stuck in flight");
        var failing = new TxStallDetector();
        Check(!failing.Observe(200, 100, 10, t0) && !failing.Observe(200, 100, 15, t0.AddSeconds(20)),
              "tx stall: failed TX completions still arriving are not a firmware stall");
        Check(Supervisor.TxStallChannel(149, 6, 0, again: false) == 149, "tx stall: the first one restarts on the same channel");
        Check(Supervisor.TxStallChannel(149, 6, 0, again: true) == 6, "#286: a second stall on 149 goes to channel 6");
        Check(Supervisor.TxStallChannel(149, 6, 149, again: true) == 0, "tx stall: a channel the user chose is kept");
        Check(Supervisor.TxStallChannel(6, 6, 0, again: true) == 0 && Supervisor.TxStallChannel(149, 149, 0, again: true) == 0,
              "tx stall: nowhere better to go, so the radio is left alone");

        Check(RxDeafDetector.Frames("rx: 0 frames, 0 awdl, 0 addressed to us, 0 our own echoes; tx: 3972 acked, 0 failed", "rx: ") == 0 &&
              RxDeafDetector.Frames("scan: 176 frames (170 mgmt, 0 ctrl, 6 data), 12 beacons or probe responses", "scan: ") == 176 &&
              RxDeafDetector.Frames("scan: yielded to AirDrop traffic", "scan: ") is null, "#403: frame counts in the radio's lines");
        var deaf = new RxDeafDetector();
        deaf.Scanned(0);
        Check(!deaf.Observe(0, 44, t0) && !deaf.Observe(0, 44, t0.AddSeconds(50)), "rx deaf: not before 60 s");
        Check(deaf.Observe(0, 44, t0.AddSeconds(60)) && deaf.Deaf, "#403: no frame in 60 s and in a whole scan");
        Check(!deaf.Observe(0, 44, t0.AddSeconds(70)) && deaf.Deaf, "rx deaf: said once");
        Check(deaf.Observe(3, 44, t0.AddSeconds(80)) && !deaf.Deaf, "rx deaf: cleared by the first frame");
        deaf.Reset();
        Check(!deaf.Observe(0, 44, t0) && !deaf.Observe(0, 44, t0.AddMinutes(5)), "rx deaf: a quiet 5 GHz channel without a scan is not enough");
        deaf.Reset();
        Check(!deaf.Observe(0, 6, t0) && deaf.Observe(0, 6, t0.AddSeconds(60)), "rx deaf: silence on channel 6 is enough (on demand never scans)");

        Check(Supervisor.OffBus("the radio exited during bring-up: the card stopped answering on PCIe (every register reads 0xffffffff)"),
              "#338: a card off the PCIe bus is recognized in the start failure");
        Check(!Supervisor.OffBus("timeout waiting for driver own (LPCTL=0x00000004 WFSYS_RST=0x00000000)") && !Supervisor.OffBus(""),
              "#338: other start failures keep their retries");

        var profile = CardCatalog.MatchActive(@"PCI\VEN_14C3&DEV_7925")!;
        var native = new Card.Info(@"PCI\MT7925\A", profile.HardwareId, "mtkwl6ex", @"C:\Windows\INF\oem42.inf",
                                   profile, "OEM", Started: true);
        bool Returned(Card.Info? observed) => Card.VendorDriverStarted(observed, native.InstanceId, "oem42.inf");
        Check(Returned(native), "the original OEM driver started on the selected PCI instance");
        Check(!Returned(native with { InstanceId = @"PCI\MT7925\B" }), "a different card is not proof of hand-back");
        Check(!Returned(native with { InfPath = "oem99.inf" }), "the requested INF has to be active");
        Check(!Returned(native with { Started = false }) && !Returned(native with { Problem = 10 }),
              "a successful SetupAPI return alone does not establish a started device");
        Check(!Returned(null) && !Returned(native with { Service = profile.ProxyService }),
              "a missing card or the proxy must keep hand-back pending");

        TimeSpan S(int s) => TimeSpan.FromSeconds(s);
        Check(Supervisor.ChannelMoveReady(false, S(11), S(0), S(0), S(0)), "a move from channel 6 only waits for idle data");
        Check(!Supervisor.ChannelMoveReady(false, S(5), S(60), S(60), S(60)), "a move waits while data flows");
        Check(!Supervisor.ChannelMoveReady(true, S(11), S(20), S(60), S(1)),
              "#122: no 44/149 hop while the peer is still heard on our channel");
        Check(Supervisor.ChannelMoveReady(true, S(11), S(20), S(60), S(11)), "a hop once our channel went quiet");
        Check(Supervisor.ChannelMoveReady(true, S(11), S(120), S(150), S(1)), "a hop after the peer stayed 120 s elsewhere");
        Check(!Supervisor.ChannelMoveReady(true, S(11), S(20), S(30), S(60)), "no hop right after the radio started");
        Check(Supervisor.QuietChannelFallback(44, true, S(301), S(400), S(120)), "#186: five quiet minutes on 44 go back to 149");
        Check(!Supervisor.QuietChannelFallback(44, true, S(120), S(400), S(120)), "44 stays while AWDL frames were heard recently");
        Check(Supervisor.QuietChannelFallback(44, true, S(91), S(91), S(91), heardSinceStart: false),
              "#186: a start on 44 that heard nothing goes back to 149 after 90 s");
        Check(!Supervisor.QuietChannelFallback(44, true, S(60), S(60), S(60), heardSinceStart: false),
              "a start on 44 gets 90 s before going back");
        Check(!Supervisor.QuietChannelFallback(44, true, S(120), S(400), S(120), heardSinceStart: true),
              "a start that heard a peer on 44 keeps the five minutes");
        Check(!Supervisor.QuietChannelFallback(44, false, S(400), S(400), S(400), heardSinceStart: false),
              "no early fallback where no peer ever visited 149");
        Check(!Supervisor.QuietChannelFallback(44, false, S(400), S(400), S(120)), "no fallback where no peer ever visited 149");
        Check(!Supervisor.QuietChannelFallback(44, true, S(400), S(400), S(30)), "no fallback while data flows");
        Check(!Supervisor.QuietChannelFallback(149, true, S(400), S(400), S(400)) &&
              !Supervisor.QuietChannelFallback(6, true, S(400), S(400), S(400)), "149 and 6 never fall back");
        Check(!Supervisor.QuietChannelFallback(44, true, S(91), S(91), S(91), heardSinceStart: false, pinChannel: 44),
              "fixed 44 stays after 90 s without hearing AWDL");
        Check(!Supervisor.QuietChannelFallback(44, true, S(301), S(400), S(120), pinChannel: 44),
              "fixed 44 stays after five quiet minutes following an AWDL frame");

        var channelConfig = new ServiceConfig { PeerChannel = 44 };
        int moveGeneration = 1;
        int queuedGeneration = moveGeneration;
        int radioGeneration = 3;
        var automaticMoveLogs = 0;
        Action? StageQuietMove(int generation, int radio) => Supervisor.StageAutomaticChannelLearning(channelConfig, 149,
            (generation, radio), (moveGeneration, radioGeneration), () => automaticMoveLogs++);
        using var launchGate = new SemaphoreSlim(0, 1);
        async Task<Action?> RunQueuedMove()
        {
            await launchGate.WaitAsync();
            return StageQuietMove(queuedGeneration, radioGeneration);
        }
        var queuedMove = RunQueuedMove();
        channelConfig.PinChannel = 44;
        channelConfig.PeerChannel = 0;
        moveGeneration++;
        launchGate.Release();
        Check(queuedMove.GetAwaiter().GetResult() is null && channelConfig.PeerChannel == 0,
              "an automatic move queued before fixing 44 neither restarts the radio nor learns 149");
        channelConfig.PinChannel = 0;
        Check(StageQuietMove(queuedGeneration, radioGeneration) is null &&
              channelConfig.PeerChannel == 0, "canceling a pin does not revive an older automatic move");

        channelConfig.PeerChannel = 44;
        var previousRadio = radioGeneration++;
        Check(StageQuietMove(moveGeneration, previousRadio) is null && channelConfig.PeerChannel == 44,
              "a peer request from the previous radio cannot move or teach a replacement radio");
        var abandonedMove = StageQuietMove(moveGeneration, radioGeneration);
        Check(abandonedMove is not null && channelConfig.PeerChannel == 44 && automaticMoveLogs == 0,
              "an accepted automatic move interrupted before the radio starts leaves learning and logs untouched");
        var launchedMove = StageQuietMove(moveGeneration, radioGeneration);
        launchedMove?.Invoke();
        Check(launchedMove is not null && channelConfig.PeerChannel == 149 && automaticMoveLogs == 1,
              "a launched automatic move learns its channel and logs it once");

        // #227: clicking the mode that is already running must not stop the radio, but
        // everything that is not "the radio works in that mode" still has to run: the
        // way back after "the radio keeps failing", a pending fallback, a held retry.
        bool Noop(NetMode requested, NetMode configured = NetMode.Concurrent, NetMode effective = NetMode.Concurrent,
                  Supervisor.RadioState state = Supervisor.RadioState.On, bool wanted = true, bool userOff = false,
                  string fallback = "", bool hold = false, int unsupported = 0) =>
            Supervisor.ModeSelectionNoop(requested, configured, effective, state, wanted, userOff, fallback, hold, unsupported);
        Check(Noop(NetMode.Concurrent), "re-selecting the running mode leaves the radio alone");
        Check(!Noop(NetMode.Off) && !Noop(NetMode.OnDemand), "choosing another mode always runs the transition");
        Check(!Noop(NetMode.Concurrent, state: Supervisor.RadioState.Error),
              "#153: a radio that gave the card back after repeated failures retries when its mode is chosen again");
        Check(!Noop(NetMode.Concurrent, state: Supervisor.RadioState.Off),
              "an On-Demand radio that handed the card back is started again");
        Check(!Noop(NetMode.Concurrent, state: Supervisor.RadioState.Starting),
              "a radio that is still coming up goes through the start path, which skips it there");
        Check(!Noop(NetMode.Concurrent, wanted: false) && !Noop(NetMode.Concurrent, userOff: true),
              "a radio nobody wants, or that the user turned off, still needs the call");
        Check(!Noop(NetMode.Concurrent, fallback: "24ghz-only") && !Noop(NetMode.Concurrent, hold: true) &&
              !Noop(NetMode.Concurrent, unsupported: 2),
              "a pending fallback, a held firmware retry or unsupported networks are retried");
        Check(!Noop(NetMode.Concurrent, configured: NetMode.OnDemand) &&
              !Noop(NetMode.Concurrent, effective: NetMode.OnDemand),
              "a stored mode or an effective fallback that differs from the request is not a no-op");

        Check(Supervisor.KeepUserWifiOff(NetMode.Concurrent, true) && !Supervisor.KeepUserWifiOff(NetMode.Concurrent, false),
              "a Wi-Fi disconnect in nekodrop stays while Concurrent mode is selected again");
        Check(!Supervisor.KeepUserWifiOff(NetMode.OnDemand, true) && !Supervisor.KeepUserWifiOff(NetMode.Off, true),
              "#334: switching to On-Demand or Off forgets it, so hand-backs reconnect Windows' Wi-Fi");

        var off = Supervisor.RadioState.Off;
        Check(Supervisor.CanSkipModeStop(false, false, true, off, true), "idle native Off/OnDemand is immediate");
        Check(!Supervisor.CanSkipModeStop(false, false, false, off, true), "unknown custody must retry");
        Check(!Supervisor.CanSkipModeStop(false, false, true, off, false), "a remaining radio must be stopped");
        Check(!Supervisor.CanSkipModeStop(true, true, true, off, true), "a new start supersedes an earlier stop");
        Check(Supervisor.CanSkipModeStop(false, true, false, Supervisor.RadioState.On, false),
              "another request for the same in-progress hand-back is coalesced");
        Check(Supervisor.ShouldResumeAfterQuit(NetMode.Concurrent, wake: false) &&
              !Supervisor.ShouldResumeAfterQuit(NetMode.OnDemand, wake: false) &&
              Supervisor.ShouldResumeAfterQuit(NetMode.OnDemand, wake: true) &&
              !Supervisor.ShouldResumeAfterQuit(NetMode.Off, wake: true),
              "reopening resumes Concurrent automatically, On Demand on a wake, and leaves Off alone");

        bool Hot(NetMode previous, NetMode next, bool retained = false, bool active = true,
                 bool live = true, bool mt = true) =>
            Supervisor.CanSwitchAwdl(previous, next, mt, live, retained, active);
        Check(Hot(NetMode.Concurrent, NetMode.Off), "live MT7925 station can pause AWDL");
        Check(Hot(NetMode.Off, NetMode.Concurrent, retained: true, active: false), "resume the same station");
        Check(Hot(NetMode.Off, NetMode.Off, retained: true, active: false), "repeat Off keeps the station");
        Check(!Hot(NetMode.Off, NetMode.Concurrent, active: false), "native Off needs a full launch");
        Check(!Hot(NetMode.Concurrent, NetMode.Off, active: false) &&
              !Hot(NetMode.Concurrent, NetMode.Off, live: false) &&
              !Hot(NetMode.Concurrent, NetMode.Off, mt: false), "a failed endpoint, absent station or other card uses hand-back");
        Check(!Hot(NetMode.Off, NetMode.OnDemand, retained: true) &&
              !Hot(NetMode.OnDemand, NetMode.Off), "on-demand transitions still return the card");

        Check(!Supervisor.AwdlPipeConfirmed(false, true, true, 3, 3) &&
              Supervisor.AwdlPipeConfirmed(false, false, true, 3, 4), "wait for the current daemon disconnect");
        Check(!Supervisor.AwdlPipeConfirmed(true, true, true, 4, 4) &&
              !Supervisor.AwdlPipeConfirmed(true, false, true, 4, 5) &&
              Supervisor.AwdlPipeConfirmed(true, true, true, 4, 6), "buffered pipe state cannot confirm a new daemon");
        Check(Supervisor.AwdlPipeConfirmed(true, true, false, 6, 6), "superseding Off before any kill is a no-op");
        Check(Supervisor.CanSkipStart(false, true, false, true, off),
              "a wake while the resumed daemon has not attached must keep the station radio generation");
        Check(!Supervisor.CanSkipStart(true, true, false, true, off) &&
              !Supervisor.CanSkipStart(false, false, false, false, off),
              "an explicit fallback restart and a wake from native idle still start the radio");
        long At(int seconds) => seconds * System.Diagnostics.Stopwatch.Frequency;
        var passive = new PassiveWakeGate();
        Check(passive.Observe(At(0), false) && passive.Observe(At(85), false), "first BLE discovery can wake the radio");
        passive.BeginHandBack(At(90), quick: false);
        Check(Enumerable.Range(0, 8).All(i => !passive.Observe(At(95 + i * 15), false)),
              "a continuous BLE burst cannot immediately retake a returned card");
        Check(!passive.Observe(At(209), false) && passive.Observe(At(210), false),
              "continuous BLE can wake the radio once the two-minute hand-back limit is reached");
        passive.BeginHandBack(At(230), quick: false);
        Check(!passive.Observe(At(235), false) && passive.Observe(At(265), false),
              "a later hand-back starts a new window and can still end early after silence");

        var duringRecovery = new PassiveWakeGate();
        duringRecovery.BeginHandBack(At(90), quick: false);
        Check(!duringRecovery.Observe(At(95), true) && !duringRecovery.Observe(At(110), false) &&
              duringRecovery.Observe(At(140), false),
              "a burst that starts during recovery must go quiet before retaking the card");

        var lateWlan = new PassiveWakeGate();
        lateWlan.BeginHandBack(At(90), quick: true);
        Check(!lateWlan.Observe(At(210), true) && !lateWlan.Observe(At(225), true) && lateWlan.Observe(At(240), false),
              "even after the quiet cap, BLE must wait for Windows WLAN recovery");

        var quick = new PassiveWakeGate();
        quick.BeginHandBack(At(50), quick: true);
        Check(!quick.Observe(At(60), false) && quick.Observe(At(65), false),
              "quick release preserves its short cooldown when there was no prior burst");

        var on = new Wlan.PhyRadioState { Software = Wlan.Dot11RadioState.On, Hardware = Wlan.Dot11RadioState.Off };
        var radioOff = new Wlan.PhyRadioState { Software = Wlan.Dot11RadioState.Off, Hardware = Wlan.Dot11RadioState.On };
        Check(Wlan.SoftwareRadioEnabled([on]) == true && Wlan.SoftwareRadioEnabled([radioOff, radioOff]) == false,
              "the Windows Wi-Fi toggle is the software state even if the hardware state differs");
        Check(Wlan.SoftwareRadioEnabled([on, radioOff]) is null &&
              Wlan.SoftwareRadioEnabled([radioOff, default]) is null &&
              Wlan.SoftwareRadioEnabled(ReadOnlySpan<Wlan.PhyRadioState>.Empty) is null,
              "mixed, unknown, or missing PHY states do not imply a Windows Wi-Fi toggle value");

        var saveErrors = new List<string>();
        Supervisor.SaveLearnedRadioSettings("peer-channel", () => throw new UnauthorizedAccessException("access denied"), saveErrors.Add);
        Supervisor.SaveLearnedRadioSettings("peer-country", () => throw new IOException("file busy"), saveErrors.Add);
        Check(saveErrors.Count == 2 && saveErrors[0].Contains("peer-channel, 0x80070005") &&
              saveErrors[0].Contains("access denied") && saveErrors[1].Contains("peer-country") && saveErrors[1].Contains("file busy"),
              "recoverable config errors identify their source without escaping the radio output handler");
        bool savedRadioSettings = false;
        Supervisor.SaveLearnedRadioSettings("peer-channel", () => savedRadioSettings = true, saveErrors.Add);
        Check(savedRadioSettings && saveErrors.Count == 2, "a later radio event can save after a write error");
        Check(Supervisor.NormalizeRadioLine("[+031.062s] radio: client gone") == "client gone" &&
              Supervisor.NormalizeRadioLine("[+031.077s] radio: client connected (shm=0)") == "client connected (shm=0)",
              "the existing MT7925 radio pipe messages work without a new executable");
        Check(Supervisor.ParseClientAttachment("client connected (shm=1)") == true &&
              Supervisor.ParseClientAttachment("client connected") == true &&
              Supervisor.ParseClientAttachment("awdld client connected") == true &&
              Supervisor.ParseClientAttachment("client gone") == false &&
              Supervisor.ParseClientAttachment("awdld client disconnected") == false &&
              Supervisor.ParseClientAttachment("ready on channel 149") is null,
              "client attachment parser handles Intel, MediaTek and Realtek log formats");
        Check(Supervisor.ParseAwdlCount("rx: 120 frames, 15 AWDL action frames, 4 addressed to us") == 15 &&
              Supervisor.ParseAwdlCount("rx: 88 frames, 9 awdl, 2 addressed to us (0% repeats); tx: 10 sent") == 9 &&
              Supervisor.ParseAwdlCount("rx: 42 frames, 7 awdl, 0 addressed to us, 0 our own echoes") == 7 &&
              Supervisor.ParseAwdlCount("rx: 50 frames (1 self, 12 AWDL action, 3 data, 1 addressed to us)") == 12 &&
              Supervisor.ParseAwdlCount("rx: 5 frames, 0 addressed to us") is null,
              "AWDL RX telemetry parser handles both uppercase AWDL and MediaTek lowercase awdl,");
        Check(StationTap.IsKnownName("nekodrop") && StationTap.IsKnownName("NEKODROP-TAP") &&
              StationTap.IsKnownName("nekodrop-tap-backup") && !StationTap.IsKnownName("Ethernet"),
              "StationTap recognizes all station adapter aliases");
        Check(CardCatalog.ManualProfile(@"PCI\VEN_14C3&DEV_7961", "mt7922") is { Capabilities.SupportsConcurrentWifi: false } &&
              CardCatalog.ManualProfile(@"PCI\VEN_14C3&DEV_0608", "mt7922") is { Capabilities.SupportsConcurrentWifi: false } &&
              CardCatalog.ManualProfile(@"PCI\VEN_14C3&DEV_7922", "mt7922") is { Capabilities.SupportsConcurrentWifi: true },
              "manual mt7922 selection preserves OnDemand safety guard on MT7921 chips");
        Check(StationTap.RoutableIpv4(System.Net.IPAddress.Parse("192.168.10.5")) &&
              !new[] { "169.254.1.9", "0.0.0.0", "127.0.0.1", "fe80::8" }
                  .Select(System.Net.IPAddress.Parse).Any(StationTap.RoutableIpv4),
              "retaining a station requires a usable IPv4 lease");

        // Simulate a PnP call that outlives its caller's timeout. Never touch a real device.
        var binds = new CardBindings();
        using var finish = new ManualResetEventSlim();
        int calls = 0;
        binds.Run("pci", "proxy.inf", TimeSpan.Zero, () => { Interlocked.Increment(ref calls); finish.Wait(); });
        var pending = binds.Pending("PCI");
        try
        {
            binds.Run("PCI", "PROXY.INF", TimeSpan.Zero, () => Interlocked.Increment(ref calls));
            try
            {
                binds.Run("PCI", "native.inf", TimeSpan.Zero, () => Interlocked.Increment(ref calls));
                Check(false, "opposite bind should wait for the OS operation");
            }
            catch (CardBindException) { }
            Check(pending is not null && ReferenceEquals(pending, binds.Pending("pci")), "one outstanding physical bind");
        }
        finally { finish.Set(); pending?.GetAwaiter().GetResult(); }
        binds.Run("pci", "native.inf", TimeSpan.FromSeconds(3), () => Interlocked.Increment(ref calls));
        Check(calls == 2 && binds.Pending("pci") is null, "native bind can run after the previous operation ends");
        return failures;
    }
}
