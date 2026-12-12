// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Text;

namespace NekoDrop;

internal static class ReceivedText
{
    const int MaxBytes = 8 * 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string? TryReadBatch(IEnumerable<string> paths)
    {
        var contents = new List<string>();
        var remainingBytes = MaxBytes;
        foreach (var path in paths)
        {
            var content = TryReadFile(path, ref remainingBytes);
            if (content is null) return null;
            contents.Add(content);
        }
        return contents.Count == 0 ? null : string.Join(Environment.NewLine + Environment.NewLine, contents);
    }

    static string? TryReadFile(string path, ref int remainingBytes)
    {
        var extension = Path.GetExtension(path);
        bool isNote = string.Equals(extension, ".notesairdropdocument", StringComparison.OrdinalIgnoreCase);
        if (!isNote && !string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase)) return null;

        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return null;

            using var file = File.OpenRead(path);
            var length = file.Length;
            if (length <= 0 || length > remainingBytes) return null;

            string? text;
            if (isNote)
            {
                var bytes = new byte[(int)length];
                file.ReadExactly(bytes);
                text = ReadNoteText(bytes);
            }
            else
            {
                using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: true);
                text = reader.ReadToEnd();
            }

            if (string.IsNullOrEmpty(text) || text.Contains('\0')) return null;
            remainingBytes -= (int)length;
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
    }

    static string? ReadNoteText(ReadOnlySpan<byte> document)
    {
        // Notes exports wrap the note body in four field-1 messages. In the
        // body, field 2 is UTF-8 text and field 5 carries formatting runs.
        var body = document;
        for (int level = 0; level < 4; level++)
            if (!TryReadBytesField(body, 1, out body)) return null;
        return TryReadBytesField(body, 2, out var text)
            ? Utf8.GetString(text).Replace("\uFFFC", "")
            : null;
    }

    static bool TryReadBytesField(ReadOnlySpan<byte> message, uint fieldNumber, out ReadOnlySpan<byte> field)
    {
        field = default;
        bool found = false;
        while (!message.IsEmpty)
        {
            if (!TryReadVarint(ref message, out var tag) || tag < 8 || tag > uint.MaxValue)
                return false;

            switch (tag & 7)
            {
                case 0:
                    if (!TryReadVarint(ref message, out _)) return false;
                    break;
                case 1:
                    if (message.Length < 8) return false;
                    message = message[8..];
                    break;
                case 2:
                    if (!TryReadVarint(ref message, out var length) || length > (ulong)message.Length)
                        return false;
                    var payload = message[..(int)length];
                    message = message[(int)length..];
                    if (tag >> 3 == fieldNumber)
                    {
                        found = true;
                        field = payload;
                    }
                    break;
                case 5:
                    if (message.Length < 4) return false;
                    message = message[4..];
                    break;
                default:
                    return false;
            }
        }
        return found;
    }

    static bool TryReadVarint(ref ReadOnlySpan<byte> bytes, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift <= 63 && !bytes.IsEmpty; shift += 7)
        {
            byte next = bytes[0];
            bytes = bytes[1..];
            if (shift == 63 && next > 1) return false;
            value |= (ulong)(next & 0x7F) << shift;
            if ((next & 0x80) == 0) return true;
        }
        return false;
    }
}
