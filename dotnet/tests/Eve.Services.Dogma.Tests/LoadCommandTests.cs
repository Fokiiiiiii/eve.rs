using Eve.Inventory;
using Eve.Marshal;
using Eve.Ships;

namespace Eve.Services.Dogma.Tests;

public class LoadCommandTests
{
    [PgFact]
    public async Task Load_returns_real_cargo_ids_and_unload_moves_the_stack_to_the_hangar()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: 587);
        var docked = Rig.Session(pilot.CharacterId);
        docked.Set("shipid", new PyLong(pilot.ShipId));
        var loaded = Assert.IsType<PyList>(await rig.SlashValueAsync(docked, "/load me Antimatter Charge S 10"));
        var id = CreateItemTests.Id(Assert.Single(loaded.Items));
        var cargo = Assert.IsType<Item>(await rig.Items.GetAsync(id));
        Assert.Equal(pilot.ShipId, cargo.LocationId);
        Assert.Equal(ItemFlags.Cargo, cargo.Flag);
        Assert.Equal(10, cargo.Quantity);
        Assert.Empty((await rig.Ships.LoadAsync(pilot.CharacterId))!.Charges);

        Assert.Equal("Unloaded 1 cargo stack to your hangar.", await rig.SlashAsync(docked, $"/unload me {id}"));
        var unloaded = Assert.IsType<Item>(await rig.Items.GetAsync(id));
        Assert.Equal(Rig.Station, unloaded.LocationId);
        Assert.Equal(ItemFlags.Hangar, unloaded.Flag);
    }

    [PgFact]
    public async Task Staff_fit_in_space_uses_the_active_ship_and_unfits_into_its_hold()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: 587);
        Assert.NotNull((await rig.Ships.UndockAsync(pilot.CharacterId)).Moved);
        var session = Rig.Session(pilot.CharacterId, station: null);
        var hull = Assert.IsType<Item>(await rig.Items.GetAsync(pilot.ShipId));
        session.Set("shipid", new PyLong(hull.Id));
        session.Set("solarsystemid", Py.Number(hull.LocationId));
        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        Assert.StartsWith("Created and fitted", await rig.SlashAsync(session, $"/fit \"{hull.Id}\" Light Neutron Blaster I flag=28"));
        var fitted = Assert.Single((await rig.Ships.LoadAsync(pilot.CharacterId))!.Fitted);
        Assert.Equal(28, fitted.Flag);
        Assert.StartsWith("Unfitted", await rig.SlashAsync(session, $"/unfit {hull.Id} {fitted.Id}"));
        Assert.Equal(ItemFlags.Cargo, Assert.IsType<Item>(await rig.Items.GetAsync(fitted.Id)).Flag);
        Assert.Empty((await rig.Ships.LoadAsync(pilot.CharacterId))!.Fitted);
    }

    [PgFact]
    public async Task Copycat_remaps_group_members_and_preserves_the_exact_mutation_roll()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: 587);
        var session = Rig.Session(pilot.CharacterId);
        session.Set("shipid", new PyLong(pilot.ShipId));
        foreach (var flag in new[] { 27, 28 })
            Assert.StartsWith("Created and fitted", await rig.SlashAsync(session, $"/fit me Light Neutron Blaster I flag={flag}"));
        var source = (await rig.Ships.LoadAsync(pilot.CharacterId))!.Fitted;
        await rig.Ships.UpdateWeaponBanksAsync(pilot.ShipId, _ =>
            new Dictionary<long, IReadOnlyList<long>> { [source[0].Id] = [source[1].Id] });
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.Mutations.InsertAsync(connection, transaction, new Eve.Inventory.Mutation.ItemMutationRecord(
                source[0].Id, 1, 2, source[0].TypeId, 3, pilot.CharacterId, 4,
                new Dictionary<int, double> { [9] = 1.25 }, new Dictionary<int, double> { [9] = 100 },
                new Dictionary<int, double> { [9] = 125 }, new Dictionary<int, double> { [9] = 0.75 }));
            await transaction.CommitAsync();
        }
        Assert.StartsWith("Copied ship", await rig.SlashAsync(session, $"/copyship {pilot.ShipId} 1"));
        var hull = Assert.Single(await rig.Items.InLocationAsync(Rig.Station, pilot.CharacterId),
            row => row.TypeId == 587 && row.Id != pilot.ShipId);
        var copied = (await rig.Items.InLocationAsync(hull.Id, pilot.CharacterId)).OrderBy(row => row.Flag).ToArray();
        var group = Assert.Single(await rig.Ships.WeaponBanksAsync(hull.Id));
        Assert.Equal(copied[0].Id, group.Key);
        Assert.Equal(copied[1].Id, Assert.Single(group.Value));
        var mutation = await rig.Items.Mutations.GetAsync(copied[0].Id);
        Assert.Equal(0.75, mutation!.RollFractions![9]);
        Assert.Equal(125, mutation.MutatedValues[9]);
    }

    [PgFact]
    public async Task Clipfit_creates_the_fitted_ship_and_puts_each_item_in_its_own_hold()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: 587);
        var session = Rig.Session(pilot.CharacterId);
        async Task<(string Reply, Item[] Aboard)> ClipFitAsync(int hull, string rows)
        {
            var before = (await rig.Items.InLocationAsync(Rig.Station, pilot.CharacterId)).Select(row => row.Id).ToHashSet();
            var reply = await rig.SlashAsync(session, $"/clipfit {hull} {rows} {Convert.ToBase64String("My fit"u8)}");
            var ship = Assert.Single(await rig.Items.InLocationAsync(Rig.Station, pilot.CharacterId), row => !before.Contains(row.Id));
            Assert.Equal((hull, "My fit", ItemFlags.Hangar), (ship.TypeId, ship.CustomName, ship.Flag));
            return (reply, [.. await rig.Items.InLocationAsync(ship.Id, pilot.CharacterId)]);
        }

        // Rifter: a gun, and its ammunition in the cargo hold
        var rifter = await ClipFitAsync(587, "185:5:100,484:27:1");
        Assert.Contains(rifter.Aboard, row => (row.TypeId, row.Flag, row.Singleton) == (484, 27, true));
        Assert.Contains(rifter.Aboard, row => (row.TypeId, row.Flag, row.Quantity) == (185, ItemFlags.Cargo, 100));
        // Thanatos: fighters in their bay, fuel in the fuel bay, and nothing lost
        var carrier = await ClipFitAsync(23911, "23055:158:9,17887:5:8000,2488:87:5");
        Assert.Contains(carrier.Aboard, row => (row.TypeId, row.Flag, row.Quantity) == (23055, CharacterShips.FighterBayFlag, 9));
        Assert.Equal(8000, carrier.Aboard.Where(row => row.TypeId == 17887).Sum(row => row.Quantity));
        Assert.Contains(carrier.Aboard, row => row.TypeId == 17887 && row.Flag == 133);
        Assert.Equal(5, carrier.Aboard.Where(row => row.TypeId == 2488).Sum(row => row.Quantity));
        // Vexor: drones in the drone bay
        Assert.Contains((await ClipFitAsync(626, "2488:87:5")).Aboard, row => (row.TypeId, row.Flag, row.Quantity) == (2488, CharacterShips.DroneBayFlag, 5));

        Assert.StartsWith("Reading", await rig.SlashAsync(session, "/clipfit"));
        Assert.StartsWith("Usage", await rig.SlashAsync(session, "/clipfit 587 484:27:2"));
        Assert.StartsWith("Usage", await rig.SlashAsync(session, "/clipfit 587 hello"));
        Assert.Equal("Only ship fittings can be created.", await rig.SlashAsync(session, "/clipfit 484 484:27:1"));
    }

    [PgFact]
    public async Task Legacy_dna_reports_slot_gaps_and_copycat_creates_a_separate_fitted_ship()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: 587);
        var docked = Rig.Session(pilot.CharacterId);
        docked.Set("shipid", new PyLong(pilot.ShipId));
        Assert.StartsWith("Created and fitted", await rig.SlashAsync(docked, $"/fit {pilot.ShipId} Light Neutron Blaster I flag=28"));
        var source = (await rig.Ships.LoadAsync(pilot.CharacterId))!;
        var fitted = Assert.Single(source.Fitted);
        Assert.Equal(28, fitted.Flag);
        Assert.Equal($"DNA:587:0:{fitted.TypeId}", await rig.SlashAsync(docked, $"/getshipsetup {pilot.ShipId}"));
        Assert.StartsWith("Copied ship", await rig.SlashAsync(docked, $"/copyship {pilot.ShipId} 1"));
        var copied = Assert.Single(await rig.Items.InLocationAsync(Rig.Station, pilot.CharacterId),
            item => item.TypeId == 587 && item.Id != pilot.ShipId);
        var copiedItem = Assert.Single(await rig.Items.InLocationAsync(copied.Id, pilot.CharacterId));
        Assert.Equal(fitted.TypeId, copiedItem.TypeId);
        Assert.Equal(fitted.Flag, copiedItem.Flag);
        Assert.NotEqual(fitted.Id, copiedItem.Id);
    }
}
