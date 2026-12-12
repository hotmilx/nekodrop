// SPDX-License-Identifier: GPL-2.0-only
using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace NekoDrop.Service;

/// <summary>
/// Asynchronous bounded log writer for %ProgramData%\nekodrop\service.log
/// with size-based rotation and admin-locked directory checks.
/// </summary>
internal static class ServiceLogger
{
    static readonly object LogFileLock = new();
    /// <summary>service.log moves to service.log.1 at this size (the radio adds ~3 lines every 5 s).</summary>
    const long LogFileLimit = 8 * 1024 * 1024;
    static readonly Channel<string> LogQueue =
        Channel.CreateBounded<string>(new BoundedChannelOptions(8192)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    static readonly Task LogWriterTask = Task.Run(DrainLogQueueAsync);
    static bool _logDirSecured;

    public static void Enqueue(string line)
    {
        // Invariant: a Saudi region would write the year 1448 (#384).
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        LogQueue.Writer.TryWrite($"{stamp} {line}");
    }

    public static void Flush()
    {
        try
        {
            LogQueue.Writer.TryComplete();
            LogWriterTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception) { }
    }

    static async Task DrainLogQueueAsync()
    {
        StreamWriter? writer = null;
        string logPath = Path.Combine(ServiceConfig.Folder, "service.log");
        long written = 0;
        try
        {
            while (await LogQueue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                try
                {
                    lock (LogFileLock)
                    {
                        if (!_logDirSecured)
                        {
                            ServiceConfig.EnsureSecureDirectory();
                            _logDirSecured = true;
                        }
                        if (writer is null)
                        {
                            ServiceConfig.RejectReparsePoint(logPath);
                            var fs = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                            written = fs.Length;
                            writer = new StreamWriter(fs, new UTF8Encoding(false));
                        }
                        while (LogQueue.Reader.TryRead(out var entry))
                        {
                            if (written > LogFileLimit)
                            {
                                writer.Dispose();
                                writer = null;
                                var old = logPath + ".1";
                                ServiceConfig.RejectReparsePoint(old);
                                File.Move(logPath, old, true);
                                var fs = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                                written = 0;
                                writer = new StreamWriter(fs, new UTF8Encoding(false));
                            }
                            writer.WriteLine(entry);
                            written += entry.Length + 2;
                        }
                        writer.Flush();
                    }
                }
                catch (Exception)
                {
                    // Dispose flushes again and throws again on a full disk: that
                    // must not end the only log writer.
                    try { writer?.Dispose(); } catch (Exception) { }
                    writer = null;
                    _logDirSecured = false;
                }
            }
        }
        finally
        {
            writer?.Dispose();
        }
    }
}
