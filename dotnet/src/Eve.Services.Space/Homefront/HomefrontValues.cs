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
            ("dungeon_state", new PyStr(StateOf(state.Outcome))),
            ("dungeon_completed", state.Outcome == HomefrontRules.Done ? PyBool.True : PyBool.False),
            ("timer", Timer(state, now, operation.DurationMs)),
        ];
        if (operation.Rocks.Count > 0)
        {
            var rock = operation.Rocks[state.Rock];
            values.Add(("asteroid_target", state.RockId > 0 ? Target(state.RockId, rock.TypeId) : PyNone.Instance));
            values.Add(("ore_quantity_current", new PyInt(state.RockUnits)));
            values.Add(("current_value", new PyInt(rock.Quantity - state.RockUnits)));
            values.Add(("goal_value", new PyInt(rock.Quantity)));
        }
        if (operation.Family == HomefrontRules.Raid)
        {
            values.Add(("container_target", state.ContainerId > 0 ? Target(state.ContainerId, operation.Objectives[0].TypeId) : PyNone.Instance));
            values.Add(("items_delivered", new PyInt(Math.Min(state.Delivered, HomefrontRules.RequiredFreight))));
            values.Add(("required_items", new PyInt(HomefrontRules.RequiredFreight)));
        }
        return Py.Dict([.. values]);
    }

    private static string StateOf(string? outcome) => outcome switch
    {
        null => "Default",
        HomefrontRules.Done => "Success",
        _ => "Failure",
    };

    private static PyValue Target(long itemId, int typeId) => Py.Dict(("item_id", new PyInt(itemId)), ("type_id", new PyInt(typeId)));

    private static PyValue Timer(HomefrontState state, long now, long endMs) => Py.Dict(
        ("start_time", Py.FileTimeLong(Py.FileTimeFromUnixMs(now - state.ElapsedMs))),
        ("end_time", Py.FileTimeLong(Py.FileTimeFromUnixMs(now + Math.Max(0, endMs - state.ElapsedMs)))));

    /// <summary>The transmission a pilot in the room gets when the operation ends, with what the pilot was paid.</summary>
    public static PyValue Transmission(HomefrontState state, HomefrontOperation operation, long characterId)
    {
        var won = state.Outcome == HomefrontRules.Done;
        var name = string.Join(' ', operation.Family.Split('_').Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
        var result = state.Outcome switch
        {
            HomefrontRules.Done => "The objective of the operation is complete.",
            HomefrontRules.Abandoned => "The operation was left without pilots.",
            HomefrontRules.Deadline => "Time ran out before the objective was complete.",
            _ => "The objective of the operation was lost.",
        };
        var reward = state.Payout is { Each: > 0 } payout && payout.Pilots.Contains(characterId)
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
