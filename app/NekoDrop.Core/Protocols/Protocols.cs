// SPDX-License-Identifier: GPL-2.0-only
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>
/// A sharing protocol other than AirDrop: MTA, LocalSend, Quick Share, Huawei
/// Share, Xiaomi Share (Lyra and the QR receiver) and every third-party module.
/// The engines implement it directly; App reaches them only through
/// <see cref="ProtocolHost"/>, which routes by peer/request ID.
/// </summary>
public interface IShareProtocol : IDisposable
{
    event Action<JsonObject>? Event;
    event Action<string>? Log;
    void Apply(Settings settings);
    void Look(bool on);
    void Answer(string id, bool accept);
    void Cancel(string id);
    void SendFiles(string id, string peer, IReadOnlyList<string> files);
    /// <summary>Only called when <see cref="ProtocolSpec.SendsUrls"/> is set.</summary>
    void SendUrls(string id, string peer, IReadOnlyList<string> urls) => throw new NotSupportedException();
    /// <summary>Stop radio-heavy work (BLE scans) while AirDrop transfers.</summary>
    void SetRadioYield(bool yield) { }
    /// <summary>Sanitized service/radio state update (NPP-User v3 service-state permission).</summary>
    void NotifyServiceState(JsonObject state) { }
}

/// <summary>What a machine lacks to run a protocol, or Ready.</summary>
public readonly record struct Readiness(bool Ready, string Reason)
{
    public static readonly Readiness Yes = new(true, "");
    public static Readiness No(string reason) => new(false, reason);
}

/// <summary>
/// How a protocol is recognized, switched on, checked and built. Creating the
/// engine is deferred until the protocol is on and ready (load on demand).
/// </summary>
public sealed record ProtocolSpec(
    string Name,
    Func<Settings, bool> Enabled,
    Func<string, bool> OwnsPeer,
    Func<string, bool> OwnsRequest,
    Func<Readiness> Detect,
    Func<IShareProtocol> Create,
    bool SendsUrls = false,
    /// <summary>LAN bridges: sender names are self-asserted, so never auto-accepted, remembered or relayed by name.</summary>
    bool UntrustedNames = false,
    /// <summary>
    /// The engine exists for the whole run (others keep using it, as the Xiaomi
    /// pairing window or the plugin store do) and switches itself off in Apply:
    /// the host creates it on the first Apply and never disposes it before the end.
    /// </summary>
    bool Resident = false);

/// <summary>
/// Owns the non-AirDrop protocols: creates an engine the first time its
/// protocol is on and the machine can run it, disposes it when it is turned
/// off, and routes answer/cancel/send by ID. IDs no protocol owns are AirDrop.
/// </summary>
public sealed class ProtocolHost : IDisposable
{
    readonly List<ProtocolSpec> _specs;
    readonly Dictionary<string, IShareProtocol> _live = new(StringComparer.Ordinal);
    readonly Dictionary<string, Readiness> _readiness = new(StringComparer.Ordinal);
    readonly Dictionary<string, bool> _radioYield = new(StringComparer.Ordinal);
    JsonObject? _lastServiceState;
    bool _looking, _disposed;

    /// <summary>Every event of every live engine, with the protocol name.</summary>
    public event Action<string, JsonObject>? Event;
    public event Action<string>? Log;
    /// <summary>An engine was just created (for protocol-specific hooks).</summary>
    public event Action<string, IShareProtocol>? Created;

    public ProtocolHost(IEnumerable<ProtocolSpec> specs) => _specs = specs.ToList();

    /// <summary>Adds a protocol known only at start (Xiaomi engines, installed modules). Names must be unique.</summary>
    public void Add(ProtocolSpec spec)
    {
        if (_specs.Any(s => s.Name == spec.Name)) throw new InvalidOperationException("protocol listed twice: " + spec.Name);
        _specs.Add(spec);
    }

    public IReadOnlyList<ProtocolSpec> Specs => _specs;
    public IEnumerable<string> LiveNames => _live.Keys;

    public ProtocolSpec? SpecForPeer(string id) => _specs.FirstOrDefault(s => s.OwnsPeer(id));
    public ProtocolSpec? SpecForRequest(string id) => _specs.FirstOrDefault(s => s.OwnsRequest(id));
    public bool IsAirDropPeer(string id) => SpecForPeer(id) is null;
    public bool IsAirDropRequest(string id) => SpecForRequest(id) is null;

    /// <summary>The live engine of a protocol, or null when it is off or not created.</summary>
    public IShareProtocol? Get(string name) => _live.GetValueOrDefault(name);
    public T? Get<T>() where T : class, IShareProtocol => _live.Values.OfType<T>().FirstOrDefault();
    IShareProtocol? ForPeer(string id) => SpecForPeer(id) is { } s ? Get(s.Name) : null;
    IShareProtocol? ForRequest(string id) => SpecForRequest(id) is { } s ? Get(s.Name) : null;

    /// <summary>Runs every protocol's requirement check once; the result is cached.</summary>
    public IReadOnlyDictionary<string, Readiness> Detect(bool again = false)
    {
        foreach (var spec in _specs)
            if (again || !_readiness.ContainsKey(spec.Name))
            {
                Readiness r;
                try { r = spec.Detect(); }
                catch (Exception e) { r = Readiness.No(e.GetType().Name + ": " + e.Message); }
                _readiness[spec.Name] = r;
            }
        return _readiness;
    }

    /// <summary>One line for the log: which protocols this machine can run.</summary>
    public string DescribeReadiness() => "protocols: " + string.Join(", ",
        Detect().Select(p => p.Value.Ready ? p.Key + " ready" : $"{p.Key} unavailable ({p.Value.Reason})"));

    /// <summary>
    /// Brings each engine in line with the settings: creates the ones that are
    /// on and ready, applies the settings to live ones, and disposes the ones
    /// turned off (after applying, so they announce their peers gone).
    /// </summary>
    public void Apply(Settings settings)
    {
        if (_disposed) return;
        var ready = Detect();
        // A requirement can appear later (Bluetooth switched on, a build with the
        // runtime installed): check again whatever is on but was not ready.
        if (_specs.Any(s => s.Enabled(settings) && !ready[s.Name].Ready))
            foreach (var spec in _specs.Where(s => s.Enabled(settings) && !_readiness[s.Name].Ready))
                try { _readiness[spec.Name] = spec.Detect(); }
                catch (Exception e) { _readiness[spec.Name] = Readiness.No(e.GetType().Name + ": " + e.Message); }
        foreach (var spec in _specs)
        {
            var want = spec.Enabled(settings) && ready[spec.Name].Ready;
            if (spec.Resident) want = ready[spec.Name].Ready; // it switches itself off
            if (_live.TryGetValue(spec.Name, out var engine))
            {
                engine.Apply(settings);
                if (want) continue;
                _live.Remove(spec.Name);
                engine.Dispose();
                Log?.Invoke($"protocols: {spec.Name} off, unloaded");
                continue;
            }
            if (!want)
            {
                if (spec.Enabled(settings))
                    Log?.Invoke($"protocols: {spec.Name} is on but cannot run here: {ready[spec.Name].Reason}");
                continue;
            }
            engine = spec.Create();
            var name = spec.Name;
            engine.Event += o => Event?.Invoke(name, o);
            engine.Log += line => Log?.Invoke(line);
            _live[name] = engine;
            Log?.Invoke($"protocols: {name} loaded");
            Created?.Invoke(name, engine);
            engine.Apply(settings);
            if (_radioYield.GetValueOrDefault(name)) engine.SetRadioYield(true);
            if (_lastServiceState is { } st) engine.NotifyServiceState((JsonObject)st.DeepClone());
            if (_looking) engine.Look(true);
        }
    }

    public void Look(bool on)
    {
        _looking = on;
        foreach (var engine in _live.Values) engine.Look(on);
    }

    public void Look(string name, bool on) => Get(name)?.Look(on);

    /// <summary>Remembered, so an engine created later starts yielding too.</summary>
    public void SetRadioYield(string name, bool yield)
    {
        _radioYield[name] = yield;
        Get(name)?.SetRadioYield(yield);
    }

    /// <summary>Forwards a service/radio state update to all live engines and caches it for late starters.</summary>
    public void NotifyServiceState(JsonObject state)
    {
        if (_disposed) return;
        _lastServiceState = (JsonObject)state.DeepClone();
        foreach (var engine in _live.Values) engine.NotifyServiceState((JsonObject)state.DeepClone());
    }

    public bool IsUntrustedRequest(string id) => SpecForRequest(id)?.UntrustedNames ?? false;

    /// <summary>True when a protocol other than AirDrop owns the request (handled or not).</summary>
    public bool Answer(string id, bool accept)
    {
        if (SpecForRequest(id) is null) return false;
        ForRequest(id)?.Answer(id, accept);
        return true;
    }

    public bool CancelRequest(string id)
    {
        if (SpecForRequest(id) is null) return false;
        ForRequest(id)?.Cancel(id);
        return true;
    }

    public bool CancelSend(string peer, string sendId)
    {
        if (SpecForPeer(peer) is null) return false;
        ForPeer(peer)?.Cancel(sendId);
        return true;
    }

    public bool SendsUrls(string peer) => SpecForPeer(peer)?.SendsUrls ?? false;

    /// <summary>
    /// Sends to a non-AirDrop peer. False when the peer is AirDrop's; a peer of a
    /// protocol that is not loaded gets a failed send event so the UI does not wait.
    /// </summary>
    public bool Send(string id, string peer, IReadOnlyList<string> payload, bool urls)
    {
        if (SpecForPeer(peer) is not { } spec) return false;
        if (Get(spec.Name) is not { } engine)
        {
            Event?.Invoke(spec.Name, new JsonObject
            {
                ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = spec.Name + " is off",
            });
            return true;
        }
        if (urls && spec.SendsUrls) engine.SendUrls(id, peer, payload);
        else engine.SendFiles(id, peer, payload);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var engine in _live.Values)
            try { engine.Dispose(); } catch (Exception e) { Log?.Invoke("protocols: dispose " + e.Message); }
        _live.Clear();
    }
}
