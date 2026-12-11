// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace NekoDrop;

public sealed partial class App
{
    readonly Dictionary<string, SpeedMeter> _rxSpeed = [];
    readonly Dictionary<string, SpeedMeter> _txSpeed = [];

    sealed class SpeedMeter
    {
        readonly long _startMs;
        long _lastMs;
        double _lastBytes;
        double _smoothedBps;
        bool _hasRate;

        public SpeedMeter(double initialBytes, long nowMs)
        {
            _startMs = nowMs;
            _lastMs = nowMs;
            _lastBytes = initialBytes;
        }

        public double? Sample(double doneBytes, long nowMs)
        {
            var dt = nowMs - _lastMs;
            if (doneBytes > _lastBytes && dt >= 250)
            {
                var inst = (doneBytes - _lastBytes) * 1000.0 / dt;
                _smoothedBps = _hasRate ? _smoothedBps * 0.65 + inst * 0.35 : inst;
                _hasRate = true;
                _lastBytes = doneBytes;
                _lastMs = nowMs;
            }
            if (_hasRate) return _smoothedBps;
            var totalDt = nowMs - _startMs;
            return doneBytes > 0 && totalDt >= 250 ? doneBytes * 1000.0 / totalDt : null;
        }
    }

    static string? UpdateSpeed(Dictionary<string, SpeedMeter> map, string id, double doneBytes)
    {
        var now = Environment.TickCount64;
        if (!map.TryGetValue(id, out var meter))
        {
            meter = new SpeedMeter(doneBytes, now);
            map[id] = meter;
        }
        var bps = meter.Sample(doneBytes, now);
        if (bps is null || bps.Value < 1024) return null;
        return bps.Value >= 1024 * 1024
            ? $"{bps.Value / (1024.0 * 1024.0):0.0} MB/s"
            : $"{bps.Value / 1024.0:0.0} KB/s";
    }


    /// <summary>The engine's events and stderr, kept in %LocalAppData%\nekodrop\engine.log (1 MB, one old copy).</summary>
    /// <summary>
    /// A module's call (docs/MODULE-GUIDE.md), already checked against its
    /// permissions: notify, open_url (the user agrees each time), clipboard, read_clipboard, show_dialog.
    /// </summary>
    void OnPluginCall(PluginBridgeEngine engine, string name, JsonObject args, long seq)
    {
        string Str(string key, int max)
        {
            var s = args[key] is JsonValue v && v.TryGetValue<string>(out var t) ? t.Trim() : "";
            return s.Length > max ? s[..max] : s;
        }
        var who = engine.Manifest.DisplayName;
        EngineLog($"plugin {engine.Manifest.Id}: call {name}");
        switch (name)
        {
            case "notify":
            {
                var title = Str("title", 64);
                if (title.Length == 0) { engine.Reply(seq, false, "title is missing"); return; }
                var error = Shell.PluginToast(who, title, Str("text", 256));
                engine.Reply(seq, error is null, error is null ? null : "not shown: " + error);
                return;
            }
            case "open_url":
            {
                if (!Uri.TryCreate(Str("url", 2048), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                { engine.Reply(seq, false, "only http and https links"); return; }
                bool yes = new ConfirmWindow(who, L.F("plugin.openUrlAsk", who, uri.AbsoluteUri), L.T("plugin.open")).ShowDialog() == true;
                if (yes)
                    try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { engine.Reply(seq, false, "could not open"); return; }
                engine.Reply(seq, yes, yes ? null : "declined");
                return;
            }
            case "clipboard":
            {
                var text = Str("text", 65536);
                if (text.Length == 0) { engine.Reply(seq, false, "text is missing"); return; }
                try { Clipboard.SetText(text); }
                catch (ExternalException) { engine.Reply(seq, false, "the clipboard is busy"); return; }
                Shell.PluginToast(who, L.T("plugin.copied"), text.Length > 80 ? text[..80] + "…" : text);
                engine.Reply(seq, true);
                return;
            }
            case "read_clipboard":
            {
                try
                {
                    // Password managers mark what they copy; that stays private.
                    if (Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing")) { engine.Reply(seq, false, "private"); return; }
                    var text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
                    engine.Reply(seq, true, text: text.Length > 65536 ? text[..65536] : text);
                }
                catch (ExternalException) { engine.Reply(seq, false, "the clipboard is busy"); }
                return;
            }
            case "show_dialog":
                ShowModuleDialog(engine, ModuleDialog.Parse(args), seq);
                return;
            default:
                engine.Reply(seq, false, "unknown call");
                return;
        }
    }

    readonly Dictionary<PluginBridgeEngine, ModuleDialogWindow> _moduleDialogs = [];

    /// <summary>Not modal: nekodrop and other modules go on while it waits. The engine allows one a module.</summary>
    void ShowModuleDialog(PluginBridgeEngine engine, ModuleDialog dialog, long seq)
    {
        var window = new ModuleDialogWindow(engine.Manifest.DisplayName, dialog);
        _moduleDialogs[engine] = window;
        window.Closed += (_, _) =>
        {
            // Removed already: the module ended (CloseModuleDialog).
            if (!_moduleDialogs.Remove(engine)) { engine.DialogGone(); return; }
            engine.DialogDone(seq, window.Pressed, dialog.Input is null ? null : window.InputValue);
            if (!window.Blocked) return;
            try { PluginPermissions.SetAllowed(engine.Manifest.Id, PluginPermissions.Dialog, false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { EngineLog($"plugin {engine.Manifest.Id}: could not save its permissions: {e.Message}"); return; }
            Protocols.Apply(Settings);
        };
        window.Show();
    }

    void CloseModuleDialog(PluginBridgeEngine engine)
    {
        if (_moduleDialogs.Remove(engine, out var window)) window.Close();
    }

    public void AddHistory(TransferRecord record) => AddHistoryBatch([record]);

    void AddHistoryBatch(IEnumerable<TransferRecord> records)
    {
        foreach (var record in records.Reverse()) Model.History.Insert(0, record);
        while (Model.History.Count > TransferHistory.MaxEntries)
            Model.History.RemoveAt(Model.History.Count - 1);
        TransferHistory.Save(Model.History);
    }

    public void RemoveHistory(TransferRecord record)
    {
        if (Model.History.Remove(record))
            TransferHistory.Save(Model.History);
    }

    public void ClearHistory()
    {
        Model.History.Clear();
        TransferHistory.Save(Model.History);
    }

    public void Answer(string id, bool accept)
    {
        if (!Protocols.Answer(id, accept))
        {
            if (!Engine.Answer(id, accept))
            {
                OnEngine(new() { ["event"] = "lost", ["id"] = id, ["reason"] = "cancelled" });
                return;
            }
            if (accept) _airDropActive.Add(id);
            else _airDropActive.Remove(id);
            SyncMtaRadioYield();
        }
        if (_requests.TryGetValue(id, out var r))
        {
            r.Status = accept ? L.T("req.receiving") : L.T("req.declined");
            r.Receiving = accept;
        }
        if (!accept && _requests.Remove(id, out var gone)) { Model.Requests.Remove(gone); DetachAsk(gone); }
        RefreshTrayStatus();
    }

    /// <summary>
    /// A request goes under its sender's icon on the radar: the peer its address
    /// or engine id names, or one put there for it (the sender was not among the
    /// devices found). The name is display only, never an identity.
    /// </summary>
    void AttachAsk(Request r) => DeviceRoster.Attach(Model.Devices, r);

    void DetachAsk(Request r)
    {
        var d = Model.Devices.FirstOrDefault(x => x.Ask == r);
        if (d is null) return;
        d.ConfirmCancel = false;
        d.Ask = null;
        if (d.ForAsk) Model.Devices.Remove(d);
        else if (d.Stale && !d.Busy) d.Status = L.T("dev.staleWaiting");
    }

    readonly HashSet<string> _preparingAirDropSends = new(StringComparer.Ordinal);
    readonly HashSet<string> _cancelledBeforeSend = new(StringComparer.Ordinal);

    /// <summary>Cancels the active send or receive on a device across AirDrop, MTA, and LocalSend.</summary>
    public void CancelTransfer(Device d)
    {
        d.ConfirmCancel = false;
        if (d.Ask is { Receiving: true } rx)
        {
            if (!Protocols.CancelRequest(rx.Id)) Engine.Cancel(rx.Id);
            return;
        }
        foreach (var (sendId, info) in _sendInfo)
        {
            if (info.DeviceId != d.Id) continue;
            if (_preparingAirDropSends.Contains(sendId))
            {
                _cancelledBeforeSend.Add(sendId);
                OnEngine(new() { ["event"] = "send", ["id"] = sendId, ["state"] = "cancelled" });
                break;
            }
            if (!Protocols.CancelSend(d.Id, sendId)) Engine.Cancel(sendId);
            break;
        }
    }

    /// <summary>
    /// A file dropped straight on a device: send it without putting it in the file
    /// list first (the Finder window has no list; the drop is the whole intent).
    /// </summary>
    public bool SendDropped(Device d, IReadOnlyList<string> files)
    {
        if (files.Count == 0 || d.Busy) return false;
        var list = files.ToList();
        if (SendRules.Check(list) is { } problem) { ShowSendError(problem); return false; }
        SendFilesToDevice(d, list);
        return true;
    }
    public void SendTo(Device d)
    {
        if (Model.Files.Count == 0) return;
        SendFilesTo([d], Model.Files.ToList());
    }

    /// <summary>Validates <paramref name="files"/> once and dispatches concurrent transfers to all idle <paramref name="targets"/>.</summary>
    public bool SendFilesTo(IReadOnlyList<Device> targets, IReadOnlyList<string> files)
    {
        if (targets.Count == 0 || files.Count == 0) return false;
        var list = files.ToList();
        if (SendRules.Check(list) is { } problem)
        {
            ShowSendError(problem);
            return false;
        }
        var sent = false;
        foreach (var d in targets)
        {
            // A peer kept from an earlier browse is not here any more: sending to it
            // would only time out, so the greyed entry stays inert until a browse
            // lists it again (RadarView disables its button for the same reason).
            if (d.Busy ||
                d.Stale && !XiaomiLyraShareEngine.IsPeer(d.Id)) continue;
            SendFilesToDevice(d, list);
            sent = true;
        }
        return sent;
    }

    void SendFilesToDevice(Device d, List<string> files, (string FromName, List<string> TempPaths)? relayMeta = null)
    {
        var allUrls = files.Count > 0 && files.All(SendRules.IsSendableUrl);
        var sendNativeUrls = allUrls && (IsAirDropPeer(d.Id) || Protocols.SendsUrls(d.Id));
        List<string> payload = files;
        if (!sendNativeUrls && files.Any(SendRules.IsSendableUrl))
        {
            // Protocols without native URL support (or mixed file+URL batches) transfer regular files:
            // materialize web URL(s) to UTF-8 .txt on demand.
            var regular = files.Where(f => !SendRules.IsSendableUrl(f)).ToList();
            var urls = files.Where(SendRules.IsSendableUrl).ToList();
            regular.Add(Shell.WriteSharedUrls(urls));
            payload = regular;
        }
        var id = Guid.NewGuid().ToString("N")[..12];
        // Keep the original links for history even when the transport needs a text file.
        _sendInfo[id] = (d.Id, d.Name, allUrls ? files : payload);
        if (relayMeta is { } meta) _relayOrigin[id] = meta;
        d.Busy = true;
        d.State = "asking";
        d.Status = L.T("send.asking");
        d.Progress = 0;
        Service.Touch();
        if (Protocols.Send(id, d.Id, payload, sendNativeUrls)) { }
        else if (sendNativeUrls)
        {
            if (!Engine.SendUrls(id, d.Id, payload))
                OnEngine(new() { ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = "AirDrop engine unavailable" });
        }
        else if (payload.Any(MediaHelper.IsImage))
        {
            _ = SendAirDropFilesWithIconAsync(id, d.Id, payload);
        }
        else if (!Engine.SendFiles(id, d.Id, payload))
            OnEngine(new() { ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = "AirDrop engine unavailable" });
    }

    async Task SendAirDropFilesWithIconAsync(string id, string peerId, List<string> payload)
    {
        _preparingAirDropSends.Add(id);
        byte[]? icon = null;
        try
        {
            icon = await Task.Run(() => MediaHelper.TryBuildAirDropFileIcon(payload));
        }
        finally
        {
            _preparingAirDropSends.Remove(id);
        }
        if (_cancelledBeforeSend.Remove(id) || !_sendInfo.ContainsKey(id))
            return;
        if (!Engine.SendFiles(id, peerId, payload, icon))
            OnEngine(new() { ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = "AirDrop engine unavailable" });
    }

    static string OutgoingSummary(IReadOnlyList<string> files)
    {
        var first = files.Count > 0 ? SendRules.Name(files[0]) : L.T("what.some");
        return files.Count <= 1 ? first : L.F("send.summary", first, files.Count, files.Count - 1);
    }

    internal void RecordOutgoing(IReadOnlyList<string> files, string peer, string status, string detail)
    {
        if (files.Count > 0 && files.All(SendRules.IsSendableUrl))
            AddHistoryBatch(TransferHistory.SentLinks(files, peer, status, detail));
        else AddHistory(new TransferRecord
        {
            Direction = "sent",
            Peer = peer,
            Name = OutgoingSummary(files),
            Paths = [.. files],
            Bytes = MediaHelper.SumBytes(files),
            Status = status,
            Error = detail,
        });
    }

    /// <summary>
    /// A file that cannot be sent gets the app's own warning card, with the
    /// reason and the accepted object type, instead of a Win32 message box or
    /// a bare "发送失败 · not_a_file" status.
    /// </summary>
    internal static void ShowSendError(SendProblem problem)
    {
        var owner = Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                 ?? Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible);
        WarningWindow.Show(owner, problem);
    }

    async Task HandleStoredAsync(string id, string from, string folder, List<string> names,
                                 Dictionary<string, string> livePairs, HashSet<string> pairedMovies, string? askIcon, RelayEnd? relayTo,
                                 Dictionary<string, FileTimestampSet>? wireTimes = null)
    {
        var convertHeic = Settings.AutoConvertHeic;
        var autoCopyText = Settings.AutoCopyReceivedText;
        var preserveTimestamps = Settings.PreserveTimestamps;
        var built = await Task.Run(() =>
        {
            var records = new List<TransferRecord>();
            var convertedHeic = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? hero = null;
            foreach (var name in names)
            {
                var rawPath = Path.Combine(folder, name);
                DownloadMarker.MarkPath(rawPath, folder);
                if (preserveTimestamps && MediaHelper.IsInsideFolder(rawPath, folder) &&
                    !rawPath.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                {
                    FileTimestampSet wt = default;
                    wireTimes?.TryGetValue(name, out wt);
                    FileTimestamps.ApplyReceived(rawPath, wt);
                }
            }
            if (preserveTimestamps)
            {
                foreach (var (stillName, movName) in livePairs)
                {
                    var stillPath = Path.Combine(folder, stillName);
                    var movPath = Path.Combine(folder, movName);
                    if (!MediaHelper.IsInsideFolder(stillPath, folder) || !MediaHelper.IsInsideFolder(movPath, folder) ||
                        !File.Exists(stillPath) || !File.Exists(movPath)) continue;
                    var stillMod = File.GetLastWriteTimeUtc(stillPath);
                    var movMod = File.GetLastWriteTimeUtc(movPath);
                    if (Math.Abs((DateTime.UtcNow - movMod).TotalMinutes) < 2.0 &&
                        (movMod - stillMod) > TimeSpan.FromMinutes(3))
                        FileTimestamps.CopyFromFile(stillPath, movPath);
                }
            }
            foreach (var name in names)
            {
                if (pairedMovies.Contains(name)) continue;
                var full = Path.Combine(folder, name);
                var url = TransferHistory.TryReadUrlFile(full);
                var paths = new List<string>();
                var displayName = name;
                var isLive = livePairs.TryGetValue(name, out var movName);

                if (string.IsNullOrEmpty(url) && convertHeic && MediaHelper.IsHeic(full))
                {
                    if (MediaHelper.TryConvertHeicToJpg(full, out var jpgPath, out var convErr))
                    {
                        DownloadMarker.MarkPath(jpgPath, folder);
                        if (preserveTimestamps) FileTimestamps.CopyFromFile(full, jpgPath);
                        EngineLog($"heic: converted {name} -> {Path.GetFileName(jpgPath)}");
                        paths.Add(jpgPath);
                        convertedHeic[full] = jpgPath;
                        displayName = Path.GetFileName(jpgPath);
                        hero ??= jpgPath;
                    }
                    else if (!string.IsNullOrEmpty(convErr))
                    {
                        EngineLog($"heic: skipped {name}: {convErr}");
                    }
                }

                paths.Add(full);
                if (isLive && movName is not null) paths.Add(Path.Combine(folder, movName));
                if (hero is null && string.IsNullOrEmpty(url) && MediaHelper.IsToastPreviewable(full)) hero = full;

                records.Add(new TransferRecord
                {
                    Direction = "received",
                    Peer = from,
                    Name = string.IsNullOrEmpty(url) ? displayName : TransferHistory.ShortUrlLabel(url),
                    Paths = paths,
                    Url = url,
                    Bytes = string.IsNullOrEmpty(url) ? MediaHelper.SumBytes(paths) : 0,
                    LivePhoto = isLive,
                });
            }
            string? clipboardText = null;
            if (autoCopyText && relayTo is null && IsAirDropRequestId(id) && records.All(r => !r.IsLink))
            {
                var receivedPaths = records.SelectMany(r => r.Paths).ToList();
                if (receivedPaths.All(path => MediaHelper.IsInsideFolder(path, folder)))
                    clipboardText = ReceivedText.TryReadBatch(receivedPaths);
            }
            return (records, hero, clipboardText, convertedHeic);
        });

        var hero = built.hero ?? askIcon;
        string? linkTitle = null;
        if (built.records.FirstOrDefault(r => r.IsLink) is { } linkRec)
        {
            var (fetchedTitle, fetchedThumb) = await MediaHelper.TryFetchLinkPreviewAsync(linkRec.Url, hero);
            if (!string.IsNullOrEmpty(fetchedTitle))
            {
                linkTitle = fetchedTitle;
                linkRec.Name = fetchedTitle;
            }
            if (!string.IsNullOrEmpty(fetchedThumb)) hero = fetchedThumb;
        }

        var (relayFiles, relayTemp) = relayTo is null ? ([], []) : Relay.FilesToForward(folder, names, built.convertedHeic);
        var shouldRelay = relayTo is not null && relayFiles.Count > 0;

        await Dispatcher.InvokeAsync(() =>
        {
            foreach (var rec in built.records) AddHistory(rec);
            if (built.clipboardText is { } text)
            {
                try { Clipboard.SetText(text); }
                catch (ExternalException e) { EngineLog($"clipboard: could not copy received text (0x{e.HResult:X8})"); }
            }
            Model.RaiseStored();
            if (shouldRelay)
            {
                _ = TryRelayAsync(id, from, relayTo!, folder, relayFiles, relayTemp);
                return;
            }
            if (_sendInfo.Count == 0 && _requests.Count == 0) Service.TransferDone();
            if (built.records.Count == 0)
            {
                Shell.DoneToast(id, L.F("done.received", from), L.F("done.savedTo", folder), folder);
                return;
            }
            var first = built.records[0];
            if (built.records.Count == 1 && first.IsLink)
            {
                var linkBody = linkTitle ?? first.Url;
                var sub = linkTitle is not null ? TransferHistory.ShortUrlLabel(first.Url) : null;
                Shell.ReceivedToast(id, L.F("done.receivedLink", from), linkBody, folder, first.Id, hero, isLink: true, subtitle: sub);
                return;
            }
            var body = built.records.Count == 1
                ? (first.SizeText.Length > 0 ? $"{first.Name} · {first.SizeText}" : first.Name)
                : L.F("send.summary", first.Name, built.records.Count, built.records.Count - 1);
            if (built.records.Count > 1)
            {
                _recentBatches[id] = built.records.SelectMany(r => r.Paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (_recentBatches.Count > 24) _recentBatches.Remove(_recentBatches.Keys.First());
                Shell.ReceivedToast(id, L.F("done.received", from), body, folder, first.Id, hero, batchId: id);
            }
            else
            {
                Shell.ReceivedToast(id, L.F("done.received", from), body, folder, first.Id, hero);
            }
        });
    }

    async Task TryRelayAsync(string id, string from, RelayEnd to, string folder, List<string> relayFiles, List<string> tempPaths)
    {
        /* Only the chosen other end: never another device that happens to be near. */
        Device? FindTarget() => Model.Devices.FirstOrDefault(d => to.Is(d) && !d.Busy);

        var target = FindTarget();
        if (target is null)
        {
            LookOn(to.Protocol);
            var deadline = DateTime.UtcNow.AddSeconds(to.Protocol == RelayEnd.AirDrop ? 6.5 : 5.0);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
                target = await Dispatcher.InvokeAsync(FindTarget);
                if (target is not null) break;
            }
            if (!HasLookingPanel)
                await Dispatcher.InvokeAsync(StopLookingLater);
        }

        await Dispatcher.InvokeAsync(() =>
        {
            target ??= FindTarget();
            if (target is null)
            {
                EngineLog($"relay: {to.Label} not found for {from}; kept files in {folder}");
                Shell.DoneToast(id, L.F("relay.noTargetTitle", to.Name), L.F("mta.relay.noTargetBody", from), folder);
                return;
            }
            if (SendRules.Check(relayFiles) is { } problem)
            {
                EngineLog($"relay: {problem.Body}; kept files in {folder}");
                Shell.DoneToast(id, L.F("mta.relay.failedTitle", from, target.Name),
                    L.F("mta.relay.keptLocal", problem.Title), folder);
                if (_sendInfo.Count == 0 && _requests.Count == 0) Service.TransferDone();
                return;
            }
            EngineLog($"relay: forwarding {relayFiles.Count} file(s) from {from} -> {target.Name} ({target.Protocol})");
            SendFilesToDevice(target, relayFiles, (from, tempPaths));
        });
    }

    static double Num(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return 0;
    }

    static string Describe(JsonArray? files, int linkCount = 0, JsonArray? urls = null)
    {
        int photos = 0, videos = 0, other = 0;
        if (files is not null)
        {
            foreach (var f in files)
            {
                var type = (f as JsonObject)?["type"]?.ToString() ?? "";
                if (type.Contains("image") || type.Contains("jpeg") || type.Contains("png") || type.Contains("heic")) photos++;
                else if (type.Contains("movie") || type.Contains("video") || type.Contains("mpeg")) videos++;
                else other++;
            }
        }
        var parts = new List<string>();
        if (photos > 0) parts.Add(L.F("what.photos", photos));
        if (videos > 0) parts.Add(L.F("what.videos", videos));
        if (linkCount > 0)
        {
            var host = urls is { Count: 1 } && (string?)urls[0] is { } u && Uri.TryCreate(u, UriKind.Absolute, out var uri)
                ? $" ({uri.Host})" : "";
            parts.Add(L.F("what.links", linkCount) + host);
        }
        if (other > 0) parts.Add(L.F("what.files", other));
        return parts.Count == 0 ? L.T("what.some") : string.Join(L.T("what.join"), parts);
    }
}
