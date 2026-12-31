using Eve.Inventory;
using Eve.Macho;
using Eve.Ships;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>A pilot whose ship is destroyed: the wreck and the items, the capsule, and what the client is told and in what order.</summary>
public class PlayerDeathTests
{
    private static readonly double[] Place = [311989835983.1308, -13069154020.916222, 156646308895.76187];
    private static readonly double[] Facing = [0.6159, 0.01306, 0.78769];
    private static readonly SimWreckKind FrigateWreck = new(26506, "Caldari Frigate Wreck", 3117);

    private const int Ibis = 601;

    private static async Task<(Rig Rig, Eve.Characters.Created Character, ClientSession Session)> InSpaceAsync()
    {
        var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync(shipTypeId: Ibis);
        var session = await rig.SessionAsync(character);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Sequence.Of(session);
        return (rig, character, session);
    }

    private static SimDestroyed Destroyed(ClientSession session, long shipId, SimWreckKind? kind) =>
        new((ulong)session.SessionId, shipId, 0, Place, Facing, 47, 0, kind);

    [PgFact]
    public async Task A_failed_death_settlement_does_not_leave_a_connected_pilot_without_a_simulation_ship()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.Space.QueueInsuranceSettlementAsync = (_, _, _, _) => throw new InvalidOperationException("Settlement failed.");

        rig.Sim.Say(Destroyed(session, character.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();

        Assert.True(session.IsClosed);
        Assert.False(rig.Space.IsInSpace(session));
        Assert.Equal(character.ShipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
    }

    [PgFact]
    public async Task A_pilot_whose_ship_is_destroyed_is_in_a_capsule_told_in_the_order_of_the_reference_and_the_wreck_is_put_in_space()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var system = session.GetInt("solarsystemid")!.Value;
        rig.Ships.SalvageRewardRoll = () => 0.99;
        const long lootFleetId = 42;
        rig.Space.FleetIdOfAsync = (character, _) => Task.FromResult<long?>(character == c.CharacterId ? lootFleetId : null);

        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());

        var told = Sequence.Of(session, clear: false);
        // three modules (their item changes come one at a time, in the order the rules did them) and the ship
        Assert.Equal(
            ["OnPodOrCorvetteAssembly", "OnMultiEvent", "OnItemsChanged", "OnItemsChanged", "OnItemsChanged", "OnItemsChanged", "$sessionchange", "OnShipCosmeticsChanged", "OnShipCosmeticsChanged", "OnCurrentShipSkinChange", "OnItemChange"],
            told);

        var capsuleId = session.GetInt("shipid")!.Value;
        Assert.NotEqual(c.ShipId, capsuleId);
        var capsule = (await rig.Items.GetAsync(capsuleId))!;
        Assert.Equal((670, c.CharacterId, (long)system, 0), (capsule.TypeId, capsule.OwnerId, capsule.LocationId, capsule.Flag));
        Assert.Null(await rig.Items.GetAsync(c.ShipId));

        // the simulation is given the capsule where the ship was, then the wreck
        var respawn = rig.Sim.Heard.OfType<SimRespawn>().Single();
        Assert.Equal(((ulong)session.SessionId, capsuleId, 670), (respawn.SessionId, respawn.Ship.ShipId, respawn.Ship.TypeId));
        Assert.Equal(Place, respawn.Position);
        Assert.Equal(Facing, respawn.Direction);
        var wreck = rig.Sim.Heard.OfType<SimPlaceWreck>().Single();
        var wreckItem = (await rig.Items.GetAsync(wreck.WreckId))!;
        var character = (await rig.Characters.GetAsync(c.CharacterId))!;
        Assert.Equal((system, 26506, c.ShipId, 47.0), (wreck.Scene.LocationId, wreckItem.TypeId, wreck.LauncherId, wreck.Radius));
        Assert.Equal(Place, wreck.Position);
        Assert.Equal(new SimCredit(c.CharacterId, character.CorporationId, character.AllianceId ?? 0, character.FactionId ?? 0), wreck.Credit);
        Assert.Equal(lootFleetId, wreck.LootFleetId);
        var heard = rig.Sim.Heard.ToArray();
        Assert.Equal(Array.IndexOf(heard, respawn) + 1, Array.IndexOf(heard, wreck));
        Assert.True(rig.Space.IsInSpace(session));
        // where the wreck lies is kept, for two hours, so that it can be put back when a scene is made again
        // the keeping of the wreck is background work of the sessions: the quiesce above has waited for it
        var kept = await rig.SpaceItems.GetAsync(wreck.WreckId);
        Assert.NotNull(kept);
        Assert.Equal(lootFleetId, kept.LootFleetId);
        Assert.Equal((system, 186, Rig.ClockMs + (long)SpaceContainers.CanLifetime.TotalMilliseconds), (kept!.SolarSystemId, kept.GroupId, kept.ExpiresAtMs));
        var rewards = await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(wreck.WreckId);
        Assert.NotNull(rewards);
        Assert.NotEmpty(rewards!);
        Assert.All(rewards!, reward => Assert.Equal("Salvaged Materials", rig.Statics.GroupName(rig.Statics.Type(reward.TypeId)!.GroupId)));
    }

    [PgFact]
    public async Task Losing_a_ship_keeps_the_ballpark_and_inventory_manager_but_retires_the_destroyed_hull_inventory()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.Registry.Register(rig.Inventory);
        var ballpark = Assert.Single(session.BoundOids);
        var inventory = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "invbroker", "MachoBindObject",
            [Py.Tuple(InventoryWire.Id(session.GetInt("solarsystemid")!.Value), new PyInt(5)),
                Py.Tuple(new PyStr("GetInventoryFromId"), Py.Tuple(InventoryWire.Id(c.ShipId), new PyInt(0)), PyNone.Instance)]));
        var manager = Rig.OidOf(inventory.Items[0]);
        var oldHull = Rig.OidOf(inventory.Items[1]);
        Events.Of(session);

        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();

        var disconnect = Assert.Single(Events.Of(session), e => e.Name == "OnMachoObjectDisconnect");
        Assert.Equal(oldHull, JsSemantics.StringValue(disconnect.Args[0]));
        Assert.Null(rig.Registry.Lookup(oldHull, session));
        var capsule = session.GetInt("shipid")!.Value;
        Assert.NotEqual(c.ShipId, capsule);
        await rig.WireCallAsync(session, "beyonce", "UpdateStateRequest", [], ballpark);
        Assert.Contains(new SimUpdateState((ulong)session.SessionId), rig.Sim.Heard);
        var capsuleInventory = await rig.WireCallAsync(session, "invbroker", "GetInventoryFromId",
            [InventoryWire.Id(capsule), new PyInt(0)], manager);
        Assert.IsType<PyPackedRow>(await rig.WireCallAsync(session, "invbroker", "GetSelfInvItem", [], Rig.OidOf(capsuleInventory)));
    }

    [PgFact]
    public async Task What_the_client_is_told_of_the_items_is_the_moves_into_the_wreck_and_the_destruction_of_the_rest_and_the_ship()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var fitted = (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).OrderBy(i => i.Id).ToList();

        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Count(e => e.Name == "OnItemsChanged") == 4);
        var wreckId = rig.Sim.Heard.OfType<SimPlaceWreck>().Single().WreckId;

        var changes = Events.Of(session).Where(e => e.Name == "OnItemsChanged").ToList();
        Assert.Equal(4, changes.Count);
        var rows = changes.Select(e => (Row: (PyPackedRow)((PyList)e.Args[0]).Items.Single(), From: ((PyDict)e.Args[1]).Entries.ToDictionary(x => Events.Number(x.Key), x => Events.Number(x.Value)))).ToList();
        // each of the ship's modules once, then the ship itself, in the junkyard
        Assert.Equal(fitted.Select(i => i.Id).Order(), rows.Take(3).Select(r => Events.Number(r.Row.Values[0])).Order());
        foreach (var (row, from) in rows.Take(3))
        {
            var location = Events.Number(row.Values[3]);
            var flag = Events.Number(row.Values[4]);
            Assert.Equal(c.ShipId, from[3]);
            if (location == wreckId)
            {
                Assert.Equal((long)ItemFlags.Hangar, flag);
                Assert.True(from.ContainsKey(4));
            }
            else
            {
                Assert.Equal(6L, location);
                Assert.False(from.ContainsKey(4));
            }
        }
        var ship = rows[3];
        Assert.Equal((c.ShipId, 6L), (Events.Number(ship.Row.Values[0]), Events.Number(ship.Row.Values[3])));
        Assert.Equal((long)session.GetInt("solarsystemid")!.Value, ship.From[3]);
    }

    [PgFact]
    public async Task The_client_is_told_which_capsule_it_is_in_and_the_capsule_has_no_undocking_protection_to_end()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());
        // the client is told the assembly after the wreck is placed: the test waits for that notice
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => e.Name == "OnPodOrCorvetteAssembly"));
        var assembly = Events.Of(session).Single(e => e.Name == "OnPodOrCorvetteAssembly");
        Assert.Equal(("charid", session.GetInt("shipid"), 670L), (assembly.IdType, Events.Number(assembly.Args[0]), Events.Number(assembly.Args[1])));

        // the first thing the capsule does does not end a protection it never had
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.Stop, 0));
        await Task.Delay(200);
        Assert.DoesNotContain("OnInvulnCancelled", Sequence.Of(session));
    }

    /// <summary>What the wreck is told to be: empty when nothing of the ship was moved into it.</summary>
    [PgFact]
    public async Task A_wreck_is_empty_when_nothing_dropped_into_it_and_not_when_something_did()
    {
        // a ship with nothing in it
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            foreach (var module in await rig.Items.InLocationAsync(c.ShipId, c.CharacterId))
            {
                await rig.Items.DeleteAsync(connection, transaction, module.Id);
            }
            await transaction.CommitAsync();
        }
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());
        Assert.True(rig.Sim.Heard.OfType<SimPlaceWreck>().Single().IsEmpty);

        // a ship with something in its hold that the seed of its death drops
        var (rig2, c2, session2) = await InSpaceAsync();
        await using var _2 = rig2;
        var seed = $"ship:{c2.ShipId}:{Rig.ClockMs}";
        long item = 0;
        for (var tries = 0; tries < 200 && (item == 0 || !DeathOutcome.HashToDrop(seed, item, 0)); tries++)
        {
            item = await rig2.GiveCargoAsync(c2.CharacterId, c2.ShipId);
        }
        Assert.True(DeathOutcome.HashToDrop(seed, item, 0));
        rig2.Sim.Say(Destroyed(session2, c2.ShipId, FrigateWreck));
        await rig2.Space.QuiesceAsync();
        await Rig.UntilAsync(() => rig2.Sim.Heard.OfType<SimPlaceWreck>().Any());
        Assert.False(rig2.Sim.Heard.OfType<SimPlaceWreck>().Single().IsEmpty);
    }

    [PgFact]
    public async Task A_ship_the_simulation_destroys_twice_or_that_is_not_the_pilots_any_more_is_not_destroyed_again()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());
        var capsule = session.GetInt("shipid")!.Value;

        // the old ship's death again: the pilot is in the capsule and nothing more happens
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        Assert.Equal(capsule, session.GetInt("shipid"));
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        Assert.Single(rig.Sim.Heard.OfType<SimRespawn>());
    }

    [PgFact]
    public async Task With_no_kind_of_wreck_nothing_is_left_and_everything_the_ship_held_is_destroyed()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.Sim.Say(Destroyed(session, c.ShipId, null));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimRespawn>().Any());
        Assert.Empty(rig.Sim.Heard.OfType<SimPlaceWreck>());
        Assert.DoesNotContain("OnItemChange", Sequence.Of(session));
    }

    [PgFact]
    public async Task A_pilot_the_simulation_will_not_give_a_capsule_is_not_in_space_and_its_death_is_still_done()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.Sim.RespawnAnswer = "NOT_DESTROYED 1";
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => session.GetInt("shipid") != c.ShipId);
        var recoveredCapsule = await rig.Items.GetAsync(session.GetInt("shipid")!.Value);
        Assert.Equal((Rig.Station, Eve.Inventory.ItemFlags.Hangar, Eve.Ships.CharacterShips.CapsuleTypeId),
            (recoveredCapsule!.LocationId, recoveredCapsule.Flag, recoveredCapsule.TypeId));
        Assert.False(rig.Space.IsInSpace(session));
        Assert.Empty(session.BoundOids);
        Assert.Contains(rig.Log, line => line.Contains("did not take the capsule"));
        Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave => leave.SessionId == (ulong)session.SessionId);
    }

    [PgFact]
    public async Task The_wreck_of_a_destroyed_ship_is_kept_in_space_with_the_death_even_when_the_simulation_refuses_the_capsule()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var system = session.GetInt("solarsystemid")!.Value;
        rig.Sim.RespawnAnswer = "NOT_DESTROYED 1";
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => session.GetInt("shipid") != c.ShipId);

        Assert.Empty(rig.Sim.Heard.OfType<SimPlaceWreck>());
        var wreck = Assert.Single(await rig.Items.InLocationAsync(system, c.CharacterId), item => item.TypeId == FrigateWreck.TypeId);
        // the wreck and what it holds are items of the death; its place is kept by the same commit so that a scene restores it
        var kept = await rig.SpaceItems.GetAsync(wreck.Id);
        Assert.NotNull(kept);
        Assert.Equal((system, 186, c.ShipId, Rig.ClockMs + (long)SpaceContainers.CanLifetime.TotalMilliseconds),
            (kept!.SolarSystemId, kept.GroupId, kept.LauncherId, kept.ExpiresAtMs));
        Assert.Equal(Place, kept.Position);
        Assert.Equal(c.CharacterId, kept.CharacterId);
    }

    [PgFact]
    public async Task A_session_that_closes_between_the_death_and_the_capsule_is_taken_out_of_the_ballpark()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        // the simulation is slow to answer: the death is being told when the client goes away
        var gate = new TaskCompletionSource();
        rig.Sim.RespawnGate = gate;
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        // the death waits for the answer on the gate: it is not awaited before the gate is opened
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimRespawn>().Any());
        session.Close();
        gate.SetResult();
        await rig.Space.QuiesceAsync();
        Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave => leave.SessionId == (ulong)session.SessionId);
    }

    [PgFact]
    public async Task Bound_ship_self_destruct_is_durable_duplicate_safe_and_abortable()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var bound = await rig.BindShipInSpaceAsync(session);
        var wrongShip = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "SelfDestruct", bound, new PyLong(character.ShipId + 1)));
        Assert.Equal("CustomNotify", wrongShip.Error.UserErrorMessage);
        Assert.Null(await rig.Scheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, $"self-destruct:{character.ShipId}"));

        Assert.Equal(PyNone.Instance, await rig.ShipCallAsync(session, "SelfDestruct", bound, new PyLong(character.ShipId)));
        var key = $"self-destruct:{character.ShipId}";
        var job = Assert.IsType<Eve.Scheduler.JobInfo>(await rig.Scheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key));
        Assert.Equal("pending", job.State);
        Assert.Equal(rig.Now + 120_000, job.RunAtMs);
        await using var restartedScheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        rig.Space.TimedActions = restartedScheduler;
        var restored = await restartedScheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key);
        Assert.Equal(job.RunAtMs, restored?.RunAtMs);
        await rig.Space.RefreshSelfDestructCountdownAsync(session, CancellationToken.None);
        Assert.Equal(new SimSetSlimField(character.ShipId, "selfDestructTime", new SimSlimInt(116444736000000000L + job.RunAtMs * 10_000L)),
            rig.Sim.Heard.OfType<SimSetSlimField>().Last());
        Assert.Equal(PyNone.Instance, await rig.ShipCallAsync(session, "SelfDestruct", bound, new PyLong(character.ShipId)));
        Assert.Equal(job.RunAtMs, (await restartedScheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key))?.RunAtMs);
        Assert.Empty(rig.Sim.Heard.OfType<SimDestroy>());

        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        Assert.NotEmpty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", bound)).Items);

        Assert.Equal(PyNone.Instance, await rig.ShipCallAsync(session, "AbortSelfDestruct", bound, new PyLong(character.ShipId)));
        rig.Space.TimedActions = rig.Scheduler;
        Assert.Null(await rig.Scheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key));
        Assert.Equal(new SimSetSlimField(character.ShipId, "selfDestructTime", new SimSlimNone()), rig.Sim.Heard.OfType<SimSetSlimField>().Last());
        Assert.Empty(rig.Sim.Heard.OfType<SimDestroy>());
    }

    [PgFact]
    public async Task Leaving_the_character_session_cancels_a_bound_ship_self_destruct_countdown()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var bound = await rig.BindShipInSpaceAsync(session);
        await rig.ShipCallAsync(session, "SelfDestruct", bound, new PyLong(character.ShipId));
        var key = $"self-destruct:{character.ShipId}";
        Assert.NotNull(await rig.Scheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key));

        await rig.Space.OnCharacterLeavingAsync(session, character.CharacterId, CancellationToken.None);
        await rig.Space.QuiesceAsync();

        Assert.Null(await rig.Scheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key));
        Assert.Equal(new SimSetSlimField(character.ShipId, "selfDestructTime", new SimSlimNone()), rig.Sim.Heard.OfType<SimSetSlimField>().Last());
        Assert.Empty(rig.Sim.Heard.OfType<SimDestroy>());
    }

    [PgFact]
    public async Task Disconnecting_cancels_a_bound_ship_self_destruct_countdown()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var bound = await rig.BindShipInSpaceAsync(session);
        await rig.ShipCallAsync(session, "SelfDestruct", bound, new PyLong(character.ShipId));
        var key = $"self-destruct:{character.ShipId}";
        Assert.NotNull(await rig.Scheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key));

        session.Close();
        await rig.Space.QuiesceAsync();

        Assert.Null(await rig.Scheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key));
        Assert.Equal(new SimSetSlimField(character.ShipId, "selfDestructTime", new SimSlimNone()), rig.Sim.Heard.OfType<SimSetSlimField>().Last());
        Assert.Empty(rig.Sim.Heard.OfType<SimDestroy>());
    }

    [PgFact]
    public async Task Overdue_self_destruct_survives_a_runner_with_no_restored_pilot()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var bound = await rig.BindShipInSpaceAsync(session);
        await rig.ShipCallAsync(session, "SelfDestruct", bound, new PyLong(character.ShipId));
        using var emptySpace = new SpaceSessions(new FakeSim(), rig.Ships, rig.Statics, rig.Stations, rig.Systems, () => rig.Now);
        await using var restarted = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        restarted.Register(SpaceSessions.ShipSelfDestructJobKind, emptySpace.CompleteShipSelfDestructAsync);
        rig.Now += 120_000;
        var deadline = rig.Now;
        Assert.Equal(1, await restarted.RunDueAsync());
        var key = $"self-destruct:{character.ShipId}";
        var pending = Assert.IsType<Eve.Scheduler.JobInfo>(await restarted.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key));
        Assert.True(pending.RunAtMs > deadline);
        Assert.Empty(rig.Sim.Heard.OfType<SimDestroy>());
        await rig.Space.RefreshSelfDestructCountdownAsync(session, CancellationToken.None);
        Assert.Equal(new SimSlimInt(Py.FileTimeFromUnixMs(deadline)), rig.Sim.Heard.OfType<SimSetSlimField>().Last().Value);

        rig.Now = pending.RunAtMs;
        var completing = rig.Scheduler.RunDueAsync();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDestroy>().Any());
        rig.Sim.Say(Destroyed(session, character.ShipId, FrigateWreck));
        await completing;
        Assert.Null(await restarted.FindAsync(SpaceSessions.ShipSelfDestructJobKind, key));
        Assert.Null(await rig.Items.GetAsync(character.ShipId));
    }

    [PgFact]
    public async Task Bound_ship_self_destruct_runs_the_existing_death_settlement_after_its_persisted_deadline()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var bound = await rig.BindShipInSpaceAsync(session);
        await rig.ShipCallAsync(session, "SelfDestruct", bound, new PyLong(character.ShipId));
        Assert.Empty(rig.Sim.Heard.OfType<SimDestroy>());
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());

        rig.Now += 120_000;
        var running = rig.Scheduler.RunDueAsync();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDestroy>().Any());
        Assert.Equal(character.ShipId, rig.Sim.Heard.OfType<SimDestroy>().Single().ShipId);
        rig.Sim.Say(Destroyed(session, character.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        Assert.Equal(1, await running);
        await Rig.UntilAsync(() => session.GetInt("shipid") != character.ShipId);
        Assert.Null(await rig.Scheduler.FindAsync(SpaceSessions.ShipSelfDestructJobKind, $"self-destruct:{character.ShipId}"));
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
    }

    [PgFact]
    public async Task Self_destruction_asks_the_simulation_and_answers_with_the_wreck_and_the_capsule_when_the_death_is_done()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;

        var asked = rig.Space.SelfDestructAsync(session, CancellationToken.None);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDestroy>().Any());
        Assert.Equal(c.ShipId, rig.Sim.Heard.OfType<SimDestroy>().Single().ShipId);
        Assert.False(asked.IsCompleted);
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();

        var done = (await asked)!;
        Assert.Equal(c.ShipId, done.ShipId);
        // the answer comes before the session takes the capsule as its ship: the test waits for that, or it reads the frigate's id
        await Rig.UntilAsync(() => session.GetInt("shipid") != c.ShipId);
        Assert.Equal(new SelfDestructPart("Capsule", "Capsule", session.GetInt("shipid")), done.Now);
        Assert.Equal(new SelfDestructPart("Wreck", "Caldari Frigate Wreck", rig.Sim.Heard.OfType<SimPlaceWreck>().Single().WreckId), done.Left);
    }

    [PgFact]
    public async Task A_pilot_who_is_not_in_space_cannot_self_destruct()
    {
        var rig = await Rig.CreateAsync();
        await using var _ = rig;
        var docked = await rig.SessionAsync(await rig.NewCharacterAsync("Docked One", 2), 2);
        Assert.Null(await rig.Space.SelfDestructAsync(docked, CancellationToken.None));
        Assert.Empty(rig.Sim.Heard.OfType<SimDestroy>());
    }

    private static async Task<(Rig Rig, Eve.Characters.Created Character, ClientSession Session, long CapsuleId)> InCapsuleAsync()
    {
        var (rig, c, session) = await InSpaceAsync();
        rig.Sim.Say(Destroyed(session, c.ShipId, FrigateWreck));
        await rig.Space.QuiesceAsync();
        // The wreck is transferred before the capsule session and its final notification are published.
        await Rig.UntilAsync(() =>
            rig.Sim.Heard.OfType<SimPlaceWreck>().Any() &&
            session.GetInt("shipid") is { } currentShip && currentShip != c.ShipId &&
            Sequence.Of(session, clear: false).LastOrDefault() == "OnItemChange");
        var capsule = session.GetInt("shipid")!.Value;
        Assert.NotEqual(c.ShipId, capsule);
        rig.Sim.Heard.Clear();
        Sequence.Of(session);
        return (rig, c, session, capsule);
    }

    [PgFact]
    public async Task A_pilot_whose_capsule_is_destroyed_wakes_at_its_home_station_in_a_rookie_ship_told_as_the_reference_tells_it_and_the_corpse_is_put_in_space()
    {
        var (rig, c, session, capsule) = await InCapsuleAsync();
        await using var _ = rig;
        var system = session.GetInt("solarsystemid")!.Value;
        var character = (await rig.Characters.GetAsync(c.CharacterId))!;

        var logStart = rig.Log.Count;
        rig.Sim.Say(Destroyed(session, capsule, null));
        await rig.Space.QuiesceAsync();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!rig.Sim.Heard.OfType<SimPlaceWreck>().Any() && rig.Log.Count == logStart && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(rig.Sim.Heard.OfType<SimPlaceWreck>().Any(), $"the pod corpse was not placed: {string.Join(Environment.NewLine, rig.Log.Skip(logStart))}");

        Assert.Equal(["OnPlayerPodDeath", "OnPodKilled", "OnItemChange", "$sessionchange", "OnItemChange", "OnItemChange", "OnCfgDataChanged"],
            Sequence.Of(session, clear: false));
        var woke = (await rig.Characters.GetAsync(c.CharacterId))!;
        var ship = (await rig.Items.GetAsync(woke.ShipId!.Value))!;
        Assert.Equal((Rig.Cockroach, Rig.Station, ItemFlags.Hangar), (ship.TypeId, ship.LocationId, ship.Flag));
        Assert.Equal((Rig.Station, ship.Id), (session.GetInt("stationid"), session.GetInt("shipid")));
        Assert.Equal(Rig.Station, session.GetInt("locationid"));
        Assert.Null(session.GetInt("solarsystemid"));
        Assert.False(rig.Space.IsInSpace(session));
        Assert.Null(await rig.Items.GetAsync(capsule));

        var changes = Sequence.LastChange(session);
        Assert.Contains(changes, change => change.Name == "shipid" && Equals(change.New, new PyLong(ship.Id)) && Equals(change.Old, new PyLong(capsule)));

        var notices = Events.Of(session);
        Assert.Empty(notices[0].Args);
        Assert.Equal(capsule, Events.Number(Assert.Single(notices[1].Args)));
        var shipRow = Assert.IsType<PyPackedRow>(notices[2].Args[0]);
        Assert.Equal((ship.Id, (long)ship.TypeId, (long)c.CharacterId, (long)Rig.Station, (long)ItemFlags.Hangar),
            (Events.Number(shipRow.Values[0]), Events.Number(shipRow.Values[1]), Events.Number(shipRow.Values[2]),
                Events.Number(shipRow.Values[3]), Events.Number(shipRow.Values[4])));
        Assert.Equal([(3L, 0L)], Assert.IsType<PyDict>(notices[2].Args[1]).Entries
            .Select(entry => (Events.Number(entry.Key), Events.Number(entry.Value))));
        var events = notices.Skip(3).ToArray();
        var corpseRow = (PyPackedRow)events[0].Args[0];
        Assert.Equal((25L, (long)c.CharacterId, (long)system, 0L, 14L, 2L), (Events.Number(corpseRow.Values[1]), Events.Number(corpseRow.Values[2]), Events.Number(corpseRow.Values[3]), Events.Number(corpseRow.Values[4]), Events.Number(corpseRow.Values[6]), Events.Number(corpseRow.Values[7])));
        Assert.Equal([(3L, 0L)], ((PyDict)events[0].Args[1]).Entries.Select(e => (Events.Number(e.Key), Events.Number(e.Value))));
        var capsuleRow = (PyPackedRow)events[1].Args[0];
        Assert.Equal((capsule, 6L), (Events.Number(capsuleRow.Values[0]), Events.Number(capsuleRow.Values[3])));
        Assert.Equal([(3L, (long)system)], ((PyDict)events[1].Args[1]).Entries.Select(e => (Events.Number(e.Key), Events.Number(e.Value))));
        Assert.Equal(("charid", "evelocations"), (events[2].IdType, JsSemantics.StringValue(events[2].Args[0])));
        var location = ((PyList)events[2].Args[1]).Items;
        Assert.Equal((capsule, "Capsule", (long)system), (Events.Number(location[0]), Assert.IsType<PyWString>(location[1]).Value, Events.Number(location[2])));

        // the simulation is told to let go of the session and to put the corpse where the capsule was
        Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave => leave.SessionId == (ulong)session.SessionId);
        var corpse = rig.Sim.Heard.OfType<SimPlaceWreck>().Single();
        Assert.Equal((14, 25, character.Name, system), (corpse.GroupId, corpse.Kind.TypeId, corpse.Kind.Name, corpse.Scene.LocationId));
        Assert.Equal(Place, corpse.Position);
        Assert.Equal(Facing, corpse.Direction);
        Assert.Equal(new SimCredit(c.CharacterId, 0, 0, 0), corpse.Credit);
        Assert.Equal(1.0, corpse.Radius);
        Assert.True(corpse.Kind.GraphicId > 0, "the corpse has the graphic of its type");
        var item = (await rig.Items.GetAsync(corpse.WreckId))!;
        Assert.Equal((25, character.Name), (item.TypeId, item.CustomName));
    }

    [PgFact]
    public async Task A_destroyed_capsule_wakes_in_its_upwell_home_and_can_undock_again()
    {
        var (rig, c, session, capsule) = await InCapsuleAsync();
        await using var _ = rig;
        const long structure = 1_000_000_000_123;
        var character = (await rig.Characters.GetAsync(c.CharacterId))!;
        var home = new HomePlace(structure, character.SolarSystemId, character.ConstellationId, character.RegionId, IsStructure: true);
        Assert.Equal(Eve.Characters.HomeStationChangeResult.Changed,
            await rig.Characters.TryChangeHomeStationAsync(c.CharacterId, structure, false, DateTime.UtcNow.ToFileTimeUtc()));
        rig.Space.ResolvePodHomeAsync = (pilot, _) => ValueTask.FromResult<HomePlace?>(pilot.HomeStationId == structure ? home : null);

        rig.Sim.Say(Destroyed(session, capsule, null));
        await rig.Space.QuiesceAsync();

        var woke = (await rig.Characters.GetAsync(c.CharacterId))!;
        var ship = (await rig.Items.GetAsync(woke.ShipId!.Value))!;
        Assert.Equal((character.StationId, (long?)structure, structure), (woke.StationId, woke.StructureId, ship.LocationId));
        Assert.Equal(ItemFlags.Hangar, ship.Flag);
        Assert.Null(await rig.Items.GetAsync(capsule));
        Assert.Null(session.GetInt("stationid"));
        Assert.Null(session.GetInt("stationid2"));
        Assert.Equal(structure, session.GetInt("structureid"));
        Assert.Equal(home.SolarSystemId, session.GetInt("locationid"));
        Assert.Equal(ship.Id, session.GetInt("shipid"));
        await rig.Space.UndockStructureAsync(session, structure, ship.Id, CancellationToken.None);
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Null(session.GetInt("structureid"));
        Assert.Null((await rig.Characters.GetAsync(c.CharacterId))!.StructureId);
    }

    [PgFact]
    public async Task Self_destruction_in_a_capsule_answers_with_the_corpse_and_the_new_ship()
    {
        var (rig, c, session, capsule) = await InCapsuleAsync();
        await using var _ = rig;

        var asked = rig.Space.SelfDestructAsync(session, CancellationToken.None);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDestroy>().Any());
        Assert.Equal(capsule, rig.Sim.Heard.OfType<SimDestroy>().Single().ShipId);
        rig.Sim.Say(Destroyed(session, capsule, null));
        await rig.Space.QuiesceAsync();

        var done = (await asked)!;
        var woke = (await rig.Characters.GetAsync(c.CharacterId))!;
        var name = woke.Name;
        Assert.Equal(capsule, done.ShipId);
        Assert.Equal(new SelfDestructPart("Corpse", name, rig.Sim.Heard.OfType<SimPlaceWreck>().Single().WreckId), done.Left);
        Assert.Equal(new SelfDestructPart("Ship", "Cockroach", woke.ShipId), done.Now);
    }

    [PgFact]
    public async Task A_capsule_the_clone_of_which_has_no_rookie_ship_leaves_the_pilot_out_of_space_with_what_happened_said_in_the_log()
    {
        var (rig, c, session, capsule) = await InCapsuleAsync();
        await using var _ = rig;
        rig.Space.RookieShipOfRace = _ => null;

        rig.Sim.Say(Destroyed(session, capsule, null));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => !rig.Space.IsInSpace(session));
        Assert.Contains(rig.Log, line => line.Contains("no rookie ship"));
        Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave => leave.SessionId == (ulong)session.SessionId);
        Assert.Empty(rig.Sim.Heard.OfType<SimPlaceWreck>());
    }

    [PgFact]
    public async Task A_destroyed_capsule_has_its_kill_report_event_published_with_its_death()
    {
        var (rig, c, session, capsule) = await InCapsuleAsync();
        await using var _ = rig;
        await rig.UseBusAsync();

        var destroyedAt = rig.Now - 2_000;
        var destroyed = new SimDestroyed((ulong)session.SessionId, capsule, 0, Place, Facing, 47, 0, null)
        {
            OccurredAtFiletime = Py.FileTimeFromUnixMs(destroyedAt),
        };
        rig.Sim.Say(destroyed);
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => !rig.Space.IsInSpace(session));
        await rig.Bus!.PumpAsync();

        var announced = Assert.Single(rig.Announced, e => e.Topic == ShipKillmailEvent.Topic);
        var kill = System.Text.Json.JsonSerializer.Deserialize<ShipKillmailEvent>(announced.Json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal((c.CharacterId, capsule, 670), (kill.CharacterId, kill.ShipId, kill.ShipTypeId));
        Assert.Equal(destroyedAt, kill.OccurredAtMs);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_offline_active_capsule_is_settled_once_even_after_host_restart(bool restart)
    {
        var (rig, character, session, capsule) = await InCapsuleAsync();
        await using var _ = rig;
        await rig.UseBusAsync();
        const int implantType = 13166;
        long implantId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            implantId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(implantType, character.CharacterId, character.CharacterId, PilotAugmentations.ImplantFlag, 1, true));
            await transaction.CommitAsync();
        }
        var system = checked((int)session.GetInt("solarsystemid")!.Value);
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, rig.Now + 60_000, 0, 0, Eve.Crimewatch.Flag.None, 0, system));
        session.Close();
        await rig.Space.QuiesceAsync();
        Assert.Equal(SpaceItemKind.CombatLogoffShip, (await rig.SpaceItems.GetAsync(capsule))?.Kind);

        var sim = restart ? new FakeSim() : rig.Sim;
        using var restarted = restart ? new SpaceSessions(sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems,
            () => rig.Now, spaceItems: rig.SpaceItems) { RookieShipOfRace = rig.Space.RookieShipOfRace, Events = rig.RestartBus() } : null;
        var space = restarted ?? rig.Space;
        if (restart)
            rig.Space.Dispose();

        var destroyed = Destroyed(session, capsule, null) with { SessionId = (1UL << 61) + 1 };
        sim.Deliver(destroyed);
        sim.Deliver(destroyed);
        await space.QuiesceAsync();
        await rig.Bus!.PumpAsync();

        var woke = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(character.CharacterId));
        Assert.NotEqual(capsule, woke.Ship.Id);
        Assert.Equal((Rig.Station, ItemFlags.Hangar), (woke.Ship.LocationId, woke.Ship.Flag));
        Assert.Null(await rig.Items.GetAsync(capsule));
        Assert.Null(await rig.SpaceItems.GetAsync(capsule));
        Assert.Null(await rig.Items.GetAsync(implantId));
        var corpse = Assert.Single(sim.Heard.OfType<SimPlaceWreck>());
        Assert.Equal(14, corpse.GroupId);
        Assert.NotNull(await rig.Items.GetAsync(corpse.WreckId));
        Assert.NotNull(await rig.SpaceItems.GetAsync(corpse.WreckId));
        var report = Assert.Single(rig.Announced, e => e.Topic == ShipKillmailEvent.Topic);
        var kill = System.Text.Json.JsonSerializer.Deserialize<ShipKillmailEvent>(report.Json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal(capsule, kill.ShipId);
        Assert.Equal(implantType, Assert.Single(kill.Items!).TypeId);
    }

    [PgFact]
    public async Task A_capsule_corpse_is_restored_when_no_placement_write_ran_after_death()
    {
        var (rig, _, session, capsule) = await InCapsuleAsync();
        await using var dispose = rig;
        var system = checked((int)session.GetInt("solarsystemid")!.Value);
        rig.Containers.Dispose();

        rig.Sim.Deliver(Destroyed(session, capsule, null));
        await rig.Space.QuiesceAsync();
        var corpse = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        var expiration = rig.Now + (long)SpaceContainers.CanLifetime.TotalMilliseconds;
        Assert.Equal(expiration, (await rig.SpaceItems.GetAsync(corpse.WreckId))?.ExpiresAtMs);
        rig.Space.Dispose();

        var sim = new FakeSim();
        using var restarted = new SpaceSessions(sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems,
            () => rig.Now, spaceItems: rig.SpaceItems);
        using var containers = new SpaceContainers(sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, restarted, () => rig.Now);
        await containers.RestoreAsync(system);
        await containers.RestoreAsync(system);

        // the wreck of the ship the pilot lost before its capsule comes back as well
        var restored = Assert.Single(sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.WreckId == corpse.WreckId);
        Assert.Equal((corpse.WreckId, corpse.GroupId, corpse.Kind), (restored.WreckId, restored.GroupId, restored.Kind));
        Assert.Equal(Place, restored.Position);
        Assert.Equal(Facing, restored.Direction);
        Assert.Equal(expiration, (await rig.SpaceItems.GetAsync(corpse.WreckId))?.ExpiresAtMs);
    }

    [PgFact]
    public async Task A_pod_shot_dead_by_another_pilot_carries_destroyed_implants_in_its_loss_record()
    {
        var (rig, c, session, capsule) = await InCapsuleAsync();
        await using var _ = rig;
        const int implantType = 13166; // Inherent Implants 'Lancer' Gunnery RF-903 in pinned SDE 3396210.
        await rig.Statics.EnsureTypesAsync([implantType]);
        long implantId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            implantId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(implantType, c.CharacterId, c.CharacterId, PilotAugmentations.ImplantFlag, 1, true));
            await transaction.CommitAsync();
        }
        var killer = await rig.NewCharacterAsync("Pod Killer", 2, Ibis);
        var killerSession = await rig.SessionAsync(killer, 2);
        var oid = await rig.BindShipAsync(killerSession);
        await rig.ShipCallAsync(killerSession, "Undock", oid, new PyLong(killerSession.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(killerSession);
        Events.Of(killerSession);
        var pods = new List<PodLoss>();
        var ships = new List<ShipLoss>();
        rig.Space.PodLost += pods.Add;
        rig.Space.ShipLost += ships.Add;

        var system = (int)session.GetInt("solarsystemid")!.Value;
        rig.Sim.Say(new SimDestroyed((ulong)session.SessionId, capsule, 0, Place, Facing, 47, killerSession.GetInt("shipid")!.Value, null));
        await Rig.UntilAsync(() => pods.Count == 1);
        await rig.Space.QuiesceAsync(); // the loss is raised before the last notifications of the death are sent

        var loss = Assert.Single(pods);
        Assert.Equal((c.CharacterId, capsule, system, ShipLossCause.Player, killer.CharacterId),
            (loss.CharacterId, loss.CapsuleId, loss.SolarSystemId, loss.Cause, loss.KillerCharacterId));
        Assert.Equal([new ShipLossItem(implantType, 1)], loss.Contents);
        Assert.Null(await rig.Items.GetAsync(implantId));
        var notifications = Events.Of(session);
        Assert.Equal("OnJumpCloneCacheInvalidated", notifications.Last().Name);
        Assert.Empty(notifications.Last().Args);
        Assert.Empty(ships);
    }
}
