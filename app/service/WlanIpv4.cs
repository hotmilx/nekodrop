// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Microsoft.Win32;

namespace NekoDrop.Service;

/// <summary>
/// A static IPv4 setup on Windows' Wi-Fi adapter (#225). Windows keeps it per
/// interface GUID, and when the vendor driver gets the card back the interface
/// can come back under a new GUID: the address, gateway and DNS set by hand
/// were gone and the adapter was on DHCP again. Before the card is taken, a
/// static address and/or static DNS servers are copied to
/// %ProgramData%\nekodrop\wlan-ipv4.json; once the interface is back and has
/// lost them, netsh sets them again. A setup back on DHCP clears the copy.
/// </summary>
static class WlanIpv4
{
    sealed record Setup(string[] Addresses, string[] Masks, string[] Gateways, string[] Dns);

    static string File => Path.Combine(ServiceConfig.Folder, "wlan-ipv4.json");

    internal static string KeyPath(Guid id) => $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{id:B}";

    internal static string[] Multi(RegistryKey key, string name) =>
        key.GetValue(name) switch
        {
            string[] many => [.. many.Where(Usable)],
            string one => [.. one.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Where(Usable)],
            _ => [],
        };

    internal static bool Usable(string value) =>
        IPAddress.TryParse(value, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        !ip.Equals(IPAddress.Any);

    /// <summary>The static parts of an interface's IPv4 setup: an empty address list means DHCP.</summary>
    internal static (bool Static, string[] Addresses, string[] Masks, string[] Gateways, string[] Dns) Read(RegistryKey key)
    {
        var dhcp = key.GetValue("EnableDHCP") is int d && d != 0;
        string[] addresses = dhcp ? [] : Multi(key, "IPAddress");
        string[] masks = dhcp ? [] : Multi(key, "SubnetMask");
        if (masks.Length < addresses.Length) addresses = addresses[..masks.Length];
        return (addresses.Length > 0, addresses, masks, dhcp ? [] : Multi(key, "DefaultGateway"), Multi(key, "NameServer"));
    }

    /// <summary>Copies a static setup of the Wi-Fi interface (call while the vendor driver has the card).</summary>
    public static void Save(Action<string> say, Guid interfaceId)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath(interfaceId));
            if (key is null) { say("Wi-Fi: no TCP/IP settings for Windows' Wi-Fi interface; static IPv4 not checked"); return; }
            var now = Read(key);
            // Windows can keep a manual address only in its persistent store, with
            // EnableDHCP 0 and no IPAddress value here (#225): take it from the live interface.
            if (!now.Static && key.GetValue("EnableDHCP") is int d && d == 0 && Live(interfaceId) is { } live)
                now = (true, live.Addresses, live.Masks, live.Gateways, now.Dns);
            if (!now.Static && now.Dns.Length == 0)
            {
                ServiceConfig.RejectReparsePoint(File);
                if (System.IO.File.Exists(File)) { System.IO.File.Delete(File); say("Wi-Fi: Windows' Wi-Fi is on DHCP now; no static IPv4 to keep"); }
                else say("Wi-Fi: Windows' Wi-Fi uses DHCP; no static IPv4 to keep");
                return;
            }
            var setup = new Setup(now.Addresses, now.Masks, now.Gateways, now.Dns);
            ServiceConfig.WriteSecureAtomic(File, JsonSerializer.SerializeToUtf8Bytes(setup));
            say($"Wi-Fi: keeping Windows' static IPv4 setup ({(now.Static ? $"{now.Addresses.Length} address(es)" : "DHCP address")}, {now.Dns.Length} DNS server(s))");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException)
        {
            say("Wi-Fi: could not keep the static IPv4 setup: " + e.Message);
        }
    }

    /// <summary>
    /// Sets the kept static setup again on the Wi-Fi interface when it came back
    /// without it. Waits up to <paramref name="wait"/> for the interface to appear.
    /// </summary>
    public static void Restore(Action<string> say, Guid interfaceId, TimeSpan wait, CancellationToken token = default)
    {
        Setup? setup;
        try
        {
            ServiceConfig.RejectReparsePoint(File);
            if (!System.IO.File.Exists(File)) return;
            setup = JsonSerializer.Deserialize<Setup>(System.IO.File.ReadAllText(File));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return; }
        if (setup is null) return;
        try
        {
            using (var key = Registry.LocalMachine.OpenSubKey(KeyPath(interfaceId)))
            {
                if (key is not null)
                {
                    var now = Read(key);
                    if (!now.Static && key.GetValue("EnableDHCP") is int d && d == 0 && Live(interfaceId) is { } live)
                        now = (true, live.Addresses, live.Masks, live.Gateways, now.Dns);
                    bool sameAddress = setup.Addresses.Length == 0 || now.Addresses.SequenceEqual(setup.Addresses);
                    bool sameDns = setup.Dns.Length == 0 || now.Dns.SequenceEqual(setup.Dns);
                    if (sameAddress && sameDns) return; /* kept by Windows (same GUID) */
                }
            }
            var deadline = DateTime.UtcNow + wait;
            NetworkInterface? nic;
            while ((nic = Find(interfaceId)) is null && DateTime.UtcNow < deadline && !token.IsCancellationRequested)
                token.WaitHandle.WaitOne(500);
            if (nic is null) { say("Wi-Fi: the Wi-Fi interface is not up; static IPv4 not set again"); return; }
            var name = nic.Name;
            say(Apply(say, name, setup) ? $"Wi-Fi: set Windows' static IPv4 setup again on \"{name}\"" : "Wi-Fi: setting the static IPv4 setup again failed in part");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or NetworkInformationException)
        {
            say("Wi-Fi: could not set the static IPv4 setup again: " + e.Message);
        }
    }

    static bool Apply(Action<string> say, string name, Setup setup)
    {
        bool ok = true;
        if (setup.Addresses.Length > 0)
        {
            string[] first = ["interface", "ipv4", "set", "address", $"name={name}", "source=static",
                              $"address={setup.Addresses[0]}", $"mask={setup.Masks[0]}"];
            if (setup.Gateways.Length > 0) first = [.. first, $"gateway={setup.Gateways[0]}"];
            ok &= Netsh(say, first);
            for (int i = 1; i < setup.Addresses.Length; i++)
                ok &= Netsh(say, ["interface", "ipv4", "add", "address", $"name={name}", $"address={setup.Addresses[i]}", $"mask={setup.Masks[i]}"]);
        }
        return ok & SetDns(say, name, setup.Dns);
    }

    internal static bool SetDns(Action<string> say, string name, string[] servers)
    {
        bool ok = true;
        for (int i = 0; i < servers.Length; i++)
            ok &= i == 0
                ? Netsh(say, ["interface", "ipv4", "set", "dnsservers", $"name={name}", "source=static", $"address={servers[0]}", "register=primary", "validate=no"])
                : Netsh(say, ["interface", "ipv4", "add", "dnsservers", $"name={name}", $"address={servers[i]}", $"index={i + 1}", "validate=no"]);
        return ok;
    }

    static string TapMarker => Path.Combine(ServiceConfig.Folder, "wlan-ipv4.tap");

    /// <summary>
    /// Concurrent mode: Wi-Fi goes out through the "nekodrop" adapter, so the
    /// static setup kept from Windows' Wi-Fi is set there too, before it joins
    /// (#225). Once Windows' Wi-Fi is back on DHCP, the adapter goes back to DHCP
    /// at its next join. The adapter otherwise stays as the user set it.
    /// </summary>
    public static void ApplyToStation(Action<string> say, Guid tapId)
    {
        try
        {
            var tap = Find(tapId);
            if (tap is null) return;
            Setup? setup = null;
            ServiceConfig.RejectReparsePoint(File);
            if (System.IO.File.Exists(File))
                setup = JsonSerializer.Deserialize<Setup>(System.IO.File.ReadAllText(File));
            // DNS servers that did not answer on this adapter (StationDns: a VPN's, copied
            // from Windows' Wi-Fi) are not set again at every join; StationDns tries them.
            if (setup is { Addresses.Length: 0, Dns.Length: > 0 } && setup.Dns.SequenceEqual(StationDns.Parked()))
                setup = setup with { Dns = [] };
            if (setup is not null)
            {
                using (var key = Registry.LocalMachine.OpenSubKey(KeyPath(tapId)))
                {
                    if (key is not null)
                    {
                        var now = Read(key);
                        if ((setup.Addresses.Length == 0 || now.Addresses.SequenceEqual(setup.Addresses)) &&
                            (setup.Dns.Length == 0 || now.Dns.SequenceEqual(setup.Dns)))
                        {
                            ServiceConfig.WriteSecureAtomic(TapMarker, System.Text.Encoding.UTF8.GetBytes(tapId.ToString()));
                            return;
                        }
                    }
                }
                var ok = Apply(say, tap.Name, setup);
                ServiceConfig.WriteSecureAtomic(TapMarker, System.Text.Encoding.UTF8.GetBytes(tapId.ToString()));
                say(ok ? $"Wi-Fi: \"{tap.Name}\" uses Windows' static IPv4 setup" : $"Wi-Fi: setting the static IPv4 setup on \"{tap.Name}\" failed in part");
            }
            else if (System.IO.File.Exists(TapMarker))
            {
                // Set static by nekodrop earlier, and Windows' Wi-Fi is on DHCP now.
                ServiceConfig.RejectReparsePoint(TapMarker);
                var ok = Netsh(say, ["interface", "ipv4", "set", "address", $"name={tap.Name}", "source=dhcp"]) &
                         Netsh(say, ["interface", "ipv4", "set", "dnsservers", $"name={tap.Name}", "source=dhcp"]);
                System.IO.File.Delete(TapMarker);
                StationDns.Forget();
                say(ok ? $"Wi-Fi: \"{tap.Name}\" is back on DHCP, as Windows' Wi-Fi is" : $"Wi-Fi: putting \"{tap.Name}\" back on DHCP failed in part");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException or NetworkInformationException)
        {
            say("Wi-Fi: could not set the station adapter's IPv4 setup: " + e.Message);
        }
    }

    /// <summary>Checks Read on a scratch key under HKCU: DHCP, static, static DNS only, junk values.</summary>
    internal static IEnumerable<string> SelfTest()
    {
        const string path = @"Software\nekodrop-selftest\wlan-ipv4";
        var failures = new List<string>();
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("EnableDHCP", 1, RegistryValueKind.DWord);
            key.SetValue("IPAddress", new[] { "0.0.0.0" }, RegistryValueKind.MultiString);
            key.SetValue("NameServer", "", RegistryValueKind.String);
            var r = Read(key);
            if (r.Static || r.Dns.Length != 0) failures.Add("ipv4: DHCP read as static");

            key.SetValue("EnableDHCP", 0, RegistryValueKind.DWord);
            key.SetValue("IPAddress", new[] { "192.168.1.50", "192.168.1.51" }, RegistryValueKind.MultiString);
            key.SetValue("SubnetMask", new[] { "255.255.255.0", "255.255.255.0" }, RegistryValueKind.MultiString);
            key.SetValue("DefaultGateway", new[] { "192.168.1.1" }, RegistryValueKind.MultiString);
            key.SetValue("NameServer", "223.5.5.5,8.8.8.8", RegistryValueKind.String);
            r = Read(key);
            if (!r.Static || r.Addresses.Length != 2 || r.Gateways.Length != 1 || r.Dns.Length != 2 || r.Dns[1] != "8.8.8.8")
                failures.Add("ipv4: static setup not read whole");

            key.SetValue("EnableDHCP", 1, RegistryValueKind.DWord);
            key.SetValue("NameServer", "1.1.1.1 not-an-ip", RegistryValueKind.String);
            r = Read(key);
            if (r.Static || r.Addresses.Length != 0 || r.Dns.Length != 1 || r.Dns[0] != "1.1.1.1")
                failures.Add("ipv4: DHCP address with static DNS not read");
            if (Mask(24) != "255.255.255.0" || Mask(32) != "255.255.255.255" || Mask(20) != "255.255.240.0" || Mask(0) != "0.0.0.0")
                failures.Add("ipv4: prefix length to mask wrong");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            failures.Add("ipv4: scratch registry key unusable: " + e.Message);
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\nekodrop-selftest", false); } catch (Exception) { }
        }
        return failures;
    }

    /// <summary>The manual IPv4 addresses the interface has now (null when none or on DHCP).</summary>
    static (string[] Addresses, string[] Masks, string[] Gateways)? Live(Guid id)
    {
        try
        {
            var props = Find(id)?.GetIPProperties();
            if (props is null || props.GetIPv4Properties() is not { IsDhcpEnabled: false }) return null;
            var unicast = props.UnicastAddresses
                .Where(u => u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                            !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal) && u.PrefixLength is > 0 and <= 32)
                .ToArray();
            if (unicast.Length == 0) return null;
            string[] gateways = [.. props.GatewayAddresses.Select(g => g.Address)
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.Equals(IPAddress.Any))
                .Select(a => a.ToString())];
            return ([.. unicast.Select(u => u.Address.ToString())], [.. unicast.Select(u => Mask(u.PrefixLength))], gateways);
        }
        catch (NetworkInformationException) { return null; }
    }

    internal static string Mask(int prefix) =>
        new IPAddress(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(prefix == 0 ? 0 : unchecked((int)(uint.MaxValue << (32 - prefix)))))).ToString();

    static NetworkInterface? Find(Guid id)
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                Guid.TryParse(n.Id, out var g) && g == id);
        }
        catch (NetworkInformationException) { return null; }
    }

    internal static bool Netsh(Action<string> say, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch (Exception) { } return false; }
            if (p.ExitCode == 0) return true;
            say($"Wi-Fi: netsh {args[2]} {args[3]} exited {p.ExitCode}: {(output.Result + errors.Result).Trim()}");
            return false;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
