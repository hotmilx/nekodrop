// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json.Nodes;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace NekoDrop;

/// <summary>
/// Bluetooth connections for one running third-party module (permission "bluetooth"),
/// the kinds nekodrop's own protocols use: a GATT client and server, and RFCOMM both
/// ways. The module names connections and servers by number; bytes travel as hex.
/// Everything closes with the module's process. Scans and advertisements are in
/// <see cref="ModuleBluetooth"/>.
/// </summary>
/// <param name="pending">Bytes the module has not read yet: RFCOMM waits for a slow one.</param>
internal sealed class ModuleLinks(Action<JsonObject> post, Func<long> pending, Action<string> log) : IDisposable
{
    const int MaxConnections = 16, MaxServers = 8, MaxCharacteristics = 32, MaxValue = 512, MaxChunk = 65536;
    /// <summary>
    /// Apple's notification service: a paired iPhone hands every notification on it, sign-in codes
    /// included, to any program that connects. Not what "connect to nearby devices" says.
    /// </summary>
    static readonly Guid AppleNotifications = Guid.Parse("7905f431-b5ce-4e99-a40f-4b1e122d00d0");
    const long MaxQueued = 4 << 20, SlowModule = 1 << 20;
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30), CallTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Something numbered that closes once. Its work runs in the order it was asked for.</summary>
    abstract class Link : IDisposable
    {
        readonly object _gate = new();
        Task _tail = Task.CompletedTask;
        int _closed;
        public bool Closed => Volatile.Read(ref _closed) != 0;

        public Task<T> InOrder<T>(Func<Task<T>> work)
        {
            lock (_gate)
            {
                var next = _tail.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
                _tail = next.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return next;
            }
        }

        public void Dispose() { if (Interlocked.Exchange(ref _closed, 1) == 0) Close(); }
        protected abstract void Close();
        protected static void Quietly(Action close) { try { close(); } catch (Exception) { /* gone with the device or the adapter */ } }
    }

    sealed class GattLink : Link
    {
        public BluetoothLEDevice? Device;
        public GattSession? Session;
        public readonly List<GattDeviceService> Services = [];
        public readonly Dictionary<int, GattCharacteristic> Characteristics = [];
        protected override void Close()
        {
            foreach (var s in Services) Quietly(s.Dispose);
            if (Session is { } session) Quietly(session.Dispose);
            if (Device is { } device) Quietly(device.Dispose);
        }
    }

    sealed class RfcommLink : Link
    {
        public required StreamSocket Socket;
        public long Queued;
        /// <summary>Set once the module knows the number: data must not come before it.</summary>
        public readonly TaskCompletionSource Known = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override void Close() => Quietly(Socket.Dispose);
    }

    abstract class Server : Link { public abstract void Advertise(bool on); }

    sealed class GattServer : Server
    {
        public required GattServiceProvider Provider;
        public required GattServiceProviderAdvertisingParameters Parameters;
        public int Restarts;
        public readonly Dictionary<Guid, (GattLocalCharacteristic Characteristic, byte[] Value)> Characteristics = [];
        public override void Advertise(bool on) { if (on) Provider.StartAdvertising(Parameters); else Provider.StopAdvertising(); }
        protected override void Close() => Quietly(Provider.StopAdvertising);
    }

    sealed class RfcommServer : Server
    {
        public required RfcommServiceProvider Provider;
        public required StreamSocketListener Listener;
        public override void Advertise(bool on) { } // SDP is answered on request; nothing is sent by itself
        protected override void Close() { Quietly(Provider.StopAdvertising); Quietly(Listener.Dispose); }
    }

    readonly object _gate = new();
    readonly Dictionary<int, Link> _links = [];
    readonly CancellationTokenSource _stop = new();
    int _next;
    /// <summary>Connections being made: they count against the limit too.</summary>
    int _opening;
    bool _yield, _disposed;

    public static bool Handles(string call) => call.StartsWith("gatt_", StringComparison.Ordinal) ||
        call.StartsWith("rfcomm_", StringComparison.Ordinal) || call == "bluetooth_info";

    /// <summary>Runs a call; the fields of the answer, or a FormatException / IOException with the error for the module.</summary>
    public async Task<JsonObject> HandleAsync(string name, JsonObject args)
    {
        if (_disposed) throw new IOException("unavailable");
        try
        {
            return name switch
            {
                "bluetooth_info" => await InfoAsync(),
                "gatt_connect" => await GattConnectAsync(args),
                "gatt_read" => await GattReadAsync(args),
                "gatt_write" => await GattWriteAsync(args),
                "gatt_subscribe" => await GattSubscribeAsync(args),
                "gatt_serve" => await GattServeAsync(args),
                "gatt_set" => await GattSetAsync(args),
                "rfcomm_connect" => await RfcommConnectAsync(args),
                "rfcomm_listen" => await RfcommListenAsync(args),
                "rfcomm_send" => await RfcommSendAsync(args),
                "gatt_close" or "rfcomm_close" => await CloseAsync(args),
                _ => throw new FormatException("unknown call"),
            };
        }
        catch (Exception e) when (e is not (FormatException or IOException))
        {
            // Bluetooth off, the device out of range, access refused: COM errors of many types.
            log($"{name}: {e.GetType().Name} (0x{e.HResult:X8})");
            throw new IOException(e is OperationCanceledException or TimeoutException ? "timed out" : $"Bluetooth error 0x{e.HResult:X8}");
        }
    }

    // ---- arguments

    static string Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static bool Flag(JsonObject o, string key, bool missing) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : missing;
    static int Number(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : throw new FormatException(key + " is missing");

    internal static byte[] Hex(JsonObject o, string key, int max)
    {
        var text = Text(o, key);
        if (text.Length > max * 2) throw new FormatException($"{key} is longer than {max} bytes");
        try { return Convert.FromHexString(text); }
        catch (FormatException) { throw new FormatException(key + " must be hex"); }
    }

    internal static ulong Address(JsonObject o)
    {
        var text = Text(o, "address").Replace(":", "").Replace("-", "");
        return text.Length == 12 && ulong.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var a)
            ? a : throw new FormatException("address must look like 0A:1B:2C:3D:4E:5F");
    }

    internal static string AddressText(ulong address) =>
        string.Join(":", Enumerable.Range(0, 6).Select(i => ((address >> (40 - 8 * i)) & 0xFF).ToString("X2")));

    /// <summary>"fe2c" or a full UUID.</summary>
    internal static Guid Uuid(JsonObject o, string key)
    {
        var text = Text(o, key);
        if (text.Length == 4 && ushort.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var id))
            return BluetoothUuidHelper.FromShortId(id);
        return Guid.TryParseExact(text, "D", out var guid) ? guid : throw new FormatException(key + " must be 4 hex digits or a UUID");
    }

    static string HexText(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
    static byte[] Bytes(IBuffer? buffer) => buffer is null || buffer.Length == 0 ? [] : buffer.ToArray();

    // ---- bookkeeping

    T Find<T>(JsonObject args, string key) where T : Link
    {
        int id = Number(args, key);
        lock (_gate) return _links.TryGetValue(id, out var link) && link is T found ? found : throw new FormatException($"no {key} {id}");
    }

    /// <summary>Reserves a place before the slow part, so many calls at once cannot pass the limit.</summary>
    async Task<T> Opening<T>(bool server, Func<Task<T>> open)
    {
        lock (_gate)
        {
            if (_disposed) throw new IOException("unavailable");
            int count = _links.Values.Count(l => l is Server == server);
            if (count + _opening >= (server ? MaxServers : MaxConnections)) throw new IOException("too many connections");
            _opening++;
        }
        try { return await open(); }
        finally { lock (_gate) _opening--; }
    }

    int Add(Link link)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _links[++_next] = link;
                return _next;
            }
        }
        link.Dispose();
        throw new IOException("unavailable");
    }

    /// <summary>Takes a link out and closes it; false when it was already gone.</summary>
    bool Drop(int id)
    {
        Link? link;
        lock (_gate) if (!_links.Remove(id, out link)) return false;
        link.Dispose();
        return true;
    }

    async Task<JsonObject> CloseAsync(JsonObject args)
    {
        int id = args["server"] is not null ? Number(args, "server") : Number(args, "conn");
        Link? link;
        lock (_gate) _links.TryGetValue(id, out link);
        // After what was sent before it; a write that hangs does not keep it open.
        if (link is not null)
            try { await link.InOrder(() => Task.FromResult(true)).WaitAsync(CallTimeout); }
            catch (TimeoutException) { }
        Drop(id);
        return [];
    }

    /// <summary>GATT servers stop advertising while AirDrop transfers; connections stay.</summary>
    public void SetYield(bool yield)
    {
        List<Server> servers;
        lock (_gate)
        {
            if (_disposed || _yield == yield) return;
            _yield = yield;
            servers = [.. _links.Values.OfType<Server>()];
        }
        foreach (var s in servers)
            try { s.Advertise(!yield); }
            catch (Exception e) { log($"gatt_serve: {e.GetType().Name} (0x{e.HResult:X8})"); }
    }

    static async Task<JsonObject> InfoAsync()
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync();
        if (adapter is null) return new JsonObject { ["on"] = false };
        var radio = await adapter.GetRadioAsync();
        return new JsonObject
        {
            ["on"] = radio?.State == Windows.Devices.Radios.RadioState.On,
            ["address"] = AddressText(adapter.BluetoothAddress),
            ["le"] = adapter.IsLowEnergySupported,
            ["server"] = adapter.IsPeripheralRoleSupported,
            ["extended"] = adapter.IsExtendedAdvertisingSupported,
            ["classic"] = adapter.IsClassicSupported,
        };
    }

    // ---- GATT client

    Task<JsonObject> GattConnectAsync(JsonObject args) => Opening(server: false, async () =>
    {
        var address = Address(args);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(ConnectTimeout);
        var ct = timeout.Token;
        var link = new GattLink();
        try
        {
            var device = Text(args, "addressType") switch
            {
                "random" => await BluetoothLEDevice.FromBluetoothAddressAsync(address, BluetoothAddressType.Random).AsTask(ct),
                "public" => await BluetoothLEDevice.FromBluetoothAddressAsync(address, BluetoothAddressType.Public).AsTask(ct),
                _ => await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct),
            };
            link.Device = device ?? throw new IOException("the device was not found");
            link.Session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(ct);
            link.Session.MaintainConnection = true;

            var found = args["service"] is not null
                ? await device.GetGattServicesForUuidAsync(Uuid(args, "service"), BluetoothCacheMode.Uncached).AsTask(ct)
                : await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(ct);
            link.Services.AddRange(found.Services);
            Succeeded(found.Status, found.ProtocolError);
            var services = new JsonArray();
            foreach (var service in found.Services)
            {
                if (service.Uuid == AppleNotifications) continue;
                // A service Windows keeps for itself (keyboards, for one) is listed without characteristics.
                var chars = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
                var list = new JsonArray();
                foreach (var c in chars.Status == GattCommunicationStatus.Success ? chars.Characteristics : [])
                {
                    int handle = c.AttributeHandle;
                    link.Characteristics[handle] = c;
                    list.Add(new JsonObject { ["handle"] = handle, ["uuid"] = c.Uuid.ToString(), ["properties"] = PropertyNames(c.CharacteristicProperties) });
                }
                services.Add(new JsonObject { ["uuid"] = service.Uuid.ToString(), ["characteristics"] = list });
            }

            int id = Add(link);
            foreach (var c in link.Characteristics)
                c.Value.ValueChanged += (_, e) =>
                {
                    if (!link.Closed) post(new JsonObject { ["do"] = "gatt_value", ["conn"] = id, ["handle"] = c.Key, ["data"] = HexText(Bytes(e.CharacteristicValue)) });
                };
            void Lost()
            {
                if (Drop(id)) post(new JsonObject { ["do"] = "gatt_closed", ["conn"] = id });
            }
            device.ConnectionStatusChanged += (d, _) => { if (d.ConnectionStatus == BluetoothConnectionStatus.Disconnected) Lost(); };
            if (device.ConnectionStatus == BluetoothConnectionStatus.Disconnected) { Drop(id); throw new IOException("the device disconnected"); }
            return new JsonObject { ["conn"] = id, ["name"] = device.Name, ["mtu"] = (int)link.Session.MaxPduSize, ["services"] = services };
        }
        catch { link.Dispose(); throw; }
    });

    static void Succeeded(GattCommunicationStatus status, byte? protocolError)
    {
        if (status == GattCommunicationStatus.Success) return;
        throw new IOException(status switch
        {
            GattCommunicationStatus.Unreachable => "the device does not answer",
            GattCommunicationStatus.AccessDenied => "Windows refused access",
            _ => $"GATT error {protocolError ?? 0}",
        });
    }

    static readonly (GattCharacteristicProperties Flag, string Name)[] Properties =
    [
        (GattCharacteristicProperties.Read, "read"), (GattCharacteristicProperties.Write, "write"),
        (GattCharacteristicProperties.WriteWithoutResponse, "write-no-response"),
        (GattCharacteristicProperties.Notify, "notify"), (GattCharacteristicProperties.Indicate, "indicate"),
    ];

    internal static JsonArray PropertyNames(GattCharacteristicProperties p) =>
        new(Properties.Where(x => p.HasFlag(x.Flag)).Select(x => (JsonNode?)JsonValue.Create(x.Name)).ToArray());

    internal static GattCharacteristicProperties ParseProperties(JsonNode? node)
    {
        var flags = GattCharacteristicProperties.None;
        foreach (var item in node as JsonArray ?? throw new FormatException("properties must be a list"))
        {
            var name = item is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            var known = Properties.FirstOrDefault(x => x.Name == name);
            flags |= known.Name is null ? throw new FormatException($"unknown property \"{name}\"") : known.Flag;
        }
        return flags != GattCharacteristicProperties.None ? flags : throw new FormatException("properties is empty");
    }

    (GattLink Link, GattCharacteristic Characteristic) Characteristic(JsonObject args)
    {
        var link = Find<GattLink>(args, "conn");
        int handle = Number(args, "handle");
        return link.Characteristics.TryGetValue(handle, out var c) ? (link, c) : throw new FormatException($"no handle {handle}");
    }

    async Task<JsonObject> GattReadAsync(JsonObject args)
    {
        var (link, c) = Characteristic(args);
        return await link.InOrder(async () =>
        {
            var r = await c.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(_stop.Token).WaitAsync(CallTimeout);
            Succeeded(r.Status, r.ProtocolError);
            return new JsonObject { ["data"] = HexText(Bytes(r.Value)) };
        });
    }

    async Task<JsonObject> GattWriteAsync(JsonObject args)
    {
        var (link, c) = Characteristic(args);
        var data = Hex(args, "data", MaxValue);
        var option = Flag(args, "response", c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Write))
            ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;
        return await link.InOrder(async () =>
        {
            var r = await c.WriteValueWithResultAsync(data.AsBuffer(), option).AsTask(_stop.Token).WaitAsync(CallTimeout);
            Succeeded(r.Status, r.ProtocolError);
            return new JsonObject();
        });
    }

    async Task<JsonObject> GattSubscribeAsync(JsonObject args)
    {
        var (link, c) = Characteristic(args);
        var value = !Flag(args, "on", true) ? GattClientCharacteristicConfigurationDescriptorValue.None
            : c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify) ? GattClientCharacteristicConfigurationDescriptorValue.Notify
            : c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Indicate) ? GattClientCharacteristicConfigurationDescriptorValue.Indicate
            : throw new FormatException("this characteristic does not notify");
        return await link.InOrder(async () =>
        {
            var r = await c.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(value).AsTask(_stop.Token).WaitAsync(CallTimeout);
            Succeeded(r.Status, r.ProtocolError);
            return new JsonObject();
        });
    }

    // ---- GATT server

    Task<JsonObject> GattServeAsync(JsonObject args) => Opening(server: true, async () =>
    {
        var uuid = Uuid(args, "service");
        var wanted = new List<(Guid Uuid, GattCharacteristicProperties Properties, byte[] Value)>();
        foreach (var node in args["characteristics"] as JsonArray ?? throw new FormatException("characteristics must be a list"))
        {
            if (node is not JsonObject o) throw new FormatException("each characteristic must be an object");
            wanted.Add((Uuid(o, "uuid"), ParseProperties(o["properties"]), Hex(o, "value", MaxValue)));
        }
        if (wanted.Count is 0 or > MaxCharacteristics || wanted.DistinctBy(w => w.Uuid).Count() != wanted.Count)
            throw new FormatException($"1-{MaxCharacteristics} characteristics, each UUID once");
        var parameters = new GattServiceProviderAdvertisingParameters
        {
            IsConnectable = Flag(args, "connectable", true),
            IsDiscoverable = Flag(args, "discoverable", true),
        };
        if (args["serviceData"] is not null) parameters.ServiceData = Hex(args, "serviceData", MaxValue).AsBuffer();

        var made = await GattServiceProvider.CreateAsync(uuid).AsTask(_stop.Token).WaitAsync(CallTimeout);
        if (made.Error != BluetoothError.Success || made.ServiceProvider is null) throw new IOException($"the service was not made ({made.Error})");
        var server = new GattServer { Provider = made.ServiceProvider, Parameters = parameters };
        try
        {
            foreach (var w in wanted)
            {
                var c = await server.Provider.Service.CreateCharacteristicAsync(w.Uuid, new GattLocalCharacteristicParameters
                {
                    CharacteristicProperties = w.Properties,
                    ReadProtectionLevel = GattProtectionLevel.Plain,
                    WriteProtectionLevel = GattProtectionLevel.Plain,
                }).AsTask(_stop.Token).WaitAsync(CallTimeout);
                if (c.Error != BluetoothError.Success || c.Characteristic is null) throw new IOException($"characteristic {w.Uuid} was not made ({c.Error})");
                server.Characteristics[w.Uuid] = (c.Characteristic, w.Value);
            }
            int id = Add(server);
            foreach (var (characteristic, _) in server.Characteristics.Values.ToList())
            {
                characteristic.ReadRequested += (c, e) => OnServerRead(server, c, e);
                characteristic.WriteRequested += (c, e) => OnServerWrite(id, server, c, e);
                characteristic.SubscribedClientsChanged += (c, _) =>
                {
                    if (!server.Closed) post(new JsonObject { ["do"] = "gatt_subscribers", ["server"] = id, ["uuid"] = c.Uuid.ToString(), ["count"] = c.SubscribedClients.Count });
                };
            }
            server.Provider.AdvertisementStatusChanged += (provider, e) =>
            {
                // Every start reports Aborted / Success first, so only those without a start between them count.
                if (e.Status == GattServiceProviderAdvertisementStatus.Started) Interlocked.Exchange(ref server.Restarts, 0);
                if (e.Status != GattServiceProviderAdvertisementStatus.Aborted) return;
                // Aborted without an error comes and goes while Windows starts (MtaEngine sees it too): start again.
                if (e.Error == BluetoothError.Success && Interlocked.Increment(ref server.Restarts) <= 5) { _ = RestartAsync(server); return; }
                // Windows gave up (Bluetooth turned off); our own stop reports Stopped.
                if (Drop(id)) post(new JsonObject { ["do"] = "gatt_closed", ["server"] = id, ["error"] = e.Error.ToString() });
            };
            bool yield;
            lock (_gate) yield = _yield;
            try { if (!yield) server.Advertise(true); }
            catch { Drop(id); throw; }
            return new JsonObject { ["server"] = id };
        }
        catch { server.Dispose(); throw; }
    });

    async Task RestartAsync(GattServer server)
    {
        try
        {
            await Task.Delay(1000, _stop.Token);
            lock (_gate) if (_yield || _disposed) return;
            if (server.Closed || server.Provider.AdvertisementStatus != GattServiceProviderAdvertisementStatus.Aborted) return;
            server.Advertise(false);
            server.Advertise(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { log($"gatt_serve: {e.GetType().Name} (0x{e.HResult:X8})"); }
    }

    async void OnServerRead(GattServer server, GattLocalCharacteristic c, GattReadRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var request = await e.GetRequestAsync();
            if (request is null) return;
            byte[] value;
            lock (server.Characteristics) value = server.Characteristics[c.Uuid].Value;
            if (request.Offset > value.Length) request.RespondWithProtocolError(GattProtocolError.InvalidOffset);
            else request.RespondWithValue(value[(int)request.Offset..].AsBuffer());
        }
        catch (Exception ex) { log($"gatt_serve read: {ex.GetType().Name} (0x{ex.HResult:X8})"); }
        finally { deferral.Complete(); }
    }

    async void OnServerWrite(int id, GattServer server, GattLocalCharacteristic c, GattWriteRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            // The order of writes is the order of these events: take the request before anything else.
            var request = await e.GetRequestAsync();
            if (request is null) return;
            if (!server.Closed)
                post(new JsonObject
                {
                    ["do"] = "gatt_written", ["server"] = id, ["uuid"] = c.Uuid.ToString(), ["device"] = DeviceAddress(e.Session),
                    ["offset"] = (int)request.Offset, ["data"] = HexText(Bytes(request.Value)),
                });
            if (request.Option == GattWriteOption.WriteWithResponse) request.Respond();
        }
        catch (Exception ex) { log($"gatt_serve write: {ex.GetType().Name} (0x{ex.HResult:X8})"); }
        finally { deferral.Complete(); }
    }

    /// <summary>The far end's address, the last part of Windows' device id ("…-0a:1b:2c:3d:4e:5f").</summary>
    static string DeviceAddress(GattSession session)
    {
        var id = session.DeviceId.Id;
        int dash = id.LastIndexOf('-');
        return dash >= 0 ? id[(dash + 1)..].ToUpperInvariant() : "";
    }

    async Task<JsonObject> GattSetAsync(JsonObject args)
    {
        var server = Find<GattServer>(args, "server");
        var uuid = Uuid(args, "uuid");
        var data = Hex(args, "data", MaxValue);
        GattLocalCharacteristic characteristic;
        lock (server.Characteristics)
        {
            if (!server.Characteristics.TryGetValue(uuid, out var entry)) throw new FormatException("no characteristic " + uuid);
            characteristic = entry.Characteristic;
            server.Characteristics[uuid] = (characteristic, data);
        }
        if (!Flag(args, "notify", false)) return new JsonObject { ["notified"] = 0 };
        return await server.InOrder(async () =>
        {
            var results = await characteristic.NotifyValueAsync(data.AsBuffer()).AsTask(_stop.Token).WaitAsync(CallTimeout);
            return new JsonObject { ["notified"] = results.Count(r => r.Status == GattCommunicationStatus.Success) };
        });
    }

    // ---- RFCOMM (classic Bluetooth)

    Task<JsonObject> RfcommConnectAsync(JsonObject args) => Opening(server: false, async () =>
    {
        var address = Address(args);
        var uuid = Uuid(args, "service");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(ConnectTimeout);
        var ct = timeout.Token;
        using var device = await BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(ct) ?? throw new IOException("the device was not found");
        var found = await device.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(uuid), BluetoothCacheMode.Uncached).AsTask(ct);
        var socket = new StreamSocket();
        try
        {
            var service = found.Services.FirstOrDefault() ?? throw new IOException($"the device does not offer this service ({found.Error})");
            await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName, SocketProtectionLevel.PlainSocket).AsTask(ct);
        }
        catch { socket.Dispose(); throw; }
        finally { foreach (var s in found.Services) s.Dispose(); }
        var link = new RfcommLink { Socket = socket };
        int id = Add(link);
        _ = Task.Run(() => PumpAsync(id, link));
        return new JsonObject { ["conn"] = id };
    });

    Task<JsonObject> RfcommListenAsync(JsonObject args) => Opening(server: true, async () =>
    {
        var uuid = Uuid(args, "service");
        var name = Text(args, "name");
        var provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(uuid)).AsTask(_stop.Token).WaitAsync(CallTimeout);
        var server = new RfcommServer { Provider = provider, Listener = new StreamSocketListener() };
        try
        {
            if (name.Length > 0) provider.SdpRawAttributes[0x100] = SdpText(name).AsBuffer(); // ServiceName
            int id = Add(server);
            try
            {
                server.Listener.ConnectionReceived += (_, e) => Accepted(id, server, e.Socket);
                await server.Listener.BindServiceNameAsync(provider.ServiceId.AsString(), SocketProtectionLevel.PlainSocket).AsTask(_stop.Token).WaitAsync(CallTimeout);
                provider.StartAdvertising(server.Listener);
            }
            catch { Drop(id); throw; }
            return new JsonObject { ["server"] = id };
        }
        catch { server.Dispose(); throw; }
    });

    /// <summary>An SDP text element: type 4 with a one-byte length.</summary>
    internal static byte[] SdpText(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > 100) throw new FormatException("name is too long");
        return [0x25, (byte)bytes.Length, .. bytes];
    }

    void Accepted(int serverId, RfcommServer server, StreamSocket socket)
    {
        var link = new RfcommLink { Socket = socket };
        try
        {
            lock (_gate)
                if (server.Closed || _links.Values.Count(l => l is not Server) + _opening >= MaxConnections) { link.Dispose(); return; }
            var address = socket.Information.RemoteHostName?.RawName.Trim('(', ')') ?? "";
            int id = Add(link);
            post(new JsonObject { ["do"] = "rfcomm_opened", ["server"] = serverId, ["conn"] = id, ["address"] = address });
            link.Known.TrySetResult();
            _ = Task.Run(() => PumpAsync(id, link));
        }
        catch (Exception e) { link.Dispose(); log($"rfcomm_listen: {e.GetType().Name} (0x{e.HResult:X8})"); }
    }

    /// <summary>The answer of a call has gone to the module.</summary>
    public void Answered(JsonObject answer)
    {
        if (answer["conn"] is not JsonValue v || !v.TryGetValue<int>(out var id)) return;
        lock (_gate) if (_links.TryGetValue(id, out var link) && link is RfcommLink rfcomm) rfcomm.Known.TrySetResult();
    }

    async Task PumpAsync(int id, RfcommLink link)
    {
        try
        {
            await link.Known.Task.WaitAsync(_stop.Token);
            var storage = new byte[16384].AsBuffer();
            while (!link.Closed)
            {
                // A module that does not keep up slows the sender down instead of filling memory.
                while (pending() > SlowModule) await Task.Delay(20, _stop.Token);
                var data = await link.Socket.InputStream.ReadAsync(storage, storage.Capacity, InputStreamOptions.Partial).AsTask(_stop.Token);
                if (data.Length == 0) break;
                post(new JsonObject { ["do"] = "rfcomm_data", ["conn"] = id, ["data"] = HexText(data.ToArray()) });
            }
        }
        catch (Exception) { /* closed by either end, or out of range */ }
        if (Drop(id)) post(new JsonObject { ["do"] = "rfcomm_closed", ["conn"] = id });
    }

    async Task<JsonObject> RfcommSendAsync(JsonObject args)
    {
        var link = Find<RfcommLink>(args, "conn");
        var data = Hex(args, "data", MaxChunk);
        if (Interlocked.Add(ref link.Queued, data.Length) > MaxQueued)
        {
            Interlocked.Add(ref link.Queued, -data.Length);
            throw new IOException("too much is queued; wait for the answers");
        }
        try
        {
            return await link.InOrder(async () =>
            {
                await link.Socket.OutputStream.WriteAsync(data.AsBuffer()).AsTask(_stop.Token);
                await link.Socket.OutputStream.FlushAsync().AsTask(_stop.Token);
                return new JsonObject();
            });
        }
        finally { Interlocked.Add(ref link.Queued, -data.Length); }
    }

    public void Dispose()
    {
        List<Link> links;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            links = [.. _links.Values];
            _links.Clear();
        }
        _stop.Cancel();
        foreach (var link in links) link.Dispose();
    }
}
