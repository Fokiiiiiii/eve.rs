using Eve.Wallet;
using Npgsql;

namespace Eve.FactionWarfare;

public enum ComplexSize : short
{
    Scout = 1,
    Small = 2,
    Medium = 3,
    Large = 4,
    Moderate = 5,
    Open = 6,
}

/// <summary>An open complex of an occupied system: its progress is signed (positive: the attacking side, negative: the defending side), in milliseconds.</summary>
public sealed record FwComplex(long ComplexId, long SolarSystemId, ComplexSize Size, long ProgressMs, long ProgressUpdatedMs, long SpawnedMs, long InstanceId,
    long DungeonId, long CaptureFactionId = 0);

/// <summary>
/// A guard's place in a complex: the militia it fights for, the ship in it (0: none), how often it was destroyed, and when the next one comes after a death.
/// </summary>
public sealed record FwGuard(long ComplexId, long FactionId, int Slot, long ShipId, int Deaths, long BackMs);

/// <summary>
/// The dungeon site of a complex (the NPC defenders and the room the pilots are in). Implemented by the host on the space runtime: the site is a dungeon
/// instance started for the complex, its pilots are the pilots whose current dungeon is that instance.
/// </summary>
public interface IFwComplexSites
{
    /// <summary>Starts the complex's site in the system (in the caller's transaction) and returns its instance id.</summary>
    Task<long> StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, FwComplexVariant variant, long complexId, CancellationToken cancellationToken);

    /// <summary>Makes a guard of a militia beside the site's capture point and returns its ship, or 0 when the system has no scene now.</summary>
    Task<long> SpawnGuardAsync(long solarSystemId, long instanceId, FwComplexVariant variant, long factionId, int slot, CancellationToken cancellationToken);

    /// <summary>The guards that are out of space with no kill of theirs still to be counted (their scene was closed): they come again.</summary>
    Task<IReadOnlySet<long>> LostGuardsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, IReadOnlyList<long> shipIds,
        CancellationToken cancellationToken);

    /// <summary>Whether one of the guards is within the capture range of the site's capture point.</summary>
    Task<bool> GuardAtPointAsync(long solarSystemId, long instanceId, IReadOnlyList<long> shipIds, CancellationToken cancellationToken);

    /// <summary>Takes guards out of space (no kill is counted for them).</summary>
    void RemoveGuards(IReadOnlyList<long> shipIds);

    Task<IReadOnlySet<long>> EndedSitesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<long> instanceIds,
        long nowMs, CancellationToken cancellationToken);

    /// <summary>Whether a pilot is in the system now: a complex's site starts with its first pilot (its waves spawn into that pilot's scene).</summary>
    bool PilotsIn(long solarSystemId);

    /// <summary>The pilots at each capture point, using one position per pilot for this system and tick.</summary>
    Task<ILookup<long,FwComplexPilot>> PilotsInsideAsync(long solarSystemId, IReadOnlyList<long> instances, CancellationToken cancellationToken);

    /// <summary>Ends the complex's site (its pilots are taken out and its NPCs removed).</summary>
    Task EndAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId, CancellationToken cancellationToken);

    /// <summary>Starts a battlefield's site (its gated room, archetype <see cref="FwBattlefields.SiteArchetypeId"/>) in the system and returns its instance id.</summary>
    Task<long> StartBattlefieldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, long battlefieldId, CancellationToken cancellationToken);

    /// <summary>The point a battlefield of a system is laid out from (outside the system's star, as the complex sites are).</summary>
    Task<double[]> OriginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, CancellationToken cancellationToken);

    /// <summary>The pilots of a system within a radius of a point, with their war factions (0 for none).</summary>
    Task<IReadOnlyList<FwComplexPilot>> PilotsNearAsync(long solarSystemId, double[] at, double radius, CancellationToken cancellationToken);

    Task<IReadOnlyList<(long FactionId, double[] Position)>> BattlefieldNpcsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long solarSystemId, long instanceId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(long, double[])>>([]);
}

/// <summary>A pilot inside a complex: its character, war faction (0 for none), and corporation (0 when unknown).</summary>
public sealed record FwComplexPilot(long CharacterId, long WarFactionId, long CorporationId = 0);

/// <summary>
/// What one tick resolved: a complex captured by the attackers (its victory points added) or by the defenders (subtracted). The winning side's pilots inside
/// it at the end split the complex's victory points evenly (<see cref="PilotShare"/> each, rounded down), and are credited in the tick's transaction.
/// </summary>
public sealed record FwComplexResolution(long ComplexId, long SolarSystemId, ComplexSize Size, long OccupierId, long AttackerId, bool AttackersWon,
    long VictoryPoints, long AttackerPoints, IReadOnlyList<long> WinnerIds, long PilotShare, long PreviousAttackerPoints = 0,
    long LoyaltyEach = 0, long DungeonId = 0);

/// <summary>A committed tick of the complex's capture display, including its eligible audience.</summary>
public sealed record FwComplexCaptureState(long ComplexId, long InstanceId, long SolarSystemId, ComplexSize Size, long OccupierId, long AttackerId,
    long ActiveFactionId, long ProgressMs, int CaptureSeconds, long UpdatedMs, IReadOnlyList<long> PilotIds, bool Closed, bool OccupationChanged = false);

public static class FwComplexes
{
    public static readonly IReadOnlyList<ComplexSize> Sizes = Enum.GetValues<ComplexSize>();

    /// <summary>How often the complexes are ticked. shortcut: the wiki gives no tick; the capture timers are advanced by at most one tick per run.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);

    /// <summary>How long a complex's dungeon site lasts. shortcut: the wiki gives no site lifetime; a site that is not completed by then is never resolved.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// The capture timer after one tick: it advances for the side that is alone in the complex (attackers up, defenders down) and pauses when both or neither are present.
    /// </summary>
    public static long Advance(long progressMs, bool attackersPresent, bool defendersPresent, long elapsedMs, long tickMs)
    {
        if (attackersPresent == defendersPresent)
            return progressMs;
        long step = Math.Clamp(elapsedMs, 0, tickMs);
        return attackersPresent ? progressMs + step : progressMs - step;
    }

    /// <summary>The side that captured the complex (true: the attackers), or null while the timer runs.</summary>
    public static bool? Resolved(long progressMs, int captureSeconds)
    {
        long capture = captureSeconds * 1000L;
        if (progressMs >= capture)
            return true;
        return progressMs <= -capture ? false : null;
    }
}

/// <summary>
/// One tick of the complexes in one transaction. Each occupied system has one complex of each size (<see cref="FwComplexVariants.Choose"/>), opened again some
/// time after the last one ended. A complex whose site runs has the guards of both militias at its capture point; its timer runs for the militia that is alone
/// there with no guard of the other one. A resolved complex moves victory points, pays its winners and ends its site.
/// </summary>
public static class FwComplexTicker
{
    public static async Task<IReadOnlyList<FwComplexResolution>> TickAsync(FwStore store, IFwComplexSites sites, NpgsqlConnection connection, NpgsqlTransaction transaction,
        long nowMs, CancellationToken cancellationToken, Func<FwComplexCaptureState, CancellationToken, Task>? publishCapture = null,
        Func<CancellationToken, ValueTask<IReadOnlyDictionary<long, IReadOnlyCollection<long>>>>? readNeighbors = null,
        IFwRewards? rewards = null, ICollection<LoyaltyPointChange>? loyaltyChanges = null, long captureEpochMs = 0)
    {
        await store.LockOccupationSitesAsync(connection, transaction, cancellationToken);
        var systems = await store.SystemsAsync(connection, transaction, cancellationToken);
        var open = (await store.OpenComplexesAsync(connection, transaction, cancellationToken)).ToList();
        IReadOnlyDictionary<long, IReadOnlyCollection<long>>? neighbors = null;
        IReadOnlyDictionary<long, string>? states = null;
        async ValueTask<string?> StateOfAsync(long solarSystemId)
        {
            if (states is null)
            {
                neighbors = readNeighbors is null ? null : await readNeighbors(cancellationToken);
                states = neighbors is null ? new Dictionary<long, string>() : systems.GroupBy(system => system.WarzoneId)
                    .SelectMany(warzone => FwWarzones.AdjacencyStates(warzone.Key, warzone.ToDictionary(system => system.SolarSystemId, system => system.OccupierId), neighbors))
                    .ToDictionary();
            }
            return states.GetValueOrDefault(solarSystemId);
        }
        var guards = await store.GuardsAsync(connection, transaction, cancellationToken);
        var ended = await sites.EndedSitesAsync(connection, transaction,
            open.Where(complex => complex.InstanceId > 0).Select(complex => complex.InstanceId).ToArray(), nowMs, cancellationToken);
        foreach (var complex in open.Where(complex => ended.Contains(complex.InstanceId)))
        {
            sites.RemoveGuards(ShipsOf(guards[complex.ComplexId]));
            await store.CloseComplexAsync(connection, transaction, complex.ComplexId, nowMs, cancellationToken);
            if (publishCapture is not null)
                await publishCapture(new FwComplexCaptureState(complex.ComplexId, complex.InstanceId, complex.SolarSystemId,
                    complex.Size, 0, 0, 0, 0, FwComplexVariants.ByDungeon[complex.DungeonId].CaptureSeconds, nowMs, [], true), cancellationToken);
        }
        open.RemoveAll(complex => ended.Contains(complex.InstanceId));
        var lastClosed = await store.LastClosedBySystemAsync(connection, transaction, cancellationToken);
        foreach (var system in systems)
        {
            foreach (var size in FwComplexes.Sizes)
            {
                if (open.Any(complex => complex.SolarSystemId == system.SolarSystemId && complex.Size == size))
                    continue;
                string? state = await StateOfAsync(system.SolarSystemId);
                if (lastClosed.TryGetValue((system.SolarSystemId, size), out var closed) && FwComplexVariants.ByDungeon.TryGetValue(closed.DungeonId, out var last)
                    && nowMs < closed.ClosedMs + last.ReplacementMs(state))
                    continue;
                var next = FwComplexVariants.Choose(size, system.OccupierId, state, system.SolarSystemId + nowMs / (long)FwComplexes.Tick.TotalMilliseconds);
                long id = await store.InsertComplexAsync(connection, transaction, system.SolarSystemId, next, nowMs, cancellationToken);
                open.Add(new FwComplex(id, system.SolarSystemId, size, 0, nowMs, nowMs, 0, next.DungeonId));
            }
        }
        // a complex without its site starts it when a pilot is in its system (a site with no pilot has no scene for its NPCs: its wave would fail)
        for (int index = 0; index < open.Count; index++)
        {
            var complex = open[index];
            if (complex.InstanceId > 0 || !sites.PilotsIn(complex.SolarSystemId))
                continue;
            long instance = await sites.StartAsync(connection, transaction, complex.SolarSystemId, FwComplexVariants.ByDungeon[complex.DungeonId], complex.ComplexId, cancellationToken);
            await store.SetComplexInstanceAsync(connection, transaction, complex.ComplexId, instance, cancellationToken);
            open[index] = complex with { InstanceId = instance };
        }
        var results = new List<FwComplexResolution>();
        IReadOnlyDictionary<long, IReadOnlyDictionary<long, int>>? terrain = null;
        int day = FwRules.DayOf(nowMs);
        var presence = new Dictionary<long,ILookup<long,FwComplexPilot>>();
        foreach (var group in open.Where(complex => complex.InstanceId > 0).GroupBy(complex => complex.SolarSystemId))
            presence[group.Key] = await sites.PilotsInsideAsync(group.Key, group.Select(complex => complex.InstanceId).ToArray(), cancellationToken);
        foreach (var complex in open.OrderBy(complex => complex.SolarSystemId).ThenBy(complex => complex.Size))
        {
            if (complex.InstanceId <= 0)
                continue;
            var system = systems.Single(s => s.SolarSystemId == complex.SolarSystemId);
            var variant = FwComplexVariants.ByDungeon[complex.DungeonId];
            var standing = await StandGuardsAsync(store, sites, connection, transaction, complex, variant, guards[complex.ComplexId].ToList(), nowMs, cancellationToken);
            long elapsed = nowMs - complex.ProgressUpdatedMs;
            long progress = complex.ProgressMs;
            long attackerFaction = FwFactions.OccupationEnemyOf(system.OccupierId);
            var inside = presence[complex.SolarSystemId][complex.InstanceId]
                .Where(pilot => pilot.WarFactionId == attackerFaction || pilot.WarFactionId == system.OccupierId)
                .DistinctBy(pilot => pilot.CharacterId).ToArray();
            bool attackers = inside.Any(pilot => pilot.WarFactionId == attackerFaction);
            bool defenders = inside.Any(pilot => pilot.WarFactionId == system.OccupierId);
            long activeFaction = 0;
            long alone = attackers == defenders ? 0 : attackers ? attackerFaction : system.OccupierId;
            var against = ShipsOf(standing.Where(guard => guard.FactionId != alone));
            if (alone != 0 && (against.Count == 0 || !await sites.GuardAtPointAsync(complex.SolarSystemId, complex.InstanceId, against, cancellationToken)))
            {
                activeFaction = alone;
                // The first observation after arrival, opposition or downtime starts the timer.
                var tickMs = (long)FwComplexes.Tick.TotalMilliseconds;
                if (complex.CaptureFactionId == activeFaction && complex.ProgressUpdatedMs >= captureEpochMs &&
                    elapsed > 0 && elapsed <= 2 * tickMs)
                    progress = FwComplexes.Advance(progress, attackers, defenders, elapsed, tickMs);
            }
            var won = FwComplexes.Resolved(progress, variant.CaptureSeconds);
            if (publishCapture is not null && (won is not null || inside.Length > 0 || sites.PilotsIn(complex.SolarSystemId)))
            {
                long limit = variant.CaptureSeconds * 1000L;
                var state = new FwComplexCaptureState(complex.ComplexId, complex.InstanceId, complex.SolarSystemId, complex.Size, system.OccupierId, attackerFaction,
                    activeFaction, Math.Clamp(progress, -limit, limit), variant.CaptureSeconds, nowMs, inside.Select(pilot => pilot.CharacterId).ToArray(), won is not null,
                    system.OccupiedSinceMs == complex.ProgressUpdatedMs);
                await publishCapture(state, cancellationToken);
            }
            if (won is null)
            {
                await store.SetComplexProgressAsync(connection, transaction, complex.ComplexId, progress, nowMs, cancellationToken, activeFaction);
                continue;
            }
            var beforeSystem = await store.SystemAsync(connection, transaction, system.SolarSystemId, forUpdate: true, cancellationToken);
            long previousAttackerPoints = beforeSystem?.AttackerPoints ?? system.AttackerPoints;
            long winningFaction = won.Value ? attackerFaction : system.OccupierId;
            string? warzoneState = await StateOfAsync(system.SolarSystemId);
            if (terrain is null && neighbors is not null)
                terrain = FwWarzones.TerrainScores(systems, neighbors);
            var floors = terrain?.GetValueOrDefault(system.SolarSystemId);
            long losingFaction = won.Value ? system.OccupierId : attackerFaction;
            long victoryPoints = FwWarzones.ApplyTerrainAdvantage(variant.VictoryPoints,
                floors?.GetValueOrDefault(winningFaction) ?? 0, floors?.GetValueOrDefault(losingFaction) ?? 0);
            long points = await store.AddAttackerPointsSignedAsync(connection, transaction, system.SolarSystemId,
                won.Value ? victoryPoints : -victoryPoints, nowMs, cancellationToken);
            var winningPilots = inside.Where(pilot => pilot.WarFactionId == winningFaction).DistinctBy(pilot => pilot.CharacterId).ToList();
            var winners = winningPilots.Select(pilot => pilot.CharacterId).ToList();
            long share = winners.Count == 0 ? 0 : victoryPoints / winners.Count;
            if (share > 0)
            {
                await store.AddFactionDailyAsync(connection, transaction, winningFaction, day, 0, share * winners.Count, cancellationToken);
                foreach (var pilot in winningPilots)
                {
                    await store.AddPilotDailyAsync(connection, transaction, pilot.CharacterId, day, 0, share, cancellationToken);
                    if (pilot.CorporationId > 0)
                        await store.AddCorporationDailyAsync(connection, transaction, pilot.CorporationId, day, 0, share, cancellationToken);
                }
            }
            long loyaltyEach = rewards is null ? 0 : variant.LoyaltyEach(won.Value, previousAttackerPoints, warzoneState, winners.Count);
            if (loyaltyEach > 0)
            {
                foreach (long characterId in winners)
                {
                    var credit = await rewards!.CreditLpAsync(connection, transaction, characterId, FwFactions.MilitiaCorporationOf(winningFaction), loyaltyEach,
                        "factionwarfare_complex", $"factionwarfare:complex:{complex.ComplexId}:{characterId}", cancellationToken);
                    foreach (var change in credit.Changes)
                        loyaltyChanges?.Add(change);
                }
            }
            await store.CloseComplexAsync(connection, transaction, complex.ComplexId, nowMs, cancellationToken);
            sites.RemoveGuards(ShipsOf(standing));
            await sites.EndAsync(connection, transaction, complex.InstanceId, cancellationToken);
            results.Add(new FwComplexResolution(complex.ComplexId, system.SolarSystemId, complex.Size, system.OccupierId, attackerFaction, won.Value,
                victoryPoints, points, winners, share, previousAttackerPoints, loyaltyEach, complex.DungeonId));
        }
        return results;
    }

    private static List<long> ShipsOf(IEnumerable<FwGuard> guards) => [.. guards.Where(guard => guard.ShipId != 0).Select(guard => guard.ShipId)];

    /// <summary>Fills the guards' places that are empty and due, and returns the guards of the complex as they stand then.</summary>
    private static async Task<List<FwGuard>> StandGuardsAsync(FwStore store, IFwComplexSites sites, NpgsqlConnection connection, NpgsqlTransaction transaction,
        FwComplex complex, FwComplexVariant variant, List<FwGuard> guards, long nowMs, CancellationToken cancellationToken)
    {
        if (!sites.PilotsIn(complex.SolarSystemId))
            return guards;
        var ships = ShipsOf(guards);
        var lost = ships.Count == 0 ? new HashSet<long>() : await sites.LostGuardsAsync(connection, transaction, complex.SolarSystemId, ships, cancellationToken);
        var standing = new List<FwGuard>();
        foreach (var kind in variant.Guards)
        {
            for (int slot = 0; slot < variant.GuardCount; slot++)
            {
                var guard = guards.FirstOrDefault(row => row.FactionId == kind.FactionId && row.Slot == slot)
                    ?? new FwGuard(complex.ComplexId, kind.FactionId, slot, 0, 0, 0);
                if (guard.ShipId == 0 ? guard.Deaths < variant.GuardDeaths && guard.BackMs <= nowMs : lost.Contains(guard.ShipId))
                {
                    guard = guard with { ShipId = await sites.SpawnGuardAsync(complex.SolarSystemId, complex.InstanceId, variant, kind.FactionId, slot, cancellationToken) };
                    await store.SetGuardShipAsync(connection, transaction, guard, cancellationToken);
                }
                standing.Add(guard);
            }
        }
        return standing;
    }
}
