// SPDX-License-Identifier: GPL-2.0-only
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace NekoDrop;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>An AirDrop receiver nearby.</summary>
public sealed class Device : Observable
{
    public required string Id { get; init; }
    string _name = "", _model = "", _status = L.T("dev.ready"), _protocol = "airdrop", _address = "";
    double _progress;
    bool _busy;
    /// <summary>
    /// Where the peer was seen, when its protocol reports an address (AirDrop's
    /// link-local IPv6). Id stays the identity; Name is only what is displayed.
    /// </summary>
    public string Address { get => _address; set => Set(ref _address, value); }
    public string Name { get => _name; set { Set(ref _name, value); Raise(nameof(Glyph)); Raise(nameof(DeviceKind)); Raise(nameof(ArtIcon)); Raise(nameof(HasArtIcon)); } }
    public string Model { get => _model; set { Set(ref _model, value); Raise(nameof(Glyph)); Raise(nameof(DeviceKind)); Raise(nameof(ArtIcon)); Raise(nameof(HasArtIcon)); } }
    public string Protocol { get => _protocol; set { Set(ref _protocol, value); Raise(nameof(IsMta)); Raise(nameof(Unsupported)); } }
    /* Android Share (MTA) only: relay pairs AirDrop with MTA, never with LocalSend. */
    public bool IsMta => Protocol == "mta2";
    /// <summary>An MTA v1 phone: recognised, but files go neither way yet (#362, #394).</summary>
    public bool Unsupported => Protocol == "mta1";
    /// <summary>What to show while nothing is being sent.</summary>
    public string IdleStatus => L.T(Stale ? "dev.staleWaiting" : Unsupported ? "dev.mtaV1" : "dev.ready");
    /// <summary>A PC seen through LocalSend ("LocalSend · Windows"), which used to get the phone icon (#365).</summary>
    bool IsPcModel => Model.Contains("Windows", StringComparison.OrdinalIgnoreCase) ||
                      Model.Contains("Linux", StringComparison.OrdinalIgnoreCase) ||
                      Model.Contains("Computer", StringComparison.OrdinalIgnoreCase);
    public string DeviceKind
    {
        get
        {
            if (Model.StartsWith("iMac", StringComparison.OrdinalIgnoreCase) ||
                Model.StartsWith("MacPro", StringComparison.OrdinalIgnoreCase) ||
                Model.StartsWith("Macmini", StringComparison.OrdinalIgnoreCase) ||
                Model.StartsWith("MacStudio", StringComparison.OrdinalIgnoreCase) ||
                Model.Contains("Desktop", StringComparison.OrdinalIgnoreCase) || IsPcModel) return "desktop";
            if (Model.StartsWith("Mac", StringComparison.OrdinalIgnoreCase) ||
                Name.Contains("MacBook", StringComparison.OrdinalIgnoreCase) ||
                Name.Contains("Laptop", StringComparison.OrdinalIgnoreCase)) return "laptop";
            if (Model.StartsWith("iPad", StringComparison.OrdinalIgnoreCase) ||
                Model.Contains("Tablet", StringComparison.OrdinalIgnoreCase) ||
                Model.Contains("Pad", StringComparison.OrdinalIgnoreCase) ||
                Name.Contains("iPad", StringComparison.OrdinalIgnoreCase) ||
                Name.Contains("Pad", StringComparison.OrdinalIgnoreCase)) return "tablet";
            if (Name.Contains("Mac", StringComparison.OrdinalIgnoreCase)) return "laptop";
            return "phone";
        }
    }
    public System.Windows.Media.ImageSource? ArtIcon => Theme.CurrentArt.DeviceIcon(DeviceKind);
    public bool HasArtIcon => ArtIcon is not null;
    public void RefreshThemeArt() { Raise(nameof(ArtIcon)); Raise(nameof(HasArtIcon)); }
    public string Glyph
    {
        get
        {
            if (Model.StartsWith("Mac", StringComparison.OrdinalIgnoreCase) || IsPcModel) return "\uE7F8";
            if (Model.StartsWith("iPad", StringComparison.OrdinalIgnoreCase) ||
                Model.Contains("Tablet", StringComparison.OrdinalIgnoreCase) ||
                Model.Contains("Pad", StringComparison.OrdinalIgnoreCase)) return "\uE70A";
            if (Model.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase)) return "\uE8EA";
            if (Name.Contains("iPad", StringComparison.OrdinalIgnoreCase) ||
                Name.Contains("Pad", StringComparison.OrdinalIgnoreCase)) return "\uE70A";
            if (Name.Contains("Mac", StringComparison.OrdinalIgnoreCase)) return "\uE7F8";
            return "\uE8EA";
        }
    }
    public string Status { get => _status; set => Set(ref _status, value); }
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public bool Busy { get => _busy; set => Set(ref _busy, value); }
    DateTime _staleSince;
    /// <summary>The peer is not being seen right now: the engine withdraws every peer the
    /// moment its browse stops, so removing the entry made the list flash empty when the
    /// panel was reopened; macOS keeps the last list instead. The entry stays on the list,
    /// greyed out, until the peer is seen again or the supervisor's sweep ages it out.
    /// Marking it again restamps the clock, which gives peers kept from an earlier browse
    /// their full grace period once a browse restarts.</summary>
    public bool Stale => _staleSince != default;
    public DateTime StaleSince => _staleSince;
    public void MarkStale()
    {
        var was = _staleSince != default;
        _staleSince = DateTime.UtcNow;
        if (!was) Raise(nameof(Stale));
    }
    public void ClearStale()
    {
        if (_staleSince == default) return;
        _staleSince = default;
        Raise(nameof(Stale));
    }
    bool _confirmCancel;
    /// <summary>Armed to cancel the active transfer on the next click (Option A: auto-disarms on timeout / outside click / Esc).</summary>
    public bool ConfirmCancel { get => _confirmCancel; set => Set(ref _confirmCancel, value); }
    bool _isDefault;
    /// <summary>True when this nearby device matches one of Settings.DefaultDevices.</summary>
    public bool IsDefault { get => _isDefault; set => Set(ref _isDefault, value); }
    /// <summary>True while an active send or receive is running on this device and can be cancelled.</summary>
    public bool CanCancel => (Busy && State is "asking" or "sending" or "finishing") || Ask is { Receiving: true };
    string _state = "";
    /// <summary>What became of the last send: "", asking, sending, sent, declined or failed (colours the radar).</summary>
    public string State { get => _state; set => Set(ref _state, value); }
    Request? _ask;
    /// <summary>This device asks to send to us: answered right under its icon on the radar.</summary>
    public Request? Ask { get => _ask; set => Set(ref _ask, value); }
    /// <summary>Put on the radar only for its request (it was not among the devices found).</summary>
    public bool ForAsk { get; init; }
}

/// <summary>Someone asking to send.</summary>
public sealed class Request : Observable
{
    public required string Id { get; init; }
    public required string Sender { get; init; }
    public required string Model { get; init; }
    public required string What { get; init; }
    /// <summary>
    /// The engine's identity for the sender, when it reports one (LocalSend's
    /// fingerprint, or an AirDrop peer id). Kept apart from the display name.
    /// </summary>
    public string? PeerId { get; set; }
    /// <summary>The sender's network address, when the engine reports one.</summary>
    public string? PeerAddress { get; set; }
    string _status = L.T("req.waiting");
    double _progress;
    bool _receiving;
    public string Status { get => _status; set => Set(ref _status, value); }
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    /// <summary>Accepted, and the files are coming in.</summary>
    public bool Receiving { get => _receiving; set => Set(ref _receiving, value); }
    internal bool ReceiveProgressKnown { get; set; }
    /// <summary>"wants to send 3 photos", for the bubble under the sender's icon.</summary>
    public string Wants => L.F("ask.wants", What);
}

public sealed class AppModel : Observable
{
    public ObservableCollection<Device> Devices { get; } = [];
    public ObservableCollection<Request> Requests { get; } = [];
    public ObservableCollection<string> Files { get; } = [];
    public ObservableCollection<TransferRecord> History { get; } = [];
    /// <summary>Files sent to this PC were saved: the radar's hub turns green for a moment.</summary>
    public event EventHandler? Stored;
    public void RaiseStored() => Stored?.Invoke(this, EventArgs.Empty);
    string _status = L.T("status.connecting"), _detail = "";
    bool _looking, _discoveryBeaconUnavailable, _radioOn, _allow = true, _updatePreview;
    string _air = "service_stopped", _mode = "", _ssid = "", _update = "";
    int _channel;
    public string Status { get => _status; set => Set(ref _status, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public bool Looking { get => _looking; set => Set(ref _looking, value); }
    public bool DiscoveryBeaconUnavailable
    {
        get => _discoveryBeaconUnavailable;
        set => Set(ref _discoveryBeaconUnavailable, value);
    }
    int _contactsOnly;
    /// <summary>
    /// Apple devices nearby that answered without their name or refused this PC's
    /// certificate (the engine's "unwilling"): AirDrop set to Contacts Only. They
    /// are never listed, so the radar says why instead (#205).
    /// </summary>
    public int ContactsOnly { get => _contactsOnly; set => Set(ref _contactsOnly, value); }
    /// <summary>The radio is on and AirDrop listens (the radar's ripples run).</summary>
    public bool RadioOn { get => _radioOn; set => Set(ref _radioOn, value); }
    /// <summary>
    /// What AirDrop is doing, as the design's states: ready, starting, standby
    /// (on demand), off, error, service_stopped, no_adapter, or lan for a LAN-only install.
    /// </summary>
    public string Air { get => _air; set => Set(ref _air, value); }
    /// <summary>concurrent, ondemand or off.</summary>
    public string Mode { get => _mode; set => Set(ref _mode, value); }
    bool _modeChanging;
    public bool ModeChanging { get => _modeChanging; set => Set(ref _modeChanging, value); }
    string _modeNotice = "";
    public string ModeNotice { get => _modeNotice; set => Set(ref _modeNotice, value); }
    bool _radioDeaf;
    /// <summary>The card runs but has not received a single frame (#403).</summary>
    public bool RadioDeaf { get => _radioDeaf; set => Set(ref _radioDeaf, value); }
    public int Channel { get => _channel; set => Set(ref _channel, value); }
    /// <summary>The network nekodrop's own Wi-Fi is on, "" if none.</summary>
    public string Ssid { get => _ssid; set => Set(ref _ssid, value); }
    /// <summary>A newer version found ("" if none), and whether it is a preview.</summary>
    public string Update { get => _update; set => Set(ref _update, value); }
    public bool UpdatePreview { get => _updatePreview; set => Set(ref _updatePreview, value); }
    /// <summary>Receiving allowed (visible to others).</summary>
    public bool Allow { get => _allow; set => Set(ref _allow, value); }
    bool _mtaOn, _mtaRelay;
    /// <summary>Experimental Android Mutual Transmission Alliance (v2 LAN) enabled.</summary>
    public bool MtaOn { get => _mtaOn; set => Set(ref _mtaOn, value); }
    bool _localSendOn;
    public bool LocalSendOn { get => _localSendOn; set => Set(ref _localSendOn, value); }
    bool _xiaomiOn;
    /// <summary>Experimental Xiaomi Share QR receiver is enabled.</summary>
    public bool XiaomiOn { get => _xiaomiOn; set => Set(ref _xiaomiOn, value); }
    bool _quickShareOn, _huaweiShareOn, _otherProtocolOn;
    public bool QuickShareOn { get => _quickShareOn; set => Set(ref _quickShareOn, value); }
    public bool HuaweiShareOn { get => _huaweiShareOn; set => Set(ref _huaweiShareOn, value); }
    public bool OtherProtocolOn { get => _otherProtocolOn; set => Set(ref _otherProtocolOn, value); }
    /// <summary>Experimental Apple &lt;-&gt; Android relay mode enabled.</summary>
    public bool RelayOn { get => _mtaRelay; set => Set(ref _mtaRelay, value); }
}
