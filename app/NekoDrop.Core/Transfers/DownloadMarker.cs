// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Text;

namespace NekoDrop;

/// <summary>
/// Writes Windows Mark-of-the-Web (Zone.Identifier alternate data stream, ZoneId=3)
/// onto received files so SmartScreen and Office Protected View apply just like
/// browser downloads. Best-effort: silently skipped on filesystems without NTFS ADS
/// (e.g. FAT32/exFAT) or inaccessible paths.
/// </summary>
internal static class DownloadMarker
{
    const string ZoneContent = "[ZoneTransfer]\r\nZoneId=3\r\n";

    public static void MarkPath(string path, string? rootFolder = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (rootFolder is not null && !MediaTypes.IsInsideFolder(path, rootFolder)) return;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return;
            if ((attrs & FileAttributes.Directory) != 0)
            {
                MarkDirectory(path, rootFolder);
                return;
            }
            MarkFile(path);
        }
        catch (Exception) { }
    }

    static void MarkDirectory(string dir, string? rootFolder)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(current); }
            catch (Exception) { continue; }
            foreach (var entry in entries)
            {
                try
                {
                    if (rootFolder is not null && !MediaTypes.IsInsideFolder(entry, rootFolder)) continue;
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attrs & FileAttributes.Directory) != 0) stack.Push(entry);
                    else MarkFile(entry);
                }
                catch (Exception) { }
            }
        }
    }

    static void MarkFile(string filePath)
    {
        try
        {
            File.WriteAllText(filePath + ":Zone.Identifier", ZoneContent, Encoding.ASCII);
        }
        catch (Exception) { }
    }
}
