using Eve.Characters;
using Eve.Dogma;
using Eve.Inventory;

namespace Eve.Ships.Tests;

/// <summary>Ammunition in a docked ship: what a module takes, what goes back, and the rounds a turret in space has spent (the rules of the reference's LoadAmmo and UnloadAmmo).</summary>
public class AmmoTests
{
    private const int RailgunI = 10678, Antimatter = 222, Iron = 215, MultifrequencyCrystal = 262;
    private const int Slot = 28;

    /// <summary>A character whose miner is out and whose slot holds a 125mm Railgun I (offline), with 500 antimatter in the hangar.</summary>
    private static async Task<(Created Character, long Gun, long Stack)> ArmedAsync(Rig rig)
    {
        var c = await rig.NewCharacterAsync();
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, c.ShipId + 3, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var gun = await rig.GiveAsync(c.CharacterId, RailgunI);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, gun, Rig.Station, c.ShipId, Slot, 1));
        var stack = await rig.GiveAsync(c.CharacterId, Antimatter, singleton: false, quantity: 500);
        return (c, gun, stack);
    }

    private static async Task<Item?> ChargeAsync(Rig rig, Created c) =>
        (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).SingleOrDefault(i => i.Flag == Slot && i.TypeId != RailgunI);

    private static async Task<long> HangarOfAsync(Rig rig, Created c, int type) =>
        (await rig.Items.InLocationAsync(Rig.Station, c.CharacterId)).Where(i => i.TypeId == type && i.Flag == ItemFlags.Hangar).Sum(i => i.Quantity);

    [PgFact]
    public async Task Docked_loading_uses_the_dragged_ammo_bay_stack_even_with_matching_ammo_in_cargo()
    {
        await using var rig = await Rig.CreateAsync();
        const int hoarder = 651;
        var c = await rig.NewCharacterAsync(shipTypeId: hoarder);
        var gun = await rig.GiveAsync(c.CharacterId, RailgunI, location: c.ShipId, flag: Slot);
        var cargo = await rig.GiveAsync(c.CharacterId, Antimatter, singleton: false, quantity: 20,
            location: c.ShipId, flag: CharacterShips.CargoFlag);
        var bay = await rig.GiveAsync(c.CharacterId, Antimatter, singleton: false, quantity: 2,
            location: c.ShipId, flag: 143);

        var result = Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [bay], c.ShipId));

        Assert.Contains(result.Events, e => e is ChargeQuantityChanged { New: 2 });
        var loaded = Assert.IsType<Item>(await ChargeAsync(rig, c));
        Assert.Equal((bay, 2L), (loaded.Id, loaded.Quantity));
        Assert.Equal(20, (await rig.Items.GetAsync(cargo))!.Quantity);
    }

    [PgFact]
    public async Task A_used_crystal_can_be_unloaded_and_reloaded_by_id_without_touching_the_fresh_stack()
    {
        const int laserType = 451, navyCrystal = 23071;
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        await rig.Ships.MoveAsync(c.CharacterId, c.ShipId + 3, c.ShipId, Rig.Station, ItemFlags.Hangar, null);
        await rig.SetSkillAsync(c.CharacterId, 3303, 1); // Small Energy Turret
        var gun = await rig.GiveAsync(c.CharacterId, laserType);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, gun, Rig.Station, c.ShipId, Slot, 1));
        var fresh = await rig.GiveAsync(c.CharacterId, navyCrystal, singleton: false, quantity: 3);
        var cargoFresh = await rig.GiveAsync(c.CharacterId, navyCrystal, singleton: false, quantity: 2, location: c.ShipId, flag: CharacterShips.CargoFlag);
        var used = await rig.GiveAsync(c.CharacterId, navyCrystal, location: c.ShipId, flag: Slot);
        await rig.Ships.ApplyCrystalVolatilityAsync(used, roll: 0, chance: 1, damage: 0.25);

        Assert.IsType<AmmoChanged>(await rig.Ships.UnloadAmmoAsync(c.CharacterId, c.ShipId, [gun], Rig.Station, null, null));
        var unloaded = Assert.IsType<Item>(await rig.Items.GetAsync(used));
        Assert.Equal((Rig.Station, ItemFlags.Hangar, true, 0.25), (unloaded.LocationId, unloaded.Flag, unloaded.Singleton, CrystalDamageState.DamageOf(unloaded)));
        Assert.Empty(Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [used], c.ShipId)).Events);

        var loaded = Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [used], Rig.Station));
        var fitted = Assert.IsType<Item>(await rig.Items.GetAsync(used));
        Assert.Equal((c.ShipId, Slot, 1L, true, 0.25), (fitted.LocationId, fitted.Flag, fitted.Quantity, fitted.Singleton, CrystalDamageState.DamageOf(fitted)));
        var primed = Assert.Single(loaded.Events.OfType<ChargePrimed>());
        Assert.Equal(0.25, primed.Attributes[3]);
        Assert.Equal(3, (await rig.Items.GetAsync(fresh))!.Quantity);

        Assert.IsType<AmmoChanged>(await rig.Ships.UnloadAmmoAsync(c.CharacterId, c.ShipId, [gun], c.ShipId, null, null));
        Assert.NotNull((await rig.Ships.UndockAsync(c.CharacterId)).Moved);
        var plan = Assert.Single(await rig.Ships.PlanReloadsAsync(c.CharacterId, c.ShipId, [gun], [used], c.ShipId));
        Assert.Equal([used], plan.SourceItemIds);
        Assert.Equal((1L, 1L), (await rig.Ships.ReloadRoomAsync(c.CharacterId, plan))!.Value);
        Assert.Equal(0.25, (await rig.Ships.CrystalWearForReloadAsync(c.CharacterId, plan))!.Damage);
        var reloaded = Assert.IsType<Reloaded>(await rig.Ships.CompleteReloadAsync(c.CharacterId, plan, GunRounds.Idle));
        Assert.Equal(used, reloaded.ChargeItemId);
        Assert.Equal(0.25, CrystalDamageState.DamageOf(await rig.Items.GetAsync(used)));
        Assert.Equal(2, (await rig.Items.GetAsync(cargoFresh))!.Quantity);
    }

    [PgFact]
    public async Task A_missile_with_unmet_charge_skills_cannot_replace_loaded_ammunition()
    {
        const int launcherType = 499, scourge = 210, autoTargetingScourge = 1810, autoTargetingMissiles = 3322;
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        await rig.Ships.MoveAsync(c.CharacterId, c.ShipId + 3, c.ShipId, Rig.Station, ItemFlags.Hangar, null);
        await rig.SetSkillAsync(c.CharacterId, 3319, 2); // Missile Launcher Operation
        await rig.SetSkillAsync(c.CharacterId, 3321, 1); // Light Missiles
        var launcher = await rig.GiveAsync(c.CharacterId, launcherType);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, launcher, Rig.Station, c.ShipId, Slot, 1));
        var ordinary = await rig.GiveAsync(c.CharacterId, scourge, singleton: false, quantity: 2);
        var special = await rig.GiveAsync(c.CharacterId, autoTargetingScourge, singleton: false, quantity: 2);
        await rig.SetSkillAsync(c.CharacterId, autoTargetingMissiles, 0);
        Assert.NotEmpty(Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [launcher], [ordinary], Rig.Station)).Events);

        Assert.Empty(Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [launcher], [special], Rig.Station)).Events);
        Assert.Equal(Slot, (await rig.Items.GetAsync(ordinary))!.Flag);
        Assert.Equal(ItemFlags.Hangar, (await rig.Items.GetAsync(special))!.Flag);

        await rig.SetSkillAsync(c.CharacterId, autoTargetingMissiles, 1);
        Assert.NotEmpty(Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [launcher], [special], Rig.Station)).Events);
        Assert.Equal(Slot, (await rig.Items.GetAsync(special))!.Flag);

        Assert.IsType<AmmoChanged>(await rig.Ships.UnloadAmmoAsync(c.CharacterId, c.ShipId, [launcher], c.ShipId, null, null));
        var cargoStack = Assert.Single(await rig.Items.InLocationAsync(c.ShipId, c.CharacterId),
            item => item.TypeId == autoTargetingScourge && item.Flag == CharacterShips.CargoFlag);
        Assert.NotNull((await rig.Ships.UndockAsync(c.CharacterId)).Moved);
        var plan = Assert.Single(await rig.Ships.PlanReloadsAsync(c.CharacterId, c.ShipId, [launcher], [cargoStack.Id], c.ShipId));
        await rig.SetSkillAsync(c.CharacterId, autoTargetingMissiles, 0);
        Assert.Empty(await rig.Ships.PlanReloadsAsync(c.CharacterId, c.ShipId, [launcher], [cargoStack.Id], c.ShipId));
        Assert.Null(await rig.Ships.ReloadRoomAsync(c.CharacterId, plan));
        Assert.Empty(Assert.IsType<Reloaded>(await rig.Ships.CompleteReloadAsync(c.CharacterId, plan, GunRounds.Idle)).Changed.Events);
        Assert.Equal(cargoStack, await rig.Items.GetAsync(cargoStack.Id));
    }

    [PgFact]
    public async Task A_gun_takes_what_its_capacity_holds_of_a_stack_and_the_client_is_told_in_the_reference_order()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, gun, stack) = await ArmedAsync(rig);

        var changed = Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack], Rig.Station));

        // the gun holds its capacity over the volume of a round (0.2 / 0.0025); the rest of the stack stays in the hangar
        var charge = Assert.IsType<Item>(await ChargeAsync(rig, c));
        Assert.Equal((Antimatter, 80L), (charge.TypeId, charge.Quantity));
        Assert.Equal(420, await HangarOfAsync(rig, c, Antimatter));
        Assert.Equal(
            ["ChargeBeingLoaded", "ItemChanged", "ChargePrimed", "ChargeQuantityChanged", "ModuleAttributesChanged", "FittingRefreshed"],
            changed.Events.Select(e => e.GetType().Name));
        var loading = Assert.IsType<ChargeBeingLoaded>(changed.Events[0]);
        Assert.Equal([gun], loading.ModuleIds);
        Assert.Equal((Antimatter, 5000), (loading.ChargeTypeId, loading.ReloadMs));
        Assert.Equal(new ChargeQuantityChanged(c.ShipId, Slot, Antimatter, 80, 0), changed.Events[3]);
        // antimatter halves the range of the gun (its weapon range multiplier is 0.5)
        var range = Assert.Single(Assert.IsType<ModuleAttributesChanged>(changed.Events[4]).Changes, a => a.AttributeId == 54);
        Assert.Equal(0.5, range.New / range.Old!.Value, 9);
    }

    [PgFact]
    public async Task A_gun_loaded_again_takes_nothing_and_a_gun_unloaded_gives_its_rounds_back_to_the_hangar()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, gun, stack) = await ArmedAsync(rig);
        await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack], Rig.Station);

        var again = Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack], Rig.Station));
        Assert.Empty(again.Events);
        Assert.Equal(420, await HangarOfAsync(rig, c, Antimatter));

        var unloaded = Assert.IsType<AmmoChanged>(await rig.Ships.UnloadAmmoAsync(c.CharacterId, c.ShipId, [gun], Rig.Station, null, null));
        Assert.Null(await ChargeAsync(rig, c));
        Assert.Equal(500, await HangarOfAsync(rig, c, Antimatter));
        Assert.Contains(unloaded.Events, e => e is ChargeQuantityChanged { New: 0, Old: 80 });
    }

    [PgFact]
    public async Task Another_kind_sends_the_first_back_and_a_charge_the_gun_does_not_take_is_left_alone()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, gun, stack) = await ArmedAsync(rig);
        await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack], Rig.Station);
        var crystal = await rig.GiveAsync(c.CharacterId, MultifrequencyCrystal, singleton: false, quantity: 10);

        // a laser crystal is of no group the railgun names
        var refused = Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [crystal], Rig.Station));
        Assert.Empty(refused.Events);
        Assert.Equal(Antimatter, (await ChargeAsync(rig, c))!.TypeId);

        var iron = await rig.GiveAsync(c.CharacterId, Iron, singleton: false, quantity: 3);
        Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [iron], Rig.Station));
        var loaded = Assert.IsType<Item>(await ChargeAsync(rig, c));
        Assert.Equal((Iron, 3L), (loaded.TypeId, loaded.Quantity));
        Assert.Equal(500, await HangarOfAsync(rig, c, Antimatter)); // the antimatter went back whole
    }

    [PgFact]
    public async Task Rounds_spent_in_space_are_kept_and_never_given_back_and_an_empty_slot_loses_its_charge()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, gun, stack) = await ArmedAsync(rig);
        await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack], Rig.Station);

        await rig.Ships.SpendChargeAsync(c.CharacterId, gun, 79);
        Assert.Equal(79, (await ChargeAsync(rig, c))!.Quantity);
        await rig.Ships.SpendChargeAsync(c.CharacterId, gun, 80); // a late answer does not give a round back
        Assert.Equal(79, (await ChargeAsync(rig, c))!.Quantity);
        await rig.Ships.SpendChargeAsync(c.CharacterId, gun, 0);
        Assert.Null(await ChargeAsync(rig, c));
        // another character's module is nothing of this one's
        await rig.Ships.SpendChargeAsync(c.CharacterId + 1, gun, 0);
    }

    [PgFact]
    public async Task The_charge_in_a_gun_is_not_a_fitted_module_and_the_ship_still_counts_its_slots_as_before()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, gun, stack) = await ArmedAsync(rig);
        var before = (await rig.Ships.LoadAsync(c.CharacterId))!;
        await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack], Rig.Station);

        var after = (await rig.Ships.LoadAsync(c.CharacterId))!;
        Assert.Equal(before.Fitted.Select(m => m.Id), after.Fitted.Select(m => m.Id));
        Assert.Equal((Antimatter, Slot), (after.ChargeOf(after.Fitted.Single(m => m.TypeId == RailgunI))!.TypeId, after.Charges.Single().Flag));
        Assert.Equal(80, after.World.Get(after.Charges.Single().Id, ShipSnapshot.QuantityCharge));
    }
}

/// <summary>A load and a sale of the same stack at the same moment: the rows are locked as the market's custody locks them, so nothing is spent twice.</summary>
public class AmmoRaceTests
{
    private const int RailgunI = 10678, Antimatter = 222, Slot = 28;
    private const long Escrow = 9_200_000_001;

    private static async Task<(Created Character, long Gun, Item Stack)> ArmedWithStackAsync(Rig rig, long quantity)
    {
        var c = await rig.NewCharacterAsync();
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, c.ShipId + 3, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var gun = await rig.GiveAsync(c.CharacterId, RailgunI);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, gun, Rig.Station, c.ShipId, Slot, 1));
        var stack = (await rig.Items.GetAsync(await rig.GiveAsync(c.CharacterId, Antimatter, singleton: false, quantity: quantity)))!;
        return (c, gun, stack);
    }

    /// <summary>A sale that holds the stack's row while it takes some of it into escrow, and lets go when told: the market's way (<c>LockAndGetAsync</c> and <c>MoveStackAsync</c>).</summary>
    private static async Task<Func<Task>> SaleHoldingAsync(Rig rig, Item stack, long quantity)
    {
        var connection = await rig.Source.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        await rig.Items.LockAndGetAsync(connection, transaction, stack.Id);
        return async () =>
        {
            await rig.Items.MoveStackAsync(connection, transaction, stack, quantity, stack.OwnerId, Escrow, ItemFlags.Hangar);
            await transaction.CommitAsync();
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        };
    }

    [PgFact]
    public async Task A_load_that_read_a_stack_a_sale_then_took_from_starts_over_and_loads_what_is_left()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, gun, stack) = await ArmedWithStackAsync(rig, 500);
        var finishSale = await SaleHoldingAsync(rig, stack, 450);

        // the load reads 500 rounds, then waits for the row the sale holds
        var load = rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack.Id], Rig.Station);
        await Task.Delay(700);
        Assert.False(load.IsCompleted, "the load did not wait for the row the sale holds");
        await finishSale();

        Assert.IsType<AmmoChanged>(await load);
        var charge = Assert.Single(await rig.Items.InLocationAsync(c.ShipId, c.CharacterId), i => i.Flag == Slot && i.TypeId == Antimatter);
        var escrowed = Assert.Single(await rig.Items.InLocationAsync(Escrow, c.CharacterId));
        var hangar = (await rig.Items.InLocationAsync(Rig.Station, c.CharacterId)).Where(i => i.TypeId == Antimatter).Sum(i => i.Quantity);
        // 450 are in escrow, the 50 that were left went into the gun, and every one of the 500 is somewhere once
        Assert.Equal((50L, 450L, 0L), (charge.Quantity, escrowed.Quantity, hangar));
    }

    [PgFact]
    public async Task Two_loads_of_the_same_stack_do_not_load_it_twice()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, gun, stack) = await ArmedWithStackAsync(rig, 500);

        var loads = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack.Id], Rig.Station)));

        Assert.All(loads, outcome => Assert.IsType<AmmoChanged>(outcome));
        var charge = Assert.Single(await rig.Items.InLocationAsync(c.ShipId, c.CharacterId), i => i.Flag == Slot && i.TypeId == Antimatter);
        var hangar = (await rig.Items.InLocationAsync(Rig.Station, c.CharacterId)).Where(i => i.TypeId == Antimatter).Sum(i => i.Quantity);
        Assert.Equal((80L, 420L), (charge.Quantity, hangar));
    }

    [PgFact]
    public async Task A_stack_that_is_given_more_of_is_grown_from_what_the_lock_finds_and_not_from_what_was_read()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, _, stack) = await ArmedWithStackAsync(rig, 500);
        var finishSale = await SaleHoldingAsync(rig, stack, 200);

        var granted = rig.Ships.GrantAsync(c.CharacterId, Antimatter, 100, singleton: false);
        await Task.Delay(700);
        Assert.False(granted.IsCompleted, "the grant did not wait for the row the sale holds");
        await finishSale();
        await granted;

        var hangar = (await rig.Items.InLocationAsync(Rig.Station, c.CharacterId)).Where(i => i.TypeId == Antimatter).Sum(i => i.Quantity);
        var escrowed = Assert.Single(await rig.Items.InLocationAsync(Escrow, c.CharacterId)).Quantity;
        Assert.Equal((400L, 200L), (hangar, escrowed)); // 500 + 100 is 600, and none of it twice
    }
}
