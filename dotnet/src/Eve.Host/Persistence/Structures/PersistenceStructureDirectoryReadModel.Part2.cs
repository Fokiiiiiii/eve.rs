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
using Eve.Structures;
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

public sealed partial class PersistenceStructureDirectoryReadModel
{
    private static int? SettingIdForService(long serviceId) => serviceId switch
    {
        DockingServiceId or 2 or 8 or StructureServiceIds.Insurance or 11 => DockAccessSettingId,
        4 => 3,
        5 => 4,
        6 => 23,
        20 or 21 or 30 or 40 => 0,
        3 => 20,
        JumpBridgeServiceId => JumpBridgeAccessSettingId,
        18 => 36,
        22 => 29,
        23 => 30,
        24 => 31,
        31 or 32 or 33 => 32,
        34 => 33,
        41 => 28,
        42 => 26,
        43 => 27,
        14 => 17,
        16 => 35,
        _ => null,
    };

    private sealed record Bridge(long Id, long SolarSystemId, long DestinationSolarSystemId, JsonObject Value);

    internal static bool IsPersistentlyDeployedStructure(JsonObject structure, long structureId)
    {
        var storedId = Positive(StoredJson.Integer(structure["structureID"] ?? structure["itemID"], structureId));
        return structureId > 0 && storedId == structureId &&
            Positive(StoredJson.Integer(structure["typeID"])) > 0 &&
            Positive(StoredJson.Integer(structure["solarSystemID"])) > 0 &&
            Positive(StoredJson.Integer(structure["ownerCorpID"] ?? structure["corporationID"])) > 0 &&
            !Truthy(structure["destroyedAt"]);
    }

    private static PyValue BasicStructureInfoPayload(long structureId, PyValue fullInfo)
    {
        var fields = fullInfo is PyObject { Name: PyStr { Value: "util.KeyVal" }, Args: PyDict keyVal }
            ? keyVal.Entries
            : Array.Empty<KeyValuePair<PyValue, PyValue>>();
        PyValue Read(string name) => fields.FirstOrDefault(entry => entry.Key is PyStr key && key.Value == name).Value
            ?? PyNone.Instance;
        return Py.KeyVal(
            ("typeID", Read("typeID")),
            ("structureID", new PyLong(structureId)),
            ("upkeepState", Read("upkeepState")),
            ("unanchoring", Read("unanchoring")),
            ("wars", Read("wars")),
            ("ownerID", Read("ownerID")),
            ("solarSystemID", Read("solarSystemID")),
            ("itemName", Read("itemName")),
            ("inSpace", Read("inSpace")));
    }

    private PyValue StructureInfoPayload(
        long structureId,
        JsonObject structure,
        (Eve.Sde.SdeRow? Row, long CategoryId) type,
        PyDict? accessibleServices = null,
        StructureFuelStatus? fuel = null,
        IEnumerable<long>? headquartersWars = null)
    {
        var ownerCorporationId = Positive(StoredJson.Integer(structure["ownerCorpID"] ?? structure["corporationID"]));
        var ownerId = Positive(StoredJson.Integer(structure["ownerID"], ownerCorporationId));
        var allianceId = Positive(StoredJson.Integer(structure["allianceID"]));
        var typeId = Positive(StoredJson.Integer(structure["typeID"]));
        var systemId = Positive(StoredJson.Integer(structure["solarSystemID"]));
        var typeRow = type.Row;
        var profileId = Positive(StoredJson.Integer(structure["profileID"], 1));
        if (profileId == 0)
            profileId = 1;
        var itemName = StoredJson.Text(structure["itemName"] ?? structure["name"]);
        if (itemName.Length == 0 && typeRow is not null && typeRow.Doc.TryGetProperty("name", out var typeName))
            itemName = Eve.Sde.SdeReader.English(typeName);
        if (itemName.Length == 0)
            itemName = $"Structure {structureId}";

        var services = EffectiveServiceStates(structure, typeRow);
        var serviceEntries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var (key, value) in services)
        {
            if (!long.TryParse(key, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var serviceId) ||
                serviceId <= 0 || serviceId > 9_007_199_254_740_991L)
                continue;
            var state = StoredJson.Integer(value, long.MinValue);
            if (state != long.MinValue)
                serviceEntries.Add(new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(serviceId), new PyInt(state)));
        }

        var position = structure["position"] as JsonObject;
        var stateEndsAt = Positive(StoredJson.Integer(structure["stateEndsAt"]));
        var nextReinforceApply = Positive(StoredJson.Integer(structure["nextReinforceApply"]));
        var fuelExpiresAt = fuel?.ExpiresAtMs ?? (fuel is null || !HasStandardHullServices(typeId)
            ? Positive(StoredJson.Integer(structure["fuelExpiresAt"])) : 0);
        var unanchoring = Positive(StoredJson.Integer(structure["unanchoring"]));
        return Py.KeyVal(
            ("itemID", InventoryWire.Id(structureId)),
            ("structureID", InventoryWire.Id(structureId)),
            ("itemName", new PyStr(itemName)),
            ("solarSystemID", InventoryWire.Id(systemId)),
            ("locationID", InventoryWire.Id(systemId)),
            ("ownerID", ownerId > 0 ? InventoryWire.Id(ownerId) : PyNone.Instance),
            ("allianceID", allianceId > 0 ? InventoryWire.Id(allianceId) : PyNone.Instance),
            ("typeID", InventoryWire.Id(typeId)),
            ("groupID", InventoryWire.Id(SdeInteger(typeRow, "groupID"))),
            ("categoryID", InventoryWire.Id(type.CategoryId)),
            ("position", Py.KeyVal(
                ("x", new PyReal(StoredJson.Number(position?["x"]))),
                ("y", new PyReal(StoredJson.Number(position?["y"]))),
                ("z", new PyReal(StoredJson.Number(position?["z"]))))),
            ("inSpace", PyBool.True),
            ("profileID", new PyInt((int)profileId)),
            ("services", accessibleServices ?? new PyDict(serviceEntries)),
            ("fuelExpires", fuelExpiresAt > 0 ? new PyLong(Py.FileTimeFromUnixMs(fuelExpiresAt)) : PyNone.Instance),
            ("upkeepState", new PyInt((int)Positive(StoredJson.Integer(structure["upkeepState"], 1)))),
            ("state", new PyInt((int)StoredJson.Integer(structure["state"]))),
            ("timerEnd", stateEndsAt > 0 ? new PyLong(Py.FileTimeFromUnixMs(stateEndsAt)) : PyNone.Instance),
            ("reinforce_weekday", new PyInt((int)StoredJson.Integer(structure["reinforceWeekday"]))),
            ("reinforce_hour", new PyInt((int)StoredJson.Integer(structure["reinforceHour"]))),
            ("next_reinforce_weekday", nextReinforceApply > 0 ? new PyInt((int)StoredJson.Integer(structure["nextReinforceWeekday"])) : PyNone.Instance),
            ("next_reinforce_hour", nextReinforceApply > 0 ? new PyInt((int)StoredJson.Integer(structure["nextReinforceHour"])) : PyNone.Instance),
            ("next_reinforce_apply", nextReinforceApply > 0 ? new PyLong(Py.FileTimeFromUnixMs(nextReinforceApply)) : PyNone.Instance),
            ("unanchoring", unanchoring > 0 ? new PyLong(Py.FileTimeFromUnixMs(unanchoring)) : PyNone.Instance),
            ("liquidOzoneQty", new PyInt(fuel?.LiquidOzoneQuantity ?? Positive(StoredJson.Integer(structure["liquidOzoneQty"])))),
            ("wars", StructureWars(structure["wars"], headquartersWars)),
            ("corporationID", InventoryWire.Id(ownerCorporationId)),
            ("ownerCorpID", InventoryWire.Id(ownerCorporationId)));
    }

    private static PyList StructureWars(JsonNode? value, IEnumerable<long>? headquartersWars) =>
        new(headquartersWars is not null ? [.. headquartersWars.Select(id => (PyValue)InventoryWire.Id(id))]
            : value is JsonArray wars
            ? wars.Select(war => Positive(StoredJson.Integer(war)))
                .Where(warId => warId > 0)
                .Select(warId => (PyValue)InventoryWire.Id(warId))
                .ToArray()
            : []);

    private IEnumerable<KeyValuePair<string, JsonNode?>> EffectiveServiceStates(
        JsonObject structure, Eve.Sde.SdeRow? typeRow)
    {
        var stored = structure["serviceStates"] as JsonObject ?? structure["services"] as JsonObject;
        if (stored is not null)
            foreach (var service in stored)
                yield return service;

        var standardHull = HasStandardHullServices(StoredJson.Integer(structure["typeID"]));
        foreach (var serviceId in BuiltInServiceIds)
        {
            var key = serviceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (stored?.ContainsKey(key) != true && IsDefaultServiceOnline(structure, serviceId, typeRow, standardHull))
                yield return new(key, JsonValue.Create(ServiceState.Online));
        }
    }

    private static readonly int[] BuiltInServiceIds =
        [StructureServiceIds.Docking, StructureServiceIds.Fitting, StructureServiceIds.Repair, StructureServiceIds.Insurance];

    private PyDict CharacterDirectoryServices(
        JsonObject structure,
        long ownerCorporationId,
        (long CharacterId, Eve.Relations.Affiliation Affiliation) access,
        JsonObject profileState,
        JsonObject accessGroupState,
        Eve.Sde.SdeRow? typeRow,
        bool includeSettingValues = false)
    {
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var (key, node) in EffectiveServiceStates(structure, typeRow))
        {
            if (!long.TryParse(key, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var serviceId) ||
                serviceId <= 0 || serviceId > 9_007_199_254_740_991L ||
                StoredJson.Integer(node, long.MinValue) != ServiceState.Online ||
                SettingIdForService(serviceId) is not { } settingId)
                continue;

            var manufacturingTax = includeSettingValues && serviceId is
                >= StructureServiceIds.ManufacturingBasic and <= StructureServiceIds.ManufacturingSupercapital;
            if (!TryResolveProfileSetting(structure, ownerCorporationId, access, profileState, accessGroupState,
                    settingId, out var value, showOwnedManufacturing: manufacturingTax))
                continue;

            // The browser groups services by key and formats non-null manufacturing values as tax percentages.
            PyValue display = new PyInt(ServiceState.Online);
            if (includeSettingValues && value is not null)
                display = StructureSettingValue(value);
            else if (manufacturingTax)
                display = PyNone.Instance;
            entries.Add(new(InventoryWire.Id(serviceId), display));
        }
        return new PyDict(entries);
    }

    private const string InsuranceServiceKey = "9";

    private static bool IsDefaultServiceOnline(JsonObject structure, long serviceId, Eve.Sde.SdeRow? typeRow, bool standardHull)
    {
        var state = StoredJson.Integer(structure["state"]);
        var unanchoring = Truthy(structure["unanchoring"]);
        if (standardHull)
        {
            if (serviceId == StructureServiceIds.Docking)
                return !unanchoring;
            return (serviceId is StructureServiceIds.Fitting or StructureServiceIds.Repair or StructureServiceIds.Insurance) &&
                state is StructureState.OnlineDeprecated or StructureState.FittingInvulnerable
                    or StructureState.ShieldVulnerable or StructureState.ArmorReinforce or StructureState.ArmorVulnerable;
        }
        return serviceId == StructureServiceIds.Insurance && typeRow is not null &&
            IsDockableUpwellGroup(SdeInteger(typeRow, "groupID")) && state != StructureState.Unanchored && !unanchoring;
    }

    private static PyValue NpcStationDirectoryPayload(Eve.Universe.Station station, IReadOnlyList<int> stationServiceIds)
    {
        var services = new HashSet<int?>();
        foreach (var stationServiceId in stationServiceIds)
            services.Add(StructureServiceForStationService(stationServiceId));
        if (station.Security >= 0.45)
            services.Add(8); // structuresCommon.GetStationServices adds repair facilities in high security.

        var serviceEntries = services.Select(service => new KeyValuePair<PyValue, PyValue>(
            service is { } serviceId ? new PyInt(serviceId) : PyNone.Instance,
            PyNone.Instance)).ToArray();
        return Py.KeyVal(
            ("typeID", InventoryWire.Id(station.TypeId)),
            ("structureID", InventoryWire.Id(station.Id)),
            ("wars", new PyList([])),
            ("services", new PyDict(serviceEntries)),
            ("ownerID", InventoryWire.Id(station.OwnerId)),
            ("solarSystemID", InventoryWire.Id(station.SolarSystemId)));
    }

    private static int? StructureServiceForStationService(int serviceId) => serviceId switch
    {
        1 or 2 or 3 => 7,
        5 or 6 => 4,
        7 => 5,
        10 or 11 or 12 => 6,
        13 => 8,
        14 or 15 => 20,
        17 => 2,
        21 => 9,
        22 => 1,
        23 => 3,
        24 => 10,
        25 => 11,
        26 => 12,
        27 => 13,
        _ => null,
    };

    private static (
        bool ProfileResolved,
        bool DockingSettingResolved,
        IReadOnlyList<Eve.Services.Core.StructureAccessListSnapshot?>? AccessLists) DockingAccessLists(
            JsonObject structure,
            long ownerCorporationId,
            JsonObject profileState,
            JsonObject accessGroupState)
    {
        var profileId = StoredJson.Integer(structure["profileID"]);
        if (profileId < 0)
            return (false, false, null);

        var profiles = profileState["profilesByID"] as JsonObject ?? profileState;
        JsonObject? profile = profileId > 0
            ? profiles[profileId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject
            : profiles.Select(pair => pair.Value)
                .OfType<JsonObject>()
                .FirstOrDefault(candidate =>
                    StoredJson.Integer(candidate["corporationID"]) == ownerCorporationId && Truthy(candidate["isDefault"]));

        if (profileId > 0 &&
            (profile is null || StoredJson.Integer(profile["corporationID"]) != ownerCorporationId))
            return (false, false, null);

        if (profile is not null && StoredJson.Integer(profile["corporationID"]) != ownerCorporationId)
            return (false, false, null);

        if (profile is null)
            return OwnerCorporationDockingAccess(ownerCorporationId);

        var settings = profile["settingsBySettingID"] as JsonObject;
        if (settings is null || settings["19"] is not JsonArray groups || groups.Count == 0)
            return profileId <= 0 || Truthy(profile["isDefault"])
                ? OwnerCorporationDockingAccess(ownerCorporationId)
                : (true, false, null);

        var accessLists = new List<Eve.Services.Core.StructureAccessListSnapshot?>();
        foreach (var node in groups)
        {
            if (node is not JsonObject row)
                return (true, false, null);
            var groupId = StoredJson.Integer(row["groupID"], -1);
            if (groupId < 0)
                return (true, false, null);
            if (groupId == 0)
            {
                accessLists.Add(OwnerCorporationAccessList(ownerCorporationId));
                continue;
            }

            var groupKey = groupId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (accessGroupState[groupKey] is not JsonObject group ||
                group["members"] is not JsonArray members)
            {
                accessLists.Add(new Eve.Services.Core.StructureAccessListSnapshot(groupId, false, null));
                continue;
            }

            var normalizedMembers = new List<Eve.Services.Core.StructureAccessListMember>();
            var malformed = false;
            foreach (var member in members)
            {
                if (member is not JsonObject entry)
                {
                    malformed = true;
                    break;
                }
                var memberId = StoredJson.Integer(entry["memberID"], -1);
                var membershipType = StoredJson.Integer(entry["membershipType"], -1);
                if (memberId < 0 || membershipType is < 0 or > 3)
                {
                    malformed = true;
                    break;
                }
                normalizedMembers.Add(new Eve.Services.Core.StructureAccessListMember(
                    memberId, membershipType is 0 or 1 or 2));
            }

            if (malformed)
            {
                accessLists.Add(new Eve.Services.Core.StructureAccessListSnapshot(groupId, false, null));
                continue;
            }

            var creatorId = Positive(StoredJson.Integer(group["creatorID"]));
            if (creatorId > 0 && normalizedMembers.All(member => member.MemberId != creatorId))
                normalizedMembers.Add(new Eve.Services.Core.StructureAccessListMember(creatorId, true));
            accessLists.Add(new Eve.Services.Core.StructureAccessListSnapshot(groupId, true, normalizedMembers));
        }

        return (true, true, accessLists);
    }

    private static (
        bool ProfileResolved,
        bool DockingSettingResolved,
        IReadOnlyList<Eve.Services.Core.StructureAccessListSnapshot?>? AccessLists) OwnerCorporationDockingAccess(
            long ownerCorporationId) =>
        ownerCorporationId > 0
            ? (true, true, [OwnerCorporationAccessList(ownerCorporationId)])
            : (false, false, null);

    private static Eve.Services.Core.StructureAccessListSnapshot OwnerCorporationAccessList(long ownerCorporationId) =>
        new(0, true, [new Eve.Services.Core.StructureAccessListMember(ownerCorporationId, true)]);

    public async ValueTask<PyDict> CharacterGetServicesAsync(
        long characterId,
        long structureId,
        CancellationToken cancellationToken)
    {
        var context = await ReadStructureSettingsContextAsync(characterId, structureId, cancellationToken);
        if (context is not { } access)
            return new PyDict([]);

        var typeRow = await InsuranceServiceTypeAsync(access.Structure, cancellationToken);
        var result = new List<KeyValuePair<PyValue, PyValue>>();
        var hasFitting = HasBuiltInFitting(access);
        if (hasFitting)
            result.Add(new(new PyInt(StructureServiceIds.Fitting), new PyInt(ServiceState.Online)));
        foreach (var (key, node) in EffectiveServiceStates(access.Structure, typeRow))
        {
            if (!long.TryParse(key, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var serviceId) ||
                serviceId <= 0 || serviceId > 9_007_199_254_740_991L ||
                (hasFitting && serviceId == StructureServiceIds.Fitting) || StoredJson.Integer(node) != ServiceState.Online)
                continue;
            var settingId = SettingIdForService(serviceId);
            if (settingId is null ||
                !ProfileSettingAllows(
                    access.Structure,
                    access.OwnerCorporationId,
                    (access.CharacterId, access.Affiliation),
                    access.ProfileState,
                    access.AccessGroupState,
                    settingId.Value))
                continue;
            result.Add(new(new PyInt(serviceId), new PyInt(ServiceState.Online)));
        }
        return new PyDict(result);
    }

    /// <summary>The Corporation Office Rent profile setting (EVE.js STRUCTURE_SETTING_ID.CORP_RENT_OFFICE).</summary>
    private const int CorporationOfficeRentSettingId = 20;

    /// <summary>
    /// The rent of a corporation office at the structure for the character: the value of the profile's Corporation Office Rent setting that the character's access
    /// resolves to (EVE.js getProfileSettingValueForStructure with the session), together with the group that supplied the price.
    /// </summary>
    public async ValueTask<(decimal Amount, long? GroupId)> CharacterOfficeRentAsync(long characterId, long structureId, CancellationToken cancellationToken)
    {
        var context = await ReadStructureSettingsContextAsync(characterId, structureId, cancellationToken);
        if (context is not { } access ||
            access.Profile["settingsBySettingID"] is not JsonObject settings ||
            settings[CorporationOfficeRentSettingId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonArray groups)
            return (0, null);
        var bestRank = 0;
        long? resolvedGroupId = null;
        JsonNode? resolved = null;
        foreach (var node in groups)
        {
            if (node is not JsonObject row) continue;
            var groupId = StoredJson.Integer(row["groupID"], -1);
            if (groupId < 0) continue;
            var rank = groupId == 0
                ? access.OwnerCorporationId > 0 && access.Affiliation.Corporation == access.OwnerCorporationId ? 1 : 0
                : AccessGroupMatchRank(groupId, (access.CharacterId, access.Affiliation), access.AccessGroupState);
            if (rank > bestRank)
            {
                bestRank = rank;
                resolvedGroupId = groupId;
                resolved = row["value"];
            }
        }
        return RentOf(resolved) is { } rent ? (rent, resolvedGroupId) : (0, null);
    }

    /// <summary>A number that was just saved is still an int or a double in the JSON tree, so it is read through its text.</summary>
    private static decimal? RentOf(JsonNode? value) =>
        value is JsonValue && decimal.TryParse(value.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rent)
            ? Math.Max(0, rent) : null;

    /// <summary>Reads the current rate for the group on the lease. A missing rate leaves the billed amount in place.</summary>
    public async ValueTask<decimal?> RenewalRentAsync(long structureId, long corporationId, long? rentGroupId, CancellationToken cancellationToken)
    {
        if (structureId <= 0)
            return null;
        var structures = await readTable("structures", cancellationToken);
        if (structures[structureId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonObject structure || !IsPersistentlyDeployedStructure(structure, structureId))
            return null;
        var ownerCorporationId = Positive(StoredJson.Integer(structure["ownerCorpID"] ?? structure["corporationID"]));
        // Older leases have no stored group. Only the owner can safely use the owner rate.
        var groupId = rentGroupId ?? 0;
        if (groupId == 0 && corporationId != ownerCorporationId)
            return null;
        var profileId = StoredJson.Integer(structure["profileID"]);
        var profileState = await readTable("structureProfiles", cancellationToken);
        var profiles = profileState["profilesByID"] as JsonObject ?? profileState;
        var profile = profileId > 0
            ? profiles[profileId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject
            : profiles.Select(pair => pair.Value).OfType<JsonObject>().FirstOrDefault(candidate =>
                StoredJson.Integer(candidate["corporationID"]) == ownerCorporationId && Truthy(candidate["isDefault"]));
        if (profile?["settingsBySettingID"] is not JsonObject settings ||
            settings[CorporationOfficeRentSettingId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonArray groups)
            return null;
        foreach (var node in groups)
        {
            if (node is JsonObject row && StoredJson.Integer(row["groupID"], -1) == groupId && RentOf(row["value"]) is { } rent)
                return rent;
        }
        return null;
    }

    public async ValueTask<PyValue> CharacterGetServiceAsync(
        long characterId,
        long structureId,
        long serviceId,
        CancellationToken cancellationToken)
    {
        if (SettingIdForService(serviceId) is null)
            return PyNone.Instance;
        var context = await ReadStructureSettingsContextAsync(characterId, structureId, cancellationToken);
        var typeRow = context is { } access && serviceId == StructureServiceIds.Insurance
            ? await InsuranceServiceTypeAsync(access.Structure, cancellationToken)
            : null;
        return ReadServiceValue(context, serviceId, typeRow);
    }

    internal PyValue ReadServiceValue(StructureSettingsContext? context, long serviceId, Eve.Sde.SdeRow? typeRow = null) =>
        ServiceValue(context, serviceId, typeRow,
            context is { } current && HasStandardHullServices(StoredJson.Integer(current.Structure["typeID"])));

    internal static PyValue ServiceValue(StructureSettingsContext? context, long serviceId, Eve.Sde.SdeRow? typeRow = null,
        bool standardHull = false)
    {
        if (context is not { } current || !HasService(current, serviceId, typeRow, standardHull))
            return PyNone.Instance;

        var settingId = SettingIdForService(serviceId);
        if (settingId is not > 0)
            return PyBool.True;

        var settings = current.Profile["settingsBySettingID"] as JsonObject;
        var settingGroups = settings?[settingId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonArray;
        if (settingGroups is not { Count: > 0 })
            return PyBool.True;

        var access = (current.CharacterId, current.Affiliation);
        var bestRank = 0;
        JsonNode? resolvedValue = null;
        foreach (var node in settingGroups)
        {
            if (node is not JsonObject row)
                continue;
            var groupId = StoredJson.Integer(row["groupID"], -1);
            if (groupId < 0)
                continue;
            var rank = groupId == 0
                ? current.OwnerCorporationId > 0 &&
                    current.Affiliation.Corporation == current.OwnerCorporationId ? 1 : 0
                : AccessGroupMatchRank(groupId, access, current.AccessGroupState);
            if (rank > bestRank)
            {
                bestRank = rank;
                resolvedValue = row["value"];
            }
        }

        return StructureSettingValue(resolvedValue);
    }

    public async ValueTask<bool> CharacterHasServiceAsync(
        long characterId,
        long structureId,
        long serviceId,
        CancellationToken cancellationToken)
    {
        if (SettingIdForService(serviceId) is null)
            return false;
        var context = await ReadStructureSettingsContextAsync(characterId, structureId, cancellationToken);
        if (context is not { } access)
            return false;
        var typeRow = serviceId == StructureServiceIds.Insurance
            ? await InsuranceServiceTypeAsync(access.Structure, cancellationToken)
            : null;
        return HasService(access, serviceId, typeRow, HasStandardHullServices(StoredJson.Integer(access.Structure["typeID"])));
    }

    private async ValueTask<Eve.Sde.SdeRow?> InsuranceServiceTypeAsync(JsonObject structure, CancellationToken token) =>
        HasStandardHullServices(StoredJson.Integer(structure["typeID"])) ||
        (structure["serviceStates"] as JsonObject)?.ContainsKey(InsuranceServiceKey) == true
            ? null
            : (await ReadStructureTypeRowsAsync([structure], token)).GetValueOrDefault(StoredJson.Integer(structure["typeID"]));

    private static bool HasService(StructureSettingsContext access, long serviceId, Eve.Sde.SdeRow? typeRow, bool standardHull)
    {
        if (serviceId == StructureServiceIds.Fitting && HasBuiltInFitting(access))
            return true;

        var settingId = SettingIdForService(serviceId);
        if (settingId is null)
            return false;

        var key = serviceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var stored = access.Structure["serviceStates"] as JsonObject;
        var online = stored?.ContainsKey(key) == true
            ? StoredJson.Integer(stored[key]) == ServiceState.Online
            : IsDefaultServiceOnline(access.Structure, serviceId, typeRow, standardHull);
        return online && ProfileSettingAllows(
                access.Structure,
                access.OwnerCorporationId,
                (access.CharacterId, access.Affiliation),
                access.ProfileState,
                access.AccessGroupState,
                settingId.Value);
    }

    private static bool HasBuiltInFitting(StructureSettingsContext access) =>
        Truthy(access.Structure["hasQuantumCore"]);

    public async ValueTask<bool> CharacterHasSettingAsync(
        long characterId,
        long structureId,
        long settingId,
        CancellationToken cancellationToken)
    {
        if (settingId <= 0 || settingId > int.MaxValue)
            return false;
        var context = await ReadStructureSettingsContextAsync(characterId, structureId, cancellationToken);
        return context is { } access &&
            ProfileSettingAllows(
                access.Structure,
                access.OwnerCorporationId,
                (access.CharacterId, access.Affiliation),
                access.ProfileState,
                access.AccessGroupState,
                (int)settingId);
    }

    private static IReadOnlyList<Bridge> ReadBridges(JsonObject state)
    {
        var bridges = new List<Bridge>();
        foreach (var (key, node) in state)
        {
            if (node is not JsonObject structure || StoredJson.Integer(structure["typeID"]) != Eve.Structures.StructureStore.AnsiblexJumpBridgeTypeId ||
                Truthy(structure["destroyedAt"]))
                continue;
            var id = StoredJson.Integer(structure["structureID"]);
            if (id <= 0)
                id = StoredJson.Integer(JsonValue.Create(key));
            var systemId = StoredJson.Integer(structure["solarSystemID"]);
            var destinationId = Eve.Structures.StructureStore.JumpBridgeDestination(structure);
            if (id > 0 && systemId > 0)
                bridges.Add(new Bridge(id, systemId, destinationId, structure));
        }
        bridges.Sort((left, right) => left.Id.CompareTo(right.Id));
        return bridges;
    }

    private static IReadOnlyList<(Bridge Source, Bridge Destination)> ReciprocalPairs(IReadOnlyList<Bridge> bridges)
    {
        var pairs = new List<(Bridge Source, Bridge Destination)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in bridges)
        {
            if (!IsJumpBridgeServiceOnline(source) || source.DestinationSolarSystemId <= 0)
                continue;
            var destination = bridges.FirstOrDefault(candidate =>
                candidate.Id != source.Id &&
                candidate.SolarSystemId == source.DestinationSolarSystemId &&
                candidate.DestinationSolarSystemId == source.SolarSystemId &&
                IsJumpBridgeServiceOnline(candidate));
            if (destination is null)
                continue;
            var pairKey = source.Id < destination.Id
                ? $"{source.Id}:{destination.Id}"
                : $"{destination.Id}:{source.Id}";
            if (seen.Add(pairKey))
                pairs.Add((source, destination));
        }
        return pairs;
    }

    private static bool IsJumpBridgeServiceOnline(Bridge bridge) =>
        StoredJson.Integer((bridge.Value["serviceStates"] as JsonObject)?[JumpBridgeServiceId.ToString(System.Globalization.CultureInfo.InvariantCulture)]) == 1;

    private static bool CanUseJumpBridge(
        Bridge bridge,
        (long CharacterId, Eve.Relations.Affiliation Affiliation) access,
        JsonObject profileState,
        JsonObject accessGroupState)
    {
        if (!IsJumpBridgeServiceOnline(bridge))
            return false;

        var ownerCorporationId = StoredJson.Integer(bridge.Value["ownerCorpID"]);
        if (ownerCorporationId <= 0)
            ownerCorporationId = StoredJson.Integer(bridge.Value["ownerID"]);
        var ownerAllianceId = StoredJson.Integer(bridge.Value["allianceID"]);
        var ownerAccess =
            ownerCorporationId > 0 && access.Affiliation.Corporation == ownerCorporationId ||
            ownerAllianceId > 0 && access.Affiliation.Alliance == ownerAllianceId;
        var dockAccess = HasDockAccess(bridge, access, ownerCorporationId, ownerAllianceId, profileState, accessGroupState);
        if (!ownerAccess && !dockAccess)
            return false;

        return ProfileSettingAllows(
            bridge.Value,
            ownerCorporationId,
            access,
            profileState,
            accessGroupState,
            JumpBridgeAccessSettingId);
    }

    private static decimal JumpBridgeActivationRate(
        Bridge bridge,
        (long CharacterId, Eve.Relations.Affiliation Affiliation) access,
        JsonObject profileState,
        JsonObject accessGroupState)
    {
        var ownerCorporationId = StoredJson.Integer(bridge.Value["ownerCorpID"]);
        if (ownerCorporationId <= 0)
            ownerCorporationId = StoredJson.Integer(bridge.Value["ownerID"]);
        var profiles = profileState["profilesByID"] as JsonObject ?? profileState;
        var requestedProfileId = StoredJson.Integer(bridge.Value["profileID"]);
        JsonObject? profile = requestedProfileId > 0
            ? profiles[requestedProfileId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject
            : profiles.Select(pair => pair.Value)
                .OfType<JsonObject>()
                .FirstOrDefault(candidate =>
                    StoredJson.Integer(candidate["corporationID"]) == ownerCorporationId && Truthy(candidate["isDefault"]));
        if (profile is null || StoredJson.Integer(profile["corporationID"]) != ownerCorporationId)
            return 0;

        var settingGroups = (profile["settingsBySettingID"] as JsonObject)?
            [JumpBridgeAccessSettingId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonArray;
        if (settingGroups is null)
            return 0;

        var bestRank = 0;
        var rate = 0m;
        foreach (var entry in settingGroups.OfType<JsonObject>())
        {
            var groupId = StoredJson.Integer(entry["groupID"], -1);
            var rank = groupId switch
            {
                0 when ownerCorporationId > 0 && access.Affiliation.Corporation == ownerCorporationId => 400,
                > 0 => AccessGroupMatchRank(groupId, access, accessGroupState),
                _ => 0,
            };
            if (rank <= bestRank || !decimal.TryParse(entry["value"]?.ToString(),
                    System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture, out var configuredRate))
                continue;
            bestRank = rank;
            rate = Math.Clamp(configuredRate, 0m, 2_000m);
        }
        return rate;
    }

    private static bool HasDockAccess(
        Bridge bridge,
        (long CharacterId, Eve.Relations.Affiliation Affiliation) access,
        long ownerCorporationId,
        long ownerAllianceId,
        JsonObject profileState,
        JsonObject accessGroupState)
    {
        if (StoredJson.Integer((bridge.Value["serviceStates"] as JsonObject)?[DockingServiceId.ToString(System.Globalization.CultureInfo.InvariantCulture)]) != 1)
            return false;

        var accessProfile = bridge.Value["accessProfile"] as JsonObject;
        var policy = StoredJson.Text(accessProfile?["docking"]);
        if (policy.Length == 0)
            policy = "public";
        var policyAllows = policy switch
        {
            "public" => true,
            "none" => false,
            "owner" or "corp" => ownerCorporationId > 0 && access.Affiliation.Corporation == ownerCorporationId,
            "alliance" => ownerAllianceId > 0
                ? access.Affiliation.Alliance == ownerAllianceId
                : ownerCorporationId > 0 && access.Affiliation.Corporation == ownerCorporationId,
            _ => false,
        };
        return policyAllows && ProfileSettingAllows(
            bridge.Value,
            ownerCorporationId,
            access,
            profileState,
            accessGroupState,
            DockAccessSettingId);
    }

    private static bool ProfileSettingAllows(
        JsonObject structure,
        long ownerCorporationId,
        (long CharacterId, Eve.Relations.Affiliation Affiliation) access,
        JsonObject profileState,
        JsonObject accessGroupState,
        int settingId) =>
        TryResolveProfileSetting(structure, ownerCorporationId, access, profileState, accessGroupState, settingId, out _);

    private static bool TryResolveProfileSetting(
        JsonObject structure,
        long ownerCorporationId,
        (long CharacterId, Eve.Relations.Affiliation Affiliation) access,
        JsonObject profileState,
        JsonObject accessGroupState,
        int settingId,
        out JsonNode? value,
        bool showOwnedManufacturing = false)
    {
        value = null;
        if (settingId == 0)
            return true;

        var profiles = profileState["profilesByID"] as JsonObject ?? profileState;
        var requestedProfileId = StoredJson.Integer(structure["profileID"]);
        if (requestedProfileId < 0)
            return false;

        JsonObject? profile = requestedProfileId > 0
            ? profiles[requestedProfileId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject
            : profiles.Select(pair => pair.Value)
                .OfType<JsonObject>()
                .FirstOrDefault(candidate =>
                    StoredJson.Integer(candidate["corporationID"]) == ownerCorporationId && Truthy(candidate["isDefault"]));

        if (requestedProfileId > 0 &&
            (profile is null || StoredJson.Integer(profile["corporationID"]) != ownerCorporationId))
            return false;
        if (profile is not null && StoredJson.Integer(profile["corporationID"]) != ownerCorporationId)
            return false;
        if (profile is null)
            return requestedProfileId <= 0 && ownerCorporationId > 0 &&
                access.Affiliation.Corporation == ownerCorporationId;

        var settings = profile["settingsBySettingID"] as JsonObject;
        if (settings?[settingId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonArray settingGroups ||
            settingGroups.Count == 0)
        {
            // The owner's browser can show an online plant without a tax rate. Explicit access lists still apply.
            return ownerCorporationId > 0 &&
                access.Affiliation.Corporation == ownerCorporationId &&
                (showOwnedManufacturing || requestedProfileId <= 0 || Truthy(profile["isDefault"]));
        }

        var bestRank = 0;
        foreach (var node in settingGroups)
        {
            if (node is not JsonObject row)
                continue;
            var groupId = StoredJson.Integer(row["groupID"], -1);
            if (groupId < 0)
                return false;
            var rank = groupId == 0
                ? ownerCorporationId > 0 && access.Affiliation.Corporation == ownerCorporationId ? 1 : 0
                : AccessGroupMatchRank(groupId, access, accessGroupState);
            if (rank > bestRank)
            {
                bestRank = rank;
                value = row["value"];
            }
        }
        return bestRank > 0;
    }

    internal static int AccessGroupMatchRank(
        long groupId,
        (long CharacterId, Eve.Relations.Affiliation Affiliation) access,
        JsonObject accessGroupState)
    {
        if (groupId <= 0 || access.CharacterId <= 0 ||
            accessGroupState[groupId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonObject group)
            return 0;

        var members = group["members"] as JsonArray ?? [];
        var direct = members.OfType<JsonObject>()
            .FirstOrDefault(member => StoredJson.Integer(member["memberID"], -1) == access.CharacterId);
        if (direct is not null)
            return AllowedMembership(direct) ? 430 : 0;
        if (StoredJson.Integer(group["creatorID"]) == access.CharacterId)
            return 430;

        foreach (var (memberId, specificity) in new (long Id, int Specificity)[]
        {
            (access.Affiliation.Corporation ?? 0, 300),
            (access.Affiliation.Alliance ?? 0, 200),
            (0, 100),
        })
        {
            var member = members.OfType<JsonObject>()
                .FirstOrDefault(candidate => StoredJson.Integer(candidate["memberID"], -1) == memberId);
            if (member is null)
                continue;
            return AllowedMembership(member) ? specificity + 30 : 0;
        }
        return 0;
    }
}
