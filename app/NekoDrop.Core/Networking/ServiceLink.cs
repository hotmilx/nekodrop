// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using NekoDrop.Contracts;

namespace NekoDrop;

/// <summary>The connection to NekoDropService (\\.\pipe\nekodrop), kept up for the app's lifetime.</summary>
public sealed class ServiceLink : IDisposable
{
    readonly CancellationTokenSource _cts = new();
    readonly object _sendGate = new();
    readonly SemaphoreSlim _reconnectNow = new(0, 1);
    sealed record Command(string Line, TaskCompletionSource<bool>? Written);
    static readonly Command ClientOpen = new("""{"do":"client-open"}""", null);
    static readonly Command ClientQuit = new("""{"do":"client-quit"}""", null);
    ChannelWriter<Command>? _outbox;
    int _started;
    volatile TaskCompletionSource<bool>? _quitAck;

    /// <summary>Raised on the thread pool for every "state" event.</summary>
    public event Action<JsonObject>? State;
    public event Action<bool>? Connected;
    /// <summary>Answers to commands (e.g. wifi-connect) and other non-state events.</summary>
    public event Action<JsonObject>? Reply;
    volatile JsonObject? _last;
    volatile JsonObject? _currentState;
    public JsonObject? Last => _last;
    /// <summary>The latest state from the current pipe, cleared when it disconnects.</summary>
    public JsonObject? CurrentState => _currentState;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0) _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", ServiceProtocol.ControlPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(3000, _cts.Token);
                if (!PipeTrust.IsTrustedPipeServer(pipe))
                {
                    await Task.Delay(2000, _cts.Token);
                    continue;
                }
                using var session = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var queue = Channel.CreateBounded<Command>(new BoundedChannelOptions(64) { SingleReader = true });
                var sender = WriteCommands(pipe, queue, session.Token);
                lock (_sendGate)
                {
                    _outbox = queue.Writer;
                    // This marker must precede wakes and mode changes queued by startup.
                    queue.Writer.TryWrite(_quitAck is null ? ClientOpen : ClientQuit);
                }
                try
                {
                    Connected?.Invoke(true);
                    while (await reader.ReadLineAsync(session.Token) is string line)
                    {
                        if (JsonNode.Parse(line) is not JsonObject o) continue;
                        if ((string?)o["event"] == "state")
                        {
                            _last = o;
                            _currentState = o;
                            State?.Invoke(o);
                        }
                        else if ((string?)o["event"] == "client-quit") _quitAck?.TrySetResult(true);
                        else Reply?.Invoke(o);
                    }
                }
                finally
                {
                    lock (_sendGate) _outbox = null;
                    _currentState = null;
                    queue.Writer.TryComplete();
                    session.Cancel();
                    await sender;
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (Exception) { }
            Connected?.Invoke(false);
            try { await _reconnectNow.WaitAsync(2000, _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    static async Task WriteCommands(NamedPipeClientStream pipe, Channel<Command> queue, CancellationToken token)
    {
        Command? current = null;
        try
        {
            await foreach (var command in queue.Reader.ReadAllAsync(token))
            {
                current = command;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = Encoding.UTF8.GetBytes(command.Line + "\n");
                await pipe.WriteAsync(bytes.AsMemory(), timeout.Token);
                command.Written?.TrySetResult(true);
                current = null;
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            queue.Writer.TryComplete();
            current?.Written?.TrySetResult(false);
            while (queue.Reader.TryRead(out var pending)) pending.Written?.TrySetResult(false);
            // A timed-out write can leave a partial JSON line. Reconnect with a fresh
            // queue and interrupt the read on this connection as well.
            pipe.Dispose();
        }
    }

    bool TrySend(JsonObject command, TaskCompletionSource<bool>? written = null)
    {
        lock (_sendGate)
        {
            return !_cts.IsCancellationRequested && _quitAck is null && _outbox is { } writer &&
                   writer.TryWrite(new Command(command.ToJsonString(), written));
        }
    }

    /// <summary>
    /// Requests the service to queue hand-back of the radio. Older services simply
    /// ignore this command, so the caller always gets a bounded result.
    /// </summary>
    public async Task<bool> QuitAsync()
    {
        TaskCompletionSource<bool> ack;
        ChannelWriter<Command>? writer = null;
        lock (_sendGate)
        {
            if (_quitAck is null)
            {
                _quitAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                writer = _outbox;
                _reconnectNow.Release();
            }
            ack = _quitAck;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (writer is not null)
            {
                try { await writer.WriteAsync(ClientQuit, timeout.Token); }
                catch (ChannelClosedException) { /* The next pipe sends Quit first. */ }
            }
            return await ack.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) { return false; }
    }

    public void Send(JsonObject command) => TrySend(command);

    public void Wake(bool retry = false, bool fromBle = false) =>
        Send(new JsonObject { ["do"] = "wake", ["retry"] = retry, ["fromBle"] = fromBle });
    public void Touch() => Send(new JsonObject { ["do"] = "touch" });
    public void TransferDone() => Send(new JsonObject { ["do"] = "transfer-done" });
    public void RequestStatus() => Send(new JsonObject { ["do"] = "status" });
    /// <summary>True once the complete mode command was written to the current pipe.</summary>
    public Task<bool> SetModeAsync(string mode)
    {
        var written = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return TrySend(new JsonObject { ["do"] = "mode", ["mode"] = mode }, written)
            ? written.Task : Task.FromResult(false);
    }
    public void SetFastUnlock(bool on) => Send(new JsonObject { ["do"] = "fast-unlock", ["on"] = on });
    public void SetCoexPlan(bool on) => Send(new JsonObject { ["do"] = "coex-plan", ["on"] = on });
    public void SetPinChannel(int channel) => Send(new JsonObject { ["do"] = "pin-channel", ["channel"] = channel });
    public void SetPanelVisible(bool visible) => Send(new JsonObject { ["do"] = "panel-visible", ["on"] = visible });
    public void SetHighThroughput(bool on) => Send(new JsonObject { ["do"] = "high-throughput", ["on"] = on });
    public void SetDataPlaneAccel(bool on) => Send(new JsonObject { ["do"] = "data-plane-accel", ["on"] = on });
    public void SetStationWifi6(bool on) => Send(new JsonObject { ["do"] = "station-wifi6", ["on"] = on });
    public void SetKeepWindowsMac(bool on) => Send(new JsonObject { ["do"] = "keep-windows-mac", ["on"] = on });
    public void SetQuickReleaseOnDemand(bool on) => Send(new JsonObject { ["do"] = "quick-release-ondemand", ["on"] = on });
    public void SetIdleSeconds(int seconds) => Send(new JsonObject { ["do"] = "idle-seconds", ["seconds"] = seconds });
    /// <summary>Asks for the card list and models (answered with a "cards" event).</summary>
    public void RequestCards() => Send(new JsonObject { ["do"] = "cards" });
    /// <summary>Runs `hardwareId` as `model`; "" and "" go back to automatic.</summary>
    public void SetManualCard(string hardwareId, string model) =>
        Send(new JsonObject { ["do"] = "card-manual", ["hw"] = hardwareId, ["model"] = model });

    public void Dispose() => _cts.Cancel();
}
