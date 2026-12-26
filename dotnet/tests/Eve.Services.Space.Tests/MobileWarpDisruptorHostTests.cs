using Eve.Macho;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// delay is over (the durable job); it leaves with its item when its time is up; a restart puts it back in space with the state its record gives; and a pilot without
/// the skill it needs cannot drop it.
/// </summary>
public class MobileWarpDisruptorHostTests
{
    private const int SmallMk1 = 12198, Anchoring2 = 11584, Anchoring2Level = 3, Skill2 = 3435, Skill2Level = 3;
    /// <summary>A null-security system (the SDE's security -1.0); a station's system is high-security, where the disruptor is not allowed.</summary>
    private const long NullSecSystem = 30000021;
    private const long AnchoringMs = 120_000;
    private const long TwoDaysMs = 2L * 24 * 60 * 60 * 1000;

    /// <summary>A pilot with a small disruptor in its hold, in space in a null-security system; it has the skills the disruptor needs unless told not to.</summary>
    private static async Task<(ClientSession Session, long Disruptor)> PilotWithDisruptorAsync(Rig rig, bool skilled = true, int typeId = SmallMk1)
    {
        var character = await rig.NewCharacterAsync();
        if (skilled)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new Eve.Skills.CharacterSkill(Anchoring2, Anchoring2Level, 0), new Eve.Skills.CharacterSkill(Skill2, Skill2Level, 0)]);
            await transaction.CommitAsync();
        }
        var granted = (await rig.Ships.GrantAsync(character.CharacterId, typeId, 1, singleton: true))!.Single().After;
        var moved = await rig.Ships.MoveAsync(character.CharacterId, granted.Id, Rig.Station, character.ShipId, CharacterShips.CargoFlag, 1);
        Assert.True(moved is Eve.Ships.ShipChanged, moved.ToString());

        var session = await rig.SessionAsync(character, 1);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Events.Of(session);
        // the pilot flies in a null-security system: the disruptor is allowed there
        session.Set("solarsystemid2", new PyInt(NullSecSystem));
        return (session, granted.Id);
    }

    /// <summary>Every text inside a wrapped error's payload, joined (the refusal's words).</summary>
    private static string Texts(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyWString text => text.Value,
        PyBytes text => System.Text.Encoding.UTF8.GetString(text.Value.Span),
        PyTuple tuple => string.Join("|", tuple.Items.Select(Texts)),
        PyList list => string.Join("|", list.Items.Select(Texts)),
        PyDict dict => string.Join("|", dict.Entries.SelectMany(entry => new[] { Texts(entry.Key), Texts(entry.Value) })),
        PyObjectEx ex => string.Join("|", new[] { Texts(ex.Header) }.Concat(ex.List.Select(Texts)).Concat(ex.Dict.SelectMany(entry => new[] { Texts(entry.Key), Texts(entry.Value) }))),
        PyObject obj => Texts(obj.Args),
        _ => "",
    };

    [PgFact]
    public async Task Mobile_jump_and_scan_units_restore_with_their_own_ranges_and_deadlines()
    {
        foreach (var (name, kind, range, hours) in new[]
        {
            ("Mobile Micro Jump Unit", "mobile_jump_unit", 5000, 48),
            ("Mobile Scan Inhibitor", "mobile_scan_inhibitor", 30000, 1),
        })
        {
            await using var rig = await Rig.CreateAsync();
            var type = (await rig.Statics.TypesInGroupsAsync([name])).Single(t => t.Name == name);
            var (session, id) = await PilotWithDisruptorAsync(rig, typeId: type.TypeId);
            Assert.Equal(id, await rig.Containers.LaunchFromShipAsync(session, id, CancellationToken.None));
            var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(id));
            Assert.Equal(kind, record.Kind);
            Assert.Equal(rig.Now + 60_000, record.ActivateAtMs);
            Assert.Equal(rig.Now + hours * 3_600_000L, record.ExpiresAtMs);
            Assert.False(Assert.Single(rig.Sim.Heard.OfType<SimPlaceDisruptor>()).Active);
            rig.Sim.Heard.Clear();
            rig.Now = record.ActivateAtMs;
            await rig.Containers.RestoreDeployedAsync(record.SolarSystemId);
            var restored = Assert.Single(rig.Sim.Heard.OfType<SimPlaceDisruptor>());
            Assert.True(restored.Active);
            Assert.Equal(range, restored.Range);
            rig.Now = record.ExpiresAtMs;
            await rig.Containers.SweepAsync();
            Assert.Null(await rig.Items.GetAsync(id));
            Assert.Null(await rig.Deployed.GetAsync(id));
        }
    }

    [PgFact]
    public async Task Tractor_moves_a_permitted_wreck_then_collects_its_contents_without_removing_the_wreck()
    {
        await using var rig = await Rig.CreateAsync();
        var type = (await rig.Statics.TypesInGroupsAsync(["Mobile Tractor Unit"])).Single(t => t.Name == "Mobile Tractor Unit");
        var (session, id) = await PilotWithDisruptorAsync(rig, typeId: type.TypeId);
        Assert.Equal(id, await rig.Containers.LaunchFromShipAsync(session, id, CancellationToken.None));
        var unit = (await rig.Deployed.GetAsync(id))!;
        Assert.Equal("mobile_tractor_unit", unit.Kind);
        Assert.Equal(rig.Now + 10_000, unit.ActivateAtMs);
        var owner = session.CharacterId!.Value;
        long wreck, loot;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            wreck = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(26_569, owner, unit.SolarSystemId, CharacterShips.InSpaceFlag, 1, Singleton: true));
            loot = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(34, owner, wreck, CharacterShips.ContainerFlag, 3, Singleton: false));
            await rig.SpaceItems.SaveAsync(connection, transaction, new SpaceItem(wreck, unit.SolarSystemId,
                [unit.Position[0] + 12_000, unit.Position[1], unit.Position[2]], [1, 0, 0], 20, 186,
                unit.ShipId, owner, 0, 0, 0, rig.Now + 600_000));
            await transaction.CommitAsync();
        }
        rig.Now = unit.ActivateAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(wreck, (await rig.Items.GetAsync(loot))!.LocationId);
        for (var cycle = 0; cycle < 4; cycle++)
        {
            rig.Now += 5000;
            await rig.Scheduler.RunDueAsync();
        }
        Assert.Equal(id, (await rig.Items.GetAsync(loot))!.LocationId);
        Assert.NotNull(await rig.Items.GetAsync(wreck));
        Assert.Contains(rig.Sim.Heard, m => m is SimTractorWreck update && update.WreckId == wreck && update.IsEmpty);
    }

    [PgFact]
    public async Task Mobile_depot_anchors_restores_as_a_depot_and_expires_with_its_inventory()
    {
        await using var rig = await Rig.CreateAsync();
        var type = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"])).Single(t => t.Name == "Mobile Depot");
        var (session, id) = await PilotWithDisruptorAsync(rig, typeId: type.TypeId);
        Assert.Equal(id, await rig.Containers.LaunchFromShipAsync(session, id, CancellationToken.None));
        var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(id));
        Assert.Equal("mobile_depot", record.Kind);
        Assert.Equal(rig.Now + 60_000, record.ActivateAtMs);
        Assert.Equal(rig.Now + 30L * 86_400_000, record.ExpiresAtMs);
        Assert.NotNull(await rig.SpaceItems.GetAsync(id));
        Assert.False(await rig.Containers.HasDepotFittingAsync(session, CancellationToken.None));
        rig.Now = record.ActivateAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Contains(rig.Sim.Heard, m => m is SimSetSlimField { FieldName: "component_activate", Value: SimSlimTuple { Items: [SimSlimBool { Value: true }, _] } });
        await rig.Containers.DepotDamageAsync(new SimStructureDamaged(id, 1, false), CancellationToken.None);
        var until = rig.Now + 48L * 3_600_000;
        Assert.Equal(until, (await rig.Deployed.GetAsync(id))!.ReinforcedUntilMs);
        Assert.False(await rig.Containers.HasDepotFittingAsync(session, CancellationToken.None));
        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreAsync(record.SolarSystemId);
        await rig.Containers.RestoreDeployedAsync(record.SolarSystemId);
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimPlaceWreck>(), w => w.WreckId == id);
        Assert.Equal(211, Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>()).Status.State);
        rig.Now = until;
        await rig.Scheduler.RunDueAsync();
        Assert.Contains(rig.Sim.Heard, m => m is SimSetStructureState { Status.State: 212 });
        rig.Now = record.ExpiresAtMs;
        await rig.Containers.SweepAsync();
        Assert.Null(await rig.Items.GetAsync(id));
        Assert.Null(await rig.SpaceItems.GetAsync(id));
        Assert.Null(await rig.Deployed.GetAsync(id));
    }

    [PgFact]
    public async Task A_dropped_disruptor_is_in_space_and_is_anchored_when_its_anchoring_delay_is_over()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, disruptor) = await PilotWithDisruptorAsync(rig);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        var launchedAt = rig.Now;

        var placed = await rig.Containers.LaunchFromShipAsync(session, disruptor, CancellationToken.None);

        Assert.Equal(disruptor, placed);
        var item = (await rig.Items.GetAsync(disruptor))!;
        Assert.Equal(system, (int)item.LocationId);
        Assert.Equal(CharacterShips.InSpaceFlag, item.Flag);
        var ball = Assert.Single(rig.Sim.Heard.OfType<SimPlaceDisruptor>());
        Assert.False(ball.Active, "a disruptor is not anchored when it is dropped");
        Assert.Equal(5_000, ball.Range);
        // dropped at the simulation's point ahead of the ship, with the SDE radius of the type (70 m for the small Mk I)
        Assert.Equal(new[] { 2_500.0, 0.0, 0.0 }, ball.Position.ToArray());
        Assert.Equal(70.0, ball.Radius);
        Assert.Equal(system, ball.SolarSystemId);
        var record = (await rig.Deployed.GetAsync(disruptor))!;
        Assert.Equal("mobile_warp_disruptor", record.Kind);
        Assert.Equal(launchedAt + AnchoringMs, record.ActivateAtMs);

        rig.Sim.Heard.Clear();
        rig.Now += AnchoringMs - 1_000;
        await rig.Scheduler.RunDueAsync();
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimSetDisruptorActive);

        rig.Now += 2_000;
        await rig.Scheduler.RunDueAsync();
        Assert.Contains(rig.Sim.Heard, m => m is SimSetDisruptorActive anchored && anchored.DeployableId == disruptor && anchored.Active);
    }

    [PgFact]
    public async Task A_disruptor_leaves_at_the_sweep_when_its_time_is_up_and_its_item_is_gone()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, disruptor) = await PilotWithDisruptorAsync(rig);
        await rig.Containers.LaunchFromShipAsync(session, disruptor, CancellationToken.None);
        rig.Sim.Heard.Clear();

        // a small Mk I lives two days: still there just before, gone at the sweep after
        rig.Now += TwoDaysMs - 1_000;
        await rig.Containers.SweepAsync();
        Assert.NotNull(await rig.Items.GetAsync(disruptor));
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimRemoveDeployed);

        rig.Now += 2_000;
        await rig.Containers.SweepAsync();
        Assert.Contains(rig.Sim.Heard, m => m is SimRemoveDeployed removed && removed.DeployableId == disruptor);
        Assert.Null(await rig.Items.GetAsync(disruptor));
        Assert.Null(await rig.Deployed.GetAsync(disruptor));
    }

    [PgFact]
    public async Task A_pilot_without_the_skill_its_disruptor_needs_cannot_drop_it_and_it_stays_in_the_hold()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, disruptor) = await PilotWithDisruptorAsync(rig, skilled: false);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Containers.LaunchFromShipAsync(session, disruptor, CancellationToken.None));

        Assert.Contains("requires", Texts(refused.Error.Payload));
        Assert.Equal(CharacterShips.CargoFlag, (await rig.Items.GetAsync(disruptor))!.Flag);
        Assert.Empty(rig.Sim.Heard.OfType<SimPlaceDisruptor>());
    }

    [PgFact]
    public async Task A_disruptor_in_space_comes_back_after_a_restart_unanchored_or_anchored_as_its_record_says()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, disruptor) = await PilotWithDisruptorAsync(rig);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        await rig.Containers.LaunchFromShipAsync(session, disruptor, CancellationToken.None);
        rig.Sim.Heard.Clear();

        // a restart before the anchoring delay is over: put back, not anchored yet
        rig.Now += 1_000;
        await rig.Containers.RestoreDeployedAsync(system);
        var waiting = Assert.Single(rig.Sim.Heard.OfType<SimPlaceDisruptor>());
        Assert.Equal(disruptor, waiting.DeployableId);
        Assert.False(waiting.Active);

        // a restart after it: put back anchored
        rig.Sim.Heard.Clear();
        rig.Now += AnchoringMs;
        await rig.Containers.RestoreDeployedAsync(system);
        var anchored = Assert.Single(rig.Sim.Heard.OfType<SimPlaceDisruptor>());
        Assert.Equal(disruptor, anchored.DeployableId);
        Assert.True(anchored.Active);
    }
}
