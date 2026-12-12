// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NekoDrop;

/// <summary>
/// --module-sandbox-selftest: a real AppContainer from ModuleSandbox. A process in
/// it talks over the pipes, may write the folder it was given and nothing else
/// (not the user's temp folder), and is ended with its job. Python is tried too
/// when nekodrop's bundled Python sits in a folder AppContainers may read.
/// </summary>
static class ModuleSandboxSelfTest
{
    const string Id = "org.example.sandbox-selftest";
    const string LanJson = """{"api":2,"id":"ID","name":"x","version":"1.0","kind":"transport","entry":{"type":"python","script":"b.py"},"permissions":["send-files"]}""";

    /// <summary><paramref name="pythonOverride"/>: test this python.exe (for example an installed nekodrop's).</summary>
    public static int Run(string? pythonOverride = null)
    {
        int fails = 0;
        void Check(bool ok, string what) { if (!ok) { fails++; Console.Error.WriteLine("FAIL " + what); } }

        Check(ModuleSandbox.ContainerName(Id) == "nekodrop.module." + Id, "container name");
        Check(ModuleSandbox.ContainerName(new string('a', 64)).Length <= 64, "long ids fit in a container name");
        Check(ModuleSandbox.ContainerSid(Id) == ModuleSandbox.ContainerSid(Id) && ModuleSandbox.ContainerSid(Id).StartsWith("S-1-15-2-"), "container SID is stable");
        Check(ModuleSandbox.Quote("a b") == "\"a b\"" && ModuleSandbox.Quote(@"C:\x\") == @"C:\x\" && ModuleSandbox.Quote("say \"hi\"") == "\"say \\\"hi\\\"\"", "command-line quoting");
        var lan = PluginManifest.Parse("""{"api":2,"id":"org.example.x","name":"x","version":"1.0","kind":"transport","entry":{"type":"python","script":"b.py"},"permissions":["send-files"]}""");
        var web = PluginManifest.Parse("""{"api":2,"id":"org.example.y","name":"y","version":"1.0","kind":"transport","entry":{"type":"python","script":"b.py"},"permissions":["internet"]}""");
        Check(ModuleSandbox.Capabilities(lan).SequenceEqual(["S-1-15-3-3"]), "a share protocol gets the local network only");
        Check(ModuleSandbox.Capabilities(web).SequenceEqual(["S-1-15-3-1"]), "internet only with the internet permission");
        Check(ModuleSandbox.Capabilities(lan.Has, keptToLan: true).SequenceEqual(["S-1-15-3-3", "S-1-15-3-2"]), "the LAN of a public network with the firewall rule");
        Check(ModuleSandbox.Capabilities(p => p == PluginPermissions.Notify, keptToLan: true).Length == 0, "no network permission, no network");
        Check(ModuleFirewall.IsOutside("8.8.8.8") && ModuleFirewall.IsOutside("100.64.0.1") && ModuleFirewall.IsOutside("172.32.0.1") && ModuleFirewall.IsOutside("1.0.0.0") &&
              !ModuleFirewall.IsOutside("10.1.2.3") && !ModuleFirewall.IsOutside("172.16.0.1") && !ModuleFirewall.IsOutside("172.31.255.255") &&
              !ModuleFirewall.IsOutside("192.168.0.1") && !ModuleFirewall.IsOutside("169.254.1.1") && !ModuleFirewall.IsOutside("224.0.0.251") &&
              !ModuleFirewall.IsOutside("255.255.255.255"), "the firewall rule leaves local addresses alone");
        Check(!ModuleFirewall.KeepsToLan("org.example.never-installed"), "no rule, no wider network");
        Check(ModuleSandbox.Capabilities(p => p == PluginPermissions.Wifi).Single().StartsWith("S-1-15-3-1024-"), "wifi has its capability");
        Check(ModuleSandbox.Capabilities(p => p is PluginPermissions.Bluetooth or PluginPermissions.ClipboardRead or PluginPermissions.ServiceState or PluginPermissions.NetworkEvents).Length == 0, "what nekodrop does for a module opens nothing in the sandbox");
        Check(ModuleSandbox.Capabilities(p => p == PluginPermissions.SendUrls).SequenceEqual(["S-1-15-3-3"]), "send-urls gets the local network only");
        var denyFolder = ModuleSettings.Folder;
        ModuleSettings.Folder = Path.Combine(Path.GetTempPath(), "nekodrop-permissions-selftest-" + Environment.ProcessId);
        try
        {
            var engine = new PluginBridgeEngine(web, Path.GetTempPath());
            var before = engine.TestStartKey(new Settings());
            Check(engine.Allows(PluginPermissions.Internet), "a declared permission is allowed");
            PluginPermissions.SetAllowed(web.Id, PluginPermissions.Internet, false);
            Check(engine.TestStartKey(new Settings()) != before && !engine.Allows(PluginPermissions.Internet) &&
                  ModuleSandbox.Capabilities(engine.Allows).Length == 0, "turning it off restarts the module without it");
            PluginPermissions.SetAllowed(web.Id, PluginPermissions.Internet, true);
            Check(engine.TestStartKey(new Settings()) == before && engine.Allows(PluginPermissions.Internet), "and on again");
        }
        finally
        {
            try { Directory.Delete(ModuleSettings.Folder, true); } catch (IOException) { }
            ModuleSettings.Folder = denyFolder;
        }

        var root = Path.Combine(Path.GetTempPath(), "nekodrop-sandbox-selftest-" + Environment.ProcessId);
        var data = Path.Combine(root, "data");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(outside);
        try
        {
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var start = new ProcessStartInfo(cmd) { WorkingDirectory = Environment.SystemDirectory };
            // cmd.exe does not read backslash-escaped quotes, so no quotes (the temp paths have no spaces);
            // /v:on so !L! is read after set /p, not when the line is parsed.
            foreach (var a in new[] { "/d", "/q", "/v:on", "/c", $"set /p L=& echo got !L!& echo ok>{data}\\ok.txt& echo bad>{outside}\\bad.txt" })
                start.ArgumentList.Add(a);
            var lines = new List<string>();
            using (var worker = ModuleSandbox.Start(Id, [], start, [data]))
            {
                var exited = new ManualResetEventSlim();
                worker.Output += l => { lock (lines) lines.Add(l.Trim()); };
                worker.Exited += () => exited.Set();
                worker.BeginReading();
                worker.WriteLine("hello");
                Check(exited.Wait(15000), "the sandboxed process ends");
                Thread.Sleep(200);
            }
            lock (lines) Check(lines.Contains("got hello"), "stdin and stdout go through the pipes: " + string.Join(" | ", lines));
            Check(File.Exists(Path.Combine(data, "ok.txt")), "the module may write its own folder");
            Check(!File.Exists(Path.Combine(outside, "bad.txt")), "the module may not write anywhere else");
            var sid = new SecurityIdentifier(ModuleSandbox.ContainerSid(Id));
            Check(new DirectoryInfo(data).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().Any(r => r.IdentityReference.Equals(sid)), "the grant names the container");

            // A file the user sends is readable until its last send ends; the one beside it never is.
            var sent = Path.Combine(outside, "sent.txt");
            var beside = Path.Combine(outside, "beside.txt");
            File.WriteAllText(sent, "sent-content");
            File.WriteAllText(beside, "beside-content");
            string Type()
            {
                var type = new ProcessStartInfo(cmd) { WorkingDirectory = Environment.SystemDirectory };
                // Redirection opens the file itself; "type" would list its folder first, which stays closed.
                foreach (var a in new[] { "/d", "/q", "/v:on", "/c", $"(set /p A=<{sent})& (set /p B=<{beside})& echo !A! !B!" }) type.ArgumentList.Add(a);
                return Output(type, [], data);
            }
            var access = new SentFileAccess(Id, line => Check(false, line));
            Check(!Type().Contains("sent-content"), "a file is closed before it is sent");
            access.Grant("a", [sent]);
            access.Grant("b", [sent]);
            var open = Type();
            Check(open.Contains("sent-content") && !open.Contains("beside-content"), "only the sent file opens: " + open);
            access.Release("a");
            Check(Type().Contains("sent-content"), "it stays open for the other send");
            access.ReleaseAll();
            Check(!Type().Contains("sent-content"), "it closes when the sends end");

            // local-apps: 127.0.0.1 is closed until the exemption (administrators only: CI).
            if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                    string Connect()
                    {
                        var curl = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe")) { WorkingDirectory = Environment.SystemDirectory };
                        foreach (var a in new[] { "-s", "-m", "4", "--noproxy", "*", "-o", "NUL", "-w", "connected=%{time_connect}", $"http://127.0.0.1:{port}/" }) curl.ArgumentList.Add(a);
                        int had = 0;
                        var accept = Task.Run(async () => { using var c = await listener.AcceptTcpClientAsync(); had = 1; });
                        Output(curl, [], data);
                        Thread.Sleep(200);
                        return had == 1 ? "connected" : "closed";
                    }
                    Check(Connect() == "closed", "loopback is closed by default");
                    Check(ModuleSandbox.SetLoopback(Id, true), "the loopback exemption is made");
                    Check(Connect() == "connected", "local-apps reaches a program on this PC");
                }
                finally { ModuleSandbox.SetLoopback(Id, false); listener.Stop(); }
                Console.WriteLine("module sandbox self-test: loopback checked");
            }

            // Uninstalling a running module: its folder is held until Hold stops it, then goes at once.
            var keptRoot = ModuleCleanup.DataRoot;
            ModuleCleanup.DataRoot = Path.Combine(root, "module-data");
            try
            {
                var plugins = Path.Combine(root, "plugins");
                var home = Directory.CreateDirectory(Path.Combine(plugins, Id));
                var acl = home.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-15-2-1"), FileSystemRights.ReadAndExecute, // as under Program Files
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                home.SetAccessControl(acl);
                File.Copy(cmd, Path.Combine(home.FullName, "module.exe"));
                var manifest = $$"""{"api":2,"id":"{{Id}}","name":"x","version":"1.0","kind":"transport","entry":{"type":"exe","program":"module.exe","args":["/d","/q","/c","for /l %i in () do @rem"]},"permissions":["bluetooth"]}""";
                File.WriteAllText(Path.Combine(home.FullName, "plugin.json"), manifest);
                var settings = new Settings { SaveFolder = data };
                using var engine = new PluginBridgeEngine(PluginManifest.Parse(manifest), home.FullName);
                engine.Log += line => Console.WriteLine(line);
                engine.Apply(settings);
                Thread.Sleep(500);
                bool held = false;
                try { PluginInstaller.MoveAside(plugins, Id, 300); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { held = true; }
                Check(held && File.Exists(Path.Combine(home.FullName, "plugin.json")), "a running module holds its folder and stays whole");
                engine.Hold(true, settings);
                engine.Apply(settings); // a network change meanwhile does not start it again
                Check(PluginInstaller.MoveAside(plugins, Id) is not null && !Directory.Exists(home.FullName), "a stopped module is removed the first time");
                PluginInstaller.Sweep(plugins);
                Check(!Directory.EnumerateFileSystemEntries(plugins).Any(), "nothing of it is left");
                ModuleCleanup.Forget(Id, engine.Manifest, data, line => Check(false, line));
                Check(!Directory.Exists(engine.DataFolder), "its data is gone");
                Check(!new DirectoryInfo(data).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>().Any(r => r.IdentityReference.Equals(sid)), "its access to the save folder is taken back");
            }
            finally { ModuleCleanup.DataRoot = keptRoot; }

            // A process that does not read its input does not hold up the writer.
            var deaf = new ProcessStartInfo(cmd);
            foreach (var a in new[] { "/d", "/q", "/c", "for /l %i in () do @rem" }) deaf.ArgumentList.Add(a); // runs until it is ended
            using (var silent = ModuleSandbox.Start(Id, [], deaf, [data]))
            {
                silent.BeginReading();
                var clock = Stopwatch.StartNew();
                var line = new string('x', 64 * 1024);
                bool full = false;
                try { for (int i = 0; i < 1000; i++) silent.WriteLine(line); }
                catch (IOException) { full = true; }
                Check(full && !silent.HasExited && clock.ElapsedMilliseconds < 5000 && silent.Pending > 0, "writing to a module that does not read ends, it does not block");
                silent.Kill();
            }

            // The LAN of a public network without the internet (administrators only: CI).
            if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                string Internet(string[] capabilities)
                {
                    var curl = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe")) { WorkingDirectory = Environment.SystemDirectory };
                    foreach (var a in new[] { "-s", "-k", "-m", "10", "--noproxy", "*", "-o", "NUL", "-w", "%{http_code}", "https://1.1.1.1/" }) curl.ArgumentList.Add(a);
                    return Output(curl, capabilities, data).Trim();
                }
                var module = PluginManifest.Parse(LanJson.Replace("ID", Id));
                try
                {
                    var wide = ModuleSandbox.Capabilities(module.Has, keptToLan: true);
                    var without = Internet(wide);
                    ModuleFirewall.KeepToLan(module);
                    Check(ModuleFirewall.KeepsToLan(Id), "the rule is found and in force");
                    var with = Internet(wide);
                    Check(with == "000", "the rule keeps the module off the internet: " + with);
                    Console.WriteLine($"module sandbox self-test: internet without the rule {without}, with it {with}");
                }
                finally { ModuleFirewall.Remove(Id); }
                Check(!ModuleFirewall.KeepsToLan(Id), "the rule is removed");
            }

            // A process that does not stop is ended with its job.
            var hang = new ProcessStartInfo(cmd);
            foreach (var a in new[] { "/d", "/q", "/c", "set /p L=" }) hang.ArgumentList.Add(a);
            using (var stuck = ModuleSandbox.Start(Id, [], hang, [data]))
            {
                stuck.BeginReading();
                Check(!stuck.WaitForExit(300), "a waiting process is still running");
                stuck.Kill();
                Check(stuck.WaitForExit(5000), "kill ends it");
            }

            // nekodrop's own Python, where AppContainers can read it (an installed nekodrop).
            var python = pythonOverride ?? Path.Combine(AppContext.BaseDirectory, "python", "python.exe");
            if (File.Exists(python) && Readable(Path.GetDirectoryName(python)!))
            {
                var py = new ProcessStartInfo(python) { WorkingDirectory = data };
                foreach (var a in new[] { "-I", "-X", "utf8", "-u", "-c", "import sys;print(sys.stdin.readline().strip()[::-1])" }) py.ArgumentList.Add(a);
                var got = new List<string>();
                using var worker = ModuleSandbox.Start(Id, [], py, [data]);
                var done = new ManualResetEventSlim();
                worker.Output += l => { lock (got) got.Add(l.Trim()); };
                worker.Exited += () => done.Set();
                worker.BeginReading();
                worker.WriteLine("abc");
                Check(done.Wait(30000), "sandboxed Python ends");
                Thread.Sleep(200);
                lock (got) Check(got.Contains("cba"), "sandboxed Python reads and writes: " + string.Join(" | ", got));

                // As a module reads a sent file: its size, then its content.
                access.Grant("py", [sent]);
                var read = new ProcessStartInfo(python) { WorkingDirectory = data };
                foreach (var a in new[] { "-I", "-X", "utf8", "-u", "-c", "import os,sys;p=sys.argv[1];print(os.path.isfile(p),os.path.getsize(p),open(p,'rb').read().decode())", sent }) read.ArgumentList.Add(a);
                var pythonRead = Output(read, [], data);
                Check(pythonRead.Contains("True 12 sent-content"), "sandboxed Python reads a sent file: " + pythonRead);
                access.Release("py");

                // The sample module end to end, when the repository is here (CI and development).
                var sample = Path.Combine("docs", "plugins", "folder-drop");
                if (File.Exists(Path.Combine(sample, "bridge.py")))
                {
                    var module = Path.Combine(root, "module");
                    Directory.CreateDirectory(module);
                    foreach (var f in Directory.GetFiles(sample)) File.Copy(f, Path.Combine(module, Path.GetFileName(f)));
                    var save = Path.Combine(root, "save");
                    var payload = Path.Combine(module, "payload.txt");
                    File.WriteAllText(payload, "hello from nekodrop");
                    var run = new ProcessStartInfo(python) { WorkingDirectory = module };
                    foreach (var a in new[] { "-I", "-X", "utf8", "-u", Path.Combine(module, "bridge.py"), "--address", "192.168.1.2", "--name", "PC",
                                              "--folder", save, "--prefix", "24", "--data", data })
                        run.ArgumentList.Add(a);
                    var events = new List<string>();
                    var seen = new ManualResetEventSlim();
                    // The module folder stands in for {app}\plugins\<id>, which Setup makes readable.
                    using var bridge = ModuleSandbox.Start(Id, [], run, [data, save, module]);
                    bridge.Output += l =>
                    {
                        lock (events) { events.Add(l); if (l.Contains("\"call\": \"notify\"") || l.Contains("\"call\":\"notify\"")) seen.Set(); }
                    };
                    bridge.BeginReading();
                    bridge.WriteLine("""{"do":"config","values":{"notifySent":true,"outbox":""}}""");
                    bridge.WriteLine("""{"do":"look","on":true}""");
                    bridge.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { @do = "send", id = "t1", peer = "outbox", files = new[] { payload } }));
                    Check(seen.Wait(30000), "the sample module answers in its sandbox");
                    bridge.WriteLine("""{"do":"quit"}""");
                    bridge.WaitForExit(5000);
                    lock (events)
                    {
                        Check(events.Any(e => e.Contains("\"peer\"") && e.Contains("outbox")), "sample: a device appears");
                        Check(events.Any(e => e.Contains("\"sent\"")), "sample: the send completes");
                    }
                    Check(File.Exists(Path.Combine(data, "outbox", "payload.txt")), "sample: the file lands in its data folder");
                    Console.WriteLine("module sandbox self-test: the sample module ran in its sandbox");
                }
            }
            else Console.WriteLine("module sandbox self-test: Python not in a folder AppContainers may read here, Python part skipped");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        { Check(false, "sandbox: " + e.Message); }
        finally
        {
            try { Directory.Delete(root, true); } catch (Exception) { }
            ModuleSandbox.Delete(Id);
        }
        Console.WriteLine(fails == 0 ? "module sandbox self-test: ok" : $"module sandbox self-test: {fails} failed");
        return fails == 0 ? 0 : 1;
    }

    /// <summary>What a program prints in the sandbox.</summary>
    static string Output(ProcessStartInfo start, string[] capabilities, string data)
    {
        var text = new System.Text.StringBuilder();
        using var worker = ModuleSandbox.Start(Id, capabilities, start, [data]);
        worker.Output += l => { lock (text) text.AppendLine(l); };
        worker.BeginReading();
        if (!worker.WaitForExit(15000)) worker.Kill();
        Thread.Sleep(200);
        lock (text) return text.ToString();
    }

    /// <summary>True when ALL APPLICATION PACKAGES may read <paramref name="folder"/> (Setup grants it on the install folder).</summary>
    static bool Readable(string folder)
    {
        var all = new SecurityIdentifier("S-1-15-2-1");
        try
        {
            return new DirectoryInfo(folder).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().Any(r => r.IdentityReference.Equals(all) && r.AccessControlType == AccessControlType.Allow &&
                                                         r.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
