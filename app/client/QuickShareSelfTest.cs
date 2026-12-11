// SPDX-License-Identifier: GPL-2.0-only
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace NekoDrop;

internal static class QuickShareSelfTest
{
    internal static int RunFixtureWorker()
    {
        Console.WriteLine("{\"event\":\"fixture-ready\"}");
        Console.Out.Flush();
        while (Console.ReadLine() is { } line)
        {
            using var command = JsonDocument.Parse(line);
            switch (command.RootElement.GetProperty("do").GetString())
            {
                case "cancel": return 17;
                case "quit": return 0;
            }
        }
        return 0;
    }

    internal static int Run()
    {
        try
        {
            RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("FAIL " + e);
            return 1;
        }
    }

    static void Check(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException(what);
    }

    static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;

        byte[] androidAdvertisement = Convert.FromHexString(
            "48FC9F5E0000002923FC9F5E5156503018020000000000000000000000000000000006E79AAEE7828E60B4A2047F4D00001234");
        Check(QuickShareBluetooth.TryParseMediumAdvertisement(androidAdvertisement, out var androidPeer, out var parseReason),
            $"named Android extended advertisement: {parseReason}");
        Check(androidPeer == new QuickShareBluetooth.BlePeer("51565030", "皮炎", 1, "60:B4:A2:04:7F:4D") &&
            QuickShareBluetooth.IsPublicRfcommPeer(androidPeer), "named Android endpoint and address");
        androidAdvertisement[17] |= 0x10;
        Check(QuickShareBluetooth.TryParseMediumAdvertisement(androidAdvertisement, out var privatePeer, out _) &&
            !QuickShareBluetooth.IsPublicRfcommPeer(privatePeer), "non-Everyone packet stays off the peer list");
        Check(!QuickShareBluetooth.TryParseMediumAdvertisement(androidAdvertisement.AsSpan(0, 19), out _, out parseReason) &&
            parseReason.Contains("length", StringComparison.Ordinal), "truncated extended advertisement reports a cause");

        byte[] localExtended = QuickShareBluetooth.BuildMediumAdvertisement("PC01"u8.ToArray(), "LAPTOP-JRFSINIH", 0x94BB43D275B9);
        Check(localExtended.AsSpan(0, 4).SequenceEqual(Convert.FromHexString("48FC9F5E")) &&
            QuickShareBluetooth.TryParseMediumAdvertisement(localExtended, out var localPeer, out _) &&
            localPeer.BtMac == "94:BB:43:D2:75:B9" && localPeer.Name == "LAPTOP-JRFSINIH", "outbound advertisement and Classic MAC");
        var gattHeader = QuickShareBluetooth.BuildAdvertisementHeader(localExtended, true);
        Check(gattHeader[0] == 0x51 &&
            QuickShareBluetooth.TryParseAdvertisementHeader(gattHeader, out int slots, out _, out bool peerExtAdv) &&
            slots == 1 && peerExtAdv &&
            !QuickShareBluetooth.ShouldFetchGattSlots(true, peerExtAdv) &&
            QuickShareBluetooth.ShouldFetchGattSlots(false, peerExtAdv) &&
            QuickShareBluetooth.ShouldFetchGattSlots(true, false),
            "connectable GATT header signals extended advertisement and skips active GATT connect when supported");
        var legacyHeader = QuickShareBluetooth.BuildAdvertisementHeader(localExtended, false);
        Check(legacyHeader[0] == 0x41 &&
            QuickShareBluetooth.TryParseAdvertisementHeader(legacyHeader, out int legacySlots, out _, out bool legacyExtAdv) &&
            legacySlots == 1 && !legacyExtAdv, "legacy GATT header keeps active GATT fallback");
        Check(QuickShareBluetooth.FastInitServiceData.AsSpan().SequenceEqual(new byte[] { 0xFC, 0x12, 0x8E, 0x04, 0x42 }),
            "Fast Initiation uses kSilent (0x04) metadata");
        byte[] fastExtendedAdv = Convert.FromHexString(
            "4A17234E564C4F111200000000000000000000000000000000ABCD020411223344");
        Check(QuickShareBluetooth.TryParseMediumAdvertisement(fastExtendedAdv, out var fastPeer, out var fastReason) &&
            fastPeer.EndpointIdHex == "4E564C4F" && !QuickShareBluetooth.IsPublicRfcommPeer(fastPeer),
            $"fast extended advertisement >28B parses without header fallback: {fastReason}");
        Console.WriteLine("PASS Nearby BLE advertisement parsing, passive extended scan, and FastInit kSilent");

        {
            var btLogs = new ConcurrentQueue<string>();
            using var winrtListener = new Windows.Networking.Sockets.StreamSocketListener();
            Windows.Networking.Sockets.StreamSocket? acceptedWinrt = null;
            var acceptedSignal = new SemaphoreSlim(0, 1);
            winrtListener.ConnectionReceived += (_, args) =>
            {
                acceptedWinrt = args.Socket;
                acceptedSignal.Release();
            };
            await winrtListener.BindEndpointAsync(new Windows.Networking.HostName("127.0.0.1"), "");
            string winrtPort = winrtListener.Information.LocalPort;

            using var dialAborted = new SemaphoreSlim(0, 1);
            int dialCall = 0;
            using var btProxy = new QuickShareBluetooth(_ => { }, () => { }, btLogs.Enqueue, async (addr, dialCt) =>
            {
                Check(addr == 0x60B4A2047F4DUL, "outbound RFCOMM proxy parsed target MAC");
                if (Interlocked.Increment(ref dialCall) == 1)
                {
                    await Task.Delay(80, dialCt);
                    var sock = new Windows.Networking.Sockets.StreamSocket();
                    await sock.ConnectAsync(new Windows.Networking.HostName("127.0.0.1"), winrtPort).AsTask(dialCt);
                    return (sock.InputStream, sock.OutputStream, sock);
                }
                try { await Task.Delay(Timeout.InfiniteTimeSpan, dialCt); }
                finally { dialAborted.Release(); }
                throw new OperationCanceledException(dialCt);
            });

            using (var unauth = new TcpClient())
            {
                await unauth.ConnectAsync(IPAddress.Loopback, btProxy.ProxyPort, ct);
                var stream = unauth.GetStream();
                await stream.WriteAsync("CONNECT 60:B4:A2:04:7F:4D\n"u8.ToArray(), ct);
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 64, leaveOpen: true);
                Check(await reader.ReadLineAsync(ct) == "ERR unauthorized", "outbound RFCOMM proxy rejected missing token");
            }
            using (var badTok = new TcpClient())
            {
                await badTok.ConnectAsync(IPAddress.Loopback, btProxy.ProxyPort, ct);
                var stream = badTok.GetStream();
                await stream.WriteAsync("CONNECT 60:B4:A2:04:7F:4D wrong-token\n"u8.ToArray(), ct);
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 64, leaveOpen: true);
                Check(await reader.ReadLineAsync(ct) == "ERR unauthorized", "outbound RFCOMM proxy rejected wrong token");
            }
            Check(Volatile.Read(ref dialCall) == 0, "unauthorized RFCOMM proxy clients never triggered a Bluetooth dial");

            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, btProxy.ProxyPort, ct);
                var stream = client.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 60:B4:A2:04:7F:4D {btProxy.ProxyToken}\n"), ct);
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 64, leaveOpen: true);
                Check(await reader.ReadLineAsync(ct) == "OK", "outbound RFCOMM proxy returned OK");
                await acceptedSignal.WaitAsync(ct);
                using var remote = acceptedWinrt!;

                var txPayload = "hello-rfcomm-outbound"u8.ToArray();
                await stream.WriteAsync(txPayload, ct);
                var rxBuf = new byte[txPayload.Length];
                var rxIBuf = await remote.InputStream.ReadAsync(
                    new Windows.Storage.Streams.Buffer((uint)rxBuf.Length),
                    (uint)rxBuf.Length,
                    Windows.Storage.Streams.InputStreamOptions.None).AsTask(ct);
                Windows.Storage.Streams.DataReader.FromBuffer(rxIBuf).ReadBytes(rxBuf);
                Check(rxBuf.AsSpan().SequenceEqual(txPayload), "outbound RFCOMM proxy forwarded client->BT bytes");

                var replyPayload = "ack-from-phone"u8.ToArray();
                var writer = new Windows.Storage.Streams.DataWriter(remote.OutputStream);
                writer.WriteBytes(replyPayload);
                await writer.StoreAsync().AsTask(ct);
                await writer.FlushAsync().AsTask(ct);
                writer.DetachStream();
                remote.Dispose();

                var replyBuf = new byte[replyPayload.Length];
                await stream.ReadExactlyAsync(replyBuf, ct);
                Check(replyBuf.AsSpan().SequenceEqual(replyPayload), "outbound RFCOMM proxy forwarded BT->client bytes");
                Check(await stream.ReadAsync(new byte[1], ct) == 0, "outbound RFCOMM proxy sent clean EOF");
            }
            Check(btLogs.All(l => !l.Contains("InvalidOperationException", StringComparison.Ordinal)),
                "outbound RFCOMM proxy logged no InvalidOperationException");

            using (var abortedClient = new TcpClient())
            {
                await abortedClient.ConnectAsync(IPAddress.Loopback, btProxy.ProxyPort, ct);
                await abortedClient.GetStream().WriteAsync(
                    Encoding.ASCII.GetBytes($"CONNECT 60:B4:A2:04:7F:4D {btProxy.ProxyToken}\n"), ct);
            }
            await dialAborted.WaitAsync(ct);
            Console.WriteLine("PASS outbound RFCOMM proxy bidirectional pump and client-abort cancellation");
        }

        async Task WaitUntilAsync(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(20, ct);
        }

        string[] addresses = ["192.0.2.11"];
        int attempts = 0, readyCount = 0;
        var launches = new ConcurrentQueue<string?>();
        var logs = new ConcurrentQueue<string>();
        using (var engine = new QuickShareEngine(() => Volatile.Read(ref addresses), start =>
        {
            var arguments = start.ArgumentList.ToList();
            Check(!arguments.Contains("--hotspot-proxy"), "stage 1 does not pass --hotspot-proxy");
            Check(!string.IsNullOrEmpty(start.Environment["NEKODROP_QUICKSHARE_BT_TOKEN"]),
                "worker launch passes BT proxy session token via environment");
            int addressArg = arguments.IndexOf("--address");
            launches.Enqueue(addressArg < 0 ? null : arguments[addressArg + 1]);
            if (Interlocked.Increment(ref attempts) == 3) throw new IOException("fixture launch failure");
            start.FileName = Environment.ProcessPath!;
            start.ArgumentList.Clear();
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(QuickShareSelfTest).Assembly.Location);
            start.ArgumentList.Add("--quickshare-fixture-worker");
            return Process.Start(start);
        }))
        {
            engine.Event += e =>
            {
                if ((string?)e["event"] == "fixture-ready") Interlocked.Increment(ref readyCount);
            };
            engine.Log += logs.Enqueue;

            var settings = new Settings { QuickShareOn = false, DeviceName = "fixture", SaveFolder = Path.GetTempPath() };
            engine.Apply(settings);
            Check(!engine.HasBluetoothForTest && Volatile.Read(ref attempts) == 0,
                "disabled Quick Share starts neither Bluetooth proxy nor worker");

            settings.QuickShareOn = true;
            engine.Apply(settings);
            await WaitUntilAsync(() => Volatile.Read(ref readyCount) == 1);
            Check(engine.HasBluetoothForTest, "enabled Quick Share lazily starts Bluetooth proxy");

            for (int n = 0; n < 12; n++)
            {
                Volatile.Write(ref addresses, n % 2 == 0 ? ["192.0.2.13"] : []);
                engine.RefreshNetwork();
            }
            await WaitUntilAsync(() => Volatile.Read(ref readyCount) == 2);
            Check(launches.ToArray() is ["192.0.2.11", null],
                "network changes coalesce into one zero-LAN worker rebind");

            engine.Cancel("fixture-crash");
            await WaitUntilAsync(() => logs.Any(line => line.Contains("code 17", StringComparison.Ordinal)));
            Volatile.Write(ref addresses, ["192.0.2.15"]);
            engine.RefreshNetwork();
            await WaitUntilAsync(() => Volatile.Read(ref readyCount) == 3);
            Check(launches.ToArray() is [_, _, "192.0.2.15", "192.0.2.15"] &&
                logs.Any(line => line.Contains("fixture launch failure", StringComparison.Ordinal)) &&
                logs.Any(line => line.Contains("retry in 2s", StringComparison.Ordinal)), "crash and failed start recover using latest addresses");

            using var lookStop = new CancellationTokenSource();
            var lookLoop = Task.Run(async () =>
            {
                bool on = false;
                while (!lookStop.IsCancellationRequested)
                {
                    engine.Look(on = !on);
                    await Task.Delay(5, lookStop.Token);
                }
            });
            try
            {
                for (int round = 0; round < 4; round++)
                {
                    int targetReady = Volatile.Read(ref readyCount) + 1;
                    Volatile.Write(ref addresses, [$"192.0.2.{20 + round}"]);
                    engine.RefreshNetwork();
                    await WaitUntilAsync(() => Volatile.Read(ref readyCount) >= targetReady);
                }
            }
            finally
            {
                lookStop.Cancel();
                try { await lookLoop; } catch (OperationCanceledException) { }
            }

            engine.Cancel("fixture-crash");
            await WaitUntilAsync(() => logs.Any(line => line.Contains("retry in 4s", StringComparison.Ordinal)));
            settings.QuickShareOn = false;
            engine.Apply(settings);
            engine.RefreshNetwork();
            await WaitUntilAsync(() => !engine.HasBluetoothForTest);
            await Task.Delay(4200, ct);
            Check(Volatile.Read(ref attempts) == 8, "disabling Quick Share cancels pending recovery");
        }
        Console.WriteLine("PASS lazy Bluetooth startup, worker rebind to zero LAN, crash and launch retry, disable");
    }
}
