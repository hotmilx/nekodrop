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
    void StartAirDrop()
    {
        KeepAppleIdFresh();
        Service.State += o => Dispatcher.BeginInvoke(() => OnServiceState(o));
        Service.Connected += up => Dispatcher.BeginInvoke(() =>
        {
            if (up) { ReportPanelVisibility(); return; }
            Model.Status = L.T("status.noService");
            Model.ModeChanging = false;
            Model.ModeNotice = "";
            _quickModes?.Disconnected();
            Model.Air = "service_stopped";
            Model.RadioOn = false;
            RefreshTrayStatus();
        });
        Service.Start();
        Engine.Event += (source, o) => Dispatcher.BeginInvoke(() =>
        {
            if (_quitting) return;
            if (Engine.IsCurrent(source) && !_restartEngine) OnEngine(o);
            else if (Engine.IsRetiring(source) && ((string?)o["event"] is "stored" or "lost" ||
                     (string?)o["event"] == "send" && (string?)o["state"] is "done" or "sent" or "failed" or "declined" or "cancelled"))
                OnEngine(o);
        });
        Engine.Event += (_, o) => { if (!ProgressTooSoon(o)) EngineLog(o.ToJsonString()); };
        Engine.Log += EngineLog;
        var wake = _wake = new Wake();
        wake.AirDropNearby += () => Dispatcher.BeginInvoke(() =>
        {
            // Some cards run on demand although Concurrent is chosen (#32).
            var mode = (string?)Service.Last?["effectiveMode"] ?? (string?)Service.Last?["mode"];
            if (mode == "ondemand") Service.Wake(fromBle: true);
        });
        wake.Start();
        var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        watchdog.Tick += (_, _) => EngineWatchdog();
        watchdog.Start();
    }

    void StartEngine()
    {
        if (!Engine.Running && !_quitting) _ = UpdateEngine();
    }

    // The dispatcher owns the desired state. Requests during an exit share the
    // same wait; once the child has exited we read the latest user choices.
    bool _restartEngine, _engineBusy, _quitting, _checkingEngine;
    bool? _pendingLook;
    int _engineRevision;
    Task _engineWork = Task.CompletedTask;
    int _engineIf = -1;

    Task UpdateEngine(bool restart = false)
    {
        if (LanOnly) return Task.CompletedTask;
        _restartEngine |= restart || _quitting || !Settings.Discoverable;
        if (_engineBusy) return _engineWork;
        _engineBusy = true;
        _engineRevision++;
        return _engineWork = RunEngine();
    }

    async Task RunEngine()
    {
        try
        {
            do
            {
                if (!_restartEngine && Engine.Running) return;
                if (await Engine.StopAsync() && !_quitting) OnEngine(new() { ["event"] = "airdrop-stopped" });
                if (_quitting || !Settings.Discoverable) return;

                var (index, identityError) = await Task.Run(() =>
                {
                    string? error = null;
                    try { Identity.Ensure(); } catch (Exception e) { error = e.Message; }
                    return (AwdlIndex(), error);
                });
                if (_quitting || !Settings.Discoverable) return;
                if (identityError is not null) Model.Detail = L.T("err.identity") + identityError;
                _engineIf = index;
                _notReceivingSince = null;
                _restartEngine = false;
                try { await Engine.StartAsync(Settings); }
                catch (Exception) when (_restartEngine) { /* a newer request superseded this launch */ }
            } while (_restartEngine);
            if (_pendingLook is bool look) Engine.Look(look);
        }
        catch (Exception e) { Model.Detail = L.T("err.engine") + e.Message; }
        finally { _engineBusy = false; _pendingLook = null; }
    }

    void LookForAirDrop(bool on)
    {
        if (LanOnly) return;
        if (_engineBusy && !Engine.Running) _pendingLook = on;
        else Engine.Look(on);
    }

    static readonly object EngineLogLock = new();
    static readonly Dictionary<string, DateTime> ProgressLogged = [];

    /// AirDrop progress ("send" while sending, "incoming") arrives about ten times a
    /// second per transfer and pushed everything else out of the 1 MB engine.log;
    /// keep the first one and then one every two seconds per transfer.
    static bool ProgressTooSoon(JsonObject o)
    {
        var ev = (string?)o["event"];
        if (ev != "incoming" && !(ev == "send" && (string?)o["state"] == "sending")) return false;
        var key = ev + ":" + (string?)o["id"];
        var now = DateTime.UtcNow;
        lock (ProgressLogged)
        {
            if (ProgressLogged.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(2)) return true;
            if (ProgressLogged.Count > 64) ProgressLogged.Clear();
            ProgressLogged[key] = now;
        }
        return false;
    }

    internal static void EngineLog(string line)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nekodrop");
            var path = Path.Combine(dir, "engine.log");
            lock (EngineLogLock)
            {
                Directory.CreateDirectory(dir);
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024) File.Move(path, path + ".old", true);
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff ") + line + Environment.NewLine);
            }
        }
        catch (Exception) { }
    }

    /// <summary>awdl0's interface index (-1 when absent): a new one means awdld re-created it.</summary>
    static int AwdlIndex()
    {
        try
        {
            foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                if (n.Name == "awdl0" && n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                    return n.GetIPProperties().GetIPv6Properties().Index;
        }
        catch (Exception) { }
        return -1;
    }

    /// <summary>
    /// Keeps AirDrop discoverable without anyone restarting anything: the engine
    /// comes back if it exits, and starts over when awdl0 is re-created (a radio
    /// restart gives it a new interface the old sockets do not belong to).
    /// </summary>
    async void EngineWatchdog()
    {
        if (_engineBusy || _checkingEngine || _quitting || !Settings.Discoverable || (string?)Service.Last?["radio"] != "on") return;
        var revision = _engineRevision;
        _checkingEngine = true;
        int now;
        try { now = await Task.Run(AwdlIndex); }
        finally { _checkingEngine = false; }
        if (_quitting || revision != _engineRevision || !Settings.Discoverable || (string?)Service.Last?["radio"] != "on") return;
        if (now < 0) return; /* no awdl0 yet: wait for awdld */
        if (!Engine.Running)
        {
            StartEngine();
        }
        else if (_engineIf < 0)
        {
            // The engine started before awdl0 existed and binds to it by itself (its
            // link watcher polls every second). Restarting it here killed it just as
            // the iPhone that woke the card had found it: the PC dropped out of the
            // share sheet until it was reopened (#32, #35).
            _engineIf = now;
        }
        else if (now != _engineIf
                 || _notReceivingSince is { } since && DateTime.UtcNow - since > TimeSpan.FromSeconds(30))
        {
            _ = UpdateEngine(restart: true);
        }
    }

    /// <summary>The engine again (a new identity, or Contacts Only switched): it reads both when it starts.</summary>
    public void RestartEngine()
    {
        _airDropActive.Clear();
        SyncMtaRadioYield();
        _ = UpdateEngine(restart: true);
    }
}
