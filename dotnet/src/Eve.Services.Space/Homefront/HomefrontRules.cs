namespace Eve.Services.Space.Homefront;

/// <summary>How an operation goes on: the time, the hostiles that come and come back, who has done enough, and when it is won or lost.</summary>
public static class HomefrontRules
{
    public const string MetaliminalMeteoroid = "metaliminal_meteoroid";
    public const string Raid = "raid";
    public const string EmergencyAid = "emergency_aid";
    public const string SuspiciousSignal = "suspicious_signal";
    public const string DreadAssault = "dread_assault";
    public const string ArtifactRecovery = "abyssal_artifact_recovery";
    public const string RocksLeft = "asteroids_remaining";
    public const int FinalWave = 9;
    public const int RocksPerWave = 12;
    public const long PreparationMs = 90_000;
    public const long CooldownMs = 120_000;
    public const long EscapeMs = 60_000;
    public const long CleanupMs = 120_000;
    public const double WarpRadius = 45_000;
    public const int WreckType = 26506;
    public const int CacheHull = 1_000;
    public const string Drifter = "parity_homefront_operations_77702_tyrannos_basileus";
    private static readonly string[] WeatherTypes = ["dark", "electrical", "exotic", "firestorm", "gamma"];
    public static int Stage(int wave) => (wave - 1) / 3 + 1;
    public static readonly long ArtifactDurationMs = PreparationMs + Enumerable.Range(1, FinalWave).Sum(WaveDuration)
        + (FinalWave - 1) * CooldownMs + EscapeMs;

    public const string SalvageResearch = "salvage_research";
    public const int SalvageGoal = 30;
    public const string TrafficStop = "traffic_stop";
    public const string Civilian = "civilian";
    public const string Smuggler = "smuggler";
    public const string CivilianLoss = "three_civilians_harmed";
    public const string EscapeLoss = "five_smugglers_escaped";
    public const int Contraband = 81383;
    public const int ContrabandUnits = 6;
    public const string StabilizeRift = "stabilize_rift";
    public const int ArrayCount = 5;
    public const int ArrayTypeId = 81402;
    public const string Lost = "protected_asset_destroyed";
    public const int CapacitorNeed = 30_000;
    public const long HackMs = 90_000;
    public const long SiegeMs = 90_000;
    internal const long ShotMs = 10_000;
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
    public static readonly IReadOnlySet<string> Playable = new HashSet<string>(StringComparer.Ordinal)
    {
        MetaliminalMeteoroid, Raid, EmergencyAid, SuspiciousSignal, DreadAssault, TrafficStop, StabilizeRift, SalvageResearch, ArtifactRecovery,
    };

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
        if (operation.Family == StabilizeRift)
        {
            state.Arrays = [.. Enumerable.Range(0, ArrayCount).Select(_ => new HomefrontArray())];
            var index = 0;
            foreach (var ship in state.Ships.Where(ship => ship.Role == "batterySupport"))
                ship.ArrayIndex = index++;
        }
        if (operation.Family is SuspiciousSignal or SalvageResearch)
            state.Nodes = [.. operation.HackTargets.Select(_ => new HomefrontNode())];
        if (operation.Family == ArtifactRecovery)
            state.PhaseEndMs = PreparationMs;
        else if (operation.Rocks.Count > 0)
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

    public static void Progress(HomefrontState state, HomefrontOperation operation)
    {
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
        if (state.ResearchWrecks.Count > 0 || state.Salvaged > 0)
        {
            node.UntilMs = long.MaxValue;
            return true;
        }
        node.UntilMs = state.ElapsedMs + HackMs;
        Qualify(state, WorkOf(state, pilot), true);
        return true;
    }

    public static long WaveDuration(int wave) => Stage(wave) switch { 1 => 180_000, 2 => 150_000, _ => 120_000 };

    public static bool FieldActive(HomefrontState state) =>
        state.Outcome is null && (state.Phase is "Wave" or "FailureTimeout") && state.ArtifactRocks.Values.Any(quantity => quantity > 0);

    public static bool WithinField(double[] center, double[] position)
    {
        var x = center[0] - position[0];
        var y = center[1] - position[1];
        var z = center[2] - position[2];
        return x * x + y * y + z * z <= WarpRadius * WarpRadius;
    }

    /// <summary>True only on entry to a new wave. The director creates its rocks in the same transaction.</summary>
    public static bool AdvanceArtifact(HomefrontState state)
    {
        if (state.ElapsedMs < state.PhaseEndMs)
            return false;
        if (state.Phase is "Default" or "Cooldown")
        {
            state.Phase = "Wave";
            state.Weather = WeatherTypes[Random.Shared.Next(WeatherTypes.Length)];
            state.PhaseEndMs = state.ElapsedMs + WaveDuration(++state.Wave);
            return true;
        }
        if (state.Phase == "Wave")
        {
            if (state.ArtifactRocks.Count != RocksPerWave || FieldActive(state))
            {
                state.Phase = "FailureTimeout";
                state.PhaseEndMs = state.ElapsedMs + CleanupMs;
                return false;
            }
            state.Phase = state.Wave == FinalWave ? "SuccessEscape" : "Cooldown";
            state.PhaseEndMs = state.ElapsedMs + (state.Wave == FinalWave ? EscapeMs : CooldownMs);
        }
        else if (state.Phase == "SuccessEscape" && state.EmptySinceMs is null)
        {
            state.Phase = "Drifter";
            state.PhaseEndMs = state.ElapsedMs + CleanupMs;
            state.Ships.Add(new HomefrontShip { Role = Drifter });
        }
        return false;
    }

    public static bool MineArtifact(HomefrontState state, long id, long pilot, long remaining)
    {
        if (state.Phase is not ("Wave" or "FailureTimeout") || pilot <= 0 || remaining < 0 || !state.ArtifactRocks.TryGetValue(id, out var previous) || remaining >= previous)
            return false;
        state.ArtifactRocks[id] = remaining;
        if (state.Phase == "Wave")
            Qualify(state, WorkOf(state, pilot), true);
        return true;
    }

    public static bool Salvaged(HomefrontState state, long wreckId, long pilot)
    {
        if (pilot <= 0 || !state.ResearchWrecks.Remove(wreckId))
            return false;
        state.Salvaged++;
        Qualify(state, WorkOf(state, pilot), true);
        return true;
    }

    private static void AttackTraffic(HomefrontState state, HomefrontShip ship)
    {
        if (ship.Attacked)
            return;
        ship.Attacked = true;
        if (ship.Role == Civilian)
            state.CiviliansHarmed++;
        var active = state.Ships.Count(other => other.Role == "cutter");
        for (var i = 0; i < 2 && active + i < 8; i++)
            state.Ships.Add(new HomefrontShip { Role = "cutter" });
    }

    public static void Recharge(HomefrontState state, long milliseconds)
    {
        // The encounter uses a 1,800 second recharge curve. Integrate in operation time.
        foreach (var array in state.Arrays.Where(array => array.Charge is > 0 and < 1))
        {
            var remaining = (1 - Math.Sqrt(array.Charge)) * Math.Exp(-5 * milliseconds / 1_800_000d);
            array.Charge = (1 - remaining) * (1 - remaining);
        }
    }

    public static bool Changed(HomefrontState state, HomefrontOperation operation, HomefrontChange change)
    {
        if (state.TargetDestroyed || change.ItemId <= 0 || !double.IsFinite(change.Amount))
            return false;
        if (state.Caches.FirstOrDefault(cache => cache.ItemId == change.ItemId) is { Destroyed: false } cache)
        {
            if (change.Health is null || change.At < cache.HealthAt)
                return false;
            (cache.Health, cache.HealthAt) = (change.Health, change.At);
            return true;
        }
        if (operation.Family == TrafficStop && state.Ships.FirstOrDefault(ship => ship.ShipId == change.ItemId && ship.Role is Civilian or Smuggler) is { } traffic)
        {
            if (change.Health is not null && change.At >= traffic.ConditionAt)
                (traffic.Condition, traffic.ConditionAt) = (change.Health, change.At);
            if (change.CharacterId > 0)
            {
                AttackTraffic(state, traffic);
                if (traffic.Role == Smuggler && change.Amount > 0)
                {
                    traffic.Hits ??= [];
                    traffic.Hits[change.CharacterId] = traffic.Hits.GetValueOrDefault(change.CharacterId) + change.Amount;
                    var work = WorkOf(state, change.CharacterId);
                    work.Damage += change.Amount;
                    Qualify(state, work, work.Damage >= operation.Contribution);
                }
            }
            return true;
        }
        if (operation.Family == StabilizeRift && state.Arrays.FirstOrDefault(array => array.ItemId == change.ItemId) is { } battery)
        {
            if (change.Amount < 0 && change.CharacterId > 0 && battery.Charge > 0)
                Qualify(state, WorkOf(state, change.CharacterId), true);
            battery.Charge = Math.Clamp(battery.Charge + change.Amount, 0, 1);
            return true;
        }
        if (change.ItemId == state.DreadId)
        {
            if (state.StartedMs is null || state.SiegeUntilMs is not null || state.Shots >= TotalShots)
                return false;
            if (change.Amount < 0 && change.CharacterId == 0)
            {
                state.Charge = Math.Max(0, state.Charge + change.Amount);
                return true;
            }
            Transfer(state, change.CharacterId, change.Amount);
            return change.CharacterId > 0 && change.Amount > 0;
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
        if (operation.Family == SalvageResearch && state.Salvaged >= SalvageGoal)
            return Done;
        if (operation.Family == TrafficStop)
        {
            if (state.CiviliansHarmed >= 3)
                return CivilianLoss;
            if (state.Escaped >= 5)
                return EscapeLoss;
        }
        if (operation.Family == StabilizeRift && state.Arrays.Count == ArrayCount && state.Arrays.All(array => array.ItemId > 0 && Math.Round(array.Charge, 12) is >= 0 and < 0.2))
            return Done;
        if (operation.Family == MetaliminalMeteoroid && state.RockUnits <= 0)
            return Done;
        if (operation.Family == Raid && state.Delivered >= RequiredFreight)
            return Done;
        if (operation.Family == ArtifactRecovery)
        {
            if (state.Phase == "FailureTimeout")
                return !FieldActive(state) || state.EmptySinceMs is not null || state.ElapsedMs >= state.PhaseEndMs ? RocksLeft : null;
            if (state.Phase == "Drifter")
                return state.EmptySinceMs is not null || state.ElapsedMs >= state.PhaseEndMs || state.Ships.All(ship => ship.Role != Drifter) ? Done : null;
            if (state.Phase == "SuccessEscape" && state.ElapsedMs >= state.PhaseEndMs)
                return Done;
        }
        if (state.EmptySinceMs is { } since && state.ElapsedMs - since >= AbandonMs)
            return Abandoned;
        if (operation.Family == ArtifactRecovery)
        {
            if (state.ElapsedMs < state.PhaseEndMs)
                return null;
            return state.Phase == "Wave" && (state.ArtifactRocks.Count != RocksPerWave || FieldActive(state)) ? RocksLeft : null;
        }
        if (state.ElapsedMs < operation.DurationMs || (operation.Family == DreadAssault && state.Shots >= TotalShots
            && state.ElapsedMs < operation.DurationMs + MaximumStepMs))
            return null;
        return operation.Family == TrafficStop || (operation.Family == EmergencyAid && state.TargetId > 0 && !state.RestoringTarget) ? Done : Deadline;
    }

    /// <summary>A hostile is destroyed: what each pilot did to it counts, and another one comes. False when the ship is not one of the operation.</summary>
    public static bool Destroyed(HomefrontState state, HomefrontOperation operation, long shipId, IEnumerable<(long CharacterId, double Damage)> attackers)
    {
        if (shipId <= 0)
            return false;
        if (state.Caches.FirstOrDefault(cache => cache.ItemId == shipId) is { Destroyed: false } cache)
        {
            cache.Destroyed = true;
            return true;
        }
        if (operation.Family == SalvageResearch && state.Nodes.FirstOrDefault(node => node.ItemId == shipId) is { UntilMs: > 0, Destroyed: false } post)
        {
            post.Destroyed = true;
            return true;
        }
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
        {
            if (operation.Family == TrafficStop)
            {
                state.Ships.Remove(place);
                if (place.Role is Civilian or Smuggler && attackers.Any())
                    AttackTraffic(state, place);
                if (place.Role == Civilian)
                    return true;
                if (place.Hits is { } hits)
                    attackers = attackers.GroupBy(hit => hit.CharacterId)
                        .Select(group => (group.Key, Math.Max(0, group.Sum(hit => hit.Damage) - hits.GetValueOrDefault(group.Key))));
            }
            else if (operation.Family == ArtifactRecovery)
                state.Ships.Remove(place);
            else
                Leave(state, place);
        }
        else
            return false;
        if (operation.Family == SalvageResearch)
            return true;
        foreach (var (characterId, damage) in attackers)
        {
            var work = WorkOf(state, characterId);
            work.Damage += damage;
            Qualify(state, work, work.Damage + work.TargetDamage >= operation.Contribution);
        }
        return true;
    }

    private static void Leave(HomefrontState state, HomefrontShip place) =>
        (place.ShipId, place.DueMs) = (0, state.ElapsedMs + (place.Role switch { Hauler => HaulerReturnMs, "batterySupport" => 175_000, "guard" => 535_000, _ => RespawnMs }));

    /// <summary>The ship that came to a place. A hauler stays for a time only.</summary>
    public static void Arrived(HomefrontState state, HomefrontShip place, long shipId) =>
        (place.ShipId, place.LeavesMs) = (shipId, place.Role == Hauler ? state.ElapsedMs + HaulerStayMs : null);

    /// <summary>Due ships leave when still in space, and haulers wait until tackle lifts.</summary>
    public static async Task<IReadOnlyList<long>> DepartAsync(HomefrontState state, Func<long, bool> isInSpace, Func<long, Task<bool>> haulerCanWarp)
    {
        var gone = new List<long>();
        foreach (var place in state.Ships.Where(ship => ship.ShipId != 0 && ship.LeavesMs <= state.ElapsedMs).ToArray())
        {
            if (!isInSpace(place.ShipId))
                continue;
            if (place.Role == Hauler && (!await haulerCanWarp(place.ShipId) || !isInSpace(place.ShipId)))
                continue;
            gone.Add(place.ShipId);
            if (place.Role is Civilian or Smuggler)
            {
                state.Ships.Remove(place);
                if (place.Role == Smuggler)
                    state.Escaped++;
            }
            else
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
