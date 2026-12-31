using Eve.Characters;
using Eve.Corporations;
using Eve.Marshal;
using Eve.Inventory;
using Eve.Dogma;
using Eve.Services;
using Eve.Universe;

namespace Eve.Services.CharacterInfo;

public sealed record AgentOwnerInfo(string Name, long Gender);

[Service("config")]
public sealed partial class ConfigService(
    PgCharacterStore characters,
    CorporationStore corporations,
    StationCatalog stations,
    SolarSystemCatalog solarSystems,
    Func<CancellationToken, Task<IReadOnlyDictionary<long, decimal>>>? latestAverageSales = null,
    PgItemStore? items = null,
    DogmaStatic? dogma = null,
    IReadOnlyDictionary<long, AgentOwnerInfo>? agentOwners = null,
    Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyDictionary<long, string>>>? readStructureNames = null,
    Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<Corporation>>>? readCorporations = null,
    Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<Alliance>>>? readAlliances = null,
    Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<Character>>>? readCharacters = null,
    Func<CancellationToken, Task<IReadOnlyDictionary<int, double>>>? readAdjustedPrices = null,
    Func<ClientSession, IReadOnlyList<Item>, CancellationToken, Task<IReadOnlySet<long>>>? readOfficeItemVisibility = null)
{
    private static readonly string[] OwnerColumns = ["ownerID", "ownerName", "typeID", "gender", "ownerNameID"];
    private static readonly string[] CorporationColumns =
        ["corporationID", "tickerName", "shape1", "shape2", "shape3", "color1", "color2", "color3"];
    private static readonly string[] LocationColumns =
        ["locationID", "locationName", "solarSystemID", "x", "y", "z", "locationNameID"];

    // 0001_items.sql starts item_ids inside V24's overlapping pre-Inv64 owner/item range.
    private const long FirstInventoryItemId = 1_990_000_000;
    private const long LastPreInv64ItemId = 2_099_999_999;
    private const long CorporationTypeId = 2;
    private const long AllianceTypeId = 16159;
    private const long SolarSystemTypeId = 5;
    private const long CharacterTypeId = 1373;

    [Method("GetStationSolarSystemsByOwner")]
    public PyValue GetStationSolarSystemsByOwner(ServiceCall call)
    {
        var ownerId = call.Arg(0) switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => 0,
        };
        if (ownerId <= 0)
        {
            LogRejectedIdentifiers(call.Method, [call.Arg(0)]);
            return new PyList([]);
        }

        var rows = stations.All
            .Where(station => station.OwnerId == ownerId && station.SolarSystemId > 0)
            .GroupBy(station => station.SolarSystemId)
            .OrderBy(group => group.Key)
            .Select(group => (PyValue)Py.KeyVal(
                ("ownerID", PyValue.Of(ownerId)),
                ("solarSystemID", PyValue.Of((long)group.Key)),
                ("stationCount", PyValue.Of((long)group.Count()))))
            .ToArray();
        return new PyList(rows);
    }

    /// <summary>The planet IDs excluded by the V24.02 Agency's planetary production and colony resources screens.</summary>
    [Method("GetBlackListedPlanets")]
    public PyValue GetBlackListedPlanets(ServiceCall call) => PlanetBlacklist.Reply;

    private static class PlanetBlacklist
    {
        internal static readonly PyValue Reply = Load();

        private static PyValue Load()
        {
            using var data = typeof(ConfigService).Assembly.GetManifestResourceStream("Eve.Services.CharacterInfo.PlanetBlacklist")
                ?? throw new InvalidOperationException("Missing V24.02 planetary blacklist.");
            var ids = System.Text.Json.JsonSerializer.Deserialize<int[]>(data)
                ?? throw new InvalidOperationException("Invalid V24.02 planetary blacklist.");
            return PyValue.PythonSet(ids.Select(id => (PyValue)new PyInt(id)));
        }
    }

    // eveCfg.py:749-752 consumes columns and values() from a stationID-indexed rowset.
    [Method("GetOldStationData")]
    public PyValue GetOldStationData(ServiceCall call) => OldStations.Reply;

    private static class OldStations
    {
        // EveJS services/config/oldStations.json (24.02). Keep celestial names only, omitting player-written suffixes.
        // These locations are historical records and must never become dockable StationCatalog entries.
        internal static readonly IReadOnlyDictionary<long, PyPackedRow> Rows = Load();
        internal static readonly PyValue Reply = CachedRows();

        private static IReadOnlyDictionary<long, PyPackedRow> Load()
        {
            using var data = typeof(ConfigService).Assembly.GetManifestResourceStream("Eve.Services.CharacterInfo.OldStations")
                ?? throw new InvalidOperationException("Missing historical station data.");
            using var document = System.Text.Json.JsonDocument.Parse(data);
            var descriptor = Descriptor.FromHeader(new PyObjectEx(ObjectExKind.Ex1,
                Py.Tuple(new PyToken("blue.DBRowDescriptor"), Py.Tuple(Py.Tuple(
                    Py.Tuple(new PyStr("stationID"), new PyInt(3)),
                    Py.Tuple(new PyStr("stationName"), new PyInt(130)),
                    Py.Tuple(new PyStr("x"), new PyInt(5)),
                    Py.Tuple(new PyStr("y"), new PyInt(5)),
                    Py.Tuple(new PyStr("z"), new PyInt(5)),
                    Py.Tuple(new PyStr("stationTypeID"), new PyInt(3)),
                    Py.Tuple(new PyStr("solarSystemID"), new PyInt(3)),
                    Py.Tuple(new PyStr("orbitID"), new PyInt(3)),
                    Py.Tuple(new PyStr("ownerID"), new PyInt(3))))), [], []));
            return document.RootElement.EnumerateArray().ToDictionary(row => row[0].GetInt64(), row =>
                new PyPackedRow(descriptor, [
                    new PyInt(row[0].GetInt32()), new PyWString(row[1].GetString()!),
                    new PyReal(row[2].GetDouble()), new PyReal(row[3].GetDouble()), new PyReal(row[4].GetDouble()),
                    new PyInt(row[5].GetInt32()), new PyInt(row[6].GetInt32()), new PyInt(row[7].GetInt32()), new PyInt(row[8].GetInt32()),
                ]));
        }

        private static PyValue CachedRows()
        {
            var index = new PyObjectEx(ObjectExKind.Ex2,
                Py.Tuple(Py.Tuple(new PyToken("carbon.common.script.sys.crowset.CIndexedRowset")),
                    Py.Dict(("header", Rows.Values.First().Descriptor.Header), ("idName", new PyStr("stationID")),
                        ("columnName", new PyStr("stationID")))), [],
                [.. Rows.Select(pair => new KeyValuePair<PyValue, PyValue>(new PyInt(pair.Key), pair.Value))]);
            return ObjectCaching.MethodResult(index, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), reuseEncodedPayload: true);
        }
    }

    /// <summary>
    /// Local sale averages and the adjusted prices also used for industry settlement.
    /// </summary>
    [Method("GetAverageMarketPrices")]
    public async ValueTask<PyValue> GetAverageMarketPrices(ServiceCall call)
    {
        IReadOnlyDictionary<long, decimal> sales = latestAverageSales is null
            ? new Dictionary<long, decimal>()
            : await latestAverageSales(call.Cancellation);
        IReadOnlyDictionary<int, double> adjusted = readAdjustedPrices is null
            ? new Dictionary<int, double>()
            : await readAdjustedPrices(call.Cancellation);
        // Match the double sent on the wire, and publish only after this response succeeds.
        double? plex = sales.TryGetValue(44992, out var average) && average > 0 ? (double)average : null;
        call.Session.AfterResponse(() => AdvertisedPlexPrice.Set(call.Session, plex));
        var entries = sales.Where(sale => sale.Value > 0).Select(sale => sale.Key)
            .Union(adjusted.Where(price => double.IsFinite(price.Value) && price.Value > 0).Select(price => (long)price.Key))
            .Order()
            .Select(typeId => new KeyValuePair<PyValue, PyValue>(
                PyValue.Of(typeId),
                (PyValue)Py.KeyVal(
                    ("averagePrice", sales.TryGetValue(typeId, out var sale) && sale > 0 ? new PyReal((double)sale) : PyNone.Instance),
                    ("adjustedPrice", typeId is > 0 and <= int.MaxValue && adjusted.TryGetValue((int)typeId, out var price) &&
                        double.IsFinite(price) && price > 0 ? new PyReal(price) : PyNone.Instance))))
            .ToArray();
        return new PyDict(entries);
    }

    /// <summary>Known owners use authoritative data; unknown integer IDs receive a neutral owner row.</summary>
    [Method("GetMultiOwnersEx")]
    public async ValueTask<PyValue> GetMultiOwnersEx(ServiceCall call)
    {
        var ids = RequestedIds(call, includeNonPositive: true);
        var nonAgentIds = ids.Where(id => id > 0 && (agentOwners is null || !agentOwners.ContainsKey(id))).ToArray();
        var corporationById = nonAgentIds.Length == 0
            ? new Dictionary<long, Corporation>()
            : (await (readCorporations is null
                ? corporations.GetManyAsync(nonAgentIds, call.Cancellation)
                : readCorporations(nonAgentIds, call.Cancellation))).ToDictionary(c => c.Id);
        var allianceById = nonAgentIds.Length == 0
            ? new Dictionary<long, Alliance>()
            : (await (readAlliances is null
                ? corporations.AlliancesByIdsAsync(nonAgentIds, call.Cancellation)
                : readAlliances(nonAgentIds, call.Cancellation)))
                .Where(alliance => !alliance.Deleted)
                .ToDictionary(alliance => alliance.Id);
        var characterById = nonAgentIds.Length == 0
            ? null
            : (await (readCharacters is null
                ? characters.GetManyAsync(nonAgentIds, call.Cancellation)
                : readCharacters(nonAgentIds, call.Cancellation))).ToDictionary(character => character.Id);
        var rows = new List<PyTuple>(ids.Length);
        foreach (var id in ids)
        {
            if (agentOwners is not null && agentOwners.TryGetValue(id, out var agent))
            {
                rows.Add(Row(
                    PyValue.Of(id),
                    PyValue.Of(agent.Name),
                    PyValue.Of(CharacterTypeId),
                    PyValue.Of(agent.Gender),
                    PyNone.Instance));
                continue;
            }

            if (characterById?.GetValueOrDefault(id) is { } character)
            {
                rows.Add(Row(
                    PyValue.Of(character.Id),
                    PyValue.Of(character.Name),
                    PyValue.Of((long)character.TypeId),
                    PyValue.Of(Convert.ToInt64(character.Gender)),
                    PyNone.Instance));
            }
            else if (corporationById.TryGetValue(id, out var corporation) && !corporation.Deleted)
            {
                rows.Add(Row(
                    PyValue.Of(corporation.Id),
                    PyValue.Of(corporation.Name),
                    PyValue.Of(CorporationTypeId),
                    PyValue.Of(0L),
                    PyNone.Instance));
            }
            else if (allianceById.TryGetValue(id, out var alliance))
            {
                rows.Add(Row(
                    PyValue.Of(alliance.Id),
                    PyValue.Of(alliance.Name),
                    PyValue.Of(AllianceTypeId),
                    PyValue.Of(0L),
                    PyNone.Instance));
            }
            else if (id is > 0 and <= int.MaxValue && solarSystems?.Get((int)id) is { } system)
            {
                // The factional warfare window reads the name of a faction's headquarters system as an owner.
                rows.Add(Row(PyValue.Of(id), PyValue.Of(system.Name), PyValue.Of(SolarSystemTypeId), PyValue.Of(0L), PyNone.Instance));
            }
            else
            {
                // idCheckers probes eveowners for legacy item IDs. EveOwners.groupID skips type lookup for None.
                var itemProbe = id is >= FirstInventoryItemId and <= LastPreInv64ItemId;
                if (!itemProbe) LogRejectedIdentifiers(call.Method, [PyValue.Of(id)]);
                rows.Add(Row(PyValue.Of(id), new PyStr($"Item {id}"), itemProbe ? PyNone.Instance : PyValue.Of(0L),
                    PyValue.Of(0L), PyNone.Instance));
            }
        }

        return TupleSet(OwnerColumns, rows);
    }

    /// <summary>The tickers of the corporations asked for; an unknown or closed corporation has no row.</summary>
    [Method("GetMultiCorpTickerNamesEx")]
    public async ValueTask<PyValue> GetMultiCorpTickerNamesEx(ServiceCall call)
    {
        var ids = RequestedIds(call);
        var corporationById = ids.Length == 0
            ? new Dictionary<long, Corporation>()
            : (await (readCorporations is null
                ? corporations.GetManyAsync(ids, call.Cancellation)
                : readCorporations(ids, call.Cancellation))).ToDictionary(c => c.Id);
        var rows = new List<PyTuple>(ids.Length);
        foreach (var id in ids)
        {
            if (!corporationById.TryGetValue(id, out var corporation) || corporation.Deleted)
            {
                LogRejectedIdentifiers(call.Method, [PyValue.Of(id)]);
                continue;
            }
            rows.Add(Row(
                PyValue.Of(id),
                PyValue.Of(corporation.Ticker),
                PyNone.Instance,
                PyNone.Instance,
                PyNone.Instance,
                PyNone.Instance,
                PyNone.Instance,
                PyNone.Instance));
        }

        return TupleSet(CorporationColumns, rows);
    }

    /// <summary>The short names of the alliances asked for; an unknown or closed alliance has no row.</summary>
    [Method("GetMultiAllianceShortNamesEx")]
    public async ValueTask<PyValue> GetMultiAllianceShortNamesEx(ServiceCall call)
    {
        var ids = RequestedIds(call);
        var alliances = ids.Length == 0
            ? new Dictionary<long, Alliance>()
            : (await (readAlliances is null
                ? corporations.AlliancesByIdsAsync(ids, call.Cancellation)
                : readAlliances(ids, call.Cancellation)))
                .Where(alliance => !alliance.Deleted)
                .ToDictionary(alliance => alliance.Id);
        var rows = ids
            .Where(alliances.ContainsKey)
            .Select(id => Row(PyValue.Of(id), PyValue.Of(alliances[id].ShortName)))
            .ToArray();
        var missing = ids.Where(id => !alliances.ContainsKey(id)).Select(id => PyValue.Of(id)).ToArray();
        if (missing.Length > 0)
            LogRejectedIdentifiers(call.Method, missing);
        return TupleSet(["allianceID", "shortName"], rows);
    }

    /// <summary>
    /// The locations asked for: NPC stations and solar systems from static data, deployed structures from persistent state,
    /// and visible inventory items. Structure rows carry the stored name, no solar system, zero coordinates and an ID label.
    /// </summary>
    [Method("GetMultiLocationsEx")]
    public async ValueTask<PyValue> GetMultiLocationsEx(ServiceCall call)
    {
        var ids = RequestedIds(call, includeZero: true);
        var structureIds = ids.Where(id => id > 0 && stations.Get(id) is null && !OldStations.Rows.ContainsKey(id) &&
            (id > int.MaxValue || solarSystems.Get((int)id) is null)).ToArray();
        var structureNames = readStructureNames is null || structureIds.Length == 0
            ? new Dictionary<long, string>()
            : await readStructureNames(structureIds, call.Cancellation);
        var itemRows = new Dictionary<long, Item>();
        HashSet<long>? missingItems = null;
        var dockedLocation = call.Session.DockedLocationId;
        var dockedStructure = call.Session.GetInt("structureid");
        var corporationId = call.Session.GetInt("corporationID") ?? call.Session.GetInt("corpid");
        var localSystem = call.Session.GetInt("solarsystemid2");
        if (items is not null && dogma is not null && call.Session.CharacterId is { } characterId)
        {
            var candidates = await items.GetManyAsync(structureIds.Where(id =>
                !structureNames.TryGetValue(id, out var name) || string.IsNullOrWhiteSpace(name)), call.Cancellation);
            // A stale cargo row can outlive its item. Keep inaccessible items out of the result.
            missingItems = structureIds.Where(id => id >= FirstInventoryItemId).ToHashSet();
            missingItems.ExceptWith(candidates.Select(item => item.Id));
            var corporateItems = candidates.Where(item => item.OwnerId != characterId &&
                item.OwnerId == corporationId && ItemFlags.IsCorporationHangar(item.Flag)).ToArray();
            var officeItems = readOfficeItemVisibility is not null && corporateItems.Length > 0
                ? await readOfficeItemVisibility(call.Session, corporateItems, call.Cancellation)
                : null;
            foreach (var item in candidates)
            {
                if (item.OwnerId == characterId || officeItems?.Contains(item.Id) == true)
                    itemRows.Add(item.Id, item);
            }
            await dogma.EnsureTypesAsync(itemRows.Values.Select(item => item.TypeId).Distinct(), call.Cancellation);
        }

        var rows = new List<PyTuple>(ids.Length);
        foreach (var id in ids)
        {
            if (id == 0)
            {
                rows.Add(LocationRow(0, "(none)", null));
            }
            else if (stations.Get(id) is { } station)
            {
                rows.Add(LocationRow(station));
            }
            else if (id <= int.MaxValue && solarSystems.Get((int)id) is { } system)
            {
                rows.Add(LocationRow(id, system.Name, system.Id));
            }
            else if (OldStations.Rows.TryGetValue(id, out var historical))
            {
                var values = historical.Values;
                rows.Add(Row(values[0], values[1], values[6], values[2], values[3], values[4], PyNone.Instance));
            }
            else if (structureNames.TryGetValue(id, out var structureName) && !string.IsNullOrWhiteSpace(structureName))
            {
                rows.Add(LocationRow(id, structureName, null));
            }
            else if (itemRows.TryGetValue(id, out var item))
            {
                var type = dogma!.Type(item.TypeId);
                var owned = item.OwnerId == call.Session.CharacterId;
                var name = string.IsNullOrWhiteSpace(item.CustomName) ? type?.Name : item.CustomName;
                if (string.IsNullOrWhiteSpace(name) || (!owned && type is not ({ CategoryId: 6 } or { GroupId: 12 or 340 or 448 or 649 })))
                {
                    LogRejectedIdentifiers(call.Method, [PyValue.Of(id)]);
                    continue;
                }
                var locationId = owned ? item.LocationId : dockedLocation.GetValueOrDefault();
                if (stations.Get(locationId) is { } itemStation)
                    rows.Add(LocationRow(id, name, itemStation.SolarSystemId, itemStation.X, itemStation.Y, itemStation.Z));
                else if (locationId <= int.MaxValue && solarSystems.Get((int)locationId) is { } itemSystem)
                    rows.Add(LocationRow(id, name, itemSystem.Id));
                else if (locationId == dockedLocation && locationId == dockedStructure &&
                    (!owned || item.Flag == ItemFlags.Hangar))
                    rows.Add(LocationRow(id, name, localSystem is > 0 and <= int.MaxValue ? (int)localSystem.Value : null));
                else if (owned && item.Singleton)
                    rows.Add(LocationRow(id, name, null));
                else
                    LogRejectedIdentifiers(call.Method, [PyValue.Of(id)]);
            }
            else if (missingItems?.Contains(id) == true)
            {
                // uix.GetItemName reads .name unconditionally and keeps the type name for an empty string.
                rows.Add(LocationRow(id, "", null));
            }
            else
                LogRejectedIdentifiers(call.Method, [PyValue.Of(id)]);
        }

        return TupleSet(LocationColumns, rows);
    }

    private static long[] RequestedIds(
        ServiceCall call,
        bool includeZero = false,
        bool includeNonPositive = false)
    {
        var value = call.Arg(0);
        var items = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => null,
        };
        if (items is null)
        {
            LogRejectedIdentifiers(call.Method, [value]);
            throw MachoErrors.ThrowUserError("CONFIG_IDENTIFIER_LIST_INVALID");
        }
        var ids = new List<long>(items.Count);
        var rejected = new List<PyValue>();
        foreach (var item in items)
        {
            long? id = item switch
            {
                PyInt number => number.Value,
                PyLong number => number.Value,
                _ => null,
            };
            if (id is null || (!includeNonPositive && (id < 0 || id == 0 && !includeZero)))
                rejected.Add(item);
            else
                ids.Add(id.Value);
        }
        if (rejected.Count > 0)
            LogRejectedIdentifiers(call.Method, rejected);
        return ids.Distinct().ToArray();
    }

    private const int LoggedIdentifierCount = 16;
    private const int LoggedIdentifierLength = 120;

    // A client chooses these values, so the line shows only the first few, each cut short:
    // echoing a megabyte string or a list of thousands of ids floods the host's log.
    private static void LogRejectedIdentifiers(string method, IEnumerable<PyValue> values)
    {
        var all = values.ToList();
        var shown = all.Take(LoggedIdentifierCount).Select(value =>
        {
            var text = (value.ToString() ?? string.Empty).Replace("\r", "\\r").Replace("\n", "\\n");
            return text.Length <= LoggedIdentifierLength
                ? text
                : $"{text[..LoggedIdentifierLength]}... ({text.Length} chars)";
        });
        var more = all.Count > LoggedIdentifierCount ? $" and {all.Count - LoggedIdentifierCount} more" : string.Empty;
        Console.Error.WriteLine($"config.{method}: unusable identifiers: {string.Join(", ", shown)}{more}");
    }

    private static PyTuple LocationRow(long id, string name, int? solarSystemId, double x = 0, double y = 0, double z = 0, int? nameId = null) =>
        Row(
            PyValue.Of(id),
            new PyWString(name),
            solarSystemId is { } system ? PyValue.Of((long)system) : PyNone.Instance,
            PyValue.Of(x),
            PyValue.Of(y),
            PyValue.Of(z),
            nameId is { } messageId ? new PyInt(messageId) : PyNone.Instance);

    private static PyTuple LocationRow(Station station) =>
        LocationRow(station.Id, station.Name, station.SolarSystemId, station.X, station.Y, station.Z);

    private static PyTuple Row(params PyValue[] values) => PyTuple.Of(values);

    private static PyTuple TupleSet(IReadOnlyList<string> header, IEnumerable<PyTuple> rows) =>
        PyTuple.Of(
            PyTuple.Of(header.Select(column => (PyValue)new PyStr(column)).ToArray()),
            PyTuple.Of(rows.Select(row => (PyValue)row).ToArray()));
}
