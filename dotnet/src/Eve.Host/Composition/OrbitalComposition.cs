using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Host.MercenaryDens;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services;
using Eve.Structures;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private const string OrbitalJob = "sovereignty.orbitals.settle";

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
        });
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
        await skyhooks.StartAsync();
        foundations.Scheduler.Register(OrbitalJob, async (_, token) =>
        {
            await skyhooks.SettleAsync(token);
            await dens.SettleAsync(token);
        });
        await foundations.Scheduler.EnsureRecurringAsync(OrbitalJob, "all", TimeSpan.FromSeconds(30));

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

    /// <summary>The row of a skyhook that the skyhook windows, the sovereignty hubs and the slash commands read: made when it comes online, marked when it is destroyed.</summary>
    private async Task SaveSkyhookRecordAsync(Skyhook hook, bool destroyed, CancellationToken cancellationToken)
    {
        var resources = await PlanetResourcesAsync(hook.PlanetId, cancellationToken);
        await sovereigntyWriteGate.WaitAsync(cancellationToken);
        try
        {
            if (!destroyed && skyhooks?.Get(hook.ItemId) is { } current)
                hook = current;
            var key = hook.ItemId.ToString(CultureInfo.InvariantCulture);
            var row = ((mailCache.Read("sovereignty").Data as JsonObject)?["skyhooks"] as JsonObject)?[key]?.DeepClone() as JsonObject;
            if (row is not null && !destroyed && row["state"]?.ToString() == hook.State.ToString(CultureInfo.InvariantCulture))
                return;
            row ??= new JsonObject
            {
                ["skyhookID"] = hook.ItemId, ["itemID"] = hook.ItemId, ["typeID"] = SkyhookRules.TypeId, ["solarSystemID"] = hook.SolarSystemId, ["planetID"] = hook.PlanetId,
                ["corporationID"] = hook.CorporationId, ["ownerCorpID"] = hook.CorporationId, ["allianceID"] = hook.AllianceId > 0 ? hook.AllianceId : null, ["productionActive"] = true,
                ["resourceVersion"] = Guid.NewGuid().ToString("N"), ["workforce"] = hook.Workforce,
                ["reagents"] = resources is { } known && known.TryGetProperty("reagent", out var reagent)
                    ? new JsonArray(new JsonObject { ["typeID"] = reagent.GetProperty("type_id").GetInt32(), ["secureStock"] = 0, ["insecureStock"] = 0 })
                    : new JsonArray(),
            };
            row["state"] = hook.State;
            if (destroyed)
                row["destroyed"] = true;
            // the table starts without a place for skyhooks
            if ((mailCache.Read("sovereignty").Data as JsonObject)?["skyhooks"] is not JsonObject)
                Written(mailCache.Write("sovereignty", "/skyhooks", new JsonObject()));
            Written(mailCache.Write("sovereignty", $"/skyhooks/{key}", row));
            await mailCache.FlushTableAsync("sovereignty", CancellationToken.None);
        }
        finally
        {
            sovereigntyWriteGate.Release();
        }

        void Written(Eve.GameStore.WriteResult result)
        {
            if (!result.Success)
                throw new InvalidOperationException($"the row of skyhook {hook.ItemId} was not written: {result.ErrorMsg}");
        }
    }
}
