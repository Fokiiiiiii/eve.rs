namespace Eve.Services.Space;

/// <summary>Retries a failed system restoration while pilots remain there.</summary>
public sealed class SystemRestoreRetry(
    Func<int, bool> occupied,
    Func<int, CancellationToken, Task> restore,
    Action<int, Exception> log,
    CancellationToken stopping)
{
    private readonly Dictionary<int, State> _pending = new();
    private sealed class State { public bool Requested; }

    public void Request(int system)
    {
        lock (_pending)
        {
            if (stopping.IsCancellationRequested) return;
            if (_pending.TryGetValue(system, out var existing))
            {
                existing.Requested = true;
                return;
            }
            var state = new State();
            _pending.Add(system, state);
            _ = Task.Run(() => RunAsync(system, state));
        }
    }

    private async Task RunAsync(int system, State state)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                lock (_pending) state.Requested = false;
                var failed = false;
                try { await restore(system, stopping).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    failed = true;
                    log(system, error);
                }

                if (failed && occupied(system))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stopping).ConfigureAwait(false);
                    if (!occupied(system))
                    {
                        lock (_pending)
                        {
                            if (!state.Requested)
                            {
                                _pending.Remove(system);
                                return;
                            }
                        }
                    }
                    continue;
                }
                lock (_pending)
                {
                    if (state.Requested) continue;
                    _pending.Remove(system);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            lock (_pending)
                if (_pending.TryGetValue(system, out var current) && ReferenceEquals(current, state))
                    _pending.Remove(system);
        }
    }
}
