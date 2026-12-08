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

    public MainWindow? Window => _window;

    SendWindow? _send;
    DateTime _lastSend = DateTime.MinValue;
    System.Windows.Threading.DispatcherTimer? _sendArgsAutoTimer;

    void ScheduleSendWindowDefaultAutoSend()
    {
        if (_defaultTargets.Count == 0 || Model.Files.Count == 0) return;
        _sendArgsAutoTimer ??= CreateSendArgsAutoTimer();
        _sendArgsAutoTimer.Stop();
        _sendArgsAutoTimer.Start();
    }

    System.Windows.Threading.DispatcherTimer CreateSendArgsAutoTimer()
    {
        // Classic Explorer multi-select verbs launch one process per file within ~50-150ms;
        // debounce briefly so all selected files merge into one batch before auto-sending.
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_defaultTargets.Count > 0 && Model.Files.Count > 0 && _send is { IsVisible: true })
                _send.BeginDefaultAutoSend();
        };
        return t;
    }

    /// <summary>The share sheet: what is being sent, and who to send it to.</summary>
    public void ShowSendWindow()
    {
        Service.Wake();
        if (_send is null)
        {
            var w = new SendWindow();
            w.Closed += (_, _) => { if (_send == w) _send = null; if (!HasLookingPanel) StopLookingLater(); };
            _send = w;
            TrackPanelVisibility(w);
        }
        _send.Refresh();
        _send.Show();
        if (_send.WindowState == WindowState.Minimized) _send.WindowState = WindowState.Normal;
        _send.Activate();
        LookForAirDrop(true);
        Protocols.Look(true);
    }

    ResourceDictionary? _styles;
    ResourceDictionary? _skin;
    ResourceDictionary? _styleOverlay;

    /// <summary>The design's control styles (Styles.xaml), followed by optional framed skin and sandboxed theme styles.xaml.</summary>
    void EnsureStyles()
    {
        if (_styles is null)
        {
            _styles = new ResourceDictionary { Source = new Uri("/nekodrop;component/Styles.xaml", UriKind.Relative) };
            Resources.MergedDictionaries.Add(_styles);
        }
        // Always detach previous theme's custom styles.xaml before updating base skin so layer order stays deterministic.
        if (_styleOverlay is not null)
        {
            Resources.MergedDictionaries.Remove(_styleOverlay);
            _styleOverlay = null;
        }
        // Framed themes (ink, comic, and custom base:"framed" packs) load SkinManga.xaml after Styles.xaml so they win.
        if (Theme.Current.UseFramedSkin && _skin is null)
        {
            _skin = new ResourceDictionary { Source = new Uri("/nekodrop;component/SkinManga.xaml", UriKind.Relative) };
            Resources.MergedDictionaries.Add(_skin);
        }
        else if (!Theme.Current.UseFramedSkin && _skin is not null)
        {
            Resources.MergedDictionaries.Remove(_skin);
            _skin = null;
        }
        // Sandboxed per-theme styles.xaml always goes last so custom control/menu templates win over built-in skins.
        if (Theme.CurrentStyleOverlay is { } overlay)
        {
            _styleOverlay = overlay;
            Resources.MergedDictionaries.Add(_styleOverlay);
        }
    }

    SettingsWindow? _settings;

    /// <summary>The settings, at a tab: general, network, hardware or updates.</summary>
    public void ShowSettings(string tab)
    {
        _settings?.Close();
        _settings = new SettingsWindow(tab);
        _settings.Closed += (s, _) => { if (_settings == s) _settings = null; };
        _settings.Show();
        _settings.Activate();
    }

    public void ShowHistory()
    {
        if (_history is null)
        {
            var w = new HistoryWindow();
            w.Closed += (s, _) => { if (_history == s) _history = null; };
            _history = w;
        }
        _history.Show();
        if (_history.WindowState == WindowState.Minimized) _history.WindowState = WindowState.Normal;
        _history.Activate();
    }

    Hotkey? _hotkey;
    DragWatcher? _dragWatcher;
    DragFloatWindow? _dragFloat;

    bool HasLookingPanel => _send is not null || _window is { IsVisible: true } || _finderWindow is { IsVisible: true } ||
                            _dragFloat is { IsLooking: true };

    /// <summary>Starts or stops global file-drag watching according to Settings.DragFloatWindow.</summary>
    public void ApplyDragFloat()
    {
        _dragWatcher?.Dispose();
        _dragWatcher = null;
        if (!Settings.DragFloatWindow || UseFinder)
        {
            _dragFloat?.ShutImmediate();
            return;
        }
        _dragWatcher = new DragWatcher(
            shouldSuppress: () => _quitting
                || _window is { IsVisible: true }
                || _send is { IsVisible: true }
                || _dragFloat is { IsStagedVisible: true },
            log: EngineLog);
        _dragWatcher.DragStarted += () => EnsureDragFloat().ShowPeek();
        _dragWatcher.DragEnded += () => _dragFloat?.OnGlobalDragEnded();
    }

    /// <summary>Switches between the panel and the Finder-style window (Settings.FinderLook).</summary>
    public void ApplyFinderLook()
    {
        ApplyDragFloat();
        if (!UseFinder)
        {
            if (_finderWindow is { IsVisible: true })
            {
                var closing = _finderWindow;
                _finderWindow = null;
                closing.Close();
            }
            return;
        }
        if (_window is { IsVisible: true }) DropPanel();
        ShowFinder();
    }
    /// <summary>Re-docks an open drag float window after changing its dock edge in Settings.</summary>
    public void RepositionDragFloat() => _dragFloat?.ApplyDockFromSettings();

    DragFloatWindow EnsureDragFloat()
    {
        if (_dragFloat is null)
        {
            var w = new DragFloatWindow();
            w.Closed += (_, _) => { if (_dragFloat == w) _dragFloat = null; ReportPanelVisibility(); };
            _dragFloat = w;
        }
        return _dragFloat;
    }

    /// <summary>Wakes the radio and starts multi-protocol discovery when the drag float expands or stages files.</summary>
    public void StartLookingForFloat()
    {
        Service.Wake();
        _lookTimer?.Stop();
        LookForAirDrop(true);
        Protocols.Look(true);
        ReportPanelVisibility();
    }

    /// <summary>Called when the drag float collapses back to hidden/pill so discovery can wind down if idle.</summary>
    public void NotifyFloatClosed()
    {
        ReportPanelVisibility();
        if (!HasLookingPanel) StopLookingLater();
    }

    /// <summary>The global shortcut on or off, with its keys, after the settings. False when Windows would not register it (taken).</summary>
    public bool ApplyHotkey()
    {
        _hotkey?.Dispose();
        _hotkey = null;
        if (!Settings.Hotkey) return true;
        _hotkey = Hotkey.Register(Settings.HotkeyKeys, () =>
        {
            var selected = Shell.ExplorerSelection();
            if (selected.Length == 0) { ShowWindow(); return; }
            Model.Files.Clear();
            foreach (var f in selected) Model.Files.Add(f);
            ShowSendWindow();
            if (_defaultTargets.Count > 0) _send?.BeginDefaultAutoSend();
        });
        return _hotkey is not null;
    }

    ResourceDictionary? _theme;

    /// <summary>The colours, again after the accent/theme setting changes: every window follows (DynamicResource).</summary>
    public void ApplyTheme()
    {
        Theme.ReloadCustomThemes();
        var fresh = Theme.Build(Settings.Accent);
        if (_theme is not null) Resources.MergedDictionaries.Remove(_theme);
        Resources.MergedDictionaries.Insert(0, fresh);
        _theme = fresh;
        EnsureStyles();
        foreach (var d in Model.Devices) d.RefreshThemeArt();
        _dragFloat?.RefreshThemeVisuals();
        foreach (Window w in Current.Windows)
        {
            Native.SyncBackdrop(w);
            switch (w)
            {
                case MainWindow mw: mw.RefreshThemeVisuals(); break;
                case SendWindow sw: sw.RefreshThemeVisuals(); break;
                case SettingsWindow set: set.RefreshThemeVisuals(); break;
                case WifiWindow wifi: wifi.RefreshThemeVisuals(); break;
                case TrayMenu tm: tm.RefreshThemeVisuals(); break;
                case WarningWindow ww: ww.RefreshThemeVisuals(); break;
                case ConfirmWindow cw: cw.RefreshThemeVisuals(); break;
                case ModuleDialogWindow md: md.RefreshThemeVisuals(); break;
            }
        }
    }

    /// <summary>
    /// Installs a dropped or selected <c>.nekotheme</c> file, applies it immediately, and
    /// persists it in settings. Optionally confirms first (for drops on Main/Finder windows).
    /// </summary>
    public (bool Installed, string Message) TryInstallThemeFile(Window? owner, string path, bool confirm)
    {
        if (!Theme.TryPreviewFile(path, out var preview, out var previewErr) || preview is null)
        {
            var errMsg = L.F("set.themeInstallFailed", previewErr);
            if (confirm) WarningWindow.Show(owner, L.T("set.themeInstallTitle"), errMsg, Path.GetFileName(path));
            return (false, errMsg);
        }
        var displayName = preview.DisplayName();
        if (confirm)
        {
            if (!ConfirmWindow.Show(owner, L.T("set.themeInstallTitle"), L.F("set.themeInstallAsk", displayName), L.T("set.themeInstallAction")))
                return (false, "");
        }
        if (!Theme.TryInstallFile(path, out var installed, out var installErr) || installed is null)
        {
            var errMsg = L.F("set.themeInstallFailed", installErr);
            if (confirm) WarningWindow.Show(owner, L.T("set.themeInstallTitle"), errMsg, Path.GetFileName(path));
            return (false, errMsg);
        }
        Settings.Accent = installed.Id;
        Settings.Save();
        ApplyTheme();
        return (true, L.F("set.themeInstalled", installed.DisplayName()));
    }

    /// <summary>
    /// The "completely like Finder" window (Settings.FinderLook): it takes the panel's
    /// place, so every way of opening nekodrop ends up in this one window.
    /// </summary>
    public void ShowFinder()
    {
        // On demand, the card is with Windows until the client asks for it: without
        // this the window searched with no radio until a phone woke it (#368).
        Service.Wake();
        if (_finderWindow is not { IsLoaded: true })
        {
            _finderWindow = new FinderWindow();
            _finderWindow.Closed += (_, _) => { _finderWindow = null; if (!HasLookingPanel) StopLookingLater(); };
            TrackPanelVisibility(_finderWindow);
        }
        var w = _finderWindow;
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        _lookTimer?.Stop();
        LookForAirDrop(true);
        Protocols.Look(true);
    }

    FinderWindow? _finderWindow;
    public void ShowWindow()
    {
        if (UseFinder) { ShowFinder(); return; }
        if (_openingPanel) return; // a second click that lands inside the first one
        _openingPanel = true;
        try
        {
            if (!OpenPanel()) return;
            _lookTimer?.Stop();
            LookForAirDrop(true);
            Protocols.Look(true);
        }
        finally { _openingPanel = false; }
    }

    bool _openingPanel;

    /// <summary>
    /// Shows the panel, rebuilding the window when the cached one is unusable.
    /// Returns false when the click only closed the panel.
    /// </summary>
    bool OpenPanel()
    {
        Service.Wake();
        for (var attempt = 0; ; attempt++)
        {
            // The panel keeps its window between clicks. WPF can lose that window's
            // HwndSource under it - the shell destroys the HWND, the target disconnects,
            // or the source was disposed - and a window without a source can never be
            // shown again: Window.Show() throws "the root Visual cannot have a parent"
            // (#272). A cached window in that state is dropped, not reused.
            var w = _window;
            if (w is null || w.HasShown && PresentationSource.FromVisual(w) is null)
            {
                if (w is not null) EngineLog("ui: the panel lost its window; rebuilding it");
                DropPanel();
                BuildPanel();
                w = _window!;
            }
            // A click on the tray icon while the panel is open first takes the
            // focus from it (it goes away); that click means "close", not "open again".
            else if (!w.IsVisible && (DateTime.UtcNow - w.ShutAt).TotalMilliseconds < 400) return false;
            try
            {
                var opening = !w.IsVisible;
                w.DockRight();
                w.Show();
                w.HasShown = true;
                if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                w.Activate();
                if (opening) w.Reveal();
                return true;
            }
            catch (Exception e) when (attempt == 0)
            {
                // Whatever the state of the window, a panel is more useful than a
                // crash: drop it and open a new one from Model and Settings.
                EngineLog($"ui: the panel did not open ({e.GetType().Name}: {e.Message}); rebuilding it");
                DropPanel();
            }
        }
    }

    void BuildPanel()
    {
        var w = new MainWindow();
        w.Closed += (_, _) => { if (_window == w) _window = null; };
        _window = w;
        TrackPanelVisibility(w);
    }

    /// <summary>Forgets the panel window and closes it, whatever state it is in.</summary>
    void DropPanel()
    {
        var w = _window;
        _window = null;
        if (w is null) return;
        w.Releasing = true;
        try { w.Close(); }
        catch (Exception e) { EngineLog($"ui: the old panel would not close ({e.GetType().Name}: {e.Message})"); }
    }

    void TrackPanelVisibility(Window panel)
    {
        panel.IsVisibleChanged += (_, _) => ReportPanelVisibility();
        panel.StateChanged += (_, _) => ReportPanelVisibility();
        panel.Closed += (_, _) => ReportPanelVisibility();
    }

    void ReportPanelVisibility()
    {
        static bool Shown(Window? panel) => panel is { IsVisible: true, WindowState: not WindowState.Minimized };
        Service.SetPanelVisible(Shown(_window) || Shown(_send) || Shown(_finderWindow) || _dragFloat is { IsLooking: true });
    }

    public void WindowClosed() { if (!HasLookingPanel) StopLookingLater(); }

    System.Windows.Threading.DispatcherTimer? _lookTimer;

    bool HasActiveTransfer() =>
        Model.Devices.Any(d => d.Busy) || Model.Requests.Count > 0 || _airDropActive.Count > 0 || _sendInfo.Count > 0;

    /// <summary>
    /// Releases the hidden main window once idle so WPF frees its visual tree and
    /// D3D render surfaces; reopening rebuilds it from Model and Settings.
    /// </summary>
    void ReleaseHiddenWindow()
    {
        if (_window is not { IsVisible: false } w) return;
        if (w.HasActiveDialog || w.OwnedWindows.Count > 0 || HasActiveTransfer()) return;
        DropPanel();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
    }

    /// <summary>
    /// The panel or the send window went away: keep looking a while (90 s), and
    /// for as long as a send or a request is under way, so devices, a send's
    /// progress and its outcome are all still there when the panel opens again.
    /// Looking wakes every Apple device nearby, so it does stop in the end.
    /// </summary>
    public void StopLookingLater()
    {
        _lookTimer?.Stop();
        _lookTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(90) };
        _lookTimer.Tick += (_, _) =>
        {
            if (HasLookingPanel) { _lookTimer.Stop(); return; }
            if (HasActiveTransfer()) return; // check again in 90 s
            _lookTimer.Stop();
            LookForAirDrop(false);
            Protocols.Look(false);
            ReleaseHiddenWindow();
        };
        _lookTimer.Start();
    }

    string _lastRadio = "";
    WifiWindow? _wifiWindow;

    public void ShowWifi()
    {
        if (LanOnly) return;
        if (_wifiWindow is null)
        {
            _wifiWindow = new WifiWindow();
            _wifiWindow.Closed += (_, _) => _wifiWindow = null;
        }
        _wifiWindow.Show();
        _wifiWindow.Activate();
    }
}
