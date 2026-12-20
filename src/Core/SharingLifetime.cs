namespace CurrenteCalamo;

// Owned by the UI dispatcher. A lock ends one connection, not the user's
// request to share. A new connection must wait for the old hooks to be removed.
internal sealed class SharingLifetime
{
    private bool _locked, _sleeping;
    private TaskCompletionSource? _ready;
    private CancellationTokenSource? _connection;
    public bool Paused => _ready != null;

    public void Lock() { _locked = true; Update(); }
    public void Unlock() { _locked = false; Update(); }
    public void Suspend() { _sleeping = true; Update(); }
    public void Wake(bool unlocked)
    {
        _sleeping = false;
        _locked = !unlocked;
        Update();
    }

    private void Update()
    {
        if (_locked || _sleeping)
        {
            _ready ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            _connection?.Cancel();
        }
        else
        {
            var ready = _ready;
            _ready = null;
            ready?.TrySetResult();
        }
    }

    public async Task RunAsync(Func<CancellationToken, Task> connect, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            if (_ready is { } ready)
            {
                await ready.Task.WaitAsync(stop);
                continue; // Another lock may have arrived before this continuation.
            }

            using var cycle = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _connection = cycle;
            try { await connect(cycle.Token); }
            catch (OperationCanceledException) when (cycle.IsCancellationRequested) { }
            finally { _connection = null; }
            if (!cycle.IsCancellationRequested) break;
        }
    }
}
