using System.Diagnostics;
using System.Text.Json;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The fighter paths of the remainder (ADR 0015) through the host, against the database and the fake simulation: a kamikaze's detonation, a fighter's
/// missiles, the charges and cooldowns of an ability that survive a restart, a squadron let go whose size is written back to its item, and the squadrons
/// out in space taken up again. The squadrons are items in space: the restart paths need no launch tubes.
/// </summary>
public sealed class SpaceFightersRemainderTests
{
    private const int SolarSystem = 30_000_142;
    private const long Target = 980_050_000_077;
    private const int Templar = 23_055; // slot 0 AttackM, slot 1 microwarpdrive, slot 2 missiles
    private const int Shadow = 2_948; // slot 2 kamikaze

    private static ServiceCall Call(string method, ClientSession session, params PyValue[] args) =>
        new() { Method = method, Args = args, Session = session };

    private static string UserMessage(PyValue payload) => new MachoError(MachoErrorType.WrappedException, payload).UserErrorMessage;

    private static SpaceFighters Host(FakeSim sim, Rig rig) => new(sim, rig.Ships, rig.Statics, _ => SolarSystem);

    /// <summary>A squadron item of the pilot, out in the solar system (as a launch leaves it).</summary>
    private static async Task<long> SquadronInSpaceAsync(Rig rig, long owner, int type, long quantity)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await rig.Items.CreateAsync(connection, transaction, new NewItem(type, owner, SolarSystem, CharacterShips.InSpaceFlag, quantity, false));
        await transaction.CommitAsync();
        return id;
    }

    /// <summary>The state a squadron keeps on its item: the ship it came from, and its ability slots (charges and cooldown end in Unix milliseconds).</summary>
    private static string StateOf(long ship, params (int Slot, int? Charges, long CooldownUntilMs)[] slots) => JsonSerializer.Serialize(new
    {
        Ship = ship,
        Tube = 159,
        Slots = slots.ToDictionary(slot => slot.Slot.ToString(), slot => new { Charges = slot.Charges, CooldownUntilMs = slot.CooldownUntilMs }),
    });

    /// <summary>Waits (up to five seconds) for a condition the host reaches in the background.</summary>
    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 100 && !await condition(); attempt++)
        {
            await Task.Delay(50);
        }
    }

    [PgFact]
    public async Task Reload_uses_the_controlling_ship_tubes_and_restored_charge_state()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var first = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 2);
        var second = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, first, StateOf(pilot.ShipId, (2, 1, 0)));
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, second,
            JsonSerializer.Serialize(new { Ship = pilot.ShipId, Tube = 160, Slots = new Dictionary<string, object>() }));
        using var fighters = Host(new FakeSim(), rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        var result = Events.Items(await fighters.GetFightersForShipAsync(Call("GetFightersForShip", session)));
        var rows = Assert.IsType<PyList>(result[1]).Items.Select(row => Events.Items(row).Select(Events.Number).ToArray()).ToArray();
        Assert.Equal(new long[] { 159, first, Templar, 2 }, rows[0]);
        Assert.Equal(new long[] { 160, second, Templar, 3 }, rows[1]);
        var states = Assert.IsType<PyDict>(result[2]).Entries.Single(e => Events.Number(e.Key) == first).Value;
        Assert.Equal(1, Events.Number(Assert.Single(Assert.IsType<PyDict>(Events.Items(states)[0]).Entries).Value));
        session.Set("shipid", new PyLong(pilot.ShipId + 1));
        var changed = Events.Items(await fighters.GetFightersForShipAsync(Call("GetFightersForShip", session)));
        Assert.Empty(Assert.IsType<PyList>(changed[1]).Items);
        Assert.Empty(Assert.IsType<PyDict>(changed[2]).Entries);
    }

    [Fact]
    public void Charge_rearm_preserves_partial_intervals_and_caps_at_the_magazine_size()
    {
        var charges = new Effects.FighterCharges(3, 5);
        var full = new SpaceFighters.AbilitySlot();
        Assert.Null(full.Begin(1000, charges));
        full.Started(1000, 2000, null);
        Assert.Equal(2, full.Snapshot(7999, charges).Charges);
        Assert.Equal(3, full.Snapshot(8000, charges).Charges);
        var slot = SpaceFighters.AbilitySlot.Resumed(0, 0, 6000);
        Assert.Equal("NO_CHARGES", slot.Begin(5999, charges));
        Assert.Null(slot.Begin(6000, charges));
        slot.Started(6000, 100, null);
        slot.Stop();
        Assert.Equal(0, slot.Snapshot(10999, charges).Charges);
        Assert.Equal(2, slot.Snapshot(16000, charges).Charges);
        Assert.Equal(3, slot.Snapshot(30000, charges).Charges);
        Assert.Equal(0, slot.Snapshot(30000, charges).NextChargeMs);
    }

    [PgFact]
    public async Task Landing_blocks_relaunch_until_the_notified_refuelling_deadline()
    {
        static bool IsTubeStatus(Events.Event notice, string state) =>
            notice.Name == "OnFighterTubeTaskStatus" && Events.Number(notice.Args[0]) == 159
            && JsSemantics.PlainText(notice.Args[1]) == state;

        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var fighter = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 2);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, fighter, StateOf(pilot.ShipId));
        var sim = new FakeSim();
        using var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        sim.Say(new SimFighterLanded((ulong)session.SessionId, fighter));
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => IsTubeStatus(e, "REFUELLING")));
        var call = Call("LaunchFightersFromTubes", session, new PyList([new PyInt(159)]));
        var blocked = Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(call));
        Assert.Equal("That squadron is still refuelling.", UserMessage(Assert.Single(blocked.Entries).Value));
        Assert.Single(sim.Heard.OfType<SimLaunchFighter>());
        var status = Assert.Single(Events.Of(session, clear: false), e => IsTubeStatus(e, "REFUELLING"));
        var elapsed = Events.Number(status.Args[3]) - Events.Number(status.Args[2]);
        Assert.Equal(5000 * TimeSpan.TicksPerMillisecond, elapsed);
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => IsTubeStatus(e, "READY")));
        var ready = Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(call));
        Assert.Empty(ready.Entries);
        Assert.Equal(2, sim.Heard.OfType<SimLaunchFighter>().Count());
    }

    [PgFact]
    public async Task Recall_batches_only_local_owned_fighters_and_answers_each_id()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var first = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 2);
        var second = await SquadronInSpaceAsync(rig, pilot.CharacterId, Shadow, 1);
        var otherType = await SquadronInSpaceAsync(rig, pilot.CharacterId, 34, 1);
        var sim = new FakeSim();
        using var fighters = Host(sim, rig);
        var ids = new PyList([new PyInt(second), new PyInt(otherType), new PyInt(first)]);
        using var recall = new Activity("recall squadrons").Start();
        var inventoryReads = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentId == recall.Id && activity.GetTagItem("db.query.text") is string query &&
                    query.Contains(".items ", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref inventoryReads);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var result = Assert.IsType<PyDict>(await fighters.RecallFightersToTubesAsync(Call("RecallFightersToTubes", session, ids)));
        Assert.Equal(1, inventoryReads);
        Assert.Equal(3, result.Entries.Count);
        Assert.Equal("That fighter is not in space.", UserMessage(result.Entries.Single(e => Events.Number(e.Key) == otherType).Value));
        Assert.Equal(new[] { second, first }, Assert.Single(sim.Heard.OfType<SimFighterOrder>()).FighterIds);
    }

    [PgFact]
    public async Task A_kamikaze_squadron_closes_in_on_its_target_and_its_detonation_destroys_the_squadron_item()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var squadron = await SquadronInSpaceAsync(rig, pilot.CharacterId, Shadow, 2);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, squadron, StateOf(pilot.ShipId));
        var sim = new FakeSim();
        var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);

        var reply = await fighters.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(2), new PyInt(Target)));
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(reply).Entries).Value);

        var activated = Assert.Single(sim.Heard.OfType<SimActivate>());
        var kamikaze = Assert.IsType<SimAction.Kamikaze>(activated.Effect.Action);
        Assert.Equal(4, kamikaze.Damage.Count);
        Assert.True(kamikaze.Damage.Sum() > 0 && kamikaze.RangeMeters > 0, "the detonation carries the squadron's damage and its range");

        // the squadron is destroyed by its own detonation: its item leaves space
        sim.Say(new SimDestroyed(1UL << 62, squadron, 0, [0, 0, 0], [1, 0, 0], 6, 0));
        await WaitAsync(async () => (await rig.Ships.FightersInSpaceAsync(pilot.CharacterId, SolarSystem)).All(item => item.Id != squadron));
        Assert.DoesNotContain(await rig.Ships.FightersInSpaceAsync(pilot.CharacterId, SolarSystem), item => item.Id == squadron);
    }

    [PgFact]
    public async Task A_squadron_fires_its_missiles_as_missiles_with_a_reach_and_an_explosion_and_not_as_a_doomsday()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var squadron = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, squadron, StateOf(pilot.ShipId));
        var sim = new FakeSim();
        var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);

        // slot 2 is the missiles, slot 0 the attack missile (AttackM)
        foreach (var slot in new[] { 0, 2 })
        {
            var reply = await fighters.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(slot), new PyInt(Target)));
            Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(reply).Entries).Value);
        }

        var stopped = await fighters.CmdDeactivateAbilitySlotsAsync(Call("CmdDeactivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(2)));
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(stopped).Entries).Value);
        session.RunAfterResponse();
        var deactivated = Assert.Single(Events.Of(session), e => e.Name == "OnFighterAbilitySlotDeactivated");
        Assert.Equal(3, deactivated.Args.Length);
        Assert.Equal((squadron, 2L), (Events.Number(deactivated.Args[0]), Events.Number(deactivated.Args[1])));
        Assert.IsType<PyNone>(deactivated.Args[2]);
        var missiles = sim.Heard.OfType<SimActivate>().Select(activate => activate.Effect.Action).ToList();
        Assert.Equal(2, missiles.Count);
        foreach (var action in missiles)
        {
            var missile = Assert.IsType<SimAction.FighterMissile>(action);
            Assert.Equal(4, missile.Damage.Count);
            Assert.True(missile.ReachMeters > 0 && missile.ExplosionRadius > 0, "a missile has a reach and an explosion");
        }
    }

    [PgFact]
    public async Task An_ability_keeps_its_charges_and_its_cooldown_across_a_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var squadron = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        // one charge left in the missiles
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, squadron, StateOf(pilot.ShipId, (2, 1, 0)));
        var sim = new FakeSim();
        var first = Host(sim, rig);
        await first.RebuildAsync(session, pilot.CharacterId);
        var added = Assert.Single(Events.Of(session), e => e.Name == "OnFighterAddedToController");
        Assert.Equal(5, added.Args.Length);
        var states = Assert.IsType<PyTuple>(added.Args[4]).Items;
        Assert.Equal(2, states.Count);
        var charge = Assert.Single(Assert.IsType<PyDict>(states[0]).Entries);
        Assert.Equal((2L, 1L), (Events.Number(charge.Key), Events.Number(charge.Value)));
        Assert.Empty(Assert.IsType<PyDict>(states[1]).Entries);
        var fired = await first.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(2), new PyInt(Target)));
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(fired).Entries).Value);
        // the host keeps the spent charge on the item
        await WaitAsync(async () => (await rig.Items.GetAsync(squadron))?.CustomInfo?.Contains("\"Charges\":0") == true);

        // a host restart: a new host takes the squadron up again, and the missiles are out of charges
        var second = Host(sim, rig);
        await second.RebuildAsync(session, pilot.CharacterId);
        var refused = await second.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(2), new PyInt(Target)));
        Assert.Equal("That ability has no charges left.", UserMessage(Assert.Single(Assert.IsType<PyDict>(refused).Entries).Value));

        // a cooldown that was running before the restart still runs after it
        var cooling = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 1);
        var hourFromNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000;
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, cooling, StateOf(pilot.ShipId, (1, null, hourFromNow)));
        Events.Of(session);
        var third = Host(sim, rig);
        await third.RebuildAsync(session, pilot.CharacterId);
        var resumed = Assert.Single(Events.Of(session), e => e.Name == "OnFighterAddedToController" && Events.Number(e.Args[0]) == cooling);
        var cooldown = Assert.Single(Assert.IsType<PyDict>(Events.Items(resumed.Args[4])[1]).Entries);
        Assert.Equal(1, Events.Number(cooldown.Key));
        Assert.Equal(Py.FileTimeFromUnixMs(hourFromNow), Events.Number(Events.Items(cooldown.Value)[1]));
        var cooled = await third.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(cooling)]), new PyInt(1), new PyInt(Target)));
        Assert.Equal("That ability is still cooling down.", UserMessage(Assert.Single(Assert.IsType<PyDict>(cooled).Entries).Value));
    }

    [PgFact]
    public async Task A_squadron_let_go_that_loses_members_keeps_its_new_size_on_its_item()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        // the squadron came from another ship, so the pilot's ship does not control it: it is let go on the restart
        var squadron = await SquadronInSpaceAsync(rig, pilot.CharacterId, Shadow, 4);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, squadron, StateOf(pilot.ShipId + 1));
        var sim = new FakeSim();
        var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        var order = Assert.Single(sim.Heard.OfType<SimFighterOrder>());
        Assert.Equal(SimFighterOrders.Abandon, order.Command);

        sim.Say(new SimFighterReleased(order.SessionId, squadron, [0, 0, 0]));
        var removed = Assert.Single(Events.Of(session), e => e.Name == "OnFighterRemovedFromController");
        Assert.Equal([squadron, 159L], removed.Args.Select(Events.Number));
        sim.Say(new SimFighterSize(0, squadron, 2));

        await WaitAsync(async () => (await rig.Items.GetAsync(squadron))?.Quantity == 2);
        Assert.Equal(2, (await rig.Items.GetAsync(squadron))!.Quantity);
    }

    [PgFact]
    public async Task A_restarted_host_takes_up_the_controlled_squadrons_and_lets_go_the_others()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var mine = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        var others = await SquadronInSpaceAsync(rig, pilot.CharacterId, Shadow, 2);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, mine, StateOf(pilot.ShipId));
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, others, StateOf(pilot.ShipId + 1));
        var sim = new FakeSim();
        var fighters = Host(sim, rig);

        await fighters.RebuildAsync(session, pilot.CharacterId);

        var launches = sim.Heard.OfType<SimLaunchFighter>().Select(launch => launch.SquadronSize).OrderBy(size => size).ToList();
        Assert.Equal(new[] { 2, 3 }, launches);
        Assert.Single(sim.Heard.OfType<SimFighterOrder>(), order => order.Command == SimFighterOrders.Abandon);
        // the controlled squadron answers its abilities again
        var reply = await fighters.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(mine)]), new PyInt(2), new PyInt(Target)));
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(reply).Entries).Value);
    }
}
