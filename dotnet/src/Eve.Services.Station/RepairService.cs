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
    private const int FlagHangar = ItemFlags.Hangar;
    private const int FlagDroneBay = 87;
    private const int MaxRepairMutationItemIds = 500;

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
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        await using var connection = await source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        foreach (var id in ItemIdsOf(call.Arg(0), enforceMutationLimit: false))
        {
            var rows = new List<PyValue>();
            if (await items.LockAndGetAsync(connection, transaction, id, call.Cancellation).ConfigureAwait(false) is { } item
                && await AccessibleAsync(connection, transaction, item, character, facility.Id, call.Cancellation).ConfigureAwait(false))
            {
                foreach (var quoted in await QuoteGroupAsync(connection, transaction, item, character, facility.IsStructure, call.Cancellation).ConfigureAwait(false))
                    if (quoted.Health.Damage > 0)
                        rows.Add(QuoteValue(quoted));
            }
            entries.Add(new(InventoryWire.Id(id), new PyList(rows)));
        }
        return new PyDict(entries);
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
        var targets = new List<Damaged>();
        foreach (var id in ItemIdsOf(call.Arg(0), enforceMutationLimit: true))
        {
            if (await items.LockAndGetAsync(connection, transaction, id, call.Cancellation).ConfigureAwait(false) is not { } item
                || !await AccessibleAsync(connection, transaction, item, character, facilityId, call.Cancellation).ConfigureAwait(false))
                continue;
            var quoted = await QuoteRowAsync(connection, transaction, item, call.Cancellation, isStructure).ConfigureAwait(false);
            if (!(quoted.Health.Damage > 0)) continue;
            if (!isStructure && !(quoted.UnitCost > 0)) throw Notify("No repair price is known for that item.");
            targets.Add(new Damaged(quoted));
        }
        if (targets.Count == 0)
            return PyNone.Instance;

        var activeShipId = call.Session.GetInt("shipid");
        var activeAttributes = activeShipAttributes is not null && activeShipId is { } shipId
            && targets.Any(target => target.Row.Item.Id == shipId && target.Row.ShipCondition is not null)
            ? await activeShipAttributes(character, shipId, call.Cancellation).ConfigureAwait(false)
            : null;
        double Capacity(long itemId, string name, double fallback) =>
            itemId == activeShipId && activeAttributes is not null && statics.AttributeId(name) is { } attributeId
                ? activeAttributes.GetValueOrDefault(attributeId, fallback)
                : fallback;

        var rules = targets.Select(t => new RepairRules.Target(t.Row.Item.Id, t.Row.CategoryId == CategoryModule, t.Row.Health.Damage, t.Row.UnitCost)).ToList();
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

        var charged = RepairRules.Round2(steps.Sum(s => s.Charge));
        if (charged > 0)
        {
            try
            {
                await wallets.AdjustAsync(connection, transaction, character, -(decimal)charged, facility.OwnerCorporationId, RepairBillRefType,
                    "Repair", now, operation + ":bill", call.Cancellation).ConfigureAwait(false);
            }
            catch (InsufficientFundsException error)
            {
                var availableBalance = error.AvailableBalance ?? 0;
                throw MachoErrors.ThrowUserError("NotEnoughMoney", ("amount", new PyReal(charged)), ("balance", new PyReal((double)availableBalance)));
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
            var target = targets.First(t => t.Row.Item.Id == step.ItemId);
            var itemId = target.Row.Item.Id;
            var health = target.Row.Health;
            var repaired = RepairRules.Apply(health, step.RepairAmount);
            repairedItems.Add(target.Row.Item);
            AddHealthChange(damageAttributeId, Capacity(itemId, "hp", health.StructureHp), health.StructureDamage, repaired.StructureDamage);
            AddHealthChange(armorDamageAttributeId, Capacity(itemId, "armorHP", health.ArmorHp), health.ArmorDamage, repaired.ArmorDamage);
            AddHealthChange(shieldChargeAttributeId, Capacity(itemId, "shieldCapacity", health.ShieldCapacity), health.ShieldCharge, repaired.ShieldCharge);
            if (target.Row.ShipCondition is { } before)
            {
                await conditions.SetShipConditionAsync(connection, transaction, target.Row.Item.Id,
                    new ShipCondition(repaired.StructureDamage, before.Charge, repaired.ShieldCharge, repaired.ArmorDamage, before.Incapacitated), call.Cancellation).ConfigureAwait(false);
            }
            else
            {
                moduleChanges[target.Row.Item.Id] = new ModuleCondition(repaired.StructureDamage, repaired.ArmorDamage, repaired.ShieldCharge, false);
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
                throw MachoErrors.ThrowUserError("StructureGenericSettingDenied");
        }
        else if (stations.Get(facility.Id) is null)
        {
            throw Notify("The repair shop is not available from here.");
        }
        return facility;
    }

    /// <summary>What one item is quoted with: the item, its health, the cost of one unit of damage, and its condition as the store keeps it.</summary>
    private sealed record Quoted(Item Item, int GroupId, int CategoryId, RepairRules.Health Health, double BaseUnitCost, double UnitCost, double StructureTaxRate, ShipCondition? ShipCondition)
    {
        public double Damage => Health.Damage;
    }

    private sealed record Damaged(Quoted Row);

    private async Task<Quoted> QuoteRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item item,
        CancellationToken cancellationToken, bool isStructure, ModuleCondition? moduleCondition = null)
    {
        var type = await types.GetAsync(item.TypeId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"type {item.TypeId} is not in the static data");
        var mutation = await items.Mutations.GetAsync(item.Id, cancellationToken).ConfigureAwait(false);
        var sourceTypeId = mutation?.SourceTypeId > 0 ? mutation.SourceTypeId : item.TypeId;
        await statics.EnsureTypesAsync([item.TypeId, sourceTypeId], cancellationToken).ConfigureAwait(false);
        var attributes = statics.Type(sourceTypeId)?.Attributes.ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
        if (mutation is not null)
            foreach (var (attributeId, value) in mutation.MutatedValues)
                attributes[attributeId] = value;
        double Attribute(string name) => statics.AttributeId(name) is { } id && attributes is not null && attributes.TryGetValue(id, out var value) ? value : 0;
        var shieldCapacity = Attribute("shieldCapacity");
        var armorHp = Attribute("armorHP");
        var structureHp = Attribute("hp");

        ShipCondition? ship = null;
        RepairRules.Health health;
        if (type.CategoryId == CategoryShip)
        {
            ship = await conditions.ShipConditionAsync(connection, transaction, item.Id, cancellationToken).ConfigureAwait(false);
            health = new RepairRules.Health(shieldCapacity, armorHp, structureHp, ship.ShieldCharge, ship.ArmorDamage, ship.Damage);
        }
        else
        {
            var module = moduleCondition ?? (await conditions.ModuleConditionsAsync(connection, transaction, [item.Id], cancellationToken).ConfigureAwait(false))
                .GetValueOrDefault(item.Id, ModuleCondition.Untouched);
            health = new RepairRules.Health(shieldCapacity, armorHp, structureHp, module.ShieldCharge, module.ArmorDamage, module.Damage);
        }
        var price = (await prices.GetAsync([item.TypeId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(item.TypeId);
        var baseUnitCost = RepairRules.UnitCost(price, health.MaxHealth);
        return new Quoted(item, type.GroupId, type.CategoryId, health, baseUnitCost, isStructure ? 0 : baseUnitCost, 0, ship);
    }

    /// <summary>The quote rows of a requested item: the item itself, or for a ship in the hangar the ship with its fitted and repairable drone-bay items.</summary>
    private async Task<IReadOnlyList<Quoted>> QuoteGroupAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item item, long character, bool isStructure, CancellationToken cancellationToken)
    {
        var own = await QuoteRowAsync(connection, transaction, item, cancellationToken, isStructure).ConfigureAwait(false);
        var rows = new List<Quoted> { own };
        if (own.CategoryId == CategoryShip && item.Flag == FlagHangar)
        {
            var children = new List<(Item Item, bool IsShip)>();
            foreach (var inside in await items.InLocationAsync(item.Id, character, cancellationToken).ConfigureAwait(false))
            {
                if (!(IsFittedFlag(inside.Flag) || inside.Flag == FlagDroneBay)) continue;
                var type = await types.GetAsync(inside.TypeId, cancellationToken).ConfigureAwait(false);
                if (type is null || !IsRepairableType(type.GroupId, type.CategoryId) || !inside.Singleton) continue;
                children.Add((inside, type.CategoryId == CategoryShip));
            }
            var moduleConditions = await conditions.ModuleConditionsAsync(connection, transaction,
                children.Where(child => !child.IsShip).Select(child => child.Item.Id), cancellationToken).ConfigureAwait(false);
            foreach (var (child, isShip) in children)
            {
                var condition = isShip ? null : moduleConditions.GetValueOrDefault(child.Id, ModuleCondition.Untouched);
                rows.Add(await QuoteRowAsync(connection, transaction, child, cancellationToken, isStructure, condition).ConfigureAwait(false));
            }
        }
        return rows;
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
        ("structureTaxRate", new PyReal(quoted.StructureTaxRate)),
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

    private static IReadOnlyList<long> ItemIdsOf(PyValue value, bool enforceMutationLimit)
    {
        var isSet = value is PyObjectEx ex
            && ex.Header is PyTuple { Items.Count: 2 } header
            && header.Items[0] is PyToken { Value: "__builtin__.set" }
            && header.Items[1] is PyTuple { Items.Count: 1 } payload
            && payload.Items[0] is PyList;
        if (value is not (PyList or PyTuple) && !isSet)
            throw MachoErrors.ThrowUserError("REPAIR_ITEM_LIST_INVALID");

        var raw = ArgsOf(value);
        if (enforceMutationLimit)
        {
            var bounded = raw.Take(MaxRepairMutationItemIds + 1).ToArray();
            if (bounded.Length > MaxRepairMutationItemIds)
                throw MachoErrors.ThrowUserError("REPAIR_BULK_LIMIT_EXCEEDED");
            raw = bounded;
        }

        var ids = new List<long>();
        var seen = new HashSet<long>();
        foreach (var item in raw)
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
