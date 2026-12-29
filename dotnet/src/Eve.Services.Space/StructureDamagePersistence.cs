using Npgsql;

namespace Eve.Services.Space;

public sealed class StructureDamagePersistence
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Task> _pending = [];

    public Task DrainAsync()
    {
        lock (_gate)
            return Task.WhenAll(_pending.Values);
    }

    public Task DrainAsync(long itemId)
    {
        lock (_gate)
            return _pending.GetValueOrDefault(itemId, Task.CompletedTask);
    }

    public Task Enqueue(long itemId, Func<Task> persist)
    {
        lock (_gate)
        {
            var previous = _pending.GetValueOrDefault(itemId, Task.CompletedTask);
            var next = previous.ContinueWith(_ => persist(), TaskScheduler.Default).Unwrap();
            _pending[itemId] = next;
            return next.ContinueWith(completed =>
            {
                lock (_gate)
                {
                    if (_pending.GetValueOrDefault(itemId) == completed)
                        _pending.Remove(itemId);
                }
                completed.GetAwaiter().GetResult();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    // The simulation has already stopped taking damage at this boundary and will not emit it again.
    public static async Task RetryBoundaryAsync(long itemId, Func<Task> persist, Action<string>? log)
    {
        var delay = 100;
        while (true)
        {
            try
            {
                await persist();
                return;
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            {
                log?.Invoke($"the damage transition of {itemId} could not be written; retrying in {delay} ms: {error.Message}");
                await Task.Delay(delay);
                delay = Math.Min(delay * 2, 10_000);
            }
        }
    }
}
