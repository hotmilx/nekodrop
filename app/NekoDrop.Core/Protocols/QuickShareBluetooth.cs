// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;
using Windows.Devices.Radios;

namespace NekoDrop;

/// <summary>
/// Google Nearby Connections BLE v2 bidirectional discovery (0xFEF3 Copresence + GATT slot 0 +
/// 0xFE2C Fast Initiation) and Bluetooth Classic RFCOMM stream transport (NearbySharing UUID v3)
/// bridged over 127.0.0.1 loopback sockets to quickshare-bridge.py.
/// </summary>
internal sealed class QuickShareBluetooth : IDisposable
{
    // Copresence 16-bit UUID 0xFEF3 and NearbySharing UUID v3 (MD5("NearbySharing")).
    static readonly Guid CopresenceUuid = new("0000fef3-0000-1000-8000-00805f9b34fb");
    static readonly Guid NearbySharingRfcommUuid = new("a82efa21-ae5c-3dde-9bbc-f16da7b16c5a");
    static readonly byte[] ServiceIdBytes = Encoding.UTF8.GetBytes("NearbySharing");
    // SHA-256("NearbySharing")[..3]
    static readonly byte[] ServiceIdHash = [0xFC, 0x9F, 0x5E];
    static readonly byte[] LegacyMediumServiceIdHash = SHA256.HashData(Encoding.ASCII.GetBytes(
        "[ " + string.Join(" ", ServiceIdBytes.Select(b => $"0x{b:x2}")) + " ]"))[..3];
    // Nearby's 80-bit BloomFilter sets bits 5, 28, 33, 56 and 57 for "NearbySharing".
    static readonly byte[] ServiceIdBloom = [0x20, 0x00, 0x00, 0x10, 0x02, 0x00, 0x00, 0x03, 0x00, 0x00];
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    // Fast Initiation (0xFE2C): model ID FC 12 8E, V1 Silent (type=1 -> 0x04), TX power 42.
    // Official NearbySharingServiceImpl::StartFastInitiationAdvertising uses kSilent so nearby
    // phones wake background scanning without popping up a foreground transfer sheet.
    internal static readonly byte[] FastInitServiceData = [0xFC, 0x12, 0x8E, 0x04, 0x42];

    internal readonly record struct BlePeer(string EndpointIdHex, string Name, int DeviceType, string BtMac);

    readonly object _lock = new();
    readonly Action<BlePeer> _onPeer;
    readonly Action _onNudge;
    readonly Action<string> _log;
    readonly Func<ulong, CancellationToken, Task<(IInputStream Input, IOutputStream Output, IDisposable? Owner)>>? _dialOverride;

    readonly TcpListener _txProxy;
    readonly CancellationTokenSource _cts = new();
    readonly CancellationToken _lifetime;
    readonly SemaphoreSlim _radioSignal = new(0, 1);
    readonly ConcurrentDictionary<string, DateTime> _gattCooldownUntil = new();
    readonly ConcurrentDictionary<string, DateTime> _peerLogCache = new();
    readonly Dictionary<ulong, DateTime> _scanDiagnostics = new();
    readonly ConcurrentDictionary<uint, byte> _gattInFlight = new();
    readonly SemaphoreSlim _gattSem = new(2, 2);

    string _deviceName = Environment.MachineName;
    byte[] _endpointId = [];
    DateTime _lastFastInitLog = DateTime.MinValue;
    int _pyBtRxPort;
    ulong _localBtAddr;
    bool _extAdvSupported;
    bool _enabled, _discoverable = true, _looking, _radioYield, _disposed;
    int _advVersion, _publishedVersion = -1;
    string? _radioError;

    RfcommServiceProvider? _rfcomm;
    StreamSocketListener? _rfcommListener;
    GattServiceProvider? _gatt;
    GattServiceProviderAdvertisementStatus? _lastGattStatus;
    byte[]? _mediumAdv;
    BluetoothLEAdvertisementPublisher? _fastInitPub;
    BluetoothLEAdvertisementPublisher? _extAdvPub;
    BluetoothLEAdvertisementWatcher? _watcher;

    public int ProxyPort { get; }
    public string ProxyToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public QuickShareBluetooth(
        Action<BlePeer> onPeer,
        Action onNudge,
        Action<string> log,
        Func<ulong, CancellationToken, Task<(IInputStream Input, IOutputStream Output, IDisposable? Owner)>>? dialOverride = null)
    {
        _onPeer = onPeer;
        _onNudge = onNudge;
        _log = log;
        _dialOverride = dialOverride;
        _lifetime = _cts.Token;
        _txProxy = new TcpListener(IPAddress.Loopback, 0);
        _txProxy.Start();
        ProxyPort = ((IPEndPoint)_txProxy.LocalEndpoint).Port;
        _ = AcceptProxyLoopAsync(_lifetime);
        _ = Task.Run(RunRadioAsync);
    }

    static Guid SlotUuid(int slot) => new(0, 0, 0x3000, 0x80, 0x00, 0, 0, 0, 0, 0, (byte)slot);

    static string FormatMac(ulong addr) =>
        $"{(addr >> 40) & 0xFF:X2}:{(addr >> 32) & 0xFF:X2}:{(addr >> 24) & 0xFF:X2}:{(addr >> 16) & 0xFF:X2}:{(addr >> 8) & 0xFF:X2}:{addr & 0xFF:X2}";

    static bool ConstantTimeEquals(string actual, string expected)
    {
        var a = Encoding.UTF8.GetBytes(actual);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    static bool TryParseMac(string text, out ulong addr)
    {
        addr = 0;
        var clean = text.Trim().Trim('(', ')').Replace(":", "").Replace("-", "");
        return clean.Length == 12 && ulong.TryParse(clean, System.Globalization.NumberStyles.HexNumber, null, out addr) && addr != 0;
    }

    public void Configure(bool enabled, string deviceName, byte[]? endpointId = null, int? pyBtRxPort = null)
    {
        lock (_lock)
        {
            if (_disposed) return;
            var cleanName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
            if (_deviceName != cleanName) { _deviceName = cleanName; _advVersion++; }
            if (endpointId is { Length: 4 } && !_endpointId.AsSpan().SequenceEqual(endpointId))
            {
                _endpointId = endpointId.ToArray();
                _advVersion++;
            }
            if (pyBtRxPort is > 0) _pyBtRxPort = pyBtRxPort.Value;
            if (!enabled)
            {
                _pyBtRxPort = 0;
                if (_enabled) _advVersion++;
            }
            _enabled = enabled;
            SignalRadioLocked();
        }
    }

    public void SetDiscoverable(bool discoverable)
    {
        lock (_lock)
        {
            if (_disposed || _discoverable == discoverable) return;
            _discoverable = discoverable;
            SignalRadioLocked();
        }
    }

    public void SetLooking(bool looking)
    {
        lock (_lock)
        {
            if (_disposed || _looking == looking) return;
            _looking = looking;
            SignalRadioLocked();
        }
    }

    public void SetRadioYield(bool yield)
    {
        lock (_lock)
        {
            if (_disposed || _radioYield == yield) return;
            _radioYield = yield;
            SignalRadioLocked();
        }
    }

    void SignalRadioLocked()
    {
        if (_radioSignal.CurrentCount == 0) _radioSignal.Release();
    }

    async Task RunRadioAsync()
    {
        try
        {
            while (true)
            {
                await _radioSignal.WaitAsync(TimeSpan.FromSeconds(5), _lifetime);
                try { await SyncStateAsync(); }
                catch (Exception e) when (!_lifetime.IsCancellationRequested)
                {
                    SetRadioError($"Quick Share Bluetooth setup: {e.GetType().Name} ({e.HResult:X8})");
                }
            }
        }
        catch (Exception) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            StopWatcher();
            StopPublisher(ref _fastInitPub);
            StopGattAdv();
            StopRfcomm();
        }
    }

    async Task SyncStateAsync()
    {
        bool ready, discoverable, wantGattAdv, wantScan;
        int version;
        byte[] endpointId;
        string name;
        lock (_lock)
        {
            ready = _enabled && _pyBtRxPort > 0 && _endpointId.Length == 4;
            discoverable = ready && _discoverable;
            wantGattAdv = discoverable && !_radioYield;
            wantScan = ready && !_radioYield && _looking;
            version = _advVersion;
            endpointId = _endpointId;
            name = _deviceName;
        }

        if (!wantScan)
        {
            StopWatcher();
            StopPublisher(ref _fastInitPub);
        }
        if (!wantGattAdv || version != _publishedVersion) StopGattAdv();
        if (!discoverable) StopRfcomm();
        if (!ready || (!wantScan && !discoverable))
        {
            SetRadioError(null);
            return;
        }

        using var setup = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        setup.CancelAfter(TimeSpan.FromSeconds(4));
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(setup.Token);
        if (adapter is null || (await adapter.GetRadioAsync().AsTask(setup.Token))?.State is RadioState.Off or RadioState.Disabled)
        {
            StopWatcher();
            StopPublisher(ref _fastInitPub);
            StopGattAdv();
            StopRfcomm();
            SetRadioError("Quick Share Bluetooth radio unavailable");
            return;
        }
        bool extAdvSupported = adapter.IsExtendedAdvertisingSupported;
        lock (_lock)
        {
            _localBtAddr = adapter.BluetoothAddress;
            _extAdvSupported = extAdvSupported;
        }

        if (wantScan)
        {
            StartWatcher();
            StartFastInitPub();
        }
        if (discoverable) await EnsureRfcommAsync(setup.Token);
        if (wantGattAdv && _rfcomm is not null)
        {
            _publishedVersion = version;
            _mediumAdv ??= BuildMediumAdvertisement(endpointId, name, adapter.BluetoothAddress);
            await EnsureGattAdvAsync(adapter.IsExtendedAdvertisingSupported, version, setup.Token);
        }
        SetRadioError(null);
    }

    void SetRadioError(string? error)
    {
        if (error is not null && error != _radioError) _log(error);
        _radioError = error;
    }

    // ------------------------------------------------------------------ Packet Encoding & Decoding

    static byte[] BuildEndpointInfo(string name)
    {
        // sharing::Advertisement v0, visible name (has_no_device_name=0), ShareTargetType.LAPTOP=3 -> (3 << 1) = 0x06
        // A regular Connections advertisement allows 131 bytes of endpoint info.
        Span<byte> nameBytes = stackalloc byte[131 - 18];
        Encoding.UTF8.GetEncoder().Convert(name.AsSpan(), nameBytes, true, out _, out int length, out _);
        var buf = new byte[18 + length];
        buf[0] = 0x06;
        RandomNumberGenerator.Fill(buf.AsSpan(1, 16));
        buf[17] = (byte)length;
        nameBytes[..length].CopyTo(buf.AsSpan(18));
        return buf;
    }

    internal static byte[] BuildMediumAdvertisement(byte[] endpointId, string deviceName, ulong btAddr)
    {
        // Inner connections::BleAdvertisement (v1, P2P_POINT_TO_POINT=3 -> 0x23)
        var epInfo = BuildEndpointInfo(deviceName);
        var inner = new byte[1 + 3 + 4 + 1 + epInfo.Length + 6 + 1 + 1];
        int o = 0;
        inner[o++] = 0x23;
        ServiceIdHash.CopyTo(inner.AsSpan(o)); o += 3;
        endpointId.CopyTo(inner.AsSpan(o)); o += 4;
        inner[o++] = (byte)epInfo.Length;
        epInfo.CopyTo(inner.AsSpan(o)); o += epInfo.Length;
        for (int i = 5; i >= 0; i--) inner[o++] = (byte)((btAddr >> (i * 8)) & 0xFF);
        inner[o++] = 0x00; // uwb_address_length = 0
        inner[o++] = 0x00; // extra_field = 0

        // Outer mediums::BleAdvertisement (v2, socket_v2 -> 0x48)
        var outer = new byte[1 + 3 + 4 + inner.Length + 2];
        int m = 0;
        outer[m++] = 0x48;
        ServiceIdHash.CopyTo(outer.AsSpan(m)); m += 3;
        BinaryPrimitives.WriteInt32BigEndian(outer.AsSpan(m), inner.Length);
        m += 4;
        inner.CopyTo(outer.AsSpan(m)); m += inner.Length;
        RandomNumberGenerator.Fill(outer.AsSpan(m, 2)); // device_token
        return outer;
    }

    internal static byte[] BuildAdvertisementHeader(byte[] mediumAdv, bool extendedSupported)
    {
        // Omit the optional zero PSM to leave two bytes free in legacy advertising.
        var hdr = new byte[15];
        hdr[0] = (byte)(0x41 | (extendedSupported ? 0x10 : 0x00)); // v2 (2<<5=0x40) | ext | 1 slot
        ServiceIdBloom.CopyTo(hdr.AsSpan(1));
        Span<byte> hashInput = stackalloc byte[4 + mediumAdv.Length];
        RandomNumberGenerator.Fill(hashInput[..4]);
        mediumAdv.CopyTo(hashInput[4..]);
        SHA256.HashData(hashInput).AsSpan(0, 4).CopyTo(hdr.AsSpan(11));
        return hdr;
    }

    internal static bool TryParseMediumAdvertisement(ReadOnlySpan<byte> raw, out BlePeer peer, out string reason)
    {
        peer = default;
        reason = "truncated medium header";
        if (raw.Length < 2) return false;
        byte b0 = raw[0];
        int ver = (b0 >> 5) & 0x07;
        int sockVer = (b0 >> 2) & 0x07;
        bool fast = ((b0 >> 1) & 0x01) != 0;
        reason = "unsupported medium or socket version";
        if (ver is < 1 or > 2 || sockVer is < 1 or > 2) return false;

        int pos = 1;
        if (!fast)
        {
            reason = "truncated regular medium header";
            if (raw.Length < pos + 3 + 4) return false;
            var hash = ver == 1 ? LegacyMediumServiceIdHash : ServiceIdHash;
            reason = "different medium service hash";
            if (!raw.Slice(pos, 3).SequenceEqual(hash)) return false;
            pos += 3;
            uint dlen = BinaryPrimitives.ReadUInt32BigEndian(raw[pos..]);
            pos += 4;
            reason = "invalid medium data length";
            if (dlen == 0 || dlen > 512 || raw.Length < pos + (int)dlen) return false;
            return TryParseConnectionsAdvertisement(raw.Slice(pos, (int)dlen), false, out peer, out reason);
        }
        else
        {
            // Fast BLE advertisements in Extended Advertising may carry trailing
            // device_token and extra_fields (e.g. rx_instant_connection_adv) beyond 28 bytes.
            reason = "invalid fast medium data length";
            int dlen = raw[pos++];
            if (dlen == 0 || raw.Length < pos + dlen) return false;
            return TryParseConnectionsAdvertisement(raw.Slice(pos, dlen), true, out peer, out reason);
        }
    }

    static bool TryParseConnectionsAdvertisement(ReadOnlySpan<byte> data, bool fast, out BlePeer peer, out string reason)
    {
        peer = default;
        reason = "truncated Connections advertisement";
        int minLen = fast ? (1 + 4 + 1) : (1 + 3 + 4 + 1 + 6);
        if (data.Length < minLen) return false;
        byte b0 = data[0];
        int ver = (b0 >> 5) & 0x07;
        int pcp = b0 & 0x1F;
        reason = "unsupported Connections version or PCP";
        if (ver != 1 || pcp is < 1 or > 3) return false;

        int pos = 1;
        if (!fast)
        {
            reason = "different Connections service hash";
            if (!data.Slice(pos, 3).SequenceEqual(ServiceIdHash)) return false;
            pos += 3;
        }
        var epId = data.Slice(pos, 4);
        pos += 4;
        int infoLen = data[pos++];
        reason = "invalid endpoint info length";
        if (infoLen < 17 || infoLen > (fast ? 17 : 131) || data.Length < pos + infoLen + (fast ? 0 : 6))
            return false;
        var epInfo = data.Slice(pos, infoLen);
        pos += infoLen;

        ulong btAddr = 0;
        if (!fast)
        {
            for (int i = 0; i < 6; i++) btAddr = (btAddr << 8) | data[pos + i];
        }

        // A fast advertisement carries no Classic MAC. A regular advertisement
        // can reserve six zero bytes when the sender omits its Classic address.
        byte eb0 = epInfo[0];
        reason = "unsupported Sharing endpoint info version";
        if ((eb0 >> 5) > 1) return false;
        bool hasNoName = ((eb0 >> 4) & 0x01) != 0;
        int devType = (eb0 >> 1) & 0x07;
        if (devType == 7) devType = 0;
        string name = "";
        if (!hasNoName)
        {
            reason = "invalid public name length";
            if (epInfo.Length <= 17) return false;
            int nlen = epInfo[17];
            if (nlen == 0 || epInfo.Length < 18 + nlen) return false;
            try { name = StrictUtf8.GetString(epInfo.Slice(18, nlen)).Trim(); }
            catch (DecoderFallbackException)
            {
                reason = "invalid UTF-8 public name";
                return false;
            }
        }

        peer = new BlePeer(
            Convert.ToHexString(epId),
            name,
            devType,
            btAddr != 0 ? FormatMac(btAddr) : "");
        reason = "";
        return true;
    }

    // ------------------------------------------------------------------ RFCOMM Server & Outbound Proxy

    async Task EnsureRfcommAsync(CancellationToken ct)
    {
        if (_rfcomm is not null) return;
        var provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(NearbySharingRfcommUuid)).AsTask(ct);
        if (provider is null) return;

        var listener = new StreamSocketListener();
        try
        {
            listener.Control.QualityOfService = SocketQualityOfService.LowLatency;
            listener.Control.KeepAlive = true;
            listener.ConnectionReceived += OnRfcommConnectionReceived;
            await listener.BindServiceNameAsync(provider.ServiceId.AsString(), SocketProtectionLevel.PlainSocket).AsTask(ct);

            // Nearby's SDP Service Name attribute: text with an 8-bit length.
            using var sdp = new DataWriter();
            sdp.WriteByte(0x25);
            sdp.WriteByte((byte)ServiceIdBytes.Length);
            sdp.WriteBytes(ServiceIdBytes);
            provider.SdpRawAttributes[0x0100] = sdp.DetachBuffer();

            lock (_lock)
            {
                if (!_enabled || _disposed || _pyBtRxPort == 0) return;
                provider.StartAdvertising(listener, false);
                _rfcomm = provider;
                _rfcommListener = listener;
            }
            _log($"Quick Share BT RFCOMM listening ({FormatMac(_localBtAddr)}, UUID {NearbySharingRfcommUuid})");
        }
        finally
        {
            if (_rfcommListener != listener)
            {
                listener.ConnectionReceived -= OnRfcommConnectionReceived;
                listener.Dispose();
            }
        }
    }

    void StopRfcomm()
    {
        var provider = _rfcomm;
        var listener = _rfcommListener;
        _rfcomm = null;
        _rfcommListener = null;
        if (provider is not null) { try { provider.StopAdvertising(); } catch { } }
        if (listener is not null)
        {
            listener.ConnectionReceived -= OnRfcommConnectionReceived;
            try { listener.Dispose(); } catch { }
        }
    }

    async void OnRfcommConnectionReceived(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
    {
        string remoteMac = "unknown";
        string phase = "accept";
        try
        {
            using var btSock = args.Socket;
            remoteMac = TryParseMac(btSock.Information.RemoteHostName?.RawName ?? "", out var addr)
                ? FormatMac(addr) : "unknown";
            _log($"Quick Share BT RFCOMM accepted ({remoteMac})");
            int pyPort;
            lock (_lock) pyPort = _enabled && !_disposed ? _pyBtRxPort : 0;
            if (pyPort <= 0)
            {
                _log($"Quick Share BT RFCOMM closed ({remoteMac}): worker is not ready");
                return;
            }

            phase = "worker bridge connect";
            using var tcp = new TcpClient { NoDelay = true, SendBufferSize = 16384, ReceiveBufferSize = 16384 };
            await tcp.ConnectAsync(IPAddress.Loopback, pyPort, _lifetime);
            var net = tcp.GetStream();
            phase = "worker bridge header";
            var hdr = Encoding.UTF8.GetBytes(
                $"{{\"bt_mac\":\"{(remoteMac == "unknown" ? "" : remoteMac)}\",\"token\":\"{ProxyToken}\"}}\n");
            await net.WriteAsync(hdr, _lifetime);
            phase = "stream";
            await PumpBidirectionalAsync(btSock.InputStream, btSock.OutputStream, tcp, net, _lifetime,
                error => _log($"Quick Share BT RFCOMM stream ({remoteMac}): {error.GetType().Name} ({error.HResult:X8})"));
        }
        catch (Exception) when (_lifetime.IsCancellationRequested) { }
        catch (Exception e) { _log($"Quick Share BT RFCOMM {phase} ({remoteMac}): {e.GetType().Name} ({e.HResult:X8})"); }
    }

    async Task AcceptProxyLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _txProxy.AcceptTcpClientAsync(ct); }
            catch (Exception e) when (ct.IsCancellationRequested || e is SocketException) { break; }
            _ = HandleProxyClientAsync(client, ct);
        }
    }

    async Task HandleProxyClientAsync(TcpClient client, CancellationToken ct)
    {
        using var tcp = client;
        tcp.NoDelay = true;
        tcp.SendBufferSize = 16384;
        tcp.ReceiveBufferSize = 16384;
        using var btSock = new StreamSocket();
        var net = tcp.GetStream();
        ulong btAddr;
        using var dial = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dial.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            // The proxy sends no payload until it receives the OK line.
            var line = new StringBuilder();
            var one = new byte[1];
            while (line.Length < 256)
            {
                if (await net.ReadAsync(one, dial.Token) == 0) return;
                if (one[0] == '\n') break;
                if (one[0] != '\r') line.Append((char)one[0]);
            }
            var parts = line.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || !parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase) ||
                !ConstantTimeEquals(parts[2], ProxyToken))
            {
                await net.WriteAsync("ERR unauthorized\n"u8.ToArray(), dial.Token);
                return;
            }
            if (!TryParseMac(parts[1], out btAddr))
            {
                await net.WriteAsync("ERR bad_mac\n"u8.ToArray(), dial.Token);
                return;
            }

            // Poll readability without posting an overlapped ReadAsync: cancelling a pending
            // Winsock WSARecv via CancelIoEx marks Socket.Connected = false in .NET and breaks
            // subsequent TcpClient.GetStream() calls with InvalidOperationException (0x80131509).
            using var monitor = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool peerClosed = false;
            async Task WatchForClientCloseAsync()
            {
                try
                {
                    while (!monitor.Token.IsCancellationRequested)
                    {
                        if (tcp.Client.Poll(0, SelectMode.SelectRead))
                        {
                            peerClosed = true; // EOF, reset, or protocol violation before OK.
                            dial.Cancel();
                            return;
                        }
                        await Task.Delay(50, monitor.Token);
                    }
                }
                catch (OperationCanceledException) when (monitor.IsCancellationRequested) { }
                catch (Exception e) when (e is SocketException or ObjectDisposedException)
                {
                    peerClosed = true;
                    dial.Cancel();
                }
            }

            var watching = WatchForClientCloseAsync();
            BluetoothDevice? device = null;
            IReadOnlyList<RfcommDeviceService> services = [];
            IDisposable? overrideOwner = null;
            IInputStream? btInput = null;
            IOutputStream? btOutput = null;
            Exception? dialError = null;
            try
            {
                try
                {
                    if (_dialOverride is not null)
                    {
                        (btInput, btOutput, overrideOwner) = await _dialOverride(btAddr, dial.Token);
                    }
                    else
                    {
                        device = await BluetoothDevice.FromBluetoothAddressAsync(btAddr).AsTask(dial.Token)
                            ?? throw new IOException("Bluetooth device unavailable");
                        var result = await device.GetRfcommServicesForIdAsync(
                            RfcommServiceId.FromUuid(NearbySharingRfcommUuid), BluetoothCacheMode.Uncached).AsTask(dial.Token);
                        services = result.Services;
                        var service = services.FirstOrDefault() ?? throw new IOException($"RFCOMM service unavailable ({result.Error})");
                        await btSock.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName, SocketProtectionLevel.PlainSocket)
                            .AsTask(dial.Token);
                        btInput = btSock.InputStream;
                        btOutput = btSock.OutputStream;
                    }
                }
                catch (Exception e) { dialError = e; }
                finally
                {
                    monitor.Cancel();
                    await watching;
                }

                if (peerClosed || ct.IsCancellationRequested) return;
                if (dialError is not null || btInput is null || btOutput is null)
                {
                    if (dialError is not null)
                        _log($"Quick Share BT RFCOMM dial failed: {dialError.Message} ({dialError.HResult:X8})");
                    await net.WriteAsync("ERR rfcomm_dial\n"u8.ToArray(), ct);
                    return;
                }

                var remoteMac = FormatMac(btAddr);
                await net.WriteAsync("OK\n"u8.ToArray(), ct);
                _log($"Quick Share BT RFCOMM connected -> {remoteMac}");
                await PumpBidirectionalAsync(btInput, btOutput, tcp, net, ct,
                    error => _log($"Quick Share BT RFCOMM stream ({remoteMac}): {error.GetType().Name} ({error.HResult:X8})"));
            }
            finally
            {
                overrideOwner?.Dispose();
                foreach (var service in services) service.Dispose();
                device?.Dispose();
            }
        }
        catch (Exception e) when (ct.IsCancellationRequested || e is OperationCanceledException or ObjectDisposedException or IOException) { }
        catch (Exception e) { _log($"Quick Share BT RFCOMM proxy: {e.GetType().Name}: {e.Message} ({e.HResult:X8})"); }
    }

    static async Task PumpBidirectionalAsync(
        IInputStream input,
        IOutputStream output,
        TcpClient tcp,
        NetworkStream net,
        CancellationToken ct,
        Action<Exception>? logError = null)
    {
        // Forward small handshake and BWU drain frames promptly over loopback.
        tcp.NoDelay = true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task ToTcpAsync()
        {
            var storage = new byte[16384].AsBuffer();
            while (true)
            {
                var data = await input.ReadAsync(storage, storage.Capacity, InputStreamOptions.Partial).AsTask(stop.Token);
                if (data.Length == 0) break;
                await net.WriteAsync(data.ToArray(), stop.Token);
            }

            // Frames written before EOF can drain before TCP receives its FIN.
            try { tcp.Client.Shutdown(SocketShutdown.Send); } catch (SocketException) { }
        }

        async Task ToBluetoothAsync()
        {
            var storage = new byte[16384];
            while (true)
            {
                int count = await net.ReadAsync(storage, stop.Token);
                if (count == 0) break;
                await output.WriteAsync(storage.AsBuffer(0, count)).AsTask(stop.Token);
                await output.FlushAsync().AsTask(stop.Token);
            }
        }

        var toTcp = ToTcpAsync();
        var toBluetooth = ToBluetoothAsync();
        var completed = await Task.WhenAny(toTcp, toBluetooth);
        if (!ct.IsCancellationRequested && completed.Exception?.GetBaseException() is { } error)
            logError?.Invoke(error);
        // WinRT's RFCOMM StreamSocket has no send-half shutdown. After EOF or
        // interrupted I/O, stop the other direction and let its owner close once.
        stop.Cancel();
        try { await Task.WhenAll(toTcp, toBluetooth); }
        catch (Exception) { } // A peer close or cancellation interrupts pending I/O.
    }

    // ------------------------------------------------------------------ BLE v2 GATT Server + Advertising

    async Task EnsureGattAdvAsync(bool extendedSupported, int version, CancellationToken ct)
    {
        if (_mediumAdv is not { } mediumAdv) return;
        if (extendedSupported && !PublisherIsActive(_extAdvPub))
        {
            StopPublisher(ref _extAdvPub);
            _extAdvPub = StartServiceDataPublisher(0xFEF3, mediumAdv, true, "extended");
        }

        if (_gatt is null)
        {
            var result = await GattServiceProvider.CreateAsync(CopresenceUuid).AsTask(ct);
            var provider = result.ServiceProvider;
            if (result.Error != BluetoothError.Success || provider is null)
                throw new IOException($"GATT service creation failed ({result.Error})");

            var slot = await provider.Service.CreateCharacteristicAsync(SlotUuid(0), new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read,
                ReadProtectionLevel = GattProtectionLevel.Plain,
                StaticValue = mediumAdv.AsBuffer(),
            }).AsTask(ct);
            if (slot.Error != BluetoothError.Success || slot.Characteristic is null)
                throw new IOException($"GATT slot creation failed ({slot.Error})");
            lock (_lock)
            {
                if (!_enabled || _radioYield || _disposed || version != _advVersion) return;
                _gatt = provider;
            }
        }

        lock (_lock)
        {
            if (!_enabled || _radioYield || _disposed || version != _advVersion) return;

            var status = _gatt.AdvertisementStatus;
            if (status != _lastGattStatus)
            {
                if (status != GattServiceProviderAdvertisementStatus.Created)
                    _log($"Quick Share BLE v2 GATT status: {status}");
                _lastGattStatus = status;
            }

            if (status is GattServiceProviderAdvertisementStatus.Created or
                          GattServiceProviderAdvertisementStatus.Stopped or
                          GattServiceProviderAdvertisementStatus.Aborted)
            {
                if (status == GattServiceProviderAdvertisementStatus.Aborted)
                    _gatt.StopAdvertising();
                _gatt.StartAdvertising(new GattServiceProviderAdvertisingParameters
                {
                    IsConnectable = true,
                    IsDiscoverable = true,
                    // A Nearby header directs the scanner back to the advertiser's
                    // GATT address, so the connectable provider must carry it.
                    ServiceData = BuildAdvertisementHeader(mediumAdv,
                        _extAdvPub?.Status == BluetoothLEAdvertisementPublisherStatus.Started).AsBuffer(),
                });
            }
        }
    }

    void StopGattAdv()
    {
        var gatt = _gatt;
        _gatt = null;
        _lastGattStatus = null;
        _mediumAdv = null;
        _publishedVersion = -1;
        if (gatt is not null) { try { gatt.StopAdvertising(); } catch { } }
        StopPublisher(ref _extAdvPub);
    }

    static bool PublisherIsActive(BluetoothLEAdvertisementPublisher? publisher) =>
        publisher?.Status is BluetoothLEAdvertisementPublisherStatus.Started or BluetoothLEAdvertisementPublisherStatus.Waiting;

    BluetoothLEAdvertisementPublisher? StartServiceDataPublisher(ushort uuid, ReadOnlySpan<byte> body, bool extended, string label)
    {
        try
        {
            var data = new byte[2 + body.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(data, uuid);
            body.CopyTo(data.AsSpan(2));
            var adv = new BluetoothLEAdvertisement();
            adv.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, data.AsBuffer()));
            var publisher = new BluetoothLEAdvertisementPublisher(adv) { UseExtendedAdvertisement = extended };
            publisher.StatusChanged += (_, e) =>
            {
                if (e.Status is BluetoothLEAdvertisementPublisherStatus.Started or BluetoothLEAdvertisementPublisherStatus.Aborted)
                    _log($"Quick Share BLE {label} status: {e.Status} (err={e.Error})");
            };
            publisher.Start();
            return publisher;
        }
        catch (Exception e)
        {
            SetRadioError($"Quick Share BLE {label} unavailable: {e.GetType().Name} ({e.HResult:X8})");
            return null;
        }
    }

    static void StopPublisher(ref BluetoothLEAdvertisementPublisher? publisher)
    {
        var previous = publisher;
        publisher = null;
        if (previous is not null) { try { previous.Stop(); } catch { } }
    }

    void StartFastInitPub()
    {
        lock (_lock)
        {
            if (!_enabled || !_looking || _radioYield || _disposed ||
                PublisherIsActive(_fastInitPub)) return;
            StopPublisher(ref _fastInitPub);
            _fastInitPub = StartServiceDataPublisher(0xFE2C, FastInitServiceData, false, "Fast Initiation");
        }
    }

    // ------------------------------------------------------------------ BLE v2 Scanner (Extended + GATT)

    void StartWatcher()
    {
        lock (_lock)
        {
            if (!_enabled || !_looking || _radioYield || _disposed ||
                _watcher?.Status == BluetoothLEAdvertisementWatcherStatus.Started) return;
            StopWatcher();
            try
            {
                var w = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active,
                    AllowExtendedAdvertisements = true,
                };
                w.Received += OnAdvertisementReceived;
                w.Stopped += OnWatcherStopped;
                w.Start();
                _watcher = w;
                _log($"Quick Share BLE scan {w.Status} (active, extended enabled)");
            }
            catch (Exception e) { _log($"Quick Share BLE scan unavailable: {e.GetType().Name}"); }
        }
    }

    void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs e) =>
        _log($"Quick Share BLE scan stopped ({sender.Status}, err={e.Error})");

    void StopWatcher()
    {
        BluetoothLEAdvertisementWatcher? w;
        lock (_lock) { w = _watcher; _watcher = null; }
        if (w is not null)
        {
            w.Received -= OnAdvertisementReceived;
            w.Stopped -= OnWatcherStopped;
            try { w.Stop(); } catch { }
        }
    }

    void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        ulong addr = args.BluetoothAddress;
        if (addr == 0) return;
        lock (_lock) { if (_disposed || !_enabled || !_looking || _radioYield || addr == _localBtAddr) return; }

        foreach (var sec in args.Advertisement.GetSectionsByType(0x16))
        {
            var buf = sec.Data;
            if (buf is null || buf.Length < 2) continue;
            var bytes = buf.ToArray();
            ushort uuid16 = (ushort)(bytes[0] | (bytes[1] << 8));

            if (uuid16 == 0xFE2C)
            {
                // Fast Initiation from a nearby phone -> wake up LAN mDNS burst immediately!
                if (bytes.Length >= 5 && bytes[2] == 0xFC && bytes[3] == 0x12 && bytes[4] == 0x8E)
                {
                    var now = DateTime.UtcNow;
                    bool logIt = false;
                    lock (_lock)
                    {
                        if ((now - _lastFastInitLog).TotalSeconds >= 15) { _lastFastInitLog = now; logIt = true; }
                    }
                    if (logIt) _log("Quick Share BLE Fast Initiation received (0xFE2C)");
                    _onNudge();
                }
            }
            else if (uuid16 == 0xFEF3)
            {
                var svcData = bytes.AsSpan(2);
                // 1) Try direct Extended Advertisement decode first
                if (TryParseMediumAdvertisement(svcData, out var directPeer, out string reason))
                {
                    ReportDiscoveredPeer(directPeer, "ext", addr);
                    continue;
                }

                if (!TryParseAdvertisementHeader(svcData, out int slots, out uint hash, out bool peerExtAdv))
                {
                    LogScanDiagnostic(addr, $"0xFEF3 parse rejected ({reason}; no Nearby header)", svcData);
                    continue;
                }

                // When both our adapter and the peer support BLE Extended Advertisements, the full
                // medium advertisement arrives passively via 0xFEF3 Extended Adv. Opening active GATT
                // connections on Windows resolves dual-mode phone RPAs via IRK and can trigger OS
                // link-key authentication / Bluetooth pairing prompts on stale bonds.
                bool localExtAdv;
                lock (_lock) localExtAdv = _extAdvSupported;
                if (!ShouldFetchGattSlots(localExtAdv, peerExtAdv))
                    continue;

                var addrType = args.BluetoothAddressType;
                var hdrKey = $"hdr:{hash:X8}";
                var addrKey = $"addr:{addr:X12}:{addrType}";
                var now = DateTime.UtcNow;
                if ((_gattCooldownUntil.TryGetValue(hdrKey, out var hdrUntil) && now < hdrUntil) ||
                    (_gattCooldownUntil.TryGetValue(addrKey, out var addrUntil) && now < addrUntil))
                    continue;
                if (_gattInFlight.TryAdd(hash, 1))
                    _ = FetchGattSlotsAsync(addr, addrType, slots, hash, hdrKey, addrKey);
            }
        }
    }

    internal static bool ShouldFetchGattSlots(bool localExtAdvSupported, bool peerExtAdvSupported) =>
        !localExtAdvSupported || !peerExtAdvSupported;

    internal static bool TryParseAdvertisementHeader(scoped ReadOnlySpan<byte> raw, out int slots, out uint hash) =>
        TryParseAdvertisementHeader(raw, out slots, out hash, out _);

    internal static bool TryParseAdvertisementHeader(scoped ReadOnlySpan<byte> raw, out int slots, out uint hash, out bool extendedSupported)
    {
        slots = 0;
        hash = 0;
        extendedSupported = false;
        Span<byte> decoded = stackalloc byte[18];
        if (raw.Length is 20 or 23 or 24)
        {
            var base64 = Encoding.ASCII.GetString(raw).Replace('-', '+').Replace('_', '/');
            if (base64.Length == 23) base64 += "=";
            if (!Convert.TryFromBase64String(base64, decoded, out int written) || written is not (15 or 17))
                return false;
            raw = decoded[..written];
        }
        if (raw.Length is not (15 or 17) || (raw[0] >> 5) != 2) return false;
        for (int i = 0; i < ServiceIdBloom.Length; i++)
            if ((raw[i + 1] & ServiceIdBloom[i]) != ServiceIdBloom[i]) return false;

        extendedSupported = (raw[0] & 0x10) != 0;
        slots = raw[0] & 0x0F;
        hash = BinaryPrimitives.ReadUInt32BigEndian(raw[11..]);
        return slots > 0;
    }

    void RecordGattCooldown(string key, TimeSpan ttl)
    {
        if (_gattCooldownUntil.Count > 256) _gattCooldownUntil.Clear();
        _gattCooldownUntil[key] = DateTime.UtcNow + ttl;
    }

    async Task FetchGattSlotsAsync(ulong bleAddr, BluetoothAddressType addrType, int numSlots, uint hash, string hdrKey, string addrKey)
    {
        bool acquired = false;
        bool anyRead = false;
        try
        {
            acquired = await _gattSem.WaitAsync(1500, _lifetime);
            if (!acquired) return;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            using var dev = await BluetoothLEDevice.FromBluetoothAddressAsync(bleAddr, addrType).AsTask(timeoutCts.Token);
            if (dev is null)
            {
                LogScanDiagnostic(bleAddr, "0xFEF3 GATT device unavailable");
                return;
            }

            var svcRes = await dev.GetGattServicesForUuidAsync(CopresenceUuid, BluetoothCacheMode.Cached).AsTask(timeoutCts.Token);
            if (svcRes.Status != GattCommunicationStatus.Success || svcRes.Services.Count == 0)
                svcRes = await dev.GetGattServicesForUuidAsync(CopresenceUuid, BluetoothCacheMode.Uncached).AsTask(timeoutCts.Token);
            if (svcRes.Status != GattCommunicationStatus.Success || svcRes.Services.Count == 0)
            {
                LogScanDiagnostic(bleAddr, $"0xFEF3 GATT Copresence service unavailable ({svcRes.Status})");
                return;
            }

            using var svc = svcRes.Services[0];
            for (int i = 1; i < svcRes.Services.Count; i++) svcRes.Services[i].Dispose();
            var chars = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Cached).AsTask(timeoutCts.Token);
            if (chars.Status != GattCommunicationStatus.Success || chars.Characteristics.Count == 0)
                chars = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(timeoutCts.Token);
            if (chars.Status != GattCommunicationStatus.Success) return;

            for (int slot = 0; slot < numSlots; slot++)
            {
                var uuid = SlotUuid(slot);
                var characteristic = chars.Characteristics.FirstOrDefault(c => c.Uuid == uuid);
                if (characteristic is null || characteristic.ProtectionLevel != GattProtectionLevel.Plain) continue;
                var valRes = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(timeoutCts.Token);
                if (valRes.Status != GattCommunicationStatus.Success || valRes.Value is null) continue;
                anyRead = true;
                var raw = valRes.Value.ToArray();
                if (TryParseMediumAdvertisement(raw, out var peer, out string reason))
                    ReportDiscoveredPeer(peer, "gatt", bleAddr);
                else
                    LogScanDiagnostic(bleAddr, $"0xFEF3 GATT slot {slot} parse rejected ({reason})", raw);
            }
            if (!anyRead) LogScanDiagnostic(bleAddr, "0xFEF3 GATT advertisement slots unreadable");
        }
        catch (Exception) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception e) { LogScanDiagnostic(bleAddr, $"0xFEF3 GATT fetch: {e.GetType().Name} ({e.HResult:X8})"); }
        finally
        {
            if (acquired && !_lifetime.IsCancellationRequested)
            {
                var cooldown = anyRead ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(30);
                RecordGattCooldown(hdrKey, cooldown);
                if (!anyRead) RecordGattCooldown(addrKey, cooldown);
            }
            if (acquired) _gattSem.Release();
            _gattInFlight.TryRemove(hash, out _);
        }
    }

    void LogScanDiagnostic(ulong addr, string message, ReadOnlySpan<byte> data = default)
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_scanDiagnostics.TryGetValue(addr, out var last) && (now - last).TotalSeconds < 60) return;
            if (_scanDiagnostics.Count >= 128)
            {
                foreach (var expired in _scanDiagnostics.Where(item => (now - item.Value).TotalSeconds >= 60).ToArray())
                    _scanDiagnostics.Remove(expired.Key);
                if (_scanDiagnostics.Count >= 128) return;
            }
            _scanDiagnostics[addr] = now;
        }
        string prefix = data.IsEmpty ? "" : $" prefix={Convert.ToHexString(data[..Math.Min(8, data.Length)])}";
        _log($"Quick Share BLE {FormatMac(addr)} {message}{prefix}");
    }

    internal static bool IsPublicRfcommPeer(BlePeer peer) =>
        peer.Name.Length > 0 && peer.Name != "(unnamed device)" && peer.BtMac.Length > 0;

    void ReportDiscoveredPeer(BlePeer peer, string via, ulong addr)
    {
        if (!IsPublicRfcommPeer(peer))
        {
            string reason = peer.Name.Length == 0 || peer.Name == "(unnamed device)"
                ? "no public name" : "no Classic address";
            LogScanDiagnostic(addr, $"0xFEF3 filtered ({reason}, id={peer.EndpointIdHex}, via={via})");
            return;
        }
        lock (_lock)
        {
            if (_disposed || !_enabled || !_looking || _radioYield) return;
            if (_endpointId.Length == 4 && string.Equals(peer.EndpointIdHex, Convert.ToHexString(_endpointId), StringComparison.OrdinalIgnoreCase))
                return;
            if (_localBtAddr != 0 && string.Equals(peer.BtMac, FormatMac(_localBtAddr), StringComparison.OrdinalIgnoreCase))
                return;
        }
        var now = DateTime.UtcNow;
        if (!_peerLogCache.TryGetValue(peer.EndpointIdHex, out var last) || (now - last).TotalSeconds >= 30)
        {
            if (_peerLogCache.Count > 64) _peerLogCache.Clear();
            _peerLogCache[peer.EndpointIdHex] = now;
            _log($"Quick Share BLE discovered: {peer.Name} (id={peer.EndpointIdHex}, bt={peer.BtMac}, via={via})");
        }
        _onPeer(peer);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _looking = false;
        }
        try { _cts.Cancel(); } catch { }
        try { _txProxy.Stop(); } catch { }
        // The radio loop owns its WinRT registrations. In-flight GATT reads
        // still release their managed semaphore after lifetime cancellation.
        _cts.Dispose();
        _gattSem.Dispose();
    }
}
