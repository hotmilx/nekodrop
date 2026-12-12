// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using Makaretu.Dns;

namespace NekoDrop;

/// <summary>Discovers Xiaomi HyperConnect endpoints through the Lyra mDNS service.</summary>
internal static class XiaomiLyraDiscovery
{
    const string ServiceName = "_lyra-mdns._udp.local.";
    const string GenericServiceName = "_mi-connect._udp.local.";

    internal static async Task<IReadOnlyList<XiaomiLyraEndpoint>> DiscoverAsync(
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var candidates = LocalCandidates();
        if (candidates.Count == 0) return [];

        var found = new Dictionary<string, MutableEndpoint>(StringComparer.OrdinalIgnoreCase);
        var gate = new object();
        // NetworkInterface instances are not a stable cross-enumeration key on
        // Windows; select the same adapters by their persistent Id instead.
        var interfaceIds = candidates.Select(candidate => candidate.Interface.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var mdns = new MulticastService(
            nics => nics.Where(nic => interfaceIds.Contains(nic.Id)))
        {
            UseIpv6 = false,
            IgnoreDuplicateMessages = false,
        };
        mdns.AnswerReceived += (_, args) =>
        {
            try
            {
                lock (gate) Merge(mdns, args.Message, candidates, found);
            }
            catch (Exception) { }
        };
        mdns.Start();
        var deadline = DateTimeOffset.UtcNow + timeout;
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                mdns.SendQuery(new DomainName(ServiceName), DnsClass.IN, DnsType.PTR);
                mdns.SendQuery(
                    new DomainName(GenericServiceName), DnsClass.IN, DnsType.PTR);

                // Ask for unicast replies as well. Some HyperOS versions answer
                // the standard multicast query but Windows does not deliver the
                // multicast response to every bound socket consistently.
                var unicast = new Message();
                unicast.Questions.Add(new Question
                {
                    Name = new DomainName(ServiceName),
                    Type = DnsType.PTR,
                    Class = (DnsClass)0x8001,
                });
                unicast.Questions.Add(new Question
                {
                    Name = new DomainName(GenericServiceName),
                    Type = DnsType.PTR,
                    Class = (DnsClass)0x8001,
                });
                mdns.SendQuery(unicast);
                var remaining = deadline - DateTimeOffset.UtcNow;
                await Task.Delay(QueryDelay(remaining), cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        finally { mdns.Stop(); }

        lock (gate)
        {
            return found.Values
                .Where(item => item.Port != 0 && item.Address is not null && item.AppData is not null)
                .Select(item => item.Build())
                .DistinctBy(item => $"{item.Ip}:{item.Port}")
                .ToArray();
        }
    }

    internal static TimeSpan QueryDelay(TimeSpan remaining) =>
        remaining <= TimeSpan.Zero ? TimeSpan.Zero
        : remaining < TimeSpan.FromMilliseconds(750) ? remaining
        : TimeSpan.FromMilliseconds(750);

    internal static XiaomiLyraAppData? ParseAppData(ReadOnlySpan<byte> encoded)
    {
        byte[] data;
        try { data = Convert.FromBase64String(Encoding.ASCII.GetString(encoded).Trim()); }
        catch (FormatException) { return null; }
        if (data.Length < 7) return null;

        // Current Lyra advertisements use a fixed nine-byte envelope followed
        // by (type, length, value) fields. Older builds used a compact flag
        // header; keep that decoder as a fallback for older HyperOS versions.
        var offset = data.Length >= 9 && data[1] == 0x41 ? 9 : 7;
        if (offset == 7)
        {
            int flags = data[0] << 8 | data[1];
            foreach (var (bit, width) in new[] { (0, 2), (1, 2), (2, 3) })
                if ((flags & 1 << bit) != 0) offset += width;
        }

        string name = "";
        int port = 0;
        while (offset + 2 <= data.Length)
        {
            int kind = data[offset++];
            int length = data[offset++];
            if (offset + length > data.Length) return null;
            var value = data.AsSpan(offset, length);
            if (kind == 2) name = Encoding.UTF8.GetString(value);
            if (kind == 10 && length >= 3 && (value[0] & 1) != 0)
                port = value[1] << 8 | value[2];
            offset += length;
        }
        return port is > 0 and <= ushort.MaxValue
            ? new XiaomiLyraAppData(name, port, data[2])
            : null;
    }

    internal static IPAddress? FindLocalIp(string remoteAddress)
    {
        if (!IPAddress.TryParse(remoteAddress, out var remote) ||
            remote.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return null;
        var peer = remote.GetAddressBytes();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                IsVirtual(nic))
                continue;
            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily !=
                    System.Net.Sockets.AddressFamily.InterNetwork ||
                    address.IPv4Mask is null)
                    continue;
                var local = address.Address.GetAddressBytes();
                var mask = address.IPv4Mask.GetAddressBytes();
                if (local.Length != 4 || mask.Length != 4) continue;
                var same = true;
                for (var i = 0; i < 4; i++)
                {
                    if ((local[i] & mask[i]) != (peer[i] & mask[i]))
                    {
                        same = false;
                        break;
                    }
                }
                if (same) return address.Address;
            }
        }
        return null;
    }

    static void Merge(
        MulticastService mdns, Message message,
        IReadOnlyList<LocalCandidate> candidates, Dictionary<string, MutableEndpoint> found)
    {
        var records = message.Answers
            .Concat(message.AdditionalRecords)
            .Concat(message.AuthorityRecords)
            .ToArray();

        foreach (var ptr in records.OfType<PTRRecord>())
        {
            var instance = ptr.DomainName.ToString();
            if (!found.ContainsKey(instance)) found[instance] = new MutableEndpoint(instance);
        }

        foreach (var srv in records.OfType<SRVRecord>())
        {
            var instance = srv.Name.ToString();
            var item = Get(found, instance);
            item.Port = srv.Port;
            item.Target = srv.Target.ToString();
        }

        foreach (var txt in records.OfType<TXTRecord>())
        {
            var instance = txt.Name.ToString();
            var item = Get(found, instance);
            // HyperOS may split AppData across several TXT strings. Other TXT
            // keys (MediumType, DebugInfo and so on) must not be appended to the
            // Base64 payload.
            var appData = JoinedAppData(txt.Strings);
            if (appData.Length > 0 && ParseAppData(Encoding.ASCII.GetBytes(appData)) is { } parsed)
                item.AppData = parsed;
        }

        var addresses = records.OfType<ARecord>()
            .GroupBy(record => record.Name.ToString(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Address, StringComparer.OrdinalIgnoreCase);
        foreach (var item in found.Values)
        {
            if (item.Target is not null && addresses.TryGetValue(item.Target, out var address))
                item.Address = address;
        }
    }

    static MutableEndpoint Get(Dictionary<string, MutableEndpoint> found, string instance)
    {
        if (!found.TryGetValue(instance, out var item))
            found[instance] = item = new MutableEndpoint(instance);
        return item;
    }

    internal static string JoinedAppData(IEnumerable<string> strings) =>
        string.Concat(strings
            .Where(text => text.StartsWith(
                "AppData=", StringComparison.OrdinalIgnoreCase))
            .Select(text => text[8..]));

    static List<LocalCandidate> LocalCandidates()
    {
        var rows = new List<LocalCandidate>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                IsVirtual(nic))
                continue;
            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                    continue;
                var ip = address.Address.ToString();
                if (IsPrivate(address.Address))
                    rows.Add(new LocalCandidate(nic, ip));
            }
        }
        return rows;
    }

    static bool IsVirtual(NetworkInterface nic) => IsVirtual(nic.Name, nic.Description);

    internal static bool IsVirtual(string name, string description)
    {
        // nekodrop's own TAP adapter is the PC's Wi-Fi in Concurrent mode (#357).
        if (string.Equals(name, "nekodrop", StringComparison.OrdinalIgnoreCase)) return false;
        var text = name + " " + description;
        return new[]
        {
            "vEthernet", "Hyper-V", "WSL", "VirtualBox", "VMware", "ZeroTier",
            "OpenVPN", "WireGuard", "Tailscale", "TAP-Windows", "Virtual",
        }.Any(token => text.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 &&
            (b[0] == 10 ||
             b[0] == 172 && b[1] is >= 16 and <= 31 ||
             b[0] == 192 && b[1] == 168);
    }

    sealed class MutableEndpoint(string instance)
    {
        public int Port { get; set; }
        public string? Target { get; set; }
        public IPAddress? Address { get; set; }
        public XiaomiLyraAppData? AppData { get; set; }
        public XiaomiLyraEndpoint Build() =>
            new(Address!.ToString(), AppData!.Port, AppData.Name, AppData.DeviceType, instance);
    }

    readonly record struct LocalCandidate(NetworkInterface Interface, string Address);
}

internal sealed record XiaomiLyraAppData(string Name, int Port, byte DeviceType);
internal sealed record XiaomiLyraEndpoint(
    string Ip, int Port, string Name, byte DeviceType, string Instance);
