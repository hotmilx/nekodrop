// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace NekoDrop;

/// <summary>
/// Turns on Clash TUN switching when a Clash client's TUN adapter comes up. In
/// Concurrent mode the proxy can skip nekodrop's TAP when it picks its outbound
/// interface, and then nothing loads until the user finds the module (#363, #352).
/// The watcher runs as the user, so this needs no administrator prompt: the choice
/// is kept in <see cref="Settings.ClashLink"/>, not in {app}\modules.json.
/// </summary>
internal static class ClashTun
{
    public const string Auto = "auto", Off = "off";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "nekodrop-clash-egress"; // app/flclash-link/Program.cs

    static string Watcher => Path.Combine(AppContext.BaseDirectory, "nekodrop-flclash-link.exe");

    /// <summary>
    /// mihomo, the core of today's Clash clients, describes its adapter as "Meta Tunnel"
    /// whatever the client names it (Mihomo, Meta, Connecat…); Windows may add " #2".
    /// Other tunnels (Tailscale, WireGuard, winawdl) have descriptions of their own.
    /// </summary>
    internal static bool IsTun(string description, OperationalStatus status) =>
        status == OperationalStatus.Up &&
        (description.Equals("Meta Tunnel", StringComparison.OrdinalIgnoreCase) ||
         description.StartsWith("Meta Tunnel #", StringComparison.OrdinalIgnoreCase));

    public static bool Present()
    {
        try { return NetworkInterface.GetAllNetworkInterfaces().Any(n => IsTun(n.Description, n.OperationalStatus)); }
        catch (NetworkInformationException) { return false; }
    }

    /// <summary>True while nekodrop may still turn the module on: it is off, and the user has not removed it.</summary>
    internal static bool MayTurnOn(Settings s) => !Modules.Has(Modules.Clash) && s.ClashLink != Off;

    /// <summary>Starts the watcher, now and at each sign-in. One that already runs stays as it is.</summary>
    public static bool Start()
    {
        if (!File.Exists(Watcher)) return false;
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            var registered = run?.GetValue(RunName) is not null;
            using var p = Process.Start(new ProcessStartInfo(Watcher, registered ? "" : "--enable") { UseShellExecute = false, CreateNoWindow = true });
            return p is not null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return false; }
    }
}
