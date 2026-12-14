using System.Text.Json.Nodes;
using Eve.Corporations;
using Eve.Services.Core;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    // the SDE category "Blueprint" (categories key 9): blueprint items have a group of their own per kind, so the group does not identify them
    private const int BlueprintCategoryId = 9;
    private const int MaxLocationDepth = 8;

    /// <summary>The blueprint item with that id, or null when it is not a blueprint.</summary>
    private async ValueTask<BlueprintRecord?> ReadBlueprintAsync(long itemId, CancellationToken cancellationToken)
    {
        var item = await items.GetAsync(itemId, cancellationToken);
        if (item is null) return null;
        var type = await itemTypes.GetAsync(item.TypeId, cancellationToken);
        if (!IsIndustryBlueprint(item, type?.CategoryId)) return null;
        var officeLocations = new BlueprintOfficeLocations(corporationOfficeStore, item.OwnerId);
        return ToBlueprintRecord(item,
            await BlueprintLocationAsync(item.LocationId, officeLocations, cancellationToken), type?.CategoryId);
    }


    private async ValueTask<IReadOnlyList<BlueprintRecord>> ReadOwnedBlueprintsAsync(long ownerId, CancellationToken cancellationToken)
    {
        var records = new List<BlueprintRecord>();
        var locations = new Dictionary<long, BlueprintLocation>();
        var officeLocations = new BlueprintOfficeLocations(corporationOfficeStore, ownerId);
        foreach (var item in await items.OwnedByAsync(ownerId, cancellationToken))
        {
            var type = await itemTypes.GetAsync(item.TypeId, cancellationToken);
            if (IsIndustryBlueprint(item, type?.CategoryId))
            {
                if (!locations.TryGetValue(item.LocationId, out var location))
                    locations[item.LocationId] = location = await BlueprintLocationAsync(
                        item.LocationId, officeLocations, cancellationToken);
                records.Add(ToBlueprintRecord(item, location, type?.CategoryId));
            }
        }
        return records;
    }


    private async ValueTask<IReadOnlyDictionary<long, long>> ReadActiveJobsAsync(long ownerId, CancellationToken cancellationToken)
    {
        var result = new Dictionary<long, long>();
        var table = await industryJobOperations.ReadJobsAsync(
            new IndustryJobQuery(IndustryJobReadKind.ByOwner, ownerId, IncludeCompleted: false), cancellationToken);
        if (table?["jobs"] is not JsonObject jobs) return result;
        foreach (var (key, node) in jobs)
        {
            if (node is not JsonObject job || !long.TryParse(key, out var jobId)) continue;
            if (long.TryParse(job["blueprintID"]?.ToString(), out var blueprintId) && blueprintId > 0)
                result[blueprintId] = jobId;
        }
        return result;
    }

    private readonly record struct BlueprintLocation(
        int TypeId, long SystemId, long? FacilityId, long? ClientLocationId = null);

    private sealed class BlueprintOfficeLocations(CorporationOfficeStore store, long corporationId)
    {
        private Task<IReadOnlyList<CorporationOffice>>? offices;

        public async ValueTask<CorporationOffice?> ByFolderIdAsync(long folderId, CancellationToken cancellationToken) =>
            (await GetOfficesAsync(cancellationToken)).FirstOrDefault(office => office.OfficeFolderId == folderId);

        public async ValueTask<CorporationOffice?> ByOfficeIdAsync(long officeId, CancellationToken cancellationToken) =>
            (await GetOfficesAsync(cancellationToken)).FirstOrDefault(office => office.OfficeId == officeId);

        private async ValueTask<IReadOnlyList<CorporationOffice>> GetOfficesAsync(CancellationToken cancellationToken)
        {
            var officesTask = offices ??= store.ForCorporationAsync(corporationId, cancellationToken);
            return await officesTask;
        }
    }

    private static bool IsIndustryBlueprint(Eve.Inventory.Item item, int? category) =>
        category == BlueprintCategoryId ||
        category == IndustryRules.AncientRelicCategoryId && !item.Singleton && item.Quantity > 0;

    private static BlueprintRecord ToBlueprintRecord(Eve.Inventory.Item item, BlueprintLocation location, int? category) =>
        new(item.Id, item.TypeId, item.OwnerId, item.LocationId, location.TypeId, item.Flag, item.BlueprintCopy,
            item.BlueprintRuns, item.MaterialEfficiency, item.TimeEfficiency, location.SystemId,
            item.Flag == CorporationOfficeStore.ImpoundedFlag, location.FacilityId,
            category == IndustryRules.AncientRelicCategoryId ? item.Quantity : null, location.ClientLocationId);

    private async ValueTask<BlueprintLocation> BlueprintLocationAsync(
        long locationId, BlueprintOfficeLocations officeLocations, CancellationToken cancellationToken)
    {
        var current = locationId;
        var locationType = 0;
        for (var depth = 0; depth < MaxLocationDepth; depth++)
        {
            if (stations.Get(current) is { } station)
                return new(depth == 0 ? station.TypeId : locationType, station.SolarSystemId, current);
            if (await structureStore.GetAsync(current, cancellationToken) is { Snapshot.DestroyedMs: 0 } structure)
                return new(depth == 0 ? structure.TypeId : locationType, structure.SolarSystemId, current);
            var container = await items.GetAsync(current, cancellationToken);
            if ((container is null || StarbaseAssemblyProfiles.TryGet(container.TypeId, out _)) &&
                await deployedStore.GetAsync(current, cancellationToken) is { Kind: "starbase_module", ControlTowerId: > 0 } module &&
                StarbaseAssemblyProfiles.TryGet(module.TypeId, out _))
                return new(depth == 0 ? module.TypeId : locationType, module.SolarSystemId, current);
            if (depth == 0 && container is not null)
                locationType = container.TypeId;
            var office = container is null
                ? await officeLocations.ByOfficeIdAsync(current, cancellationToken)
                : container.TypeId == CorporationOfficeStore.OfficeFolderTypeId
                    ? await officeLocations.ByFolderIdAsync(container.Id, cancellationToken)
                    : null;
            if (office is not null)
            {
                if (depth == 0 && stations.Get(office.StationId) is { } officeStation)
                    return new(IndustryOfficeTypeId, officeStation.SolarSystemId, office.StationId, office.OfficeId);
                if (depth == 0 && await structureStore.GetAsync(office.StationId, cancellationToken) is
                    { Snapshot.DestroyedMs: 0 } officeStructure)
                    return new(officeStructure.TypeId, officeStructure.SolarSystemId, office.StationId, office.StationId);
                return new(locationType, office.SolarSystemId, office.StationId);
            }
            if (container is null) break;
            current = container.LocationId;
        }
        return new(locationType, 0, null);
    }
}
