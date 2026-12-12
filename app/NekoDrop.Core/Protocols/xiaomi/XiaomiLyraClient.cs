// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Auth;
using Hyperclix.Proto.Features;
using Hyperclix.Proto.Lyra;
using KcpSharp;

namespace NekoDrop;

/// <summary>
/// Independent LAN implementation of Xiaomi HyperConnect Lyra and MiShare.
/// No Xiaomi PC binary or ADB process is used at runtime.
/// </summary>
internal sealed partial class XiaomiLyraClient : IAsyncDisposable
{
    const uint ConversationId = 0x12345678;
    const int TransferTimeoutSeconds = 60;
    const int IdleTransferTimeoutSeconds = 120;
    const int NetworkTimeoutSeconds = 20;

    readonly XiaomiLyraAccount _account;
    readonly XiaomiLyraEndpoint _endpoint;
    readonly string _deviceName;
    readonly IPAddress _localIp;
    readonly XiaomiKcpLink _primary;
    readonly bool _publishReceive;
    readonly CancellationTokenSource _lifecycle = new();
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly ConcurrentDictionary<uint, XiaomiLogical> _logicals = new();
    readonly Channel<byte[]> _controlIncoming =
        Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false,
        });
    Task? _receiveLoop;
    NetworkDevice _ownDevice = new();
    XiaomiLogical? _networking;
    string _peerShort = "";
    int _peerType;
    int _nextLocal = 1;
    bool _networkingReady;

    XiaomiLyraClient(
        XiaomiLyraAccount account, XiaomiLyraEndpoint endpoint,
        string deviceName, IPAddress localIp, XiaomiKcpLink primary,
        bool publishReceive)
    {
        _account = account;
        _endpoint = endpoint;
        _deviceName = deviceName;
        _localIp = localIp;
        _primary = primary;
        _publishReceive = publishReceive;
    }

    internal static async Task<XiaomiLyraClient> ConnectAsync(
        XiaomiLyraAccount account, XiaomiLyraEndpoint endpoint,
        string deviceName, Action<string>? progress,
        CancellationToken cancellationToken = default, bool publishReceive = false)
    {
        var localIp = XiaomiLyraDiscovery.FindLocalIp(endpoint.Ip)
            ?? throw new IOException("No local IPv4 address is on the phone's network");
        var link = new XiaomiKcpLink(localIp, IPAddress.Parse(endpoint.Ip), endpoint.Port);
        var client = new XiaomiLyraClient(
            account, endpoint, deviceName, localIp, link, publishReceive);
        try
        {
            progress?.Invoke($"connecting to {endpoint.Name} at {endpoint.Ip}:{endpoint.Port}");
            await client.HandshakeAsync(progress, cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    internal XiaomiLyraEndpoint Endpoint => _endpoint;
    internal string LocalIp => _localIp.ToString();
    internal bool IsReady => _networkingReady;

    async Task HandshakeAsync(Action<string>? progress, CancellationToken cancellationToken)
    {
        var sync = XiaomiLyraProtocol.EncodePhysicalSync(
            _deviceName, _account.ShortId, _account.AccountId,
            (uint)_account.DeviceType, XiaomiLyraProtocol.MediumLan,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await _primary.SendAsync(sync, cancellationToken);
        var reply = await WaitPhysicalSyncAsync(cancellationToken);
        var peer = reply.Device
            ?? throw new InvalidDataException("Xiaomi phone physical reply has no device identity");
        _peerShort = Encoding.UTF8.GetString(peer.ShortId.Span);
        _peerType = checked((int)peer.DeviceType);
        progress?.Invoke($"physical session established with {peer.Name}");

        StartReceiveLoop();
        _ownDevice = XiaomiLyraProtocol.BuildNetworkDevice(
            _account, _deviceName, _localIp.ToString(), _primary.LocalPort,
            _publishReceive);
        _networking = await OpenLogicalAsync(
            XiaomiLyraProtocol.NetworkingService, XiaomiLyraProtocol.PairTrust, [], progress,
            cancellationToken);
        _networkingReady = true;
        progress?.Invoke("Xiaomi account authentication and networking ready");
    }

    async Task<PhysicalSyncReply> WaitPhysicalSyncAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(NetworkTimeoutSeconds));
        while (true)
        {
            var packet = await _primary.ReceiveAsync(timeout.Token);
            var decoded = XiaomiLyraProtocol.DecodePhysical(packet);
            if (decoded.SyncReply is { } reply) return reply;
            await HandlePhysicalAsync(decoded, cancellationToken);
        }
    }

    async Task HandlePhysicalAsync(
        PhysicalDecoded frame, CancellationToken cancellationToken)
    {
        if (frame.Heartbeat is { } heartbeat)
        {
            var ack = new PhysicalFrameInner
            {
                Id = 0,
                Kind = 5,
                HeartbeatAck = new PhysicalHeartbeatAck
                {
                    UptimeMs = (ulong)Environment.TickCount64,
                    RequestStatus = heartbeat.Status,
                    RequestUptimeMs = heartbeat.UptimeMs,
                    RequestField4 = 0,
                },
            };
            var packet = XiaomiLyraProtocol.Mesh(1, new PhysicalOuter
            {
                Envelope = new PhysicalEnvelope { Frame = ack },
            }.ToByteArray());
            await _primary.SendAsync(packet, cancellationToken);
        }
        else if (frame.Close is not null)
        {
            throw new IOException("Xiaomi phone closed the Lyra physical session");
        }
    }

    async Task<XiaomiLogical> OpenLogicalAsync(
        string service, uint trust, byte[] userData, Action<string>? progress,
        CancellationToken cancellationToken)
    {
        var local = AllocateLocal();
        var full = BinaryPrimitives.ReadUInt32BigEndian(
            RandomNumberGenerator.GetBytes(4));
        if (full == 0) full = 1;
        var logical = new XiaomiLogical(local, full, service, trust, userData);
        _logicals[full] = logical;
        var sync = XiaomiLyraProtocol.EncodeServiceSync(
            local, full, service, trust, (uint)TimeSpan.FromSeconds(30).TotalMilliseconds,
            _account.Uid);
        await _primary.SendAsync(sync, cancellationToken);
        progress?.Invoke($"opening Xiaomi channel {service}");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(NetworkTimeoutSeconds + 15));
        while (true)
        {
            var packet = await ReceiveControlPacketAsync(timeout.Token);
            var meshKind = packet[0] >> 3;
            if (meshKind == 1)
            {
                await HandlePhysicalAsync(
                    XiaomiLyraProtocol.DecodePhysical(packet), timeout.Token);
                continue;
            }
            if (meshKind != 2) continue;
            var decoded = XiaomiLyraProtocol.DecodeLogical(packet);
            if (decoded.Full != full) continue;
            logical.Remote = decoded.Remote;
            logical.PeerLocal = decoded.Local;
            var clear = decoded.Encrypted
                ? logical.Auth!.Decrypt(decoded.Body.Span)
                : decoded.Body.ToArray();
            var body = LogicalInner.Parser.ParseFrom(clear);
            progress?.Invoke(
                $"{service}: logical kind={body.Kind} local={decoded.Local} remote={decoded.Remote} " +
                $"encrypted={decoded.Encrypted} phase={logical.Phase}");

            if (body.Kind == 5 && logical.Phase == 0)
            {
                logical.Auth = new XiaomiLyraAuth(_account, _peerType, _peerShort);
                await SendLogicalAsync(
                    logical, XiaomiLyraProtocol.EncodeAuthExchange(
                        logical.Local, logical.Remote, logical.Full,
                        logical.Auth.ClientNotify()), timeout.Token);
                logical.Phase = 1;
                continue;
            }
            if (body.Kind == 6 && body.Auth is { } auth)
            {
                var authResponse = logical.Auth?.Handle(auth.Payload.Span);
                if (authResponse is { Length: > 0 })
                {
                    await SendLogicalAsync(
                        logical, XiaomiLyraProtocol.EncodeAuthExchange(
                            logical.Local, logical.Remote, logical.Full, authResponse),
                        timeout.Token);
                }
                if (logical.Auth?.Complete == true && logical.Phase < 2)
                {
                    var request = new LogicalInner
                    {
                        Kind = 1,
                        ServiceRequest = new ServiceRequest
                        {
                            Version = 1,
                            Service = logical.Service,
                            UserData = ByteString.CopyFrom(
                                XiaomiLyraProtocol.EncodeServiceRequestUserData(
                                    logical.Service, logical.UserData)),
                            Trust = logical.Trust,
                            TimeoutMs = (ulong)TimeSpan.FromSeconds(30).TotalMilliseconds,
                            Flag = 1,
                        },
                    };
                    var encrypted = logical.Auth.Encrypt(request.ToByteArray());
                    await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                        logical.Local, logical.Remote, logical.Full, true, encrypted),
                        timeout.Token);
                    logical.Phase = 2;
                }
                continue;
            }
            if (body.Kind == 2 && body.ServiceResponse is { } response)
            {
                if (response.Status != 0)
                    throw new IOException(
                        $"Xiaomi phone rejected {service} ({response.Status})");
                var ack = logical.Auth!.Encrypt(
                    new LogicalInner
                    {
                        Kind = 3,
                        Ack = new LogicalAck(),
                    }.ToByteArray());
                await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                    logical.Local, logical.Remote, logical.Full, true, ack),
                    timeout.Token);
                logical.Phase = 3;
                if (service == XiaomiLyraProtocol.NetworkingService)
                    await SyncNetworkingAsync(logical, timeout.Token);
                return logical;
            }
            if (body.Kind == 4)
                throw new IOException("Xiaomi phone closed the logical channel");
        }
    }

    async Task SyncNetworkingAsync(XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var sync = XiaomiLyraProtocol.EncodeNetworkingSync(1, _ownDevice);
        var payload = new byte[sync.Length + 1];
        sync.CopyTo(payload, 1);
        payload[0] = 0;
        var encrypted = logical.Auth!.Encrypt(payload);
        await _primary.SendAsync(
            XiaomiLyraProtocol.EncodeNetworkingData(
                logical.Remote, true, encrypted), cancellationToken);
        XiaomiLyraLog.Write(
            $"networking sync sent slot={logical.Remote} local={logical.Local} " +
            $"peer={logical.PeerLocal} bytes={encrypted.Length}");
        while (true)
        {
            var packet = await ReceiveControlPacketAsync(cancellationToken);
            if ((packet[0] >> 3) == 1)
            {
                await HandlePhysicalAsync(
                    XiaomiLyraProtocol.DecodePhysical(packet), cancellationToken);
                continue;
            }
            if ((packet[0] >> 3) == 5)
            {
                var sdk = XiaomiLyraProtocol.Unmesh(packet).Payload;
                if (sdk.Length >= 3)
                {
                    try
                    {
                        var sdkClear = logical.Auth.Decrypt(sdk.AsSpan(2));
                        if (sdkClear.Length >= 2 && sdkClear[0] == 0)
                        {
                            var reply = NetworkingEnvelope.Parser.ParseFrom(
                                sdkClear.AsSpan(1));
                            XiaomiLyraLog.Write(
                                $"networking SDK frame slot={sdk[0]} kind={reply.Kind} " +
                                $"bytes={sdkClear.Length}");
                            if (ApplyNetworkingReply(reply)) return;
                            continue;
                        }
                        XiaomiLyraLog.Write(
                            $"networking ignored SDK slot={sdk[0]} encrypted={(sdk[1] & 1) != 0} " +
                            $"clear={sdkClear.Length} head={Convert.ToHexString(
                                sdkClear.AsSpan(0, Math.Min(16, sdkClear.Length)))}");
                    }
                    catch (CryptographicException)
                    {
                        XiaomiLyraLog.Write(
                            $"networking SDK slot={sdk[0]} uses a different logical key");
                    }
                }
                continue;
            }
            if ((packet[0] >> 3) != 4) continue;
            var body = XiaomiLyraProtocol.Unmesh(packet).Payload;
            if (body.Length < 2)
            {
                XiaomiLyraLog.Write("networking ignored truncated data frame");
                continue;
            }
            if (body[0] != logical.Local)
            {
                XiaomiLyraLog.Write(
                    $"networking ignored slot={body[0]} expected={logical.Local}");
                continue;
            }
            var clear = logical.Auth.Decrypt(body.AsSpan(1));
            if (clear.Length < 2) continue;
            var message = NetworkingEnvelope.Parser.ParseFrom(clear.AsSpan(1));
            XiaomiLyraLog.Write(
                $"networking frame slot={body[0]} kind={message.Kind} bytes={clear.Length}");
            if (ApplyNetworkingReply(message)) return;
        }
    }

    bool ApplyNetworkingReply(NetworkingEnvelope message)
    {
        if (message.Kind != 2 || message.Reply is not { } reply) return false;
        if (reply.Status != 0)
            throw new IOException($"Xiaomi networking sync failed ({reply.Status})");
        if (reply.Device is { } device)
        {
            _peerShort = device.ShortId is { Length: >= 8 } shortId
                ? shortId[..8] : _peerShort;
            _peerType = checked((int)(device.DeviceType == 0
                ? (ulong)_peerType : device.DeviceType));
        }
        return true;
    }

    internal async Task SendFilesAsync(
        IEnumerable<string> input, string saveLabel,
        Action<XiaomiLyraSendProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!_networkingReady)
            throw new InvalidOperationException("Xiaomi networking is not ready");
        var files = PrepareFiles(input);
        var logical = await OpenLogicalAsync(
            XiaomiLyraProtocol.ShareTransferService, XiaomiLyraProtocol.MishareTrust,
            Encoding.UTF8.GetBytes(XiaomiMiExpress.InitialLink()),
            line => XiaomiLyraLog.Write(line), cancellationToken);
        try
        {
            using var activity =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            activity.CancelAfter(TimeSpan.FromSeconds(IdleTransferTimeoutSeconds));
            try
            {
                await SendOverExpressAsync(
                    logical, files, saveLabel, progress, activity);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    "Xiaomi transfer stalled: the phone made no progress before the timeout");
            }
        }
        finally
        {
            await TryCloseLogicalAsync(logical);
        }
    }

    async Task SendOverExpressAsync(
        XiaomiLogical logical, IReadOnlyList<XiaomiOutgoingFile> files,
        string saveLabel, Action<XiaomiLyraSendProgress>? progress,
        CancellationTokenSource activity)
    {
        var cancellationToken = activity.Token;
        var (sdkId, sdkPort) = await StartSdkAsync(logical, cancellationToken);
        progress?.Invoke(new XiaomiLyraSendProgress(
            XiaomiLyraSendState.WaitingForPhone, 0, 0, ""));
        await using var media = await XiaomiMediaClient.ConnectAsync(
            _localIp, IPAddress.Parse(_endpoint.Ip), sdkPort, sdkId,
            logical.TransferKey!, cancellationToken);
        var control = new XiaomiExpressControl(media, progress);

        var handshake = await control.WaitAsync(
            e => e.Kind == XiaomiExpressEventKind.Handshake,
            TimeSpan.FromSeconds(15), cancellationToken);
        if (handshake.Value is <= 0 or > ushort.MaxValue ||
            handshake.Length is < 1 or > 32 || handshake.Data.Length != 16)
            throw new InvalidDataException("Xiaomi phone returned invalid MiExpress TCP settings");
        await using var lanes = await XiaomiExpressLanes.ConnectAsync(
            _localIp, IPAddress.Parse(_endpoint.Ip), (ushort)handshake.Value,
            (int)handshake.Length, handshake.Data, cancellationToken);

        var requestId = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var jobId = Guid.NewGuid().ToString();
        var request = XiaomiLyraProtocol.EncodeFileRequest(
            requestId, _deviceName, jobId, files.Select(file =>
                new XiaomiWireFile(
                    file.Name, (ulong)file.Size, file.Id,
                    Convert.ToHexString(file.Sha256).ToLowerInvariant(),
                    file.MimeType)));
        await control.SendBytesAsync(request, cancellationToken);
        progress?.Invoke(new XiaomiLyraSendProgress(
            XiaomiLyraSendState.WaitingForPhone, 0,
            files.Sum(file => file.Size), saveLabel));
        var accepted = await WaitEnvelopeAsync(
            control, 2, cancellationToken);
        var acceptedBody = FileSendRequestResponseBody.Parser.ParseFrom(
            accepted.Body.Span);
        if (acceptedBody.RequestId != 0 && acceptedBody.RequestId != requestId)
            throw new InvalidDataException("Xiaomi phone acknowledged another transfer");
        if (acceptedBody.RejectReason != 0)
            throw new IOException(
                $"Xiaomi phone rejected the files ({acceptedBody.RejectReason})");
        activity.CancelAfter(TimeSpan.FromSeconds(IdleTransferTimeoutSeconds));

        long total = files.Sum(file => file.Size);
        long transferred = 0;
        for (var index = 0; index < files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = files[index];
            var streamId = index + 1;
            await control.SendRawAsync(
                XiaomiMiExpress.StreamSend(
                    control.NextSerial(), streamId, file.Size, file.Name, file.Id),
                cancellationToken);
            var begin = await control.WaitAsync(
                e => e.Kind == XiaomiExpressEventKind.Begin && e.Id == streamId,
                TimeSpan.FromSeconds(TransferTimeoutSeconds), cancellationToken);
            if (begin.Value is not (1 or 2))
                throw new InvalidDataException("Xiaomi phone chose an invalid stream mode");
            await using (var source = new FileStream(
                file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[64 * 1024];
                long offset = 0;
                long lastProgressTick = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
                {
                    await lanes.SendAsync(
                        begin.Value == 2, streamId, offset,
                        buffer.AsMemory(0, count), cancellationToken);
                    activity.CancelAfter(TimeSpan.FromSeconds(
                        IdleTransferTimeoutSeconds));
                    offset += count;
                    transferred += count;
                    var nowTick = Environment.TickCount64;
                    if (offset == file.Size || nowTick - lastProgressTick >= 120)
                    {
                        lastProgressTick = nowTick;
                        progress?.Invoke(new XiaomiLyraSendProgress(
                            XiaomiLyraSendState.Transferring, transferred, total,
                            file.Name));
                    }
                }
                await lanes.SendAsync(
                    begin.Value == 2, streamId, offset, ReadOnlyMemory<byte>.Empty,
                    cancellationToken);
                activity.CancelAfter(TimeSpan.FromSeconds(
                    IdleTransferTimeoutSeconds));
            }
            var end = await control.WaitAsync(
                e => e.Kind == XiaomiExpressEventKind.End && e.Id == streamId,
                TimeSpan.FromSeconds(TransferTimeoutSeconds), cancellationToken);
            if (end.Value != 1)
                throw new IOException(
                    $"Xiaomi phone reported file stream {streamId} failed ({end.Value})");
        }
        await control.SendBytesAsync(
            XiaomiLyraProtocol.EncodeCompleteRequest(), cancellationToken);
        await WaitEnvelopeAsync(
            control, XiaomiLyraProtocol.CompleteResponseTag, cancellationToken);
        progress?.Invoke(new XiaomiLyraSendProgress(
            XiaomiLyraSendState.Complete, transferred, total, saveLabel));
    }

    async Task<(uint SdkId, ushort Port)> StartSdkAsync(
        XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var sdkId = BinaryPrimitives.ReadUInt32BigEndian(
            RandomNumberGenerator.GetBytes(4)) & 0x7fff_ffff;
        if (sdkId == 0) sdkId = 1;
        var key = RandomNumberGenerator.GetBytes(32);
        logical.TransferKey = key;
        logical.SdkId = sdkId;
        var request = new PeerPortRequest
        {
            Id = sdkId,
            Version = 1,
            Full = logical.Full,
            Key = ByteString.CopyFrom(key),
        };
        var control = BuildChannelControl(2, request.ToByteArray());
        var encrypted = logical.Auth!.Encrypt(control);
        await SendSdkDataAsync(logical, encrypted, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var packet = await ReceiveControlPacketAsync(timeout.Token);
            var decoded = DecodeDataPacket(packet);
            if (decoded is null || decoded.Kind != 5) continue;
            if (decoded.Value.Slot != logical.Local) continue;
            var clear = decoded.Value.Encrypted
                ? logical.Auth.Decrypt(decoded.Value.Payload.AsSpan())
                : decoded.Value.Payload;
            if (clear.Length < 16)
            {
                XiaomiLyraLog.Write(
                    $"SDK slot={decoded.Value.Slot} unencrypted control bytes={clear.Length}");
                continue;
            }
            XiaomiChannelControl response;
            try
            {
                response = ParseChannelControl(clear);
            }
            catch (Exception error) when (error is InvalidDataException or InvalidProtocolBufferException)
            {
                XiaomiLyraLog.Write($"SDK control parse ignored: {error.Message}");
                continue;
            }
            if (response.Kind != 3 || response.Body is not PeerPortResponse port ||
                port.RequestId != sdkId || port.SdkId == 0 ||
                port.Port is 0 or > ushort.MaxValue)
                continue;
            XiaomiLyraLog.Write(
                $"SDK media endpoint id={port.SdkId} port={port.Port}");
            return (port.SdkId, (ushort)port.Port);
        }
    }

    async Task SendSdkDataAsync(
        XiaomiLogical logical, byte[] encrypted, CancellationToken cancellationToken)
    {
        var wrapper = XiaomiLyraProtocol.EncodeSdkData(
            logical.PeerLocal, true, encrypted);
        await SendLogicalAsync(logical, wrapper, cancellationToken);
    }

    internal static byte[] BuildChannelControl(byte kind, byte[] body)
    {
        var packet = new byte[16 + body.Length];
        packet[0] = 16;
        packet[2] = kind;
        packet[3] = 16;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)packet.Length);
        body.CopyTo(packet, 16);
        return packet;
    }

    internal static XiaomiChannelControl ParseChannelControl(byte[] body)
    {
        if (body.Length < 16)
            throw new InvalidDataException("Truncated Xiaomi SDK control packet");
        return body[2] switch
        {
            2 => new XiaomiChannelControl(2, PeerPortRequest.Parser.ParseFrom(body.AsSpan(16))),
            3 => new XiaomiChannelControl(3, PeerPortResponse.Parser.ParseFrom(body.AsSpan(16))),
            _ => new XiaomiChannelControl(body[2], null),
        };
    }

    static XiaomiDataPacket? DecodeDataPacket(byte[] packet)
    {
        var (kind, body) = XiaomiLyraProtocol.Unmesh(packet);
        if (kind == 4 && body.Length >= 2)
            return new XiaomiDataPacket(4, new XiaomiDataFrame(
                body[0], true, body.AsSpan(1).ToArray()));
        if (kind == 5 && body.Length >= 3)
            return new XiaomiDataPacket(5, new XiaomiDataFrame(
                body[0], (body[1] & 1) != 0, body.AsSpan(2).ToArray()));
        return null;
    }

    async Task<FileSendEnvelope> WaitEnvelopeAsync(
        XiaomiExpressControl control, int tag, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await control.WaitEnvelopeAsync(
                tag, TimeSpan.FromSeconds(TransferTimeoutSeconds), cancellationToken);
            return message;
        }
    }

    byte AllocateLocal()
    {
        for (var attempts = 0; attempts < 127; attempts++)
        {
            var local = (byte)_nextLocal;
            _nextLocal = _nextLocal >= 127 ? 1 : _nextLocal + 1;
            if (!_logicals.Values.Any(item => item.Local == local)) return local;
        }
        throw new InvalidOperationException("Too many Xiaomi logical channels");
    }

    async Task SendLogicalAsync(
        XiaomiLogical logical, byte[] packet, CancellationToken cancellationToken)
    {
        _ = logical;
        await _primary.SendAsync(packet, cancellationToken);
    }

    async Task<byte[]> ReceiveControlPacketAsync(CancellationToken cancellationToken)
    {
        return await _controlIncoming.Reader.ReadAsync(cancellationToken);
    }

    void StartReceiveLoop()
    {
        _receiveLoop ??= Task.Run(() => ReceiveLoopAsync(_lifecycle.Token));
    }

    async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var packet = await _primary.ReceiveAsync(cancellationToken);
                if ((packet[0] >> 3) == 1)
                {
                    await HandlePhysicalAsync(
                        XiaomiLyraProtocol.DecodePhysical(packet), cancellationToken);
                    continue;
                }
                if (await TryHandleNetworkingSyncAsync(
                        packet, cancellationToken))
                    continue;
                await _controlIncoming.Writer.WriteAsync(
                    packet, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { error = exception; }
        finally { _controlIncoming.Writer.TryComplete(error); }
    }

    async Task<bool> TryHandleNetworkingSyncAsync(
        byte[] packet, CancellationToken cancellationToken)
    {
        var logical = _networking;
        var meshKind = packet[0] >> 3;
        if (logical?.Auth?.Complete != true || meshKind is not (4 or 5))
            return false;
        var body = XiaomiLyraProtocol.Unmesh(packet).Payload;
        var encryptedOffset = meshKind == 5 ? 2 : 1;
        if (body.Length <= encryptedOffset) return false;

        byte[] clear;
        try { clear = logical.Auth.Decrypt(body.AsSpan(encryptedOffset)); }
        catch (CryptographicException)
        {
            XiaomiLyraLog.Write(
                $"networking kind={meshKind} slot={body[0]} uses another logical key");
            return false;
        }
        if (clear.Length < 2)
        {
            XiaomiLyraLog.Write(
                $"networking kind={meshKind} slot={body[0]} is too short");
            return false;
        }
        if (clear[0] is not (0 or 1))
        {
            XiaomiLyraLog.Write(
                $"networking kind={meshKind} slot={body[0]} has status {clear[0]}");
            return false;
        }

        NetworkingEnvelope request;
        try
        {
            request = NetworkingEnvelope.Parser.ParseFrom(clear.AsSpan(1));
        }
        catch (InvalidProtocolBufferException)
        {
            XiaomiLyraLog.Write(
                $"networking kind={meshKind} slot={body[0]} is not a valid envelope");
            return false;
        }
        if (request.Kind != 1 || request.Sync is not { } sync)
        {
            XiaomiLyraLog.Write(
                $"networking kind={meshKind} slot={body[0]} envelope={request.Kind}");
            return false;
        }

        var reply = XiaomiLyraProtocol.EncodeNetworkingReply(
            0, checked((uint)sync.Version), _ownDevice);
        var payload = new byte[reply.Length + 1];
        reply.CopyTo(payload, 1);
        var encrypted = logical.Auth.Encrypt(payload);
        await _primary.SendAsync(
            meshKind == 5
                ? XiaomiLyraProtocol.EncodeSdkData(
                    body[0], true, encrypted)
                : XiaomiLyraProtocol.EncodeNetworkingData(
                    body[0], true, encrypted), cancellationToken);
        XiaomiLyraLog.Write(
            $"networking sync reply sent kind={meshKind} slot={body[0]} " +
            $"version={sync.Version} bytes={encrypted.Length}");
        return true;
    }

    async Task TryCloseLogicalAsync(XiaomiLogical logical)
    {
        try
        {
            var close = XiaomiLyraProtocol.EncodeLogical(
                logical.Local, logical.Remote, logical.Full, false,
                new LogicalInner { Kind = 4, Close = new LogicalClose { Reason = 15001 } });
            await _primary.SendAsync(close, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or
                                  SocketException or OperationCanceledException)
        {
        }
        _logicals.TryRemove(logical.Full, out _);
    }

    internal static IReadOnlyList<XiaomiOutgoingFile> PrepareFiles(
        IEnumerable<string> input)
    {
        var paths = input.Where(File.Exists)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(1000)
            .ToArray();
        if (paths.Length == 0) throw new ArgumentException("No files selected");
        var result = new List<XiaomiOutgoingFile>(paths.Length);
        foreach (var path in paths)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 0)
                throw new FileNotFoundException(null, path);
            using var stream = File.OpenRead(path);
            result.Add(new XiaomiOutgoingFile(
                path, info.Name, info.Length, Guid.NewGuid().ToString(),
                MimeFor(info.Name), SHA256.HashData(stream)));
        }
        return result;
    }

    static string MimeFor(string name)
    {
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".txt" or ".log" or ".md" => "text/plain",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".apk" => "application/vnd.android.package-archive",
            _ => "application/octet-stream",
        };
    }

    public async ValueTask DisposeAsync()
    {
        try { _lifecycle.Cancel(); }
        catch (ObjectDisposedException) { }
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop; }
            catch (Exception e) when (e is OperationCanceledException or IOException or
                                      ObjectDisposedException or SocketException)
            {
            }
        }
        await _primary.DisposeAsync();
        _sendLock.Dispose();
        _lifecycle.Dispose();
    }
}

internal sealed class XiaomiLogical(
    byte local, uint full, string service, uint trust, byte[] userData)
{
    internal byte Local { get; } = local;
    internal byte Remote { get; set; }
    internal byte PeerLocal { get; set; }
    internal uint Full { get; } = full;
    internal string Service { get; } = service;
    internal uint Trust { get; } = trust;
    internal byte[] UserData { get; } = userData;
    internal XiaomiLyraAuth? Auth { get; set; }
    internal byte[]? TransferKey { get; set; }
    internal uint SdkId { get; set; }
    internal int Phase { get; set; }
    internal bool IsIncoming { get; set; }
}

internal sealed class XiaomiKcpLink : IAsyncDisposable
{
    readonly Socket _socket;
    readonly IKcpTransport<KcpConversation> _transport;
    readonly KcpConversation _conversation;
    readonly SemaphoreSlim _send = new(1, 1);

    internal XiaomiKcpLink(IPAddress localIp, IPAddress peerIp, int port)
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(localIp, 0));
        LocalPort = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        _socket.Connect(new IPEndPoint(peerIp, port));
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
        _transport = KcpSocketTransport.CreateConversation(
            _socket, new IPEndPoint(peerIp, port), unchecked((int)0x12345678), options);
        _transport.Start();
        _conversation = _transport.Connection;
    }

    internal int LocalPort { get; }

    internal async Task SendAsync(
        ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            if (!await _conversation.SendAsync(packet, cancellationToken))
                throw new IOException("KCP transport is closed");
            if (!await _conversation.FlushAsync(cancellationToken))
                throw new IOException("KCP transport is closed");
        }
        finally { _send.Release(); }
    }

    internal async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        KcpConversationReceiveResult result;
        try
        {
            result = await _conversation.WaitToReceiveAsync(cancellationToken)
                .AsTask().WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        if (result.TransportClosed)
            throw new IOException("KCP transport is closed");
        var packet = new byte[result.BytesReceived];
        var received = await _conversation.ReceiveAsync(packet, cancellationToken)
            .AsTask().WaitAsync(cancellationToken);
        if (received.TransportClosed)
            throw new IOException("KCP transport is closed");
        var message = packet.AsSpan(0, received.BytesReceived).ToArray();
        return message;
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

internal interface IXiaomiMediaChannel : IAsyncDisposable
{
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
    Task<byte[]> ReceiveAsync(CancellationToken cancellationToken);
}

internal sealed class XiaomiMediaClient : IXiaomiMediaChannel
{
    readonly XiaomiKcpLink _link;
    readonly uint _sdkId;
    readonly byte[] _key;
    readonly SemaphoreSlim _send = new(1, 1);
    bool _associated;

    XiaomiMediaClient(XiaomiKcpLink link, uint sdkId, byte[] key)
    {
        _link = link;
        _sdkId = sdkId;
        _key = key;
    }

    internal static async Task<XiaomiMediaClient> ConnectAsync(
        IPAddress localIp, IPAddress peerIp, ushort port, uint sdkId,
        byte[] key, CancellationToken cancellationToken)
    {
        var link = new XiaomiKcpLink(localIp, peerIp, port);
        var client = new XiaomiMediaClient(link, sdkId, key);
        try
        {
            await link.SendAsync(
                XiaomiLyraMedia.Association(sdkId), cancellationToken);
            await client.WaitAssociationAsync(cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task SendAsync(
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var application = XiaomiLyraMedia.ApplicationData(data.Span);
        var encrypted = XiaomiLyraMedia.Encrypt(_key, application);
        await _send.WaitAsync(cancellationToken);
        try { await _link.SendAsync(encrypted, cancellationToken); }
        finally { _send.Release(); }
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var packet = await _link.ReceiveAsync(cancellationToken);
            if (packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
            {
                var association = XiaomiLyraMedia.Decode(packet);
                if (association.Kind is 0 or 4 && association.Id == _sdkId)
                    _associated = true;
                continue;
            }
            var clear = XiaomiLyraMedia.Decrypt(_key, packet);
            var decoded = XiaomiLyraMedia.Decode(clear);
            if (decoded.Kind is 0 or 4 && decoded.Id == _sdkId)
            {
                _associated = true;
                continue;
            }
            if (decoded.Kind == 1 &&
                decoded.Values.TryGetValue(0, out var data))
                return data;
        }
    }

    async Task WaitAssociationAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (!_associated)
        {
            var packet = await _link.ReceiveAsync(timeout.Token);
            if (packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
            {
                var decoded = XiaomiLyraMedia.Decode(packet);
                if (decoded.Kind is 0 or 4 && decoded.Id == _sdkId)
                    _associated = true;
                continue;
            }
            var clear = XiaomiLyraMedia.Decrypt(_key, packet);
            var media = XiaomiLyraMedia.Decode(clear);
            if (media.Kind is 0 or 4 && media.Id == _sdkId)
                _associated = true;
        }
    }

    public ValueTask DisposeAsync() => _link.DisposeAsync();
}

internal sealed class XiaomiExpressControl
{
    const int MaxControlMessageBytes = 16 * 1024 * 1024;
    readonly IXiaomiMediaChannel _media;
    readonly Action<XiaomiLyraSendProgress>? _progress;
    readonly Queue<XiaomiExpressEvent> _events = new();
    int _serial;
    int _fragmentSerial = int.MinValue;
    MemoryStream? _fragment;

    internal XiaomiExpressControl(
        IXiaomiMediaChannel media, Action<XiaomiLyraSendProgress>? progress)
    {
        _media = media;
        _progress = progress;
    }

    internal int NextSerial() => _serial++;

    internal async Task SendBytesAsync(
        ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        await _media.SendAsync(
            XiaomiMiExpress.Bytes(NextSerial(), bytes.Span), cancellationToken);
    }

    internal Task SendRawAsync(
        ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
        _media.SendAsync(bytes, cancellationToken);

    internal async Task<XiaomiExpressEvent> WaitAsync(
        Func<XiaomiExpressEvent, bool> predicate, TimeSpan timeout,
        CancellationToken cancellationToken, bool allowSend = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        while (true)
        {
            while (_events.TryDequeue(out var queued))
            {
                if (predicate(queued)) return queued;
                if (queued.Kind == XiaomiExpressEventKind.Send && !allowSend)
                    throw new InvalidDataException(
                        "Xiaomi phone sent an unexpected file stream");
            }
            var raw = await _media.ReceiveAsync(deadline.Token);
            var evt = XiaomiMiExpress.Decode(raw);
            if (evt.Kind == XiaomiExpressEventKind.Bytes)
            {
                if (_fragment is null || _fragmentSerial != evt.Serial)
                {
                    _fragment?.Dispose();
                    _fragment = new MemoryStream();
                    _fragmentSerial = evt.Serial;
                }
                _fragment.Write(evt.Data);
                if (_fragment.Length > MaxControlMessageBytes)
                    throw new InvalidDataException(
                        "MiExpress control message exceeds the 16 MiB limit");
                if (evt.Value == 1)
                {
                    var envelope = FileSendEnvelope.Parser.ParseFrom(
                        _fragment.ToArray());
                    _fragment.Dispose();
                    _fragment = null;
                    if (envelope.Tag is 3 or 4)
                        throw new IOException("Xiaomi phone cancelled the transfer");
                    _events.Enqueue(new XiaomiExpressEvent(
                        XiaomiExpressEventKind.Bytes, evt.Serial, envelope.Tag,
                        envelope.ToByteArray().Length, 0, envelope.ToByteArray(), "", 0));
                }
                continue;
            }
            _events.Enqueue(evt);
        }
    }

    internal async Task<FileSendEnvelope> WaitEnvelopeAsync(
        int tag, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var evt = await WaitAsync(
            evt => evt.Kind == XiaomiExpressEventKind.Bytes && evt.Id == tag,
            timeout, cancellationToken);
        return FileSendEnvelope.Parser.ParseFrom(evt.Data);
    }

    internal async Task BeginReceiveAsync(
        int streamId, CancellationToken cancellationToken) =>
        await _media.SendAsync(
            XiaomiMiExpress.StreamBegin(NextSerial(), streamId, 2),
            cancellationToken);

    internal async Task EndReceiveAsync(
        int streamId, CancellationToken cancellationToken) =>
        await _media.SendAsync(
            XiaomiMiExpress.StreamEnd(NextSerial(), streamId),
            cancellationToken);
}

internal sealed class XiaomiExpressLanes : IAsyncDisposable
{
    readonly TcpClient[] _clients;
    readonly byte[] _key;
    int _next;

    XiaomiExpressLanes(TcpClient[] clients, byte[] key)
    {
        _clients = clients;
        _key = key;
    }

    internal static async Task<XiaomiExpressLanes> ConnectAsync(
        IPAddress localIp, IPAddress peerIp, ushort port, int count,
        byte[] key, CancellationToken cancellationToken)
    {
        var clients = new List<TcpClient>(count);
        try
        {
            for (var index = 0; index < count; index++)
            {
                var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                client.Client.Bind(new IPEndPoint(localIp, 0));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await client.ConnectAsync(peerIp, port, timeout.Token);
                clients.Add(client);
            }
            return new XiaomiExpressLanes(clients.ToArray(), key);
        }
        catch
        {
            foreach (var client in clients) client.Dispose();
            throw;
        }
    }

    internal async Task SendAsync(
        bool parallel, int streamId, long offset, ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        var index = parallel ? _next++ % _clients.Length : 0;
        var packet = XiaomiMiExpress.TcpPacket(
            _key, streamId, offset, data.Span);
        await _clients[index].GetStream().WriteAsync(packet, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        foreach (var client in _clients) client.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed record XiaomiDataPacket(int Kind, XiaomiDataFrame Value);
internal sealed record XiaomiDataFrame(byte Slot, bool Encrypted, byte[] Payload);
internal sealed record XiaomiChannelControl(byte Kind, object? Body);
internal sealed record XiaomiOutgoingFile(
    string Path, string Name, long Size, string Id, string MimeType, byte[] Sha256);

internal enum XiaomiLyraSendState
{
    WaitingForPhone,
    Transferring,
    Complete,
}

internal sealed record XiaomiLyraSendProgress(
    XiaomiLyraSendState State, long Done, long Total, string Name);
