using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Market;
using Eve.Marshal;
using Eve.Universe;
using Eve.Wallet;
using Eve.Structures;
using Eve.Services.Ships;
using Npgsql;

namespace Eve.Services.Station;

/// <summary>
/// The repair shop of NPC stations and cored Upwell structures (<c>repairSvc</c>). Damage and repair charges are committed before wallet and item notices are sent.
/// </summary>
[Service("repairSvc")]
public sealed partial class RepairService(NpgsqlDataSource source, PgItemStore items, ItemTypeCatalog types, StationCatalog stations, DogmaStatic statics,
    PgModuleStateStore conditions, AdjustedPriceCache prices, WalletTransactions wallets, PgWalletStore balances, Func<long> nowUnixMs, StructureStore? structures = null,
    Func<long, long, CancellationToken, ValueTask<bool>>? structureRepairAccess = null,
    Func<long, long, CancellationToken, Task<IReadOnlyDictionary<int, double>?>>? activeShipAttributes = null) : IBoundObjectReleaseHandler
{
    /// <summary>The ESI wallet ref type <c>repair_bill</c> (CCP eve-glue, <c>JournalRefTypeEnumV2</c>).</summary>
    public const int RepairBillRefType = 15;

    private const int IskAccount = 1000;
    private const int CategoryShip = 6;
    private const int CategoryModule = 7;
    private const int CategoryDrone = 18;
    private const int FlagHangar = ItemFlags.Hangar;
    private const int FlagDroneBay = 87;

    private static readonly HashSet<int> RepairableGroups = [12, 332, 340, 448, 649];
    private static readonly HashSet<int> RepairableCategories = [6, 7, 18, 22, 23, 66];

    private sealed record RepairFacility(long Id, bool IsStructure, long OwnerCorporationId);

    private readonly ConcurrentDictionary<string, RepairFacility> _bound = new(StringComparer.Ordinal);

    public void OnBoundObjectReleased(string oid, ClientSession? session) => _bound.TryRemove(oid, out _);

    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    /// <summary><c>MachoBindObject((dockableLocationID, parentLocationID, groupID), (method, args, kwargs))</c>: binds the current repair shop.</summary>
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var parameters = call.Arg(0) switch { PyTuple t when t.Items.Count > 0 => t.Items[0], PyList l when l.Items.Count > 0 => l.Items[0], var other => other };
        if (IdOf(parameters) is not { } facilityId || call.Session.DockedLocationId != facilityId)
            throw Notify("The repair shop is available in the station or cored Upwell structure you are docked in.");
        var station = stations.Get(facilityId);
        var structure = station is null && structures is not null ? await structures.GetAsync(facilityId, call.Cancellation).ConfigureAwait(false) : null;
        var isStructure = structure is not null && structure.Snapshot.CoreInstalled && structure.Snapshot.DestroyedMs == 0;
        if (!isStructure && station is null)
            throw Notify("The repair shop is available in the station or cored Upwell structure you are docked in.");
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        _bound[oid] = new RepairFacility(facilityId, isStructure, structure?.OwnerCorporationId ?? station!.OwnerId);
        var bound = new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid), new PyLong(Py.FileTimeFromUnixMs(nowUnixMs())))));
        try
        {
            PyValue result = PyNone.Instance;
            if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && JsSemantics.StringValue(nested.Items[0]) is { } method)
            {
                result = await ((IService)this).CallAsync(new ServiceCall
                {
                    Method = method,
                    Args = [.. ArgsOf(nested.Items.Count > 1 ? nested.Items[1] : PyNone.Instance)],
                    Kwargs = nested.Items.Count > 2 ? nested.Items[2] : PyNone.Instance,
                    Session = call.Session,
                    CallId = call.CallId,
                    BoundObjectId = oid,
                    Cancellation = call.Cancellation,
                }).ConfigureAwait(false);
            }
            return Py.Tuple(bound, result);
        }
        catch
        {
            _bound.TryRemove(oid, out _);
            throw;
        }
    }

    /// <summary>
    /// <c>GetRepairQuotes(itemIDs)</c>: for each requested item of the caller here, its quote rows. A ship in the hangar is quoted with its
    /// fitted modules and its repairable drone-bay items; any other item is quoted alone. The client indexes every requested ID,
    /// so even an item without an accessible damage quote needs an empty list.
    /// </summary>
    [Method("GetRepairQuotes")]
    public async ValueTask<PyValue> GetRepairQuotes(ServiceCall call)
    {
        var facility = await BoundRepairFacilityAsync(call).ConfigureAwait(false);
        var character = CharacterOf(call.Session);
        await using var connection = await source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        var groups = new List<(long Id, IReadOnlyList<Item> Items)>();
        foreach (var id in ItemIdsOf(call.Arg(0)))
        {
            var item = await items.LockAndGetAsync(connection, transaction, id, call.Cancellation).ConfigureAwait(false);
            var group = item is not null && await AccessibleAsync(connection, transaction, item, character, facility.Id, call.Cancellation).ConfigureAwait(false)
                ? await QuoteGroupItemsAsync(item, character, call.Cancellation).ConfigureAwait(false)
                : [];
            groups.Add((id, group));
        }
        var quotes = await QuoteItemsAsync(connection, transaction, groups.SelectMany(group => group.Items),
            facility.IsStructure, call.Cancellation).ConfigureAwait(false);
        return new PyDict(groups.Select(group => new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(group.Id),
            new PyList(group.Items.Where(item => quotes.ContainsKey(item.Id)).Select(item => QuoteValue(quotes[item.Id])).ToList()))).ToList());
    }

    /// <summary>
    /// <c>RepairItemsInStation(itemIDs, payment)</c>: repairs the damage of the requested items as far as the payment buys it (all of it when the
    /// payment is None). The charge and the repair are one transaction; a fitted module is paid in full.
    /// </summary>
    [Method("RepairItemsInStation")]
    public ValueTask<PyValue> RepairItemsInStation(ServiceCall call) => RepairItemsAsync(call, isStructure: false);

    private async ValueTask<PyValue> RepairItemsAsync(ServiceCall call, bool isStructure)
    {
        var facility = await BoundRepairFacilityAsync(call).ConfigureAwait(false);
        if (facility.IsStructure != isStructure)
            throw Notify(isStructure ? "Repair is not available in this structure." : "Repair is not available in this station.");
        var facilityId = facility.Id;
        var character = CharacterOf(call.Session);
        var payment = isStructure ? null : NumberOrNull(call.Arg(1));
        var now = nowUnixMs();
        var fileTime = Py.FileTimeFromUnixMs(now);
        var damageAttributeId = statics.AttributeId("damage") ?? throw new InvalidOperationException("The SDE has no damage attribute.");
        var armorDamageAttributeId = statics.AttributeId("armorDamage") ?? throw new InvalidOperationException("The SDE has no armorDamage attribute.");
        var shieldChargeAttributeId = statics.AttributeId("shieldCharge") ?? throw new InvalidOperationException("The SDE has no shieldCharge attribute.");
        var operation = $"repair:{Guid.NewGuid():N}";

        await using var connection = await source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        var accessible = new List<Item>();
        foreach (var id in ItemIdsOf(call.Arg(0)))
        {
            if (await items.LockAndGetAsync(connection, transaction, id, call.Cancellation).ConfigureAwait(false) is not { } item
                || !await AccessibleAsync(connection, transaction, item, character, facilityId, call.Cancellation).ConfigureAwait(false))
                continue;
            accessible.Add(item);
        }
        var targetsById = await QuoteItemsAsync(connection, transaction, accessible, isStructure, call.Cancellation).ConfigureAwait(false);
        var targets = accessible.Where(item => targetsById.ContainsKey(item.Id)).Select(item => targetsById[item.Id]).ToList();
        if (targets.Count == 0)
            return PyNone.Instance;

        var activeShipId = call.Session.GetInt("shipid");
        var activeAttributes = activeShipAttributes is not null && activeShipId is { } shipId
            && targetsById.TryGetValue(shipId, out var active) && active.ShipCondition is not null
            ? await activeShipAttributes(character, shipId, call.Cancellation).ConfigureAwait(false)
            : null;
        double Capacity(long itemId, string name, double fallback) =>
            itemId == activeShipId && activeAttributes is not null && statics.AttributeId(name) is { } attributeId
                ? activeAttributes.GetValueOrDefault(attributeId, fallback)
                : fallback;

        var rules = targets.Select(t => new RepairRules.Target(t.Item.Id, t.CategoryId == CategoryModule, t.Health.Damage, t.UnitCost)).ToList();
        var full = RepairRules.Round2(rules.Sum(r => r.FullCost));
        IReadOnlyList<RepairRules.Step> steps;
        try
        {
            steps = RepairRules.Plan(rules, payment ?? full);
        }
        catch (InvalidOperationException error) when (error.Message == "MODULE_PARTIAL_REPAIR")
        {
            throw Notify("A fitted module is repaired in full, not in part.");
        }

        var charged = RepairRules.Charge(steps);
        if (charged > 0)
        {
            try
            {
                await wallets.AdjustAsync(connection, transaction, character, -charged, facility.OwnerCorporationId, RepairBillRefType,
                    "Repair", now, operation + ":bill", call.Cancellation, referenceId: facilityId).ConfigureAwait(false);
            }
            catch (InsufficientFundsException error)
            {
                var availableBalance = error.AvailableBalance ?? 0;
                throw MachoErrors.ThrowUserError("NotEnoughMoney", ("amount", new PyReal((double)charged)), ("balance", new PyReal((double)availableBalance)));
            }
        }

        var moduleChanges = new Dictionary<long, ModuleCondition>();
        var repairedItems = new List<Item>();
        var attributeChanges = new List<PyValue>();
        void AddAttributeChange(long itemId, int attributeId, double before, double after)
        {
            if (before != after)
                attributeChanges.Add(ShipNotifications.AttributeChange(character, itemId, attributeId, fileTime, before, after));
        }

        foreach (var step in steps)
        {
            var target = targetsById[step.ItemId];
            var itemId = target.Item.Id;
            var health = target.Health;
            var repaired = RepairRules.Apply(health, step.RepairAmount);
            repairedItems.Add(target.Item);
            AddHealthChange(damageAttributeId, Capacity(itemId, "hp", health.StructureHp), health.StructureDamage, repaired.StructureDamage);
            AddHealthChange(armorDamageAttributeId, Capacity(itemId, "armorHP", health.ArmorHp), health.ArmorDamage, repaired.ArmorDamage);
            AddHealthChange(shieldChargeAttributeId, Capacity(itemId, "shieldCapacity", health.ShieldCapacity), health.ShieldCharge, repaired.ShieldCharge);
            if (target.ShipCondition is { } before)
            {
                await conditions.SetShipConditionAsync(connection, transaction, itemId,
                    new ShipCondition(repaired.StructureDamage, before.Charge, repaired.ShieldCharge, repaired.ArmorDamage, before.Incapacitated), call.Cancellation).ConfigureAwait(false);
            }
            else
            {
                moduleChanges[itemId] = new ModuleCondition(repaired.StructureDamage, repaired.ArmorDamage, repaired.ShieldCharge, false);
            }

            void AddHealthChange(int attributeId, double capacity, double before, double after) =>
                AddAttributeChange(itemId, attributeId, Math.Clamp(before, 0, 1) * capacity, after * capacity);
        }
        if (moduleChanges.Count > 0)
            await conditions.SetModuleConditionsAsync(connection, transaction, moduleChanges, call.Cancellation).ConfigureAwait(false);

        await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
        if (charged > 0 && await balances.GetAsync(character, call.Cancellation).ConfigureAwait(false) is { } balance)
            wallets.AnnounceCommitted(new WalletBalanceChange(character, IskAccount, balance.Isk));
        if (attributeChanges.Count > 0)
            call.Session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList(attributeChanges));
        foreach (var item in repairedItems)
            await NotifyItemAsync(call.Session, item, call.Cancellation).ConfigureAwait(false);
        return PyNone.Instance;
    }

    /// <summary>The client sends only item IDs; repairs at cored Upwell structures are free.</summary>
    [Method("RepairItemsInStructure")]
    public ValueTask<PyValue> RepairItemsInStructure(ServiceCall call) => RepairItemsAsync(call, isStructure: true);

    private async Task<RepairFacility> BoundRepairFacilityAsync(ServiceCall call)
    {
        if (call.BoundObjectId is not { } oid || !_bound.TryGetValue(oid, out var facility) || call.Session.DockedLocationId != facility.Id)
            throw Notify("The repair shop is not available from here.");
        if (facility.IsStructure)
        {
            var structure = structures is null ? null : await structures.GetAsync(facility.Id, call.Cancellation).ConfigureAwait(false);
            if (structure is null || !structure.Snapshot.CoreInstalled || structure.Snapshot.DestroyedMs != 0)
                throw Notify("The repair shop is not available in this structure.");
            if (structureRepairAccess is null ||
                !await structureRepairAccess(CharacterOf(call.Session), facility.Id, call.Cancellation).ConfigureAwait(false))
                throw MachoErrors.ThrowUserError("StructureGenericSettingDenied", ("structureName", new PyStr(structure.Name)));
        }
        else if (stations.Get(facility.Id) is null)
        {
            throw Notify("The repair shop is not available from here.");
        }
        return facility;
    }

    /// <summary>What one item is quoted with: the item, its health, the cost of one unit of damage, and its condition as the store keeps it.</summary>
    private sealed record Quoted(Item Item, int GroupId, int CategoryId, RepairRules.Health Health, double BaseUnitCost, double UnitCost, ShipCondition? ShipCondition);

    private async Task<Dictionary<long, Quoted>> QuoteItemsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IEnumerable<Item> selected, bool isStructure, CancellationToken cancellationToken)
    {
        var requested = selected.DistinctBy(item => item.Id).ToArray();
        if (requested.Length == 0)
            return [];
        var itemTypes = await types.GetAsync(requested.Select(item => item.TypeId), cancellationToken).ConfigureAwait(false);
        var mutations = await items.Mutations.GetManyAsync(requested.Select(item => item.Id).ToArray(), cancellationToken).ConfigureAwait(false);
        await statics.EnsureTypesAsync(requested.Select(item => item.TypeId)
            .Concat(mutations.Values.Where(mutation => mutation.SourceTypeId > 0).Select(mutation => mutation.SourceTypeId)),
            cancellationToken).ConfigureAwait(false);
        var moduleConditions = await conditions.ModuleConditionsAsync(connection, transaction,
            requested.Where(item => itemTypes[item.TypeId].CategoryId != CategoryShip).Select(item => item.Id),
            cancellationToken).ConfigureAwait(false);
        var damaged = new List<(Item Item, ItemType Type, RepairRules.Health Health, ShipCondition? Ship)>();
        foreach (var item in requested)
        {
            var type = itemTypes[item.TypeId];
            var mutation = mutations.GetValueOrDefault(item.Id);
            var attributes = statics.Type(mutation?.SourceTypeId > 0 ? mutation.SourceTypeId : item.TypeId)?.Attributes;
            double Attribute(string name) => statics.AttributeId(name) is not { } id ? 0
                : mutation?.MutatedValues.GetValueOrDefault(id, attributes?.GetValueOrDefault(id) ?? 0)
                    ?? attributes?.GetValueOrDefault(id) ?? 0;
            var ship = type.CategoryId == CategoryShip
                ? await conditions.ShipConditionAsync(connection, transaction, item.Id, cancellationToken).ConfigureAwait(false)
                : null;
            var module = moduleConditions.GetValueOrDefault(item.Id, type.CategoryId == CategoryDrone
                ? ModuleCondition.Mended : ModuleCondition.Untouched);
            var health = new RepairRules.Health(Attribute("shieldCapacity"), Attribute("armorHP"), Attribute("hp"),
                ship?.ShieldCharge ?? module.ShieldCharge, ship?.ArmorDamage ?? module.ArmorDamage, ship?.Damage ?? module.Damage);
            if (health.Damage > 0)
                damaged.Add((item, type, health, ship));
        }
        var adjustedPrices = await prices.GetAsync(damaged.Select(row => row.Item.TypeId).Distinct().ToArray(), cancellationToken).ConfigureAwait(false);
        var quotes = new Dictionary<long, Quoted>(damaged.Count);
        foreach (var (item, type, health, ship) in damaged)
        {
            var price = adjustedPrices.GetValueOrDefault(item.TypeId);
            if (!isStructure && (price <= 0 || !double.IsFinite(price)))
                price = (double)type.BasePrice;
            var baseUnitCost = RepairRules.UnitCost(price, health.MaxHealth);
            if (isStructure || baseUnitCost > 0)
                quotes.Add(item.Id, new Quoted(item, type.GroupId, type.CategoryId, health, baseUnitCost, isStructure ? 0 : baseUnitCost, ship));
        }
        return quotes;
    }

    /// <summary>A requested item and, for a hangar ship, its eligible fitted and drone-bay items.</summary>
    private async Task<IReadOnlyList<Item>> QuoteGroupItemsAsync(Item item, long character, CancellationToken cancellationToken)
    {
        if (item.Flag != FlagHangar || (await types.GetAsync(item.TypeId, cancellationToken).ConfigureAwait(false))?.CategoryId != CategoryShip)
            return [item];
        var children = (await items.InLocationAsync(item.Id, character, cancellationToken).ConfigureAwait(false))
            .Where(inside => inside.Singleton && (IsFittedFlag(inside.Flag) || inside.Flag == FlagDroneBay)).ToArray();
        var childTypes = await types.GetAsync(children.Select(child => child.TypeId), cancellationToken).ConfigureAwait(false);
        return [item, .. children.Where(child => childTypes.TryGetValue(child.TypeId, out var type) &&
            IsRepairableType(type.GroupId, type.CategoryId))];
    }

    private static bool IsFittedFlag(int flag) => flag is >= 11 and <= 34 or >= 92 and <= 98 or >= 125 and <= 131;

    /// <summary>
    /// An item the caller can repair here: their own singleton of a repairable kind, inside this facility (through its containers, if any).
    /// Anything else is skipped, as the reference skips it.
    /// </summary>
    private async Task<bool> AccessibleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item item, long character, long facility, CancellationToken cancellationToken)
    {
        if (item.OwnerId != character || !item.Singleton) return false;
        var type = await types.GetAsync(item.TypeId, cancellationToken).ConfigureAwait(false);
        if (type is null || !IsRepairableType(type.GroupId, type.CategoryId)) return false;
        var current = item;
        for (var depth = 0; depth < 8; depth++)
        {
            if (current.LocationId == facility) return true;
            var parent = await items.LockAndGetAsync(connection, transaction, current.LocationId, cancellationToken).ConfigureAwait(false);
            if (parent is null) return false;
            current = parent;
        }
        return false;
    }

    private static bool IsRepairableType(int groupId, int categoryId) => RepairableCategories.Contains(categoryId) || RepairableGroups.Contains(groupId);

    private static PyValue QuoteValue(Quoted quoted) => Py.KeyVal(
        ("itemID", InventoryWire.Id(quoted.Item.Id)),
        ("typeID", new PyInt(quoted.Item.TypeId)),
        ("groupID", new PyInt(quoted.GroupId)),
        ("categoryID", new PyInt(quoted.CategoryId)),
        ("damage", new PyReal(RepairRules.Round6(quoted.Health.Damage))),
        ("maxHealth", new PyReal(RepairRules.Round6(quoted.Health.MaxHealth))),
        ("costToRepairOneUnitOfDamage", new PyReal(quoted.UnitCost)),
        ("structureTaxRate", new PyReal(0)),
        ("baseCostToRepairOneUnitOfDamage", new PyReal(quoted.BaseUnitCost)));

    private async Task NotifyItemAsync(ClientSession session, Item item, CancellationToken cancellationToken)
    {
        var type = await types.GetAsync(item.TypeId, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"type {item.TypeId} is not in the static data");
        var row = new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Singleton ? -1 : item.Quantity, type.GroupId, type.CategoryId);
        session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(row), new PyDict([]), PyNone.Instance);
    }

    private static long CharacterOf(ClientSession session) => session.CharacterId ?? session.GetInt("charID") ?? session.GetInt("characterID") ?? 0;

    private static long? IdOf(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    private static double? NumberOrNull(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyReal real => real.Value,
        _ => null,
    };

    private static IReadOnlyList<long> ItemIdsOf(PyValue value)
    {
        var isSet = value is PyObjectEx ex
            && ex.Header is PyTuple { Items.Count: 2 } header
            && header.Items[0] is PyToken { Value: "__builtin__.set" }
            && header.Items[1] is PyTuple { Items.Count: 1 } payload
            && payload.Items[0] is PyList;
        if (value is not (PyList or PyTuple) && !isSet)
            throw MachoErrors.ThrowUserError("REPAIR_ITEM_LIST_INVALID");

        var ids = new List<long>();
        var seen = new HashSet<long>();
        foreach (var item in ArgsOf(value))
        {
            if (IdOf(item) is not { } id || id <= 0)
                throw MachoErrors.ThrowUserError("REPAIR_ITEM_ID_INVALID");
            if (seen.Add(id))
                ids.Add(id);
        }
        return ids;
    }

    private static IEnumerable<PyValue> ArgsOf(PyValue value) => value switch
    {
        PyList list => list.Items,
        PyTuple tuple => tuple.Items,
        PyObjectEx { Header: PyTuple { Items.Count: 2 } header } ex when header.Items[0] is PyToken { Value: "__builtin__.set" } && header.Items[1] is PyTuple { Items.Count: 1 } payload
            => (payload.Items[0] is PyList first ? first.Items : []).Concat(ex.List),
        _ => [],
    };

    private static MachoWrappedException Notify(string message) =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(message)));
}
