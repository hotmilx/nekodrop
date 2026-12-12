// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop.Service;

/// <summary>
/// Pure AWDL channel transition, quiet-channel fallback, and TX-stall recovery rules.
/// </summary>
internal static class AwdlChannelPolicy
{
    public static readonly TimeSpan TxStallCooldown = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan PeerChannelSteady = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MoveAfterStart = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan PeerHeardRecently = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan PeerChannelLong = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan QuietPeerChannel = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan QuietAfterStart = TimeSpan.FromSeconds(90);

    /// <summary>The channel to restart on after a stall, or 0 to leave the radio alone.</summary>
    public static int TxStallChannel(int channel, int startChannel, int pinChannel, bool again)
    {
        if (channel == 0) channel = startChannel;
        if (!again) return channel;
        return pinChannel == 0 && channel > 14 && startChannel is > 0 and <= 14 ? startChannel : 0;
    }

    public static bool QuietChannelFallback(int channel, bool seen149, TimeSpan sinceAwdlHeard, TimeSpan sinceStart,
                                            TimeSpan sinceData, bool heardSinceStart = true, int pinChannel = 0)
    {
        var quiet = heardSinceStart ? QuietPeerChannel : QuietAfterStart;
        return pinChannel == 0 && channel == 44 && seen149 && sinceAwdlHeard >= quiet && sinceStart >= quiet &&
               sinceData >= TimeSpan.FromSeconds(60);
    }

    public static Action? StageAutomaticChannelLearning(ServiceConfig config, int learnedChannel,
        (int Move, int Radio) queuedGeneration, (int Move, int Radio) currentGeneration, Action onLaunched)
    {
        if (config.PinChannel != 0 || queuedGeneration != currentGeneration) return null;
        return () =>
        {
            config.PeerChannel = learnedChannel;
            onLaunched();
        };
    }

    public static bool ChannelMoveReady(bool hop, TimeSpan sinceData, TimeSpan peerSteady, TimeSpan sinceStart,
                                        TimeSpan sinceAwdlHeard) =>
        sinceData > TimeSpan.FromSeconds(10) &&
        (!hop || (peerSteady >= PeerChannelSteady && sinceStart >= MoveAfterStart &&
                  (sinceAwdlHeard >= PeerHeardRecently || peerSteady >= PeerChannelLong)));
}

/// <summary>
/// Notices a radio whose transmit has stopped: frames in flight ("submitted" minus
/// "done" and "failed" from its "tx:" lines) and no TX status coming back for <see cref="Limit"/>.
/// </summary>
internal sealed class TxStallDetector
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    /// <summary>Fewer frames than this in flight is ordinary waiting, not a stall.</summary>
    public const long MinInFlight = 32;
    long _completed = -1;
    DateTime _since;

    /// <summary>True when the transmit has been stuck for <see cref="Limit"/>; call <see cref="Reset"/> after acting on it.</summary>
    public bool Observe(long submitted, long done, long failed, DateTime now)
    {
        var completed = done + failed;
        if (completed != _completed || submitted - completed < MinInFlight)
        {
            _completed = completed;
            _since = now;
            return false;
        }
        return now - _since >= Limit;
    }

    public bool Observe(long submitted, long done, DateTime now) => Observe(submitted, done, 0, now);

    public void Reset() => _completed = -1;
}

/// <summary>
/// Notices a card that runs but hears nothing (#403). A quiet 5 GHz channel alone is
/// ordinary, so it also takes a whole scan without a frame, or a 2.4 GHz channel.
/// </summary>
internal sealed class RxDeafDetector
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    DateTime _since = DateTime.MinValue;
    bool _emptyScan;

    public bool Deaf { get; private set; }

    /// <summary>N in "rx: N frames, ..." or "scan: N frames ...", null for any other line.</summary>
    public static long? Frames(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.Ordinal) && text[prefix.Length..].Split(' ', 3) is [var n, var unit, ..] &&
        unit.TrimEnd(',') == "frames" && long.TryParse(n, out var frames) ? frames : null;

    public void Scanned(long frames) => _emptyScan = frames == 0;

    /// <summary>`frames` is the radio's total since it started. True when <see cref="Deaf"/> changed.</summary>
    public bool Observe(long frames, int channel, DateTime now)
    {
        var was = Deaf;
        if (frames > 0) { _since = DateTime.MinValue; Deaf = false; }
        else if (_since == DateTime.MinValue) _since = now;
        else if (now - _since >= Limit && (_emptyScan || channel is > 0 and <= 14)) Deaf = true;
        return Deaf != was;
    }

    public void Reset()
    {
        _since = DateTime.MinValue;
        _emptyScan = Deaf = false;
    }
}
