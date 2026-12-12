// SPDX-License-Identifier: GPL-2.0-only
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NekoDrop.Service;

/// <summary>Windows refused to bind a driver to the card (with its error code).</summary>
public sealed class CardBindException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Which driver owns the Wi-Fi card. Taking it binds the register-proxy driver
/// (WinUSB on a USB adapter), which is what devcon's "update" does:
/// UpdateDriverForPlugAndPlayDevices with INSTALLFLAG_FORCE, since the vendor's
/// driver ranks higher; giving it back binds the vendor's own INF the same way,
/// so no package is ever deleted. Which cards, and their proxy and driver names,
/// come from CardCatalog.
/// </summary>
public static class Card
{
    /// <summary>
    /// The device IDs (PCI DEV, USB PID) of the cards the service takes, without
    /// the vendor. Kept for callers of the earlier list; new code uses
    /// CardCatalog, where a device ID is only meaningful with its bus and vendor ID.
    /// </summary>
    public static readonly string[] DeviceIds = CardCatalog.ActiveProfiles.Select(p => p.DeviceId).ToArray();

    /// <param name="Profile">the catalog entry the card matched: vendor, radio, capabilities, proxy names</param>
    /// <param name="Provider">the bound driver's provider (class key ProviderName)</param>
    /// <param name="Problem">Device Manager's problem code (0: none, or the device is not started yet)</param>
    public sealed record Info(string InstanceId, string HardwareId, string Service, string InfPath,
                              AdapterProfile Profile, string Provider = "", uint Problem = 0, Guid? NetworkInterfaceId = null,
                              bool Started = false);

    /// <summary>
    /// The vendor's INF for a card in %windir%\INF, when none was recorded: the
    /// card was already on the proxy when the service first saw it (it had no
    /// driver, and Windows put the proxy on as soon as setup added it to the
    /// driver store), or service.json was lost. Read from the published INFs,
    /// not pnputil, whose XML output Windows 10 lacks. "" when there is none.
    /// </summary>
    public static string FindVendorInfInStore(AdapterProfile profile)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
        var infs = new List<(string, string, DateTime)>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "oem*.inf"))
            {
                try
                {
                    if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) continue;
                    infs.Add((f, File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return PickVendorInf(infs, profile);
    }

    /// <summary>
    /// Of these INFs, the newest network (Class=Net) one that names the card's
    /// hardware ID and is not nekodrop's own; "" when none does.
    /// </summary>
    public static string PickVendorInf(IEnumerable<(string Path, string Text, DateTime Written)> infs, AdapterProfile profile)
    {
        var id = new System.Text.RegularExpressions.Regex(
            System.Text.RegularExpressions.Regex.Escape(profile.HardwareId) + "(?![0-9A-Fa-f])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var net = new System.Text.RegularExpressions.Regex(@"^\s*Class\s*=\s*""?Net""?\s*(;.*)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline);
        return infs
            .Where(i => i.Text is { Length: > 0 } t && id.IsMatch(t) && net.IsMatch(t) &&
                        !t.Contains(profile.ProxyInfStem, StringComparison.OrdinalIgnoreCase) &&
                        !t.Contains(profile.ProxyProvider, StringComparison.OrdinalIgnoreCase) &&
                        !t.Contains("nekodrop-wlan", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.Written)
            .Select(i => i.Path)
            .FirstOrDefault() ?? "";
    }

    /// <summary>The user's manual choice (Settings, "Wi-Fi card"): a PCI or USB hardware ID and a CardCatalog.ManualModels key.</summary>
    public static (string HardwareId, string Model) Manual { get; set; } = ("", "");

    /// <summary>The bus trees a card can be found in: PCI (register proxy) and USB (WinUSB).</summary>
    static readonly string[] BusEnumerators = [CardCatalog.PciBus, CardCatalog.UsbBus];

    /// <summary>
    /// A composite USB device's interface child ("USB\VID_..&amp;PID_..&amp;MI_00"), not the
    /// device node a driver for the whole adapter binds to.
    /// </summary>
    static bool UsbInterfaceChild(string instanceId) => instanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The card to drive: a card the catalog recognizes by its ID first; when
    /// there is none, the card the user matched to a model by hand.
    /// </summary>
    public static Info? Find(string? instanceId = null)
    {
        Info? manual = null;
        var (manualHw, manualModel) = Manual;
        foreach (var bus in BusEnumerators)
        {
            var set = SetupDiGetClassDevsW(IntPtr.Zero, bus, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == new IntPtr(-1)) continue;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    var id = InstanceId(set, ref data);
                    if (instanceId is not null && !id.Equals(instanceId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (UsbInterfaceChild(id)) continue;
                    // Only active profiles: cards listed for diagnostics only are never taken.
                    var profile = CardCatalog.MatchActive(id);
                    if (profile is null && manual is null && manualHw.Length > 0 &&
                        id.StartsWith(manualHw, StringComparison.OrdinalIgnoreCase) &&
                        (id.Length == manualHw.Length || id[manualHw.Length] is '&' or '\\'))
                    {
                        if (CardCatalog.ManualProfile(id, manualModel) is { } mp) manual = Describe(set, ref data, id, mp);
                        continue;
                    }
                    if (profile is null) continue;
                    return Describe(set, ref data, id, profile);
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        return manual;
    }

    static Info Describe(IntPtr set, ref SP_DEVINFO_DATA data, string id, AdapterProfile profile)
    {
        var service = RegistryProperty(set, ref data, SPDRP_SERVICE);
        var (inf, provider, interfaceId) = DriverInfo(id);
        const uint DN_STARTED = 0x8;
        bool hasStatus = CM_Get_DevNode_Status(out var status, out var problem, data.DevInst, 0) == 0;
        return new Info(id, profile.HardwareId, service, inf, profile, provider, problem, interfaceId,
                        hasStatus && (status & DN_STARTED) != 0);
    }

    /// <summary>A PCI or USB device that may be a Wi-Fi card, for the manual choice.</summary>
    /// <param name="HardwareId">"PCI\VEN_xxxx&amp;DEV_yyyy" or "USB\VID_xxxx&amp;PID_yyyy"</param>
    /// <param name="Recognized">the catalog takes it by its ID</param>
    public sealed record Candidate(string HardwareId, string Name, bool Recognized);

    static readonly Guid NetClass = new("4d36e972-e325-11ce-bfc1-08002be10318");

    /// <summary>
    /// Network controllers on PCI and USB (class Net, nekodrop's own class, or no
    /// driver at all) from vendors with a nekodrop backend, for Settings' card list.
    /// </summary>
    public static IReadOnlyList<Candidate> Candidates()
    {
        var list = new List<Candidate>();
        foreach (var bus in BusEnumerators)
        {
            // A bus only offers the vendors that have a manual model for it.
            var vendors = CardCatalog.ManualModels.Where(m => m.Bus == bus).Select(m => m.VendorId).ToHashSet();
            var set = SetupDiGetClassDevsW(IntPtr.Zero, bus, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == new IntPtr(-1)) continue;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    var id = InstanceId(set, ref data);
                    if (UsbInterfaceChild(id)) continue;
                    if (!CardCatalog.TryParseBusId(id, out var b, out var v, out var d) || !vendors.Contains(v)) continue;
                    var recognized = CardCatalog.MatchActive(id) is not null;
                    var className = RegistryProperty(set, ref data, SPDRP_CLASS);
                    // Network adapters, nekodrop's own class, or a card with no driver yet;
                    // never the vendors' Ethernet chips' audio, USB or bridge functions.
                    if (!recognized && data.ClassGuid != NetClass && data.ClassGuid != Guid.Empty &&
                        !className.Equals("WinAwdlRadio", StringComparison.OrdinalIgnoreCase)) continue;
                    var name = RegistryProperty(set, ref data, SPDRP_FRIENDLYNAME);
                    if (name.Length == 0) name = RegistryProperty(set, ref data, SPDRP_DEVICEDESC);
                    list.Add(new Candidate(CardCatalog.HardwareIdOf(b, v, d), name, recognized));
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        return list;
    }

    public static bool TakenByProxy(Info card) =>
        string.Equals(card.Service, card.Profile.ProxyService, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Bound to nekodrop's proxy, running or not. The INF name says nothing
    /// (Windows renames it oemNN.inf), so the proxy INF's Provider tells it
    /// apart: a proxy that failed to start was taken for the vendor's driver
    /// and recorded as the one to give the card back to (issue #12).
    /// </summary>
    public static bool BoundToProxy(Info card) =>
        TakenByProxy(card) || string.Equals(card.Provider, card.Profile.ProxyProvider, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Bound to nekodrop's own proxy specifically. WinUSB is a generic service
    /// shared by libwdi/Zadig and other WinUSB devices, so for a USB card the
    /// service name alone does not prove the card is ours: the proxy INF's
    /// Provider must match too, or TakeCard would skip binding our INF over a
    /// foreign WinUSB. PCI keeps the service-name test (unchanged).
    /// </summary>
    public static bool TakenByOurProxy(Info card) =>
        TakenByProxy(card) && (card.Profile.Bus != CardCatalog.UsbBus ||
            string.Equals(card.Provider, card.Profile.ProxyProvider, StringComparison.OrdinalIgnoreCase));
    internal static bool VendorDriverStarted(Info? card, string instanceId, string inf) =>
        card is { Started: true, Problem: 0, Service.Length: > 0, InfPath.Length: > 0 } &&
        card.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(card.InfPath).Equals(Path.GetFileName(inf), StringComparison.OrdinalIgnoreCase) &&
        !BoundToProxy(card);

    static readonly CardBindings Bindings = new();
    internal static Task? PendingBind(string hardwareId) => Bindings.Pending(hardwareId);
    /// <summary>
    /// Binds `inf` to the card, whatever ranks higher. The call has been seen to
    /// block for minutes (hardware, 2026-11-17); after `timeout` the caller goes
    /// on and checks which driver owns the card.
    /// </summary>
    public static void Bind(string hardwareId, string inf, TimeSpan? timeout = null)
    {
        Bindings.Run(hardwareId, inf, timeout ?? TimeSpan.FromSeconds(45), () =>
        {
            if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, inf, INSTALLFLAG_FORCE, out _))
            {
                var w = new Win32Exception(Marshal.GetLastWin32Error());
                throw new CardBindException(
                    $"binding {Path.GetFileName(inf)} failed: 0x{w.NativeErrorCode:x8} {w.Message}", w);
            }
        });
    }

    /// <summary>
    /// Restarts the card through PnP. A user-mode radio that was stopped while
    /// the card was still in its AWDL/firmware state can leave the Intel
    /// adapter "up but slow" after Windows takes it back; stopping the radio
    /// process cannot always reset the hardware (nic_lock can fail). Restarting
    /// the vendor device makes Windows reload the firmware and DMA from a clean
    /// state, which is what an uninstall/reboot does.
    /// </summary>
    public static bool Restart(string instanceId)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("/restart-device");
            psi.ArgumentList.Add(instanceId);
            using var p = Process.Start(psi);
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30000))
            {
                try { p.Kill(); } catch { }
                throw new InvalidOperationException("pnputil /restart-device timed out");
            }
            string text = ((output.Wait(1000) ? output.Result : "") + " " +
                           (errors.Wait(1000) ? errors.Result : "")).Trim();
            if (p.ExitCode != 0)
            {
                // The caller logs the failure; include what pnputil said.
                throw new InvalidOperationException(
                    "pnputil /restart-device exited " + p.ExitCode + ": " +
                    text.Replace("\r", " ").Replace("\n", " "));
            }
            return true;
        }
        catch (Exception e)
        {
            throw new InvalidOperationException("could not restart the Wi-Fi device: " + e.Message, e);
        }
    }

    static string InstanceId(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var sb = new StringBuilder(512);
        return SetupDiGetDeviceInstanceIdW(set, ref data, sb, sb.Capacity, out _) ? sb.ToString() : "";
    }

    static string RegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property)
    {
        var buf = new byte[1024];
        return SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out _, buf, (uint)buf.Length, out var size)
            ? Encoding.Unicode.GetString(buf, 0, (int)Math.Max(0, size - 2)).TrimEnd('\0')
            : "";
    }

    /// <summary>The current Windows network interface of this PnP instance after the vendor driver binds.</summary>
    public static Guid? NetworkInterfaceId(string instanceId) => DriverInfo(instanceId).InterfaceId;

    static (string Inf, string Provider, Guid? InterfaceId) DriverInfo(string instanceId)
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
        var driver = key?.GetValue("Driver") as string;
        if (driver is null) return ("", "", null);
        using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Control\Class\{driver}");
        var inf = cls?.GetValue("InfPath") as string;
        var provider = cls?.GetValue("ProviderName") as string ?? "";
        Guid? interfaceId = Guid.TryParse(cls?.GetValue("NetCfgInstanceId") as string, out var guid) ? guid : null;
        return (inf is null ? "" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", inf),
                provider, interfaceId);
    }

    const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4, SPDRP_SERVICE = 0x4, INSTALLFLAG_FORCE = 0x1,
               SPDRP_DEVICEDESC = 0x0, SPDRP_CLASS = 0x7, SPDRP_FRIENDLYNAME = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data, uint property,
        out uint type, byte[] buffer, uint size, out uint required);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwnd, string hardwareId, string infPath,
        uint flags, out bool reboot);
}
