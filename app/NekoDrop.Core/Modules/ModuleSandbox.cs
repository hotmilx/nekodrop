// SPDX-License-Identifier: GPL-2.0-only
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NekoDrop;

/// <summary>
/// Runs a third-party module in a Windows AppContainer, the sandbox UWP apps use.
/// The container has no access to the user's files or the network by default.
/// nekodrop opens only what the module's permissions name (docs/PLUGINS.md):
/// <list type="bullet">
/// <item>its own <c>--data</c> folder, read and write (always);</item>
/// <item>the save folder, read and write (<c>receive-files</c>; files it receives go there);</item>
/// <item>the local network (<c>lan</c>, also <c>send-files</c> / <c>receive-files</c>: a share
/// protocol talks to devices nearby), the internet (<c>internet</c>);</item>
/// <item>the files the user sends with it, read only, until the send ends (<see cref="SentFileAccess"/>);</item>
/// <item>Windows' Wi-Fi API (<c>wifi</c>), programs on this PC over loopback (<c>local-apps</c>).</item>
/// </list>
/// The install folder is readable (Setup grants ALL APPLICATION PACKAGES read), so
/// nekodrop's Python and the module's own files load. A job object ends the module
/// and everything it started when nekodrop goes. If the container cannot be made,
/// the module does not run: there is no unsandboxed fallback.
/// </summary>
public static class ModuleSandbox
{
    /// <summary>Capability SIDs (well-known).</summary>
    const string InternetClient = "S-1-15-3-1";
    const string InternetClientServer = "S-1-15-3-2";
    const string PrivateNetworkClientServer = "S-1-15-3-3";
    /// <summary>DeriveCapabilitySidsFromName("wiFiControl"): Windows.Devices.WiFi.</summary>
    const string WiFiControl = "S-1-15-3-1024-1435741670-739137367-1743980217-3651543328-1944853929-2879019864-2752253861-3176136090";

    /// <summary>The container name of a module: stable, at most 64 characters.</summary>
    public static string ContainerName(string moduleId)
    {
        var name = "nekodrop.module." + moduleId;
        if (name.Length <= 64) return name;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(moduleId)))[..16].ToLowerInvariant();
        return "nekodrop.module." + moduleId[..(64 - 17 - hash.Length)] + "." + hash;
    }

    /// <summary>The container's SID ("S-1-15-2-…"), the same every time for a module.</summary>
    public static string ContainerSid(string moduleId)
    {
        int hr = DeriveAppContainerSidFromAppContainerName(ContainerName(moduleId), out var sid);
        if (hr != 0) throw new Win32Exception(hr, "could not derive the container SID");
        try { return SidString(sid); }
        finally { FreeSid(sid); }
    }

    /// <summary>The capabilities a manifest's permissions grant.</summary>
    public static string[] Capabilities(PluginManifest m) => Capabilities(m.Has);

    /// <summary>
    /// The same for the permissions still allowed (<see cref="PluginBridgeEngine.Allows"/>).
    /// On a network Windows calls public (its default for a new Wi-Fi) the private-network
    /// capability reaches nothing: there the LAN counts as the internet. A module without
    /// the internet permission gets the internet capability only with a firewall rule that
    /// keeps it to local addresses (<paramref name="keptToLan"/>, <see cref="ModuleFirewall"/>).
    /// </summary>
    public static string[] Capabilities(Func<string, bool> has, bool keptToLan = false)
    {
        var caps = new List<string>();
        bool lan = has(PluginPermissions.Lan) || has(PluginPermissions.SendFiles) || has(PluginPermissions.SendUrls) || has(PluginPermissions.ReceiveFiles);
        if (lan) caps.Add(PrivateNetworkClientServer);
        if (has(PluginPermissions.Internet)) caps.Add(InternetClient);
        if (lan && (has(PluginPermissions.Internet) || keptToLan)) caps.Add(InternetClientServer);
        if (has(PluginPermissions.Wifi)) caps.Add(WiFiControl);
        return [.. caps];
    }

    /// <summary>Opens or closes 127.0.0.1 for a module's container (permission local-apps). Needs administrator rights.</summary>
    public static bool SetLoopback(string moduleId, bool on)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "CheckNetIsolation.exe"))
        { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "LoopbackExempt", on ? "-a" : "-d", "-p=" + ContainerSid(moduleId) }) start.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(start);
            return p is not null && p.WaitForExit(15000) && p.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }
    }

    /// <summary>
    /// Starts <paramref name="start"/> (program, arguments, working folder) in the
    /// module's container. <paramref name="writable"/> are the folders it may write.
    /// </summary>
    public static SandboxWorker Start(string moduleId, IReadOnlyList<string> capabilities, ProcessStartInfo start, IReadOnlyList<string> writable)
    {
        var name = ContainerName(moduleId);
        int hr = CreateAppContainerProfile(name, "nekodrop module " + moduleId, "A nekodrop module (" + moduleId + ")", IntPtr.Zero, 0, out var sid);
        if (hr == unchecked((int)0x800700B7)) // HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)
        {
            hr = DeriveAppContainerSidFromAppContainerName(name, out sid);
            if (hr != 0) throw new Win32Exception(hr, "could not derive the container SID");
        }
        else if (hr != 0) throw new Win32Exception(hr, "could not create the module's sandbox");

        var capSids = new List<IntPtr>();
        IntPtr capArray = IntPtr.Zero, attrList = IntPtr.Zero, capsStruct = IntPtr.Zero, env = IntPtr.Zero, handleList = IntPtr.Zero;
        SafeFileHandle? inRead = null, inWrite = null, outRead = null, outWrite = null, errRead = null, errWrite = null;
        try
        {
            var sidText = SidString(sid);
            var identity = new SecurityIdentifier(sidText);
            foreach (var folder in writable)
            {
                Directory.CreateDirectory(folder);
                Grant(folder, identity);
            }

            // Its own temp folder (made with the profile); Python's tempfile needs one.
            string temp = "";
            if (GetAppContainerFolderPath(sidText, out var pathPtr) == 0)
            {
                temp = Path.Combine(Marshal.PtrToStringUni(pathPtr) ?? "", "Temp");
                CoTaskMemFree(pathPtr);
                try { Directory.CreateDirectory(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }

            // SECURITY_CAPABILITIES with the granted capability SIDs.
            int sa = Marshal.SizeOf<SidAndAttributes>();
            if (capabilities.Count > 0)
            {
                capArray = Marshal.AllocHGlobal(sa * capabilities.Count);
                for (int i = 0; i < capabilities.Count; i++)
                {
                    Check(ConvertStringSidToSid(capabilities[i], out var cap), "read a capability SID");
                    capSids.Add(cap);
                    Marshal.StructureToPtr(new SidAndAttributes { Sid = cap, Attributes = 4 /* SE_GROUP_ENABLED */ }, capArray + i * sa, false);
                }
            }
            var sc = new SecurityCapabilities { AppContainerSid = sid, Capabilities = capArray, CapabilityCount = (uint)capabilities.Count };
            capsStruct = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
            Marshal.StructureToPtr(sc, capsStruct, false);

            // Pipes: the child ends are inheritable, and only they are handed down (HANDLE_LIST).
            var inherit = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = true };
            Check(CreatePipe(out inRead, out inWrite, ref inherit, 0), "create a pipe");
            Check(CreatePipe(out outRead, out outWrite, ref inherit, 0), "create a pipe");
            Check(CreatePipe(out errRead, out errWrite, ref inherit, 0), "create a pipe");
            SetHandleInformation(inWrite, 1, 0);
            SetHandleInformation(outRead, 1, 0);
            SetHandleInformation(errRead, 1, 0);
            handleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handleList, 0, inRead.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size, outWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size * 2, errWrite.DangerousGetHandle());

            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            attrList = Marshal.AllocHGlobal(size);
            Check(InitializeProcThreadAttributeList(attrList, 2, 0, ref size), "prepare the process attributes");
            Check(UpdateProcThreadAttribute(attrList, 0, (IntPtr)0x00020009 /* SECURITY_CAPABILITIES */, capsStruct,
                (IntPtr)Marshal.SizeOf<SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero), "set the sandbox");
            Check(UpdateProcThreadAttribute(attrList, 0, (IntPtr)0x00020002 /* HANDLE_LIST */, handleList,
                (IntPtr)(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero), "set the handles");

            var si = new StartupInfoEx();
            si.StartupInfo.cb = Marshal.SizeOf<StartupInfoEx>();
            si.StartupInfo.dwFlags = 0x100; // STARTF_USESTDHANDLES
            si.StartupInfo.hStdInput = inRead.DangerousGetHandle();
            si.StartupInfo.hStdOutput = outWrite.DangerousGetHandle();
            si.StartupInfo.hStdError = errWrite.DangerousGetHandle();
            si.lpAttributeList = attrList;

            var vars = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "", StringComparer.OrdinalIgnoreCase);
            if (temp.Length > 0) { vars["TEMP"] = temp; vars["TMP"] = temp; }
            vars["PYTHONIOENCODING"] = "utf-8";
            var block = string.Concat(vars.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(v => v.Key + "=" + v.Value + "\0")) + "\0";
            env = Marshal.StringToHGlobalUni(block);

            var commandLine = new StringBuilder(Quote(start.FileName));
            foreach (var arg in start.ArgumentList) commandLine.Append(' ').Append(Quote(arg));
            const uint flags = 0x00080000 /* EXTENDED_STARTUPINFO_PRESENT */ | 0x08000000 /* CREATE_NO_WINDOW */ |
                               0x00000004 /* CREATE_SUSPENDED */ | 0x00000400 /* CREATE_UNICODE_ENVIRONMENT */;
            Check(CreateProcess(start.FileName, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, env,
                string.IsNullOrEmpty(start.WorkingDirectory) ? null : start.WorkingDirectory, ref si, out var pi), "start the module in its sandbox");

            // A job that ends the module and its children when nekodrop goes (or kills it).
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) { TerminateProcess(pi.hProcess, 1); CloseHandle(pi.hThread); CloseHandle(pi.hProcess); throw new Win32Exception(); }
            var limits = new JobExtendedLimitInformation { BasicLimitInformation = new JobBasicLimitInformation { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ } };
            int ls = Marshal.SizeOf<JobExtendedLimitInformation>();
            var lp = Marshal.AllocHGlobal(ls);
            try
            {
                Marshal.StructureToPtr(limits, lp, false);
                if (!SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, lp, (uint)ls) || !AssignProcessToJobObject(job, pi.hProcess))
                {
                    TerminateProcess(pi.hProcess, 1); CloseHandle(pi.hThread); CloseHandle(pi.hProcess); CloseHandle(job);
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "could not put the module in a job");
                }
            }
            finally { Marshal.FreeHGlobal(lp); }
            ResumeThread(pi.hThread);
            CloseHandle(pi.hThread);

            // The child's ends belong to it now.
            inRead.Dispose(); outWrite.Dispose(); errWrite.Dispose();
            return new SandboxWorker(pi.hProcess, job, inWrite, outRead, errRead);
        }
        catch
        {
            inWrite?.Dispose(); outRead?.Dispose(); errRead?.Dispose();
            throw;
        }
        finally
        {
            inRead?.Dispose(); outWrite?.Dispose(); errWrite?.Dispose();
            if (attrList != IntPtr.Zero) { DeleteProcThreadAttributeList(attrList); Marshal.FreeHGlobal(attrList); }
            foreach (var cap in capSids) LocalFree(cap);
            if (capArray != IntPtr.Zero) Marshal.FreeHGlobal(capArray);
            if (capsStruct != IntPtr.Zero) Marshal.FreeHGlobal(capsStruct);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (env != IntPtr.Zero) Marshal.FreeHGlobal(env);
            FreeSid(sid);
        }
    }

    /// <summary>Lets the container read and write <paramref name="folder"/> and what is in it.</summary>
    static void Grant(string folder, SecurityIdentifier container)
    {
        var info = new DirectoryInfo(folder);
        var acl = info.GetAccessControl();
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            if (rule.IdentityReference.Equals(container) && rule.AccessControlType == AccessControlType.Allow &&
                rule.FileSystemRights.HasFlag(FileSystemRights.Modify))
                return;
        acl.AddAccessRule(new FileSystemAccessRule(container, FileSystemRights.Modify | FileSystemRights.Synchronize,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    /// <summary>Takes back what <see cref="Grant"/> gave a module that is being uninstalled.</summary>
    internal static void Revoke(string folder, string moduleId)
    {
        var info = new DirectoryInfo(folder);
        if (!info.Exists) return;
        var container = new SecurityIdentifier(ContainerSid(moduleId));
        var acl = info.GetAccessControl();
        if (!acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r => r.IdentityReference.Equals(container))) return;
        acl.PurgeAccessRules(container);
        info.SetAccessControl(acl);
    }

    /// <summary>Windows' command-line quoting (CommandLineToArgvW rules).</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0) return arg;
        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); }
            else { sb.Append('\\', backslashes); sb.Append(c); }
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    static void Check(bool ok, string what)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), "could not " + what);
    }

    static string SidString(IntPtr sid)
    {
        Check(ConvertSidToStringSid(sid, out var text), "read the container SID");
        try { return Marshal.PtrToStringUni(text) ?? ""; }
        finally { LocalFree(text); }
    }

    // ---- interop

    [StructLayout(LayoutKind.Sequential)] struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] struct SecurityCapabilities { public IntPtr AppContainerSid; public IntPtr Capabilities; public uint CapabilityCount; public uint Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes { public int Length; public IntPtr SecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] struct StartupInfoEx { public StartupInfo StartupInfo; public IntPtr lpAttributeList; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    struct JobBasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit;
        public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] struct IoCounters { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    struct JobExtendedLimitInformation
    {
        public JobBasicLimitInformation BasicLimitInformation; public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr caps, uint count, out IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    static extern int DeleteAppContainerProfile(string name);

    /// <summary>Removes a module's container profile (its temp folder and registry entry).</summary>
    public static void Delete(string moduleId) => DeleteAppContainerProfile(ContainerName(moduleId));
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    static extern int GetAppContainerFolderPath(string sid, out IntPtr path);
    [DllImport("ole32.dll")] static extern void CoTaskMemFree(IntPtr p);
    [DllImport("advapi32.dll")] static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr text);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ConvertStringSidToSid(string text, out IntPtr sid);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes sa, int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(SafeHandle h, int mask, int flags);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
    [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfoEx startup, out ProcessInformation info);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint WaitForSingleObject(IntPtr h, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateJobObject(IntPtr job, uint code);
}

/// <summary>
/// Lets a module's container read the files the user sends with it, each from the send
/// until it ends. Other files in the same folder stay closed.
/// </summary>
internal sealed class SentFileAccess(string moduleId, Action<string> log)
{
    readonly object _gate = new();
    readonly Dictionary<string, List<string>> _sends = [];
    /// <summary>How many running sends use a file (the same one may go to two devices).</summary>
    readonly Dictionary<string, int> _uses = new(StringComparer.OrdinalIgnoreCase);

    public void Grant(string send, IEnumerable<string> files)
    {
        lock (_gate)
        {
            if (!_sends.TryGetValue(send, out var granted)) _sends[send] = granted = [];
            foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_uses.TryGetValue(file, out var n)) _uses[file] = n + 1;
                else if (Change(file, add: true)) _uses[file] = 1;
                else continue;
                granted.Add(file);
            }
        }
    }

    public void Release(string send)
    {
        lock (_gate)
        {
            if (!_sends.Remove(send, out var granted)) return;
            foreach (var file in granted)
            {
                if (--_uses[file] > 0) continue;
                _uses.Remove(file);
                Change(file, add: false);
            }
        }
    }

    public void ReleaseAll()
    {
        lock (_gate)
            foreach (var send in _sends.Keys.ToList()) Release(send);
    }

    bool Change(string file, bool add)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists) return false;
            var rule = new FileSystemAccessRule(new SecurityIdentifier(ModuleSandbox.ContainerSid(moduleId)),
                FileSystemRights.Read | FileSystemRights.Synchronize, AccessControlType.Allow);
            var acl = info.GetAccessControl(AccessControlSections.Access);
            // Specific: what the folder itself grants the module (inherited) is not touched.
            if (add) acl.AddAccessRule(rule); else acl.RemoveAccessRuleSpecific(rule);
            info.SetAccessControl(acl);
            return true;
        }
        // A drive without permissions (FAT, some network shares) or a file that is not the user's to change.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
                                      or InvalidOperationException or PrivilegeNotHeldException or Win32Exception)
        {
            log($"could not {(add ? "open" : "close")} a sent file to the module: {e.GetType().Name}");
            return false;
        }
    }
}

/// <summary>A module running in its AppContainer: pipes for stdio, the process and its job.</summary>
public sealed class SandboxWorker : IBridgeWorker
{
    readonly IntPtr _process, _job;
    readonly StreamWriter _input;
    readonly StreamReader _output, _error;
    int _exited, _disposed;
    /// <summary>
    /// Lines wait here for the module to read them: the pipe holds 4 KB, and a module that
    /// does not read its input must not hold up nekodrop (the UI thread writes here too).
    /// </summary>
    const long MaxPending = 32 << 20;
    readonly System.Collections.Concurrent.BlockingCollection<string> _lines = [];
    long _pending;
    /// <summary>Characters written but not yet taken by the module.</summary>
    public long Pending => Interlocked.Read(ref _pending);

    internal SandboxWorker(IntPtr process, IntPtr job, SafeFileHandle input, SafeFileHandle output, SafeFileHandle error)
    {
        _process = process;
        _job = job;
        _input = new StreamWriter(new FileStream(input, FileAccess.Write, 1), new UTF8Encoding(false)) { AutoFlush = false };
        _output = new StreamReader(new FileStream(output, FileAccess.Read, 4096), Encoding.UTF8);
        _error = new StreamReader(new FileStream(error, FileAccess.Read, 4096), Encoding.UTF8);
        new Thread(WriteLines) { IsBackground = true, Name = "module input" }.Start();
    }

    void WriteLines()
    {
        try
        {
            foreach (var line in _lines.GetConsumingEnumerable())
            {
                _input.WriteLine(line);
                _input.Flush();
                Interlocked.Add(ref _pending, -line.Length);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { } // the module has gone
        finally { try { _input.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { } }
    }

    public bool HasExited => ModuleSandbox.WaitForSingleObject(_process, 0) == 0;
    public event Action<string>? Output;
    public event Action<string>? Error;
    public event Action? Exited;

    public void BeginReading()
    {
        Pump(_output, line => Output?.Invoke(line));
        Pump(_error, line => Error?.Invoke(line));
        new Thread(() =>
        {
            ModuleSandbox.WaitForSingleObject(_process, 0xFFFFFFFF);
            if (Interlocked.Exchange(ref _exited, 1) == 0) Exited?.Invoke();
        }) { IsBackground = true, Name = "module exit" }.Start();
    }

    static void Pump(StreamReader reader, Action<string> line) =>
        new Thread(() =>
        {
            try { while (reader.ReadLine() is { } l) line(l); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            finally { reader.Dispose(); }
        }) { IsBackground = true, Name = "module pipe" }.Start();

    public void WriteLine(string line)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new InvalidOperationException("the module has stopped");
        if (Interlocked.Add(ref _pending, line.Length) > MaxPending)
        {
            Interlocked.Add(ref _pending, -line.Length);
            throw new IOException("the module does not read its input");
        }
        _lines.Add(line); // InvalidOperationException once it is disposed
    }

    public bool WaitForExit(int milliseconds) => ModuleSandbox.WaitForSingleObject(_process, (uint)milliseconds) == 0;

    public void Kill()
    {
        ModuleSandbox.TerminateJobObject(_job, 1);
        ModuleSandbox.TerminateProcess(_process, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lines.CompleteAdding(); // the writer thread closes the pipe
        ModuleSandbox.CloseHandle(_job); // KILL_ON_JOB_CLOSE ends anything left
        // Let the exit watcher see the end before its handle goes.
        ModuleSandbox.WaitForSingleObject(_process, 2000);
        ModuleSandbox.CloseHandle(_process);
    }
}
