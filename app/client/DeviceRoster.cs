// SPDX-License-Identifier: GPL-2.0-only
using System.Net;

namespace NekoDrop;

/// <summary>
/// Puts a transfer request on the radar row of the device that sent it.
/// Identity is the engine's peer id, or the sender's address for AirDrop; the
/// display name is never used to merge when that identity is known, so two
/// devices that both call themselves "iPhone" stay apart. Without an identity
/// a name is only a hint, and only when it names exactly one device.
/// </summary>
internal static class DeviceRoster
{
    /// <summary>The protocol a request id belongs to.</summary>
    public static string ProtocolOf(string id) =>
        MtaEngine.IsMtaRequest(id) ? "mta2"
        : LocalSendEngine.IsRequest(id) ? LocalSendEngine.ProtocolName
        : QuickShareEngine.IsRequest(id) ? QuickShareEngine.Protocol
        : HuaweiShareEngine.IsRequest(id) ? HuaweiShareEngine.Protocol
        : XiaomiShareEngine.IsRequest(id) ||
          XiaomiLyraShareEngine.IsRequest(id) ? XiaomiShareEngine.Protocol
        : PluginHost.ProtocolOfRequest(id) ?? "airdrop";

    /// <summary>
    /// Attaches <paramref name="request"/> to its sender's row, or to a
    /// placeholder while that device has not been discovered. The request is
    /// first detached from any row it was on, so attaching again cannot
    /// duplicate it.
    /// </summary>
    public static void Attach(IList<Device> devices, Request request)
    {
        var protocol = ProtocolOf(request.Id);
        foreach (var old in devices.Where(d => ReferenceEquals(d.Ask, request)).ToList())
        {
            old.Ask = null;
            old.ConfirmCancel = false;
            if (old.ForAsk) devices.Remove(old);
        }

        var target = Find(devices, protocol, request);
        if (target is null)
        {
            target = new Device
            {
                Id = "ask:" + request.Id,
                Name = request.Sender,
                Model = request.Model,
                Protocol = protocol,
                Address = request.PeerAddress ?? "",
                ForAsk = true,
            };
            devices.Add(target);
        }
        target.Ask = request;
    }

    /// <summary>
    /// A discovered peer arrived: take over the request that was waiting for
    /// it. Returns the row that now holds the request, or null if the peer had
    /// no placeholder of its own (the usual case).
    /// </summary>
    public static Device? Adopt(IList<Device> devices, Device peer)
    {
        if (peer.ForAsk || peer.Ask is not null) return null;
        var claims = devices.Where(d => d != peer && d.ForAsk && d.Ask is not null &&
                                        SameProtocol(d.Protocol, peer.Protocol) && Belongs(peer, d.Ask)).ToList();
        if (claims.Count != 1) return null;
        var placeholder = claims[0];
        var request = placeholder.Ask!;
        // An engine without addresses leaves only names. If another listed
        // device shares that name, claiming could put the request on the wrong
        // one, so leave the placeholder instead of merging.
        if (request.PeerId is null && request.PeerAddress is null &&
            devices.Any(d => d != peer && !d.ForAsk && SameProtocol(d.Protocol, peer.Protocol) &&
                             string.Equals(d.Name, peer.Name, StringComparison.OrdinalIgnoreCase)))
            return null;
        placeholder.Ask = null;
        peer.Ask = request;
        devices.Remove(placeholder);
        return peer;
    }

    /// <summary>True when <paramref name="id"/> names this device, for a peer event.</summary>
    public static bool SamePeer(Device d, string id) =>
        string.Equals(d.Id, id, StringComparison.Ordinal) ||
        (d.Protocol == "airdrop" && !string.IsNullOrEmpty(id) &&
         (SameAddress(d.Id, id) || SameAddress(d.Address, id)));

    static bool SameProtocol(string a, string b)
    {
        static string Family(string p) => p == XiaomiLyraShareEngine.ProtocolName ? XiaomiShareEngine.Protocol : p;
        return string.Equals(Family(a), Family(b), StringComparison.Ordinal);
    }

    static Device? Find(IList<Device> devices, string protocol, Request request)
    {
        var known = devices.Where(d => !d.ForAsk && SameProtocol(d.Protocol, protocol) && d.Ask is null);
        if (request.PeerAddress is { Length: > 0 } address)
            return known.FirstOrDefault(d => SameAddress(d.Address, address) ||
                                             protocol == "airdrop" && SameAddress(d.Id, address));
        if (request.PeerId is { Length: > 0 } peer)
            return known.FirstOrDefault(d => SamePeer(d, peer));
        // An engine that reports no address gives only a name to go on. With
        // two devices of that name either choice could be wrong, so leave the
        // request on a placeholder for the peer event to claim.
        var named = known.Where(d => string.Equals(d.Name, request.Sender, StringComparison.OrdinalIgnoreCase))
                         .Take(2).ToList();
        return named.Count == 1 ? named[0] : null;
    }

    static bool Belongs(Device peer, Request request)
    {
        if (request.PeerAddress is { Length: > 0 } address)
            return peer.Address.Length > 0 && SameAddress(peer.Address, address) ||
                   peer.Protocol == "airdrop" && SameAddress(peer.Id, address);
        if (request.PeerId is { Length: > 0 } id) return SamePeer(peer, id);
        return string.Equals(peer.Name, request.Sender, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compares addresses regardless of scope id or IPv6 spelling.</summary>
    public static bool SameAddress(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        return string.Equals(Canonical(a), Canonical(b), StringComparison.Ordinal);
    }

    static string Canonical(string address)
    {
        var text = address.Split('%')[0].Trim();
        return IPAddress.TryParse(text, out var parsed) ? parsed.ToString() : text.ToLowerInvariant();
    }
}
