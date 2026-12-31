using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Host.MercenaryDens;
using Eve.GameStore;
using Eve.Inventory;
using Eve.Space;
using Npgsql;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services;
using Eve.Services.Planets;
using Eve.Structures;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private const string OrbitalJob = "sovereignty.orbitals.settle";
    private const string SkyhookDestroyedTopic = "sovereignty.skyhook_destroyed";
    private sealed record SkyhookDestroyed(Skyhook Hook, long AggressorId, SimPlaceWreck? Wreck);
    private const string SkyhookAcquiredTopic = "sovereignty.skyhook_acquired";
    private sealed record SkyhookAcquired(long ItemId, long? SiloId, long CorporationId, long AllianceId, int SystemId);

    private SkyhookService? skyhooks;
    private OrbitalStore<Skyhook>? deployedSkyhookStore;
    private readonly SemaphoreSlim orbitalDeploymentGate = new(1, 1);
    private PublicGateway.SkyhookGateway? skyhookGateway;
    private MercenaryDenService? mercenaryDens;
    private MercenaryOperations? mercenaryOperations;

    /// <summary>The orbital skyhooks and the mercenary dens: deployed from a ship's hold, kept in the sovereignty schema, and brought to the present by one recurring job.</summary>
    private async Task Orbitals()
    {
        if (spaceSessions is null || spaceContainers is null || sim is null)
            return;
        var schema = Env("EVE_SOVEREIGNTY_SCHEMA", SovDevelopmentIndex.DefaultSchema);
        var skyhookStore = new OrbitalStore<Skyhook>(source, schema, "skyhooks");
        var denStore = new OrbitalStore<MercenaryDen>(source, schema, "mercenary_dens");
        await skyhookStore.LoadAsync();
        deployedSkyhookStore = skyhookStore;
        await denStore.LoadAsync();
        var log = (string message) => Console.Error.WriteLine($"eve-host: orbitals: {message}");
        var world = new OrbitalWorld(sim, spaceSessions, dogma, ships, characters, corporations, now, log);
        planetMgr.NotifyCustomsAttackAsync = async (office, planet, hit, reinforceEnd) =>
        {
            var aggressor = await world.AggressorAsync(hit.AggressorId);
            var fields = new JsonObject
            {
                ["typeID"] = office.TypeId,
                ["planetID"] = planet.PlanetId,
                ["planetTypeID"] = planet.TypeId,
                ["solarSystemID"] = planet.SolarSystemId,
                ["aggressorID"] = aggressor?.CharacterId,
                ["aggressorCorpID"] = aggressor?.CorporationId,
                ["aggressorAllianceID"] = aggressor?.AllianceId,
            };
            // notificationUtil.FormatOrbitalAttackedNotification and FormatOrbitalReinforcedNotification.
            if (reinforceEnd is { } end)
                fields["reinforceExitTime"] = OrbitalWorld.FileTime(end);
            else
                fields["shieldLevel"] = hit.Shield;
            var recipients = (await characters.ForCorporationAsync(office.OwnerId)).Select(member => member.Id);
            await NotifyOrbitalAsync(office.OwnerId, reinforceEnd.HasValue ? 94 : 93, recipients,
                $"customs-damage:{office.Id}:{reinforceEnd ?? now()}", fields, CancellationToken.None);
        };

        var reagentDefinitions = new Dictionary<long, SkyhookReagentDefinition>();
        if (await sde.HasTableAsync("planetResources"))
        {
            foreach (var row in await sde.ReadAsync("planetResources"))
                if (SkyhookReagentDefinition.FromPlanet(row.Doc) is { } definition)
                    reagentDefinitions.Add(row.Key, definition);
        }
        var skyhookService = new SkyhookService(skyhookStore, world, new SkyhookSources(
            async (system, token) => await PlanetCatalogLoader.PlanetsAsync(source, await PlanetIdsAsync(system, token), token),
            async (planet, token) => (await ReadPersistedSkyhooksAsync(token)).Any(hook => hook.PlanetId == planet),
            async (planet, token) => (await planetMgr.OrbitalAtPlanetAsync(planet, token))?.OwnerId,
            async (planet, token) => (await PlanetResourcesAsync(planet, token)) is { } resources && resources.TryGetProperty("workforce", out var workforce) ? workforce.GetInt64() : 0,
            SaveSkyhookRecordAsync, NotifyOrbitalAsync)
        {
            DeploymentGate = orbitalDeploymentGate,
            SovereigntyGate = sovereigntyWriteGate,
            StageProductionAsync = (connection, transaction, before, after, at, token) =>
                (skyhookAccounting ?? throw new InvalidOperationException("Sovereignty hub accounting is unavailable."))
                    .StageSkyhookProductionAsync(connection, transaction, before, after, at, token),
            StageDestructionAsync = StageSkyhookDestructionAsync,
            StageStateAsync = (connection, transaction, hook, at, token) =>
                StageSkyhookRecordAsync(connection, transaction, hook, false, at, token),
            OnliningMs = Milliseconds("EVE_SKYHOOK_ACTIVATION_SECONDS", 1_800),
            Reagents = reagentDefinitions,
            Timers = foundations.LocalTimers,
            NearbyCharacters = (system, range, corporation) =>
            {
                var distances = stargateGraph?.JumpsFrom(system);
                return characterSessions.All().Where(session => !session.IsClosed && session.CharacterId.HasValue
                    && (corporation is null || session.GetInt("corpid") == corporation)
                    && (session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")) is { } here
                    && (here == system || distances?.GetValueOrDefault((int)here, int.MaxValue) <= range))
                    .Select(session => session.CharacterId!.Value).ToArray();
            },
            HasOmega = session => session.UserId is { } account && omega.Resolve(new PyInt(account)).HasLicense,
            LinkableHull = (type, token) => dogma.TypeListNamesAsync(602, type, token),
            ReinforceHour = async (id, token) =>
            {
                await using var connection = await source.OpenConnectionAsync(token);
                return (await structureStore.GetAsync(connection, null, id, false, token))?.Snapshot.ReinforceHour ?? SkyhookRules.DefaultExitHour;
            },
            WindowChanged = (hook, transition) => PublicGateway.SkyhookGateway.PublishWindow(notices, spaceSessions, hook, transition),
            SystemChanged = system => skyhookGateway?.PublishSystem(system),
            CanTakeFromGroup = async (character, group, token) =>
                await characters.GetAsync(character, token) is { } pilot &&
                await accessGroups.GroupSummaryAsync(new(character, pilot.CorporationId, pilot.AllianceId ?? 0), group, token) is not null,
            ReagentsChanged = hook =>
            {
                if (reagentDefinitions.TryGetValue(hook.PlanetId, out var definition))
                    PublicGateway.SkyhookGateway.Publish(notices, spaceSessions, hook, definition);
            },
        });
        if (skyhookStore.All.Any(hook => hook.Online && hook.ReagentStock is null && hook.ProductionPaused is null))
            await skyhookService.LoadLegacyReagentsAsync(await ReadPersistedSkyhooksAsync(CancellationToken.None), CancellationToken.None);
        skyhooks = skyhookService;
        planetMgr.ReadActiveSkyhookCustomsAsync = skyhookService.ReadActiveCustomsAsync;
        spaceContainers.IsActiveSkyhookCustomsAsync = planetMgr.IsOfficeAsync;
        sovWriteOperations.CommitDeployedSkyhookAcquisitionAsync = CommitSkyhookAcquisitionAsync;
        foundations.Events.Subscribe("sovereignty.skyhook_acquisition_scene", [SkyhookAcquiredTopic], async (context, token) =>
        {
            var acquired = context.Event.Payload<SkyhookAcquired>()
                ?? throw new InvalidOperationException("Missing Skyhook acquisition payload.");
            await sovereigntyWriteGate.WaitAsync(token);
            try
            {
                var key = acquired.ItemId.ToString(CultureInfo.InvariantCulture);
                if (mailCache.Read("sovereignty", $"/skyhooks/{key}").Data is not JsonObject row ||
                    ReadSkyhookId(row, "corporationID") != acquired.CorporationId ||
                    ReadSkyhookId(row, "allianceID") != acquired.AllianceId ||
                    row["destroyed"]?.ToString() is "true" or "True" or "1")
                    return;
                var ownership = new SimSlimTuple([
                    new SimSlimInt(acquired.CorporationId), new SimSlimInt(acquired.CorporationId), new SimSlimInt(acquired.AllianceId),
                ]);
                if (sim is not { } simulation || !await simulation.TrySetSlimFieldAsync(acquired.ItemId, "ownerID", ownership, token) ||
                    acquired.SiloId is { } silo && !await simulation.TrySetSlimFieldAsync(silo, "ownerID", ownership, token))
                    throw new InvalidOperationException("Could not send the committed Skyhook ownership to the simulation.");
                skyhookGateway?.PublishSystem(acquired.SystemId);
            }
            finally
            {
                sovereigntyWriteGate.Release();
            }
        }, startAt: Eve.Events.StartAt.Beginning);
        var legacyCleanup = new LegacySkyhookCleanup(source, items, structureStore, spaceItemStore, world,
            (system, token) => LegacyPlanetsAsync(system, token), StageSkyhookDestructionAsync);
        sovWriteOperations.DestroyDeployedSkyhookAsync = async (id, aggressor, token) =>
        {
            if (skyhookService.Get(id) is not null)
                return await skyhookService.DestroyAsync(id, aggressor, sovereigntyLocked: true, token);
            var key = id.ToString(CultureInfo.InvariantCulture);
            return mailCache.Read("sovereignty", $"/skyhooks/{key}").Data is JsonObject legacy
                ? await legacyCleanup.DestroyAsync(id, legacy, aggressor, token)
                : null;
        };
        foundations.Events.Subscribe("sovereignty.skyhook_destruction_scene", [SkyhookDestroyedTopic], async (context, token) =>
        {
            var change = context.Event.Payload<SkyhookDestroyed>()
                ?? throw new InvalidOperationException("Missing Skyhook destruction payload.");
            await skyhookService.FinishDestructionAsync(change.Hook, change.AggressorId, change.Wreck);
            if (sim is not { } simulation)
                throw new InvalidOperationException("The Skyhook removal has no simulation.");
            foreach (var id in new long?[] { change.Hook.ItemId, change.Hook.Silo?.ItemId }.OfType<long>())
            {
                var result = await simulation.GetSceneBodyAsync(new SimGetSceneBody(SimClient.NextRequestId(),
                    SimSceneKey.SolarSystem(change.Hook.SolarSystemId), id), token);
                if (result.Error is not ("SCENE_BODY_NOT_FOUND" or "SCENE_NOT_LOADED"))
                    throw new InvalidOperationException("The destroyed Skyhook is still in the scene.");
            }
        }, startAt: Eve.Events.StartAt.Beginning);
        skyhookGateway = new PublicGateway.SkyhookGateway(skyhookService, characterSessions, await sde.BuildAsync() ?? 0, now, notices, spaceSessions);
        mercenaryDens = new MercenaryDenService(denStore, world, skyhooks, new MercenaryDenSources(
            await DenOperationsAsync(),
            async (character, skill, token) =>
            {
                await using var connection = await source.OpenConnectionAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                return await skills.LevelAsync(connection, transaction, character, skill, token);
            },
            (system, token) => spaceContainers.ReadControlTowers is { } towers ? towers(system, token) : Task.FromResult<IReadOnlyList<double[]>>([]),
            NotifyOrbitalAsync, characterSessions.Of)
        {
            ActivationMs = Milliseconds("EVE_MERCENARY_DEN_ACTIVATION_SECONDS", MercenaryDenRules.ActivationMs / 1000),
        })
        {
            SovereigntyGate = sovereigntyWriteGate,
            StageWorkforceAsync = async (connection, transaction, system, before, after, at, token) =>
            {
                await mailCache.FlushTableAndWaitAsync("sovereignty", token);
                var accounting = skyhookAccounting ?? throw new InvalidOperationException("Sovereignty hub accounting is unavailable.");
                return await accounting.StageSkyhookProjectionsAsync(connection, transaction, system, [], at, token, before, after);
            },
        };
        var dens = mercenaryDens;
        dens.ActivityChanged = (den, change, activity, previousExpiry, applied) =>
            PublicGateway.MercenaryDenGateway.Publish(notices, dens, den, change, activity, previousExpiry, applied);
        dens.EvolutionChanged = den => PublicGateway.MercenaryDenGateway.PublishEvolution(notices, den);

        spaceContainers.LaunchOrbital = (session, itemId, typeId, groupId, token) => groupId == SkyhookRules.GroupId
            ? skyhooks.DeployAsync(session, itemId, token)
            : dens.DeployAsync(session, itemId, typeId, token);
        spaceContainers.LaunchCustomsGantry = (session, itemId, corporation, token) =>
            LaunchCustomsGantryAsync(session, itemId, corporation, spaceSessions, skyhookStore, token);
        if (dungeonWavesDirector is { } dungeons)
        {
            mercenaryOperations = new MercenaryOperations(source, foundations.Content, dungeons, dens, spaceSessions, now, log);
            mercenaryOperations.Attach(foundations.Events);
        }
        foundations.Scheduler.Register(OrbitalJob, async (_, token) =>
        {
            await skyhooks.SettleAsync(token);
            await dens.SettleAsync(token);
        });
        await foundations.Scheduler.EnsureRecurringAsync(OrbitalJob, "all", TimeSpan.FromSeconds(30));

        async Task<IReadOnlyList<PlanetBody>> LegacyPlanetsAsync(int system, CancellationToken token) =>
            await PlanetCatalogLoader.PlanetsAsync(source, await PlanetIdsAsync(system, token), token);

        static long Milliseconds(string name, long seconds) =>
            long.TryParse(Env(name, ""), NumberStyles.None, CultureInfo.InvariantCulture, out var set) ? set * 1000 : seconds * 1000;
    }

    internal static async Task<PyValue> CallSkyhookComponentAsync(SkyhookService? service, ClientSession session, long itemId, string method, IReadOnlyList<PyValue> arguments, CancellationToken cancellationToken)
    {
        if (service is null)
            return PyNone.Instance;
        if (method == "IsCharacterAuthorised")
            return session.CharacterId is { } character && service.Get(itemId) is { } hook
                && await service.MayExtractAsync(character, hook, cancellationToken) ? PyBool.True : PyBool.False;
        if (method != "ExtractReagentsToShip")
            return PyNone.Instance;
        if (arguments is not [var flag, var quantity] || Whole(flag) is not (5 or 185) || Whole(quantity) is not > 0)
            throw MachoErrors.ThrowUserError("SkyhookExtractionFailed");
        return new PyInt(await service.ExtractReagentsAsync(session, itemId, (int)Whole(flag), Whole(quantity), cancellationToken));

        static long Whole(PyValue value) => value switch
        {
            PyInt small => small.Value,
            PyLong large when large.Value >= long.MinValue && large.Value <= long.MaxValue => (long)large.Value,
            _ => 0,
        };
    }

    /// <summary>The component calls of a mercenary den.</summary>
    private async Task<PyValue> CallDenComponentAsync(ClientSession session, long itemId, string method, IReadOnlyList<PyValue> arguments, CancellationToken cancellationToken)
    {
        if (mercenaryDens is null || method != "ExtractInfomorphsToShip")
            return PyNone.Instance;
        if (arguments is not [var flag, var quantity, ..] || Whole(flag) is not { } flagId || Whole(quantity) is not { } wanted)
            throw MachoErrors.ThrowUserError("MercenaryDenExtractionInvalid");
        return new PyInt(await mercenaryDens.ExtractAsync(session, itemId, (int)flagId, wanted, cancellationToken));

        static long? Whole(PyValue value) => value switch { PyInt small => small.Value, PyLong large => (long)large.Value, _ => null };
    }

    private async Task<long[]> PlanetIdsAsync(int solarSystemId, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("""
            SELECT p.key::bigint FROM sde."mapPlanets" p JOIN sde."mapStars" s ON s.key = p.doc->>'orbitID' WHERE (s.doc->>'solarSystemID')::integer = $1
            """);
        command.Parameters.Add(new() { Value = solarSystemId });
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return [.. ids];
    }

    private async Task<JsonElement?> PlanetResourcesAsync(long planetId, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("SELECT doc::text FROM sde.\"planetResources\" WHERE key = $1");
        command.Parameters.Add(new() { Value = planetId.ToString(CultureInfo.InvariantCulture) });
        return await command.ExecuteScalarAsync(cancellationToken) is string text ? JsonElement.Parse(text) : null;
    }

    private async Task<IReadOnlyList<DenOperation>> DenOperationsAsync()
    {
        await using var command = source.CreateCommand("""
            SELECT key::integer, (doc->>'developmentImpact')::integer, (doc->>'anarchyImpact')::integer, (doc->>'infomorphBonus')::integer
            FROM sde."mercenaryTacticalOperations" ORDER BY key::integer
            """);
        var operations = new List<DenOperation>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            operations.Add(new DenOperation(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        return operations;
    }

    private async Task NotifyOrbitalAsync(long sender, int typeId, IEnumerable<long> recipients, string key, JsonObject data, CancellationToken cancellationToken)
    {
        if (notificationMailbox is { } mailbox)
            await mailbox.WriteNotificationsAsync(sender, typeId, 7, recipients, key, data, cancellationToken);
    }

    private async Task<bool> CommitSkyhookAcquisitionAsync(string receiptKey, JsonObject receipt,
        JsonObject current, JsonObject desired, CancellationToken token)
    {
        if (deployedSkyhookStore is not { } orbitals || skyhooks is not { } service || skyhookAccounting is not { } accounting)
            throw new InvalidOperationException("The Skyhook ownership stores are unavailable.");
        const string table = "sovereignty";
        const string settlements = "skyhookAcquisitionSettlements";
        var system = checked((int)ReadSkyhookId(receipt, "solarSystemID"));
        var corporation = ReadSkyhookId(receipt, "corporationID");
        var alliance = ReadSkyhookId(receipt, "allianceID");
        var idAndKey = desired.Select(row => (Id: long.Parse(row.Key, CultureInfo.InvariantCulture), row.Key))
            .OrderBy(row => row.Id).ToArray();
        var at = now();
        Action? committed = null;
        JsonObject? completed = null;
        var saved = await orbitals.ChangeBatchAsync([.. idAndKey.Select(row => row.Id)], async (connection, transaction, locked) =>
        {
            var updates = new List<Skyhook>();
            var projections = new List<(string Key, JsonObject? Previous, JsonObject Updated)>();
            var pending = await mailStore.ReadRowAsync(connection, transaction, table, settlements, token, forUpdate: true);
            if (pending is null || JsonNode.Parse(pending) is not JsonObject receiptRows ||
                !JsonNode.DeepEquals(receiptRows[receiptKey], receipt))
                return null;

            foreach (var (id, key) in idAndKey)
            {
                if (current[key] is not JsonObject before || desired[key] is not JsonObject after ||
                    receipt["expectedSkyhooks"]?[key] is not JsonObject expected ||
                    ReadSkyhookId(before, "typeID") != SkyhookRules.TypeId ||
                    ReadSkyhookId(before, "solarSystemID") != system ||
                    ReadSkyhookId(before, "planetID") is not (> 0 and var planet) ||
                    ReadSkyhookId(expected, "planetID") != planet ||
                    ReadSkyhookId(before, "corporationID", "ownerCorpID") is not (> 0 and var previousOwner) ||
                    previousOwner != corporation && previousOwner != ReadSkyhookId(expected, "corporationID", "ownerCorpID"))
                    return null;

                var item = await items.LockAndGetAsync(connection, transaction, id, token);
                if (item is not { TypeId: SkyhookRules.TypeId, Flag: ItemFlags.InSpace } ||
                    item.LocationId != system || item.OwnerId != previousOwner && item.OwnerId != corporation)
                    return null;
                var structure = await structureStore.GetAsync(connection, transaction, id, true, token);
                if (structure is not null && (structure.TypeId != SkyhookRules.TypeId || structure.SolarSystemId != system ||
                    structure.Snapshot.DestroyedMs != 0 ||
                    structure.OwnerCorporationId != previousOwner && structure.OwnerCorporationId != corporation))
                    return null;

                var hook = locked.GetValueOrDefault(id);
                if (hook is not null && (hook.SolarSystemId != system || hook.PlanetId != planet ||
                    hook.CorporationId != previousOwner && hook.CorporationId != corporation))
                    return null;
                var group = ReadSkyhookId(receipt, "accessListID");
                var producing = after["productionActive"]?.ToString() is "true" or "True" or "1";
                var legacySilo = before["raid"] is JsonObject raid && raid["closed"]?.ToString() is not ("true" or "True" or "1")
                    ? ReadSkyhookId(raid, "siloID")
                    : 0;
                if (hook?.Silo is { } activeSilo && legacySilo > 0 && activeSilo.ItemId != legacySilo)
                    return null;

                var siloId = hook?.Silo?.ItemId ?? (legacySilo > 0 ? legacySilo : (long?)null);
                if (siloId is { } silo && await items.LockAndGetAsync(connection, transaction, silo, token) is { } siloItem)
                {
                    if (siloItem.TypeId != SkyhookSilo.TypeId || siloItem.LocationId != system ||
                        siloItem.OwnerId != previousOwner && siloItem.OwnerId != corporation)
                        return null;
                    if (siloItem.OwnerId != corporation)
                        await items.MoveToOwnerAsync(connection, transaction, silo, corporation, system, siloItem.Flag, token);
                }
                if (item.OwnerId != corporation)
                    await items.MoveToOwnerAsync(connection, transaction, id, corporation, system, item.Flag, token);
                if (structure is not null && (structure.OwnerCorporationId != corporation || structure.AllianceId != alliance))
                    await structureStore.TransferOrbitalOwnerAsync(connection, transaction, structure, planet, corporation, alliance, token);
                if (hook is not null)
                {
                    var settled = service.ReagentSnapshot(hook, at);
                    var settings = hook.Settings ?? new OrbitalSettings(SkyhookRules.DefaultExitHour, Customs.OwnerTaxRates.Default, 0, false, false, null);
                    updates.Add(settled with
                    {
                        CorporationId = corporation, AllianceId = alliance, ProductionPaused = !producing,
                        Settings = settings with { AccessGroupId = group > 0 ? group : null },
                    });
                }
                projections.Add((key, before, after));
                await foundations.Events.PublishInTransactionAsync(connection, transaction, SkyhookAcquiredTopic,
                    new SkyhookAcquired(id, siloId, corporation, alliance, system), key, token);
            }
            committed = await accounting.StageSkyhookProjectionsAsync(connection, transaction, system, projections, at, token);
            var completion = (JsonObject)receipt.DeepClone();
            completion["state"] = "completed";
            completion["completedAtUnixMs"] = at;
            receiptRows[receiptKey] = completion;
            completed = receiptRows;
            mailStoreOwner.AssertHealthy();
            await mailStore.ApplyChangesAsync(connection, transaction, table, [new RowUpsert(settlements, receiptRows.ToJsonString())],
                null, mailStoreOwner.Fence, token);
            return updates;
        }, token);
        if (!saved)
            return false;
        committed!.Invoke();
        mailCache.RememberCommittedRow(table, settlements, completed!);
        foundations.Events.Wake();
        return true;
    }

    private static long ReadSkyhookId(JsonObject row, string key, string? alternate = null) =>
        long.TryParse((row[key] ?? (alternate is null ? null : row[alternate]))?.ToString(),
            NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private async Task<Action> StageSkyhookDestructionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Skyhook hook, long aggressor, SimPlaceWreck? wreck, CancellationToken token)
    {
        var at = now();
        await mailCache.FlushTableAndWaitAsync("sovereignty", token);
        var key = hook.ItemId.ToString(CultureInfo.InvariantCulture);
        var previous = mailCache.Read("sovereignty", $"/skyhooks/{key}").Data as JsonObject;
        var row = previous?.DeepClone() as JsonObject ?? new JsonObject
        {
            ["itemID"] = hook.ItemId, ["skyhookID"] = hook.ItemId, ["typeID"] = SkyhookRules.TypeId,
            ["solarSystemID"] = hook.SolarSystemId, ["planetID"] = hook.PlanetId,
            ["corporationID"] = hook.CorporationId, ["ownerCorpID"] = hook.CorporationId,
        };
        row["state"] = hook.State;
        row["destroyed"] = true;
        row["destroyedAtUnixMs"] = at;
        row["productionActive"] = false;

        var record = await structureStore.GetAsync(connection, transaction, hook.ItemId, true, token);
        if (record is not null && (record.TypeId != SkyhookRules.TypeId || record.SolarSystemId != hook.SolarSystemId ||
            record.OwnerCorporationId != hook.CorporationId))
            throw new InvalidOperationException("The Skyhook and its structure have inconsistent ownership.");
        if (record is { Snapshot.DestroyedMs: 0 })
            await structureStore.SaveAsync(connection, transaction, record.Snapshot with
            {
                DestroyedMs = at, StateEndsMs = 0, UnanchorEndsMs = 0,
            }, token);

        var accounting = skyhookAccounting ?? throw new InvalidOperationException("Sovereignty hub accounting is unavailable.");
        var committed = await accounting.StageSkyhookProjectionAsync(connection, transaction, hook.ItemId,
            hook.SolarSystemId, previous, row, at, token);
        await foundations.Events.PublishInTransactionAsync(connection, transaction, SkyhookDestroyedTopic,
            new SkyhookDestroyed(hook, aggressor, wreck), key, token);
        return () =>
        {
            committed();
            foundations.Events.Wake();
        };
    }

    /// <summary>The row of a skyhook that the skyhook windows, the sovereignty hubs and the slash commands read.</summary>
    private async Task SaveSkyhookRecordAsync(Skyhook hook, bool destroyed, CancellationToken cancellationToken)
    {
        await sovereigntyWriteGate.WaitAsync(cancellationToken);
        try
        {
            if (!destroyed && skyhooks?.Get(hook.ItemId) is { } current)
                hook = current;
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var committed = await StageSkyhookRecordAsync(connection, transaction, hook, destroyed, now(), cancellationToken);
            if (committed is not null)
            {
                await transaction.CommitAsync(CancellationToken.None);
                committed();
            }
        }
        finally
        {
            sovereigntyWriteGate.Release();
        }
    }

    private async Task<Action?> StageSkyhookRecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Skyhook hook, bool destroyed, long at, CancellationToken token)
    {
        var key = hook.ItemId.ToString(CultureInfo.InvariantCulture);
        await mailCache.FlushTableAndWaitAsync("sovereignty", token);
        var previous = mailCache.Read("sovereignty", $"/skyhooks/{key}").Data as JsonObject;
        var producing = !destroyed && hook.Producing;
        if (!destroyed && (previous is null && !hook.Online || previous is not null &&
            (previous["destroyed"]?.ToString() is "true" or "True" or "1" ||
             previous["state"]?.ToString() == hook.State.ToString(CultureInfo.InvariantCulture) &&
             previous["productionActive"] is JsonValue production && production.TryGetValue(out bool active) && active == producing)))
            return null;
        var resources = previous is null ? await PlanetResourcesAsync(hook.PlanetId, token) : null;
        var row = previous?.DeepClone() as JsonObject ?? new JsonObject
        {
            ["skyhookID"] = hook.ItemId, ["itemID"] = hook.ItemId, ["typeID"] = SkyhookRules.TypeId, ["solarSystemID"] = hook.SolarSystemId, ["planetID"] = hook.PlanetId,
            ["corporationID"] = hook.CorporationId, ["ownerCorpID"] = hook.CorporationId, ["allianceID"] = hook.AllianceId > 0 ? hook.AllianceId : null,
            ["workforce"] = hook.Workforce,
            ["reagents"] = resources is { } known && known.TryGetProperty("reagent", out var reagent)
                ? new JsonArray(new JsonObject { ["typeID"] = reagent.GetProperty("type_id").GetInt32(), ["secureStock"] = 0, ["insecureStock"] = 0 })
                : new JsonArray(),
        };
        row["state"] = hook.State;
        row["productionActive"] = producing;
        if (destroyed)
            row["destroyed"] = true;

        var accounting = skyhookAccounting ?? throw new InvalidOperationException("Sovereignty hub accounting is unavailable.");
        return await accounting.StageSkyhookProjectionAsync(connection, transaction, hook.ItemId,
            hook.SolarSystemId, previous, row, at, token);
    }
}
