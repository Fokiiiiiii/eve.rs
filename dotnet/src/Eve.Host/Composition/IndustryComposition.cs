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
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private const int IndustryOfficeTypeId = 27;

    private static readonly IReadOnlyDictionary<int, int> StructureIndustryTaxSettingIds = new Dictionary<int, int>
    {
        [Eve.Structures.StructureServiceIds.ManufacturingBasic] = 29,
        [Eve.Structures.StructureServiceIds.ManufacturingCapital] = 30,
        [Eve.Structures.StructureServiceIds.ManufacturingSupercapital] = 31,
        [Eve.Structures.StructureServiceIds.LaboratoryResearchTime] = 32,
        [Eve.Structures.StructureServiceIds.LaboratoryResearchMaterial] = 32,
        [Eve.Structures.StructureServiceIds.LaboratoryCopying] = 32,
        [Eve.Structures.StructureServiceIds.LaboratoryInvention] = 33,
        [Eve.Structures.StructureServiceIds.ReactionsComposite] = 28,
        [Eve.Structures.StructureServiceIds.ReactionsBiochemical] = 26,
        [Eve.Structures.StructureServiceIds.ReactionsHybrid] = 27,
    };

    private const int PosAssemblyArrayGroupId = 397;
    private const int PosLaboratoryGroupId = 413;
    private const int StarbaseMaxSecurityAttributeId = 1032;
    private const int StarbaseMinSecurityAttributeId = 1946;
    private const int StarbaseRequiredSovereigntyAttributeId = 1185;
    private const int StarbaseRequiredHubUpgradeAttributeId = 1595;

    static Eve.Marshal.PyValue MailingListJoinValue(
        long listId, JsonObject list, long characterId, long role) =>
        Py.KeyVal([
            ("id", new Eve.Marshal.PyLong(listId)),
            ("name", new Eve.Marshal.PyStr(Eve.Services.Core.MailingListService.StoredNameKey(list))),
            ("displayName", new Eve.Marshal.PyStr(MailingListJsonText(list["displayName"]))),
            ("isMuted", role == 0 ? Eve.Marshal.PyBool.True : Eve.Marshal.PyBool.False),
            ("isOperator", role == 2 ? Eve.Marshal.PyBool.True : Eve.Marshal.PyBool.False),
            ("isOwner", MailingListJsonLong(list["ownerID"]) == characterId ? Eve.Marshal.PyBool.True : Eve.Marshal.PyBool.False),
        ]);

    async ValueTask<PersistenceIndustryJobOperations.IndustryFacility?> ResolveIndustryFacilityAsync(
        long facilityId, long stationId, long solarSystemId, long characterId, CancellationToken token,
        bool includeOffline = false)
    {
        if (stations.Get(facilityId) is { } station)
        {
            if (station.SolarSystemId != solarSystemId || stationId > 0 && stationId != station.Id)
                return null;
            if (await NpcOperationAsync(station.OperationId) is not { } operation)
                return null;
            var tax = await NpcStationIndustryTaxAsync(station.Id, characterId, token);
            return new PersistenceIndustryJobOperations.IndustryFacility(
                station.Id, station.SolarSystemId, station.OwnerId, tax, 1d, true, 1d, operation.Services);
        }

        if (await deployedStore.GetAsync(facilityId, token) is { Kind: "starbase_module" })
            return await ResolveStarbaseAssemblyFacilityAsync(facilityId, solarSystemId, characterId, token);

        if (stationId > 0)
            return null;
        if (await ReadIndustryStructureAsync(facilityId, token) is not { } structure)
            return null;
        return await ResolveIndustryStructureFacilityAsync(facilityId, solarSystemId, characterId, structure, token, includeOffline);
    }

    async ValueTask<JsonObject?> ReadIndustryStructureAsync(long facilityId, CancellationToken token)
    {
        var structure = await structureStore.ReadLegacyAsync(facilityId, token);
        return structure is not null && PersistenceStructureDirectoryReadModel.IsPersistentlyDeployedStructure(structure, facilityId)
            ? structure
            : null;
    }

    async ValueTask<PersistenceIndustryJobOperations.IndustryFacility?> ResolveStarbaseAssemblyFacilityAsync(
        long facilityId, long solarSystemId, long characterId, CancellationToken token)
    {
        if (facilityId <= 0 || await deployedStore.GetAsync(facilityId, token) is not { Kind: "starbase_module" } module ||
            module.ControlTowerId <= 0 || module.GroupId is not (PosAssemblyArrayGroupId or PosLaboratoryGroupId) ||
            !StarbaseAssemblyProfiles.TryGet(module.TypeId, out var profile))
            return null;
        if ((solarSystemId > 0 && solarSystemId != module.SolarSystemId) || module.ActivateAtMs == long.MaxValue || module.ActivateAtMs > now())
            return null;
        var member = characterId > 0 ? await corporations.MemberAsync(characterId, token) : null;
        if (member is null || member.CorporationId != module.CorporationId || module.OwnerId != module.CorporationId)
            return null;

        var tower = await deployedStore.GetAsync(module.ControlTowerId, token);
        if (tower is not { Kind: "control_tower" } || tower.OwnerId != module.OwnerId || tower.CorporationId != module.CorporationId ||
            tower.SolarSystemId != module.SolarSystemId || tower.ActivateAtMs == long.MaxValue || tower.ActivateAtMs > now())
            return null;

        var moduleState = await deployedStore.TowerStateAsync(module.DeployableId, token);
        var towerState = await deployedStore.TowerStateAsync(tower.DeployableId, token);
        var restrictionsMet = !profile.Capital || await StarbaseCapitalAssemblyRestrictionsMetAsync(module, profile, token);
        var online = moduleState == "online" && towerState == "online" && restrictionsMet;
        var taxes = await industryFacilityTaxes.GetAsync(module.DeployableId, module.OwnerId, token);
        return new PersistenceIndustryJobOperations.IndustryFacility(
            module.DeployableId, module.SolarSystemId, module.CorporationId,
            IndustryDecimal(taxes?["taxCorporation"]), 1d, online,
            Activities: profile.Activities.Keys.ToHashSet(), Bonuses: StarbaseAssemblyBonuses(profile),
            StarbaseTowerId: tower.DeployableId, StarbaseAssemblyTypeId: module.TypeId);
    }

    async ValueTask<IReadOnlyDictionary<long, (long Tower, bool Online)>> ReadIndustryStarbasesAsync(
        ServiceCall call, long ownerId, long[] componentIds)
    {
        var result = new Dictionary<long, (long, bool)>();
        var token = call.Cancellation;
        if (call.Session.CharacterId is not { } characterId || characterId <= 0 || ownerId <= 0 ||
            call.Session.GetInt("corpid") != ownerId || await corporations.MemberAsync(characterId, token) is not { } member ||
            member.CorporationId != ownerId) return result;

        var components = await deployedStore.StarbaseComponentsAsync(componentIds, token);
        var time = now();
        var restrictions = new Dictionary<(int System, int Type), bool>();
        foreach (var (module, online) in components.Values)
        {
            if (module.Kind != "starbase_module" || module.ControlTowerId <= 0 ||
                module.GroupId is not (PosAssemblyArrayGroupId or PosLaboratoryGroupId) ||
                !StarbaseAssemblyProfiles.TryGet(module.TypeId, out var profile) ||
                module.OwnerId != ownerId || module.CorporationId != ownerId ||
                module.ActivateAtMs == long.MaxValue || module.ActivateAtMs > time ||
                !components.TryGetValue(module.ControlTowerId, out var parent) ||
                parent.Record is not { Kind: "control_tower" } tower || tower.OwnerId != ownerId ||
                tower.CorporationId != ownerId || tower.SolarSystemId != module.SolarSystemId ||
                tower.ActivateAtMs == long.MaxValue || tower.ActivateAtMs > time) continue;
            var active = online && parent.Online;
            if (active && profile.Capital)
            {
                var key = (module.SolarSystemId, module.TypeId);
                if (!restrictions.TryGetValue(key, out active))
                    restrictions[key] = active = await StarbaseCapitalAssemblyRestrictionsMetAsync(module, profile, token);
            }
            result.Add(module.DeployableId, (module.ControlTowerId, active));
        }
        return result;
    }

    async ValueTask<bool> StarbaseCapitalAssemblyRestrictionsMetAsync(
        Eve.Ships.DeployedRecord module,
        StarbaseAssemblyProfile profile,
        CancellationToken token)
    {
        if (!profile.Capital)
            return true;

        await dogma.EnsureTypesAsync([module.TypeId], token);
        if (dogma.Type(module.TypeId) is not { } type || solarSystems.Get(module.SolarSystemId) is not { } system)
            return false;
        if (!double.IsFinite(system.Security))
            return false;

        // starbaseAnchoringPolicy.validateSystemRestrictions rounds the map's security to the
        // tenth shown by the V24 client before applying these type-dogma limits.
        var security = Math.Round(Math.Clamp(system.Security, 0d, 1d), 1, MidpointRounding.AwayFromZero);
        if (type.Attributes.TryGetValue(StarbaseMaxSecurityAttributeId, out var maximumSecurity) && security > maximumSecurity)
            return false;
        if (type.Attributes.TryGetValue(StarbaseMinSecurityAttributeId, out var minimumSecurity) && security < minimumSecurity)
            return false;

        var requiredUpgrade = type.Attributes.GetValueOrDefault(StarbaseRequiredHubUpgradeAttributeId);
        var requiredLevel = type.Attributes.GetValueOrDefault(StarbaseRequiredSovereigntyAttributeId);
        if (requiredUpgrade <= 0 && requiredLevel <= 0)
            return true;
        if (await corporations.GetAsync(module.CorporationId, token) is not { AllianceId: > 0 and var alliance })
            return false;

        var snapshot = await sovereigntyReadModel.ReadSnapshotAsync(token);
        var claimAlliance = snapshot.ClaimsBySolarSystemId.GetValueOrDefault(module.SolarSystemId)?.AllianceId;
        var hub = snapshot.HubsBySolarSystemId.GetValueOrDefault(module.SolarSystemId);
        if (requiredLevel > 0)
        {
            // Claim time is written when sovereignty is captured. Older claims may only have stored index days.
            var claimedFor = hub?.ClaimTimeFileTime is > 0 and var claimedAt
                ? Math.Max(0, Py.FileTimeFromUnixMs(now()) - claimedAt) / TimeSpan.TicksPerDay
                : (await sovereigntyReadModel.ReadAllDevelopmentIndicesAsync(token))
                    .FirstOrDefault(index => index.SolarSystemId == module.SolarSystemId)?.ClaimedFor ?? 0;
            if (!StarbaseSovereigntyLevelMet(alliance, claimAlliance, claimedFor, requiredLevel))
                return false;
        }
        if (requiredUpgrade <= 0)
            return true;

        if (system.FactionId != 0 || hub is not { HubId: > 0 } || hub.AllianceId != alliance || claimAlliance != alliance)
            return false;
        return StarbaseHubUpgradeOnline(requiredUpgrade, cosmicSites?.Sovereignty?.UpgradesOf(module.SolarSystemId));
    }

    internal static bool StarbaseSovereigntyLevelMet(long alliance, long? claimAlliance, long claimedForDays, double requiredLevel) =>
        alliance > 0 && alliance == claimAlliance &&
        requiredLevel <= (claimedForDays switch { >= 100 => 5, >= 65 => 4, >= 35 => 3, >= 21 => 2, >= 7 => 1, _ => 0 });

    internal static bool StarbaseHubUpgradeOnline(double requiredUpgrade, IReadOnlyCollection<int>? online)
    {
        // In SDE 3396210, type 24575 requires Deprecated Supercapital Construction Facilities.
        // The modern item of the same name is type 81623 (also inventorycommon.const.typeSuperCapitalConstruction).
        const int deprecatedSupercapitalConstruction = 2009, supercapitalConstruction = 81623;
        if (requiredUpgrade is <= 0 or > int.MaxValue || requiredUpgrade != Math.Truncate(requiredUpgrade))
            return false;
        var typeId = (int)requiredUpgrade;
        return online?.Contains(typeId == deprecatedSupercapitalConstruction ? supercapitalConstruction : typeId) == true;
    }

    private static IReadOnlyList<Eve.Services.Core.IndustryBonus> StarbaseAssemblyBonuses(StarbaseAssemblyProfile profile)
    {
        var bonuses = new List<Eve.Services.Core.IndustryBonus>();
        foreach (var (activityId, activity) in profile.Activities)
        {
            Add(Eve.Services.Core.IndustryBonusKind.Time, activity.Time, activityId);
            Add(Eve.Services.Core.IndustryBonusKind.Material, activity.Material, activityId);
            Add(Eve.Services.Core.IndustryBonusKind.Cost, activity.Cost, activityId);
            foreach (var (groupId, modifier) in activity.GroupModifiers)
            {
                Add(Eve.Services.Core.IndustryBonusKind.Time, modifier.Time, activityId, groupId);
                Add(Eve.Services.Core.IndustryBonusKind.Material, modifier.Material, activityId, groupId);
                Add(Eve.Services.Core.IndustryBonusKind.Cost, modifier.Cost, activityId, groupId);
            }
        }
        return bonuses;

        void Add(Eve.Services.Core.IndustryBonusKind kind, double amount, int activityId, int? groupId = null)
        {
            if (amount != 1d)
                bonuses.Add(new Eve.Services.Core.IndustryBonus(kind, activityId, amount, 4, GroupId: groupId));
        }
    }

    async ValueTask<PersistenceIndustryJobOperations.IndustryFacility?> ResolveIndustryStructureFacilityAsync(
        long facilityId, long solarSystemId, long characterId, JsonObject structure, CancellationToken token,
        bool includeOffline = false)
    {
        if (IndustryLong(structure["solarSystemID"]) != solarSystemId)
            return null;

        // The online service ids of the structure (its service modules) decide the activities it runs (IR.StructureActivities).
        var services = structure["serviceStates"] as JsonObject ?? structure["services"] as JsonObject;
        var online = new List<int>();
        var hasIndustryService = false;
        if (services is not null)
            foreach (var (key, value) in services)
                if (int.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var serviceId))
                {
                    hasIndustryService |= StructureIndustryTaxSettingIds.ContainsKey(serviceId);
                    if (IndustryLong(value) == Eve.Structures.ServiceState.Online)
                        online.Add(serviceId);
                }
        var activities = Eve.Services.Core.IndustryRules.StructureActivities(online);
        if (activities.Count == 0 && (!includeOffline || !hasIndustryService))
            return null;

        var ownerCorporationId = IndustryLong(structure["ownerCorpID"] ?? structure["corporationID"]);
        if (ownerCorporationId <= 0)
            return null;
        var taxRate = IndustryDecimal(structure["industryTaxRate"] ?? structure["taxRate"]);
        if (taxRate > 1)
            taxRate /= 100m;
        taxRate = Math.Max(0m, taxRate);
        var timeMultiplier = IndustryDouble(structure["industryTimeMultiplier"], 1d);
        if (!double.IsFinite(timeMultiplier) || timeMultiplier <= 0)
            return null;
        var isOnline = activities.Count > 0;
        var serviceTaxes = isOnline
            ? await StructureIndustryServiceTaxesAsync(facilityId, characterId, structure, services, taxRate, token)
            : new Dictionary<int, decimal>();
        return new PersistenceIndustryJobOperations.IndustryFacility(
            facilityId, solarSystemId, ownerCorporationId, taxRate, timeMultiplier, isOnline, null, null, activities,
            isOnline ? await StructureBonusesAsync(facilityId, checked((int)IndustryLong(structure["typeID"])), solarSystemId, token) : [],
            serviceTaxes);
    }

    async ValueTask<IReadOnlyDictionary<int, decimal>> StructureIndustryServiceTaxesAsync(
        long structureId,
        long characterId,
        JsonObject structure,
        JsonObject? serviceStates,
        decimal fallbackRate,
        CancellationToken token)
    {
        var rates = new Dictionary<int, decimal>();
        if (characterId <= 0 || serviceStates is null)
            return rates;
        var context = await structureDirectoryReadModel.ReadStructureSettingsContextAsync(characterId, structureId, token, structure);
        foreach (var (rawServiceId, state) in serviceStates)
        {
            if (!int.TryParse(rawServiceId, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var serviceId) ||
                IndustryLong(state) != Eve.Structures.ServiceState.Online ||
                !StructureIndustryTaxSettingIds.ContainsKey(serviceId))
                continue;

            var value = structureDirectoryReadModel.ReadServiceValue(context, serviceId);
            if (value is PyNone)
                continue;
            var rate = value switch
            {
                PyReal real when double.IsFinite(real.Value) => (decimal)real.Value / 100m,
                PyInt integer => integer.Value / 100m,
                PyLong integer => integer.Value / 100m,
                _ => fallbackRate,
            };
            rates[serviceId] = Math.Max(0m, rate);
        }
        return rates;
    }

    // The NPC industry facility rate from EveJS industryConstants.js.
    private const decimal NpcStationIndustryTax = 0.0025m;

    async ValueTask<decimal> NpcStationIndustryTaxAsync(long stationId, long characterId, CancellationToken token) =>
        stationId == Eve.FactionWarfare.FwRules.TaxModifiedStation
            ? NpcStationIndustryTax * (decimal)Eve.FactionWarfare.FwRules.NpcStationTaxModifier(
                stationId, await WarFactionOfAsync(characterId, token))
            : NpcStationIndustryTax;

    /// <summary>
    /// The facility modifiers of a structure, from the SDE: its own hull (role) bonuses from its type, and the bonuses of the rigs
    /// fitted in its rig slots (the items of its container in flags 92 to 99). The security band is the structure's system's.
    /// </summary>
    async ValueTask<IReadOnlyList<Eve.Services.Core.IndustryBonus>> StructureBonusesAsync(
        long structureId, int typeId, long solarSystemId, CancellationToken token)
    {
        var rigs = await items.InContainerSlotsAsync(structureId, IndustryBonuses.FirstRigSlotFlag,
            IndustryBonuses.LastRigSlotFlag, token);
        await dogma.EnsureTypesAsync([typeId, .. rigs.Select(item => item.TypeId)], token);
        var bonuses = new List<Eve.Services.Core.IndustryBonus>();
        if (dogma.Type(typeId) is { } hull)
            bonuses.AddRange(IndustryBonuses.HullBonuses(hull.Attributes));
        var security = solarSystems.Get(checked((int)solarSystemId))?.Security ?? 0d;
        foreach (var item in rigs)
        {
            if (dogma.Type(item.TypeId) is not { } rig)
                continue;
            var modifiers = rig.EffectIds.SelectMany(effectId => dogma.Effect(effectId)?.Modifiers ?? [])
                .Where(modifier => modifier.Domain == "structureID" && modifier.Func == ModifierFunc.Item &&
                    modifier.Operation == Operation.PostPercent && modifier.ModifyingAttributeId > 0)
                .Select(modifier => new RigModifier(modifier.ModifiedAttributeId, modifier.ModifyingAttributeId)).ToArray();
            bonuses.AddRange(IndustryBonuses.RigBonuses(new RigFit(rig.TypeId, rig.Attributes, modifiers), security));
        }
        return bonuses;
    }

    /// <summary>
    /// The system cost index applied to every system and activity. No source loaded here carries live indices
    /// (the SDE has none), so EVE_INDUSTRY_COST_INDEX (a fraction, default 0) is the project rule.
    /// </summary>
    static readonly decimal ConfiguredIndustryCostIndex = ParseCostIndex(Environment.GetEnvironmentVariable("EVE_INDUSTRY_COST_INDEX"));

    static decimal ParseCostIndex(string? text) =>
        decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 0m, 1m)
            : 0m;

    private static readonly System.Net.Http.HttpClient industryIndexHttp = new();

    private IIndustryCostIndexSource industryCostIndexes = default!;
    private Eve.Market.IndustryCostIndexCache industryCostIndexCache = default!;
    private IndustryReadyJobs industryReady = default!;
    private Eve.Host.Persistence.PgIndustryFacilityTaxStore industryFacilityTaxes = default!;

    /// <summary>The stored ESI cost indices, refreshed at most daily; EVE_INDUSTRY_INDEX_SEED=skip makes no call out.</summary>
    private IIndustryCostIndexSource IndustryCostIndexSetup()
    {
        var esi = Eve.Market.EsiIndustrySystems.ForSeed(industryIndexHttp, Env("EVE_INDUSTRY_INDEX_SEED", "auto"));
        industryCostIndexCache = new Eve.Market.IndustryCostIndexCache(
            new Eve.Market.IndustryCostIndexStore(source, marketSchema), esi, () => now(),
            message => Console.Error.WriteLine("eve-host: " + message),
            () =>
            {
                foreach (var session in characterSessions.All())
                    session.SendNotification("OnSystemActivityUpdated", "clientID");
            });
        return new StoredIndustryCostIndexes(industryCostIndexCache, ConfiguredIndustryCostIndex);
    }

    static long IndustryLong(JsonNode? value) =>
        long.TryParse(value?.ToString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : 0;

    static decimal IndustryDecimal(JsonNode? value) =>
        decimal.TryParse(value?.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : 0;

    static double IndustryDouble(JsonNode? value, double fallback) =>
        double.TryParse(value?.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var result) && double.IsFinite(result)
            ? result : fallback;

    static PyValue? FacilityField(PyValue? source, string name)
    {
        IEnumerable<KeyValuePair<PyValue, PyValue>> entries = source switch
        {
            PyDict dict => dict.Entries,
            PyObject { Args: PyDict args } => args.Entries,
            PyObjectEx { Kind: ObjectExKind.Ex1, Header: PyTuple { Items: [PyToken { Value: Eve.Services.Core.IndustryLocationWire.ClassName or "industry.job.Location" }, PyTuple, PyDict, ..] } } value
                => Eve.Services.Core.IndustryLocationWire.State(value),
            PyObjectEx { Kind: ObjectExKind.Ex1, Header: PyTuple { Items: [PyToken, PyTuple, PyDict state] } } => state.Entries,
            PyObjectEx value => value.Dict,
            _ => Array.Empty<KeyValuePair<PyValue, PyValue>>(),
        };
        foreach (var (key, value) in entries)
            if (Eve.Macho.JsSemantics.StringValue(key) == name) return value;
        return null;
    }

    static long FacilityNumber(PyValue? value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyReal real when double.IsFinite(real.Value) && real.Value >= long.MinValue &&
            real.Value <= long.MaxValue && Math.Truncate(real.Value) == real.Value => (long)real.Value,
        _ => 0,
    };


    private const int FactoryServiceId = 14;
    private const int LaboratoryServiceId = 15;

    // The station operation selects services; the live facility does not apply its legacy SDE time factors.
    private sealed record NpcOperation(IReadOnlySet<int> Services);

    private readonly object npcOperationsGate = new();
    private Task<Dictionary<int, NpcOperation>>? npcOperationsCache;

    /// <summary>The SDE station operations, shared by concurrent facility requests.</summary>
    private async Task<Dictionary<int, NpcOperation>> NpcOperationsAsync()
    {
        Task<Dictionary<int, NpcOperation>> load;
        lock (npcOperationsGate)
            load = npcOperationsCache ??= LoadNpcOperationsAsync();
        try
        {
            return await load;
        }
        catch
        {
            lock (npcOperationsGate)
                if (ReferenceEquals(npcOperationsCache, load))
                    npcOperationsCache = null;
            throw;
        }
    }

    private async Task WarmNpcOperationsAsync()
    {
        try
        {
            await NpcOperationsAsync();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"eve-host: station operation data warmup failed ({error.GetType().Name}).");
        }
    }

    private async Task<Dictionary<int, NpcOperation>> LoadNpcOperationsAsync()
    {
        var rows = await sde.ReadAsync("stationOperations", cancellationToken: CancellationToken.None);
        var operations = new Dictionary<int, NpcOperation>();
        foreach (var row in rows)
        {
            var services = new HashSet<int>();
            if (row.Doc.TryGetProperty("services", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var service in list.EnumerateArray())
                    if (service.ValueKind == JsonValueKind.Number)
                        services.Add(service.GetInt32());
            operations[(int)row.Key] = new NpcOperation(services);
        }
        return operations;
    }

    private async Task<NpcOperation?> NpcOperationAsync(int operationId) =>
        (await NpcOperationsAsync()).TryGetValue(operationId, out var operation) ? operation : null;

    /// <summary>The activities as the client reads them, with the job time factor of manufacturing and of the science activities.</summary>
    static PyValue ActivitiesPayload(
        IEnumerable<int> activityIds, double manufacturingFactor, double researchFactor,
        IReadOnlyList<Eve.Services.Core.IndustryBonus>? bonuses, PyList manufacturingCategories, PyList manufacturingGroups)
    {
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var activityId in activityIds)
        {
            var factor = activityId == Eve.Services.Core.IndustryRules.Manufacturing ? manufacturingFactor : researchFactor;
            var time = new List<PyValue>();
            var material = new List<PyValue>();
            var cost = new List<PyValue>();
            if (factor != 1d)
                time.Add(BonusModifierPayload(factor, null, null, 5));
            foreach (var bonus in bonuses ?? [])
            {
                if (bonus.ActivityId != activityId)
                    continue;
                var list = bonus.Kind switch
                {
                    Eve.Services.Core.IndustryBonusKind.Time => time,
                    Eve.Services.Core.IndustryBonusKind.Material => material,
                    _ => cost,
                };
                list.Add(BonusModifierPayload(bonus.Amount, bonus.CategoryId, bonus.GroupId, bonus.Source));
            }
            var manufacturing = activityId == IndustryRules.Manufacturing;
            entries.Add(new(new PyInt(activityId), Py.Tuple(
                new PyList(time), new PyList(material), new PyList(cost),
                manufacturing ? manufacturingCategories : new PyList([]),
                manufacturing ? manufacturingGroups : new PyList([]), new PyList([]))));
        }
        return new PyDict(entries);
    }

    /// <summary>One client modifier (amount, categoryID, groupID, invTypeID, reference) as the client's industry Facility reads it.</summary>
    static PyValue BonusModifierPayload(double amount, int? categoryId, int? groupId, int reference) =>
        Py.Tuple(
            Py.Number(amount),
            categoryId is { } category ? new PyInt(category) : (PyValue)PyNone.Instance,
            groupId is { } group ? new PyInt(group) : (PyValue)PyNone.Instance,
            PyNone.Instance,
            new PyInt(reference));

    /// <summary>The client's rigModifiers: each fitted rig's typeID and the activities it changes.</summary>
    static PyValue RigModifiersPayload(IReadOnlyList<Eve.Services.Core.IndustryBonus> bonuses) =>
        new PyDict(Eve.Services.Core.IndustryBonuses.RigActivities(bonuses).Select(rig => new KeyValuePair<PyValue, PyValue>(
            new PyInt(rig.Key),
            new PyList(rig.Value.Select(activityId => (PyValue)new PyInt(activityId)).ToList()))).ToList());

    static PyValue GlobalModifiersPayload(PyValue activities) => Py.Dict(
        ("faction", Py.Number(1)),
        ("system", new PyDict(((PyDict)activities).Entries.Select(entry =>
            new KeyValuePair<PyValue, PyValue>(entry.Key, Py.Number(1))).ToList())));

    /// <summary>The facility payload of an NPC station (the client's GetFacility shape) with its activities.</summary>
    async ValueTask<PyValue?> NpcFacilityPayloadAsync(
        Eve.Universe.Station station,
        long characterId,
        NpcOperation operation,
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, decimal>> costIndexes,
        CancellationToken token)
    {
        if (!(operation.Services.Contains(FactoryServiceId) || operation.Services.Contains(LaboratoryServiceId)))
            return null;
        var tax = await NpcStationIndustryTaxAsync(station.Id, characterId, token);
        var activities = await FacilityActivitiesPayloadAsync(
            NpcActivityIds(operation), 1d, 1d,
            station.SolarSystemId, null, token, costIndexes);
        return Py.KeyVal(
            ("facilityID", new PyLong(station.Id)),
            ("typeID", new PyInt(station.TypeId)),
            ("ownerID", new PyLong(station.OwnerId)),
            ("tax", Py.Number((double)tax)),
            ("solarSystemID", new PyInt(station.SolarSystemId)),
            ("online", PyValue.Of(true)),
            ("serviceAccess", new PyDict([])),
            ("sccTaxModifier", Py.Number(1)),
            ("rigModifiers", new PyDict([])),
            ("globalModifiers", GlobalModifiersPayload(activities)),
            ("activities", activities));
    }

    static IReadOnlySet<int> NpcActivityIds(NpcOperation operation)
    {
        var activities = new HashSet<int>();
        if (operation.Services.Contains(FactoryServiceId))
            activities.Add(Eve.Services.Core.IndustryRules.Manufacturing);
        if (operation.Services.Contains(LaboratoryServiceId))
            activities.UnionWith([
                Eve.Services.Core.IndustryRules.ResearchTime,
                Eve.Services.Core.IndustryRules.ResearchMaterial,
                Eve.Services.Core.IndustryRules.Copying,
                Eve.Services.Core.IndustryRules.Invention]);
        return activities;
    }

    async ValueTask<PyValue> FacilityActivitiesPayloadAsync(
        IEnumerable<int> activityIds,
        double manufacturingFactor,
        double researchFactor,
        long solarSystemId,
        IReadOnlyList<Eve.Services.Core.IndustryBonus>? bonuses,
        CancellationToken token,
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, decimal>>? costIndexes = null,
        IReadOnlyDictionary<int, decimal>? serviceTaxes = null)
    {
        var activitySet = activityIds.ToHashSet();
        var (categories, groups) = activitySet.Contains(IndustryRules.Manufacturing)
            ? await ManufacturingTargetsAsync(serviceTaxes, bonuses ?? [], token)
            : (new PyList([]), new PyList([]));
        var payload = AssertActivitiesDict(ActivitiesPayload(activitySet, manufacturingFactor, researchFactor, bonuses, categories, groups));
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var (key, value) in payload.Entries)
        {
            var activityId = FacilityNumber(key);
            var row = (PyTuple)value;
            var columns = row.Items.ToArray();
            var costModifiers = (PyList)columns[2];
            var activity = checked((int)activityId);
            var costIndex = costIndexes is null
                ? await industryCostIndexes.GetAsync(solarSystemId, activity, token)
                : costIndexes.TryGetValue(activity, out var systemIndexes) && systemIndexes.TryGetValue(solarSystemId, out var storedIndex)
                    ? storedIndex
                    : industryCostIndexes.Fallback;
            columns[2] = new PyList([
                .. costModifiers.Items,
                Py.Tuple(Py.Number((double)costIndex), PyNone.Instance, PyNone.Instance, PyNone.Instance, new PyInt(4)),
            ]);
            entries.Add(new(key, new PyTuple(columns)));
        }
        return new PyDict(entries);
    }

    private IReadOnlyDictionary<int, int[]>? manufacturingGroupsByCategory;

    async ValueTask<(PyList Categories, PyList Groups)> ManufacturingTargetsAsync(
        IReadOnlyDictionary<int, decimal>? serviceTaxes, IReadOnlyList<IndustryBonus> bonuses, CancellationToken token)
    {
        if (manufacturingGroupsByCategory is not { } groupsByCategory)
        {
            var blueprints = await sde.ReadAsync("blueprints", cancellationToken: token);
            var products = blueprints.Where(row => row.Doc.TryGetProperty("activities", out var activities) &&
                    activities.TryGetProperty("manufacturing", out var activity) && activity.TryGetProperty("products", out _))
                .SelectMany(row => row.Doc.GetProperty("activities").GetProperty("manufacturing").GetProperty("products").EnumerateArray())
                .Select(product => product.GetProperty("typeID").GetInt32()).Distinct().ToArray();
            var typeGroups = await sde.ReadTypeGroupsAsync([], products, token);
            var groupRows = await sde.ReadAsync("groups", typeGroups.Values.Distinct().Select(group => (long)group), token);
            manufacturingGroupsByCategory = groupsByCategory =
                groupRows.GroupBy(row => row.Doc.GetProperty("categoryID").GetInt32())
                    .ToDictionary(category => category.Key, category => category.Select(row => checked((int)row.Key)).Order().ToArray());
        }

        var categories = new List<PyValue>();
        var groups = new List<PyValue>();
        var modifiedGroups = bonuses.Where(bonus => bonus.ActivityId == IndustryRules.Manufacturing && bonus.GroupId.HasValue)
            .Select(bonus => bonus.GroupId.GetValueOrDefault()).ToHashSet();
        foreach (var (category, candidates) in groupsByCategory.OrderBy(entry => entry.Key))
        {
            var supported = serviceTaxes is null ? candidates : candidates.Where(group =>
                serviceTaxes.ContainsKey(PersistenceIndustryJobOperations.StructureServiceForActivity(IndustryRules.Manufacturing, group)))
                .ToArray();
            if (supported.Length == candidates.Length && !supported.Any(modifiedGroups.Contains))
                categories.Add(new PyInt(category));
            else
                groups.AddRange(supported.Select(group => new PyInt(group)));
        }
        return (new PyList(categories), new PyList(groups));
    }

    static PyDict AssertActivitiesDict(PyValue value) =>
        value as PyDict ?? throw new InvalidOperationException("Industry activity payload must be a dict.");

    /// <summary>GetFacilities: the NPC facilities and deployed structures in the caller's region, ordered by facility ID.</summary>
    async ValueTask<PyValue?> FacilitiesAsync(ServiceCall call, CancellationToken token)
    {
        var region = FacilityNumber(call.Session.Get("regionid"));
        var facilities = new List<(long FacilityId, PyValue Payload)>();
        var regionStations = stations.All.Where(station => region <= 0 || station.RegionId == region).ToArray();
        if (regionStations.Length > 0)
        {
            var operations = await NpcOperationsAsync();
            var stationOperations = new List<(Eve.Universe.Station Station, NpcOperation Operation)>();
            foreach (var station in regionStations)
                if (operations.TryGetValue(station.OperationId, out var operation) &&
                    (operation.Services.Contains(FactoryServiceId) || operation.Services.Contains(LaboratoryServiceId)))
                    stationOperations.Add((station, operation));

            var activityIds = stationOperations.SelectMany(entry => NpcActivityIds(entry.Operation))
                .Distinct().OrderBy(activityId => activityId).ToArray();
            var costIndexRows = await Task.WhenAll(activityIds.Select(async activityId =>
                (ActivityId: activityId, Values: await industryCostIndexes.GetActivityAsync(activityId, token))));
            var costIndexes = costIndexRows.ToDictionary(entry => entry.ActivityId, entry => entry.Values);
            foreach (var (station, operation) in stationOperations)
                if (await NpcFacilityPayloadAsync(
                        station, call.Session.CharacterId ?? 0, operation, costIndexes, token) is { } payload)
                    facilities.Add((station.Id, payload));
        }

        var structures = await ReadGameStoreTableAsync("structures", token);
        var structureRows = structures.Select(pair => (Id: IndustryLong(pair.Value?["structureID"] ?? pair.Key), Row: pair.Value as JsonObject))
            .Where(pair => pair.Id > 0 && pair.Row is not null).ToArray();
        var starbaseModules = (await deployedStore.ByKindAsync("starbase_module", token))
            .Where(module => module.GroupId is PosAssemblyArrayGroupId or PosLaboratoryGroupId &&
                StarbaseAssemblyProfiles.TryGet(module.TypeId, out _))
            .ToArray();
        var solarSystemIds = structureRows.Select(pair => IndustryLong(pair.Row!["solarSystemID"]))
            .Concat(starbaseModules.Select(module => (long)module.SolarSystemId))
            .Where(id => id > 0).Distinct().ToArray();
        var solarSystems = await sde.ReadAsync("mapSolarSystems", solarSystemIds, token);
        var regionBySystem = solarSystems.ToDictionary(
            row => row.Key,
            row => row.Doc.TryGetProperty("regionID", out var regionId) && regionId.ValueKind == System.Text.Json.JsonValueKind.Number
                ? regionId.GetInt64() : 0);
        foreach (var (facilityId, structure) in structureRows)
        {
            if (structure is null || !PersistenceStructureDirectoryReadModel.IsPersistentlyDeployedStructure(structure, facilityId))
                continue;
            var systemId = IndustryLong(structure["solarSystemID"]);
            if (!regionBySystem.TryGetValue(systemId, out var structureRegion) || structureRegion != region)
                continue;
            var facility = await ResolveIndustryStructureFacilityAsync(
                facilityId, systemId, call.Session.CharacterId ?? 0, structure, token);
            if (facility is null)
                continue;
            var typeId = checked((int)IndustryLong(structure["typeID"]));
            facilities.Add((facilityId, await IndustryFacilityPayloadAsync(
                facilityId, typeId, facility, null, structure, token)));
        }

        foreach (var module in starbaseModules)
        {
            if (!regionBySystem.TryGetValue(module.SolarSystemId, out var moduleRegion) || moduleRegion != region)
                continue;
            var facility = await ResolveIndustryFacilityAsync(
                module.DeployableId, 0, module.SolarSystemId, call.Session.CharacterId ?? 0, token);
            if (facility is null)
                continue;
            facilities.Add((module.DeployableId, await IndustryFacilityPayloadAsync(
                module.DeployableId, module.TypeId, facility, null, null, token)));
        }

        return new PyList(facilities.OrderBy(pair => pair.FacilityId).Select(pair => pair.Payload).ToArray());
    }

    /// <summary>GetFacilityTaxes: saved facility rates or the base NPC industry rate.</summary>
    async ValueTask<PyValue?> FacilityTaxesAsync(long facilityId, long characterId, CancellationToken token)
    {
        if (stations.Get(facilityId) is not null)
            return TaxPayload(new JsonObject { ["taxCorporation"] = JsonValue.Create(NpcStationIndustryTax) });
        if (facilityId > 0 && await deployedStore.GetAsync(facilityId, token) is
            { Kind: "starbase_module" } module &&
            await ResolveStarbaseAssemblyFacilityAsync(facilityId, module.SolarSystemId, characterId, token) is { } posFacility)
        {
            var settings = await industryFacilityTaxes.GetAsync(facilityId, posFacility.OwnerId, token);
            return TaxPayload(settings, settings is null ? 0m : null);
        }
        if (facilityId > 0 && await structureDirectoryReadModel.GetStructureInfoAsync(facilityId, token) is { PersistentlyDeployed: true })
        {
            var record = await structureStore.GetAsync(facilityId, token);
            if (record is not null && record.Snapshot.DestroyedMs == 0)
                return TaxPayload(record.Doc["industryTaxSettings"] as JsonObject, StructureTaxCorporationRate(record.Doc));
        }
        return TaxPayload(null, null);
    }

    static readonly string[] FacilityTaxFields =
    [
        "taxCorporation", "taxAlliance", "taxStandingsHorrible", "taxStandingsBad",
        "taxStandingsNeutral", "taxStandingsGood", "taxStandingsHigh",
    ];

    static decimal StructureTaxCorporationRate(JsonObject structure)
    {
        var rate = IndustryDecimal(structure["industryTaxRate"] ?? structure["taxRate"]);
        if (rate > 1)
            rate /= 100m;
        return Math.Max(0m, rate);
    }

    static PyValue TaxPayload(JsonObject? settings, decimal? fallbackRate = null) => Py.KeyVal(
        FacilityTaxFields.Select(field => new KeyValuePair<PyValue, PyValue>(new PyStr(field),
            settings?.ContainsKey(field) == true
                ? settings[field] is JsonNode configured ? Py.Number((double)IndustryDecimal(configured)) : PyNone.Instance
                : field == "taxCorporation" && fallbackRate is { } rate
                    ? Py.Number((double)rate)
                    : PyNone.Instance)).ToArray());

    static PyValue? TaxInputValue(PyValue? values, string field)
    {
        if (values is PyDict dict)
            return dict.Entries.FirstOrDefault(entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == field).Value;
        if (values is PyObject { Args: PyDict args })
            return args.Entries.FirstOrDefault(entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == field).Value;
        if (values is PyObjectEx objectEx)
            return objectEx.Dict.FirstOrDefault(entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == field).Value;
        return null;
    }

    static decimal? TaxInputNumber(PyValue? value) => value switch
    {
        PyNone => null,
        PyReal real when double.IsFinite(real.Value) && real.Value <= (double)decimal.MaxValue && real.Value >= (double)decimal.MinValue => Math.Max(0m, (decimal)real.Value),
        PyInt integer => Math.Max(0m, integer.Value),
        PyLong integer => Math.Max(0m, integer.Value),
        _ => null,
    };

    async ValueTask<PyValue?> SetFacilityTaxesAsync(ServiceCall call, CancellationToken token)
    {
        var facilityId = FacilityNumber(call.Arg(0));
        var ownerId = FacilityNumber(call.Arg(1));
        var characterId = call.Session.CharacterId ?? 0;
        var currentCorporationId = FacilityNumber(call.Session.Get("corpid"));
        if (facilityId <= 0 || ownerId <= 0 || ownerId != currentCorporationId || characterId <= 0 ||
            stations.Get(facilityId) is not null)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That facility could not be found.")));

        if (await deployedStore.GetAsync(facilityId, token) is { Kind: "starbase_module" } module)
        {
            var posFacility = await ResolveStarbaseAssemblyFacilityAsync(
                facilityId, module.SolarSystemId, characterId, token);
            if (posFacility is null || posFacility.OwnerId != ownerId ||
                await corporations.GetAsync(ownerId, token) is not { IsNpc: false } posCorporation ||
                await corporations.MemberAsync(characterId, token) is not { } posMember ||
                posMember.CorporationId != ownerId)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("You cannot configure taxes for that facility.")));

            var posRoles = Eve.Corporations.CorporationRoles.Session(
                posCorporation, posMember, null, await corporations.TitlesAsync(ownerId, token));
            if ((posRoles.AtAll & Eve.Corporations.CorporationRoles.StationManager) == 0)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("You need station manager access to configure this assembly array.")));

            var posSettings = await industryFacilityTaxes.GetAsync(facilityId, ownerId, token) ??
                new JsonObject
                {
                    ["taxCorporation"] = 0m,
                    ["taxAlliance"] = null,
                    ["taxStandingsHorrible"] = null,
                    ["taxStandingsBad"] = null,
                    ["taxStandingsNeutral"] = null,
                    ["taxStandingsGood"] = null,
                    ["taxStandingsHigh"] = null,
                };
            foreach (var field in FacilityTaxFields)
            {
                var input = TaxInputValue(call.Arg(2), field);
                if (input is null)
                    continue;
                posSettings[field] = TaxInputNumber(input) is { } value ? JsonValue.Create(value) : null;
            }

            await using (var connection = await source.OpenConnectionAsync(token))
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                if (!await industryFacilityTaxes.SetAsync(
                        connection, transaction, facilityId, ownerId, posSettings, token))
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Failed to persist facility tax settings.")));
                await transaction.CommitAsync(token);
            }

            foreach (var session in characterSessions.All())
                session.SendNotification("OnFacilitiesUpdated", "clientID", new PyList([new PyLong(facilityId)]));
            return PyNone.Instance;
        }

        if (await structureDirectoryReadModel.GetStructureInfoAsync(facilityId, token) is not { PersistentlyDeployed: true })
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That facility could not be found.")));

        var record = await structureStore.GetAsync(facilityId, token);
        if (record is null || record.Snapshot.DestroyedMs > 0 || record.OwnerCorporationId != ownerId)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("You cannot configure taxes for that facility.")));
        if (await ResolveIndustryFacilityAsync(
                facilityId, 0, record.SolarSystemId, characterId, token) is null)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That facility could not be found.")));
        if (await corporations.GetAsync(ownerId, token) is not { IsNpc: false } corporation ||
            await corporations.MemberAsync(characterId, token) is not { } member || member.CorporationId != ownerId)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("You cannot configure taxes for that facility.")));
        var roles = Eve.Corporations.CorporationRoles.Session(
            corporation, member, null, await corporations.TitlesAsync(ownerId, token));
        if ((roles.AtAll & Eve.Corporations.CorporationRoles.FactoryManager) == 0)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("You need factory manager access to configure this facility.")));

        var settings = record.Doc["industryTaxSettings"] is JsonObject existing
            ? (JsonObject)existing.DeepClone()
            : new JsonObject();
        foreach (var field in FacilityTaxFields)
        {
            var input = TaxInputValue(call.Arg(2), field);
            if (input is null)
                continue;
            settings[field] = TaxInputNumber(input) is { } value ? JsonValue.Create(value) : null;
        }

        await using (var connection = await source.OpenConnectionAsync(token))
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            if (!await structureStore.SetIndustryTaxSettingsAsync(
                    connection, transaction, facilityId, ownerId, settings, token))
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Failed to persist facility tax settings.")));
            await transaction.CommitAsync(token);
        }

        foreach (var session in characterSessions.All())
            session.SendNotification("OnFacilitiesUpdated", "clientID", new PyList([new PyLong(facilityId)]));
        return PyNone.Instance;
    }

    async ValueTask<PyValue> IndustryFacilityPayloadAsync(
        long facilityId,
        int typeId,
        PersistenceIndustryJobOperations.IndustryFacility facility,
        NpcOperation? operation,
        JsonObject? structureDoc,
        CancellationToken token)
    {
        var activityPayload = facility.StarbaseAssemblyTypeId > 0 &&
            StarbaseAssemblyProfiles.TryGet(facility.StarbaseAssemblyTypeId, out var assemblyProfile)
            ? await StarbaseAssemblyActivitiesPayloadAsync(assemblyProfile, facility.SolarSystemId, token)
            : await FacilityActivitiesPayloadAsync(
                operation is not null ? NpcActivityIds(operation) : facility.Activities ?? new HashSet<int>(),
                facility.TimeMultiplier,
                facility.ResearchFactor,
                facility.SolarSystemId,
                facility.ModifierBonuses,
                token, serviceTaxes: facility.ServiceTaxRates);
        var serviceTaxes = structureDoc is null
            ? new Dictionary<int, decimal>()
            : facility.ServiceTaxRates ?? new Dictionary<int, decimal>();
        var fields = new List<(string, PyValue)>
        {
            ("facilityID", new PyLong(facility.FacilityId)),
            ("typeID", new PyInt(typeId)),
            ("ownerID", new PyLong(facility.OwnerId)),
            ("tax", structureDoc is null ? Py.Number((double)facility.TaxRate) : PyNone.Instance),
            ("solarSystemID", new PyInt(facility.SolarSystemId)),
            ("online", PyValue.Of(facility.IsOnline)),
            ("serviceAccess", new PyDict(serviceTaxes.Select(pair => new KeyValuePair<PyValue, PyValue>(
                new PyInt(pair.Key), Py.Number((double)pair.Value))).ToArray())),
            ("sccTaxModifier", Py.Number(1)),
            ("rigModifiers", RigModifiersPayload(facility.ModifierBonuses)),
            ("globalModifiers", GlobalModifiersPayload(activityPayload)),
            ("activities", activityPayload),
        };
        return Py.KeyVal(fields.ToArray());
    }

    async ValueTask<PyValue> StarbaseAssemblyActivitiesPayloadAsync(
        StarbaseAssemblyProfile profile, long solarSystemId, CancellationToken token)
    {
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var (activityId, activity) in profile.Activities.OrderBy(pair => pair.Key))
        {
            async ValueTask<PyList> Modifiers(double baseAmount, Func<StarbaseAssemblyModifier, double> groupAmount, bool includeCostIndex = false)
            {
                var rows = new List<PyValue>();
                if (baseAmount != 1d)
                    rows.Add(Py.Tuple(Py.Number(baseAmount), PyNone.Instance, PyNone.Instance, PyNone.Instance, new PyInt(4)));
                foreach (var (groupId, group) in activity.GroupModifiers.OrderBy(pair => pair.Key))
                {
                    var amount = groupAmount(group);
                    if (amount != 1d)
                        rows.Add(Py.Tuple(Py.Number(amount), PyNone.Instance, new PyInt(groupId), PyNone.Instance, new PyInt(4)));
                }
                if (includeCostIndex)
                {
                    var costIndex = await industryCostIndexes.GetAsync(solarSystemId, activityId, token);
                    rows.Add(Py.Tuple(Py.Number((double)costIndex), PyNone.Instance, PyNone.Instance, PyNone.Instance, new PyInt(4)));
                }
                return new PyList(rows);
            }

            entries.Add(new(new PyInt(activityId), Py.Tuple(
                await Modifiers(activity.Time, group => group.Time),
                await Modifiers(activity.Material, group => group.Material),
                await Modifiers(activity.Cost, group => group.Cost, includeCostIndex: true),
                new PyList(activity.Categories.Select(value => (PyValue)new PyInt(value)).ToArray()),
                new PyList(activity.Groups.Select(value => (PyValue)new PyInt(value)).ToArray()),
                new PyList([]))));
        }
        return new PyDict(entries);
    }

    /// <summary>
    /// GetFacilityLocations: the station hangar of an NPC station, as the client's industry.Location object (itemID, typeID,

    /// </summary>
    static PyValue IndustryLocation(
        long itemId, long inventoryLocationId, int typeId, long ownerId, int flagId,
        long solarSystemId, bool canView, bool canTake, bool includeInventoryMapping = false)
    {
        var fields = new List<KeyValuePair<PyValue, PyValue>>
        {
            new(new PyStr("itemID"), new PyLong(itemId)),
            new(new PyStr("typeID"), new PyInt(typeId)),
            new(new PyStr("ownerID"), new PyLong(ownerId)),
            new(new PyStr("flagID"), new PyInt(flagId)),
            new(new PyStr("solarSystemID"), new PyInt(checked((int)solarSystemId))),
            new(new PyStr("canView"), PyValue.Of(canView)),
            new(new PyStr("canTake"), PyValue.Of(canTake)),
        };
        if (includeInventoryMapping)
            fields.Add(new(new PyStr("inventoryLocationID"), new PyLong(inventoryLocationId)));
        return Py.ReducedObject(Eve.Services.Core.IndustryLocationWire.ClassName, new PyDict(fields));
    }

    async ValueTask<PyValue> FacilityLocationsAsync(
        long facilityId, long ownerId, bool corporate, long characterId, CancellationToken token,
        bool includeInventoryMapping = false)
    {
        if (facilityId <= 0 || ownerId <= 0 || characterId <= 0)
            return new PyList([]);
        if (stations.Get(facilityId) is { } station)
        {
            var facility = await ResolveIndustryFacilityAsync(
                facilityId, facilityId, station.SolarSystemId, characterId, token);
            if (facility is null)
                return new PyList([]);
            if (!corporate)
            {
                if (ownerId != characterId)
                    return new PyList([]);
                var root = IndustryLocation(station.Id, station.Id, station.TypeId, ownerId,
                    Eve.Services.Core.IndustryRules.PersonalStationHangarFlag, station.SolarSystemId, true, true,
                    includeInventoryMapping);
                var nested = await IndustryContainerLocationsAsync(
                    [root], [station.Id], ownerId, false, token, includeInventoryMapping);
                return new PyList([root, .. nested]);
            }
            return await CorporationFacilityLocationsAsync(
                facilityId, ownerId, characterId, station.TypeId, station.SolarSystemId, token,
                includeInventoryMapping);
        }

        if (await deployedStore.GetAsync(facilityId, token) is { Kind: "starbase_module" } module)
        {
            var facility = await ResolveStarbaseAssemblyFacilityAsync(facilityId, module.SolarSystemId, characterId, token);
            if (!corporate || facility is null || facility.StarbaseTowerId <= 0 || facility.OwnerId != ownerId)
                return new PyList([]);
            return await StarbaseAssemblyLocationsAsync(
                facilityId, ownerId, characterId, checked((int)module.TypeId), facility.SolarSystemId, token,
                includeInventoryMapping);
        }

        if (await ReadIndustryStructureAsync(facilityId, token) is not { } structure)
            return new PyList([]);
        var systemId = IndustryLong(structure["solarSystemID"]);
        var typeId = checked((int)IndustryLong(structure["typeID"]));
        var resolved = await ResolveIndustryStructureFacilityAsync(facilityId, systemId, characterId, structure, token,
            includeOffline: includeInventoryMapping);
        if (resolved is null)
            return new PyList([]);
        if (!corporate)
        {
            if (ownerId != characterId)
                return new PyList([]);
            var root = IndustryLocation(facilityId, facilityId, typeId, ownerId,
                Eve.Services.Core.IndustryRules.PersonalStationHangarFlag, systemId, true, true,
                includeInventoryMapping);
            var nested = await IndustryContainerLocationsAsync(
                [root], [facilityId], ownerId, false, token, includeInventoryMapping);
            return new PyList([root, .. nested]);
        }
        return await CorporationFacilityLocationsAsync(
            facilityId, ownerId, characterId, typeId, systemId, token, includeInventoryMapping);
    }

    async ValueTask<PyValue> StarbaseAssemblyLocationsAsync(
        long facilityId, long corporationId, long characterId, int facilityTypeId,
        long solarSystemId, CancellationToken token, bool includeInventoryMapping)
    {
        var corporation = await corporations.GetAsync(corporationId, token);
        var member = await corporations.MemberAsync(characterId, token);
        if (corporation is null || corporation.IsNpc || member is null || member.CorporationId != corporationId)
            return new PyList([]);
        var roles = Eve.Corporations.CorporationRoles.Session(
            corporation, member, facilityId, await corporations.TitlesAsync(corporationId, token));
        var locations = new List<PyValue>();
        foreach (var flag in Enumerable.Range(
            Eve.Services.Core.IndustryRules.CorporationHangarFirstFlag,
            Eve.Services.Core.IndustryRules.CorporationHangarLastFlag - Eve.Services.Core.IndustryRules.CorporationHangarFirstFlag + 1))
        {
            var canView = Eve.Corporations.CorporationRoles.HasHangarAccess(roles, facilityId, flag, take: false);
            if (!canView)
                continue;
            var canTake = Eve.Corporations.CorporationRoles.HasHangarAccess(roles, facilityId, flag, take: true);
            locations.Add(IndustryLocation(facilityId, facilityId, facilityTypeId, corporationId,
                flag, solarSystemId, true, canTake, includeInventoryMapping));
        }
        return new PyList(locations);
    }

    async ValueTask<PyValue> CorporationFacilityLocationsAsync(
        long facilityId, long corporationId, long characterId, int facilityTypeId,
        long solarSystemId, CancellationToken token, bool includeInventoryMapping = false)
    {
        var corporation = await corporations.GetAsync(corporationId, token);
        var member = await corporations.MemberAsync(characterId, token);
        if (corporation is null || corporation.IsNpc || member is null || member.CorporationId != corporationId)
            return new PyList([]);
        var roles = Eve.Corporations.CorporationRoles.Session(
            corporation, member, facilityId, await corporations.TitlesAsync(corporationId, token));
        var office = (await corporationOfficeStore.ForCorporationAsync(corporationId, token))
            .FirstOrDefault(candidate => candidate.StationId == facilityId);
        if (office is null)
            return new PyList([]);

        var locations = new List<PyValue>();
        var hangarLocations = new List<PyValue>();
        var legacyHangarLocations = new List<PyValue>();
        var clientRootItemId = stations.Get(facilityId) is not null ? office.OfficeId : facilityId;
        var clientRootTypeId = stations.Get(facilityId) is not null ? IndustryOfficeTypeId : facilityTypeId;
        var hangarInventoryLocationIds = new[] { office.HangarLocationId, office.OfficeId, office.OfficeFolderId }
            .Where(office.HoldsLocation).Distinct().ToArray();
        var factoryManager = (roles.AtAll & Eve.Corporations.CorporationRoles.FactoryManager) != 0;
        foreach (var flag in Enumerable.Range(
            Eve.Services.Core.IndustryRules.CorporationHangarFirstFlag,
            Eve.Services.Core.IndustryRules.CorporationHangarLastFlag - Eve.Services.Core.IndustryRules.CorporationHangarFirstFlag + 1))
        {
            var canView = factoryManager || Eve.Corporations.CorporationRoles.HasHangarAccess(roles, facilityId, flag, take: false);
            if (!canView)
                continue;
            var canTake = factoryManager && Eve.Corporations.CorporationRoles.HasHangarAccess(roles, facilityId, flag, take: true);
            hangarLocations.Add(IndustryLocation(clientRootItemId, office.HangarLocationId, clientRootTypeId,
                corporationId, flag, solarSystemId, true, canTake, includeInventoryMapping));
            if (includeInventoryMapping)
                foreach (var legacyLocationId in hangarInventoryLocationIds.Skip(1))
                    legacyHangarLocations.Add(IndustryLocation(clientRootItemId, legacyLocationId, clientRootTypeId,
                        corporationId, flag, solarSystemId, true, canTake, includeInventoryMapping: true));
        }
        locations.AddRange(hangarLocations);
        locations.AddRange(legacyHangarLocations);
        locations.AddRange(await IndustryContainerLocationsAsync(
            hangarLocations, hangarInventoryLocationIds, corporationId, factoryManager, token,
            includeInventoryMapping));
        var deliveryView = factoryManager || Eve.Corporations.CorporationRoles.HasHangarAccess(
            roles, facilityId, Eve.Services.Core.IndustryRules.CorporationDeliveriesFlag, take: false);
        if (deliveryView)
        {
            var deliveryTake = factoryManager;
            locations.Add(IndustryLocation(facilityId, facilityId, facilityTypeId, corporationId,
                Eve.Services.Core.IndustryRules.CorporationDeliveriesFlag, solarSystemId, true, deliveryTake,
                includeInventoryMapping));
        }
        return new PyList(locations);
    }

    async ValueTask<IReadOnlyList<PyValue>> IndustryContainerLocationsAsync(
        IReadOnlyList<PyValue> roots,
        IReadOnlyCollection<long> inventoryRootIds,
        long ownerId,
        bool hasCorporationIndustryJobAccess,
        CancellationToken token,
        bool includeInventoryMapping = false)
    {
        var eligibleRoots = roots.Select(root => new
            {
                FlagId = checked((int)FacilityNumber(FacilityField(root, "flagID"))),
                SolarSystemId = FacilityNumber(FacilityField(root, "solarSystemID")),
                CanView = Eve.Macho.JsSemantics.Truthy(FacilityField(root, "canView")),
                CanTake = Eve.Macho.JsSemantics.Truthy(FacilityField(root, "canTake")),
            })
            .Where(root => root.CanView && (root.CanTake || hasCorporationIndustryJobAccess))
            .ToArray();
        if (eligibleRoots.Length == 0)
            return [];

        var accessibleFlags = eligibleRoots.Select(root => root.FlagId).ToHashSet();
        var contents = await items.InLocationsAsync(inventoryRootIds.Where(id => id > 0), ownerId, token);
        var candidates = contents.Where(item => item.Singleton && accessibleFlags.Contains(item.Flag)).ToList();
        if (candidates.Count == 0)
            return [];

        var typeRows = await sde.ReadAsync("types", candidates.Select(item => (long)item.TypeId).Distinct().ToArray(), token);
        var groupsByType = typeRows.ToDictionary(row => checked((int)row.Key), row =>
            row.Doc.TryGetProperty("groupID", out var group) && group.ValueKind == System.Text.Json.JsonValueKind.Number
                ? group.GetInt32() : 0);
        var locations = new List<PyValue>();
        foreach (var container in candidates)
        {
            if (!groupsByType.TryGetValue(container.TypeId, out var groupId) ||
                Eve.Services.Core.IndustryRules.ContainerContentsFlag(groupId) is null)
                continue;
            foreach (var root in eligibleRoots.Where(root => root.FlagId == container.Flag))
            {
                locations.Add(IndustryLocation(container.Id, container.Id, container.TypeId, ownerId,
                    root.FlagId, root.SolarSystemId, root.CanView, root.CanTake, includeInventoryMapping));
            }
        }
        return locations;
    }

    internal static PyValue ActivityModifiersPayload(IReadOnlyDictionary<int, decimal> indexes)
    {
        var activityIds = new[]
        {
            Eve.Services.Core.IndustryRules.Manufacturing,
            Eve.Services.Core.IndustryRules.ResearchTime,
            Eve.Services.Core.IndustryRules.ResearchMaterial,
            Eve.Services.Core.IndustryRules.Copying,
            Eve.Services.Core.IndustryRules.Invention,
            Eve.Services.Core.IndustryRules.Reaction,
        };
        return new PyDict(activityIds.Select(activityId => new KeyValuePair<PyValue, PyValue>(
            new PyInt(activityId), Py.Number((double)indexes[activityId]))).ToList());
    }

    async ValueTask<PyValue?> FacilityManagerRpcAsync(ServiceCall call, CancellationToken token)
    {
        async ValueTask<PyValue?> ReadFacilityAsync(long facilityId)
        {
            if (facilityId <= 0) return null;
            var station = stations.Get(facilityId);
            var characterId = call.Session.CharacterId ?? 0;
            if (station is not null)
            {
                var operation = await NpcOperationAsync(station.OperationId);
                var facility = await ResolveIndustryFacilityAsync(facilityId, 0, station.SolarSystemId, characterId, token);
                return facility is null ? null : await IndustryFacilityPayloadAsync(
                    facilityId, station.TypeId, facility, operation, null, token);
            }
            if (await deployedStore.GetAsync(facilityId, token) is { Kind: "starbase_module" } module)
            {
                var facility = await ResolveStarbaseAssemblyFacilityAsync(facilityId, module.SolarSystemId, characterId, token);
                return facility is null ? null : await IndustryFacilityPayloadAsync(
                    facilityId, checked((int)module.TypeId), facility, null, null, token);
            }
            if (await ReadIndustryStructureAsync(facilityId, token) is not { } structureDoc)
                return null;
            var structureFacility = await ResolveIndustryStructureFacilityAsync(
                facilityId, IndustryLong(structureDoc["solarSystemID"]), characterId, structureDoc, token, includeOffline: true);
            return structureFacility is null ? null : await IndustryFacilityPayloadAsync(
                facilityId, checked((int)IndustryLong(structureDoc["typeID"])), structureFacility, null, structureDoc, token);
        }

        if (call.Method == "GetFacilities")
            return await FacilitiesAsync(call, token);
        if (call.Method == "GetMaxActivityModifiers")
        {
            var indexes = new Dictionary<int, decimal>();
            foreach (var activityId in new[]
            {
                Eve.Services.Core.IndustryRules.Manufacturing,
                Eve.Services.Core.IndustryRules.ResearchTime,
                Eve.Services.Core.IndustryRules.ResearchMaterial,
                Eve.Services.Core.IndustryRules.Copying,
                Eve.Services.Core.IndustryRules.Invention,
                Eve.Services.Core.IndustryRules.Reaction,
            })
            {
                var systemIndexes = await industryCostIndexes.GetActivityAsync(activityId, token);
                indexes[activityId] = systemIndexes.Count == 0
                    ? industryCostIndexes.Fallback
                    : systemIndexes.Values.Max();
            }
            return ActivityModifiersPayload(indexes);
        }
        if (call.Method == "GetFacilityTaxes")
            return await FacilityTaxesAsync(FacilityNumber(call.Arg(0)), call.Session.CharacterId ?? 0, token);
        if (call.Method == "SetFacilityTaxes")
            return await SetFacilityTaxesAsync(call, token);
        if (call.Method == "GetFacilityLocations")
        {
            var ownerId = FacilityNumber(call.Arg(1));
            return await FacilityLocationsAsync(
                FacilityNumber(call.Arg(0)), ownerId,
                ownerId > 0 && FacilityNumber(call.Session.Get("corpid")) == ownerId,
                call.Session.CharacterId ?? 0, token);
        }
        if (call.Method == "GetFacility")
            return await ReadFacilityAsync(FacilityNumber(call.Arg(0)));
        if (call.Method != "GetFacilitiesByID")
            return null;

        var requested = RequestedFacilityIds(call.Arg(0));
        var facilities = new List<PyValue>();
        foreach (var facilityId in requested)
            if (await ReadFacilityAsync(facilityId) is { } facility)
                facilities.Add(facility);
        return new PyList(facilities);
    }

    internal static long[] RequestedFacilityIds(PyValue value)
    {
        var ids = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => PyValue.PythonSetItems(value)?.Items ?? [],
        };
        return ids.Select(FacilityNumber).Where(id => id > 0).Distinct().ToArray();
    }

    async ValueTask<IReadOnlyList<Eve.Services.Core.IndustryJobLocation>> ResolveIndustryJobLocationsAsync(
        long facilityId, long ownerId, long characterId, CancellationToken token)
    {
        if (facilityId <= 0 || ownerId <= 0 || characterId <= 0)
            return [];
        var corporate = false;
        if (ownerId != characterId)
        {
            var member = await corporations.MemberAsync(characterId, token);
            if (member is null || member.CorporationId != ownerId)
                return [];
            corporate = true;
        }

        var payload = await FacilityLocationsAsync(
            facilityId, ownerId, corporate, characterId, token, includeInventoryMapping: true);
        if (payload is not PyList locations)
            return [];
        var locationTypeIds = locations.Items.Select(location => FacilityNumber(FacilityField(location, "typeID")))
            .Where(typeId => typeId > 0).Distinct().ToArray();
        var typeRows = await sde.ReadAsync("types", locationTypeIds, token);
        var groupsByType = typeRows.ToDictionary(row => row.Key,
            row => row.Doc.TryGetProperty("groupID", out var group) && group.ValueKind == System.Text.Json.JsonValueKind.Number
                ? group.GetInt32() : 0);
        var authorized = new List<Eve.Services.Core.IndustryJobLocation>(locations.Items.Count);
        foreach (var location in locations.Items)
        {
            var itemId = FacilityNumber(FacilityField(location, "itemID"));
            var inventoryLocationId = FacilityNumber(FacilityField(location, "inventoryLocationID"));
            var locationOwnerId = FacilityNumber(FacilityField(location, "ownerID"));
            var flagId = FacilityNumber(FacilityField(location, "flagID"));
            if (itemId <= 0 || locationOwnerId <= 0 || inventoryLocationId <= 0 ||
                flagId < 0 || flagId > int.MaxValue)
                continue;
            var typeId = FacilityNumber(FacilityField(location, "typeID"));
            var inventoryFlagId = groupsByType.TryGetValue(typeId, out var groupId)
                ? Eve.Services.Core.IndustryRules.ContainerContentsFlag(groupId) ?? -1
                : -1;
            authorized.Add(new Eve.Services.Core.IndustryJobLocation(
                itemId,
                (int)flagId,
                inventoryLocationId,
                locationOwnerId,
                Eve.Macho.JsSemantics.Truthy(FacilityField(location, "canView")),
                Eve.Macho.JsSemantics.Truthy(FacilityField(location, "canTake")),
                inventoryFlagId));
        }
        return authorized;
    }

    private async Task IndustryFacilities()
    {
        _ = Task.Run(WarmNpcOperationsAsync);
        deployedStore ??= new Eve.Ships.PgDeployedStore(source, spaceSchema);
        industryFacilityTaxes = new Eve.Host.Persistence.PgIndustryFacilityTaxStore(source, industrySchema);
        industryCostIndexes = IndustryCostIndexSetup();
        receiveIndustryCostIndexCache?.Invoke(industryCostIndexCache);
        industryCostIndexCache.StartRefreshIfStale();
        industryReady = new IndustryReadyJobs(source, industrySchema, foundations.Events, foundations.Scheduler, () => now());
        industryReady.Register();
        structureTimers.ChangeServiceDependentsAsync = industryReady.ChangeStructureServiceAsync;
        industryJobOperations = new PersistenceIndustryJobOperations(
            source, industrySchema, items, economyWallets, skills, sde, adjustedPrices, corporations,
            foundations.Events, stations,
            (facility, station, system, pilot, token) => ResolveIndustryFacilityAsync(facility, station, system, pilot, token, includeOffline: true),
            industryCostIndexes,
            async (characterId, token) => (await characters.GetAsync(characterId, token)) is { } character ? (long?)character.SolarSystemId : null,
            industryReady, now, ResolveIndustryJobLocationsAsync, structureStore,
            clusterOptions.ExpertSystemsEnabled ? expertSystems : null, dogma);
        await industryJobOperations.RestoreStructureJobServicesAsync(CancellationToken.None);
        await industryReady.StartAsync();
        await goneStructureGoods.RecoverAsync();

    }

    static long PositiveMapRpcId(PyValue value) => value switch
    {
        PyInt number when number.Value > 0 => number.Value,
        PyLong number when number.Value > 0 => number.Value,
        PyReal number when double.IsFinite(number.Value) && number.Value > 0 &&
            number.Value <= long.MaxValue && Math.Truncate(number.Value) == number.Value => (long)number.Value,
        PyStr text when long.TryParse(text.Value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var number) && number > 0 => number,
        _ => 0,
    };

    static int MapActivityId(PyValue value)
    {
        var id = PositiveMapRpcId(value);
        return id > 0 && id <= int.MaxValue ? (int)id : 0;
    }

    async ValueTask<PyValue?> ReadMapRpcDataAsync(ServiceCall call)
    {
        switch (call.Method)
        {
            case "GetDeadspaceAgentsMap":
                return await ReadDeadspaceAgentsAsync(call);
            case "GetDeadspaceComplexMap":
                return await ReadDeadspaceComplexesAsync(call);
            case "GetCurrentSovData":
                return await sovereigntyReadModel.ReadCurrentMapDataAsync(
                    PositiveMapRpcId(call.Arg(0)),
                    await mapSolarSystems.Value.WaitAsync(call.Cancellation),
                    call.Cancellation);
            case "GetFacWarZoneInfo":
                return await FactionWarfareZoneInfoAsync(PositiveMapRpcId(call.Arg(0)), call.Cancellation);
            case "GetRecentSovActivity":
                return await sovereigntyReadModel.ReadRecentSovActivityAsync(call.Cancellation);
            case "GetIndustryCostModifier":
                return await industryJobOperations.ReadMapIndustryCostModifierAsync(
                    MapActivityId(call.Arg(0)),
                    await mapIndustrySystems.Value.WaitAsync(call.Cancellation),
                    call.Cancellation);
            case "GetIndustryJobsOverLast24Hours":
                return await industryJobOperations.ReadMapIndustryJobsOverLast24HoursAsync(
                    MapActivityId(call.Arg(0)), now(), call.Cancellation);
            default:
                return null;
        }
    }

    private Task IndustryMap()
    {
        mapSolarSystems = new Lazy<Task<IReadOnlyList<Eve.Sde.SdeRow>>>(() =>
            sde.ReadAsync("mapSolarSystems", cancellationToken: CancellationToken.None));
        mapIndustrySystems = new Lazy<Task<IReadOnlyList<Eve.Sde.SdeRow>>>(() =>
            sde.ReadAsync("mapSolarSystems", cancellationToken: CancellationToken.None));
        foundations.Events.Subscribe(
            "industry.facility.client-notifications", [IndustryReadyJobs.FacilityJobsChangedTopic], (context, _) =>
            {
                if (context.Event.Payload<IndustryReadyJobs.FacilityJobsChanged>() is { } change)
                    context.AfterCommit(_ =>
                    {
                        IndustryJobClientNotifications.SendFacilityChange(characterSessions, change);
                        return Task.CompletedTask;
                    });
                return Task.CompletedTask;
            });
        foundations.Events.Subscribe(
            "industry.jobs.client-notifications",
            [Eve.Services.Core.IndustryJobEvents.Changed],
            async (context, token) =>
            {
                token.ThrowIfCancellationRequested();
                var change = context.Event.Payload<Eve.Services.Core.IndustryJobChangedEvent>();
                if (change is null)
                    return;

                // Outbox entries written before the delivered-status migration can still be waiting for dispatch.
                if (change.Status == 100 && change.OutputItemIds is not null)
                    change = change with { Status = IndustryReadyJobs.StatusDelivered };

                ItemRow[] rows = [];
                if (change.Status == IndustryReadyJobs.StatusDelivered && change.OutputItemIds is { Length: > 0 } ids)
                {
                    var created = (await items.GetManyAsync(ids, token))
                        .Where(item => item.OwnerId == change.OwnerId).ToArray();
                    var types = await itemTypes.GetAsync(created.Select(item => item.TypeId), token);
                    rows = created.Where(item => types.ContainsKey(item.TypeId)).Select(item =>
                    {
                        var type = types[item.TypeId];
                        return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
                            item.Singleton ? -1 : item.Quantity, type.GroupId, type.CategoryId);
                    }).ToArray();
                }
                var inventoryTypes = change.InventoryChanges is { Length: > 0 } inventoryChanges
                    ? await itemTypes.GetAsync(inventoryChanges.Select(item => item.After.TypeId), token)
                    : new Dictionary<int, ItemType>();
                context.AfterCommit(async afterCommitToken =>
                {
                    try
                    {
                        await IndustryJobClientNotifications.SendInventoryChangesAsync(
                            characterSessions, change, inventoryTypes, ResolveIndustryJobLocationsAsync, afterCommitToken);
                        await IndustryJobClientNotifications.SendOutputsAsync(
                            characterSessions, change, rows, ResolveIndustryJobLocationsAsync, afterCommitToken);
                    }
                    finally
                    {
                        IndustryJobClientNotifications.Send(characterSessions, change);
                    }
                });
            });
        return Task.CompletedTask;
    }
}
