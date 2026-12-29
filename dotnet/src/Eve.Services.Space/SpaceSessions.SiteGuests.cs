using System.Collections.Concurrent;
using Eve.Npc;

namespace Eve.Services.Space;

/// <summary>The ships that come to a cosmic site besides its waves (<see cref="Sites.SiteEscalations"/>): what brings them, and how they are made.</summary>
public sealed partial class SpaceSessions
{
    private readonly ConcurrentDictionary<long, Func<Task>> _firstAttacks = new();

    /// <summary>The systems where a pilot flies a ship of one of the groups.</summary>
    internal IReadOnlyList<int> SystemsWithShipsOf(IReadOnlySet<int> groups) => [.. PilotsOf(groups).Select(pilot => pilot.SolarSystemId).Distinct()];

    internal long[] SystemsWithSitePilots() => [.. _pilots.Values.Select(pilot => (long)pilot.SolarSystemId).Distinct()];

    internal bool TracksSiteRelay(long shipId) => _npcShips.ContainsKey(shipId) || _pendingNpcKills.ContainsKey(shipId);

    internal async Task<bool> NearGhostSiteAsync(Sites.SiteRecord site, CancellationToken token)
    {
        foreach (var pilot in _pilots.Values.Where(p => p.SolarSystemId == site.SolarSystemId))
        {
            if (await PositionOfAsync(pilot.Session, pilot.ShipId, token) is { } at && at.SolarSystemId == site.SolarSystemId
                && Math.Pow(at.X - site.Position[0], 2) + Math.Pow(at.Y - site.Position[1], 2)
                    + Math.Pow(at.Z - site.Position[2], 2) <= 100_000d * 100_000d)
                return true;
        }
        return false;
    }

    private IEnumerable<Pilot> PilotsOf(IReadOnlySet<int> groups) => _pilots.Values.Where(pilot => _statics.Type(pilot.TypeId) is { } type && groups.Contains(type.GroupId));

    /// <summary>Whether a pilot of a system flies a ship of one of the groups within a distance of a place.</summary>
    internal async Task<bool> IsShipOfNearAsync(int solarSystemId, IReadOnlySet<int> groups, double[] place, double meters, CancellationToken cancellationToken)
    {
        foreach (var pilot in PilotsOf(groups).Where(pilot => pilot.SolarSystemId == solarSystemId).ToArray())
        {
            try
            {
                if (await PositionOfAsync(pilot.Session, pilot.ShipId, cancellationToken) is { } at && at.SolarSystemId == solarSystemId
                    && Math.Sqrt(Math.Pow(at.X - place[0], 2) + Math.Pow(at.Y - place[1], 2) + Math.Pow(at.Z - place[2], 2)) <= meters)
                {
                    return true;
                }
            }
            catch (MachoWrappedException error)
            {
                // a ship that is leaving has no place to tell; the others are still asked
                _log?.Invoke($"the place of ship {pilot.ShipId} is not known: {error.Message}");
            }
        }
        return false;
    }

    /// <summary>The tree of a militia's guard (the simulation's <c>MILITIA_GUARD</c>): it fights the other militia, its guards included, and pilots of none.</summary>
    public const string MilitiaGuardBehavior = "militia guard";

    /// <summary>Makes one guard of a militia about a kilometre from a point of the system, and returns its ship (0 when it could not be made).</summary>
    public async Task<long> SpawnMilitiaGuardAsync(
        int solarSystemId, double[] position, string profileId, long factionId, long corporationId, CancellationToken cancellationToken)
    {
        if (Npcs?.Authority.Profile(profileId) is not { } profile)
        {
            _log?.Invoke($"the guard profile '{profileId}' is not in the NPC authority");
            return 0;
        }
        await EnsureNpcTypesAsync([profile.ShipTypeId], cancellationToken);
        var ships = new List<long>();
        try
        {
            await SpawnGroupAsync([profile with { FactionId = (int)factionId, CorporationId = corporationId }], new SpawnAnchor(solarSystemId, 0, position, 1_000, 0),
                cancellationToken, shipIds: ships, behavior: MilitiaGuardBehavior);
        }
        catch (MachoWrappedException error)
        {
            _log?.Invoke($"a guard could not be made in system {solarSystemId}: {error.Message}");
        }
        return ships.FirstOrDefault();
    }

    internal Task<IReadOnlyList<long>> ReserveSiteGuestIdsAsync(int count, CancellationToken token) =>
        _bounties is { } store ? store.ReserveNpcShipIdsAsync(count, token)
            : throw new InvalidOperationException("Persistent site guests require the NPC identity store.");

    /// <summary>NPCs of one profile at a site's place that do not count for the site's waves; returns their ids.</summary>
    internal async Task<IReadOnlyList<long>> SpawnSiteGuestsAsync(
        int solarSystemId, double[] position, string profileId, int count, bool stationary, CancellationToken cancellationToken,
        Func<Task>? onFirstAttack = null, IReadOnlyList<long>? reservedShipIds = null, long guestSiteId = 0)
    {
        if (Npcs?.Authority.Profile(profileId) is not { } profile)
        {
            _log?.Invoke($"the site profile '{profileId}' is not in the NPC authority");
            return [];
        }
        await EnsureNpcTypesAsync([profile.ShipTypeId], cancellationToken);
        if (!NpcHull.HasHitPoints(_statics.Type(profile.ShipTypeId)))
        {
            _log?.Invoke($"the site profile '{profileId}' has no damageable hull");
            return [];
        }
        var ships = new List<long>();
        await SpawnGroupAsync([.. Enumerable.Repeat(profile, count)], new SpawnAnchor(solarSystemId, 0, position, profile.SpawnDistanceMeters, SiteNpcSpreadMeters),
            cancellationToken, shipIds: ships, stationary: stationary, reservedShipIds: reservedShipIds,
            onFirstAttack: onFirstAttack, guestSiteId: guestSiteId);
        return ships;
    }

    private void NoteAttackOn(long shipId)
    {
        if (_firstAttacks.TryRemove(shipId, out var action))
            Background(action);
    }
}
