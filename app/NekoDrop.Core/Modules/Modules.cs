using System.IO;
using System.Linq;
using System.Text.Json;

namespace NekoDrop;

/// <summary>
/// Optional parts, turned on in the plugin store (Settings → Plugins). Setup and
/// the store write {app}\modules.json (a new install has only AirDrop and radar):
///   { "modules": ["quickshare", "themes", "radar", "list", ...] }
/// Device views (radar, list, grid) are modules too: one or more (at least one;
/// radar by default), and the panel's switch only offers those.
/// The core (AirDrop and what belongs to it: Apple ID, the Explorer menu, Wi-Fi,
/// the BLE beacon) is always there and is not listed. Without the file (a dev
/// build or an install from before modules existed) every module counts as
/// installed.
/// </summary>
internal static class Modules
{
    public const string QuickShare = "quickshare";
    public const string Huawei = "huaweishare";
    public const string Xiaomi = "xiaomi";
    public const string LocalSend = "localsend";
    public const string Mta = "mta";
    public const string Relay = "relay";
    public const string Clash = "clash";
    public const string Themes = "themes";
    public const string DragFloat = "dragfloat";
    public const string Finder = "finder";
    public const string ViewRadar = "radar";
    public const string ViewList = "list";
    public const string ViewGrid = "grid";
    public static readonly string[] Views = [ViewRadar, ViewList, ViewGrid];

    public static readonly string[] All =
        [QuickShare, Huawei, Xiaomi, LocalSend, Mta, Relay, Clash, Themes, DragFloat, Finder, ViewRadar, ViewList, ViewGrid];

    static HashSet<string>? _installed;

    /// <summary>True when Setup wrote modules.json (the install chose its parts).</summary>
    public static bool Managed { get; private set; }

    static Modules() => Load(Path.Combine(AppContext.BaseDirectory, "modules.json"));

    /// <summary>Reads a modules file; also used by the self-test.</summary>
    internal static void Load(string path)
    {
        _installed = null; Managed = false;
        try
        {
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("modules", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var m in list.EnumerateArray())
                    if (m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } s) set.Add(s.Trim());
            if (!Views.Any(set.Contains)) set.Add(ViewRadar); // a panel always has a view
            _installed = set;
            Managed = true;
        }
        catch (Exception) { _installed = null; Managed = false; } // unreadable: everything on
    }

    /// <summary>Clash TUN switching was turned on for this user by <see cref="ClashTun"/>, not in modules.json.</summary>
    internal static bool ClashAuto { get; set; }

    public static bool Has(string module) => Listed(module) || module == Clash && ClashAuto;

    /// <summary>On in modules.json (or no file, so everything is).</summary>
    internal static bool Listed(string module) => _installed is null || _installed.Contains(module);

    /// <summary>Every module's manifest, built into nekodrop.exe (app/client/modules/*/plugin.json), in <see cref="All"/>'s order.</summary>
    public static IReadOnlyList<PluginManifest> Manifests => _manifests ??= LoadManifests();
    static PluginManifest[]? _manifests;

    static PluginManifest[] LoadManifests()
    {
        var asm = typeof(Modules).Assembly;
        var list = new List<PluginManifest>();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("NekoDrop.Modules.", StringComparison.Ordinal)))
        {
            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            list.Add(PluginManifest.Parse(reader.ReadToEnd(), builtin: true));
        }
        return list.OrderBy(m => Array.IndexOf(All, m.Module)).ToArray();
    }

    /// <summary>Installed device views, in the switch's order.</summary>
    public static string[] InstalledViews => Views.Where(Has).ToArray();

    /// <summary>The view to show: the saved one if installed, else the first installed.</summary>
    public static string ResolveView(string? saved) =>
        saved is not null && Views.Contains(saved) && Has(saved) ? saved : InstalledViews[0];

    /// <summary>
    /// Turns off settings of modules that are not installed and moves the device
    /// view to an installed one, so nothing starts or shows for a part the user left out.
    /// </summary>
    public static void Apply(Settings s)
    {
        if (!Has(QuickShare)) s.QuickShareOn = false;
        if (!Has(Huawei)) s.HuaweiShareOn = false;
        if (!Has(Xiaomi)) s.XiaomiShareOn = false;
        if (!Has(LocalSend)) s.LocalSendOn = false;
        if (!Has(Mta)) s.MtaOn = false;
        if (!Has(Relay)) s.RelayOn = false;
        if (!Has(DragFloat)) s.DragFloatWindow = false;
        if (!Has(Finder)) s.FinderLook = false;
        if (!Has(Themes)) s.Accent = "";
        ClashAuto = s.ClashLink == ClashTun.Auto;
        s.DeviceView = ResolveView(s.DeviceView);
    }
}
