// SPDX-License-Identifier: GPL-2.0-only
using System.Security.Cryptography;
using System.Text;
using System.IO;
using System.Net;
using Google.Protobuf;
using Hyperclix.Proto.Auth;
using Hyperclix.Proto.Features;
using Hyperclix.Proto.Lyra;

namespace NekoDrop;

/// <summary>
/// Wire codecs recovered from Xiaomi HyperConnect / Lyra and cross-checked
/// against HyperClix (MIT). This layer is independent of MiPcContinuity.
/// </summary>
internal static class XiaomiLyraProtocol
{
    internal const int CompleteRequestTag = 7;
    internal const int CompleteResponseTag = 8;
    internal const string NetworkingService = "00150323";
    internal const string ShareBasicService = "com.miui.mishare.connectivity:miShareBasic";
    internal const string ShareTransferService = "com.miui.mishare.connectivity:miLyraShareTransfer";
    internal const string PcShareBasicService = "pcmanager:miShareBasic";
    internal const string PcShareTransferService = "pcmanager:miLyraShareTransfer";
    internal const uint MishareTrust = 48;
    internal const uint PcDeviceType = 4;
    internal const uint OtherPcDeviceType = 21;
    internal const uint WindowsSdkPlatform = 2;
    internal const uint PairTrust = 16;
    internal const ulong MediumBle = 2;
    internal const ulong MediumP2p = 32;
    internal const ulong MediumLan = 128;
    internal const ulong MediumLan1 = 0x100;

    internal static byte[] Mesh(byte kind, ReadOnlySpan<byte> payload)
    {
        int length = payload.Length + 4;
        if (kind > 31 || length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(payload));
        var frame = new byte[length];
        frame[0] = (byte)(kind << 3 | 1);
        frame[1] = 4;
        frame[2] = (byte)(length >> 8);
        frame[3] = (byte)length;
        payload.CopyTo(frame.AsSpan(4));
        return frame;
    }

    internal static (byte Kind, byte[] Payload) Unmesh(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4) throw new InvalidDataException("truncated Lyra mesh header");
        int length = frame[2] << 8 | frame[3];
        int headerLength = frame[1] & 15;
        if (length != frame.Length || headerLength < 4 || headerLength > length)
            throw new InvalidDataException("invalid Lyra mesh framing");
        return ((byte)(frame[0] >> 3), frame[headerLength..].ToArray());
    }

    internal static byte[] EncodePhysicalSync(
        string name, string shortId, string accountId, uint deviceType,
        ulong medium, long timestampMs)
    {
        var device = new PhysicalDevice
        {
            ShortId = ByteString.CopyFrom(Encoding.UTF8.GetBytes(shortId)),
            Version = 1,
            AccountId = ByteString.CopyFrom(Encoding.UTF8.GetBytes(accountId)[..4]),
            DeviceType = deviceType,
            Name = name,
            SupportedMedium = MediumLan | medium,
        };
        var outer = new PhysicalOuter
        {
            Envelope = new PhysicalEnvelope
            {
                Frame = new PhysicalFrameInner
                {
                    Id = 1,
                    Kind = 1,
                    SyncRequest = new PhysicalSync
                    {
                        Timestamp = (ulong)timestampMs,
                        Device = device,
                        Medium = medium,
                        MediumDup = medium,
                    },
                },
            },
        };
        return Mesh(1, outer.ToByteArray());
    }

    internal static PhysicalDecoded DecodePhysical(ReadOnlySpan<byte> packet)
    {
        var (kind, payload) = Unmesh(packet);
        if (kind != 1) throw new InvalidDataException($"unexpected Lyra physical mesh kind {kind}");
        var outer = PhysicalOuter.Parser.ParseFrom(payload);
        var frame = outer.Envelope?.Frame
            ?? throw new InvalidDataException("Lyra physical frame is missing");
        return new PhysicalDecoded(
            frame.Id, frame.Kind, frame.SyncRequest, frame.SyncReply,
            frame.Heartbeat, frame.HeartbeatAck, frame.Close, frame.CloseAck);
    }

    internal static byte[] EncodeLogical(
        byte local, byte remote, uint full, bool encrypted, LogicalInner body)
    {
        return EncodeLogicalBody(local, remote, full, encrypted, body.ToByteArray());
    }

    internal static byte[] EncodeLogicalBody(
        byte local, byte remote, uint full, bool encrypted, ReadOnlySpan<byte> body)
    {
        var outer = new LogicalOuter
        {
            Envelope = new LogicalEnvelopeMsg
            {
                Frame = new LogicalFrameMsg
                {
                    Local = local,
                    Remote = remote,
                    Full = full,
                    Encrypted = encrypted,
                    Body = ByteString.CopyFrom(body.ToArray()),
                },
            },
        };
        return Mesh(2, outer.ToByteArray());
    }

    internal static LogicalDecoded DecodeLogical(ReadOnlySpan<byte> packet)
    {
        var (kind, payload) = Unmesh(packet);
        if (kind != 2) throw new InvalidDataException($"unexpected Lyra logical mesh kind {kind}");
        var outer = LogicalOuter.Parser.ParseFrom(payload);
        var frame = outer.Envelope?.Frame
            ?? throw new InvalidDataException("Lyra logical frame is missing");
        return new LogicalDecoded(
            (byte)frame.Local, (byte)frame.Remote, frame.Full, frame.Encrypted,
            frame.Body.Memory);
    }

    internal static byte[] BuildUidFeature(string uid)
    {
        var nonce = RandomNumberGenerator.GetBytes(8);
        var uidHash = SHA256.HashData(Encoding.UTF8.GetBytes(uid));
        var digest = SHA256.HashData(nonce.Concat(uidHash).ToArray());
        return new UidFeature
        {
            Nonce = ByteString.CopyFrom(nonce),
            Digest = ByteString.CopyFrom(digest),
        }.ToByteArray();
    }

    internal static byte[] EncodeServiceSync(
        byte local, uint full, string service, uint trust, uint timeoutMs, string uid)
    {
        var inner = new LogicalInner
        {
            Kind = 5,
            Sync = new LogicalSync
            {
                TimeoutMs = timeoutMs,
                Trust = trust,
                Service = service,
                UidFeature = ByteString.CopyFrom(BuildUidFeature(uid)),
            },
        };
        return EncodeLogical(local, 0, full, encrypted: false, inner);
    }

    internal static byte[] EncodeServiceSyncReply(
        byte local, byte remote, uint full, string service, string uid)
    {
        var inner = new LogicalInner
        {
            Kind = 5,
            Sync = new LogicalSync
            {
                TimeoutMs = 10_000,
                Trust = PairTrust,
                Service = service,
                UidFeature = ByteString.CopyFrom(BuildUidFeature(uid)),
            },
        };
        return EncodeLogical(local, remote, full, encrypted: false, inner);
    }

    internal static byte[] EncodeAuthExchange(
        byte local, byte remote, uint full, byte[] payload, bool encrypted = false)
    {
        return EncodeLogical(local, remote, full, encrypted, new LogicalInner
        {
            Kind = 6,
            Auth = new AuthExchange { Kind = 1, Payload = ByteString.CopyFrom(payload) },
        });
    }

    internal static byte[] EncodeServiceRequest(
        byte local, byte remote, uint full, string service, uint trust,
        uint timeoutMs, byte[] userData)
    {
        return EncodeLogical(local, remote, full, encrypted: true, new LogicalInner
        {
            Kind = 1,
            ServiceRequest = new ServiceRequest
            {
                Version = 1,
                Service = service,
                UserData = ByteString.CopyFrom(userData),
                Trust = trust,
                TimeoutMs = timeoutMs,
                Flag = 1,
            },
        });
    }

    internal static byte[] EncodeAck(byte local, byte remote, uint full)
    {
        return EncodeLogical(local, remote, full, encrypted: true, new LogicalInner
        {
            Kind = 3,
            Ack = new LogicalAck(),
        });
    }

    internal static byte[] EncodeUserInfo(uint platform, string userData)
    {
        return new UserInfo
        {
            Platform = platform,
            PackageName = ByteString.CopyFrom(Encoding.UTF8.GetBytes("org.xconnect.lab")),
            UserData = ByteString.CopyFrom(Encoding.UTF8.GetBytes(userData)),
            Version = 1,
        }.ToByteArray();
    }

    internal static byte[] EncodeServiceRequestUserData(
        string service, ReadOnlySpan<byte> userData)
    {
        if (service == NetworkingService) return [];
        return EncodeUserInfo(
            WindowsSdkPlatform, Encoding.UTF8.GetString(userData));
    }

    internal static byte[] EncodeNetworkingData(
        byte slot, bool encrypted, ReadOnlySpan<byte> payload)
    {
        _ = encrypted;
        var body = new byte[payload.Length + 1];
        body[0] = slot;
        payload.CopyTo(body.AsSpan(1));
        return Mesh(4, body);
    }

    internal static byte[] EncodeSdkData(
        byte slot, bool encrypted, ReadOnlySpan<byte> payload)
    {
        var body = new byte[payload.Length + 2];
        body[0] = slot;
        body[1] = encrypted ? (byte)1 : (byte)0;
        payload.CopyTo(body.AsSpan(2));
        return Mesh(5, body);
    }

    internal static byte[] EncodeNetworkingSync(uint version, NetworkDevice device)
    {
        return new NetworkingEnvelope
        {
            Kind = 1,
            Sync = new NetworkingSyncBody { Version = version, Device = device },
        }.ToByteArray();
    }

    internal static byte[] EncodeNetworkingReply(
        ulong status, uint version, NetworkDevice device)
    {
        return new NetworkingEnvelope
        {
            Kind = 2,
            Reply = new NetworkingReplyBody
            {
                Status = status,
                Version = version,
                Device = device,
            },
        }.ToByteArray();
    }

    internal static NetworkDevice BuildNetworkDevice(
        XiaomiLyraAccount account, string name, string localIp, int kcpPort,
        bool publishReceive = false)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var signature = account.Key.SignData(
            nonce, HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
        var device = new NetworkDevice
        {
            Name = name,
            DeviceType = (ulong)account.DeviceType,
            FullId = ByteString.CopyFrom(Encoding.ASCII.GetBytes(account.FullId)),
            AccountId = ByteString.CopyFrom(Encoding.ASCII.GetBytes(account.AccountId)),
            // NekoDrop implements the Lyra LAN transport, not the phone's
            // Wi-Fi Direct group-owner role. Do not advertise a receive medium
            // this client cannot serve.
            SupportedMedium = MediumLan | MediumLan1,
            MarketName = name,
            ShortId = account.ShortId,
            LanIp = ByteString.CopyFrom(Encoding.ASCII.GetBytes(localIp)),
            LanPort = (uint)kcpPort,
            Group = new DeviceGroupOuter
            {
                Version = 1,
                Group = new DeviceGroupInner
                {
                    Kind = 3,
                    Credential = new DeviceCredential
                    {
                        Nonce = ByteString.CopyFrom(nonce),
                        Certificate = ByteString.CopyFrom(account.Cert3.RawData),
                        Signature = ByteString.CopyFrom(signature),
                    },
                },
            },
        };
        if (publishReceive)
        {
            device.Services.Add(DeviceService(
                "com.miui.mishare.connectivity", "miLyraShare"));
        }
        return device;
    }

    static DeviceService DeviceService(string app, string name, byte[]? data = null)
    {
        var service = new DeviceService
        {
            App = app,
            Name = name,
            Status = 1,
        };
        if (data is { Length: > 0 })
            service.Data = ByteString.CopyFrom(data);
        return service;
    }

    internal static int FindLocalIpv4(string remote)
    {
        if (!IPAddress.TryParse(remote, out var peer) ||
            peer.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return 0;
        var bytes = peer.GetAddressBytes();
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                continue;
            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily !=
                    System.Net.Sockets.AddressFamily.InterNetwork ||
                    address.IPv4Mask is null)
                    continue;
                var local = address.Address.GetAddressBytes();
                var mask = address.IPv4Mask.GetAddressBytes();
                if (local.Length != 4 || mask.Length != 4) continue;
                var same = true;
                for (var i = 0; i < 4; i++)
                {
                    if ((local[i] & mask[i]) != (bytes[i] & mask[i]))
                    {
                        same = false;
                        break;
                    }
                }
                if (same) return BitConverter.ToInt32(local.Reverse().ToArray(), 0);
            }
        }
        return 0;
    }

    internal static byte[] EncodePairClientNotify()
    {
        var point = RandomNumberGenerator.GetBytes(65);
        point[0] = 4;
        var envelope = new AuthEnvelope
        {
            Family = 2,
            Subkind = 4,
            Pair = new PairAuthMessage
            {
                Kind = 1,
                Notify = new PairClientNotify
                {
                    Suite = new EncryptionSuite
                    {
                        Id = 1,
                        Nonce = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32)),
                        Capability = 16,
                        Cipher = 8,
                        Point = new KeyPoint { Kind = 1, Data = ByteString.CopyFrom(point) },
                    },
                    Flag2 = new AuthFlag { Enabled = 1 },
                    Flag3 = new AuthFlag { Enabled = 1 },
                },
            },
        };
        return envelope.ToByteArray();
    }

    internal static byte[] EncodeFileRequest(
        int requestId, string deviceName, string jobId, IEnumerable<XiaomiWireFile> files)
    {
        var body = new FileSendRequestBody
        {
            RequestId = requestId,
            DeviceName = deviceName,
            JobId = jobId,
        };
        body.Files.AddRange(files.Select(file => new WireFileInfo
        {
            Name = file.Name,
            Size = file.Size,
            Id = file.Id,
            Hash = file.Hash,
            MimeType = file.MimeType,
        }));
        return new FileSendEnvelope
        {
            Tag = 1,
            Version = 1,
            Body = ByteString.CopyFrom(body.ToByteArray()),
        }.ToByteArray();
    }

    internal static byte[] EncodeFileRequestResponse(int requestId, bool accept)
    {
        var body = new FileSendRequestResponseBody
        {
            RequestId = requestId,
            RejectReason = accept ? 0UL : 1UL,
        };
        return new FileSendEnvelope
        {
            Tag = 2,
            Version = 1,
            Body = ByteString.CopyFrom(body.ToByteArray()),
        }.ToByteArray();
    }

    internal static byte[] EncodeCompleteResponse(int requestId)
    {
        return new FileSendEnvelope
        {
            Tag = CompleteResponseTag,
            Version = 1,
            Body = ByteString.CopyFrom(new FileSendCompleteResponseBody
            {
                RequestId = requestId,
            }.ToByteArray()),
        }.ToByteArray();
    }

    internal static byte[] EncodeCompleteRequest() =>
        new FileSendEnvelope { Tag = CompleteRequestTag }.ToByteArray();
}

internal sealed record PhysicalDecoded(
    ulong Id, ulong Kind, PhysicalSync? SyncRequest, PhysicalSyncReply? SyncReply,
    PhysicalHeartbeat? Heartbeat, PhysicalHeartbeatAck? HeartbeatAck,
    PhysicalClose? Close, PhysicalCloseAck? CloseAck);

internal sealed record LogicalDecoded(
    byte Local, byte Remote, uint Full, bool Encrypted, ReadOnlyMemory<byte> Body);

internal sealed record XiaomiWireFile(
    string Name, ulong Size, string Id, string Hash, string MimeType);
