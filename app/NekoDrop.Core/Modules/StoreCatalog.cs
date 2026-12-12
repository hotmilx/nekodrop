// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NekoDrop.Contracts;

namespace NekoDrop;

/// <summary>A module offered online: its manifest (the same plugin.json), where to get it and from whom.</summary>
public sealed record StoreEntry(
    PluginManifest Manifest,
    string Download,
    string Sha256,
    long Size,
    /// <summary>"official" for the reviewed store, else the source ("owner/repo").</summary>
    string Source,
    /// <summary>True only for entries of the official index whose signature checked out.</summary>
    bool Reviewed,
    /// <summary>The module's own repository, when it has one.</summary>
    string Repo);

/// <summary>
/// A theme offered online: an entry of the index's "themes" list (type "theme").
/// The package is an ordinary .nekotheme, installed per user like a dropped file.
/// </summary>
public sealed record ThemeEntry(
    string Id,
    string Name,
    string Author,
    string Version,
    /// <summary>An https link to a preview image, or "".</summary>
    string Preview,
    string Download,
    string Sha256,
    long Size,
    string Source,
    bool Reviewed);

/// <summary>
/// The online plugin store (docs/MODULE-GUIDE.md). The official index lives in
/// the nekodrop-store repository: modules get there only through a pull request
/// the maintainer reviews and merges, and CI signs index.json. nekodrop checks
/// that signature with the public key below, so a mirror can serve the bytes
/// but cannot change the list. Users may also add their own sources, any GitHub
/// repository that is a module (plugin.json at its root and a .nekoplugin in its
/// latest release) or a catalog (index.json at its root); those are shown as not
/// reviewed.
/// </summary>
public static class StoreCatalog
{
    public const string OfficialRepo = "zheznanohana/nekodrop-store";
    public const string Official = "official";
    const string Raw = "https://raw.githubusercontent.com/";
    /// <summary>
    /// ECDSA P-256 public keys (SubjectPublicKeyInfo) trusted to sign the official
    /// index.json; one signature from any of them is enough. The first is the key CI
    /// signs with (secret STORE_SIGNING_KEY); the second is a backup kept offline,
    /// never in CI. If the first is lost or leaked: sign with the backup, ship a
    /// release that drops the old key and adds a new backup, then retire the old
    /// key from CI. Old clients keep working through the backup until they update.
    /// </summary>
    internal static string[] PublicKeys => ServiceProtocol.OfficialStorePublicKeys;
    static readonly Regex RepoPattern = new(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant);
    static readonly Regex HexPattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    /// <summary>"owner/repo" from what a user typed (also a github.com URL), or null.</summary>
    public static string? NormalizeRepo(string text)
    {
        var t = text.Trim().TrimEnd('/');
        foreach (var prefix in new[] { "https://github.com/", "http://github.com/", "github.com/" })
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) t = t[prefix.Length..];
        if (t.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) t = t[..^4];
        return RepoPattern.IsMatch(t) && !t.Contains("..") ? t : null;
    }

    /// <summary>
    /// True when <paramref name="signatures"/> holds a signature of <paramref name="data"/>
    /// by one of the trusted keys: one base64 DER signature per line (index.json.sig
    /// may carry several while keys are being rotated).
    /// </summary>
    public static bool Verify(byte[] data, string signatures, IEnumerable<string>? publicKeys = null) =>
        ServiceProtocol.VerifyEcdsaP256(data, signatures, publicKeys ?? PublicKeys);

    /// <summary>
    /// Reads an index.json: {"format": 1, "plugins": [{"manifest": {plugin.json},
    /// "download": "https://…", "sha256": "…", "size": n, "repo": "owner/name"}]}.
    /// Entries that do not check out are skipped, and why goes to <paramref name="problems"/>.
    /// </summary>
    public static List<StoreEntry> ParseIndex(string json, string source, bool reviewed, List<string>? problems = null)
    {
        var list = new List<StoreEntry>();
        if (JsonNode.Parse(json) is not JsonObject root || (root["plugins"] is not JsonArray && root["themes"] is not JsonArray))
            throw new FormatException("index.json has no plugins list");
        foreach (var node in root["plugins"] as JsonArray ?? [])
        {
            try
            {
                // Kinds of entry a later version adds are skipped, not reported.
                if (node is JsonObject typed && typed["type"] is JsonValue type && (string?)type is { } kind && kind != "plugin") continue;
                if (node is not JsonObject o || o["manifest"] is not JsonObject manifest) throw new FormatException("an entry has no manifest");
                var m = PluginManifest.Parse(manifest.ToJsonString());
                var download = (string?)o["download"] ?? "";
                var sha = ((string?)o["sha256"] ?? "").ToLowerInvariant();
                long size = o["size"] is JsonValue sv && sv.TryGetValue<long>(out var n) ? n : 0;
                var repo = NormalizeRepo((string?)o["repo"] ?? "") ?? "";
                if (!Uri.TryCreate(download, UriKind.Absolute, out var uri) || uri.Scheme != "https") throw new FormatException($"{m.Id}: the download must be an https link");
                if (!HexPattern.IsMatch(sha)) throw new FormatException($"{m.Id}: no SHA-256");
                if (size < 0 || size > PluginInstaller.MaxPackageBytes) throw new FormatException($"{m.Id}: size");
                if (list.Any(e => e.Manifest.Id == m.Id)) continue;
                list.Add(new StoreEntry(m, download, sha, size, source, reviewed, repo));
            }
            catch (Exception e) when (e is FormatException or InvalidOperationException) { problems?.Add(e.Message); }
        }
        return list;
    }

    static readonly Regex ThemeIdPattern = new(@"^[a-z0-9][a-z0-9_-]{0,47}$", RegexOptions.CultureInvariant);

    /// <summary>The "themes" list of an index (entries of type "theme"); bad entries are reported and skipped.</summary>
    public static List<ThemeEntry> ParseThemes(string json, string source, bool reviewed, List<string>? problems = null)
    {
        var list = new List<ThemeEntry>();
        if (JsonNode.Parse(json) is not JsonObject root || root["themes"] is not JsonArray themes) return list;
        foreach (var node in themes)
        {
            try
            {
                if (node is not JsonObject o) throw new FormatException("a theme entry is not an object");
                if (((string?)o["type"] ?? "theme") != "theme") continue;
                var id = (string?)o["id"] ?? "";
                if (!ThemeIdPattern.IsMatch(id)) throw new FormatException($"theme '{id}': bad id");
                var name = ((string?)o["name"] ?? "").Trim();
                if (name.Length is 0 or > 80) throw new FormatException($"theme {id}: name");
                var author = ((string?)o["author"] ?? "").Trim();
                var version = ((string?)o["version"] ?? "").Trim();
                var download = (string?)o["download"] ?? "";
                var preview = (string?)o["preview"] ?? "";
                var sha = ((string?)o["sha256"] ?? "").ToLowerInvariant();
                long size = o["size"] is JsonValue sv && sv.TryGetValue<long>(out var n) ? n : 0;
                if (!IsHttps(download)) throw new FormatException($"theme {id}: the download must be an https link");
                if (preview.Length > 0 && !IsHttps(preview)) throw new FormatException($"theme {id}: the preview must be an https link");
                if (!HexPattern.IsMatch(sha)) throw new FormatException($"theme {id}: no SHA-256");
                if (size < 0 || size > ThemeFormat.MaxZipPackBytes) throw new FormatException($"theme {id}: size");
                if (list.Any(e => e.Id == id)) continue;
                list.Add(new ThemeEntry(id, name, author, version, preview, download, sha, size, source, reviewed));
            }
            catch (Exception e) when (e is FormatException or InvalidOperationException) { problems?.Add(e.Message); }
        }
        return list;

        static bool IsHttps(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https";
    }

    /// <summary>A module repository: plugin.json at its root, a .nekoplugin in the latest release with GitHub's SHA-256 digest.</summary>
    public static StoreEntry ParseModuleRepo(string repo, string pluginJson, string releaseJson)
    {
        var m = PluginManifest.Parse(pluginJson);
        if (JsonNode.Parse(releaseJson) is not JsonObject release || release["assets"] is not JsonArray assets)
            throw new FormatException($"{repo}: no release");
        foreach (var a in assets.OfType<JsonObject>())
        {
            var name = (string?)a["name"] ?? "";
            if (!name.EndsWith(".nekoplugin", StringComparison.OrdinalIgnoreCase)) continue;
            var digest = (string?)a["digest"] ?? "";
            if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || !HexPattern.IsMatch(digest[7..].ToLowerInvariant()))
                throw new FormatException($"{repo}: the release gives no SHA-256 for {name}");
            var url = (string?)a["browser_download_url"] ?? "";
            if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) throw new FormatException($"{repo}: download link");
            long size = a["size"] is JsonValue sv && sv.TryGetValue<long>(out var n) ? n : 0;
            return new StoreEntry(m, url, digest[7..].ToLowerInvariant(), size, repo, false, repo);
        }
        throw new FormatException($"{repo}: the latest release has no .nekoplugin");
    }

    /// <summary>GitHub URLs and the same through the updater's mirrors (they only carry bytes that are checked).</summary>
    static IEnumerable<string> Candidates(string url) =>
        url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) || url.StartsWith(Raw, StringComparison.OrdinalIgnoreCase)
            ? new[] { url }.Concat(Updater.Mirrors.Select(m => m.TrimEnd('/') + "/" + url))
            : [url];

    static HttpClient Client(TimeSpan timeout)
    {
        var c = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(10) })
        { Timeout = timeout };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("nekodrop-store");
        return c;
    }

    /// <summary>The text at a URL (GitHub first, then mirrors), or null when none answered; 404 is null at once.</summary>
    static async Task<byte[]?> Get(HttpClient http, string url, bool mirrors = true)
    {
        foreach (var candidate in mirrors ? Candidates(url) : [url])
        {
            try
            {
                using var resp = await http.GetAsync(candidate);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound && candidate == url) return null;
                if (!resp.IsSuccessStatusCode) continue;
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                if (bytes.Length > 4 * 1024 * 1024) return null;
                return bytes;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { }
        }
        return null;
    }

    /// <summary>
    /// Everything the store offers: the official index (signed) and each source the
    /// user added. Problems (unreachable, bad signature, bad entries) come back as text.
    /// </summary>
    public static async Task<(List<StoreEntry> Entries, List<string> Problems)> Load(IEnumerable<string> sources) =>
        await Load(sources, null);

    /// <summary>As <see cref="Load(IEnumerable{string})"/>, also collecting the themes the indexes list.</summary>
    public static async Task<(List<StoreEntry> Entries, List<string> Problems)> Load(IEnumerable<string> sources, List<ThemeEntry>? themes)
    {
        var repos = sources.Select(NormalizeRepo).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var entries = new List<StoreEntry>();
        var problems = new List<string>();
        using var http = Client(TimeSpan.FromSeconds(20));

        var index = await Get(http, $"{Raw}{OfficialRepo}/main/index.json");
        var sig = await Get(http, $"{Raw}{OfficialRepo}/main/index.json.sig");
        if (index is null) problems.Add(L.T("store.online.unreachable"));
        else if (sig is null || !Verify(index, Encoding.ASCII.GetString(sig))) problems.Add(L.T("store.online.badSignature"));
        else
            try
            {
                var text = Encoding.UTF8.GetString(index);
                entries.AddRange(ParseIndex(text, Official, reviewed: true, problems));
                themes?.AddRange(ParseThemes(text, Official, reviewed: true, problems));
            }
            catch (Exception e) when (e is FormatException or JsonException) { problems.Add(e.Message); }

        foreach (var repo in repos)
        {
            try
            {
                var catalog = await Get(http, $"{Raw}{repo}/HEAD/index.json");
                if (catalog is not null)
                {
                    var text = Encoding.UTF8.GetString(catalog);
                    foreach (var e in ParseIndex(text, repo, reviewed: false, problems))
                        if (!entries.Any(x => x.Manifest.Id == e.Manifest.Id)) entries.Add(e);
                    if (themes is not null)
                        foreach (var t in ParseThemes(text, repo, reviewed: false, problems))
                            if (!themes.Any(x => x.Id == t.Id)) themes.Add(t);
                    continue;
                }
                var plugin = await Get(http, $"{Raw}{repo}/HEAD/plugin.json");
                if (plugin is null) { problems.Add(L.F("store.online.notModule", repo)); continue; }
                var release = await Get(http, $"https://api.github.com/repos/{repo}/releases/latest", mirrors: false);
                if (release is null) { problems.Add(L.F("store.online.noRelease", repo)); continue; }
                var entry = ParseModuleRepo(repo, Encoding.UTF8.GetString(plugin), Encoding.UTF8.GetString(release));
                if (!entries.Any(x => x.Manifest.Id == entry.Manifest.Id)) entries.Add(entry);
            }
            catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException) { problems.Add($"{repo}: {e.Message}"); }
        }
        return (entries, problems);
    }

    /// <summary>Downloads an entry's package into <paramref name="folder"/> and checks size and SHA-256; null when it failed.</summary>
    public static Task<string?> Download(StoreEntry entry, string folder, IProgress<int>? progress) =>
        Download(entry.Download, Path.Combine(folder, $"{entry.Manifest.Id}-{entry.Manifest.Version}.nekoplugin"),
                 entry.Sha256, entry.Size, PluginInstaller.MaxPackageBytes, progress);

    /// <summary>Downloads a theme's .nekotheme into <paramref name="folder"/> and checks size and SHA-256; null when it failed.</summary>
    public static Task<string?> Download(ThemeEntry entry, string folder, IProgress<int>? progress) =>
        Download(entry.Download, Path.Combine(folder, entry.Id + ThemeFormat.FileExtension), entry.Sha256, entry.Size, ThemeFormat.MaxZipPackBytes, progress);

    /// <summary>A theme's preview image (at most 2 MB), or null.</summary>
    public static async Task<byte[]?> Preview(ThemeEntry entry)
    {
        if (entry.Preview.Length == 0) return null;
        using var http = Client(TimeSpan.FromSeconds(20));
        var bytes = await Get(http, entry.Preview);
        return bytes is { Length: > 0 and <= 2 * 1024 * 1024 } ? bytes : null;
    }

    static async Task<string?> Download(string url, string path, string sha256, long size, long limit, IProgress<int>? progress)
    {
        using var http = Client(TimeSpan.FromMinutes(30));
        foreach (var candidate in Candidates(url))
        {
            try
            {
                using var resp = await http.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead);
                if (!resp.IsSuccessStatusCode) continue;
                var total = resp.Content.Headers.ContentLength ?? size;
                if (total > limit) return null;
                await using (var src = await resp.Content.ReadAsStreamAsync())
                await using (var dst = File.Create(path))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int read;
                    while ((read = await src.ReadAsync(buffer)) > 0)
                    {
                        done += read;
                        if (done > limit) throw new IOException("too large");
                        await dst.WriteAsync(buffer.AsMemory(0, read));
                        if (total > 0) progress?.Report((int)(done * 100 / total));
                    }
                }
                if (string.Equals(PluginInstaller.Sha256(path), sha256, StringComparison.OrdinalIgnoreCase)) return path;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { }
            try { File.Delete(path); } catch (Exception) { }
        }
        return null;
    }

    /// <summary>
    /// Makes a .nekoplugin from a module folder (plugin.json at its root), as
    /// scripts\pack-plugin.ps1 does; checks the manifest first. Returns the file.
    /// </summary>
    public static string Pack(string folder, string outFolder)
    {
        folder = Path.GetFullPath(folder).TrimEnd('\\');
        var m = PluginManifest.Parse(File.ReadAllText(Path.Combine(folder, PluginManifest.FileName)));
        if (!File.Exists(Path.Combine(folder, m.Entry))) throw new FormatException($"plugin.json: the entry {m.Entry} is not in the folder");
        Directory.CreateDirectory(outFolder);
        var target = Path.Combine(outFolder, $"{m.Id}-{m.Version}.nekoplugin");
        if (File.Exists(target)) File.Delete(target);
        using var zip = System.IO.Compression.ZipFile.Open(target, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var rel = file[(folder.Length + 1)..];
            if (rel.Split('\\').Any(p => p is "__pycache__" or ".git")) continue;
            System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, file, rel.Replace('\\', '/'), System.IO.Compression.CompressionLevel.Optimal);
        }
        return target;
    }

    /// <summary>
    /// The page in the store repository where a module is submitted from the app
    /// (an issue form; its fields are filled in, the user drops the file in).
    /// Only the module's id, version and SHA-256 go into the link.
    /// </summary>
    public static string SubmitUrl(PluginManifest m, string sha256) =>
        $"https://github.com/{OfficialRepo}/issues/new?template=submit.yml" +
        $"&title={Uri.EscapeDataString($"Submit {m.Id} {m.Version}")}" +
        $"&id={Uri.EscapeDataString(m.Id)}&version={Uri.EscapeDataString(m.Version)}&sha256={sha256}";
}
