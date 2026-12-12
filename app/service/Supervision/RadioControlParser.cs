// SPDX-License-Identifier: GPL-2.0-only
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NekoDrop.Service;

/// <summary>Structured control event decoded from a radio daemon line (NPP-Radio v1 JSON-Lines or legacy text).</summary>
internal abstract record RadioControlEvent;
internal sealed record RadioReadyEvent(int? Channel, string? FactoryMac) : RadioControlEvent;
internal sealed record RadioClientEvent(bool Attached, bool? Shm) : RadioControlEvent;
internal sealed record RadioStatsEvent(long? RxFrames, long? RxAwdl, long? RxToUs, long? TxSubmitted, long? TxDone, long? TxFailed) : RadioControlEvent;
internal sealed record RadioPeerEvent(int? Channel, string? Country, int[]? Sequence, string Source) : RadioControlEvent;
internal sealed record RadioChannelStateEvent(int? Channel, bool Active) : RadioControlEvent;
internal sealed record RadioWifiEvent(string State, string? UnsupportedReason) : RadioControlEvent;
internal sealed record RadioWifiYieldEvent(bool On) : RadioControlEvent;
internal sealed record RadioBssEvent(string Bssid, int Channel, int Dbm, string Security, string Ssid) : RadioControlEvent;
internal sealed record RadioScanEvent(string State, int? Count, string? Reason, long? Frames) : RadioControlEvent;
internal sealed record RadioFaultEvent(string Kind, string Detail) : RadioControlEvent;
internal sealed record RadioFactoryMacEvent(string Mac) : RadioControlEvent;

/// <summary>
/// Parses radio daemon output lines into strongly typed <see cref="RadioControlEvent"/>s.
/// Supports both NPP-Radio v1 JSON-Lines and legacy plain-text output from built-in radios.
/// </summary>
internal static class RadioControlParser
{
    static readonly Regex TxStatsLine =
        new(@"^tx: (\d+) submitted, (\d+) done, (\d+) failed", RegexOptions.CultureInvariant);

    public static string NormalizeRadioLine(string line)
    {
        var at = line.IndexOf("radio: ", StringComparison.Ordinal);
        var text = at >= 0 ? line[(at + 7)..] : line;
        if (text.StartsWith("[+", StringComparison.Ordinal) &&
            text.IndexOf("] ", StringComparison.Ordinal) is > 0 and var close)
            text = text[(close + 2)..];
        return text;
    }

    public static bool? ParseClientAttachment(string text)
    {
        if (text is "client gone" or "awdld client disconnected") return false;
        if (text is "client connected" or "awdld client connected" ||
            text.StartsWith("client connected (", StringComparison.Ordinal))
            return true;
        return null;
    }

    public static long? ParseAwdlCount(string text)
    {
        if (!text.StartsWith("rx: ", StringComparison.Ordinal)) return null;
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 1; i < parts.Length; i++)
        {
            if (string.Equals(parts[i].TrimEnd(',', ';'), "AWDL", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(parts[i - 1].TrimEnd(',', ';'), out var count))
                return count;
        }
        return null;
    }

    /// <summary>
    /// Decodes a single raw radio stderr/stdout line into zero or more structured events.
    /// </summary>
    public static List<RadioControlEvent> ParseLine(string rawLine)
    {
        var events = new List<RadioControlEvent>(2);
        var text = NormalizeRadioLine(rawLine).Trim();
        if (text.Length == 0) return events;

        // Fast path: NPP-Radio v1 JSON-Lines object (starts with '{').
        if (text[0] == '{' && TryParseJsonEvent(text, events))
            return events;

        ParseLegacyLine(text, events);
        return events;
    }

    static bool TryParseJsonEvent(string text, List<RadioControlEvent> events)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return false; }
        if (o is null) return false;
        var kind = (string?)o["event"];
        if (string.IsNullOrEmpty(kind)) return false;

        static int? IntOpt(JsonObject obj, string k) =>
            obj[k] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
        static long? LongOpt(JsonObject obj, string k) =>
            obj[k] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
        static bool? BoolOpt(JsonObject obj, string k) =>
            obj[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

        switch (kind)
        {
            case "ready":
                var mac = NormalizeHexMac((string?)o["mac"]);
                events.Add(new RadioReadyEvent(IntOpt(o, "channel"), mac));
                if (mac is not null) events.Add(new RadioFactoryMacEvent(mac));
                return true;
            case "client":
                if (BoolOpt(o, "attached") is { } attached)
                {
                    bool? shm = BoolOpt(o, "shm");
                    if (shm is null && IntOpt(o, "shm") is { } shmInt) shm = shmInt != 0;
                    events.Add(new RadioClientEvent(attached, shm));
                }
                return true;
            case "stats":
                events.Add(new RadioStatsEvent(
                    LongOpt(o, "rx"), LongOpt(o, "awdl"), LongOpt(o, "to_us"),
                    LongOpt(o, "tx_submitted"), LongOpt(o, "tx_done"), LongOpt(o, "tx_failed")));
                return true;
            case "peer":
                int[]? seq = null;
                if (o["sequence"] is JsonArray arr)
                {
                    var list = new List<int>(arr.Count);
                    foreach (var n in arr)
                        if (n is JsonValue nv && nv.TryGetValue<int>(out var ch)) list.Add(ch);
                    if (list.Count > 0) seq = [.. list];
                }
                var country = (string?)o["country"];
                events.Add(new RadioPeerEvent(IntOpt(o, "channel"), country, seq, "peer"));
                return true;
            case "channel":
                var state = ((string?)o["state"] ?? "").ToLowerInvariant();
                if (state is "active" or "passive")
                    events.Add(new RadioChannelStateEvent(IntOpt(o, "channel"), state == "active"));
                return true;
            case "wifi":
                var wifiState = (string?)o["state"] ?? "";
                var reason = (string?)o["reason"];
                if (wifiState == "unsupported" && !string.IsNullOrEmpty(reason))
                    events.Add(new RadioWifiEvent("unsupported", reason));
                else if (wifiState.Length > 0)
                    events.Add(new RadioWifiEvent(wifiState, reason));
                return true;
            case "wifi_yield":
                if (BoolOpt(o, "on") is { } yieldOn)
                    events.Add(new RadioWifiYieldEvent(yieldOn));
                return true;
            case "bss":
            {
                var bssid = (string?)o["bssid"] ?? "";
                var bch = IntOpt(o, "channel");
                var dbm = IntOpt(o, "dbm");
                var sec = (string?)o["security"] ?? "";
                string? ssid = (string?)o["ssid"];
                if (ssid is null && (string?)o["ssid_hex"] is { Length: > 0 } hex)
                {
                    try { ssid = Encoding.UTF8.GetString(Convert.FromHexString(hex)); }
                    catch (FormatException) { ssid = null; }
                }
                if (bssid.Length > 0 && bch.HasValue && dbm.HasValue && ssid is not null)
                    events.Add(new RadioBssEvent(bssid, bch.Value, dbm.Value, sec, ssid));
                return true;
            }
            case "scan":
                var scanState = ((string?)o["state"] ?? "").ToLowerInvariant();
                if (scanState.Length > 0 || LongOpt(o, "frames").HasValue)
                    events.Add(new RadioScanEvent(scanState, IntOpt(o, "count"), (string?)o["reason"], LongOpt(o, "frames")));
                return true;
            case "fault":
                var faultKind = ((string?)o["kind"] ?? "").ToLowerInvariant();
                var detail = (string?)o["detail"] ?? "";
                if (faultKind.Length > 0)
                    events.Add(new RadioFaultEvent(faultKind, detail));
                return true;
            case "mac":
                if (NormalizeHexMac((string?)o["mac"]) is { } m)
                    events.Add(new RadioFactoryMacEvent(m));
                return true;
            default:
                return true; // Valid JSON event, unknown kind: safely ignore.
        }
    }

    static string? NormalizeHexMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var clean = mac.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Trim();
        return clean.Length == 12 && clean.All(Uri.IsHexDigit) ? clean.ToUpperInvariant() : null;
    }

    static void ParseLegacyLine(string text, List<RadioControlEvent> events)
    {
        if (Supervisor.OffBus(text))
            events.Add(new RadioFaultEvent("off_bus", text));

        if (TxStatsLine.Match(text) is { Success: true } tx &&
            long.TryParse(tx.Groups[1].Value, out var submitted) &&
            long.TryParse(tx.Groups[2].Value, out var done) &&
            long.TryParse(tx.Groups[3].Value, out var failed))
        {
            events.Add(new RadioStatsEvent(null, null, null, submitted, done, failed));
        }

        if (TapMac.Mt7925FirmwareMac(text) is { } factoryMac)
            events.Add(new RadioFactoryMacEvent(factoryMac));

        if (ParseClientAttachment(text) is { } attached)
        {
            bool? shm = text.Contains("shm=1", StringComparison.Ordinal) ? true
                      : text.Contains("shm=0", StringComparison.Ordinal) ? false : null;
            events.Add(new RadioClientEvent(attached, shm));
            return;
        }
        if (text.StartsWith("ready on channel", StringComparison.Ordinal))
        {
            int? ch = null;
            var rest = text[16..].TrimStart().Split([' ', ',', ';'], 2);
            if (rest.Length > 0 && int.TryParse(rest[0], out var parsedCh)) ch = parsedCh;
            events.Add(new RadioReadyEvent(ch, null));
            return;
        }
        if (text.StartsWith("bring-up failed: ", StringComparison.Ordinal))
        {
            events.Add(new RadioFaultEvent("bringup_failed", text[17..]));
            return;
        }
        if (text.StartsWith("firmware/DMA error:", StringComparison.Ordinal))
        {
            events.Add(new RadioFaultEvent("early_firmware", text));
            return;
        }
        if (text.StartsWith("rx: ", StringComparison.Ordinal))
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var i = Array.IndexOf(parts, "addressed");
            long? toUs = i > 0 && long.TryParse(parts[i - 1].TrimEnd(','), out var parsedToUs) ? parsedToUs : null;
            var awdlCount = ParseAwdlCount(text);
            var heard = RxDeafDetector.Frames(text, "rx: ");
            if (heard.HasValue || awdlCount.HasValue || toUs.HasValue)
                events.Add(new RadioStatsEvent(heard, awdlCount, toUs, null, null, null));
            return;
        }
        if (RxDeafDetector.Frames(text, "scan: ") is { } scanned)
        {
            events.Add(new RadioScanEvent("frames", null, null, scanned));
            return;
        }
        if (text.Contains("transmitting allowed here", StringComparison.Ordinal))
        {
            events.Add(new RadioChannelStateEvent(null, Active: true));
            return;
        }
        if (text.StartsWith("event: ", StringComparison.Ordinal))
        {
            var e = text[7..].Split(' ', 2);
            var name = e[0];
            var value = e.Length > 1 ? e[1] : "";
            switch (name)
            {
                case "peer-country":
                case "country":
                    if (value.Length == 2) events.Add(new RadioPeerEvent(null, value, null, name));
                    break;
                case "peer-sequence":
                    if (value.Split(' ', 2) is [_, var seqStr])
                    {
                        var seq = seqStr.Split(',')
                            .Select(s => int.TryParse(s.Trim(), out var c) ? c : 0)
                            .Where(c => c > 0)
                            .ToArray();
                        if (seq.Length > 0) events.Add(new RadioPeerEvent(null, null, seq, name));
                    }
                    break;
                case "peer-channel":
                    if (int.TryParse(value, out var pch))
                        events.Add(new RadioPeerEvent(pch, null, null, name));
                    break;
                case "channel":
                    if (value.EndsWith("active", StringComparison.Ordinal))
                        events.Add(new RadioChannelStateEvent(null, Active: true));
                    else if (value.EndsWith("passive", StringComparison.Ordinal))
                        events.Add(new RadioChannelStateEvent(null, Active: false));
                    break;
                case "wifi-unsupported":
                    events.Add(new RadioWifiEvent("unsupported", value));
                    break;
                case "wifi-yield":
                    events.Add(new RadioWifiYieldEvent(value == "on"));
                    break;
                case "wifi":
                    events.Add(new RadioWifiEvent(value, null));
                    break;
                case "bss":
                {
                    var f = value.Split(' ');
                    if (f.Length == 5 && int.TryParse(f[1], out var bch) && int.TryParse(f[2], out var dbm))
                    {
                        try
                        {
                            var ssid = Encoding.UTF8.GetString(Convert.FromHexString(f[4]));
                            events.Add(new RadioBssEvent(f[0], bch, dbm, f[3], ssid));
                        }
                        catch (FormatException) { }
                    }
                    break;
                }
                case "scan-done":
                    events.Add(new RadioScanEvent("done", int.TryParse(value, out var cnt) ? cnt : null, null, null));
                    break;
                case "scan-interrupted":
                    events.Add(new RadioScanEvent("interrupted", null, value, null));
                    break;
            }
        }
    }
}
