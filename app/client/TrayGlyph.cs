// SPDX-License-Identifier: GPL-2.0-only
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NekoDrop;

enum TrayReceiveState { Idle, Waiting, Receiving }

/// <summary>
/// The notification-area icon on Windows 11: the logo's cat head as a one-colour
/// glyph like the system's own icons, white on a dark taskbar and black on a
/// light one (#207). Windows 10 keeps the coloured app icon.
/// </summary>
static class TrayGlyph
{
    /// <summary>Windows 11 (build 22000 and later) draws its own tray icons as glyphs.</summary>
    public static bool Wanted => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Whether the setting ("colour", "mono" or "auto") asks for the glyph.</summary>
    public static bool Chosen(string? setting) => setting switch
    {
        "mono" => true,
        "colour" => false,
        _ => Wanted,
    };

    /// <summary>The taskbar's own theme, which can differ from the apps' (SystemUsesLightTheme).</summary>
    public static bool TaskbarIsLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v ? v == 1 : true;
    }

    /// <summary>The glyph at <paramref name="size"/> pixels in <paramref name="colour"/>, transparent elsewhere.</summary>
    internal static Bitmap Draw(int size, Color colour)
    {
        var bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            // The logo's cat head on a 32-unit square: each piece filled on its
            // own (one path with mixed windings left the right ear's overlap open).
            g.ScaleTransform(size / 32f, size / 32f);
            using var brush = new SolidBrush(colour);
            g.FillEllipse(brush, 3f, 9.5f, 26f, 19.5f);
            g.FillPolygon(brush, new PointF[] { new(4f, 18f), new(6f, 2.5f), new(15.5f, 11f) });
            g.FillPolygon(brush, new PointF[] { new(28f, 18f), new(26f, 2.5f), new(16.5f, 11f) });
        }
        // The eyes are left open: alpha taken away by coverage, so their edges stay smooth.
        using var eyes = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(eyes))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.ScaleTransform(size / 32f, size / 32f);
            g.FillEllipse(Brushes.Black, 9.2f, 17.1f, 4.6f, 4.6f);
            g.FillEllipse(Brushes.Black, 18.2f, 17.1f, 4.6f, 4.6f);
        }
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var cut = eyes.GetPixel(x, y).A;
                if (cut == 0) continue;
                var p = bitmap.GetPixel(x, y);
                bitmap.SetPixel(x, y, Color.FromArgb(p.A * (255 - cut) / 255, p.R, p.G, p.B));
            }
        return bitmap;
    }

    /// <summary>An icon for the notification area at the system's small-icon size.</summary>
    public static Icon Create(TrayReceiveState state, bool monochrome)
    {
        var size = Math.Max(16, System.Windows.Forms.SystemInformation.SmallIconSize.Width);
        Color? foreground = monochrome ? (TaskbarIsLight() ? Color.Black : Color.White) : null;
        using var bitmap = state == TrayReceiveState.Idle
            ? Draw(size, foreground ?? Color.White)
            : DrawReceiveState(size, state, foreground);
        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    static Bitmap DrawReceiveState(int size, TrayReceiveState state, Color? monochrome)
    {
        var asset = state == TrayReceiveState.Waiting ? "tray-waiting.png" : "tray-receiving.png";
        using var stream = OpenAsset(asset);
        using var source = new Bitmap(stream);
        var bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            if (monochrome is null)
            {
                using var backgroundStream = OpenAsset("tray-background.png");
                using var background = new Bitmap(backgroundStream);
                g.DrawImage(background, new Rectangle(0, 0, size, size));
                // Fit the status cat into the space occupied by the white cat in the app icon.
                var inset = (int)Math.Round(size / 8.0, MidpointRounding.AwayFromZero);
                var innerSize = size - 2 * inset;
                g.DrawImage(source, new Rectangle(inset, inset, innerSize, innerSize));
            }
            else
                g.DrawImage(source, new Rectangle(0, 0, size, size));
        }
        if (monochrome is Color foreground)
        {
            // Use the cat silhouette with its dark symbol cut out in single-colour mode.
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    var coverage = Math.Clamp((pixel.GetBrightness() - 0.18f) / 0.25f, 0, 1);
                    bitmap.SetPixel(x, y, Color.FromArgb((int)MathF.Round(pixel.A * coverage), foreground));
                }
        }
        return bitmap;
    }

    static Stream OpenAsset(string file) => typeof(TrayGlyph).Assembly.GetManifestResourceStream($"NekoDrop.Assets.{file}")
        ?? throw new FileNotFoundException("Tray image is missing", file);

    /// <summary>
    /// --tray-glyph-selftest [folder]: draws the glyph at the tray's sizes and checks
    /// that the ears and cheeks are filled, the eyes open and the corners empty;
    /// with a folder, also writes each size as PNG to look at.
    /// </summary>
    public static int SelfTest(string? folder)
    {
        var failed = new List<string>();
        foreach (var size in new[] { 16, 20, 24, 32, 48 })
        {
            using var b = Draw(size, Color.White);
            int At(float x, float y) => b.GetPixel(Math.Min(size - 1, (int)(x * size / 32)), Math.Min(size - 1, (int)(y * size / 32))).A;
            if (At(16, 26) < 200) failed.Add($"{size}px: chin not filled");
            if (At(8, 9) < 120) failed.Add($"{size}px: left ear not filled");
            if (At(24, 9) < 120) failed.Add($"{size}px: right ear not filled");
            if (At(11.5f, 19.4f) > 100) failed.Add($"{size}px: left eye not open");
            if (At(20.5f, 19.4f) > 100) failed.Add($"{size}px: right eye not open");
            if (At(0, 0) != 0 || At(31, 0) != 0 || At(16, 1) != 0) failed.Add($"{size}px: corner or top not empty");
            if (folder is not null)
            {
                Directory.CreateDirectory(folder);
                b.Save(Path.Combine(folder, $"tray-{size}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            foreach (var state in new[] { TrayReceiveState.Waiting, TrayReceiveState.Receiving })
            {
                using var coloured = DrawReceiveState(size, state, null);
                using var mono = DrawReceiveState(size, state, Color.White);
                var frame = coloured.GetPixel(size / 16, size / 2);
                var face = coloured.GetPixel(size * 5 / 16, size / 2);
                var mark = Math.Min(coloured.GetPixel(size / 2 - 1, size / 2).GetBrightness(),
                                    coloured.GetPixel(size / 2, size / 2).GetBrightness());
                if (frame.A < 230 || frame.B <= frame.R || face.A < 230 ||
                    face.GetBrightness() - mark < 0.2f || coloured.GetPixel(0, 0).A > 40)
                    failed.Add($"{size}px: {state} icon has lost contrast or transparency");
                if (mono.GetPixel(size / 4, size / 2).A < 200 || mono.GetPixel(size / 2, size / 2).A > 50)
                    failed.Add($"{size}px: {state} symbol is unclear in monochrome");
                if (folder is not null)
                    coloured.Save(Path.Combine(folder, $"tray-{state.ToString().ToLowerInvariant()}-{size}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
        }
        L.Use("en");
        var first = new Request { Id = "one", Sender = "Phone", Model = "", What = "a file" };
        var second = new Request { Id = "two", Sender = "Other phone", Model = "", What = "a file", Receiving = true };
        void Check(Request[] requests, TrayReceiveState state, string label)
        {
            if (App.TrayReceiveStatus(requests, "ready") != (state, label)) failed.Add($"wrong tooltip or badge for {state}: {label}");
        }
        Check([], TrayReceiveState.Idle, MainWindow.Status("ready").Label);
        Check([first], TrayReceiveState.Waiting, L.T("req.waiting"));
        first.Receiving = true;
        Check([first], TrayReceiveState.Receiving, L.T("req.receiving"));
        first.ReceiveProgressKnown = true;
        first.Progress = 0.42;
        Check([first], TrayReceiveState.Receiving, L.F("req.receivingPct", 0.42));
        Check([first, second], TrayReceiveState.Receiving, L.T("req.receiving"));
        Check([second], TrayReceiveState.Receiving, L.T("req.receiving"));
        Check([], TrayReceiveState.Idle, MainWindow.Status("ready").Label);
        if (App.TrayReceiveStatus([], "off") != (TrayReceiveState.Idle, "") || App.TrayHoverText("") != "nekodrop")
            failed.Add("disabling AirDrop must not make the whole tray app look paused");
        if (App.TrayReceiveStatus([second], "off") != (TrayReceiveState.Receiving, L.T("req.receiving")))
            failed.Add("other protocols still show their receive activity when AirDrop is off");
        if (!App.TrayRefreshDue(true, true, 100, 0) || !App.TrayRefreshDue(false, false, 100, 0) ||
            App.TrayRefreshDue(false, true, 900, 0) || !App.TrayRefreshDue(false, true, 1000, 0))
            failed.Add("progress events must refresh the tray at most once a second, state changes at once");
        foreach (var f in failed) Console.Error.WriteLine("FAIL " + f);
        Console.WriteLine(failed.Count == 0 ? "Tray glyph and receive status self-test passed (5 sizes)." : $"Tray glyph self-test: {failed.Count} failures.");
        return failed.Count == 0 ? 0 : 1;
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);
}
