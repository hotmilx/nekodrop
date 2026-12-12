// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NekoDrop;

/// <summary>
/// Picks the PC's own LAN IPv4 address to offer a phone on the same Wi-Fi (#407,
/// thanks @s793016).
///
/// A Hyper-V external switch moves the PC's real LAN address onto a
/// "Hyper-V Virtual Ethernet Adapter" (vEthernet), so a virtual adapter is only
/// skipped when it has no default gateway (an internal / host-only switch).
/// Overlay VPNs (ZeroTier, Tailscale, WireGuard, ...) often carry a gateway and a
/// private address the phone can never reach, so they are skipped by name. A
/// gateway outside the adapter's own subnet (ZeroTier-style routes) does not count.
/// </summary>
static class LanAddress
{
    static readonly string[] Overlay =
    [
        "ZeroTier", "Tailscale", "WireGuard", "Wintun", "OpenVPN", "TAP-Windows", "TAP-Win32",
        "Hamachi", "Radmin", "NordLynx", "AnyConnect", "Fortinet", "SoftEther", "Npcap",
        "Cloudflare WARP", "Meta TUN", "Clash", "sing-tun", "Mihomo",
    ];

    static readonly string[] Virtual = ["Hyper-V", "VMware", "VirtualBox", "WSL", "Default Switch"];

    static bool Has(string text, string[] words) =>
        words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    internal static bool IsPrivate(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    internal static bool SameSubnet(IPAddress a, IPAddress mask, IPAddress b)
    {
        var ab = a.GetAddressBytes(); var mb = mask.GetAddressBytes(); var bb = b.GetAddressBytes();
        if (ab.Length != 4 || mb.Length != 4 || bb.Length != 4) return false;
        for (int i = 0; i < 4; i++)
            if ((ab[i] & mb[i]) != (bb[i] & mb[i])) return false;
        return true;
    }

    /// <summary>One adapter as the ranking sees it (tests build these by hand).</summary>
    internal sealed record Nic(string Name, string Description, IPAddress? Gateway, (IPAddress Addr, IPAddress Mask)[] Addresses);

    internal sealed record Candidate(IPAddress Addr, IPAddress Mask, int Rank, string Nic);

    /// <summary>
    /// Usable addresses, best first. Rank 0: the gateway is on the address's subnet
    /// (the real LAN); 1: nekodrop's own adapter; 2: another adapter with a gateway; 3: the rest.
    /// </summary>
    internal static List<Candidate> Rank(IEnumerable<Nic> nics)
    {
        var list = new List<Candidate>();
        foreach (var nic in nics)
        {
            var label = nic.Description + " " + nic.Name;
            bool own = nic.Name == "nekodrop";
            if (!own && Has(label, Overlay)) continue;
            bool hasGw = nic.Gateway is not null;
            if (!own && !hasGw && Has(label, Virtual)) continue;
            foreach (var (addr, mask) in nic.Addresses)
            {
                if (!IsPrivate(addr)) continue;
                bool gwOnLink = hasGw && SameSubnet(addr, mask, nic.Gateway!);
                int rank = gwOnLink ? 0 : own ? 1 : hasGw ? 2 : 3;
                list.Add(new Candidate(addr, mask, rank, nic.Name));
            }
        }
        return list.OrderBy(c => c.Rank).ToList();
    }

    /// <summary>The address on the phone's subnet when its address is known, otherwise the best ranked one.</summary>
    internal static string? Choose(IEnumerable<Nic> nics, string? peerHint)
    {
        var ranked = Rank(nics);
        if (peerHint is not null && IPAddress.TryParse(peerHint, out var peer) && peer.AddressFamily == AddressFamily.InterNetwork)
            foreach (var c in ranked)
                if (SameSubnet(c.Addr, c.Mask, peer)) return c.Addr.ToString();
        return ranked.FirstOrDefault()?.Addr.ToString();
    }

    static IEnumerable<Nic> Live()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                or NetworkInterfaceType.Ppp) continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); } catch (NetworkInformationException) { continue; }
            var gw = props.GatewayAddresses.Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            var addrs = props.UnicastAddresses
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(u => (u.Address, u.IPv4Mask)).ToArray();
            yield return new Nic(nic.Name, nic.Description, gw, addrs);
        }
    }

    internal static string? PickIpv4(string? peerHint) => Choose(Live(), peerHint);
}

internal static class LanAddressSelfTest
{
    static LanAddress.Nic N(string name, string desc, string? gw, params string[] cidr) =>
        new(name, desc, gw is null ? null : IPAddress.Parse(gw), cidr.Select(c =>
        {
            var p = c.Split('/');
            uint m = uint.MaxValue << (32 - int.Parse(p[1]));
            return (IPAddress.Parse(p[0]), new IPAddress([(byte)(m >> 24), (byte)(m >> 16), (byte)(m >> 8), (byte)m]));
        }).ToArray());

    static void Expect(string? got, string? want, string what)
    {
        if (got != want) throw new InvalidOperationException($"{what}: got {got ?? "null"}, want {want ?? "null"}");
        Console.WriteLine("PASS " + what);
    }

    internal static int Run()
    {
        // #407: real LAN on a Hyper-V external switch, ZeroTier with an off-subnet gateway.
        var hyperv = new[]
        {
            N("ZeroTier One [abc]", "ZeroTier Virtual Port", "10.147.0.1", "10.147.17.5/24"),
            N("vEthernet (External)", "Hyper-V Virtual Ethernet Adapter", "192.168.1.1", "192.168.1.10/24"),
            N("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter #2", null, "172.20.0.1/20"),
        };
        Expect(LanAddress.Choose(hyperv, null), "192.168.1.10", "Hyper-V external switch beats ZeroTier");
        Expect(LanAddress.Choose(hyperv, "172.20.3.4"), "192.168.1.10", "host-only WSL switch is never offered");

        // An overlay gateway outside its own subnet does not count as the real LAN.
        var offLink = new[]
        {
            N("Ethernet 3", "Some VPN adapter", "10.0.0.1", "10.8.0.2/24"),
            N("Wi-Fi", "Intel(R) Wi-Fi 6 AX201", "192.168.31.1", "192.168.31.20/24"),
        };
        Expect(LanAddress.Choose(offLink, null), "192.168.31.20", "gateway on the subnet ranks first");

        // nekodrop's own TAP adapter is kept despite its TAP-Windows description.
        var own = new[]
        {
            N("nekodrop", "TAP-Windows Adapter V9 #3", "192.168.0.1", "192.168.0.50/24"),
            N("Ethernet", "Realtek PCIe GbE Family Controller", null, "10.10.10.2/24"),
        };
        Expect(LanAddress.Choose(own, null), "192.168.0.50", "nekodrop TAP adapter is a candidate");

        // The phone's subnet wins when its address is known (hotspot without a gateway).
        var hotspot = new[]
        {
            N("Ethernet", "Realtek PCIe GbE Family Controller", "192.168.1.1", "192.168.1.10/24"),
            N("Wi-Fi", "Intel(R) Wi-Fi 6 AX201", null, "10.42.0.7/24"),
        };
        Expect(LanAddress.Choose(hotspot, "10.42.0.1"), "10.42.0.7", "address on the phone's subnet");
        Expect(LanAddress.Choose(hotspot, "8.8.8.8"), "192.168.1.10", "unknown peer subnet falls back to the LAN");

        Expect(LanAddress.Choose([N("Tailscale", "Tailscale Tunnel", "100.100.100.100", "100.64.0.3/10")], null), null,
            "no private LAN address at all");
        return 0;
    }
}
