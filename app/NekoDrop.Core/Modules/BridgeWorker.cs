// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;

namespace NekoDrop;

/// <summary>
/// A bridge worker process as BridgeEngine uses it: JSON lines in on stdin,
/// lines out on stdout (events) and stderr (log). A plain process for nekodrop's
/// own workers (<see cref="ProcessWorker"/>), an AppContainer sandbox for
/// third-party modules (<see cref="ModuleSandbox"/>).
/// </summary>
public interface IBridgeWorker : IDisposable
{
    bool HasExited { get; }
    /// <summary>A stdout line.</summary>
    event Action<string>? Output;
    /// <summary>A stderr line.</summary>
    event Action<string>? Error;
    /// <summary>Raised once when the process has gone.</summary>
    event Action? Exited;
    /// <summary>Starts reading the output (after the handlers are attached).</summary>
    void BeginReading();
    /// <summary>Writes one line and flushes. Throws IOException or InvalidOperationException when the worker is gone.</summary>
    void WriteLine(string line);
    bool WaitForExit(int milliseconds);
    /// <summary>Ends the worker and everything it started.</summary>
    void Kill();
}

/// <summary>An ordinary child process (nekodrop's own Python workers).</summary>
public sealed class ProcessWorker : IBridgeWorker
{
    readonly Process _process;
    int _exited;

    ProcessWorker(Process process)
    {
        _process = process;
        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) Output?.Invoke(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Error?.Invoke(e.Data); };
        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => { if (Interlocked.Exchange(ref _exited, 1) == 0) Exited?.Invoke(); };
    }

    /// <summary>Starts <paramref name="start"/> (stdio redirected by the caller); null when nothing started.</summary>
    public static ProcessWorker? Start(ProcessStartInfo start) =>
        Process.Start(start) is { } process ? new ProcessWorker(process) : null;

    public bool HasExited => _process.HasExited;
    public event Action<string>? Output;
    public event Action<string>? Error;
    public event Action? Exited;

    public void BeginReading()
    {
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public void WriteLine(string line)
    {
        _process.StandardInput.WriteLine(line);
        _process.StandardInput.Flush();
    }

    public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);
    public void Kill() => _process.Kill(entireProcessTree: true);
    public void Dispose() => _process.Dispose();
}
