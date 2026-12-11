// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop;

/// <summary>
/// Command-line entries that run without the UI: self-tests and small tools.
/// One table instead of a chain of ifs in Main; `--list-selftests` prints the
/// self-tests so CI can run every one without a hand-kept list.
/// </summary>
static class SelfTests
{
    sealed record Entry(string Switch, Func<string[], int> Run, bool IsSelfTest = true);

    static readonly Entry[] Entries =
    [
        new("--localization-selftest", _ => L.SelfTest()),
        new("--export-locale-source", a => a.Length == 2 ? L.ExportSource(a[1]) : Usage("--export-locale-source <path>"), false),
        new("--wifi-portal-selftest", _ => WifiPortalSelfTest.Run()),
        new("--receive-folder-selftest", _ => ReceiveFolderSelfTest.Run()),
        new("--timestamps-selftest", _ => FileTimestampsSelfTest.RunAsync().GetAwaiter().GetResult()),
        new("--quick-mode-selftest", _ => QuickModeSelectionSelfTest.Run()),
        new("--device-roster-selftest", _ => DeviceRosterSelfTest.Run()),
        new("--drag-float-selftest", _ => DragFloatSelfTest.Run()),
        new("--drop-data-selftest", _ => DropData.SelfTest()),
        new("--airdrop-icon-selftest", _ => MediaHelper.AirDropIconSelfTest()),
        new("--clipboard-selftest", _ => ClipboardData.SelfTest()),
        new("--shell-selftest", _ => ShellSelfTest.Run()),
        new("--adi-reset-selftest", _ => AppleIdSession.AdiSelfTest()),
        new("--appleid-import-selftest", _ => AppleIdImportSelfTest.Run()),
        new("--appleid-signin-selftest", _ => AppleIdSignInSelfTest.RunAsync().GetAwaiter().GetResult()),
        new("--tray-glyph-selftest", a => TrayGlyph.SelfTest(a.Length > 1 ? a[1] : null)),
        new("--mta-receive-selftest", _ => MtaReceiveSelfTest.RunAsync().GetAwaiter().GetResult()),
        new("--localsend-cancel-selftest", _ => LocalSendCancelSelfTest.RunAsync().GetAwaiter().GetResult()),
        new("--relay-selftest", _ => RelaySelfTest.Run()),
        new("--lan-address-selftest", _ => LanAddressSelfTest.Run()),
        new("--quickshare-selftest", _ => QuickShareSelfTest.Run()),
        new("--protocol-host-selftest", _ => ProtocolHostSelfTest.Run()),
        new("--theme-selftest", _ => ThemeSelfTest.Run()),
        new("--modules-selftest", _ => ModulesSelfTest.Run()),
        new("--plugin-selftest", _ => PluginSelfTest.Run()),
        new("--module-sandbox-selftest", a => ModuleSandboxSelfTest.Run(a.Length > 1 ? a[1] : null)),
        new("--xiaomi-selftest", _ => XiaomiShareSelfTest.RunAsync().GetAwaiter().GetResult()),
        new("--xiaomi-lyra-selftest", _ => XiaomiLyraProtocolSelfTest.Run()),
        new("--xiaomi-lyra-identity-selftest", _ => XiaomiLyraIdentitySelfTest.Run()),
        new("--validate-theme", a => a.Length == 2 ? ThemeSelfTest.ValidateFile(a[1]) : Usage("--validate-theme <file>"), false),
        new("--xiaomi-discover", a => a.Length == 2 ? XiaomiLyraDiagnostics.Discover(a[1]) : Usage("--xiaomi-discover <arg>"), false),
        new("--xiaomi-send-native", a => a.Length > 1 ? XiaomiLyraDiagnostics.SendNative(a[1..]) : Usage("--xiaomi-send-native <args>"), false),
        new("--xiaomi-engine-send", a => a.Length == 3 ? XiaomiLyraDiagnostics.SendEngine(a[1..]) : Usage("--xiaomi-engine-send <a> <b>"), false),
        new("--xiaomi-probe", a => a.Length == 5 ? XiaomiLyraDiagnostics.Probe(a[1..]) : Usage("--xiaomi-probe <4 args>"), false),
        new("--xiaomi-send-endpoint", a => a.Length == 6 ? XiaomiLyraDiagnostics.SendEndpoint(a[1..]) : Usage("--xiaomi-send-endpoint <5 args>"), false),
        new("--xiaomi-receive-endpoint", a => a.Length == 6 ? XiaomiLyraDiagnostics.ReceiveEndpoint(a[1..]) : Usage("--xiaomi-receive-endpoint <5 args>"), false),
        new("--xiaomi-login", _ => XiaomiLyraDiagnostics.LoginWindow(), false),
        new("--plugin-op", a => PluginInstaller.Run(a), false),
        new("--quickshare-fixture-worker", _ => QuickShareSelfTest.RunFixtureWorker(), false),
        new("--unregister", _ => { Shell.Unregister(); try { AppleIdSession.SignOut(); } catch (Exception) { } return 0; }, false),
    ];

    static int Usage(string text) { Console.Error.WriteLine("usage: nekodrop.exe " + text); return 2; }

    /// <summary>The exit code when args name a command-line entry, otherwise null (start the app).</summary>
    public static int? TryRun(string[] args)
    {
        if (args.Length == 0) return null;
        if (args[0] == "--list-selftests")
        {
            foreach (var e in Entries.Where(e => e.IsSelfTest)) Console.WriteLine(e.Switch);
            return 0;
        }
        // The first argument picks the entry (the old ifs matched anywhere; every
        // caller passes the switch first).
        return Entries.FirstOrDefault(e => e.Switch == args[0]) is { } entry ? entry.Run(args) : null;
    }
}
