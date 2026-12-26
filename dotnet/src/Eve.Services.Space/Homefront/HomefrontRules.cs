namespace Eve.Services.Space.Homefront;

/// <summary>How an operation goes on: the time, the hostiles that come and come back, who has done enough, and when it is won or lost.</summary>
public static class HomefrontRules
{
    public const string MetaliminalMeteoroid = "metaliminal_meteoroid";
    public const string Raid = "raid";
    public const string EmergencyAid = "emergency_aid";
    public const string SuspiciousSignal = "suspicious_signal";
    public const string DreadAssault = "dread_assault";
    public const string Lost = "protected_asset_destroyed";
    public const int CapacitorNeed = 30_000;
    public const long HackMs = 90_000;
    public const long SiegeMs = 90_000;
    private const long ShotMs = 10_000;
    private const int ShotsPerSiege = (int)(SiegeMs / ShotMs);
    public const int TotalShots = 3 * ShotsPerSiege;

    /// <summary>The role of the ship whose freight a raid is about, and that freight (Contraband Freight).</summary>
    public const string Hauler = "hauler";
    public const int FreightTypeId = 77474;

    /// <summary>A raid is complete when this many pieces of freight are in the container.</summary>
    public const int RequiredFreight = 4;

    /// <summary>A hauler leaves after this, and the next one comes this long after one was destroyed or left (the reference's).</summary>
    public const long HaulerStayMs = 90_000;
    public const long HaulerReturnMs = 75_000;

    /// <summary>The families whose objective is complete here. An operation of another family is never put into space.</summary>
    public static readonly IReadOnlySet<string> Playable = new HashSet<string>(StringComparer.Ordinal) { MetaliminalMeteoroid, Raid, EmergencyAid, SuspiciousSignal, DreadAssault };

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
        if (operation.Family == SuspiciousSignal)
            state.Nodes = [.. operation.HackTargets.Select(_ => new HomefrontNode())];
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

    public static void Progress(HomefrontState state, HomefrontOperation operation, double drain = 0)
    {
        if (state.SiegeUntilMs is null)
            state.Charge = Math.Max(0, state.Charge - drain);
        if (operation.AttackerWaves is { } waves)
        {
            while (state.AttackerWaves < waves.AtMs.Count && state.ElapsedMs >= waves.AtMs[state.AttackerWaves])
            {
                state.AttackerWaves++;
                for (var i = 0; i < waves.Add; i++)
                    state.Ships.Add(new HomefrontShip { Role = "objectiveAttacker" });
            }
        }
        if (state.SiegeUntilMs is not { } end)
            return;
        var elapsed = Math.Min(SiegeMs, Math.Min(operation.DurationMs, state.ElapsedMs) - (end - SiegeMs));
        state.Shots = state.Shots / ShotsPerSiege * ShotsPerSiege + (int)(elapsed / ShotMs);
        if (elapsed == SiegeMs)
        {
            state.Charge = 0;
            state.SiegeUntilMs = null;
        }
    }

    public static bool Vulnerable(HomefrontState state) =>
        state.Nodes.Count > 0 && state.Nodes.All(node => node.UntilMs > state.ElapsedMs);

    public static bool Hack(HomefrontState state, HomefrontNode node, long pilot)
    {
        if (pilot <= 0 || node.UntilMs > state.ElapsedMs || state.TargetDestroyed)
            return false;
        node.UntilMs = state.ElapsedMs + HackMs;
        Qualify(state, WorkOf(state, pilot), true);
        return true;
    }

    public static bool Changed(HomefrontState state, HomefrontOperation operation, HomefrontChange change)
    {
        if (state.TargetDestroyed || change.ItemId <= 0 || !double.IsFinite(change.Amount))
            return false;
        if (change.ItemId == state.DreadId && change.CharacterId > 0)
        {
            Transfer(state, change.CharacterId, change.Amount);
            return true;
        }
        if (change.ItemId != state.TargetId)
            return false;
        if (change.Health is null)
        {
            if (operation.Family != SuspiciousSignal || change.CharacterId <= 0 || change.Amount <= 0)
                return false;
            var work = WorkOf(state, change.CharacterId);
            work.TargetDamage += change.Amount;
            Qualify(state, work, work.TargetDamage + work.Damage >= operation.Contribution);
            return true;
        }
        if (change.At >= state.HealthAt)
            (state.Health, state.HealthAt) = (change.Health, change.At);
        if (operation.Family == EmergencyAid && change.CharacterId > 0 && change.Amount > 0)
            Repaired(state, operation, change.CharacterId, change.Amount);
        return true;
    }

    public static void Repaired(HomefrontState state, HomefrontOperation operation, long pilot, double amount)
    {
        var work = WorkOf(state, pilot);
        work.Repair += amount;
        Qualify(state, work, work.Repair >= operation.Contribution);
    }

    public static void Transfer(HomefrontState state, long pilot, double amount)
    {
        if (pilot <= 0 || state.SiegeUntilMs is not null || state.Shots >= TotalShots || !double.IsFinite(amount) || amount <= 0)
            return;
        state.Charge = Math.Min(CapacitorNeed, state.Charge + amount);
        Qualify(state, WorkOf(state, pilot), true);
        if (state.Charge == CapacitorNeed)
            state.SiegeUntilMs = state.ElapsedMs + SiegeMs;
    }

    /// <summary>What came of the operation: <see cref="Done"/>, the reason it failed, or null while it runs.</summary>
    public static string? OutcomeOf(HomefrontState state, HomefrontOperation operation)
    {
        if (state.TargetDestroyed)
            return operation.Family == EmergencyAid ? Lost : Done;
        if (operation.Family == MetaliminalMeteoroid && state.RockUnits <= 0)
            return Done;
        if (operation.Family == Raid && state.Delivered >= RequiredFreight)
            return Done;
        if (state.EmptySinceMs is { } since && state.ElapsedMs - since >= AbandonMs)
            return Abandoned;
        if (state.ElapsedMs < operation.DurationMs || (operation.Family == DreadAssault && state.Shots >= TotalShots))
            return null;
        return operation.Family == EmergencyAid && state.TargetId > 0 ? Done : Deadline;
    }

    /// <summary>A hostile is destroyed: what each pilot did to it counts, and another one comes. False when the ship is not one of the operation.</summary>
    public static bool Destroyed(HomefrontState state, HomefrontOperation operation, long shipId, IEnumerable<(long CharacterId, double Damage)> attackers)
    {
        if (shipId <= 0)
            return false;
        if (shipId == state.TargetId)
        {
            if (state.TargetDestroyed || (operation.Family == DreadAssault && state.Shots < TotalShots)
                || (operation.Family == SuspiciousSignal && !Vulnerable(state) && state.Health.Damage < 1))
                return false;
            state.TargetDestroyed = true;
            // The kill report may overtake the last hit. It includes hits already credited.
            if (operation.Family == SuspiciousSignal)
            {
                foreach (var group in attackers.GroupBy(hit => hit.CharacterId))
                {
                    var work = WorkOf(state, group.Key);
                    work.TargetDamage = Math.Max(work.TargetDamage, group.Sum(hit => hit.Damage));
                    Qualify(state, work, work.TargetDamage + work.Damage >= operation.Contribution);
                }
            }
            return true;
        }
        else if (state.Ships.FirstOrDefault(ship => ship.ShipId == shipId) is { } place)
            Leave(state, place);
        else
            return false;
        foreach (var (characterId, damage) in attackers)
        {
            var work = WorkOf(state, characterId);
            work.Damage += damage;
            Qualify(state, work, work.Damage + work.TargetDamage >= operation.Contribution);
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
