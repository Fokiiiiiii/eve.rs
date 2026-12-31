using Eve.Scheduler;
using Eve.Universe;
using Npgsql;

namespace Eve.Wormholes;

/// <summary>A connection that opened or collapsed; the relevant stored row carries its two solar-system locations.</summary>
public sealed record WormholeChange(long ConnectionId, StoredConnection? Opened, StoredConnection? Collapsed = null);

/// <summary>The payload of a connection's expiry job: the connection and its seed (the seed decides the replacement of a static).</summary>
public sealed record ExpireJob(long ConnectionId, ulong Seed);

/// <summary>The static connection to replace after its respawn delay has elapsed.</summary>
public sealed record StaticRespawnJob(int SourceSystemId, int DestinationSystemId, int TypeId, string Code, ulong Seed);

/// <summary>A connection whose client-visible age bucket needs to be refreshed.</summary>
public sealed record WormholeSlimStateJob(long ConnectionId);

/// <summary>
/// The durable lifecycle of the connections: one expiry job per active connection, due at its expiry. When the job runs the
/// connection collapses; a collapsed static opens one replacement of the same type from the same source, to a random eligible
/// system (seeded by the job's seed). A non-static connection collapses for good. A transit that empties a connection collapses
/// it the same way and cancels its job.
/// </summary>
public sealed class WormholeJobs
{
    public const string RefundKind = "wormhole.transit.refund";
    private sealed record TransitRefund(long ConnectionId, long CharacterId, double MassKg, long PolarizedUntilMs);
    public event Action<long, string>? ReservationExpired;

    public const string ExpireKind = "wormhole.expire";
    public const string StaticRespawnKind = "wormhole.static_respawn";
    public const string SlimStateKind = "wormhole.slim_state";
    public const long StaticRespawnDelayMs = 60_000;

    private readonly DurableScheduler _scheduler;
    private readonly WormholeStore _store;
    private readonly IReadOnlyDictionary<int, WormholeType> _types;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<int>> _byClass;

    public WormholeJobs(DurableScheduler scheduler, WormholeStore store, IReadOnlyDictionary<int, WormholeType> types, IReadOnlyDictionary<int, int> systemClasses)
    {
        _scheduler = scheduler;
        _store = store;
        _types = types;
        _byClass = WormholePlanner.ByClass(systemClasses);
    }

    /// <summary>Raised for every connection that opens or collapses, unless the caller captures the change (<c>sink</c>).</summary>
    public event Func<WormholeChange, CancellationToken, Task>? Changed;

    /// <summary>Post-commit state update after a transit; the Host handles simulator failures without changing the completed jump.</summary>
    public event Func<long, CancellationToken, Task>? StateChanged;

    /// <summary>A scheduled slim-state delivery. A failure must escape so the durable job is retried.</summary>
    public event Func<long, CancellationToken, Task>? SlimStateSyncRequested;

    internal async Task PublishAsync(WormholeChange change, CancellationToken cancellationToken)
    {
        if (Changed is not { } handlers)
            return;
        foreach (var callback in handlers.GetInvocationList().Cast<Func<WormholeChange, CancellationToken, Task>>())
            await callback(change, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishStateChangedAsync(long connectionId, CancellationToken cancellationToken = default)
    {
        if (StateChanged is null)
            return;
        foreach (var callback in StateChanged.GetInvocationList().Cast<Func<long, CancellationToken, Task>>())
            await callback(connectionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishSlimStateSyncRequestedAsync(long connectionId, CancellationToken cancellationToken)
    {
        if (SlimStateSyncRequested is null)
            return;
        foreach (var callback in SlimStateSyncRequested.GetInvocationList().Cast<Func<long, CancellationToken, Task>>())
            await callback(connectionId, cancellationToken).ConfigureAwait(false);
    }

    private Task RaiseAsync(WormholeChange change, Action<WormholeChange>? sink, CancellationToken cancellationToken)
    {
        if (sink is null)
            return PublishAsync(change, cancellationToken);
        sink(change);
        return Task.CompletedTask;
    }

    /// <summary>Registers the expiry handler with the scheduler (call once at start-up).</summary>
    public void Register()
    {
        _scheduler.Register(RefundKind, RefundAsync);
        _scheduler.Register(ExpireKind, ExpireAsync);
        _scheduler.Register(StaticRespawnKind, RespawnStaticAsync);
        _scheduler.Register(SlimStateKind, UpdateSlimStateAsync);
    }

    /// <summary>Stores one planned connection (created now) and schedules its expiry job.</summary>
    public async Task<long> OpenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PlannedConnection planned, bool isStatic, long nowMs,
        CancellationToken cancellationToken = default, Action<WormholeChange>? sink = null)
    {
        var stored = NewConnection(planned, isStatic, nowMs);
        var id = await _store.InsertAsync(connection, transaction, stored, cancellationToken);
        stored = stored with { Id = id };
        foreach (var job in LifecycleJobs(stored))
            await _scheduler.ScheduleAsync(connection, transaction, job, cancellationToken);
        await RaiseAsync(new WormholeChange(id, stored), sink, cancellationToken);
        return id;
    }

    internal async Task OpenWorldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IEnumerable<PlannedConnection> plans, long nowMs, CancellationToken cancellationToken)
    {
        var stored = await _store.InsertWorldAsync(connection, transaction,
            plans.Select(plan => NewConnection(plan, isStatic: true, nowMs)).ToArray(), cancellationToken);
        await _scheduler.EnsureOneShotsAsync(connection, transaction, stored.SelectMany(LifecycleJobs).ToArray(), cancellationToken);
    }

    private StoredConnection NewConnection(PlannedConnection planned, bool isStatic, long nowMs)
    {
        var type = _types[planned.TypeId];
        return new StoredConnection(0, planned.SourceSystemId, planned.DestinationSystemId, planned.TypeId, planned.Code, isStatic, planned.MassKg,
            planned.MassKg, nowMs, WormholeLifecycle.ExpiresAt(nowMs, type), true, planned.Seed);
    }

    /// <summary>
    /// One ship's transit through a connection: refused over the individual limit, or its mass comes off the wormhole. A connection
    /// that empties collapses (its replacement is opened if it is a static). The caller commits the transaction.
    /// </summary>
    public async Task<TransitResult> TransitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long connectionId, double shipMassKg, long nowMs,
        CancellationToken cancellationToken = default, Action<WormholeChange>? sink = null, long characterId = 0)
    {
        var stored = await _store.GetAsync(connection, transaction, connectionId, forUpdate: true, cancellationToken)
            ?? throw new InvalidOperationException($"wormhole connection {connectionId} does not exist");
        if (!stored.Active && characterId == 0)
        {
            return new TransitResult(TransitOutcome.Refused, 0, WormholeMassState.Collapsed);
        }
        var type = _types[stored.TypeId];
        stored = WormholeLifecycle.RegenerateMass(stored, type, nowMs);
        var result = WormholeLifecycle.Transit(type, stored.MassKg, shipMassKg, stored.MaxStableMassKg);
        if (result.Outcome == TransitOutcome.Refused)
        {
            return result;
        }
        if (characterId > 0)
        {
            // A confirmed arrival may race another transit or a retry after a lost commit response.
            // The original admission checked polarization under this same row lock at nowMs.
            if (await _store.PolarizedUntilAsync(connection, transaction, characterId, connectionId, nowMs, cancellationToken) is not null)
                return stored.Active
                    ? new TransitResult(TransitOutcome.Passed, stored.MassKg, WormholeRules.MassStateOf(stored.MassKg, stored.MaxStableMassKg))
                    : new TransitResult(TransitOutcome.Collapsed, stored.MassKg, WormholeMassState.Collapsed);
            await _store.SetPolarizationAsync(connection, transaction, characterId, connectionId,
                nowMs + (long)WormholeRules.Polarization.TotalMilliseconds, cancellationToken);
            if (!stored.Active)
            {
                // Expiry or another ship already closed the connection. Never schedule a second replacement.
                var debited = Debit(stored, shipMassKg);
                if (stored.MassKg != debited.MassKg)
                    await _store.UpdateAsync(connection, transaction, debited, cancellationToken);
                return new TransitResult(TransitOutcome.Collapsed, result.MassKg, WormholeMassState.Collapsed);
            }
        }
        if (result.Outcome == TransitOutcome.Passed)
        {
            var next = stored with { MassKg = result.MassKg };
            await _store.UpdateAsync(connection, transaction, next, cancellationToken);
            await ScheduleSizeUpdatesAsync(connection, transaction, next, nowMs, cancellationToken);
            return result;
        }
        await CollapseAsync(connection, transaction, Debit(stored, shipMassKg), stored.Seed, nowMs, cancellationToken, sink);
        await _scheduler.CancelAsync(connection, transaction, ExpireKind, connectionId.ToString(), cancellationToken);
        return result;
    }

    /// <summary>
    /// Validates and accepts one jump while holding the connection row lock, then commits its mass debit and polarization in the same transaction.
    /// The simulation callback runs only after the authoritative row, expiry and mass checks have passed.
    /// </summary>
    public async Task<WormholeJumpAttempt> AttemptJumpAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long endId, int currentSystemId,
        long characterId, double shipMassKg, long nowMs, Func<CancellationToken, Task<bool>> acceptInSimulation,
        CancellationToken cancellationToken = default, Action<WormholeChange>? sink = null,
        (string Key, long RefundAtMs)? reservation = null)
    {
        if (endId <= 0 || characterId <= 0)
            return new WormholeJumpAttempt(WormholeJumpRejection.UnknownEnd, null);

        var connectionId = endId / 2;
        var stored = await _store.GetAsync(connection, transaction, connectionId, forUpdate: true, cancellationToken);
        if (stored is null)
            return new WormholeJumpAttempt(WormholeJumpRejection.UnknownEnd, null);
        if (!stored.Active)
            return new WormholeJumpAttempt(WormholeJumpRejection.Collapsed, null);
        if (stored.ExpiresMs <= nowMs)
        {
            await CollapseAsync(connection, transaction, stored, stored.Seed, nowMs, cancellationToken, sink);
            await _scheduler.CancelAsync(connection, transaction, ExpireKind, connectionId.ToString(), cancellationToken);
            return new WormholeJumpAttempt(WormholeJumpRejection.Expired, null);
        }

        var endSystemId = endId % 2 == 0 ? stored.SourceSystemId : stored.DestinationSystemId;
        if (endSystemId != currentSystemId)
            return new WormholeJumpAttempt(WormholeJumpRejection.WrongSystem, null);

        if (await _store.PolarizedUntilAsync(connection, transaction, characterId, connectionId, nowMs, cancellationToken) is not null)
            return new WormholeJumpAttempt(WormholeJumpRejection.Polarized, null);

        var type = _types[stored.TypeId];
        stored = WormholeLifecycle.RegenerateMass(stored, type, nowMs);
        var transit = WormholeLifecycle.Transit(type, stored.MassKg, shipMassKg, stored.MaxStableMassKg);
        if (transit.Outcome == TransitOutcome.Refused)
            return new WormholeJumpAttempt(WormholeJumpRejection.ShipTooMassive, transit);
        if (!await acceptInSimulation(cancellationToken).ConfigureAwait(false))
            return new WormholeJumpAttempt(WormholeJumpRejection.SimulationRefused, transit);

        var polarizedUntil = nowMs + (long)WormholeRules.Polarization.TotalMilliseconds;
        await _store.SetPolarizationAsync(connection, transaction, characterId, connectionId, polarizedUntil, CancellationToken.None);
        if (reservation is { } hold)
        {
            await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(RefundKind, hold.RefundAtMs)
            {
                Key = hold.Key,
                Payload = new TransitRefund(connectionId, characterId, shipMassKg, polarizedUntil),
            }, CancellationToken.None);
            stored = stored with { PendingTransits = stored.PendingTransits + 1 };
        }
        if (transit.Outcome == TransitOutcome.Passed)
        {
            var next = stored with { MassKg = transit.MassKg };
            await _store.UpdateAsync(connection, transaction, next, CancellationToken.None);
            await ScheduleSizeUpdatesAsync(connection, transaction, next, nowMs, CancellationToken.None);
        }
        else
        {
            await CollapseAsync(connection, transaction, Debit(stored, shipMassKg), stored.Seed, nowMs, CancellationToken.None, sink);
            await _scheduler.CancelAsync(connection, transaction, ExpireKind, connectionId.ToString(), CancellationToken.None);
        }
        return new WormholeJumpAttempt(WormholeJumpRejection.None, transit);
    }

    // Keep the overrun while ships are in flight. Refunding an earlier ship must not undo a later ship's mass.
    private static StoredConnection Debit(StoredConnection stored, double mass) =>
        stored with { MassKg = stored.PendingTransits > 0 ? stored.MassKg - mass : Math.Max(0, stored.MassKg - mass) };

    public async Task<bool> SettleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long connectionId,
        string key, CancellationToken token)
    {
        if (!await _scheduler.CancelAsync(connection, transaction, RefundKind, key, token))
            return false;
        await ResolveAsync(connection, transaction, connectionId, 0, _scheduler.Now, token);
        return true;
    }

    private async Task RefundAsync(JobContext context, CancellationToken token)
    {
        var refund = context.Payload<TransitRefund>() ?? throw new InvalidDataException("Missing wormhole refund.");
        var key = context.Key ?? throw new InvalidDataException("Missing wormhole reservation key.");
        var reopened = await ResolveAsync(context.Connection, context.Transaction, refund.ConnectionId, refund.MassKg, context.NowMs, token);
        await _store.ClearPolarizationAsync(context.Connection, context.Transaction, refund.CharacterId, refund.ConnectionId,
            refund.PolarizedUntilMs, token);
        context.AfterCommit(async ct =>
        {
            ReservationExpired?.Invoke(refund.CharacterId, key);
            if (reopened is not null)
                await PublishAsync(new WormholeChange(refund.ConnectionId, reopened), ct);
            else
                await PublishStateChangedAsync(refund.ConnectionId, ct);
        });
    }

    private async Task<StoredConnection?> ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long connectionId, double refund, long now, CancellationToken token)
    {
        var row = await _store.GetAsync(connection, transaction, connectionId, true, token);
        if (row is not { PendingTransits: > 0 })
            throw new InvalidOperationException($"Missing reservation for wormhole {connectionId}.");
        if (refund > 0)
            row = WormholeLifecycle.RegenerateMass(row, _types[row.TypeId], now);
        var mass = Math.Min(row.MaxStableMassKg, row.MassKg + refund);
        var reopen = !row.Active && mass > 0 && now < row.ExpiresMs;
        var next = row with
        {
            PendingTransits = row.PendingTransits - 1,
            MassKg = row.PendingTransits == 1 ? Math.Max(0, mass) : mass,
            Active = row.Active || reopen,
            MassUpdatedMs = reopen ? now : row.MassUpdatedMs,
            MassRegenRemainderKg = mass >= row.MaxStableMassKg ? 0 : row.MassRegenRemainderKg,
        };
        await _store.UpdateAsync(connection, transaction, next, token);
        if (refund > 0 && next.Active)
            await ScheduleSizeUpdatesAsync(connection, transaction, next, now, token);
        if (reopen)
        {
            foreach (var job in LifecycleJobs(next).Where(job => job.RunAtMs > now))
                await _scheduler.ScheduleAsync(connection, transaction, job, token);
            return next;
        }
        if (!next.Active && next.PendingTransits == 0)
            await ScheduleReplacementAsync(connection, transaction, next, next.Seed, now, token);
        return null;
    }

    private async Task ExpireAsync(JobContext context, CancellationToken cancellationToken)
    {
        var job = context.Payload<ExpireJob>() ?? throw new InvalidDataException("wormhole expiry job has no payload");
        var stored = await _store.GetAsync(context.Connection, context.Transaction, job.ConnectionId, forUpdate: true, cancellationToken);
        if (stored is null || !stored.Active || context.NowMs < stored.ExpiresMs)
        {
            return;
        }
        var changes = new List<WormholeChange>();
        await CollapseAsync(context.Connection, context.Transaction, stored, job.Seed, context.NowMs, cancellationToken, changes.Add);
        if (changes.Count > 0)
            context.AfterCommit(token => PublishChangesAsync(changes, token));
    }

    private async Task CollapseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StoredConnection stored, ulong seed, long nowMs,
        CancellationToken cancellationToken, Action<WormholeChange>? sink)
    {
        await _store.UpdateAsync(connection, transaction, stored with { Active = false }, cancellationToken);
        foreach (var age in new[] { 1, 2, 3 })
            await _scheduler.CancelAsync(connection, transaction, SlimStateKind, SlimStateKey(stored.Id, age), cancellationToken);
        await ScheduleSizeUpdatesAsync(connection, transaction, stored with { Active = false }, nowMs, cancellationToken);
        await RaiseAsync(new WormholeChange(stored.Id, null, stored), sink, cancellationToken);
        if (stored.PendingTransits == 0)
            await ScheduleReplacementAsync(connection, transaction, stored, seed, nowMs, cancellationToken);
    }

    private async Task ScheduleReplacementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        StoredConnection stored, ulong seed, long nowMs, CancellationToken cancellationToken)
    {
        if (!stored.IsStatic)
            return;
        await _scheduler.ScheduleAsync(connection, transaction,
            new JobSpec(StaticRespawnKind, nowMs + StaticRespawnDelayMs)
            {
                Key = stored.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Payload = new StaticRespawnJob(stored.SourceSystemId, stored.DestinationSystemId, stored.TypeId, stored.Code, seed),
            }, cancellationToken);
    }

    private static IEnumerable<JobSpec> LifecycleJobs(StoredConnection stored)
    {
        var id = stored.Id;
        yield return new JobSpec(ExpireKind, stored.ExpiresMs) { Key = id.ToString(), Payload = new ExpireJob(id, stored.Seed) };
        foreach (var (age, beforeExpiryMs) in new[]
        {
            (1, 24L * 60 * 60_000),
            (2, 4L * 60 * 60_000),
            (3, 60L * 60_000),
        })
        {
            var dueMs = stored.ExpiresMs - beforeExpiryMs;
            if (dueMs <= stored.CreatedMs)
                continue;
            yield return new JobSpec(SlimStateKind, dueMs) { Key = SlimStateKey(id, age), Payload = new WormholeSlimStateJob(id) };
        }
    }

    internal async Task ScheduleSizeUpdatesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        StoredConnection stored, long nowMs, CancellationToken token)
    {
        var type = _types[stored.TypeId];
        if (type.MassRegenerationKg <= 0)
            return;

        var current = WormholeLifecycle.RegenerateMass(stored, type, nowMs);
        foreach (var factor in new[] { 0.5, 1.0 })
        {
            var key = factor == 0.5 ? $"{stored.Id}:mass-half" : $"{stored.Id}:mass-full";
            var targetMass = factor * stored.MaxStableMassKg;
            var needed = Math.Ceiling(targetMass - current.MassKg) - current.MassRegenRemainderKg;
            var elapsed = Math.Ceiling(needed / type.MassRegenerationKg * WormholeLifecycle.MassRegenerationPeriodMs);
            if (current.Active && targetMass > current.MassKg && elapsed < stored.ExpiresMs - nowMs)
            {
                var due = nowMs + Math.Max(1L, (long)elapsed);
                if (WormholeLifecycle.RegenerateMass(current, type, due).MassKg < targetMass)
                    due++;
                if (due < stored.ExpiresMs)
                {
                    await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(SlimStateKind, due)
                    {
                        Key = key,
                        Payload = new WormholeSlimStateJob(stored.Id),
                    }, token);
                    continue;
                }
            }
            await _scheduler.CancelAsync(connection, transaction, SlimStateKind, key, token);
        }
    }

    private static string SlimStateKey(long connectionId, int age) => $"{connectionId}:{age}";

    private async Task UpdateSlimStateAsync(JobContext context, CancellationToken cancellationToken)
    {
        var job = context.Payload<WormholeSlimStateJob>() ?? throw new InvalidDataException("wormhole slim state job has no payload");
        var stored = await _store.GetAsync(context.Connection, context.Transaction, job.ConnectionId, forUpdate: false, cancellationToken);
        if (stored is null || !stored.Active || stored.ExpiresMs <= context.NowMs)
            return;
        await PublishSlimStateSyncRequestedAsync(job.ConnectionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task RespawnStaticAsync(JobContext context, CancellationToken cancellationToken)
    {
        var job = context.Payload<StaticRespawnJob>() ?? throw new InvalidDataException("wormhole static respawn job has no payload");
        var current = await _store.ActiveFromAsync(context.Connection, context.Transaction, job.SourceSystemId, cancellationToken);
        var isThera = TheraConnections.TypeOf(job.Code) is not null &&
            (job.SourceSystemId == TheraConnections.SystemId || job.DestinationSystemId == TheraConnections.SystemId);
        // A system's own static is replaced once. Thera holds several connections of one type (the dozen are drawn from eight codes), so
        // another active connection of the same code is not this one's replacement: each collapse has its own respawn job.
        if (!isThera && current.Any(connection => connection.IsStatic && connection.Code == job.Code))
        {
            return;
        }

        var type = _types[job.TypeId];
        var random = new SeededRandom(WormholeLifecycle.ReplacementSeed(job.Seed));
        PlannedConnection? replacement;
        if (isThera && TheraConnections.TypeOf(job.Code) is { } theraType)
        {
            // a Thera connection: the free end is drawn among the systems of its classes, not connected to Thera yet
            var touching = await _store.ActiveAtAsync(context.Connection, context.Transaction, TheraConnections.SystemId, cancellationToken);
            var connected = new HashSet<int>(touching.Select(c => c.SourceSystemId == TheraConnections.SystemId ? c.DestinationSystemId : c.SourceSystemId));
            var ends = TheraConnections.PickEnds(theraType, _byClass, connected, random);
            if (ends is null)
            {
                context.RunAgainAt(context.NowMs + StaticRespawnDelayMs, job);
                return;
            }
            var mass = WormholePlanner.RollMass(type, random);
            replacement = new PlannedConnection(ends.Value.Source, ends.Value.Destination, job.Code, job.TypeId, mass, random.NextUInt64());
        }
        else
        {
            var pairs = new HashSet<(int Source, int Destination)>(current.Select(c => (c.SourceSystemId, c.DestinationSystemId)));
            var destination = WormholePlanner.PickDestination(job.SourceSystemId, type.TargetSystemClass, pairs, _byClass, random);
            if (destination is null)
            {
                context.RunAgainAt(context.NowMs + StaticRespawnDelayMs, job);
                return;
            }
            var mass = WormholePlanner.RollMass(type, random);
            replacement = new PlannedConnection(job.SourceSystemId, destination.Value, job.Code, job.TypeId, mass, random.NextUInt64());
        }
        var changes = new List<WormholeChange>();
        await OpenAsync(context.Connection, context.Transaction, replacement, isStatic: true, context.NowMs, cancellationToken, changes.Add);
        if (changes.Count > 0)
            context.AfterCommit(token => PublishChangesAsync(changes, token));
    }

    private async Task PublishChangesAsync(IReadOnlyList<WormholeChange> changes, CancellationToken cancellationToken)
    {
        foreach (var change in changes)
            await PublishAsync(change, cancellationToken);
    }
}
