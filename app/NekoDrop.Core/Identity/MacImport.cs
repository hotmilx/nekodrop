// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace NekoDrop;

internal enum MacImportError
{
    None, MissingFile, NeedsPassphrase, WrongPassphrase, UnsupportedKey, BadCertificate,
    KeyMismatch, ExpiredCertificate, BadRecord, ContactsUnreadable, ReadFailed, WriteFailed, Busy,
}

internal readonly record struct MacImportResult(MacImportError Error, string? MissingFile = null);

internal static partial class MacImport
{
    const string CertificateFile = "certificate.pem";
    const string KeyFile = "key.pem";
    const string RecordFile = "validation_record.cms";

    internal static MacImportResult Import(string folder, string? passphrase, string? contactsFile = null)
    {
        if (!AppleIdentity.Writer.Wait(0)) return new(MacImportError.Busy);
        var certificates = new X509Certificate2Collection();
        try
        {
            foreach (var name in new[] { CertificateFile, KeyFile, RecordFile })
                if (!File.Exists(Path.Combine(folder, name))) return new(MacImportError.MissingFile, name);

            var certificatePem = File.ReadAllText(Path.Combine(folder, CertificateFile));
            try { certificates.ImportFromPem(certificatePem); }
            catch (CryptographicException) { return new(MacImportError.BadCertificate); }
            if (certificates.Count == 0) return new(MacImportError.BadCertificate);

            using var key = PemKey.Read(Path.Combine(folder, KeyFile), passphrase);
            var publicKey = key.ExportRSAPublicKey();
            var leaf = certificates.FirstOrDefault(c => KeyMatches(c, publicKey)) ?? certificates[0];
            if (!KeyMatches(leaf, publicKey)) return new(MacImportError.KeyMismatch);
            if (leaf.NotAfter.ToUniversalTime() < DateTime.UtcNow) return new(MacImportError.ExpiredCertificate);
            var issuer = FindIssuer(leaf, certificates);

            var record = File.ReadAllBytes(Path.Combine(folder, RecordFile));
            if (!HasRecordHashes(record)) return new(MacImportError.BadRecord);

            string? contacts = null;
            if (contactsFile is not null)
            {
                try { contacts = ContactsVcf.Read(contactsFile).Hashes; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    return new(MacImportError.ContactsUnreadable);
                }
            }

            Install(leaf, issuer, key, record, contacts);
            return new(MacImportError.None);
        }
        catch (PemKeyException e)
        {
            return new(e.Error switch
            {
                PemKeyError.NeedsPassphrase => MacImportError.NeedsPassphrase,
                PemKeyError.WrongPassphrase => MacImportError.WrongPassphrase,
                _ => MacImportError.UnsupportedKey,
            });
        }
        catch (FileNotFoundException e) { return new(MacImportError.MissingFile, Path.GetFileName(e.FileName)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
        {
            return new(MacImportError.ReadFailed);
        }
        catch (IdentityWriteException) { return new(MacImportError.WriteFailed); }
        finally
        {
            foreach (var certificate in certificates) certificate.Dispose();
            AppleIdentity.Writer.Release();
        }
    }

    static bool KeyMatches(X509Certificate2 certificate, ReadOnlySpan<byte> expected)
    {
        using var key = certificate.GetRSAPublicKey();
        return key is not null && expected.SequenceEqual(key.ExportRSAPublicKey());
    }

    internal static X509Certificate2? FindIssuer(X509Certificate2 leaf, X509Certificate2Collection certificates)
    {
        // The engine accepts one intermediate DER certificate. Ignore the root and unrelated certificates.
        var issuedBy = leaf.IssuerName.RawData;
        return certificates.FirstOrDefault(candidate =>
        {
            var subject = candidate.SubjectName.RawData;
            return subject.AsSpan().SequenceEqual(issuedBy) &&
                !subject.AsSpan().SequenceEqual(candidate.IssuerName.RawData);
        });
    }

    static void Install(X509Certificate2 leaf, X509Certificate2? issuer, RSA key, byte[] record, string? contacts)
    {
        var outDir = AppleIdentity.Out;
        var identity = AppleIdentity.Dir;
        var pending = Path.Combine(outDir, $"identity-import-{Guid.NewGuid():N}");
        var previous = pending + "-previous";
        try
        {
            Directory.CreateDirectory(outDir);
            CreatePrivateDirectory(pending);
            File.WriteAllBytes(Path.Combine(pending, "certificate.der"), leaf.RawData);
            if (issuer is not null) File.WriteAllBytes(Path.Combine(pending, "intermediate.der"), issuer.RawData);
            var privateKey = key.ExportPkcs8PrivateKey();
            try { File.WriteAllBytes(Path.Combine(pending, "key.pk8.der"), privateKey); }
            finally { CryptographicOperations.ZeroMemory(privateKey); }
            File.WriteAllBytes(Path.Combine(pending, RecordFile), record);
            File.WriteAllText(Path.Combine(pending, "source.txt"), "mac");
            var oldContacts = Path.Combine(identity, ContactsVcf.HashFile);
            var newContacts = Path.Combine(pending, ContactsVcf.HashFile);
            if (contacts is not null) File.WriteAllText(newContacts, contacts);
            else if (File.Exists(oldContacts)) File.Copy(oldContacts, newContacts);

            var hadIdentity = Directory.Exists(identity);
            // Windows can't replace a non-empty directory by renaming over it.
            // Keep the previous identity available for rollback until the rename succeeds.
            if (hadIdentity) Directory.Move(identity, previous);
            try { Directory.Move(pending, identity); }
            catch
            {
                if (hadIdentity) Directory.Move(previous, identity);
                throw;
            }
            TryDelete(previous);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new IdentityWriteException(e);
        }
        finally { TryDelete(pending); }
    }

    sealed class IdentityWriteException(Exception cause) : Exception(null, cause);

    static void CreatePrivateDirectory(string path)
    {
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User ?? throw new UnauthorizedAccessException();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags descendants = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            descendants, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.ReadAndExecute,
            descendants, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }

    static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Minimal parser for the embedded XML plist. Engine-side twin: installer/nekodrop_identity.py record_hashes.
    internal static bool HasRecordHashes(byte[] record)
    {
        Span<byte> hash = stackalloc byte[32];
        foreach (Match array in HashArray().Matches(Encoding.Latin1.GetString(record)))
        {
            var body = array.Groups[1].Value;
            if (HexHash().IsMatch(body)) return true;
            foreach (Match match in DataHash().Matches(body))
                if (Convert.TryFromBase64Chars(match.Groups[1].ValueSpan, hash, out var length) && length == hash.Length)
                    return true;
        }
        return false;
    }

    [GeneratedRegex(@"<key>Validated(?:Email|Phone)Hashes</key>\s*<array>(.*?)</array>", RegexOptions.Singleline)]
    private static partial Regex HashArray();
    [GeneratedRegex(@"<string>\s*[0-9A-Fa-f]{64}\s*</string>")]
    private static partial Regex HexHash();
    [GeneratedRegex(@"<data>([A-Za-z0-9+/=\s]+)</data>")]
    private static partial Regex DataHash();
}
