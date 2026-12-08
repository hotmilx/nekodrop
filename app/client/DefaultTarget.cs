// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop;

/// <summary>
/// A user-pinned default send target across any of nekodrop's protocols.
/// LocalSend matches by stable certificate fingerprint (Device.Id); AirDrop,
/// Android Share (MTA), Quick Share, Huawei Share and Xiaomi Share match by protocol + display name.
/// </summary>
public sealed record DefaultTarget(string Protocol, string Key, string Name)
{
    public const string AirDrop = "airdrop";
    public const string Mta = "mta2";
    public const string LocalSend = LocalSendEngine.ProtocolName;
    public const string QuickShare = QuickShareEngine.Protocol;
    public const string HuaweiShare = HuaweiShareEngine.Protocol;
    public const string XiaomiShare = XiaomiLyraShareEngine.ProtocolName;

    public string Serialize() => $"{Protocol}\n{Key}\n{Name}";

    public static DefaultTarget? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var p = raw.Split('\n');
        if (p.Length != 3 || p[1].Length == 0) return null;
        if (p[0] is not (AirDrop or Mta or LocalSend or QuickShare or HuaweiShare or XiaomiShare)) return null;
        return new DefaultTarget(p[0], p[1], p[2].Length == 0 ? p[1] : p[2]);
    }

    public static DefaultTarget FromDevice(Device d) =>
        new(d.Protocol, d.Protocol == LocalSend ? d.Id : d.Name.Trim(), d.Name.Trim());

    public bool Same(DefaultTarget other) =>
        Protocol == other.Protocol &&
        string.Equals(Key, other.Key, Protocol == LocalSend ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    public bool Matches(Device d) => !d.ForAsk && Key.Length > 0 && Same(FromDevice(d));

    public string Label => $"{Name} · {ProtocolLabel(Protocol)}";

    public static string ProtocolLabel(string protocol) => protocol switch
    {
        Mta => L.T("mta.tag"),
        LocalSend => "LocalSend",
        QuickShare => "Quick Share",
        HuaweiShare => L.T("drag.proto.huawei"),
        XiaomiShare => L.T("mx.tag"),
        _ => "AirDrop",
    };
}

/// <summary>Persistence, matching and protocol-availability checks for default send devices.</summary>
public static class DefaultDevices
{
    public static List<DefaultTarget> Load(IEnumerable<string>? raw)
    {
        var result = new List<DefaultTarget>();
        if (raw is null) return result;
        foreach (var item in raw)
        {
            if (DefaultTarget.Parse(item) is not { } t) continue;
            if (!result.Any(x => x.Same(t))) result.Add(t);
        }
        return result;
    }

    public static List<string> Save(IEnumerable<DefaultTarget> targets)
    {
        var seen = new List<DefaultTarget>();
        foreach (var t in targets)
            if (t.Key.Length > 0 && !seen.Any(x => x.Same(t))) seen.Add(t);
        return seen.Select(t => t.Serialize()).ToList();
    }

    public static bool Contains(IReadOnlyList<DefaultTarget> list, Device d) =>
        list.Any(t => t.Matches(d));

    /// <summary>Adds <paramref name="d"/> if absent or removes it if already present; returns true when added.</summary>
    public static bool Toggle(List<DefaultTarget> list, Device d)
    {
        var target = DefaultTarget.FromDevice(d);
        if (target.Key.Length == 0) return false;
        var idx = list.FindIndex(x => x.Same(target));
        if (idx >= 0) { list.RemoveAt(idx); return false; }
        list.Add(target);
        return true;
    }

    public static bool Add(List<DefaultTarget> list, DefaultTarget target)
    {
        if (target.Key.Length == 0 || list.Any(x => x.Same(target))) return false;
        list.Add(target);
        return true;
    }

    public static bool Remove(List<DefaultTarget> list, DefaultTarget target)
    {
        var idx = list.FindIndex(x => x.Same(target));
        if (idx < 0) return false;
        list.RemoveAt(idx);
        return true;
    }

    /// <summary>Empty when the target's protocol is enabled; otherwise a concise reason why it cannot be discovered.</summary>
    public static string ProtocolBlockedReason(DefaultTarget target, Settings s) => target.Protocol switch
    {
        DefaultTarget.AirDrop when App.LanOnly => L.F("def.protoOff", target.Name, DefaultTarget.ProtocolLabel(target.Protocol)),
        DefaultTarget.Mta when !s.MtaOn => L.F("def.protoOff", target.Name, DefaultTarget.ProtocolLabel(target.Protocol)),
        DefaultTarget.LocalSend when !s.LocalSendOn => L.F("def.protoOff", target.Name, DefaultTarget.ProtocolLabel(target.Protocol)),
        DefaultTarget.QuickShare when !s.QuickShareOn => L.F("def.protoOff", target.Name, DefaultTarget.ProtocolLabel(target.Protocol)),
        DefaultTarget.HuaweiShare when !s.HuaweiShareOn => L.F("def.protoOff", target.Name, DefaultTarget.ProtocolLabel(target.Protocol)),
        DefaultTarget.XiaomiShare when !s.XiaomiShareOn => L.F("def.protoOff", target.Name, DefaultTarget.ProtocolLabel(target.Protocol)),
        _ => "",
    };
}

/// <summary>
/// Tracks one automatic send session targeting the user's configured default devices:
/// online targets dispatch immediately; offline/discovering targets wait up to the
/// configured timeout (default 12s) and dispatch automatically as soon as they appear.
/// </summary>
internal sealed class DefaultAutoDispatch
{
    public static readonly TimeSpan DefaultWaitWindow = TimeSpan.FromSeconds(12);

    readonly List<DefaultTarget> _targets = [];
    readonly HashSet<int> _dispatchedIndices = [];
    readonly HashSet<string> _dispatchedDeviceIds = new(StringComparer.Ordinal);
    readonly HashSet<string> _sentDeviceIds = new(StringComparer.Ordinal);
    readonly HashSet<string> _failedDeviceIds = new(StringComparer.Ordinal);
    readonly List<DefaultTarget> _pending = [];
    readonly List<DefaultTarget> _disabled = [];

    DateTime _deadlineUtc;
    bool _sessionActive;
    bool _waiting;
    bool _timedOut;
    bool _cancelled;

    public bool SessionActive => _sessionActive;
    public bool IsWaiting => _waiting;
    public bool TimedOut => _timedOut;
    public bool Cancelled => _cancelled;
    public IReadOnlyList<DefaultTarget> Targets => _targets;
    public IReadOnlyList<DefaultTarget> Pending => _pending;
    public IReadOnlyList<DefaultTarget> Disabled => _disabled;
    public IReadOnlyCollection<string> DispatchedDeviceIds => _dispatchedDeviceIds;

    public void Reset()
    {
        _targets.Clear();
        _dispatchedIndices.Clear();
        _dispatchedDeviceIds.Clear();
        _sentDeviceIds.Clear();
        _failedDeviceIds.Clear();
        _pending.Clear();
        _disabled.Clear();
        _sessionActive = false;
        _waiting = false;
        _timedOut = false;
        _cancelled = false;
    }

    public void Start(IReadOnlyList<DefaultTarget> targets, DateTime nowUtc, TimeSpan? waitWindow = null)
    {
        Reset();
        if (targets.Count == 0) return;
        _targets.AddRange(targets);
        _deadlineUtc = nowUtc + (waitWindow ?? DefaultWaitWindow);
        _sessionActive = true;
        _waiting = true;
    }

    public void StopWaiting()
    {
        if (!_waiting) return;
        _waiting = false;
        _cancelled = true;
    }

    public int RemainingSeconds(DateTime nowUtc)
    {
        if (!_waiting) return 0;
        var rem = (_deadlineUtc - nowUtc).TotalSeconds;
        return Math.Max(0, (int)Math.Ceiling(rem));
    }

    /// <summary>
    /// Evaluates currently discovered devices against remaining default targets.
    /// Returns the newly matched idle devices ready to send right now.
    /// </summary>
    public List<Device> Poll(IEnumerable<Device> liveDevices, Settings settings, DateTime nowUtc)
    {
        var ready = new List<Device>();
        if (!_sessionActive) return ready;

        var live = liveDevices.Where(d => !d.ForAsk).ToList();
        _pending.Clear();
        _disabled.Clear();

        for (var i = 0; i < _targets.Count; i++)
        {
            if (_dispatchedIndices.Contains(i)) continue;
            var target = _targets[i];
            if (DefaultDevices.ProtocolBlockedReason(target, settings).Length > 0)
            {
                _disabled.Add(target);
                continue;
            }
            if (!_waiting)
            {
                _pending.Add(target);
                continue;
            }

            var match = live.FirstOrDefault(d => target.Matches(d) && !_dispatchedDeviceIds.Contains(d.Id) && !d.Busy)
                     ?? live.FirstOrDefault(d => target.Matches(d) && !_dispatchedDeviceIds.Contains(d.Id));
            if (match is not null && !match.Busy)
            {
                _dispatchedIndices.Add(i);
                _dispatchedDeviceIds.Add(match.Id);
                ready.Add(match);
            }
            else
            {
                _pending.Add(target);
            }
        }

        if (_waiting)
        {
            if (_pending.Count == 0)
            {
                _waiting = false;
            }
            else if (nowUtc >= _deadlineUtc)
            {
                _waiting = false;
                _timedOut = true;
            }
        }
        return ready;
    }

    /// <summary>Records terminal outcomes for dispatched devices so auto-close remains reliable even after state resets.</summary>
    public void ObserveDevices(IEnumerable<Device> liveDevices)
    {
        if (!_sessionActive || _dispatchedDeviceIds.Count == 0) return;
        foreach (var d in liveDevices)
        {
            if (!_dispatchedDeviceIds.Contains(d.Id)) continue;
            if (d.State == "sent")
            {
                _sentDeviceIds.Add(d.Id);
                _failedDeviceIds.Remove(d.Id);
            }
            else if (d.State is "declined" or "failed" or "cancelled" or "partial")
            {
                _failedDeviceIds.Add(d.Id);
                _sentDeviceIds.Remove(d.Id);
            }
            else if (d.State is "asking" or "sending" or "finishing")
            {
                _failedDeviceIds.Remove(d.Id);
            }
        }
    }

    /// <summary>True when all default targets were dispatched (none waiting/timed out/disabled) and every one succeeded.</summary>
    public bool IsAllSucceeded(IEnumerable<Device> liveDevices)
    {
        ObserveDevices(liveDevices);
        if (!_sessionActive || _waiting || _timedOut || _cancelled || _disabled.Count > 0 || _dispatchedDeviceIds.Count == 0)
            return false;
        if (_failedDeviceIds.Count > 0) return false;
        foreach (var id in _dispatchedDeviceIds)
        {
            var live = liveDevices.FirstOrDefault(d => d.Id == id);
            if (live is { Busy: true } || live is { State: "asking" or "sending" or "finishing" }) return false;
            if (!_sentDeviceIds.Contains(id)) return false;
        }
        return true;
    }
}
