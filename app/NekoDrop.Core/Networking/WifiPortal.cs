// SPDX-License-Identifier: GPL-2.0-only
using System.Text.Json.Nodes;
using Windows.Networking.Connectivity;

namespace NekoDrop;

internal static class WifiPortal
{
    internal static string ConnectedSsid(JsonObject state) =>
        (string?)state["wifi"] == "connected" &&
        ((bool?)state["stationRetained"] == true ||
         (((string?)state["effectiveMode"] ?? (string?)state["mode"]) == "concurrent" && (string?)state["radio"] == "on"))
            ? (string?)state["ssid"] ?? "" : "";

    internal static bool HasLimitedAccess(string interfaceId)
    {
        if (!Guid.TryParse(interfaceId, out var id) || id == Guid.Empty) return false;
        try
        {
            var profiles = NetworkInformation.GetConnectionProfiles().Select(profile =>
                (profile.NetworkAdapter?.NetworkAdapterId, (Func<NetworkConnectivityLevel>)profile.GetNetworkConnectivityLevel));
            return HasLimitedAccess(id, profiles);
        }
        catch (Exception)
        {
            // An unavailable Windows connectivity assessment cannot confirm a portal.
            return false;
        }
    }

    internal static bool HasLimitedAccess(Guid id, IEnumerable<(Guid? AdapterId, Func<NetworkConnectivityLevel> GetLevel)> profiles)
    {
        bool constrained = false;
        foreach (var profile in profiles)
        {
            if (profile.AdapterId != id) continue;
            var level = profile.GetLevel();
            if (level == NetworkConnectivityLevel.InternetAccess) return false;
            if (level == NetworkConnectivityLevel.ConstrainedInternetAccess) constrained = true;
        }
        return constrained;
    }
}
