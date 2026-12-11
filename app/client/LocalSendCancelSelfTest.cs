// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace NekoDrop;

internal static class LocalSendCancelSelfTest
{
    const string Api = "/api/localsend/v2/";
    const string Link = "https://example.invalid/link";
    const string Session = "session+id&1";
    const string Token = "file-token";
    const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    enum Scenario
    {
        LinkCancelAfterPeerUpdate, LinkDirect, LinkCancelBeforeSession, CancelError, CancelTimeout,
        LinkDeclined, LinkUploaded, FileCancel, FileLocked, LinkUploadRejected, FilePartiallyAccepted,
        HttpLink, HttpFile, LinkCancelAfterHttpFallback, FileAfterHttpsFallback,
        WrongCertificate, WrongCertificateAfterFallback
    }

    public static async Task<int> RunAsync()
    {
        var path = Path.GetTempFileName();
        try
        {
            Require(IncomingFileName.Sanitize(@"folder\nested/photo.jpg. ") == "photo.jpg", "Windows leaf or suffix was lost");
            Require(IncomingFileName.Sanitize("aux.txt") == "_aux.txt", "Windows device name was not replaced");
            Require(IncomingFileName.Sanitize("LPT².txt") == "_LPT².txt", "Windows superscript device name was not replaced");
            Require(IncomingFileName.Sanitize(" . ", "xiaomi-file") == "xiaomi-file", "Empty name lost the caller's fallback");
            Require(IncomingFileName.Sanitize("photo\u202Egpj.exe") == "photogpj.exe", "Bidi override kept in a name");
            const string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467.jpg";
            Require(IncomingFileName.Sanitize(family) == family, "Joined emoji was split");
            Require(IncomingFileName.Sanitize("a\uD800.txt").EndsWith(".txt", StringComparison.Ordinal), "Invalid Unicode name was refused");
            var longName = IncomingFileName.Sanitize(new string('a', 194) + "\U0001F431" + new string('b', 30) + ".txt");
            Require(longName == new string('a', 194) + ".txt", "Length limit split a Unicode character or lost the extension");
            Require(IncomingFileName.Sanitize("name." + new string('a', 300)).Length <= 200, "Long extension bypassed the length limit");

            var first = new LocalSendEngine.RxFile { Id = "first", Name = "one.txt", Size = 1 };
            var second = new LocalSendEngine.RxFile { Id = "second", Name = "two.txt", Size = 1 };
            Require(first.TryBeginUpload() && second.TryBeginUpload(), "Different files must be allowed to upload independently");
            Require(!first.TryBeginUpload(), "An active file must have only one writer");
            first.EndUpload();
            Require(first.TryBeginUpload(), "An unfinished file must be eligible again after cleanup");

            var scoped = new Uri("https://[fe80::1%5]:53317/api/localsend/v2/prepare-upload");
            Require(LocalSendEngine.GetReceiverBaseUrl(scoped) == "https://[fe80::1%5]:53317",
                "prepare-upload endpoint lost its IPv6 scope ID");
            using var receiverCert = MakeCertificate();
            using var localCert = MakeCertificate();
            var pin = receiverCert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
            Require(LocalSendEngine.MatchesPeerCertificate(pin, receiverCert), "the advertised TLS certificate must match");
            Require(!LocalSendEngine.MatchesPeerCertificate(pin, localCert), "a different TLS certificate must never match");
            Require(!LocalSendEngine.MatchesPeerCertificate(pin, null), "a certificate is required");
            Console.WriteLine("PASS LocalSend scoped IPv6 endpoint");
            Require(LocalSendEngine.Announces(new JsonObject { ["announcement"] = true }), "legacy announcement flag");
            Require(!LocalSendEngine.Announces(new JsonObject { ["announce"] = false }), "register message is not an announcement");
            await CheckSaveFolderRecoveryAsync();
            Console.WriteLine("PASS LocalSend save folder recovery and same-name directory");

            await File.WriteAllTextAsync(path, "fixture file");
            foreach (var scenario in Enum.GetValues<Scenario>())
            {
                await CheckAsync(scenario, path, receiverCert, localCert, pin);
                Console.WriteLine($"PASS LocalSend {scenario}");
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".second");
        }
    }

    static async Task CheckSaveFolderRecoveryAsync()
    {
        var dir = Directory.CreateTempSubdirectory("nekodrop-ls-save-");
        try
        {
            var blocked = Path.Combine(dir.FullName, "existing.txt");
            File.WriteAllText(blocked, "keep");
            Directory.CreateDirectory(Path.Combine(dir.FullName, "report.txt"));
            Directory.CreateDirectory(Path.Combine(dir.FullName, "report (1).txt"));
            using var engine = new LocalSendEngine();
            var failures = 0;
            engine.Event += e =>
            {
                if ((string?)e["event"] == "asked") engine.Answer((string)e["id"]!, true);
                if ((string?)e["event"] == "lost") failures++;
            };
            var reqType = typeof(LocalSendEngine).GetNestedType("HttpReq", BindingFlags.NonPublic)!;
            var prepare = typeof(LocalSendEngine).GetMethod("PrepareUploadAsync", PrivateInstance)!;
            async Task<int> ReceiveEmptyFile(string folder)
            {
                engine.Apply(new Settings { SaveFolder = folder, Discoverable = true, LocalSendOn = false });
                using var body = new MemoryStream(Encoding.UTF8.GetBytes(
                    """{"files":{"fixture":{"fileName":"report.txt","size":0}}}"""));
                var req = Activator.CreateInstance(reqType)!;
                reqType.GetField("Body")!.SetValue(req, body);
                var upload = (Task<(int Status, JsonNode? Data)>)prepare.Invoke(
                    engine, [req, IPAddress.Loopback, CancellationToken.None])!;
                return (await upload).Status;
            }

            Require(await ReceiveEmptyFile(Path.Combine(blocked, "downloads")) == 500 && failures == 1,
                "An unavailable folder must fail the receive once");
            var saved = Path.Combine(dir.FullName, "report (2).txt");
            Require(await ReceiveEmptyFile(dir.FullName) == 204 && File.Exists(saved) && new FileInfo(saved).Length == 0,
                "Retry must succeed immediately and skip both same-name directories");
            Require(File.ReadAllText(blocked) == "keep", "The existing file was changed");
        }
        finally { dir.Delete(recursive: true); }
    }

    static async Task CheckAsync(Scenario scenario, string path, X509Certificate2 receiverCert,
                                 X509Certificate2 localCert, string fingerprint)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var engine = new LocalSendEngine();
        // Seed the running state without starting multicast or the app's LAN listener.
        typeof(LocalSendEngine).GetField("_running", PrivateInstance)!.SetValue(engine, true);
        typeof(LocalSendEngine).GetField("_cert", PrivateInstance)!.SetValue(engine, localCert);
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var announcedHttp = scenario is Scenario.HttpLink or Scenario.HttpFile or Scenario.FileAfterHttpsFallback or Scenario.WrongCertificateAfterFallback;
        if (scenario is Scenario.HttpLink or Scenario.HttpFile) fingerprint = "unencrypted-fixture";
        Remember(engine, port, fingerprint, announcedHttp ? "http" : "https");
        var certificate = scenario is Scenario.HttpLink or Scenario.HttpFile or Scenario.LinkCancelAfterHttpFallback
            ? null : receiverCert;

        var terminal = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string id = "fixture-send";
        engine.Event += e =>
        {
            if ((string?)e["id"] == id && (string?)e["state"] is "failed" or "sent" or "declined")
                terminal.TrySetResult(e);
        };

        var sendsFile = scenario is Scenario.FileCancel or Scenario.FileLocked or Scenario.FilePartiallyAccepted
            or Scenario.HttpFile or Scenario.FileAfterHttpsFallback;
        var otherFile = scenario == Scenario.FilePartiallyAccepted ? path + ".second" : null;
        if (otherFile is not null) await File.WriteAllTextAsync(otherFile, "accepted file", ct);
        if (sendsFile)
            engine.SendFiles(id, LocalSendEngine.PeerPrefix + fingerprint, otherFile is null ? [path] : [path, otherFile]);
        else
            engine.SendUrls(id, LocalSendEngine.PeerPrefix + fingerprint, [Link]);

        if (scenario is Scenario.LinkCancelAfterHttpFallback or Scenario.FileAfterHttpsFallback or Scenario.WrongCertificateAfterFallback)
        {
            using var first = await server.AcceptTcpClientAsync(ct);
            var firstByte = new byte[1];
            await first.GetStream().ReadExactlyAsync(firstByte, ct);
            Require(firstByte[0] == (announcedHttp ? (byte)'P' : 0x16), "prepare did not start with the announced scheme");
        }

        if (scenario is Scenario.WrongCertificate or Scenario.WrongCertificateAfterFallback)
        {
            using var wrongPeer = await server.AcceptTcpClientAsync(ct);
            using var tls = new SslStream(wrongPeer.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = localCert }, ct);
                var request = new byte[1];
                Require(await tls.ReadAsync(request, ct) == 0, "prepare reached a receiver with the wrong certificate");
            }
            catch (Exception e) when (e is AuthenticationException or IOException) { }
            var failed = await terminal.Task.WaitAsync(ct);
            Require((string?)failed["state"] == "failed" && (string?)failed["reason"] == L.T("ls.err.identity"),
                $"expected certificate rejection, got {failed}");
            Require(!server.Pending(), "a rejected certificate must not trigger another connection");
            return;
        }

        var prepare = await ReadAsync(server, certificate, ct);
        using var prepareConnection = prepare.Connection;
        Require(prepare.Target == Api + "prepare-upload", $"unexpected first request {prepare.Target}");
        var advertised = (JsonObject)JsonNode.Parse(prepare.Body)!["files"]!;
        var file = otherFile is null ? advertised.Single() : advertised.Last();
        if (otherFile is not null) Require(advertised.Count == 2, "both selected files should be advertised");
        if (!sendsFile)
            Require((string?)file.Value?["preview"] == Link, "prepare-upload did not contain the URL preview");

        var expectedState = "failed";
        var expectedReason = "cancelled";
        switch (scenario)
        {
            case Scenario.LinkDirect:
            case Scenario.HttpLink:
                await ReplyAsync(prepareConnection, 204, ct);
                expectedState = "sent";
                break;
            case Scenario.LinkDeclined:
                await ReplyAsync(prepareConnection, 403, ct);
                expectedState = "declined";
                break;
            case Scenario.LinkCancelBeforeSession:
                engine.Cancel(id);
                break;
            default:
            {
                using var fileLock = scenario == Scenario.FileLocked
                    ? File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    : null;
                var answer = new JsonObject { ["sessionId"] = Session, ["files"] = new JsonObject { [file.Key] = Token } };
                await ReplyAsync(prepareConnection, 200, ct, answer.ToJsonString());
                var sessionQuery = $"?sessionId={Uri.EscapeDataString(Session)}";
                if (scenario != Scenario.FileLocked)
                {
                    var upload = await ReadAsync(server, certificate, ct);
                    using var uploadConnection = upload.Connection;
                    Require(upload.Target == $"{Api}upload{sessionQuery}&fileId={file.Key}&token={Token}", "wrong upload session, file ID, or token");
                    Require(upload.Body == (otherFile is not null ? "accepted file" : sendsFile ? "fixture file" : Link), "wrong upload body");
                    if (scenario is Scenario.LinkUploaded or Scenario.FilePartiallyAccepted or Scenario.HttpFile or Scenario.FileAfterHttpsFallback)
                    {
                        await ReplyAsync(uploadConnection, 200, ct);
                        expectedState = "sent";
                        break;
                    }
                    if (scenario == Scenario.LinkUploadRejected)
                    {
                        await ReplyAsync(uploadConnection, 422, ct);
                        expectedReason = "upload link: HTTP 422";
                    }
                    else
                    {
                        // Keep the upload connection open while testing explicit cancellation.
                        await CheckCancelAsync(uploadConnection);
                        break;
                    }
                }
                else expectedReason = L.T("ls.err.unreachable");
                await CheckCancelAsync(null);
                break;

                async Task CheckCancelAsync(Stream? uploadInProgress)
                {
                    using var newEndpoint = new TcpListener(IPAddress.Loopback, 0);
                    if (scenario == Scenario.LinkCancelAfterPeerUpdate)
                    {
                        newEndpoint.Start();
                        Remember(engine, ((IPEndPoint)newEndpoint.LocalEndpoint).Port, fingerprint);
                    }
                    var waited = Stopwatch.StartNew();
                    if (uploadInProgress is not null) engine.Cancel(id);
                    var incoming = ReadAsync(server, certificate, ct);
                    if (await Task.WhenAny(incoming, terminal.Task) == terminal.Task)
                    {
                        timeout.Cancel();
                        try { (await incoming).Connection.Dispose(); } catch (OperationCanceledException) { }
                        throw new InvalidOperationException($"{scenario}: send ended before the receiver got /cancel");
                    }
                    var cancel = await incoming;
                    using var cancelConnection = cancel.Connection;
                    Require(cancel.Target == Api + "cancel" + sessionQuery, "cancel did not carry the upload session ID");
                    if (scenario == Scenario.CancelTimeout)
                    {
                        await terminal.Task.WaitAsync(ct);
                        Require(waited.Elapsed >= TimeSpan.FromSeconds(2), $"cancel ended after {waited.Elapsed} without waiting for its independent timeout");
                    }
                    else
                        await ReplyAsync(cancelConnection, scenario is Scenario.CancelError or Scenario.LinkUploadRejected ? 500 : 200, ct);

                    if (scenario == Scenario.LinkCancelAfterPeerUpdate)
                        Require(!newEndpoint.Pending(), "cancel also contacted the newly announced endpoint");
                }
            }
        }

        var result = await terminal.Task.WaitAsync(ct);
        Require((string?)result["state"] == expectedState, $"{scenario}: unexpected terminal event {result}");
        if (expectedState == "failed")
            Require((string?)result["reason"] == expectedReason, $"{scenario}: original result was replaced");
        if (otherFile is not null)
        {
            Require((bool?)result["allFilesSent"] == false && result["sentItems"] is JsonArray { Count: 1 } items &&
                (int?)items[0] == 1, "the send result must identify the only accepted item");
            Require((double?)result["done"] == "accepted file"u8.Length && (double?)result["total"] == "accepted file"u8.Length,
                "skipped files must not count as uploaded bytes");
        }
        Require(!server.Pending(), $"{scenario}: unexpected extra request");
    }

    static X509Certificate2 MakeCertificate()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=LocalSend test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Schannel requires a key backed by a Windows key container.
        return new X509Certificate2(certificate.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.UserKeySet);
    }

    static void Remember(LocalSendEngine engine, int port, string fingerprint, string protocol = "https")
    {
        var info = new JsonObject { ["fingerprint"] = fingerprint, ["port"] = port, ["protocol"] = protocol };
        typeof(LocalSendEngine).GetMethod("Remember", PrivateInstance)!.Invoke(engine, [info, IPAddress.Loopback]);
    }

    static async Task<(Stream Connection, string Target, string Body)> ReadAsync(
        TcpListener server, X509Certificate2? certificate, CancellationToken ct)
    {
        var connection = await server.AcceptTcpClientAsync(ct);
        Stream stream = connection.GetStream();
        try
        {
            if (certificate is not null)
            {
                var tls = new SslStream(stream);
                stream = tls;
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
            }
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var request = (await reader.ReadLineAsync(ct))?.Split(' ');
            Require(request is ["POST", _, "HTTP/1.1"], "expected an HTTP/1.1 POST");
            var length = 0;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(header["Content-Length:".Length..]);
            var body = new char[length];
            if (length > 0)
                Require(await reader.ReadBlockAsync(body, ct) == length, "incomplete fixture request");
            return (stream, request![1], new string(body));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    static Task ReplyAsync(Stream connection, int status, CancellationToken ct, string body = "") =>
        connection.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} Fixture\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), ct).AsTask();

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
