// SPDX-License-Identifier: GPL-2.0-only
using System.Formats.Asn1;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NekoDrop;

internal enum PemKeyError { NeedsPassphrase, WrongPassphrase, UnsupportedFormat }

internal sealed class PemKeyException(PemKeyError error) : Exception
{
    internal PemKeyError Error { get; } = error;
}

internal static class PemKey
{
    internal static RSA Read(string path, string? passphrase)
    {
        var file = File.ReadAllBytes(path);
        char[] pem;
        try { pem = Encoding.UTF8.GetChars(file); }
        finally { CryptographicOperations.ZeroMemory(file); }
        try { return Import(pem, passphrase); }
        finally { CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(pem.AsSpan())); }
    }

    static RSA Import(ReadOnlySpan<char> pem, string? passphrase)
    {
        const string begin = "-----BEGIN ";
        var start = pem.IndexOf(begin, StringComparison.Ordinal);
        if (start < 0) throw Unsupported();
        pem = pem[start..];
        var lines = pem[begin.Length..];
        var firstLine = ReadLine(ref lines);
        if (!firstLine.EndsWith("-----", StringComparison.Ordinal)) throw Unsupported();
        var label = firstLine[..^5];
        var pkcs1 = label.SequenceEqual("RSA PRIVATE KEY");
        var encryptedPkcs8 = label.SequenceEqual("ENCRYPTED PRIVATE KEY");
        if (!pkcs1 && !encryptedPkcs8 && !label.SequenceEqual("PRIVATE KEY")) throw Unsupported();

        var footer = $"-----END {label}-----";
        var end = lines.IndexOf(footer, StringComparison.Ordinal);
        if (end < 1 || lines[end - 1] != '\n') throw Unsupported();
        var pemLength = pem.Length - lines.Length + end + footer.Length;
        var body = lines[..end].Trim();

        byte[]? iv = null;
        var keyLength = 0;
        if (pkcs1 && body.StartsWith("Proc-Type:", StringComparison.Ordinal))
        {
            var proc = ReadLine(ref body);
            if (!proc["Proc-Type:".Length..].Trim().SequenceEqual("4,ENCRYPTED")) throw Unsupported();
            var dek = ReadLine(ref body);
            const string dekPrefix = "DEK-Info:";
            if (!dek.StartsWith(dekPrefix, StringComparison.Ordinal)) throw Unsupported();
            dek = dek[dekPrefix.Length..].Trim();
            var comma = dek.IndexOf(',');
            if (comma < 0) throw Unsupported();
            (keyLength, var ivLength) = dek[..comma] switch
            {
                "DES-EDE3-CBC" => (24, 8),
                "AES-128-CBC" => (16, 16),
                "AES-192-CBC" => (24, 16),
                "AES-256-CBC" => (32, 16),
                _ => throw Unsupported(),
            };
            var hex = dek[(comma + 1)..].Trim();
            if (hex.Length != ivLength * 2) throw Unsupported();
            try { iv = Convert.FromHexString(hex); }
            catch (FormatException) { throw Unsupported(); }
        }

        var der = new byte[body.Length];
        var rsa = RSA.Create();
        try
        {
            if (!Convert.TryFromBase64Chars(body, der, out var length) || length == 0) throw Unsupported();
            var data = der.AsSpan(0, length);
            if (iv is not null)
            {
                if (length % iv.Length != 0) throw Unsupported();
                ImportTraditional(rsa, data, iv, keyLength, RequirePassphrase(passphrase));
            }
            else if (encryptedPkcs8)
            {
                CheckEncryptedPkcs8(der.AsMemory(0, length));
                var password = RequirePassphrase(passphrase);
                try { rsa.ImportFromEncryptedPem(pem[..pemLength], password); }
                catch (CryptographicException) { throw new PemKeyException(PemKeyError.WrongPassphrase); }
                catch (ArgumentException) { throw Unsupported(); }
            }
            else ImportDer(rsa, data, pkcs1, PemKeyError.UnsupportedFormat);
            return rsa;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(der); }
    }

    static ReadOnlySpan<char> ReadLine(ref ReadOnlySpan<char> text)
    {
        var end = text.IndexOf('\n');
        if (end < 0) throw Unsupported();
        var line = text[..end].TrimEnd('\r');
        text = text[(end + 1)..];
        return line;
    }

    static string RequirePassphrase(string? passphrase) =>
        passphrase ?? throw new PemKeyException(PemKeyError.NeedsPassphrase);

    static PemKeyException Unsupported() => new(PemKeyError.UnsupportedFormat);

    static void CheckEncryptedPkcs8(ReadOnlyMemory<byte> data)
    {
        try
        {
            var reader = new AsnReader(data, AsnEncodingRules.BER);
            var encrypted = reader.ReadSequence();
            var algorithm = encrypted.ReadSequence();
            algorithm.ReadObjectIdentifier();
            if (algorithm.HasData) algorithm.ReadEncodedValue();
            algorithm.ThrowIfNotEmpty();
            if (encrypted.TryReadPrimitiveOctetString(out var ciphertext))
            {
                if (ciphertext.IsEmpty) throw Unsupported();
            }
            else
            {
                // BER can also encode the ciphertext as a constructed octet string.
                var assembled = encrypted.ReadOctetString();
                if (assembled.Length == 0) throw Unsupported();
                CryptographicOperations.ZeroMemory(assembled);
            }
            encrypted.ThrowIfNotEmpty();
            reader.ThrowIfNotEmpty();
        }
        catch (AsnContentException) { throw Unsupported(); }
    }

    static void ImportDer(RSA rsa, ReadOnlySpan<byte> data, bool pkcs1, PemKeyError error)
    {
        try
        {
            int used;
            if (pkcs1) rsa.ImportRSAPrivateKey(data, out used);
            else rsa.ImportPkcs8PrivateKey(data, out used);
            if (used != data.Length) throw new PemKeyException(error);
        }
        catch (CryptographicException) { throw new PemKeyException(error); }
    }

    static void ImportTraditional(RSA rsa, ReadOnlySpan<byte> ciphertext, byte[] iv, int keyLength, string passphrase)
    {
        using SymmetricAlgorithm cipher = iv.Length == 8 ? TripleDES.Create() : Aes.Create();
        var key = new byte[keyLength];
        var plaintext = new byte[ciphertext.Length];
        try
        {
            DeriveTraditionalKey(passphrase, iv.AsSpan(0, 8), key);
            cipher.Key = key;
            if (!cipher.TryDecryptCbc(ciphertext, iv, plaintext, out var length, PaddingMode.PKCS7))
                throw new PemKeyException(PemKeyError.WrongPassphrase);
            ImportDer(rsa, plaintext.AsSpan(0, length), pkcs1: true, PemKeyError.WrongPassphrase);
        }
        catch (CryptographicException) { throw new PemKeyException(PemKeyError.WrongPassphrase); }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    // Traditional OpenSSL PEM uses one MD5 round per EVP_BytesToKey block,
    // with the first eight IV bytes as salt, even for AES.
    static void DeriveTraditionalKey(ReadOnlySpan<char> passphrase, ReadOnlySpan<byte> salt, Span<byte> key)
    {
        const int digestSize = 16;
        var input = new byte[digestSize + Encoding.UTF8.GetByteCount(passphrase) + salt.Length];
        Span<byte> digest = stackalloc byte[digestSize];
        try
        {
            Encoding.UTF8.GetBytes(passphrase, input.AsSpan(digestSize));
            salt.CopyTo(input.AsSpan(input.Length - salt.Length));
            var data = input.AsSpan(digestSize);
            while (!key.IsEmpty)
            {
                MD5.HashData(data, digest);
                var length = Math.Min(key.Length, digestSize);
                digest[..length].CopyTo(key);
                key = key[length..];
                digest.CopyTo(input);
                data = input;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(digest);
        }
    }
}
