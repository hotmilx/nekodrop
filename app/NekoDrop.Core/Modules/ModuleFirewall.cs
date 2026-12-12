// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace NekoDrop;

/// <summary>
/// Keeps a module that may use the local network, but not the internet, to local
/// addresses. On a public network Windows' sandbox reaches the LAN only with the internet
/// capability (<see cref="ModuleSandbox.Capabilities(Func{string, bool}, bool)"/>), so the
/// elevated install adds an outbound block for the module's container on every other
/// address. Without that rule in force the module does not get the capability.
/// </summary>
internal static class ModuleFirewall
{
    /// <summary>
    /// Everything but 10/8, 127/8, 169.254/16, 172.16/12, 192.168/16, multicast and
    /// broadcast; for IPv6 the global addresses (link-local, unique local and multicast stay open).
    /// </summary>
    static readonly (string From, string To)[] Outside =
    [
        ("1.0.0.0", "9.255.255.255"), ("11.0.0.0", "126.255.255.255"), ("128.0.0.0", "169.253.255.255"),
        ("169.255.0.0", "172.15.255.255"), ("172.32.0.0", "192.167.255.255"), ("192.169.0.0", "223.255.255.255"),
    ];
    static readonly string[] OutsideV6 = ["2000::/3", "64:ff9b::/96"];

    static string Name(string id) => $"nekodrop plugin {id} local network only";

    static dynamic Policy() => Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2")
        ?? throw new InvalidOperationException("Windows Firewall is not available"))!;

    internal static bool IsOutside(string address)
    {
        static uint Value(string a) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(IPAddress.Parse(a).GetAddressBytes());
        var v = Value(address);
        return Outside.Any(r => v >= Value(r.From) && v <= Value(r.To));
    }

    /// <summary>Adds the rule for a module that needs it. Elevated (the install).</summary>
    public static void KeepToLan(PluginManifest m)
    {
        bool lan = m.Has(PluginPermissions.Lan) || m.Has(PluginPermissions.SendFiles) || m.Has(PluginPermissions.SendUrls) || m.Has(PluginPermissions.ReceiveFiles);
        if (!lan || m.Has(PluginPermissions.Internet)) return;
        try
        {
            dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule")
                ?? throw new InvalidOperationException("Windows Firewall is not available"))!;
            rule.Name = Name(m.Id);
            rule.Description = PluginInstaller.FirewallGroup;
            rule.Protocol = 256;  // any
            rule.RemoteAddresses = string.Join(",", Outside.Select(r => r.From + "-" + r.To).Concat(OutsideV6));
            rule.Direction = 2;   // NET_FW_RULE_DIR_OUT
            rule.Action = 0;      // NET_FW_ACTION_BLOCK
            rule.LocalAppPackageId = ModuleSandbox.ContainerSid(m.Id);
            rule.Profiles = 0x7FFFFFFF;
            rule.Enabled = true;
            Policy().Rules.Add(rule);
        }
        catch (Exception e) when (e is COMException or ArgumentException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { throw new InvalidOperationException("could not add the firewall rule: " + e.Message); }
    }

    /// <summary>The rule is there, ours, on, and the firewall is on for the networks in use. Any doubt is a no.</summary>
    public static bool KeepsToLan(string id)
    {
        try
        {
            dynamic policy = Policy();
            dynamic rule = policy.Rules.Item(Name(id));
            if (!(bool)rule.Enabled || (int)rule.Direction != 2 || (int)rule.Action != 0 ||
                !string.Equals((string)rule.LocalAppPackageId, ModuleSandbox.ContainerSid(id), StringComparison.OrdinalIgnoreCase)) return false;
            // Domain, private and public: the network may change while the module runs.
            foreach (var profile in new[] { 1, 2, 4 })
                if (!(bool)policy.FirewallEnabled[profile]) return false;
            return true;
        }
        catch (Exception e) when (e is COMException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException
                                      or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { return false; }
    }

    /// <summary>Elevated (the uninstall, and before an update adds it again).</summary>
    public static void Remove(string id)
    {
        try
        {
            // Remove takes one rule of the name at a time.
            for (int i = 0; i < 8; i++)
            {
                dynamic policy = Policy();
                _ = policy.Rules.Item(Name(id)); // throws FileNotFoundException when there is none left
                policy.Rules.Remove(Name(id));
            }
        }
        catch (Exception e) when (e is COMException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException
                                      or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
    }
}
