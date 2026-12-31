using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The fighter calls the host serves without a squadron in space (<see cref="SpaceFighters"/>): what the ship holds, and the refusals of the calls that
/// need a squadron out in space, each with its reason. The pilot flies a Cockroach, which has no launch tubes and no fighter bay.
/// </summary>
public sealed class SpaceFightersTests
{
    private const int NoSquadron = 7_001;

    private static ServiceCall Call(string method, ClientSession session, params PyValue[] args) =>
        new() { Method = method, Args = args, Session = session };

    /// <summary>The sentence of a refusal, which goes to the client as its small notice (a sentence as the key would be a full-screen error).</summary>
    private static string UserMessage(PyValue payload)
    {
        var arguments = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(payload).Header).Items[1]).Items;
        Assert.Equal("CustomNotify", Assert.IsType<PyStr>(arguments[0]).Value);
        return Assert.IsType<PyStr>(Assert.Single(Assert.IsType<PyDict>(arguments[1]).Entries).Value).Value;
    }

    [PgFact]
    public async Task A_ship_with_no_squadrons_answers_empty_tubes_space_and_states()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var fighters = new SpaceFighters(new FakeSim(), rig.Ships, rig.Statics, _ => null);

        var answer = Assert.IsType<PyTuple>(await fighters.GetFightersForShipAsync(Call("GetFightersForShip", session)));

        Assert.Equal(3, answer.Items.Count);
        Assert.Empty(Assert.IsType<PyList>(answer.Items[0]).Items);
        Assert.Empty(Assert.IsType<PyList>(answer.Items[1]).Items);
        Assert.Empty(Assert.IsType<PyDict>(answer.Items[2]).Entries);
    }

    [PgFact]
    public async Task Missing_squadrons_and_empty_tubes_return_false_but_launch_reports_the_empty_tube()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var fighters = new SpaceFighters(new FakeSim(), rig.Ships, rig.Statics, _ => null);

        Assert.Equal(PyBool.False, await fighters.LoadFightersToTubeAsync(
            Call("LoadFightersToTube", session, new PyInt(NoSquadron), new PyInt(159))));
        Assert.Equal(PyBool.False, await fighters.UnloadTubeToFighterBayAsync(
            Call("UnloadTubeToFighterBay", session, new PyInt(159))));

        var launch = Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(Call("LaunchFightersFromTubes", session, new PyList([new PyInt(159)]))));
        Assert.Equal("That launch tube is empty.", UserMessage(Assert.Single(launch.Entries).Value));
    }

    [PgFact]
    public async Task Orders_and_abilities_for_squadrons_out_in_space_are_refused_per_fighter_and_never_answered_as_done()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var fighters = new SpaceFighters(new FakeSim(), rig.Ships, rig.Statics, _ => null);
        var ids = new PyList([new PyInt(NoSquadron)]);

        foreach (var method in new[] { "RecallFightersToTubes", "CmdActivateAbilitySlots", "CmdDeactivateAbilitySlots" })
        {
            var result = method == "RecallFightersToTubes"
                ? await fighters.RecallFightersToTubesAsync(Call(method, session, ids))
                : method == "CmdActivateAbilitySlots"
                    ? await fighters.CmdActivateAbilitySlotsAsync(Call(method, session, ids, new PyInt(1)))
                    : await fighters.CmdDeactivateAbilitySlotsAsync(Call(method, session, ids, new PyInt(1)));
            var entry = Assert.Single(Assert.IsType<PyDict>(result).Entries);
            Assert.Equal(new PyInt(NoSquadron), entry.Key);
            Assert.Equal("That fighter is not in space.", UserMessage(entry.Value));
        }

        Assert.Equal(PyBool.False, await fighters.CmdAbandonFighterAsync(
            Call("CmdAbandonFighter", session, new PyInt(NoSquadron))));
        Assert.IsType<PyNone>(await fighters.ExecuteMovementCommandOnFightersAsync(
            Call("ExecuteMovementCommandOnFighters", session, ids, new PyStr("STOP"))));
    }

    [Fact]
    public async Task Scooping_a_missing_squadron_returns_false_without_a_dialog_or_simulation_order()
    {
        var session = new ClientSession { CharacterId = 1 };
        session.Set("shipid", new PyInt(2));
        var sim = new FakeSim();
        using var fighters = new SpaceFighters(sim, null!, null!, _ => null);
        IService service = new FighterMgrService { Provider = fighters };

        foreach (var flag in new[] { Eve.Ships.CharacterShips.CargoFlag, Eve.Ships.CharacterShips.FleetHangarFlag,
            Eve.Ships.CharacterShips.FighterBayFlag, 159 })
        {
            Assert.Equal(PyBool.False, await service.CallAsync(Call(
                "CmdScoopAbandonedFighterFromSpace", session, new PyInt(NoSquadron), new PyInt(flag))));
        }

        var answer = await service.CallAsync(Call("CmdScoopAbandonedFighterFromSpace", session,
            new PyInt(NoSquadron), new PyInt(Eve.Ships.CharacterShips.DroneBayFlag)));
        Assert.Equal(PyBool.False, answer);
        Assert.Empty(sim.Heard);
    }
}
