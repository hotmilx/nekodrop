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

    void SyncMtaRadioYield()
    {
        var needsMtaRelay = _relayTo.Values.Any(r => r.Protocol == RelayEnd.Mta);
        Protocols.SetRadioYield(RelayEnd.Mta, _airDropActive.Count > 0 && !needsMtaRelay);
        Protocols.SetRadioYield(QuickShareEngine.Protocol, _airDropActive.Count > 0);
        foreach (var module in Plugins.Engines.Where(e =>
                     e.Manifest.Has(PluginPermissions.Bluetooth) || e.Manifest.HasCapability(PluginCapabilities.RadioYield)))
            Protocols.SetRadioYield(module.Protocol, _airDropActive.Count > 0);
    }

    public List<RelayRule> RelayRules => Relay.Load(Settings.RelayRules);
    /// <summary>The rules that work now, or none while the relay is off.</summary>
    public List<RelayRule> WorkingRelayRules => Settings.RelayOn ? Relay.Working(RelayRules, Settings) : [];

    List<DefaultTarget> _defaultTargets = [];
    /// <summary>User-pinned default send devices across all protocols.</summary>
    public IReadOnlyList<DefaultTarget> DefaultTargets => _defaultTargets;
    public event Action? DefaultTargetsChanged;

    public bool IsDefaultDevice(Device d) => DefaultDevices.Contains(_defaultTargets, d);

    public bool ToggleDefaultDevice(Device d)
    {
        var list = DefaultDevices.Load(Settings.DefaultDevices);
        var added = DefaultDevices.Toggle(list, d);
        Settings.DefaultDevices = DefaultDevices.Save(list);
        Settings.Save();
        ReloadDefaultTargets();
        return added;
    }

    public void SetDefaultTargets(IEnumerable<DefaultTarget> targets)
    {
        Settings.DefaultDevices = DefaultDevices.Save(targets);
        Settings.Save();
        ReloadDefaultTargets();
    }

    public void ReloadDefaultTargets()
    {
        _defaultTargets = DefaultDevices.Load(Settings.DefaultDevices);
        foreach (var d in Model.Devices) d.IsDefault = IsDefaultDevice(d);
        DefaultTargetsChanged?.Invoke();
    }

    void AttachDefaultDeviceSync()
    {
        ReloadDefaultTargets();
        Model.Devices.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null)
                foreach (Device d in e.OldItems) d.PropertyChanged -= OnDeviceIdentityChanged;
            if (e.NewItems is not null)
                foreach (Device d in e.NewItems)
                {
                    d.IsDefault = IsDefaultDevice(d);
                    d.PropertyChanged += OnDeviceIdentityChanged;
                }
        };
    }

    void OnDeviceIdentityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is Device d && e.PropertyName is nameof(Device.Name) or nameof(Device.Protocol))
            d.IsDefault = IsDefaultDevice(d);
    }

    /// <summary>Builds a theme-aware right-click context menu for toggling a device's default-send status.</summary>
    public System.Windows.Controls.ContextMenu CreateDeviceContextMenu(Device d)
    {
        var isDefault = IsDefaultDevice(d);
        var item = new System.Windows.Controls.MenuItem
        {
            Header = L.T(isDefault ? "def.unsetMenu" : "def.setMenu"),
            Icon = new System.Windows.Controls.TextBlock
            {
                Text = isDefault ? "\uE734" : "\uE735",
                FontFamily = (System.Windows.Media.FontFamily)Resources["IconFont"],
                FontSize = 12,
                Foreground = (System.Windows.Media.Brush)Resources[isDefault ? "Text2" : "Accent"],
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
        };
        if (Resources["WinMenuItem"] is Style itemStyle) item.Style = itemStyle;
        item.Click += (_, _) => ToggleDefaultDevice(d);
        var menu = new System.Windows.Controls.ContextMenu();
        if (Resources["WinContextMenu"] is Style menuStyle) menu.Style = menuStyle;
        menu.Items.Add(item);
        return menu;
    }

    /// <summary>Look for devices of one protocol (wakes Apple devices for AirDrop).</summary>
    public void LookOn(string protocol)
    {
        switch (protocol)
        {
            case RelayEnd.Mta:
            case RelayEnd.LocalSend: Protocols.Look(protocol, true); break;
            default: Service.Wake(); LookForAirDrop(true); break;
        }
    }
}
