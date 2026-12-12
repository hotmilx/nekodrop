// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop;

/// <summary>Tracks quick-menu intent on the UI dispatcher until a service snapshot confirms the setting.</summary>
internal sealed class QuickModeSelection(Func<string, Task<bool>> send, Action requestStatus)
{
    public string? Requested { get; private set; }
    public string? ErrorKey { get; private set; }
    public event Action? Changed;
    string? _sent, _unconfirmed;
    TaskCompletionSource<bool>? _receipt;
    int _session;
    bool _running;

    public void Select(string mode)
    {
        Requested = mode;
        ErrorKey = _unconfirmed = null;
        Changed?.Invoke();
        if (!_running) _ = Apply(_session);
    }

    public void Observe(string mode)
    {
        if (_sent == mode) _receipt?.TrySetResult(true);
        if (_unconfirmed != mode) return;
        ErrorKey = _unconfirmed = null;
        Changed?.Invoke();
    }

    public void Disconnected()
    {
        ++_session;
        _running = false;
        _receipt?.TrySetResult(false);
        _receipt = null;
        _sent = _unconfirmed = null;
        ErrorKey = Requested == null ? null : "mode.notSent";
        Requested = null;
        Changed?.Invoke();
    }

    async Task Apply(int session)
    {
        _running = true;
        while (Requested is { } target)
        {
            string? error = null;
            try
            {
                var written = await send(target);
                if (session != _session) return;
                if (!written) error = "mode.notSent";
                else
                {
                    // Disregard snapshots from before the write. Ask on the same pipe
                    // for a fresh state even if the automatic broadcast already arrived.
                    _sent = target;
                    _receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    requestStatus();
                    await _receipt.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            catch (TimeoutException) { error = "mode.notConfirmed"; }
            if (session != _session) return;
            _sent = null;
            _receipt = null;
            if (Requested != target) continue; // Send only the most recent edit after this acknowledgement.
            Requested = null;
            ErrorKey = error;
            _unconfirmed = error == "mode.notConfirmed" ? target : null;
            Changed?.Invoke();
        }
        _running = false;
    }
}
