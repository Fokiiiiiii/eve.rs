using System.Text.Json;
using Npgsql;

namespace Eve.Events;

/// <summary>An event as a subscriber sees it.</summary>
public sealed record DomainEvent(long Id, string Topic, string? Key, string PayloadJson, long OccurredMs)
{
    /// <summary>The payload as the type it was published as (or any type with the same JSON shape).</summary>
    public T? Payload<T>() => JsonSerializer.Deserialize<T>(PayloadJson, EventBus.Json);

    /// <summary>The payload as a JSON document, for the code that filters on fields it does not know the type of.</summary>
    public JsonElement Json()
    {
        using var document = JsonDocument.Parse(PayloadJson);
        return document.RootElement.Clone();
    }
}

/// <summary>
/// What a subscriber's handler gets: the event, and the transaction the event is handled in. What the handler writes through <see cref="Transaction"/> is committed together
/// with the subscriber's cursor, so a handler that only writes to PostgreSQL handles each event exactly once. Events it publishes through <see cref="PublishAsync"/> join the same
/// transaction.
/// </summary>
public sealed class EventContext
{
    private readonly EventBus _bus;
    private readonly object _gate = new();
    private readonly List<Func<CancellationToken, Task>> _afterCommit = [];
    private readonly List<Action> _afterCompletion = [];
    private readonly Dictionary<SemaphoreSlim, Task> _completionLeases = new(ReferenceEqualityComparer.Instance);

    internal EventContext(EventBus bus, DomainEvent @event, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _bus = bus;
        Event = @event;
        Connection = connection;
        Transaction = transaction;
    }

    public DomainEvent Event { get; }
    public NpgsqlConnection Connection { get; }
    public NpgsqlTransaction Transaction { get; }

    public Task<long> PublishAsync(string topic, object? payload, string? key = null, CancellationToken cancellationToken = default) =>
        _bus.PublishAsync(Connection, Transaction, topic, payload, key, cancellationToken);

    public Task<long> PublishOnceAsync(string topic, object? payload, string publicationKey, CancellationToken cancellationToken = default) =>
        _bus.PublishOnceInTransactionAsync(Connection, Transaction, topic, payload, publicationKey, cancellationToken);

    /// <summary>Runs after the subscriber transaction commits. Failures are logged; durable effects must be persisted in the handler transaction.</summary>
    public void AfterCommit(Func<CancellationToken, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _afterCommit.Add(callback);
    }

    public void AfterCompletion(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _afterCompletion.Add(callback);
    }

    /// <summary>Acquires a semaphore once for this event transaction and releases it when the transaction completes.</summary>
    public Task AcquireSemaphoreUntilCompletionAsync(SemaphoreSlim semaphore, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(semaphore);
        lock (_gate)
        {
            if (_completionLeases.TryGetValue(semaphore, out var existing))
                return existing;
            var lease = AcquireAsync();
            _completionLeases.Add(semaphore, lease);
            return lease;
        }

        async Task AcquireAsync()
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
                _afterCompletion.Add(() => semaphore.Release());
        }
    }

    internal async Task CompleteAsync(bool committed, Action<Exception> onError)
    {
        try
        {
            if (committed)
                foreach (var callback in _afterCommit)
                {
                    try { await callback(CancellationToken.None); }
                    catch (Exception error) { onError(error); }
                }
        }
        finally
        {
            foreach (var cleanup in _afterCompletion)
            {
                try { cleanup(); }
                catch (Exception error) { onError(error); }
            }
        }
    }
}

/// <summary>A subscriber's handler. Throwing means "not handled": the event is tried again later and, after the last attempt, set aside as a dead letter.</summary>
public delegate Task DomainEventHandler(EventContext context, CancellationToken cancellationToken);

/// <summary>Where a subscriber that has never run before starts reading.</summary>
public enum StartAt
{
    /// <summary>With the events published from now on (a feature that is switched on today does not replay history). The default.</summary>
    Now,
    /// <summary>With the oldest event still kept (a read model that is rebuilt from the log).</summary>
    Beginning,
}

/// <summary>A subscriber that gave up on an event.</summary>
public sealed record DeadLetter(long Id, string Subscriber, long EventId, string Topic, string? Key, string PayloadJson, string Error, long FailedMs);

/// <summary>How a subscriber is doing; for tools and tests.</summary>
public sealed record SubscriberStatus(string Name, long CursorId, int Failures, long? RetryAtMs, string? LastError);

/// <summary>Knobs of the bus.</summary>
public sealed record EventBusOptions
{
    /// <summary>A subscriber gives an event up after this many failed tries.</summary>
    public int MaxAttempts { get; init; } = 8;

    public long BackoffBaseMs { get; init; } = 1_000;
    public long BackoffMaxMs { get; init; } = 300_000;

    /// <summary>How long the pump loop sleeps when nothing is waiting (it wakes sooner for anything published through the bus's own transaction).</summary>
    public int PollMs { get; init; } = 250;

    /// <summary>The most events one pump delivers to one subscriber before it lets the others have a turn.</summary>
    public int BatchPerPump { get; init; } = 500;

    /// <summary>Events that every subscriber has read are deleted after this long.</summary>
    public long RetentionMs { get; init; } = 24L * 3600 * 1000;

    /// <summary>After this long a lagging cursor retains only events matching its subscription.</summary>
    public long HardRetentionMs { get; init; } = 7L * 24 * 3600 * 1000;
}
