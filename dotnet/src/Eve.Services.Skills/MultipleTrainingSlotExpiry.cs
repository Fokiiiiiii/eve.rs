using Eve.Scheduler;
using Eve.Skills;
using Npgsql;

namespace Eve.Services.Skills;

/// <summary>Pauses over-capacity training queues when an account's extra slots expire; one durable job runs per slot.</summary>
public sealed class MultipleTrainingSlotExpiry(
    DurableScheduler scheduler,
    CharacterTraining training,
    TrainingAnnouncer announcer,
    CharacterSessions sessions,
    Func<long, CancellationToken, Task<IReadOnlyList<long>>> accountCharacters,
    Func<long?, CancellationToken, Task<IReadOnlyList<(long AccountId, DateTimeOffset EndsAt)>>>? savedSlotExpiries = null)
{
    public const string JobKind = "skills.mctSlotExpiry";

    public sealed record AccountJob(long AccountId, long ExpiryFileTime = 0);

    private sealed class AccountGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References { get; set; }
    }

    private readonly Dictionary<long, AccountGate> _accountGates = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(long AccountId, long Boundary), byte> _announcedExpiries = new();

    /// <summary>Registers the job kind with the scheduler; the Host calls it once at composition.</summary>
    public void Register()
    {
        if (savedSlotExpiries is not null)
            training.ReconcileTrainingSlotsAsync = ReconcileAccountAsync;
        scheduler.Register(JobKind, (job, token) =>
        {
            var payload = job.Payload<AccountJob>()!;
            return payload.ExpiryFileTime > 0
                ? PauseOverLimitAtAsync(payload.AccountId, payload.ExpiryFileTime, token)
                : PauseOverLimitAsync(payload.AccountId, token);
        });
    }

    private async Task WithAccountGateAsync(long accountId, Func<Task> action, CancellationToken token)
    {
        AccountGate gate;
        lock (_accountGates)
        {
            if (!_accountGates.TryGetValue(accountId, out gate!))
                _accountGates.Add(accountId, gate = new AccountGate());
            gate.References++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(token);
            try { await action(); }
            finally { gate.Semaphore.Release(); }
        }
        finally
        {
            lock (_accountGates)
                if (--gate.References == 0)
                {
                    _accountGates.Remove(accountId);
                    gate.Semaphore.Dispose();
                }
        }
    }

    private Task ReconcileAccountAsync(long accountId, long throughFileTime, CancellationToken token) =>
        WithAccountGateAsync(accountId, async () =>
        {
            var slots = await savedSlotExpiries!(accountId, token);
            foreach (var boundary in slots.Where(slot => slot.AccountId == accountId && slot.EndsAt.ToFileTime() <= throughFileTime)
                .Select(slot => slot.EndsAt.ToFileTime()).Distinct().Order())
                if (await PauseOverLimitCoreAsync(accountId, boundary, token, announceNoChange: false))
                    _announcedExpiries[(accountId, boundary)] = 0;
        }, token);

    /// <summary>Schedules the expiry of a slot granted in the caller's transaction, so the grant and its job commit together.</summary>
    public Task ScheduleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long accountId, DateTimeOffset endsAt, CancellationToken cancellationToken)
    {
        var endsMs = endsAt.ToUnixTimeMilliseconds();
        return scheduler.ScheduleAsync(
            connection, transaction,
            new JobSpec(JobKind, endsMs) { Key = $"{accountId}:{endsMs}", Payload = new AccountJob(accountId, endsAt.ToFileTime()) },
            cancellationToken);
    }

    /// <summary>Rebuilds missing expiry jobs for persisted slots and applies expiries that elapsed while the host was stopped.</summary>
    public async Task ReconcileSavedSlotsAsync(CancellationToken cancellationToken)
    {
        if (savedSlotExpiries is null)
            return;

        var slots = await savedSlotExpiries(null, cancellationToken);
        var expiredSlots = new List<(long AccountId, DateTimeOffset EndsAt)>();
        foreach (var (accountId, endsAt) in slots)
        {
            var endsMs = endsAt.ToUnixTimeMilliseconds();
            if (endsMs <= scheduler.Now)
            {
                expiredSlots.Add((accountId, endsAt));
                continue;
            }

            await scheduler.ScheduleAsync(
                new JobSpec(JobKind, endsMs)
                {
                    Key = $"{accountId}:{endsMs}",
                    Payload = new AccountJob(accountId, endsAt.ToFileTime()),
                },
                cancellationToken);
        }

        foreach (var (accountId, endsAt) in expiredSlots
            .Distinct()
            .OrderBy(slot => slot.EndsAt)
            .ThenBy(slot => slot.AccountId))
            await PauseOverLimitAtAsync(accountId, endsAt.ToFileTime(), cancellationToken);
    }

    /// <summary>Pauses the running queues that the account's remaining slots no longer cover, then tells the account's clients.</summary>
    public async Task PauseOverLimitAsync(long accountId, CancellationToken cancellationToken)
        => await PauseOverLimitAsync(accountId, null, cancellationToken);

    private Task PauseOverLimitAtAsync(long accountId, long expiryFileTime, CancellationToken cancellationToken) =>
        WithAccountGateAsync(accountId, async () =>
        {
            var alreadyAnnounced = _announcedExpiries.ContainsKey((accountId, expiryFileTime));
            await PauseOverLimitCoreAsync(accountId, expiryFileTime, cancellationToken, !alreadyAnnounced);
            if (alreadyAnnounced) _announcedExpiries.TryRemove((accountId, expiryFileTime), out _);
        }, cancellationToken);

    private Task PauseOverLimitAsync(long accountId, long? expiryFileTime, CancellationToken cancellationToken) =>
        WithAccountGateAsync(accountId, () => PauseOverLimitCoreAsync(accountId, expiryFileTime, cancellationToken), cancellationToken);

    private async Task<bool> PauseOverLimitCoreAsync(long accountId, long? expiryFileTime, CancellationToken cancellationToken, bool announceNoChange = true)
    {
        var characters = await accountCharacters(accountId, cancellationToken);
        var historicalBoundary = savedSlotExpiries is null ? null : expiryFileTime;
        var savedSlots = historicalBoundary is null ? [] : await savedSlotExpiries!(accountId, cancellationToken);
        if (historicalBoundary is { } boundary && !savedSlots.Any(slot =>
                slot.AccountId == accountId && slot.EndsAt.ToFileTime() == boundary))
            return false; // a previous slot expiry was extended and its scheduled job is now stale

        var allowed = historicalBoundary is { } boundaryAt
            ? 1 + savedSlots.Count(slot => slot.AccountId == accountId && slot.EndsAt.ToFileTime() > boundaryAt)
            : 1 + training.Settings.AdditionalTrainingSlots(accountId);
        var running = new List<(long CharacterId, long Points)>();
        foreach (var characterId in characters)
        {
            var view = await training.ViewAtAsync(characterId, accountId,
                historicalBoundary ?? training.Now, cancellationToken);
            if (view.State.Running && !(view.State.ActiveStart > historicalBoundary))
                running.Add((characterId, view.TotalPoints));
        }

        var told = false;
        var paused = false;
        foreach (var (characterId, _) in running.OrderBy(r => r.Points).ThenBy(r => r.CharacterId).Take(Math.Max(0, running.Count - allowed)))
        {
            var stopped = await training.AbortAtAsync(characterId, accountId,
                historicalBoundary ?? training.Now, cancellationToken, reconcileSlots: false);
            if (stopped is not null) paused = true;
            if (stopped is { } update && sessions.Of(characterId) is { } session)
            {
                // The paused character hears the stop and every client of the account refreshes its available queue count.
                await announcer.AnnounceStoppedAsync(session, update);
                told = true;
            }
        }

        if (!told && (announceNoChange || paused))
            announcer.AnnounceExtraSlotsChanged(accountId);
        return paused;
    }
}
