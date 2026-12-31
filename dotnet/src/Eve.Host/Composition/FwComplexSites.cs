using Eve.Content;
using Eve.Dungeons;
using Eve.Data;
using Eve.Events;
using Eve.FactionWarfare;
using Eve.Services.Space.Waves;
using Eve.Services;
using Eve.Services.Space;
using Npgsql;

namespace Eve.Host;

/// <summary>
/// The dungeon sites of the factional warfare complexes on the space runtime. A complex's site is the client's dungeon of its variant, started for the complex; it
/// has no waves (its guards are the complex's own), and its end is the complex's.
/// </summary>
internal sealed class FwComplexSites(
    DungeonWaveDirector sites,
    DungeonCatalog catalog,
    ContentRuntime content,
    SpaceSessions space,
    EventBus events,
    Func<int, IReadOnlyList<ClientSession>> sessionsInSystem,
    Func<ClientSession, CancellationToken, Task<WarpCoordinates?>> positionOf,
    Func<long, CancellationToken, Task<FwComplexPilot>> pilotOfCharacter,
    Func<ClientSession, bool> canCapture,
    Func<ClientSession, long, bool> canCaptureDungeon) : IFwComplexSites
{
    internal static async Task ReconcileOrphanedComplexesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FwStore store, ContentRuntime content, CancellationToken cancellationToken)
    {
        var contentSchema = Sql.QuoteSchema(content.Schema);
        var factionSchema = Sql.QuoteSchema(store.Schema);
        var orphaned = new List<long>();
        await using (var command = new NpgsqlCommand($"""
            SELECT instance.id FROM {contentSchema}.instances AS instance
            WHERE instance.kind = $1 AND instance.state = 'active'
              AND instance.unique_key ~ '^factionwarfare:[0-9]+$'
              AND NOT EXISTS (
                  SELECT 1 FROM {factionSchema}.fw_complexes AS complex
                  WHERE complex.instance_id = instance.id
              )
            ORDER BY instance.id FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(DungeonWaveDirector.Kind);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) orphaned.Add(reader.GetInt64(0));
        }
        foreach (var instanceId in orphaned)
            await content.AbandonAsync(connection, transaction, instanceId, "the complex was removed during upgrade", cancellationToken);
    }

    public async Task<long> StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, FwComplexVariant variant, long complexId,
        CancellationToken cancellationToken)
    {
        // the site sits outside its system's star (the star is at the origin: a site at its centre puts its pilots inside the star's collision)
        var origin = await SiteOriginAsync(connection, transaction, solarSystemId, cancellationToken);
        // Separate the rooms of different complex sizes by more than a dungeon's layout.
        origin[0] -= (int)variant.Size * 10_000_000d;
        var start = await sites.StartForSystemAsync((int)solarSystemId, origin, variant.DungeonId, $"factionwarfare:{complexId}", FwComplexes.Lifetime,
            connection, transaction, cancellationToken);
        return start.InstanceId ?? throw new InvalidOperationException($"complex {complexId} ({variant.Name}, dungeon {variant.DungeonId}): {start.Refusal}");
    }

    /// <summary>The battlefield sites: the gated dungeons of the battlefield archetype that can start (ids in order).</summary>
    public IReadOnlyList<long> BattlefieldTemplates { get; } = catalog.Dungeons
        .Where(dungeon => dungeon.ArchetypeID == FwBattlefields.SiteArchetypeId && dungeon.Waves.Count > 0 && sites.StartRefusalOf(dungeon.DungeonID) is null)
        .Select(dungeon => dungeon.DungeonID).OrderBy(id => id).ToList();

    /// <summary>A battlefield's site: a battlefield-archetype dungeon at the system's site point; its gate is the room's (the pilots enter by it).</summary>
    public async Task<long> StartBattlefieldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, long battlefieldId,
        CancellationToken cancellationToken)
    {
        if (BattlefieldTemplates.Count == 0)
            throw new InvalidOperationException("the owner data has no battlefield site");
        long dungeon = BattlefieldTemplates[(int)(battlefieldId % BattlefieldTemplates.Count)];
        var origin = await OriginAsync(connection, transaction, solarSystemId, cancellationToken);
        var start = await sites.StartForSystemAsync((int)solarSystemId, origin, dungeon, $"factionwarfare:battlefield:{battlefieldId}",
            FwBattlefields.SiteLifetime, connection, transaction, cancellationToken);
        return start.InstanceId ?? throw new InvalidOperationException($"battlefield {battlefieldId} (dungeon {dungeon}): {start.Refusal}");
    }

    /// <summary>How far outside its star's surface a complex site sits, metres (shortcut: the planets are not checked; a site is 1e9 m out of the star).</summary>
    public const double SiteClearanceMeters = 1_000_000_000;

    /// <summary>The site's point: on the system's axis, outside the star's surface (the SDE mapStars radius of the system's star).</summary>
    public static async Task<double[]> SiteOriginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT (doc::jsonb ->> 'radius')::double precision FROM sde.\"mapStars\" WHERE doc::jsonb ->> 'solarSystemID' = $1", connection, transaction);
        command.Parameters.AddWithValue(solarSystemId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var radius = await command.ExecuteScalarAsync(cancellationToken) as double? ?? throw new InvalidOperationException($"system {solarSystemId} has no star in the SDE");
        return [0d, 0d, radius + SiteClearanceMeters];
    }

    public async Task<double[]?> CapturePointPositionAsync(long instanceId, CancellationToken cancellationToken) =>
        (await ReadCaptureSiteAsync(instanceId, cancellationToken))?.Position;

    private async Task<(long DungeonId, double[] Position)?> ReadCaptureSiteAsync(long instanceId, CancellationToken cancellationToken)
    {
        if (await content.GetAsync(instanceId, cancellationToken) is not { State: "active" or "completed" } instance
            || instance.Data<DungeonInstanceData>() is not { } data
            || catalog.GetDungeon(data.DungeonID) is not DungeonFound found)
            return null;

        return (data.DungeonID, CapturePointPosition(data.DungeonID,
            DungeonRoomLayout.Build(found.Dungeon, data.Origin, sites.GateRadii), data.Origin));
    }

    /// <summary>Where the capture point stands: at its place in the room behind the entrance's gate, or in the only room of an open complex.</summary>
    internal static double[] CapturePointPosition(long dungeonId, DungeonLayout layout, double[] origin)
    {
        var entrance = layout.Gates.FirstOrDefault(gate => layout.Room(gate.SourceRoomKey)?.Index == 0);
        var room = entrance is not null ? layout.Room(entrance.DestinationRoomKey)!.Anchor : origin;
        return FwComplexVariants.ByDungeon.TryGetValue(dungeonId, out var variant) ? [.. room.Zip(variant.CapturePoint, (at, offset) => at + offset)] : room;
    }

    /// <summary>How far to its militia's side of the capture point a guard comes, and how far apart the guards of one militia are.</summary>
    private const double GuardSideMeters = 12_000;
    private const double GuardSpacingMeters = 3_000;

    public async Task<long> SpawnGuardAsync(long solarSystemId, long instanceId, FwComplexVariant variant, long factionId, int slot, CancellationToken cancellationToken)
    {
        if (await CapturePointPositionAsync(instanceId, cancellationToken) is not { } point)
            return 0;
        point[0] += variant.Guards[0].FactionId == factionId ? GuardSideMeters : -GuardSideMeters;
        point[2] += slot * GuardSpacingMeters;
        return await space.SpawnMilitiaGuardAsync((int)solarSystemId, point, variant.Guards.Single(kind => kind.FactionId == factionId).ProfileId, factionId,
            FwFactions.MilitiaCorporationOf(factionId), cancellationToken);
    }

    public async Task<IReadOnlySet<long>> LostGuardsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, IReadOnlyList<long> shipIds,
        CancellationToken cancellationToken)
    {
        var gone = shipIds.Where(shipId => !space.IsDungeonNpcTracked((int)solarSystemId, shipId)).ToHashSet();
        if (gone.Count == 0) return gone;
        var pending = await events.PendingEntityIdsAsync(connection, transaction,
            [(SpaceSessions.NpcDeathSubscriber, SpaceSessions.NpcDeathTopic, "kill.shipId"),
             (FwComplexDirector.GuardKillSubscriber, FwComplexDirector.NpcKilledTopic, "shipId")],
            gone.ToArray(), cancellationToken);
        gone.ExceptWith(pending);
        return gone;
    }

    public async Task<bool> GuardAtPointAsync(long solarSystemId, long instanceId, IReadOnlyList<long> shipIds, CancellationToken cancellationToken)
    {
        if (sessionsInSystem((int)solarSystemId).FirstOrDefault() is not { } session || await CapturePointPositionAsync(instanceId, cancellationToken) is not { } point)
            return false;
        return await GuardAtPointAsync(shipIds, point,
            shipId => space.IsDungeonNpcTracked((int)solarSystemId, shipId),
            (shipId, token) => space.PositionOfAsync(session, shipId, token), cancellationToken);
    }

    internal static async Task<bool> GuardAtPointAsync(IReadOnlyList<long> shipIds, double[] point, Func<long, bool> tracked,
        Func<long, CancellationToken, Task<WarpCoordinates?>> position, CancellationToken cancellationToken)
    {
        foreach (var shipId in shipIds)
        {
            if (!tracked(shipId)) return true;
            var where = await position(shipId, cancellationToken);
            if (where is null || WithinRange(where.Value, point, CaptureRadiusMeters)) return true;
        }
        return false;
    }

    public void RemoveGuards(IReadOnlyList<long> shipIds) => space.RemoveDungeonNpcs(shipIds);

    public async Task<IReadOnlySet<long>> EndedSitesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<long> instanceIds, long nowMs, CancellationToken cancellationToken)
    {
        var instances = await content.ReadInstancesAsync(connection, transaction, instanceIds, cancellationToken);
        var live = instances.Where(instance => instance.Kind == DungeonWaveDirector.Kind && instance.State is "active" or "completed"
            && (instance.ExpiresMs is null || instance.ExpiresMs > nowMs)).Select(instance => instance.Id).ToHashSet();
        return instanceIds.Where(id => !live.Contains(id)).ToHashSet();
    }

    public const double CaptureRadiusMeters = 30_000;

    public async Task<ILookup<long,FwComplexPilot>> PilotsInsideAsync(long solarSystemId, IReadOnlyList<long> instances, CancellationToken cancellationToken)
    {
        var sessions = sessionsInSystem((int)solarSystemId);
        var points = new Dictionary<long, double[]>();
        var dungeons = new Dictionary<long, long>();
        if (sessions.Count > 0)
            foreach (var instance in instances)
                if (await ReadCaptureSiteAsync(instance, cancellationToken) is { } site)
                {
                    points.Add(instance, site.Position);
                    dungeons.Add(instance, site.DungeonId);
                }
        return await CapturePresenceAsync(solarSystemId, points, sessions, canCapture, positionOf, pilotOfCharacter,
            cancellationToken, (session, instance) => canCaptureDungeon(session, dungeons[instance]));
    }

    internal static async Task<ILookup<long,FwComplexPilot>> CapturePresenceAsync(long system, IReadOnlyDictionary<long,double[]> points,
        IReadOnlyList<ClientSession> sessions, Func<ClientSession,bool> eligible, Func<ClientSession,CancellationToken,Task<WarpCoordinates?>> position,
        Func<long,CancellationToken,Task<FwComplexPilot>> pilotOf, CancellationToken token,
        Func<ClientSession, long, bool>? allowedInInstance = null)
    {
        var inside = new List<(long Instance,FwComplexPilot Pilot)>();
        if (points.Count > 0)
            foreach (var session in sessions)
            {
                if (!eligible(session) || session.CharacterId is not { } id || await position(session,token) is not { } where || where.SolarSystemId != system)
                    continue;
                FwComplexPilot? pilot = null;
                foreach (var (instance,point) in points)
                    if (WithinRange(where,point,CaptureRadiusMeters) && allowedInInstance?.Invoke(session, instance) != false)
                    {
                        pilot ??= await pilotOf(id,token);
                        inside.Add((instance,pilot));
                    }
            }
        return inside.ToLookup(entry => entry.Instance,entry => entry.Pilot);
    }

    /// <summary>
    /// The origin of a battlefield in a system: the complexes' site point moved <see cref="FwBattlefields.SiteOffsetMeters"/> along the x axis, so the
    /// battlefield's room and its points are apart from the complexes' (a pilot in one site is not counted in the other's presence).
    /// </summary>
    public async Task<double[]> OriginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, CancellationToken cancellationToken)
    {
        var site = await SiteOriginAsync(connection, transaction, solarSystemId, cancellationToken);
        return [site[0] + FwBattlefields.SiteOffsetMeters, site[1], site[2]];
    }

    /// <summary>The pilots of a system within a radius of a point, with their war factions (the pilots with a ship in space and a position).</summary>
    public Task<IReadOnlyList<FwComplexPilot>> PilotsNearAsync(long solarSystemId, double[] at, double radius, CancellationToken cancellationToken) =>
        BattlefieldPresenceAsync(solarSystemId, at, radius, sessionsInSystem((int)solarSystemId),
            session => space.IsInPublicSystem(session, solarSystemId) && canCapture(session), positionOf, pilotOfCharacter, cancellationToken);

    public async Task<IReadOnlyList<(long FactionId, double[] Position)>> BattlefieldNpcsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long solarSystemId, long instanceId, CancellationToken cancellationToken) =>
        await space.DungeonNpcPositionsAsync((int)solarSystemId,
            await sites.NpcShipsOfAsync(connection, transaction, instanceId, cancellationToken), cancellationToken);

    internal static async Task<IReadOnlyList<FwComplexPilot>> BattlefieldPresenceAsync(long solarSystemId, double[] at, double radius,
        IReadOnlyList<ClientSession> sessions, Func<ClientSession, bool> eligible,
        Func<ClientSession, CancellationToken, Task<WarpCoordinates?>> position,
        Func<long, CancellationToken, Task<FwComplexPilot>> pilotOf, CancellationToken cancellationToken)
    {
        var pilots = new List<FwComplexPilot>();
        foreach (var session in sessions)
        {
            if (!eligible(session) || session.CharacterId is not { } characterId ||
                await position(session, cancellationToken) is not { } where || where.SolarSystemId != solarSystemId)
                continue;
            if (!WithinRange(where, at, radius))
                continue;
            pilots.Add(await pilotOf(characterId, cancellationToken));
        }
        return pilots;
    }

    internal static bool WithinRange(WarpCoordinates pilot, double[] point, double radius)
    {
        var (dx, dy, dz) = (pilot.X - point[0], pilot.Y - point[1], pilot.Z - point[2]);
        return dx * dx + dy * dy + dz * dz <= radius * radius;
    }

    public bool PilotsIn(long solarSystemId) => sessionsInSystem((int)solarSystemId).Count > 0;

    public Task EndAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId, CancellationToken cancellationToken) =>
        content.AbandonAsync(connection, transaction, instanceId, "the complex was resolved", cancellationToken);
}
