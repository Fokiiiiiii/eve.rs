using System.Text.Json;
using Eve.Data;
using Eve.Scheduler;
using Npgsql;

namespace Eve.Events;

/// <summary>
/// The server's domain events, with a transactional outbox. <see cref="PublishAsync(NpgsqlConnection, NpgsqlTransaction, string, object?, string?, CancellationToken)"/> writes the event
/// into the caller's transaction, so the event exists exactly when the change it announces does. The bus's own pump loop (started by <see cref="StartAsync"/>) delivers each event, in order, to every subscriber whose topics match; each subscriber has a cursor, and a handler's writes are committed together with its cursor, so a
/// PostgreSQL-only handler sees each event exactly once. External effects performed by the handler before commit may run more than once; <see cref="EventContext.AfterCommit"/>
/// callbacks are best-effort and are not retried after the cursor commits. Persist effects that need durable delivery in the handler transaction. A failing handler is retried with
/// a back-off and, after its attempts, the event is set aside as a dead letter and the subscriber goes on. Features subscribe instead of calling each other, and publish instead of
/// keeping their own event lists.
/// </summary>
/// <remarks>
/// Visibility: row ids are handed out in the order publishers ask for them but become visible in the order they commit, so a cursor over ids alone could skip a row that commits
/// late. Publishing therefore takes a shared advisory lock (held until the publisher commits); a pump takes it exclusively for a moment (up to 100 ms), reads the highest id, and
/// delivers only up to that horizon: at that moment no publisher was open, so everything up to it is final. A pump that cannot get the lock in time tries again shortly. Only
/// publishers of this bus are waited for (unlike a database-wide snapshot horizon, a long transaction elsewhere delays nothing); keep a publishing transaction short.
/// </remarks>
public sealed class EventBus
{
    public const string DefaultSchema = "events";
    public const string PurgeKind = "events.purge";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Subscription(string Name, string[] Exact, string[] Prefixes, DomainEventHandler Handler, StartAt StartAt, string Lane);

    private readonly NpgsqlDataSource _source;
    private readonly DurableScheduler _scheduler;
    private readonly EventBusOptions _options;
    private readonly string _schema;
    private readonly string _lockSubscriberSql;
    private readonly string _nextEventSql;
    private readonly string _advanceCursorSql;
    private readonly Action<string>? _log;
    private readonly Dictionary<string, Subscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public EventBus(NpgsqlDataSource source, DurableScheduler scheduler, EventBusOptions? options = null, string schema = DefaultSchema, Action<string>? log = null)
    {
        _source = source;
        _scheduler = scheduler;
        _options = options ?? new EventBusOptions();
        Validate(_options);
        _schema = Sql.CheckSchema(schema);
        _lockSubscriberSql = Q("SELECT cursor_id, retry_at_ms FROM {schema}.subscribers WHERE name = $1 FOR UPDATE SKIP LOCKED");
        _nextEventSql = Q("""
                SELECT id, topic, key, payload::text, occurred_ms FROM {schema}.outbox
                WHERE id > $1 AND id <= $2
                  AND (topic = ANY($3) OR EXISTS (SELECT 1 FROM unnest($4::text[]) p WHERE starts_with(topic, p)))
                ORDER BY id LIMIT 1
                """);
        _advanceCursorSql = Q("UPDATE {schema}.subscribers SET cursor_id = $2, updated_ms = $3 WHERE name = $1 AND cursor_id < $2");
        _log = log;
        scheduler.Register(PurgeKind, async (_, token) => await PurgeAsync(token));
    }

    private static void Validate(EventBusOptions options)
    {
        if (options.MaxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(options.MaxAttempts), options.MaxAttempts, "must be at least one");
        if (options.BackoffBaseMs < 1)
            throw new ArgumentOutOfRangeException(nameof(options.BackoffBaseMs), options.BackoffBaseMs, "must be positive");
        if (options.BackoffMaxMs < 1 || options.BackoffMaxMs < options.BackoffBaseMs)
            throw new ArgumentOutOfRangeException(nameof(options.BackoffMaxMs), options.BackoffMaxMs, "must be positive and at least BackoffBaseMs");
        if (options.PollMs < 5)
            throw new ArgumentOutOfRangeException(nameof(options.PollMs), options.PollMs, "must be at least five milliseconds");
        if (options.BatchPerPump < 1)
            throw new ArgumentOutOfRangeException(nameof(options.BatchPerPump), options.BatchPerPump, "must be at least one");
        if (options.RetentionMs < 1)
            throw new ArgumentOutOfRangeException(nameof(options.RetentionMs), options.RetentionMs, "must be positive");
        if (options.HardRetentionMs < options.RetentionMs)
            throw new ArgumentOutOfRangeException(nameof(options.HardRetentionMs), options.HardRetentionMs, "must be at least RetentionMs");
    }

    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(EventBus).Assembly, "Migrations");

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private string Q(string text) => Sql.In(_schema, text);

    /// <summary>The advisory lock of this bus: publishers share it until they commit, a pump takes it exclusively to find the horizon.</summary>
    private string LockName => "eve.events." + _schema;
    private long Now => _scheduler.Now;

    /// <summary>
    /// Subscribes <paramref name="handler"/> under a name that never changes (the name is the cursor's identity). A topic is an exact name (<c>npc.killed</c>), a prefix ending in a
    /// star (<c>npc.*</c>) or a bare <c>*</c> for everything. The subscribers of one <paramref name="lane"/> are served one after another; each lane has a loop of its own, so a handler
    /// that takes long holds up only its lane. The game's features share the default one.
    /// </summary>
    public void Subscribe(string name, IEnumerable<string> topics, DomainEventHandler handler, StartAt startAt = StartAt.Now, string lane = DefaultLane)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(lane);
        var list = topics.ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("a subscriber needs at least one topic", nameof(topics));
        }
        var exact = list.Where(t => !t.EndsWith('*')).ToArray();
        var prefixes = list.Where(t => t.EndsWith('*')).Select(t => t[..^1]).ToArray();
        lock (_gate)
        {
            if (!_subscriptions.TryAdd(name, new Subscription(name, exact, prefixes, handler, startAt, lane)))
            {
                throw new InvalidOperationException($"a subscriber named '{name}' is already registered");
            }
            if (_stop is { IsCancellationRequested: false } running)
            {
                StartLane(lane, running.Token);
            }
        }
        _scheduler.Wake();
    }

    public const string DefaultLane = "";

    /// <summary>The loop that serves the subscribers of one lane, and what wakes it.</summary>
    private sealed class Lane(string name)
    {
        public string Name => name;
        public Task Loop = Task.CompletedTask;
        public TaskCompletionSource Wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private CancellationTokenSource? _stop;

    /// <summary>Under <see cref="_gate"/>.</summary>
    private void StartLane(string name, CancellationToken token)
    {
        if (_lanes.ContainsKey(name))
        {
            return;
        }
        var lane = new Lane(name);
        _lanes.Add(name, lane);
        lane.Loop = Task.Run(() => LoopAsync(lane, token), CancellationToken.None);
    }

    /// <summary>
    /// Starts delivering: makes sure the housekeeping job exists and starts the pump loops, which deliver what is waiting, again at once when something was delivered, and otherwise when
    /// woken or after <see cref="EventBusOptions.PollMs"/>. Call it once at start-up, after the subscribers are registered.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _scheduler.EnsureRecurringAsync(PurgeKind, "purge", TimeSpan.FromHours(1), cancellationToken: cancellationToken);
        // Establish every registered cursor before the host can accept a publisher. Otherwise a
        // StartAt.Now subscriber's first background pump can skip the first live notification.
        Subscription[] subscriptions;
        lock (_gate) subscriptions = [.. _subscriptions.Values];
        if (subscriptions.Length != 0)
        {
            long? horizon;
            while ((horizon = await HorizonAsync(cancellationToken)) is null)
                await Task.Delay((int)RetryHorizonMs, cancellationToken);
            foreach (var subscription in subscriptions)
                await EnsureSubscriberAsync(subscription, horizon.Value, cancellationToken);
        }
        lock (_gate)
        {
            if (_lanes.Count != 0)
            {
                return;
            }
            _stop = new CancellationTokenSource();
            StartLane(DefaultLane, _stop.Token);
            foreach (var subscription in _subscriptions.Values)
            {
                StartLane(subscription.Lane, _stop.Token);
            }
        }
    }

    /// <summary>Lets the pump loop look now instead of at its next poll (a publisher that used its own transaction should call it after the commit; <see cref="PublishAsync(string, object?, string?, CancellationToken)"/> does).</summary>
    public void Wake()
    {
        lock (_gate)
        {
            foreach (var lane in _lanes.Values)
            {
                lane.Wake.TrySetResult();
            }
        }
    }

    public async Task StopAsync()
    {
        Task[] loops;
        lock (_gate)
        {
            loops = [.. _lanes.Values.Select(lane => lane.Loop)];
            _lanes.Clear();
            _stop?.Cancel();
        }
        await Task.WhenAll(loops);
    }

    private async Task LoopAsync(Lane lane, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var delivered = 0;
            long? retryAt = null;
            try
            {
                var result = await PumpAsync(subscription => subscription.Lane == lane.Name, token);
                delivered = result.Delivered;
                retryAt = result.RetryAtMs;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                _log?.Invoke($"events: the pump failed: {error.Message}");
            }
            if (delivered > 0)
            {
                continue;   // more may be waiting
            }
            var delay = retryAt is { } at ? Math.Clamp(at - Now, 5, _options.PollMs) : _options.PollMs;
            var wake = lane.Wake;
            try
            {
                await Task.WhenAny(wake.Task, Task.Delay((int)delay, token));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (wake.Task.IsCompleted)
            {
                Interlocked.CompareExchange(ref lane.Wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), wake);
            }
        }
    }

    /// <summary>Publishes in its own transaction. Returns the event's id.</summary>
    public async Task<long> PublishAsync(string topic, object? payload, string? key = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = await PublishAsync(connection, transaction, topic, payload, key, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Wake();
        return id;
    }

    /// <summary>Whether this subscriber still has an unprocessed event of this topic through the given occurrence time.</summary>
    public async Task<bool> HasUnprocessedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string subscriberName,
        string topic,
        long occurredThroughMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriberName);
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        return await Sql.ScalarAsync(connection, transaction, Q("""
            SELECT EXISTS (
                SELECT 1
                FROM {schema}.outbox events
                JOIN {schema}.subscribers subscribers ON subscribers.name = $1
                WHERE events.topic = $2
                  AND events.occurred_ms <= $3
                  AND events.id > subscribers.cursor_id
            )
            """), cancellationToken, subscriberName, topic, occurredThroughMs) is true;
    }

    /// <summary>Reads outstanding entity IDs across related subscriptions in one database snapshot.</summary>
    public async Task<HashSet<long>> PendingEntityIdsAsync(
        IReadOnlyList<(string Subscriber, string Topic, string Field)> inputs, long[] ids, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        return await PendingEntityIdsAsync(connection, null, inputs, ids, token);
    }

    public async Task<HashSet<long>> PendingEntityIdsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        IReadOnlyList<(string Subscriber, string Topic, string Field)> inputs, long[] ids, CancellationToken token,
        bool includeDeadLetters = false)
    {
        await using var command = Sql.Command(connection, transaction, Q("""
            SELECT DISTINCT value FROM (
                SELECT events.payload #>> string_to_array(input.field, '.') AS value
                FROM unnest($1::text[], $2::text[], $3::text[]) AS input(subscriber, topic, field)
                JOIN {schema}.subscribers subscribers ON subscribers.name = input.subscriber
                JOIN {schema}.outbox events ON events.topic = input.topic AND events.id > subscribers.cursor_id
                WHERE (events.payload #>> string_to_array(input.field, '.')) = ANY($4::text[])
                UNION ALL
                SELECT dead.payload #>> string_to_array(input.field, '.') AS value
                FROM unnest($1::text[], $2::text[], $3::text[]) AS input(subscriber, topic, field)
                JOIN {schema}.dead_letters dead ON dead.subscriber = input.subscriber AND dead.topic = input.topic
                WHERE $5 AND (dead.payload #>> string_to_array(input.field, '.')) = ANY($4::text[])
            ) pending
            """), inputs.Select(i => i.Subscriber).ToArray(), inputs.Select(i => i.Topic).ToArray(),
            inputs.Select(i => i.Field).ToArray(), ids.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray(), includeDeadLetters);
        await using var reader = await command.ExecuteReaderAsync(token);
        var pending = new HashSet<long>();
        while (await reader.ReadAsync(token))
            pending.Add(long.Parse(reader.GetString(0), System.Globalization.CultureInfo.InvariantCulture));
        return pending;
    }

    /// <summary>Publishes one occurrence per topic and publication key, returning the original event ID on retry even after outbox retention.</summary>
    public async Task<long> PublishOnceAsync(string topic, object? payload, string publicationKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationKey);
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockPublisherAsync(connection, transaction, cancellationToken);
        await Sql.ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext($1), hashtext($2))", cancellationToken, topic, publicationKey);
        var prior = await Sql.ScalarAsync(connection, transaction, Q("SELECT event_id FROM {schema}.publication_receipts WHERE topic = $1 AND publication_key = $2"), cancellationToken, topic, publicationKey);
        long id;
        if (prior is long existing)
            id = existing;
        else
        {
            id = await PublishAsync(connection, transaction, topic, payload, publicationKey, cancellationToken);
            await Sql.ExecuteAsync(connection, transaction, Q("INSERT INTO {schema}.publication_receipts (topic, publication_key, event_id) VALUES ($1, $2, $3)"), cancellationToken, topic, publicationKey, id);
        }
        await transaction.CommitAsync(cancellationToken);
        Wake();
        return id;
    }

    private Task LockPublisherAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken) =>
        Sql.ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock_shared(hashtext($1))", cancellationToken, LockName);

    /// <summary>Writes one ordered outbox row per change, under one publisher lock.</summary>
    public async Task PublishBatchInTransactionAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string topic,
        IReadOnlyList<(string Key, T Payload)> entries, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        if (entries.Count == 0) return;
        await LockPublisherAsync(connection, transaction, cancellationToken);
        await Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.outbox (topic, key, payload, occurred_ms)
            SELECT $1, entry.key, entry.payload::jsonb, $4
            FROM unnest($2::text[], $3::text[]) WITH ORDINALITY AS entry(key, payload, ord) ORDER BY entry.ord
            """), cancellationToken, topic, entries.Select(e => e.Key).ToArray(),
            entries.Select(e => JsonSerializer.Serialize(e.Payload, Json)).ToArray(), Now);
    }

    /// <summary>Publishes one occurrence per key in the caller's transaction, so a retried state change reuses its event.</summary>
    public async Task<long> PublishOnceInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string topic,
        object? payload,
        string publicationKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationKey);
        await LockPublisherAsync(connection, transaction, cancellationToken);
        await Sql.ExecuteAsync(connection, transaction,
            "SELECT pg_advisory_xact_lock(hashtext($1), hashtext($2))", cancellationToken, topic, publicationKey);
        var prior = await Sql.ScalarAsync(connection, transaction,
            Q("SELECT event_id FROM {schema}.publication_receipts WHERE topic = $1 AND publication_key = $2"),
            cancellationToken, topic, publicationKey);
        if (prior is long existing)
            return existing;

        var id = await PublishAsync(connection, transaction, topic, payload, publicationKey, cancellationToken);
        await Sql.ExecuteAsync(connection, transaction,
            Q("INSERT INTO {schema}.publication_receipts (topic, publication_key, event_id) VALUES ($1, $2, $3)"),
            cancellationToken, topic, publicationKey, id);
        return id;
    }

    /// <summary>Writes the event in the caller's transaction. Call <see cref="Wake"/> after committing.</summary>
    public Task<long> PublishInTransactionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string topic, object? payload, string? key = null, CancellationToken cancellationToken = default) =>
        PublishAsync(connection, transaction, topic, payload, key, cancellationToken);

    /// <summary>
    /// Publishes in the caller's transaction: the event is written with the change it announces. Call <see cref="Wake"/> after the commit to have it delivered at once (otherwise within
    /// <see cref="EventBusOptions.PollMs"/>).
    /// </summary>
    public async Task<long> PublishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string topic, object? payload, string? key = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        var json = JsonSerializer.Serialize(payload ?? new { }, Json);
        // until this transaction ends, a pump does not deliver past the rows it is writing
        await LockPublisherAsync(connection, transaction, cancellationToken);
        var id = (long)(await Sql.ScalarAsync(connection, transaction,
            Q("INSERT INTO {schema}.outbox (topic, key, payload, occurred_ms) VALUES ($1, $2, $3::text::jsonb, $4) RETURNING id"), cancellationToken, topic, key, json, Now))!;
        return id;
    }

    /// <summary>What one pump did: how many events it delivered, and when to look again if some subscriber is waiting out a back-off.</summary>
    public sealed record PumpResult(int Delivered, long? RetryAtMs);

    /// <summary>
    /// Delivers what is waiting to every subscriber of every lane. Tests call it directly (with the loops not started).
    /// </summary>
    public Task<PumpResult> PumpAsync(CancellationToken cancellationToken = default) => PumpAsync(_ => true, cancellationToken);

    private async Task<PumpResult> PumpAsync(Func<Subscription, bool> served, CancellationToken cancellationToken)
    {
        Subscription[] subscriptions;
        lock (_gate)
        {
            subscriptions = [.. _subscriptions.Values.Where(served)];
        }
        if (subscriptions.Length == 0)
        {
            return new PumpResult(0, null);
        }
        if (await HorizonAsync(cancellationToken) is not { } horizon)
        {
            return new PumpResult(0, Now + RetryHorizonMs);   // a publisher is still open: look again shortly
        }
        var delivered = 0;
        long? retryAt = null;
        foreach (var (subscription, missing) in await PendingSubscribersAsync(subscriptions, horizon, cancellationToken))
        {
            if (missing)
                await EnsureSubscriberAsync(subscription, horizon, cancellationToken);
            var (count, retry) = await PumpSubscriberAsync(subscription, horizon, cancellationToken);
            delivered += count;
            if (retry is { } at)
            {
                retryAt = retryAt is { } current ? Math.Min(current, at) : at;
            }
        }
        return new PumpResult(delivered, retryAt);
    }

    private const long RetryHorizonMs = 50;

    private async Task<List<(Subscription, bool Missing)>> PendingSubscribersAsync(Subscription[] subscriptions, long horizon, CancellationToken cancellationToken)
    {
        // This is only a prefilter. Delivery still checks the current cursor and back-off under the row lock.
        // Hard retention can lower the horizon while a subscriber is waiting to retry a purged event.
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("""
            SELECT registered.ordinal, s.name IS NULL
            FROM unnest($1::text[]) WITH ORDINALITY AS registered(name, ordinal)
            LEFT JOIN {schema}.subscribers s ON s.name = registered.name
            WHERE s.name IS NULL OR s.cursor_id < $2 OR s.retry_at_ms > $3
            ORDER BY registered.ordinal
            """), Array.ConvertAll(subscriptions, s => s.Name), horizon, Now);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var pending = new List<(Subscription, bool)>();
        while (await reader.ReadAsync(cancellationToken))
            pending.Add((subscriptions[reader.GetInt64(0) - 1], reader.GetBoolean(1)));
        return pending;
    }

    /// <summary>The highest event id such that every event up to it is final, or <c>null</c> when a publisher is still open and the lock could not be had in 100 ms.</summary>
    private async Task<long?> HorizonAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Sql.ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = '100ms'", cancellationToken);
        try
        {
            await Sql.ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext($1))", cancellationToken, LockName);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return null;
        }
        var horizon = (long)(await Sql.ScalarAsync(connection, transaction, Q("SELECT COALESCE(max(id), 0) FROM {schema}.outbox"), cancellationToken))!;
        await transaction.CommitAsync(cancellationToken);
        return horizon;
    }

    private async Task EnsureSubscriberAsync(Subscription subscription, long horizon, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        // a new subscriber starts at the horizon (events published from now on) or at the beginning; every event up to the horizon is final, so none is half-seen
        // This idempotent statement must finish before the connection is returned to the pool. Canceling an Npgsql command while PostgreSQL is still
        // executing it can race the command's cancellation and make the next pump observe an in-progress command on the same connection.
        await Sql.ExecuteAsync(connection, null,
            Q("""
                INSERT INTO {schema}.subscribers AS s (name, cursor_id, updated_ms, exact_topics, topic_prefixes)
                VALUES ($1, $2, $3, $4, $5)
                ON CONFLICT (name) DO UPDATE SET exact_topics = EXCLUDED.exact_topics, topic_prefixes = EXCLUDED.topic_prefixes
                WHERE (s.exact_topics, s.topic_prefixes) IS DISTINCT FROM (EXCLUDED.exact_topics, EXCLUDED.topic_prefixes)
                """), CancellationToken.None,
            subscription.Name, subscription.StartAt == StartAt.Beginning ? 0L : horizon, Now, subscription.Exact, subscription.Prefixes);
    }

    private async Task<(int Delivered, long? RetryAtMs)> PumpSubscriberAsync(Subscription subscription, long horizon, CancellationToken cancellationToken)
    {
        var delivered = 0;
        while (delivered < _options.BatchPerPump && !cancellationToken.IsCancellationRequested)
        {
            await using var connection = await _source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            // the cursor row is the subscriber's lock: another runner that has it is already delivering to this subscriber
            long cursorId;
            long? retryAt;
            await using (var command = Sql.Command(connection, transaction,
                _lockSubscriberSql, subscription.Name))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return (delivered, null);
                }
                cursorId = reader.GetInt64(0);
                retryAt = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
            if (retryAt is { } wait && wait > Now)
            {
                return (delivered, wait);
            }

            DomainEvent? next = null;
            await using (var command = Sql.Command(connection, transaction, _nextEventSql, cursorId, horizon, subscription.Exact, subscription.Prefixes))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    next = new DomainEvent(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), reader.GetInt64(4));
                }
            }
            if (next is null)
            {
                // nothing for this subscriber: move the cursor over what it does not care about, so that it is not looked at again
                // This short housekeeping write is already protected by the cursor lock. Let it and its commit
                // finish before releasing the connection: canceling ExecuteNonQuery while PostgreSQL is still
                // running it can race the rollback and leave the pooled connection idle in a transaction.
                await Sql.ExecuteAsync(connection, transaction,
                    _advanceCursorSql, CancellationToken.None, subscription.Name, horizon, Now);
                await transaction.CommitAsync(CancellationToken.None);
                return (delivered, null);
            }

            var context = new EventContext(this, next, connection, transaction);
            var committed = false;
            try
            {
                await subscription.Handler(context, cancellationToken);
                await Sql.ExecuteAsync(connection, transaction, Q("""
                    UPDATE {schema}.subscribers SET cursor_id = $2, failures = 0, retry_at_ms = NULL, last_error = NULL, updated_ms = $3 WHERE name = $1
                    """), cancellationToken, subscription.Name, next.Id, Now);
                await transaction.CommitAsync(cancellationToken);
                committed = true;
                delivered++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return (delivered, null);
            }
            catch (Exception error)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                var outcome = await RecordFailureAsync(subscription, next, error);
                if (outcome is not null)
                {
                    return (delivered, outcome);
                }
                // dead-lettered or already handled by another pump: continue from the current cursor
            }
            finally
            {
                await context.CompleteAsync(committed,
                    error => _log?.Invoke($"events: {subscription.Name} completion of event {next.Id} failed: {error.Message}"));
            }
        }
        return (delivered, null);
    }

    /// <summary>Counts a failed try only while the event is pending. Returns when to try again, or <c>null</c> when no retry is needed.</summary>
    private async Task<long?> RecordFailureAsync(Subscription subscription, DomainEvent @event, Exception error)
    {
        var message = error.Message.Length > 2000 ? error.Message[..2000] : error.Message;
        await using var connection = await _source.OpenConnectionAsync(CancellationToken.None);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        var failureResult = await Sql.ScalarAsync(connection, transaction, Q("""
            UPDATE {schema}.subscribers SET failures = failures + 1, last_error = $2, updated_ms = $3
            WHERE name = $1 AND cursor_id < $4
            RETURNING failures
            """), CancellationToken.None, subscription.Name, message, Now, @event.Id);
        if (failureResult is null)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return null;
        }
        var failures = (int)failureResult;
        long? retryAt = null;
        if (failures >= _options.MaxAttempts)
        {
            await Sql.ExecuteAsync(connection, transaction, Q("""
                INSERT INTO {schema}.dead_letters (subscriber, event_id, topic, key, payload, occurred_ms, error, failed_ms)
                VALUES ($1, $2, $3, $4, $5::text::jsonb, $6, $7, $8)
                """), CancellationToken.None, subscription.Name, @event.Id, @event.Topic, @event.Key, @event.PayloadJson, @event.OccurredMs, message, Now);
            await Sql.ExecuteAsync(connection, transaction, Q("""
                UPDATE {schema}.subscribers SET cursor_id = $2, failures = 0, retry_at_ms = NULL WHERE name = $1
                """), CancellationToken.None, subscription.Name, @event.Id);
            _log?.Invoke($"events: {subscription.Name} gave up on event {@event.Id} ({@event.Topic}) after {failures} tries: {message}");
        }
        else
        {
            var multiplier = 1L << Math.Min(failures - 1, 20);
            var delayMs = _options.BackoffBaseMs > _options.BackoffMaxMs / multiplier
                ? _options.BackoffMaxMs
                : _options.BackoffBaseMs * multiplier;
            retryAt = Now + delayMs;
            await Sql.ExecuteAsync(connection, transaction, Q("UPDATE {schema}.subscribers SET retry_at_ms = $2 WHERE name = $1"), CancellationToken.None, subscription.Name, retryAt);
            _log?.Invoke($"events: {subscription.Name} failed on event {@event.Id} ({@event.Topic}), try {failures}/{_options.MaxAttempts}: {message}");
        }
        await transaction.CommitAsync(CancellationToken.None);
        return retryAt;
    }

    /// <summary>
    /// Deletes old events behind all cursors. After hard retention only subscribers matching the event hold it back.
    /// </summary>
    public async Task<int> PurgeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await Sql.ExecuteAsync(connection, null, Q("""
            DELETE FROM {schema}.outbox o
            WHERE o.occurred_ms < $1 AND NOT EXISTS (
                SELECT 1 FROM {schema}.subscribers s
                WHERE s.cursor_id < o.id AND (
                    o.occurred_ms >= $2 OR s.exact_topics IS NULL
                    OR o.topic = ANY(s.exact_topics)
                    OR EXISTS (SELECT 1 FROM unnest(s.topic_prefixes) p WHERE starts_with(o.topic, p))))
            """), cancellationToken, Now - _options.RetentionMs, Now - _options.HardRetentionMs);
    }

    /// <summary>
    /// Forgets the subscribers whose name begins with <paramref name="prefix"/> and that this process has not registered, so events are no longer kept for them. Only for a feature that
    /// is gone: one that comes back starts like a new subscriber. Returns how many were forgotten.
    /// </summary>
    public async Task<int> ForgetUnregisteredAsync(string prefix, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        string[] registered;
        lock (_gate)
        {
            registered = [.. _subscriptions.Keys];
        }
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await Sql.ExecuteAsync(connection, null, Q("DELETE FROM {schema}.subscribers WHERE starts_with(name, $1) AND name <> ALL($2)"),
            cancellationToken, prefix, registered);
    }

    public async Task<IReadOnlyList<DeadLetter>> DeadLettersAsync(string? subscriber = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("""
            SELECT id, subscriber, event_id, topic, key, payload::text, error, failed_ms FROM {schema}.dead_letters WHERE $1::text IS NULL OR subscriber = $1 ORDER BY id
            """), subscriber);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<DeadLetter>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new DeadLetter(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt64(7)));
        }
        return list;
    }

    public async Task<IReadOnlyList<SubscriberStatus>> StatusAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("SELECT name, cursor_id, failures, retry_at_ms, last_error FROM {schema}.subscribers ORDER BY name"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<SubscriberStatus>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new SubscriberStatus(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        return list;
    }

    /// <summary>How many events are kept (for tests and the admin views).</summary>
    public async Task<long> CountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return (long)(await Sql.ScalarAsync(connection, null, Q("SELECT count(*) FROM {schema}.outbox"), cancellationToken))!;
    }
}
