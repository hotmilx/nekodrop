// SPDX-License-Identifier: GPL-2.0-only
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NekoDrop.Contracts;

/// <summary>Hardware bus a radio plugin drives.</summary>
public enum RadioBusKind
{
    Pcie,
    Usb,
}

/// <summary>How the service stops a radio daemon so hardware can be returned cleanly.</summary>
public enum RadioStopKind
{
    QuitCheckExit,
    Quit,
    ExitsOnPipeClose,
    Kill,
}

/// <summary>Command-line grammar used to invoke a radio plugin binary.</summary>
public enum RadioArgGrammar
{
    /// <summary>NPP-Radio v1 standard flags: &lt;ch&gt; --width &lt;w&gt; [--country XX] [--sta-config PATH] [--he80] [--json-events].</summary>
    NppV1,
    Iwx,
    MediaTek,
    Realtek,
}

/// <summary>Hardware identity and proxy metadata for one adapter entry in radio.json.</summary>
public sealed record RadioAdapterMatch(
    RadioBusKind Bus,
    string VendorId,
    string DeviceId,
    string VendorName,
    string FamilyName,
    string[] VendorProviderPatterns,
    uint MinBarBytes,
    string ProxyInfName,
    string ProxyService,
    string ProxyProvider,
    string? SubsystemPattern = null,
    string? RadioFamily = null,
    string[]? ChipArgs = null)
{
    public string HardwareId => Bus == RadioBusKind.Usb
        ? $"USB\\VID_{VendorId}&PID_{DeviceId}"
        : $"PCI\\VEN_{VendorId}&DEV_{DeviceId}";

    /// <summary>Whether <paramref name="instanceId"/> matches this adapter's bus, VID/PID, and optional subsystem regex.</summary>
    public bool Matches(string instanceId)
    {
        if (Bus == RadioBusKind.Pcie)
        {
            if (!RadioHardwareId.TryParsePciId(instanceId, out var v, out var d)) return false;
            if (v != VendorId || d != DeviceId) return false;
            if (!string.IsNullOrEmpty(SubsystemPattern))
            {
                return Regex.IsMatch(instanceId, SubsystemPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            return true;
        }
        else
        {
            if (!RadioHardwareId.TryParseUsbId(instanceId, out var v, out var d)) return false;
            return v == VendorId && d == DeviceId;
        }
    }
}

/// <summary>Declarative capabilities advertised by an NPP-Radio v1 plugin.</summary>
public sealed record RadioPluginCapabilities(
    bool ConcurrentWifi = false,
    bool StationOn24GHz = true,
    bool FastSend = false,
    bool Aggregate = false,
    bool HighThroughput = false,
    bool FastUnlock = false,
    bool CoexPlan = false,
    bool DataPlaneAccel = false,
    bool StationWifi6 = false,
    bool SingleStream = false,
    bool SlowScan = false,
    bool PanelHints = false,
    bool RestoreDriverOnFailedStart = false,
    bool PassiveChannelFallback = true,
    bool ReportsFirmwareMac = false,
    bool LiveStationModeSwitch = false,
    bool FinishScanBeforeStop = false,
    bool EarlyFirmwareFault = false,
    bool StructuredEvents = true);

/// <summary>
/// NPP-Radio v1 manifest (radio.json) describing an external or built-in radio driver plugin.
/// </summary>
public sealed record RadioPluginManifest(
    int Api,
    string Id,
    string Name,
    string Version,
    string Author,
    string Exe,
    string ExeSha256,
    RadioStopKind Stop,
    RadioArgGrammar Grammar,
    RadioPluginCapabilities Capabilities,
    IReadOnlyList<RadioAdapterMatch> Adapters)
{
    public const int CurrentApi = 1;

    static readonly Regex IdPattern = new(@"^[a-z0-9][a-z0-9._-]{0,47}$", RegexOptions.CultureInvariant);
    static readonly Regex Sha256Pattern = new(@"^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    public const string DefaultProxyInf = "winawdl_regproxy.inf";
    public const string DefaultProxyService = "WUDFRd";
    public const string DefaultProxyProvider = "winairdrop project";

    /// <summary>Parses and strictly validates a radio.json manifest.</summary>
    public static RadioPluginManifest Parse(string json)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(json); }
        catch (JsonException e) { throw new FormatException("invalid radio.json syntax: " + e.Message, e); }
        if (parsed is not JsonObject root)
            throw new FormatException("radio.json must be a JSON object");

        int api = root["api"] is JsonValue av && av.TryGetValue<int>(out var a) ? a : 0;
        if (api != CurrentApi)
            throw new FormatException($"unsupported radio.json api version {api} (expected {CurrentApi})");

        var id = ((string?)root["id"] ?? "").Trim();
        if (!IdPattern.IsMatch(id))
            throw new FormatException($"invalid radio plugin id '{id}'");

        var name = ((string?)root["name"] ?? "").Trim();
        if (name.Length is 0 or > 80)
            throw new FormatException($"radio plugin '{id}': name must be 1..80 characters");

        var version = ((string?)root["version"] ?? "").Trim();
        if (version.Length is 0 or > 32)
            throw new FormatException($"radio plugin '{id}': version must be 1..32 characters");

        var author = ((string?)root["author"] ?? "").Trim();
        var exe = ((string?)root["exe"] ?? "").Trim();
        ValidateRelativeExePath(id, exe);

        var exeSha256 = ((string?)root["exeSha256"] ?? "").Trim().ToLowerInvariant();
        if (exeSha256.Length > 0 && !Sha256Pattern.IsMatch(exeSha256))
            throw new FormatException($"radio plugin '{id}': exeSha256 must be 64 lower-case hex digits");

        var stop = ParseStop((string?)root["stop"] ?? "quit");
        var grammar = ParseGrammar((string?)root["grammar"] ?? "npp-v1");
        var caps = ParseCapabilities(root["capabilities"] as JsonObject);

        if (root["adapters"] is not JsonArray adaptersArr || adaptersArr.Count == 0)
            throw new FormatException($"radio plugin '{id}': adapters must be a non-empty array");

        var adapters = new List<RadioAdapterMatch>(adaptersArr.Count);
        foreach (var node in adaptersArr)
        {
            if (node is not JsonObject ao)
                throw new FormatException($"radio plugin '{id}': adapter entry must be an object");
            adapters.Add(ParseAdapter(id, ao));
        }

        return new RadioPluginManifest(api, id, name, version, author, exe, exeSha256, stop, grammar, caps, adapters);
    }

    public bool TryMatchHardware(string instanceId, out RadioAdapterMatch? match)
    {
        foreach (var adapter in Adapters)
        {
            if (adapter.Matches(instanceId))
            {
                match = adapter;
                return true;
            }
        }
        match = null;
        return false;
    }

    static void ValidateRelativeExePath(string id, string exe)
    {
        if (string.IsNullOrWhiteSpace(exe) || exe.Length > 160)
            throw new FormatException($"radio plugin '{id}': exe path is empty or too long");
        if (Path.IsPathRooted(exe) || exe.StartsWith('/') || exe.StartsWith('\\') || exe.Contains(':'))
            throw new FormatException($"radio plugin '{id}': exe must be a relative path");
        var segments = exe.Split(['/', '\\']);
        if (segments.Any(s => s is "" or "." or ".."))
            throw new FormatException($"radio plugin '{id}': exe must not contain empty or traversal segments");
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"radio plugin '{id}': exe must end with .exe");
    }

    static RadioStopKind ParseStop(string s) => s.Trim().ToLowerInvariant() switch
    {
        "quit-check-exit" or "quitcheckexit" => RadioStopKind.QuitCheckExit,
        "quit" => RadioStopKind.Quit,
        "exits-on-pipe-close" or "exitsonpipeclose" => RadioStopKind.ExitsOnPipeClose,
        "kill" => RadioStopKind.Kill,
        _ => throw new FormatException($"unknown stop policy '{s}'"),
    };

    static RadioArgGrammar ParseGrammar(string s) => s.Trim().ToLowerInvariant() switch
    {
        "npp-v1" or "nppv1" => RadioArgGrammar.NppV1,
        "iwx" => RadioArgGrammar.Iwx,
        "mediatek" => RadioArgGrammar.MediaTek,
        "realtek" => RadioArgGrammar.Realtek,
        _ => throw new FormatException($"unknown arg grammar '{s}'"),
    };

    static RadioPluginCapabilities ParseCapabilities(JsonObject? o)
    {
        if (o is null) return new RadioPluginCapabilities();
        bool Flag(string key, bool fallback = false) =>
            o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        return new RadioPluginCapabilities(
            ConcurrentWifi: Flag("concurrentWifi"),
            StationOn24GHz: Flag("stationOn24GHz", true),
            FastSend: Flag("fastSend"),
            Aggregate: Flag("aggregate"),
            HighThroughput: Flag("highThroughput"),
            FastUnlock: Flag("fastUnlock"),
            CoexPlan: Flag("coexPlan"),
            DataPlaneAccel: Flag("dataPlaneAccel"),
            StationWifi6: Flag("stationWifi6"),
            SingleStream: Flag("singleStream"),
            SlowScan: Flag("slowScan"),
            PanelHints: Flag("panelHints"),
            RestoreDriverOnFailedStart: Flag("restoreDriverOnFailedStart"),
            PassiveChannelFallback: Flag("passiveChannelFallback", true),
            ReportsFirmwareMac: Flag("reportsFirmwareMac"),
            LiveStationModeSwitch: Flag("liveStationModeSwitch"),
            FinishScanBeforeStop: Flag("finishScanBeforeStop"),
            EarlyFirmwareFault: Flag("earlyFirmwareFault"),
            StructuredEvents: Flag("structuredEvents", true));
    }

    static RadioAdapterMatch ParseAdapter(string id, JsonObject o)
    {
        var busText = ((string?)o["bus"] ?? "pcie").Trim().ToLowerInvariant();
        var bus = busText switch
        {
            "pcie" or "pci" => RadioBusKind.Pcie,
            "usb" => RadioBusKind.Usb,
            _ => throw new FormatException($"radio plugin '{id}': unknown bus '{busText}'"),
        };

        var vendor = ((string?)o["vendorId"] ?? "").Trim().ToUpperInvariant();
        var device = ((string?)o["deviceId"] ?? "").Trim().ToUpperInvariant();
        if (!RadioHardwareId.IsHex4(vendor) || !RadioHardwareId.IsHex4(device))
            throw new FormatException($"radio plugin '{id}': vendorId/deviceId must be 4 hex digits ({vendor}:{device})");

        var vendorName = ((string?)o["vendorName"] ?? "").Trim();
        var familyName = ((string?)o["familyName"] ?? "").Trim();
        if (vendorName.Length == 0 || familyName.Length == 0)
            throw new FormatException($"radio plugin '{id}': adapter {vendor}:{device} requires vendorName and familyName");

        var providers = (o["vendorProviderPatterns"] as JsonArray)?
            .Select(n => ((string?)n ?? "").Trim())
            .Where(s => s.Length > 0)
            .ToArray() ?? [vendorName];
        if (providers.Length == 0)
            throw new FormatException($"radio plugin '{id}': adapter {vendor}:{device} requires at least one provider pattern");

        uint minBar = bus == RadioBusKind.Pcie ? 0x2000u : 0u;
        if (o["minBarBytes"] is JsonValue bv)
        {
            if (bv.TryGetValue<uint>(out var u)) minBar = u;
            else if (bv.TryGetValue<string>(out var hex) && hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                     uint.TryParse(hex[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedHex))
                minBar = parsedHex;
            else
                throw new FormatException($"radio plugin '{id}': invalid minBarBytes");
        }
        if (bus == RadioBusKind.Pcie && minBar == 0)
            throw new FormatException($"radio plugin '{id}': PCIe adapter {vendor}:{device} requires minBarBytes > 0");

        var proxyInf = ((string?)o["proxyInf"] ?? (bus == RadioBusKind.Pcie ? DefaultProxyInf : "")).Trim();
        var proxyService = ((string?)o["proxyService"] ?? (bus == RadioBusKind.Pcie ? DefaultProxyService : "WinUSB")).Trim();
        var proxyProvider = ((string?)o["proxyProvider"] ?? DefaultProxyProvider).Trim();

        var subsys = (string?)o["subsystemPattern"];
        if (!string.IsNullOrEmpty(subsys))
        {
            try { _ = new Regex(subsys, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
            catch (ArgumentException e) { throw new FormatException($"radio plugin '{id}': invalid subsystemPattern: {e.Message}"); }
        }

        var radioFamily = (string?)o["radioFamily"];
        var chipArgs = (o["chipArgs"] as JsonArray)?
            .Select(n => (string?)n)
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => s!)
            .ToArray();

        return new RadioAdapterMatch(bus, vendor, device, vendorName, familyName, providers, minBar,
            proxyInf, proxyService, proxyProvider, subsys, radioFamily, chipArgs);
    }
}

/// <summary>Parsers for Windows PCIe and USB PnP hardware/instance IDs.</summary>
public static class RadioHardwareId
{
    public static bool IsHex4(string s) => s.Length == 4 && s.All(Uri.IsHexDigit);

    /// <summary>Parses PCI\VEN_xxxx&amp;DEV_yyyy in any case with strict token boundaries.</summary>
    public static bool TryParsePciId(string instanceId, out string vendorId, out string deviceId)
    {
        vendorId = deviceId = "";
        const string pci = "PCI\\VEN_", dev = "&DEV_";
        var s = instanceId ?? "";
        if (s.Length < pci.Length + 4 + dev.Length + 4 || !s.StartsWith(pci, StringComparison.OrdinalIgnoreCase)) return false;
        var v = s.Substring(pci.Length, 4);
        if (!IsHex4(v) || string.Compare(s, pci.Length + 4, dev, 0, dev.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
        var at = pci.Length + 4 + dev.Length;
        var d = s.Substring(at, 4);
        if (!IsHex4(d)) return false;
        if (s.Length > at + 4 && s[at + 4] is not ('&' or '\\')) return false;
        vendorId = v.ToUpperInvariant();
        deviceId = d.ToUpperInvariant();
        return true;
    }

    /// <summary>Parses USB\VID_xxxx&amp;PID_yyyy in any case with strict token boundaries.</summary>
    public static bool TryParseUsbId(string instanceId, out string vendorId, out string productId)
    {
        vendorId = productId = "";
        const string usb = "USB\\VID_", pid = "&PID_";
        var s = instanceId ?? "";
        if (s.Length < usb.Length + 4 + pid.Length + 4 || !s.StartsWith(usb, StringComparison.OrdinalIgnoreCase)) return false;
        var v = s.Substring(usb.Length, 4);
        if (!IsHex4(v) || string.Compare(s, usb.Length + 4, pid, 0, pid.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
        var at = usb.Length + 4 + pid.Length;
        var p = s.Substring(at, 4);
        if (!IsHex4(p)) return false;
        if (s.Length > at + 4 && s[at + 4] is not ('&' or '\\')) return false;
        vendorId = v.ToUpperInvariant();
        productId = p.ToUpperInvariant();
        return true;
    }
}
