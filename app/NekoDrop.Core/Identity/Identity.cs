// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;

namespace NekoDrop;

/// <summary>
/// The receiver's TLS identity, made here so no OpenSSL is needed: the same
/// self-signed RSA-2048 certificate (CN=AirDrop receiver, one year) that
/// winawdl's airdrop\identity.py would create, in the files it looks for.
/// </summary>
public static class Identity
{
    public static string KeysDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "winawdl", "keys");

    public static void Ensure()
    {
        var cert = Path.Combine(KeysDir, "certificate.self-signed.pem");
        var key = Path.Combine(KeysDir, "key.self-signed.pem");
        if (File.Exists(cert) && File.Exists(key))
        {
            try
            {
                using var existing = X509Certificate2.CreateFromPemFile(cert);
                if (existing.NotAfter > DateTime.Now.AddDays(7))
                {
                    LockToCurrentUser(key);
                    return;
                }
            }
            catch (CryptographicException) { }
        }
        Directory.CreateDirectory(KeysDir);
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=AirDrop receiver", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var made = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(365));
        var pkcs8 = rsa.ExportPkcs8PrivateKey();
        try
        {
            var keyBytes = Encoding.ASCII.GetBytes(new string(PemEncoding.Write("PRIVATE KEY", pkcs8)) + "\n");
            try { WritePrivateFile(key, keyBytes); }
            finally { CryptographicOperations.ZeroMemory(keyBytes); }
        }
        finally { CryptographicOperations.ZeroMemory(pkcs8); }
        File.WriteAllText(cert, new string(PemEncoding.Write("CERTIFICATE", made.RawData)) + "\n");
    }

    /// <summary>
    /// Writes a private key / identity file atomically and restricts NTFS permissions
    /// to the current signed-in user and SYSTEM.
    /// </summary>
    internal static void WritePrivateFile(string path, ReadOnlySpan<byte> content)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(content);
                fs.Flush();
            }
            LockToCurrentUser(tmp);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
        }
    }

    internal static void LockToCurrentUser(string path)
    {
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (user.User is not { } sid) return;
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception) { }
    }
}
