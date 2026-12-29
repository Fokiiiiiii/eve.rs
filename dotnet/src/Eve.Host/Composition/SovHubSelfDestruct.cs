using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Corporations;
using Eve.Events;
using Eve.GameStore;
using Eve.Host.Persistence.Structures;
using Eve.Inventory;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Space;
using Eve.Services.Space.Entosis;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

internal sealed class SovHubSelfDestruct(
    NpgsqlDataSource source, CorporationStore corporations, PgItemStore items, StructureStore structures,
    PersistenceStore store, OwnerSession owner, GameStoreCache cache, SemaphoreSlim sovereigntyGate,
    DurableScheduler scheduler, EventBus events, ISimulation sim, SpaceSessions space,
    StructureDestructionLootAuthority loot, StructureTimers? timers = null, EntosisCaptureService? entosis = null,
    Func<PersistenceSovHubGateway?>? hubGateway = null)
{
    internal const string JobKind = "sovereignty.hub.self-destruct";
    internal const string ChangedTopic = "sovereignty.hub.self-destruct-changed";
    internal const string CountdownField = "hubSelfDestruct";
    private const string Table = "sovereignty";
    private const string Systems = "systems";
    private const string Hubs = "hubs";
    // menuFunctions.SelfDestructStructure and celestialCheckers use a 20-minute timer and maxConfigureDistance.
    internal const long DelayMs = 20 * 60 * 1000;
    private const double ConfigureDistance = 5_000;

    internal sealed record Countdown(Guid Generation, int SystemId, long ItemId, long CorporationId, long AllianceId, long DueMs);
    // notificationFormatMapping maps these to StructureDestructRequested,
    // StructureDestructCancel, and SovStructureDestructFinished.
    internal const int Requested = 167;
    internal const int Cancelled = 168;
    internal const int Finished = 169;
    internal sealed record Change(Countdown Timer, int? NotificationType, long CharacterId = 0, string? CorporationName = null);

    internal void Register()
    {
        scheduler.Register(JobKind, async (job, token) =>
        {
            var timer = job.Payload<Countdown>() ?? throw new InvalidOperationException("Missing hub self-destruct deadline.");
            if (job.NowMs < timer.DueMs)
            {
                job.RunAgainAt(timer.DueMs);
                return;
            }

            // The claim row is the idempotency record. Keep the sovereignty gate through the
            // state commit and cache update, then let the scheduler acknowledge the job.
            await CompleteAsync(timer, token);
        });
        events.Subscribe("sovereignty.hub.self-destruct-scene", [ChangedTopic], async (context, token) =>
        {
            var timer = context.Event.Payload<Change>()!.Timer;
            await sovereigntyGate.WaitAsync(token);
            try
            {
                var system = CachedSystem(timer.SystemId);
                if (Id(system, "infrastructureHubID") == timer.ItemId)
                    await PublishDeadlineAsync(sim, timer.ItemId, DeadlineOf(system, timer.ItemId), token);
            }
            finally
            {
                sovereigntyGate.Release();
            }
        }, startAt: StartAt.Beginning);
    }

    internal async Task ChangeAsync(ClientSession session, int systemId, long itemId, bool abort, CancellationToken token)
    {
        if (session.CharacterId is not { } actor)
            return;

        var systemKey = Key(systemId);
        var itemKey = Key(itemId);
        await sovereigntyGate.WaitAsync(token);
        try
        {
            if (await space.SurfaceDistanceToItemAsync(session, itemId, token) is not { } distance ||
                !double.IsFinite(distance) || distance >= ConfigureDistance || !space.IsInPublicSystem(session, systemId))
                return;

            await cache.FlushTableAndWaitAsync(Table, token);
            var cached = CachedSystem(systemId);
            if (Id(cached, "infrastructureHubID") != itemId || Id(cached, "corporationID") is not (> 0 and var corporationId))
                return;

            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            var corporation = await corporations.GetForUpdateAsync(connection, transaction, corporationId, token);
            var system = await LockRowAsync(connection, transaction, Systems, systemKey, token);
            if (corporation is not { IsNpc: false, Deleted: false, AllianceId: > 0 and var allianceId } ||
                !IsCurrentHub(system, systemId, itemId, corporationId, allianceId))
                return;
            // CrpAccessDenied uses UI/Corporations/AccessRestrictions/InsufficientRoles in HostRpcErrors.
            if (!await corporations.HasLockedRoleAsync(connection, transaction, corporation, actor, CorporationRoles.Director, token))
                throw new CorporationError("CORPORATION_ACCESS_DENIED");

            var hub = await LockRowAsync(connection, transaction, Hubs, itemKey, token);
            var record = await structures.GetAsync(connection, transaction, itemId, true, token);
            var item = await items.LockAndGetAsync(connection, transaction, itemId, token);
            if (!IsLive(hub, record, item, systemId, itemId, corporationId, allianceId))
                return;

            var active = ReadCountdown(system);
            var currentTime = scheduler.Now;
            Countdown timer;
            var sameOwner = active is not null && active.ItemId == itemId &&
                active.CorporationId == corporationId && active.AllianceId == allianceId;
            if (abort)
            {
                if (active is null || !sameOwner || currentTime >= active.DueMs)
                    return;
                timer = active;
                system!.Remove(CountdownField);
                await scheduler.CancelAsync(connection, transaction, JobKind, JobKey(timer), token);
            }
            else
            {
                if (sameOwner)
                    return;
                if (active is not null)
                    await scheduler.CancelAsync(connection, transaction, JobKind, JobKey(active), token);
                timer = new Countdown(Guid.NewGuid(), systemId, itemId, corporationId, allianceId, checked(currentTime + DelayMs));
                system![CountdownField] = JsonSerializer.SerializeToNode(timer);
                await scheduler.ScheduleAsync(connection, transaction, new JobSpec(JobKind, timer.DueMs)
                {
                    Key = JobKey(timer), Payload = timer,
                }, token);
            }

            await SaveAsync(connection, transaction, system!, new Change(timer, abort ? Cancelled : Requested, actor, abort ? null : corporation.Name), false, token);
        }
        finally
        {
            sovereigntyGate.Release();
        }
    }

    private async Task CompleteAsync(Countdown timer, CancellationToken token)
    {
        var (systemId, itemId, corporationId, allianceId) = (timer.SystemId, timer.ItemId, timer.CorporationId, timer.AllianceId);
        await sovereigntyGate.WaitAsync(token);
        try
        {
            await cache.FlushTableAndWaitAsync(Table, token);
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            var corporation = await corporations.GetForUpdateAsync(connection, transaction, corporationId, token);
            var system = await LockRowAsync(connection, transaction, Systems, Key(systemId), token);
            if (ReadCountdown(system) != timer)
                return;

            var hub = await LockRowAsync(connection, transaction, Hubs, Key(itemId), token);
            var item = await items.LockAndGetAsync(connection, transaction, itemId, token);
            var record = await structures.GetAsync(connection, transaction, itemId, true, token);
            if (corporation is not { IsNpc: false, Deleted: false } || corporation.AllianceId != allianceId ||
                !IsCurrentHub(system, systemId, itemId, corporationId, allianceId) ||
                !IsLive(hub, record, item, systemId, itemId, corporationId, allianceId))
            {
                system!.Remove(CountdownField);
                await SaveAsync(connection, transaction, system, new Change(timer, null), false, token);
                return;
            }

            // Legacy hubs are restored from the sovereignty row at the system origin.
            var live = record ?? new StructureRecord(
                new StructureSnapshot { StructureId = itemId, State = StructureState.ShieldVulnerable, Upkeep = UpkeepState.FullPower },
                SpaceSovHubs.TypeSovereigntyHub, systemId, 0, 0, 0, 0, corporationId, allianceId,
                item?.CustomName ?? "", "", 0, new JsonObject(), 0);
            if (record is not null && timers?.ReleaseHeldItemsAsync is { } release)
                await release(connection, transaction, live, token);
            var accounting = hubGateway?.Invoke();
            if (accounting is null && system!["hubUpgradeConfiguration"] is JsonArray { Count: > 0 })
                throw new InvalidOperationException("Sovereignty hub fuel accounting is unavailable.");
            accounting?.ReadView(itemId, systemId, system!, timer.DueMs);
            var recovered = PersistenceSovHubGateway.RollDestructionLoot(system!, hub, timer.Generation);
            var drop = await loot.CompleteSovereigntyHubAsync(connection, transaction, live, recovered, token);
            if (record is not null)
            {
                if (timers?.RemoveDependentsAsync is { } remove)
                    await remove(connection, transaction, live, token);
                await structures.SaveAsync(connection, transaction, live.Snapshot with
                {
                    DestroyedMs = timer.DueMs, StateEndsMs = 0, PendingEffectiveMs = 0, UnanchorEndsMs = 0,
                }, token);
            }
            if (item is not null)
                await items.DeleteAsync(connection, transaction, itemId, token);

            if (entosis is not null)
                await entosis.RecordExternalHubLossAsync(connection, transaction, itemId, systemId, allianceId, timer.DueMs, token);
            PersistenceSovFwWriteOperations.ApplyHubLoss(system!, systemId, itemId, allianceId, Py.FileTimeFromUnixMs(timer.DueMs),
                preserveOtherClaim: true);
            var state = live.Snapshot;
            await events.PublishInTransactionAsync(connection, transaction, StructureTimers.StateChangedTopic,
                new StructureStateChanged(itemId, systemId, state.State, state.Upkeep, new StructureTimerInfo(0, 0, 0),
                    false, "destroyed", state.State, state.Upkeep, drop, OwnerCorporationId: corporationId, TypeId: live.TypeId),
                $"structure:{itemId}", token);
            await SaveAsync(connection, transaction, system!, new Change(timer, Finished), hub is not null, token);
        }
        finally
        {
            sovereigntyGate.Release();
        }
    }

    private async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, JsonObject system,
        Change change, bool deleteHub, CancellationToken token)
    {
        var systemKey = Key(change.Timer.SystemId);
        var hubKey = Key(change.Timer.ItemId);
        owner.AssertHealthy();
        await store.ApplyChangesAsync(connection, transaction, Table, [new RowUpsert(RowKey(Systems, systemKey), system.ToJsonString())],
            deleteHub ? [RowKey(Hubs, hubKey)] : null, owner.Fence, token);
        await events.PublishInTransactionAsync(connection, transaction, ChangedTopic, change, hubKey, token);
        await transaction.CommitAsync(CancellationToken.None);
        if (deleteHub)
            cache.RememberCommittedGroupRows(Table, [(Systems, systemKey, system), (Hubs, hubKey, null)]);
        else
            cache.RememberCommittedGroupRow(Table, Systems, systemKey, system);
        scheduler.Wake();
        events.Wake();
    }

    internal static long? DeadlineOf(JsonObject? system, long hubId) =>
        ReadCountdown(system) is { } timer && timer.ItemId == hubId &&
        Id(system, "corporationID") == timer.CorporationId && Id(system, "allianceID") == timer.AllianceId
            ? timer.DueMs : null;

    internal static async Task PublishDeadlineAsync(ISimulation sim, long itemId, long? dueMs, CancellationToken token)
    {
        if (!await sim.TrySetSlimFieldAsync(itemId, "selfDestructTime",
                dueMs is { } due ? new SimSlimInt(Py.FileTimeFromUnixMs(due)) : new SimSlimNone(), token))
            throw new InvalidOperationException($"Could not publish the self-destruct deadline of hub {itemId}.");
    }

    private JsonObject? CachedSystem(int systemId) => cache.Read(Table, $"/{Systems}/{Key(systemId)}").Data as JsonObject;

    private async Task<JsonObject?> LockRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string group, string key, CancellationToken token) =>
        await store.ReadRowAsync(connection, transaction, Table, RowKey(group, key), token, forUpdate: true) is { } json
            ? JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("The sovereignty row is not an object.")
            : null;

    internal static Countdown? ReadCountdown(JsonObject? system) => system?[CountdownField]?.Deserialize<Countdown>();

    private static bool IsCurrentHub(JsonObject? system, int systemId, long itemId, long corporationId, long allianceId) =>
        Id(system, "infrastructureHubID") == itemId && Id(system, "corporationID") == corporationId &&
        Id(system, "allianceID") == allianceId && Matches(system, "solarSystemID", systemId) && !Destroyed(system) &&
        (system?["structures"] as JsonArray)?.OfType<JsonObject>().Any(row =>
            (Id(row, "itemID") == itemId || Id(row, "structureID") == itemId) &&
            Id(row, "typeID") == SpaceSovHubs.TypeSovereigntyHub && !Destroyed(row) &&
            MatchesOwner(row, systemId, corporationId, allianceId)) == true;

    private static bool IsLive(JsonObject? hub, StructureRecord? record, Item? item, int systemId, long itemId, long corporationId, long allianceId) =>
        (hub is null || !Destroyed(hub) && Matches(hub, "itemID", itemId) && Matches(hub, "structureID", itemId) &&
            Matches(hub, "typeID", SpaceSovHubs.TypeSovereigntyHub) && MatchesOwner(hub, systemId, corporationId, allianceId)) &&
        (record is null || record is { TypeId: SpaceSovHubs.TypeSovereigntyHub, Snapshot: { DestroyedMs: 0, UnanchorEndsMs: 0 } } &&
            record.SolarSystemId == systemId && record.Snapshot.State != StructureState.Unanchored &&
            record.OwnerCorporationId == corporationId && record.AllianceId == allianceId) &&
        (item is null || item is { TypeId: SpaceSovHubs.TypeSovereigntyHub, Flag: ItemFlags.InSpace } &&
            item.LocationId == systemId && item.OwnerId == corporationId);

    private static bool MatchesOwner(JsonObject row, int systemId, long corporationId, long allianceId) =>
        Matches(row, "solarSystemID", systemId) && Matches(row, "allianceID", allianceId) &&
        Matches(row, "corporationID", corporationId) && Matches(row, "ownerID", corporationId) &&
        Matches(row, "ownerCorpID", corporationId) && Matches(row, "ownerCorporationID", corporationId);

    private static bool Destroyed(JsonObject? row) =>
        row?["destroyed"]?.ToString() is not (null or "false" or "False" or "0") || Id(row, "destroyedAt") > 0;

    private static bool Matches(JsonObject? row, string name, long value) => Id(row, name) is var id && (id == 0 || id == value);
    private static long Id(JsonObject? row, string name) =>
        long.TryParse(row?[name]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0;
    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
    private static string RowKey(string group, string key) => $"{group}{GameStoreTables.RowKeySeparator}{key}";
    internal static string JobKey(Countdown timer) => $"{timer.ItemId.ToString(CultureInfo.InvariantCulture)}:{timer.Generation:N}";
}
