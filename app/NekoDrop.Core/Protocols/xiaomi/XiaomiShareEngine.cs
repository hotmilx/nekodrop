// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>
/// Xiaomi Share / MiDrop receiver used by MIUI and HyperOS. The phone scans a
/// pairing QR code, opens a TCP control channel, exchanges a legacy finite-field
/// DH key, and then sends a file list whose entries are fetched over HTTP/1.0.
///
/// This covers the phone-to-PC direction with Xiaomi's built-in Share UI. Native
/// MTA v1 discovery in both directions needs a different Bluetooth state machine
/// and is intentionally not guessed here.
/// </summary>
public sealed class XiaomiShareEngine : IBridgeEngine
{
    public const string Protocol = "xiaomi";
    public const int FirstPort = 38181;
    public const int LastPort = 38200;

    static readonly BigInteger DefaultP = ParseHex(
        "ad2da572b49028ecd6e5ac40eeaf0d0a834805ba11e0aaee1357f8177a2190a3");
    static readonly BigInteger DefaultG = ParseHex(
        "5c6a17022bddf71c64b656da3896a97753af89782888653e6491031f19e46b70");

    readonly object _gate = new();
    readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    TcpListener? _listener;
    CancellationTokenSource? _listenerCts;
    Task? _acceptTask;
    string _name = Environment.MachineName;
    string _folder = ReceiveFolders.Default;
    string _address = "";
    string _mac = "02:00:00:00:00:01";
    int _port;
    bool _disposed;

    public event Action<JsonObject>? Event;
    public event Action<string>? Log;

    public static bool IsRequest(string id) =>
        id.StartsWith("mx:", StringComparison.Ordinal);
    /// <summary>Its senders' peer ids (receive only: a send to one fails with a reason).</summary>
    public static bool IsPeer(string id) =>
        id.StartsWith("mx:", StringComparison.Ordinal);
    /// <summary>The QR receiver has nothing to look for; it listens while it is on.</summary>
    public void Look(bool on) { }

    public XiaomiPairingInfo? Pairing
    {
        get
        {
            lock (_gate)
            {
                return _listener is null || _port is <= 0 || _address.Length == 0
                    ? null
                    : new XiaomiPairingInfo(_address, _port, _mac);
            }
        }
    }

    void Say(string line) => Log?.Invoke("xiaomi: " + line);
    void Emit(JsonObject obj) => Event?.Invoke(obj);

    public void Apply(Settings settings)
    {
        string stopReason = "";
        bool start = false;
        lock (_gate)
        {
            if (_disposed) return;
            if (!settings.XiaomiShareOn)
            {
                if (_listener is not null) stopReason = "disabled";
            }
            else
            {
                var address = PickLocalIpv4();
                if (address is null)
                {
                    if (_listener is not null) stopReason = "no LAN IPv4 address";
                }
                else
                {
                    var targetName = string.IsNullOrWhiteSpace(settings.DeviceName)
                        ? Environment.MachineName
                        : settings.DeviceName.Trim();
                    var changed = _listener is null || _name != targetName ||
                                  _folder != settings.SaveFolder || _address != address.Value.Address;
                    _name = targetName;
                    _folder = settings.SaveFolder;
                    _address = address.Value.Address;
                    _mac = address.Value.Mac;
                    if (changed)
                    {
                        if (_listener is not null) stopReason = "settings or network changed";
                        start = true;
                    }
                }
            }
        }

        if (stopReason.Length > 0) Stop(stopReason);
        if (start) Start();
    }

    void Start()
    {
        Exception? last = null;
        for (int port = FirstPort; port <= LastPort; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start(16);
                var cts = new CancellationTokenSource();
                lock (_gate)
                {
                    if (_disposed)
                    {
                        listener.Stop();
                        cts.Dispose();
                        return;
                    }
                    _listener = listener;
                    _listenerCts = cts;
                    _port = port;
                    _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
                }
                Directory.CreateDirectory(_folder);
                Say($"ready on {_address}:{port}");
                Emit(new JsonObject { ["event"] = "xiaomi-ready", ["port"] = port, ["address"] = _address });
                return;
            }
            catch (SocketException e)
            {
                last = e;
            }
        }
        Say($"could not start: {last?.Message ?? "no free port"}");
        Emit(new JsonObject
        {
            ["event"] = "xiaomi-error",
            ["reason"] = L.T("mx.err.start"),
        });
    }

    internal int StartForTest(string folder)
    {
        lock (_gate)
        {
            _folder = folder;
            _address = IPAddress.Loopback.ToString();
            _mac = "02:00:00:00:00:01";
        }
        Start();
        lock (_gate) return _port;
    }

    void Stop(string reason)
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Session[] sessions;
        lock (_gate)
        {
            listener = _listener;
            cts = _listenerCts;
            _listener = null;
            _listenerCts = null;
            _acceptTask = null;
            _port = 0;
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
        }
        try { listener?.Stop(); } catch (SocketException) { }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var session in sessions)
        {
            session.Close();
            Emit(new JsonObject
            {
                ["event"] = "lost",
                ["id"] = session.Id,
                ["reason"] = reason == "disabled" ? "cancelled" : reason,
            });
        }
        if (listener is not null)
        {
            cts?.Dispose();
            Say($"stopped ({reason})");
            Emit(new JsonObject { ["event"] = "xiaomi-stopped" });
        }
    }

    async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e)
            {
                if (!ct.IsCancellationRequested) Say($"accept failed: {e.SocketErrorCode}");
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    async Task HandleClientAsync(TcpClient client, CancellationToken listenerToken)
    {
        string address = ((IPEndPoint?)client.Client.RemoteEndPoint)?.Address.ToString() ?? "";
        if (!IsPrivateOrLoopback(IPAddress.TryParse(address, out var ip) ? ip : IPAddress.None))
        {
            client.Dispose();
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(listenerToken);
        var ct = linked.Token;
        ConnectionState state = new(client, address);
        try
        {
            client.NoDelay = true;
            using var reader = new StreamReader(
                client.GetStream(), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false,
                bufferSize: 16 * 1024, leaveOpen: true);
            while (!ct.IsCancellationRequested)
            {
                string? raw = await reader.ReadLineAsync(ct);
                if (raw is null) break;
                var line = raw.Trim().Trim('\0');
                if (line.Length == 0) continue;
                if (line[0] == '{')
                {
                    if (!await HandleControlAsync(state, line, ct))
                        break;
                }
                else
                {
                    if (state.Secret is null) continue;
                    await HandleEncryptedAsync(state, line, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException e) { Say($"connection ended: {e.Message}"); }
        catch (Exception e) { Say($"connection error: {e.GetType().Name}: {e.Message}"); }
        finally
        {
            Session? pending = null;
            lock (_gate)
            {
                if (state.Session is not null && _sessions.TryGetValue(state.Session.Id, out var s))
                {
                    _sessions.Remove(s.Id);
                    pending = s;
                }
            }
            if (pending is not null && !pending.Started)
            {
                pending.Close();
                Emit(new JsonObject
                {
                    ["event"] = "lost",
                    ["id"] = pending.Id,
                    ["reason"] = L.T("mx.err.disconnected"),
                });
            }
            client.Dispose();
        }
    }

    async Task<bool> HandleControlAsync(ConnectionState state, string line, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(line);
        if (!doc.RootElement.TryGetProperty("iq", out var iq) ||
            !iq.TryGetProperty("action", out var action) ||
            action.GetString() != "send_pk")
            return true;

        if (!iq.TryGetProperty("param", out var paramNode) || paramNode.GetString() is not { Length: > 0 } encoded)
            return false;
        var paramJson = Uri.UnescapeDataString(encoded);
        using var paramDoc = JsonDocument.Parse(paramJson);
        if (!paramDoc.RootElement.TryGetProperty("pk", out var keyNode) ||
            keyNode.GetString() is not { Length: > 0 } peerKey)
            return false;

        var peer = ParsePublicKey(peerKey);
        BigInteger privateKey;
        BigInteger publicKey;
        do
        {
            privateKey = RandomBelow(peer.P - 3) + 2;
            publicKey = BigInteger.ModPow(peer.G, privateKey, peer.P);
        }
        while (publicKey <= 1 || publicKey >= peer.P - 1);

        state.Secret = BigInteger.ModPow(peer.Y, privateKey, peer.P).ToByteArray(
            isUnsigned: true, isBigEndian: true);
        state.Secret = LeftPad(state.Secret, ByteLength(peer.P));
        state.PeerName = iq.TryGetProperty("from", out var from) && from.GetString() is { Length: > 0 } name
            ? SanitizeText(name, 96)
            : L.T("mx.sender");
        int profile = iq.TryGetProperty("profile", out var profileNode) &&
                      profileNode.TryGetInt32(out var p) ? p : 1;
        int version = iq.TryGetProperty("versionCode", out var versionNode) &&
                      versionNode.TryGetInt32(out var v) ? v : 34805;
        var localKey = BuildPublicKey(publicKey, peer.P, peer.G);
        var replyParams = Uri.EscapeDataString(JsonSerializer.Serialize(new { pk = localKey }));
        var reply = new JsonObject
        {
            ["iq"] = new JsonObject
            {
                ["type"] = "set",
                ["xmlns"] = "http://www.xiaomi.com/midrop",
                ["action"] = "send_pk_ack",
                ["param"] = replyParams,
                ["profile"] = profile,
                ["versionCode"] = version,
            }
        };
        await state.SendLineAsync(reply.ToJsonString(), ct);
        Say($"control channel ready from {state.PeerName} ({state.PeerAddress})");
        return true;
    }

    async Task HandleEncryptedAsync(ConnectionState state, string line, CancellationToken ct)
    {
        string text;
        try { text = DecryptPacket(state.Secret!, line); }
        catch (CryptographicException) { return; }
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("ping", out var ping))
        {
            var pong = new JsonObject
            {
                ["pong"] = new JsonObject
                {
                    ["type"] = "pong",
                    ["id"] = ping.TryGetProperty("id", out var pingId) && pingId.ValueKind != JsonValueKind.Undefined
                        ? JsonNode.Parse(pingId.GetRawText())
                        : null,
                }
            };
            await state.SendEncryptedAsync(pong.ToJsonString(), ct);
            return;
        }

        if (!doc.RootElement.TryGetProperty("iq", out var iq) ||
            !iq.TryGetProperty("action", out var action) ||
            action.GetString() != "send_files2" ||
            !iq.TryGetProperty("param", out var paramNode) ||
            paramNode.GetString() is not { Length: > 0 } encoded)
            return;

        var files = ParseFileList(encoded, out var taskId);
        if (files.Count == 0) return;
        var id = "mx:" + (taskId.Length > 0 ? taskId : Guid.NewGuid().ToString("N")[..12]);
        var session = new Session(id, state, files, _folder);
        lock (_gate)
        {
            if (state.Session is not null || _disposed || _sessions.ContainsKey(id))
            {
                session.Close();
                return;
            }
            state.Session = session;
            _sessions[id] = session;
        }

        var display = new JsonArray(files.Take(1000).Select(f => (JsonNode?)new JsonObject
        {
            ["name"] = f.Name,
            ["type"] = f.Type,
            ["size"] = f.Size,
        }).ToArray());
        Emit(new JsonObject
        {
            ["event"] = "asked",
            ["id"] = id,
            ["sender"] = state.PeerName,
            ["model"] = "Xiaomi HyperOS",
            ["peer"] = state.PeerAddress,
            ["address"] = state.PeerAddress,
            ["files"] = display,
            ["waits"] = true,
        });
        Say($"request from {state.PeerName}: {files.Count} file(s)");
        _ = ExpireSessionAsync(session);
    }

    async Task ExpireSessionAsync(Session session)
    {
        await Task.Delay(TimeSpan.FromMinutes(10));
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.Id, out var current) ||
                !ReferenceEquals(current, session) || session.Started)
                return;
            _sessions.Remove(session.Id);
        }
        session.Close();
        Emit(new JsonObject
        {
            ["event"] = "lost",
            ["id"] = session.Id,
            ["reason"] = "cancelled",
        });
    }

    List<FileEntry> ParseFileList(string encoded, out string taskId)
    {
        taskId = "";
        using var doc = JsonDocument.Parse(Uri.UnescapeDataString(encoded));
        if (!doc.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];
        var files = new List<FileEntry>();
        foreach (var item in list.EnumerateArray())
        {
            if (files.Count >= 10000) break;
            string name = item.TryGetProperty("name", out var nameNode) ? nameNode.GetString() ?? "" : "";
            string uri = item.TryGetProperty("uri", out var uriNode) ? uriNode.GetString() ?? "" : "";
            if (uri.Length == 0) continue;
            long size = item.TryGetProperty("sze", out var sizeNode) &&
                        sizeNode.TryGetInt64(out var parsedSize) ? Math.Max(0, parsedSize) : 0;
            string md5 = item.TryGetProperty("md5", out var md5Node) ? md5Node.GetString() ?? "" : "";
            string type = item.TryGetProperty("type", out var typeNode) ? typeNode.GetString() ?? "" : "";
            bool dir = item.TryGetProperty("is_dir", out var dirNode) &&
                       dirNode.ValueKind == JsonValueKind.True;
            if (name.Length == 0) name = "xiaomi-file";
            files.Add(new FileEntry(IncomingFileName.Sanitize(name, "xiaomi-file"), size, md5, uri, type, dir));
        }
        return files;
    }

    public void Answer(string id, bool accept)
    {
        Session? session;
        lock (_gate) _sessions.TryGetValue(id, out session);
        if (session is null || session.Started) return;
        if (!accept)
        {
            lock (_gate) _sessions.Remove(id);
            session.Close();
            return;
        }
        if (!session.TryStart()) return;
        _ = Task.Run(() => ReceiveFilesAsync(session));
    }

    public void Cancel(string id)
    {
        Session? session;
        lock (_gate)
        {
            _sessions.Remove(id, out session);
        }
        if (session is null) return;
        session.Close();
        Emit(new JsonObject { ["event"] = "lost", ["id"] = id, ["reason"] = "cancelled" });
    }

    /// <summary>Phone-to-PC is supported; PC-to-phone still needs MTA v1's BLE state machine.</summary>
    public void SendFiles(string id, string peer, IEnumerable<string> files) =>
        Emit(new JsonObject
        {
            ["event"] = "send",
            ["id"] = id,
            ["state"] = "failed",
            ["reason"] = L.T("mx.err.sendUnsupported"),
        });

    async Task ReceiveFilesAsync(Session session)
    {
        var ct = session.Token;
        var names = new List<string>();
        long total = session.Files.Where(f => !f.IsDirectory).Sum(f => Math.Max(0, f.Size));
        long completed = 0;
        try
        {
            Directory.CreateDirectory(_folder);
            foreach (var file in session.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (file.IsDirectory) continue;
                Emit(new JsonObject
                {
                    ["event"] = "incoming",
                    ["id"] = session.Id,
                    ["peer"] = session.PeerAddress,
                    ["address"] = session.PeerAddress,
                    ["done"] = completed,
                    ["total"] = total,
                });
                var before = completed;
                var saved = await DownloadFileAsync(session, file, n =>
                {
                    var done = before + n;
                    Emit(new JsonObject
                    {
                        ["event"] = "incoming",
                        ["id"] = session.Id,
                        ["peer"] = session.PeerAddress,
                        ["address"] = session.PeerAddress,
                        ["done"] = done,
                        ["total"] = total,
                    });
                }, ct);
                names.Add(saved.Name);
                completed = before + saved.Bytes;
            }
            if (names.Count == 0) throw new InvalidDataException(L.T("mx.err.empty"));
            lock (_gate) _sessions.Remove(session.Id);
            Emit(new JsonObject
            {
                ["event"] = "stored",
                ["id"] = session.Id,
                ["folder"] = _folder,
                ["names"] = new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
            });
            Say($"stored {names.Count} file(s) from {session.PeerName}");
        }
        catch (OperationCanceledException)
        {
            Emit(new JsonObject { ["event"] = "lost", ["id"] = session.Id, ["reason"] = "cancelled" });
        }
        catch (Exception e)
        {
            Say($"receive failed: {e.GetType().Name}: {e.Message}");
            Emit(new JsonObject
            {
                ["event"] = "lost",
                ["id"] = session.Id,
                ["reason"] = e.Message,
            });
        }
        finally
        {
            lock (_gate) _sessions.Remove(session.Id);
            session.Close();
        }
    }

    async Task<(string Name, long Bytes)> DownloadFileAsync(
        Session session, FileEntry file, Action<long> onBytes, CancellationToken ct)
    {
        var target = ResolveFileUri(session.PeerAddress, file.Uri);
        using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));
        await client.ConnectAsync(target.Host, target.Port, connectCts.Token);
        using var remote = client.GetStream();
        var request = Encoding.ASCII.GetBytes(
            $"GET {target.PathAndQuery} HTTP/1.0\r\nHost: {target.Host}:{target.Port}\r\nConnection: close\r\n\r\n");
        await remote.WriteAsync(request, ct);
        await remote.FlushAsync(ct);

        var header = new MemoryStream();
        var one = new byte[1];
        int matched = 0;
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(TimeSpan.FromSeconds(15));
        while (header.Length < 32 * 1024)
        {
            int n = await remote.ReadAsync(one, headerCts.Token);
            if (n == 0) break;
            header.WriteByte(one[0]);
            matched = (matched, one[0]) switch
            {
                (0, (byte)'\r') => 1,
                (1, (byte)'\n') => 2,
                (2, (byte)'\r') => 3,
                (3, (byte)'\n') => 4,
                (_, (byte)'\r') => 1,
                _ => 0,
            };
            if (matched == 4) break;
        }
        if (matched != 4) throw new IOException(L.T("mx.err.http"));
        var headerText = Encoding.Latin1.GetString(header.ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(lines[0].Split(' ').ElementAtOrDefault(1), out var status) || status != 200)
            throw new IOException(L.T("mx.err.http"));

        var lengths = new HashSet<long>();
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!long.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
                length < 0)
                throw new IOException(L.T("mx.err.http"));
            lengths.Add(length);
        }
        if (lengths.Count > 1) throw new IOException(L.T("mx.err.http"));
        long expected = file.Size > 0 ? file.Size : lengths.FirstOrDefault();
        if (expected <= 0) throw new IOException(L.T("mx.err.http"));

        var part = Path.Combine(_folder, $".nekodrop-xiaomi-{Guid.NewGuid():N}.part");
        long received = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        try
        {
            await using (var output = new FileStream(
                part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
                using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bodyCts.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    int n;
                    while ((n = await remote.ReadAsync(buffer, bodyCts.Token)) > 0)
                    {
                        if (received + n > expected)
                            throw new InvalidDataException(L.T("mx.err.size"));
                        await output.WriteAsync(buffer.AsMemory(0, n), ct);
                        hash.AppendData(buffer, 0, n);
                        received += n;
                        bodyCts.CancelAfter(TimeSpan.FromSeconds(60));
                        onBytes(received);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            if (received != expected) throw new InvalidDataException(L.T("mx.err.size"));
            if (file.Md5.Length > 0 &&
                !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Md5, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L.T("mx.err.md5"));
            var name = Publish(part, _folder, file.Name, ct);
            return (name, received);
        }
        catch
        {
            try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static Uri ResolveFileUri(string peerAddress, string raw)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out var absolute))
        {
            if (absolute.Scheme != Uri.UriSchemeHttp ||
                !string.IsNullOrEmpty(absolute.UserInfo) ||
                !IPAddress.TryParse(absolute.Host, out var host) ||
                !IPAddress.TryParse(peerAddress, out var peer) ||
                !host.Equals(peer))
                throw new InvalidDataException(L.T("mx.err.uri"));
            return absolute;
        }
        if (!raw.StartsWith(':') || raw.Length < 2) throw new InvalidDataException(L.T("mx.err.uri"));
        int slash = raw.IndexOf('/');
        var portText = slash < 0 ? raw[1..] : raw[1..slash];
        if (!int.TryParse(portText, out var port) || port is <= 0 or > 65535)
            throw new InvalidDataException(L.T("mx.err.uri"));
        var path = slash < 0 ? "/" : raw[slash..];
        if (!path.StartsWith('/') || path.Any(char.IsControl))
            throw new InvalidDataException(L.T("mx.err.uri"));
        return new Uri($"http://{peerAddress}:{port}{path}");
    }

    static string Publish(string part, string folder, string name, CancellationToken ct)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var candidate = name;
        for (int suffix = 1; ; suffix++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(part, Path.Combine(folder, candidate), overwrite: false);
                return candidate;
            }
            catch (IOException e) when (e.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7))
            {
                candidate = suffix < 10000
                    ? $"{stem} ({suffix}){extension}"
                    : $"{stem}_{Guid.NewGuid():N}{extension}";
            }
        }
    }

    public string PairingPayload(string ssid, string networkKey)
    {
        XiaomiPairingInfo pairing = Pairing ?? throw new InvalidOperationException(L.T("mx.err.notReady"));
        return BuildPairingPayload(_name, pairing.Address, pairing.Port, pairing.Mac, ssid, networkKey);
    }

    internal static string BuildPairingPayload(
        string deviceName, string address, int port, string mac, string ssid, string networkKey)
    {
        var ap = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            ss = ssid,
            pd = networkKey,
            ip = address,
            pt = port,
        })));
        var bt = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            ad = mac,
            fiveg = 1,
            p2 = 1,
        }).Replace("\"fiveg\"", "\"5g\"", StringComparison.Ordinal)));
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceName)))[..10].ToLowerInvariant();
        var outer = JsonSerializer.Serialize(new
        {
            ap,
            bt,
            ic = 1,
            id,
            nm = deviceName,
            rq = 0,
            sa = 1,
            vs = 34805,
        });
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(outer));
    }

    public static XiaomiNetworkHint ReadNetworkHint()
    {
        var address = PickLocalIpv4();
        var (ssid, networkKey) = ReadWifiProfile();
        return new XiaomiNetworkHint(address?.Address ?? "", ssid, networkKey, address?.Mac ?? "");
    }

    static (string Ssid, string NetworkKey) ReadWifiProfile()
    {
        string ssid = "";
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("netsh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var arg in new[] { "wlan", "show", "interfaces" })
                psi.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) return ("", "");
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            foreach (var line in text.Split('\n'))
            {
                var clean = line.Trim();
                if (!clean.Contains("SSID", StringComparison.OrdinalIgnoreCase) ||
                    clean.Contains("BSSID", StringComparison.OrdinalIgnoreCase))
                    continue;
                var colon = clean.IndexOf(':');
                if (colon > 0)
                {
                    ssid = clean[(colon + 1)..].Trim();
                    break;
                }
            }
        }
        catch (Exception) { return ("", ""); }
        // The Wi-Fi password is never read from Windows (netsh ... key=clear): the
        // user types it into the pairing window only when the phone needs it.
        return (ssid, "");
    }

    static (string Address, string Mac)? PickLocalIpv4()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && !IsVirtualAdapter(n) &&
                    (n.Name == "nekodrop" ||
                     n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet))
                .Select(n => (Nic: n, Props: n.GetIPProperties()))
                .Where(x => x.Props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any)))
                .OrderBy(x => x.Nic.Name == "nekodrop" ? 2 :
                              x.Nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 : 1)
                .SelectMany(x => x.Props.UnicastAddresses.Select(a => (x.Nic, Address: a.Address)))
                .Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork)
                .Where(x => IsPrivateOrLoopback(x.Address))
                .Select(x => ((string Address, string Mac)?)(
                    x.Address.ToString(), FormatMac(x.Nic.GetPhysicalAddress())))
                .FirstOrDefault();
        }
        catch (NetworkInformationException) { return null; }
    }

    static bool IsVirtualAdapter(NetworkInterface n)
    {
        if (string.Equals(n.Name, "nekodrop", StringComparison.OrdinalIgnoreCase)) return false;
        var text = n.Name + " " + n.Description;
        foreach (var token in new[]
                 {
                     "vEthernet", "Hyper-V", "WSL", "VirtualBox", "VMware", "ZeroTier",
                     "OpenVPN", "WireGuard", "Tailscale", "TAP-Windows", "Virtual",
                 })
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool IsPrivateOrLoopback(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 &&
            (bytes[0] == 10 ||
             bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
             bytes[0] == 192 && bytes[1] == 168 ||
             bytes[0] == 100 && bytes[1] is >= 64 and <= 127 ||
             bytes[0] == 169 && bytes[1] == 254);
    }

    static string FormatMac(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 6
            ? string.Join(':', bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)))
            : "02:00:00:00:00:01";
    }

    static string SanitizeText(string text, int max)
    {
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }

    internal static (BigInteger Y, BigInteger P, BigInteger G) ParsePublicKey(string base64)
    {
        var data = Convert.FromBase64String(base64);
        var outer = ReadTlv(data, 0);
        RequireTag(outer, 0x30);
        var alg = ReadTlv(data, outer.Offset);
        RequireTag(alg, 0x30);
        var bits = ReadTlv(data, alg.End);
        RequireTag(bits, 0x03);
        if (bits.Length < 2 || data[bits.Offset] != 0) throw new InvalidDataException(L.T("mx.err.key"));
        var y = ReadTlv(data, bits.Offset + 1);
        RequireTag(y, 0x02);
        var oid = ReadTlv(data, alg.Offset);
        RequireTag(oid, 0x06);
        var parameters = ReadTlv(data, oid.End);
        RequireTag(parameters, 0x30);
        var p = ReadTlv(data, parameters.Offset);
        RequireTag(p, 0x02);
        var g = ReadTlv(data, p.End);
        RequireTag(g, 0x02);
        var pValue = new BigInteger(data.AsSpan(p.Offset, p.Length), isUnsigned: true, isBigEndian: true);
        var gValue = new BigInteger(data.AsSpan(g.Offset, g.Length), isUnsigned: true, isBigEndian: true);
        var yValue = new BigInteger(data.AsSpan(y.Offset, y.Length), isUnsigned: true, isBigEndian: true);
        if (pValue <= 3 || gValue <= 1 || gValue >= pValue || yValue <= 1 || yValue >= pValue)
            throw new InvalidDataException(L.T("mx.err.key"));
        return (yValue, pValue, gValue);
    }

    internal static string BuildPublicKey(BigInteger y, BigInteger p, BigInteger g)
    {
        var paramsValue = Tlv(0x30, DerInteger(p).Concat(DerInteger(g)).ToArray());
        var oid = new byte[] { 0x06, 0x09, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x03, 0x01 };
        var alg = Tlv(0x30, oid.Concat(paramsValue).ToArray());
        var bits = Tlv(0x03, new byte[] { 0 }.Concat(DerInteger(y)).ToArray());
        return Convert.ToBase64String(Tlv(0x30, alg.Concat(bits).ToArray()));
    }

    internal static string EncryptPacket(byte[] secret, string text)
    {
#pragma warning disable SYSLIB0021, SYSLIB0022
        using var des = DES.Create();
#pragma warning restore SYSLIB0021, SYSLIB0022
        des.Mode = CipherMode.ECB;
        des.Padding = PaddingMode.PKCS7;
        des.Key = secret.AsSpan(0, 8).ToArray();
        var input = Encoding.UTF8.GetBytes(text);
        using var encryptor = des.CreateEncryptor();
        return Convert.ToBase64String(encryptor.TransformFinalBlock(input, 0, input.Length));
    }

    internal static string DecryptPacket(byte[] secret, string base64)
    {
#pragma warning disable SYSLIB0021, SYSLIB0022
        using var des = DES.Create();
#pragma warning restore SYSLIB0021, SYSLIB0022
        des.Mode = CipherMode.ECB;
        des.Padding = PaddingMode.PKCS7;
        des.Key = secret.AsSpan(0, 8).ToArray();
        var input = Convert.FromBase64String(base64);
        using var decryptor = des.CreateDecryptor();
        return Encoding.UTF8.GetString(decryptor.TransformFinalBlock(input, 0, input.Length));
    }

    internal static (byte[] Public, byte[] Shared) TestKeyExchange()
    {
        var x1 = RandomBelow(DefaultP - 3) + 2;
        var x2 = RandomBelow(DefaultP - 3) + 2;
        var y1 = BigInteger.ModPow(DefaultG, x1, DefaultP);
        var y2 = BigInteger.ModPow(DefaultG, x2, DefaultP);
        var shared1 = LeftPad(BigInteger.ModPow(y2, x1, DefaultP).ToByteArray(true, true), ByteLength(DefaultP));
        var shared2 = LeftPad(BigInteger.ModPow(y1, x2, DefaultP).ToByteArray(true, true), ByteLength(DefaultP));
        if (!shared1.SequenceEqual(shared2)) throw new InvalidOperationException("Xiaomi DH key exchange mismatch");
        var parsed = ParsePublicKey(BuildPublicKey(y1, DefaultP, DefaultG));
        if (parsed.Y != y1 || parsed.P != DefaultP || parsed.G != DefaultG)
            throw new InvalidOperationException("Xiaomi public key round-trip failed");
        return (BuildPublicKey(y1, DefaultP, DefaultG) is var key ? Convert.FromBase64String(key) : [],
                shared1);
    }

    internal static (string PublicKey, BigInteger PrivateKey, BigInteger P, BigInteger G) NewSenderKey()
    {
        var privateKey = RandomBelow(DefaultP - 3) + 2;
        var publicKey = BigInteger.ModPow(DefaultG, privateKey, DefaultP);
        return (BuildPublicKey(publicKey, DefaultP, DefaultG), privateKey, DefaultP, DefaultG);
    }

    static BigInteger RandomBelow(BigInteger exclusive)
    {
        int length = ByteLength(exclusive);
        while (true)
        {
            var bytes = RandomNumberGenerator.GetBytes(length);
            bytes[0] &= 0x7f;
            var value = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            value %= exclusive;
            if (value >= 0) return value;
        }
    }

    static BigInteger ParseHex(string hex) =>
        new(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);

    static int ByteLength(BigInteger value) =>
        Math.Max(1, value.ToByteArray(isUnsigned: true, isBigEndian: true).Length);

    static byte[] LeftPad(byte[] value, int length)
    {
        if (value.Length >= length) return value[^length..];
        var padded = new byte[length];
        value.CopyTo(padded, length - value.Length);
        return padded;
    }

    static byte[] DerInteger(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        while (bytes.Length > 1 && bytes[0] == 0) bytes = bytes[1..];
        if ((bytes[0] & 0x80) != 0) bytes = new byte[] { 0 }.Concat(bytes).ToArray();
        return Tlv(0x02, bytes);
    }

    static byte[] Tlv(byte tag, byte[] value) =>
        new[] { tag }.Concat(DerLength(value.Length)).Concat(value).ToArray();

    static byte[] DerLength(int length)
    {
        if (length < 0x80) return new[] { (byte)length };
        var bytes = new List<byte>();
        int value = length;
        while (value > 0)
        {
            bytes.Insert(0, (byte)(value & 0xff));
            value >>= 8;
        }
        return new byte[] { (byte)(0x80 | bytes.Count) }.Concat(bytes).ToArray();
    }

    readonly record struct TlvView(byte Tag, int Offset, int Length, int End);

    static TlvView ReadTlv(byte[] data, int offset)
    {
        if (offset < 0 || offset + 2 > data.Length) throw new InvalidDataException(L.T("mx.err.key"));
        byte tag = data[offset++];
        int length = data[offset++];
        if ((length & 0x80) != 0)
        {
            int count = length & 0x7f;
            if (count is <= 0 or > 4 || offset + count > data.Length)
                throw new InvalidDataException(L.T("mx.err.key"));
            length = 0;
            for (int i = 0; i < count; i++) length = length * 256 + data[offset++];
        }
        if (length < 0 || offset + length > data.Length) throw new InvalidDataException(L.T("mx.err.key"));
        return new TlvView(tag, offset, length, offset + length);
    }

    static void RequireTag(TlvView value, byte tag)
    {
        if (value.Tag != tag) throw new InvalidDataException(L.T("mx.err.key"));
    }

    sealed class ConnectionState(TcpClient client, string peerAddress)
    {
        readonly SemaphoreSlim _writeLock = new(1, 1);
        public TcpClient Client { get; } = client;
        public string PeerAddress { get; } = peerAddress;
        public string PeerName { get; set; } = L.T("mx.sender");
        public byte[]? Secret { get; set; }
        public Session? Session { get; set; }

        public async Task SendLineAsync(string line, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                await Client.GetStream().WriteAsync(bytes, ct);
                await Client.GetStream().FlushAsync(ct);
            }
            finally { _writeLock.Release(); }
        }

        public Task SendEncryptedAsync(string text, CancellationToken ct) =>
            SendLineAsync(EncryptPacket(Secret ?? throw new InvalidOperationException(), text), ct);
    }

    sealed class Session(
        string id, ConnectionState connection, List<FileEntry> files, string folder)
    {
        readonly CancellationTokenSource _cts = new();
        int _started;
        public string Id { get; } = id;
        public string PeerAddress { get; } = connection.PeerAddress;
        public string PeerName { get; } = connection.PeerName;
        public List<FileEntry> Files { get; } = files;
        public string Folder { get; } = folder;
        public bool Started => Volatile.Read(ref _started) != 0;
        public CancellationToken Token => _cts.Token;

        public bool TryStart() => Interlocked.CompareExchange(ref _started, 1, 0) == 0;

        public void Close()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { connection.Client.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop("application exit");
    }
}

public sealed record XiaomiPairingInfo(string Address, int Port, string Mac);
public sealed record XiaomiNetworkHint(string Address, string Ssid, string NetworkKey, string Mac);

internal sealed record FileEntry(
    string Name, long Size, string Md5, string Uri, string Type, bool IsDirectory);
