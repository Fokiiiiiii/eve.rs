using Eve.Inventory;

namespace Eve.Ships.Tests;

/// <summary>A gas harvester delivers raw gas into the mining hold.</summary>
public class GasCloudMiningTests
{
    private const int GasCloudHarvesterI = 60313;
    private const int AmberCytoserocin = 25268;

    [PgFact]
    public async Task A_gas_cloud_yields_raw_gas_into_the_hold_and_its_units_go_down()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Statics.EnsureTypesAsync([GasCloudHarvesterI, AmberCytoserocin]);
        Assert.NotNull(await rig.Statics.CompressedTypeOfAsync(AmberCytoserocin));
        var c = await rig.NewCharacterAsync(shipTypeId: 33697);
        await rig.Ships.UndockAsync(c.CharacterId);
        var system = (int)(await rig.Items.GetAsync(c.ShipId))!.LocationId;
        var harvester = await rig.GiveAsync(c.CharacterId, GasCloudHarvesterI, singleton: true, quantity: 1, location: c.ShipId, flag: ItemFlags.HiSlot0);
        var schema = $"sp_{Guid.NewGuid():N}"[..14];
        rig.KeepSchemas(schema);
        await PgSpaceItemStore.MigrateAsync(rig.Source, schema);
        var spaceItems = new PgSpaceItemStore(rig.Source, schema);
        var ledger = new PgWorkCycleLedger(rig.Source, schema);
        var cloud = (await rig.Ships.CreateAsteroidAsync(AmberCytoserocin, system, 0, 1000, [1000, 2000, 3000], [1, 0, 0], 25, spaceItems)).Item.Id;

        var mined = await rig.Ships.MineAsteroidAsync(
            c.CharacterId, c.ShipId, system, harvester, cloud, MiningSource.Module,
            new MiningNumbers(10, 0, 0, 0, 0), new MiningRolls(0.5, 0.5, 0.5, 0.5, 0.5), 1, ledger, spaceItems, rig.Facts, 0);

        Assert.True(mined.Accepted, mined.Reason);
        Assert.Equal(AmberCytoserocin, mined.OreTypeId);
        Assert.True(mined.DeliveredUnits > 0);
        Assert.Contains(await rig.Items.InContainerAsync(c.ShipId), item => item.TypeId == AmberCytoserocin && item.Quantity == mined.DeliveredUnits && item.Flag == 134);
        Assert.Equal(1000 - mined.DeliveredUnits, (await rig.Items.GetAsync(cloud))!.Quantity);

        var next = await rig.Ships.MineAsteroidAsync(
            c.CharacterId, c.ShipId, system, harvester, cloud, MiningSource.Module,
            new MiningNumbers(10, 0, 0, 0, 0), new MiningRolls(0.5, 0.5, 0.5, 0.5, 0.5), 2, ledger, spaceItems, rig.Facts, 0);

        Assert.True(next.Accepted, next.Reason);
        var stack = Assert.Single(await rig.Items.InContainerAsync(c.ShipId), item => item.TypeId == AmberCytoserocin && item.Flag == 134);
        Assert.Equal(mined.DeliveredUnits + next.DeliveredUnits, stack.Quantity);
        var change = Assert.Single(next.Change!.Stacks!);
        Assert.Equal(stack.Id, change.After.Id);
        Assert.Equal(mined.DeliveredUnits, change.PreviousQuantity);

        await using var query = rig.Source.CreateCommand($"""
            SELECT type_id, quantity, quantity_wasted, yield_kind
            FROM {schema}.mining_ledger_entries
            WHERE owner_kind = 'character' AND owner_id = $1
            ORDER BY entry_id
            """);
        query.Parameters.AddWithValue(c.CharacterId);
        await using var rows = await query.ExecuteReaderAsync();
        foreach (var cycle in new[] { mined, next })
        {
            Assert.True(await rows.ReadAsync());
            Assert.Equal((long)AmberCytoserocin, rows.GetInt64(0));
            Assert.Equal(cycle.DeliveredUnits, rows.GetInt64(1));
            Assert.Equal(0L, rows.GetInt64(2));
            Assert.Equal("gas", rows.GetString(3));
        }
        Assert.False(await rows.ReadAsync());
    }
}
