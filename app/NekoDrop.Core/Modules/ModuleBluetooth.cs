// SPDX-License-Identifier: GPL-2.0-only
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace NekoDrop;

/// <summary>
/// Bluetooth LE for one running third-party module (permission "bluetooth"). Windows
/// refuses BLE scans and advertisements to an AppContainer without a package
/// (DisabledByUser, whatever its capabilities), so nekodrop runs them for the module:
/// calls ble_scan and ble_advertise, {"do": "ble"} for what is heard. It ends with the
/// module's process, and pauses while AirDrop transfers.
/// </summary>
/// <param name="pending">Bytes the module has not read yet: advertisements are dropped for a slow one.</param>
internal sealed class ModuleBluetooth(Action<JsonObject> post, Func<long> pending, Action<string> log) : IDisposable
{
    /// <summary>Apple's beacons pull nearby iPhones off their router's channel; only nekodrop's AirDrop sends them.</summary>
    const ushort Apple = 0x004C;
    const int RepeatMs = 500, MaxPerSecond = 100, SlowModule = 256 * 1024;
    readonly object _gate = new();
    readonly Dictionary<ulong, (long When, int Hash)> _heard = [];
    BluetoothLEAdvertisementWatcher? _watcher;
    BluetoothLEAdvertisementPublisher? _publisher;
    BluetoothLEAdvertisement? _advert;
    bool _scan, _active, _extendedScan, _extendedAdvert, _yield, _disposed;
    long _window;
    int _inWindow;

    /// <summary>Runs a ble_ call; null when it worked, else the error for the module.</summary>
    public string? Handle(string name, JsonObject args)
    {
        bool on = args["on"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
        lock (_gate)
        {
            if (_disposed) return "unavailable";
            try
            {
                if (name == "ble_scan")
                {
                    StopScan();
                    _scan = on;
                    _active = Flag(args, "active");
                    _extendedScan = Flag(args, "extended");
                }
                else
                {
                    var advert = on ? Advertisement(args) : null;
                    StopAdvertising();
                    _advert = advert;
                    _extendedAdvert = Flag(args, "extended");
                }
                Resume();
                return null;
            }
            catch (FormatException e) { return e.Message; }
            // No adapter, Bluetooth off or data Windows does not take: COM errors of many types.
            catch (Exception e)
            {
                if (name == "ble_scan") _scan = false; else _advert = null;
                log($"{name}: {e.GetType().Name} (0x{e.HResult:X8})");
                return "Bluetooth is unavailable";
            }
        }
    }

    static bool Flag(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public void SetYield(bool yield)
    {
        lock (_gate)
        {
            if (_disposed || _yield == yield) return;
            _yield = yield;
            if (yield) { StopScan(); StopAdvertising(); return; }
            try { Resume(); }
            catch (Exception e) { log($"Bluetooth did not resume: {e.GetType().Name} (0x{e.HResult:X8})"); }
        }
    }

    void Resume()
    {
        if (_yield) return;
        if (_scan && _watcher is null)
        {
            _heard.Clear();
            var w = new BluetoothLEAdvertisementWatcher { ScanningMode = _active ? BluetoothLEScanningMode.Active : BluetoothLEScanningMode.Passive };
            if (_extendedScan) w.AllowExtendedAdvertisements = true;
            w.Received += OnReceived;
            w.Stopped += OnStopped;
            _watcher = w;
            try { w.Start(); }
            catch { _watcher = null; throw; }
        }
        if (_advert is not null && _publisher is null)
        {
            var p = new BluetoothLEAdvertisementPublisher(_advert);
            if (_extendedAdvert) p.UseExtendedAdvertisement = true;
            p.StatusChanged += OnPublisher;
            _publisher = p;
            try { p.Start(); }
            catch { _publisher = null; throw; }
        }
    }

    /// <summary>{"company": n, "data": hex} and / or {"service": uuid, "serviceData": hex}: 28 bytes in all, as legacy advertising allows beside the flags, or 200 with "extended".</summary>
    internal static BluetoothLEAdvertisement Advertisement(JsonObject args)
    {
        var advert = new BluetoothLEAdvertisement();
        int size = 0;
        if (args["company"] is JsonNode c)
        {
            if (c is not JsonValue cv || !cv.TryGetValue<int>(out var company) || company is < 0 or > 0xFFFF)
                throw new FormatException("company must be 0-65535");
            if (company == Apple) throw new FormatException("Apple's company id is not allowed");
            var data = Hex(args["data"], "data");
            size += 4 + data.Length;
            advert.ManufacturerData.Add(new BluetoothLEManufacturerData((ushort)company, data.AsBuffer()));
        }
        if (args["service"] is JsonNode s)
        {
            var text = s is JsonValue sv && sv.TryGetValue<string>(out var t) ? t : "";
            byte type;
            byte[] uuid;
            if (text.Length == 4 && ushort.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var id))
                (type, uuid) = (0x16, [(byte)id, (byte)(id >> 8)]);
            else if (Guid.TryParseExact(text, "D", out var guid))
            {
                (type, uuid) = (0x21, guid.ToByteArray(bigEndian: true));
                Array.Reverse(uuid);
            }
            else throw new FormatException("service must be 4 hex digits or a UUID");
            byte[] body = [.. uuid, .. Hex(args["serviceData"], "serviceData")];
            size += 2 + body.Length;
            advert.DataSections.Add(new BluetoothLEAdvertisementDataSection(type, body.AsBuffer()));
        }
        if (size == 0) throw new FormatException("company or service is missing");
        if (size > (Flag(args, "extended") ? 200 : 28)) throw new FormatException("the advertisement is too long");
        return advert;

        static byte[] Hex(JsonNode? node, string key)
        {
            var text = node is JsonValue v && v.TryGetValue<string>(out var h) ? h : "";
            try { return Convert.FromHexString(text); }
            catch (FormatException) { throw new FormatException(key + " must be hex"); }
        }
    }

    void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        try
        {
            var sections = e.Advertisement.DataSections.Select(s => (s.DataType, s.Data.ToArray())).ToList();
            var hash = new HashCode();
            foreach (var (type, data) in sections) { hash.Add(type); hash.AddBytes(data); }
            int h = hash.ToHashCode();
            var now = Environment.TickCount64;
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(_watcher, sender)) return;
                // An unchanged advertisement twice a second at most, and a cap for crowded places.
                if (_heard.TryGetValue(e.BluetoothAddress, out var last) && last.Hash == h && now - last.When < RepeatMs) return;
                if (now - _window >= 1000) { _window = now; _inWindow = 0; }
                if (++_inWindow > MaxPerSecond) return;
                if (_heard.Count > 2000) _heard.Clear();
                _heard[e.BluetoothAddress] = (now, h);
            }
            if (pending() > SlowModule) return;
            var heard = Heard(e.BluetoothAddress, e.RawSignalStrengthInDBm, e.Advertisement.LocalName, e.Advertisement.ServiceUuids, sections);
            heard["addressType"] = e.BluetoothAddressType == BluetoothAddressType.Random ? "random" : "public";
            post(heard);
        }
        catch (Exception ex) { log($"ble_scan: {ex.GetType().Name} (0x{ex.HResult:X8})"); }
    }

    internal static JsonObject Heard(ulong address, int rssi, string? name, IEnumerable<Guid> services, IEnumerable<(byte Type, byte[] Data)> sections)
    {
        var manufacturer = new JsonObject();
        var serviceData = new JsonObject();
        static string Rest(byte[] data, int from) => Convert.ToHexString(data, from, data.Length - from).ToLowerInvariant();
        foreach (var (type, data) in sections)
        {
            if (type == 0xFF && data.Length >= 2) manufacturer[(data[0] | data[1] << 8).ToString()] = Rest(data, 2);
            else if (type == 0x16 && data.Length >= 2) serviceData[(data[0] | data[1] << 8).ToString("x4")] = Rest(data, 2);
            else if (type == 0x21 && data.Length >= 16)
            {
                var uuid = data[..16];
                Array.Reverse(uuid);
                serviceData[new Guid(uuid, bigEndian: true).ToString()] = Rest(data, 16);
            }
        }
        return new JsonObject
        {
            ["do"] = "ble",
            ["address"] = ModuleLinks.AddressText(address),
            ["rssi"] = rssi,
            ["name"] = name ?? "",
            ["services"] = new JsonArray(services.Select(u => (JsonNode?)JsonValue.Create(u.ToString())).ToArray()),
            ["manufacturer"] = manufacturer,
            ["serviceData"] = serviceData,
        };
    }

    void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_watcher, sender)) return; // stopped by us
            _watcher = null;
            _scan = false;
        }
        Ended("ble_scan", e.Error);
    }

    void OnPublisher(BluetoothLEAdvertisementPublisher sender, BluetoothLEAdvertisementPublisherStatusChangedEventArgs e)
    {
        if (e.Status != BluetoothLEAdvertisementPublisherStatus.Aborted) return;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_publisher, sender)) return;
            _publisher = null;
            _advert = null;
        }
        Ended("ble_advertise", e.Error);
    }

    /// <summary>Windows ended it (Bluetooth turned off, no adapter): the module may call again.</summary>
    void Ended(string call, BluetoothError error)
    {
        log($"{call} ended: {error}");
        post(new JsonObject { ["do"] = "ble_stopped", ["call"] = call, ["error"] = error.ToString() });
    }

    void StopScan()
    {
        var w = _watcher;
        _watcher = null;
        if (w is null) return;
        try { w.Stop(); } catch (Exception) { /* already stopped with the adapter */ }
    }

    void StopAdvertising()
    {
        var p = _publisher;
        _publisher = null;
        if (p is null) return;
        try { p.Stop(); } catch (Exception) { /* already stopped with the adapter */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopScan();
            StopAdvertising();
        }
    }
}
