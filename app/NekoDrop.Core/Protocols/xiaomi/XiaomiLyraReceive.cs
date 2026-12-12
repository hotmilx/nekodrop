// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Features;
using Hyperclix.Proto.Lyra;
using KcpSharp;

namespace NekoDrop;

internal sealed partial class XiaomiLyraClient
{
    internal async Task<IReadOnlyList<string>> ReceiveFilesAsync(
        string destination,
        Func<XiaomiIncomingOffer, Task<bool>> accept,
        Action<long, long, string>? progress,
        CancellationToken cancellationToken)
    {
        var logical = await WaitForIncomingLogicalAsync(cancellationToken);
        await using var media = await AcceptIncomingMediaAsync(
            logical, cancellationToken);
        return await ReceiveOverExpressAsync(
            logical, media, destination, accept, progress, cancellationToken);
    }

    async Task<XiaomiLogical> WaitForIncomingLogicalAsync(
        CancellationToken cancellationToken)
    {
        XiaomiLogical? incoming = null;
        while (true)
        {
            var packet = await ReceiveIncomingPacketAsync(cancellationToken);
            var (kind, _) = XiaomiLyraProtocol.Unmesh(packet);
            if (kind != 2) continue;

            var decoded = XiaomiLyraProtocol.DecodeLogical(packet);
            var clear = decoded.Encrypted
                ? incoming?.Auth?.Decrypt(decoded.Body.Span)
                    ?? throw new InvalidDataException(
                        "Xiaomi sent encrypted data before inbound authentication")
                : decoded.Body.ToArray();
            var body = LogicalInner.Parser.ParseFrom(clear);
            if (incoming is not null)
                XiaomiLyraLog.Write(
                    $"incoming logical kind={body.Kind} full={decoded.Full:X8} " +
                    $"encrypted={decoded.Encrypted} phase={incoming.Phase}" +
                    (body.Close is { } close ? $" close={close.Reason}" : ""));

            if (incoming is null)
            {
                if (body.Kind != 5 || body.Sync is not { } sync ||
                    sync.Service is not (
                        XiaomiLyraProtocol.PcShareTransferService or
                        XiaomiLyraProtocol.ShareTransferService))
                    continue;
                var local = AllocateIncomingLocal();
                incoming = new XiaomiLogical(
                    local, decoded.Full, sync.Service, sync.Trust, [])
                {
                    Remote = decoded.Local,
                    PeerLocal = decoded.Local,
                    IsIncoming = true,
                };
                _logicals[decoded.Full] = incoming;
                await _primary.SendAsync(
                    XiaomiLyraProtocol.EncodeServiceSyncReply(
                        local, decoded.Local, decoded.Full, sync.Service, _account.Uid),
                    cancellationToken);
                XiaomiLyraLog.Write(
                    $"incoming Xiaomi channel {sync.Service} full={decoded.Full:X8}");
                continue;
            }

            if (decoded.Full != incoming.Full) continue;
            incoming.Remote = decoded.Local;
            incoming.PeerLocal = decoded.Local;
            if (body.Kind == 6 && body.Auth is { } auth)
            {
                if (incoming.Auth is null)
                {
                    if (XiaomiLyraAuth.IsCertificateEnvelope(auth.Payload.Span))
                    {
                        var cached = XiaomiLyraAuth.TryLoadCachedCertificate(
                            _account, _peerType, _peerShort)
                            ?? throw new InvalidDataException(
                                "Xiaomi phone requested cached authentication but no verified certificate is available");
                        incoming.Auth = XiaomiLyraAuth.CreateCertificateServer(
                            _account, _peerType, _peerShort, cached);
                    }
                    else
                    {
                        incoming.Auth = XiaomiLyraAuth.CreateServer(
                            _account, _peerType, _peerShort);
                    }
                }
                var reply = incoming.Auth.HandleServer(auth.Payload.Span);
                if (reply is { Length: > 0 })
                    await SendLogicalAsync(
                        incoming, XiaomiLyraProtocol.EncodeAuthExchange(
                            incoming.Local, incoming.Remote, incoming.Full, reply),
                        cancellationToken);
                if (incoming.Auth.Complete)
                {
                    XiaomiLyraLog.Write(
                        $"incoming Xiaomi authentication ready full={incoming.Full:X8}");
                    var privateData = incoming.Auth.TakePrivateData();
                    if (privateData is { Length: > 0 })
                    {
                        XiaomiLyraLog.Write(
                            $"incoming private data bytes={privateData.Length} " +
                            $"head={Convert.ToHexString(privateData.AsSpan(0, Math.Min(24, privateData.Length)))}");
                        var embedded = LogicalInner.Parser.ParseFrom(privateData);
                        if (embedded.Kind == 1 && embedded.ServiceRequest is { } request)
                            await AcceptIncomingServiceAsync(
                                incoming, request, cancellationToken);
                    }
                }
                continue;
            }
            if (body.Kind == 1 && body.ServiceRequest is { } serviceRequest &&
                incoming.Auth?.Complete == true)
            {
                await AcceptIncomingServiceAsync(
                    incoming, serviceRequest, cancellationToken);
                continue;
            }
            if ((body.Kind == 3 ||
                 body.Kind == 2 ||
                 (kind == 5 && decoded.Full == incoming.Full)) &&
                incoming.Phase >= 2)
                return incoming;
        }
    }

    async Task AcceptIncomingServiceAsync(
        XiaomiLogical logical, ServiceRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Service, logical.Service, StringComparison.Ordinal))
            throw new InvalidDataException("Xiaomi logical service changed mid-handshake");
        var userData = XiaomiLyraProtocol.EncodeUserInfo(
            XiaomiLyraProtocol.WindowsSdkPlatform, "");
        var response = new LogicalInner
        {
            Kind = 2,
            ServiceResponse = new ServiceResponse
            {
                Status = 0,
                UserData = ByteString.CopyFrom(userData),
                Version = 1,
            },
        };
        var encrypted = logical.Auth!.Encrypt(response.ToByteArray());
        await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
            logical.Local, logical.Remote, logical.Full, true, encrypted),
            cancellationToken);
        logical.Phase = 2;
        XiaomiLyraLog.Write(
            $"incoming Xiaomi service accepted full={logical.Full:X8}");
    }

    Task<byte[]> ReceiveIncomingPacketAsync(CancellationToken cancellationToken) =>
        ReceiveControlPacketAsync(cancellationToken);

    async Task<XiaomiMediaServer> AcceptIncomingMediaAsync(
        XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var sdkId = BinaryPrimitives.ReadUInt32BigEndian(
            RandomNumberGenerator.GetBytes(4)) & 0x7fff_ffff;
        if (sdkId == 0) sdkId = 1;

        while (true)
        {
            var packet = await ReceiveIncomingPacketAsync(cancellationToken);
            var decoded = DecodeDataPacket(packet);
            if (decoded is null || decoded.Kind != 5 ||
                decoded.Value.Slot != logical.Local)
                continue;
            var clear = decoded.Value.Encrypted
                ? logical.Auth!.Decrypt(decoded.Value.Payload.AsSpan())
                : decoded.Value.Payload;
            if (clear.Length < 16) continue;
            XiaomiChannelControl control;
            try { control = ParseChannelControl(clear); }
            catch (Exception error) when (error is InvalidDataException or InvalidProtocolBufferException)
            {
                continue;
            }
            if (control.Kind != 2 || control.Body is not PeerPortRequest request ||
                request.Key.Length != 32)
                continue;

            var media = XiaomiMediaServer.Bind(
                _localIp, IPAddress.Parse(_endpoint.Ip), sdkId,
                request.Key.ToByteArray());
            try
            {
                var reply = BuildChannelControl(3, new PeerPortResponse
                {
                    RequestId = request.Id,
                    SdkId = sdkId,
                    Port = (uint)media.Port,
                    Version = 1,
                }.ToByteArray());
                var encrypted = logical.Auth!.Encrypt(reply);
                await SendSdkDataAsync(logical, encrypted, cancellationToken);
                await media.AcceptAssociationAsync(cancellationToken);
                XiaomiLyraLog.Write(
                    $"incoming SDK media ready id={sdkId} port={media.Port}");
                return media;
            }
            catch
            {
                await media.DisposeAsync();
                throw;
            }
        }
    }

    async Task<IReadOnlyList<string>> ReceiveOverExpressAsync(
        XiaomiLogical logical, XiaomiMediaServer media, string destination,
        Func<XiaomiIncomingOffer, Task<bool>> accept,
        Action<long, long, string>? progress,
        CancellationToken cancellationToken)
    {
        var control = new XiaomiExpressControl(media, null);
        var key = RandomNumberGenerator.GetBytes(16);
        await using var lanes = XiaomiExpressReceiveLanes.Bind(
            _localIp, IPAddress.Parse(_endpoint.Ip), key, 8);
        await control.SendRawAsync(
            XiaomiMiExpress.Handshake((ushort)lanes.Port, 8, key),
            cancellationToken);

        var offer = await control.WaitEnvelopeAsync(
            1, TimeSpan.FromSeconds(60), cancellationToken);
        var request = FileSendRequestBody.Parser.ParseFrom(offer.Body.Span);
        var files = request.Files
            .Where(file => file.Name.Length > 0 && file.Id.Length > 0)
            .Select(file => new XiaomiIncomingFile(
                file.Name, checked((long)file.Size), file.Id, file.Hash,
                file.MimeType))
            .ToArray();
        if (files.Length == 0)
            throw new InvalidDataException("Xiaomi phone sent an empty file offer");
        if (!await accept(new XiaomiIncomingOffer(
                _endpoint.Name, files, _endpoint.Ip)))
        {
            await control.SendBytesAsync(
                XiaomiLyraProtocol.EncodeFileRequestResponse(
                    request.RequestId, accept: false),
                cancellationToken);
            throw new OperationCanceledException("Xiaomi transfer declined");
        }
        await control.SendBytesAsync(
            XiaomiLyraProtocol.EncodeFileRequestResponse(
                request.RequestId, accept: true),
            cancellationToken);
        await lanes.WaitConnectedAsync(cancellationToken);

        var total = files.Sum(file => file.Size);
        long done = 0;
        var remaining = files.ToDictionary(file => file.Id, StringComparer.Ordinal);
        var saved = new List<string>();
        while (remaining.Count > 0)
        {
            var stream = await control.WaitAsync(
                evt => evt.Kind == XiaomiExpressEventKind.Send,
                TimeSpan.FromSeconds(TransferTimeoutSeconds),
                cancellationToken, allowSend: true);
            if (!remaining.Remove(stream.Tag, out var file))
                throw new InvalidDataException(
                    "Xiaomi phone opened a file not present in the offer");
            if (stream.Length >= 0 && stream.Length != file.Size)
                throw new InvalidDataException(
                    "Xiaomi file stream size does not match its offer");
            await control.BeginReceiveAsync(stream.Id, cancellationToken);
            var fileDone = 0L;
            var path = await ReceiveFileAsync(
                lanes, file, stream.Id, destination,
                count =>
                {
                    fileDone += count;
                    done += count;
                    progress?.Invoke(done, total, file.Name);
                }, cancellationToken);
            await control.EndReceiveAsync(stream.Id, cancellationToken);
            saved.Add(path);
            if (fileDone != file.Size)
                throw new InvalidDataException("Xiaomi file ended at the wrong size");
        }

        // The sender announces completion with tag 7 and then waits for tag 8.
        // Waiting for tag 8 here deadlocks both sides after the file is already
        // on disk, leaving the UI at "Receiving 100%".
        await control.WaitEnvelopeAsync(
            XiaomiLyraProtocol.CompleteRequestTag,
            TimeSpan.FromSeconds(TransferTimeoutSeconds), cancellationToken);
        await control.SendBytesAsync(
            XiaomiLyraProtocol.EncodeCompleteResponse(request.RequestId),
            cancellationToken);
        return saved;
    }

    async Task<string> ReceiveFileAsync(
        XiaomiExpressReceiveLanes lanes, XiaomiIncomingFile file,
        int streamId, string destination, Action<int> progressed,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        var safeName = IncomingFileName.Sanitize(file.Name, "xiaomi-file");
        var final = UniquePath(destination, safeName);
        var partial = final + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(
                partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess))
            {
                stream.SetLength(file.Size);
                var ranges = new SortedDictionary<long, long>();
                long written = 0;
                var eof = false;
                while (!(eof && written == file.Size))
                {
                    var chunk = await lanes.ReadAsync(cancellationToken);
                    if (chunk.Id != streamId)
                        throw new InvalidDataException("MiExpress TCP stream ID mismatch");
                    if (chunk.Data.Length == 0)
                    {
                        if (chunk.Offset != file.Size)
                            throw new InvalidDataException(
                                "MiExpress TCP end offset does not match file size");
                        eof = true;
                        continue;
                    }
                    var end = checked(chunk.Offset + chunk.Data.Length);
                    if (chunk.Offset < 0 || end > file.Size)
                        throw new InvalidDataException("MiExpress file chunk is out of range");
                    AddRange(ranges, chunk.Offset, end);
                    stream.Position = chunk.Offset;
                    await stream.WriteAsync(chunk.Data, cancellationToken);
                    written += chunk.Data.Length;
                    if (written > file.Size || ranges.Count != 1 ||
                        ranges.First().Key != 0 || ranges.First().Value != written)
                        throw new InvalidDataException(
                            "MiExpress file chunks did not form a contiguous file");
                    progressed(chunk.Data.Length);
                }
                await stream.FlushAsync(cancellationToken);
            }
            if (file.Hash.Length == 64 &&
                file.Hash.All(Uri.IsHexDigit))
            {
                await using var verify = File.OpenRead(partial);
                var hash = await SHA256.HashDataAsync(verify, cancellationToken);
                if (!Convert.ToHexString(hash).Equals(
                        file.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Xiaomi received file hash mismatch");
            }
            File.Move(partial, final, overwrite: false);
            return final;
        }
        catch
        {
            try { File.Delete(partial); } catch (IOException) { }
            throw;
        }
    }

    byte AllocateIncomingLocal()
    {
        for (var local = 128; local <= 255; local++)
            if (!_logicals.Values.Any(item => item.Local == local))
                return (byte)local;
        throw new InvalidOperationException("Too many Xiaomi logical channels");
    }

    static void AddRange(SortedDictionary<long, long> ranges, long start, long end)
    {
        if (ranges.TryGetValue(start, out var existingEnd))
        {
            if (end <= existingEnd) throw new InvalidDataException(
                "Overlapping MiExpress file chunks");
            ranges[start] = end;
            return;
        }
        var previous = ranges.LastOrDefault(pair => pair.Key < start);
        if (previous.Value > start)
            throw new InvalidDataException("Overlapping MiExpress file chunks");
        if (previous.Value != start)
            ranges[start] = end;
        else
        {
            ranges.Remove(previous.Key);
            ranges[previous.Key] = end;
        }
        if (ranges.TryGetValue(end, out var nextEnd))
        {
            ranges.Remove(end);
            ranges[previous.Value == start ? previous.Key : start] = nextEnd;
        }
    }

    static string UniquePath(string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var index = 0; index < 10_000; index++)
        {
            var candidate = Path.Combine(
                folder, index == 0 ? name : $"{stem} ({index}){extension}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(folder, $"{stem}-{Guid.NewGuid():N}{extension}");
    }
}

internal sealed class XiaomiMediaServer : IXiaomiMediaChannel
{
    const int MediaReadyDelayMilliseconds = 400;

    readonly Socket _socket;
    readonly IPAddress _peerIp;
    readonly uint _sdkId;
    readonly byte[] _key;
    readonly SemaphoreSlim _send = new(1, 1);
    XiaomiKcpServerLink? _link;

    XiaomiMediaServer(
        Socket socket, IPAddress peerIp, uint sdkId, byte[] key)
    {
        _socket = socket;
        _peerIp = peerIp;
        _sdkId = sdkId;
        _key = key;
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    internal int Port { get; }

    internal static XiaomiMediaServer Bind(
        IPAddress localIp, IPAddress peerIp, uint sdkId, byte[] key)
    {
        var socket = new Socket(
            AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(localIp, 0));
        return new XiaomiMediaServer(socket, peerIp, sdkId, key);
    }

    internal async Task AcceptAssociationAsync(CancellationToken cancellationToken)
    {
        _link = await XiaomiKcpServerLink.StartAsync(
            _socket, _peerIp, cancellationToken);
        while (true)
        {
            var packet = await _link.ReceiveAsync(cancellationToken);
            XiaomiSdkPacket media;
            if (packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
            {
                media = XiaomiLyraMedia.Decode(packet);
            }
            else
            {
                var clear = XiaomiLyraMedia.Decrypt(_key, packet);
                media = XiaomiLyraMedia.Decode(clear);
            }
            if (media.Kind is 0 or 4 && media.Id == _sdkId)
            {
                await _link.SendAsync(
                    XiaomiLyraMedia.ServerInfo(_sdkId),
                    cancellationToken);
                // The phone can drop the first encrypted application frame if
                // MiExpress starts while the server_info ACK is still queued.
                // The setup delay is invisible once the transfer starts.
                await Task.Delay(
                    TimeSpan.FromMilliseconds(MediaReadyDelayMilliseconds),
                    cancellationToken);
                return;
            }
        }
    }

    public async Task SendAsync(
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var link = _link
            ?? throw new InvalidOperationException("Xiaomi media is not associated");
        var plain = XiaomiLyraMedia.ApplicationData(data.Span);
        var packet = XiaomiLyraMedia.Encrypt(_key, plain);
        await _send.WaitAsync(cancellationToken);
        try { await link.SendAsync(packet, cancellationToken); }
        finally { _send.Release(); }
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var link = _link
            ?? throw new InvalidOperationException("Xiaomi media is not associated");
        while (true)
        {
            var packet = await link.ReceiveAsync(cancellationToken);
            if (packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
                continue;
            var clear = XiaomiLyraMedia.Decrypt(_key, packet);
            var media = XiaomiLyraMedia.Decode(clear);
            if (media.Kind == 1 && media.Values.TryGetValue(0, out var data))
                return data;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_link is not null) await _link.DisposeAsync();
        _socket.Dispose();
        _send.Dispose();
    }
}

internal sealed class XiaomiKcpServerLink : IAsyncDisposable
{
    readonly Socket _socket;
    readonly IKcpTransport<KcpConversation> _transport;
    readonly KcpConversation _conversation;
    readonly SemaphoreSlim _send = new(1, 1);

    XiaomiKcpServerLink(
        Socket socket, IKcpTransport<KcpConversation> transport,
        KcpConversation conversation)
    {
        _socket = socket;
        _transport = transport;
        _conversation = conversation;
    }

    internal static async Task<XiaomiKcpServerLink> StartAsync(
        Socket socket, IPAddress expectedPeerIp, CancellationToken cancellationToken)
    {
        var buffer = new byte[65_535];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        SocketReceiveFromResult result;
        do
        {
            result = await socket.ReceiveFromAsync(
                buffer, SocketFlags.None, any, cancellationToken);
        }
        while (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(expectedPeerIp));

        var remote = result.RemoteEndPoint;
        var first = buffer.AsSpan(0, result.ReceivedBytes).ToArray();
        socket.Connect(remote);
        var options = new KcpConversationOptions
        {
            SendWindow = 4096,
            ReceiveWindow = 4096,
            RemoteReceiveWindow = 4096,
            UpdateInterval = 10,
            NoDelay = true,
            FastResend = 2,
            DisableCongestionControl = true,
            SendQueueSize = 4096,
            ReceiveQueueSize = 4096,
        };
        var transport = KcpSocketTransport.CreateConversation(
            socket, remote, unchecked((int)0x12345678), options);
        transport.Start();
        var conversation = transport.Connection;
        await conversation.InputPakcetAsync(first, cancellationToken);
        return new XiaomiKcpServerLink(socket, transport, conversation);
    }

    internal async Task SendAsync(
        ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            if (!await _conversation.SendAsync(packet, cancellationToken) ||
                !await _conversation.FlushAsync(cancellationToken))
                throw new IOException("Xiaomi media KCP transport is closed");
        }
        finally { _send.Release(); }
    }

    internal async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var result = await _conversation.WaitToReceiveAsync(cancellationToken);
        if (result.TransportClosed)
            throw new IOException("Xiaomi media KCP transport is closed");
        var packet = new byte[result.BytesReceived];
        var received = await _conversation.ReceiveAsync(packet, cancellationToken);
        if (received.TransportClosed)
            throw new IOException("Xiaomi media KCP transport is closed");
        return packet.AsSpan(0, received.BytesReceived).ToArray();
    }

    public ValueTask DisposeAsync()
    {
        _conversation.Dispose();
        _transport.Dispose();
        _socket.Dispose();
        _send.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class XiaomiExpressReceiveLanes : IAsyncDisposable
{
    readonly TcpListener _listener;
    readonly IPAddress _peerIp;
    readonly byte[] _key;
    readonly int _count;
    readonly Channel<XiaomiFileChunk> _chunks =
        Channel.CreateBounded<XiaomiFileChunk>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    readonly CancellationTokenSource _lifecycle = new();
    readonly TaskCompletionSource _connected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ConcurrentBag<Task> _readers = [];
    int _accepted;

    XiaomiExpressReceiveLanes(
        TcpListener listener, IPAddress peerIp, byte[] key, int count)
    {
        _listener = listener;
        _peerIp = peerIp;
        _key = key;
        _count = count;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal int Port { get; }

    internal static XiaomiExpressReceiveLanes Bind(
        IPAddress localIp, IPAddress peerIp, byte[] key, int count)
    {
        var listener = new TcpListener(localIp, 0);
        listener.Start(16);
        var lanes = new XiaomiExpressReceiveLanes(listener, peerIp, key, count);
        _ = lanes.AcceptAsync();
        return lanes;
    }

    async Task AcceptAsync()
    {
        try
        {
            while (Interlocked.CompareExchange(ref _accepted, 0, 0) < _count)
            {
                var client = await _listener.AcceptTcpClientAsync(
                    _lifecycle.Token);
                var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                if (!remote.Address.Equals(_peerIp))
                {
                    client.Dispose();
                    continue;
                }
                client.NoDelay = true;
                _readers.Add(Task.Run(
                    () => ReadLaneAsync(client, _lifecycle.Token),
                    CancellationToken.None));
                if (Interlocked.Increment(ref _accepted) == _count)
                    _connected.TrySetResult();
            }
        }
        catch (Exception error) when (
            error is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            if (!_lifecycle.IsCancellationRequested)
                _connected.TrySetException(error);
        }
    }

    async Task ReadLaneAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var stream = client.GetStream();
            var header = new byte[10];
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(header, cancellationToken);
                    if (read == 0) break;
                    if (read < header.Length)
                        await stream.ReadExactlyAsync(
                            header.AsMemory(read), cancellationToken);
                    var length = BinaryPrimitives.ReadUInt32BigEndian(
                        header.AsSpan(6));
                    if (length is < 30 or > 16 * 1024 * 1024)
                        throw new InvalidDataException(
                            "Invalid MiExpress TCP packet length");
                    var body = new byte[length];
                    await stream.ReadExactlyAsync(body, cancellationToken);
                    var chunk = XiaomiMiExpress.DecodeTcp(_key, body);
                    await _chunks.Writer.WriteAsync(chunk, cancellationToken);
                }
            }
            catch (Exception error) when (
                error is IOException or SocketException or OperationCanceledException)
            {
                if (!cancellationToken.IsCancellationRequested)
                    _chunks.Writer.TryComplete(error);
            }
        }
    }

    internal async Task WaitConnectedAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await _connected.Task.WaitAsync(timeout.Token);
    }

    internal ValueTask<XiaomiFileChunk> ReadAsync(
        CancellationToken cancellationToken) =>
        _chunks.Reader.ReadAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        _lifecycle.Cancel();
        _listener.Stop();
        _chunks.Writer.TryComplete();
        await Task.WhenAll(_readers.ToArray());
        _lifecycle.Dispose();
    }
}

internal sealed record XiaomiIncomingFile(
    string Name, long Size, string Id, string Hash, string MimeType);

internal sealed record XiaomiIncomingOffer(
    string Sender, IReadOnlyList<XiaomiIncomingFile> Files, string Address);
