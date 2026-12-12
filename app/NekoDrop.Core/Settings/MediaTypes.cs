// SPDX-License-Identifier: GPL-2.0-only
using System.IO;

namespace NekoDrop;

/// <summary>Pure headless file-extension and folder-boundary checks shared across engines and UI.</summary>
public static class MediaTypes
{
    static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff", ".heic", ".heif", ".webp",
    };

    static readonly HashSet<string> ToastHeroExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp",
    };

    static readonly HashSet<string> HeicExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif",
    };

    static readonly HashSet<string> MotionExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mov", ".mp4",
    };

    public static bool IsImage(string path) => ImageExts.Contains(Path.GetExtension(path));
    public static bool IsToastPreviewable(string path) => ToastHeroExts.Contains(Path.GetExtension(path));
    public static bool IsHeic(string path) => HeicExts.Contains(Path.GetExtension(path));
    public static bool IsMotion(string path) => MotionExts.Contains(Path.GetExtension(path));

    /// <summary>
    /// Security boundary for nekodrop: protocol actions: ensures a path lies inside
    /// the configured SaveFolder so untrusted external URIs cannot read arbitrary files.
    /// </summary>
    public static bool IsInsideFolder(string file, string folder)
    {
        try
        {
            var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(file);
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }
}

/// <summary>Shared theme package format limits used by StoreCatalog and Theme.</summary>
public static class ThemeFormat
{
    public const int MaxZipPackBytes = 16 * 1024 * 1024;
    public const string FileExtension = ".nekotheme";
    public const string AltFileExtension = ".nekotheme.json";
}
