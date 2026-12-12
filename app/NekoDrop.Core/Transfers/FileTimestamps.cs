// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace NekoDrop;

internal readonly record struct FileTimestampSet(
    DateTime? CreatedUtc = null,
    DateTime? ModifiedUtc = null,
    DateTime? AccessedUtc = null)
{
    public bool HasAny => CreatedUtc.HasValue || ModifiedUtc.HasValue || AccessedUtc.HasValue;

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (ModifiedUtc is { } m) o["mtime"] = new DateTimeOffset(DateTime.SpecifyKind(m, DateTimeKind.Utc)).ToUnixTimeMilliseconds() / 1000.0;
        if (CreatedUtc is { } c) o["ctime"] = new DateTimeOffset(DateTime.SpecifyKind(c, DateTimeKind.Utc)).ToUnixTimeMilliseconds() / 1000.0;
        if (AccessedUtc is { } a) o["atime"] = new DateTimeOffset(DateTime.SpecifyKind(a, DateTimeKind.Utc)).ToUnixTimeMilliseconds() / 1000.0;
        return o;
    }
}

/// <summary>
/// Preserves and restores original file timestamps (CreationTime, LastWriteTime, LastAccessTime)
/// across AirDrop, LocalSend, MTA (ZIP DOS + NTFS 0x000A / Extended Timestamp 0x5455), and
/// embedded EXIF / QuickTime capture metadata.
/// </summary>
internal static class FileTimestamps
{
    static readonly DateTime MinValidUtc = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    const ulong QuickTimeEpochOffsetSeconds = 2082844800UL; // 1904-01-01 -> 1970-01-01
    public const ushort ZipNtfsExtraId = 0x000A;
    public const ushort ZipExtendedTimestampId = 0x5455;
    public const int ZipNtfsExtraTotalBytes = 36; // 4-byte extra header + 32-byte payload

    public static DateTime? SanitizeUtc(DateTime? value)
    {
        if (value is not { } dt) return null;
        var utc = dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
        };
        if (utc < MinValidUtc || utc > DateTime.UtcNow.AddDays(2)) return null;
        return utc;
    }

    public static DateTime? FromUnixSeconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 315532800 || seconds > 4102444800)
            return null;
        try
        {
            var ms = (long)Math.Round(seconds * 1000.0);
            return SanitizeUtc(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public static DateTime? ParseIsoUtc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return SanitizeUtc(dto.UtcDateTime);
        return null;
    }

    public static DateTime? FromFileTimeTicksUtc(long fileTimeUtc)
    {
        if (fileTimeUtc <= 0) return null;
        try { return SanitizeUtc(DateTime.FromFileTimeUtc(fileTimeUtc)); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public static Dictionary<string, FileTimestampSet> ParseStoredEventTimes(JsonObject? timesObj)
    {
        var map = new Dictionary<string, FileTimestampSet>(StringComparer.OrdinalIgnoreCase);
        if (timesObj is null) return map;
        foreach (var (name, node) in timesObj)
        {
            if (string.IsNullOrEmpty(name) || node is not JsonObject item) continue;
            var set = new FileTimestampSet(
                CreatedUtc: ParseJsonTime(item["ctime"]),
                ModifiedUtc: ParseJsonTime(item["mtime"]),
                AccessedUtc: ParseJsonTime(item["atime"]));
            if (set.HasAny) map[name] = set;
        }
        return map;
    }

    static DateTime? ParseJsonTime(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<double>(out var sec)) return FromUnixSeconds(sec);
        if (val.TryGetValue<long>(out var lsec)) return FromUnixSeconds(lsec);
        if (val.TryGetValue<string>(out var str)) return ParseIsoUtc(str);
        return null;
    }

    /// <summary>
    /// Resolves final (CreationTimeUtc, LastWriteTimeUtc, LastAccessTimeUtc):
    /// - Uses distinct creation/modification/access times when provided by the sender;
    /// - Falls back to embedded EXIF / QuickTime capture date when wire timestamps are
    ///   absent or look like an on-the-fly transcode timestamp (~now) with no distinct ctime/atime;
    /// - Aligns any missing timestamp to the primary original timestamp so all three match.
    /// </summary>
    public static (DateTime CreatedUtc, DateTime ModifiedUtc, DateTime AccessedUtc)? Resolve(
        string? filePath, FileTimestampSet wire, bool allowMediaFallback = true)
    {
        var crt = SanitizeUtc(wire.CreatedUtc);
        var mod = SanitizeUtc(wire.ModifiedUtc);
        var acc = SanitizeUtc(wire.AccessedUtc);

        bool hasAllOrDistinct = crt.HasValue || acc.HasValue;
        bool looksLikeTranscodeNow = !hasAllOrDistinct && mod is { } wm &&
                                     Math.Abs((DateTime.UtcNow - wm).TotalMinutes) < 3.0;

        if (allowMediaFallback && !string.IsNullOrEmpty(filePath) && (!mod.HasValue && !hasAllOrDistinct || looksLikeTranscodeNow))
        {
            if (TryReadMediaCaptureUtc(filePath) is { } captureUtc)
            {
                if (!mod.HasValue || (mod.Value - captureUtc) > TimeSpan.FromMinutes(3))
                    mod = captureUtc;
            }
        }

        var primary = mod ?? crt ?? acc;
        if (primary is not { } baseUtc) return null;

        var finalMod = mod ?? baseUtc;
        var finalCrt = crt ?? finalMod;
        var finalAcc = acc ?? finalMod;
        return (finalCrt, finalMod, finalAcc);
    }

    public static bool ApplyReceived(string filePath, FileTimestampSet wire, bool allowMediaFallback = true)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        if (Resolve(filePath, wire, allowMediaFallback) is not { } resolved) return false;
        return SetFileTimesUtc(filePath, resolved.CreatedUtc, resolved.ModifiedUtc, resolved.AccessedUtc);
    }

    public static bool CopyFromFile(string sourcePath, string targetPath)
    {
        if (!File.Exists(sourcePath) || !File.Exists(targetPath)) return false;
        try
        {
            var crt = File.GetCreationTimeUtc(sourcePath);
            var mod = File.GetLastWriteTimeUtc(sourcePath);
            var acc = File.GetLastAccessTimeUtc(sourcePath);
            return SetFileTimesUtc(targetPath, crt, mod, acc);
        }
        catch (Exception) { return false; }
    }

    public static bool SetFileTimesUtc(string path, DateTime createdUtc, DateTime modifiedUtc, DateTime accessedUtc)
    {
        try
        {
            long cTicks = DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc).ToFileTimeUtc();
            long aTicks = DateTime.SpecifyKind(accessedUtc, DateTimeKind.Utc).ToFileTimeUtc();
            long mTicks = DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc).ToFileTimeUtc();

            const uint FileWriteAttributes = 0x0100;
            const uint ShareAll = 0x00000001 | 0x00000002 | 0x00000004;
            const uint OpenExisting = 3;
            const uint FileFlagBackupSemantics = 0x02000000;

            nint handle = CreateFileW(path, FileWriteAttributes, ShareAll, 0, OpenExisting, FileFlagBackupSemantics, 0);
            if (handle != -1 && handle != 0)
            {
                try
                {
                    if (SetFileTime(handle, ref cTicks, ref aTicks, ref mTicks))
                        return true;
                }
                finally { CloseHandle(handle); }
            }

            File.SetCreationTimeUtc(path, createdUtc);
            File.SetLastWriteTimeUtc(path, modifiedUtc);
            File.SetLastAccessTimeUtc(path, accessedUtc);
            return true;
        }
        catch (Exception) { return false; }
    }

    // ------------------------------------------------- Media capture timestamp

    /// <summary>
    /// Optional image EXIF capture-date reader registered by the desktop client (WPF WIC/BitmapDecoder)
    /// so NekoDrop.Core remains completely free of WPF dependencies.
    /// </summary>
    internal static Func<string, DateTime?>? ImageCaptureReader { get; set; }

    public static DateTime? TryReadMediaCaptureUtc(string path)
    {
        try
        {
            if (MediaTypes.IsImage(path)) return ImageCaptureReader?.Invoke(path);
            var ext = Path.GetExtension(path);
            if (ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase))
                return TryReadQuickTimeCaptureUtc(path);
        }
        catch (Exception) { }
        return null;
    }

    internal static DateTime? TryReadQuickTimeCaptureUtc(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryReadQuickTimeCaptureUtc(fs);
        }
        catch (Exception) { return null; }
    }

    internal static DateTime? TryReadQuickTimeCaptureUtc(Stream s)
    {
        if (!s.CanSeek) return null;
        Span<byte> hdr = stackalloc byte[16];
        long len = s.Length;
        long pos = 0;
        for (int outer = 0; outer < 64 && pos + 8 <= len; outer++)
        {
            s.Position = pos;
            if (ReadFull(s, hdr[..8]) < 8) return null;
            ulong boxSize = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            uint boxType = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(4, 4));
            long headerBytes = 8;
            if (boxSize == 1)
            {
                if (pos + 16 > len || ReadFull(s, hdr.Slice(8, 8)) < 8) return null;
                boxSize = BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
                headerBytes = 16;
            }
            else if (boxSize == 0)
            {
                boxSize = (ulong)(len - pos);
            }
            if (boxSize < (ulong)headerBytes || pos + (long)boxSize > len) return null;

            // 'moov' == 0x6D6F6F76
            if (boxType == 0x6D6F6F76u)
            {
                long moovEnd = pos + (long)boxSize;
                long child = pos + headerBytes;
                Span<byte> mvhd = stackalloc byte[16];
                for (int inner = 0; inner < 64 && child + 8 <= moovEnd; inner++)
                {
                    s.Position = child;
                    if (ReadFull(s, hdr[..8]) < 8) return null;
                    ulong cSize = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
                    uint cType = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(4, 4));
                    long cHdr = 8;
                    if (cSize == 1)
                    {
                        if (child + 16 > moovEnd || ReadFull(s, hdr.Slice(8, 8)) < 8) return null;
                        cSize = BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
                        cHdr = 16;
                    }
                    else if (cSize == 0)
                    {
                        cSize = (ulong)(moovEnd - child);
                    }
                    if (cSize < (ulong)cHdr || child + (long)cSize > moovEnd) return null;

                    // 'mvhd' == 0x6D766864
                    if (cType == 0x6D766864u)
                    {
                        long payloadLen = (long)cSize - cHdr;
                        if (payloadLen < 8) return null;
                        int want = (int)Math.Min(16, payloadLen);
                        if (ReadFull(s, mvhd[..want]) < want) return null;
                        byte version = mvhd[0];
                        ulong macSec = version == 1 && want >= 12
                            ? BinaryPrimitives.ReadUInt64BigEndian(mvhd.Slice(4, 8))
                            : version == 0
                                ? BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(4, 4))
                                : 0;
                        if (macSec <= QuickTimeEpochOffsetSeconds) return null;
                        return FromUnixSeconds(macSec - QuickTimeEpochOffsetSeconds);
                    }
                    child += (long)cSize;
                }
                return null;
            }
            pos += (long)boxSize;
        }
        return null;
    }

    static int ReadFull(Stream s, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = s.Read(dst[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    // --------------------------------------------------------- ZIP timestamps

    public static (ushort DosTime, ushort DosDate) ToDosDateTime(DateTime localTime)
    {
        var dt = localTime.Kind == DateTimeKind.Utc ? localTime.ToLocalTime() : localTime;
        if (dt.Year < 1980) return (0, 0x0021);
        if (dt.Year > 2107) dt = new DateTime(2107, 12, 31, 23, 59, 58, DateTimeKind.Local);
        ushort dosDate = (ushort)(((dt.Year - 1980) << 9) | (dt.Month << 5) | dt.Day);
        ushort dosTime = (ushort)((dt.Hour << 11) | (dt.Minute << 5) | (dt.Second / 2));
        return (dosTime, dosDate);
    }

    public static DateTime? FromDosDateTime(ushort dosTime, ushort dosDate)
    {
        if (dosDate == 0 || (dosDate == 0x0021 && dosTime == 0)) return null;
        int year = ((dosDate >> 9) & 0x7F) + 1980;
        int month = (dosDate >> 5) & 0x0F;
        int day = dosDate & 0x1F;
        int hour = (dosTime >> 11) & 0x1F;
        int minute = (dosTime >> 5) & 0x3F;
        int second = Math.Min(59, (dosTime & 0x1F) * 2);
        if (month is < 1 or > 12 || day is < 1 or > 31 || hour > 23 || minute > 59) return null;
        try
        {
            var local = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
            return SanitizeUtc(local.ToUniversalTime());
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public static void WriteZipNtfsExtraField(BinaryWriter bw, FileInfo file)
    {
        bw.Write(ZipNtfsExtraId);
        bw.Write((ushort)32);
        bw.Write(0u); // Reserved
        bw.Write((ushort)0x0001); // Tag 1: NTFS timestamps
        bw.Write((ushort)24);
        bw.Write(file.LastWriteTimeUtc.ToFileTimeUtc());
        bw.Write(file.LastAccessTimeUtc.ToFileTimeUtc());
        bw.Write(file.CreationTimeUtc.ToFileTimeUtc());
    }

    public static FileTimestampSet ParseZipHeaderTimestamps(ushort dosTime, ushort dosDate, ReadOnlySpan<byte> extra)
    {
        DateTime? ntfsC = null, ntfsM = null, ntfsA = null;
        DateTime? utC = null, utM = null, utA = null;

        int i = 0;
        while (i + 4 <= extra.Length)
        {
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(i, 2));
            ushort sz = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(i + 2, 2));
            i += 4;
            if (i + sz > extra.Length) break;
            var field = extra.Slice(i, sz);
            if (id == ZipNtfsExtraId && field.Length >= 32)
            {
                int pos = 4; // skip 4-byte reserved
                while (pos + 4 <= field.Length)
                {
                    ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(field.Slice(pos, 2));
                    ushort tsz = BinaryPrimitives.ReadUInt16LittleEndian(field.Slice(pos + 2, 2));
                    pos += 4;
                    if (pos + tsz > field.Length) break;
                    if (tag == 0x0001 && tsz >= 24)
                    {
                        ntfsM = FromFileTimeTicksUtc(BinaryPrimitives.ReadInt64LittleEndian(field.Slice(pos, 8)));
                        ntfsA = FromFileTimeTicksUtc(BinaryPrimitives.ReadInt64LittleEndian(field.Slice(pos + 8, 8)));
                        ntfsC = FromFileTimeTicksUtc(BinaryPrimitives.ReadInt64LittleEndian(field.Slice(pos + 16, 8)));
                        break;
                    }
                    pos += tsz;
                }
            }
            else if (id == ZipExtendedTimestampId && field.Length >= 5)
            {
                byte flags = field[0];
                int pos = 1;
                if ((flags & 0x01) != 0 && pos + 4 <= field.Length)
                {
                    utM = FromUnixSeconds(BinaryPrimitives.ReadInt32LittleEndian(field.Slice(pos, 4)));
                    pos += 4;
                }
                if ((flags & 0x02) != 0 && pos + 4 <= field.Length)
                {
                    utA = FromUnixSeconds(BinaryPrimitives.ReadInt32LittleEndian(field.Slice(pos, 4)));
                    pos += 4;
                }
                if ((flags & 0x04) != 0 && pos + 4 <= field.Length)
                {
                    utC = FromUnixSeconds(BinaryPrimitives.ReadInt32LittleEndian(field.Slice(pos, 4)));
                }
            }
            i += sz;
        }

        var dosM = FromDosDateTime(dosTime, dosDate);
        return new FileTimestampSet(
            CreatedUtc: ntfsC ?? utC,
            ModifiedUtc: ntfsM ?? utM ?? dosM,
            AccessedUtc: ntfsA ?? utA);
    }

    public static FileTimestampSet FromZipArchiveEntry(ZipArchiveEntry entry)
    {
        // Note: ZipArchiveEntry.LastWriteTime defaults to 1980-01-01 00:00:00 when unset.
        DateTime? entryMod = entry.LastWriteTime.Year <= 1980 &&
                             entry.LastWriteTime.Month == 1 &&
                             entry.LastWriteTime.Day == 1 &&
                             entry.LastWriteTime.TimeOfDay == TimeSpan.Zero
            ? null
            : SanitizeUtc(entry.LastWriteTime.UtcDateTime);
        return new FileTimestampSet(ModifiedUtc: entryMod);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetFileTime(
        nint hFile,
        ref long lpCreationTime,
        ref long lpLastAccessTime,
        ref long lpLastWriteTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint hObject);
}
