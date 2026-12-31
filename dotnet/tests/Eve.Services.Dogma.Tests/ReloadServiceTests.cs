using Eve.Characters;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Ships;
using Eve.Services.Ships;

namespace Eve.Services.Dogma.Tests;

/// <summary>
/// Ammunition in space as the client is told it (the recording <c>reload.json</c>): a load is told at once as a wait until a moment, the rounds move when the reload time has run
/// and the client is told what changed, last that the module is ready; an unload takes no time.
/// </summary>
public class ReloadServiceTests
{
    private const long System = 30100032;
    private const int RailgunI = 10678, Antimatter = 222, Slot = 28, Cargo = 5, NextActivationTime = 2729, QuantityCharge = 805;
    private const int Hobgoblin = 2454, LightFighter = 23055, HangarContainer = 10004;

    private sealed record Flight(Rig Rig, Created Character, ClientSession Session, string Oid, long Gun, long Stack) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Rig.DisposeAsync();
    }

    private static async Task<long> PutAsync(Rig rig, long owner, long place, int flag, int type, long quantity, bool singleton = false)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await rig.Items.CreateAsync(connection, transaction, new NewItem(type, owner, place, flag, quantity, singleton));
        await transaction.CommitAsync();
        return id;
    }

    /// <summary>A pilot in space with an online 125mm Railgun I in slot 28 and antimatter in the hold.</summary>
    private static async Task<Flight> InSpaceAsync(long inGun = 0, long inHold = 200)
    {
        var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, c.ShipId + 3, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var gun = (await rig.Ships.GrantAsync(c.CharacterId, RailgunI, 1, singleton: true))!.Single().After.Id;
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, gun, Rig.Station, c.ShipId, Slot, 1));
        var stack = await PutAsync(rig, c.CharacterId, c.ShipId, Cargo, Antimatter, inHold);
        if (inGun > 0)
        {
            await PutAsync(rig, c.CharacterId, c.ShipId, Slot, Antimatter, inGun);
        }
        Assert.NotNull((await rig.Ships.UndockAsync(c.CharacterId)).Moved);
        var session = Rig.Session(c.CharacterId, station: null);
        session.Set("solarsystemid", new PyInt(System));
        return new Flight(rig, c, session, await rig.BindInSpaceAsync(session, System), gun, stack);
    }

    private static Task<PyValue> LoadAsync(Flight f) =>
        f.Rig.CallAsync(f.Session, "LoadAmmo", f.Oid, new PyLong(f.Character.ShipId), new PyList([new PyLong(f.Gun)]), new PyList([new PyLong(f.Stack)]), new PyLong(f.Character.ShipId));

    private static async Task<long> HoldAsync(Flight f) =>
        (await f.Rig.Items.InLocationAsync(f.Character.ShipId, f.Character.CharacterId)).Where(i => i.TypeId == Antimatter && i.Flag == Cargo).Sum(i => i.Quantity);

    private static async Task<long?> InGunAsync(Flight f) =>
        (await f.Rig.Items.InLocationAsync(f.Character.ShipId, f.Character.CharacterId)).SingleOrDefault(i => i.Flag == Slot && i.TypeId == Antimatter)?.Quantity;

    /// <summary>The attributes an <c>OnModuleAttributeChanges</c> carries: <c>(item, attribute, new, old)</c> of each line.</summary>
    private static (PyValue Item, long Attribute, PyValue New, PyValue Old)[] LinesOf(Events.Event e) =>
        [.. ((PyList)e.Args[0]).Items.Select(line => ((PyTuple)line).Items).Select(t => (t[2], Events.Number(t[3]), t[5], t[6]))];

    private static async Task<IReadOnlyList<Events.Event>> UntilAsync(ClientSession session, int count)
    {
        var heard = new List<Events.Event>();
        for (var i = 0; i < 200 && heard.Count < count; i++)
        {
            heard.AddRange(Events.Of(session));
            if (heard.Count < count)
            {
                await Task.Delay(25);
            }
        }
        return heard;
    }

    [PgFact]
    public async Task A_load_in_space_is_told_as_a_wait_until_a_moment_and_nothing_moves_until_the_time_has_run()
    {
        await using var f = await InSpaceAsync();

        await LoadAsync(f);
        Assert.True(f.Rig.Timers.IsSet($"dogma.reload:{f.Gun}"));

        // the module is ready at a moment (its next activation time), then a charge is being loaded for the module's reload time
        var told = Events.Of(f.Session);
        Assert.Equal(["OnModuleAttributeChanges", "OnChargeBeingLoadedToModule"], told.Select(e => e.Name));
        var wait = Assert.Single(LinesOf(told[0]));
        var ready = Py.FileTimeFromUnixMs(Rig.ClockMs + 5000);
        Assert.Equal((f.Gun, (long)NextActivationTime, ready, 0L), (Events.Number(wait.Item), wait.Attribute, Events.Number(wait.New), Events.Number(wait.Old)));
        Assert.Equal([f.Gun, Antimatter, 5000], [.. ((PyList)told[1].Args[0]).Items.Select(Events.Number), Events.Number(told[1].Args[1]), Events.Number(told[1].Args[2])]);
        Assert.Equal([TimeSpan.FromSeconds(5)], f.Rig.Delay.Asked);
        Assert.Equal((200L, (long?)null), (await HoldAsync(f), await InGunAsync(f)));
        // a gun that is waiting for a reload goes on waiting for it
        await LoadAsync(f);
        Assert.Empty(Events.Of(f.Session));
        Assert.Single(f.Rig.Delay.Asked);
    }

    [PgFact]
    public async Task When_the_time_has_run_the_rounds_move_and_the_client_is_told_in_the_order_of_the_recording_with_the_ready_moment_last()
    {
        await using var f = await InSpaceAsync();
        await LoadAsync(f);
        Events.Of(f.Session);

        f.Rig.Delay.Release();
        var told = await UntilAsync(f.Session, 5);

        Assert.Equal(["OnItemsChanged", "OnGodmaPrimeItem", "OnModuleAttributeChanges", "OnModuleAttributeChanges", "OnModuleAttributeChanges"], told.Select(e => e.Name));
        Assert.Equal((80L, 120L), (await InGunAsync(f) ?? 0, await HoldAsync(f)));
        // the hold's stack got smaller, and the batch is for the character with the hold named
        Assert.Equal("charid", told[0].IdType);
        Assert.Equal(["Ship", "ShipCargo"], [JsSemantics.StringValue(((PyTuple)told[0].Args[2]).Items[0])!, JsSemantics.StringValue(((PyTuple)told[0].Args[2]).Items[2])!]);
        // the rounds in the slot: the charge is told by (ship, slot, kind), 0 to 80
        var rounds = Assert.Single(LinesOf(told[2]));
        Assert.Equal(((long)QuantityCharge, 80L, 0L), (rounds.Attribute, Events.Number(rounds.New), Events.Number(rounds.Old)));
        // the range of the gun with the antimatter in it, and last that the module is ready (no reload is waiting for it)
        Assert.Contains(LinesOf(told[3]), l => l.Attribute == 54);
        var ready = Assert.Single(LinesOf(told[4]));
        Assert.Equal(((long)NextActivationTime, Py.FileTimeFromUnixMs(Rig.ClockMs + 5000), 0L), (ready.Attribute, Events.Number(ready.Old), Events.Number(ready.New)));
        // a gun that does not run is not asked of the simulation but through the lane: it is answered that it does not
        Assert.Equal([$"{f.Gun} {Antimatter} Add {{ Capacity = 80, Available = 200, CrystalWear =  }}"], f.Rig.Rounds.Asked);
    }

    private sealed class InventorySpace : ISpaceContainers
    {
        public bool IsInSpace(ClientSession session) => session.DockedLocationId is null;
        public int? SolarSystemOf(ClientSession session) => IsInSpace(session) ? (int)System : null;
        public Task<Item?> OpenAsync(ClientSession session, long id, CancellationToken cancellationToken) => Task.FromResult<Item?>(null);
        public Task<long?> MoveAsync(ClientSession session, long itemId, long sourceId, long destinationId, long? quantity, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A charge drop must not use the ordinary container move path.");
        public Task<bool?> MoveAllAsync(ClientSession session, IReadOnlyList<long> ids, long sourceId, long destinationId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A charge drop must not use the ordinary container move path.");
        public Task RefreshShipNameAsync(ClientSession session, long id, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<long>> JettisonAsync(ClientSession session, IReadOnlyList<long> ids, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [PgFact]
    public async Task Fitted_charge_drops_top_up_from_selected_stacks_immediately_docked_and_after_a_reload_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, c.ShipId + 3, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var gun = (await rig.Ships.GrantAsync(c.CharacterId, RailgunI, 1, singleton: true))!.Single().After.Id;
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, gun, Rig.Station, c.ShipId, Slot, 1));
        var charge = await PutAsync(rig, c.CharacterId, c.ShipId, Slot, Antimatter, 30);
        var first = await PutAsync(rig, c.CharacterId, c.ShipId, Cargo, Antimatter, 100);
        var second = await PutAsync(rig, c.CharacterId, c.ShipId, Cargo, Antimatter, 100);
        var untouched = await PutAsync(rig, c.CharacterId, c.ShipId, Cargo, Antimatter, 100);
        var broker = new Eve.Services.Inventory.InvBrokerService(rig.Items, new ItemTypeCatalog(new Eve.Sde.SdeReader(rig.Source)),
            new Eve.Universe.StationCatalog([]), rig.Ships, rig.Statics, () => Rig.ClockMs, new InventorySpace())
        {
            TopUpFittedChargeInSpaceAsync = rig.Service.TopUpFittedChargeInSpaceAsync,
        };
        var session = Rig.Session(c.CharacterId);
        var ship = InventoryWire.Id(c.ShipId);
        session.Set("shipid", ship);

        ValueTask<PyValue> Call(string method, PyValue[] args, string? bound = null, PyValue? kwargs = null) =>
            ((IService)broker).CallAsync(new ServiceCall
            {
                Method = method, Args = args, Session = session, CallId = new PyInt(1),
                BoundObjectId = bound, Kwargs = kwargs ?? PyNone.Instance,
            });
        async Task<long> Count(long id) => (await rig.Items.GetAsync(id))!.Quantity;

        var oid = Rig.OidOf(await Call("GetInventoryFromId", [ship]));
        var selected = new PyList([InventoryWire.Id(first), InventoryWire.Id(second)]);
        PyValue DropOptions(int count) => Py.Dict(("flag", new PyInt(Slot)), ("qty", new PyInt(count)));
        Assert.Equal(PyBool.True, await Call("MultiAdd", [selected, ship], oid, DropOptions(7)));
        Assert.Equal((44L, 93L, 93L), (await Count(charge), await Count(first), await Count(second)));
        Assert.Empty(rig.Delay.Asked);

        Assert.NotNull((await rig.Ships.UndockAsync(c.CharacterId)).Moved);
        session.Set("stationid", PyNone.Instance);
        session.Set("solarsystemid", new PyLong(System));
        oid = Rig.OidOf(await Call("GetInventoryFromId", [ship]));
        Events.Of(session);

        Assert.Equal(InventoryWire.Id(charge), await Call("Add", [InventoryWire.Id(first), ship], oid, DropOptions(7)));
        Assert.Equal([TimeSpan.FromSeconds(5)], rig.Delay.Asked);
        Assert.Equal(["OnModuleAttributeChanges", "OnChargeBeingLoadedToModule"], Events.Of(session).Select(evt => evt.Name));
        Assert.Equal((44L, 93L), (await Count(charge), await Count(first)));
        Assert.IsType<PyNone>(await Call("MultiAdd", [selected, ship], oid, DropOptions(20)));
        Assert.Empty(Events.Of(session));
        Assert.Single(rig.Delay.Asked);
        rig.Delay.Release();
        await UntilAsync(session, 3);
        Assert.Equal((51L, 86L), (await Count(charge), await Count(first)));

        var reversed = new PyList([InventoryWire.Id(second), InventoryWire.Id(first)]);
        Assert.Equal(PyBool.True, await Call("MultiAdd", [reversed, ship], oid, DropOptions(20)));
        Assert.Equal((51L, 86L, 93L), (await Count(charge), await Count(first), await Count(second)));
        rig.Delay.Release();
        await UntilAsync(session, 5);
        Assert.Equal(80, await Count(charge));
        Assert.Equal((77L, 73L), (await Count(first), await Count(second)));
        Assert.Equal(100, await Count(untouched));
    }

    [PgFact]
    public async Task A_gun_that_runs_is_given_what_the_simulation_added_and_the_rounds_the_hold_was_short_of_are_given_back()
    {
        await using var f = await InSpaceAsync(inGun: 3);
        await using var poor = await InSpaceAsync(inGun: 3);
        // the hold of this one has 200: the simulation added 77 and it was given them
        f.Rig.Rounds.Answer = new GunRounds(true, 3, 80);
        await LoadAsync(f);
        Events.Of(f.Session);
        f.Rig.Delay.Release();
        await UntilAsync(f.Session, 4);
        Assert.Equal((80L, 123L), (await InGunAsync(f) ?? 0, await HoldAsync(f)));
        Assert.DoesNotContain(f.Rig.Rounds.Asked, a => a.StartsWith("give back"));

        // this one has 200 too, but the simulation added 397: it was given the 200 there were and 197 are given back
        poor.Rig.Rounds.Answer = new GunRounds(true, 3, 400);
        await LoadAsync(poor);
        Events.Of(poor.Session);
        poor.Rig.Delay.Release();
        await UntilAsync(poor.Session, 4);
        Assert.Equal((203L, 0L), (await InGunAsync(poor) ?? 0, await HoldAsync(poor)));
        Assert.Contains($"give back {poor.Gun} 197", poor.Rig.Rounds.Asked);
    }

    [PgFact]
    public async Task An_unload_in_space_takes_no_time_and_tells_the_stack_of_the_hold_first_and_then_the_rounds_in_the_slot()
    {
        await using var f = await InSpaceAsync(inGun: 80);

        await f.Rig.CallAsync(f.Session, "UnloadAmmo", f.Oid, new PyLong(f.Character.ShipId), new PyList([new PyLong(f.Gun)]), new PyLong(f.Character.ShipId), new PyInt(75));

        var told = Events.Of(f.Session);
        Assert.Equal(["OnItemsChanged", "OnModuleAttributeChanges"], told.Select(e => e.Name));
        var rounds = Assert.Single(LinesOf(told[1]));
        Assert.Equal(((long)QuantityCharge, 5L, 80L), (rounds.Attribute, Events.Number(rounds.New), Events.Number(rounds.Old)));
        Assert.Equal((5L, 275L), (await InGunAsync(f) ?? 0, await HoldAsync(f)));
        Assert.Empty(f.Rig.Delay.Asked);
        Assert.Equal([$"{f.Gun} 0 Remove {{ Quantity = 75 }}"], f.Rig.Rounds.Asked);
    }

    [PgFact]
    public async Task A_running_gun_unloads_only_the_rounds_the_simulation_removes_when_checking_cargo_capacity()
    {
        await using var f = await InSpaceAsync(inGun: 80);
        await FillCargoToLeaveRoomAsync(f, desiredRoomInAmmoUnits: 5);
        f.Rig.Rounds.Answer = new GunRounds(true, 5, 0);

        await f.Rig.CallAsync(f.Session, "UnloadAmmo", f.Oid, new PyLong(f.Character.ShipId),
            new PyList([new PyLong(f.Gun)]), new PyLong(f.Character.ShipId), PyNone.Instance);

        Assert.Equal((75L, 205L), (await InGunAsync(f) ?? 0, await HoldAsync(f)));
        Assert.Equal(["OnItemsChanged", "OnModuleAttributeChanges"], Events.Of(f.Session).Select(e => e.Name));
        Assert.Equal([$"{f.Gun} 0 Remove {{ Quantity = 0 }}"], f.Rig.Rounds.Asked);
    }

    [PgFact]
    public async Task A_capacity_refusal_restores_rounds_taken_from_a_running_gun_and_leaves_inventory_unchanged()
    {
        await using var f = await InSpaceAsync(inGun: 80);
        var unitVolume = await FillCargoToLeaveRoomAsync(f, desiredRoomInAmmoUnits: 4);
        var cargo = await f.Rig.Items.InLocationAsync(f.Character.ShipId, f.Character.CharacterId);
        var used = await f.Rig.Ships.VolumeOfAsync(cargo.Where(item => item.Flag == Cargo));
        var capacityAttribute = f.Rig.Statics.AttributeId("capacity")!.Value;
        var snapshot = await f.Rig.Ships.LoadAsync(f.Character.CharacterId);
        var capacity = snapshot!.World.Get(f.Character.ShipId, capacityAttribute);
        f.Rig.Rounds.Answer = new GunRounds(true, 5, 0, Antimatter);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => f.Rig.CallAsync(f.Session, "UnloadAmmo", f.Oid,
            new PyLong(f.Character.ShipId), new PyList([new PyLong(f.Gun)]), new PyLong(f.Character.ShipId), PyNone.Instance));

        Assert.Equal("NotEnoughCargoSpace", error.Error.UserErrorMessage);
        Assert.Equal(MachoErrors.UserErrorPayload("NotEnoughCargoSpace",
        [
            new(new PyStr("available"), Py.Number(Math.Round(Math.Max(0, capacity - used), 6))),
            new(new PyStr("volume"), Py.Number(Math.Round(5 * unitVolume, 6))),
        ]), error.Error.Payload);
        Assert.Equal((80L, 200L), (await InGunAsync(f) ?? 0, await HoldAsync(f)));
        Assert.Empty(Events.Of(f.Session));
        Assert.Equal(
            [$"{f.Gun} 0 Remove {{ Quantity = 0 }}", $"{f.Gun} {Antimatter} Add {{ Capacity = 5, Available = 5, CrystalWear =  }}"],
            f.Rig.Rounds.Asked);
        Assert.Equal(5, f.Rig.Rounds.Answer.After);
    }

    private static async Task<double> FillCargoToLeaveRoomAsync(Flight f, int desiredRoomInAmmoUnits)
    {
        await f.Rig.Statics.EnsureTypesAsync([Antimatter, 34]);
        var charge = f.Rig.Statics.Type(Antimatter)!;
        var volumeAttribute = f.Rig.Statics.AttributeId("volume")!.Value;
        var unitVolume = ItemVolumes.Unit(Antimatter, charge.GroupId, singleton: false, charge.Attributes.GetValueOrDefault(volumeAttribute));
        var capacityAttribute = f.Rig.Statics.AttributeId("capacity")!.Value;
        var snapshot = await f.Rig.Ships.LoadAsync(f.Character.CharacterId);
        var capacity = snapshot!.World.Get(f.Character.ShipId, capacityAttribute);
        var contents = await f.Rig.Items.InLocationAsync(f.Character.ShipId, f.Character.CharacterId);
        var used = await f.Rig.Ships.VolumeOfAsync(contents.Where(item => item.Flag == Cargo));
        var filler = f.Rig.Statics.Type(34)!;
        var fillerUnitVolume = ItemVolumes.Unit(34, filler.GroupId, singleton: false, filler.Attributes.GetValueOrDefault(volumeAttribute));
        var fillerQuantity = checked((long)Math.Floor((capacity - used - desiredRoomInAmmoUnits * unitVolume) / fillerUnitVolume));
        Assert.True(fillerQuantity > 0);
        await PutAsync(f.Rig, f.Character.CharacterId, f.Character.ShipId, Cargo, 34, fillerQuantity);
        var after = await f.Rig.Items.InLocationAsync(f.Character.ShipId, f.Character.CharacterId);
        var available = Math.Max(0, capacity - await f.Rig.Ships.VolumeOfAsync(after.Where(item => item.Flag == Cargo)));
        Assert.True(available >= desiredRoomInAmmoUnits * unitVolume - 1e-7);
        Assert.True(available < 80 * unitVolume);
        return unitVolume;
    }

    /// <summary>Waits until the condition holds (the dry-gun handler runs apart from the test, as the link's answers do).</summary>
    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25);
        }
    }

    [PgFact]
    public async Task Automatic_reload_retries_a_failed_planning_read()
    {
        await using var f = await InSpaceAsync();
        async Task RenameAsync(string from, string to)
        {
            await using var command = f.Rig.Source.CreateCommand($"ALTER TABLE {f.Rig.InventorySchema}.{from} RENAME TO {to}");
            await command.ExecuteNonQueryAsync();
        }
        await RenameAsync("items", "items_temporarily_unavailable");
        try
        {
            f.Rig.Rounds.RunDry(new SpentGun(f.Session, f.Character.CharacterId, f.Character.ShipId, f.Gun, Antimatter));
            await WaitForAsync(() => f.Rig.Rounds.CurrentChecks > 0);
            Assert.True(f.Rig.Rounds.CurrentChecks > 0);
            Assert.False(f.Rig.Timers.IsSet($"dogma.reload:{f.Gun}"));
        }
        finally
        {
            await RenameAsync("items_temporarily_unavailable", "items");
        }
        await WaitForAsync(() => f.Rig.Timers.IsSet($"dogma.reload:{f.Gun}"));
        Assert.True(f.Rig.Timers.IsSet($"dogma.reload:{f.Gun}"));
        f.Rig.Delay.Release();
        await f.Rig.Rounds.AdjustmentCompleted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((80L, 120L), (await InGunAsync(f) ?? 0, await HoldAsync(f)));
    }

    [PgFact]
    public async Task Automatic_reload_does_not_retry_a_stopped_activation()
    {
        await using var f = await InSpaceAsync();
        await using (var command = f.Rig.Source.CreateCommand($"ALTER TABLE {f.Rig.InventorySchema}.items RENAME TO items_temporarily_unavailable"))
            await command.ExecuteNonQueryAsync();
        try
        {
            f.Rig.Rounds.Current = false;
            f.Rig.Rounds.RunDry(new SpentGun(f.Session, f.Character.CharacterId, f.Character.ShipId, f.Gun, Antimatter));
            await WaitForAsync(() => f.Rig.Rounds.CurrentChecks > 0);
            Assert.True(f.Rig.Rounds.CurrentChecks > 0);
        }
        finally
        {
            await using var command = f.Rig.Source.CreateCommand($"ALTER TABLE {f.Rig.InventorySchema}.items_temporarily_unavailable RENAME TO items");
            await command.ExecuteNonQueryAsync();
        }
        await Task.Delay(1200);
        Assert.False(f.Rig.Timers.IsSet($"dogma.reload:{f.Gun}"));
        Assert.Equal((200L, (long?)null), (await HoldAsync(f), await InGunAsync(f)));
    }

    [PgFact]
    public async Task A_gun_that_runs_dry_is_loaded_from_the_hold_when_the_reload_time_has_run_and_the_simulation_is_answered_with_the_rounds()
    {
        await using var f = await InSpaceAsync();

        // the simulation says the gun has no round for its next cycle: the load starts as a load in space does, and waits for the reload time
        f.Rig.Rounds.RunDry(new SpentGun(f.Session, f.Character.CharacterId, f.Character.ShipId, f.Gun, Antimatter));
        await WaitForAsync(() => f.Rig.Timers.IsSet($"dogma.reload:{f.Gun}"));
        Assert.True(f.Rig.Timers.IsSet($"dogma.reload:{f.Gun}"));
        Assert.Empty(f.Rig.Rounds.Asked);
        Assert.Equal((200L, (long?)null), (await HoldAsync(f), await InGunAsync(f)));

        // when the time has run the rounds are asked of the simulation (the gun takes what fits) and the hold gives them
        f.Rig.Delay.Release();
        await f.Rig.Rounds.AdjustmentCompleted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(f.Rig.Rounds.Asked, asked => asked.StartsWith($"{f.Gun} {Antimatter} Add"));
        Assert.Equal((80L, 120L), (await InGunAsync(f) ?? 0, await HoldAsync(f)));
    }

    [PgFact]
    public async Task Spending_the_only_reloaded_round_before_the_load_returns_requests_another_answer()
    {
        await using var f = await InSpaceAsync(inHold: 1);
        var rounds = f.Rig.Rounds;
        var gun = new SpentGun(f.Session, f.Character.CharacterId, f.Character.ShipId, f.Gun, Antimatter);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rounds.Answer = new GunRounds(true, 0, 1);
        rounds.OnAdjusted = () =>
        {
            rounds.OnAdjusted = () => answered.TrySetResult();
            rounds.Answer = new GunRounds(true, 0, 0);
            rounds.RunDry(gun);
        };
        await LoadAsync(f);
        f.Rig.Delay.Release();
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, rounds.Asked.Count);
        Assert.Equal(0, await HoldAsync(f));
    }

    [PgFact]
    public Task A_weapon_bank_loads_to_capacity_from_a_single_named_stack() =>
        LoadBankAsync(docked: false, first: 200, second: 0, loadedBefore: false, expected: 80, remaining: 40);

    [PgFact]
    public Task A_weapon_bank_splits_a_short_stack_evenly_and_leaves_the_remainder() =>
        LoadBankAsync(docked: false, first: 15, second: 0, loadedBefore: false, expected: 7, remaining: 1);

    [PgFact]
    public async Task Reload_all_splits_named_cargo_between_banks_and_does_not_start_an_unfunded_load()
    {
        await using var flight = await InSpaceAsync(inHold: 1);
        var owner = flight.Character.CharacterId;
        var ship = flight.Character.ShipId;
        var slave = await PutAsync(flight.Rig, owner, ship, 29, RailgunI, 1, singleton: true);
        var otherMaster = await PutAsync(flight.Rig, owner, ship, 30, RailgunI, 1, singleton: true);
        var otherSlave = await PutAsync(flight.Rig, owner, ship, 31, RailgunI, 1, singleton: true);
        await flight.Rig.Ships.UpdateWeaponBanksAsync(ship, _ =>
            new Dictionary<long, IReadOnlyList<long>> { [flight.Gun] = [slave], [otherMaster] = [otherSlave] });
        Task<PyValue> ReloadAll(long stack) => flight.Rig.CallAsync(flight.Session, "LoadAmmo", flight.Oid,
            new PyLong(ship), new PyList([new PyLong(flight.Gun), new PyLong(otherMaster)]), new PyList([new PyLong(stack)]), new PyLong(ship));
        Events.Of(flight.Session);

        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => ReloadAll(flight.Stack));

        var error = Assert.IsType<PyObjectEx>(denied.Error.Payload);
        var arguments = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(error.Header).Items[1]);
        Assert.Equal("CannotLoadNotEnoughCharges", Assert.IsType<PyStr>(arguments.Items[0]).Value);
        Assert.Empty(flight.Rig.Delay.Asked);
        Assert.DoesNotContain(Events.Of(flight.Session), notice => notice.Name == "OnChargeBeingLoadedToModule");
        Assert.Null(await InGunAsync(flight));
        Assert.Equal(1, await HoldAsync(flight));

        var sharedStack = await PutAsync(flight.Rig, owner, ship, Cargo, Antimatter, 15);
        Assert.Same(PyNone.Instance, await ReloadAll(sharedStack));
        var started = await UntilAsync(flight.Session, 8);
        var loading = started.Where(notice => notice.Name == "OnChargeBeingLoadedToModule").ToArray();
        Assert.Equal(4, loading.Length);
        Assert.All(loading, notice => Assert.Equal(5000, Events.Number(notice.Args[2])));
        Assert.Null(await InGunAsync(flight));
        Assert.Equal(16, await HoldAsync(flight));

        flight.Rig.Delay.Release();
        var completed = new List<Events.Event>();
        await WaitForAsync(() =>
        {
            completed.AddRange(Events.Of(flight.Session));
            return ReadyMembers(completed).Count() == 4;
        });
        var inventory = await flight.Rig.Items.InLocationAsync(ship, owner);
        Assert.All(new[] { Slot, 29, 30, 31 }, flag =>
            Assert.Equal(3, Assert.Single(inventory, item => item.Flag == flag && item.TypeId == Antimatter).Quantity));
        Assert.Equal(4, await HoldAsync(flight));
    }

    [PgFact]
    public Task A_weapon_bank_shares_rounds_across_both_named_stacks() =>
        LoadBankAsync(docked: false, first: 3, second: 14, loadedBefore: false, expected: 8, remaining: 1);

    [PgFact]
    public Task Changing_the_charge_type_replaces_rounds_in_both_members_of_a_weapon_bank() =>
        LoadBankAsync(docked: false, first: 21, second: 0, loadedBefore: true, expected: 10, remaining: 1);

    [PgFact]
    public Task A_docked_weapon_bank_uses_the_same_split() =>
        LoadBankAsync(docked: true, first: 15, second: 0, loadedBefore: false, expected: 7, remaining: 1);

    [PgFact]
    public Task A_bank_that_runs_dry_reloads_both_members_once() =>
        LoadBankAsync(docked: false, first: 9, second: 6, loadedBefore: false, expected: 7, remaining: 1, automatic: true);

    private static async Task LoadBankAsync(bool docked, long first, long second, bool loadedBefore, long expected, long remaining,
        bool automatic = false)
    {
        const int SlaveSlot = 27, Iron = 215;
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: 587);
        var gun = await PutAsync(rig, pilot.CharacterId, pilot.ShipId, Slot, RailgunI, 1, singleton: true);
        var slave = await PutAsync(rig, pilot.CharacterId, pilot.ShipId, SlaveSlot, RailgunI, 1, singleton: true);
        await rig.Ships.UpdateWeaponBanksAsync(pilot.ShipId, _ =>
            new Dictionary<long, IReadOnlyList<long>> { [gun] = [slave] });

        var place = docked ? Rig.Station : pilot.ShipId;
        var flag = docked ? ItemFlags.Hangar : Cargo;
        var firstId = await PutAsync(rig, pilot.CharacterId, place, flag, Antimatter, first);
        var stacks = new List<PyValue> { new PyLong(firstId) };
        if (second > 0)
            stacks.Add(new PyLong(await PutAsync(rig, pilot.CharacterId, place, flag, Antimatter, second)));
        var unselected = automatic ? 0 : await PutAsync(rig, pilot.CharacterId, place, flag, Antimatter, 100);
        if (loadedBefore)
        {
            await PutAsync(rig, pilot.CharacterId, pilot.ShipId, Slot, Iron, 4);
            await PutAsync(rig, pilot.CharacterId, pilot.ShipId, SlaveSlot, Iron, 6);
        }
        if (!docked)
            Assert.NotNull((await rig.Ships.UndockAsync(pilot.CharacterId)).Moved);
        var session = Rig.Session(pilot.CharacterId, station: docked ? Rig.Station : null);
        session.Set("shipid", new PyLong(pilot.ShipId));
        if (!docked)
            session.Set("solarsystemid", new PyInt(System));
        var oid = docked ? await rig.BindAsync(session) : await rig.BindInSpaceAsync(session, System);
        Events.Of(session);

        if (automatic)
        {
            rig.Rounds.RunDry(new SpentGun(session, pilot.CharacterId, pilot.ShipId, slave, Antimatter));
            rig.Rounds.RunDry(new SpentGun(session, pilot.CharacterId, pilot.ShipId, gun, Antimatter));
        }
        else
        {
            Assert.Same(PyNone.Instance, await rig.CallAsync(session, "LoadAmmo", oid,
                new PyLong(pilot.ShipId), new PyLong(gun), new PyList(stacks), new PyLong(place)));
        }

        var started = docked ? Events.Of(session) : await UntilAsync(session, 4);
        Assert.Equal(new[] { gun, slave }, started.Where(e => e.Name == "OnChargeBeingLoadedToModule")
            .SelectMany(e => ((PyList)e.Args[0]).Items).Select(Events.Number));
        var changed = started.ToList();
        if (!docked)
        {
            await WaitForAsync(() => rig.Timers.IsSet($"dogma.reload:{gun}"));
            Assert.True(rig.Timers.IsSet($"dogma.reload:{gun}"));
            Assert.Single(rig.Delay.Asked);
            rig.Delay.Release();
            var completed = new List<Events.Event>();
            await WaitForAsync(() =>
            {
                completed.AddRange(Events.Of(session));
                return ReadyMembers(completed).Count() >= 2;
            });
            Assert.Equal(new[] { gun, slave }, ReadyMembers(completed));
            changed.AddRange(completed);
            Assert.Equal(2, rig.Rounds.Asked.Count);
        }

        var ship = await rig.Items.InLocationAsync(pilot.ShipId, pilot.CharacterId);
        foreach (var slot in new[] { Slot, SlaveSlot })
        {
            Assert.Equal(expected, Assert.Single(ship, item => item.TypeId == Antimatter && item.Flag == slot).Quantity);
            Assert.DoesNotContain(ship, item => item.TypeId == Iron && item.Flag == slot);
            Assert.Contains(changed.Where(e => e.Name == "OnModuleAttributeChanges").SelectMany(LinesOf),
                line => line.Item is PyTuple tuple && Events.Number(tuple.Items[1]) == slot
                    && line.Attribute == QuantityCharge && Events.Number(line.New) == expected);
        }
        var source = await rig.Items.InLocationAsync(place, pilot.CharacterId);
        Assert.Equal(remaining, source.Where(item => item.TypeId == Antimatter && item.Flag == flag && item.Id != unselected).Sum(item => item.Quantity));
        if (!automatic)
            Assert.Equal(100, Assert.Single(source, item => item.Id == unselected).Quantity);
        if (loadedBefore)
            Assert.Equal(10, source.Where(item => item.TypeId == Iron && item.Flag == flag).Sum(item => item.Quantity));
    }

    private static IEnumerable<long> ReadyMembers(IEnumerable<Events.Event> events) =>
        events.Where(e => e.Name == "OnModuleAttributeChanges").SelectMany(LinesOf)
            .Where(line => line.Attribute == NextActivationTime && Events.Number(line.New) == 0)
            .Select(line => Events.Number(line.Item));

    [PgFact]
    public async Task A_gun_that_runs_dry_with_nothing_of_its_kind_to_load_is_answered_with_no_rounds_so_that_it_stops()
    {
        await using var f = await InSpaceAsync();

        // a module that is not fitted has nothing to load: the simulation is answered with none, and never waits on the host
        const long NotFitted = 999;
        f.Rig.Rounds.RunDry(new SpentGun(f.Session, f.Character.CharacterId, f.Character.ShipId, NotFitted, Antimatter));
        await f.Rig.Rounds.AdjustmentCompleted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([$"{NotFitted} 0 Add {{ Capacity = 0, Available = 0, CrystalWear =  }}"], f.Rig.Rounds.Asked);
        Assert.False(f.Rig.Timers.IsSet($"dogma.reload:{NotFitted}"));
    }

    /// <summary>
    /// A docked ship: the rounds come from the station hangar named, a drone and a fighter given as charges are left alone, and an unload to the hangar puts
    /// the rounds back there. The bound object is the station's dogma binding (the one a docked ship's guns are bound to).
    /// </summary>
    [PgFact]
    public async Task A_docked_gun_is_loaded_from_the_hangar_and_a_drone_or_a_fighter_given_as_a_charge_is_left_alone()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, c.ShipId + 3, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var gun = (await rig.Ships.GrantAsync(c.CharacterId, RailgunI, 1, singleton: true))!.Single().After.Id;
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, gun, Rig.Station, c.ShipId, Slot, 1));
        var stack = await PutAsync(rig, c.CharacterId, Rig.Station, ItemFlags.Hangar, Antimatter, 200);
        var drone = await PutAsync(rig, c.CharacterId, Rig.Station, ItemFlags.Hangar, Hobgoblin, 1);
        var fighter = await PutAsync(rig, c.CharacterId, Rig.Station, ItemFlags.Hangar, LightFighter, 1);
        var session = Rig.Session(c.CharacterId);
        var oid = await rig.BindAsync(session);
        async Task<long> HangarAsync() =>
            (await rig.Items.InLocationAsync(Rig.Station, c.CharacterId)).Where(i => i.TypeId == Antimatter && i.Flag == ItemFlags.Hangar).Sum(i => i.Quantity);

        await rig.CallAsync(session, "LoadAmmo", oid, new PyLong(c.ShipId), new PyList([new PyLong(gun)]),
            new PyList([new PyLong(drone), new PyLong(fighter)]), new PyLong(Rig.Station));
        Assert.Equal(1, (await rig.Items.GetAsync(drone))!.Quantity);
        Assert.Equal((Rig.Station, ItemFlags.Hangar), ((await rig.Items.GetAsync(fighter))!.LocationId, (await rig.Items.GetAsync(fighter))!.Flag));
        Assert.Equal(0L, await InGunAsync(rig, c) ?? 0);

        await rig.CallAsync(session, "LoadAmmo", oid, new PyLong(c.ShipId), new PyList([new PyLong(gun)]),
            new PyList([new PyLong(stack)]), new PyLong(Rig.Station));
        var loaded = await InGunAsync(rig, c);
        Assert.True(loaded > 0, "the gun holds rounds from the hangar");
        Assert.Equal(200L, loaded!.Value + await HangarAsync());

        await rig.CallAsync(session, "UnloadAmmo", oid, new PyLong(c.ShipId), new PyList([new PyLong(gun)]), new PyLong(HangarContainer), PyNone.Instance);
        Assert.Equal(0L, await InGunAsync(rig, c) ?? 0);
        Assert.Equal(200L, await HangarAsync());
    }

    private static async Task<long?> InGunAsync(Rig rig, Created c) =>
        (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).Where(i => i.Flag == Slot && i.TypeId == Antimatter).Sum(i => (long?)i.Quantity);
}
