using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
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
using Eve.Structures;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

public sealed partial class PersistenceStructureDirectoryReadModel(
    Func<string, CancellationToken, Task<JsonObject>> readTable,
    Func<long, CancellationToken, Task<Eve.Relations.Affiliation>> affiliationOf,
    Eve.Sde.SdeReader sde,
    Func<long, string, CancellationToken, Task>? setDescriptionAsync,
    Func<long, CancellationToken, ValueTask<bool>>? cynoJammedAsync = null,
    Func<long, long, CancellationToken, Task<bool>>? stationManagerOfAsync = null,
    Func<long, long, CancellationToken, Task<bool>>? corporationStructureDirectoryAccessAsync = null,
    Eve.Universe.StationCatalog? stationCatalog = null,
    Eve.AccessGroups.AccessGroupStore? dockingAccessGroups = null,
    Func<int, CancellationToken, Task<JsonObject>>? readStructureMap = null,
    Func<CancellationToken, Task<JsonObject>>? readActiveStructures = null,
    Func<int, bool>? hasStandardHullServices = null,
    Func<IReadOnlyDictionary<long, int>, CancellationToken, Task<IReadOnlyDictionary<long, PersistenceStructureDirectoryReadModel.StructureFuelStatus>>>? readFuelStatus = null,
    Func<long, bool, long?, CancellationToken, Task<JsonObject>>? readWarHeadquarters = null,
    Func<long[], CancellationToken, Task<ILookup<long, long>>>? readHeadquartersWars = null,
    Func<int, CancellationToken, Task<JsonObject>>? readStructuresInSystem = null,
    Func<long[], CancellationToken, Task<JsonObject>>? readStructuresByIds = null) :
    Eve.Services.Core.IStructureDirectoryReadCallbacks,
    Eve.Services.Core.IStructureSettingsReadCallbacks
{
    public sealed record StructureFuelStatus(long? ExpiresAtMs, long? LiquidOzoneQuantity);

    public sealed record JumpBridgeTravelState(
        long StructureId,
        int SolarSystemId,
        long DestinationStructureId,
        int DestinationSolarSystemId,
        long OwnerCorporationId,
        bool SourceServiceOnline,
        bool DestinationServiceOnline,
        bool CharacterHasAccess,
        decimal IskPerLiquidOzone);

    public PersistenceStructureDirectoryReadModel(
        Func<string, CancellationToken, Task<JsonObject>> readTable,
        Func<long, CancellationToken, Task<Eve.Relations.Affiliation>> affiliationOf)
        : this(readTable, affiliationOf, null!, null)
    {
    }

    private const int JumpBridgeServiceId = 15;
    private const int DockingServiceId = 1;
    private const int JumpBridgeAccessSettingId = 34;
    internal const int DockAccessSettingId = 19;

    public async ValueTask<long?> GetJbStructureDestinationAsync(long structureId, CancellationToken cancellationToken)
    {
        if (structureId <= 0)
            return null;
        var structures = await readTable("structures", cancellationToken);
        var bridge = ReadBridges(structures).FirstOrDefault(candidate => candidate.Id == structureId);
        return bridge is { DestinationSolarSystemId: > 0 } ? bridge.DestinationSolarSystemId : null;
    }

    public async ValueTask<(long StructureId, long SolarSystemId)?> GetLinkedStructureAsync(
        long structureId,
        CancellationToken cancellationToken)
    {
        if (structureId <= 0)
            return null;
        var structures = await readTable("structures", cancellationToken);
        var bridges = ReadBridges(structures);
        var source = bridges.FirstOrDefault(candidate => candidate.Id == structureId);
        if (source is null || source.DestinationSolarSystemId <= 0)
            return null;
        var linked = bridges.FirstOrDefault(candidate =>
            candidate.Id != source.Id &&
            candidate.SolarSystemId == source.DestinationSolarSystemId &&
            candidate.DestinationSolarSystemId == source.SolarSystemId);
        return linked is { Id: > 0, SolarSystemId: > 0 }
            ? (linked.Id, linked.SolarSystemId)
            : null;
    }

    /// <summary>Resolves the live persisted Ansiblex pair, ACL and activation rate for one jump request.</summary>
    public async ValueTask<JumpBridgeTravelState?> GetJumpBridgeTravelStateAsync(
        ServiceCall call,
        long structureId,
        CancellationToken cancellationToken)
    {
        if (structureId <= 0)
            return null;

        var access = await ReadAccessContextAsync(call, cancellationToken);
        var structures = await readTable("structures", cancellationToken);
        var bridges = ReadBridges(structures);
        var source = bridges.FirstOrDefault(candidate => candidate.Id == structureId);
        if (source is null)
            return null;

        var destination = source.DestinationSolarSystemId > 0 ? bridges.FirstOrDefault(candidate =>
            candidate.Id != source.Id &&
            candidate.SolarSystemId == source.DestinationSolarSystemId &&
            candidate.DestinationSolarSystemId == source.SolarSystemId) : null;

        var profiles = await readTable("structureProfiles", cancellationToken);
        var groups = await ReadStructureAccessGroupsAsync(profiles, access, cancellationToken);
        var ownerCorporationId = Integer(source.Value["ownerCorpID"]);
        if (ownerCorporationId <= 0)
            ownerCorporationId = Integer(source.Value["ownerID"]);
        var sovereignty = await readTable("sovereignty", cancellationToken);
        var systemKey = source.SolarSystemId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sovereignAlliance = Integer(((sovereignty["systems"] as JsonObject)?[systemKey] as JsonObject)?["allianceID"]);

        return new JumpBridgeTravelState(
            source.Id,
            checked((int)source.SolarSystemId),
            destination?.Id ?? 0,
            destination is null ? 0 : checked((int)destination.SolarSystemId),
            ownerCorporationId,
            IsJumpBridgeServiceOnline(source),
            destination is not null && IsJumpBridgeServiceOnline(destination),
            sovereignAlliance > 0 && access.Affiliation.Alliance == sovereignAlliance &&
                CanUseJumpBridge(source, access, profiles, groups),
            JumpBridgeActivationRate(source, access, profiles, groups));
    }

    public async ValueTask<PyValue> GetJumpBridgesWithMyAccessAsync(ServiceCall call)
    {
        var access = await ReadAccessContextAsync(call, call.Cancellation);
        if (access.CharacterId <= 0)
            return EmptyJumpBridgeAccess();

        var structures = await readTable("structures", call.Cancellation);
        var bridges = ReadBridges(structures);
        var profiles = await readTable("structureProfiles", call.Cancellation);
        var groups = await ReadStructureAccessGroupsAsync(profiles, access, call.Cancellation);
        var pairs = ReciprocalPairs(bridges);
        var pairsWire = new List<PyValue>();
        var accessIDs = new HashSet<long>();
        var deniedIDs = new HashSet<long>();

        foreach (var (source, destination) in pairs)
        {
            pairsWire.Add(new PyList([BridgeMapPayload(source), BridgeMapPayload(destination)]));
            foreach (var bridge in new[] { source, destination })
            {
                if (CanUseJumpBridge(bridge, access, profiles, groups))
                    accessIDs.Add(bridge.Id);
                else
                    deniedIDs.Add(bridge.Id);
            }
        }

        return new PyTuple([
            new PyList(pairsWire),
            new PyList(accessIDs.Order().Select(InventoryWire.Id).ToArray()),
            new PyList(deniedIDs.Order().Select(InventoryWire.Id).ToArray()),
        ]);
    }

    public async ValueTask<PyValue> GetNearbyJumpBridgesAsync(ServiceCall call)
    {
        var structures = await readTable("structures", call.Cancellation);
        var currentSystem = call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid") ?? 0;
        return new PyList(ReadBridges(structures)
            .Select(bridge => NearbyBridgePayload(bridge, currentSystem))
            .ToArray());
    }

    public async ValueTask<PyValue> GetStructureDescriptionAsync(ServiceCall call)
    {
        var structureId = Eve.Macho.JsSemantics.ToPositiveInteger(call.Arg(0));
        if (structureId <= 0)
            return new PyStr("");
        var structures = await readTable("structures", call.Cancellation);
        return structures[structureId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is JsonObject structure
            ? new PyStr(Text(structure["description"])[..Math.Min(1000, Text(structure["description"]).Length)])
            : new PyStr("");
    }

    internal async Task<bool> IsDeployedAsync(long structureId, CancellationToken cancellationToken) =>
        await ReadDeployedStructureAsync(structureId, cancellationToken) is not null;

    internal async Task<int?> SolarSystemOfDeployedStructureAsync(long structureId, CancellationToken cancellationToken)
    {
        if (await ReadDeployedStructureAsync(structureId, cancellationToken) is not { } structure)
            return null;
        var solarSystemId = Positive(Integer(structure["solarSystemID"]));
        return solarSystemId is > 0 and <= int.MaxValue ? (int)solarSystemId : null;
    }

    internal async Task<IReadOnlyList<double>?> PositionOfDeployedStructureAsync(long structureId, CancellationToken cancellationToken)
    {
        if (await ReadDeployedStructureAsync(structureId, cancellationToken) is not { } structure ||
            structure["position"] is not JsonObject position)
            return null;
        return [Coordinate(position["x"]), Coordinate(position["y"]), Coordinate(position["z"])];

        static double Coordinate(JsonNode? node) =>
            double.TryParse(node?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : 0;
    }


    internal async Task<double?> RadiusOfDeployedStructureAsync(long structureId, CancellationToken cancellationToken)
    {
        if (await ReadDeployedStructureAsync(structureId, cancellationToken) is not { } structure)
            return null;
        var typeId = Positive(Integer(structure["typeID"]));
        var typeRows = await sde.ReadAsync("typeDogma", [typeId], cancellationToken);
        if (typeRows.SingleOrDefault() is not { } type || !type.Doc.TryGetProperty("dogmaAttributes", out var attributes) ||
            attributes.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var attribute in attributes.EnumerateArray())
        {
            if (!attribute.TryGetProperty("attributeID", out var id) || id.GetInt32() != 162 ||
                !attribute.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Number)
                continue;
            var radius = value.GetDouble();
            return double.IsFinite(radius) && radius > 0 ? radius : null;
        }
        return null;
    }

    private async Task<JsonObject?> ReadDeployedStructureAsync(long structureId, CancellationToken cancellationToken)
    {
        if (structureId <= 0)
            return null;
        var structures = readStructuresByIds is { } readRequestedStructures
            ? await readRequestedStructures([structureId], cancellationToken)
            : await readTable("structures", cancellationToken);
        var key = structureId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return structures[key] is JsonObject structure && IsPersistentlyDeployedStructure(structure, structureId)
            ? structure
            : null;
    }

    public async ValueTask<Eve.Services.Core.PersistedStructureInfo?> GetStructureInfoAsync(
        long structureId,
        CancellationToken cancellationToken)
    {
        if (await ReadDeployedStructureAsync(structureId, cancellationToken) is not { } structure)
            return null;

        var typeRows = await ReadStructureTypesAsync([structure], cancellationToken);
        var wars = await ReadHeadquartersWarsAsync([structureId], cancellationToken);
        return new Eve.Services.Core.PersistedStructureInfo(
            structureId,
            true,
            StructureInfoPayload(structureId, structure, typeRows.GetValueOrDefault(Positive(Integer(structure["typeID"]))),
                headquartersWars: wars?[structureId]),
            Text(structure["itemName"] ?? structure["name"]));
    }

public async ValueTask<IReadOnlyDictionary<long, Eve.Services.Core.PersistedStructureInfo>> GetStructureInfosAsync(
    IReadOnlyList<long> structureIds,
    CancellationToken cancellationToken)
{
    var requested = structureIds.Where(id => id > 0).ToHashSet();
    if (requested.Count == 0)
        return new Dictionary<long, Eve.Services.Core.PersistedStructureInfo>();

    var structures = await readTable("structures", cancellationToken);
    var rows = requested
        .Select(id => (Id: id, Row: structures[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject))
        .Where(entry => entry.Row is not null && IsPersistentlyDeployedStructure(entry.Row, entry.Id))
        .Select(entry => (entry.Id, Row: entry.Row!))
        .ToArray();
    var typeRows = await ReadStructureTypesAsync(rows.Select(entry => entry.Row), cancellationToken);
    var wars = await ReadHeadquartersWarsAsync(rows.Select(entry => entry.Id), cancellationToken);
    var result = new Dictionary<long, Eve.Services.Core.PersistedStructureInfo>();
    foreach (var (id, row) in rows)
    {
        result[id] = new Eve.Services.Core.PersistedStructureInfo(
            id,
            true,
            StructureInfoPayload(id, row, typeRows.GetValueOrDefault(Positive(Integer(row["typeID"]))),
                headquartersWars: wars?[id]),
            Text(row["itemName"] ?? row["name"]));
    }
    return result;
}

    public async ValueTask<Eve.Services.Core.PersistedStructureInfo?> GetStructureInfoForCharacterAsync(
        long characterId,
        long structureId,
        CancellationToken cancellationToken)
    {
        if (structureId <= 0)
            return null;
        var structures = await readTable("structures", cancellationToken);
        var key = structureId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (structures[key] is not JsonObject structure || !IsPersistentlyDeployedStructure(structure, structureId))
            return null;

        var typeRows = await ReadStructureTypesAsync([structure], cancellationToken);
        var typeRow = typeRows.GetValueOrDefault(Positive(Integer(structure["typeID"])));
        var wars = await ReadHeadquartersWarsAsync([structureId], cancellationToken);
        var info = StructureInfoPayload(structureId, structure, typeRow, headquartersWars: wars?[structureId]);
        if (characterId <= 0)
            info = BasicStructureInfoPayload(structureId, info);
        else
        {
            var affiliation = await affiliationOf(characterId, cancellationToken);
            var ownerCorporationId = Positive(Integer(structure["ownerCorpID"] ?? structure["corporationID"]));
            if (affiliation.Corporation == ownerCorporationId)
            {
                var profiles = await readTable("structureProfiles", cancellationToken);
                var accessGroups = await ReadStructureAccessGroupsAsync(profiles, (characterId, affiliation), cancellationToken);
                var services = CharacterDirectoryServices(
                    structure,
                    ownerCorporationId,
                    (characterId, affiliation),
                    profiles,
                    accessGroups,
                    typeRow.Row);
                info = StructureInfoPayload(structureId, structure, typeRow, services, headquartersWars: wars?[structureId]);
            }
            else
                info = BasicStructureInfoPayload(structureId, info);
        }

        return new Eve.Services.Core.PersistedStructureInfo(
            structureId,
            true,
            info,
            Text(structure["itemName"] ?? structure["name"]));
    }

public async ValueTask<IReadOnlyList<Eve.Services.Core.StructureDockingAccessSnapshot>> GetDockingAccessSnapshotsAsync(
        long characterId,
        long corporationId,
        long allianceId,
        IReadOnlyList<long> structureIds,
        CancellationToken cancellationToken)
    {
        if (characterId <= 0 || corporationId <= 0 || structureIds.Count == 0)
            return Array.Empty<Eve.Services.Core.StructureDockingAccessSnapshot>();

        var affiliation = await affiliationOf(characterId, cancellationToken);
        if (affiliation.Corporation != corporationId || (affiliation.Alliance ?? 0) != allianceId)
            return Array.Empty<Eve.Services.Core.StructureDockingAccessSnapshot>();

        var structures = readStructuresByIds is null
            ? await readTable("structures", cancellationToken)
            : await readStructuresByIds(structureIds.Where(id => id > 0).Distinct().ToArray(), cancellationToken);
        var profileState = await readTable("structureProfiles", cancellationToken);
        var accessGroupState = dockingAccessGroups is null ? await readTable("accessGroups", cancellationToken) : new JsonObject();
        return await BuildDockingAccessSnapshotsAsync(characterId, corporationId, allianceId, structureIds,
            structures, profileState, accessGroupState, cancellationToken);
    }

    internal async ValueTask<IReadOnlyList<Eve.Services.Core.StructureDockingAccessSnapshot>> GetDockingAccessSnapshotsForRowsAsync(
        long characterId, long corporationId, long allianceId, IReadOnlyList<long> structureIds,
        JsonObject structures, CancellationToken cancellationToken)
    {
        if (characterId <= 0 || corporationId <= 0 || structureIds.Count == 0)
            return Array.Empty<Eve.Services.Core.StructureDockingAccessSnapshot>();
        var affiliation = await affiliationOf(characterId, cancellationToken);
        if (affiliation.Corporation != corporationId || (affiliation.Alliance ?? 0) != allianceId)
            return Array.Empty<Eve.Services.Core.StructureDockingAccessSnapshot>();
        var profileState = await readTable("structureProfiles", cancellationToken);
        var accessGroupState = dockingAccessGroups is null ? await readTable("accessGroups", cancellationToken) : new JsonObject();
        return await BuildDockingAccessSnapshotsAsync(characterId, corporationId, allianceId, structureIds,
            structures, profileState, accessGroupState, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<Eve.Services.Core.StructureDockingAccessSnapshot>> BuildDockingAccessSnapshotsAsync(
        long characterId, long corporationId, long allianceId, IReadOnlyList<long> structureIds,
        JsonObject structures, JsonObject profileState, JsonObject accessGroupState, CancellationToken cancellationToken)
    {
        var result = new List<Eve.Services.Core.StructureDockingAccessSnapshot>();

        foreach (var structureId in structureIds.Distinct())
        {
            if (structureId <= 0 ||
                structures[structureId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonObject structure ||
                !IsPersistentlyDeployedStructure(structure, structureId))
                continue;

            var ownerCorporationId = Positive(Integer(structure["ownerCorpID"] ?? structure["corporationID"]));
            if (ownerCorporationId <= 0)
                continue;

            var access = DockingAccessLists(structure, ownerCorporationId, profileState, accessGroupState);
            result.Add(new Eve.Services.Core.StructureDockingAccessSnapshot(
                structureId,
                ownerCorporationId,
                Math.Max(0, Integer(structure["allianceID"])),
                PersistentlyDeployed: true,
                access.ProfileResolved,
                access.DockingSettingResolved,
                access.AccessLists));
        }

        if (dockingAccessGroups is not null)
        {
            var groupIds = result.SelectMany(snapshot => snapshot.AccessLists ?? [])
                .OfType<StructureAccessListSnapshot>().Select(list => list.AccessListId).Where(id => id > 0).Distinct().ToArray();
            var memberships = await dockingAccessGroups.ApplicableMembersAsync(
                new Eve.AccessGroups.Affiliation(characterId, corporationId, allianceId), groupIds, cancellationToken);
            for (var i = 0; i < result.Count; i++)
            {
                var snapshot = result[i];
                if (snapshot.AccessLists is not { } lists)
                    continue;
                result[i] = snapshot with
                {
                    AccessLists = lists.Select(list => list is { AccessListId: > 0 } &&
                            memberships.TryGetValue(list.AccessListId, out var members)
                        ? new StructureAccessListSnapshot(list.AccessListId, true,
                            members.Select(member => new StructureAccessListMember(member.MemberId,
                                member.Type is Eve.AccessGroups.MembershipType.Member or Eve.AccessGroups.MembershipType.Manager
                                    or Eve.AccessGroups.MembershipType.Admin)).ToArray())
                        : list).ToArray(),
                };
            }
        }
        return result;
    }

    public async ValueTask<PyDict> GetMyCharacterStructuresAsync(
        long characterId,
        long regionId,
        CancellationToken cancellationToken)
    {
        if (characterId <= 0)
            return new PyDict([]);
        var affiliation = await affiliationOf(characterId, cancellationToken);
        var corporationId = affiliation.Corporation ?? 0;
        var allianceId = affiliation.Alliance ?? 0;
        if (corporationId <= 0)
            return new PyDict([]);

        var state = readActiveStructures is null ? await readTable("structures", cancellationToken)
            : await readActiveStructures(cancellationToken);
        var candidateRows = state
            .Where(entry => entry.Value is JsonObject structure &&
                long.TryParse(entry.Key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var structureId) &&
                IsPersistentlyDeployedStructure(structure, structureId))
            .Select(entry => (Id: long.Parse(entry.Key, System.Globalization.CultureInfo.InvariantCulture), Row: (JsonObject)entry.Value!))
            .OrderBy(entry => entry.Id)
            .ToArray();
        var profiles = await readTable("structureProfiles", cancellationToken);
        var accessGroups = await ReadStructureAccessGroupsAsync(profiles, (characterId, affiliation), cancellationToken);
        var snapshots = await BuildDockingAccessSnapshotsAsync(
            characterId, corporationId, allianceId, candidateRows.Select(entry => entry.Id).ToArray(),
            state, profiles, dockingAccessGroups is null ? accessGroups : new JsonObject(), cancellationToken);
        var dockableIds = snapshots
            .Where(snapshot => Eve.Services.Core.StructureDirectoryService.CanDock(
                snapshot, snapshot.StructureId, characterId, corporationId, allianceId))
            .Select(snapshot => snapshot.StructureId)
            .ToHashSet();
        var wars = await ReadHeadquartersWarsAsync(dockableIds, cancellationToken);

        var access = (characterId, affiliation);
        var typeRows = await ReadStructureTypeRowsAsync(
            candidateRows.Where(entry => dockableIds.Contains(entry.Id)).Select(entry => entry.Row), cancellationToken);
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var (structureId, structure) in candidateRows)
        {
            if (!dockableIds.Contains(structureId))
                continue;
            var ownerCorporationId = Positive(Integer(structure["ownerCorpID"] ?? structure["corporationID"]));
            var services = CharacterDirectoryServices(structure, ownerCorporationId, access, profiles, accessGroups,
                typeRows.GetValueOrDefault(Integer(structure["typeID"])), includeSettingValues: true);
            entries.Add(new KeyValuePair<PyValue, PyValue>(
                InventoryWire.Id(structureId),
                Py.KeyVal(
                    ("typeID", InventoryWire.Id(Positive(Integer(structure["typeID"])))),
                    ("structureID", InventoryWire.Id(structureId)),
                    ("wars", StructureWars(structure["wars"], wars?[structureId])),
                    ("services", services),
                    ("ownerID", InventoryWire.Id(Positive(Integer(structure["ownerID"], ownerCorporationId)))),
                    ("solarSystemID", InventoryWire.Id(Positive(Integer(structure["solarSystemID"])))))));
        }

        if (regionId > 0 && stationCatalog is not null)
        {
            foreach (var station in stationCatalog.All.Where(station => station.RegionId == regionId).OrderBy(station => station.Id))
            {
                entries.Add(new KeyValuePair<PyValue, PyValue>(
                    InventoryWire.Id(station.Id),
                    NpcStationDirectoryPayload(station, stationCatalog.ServicesOf(station.Id))));
            }
        }

        return new PyDict(entries);
    }

    public async ValueTask<PyDict> GetMyCorporationStructuresAsync(
        long characterId,
        long corporationId,
        CancellationToken cancellationToken)
    {
        if (characterId <= 0 || corporationId <= 0)
            return new PyDict([]);
        var affiliation = await affiliationOf(characterId, cancellationToken);
        if (affiliation.Corporation != corporationId)
            return new PyDict([]);
        if (corporationStructureDirectoryAccessAsync is null ||
            !await corporationStructureDirectoryAccessAsync(characterId, corporationId, cancellationToken))
            throw CorporationStructureDirectoryDenied();
        return await ReadStructuresForCorporationAsync(corporationId, cancellationToken);
    }

    private static Eve.Services.MachoWrappedException CorporationStructureDirectoryDenied() =>
        Eve.Services.MachoErrors.ThrowUserError(
            "CrpAccessDenied",
            ("reason", new PyList([
                new PyInt(101),
                new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles"),
            ])));

    private async ValueTask<PyDict> ReadStructuresForCorporationAsync(
        long corporationId,
        CancellationToken cancellationToken,
        IReadOnlySet<long>? structureIds = null)
    {
        var state = await readTable("structures", cancellationToken);
        var rows = state
            .Where(entry => entry.Value is JsonObject structure &&
                long.TryParse(entry.Key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var structureId) &&
                IsPersistentlyDeployedStructure(structure, structureId) &&
                (structureIds is null || structureIds.Contains(structureId)) &&
                Positive(Integer(structure["ownerCorpID"] ?? structure["corporationID"])) == corporationId)
            .Select(entry => (Id: long.Parse(entry.Key, System.Globalization.CultureInfo.InvariantCulture), Row: (JsonObject)entry.Value!))
            .OrderBy(entry => entry.Id)
            .ToArray();
        var typeRows = await ReadStructureTypesAsync(rows.Select(entry => entry.Row), cancellationToken);
        var fuel = readFuelStatus is not null && rows.Length > 0
            ? await readFuelStatus(rows.ToDictionary(entry => entry.Id, entry => checked((int)Integer(entry.Row["typeID"]))), cancellationToken)
            : null;
        var wars = await ReadHeadquartersWarsAsync(rows.Select(entry => entry.Id), cancellationToken);
        return new PyDict(rows.Select(entry => new KeyValuePair<PyValue, PyValue>(
            new PyLong(entry.Id),
            StructureInfoPayload(
                entry.Id,
                entry.Row,
                typeRows.GetValueOrDefault(Positive(Integer(entry.Row["typeID"]))),
                fuel: fuel?.GetValueOrDefault(entry.Id),
                headquartersWars: wars?[entry.Id]))).ToArray());
    }

    private async Task<ILookup<long, long>?> ReadHeadquartersWarsAsync(IEnumerable<long> structureIds, CancellationToken cancellationToken)
    {
        if (readHeadquartersWars is null) return null;
        var ids = structureIds.ToArray();
        return ids.Length == 0 ? Enumerable.Empty<long>().ToLookup(id => id) : await readHeadquartersWars(ids, cancellationToken);
    }

    private async ValueTask<IReadOnlyDictionary<long, (Eve.Sde.SdeRow? Row, long CategoryId)>> ReadStructureTypesAsync(
        IEnumerable<JsonObject> structures, CancellationToken cancellationToken)
    {
        var types = await ReadStructureTypeRowsAsync(structures, cancellationToken);
        var groupIds = types.Values.Select(row => SdeInteger(row, "groupID")).Where(id => id > 0).Distinct().ToArray();
        var categories = groupIds.Length == 0
            ? new Dictionary<long, long>()
            : (await sde.ReadAsync("groups", groupIds, cancellationToken))
                .ToDictionary(group => group.Key, group => SdeInteger(group, "categoryID"));
        return types.ToDictionary(pair => pair.Key, pair =>
            ((Eve.Sde.SdeRow?)pair.Value, categories.GetValueOrDefault(SdeInteger(pair.Value, "groupID"), SdeInteger(pair.Value, "categoryID"))));
    }

    private async ValueTask<IReadOnlyDictionary<long, Eve.Sde.SdeRow>> ReadStructureTypeRowsAsync(
        IEnumerable<JsonObject> structures,
        CancellationToken cancellationToken)
    {
        if (sde is null)
            return new Dictionary<long, Eve.Sde.SdeRow>();
        var typeIds = structures
            .Select(structure => Positive(Integer(structure["typeID"])))
            .Where(typeId => typeId > 0)
            .Distinct()
            .ToArray();
        if (typeIds.Length == 0)
            return new Dictionary<long, Eve.Sde.SdeRow>();
        return (await sde.ReadAsync("types", typeIds, cancellationToken))
            .ToDictionary(row => row.Key);
    }




    public async ValueTask<PyValue> GetStructureMapDataAsync(
        long solarSystemId,
        CancellationToken cancellationToken)
    {
        if (sde is null || solarSystemId is <= 0 or > int.MaxValue)
            return new PyList([]);

        var state = readStructureMap is null
            ? await readTable("structures", cancellationToken)
            : await readStructureMap((int)solarSystemId, cancellationToken);
        var structures = new List<(long Id, JsonObject Row)>();
        foreach (var (key, node) in state)
        {
            if (node is not JsonObject row ||
                !long.TryParse(key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var structureId) ||
                !IsPersistentlyDeployedStructure(row, structureId) ||
                Integer(row["solarSystemID"]) != solarSystemId)
                continue;
            structures.Add((structureId, row));
        }
        structures.Sort(static (left, right) => left.Id.CompareTo(right.Id));

        var typeIds = structures.Select(entry => (long)Positive(Integer(entry.Row["typeID"]))).Distinct().ToArray();
        var types = (typeIds.Length == 0 ? [] : await sde.ReadAsync("types", typeIds, cancellationToken))
            .ToDictionary(row => row.Key);

        var descriptor = Descriptor.FromHeader(new PyObjectEx(
            ObjectExKind.Ex1,
            Py.Tuple(
                new PyToken("blue.DBRowDescriptor"),
                Py.Tuple(Py.Tuple(
                    Py.Tuple(new PyStr("groupID"), new PyInt(0x03)),
                    Py.Tuple(new PyStr("typeID"), new PyInt(0x03)),
                    Py.Tuple(new PyStr("itemID"), new PyInt(0x14)),
                    Py.Tuple(new PyStr("itemName"), new PyInt(0x82)),
                    Py.Tuple(new PyStr("locationID"), new PyInt(0x03)),
                    Py.Tuple(new PyStr("orbitID"), new PyInt(0x03)),
                    Py.Tuple(new PyStr("connector"), new PyInt(0x0b)),
                    Py.Tuple(new PyStr("x"), new PyInt(0x05)),
                    Py.Tuple(new PyStr("y"), new PyInt(0x05)),
                    Py.Tuple(new PyStr("z"), new PyInt(0x05)),
                    Py.Tuple(new PyStr("celestialIndex"), new PyInt(0x03)),
                    Py.Tuple(new PyStr("orbitIndex"), new PyInt(0x03))))),
            [],
            []));

        static double Coordinate(JsonNode? node) =>
            double.TryParse(node?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
                    ? value
                    : 0;

        var rows = new List<PyValue>(structures.Count);
        foreach (var (structureId, row) in structures)
        {
            var typeId = Positive(Integer(row["typeID"]));
            var groupId = types.TryGetValue(typeId, out var typeRow)
                ? Positive(SdeInteger(typeRow, "groupID"))
                : 0;
            var ownerId = Positive(Integer(row["ownerID"], Positive(Integer(row["ownerCorpID"] ?? row["corporationID"]))));
            var position = row["position"] as JsonObject;
            var name = Text(row["itemName"] ?? row["name"]);
            rows.Add(new PyPackedRow(descriptor, [
                new PyInt(groupId),
                new PyInt(typeId),
                new PyLong(structureId),
                new PyWString(name),
                new PyInt(solarSystemId),
                new PyInt(ownerId),
                PyBool.False,
                new PyReal(Coordinate(position?["x"])),
                new PyReal(Coordinate(position?["y"])),
                new PyReal(Coordinate(position?["z"])),
                PyNone.Instance,
                PyNone.Instance,
            ]));
        }

        return new PyObjectEx(
            ObjectExKind.Ex2,
            Py.Tuple(
                Py.Tuple(new PyToken("carbon.common.script.sys.crowset.CRowset")),
                Py.Dict(("header", descriptor.Header))),
            rows,
            []);
    }

    public async ValueTask<PyValue> GetMyAccessibleOnlineCynoBeaconStructuresAsync(ServiceCall call)
    {
        var access = await ReadAccessContextAsync(call, call.Cancellation);
        if (access.CharacterId <= 0)
            return new PyList([]);

        var state = await readTable("structures", call.Cancellation);
        var profiles = await readTable("structureProfiles", call.Cancellation);
        var groups = await ReadStructureAccessGroupsAsync(profiles, access, call.Cancellation);
        var rows = new List<(long Id, PyValue Row)>();
        foreach (var (key, node) in state)
        {
            if (node is not JsonObject structure ||
                !long.TryParse(key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var structureId) ||
                !IsPersistentlyDeployedStructure(structure, structureId) ||
                Integer(structure["typeID"]) != 35840 ||
                Integer((structure["serviceStates"] as JsonObject)?["16"]) != 1)
                continue;

            var ownerCorporationId = Positive(Integer(structure["ownerCorpID"] ?? structure["corporationID"]));
            if (ownerCorporationId <= 0 ||
                !ProfileSettingAllows(
                    structure,
                    ownerCorporationId,
                    access,
                    profiles,
                    groups,
                    35))
                continue;

            var solarSystemId = Positive(Integer(structure["solarSystemID"]));
            if (solarSystemId <= 0 ||
                (cynoJammedAsync is not null && await cynoJammedAsync(solarSystemId, call.Cancellation)))
                continue;

            var ownerId = Positive(Integer(structure["ownerID"], ownerCorporationId));
            var stateId = Integer(structure["state"]);
            var name = Text(structure["itemName"] ?? structure["name"]);
            if (name.Length == 0)
                name = $"Structure {structureId}";
            rows.Add((structureId, new PyList([
                new PyInt(structureId),
                new PyInt(Positive(Integer(structure["typeID"]))),
                new PyInt(ownerId),
                new PyInt(solarSystemId),
                new PyInt(stateId),
                new PyStr(name),
            ])));
        }

        return new PyList(rows
            .OrderBy(entry => entry.Id)
            .Select(entry => entry.Row)
            .ToArray());
    }

    public async ValueTask<PyValue> GetSolarSystemsWithBeaconsAsync(CancellationToken cancellationToken)
    {
        var structures = await readTable("structures", cancellationToken);
        var systems = new SortedSet<long>();
        var jammedBySystem = new Dictionary<long, bool>();
        foreach (var (key, node) in structures)
        {
            if (node is not JsonObject structure ||
                !long.TryParse(key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var structureId) ||
                !IsPersistentlyDeployedStructure(structure, structureId) ||
                Integer(structure["typeID"]) != 35840 ||
                Integer((structure["serviceStates"] as JsonObject)?["16"]) != 1)
                continue;
            var solarSystemId = Positive(Integer(structure["solarSystemID"]));
            if (solarSystemId <= 0)
                continue;
            if (cynoJammedAsync is not null)
            {
                if (!jammedBySystem.TryGetValue(solarSystemId, out var jammed))
                {
                    jammed = await cynoJammedAsync(solarSystemId, cancellationToken);
                    jammedBySystem.Add(solarSystemId, jammed);
                }
                if (jammed)
                    continue;
            }
            systems.Add(solarSystemId);
        }

        return new PyList(systems.Select(id => (PyValue)new PyInt(id)).ToArray());
    }

public async ValueTask<bool> IsValidWarHQAsync(
        ServiceCall call,
        long ownerId,
        long structureId,
        CancellationToken cancellationToken)
    {
        if (ownerId <= 0 || structureId <= 0) return false;
        return (await ValidWarHeadquartersAsync(call, ownerId, structureId, cancellationToken)).Count != 0;
    }



    public async ValueTask<PyValue> GetValidWarHQsAsync(
        ServiceCall call,
        long ownerId,
        CancellationToken cancellationToken) =>
        new PyList(await ValidWarHeadquartersAsync(call, ownerId, null, cancellationToken));

    private async Task<IReadOnlyList<PyValue>> ValidWarHeadquartersAsync(
        ServiceCall call, long ownerId, long? requestedStructureId, CancellationToken cancellationToken)
    {
        var characterId = call.Session?.CharacterId ?? 0;
        var corporationId = call.Session?.GetInt("corpid") ?? 0;
        var allianceId = call.Session?.GetInt("allianceid") ?? 0;
        if (characterId <= 0 || ownerId <= 0 ||
            (ownerId != corporationId && ownerId != allianceId))
            return [];

        var state = readWarHeadquarters is null
            ? await readTable("structures", cancellationToken)
            : await readWarHeadquarters(ownerId, ownerId == allianceId, requestedStructureId, cancellationToken);
        var structures = new List<(long Id, JsonObject Row)>();
        foreach (var (key, node) in state)
        {
            if (node is not JsonObject structure ||
                !long.TryParse(key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var structureId) ||
                (requestedStructureId.HasValue && requestedStructureId.Value != structureId) ||
                !IsPersistentlyDeployedStructure(structure, structureId))
                continue;
            var ownerCorporationId = Positive(Integer(structure["ownerCorpID"] ?? structure["ownerID"]));
            var ownerAllianceId = Positive(Integer(structure["allianceID"]));
            if (readWarHeadquarters is null && ownerCorporationId != ownerId && ownerAllianceId != ownerId)
                continue;
            structures.Add((structureId, structure));
        }

        if (structures.Count == 0)
            return [];

        var typeRows = await sde.ReadAsync(
            "types", structures.Select(entry => (long)Positive(Integer(entry.Row["typeID"]))).Distinct(), cancellationToken);
        var types = typeRows.ToDictionary(row => row.Key);
        var groupRows = await sde.ReadAsync("groups", typeRows.Select(row => (long)SdeInteger(row, "groupID"))
            .Where(id => id > 0).Distinct(), cancellationToken);
        var groups = groupRows.ToDictionary(row => row.Key);
        var systemRows = await sde.ReadAsync(
            "mapSolarSystems", structures.Select(entry => (long)Positive(Integer(entry.Row["solarSystemID"]))).Distinct(), cancellationToken);
        var systems = systemRows.ToDictionary(row => row.Key);

        var headquartersWars = requestedStructureId is null
            ? await ReadHeadquartersWarsAsync(structures.Select(entry => entry.Id), cancellationToken)
            : null;
        var valid = new List<(long Id, PyValue Payload)>();
        foreach (var (structureId, structure) in structures)
        {
            var typeId = Positive(Integer(structure["typeID"]));
            var solarSystemId = Positive(Integer(structure["solarSystemID"]));
            if (!types.TryGetValue(typeId, out var type)) continue;
            var groupId = SdeInteger(type, "groupID");
            // The published SDE puts category on groups; citadels, engineering complexes and refineries are dockable.
            var dockable = groupId > 0
                ? IsDockableUpwellGroup(groupId) && groups.TryGetValue(groupId, out var group) && SdeInteger(group, "categoryID") == 65
                : SdeInteger(type, "categoryID") == 65 && SdeBoolean(type, "dockable");
            if (!dockable ||
                !systems.TryGetValue(solarSystemId, out var system) ||
                (system.Doc.TryGetProperty("securityStatus", out _) ? SdeDouble(system, "securityStatus") : SdeDouble(system, "security")) < 0.45)
                continue;

            var ownerCorporationId = Positive(Integer(structure["ownerCorpID"] ?? structure["ownerID"]));
            var ownerIdForPayload = Positive(Integer(structure["ownerID"], ownerCorporationId));
            var itemName = Text(structure["itemName"] ?? structure["name"]);
            if (itemName.Length == 0)
                itemName = $"Structure {structureId}";
            var upkeepState = Positive(Integer(structure["upkeepState"], 1));
            var inSpace = structure["inSpace"] is JsonValue inSpaceValue &&
                inSpaceValue.TryGetValue<bool>(out var isInSpace) && !isInSpace
                    ? new PyInt(0)
                    : new PyInt(1);
            var payload = Py.KeyVal(
                ("typeID", new PyInt(typeId)),
                ("structureID", new PyInt(structureId)),
                ("upkeepState", new PyInt(upkeepState)),
                ("wars", StructureWars(structure["wars"], headquartersWars?[structureId])),
                ("ownerID", new PyInt(ownerIdForPayload)),
                ("solarSystemID", new PyInt(solarSystemId)),
                ("itemName", new PyStr(itemName)),
                ("inSpace", inSpace));
            valid.Add((structureId, payload));
        }

        return valid
            .OrderBy(entry => entry.Id)
            .Select(entry => entry.Payload)
            .ToArray();
    }

    public async ValueTask<bool> SetStructureDescriptionAsync(ServiceCall call)
    {
        if (setDescriptionAsync is null)
            return false;
        var characterId = call.Session?.CharacterId ?? 0;
        var corporationId = call.Session?.GetInt("corpid") ?? 0;
        var structureId = call.Arg(0) switch
        {
            PyInt id when id.Value > 0 => id.Value,
            PyLong id when id.Value > 0 => id.Value,
            _ => 0,
        };
        if (characterId <= 0 || corporationId <= 0 || structureId <= 0 || stationManagerOfAsync is null)
            return false;

        var affiliation = await affiliationOf(characterId, call.Cancellation);
        if (affiliation.Corporation != corporationId ||
            !await stationManagerOfAsync(characterId, corporationId, call.Cancellation))
            return false;

        var state = await readTable("structures", call.Cancellation);
        var key = structureId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (state[key] is not JsonObject structure ||
            !IsPersistentlyDeployedStructure(structure, structureId) ||
            Positive(Integer(structure["ownerCorpID"] ?? structure["ownerID"])) != corporationId)
            return false;

        var text = call.Arg(1) switch
        {
            var value when Eve.Macho.JsSemantics.StringValue(value) is not null => Eve.Macho.JsSemantics.StringValue(value)!,
            PyBytes value => System.Text.Encoding.UTF8.GetString(value.Value.Span),
            PyInt value => value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PyLong value => value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PyReal value => value.Value.ToString("G", System.Globalization.CultureInfo.InvariantCulture),
            PyBool value => value.Value ? "True" : "False",
            _ => string.Empty,
        };
        var description = text[..Math.Min(1000, text.Length)];

        await setDescriptionAsync(structureId, description, call.Cancellation);
        return true;
    }

    public async ValueTask<IReadOnlyList<long>> GetStructureIdsInSolarSystemAsync(
        long solarSystemId,
        CancellationToken cancellationToken)
    {
        if (solarSystemId <= 0)
            return Array.Empty<long>();

        var state = readStructuresInSystem is null || solarSystemId > int.MaxValue
            ? await readTable("structures", cancellationToken)
            : await readStructuresInSystem((int)solarSystemId, cancellationToken);
        var ids = new List<long>();
        foreach (var (key, node) in state)
        {
            if (node is JsonObject structure &&
                long.TryParse(key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var structureId) &&
                IsPersistentlyDeployedStructure(structure, structureId) &&
                Integer(structure["solarSystemID"]) == solarSystemId &&
                (Integer((structure["serviceStates"] as JsonObject)?["1"],
                    HasBuiltInDocking(Integer(structure["typeID"]), Integer(structure["unanchoring"])) ? ServiceState.Online : 0) == ServiceState.Online))
                ids.Add(structureId);
        }

        ids.Sort();
        return ids;
    }

    internal bool HasBuiltInDocking(long typeId, long unanchorEndsMs) =>
        unanchorEndsMs <= 0 && HasStandardHullServices(typeId);

    private bool HasStandardHullServices(long typeId) =>
        typeId is > 0 and <= int.MaxValue && hasStandardHullServices?.Invoke((int)typeId) == true;

    internal readonly record struct StructureSettingsContext(
        JsonObject Structure,
        JsonObject Profile,
        JsonObject ProfileState,
        JsonObject AccessGroupState,
        long OwnerCorporationId,
        long OwnerAllianceId,
        long CharacterId,
        Eve.Relations.Affiliation Affiliation);

    private static bool IsDockableUpwellGroup(long groupId) => groupId is 1404 or 1406 or 1657;

    internal async ValueTask<IReadOnlySet<long>> AccessibleMarketsAsync(long characterId, long[] ids, CancellationToken token)
    {
        var visible = new HashSet<long>();
        if (characterId <= 0 || ids.Length == 0) return visible;
        var structures = readStructuresByIds is { } readRequestedStructures
            ? await readRequestedStructures(ids, token)
            : await readTable("structures", token);
        var profiles = await readTable("structureProfiles", token);
        var affiliation = await affiliationOf(characterId, token);
        var shared = (profiles, await ReadStructureAccessGroupsAsync(profiles, (characterId, affiliation), token), affiliation);
        foreach (var id in ids)
        {
            if (structures[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonObject row) continue;
            var context = await ReadStructureSettingsContextAsync(characterId, id, token, row, shared);
            if (context is { } access && HasService(access, StructureServiceIds.Market, null,
                HasStandardHullServices(Integer(row["typeID"]))))
                visible.Add(id);
        }
        return visible;
    }

    private async Task<JsonObject> ReadStructureAccessGroupsAsync(JsonObject profileState,
        (long CharacterId, Eve.Relations.Affiliation Affiliation) access, CancellationToken cancellationToken)
    {
        var legacy = await readTable("accessGroups", cancellationToken);
        if (dockingAccessGroups is null || access.CharacterId <= 0)
            return legacy;

        var profiles = profileState["profilesByID"] as JsonObject ?? profileState;
        var groupIds = profiles.Select(pair => pair.Value).OfType<JsonObject>()
            .Select(profile => profile["settingsBySettingID"]).OfType<JsonObject>()
            .SelectMany(settings => settings.Select(pair => pair.Value).OfType<JsonArray>())
            .SelectMany(entries => entries.OfType<JsonObject>())
            .Select(entry => Integer(entry["groupID"])).Where(id => id > 0).Distinct().ToArray();
        var members = await dockingAccessGroups.ApplicableMembersAsync(
            new Eve.AccessGroups.Affiliation(access.CharacterId, access.Affiliation.Corporation ?? 0, access.Affiliation.Alliance ?? 0),
            groupIds, cancellationToken, includeDeleted: true);
        if (members.Count == 0)
            return legacy;

        var effective = (JsonObject)legacy.DeepClone();
        foreach (var (id, entries) in members)
        {
            effective[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["members"] = new JsonArray(entries.Select(member => (JsonNode)new JsonObject
                {
                    ["memberID"] = member.MemberId,
                    ["membershipType"] = (int)member.Type,
                }).ToArray()),
            };
        }
        return effective;
    }

    internal async ValueTask<StructureSettingsContext?> ReadStructureSettingsContextAsync(
        long characterId,
        long structureId,
        CancellationToken cancellationToken,
        JsonObject? structure = null,
        (JsonObject Profiles, JsonObject Groups, Eve.Relations.Affiliation Affiliation)? shared = null)
    {
        if (characterId <= 0 || structureId <= 0)
            return null;

        structure ??= (await readTable("structures", cancellationToken))[structureId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;
        if (structure is null || !IsPersistentlyDeployedStructure(structure, structureId))
            return null;

        var ownerCorporationId = Positive(Integer(structure["ownerCorpID"] ?? structure["corporationID"]));
        if (ownerCorporationId <= 0)
            return null;
        var ownerAllianceId = Math.Max(0, Integer(structure["allianceID"]));

        var profileId = Integer(structure["profileID"]);
        if (profileId < 0)
            return null;
        var profileState = shared?.Profiles ?? await readTable("structureProfiles", cancellationToken);
        var profiles = profileState["profilesByID"] as JsonObject ?? profileState;
        JsonObject? profile = profileId > 0
            ? profiles[profileId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject
            : profiles.Select(pair => pair.Value)
                .OfType<JsonObject>()
                .FirstOrDefault(candidate =>
                    Integer(candidate["corporationID"]) == ownerCorporationId && Truthy(candidate["isDefault"]));

        if (profileId > 0 &&
            (profile is null || Integer(profile["corporationID"]) != ownerCorporationId))
            return null;
        if (profile is not null && Integer(profile["corporationID"]) != ownerCorporationId)
            return null;
        if (profile is null)
        {
            if (profileId > 0)
                return null;
            profile = new JsonObject
            {
                ["corporationID"] = ownerCorporationId,
                ["isDefault"] = true,
                ["settingsBySettingID"] = new JsonObject(),
            };
        }
        else if (profile["settingsBySettingID"] is not JsonObject)
        {
            if (profileId > 0 && !Truthy(profile["isDefault"]))
                return null;
            profile["settingsBySettingID"] = new JsonObject();
        }

        var affiliation = shared?.Affiliation ?? await affiliationOf(characterId, cancellationToken);
        var accessGroupState = shared?.Groups ?? await ReadStructureAccessGroupsAsync(profileState, (characterId, affiliation), cancellationToken);
        return new StructureSettingsContext(
            structure,
            profile,
            profileState,
            accessGroupState,
            ownerCorporationId,
            ownerAllianceId,
            characterId,
            affiliation);
    }

    private async ValueTask<(long CharacterId, Eve.Relations.Affiliation Affiliation)> ReadAccessContextAsync(
        ServiceCall call,
        CancellationToken cancellationToken)
    {
        var characterId = call.Session.CharacterId.GetValueOrDefault();
        if (characterId <= 0)
            return (0, new Eve.Relations.Affiliation(null, null, null));
        return (characterId, await affiliationOf(characterId, cancellationToken));
    }

    private static bool AllowedMembership(JsonObject member)
    {
        var membership = Integer(member["membershipType"], 0);
        return membership is 0 or 1 or 2;
    }

    private static PyValue BridgeMapPayload(Bridge bridge)
    {
        var owner = Integer(bridge.Value["ownerCorpID"]);
        if (owner <= 0)
            owner = Integer(bridge.Value["ownerID"]);
        var name = Text(bridge.Value["itemName"]);
        if (name.Length == 0)
            name = Text(bridge.Value["name"]);
        if (name.Length == 0)
            name = "Ansiblex Jump Bridge";
        return Py.KeyVal(
            ("structureID", new PyInt(bridge.Id)),
            ("itemID", new PyInt(bridge.Id)),
            ("typeID", new PyInt(Integer(bridge.Value["typeID"]))),
            ("solarSystemID", new PyInt(bridge.SolarSystemId)),
            ("ownerID", owner > 0 ? new PyInt(owner) : PyNone.Instance),
            ("corporationID", owner > 0 ? new PyInt(owner) : PyNone.Instance),
            ("allianceID", Integer(bridge.Value["allianceID"]) > 0 ? new PyInt(Integer(bridge.Value["allianceID"])) : PyNone.Instance),
            ("itemName", new PyStr(name)),
            ("structureName", new PyStr(name)),
            ("destinationSolarsystemID", bridge.DestinationSolarSystemId > 0 ? new PyInt(bridge.DestinationSolarSystemId) : PyNone.Instance));
    }

    private static PyValue NearbyBridgePayload(Bridge bridge, long currentSystem)
    {
        var owner = Integer(bridge.Value["ownerCorpID"]);
        if (owner <= 0)
            owner = Integer(bridge.Value["ownerID"]);
        var name = Text(bridge.Value["itemName"]);
        if (name.Length == 0)
            name = Text(bridge.Value["name"]);
        if (name.Length == 0)
            name = "Ansiblex Jump Bridge";
        return Py.KeyVal(
            ("structureID", new PyInt(bridge.Id)),
            ("typeID", new PyInt(Integer(bridge.Value["typeID"]))),
            ("solarSystemID", new PyInt(bridge.SolarSystemId)),
            ("ownerID", owner > 0 ? new PyInt(owner) : PyNone.Instance),
            ("structureName", new PyStr(name)),
            ("destinationSolarsystemID", bridge.DestinationSolarSystemId > 0 ? new PyInt(bridge.DestinationSolarSystemId) : PyNone.Instance),
            ("alignedToCurrentSystem", PyValue.Of(bridge.DestinationSolarSystemId > 0 && bridge.DestinationSolarSystemId == currentSystem)));
    }

    private static PyValue EmptyJumpBridgeAccess() =>
        new PyTuple([new PyList([]), new PyList([]), new PyList([])]);

    private static long Positive(long value) => value > 0 ? value : 0;
    private static long Integer(JsonNode? value, long fallback = 0) =>
        long.TryParse(value?.ToString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : fallback;
    private static string Text(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : "";
    private static bool Truthy(JsonNode? value)
    {
        if (value is null)
            return false;
        if (value is JsonValue scalar && scalar.TryGetValue<bool>(out var boolean))
            return boolean;
        if (double.TryParse(value.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number))
            return number != 0;
        return value.ToString().Length > 0;
    }

    private static long SdeInteger(Eve.Sde.SdeRow? row, string field)
    {
        if (row is null || !row.Doc.TryGetProperty(field, out var value))
            return 0;
        if (value.TryGetInt64(out var integer))
            return integer;
        return value.TryGetDouble(out var number) && double.IsFinite(number)
            ? (long)Math.Truncate(number)
            : 0;
    }

    private static double SdeDouble(Eve.Sde.SdeRow row, string field) =>
        row.Doc.TryGetProperty(field, out var value) &&
        value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : 0;

    private static bool SdeBoolean(Eve.Sde.SdeRow row, string field)
    {
        if (!row.Doc.TryGetProperty(field, out var value))
            return false;
        if (value.ValueKind is System.Text.Json.JsonValueKind.True)
            return true;
        if (value.ValueKind is System.Text.Json.JsonValueKind.Number)
            return value.TryGetInt64(out var integer) && integer != 0;
        return false;
    }

    private static PyValue StructureSettingValue(JsonNode? value)
    {
        if (value is null)
            return PyBool.True;
        if (value is JsonValue scalar)
        {
            if (scalar.TryGetValue<bool>(out var boolean))
                return PyValue.Of(boolean);
            if (scalar.TryGetValue<int>(out var int32))
                return new PyInt(int32);
            if (scalar.TryGetValue<long>(out var int64))
                return new PyLong(int64);
            if (scalar.TryGetValue<double>(out var real) && double.IsFinite(real))
                return new PyReal(real);
            if (scalar.TryGetValue<string>(out var text))
                return new PyStr(text);
        }
        return new PyStr(value.ToString());
    }
}
