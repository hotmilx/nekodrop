// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>
/// Installs and removes plugins and optional modules. The store (non-elevated)
/// starts nekodrop.exe --plugin-op ... elevated (UAC); that run writes under
/// {app} and the firewall, then exits. Every check that matters is made again in
/// the elevated run, on its own copy of the file: what the user saw (manifest,
/// SHA-256) is what gets installed.
///   --plugin-op install &lt;file.nekoplugin&gt; &lt;sha256&gt; --result &lt;file&gt;
///   --plugin-op update (&lt;file&gt; &lt;sha256&gt; &lt;source&gt; reviewed|unreviewed)... --result &lt;file&gt;
///   --plugin-op remove &lt;id&gt; --result &lt;file&gt;
///   --plugin-op modules &lt;name,name,...&gt; [&lt;folder with module packages&gt;] --result &lt;file&gt;
/// </summary>
internal static class PluginInstaller
{
    public const long MaxPackageBytes = 512L * 1024 * 1024;
    const int MaxEntries = 20000;
    public const string FirewallGroup = "nekodrop plugins";
    /// <summary>In a plugin's folder: where the store got it ({"source": "official" | "owner/repo", "reviewed": bool}).</summary>
    public const string SourceFile = ".nekodrop-source.json";

    /// <summary>
    /// Optional modules that bring files: module -> top-level names in {app} that
    /// only it has. Keep in step with $NekoModules in installer/install.ps1
    /// (--plugin-selftest compares them). Setup always installs these files;
    /// modules.json only says which modules are on.
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> ModuleFiles =>
        Modules.Manifests.Where(m => m.Files.Count > 0).ToDictionary(m => m.Module, m => m.Files.ToArray());

    /// <summary>Exit code of "update" when some modules were updated and others were not.</summary>
    public const int PartlyDone = 2;

    static string App => AppContext.BaseDirectory.TrimEnd('\\');

    public static int Run(string[] args)
    {
        string? result = null;
        int r = Array.IndexOf(args, "--result");
        if (r >= 0 && r + 1 < args.Length) { result = args[r + 1]; args = args.Where((_, i) => i != r && i != r + 1).ToArray(); }
        int op = Array.IndexOf(args, "--plugin-op");
        var rest = op >= 0 ? args[(op + 1)..] : [];
        string message;
        int code = 0;
        try
        {
            message = rest switch
            {
                ["install", var file, var sha] => Install(file, sha, null, false),
                ["install", var file, var sha, var source, var reviewed] => Install(file, sha, source, reviewed == "reviewed"),
                ["update", .. var packages] when packages.Length > 0 && packages.Length % 4 == 0 => Update(packages, out code),
                ["remove", var id] => Remove(id),
                ["modules", var list] => SetModules(list),
                _ => throw new InvalidOperationException("usage: --plugin-op install|update|remove|modules ..."),
            };
        }
        catch (Exception e) when (Expected(e))
        {
            message = e.Message;
            code = 1;
        }
        if (result is not null)
            try { File.WriteAllText(result, message, new UTF8Encoding(false)); } catch (Exception) { }
        return code;
    }

    static bool Expected(Exception e) =>
        e is InvalidOperationException or FormatException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException or System.ComponentModel.Win32Exception;

    // ---- third-party plugins

    /// <summary>Updates several modules under one UAC prompt. One that fails keeps its old version and does not stop the others.</summary>
    static string Update(string[] packages, out int code)
    {
        var failed = new List<string>();
        int done = 0;
        foreach (var p in packages.Chunk(4))
            try { Install(p[0], p[1], p[2], p[3] == "reviewed"); done++; }
            catch (Exception e) when (Expected(e)) { failed.Add($"{Path.GetFileNameWithoutExtension(p[0])}: {e.Message}"); }
        code = failed.Count == 0 ? 0 : done > 0 ? PartlyDone : 1;
        return failed.Count == 0 ? $"updated {done}" : string.Join("\n", failed);
    }

    /// <summary>Reads the manifest of a package without unpacking it (the store shows it before asking).</summary>
    public static PluginManifest ReadManifest(string package)
    {
        using var zip = ZipFile.OpenRead(package);
        var entry = zip.GetEntry(PluginManifest.FileName) ?? throw new FormatException("the package has no plugin.json at its root");
        if (entry.Length > 64 * 1024) throw new FormatException("plugin.json is too large");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return PluginManifest.Parse(reader.ReadToEnd());
    }

    public static string Sha256(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    static string Install(string package, string sha, string? source, bool reviewed)
    {
        // Only the official index is reviewed; a source is a name, never a path.
        if (source is not null && source != StoreCatalog.Official && StoreCatalog.NormalizeRepo(source) is null)
            throw new InvalidOperationException("not a store source: " + source);
        if (source != StoreCatalog.Official) reviewed = false;
        var info = new FileInfo(package);
        if (!info.Exists) throw new IOException("the plugin file is gone");
        if (info.Length > MaxPackageBytes) throw new InvalidDataException("the plugin file is too large");
        var root = PluginHost.Root;
        Directory.CreateDirectory(root);
        Sweep(root);
        var staging = Path.Combine(root, StagingPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            // Our own copy first: the file the user picked may be changed after the check.
            var copy = Path.Combine(staging, "package.zip");
            File.Copy(package, copy);
            if (!string.Equals(Sha256(copy), sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("the plugin file changed after it was checked");
            var manifest = ReadManifest(copy);
            var running = typeof(PluginInstaller).Assembly.GetName().Version ?? new Version(0, 0);
            if (!manifest.FitsVersion(running)) throw new InvalidOperationException($"this plugin needs nekodrop {manifest.MinNekodrop} or later");
            var unpacked = Path.Combine(staging, "files");
            Extract(copy, unpacked, _ => true);
            if (!File.Exists(Path.Combine(unpacked, manifest.Entry))) throw new FormatException($"the package has no {manifest.Entry}");
            // Only the store says where a module came from, never the package itself.
            File.Delete(Path.Combine(unpacked, SourceFile));
            if (source is not null)
                File.WriteAllText(Path.Combine(unpacked, SourceFile),
                    new JsonObject { ["source"] = source, ["reviewed"] = reviewed }.ToJsonString(), new UTF8Encoding(false));
            Replace(root, manifest.Id, unpacked, SetUp);
            return $"installed {manifest.Id} {manifest.Version}";
        }
        finally { try { Directory.Delete(staging, recursive: true); } catch (Exception) { } }
    }

    /// <summary>The module's firewall rules and loopback exemption, in place of those of the version before.</summary>
    static void SetUp(PluginManifest manifest, string folder)
    {
        RemovePluginFirewall(manifest.Id);
        AddPluginFirewall(manifest, folder);
        // Without the rule (the firewall service is off) the module still has the LAN of private networks.
        try { ModuleFirewall.KeepToLan(manifest); } catch (InvalidOperationException) { }
        // Turned off as well when an update no longer asks for it: the exemption outlives the files.
        bool local = manifest.Has(PluginPermissions.LocalApps);
        if (!ModuleSandbox.SetLoopback(manifest.Id, local) && local)
            throw new InvalidOperationException("could not let the module connect to programs on this PC");
    }

    const string RemovedPrefix = ".removed-", StagingPrefix = ".staging-";

    /// <summary>
    /// Puts <paramref name="unpacked"/> in place of the installed version. The old folder is
    /// only moved aside until <paramref name="setUp"/> has run: when anything fails it comes back.
    /// </summary>
    internal static void Replace(string root, string id, string unpacked, Action<PluginManifest, string> setUp)
    {
        var target = Path.Combine(root, id);
        var old = MoveAside(root, id);
        try
        {
            Retry(() => Directory.Move(unpacked, target));
            setUp(ManifestIn(target), target);
        }
        catch (Exception)
        {
            try
            {
                if (MoveAside(root, id) is { } bad) Discard(bad);
                if (old is not null)
                {
                    Retry(() => Directory.Move(old, target));
                    setUp(ManifestIn(target), target);
                }
            }
            catch (Exception) { } // what is reported is why the install failed
            throw;
        }
        if (old is not null) Discard(old);
    }

    static PluginManifest ManifestIn(string folder) => PluginManifest.Parse(File.ReadAllText(Path.Combine(folder, PluginManifest.FileName)));

    /// <summary>
    /// Takes a module's folder out in one step, or not at all: deleting it in place while
    /// something still used it removed plugin.json and left a folder that had to be
    /// uninstalled a second time. Null when there is no such folder.
    /// </summary>
    internal static string? MoveAside(string root, string id, int milliseconds = 8000)
    {
        var target = Path.Combine(root, id);
        if (!Directory.Exists(target)) return null;
        var aside = Path.Combine(root, RemovedPrefix + Guid.NewGuid().ToString("N"));
        Retry(() => Directory.Move(target, aside), milliseconds);
        return aside;
    }

    /// <summary>Deletes a folder that was moved aside. What a virus scanner still holds goes with the next change (<see cref="Sweep"/>).</summary>
    static void Discard(string folder)
    {
        try { Retry(() => { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }, 3000); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A module that was just stopped, or a virus scanner, may hold its files for a moment.</summary>
    static void Retry(Action action, int milliseconds = 8000)
    {
        var until = Environment.TickCount64 + milliseconds;
        while (true)
            try { action(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && Environment.TickCount64 < until) { Thread.Sleep(200); }
    }

    /// <summary>Clears what earlier runs left: folders moved aside, old staging folders, and the empty ones uninstalling left before 2.8.2.</summary>
    internal static void Sweep(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var dir in Directory.GetDirectories(root))
            try
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith(RemovedPrefix, StringComparison.Ordinal) ||
                    name.StartsWith(StagingPrefix, StringComparison.Ordinal) && Directory.GetCreationTimeUtc(dir) < DateTime.UtcNow.AddHours(-1))
                    Directory.Delete(dir, recursive: true);
                else if (!name.StartsWith('.') && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static string Remove(string id)
    {
        var root = Path.GetFullPath(PluginHost.Root);
        var target = Path.GetFullPath(Path.Combine(root, id));
        if (id.Length == 0 || id.Contains("..") || id.IndexOfAny(['\\', '/', ':']) >= 0 ||
            !target.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("not a plugin id: " + id);
        // First, so that a folder still in use leaves the module as it was.
        var aside = MoveAside(root, id);
        RemovePluginFirewall(id);
        ModuleSandbox.SetLoopback(id, false);
        if (aside is not null) Discard(aside);
        Sweep(root);
        ModuleSandbox.Delete(id);
        // What it kept for the user (settings, --data) is deleted by the store, as that user: ModuleCleanup.
        return "removed " + id;
    }

    // ---- first-party modules

    /// <summary>
    /// Turns modules on and off: writes {app}\modules.json. Their files are always
    /// installed by Setup, so nothing is downloaded or deleted here.
    /// </summary>
    static string SetModules(string list)
    {
        var chosen = list.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(m => m.Trim().ToLowerInvariant()).Where(Modules.All.Contains).Distinct().ToList();
        if (!chosen.Any(Modules.Views.Contains)) chosen.Add(Modules.ViewRadar);
        var ordered = Modules.All.Where(chosen.Contains).ToArray();
        File.WriteAllText(Path.Combine(App, "modules.json"),
            new JsonObject { ["modules"] = new JsonArray(ordered.Select(m => (JsonNode?)m).ToArray()) }.ToJsonString(),
            new UTF8Encoding(false));
        return "modules: " + string.Join(",", ordered);
    }

    /// <summary>Unpacks a zip under <paramref name="target"/>; every entry must stay inside and its first folder pass <paramref name="allowTop"/>.</summary>
    public static void Extract(string zipFile, string target, Func<string, bool> allowTop)
    {
        var root = Path.GetFullPath(target).TrimEnd('\\') + "\\";
        using var zip = ZipFile.OpenRead(zipFile);
        if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("the package has too many files");
        long total = 0;
        foreach (var e in zip.Entries)
        {
            total += e.Length;
            if (total > MaxPackageBytes * 4) throw new InvalidDataException("the package unpacks too large");
            var name = e.FullName.Replace('/', '\\');
            if (name.Length == 0 || name.StartsWith('\\') || name.Contains(':') || name.Split('\\').Any(p => p == ".."))
                throw new InvalidDataException("the package has a path outside its folder: " + e.FullName);
            var full = Path.GetFullPath(Path.Combine(root, name));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("the package has a path outside its folder: " + e.FullName);
            if (!allowTop(name.Split('\\')[0])) throw new InvalidDataException("the package has a file it may not have: " + e.FullName);
        }
        foreach (var e in zip.Entries)
        {
            var full = Path.GetFullPath(Path.Combine(root, e.FullName.Replace('/', '\\')));
            if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) { Directory.CreateDirectory(full); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            e.ExtractToFile(full, overwrite: true);
        }
    }

    // ---- firewall (local subnet only, for a plugin's own program)

    static string RuleName(string id, string protocol, string ports) => $"nekodrop plugin {id} {protocol} {ports}";

    static void AddPluginFirewall(PluginManifest m, string folder)
    {
        if (m.Firewall.Count == 0 || !m.Has(PluginPermissions.Lan)) return;
        // The module runs in its own AppContainer, so a rule must name that container
        // (INetFwRule3.LocalAppPackageId); rules for the program alone do not apply to it.
        string program = m.EntryType == "exe" ? Path.Combine(folder, m.Entry) : Path.Combine(App, "python", "python.exe");
        var container = ModuleSandbox.ContainerSid(m.Id);
        var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2") ?? throw new InvalidOperationException("Windows Firewall is not available");
        var ruleType = Type.GetTypeFromProgID("HNetCfg.FWRule") ?? throw new InvalidOperationException("Windows Firewall is not available");
        try
        {
        dynamic policy = Activator.CreateInstance(policyType)!;
        foreach (var (protocol, ports) in m.Firewall)
        {
            dynamic rule = Activator.CreateInstance(ruleType)!;
            rule.Name = RuleName(m.Id, protocol, ports);
            rule.Description = FirewallGroup;
            rule.Protocol = protocol == "tcp" ? 6 : 17;
            rule.LocalPorts = ports;
            rule.RemoteAddresses = "LocalSubnet";
            rule.Direction = 1;  // NET_FW_RULE_DIR_IN
            rule.Action = 1;     // NET_FW_ACTION_ALLOW
            rule.ApplicationName = program;
            rule.LocalAppPackageId = container;
            rule.Profiles = 0x7FFFFFFF;
            rule.Enabled = true;
            policy.Rules.Add(rule);
        }
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { throw new InvalidOperationException("could not add the firewall rules: " + e.Message); }
    }

    static void RemovePluginFirewall(string id)
    {
        // Rule names carry the id; netsh deletes by name, so list ours first.
        var names = RuleNames().Where(n => n.StartsWith($"nekodrop plugin {id} ", StringComparison.Ordinal)).Distinct();
        foreach (var name in names) Netsh("advfirewall", "firewall", "delete", "rule", $"name={name}");
        ModuleFirewall.Remove(id);
    }

    static IEnumerable<string> RuleNames()
    {
        var output = Netsh("advfirewall", "firewall", "show", "rule", "name=all", "dir=in");
        foreach (var line in output.Split('\n'))
        {
            int i = line.IndexOf("nekodrop plugin ", StringComparison.Ordinal);
            if (i >= 0) yield return line[i..].Trim();
        }
    }

    static string Netsh(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start);
        if (p is null) return "";
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        return output;
    }
}
