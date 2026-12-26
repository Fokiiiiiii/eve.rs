using Eve.Marshal;

namespace Eve.Services.Space.Homefront;

/// <summary>
/// What the client is told of an operation: the values its objective tracker and its node graph read (<c>OnDungeonValues</c>, and the last part of the current dungeon), and the
/// message at the end.
/// </summary>
public static class HomefrontValues
{
    public static PyDict Of(HomefrontState state, HomefrontOperation operation, long now)
    {
        if (state.StartedMs is null)
            return Py.Dict();
        List<(string, PyValue)> values =
        [
            ("dungeon_state", new PyStr(StateOf(state, operation.Family))),
            ("dungeon_completed", state.Outcome == HomefrontRules.Done || state.Phase == "Drifter" ? PyBool.True : PyBool.False),
            ("timer", Timer(state, now, operation.Family == HomefrontRules.ArtifactRecovery ? HomefrontRules.ArtifactDurationMs : operation.DurationMs)),
        ];
        if (operation.Family == HomefrontRules.ArtifactRecovery)
        {
            values.Add(("wave_number", new PyInt(state.Wave)));
            values.Add(("wave_number_max", new PyInt(HomefrontRules.FinalWave)));
            var remaining = state.ArtifactRocks.FirstOrDefault(rock => rock.Value > 0);
            values.Add(("asteroid_target", remaining.Key > 0 ? Target(remaining.Key, operation.Rocks[0].TypeId) : PyNone.Instance));
            values.Add(("asteroids_depleted", new PyInt(state.ArtifactRocks.Values.Count(units => units == 0))));
            values.Add(("asteroids_depleted_max", new PyInt(operation.Rocks.Count)));
            values.Add(("asteroids", Py.Dict(("type_id", new PyInt(operation.Rocks[0].TypeId)))));
            foreach (var (phase, name, duration) in new[]
            {
                ("Default", "initial_timer", HomefrontRules.PreparationMs), ("Wave", "wave_timer", HomefrontRules.WaveDuration(state.Wave)),
                ("Cooldown", "cooldown_timer", HomefrontRules.CooldownMs), ("SuccessEscape", "escape_timer", HomefrontRules.EscapeMs),
            })
                values.Add((name, state.Phase == phase && state.Outcome is null ? Timer(state, now, state.PhaseEndMs, duration) : PyNone.Instance));
        }
        else if (operation.Rocks.Count > 0)
        {
            var rock = operation.Rocks[state.Rock];
            values.Add(("asteroid_target", state.RockId > 0 ? Target(state.RockId, rock.TypeId) : PyNone.Instance));
            values.Add(("ore_quantity_current", new PyInt(state.RockUnits)));
            values.Add(("current_value", new PyInt(rock.Quantity - state.RockUnits)));
            values.Add(("goal_value", new PyInt(rock.Quantity)));
        }
        if (operation.Family == HomefrontRules.SalvageResearch)
        {
            values.Add(("target", Py.Dict(("type_id", new PyInt(operation.SalvageTargets[0].TypeId)))));
            values.Add(("salvaged_current", new PyInt(state.Salvaged)));
            values.Add(("salvaged_goal", new PyInt(HomefrontRules.SalvageGoal)));
            if (state.Nodes.FirstOrDefault() is { } node)
                values.Add(("node_a_target", node.UntilMs == 0 ? Target(node.ItemId, operation.HackTargets[0].TypeId) : PyNone.Instance));
        }
        if (operation.Family == HomefrontRules.TrafficStop)
        {
            values.Add(("friendly_fire_current", new PyInt(state.CiviliansHarmed)));
            values.Add(("friendly_fire_max", new PyInt(3)));
            values.Add(("escaped_current", new PyInt(state.Escaped)));
            values.Add(("escaped_max", new PyInt(5)));
        }
        if (operation.Family == HomefrontRules.StabilizeRift)
        {
            values.Add(("max_charge", new PyInt(100)));
            values.Add(("min_charge", new PyInt(0)));
            values.Add(("charge_requirement", new PyInt(20)));
            values.Add(("drain_display_percentage", PyBool.True));
            for (var i = 0; i < state.Arrays.Count; i++)
            {
                var letter = (char)('a' + i);
                values.Add(($"current_{letter}", new PyReal(100 * state.Arrays[i].Charge)));
                values.Add(($"target_{letter}", Target(state.Arrays[i].ItemId, HomefrontRules.ArrayTypeId)));
            }
        }
        if (operation.Family == HomefrontRules.Raid)
        {
            values.Add(("container_target", state.ContainerId > 0 ? Target(state.ContainerId, operation.Objectives[0].TypeId) : PyNone.Instance));
            values.Add(("items_delivered", new PyInt(Math.Min(state.Delivered, HomefrontRules.RequiredFreight))));
            values.Add(("required_items", new PyInt(HomefrontRules.RequiredFreight)));
        }
        if (operation.Family is HomefrontRules.EmergencyAid or HomefrontRules.SuspiciousSignal or HomefrontRules.DreadAssault)
        {
            var key = operation.Family == HomefrontRules.EmergencyAid ? "protect_target" : "destroy_target";
            values.Add((key, new PyList(state.TargetId > 0 && !state.TargetDestroyed ? [Target(state.TargetId, operation.Target.TypeId)] : [])));
        }
        if (operation.Family == HomefrontRules.SuspiciousSignal)
        {
            for (var i = 0; i < state.Nodes.Count; i++)
            {
                var node = state.Nodes[i];
                var prefix = $"node_{(char)('a' + i)}";
                values.Add(($"{prefix}_target", node.ItemId > 0 ? Target(node.ItemId, operation.HackTargets[i].TypeId) : PyNone.Instance));
                values.Add(($"{prefix}_timer", node.UntilMs > state.ElapsedMs ? Timer(state, now, node.UntilMs, HomefrontRules.HackMs) : PyNone.Instance));
            }
        }
        if (operation.Family == HomefrontRules.DreadAssault)
        {
            values.Add(("charge_target", state.DreadId > 0 ? Target(state.DreadId, operation.DreadTypeId) : PyNone.Instance));
            values.Add(("charge", new PyReal(state.Charge)));
            values.Add(("capacitor_need", new PyInt(HomefrontRules.CapacitorNeed)));
            values.Add(("siege_timer", state.SiegeUntilMs is { } end ? Timer(state, now, end, HomefrontRules.SiegeMs) : PyNone.Instance));
        }
        return Py.Dict([.. values]);
    }

    // fxSequencer.OnSpecialFX. A pilot entering mid-cycle sees only the time left on that cycle.
    internal static IEnumerable<PyValue[]> DreadEffects(HomefrontState state, HomefrontOperation operation, int? previousShot, long now)
    {
        PyValue[] Effect(string guid, bool lance, long duration) =>
        [
            new PyLong(state.DreadId), new PyLong(state.DreadId), new PyInt(operation.DreadTypeId),
            lance ? new PyLong(state.TargetId) : PyNone.Instance, PyNone.Instance, new PyStr(guid),
            new PyInt(lance ? 1 : 0), new PyInt(duration > 0 ? 1 : 0), new PyInt(duration > 0 ? 1 : 0),
            new PyInt(duration), new PyInt(0), Py.FileTimeLong(Py.FileTimeFromUnixMs(now)), new PyInt(0), PyNone.Instance,
        ];

        if (state.SiegeUntilMs is not { } end || state.Outcome is not null || end <= state.ElapsedMs)
        {
            if (previousShot is not null)
                yield return Effect("effects.SiegeMode", false, 0);
            yield break;
        }
        if (previousShot == state.Shots)
            yield break;
        if (previousShot is null)
            yield return Effect("effects.SiegeMode", false, end - state.ElapsedMs);
        var empire = operation.EmpireFactionId switch
        {
            500_001 => "Caldari",
            500_002 => "Minmatar",
            500_003 => "Amarr",
            500_004 => "Gallente",
            _ => throw new InvalidOperationException("Unknown dreadnought faction."),
        };
        yield return Effect("effects.SuperWeaponLance" + empire, true, (end - state.ElapsedMs - 1) % HomefrontRules.ShotMs + 1);
    }

    private static string StateOf(HomefrontState state, string family) => state.Outcome switch
    {
        null when state.Phase == "Drifter" => "Success",
        null when family == HomefrontRules.ArtifactRecovery => state.Phase,
        HomefrontRules.RocksLeft => "FailureTimeout",
        null when family == HomefrontRules.SalvageResearch && state.Nodes.Any(node => node.UntilMs > 0) => "Hacked",
        null when family == HomefrontRules.SuspiciousSignal => HomefrontRules.Vulnerable(state) ? "Vulnerable" : "Invulnerable",
        null when state.SiegeUntilMs is not null => "Siege",
        null => "Default",
        HomefrontRules.CivilianLoss => "FailureCivilians",
        HomefrontRules.EscapeLoss => "FailureSmugglers",
        HomefrontRules.Done => "Success",
        _ => "Failure",
    };

    private static PyValue Target(long itemId, int typeId) => Py.Dict(("item_id", new PyInt(itemId)), ("type_id", new PyInt(typeId)));

    private static PyValue Timer(HomefrontState state, long now, long endMs, long? duration = null) => Py.Dict(
        ("start_time", Py.FileTimeLong(Py.FileTimeFromUnixMs(now - state.ElapsedMs + (endMs - (duration ?? endMs))))),
        ("end_time", Py.FileTimeLong(Py.FileTimeFromUnixMs(now + Math.Max(0, endMs - state.ElapsedMs)))));

    /// <summary>The transmission a pilot in the room gets when the operation ends, with what the pilot was paid.</summary>
    public static PyValue Transmission(HomefrontState state, HomefrontOperation operation, long characterId)
    {
        var won = state.Outcome == HomefrontRules.Done || state.Phase == "Drifter";
        var name = string.Join(' ', operation.Family.Split('_').Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
        var result = (state.Outcome ?? state.Phase) switch
        {
            "Drifter" => "The final wave is complete. A Drifter has arrived. Evacuate the site.",
            "FailureTimeout" or HomefrontRules.RocksLeft => "The wave failed. Deplete the remaining asteroids or leave the disruption field to warp away.",
            HomefrontRules.Done => "The objective of the operation is complete.",
            HomefrontRules.Abandoned => "The operation was left without pilots.",
            HomefrontRules.Deadline => "Time ran out before the objective was complete.",
            _ => "The objective of the operation was lost.",
        };
        var reward = operation.Family == HomefrontRules.ArtifactRecovery
            ? "Rewards were settled separately for each completed wave."
            : state.Payout is { Each: > 0 } payout && payout.Pilots.Contains(characterId)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Your reward: <b>{payout.Each:N0} ISK</b>.")
            : !won ? "A failed operation pays no reward."
            : state.Work.GetValueOrDefault(characterId)?.QualifiedAtMs is null ? "No reward: you did not take part in the operation enough."
            : "No reward: the operation already pays as many pilots as it can.";
        return Py.KeyVal(
            ("caption", new PyWString("Homefront Operations")),
            ("header", new PyWString($"{name}: operation {(won ? "completed" : "failed")}")),
            ("text", new PyWString($"{result}<br><br>{reward}")),
            ("icon", PyNone.Instance),
            ("hasDungeonWarp", PyBool.False));
    }
}
