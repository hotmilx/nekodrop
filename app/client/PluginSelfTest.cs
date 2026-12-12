// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>--plugin-selftest: plugin manifests, id isolation, package unpacking.</summary>
internal static class PluginSelfTest
{
    const string Good = """
    {
      "id": "org.example.echo",
      "name": { "en": "Echo Share", "zh": "回声互传" },
      "description": "A sample",
      "version": "1.0.0",
      "kind": "transport",
      "category": "protocol",
      "minNekodrop": "2.0.0",
      "entry": { "type": "python", "script": "bridge.py" },
      "firewall": ["tcp:49152-49160", "udp:5683"],
      "publisher": "Example"
    }
    """;

    sealed class FakeWorker : IBridgeWorker
    {
        public readonly List<string> Lines = [];
        public bool HasExited { get; set; }
        public event Action<string>? Output { add { } remove { } }
        public event Action<string>? Error { add { } remove { } }
        public event Action? Exited { add { } remove { } }
        public void BeginReading() { }
        public void WriteLine(string line) => Lines.Add(line);
        public bool WaitForExit(int milliseconds) => HasExited = true;
        public void Kill() => HasExited = true;
        public void Dispose() { }
    }

    /// <summary>A bridge whose network and process are the test's.</summary>
    sealed class NetworkBridge : BridgeEngine
    {
        public (string, int)? Lan;
        public bool NoLan;
        public readonly List<(string Address, FakeWorker Worker)> Started = [];
        protected override string Label => "test";
        protected override string Folder => "";
        protected override string Script => "";
        public override string StoppedEvent => "test-stopped";
        protected override bool Enabled(Settings settings) => true;
        protected override bool RunsWithoutLan => NoLan;
        protected override (string Address, int Prefix)? FindAddress() => Lan;
        protected override (string Program, string[] Args)? Launcher() => ("test", []);
        protected override IBridgeWorker? StartWorker(System.Diagnostics.ProcessStartInfo start, Settings settings)
        {
            var worker = new FakeWorker();
            Started.Add((start.ArgumentList[start.ArgumentList.IndexOf("--address") + 1], worker));
            return worker;
        }
    }

    /// <summary>What App relies on when it applies the settings again after a network change.</summary>
    static void NetworkChanges(Action<bool, string> check)
    {
        var settings = new Settings();
        using var lan = new NetworkBridge();
        lan.Apply(settings);
        check(lan.Started.Count == 0, "no network: a LAN module waits");
        lan.Lan = ("192.168.1.5", 24);
        lan.Apply(settings);
        check(lan.Started.Count == 1 && lan.Started[0].Address == "192.168.1.5", "the network came: it starts");
        check(lan.Started.Count == 1 && lan.Started[0].Worker.Lines.Any(l => l.Contains("\"look\"") && l.Contains("false")), "it runs with no panel open, look off");
        lan.Apply(settings);
        check(lan.Started.Count == 1 && !lan.Started[0].Worker.HasExited, "same address: left alone");
        lan.Lan = ("10.0.0.7", 24);
        lan.Apply(settings);
        check(lan.Started.Count == 2 && lan.Started[0].Worker.HasExited && lan.Started[1].Address == "10.0.0.7", "another network: restarted with the new address");
        lan.Lan = null;
        lan.Apply(settings);
        check(lan.Started.Count == 2 && lan.Started[1].Worker.HasExited, "the network went: it stops");

        using var bluetooth = new NetworkBridge { NoLan = true };
        bluetooth.Apply(settings);
        check(bluetooth.Started.Count == 1 && bluetooth.Started[0].Address == "", "a Bluetooth module runs without a network");
    }

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { if (!ok) { fails++; Console.Error.WriteLine("FAIL " + what); } }
        bool Rejects(string json) { try { PluginManifest.Parse(json); return false; } catch (FormatException) { return true; } }
        string With(string key, string value) => Good.Replace(key, value);

        NetworkChanges(Check);
        var m = PluginManifest.Parse(Good);
        Check(m.Id == "org.example.echo" && m.Version == "1.0.0" && m.Entry == "bridge.py" && m.EntryType == "python", "good manifest");
        Check(m.Firewall.Count == 2 && m.Firewall[1] == ("udp", "5683"), "firewall rules");
        Check(m.Name["zh"] == "回声互传", "localized name");
        Check(m.FitsVersion(new Version(2, 7, 2)) && !m.FitsVersion(new Version(1, 9)), "minNekodrop");
        Check(Rejects("[]") && Rejects("{"), "not an object");
        Check(Rejects(With("org.example.echo", "../evil")), "id with a path");
        Check(Rejects(With("org.example.echo", "Org.Example")), "id in capitals");
        Check(Rejects(With("\"transport\"", "\"view\"")), "only transports");
        Check(Rejects(With("bridge.py", "../bridge.py")), "entry outside the folder");
        Check(Rejects(With("bridge.py", "C:\\\\x.py")), "rooted entry");
        Check(Rejects(With("bridge.py", "bridge.exe")), "python entry not .py");
        Check(Rejects(With("tcp:49152-49160", "tcp:80")), "privileged port");
        Check(Rejects(With("tcp:49152-49160", "icmp:1")), "unknown protocol");
        Check(Rejects(With("tcp:49152-49160", "tcp:49160-49152")), "reversed range");
        Check(Rejects(With("\"protocol\"", "\"games\"")), "unknown category");
        Check(Rejects(With("\"version\": \"1.0.0\"", "\"version\": \"x\"")), "bad version");

        // Ids from a worker are prefixed and stamped; other events are dropped.
        var e = new PluginBridgeEngine(m, Path.GetTempPath());
        var peer = e.TestIncoming(new JsonObject { ["event"] = "peer", ["id"] = "abc", ["name"] = "Phone", ["protocol"] = "airdrop", ["address"] = "fe80::1" });
        Check((string?)peer?["id"] == "plugin:org.example.echo:abc", "peer id prefixed");
        Check((string?)peer?["protocol"] == "plugin:org.example.echo", "protocol stamped");
        Check(peer?["address"] is null, "address dropped");
        var asked = e.TestIncoming(new JsonObject { ["event"] = "asked", ["id"] = "r1" });
        Check((string?)asked?["id"] == "pluginreq:org.example.echo:r1", "request id prefixed");
        var send = e.TestIncoming(new JsonObject { ["event"] = "send", ["id"] = "tx7", ["state"] = "sent" });
        Check((string?)send?["id"] == "tx7", "send ids are nekodrop's own");
        Check(e.TestIncoming(new JsonObject { ["event"] = "ready" }) is null, "AirDrop events dropped");
        Check(e.TestIncoming(new JsonObject { ["event"] = "unwilling", ["id"] = "x" }) is null, "unknown events dropped");
        Check(e.TestIncoming(new JsonObject { ["event"] = "peer" }) is null, "event without id dropped");
        var cmd = e.TestOutgoing(new JsonObject { ["do"] = "send", ["id"] = "tx7", ["peer"] = "plugin:org.example.echo:abc" });
        Check((string?)cmd["peer"] == "abc" && (string?)cmd["id"] == "tx7", "outgoing ids unwrapped");
        var answer = e.TestOutgoing(new JsonObject { ["do"] = "answer", ["id"] = "pluginreq:org.example.echo:r1" });
        Check((string?)answer["id"] == "r1", "answer id unwrapped");
        Check(e.IsPeer("plugin:org.example.echo:abc") && !e.IsPeer("plugin:org.example.echo2:abc".Replace("echo2", "other")), "peer ownership");
        Check(PluginHost.ProtocolOfRequest("pluginreq:org.example.echo:r1") == "plugin:org.example.echo", "protocol of a request");
        Check(PluginHost.ProtocolOfRequest("hr:1") is null, "not a plugin request");
        Check(e.TestLauncher() is null, "missing entry: not started");

        // Packages: a path out of the folder or a file a module may not have fails before anything is written.
        var dir = Path.Combine(Path.GetTempPath(), "nekodrop-plugin-selftest-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        try
        {
            string Zip(string name, params string[] entries)
            {
                var path = Path.Combine(dir, name);
                using var z = ZipFile.Open(path, ZipArchiveMode.Create);
                foreach (var entry in entries) using (var w = new StreamWriter(z.CreateEntry(entry).Open())) w.Write(entry == "plugin.json" ? Good : "x");
                return path;
            }
            bool ExtractFails(string zip, Func<string, bool> allow)
            {
                var target = Path.Combine(dir, "out-" + Guid.NewGuid().ToString("N"));
                try { PluginInstaller.Extract(zip, target, allow); return false; }
                catch (InvalidDataException) { return !Directory.Exists(target) || !Directory.EnumerateFileSystemEntries(target).Any(); }
            }
            Check(ExtractFails(Zip("slip.zip", "plugin.json", "../evil.txt"), _ => true), "zip slip");
            Check(ExtractFails(Zip("abs.zip", "C:/evil.txt"), _ => true), "absolute path");
            Check(ExtractFails(Zip("other.zip", "quickshare/a.py", "python/python.exe"), top => top == "quickshare"), "module file outside its names");
            var ok = Zip("ok.zip", "plugin.json", "bridge.py", "lib/x.py");
            var target = Path.Combine(dir, "ok");
            PluginInstaller.Extract(ok, target, _ => true);
            Check(File.Exists(Path.Combine(target, "lib", "x.py")), "extract");
            Check(PluginInstaller.ReadManifest(ok).Id == "org.example.echo", "manifest from a package");
            Check(PluginInstaller.Sha256(ok).Length == 64, "sha256");

            // A plugin folder is loaded only under its own id.
            var root = Path.Combine(dir, "plugins");
            Directory.CreateDirectory(Path.Combine(root, "org.example.echo"));
            File.WriteAllText(Path.Combine(root, "org.example.echo", "plugin.json"), Good);
            Directory.CreateDirectory(Path.Combine(root, "wrong-name"));
            File.WriteAllText(Path.Combine(root, "wrong-name", "plugin.json"), Good);
            var host = new PluginHost();
            host.Load(root);
            Check(host.Engines.Count == 1 && host.Engines[0].Manifest.Id == "org.example.echo", "plugin folder loaded");
            Check(host.Broken.Count == 1 && host.Broken[0].Folder == "wrong-name", "folder not named after its id refused");

            // Versions: what installing a package does to the one already there.
            Check(ModuleUpdates.Kind("1.0", null) == InstallKind.New && ModuleUpdates.Kind("1.0", "1.0.0") == InstallKind.Same &&
                  ModuleUpdates.Kind("1.10", "1.9.9") == InstallKind.Update && ModuleUpdates.Kind("1.9", "1.10") == InstallKind.Downgrade, "new, same, newer, older");
            StoreEntry Entry(string version, string source, bool reviewed = false, string json = Good) =>
                new(PluginManifest.Parse(json.Replace("1.0.0", version)), "https://example.org/x", "", 0, source, reviewed, "");
            var v28 = new Version(2, 8, 2);
            Check(ModuleUpdates.Find(m, "a/b", [Entry("1.1", "a/b")], v28) is not null, "an update from the module's own source");
            Check(ModuleUpdates.Find(m, "a/b", [Entry("1.1", "c/d")], v28) is null, "another source cannot take a module over");
            Check(ModuleUpdates.Find(m, StoreCatalog.Official, [Entry("1.1", "c/d")], v28) is null, "nor one from the official store");
            Check(ModuleUpdates.Find(m, "a/b", [Entry("1.1", StoreCatalog.Official, true)], v28) is not null, "the official store may update any");
            Check(ModuleUpdates.Find(m, "a/b", [Entry("1.0", "a/b"), Entry("0.9", "a/b")], v28) is null, "same and older are no updates");
            Check(ModuleUpdates.Find(m, "a/b", [Entry("1.1", "a/b", json: Good.Replace("2.0.0", "9.0.0"))], v28) is null, "nor one this nekodrop cannot run");

            // Replacing and removing: all or nothing.
            var installs = Path.Combine(dir, "installs");
            var here = Path.Combine(installs, m.Id);
            string Unpacked(string version)
            {
                var folder = Path.Combine(dir, "new-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "plugin.json"), Good.Replace("1.0.0", version));
                return folder;
            }
            string Installed() => PluginManifest.Parse(File.ReadAllText(Path.Combine(here, "plugin.json"))).Version;
            Directory.CreateDirectory(installs);
            var ran = new List<string>();
            PluginInstaller.Replace(installs, m.Id, Unpacked("1.0.0"), (x, _) => ran.Add(x.Version));
            File.WriteAllText(Path.Combine(here, "old.txt"), "x");
            PluginInstaller.Replace(installs, m.Id, Unpacked("1.1.0"), (x, _) => ran.Add(x.Version));
            Check(Installed() == "1.1.0" && !File.Exists(Path.Combine(here, "old.txt")) && Directory.GetDirectories(installs).Length == 1, "an update leaves nothing of the old version");
            bool threw = false;
            try { PluginInstaller.Replace(installs, m.Id, Unpacked("1.2.0"), (x, _) => { ran.Add(x.Version); if (x.Version == "1.2.0") throw new InvalidOperationException("no"); }); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw && Installed() == "1.1.0" && ran.SequenceEqual(["1.0.0", "1.1.0", "1.2.0", "1.1.0"]) && Directory.GetDirectories(installs).Length == 1, "a failed update puts the old version back");
            using (File.Open(Path.Combine(here, "plugin.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool held = false;
                try { PluginInstaller.MoveAside(installs, m.Id, 300); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { held = true; }
                Check(held && Installed() == "1.1.0", "a module in use is left whole, not half deleted");
            }
            Directory.CreateDirectory(Path.Combine(installs, "org.example.leftover")); // what uninstalling left before 2.8.2
            PluginInstaller.MoveAside(installs, m.Id);
            var after = new PluginHost();
            after.Load(installs);
            Check(after.Engines.Count == 0 && after.Broken.Count == 0, "leftovers are not shown as modules");
            PluginInstaller.Sweep(installs);
            Check(!Directory.EnumerateFileSystemEntries(installs).Any(), "leftovers are cleared");

            // What an uninstalled module kept for the user goes too; another module's stays.
            var (keptSettings, keptData) = (ModuleSettings.Folder, ModuleCleanup.DataRoot);
            try
            {
                ModuleSettings.Folder = Path.Combine(dir, "settings");
                ModuleCleanup.DataRoot = Path.Combine(dir, "data");
                foreach (var id in new[] { m.Id, "org.example.other" })
                {
                    ModuleSettings.Save(id, "k", "v", secret: false);
                    Directory.CreateDirectory(Path.Combine(ModuleCleanup.DataRoot, id, "sub"));
                }
                ModuleCleanup.Forget(m.Id, m, dir, line => Check(false, line));
                ModuleCleanup.Forget("..", null, dir);
                Check(ModuleSettings.Load(m.Id).Count == 0 && !Directory.Exists(Path.Combine(ModuleCleanup.DataRoot, m.Id)), "settings and data are deleted");
                Check(ModuleSettings.Load("org.example.other").Count == 1 && Directory.Exists(Path.Combine(ModuleCleanup.DataRoot, "org.example.other", "sub")), "only its own");
            }
            finally { (ModuleSettings.Folder, ModuleCleanup.DataRoot) = (keptSettings, keptData); }
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }

        Check(PluginInstaller.ModuleFiles.Keys.All(Modules.All.Contains), "module files name known modules");
        // nekodrop's own modules: one manifest each, in the same format.
        var own = Modules.Manifests;
        Check(own.Select(x => x.Module).SequenceEqual(Modules.All), "a built-in manifest for every module");
        // The installer's list is the third copy of the module names (CI runs this from the repository root).
        var installer = Path.Combine("installer", "install.ps1");
        if (File.Exists(installer))
        {
            var m2 = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(installer), @"\$NekoModules = @\(([^)]*)\)");
            var names = System.Text.RegularExpressions.Regex.Matches(m2.Groups[1].Value, "'([a-z0-9]+)'").Select(x => x.Groups[1].Value);
            Check(m2.Success && names.SequenceEqual(Modules.All), "install.ps1's $NekoModules match Modules.All: " + string.Join(",", names));
        }
        Check(own.All(x => x.Builtin && x.Api == PluginManifest.CurrentApi && x.Id == "org.nekodrop." + x.Module), "built-in manifests");
        Check(own.All(x => x.DisplayName.Length > 0 && !x.DisplayName.StartsWith("store.item.", StringComparison.Ordinal)), "built-in names resolve");
        Check(PluginInstaller.ModuleFiles.TryGetValue(Modules.QuickShare, out var qsFiles) && qsFiles.SequenceEqual(["quickshare"]), "quick share files");
        Check(PluginInstaller.ModuleFiles.TryGetValue(Modules.Clash, out var clashFiles) && clashFiles.SequenceEqual(["nekodrop-flclash-link.*"]), "clash files");
        Check(Rejects(Good.Replace("\"kind\"", "\"builtin\": true, \"kind\"")), "third party cannot be builtin");
        Check(Rejects(Good.Replace("\"A sample\"", "\"@store.title\"")), "third party cannot use nekodrop strings");
        Check(Rejects(Good.Replace("org.example.echo", "org.nekodrop.echo")), "org.nekodrop ids are reserved");

        // api 2: permissions are enforced.
        var v2Json = Good.Replace("\"kind\"", "\"api\": 2, \"permissions\": [\"lan\", \"send-files\", \"notify\"], \"kind\"");
        var v2 = PluginManifest.Parse(v2Json);
        Check(v2.Api == 2 && v2.Has("send-files") && !v2.Has("receive-files") && v2.Has("notify") && !v2.Has("clipboard"), "api 2 permissions");
        Check(m.Api == 1 && m.Has("send-files") && m.Has("receive-files") && !m.Has("notify"), "api 1 keeps send and receive, no calls");
        Check(Rejects(Good.Replace("\"kind\"", "\"api\": 2, \"permissions\": [\"lan\", \"root\"], \"kind\"")), "unknown permission");
        Check(Rejects(Good.Replace("\"kind\"", "\"api\": 2, \"permissions\": [\"send-files\"], \"kind\"")), "firewall without lan");
        Check(Rejects(Good.Replace("\"kind\"", "\"api\": 9, \"kind\"")), "api from the future");
        var e2 = new PluginBridgeEngine(v2, Path.GetTempPath());
        Check(e2.TestIncoming(new JsonObject { ["event"] = "asked", ["id"] = "r1" }) is null, "no receive-files: asked dropped");
        Check(e2.TestIncoming(new JsonObject { ["event"] = "peer", ["id"] = "p" }) is not null, "send-files: peer passes");
        string? calledName = null;
        e2.Call += (_, name, _, _) => calledName = name;
        Check(e2.TestIncoming(new JsonObject { ["call"] = "notify", ["seq"] = 1, ["title"] = "x" }) is null && calledName == "notify", "declared call passes");
        calledName = null;
        e2.TestIncoming(new JsonObject { ["call"] = "notify", ["seq"] = 2, ["title"] = "x" });
        Check(calledName is null, "notify rate limit");
        e2.TestIncoming(new JsonObject { ["call"] = "clipboard", ["seq"] = 3, ["text"] = "x" });
        Check(calledName is null, "undeclared call refused");
        var e1 = new PluginBridgeEngine(m, Path.GetTempPath());
        e1.Call += (_, name, _, _) => calledName = name;
        e1.TestIncoming(new JsonObject { ["call"] = "notify", ["seq"] = 1, ["title"] = "x" });
        Check(calledName is null, "api 1: no calls");

        // Dialogs: checked text, one at a time, and a pause after the user closed one.
        static string DialogError(string json)
        {
            try { ModuleDialog.Parse((JsonObject)JsonNode.Parse(json)!); return ""; }
            catch (FormatException e) { return e.Message; }
        }
        var ask = ModuleDialog.Parse((JsonObject)JsonNode.Parse("""{"title": " Pair\nnow? ", "text": "a\r\nb\u202Ec\u0007", "buttons": ["No", "Yes"], "input": {"label": "Code", "maxLength": 6, "value": "12345678"}}""")!);
        Check(ask.Title == "Pair now?" && ask.Text == "a\nbc" && ask.Buttons.SequenceEqual(["No", "Yes"]), "dialog: text without control characters");
        Check(ask.Input is { Label: "Code", MaxLength: 6, Value: "123456" }, "dialog: text box");
        Check(DialogError("""{"title": "x"}""") == "" && DialogError("""{"text": "x"}""") == "title is missing", "dialog: a title is enough, and needed");
        Check(DialogError("""{"title": "x", "buttons": []}""") != "" && DialogError("""{"title": "x", "buttons": ["1", "2", "3", "4"]}""") != "" &&
              DialogError("""{"title": "x", "buttons": [" "]}""") != "" && DialogError("""{"title": "x", "buttons": "OK"}""") != "", "dialog: bad buttons");
        Check(DialogError("""{"title": 1}""") != "" && DialogError("""{"title": "x", "input": true}""") != "" &&
              DialogError("""{"title": "x", "input": {"maxLength": 0}}""") != "", "dialog: bad values");
        Check(ModuleDialog.Parse(new JsonObject { ["title"] = new string('x', 99), ["text"] = new string('y', 5000) }) is { Title.Length: 64, Text.Length: 1000 }, "dialog: long text is cut");
        var gate = new ModuleDialogGate();
        Check(gate.Enter(5000) is null && gate.Enter(9000) == "busy", "dialog: one at a time");
        gate.Leave(5100, answered: true);
        Check(gate.Enter(5200) == "too often" && gate.Enter(6000) is null, "dialog: one a second");
        gate.Leave(7000, answered: false);
        Check(gate.Enter(36_000) == "too often" && gate.Enter(37_000) is null, "dialog: a pause after one was closed");
        calledName = null;
        e2.TestIncoming(new JsonObject { ["call"] = "show_dialog", ["seq"] = 6, ["title"] = "x" });
        Check(calledName is null, "dialog: refused without the permission");
        var e3 = new PluginBridgeEngine(PluginManifest.Parse(v2Json.Replace("notify", "dialog")), Path.GetTempPath());
        int dialogs = 0;
        e3.Call += (_, name, _, _) => { if (name == "show_dialog") dialogs++; };
        e3.TestIncoming(new JsonObject { ["call"] = "show_dialog", ["seq"] = 1 });
        Check(dialogs == 0, "dialog: a bad one never opens");
        e3.TestIncoming(new JsonObject { ["call"] = "show_dialog", ["seq"] = 2, ["title"] = "x" });
        e3.TestIncoming(new JsonObject { ["call"] = "show_dialog", ["seq"] = 3, ["title"] = "x" });
        Check(dialogs == 1, "dialog: opens with the permission, once");
        e3.DialogDone(2, null, null);
        e3.TestIncoming(new JsonObject { ["call"] = "show_dialog", ["seq"] = 4, ["title"] = "x" });
        Check(dialogs == 1 && PluginPermissions.Optional.Contains(PluginPermissions.Dialog), "dialog: closing it holds the next, and the user can turn them off");

        // Bluetooth advertisements: built from hex, Apple's refused, what is heard reads back.
        static string? Advert(string json)
        {
            try { ModuleBluetooth.Advertisement((JsonObject)JsonNode.Parse(json)!); return null; }
            catch (FormatException e) { return e.Message; }
        }
        Check(Advert("""{"company": 65535, "data": "0102"}""") is null, "ble: manufacturer data");
        Check(Advert("""{"service": "fe2c", "serviceData": "fc12"}""") is null, "ble: 16-bit service data");
        Check(Advert("""{"service": "0000fe2c-0000-1000-8000-00805f9b34fb", "serviceData": "01"}""") is null, "ble: 128-bit service data");
        Check(Advert("""{"company": 76, "data": "0512"}""") is not null, "ble: no Apple beacons");
        Check(Advert("""{"company": "x"}""") is not null && Advert("""{"company": 1, "data": "zz"}""") is not null && Advert("{}") is not null, "ble: bad advertisements");
        Check(Advert("""{"company": 1, "data": "REPEAT"}""".Replace("REPEAT", new string('0', 60))) is not null, "ble: too long");
        Check(Advert("""{"company": 1, "data": "REPEAT", "extended": true}""".Replace("REPEAT", new string('0', 60))) is null, "ble: extended takes more");
        Check(ModuleLinks.Address(new JsonObject { ["address"] = "0a:1B:2c:3D:4e:5F" }) == 0x0A1B2C3D4E5F &&
              ModuleLinks.AddressText(0x0A1B2C3D4E5F) == "0A:1B:2C:3D:4E:5F", "bluetooth: addresses");
        Check(ModuleLinks.Uuid(new JsonObject { ["u"] = "fe2c" }, "u") == Guid.Parse("0000fe2c-0000-1000-8000-00805f9b34fb"), "bluetooth: short UUIDs");
        Check(ModuleLinks.PropertyNames(ModuleLinks.ParseProperties(new JsonArray("read", "notify"))).ToJsonString() == """["read","notify"]""", "gatt: properties");
        Check(ModuleLinks.SdpText("ab").SequenceEqual(new byte[] { 0x25, 2, 0x61, 0x62 }), "rfcomm: service name");
        using (var links = new ModuleLinks(_ => { }, () => 0, _ => { }))
        {
            string Error(string call, string json)
            {
                try { links.HandleAsync(call, (JsonObject)JsonNode.Parse(json)!).GetAwaiter().GetResult(); return ""; }
                catch (Exception e) when (e is FormatException or IOException) { return e.Message; }
            }
            Check(Error("gatt_connect", """{"address": "x"}""").StartsWith("address"), "gatt: bad address");
            Check(Error("gatt_read", """{"conn": 7, "handle": 1}""") == "no conn 7", "gatt: unknown connection");
            Check(Error("gatt_serve", """{"service": "fff0", "characteristics": []}""").Contains("characteristics"), "gatt: a server needs characteristics");
            Check(Error("gatt_serve", """{"service": "fff0", "characteristics": [{"uuid": "fff1", "properties": ["fly"]}]}""").Contains("fly"), "gatt: unknown property");
            Check(Error("rfcomm_send", """{"conn": 1, "data": ""}""") == "no conn 1", "rfcomm: unknown connection");
        }
        Check(PluginBridgeEngine.Calls.Keys.Where(ModuleLinks.Handles).All(c => PluginBridgeEngine.Calls[c] == PluginPermissions.Bluetooth), "links need the bluetooth permission");
        e2.TestIncoming(new JsonObject { ["call"] = "gatt_connect", ["seq"] = 5, ["address"] = "0A:1B:2C:3D:4E:5F" });
        Check(!e2.Allows(PluginPermissions.Bluetooth), "no bluetooth without the permission");
        var uuid = Guid.Parse("12345678-9abc-def0-1122-334455667788");
        var wire = uuid.ToByteArray(bigEndian: true);
        Array.Reverse(wire);
        var heard = ModuleBluetooth.Heard(0x0A0B0C0D0E0F, -50, "x", [], [(0xFF, [0x4C, 0x00, 0xAB]), (0x16, [0x2C, 0xFE, 0x01]), (0x21, [.. wire, 0x02])]);
        Check((string?)heard["address"] == "0A:0B:0C:0D:0E:0F" && (string?)heard["manufacturer"]!["76"] == "ab" &&
              (string?)heard["serviceData"]!["fe2c"] == "01" && (string?)heard["serviceData"]![uuid.ToString()] == "02", "ble: what is heard");

        // settings: declared, checked, handed over as config, a change restarts.
        var withSettings = PluginManifest.Parse(Good.Replace("\"kind\"", """
            "api": 2, "permissions": ["lan", "send-files"],
            "settings": [
              { "key": "port", "type": "number", "label": "Port", "default": 5000, "min": 1024, "max": 65535 },
              { "key": "fast", "type": "switch", "label": { "en": "Fast", "zh": "快速" } },
              { "key": "mode", "type": "choice", "label": "Mode", "options": [ { "value": "a", "label": "A" }, { "value": "b", "label": "B" } ] },
              { "key": "server", "type": "text", "label": "Server", "maxLength": 10 }
            ],
            "kind"
            """));
        Check(withSettings.Settings.Count == 4, "settings parsed");
        var port = withSettings.Settings[0];
        Check(port.Value(null)?.GetValue<double>() == 5000 && port.Value("80")?.GetValue<double>() == 5000 && port.Value("6000")?.GetValue<double>() == 6000, "number range");
        Check(withSettings.Settings[2].Value("c")?.GetValue<string>() == "a" && withSettings.Settings[2].Value("b")?.GetValue<string>() == "b", "choice options");
        Check(withSettings.Settings[3].Value("01234567890")?.GetValue<string>() == "", "text max length");
        Check(withSettings.Settings[1].Value(null)?.GetValue<bool>() == false, "switch default");
        Check(Rejects(Good.Replace("\"kind\"", "\"settings\": [ { \"key\": \"1x\", \"type\": \"switch\", \"label\": \"x\" } ], \"kind\"")), "bad setting key");
        Check(Rejects(Good.Replace("\"kind\"", "\"settings\": [ { \"key\": \"x\", \"type\": \"color\", \"label\": \"x\" } ], \"kind\"")), "unknown setting type");
        Check(Rejects(Good.Replace("\"kind\"", "\"settings\": [ { \"key\": \"x\", \"type\": \"number\", \"label\": \"x\", \"default\": 5, \"min\": 10 } ], \"kind\"")), "default out of range");
        // Values live in one file per module; secrets are encrypted for this Windows user.
        var savedFolder = ModuleSettings.Folder;
        ModuleSettings.Folder = Path.Combine(Path.GetTempPath(), "nekodrop-module-settings-selftest-" + Environment.ProcessId);
        try
        {
            var es = new PluginBridgeEngine(withSettings, Path.GetTempPath());
            var s1 = new Settings();
            var key1 = es.TestStartKey(s1);
            Check(key1.Contains("\"port\":5000") && key1.Contains("\"mode\":\"a\""), "config defaults");
            ModuleSettings.Save(withSettings.Id, "port", "7000", secret: false);
            var key2 = es.TestStartKey(s1);
            Check(key2.Contains("\"port\":7000") && key2 != key1, "a settings change restarts the module");
            ModuleSettings.Save(withSettings.Id, "token", "hunter2-secret", secret: true);
            var onDisk = File.ReadAllText(Path.Combine(ModuleSettings.Folder, withSettings.Id + ".json"));
            Check(!onDisk.Contains("hunter2-secret") && onDisk.Contains("dpapi:"), "a secret is not stored in plain text");
            Check(ModuleSettings.Load(withSettings.Id).GetValueOrDefault("token") == "hunter2-secret", "a secret reads back");
            Check(PluginManifest.Parse(Good.Replace("\"kind\"", "\"settings\": [ { \"key\": \"token\", \"type\": \"secret\", \"label\": \"Token\" } ], \"kind\"")).Settings[0].Type == "secret", "secret setting type");
            // 2.7.4 kept the values in settings.json: moved once, then gone from it.
            var legacy = new Settings { PluginSettings = new() { ["org.example.old"] = new() { ["fast"] = "true" } } };
            Check(ModuleSettings.Migrate(legacy) && legacy.PluginSettings is null &&
                  ModuleSettings.Load("org.example.old").GetValueOrDefault("fast") == "true", "settings.json values migrate to module files");
            Check(!ModuleSettings.Migrate(legacy), "migration runs once");
            Check(!System.Text.Json.JsonSerializer.Serialize(legacy).Contains("PluginSettings"), "settings.json no longer carries module values");
        }
        finally
        {
            try { Directory.Delete(ModuleSettings.Folder, true); } catch (Exception) { }
            ModuleSettings.Folder = savedFolder;
        }

        // The online store: the official list is accepted only with the store key's signature.
        var signed = System.Text.Encoding.ASCII.GetBytes("nekodrop-store selftest\n");
        const string sig = "MEUCIQDbCc/SNFMUBy93+EqKf35LV8oSpFMGAFp2QIftCKoh3AIgONigVMAWqDK5Au2Wsq31Da77pBNI3d9iSLPSpIMefWo=";
        Check(StoreCatalog.Verify(signed, sig), "store signature");
        Check(!StoreCatalog.Verify(System.Text.Encoding.ASCII.GetBytes("nekodrop-store selftesT\n"), sig), "changed list refused");
        Check(!StoreCatalog.Verify(signed, "bm90IGEgc2lnbmF0dXJl"), "bad signature refused");
        // The offline backup key alone, and next to a bad line (rotation).
        const string backupSig = "MEQCICAmL4FVQfJy/NJ05DNxB2SQ6lZm3ZJ65oRb9OviH3ElAiASX0ZkEOIgK7mu7qvJgwv7BvYZZTbDhRbaGZU/lt/g4w==";
        Check(StoreCatalog.Verify(signed, backupSig), "backup key signature");
        Check(StoreCatalog.Verify(signed, "bm90IGEgc2lnbmF0dXJl\n" + backupSig + "\n"), "one good line among several");
        Check(!StoreCatalog.Verify(signed, backupSig, [StoreCatalog.PublicKeys[0]]), "a key that is not trusted does not count");
        Check(StoreCatalog.PublicKeys.Distinct().Count() == 2, "two distinct trusted keys");
        Check(StoreCatalog.NormalizeRepo("https://github.com/someone/my-module.git") == "someone/my-module", "source from a link");
        Check(StoreCatalog.NormalizeRepo("../evil") is null && StoreCatalog.NormalizeRepo("a/b/c") is null, "bad sources refused");
        var index = $$"""
            { "format": 1, "plugins": [
              { "manifest": {{v2Json}}, "download": "https://github.com/x/y/releases/download/t/a.nekoplugin", "sha256": "{{new string('a', 64)}}", "size": 10 },
              { "manifest": {{v2Json}}, "download": "http://insecure/a.nekoplugin", "sha256": "{{new string('a', 64)}}" },
              { "manifest": { "id": "bad" } }
            ] }
            """;
        var problems = new List<string>();
        var listed = StoreCatalog.ParseIndex(index, StoreCatalog.Official, reviewed: true, problems);
        Check(listed.Count == 1 && listed[0].Reviewed && listed[0].Manifest.Id == "org.example.echo", "index entries");
        Check(problems.Count == 2, "bad index entries skipped: " + string.Join("; ", problems));
        // Themes: a "themes" list beside the modules, and kinds an older client does not know.
        var withThemes = $$"""
            { "format": 1, "plugins": [
              { "type": "something-new", "anything": 1 },
              { "manifest": {{v2Json}}, "download": "https://github.com/x/y/releases/download/t/a.nekoplugin", "sha256": "{{new string('a', 64)}}", "size": 10 }
            ], "themes": [
              { "type": "theme", "id": "sakura", "name": "Sakura", "author": "someone", "version": "1.0",
                "preview": "https://raw.githubusercontent.com/zheznanohana/nekodrop-store/main/themes/sakura/preview.png",
                "download": "https://raw.githubusercontent.com/zheznanohana/nekodrop-store/main/themes/sakura/sakura.nekotheme",
                "sha256": "{{new string('c', 64)}}", "size": 1234 },
              { "type": "theme", "id": "Bad Id", "name": "x", "download": "https://a/b", "sha256": "{{new string('c', 64)}}" },
              { "type": "theme", "id": "insecure", "name": "x", "download": "http://a/b", "sha256": "{{new string('c', 64)}}" },
              { "type": "palette", "id": "later-kind" }
            ] }
            """;
        problems.Clear();
        var modulesBeside = StoreCatalog.ParseIndex(withThemes, StoreCatalog.Official, reviewed: true, problems);
        Check(modulesBeside.Count == 1 && problems.Count == 0, "an unknown kind of entry is skipped quietly: " + string.Join("; ", problems));
        var themes = StoreCatalog.ParseThemes(withThemes, StoreCatalog.Official, reviewed: true, problems);
        Check(themes.Count == 1 && themes[0].Id == "sakura" && themes[0].Sha256 == new string('c', 64) && themes[0].Reviewed &&
              themes[0].Preview.EndsWith("preview.png"), "theme entries");
        Check(problems.Count == 2, "bad theme entries skipped: " + string.Join("; ", problems));
        Check(StoreCatalog.ParseThemes(index, StoreCatalog.Official, true).Count == 0, "an index without themes");
        Check(StoreCatalog.ParseIndex("""{ "themes": [] }""", "a/b", false).Count == 0, "a themes-only catalog");
        var release = """{ "assets": [ { "name": "x.nekoplugin", "browser_download_url": "https://github.com/a/b/releases/download/v1/x.nekoplugin", "size": 5, "digest": "sha256:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB" } ] }""";
        var fromRepo = StoreCatalog.ParseModuleRepo("a/b", v2Json, release);
        Check(!fromRepo.Reviewed && fromRepo.Source == "a/b" && fromRepo.Sha256 == new string('b', 64), "a module repository");
        // The sample in docs/plugins (CI runs this from the repository root).
        var sample = Path.Combine("docs", "plugins", "folder-drop", "plugin.json");
        if (File.Exists(sample))
            try { Check(PluginManifest.Parse(File.ReadAllText(sample)).Id == "org.nekodrop.sample.folder-drop", "sample plugin id"); }
            catch (FormatException ex) { Check(false, "sample plugin: " + ex.Message); }

        // api 3 (NPP-User v3): integration kind, capabilities, dynamic-network, service-state, send-urls, radio-yield.
        var v3Json = """
        {
          "api": 3,
          "id": "org.example.v3",
          "name": "V3 Bridge",
          "version": "1.0.0",
          "kind": "integration",
          "category": "integration",
          "entry": { "type": "python", "script": "bridge.py" },
          "permissions": ["send-files", "send-urls", "service-state", "network-events"],
          "capabilities": ["send-urls", "dynamic-network", "radio-yield"]
        }
        """;
        var v3 = PluginManifest.Parse(v3Json);
        Check(v3.Api == 3 && v3.Kind == "integration" && v3.Has(PluginPermissions.ServiceState) &&
              v3.Has(PluginPermissions.SendUrls) && v3.Has(PluginPermissions.NetworkEvents) &&
              v3.HasCapability(PluginCapabilities.DynamicNetwork) && v3.HasCapability(PluginCapabilities.RadioYield),
              "api 3 manifest parses integration kind, permissions, and capabilities");
        Check(Rejects(v3Json.Replace("\"api\": 3", "\"api\": 2")), "api 2 rejects integration kind / v3 fields");
        Check(Rejects(v2Json.Replace("\"notify\"", "\"service-state\"")), "api 2 rejects v3-only permissions");
        Check(Rejects(v2Json.Replace("\"kind\"", "\"capabilities\": [\"radio-yield\"], \"kind\"")), "api 2 rejects capabilities");
        Check(Rejects(v3Json.Replace("\"radio-yield\"", "\"teleport\"")), "api 3 rejects unknown capability");

        var v3Workers = new List<FakeWorker>();
        (string, int)? v3Lan = null;
        using (var ev3 = new PluginBridgeEngine(v3, Path.GetTempPath())
        {
            TestLauncherProvider = () => ("test", []),
            TestAddressProvider = () => v3Lan,
            TestWorkerFactory = (_, _) => { var w = new FakeWorker(); v3Workers.Add(w); return w; },
        })
        {
            var settings = new Settings();
            ev3.Apply(settings);
            Check(v3Workers.Count == 1, "api 3 integration plugin runs without LAN");
            v3Lan = ("192.168.1.5", 24);
            ev3.Apply(settings);
            v3Lan = ("10.0.0.7", 16);
            ev3.Apply(settings);
            Check(v3Workers.Count == 1 && !v3Workers[0].HasExited &&
                  v3Workers[0].Lines.Any(l => l.Contains("\"do\":\"network\"") && l.Contains("\"address\":\"10.0.0.7\"") && l.Contains("\"prefix\":16")),
                  "api 3 dynamic-network pushes in-place update without restarting worker");

            // service-state must sanitize sensitive Wi-Fi fields (known/networks/ssid).
            ev3.NotifyServiceState(new JsonObject
            {
                ["radio"] = "on",
                ["mode"] = "concurrent",
                ["effectiveMode"] = "concurrent",
                ["channel"] = 149,
                ["wifi"] = "connected",
                ["stationTapId"] = "{11111111-2222-3333-4444-555555555555}",
                ["ssid"] = "TopSecretWiFi",
                ["known"] = new JsonArray("HomeNet"),
                ["networks"] = new JsonArray(new JsonObject { ["ssid"] = "CorpWiFi" }),
            });
            var stateLine = v3Workers[0].Lines.LastOrDefault(l => l.Contains("\"do\":\"service_state\""));
            Check(stateLine is not null && stateLine.Contains("\"stationTapId\":\"{11111111-2222-3333-4444-555555555555}\"") &&
                  stateLine.Contains("\"channel\":149") &&
                  !stateLine.Contains("TopSecretWiFi") && !stateLine.Contains("HomeNet") && !stateLine.Contains("CorpWiFi"),
                  "api 3 service_state forwards safe fields and strips SSIDs/known networks");

            // send-urls unwraps peer id and sets ProtocolSpec.SendsUrls.
            Check(ev3.Spec().SendsUrls, "api 3 send-urls sets ProtocolSpec.SendsUrls");
            ev3.SendUrls("tx9", "plugin:org.example.v3:peer1", ["https://example.org/a"]);
            Check(v3Workers[0].Lines.Any(l => l.Contains("\"do\":\"send_urls\"") && l.Contains("\"peer\":\"peer1\"") && l.Contains("https://example.org/a")),
                  "api 3 send_urls command emitted with unwrapped peer id");

            // radio-yield push.
            ev3.SetRadioYield(true);
            Check(v3Workers[0].Lines.Any(l => l.Contains("\"do\":\"radio_yield\"") && l.Contains("\"on\":true")),
                  "api 3 radio_yield pushed to worker");
        }

        // api 2 plugin without service-state or radio-yield receives neither.
        var v2Workers = new List<FakeWorker>();
        using (var ev2Run = new PluginBridgeEngine(v2, Path.GetTempPath())
        {
            TestLauncherProvider = () => ("test", []),
            TestAddressProvider = () => ("192.168.1.9", 24),
            TestWorkerFactory = (_, _) => { var w = new FakeWorker(); v2Workers.Add(w); return w; },
        })
        {
            ev2Run.Apply(new Settings());
            ev2Run.NotifyServiceState(new JsonObject { ["radio"] = "on", ["channel"] = 6 });
            ev2Run.SetRadioYield(true);
            Check(v2Workers.Count == 1 && !v2Workers[0].Lines.Any(l => l.Contains("service_state") || l.Contains("radio_yield")),
                  "api 2 plugin receives neither service_state nor radio_yield");
            Check(!ev2Run.Spec().SendsUrls, "api 2 plugin without send-urls has SendsUrls=false");
        }

        Console.WriteLine(fails == 0 ? "plugin selftest: ok" : $"plugin selftest: {fails} failed");
        return fails == 0 ? 0 : 1;
    }
}
