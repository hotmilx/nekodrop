// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace NekoDrop;

/// <summary>
/// The values of each module's own settings (plugin.json "settings"), one file per
/// module: %LocalAppData%\nekodrop\module-settings\&lt;id&gt;.json, {"key": "value"}.
/// Kept out of settings.json so modules do not grow it. Values of "secret"
/// settings are encrypted for the current Windows user (DPAPI) and stored as
/// "dpapi:&lt;base64&gt;"; the module gets them in plain text in its config message.
/// </summary>
public static class ModuleSettings
{
    const string SecretPrefix = "dpapi:";
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("nekodrop module setting");
    static readonly object Gate = new();

    /// <summary>The folder; the self-test points it elsewhere.</summary>
    internal static string Folder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nekodrop", "module-settings");

    internal static bool IsId(string id) =>
        id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-') && id.Trim('.').Length > 0;

    static string FileOf(string id)
    {
        if (!IsId(id))
            throw new ArgumentException("not a module id: " + id);
        return Path.Combine(Folder, id + ".json");
    }

    /// <summary>The module's stored values (secrets decrypted); empty when it has none.</summary>
    public static Dictionary<string, string> Load(string id)
    {
        lock (Gate)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var path = FileOf(id);
                if (!File.Exists(path)) return values;
                var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
                foreach (var (key, value) in stored)
                    if (value.StartsWith(SecretPrefix, StringComparison.Ordinal))
                    {
                        if (Unprotect(value[SecretPrefix.Length..]) is { } plain) values[key] = plain;
                    }
                    else values[key] = value;
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or ArgumentException) { }
            return values;
        }
    }

    /// <summary>Stores one value; a secret is encrypted first.</summary>
    public static void Save(string id, string key, string value, bool secret)
    {
        lock (Gate)
        {
            var path = FileOf(id);
            Dictionary<string, string> stored = [];
            try { if (File.Exists(path)) stored = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? []; }
            catch (Exception e) when (e is IOException or JsonException) { }
            stored[key] = secret ? SecretPrefix + Protect(value) : value;
            Directory.CreateDirectory(Folder);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>Forgets a module's values and its permission switches (it was uninstalled).</summary>
    public static void Delete(string id) { lock (Gate) if (File.Exists(FileOf(id))) File.Delete(FileOf(id)); }

    /// <summary>
    /// 2.7.4 kept these values in settings.json (Settings.PluginSettings): move them
    /// into the per-module files once. Secrets did not exist then. True when anything moved.
    /// </summary>
    internal static bool Migrate(Settings settings)
    {
        if (settings.PluginSettings is not { Count: > 0 } old) return false;
        foreach (var (id, values) in old)
            foreach (var (key, value) in values)
                try { Save(id, key, value, secret: false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        settings.PluginSettings = null;
        return true;
    }

    // ---- DPAPI (crypt32), so no extra package is needed

    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr mem);

    const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    static byte[]? Run(byte[] data, bool protect)
    {
        var input = GCHandle.Alloc(data, GCHandleType.Pinned);
        var salt = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var inBlob = new Blob { Size = data.Length, Data = input.AddrOfPinnedObject() };
            var saltBlob = new Blob { Size = Entropy.Length, Data = salt.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref inBlob, "nekodrop", ref saltBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref saltBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob);
            if (!ok) return null;
            try
            {
                var result = new byte[outBlob.Size];
                Marshal.Copy(outBlob.Data, result, 0, outBlob.Size);
                return result;
            }
            finally { LocalFree(outBlob.Data); }
        }
        finally { input.Free(); salt.Free(); }
    }

    internal static string Protect(string plain) =>
        Convert.ToBase64String(Run(Encoding.UTF8.GetBytes(plain), protect: true) ?? throw new IOException("could not encrypt the setting"));

    internal static string? Unprotect(string base64)
    {
        try { return Run(Convert.FromBase64String(base64), protect: false) is { } plain ? Encoding.UTF8.GetString(plain) : null; }
        catch (FormatException) { return null; }
    }
}
