using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Host.Persistence.Structures;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private string structureSchema = "";
    private Eve.Structures.StructureStore structureStore = default!;
    private Eve.Host.Persistence.Structures.GoneStructureGoods goneStructureGoods = default!;
    private Eve.Structures.StructurePilotStore structurePilots = default!;
    private StructureControlReadModel structureControlReadModel = default!;
    private StructureServiceModuleAuthority structureServiceModuleAuthority = default!;
    private readonly ConnectedSessions connected;
    private StructureControlBackend? structureControl;
    private StructureDeliveryBackend structureDelivery = default!;
    private Eve.Structures.StructureTimers structureTimers = default!;
    private Eve.Structures.StructureFuel structureFuel = default!;
    private StructureCompressionAuthority structureCompression = default!;
    private StructureDeploymentAuthority structureDeployment = default!;
    private StructureAnchorAuthority structureAnchor = default!;
    private Eve.Services.Space.SpaceStructures? spaceStructures;
    private Eve.Structures.MoonExtractionStore moonExtractionStore = default!;
    private Eve.Structures.MoonExtractions moonExtractions = default!;
    private StructureGmAuthority structureGm = default!;
    private StructureMoonAuthority structureMoon = default!;

    /// <summary>The structures as the directory and profile readers see them: the legacy shape of the structures schema.</summary>
    Task<JsonObject> ReadStructuresAsync(CancellationToken token) =>
        (structureStore ?? throw new InvalidOperationException("the structures are read before the structure store is open")).ReadLegacyTableAsync(token);

    private Task SetStructureDescriptionAsync(long structureId, string description, CancellationToken token) =>
        WithStructureConnectionAsync((connection, transaction) =>
            structureStore.SetDescriptionAsync(connection, transaction, structureId, description, token), token);

    private async Task<IReadOnlyDictionary<long, PersistenceStructureDirectoryReadModel.StructureFuelStatus>> ReadStructureFuelStatusAsync(
        IReadOnlyDictionary<long, int> structures, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var stock = await items.QuantitiesInHoldsAsync(connection, transaction, structures.Keys.ToArray(), ItemFlags.StructureFuel, token);
        await dogma.EnsureTypesAsync(stock.Select(entry => entry.TypeId).Distinct(), token);
        var blocks = stock.Where(entry => dogma.Type(entry.TypeId)?.GroupId == InventoryStructureFuelBay.FuelBlockGroup)
            .GroupBy(entry => entry.LocationId).ToDictionary(group => group.Key, group => group.Sum(entry => entry.Quantity));
        var ozone = stock.Where(entry => entry.TypeId == StructureJumpBridgeTravel.LiquidOzoneTypeId)
            .ToDictionary(entry => entry.LocationId, entry => entry.Quantity);
        var expiries = await structureFuel.EstimateExpiriesAsync(connection, transaction, structures, blocks, token);
        await transaction.CommitAsync(token);

        return structures.ToDictionary(pair => pair.Key, pair => new PersistenceStructureDirectoryReadModel.StructureFuelStatus(
            expiries.TryGetValue(pair.Key, out var expires) ? expires : null,
            pair.Value == Eve.Structures.StructureStore.AnsiblexJumpBridgeTypeId ? ozone.GetValueOrDefault(pair.Key) : null));
    }

    private Task SetStructureProfileAsync(IReadOnlyCollection<long> structureIds, long profileId, CancellationToken token) =>
        WithStructureConnectionAsync((connection, transaction) =>
            structureStore.SetProfileAsync(connection, transaction, structureIds, profileId, token), token);

    private async Task WithStructureConnectionAsync(Func<NpgsqlConnection, NpgsqlTransaction?, Task> work, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await work(connection, null);
    }

    /// <summary>E-03: the cyno jammer state of a system for <c>GetCynoJammerState</c>: null without a jammer, 0 once it runs, else the FILETIME its warm-up ends at.</summary>
    private async ValueTask<long?> CynoJammerOnlineSimTimeAsync(long solarSystemId, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        return await JammerStateAsync(connection, null, solarSystemId, token);
    }

    /// <summary>

    /// getCynoJammerActivationTimeMs, which asks isCynoSuppressionUpgradeOnline).
    /// </summary>
    private async Task<long?> JammerStateAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long solarSystemId, CancellationToken token)
    {
        var since = await structureStore.OnlineSinceAsync(connection, transaction, (int)solarSystemId, Eve.Structures.StructureServiceIds.CynoJammer, token);
        if (since is null || !await sovereigntyReadModel.IsCynoSuppressionOnlineAsync(solarSystemId, token))
            return null;
        return Eve.Structures.StructureJammer.StateAt(since, now());
    }

    /// <summary>Whether standard cynosural fields are refused in the system (its jammer runs: the state is 0).</summary>
    private async ValueTask<bool> CynoJammedAsync(long solarSystemId, CancellationToken token) => await CynoJammerOnlineSimTimeAsync(solarSystemId, token) == 0;

    /// <summary>The structure a cyno beacon jump names, as the beacon travel checks it: its type, its system and its Cyno Beacon service (null when it is gone).</summary>
    private async ValueTask<Eve.Services.Space.StructureBeaconInfo?> StructureBeaconAsync(long structureId, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        if (await structureStore.GetAsync(connection, null, structureId, false, token) is not { } record || record.Snapshot.DestroyedMs > 0)
            return null;
        var services = await structureStore.ServicesAsync(connection, null, structureId, token);
        return new Eve.Services.Space.StructureBeaconInfo(record.TypeId, record.SolarSystemId,
            services.GetValueOrDefault(Eve.Structures.StructureServiceIds.CynoBeacon) == Eve.Structures.ServiceState.Online);
    }

    /// <summary>

    /// (the rule of <c>StructureDirectoryService.CanDock</c>, on the access the directory reads for the character's corporation and alliance).
    /// </summary>
    private async Task<bool> StructureDockingAllowedAsync(long characterId, long structureId, CancellationToken token)
    {
        var affiliation = await AffiliationOfAsync(characterId, token);
        var corporationId = affiliation.Corporation ?? 0;
        var allianceId = affiliation.Alliance ?? 0;
        await using (var connection = await source.OpenConnectionAsync(token))
        {
            if (await structureStore.GetAsync(connection, null, structureId, false, token) is not { } record
                || record.Snapshot.DestroyedMs > 0 || record.Snapshot.UnanchorEndsMs > 0)
                return false;
            var services = await structureStore.ServicesAsync(connection, null, structureId, token);
            if (services.TryGetValue(Eve.Structures.StructureServiceIds.Docking, out var docking))
            {
                if (docking != Eve.Structures.ServiceState.Online)
                    return false;
            }
            else
            {
                // Player-anchored Upwell hulls have built-in docking even before their deed is installed.
                await dogma.EnsureTypesAsync([record.TypeId], token);
                if (!structureDirectoryReadModel.HasBuiltInDocking(record.TypeId, record.Snapshot.UnanchorEndsMs))
                    return false;
            }
        }
        var snapshots = await structureDirectoryReadModel.GetDockingAccessSnapshotsAsync(characterId, corporationId, allianceId, [structureId], token);
        return snapshots.FirstOrDefault(snapshot => snapshot.StructureId == structureId) is { } access
            && Eve.Services.Core.StructureDirectoryService.CanDock(access, structureId, characterId, corporationId, allianceId);
    }

    private async Task<(IReadOnlySet<long> Allowed, bool Stale)> StructureDockingAllowedManyAsync(long characterId, IReadOnlyDictionary<long, long> expectedVersions, CancellationToken token)
    {
        if (expectedVersions.Count == 0) return (new HashSet<long>(), false);
        var affiliation = await AffiliationOfAsync(characterId, token);
        var corporationId = affiliation.Corporation ?? 0;
        var allianceId = affiliation.Alliance ?? 0;
        var (rows, versions) = await structureStore.ReadLegacyByIdsWithVersionsAsync(expectedVersions.Keys.ToArray(), token);
        if (expectedVersions.Any(pair => !versions.TryGetValue(pair.Key, out var version) || version != pair.Value))
            return (new HashSet<long>(), true);
        var online = new HashSet<long>();
        foreach (var id in expectedVersions.Keys)
        {
            if (rows[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not System.Text.Json.Nodes.JsonObject row)
                continue;
            if (TetherAuthority.DockingServiceOnline(row, structureDirectoryReadModel.HasBuiltInDocking))
                online.Add(id);
        }
        if (online.Count == 0) return (online, false);
        var snapshots = await structureDirectoryReadModel.GetDockingAccessSnapshotsForRowsAsync(
            characterId, corporationId, allianceId, online.ToArray(), rows, token);
        return (snapshots.Where(snapshot => online.Contains(snapshot.StructureId)
                && Eve.Services.Core.StructureDirectoryService.CanDock(snapshot, snapshot.StructureId, characterId, corporationId, allianceId))
            .Select(snapshot => snapshot.StructureId).ToHashSet(), false);
    }

    private StructureControlBackend RequireStructureControl() => structureControl
        ?? throw new InvalidOperationException("The structure control provider is missing.");

    private async ValueTask<long?> ReadStructurePilotAsync(long structureId, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        return (await structurePilots.GetByStructureAsync(connection, null, structureId, token))?.CharacterId;
    }

    private async ValueTask DeliverStructureItemsAsync(ServiceCall call, long structureId, long recipientId, IReadOnlyList<long> itemIds)
    {
        await mailSendWriter.MutationGate.WaitAsync(call.Cancellation);
        try
        {
            await mailCache.FlushTableAsync("notifications", call.Cancellation);
            await structureDelivery.DeliverAsync(call, structureId, recipientId, itemIds);
        }
        finally { mailSendWriter.MutationGate.Release(); }
    }

    private async ValueTask<StructureDeliveryBackend.DeliveryInboxCommit> PersistStructureDeliveryInboxAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        StructureDeliveryBackend.DeliveryInboxNotification notification, CancellationToken token)
    {
        var recipientKey = notification.RecipientCharacterID.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var rowKey = RowCodec.Explode("notifications", new JsonObject
        {
            ["boxes"] = new JsonObject { [recipientKey] = new JsonObject() }
        }).Keys.Single(key => key != "boxes");
        var saved = await mailStore.ReadRowAsync(connection, transaction, "notifications", rowKey, token);
        var box = saved is null ? new JsonObject() : JsonNode.Parse(saved)!.AsObject();
        var rows = box["byID"] as JsonObject;
        if (rows is null) box["byID"] = rows = new JsonObject();
        var notificationId = await mailStore.NextNotificationIdAsync(connection, transaction, token);
        rows[notificationId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = notification.ToRecord(notificationId);
        await mailStore.ApplyChangesAsync(connection, transaction, "notifications",
            [new RowUpsert(rowKey, box.ToJsonString())], [], mailStoreOwner.Fence, token);
        return new StructureDeliveryBackend.DeliveryInboxCommit(notificationId, args =>
        {
            var updated = mailCache.Write("notifications", $"/boxes/{recipientKey}", box);
            if (!updated.Success) throw new InvalidOperationException("The committed structure delivery inbox could not update its cache.");
            characterSessions.Of(notification.RecipientCharacterID)?.SendNotification("OnNotificationReceived", "clientID", args);
            return ValueTask.CompletedTask;
        });
    }

    private async ValueTask<double?> CargoDepositSurfaceDistanceAsync(ServiceCall call, long shipId, long structureId, CancellationToken token)
    {
        if (spaceSessions is null || sim is null || !spaceSessions.IsInSpace(call.Session) ||
            spaceSessions.IsStructureObserver(call.Session) || spaceSessions.IsWarping(call.Session) ||
            spaceSessions.ShipIdOf(call.Session) != shipId || call.Session.CharacterId is not { } characterId)
            return null;
        var state = await crimewatchRuntime.StateOfAsync(characterId, token);
        var nowMs = now();
        if (state.HasWeaponsTimer(nowMs) || state.IsCriminal(nowMs)) return null;
        var reply = await sim.CommandAsync((ulong)call.Session.SessionId, SimCommands.Measure, [structureId, shipId], token);
        return reply.Accepted ? reply.Distance : null;
    }
    /// <summary>The ship's place in its system as the simulation has it (null without a simulation: the anchor is then refused as not in space).</summary>
    private Task<Eve.Services.Space.WarpCoordinates?> ShipPositionForAnchorAsync(ClientSession session, long shipId, CancellationToken token) =>
        spaceSessions is null ? Task.FromResult<Eve.Services.Space.WarpCoordinates?>(null) : spaceSessions.PositionOfAsync(session, shipId, token);

    /// <summary>The corporation's creation time (Unix milliseconds) for the seven-day anchoring rule; null when the corporation is not in the store.</summary>
    private async Task<long?> CorporationCreatedMsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long corporationId, CancellationToken token) =>
        await Sql.ScalarAsync(connection, transaction, $"SELECT created_ms FROM {corporationSchema}.corporations WHERE id = $1", token, corporationId) is long created ? created : null;

    private async Task StructureRecords()
    {

        structureSchema = Env("EVE_STRUCTURES_SCHEMA", Eve.Structures.StructureStore.DefaultSchema);
        await Eve.Structures.StructureStore.MigrateAsync(source, structureSchema);
        structureStore = new Eve.Structures.StructureStore(source, structureSchema);
        structurePilots = new Eve.Structures.StructurePilotStore(structureStore);
        var legacy = await ReadGameStoreRawAsync("structures", CancellationToken.None);
        var legacyMoon = await ReadGameStoreRawAsync("moonExtractions", CancellationToken.None);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var copied = await structureStore.ImportAsync(connection, transaction, legacy, now());
        await structurePilots.ClearOnRestartAsync(connection, transaction);
        // ST-6a: the moon extractions and resource profiles move over in the same transaction (the same importer pattern)
        moonExtractionStore = new Eve.Structures.MoonExtractionStore(source, structureSchema);
        var moonCopied = await moonExtractionStore.ImportAsync(connection, transaction, legacyMoon);
        await transaction.CommitAsync();
        if (copied.Count > 0)
            Console.Error.WriteLine($"eve-host: {copied.Count} structure(s) copied from the game store into the {structureSchema} schema");
        if (moonCopied > 0)
            Console.Error.WriteLine($"eve-host: {moonCopied} moon extraction row(s) copied from the game store into the {structureSchema} schema");
    }

    private async Task Structures()
    {

        structureControlReadModel = new StructureControlReadModel(source, structureStore, structurePilots, items, modules, dogma,
            (characterId, structureId, setting, token) => structureDirectoryReadModel.CharacterHasSettingAsync(characterId, structureId, setting, token),
            solarSystems);
        SetupStructureModules();
        var rules = await StructureRulesSource.LoadAsync(sde);
        var refineryTypeIds = await PersistenceMarketStructureDirectory.ReadRefineryTypeIdsAsync(sde);
        var unanchorDrop = CreateStructureUnanchorDropAuthority();
        var destructionLoot = CreateStructureDestructionLootAuthority();
        var structureModuleStates = new PgStructureServiceModuleStates(modules);
        structureTimers = new Eve.Structures.StructureTimers(structureStore, foundations.Scheduler, foundations.Events, rules,
            completeUnanchor: unanchorDrop.CompleteAsync, completeDestruction: destructionLoot.CompleteAsync,
            moduleStates: structureModuleStates)
        {
            IsActiveWarHeadquartersAsync = async (connection, transaction, structureId, at, token) =>
                (await foundations.Relations.WarsForHeadquartersAsync([structureId], connection, transaction, token))
                    .Any(war => Eve.Relations.WarRelationTimes.IsHostile(war, at)),
        };
        var installedClones = new PgJumpCloneStore(source, characterSchema);
        var homeStations = CreateHomeStationResolver();
        goneStructureGoods = new Eve.Host.Persistence.Structures.GoneStructureGoods(source, structureStore, items, characters, corporations,
            () => structureAssetSafetyReadModel, () => industryReady, character => homeStations.ResolveNpcFallback(character)?.Id,
            foundations.Events, raffles, () => foundations.Scheduler.Now,
            message => Console.Error.WriteLine($"eve-host: gone structures: {message}"));
        foundations.Events.Subscribe("structure.home_moved_notify", [GoneStructureGoods.HomeMovedTopic], (context, _) =>
        {
            var move = context.Event.Payload<GoneStructureGoods.HomeMoved>()
                ?? throw new InvalidOperationException("Missing structure home relocation.");
            context.AfterCommit(_ =>
            {
                foreach (var character in move.CharacterIds)
                    characterSessions.Of(character)?.SendNotification("OnHomeStationMovedFromStructure", "charid");
                return Task.CompletedTask;
            });
            return Task.CompletedTask;
        }, startAt: Eve.Events.StartAt.Beginning);
        storeRuntime.ResolveGiftLocationAsync = async (connection, transaction, recipient, proposed, token) =>
        {
            foreach (var id in new[] { proposed, recipient.HomeStationId }.Distinct())
            {
                if (stations.Get(id) is not null)
                    return id;
                if (id > 0 && await structureStore.GetAsync(connection, transaction, id, true, token) is { Snapshot.DestroyedMs: 0 } record &&
                    record.Snapshot.State != Eve.Structures.StructureState.Unanchored)
                    return id;
            }
            return homeStations.ResolveNpcFallback(recipient)?.Id ?? 0;
        };
        async Task EvacuateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Eve.Structures.StructureRecord record, CancellationToken token)
        {
            var system = solarSystems.Get(record.SolarSystemId)
                ?? throw new InvalidOperationException($"Missing SDE system {record.SolarSystemId}.");
            await dogma.EnsureTypesAsync([record.TypeId], token);
            var type = dogma.Type(record.TypeId) ?? throw new InvalidOperationException($"Missing SDE type {record.TypeId}.");
            await ships.EvacuateStructureAsync(connection, transaction, record.Snapshot.StructureId,
                (system.Id, system.ConstellationId, system.RegionId), record.X, record.Y, record.Z, record.Yaw,
                Math.Max(1d, type.Attributes.GetValueOrDefault(162)), spaceItemStore, token);
        }

        structureTimers.ReleaseHeldItemsAsync = async (connection, transaction, record, token) =>
        {
            await EvacuateAsync(connection, transaction, record, token);
            await goneStructureGoods.ReleaseHeldAsync(connection, transaction, record.Snapshot.StructureId, token);
        };
        ships.LockDockingStructureAsync = async (connection, transaction, structureId, token) =>
            await structureStore.GetAsync(connection, transaction, structureId, true, token) is not null;
        ships.SettleRemovedDockAsync = async (connection, transaction, structureId, token) =>
        {
            if (await structureStore.GetAsync(connection, transaction, structureId, false, token)
                is { Snapshot.DestroyedMs: > 0 } gone)
                await EvacuateAsync(connection, transaction, gone, token);
        };
        await using (var connection = await source.OpenConnectionAsync())
        {
            var records = await structureStore.ListAsync(connection, null, includeGone: true);
            foreach (var record in records.Where(record => record.Snapshot.DestroyedMs > 0))
            {
                await using var transaction = await connection.BeginTransactionAsync();
                if (await structureStore.GetAsync(connection, transaction, record.Snapshot.StructureId, true)
                    is { Snapshot.DestroyedMs: > 0 } gone)
                    await EvacuateAsync(connection, transaction, gone, CancellationToken.None);
                await transaction.CommitAsync();
            }
        }
        marketTrading.ReturnFromGoneStructure = (connection, transaction, location, ownerId, token) =>
            goneStructureGoods.ReturnAsync(connection, transaction, location.StationId, ownerId, token);
        foundations.Events.Subscribe("market.structure_gone", [Eve.Structures.StructureTimers.StateChangedTopic], async (context, token) =>
        {
            var change = context.Event.Payload<Eve.Structures.StructureStateChanged>()!;
            if (change.Removal is "destroyed" or "unanchored")
                await marketTrading.CloseAtGoneStructureAsync(context.Connection, context.Transaction, change.StructureId, token);
        });
        structureTimers.RemoveDependentsAsync = async (connection, transaction, record, token) =>
        {
            var structureId = record.Snapshot.StructureId;
            if (moonExtractions is not null)
                await moonExtractions.EndForRemovedStructureAsync(connection, transaction, structureId, token);
            var removed = await installedClones.DestroyAtStructureAsync(connection, transaction, structureId, token);
            var destroyerId = record.OwnerCorporationId > 0 ? record.OwnerCorporationId : structureId;
            foreach (var clone in removed)
                await PublishCloneLossAsync(connection, transaction,
                    new CloneLoss(clone.OwnerId, destroyerId, clone.CloneId, clone.ImplantTypeIds, structureId), token);
        };
        structureTimers.Register();

        if (sim is not null && spaceSessions is not null)
        {
            spaceStructures = new Eve.Services.Space.SpaceStructures(sim, spaceSessions, source, structureStore, structureTimers, dogma,
                message => Console.Error.WriteLine($"eve-host: space structures: {message}"), items, moonExtractionStore);
            spaceStructures.Subscribe(foundations.Events);
            spaceSessions.PlaceStructuresAsync = RestoreStructuresAndCynoBeaconsAsync;


            spaceSessions.IsSovereigntyHubAsync = async (systemId, targetId, token) =>
                Eve.Services.Space.SpaceSovHubs.HubOf(await sovereigntyReadModel.ReadSnapshotAsync(token), systemId) is { } hub && hub.HubId == targetId

                || (entosisCaptureService is not null && await entosisCaptureService.IsCommandNodeAsync(targetId, systemId, token));

            if (spaceContainers is not null)
            {
                await Eve.Services.Space.Entosis.EntosisCaptureService.MigrateAsync(source);
                var entosisCaptures = new Eve.Services.Space.Entosis.EntosisCaptureService(
                    source, foundations.Scheduler, () => foundations.Scheduler.Now, EntosisHubReadingAsync, EntosisHandoverAsync,
                    log: message => Console.Error.WriteLine($"eve-host: entosis: {message}"), events: foundations.Events,
                    constellationSystems: EntosisConstellationSystemsAsync, constellationOf: EntosisConstellationOfAsync,
                    destroyHub: EntosisHubDestroyedAsync);
                entosisCaptures.Register();
                spaceContainers.EntosisCaptures = entosisCaptures;
                entosisCaptureService = entosisCaptures;
            }
            spaceSovHubs = new Eve.Services.Space.SpaceSovHubs(sim, spaceSessions, dogma,
                async (systemId, token) =>
                {
                    var hub = Eve.Services.Space.SpaceSovHubs.HubOf(await sovereigntyReadModel.ReadSnapshotAsync(token), systemId);
                    if (hub is null)
                        return null;
                    var system = mailCache.Read("sovereignty",
                        $"/systems/{systemId.ToString(System.Globalization.CultureInfo.InvariantCulture)}").Data as System.Text.Json.Nodes.JsonObject;
                    return hub with { SelfDestructAtMs = SovHubSelfDestruct.DeadlineOf(system, hub.HubId) };
                },
                message => Console.Error.WriteLine($"eve-host: space sovereignty hubs: {message}"), sovereigntyWriteGate);

            spaceSovHubs.LiveCommandNodesOf = async (systemId, token) =>
                entosisCaptureService is null ? [] : (await entosisCaptureService.LiveNodesAsync(systemId, token)).Select(node => node.NodeId).ToList();
            foundations.Events.Subscribe("eve.host.space.claim-loss",
                [WarSovereigntyEvents.Topic, SovHubSelfDestruct.ChangedTopic], (context, _) =>
                {
                    if (context.Event.Topic == WarSovereigntyEvents.Topic)
                    {
                        var owners = context.Event.Payload<WarSovereigntyEvents.OwnersChanged>()!;
                        if (owners.LostClaims is { Length: > 0 } losses)
                            context.AfterCommit(token => PublishClaimLossesAsync(losses, token));
                    }
                    else if (context.Event.Payload<SovHubSelfDestruct.Change>() is { NotificationType: SovHubSelfDestruct.Finished } change)
                    {
                        var timer = change.Timer;
                        context.AfterCommit(token => PublishClaimLossesAsync(
                            [new WarSovereigntyEvents.ClaimLost(timer.SystemId, timer.CorporationId, timer.AllianceId)], token));
                    }
                    return Task.CompletedTask;
                });
            foundations.Events.Subscribe("eve.host.space.command-nodes",
                [
                    Eve.Services.Space.Entosis.EntosisCaptureService.NodeSpawnedTopic,
                    Eve.Services.Space.Entosis.EntosisCaptureService.NodeCapturedTopic,
                    Eve.Services.Space.Entosis.EntosisCaptureService.StageEndedTopic,
                    Eve.Services.Space.Entosis.EntosisCaptureService.HubDestroyedTopic,
                ],
                async (context, cancellation) =>
                {
                    if (context.Event.Topic == Eve.Services.Space.Entosis.EntosisCaptureService.NodeSpawnedTopic)
                    {
                        var spawned = context.Event.Payload<Eve.Services.Space.Entosis.CommandNodeSpawned>()!;
                        await spaceSovHubs.PlaceCommandNodeAsync(spawned.NodeId, spawned.SolarSystemId, cancellation);
                    }
                    else if (context.Event.Topic == Eve.Services.Space.Entosis.EntosisCaptureService.NodeCapturedTopic)
                    {
                        spaceSovHubs.RemoveCommandNode(context.Event.Payload<Eve.Services.Space.Entosis.CommandNodeCaptured>()!.NodeId);
                    }
                    else if (context.Event.Topic == Eve.Services.Space.Entosis.EntosisCaptureService.HubDestroyedTopic)
                    {
                        spaceSovHubs.RemoveHub(context.Event.Payload<Eve.Services.Space.Entosis.HubDestroyed>()!.HubId);
                    }
                    else
                    {
                        foreach (var nodeId in context.Event.Payload<Eve.Services.Space.Entosis.CommandStageEnded>()!.RemovedNodeIds)
                        {
                            spaceSovHubs.RemoveCommandNode(nodeId);
                        }
                    }
                });
        }

        var serviceFuelRules = await ServiceFuelRulesSource.LoadAsync(dogma, sde);
        structureFuel = new Eve.Structures.StructureFuel(
            structureStore,
            foundations.Scheduler,
            structureTimers,
            serviceFuelRules,
            new InventoryStructureFuelBay(items, dogma, foundations.Events),
            structureModuleStates, SettleAutoMoonCyclesAsync);
        structureFuel.Register();
        structureServiceModuleAuthority = new StructureServiceModuleAuthority(
            source, structureStore, structurePilots, structureControlReadModel, items, modules, dogma, structureFuel, ships);
        SetupStructureCynoBeaconRuntime();

        new Eve.Host.Persistence.Structures.StructureCynoJammerNotifications(JammerStateAsync, characterSessions,
            async (connection, transaction, systemId, token) =>
                await structureStore.OnlineSinceAsync(connection, transaction, checked((int)systemId),
                    Eve.Structures.StructureServiceIds.CynoJammer, token) is { } since
                    ? Eve.Structures.StructureJammer.StateAt(since, now()) : null).Subscribe(foundations.Events);
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var scheduled = await structureTimers.EnsureScheduledAsync(connection, transaction);
            var fuelScheduled = await structureFuel.EnsureScheduledAsync(connection, transaction);
            await transaction.CommitAsync();
            if (fuelScheduled > 0)
                Console.Error.WriteLine($"eve-host: {fuelScheduled} structure fuel deadline(s) scheduled");
            if (scheduled > 0)
                Console.Error.WriteLine($"eve-host: {scheduled} structure deadline(s) scheduled");
        }
        structureDirectoryReadModel = new PersistenceStructureDirectoryReadModel(
            ReadGameStoreTableAsync, AffiliationOfAsync, sde, SetStructureDescriptionAsync, CynoJammedAsync,
            async (characterId, corporationId, token) =>
            {
                var corporation = await corporations.GetAsync(corporationId, token);
                var member = await corporations.MemberAsync(characterId, token);
                if (corporation is null || corporation.IsNpc || member?.CorporationId != corporationId)
                    return false;
                var roles = Eve.Corporations.CorporationRoles.Session(
                    corporation, member, null, await corporations.TitlesAsync(corporationId, token));
                return (roles.CorpRole & Eve.Corporations.CorporationRoles.StationManager) != 0;
            },
            async (characterId, corporationId, token) =>
            {
                var corporation = await corporations.GetAsync(corporationId, token);
                var member = await corporations.MemberAsync(characterId, token);
                if (corporation is null || corporation.IsNpc || member?.CorporationId != corporationId)
                    return false;
                var roles = Eve.Corporations.CorporationRoles.Session(
                    corporation, member, null, await corporations.TitlesAsync(corporationId, token));
                return (roles.CorpRole & (Eve.Corporations.CorporationRoles.StationManager |
                    Eve.Corporations.CorporationRoles.BrandManager)) != 0;
            },
            stationCatalog: stations, dockingAccessGroups: accessGroups, readStructureMap: structureStore.ReadMapInSystemAsync,
            readActiveStructures: structureStore.ReadActiveLegacyTableAsync,
            hasStandardHullServices: typeId => StructureCoreInventoryAuthority.RequiredCoreType(dogma.Type(typeId)) is not null,
            readFuelStatus: ReadStructureFuelStatusAsync,
            readWarHeadquarters: async (ownerId, isAlliance, structureId, token) =>
            {
                long[] ownerCorporations = isAlliance
                    ? [.. (await corporations.AllianceMembersAsync(ownerId, token)).Select(member => member.CorporationId)]
                    : [ownerId];
                return await structureStore.ReadWarHeadquartersCandidatesAsync(ownerCorporations, structureId, token);
            },
            readHeadquartersWars: async (structures, token) =>
            {
                var wars = await foundations.Relations.WarsForHeadquartersAsync(structures, cancellationToken: token);
                var currentTime = now();
                return wars.Select(war =>
                {
                    var attrs = war.Attrs<System.Text.Json.JsonElement>();
                    var headquarters = Eve.Relations.WarRelationTimes.ReadLong(attrs, "warHQID") ??
                        Eve.Relations.WarRelationTimes.ReadLong(attrs, "warHQ");
                    var finish = Eve.Relations.WarRelationTimes.ReadUnixMs(attrs, "timeFinished");
                    return (headquarters, finish, war);
                }).Where(entry => entry.headquarters.HasValue && !(entry.finish <= currentTime || entry.war.UntilMs <= currentTime))
                    .ToLookup(entry => entry.headquarters!.Value, entry => entry.war.Id);
            },
            readStructuresInSystem: structureStore.ReadLegacyInSystemAsync,
            readStructuresByIds: structureStore.ReadLegacyByIdsAsync);
        marketTrading.StructureDirectory = new PersistenceMarketStructureDirectory(
            structureStore,structureDirectoryReadModel,marketTopology,rules,refineryTypeIds);
        if (spaceSessions is not null)
        {
            spaceSessions.StructureExistsAsync = structureDirectoryReadModel.IsDeployedAsync;
            spaceSessions.StructureSystemAsync = structureDirectoryReadModel.DeployedSystemAsync;
        }
        if (spaceSessions is not null)
            spaceSessions.StructureDockingAllowedAsync = StructureDockingAllowedAsync;
        if (spaceSessions is not null)
        {
            var tether = new TetherAuthority(source, structureStore, dogma, structureDirectoryReadModel,
                StructureDockingAllowedAsync, spaceSessions.ShipTypeIdOf, ReadGameStoreTableAsync,
                async (corporationId, token) => Eve.Services.Corporations.CorporationWire.FactionId(await corporations.GetAsync(corporationId, token)),
                ships, items, modules, mailCache, spaceSessions.CanRepairTetheredShip,
                dockingAllowedMany: StructureDockingAllowedManyAsync);
            spaceSessions.ReadTetherCandidatesAsync = tether.ReadTetherCandidatesAsync;
            spaceSessions.ReadTetherGeometryAsync = tether.ReadTetherGeometryAsync;
            spaceSessions.RepairTetheredItemsAsync = tether.RepairTetheredItemsAsync;
            spaceSessions.ReadTetherBlockUntilAsync = tether.ReadTetherBlockUntilAsync;
            spaceSessions.WriteTetherBlockUntilAsync = tether.WriteTetherBlockUntilAsync;
            foundations.Events.Subscribe("structure.tether_policy", [Eve.Structures.StructureTimers.StateChangedTopic, Eve.Structures.StructureTimers.ServiceChangedTopic],
                (_, token) => spaceSessions.RefreshTetherPoliciesAsync(token));
        }
        // E-03: a cynosural field is refused in a system its jammer runs in (the state is 0 once the warm-up has passed)
        if (spaceSessions is not null)
            spaceSessions.CynoJammedAsync = CynoJammedAsync;
        structureProfilesRpcBackend = new Eve.Host.PersistenceStructureProfilesRpcBackend(
            ReadGameStoreTableAsync, mailCache, characterSessions, SetStructureProfileAsync, structureStore.ActiveSystemsForProfileAsync);
        Eve.Host.StructureNotifications.Subscribe(foundations.Events, structureStore, characterSessions,
            structureProfilesRpcBackend.GetMyHangarViewStateAsync, characters);
        // the corporation office source reads its rental and the corporation hangar access when a pilot compresses (the office store is set later in the start-up)
        structureCompression = new StructureCompressionAuthority(source, structureStore, items, dogma, sde, skills,
            Eve.Host.HostInventoryServiceFactory.HangarAccessOf(corporations),
            async (connection, transaction, corporationId, stationId, token) =>
                await corporationOfficeStore.GetAsync(connection, transaction, corporationId, stationId, false, token) is not null,
            characterSessions,
            serviceFuelRules.ModuleTypeOf(Eve.Structures.StructureServiceIds.Reprocessing)
                ?? throw new InvalidOperationException("the pinned SDE has no reprocessing service module"));

        structureDeployment = new StructureDeploymentAuthority(source, structureStore, structureTimers, foundations.Scheduler, foundations.Events);

        var moonProfiles = await MoonResourceProfiles.LoadAsync(sde, moonExtractionStore, rules, refineryTypeIds, dogma);
        if (spaceSessions?.Probes is { } probes)
            probes.MoonResources = moonProfiles.Survey;
        structureAnchor = new StructureAnchorAuthority(source, structureStore, structureTimers, rules, foundations.Scheduler, foundations.Events, items, dogma,
            CorporationCreatedMsAsync, ShipPositionForAnchorAsync, session => spaceSessions is not null && spaceSessions.IsWarping(session),
            async structureId => { if (spaceStructures is not null) await spaceStructures.PlaceAsync(structureId); },
            profiles: structureProfilesRpcBackend.GetProfilesAsync,
            sov: ReadStructureAnchorSovereigntyAsync,
            anchorWithDuration: (connection, transaction, structure, anchoringMs, ct) =>
                structureTimers.AnchorAsync(connection, transaction, structure with { AnchoringMs = anchoringMs }, ct),
            solarSystemOf: session => spaceSessions?.SolarSystemOf(session),
            shipIdOf: session => spaceSessions?.ShipIdOf(session),
            readDeploymentBalls: async (systemId, ct) =>
            {
                if (sim is null)
                    throw new SimUnavailableException("the space simulation is unavailable for deployment placement");
                var response = await sim.GetDeploymentBallsAsync(
                    new SimGetDeploymentBalls(SimClient.NextRequestId(), SimSceneKey.SolarSystem(systemId)), ct);
                if (response.Error is { } error)
                    throw new InvalidOperationException($"the simulation could not read deployment balls for system {systemId}: {error}");
                return response.Balls;
            },
            moonProfiles: moonProfiles, systems: solarSystems);
        // ST-6a: the moon drill starts a chunk (StartNewExtraction); the fracture and the cancel follow in (d)
        var moonRules = await MoonRulesSource.LoadAsync(sde);
        var moonRigRules = new MoonRigReadModel(items, dogma, moonRules, structureStore);
        await Eve.Calendar.CalendarStore.MigrateAsync(source, CancellationToken.None);
        calendarStore = new Eve.Calendar.CalendarStore(source);
        await calendarStore.EnsureMonthlyGlobalEventsAsync();
        var moonCalendar = new MoonExtractionCalendar(calendarStore, foundations.Events, now);
        moonCalendar.Subscribe(characterSessions);
        moonExtractions = new Eve.Structures.MoonExtractions(structureStore, moonExtractionStore, foundations.Scheduler, foundations.Events, moonRules,
            moonRigRules.ReadAsync)
        {
            SyncCalendarAsync = moonCalendar.SyncAsync,
        };
        moonExtractions.Register();
        moonExtractions.Subscribe();
        structureGm = new StructureGmAuthority(source, structureStore, structureTimers, moonExtractions, foundations.Scheduler, foundations.Events);
        MoonExtractionGmNotifications.Subscribe(foundations.Events, characterSessions);
        if (sim is not null && spaceSessions is not null && spaceStructures is not null)
        {
            var spaceMoonChunks = new Eve.Services.Space.SpaceMoonChunks(
                sim, spaceSessions, source, structureStore, moonExtractionStore, items, new PgSpaceItemStore(source, spaceSchema), dogma, now,
                spaceStructures, message => Console.Error.WriteLine($"eve-host: moon chunks: {message}"));
            spaceMoonChunks.Subscribe(foundations.Events);
        }
        if (spaceContainers is not null)
        {
            new SpaceMoonFields(moonExtractionStore, structureStore, items, new PgSpaceItemStore(source, spaceSchema),
                dogma, moonRules, spaceContainers).Subscribe(foundations.Events);
            spaceContainers.SubscribeUnanchorDrops(foundations.Events);
        }
        StructureNotifications.SubscribeMoonExtractionEnded(foundations.Events, characterSessions);
        structureMoon = new StructureMoonAuthority(source, structureStore, items, moonExtractions, moonRules, structurePilots,
            (characterId, structureId, token) => structureDirectoryReadModel.CharacterHasSettingAsync(
                characterId, structureId, StructureControlBackend.DefenseCanControlStructure, token),
            moonProfiles);
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var open = await moonExtractions.EnsureScheduledAsync(connection, transaction);
            await transaction.CommitAsync();
            if (open > 0)
                Console.Error.WriteLine($"eve-host: {open} open moon extraction(s) have their deadlines");
        }
        if (spaceSessions is not null)
        {
            structureControl = new StructureControlBackend(source, structureStore, structurePilots, items, dogma, spaceSessions,
                structureDirectoryReadModel.CharacterHasSettingAsync, connected,
                message => Console.Error.WriteLine($"eve-host: structure control: {message}"), moonProfiles);
            foundations.Events.Subscribe("structure.control_owner", [Eve.Structures.StructureTimers.StateChangedTopic], async (context, token) =>
            {
                await structureControl.ReconcileAsync(token);
                var change = context.Event.Payload<Eve.Structures.StructureStateChanged>()!;
                if (change.Removal is "destroyed" or "unanchored")
                {
                    foreach (var session in characterSessions.InStructure(change.StructureId))
                        await spaceSessions.RestoreEvacuatedPilotAsync(session, change.StructureId, token);
                }
            });
        }
        structureDelivery = new StructureDeliveryBackend(source, items, structureStore, rules, dogma, characters,
            characterSessions, foundations.Events, structureDirectoryReadModel.GetStructureInfoAsync,
            CargoDepositSurfaceDistanceAsync, PersistStructureDeliveryInboxAsync, now, TakeFromCorporationOfficeAsync);
        structureRpcCallbacks = new Eve.Services.Core.StructureRpcCallbacks
        {
            GetStructurePilotAsync = (call, structureId) => structureControl is not null
                ? structureControl.GetStructurePilotAsync(call, structureId)
                : ReadStructurePilotAsync(structureId, call.Cancellation),
            TakeControlAsync = (call, structureId) => RequireStructureControl().TakeControlAsync(call, structureId),
            BoardStructureAsync = (call, structureId) => RequireStructureControl().BoardStructureAsync(call, structureId),
            EjectFromStructureAsync = (call, shipId) => RequireStructureControl().EjectFromStructureAsync(call, shipId),
            ReleaseControlAsync = call => RequireStructureControl().ReleaseControlAsync(call),
            DeliverAsync = DeliverStructureItemsAsync,
            DropOffItemsAsync = structureDelivery.DropOffItemsAsync,
            CompressItemInStructureAsync = async (call, itemId) => await structureCompression.CompressAsync(call, itemId),
            DecompressGasInStructureAsync = async (call, itemId) => await structureCompression.DecompressAsync(call, itemId),
            GetMyGasDecompressionEfficiencyAsync = async call => await structureCompression.EfficiencyAsync(call),
            GetProfilesAsync = structureProfilesRpcBackend.GetProfilesAsync,
            GetProfileSettingsAsync = structureProfilesRpcBackend.GetProfileSettingsAsync,
            GetMyHangarViewStateAsync = (call, structureId) =>
                structureProfilesRpcBackend.GetMyHangarViewStateAsync(structureId, call.Cancellation),
            UndockAsync = (call, structureId, shipId, ignoreContraband) => spaceSessions is null
                ? throw new InvalidOperationException("The structure docking simulation provider is missing.")
                : new ValueTask(spaceSessions.UndockStructureAsync(call.Session, structureId, shipId, call.Cancellation, ignoreContraband)),
            DockAsync = (call, structureId, shipId) => spaceSessions is null
                ? throw new InvalidOperationException("The structure docking simulation provider is missing.")
                : new ValueTask(spaceSessions.DockStructureAsync(call.Session, structureId, shipId, call.Cancellation)),
            CreateProfileAsync = (call, corporationId, name, description) =>
                structureProfilesRpcBackend.CreateProfileAsync(corporationId, name, description, call.Cancellation),
            UpdateProfileAsync = (call, corporationId, profileId, name, description) =>
                structureProfilesRpcBackend.UpdateProfileAsync(corporationId, profileId, name, description, call.Cancellation),
            SaveProfileSettingsAsync = async (call, corporationId, profileId, settings) =>
            {
                var isDefault = await structureProfilesRpcBackend.SaveProfileSettingsAsync(corporationId, profileId, settings, call.Cancellation);
                if (spaceSessions is not null) await spaceSessions.RefreshTetherPoliciesAsync(call.Cancellation);
                if (structureControl is not null && isDefault is { } usesDefault)
                    await structureControl.ReconcileProfileAsync(corporationId, profileId, usesDefault, call.Cancellation);
            },
            SetDefaultProfileAsync = async (call, corporationId, profileId) =>
            {
                await structureProfilesRpcBackend.SetDefaultProfileAsync(corporationId, profileId, call.Cancellation);
                if (spaceSessions is not null) await spaceSessions.RefreshTetherPoliciesAsync(call.Cancellation);
                if (structureControl is not null) await structureControl.ReconcileAsync(call.Cancellation);
            },
            ChangeProfilesAsync = async (call, corporationId, structureIds, profileId) =>
            {
                await structureProfilesRpcBackend.ChangeProfilesAsync(corporationId, structureIds, profileId, call.Cancellation);
                if (spaceSessions is not null) await spaceSessions.RefreshTetherPoliciesAsync(call.Cancellation);
                if (structureControl is not null) await structureControl.ReconcileAsync(call.Cancellation);
            },
            DeleteProfileAsync = async (call, corporationId, profileId) =>
            {
                await structureProfilesRpcBackend.DeleteProfileAsync(corporationId, profileId, call.Cancellation);
                if (spaceSessions is not null) await spaceSessions.RefreshTetherPoliciesAsync(call.Cancellation);
                if (structureControl is not null) await structureControl.ReconcileAsync(call.Cancellation);
            },
            DuplicateProfileAsync = (call, corporationId, profileId) =>
                structureProfilesRpcBackend.DuplicateProfileAsync(corporationId, profileId, call.Cancellation),
            RenameStructureAsync = (call, structureId, name) => new ValueTask(structureDeployment.RenameAsync(call, structureId, name, call.Cancellation)),
            AnchorAsync = (call, request) => new ValueTask(structureAnchor.AnchorAsync(call, request, call.Cancellation)),
            UnanchorAsync = (call, structureId) => new ValueTask(structureDeployment.UnanchorAsync(call, structureId, call.Cancellation)),
            CancelUnanchorAsync = (call, structureId) => new ValueTask(structureDeployment.CancelUnanchorAsync(call, structureId, call.Cancellation)),
            UpdateReinforceTimesFromClientAsync = (call, structureIds, weekday, hour) =>
                new ValueTask(structureDeployment.UpdateReinforceTimesAsync(call, structureIds, weekday, hour, call.Cancellation)),
        };
        await dogma.EnsureTypesAsync([Eve.Services.Inventory.InvBrokerService.AssetSafetyWrapTypeId]);
        structureAssetSafetyReadModel = new PersistenceStructureAssetSafetyReadModel(
            source, items, new PgSpaceItemStore(source, spaceSchema), economyWallets, sde,
            ReadGameStoreTableAsync, AffiliationOfAsync, now, inventorySchema, corporationSchema,
            assetSafetySchema, structureDirectoryReadModel, (ids, ct) => market.LatestAverageSalesAsync(ids, ct),
            message => Console.Error.WriteLine($"eve-host: asset safety: {message}"))
        {
            Events = foundations.Events,
            DeliveredWrapCommitted = NotifyDeliveredSafetyWrap,
            DeliveryStructures = structureStore,
        };
        foundations.Scheduler.Register(
            PersistenceStructureAssetSafetyReadModel.DueJobKind,
            (_, cancellation) => structureAssetSafetyReadModel.ProcessDueAutomaticDeliveriesAsync(cancellation).AsTask());
        await foundations.Scheduler.EnsureRecurringAsync(
            PersistenceStructureAssetSafetyReadModel.DueJobKind,
            "host-asset-safety",
            System.TimeSpan.FromMinutes(5));
        structureSettingsService = new Eve.Services.Core.StructureSettingsService(structureDirectoryReadModel);
        var sovereigntySchema = Env("EVE_SOVEREIGNTY_SCHEMA", SovDevelopmentIndex.DefaultSchema);
        await SovDevelopmentIndex.MigrateAsync(source, sovereigntySchema);
        developmentIndex = new SovDevelopmentIndex(source, ReadGameStoreTableAsync, async (typeId, token) =>
        {
            await dogma.EnsureTypesAsync([typeId], token);
            return dogma.AttributeId("volume") is { } volume ? dogma.Type(typeId)?.Attributes.GetValueOrDefault(volume) ?? 0 : 0;
        }, () => foundations.Scheduler.Now, SovDevelopmentIndexRates.FromEnvironment(Environment.GetEnvironmentVariable), sovereigntySchema,
            systemId =>
            {
                foreach (var session in characterSessions.All())
                    if (!session.IsClosed && session.CharacterId.HasValue &&
                        (session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")) == systemId)
                        session.SendNotification("OnSolarSystemDevIndexChanged", "clientID", Py.Number(systemId));
            });
        developmentIndex.Attach(foundations.Events);
        sovereigntyReadModel = new PersistenceSovFwReadModel(ReadGameStoreTableAsync, AffiliationOfAsync, developmentIndex,
            systemId => mercenaryDens?.WorkforceBySkyhook(systemId), () => foundations.Scheduler.Now);
    }

    private void NotifyDeliveredSafetyWrap(ClientSession? actor, ItemChanged change, bool corporation)
    {
        foreach (var recipient in connected.Snapshot())
        {
            var ownerId = change.After.OwnerId;
            if (corporation ? recipient.GetInt("corpid") != ownerId || ((recipient.GetInt("corprole") ?? 0) & Eve.Corporations.CorporationRoles.Director) == 0
                : recipient.CharacterId != ownerId)
                continue;
            void Send()
            {
                if (recipient.DockedLocationId == change.After.LocationId || recipient.GetInt("structureid") == change.After.LocationId)
                    marketInventoryBroker.NotifyAssetSafetyWrap(recipient, change);
                if (actor is null)
                    recipient.SendNotification("OnAssetSafetyDelivered", "clientID", new PyLong(ownerId));
            }
            if (ReferenceEquals(recipient, actor))
                recipient.AfterResponse(Send);
            else
                Send();
        }
    }

    private void NotifyAssetSafetyOwner(
        ClientSession actor,
        long ownerId,
        bool corporation,
        string notification,
        IReadOnlyList<PyValue> arguments)
    {
        foreach (var recipient in connected.Snapshot())
        {
            var recipientOwnerId = corporation ? recipient.GetInt("corpid") : recipient.CharacterId;
            if (recipientOwnerId != ownerId)
                continue;

            var args = arguments.ToArray();
            if (ReferenceEquals(recipient, actor))
                recipient.AfterResponse(() => recipient.SendNotification(notification, "clientID", args));
            else
                recipient.SendNotification(notification, "clientID", args);
        }
    }
}
