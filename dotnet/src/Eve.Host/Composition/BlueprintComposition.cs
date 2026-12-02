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
        return ToBlueprintRecord(item, await BlueprintLocationAsync(item.LocationId, cancellationToken), type?.CategoryId);
    }


    private async ValueTask<IReadOnlyList<BlueprintRecord>> ReadOwnedBlueprintsAsync(long ownerId, CancellationToken cancellationToken)
    {
        var records = new List<BlueprintRecord>();
        var locations = new Dictionary<long, BlueprintLocation>();
        foreach (var item in await items.OwnedByAsync(ownerId, cancellationToken))
        {
            var type = await itemTypes.GetAsync(item.TypeId, cancellationToken);
            if (IsIndustryBlueprint(item, type?.CategoryId))
            {
                if (!locations.TryGetValue(item.LocationId, out var location))
                    locations[item.LocationId] = location = await BlueprintLocationAsync(item.LocationId, cancellationToken);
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

    private readonly record struct BlueprintLocation(int TypeId, long SystemId, long? FacilityId);

    private static bool IsIndustryBlueprint(Eve.Inventory.Item item, int? category) =>
        category == BlueprintCategoryId ||
        category == IndustryRules.AncientRelicCategoryId && !item.Singleton && item.Quantity > 0;

    private static BlueprintRecord ToBlueprintRecord(Eve.Inventory.Item item, BlueprintLocation location, int? category) =>
        new(item.Id, item.TypeId, item.OwnerId, item.LocationId, location.TypeId, item.Flag, item.BlueprintCopy,
            item.BlueprintRuns, item.MaterialEfficiency, item.TimeEfficiency, location.SystemId,
            item.Flag == CorporationOfficeStore.ImpoundedFlag, location.FacilityId,
            category == IndustryRules.AncientRelicCategoryId ? item.Quantity : null);

    private async ValueTask<BlueprintLocation> BlueprintLocationAsync(long locationId, CancellationToken cancellationToken)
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
            if (container is null) break;
            if (depth == 0) locationType = container.TypeId;
            current = container.LocationId;
        }
        return new(locationType, 0, null);
    }
}
