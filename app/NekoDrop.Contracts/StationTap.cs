// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace NekoDrop.Contracts;

/// <summary>
/// Locates and validates nekodrop's dedicated TAP-Windows station adapter (tap0901).
/// Shared between NekoDropService and FlClashLink.
/// </summary>
public static class StationTap
{
    // Keep the order in sync with installer/setup-tap.ps1. Other VPNs can also use tap0901.
    static readonly string[] Names = ["nekodrop", "nekodrop-tap", "nekodrop-tap-backup"];
    const string NetworkClass = "{4D36E972-E325-11CE-BFC1-08002BE10318}";

    public static bool IsKnownName(string? name) =>
        !string.IsNullOrEmpty(name) && Names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static bool HasIpv4Gateway(Guid id) => FindWithIpv4Gateway(id) != null;

    public static NetworkInterface? FindWithIpv4Gateway(Guid id)
    {
        var nic = Find(id);
        if (nic?.OperationalStatus != OperationalStatus.Up) return null;
        var props = nic.GetIPProperties();
        bool usable = props.UnicastAddresses.Any(u => u.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred &&
                                                      RoutableIpv4(u.Address)) &&
                      props.GatewayAddresses.Any(g => RoutableIpv4(g.Address));
        return usable ? nic : null;
    }

    public static bool RoutableIpv4(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork &&
        !address.Equals(IPAddress.Any) && !IPAddress.IsLoopback(address) &&
        address.GetAddressBytes() is not [169, 254, _, _];

    public static NetworkInterface? Find(Guid? interfaceId = null, bool canonicalOnly = false) =>
        Find(out _, interfaceId, canonicalOnly);

    public static NetworkInterface? Find(out string radioId, Guid? interfaceId = null, bool canonicalOnly = false)
    {
        radioId = "";
        var interfaces = NetworkInterface.GetAllNetworkInterfaces();
        foreach (var name in Names)
        foreach (var nic in interfaces)
        {
            if ((canonicalOnly && name != Names[0]) || !name.Equals(nic.Name, StringComparison.OrdinalIgnoreCase) ||
                nic.OperationalStatus == OperationalStatus.NotPresent || !Guid.TryParse(nic.Id, out var guid) ||
                (interfaceId.HasValue && interfaceId.Value != guid)) continue;
            // Match the same ComponentId that TapAdapter::open will accept.
            var connection = $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Network\{NetworkClass}\{guid:B}\Connection";
            if (Registry.GetValue(connection, "PnpInstanceID", null) is not string device) continue;
            var instance = $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Enum\{device}";
            if (Registry.GetValue(instance, "Driver", null) is not string driver) continue;
            var key = $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Class\{driver}";
            if (string.Equals(Registry.GetValue(key, "ComponentId", null) as string, "tap0901",
                              StringComparison.OrdinalIgnoreCase) &&
                Registry.GetValue(key, "NetCfgInstanceId", null) is string registryId &&
                Guid.TryParse(registryId, out var registered) && registered == guid)
            {
                // Released radios compare this registry string byte for byte, including its case.
                radioId = registryId;
                return nic;
            }
        }
        return null;
    }
}
