using System.Collections.Concurrent;
using Eve.Dungeons.Incursions;
using Eve.Services.Space.Waves;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>
/// The beacons of an incursion's sites. The client finds them by the balls it holds: it lists each ball of its system whose slim item has an incursion's
/// <c>archetypeID</c>, names it by <c>dungeonNameID</c> and warps to it as an item. The simulation shows a beacon to every pilot of its system.
/// </summary>
public sealed partial class SpaceContainers
{
    /// <summary>The deployed record kind of a site's beacon.</summary>
    public const string SiteBeaconKind = "site_beacon";

    /// <summary>A beacon's deployable id is this base plus its dungeon instance's id. It is below 2^53, as a warp sends it as a double.</summary>
    private const long SiteBeaconIdBase = 7_000_000_000_000_000L;

    private const int BeaconGroupId = 310;

    /// <summary>The site whose beacon is an invisible cloud (type 2894) has its group.</summary>
    private const int CloudTypeId = 2894;
    private const int CloudGroupId = 227;

    /// <summary>The beacons of the running sites, for the slim fields a scene that is made again needs.</summary>
    private readonly ConcurrentDictionary<long, SiteBeacon> _siteBeacons = new();

    private sealed record SiteBeacon(long DungeonId, long ArchetypeId, long NameId);

    /// <summary>Tells that the beacons of these systems changed: the client keeps the list it made of them until it is told.</summary>
    public Func<IReadOnlyList<int>, CancellationToken, Task>? SiteBeaconsChangedAsync { get; set; }

    /// <summary>The deployable id of a site's beacon.</summary>
    public static long SiteBeaconDeployableId(long instanceId) => SiteBeaconIdBase + instanceId;

    /// <summary>Places the beacon of a running dungeon when it is an incursion's site. True when the beacon is new to this host.</summary>
    private async Task<bool> PlaceSiteBeaconAsync(DungeonPocket pocket, HashSet<long> running, CancellationToken cancellationToken)
    {
        if (IncursionRules.SiteName(pocket.DungeonId) is not { } name || pocket.ArchetypeId is not { } archetype || pocket.EntryObjectTypeId is not { } typeId)
        {
            return false;
        }
        var id = SiteBeaconDeployableId(pocket.InstanceId);
        running.Add(id);
        var type = checked((int)typeId);
        var record = new DeployedRecord(id, SiteBeaconKind, pocket.SolarSystemId, name.Name, type, type == CloudTypeId ? CloudGroupId : BeaconGroupId,
            pocket.Origin, 1, IncursionRules.AggressorFactionId, 0, 0, 0, NeverExpires);
        if (await _deployed!.GetAsync(id, cancellationToken) is null)
        {
            await _deployed.SaveAsync(record, cancellationToken);
        }
        var added = _siteBeacons.TryAdd(id, new SiteBeacon(pocket.DungeonId, archetype, name.NameId));
        await GiveBodyAsync(id, true, () => GiveSiteBeaconAsync(record, cancellationToken));
        return added;
    }

    /// <summary>Gives the simulation a beacon and the fields the client reads its site by. A beacon it has is not placed twice.</summary>
    private async Task<bool> GiveSiteBeaconAsync(DeployedRecord record, CancellationToken cancellationToken)
    {
        if (!_siteBeacons.TryGetValue(record.DeployableId, out var site))
        {
            return false;
        }
        return await _sim.QueueOneWayAsync(new SimDeployed(record.SolarSystemId, record.DeployableId, record.Name, record.TypeId, record.GroupId, record.Position,
                record.Radius, record.OwnerId, record.CorporationId, record.AllianceId, record.ShipId, AgentInSpaceLifetimeMs), cancellationToken)
            && await _sim.TrySetSlimFieldAsync(record.DeployableId, "dungeonID", new SimSlimInt(site.DungeonId), cancellationToken)
            && await _sim.TrySetSlimFieldAsync(record.DeployableId, "dungeonNameID", new SimSlimInt(site.NameId), cancellationToken)
            && await _sim.TrySetSlimFieldAsync(record.DeployableId, "archetypeID", new SimSlimInt(site.ArchetypeId), cancellationToken);
    }
}
