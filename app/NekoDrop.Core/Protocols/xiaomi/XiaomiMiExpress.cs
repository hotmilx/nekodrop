// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NekoDrop;

/// <summary>MiExpress control and encrypted TCP streamlet codecs.</summary>
internal static class XiaomiMiExpress
{
    const ushort HandshakeKind = 1;
    const ushort BytesKind = 2;
    const ushort StreamSendKind = 3;
    const ushort StreamBeginKind = 4;
    const ushort StreamEndKind = 5;
    const ushort StreamletKind = 0x100;
    const ushort Struct = 0x100;
    const ushort OneOf = 0x101;
    const ushort Root = ushort.MaxValue;

    internal static string InitialLink()
    {
        var fields = new List<byte>();
        Put(fields, 5, 0, []);
        Put(fields, 1, 1, [0]);
        return Convert.ToBase64String(Frame(1, fields)) + "\0";
    }

    internal static byte[] Handshake(
        ushort port, byte lanes, ReadOnlySpan<byte> key)
    {
        var fields = new List<byte>();
        PutInt(fields, 0, 0);
        PutInt(fields, 1, 1);
        PutInt(fields, 2, 0);
        PutInt(fields, 3, port);
        Put(fields, 5, 4, key);
        Put(fields, 1, 5, [lanes]);
        Put(fields, 1, 6, [0]);
        return Frame(HandshakeKind, fields);
    }

    internal static byte[] Bytes(int serial, ReadOnlySpan<byte> data)
    {
        var fields = new List<byte>();
        PutInt(fields, 0, serial);
        Put(fields, 5, 1, data);
        Put(fields, 1, 2, [0]);
        return Frame(BytesKind, fields);
    }

    internal static byte[] StreamSend(
        int serial, int id, long length, string name, string tag)
    {
        var fields = new List<byte>();
        PutInt(fields, 0, serial);
        PutInt(fields, 1, id);
        Put(fields, 4, 2, Int64BigEndian(length));
        Put(fields, 5, 3, []);
        Put(fields, 5, 4, Encoding.UTF8.GetBytes(name));
        Put(fields, 5, 5, Encoding.UTF8.GetBytes(tag));
        return Frame(StreamSendKind, fields);
    }

    internal static byte[] StreamBegin(int serial, int id, int mode) =>
        StreamReply(StreamBeginKind, serial, id, mode);

    internal static byte[] StreamEnd(int serial, int id) =>
        StreamReply(StreamEndKind, serial, id, 1);

    static byte[] StreamReply(ushort kind, int serial, int id, int status)
    {
        var fields = new List<byte>();
        PutInt(fields, 0, serial);
        PutInt(fields, 1, id);
        PutInt(fields, 2, status);
        return Frame(kind, fields);
    }

    internal static XiaomiExpressEvent Decode(ReadOnlySpan<byte> data)
    {
        var root = ParseFields(data);
        if (!root.TryGetValue(Root, out var oneOf) || oneOf.Kind != OneOf ||
            oneOf.Value.Length < 2)
            throw new InvalidDataException("Invalid MiExpress root frame");
        var kind = BinaryPrimitives.ReadUInt16BigEndian(oneOf.Value);
        var groups = ParseFields(oneOf.Value[2..]);
        if (!groups.TryGetValue(kind, out var group) || group.Kind != Struct)
            throw new InvalidDataException("Invalid MiExpress message group");
        var values = ParseFields(group.Value);
        return kind switch
        {
            HandshakeKind => XiaomiExpressEvent.Handshake(
                checked((ushort)Int(values, 3)),
                checked((byte)Int(values, 5)),
                Required(values, 4)),
            BytesKind => XiaomiExpressEvent.Bytes(
                Int(values, 0), Required(values, 1), Int(values, 2) == 0),
            StreamSendKind => XiaomiExpressEvent.Send(
                Int(values, 1), Int64(values, 2),
                Encoding.UTF8.GetString(Required(values, 5))),
            StreamBeginKind => XiaomiExpressEvent.Begin(
                Int(values, 1), Int(values, 2)),
            StreamEndKind => XiaomiExpressEvent.End(
                Int(values, 1), Int(values, 2)),
            StreamletKind => XiaomiExpressEvent.StreamletEvent(
                Int(values, 1), Int64(values, 2), Int(values, 3)),
            _ => XiaomiExpressEvent.Other(kind),
        };
    }

    internal static byte[] TcpPacket(
        ReadOnlySpan<byte> key, int id, long offset, ReadOnlySpan<byte> data)
    {
        var metadata = Streamlet(id, offset, data.Length);
        if (metadata.Length > ushort.MaxValue)
            throw new InvalidDataException("MiExpress chunk metadata is too large");
        var plaintext = new byte[data.Length + metadata.Length + 2];
        data.CopyTo(plaintext);
        metadata.CopyTo(plaintext.AsSpan(data.Length));
        BinaryPrimitives.WriteUInt16BigEndian(
            plaintext.AsSpan(data.Length + metadata.Length), (ushort)metadata.Length);

        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var ciphertext = new byte[plaintext.Length];
        using (var aes = new AesGcm(key, tag.Length))
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        var packet = new byte[10 + nonce.Length + tag.Length + ciphertext.Length];
        BinaryPrimitives.WriteUInt32BigEndian(
            packet.AsSpan(6), checked((uint)(nonce.Length + tag.Length + ciphertext.Length)));
        nonce.CopyTo(packet, 10);
        tag.CopyTo(packet, 22);
        ciphertext.CopyTo(packet, 38);
        return packet;
    }

    internal static XiaomiFileChunk DecodeTcp(
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> body)
    {
        if (body.Length < 30)
            throw new InvalidDataException("Incomplete MiExpress TCP packet");
        var nonce = body[..12];
        var tag = body.Slice(12, 16);
        var ciphertext = body[28..];
        var plaintext = new byte[ciphertext.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
        if (plaintext.Length < 2)
            throw new InvalidDataException("MiExpress TCP packet is empty");
        var tail = plaintext.Length - 2;
        var metadataLength = BinaryPrimitives.ReadUInt16BigEndian(plaintext.AsSpan(tail));
        var dataLength = tail - metadataLength;
        if (dataLength < 0)
            throw new InvalidDataException("MiExpress chunk metadata exceeds packet length");
        var streamlet = Decode(plaintext.AsSpan(dataLength, metadataLength));
        if (streamlet.Kind != XiaomiExpressEventKind.Streamlet ||
            streamlet.Value != dataLength)
            throw new InvalidDataException("Invalid MiExpress streamlet");
        return new XiaomiFileChunk(
            streamlet.Id, streamlet.Length, plaintext.AsSpan(0, dataLength).ToArray());
    }

    static byte[] Streamlet(int id, long offset, int length)
    {
        var fields = new List<byte>();
        Put(fields, 5, 0, []);
        PutInt(fields, 1, id);
        Put(fields, 4, 2, Int64BigEndian(offset));
        PutInt(fields, 3, length);
        return Frame(StreamletKind, fields);
    }

    static byte[] Frame(ushort kind, List<byte> fields)
    {
        var group = new List<byte>();
        PutUInt16(group, kind);
        PutBuffer(group, Struct, kind, fields);
        var result = new List<byte>();
        PutBuffer(result, OneOf, Root, group);
        return result.ToArray();
    }

    static void PutInt(List<byte> output, ushort tag, int value) =>
        Put(output, 3, tag, Int32BigEndian(value));

    static void Put(
        List<byte> output, ushort kind, ushort tag, ReadOnlySpan<byte> value)
    {
        PutUInt16(output, kind);
        PutUInt16(output, tag);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)value.Length));
        output.AddRange(length);
        output.AddRange(value.ToArray());
    }

    static void PutBuffer(
        List<byte> output, ushort kind, ushort tag, List<byte> value)
    {
        PutUInt16(output, kind);
        PutUInt16(output, tag);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)value.Count));
        output.AddRange(length);
        output.AddRange(value);
    }

    static void PutUInt16(List<byte> output, ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        output.AddRange(bytes);
    }

    static byte[] Int32BigEndian(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    static byte[] Int64BigEndian(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    static Dictionary<ushort, XiaomiTlvValue> ParseFields(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<ushort, XiaomiTlvValue>();
        while (!data.IsEmpty)
        {
            if (data.Length < 8)
                throw new InvalidDataException("Incomplete MiExpress TLV header");
            var kind = BinaryPrimitives.ReadUInt16BigEndian(data);
            var tag = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
            data = data[8..];
            if (length > int.MaxValue || data.Length < length)
                throw new InvalidDataException("Incomplete MiExpress TLV body");
            result[tag] = new XiaomiTlvValue(kind, data[..(int)length].ToArray());
            data = data[(int)length..];
        }
        return result;
    }

    static byte[] Required(Dictionary<ushort, XiaomiTlvValue> values, ushort tag) =>
        values.TryGetValue(tag, out var value)
            ? value.Value
            : throw new InvalidDataException($"MiExpress field {tag} is missing");

    static int Int(Dictionary<ushort, XiaomiTlvValue> values, ushort tag)
    {
        var data = Required(values, tag);
        return data.Length == 1
            ? (sbyte)data[0]
            : data.Length == 4
                ? BinaryPrimitives.ReadInt32BigEndian(data)
                : throw new InvalidDataException("Invalid MiExpress int field");
    }

    static long Int64(Dictionary<ushort, XiaomiTlvValue> values, ushort tag)
    {
        var data = Required(values, tag);
        return data.Length == 8
            ? BinaryPrimitives.ReadInt64BigEndian(data)
            : throw new InvalidDataException("Invalid MiExpress long field");
    }
}

internal readonly record struct XiaomiTlvValue(ushort Kind, byte[] Value);

internal enum XiaomiExpressEventKind
{
    Handshake,
    Bytes,
    Send,
    Begin,
    End,
    Streamlet,
    Other,
}

internal sealed record XiaomiExpressEvent(
    XiaomiExpressEventKind Kind, int Serial, int Id, int Value,
    long Length, byte[] Data, string Tag, ushort OtherKind)
{
    internal static XiaomiExpressEvent Handshake(int port, int lanes, byte[] key) =>
        new(XiaomiExpressEventKind.Handshake, 0, 0, port, lanes, key, "", 0);
    internal static XiaomiExpressEvent Bytes(int serial, byte[] data, bool finished) =>
        new(XiaomiExpressEventKind.Bytes, serial, 0, finished ? 1 : 0,
            0, data, "", 0);
    internal static XiaomiExpressEvent Send(int id, long length, string tag) =>
        new(XiaomiExpressEventKind.Send, 0, id, 0, length, [], tag, 0);
    internal static XiaomiExpressEvent Begin(int id, int mode) =>
        new(XiaomiExpressEventKind.Begin, 0, id, mode, 0, [], "", 0);
    internal static XiaomiExpressEvent End(int id, int result) =>
        new(XiaomiExpressEventKind.End, 0, id, result, 0, [], "", 0);
    internal static XiaomiExpressEvent StreamletEvent(int id, long offset, int size) =>
        new(XiaomiExpressEventKind.Streamlet, 0, id, size, offset, [], "", 0);
    internal static XiaomiExpressEvent Other(ushort kind) =>
        new(XiaomiExpressEventKind.Other, 0, 0, 0, 0, [], "", kind);
}

internal sealed record XiaomiFileChunk(int Id, long Offset, byte[] Data);
