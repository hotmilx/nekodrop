// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{

    void Say(string line)
    {
        Log?.Invoke(line);
        ServiceLogger.Enqueue(line);
    }

    static void FlushLogs() => ServiceLogger.Flush();

    /// <summary>
    /// The first lines of every service start: which build, on which Windows,
    /// in which mode, with which card and driver, so a log says what it came
    /// from without asking the reporter.
    /// </summary>
    void SayHeader()
    {
        var asm = typeof(Supervisor).Assembly;
        var version = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
            ?? asm.GetName().Version?.ToString() ?? "?";
        string windows = "?";
        try
        {
            using var cv = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var build = cv?.GetValue("CurrentBuild") as string ?? "";
            var name = cv?.GetValue("ProductName") as string ?? "Windows";
            // ProductName still says "Windows 10" on Windows 11.
            if (int.TryParse(build, out var b) && b >= 22000) name = name.Replace("Windows 10", "Windows 11");
            windows = $"{name} {cv?.GetValue("DisplayVersion")} (build {build}.{cv?.GetValue("UBR")}, {cv?.GetValue("EditionID")})";
        }
        catch (Exception) { }
        Say($"===== nekodrop service {version}; {windows}; mode {_cfg.Mode}, country \"{_cfg.Country}\" =====");
        RadioPluginHost.Reload(_root, _cfg.AllowUnsignedLocalRadioPlugins, Say);
        try
        {
            Card.Manual = (_cfg.ManualCard, _cfg.ManualModel);
            var card = Card.Find();
            if (card is null) Say("card: no supported Wi-Fi card present" +
                                  (_cfg.ManualCard != "" ? $" (chosen in settings: {_cfg.ManualCard} as {_cfg.ManualModel}, not found)" : ""));
            else
            {
                var p = card.Profile;
                _profile = p;
                _caps = p.Capabilities;
                _cardLabel = $"{p.VendorName} {p.FamilyName}";
                // Same line as before the catalog for Intel cards ("Intel INF on record").
                Say($"card: {card.InstanceId}; driver service {card.Service}, INF {Path.GetFileName(card.InfPath)} ({card.Provider}), problem {card.Problem}" +
                    $"; {p.VendorName} INF on record {Path.GetFileName(_cfg.VendorInf)}");
                var c = p.Capabilities;
                var radioDesc = p.PluginModule is { } pm ? $"plugin:{pm.PluginId}" : $"{p.Chip} ({RadioBackends.VendorOf(p.Chip)} backend)";
                Say($"card profile: {p.VendorName} {p.FamilyName} ({p.VendorId}:{p.DeviceId}), radio {radioDesc}, " +
                    $"concurrent {c.SupportsConcurrentWifi}, fast send {c.SupportsFastSend}, A-MPDU {c.SupportsAggregate}, " +
                    $"register BAR >= 0x{c.MinBarBytes:x}");
                if (EffectiveMode() != _cfg.Mode)
                    Say($"mode: {p.VendorName} {p.FamilyName} cannot keep Wi-Fi beside AirDrop; runs {EffectiveMode()} instead of {_cfg.Mode}");
            }
        }
        catch (Exception e) { Say("card: " + e.Message); }
    }

    // The Windows AirDrop receiver uses an IPv6-only socket and tries each of the
    // firewall's 27 candidate ports on a bind error (patch-engine.py, #170).
    static string? AirDropPortWarning(string ipv6Exclusions)
    {
        int[] ports = [.. Enumerable.Range(8771, 9), .. Enumerable.Range(18771, 9), .. Enumerable.Range(28771, 9)];
        var listed = new HashSet<int>();
        foreach (string line in ipv6Exclusions.Split('\n'))
        {
            var match = System.Text.RegularExpressions.Regex.Match(line, @"^\s*([0-9]{1,5})\s+([0-9]{1,5})\s*\*?\s*$");
            if (!match.Success) continue;
            int first = int.Parse(match.Groups[1].Value), last = int.Parse(match.Groups[2].Value);
            foreach (int port in ports)
                if (port >= first && port <= last) listed.Add(port);
        }
        if (listed.Count == 0) return null;
        return $"Windows IPv6 TCP exclusions cover {listed.Count} of {ports.Length} AirDrop receiver ports, including {listed.Min()}. " +
            (listed.Count == ports.Length
                ? "If receiving fails, check engine.log for a bind error (WinError 10013)."
                : "The engine tries other ports if binding fails.");
    }

    void WarnIfAirDropPortsReserved()
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                "int ipv6 show excludedportrange protocol=tcp")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var probe = Process.Start(psi);
            if (probe is null) return;
            var output = probe.StandardOutput.ReadToEndAsync();
            if (!probe.WaitForExit(3000))
            {
                probe.Kill(true);
                return;
            }
            if (probe.ExitCode == 0 && output.Wait(1000) && AirDropPortWarning(output.Result) is { } warning)
                Say("ports: " + warning);
        }
        catch (Exception) { }
    }
}
