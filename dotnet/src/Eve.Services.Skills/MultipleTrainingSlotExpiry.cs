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

    /// <summary>Registers the job kind with the scheduler; the Host calls it once at composition.</summary>
    public void Register()
    {
        if (savedSlotExpiries is not null)
            training.ReconcileTrainingSlotsAsync = async (connection, transaction, accountId, through, token) =>
            {
                var expiries = await ExpiriesAsync(accountId, token);
                if (expiries is null || !expiries.Any(at => at <= through))
                    return null;
                var characters = await accountCharacters(accountId, token);
                var updates = await training.PauseOverLimitAsync(connection, transaction, accountId, characters, expiries, through, token);
                return updates.Count == 0 ? null : () => AnnounceAsync(accountId, updates, refreshAccount: false);
            };

        scheduler.Register(JobKind, async (job, token) =>
        {
            var payload = job.Payload<AccountJob>()!;
            await CharacterTraining.LockAccountAsync(job.Connection, job.Transaction, payload.AccountId, token);
            var expiries = payload.ExpiryFileTime > 0 ? await ExpiriesAsync(payload.AccountId, token) : null;
            if (expiries is not null && !expiries.Contains(payload.ExpiryFileTime))
                return; // A renewal replaced this expiry.
            var characters = await accountCharacters(payload.AccountId, token);
            var updates = await training.PauseOverLimitAsync(job.Connection, job.Transaction, payload.AccountId,
                characters, expiries, expiries is null ? training.Now : payload.ExpiryFileTime, token);
            job.AfterCommit(_ => AnnounceAsync(payload.AccountId, updates, refreshAccount: true));
        });
    }

    private async Task<long[]?> ExpiriesAsync(long accountId, CancellationToken token) =>
        savedSlotExpiries is null ? null : (await savedSlotExpiries(accountId, token))
            .Where(slot => slot.AccountId == accountId).Select(slot => slot.EndsAt.ToFileTime()).ToArray();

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
        var now = scheduler.Now;
        foreach (var (accountId, endsAt) in slots.Where(slot => slot.EndsAt.ToUnixTimeMilliseconds() > now))
        {
            var endsMs = endsAt.ToUnixTimeMilliseconds();
            await scheduler.ScheduleAsync(
                new JobSpec(JobKind, endsMs)
                {
                    Key = $"{accountId}:{endsMs}",
                    Payload = new AccountJob(accountId, endsAt.ToFileTime()),
                },
                cancellationToken);
        }

        var through = DateTimeOffset.FromUnixTimeMilliseconds(now).ToFileTime();
        foreach (var accountId in slots.Where(slot => slot.EndsAt.ToFileTime() <= through).Select(slot => slot.AccountId).Distinct())
        {
            var expiries = await ExpiriesAsync(accountId, cancellationToken);
            var characters = await accountCharacters(accountId, cancellationToken);
            if (characters.Count > 0)
                await AnnounceAsync(accountId, await training.PauseOverLimitAsync(accountId, characters, expiries,
                    through, cancellationToken), refreshAccount: false);
        }
    }

    /// <summary>Pauses over-capacity queues at the current time and refreshes the account's clients.</summary>
    public async Task PauseOverLimitAsync(long accountId, CancellationToken cancellationToken)
    {
        var characters = await accountCharacters(accountId, cancellationToken);
        var updates = await training.PauseOverLimitAsync(accountId, characters, null, training.Now, cancellationToken);
        await AnnounceAsync(accountId, updates, refreshAccount: true);
    }

    private async Task AnnounceAsync(long accountId, IReadOnlyList<TrainingUpdate> updates, bool refreshAccount)
    {
        foreach (var update in updates)
            if (sessions.Of(update.CharacterId) is { } session)
                await announcer.AnnounceStoppedAsync(session, update, refreshAccount: false);
        if (refreshAccount)
            announcer.AnnounceExtraSlotsChanged(accountId);
    }
}
