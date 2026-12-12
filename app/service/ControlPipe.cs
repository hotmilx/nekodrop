// SPDX-License-Identifier: GPL-2.0-only
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using NekoDrop.Contracts;

namespace NekoDrop.Service;

/// <summary>
/// \\.\pipe\nekodrop: one JSON object a line in each direction. Commands:
/// {"do":"status"}, {"do":"mode","mode":"concurrent|ondemand|off"},
/// {"do":"wake"}, {"do":"touch"}, {"do":"stop"}. Events: "state", "log".
/// The desktop app sends "client-open" on connect and "client-quit" on explicit Quit.
/// Interactive users and SYSTEM may connect; nothing from the network can.
/// </summary>
public sealed class ControlPipe(Supervisor sup)
{
    const string Name = ServiceProtocol.ControlPipeName;
    readonly List<PipeClient> _clients = [];
    readonly HashSet<PipeClient> _logClients = [];

    sealed class PipeClient
    {
        readonly StreamWriter _writer;
        readonly Channel<string> _outgoing = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        readonly Task _pump;

        public PipeClient(NamedPipeServerStream pipe, CancellationToken ct)
        {
            _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            _pump = Task.Run(() => WriteLoopAsync(ct));
        }

        public void Enqueue(string json) => _outgoing.Writer.TryWrite(json);
        public void Enqueue(JsonObject o) => Enqueue(o.ToJsonString());

        public async Task CompleteAsync()
        {
            _outgoing.Writer.TryComplete();
            try { await _pump.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
        }

        async Task WriteLoopAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var json in _outgoing.Reader.ReadAllAsync(ct))
                {
                    // The deadline covers the write too: a client that stops reading
                    // has its pipe closed instead of wedging broadcasts.
                    using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    writeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await _writer.WriteLineAsync(json.AsMemory(), writeTimeout.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { _writer.BaseStream.Dispose(); } catch (Exception) { }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    public async Task Run(CancellationToken ct)
    {
        Action<JsonObject> onChanged = o => Broadcast(o, logsOnly: false);
        Action<string> onLog = BroadcastLog;
        sup.Changed += onChanged;
        sup.Log += onLog;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var server = Create();
                try { await server.WaitForConnectionAsync(ct); }
                catch (OperationCanceledException) { server.Dispose(); break; }
                _ = Task.Run(() => ServeAndRelease(server, ct), ct);
            }
        }
        finally
        {
            sup.Changed -= onChanged;
            sup.Log -= onLog;
        }
    }

    async Task ServeAndRelease(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try { await Serve(pipe, ct); }
        finally { sup.SetPanelVisible(pipe, false); }
    }

    static NamedPipeServerStream Create()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
    }

    async Task Serve(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var ownedPipe = pipe;
        var reader = new StreamReader(pipe, Encoding.UTF8);
        var client = new PipeClient(pipe, ct);
        lock (_clients) _clients.Add(client);
        try
        {
            client.Enqueue(sup.Snapshot());
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                JsonObject? cmd;
                try { cmd = JsonNode.Parse(line) as JsonObject; }
                catch (System.Text.Json.JsonException) { continue; }
                switch ((string?)cmd?["do"])
                {
                    case "status": client.Enqueue(sup.Snapshot()); break;
                    case "client-open":
                        lock (_clients) _logClients.Add(client);
                        sup.ClientOpened();
                        break;
                    case "client-quit":
                        sup.ClientQuit();
                        client.Enqueue(new JsonObject { ["event"] = "client-quit" });
                        break;
                    case "wake": sup.Wake(retry: (bool?)cmd?["retry"] == true, fromBle: (bool?)cmd?["fromBle"] == true); break;
                    case "panel-visible": sup.SetPanelVisible(pipe, (bool?)cmd?["on"] == true); break;
                    case "touch": sup.Touch(); break;
                    case "transfer-done": sup.TransferDone(); break;
                    case "stop": _ = Task.Run(() => sup.Stop("asked by the client", giveBack: true)); break;
                    case "mode":
                        if (Enum.TryParse<NetMode>((string?)cmd?["mode"], true, out var m)) sup.SetMode(m);
                        break;
                    case "fast-unlock": sup.SetFastUnlock((bool?)cmd?["on"] ?? false); break;
                    case "coex-plan": sup.SetCoexPlan((bool?)cmd?["on"] ?? false); break;
                    case "pin-channel": sup.SetPinChannel((int?)cmd?["channel"] ?? 0); break;
                    case "high-throughput": sup.SetHighThroughput((bool?)cmd?["on"] ?? false); break;
                    case "data-plane-accel": sup.SetDataPlaneAccel((bool?)cmd?["on"] ?? false); break;
                    case "station-wifi6": sup.SetStationWifi6((bool?)cmd?["on"] ?? false); break;
                    case "keep-windows-mac": sup.SetKeepWindowsMac((bool?)cmd?["on"] ?? true); break;
                    case "quick-release-ondemand": sup.SetQuickReleaseOnDemand((bool?)cmd?["on"] ?? false); break;
                    case "idle-seconds":
                        if ((int?)cmd?["seconds"] is { } secs) sup.SetIdleSeconds(secs);
                        break;
                    case "cards":
                    {
                        // For the manual choice: the PCI network controllers and the models a card can be run as.
                        var candidates = new JsonArray();
                        foreach (var c in Card.Candidates())
                            candidates.Add(new JsonObject { ["hw"] = c.HardwareId, ["name"] = c.Name, ["recognized"] = c.Recognized });
                        var models = new JsonArray();
                        foreach (var model in CardCatalog.ManualModels)
                            models.Add(new JsonObject { ["key"] = model.Key, ["name"] = model.Name, ["vendor"] = model.VendorId });
                        client.Enqueue(new JsonObject { ["event"] = "cards", ["candidates"] = candidates, ["models"] = models });
                        break;
                    }
                    case "card-manual":
                    {
                        var why = sup.SetManualCard((string?)cmd?["hw"] ?? "", (string?)cmd?["model"] ?? "");
                        client.Enqueue(new JsonObject { ["event"] = "card-manual", ["error"] = why });
                        break;
                    }
                    case "wifi-scan": sup.WifiScan((string?)cmd?["ssid"]); break;
                    case "wifi-connect":
                    {
                        var why = sup.WifiConnect((string?)cmd?["ssid"] ?? "", (string?)cmd?["password"],
                                                  (bool?)cmd?["auto"], (bool?)cmd?["hidden"] ?? false);
                        client.Enqueue(new JsonObject { ["event"] = "wifi-connect", ["ssid"] = (string?)cmd?["ssid"], ["error"] = why });
                        break;
                    }
                    case "wifi-disconnect": sup.WifiDisconnect(); break;
                    case "wifi-forget": sup.WifiForget((string?)cmd?["ssid"] ?? ""); break;
                    case "wifi-auto": sup.WifiAuto((string?)cmd?["ssid"] ?? "", (bool?)cmd?["on"] ?? true); break;
                }
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_clients)
            {
                _clients.Remove(client);
                _logClients.Remove(client);
            }
            await client.CompleteAsync();
        }
    }

    void BroadcastLog(string line)
    {
        PipeClient[] targets;
        lock (_clients)
        {
            if (_logClients.Count == 0) return;
            targets = [.. _logClients];
        }
        var json = new JsonObject { ["event"] = "log", ["line"] = line }.ToJsonString();
        foreach (var c in targets) c.Enqueue(json);
    }

    void Broadcast(JsonObject o, bool logsOnly = false)
    {
        PipeClient[] all;
        lock (_clients)
        {
            var src = logsOnly ? (ICollection<PipeClient>)_logClients : _clients;
            if (src.Count == 0) return;
            all = [.. src];
        }
        var json = o.ToJsonString();
        foreach (var c in all) c.Enqueue(json);
    }
}
