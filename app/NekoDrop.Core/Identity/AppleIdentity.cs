// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Security.Cryptography.X509Certificates;

namespace NekoDrop;

/// <summary>The AirDrop identity shared with installer/nekodrop_identity.py.</summary>
internal static class AppleIdentity
{
    internal static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    internal static string Out => OutForSelfTest ?? Path.Combine(LocalAppData, "nekodrop", "appleid");
    internal static string Dir => Path.Combine(Out, "identity");
    internal static string? OutForSelfTest { get; set; }

    // A running appleid.exe sign-in or refresh can write into identity too.
    internal static SemaphoreSlim Writer { get; } = new(1);

    internal static bool Present =>
        File.Exists(Path.Combine(Dir, "certificate.der")) && File.Exists(Path.Combine(Dir, "key.pk8.der")) &&
        File.Exists(Path.Combine(Dir, "validation_record.cms"));

    /// <summary>
    /// Registered by the desktop client so <see cref="InUse"/> and <see cref="Receiving"/> can read
    /// live app/model state without coupling NekoDrop.Core to WPF App.
    /// </summary>
    internal static Func<(bool AppleIdOn, bool Allow, string Receive)>? RuntimeStateProvider { get; set; }

    internal static bool InUse => (RuntimeStateProvider?.Invoke().AppleIdOn ?? false) && Present;

    /// <summary>Who can send to this PC right now: "off", "contacts" or "everyone".</summary>
    internal static string Receiving
    {
        get
        {
            var state = RuntimeStateProvider?.Invoke() ?? (false, false, "everyone");
            return !state.Allow ? "off" : state.Receive == "contacts" && state.AppleIdOn && Present ? "contacts" : "everyone";
        }
    }

    /// <summary>"appleid" (signed in here) or "mac" (imported), "" without one.</summary>
    internal static string Source => Read("source.txt").Trim();

    internal static string Account => Read("account.txt").Trim();

    internal static int ContactCount =>
        Read(ContactsVcf.HashFile).Split('\n').Count(line => line.Trim().Length == 64);

    internal static DateTime? CertificateUntil
    {
        get
        {
            try
            {
                using var certificate = new X509Certificate2(Path.Combine(Dir, "certificate.der"));
                return certificate.NotAfter;
            }
            catch (Exception) { return null; }
        }
    }

    static string Read(string name)
    {
        try { return File.ReadAllText(Path.Combine(Dir, name)); }
        catch (Exception) { return ""; }
    }

    internal static void Write(string name, string text) => File.WriteAllText(Path.Combine(Dir, name), text);
}
