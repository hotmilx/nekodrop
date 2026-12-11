// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop.Service;

/// <summary>
/// Intel: one daemon (nekodrop-radio.exe, iwxradio) for every family; the
/// family differences are the card's capabilities and --family.
/// </summary>
public sealed class IntelBackend : IVendorBackend
{
    public RadioVendor Vendor => RadioVendor.Intel;
    public string VendorId => "8086";
    public IReadOnlyList<IChipModule> Chips { get; } = [new IwxChip()];

    public IReadOnlyList<string> BuildArgs(IChipModule chip, RadioStart s)
    {
        var args = new List<string> { s.Channel.ToString(), "--width", s.Width.ToString() };
        if (!string.IsNullOrEmpty(s.Country)) args.AddRange(["--country", s.Country]);
        if (s.StaConf is not null) args.AddRange(["--sta-config", s.StaConf]);
        var caps = s.Profile.Capabilities;
        var supported = chip.Supported(s.Profile);
        if (caps.SupportsFastSend) args.AddRange(["--tx-window", "64"]);
        if (s.Aggregate && caps.SupportsAggregate) args.Add("--aggregate");
        if (s.FastUnlock && supported.HasFlag(RadioOptions.FastUnlock)) args.Add("--fast-unlock");
        if (s.CoexPlan && supported.HasFlag(RadioOptions.CoexPlan)) args.Add("--coex-plan");
        if (s.BtCoexBalanced) args.AddRange(["--bt-coex", "1"]);
        if (s.HighThroughput && supported.HasFlag(RadioOptions.HighThroughput)) args.Add("--he80");
        if (s.Profile.DeviceId == "272B") args.Add("--bz-block-ack");
        args.AddRange(chip.ChipArgs(s));
        return args;
    }
}

/// <summary>Intel 22000 / AX210 / Bz families (iwxradio).</summary>
public sealed class IwxChip : IChipModule
{
    public ChipKind Kind => ChipKind.Iwx;
    public RadioVendor Vendor => RadioVendor.Intel;
    public string ExeName => "nekodrop-radio.exe";
    // IwxDevice::stop() resets the firmware and DMA; a hard kill leaves the card degraded.
    public ChipTraits Traits { get; } = new() { Stop = RadioStop.QuitCheckExit, EarlyFirmwareFault = true };

    /// <summary>The station options need Concurrent (the radio runs the station); the high-throughput
    /// mode needs A-MPDU sending, which the Bz/MLD cards (BE200, BE201) do not have.</summary>
    public RadioOptions Supported(AdapterProfile profile)
    {
        var caps = profile.Capabilities;
        var options = RadioOptions.None;
        if (caps.SupportsConcurrentWifi)
            options |= RadioOptions.FastUnlock | RadioOptions.CoexPlan | RadioOptions.DataPlaneAccel | RadioOptions.StationWifi6;
        if (caps.SupportsAggregate) options |= RadioOptions.HighThroughput;
        return options;
    }

    /// <summary>AX201 SoF/HR2 (docs/AX201-SOF.md): channel 149 at 20 MHz, without HE80.</summary>
    public RadioStart Adapt(RadioStart s) =>
        s.Ax201SofNarrow149 && CardCatalog.IsAx201SofHr(s.Profile) && s.Channel == 149
            ? s with { Width = 20, HighThroughput = false, AwdlHe80Off = true }
            : s;

    /// <summary>--family when the model was chosen by hand (iwxradio/src/cards.h family_device).</summary>
    public IEnumerable<string> ChipArgs(RadioStart s) =>
        s.Profile.RadioFamily is { Length: > 0 } family ? ["--family", family] : [];
}
