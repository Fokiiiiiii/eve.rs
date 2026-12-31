using Eve.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.GameStore;
using Eve.Host.MercenaryDens;
using Eve.Host.PublicGateway;
using Eve.Inventory;
using Eve.Sde;
using Eve.Services.Core;
using Eve.Ships;
using Npgsql;

namespace Eve.Host;

internal sealed partial class PersistenceSovHubGateway(
    NpgsqlDataSource source,
    PersistenceStore store,
    OwnerSession owner,
    GameStoreCache cache,
    SemaphoreSlim writeGate,
    PgItemStore items,
    IReadOnlyDictionary<int, SovHubUpgradeDefinition> definitions,
    Eve.Universe.StargateGraph gates,
    Func<long> now,
    Func<long, CancellationToken, ValueTask<(long Corporation, long Alliance)>> affiliationOf,
    Func<long, long, long?, CancellationToken, ValueTask<bool>> hasFuelAccess,
    Func<long, long, long, CancellationToken, Task<long>> shipWithinRange,
    Action<long, IReadOnlyList<ItemChanged>> announceItems,
    Action<long, SovHubAction, SovHubView>? announceHub = null,
    Func<long, IReadOnlyDictionary<long, long>?>? denWorkforceOf = null,
    Eve.Events.EventBus? events = null)
{
    internal Func<NpgsqlConnection, NpgsqlTransaction, long, long, CancellationToken, Task<bool>>? MayManageAsync { get; init; }
    internal Action<long, SovHubView, SovWorkforce, SovWorkforce, bool, bool>? AnnounceWorkforce { get; init; }
    internal Func<IReadOnlyCollection<MercenaryDen>>? ReadDens { get; init; }

    internal const string CynoSuppressionChangedTopic = "sovereignty.hub.cyno_suppression_changed";
    internal sealed record CynoSuppressionChanged(long SolarSystemId, bool Online);
    private const string Table = "sovereignty";
    private const string Systems = "systems";
    private const string Configuration = "hubUpgradeConfiguration";
    private const string Fuel = "hubReagents";
    private const string LegacyFuelUpdated = "hubReagentsUpdatedMs";
    private const string FuelSettled = "hubReagentsSettledMs";
    private const string FuelRemainders = "hubReagentRemainders";
    private const string StartupPaid = "hubStartupPaid";
    private const string UpgradesUpdated = "hubUpgradesUpdatedMs";
    private const string Installer = "installerID";
    private const int Cargo = 5, ColonyResources = 185;
    private const int MagmaticGas = 81_143, SuperionicIce = 81_144;

    internal static void ClearState(JsonObject system)
    {
        system.Remove(Configuration);
        system.Remove(UpgradesUpdated);
        system.Remove(Fuel);
        system.Remove(LegacyFuelUpdated);
        system.Remove(FuelSettled);
        system.Remove(FuelRemainders);
        system.Remove(StartupPaid);
        system.Remove("workforceConfiguration");
    }

    internal static IReadOnlyList<(int TypeId, long Quantity)> RollDestructionLoot(JsonObject system, JsonObject? hub, Guid generation)
    {
        var seed = generation.ToString("N");
        var recovered = new List<(int TypeId, long Quantity)>();
        var upgrades = system[Configuration] as JsonArray ?? hub?["installedUpgrades"] as JsonArray ?? [];
        foreach (var typeId in upgrades.OfType<JsonObject>().Select(row => StoredJson.Integer(row["typeID"])).Distinct())
            Recover(typeId, 1);

        var ledger = system[Fuel] as JsonObject;
        foreach (var (key, value) in ledger ?? hub?["fuelByTypeID"] as JsonObject ?? new JsonObject())
        {
            if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var typeId))
                Recover(typeId, StoredJson.Integer(ledger is null ? (value as JsonObject)?["amount"] : value));
        }

        return recovered;

        void Recover(long typeId, long quantity)
        {
            if (typeId is <= 0 or > int.MaxValue || quantity <= 0)
                return;
            var (dropped, _) = DeathOutcome.StackDropCounts(typeId, ItemFlags.Hangar, quantity, seed);
            if (dropped > 0)
                recovered.Add(((int)typeId, dropped));
        }
    }

    public static async Task<IReadOnlyDictionary<int, SovHubUpgradeDefinition>> LoadDefinitionsAsync(SdeReader sde)
    {
        IReadOnlyList<SdeRow> rows;
        try
        {
            rows = await sde.ReadAsync("sovereigntyUpgrades");
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Older SDE builds do not export this table.
            return new Dictionary<int, SovHubUpgradeDefinition>();
        }
        return rows.Select(row =>
        {
            var data = row.Doc;
            var fuel = data.TryGetProperty("fuel", out var value) ? value : default;
            return new SovHubUpgradeDefinition(checked((int)row.Key),
                Number(data, "power_allocation"), Number(data, "workforce_allocation"),
                checked((int)Number(fuel, "type_id")), checked((uint)Number(fuel, "hourly_upkeep")),
                checked((uint)Number(fuel, "startup_cost")),
                data.TryGetProperty("mutually_exclusive_group", out var group) ? group.GetString() ?? "" : "",
                Number(data, "power_production"), Number(data, "workforce_production"));
        }).ToDictionary(definition => definition.TypeId);
    }

    private static ulong Number(JsonElement json, string property) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(property, out var value) ? value.GetUInt64() : 0;

    public async Task<SovHubResult> ExecuteAsync(SovHubCommand request, CancellationToken token)
    {
        if (request.Action is not (SovHubAction.Configure or SovHubAction.AddFuel or SovHubAction.Uninstall or SovHubAction.ConfigureWorkforce))
            return await RunAsync(request, write: false, token);

        await writeGate.WaitAsync(token);
        try
        {
            await cache.FlushTableAndWaitAsync(Table, token);
            return await RunAsync(request, write: true, token);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private async Task<SovHubResult> RunAsync(SovHubCommand request, bool write, CancellationToken token)
    {
        if (FindSystem(request.HubId) is not { } hub)
            return new(404, "sovereignty hub not found");
        var (systemId, system) = hub;
        var corporation = StoredJson.Integer(system["corporationID"]);
        var alliance = StoredJson.Integer(system["allianceID"]);
        var who = await affiliationOf(request.CharacterId, token);
        var canRead = corporation > 0 && who.Corporation == corporation || alliance > 0 && who.Alliance == alliance;
        var acl = StoredJson.Integer(system["fuelAccessGroupID"]);
        var fuelAccess = (request.Action == SovHubAction.AddFuel && (acl > 0 || !canRead) ||
                          request.Action == SovHubAction.ReadFuel && !canRead) &&
            await hasFuelAccess(request.CharacterId, corporation, acl > 0 ? acl : null, token);
        var allowed = request.Action switch
        {
            SovHubAction.AddFuel => fuelAccess || (acl <= 0 && canRead),
            SovHubAction.ReadFuel => fuelAccess || canRead,
            _ => canRead,
        };
        if (!allowed)
            return new(403, "sovereignty hub access denied");
        if (definitions.Count == 0 && request.Action is (SovHubAction.Configure or SovHubAction.ReadUpgrades or SovHubAction.Uninstall))
            return new(503, "sovereignty upgrade definitions are not loaded");

        if (request.Action == SovHubAction.ReadNetworkableHubs)
            return new(200, NetworkableHubs: NetworkableHubs(systemId, alliance));
        if (request.Action == SovHubAction.ConfigureWorkforce)
            return await ConfigureWorkforceAsync(request, systemId, corporation, alliance, token);

        var at = now();
        // Cache reads are private snapshots. Settle the old configuration before adding fuel or changing rates.
        var current = ReadView(request.HubId, systemId, system, at);
        if (!write)
            return new(200, State: current);

        var hasSource = request.Action == SovHubAction.AddFuel || request.NewItems.Length != 0;
        var ship = hasSource ? await shipWithinRange(request.CharacterId, systemId, request.HubId, token) : 0;
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var changes = new List<ItemChanged>();
        if (request.Action == SovHubAction.Uninstall &&
            (MayManageAsync is not { } mayManage || !await mayManage(connection, transaction, request.CharacterId, corporation, token)))
            return new(403, "sovereignty hub access denied");
        var error = request.Action switch
        {
            SovHubAction.Configure => await ConfigureAsync(connection, transaction, request, system, systemId, ship, changes, token),
            SovHubAction.Uninstall => RemoveUpgrade(system, request.UninstallTypeId) ? null : new SovHubResult(404, "upgrade not installed"),
            _ => await DepositAsync(connection, transaction, request, system, systemId, ship, changes, token),
        };
        if (error is not null)
            return error;

        var key = Key(systemId);
        if (request.Action is SovHubAction.Configure or SovHubAction.Uninstall)
            system[UpgradesUpdated] = at;
        var view = ReadView(request.HubId, systemId, system, at);
        owner.AssertHealthy();
        await store.ApplyChangesAsync(connection, transaction, Table,
            [new RowUpsert($"{Systems}{GameStoreTables.RowKeySeparator}{key}", system.ToJsonString())], null, owner.Fence, token);
        var suppressionChanged = SuppressionOnline(current) != SuppressionOnline(view);
        if (suppressionChanged && events is not null)
            await events.PublishInTransactionAsync(connection, transaction, CynoSuppressionChangedTopic,
                new CynoSuppressionChanged(systemId, SuppressionOnline(view)), key, token);
        await transaction.CommitAsync(CancellationToken.None);
        cache.RememberCommittedGroupRow(Table, Systems, key, system);
        if (suppressionChanged)
            events?.Wake();
        if (changes.Count != 0)
            announceItems(request.CharacterId, changes);
        announceHub?.Invoke(request.CharacterId, request.Action, view);
        return new(200, State: view);
    }

    private static bool SuppressionOnline(SovHubView view) => view.Upgrades.Any(upgrade =>
        upgrade.Definition.TypeId == SovUpgradeBudget.CynoSuppressionTypeId && upgrade.PowerState == SovUpgradeBudget.PowerStateOnline);

    internal async Task<Action> StageSkyhookProductionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Skyhook before, Skyhook after, long at, CancellationToken token)
    {
        await cache.FlushTableAndWaitAsync(Table, token);
        var hooks = cache.Read(Table, "/skyhooks").Data as JsonObject
            ?? throw new InvalidOperationException("The sovereignty Skyhook projection is missing.");
        var key = Key(before.ItemId);
        if (hooks[key] is not JsonObject existing || StoredJson.Integer(existing["typeID"]) != SkyhookRules.TypeId ||
            StoredJson.Integer(existing["solarSystemID"]) != before.SolarSystemId ||
            StoredJson.Integer(existing["corporationID"] ?? existing["ownerCorpID"]) != before.CorporationId ||
            existing["destroyed"]?.ToString() is "true" or "True" or "1")
            throw new InvalidOperationException("The sovereignty Skyhook projection changed.");

        var updated = (JsonObject)existing.DeepClone();
        updated["productionActive"] = after.Producing;
        return await StageSkyhookProjectionAsync(connection, transaction, before.ItemId, before.SolarSystemId, existing, updated, at, token);
    }

    internal async Task<Action> StageSkyhookProjectionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long itemId, int solarSystemId, JsonObject? previous,
        JsonObject updated, long at, CancellationToken token)
    {
        updated["resourceVersion"] = Guid.NewGuid().ToString("N");
        return await StageSkyhookProjectionsAsync(connection, transaction, solarSystemId, [(Key(itemId), previous, updated)], at, token);
    }

    internal async Task<Action> StageSkyhookProjectionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        int solarSystemId, IReadOnlyList<(string Key, JsonObject? Previous, JsonObject Updated)> hooks, long at, CancellationToken token,
        IReadOnlyCollection<MercenaryDen>? previousDens = null, IReadOnlyCollection<MercenaryDen>? updatedDens = null)
    {
        var futureHooks = cache.Read(Table, "/skyhooks").Data as JsonObject ?? new JsonObject();
        var updates = new List<(string Group, string Key, JsonObject? Row)>();
        foreach (var (key, previous, updated) in hooks)
        {
            await RequireCurrentAsync("skyhooks", key, previous);
            futureHooks[key] = updated.DeepClone();
            updates.Add(("skyhooks", key, updated));
        }
        var changedViews = new List<SovHubView>();
        var jammerChanges = new List<CynoSuppressionChanged>();
        var systems = cache.Read(Table, "/systems").Data as JsonObject;
        foreach (var (systemKey, node) in (systems ?? []).OrderBy(row => row.Key, StringComparer.Ordinal))
        {
            if (node is not JsonObject system ||
                !long.TryParse(systemKey, NumberStyles.None, CultureInfo.InvariantCulture, out var systemId))
                continue;
            var hub = StoredJson.Integer(system["infrastructureHubID"]);
            if (hub <= 0)
                continue;
            var sources = (system["workforceConfiguration"] as JsonObject)?["sourceSystemIDs"] as JsonArray;
            if (systemId != solarSystemId && !(sources?.Any(source => StoredJson.Integer(source) == solarSystemId) ?? false))
                continue;
            if (definitions.Count == 0 && system[Configuration] is JsonArray { Count: > 0 })
                throw new InvalidOperationException("Sovereignty upgrade definitions are unavailable.");
            await RequireCurrentAsync(Systems, systemKey, system);
            var oldView = ReadView(hub, systemId, system, at, denSnapshot: previousDens);
            var newView = ReadView(hub, systemId, system, at, futureHooks, denSnapshot: updatedDens);
            updates.Add((Systems, systemKey, system));
            if (oldView.TotalWorkforce != newView.TotalWorkforce ||
                !oldView.Upgrades.SequenceEqual(newView.Upgrades))
                changedViews.Add(newView);
            if (SuppressionOnline(oldView) != SuppressionOnline(newView))
                jammerChanges.Add(new CynoSuppressionChanged(systemId, SuppressionOnline(newView)));
        }

        owner.AssertHealthy();
        await store.ApplyChangesAsync(connection, transaction, Table,
            updates.Select(row => new RowUpsert($"{row.Group}{GameStoreTables.RowKeySeparator}{row.Key}", row.Row!.ToJsonString())).ToArray(),
            null, owner.Fence, token);
        if (events is not null)
            foreach (var change in jammerChanges)
                await events.PublishInTransactionAsync(connection, transaction, CynoSuppressionChangedTopic, change, Key(change.SolarSystemId), token);

        return () =>
        {
            cache.RememberCommittedGroupRows(Table, updates);
            if (jammerChanges.Count != 0)
                events?.Wake();
            foreach (var view in changedViews)
                announceHub?.Invoke(0, SovHubAction.ReadResources, view);
        };

        async Task RequireCurrentAsync(string group, string rowKey, JsonObject? expected)
        {
            var json = await store.ReadRowAsync(connection, transaction, Table,
                $"{group}{GameStoreTables.RowKeySeparator}{rowKey}", token, forUpdate: true);
            var current = json is null ? null : JsonNode.Parse(json);
            if (current is null && expected is not null &&
                await store.ReadRowAsync(connection, transaction, Table, group, token, forUpdate: true) is { } legacy)
                current = (JsonNode.Parse(legacy) as JsonObject)?[rowKey];
            if (!JsonNode.DeepEquals(current, expected))
                throw new InvalidOperationException("Sovereignty data changed during Skyhook production update.");
        }
    }

    internal async Task InitializeFuelAccountingAsync()
    {
        var startedAt = now();
        var initialized = false;
        foreach (var (key, node) in cache.Read(Table, "/systems").Data as JsonObject ?? [])
        {
            if (node is not JsonObject system || StoredJson.Integer(system["infrastructureHubID"]) <= 0 ||
                StoredJson.Integer(system[FuelSettled]) > 0 || (system[Fuel] is null && system[Configuration] is null))
                continue;

            // Old update times recorded deposits or configuration changes, before hourly upkeep was tracked.
            if (!cache.Write(Table, $"/{Systems}/{key}/{FuelSettled}", JsonValue.Create(startedAt)).Success)
                throw new InvalidOperationException($"Could not initialize sovereignty hub fuel accounting for system {key}.");
            initialized = true;
        }
        if (initialized)
            await cache.FlushTableAndWaitAsync(Table);
    }

    /// <summary>The types of the upgrades that run in a system: they are switched on and have their power, workforce and fuel.</summary>
    public IReadOnlyCollection<int> OnlineUpgrades(int solarSystemId) =>
        cache.Read(Table, $"/systems/{Key(solarSystemId)}").Data is JsonObject system ? OnlineUpgrades(solarSystemId, system) : [];

    /// <summary>The upgrades that run in any system, of the types asked for.</summary>
    public IReadOnlyList<(int SolarSystemId, int TypeId)> OnlineUpgradesOf(IReadOnlySet<int> types)
    {
        var found = new List<(int, int)>();
        foreach (var (key, node) in cache.Read(Table, "/systems").Data as JsonObject ?? [])
        {
            if (node is JsonObject system && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && Installed(system).Any(row => types.Contains((int)StoredJson.Integer(row["typeID"]))))
                found.AddRange(OnlineUpgrades(id, system).Where(types.Contains).Select(type => (id, type)));
        }
        return found;
    }

    private int[] OnlineUpgrades(int solarSystemId, JsonObject system) =>
        StoredJson.Integer(system["infrastructureHubID"]) is > 0 and var hub
            ? [.. ReadView(hub, solarSystemId, system).Upgrades.Where(upgrade => upgrade.PowerState == SovUpgradeBudget.PowerStateOnline).Select(upgrade => upgrade.Definition.TypeId)]
            : [];

    internal SovWorkforce? ReadWorkforce(long hubId) =>
        FindSystem(hubId) is { } hub ? ReadWorkforce(hub) : null;

    private SovWorkforce ReadWorkforce((long Id, JsonObject Row) hub, JsonObject? skyhooks = null, JsonObject? systems = null,
        Func<long, IReadOnlyDictionary<long, long>?>? workforceTaken = null)
    {
        var alliance = StoredJson.Integer(hub.Row["allianceID"]);
        systems ??= cache.Read(Table, "/systems").Data as JsonObject;
        var hooks = skyhooks ?? cache.Read(Table, "/skyhooks").Data as JsonObject;

        JsonObject? Peer(long id) => alliance > 0 && systems?[Key(id)] is JsonObject row &&
            StoredJson.Integer(row["allianceID"]) == alliance && StoredJson.Integer(row["infrastructureHubID"]) > 0
            ? row["workforceConfiguration"] as JsonObject : null;
        static long Destination(JsonObject? config) => StoredJson.Integer(config?["destinationSystemID"] ?? config?["destinationSolarSystemID"]);
        static string Mode(JsonObject? config) => config?["mode"]?.ToString() ??
            (Destination(config) > 0 ? "export" : config?["sourceSystemIDs"] is JsonArray ? "import" : "inactive");
        static IEnumerable<long> Sources(JsonObject? config) =>
            (config?["sourceSystemIDs"] as JsonArray ?? []).Select(id => StoredJson.Integer(id)).Where(id => id > 0).Distinct();
        ulong Reserve(long id, JsonObject? config) => (ulong)Math.Min(Math.Max(0, StoredJson.Integer(config?["amount"])),
            PersistenceSovFwReadModel.ActiveSkyhookWorkforce(hooks, id, (workforceTaken ?? denWorkforceOf)?.Invoke(id)));

        // Only transit hubs may relay a link. The destination must also accept this source.
        bool Linked(long from, long to)
        {
            if (from == to || from is <= 0 or > int.MaxValue || to is <= 0 or > int.MaxValue ||
                Mode(Peer(to)) != "import" || !Sources(Peer(to)).Contains(from)) return false;
            var frontier = new Queue<int>();
            var seen = new HashSet<int> { (int)from };
            frontier.Enqueue((int)from);
            while (frontier.TryDequeue(out var here))
                foreach (var next in gates.Neighbors(here))
                {
                    if (next == to) return true;
                    if (seen.Add(next) && Mode(Peer(next)) == "transit") frontier.Enqueue(next);
                }
            return false;
        }

        var config = hub.Row["workforceConfiguration"] as JsonObject;
        var mode = Mode(config);
        var destination = Destination(config);
        var imports = new Dictionary<long, ulong>();
        if (mode == "import")
            foreach (var id in Sources(config))
            {
                var exporter = Peer(id);
                imports[id] = Mode(exporter) == "export" && Destination(exporter) == hub.Id && Linked(id, hub.Id)
                    ? Reserve(id, exporter) : 0;
            }
        return new(mode, destination > 0 ? destination : null, (ulong)Math.Max(0, StoredJson.Integer(config?["amount"])),
            mode == "export" && Linked(hub.Id, destination), Reserve(hub.Id, config), imports);
    }

    internal SovHubView? ReadSystem(long solarSystemId) =>
        cache.Read(Table, $"/systems/{Key(solarSystemId)}").Data is JsonObject system
            && StoredJson.Integer(system["infrastructureHubID"]) is > 0 and var hub
            ? ReadView(hub, solarSystemId, system)
            : null;

    private (long Id, JsonObject Row)? FindSystem(long hubId)
    {
        var indexed = StoredJson.Integer(cache.Read(Table, $"/hubs/{Key(hubId)}/solarSystemID").Data);
        if (indexed > 0 && cache.Read(Table, $"/systems/{Key(indexed)}").Data is JsonObject row &&
            StoredJson.Integer(row["infrastructureHubID"]) == hubId)
            return (indexed, row);
        if (cache.Read(Table, "/systems").Data is JsonObject systems)
            foreach (var (key, node) in systems)
                if (node is JsonObject system && StoredJson.Integer(system["infrastructureHubID"]) == hubId &&
                    long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    return (id, system);
        return null;
    }

    private async Task<SovHubResult?> ConfigureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SovHubCommand request,
        JsonObject system, long systemId, long ship, List<ItemChanged> changes, CancellationToken token)
    {
        var installed = Installed(system).ToDictionary(row => StoredJson.Integer(row["typeID"]));
        var debits = new List<Item>();
        var paid = installed.Values.Where(row => StoredJson.Integer(row[Installer]) == request.CharacterId)
            .Select(row => StoredJson.Integer(row["itemID"])).ToHashSet();
        var sources = request.NewItems.Distinct().Where(id => !paid.Contains(id)).Order().ToArray();
        if (sources.Length > 0 && !await IsActiveShipAsync(connection, transaction, request.CharacterId, systemId, ship, token))
            return new(403, "ship is out of transfer range");
        foreach (var id in sources)
        {
            var item = await items.LockAndGetAsync(connection, transaction, id, token);
            if (item is null)
                return new(404, "upgrade item not found");
            if (item.OwnerId != request.CharacterId || item.LocationId != ship)
                return new(403, "upgrade item is not on the active ship");
            if (item.Quantity <= 0 || !definitions.ContainsKey(item.TypeId))
                return new(400, "invalid upgrade item");
            if (!installed.TryAdd(item.TypeId, new JsonObject
            {
                ["itemID"] = id,
                ["typeID"] = item.TypeId,
                ["online"] = false,
                [Installer] = request.CharacterId,
            }))
                return new(409, "upgrade is already installed");
            debits.Add(item);
        }

        var order = new HashSet<long>();
        var rows = new List<JsonObject>();
        foreach (var entry in request.Configuration)
        {
            if (!installed.TryGetValue(entry.TypeId, out var row))
                return new(404, "configured upgrade is not installed");
            if (!order.Add(entry.TypeId))
                return new(400, "duplicate upgrade configuration");
            row["online"] = entry.Online;
            rows.Add(row);
        }
        rows.AddRange(installed.Where(pair => !order.Contains(pair.Key)).Select(pair => pair.Value));
        var groups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (IsOnline(row) && definitions.TryGetValue((int)StoredJson.Integer(row["typeID"]), out var definition) &&
                definition.ExclusiveGroup.Length != 0 && !groups.Add(definition.ExclusiveGroup))
                return new(409, "conflicting online upgrades");

        var saved = new JsonArray();
        foreach (var row in rows)
        {
            row["priority"] = saved.Count;
            saved.Add(row);
        }
        foreach (var debit in debits)
            changes.Add(await ConsumeAsync(connection, transaction, debit, 1, token));
        system[Configuration] = saved;
        return null;
    }

    private async Task<SovHubResult?> DepositAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SovHubCommand request,
        JsonObject system, long systemId, long ship, List<ItemChanged> changes, CancellationToken token)
    {
        if (!await IsActiveShipAsync(connection, transaction, request.CharacterId, systemId, ship, token))
            return new(403, "ship is out of transfer range");
        var item = await items.LockAndGetAsync(connection, transaction, request.FuelItemId, token);
        if (item is null)
            return new(404, "fuel item not found");
        if (item.OwnerId != request.CharacterId || item.LocationId != ship || item.Flag is not (Cargo or ColonyResources))
            return new(403, "fuel item is not in a hold of the active ship");
        if (item.TypeId is not (MagmaticGas or SuperionicIce) || request.FuelAmount > item.Quantity)
            return new(400, "invalid fuel item or amount");
        if (system[Fuel] is not JsonObject ledger)
        {
            ledger = new JsonObject();
            system[Fuel] = ledger;
        }
        var key = Key(item.TypeId);
        var balance = StoredJson.Integer(ledger[key]) + request.FuelAmount;
        if (balance > uint.MaxValue)
            return new(400, "fuel balance does not fit the client quantity");
        changes.Add(await ConsumeAsync(connection, transaction, item, request.FuelAmount, token));
        ledger[key] = balance;
        return null;
    }

    private async Task<bool> IsActiveShipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long character, long system, long ship, CancellationToken token) =>
        ship > 0 && await items.LockAndGetAsync(connection, transaction, ship, token) is { } item &&
        item.OwnerId == character && item.LocationId == system;

    private async Task<ItemChanged> ConsumeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item item, long amount, CancellationToken token)
    {
        Item after;
        if (item.Quantity == amount)
        {
            await items.DeleteAsync(connection, transaction, item.Id, token);
            after = item with { LocationId = CharacterShips.JunkLocation };
        }
        else
        {
            after = item with { Quantity = item.Quantity - amount };
            await items.SetQuantityAsync(connection, transaction, item.Id, after.Quantity, token);
        }
        return new(after, item.LocationId, item.Flag, item.Quantity);
    }

    internal SovHubView ReadView(long hub, long systemId, JsonObject system, long? at = null, JsonObject? skyhooks = null,
        JsonObject? systems = null, IReadOnlyCollection<MercenaryDen>? denSnapshot = null)
    {
        var last = StoredJson.Integer(system[FuelSettled]);
        var stop = Math.Max(last, at ?? now());
        denSnapshot ??= ReadDens?.Invoke();
        var hooks = skyhooks ?? cache.Read(Table, "/skyhooks").Data as JsonObject;
        var configuration = system["workforceConfiguration"] as JsonObject;
        if (denSnapshot is { Count: > 0 } && last > 0 && last < stop)
        {
            var sources = (configuration?["sourceSystemIDs"] as JsonArray ?? []).Select(id => StoredJson.Integer(id)).ToHashSet();
            var boundaries = denSnapshot.Where(den => den.SolarSystemId == systemId || sources.Contains(den.SolarSystemId))
                .SelectMany(den => MercenaryDenRules.WorkforceChanges(den, last, stop)).Distinct().Order();
            foreach (var boundary in boundaries)
                Settle(boundary, boundary - 1);
        }
        return Settle(stop, stop);

        SovHubView Settle(long until, long supplyAt)
        {
            IReadOnlyDictionary<long, long>? Taken(long id) => denSnapshot is null
                ? denWorkforceOf?.Invoke(id)
                : MercenaryDenRules.WorkforceBySkyhook(denSnapshot, id, supplyAt);
            var local = (ulong)PersistenceSovFwReadModel.ActiveSkyhookWorkforce(hooks, systemId, Taken(systemId));
            var workforce = local;
            if (StoredJson.Integer(system["allianceID"]) > 0 && configuration is not null)
            {
                var transfer = ReadWorkforce((systemId, system), hooks, systems, Taken);
                if (transfer.Mode == "export")
                    workforce -= Math.Min(workforce, transfer.Reserved);
                else if (transfer.Mode == "import")
                    foreach (var imported in transfer.Sources.Values)
                        workforce += imported;
            }
            return SettleFuel(hub, systemId, system, definitions, (ulong)SovUpgradeBudget.FallbackStarPower, local, workforce, until);
        }
    }

    internal static SovHubView SettleFuel(long hub, long systemId, JsonObject system,
        IReadOnlyDictionary<int, SovHubUpgradeDefinition> definitions, ulong localPower, ulong localWorkforce,
        ulong availableWorkforce, long at)
    {
        const long hour = 3_600_000;
        var ledger = system[Fuel] as JsonObject ?? new JsonObject();
        var remainders = system[FuelRemainders] as JsonObject ?? new JsonObject();
        var fuel = new Dictionary<int, uint>();
        foreach (var (key, node) in ledger)
            if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var type) &&
                StoredJson.Integer(node) is > 0 and <= uint.MaxValue and var amount)
                fuel.Add(type, (uint)amount);

        var last = StoredJson.Integer(system[FuelSettled]);
        at = Math.Max(at, last);
        var elapsed = last > 0 ? at - last : 0;
        var installed = (system[Configuration] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var paid = (system[StartupPaid] as JsonArray ?? []).Select(id => StoredJson.Integer(id)).ToHashSet();
        paid.IntersectWith(installed.Where(IsOnline).Select(row => StoredJson.Integer(row["typeID"])));
        while (true)
        {
            var power = localPower;
            var workforce = availableWorkforce;
            var allocatedPower = 0ul;
            var allocatedWorkforce = 0ul;
            var upgrades = new List<SovHubUpgradeView>();
            var rates = new Dictionary<int, long>();
            var reserved = new Dictionary<int, uint>();
            foreach (var row in installed)
            {
                if (!definitions.TryGetValue((int)StoredJson.Integer(row["typeID"]), out var definition))
                    continue;
                var state = SovUpgradeBudget.PowerStateOffline;
                if (!IsOnline(row))
                {
                    upgrades.Add(new(definition, state));
                    continue;
                }
                if (allocatedPower + definition.Power > power || allocatedWorkforce + definition.Workforce > workforce)
                    state = SovUpgradeBudget.PowerStateLow;
                else
                {
                    var type = definition.FuelTypeId;
                    var amount = fuel.GetValueOrDefault(type);
                    var startup = paid.Contains(definition.TypeId) ? 0u : definition.StartupFuel;
                    var required = (ulong)startup + reserved.GetValueOrDefault(type) + (definition.HourlyFuel > 0 ? 1ul : 0ul);
                    if (required > amount)
                        state = 4; // POWER_STATE_PENDING
                    else
                    {
                        if (startup > 0)
                        {
                            fuel[type] = amount - startup;
                            paid.Add(definition.TypeId);
                        }
                        if (definition.HourlyFuel > 0)
                        {
                            reserved[type] = reserved.GetValueOrDefault(type) + 1;
                            rates[type] = checked(rates.GetValueOrDefault(type) + definition.HourlyFuel);
                        }
                        state = SovUpgradeBudget.PowerStateOnline;
                        allocatedPower += definition.Power;
                        allocatedWorkforce += definition.Workforce;
                        power += definition.ProducedPower;
                        workforce += definition.ProducedWorkforce;
                    }
                }
                upgrades.Add(new(definition, state));
            }

            if (elapsed == 0 || rates.Count == 0)
            {
                foreach (var (type, amount) in fuel)
                    ledger[Key(type)] = amount;
                if (ledger.Count != 0 && system[Fuel] is null) system[Fuel] = ledger;
                if (remainders.Count != 0 && system[FuelRemainders] is null) system[FuelRemainders] = remainders;
                if (paid.Count == 0) system.Remove(StartupPaid);
                else system[StartupPaid] = new JsonArray(paid.Order().Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
                system[FuelSettled] = at;
                return new(hub, systemId, StoredJson.Integer(system["corporationID"]), StoredJson.Integer(system["allianceID"]),
                    upgrades, StoredJson.Integer(system[UpgradesUpdated]), fuel, at,
                    localPower, localWorkforce, power, workforce, allocatedPower, allocatedWorkforce);
            }

            // Each running upgrade needs one unit. Reallocate power and workforce at the first loss of supply.
            // Keep the numerator in unit-milliseconds so checkpoints never discard part of a unit.
            var step = elapsed;
            foreach (var (type, rate) in rates)
            {
                var untilShort = (fuel[type] - reserved[type] + 1L) * hour - StoredJson.Integer(remainders[Key(type)]);
                step = Math.Min(step, (untilShort + rate - 1) / rate);
            }
            foreach (var (type, rate) in rates)
            {
                var key = Key(type);
                var burned = checked(StoredJson.Integer(remainders[key]) + rate * step);
                if (burned / hour >= fuel[type])
                {
                    fuel.Remove(type);
                    ledger.Remove(key);
                    remainders.Remove(key);
                }
                else
                {
                    fuel[type] -= (uint)(burned / hour);
                    remainders[key] = burned % hour;
                }
            }
            elapsed -= step;
        }
    }

    internal static bool RemoveUpgrade(JsonObject system, long typeId)
    {
        if (system[Configuration] is not JsonArray installed)
            return false;
        var removed = false;
        for (var index = installed.Count - 1; index >= 0; index--)
        {
            if (installed[index] is not JsonObject row || StoredJson.Integer(row["typeID"]) != typeId)
                continue;
            installed.RemoveAt(index);
            removed = true;
        }
        for (var index = 0; index < installed.Count; index++)
            if (installed[index] is JsonObject row)
                row["priority"] = index;
        return removed;
    }

    private static IEnumerable<JsonObject> Installed(JsonObject system) =>
        (system[Configuration] as JsonArray ?? []).OfType<JsonObject>().Select(row => (JsonObject)row.DeepClone());

    private static bool IsOnline(JsonObject row) =>
        row["online"] is JsonValue value && value.TryGetValue(out bool online) && online;

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
}
