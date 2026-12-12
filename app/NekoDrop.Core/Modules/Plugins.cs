// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NekoDrop;

/// <summary>
/// What a third-party module may do through nekodrop (plugin.json "permissions",
/// api 2). nekodrop enforces them in <see cref="PluginBridgeEngine"/>: events and
/// calls a module did not declare are dropped or refused. The user sees each one,
/// in plain words, before installing.
/// </summary>
public static class PluginPermissions
{
    /// <summary>Inbound firewall rules for the ports in "firewall" (local subnet only).</summary>
    public const string Lan = "lan";
    /// <summary>Shows devices and is sent files (events peer, peer_gone, send).</summary>
    public const string SendFiles = "send-files";
    /// <summary>Asks to deliver files (events asked, incoming, stored, lost).</summary>
    public const string ReceiveFiles = "receive-files";
    /// <summary>call notify: a Windows notification under the module's name.</summary>
    public const string Notify = "notify";
    /// <summary>call open_url: opens an http(s) link after the user agrees.</summary>
    public const string OpenUrl = "open-url";
    /// <summary>call clipboard: puts text on the clipboard; nekodrop says so.</summary>
    public const string Clipboard = "clipboard";
    /// <summary>Reach the internet (the sandbox's internetClient capability); without it only the local network.</summary>
    public const string Internet = "internet";
    /// <summary>Bluetooth through nekodrop: BLE scans and advertisements (<see cref="ModuleBluetooth"/>), GATT and RFCOMM (<see cref="ModuleLinks"/>).</summary>
    public const string Bluetooth = "bluetooth";
    /// <summary>Windows' Wi-Fi API: list, join and leave networks (the sandbox's wiFiControl capability).</summary>
    public const string Wifi = "wifi";
    /// <summary>Programs on this PC over 127.0.0.1 (a loopback exemption, made at install).</summary>
    public const string LocalApps = "local-apps";
    /// <summary>call read_clipboard: the text on the clipboard.</summary>
    public const string ClipboardRead = "clipboard-read";
    /// <summary>call show_dialog: a window with the module's text, buttons and at most one text box, drawn by nekodrop.</summary>
    public const string Dialog = "dialog";
    /// <summary>Receives sanitized radio/service state updates (api 3, no Wi-Fi credentials or SSIDs).</summary>
    public const string ServiceState = "service-state";
    /// <summary>Receives web URL sends ({"do":"send_urls",...}, api 3).</summary>
    public const string SendUrls = "send-urls";
    /// <summary>Receives in-place LAN address/prefix updates ({"do":"network",...}, api 3).</summary>
    public const string NetworkEvents = "network-events";
    public static readonly string[] V3Only = [ServiceState, SendUrls, NetworkEvents];
    public static readonly string[] All = [Lan, SendFiles, ReceiveFiles, Notify, OpenUrl, Clipboard, Internet, Bluetooth, Wifi, LocalApps, ClipboardRead, Dialog, ServiceState, SendUrls, NetworkEvents];
    /// <summary>
    /// Those the user can turn off for an installed module. The others are what the module is
    /// for (sending, receiving) or are set up by the elevated install (lan, local-apps).
    /// </summary>
    public static readonly string[] Optional = [Internet, Bluetooth, Wifi, Notify, OpenUrl, Clipboard, ClipboardRead, Dialog, ServiceState, NetworkEvents];

    /// <summary>Beside the module's own settings; its keys start with a letter, so this is never one of them.</summary>
    const string DeniedKey = "$denied";
    public static HashSet<string> Denied(string id) =>
        ModuleSettings.Load(id).TryGetValue(DeniedKey, out var list) ? [.. list.Split(',').Where(Optional.Contains)] : [];
    public static void SetAllowed(string id, string permission, bool allowed)
    {
        var denied = Denied(id);
        if (allowed) denied.Remove(permission); else denied.Add(permission);
        ModuleSettings.Save(id, DeniedKey, string.Join(",", denied), secret: false);
    }
}

/// <summary>
/// Optional runtime capabilities a plugin declares in plugin.json "capabilities" (api 3).
/// Unlike permissions, capabilities describe protocol features the plugin implements.
/// </summary>
public static class PluginCapabilities
{
    public const string SendUrls = "send-urls";
    public const string DynamicNetwork = "dynamic-network";
    public const string RadioYield = "radio-yield";
    public const string QrPairing = "qr-pairing";
    public const string RelayEligible = "relay-eligible";
    public static readonly string[] All = [SendUrls, DynamicNetwork, RadioYield, QrPairing, RelayEligible];
}

/// <summary>
/// One option a module shows in Settings (plugin.json "settings"). nekodrop draws
/// the control, keeps the value per user and hands the values to the module in a
/// "config" message when it starts; a change restarts the module.
/// </summary>
public sealed record PluginSetting(
    string Key,
    string Type,
    IReadOnlyDictionary<string, string> Label,
    IReadOnlyDictionary<string, string> Hint,
    JsonNode? Default,
    double? Min,
    double? Max,
    int MaxLength,
    IReadOnlyList<(string Value, IReadOnlyDictionary<string, string> Label)> Options)
{
    public static readonly string[] Types = ["switch", "text", "number", "choice", "folder", "secret"];
    public string DisplayLabel => PluginManifest.PickText(Label) ?? Key;
    public string DisplayHint => PluginManifest.PickText(Hint) ?? "";

    /// <summary>The value to hand to the module: the stored text if it is valid for this option, else the default.</summary>
    public JsonNode? Value(string? stored)
    {
        if (stored is not null)
            switch (Type)
            {
                case "switch" when bool.TryParse(stored, out var b): return JsonValue.Create(b);
                case "number" when double.TryParse(stored, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                                   && (Min is null || d >= Min) && (Max is null || d <= Max):
                    return JsonValue.Create(d);
                case "choice" when Options.Any(o => o.Value == stored): return JsonValue.Create(stored);
                case "text" or "folder" or "secret" when stored.Length <= MaxLength: return JsonValue.Create(stored);
            }
        return Default?.DeepClone();
    }

    /// <summary>A value as Settings stores it (invariant text).</summary>
    public static string Store(JsonNode? value) => value switch
    {
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => "",
    };
}

/// <summary>
/// plugin.json: the one manifest format for every module (docs/MODULE-GUIDE.md).
/// Third-party modules are .nekoplugin packages: share protocols that run out of
/// process and speak the bridge protocol (JSON lines on stdin/stdout), like Quick
/// Share and Huawei Share. nekodrop's own modules carry the same manifest, built
/// into nekodrop.exe (app/client/modules/*/plugin.json), with "builtin": true.
/// </summary>
public sealed record PluginManifest(
    string Id,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyDictionary<string, string> Description,
    string Version,
    string Kind,
    string Category,
    string MinNekodrop,
    string EntryType,
    string Entry,
    IReadOnlyList<string> Args,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Requires,
    IReadOnlyList<(string Protocol, string Ports)> Firewall,
    string Publisher,
    string Homepage)
{
    public const string FileName = "plugin.json";
    /// <summary>The newest manifest api this nekodrop speaks.</summary>
    public const int CurrentApi = 3;
    /// <summary>Minimum manifest api accepted for new store submissions (permissions enforced).</summary>
    public const int MinStoreApi = 2;
    public static readonly string[] Categories = ["ui", "protocol", "account", "integration", "tool"];
    /// <summary>Kinds a third-party module may have on api 1-2.</summary>
    public static readonly string[] Kinds = ["transport"];
    /// <summary>Kinds a third-party module may have on api 3+ (transport or integration).</summary>
    public static readonly string[] V3Kinds = ["transport", "integration"];
    public static readonly string[] BuiltinKinds = ["transport", "ui", "account", "integration"];
    static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9.-]{2,63}$", RegexOptions.CultureInvariant);
    static readonly Regex VersionPattern = new(@"^\d{1,4}(\.\d{1,4}){1,3}$", RegexOptions.CultureInvariant);
    static readonly Regex PortsPattern = new(@"^\d{1,5}(-\d{1,5})?$", RegexOptions.CultureInvariant);
    static readonly Regex EntryPattern = new(@"^[A-Za-z0-9_.\-/\\]{1,120}$", RegexOptions.CultureInvariant);
    static readonly Regex KeyPattern = new("^[A-Za-z][A-Za-z0-9_]{0,31}$", RegexOptions.CultureInvariant);
    static readonly Regex ModulePattern = new("^[a-z][a-z0-9]{1,31}$", RegexOptions.CultureInvariant);
    static readonly Regex FilePattern = new(@"^[A-Za-z0-9_.\-]{1,64}(\.\*)?$", RegexOptions.CultureInvariant);

    /// <summary>1: beta format (no calls). 2: permissions enforced. 3: integration kind, capabilities, service-state, send-urls, dynamic-network.</summary>
    public int Api { get; init; } = 1;
    public IReadOnlyList<string> Capabilities { get; init; } = [];
    public IReadOnlyList<PluginSetting> Settings { get; init; } = [];
    /// <summary>One of nekodrop's own modules (only from the manifests built into nekodrop.exe).</summary>
    public bool Builtin { get; init; }
    /// <summary>For a built-in module: its name in modules.json (quickshare, radar, …).</summary>
    public string Module { get; init; } = "";
    /// <summary>For a built-in module: the top-level names in {app} that only it has.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    /// <summary>What nekodrop lets this module do. Api 1 manifests keep what the beta allowed.</summary>
    public bool Has(string permission) => Api >= 2
        ? Permissions.Contains(permission)
        // The 2.7.5-beta-1 format had no permissions: it keeps sending, receiving and the network it had.
        : permission is PluginPermissions.SendFiles or PluginPermissions.ReceiveFiles or PluginPermissions.Internet ||
          permission == PluginPermissions.Lan && Firewall.Count > 0;

    /// <summary>True when an api 3+ manifest declares a runtime capability.</summary>
    public bool HasCapability(string capability) => Api >= 3 && Capabilities.Contains(capability);

    /// <summary>The name in the UI language (zh, zh-Hant, en, ...), falling back to English, then the id.</summary>
    public string DisplayName => PickText(Name) ?? Id;
    public string DisplayDescription => PickText(Description) ?? "";

    /// <summary>
    /// A text in the UI language, then English. "@key" is a UI string of nekodrop
    /// (only built-in manifests may use it; <see cref="Parse"/> refuses it otherwise).
    /// </summary>
    internal static string? PickText(IReadOnlyDictionary<string, string> texts)
    {
        if (texts.TryGetValue("@", out var key)) return L.T(key);
        foreach (var lang in new[] { L.Code, L.Code.Split('-')[0], "en" })
            if (texts.TryGetValue(lang, out var t) && t.Length > 0) return t;
        return texts.Values.FirstOrDefault(t => t.Length > 0);
    }

    /// <summary>Reads and checks a manifest. Throws <see cref="FormatException"/> with the reason.</summary>
    public static PluginManifest Parse(string json) => Parse(json, builtin: false);

    /// <summary>
    /// <paramref name="builtin"/>: a manifest built into nekodrop.exe. Only those may
    /// say "builtin", use "@key" texts, name a module and its files, and have no entry.
    /// </summary>
    internal static PluginManifest Parse(string json, bool builtin)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException e) { throw new FormatException("plugin.json is not valid JSON: " + e.Message); }
        if (node is not JsonObject o) throw new FormatException("plugin.json must be an object");

        string Str(JsonObject from, string key, bool required = true)
        {
            var v = from[key] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s.Trim() : "";
            if (required && v.Length == 0) throw new FormatException($"plugin.json: \"{key}\" is missing");
            return v;
        }
        IReadOnlyDictionary<string, string> Texts(JsonNode? n, string key, bool required)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (n is JsonValue jv && jv.TryGetValue<string>(out var one))
            {
                one = one.Trim();
                if (one.StartsWith('@'))
                {
                    if (!builtin) throw new FormatException($"plugin.json: \"{key}\" cannot name a nekodrop string");
                    d["@"] = one[1..];
                }
                else if (one.Length > 0) d["en"] = one.Length > 400 ? one[..400] : one;
            }
            else if (n is JsonObject map)
                foreach (var (lang, v) in map)
                    if (v is JsonValue t && t.TryGetValue<string>(out var s) && s.Trim().Length > 0 && lang != "@")
                        d[lang] = s.Trim().Length > 400 ? s.Trim()[..400] : s.Trim();
            if (required && d.Count == 0) throw new FormatException($"plugin.json: \"{key}\" is missing");
            return d;
        }
        List<string> List(JsonNode? n) => n is JsonArray a
            ? a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0).ToList()
            : [];

        int api = 1;
        if (o["api"] is JsonNode apiNode)
        {
            if (apiNode is not JsonValue av || !av.TryGetValue<int>(out api) || api < 1)
                throw new FormatException("plugin.json: \"api\" must be a whole number");
            if (api > CurrentApi) throw new FormatException($"plugin.json: api {api} needs a newer nekodrop (this one speaks {CurrentApi})");
        }
        bool isBuiltin = o["builtin"] is JsonValue bv && bv.TryGetValue<bool>(out var bb) && bb;
        if (isBuiltin && !builtin) throw new FormatException("plugin.json: only nekodrop's own modules are \"builtin\"");

        var id = Str(o, "id");
        if (!IdPattern.IsMatch(id)) throw new FormatException($"plugin.json: id \"{id}\" must be 3-64 of a-z 0-9 . -");
        if (!builtin && id.StartsWith("org.nekodrop.", StringComparison.Ordinal) && !id.StartsWith("org.nekodrop.sample.", StringComparison.Ordinal))
            throw new FormatException("plugin.json: ids under org.nekodrop. are nekodrop's own");
        var version = Str(o, "version");
        if (!VersionPattern.IsMatch(version)) throw new FormatException($"plugin.json: version \"{version}\" must look like 1.2.3");
        var kind = Str(o, "kind");
        var allowedKinds = builtin ? BuiltinKinds : api >= 3 ? V3Kinds : Kinds;
        if (!allowedKinds.Contains(kind))
            throw new FormatException($"plugin.json: kind \"{kind}\" is not supported (allowed: {string.Join(", ", allowedKinds)})");
        var category = Str(o, "category", required: false);
        if (category.Length == 0) category = "protocol";
        if (!Categories.Contains(category)) throw new FormatException($"plugin.json: category \"{category}\" is unknown");
        var min = Str(o, "minNekodrop", required: false);
        if (min.Length > 0 && !VersionPattern.IsMatch(min)) throw new FormatException("plugin.json: minNekodrop must look like 3.0.0");

        string type = "", file = "";
        List<string> args = [];
        if (o["entry"] is JsonObject entry)
        {
            type = entry["type"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts : "";
            file = entry[type == "python" ? "script" : "program"] is JsonValue fv && fv.TryGetValue<string>(out var fs) ? fs.Trim() : "";
            if (type is not ("python" or "exe")) throw new FormatException("plugin.json: entry.type must be \"python\" or \"exe\"");
            if (!EntryPattern.IsMatch(file) || file.Contains("..") || Path.IsPathRooted(file))
                throw new FormatException("plugin.json: the entry must be a file inside the plugin folder");
            if (type == "python" && !file.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) throw new FormatException("plugin.json: entry.script must be a .py file");
            if (type == "exe" && !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new FormatException("plugin.json: entry.program must be an .exe file");
            args = List(entry["args"]);
            if (args.Count > 16 || args.Any(a => a.Length > 200)) throw new FormatException("plugin.json: entry.args is too long");
        }
        else if (!isBuiltin) throw new FormatException("plugin.json: \"entry\" is missing");

        var firewall = new List<(string, string)>();
        foreach (var rule in List(o["firewall"]))
        {
            var parts = rule.Split(':');
            if (parts.Length != 2 || parts[0] is not ("tcp" or "udp") || !PortsPattern.IsMatch(parts[1]))
                throw new FormatException($"plugin.json: firewall rule \"{rule}\" must look like tcp:49152-49160");
            var ports = parts[1].Split('-').Select(int.Parse).ToArray();
            if (ports.Any(p => p < 1024 || p > 65535) || ports.Length == 2 && ports[1] < ports[0])
                throw new FormatException($"plugin.json: firewall ports \"{parts[1]}\" must be 1024-65535");
            firewall.Add((parts[0], parts[1]));
        }
        if (firewall.Count > 8) throw new FormatException("plugin.json: at most 8 firewall rules");

        var permissions = List(o["permissions"]).Distinct().ToList();
        if (api >= 2)
        {
            if (permissions.FirstOrDefault(p => !PluginPermissions.All.Contains(p)) is { } unknown)
                throw new FormatException($"plugin.json: permission \"{unknown}\" is unknown");
            if (api == 2 && permissions.FirstOrDefault(PluginPermissions.V3Only.Contains) is { } v3Perm)
                throw new FormatException($"plugin.json: permission \"{v3Perm}\" requires api 3 or later");
            if (firewall.Count > 0 && !permissions.Contains(PluginPermissions.Lan))
                throw new FormatException("plugin.json: firewall rules need the \"lan\" permission");
        }

        var capabilities = List(o["capabilities"]).Distinct().ToList();
        if (o["capabilities"] is not null)
        {
            if (api < 3) throw new FormatException("plugin.json: \"capabilities\" requires api 3 or later");
            if (o["capabilities"] is not JsonArray) throw new FormatException("plugin.json: \"capabilities\" must be a list");
            if (capabilities.FirstOrDefault(c => !PluginCapabilities.All.Contains(c)) is { } unknownCap)
                throw new FormatException($"plugin.json: capability \"{unknownCap}\" is unknown");
        }

        var requires = List(o["requires"]);
        if (!isBuiltin && requires.Any(r => !IdPattern.IsMatch(r))) throw new FormatException("plugin.json: requires lists plugin ids");

        var settings = new List<PluginSetting>();
        if (o["settings"] is JsonNode sn)
        {
            if (sn is not JsonArray sa) throw new FormatException("plugin.json: \"settings\" must be a list");
            if (sa.Count > 20) throw new FormatException("plugin.json: at most 20 settings");
            foreach (var item in sa)
            {
                if (item is not JsonObject so) throw new FormatException("plugin.json: each setting must be an object");
                var key = Str(so, "key");
                if (!KeyPattern.IsMatch(key)) throw new FormatException($"plugin.json: setting key \"{key}\" must be 1-32 of A-Z a-z 0-9 _, starting with a letter");
                if (settings.Any(s => s.Key == key)) throw new FormatException($"plugin.json: setting \"{key}\" twice");
                var stype = Str(so, "type");
                if (!PluginSetting.Types.Contains(stype)) throw new FormatException($"plugin.json: setting type \"{stype}\" is unknown");
                var label = Texts(so["label"], "label", required: true);
                var hint = Texts(so["hint"], "hint", required: false);
                double? Num(string k)
                {
                    if (so[k] is null) return null;
                    if (so[k] is JsonValue nv && nv.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
                    throw new FormatException($"plugin.json: setting \"{key}\": \"{k}\" must be a number");
                }
                double? smin = Num("min"), smax = Num("max");
                int maxLength = 200;
                if (so["maxLength"] is not null)
                {
                    if (so["maxLength"] is not JsonValue mv || !mv.TryGetValue<int>(out maxLength) || maxLength < 1 || maxLength > 2000)
                        throw new FormatException($"plugin.json: setting \"{key}\": maxLength must be 1-2000");
                }
                if (stype == "folder") maxLength = 260;
                var options = new List<(string, IReadOnlyDictionary<string, string>)>();
                if (stype == "choice")
                {
                    if (so["options"] is not JsonArray oa || oa.Count is 0 or > 20) throw new FormatException($"plugin.json: setting \"{key}\" needs 1-20 options");
                    foreach (var opt in oa)
                    {
                        if (opt is not JsonObject oo) throw new FormatException($"plugin.json: setting \"{key}\": each option must be an object");
                        var value = Str(oo, "value");
                        if (value.Length > 64 || options.Any(x => x.Item1 == value)) throw new FormatException($"plugin.json: setting \"{key}\": option \"{value}\"");
                        options.Add((value, Texts(oo["label"], "label", required: true)));
                    }
                }
                var setting = new PluginSetting(key, stype, label, hint, null, smin, smax, maxLength, options);
                var fallback = stype switch
                {
                    "switch" => JsonValue.Create(false),
                    "number" => JsonValue.Create(smin ?? 0),
                    "choice" => JsonValue.Create(options[0].Item1),
                    _ => (JsonNode?)JsonValue.Create(""),
                };
                var given = so["default"] is { } dn ? setting.Value(PluginSetting.Store(dn)) : null;
                if (so["default"] is not null && given is null) throw new FormatException($"plugin.json: setting \"{key}\": the default does not fit");
                settings.Add(setting with { Default = given ?? fallback });
            }
        }

        string module = "";
        List<string> files = [];
        if (isBuiltin)
        {
            module = Str(o, "module");
            if (!ModulePattern.IsMatch(module)) throw new FormatException($"plugin.json: module \"{module}\"");
            files = List(o["files"]);
            if (files.Any(f => !FilePattern.IsMatch(f))) throw new FormatException("plugin.json: files are top-level names in the install folder");
        }

        return new PluginManifest(id, Texts(o["name"], "name", true), Texts(o["description"], "description", false), version, kind, category, min,
            type, file.Replace('/', '\\'), args, permissions, requires, firewall,
            Str(o, "publisher", required: false), Str(o, "homepage", required: false))
        {
            Api = api, Capabilities = capabilities, Settings = settings, Builtin = isBuiltin, Module = module, Files = files,
        };
    }

    /// <summary>True when this nekodrop is at least <see cref="MinNekodrop"/>.</summary>
    public bool FitsVersion(Version running) =>
        MinNekodrop.Length == 0 || !System.Version.TryParse(MinNekodrop, out var need) || running >= need;
}

/// <summary>A third-party share protocol: the plugin's worker on the bridge protocol.</summary>
public sealed class PluginBridgeEngine : BridgeEngine
{
    /// <summary>Ids from plugin workers get these prefixes in nekodrop, so they never pass for AirDrop's (or each other's).</summary>
    public const string PeerPrefix = "plugin:";
    public const string RequestPrefix = "pluginreq:";
    static readonly HashSet<string> Events = ["peer", "peer_gone", "asked", "incoming", "stored", "lost", "send"];
    static readonly HashSet<string> PeerEvents = ["peer", "peer_gone"];
    static readonly HashSet<string> RequestEvents = ["asked", "incoming", "stored", "lost"];
    /// <summary>Calls a module may make (plugin.json api 2), each behind its permission.</summary>
    public static readonly IReadOnlyDictionary<string, string> Calls = new Dictionary<string, string>
    {
        ["notify"] = PluginPermissions.Notify,
        ["open_url"] = PluginPermissions.OpenUrl,
        ["clipboard"] = PluginPermissions.Clipboard,
        ["read_clipboard"] = PluginPermissions.ClipboardRead,
        ["show_dialog"] = PluginPermissions.Dialog,
        ["ble_scan"] = PluginPermissions.Bluetooth,
        ["ble_advertise"] = PluginPermissions.Bluetooth,
        ["bluetooth_info"] = PluginPermissions.Bluetooth,
        ["gatt_connect"] = PluginPermissions.Bluetooth,
        ["gatt_read"] = PluginPermissions.Bluetooth,
        ["gatt_write"] = PluginPermissions.Bluetooth,
        ["gatt_subscribe"] = PluginPermissions.Bluetooth,
        ["gatt_serve"] = PluginPermissions.Bluetooth,
        ["gatt_set"] = PluginPermissions.Bluetooth,
        ["gatt_close"] = PluginPermissions.Bluetooth,
        ["rfcomm_connect"] = PluginPermissions.Bluetooth,
        ["rfcomm_listen"] = PluginPermissions.Bluetooth,
        ["rfcomm_send"] = PluginPermissions.Bluetooth,
        ["rfcomm_close"] = PluginPermissions.Bluetooth,
    };

    readonly string _peer, _request;
    readonly object _callGate = new();
    long _lastNotify, _lastRead;
    readonly ModuleDialogGate _dialogs = new();
    /// <summary>The module's process, counted: a dialog's answer goes only to the one that asked.</summary>
    int _run;
    int _dialogRun;
    string _config = "{}";
    volatile HashSet<string> _denied = [];
    volatile ModuleBluetooth? _bluetooth;
    volatile ModuleLinks? _links;
    volatile bool _radioYield;
    volatile JsonObject? _lastServiceState;
    readonly SentFileAccess _sent;
    internal Func<ProcessStartInfo, Settings, IBridgeWorker?>? TestWorkerFactory { get; set; }
    internal Func<(string Address, int Prefix)?>? TestAddressProvider { get; set; }
    internal Func<(string Program, string[] Args)?>? TestLauncherProvider { get; set; }
    public PluginManifest Manifest { get; }
    public string Directory { get; }
    public string Protocol => "plugin:" + Manifest.Id;
    /// <summary>A call the module may make, checked and rate-limited: name, arguments, sequence number. Answer with <see cref="Reply"/>.</summary>
    public event Action<PluginBridgeEngine, string, JsonObject, long>? Call;
    /// <summary>The process that opened the module's last dialog ended: if it is still open, it asks for nobody.</summary>
    public event Action<PluginBridgeEngine>? Ended;
    /// <summary>The module's own data folder, %LocalAppData%\nekodrop\plugins\&lt;id&gt; (passed as --data).</summary>
    public string DataFolder => Path.Combine(ModuleCleanup.DataRoot, Manifest.Id);

    public PluginBridgeEngine(PluginManifest manifest, string directory)
    {
        Manifest = manifest;
        Directory = directory;
        _peer = $"{PeerPrefix}{manifest.Id}:";
        _request = $"{RequestPrefix}{manifest.Id}:";
        _sent = new SentFileAccess(manifest.Id, line => Report($"plugin {manifest.Id}: {line}"));
    }

    /// <summary>Declared by the module and not turned off by the user.</summary>
    public bool Allows(string permission) => Manifest.Has(permission) && !_denied.Contains(permission);

    protected override string Label => Manifest.DisplayName;
    protected override string Folder => "";
    protected override string Script => Manifest.Entry;
    protected override string Root => Directory;
    public override string StoppedEvent => "plugin-stopped:" + Manifest.Id;
    volatile bool _held;
    /// <summary>
    /// Stops the module and keeps it stopped while its files are replaced or removed (a
    /// running module holds its folder); false lets it run again. Waits for it to end.
    /// </summary>
    public void Hold(bool hold, Settings settings) { _held = hold; Apply(settings); }
    protected override bool Enabled(Settings settings) => !_held && !settings.PluginsOff.Contains(Manifest.Id);
    protected override IEnumerable<string> ExtraArgs(int prefix)
    {
        try { System.IO.Directory.CreateDirectory(DataFolder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return ["--prefix", prefix.ToString(), "--data", DataFolder];
    }
    protected override void Configure(ProcessStartInfo start) => start.WorkingDirectory = Directory;
    /// <summary>Bluetooth, integration plugins, and service-state listeners run even without an active LAN IPv4 address.</summary>
    protected override bool RunsWithoutLan =>
        Allows(PluginPermissions.Bluetooth) ||
        (Manifest.Api >= 3 && Manifest.Kind == "integration") ||
        (Manifest.Api >= 3 && Allows(PluginPermissions.ServiceState));
    protected override bool SupportsDynamicNetwork =>
        Manifest.Api >= 3 && (Manifest.HasCapability(PluginCapabilities.DynamicNetwork) || Allows(PluginPermissions.NetworkEvents));
    protected override (string Address, int Prefix)? FindAddress() =>
        TestAddressProvider is not null ? TestAddressProvider() : base.FindAddress();
    protected override string LogLine(string line) => $"plugin {Manifest.Id}: {line}";

    /// <summary>
    /// Third-party code runs in its own AppContainer (ModuleSandbox): it may write its
    /// --data folder, and the save folder if it receives files; the network it gets
    /// follows its permissions. No sandbox, no start.
    /// </summary>
    protected override IBridgeWorker? StartWorker(ProcessStartInfo start, Settings settings)
    {
        if (TestWorkerFactory is not null) return TestWorkerFactory(start, settings);
        var writable = new List<string> { DataFolder };
        if (Manifest.Has(PluginPermissions.ReceiveFiles) && settings.SaveFolder.Length > 0) writable.Add(settings.SaveFolder);
        // Folders the user picked for this module in its settings.
        var values = ModuleSettings.Load(Manifest.Id);
        foreach (var s in Manifest.Settings.Where(s => s.Type == "folder"))
            if (values.TryGetValue(s.Key, out var folder) && Path.IsPathFullyQualified(folder) && System.IO.Directory.Exists(folder))
                writable.Add(folder);
        try
        {
            var worker = ModuleSandbox.Start(Manifest.Id, ModuleSandbox.Capabilities(Allows, ModuleFirewall.KeepsToLan(Manifest.Id)), start, writable);
            void Say(string line) => Report($"plugin {Manifest.Id}: {line}");
            // To this process only: after a restart the numbers mean nothing to the next one.
            void Tell(JsonObject o) { try { worker.WriteLine(o.ToJsonString()); } catch (Exception e) when (e is IOException or InvalidOperationException) { } }
            var bluetooth = new ModuleBluetooth(Tell, () => worker.Pending, Say);
            var links = new ModuleLinks(Tell, () => worker.Pending, Say);
            bluetooth.SetYield(_radioYield);
            links.SetYield(_radioYield);
            (_bluetooth, _links) = (bluetooth, links);
            int run = Interlocked.Increment(ref _run);
            _sent.ReleaseAll(); // sends of the process before this one
            worker.Exited += () =>
            {
                bluetooth.Dispose();
                links.Dispose();
                // Not a dialog of the process a restart already started.
                if (Volatile.Read(ref _dialogRun) == run) Ended?.Invoke(this);
                // A restart may already have started the next process.
                if (ReferenceEquals(_bluetooth, bluetooth)) { (_bluetooth, _links) = (null, null); _sent.ReleaseAll(); }
            };
            return worker;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Report($"plugin {Manifest.Id}: not started, its sandbox could not be made: {e.Message}");
            return null;
        }
    }

    /// <summary>How the protocol host routes to this module (its ids carry its prefix; senders are self-asserted).</summary>
    public ProtocolSpec Spec() => new(Protocol, s => !s.PluginsOff.Contains(Manifest.Id), IsPeer, IsRequest,
        () => Readiness.Yes, () => this,
        SendsUrls: Manifest.Has(PluginPermissions.SendUrls),
        UntrustedNames: true, Resident: true);

    /// <summary>The module's settings as it gets them: every declared key, the user's value or the default.</summary>
    public JsonObject ConfigValues()
    {
        var stored = ModuleSettings.Load(Manifest.Id);
        var values = new JsonObject();
        foreach (var s in Manifest.Settings)
            values[s.Key] = s.Value(stored.TryGetValue(s.Key, out var v) ? v : null);
        return values;
    }

    /// <summary>A change of the module's settings or permissions restarts it, so it reads them once at start.</summary>
    protected override string StartKey(Settings settings)
    {
        _denied = PluginPermissions.Denied(Manifest.Id);
        _config = ConfigValues().ToJsonString();
        return _config + "\n" + string.Join(",", _denied.Order(StringComparer.Ordinal));
    }

    /// <summary>The sandbox cannot read the user's files: each one sent is opened to it until the send ends.</summary>
    public override void SendFiles(string id, string peer, IEnumerable<string> files)
    {
        var list = files.ToList();
        if (Manifest.Has(PluginPermissions.SendFiles)) _sent.Grant(id, list);
        if (!Post(SendCommand(id, peer, list)))
        {
            _sent.Release(id);
            SendFailed(id);
        }
    }

    public override void SendUrls(string id, string peer, IReadOnlyList<string> urls)
    {
        if (Manifest.Api < 3 || !Manifest.Has(PluginPermissions.SendUrls))
        {
            SendFailed(id);
            return;
        }
        var cmd = new JsonObject
        {
            ["do"] = "send_urls",
            ["id"] = id,
            ["peer"] = peer,
            ["urls"] = new JsonArray(urls.Select(u => (JsonNode?)JsonValue.Create(u)).ToArray()),
        };
        if (!Post(cmd)) SendFailed(id);
    }

    public override void SetRadioYield(bool yield)
    {
        _radioYield = yield;
        _bluetooth?.SetYield(yield);
        _links?.SetYield(yield);
        if (Manifest.Api >= 3 && Manifest.HasCapability(PluginCapabilities.RadioYield))
            Post(new JsonObject { ["do"] = "radio_yield", ["on"] = yield });
    }

    /// <summary>
    /// Builds a sanitized NPP-User v3 service_state command with an explicit key allowlist
    /// so Wi-Fi credentials, SSIDs, and scan results are never exposed to plugins.
    /// </summary>
    internal static JsonObject SanitizeServiceState(JsonObject state)
    {
        var cmd = new JsonObject { ["do"] = "service_state" };
        static void CopyString(JsonObject src, JsonObject dst, string key)
        {
            if (src[key] is JsonValue v && v.TryGetValue<string>(out var s)) dst[key] = s;
        }
        static void CopyBool(JsonObject src, JsonObject dst, string key)
        {
            if (src[key] is JsonValue v && v.TryGetValue<bool>(out var b)) dst[key] = b;
        }
        static void CopyInt(JsonObject src, JsonObject dst, string key)
        {
            if (src[key] is JsonValue v && v.TryGetValue<int>(out var n)) dst[key] = n;
        }
        CopyString(state, cmd, "radio");
        CopyString(state, cmd, "mode");
        CopyString(state, cmd, "effectiveMode");
        CopyBool(state, cmd, "modeChanging");
        CopyInt(state, cmd, "channel");
        CopyString(state, cmd, "wifi");
        CopyBool(state, cmd, "deaf");
        CopyString(state, cmd, "stationTapId");
        CopyString(state, cmd, "card");
        return cmd;
    }

    public override void NotifyServiceState(JsonObject state)
    {
        if (Manifest.Api < 3 || !Allows(PluginPermissions.ServiceState)) return;
        var sanitized = SanitizeServiceState(state);
        _lastServiceState = sanitized;
        Post((JsonObject)sanitized.DeepClone());
    }

    protected override IEnumerable<JsonObject> StartCommands()
    {
        yield return new JsonObject { ["do"] = "config", ["values"] = JsonNode.Parse(_config) };
        if (Manifest.Api >= 3 && Manifest.HasCapability(PluginCapabilities.RadioYield) && _radioYield)
            yield return new JsonObject { ["do"] = "radio_yield", ["on"] = true };
        if (Manifest.Api >= 3 && Allows(PluginPermissions.ServiceState) && _lastServiceState is { } st)
            yield return (JsonObject)st.DeepClone();
    }

    /// <summary>The answer to a call: {"do": "reply", "seq": n, "ok": true} or with "error".</summary>
    public void Reply(long seq, bool ok, string? error = null, string? text = null)
    {
        var reply = new JsonObject { ["do"] = "reply", ["seq"] = seq, ["ok"] = ok };
        if (!ok && error is not null) reply["error"] = error;
        if (ok && text is not null) reply["text"] = text;
        Post(reply);
    }

    /// <summary>
    /// The answer to show_dialog: the button pressed and the text box's text, or "closed".
    /// Nothing is sent when the process that asked is gone.
    /// </summary>
    public void DialogDone(long seq, int? button, string? text)
    {
        _dialogs.Leave(Environment.TickCount64, button is not null);
        if (_dialogRun != Volatile.Read(ref _run)) return;
        if (button is null) { Reply(seq, false, "closed"); return; }
        var reply = new JsonObject { ["do"] = "reply", ["seq"] = seq, ["ok"] = true, ["button"] = button };
        if (text is not null) reply["text"] = text;
        Post(reply);
    }

    /// <summary>The dialog went with its module, not because the user closed it.</summary>
    public void DialogGone() => _dialogs.Leave(Environment.TickCount64, answered: true);

    protected override (string Program, string[] Args)? Launcher()
    {
        if (TestLauncherProvider is not null) return TestLauncherProvider();
        var file = Path.GetFullPath(Path.Combine(Directory, Manifest.Entry));
        if (!file.StartsWith(Path.GetFullPath(Directory).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
            return null;
        if (Manifest.EntryType == "exe") return (file, [.. Manifest.Args]);
        string python = Path.Combine(AppContext.BaseDirectory, "python", "python.exe");
        return File.Exists(python) ? (python, ["-I", "-X", "utf8", "-u", file, .. Manifest.Args]) : null;
    }

    internal JsonObject? TestIncoming(JsonObject o) => Incoming(o);
    internal string TestStartKey(Settings s) => StartKey(s);
    internal JsonObject TestOutgoing(JsonObject o) => Outgoing(o);
    internal (string Program, string[] Args)? TestLauncher() => Launcher();

    public bool IsPeer(string id) => id.StartsWith(_peer, StringComparison.Ordinal);
    public bool IsRequest(string id) => id.StartsWith(_request, StringComparison.Ordinal);

    /// <summary>
    /// Only the bridge events a share protocol has pass, its ids prefixed and its
    /// protocol stamped: a plugin cannot speak for AirDrop or another protocol.
    /// </summary>
    protected override JsonObject? Incoming(JsonObject o)
    {
        if (o["call"] is JsonValue cv && cv.TryGetValue<string>(out var call)) { OnCall(call, o); return null; }
        var ev = o["event"] is JsonValue ev0 && ev0.TryGetValue<string>(out var evs) ? evs : null;
        if (ev is null || !Events.Contains(ev)) return null;
        // What the module declared: devices and sends, deliveries.
        if ((PeerEvents.Contains(ev) || ev == "send") &&
            !Manifest.Has(PluginPermissions.SendFiles) && !Manifest.Has(PluginPermissions.SendUrls)) return null;
        if (RequestEvents.Contains(ev) && !Manifest.Has(PluginPermissions.ReceiveFiles)) return null;
        var copy = (JsonObject)o.DeepClone();
        var id = copy["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        if (id.Length == 0 || id.Length > 200) return null;
        if (ev == "send" && copy["state"] is JsonValue st && st.TryGetValue<string>(out var state) &&
            state is "sent" or "done" or "declined" or "cancelled" or "failed") _sent.Release(id);
        if (PeerEvents.Contains(ev)) copy["id"] = _peer + id;
        else if (RequestEvents.Contains(ev)) copy["id"] = _request + id;
        copy["protocol"] = Protocol;
        copy.Remove("address"); // AirDrop's link-local addresses only
        copy.Remove("folder");  // received files are in the save folder nekodrop passed with --folder
        return copy;
    }

    void OnCall(string name, JsonObject o)
    {
        long seq = o["seq"] is JsonValue sv && sv.TryGetValue<long>(out var n) ? n : 0;
        if (!Calls.TryGetValue(name, out var permission)) { Reply(seq, false, "unknown call"); return; }
        if (!Allows(permission) || Manifest.Api < 2) { Reply(seq, false, "permission: " + permission); return; }
        var args = (JsonObject)o.DeepClone();
        args.Remove("call");
        args.Remove("seq");
        if (name == "notify")
            lock (_callGate)
            {
                var now = Environment.TickCount64;
                if (_lastNotify != 0 && now - _lastNotify < 3000) { Reply(seq, false, "too often"); return; }
                _lastNotify = now;
            }
        if (name == "read_clipboard")
            lock (_callGate)
            {
                var now = Environment.TickCount64;
                if (_lastRead != 0 && now - _lastRead < 1000) { Reply(seq, false, "too often"); return; }
                _lastRead = now;
            }
        if (ModuleLinks.Handles(name)) { RunLink(name, args, seq); return; }
        if (permission == PluginPermissions.Bluetooth)
        {
            var error = _bluetooth is { } bluetooth ? bluetooth.Handle(name, args) : "unavailable";
            Reply(seq, error is null, error);
            return;
        }
        if (Call is null) { Reply(seq, false, "unavailable"); return; }
        if (name == "show_dialog")
        {
            try { ModuleDialog.Parse(args); }
            catch (FormatException e) { Reply(seq, false, e.Message); return; }
            if (_dialogs.Enter(Environment.TickCount64) is { } wait) { Reply(seq, false, wait); return; }
            Volatile.Write(ref _dialogRun, Volatile.Read(ref _run));
        }
        Call.Invoke(this, name, args, seq);
    }

    async void RunLink(string name, JsonObject args, long seq)
    {
        if (_links is not { } links) { Reply(seq, false, "unavailable"); return; }
        try
        {
            var answer = await links.HandleAsync(name, args);
            answer["do"] = "reply";
            answer["seq"] = seq;
            answer["ok"] = true;
            Post(answer);
            links.Answered(answer);
        }
        catch (Exception e) when (e is FormatException or IOException) { Reply(seq, false, e.Message); }
    }

    protected override JsonObject Outgoing(JsonObject command)
    {
        var copy = (JsonObject)command.DeepClone();
        foreach (var key in new[] { "id", "peer" })
            if (copy[key] is JsonValue v && v.TryGetValue<string>(out var s))
                copy[key] = s.StartsWith(_peer, StringComparison.Ordinal) ? s[_peer.Length..]
                          : s.StartsWith(_request, StringComparison.Ordinal) ? s[_request.Length..] : s;
        return copy;
    }
}

/// <summary>
/// The third-party plugins installed in {app}\plugins\&lt;id&gt;\ (by the store, elevated),
/// wired in beside the built-in protocols.
/// </summary>
public sealed class PluginHost
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "plugins");
    readonly List<PluginBridgeEngine> _engines = [];
    public IReadOnlyList<PluginBridgeEngine> Engines => _engines;
    /// <summary>Plugin folders that could not be loaded, and why (shown in the store).</summary>
    public List<(string Folder, string Error)> Broken { get; } = [];
    public event Action<string>? Log;
    /// <summary>A module's call that passed its permission check (handled by App on the UI thread).</summary>
    public event Action<PluginBridgeEngine, string, JsonObject, long>? Call;

    public static bool IsPluginPeer(string id) => id.StartsWith(PluginBridgeEngine.PeerPrefix, StringComparison.Ordinal);
    public static bool IsPluginRequest(string id) => id.StartsWith(PluginBridgeEngine.RequestPrefix, StringComparison.Ordinal);
    public static bool IsPluginProtocol(string protocol) => protocol.StartsWith("plugin:", StringComparison.Ordinal);

    /// <summary>"plugin:&lt;id&gt;" for a plugin's request id (ids carry the plugin id), else null.</summary>
    public static string? ProtocolOfRequest(string id)
    {
        if (!IsPluginRequest(id)) return null;
        var rest = id[PluginBridgeEngine.RequestPrefix.Length..];
        int colon = rest.IndexOf(':');
        return colon > 0 ? "plugin:" + rest[..colon] : null;
    }

    /// <summary>Reads every plugin folder. Called once at start; the store restarts nekodrop after a change.</summary>
    public void Load(string? root = null)
    {
        root ??= Root;
        if (!System.IO.Directory.Exists(root)) return;
        var running = typeof(PluginHost).Assembly.GetName().Version ?? new Version(0, 0);
        foreach (var dir in System.IO.Directory.GetDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            // The installer's working folders, and empty ones that uninstalling left before 2.8.2.
            if (Path.GetFileName(dir).StartsWith('.') || IsEmpty(dir)) continue;
            try
            {
                var manifest = PluginManifest.Parse(File.ReadAllText(Path.Combine(dir, PluginManifest.FileName)));
                if (!string.Equals(Path.GetFileName(dir), manifest.Id, StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("the folder name is not the plugin id");
                if (!manifest.FitsVersion(running)) throw new FormatException($"needs nekodrop {manifest.MinNekodrop} or later");
                if (_engines.Any(e => e.Manifest.Id == manifest.Id)) continue;
                var engine = new PluginBridgeEngine(manifest, dir);
                // Events and logs reach App through the protocol host (engine.Spec()).
                engine.Call += (e, name, args, seq) =>
                {
                    if (Call is null) e.Reply(seq, false, "unavailable");
                    else Call.Invoke(e, name, args, seq);
                };
                _engines.Add(engine);
            }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
            {
                Broken.Add((Path.GetFileName(dir), e.Message));
                Log?.Invoke($"plugin {Path.GetFileName(dir)} not loaded: {e.Message}");
            }
        }
    }

    static bool IsEmpty(string dir)
    {
        try { return !System.IO.Directory.EnumerateFileSystemEntries(dir).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public PluginBridgeEngine? ForPeer(string id) => IsPluginPeer(id) ? _engines.FirstOrDefault(e => e.IsPeer(id)) : null;
    public PluginBridgeEngine? ForRequest(string id) => IsPluginRequest(id) ? _engines.FirstOrDefault(e => e.IsRequest(id)) : null;
    public PluginBridgeEngine? ForStopped(string ev) => _engines.FirstOrDefault(e => e.StoppedEvent == ev);
    public PluginBridgeEngine? ForProtocol(string protocol) => _engines.FirstOrDefault(e => e.Protocol == protocol);
}
