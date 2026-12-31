using Eve.Dogma;
using Eve.Events;
using Eve.Hacking;
using Eve.Inventory;
using Eve.Scheduler;
using Eve.Space;
using Eve.Services.Space.Sites;
using Npgsql;

namespace Eve.Services.Space;

/// <summary>
/// A win unlocks a site container (<c>looted</c>); the last item taken clears it and publishes the site's objective fact.
/// Ordinary containers survive one failure. A ghost research cache detonates on the first failure.
/// </summary>
public sealed class SiteContainerHacks(NpgsqlDataSource source, SiteContainerStore store, PgItemStore items, EventBus events,
    Func<long> nowMs, Action<long> removeFromScene, DogmaStatic? statics = null)
{
    public const int DestroyAfterFailures = 2;

    private static int? TrainingProofType(SiteContainerRecord record) => record.Template switch
    {
        "signature-4091" => 32365,
        "signature-4092" => 32366,
        _ => null,
    };

    /// <summary>What the containers of a site hold, and the site, the type's name and the place of a container; without them every container has the plain loot.</summary>
    public Func<Task<SiteCanLoot>>? Loot { get; set; }

    public Func<SiteContainerRecord, SiteCan?>? CanOf { get; set; }

    private const string DetonationJob = "site.ghost.detonate";
    // A blast that could not be carried out by then hits nobody: whoever is there now came after it.
    private const long DetonationLimitMs = 30_000;
    private sealed record Detonation(long Site, int System, double[][] Positions, long AtMs);
    private DurableScheduler? _scheduler;

    public void AttachGhostDetonations(DurableScheduler scheduler,
        Func<JobContext, ulong, int, IReadOnlyList<IReadOnlyList<double>>, CancellationToken, Task<bool>> detonate)
    {
        _scheduler = scheduler;
        scheduler.Register(DetonationJob, async (job, token) =>
        {
            var blast = job.Payload<Detonation>()!;
            if (job.NowMs - blast.AtMs > DetonationLimitMs)
            {
                await store.RemoveGhostRevisionsAsync(job.Connection, job.Transaction, blast.Site, token);
                return;
            }
            try
            {
                if (await detonate(job, (ulong)blast.Site, blast.System, blast.Positions, token))
                {
                    await store.RemoveGhostRevisionsAsync(job.Connection, job.Transaction, blast.Site, token);
                    return;
                }
            }
            catch (SimUnavailableException)
            {
                // The pending job is retained when the link goes away with no reply.
            }
            job.RunAgainAt(job.NowMs + 5_000);
        });
    }

    internal async Task<IReadOnlyList<SiteContainerRecord>> DetonateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long siteId, CancellationToken token, long failedId = 0)
    {
        var caches = await store.DestroyResearchCachesAsync(connection, transaction, siteId, failedId, token);
        if (caches.Count == 0)
            return caches;
        var scheduler = _scheduler ?? throw new InvalidOperationException("Ghost detonation jobs are not attached.");
        await scheduler.ScheduleAsync(connection, transaction, new JobSpec(DetonationJob, scheduler.Now)
        {
            Key = $"ghost-detonation:{siteId}",
            Payload = new Detonation(siteId, caches[0].SolarSystemId, [.. caches.Select(cache => cache.Position)], scheduler.Now),
            OnDuplicate = OnDuplicate.Keep,
        }, token);
        foreach (var cache in caches)
            await PublishClearedAsync(connection, transaction, cache, token);
        return caches;
    }

    internal void RemoveDetonatedCaches(IReadOnlyList<SiteContainerRecord> caches)
    {
        foreach (var cache in caches)
            removeFromScene(cache.ContainerId);
        if (caches.Count > 0)
            _scheduler?.Wake();
    }

    /// <summary>The seed is the container's id, so an attempt that is settled again finds the same loot.</summary>
    private async Task<List<HackingLootItem>> LootOfAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteContainerRecord record, CancellationToken cancellationToken)
    {
        if ((record.RewardTypeId ?? TrainingProofType(record)) is { } proof)
            return [new HackingLootItem(proof, 1)];

        SiteCanLoot? rules = null;
        var can = Loot is null ? null : CanOf?.Invoke(record);
        var random = new Random((int)SiteSeed.Hash($"{record.ContainerId}:loot"));
        if (can is not null)
        {
            rules = await Loot!();
            if (SiteCanLoot.Covers(can))
            {
                return [.. rules.Roll(can, random.NextDouble)];
            }
        }
        var profile = SiteLoot.ProfileOf(record.Relic);
        var typeIds = await SiteLoot.TypeIdsAsync(connection, transaction, SiteLoot.TagsOf(profile).SelectMany(tag => tag.Candidates), cancellationToken);
        var loot = SiteLoot.Roll(profile, record.ContainerId, typeIds).Select(item => new HackingLootItem(item.TypeId, item.Quantity)).ToList();
        if (can is not null)
        {
            loot.AddRange(rules!.DroneCopies(can, random.NextDouble));
        }
        return loot;
    }

    public async ValueTask<HackableTarget?> FindAsync(long containerId, CancellationToken cancellationToken, long characterId = 0)
    {
        if (await store.GetAsync(containerId, cancellationToken) is not { State: "secure" } record || record.ExpiresAtMs <= nowMs() ||
            (record.MissionOwnerId != 0 && record.MissionOwnerId != characterId))
        {
            return null;
        }
        const int tierDifficulty = 1919;
        var difficulty = record.Difficulty;
        if (statics is not null)
        {
            await statics.EnsureTypesAsync([record.TypeId], cancellationToken);
            if (statics.Type(record.TypeId) is { } type && type.Attributes.TryGetValue(tierDifficulty, out var tier)
                && double.IsFinite(tier) && tier >= 0)
                difficulty = (int)Math.Min(5, tier);
        }

        return new HackableTarget(record.ContainerId, record.SolarSystemId, difficulty, record.Relic, record.TypeId)
        {
            Preset = record.Template == "signature-4092" ? HackingBoardPreset.DataTraining
                : record.RewardTypeId.HasValue || TrainingProofType(record).HasValue ? HackingBoardPreset.GuardedTraining
                : HackingBoardPreset.Standard,
        };
    }

    public ValueTask<bool> TryReserveAsync(HackableTarget target, Guid reservationId, long characterId, long sessionId, CancellationToken cancellationToken) =>
        new(store.TryReserveHackAsync(target.ItemId, reservationId, characterId, sessionId, nowMs(), cancellationToken));

    public ValueTask ReleaseReservationAsync(Guid reservationId, CancellationToken cancellationToken) =>
        new(store.ReleaseHackReservationAsync(reservationId, nowMs(), cancellationToken));

    /// <summary>
    /// A win puts the loot in the container's cargo. A win with nothing to roll clears it at once.
    /// </summary>
    public async ValueTask<IReadOnlyList<HackingLootItem>> EndedAsync(
        HackableTarget target, Guid reservationId, bool won, long characterId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var attempt = await store.GetHackAttemptAsync(connection, transaction, reservationId, cancellationToken);
        if (attempt is null || attempt.ContainerId != target.ItemId || attempt.CharacterId != characterId)
            throw new InvalidOperationException($"hacking reservation {reservationId} does not own container {target.ItemId}");
        if (attempt.State is "won" or "lost")
        {
            await transaction.CommitAsync(cancellationToken);
            return attempt.Contents;
        }
        if (attempt.State != "active")
            throw new InvalidOperationException($"hacking reservation {reservationId} is {attempt.State}");
        var record = await store.GetAsync(connection, transaction, target.ItemId, forUpdate: true, cancellationToken);
        if (record is { State: "destroyed", Role: "research_cache" } or { State: "destroyed", MissionOwnerId: > 0 })
        {
            await store.CompleteHackAttemptAsync(connection, transaction, reservationId, "lost", [], nowMs(), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return [];
        }
        if (record is not { State: "secure" })
            throw new InvalidOperationException($"container {target.ItemId} is no longer secure");

        if (won)
        {
            var loot = await LootOfAsync(connection, transaction, record, cancellationToken);
            foreach (var item in loot)
            {
                var copy = item.BlueprintRuns is not null;
                await items.CreateAsync(connection, transaction, new NewItem(item.TypeId, characterId, record.ContainerId, ItemFlags.Cargo, item.Quantity, copy,
                    BlueprintCopy: copy, BlueprintRuns: item.BlueprintRuns, MaterialEfficiency: item.MaterialEfficiency, TimeEfficiency: item.TimeEfficiency), cancellationToken);
            }
            if (loot.Count == 0)
            {
                await ClearAsync(connection, transaction, record, cancellationToken);
            }
            else
            {
                if (!await store.SetStateIfSecureAsync(connection, transaction, record.ContainerId, "looted", cancellationToken))
                    throw new InvalidOperationException($"container {record.ContainerId} could not be settled as looted");
            }
            if (!await store.CompleteHackAttemptAsync(connection, transaction, reservationId, "won", loot, nowMs(), cancellationToken))
                throw new InvalidOperationException($"hacking reservation {reservationId} was already settled");
            await transaction.CommitAsync(cancellationToken);
            if (loot.Count == 0)
                removeFromScene(record.ContainerId);
            return loot;
        }
        var ghost = record.Role == "research_cache" && CanOf?.Invoke(record)?.Site.Pool == "ghost";
        IReadOnlyList<SiteContainerRecord> caches = [];
        bool destroyed = false;
        if (ghost)
            caches = await DetonateAsync(connection, transaction, record.SiteId, cancellationToken, record.ContainerId);
        else if (TrainingProofType(record) is null)
        {
            var failures = await store.RecordFailureAsync(connection, transaction, record.ContainerId, cancellationToken)
                ?? throw new InvalidOperationException($"container {record.ContainerId} could not record the hacking failure");
            destroyed = failures >= DestroyAfterFailures;
        }
        if (destroyed)
        {
            if (!await store.SetStateIfSecureAsync(connection, transaction, record.ContainerId, "destroyed", cancellationToken))
                throw new InvalidOperationException($"container {record.ContainerId} could not be destroyed after hacking failures");
            await PublishClearedAsync(connection, transaction, record, cancellationToken);
        }
        if (!await store.CompleteHackAttemptAsync(connection, transaction, reservationId, "lost", [], nowMs(), cancellationToken))
            throw new InvalidOperationException($"hacking reservation {reservationId} was already settled");
        await transaction.CommitAsync(cancellationToken);
        RemoveDetonatedCaches(caches);
        if (destroyed)
        {
            removeFromScene(record.ContainerId);
        }
        return [];
    }

    /// <summary>
    /// An item left a place. When the place is a looted container and nothing is left in it, the container clears in the same transaction and the
    /// site is told (<c>site.container.cleared</c>); the container's ball leaves the scene. Any other place is not this container's concern.
    /// </summary>
    public async Task OnItemLeftAsync(EventContext context, CancellationToken cancellationToken)
    {
        if (!context.Event.Json().TryGetProperty("previousLocationId", out var previous) || !previous.TryGetInt64(out var previousLocationId))
            return;
        var (connection, transaction) = (context.Connection, context.Transaction);
        if (await store.GetAsync(connection, transaction, previousLocationId, forUpdate: true, cancellationToken) is not { State: "looted" } record)
        {
            return;
        }
        if (await items.CountInLocationAsync(connection, transaction, previousLocationId, cancellationToken) > 0)
        {
            return;
        }
        await ClearAsync(connection, transaction, record, cancellationToken);
        context.AfterCommit(_ =>
        {
            removeFromScene(record.ContainerId);
            return Task.CompletedTask;
        });
    }

    private async Task ClearAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteContainerRecord record, CancellationToken cancellationToken)
    {
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        await store.SetStateAsync(connection, transaction, record.ContainerId, "cleared", cancellationToken);
        await items.DeleteAsync(connection, transaction, record.ContainerId, cancellationToken);
        await PublishClearedAsync(connection, transaction, record, cancellationToken);
    }

    private Task PublishClearedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteContainerRecord record, CancellationToken cancellationToken) =>
        events.PublishAsync(connection, transaction, SiteContainerTopics.Cleared,
            new { solarSystemId = record.SolarSystemId, site = record.SiteId, container = record.ContainerId,
                missionOwner = record.State == "looted" ? record.MissionOwnerId : 0 }, key: $"system:{record.SolarSystemId}", cancellationToken: cancellationToken);
}

public static class SiteContainerTopics
{
    /// <summary>The topic the cosmic site director counts (<see cref="Eve.Services.Space.Sites.CosmicSiteDirector.ContainerClearedTopic"/>).</summary>
    public const string Cleared = Eve.Services.Space.Sites.CosmicSiteDirector.ContainerClearedTopic;
}
