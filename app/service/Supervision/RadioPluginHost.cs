// SPDX-License-Identifier: GPL-2.0-only
using System.Security.Cryptography;

namespace NekoDrop.Service;

/// <summary>One validated, loaded NPP-Radio v1 plugin and the adapter profiles it contributes.</summary>
public sealed record LoadedRadioPlugin(
    RadioPluginManifest Manifest,
    string PluginDirectory,
    string ExeFullPath,
    bool SignatureVerified,
    IReadOnlyList<AdapterProfile> Profiles);

/// <summary>
/// Adapter module backed by an external NPP-Radio v1 plugin manifest (radio.json).
/// </summary>
public sealed class PluginChipModule : IChipModule
{
    readonly RadioPluginManifest _manifest;
    readonly RadioAdapterMatch _adapter;

    public PluginChipModule(RadioPluginManifest manifest, RadioAdapterMatch adapter, string exeFullPath)
    {
        _manifest = manifest;
        _adapter = adapter;
        ExeFullPath = exeFullPath;
        Traits = new ChipTraits
        {
            Stop = manifest.Stop switch
            {
                RadioStopKind.QuitCheckExit => RadioStop.QuitCheckExit,
                RadioStopKind.Quit => RadioStop.Quit,
                RadioStopKind.ExitsOnPipeClose => RadioStop.ExitsOnPipeClose,
                _ => RadioStop.Kill,
            },
            EarlyFirmwareFault = manifest.Capabilities.EarlyFirmwareFault,
            SlowScan = manifest.Capabilities.SlowScan,
            PanelHints = manifest.Capabilities.PanelHints,
            RestoreDriverOnFailedStart = manifest.Capabilities.RestoreDriverOnFailedStart,
            PassiveChannelFallback = manifest.Capabilities.PassiveChannelFallback,
            ReportsFirmwareMac = manifest.Capabilities.ReportsFirmwareMac,
            LiveStationModeSwitch = manifest.Capabilities.LiveStationModeSwitch,
            FinishScanBeforeStop = manifest.Capabilities.FinishScanBeforeStop,
            SingleStream = manifest.Capabilities.SingleStream,
        };
    }

    public string PluginId => _manifest.Id;
    public string ExeFullPath { get; }
    public RadioArgGrammar Grammar => _manifest.Grammar;
    public RadioPluginCapabilities PluginCapabilities => _manifest.Capabilities;

    // Built-in enum fallback values (never used to dispatch built-in vendors for plugin profiles).
    public ChipKind Kind => ChipKind.Iwx;
    public RadioVendor Vendor => RadioVendor.Intel;
    public string ExeName => Path.GetFileName(ExeFullPath);
    public ChipTraits Traits { get; }

    public RadioOptions Supported(AdapterProfile profile)
    {
        var c = _manifest.Capabilities;
        var opts = RadioOptions.None;
        if (c.FastUnlock) opts |= RadioOptions.FastUnlock;
        if (c.CoexPlan) opts |= RadioOptions.CoexPlan;
        if (c.HighThroughput) opts |= RadioOptions.HighThroughput;
        if (c.DataPlaneAccel) opts |= RadioOptions.DataPlaneAccel;
        if (c.StationWifi6) opts |= RadioOptions.StationWifi6;
        return opts;
    }

    public IEnumerable<string> ChipArgs(RadioStart s) => _adapter.ChipArgs ?? [];

    public bool TakesHe80(RadioStart s) => s.HighThroughput && _manifest.Capabilities.HighThroughput;

    public IReadOnlyList<string> BuildArgs(RadioStart s)
    {
        var args = new List<string> { s.Channel.ToString(), "--width", s.Width.ToString() };
        args.AddRange(ChipArgs(s));
        var c = _manifest.Capabilities;
        switch (_manifest.Grammar)
        {
            case RadioArgGrammar.Iwx:
                if (!string.IsNullOrEmpty(s.Country)) args.AddRange(["--country", s.Country]);
                if (s.StaConf is not null) args.AddRange(["--sta-config", s.StaConf]);
                if (c.FastSend) args.AddRange(["--tx-window", "64"]);
                if (s.Aggregate && c.Aggregate) args.Add("--aggregate");
                if (s.FastUnlock && c.FastUnlock) args.Add("--fast-unlock");
                if (s.CoexPlan && c.CoexPlan) args.Add("--coex-plan");
                if (s.BtCoexBalanced) args.AddRange(["--bt-coex", "1"]);
                if (s.HighThroughput && c.HighThroughput) args.Add("--he80");
                if (s.Profile.RadioFamily is { Length: > 0 } fam) args.AddRange(["--family", fam]);
                break;
            case RadioArgGrammar.MediaTek:
                if (s.FirmwareCountry is { } mc) args.AddRange(["--country", mc]);
                if (s.StaConf is not null) args.AddRange(["--sta-config", s.StaConf]);
                if (s.HighThroughput && c.HighThroughput) args.Add("--he80");
                break;
            case RadioArgGrammar.Realtek:
                if (s.FirmwareCountry is { } rc) args.AddRange(["--country", rc]);
                break;
            case RadioArgGrammar.NppV1:
            default:
                if (s.FirmwareCountry is { } nc) args.AddRange(["--country", nc]);
                if (s.StaConf is not null && c.ConcurrentWifi) args.AddRange(["--sta-config", s.StaConf]);
                if (s.HighThroughput && c.HighThroughput) args.Add("--he80");
                if (c.StructuredEvents) args.Add("--json-events");
                break;
        }
        return args;
    }
}

/// <summary>
/// Service-side NPP-Radio v1 plugin host. Discovers, verifies signatures &amp; SHA-256 digests,
/// and exposes external PCIe/USB radio driver plugins to CardCatalog and Card.Find().
/// </summary>
public static class RadioPluginHost
{
    static readonly object Gate = new();
    static List<LoadedRadioPlugin> _loaded = [];

    public static IReadOnlyList<LoadedRadioPlugin> Loaded
    {
        get { lock (Gate) return [.. _loaded]; }
    }

    public static bool HasUsbPlugins
    {
        get
        {
            lock (Gate)
                return _loaded.Any(p => p.Profiles.Any(a => a.Bus == CardCatalog.UsbBus));
        }
    }

    /// <summary>
    /// Reloads radio plugins from trusted admin-locked directories ({installRoot}\radios and %ProgramData%\nekodrop\radios).
    /// </summary>
    public static IReadOnlyList<LoadedRadioPlugin> Reload(string installRoot, bool allowUnsignedLocal, Action<string>? log = null)
    {
        var dirs = new[]
        {
            Path.Combine(installRoot, "radios"),
            Path.Combine(ServiceConfig.Folder, "radios"),
        };
        var result = new List<LoadedRadioPlugin>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            foreach (var p in LoadFromDirectory(dir, allowUnsignedLocal, log))
            {
                if (seenIds.Add(p.Manifest.Id)) result.Add(p);
                else log?.Invoke($"radio-plugin: duplicate id '{p.Manifest.Id}' in {p.PluginDirectory} ignored");
            }
        }
        lock (Gate) _loaded = result;
        return result;
    }

    /// <summary>Installs a custom loaded set (primarily for offline self-tests).</summary>
    internal static void SetLoadedForTest(IEnumerable<LoadedRadioPlugin> plugins)
    {
        lock (Gate) _loaded = [.. plugins];
    }

    /// <summary>Finds the first plugin adapter profile matching a PCIe or USB PnP instance ID.</summary>
    public static AdapterProfile? FindProfile(string instanceId)
    {
        lock (Gate)
        {
            foreach (var plugin in _loaded)
                foreach (var profile in plugin.Profiles)
                    if (profile.PluginMatch is { } match && match.Matches(instanceId))
                        return profile;
        }
        return null;
    }

    /// <summary>
    /// Scans <paramref name="radiosRoot"/> for child folders containing radio.json and validates each plugin.
    /// Signed plugins require a valid ECDSA P-256 radio.json.sig and matching exeSha256.
    /// Unsigned plugins are rejected unless <paramref name="allowUnsignedLocal"/> is explicitly true.
    /// </summary>
    public static List<LoadedRadioPlugin> LoadFromDirectory(
        string radiosRoot,
        bool allowUnsignedLocal,
        Action<string>? log = null,
        IEnumerable<string>? trustedPublicKeys = null)
    {
        var loaded = new List<LoadedRadioPlugin>();
        if (string.IsNullOrWhiteSpace(radiosRoot) || !Directory.Exists(radiosRoot)) return loaded;
        if (IsReparsePoint(radiosRoot))
        {
            log?.Invoke($"radio-plugin: refusing reparse point root '{radiosRoot}'");
            return loaded;
        }

        foreach (var dir in Directory.EnumerateDirectories(radiosRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            if (IsReparsePoint(dir))
            {
                log?.Invoke($"radio-plugin: refusing reparse point plugin directory '{dir}'");
                continue;
            }
            var manifestPath = Path.Combine(dir, "radio.json");
            if (!File.Exists(manifestPath) || IsReparsePoint(manifestPath)) continue;

            try
            {
                var manifestBytes = File.ReadAllBytes(manifestPath);
                var manifest = RadioPluginManifest.Parse(System.Text.Encoding.UTF8.GetString(manifestBytes));

                // Resolve and jail exe path inside plugin directory.
                var fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var exePath = Path.GetFullPath(Path.Combine(dir, manifest.Exe));
                if (!exePath.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))
                {
                    log?.Invoke($"radio-plugin '{manifest.Id}': exe escapes plugin directory");
                    continue;
                }
                if (!File.Exists(exePath) || IsReparsePoint(exePath))
                {
                    log?.Invoke($"radio-plugin '{manifest.Id}': missing or reparse-point executable '{manifest.Exe}'");
                    continue;
                }

                // Zero-trust signature gate (LocalSystem daemon).
                var sigPath = Path.Combine(dir, "radio.json.sig");
                bool verified = false;
                if (File.Exists(sigPath) && !IsReparsePoint(sigPath))
                {
                    var sigText = File.ReadAllText(sigPath);
                    verified = ServiceProtocol.VerifyEcdsaP256(manifestBytes, sigText, trustedPublicKeys);
                    if (!verified)
                    {
                        log?.Invoke($"radio-plugin '{manifest.Id}': invalid ECDSA signature in radio.json.sig; rejected");
                        continue;
                    }
                }
                else if (!allowUnsignedLocal)
                {
                    log?.Invoke($"radio-plugin '{manifest.Id}': unsigned plugin rejected (enable AllowUnsignedLocalRadioPlugins in admin service.json for local development)");
                    continue;
                }

                // Signed plugins must cryptographically pin their executable SHA-256.
                if (verified && string.IsNullOrEmpty(manifest.ExeSha256))
                {
                    log?.Invoke($"radio-plugin '{manifest.Id}': signed manifest is missing exeSha256; rejected");
                    continue;
                }
                if (!string.IsNullOrEmpty(manifest.ExeSha256))
                {
                    var actualHash = ComputeSha256Hex(exePath);
                    if (!string.Equals(actualHash, manifest.ExeSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        log?.Invoke($"radio-plugin '{manifest.Id}': executable SHA-256 mismatch (expected {manifest.ExeSha256}, got {actualHash}); rejected");
                        continue;
                    }
                }

                var profiles = new List<AdapterProfile>(manifest.Adapters.Count);
                foreach (var adapter in manifest.Adapters)
                {
                    var module = new PluginChipModule(manifest, adapter, exePath);
                    var caps = new AdapterCapabilities(
                        SupportsConcurrentWifi: manifest.Capabilities.ConcurrentWifi,
                        SupportsFastSend: manifest.Capabilities.FastSend,
                        SupportsAggregate: manifest.Capabilities.Aggregate,
                        MinBarBytes: adapter.MinBarBytes,
                        StationOn24GHz: manifest.Capabilities.StationOn24GHz);
                    var profile = new AdapterProfile(
                        VendorId: adapter.VendorId,
                        DeviceId: adapter.DeviceId,
                        VendorName: adapter.VendorName,
                        FamilyName: adapter.FamilyName,
                        Chip: ChipKind.Iwx,
                        Capabilities: caps,
                        ProxyInfName: adapter.ProxyInfName,
                        ProxyService: adapter.ProxyService,
                        ProxyProvider: adapter.ProxyProvider,
                        VendorProviderPatterns: adapter.VendorProviderPatterns,
                        Active: true,
                        RadioFamily: adapter.RadioFamily,
                        PluginModule: module,
                        PluginMatch: adapter)
                    {
                        Bus = adapter.Bus == RadioBusKind.Usb ? CardCatalog.UsbBus : CardCatalog.PciBus,
                    };
                    profiles.Add(profile);
                }

                loaded.Add(new LoadedRadioPlugin(manifest, dir, exePath, verified, profiles));
                log?.Invoke($"radio-plugin: loaded '{manifest.Id}' v{manifest.Version} ({profiles.Count} adapter(s), {(verified ? "signed" : "unsigned-dev")})");
            }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"radio-plugin: skipped '{Path.GetFileName(dir)}': {e.Message}");
            }
        }
        return loaded;
    }

    static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception) { return true; }
    }

    static string ComputeSha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}
