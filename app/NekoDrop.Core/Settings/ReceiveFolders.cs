// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Runtime.InteropServices;

namespace NekoDrop;

internal static class ReceiveFolders
{
    static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    internal static string LegacyDefault => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "nekodrop");

    internal static string Default { get; } = GetDefault();

    static string GetDefault()
    {
        // Resolve the current location even if the redirected folder does not exist yet.
        const uint dontVerify = 0x4000; // KF_FLAG_DONT_VERIFY
        int hr = SHGetKnownFolderPath(in DownloadsId, dontVerify, IntPtr.Zero, out var path);
        try
        {
            if (hr >= 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } downloads)
                return Path.Combine(downloads, "nekodrop");
            return LegacyDefault;
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
