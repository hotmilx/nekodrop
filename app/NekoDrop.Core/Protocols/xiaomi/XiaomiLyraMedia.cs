// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace NekoDrop;

/// <summary>SDK media packets carried by a second KCP conversation.</summary>
internal static class XiaomiLyraMedia
{
    internal static readonly byte[] Magic = [1, 1, 255, 255];

    internal static byte[] Association(uint sdkId)
    {
        var frame = Convert.FromHexString(
            "0101ffff0000002e0000010000000000002400030000000000040000000200030001000000040000000100030002000000040000ff00");
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(26, 4), sdkId);
        return frame;
    }

    internal static byte[] ServerInfo(uint sdkId)
    {
        var values = new byte[24];
        new byte[] { 0, 3, 0, 0, 0, 0, 0, 4 }.CopyTo(values, 0);
        BinaryPrimitives.WriteUInt32BigEndian(values.AsSpan(8, 4), sdkId);
        new byte[] { 0, 3, 0, 1, 0, 0, 0, 4, 0, 0, 255, 0 }
            .CopyTo(values, 12);

        var bodyLength = 10 + values.Length;
        var packet = new byte[8 + bodyLength];
        Magic.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), (uint)bodyLength);
        new byte[] { 0, 4, 1, 0, 0, 4 }.CopyTo(packet, 8);
        BinaryPrimitives.WriteUInt32BigEndian(
            packet.AsSpan(14), (uint)values.Length);
        values.CopyTo(packet, 18);
        return packet;
    }

    internal static byte[] ApplicationData(ReadOnlySpan<byte> data)
    {
        var itemLength = 8 + data.Length;
        var bodyLength = 10 + itemLength;
        var packet = new byte[8 + bodyLength];
        Magic.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), (uint)bodyLength);
        new byte[] { 0, 1, 1, 0, 0, 1 }.CopyTo(packet, 8);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(14), (uint)itemLength);
        new byte[] { 0, 5, 0, 0 }.CopyTo(packet, 18);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(22), (uint)data.Length);
        data.CopyTo(packet.AsSpan(26));
        return packet;
    }

    internal static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext)
    {
        var encrypted = XiaomiLyraCrypto.Encrypt(key, plaintext);
        if (encrypted.Length + 8 > ushort.MaxValue)
            throw new InvalidDataException("SDK media packet exceeds the wire limit");
        var packet = new byte[8 + encrypted.Length];
        packet[0] = 0x82;
        packet[1] = 0x58;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[7] = 1;
        encrypted.CopyTo(packet, 8);
        return packet;
    }

    internal static byte[] Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 4)
            throw new InvalidDataException("SDK media fragment is truncated");
        var header = packet[1] & 15;
        if (header < 4 || packet.Length < header)
            throw new InvalidDataException("SDK media fragment header is invalid");
        if (header == 8 && (BinaryPrimitives.ReadUInt16BigEndian(packet[4..]) != 0 ||
                            BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) != 1))
            throw new InvalidDataException("Fragmented SDK media packets are unsupported");
        return XiaomiLyraCrypto.Decrypt(key, packet[header..]);
    }

    internal static XiaomiSdkPacket Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 18 || !data[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid SDK media packet");
        var kind = BinaryPrimitives.ReadUInt16BigEndian(data[8..]);
        var values = new Dictionary<ushort, byte[]>();
        var offset = 18;
        while (offset < data.Length)
        {
            if (offset + 8 > data.Length)
                throw new InvalidDataException("Truncated SDK media TLV");
            var tag = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 2)..]);
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..]);
            offset += 8;
            if (length > int.MaxValue || offset + length > data.Length)
                throw new InvalidDataException("Truncated SDK media value");
            values[tag] = data.Slice(offset, (int)length).ToArray();
            offset += (int)length;
        }
        var id = values.TryGetValue(0, out var idBytes) && idBytes.Length == 4
            ? BinaryPrimitives.ReadUInt32BigEndian(idBytes)
            : 0;
        return new XiaomiSdkPacket(kind, id, values);
    }
}

internal sealed record XiaomiSdkPacket(
    ushort Kind, uint Id, IReadOnlyDictionary<ushort, byte[]> Values);
