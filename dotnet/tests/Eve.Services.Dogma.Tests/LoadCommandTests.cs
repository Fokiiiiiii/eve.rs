using Eve.Inventory;
using Eve.Marshal;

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
