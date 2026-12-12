// SPDX-License-Identifier: GPL-2.0-only
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text.Json;
using NekoDrop.Contracts;

namespace NekoDrop.FlClashLink;

sealed class StationMonitor : IDisposable
{
    readonly object _gate = new();
    readonly SemaphoreSlim _changed = new(0, 1);
    readonly string _pipeName;
    Guid? _connected;
    bool _receivedState;

    public StationMonitor() : this(ServiceProtocol.ControlPipeName) { }

    internal StationMonitor(string pipeName)
    {
        _pipeName = pipeName;
        NetworkChange.NetworkAddressChanged += AddressChanged;
    }

    void AddressChanged(object? sender, EventArgs args)
    {
        lock (_gate) Signal();
    }

    internal async Task ReadStates(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.In,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                await pipe.ConnectAsync(1500, stop);
                if (!PipeTrust.IsTrustedPipeServer(pipe))
                {
                    Update(null);
                    await Task.Delay(800, stop);
                    continue;
                }
                using var reader = new StreamReader(pipe);
                while (await reader.ReadLineAsync(stop) is { } line)
                {
                    using var message = JsonDocument.Parse(line);
                    var state = message.RootElement;
                    if (state.ValueKind != JsonValueKind.Object || !state.TryGetProperty("event", out var kind) ||
                        !kind.ValueEquals("state")) continue;
                    Guid? id = null;
                    if (state.TryGetProperty("wifi", out var wifi) && wifi.GetString() == "connected" &&
                        state.TryGetProperty("stationTapId", out var tap) && Guid.TryParse(tap.GetString(), out var guid))
                        id = guid;
                    Update(id);
                }
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or JsonException) { }
            Update(null);
            await Task.Delay(800, stop);
        }
    }

    void Update(Guid? id)
    {
        lock (_gate)
        {
            if (_receivedState && _connected == id) return;
            _receivedState = true;
            _connected = id;
            Signal();
        }
    }

    void Signal()
    {
        if (_changed.CurrentCount == 0) _changed.Release();
    }

    internal (bool Known, Guid? Id, string? Alias) Read()
    {
        Guid? connected;
        bool received;
        lock (_gate)
        {
            connected = _connected;
            received = _receivedState;
        }
        if (connected is Guid id && StationTap.FindWithIpv4Gateway(id) is { } adapter)
            return (true, id, adapter.Name);
        return (received, null, null);
    }

    // Reconcile immediately after service events and local address changes;
    // keep a low-frequency 15 s fallback for manual profile edits.
    internal Task Wait(CancellationToken stop) => _changed.WaitAsync(TimeSpan.FromSeconds(15), stop);

    public void Dispose() => NetworkChange.NetworkAddressChanged -= AddressChanged;
}
