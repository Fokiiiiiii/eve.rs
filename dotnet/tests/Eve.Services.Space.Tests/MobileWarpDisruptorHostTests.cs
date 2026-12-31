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
    internal static async Task RejectFirstShieldUpdateAsync(Rig rig, string schema, string table)
    {
        await using var command = rig.Source.CreateCommand($"""
            CREATE SEQUENCE {schema}.shield_write_attempt;
            CREATE FUNCTION {schema}.reject_first_shield_update() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                IF nextval('{schema}.shield_write_attempt') = 1 THEN
                    RAISE EXCEPTION 'retry the shield write' USING ERRCODE = '40001';
                END IF;
                RETURN NEW;
            END;
            $body$;
            CREATE TRIGGER reject_first_shield_update BEFORE UPDATE ON {schema}.{table}
                FOR EACH ROW EXECUTE FUNCTION {schema}.reject_first_shield_update();
            """);
        await command.ExecuteNonQueryAsync();
    }

    private const int SmallMk1 = 12198, Anchoring2 = 11584, Anchoring2Level = 3, Skill2 = 3435, Skill2Level = 3;
    /// <summary>A null-security system (the SDE's security -1.0); a station's system is high-security, where the disruptor is not allowed.</summary>
    private const long NullSecSystem = 30000021;
    private const long AnchoringMs = 120_000;
    private const long TwoDaysMs = 2L * 24 * 60 * 60 * 1000;

    /// <summary>A pilot with a small disruptor in its hold, in space in a null-security system; it has the skills the disruptor needs unless told not to.</summary>
    private static async Task<(ClientSession Session, long Disruptor)> PilotWithDisruptorAsync(
        Rig rig, bool skilled = true, int typeId = SmallMk1, int anchoringLevel = Anchoring2Level)
    {
        var character = await rig.NewCharacterAsync();
        if (skilled)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new Eve.Skills.CharacterSkill(Anchoring2, anchoringLevel, 0), new Eve.Skills.CharacterSkill(Skill2, Skill2Level, 0)]);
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

    [Fact]
    public async Task Shield_depletion_retries_the_same_write_after_a_timeout()
    {
        var attempts = 0;
        var messages = new List<string>();
        await StructureDamagePersistence.RetryBoundaryAsync(42, () => ++attempts == 1
            ? Task.FromException(new TimeoutException("The first write timed out."))
            : Task.CompletedTask, messages.Add).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, attempts);
        Assert.Single(messages);
    }

    [Fact]
    public async Task A_structure_waiting_for_a_retry_does_not_block_other_structures()
    {
        var sim = new FakeSim();
        var retryScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var same = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var different = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        _ = new Eve.Host.MercenaryDens.OrbitalHits(sim, _ => true, hit =>
        {
            if (hit.StructureId == 43)
                different.SetResult();
            else if (hit.Depleted == 1)
                return StructureDamagePersistence.RetryBoundaryAsync(42, () =>
                    ++attempts == 1 ? Task.FromException(new TimeoutException()) : release.Task,
                    _ => retryScheduled.TrySetResult());
            else
                same.SetResult();
            return Task.CompletedTask;
        }, message => throw new InvalidOperationException(message));
        var timeout = TimeSpan.FromSeconds(5);

        try
        {
            sim.Report(new SimStructureDamaged(42, 1, false));
            await retryScheduled.Task.WaitAsync(timeout);
            sim.Report(new SimStructureDamaged(42, 0, false));
            sim.Report(new SimStructureDamaged(43, 0, false));
            await different.Task.WaitAsync(timeout);
            Assert.False(same.Task.IsCompleted);
            release.SetResult();
            await same.Task.WaitAsync(timeout);
            Assert.Equal(2, attempts);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [PgFact]
    public async Task A_missing_deployable_returns_the_drop_item_error()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, deployableId) = await PilotWithDisruptorAsync(rig);
        var bound = await rig.BindShipInSpaceAsync(session);
        var missingItem = new PyLong(long.MaxValue);
        var deployable = new PyLong(deployableId);
        var requests = new PyList([
            new PyTuple([missingItem, new PyInt(1)]),
            new PyTuple([deployable, new PyInt(1)]),
        ]);
        var reply = await rig.ShipCallAsync(session, "Drop", bound, requests);
        var entries = Assert.IsType<PyDict>(reply).Entries;
        var refusal = Assert.Single(entries, entry => entry.Key == missingItem);
        var error = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(refusal.Value).Items));
        Assert.Equal(new PyStr("FakeItemNotFound"), error.Items[0]);
        Assert.Empty(Assert.IsType<PyDict>(error.Items[1]).Entries);
        var launched = Assert.Single(entries, entry => entry.Key == deployable);
        Assert.Equal(deployable, Assert.Single(Assert.IsType<PyList>(launched.Value).Items));
        Assert.NotNull(await rig.Deployed.GetAsync(deployableId));
    }

    [PgFact]
    public async Task Mobile_jump_and_scan_units_restore_with_their_own_ranges_and_deadlines()
    {
        foreach (var (name, kind, range, hours, anchoringLevel) in new[]
        {
            ("Mobile Micro Jump Unit", "mobile_jump_unit", 5000, 48, 1),
            ("Mobile Scan Inhibitor", "mobile_scan_inhibitor", 30000, 1, 3),
        })
        {
            await using var rig = await Rig.CreateAsync();
            var type = (await rig.Statics.TypesInGroupsAsync([name])).Single(t => t.Name == name);
            var (session, id) = await PilotWithDisruptorAsync(rig, typeId: type.TypeId, anchoringLevel: anchoringLevel);
            Assert.Equal(id, await rig.Containers.LaunchFromShipAsync(session, id, CancellationToken.None));
            var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(id));
            Assert.Equal(kind, record.Kind);
            Assert.Equal(rig.Now + 60_000, record.ActivateAtMs);
            Assert.Equal(rig.Now + hours * 3_600_000L, record.ExpiresAtMs);
            Assert.Equal(1, record.Radius); // neither type has a radius in the SDE
            Assert.False(Assert.Single(rig.Sim.Heard.OfType<SimPlaceDisruptor>()).Active);
            rig.Sim.Heard.Clear();
            rig.Now = record.ActivateAtMs;
            await rig.Containers.RestoreDeployedAsync(record.SolarSystemId);
            var restored = Assert.Single(rig.Sim.Heard.OfType<SimPlaceDisruptor>());
            Assert.True(restored.Active);
            Assert.Equal(range, restored.Range);
            Assert.Equal(record.Radius, restored.Radius);
            rig.Now = record.ExpiresAtMs;
            await rig.Containers.SweepAsync();
            Assert.Null(await rig.Items.GetAsync(id));
            Assert.Null(await rig.Deployed.GetAsync(id));
        }
    }

    [PgFact]
    public async Task Tractor_wreck_lookup_has_a_spatial_index()
    {
        await using var rig = await Rig.CreateAsync();
        await using var command = rig.Source.CreateCommand("""
            SELECT indexdef FROM pg_indexes WHERE schemaname = $1 AND indexname = 'space_items_tractor_wreck_idx'
            """);
        command.Parameters.AddWithValue(rig.SpaceItems.Schema);
        var index = Assert.IsType<string>(await command.ExecuteScalarAsync());
        Assert.Contains("USING gist", index);
        Assert.Contains("group_id = 186", index);
    }

    [PgFact]
    public async Task Tractor_moves_a_permitted_wreck_then_collects_its_contents_without_removing_the_wreck()
    {
        await using var rig = await Rig.CreateAsync();
        var type = (await rig.Statics.TypesInGroupsAsync(["Mobile Tractor Unit"])).Single(t => t.Name == "Mobile Tractor Unit");
        var (session, id) = await PilotWithDisruptorAsync(rig, typeId: type.TypeId);
        session.Set("solarsystemid2", new PyInt(rig.Space.SolarSystemOf(session)!.Value));
        Assert.Equal(id, await rig.Containers.LaunchFromShipAsync(session, id, CancellationToken.None));
        var unit = (await rig.Deployed.GetAsync(id))!;
        Assert.Equal("mobile_tractor_unit", unit.Kind);
        Assert.Equal(rig.Now + 10_000, unit.ActivateAtMs);
        var owner = session.CharacterId!.Value;
        long wreck;
        var loot = new List<long>();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            wreck = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(26_569, owner, unit.SolarSystemId, CharacterShips.InSpaceFlag, 1, Singleton: true));
            foreach (var typeId in new[] { 34, 35, 36 })
                loot.Add(await rig.Items.CreateAsync(connection, transaction,
                    new Eve.Inventory.NewItem(typeId, owner, wreck, CharacterShips.ContainerFlag, 3, Singleton: false)));
            await rig.SpaceItems.SaveAsync(connection, transaction, new SpaceItem(wreck, unit.SolarSystemId,
                [unit.Position[0] + 12_000, unit.Position[1], unit.Position[2]], [1, 0, 0], 20, 186,
                unit.ShipId, owner, 0, 0, 0, rig.Now + 600_000));
            await transaction.CommitAsync();
        }
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // The closest page contains only wrecks the pilot does not own.
            for (var i = 0; i < 65; i++)
            {
                var other = await rig.Items.CreateAsync(connection, transaction,
                    new Eve.Inventory.NewItem(26_569, owner + 1, unit.SolarSystemId, CharacterShips.InSpaceFlag, 1, Singleton: true));
                await rig.SpaceItems.SaveAsync(connection, transaction, new SpaceItem(other, unit.SolarSystemId,
                    unit.Position, [1, 0, 0], 20, 186, unit.ShipId, owner + 1, 0, 0, 0, rig.Now + 600_000));
            }
            await transaction.CommitAsync();
        }

        rig.Now = unit.ActivateAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(loot.Order(), (await rig.Items.InContainerAsync(wreck)).Select(item => item.Id).Order());
        var inventory = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [new PyLong(id), new PyInt(0)]));
        var cargo = Py.Dict(("flag", new PyInt(CharacterShips.CargoFlag)));
        Assert.IsType<PyObjectEx>(await rig.InventoryCallAsync(session, "List", inventory, [], cargo));
        Events.Of(session);
        for (var cycle = 0; cycle < 4; cycle++)
        {
            rig.Now += 5000;
            await rig.Scheduler.RunDueAsync();
        }
        var after = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", inventory, [], cargo));
        Assert.Equal(loot.Order(), after.Items.Select(row => Events.Number(Assert.IsType<PyPackedRow>(row).Values[0])).Order());
        var changes = Events.Of(session).Where(entry => entry.Name == "OnItemChange")
            .Select(entry => Assert.IsType<PyPackedRow>(entry.Args[0])).ToArray();
        Assert.Equal(loot.Order(), changes.Select(row => Events.Number(row.Values[0])).Order());
        Assert.All(changes, row =>
        {
            Assert.Equal(id, Events.Number(row.Values[3]));
            Assert.Equal((long)CharacterShips.CargoFlag, Events.Number(row.Values[4]));
        });
        Assert.NotNull(await rig.Items.GetAsync(wreck));
        Assert.Contains(rig.Sim.Heard, m => m is SimTractorWreck update && update.WreckId == wreck && update.IsEmpty);

        long legacy;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            legacy = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(37, owner, id, CharacterShips.ContainerFlag, 1, Singleton: false));
            await transaction.CommitAsync();
        }
        var withLegacy = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", inventory, [], cargo));
        var legacyRow = Assert.Single(withLegacy.Items.OfType<PyPackedRow>(), row => Events.Number(row.Values[0]) == legacy);
        Assert.Equal((long)CharacterShips.CargoFlag, Events.Number(legacyRow.Values[4]));
    }

    [PgFact]
    public async Task Depot_MultiAdd_persists_and_announces_a_batch_and_tractor_Add_leaves_the_ship_cargo_untouched()
    {
        await using var rig = await Rig.CreateAsync();
        var depotType = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"])).Single(row => row.Name == "Mobile Depot");
        var tractorType = (await rig.Statics.TypesInGroupsAsync(["Mobile Tractor Unit"])).Single(row => row.Name == "Mobile Tractor Unit");
        var (session, depot) = await PilotWithDisruptorAsync(rig, typeId: depotType.TypeId);
        session.Set("solarsystemid2", new PyInt(rig.Space.SolarSystemOf(session)!.Value));
        var ship = session.GetInt("shipid")!.Value;
        var owner = session.CharacterId!.Value;
        var stacks = new List<long>();
        long tractor;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            tractor = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(tractorType.TypeId, owner, ship, CharacterShips.CargoFlag, 1, Singleton: false));
            foreach (var typeId in new[] { 34, 35 })
                stacks.Add(await rig.Items.CreateAsync(connection, transaction,
                    new Eve.Inventory.NewItem(typeId, owner, ship, CharacterShips.CargoFlag, 10, Singleton: false)));
            await transaction.CommitAsync();
        }
        Assert.Equal(depot, await rig.Containers.LaunchFromShipAsync(session, depot, CancellationToken.None));
        Assert.Equal(tractor, await rig.Containers.LaunchFromShipAsync(session, tractor, CancellationToken.None));
        rig.Now += 60_000;
        await rig.Scheduler.RunDueAsync();

        async Task<string> OpenAsync(long id) => Rig.OidOf(await rig.InventoryCallAsync(
            session, "GetInventoryFromId", null, [new PyLong(id), new PyInt(0)]));
        var depotInventory = await OpenAsync(depot);
        var tractorInventory = await OpenAsync(tractor);
        var cargo = Py.Dict(("flag", new PyInt(CharacterShips.CargoFlag)));
        Events.Of(session);
        Assert.Same(PyNone.Instance, await rig.InventoryCallAsync(session, "Add", tractorInventory,
            [new PyLong(stacks[0]), new PyLong(ship)], cargo));
        Assert.Equal(ship, (await rig.Items.GetAsync(stacks[0]))!.LocationId);
        Assert.DoesNotContain(Events.Of(session), entry => entry.Name == "OnItemChange");

        Assert.Equal(PyBool.True, await rig.InventoryCallAsync(session, "MultiAdd", depotInventory,
            [new PyList(stacks.Select(id => (PyValue)new PyLong(id)).ToArray()), new PyLong(ship)], cargo));
        Assert.Equal(stacks.Order(), (await rig.Items.InContainerAsync(depot)).Select(item => item.Id).Order());
        Assert.All(await rig.Items.InContainerAsync(depot), item =>
            Assert.Equal((owner, CharacterShips.CargoFlag, 10L), (item.OwnerId, item.Flag, item.Quantity)));
        var changes = Events.Of(session).Where(entry => entry.Name == "OnItemChange")
            .Select(entry => Assert.IsType<PyPackedRow>(entry.Args[0]));
        Assert.Equal(stacks.Order(), changes.Select(row => Events.Number(row.Values[0])).Order());

        await rig.Containers.DepotDamageAsync(new SimStructureDamaged(depot, 1, false,
            new SimStructureAttack(42, 210, 0.25, 1, 1)), CancellationToken.None);
        var shipInventory = await OpenAsync(ship);
        await rig.InventoryCallAsync(session, "Add", shipInventory, [new PyLong(stacks[0]), new PyLong(depot)], cargo);
        Assert.Equal(ship, (await rig.Items.GetAsync(stacks[0]))!.LocationId);
        Assert.Same(PyNone.Instance, await rig.InventoryCallAsync(session, "Add", depotInventory,
            [new PyLong(stacks[0]), new PyLong(ship)], cargo));
        Assert.Equal(ship, (await rig.Items.GetAsync(stacks[0]))!.LocationId);

        rig.Now = (await rig.Deployed.GetAsync(depot))!.ExpiresAtMs;
        await rig.Containers.SweepAsync();
        Assert.Null(await rig.Items.GetAsync(depot));
        Assert.Null(await rig.Items.GetAsync(stacks[1]));
    }

    [PgFact]
    public async Task Depot_refits_recheck_the_bound_inventory_at_the_range_boundary_and_during_reinforcement()
    {
        await using var rig = await Rig.CreateAsync();
        var type = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"])).Single(row => row.Name == "Mobile Depot");
        var (session, id) = await PilotWithDisruptorAsync(rig, typeId: type.TypeId);
        session.Set("solarsystemid2", new PyInt(rig.Space.SolarSystemOf(session)!.Value));
        await rig.Containers.LaunchFromShipAsync(session, id, CancellationToken.None);
        var ship = session.GetInt("shipid")!.Value;
        var bound = await rig.BindInventoryShipInSpaceAsync(session);
        var module = (await rig.Items.InContainerAsync(ship)).First(row => row.TypeId == 3638);
        var cargo = Py.Dict(("flag", new PyInt(CharacterShips.CargoFlag)));
        var slot = Py.Dict(("flag", new PyInt(module.Flag)));
        Task<PyValue> Unfit() => rig.InventoryCallAsync(session, "Add", bound,
            [new PyLong(module.Id), new PyLong(ship)], cargo).AsTask();
        await Assert.ThrowsAsync<MachoWrappedException>(Unfit);
        rig.Now += 60_000;
        await rig.Scheduler.RunDueAsync();
        var depot = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [new PyLong(id)]));
        rig.Sim.MeasureAnswer = 3001;
        await Assert.ThrowsAsync<MachoWrappedException>(Unfit);
        Assert.Equal(module.Flag, (await rig.Items.GetAsync(module.Id))!.Flag);
        rig.Sim.MeasureAnswer = 3000;
        await Unfit();
        Assert.Equal(CharacterShips.CargoFlag, (await rig.Items.GetAsync(module.Id))!.Flag);
        await rig.InventoryCallAsync(session, "Add", bound, [new PyLong(module.Id), new PyLong(ship)], slot);
        Assert.Equal(module.Flag, (await rig.Items.GetAsync(module.Id))!.Flag);
        await rig.InventoryCallAsync(session, "Add", depot, [new PyLong(module.Id), new PyLong(ship)]);
        Assert.Equal(id, (await rig.Items.GetAsync(module.Id))!.LocationId);
        var hull = (await rig.Items.GetAsync(ship))!;
        Task<PyValue> Saved() => rig.InventoryCallAsync(session, "FitFitting", bound,
            [new PyLong(ship), new PyInt(hull.TypeId),
                new PyDict([new(new PyInt(module.TypeId), new PyList([new PyLong(module.Id)]))]), PyNone.Instance,
                Py.KeyVal(("modulesByFlag", new PyDict([new(new PyInt(module.Flag), new PyInt(module.TypeId))]))),
                new PyDict([]), PyBool.False]).AsTask();
        Assert.Empty(Assert.IsType<PyList>(await Saved()).Items);
        Assert.Equal(module.Flag, (await rig.Items.GetAsync(module.Id))!.Flag);
        await rig.InventoryCallAsync(session, "Add", depot, [new PyLong(module.Id), new PyLong(ship)]);
        long drone;
        long rigId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            drone = await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(2454, hull.OwnerId, id, 0, 1, true));
            rigId = await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(31790, hull.OwnerId, id, 0, 1, true));
            await transaction.CommitAsync();
        }
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(session, "Add", bound,
            [new PyLong(rigId), new PyLong(id)], Py.Dict(("flag", new PyInt(92)))).AsTask());
        Assert.Equal(id, (await rig.Items.GetAsync(rigId))!.LocationId);
        await rig.InventoryCallAsync(session, "Add", bound, [new PyLong(drone), new PyLong(id)],
            Py.Dict(("flag", new PyInt(CharacterShips.DroneBayFlag))));
        Assert.Equal(CharacterShips.DroneBayFlag, (await rig.Items.GetAsync(drone))!.Flag);
        var batch = new PyValue[] { new PyList([new PyLong(module.Id)]), new PyLong(id) };
        Assert.Equal(PyBool.True, await rig.InventoryCallAsync(session, "MultiAdd", bound, batch, slot));
        Assert.Equal(module.Flag, (await rig.Items.GetAsync(module.Id))!.Flag);
        await rig.Containers.DepotDamageAsync(new SimStructureDamaged(id, 1, false), CancellationToken.None);
        await Assert.ThrowsAsync<MachoWrappedException>(Unfit);
        await Assert.ThrowsAsync<MachoWrappedException>(Saved);
        Assert.Equal(module.Flag, (await rig.Items.GetAsync(module.Id))!.Flag);
    }

    [PgFact]
    public async Task A_ship_maintenance_bay_allows_cargo_unfit_but_keeps_rigs_that_require_destruction()
    {
        const int orca = 28606, afterburner = 439, cargoRig = 31117;
        await using var rig = await Rig.CreateAsync();
        var pilot = await DroneHostTests.FlyingWithADroneAsync(rig, shipTypeId: orca);
        var ship = pilot.Session.GetInt("shipid")!.Value;
        long module;
        long fittedRig;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            module = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(afterburner, pilot.Character, ship, Eve.Inventory.ItemFlags.MedSlot0, 1, true));
            fittedRig = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(cargoRig, pilot.Character, ship, 92, 1, true));
            await transaction.CommitAsync();
        }

        var inventory = await rig.BindInventoryShipInSpaceAsync(pilot.Session);
        var cargo = Py.Dict(("flag", new PyInt(CharacterShips.CargoFlag)));
        await rig.InventoryCallAsync(pilot.Session, "Add", inventory, [new PyLong(module), new PyLong(ship)], cargo);
        Assert.Equal(CharacterShips.CargoFlag, (await rig.Items.GetAsync(module))!.Flag);
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(pilot.Session, "Add", inventory,
            [new PyLong(fittedRig), new PyLong(ship)], cargo).AsTask());
        Assert.Equal(92, (await rig.Items.GetAsync(fittedRig))!.Flag);
    }

    [PgFact]
    public async Task A_rig_can_be_destroyed_at_an_active_depot_but_not_outside_its_range()
    {
        await using var rig = await Rig.CreateAsync();
        var depotType = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"])).Single(row => row.Name == "Mobile Depot");
        var (session, depot) = await PilotWithDisruptorAsync(rig, typeId: depotType.TypeId);
        session.Set("solarsystemid2", new PyInt(rig.Space.SolarSystemOf(session)!.Value));
        await rig.Containers.LaunchFromShipAsync(session, depot, CancellationToken.None);
        rig.Now += 60_000;
        await rig.Scheduler.RunDueAsync();
        var shipId = session.GetInt("shipid")!.Value;
        long fittedRig;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            fittedRig = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(31790, session.CharacterId!.Value, shipId, 92, 1, true));
            await transaction.CommitAsync();
        }

        var inventory = await rig.BindInventoryShipInSpaceAsync(session);
        rig.Sim.MeasureAnswer = 3001;
        await rig.InventoryCallAsync(session, "DestroyFitting", inventory, [new PyLong(fittedRig)]);
        Assert.NotNull(await rig.Items.GetAsync(fittedRig));

        rig.Sim.MeasureAnswer = 3000;
        Events.Of(session);
        await rig.InventoryCallAsync(session, "DestroyFitting", inventory, [new PyLong(fittedRig)]);
        Assert.Null(await rig.Items.GetAsync(fittedRig));
        Assert.Contains(Events.Of(session), notification => notification.Name == "OnItemChange");
    }

    [PgFact]
    public async Task A_depot_reload_checks_the_source_again_before_consuming_rounds()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, character, gun) = await AmmoHostTests.ArmedInSpaceAsync(rig, loaded: true);
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        var type = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"])).Single(row => row.Name == "Mobile Depot");
        long depot;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            depot = await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(type.TypeId,
                ship.OwnerId, ship.LocationId, CharacterShips.InSpaceFlag, 1, true));
            await rig.Deployed.SaveAsync(connection, transaction, new DeployedRecord(depot, "mobile_depot",
                (int)ship.LocationId, type.Name, type.TypeId, type.GroupId, [0, 0, 0], 10, ship.OwnerId, 0, 0, ship.Id, rig.Now + 300_000));
            await transaction.CommitAsync();
        }
        var idle = new GunRounds(false, 0, 0);
        Assert.IsType<AmmoChanged>(await rig.Ships.UnloadAmmoInSpaceBatchAsync(ship.OwnerId, ship.Id, [gun],
            depot, 0, null, new Dictionary<long, GunRounds> { [gun] = idle }));
        var stack = Assert.Single(await rig.Items.InContainerAsync(depot));
        var plan = Assert.Single(await rig.Ships.PlanReloadsAsync(ship.OwnerId, ship.Id, [gun], [stack.Id],
            depot, sourceOwnerId: ship.OwnerId));
        rig.Sim.MeasureAnswer = 3001;
        Assert.IsType<NothingHappened>(await rig.Ships.CompleteReloadAsync(ship.OwnerId, plan, idle));
        Assert.Equal(stack, await rig.Items.GetAsync(stack.Id));
        rig.Sim.MeasureAnswer = 3000;
        Assert.IsType<Reloaded>(await rig.Ships.CompleteReloadAsync(ship.OwnerId, plan, idle));
        Assert.Empty(await rig.Items.InContainerAsync(depot));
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
        await rig.Containers.DepotDamageAsync(new SimStructureDamaged(id, 0, false,
            new SimStructureAttack(42, 210, 0.63, 1, 1)), CancellationToken.None);
        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreDeployedAsync(record.SolarSystemId);
        Assert.Equal(0.63, Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>()).Condition!.ShieldCharge);
        await RejectFirstShieldUpdateAsync(rig, rig.SpaceItems.Schema, "deployed");
        rig.Sim.Deliver(new SimStructureDamaged(id, 1, false, new SimStructureAttack(42, 210, 0.25, 1, 1)));
        await rig.Space.QuiesceAsync();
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
    public async Task A_lethal_depot_report_retries_removing_the_item_and_deployment()
    {
        await using var rig = await Rig.CreateAsync();
        var type = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"])).Single(row => row.Name == "Mobile Depot");
        var (session, id) = await PilotWithDisruptorAsync(rig, typeId: type.TypeId);
        await rig.Containers.LaunchFromShipAsync(session, id, CancellationToken.None);
        rig.Now += 60_000;
        await rig.Scheduler.RunDueAsync();
        await rig.Containers.DepotDamageAsync(new SimStructureDamaged(id, 1, false,
            new SimStructureAttack(42, 210, 0.25, 1, 1)), CancellationToken.None);
        rig.Now = (await rig.Deployed.GetAsync(id))!.ReinforcedUntilMs;
        await rig.Scheduler.RunDueAsync();

        await using (var command = rig.Source.CreateCommand($"""
            CREATE SEQUENCE {rig.SpaceSchema}.depot_delete_attempt;
            CREATE FUNCTION {rig.SpaceSchema}.fail_depot_delete_once() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('{rig.SpaceSchema}.depot_delete_attempt') = 1 THEN
                    RAISE EXCEPTION 'temporary depot deletion failure' USING ERRCODE = '40001';
                END IF;
                RETURN OLD;
            END;
            $$;
            CREATE TRIGGER fail_depot_delete_once BEFORE DELETE ON {rig.SpaceSchema}.deployed
            FOR EACH ROW EXECUTE FUNCTION {rig.SpaceSchema}.fail_depot_delete_once();
            """))
            await command.ExecuteNonQueryAsync();

        rig.Sim.Report(new SimStructureDamaged(id, 3, false, new SimStructureAttack(42, 212, 0, 0, 0)));
        await rig.Space.QuiesceAsync(TimeSpan.FromSeconds(10));
        Assert.Null(await rig.Items.GetAsync(id));
        Assert.Null(await rig.SpaceItems.GetAsync(id));
        Assert.Null(await rig.Deployed.GetAsync(id));
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveDeployed>(), removal => removal.DeployableId == id);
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
