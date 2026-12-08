// SPDX-License-Identifier: GPL-2.0-only
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Shape = System.Windows.Shapes.Shape;

namespace NekoDrop;

/// <summary>
/// The main window: its own title bar (status pill with the quick controls,
/// Wi-Fi, settings), a newer-version bar, someone asking to send, nearby
/// devices (radar or list), the files to send, what came in lately, and where
/// it is saved.
/// </summary>
public partial class MainWindow : Window
{
    static App A => App.Instance;

    public MainWindow()
    {
        InitializeComponent();
        if (App.LanOnly)
        {
            WifiButton.Visibility = Visibility.Collapsed;
            MarkButton.Visibility = Visibility.Collapsed;
            QuickModePanel.Visibility = Visibility.Collapsed;
        }
        Native.Chrome(this, caption: 0); // docked to the screen's edge: nothing to drag
        // A tool, not an app of its own: it slides out at the right edge of
        // the screen and goes away when something else is clicked.
        // Only when another program takes the focus: opening settings, Wi-Fi
        // or the tray menu (windows of nekodrop) keeps it out.
        Application.Current.Deactivated += OnAppDeactivated;
        DataContext = A.Model;
        A.Model.Files.CollectionChanged += OnFiles;
        A.Model.History.CollectionChanged += OnHistory;
        A.Model.PropertyChanged += OnModel;
        A.QuickModes.Changed += RefreshQuickMode;
        Drop += OnDrop;
        PreviewDragEnter += (_, _) => _dragAt = DateTime.UtcNow;
        PreviewDragOver += (_, _) => _dragAt = DateTime.UtcNow;
        PreviewDrop += (_, _) => _dragAt = DateTime.UtcNow;
        DragOver += (_, e) => { e.Effects = DropData.CanDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Activated += (_, _) => RefreshPaste();
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += (_, _) =>
        {
            A.Model.Files.CollectionChanged -= OnFiles;
            A.Model.History.CollectionChanged -= OnHistory;
            A.Model.PropertyChanged -= OnModel;
            A.QuickModes.Changed -= RefreshQuickMode;
            Application.Current.Deactivated -= OnAppDeactivated;
            if (!Releasing) A.WindowClosed();
        };
        FolderChanged();
        OnFiles(null, null);
        OnHistory(null, null);
        ShowState();
        RefreshThemeVisuals();
        RefreshPaste();
    }

    public void RefreshThemeVisuals()
    {
        var theme = Theme.Current;
        var shadow = 0.18 * theme.ShadowScale;
        ReceiveShadow.Opacity = shadow;
        StatusShadow.Opacity = shadow;
        var macChrome = theme.TitleBarStyle == "macos";
        MacLights.Visibility = macChrome ? Visibility.Visible : Visibility.Collapsed;
        WinCloseButton.Visibility = macChrome ? Visibility.Collapsed : Visibility.Visible;
        WinCloseSep.Visibility = macChrome ? Visibility.Collapsed : Visibility.Visible;
        var brandArt = Theme.CurrentArt.BrandMark;
        BrandArtImage.Source = brandArt;
        BrandArtImage.Visibility = brandArt is not null ? Visibility.Visible : Visibility.Collapsed;
        Mark.Visibility = brandArt is null ? Visibility.Visible : Visibility.Collapsed;
        TitleCatMark.Visibility = brandArt is null && theme.UseCatMark ? Visibility.Visible : Visibility.Collapsed;
        Radar.RefreshThemeVisuals();
    }

    public void FolderChanged() => FolderText.Text = L.T("main.saveTo") + " " + A.Settings.SaveFolder;

    void OnModel(object? s, PropertyChangedEventArgs e) => ShowState();

    /// <summary>The status pill, the Wi-Fi button and the update bar.</summary>
    void ShowState()
    {
        var m = A.Model;
        var (label, dot) = Status(m.Air);
        StatusText.Text = label;
        StatusDot.SetResourceReference(Shape.FillProperty, dot);
        StatusPill.ToolTip = m.Air == "ready" ? L.F("status.on", m.Channel) : label;
        WifiText.Text = m.Ssid != "" ? m.Ssid : "Wi-Fi";
        UpdateBar.Visibility = m.Update == "" ? Visibility.Collapsed : Visibility.Visible;
        UpdateText.Text = L.F(m.UpdatePreview ? "update.barPreview" : "update.bar", m.Update);
        ShowMark();
        RefreshQuickMode();
    }

    /// <summary>The words and dot colour of a state (the design's status pill).</summary>
    public static (string Label, string Dot) Status(string air) => air switch
    {
        "lan" => (L.T("status.lan"), "Accent"),
        "ready" => (L.T("pill.ready"), "Success"),
        "starting" => (L.T("status.starting"), "Warn"),
        "standby" => (L.T("pill.standby"), "Text3"),
        "off" => (L.T("pill.off"), "Text3"),
        "error" => (L.T("status.error"), "Error"),
        "no_adapter" => (L.T("radar.noCard"), "Warn"),
        _ => (L.T("status.noService"), "Error"),
    };

    // ------------------------------------------------------- quick controls

    void StatusPill_Checked(object sender, RoutedEventArgs e)
    {
        AllowToggle.IsChecked = A.Model.Allow;
        UpdateAutoAcceptUi();
        var rules = A.RelayRules;
        MtaRelayRow.Visibility = rules.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MtaRelayToggle.IsChecked = A.Settings.RelayOn;
        if (rules.Count > 0)
        {
            var working = Relay.Working(rules, A.Settings).Count;
            RelayPairText.Text = rules.Count == 1 && working == 1 ? $"{rules[0].From.Name} → {rules[0].To.Name}"
                               : working == rules.Count ? L.F("relay.rulesCount", rules.Count)
                               : L.F("relay.rulesSome", working, rules.Count);
        }
        StatusPopup.IsOpen = true;
        RefreshQuickMode();
    }

    void RefreshQuickMode()
    {
        if (!StatusPopup.IsOpen) return;
        if (App.LanOnly) { ChannelTip.Text = L.T("status.lan"); return; }
        var selection = A.QuickModes;
        var m = A.Model;
        var shown = selection.Requested ?? m.Mode;
        QuickConcurrent.IsChecked = shown == "concurrent";
        QuickOnDemand.IsChecked = shown == "ondemand";
        QuickOff.IsChecked = shown == "off";
        ChannelTip.Text = selection.ErrorKey is { } error ? L.T(error)
            : selection.Requested != null || m.ModeChanging ? L.T("mode.switching")
            : m.ModeNotice != "" ? m.ModeNotice
            : m.Air == "ready" ? L.F("status.on", m.Channel) : Status(m.Air).Label;
    }

    void UpdateAutoAcceptUi()
    {
        var m = A.Settings.AutoAcceptMode;
        AutoAcceptToggle.IsChecked = m != "off";
        AutoAcceptSub.Text = m switch
        {
            "everyone" => L.T("set.autoAccept.everyone"),
            "contacts" => L.T("set.autoAccept.contacts"),
            _ => L.T("set.autoAccept.off"),
        };
    }

    void AutoAccept_Click(object sender, RoutedEventArgs e)
    {
        A.SetAutoAccept(AutoAcceptToggle.IsChecked == true ? "everyone" : "off");
        UpdateAutoAcceptUi();
    }

    void MtaRelay_Click(object sender, RoutedEventArgs e) => A.SetRelay(MtaRelayToggle.IsChecked == true);

    void QuickMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string mode }) A.QuickModes.Select(mode);
    }

    // ------------------------------------------------- who can send to this PC

    void Mark_Click(object sender, RoutedEventArgs e)
    {
        var mode = AppleIdentity.Receiving;
        ReceiveList.Children.Clear();
        // Contacts Only shows once the experimental Apple ID switch is on.
        var choices = A.Settings.AppleIdOn
            ? new[] { ("off", L.T("recv.off")), ("contacts", L.T("aid.contacts")), ("everyone", L.T("recv.everyone")) }
            : new[] { ("off", L.T("recv.off")), ("everyone", L.T("recv.everyone")) };
        foreach (var (key, text) in choices)
            ReceiveList.Children.Add(Choice(text, mode == key, () =>
            {
                ReceivePopup.IsOpen = false;
                if (key == "contacts" && !AppleIdentity.Present) { A.ShowSettings("appleid"); return; }
                A.SetReceive(key);
            }));
        ReceiveTip.Text = !A.Settings.AppleIdOn ? L.T("recv.enableHint") : AppleIdentity.Present ? "" : L.T("recv.needIdentity");
        ReceiveTip.Visibility = ReceiveTip.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReceivePopup.IsOpen = true;
    }

    /// <summary>The mark in the accent while receiving, grey while not, and what it means on hover.</summary>
    public void ShowMark()
    {
        if (App.LanOnly) return;
        var mode = AppleIdentity.Receiving;
        Mark.SetResourceReference(AirDropMark.BrushProperty, mode == "off" ? "Text3" : "Accent");
        MarkButton.ToolTip = L.T("recv.title") + ": " +
            (mode == "off" ? L.T("recv.off") : mode == "contacts" ? L.T("aid.contacts") : L.T("recv.everyone"));
    }

    /// <summary>A row with a radio dot: the chosen one in the accent.</summary>
    Button Choice(string text, bool chosen, Action pick)
    {
        var dot = new Grid { Width = 12, Height = 12, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var ring = new System.Windows.Shapes.Ellipse { StrokeThickness = 1.5 };
        ring.SetResourceReference(Shape.StrokeProperty, chosen ? "Accent" : "Text3");
        dot.Children.Add(ring);
        if (chosen)
        {
            var fill = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6 };
            fill.SetResourceReference(Shape.FillProperty, "Accent");
            dot.Children.Add(fill);
        }
        var label = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (chosen) { label.FontWeight = FontWeights.SemiBold; label.SetResourceReference(TextBlock.ForegroundProperty, "Accent"); }
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot);
        row.Children.Add(label);
        var b = new Button
        {
            Style = (Style)FindResource("TitleButton"),
            Width = double.NaN,
            Height = double.NaN,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 6, 8, 6),
            Content = row,
        };
        if (chosen) b.SetResourceReference(BackgroundProperty, "AccentSubtle");
        b.Click += (_, _) => pick();
        return b;
    }

    void StatusPopup_Closed(object? sender, EventArgs e) => StatusPill.IsChecked = false;
    void Allow_Click(object sender, RoutedEventArgs e) => A.SetDiscoverable(AllowToggle.IsChecked == true);

    // ----------------------------------------------------------- the files

    void OnFiles(object? s, NotifyCollectionChangedEventArgs? e)
    {
        var n = A.Model.Files.Count;
        FilesRow.Visibility = n == 0 ? Visibility.Collapsed : Visibility.Visible;
        ClearButton.Visibility = n == 0 ? Visibility.Collapsed : Visibility.Visible;
        FilesCount.Text = L.F("main.count", n);
        FilesOutline.StrokeDashArray = n == 0 ? new DoubleCollection { 4, 3 } : null;
    }

    void OnHistory(object? s, NotifyCollectionChangedEventArgs? e)
    {
        if (ReceivedList is null) return;
        var sent = RecentSentTab?.IsChecked == true;
        var shown = A.Model.History.Where(r => sent ? r.IsSent : r.IsReceived).Take(3).ToList();
        NothingReceived.Text = L.T(sent ? "main.sentNone" : "main.receivedNone");
        NothingReceived.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ReceivedList.ItemsSource = shown;
    }

    void RecentTab_Checked(object sender, RoutedEventArgs e) => OnHistory(null, null);
    void History_Click(object sender, RoutedEventArgs e) => A.ShowHistory();

    void OnDrop(object sender, DragEventArgs e)
    {
        var dropped = DropData.ExtractForSend(e.Data);
        if (dropped.Length == 1 && Theme.IsThemeFile(dropped[0]))
        {
            Modal(() => A.TryInstallThemeFile(this, dropped[0], confirm: true).Installed);
            return;
        }
        foreach (var p in dropped) if (!A.Model.Files.Contains(p)) A.Model.Files.Add(p);
    }

    void Add_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = L.T("pick.files") };
        if (Modal(() => Native.ShowDialog(this, dlg, dlg.Title)) == true)
            foreach (var f in dlg.FileNames) if (!A.Model.Files.Contains(f)) A.Model.Files.Add(f);
    }

    void RefreshPaste() => PasteButton.IsEnabled = ClipboardData.CanPaste();

    void Paste_Click(object sender, RoutedEventArgs e) => PasteFromClipboard();

    void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.V || System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control) return;
        if (System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        if (PasteFromClipboard()) e.Handled = true;
    }

    bool PasteFromClipboard()
    {
        var items = ClipboardData.ExtractClipboard();
        if (items.Length == 0) { RefreshPaste(); return false; }
        foreach (var p in items) if (!A.Model.Files.Contains(p)) A.Model.Files.Add(p);
        RefreshPaste();
        return true;
    }

    void Clear_Click(object sender, RoutedEventArgs e) => A.Model.Files.Clear();

    void RemoveFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string f) A.Model.Files.Remove(f);
    }

    // ------------------------------------------------------------ the rest

    void Settings_Click(object sender, RoutedEventArgs e) => A.ShowSettings("general");
    void Wifi_Click(object sender, RoutedEventArgs e) => A.ShowWifi();
    void Report_Click(object sender, RoutedEventArgs e) { StatusPopup.IsOpen = false; App.RunReport(); }
    void Close_Click(object sender, RoutedEventArgs e) => Shut();

    bool _dialog;
    internal bool HasActiveDialog => _dialog;
    internal bool Releasing;

    /// <summary>
    /// True once this instance has been on screen. A window that was shown keeps
    /// an HwndSource; one that lost it cannot be shown again, so the app checks
    /// this together with PresentationSource.FromVisual before every reuse.
    /// </summary>
    internal bool HasShown;

    /// <summary>
    /// Another program took the focus: go away, except just after opening.
    /// A double click on the tray icon, or Explorer taking the focus back
    /// after starting nekodrop from a shortcut, would otherwise close it at once.
    /// </summary>
    void OnAppDeactivated(object? sender, EventArgs e)
    {
        if (_dialog || !IsVisible) return;
        var left = Grace - (DateTime.UtcNow - ShownAt);
        if (left <= TimeSpan.Zero)
        {
            // #45: pressing on a file in Explorer to drag it here takes the focus
            // first. While the button is held, wait: a drag that reaches the
            // panel keeps it out, a plain click elsewhere closes it on release.
            if (Native.LeftButtonDown()) WaitForRelease();
            else Shut();
            return;
        }
        // Take the focus back once things settle, so a later click elsewhere still closes it.
        var t = new System.Windows.Threading.DispatcherTimer { Interval = left };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (IsVisible && !Application.Current.Windows.OfType<Window>().Any(w => w.IsActive)) Activate();
        };
        t.Start();
    }

    public static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(600);

    /// <summary>When a drag last came over the panel.</summary>
    DateTime _dragAt = DateTime.MinValue;

    bool _waitingRelease;

    /// <summary>The focus went while the left button was down: decide when it comes up.</summary>
    void WaitForRelease()
    {
        if (_waitingRelease) return;
        _waitingRelease = true;
        var since = DateTime.UtcNow;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        t.Tick += (_, _) =>
        {
            if (!IsVisible || _closing) { _waitingRelease = false; t.Stop(); return; }
            if (Native.LeftButtonDown()) return;
            _waitingRelease = false;
            t.Stop();
            if (_dragAt >= since) Activate(); // dropped here (or dragged across): stay
            else if (!IsActive) Shut();
        };
        t.Start();
    }

    /// <summary>When it last came out.</summary>
    public DateTime ShownAt { get; private set; }

    /// <summary>When it last went away, so a click on the tray icon that took the focus from it does not bring it straight back.</summary>
    public DateTime ShutAt { get; private set; }

    /// <summary>Hides the panel (it is kept, with what it shows).</summary>
    public void Shut()
    {
        if (_closing) return;
        StatusPopup.IsOpen = false;
        ShutAt = DateTime.UtcNow;
        _closing = true;
        // Slides down and fades, then hides.
        Motion.FadeOut(Root, Native.TaskbarEdgeAtCursor() == 1 ? -14 : 14, () => { _closing = false; Hide(); A.WindowClosed(); });
    }

    bool _closing;

    /// <summary>Comes out: its content rises and fades in from the taskbar's side.</summary>
    public void Reveal() => Motion.FadeIn(Root, Native.TaskbarEdgeAtCursor() == 1 ? -18 : 18, 260);

    /// <summary>
    /// In the bottom-right corner of the work area of the screen under the
    /// mouse, next to the tray like Windows' own flyouts; shorter on a small screen.
    /// </summary>
    public void DockRight()
    {
        // Before the first Show there is no PresentationSource yet, so
        // TransformFromDevice is still Identity and WorkArea would be read at
        // 96 dpi. On a 125 % screen that puts the panel one screen to the right
        // until it is hidden and shown again. Wait for the HWND to be connected
        // to its composition target, then place it with the real DPI.
        if (PresentationSource.FromVisual(this) is null)
        {
            if (!_dockPending)
            {
                _dockPending = true;
                SourceInitialized += (_, _) =>
                {
                    _dockPending = false;
                    DockRight();
                };
            }
            return;
        }
        Native.DockBottomRight(this, Width, 700, 12);
        ShownAt = DateTime.UtcNow;
    }

    bool _dockPending;

    /// <summary>A file or folder dialog takes the focus without the panel going away.</summary>
    T Modal<T>(Func<T> show)
    {
        _dialog = true;
        try { return show(); }
        finally { _dialog = false; Activate(); }
    }

    async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        UpdateBar.IsEnabled = false;
        var why = await A.InstallUpdate();
        UpdateBar.IsEnabled = true;
        if (why != "") UpdateText.Text = L.T("update.failed") + ": " + why;
    }

    void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        A.Settings.SkipVersion = A.Model.Update;
        A.Settings.Save();
        A.Model.Update = "";
    }

    void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L.T("pick.folder"), InitialDirectory = A.Settings.SaveFolder };
        if (Modal(() => Native.ShowDialog(this, dlg, dlg.Title)) != true) return;
        A.Settings.SaveFolder = dlg.FolderName;
        A.Settings.Save();
        A.Engine.Apply(A.Settings);
        A.Protocols.Apply(A.Settings);
        FolderChanged();
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(A.Settings.SaveFolder);
        Process.Start("explorer.exe", $"\"{A.Settings.SaveFolder}\"");
    }

    void Open_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TransferRecord record)
            MediaHelper.OpenRecord(record);
    }

    async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TransferRecord record) return;
        if (MediaHelper.CopyToClipboard(record.Paths, record.Url, out _, out _, preferText: record.IsReceived) &&
            sender is Button btn && btn.Content is TextBlock tb)
        {
            var prev = tb.Text;
            tb.Text = "\uE73E";
            await Task.Delay(1200);
            tb.Text = prev;
        }
    }
}

/// <summary>A path's last part, for the file chips.</summary>
public sealed class FileName : System.Windows.Data.IValueConverter
{
    public static readonly FileName Instance = new();
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        value is string s ? SendRules.Name(s) : "";
    public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
