// SPDX-License-Identifier: GPL-2.0-only
using System.Globalization;
using System.Management;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace NekoDrop.FlClashLink;

internal sealed class Controller : IDisposable
{
    readonly int _port;
    readonly string? _pipeName;
    readonly string _corePath;
    readonly string? _helper;
    readonly string? _helperImage;
    readonly HttpClient client;

    public static Controller ForFlClash(string secret, int port = 9090)
    {
        const string helper = "FlClashHelperService";
        string image = HelperImage(helper) ?? throw new IOException("Cannot locate the FlClash helper.");
        return new Controller(port, Path.Combine(Path.GetDirectoryName(image)!, "FlClashCore.exe"), secret);
    }

    public Controller(int port, string corePath, string secret) : this(port, corePath, secret, null) { }

    internal Controller(string pipeName, string corePath) : this(0, corePath, null, pipeName) { }

    Controller(int port, string corePath, string? secret, string? pipeName)
    {
        if (pipeName is null && (string.IsNullOrWhiteSpace(secret) || secret.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
            throw new ArgumentException("A nonempty controller bearer token is required.");
        _port = port;
        _pipeName = pipeName;
        _corePath = corePath;
        var core = Path.GetFileName(corePath);
        var install = Path.GetDirectoryName(corePath);
        var helper = core.ToLowerInvariant() switch
        {
            "flclashcore.exe" => "FlClashHelperService",
            "verge-mihomo.exe" or "verge-mihomo-alpha.exe" => "clash_verge_service",
            _ => null,
        };
        if (helper is not null && HelperImage(helper) is { } image)
        {
            var helperFolder = Path.GetDirectoryName(image)!;
            var helperInstall = helper == "clash_verge_service" && Path.GetFileName(helperFolder) == "resources"
                ? Path.GetDirectoryName(helperFolder) : helperFolder;
            if (string.Equals(install, helperInstall, StringComparison.OrdinalIgnoreCase))
            {
                _helper = helper;
                _helperImage = image;
            }
        }
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectCallback = pipeName is null ? Connect : ConnectPipe, PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        client = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{(pipeName is null ? port : 80)}/"),
                                           Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024 };
        if (secret is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
    }

    public async Task<string> GetInterface(CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync("configs", cancellationToken);
        CheckStatus(response);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        if (!json.RootElement.TryGetProperty("interface-name", out var name) || name.ValueKind != JsonValueKind.String)
            throw new UnsupportedControllerException();
        return name.GetString()!;
    }

    public async Task SetInterface(string name, CancellationToken cancellationToken)
    {
        using var body = JsonContent.Create(new Dictionary<string, string> { ["interface-name"] = name });
        using var response = await client.PatchAsync("configs", body, cancellationToken);
        CheckStatus(response);
    }

    static void CheckStatus(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The FlClash controller returned HTTP {(int)response.StatusCode}.");
    }

    async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        if (context.DnsEndPoint.Host != "127.0.0.1" || context.DnsEndPoint.Port != _port)
            throw new IOException("Unexpected controller endpoint.");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, _port, cancellationToken);
            await VerifyPeer(socket, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    async ValueTask<Stream> ConnectPipe(SocketsHttpConnectionContext context, CancellationToken token)
    {
        // The controller is already hosted by the proxy. Confirm its owner
        // before sending any HTTP requests across the local pipe.
        var pipe = new NamedPipeClientStream(".", _pipeName!, PipeDirection.InOut, PipeOptions.Asynchronous,
                                            TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(600, token);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) || !TrustedCore(pid))
                throw new IOException("Cannot verify the proxy core serving this pipe.");
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    // This is the accepted server socket, not a listener which could exit and be replaced.
    // SocketsHttpHandler sends the HTTP headers only after this callback returns a stream.
    async Task VerifyPeer(Socket socket, CancellationToken cancellationToken)
    {
        if (socket.LocalEndPoint is not IPEndPoint local || socket.RemoteEndPoint is not IPEndPoint remote ||
            !remote.Address.Equals(IPAddress.Loopback) || !local.Address.Equals(IPAddress.Loopback))
            throw new IOException("The controller connection is not IPv4 loopback.");
        int pid = 0;
        for (int i = 0; i < 5 && pid == 0; ++i)
        {
            pid = PeerPid(remote.Port, local.Port);
            if (pid == 0 && i < 4) await Task.Delay(20, cancellationToken);
        }
        if (pid == 0 || !TrustedCore(pid) || PeerPid(remote.Port, local.Port) != pid)
            throw new IOException("Cannot verify the FlClash core serving this connection.");
        cancellationToken.ThrowIfCancellationRequested();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TcpRow { public uint State, Address, Port, PeerAddress, PeerPort; public int Pid; }

    static int PeerPid(int serverPort, int clientPort)
    {
        const uint ipv4 = 2, allOwnerPids = 5, established = 5, loopback = 0x0100007f;
        int size = 0;
        uint error = GetExtendedTcpTable(IntPtr.Zero, ref size, false, ipv4, allOwnerPids, 0);
        for (int attempt = 0; error == 122 && size > 0 && attempt < 4; ++attempt)
        {
            int capacity = size;
            IntPtr data = Marshal.AllocHGlobal(capacity);
            try
            {
                error = GetExtendedTcpTable(data, ref size, false, ipv4, allOwnerPids, 0);
                if (error != 0) continue;
                int count = Marshal.ReadInt32(data), stride = Marshal.SizeOf<TcpRow>();
                if (count < 0 || count > (capacity - sizeof(int)) / stride) return 0;
                for (int i = 0; i < count; ++i)
                {
                    var row = Marshal.PtrToStructure<TcpRow>(data + sizeof(int) + i * stride);
                    if (row.State == established && row.Address == loopback && row.PeerAddress == loopback &&
                        NetworkPort(row.Port) == serverPort && NetworkPort(row.PeerPort) == clientPort)
                        return row.Pid;
                }
            }
            finally { Marshal.FreeHGlobal(data); }
        }
        return 0;
    }

    static int NetworkPort(uint p) => (int)((p & 255) << 8 | (p >> 8 & 255));

    bool TrustedCore(int pid)
    {
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (!process.IsInvalid)
        {
            var image = new StringBuilder(32768);
            int length = image.Capacity;
            if (!QueryFullProcessImageNameW(process, 0, image, ref length) ||
                !string.Equals(Path.GetFullPath(image.ToString()), _corePath, StringComparison.OrdinalIgnoreCase))
                return false;
            if (OpenProcessToken(process, 8, out var token)) // TOKEN_QUERY
                using (token)
                using (var other = new WindowsIdentity(token.DangerousGetHandle()))
                using (var self = WindowsIdentity.GetCurrent())
                    if (other.User is { } owner && self.User?.Equals(owner) == true) return true;
        }

        // With the Windows helper, the core runs as SYSTEM. A standard account can read
        // Win32_Process metadata but cannot open that process, even for limited queries.
        if (_helper is null || _helperImage is null) return false;
        int helper = RunningHelperPid(_helper);
        if (helper <= 0 || helper == pid) return false;
        var rows = ProcessInfo(pid, helper);
        return rows.TryGetValue(pid, out var core) && rows.TryGetValue(helper, out var parent) &&
               core.Name.Equals(Path.GetFileName(_corePath), StringComparison.OrdinalIgnoreCase) &&
               parent.Name.Equals(Path.GetFileName(_helperImage), StringComparison.OrdinalIgnoreCase) &&
               core.Parent == helper && core.Session == 0 && parent.Session == 0 &&
               core.Created >= parent.Created && RunningHelperPid(_helper) == helper;
    }

    // The registered service image anchors the installation directory; a basename supplied
    // by an arbitrary user process is insufficient. An unquoted path with spaces is ambiguous.
    internal static string? HelperImage(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service);
        if (key?.GetValue("ImagePath") is not string command) return null;
        command = command.Trim();
        string path;
        if (command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            if (end < 0) return null;
            path = command[1..end];
        }
        else path = command.Split(' ', '\t')[0];
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            !Path.GetFileName(path).Equals(service.Replace('_', '-') + ".exe", StringComparison.OrdinalIgnoreCase)) return null;
        return Path.GetFullPath(path);
    }

    sealed record ProcessRow(string Name, int Parent, int Session, DateTime Created);
    static Dictionary<int, ProcessRow> ProcessInfo(int pid, int helper)
    {
        var result = new Dictionary<int, ProcessRow>();
        using var searcher = new ManagementObjectSearcher(
            @"root\cimv2",
            $"SELECT ProcessId,Name,ParentProcessId,SessionId,CreationDate FROM Win32_Process WHERE ProcessId={pid} OR ProcessId={helper}");
        using var rows = searcher.Get();
        foreach (ManagementBaseObject row in rows)
        {
            using (row)
            {
                if (row["CreationDate"] is not string date || date.Length != 25 ||
                    !int.TryParse(date[21..], CultureInfo.InvariantCulture, out int offset) ||
                    !DateTime.TryParseExact(date[..21], "yyyyMMddHHmmss.ffffff", CultureInfo.InvariantCulture,
                                            DateTimeStyles.None, out var created))
                    continue;
                if (row["Name"] is not string name) continue;
                result[Convert.ToInt32(row["ProcessId"], CultureInfo.InvariantCulture)] = new ProcessRow(
                    name,
                    Convert.ToInt32(row["ParentProcessId"], CultureInfo.InvariantCulture),
                    Convert.ToInt32(row["SessionId"], CultureInfo.InvariantCulture),
                    created.AddMinutes(-offset));
            }
        }
        return result;
    }

    static int RunningHelperPid(string name)
    {
        var manager = OpenSCManagerW(null, null, 1); // SC_MANAGER_CONNECT
        if (manager == IntPtr.Zero) return 0;
        try
        {
            var service = OpenServiceW(manager, name, 4); // SERVICE_QUERY_STATUS
            if (service == IntPtr.Zero) return 0;
            try
            {
                var status = new byte[36]; // SERVICE_STATUS_PROCESS: nine DWORDs
                if (!QueryServiceStatusEx(service, 0, status, status.Length, out _) ||
                    BitConverter.ToUInt32(status, 4) != 4) return 0; // SERVICE_RUNNING
                return BitConverter.ToInt32(status, 28);
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, uint family, uint kind, uint reserved);
    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);
    [DllImport("advapi32.dll")]
    static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr OpenSCManagerW(string? host, string? db, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll")]
    static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, [Out] byte[] status, int size, out int needed);
    [DllImport("advapi32.dll")]
    static extern bool CloseServiceHandle(IntPtr handle);

    public void Dispose() => client.Dispose();
}

sealed class UnsupportedControllerException() : IOException("The controller does not expose interface-name.");
