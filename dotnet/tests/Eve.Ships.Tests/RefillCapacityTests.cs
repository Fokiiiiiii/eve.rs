using Eve.Ships;

namespace Eve.Ships.Tests;

public sealed class RefillCapacityTests
{
    [Theory]
    [InlineData(100, 40, 3, 20)]
    [InlineData(10, 4, 4, 1)]
    [InlineData(10, 10, 1, 0)]
    [InlineData(10, 11, 1, 0)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(10, 0, 0, 0)]
    [InlineData(10, -1, 1, 0)]
    [InlineData(10, 0, -1, 0)]
    public void RefillCount_does_not_exceed_remaining_capacity(double capacity, double used, double unit, long expected)
    {
        Assert.Equal(expected, CharacterShips.RefillUnits(capacity, used, unit));
    }

    [Fact]
    public void Nonfinite_and_overflow_values_do_not_grant_items()
    {
        Assert.Equal(0, CharacterShips.RefillUnits(double.NaN, 0, 1));
        Assert.Equal(0, CharacterShips.RefillUnits(1, double.PositiveInfinity, 1));
        Assert.Equal(0, CharacterShips.RefillUnits(double.MaxValue, 0, double.Epsilon));
        Assert.Equal(0, CharacterShips.RefillUnits(1e18, 1e17, 5.1));
    }

    [PgFact]
    public async Task Refill_preserves_loaded_charges_and_replenishes_reserves()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync(shipTypeId: 651);
        const int chargeType = 222, slot = 28, gunType = 10678;
        var gun = await rig.GiveAsync(c.CharacterId, gunType, location: c.ShipId, flag: slot);
        var stack = await rig.GiveAsync(c.CharacterId, chargeType, singleton: false, quantity: 2,
            location: c.ShipId, flag: 143);
        Assert.IsType<AmmoChanged>(await rig.Ships.LoadAmmoAsync(c.CharacterId, c.ShipId, [gun], [stack], c.ShipId));
        var loaded = Assert.Single((await rig.Ships.LoadAsync(c.CharacterId))!.Charges);
        var result = await rig.Ships.RefillReservesAsync(c.CharacterId, c.ShipId, Rig.Station, false, null, null);
        Assert.NotNull(result);
        Assert.True(result.AmmoUnits > 0);
        Assert.Equal(loaded, await rig.Items.GetAsync(loaded.Id));
        Assert.Equal(loaded, Assert.Single((await rig.Ships.LoadAsync(c.CharacterId))!.Charges));
        Assert.DoesNotContain(result.Changes, change => change.After.Id == loaded.Id);
    }

    [PgFact]
    public async Task Refill_rolls_back_both_reserves_and_condition_when_a_later_stack_is_rejected()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync(shipTypeId: 601);
        await rig.Statics.EnsureTypesAsync([215, 222]);
        Assert.NotNull(await rig.Ships.CreateInShipCargoAsync(c.CharacterId, c.ShipId, 215, 1, checkCapacity: true));
        Assert.NotNull(await rig.Ships.CreateInShipCargoAsync(c.CharacterId, c.ShipId, 222, 1, checkCapacity: true));
        var condition = new Eve.Fitting.ShipCondition(0.25, 0.2, 0.6, 0.3, false);
        await rig.Ships.SetShipConditionAsync(c.ShipId, condition);
        var revision = await rig.Ships.ShipConditionRevisionAsync(c.ShipId);
        var before = (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).OrderBy(i => i.Id).ToArray();
        await using (var command = rig.Source.CreateCommand($"ALTER TABLE {rig.InventorySchema}.items ADD CONSTRAINT refill_test_reject_second CHECK (type_id <> 222 OR quantity <= 1)"))
            await command.ExecuteNonQueryAsync();
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            rig.Ships.RefillReservesAsync(c.CharacterId, c.ShipId, Rig.Station, false, null, null));
        Assert.Equal(Npgsql.PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(before, (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).OrderBy(i => i.Id).ToArray());
        Assert.Equal(condition, await rig.Modules.ShipConditionAsync(c.ShipId));
        Assert.Equal(revision, await rig.Ships.ShipConditionRevisionAsync(c.ShipId));
    }

    [PgFact]
    public async Task Refill_uses_the_owned_ships_static_jump_fuel_and_dedicated_hold()
    {
        await using var rig = await Rig.CreateAsync();
        var fuelAttribute = Assert.NotNull(rig.Statics.AttributeId("jumpDriveConsumptionType"));
        var holdAttribute = Assert.NotNull(rig.Statics.AttributeId("specialFuelBayCapacity"));
        var type = (await rig.Statics.TypesInCategoryAsync("Ship"))
            .First(type => type.Attributes.GetValueOrDefault(fuelAttribute) > 0 &&
                type.Attributes.GetValueOrDefault(holdAttribute) > 0);
        var fuel = checked((int)type.Attributes[fuelAttribute]);
        var character = await rig.NewCharacterAsync(shipTypeId: type.TypeId);
        var result = await rig.Ships.RefillReservesAsync(character.CharacterId, character.ShipId, Rig.Station, false, null, null);
        Assert.NotNull(result);
        Assert.True(result.FuelUnits > 0);
        var cargo = await rig.Items.InLocationAsync(character.ShipId, character.CharacterId);
        Assert.Equal(result.FuelUnits, cargo.Where(item => item.TypeId == fuel && item.Flag == CharacterShips.FuelBayFlag).Sum(item => item.Quantity));
        var room = Assert.NotNull(await rig.Ships.RoomAsync(character.CharacterId, character.ShipId, CharacterShips.FuelBayFlag));
        Assert.True(room.Used > 0 && room.Used <= room.Capacity);
        var again = await rig.Ships.RefillReservesAsync(character.CharacterId, character.ShipId, Rig.Station, false, null, null);
        Assert.NotNull(again);
        Assert.Equal(0, again.FuelUnits);
        Assert.Empty(again.Changes);
    }

    [PgFact]
    public async Task Refill_docked_replenishes_owned_existing_stock_with_atomic_idempotent_capacity_and_condition()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync(shipTypeId: 601);
        const int chargeType = 215;
        await rig.Statics.EnsureTypesAsync([chargeType]);
        var created = await rig.Ships.CreateInShipCargoAsync(character.CharacterId, character.ShipId, chargeType, 1, checkCapacity: true);
        Assert.NotNull(created);
        var original = new Eve.Fitting.ShipCondition(0.25, 0.2, 0.6, 0.3, false);
        await rig.Ships.SetShipConditionAsync(character.ShipId, original);
        var wrong = await rig.NewCharacterAsync(name: "Other Pilot", account: 2);
        Assert.Null(await rig.Ships.RefillReservesAsync(wrong.CharacterId, character.ShipId, Rig.Station, false, null, null));
        Assert.Null(await rig.Ships.RefillReservesAsync(character.CharacterId, character.ShipId, Rig.Station + 1, false, null, null));

        var results = await Task.WhenAll(
            rig.Ships.RefillReservesAsync(character.CharacterId, character.ShipId, Rig.Station, false, null, null),
            rig.Ships.RefillReservesAsync(character.CharacterId, character.ShipId, Rig.Station, false, null, null));
        Assert.All(results, result => Assert.NotNull(result));
        Assert.Single(results, result => result!.AmmoUnits > 0);
        Assert.Single(results, result => result!.AmmoUnits == 0);
        var changed = Assert.Single(results, result => result!.AmmoUnits > 0)!;
        Assert.Equal(original, changed.Before);
        Assert.Equal(original with { Charge = 1 }, changed.After);
        var cargo = await rig.Items.InLocationAsync(character.ShipId, character.CharacterId);
        Assert.Equal(1 + changed.AmmoUnits, cargo.Where(item => item.TypeId == chargeType && item.Flag is 5 or 143).Sum(item => item.Quantity));
        foreach (var flag in new[] { 5, 143 })
        {
            var room = Assert.NotNull(await rig.Ships.RoomAsync(character.CharacterId, character.ShipId, flag));
            Assert.True(room.Used <= room.Capacity + 1e-7);
        }
        Assert.Empty((await rig.Ships.RefillReservesAsync(character.CharacterId, character.ShipId, Rig.Station, false, null, null))!.Changes);
    }
}
