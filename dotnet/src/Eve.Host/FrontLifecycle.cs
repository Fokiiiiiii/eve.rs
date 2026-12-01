using System.Collections.Concurrent;

namespace Eve.Host;

/// <summary>Orders opens and closes on one front, including replacement logins and reused session IDs.</summary>
internal sealed class FrontLifecycle(Action<Exception> onFailure)
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<uint, Task> _accounts = new();
    private readonly Dictionary<ulong, Task> _sessions = [];

    public bool HasPendingChange(uint account) => _accounts.ContainsKey(account);

    public void Enqueue(ulong session, uint account, Func<Task> change)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_gate)
        {
            var byAccount = _accounts.GetValueOrDefault(account, Task.CompletedTask);
            var bySession = _sessions.GetValueOrDefault(session, Task.CompletedTask);
            previous = byAccount == bySession ? byAccount : Task.WhenAll(byAccount, bySession);
            _accounts[account] = _sessions[session] = finished.Task;
        }
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                await previous;
                await change();
            }
            catch (Exception error)
            {
                onFailure(error);
            }
            finally
            {
                lock (_gate)
                {
                    finished.SetResult();
                    if (_accounts.GetValueOrDefault(account) == finished.Task) _accounts.TryRemove(account, out _);
                    if (_sessions.GetValueOrDefault(session) == finished.Task) _sessions.Remove(session);
                }
            }
        }
    }

    public Task DrainAsync()
    {
        lock (_gate) return Task.WhenAll(_sessions.Values);
    }
}
