// SPDX-License-Identifier: GPL-2.0-only
using System.IO;

namespace NekoDrop;

/// <summary>What installing a package does to the version already on this PC.</summary>
enum InstallKind { New, Update, Same, Downgrade }

/// <summary>Versions of installed third-party modules against packages and the online store.</summary>
static class ModuleUpdates
{
    /// <summary>"1.0" and "1.0.0" are the same version (System.Version says they are not).</summary>
    public static int Compare(string a, string b) => Parse(a).CompareTo(Parse(b));

    static Version Parse(string text) => Version.TryParse(text, out var v)
        ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0)) : new Version(0, 0, 0, 0);

    public static InstallKind Kind(string candidate, string? installed) => installed is null ? InstallKind.New
        : Compare(candidate, installed) switch { > 0 => InstallKind.Update, 0 => InstallKind.Same, _ => InstallKind.Downgrade };

    /// <summary>
    /// The store's newer version of an installed module, or null. It must come from the
    /// official store or from where the module was installed: another source the user added
    /// may list the same id, and must not take the module over as an "update".
    /// </summary>
    public static StoreEntry? Find(PluginManifest installed, string source, IEnumerable<StoreEntry> online, Version running) =>
        online.Where(e => e.Manifest.Id == installed.Id && e.Manifest.FitsVersion(running) &&
                          Kind(e.Manifest.Version, installed.Version) == InstallKind.Update &&
                          (e.Reviewed || source.Length == 0 || string.Equals(e.Source, source, StringComparison.OrdinalIgnoreCase)))
              .OrderByDescending(e => e.Reviewed).FirstOrDefault();

    /// <summary>Permissions a new version asks for that the installed one did not have.</summary>
    public static List<string> AddedPermissions(PluginManifest installed, PluginManifest next) =>
        next.Permissions.Except(installed.Permissions, StringComparer.Ordinal).ToList();
}

/// <summary>
/// What an uninstalled module kept for this Windows user: its --data folder, settings and
/// permission switches, its sandbox profile and its access to the user's folders. Runs in
/// the store as the user; the elevated step may be another account and only handles {app}.
/// Files the module received are the user's and stay.
/// </summary>
static class ModuleCleanup
{
    /// <summary>Each module's --data folder is in here; the self-test points it elsewhere.</summary>
    internal static string DataRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nekodrop", "plugins");

    public static void Forget(string id, PluginManifest? manifest, string saveFolder, Action<string>? log = null)
    {
        if (!ModuleSettings.IsId(id)) return; // a stray folder in {app}\plugins, never a module
        void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
            { log?.Invoke($"plugin {id}: {what} not removed: {e.Message}"); }
        }
        var values = ModuleSettings.Load(id);
        var folders = (manifest?.Settings ?? []).Where(s => s.Type == "folder")
            .Select(s => values.GetValueOrDefault(s.Key, "")).Append(saveFolder).Where(Path.IsPathFullyQualified);
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            Try("access to a folder", () => ModuleSandbox.Revoke(folder, id));
        Try("its settings", () => ModuleSettings.Delete(id));
        var data = Path.Combine(DataRoot, id);
        Try("its data", () => { if (Directory.Exists(data)) Directory.Delete(data, recursive: true); });
        Try("its sandbox", () => ModuleSandbox.Delete(id));
    }
}
