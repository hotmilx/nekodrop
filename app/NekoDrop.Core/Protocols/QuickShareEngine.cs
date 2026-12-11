// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>Common surface for out-of-process peer engines (Quick Share, Huawei Share).</summary>
/// <summary>The out-of-process bridge engines (Quick Share, Huawei Share).</summary>
public interface IBridgeEngine : IShareProtocol
{
    void SendFiles(string id, string peer, IEnumerable<string> files);
    void IShareProtocol.SendFiles(string id, string peer, IReadOnlyList<string> files) => SendFiles(id, peer, (IEnumerable<string>)files);
}

/// <summary>
/// An experimental IPv4 LAN protocol that runs out of process: a Python worker
/// beside nekodrop speaking JSON lines (peer, asked, incoming, stored, lost,
/// send) on stdout and taking look/answer/cancel/send/quit on stdin.
/// </summary>
public abstract class BridgeEngine : IBridgeEngine
{
    readonly object _gate = new();
    IBridgeWorker? _worker;
    bool _look;
    string _address = "", _name = "", _folder = "", _key = "";
    int _prefix;
    public event Action<JsonObject>? Event;
    public event Action<string>? Log;

    protected abstract string Label { get; }
    protected abstract string Folder { get; }
    protected abstract string Script { get; }
    /// <summary>Raised when the worker goes away, so its requests and sends end.</summary>
    public abstract string StoppedEvent { get; }
    protected abstract bool Enabled(Settings settings);
    protected virtual IEnumerable<string> ExtraArgs(int prefix) => [];
    protected virtual void Configure(ProcessStartInfo start) { }
    /// <summary>More of the worker's input: when it changes, the worker is restarted.</summary>
    protected virtual string StartKey(Settings settings) => "";
    /// <summary>Commands written right after the worker starts, before "look".</summary>
    protected virtual IEnumerable<JsonObject> StartCommands() => [];
    /// <summary>Starts the worker; third-party modules run it in a sandbox. Null when nothing started.</summary>
    protected virtual IBridgeWorker? StartWorker(ProcessStartInfo start, Settings settings) => ProcessWorker.Start(start);
    /// <summary>A line for the log from a derived engine.</summary>
    protected void Report(string line) => Log?.Invoke(line);
    /// <summary>A stderr line of the worker as it goes to the log.</summary>
    protected virtual string LogLine(string line) => line;
    /// <summary>Writes a command to the running worker (dropped when none runs).</summary>
    protected bool Post(JsonObject command) { lock (_gate) return Write(command); }
    /// <summary>Also started when the PC has no LAN address (then --address is empty).</summary>
    protected virtual bool RunsWithoutLan => false;
    /// <summary>When true, IP/prefix changes send {"do":"network",...} in place instead of restarting the worker.</summary>
    protected virtual bool SupportsDynamicNetwork => false;
    /// <summary>Folder that <see cref="Folder"/> is relative to.</summary>
    protected virtual string Root => AppContext.BaseDirectory;
    /// <summary>
    /// The program and the arguments before the common ones (--address, --name,
    /// --folder): by default the bundled Python running <see cref="Script"/>.
    /// Null when something is missing.
    /// </summary>
    protected virtual (string Program, string[] Args)? Launcher()
    {
        string python = Path.Combine(AppContext.BaseDirectory, "python", "python.exe");
        string script = Path.Combine(Root, Folder, Script);
        if (!File.Exists(python) || !File.Exists(script)) return null;
        // -X utf8: the pipes are UTF-8 on both ends. Without it Python used the
        // ANSI code page, so a Chinese device name reached the radar as GBK
        // read as UTF-8 (#208), and a non-ASCII path sent in was misread.
        // PYTHONIOENCODING would not do: -I ignores PYTHON* variables.
        return (python, ["-I", "-X", "utf8", "-u", script]);
    }
    /// <summary>An event from the worker on its way in; null drops it.</summary>
    protected virtual JsonObject? Incoming(JsonObject o) => o;
    /// <summary>A command on its way to the worker.</summary>
    protected virtual JsonObject Outgoing(JsonObject command) => command;

    // Hyper-V, WSL and VM switches are Ethernet too and a phone is never
    // behind one: skip them, as MtaEngine.PickLocalIpv4 does (#146).
    static bool IsVirtualAdapter(string description) =>
        description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("WSL", StringComparison.OrdinalIgnoreCase);

    static (string Address, int Prefix)? Address()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                    (n.Name == "nekodrop" || n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet) &&
                    !IsVirtualAdapter(n.Description))
                .Select(n => (Name: n.Name, Props: n.GetIPProperties()))
                .Where(n => n.Props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork &&
                                                             !g.Address.Equals(System.Net.IPAddress.Any)))
                .OrderBy(n => n.Name == "nekodrop" ? 0 : 1)
                .SelectMany(n => n.Props.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Where(a => { byte[] b = a.Address.GetAddressBytes(); return b[0] > 0 && b[0] < 224 &&
                    b[0] != 127 && !(b[0] == 169 && b[1] == 254); })
                .Select(a => ((string Address, int Prefix)?)(a.Address.ToString(), a.PrefixLength is > 0 and <= 32 ? a.PrefixLength : 24))
                .FirstOrDefault();
        }
        catch (NetworkInformationException) { return null; }
    }

    /// <summary>This PC's LAN address and prefix length, or null without one.</summary>
    protected virtual (string Address, int Prefix)? FindAddress() => Address();

    public void Apply(Settings settings)
    {
        lock (_gate)
        {
            var key = StartKey(settings); // also reads what RunsWithoutLan depends on
            var found = Enabled(settings) ? FindAddress() ?? (RunsWithoutLan ? ("", 0) : null) : null;
            if (found is { } next && _worker is { HasExited: false } &&
                _name == settings.DeviceName && _folder == settings.SaveFolder && _key == key)
            {
                if (_address == next.Address && _prefix == next.Prefix) return;
                if (SupportsDynamicNetwork)
                {
                    (_address, _prefix) = (next.Address, next.Prefix);
                    Write(new JsonObject { ["do"] = "network", ["address"] = next.Address, ["prefix"] = next.Prefix });
                    return;
                }
            }
            Stop();
            if (found is not { } here) return;
            if (Launcher() is not { } launch)
            { Log?.Invoke($"{Label} is unavailable in this build."); return; }
            var start = new ProcessStartInfo(launch.Program)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in launch.Args.Concat(["--address", here.Address, "--name", settings.DeviceName, "--folder", settings.SaveFolder])
                                .Concat(ExtraArgs(here.Prefix)))
                start.ArgumentList.Add(arg);
            Configure(start);
            try
            {
                var worker = StartWorker(start, settings);
                if (worker is null) return;
                _worker = worker;
                (_address, _prefix, _name, _folder, _key) = (here.Address, here.Prefix, settings.DeviceName, settings.SaveFolder, key);
                worker.Output += line =>
                {
                    if (!ReferenceEquals(_worker, worker)) return;
                    try { if (JsonNode.Parse(line) is JsonObject o && Incoming(o) is { } ev) Event?.Invoke(ev); }
                    catch (JsonException) { }
                };
                worker.Error += line => Log?.Invoke(LogLine(line));
                worker.Exited += () =>
                {
                    if (ReferenceEquals(_worker, worker)) Event?.Invoke(new JsonObject { ["event"] = StoppedEvent });
                };
                worker.BeginReading();
                foreach (var command in StartCommands()) Write(command);
                Write(new JsonObject { ["do"] = "look", ["on"] = _look });
            }
            catch (Exception e) { Log?.Invoke($"{Label} start: " + e.GetType().Name); Stop(); }
        }
    }

    bool Write(JsonObject command)
    {
        try
        {
            if (_worker is not { HasExited: false } worker) return false;
            worker.WriteLine(Outgoing(command).ToJsonString());
            return true;
        }
        catch (IOException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public void Look(bool on) { lock (_gate) { _look = on; Write(new() { ["do"] = "look", ["on"] = on }); } }
    public void Answer(string id, bool accept) { lock (_gate) Write(new() { ["do"] = "answer", ["id"] = id, ["accept"] = accept }); }
    public void Cancel(string id) { lock (_gate) Write(new() { ["do"] = "cancel", ["id"] = id }); }
    public virtual void SetRadioYield(bool yield) { }
    public virtual void NotifyServiceState(JsonObject state) { }
    public virtual void SendUrls(string id, string peer, IReadOnlyList<string> urls) => throw new NotSupportedException();
    protected static JsonObject SendCommand(string id, string peer, IEnumerable<string> files) => new()
    {
        ["do"] = "send", ["id"] = id, ["peer"] = peer,
        ["files"] = new JsonArray(files.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
    };
    protected void SendFailed(string id) =>
        Event?.Invoke(new() { ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = Label });
    public virtual void SendFiles(string id, string peer, IEnumerable<string> files)
    {
        lock (_gate)
            if (!Write(SendCommand(id, peer, files))) SendFailed(id);
    }

    void Stop()
    {
        if (_worker is not { } p) return;
        Write(new() { ["do"] = "quit" });
        _worker = null;
        try { if (!p.WaitForExit(1000)) p.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { p.Dispose(); }
        Event?.Invoke(new() { ["event"] = StoppedEvent });
    }

    public void Dispose() { lock (_gate) Stop(); }
}

/// <summary>Quick Share over LAN or Bluetooth RFCOMM.</summary>
public sealed class QuickShareEngine : IBridgeEngine
{
    readonly object _gate = new();
    readonly object _lifecycle = new();
    readonly HashSet<string> _activeTransfers = [];
    readonly Timer _networkTimer;
    readonly Func<string[]> _getAddresses;
    readonly Func<ProcessStartInfo, Process?> _launch;
    readonly bool _validateBundledFiles;
    sealed record WorkerSettings(string Name, string Folder);
    WorkerSettings? _requested, _running;
    CancellationTokenSource? _retry;
    QuickShareBluetooth? _bt;
    Process? _worker;
    bool _look, _discoverable = true, _radioYield, _disposed;
    string _address = "";
    int _failures;
    long _startedAt;
    public const string Protocol = "quickshare";
    public static bool IsPeer(string id) => id.StartsWith("qs:", StringComparison.Ordinal);
    public static bool IsRequest(string id) => id.StartsWith("qr:", StringComparison.Ordinal);
    public event Action<JsonObject>? Event;
    public event Action<string>? Log;

    internal bool HasBluetoothForTest { get { lock (_gate) return _bt is not null; } }

    public QuickShareEngine() : this(Addresses, Process.Start, validateBundledFiles: true) { }

    internal QuickShareEngine(Func<string[]> addresses, Func<ProcessStartInfo, Process?> launch,
        bool validateBundledFiles = false)
    {
        _getAddresses = addresses;
        _launch = launch;
        _validateBundledFiles = validateBundledFiles;
        _networkTimer = new Timer(_ => Reconcile());
    }

    void OnBlePeer(QuickShareBluetooth.BlePeer p)
    {
        lock (_gate)
        {
            if (!_look || _radioYield || p.Name.Length == 0 || p.BtMac.Length == 0) return;
            Write(new JsonObject
            {
                ["do"] = "ble_peer",
                ["endpoint_id"] = p.EndpointIdHex,
                ["name"] = p.Name,
                ["type"] = p.DeviceType,
                ["bt_mac"] = p.BtMac,
            });
        }
    }

    void OnBleNudge()
    {
        lock (_gate) Write(new JsonObject { ["do"] = "nudge" });
    }

    static bool IsVirtualAdapter(NetworkInterface n)
    {
        if (string.Equals(n.Name, "nekodrop", StringComparison.OrdinalIgnoreCase)) return false;
        string text = n.Name + " " + n.Description;
        foreach (string token in new[] { "vEthernet", "Hyper-V", "WSL", "VirtualBox", "VMware",
                                         "ZeroTier", "OpenVPN", "WireGuard", "Tailscale", "TAP-Windows", "Virtual" })
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static int AdapterPriority(NetworkInterface n)
    {
        if (string.Equals(n.Name, "nekodrop", StringComparison.OrdinalIgnoreCase)) return 2;
        if (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet) return 0;
        return 1;
    }

    static int InterfaceIndex(IPInterfaceProperties props)
    {
        try { return props.GetIPv4Properties()?.Index ?? int.MaxValue; }
        catch (NetworkInformationException) { return int.MaxValue; }
    }

    static string[] Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && !IsVirtualAdapter(n) &&
                    (string.Equals(n.Name, "nekodrop", StringComparison.OrdinalIgnoreCase) ||
                     n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet))
                .Select(n => (Nic: n, Props: n.GetIPProperties()))
                .Where(x => x.Props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork &&
                                                              !g.Address.Equals(System.Net.IPAddress.Any)))
                .OrderBy(x => AdapterPriority(x.Nic))
                .ThenBy(x => InterfaceIndex(x.Props))
                .SelectMany(x => x.Props.UnicastAddresses)
                .Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Where(a => { byte[] b = a.GetAddressBytes(); return b[0] > 0 && b[0] < 224 &&
                    b[0] != 127 && !(b[0] == 169 && b[1] == 254); })
                .Select(a => a.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    public void Apply(Settings settings)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _discoverable = settings.Discoverable;
            _bt?.SetDiscoverable(_discoverable);
            WorkerSettings? requested = settings.QuickShareOn ? new(settings.DeviceName, settings.SaveFolder) : null;
            if (_requested != requested)
            {
                _requested = requested;
                CancelRetryLocked();
                _failures = 0;
            }
            if (_requested is null && _worker is null && _bt is null) return;
            _networkTimer.Change(0, Timeout.Infinite);
        }
    }

    public void RefreshNetwork()
    {
        lock (_gate)
        {
            if (!_disposed && _requested is not null)
                _networkTimer.Change(400, Timeout.Infinite);
        }
    }

    // Lifecycle transitions (stop/start/dispose) serialize under _lifecycle so port 53318
    // is released before a replacement worker binds, while _gate is only held for fast
    // in-memory state updates (never across Process.Dispose / WaitForExit).
    void Reconcile()
    {
        lock (_lifecycle)
        {
            WorkerSettings? settings;
            lock (_gate)
            {
                if (_disposed) return;
                settings = _requested;
                if (settings is null)
                {
                    _networkTimer.Change(Timeout.Infinite, Timeout.Infinite);
                }
                else if (_retry is not null)
                {
                    return;
                }
            }
            if (settings is null)
            {
                StopWorker("disabled", disposeBluetooth: true);
                return;
            }
            try
            {
                string address = string.Join(",", _getAddresses());
                string stopReason;
                lock (_gate)
                {
                    if (_disposed || _requested != settings || _retry is not null) return;
                    if (_worker is not null && _running == settings &&
                        (_address == address || _activeTransfers.Count > 0))
                        return;
                    stopReason = _running == settings ? "network addresses changed" : "settings changed";
                }
                StopWorker(stopReason);
                StartWorker(settings, address);
            }
            catch (Exception e)
            {
                Log?.Invoke($"Quick Share worker start failed: {e.GetType().Name}: {e.Message}");
                StopWorker("start failed");
                lock (_gate) ScheduleRetryLocked();
            }
        }
    }

    void StartWorker(WorkerSettings settings, string address)
    {
        string root = AppContext.BaseDirectory;
        string script = Path.Combine(root, "quickshare", "quickshare-bridge.py");
        string python = Path.Combine(root, "python", "python.exe");
        if (_validateBundledFiles && (!File.Exists(python) || !File.Exists(script)))
        {
            Log?.Invoke("Quick Share is unavailable in this build.");
            return;
        }

        QuickShareBluetooth? bt;
        lock (_gate)
        {
            if (_disposed || _requested != settings || _retry is not null) return;
            bt = _bt;
        }
        if (bt is null)
        {
            var created = new QuickShareBluetooth(OnBlePeer, OnBleNudge, msg => Log?.Invoke(msg));
            bool keep = false;
            lock (_gate)
            {
                if (!_disposed && _requested == settings && _retry is null)
                {
                    _bt = bt = created;
                    created.SetDiscoverable(_discoverable);
                    created.SetLooking(_look);
                    created.SetRadioYield(_radioYield);
                    keep = true;
                }
            }
            if (!keep) { created.Dispose(); return; }
            bt = created;
        }

        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        // -X utf8: the pipes are UTF-8 on both ends; -I ignores PYTHONIOENCODING (#208).
        foreach (var arg in new[] { "-I", "-X", "utf8", "-u", script, "--name", settings.Name, "--folder", settings.Folder,
                                    "--bt-proxy", bt.ProxyPort.ToString() })
            start.ArgumentList.Add(arg);
        start.Environment["NEKODROP_QUICKSHARE_BT_TOKEN"] = bt.ProxyToken;
        if (address.Length > 0)
        {
            start.ArgumentList.Add("--address");
            start.ArgumentList.Add(address);
        }

        Process worker = _launch(start) ?? throw new IOException("Python worker process did not start");
        bool aborted = false;
        lock (_gate)
        {
            if (_disposed || _requested != settings || _retry is not null)
            {
                aborted = true;
            }
            else
            {
                _worker = worker;
                _running = settings;
                _address = address;
                _startedAt = Stopwatch.GetTimestamp();
            }
        }
        if (aborted)
        {
            TeardownDetached(worker, "launch superseded");
            return;
        }
        Log?.Invoke($"Quick Share worker started (PID {worker.Id}, LAN={DisplayAddresses(address)})");
        worker.OutputDataReceived += (_, e) => OnWorkerOutput(worker, settings, e.Data);
        worker.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log?.Invoke(e.Data); };
        // Never acquire locks inline on Process.CompletionCallback; Process.Dispose waits for it.
        worker.Exited += (_, _) => ThreadPool.QueueUserWorkItem(_ => OnWorkerExited(worker));
        worker.BeginOutputReadLine();
        worker.BeginErrorReadLine();
        worker.EnableRaisingEvents = true;
        lock (_gate)
        {
            if (ReferenceEquals(_worker, worker))
            {
                WriteTo(worker, new JsonObject { ["do"] = "look", ["on"] = _look });
                WriteTo(worker, new JsonObject { ["do"] = "radio_yield", ["on"] = _radioYield });
            }
        }
    }

    void OnWorkerOutput(Process worker, WorkerSettings settings, string? line)
    {
        if (line is null) return;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject o) return;
            bool shouldRefresh = false;
            JsonObject? forward = null;
            lock (_gate)
            {
                if (!ReferenceEquals(_worker, worker)) return;
                switch ((string?)o["event"])
                {
                    case "qs-bt-ready":
                        int port = (int?)o["port"] ?? 0;
                        string epHex = (string?)o["endpoint_id"] ?? "";
                        if (port is > 0 and <= 65535 && epHex.Length == 8)
                        {
                            _bt?.Configure(true, settings.Name, Convert.FromHexString(epHex), port);
                            Log?.Invoke($"Quick Share worker ready (PID {worker.Id}, BT ingress={port})");
                        }
                        return;
                    case "qs-transfer-active":
                        if ((string?)o["id"] is { } active) _activeTransfers.Add(active);
                        return;
                    case "qs-transfer-idle":
                        if ((string?)o["id"] is { } idle && _activeTransfers.Remove(idle) &&
                            _activeTransfers.Count == 0)
                            shouldRefresh = true;
                        break;
                    default:
                        forward = o;
                        break;
                }
            }
            if (shouldRefresh) RefreshNetwork();
            if (forward is not null) Event?.Invoke(forward);
        }
        catch (Exception e) { Log?.Invoke($"Quick Share worker output: {e.GetType().Name}"); }
    }

    void OnWorkerExited(Process worker)
    {
        string name;
        int pid = 0;
        int? exitCode = null;
        string lan;
        lock (_gate)
        {
            if (!ReferenceEquals(_worker, worker)) return;
            try { pid = worker.Id; exitCode = worker.ExitCode; } catch (Exception) { }
            lan = DisplayAddresses(_address);
            if (Stopwatch.GetElapsedTime(_startedAt) >= TimeSpan.FromSeconds(30)) _failures = 0;
            _worker = null;
            name = _running?.Name ?? _requested?.Name ?? "";
            _running = null;
            _activeTransfers.Clear();
            _bt?.Configure(false, name);
            ScheduleRetryLocked();
        }
        Log?.Invoke($"Quick Share worker exited (PID {pid}, code {exitCode?.ToString() ?? "?"}, LAN={lan})");
        TeardownDetached(worker, "worker exited");
    }

    static string DisplayAddresses(string addresses) => addresses.Length == 0 ? "none" : addresses;

    void ScheduleRetryLocked()
    {
        if (_disposed || _requested is null || _retry is not null) return;
        int seconds = Math.Min(30, 1 << Math.Min(_failures++, 5));
        var retry = _retry = new CancellationTokenSource();
        Log?.Invoke($"Quick Share worker retry in {seconds}s");
        _ = RetryAsync(retry, TimeSpan.FromSeconds(seconds));
    }

    async Task RetryAsync(CancellationTokenSource retry, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, retry.Token).ConfigureAwait(false);
            bool run;
            lock (_gate)
            {
                run = ReferenceEquals(_retry, retry);
                if (run) _retry = null;
            }
            if (run) Reconcile();
        }
        catch (OperationCanceledException) { }
        finally { retry.Dispose(); }
    }

    void CancelRetryLocked()
    {
        var retry = _retry;
        _retry = null;
        retry?.Cancel();
    }

    bool Write(JsonObject command) => _worker is { } worker && WriteTo(worker, command);

    static bool WriteTo(Process worker, JsonObject command)
    {
        try
        {
            if (worker.HasExited) return false;
            worker.StandardInput.WriteLine(command.ToJsonString());
            worker.StandardInput.Flush();
            return true;
        }
        catch (IOException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public void Look(bool on)
    {
        lock (_gate)
        {
            _look = on;
            Write(new() { ["do"] = "look", ["on"] = on });
            _bt?.SetLooking(on);
        }
    }

    public void SetRadioYield(bool yield)
    {
        lock (_gate)
        {
            if (_radioYield == yield) return;
            _radioYield = yield;
            _bt?.SetRadioYield(yield);
            Write(new() { ["do"] = "radio_yield", ["on"] = yield });
        }
    }

    public void Answer(string id, bool accept) { lock (_gate) Write(new() { ["do"] = "answer", ["id"] = id, ["accept"] = accept }); }
    public void Cancel(string id) { lock (_gate) Write(new() { ["do"] = "cancel", ["id"] = id }); }
    public void SendFiles(string id, string peer, IEnumerable<string> files)
    {
        bool ok;
        lock (_gate)
            ok = Write(new() { ["do"] = "send", ["id"] = id, ["peer"] = peer,
                               ["files"] = new JsonArray(files.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()) });
        if (!ok)
            Event?.Invoke(new() { ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = "Quick Share" });
    }

    void IShareProtocol.SendUrls(string id, string peer, IReadOnlyList<string> urls) => SendUrls(id, peer, (IEnumerable<string>)urls);
    public void SendUrls(string id, string peer, IEnumerable<string> urls)
    {
        bool ok;
        lock (_gate)
            ok = Write(new() { ["do"] = "send", ["id"] = id, ["peer"] = peer,
                               ["urls"] = new JsonArray(urls.Select(u => (JsonNode?)JsonValue.Create(u)).ToArray()) });
        if (!ok)
            Event?.Invoke(new() { ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = "Quick Share" });
    }

    void StopWorker(string reason, bool disposeBluetooth = false)
    {
        Process? worker;
        QuickShareBluetooth? bt = null;
        lock (_gate)
        {
            worker = _worker;
            _worker = null;
            if (disposeBluetooth)
            {
                bt = _bt;
                _bt = null;
            }
            else
            {
                _bt?.Configure(false, _running?.Name ?? _requested?.Name ?? "");
            }
            _running = null;
            _activeTransfers.Clear();
        }
        TeardownDetached(worker, reason);
        bt?.Dispose();
    }

    void TeardownDetached(Process? worker, string reason)
    {
        if (worker is null) return;
        int pid = 0;
        try { pid = worker.Id; } catch (Exception) { }
        Log?.Invoke($"Quick Share worker stopping (PID {pid}, {reason})");
        WriteTo(worker, new() { ["do"] = "quit" });
        try
        {
            if (!worker.HasExited && !worker.WaitForExit(1000))
            {
                worker.Kill(entireProcessTree: true);
                worker.WaitForExit(1000);
            }
        }
        catch (Exception e) { Log?.Invoke($"Quick Share worker stop failed: {e.GetType().Name}: {e.Message}"); }
        finally
        {
            try { worker.Dispose(); } catch (Exception) { }
        }
        Event?.Invoke(new JsonObject { ["event"] = "qs-stopped" });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _requested = null;
            CancelRetryLocked();
            _networkTimer.Dispose();
        }
        lock (_lifecycle)
        {
            StopWorker("application exit", disposeBluetooth: true);
        }
    }
}

/// <summary>
/// Experimental Huawei Share on the LAN, on anDrop's Huawei runtime (GPL-3.0,
/// https://github.com/TakeruF/androp) adapted to Windows in its own worker.
/// </summary>
public sealed class HuaweiShareEngine : BridgeEngine
{
    public const string Protocol = "huawei";
    public static bool IsPeer(string id) => id.StartsWith("hw:", StringComparison.Ordinal);
    public static bool IsRequest(string id) => id.StartsWith("hr:", StringComparison.Ordinal);
    protected override string Label => "Huawei Share";
    protected override string Folder => "huaweishare";
    protected override string Script => "huaweishare-bridge.py";
    public override string StoppedEvent => "hw-stopped";
    protected override bool Enabled(Settings settings) => settings.HuaweiShareOn;
    protected override IEnumerable<string> ExtraArgs(int prefix) => ["--prefix", prefix.ToString()];
    protected override void Configure(ProcessStartInfo start) =>
        start.Environment["NEKODROP_LANG"] = L.Code.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";
}
