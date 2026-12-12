// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using Windows.Devices.Bluetooth;

namespace NekoDrop;

/// <summary>The non-AirDrop protocols, their switches and what each needs to run.</summary>
static class ProtocolCatalog
{
    public static ProtocolSpec[] Create() =>
    [
        new("mta2", s => s.MtaOn, MtaEngine.IsMtaPeer, MtaEngine.IsMtaRequest,
            DetectBluetoothLe, () => new MtaEngine()),
        new(LocalSendEngine.ProtocolName, s => s.LocalSendOn, LocalSendEngine.IsPeer, LocalSendEngine.IsRequest,
            () => Readiness.Yes, () => new LocalSendEngine(), SendsUrls: true, UntrustedNames: true),
        new(QuickShareEngine.Protocol, s => s.QuickShareOn, QuickShareEngine.IsPeer, QuickShareEngine.IsRequest,
            () => Bundled("quickshare", "quickshare-bridge.py"), () => new QuickShareEngine(),
            SendsUrls: true, UntrustedNames: true),
        new(HuaweiShareEngine.Protocol, s => s.HuaweiShareOn, HuaweiShareEngine.IsPeer, HuaweiShareEngine.IsRequest,
            () => Bundled("huaweishare", "huaweishare-bridge.py"), () => new HuaweiShareEngine(),
            UntrustedNames: true),
    ];

    /// <summary>The bridges run a Python worker shipped in the installer.</summary>
    static Readiness Bundled(string folder, string script)
    {
        var root = AppContext.BaseDirectory;
        if (!File.Exists(Path.Combine(root, "python", "python.exe"))) return Readiness.No("no bundled Python runtime");
        return File.Exists(Path.Combine(root, folder, script)) ? Readiness.Yes : Readiness.No($"{folder}/{script} missing");
    }

    /// <summary>MTA discovers and advertises over Bluetooth LE.</summary>
    static Readiness DetectBluetoothLe()
    {
        // WinRT async on a worker thread: waiting for it on the UI thread can deadlock.
        var probe = Task.Run(async () => await BluetoothAdapter.GetDefaultAsync());
        if (!probe.Wait(TimeSpan.FromSeconds(3))) return Readiness.No("Bluetooth did not answer in 3 s");
        return probe.Result switch
        {
            null => Readiness.No("no Bluetooth adapter"),
            { IsLowEnergySupported: false } => Readiness.No("Bluetooth LE not supported"),
            _ => Readiness.Yes,
        };
    }
}
