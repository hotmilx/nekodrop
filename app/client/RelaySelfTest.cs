// SPDX-License-Identifier: GPL-2.0-only
using System.IO;

namespace NekoDrop;

internal static class RelaySelfTest
{
    internal static int Run()
    {
        var folder = Directory.CreateTempSubdirectory("nekodrop-relay-");
        try
        {
            if (!ProtocolCatalog.Create().Single(spec => spec.Name == LocalSendEngine.ProtocolName).UntrustedNames)
                throw new InvalidOperationException("LocalSend display names must not opt into remembered acceptance");
            var localSend = new RelayEnd(RelayEnd.LocalSend, "ls:fixture", "LocalSend fixture");
            var airDrop = new RelayEnd(RelayEnd.AirDrop, "AirDrop fixture", "AirDrop fixture");
            var settings = new Settings { LocalSendOn = true, Discoverable = true };
            if (Relay.Blocker(new(localSend, airDrop), settings) != L.T("relay.localSendSource") ||
                Relay.Blocker(new(airDrop, localSend), settings) != "")
                throw new InvalidOperationException("LocalSend can be a relay destination but cannot authorize an incoming relay");
            if (App.ShouldAutoAcceptOffer("off", true, true, false, true, false, false, true) ||
                App.ShouldAutoAcceptOffer("contacts", true, true, false, true, false, true, true) ||
                !App.ShouldAutoAcceptOffer("everyone", true, true, false, true, false, false, false) ||
                App.ShouldAutoAcceptOffer("everyone", false, true, false, true, false, false, false) ||
                !App.ShouldAutoAcceptOffer("contacts", false, true, true, true, false, false, false) ||
                !App.ShouldAutoAcceptOffer("off", false, false, false, true, true, false, false))
                throw new InvalidOperationException("Incoming offer policy changed for LocalSend, bridges or trusted senders");

            var still = Path.Combine(folder.FullName, "photo.jpg");
            var video = Path.Combine(folder.FullName, "photo.mp4");
            File.WriteAllBytes(still, [1]);
            File.WriteAllBytes(video, [2]);
            File.WriteAllText(Path.Combine(folder.FullName, "web.url"), "[InternetShortcut]\nURL=https://example.org/");

            var plain = Relay.FilesToForward(folder.FullName, ["photo.jpg", "photo.mp4", "web.url", "photo.jpg"],
                new Dictionary<string, string>());
            if (!plain.Files.SequenceEqual([still, video]) || !plain.Temp.SequenceEqual([still, video]))
                throw new InvalidOperationException("Relay must keep both received media files, once each");
            Console.WriteLine("PASS relay forwards both same-stem media files");

            var heic = Path.Combine(folder.FullName, "live.heic");
            var jpg = Path.Combine(folder.FullName, "live.jpg");
            var movie = Path.Combine(folder.FullName, "live.mov");
            foreach (var path in new[] { heic, jpg, movie }) File.WriteAllBytes(path, [3]);
            var converted = Relay.FilesToForward(folder.FullName, ["live.heic", "live.mov"],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [heic] = jpg });
            if (!converted.Files.SequenceEqual([jpg, movie]) || !converted.Temp.SequenceEqual([jpg, movie, heic]))
                throw new InvalidOperationException("Relay must send the converted JPG and clean up the HEIC as well");
            Console.WriteLine("PASS relay forwards the converted JPG and cleans up its HEIC");

            if (!RelayEnd.Supports(RelayEnd.AirDrop) || !RelayEnd.Supports(RelayEnd.Mta) ||
                !RelayEnd.Supports(RelayEnd.LocalSend) || !RelayEnd.Supports(RelayEnd.Xiaomi) ||
                !RelayEnd.Supports(XiaomiLyraShareEngine.ProtocolName) ||
                RelayEnd.Supports(QuickShareEngine.Protocol) || RelayEnd.Supports(HuaweiShareEngine.Protocol))
                throw new InvalidOperationException("RelayEnd.Supports mismatch for relay-eligible protocols");

            var xiaomiRule = new RelayRule(new RelayEnd(RelayEnd.AirDrop, "iPhone", "iPhone"),
                                           new RelayEnd(RelayEnd.Xiaomi, "Xiaomi 15", "Xiaomi 15"));
            if (Relay.Blocker(xiaomiRule, new Settings { Discoverable = true, XiaomiShareOn = false }).Length == 0)
                throw new InvalidOperationException("Relay.Blocker missed disabled Xiaomi Share");
            if (Relay.Blocker(xiaomiRule, new Settings { Discoverable = true, XiaomiShareOn = true }).Length != 0)
                throw new InvalidOperationException("Relay.Blocker falsely blocked enabled Xiaomi Share");
            Console.WriteLine("PASS relay eligibility and Xiaomi blocker checks");
            return 0;
        }
        finally { folder.Delete(recursive: true); }
    }
}
