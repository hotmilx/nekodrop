// SPDX-License-Identifier: GPL-2.0-only
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NekoDrop.Service;

/// <summary>How Wi-Fi and AirDrop share the card.</summary>
public enum NetMode
{
    /// <summary>Our driver joins the Wi-Fi network beside AWDL (WPA2-Personal or open).</summary>
    Concurrent,
    /// <summary>Windows keeps the Wi-Fi card between AirDrop sessions.</summary>
    OnDemand,
    /// <summary>AirDrop stays off. An active MT7925 station can keep carrying Wi-Fi over its TAP.</summary>
    Off,
}

/// <summary>Machine-wide settings, in %ProgramData%\nekodrop\service.json.</summary>
public sealed class UnsupportedNetwork
{
    public string Reason { get; set; } = "";
    public DateTime SeenUtc { get; set; }
}

public sealed class ServiceConfig
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public NetMode Mode { get; set; } = NetMode.Concurrent;
    /// <summary>Tray Quit leaves the adapter with Windows until the desktop app reopens.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PausedAfterQuit { get; set; }
    /// <summary>The AWDL channel to start on; the peer's channel is followed from there.</summary>
    public int StartChannel { get; set; } = 6;
    /// <summary>Last country learned from a peer or a network, "" if none.</summary>
    public string Country { get; set; } = "";
    /// <summary>Last 5 GHz channel a peer used (44 or 149), 0 if none.</summary>
    public int PeerChannel { get; set; }
    /// <summary>Keep AirDrop on this channel instead of following peers, 0 = automatic
    /// (the default). For setups where the peers need different channels: a Mac whose
    /// AWDL listener sits on 6 (its router in 36-64 at 160 MHz) is only reachable there,
    /// while an iPhone keeps naming 149, so following the phone loses the Mac.</summary>
    public int PinChannel { get; set; }
    /// <summary>A peer's channel sequence has included 149 here, so 149 is a safe fallback (#186).</summary>
    public bool PeerVisits149 { get; set; }
    /// <summary>AX201 SoF/HR2 (7AF0, subsystem 00748086) only: 20 MHz instead of 80 when
    /// AirDrop is on channel 149. Unset = on (#230: at 80 MHz sending stalled, at 20 MHz
    /// large files went both ways); false turns it off.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? Ax201SofChannel149Test20MHz { get; set; }
    // "Aggregate" (the A-MPDU switch) is gone: always on since 0.1.35, after
    // AX201 (30.8 MB/s) and AX200 (9-25 MiB/s, #4) data. Old files' field is ignored.
    /// <summary>
    /// Experimental fast unlock of a passive 5 GHz AWDL channel (radio --fast-unlock, #11):
    /// earlier, repeated discovery scans so the firmware learns the country sooner. Off by default.
    /// </summary>
    public bool FastUnlock { get; set; }
    /// <summary>
    /// Experimental coexistence plan (radio --coex-plan, ForbiddenItlwm PR #30): with the
    /// station on another 5 GHz channel than AirDrop, the router's entries go into the AWDL
    /// schedule and the listener stays silent in them. Off by default.
    /// </summary>
    public bool CoexPlan { get; set; }
    /// <summary>
    /// Experimental high-throughput mode (awdld -H -M 1500, inspired by YiHoooong/owly #65):
    /// advertises Wi-Fi 6 HE80 in AWDL Data Path State TLV 12 on 5 GHz 80 MHz and raises
    /// awdl0 MTU from 1450 to 1500. Off by default.
    /// </summary>
    public bool HighThroughput { get; set; }
    /// <summary>
    /// The same AWDL address for every awdld start in one Windows session (awdld -a, #142),
    /// derived from this machine's MachineGuid, volume serial and boot time. A random one per
    /// run changes the link-local IPv6 address too, so every peer's neighbour and mDNS caches
    /// keep pointing at an address that is gone: macOS lists the PC several times and PC to PC
    /// transfers connect to the previous address. It changes on the next boot, so the card
    /// cannot be followed forever. On by default; off goes back to random per run.
    /// </summary>
    public bool StableAwdlAddress { get; set; } = true;
    /// <summary>
    /// Experimental station data-plane acceleration. It turns on both Intel
    /// RX Block Ack reordering (sta.conf ba=1) and the dedicated FIFO TAP writer
    /// thread (sta.conf tap_writers=1). Off by default: it can raise multi-connection
    /// throughput to 150–200 Mbps, but adds TAP queueing jitter and CPU use.
    /// </summary>
    public bool DataPlaneAccel { get; set; }
    /// <summary>
    /// Experimental Wi-Fi 6 for nekodrop's own Wi-Fi connection (sta.conf he=1):
    /// the Intel station asks a Wi-Fi 6 access point for 802.11ax (HE) and joins
    /// any other access point as before. Off by default.
    /// </summary>
    public bool StationWifi6 { get; set; }
    /// <summary>
    /// Networks nekodrop's station found it cannot join (#97), by SSID: the
    /// radio's reason ("tkip-group", "no-ccmp", "wep-or-wpa") and when. While
    /// Windows is on one of them, Concurrent mode runs on demand instead of
    /// taking the card; entries expire after a week, and choosing a mode
    /// clears them, so a router changed to WPA2-AES is tried again.
    /// </summary>
    public Dictionary<string, UnsupportedNetwork> UnsupportedNetworks { get; set; } = new();
    /// <summary>
    /// Concurrent mode shows the router the MAC address Windows' Wi-Fi adapter
    /// was using (WindowsMac, remembered before the card is taken) instead of
    /// the TAP adapter's own (#96). On by default.
    /// </summary>
    public bool KeepWindowsMac { get; set; } = true;
    public string WindowsMac { get; set; } = "";
    /// <summary>The PCI device instance that supplied WindowsMac, including when its vendor interface is gone.</summary>
    public string WindowsMacCard { get; set; } = "";
    public string HardwareMac { get; set; } = "";
    public string HardwareMacCard { get; set; } = "";
    /// <summary>nekodrop set the TAP adapter's address, so it may reset it (a manual one is left alone).</summary>
    public bool TapMacApplied { get; set; }
    /// <summary>The TAP selected for the last user-mode station, until its lease has been released.</summary>
    public Guid? StationTapId { get; set; }
    /// <summary>
    /// The user's manual choice when the card is not recognized by its ID
    /// (Settings, "Wi-Fi card"): its hardware ID ("PCI\VEN_xxxx&amp;DEV_yyyy" or
    /// "USB\VID_xxxx&amp;PID_yyyy") and a CardCatalog.ManualModels key; both "" for automatic.
    /// </summary>
    public string ManualCard { get; set; } = "";
    public string ManualModel { get; set; } = "";
    /// <summary>Seconds without AirDrop use before on-demand mode gives the card back.</summary>
    public int IdleSeconds { get; set; } = 90;
    /// <summary>
    /// In on-demand mode, give the Wi-Fi card back to Windows a few seconds after a
    /// transfer completes instead of waiting IdleSeconds (#96). Off by default.
    /// </summary>
    public bool QuickReleaseOnDemand { get; set; }
    /// <summary>
    /// The card was last seen off the PCIe bus (#338). Kept across a service restart:
    /// handing such a card to the vendor's kernel driver froze Windows.
    /// </summary>
    public bool CardOffBus { get; set; }
    /// <summary>Intel's own INF (oemNN.inf), remembered when the card is first taken.</summary>
    public string VendorInf { get; set; } = "";
    /// <summary>
    /// Developer switch (admin-writable service.json only): allows loading unsigned
    /// local NPP-Radio v1 plugins from radios\ directories. Off by default.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowUnsignedLocalRadioPlugins { get; set; }

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "nekodrop");
    static string FilePath => Path.Combine(Folder, "service.json");
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Refusing reparse point: {path}");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public static void EnsureSecureDirectory(string? dir = null)
    {
        var target = dir ?? Folder;
        RejectReparsePoint(target);
        Directory.CreateDirectory(target);
        RejectReparsePoint(target);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        new DirectoryInfo(target).SetAccessControl(acl);
    }

    static void LockAdminFile(string path)
    {
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(acl);
    }

    private static readonly object WriteLock = new();

    public static void WriteSecureAtomic(string path, ReadOnlySpan<byte> content)
    {
        lock (WriteLock)
        {
            EnsureSecureDirectory(Path.GetDirectoryName(path));
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            RejectReparsePoint(tmp);
            RejectReparsePoint(path);
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(content);
                    fs.Flush();
                }
                LockAdminFile(tmp);
                const int maxAttempts = 3;
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        File.Move(tmp, path, true);
                        return;
                    }
                    catch (Exception e) when (attempt < maxAttempts && (e is IOException or UnauthorizedAccessException))
                    {
                        Thread.Sleep(50);
                    }
                }
            }
            catch
            {
                try { File.Delete(tmp); } catch (Exception) { }
                throw;
            }
        }
    }

    public static ServiceConfig Load()
    {
        try
        {
            RejectReparsePoint(Folder);
            RejectReparsePoint(FilePath);
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<ServiceConfig>(File.ReadAllText(FilePath), Options) ?? new();
        }
        catch (Exception) { }
        return new();
    }

    public void Save() => WriteSecureAtomic(FilePath, JsonSerializer.SerializeToUtf8Bytes(this, Options));
}
