// SPDX-License-Identifier: GPL-2.0-only
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NekoDrop;

internal static class ContactsVcf
{
    internal const string HashFile = "contact_hashes.txt";

    /// <summary>The country of phone numbers written without one, for the contact hashes.</summary>
    internal static string CountryCode()
    {
        var region = RegionInfo.CurrentRegion.TwoLetterISORegionName;
        return region switch { "TW" => "886", "HK" => "852", "MO" => "853", "SG" => "65", "US" or "CA" => "1", "JP" => "81", "KR" => "82", _ => "86" };
    }

    /// <summary>Replace the contacts for the currently imported Mac identity. Returns how many people.</summary>
    internal static int Import(string vcf)
    {
        var (hashes, people) = Read(vcf);
        var pending = Path.Combine(AppleIdentity.Dir, $"{HashFile}.{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(pending, hashes);
            File.Move(pending, Path.Combine(AppleIdentity.Dir, HashFile), overwrite: true);
        }
        finally { File.Delete(pending); }
        return people;
    }

    internal static (string Hashes, int People) Read(string vcf, string? countryCode = null)
    {
        countryCode ??= CountryCode();
        var text = File.ReadAllText(vcf);
        var hashes = new HashSet<string>();
        var people = 0;
        foreach (var raw in Regex.Split(text, "\r?\n(?![ \t])")) // unfolded lines
        {
            var line = Regex.Replace(raw, @"\r?\n[ \t]", ""); // a continuation starts with a space or a tab (#313)
            if (line.StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase)) { people++; continue; }
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var name = line[..colon].Split(';')[0];
            var dot = name.LastIndexOf('.');
            if (dot >= 0) name = name[(dot + 1)..]; // item1.EMAIL
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("EMAIL", StringComparison.OrdinalIgnoreCase))
                foreach (var s in new[] { value.ToLowerInvariant(), value }) hashes.Add(Sha(s));
            else if (name.Equals("TEL", StringComparison.OrdinalIgnoreCase))
                foreach (var s in PhoneSpellings(value, countryCode)) hashes.Add(Sha(s));
        }
        return (string.Join("\n", hashes), people);
    }

    static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    /// <summary>Phone spellings to compare with the hashes in an AirDrop validation record.</summary>
    static List<string> PhoneSpellings(string raw, string cc)
    {
        if (raw.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            // URI parameters such as ;ext=42 are not part of the phone number.
            raw = raw[4..].Split(';', 2)[0];
        }
        raw = raw.TrimStart();
        var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length < 5) return [];
        string e164 = raw.StartsWith('+') ? "+" + digits
            : digits.StartsWith("00") ? "+" + digits[2..]
            : cc == "1" && digits.Length == 10 ? "+1" + digits
            : cc == "1" && digits.Length == 11 && digits[0] == '1' ? "+" + digits
            : digits.Length == 11 && digits[0] == '1' ? "+86" + digits
            : digits.StartsWith('0') ? "+" + cc + digits[1..]
            : "+" + digits;
        var variants = new List<string> { e164, e164[1..], digits };
        if (e164.StartsWith("+" + cc)) variants.Add("0" + e164[(cc.Length + 1)..]);
        if (e164.StartsWith("+86")) variants.Add(e164[3..]);
        return variants;
    }
}
