// SPDX-License-Identifier: GPL-2.0-only
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace NekoDrop;

/// <summary>
/// Registers the WPF WIC/BitmapDecoder EXIF capture-date reader into headless
/// <see cref="FileTimestamps.ImageCaptureReader"/> on client assembly load.
/// </summary>
internal static class FileTimestampsExif
{
    [ModuleInitializer]
    internal static void Register()
    {
        FileTimestamps.ImageCaptureReader = TryReadImageCaptureUtc;
        AppleIdentity.RuntimeStateProvider = () => (App.Instance.Settings.AppleIdOn, App.Instance.Model.Allow, App.Instance.Settings.Receive);
    }

    static DateTime? TryReadImageCaptureUtc(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.FirstOrDefault()?.Metadata is not BitmapMetadata meta) return null;

            string? rawOriginal = TryQueryString(meta, "/app1/ifd/exif/{ushort=36867}")
                               ?? TryQueryString(meta, "/ifd/exif/{ushort=36867}");
            string? rawOffset = TryQueryString(meta, "/app1/ifd/exif/{ushort=36881}")
                             ?? TryQueryString(meta, "/ifd/exif/{ushort=36881}");

            if (!string.IsNullOrWhiteSpace(rawOriginal))
            {
                var trimmed = rawOriginal.Trim('\0', ' ');
                if (!string.IsNullOrWhiteSpace(rawOffset))
                {
                    var off = rawOffset.Trim('\0', ' ');
                    if (DateTimeOffset.TryParseExact($"{trimmed} {off}", "yyyy:MM:dd HH:mm:ss zzz",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
                        return FileTimestamps.SanitizeUtc(dto.UtcDateTime);
                }
                if (DateTime.TryParseExact(trimmed, "yyyy:MM:dd HH:mm:ss",
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var localDt))
                    return FileTimestamps.SanitizeUtc(localDt.ToUniversalTime());
            }

            if (!string.IsNullOrWhiteSpace(meta.DateTaken) &&
                DateTime.TryParse(meta.DateTaken, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var taken))
                return FileTimestamps.SanitizeUtc(taken.ToUniversalTime());
        }
        catch (Exception) { }
        return null;
    }

    static string? TryQueryString(BitmapMetadata meta, string query)
    {
        try { return meta.ContainsQuery(query) ? meta.GetQuery(query) as string : null; }
        catch (Exception) { return null; }
    }
}
