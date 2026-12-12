// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>
/// LAN presence and sending for Xiaomi HyperOS. Discovery is unauthenticated;
/// signing in is only required when a transfer channel is opened.
/// </summary>
public sealed class XiaomiLyraShareEngine : IBridgeEngine
{
    internal const string ProtocolName = "xiaomi-lyra";
    const string PeerPrefix = "mlx:";

    readonly object _gate = new();
    readonly Dictionary<string, XiaomiLyraEndpoint> _devices =
        new(StringComparer.Ordinal);
    readonly Dictionary<string, XiaomiLyraEndpoint> _knownDevices =
        new(StringComparer.Ordinal);
    readonly HashSet<string> _liveDevices = new(StringComparer.Ordinal);
    readonly Dictionary<string, CancellationTokenSource> _sends =
        new(StringComparer.Ordinal);
    readonly Dictionary<string, ReceiverSession> _receivers =
        new(StringComparer.Ordinal);
    readonly Dictionary<string, TaskCompletionSource<bool>> _answers =
        new(StringComparer.Ordinal);
    readonly SemaphoreSlim _discoveryGate = new(1, 1);
    CancellationTokenSource? _lifecycle;
    Task? _loop;
    bool _enabled;
    bool _disposed;
    string _name = Environment.MachineName;
    string _folder = ReceiveFolders.Default;

    public event Action<JsonObject>? Event;
    public event Action<string>? Log;

    public static bool IsPeer(string id) =>
        id.StartsWith(PeerPrefix, StringComparison.Ordinal);
    public static bool IsRequest(string id) =>
        id.StartsWith("xlyra:", StringComparison.Ordinal);

    public void Apply(Settings settings)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _name = string.IsNullOrWhiteSpace(settings.DeviceName)
                ? Environment.MachineName : settings.DeviceName.Trim();
            _folder = settings.SaveFolder;
            _enabled = settings.XiaomiShareOn;
            if (_enabled && XiaomiLyraAccountManager.TryLoad() is not null)
            {
                if (_loop is null) StartLoop();
            }
            else if (!_enabled)
            {
                StopLoop();
                ClearPeers("disabled");
            }
        }
    }

    public void Look(bool on)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled) return;
            if (on && _loop is null &&
                XiaomiLyraAccountManager.TryLoad() is not null)
                StartLoop();
        }
    }

    public void Answer(string id, bool accept)
    {
        TaskCompletionSource<bool>? answer;
        lock (_gate) _answers.TryGetValue(id, out answer);
        answer?.TrySetResult(accept);
    }

    public void SendFiles(string id, string peer, IEnumerable<string> files)
    {
        // IBridgeEngine uses id for the transfer request and peer for the
        // discovered device identity; the two must never be swapped.
        var transferId = id;
        var deviceId = peer;
        var paths = files.Where(File.Exists).ToArray();
        if (paths.Length == 0) return;
        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            if (_sends.TryGetValue(transferId, out var previous))
            {
                previous.Cancel();
            }
            _sends[transferId] = cts;
        }
        _ = Task.Run(() => SendAsync(transferId, deviceId, paths, cts));
    }

    async Task SendAsync(
        string transferId, string deviceId, string[] paths,
        CancellationTokenSource cts)
    {
        try
        {
            var account = XiaomiLyraAccountManager.TryLoad()
                ?? throw new InvalidOperationException(
                    L.T("mx.lyra.loginRequired"));
            Emit(new JsonObject
            {
                ["event"] = "send",
                ["id"] = transferId,
                ["state"] = "asking",
                ["done"] = 0,
                ["total"] = 0,
            });
            string nameHint;
            lock (_gate)
                nameHint = _knownDevices.TryGetValue(deviceId, out var prior)
                    ? prior.Name : "";
            var endpoint = await ResolveEndpointAsync(deviceId, nameHint, cts.Token)
                ?? throw new InvalidOperationException(L.T("mx.lyra.notFound"));
            await using var client = await ConnectStableAsync(
                account, deviceId, nameHint, endpoint, cts.Token);
            await client.SendFilesAsync(paths, endpoint.Name, update =>
            {
                Emit(new JsonObject
                {
                    ["event"] = "send",
                    ["id"] = transferId,
                    ["state"] = SendStateFor(update.State),
                    ["done"] = update.Done,
                    ["total"] = update.Total,
                    ["name"] = update.Name,
                });
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Emit(new JsonObject
            {
                ["event"] = "send",
                ["id"] = transferId,
                ["state"] = "cancelled",
            });
        }
        catch (Exception error)
        {
            Fail(transferId, error.Message);
            Say(error.GetType().Name + ": " + error.Message);
        }
        finally
        {
            lock (_gate)
            {
                if (_sends.TryGetValue(transferId, out var current) &&
                    ReferenceEquals(current, cts))
                    _sends.Remove(transferId);
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Discovery and the radar are refreshed on different clocks. If a stale
    /// card is clicked after one failed mDNS round, recover its current address
    /// before opening a transfer instead of failing from the empty cache.
    /// </summary>
    async Task<XiaomiLyraEndpoint?> ResolveEndpointAsync(
        string id, string peer, CancellationToken cancellationToken)
    {
        XiaomiLyraEndpoint? cached;
        var restored = false;
        int live;
        int known;
        lock (_gate)
        {
            if (_devices.TryGetValue(id, out cached))
                restored = true;
            else if (_knownDevices.TryGetValue(id, out cached))
                restored = true;
            live = _devices.Count;
            known = _knownDevices.Count;
        }
        Say($"resolve {id}: live={live}, known={known}, hit={restored}");
        if (restored)
        {
            Say($"using cached endpoint for {peer} at {cached!.Ip}:{cached.Port}");
            EmitPeer(id, cached!);
            return cached;
        }

        return await RefreshEndpointAsync(
            id, peer, force: false, cancellationToken: cancellationToken);
    }

    async Task<XiaomiLyraEndpoint?> RefreshEndpointAsync(
        string id, string peer, bool force,
        CancellationToken cancellationToken)
    {
        await _discoveryGate.WaitAsync(cancellationToken);
        try
        {
            if (!force)
                lock (_gate)
                    if (_devices.TryGetValue(id, out var known)) return known;

            Say($"cache miss for {peer}; rediscovering");
            var found = await XiaomiLyraDiscovery.DiscoverAsync(
                TimeSpan.FromSeconds(4), cancellationToken);
            var endpoint = found.FirstOrDefault(item =>
                MatchesEndpoint(item, id, peer));
            if (endpoint is null)
            {
                Say($"could not recover {peer}");
                return null;
            }
            lock (_gate)
            {
                _devices[id] = endpoint;
                _knownDevices[id] = endpoint;
                _liveDevices.Add(id);
            }
            Say($"recovered {endpoint.Name} at {endpoint.Ip}:{endpoint.Port}");
            return endpoint;
        }
        finally
        {
            _discoveryGate.Release();
        }
    }

    internal static bool MatchesEndpoint(
        XiaomiLyraEndpoint endpoint, string id, string peer)
    {
        var currentId = PeerPrefix + endpoint.Ip + ":" + endpoint.Port;
        if (string.Equals(currentId, id, StringComparison.Ordinal)) return true;
        var prior = id.StartsWith(PeerPrefix, StringComparison.Ordinal)
            ? id[PeerPrefix.Length..] : id;
        if (prior.StartsWith(endpoint.Ip + ":", StringComparison.Ordinal))
            return true;
        return !string.IsNullOrWhiteSpace(peer) &&
               string.Equals(endpoint.Name, peer, StringComparison.OrdinalIgnoreCase);
    }

    internal static string SendStateFor(XiaomiLyraSendState state) => state switch
    {
        XiaomiLyraSendState.Complete => "sent",
        XiaomiLyraSendState.Transferring => "sending",
        _ => "asking",
    };

    async Task<XiaomiLyraClient> ConnectStableAsync(
        XiaomiLyraAccount account, string id, string peer,
        XiaomiLyraEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await XiaomiLyraClient.ConnectAsync(
                    account, endpoint, _name, line => Say(line),
                    cancellationToken);
            }
            catch (Exception error) when (
                attempt == 0 && !cancellationToken.IsCancellationRequested &&
                error is IOException or SocketException or TimeoutException or
                    OperationCanceledException)
            {
                Say($"connection retry for {endpoint.Name}: " +
                    $"{error.GetType().Name}: {error.Message}");
                if (await RefreshEndpointAsync(
                        id, peer, force: true,
                        cancellationToken: cancellationToken) is { } refreshed)
                    endpoint = refreshed;
                await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
            }
        }
    }

    void StartLoop()
    {
        _lifecycle = new CancellationTokenSource();
        _loop = Task.Run(() => DiscoveryLoopAsync(_lifecycle.Token));
    }

    void StopLoop()
    {
        try { _lifecycle?.Cancel(); }
        catch (ObjectDisposedException) { }
        _lifecycle?.Dispose();
        _lifecycle = null;
        _loop = null;
    }

    async Task DiscoveryLoopAsync(CancellationToken cancellationToken)
    {
        var last = DateTimeOffset.MinValue;
        while (!cancellationToken.IsCancellationRequested)
        {
            bool looking;
            // The Xiaomi phone lists this PC through the receiver connection,
            // not through the QR receiver or the panel. Keep discovery and the
            // receive publication alive while Xiaomi Share is enabled, even
            // after the main panel closes and Protocols.Look(false) runs.
            lock (_gate) looking = _enabled;
            if (looking)
            {
                try
                {
                    await _discoveryGate.WaitAsync(cancellationToken);
                    try
                    {
                        var found = await XiaomiLyraDiscovery.DiscoverAsync(
                            TimeSpan.FromSeconds(4), cancellationToken);
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var endpoint in found)
                        {
                            // 14 is Xiaomi's macOS app: it signs in and then closes the
                            // file channel, so every send to it fails (#371).
                            if (endpoint.DeviceType is 4 or 14 or 21) continue;
                            var id = PeerPrefix + endpoint.Ip + ":" + endpoint.Port;
                            seen.Add(id);
                            var changed = false;
                            lock (_gate)
                            {
                                changed = !_liveDevices.Contains(id) ||
                                    !_devices.TryGetValue(id, out var prior) ||
                                    prior != endpoint;
                                _devices[id] = endpoint;
                                _knownDevices[id] = endpoint;
                                _liveDevices.Add(id);
                            }
                            if (changed)
                            {
                                Say($"discovered {id} at {endpoint.Ip}:{endpoint.Port}");
                                EmitPeer(id, endpoint);
                            }
                            // Discovery and receive publication are separate:
                            // mDNS only finds the phone. The receiver connection
                            // publishes this PC's Lyra receive capability so the
                            // phone's Share sheet can list it. Recreate it on a
                            // later discovery round if the connection dropped.
                            EnsureReceiver(id, endpoint);
                        }
                        if (DateTimeOffset.UtcNow - last > TimeSpan.FromSeconds(20))
                        {
                            string[] staleDevices;
                            lock (_gate)
                            {
                                staleDevices = _liveDevices
                                    .Where(key => !seen.Contains(key)).ToArray();
                                foreach (var stale in staleDevices)
                                    _liveDevices.Remove(stale);
                            }
                            foreach (var stale in staleDevices)
                            {
                                // A missed mDNS round is not proof that the Lyra
                                // connection died. Keep publishing receive
                                // capability until the connection itself closes;
                                // otherwise one lost multicast packet makes the
                                // phone drop this PC from its Share sheet.
                                Say($"not advertised: {stale}; keeping endpoint and receiver");
                                Emit(new JsonObject
                                {
                                    ["event"] = "peer_gone",
                                    ["id"] = stale,
                                });
                            }
                            last = DateTimeOffset.UtcNow;
                        }
                    }
                    finally { _discoveryGate.Release(); }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception error)
                {
                    Say("discovery: " + error.GetType().Name + ": " + error.Message);
                }
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6), cancellationToken);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    void ClearPeers(string reason)
    {
        string[] ids;
        ReceiverSession[] receivers;
        TaskCompletionSource<bool>[] answers;
        lock (_gate)
        {
            ids = _devices.Keys.ToArray();
            _devices.Clear();
            _knownDevices.Clear();
            _liveDevices.Clear();
            receivers = _receivers.Values.ToArray();
            _receivers.Clear();
            answers = _answers.Values.ToArray();
            _answers.Clear();
        }
        foreach (var receiver in receivers)
        {
            try { receiver.Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        foreach (var answer in answers) answer.TrySetResult(false);
        foreach (var id in ids)
            Emit(new JsonObject { ["event"] = "peer_gone", ["id"] = id, ["reason"] = reason });
    }

    void EnsureReceiver(string id, XiaomiLyraEndpoint endpoint)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled ||
                _receivers.ContainsKey(id))
                return;
            var cts = new CancellationTokenSource();
            var task = Task.Run(() => ReceiveLoopAsync(id, endpoint, cts));
            _receivers[id] = new ReceiverSession(cts, task);
        }
    }

    async Task ReceiveLoopAsync(
        string id, XiaomiLyraEndpoint endpoint, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var account = await XiaomiLyraAccountManager.EnsureReceiveAsync(cts.Token);
                if (account is null) return;
                await using var client = await XiaomiLyraClient.ConnectAsync(
                    account, endpoint, _name, line => Say(line),
                    cts.Token, publishReceive: true);
                Say($"receiver ready for {endpoint.Name}");
                var paths = await client.ReceiveFilesAsync(
                    _folder, offer => AskAsync(id, endpoint, offer),
                    (done, total, name) => Emit(new JsonObject
                    {
                        ["event"] = "incoming",
                        ["id"] = CurrentIncomingId(id) ?? "",
                        ["peer"] = endpoint.Ip,
                        ["address"] = endpoint.Ip,
                        ["done"] = done,
                        ["total"] = total,
                        ["name"] = name,
                    }), cts.Token);
                var incomingId = CurrentIncomingId(id);
                if (incomingId is not null)
                {
                    lock (_gate)
                    {
                        _answers.Remove(incomingId);
                        _incomingByReceiver.Remove(id);
                    }
                    Emit(new JsonObject
                    {
                        ["event"] = "stored",
                        ["id"] = incomingId,
                        ["folder"] = _folder,
                        ["names"] = new JsonArray(paths.Select(path =>
                            (JsonNode?)JsonValue.Create(
                                Path.GetFileName(path))).ToArray()),
                    });
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Say("receiver: " + error.GetType().Name + ": " + error.Message);
            var incomingId = CurrentIncomingId(id);
            if (incomingId is not null)
            {
                lock (_gate)
                {
                    _answers.Remove(incomingId);
                    _incomingByReceiver.Remove(id);
                }
                Emit(new JsonObject
                {
                    ["event"] = "lost",
                    ["id"] = incomingId,
                    ["reason"] = error is OperationCanceledException
                        ? "cancelled" : error.Message,
                });
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_receivers.TryGetValue(id, out var current) &&
                    ReferenceEquals(current.Cts, cts))
                    _receivers.Remove(id);
            }
            cts.Dispose();
        }
    }

    async Task<bool> AskAsync(
        string receiverId, XiaomiLyraEndpoint endpoint, XiaomiIncomingOffer offer)
    {
        var id = "xlyra:" + Guid.NewGuid().ToString("N");
        var answer = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _answers[id] = answer;
            _incomingByReceiver[receiverId] = id;
        }
        Emit(new JsonObject
        {
            ["event"] = "asked",
            ["id"] = id,
            ["sender"] = endpoint.Name,
            ["model"] = "Xiaomi HyperOS",
            ["trusted"] = true,
            ["peer"] = endpoint.Ip,
            ["address"] = endpoint.Ip,
            ["files"] = new JsonArray(offer.Files.Select(file =>
                (JsonNode?)new JsonObject
                {
                    ["name"] = file.Name,
                    ["size"] = file.Size,
                    ["type"] = file.MimeType,
                }).ToArray()),
            ["waits"] = true,
        });
        return await answer.Task;
    }

    readonly Dictionary<string, string> _incomingByReceiver =
        new(StringComparer.Ordinal);

    string? CurrentIncomingId(string receiverId)
    {
        lock (_gate)
            return _incomingByReceiver.GetValueOrDefault(receiverId);
    }

    void Fail(string id, string reason) => Emit(new JsonObject
    {
        ["event"] = "send",
        ["id"] = id,
        ["state"] = "failed",
        ["reason"] = reason,
    });

    void EmitPeer(string id, XiaomiLyraEndpoint endpoint) => Emit(new JsonObject
    {
        ["event"] = "peer",
        ["id"] = id,
        ["protocol"] = ProtocolName,
        ["name"] = endpoint.Name.Length > 0 ? endpoint.Name : endpoint.Ip,
        ["model"] = "Xiaomi HyperOS",
        ["address"] = endpoint.Ip,
    });

    void Emit(JsonObject value) => Event?.Invoke(value);
    void Say(string line) => Log?.Invoke("xiaomi lyra: " + line);

    public void Cancel(string id)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (!_sends.TryGetValue(id, out cts)) return;
        }
        cts.Cancel();
    }

    public void Dispose()
    {
        CancellationTokenSource[] sends;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            sends = _sends.Values.ToArray();
            _sends.Clear();
            StopLoop();
            foreach (var receiver in _receivers.Values)
            {
                try { receiver.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            _receivers.Clear();
        }
        foreach (var send in sends)
        {
            try { send.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    sealed record ReceiverSession(CancellationTokenSource Cts, Task Task);
}
