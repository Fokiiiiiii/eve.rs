namespace Eve.Services.Space.Homefront;

/// <summary>How an operation goes on: the time, the hostiles that come and come back, who has done enough, and when it is won or lost.</summary>
public static class HomefrontRules
{
    public const string MetaliminalMeteoroid = "metaliminal_meteoroid";
    public const string Raid = "raid";

    /// <summary>The role of the ship whose freight a raid is about, and that freight (Contraband Freight).</summary>
    public const string Hauler = "hauler";
    public const int FreightTypeId = 77474;

    /// <summary>A raid is complete when this many pieces of freight are in the container.</summary>
    public const int RequiredFreight = 4;

    /// <summary>A hauler leaves after this, and the next one comes this long after one was destroyed or left (the reference's).</summary>
    public const long HaulerStayMs = 90_000;
    public const long HaulerReturnMs = 75_000;

    /// <summary>The families whose objective is complete here. An operation of another family is never put into space.</summary>
    public static readonly IReadOnlySet<string> Playable = new HashSet<string>(StringComparer.Ordinal) { MetaliminalMeteoroid, Raid };

    /// <summary>The operation's time goes on by this at most between two looks at it, so the time the host was down does not count.</summary>
    public const long MaximumStepMs = 10_000;

    /// <summary>An operation nobody is in fails after this.</summary>
    public const long AbandonMs = 60_000;

    /// <summary>A hostile that was destroyed is replaced after this.</summary>
    public const long RespawnMs = 30_000;

    public const string Abandoned = "abandoned";
    public const string Deadline = "deadline";
    public const string Done = "done";

    public static void Start(HomefrontState state, HomefrontOperation operation, long now, long seed)
    {
        state.StartedMs = state.LastTickMs = now;
        state.Ships = [.. operation.Roles.SelectMany(role => Enumerable.Range(0, role.Count).Select(_ => new HomefrontShip { Role = role.Role }))];
        if (operation.Rocks.Count > 0)
        {
            state.Rock = (int)(Math.Abs(seed) % operation.Rocks.Count);
            state.RockUnits = operation.Rocks[state.Rock].Quantity;
        }
    }

    /// <summary>Moves the operation's time on.</summary>
    public static void Advance(HomefrontState state, long now, bool occupied)
    {
        state.ElapsedMs += Math.Clamp(now - state.LastTickMs, 0, MaximumStepMs);
        state.LastTickMs = now;
        state.EmptySinceMs = occupied ? null : state.EmptySinceMs ?? state.ElapsedMs;
    }

    /// <summary>What came of the operation: <see cref="Done"/>, the reason it failed, or null while it runs.</summary>
    public static string? OutcomeOf(HomefrontState state, HomefrontOperation operation)
    {
        if (operation.Family == MetaliminalMeteoroid && state.RockUnits <= 0)
            return Done;
        if (operation.Family == Raid && state.Delivered >= RequiredFreight)
            return Done;
        if (state.EmptySinceMs is { } since && state.ElapsedMs - since >= AbandonMs)
            return Abandoned;
        return state.ElapsedMs >= operation.DurationMs ? Deadline : null;
    }

    /// <summary>A hostile is destroyed: what each pilot did to it counts, and another one comes. False when the ship is not one of the operation.</summary>
    public static bool Destroyed(HomefrontState state, HomefrontOperation operation, long shipId, IEnumerable<(long CharacterId, double Damage)> attackers)
    {
        if (state.Ships.FirstOrDefault(ship => ship.ShipId == shipId) is not { } place)
            return false;
        Leave(state, place);
        foreach (var (characterId, damage) in attackers)
        {
            var work = WorkOf(state, characterId);
            work.Damage += damage;
            Qualify(state, work, work.Damage >= operation.Contribution);
        }
        return true;
    }

    private static void Leave(HomefrontState state, HomefrontShip place) =>
        (place.ShipId, place.DueMs) = (0, state.ElapsedMs + (place.Role == Hauler ? HaulerReturnMs : RespawnMs));

    /// <summary>The ship that came to a place. A hauler stays for a time only.</summary>
    public static void Arrived(HomefrontState state, HomefrontShip place, long shipId) =>
        (place.ShipId, place.LeavesMs) = (shipId, place.Role == Hauler ? state.ElapsedMs + HaulerStayMs : null);

    /// <summary>The haulers whose time is up leave. One that is not in space any more is destroyed, and its kill is on its way.</summary>
    public static IReadOnlyList<long> Depart(HomefrontState state, Func<long, bool> isInSpace)
    {
        var gone = new List<long>();
        foreach (var place in state.Ships.Where(ship => ship.ShipId != 0 && ship.LeavesMs <= state.ElapsedMs && isInSpace(ship.ShipId)))
        {
            gone.Add(place.ShipId);
            Leave(state, place);
        }
        return gone;
    }

    /// <summary>A pilot put freight into the container. One piece is enough to be paid.</summary>
    public static void Delivered(HomefrontState state, long characterId, long quantity)
    {
        state.Delivered += quantity;
        Qualify(state, WorkOf(state, characterId), true);
    }

    /// <summary>A pilot mined the rock. Any amount is enough to be paid.</summary>
    public static void Mined(HomefrontState state, long characterId, long remaining)
    {
        state.RockUnits = Math.Min(state.RockUnits, remaining);
        Qualify(state, WorkOf(state, characterId), true);
    }

    /// <summary>The pilots that are paid: those who did enough and are in the room, the first to do so first, no more than the operation takes.</summary>
    public static IReadOnlyList<long> Recipients(HomefrontState state, HomefrontOperation operation, IEnumerable<long> present) =>
        [.. present.Distinct().Where(pilot => state.Work.GetValueOrDefault(pilot)?.QualifiedAtMs is not null)
            .OrderBy(pilot => state.Work[pilot].QualifiedAtMs).ThenBy(pilot => pilot).Take(operation.MaxPilots)];

    private static HomefrontWork WorkOf(HomefrontState state, long characterId)
    {
        if (!state.Work.TryGetValue(characterId, out var work))
            state.Work[characterId] = work = new HomefrontWork();
        return work;
    }

    private static void Qualify(HomefrontState state, HomefrontWork work, bool enough)
    {
        if (enough)
            work.QualifiedAtMs ??= state.ElapsedMs;
    }
}
