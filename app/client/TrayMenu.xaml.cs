// SPDX-License-Identifier: GPL-2.0-only
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace NekoDrop;

/// <summary>
/// The tray icon's menu as the design draws it: open, allow receiving,
/// network mode (a panel beside the menu), Wi-Fi, settings, diagnostic
/// report, quit. It opens at the pointer and closes when it loses focus.
/// </summary>
public partial class TrayMenu : Window
{
    static App A => App.Instance;
    bool _closing;
    IntPtr _trayFlyout;
    readonly System.Windows.Threading.DispatcherTimer _trayWatch = new() { Interval = TimeSpan.FromMilliseconds(100) };

    public TrayMenu()
    {
        InitializeComponent();
        if (App.LanOnly)
        {
            ModeItem.Visibility = Visibility.Collapsed;
            WifiItem.Visibility = Visibility.Collapsed;
        }
        RefreshThemeVisuals();
        AllowItem.Tag = A.Model.Allow ? "" : "";
        AutoAcceptItem.Tag = A.Settings.AutoAcceptMode != "off" ? "" : "";
        Deactivated += (_, _) => Shut();
        SourceInitialized += (_, _) =>
        {
            if (_trayFlyout == IntPtr.Zero) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE);
        };
        _trayWatch.Tick += (_, _) => { if (!IsWindowVisible(_trayFlyout)) Shut(); };
    }

    /// <summary>Shows the menu with its lower right corner at the pointer, inside the work area.</summary>
    public void ShowAt(Point pointer)
    {
        var foreground = GetForegroundWindow();
        var className = new StringBuilder(64);
        GetClassName(foreground, className, className.Capacity);
        if (className.ToString() is "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow") _trayFlyout = foreground;
        Show();
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, Math.Min(pointer.X - ActualWidth + 10, area.Right - ActualWidth));
        // A taskbar at the top of the screen opens the menu downwards (#176).
        var below = pointer.Y < area.Top + area.Height / 2;
        Top = Math.Max(area.Top, Math.Min(below ? pointer.Y - 10 : pointer.Y - ActualHeight + 10, area.Bottom - ActualHeight));
        if (_trayFlyout == IntPtr.Zero)
        {
            SetForegroundWindow(new WindowInteropHelper(this).Handle);
            Activate();
        }
        else _trayWatch.Start();
    }

    internal void Shut()
    {
        if (_closing) return;
        _closing = true;
        _trayWatch.Stop();
        Close();
    }

    const int GWL_EXSTYLE = -20;
    const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hwnd);

    /// <summary>Refreshes theme-driven shadow, brand mark, custom art and highlight styling.</summary>
    public void RefreshThemeVisuals()
    {
        var theme = Theme.Current;
        var brandArt = Theme.CurrentArt.BrandMark;
        ModeShadow.Opacity = 0.2 * theme.ShadowScale;
        MenuShadow.Opacity = 0.2 * theme.ShadowScale;
        OpenBrandArt.Source = brandArt;
        OpenBrandArt.Visibility = brandArt is not null ? Visibility.Visible : Visibility.Collapsed;
        OpenAirMark.Visibility = brandArt is null && !theme.UseCatMark ? Visibility.Visible : Visibility.Collapsed;
        OpenCatMark.Visibility = brandArt is null && theme.UseCatMark ? Visibility.Visible : Visibility.Collapsed;
        OpenItem.SetResourceReference(BackgroundProperty, "TrayOpenItemBg");
    }

    /// <summary>Opens the network mode panel (also for --snapshot).</summary>
    internal void OpenModes() { if (ModeHost.Visibility != Visibility.Visible) Mode_Click(this, new RoutedEventArgs()); }

    void Mode_Click(object sender, RoutedEventArgs e)
    {
        var open = ModeHost.Visibility != Visibility.Visible;
        var right = Left + ActualWidth;
        ModeHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ModeItem.SetResourceReference(BackgroundProperty, open ? "AccentSubtle" : "Transparent");
        if (open) BuildModes();
        // The panel opens to the left: keep the menu where it was.
        UpdateLayout();
        Left = right - ActualWidth;
    }

    void BuildModes()
    {
        ModeList.Children.Clear();
        var shown = A.QuickModes.Requested ?? A.Model.Mode;
        foreach (var (key, text) in new[] { ("concurrent", L.T("mode.concurrent.short")), ("ondemand", L.T("mode.ondemand.short")), ("off", L.T("mode.off.short")) })
        {
            var chosen = shown == key;
            var dot = new Grid { Width = 12, Height = 12, Margin = new Thickness(0, 2, 8, 0), VerticalAlignment = VerticalAlignment.Top };
            var ring = new Ellipse { StrokeThickness = 1.5 };
            ring.SetResourceReference(Shape.StrokeProperty, chosen ? "Accent" : "Text3");
            dot.Children.Add(ring);
            if (chosen)
            {
                var fill = new Ellipse { Width = 6, Height = 6 };
                fill.SetResourceReference(Shape.FillProperty, "Accent");
                dot.Children.Add(fill);
            }
            var label = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            if (chosen) { label.FontWeight = FontWeights.SemiBold; label.SetResourceReference(TextBlock.ForegroundProperty, "Accent"); }
            var row = new DockPanel();
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);
            row.Children.Add(label);
            var b = new Button { Content = row, Margin = new Thickness(0, 0, 0, 2) };
            b.SetResourceReference(StyleProperty, "TrayMenuItem");
            b.SetResourceReference(BackgroundProperty, chosen ? "AccentSubtle" : "Transparent");
            b.Tag = null;
            b.Click += (_, _) => { A.QuickModes.Select(key); Shut(); };
            ModeList.Children.Add(b);
        }
    }

    void Open_Click(object sender, RoutedEventArgs e) { Shut(); A.ShowWindow(); }
    void Allow_Click(object sender, RoutedEventArgs e) { Shut(); A.SetDiscoverable(!A.Model.Allow); }
    void AutoAccept_Click(object sender, RoutedEventArgs e) { Shut(); A.SetAutoAccept(A.Settings.AutoAcceptMode == "off" ? "everyone" : "off"); }
    void Wifi_Click(object sender, RoutedEventArgs e) { Shut(); A.ShowWifi(); }
    void Settings_Click(object sender, RoutedEventArgs e) { Shut(); A.ShowSettings("general"); }
    void Report_Click(object sender, RoutedEventArgs e) { Shut(); App.RunReport(); }
    void Quit_Click(object sender, RoutedEventArgs e) { Shut(); A.QuitApp(); }
}
