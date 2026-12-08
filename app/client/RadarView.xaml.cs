// SPDX-License-Identifier: GPL-2.0-only
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace NekoDrop;

/// <summary>
/// Nearby AirDrop receivers, shared by the main window and the send window:
/// a radar (this PC in the middle, devices on a ring around it) or a list,
/// and in their place what keeps AirDrop from running and what to do about it.
/// A click on a device sends the chosen files; files dropped on a device are
/// sent to it.
///
/// Everything round is placed from one RadarGeometry, and every ripple
/// scales about its own center from a transparent start, so nothing on the
/// radar can come loose from the middle.
/// </summary>
public partial class RadarView : UserControl
{
    static App A => App.Instance;

    readonly Ellipse _inner = Ring(), _orbit = Ring();
    readonly Ellipse[] _ripples = [NewRipple(), NewRipple()];
    readonly Grid _hub = new();
    readonly Ellipse _hubSpinner = new() { StrokeThickness = 2.5, StrokeDashArray = [2.4, 2.4], Visibility = Visibility.Collapsed };
    readonly TextBlock _hubLabel = new();
    // Around this PC while files come in: the receiving progress.
    readonly ProgressRing _hubRing = new() { Thickness = 3, Margin = new Thickness(-5), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    readonly HashSet<Request> _watched = [];
    readonly Ellipse _hubDisc = new() { StrokeThickness = 1.5 };
    readonly TextBlock _hubIcon = new() { RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1) };
    // Framed themes: the black cat stands for this PC; custom theme packs can supply an image via art.hubIcon.
    readonly CatMark _hubCat = new() { Width = 40, Height = 40, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    readonly Image _hubArt = new() { Width = 36, Height = 36, Stretch = Stretch.Uniform, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    // A green ring that leaves this PC once when files arrive.
    readonly Ellipse _hubWave = new() { StrokeThickness = 2, Opacity = 0, IsHitTestVisible = false, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1) };
    System.Windows.Threading.DispatcherTimer? _doneTimer;
    // A soft light behind the hub that breathes while AirDrop listens.
    readonly Ellipse _halo = new() { RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1), Opacity = 0 };
    bool _rippling, _breathing, _hintShown;
    Device? _armed;
    Window? _host;
    readonly System.Windows.Threading.DispatcherTimer _armTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    public RadarView()
    {
        InitializeComponent();
        _armTimer.Tick += (_, _) => DisarmCancel();
        foreach (var r in _ripples) Rings.Children.Add(r);
        Rings.Children.Add(_halo);
        Rings.Children.Add(_orbit);
        Rings.Children.Add(_inner);
        BuildHub();
        Rings.Children.Add(_hub);
        Rings.Children.Add(_hubLabel);

        RadarItems.ItemsSource = A.Model.Devices;
        ListItems.ItemsSource = A.Model.Devices;
        GridItems.ItemsSource = A.Model.Devices;
        // Only the views chosen in Setup are offered; with one there is nothing to switch.
        RadarChoice.Visibility = Modules.Has(Modules.ViewRadar) ? Visibility.Visible : Visibility.Collapsed;
        ListChoice.Visibility = Modules.Has(Modules.ViewList) ? Visibility.Visible : Visibility.Collapsed;
        GridChoice.Visibility = Modules.Has(Modules.ViewGrid) ? Visibility.Visible : Visibility.Collapsed;
        ViewSwitch.Visibility = Modules.InstalledViews.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        (Modules.ResolveView(A.Settings.DeviceView) switch { "list" => ListChoice, "grid" => GridChoice, _ => RadarChoice }).IsChecked = true;

        Loaded += (_, _) =>
        {
            A.Model.Devices.CollectionChanged += OnDevices;
            A.Model.PropertyChanged += OnModel;
            A.Model.Requests.CollectionChanged += OnRequests;
            A.Model.Stored += OnStored;
            _host = Window.GetWindow(this);
            if (_host is not null)
            {
                _host.PreviewMouseLeftButtonDown += OnHostPreviewMouseLeftButtonDown;
                _host.PreviewMouseRightButtonDown += OnHostPreviewMouseRightButtonDown;
                _host.PreviewKeyDown += OnHostPreviewKeyDown;
            }
            Update();
            OnRequests(null, null);
        };
        Unloaded += (_, _) =>
        {
            A.Model.Devices.CollectionChanged -= OnDevices;
            A.Model.PropertyChanged -= OnModel;
            A.Model.Requests.CollectionChanged -= OnRequests;
            A.Model.Stored -= OnStored;
            if (_host is not null)
            {
                _host.PreviewMouseLeftButtonDown -= OnHostPreviewMouseLeftButtonDown;
                _host.PreviewMouseRightButtonDown -= OnHostPreviewMouseRightButtonDown;
                _host.PreviewKeyDown -= OnHostPreviewKeyDown;
                _host = null;
            }
            DisarmCancel();
            foreach (var r in _watched) r.PropertyChanged -= OnRequest;
            _watched.Clear();
            Ripple(false);
            Breathe(false);
            Spin(false);
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) DisarmCancel(); Update(); };
    }

    /// <summary>The send window's smaller heading.</summary>
    public bool Compact { set => Heading.FontSize = value ? 13 : 14; }

    /// <summary>
    /// The Finder window: no "Nearby devices" heading and never the radar, just the
    /// macOS AirDrop grid. The chosen view stays as it was saved for the panel.
    /// </summary>
    public bool FinderMode
    {
        set
        {
            if (!value) return;
            _finder = true;
            // The window is rounded by Windows; the card inside it reaches the bottom
            // edge, so its own bottom corners stay square and only the top ones round.
            // The Finder card fills the window: no rounding and no frame of its own.
            Stage.CornerRadius = new CornerRadius(0);
            Stage.BorderThickness = new Thickness(0);
            Header.Visibility = Visibility.Collapsed;
            GridChoice.IsChecked = true;
            Update();
        }
    }

    bool _finder;

    static Ellipse Ring() => new() { StrokeThickness = 1, Fill = Brushes.Transparent };

    static Ellipse NewRipple() => new()
    {
        StrokeThickness = 1.5,
        Opacity = 0, // invisible until its animation starts
        RenderTransformOrigin = new Point(0.5, 0.5),
        RenderTransform = new ScaleTransform(0.26, 0.26),
    };

    void BuildHub()
    {
        _hub.Width = _hub.Height = RadarGeometry.Hub;
        var disc = _hubDisc;
        var icon = _hubIcon;
        icon.FontSize = 20;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        HubLook(false);
        _hubSpinner.SetResourceReference(Shape.StrokeProperty, "Accent");
        _halo.SetResourceReference(Shape.FillProperty, "AccentSubtle");
        _hubSpinner.RenderTransformOrigin = new Point(0.5, 0.5);
        _hubSpinner.RenderTransform = new RotateTransform();
        _hub.Children.Add(disc);
        _hub.Children.Add(_hubSpinner);
        _hubRing.SetResourceReference(ProgressRing.StrokeProperty, "Sending");
        _hubRing.SetResourceReference(ProgressRing.TrackProperty, "Border");
        _hub.Children.Add(_hubRing);
        _hubWave.SetResourceReference(Shape.StrokeProperty, "Success");
        _hub.Children.Add(_hubWave);
        _hub.Children.Add(icon);
        _hub.Children.Add(_hubCat);
        _hub.Children.Add(_hubArt);
        _hubLabel.Text = L.T("radar.thisPc");
        _hubLabel.FontSize = 11;
        _hubLabel.FontWeight = FontWeights.Medium;
        _hubLabel.TextAlignment = TextAlignment.Center;
        _hubLabel.Width = 120;
        _hubLabel.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
        foreach (var e in new[] { _inner, _orbit }) e.SetResourceReference(Shape.StrokeProperty, "Border");
        _orbit.Opacity = 1;
        _inner.Opacity = 1;
        foreach (var r in _ripples) r.SetResourceReference(Shape.StrokeProperty, "Accent");
    }

    /// <summary>This PC's icon: as set in the settings, or a laptop when Windows reports a battery.</summary>
    static bool HubLaptop() => A.Settings.HubIcon switch
    {
        "laptop" => true,
        "desktop" => false,
        _ => !System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery),
    };

    void OnDevices(object? s, NotifyCollectionChangedEventArgs e) => Update();

    void OnRequests(object? s, NotifyCollectionChangedEventArgs? e)
    {
        foreach (var r in A.Model.Requests) if (_watched.Add(r)) r.PropertyChanged += OnRequest;
        foreach (var r in _watched.Where(r => !A.Model.Requests.Contains(r)).ToList()) { r.PropertyChanged -= OnRequest; _watched.Remove(r); }
        HubReceiving();
    }

    void OnRequest(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Request.Receiving) or nameof(Request.Progress)) Dispatcher.BeginInvoke(HubReceiving);
    }

    /// <summary>Refreshes theme-dependent hub visuals, custom art and radar overlay after live theme switch.</summary>
    public void RefreshThemeVisuals()
    {
        HubLook(_doneTimer is { IsEnabled: true });
        if (RadarOverlayRect is not null)
        {
            var ov = Theme.CurrentArt.RadarOverlay;
            RadarOverlayRect.Fill = ov;
            RadarOverlayRect.Visibility = ov is not null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>This PC as usual (accent, laptop or desktop), custom art icon, cat mark, or done receiving (green check).</summary>
    void HubLook(bool done)
    {
        _hubIcon.Text = done ? "" : HubLaptop() ? "" : ""; // a check, a laptop or a desktop monitor
        _hubIcon.SetResourceReference(TextBlock.ForegroundProperty, done ? "Success" : "Accent");
        var customHub = !done ? Theme.CurrentArt.HubIcon : null;
        var cat = customHub is null && Theme.Current.UseCatMark && !done;
        _hubArt.Source = customHub;
        _hubArt.Visibility = customHub is not null ? Visibility.Visible : Visibility.Collapsed;
        _hubCat.Visibility = cat ? Visibility.Visible : Visibility.Collapsed;
        _hubIcon.Visibility = (customHub is not null || cat) ? Visibility.Collapsed : Visibility.Visible;
        _hubDisc.SetResourceReference(Shape.StrokeProperty, done ? "Success" : (cat || customHub is not null) ? "Frame" : "Accent");
        _hubDisc.SetResourceReference(Shape.FillProperty, done ? "SuccessBg" : (cat || customHub is not null) ? "DialogSurface" : "AccentSubtle");
        _hubDisc.StrokeThickness = done ? 2.5 : 1.5;
    }

    /// <summary>Files sent to this PC are saved: green with a check mark for three seconds.</summary>
    void OnStored(object? s, EventArgs e) => Dispatcher.Invoke(() =>
    {
        _hubRing.Visibility = Visibility.Collapsed;
        HubLook(true);
        Motion.Pop(_hub);
        if (!Motion.Reduced)
        {
            var ease = new FluentEase();
            var icon = (ScaleTransform)_hubIcon.RenderTransform;
            _hubIcon.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
            icon.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.5, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
            icon.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.5, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
            var wave = (ScaleTransform)_hubWave.RenderTransform;
            var t = TimeSpan.FromMilliseconds(700);
            wave.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 1.8, t) { EasingFunction = ease });
            wave.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 1.8, t) { EasingFunction = ease });
            _hubWave.BeginAnimation(OpacityProperty, new DoubleAnimation(0.7, 0, t));
        }
        _doneTimer?.Stop();
        _doneTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _doneTimer.Tick += (_, _) => { _doneTimer!.Stop(); HubLook(false); HubReceiving(); };
        _doneTimer.Start();
    });

    /// <summary>This PC turns a progress ring while it receives (the first transfer under way).</summary>
    void HubReceiving()
    {
        var r = A.Model.Requests.FirstOrDefault(x => x.Receiving);
        _hubRing.Visibility = r is null ? Visibility.Collapsed : Visibility.Visible;
        if (r is not null) _hubRing.Progress = r.Progress;
    }

    void OnModel(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppModel.Air) or nameof(AppModel.Detail) or
            nameof(AppModel.DiscoveryBeaconUnavailable) or nameof(AppModel.RadioDeaf) or nameof(AppModel.ContactsOnly) or nameof(AppModel.MtaOn) or nameof(AppModel.RelayOn) or nameof(AppModel.LocalSendOn) or nameof(AppModel.XiaomiOn)) Update();
    }

    void View_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        // The Finder window forces the grid; that must not overwrite the panel's choice.
        if (!_finder)
        {
            A.Settings.DeviceView = ListChoice.IsChecked == true ? "list" : GridChoice.IsChecked == true ? "grid" : "radar";
            A.Settings.Save();
        }
        Update();
        Motion.FadeIn(ListChoice.IsChecked == true ? ListLayer : GridChoice.IsChecked == true ? GridLayer : RadarLayer, 8);
    }

    /// <summary>More devices than the radar holds always show as the list.</summary>
    bool ShowList => !_finder && (ListChoice.IsChecked == true || A.Model.Devices.Count > RadarGeometry.MaxOnRadar);

    /// <summary>The macOS-style grid, only when picked by hand.</summary>
    bool ShowGrid => GridChoice.IsChecked == true;

    void Update()
    {
        var air = A.Model.Air;
        var none = A.Model.Devices.Count == 0;
        var mtaActive = A.Model.MtaOn || A.Model.LocalSendOn || A.Model.XiaomiOn ||
            A.Model.QuickShareOn || A.Model.HuaweiShareOn || A.Model.OtherProtocolOn; /* LAN sharing works without the radio */
        var ready = air is "ready" or "lan" || (mtaActive && !none);
        var blocked = !mtaActive && air is "off" or "error" or "service_stopped" or "no_adapter";
        // The list shows devices only; every other state is drawn on the radar.
        var list = !blocked && ready && !none && ShowList;
        var grid = !blocked && !list && ShowGrid;

        Blocked.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        RadarLayer.Visibility = !blocked && !list && !grid ? Visibility.Visible : Visibility.Collapsed;
        ListLayer.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        GridLayer.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        RadarChoice.IsEnabled = A.Model.Devices.Count <= RadarGeometry.MaxOnRadar;
        RadarItems.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        if (grid) UpdateIdentity();
        GridEmpty.Visibility = grid && none ? Visibility.Visible : Visibility.Collapsed;
        if (air == "lan")
        {
            AirDropFooter.Visibility = Visibility.Collapsed;
            GridEmpty.Text = L.T(A.Model.LocalSendOn ? "radar.lanHint" : "radar.looking");
        }

        if (blocked) ShowBlocked(air);

        // Below the hub: looking (no device yet), standby, starting.
        string title = "", text = "", button = "";
        if (air == "lan" && none && A.Model.LocalSendOn)
        {
            title = L.T("radar.looking");
            text = L.T("radar.lanHint");
        }
        else if (air == "ready" && none)
        {
            title = L.T("radar.looking");
            text = L.T(A.Model.RadioDeaf ? "radar.deaf" : A.Model.ContactsOnly > 0 ? "radar.contactsOnly"
                : A.Model.DiscoveryBeaconUnavailable ? "radar.noBeacon" : "radar.lookingHint");
        }
        else if (air == "standby") { text = L.T("radar.standby"); button = L.T("radar.wake"); }
        else if (air == "starting") { text = L.T("status.starting"); }
        HintTitle.Text = title;
        HintTitle.Visibility = title == "" ? Visibility.Collapsed : Visibility.Visible;
        HintText.Text = text;
        HintText.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
        HintText.FontSize = title == "" ? 13 : 12;
        HintButton.Content = button;
        HintButton.Visibility = button == "" ? Visibility.Collapsed : Visibility.Visible;
        var hint = title != "" || text != "";
        Hint.Visibility = hint && !blocked ? Visibility.Visible : Visibility.Collapsed;
        if (hint != _hintShown) { _hintShown = hint; Place(new Size(RadarLayer.ActualWidth, RadarLayer.ActualHeight)); }

        // Rings are dashed on standby; the hub's dashed ring turns while starting.
        var dash = air == "standby" ? new DoubleCollection { 4, 4 } : null;
        foreach (var ring in new[] { _inner, _orbit }) ring.StrokeDashArray = dash;
        var visible = IsVisible && !blocked && !list && !grid;
        Ripple(air == "ready" && visible && !Motion.Reduced);
        Breathe(air == "ready" && visible && !Motion.Reduced);
        Spin(air == "starting" && visible);
    }

    void ShowBlocked(string air)
    {
        var (glyph, brush, title, text, action, report) = air switch
        {
            "off" => ("\uE7E8", "Text3", L.T("status.off"), L.T("radar.offHint"), L.T("radar.turnOn"), false),
            "error" => ("\uE783", "Error", L.T("status.error"), A.Model.Detail, L.T("radar.retry"), true),
            "service_stopped" => ("\uE783", "Error", L.T("status.noService"), L.T("radar.serviceHint"), L.T("radar.startService"), true),
            _ => ("\uE701", "Warn", L.T("radar.noCard"), L.T("radar.noCardHint"), L.T("radar.chooseCard"), false),
        };
        BlockedGlyph.Text = glyph;
        BlockedGlyph.SetResourceReference(TextBlock.ForegroundProperty, brush);
        BlockedTitle.Text = title;
        BlockedText.Text = text;
        BlockedText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        BlockedAction.Content = action;
        BlockedReport.Visibility = report ? Visibility.Visible : Visibility.Collapsed;
    }

    void BlockedAction_Click(object sender, RoutedEventArgs e)
    {
        switch (A.Model.Air)
        {
            case "off": A.QuickModes.Select("concurrent"); break;
            case "error": A.Service.Wake(retry: true); break;
            case "service_stopped": App.StartService(); break;
            default: A.ShowSettings("hardware"); break;
        }
    }

    void HintButton_Click(object sender, RoutedEventArgs e) => A.Service.Wake();
    void Accept_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string id) A.Answer(id, true); }
    void Decline_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string id) A.Answer(id, false); }
    void Report_Click(object sender, RoutedEventArgs e) => App.RunReport();

    void RadarLayer_SizeChanged(object sender, SizeChangedEventArgs e) => Place(e.NewSize);

    void Place(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0) return;
        // A hint below the hub lifts it to 40 % of the height, clear of the text.
        var g = RadarGeometry.For(size);
        var center = _hintShown ? new Point(g.Center.X, size.Height * 0.40) : g.Center;
        void Circle(FrameworkElement el, double r)
        {
            el.Width = el.Height = 2 * r;
            Canvas.SetLeft(el, center.X - r);
            Canvas.SetTop(el, center.Y - r);
        }
        Circle(_inner, g.Inner);
        Circle(_orbit, g.Orbit);
        foreach (var r in _ripples) Circle(r, g.Outer);
        Circle(_hub, RadarGeometry.Hub / 2);
        Canvas.SetLeft(_hubLabel, center.X - _hubLabel.Width / 2);
        Canvas.SetTop(_hubLabel, center.Y + RadarGeometry.Hub / 2 + 9); // clear of the receiving ring
        Circle(_halo, RadarGeometry.Hub / 2 + 14);
    }

    /// <summary>
    /// The hub's halo swells and fades, and the guide rings brighten with it:
    /// a slow breath (1.8 s each way) while AirDrop listens.
    /// </summary>
    void Breathe(bool on)
    {
        if (on == _breathing) return;
        _breathing = on;
        var scale = (ScaleTransform)_halo.RenderTransform;
        if (!on)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _halo.BeginAnimation(OpacityProperty, null);
            foreach (var ring in new[] { _inner, _orbit }) ring.BeginAnimation(OpacityProperty, null);
            _halo.Opacity = 0;
            return;
        }
        var half = TimeSpan.FromSeconds(1.8);
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        DoubleAnimation Breath(double from, double to) =>
            new(from, to, half) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Breath(0.86, 1.14));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Breath(0.86, 1.14));
        _halo.BeginAnimation(OpacityProperty, Breath(0.95, 0.35));
        foreach (var ring in new[] { _inner, _orbit }) ring.BeginAnimation(OpacityProperty, Breath(0.65, 1));
    }

    /// <summary>
    /// Two rings that grow from the hub and fade, half a period apart. Each
    /// starts transparent and small, so the second one shows nothing during
    /// its delay.
    /// </summary>
    void Ripple(bool on)
    {
        if (on == _rippling) return;
        _rippling = on;
        var period = TimeSpan.FromSeconds(2.8);
        for (var i = 0; i < _ripples.Length; i++)
        {
            var r = _ripples[i];
            var scale = (ScaleTransform)r.RenderTransform;
            if (!on)
            {
                r.BeginAnimation(OpacityProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                r.Opacity = 0;
                continue;
            }
            var delay = TimeSpan.FromTicks(period.Ticks * i / _ripples.Length);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            DoubleAnimation Grow() => new(0.26, 1, period)
            {
                BeginTime = delay, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease,
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Grow());
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Grow());
            r.BeginAnimation(OpacityProperty, new DoubleAnimation(0.26, 0, period)
            {
                BeginTime = delay, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease,
            });
        }
    }

    void Spin(bool on)
    {
        _hubSpinner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        var turn = (RotateTransform)_hubSpinner.RenderTransform;
        turn.BeginAnimation(RotateTransform.AngleProperty, on && !Motion.Reduced
            ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever }
            : null);
    }

    // ---------------------------------------------------------------- sending

    void ArmCancel(Device d)
    {
        if (_armed is not null && !ReferenceEquals(_armed, d)) _armed.ConfirmCancel = false;
        _armed = d;
        d.ConfirmCancel = true;
        _armTimer.Stop();
        _armTimer.Start();
    }

    void DisarmCancel()
    {
        _armTimer.Stop();
        if (_armed is null) return;
        _armed.ConfirmCancel = false;
        _armed = null;
    }

    bool HandleTransferCancelClick(Device d)
    {
        if (!d.CanCancel) return false;
        if (d.ConfirmCancel)
        {
            DisarmCancel();
            A.CancelTransfer(d);
        }
        else
        {
            ArmCancel(d);
        }
        return true;
    }

    void OnHostPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_armed is null) return;
        for (var cur = e.OriginalSource as DependencyObject; cur is not null;
             cur = cur is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur))
            if (cur is FrameworkElement fe && ReferenceEquals(fe.Tag, _armed))
                return;
        DisarmCancel();
    }

    void OnHostPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_armed is null) return;
        DisarmCancel();
        e.Handled = true;
    }

    void OnHostPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_armed is null || e.Key != Key.Escape) return;
        DisarmCancel();
        e.Handled = true;
    }

    /// <summary>A file dropped on a tile by the Finder window, which owns the drop target.</summary>
    internal void DropFiles(Device d, string[] files) => A.SendDropped(d, files);

    void Node_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Device d) return;
        if (HandleTransferCancelClick(d)) return;
        DisarmCancel();
        Send(d, null);
    }

    /// <summary>A tile in the grid: the same click-to-send as a radar node.</summary>
    void Tile_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Device d) return;
        if (HandleTransferCancelClick(d)) return;
        DisarmCancel();
        Send(d, null);
        e.Handled = true;
    }

    /// <summary>The identity row of the grid: the name this PC advertises, and who can find it.</summary>
    void UpdateIdentity()
    {
        var name = string.IsNullOrWhiteSpace(A.Settings.DeviceName) ? Environment.MachineName : A.Settings.DeviceName.Trim();
        IdentityName.Text = name;
        IdentityMark.Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?";
        if (!App.LanOnly) UpdateDiscover();
    }

    /// <summary>Everyone, Contacts Only or Off: the three states of the footer link.</summary>
    static string CurrentReceive() =>
        !A.Model.Allow ? "off" : A.Settings.Receive == "contacts" && AppleIdentity.InUse ? "contacts" : "everyone";

    void UpdateDiscover() => DiscoverButton.Content = L.T(CurrentReceive() switch
    {
        "contacts" => "aid.contacts",
        "off" => "airdrop.off",
        _ => "recv.everyone",
    });

    /// <summary>The footer link picks who may send to this PC, without opening Settings.</summary>
    void Discover_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        if (Application.Current.TryFindResource("WinContextMenu") is Style menuStyle) menu.Style = menuStyle;
        void Add(string key, string mode)
        {
            var item = new MenuItem { Header = L.T(key), IsCheckable = true, IsChecked = CurrentReceive() == mode };
            if (Application.Current.TryFindResource("WinMenuItem") is Style itemStyle) item.Style = itemStyle;
            item.Click += (_, _) => { A.SetReceive(mode); UpdateDiscover(); };
            menu.Items.Add(item);
        }
        Add("recv.everyone", "everyone");
        Add("aid.contacts", "contacts");
        Add("airdrop.off", "off");
        menu.PlacementTarget = DiscoverButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    void ListRow_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Device d) return;
        if (!HandleTransferCancelClick(d)) return;
        e.Handled = true;
    }

    void Node_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not Device d || d.ForAsk) return;
        var menu = A.CreateDeviceContextMenu(d);
        menu.PlacementTarget = fe;
        menu.IsOpen = true;
        e.Handled = true;
    }

    void Node_DragEnter(object sender, DragEventArgs e) => Highlight(sender, Accepts(sender, e));
    void Node_DragLeave(object sender, DragEventArgs e) => Highlight(sender, false);

    void Node_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = Accepts(sender, e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Node_Drop(object sender, DragEventArgs e)
    {
        Highlight(sender, false);
        // Handled: the window's own drop handler would add the files to the list as well.
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is Device d && DropData.ExtractForSend(e.Data) is { Length: > 0 } files)
            Send(d, files);
    }

    static bool Accepts(object sender, DragEventArgs e) =>
        DropData.CanDrop(e.Data) && (sender as FrameworkElement)?.Tag is Device { Busy: false, Stale: false };

    /// <summary>Files dropped on a device go to it alone; a click sends the files in the list (or asks for some).</summary>
    void Send(Device d, string[]? dropped)
    {
        if (d.Busy ||
            d.Stale && !XiaomiLyraShareEngine.IsPeer(d.Id)) return;
        var files = A.Model.Files;
        if (dropped is { Length: > 0 })
        {
            files.Clear();
            foreach (var f in dropped) files.Add(f);
        }
        if (files.Count == 0)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = L.T("pick.files") };
            var owner = Window.GetWindow(this);
            if (owner is null || Native.ShowDialog(owner, dlg, dlg.Title) != true) return;
            foreach (var f in dlg.FileNames) files.Add(f);
        }
        A.SendTo(d);
    }

    /// <summary>A file dragged over a device: it grows a little, with an accent halo (radar) or outline (list).</summary>
    static void Highlight(object sender, bool on)
    {
        if (sender is not FrameworkElement root) return;
        if (root is Border row)
        {
            row.SetResourceReference(Border.BorderBrushProperty, on ? "Accent" : "Frame");
            return;
        }
        // A grid tile: accent the circle and lift it a little, no glow behind it.
        if (Find(root, "tileDisc") is Ellipse tileDisc)
        {
            tileDisc.SetResourceReference(Shape.StrokeProperty, on ? "Accent" : "Border");
            tileDisc.SetResourceReference(Shape.StrokeThicknessProperty, on ? 2.0 : 1.0);
            return;
        }
        if (Find(root, "Glow") is UIElement glow) glow.Visibility = on ? Visibility.Visible : Visibility.Hidden;
        if (Find(root, "Disc") is Ellipse disc) disc.SetResourceReference(Shape.StrokeProperty, on ? "Accent" : "BorderStrong");
        if (root.RenderTransform is TransformGroup { Children: [ScaleTransform grow, ..] })
        {
            var to = on ? 1.09 : 1.0;
            grow.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(150)));
            grow.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(150)));
        }
    }

    static FrameworkElement? Find(DependencyObject root, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Name == name) return fe;
            if (Find(child, name) is { } found) return found;
        }
        return null;
    }
}
