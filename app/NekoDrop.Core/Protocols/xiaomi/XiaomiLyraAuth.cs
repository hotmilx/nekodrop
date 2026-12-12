// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Hyperclix.Proto.Auth;

namespace NekoDrop;

/// <summary>
/// Pair authentication for one Lyra logical channel. Account certificates prove
/// that both devices belong to the same Xiaomi account; the ephemeral P-256
/// exchange protects the per-session AES-GCM key.
/// </summary>
internal sealed class XiaomiLyraAuth : IDisposable
{
    static readonly byte[] PairSalt = Convert.FromHexString(
        "329bfc53393655d75ab08398ca9191effaa337f2e0beb573b1f9a3d015576480");
    static readonly byte[] CertificateSalt = Convert.FromHexString(
        "5ed5a3f836f6b54f7b1efad02714d5177b8a1f0f19e369cc0be8d98ba6297317");
    const ulong PairCapability = 16;
    const ulong PairCipher = 8;
    const ulong CertificateCapability = 64;
    const ulong CertificateCipher = 2;

    readonly XiaomiLyraAccount _account;
    readonly int _peerType;
    readonly string? _expectedPeerShort;
    readonly bool _server;
    readonly bool _certificateServer;
    readonly X509Certificate2? _peerCertificate;
    readonly ECDiffieHellman _ephemeral;
    readonly byte[] _point;
    readonly byte[] _nonce;
    byte[]? _shared;
    byte[]? _pendingKey;
    byte[]? _privateData;

    internal XiaomiLyraAuth(
        XiaomiLyraAccount account, int peerType, string? expectedPeerShort = null,
        bool server = false, X509Certificate2? peerCertificate = null)
    {
        _account = account;
        _peerType = peerType;
        _expectedPeerShort = expectedPeerShort;
        _server = server;
        _certificateServer = peerCertificate is not null;
        _peerCertificate = peerCertificate;
        _ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        _point = ExportPoint(_ephemeral.ExportParameters(false));
        _nonce = RandomNumberGenerator.GetBytes(32);
    }

    internal bool Complete => Key is not null;
    internal byte[]? Key { get; private set; }
    internal string PeerShortId { get; private set; } = "";

    internal static XiaomiLyraAuth CreateServer(
        XiaomiLyraAccount account, int peerType, string expectedPeerShort) =>
        new(account, peerType, expectedPeerShort, server: true);

    internal static XiaomiLyraAuth CreateCertificateServer(
        XiaomiLyraAccount account, int peerType, string expectedPeerShort,
        X509Certificate2 peerCertificate) =>
        new(account, peerType, expectedPeerShort, server: true,
            peerCertificate: peerCertificate);

    internal static bool IsCertificateEnvelope(ReadOnlySpan<byte> data)
    {
        var envelope = AuthEnvelope.Parser.ParseFrom(data);
        return envelope.Family == 4 && envelope.Subkind == 5;
    }

    internal static X509Certificate2? TryLoadCachedCertificate(
        XiaomiLyraAccount account, int peerType, string peerShort)
    {
        try
        {
            var path = Path.Combine(
                account.Directory, "peer-certificates", $"{peerShort}-{peerType}.der");
            return File.Exists(path) ? new X509Certificate2(path) : null;
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            XiaomiLyraLog.Write(
                "identity: could not load cached phone certificate: " + error.Message);
            return null;
        }
    }

    internal byte[] Encrypt(ReadOnlySpan<byte> plaintext) =>
        XiaomiLyraCrypto.Encrypt(
            Key ?? throw new InvalidOperationException("Xiaomi authentication is incomplete"),
            plaintext);

    internal byte[] Decrypt(ReadOnlySpan<byte> packet) =>
        XiaomiLyraCrypto.Decrypt(
            Key ?? throw new InvalidOperationException("Xiaomi authentication is incomplete"),
            packet);

    internal byte[] ClientNotify()
    {
        return new AuthEnvelope
        {
            Family = 2,
            Subkind = 4,
            Pair = new PairAuthMessage
            {
                Kind = 1,
                Notify = new PairClientNotify
                {
                    Suite = OwnSuite(PairCapability, PairCipher),
                    Flag2 = new AuthFlag { Enabled = 1 },
                    Flag3 = new AuthFlag { Enabled = 1 },
                },
            },
        }.ToByteArray();
    }

    internal byte[]? Handle(ReadOnlySpan<byte> data)
    {
        var envelope = AuthEnvelope.Parser.ParseFrom(data);
        if (envelope.Subkind == 1)
            throw new InvalidDataException("Xiaomi phone rejected account authentication");
        if (envelope.Family != 2 || envelope.Subkind != 4)
            throw new InvalidDataException("Unexpected Xiaomi account authentication message");
        var pair = envelope.Pair
            ?? throw new InvalidDataException("Xiaomi account authentication body is missing");
        return pair.Kind switch
        {
            2 => AcceptServerNotify(pair.Reply
                ?? throw new InvalidDataException("Xiaomi authentication reply is missing")),
            4 => AcceptServerProof(pair.Proof
                ?? throw new InvalidDataException("Xiaomi authentication proof is missing")),
            _ => throw new InvalidDataException(
                $"Unexpected Xiaomi account authentication stage {pair.Kind}"),
        };
    }

    internal byte[]? HandleServer(ReadOnlySpan<byte> data)
    {
        if (!_server)
            throw new InvalidOperationException("Xiaomi authentication is not in server mode");
        var envelope = AuthEnvelope.Parser.ParseFrom(data);
        if (envelope.Subkind == 1)
            throw new InvalidDataException("Xiaomi phone rejected account authentication");
        if (envelope.Family == 4 && envelope.Subkind == 5)
            return HandleCertificateServer(envelope);
        if (envelope.Family != 2 || envelope.Subkind != 4)
            throw new InvalidDataException("Unexpected Xiaomi account authentication message");
        var pair = envelope.Pair
            ?? throw new InvalidDataException("Xiaomi account authentication body is missing");
        return pair.Kind switch
        {
            1 => AcceptClientNotify(pair.Notify
                ?? throw new InvalidDataException("Xiaomi authentication notify is missing")),
            3 => AcceptClientFinished(pair.Finished
                ?? throw new InvalidDataException("Xiaomi authentication finish is missing")),
            _ => throw new InvalidDataException(
                $"Unexpected Xiaomi account authentication stage {pair.Kind}"),
        };
    }

    byte[] HandleCertificateServer(AuthEnvelope envelope)
    {
        if (!_certificateServer)
            throw new InvalidDataException(
                "Xiaomi phone requested cached certificate authentication without a cached certificate");
        var message = envelope.Certificate
            ?? throw new InvalidDataException("Xiaomi certificate authentication body is missing");
        switch (message.Kind)
        {
            case 1:
            {
                var notify = message.Notify
                    ?? throw new InvalidDataException(
                        "Xiaomi certificate authentication notify is missing");
                if (notify.Marker != 4)
                    throw new InvalidDataException(
                        "Xiaomi certificate authentication marker is invalid");
                var suite = notify.Suite
                    ?? throw new InvalidDataException(
                        "Xiaomi phone omitted its certificate suite");
                ValidateSuite(
                    suite, CertificateCapability, CertificateCipher);
                var peerPoint = suite.Point?.Data.ToByteArray()
                    ?? throw new InvalidDataException(
                        "Xiaomi phone omitted its ECDH point");
                var peerNonce = suite.Nonce.ToByteArray();
                if (peerNonce.Length != 32)
                    throw new InvalidDataException(
                        "Xiaomi certificate nonce has the wrong size");
                _lastPeerNonce = peerNonce.ToArray();
                _shared = DeriveShared(peerPoint);
                var signature = _account.Key.SignData(
                    Combine(_point, peerPoint), HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence);
                return new AuthEnvelope
                {
                    Family = 4,
                    Subkind = 5,
                    Certificate = new CertificateAuthMessage
                    {
                        Kind = 2,
                        Reply = new CertificateReply
                        {
                            Suite = OwnSuite(
                                CertificateCapability, CertificateCipher),
                            EncryptedSignature = ByteString.CopyFrom(
                                XiaomiLyraCrypto.Encrypt(_shared, signature)),
                            Flag4 = new AuthFlag { Enabled = 1 },
                            Flag5 = new AuthFlag { Enabled = 1 },
                        },
                    },
                }.ToByteArray();
            }
            case 3:
            {
                var finished = message.Finished
                    ?? throw new InvalidDataException(
                        "Xiaomi certificate authentication finish is missing");
                var shared = _shared
                    ?? throw new InvalidOperationException(
                        "Xiaomi certificate authentication is out of order");
                var peerPoint = _lastPeerPoint
                    ?? throw new InvalidOperationException(
                        "Xiaomi certificate authentication is out of order");
                var signature = XiaomiLyraCrypto.Decrypt(
                    shared, finished.EncryptedSignature.ToByteArray());
                using var peerKey = _peerCertificate!.GetECDsaPublicKey()
                    ?? throw new InvalidDataException(
                        "Cached Xiaomi phone certificate has no EC key");
                if (!peerKey.VerifyData(
                        Combine(peerPoint, _point), signature,
                        HashAlgorithmName.SHA256,
                        DSASignatureFormat.Rfc3279DerSequence))
                    throw new InvalidDataException(
                        "Cached Xiaomi phone certificate signature is invalid");
                var peerNonce = _lastPeerNonce
                    ?? throw new InvalidOperationException(
                        "Xiaomi certificate authentication nonce is missing");
                var pending = XiaomiLyraCrypto.Hkdf(
                    shared, Combine(peerNonce, _nonce), CertificateSalt);
                if (finished.PrivateData.Length > 0)
                    _privateData = XiaomiLyraCrypto.Decrypt(
                        pending, finished.PrivateData.Span);
                Key = pending;
                return new AuthEnvelope
                {
                    Family = 4,
                    Subkind = 5,
                    Certificate = new CertificateAuthMessage
                    {
                        Kind = 4,
                        Proof = new CertificateProof
                        {
                            EncryptedProof = ByteString.CopyFrom(
                                XiaomiLyraCrypto.Encrypt(
                                    pending, Combine(shared, _point))),
                        },
                    },
                }.ToByteArray();
            }
            default:
                throw new InvalidDataException(
                    $"Unexpected Xiaomi certificate authentication stage {message.Kind}");
        }
    }

    byte[] AcceptClientNotify(PairClientNotify notify)
    {
        var suite = notify.Suite
            ?? throw new InvalidDataException("Xiaomi phone omitted its authentication suite");
        ValidateSuite(suite, PairCapability, PairCipher);
        var peerPoint = suite.Point?.Data.ToByteArray()
            ?? throw new InvalidDataException("Xiaomi phone omitted its ECDH point");
        var peerNonce = suite.Nonce.ToByteArray();
        if (peerNonce.Length != 32)
            throw new InvalidDataException("Xiaomi authentication nonce has the wrong size");
        _shared = DeriveShared(peerPoint);
        _pendingKey = XiaomiLyraCrypto.Hkdf(
            _shared, Combine(peerNonce, _nonce), PairSalt);

        var ownSignature = _account.Key.SignData(
            Combine(_point, peerPoint), HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
        var ownCredential = new Credential
        {
            Certificate = ByteString.CopyFrom(_account.Cert3.RawData),
            Signature = ByteString.CopyFrom(ownSignature),
        };
        return new AuthEnvelope
        {
            Family = 2,
            Subkind = 4,
            Pair = new PairAuthMessage
            {
                Kind = 2,
                Reply = new PairServerNotify
                {
                    Suite = OwnSuite(PairCapability, PairCipher),
                    EncryptedCredential = ByteString.CopyFrom(
                        XiaomiLyraCrypto.Encrypt(_shared, ownCredential.ToByteArray())),
                    Flag3 = new AuthFlag { Enabled = 1 },
                    Flag4 = new AuthFlag { Enabled = 1 },
                },
            },
        }.ToByteArray();
    }

    byte[] AcceptClientFinished(PairClientFinished finished)
    {
        var shared = _shared
            ?? throw new InvalidOperationException("Xiaomi authentication is out of order");
        var pending = _pendingKey
            ?? throw new InvalidOperationException("Xiaomi authentication is out of order");
        var peerPoint = _lastPeerPoint
            ?? throw new InvalidOperationException("Xiaomi authentication is out of order");
        var credentialBytes = XiaomiLyraCrypto.Decrypt(
            shared, finished.EncryptedCredential.ToByteArray());
        var credential = Credential.Parser.ParseFrom(credentialBytes);
        var peerCertificate = X509Certificate2.CreateFromPem(
            PemEncoding.WriteString(
                "CERTIFICATE", credential.Certificate.ToByteArray()));
        _account.ValidatePeerCertificate(
            peerCertificate, _peerType, _expectedPeerShort);
        using (var peerKey = peerCertificate.GetECDsaPublicKey()
            ?? throw new InvalidDataException("Xiaomi phone certificate has no EC key"))
        {
            if (!peerKey.VerifyData(
                    Combine(peerPoint, _point),
                    credential.Signature.ToByteArray(),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence))
                throw new InvalidDataException(
                    "Xiaomi phone account credential signature is invalid");
        }
        PeerShortId = XiaomiLyraAccount.ShortIdForCertificate(peerCertificate);
        CachePeerCertificate(peerCertificate);
        if (finished.EncryptedPrivateData.Length > 0)
            _privateData = XiaomiLyraCrypto.Decrypt(
                pending, finished.EncryptedPrivateData.Span);
        Key = pending.ToArray();

        return new AuthEnvelope
        {
            Family = 2,
            Subkind = 4,
            Pair = new PairAuthMessage
            {
                Kind = 4,
                Proof = new PairServerFinished
                {
                    EncryptedProof = ByteString.CopyFrom(
                        XiaomiLyraCrypto.Encrypt(pending, Combine(shared, _point))),
                },
            },
        }.ToByteArray();
    }

    internal byte[]? TakePrivateData()
    {
        var data = _privateData;
        _privateData = null;
        return data;
    }

    byte[] AcceptServerNotify(PairServerNotify reply)
    {
        var suite = reply.Suite
            ?? throw new InvalidDataException("Xiaomi phone omitted its authentication suite");
        ValidateSuite(suite, PairCapability, PairCipher);
        var peerPoint = suite.Point?.Data.ToByteArray()
            ?? throw new InvalidDataException("Xiaomi phone omitted its ECDH point");
        var peerNonce = suite.Nonce.ToByteArray();
        if (peerNonce.Length != 32)
            throw new InvalidDataException("Xiaomi authentication nonce has the wrong size");
        _shared = DeriveShared(peerPoint);

        var encrypted = reply.EncryptedCredential.ToByteArray();
        var credentialBytes = XiaomiLyraCrypto.Decrypt(_shared, encrypted);
        var credential = Credential.Parser.ParseFrom(credentialBytes);
        var peerCertificate = X509Certificate2.CreateFromPem(
            PemEncoding.WriteString(
                "CERTIFICATE", credential.Certificate.ToByteArray()));
        _account.ValidatePeerCertificate(
            peerCertificate, _peerType, _expectedPeerShort);
        using (var peerKey = peerCertificate.GetECDsaPublicKey()
            ?? throw new InvalidDataException("Xiaomi phone certificate has no EC key"))
        {
            if (!peerKey.VerifyData(
                    Combine(peerPoint, _point),
                    credential.Signature.ToByteArray(),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence))
                throw new InvalidDataException(
                    "Xiaomi phone account credential signature is invalid");
        }
        PeerShortId = XiaomiLyraAccount.ShortIdForCertificate(peerCertificate);
        CachePeerCertificate(peerCertificate);
        _pendingKey = XiaomiLyraCrypto.Hkdf(
            _shared, Combine(_nonce, peerNonce), PairSalt);

        var ownSignature = _account.Key.SignData(
            Combine(_point, peerPoint), HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
        var ownCredential = new Credential
        {
            Certificate = ByteString.CopyFrom(_account.Cert3.RawData),
            Signature = ByteString.CopyFrom(ownSignature),
        };
        return new AuthEnvelope
        {
            Family = 2,
            Subkind = 4,
            Pair = new PairAuthMessage
            {
                Kind = 3,
                Finished = new PairClientFinished
                {
                    EncryptedCredential = ByteString.CopyFrom(
                        XiaomiLyraCrypto.Encrypt(_shared, ownCredential.ToByteArray())),
                },
            },
        }.ToByteArray();
    }

    byte[] AcceptServerProof(PairServerFinished proof)
    {
        var pending = _pendingKey
            ?? throw new InvalidOperationException("Xiaomi authentication is out of order");
        var clear = XiaomiLyraCrypto.Decrypt(
            pending, proof.EncryptedProof.ToByteArray());
        var peerPoint = _lastPeerPoint
            ?? throw new InvalidOperationException("Xiaomi authentication is out of order");
        if (!clear.AsSpan().SequenceEqual(Combine(_shared!, peerPoint)))
            throw new InvalidDataException("Xiaomi account authentication proof is invalid");
        Key = pending.ToArray();
        return [];
    }

    byte[]? _lastPeerPoint;

    byte[] DeriveShared(byte[] peerPoint)
    {
        if (peerPoint.Length != 65 || peerPoint[0] != 4)
            throw new InvalidDataException("Xiaomi ECDH point has the wrong format");
        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = peerPoint.AsSpan(1, 32).ToArray(),
                Y = peerPoint.AsSpan(33, 32).ToArray(),
            },
        };
        parameters.Validate();
        using var peer = ECDiffieHellman.Create(parameters);
        _lastPeerPoint = peerPoint.ToArray();
        return _ephemeral.DeriveRawSecretAgreement(peer.PublicKey);
    }

    byte[]? _lastPeerNonce;

    EncryptionSuite OwnSuite(ulong capability, ulong cipher) => new()
    {
        Id = 1,
        Nonce = ByteString.CopyFrom(_nonce),
        Capability = capability,
        Cipher = cipher,
        Point = new KeyPoint
        {
            Kind = 1,
            Data = ByteString.CopyFrom(_point),
        },
    };

    static void ValidateSuite(EncryptionSuite suite, ulong capability, ulong cipher)
    {
        if (suite.Id != 1 ||
            (suite.Capability & capability) != capability ||
            (suite.Cipher & cipher) != cipher ||
            suite.Point?.Kind != 1)
            throw new InvalidDataException("Xiaomi phone sent an unsupported cipher suite");
    }

    static byte[] ExportPoint(ECParameters parameters)
    {
        var point = new byte[65];
        point[0] = 4;
        parameters.Q.X!.CopyTo(point, 1);
        parameters.Q.Y!.CopyTo(point, 33);
        return point;
    }

    static byte[] Combine(params byte[][] parts)
    {
        var result = new byte[parts.Sum(part => part.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }

    void CachePeerCertificate(X509Certificate2 certificate)
    {
        try
        {
            var directory = Path.Combine(_account.Directory, "peer-certificates");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{PeerShortId}-{_peerType}.der");
            File.WriteAllBytes(path, certificate.RawData);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            XiaomiLyraLog.Write("identity: could not cache verified phone certificate: " +
                                e.Message);
        }
    }

    public void Dispose() => _ephemeral.Dispose();
}
