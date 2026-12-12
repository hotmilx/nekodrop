// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>
/// The native AirDrop engine (nekodrop-airdrop.exe, rust\crates\nekodrop-airdrop),
/// run in the user's session: it receives into the user's own folder and its
/// Bluetooth beacon runs where WinRT Bluetooth is allowed. It keeps winawdl's
/// engine.py protocol: one JSON command a line in, one event a line out.
/// </summary>
public sealed class Engine
{
    Process? _process;
    bool _retiring;

    public event Action<Process, JsonObject>? Event;
    public event Action<string>? Log;
    public bool Running => !_retiring && _process is { HasExited: false };
    public bool IsCurrent(Process source) => !_retiring && ReferenceEquals(source, _process);
    public bool IsRetiring(Process source) => _retiring && ReferenceEquals(source, _process);

    static string Root => AppContext.BaseDirectory;

    static string? Binary()
    {
        foreach (var candidate in new[]
                 {
                     Path.Combine(Root, "nekodrop-airdrop.exe"),
                     // A development checkout.
                     Path.GetFullPath(Path.Combine(Root, @"..\..\..\..\..\rust\target\release\nekodrop-airdrop.exe")),
                     Path.GetFullPath(Path.Combine(Root, @"..\..\..\..\..\rust\target\debug\nekodrop-airdrop.exe")),
                 })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    // Capture the user's current choices on the dispatcher before starting the engine on a worker.
    sealed record Options(string DeviceName, string SaveFolder, bool Ask, string ServiceId,
                          string MediaFormat, bool AppleIdOn, string Receive, bool PreserveTimestamps);

    public async Task StartAsync(Settings s)
    {
        if (s.ServiceId.Length != 12)
        {
            s.ServiceId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            s.Save();
        }
        var options = new Options(s.DeviceName, s.SaveFolder, s.Ask, s.ServiceId, s.MediaFormat, s.AppleIdOn, s.Receive, s.PreserveTimestamps);
        var process = await Task.Run(() => Launch(options));
        _process = process;
        _retiring = false;
        process.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            try { if (JsonNode.Parse(e.Data) is JsonObject o) Event?.Invoke(process, o); }
            catch (System.Text.Json.JsonException) { Log?.Invoke(e.Data); }
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log?.Invoke(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (s.DeviceName != options.DeviceName || s.SaveFolder != options.SaveFolder ||
            s.Ask != options.Ask || s.PreserveTimestamps != options.PreserveTimestamps)
            Apply(s);
    }

    static Process Launch(Options s)
    {
        var binary = Binary() ?? throw new FileNotFoundException("nekodrop-airdrop.exe not found");
        Directory.CreateDirectory(s.SaveFolder);
        var psi = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // Commands carry names and paths: UTF-8 whatever the console code page is.
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(binary)!,
        };
        psi.ArgumentList.Add("--name");
        psi.ArgumentList.Add(s.DeviceName);
        psi.ArgumentList.Add("--outdir");
        psi.ArgumentList.Add(s.SaveFolder);
        if (!s.Ask) psi.ArgumentList.Add("--take-all");
        psi.Environment["NEKODROP_SERVICE_ID"] = s.ServiceId; /* one device on the iPhone across restarts */
        psi.Environment["NEKODROP_PRESERVE_TIMESTAMPS"] = s.PreserveTimestamps ? "1" : "0";
        if (s.MediaFormat == "original") psi.Environment["NEKODROP_MEDIA_MODE"] = "original";
        // Contacts Only: the Apple ID identity (see installer\\nekodrop_identity.py).
        if (s.AppleIdOn && AppleIdentity.Present)
        {
            psi.Environment["NEKODROP_IDENTITY"] = AppleIdentity.Dir;
            psi.Environment["NEKODROP_RECEIVE"] = s.Receive == "contacts" ? "contacts" : "everyone";
        }
        return Process.Start(psi) ?? throw new InvalidOperationException("the engine did not start");
    }

    readonly object _stdinLock = new();

    bool Send(JsonObject command)
    {
        var proc = _process;
        if (!Running || proc is null) return false;
        try
        {
            var line = command.ToJsonString();
            lock (_stdinLock)
            {
                if (!Running) return false;
                proc.StandardInput.WriteLine(line);
                proc.StandardInput.Flush();
            }
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    public void Look(bool on) => Send(new JsonObject { ["do"] = "look", ["on"] = on });
    public bool Answer(string id, bool accept) => Send(new JsonObject { ["do"] = "answer", ["id"] = id, ["accept"] = accept });
    public void Cancel(string id) => Send(new JsonObject { ["do"] = "cancel", ["id"] = id });

    public bool SendFiles(string id, string peer, IEnumerable<string> files, byte[]? fileIcon = null)
    {
        var list = new JsonArray();
        foreach (var f in files) list.Add(f);
        var cmd = new JsonObject { ["do"] = "send", ["id"] = id, ["peer"] = peer, ["files"] = list };
        if (fileIcon is { Length: >= 16 and <= 98_304 })
            cmd["icon"] = Convert.ToBase64String(fileIcon);
        return Send(cmd);
    }

    public bool SendUrls(string id, string peer, IEnumerable<string> urls)
    {
        var list = new JsonArray();
        foreach (var u in urls) list.Add(u);
        return Send(new JsonObject { ["do"] = "send", ["id"] = id, ["peer"] = peer, ["urls"] = list });
    }

    public void Apply(Settings s) =>
        Send(new JsonObject
        {
            ["do"] = "set",
            ["name"] = s.DeviceName,
            ["folder"] = s.SaveFolder,
            ["ask"] = s.Ask,
            ["preserveTimestamps"] = s.PreserveTimestamps,
        });

    // All lifecycle requests originate on the dispatcher. Retire this exact process
    // before waiting so queued events and UI commands cannot reach a replacement.
    public async Task<bool> StopAsync()
    {
        if (_process is not { } process) return false;
        _retiring = true;
        await Task.Run(async () =>
        {
            if (process.HasExited) return;
            // A child with a backed-up stdin must still hit the exit deadline.
            var quit = Task.Run(() =>
            {
                try { process.StandardInput.WriteLine("{\"do\":\"quit\"}"); process.StandardInput.Flush(); }
                catch (IOException) { }
                catch (InvalidOperationException) { }
            });
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                if (!process.WaitForExit(3000)) throw new TimeoutException("the previous engine did not exit");
            }
            await quit;
        });
        // Redirected stdout can still hold a final transfer result after process exit.
        using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await process.WaitForExitAsync(drain.Token); }
        catch (OperationCanceledException) when (drain.IsCancellationRequested) { }
        process.Dispose();
        _process = null;
        return true;
    }
}
