using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Corporations;
using Eve.Dogma;
using Eve.Events;
using Eve.GameStore;
using Eve.Host.MercenaryDens;
using Eve.Inventory;
using Eve.Planets;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Planets;
using Eve.Services.Space;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private OrbitalOwnership OrbitalOwnershipProvider() =>
        new(source, corporations, items, planetMgr, structureStore, dogma, mailStore, mailStoreOwner, mailCache,
            deployedSkyhookStore, orbitalDeploymentGate, sovereigntyWriteGate, sim, spaceSessions!, foundations.Events, foundations.Scheduler);
}

internal sealed class OrbitalOwnership(NpgsqlDataSource source, CorporationStore corporations, PgItemStore items,
    PlanetMgrService planetMgr, StructureStore structureStore, DogmaStatic dogma, PersistenceStore mailStore, OwnerSession mailStoreOwner,
    GameStoreCache mailCache, OrbitalStore<Skyhook>? deployedSkyhookStore, SemaphoreSlim orbitalDeploymentGate,
    SemaphoreSlim sovereigntyWriteGate, ISimulation? sim, SpaceSessions space, EventBus events, DurableScheduler scheduler)
{
    internal async Task TransferAsync(ClientSession session, int systemId, long itemId,
        long oldOwnerId, long newOwnerId, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } actor || oldOwnerId <= 0 || newOwnerId <= 0 || oldOwnerId == newOwnerId)
            return;

        const string table = "sovereignty";
        const string group = "skyhooks";
        var key = itemId.ToString(CultureInfo.InvariantCulture);
        var rowKey = $"{group}{GameStoreTables.RowKeySeparator}{key}";
        var officePlanet = Customs.PlanetOf(itemId);
        JsonObject? projection = null;
        long allianceId = 0;
        long? siloId = null;
        var upwellTransferred = false;

        // Deployment and the sovereignty projection both change the planet's orbital assignment.
        await orbitalDeploymentGate.WaitAsync(cancellationToken);
        try
        {
            await sovereigntyWriteGate.WaitAsync(cancellationToken);
            try
            {
                await mailCache.FlushTableAndWaitAsync(table, cancellationToken);
                var systemKey = systemId.ToString(CultureInfo.InvariantCulture);
                if (ReadId(mailCache.Read(table, $"/systems/{systemKey}").Data as JsonObject, "infrastructureHubID") == itemId)
                {
                    await TransferHubAsync(session, actor, systemId, systemKey, itemId, key,
                        oldOwnerId, newOwnerId, cancellationToken);
                    return;
                }

                if (deployedSkyhookStore is { } active && active.Get(itemId) is not null)
                {
                    if (await active.ChangeLockedAsync(itemId, async (connection, transaction, current) =>
                        await TransferAsync(connection, transaction, current)
                            ? current with { CorporationId = newOwnerId, AllianceId = allianceId }
                            : null, cancellationToken) is null)
                        return;
                }
                else
                {
                    await using var connection = await source.OpenConnectionAsync(cancellationToken);
                    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                    if (!await TransferAsync(connection, transaction, null))
                        return;
                    await transaction.CommitAsync(CancellationToken.None);
                }

                if (upwellTransferred)
                {
                    events.Wake();
                    return;
                }

                if (projection is not null)
                    mailCache.RememberCommittedGroupRow(table, group, key, projection);

                if (sim is { } simulation)
                {
                    var ownership = new SimSlimTuple([
                        new SimSlimInt(newOwnerId),
                        new SimSlimInt(officePlanet.HasValue ? 0 : newOwnerId),
                        new SimSlimInt(officePlanet.HasValue ? 0 : allianceId),
                    ]);
                    await PublishOwnerAsync(simulation, itemId, ownership);
                    if (siloId is { } silo)
                        await PublishOwnerAsync(simulation, silo, ownership);

                    // Read on the same link after the writes so the scene has had a chance to apply both.
                    // If the ball is gone, its next placement reads the committed owner instead.
                    await simulation.GetSceneBodyAsync(
                        new SimGetSceneBody(SimClient.NextRequestId(), SimSceneKey.SolarSystem(systemId), itemId),
                        CancellationToken.None);
                }
            }
            finally
            {
                sovereigntyWriteGate.Release();
            }
        }
        finally
        {
            orbitalDeploymentGate.Release();
        }

        async Task<bool> TransferAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Skyhook? current)
        {
            var token = cancellationToken;
            var first = await corporations.GetForUpdateAsync(connection, transaction, Math.Min(oldOwnerId, newOwnerId), token);
            var second = await corporations.GetForUpdateAsync(connection, transaction, Math.Max(oldOwnerId, newOwnerId), token);
            if (first is not { IsNpc: false, Deleted: false } || second is not { IsNpc: false, Deleted: false })
                return false;
            var (oldOwner, newOwner) = first.Id == oldOwnerId ? (first, second) : (second, first);
            if (!await corporations.HasLockedRoleAsync(connection, transaction, oldOwner, actor, CorporationRoles.Director, token))
                return false;
            allianceId = newOwner.AllianceId ?? 0;

            var projectedHooks = mailCache.Read(table, $"/{group}").Data as JsonObject;
            bool AnotherSkyhook(long planetId) =>
                (deployedSkyhookStore?.All.Any(hook => hook.ItemId != itemId && hook.PlanetId == planetId) ?? false)
                || (projectedHooks?.Any(pair => pair.Key != key && pair.Value is JsonObject row
                    && IsLive(row) && ReadId(row, "planetID") == planetId) ?? false);

            if (officePlanet is { } office)
            {
                await planetMgr.LockOrbitalAssignmentAsync(connection, transaction, office, token);
                return !AnotherSkyhook(office) && await planetMgr.TransferOfficeAsync(connection, transaction,
                    itemId, systemId, oldOwnerId, newOwnerId, token);
            }

            var candidate = await structureStore.GetAsync(connection, transaction, itemId, false, token);
            if (current is null && candidate is { } found && found.TypeId != SkyhookRules.TypeId)
            {
                await dogma.EnsureTypesAsync([found.TypeId], token);
                var hull = await items.LockAndGetAsync(connection, transaction, itemId, token);
                var ordinary = await structureStore.GetAsync(connection, transaction, itemId, true, token);
                if (ordinary is null || ordinary.TypeId != found.TypeId || ordinary.TypeId == SpaceSovHubs.TypeSovereigntyHub || dogma.Type(ordinary.TypeId)?.CategoryId != 65 ||
                    ordinary.SolarSystemId != systemId || ordinary.Snapshot.DestroyedMs != 0 ||
                    ordinary.Snapshot.State != StructureState.ShieldVulnerable || ordinary.Snapshot.UnanchorEndsMs != 0 ||
                    ordinary.OwnerCorporationId != oldOwnerId || hull is not { Flag: ItemFlags.InSpace } ||
                    hull.TypeId != ordinary.TypeId || hull.LocationId != systemId || hull.OwnerId != oldOwnerId)
                    return false;

                await items.MoveToOwnerAsync(connection, transaction, itemId, newOwnerId, systemId, ItemFlags.InSpace, token);
                await structureStore.TransferOwnerAsync(connection, transaction, ordinary, newOwnerId, allianceId, token);
                await events.PublishInTransactionAsync(connection, transaction, UpwellTransferredTopic,
                    new UpwellTransferred(systemId, itemId, newOwnerId), key, token);
                upwellTransferred = true;
                return true;
            }
            var structure = await structureStore.GetAsync(connection, transaction, itemId, true, token);
            projection = await mailStore.ReadRowAsync(connection, transaction, table, rowKey, token, forUpdate: true) is { } json
                ? JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("The skyhook projection is not an object.")
                : null;

            var planet = current?.PlanetId ?? ReadId(projection ?? structure?.Doc, "planetID");
            if (planet is <= 0 or >= 1_000_000_000 || AnotherSkyhook(planet)
                || current is not null && (current.CorporationId != oldOwnerId || current.SolarSystemId != systemId)
                || structure is not null && (structure.TypeId != SkyhookRules.TypeId || structure.SolarSystemId != systemId
                    || structure.OwnerCorporationId != oldOwnerId || structure.Snapshot.DestroyedMs > 0
                    || structure.Snapshot.State == StructureState.Unanchored)
                || projection is not null && (!IsLive(projection) || ReadId(projection, "solarSystemID") != systemId
                    || ReadId(projection, "planetID") != planet || !HasOwner(projection, oldOwnerId)))
                return false;

            await planetMgr.LockOrbitalAssignmentAsync(connection, transaction, planet, token);
            var officeItem = await items.LockAndGetAsync(connection, transaction, Customs.OfficeId(planet), token);
            if (officeItem is { TypeId: Customs.OfficeTypeId, LocationId: var location } && location == systemId)
                return false;

            var item = await items.LockAndGetAsync(connection, transaction, itemId, token);
            if (item is not { TypeId: SkyhookRules.TypeId, Flag: ItemFlags.InSpace }
                || item.LocationId != systemId || item.OwnerId != oldOwnerId)
                return false;

            // Persisted legacy raid records identify the live silo by its item ID.
            var legacySiloId = projection?["raid"] is JsonObject raid && !IsSet(raid["closed"])
                ? ReadId(raid, "siloID")
                : 0;
            siloId = current?.Silo?.ItemId;
            if (legacySiloId > 0 && siloId.HasValue && siloId != legacySiloId)
                throw new InvalidOperationException("The skyhook records disagree about the active silo.");
            siloId ??= legacySiloId > 0 ? legacySiloId : null;
            if (siloId is { } silo && await items.LockAndGetAsync(connection, transaction, silo, token) is { } siloItem)
            {
                if (siloItem.TypeId != SkyhookSilo.TypeId || siloItem.OwnerId != oldOwnerId || siloItem.LocationId != systemId)
                    throw new InvalidOperationException("The skyhook and its silo have inconsistent custody.");
                await items.MoveToOwnerAsync(connection, transaction, silo, newOwnerId, siloItem.LocationId, siloItem.Flag, token);
            }

            await items.MoveToOwnerAsync(connection, transaction, itemId, newOwnerId, item.LocationId, item.Flag, token);
            if (structure is not null)
                await structureStore.TransferOrbitalOwnerAsync(connection, transaction, structure, planet, newOwnerId, allianceId, token);

            if (projection is not null)
            {
                projection["ownerCorpID"] = newOwnerId;
                projection["corporationID"] = newOwnerId;
                projection["allianceID"] = allianceId > 0 ? JsonValue.Create(allianceId) : null;
                if (projection.ContainsKey("ownerID"))
                    projection["ownerID"] = newOwnerId;
                mailStoreOwner.AssertHealthy();
                await mailStore.ApplyChangesAsync(connection, transaction, table,
                    [new RowUpsert(rowKey, projection.ToJsonString())], null, mailStoreOwner.Fence, token);
            }

            return true;
        }

        static bool HasOwner(JsonObject row, long owner) =>
            ReadId(row, "corporationID") is var corporation && (corporation == owner || corporation == 0 && ReadId(row, "ownerCorpID") == owner)
            && (ReadId(row, "ownerCorpID") is 0 || ReadId(row, "ownerCorpID") == owner)
            && (ReadId(row, "ownerID") is 0 || ReadId(row, "ownerID") == owner);

        static bool IsLive(JsonObject row) =>
            ReadId(row, "typeID") == SkyhookRules.TypeId && !IsSet(row["destroyed"]);
    }

    private const string HubTransferredTopic = "sovereignty.hub.ownership-transferred";
    private sealed record HubTransferred(int SystemId, long ItemId, long OldOwnerId, long NewOwnerId, long AllianceId,
        bool ClearSelfDestruct = false);

    private const string UpwellTransferredTopic = "structure.ownership_transferred";
    private sealed record UpwellTransferred(int SystemId, long ItemId, long NewOwnerId);

    internal void SubscribeOwnership()
    {
        events.Subscribe("structure.ownership_scene", [UpwellTransferredTopic], async (context, token) =>
        {
            var change = context.Event.Payload<UpwellTransferred>()
                ?? throw new InvalidOperationException("Missing Upwell ownership event payload.");
            await sovereigntyWriteGate.WaitAsync(token);
            try
            {
                if (sim is { } simulation && await structureStore.GetAsync(change.ItemId, token) is { } record &&
                    record.Snapshot.DestroyedMs == 0 && record.SolarSystemId == change.SystemId &&
                    record.OwnerCorporationId == change.NewOwnerId)
                    await PublishOwnerAsync(simulation, change.ItemId, new SimSlimTuple([
                        new SimSlimInt(record.OwnerCorporationId), new SimSlimInt(record.OwnerCorporationId), new SimSlimInt(record.AllianceId),
                    ]), token);
            }
            finally
            {
                sovereigntyWriteGate.Release();
            }
        }, startAt: StartAt.Beginning);

        events.Subscribe("sovereignty.hub.ownership-scene", [HubTransferredTopic], async (context, token) =>
        {
            if (sim is not { } simulation)
                return;
            var change = context.Event.Payload<HubTransferred>()
                ?? throw new InvalidOperationException("Missing sovereignty hub ownership event payload.");
            await sovereigntyWriteGate.WaitAsync(token);
            try
            {
                var current = mailCache.Read("sovereignty", $"/systems/{change.SystemId.ToString(CultureInfo.InvariantCulture)}").Data as JsonObject;
                if (ReadId(current, "infrastructureHubID") != change.ItemId)
                    return;
                if (ReadId(current, "corporationID") == change.NewOwnerId && ReadId(current, "allianceID") == change.AllianceId)
                    await PublishOwnerAsync(simulation, change.ItemId, new SimSlimTuple([
                        new SimSlimInt(change.NewOwnerId), new SimSlimInt(change.NewOwnerId), new SimSlimInt(change.AllianceId),
                    ]), token);
                if (change.ClearSelfDestruct)
                    await SovHubSelfDestruct.PublishDeadlineAsync(simulation, change.ItemId,
                        SovHubSelfDestruct.DeadlineOf(current, change.ItemId), token);
            }
            finally
            {
                sovereigntyWriteGate.Release();
            }
        }, startAt: StartAt.Beginning);
    }

    private async Task TransferHubAsync(ClientSession session, long actor, int systemId, string systemKey,
        long itemId, string hubKey, long oldOwnerId, long newOwnerId, CancellationToken token)
    {
        // OfferTransferSovStructureOwnership uses IsWithinConfigRange and appConst.maxConfigureDistance.
        const double configureDistance = 5_000;
        if (await space.SurfaceDistanceToItemAsync(session, itemId, token) is not { } distance ||
            !double.IsFinite(distance) || distance >= configureDistance || !space.IsInPublicSystem(session, systemId))
            return;

        const string table = "sovereignty";
        const string systems = "systems";
        const string hubs = "hubs";
        var systemRowKey = $"{systems}{GameStoreTables.RowKeySeparator}{systemKey}";
        var hubRowKey = $"{hubs}{GameStoreTables.RowKeySeparator}{hubKey}";
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        var first = await corporations.GetForUpdateAsync(connection, transaction, Math.Min(oldOwnerId, newOwnerId), token);
        var second = await corporations.GetForUpdateAsync(connection, transaction, Math.Max(oldOwnerId, newOwnerId), token);
        if (first is not { IsNpc: false, Deleted: false, AllianceId: > 0 and var alliance } ||
            second is not { IsNpc: false, Deleted: false } || second.AllianceId != alliance)
            return;
        var oldOwner = first.Id == oldOwnerId ? first : second;
        if (!await corporations.HasLockedRoleAsync(connection, transaction, oldOwner, actor, CorporationRoles.Director, token))
            return;

        var system = await LockRowAsync(systemRowKey);
        if (system is null || ReadId(system, "infrastructureHubID") != itemId ||
            ReadId(system, "allianceID") != alliance || ReadId(system, "corporationID") != oldOwnerId ||
            !Matches(system, "solarSystemID", systemId) || IsSet(system["destroyed"]))
            return;

        var structure = (system["structures"] as JsonArray ?? []).OfType<JsonObject>()
            .SingleOrDefault(row => ItemIdOf(row) == itemId);
        var hub = await LockRowAsync(hubRowKey);
        if (structure is null || ReadId(structure, "typeID") != SpaceSovHubs.TypeSovereigntyHub ||
            !MatchesCurrentOwner(structure) || hub is not null &&
            (!MatchesCurrentOwner(hub) || !Matches(hub, "typeID", SpaceSovHubs.TypeSovereigntyHub) ||
                (ItemIdOf(hub) is not 0 && ItemIdOf(hub) != itemId)))
            return;

        // The claim projection uses ownerID for the alliance, while structures use it for the corporation.
        var claimRows = (system["currentData"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(row => ReadId(row, "infrastructureHubID") is var hubId &&
                (hubId == itemId || hubId == 0 && ReadId(row, "corporationID") == oldOwnerId))
            .ToArray();
        if (claimRows.Any(row => !Matches(row, "corporationID", oldOwnerId) ||
            !Matches(row, "ownerID", alliance) || !Matches(row, "allianceID", alliance) ||
            !Matches(row, "solarSystemID", systemId)))
            return;

        var record = await structureStore.GetAsync(connection, transaction, itemId, true, token);
        if (record is not null && (record.TypeId != SpaceSovHubs.TypeSovereigntyHub || record.SolarSystemId != systemId ||
            record.OwnerCorporationId != oldOwnerId || record.AllianceId != alliance ||
            record.Snapshot.DestroyedMs != 0 || record.Snapshot.State == StructureState.Unanchored))
            return;

        // Legacy sovereignty hubs can be restored directly from the system record without an inventory row.
        var item = await items.LockAndGetAsync(connection, transaction, itemId, token);
        if (item is not null && (item.TypeId != SpaceSovHubs.TypeSovereigntyHub || item.LocationId != systemId ||
            item.Flag != ItemFlags.InSpace || item.OwnerId != oldOwnerId))
            return;

        if (item is not null)
            await items.MoveToOwnerAsync(connection, transaction, itemId, newOwnerId, item.LocationId, item.Flag, token);
        if (record is not null)
            await structureStore.TransferOwnerAsync(connection, transaction, record, newOwnerId, alliance, token);

        var countdown = SovHubSelfDestruct.ReadCountdown(system);
        var clearSelfDestruct = system.Remove(SovHubSelfDestruct.CountdownField);
        if (countdown is not null)
            await scheduler.CancelAsync(connection, transaction, SovHubSelfDestruct.JobKind, SovHubSelfDestruct.JobKey(countdown), token);
        system["corporationID"] = newOwnerId;
        SetOwner(structure);
        foreach (var row in claimRows)
            row["corporationID"] = newOwnerId;

        var rows = new List<RowUpsert> { new(systemRowKey, system.ToJsonString()) };
        if (hub is not null)
        {
            SetOwner(hub);
            rows.Add(new(hubRowKey, hub.ToJsonString()));
        }
        mailStoreOwner.AssertHealthy();
        await mailStore.ApplyChangesAsync(connection, transaction, table, rows, null, mailStoreOwner.Fence, token);
        await events.PublishInTransactionAsync(connection, transaction, HubTransferredTopic,
            new HubTransferred(systemId, itemId, oldOwnerId, newOwnerId, alliance, clearSelfDestruct), hubKey, token);
        await transaction.CommitAsync(CancellationToken.None);
        if (hub is not null)
            mailCache.RememberCommittedGroupRows(table, [(systems, systemKey, system), (hubs, hubKey, hub)]);
        else
            mailCache.RememberCommittedGroupRow(table, systems, systemKey, system);
        events.Wake();

        async Task<JsonObject?> LockRowAsync(string rowKey) =>
            await mailStore.ReadRowAsync(connection, transaction, table, rowKey, token, forUpdate: true) is { } json
                ? JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("The sovereignty row is not an object.")
                : null;

        bool MatchesCurrentOwner(JsonObject row) =>
            Matches(row, "corporationID", oldOwnerId) && Matches(row, "ownerCorpID", oldOwnerId) &&
            Matches(row, "ownerCorporationID", oldOwnerId) && Matches(row, "ownerID", oldOwnerId) &&
            Matches(row, "allianceID", alliance) && Matches(row, "solarSystemID", systemId) &&
            !IsSet(row["destroyed"]);

        void SetOwner(JsonObject row)
        {
            row["corporationID"] = newOwnerId;
            foreach (var field in new[] { "ownerID", "ownerCorpID", "ownerCorporationID" })
                if (row.ContainsKey(field))
                    row[field] = newOwnerId;
        }
    }

    private static long ItemIdOf(JsonObject row) => ReadId(row, "itemID") is > 0 and var itemId
        ? itemId : ReadId(row, "structureID");

    private static bool Matches(JsonObject row, string field, long expected) =>
        ReadId(row, field) is var value && (value == 0 || value == expected);

    private static long ReadId(JsonObject? row, string field) =>
        long.TryParse(row?[field]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0;

    private static bool IsSet(JsonNode? value) => value?.ToString() is not (null or "false" or "False" or "0");

    private static async Task PublishOwnerAsync(ISimulation simulation, long id, SimSlimTuple ownership,
        CancellationToken token = default)
    {
        if (!await simulation.TrySetSlimFieldAsync(id, "ownerID", ownership, token))
            throw new InvalidOperationException($"The structure ownership update could not be sent to the simulation for {id}.");
    }
}
