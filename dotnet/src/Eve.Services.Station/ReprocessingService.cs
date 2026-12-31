using System.Collections.Concurrent;
using System.Globalization;
using Eve.Inventory;
using Eve.Macho;
using Eve.Market;
using Eve.Marshal;
using Eve.Relations;
using Eve.Sde;
using Eve.Services.Core;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Skills;
using Eve.Structures;
using Eve.Universe;
using Eve.Wallet;
using Eve.Characters;
using Eve.Corporations;
using Eve.Dogma;
using Npgsql;

namespace Eve.Services.Station;

/// <summary>The static data a reprocessing quote reads, as the SDE holds it.</summary>
public sealed record ReprocessingTypeInfo(int TypeId, int PortionSize, int ReprocessingSkillType, IReadOnlyList<ReprocessingRules.Material> Materials)
{
    public ReprocessingRules.RangedMaterial? RangedOutput { get; init; }
}

public interface IReprocessingData
{
    Task<IReadOnlyDictionary<int, ReprocessingTypeInfo>> TypesAsync(IReadOnlyCollection<int> typeIds, CancellationToken cancellationToken);
    /// <summary>The percentage per level of each skill (its <c>refiningYieldMutator</c>).</summary>
    Task<IReadOnlyDictionary<int, double>> PercentagePerLevelAsync(IReadOnlyCollection<int> skillTypeIds, CancellationToken cancellationToken);
    /// <summary>The adjusted price of each type, where the static data has a market price table; a type without one is not in the result.</summary>
    Task<IReadOnlyDictionary<int, double>> AdjustedPricesAsync(IReadOnlyCollection<int> typeIds, CancellationToken cancellationToken);
    /// <summary>The efficiency of an NPC station (its <c>reprocessingEfficiency</c>).</summary>
    Task<double> StationEfficiencyAsync(long stationId, CancellationToken cancellationToken);
}

/// <summary>The reprocessing data: the static data (<c>typeMaterials</c>, <c>types</c>, <c>typeDogma</c>, <c>npcStations</c>) and the ESI adjusted prices.</summary>
public sealed class SdeReprocessingData(SdeReader sde, Eve.Market.AdjustedPriceCache prices) : IReprocessingData
{
    public async Task<IReadOnlyDictionary<int, ReprocessingTypeInfo>> TypesAsync(IReadOnlyCollection<int> typeIds, CancellationToken cancellationToken)
    {
        var keys = typeIds.Distinct().Select(id => (long)id).ToList();
        var materialRows = await sde.ReadAsync("typeMaterials", keys, cancellationToken);
        var materials = materialRows.ToDictionary(row => (int)row.Key);
        var portions = (await sde.ReadAsync("types", keys, cancellationToken))
            .ToDictionary(row => (int)row.Key, row => row.Doc.TryGetProperty("portionSize", out var size) && size.ValueKind == System.Text.Json.JsonValueKind.Number ? size.GetInt32() : 1);
        var skills = await DogmaValuesAsync(keys, ReprocessingRules.ReprocessingSkillTypeAttribute, cancellationToken);
        var result = new Dictionary<int, ReprocessingTypeInfo>();
        foreach (var id in typeIds.Distinct())
        {
            var skill = skills.TryGetValue(id, out var value) ? (int)value : 0;
            var row = materials.GetValueOrDefault(id);
            result[id] = new ReprocessingTypeInfo(id, portions.GetValueOrDefault(id, 1), skill,
                row is not null && row.Doc.TryGetProperty("materials", out var list)
                    ? list.EnumerateArray().Select(m => new ReprocessingRules.Material(m.GetProperty("materialTypeID").GetInt32(), m.GetProperty("quantity").GetInt64())).ToList()
                    : []) { RangedOutput = row is null ? null : ReadRangedOutput(row.Doc) };
        }
        return result;
    }

    internal static ReprocessingRules.RangedMaterial? ReadRangedOutput(System.Text.Json.JsonElement row)
    {
        // The SDE omits the relative probabilities required to choose between multiple outputs.
        if (!row.TryGetProperty("randomizedMaterials", out var list) || list.GetArrayLength() != 1) return null;
        var output = list[0];
        return new(output.GetProperty("materialTypeID").GetInt32(), output.GetProperty("quantityMin").GetInt32(), output.GetProperty("quantityMax").GetInt32());
    }

    public async Task<IReadOnlyDictionary<int, double>> PercentagePerLevelAsync(IReadOnlyCollection<int> skillTypeIds, CancellationToken cancellationToken) =>
        await DogmaValuesAsync(skillTypeIds.Distinct().Select(id => (long)id).ToList(), ReprocessingRules.RefiningYieldMutatorAttribute, cancellationToken);

    public async Task<IReadOnlyDictionary<int, double>> AdjustedPricesAsync(IReadOnlyCollection<int> typeIds, CancellationToken cancellationToken) =>
        await prices.GetAsync(typeIds, cancellationToken);

    public async Task<double> StationEfficiencyAsync(long stationId, CancellationToken cancellationToken)
    {
        foreach (var row in await sde.ReadAsync("npcStations", [stationId], cancellationToken))
        {
            if (row.Doc.TryGetProperty("reprocessingEfficiency", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number)
                return value.GetDouble();
        }
        return ReprocessingRules.DefaultStationEfficiency;
    }

    /// <summary>The value of one dogma attribute of each type, where the type has it.</summary>
    private async Task<Dictionary<int, double>> DogmaValuesAsync(IReadOnlyCollection<long> typeIds, int attributeId, CancellationToken cancellationToken)
    {
        var values = new Dictionary<int, double>();
        foreach (var row in await sde.ReadAsync("typeDogma", typeIds, cancellationToken))
        {
            if (!row.Doc.TryGetProperty("dogmaAttributes", out var attributes)) continue;
            foreach (var attribute in attributes.EnumerateArray())
            {
                if (attribute.GetProperty("attributeID").GetInt32() == attributeId)
                {
                    values[(int)row.Key] = attribute.GetProperty("value").GetDouble();
                    break;
                }
            }
        }
        return values;
    }
}

/// <summary>
/// The reprocessing plant of a station or structure (<c>reprocessingSvc</c>): the client binds it for the facility it is docked in, asks for
/// the quotes of accessible items there, and reprocesses them. Station and structure yields and taxes use their authoritative data and the
/// formulas in <see cref="ReprocessingRules"/>. A stack too large for the client is split into chunks the reference way. The consumption,
/// outputs and tax are one PostgreSQL transaction; notices go out after the commit.
/// </summary>
[Service("reprocessingSvc")]
public sealed partial class ReprocessingService(NpgsqlDataSource source, PgItemStore items, ItemTypeCatalog types, StationCatalog stations, IReprocessingData data,
    RelationStore relations, PgSkillStore skills, WalletTransactions wallets, PgWalletStore balances, PgCharacterStore characters, DogmaStatic statics,
    Func<long> nowUnixMs, CorporationStore? corporations = null, CorporationOfficeStore? offices = null, StructureStore? structures = null,
    Func<long, long, CancellationToken, ValueTask<bool>>? structureReprocessingAccess = null, SolarSystemCatalog? solarSystems = null,
    Func<long, long, CancellationToken, ValueTask<double?>>? structureTaxPercent = null, CharacterShips? ships = null,
    Func<IReadOnlyList<ItemChanged>, ClientSession, Task>? notifyInventoryObservers = null,
    ExpertSystems? expertSystems = null) : IBoundObjectReleaseHandler
{
    private const int IskAccount = 1000;
    private const int ImplantFirstFlag = 89;
    private const int ImplantLastFlag = 98;
    private const int MaxLocationDepth = 8;
    private const int CorporationTransactionTaxRefType = 54;
    private const int StructureRigFirstFlag = 92;
    private const int StructureRigLastFlag = 99;
    private const int StructureRigSizeAttribute = 1547;
    private const int RefiningYieldMultiplierAttribute = 717;
    private const int HighSecurityRigMultiplierAttribute = 2355;
    private const int LowSecurityRigMultiplierAttribute = 2356;
    private const int NullSecurityRigMultiplierAttribute = 2357;
    private const int StructureReprocessingYieldBonusAttribute = 2722;
    private const int AsteroidOreRigEffect = 6674;
    private const int MoonOreRigEffect = 6675;
    private const int IceRigEffect = 6678;
    private const int CompressedGasGroup = 4168;

    private readonly record struct QuotedTerms(long Quantity, decimal Cost);

    private sealed record BoundFacility(long Id, bool IsStructure, long SessionId, long CharacterId)
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Dictionary<long, QuotedTerms> Quotes { get; } = [];
    }

    /// <summary>The ESI wallet ref type <c>reprocessing_tax</c> (CCP eve-glue, <c>JournalRefTypeEnumV2</c>).</summary>
    public const int ReprocessingTaxRefType = 127;

    private readonly ConcurrentDictionary<string, BoundFacility> _bound = new(StringComparer.Ordinal);

    public void OnBoundObjectReleased(string oid, ClientSession? session) => _bound.TryRemove(oid, out _);

    /// <summary>The station or structure the call is bound to, after checking its live service and the caller's access.</summary>
    private async Task<BoundFacility> BoundFacilityAsync(ServiceCall call)
    {
        if (call.BoundObjectId is not { } oid || !_bound.TryGetValue(oid, out var facility)
            || call.Session.SessionId != facility.SessionId || CharacterOf(call.Session) != facility.CharacterId
            || call.Session.DockedLocationId != facility.Id)
            throw Notify("The reprocessing plant is not available from here.");
        if (!facility.IsStructure)
        {
            if (stations.Get(facility.Id) is null)
                throw Notify("The reprocessing plant is not available from here.");
            return facility;
        }

        if (structures is null || structureReprocessingAccess is null)
            throw ReprocessingDenied(null);
        var structure = await structures.GetAsync(facility.Id, call.Cancellation).ConfigureAwait(false);
        var services = structure is null
            ? new Dictionary<int, int>()
            : await ReadStructureServicesAsync(facility.Id, call.Cancellation).ConfigureAwait(false);
        if (structure is null || !structure.Snapshot.CoreInstalled || structure.Snapshot.DestroyedMs != 0
            || services.GetValueOrDefault(StructureServiceIds.Reprocessing) != ServiceState.Online
            || !await structureReprocessingAccess(CharacterOf(call.Session), facility.Id, call.Cancellation).ConfigureAwait(false))
            throw ReprocessingDenied(structure);
        return facility;
    }

    private static MachoWrappedException ReprocessingDenied(StructureRecord? structure) => MachoErrors.ThrowUserError(
        "StructureReprocessingDenied", ("structureName", new PyStr(structure?.Name ?? "this structure")));

    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    /// <summary><c>MachoBindObject(locationID, (method, args, kwargs))</c>: binds the plant of the station or structure the client is docked in.</summary>
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var parameters = call.Arg(0) switch { PyTuple t when t.Items.Count > 0 => t.Items[0], PyList l when l.Items.Count > 0 => l.Items[0], var other => other };
        if (IdOf(parameters) is not { } facilityId || call.Session.DockedLocationId != facilityId)
            throw Notify("Reprocessing is available in the station or structure you are docked in.");
        var station = stations.Get(facilityId);
        var isStructure = station is null;
        if (isStructure)
        {
            if (structures is null || structureReprocessingAccess is null)
                throw ReprocessingDenied(null);
            var structure = await structures.GetAsync(facilityId, call.Cancellation).ConfigureAwait(false);
            var services = structure is null
                ? new Dictionary<int, int>()
                : await ReadStructureServicesAsync(facilityId, call.Cancellation).ConfigureAwait(false);
            if (structure is null || !structure.Snapshot.CoreInstalled || structure.Snapshot.DestroyedMs != 0
                || services.GetValueOrDefault(StructureServiceIds.Reprocessing) != ServiceState.Online
                || !await structureReprocessingAccess(CharacterOf(call.Session), facilityId, call.Cancellation).ConfigureAwait(false))
                throw ReprocessingDenied(structure);
        }
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        _bound[oid] = new BoundFacility(facilityId, isStructure, call.Session.SessionId, CharacterOf(call.Session));
        var bound = new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid), new PyLong(Py.FileTimeFromUnixMs(nowUnixMs())))));
        PyValue result = PyNone.Instance;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && Eve.Macho.JsSemantics.StringValue(nested.Items[0]) is { } method)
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

    /// <summary>
    /// <c>GetQuotes(itemIDs, activeShipID)</c>: the facility tax, the facility's efficiency per type, and the quote of each item. A stack too
    /// large for the client is quoted as the sum of its chunks. The answer is <c>[tax, {typeID: efficiency}, {itemID: quote}]</c>.
    /// </summary>
    [Method("GetQuotes")]
    public async ValueTask<PyValue> GetQuotes(ServiceCall call)
    {
        var facility = await BoundFacilityAsync(call).ConfigureAwait(false);
        await facility.Gate.WaitAsync(call.Cancellation).ConfigureAwait(false);
        try
        {
            await using var connection = await source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
            // The client sends a dictionary of DBRows keyed by item ID. Plan from the stored items.
            var requested = QuoteItemIdsOf(call.Arg(0));
            var plan = await PlanAsync(connection, transaction, call.Session, facility, requested, call.Cancellation, forUpdate: false).ConfigureAwait(false);
            var efficiencies = new List<KeyValuePair<PyValue, PyValue>> { new(PyNone.Instance, new PyReal(plan.DefaultEfficiency)) };
            foreach (var (typeId, efficiency) in plan.Efficiencies)
                efficiencies.Add(new(new PyInt(typeId), new PyReal(efficiency)));
            var quotes = plan.Lines.Select(l => new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(l.Item.Id), QuoteValue(l.Quote)));
            var reply = new PyList([new PyReal(plan.FacilityTax), new PyDict(efficiencies), new PyDict([.. quotes])]);

            facility.Quotes.Clear();
            foreach (var id in requested)
                facility.Quotes[id] = default;
            foreach (var (item, quote) in plan.Lines)
                facility.Quotes[item.Id] = new(quote.QuantityToProcess, MarketRules.ToWalletAmount(quote.TotalIskCost));
            return reply;
        }
        finally
        {
            facility.Gate.Release();
        }
    }

    [Method("Reprocess")]
    public async ValueTask<PyValue> Reprocess(ServiceCall call)
    {
        var facility = await BoundFacilityAsync(call).ConfigureAwait(false);
        await facility.Gate.WaitAsync(call.Cancellation).ConfigureAwait(false);
        try
        {
            return await ReprocessAsync(call, facility).ConfigureAwait(false);
        }
        finally
        {
            facility.Gate.Release();
        }
    }

    private async Task<PyValue> ReprocessAsync(ServiceCall call, BoundFacility facility)
    {
        var station = facility.Id;
        var character = CharacterOf(call.Session);
        var requestedOwner = IdOf(call.Arg(2)) ?? 0;
        if (requestedOwner < 0)
            throw Notify("Invalid reprocessing output owner.");
        var requestedSourceLocation = IdOf(call.Arg(1)) ?? 0;
        if (requestedSourceLocation < 0) throw Notify("Invalid reprocessing source location.");
        var requestedLocation = IdOf(call.Arg(3));
        var requestedFlag = IdOf(call.Arg(4));
        if (requestedOwner == 0 || requestedOwner == character)
        {
            if (requestedLocation is null && requestedFlag is not null
                || requestedLocation == station && requestedFlag is { } flag && flag != (long)ItemFlags.Hangar
                || requestedLocation is { } location && location != station && location != requestedSourceLocation)
                throw Notify("The selected output location cannot receive reprocessing output.");
        }

        await using var connection = await source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        // Serialize same-location cargo output with regular inventory moves before locking the inputs.
        if (ships is not null && requestedSourceLocation != station && requestedLocation != station
            && (requestedOwner == 0 || requestedOwner == character))
            await CharacterShips.LockInventoryAsync(connection, transaction, character, call.Cancellation).ConfigureAwait(false);
        var plan = await PlanAsync(connection, transaction, call.Session, facility, ItemIdsOf(call.Arg(0)), call.Cancellation, sourceLocationId: requestedSourceLocation).ConfigureAwait(false);
        if (plan.Lines.Count == 0)
        {
            await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
            return new PyList([new PyList([]), new PyDict([])]);
        }
        decimal quotedCost = 0, currentCost = 0;
        foreach (var (item, quote) in plan.Lines)
        {
            if (!facility.Quotes.TryGetValue(item.Id, out var terms)) continue;
            quotedCost += terms.Cost;
            currentCost += MarketRules.ToWalletAmount(quote.TotalIskCost);
        }
        if (currentCost > quotedCost)
            throw Notify("The reprocessing cost has increased. Reopen the reprocessing window to review a new quote.");

        // where the yield goes: the sample item's place by default, else a place of the caller's in this station
        var sample = plan.Lines[0].Item;
        var outputOwner = requestedOwner != 0 ? requestedOwner : requestedLocation == station ? character : sample.OwnerId;
        if (outputOwner == character && requestedLocation is { } personalLocation && personalLocation != station
            && (sample.OwnerId != character || sample.LocationId != personalLocation || sample.Flag != requestedFlag))
            throw Notify("The selected output location cannot receive reprocessing output.");
        var outputLocation = requestedLocation ?? sample.LocationId;
        var outputFlag = (int)(requestedFlag ?? (requestedLocation is null ? sample.Flag : ItemFlags.Hangar));
        CorporationOffice? outputOffice = null;
        Item? outputPlace = null;
        if (outputOwner != character)
        {
            if (corporations is null || offices is null || plan.InputOffice?.CorporationId != outputOwner)
                throw Notify("The selected output location cannot receive reprocessing output.");
            outputOffice = await offices.GetAsync(connection, transaction, outputOwner, station, forUpdate: true,
                cancellationToken: call.Cancellation).ConfigureAwait(false);
            if (outputOffice is null)
                throw Notify("The selected output location cannot receive reprocessing output.");
            if (outputOffice.HoldsLocation(outputLocation))
            {
                if (outputFlag is < 115 or > 121 ||
                    !await corporations.HasHangarAccessAsync(connection, transaction, character, outputOwner, station, outputFlag,
                        take: false, token: call.Cancellation).ConfigureAwait(false))
                    throw Notify("The selected output location cannot receive reprocessing output.");
                outputLocation = outputOffice.HangarLocationId;
            }
            else
            {
                if (outputLocation != sample.LocationId || outputFlag != sample.Flag || sample.OwnerId != outputOwner ||
                    await items.LockAndGetAsync(connection, transaction, outputLocation, call.Cancellation).ConfigureAwait(false) is not { } place ||
                    !await RootAtFacilityAsync(connection, transaction, place, station, character, outputOwner, outputOffice, null, call.Cancellation).ConfigureAwait(false))
                    throw Notify("The selected output location cannot receive reprocessing output.");
                outputPlace = place;
            }
        }
        else if (outputLocation != station)
        {
            if (await items.LockAndGetAsync(connection, transaction, outputLocation, call.Cancellation).ConfigureAwait(false) is not { } place
                || !await RootAtFacilityAsync(connection, transaction, place, facility.Id, character, 0, null, null, call.Cancellation).ConfigureAwait(false))
                throw Notify("The selected output location cannot receive reprocessing output.");
            outputPlace = place;
        }

        var contents = await LockConsumedContentsAsync(connection, transaction, plan, outputLocation, call.Cancellation).ConfigureAwait(false);
        var created = new List<Item>();
        var splitRoots = new List<(Item Before, Item Root)>();
        var lines = new List<(Item Item, ReprocessingRules.Quote Quote)>(plan.Lines.Count);
        var splitLines = new List<(Item Item, ReprocessingRules.Quote Quote)>();
        foreach (var (item, quote) in plan.Lines)
        {
            if (!plan.Oversized.TryGetValue(item.Id, out var parts))
            {
                lines.Add((item, quote));
                continue;
            }

            var root = item with { Quantity = parts[0].QuantityToProcess + quote.LeftOvers };
            splitRoots.Add((item, root));
            lines.Add((root, parts[0] with { LeftOvers = quote.LeftOvers }));
            foreach (var part in parts.Skip(1))
            {
                var quantity = part.QuantityToProcess;
                var id = await items.CreateAsync(connection, transaction, new NewItem(item.TypeId, item.OwnerId, item.LocationId, item.Flag, quantity), call.Cancellation).ConfigureAwait(false);
                var chunk = new Item(id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, quantity, false, null);
                created.Add(chunk);
                splitLines.Add((chunk, part with { ItemId = id }));
            }
        }

        var processed = new List<long>();
        var notices = new List<(Item Before, Item After)>();
        foreach (var (item, quote) in lines.Concat(splitLines))
        {
            processed.Add(item.Id);
            var consumedWithParent = contents.Remove(item.Id);
            if (quote.LeftOvers > 0 && !consumedWithParent)
            {
                await items.SetQuantityAsync(connection, transaction, item.Id, quote.LeftOvers, call.Cancellation).ConfigureAwait(false);
                notices.Add((item, item with { Quantity = quote.LeftOvers }));
            }
            else
            {
                await items.DeleteAsync(connection, transaction, item.Id, call.Cancellation).ConfigureAwait(false);
                notices.Add((item, item with { Quantity = 0 }));
            }
        }

        foreach (var child in contents.Values)
        {
            await items.DeleteAsync(connection, transaction, child.Id, call.Cancellation).ConfigureAwait(false);
            if (child.OwnerId == character || child.OwnerId == sample.OwnerId)
                notices.Add((child, child with { Quantity = 0 }));
        }

        var outputs = new SortedDictionary<int, long>();
        foreach (var (_, quote) in plan.Lines)
        {
            if (quote.RangedOutput is { } ranged)
            {
                var quantity = ranged.Yield(quote.Portions, quote.Efficiency, Random.Shared);
                if (quantity > 0) outputs[ranged.TypeId] = outputs.GetValueOrDefault(ranged.TypeId) + quantity;
            }
            foreach (var recoverable in quote.Recoverables.Where(r => r.Client > 0))
                outputs[recoverable.TypeId] = outputs.GetValueOrDefault(recoverable.TypeId) + recoverable.Client;
        }

        if (ships is not null && outputPlace is not null && outputs.Count > 0 &&
            await ships.CheckReprocessingOutputAsync(connection, transaction, outputPlace, outputFlag, outputs, call.Cancellation).ConfigureAwait(false) is { } refusal)
            throw ShipErrors.Of(refusal, statics);

        var now = nowUnixMs();
        var operation = $"reprocess:{Guid.NewGuid():N}";
        var totalCost = plan.TotalCost;
        if (totalCost > 0)
        {
            try
            {
                await wallets.AdjustAsync(connection, transaction, character, -totalCost, plan.TaxRecipient, ReprocessingTaxRefType,
                    "Reprocessing tax", now, operation + ":tax", call.Cancellation, referenceId: facility.Id).ConfigureAwait(false);
                if (facility.IsStructure)
                {
                    await wallets.AdjustAsync(connection, transaction, new WalletAccount(plan.TaxRecipient, IskAccount), totalCost,
                        character, CorporationTransactionTaxRefType, "Reprocessing tax income", now, operation + ":owner-credit",
                        "reprocessing-owner-credit", call.Cancellation, facility.Id).ConfigureAwait(false);
                }
            }
            catch (InsufficientFundsException error)
            {
                throw MachoErrors.ThrowUserError("NotEnoughMoney",
                    ("amount", new PyReal((double)totalCost)),
                    ("balance", new PyReal((double)(error.AvailableBalance ?? 0m))));
            }
        }

        var yielded = new List<Item>();
        foreach (var (typeId, quantity) in outputs)
        {
            // a yield above the client's stack limit is held as several stacks, each within it
            for (var remaining = quantity; remaining > 0;)
            {
                var stack = Math.Min(remaining, ReprocessingRules.ClientInventoryStackLimit);
                var id = await items.CreateAsync(connection, transaction, new NewItem(typeId, outputOwner, outputLocation, outputFlag, stack), call.Cancellation).ConfigureAwait(false);
                yielded.Add(new Item(id, typeId, outputOwner, outputLocation, outputFlag, stack, false, null));
                remaining -= stack;
            }
        }

        await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
        foreach (var (item, _) in plan.Lines)
        {
            if (facility.Quotes.ContainsKey(item.Id))
                facility.Quotes[item.Id] = default;
        }
        if (totalCost > 0)
        {
            if (await balances.GetAsync(character, call.Cancellation).ConfigureAwait(false) is { } balance)
                wallets.AnnounceCommitted(new WalletBalanceChange(character, IskAccount, balance.Isk));
            if (facility.IsStructure && await wallets.AccountBalanceAsync(new WalletAccount(plan.TaxRecipient, IskAccount), call.Cancellation).ConfigureAwait(false) is { } corporationBalance)
                wallets.AnnounceCommitted(new WalletBalanceChange(plan.TaxRecipient, IskAccount, corporationBalance));
        }
        foreach (var item in created)
            await NotifyItemAsync(call.Session, item with { Quantity = 0 }, item, call.Cancellation, plan.InputOffice).ConfigureAwait(false);
        foreach (var (beforeRoot, root) in splitRoots)
            await NotifyItemAsync(call.Session, beforeRoot, root, call.Cancellation, plan.InputOffice).ConfigureAwait(false);
        foreach (var (beforeItem, afterItem) in notices)
            await NotifyItemAsync(call.Session, beforeItem, afterItem, call.Cancellation, plan.InputOffice).ConfigureAwait(false);
        foreach (var item in yielded)
            await NotifyItemAsync(call.Session, item with { Quantity = 0 }, item, call.Cancellation, outputOffice).ConfigureAwait(false);

        if (notifyInventoryObservers is not null && (plan.InputOffice is not null || outputOffice is not null))
        {
            var splitBefore = splitRoots.ToDictionary(split => split.Before.Id, split => split.Before);
            var transientIds = created.Select(item => item.Id).ToHashSet();
            List<ItemChanged> changes = [];
            foreach (var (before, after) in notices)
            {
                var original = splitBefore.GetValueOrDefault(before.Id, before);
                if (!transientIds.Contains(before.Id) && plan.InputOffice is { } inputOffice && original.OwnerId == inputOffice.CorporationId
                    && IsOfficeRoot(inputOffice, original.LocationId) && ItemFlags.IsCorporationHangar(original.Flag))
                    changes.Add(new(after, original.LocationId, original.Flag, original.Quantity));
            }
            if (outputOffice is not null)
                changes.AddRange(yielded.Select(item => new ItemChanged(item, 0, item.Flag, 0)));
            if (changes.Count > 0)
            {
                await statics.EnsureTypesAsync(changes.Select(change => change.After.TypeId), call.Cancellation).ConfigureAwait(false);
                await notifyInventoryObservers(changes, call.Session).ConfigureAwait(false);
            }
        }

        var outputByType = outputs.Select(pair => new KeyValuePair<PyValue, PyValue>(new PyInt(pair.Key), new PyLong(pair.Value)));
        return new PyList([new PyList([.. processed.Select(id => (PyValue)new PyLong(id))]), new PyDict([.. outputByType])]);
    }

    private sealed record Plan(double FacilityTax, double DefaultEfficiency, long TaxRecipient, CorporationOffice? InputOffice,
        IReadOnlyDictionary<int, double> Efficiencies, IReadOnlyList<(Item Item, ReprocessingRules.Quote Quote)> Lines,
        IReadOnlyDictionary<long, IReadOnlyList<ReprocessingRules.Quote>> Oversized)
    {
        public decimal TotalCost => Lines.Sum(l => MarketRules.ToWalletAmount(l.Quote.TotalIskCost));
    }

    private async Task<Dictionary<long, Item>> LockConsumedContentsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Plan plan, long outputLocation, CancellationToken cancellationToken)
    {
        // Read each level under locks before changing quantities, so selected cargo is only changed once.
        var seen = plan.Lines.Where(line => line.Quote.LeftOvers == 0).Select(line => line.Item.Id).ToHashSet();
        var parents = seen.ToArray();
        var contents = new Dictionary<long, Item>();
        while (parents.Length > 0)
        {
            if (seen.Contains(outputLocation)) throw Notify("Choose an output place that is not being reprocessed.");
            var children = await items.LockContentsAsync(connection, transaction, parents, cancellationToken).ConfigureAwait(false);
            var next = new List<long>();
            foreach (var child in children)
            {
                if (!seen.Add(child.Id)) continue;
                contents.Add(child.Id, child);
                next.Add(child.Id);
            }
            parents = next.ToArray();
        }
        return contents;
    }

    /// <summary>
    /// The quotes of items the caller may take and which are rooted at this facility (personal hangars, corporation offices, containers,
    /// and ship cargo), not the ship the caller flies. Only execution locks the inputs and their locations.
    /// </summary>
    private async Task<Plan> PlanAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ClientSession session, BoundFacility facility, long[] itemIds,
        CancellationToken cancellationToken, long sourceLocationId = 0, bool forUpdate = true)
    {
        var character = CharacterOf(session);
        if (character <= 0) throw Notify("Only a character can reprocess.");
        var characterInfo = await characters.GetAsync(character, cancellationToken).ConfigureAwait(false);
        var activeShip = characterInfo?.ShipId ?? 0;
        var corporationId = characterInfo?.CorporationId ?? 0;
        var office = corporationId > 0 && offices is not null
            ? await offices.GetAsync(connection, transaction, corporationId, facility.Id, cancellationToken: cancellationToken).ConfigureAwait(false)
            : null;
        var structure = facility.IsStructure
            ? await structures!.GetAsync(connection, transaction, facility.Id, forUpdate, cancellationToken).ConfigureAwait(false)
            : null;
        if (facility.IsStructure && (structure is null || !structure.Snapshot.CoreInstalled || structure.Snapshot.DestroyedMs != 0))
            throw ReprocessingDenied(structure);
        if (facility.IsStructure &&
            (await structures!.ServicesAsync(connection, transaction, facility.Id, cancellationToken).ConfigureAwait(false))
                .GetValueOrDefault(StructureServiceIds.Reprocessing) != ServiceState.Online)
            throw ReprocessingDenied(structure);
        var station = facility.IsStructure ? null : stations.Get(facility.Id);
        if (!facility.IsStructure && station is null)
            throw Notify("Reprocessing is available in the station you are docked in.");

        var eligible = new List<Item>();
        var corporationTakeAccess = new Dictionary<int, bool>();
        if (activeShip > 0 && itemIds.Contains(activeShip)) throw MachoErrors.ThrowUserError("CannotReprocessActive");
        var rows = (await items.GetManyAsync(connection, transaction, itemIds, forUpdate, cancellationToken).ConfigureAwait(false)).ToDictionary(i => i.Id);
        var parents = new Dictionary<long, Item?>();
        // Read/lock in id order but preserve the selection order for the default output location and the reply.
        foreach (var id in itemIds)
        {
            if (rows.TryGetValue(id, out var item)
                && (ReprocessingRules.MatchesSourceLocation(sourceLocationId, item.LocationId) ||
                    office is not null && item.OwnerId == corporationId && item.Flag is >= 115 and <= 121 &&
                    IsOfficeRoot(office, sourceLocationId) && IsOfficeRoot(office, item.LocationId))
                && await RootAtFacilityAsync(connection, transaction, item, facility.Id, character, corporationId, office, corporationTakeAccess, cancellationToken, forUpdate, parents).ConfigureAwait(false))
                eligible.Add(item);
        }

        var typeIds = eligible.Select(i => i.TypeId).Distinct().ToList();
        var typeInfo = await data.TypesAsync(typeIds, cancellationToken).ConfigureAwait(false);
        var catalogTypes = await types.GetAsync(typeIds, cancellationToken).ConfigureAwait(false);
        var materialTypes = typeInfo.Values.SelectMany(t => t.Materials.Select(m => m.TypeId))
            .Concat(typeInfo.Values.Select(t => t.RangedOutput).OfType<ReprocessingRules.RangedMaterial>().Select(m => m.TypeId)).Distinct().ToList();
        var skillIds = new HashSet<int> { ReprocessingRules.ReprocessingSkill, ReprocessingRules.ReprocessingEfficiencySkill, ReprocessingRules.ScrapmetalProcessingSkill };
        foreach (var info in typeInfo.Values.Where(t => t.ReprocessingSkillType > 0)) skillIds.Add(info.ReprocessingSkillType);
        var percentages = await data.PercentagePerLevelAsync(skillIds.ToList(), cancellationToken).ConfigureAwait(false);
        var levels = new Dictionary<int, int>();
        foreach (var skill in skillIds) levels[skill] = await skills.LevelAsync(connection, transaction, character, skill, cancellationToken).ConfigureAwait(false);
        decimal Multiplier(int skill) => ReprocessingRules.SkillMultiplier(levels[skill], percentages.GetValueOrDefault(skill));
        var implantBonus = await ImplantMultiplierAsync(connection, transaction, character, cancellationToken).ConfigureAwait(false);

        var defaultEfficiency = facility.IsStructure ? ReprocessingRules.DefaultStationEfficiency
            : await data.StationEfficiencyAsync(facility.Id, cancellationToken).ConfigureAwait(false);
        var taxRate = facility.IsStructure
            ? (structureTaxPercent is not null &&
                await structureTaxPercent(character, facility.Id, cancellationToken).ConfigureAwait(false) is { } percent
                    ? Math.Clamp(percent / 100d, 0, 1)
                    : StructureTaxRate(structure!))
            : ReprocessingRules.StationTax(station!.ReprocessingStationsTake,
                await StandingForTaxAsync(connection, transaction, character, station, cancellationToken).ConfigureAwait(false));
        var taxRecipient = facility.IsStructure ? structure!.OwnerCorporationId : station!.OwnerId;
        IReadOnlyList<Item> structureRigs = [];
        if (facility.IsStructure)
        {
            structureRigs = await items.InLocationFlagRangeAsync(connection, transaction, facility.Id, structure!.OwnerCorporationId,
                StructureRigFirstFlag, StructureRigLastFlag, forUpdate, cancellationToken).ConfigureAwait(false);
            await statics.EnsureTypesAsync([structure.TypeId, .. structureRigs.Select(rig => rig.TypeId)], cancellationToken).ConfigureAwait(false);
        }
        var prices = await data.AdjustedPricesAsync(materialTypes, cancellationToken).ConfigureAwait(false);

        var lines = new List<(Item, ReprocessingRules.Quote)>();
        var efficiencies = new Dictionary<int, double>();
        var yieldByType = new Dictionary<int, decimal>();
        var oversized = new Dictionary<long, IReadOnlyList<ReprocessingRules.Quote>>();
        foreach (var item in eligible)
        {
            if (!typeInfo.TryGetValue(item.TypeId, out var info) || (info.Materials.Count == 0 && info.RangedOutput is null)) continue;
            if (info.Materials.Count > 0 && catalogTypes.GetValueOrDefault(item.TypeId)?.GroupId == CompressedGasGroup) continue;
            if (!yieldByType.TryGetValue(item.TypeId, out var efficiency))
            {
                var facilityEfficiency = facility.IsStructure
                    ? await StructureEfficiencyAsync(structure!, structureRigs, info, cancellationToken).ConfigureAwait(false)
                    : (decimal)defaultEfficiency;
                efficiencies[item.TypeId] = (double)facilityEfficiency;
                var characterMultiplier = info.ReprocessingSkillType > 0
                    ? Multiplier(ReprocessingRules.ReprocessingSkill) * Multiplier(ReprocessingRules.ReprocessingEfficiencySkill) * Multiplier(info.ReprocessingSkillType) * implantBonus
                    : Multiplier(ReprocessingRules.ScrapmetalProcessingSkill);
                yieldByType[item.TypeId] = efficiency = ReprocessingRules.Efficiency(facilityEfficiency, characterMultiplier);
            }
            var quantity = forUpdate && facility.Quotes.TryGetValue(item.Id, out var terms)
                ? Math.Min(item.Quantity, terms.Quantity)
                : item.Quantity;
            ReprocessingRules.Quote QuoteFor(long amount) =>
                ReprocessingRules.Build(item.Id, item.TypeId, amount, info.PortionSize, efficiency, taxRate, info.Materials, prices, info.RangedOutput);
            var quote = QuoteFor(quantity);
            if (quote.Portions <= 0) continue;
            if (ReprocessingRules.IsClientSafe(quote))
            {
                lines.Add((item, quote with { LeftOvers = item.Quantity - quote.QuantityToProcess }));
                continue;
            }
            var chunks = ReprocessingRules.SplitChunks(quantity, info.PortionSize, q => ReprocessingRules.IsClientSafe(QuoteFor(q)))
                ?? throw Notify("That stack is too large to reprocess in one go.");
            var parts = chunks.Select(QuoteFor).ToList();
            oversized.Add(item.Id, parts);
            var combined = ReprocessingRules.Sum(item.Id, item.TypeId, parts);
            lines.Add((item, combined with { LeftOvers = item.Quantity - combined.QuantityToProcess }));
        }
        return new Plan(taxRate, defaultEfficiency, taxRecipient, office, efficiencies, lines, oversized);
    }

    /// <summary>The bonus of the implants plugged into the character (the reference's legacy path: each implant's refining yield mutator).</summary>
    private async Task<decimal> ImplantMultiplierAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long character, CancellationToken cancellationToken)
    {
        var multiplier = 1m;
        var attribute = statics.AttributeId("refiningYieldMutator");
        if (attribute is not { } attributeId) return multiplier;
        foreach (var implant in await items.InLocationAsync(character, character, cancellationToken).ConfigureAwait(false))
        {
            if (implant.Flag < ImplantFirstFlag || implant.Flag > ImplantLastFlag) continue;
            await statics.EnsureTypesAsync([implant.TypeId], cancellationToken).ConfigureAwait(false);
            if (statics.Type(implant.TypeId)?.Attributes.TryGetValue(attributeId, out var bonus) == true && bonus > 0)
                multiplier *= 1m + (decimal)bonus / 100m;
        }
        return multiplier;
    }

    /// <summary>True when a personal item is rooted at the facility, or a corporation item is rooted in an office the caller may take from.</summary>
    private async Task<bool> RootAtFacilityAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item item, long facility, long character,
        long corporationId, CorporationOffice? office, Dictionary<int, bool>? corporationTakeAccess, CancellationToken cancellationToken,
        bool forUpdate = true, Dictionary<long, Item?>? parents = null)
    {
        CorporationOffice? corporationRoot = null;
        if (item.OwnerId != character)
        {
            if (corporationId <= 0 || item.OwnerId != corporationId || office is null || corporations is null)
                return false;
            corporationRoot = office;
        }
        var current = item;
        for (var depth = 0; depth < MaxLocationDepth; depth++)
        {
            if (corporationRoot is { } allowedOffice ? IsOfficeRoot(allowedOffice, current.LocationId) : current.LocationId == facility)
            {
                if (corporationRoot is null) return true;
                if (current.Flag is < 115 or > 121) return false;
                if (corporationTakeAccess is not null && corporationTakeAccess.TryGetValue(current.Flag, out var cached))
                    return cached;
                var mayTake = await corporations!.HasHangarAccessAsync(connection, transaction, character, corporationId, facility, current.Flag,
                    take: true, token: cancellationToken).ConfigureAwait(false);
                if (corporationTakeAccess is not null) corporationTakeAccess[current.Flag] = mayTake;
                return mayTake;
            }
            if (parents is null || !parents.TryGetValue(current.LocationId, out var parent))
            {
                parent = forUpdate ? await items.LockAndGetAsync(connection, transaction, current.LocationId, cancellationToken)
                    : (await items.GetManyAsync(connection, transaction, [current.LocationId], false, cancellationToken)).SingleOrDefault();
                parents?.Add(current.LocationId, parent);
            }
            if (parent is null || corporationRoot is not null && parent.OwnerId != corporationId) return false;
            current = parent;
        }
        return false;
    }

    private static bool IsOfficeRoot(CorporationOffice office, long id) => office.HoldsLocation(id);

    private async Task<decimal> StructureEfficiencyAsync(StructureRecord structure, IReadOnlyList<Item> rigs, ReprocessingTypeInfo info,
        CancellationToken cancellationToken)
    {
        var family = await ReprocessingFamilyAsync(info, cancellationToken).ConfigureAwait(false);
        var efficiency = (decimal)ReprocessingRules.DefaultStationEfficiency;
        if (family is not ("ore" or "moon_ore" or "ice"))
            return efficiency;

        var structureType = statics.Type(structure.TypeId);
        var rigSize = structureType?.Attributes.GetValueOrDefault(StructureRigSizeAttribute) ?? 0;
        var security = solarSystems?.Get(structure.SolarSystemId)?.Security ?? 0;
        var securityAttribute = security >= 0.45 ? HighSecurityRigMultiplierAttribute
            : security > 0 ? LowSecurityRigMultiplierAttribute : NullSecurityRigMultiplierAttribute;
        var familyEffect = family switch
        {
            "ore" => AsteroidOreRigEffect,
            "moon_ore" => MoonOreRigEffect,
            "ice" => IceRigEffect,
            _ => 0,
        };
        var bestRig = 0m;
        foreach (var rig in rigs)
        {
            var type = statics.Type(rig.TypeId);
            if (type is null || (rigSize > 0 && type.Attributes.GetValueOrDefault(StructureRigSizeAttribute) != rigSize)
                || !type.EffectIds.Contains(familyEffect))
                continue;
            var baseMultiplier = (decimal)type.Attributes.GetValueOrDefault(RefiningYieldMultiplierAttribute);
            var securityMultiplier = (decimal)type.Attributes.GetValueOrDefault(securityAttribute, 1d);
            bestRig = Math.Max(bestRig, baseMultiplier * securityMultiplier);
        }
        if (bestRig > 0)
            efficiency = bestRig;
        if (structureType is not null)
            efficiency *= 1m + (decimal)structureType.Attributes.GetValueOrDefault(StructureReprocessingYieldBonusAttribute) / 100m;
        return Math.Clamp(efficiency, 0m, 1m);
    }

    private async Task<string> ReprocessingFamilyAsync(ReprocessingTypeInfo info, CancellationToken cancellationToken)
    {
        if (info.ReprocessingSkillType == 18025) return "ice";
        if (info.ReprocessingSkillType is >= 46152 and <= 46156) return "moon_ore";
        if (info.ReprocessingSkillType is 12189 or 12195 or >= 60377 and <= 60381) return "ore";
        return (await types.GetAsync(info.TypeId, cancellationToken).ConfigureAwait(false))?.CategoryId == 25 ? "ore" : "general";
    }

    private static double StructureTaxRate(StructureRecord structure)
    {
        var node = structure.Doc["industryTaxRate"] ?? structure.Doc["taxRate"];
        if (node is null || !decimal.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate))
            return 0;
        if (rate > 1) rate /= 100m;
        return (double)Math.Clamp(rate, 0m, 1m);
    }

    private async Task<IReadOnlyDictionary<int, int>> ReadStructureServicesAsync(long structureId, CancellationToken cancellationToken)
    {
        if (structures is null) return new Dictionary<int, int>();
        await using var connection = await source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await structures.ServicesAsync(connection, null, structureId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<double> StandingForTaxAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long character, Eve.Universe.Station station,
        CancellationToken cancellationToken)
    {
        var personal = await relations.GetAsync(RelationKinds.Standing.Name, station.OwnerId, character, connection, transaction, cancellationToken).ConfigureAwait(false);
        var affiliation = await relations.AffiliationOfAsync(character, connection, transaction, cancellationToken).ConfigureAwait(false);
        var corporationStanding = affiliation.Corporation is { } corporation
            ? await relations.ValueAsync(RelationKinds.Standing.Name, station.OwnerId, corporation, connection: connection, transaction: transaction,
                cancellationToken: cancellationToken).ConfigureAwait(false)
            : 0;

        // A missing row is not an eligible zero standing for Connections.
        var personalStanding = personal?.Value ?? 0;
        if (personal is { } relation && station.FactionId is { } factionId
            && AgentAccessRule.BonusSkill(relation.Value, factionId) is { } bonusSkill)
        {
            var level = await skills.LevelAsync(connection, transaction, character, bonusSkill, cancellationToken).ConfigureAwait(false);
            if (expertSystems is not null && level < 5)
            {
                var grants = await expertSystems.GrantsAsync(connection, transaction, character, cancellationToken).ConfigureAwait(false);
                level = Math.Max(level, grants.GetValueOrDefault(bonusSkill));
            }
            personalStanding = AgentAccessRule.EffectiveStanding(relation.Value, factionId, skill => skill == bonusSkill ? level : 0);
        }
        return Math.Max(personalStanding, corporationStanding);
    }

    private static PyValue QuoteValue(ReprocessingRules.Quote quote) => Py.KeyVal(
        ("itemID", InventoryWire.Id(quote.ItemId)),
        ("typeID", new PyInt(quote.TypeId)),
        ("quantityToProcess", new PyLong(quote.QuantityToProcess)),
        ("leftOvers", new PyLong(quote.LeftOvers)),
        ("portions", new PyLong(quote.Portions)),
        ("numPortions", new PyLong(quote.Portions)),
        ("efficiency", new PyReal((double)quote.Efficiency)),
        ("recoverables", new PyList([.. quote.Recoverables.Select(r => Py.KeyVal(
            ("typeID", new PyInt(r.TypeId)),
            ("client", new PyLong(r.Client)),
            ("unrecoverable", new PyLong(r.Unrecoverable)),
            ("iskCost", new PyReal(r.IskCost))))])),
        ("totalISKCost", new PyReal(quote.TotalIskCost)));

    private async Task NotifyItemAsync(ClientSession session, Item before, Item after, CancellationToken cancellationToken,
        CorporationOffice? office = null)
    {
        var clientBefore = OfficeItemForClient(before, office);
        var clientAfter = OfficeItemForClient(after, office);
        var type = await types.GetAsync(clientAfter.TypeId, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"type {clientAfter.TypeId} is not in the static data");
        var row = ChangeRow(clientAfter, type);
        var differences = new List<KeyValuePair<PyValue, PyValue>>();
        if (clientAfter.LocationId != clientBefore.LocationId) differences.Add(new(new PyInt(3), InventoryWire.Id(clientBefore.LocationId)));
        if (clientAfter.Flag != clientBefore.Flag) differences.Add(new(new PyInt(4), new PyInt(clientBefore.Flag)));
        if (clientAfter.Quantity != clientBefore.Quantity) differences.Add(new(new PyInt(9), InventoryWire.Id(clientBefore.Quantity)));
        session.SendNotification("OnItemChange", "clientID", row, new PyDict(differences), PyNone.Instance);
    }

    private Item OfficeItemForClient(Item item, CorporationOffice? office)
    {
        if (office is null || item.OwnerId != office.CorporationId || !ItemFlags.IsCorporationHangar(item.Flag) ||
            !office.HoldsLocation(item.LocationId))
            return item;
        return item with { LocationId = stations.Get(office.StationId) is not null ? office.OfficeId : office.HangarLocationId };
    }

    internal static PyValue ChangeRow(Item item, ItemType type) => InventoryWire.PackedRow(new ItemRow(
        item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Singleton && item.Quantity > 0 ? -1 : item.Quantity,
        type.GroupId, type.CategoryId));

    private static long CharacterOf(ClientSession session) => session.CharacterId ?? session.GetInt("charID") ?? session.GetInt("characterID") ?? 0;

    private static long? IdOf(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    private static long[] QuoteItemIdsOf(PyValue value) =>
        value is PyDict rows ? PositiveItemIds(rows.Entries.Select(row => row.Key)) : ItemIdsOf(value);

    private static long[] ItemIdsOf(PyValue value) => PositiveItemIds(ArgsOf(value));

    private static long[] PositiveItemIds(IEnumerable<PyValue> values) =>
        values.Select(IdOf).Where(id => id is > 0).Select(id => id!.Value).Distinct().ToArray();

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
