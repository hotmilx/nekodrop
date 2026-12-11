// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace NekoDrop;

public sealed partial class App
{
    Forms.NotifyIcon? _tray;
    TrayMenu? _trayMenu;
    TrayReceiveState _trayReceiveState;

    DateTime? _notReceivingSince;

    void CreateTray()
    {
        _tray = new Forms.NotifyIcon
        {
            Text = "nekodrop",
            Icon = TrayIcon(),
            Visible = true,
        };
        RefreshTrayStatus();
        // The glyph follows the taskbar's light or dark theme (#207).
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is not (Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color)) return;
            if (TrayGlyph.Chosen(Settings.TrayIcon)) Dispatcher.BeginInvoke(RefreshTrayIcon);
        };
        // Left: the main window. Right: the design's menu at the pointer.
        _tray.MouseClick += (_, a) =>
        {
            // This runs inside the WinForms message loop, which has no handler of
            // its own: anything that escapes it ends the tray app in a .NET crash
            // dialog and leaves no tray icon (#272). Keep the click harmless.
            try
            {
                if (a.Button == Forms.MouseButtons.Right) ShowTrayMenu();
                else if (a.Button != Forms.MouseButtons.Left) return;
                // A click on the icon of an open panel closes it (a double click keeps it open).
                else if (_window is { IsVisible: true } w && DateTime.UtcNow - w.ShownAt > NekoDrop.MainWindow.Grace) w.Shut();
                else ShowWindow();
            }
            catch (Exception e)
            {
                EngineLog($"tray: the click failed ({e.GetType().Name}: {e.Message})");
            }
        };
    }

    /// <summary>The icon the setting chose again: after a change in the settings or of the taskbar's theme.</summary>
    public void RefreshTrayIcon()
    {
        if (_tray is null || _quitting) return;
        var old = _tray.Icon;
        _tray.Icon = TrayIcon();
        old?.Dispose();
    }

    internal static (TrayReceiveState State, string Label) TrayReceiveStatus(IEnumerable<Request> requests, string air)
    {
        var receiving = requests.Where(r => r.Receiving).Take(2).ToArray();
        if (receiving.Length > 0)
        {
            var request = receiving[0];
            var label = receiving.Length == 1 && request.ReceiveProgressKnown
                ? L.F("req.receivingPct", request.Progress) : L.T("req.receiving");
            return (TrayReceiveState.Receiving, label);
        }
        return requests.Any()
            ? (TrayReceiveState.Waiting, L.T("req.waiting"))
            : (TrayReceiveState.Idle, air == "off" ? "" : NekoDrop.MainWindow.Status(air).Label);
    }

    internal static string TrayHoverText(string label) => label.Length == 0 ? "nekodrop" : $"nekodrop — {label}";

    long _trayTextAt;

    /// <summary>
    /// The tray icon and tooltip. Progress events arrive about ten times a second, so
    /// with <paramref name="progress"/> the tooltip changes at most once a second; a
    /// change of state (waiting, receiving, idle) always shows at once.
    /// </summary>
    void RefreshTrayStatus(bool progress = false)
    {
        if (_tray is null || _quitting) return;
        var (state, label) = TrayReceiveStatus(_requests.Values, Model.Air);
        var changed = _trayReceiveState != state;
        var now = Environment.TickCount64;
        if (!TrayRefreshDue(changed, progress, now, _trayTextAt)) return;
        if (changed)
        {
            _trayReceiveState = state;
            RefreshTrayIcon();
        }
        var text = TrayHoverText(label);
        if (_tray.Text != text) { _tray.Text = text; _trayTextAt = now; }
    }

    internal static bool TrayRefreshDue(bool stateChanged, bool progress, long now, long lastText) =>
        stateChanged || !progress || now - lastText >= 1000;

    /// <summary>The receive state icon, or the chosen app icon while idle.</summary>
    System.Drawing.Icon TrayIcon()
    {
        var monochrome = TrayGlyph.Chosen(Settings.TrayIcon);
        if (monochrome || _trayReceiveState != TrayReceiveState.Idle)
        {
            try { return TrayGlyph.Create(_trayReceiveState, monochrome); }
            catch (Exception e) { EngineLog($"tray: glyph not drawn ({e.GetType().Name}); using the app icon"); }
        }
        return System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ??
               (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
    }

    void ShowTrayMenu()
    {
        _trayMenu?.Shut();
        var at = Forms.Cursor.Position;
        // The pointer is in device pixels; WPF places windows in 96-dpi units.
        double scale;
        using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96.0;
        _trayMenu = new TrayMenu();
        _trayMenu.Closed += (_, _) => { if (_trayMenu is { IsLoaded: false }) _trayMenu = null; };
        _trayMenu.ShowAt(new Point(at.X / scale, at.Y / scale));
    }

    public void QuitApp() => Quit();

    /// <summary>
    /// The diagnostic report (report.ps1 beside the app): it asks for
    /// administrator rights itself and writes the redacted report and logs to
    /// the Desktop, so it also works when the service does not.
    /// </summary>
    public static void RunReport()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "report.ps1");
        if (!File.Exists(script))
        {
            MessageBox.Show(L.T("report.missing"), "nekodrop");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"") { UseShellExecute = true });
        }
        catch (Exception e) { MessageBox.Show(e.Message, "nekodrop"); }
    }
}
