// SPDX-License-Identifier: GPL-2.0-only
using System.Formats.Asn1;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>
/// Xiaomi MiConnect account identity used by the native Lyra transport.
/// The QR login contacts Xiaomi only after the user explicitly starts it.
/// </summary>
internal static class XiaomiLyraAccountManager
{
    const string LoginUrl = "https://account.xiaomi.com/pass/serviceLogin";
    const string QrUrl = "https://account.xiaomi.com/longPolling/loginUrl";
    internal const string IdmOrigin = "https://idm.api.io.mi.com";
    const string Sid = "miconnect";
    static readonly SemaphoreSlim ReceiveRegistration = new(1, 1);
    /// <summary>After a failed registration, discovery (every 10 s) must not ask Xiaomi's server each round.</summary>
    static readonly TimeSpan ReceiveRetry = TimeSpan.FromMinutes(5);
    static DateTime _receiveRetryAt;

    internal static string AccountDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "nekodrop", "xiaomi-account");

    internal static string ReceiveAccountDirectory => AccountDirectory + "-receive";

    internal static XiaomiLyraAccount? TryLoad()
    {
        return TryLoadDirectory(AccountDirectory);
    }

    internal static XiaomiLyraAccount? TryLoadReceive()
    {
        var account = TryLoadDirectory(ReceiveAccountDirectory);
        if (account is not null) return account;
        account = TryLoad();
        return account?.DeviceType == (int)XiaomiLyraProtocol.OtherPcDeviceType
            ? account
            : null;
    }

    internal static async Task<XiaomiLyraAccount?> EnsureReceiveAsync(
        CancellationToken cancellationToken)
    {
        if (TryLoadReceive() is { } receive) return receive;
        await ReceiveRegistration.WaitAsync(cancellationToken);
        try
        {
            if (TryLoadReceive() is { } registered) return registered;
            if (DateTime.UtcNow < _receiveRetryAt) return null;
            var sender = TryLoad();
            if (sender is null) return null;
            try
            {
                return await RegisterIntoAsync(
                    sender.Credentials, ReceiveAccountDirectory,
                    (int)XiaomiLyraProtocol.OtherPcDeviceType,
                    "windows-receiver", cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                                      HttpRequestException or CryptographicException or
                                      InvalidDataException or JsonException ||
                                      e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _receiveRetryAt = DateTime.UtcNow + ReceiveRetry;
                XiaomiLyraLog.Write(
                    "receive identity registration failed: " +
                    e.GetType().Name + ": " + e.Message);
                return null;
            }
        }
        finally { ReceiveRegistration.Release(); }
    }

    static XiaomiLyraAccount? TryLoadDirectory(string directory)
    {
        try
        {
            if (!File.Exists(Path.Combine(directory, "credentials.json")) ||
                !File.Exists(Path.Combine(directory, "device.json")) ||
                !File.Exists(Path.Combine(directory, "device-key.pem")) ||
                !File.Exists(Path.Combine(directory, "cert2.pem")) ||
                !File.Exists(Path.Combine(directory, "cert3.pem")))
                return null;
            var account = XiaomiLyraAccount.Load(directory);
            account.Validate();
            return account;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                                  CryptographicException or InvalidDataException or
                                  JsonException or ArgumentException)
        {
            XiaomiLyraLog.Write("identity: stored account could not be loaded: " +
                                e.GetType().Name + ": " + e.Message);
            return null;
        }
    }

    internal static async Task<XiaomiLyraQrLogin> BeginQrLoginAsync(
        CancellationToken cancellationToken = default)
    {
        var directory = AccountDirectory;
        PreparePrivateDirectory(directory);
        var cookies = new CookieContainer();
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NekoDrop/2.6 (Windows)");
        try
        {
            var initialUrl = LoginUrl + "?sid=" + Uri.EscapeDataString(Sid) + "&_json=true";
            var initial = await GetJsonAsync(client, initialUrl, cancellationToken);
            var parameters = new List<KeyValuePair<string, string>>
            {
                Pair("sid", Required(initial, "sid")),
                Pair("qs", Required(initial, "qs")),
                Pair("callback", Required(initial, "callback")),
                Pair("serviceParam", Required(initial, "serviceParam")),
                Pair("_sign", Required(initial, "_sign")),
                Pair("_qrsize", "400"),
                Pair("_locale", "zh_CN"),
                Pair("_hasLogo", "false"),
            };
            var qr = await GetJsonAsync(client, QrUrl + "?" + Query(parameters), cancellationToken);
            if (Int64(qr, "code") != 0)
                throw new InvalidDataException("Xiaomi QR initialization was rejected");
            var qrEndpoint = Required(qr, "qr");
            var image = await client.GetByteArrayAsync(qrEndpoint, cancellationToken);
            var imagePath = Path.Combine(directory, "qr.png");
            await WritePrivateAsync(imagePath, image, cancellationToken);
            var expires = TimeSpan.FromSeconds(Math.Clamp(Int64(qr, "timeout"), 30, 600));
            return new XiaomiLyraQrLogin(
                client, cookies, directory, imagePath, Required(qr, "lp"), expires);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    static async Task<JsonElement> GetJsonAsync(
        HttpClient client, string url, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        using var document = JsonDocument.Parse(StripJsonPrefix(bytes));
        return document.RootElement.Clone();
    }

    internal static XiaomiLyraAccount Register(JsonElement authorized)
    {
        var credentials = new XiaomiLyraCredentials
        {
            Sid = Sid,
            UserId = Scalar(authorized, "userId"),
            CUserId = Scalar(authorized, "cUserId"),
            Security = Required(authorized, "ssecurity"),
            ServiceToken = Required(authorized, "serviceToken"),
        };
        return RegisterAsync(credentials, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal static async Task<XiaomiLyraAccount> RegisterAsync(
        XiaomiLyraCredentials credentials, CancellationToken cancellationToken)
    {
        var account = await RegisterIntoAsync(
            credentials, AccountDirectory,
            (int)XiaomiLyraProtocol.PcDeviceType,
            "windows", cancellationToken);
        // Sending works without the receive identity: a failure here must not
        // fail the sign-in. EnsureReceiveAsync registers it later.
        _receiveRetryAt = default;
        try
        {
            await RegisterIntoAsync(
                credentials, ReceiveAccountDirectory,
                (int)XiaomiLyraProtocol.OtherPcDeviceType,
                "windows-receiver", cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                                  HttpRequestException or CryptographicException or
                                  InvalidDataException or JsonException ||
                                  e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            XiaomiLyraLog.Write(
                "receive identity registration failed: " +
                e.GetType().Name + ": " + e.Message);
        }
        return account;
    }

    static async Task<XiaomiLyraAccount> RegisterIntoAsync(
        XiaomiLyraCredentials credentials, string directory, int deviceType,
        string devicePrefix, CancellationToken cancellationToken)
    {
        PreparePrivateDirectory(directory);
        await WritePrivateAsync(
            Path.Combine(directory, "credentials.json"),
            JsonSerializer.SerializeToUtf8Bytes(credentials),
            cancellationToken);

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NekoDrop/2.6 (Windows)");
        var cert2 = await AccountPostAsync(
            client, credentials,
            "/appgateway/miot/miconnect_server/MiconnectService/common/lv2Cert",
            "{}"u8.ToArray(), cancellationToken);
        var cert2Pem = Required(cert2, "cert");
        await WritePrivateAsync(
            Path.Combine(directory, "cert2.pem"),
            Encoding.UTF8.GetBytes(cert2Pem), cancellationToken);

        var deviceId = devicePrefix + "-" + Guid.NewGuid().ToString("N");
        var device = new XiaomiLyraDevice
        {
            DeviceId = deviceId,
            DeviceType = deviceType,
            CreatedEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        await WritePrivateAsync(
            Path.Combine(directory, "device.json"),
            JsonSerializer.SerializeToUtf8Bytes(device), cancellationToken);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await WritePrivateAsync(
            Path.Combine(directory, "device-key.pem"),
            Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()), cancellationToken);
        var subject = DeviceSubject(credentials.UserId, deviceId, deviceType);
        var request = new CertificateRequest(
            new X500DistinguishedName("CN=" + subject),
            key, HashAlgorithmName.SHA256);
        var csr = PemEncoding.WriteString("CERTIFICATE REQUEST", request.CreateSigningRequest());
        await WritePrivateAsync(
            Path.Combine(directory, "device.csr.pem"),
            Encoding.ASCII.GetBytes(csr), cancellationToken);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            did = Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId))),
            deviceType,
            csr,
        });
        var cert3 = await AccountPostAsync(
            client, credentials,
            "/appgateway/miot/miconnect_server/MiconnectService/common/lyra/getCert",
            payload.Concat("\n"u8.ToArray()).ToArray(), cancellationToken);
        await WritePrivateAsync(
            Path.Combine(directory, "cert3.pem"),
            Encoding.UTF8.GetBytes(Required(cert3, "cert")), cancellationToken);
        var account = XiaomiLyraAccount.Load(directory);
        account.Validate();
        return account;
    }

    static async Task<JsonElement> AccountPostAsync(
        HttpClient client, XiaomiLyraCredentials credentials, string path,
        byte[] payload, CancellationToken cancellationToken)
    {
        var nonce = RandomNumberGenerator.GetBytes(8)
            .Concat(BitConverter.GetBytes(
                (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60))
                .Reverse().ToArray())
            .ToArray();
        var security = Convert.FromBase64String(credentials.Security);
        var key = SHA256.HashData(security.Concat(nonce).ToArray());
        var encrypted = Convert.ToBase64String(XiaomiLyraCrypto.Encrypt(key, payload));
        var hash = Convert.ToBase64String(RandomNumberGenerator.GetBytes(8));
        var signature = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"POST&{path}&data={encrypted}&rc4_hash__={hash}&{Convert.ToBase64String(key)}")));
        var body = Query(
            new[]
            {
                Pair("_nonce", Convert.ToBase64String(nonce)),
                Pair("data", encrypted),
                Pair("rc4_hash__", hash),
                Pair("signature", signature),
            });
        using var request = new HttpRequestMessage(
            HttpMethod.Post, IdmOrigin + "/app" + path)
        {
            Content = new StringContent(
                body, Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        request.Headers.UserAgent.ParseAdd("IDM");
        request.Headers.TryAddWithoutValidation("X-XIAOMI-PROTOCAL-FLAG", "PROTOCAL-HTTPS");
        request.Headers.TryAddWithoutValidation("MIOT-ENCRYPT-ALGORITHM", "ENCRYPT-AES");
        request.Headers.TryAddWithoutValidation("SHA-ALGORITHM", "HASH-SHA256");
        request.Headers.TryAddWithoutValidation(
            "Cookie", $"serviceToken={credentials.ServiceToken}; cUserId={credentials.CUserId}");
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var clear = bytes.Length > 0 && bytes[0] == (byte)'{'
            ? bytes
            : XiaomiLyraCrypto.Decrypt(
                key, Convert.FromBase64String(Encoding.ASCII.GetString(bytes)));
        using var document = JsonDocument.Parse(clear);
        var root = document.RootElement;
        if (Int64(root, "code") != 0)
            throw new InvalidDataException("Xiaomi account certificate request was rejected");
        return root.GetProperty("result").Clone();
    }

    internal static string DeviceSubject(string uid, string deviceId, int deviceType)
    {
        var device = Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId)));
        var account = Base64Url(SHA256.HashData(
            Encoding.UTF8.GetBytes(device + uid)));
        return $"lyra.{account}.{device}.{deviceType}";
    }

    static string Required(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text
            ? text
            : throw new InvalidDataException($"Xiaomi response is missing {property}");

    static string Scalar(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : value.ToString()
            : "";

    static long Int64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.TryGetInt64(out var number) ? number : 0;

    static KeyValuePair<string, string> Pair(string key, string value) => new(key, value);

    static string Query(IEnumerable<KeyValuePair<string, string>> values) =>
        string.Join('&', values.Select(FormPair));

    static string FormPair(KeyValuePair<string, string> value) =>
        Uri.EscapeDataString(value.Key) + "=" + Uri.EscapeDataString(value.Value);

    internal static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] FromBase64Url(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        text += new string('=', (4 - text.Length % 4) % 4);
        return Convert.FromBase64String(text);
    }

    internal static byte[] StripJsonPrefix(byte[] bytes)
    {
        var prefix = Encoding.ASCII.GetBytes("&&&START&&&");
        return bytes.AsSpan().StartsWith(prefix) ? bytes[prefix.Length..] : bytes;
    }

    static async Task WritePrivateAsync(
        string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var file = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous))
            {
                await file.WriteAsync(bytes, cancellationToken);
                await file.FlushAsync(cancellationToken);
            }
            HardenFile(temporary);
            File.Move(temporary, path, overwrite: true);
            HardenFile(path);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static void PreparePrivateDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var user = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("Missing Windows user identity");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(
                user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or
                                  InvalidOperationException or PlatformNotSupportedException)
        {
            XiaomiLyraLog.Write("identity: could not restrict account directory ACL: " + e.Message);
        }
    }

    static void HardenFile(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var user = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("Missing Windows user identity");
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(
                user, FileSystemRights.FullControl,
                AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or
                                  InvalidOperationException or PlatformNotSupportedException)
        {
            XiaomiLyraLog.Write("identity: could not restrict private file ACL: " + e.Message);
        }
    }
}

internal sealed class XiaomiLyraQrLogin : IDisposable
{
    readonly HttpClient _client;
    readonly CookieContainer _cookies;
    readonly string _directory;
    readonly string _pollingUrl;
    readonly DateTimeOffset _deadline;

    internal XiaomiLyraQrLogin(
        HttpClient client, CookieContainer cookies, string directory,
        string imagePath, string pollingUrl, TimeSpan expiresIn)
    {
        _client = client;
        _cookies = cookies;
        _directory = directory;
        _pollingUrl = pollingUrl;
        _deadline = DateTimeOffset.UtcNow + expiresIn;
        ImagePath = imagePath;
    }

    internal string ImagePath { get; }

    internal async Task<XiaomiLyraAccount> WaitAsync(
        CancellationToken cancellationToken = default)
    {
        JsonElement authorized;
        while (true)
        {
            var remaining = _deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("Xiaomi login QR code expired");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(remaining < TimeSpan.FromSeconds(50)
                ? remaining : TimeSpan.FromSeconds(50));
            try
            {
                using var response = await _client.GetAsync(_pollingUrl, timeout.Token);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                using var document = JsonDocument.Parse(
                    XiaomiLyraAccountManager.StripJsonPrefix(bytes));
                authorized = document.RootElement.Clone();
                break;
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested &&
                DateTimeOffset.UtcNow < _deadline)
            {
            }
        }
        if (authorized.TryGetProperty("code", out var code) &&
            code.TryGetInt64(out var codeValue) && codeValue != 0)
            throw new InvalidDataException("Xiaomi login was not authorized");
        var location = authorized.TryGetProperty("location", out var locationNode)
            ? locationNode.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(location))
            throw new InvalidDataException("Xiaomi login response is missing its callback");
        Uri? finalUri;
        using (var callback = await _client.GetAsync(location, cancellationToken))
        {
            callback.EnsureSuccessStatusCode();
            finalUri = callback.RequestMessage?.RequestUri;
        }

        var cookieHeaders = new List<string> { _cookies.GetCookieHeader(new Uri(location)) };
        if (finalUri is not null) cookieHeaders.Add(_cookies.GetCookieHeader(finalUri));
        cookieHeaders.Add(_cookies.GetCookieHeader(
            new Uri(XiaomiLyraAccountManager.IdmOrigin + "/")));
        cookieHeaders.Add(_cookies.GetCookieHeader(
            new Uri("https://idm.api.io.mi.com/")));
        var token = cookieHeaders
            .Select(FindServiceToken)
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));
        var credentials = new XiaomiLyraCredentials
        {
            Sid = "miconnect",
            UserId = authorized.TryGetProperty("userId", out var userId)
                ? userId.ValueKind == JsonValueKind.String ? userId.GetString() ?? "" : userId.ToString()
                : "",
            CUserId = authorized.TryGetProperty("cUserId", out var cUserId)
                ? cUserId.GetString() ?? "" : "",
            Security = authorized.TryGetProperty("ssecurity", out var security)
                ? security.GetString() ?? "" : "",
            ServiceToken = token ?? "",
        };
        if (credentials.UserId.Length == 0 || credentials.Security.Length == 0 ||
            credentials.ServiceToken.Length == 0)
            throw new InvalidDataException("Xiaomi login did not return complete credentials");
        return await XiaomiLyraAccountManager.RegisterAsync(
            credentials, cancellationToken).ConfigureAwait(false);
    }

    static string? FindServiceToken(string cookies)
    {
        string? generic = null;
        foreach (var item in cookies.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = item.IndexOf('=');
            if (split <= 0) continue;
            var name = item[..split].Trim();
            var value = item[(split + 1)..].Trim();
            if (name == "miconnect_serviceToken") return value;
            if (name == "serviceToken") generic = value;
        }
        return generic;
    }

    public void Dispose() => _client.Dispose();
}

internal sealed class XiaomiLyraAccount
{
    XiaomiLyraAccount(
        string directory, XiaomiLyraCredentials credentials,
        XiaomiLyraDevice device, ECDsa key,
        X509Certificate2 cert2, X509Certificate2 cert3)
    {
        Directory = directory;
        Credentials = credentials;
        Device = device;
        Key = key;
        Cert2 = cert2;
        Cert3 = cert3;
    }

    internal string Directory { get; }
    internal XiaomiLyraCredentials Credentials { get; }
    internal XiaomiLyraDevice Device { get; }
    internal ECDsa Key { get; }
    internal X509Certificate2 Cert2 { get; }
    internal X509Certificate2 Cert3 { get; }
    internal string Uid => Credentials.UserId;
    internal string DeviceId => Device.DeviceId;
    internal int DeviceType => Device.DeviceType;

    internal static XiaomiLyraAccount Load(string directory)
    {
        var credentials = JsonSerializer.Deserialize<XiaomiLyraCredentials>(
            File.ReadAllBytes(Path.Combine(directory, "credentials.json")))
            ?? throw new InvalidDataException("Xiaomi credentials are empty");
        var device = JsonSerializer.Deserialize<XiaomiLyraDevice>(
            File.ReadAllBytes(Path.Combine(directory, "device.json")))
            ?? throw new InvalidDataException("Xiaomi device identity is empty");
        if (credentials.Sid != "miconnect" ||
            credentials.UserId.Length == 0 ||
            credentials.Security.Length == 0 ||
            credentials.ServiceToken.Length == 0 ||
            device.DeviceId.Length == 0 ||
            device.DeviceType is not (4 or 21))
            throw new InvalidDataException("Xiaomi account identity is incomplete");
        var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(Path.Combine(directory, "device-key.pem")));
        var cert2 = X509Certificate2.CreateFromPem(
            File.ReadAllText(Path.Combine(directory, "cert2.pem")));
        var cert3 = X509Certificate2.CreateFromPem(
            File.ReadAllText(Path.Combine(directory, "cert3.pem")));
        return new XiaomiLyraAccount(directory, credentials, device, key, cert2, cert3);
    }

    internal void Validate()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var certificate in new[] { Cert2, Cert3 })
        {
            if (now < certificate.NotBefore.ToUniversalTime() ||
                now > certificate.NotAfter.ToUniversalTime())
                throw new InvalidDataException("Xiaomi device certificate has expired");
        }
        var subject = CommonName(Cert3);
        if (subject != XiaomiLyraAccountManager.DeviceSubject(
                Uid, DeviceId, DeviceType))
            throw new InvalidDataException("Xiaomi device certificate does not match this PC");
        VerifyCertificateSignature(Cert3, Cert2);
        using var certifiedKey = Cert3.GetECDsaPublicKey()
            ?? throw new InvalidDataException("Xiaomi device certificate has no EC key");
        var keyParameters = Key.ExportParameters(false);
        var certParameters = certifiedKey.ExportParameters(false);
        if (!keyParameters.Q.X!.SequenceEqual(certParameters.Q.X!) ||
            !keyParameters.Q.Y!.SequenceEqual(certParameters.Q.Y!))
            throw new InvalidDataException("Xiaomi device key does not match its certificate");
    }

    internal string ShortId =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DeviceId)))[..8];

    internal string FullId =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DeviceId)));

    internal string AccountId =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Uid)));

    internal X509Certificate2 ValidatePeerCertificate(
        X509Certificate2 peer, int expectedType, string? expectedShort = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (now < peer.NotBefore.ToUniversalTime() ||
            now > peer.NotAfter.ToUniversalTime())
            throw new InvalidDataException("Peer Xiaomi certificate has expired");
        VerifyCertificateSignature(peer, Cert2);
        var parts = CommonName(peer).Split('.');
        if (parts.Length is not (4 or 5) || parts[0] != "lyra" ||
            !int.TryParse(parts[3], out var peerType) || peerType != expectedType)
            throw new InvalidDataException("Peer Xiaomi device type does not match discovery");
        var expectedAccount = XiaomiLyraAccountManager.Base64Url(
            SHA256.HashData(Encoding.UTF8.GetBytes(parts[2] + Uid)));
        if (parts[1] != expectedAccount)
            throw new InvalidDataException("The Xiaomi phone is signed in to another account");
        if (parts.Length == 5 &&
            (!int.TryParse(parts[4], out var branch) || (branch & 1) != 0))
            throw new InvalidDataException("Unsupported Xiaomi IoT certificate");
        var hash = Convert.ToHexString(
            XiaomiLyraAccountManager.FromBase64Url(parts[2]));
        if (hash.Length < 8) throw new InvalidDataException("Peer Xiaomi ID is too short");
        var shortId = hash[..8];
        if (expectedShort is not null &&
            !shortId.Equals(expectedShort, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Peer Xiaomi certificate does not match discovery");
        return peer;
    }

    internal static string ShortIdForCertificate(X509Certificate2 certificate)
    {
        var parts = CommonName(certificate).Split('.');
        if (parts.Length is < 4 or > 5 || parts[0] != "lyra")
            throw new InvalidDataException("Xiaomi certificate has an invalid identity");
        var hash = Convert.ToHexString(
            XiaomiLyraAccountManager.FromBase64Url(parts[2]));
        if (hash.Length < 8) throw new InvalidDataException("Xiaomi certificate ID is too short");
        return hash[..8];
    }

    static string CommonName(X509Certificate2 certificate)
    {
        foreach (var rdn in certificate.SubjectName.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.GetSingleElementType().Value == "2.5.4.3" &&
                rdn.GetSingleElementValue() is { Length: > 0 } value)
                return value;
        }
        throw new InvalidDataException("Xiaomi certificate is missing its common name");
    }

    internal static void VerifyCertificateSignature(
        X509Certificate2 certificate, X509Certificate2 issuer)
    {
        var reader = new AsnReader(certificate.RawData, AsnEncodingRules.DER);
        var root = reader.ReadSequence();
        var tbs = root.ReadEncodedValue();
        var algorithm = root.ReadSequence();
        var oid = algorithm.ReadObjectIdentifier();
        var signature = root.ReadBitString(out var unused);
        if (unused != 0) throw new InvalidDataException("Invalid Xiaomi certificate signature");
        var valid = oid switch
        {
            "1.2.840.10045.4.3.2" => VerifyEcdsa(issuer, tbs.ToArray(), signature),
            "1.2.840.113549.1.1.11" => VerifyRsa(issuer, tbs.ToArray(), signature),
            _ => false,
        };
        if (!valid) throw new InvalidDataException("Invalid Xiaomi certificate signature");
    }

    static bool VerifyEcdsa(X509Certificate2 issuer, byte[] data, byte[] signature)
    {
        using var key = issuer.GetECDsaPublicKey();
        return key is not null && key.VerifyData(
            data, signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
    }

    static bool VerifyRsa(X509Certificate2 issuer, byte[] data, byte[] signature)
    {
        using var key = issuer.GetRSAPublicKey();
        return key is not null && key.VerifyData(
            data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }
}

internal sealed class XiaomiLyraCredentials
{
    public string Sid { get; set; } = "";
    public string UserId { get; set; } = "";
    public string CUserId { get; set; } = "";
    public string Security { get; set; } = "";
    public string ServiceToken { get; set; } = "";
}

internal sealed class XiaomiLyraDevice
{
    public string DeviceId { get; set; } = "";
    public int DeviceType { get; set; }
    public long CreatedEpoch { get; set; }
}

internal static class XiaomiLyraCrypto
{
    internal static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return nonce.Concat(ciphertext).Concat(tag).ToArray();
    }

    internal static byte[] Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 28)
            throw new InvalidDataException("Xiaomi encrypted packet is truncated");
        var nonce = packet[..12];
        var tagOffset = packet.Length - 16;
        var plaintext = new byte[tagOffset - 12];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, packet[12..tagOffset], packet[tagOffset..], plaintext);
        return plaintext;
    }

    internal static byte[] Hkdf(
        ReadOnlySpan<byte> shared, ReadOnlySpan<byte> info, ReadOnlySpan<byte> salt)
    {
        return HKDF.DeriveKey(
            HashAlgorithmName.SHA256, shared.ToArray(), 32, salt.ToArray(), info.ToArray());
    }
}

internal static class XiaomiLyraLog
{
    internal static Action<string>? Sink { get; set; }

    internal static void Write(string line)
    {
        Sink?.Invoke("xiaomi: " + line);
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "nekodrop");
            Directory.CreateDirectory(folder);
            File.AppendAllText(
                Path.Combine(folder, "xiaomi-lyra.log"),
                DateTimeOffset.Now.ToString("O") + " " + line + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
