using Eve.Inventory;
using Eve.Marshal;

namespace Eve.Services.Dogma.Tests;

public class CreateItemTests
{
    private const int Turret = 3301;

    [PgFact]
    public async Task Create_and_createitem_return_the_item_id_in_cargo_and_hangar()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var inSpace = Rig.Session(pilot.CharacterId, station: null);
        inSpace.Set("shipid", new PyLong(pilot.ShipId));
        var cargoId = Id(await rig.SlashValueAsync(inSpace, "/createitem Small Hybrid Turret 2"));
        var cargo = Assert.IsType<Item>(await rig.Items.GetAsync(cargoId));
        Assert.Equal((pilot.ShipId, ItemFlags.Cargo, Turret, 2L), (cargo.LocationId, cargo.Flag, cargo.TypeId, cargo.Quantity));

        var docked = Rig.Session(pilot.CharacterId);
        var hangarId = Id(await rig.SlashValueAsync(docked, "/create Small Hybrid Turret 3"));
        var hangar = Assert.IsType<Item>(await rig.Items.GetAsync(hangarId));
        Assert.Equal(((long)Rig.Station, ItemFlags.Hangar, Turret, 3L), (hangar.LocationId, hangar.Flag, hangar.TypeId, hangar.Quantity));
    }

    [PgFact]
    public async Task Fitting_spawner_can_assemble_the_two_packaged_hulls_by_their_returned_ids()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var docked = Rig.Session(pilot.CharacterId);
        var first = Id(await rig.SlashValueAsync(docked, $"/createitem {Rig.Ibis} 1"));
        var second = Id(await rig.SlashValueAsync(docked, $"/createitem {Rig.Ibis} 1"));
        Assert.NotEqual(first, second);
        Assert.False(Assert.IsType<Item>(await rig.Items.GetAsync(first)).Singleton);
        Assert.False(Assert.IsType<Item>(await rig.Items.GetAsync(second)).Singleton);
        var assembled = await rig.Ships.AssembleAsync(pilot.CharacterId, Rig.Station, [first, second], [], null);
        Assert.Equal(new[] { first, second }, assembled.Select(result => result.ItemId));
    }

    [PgFact]
    public async Task Invalid_creation_uses_a_user_error_and_does_not_return_a_fake_id()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var nowhere = Rig.Session(pilot.CharacterId, station: null);
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.SlashValueAsync(nowhere, "/createitem"));
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.SlashValueAsync(nowhere, "/createitem Small Hybrid Turret"));
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.SlashValueAsync(Rig.Session(pilot.CharacterId), "/createitem Nonsense Item"));
    }

    [PgFact]
    public async Task Multifit_validates_every_pair_before_granting_packaged_hulls_and_equipment()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = Rig.Session(pilot.CharacterId);
        session.Set("accountRole", new PyLong(0));
        var command = $"/giveitem {Rig.Ibis}|2,{Turret}|3,{Turret}|1";
        var before = await rig.Items.InLocationAsync(Rig.Station, pilot.CharacterId);
        Assert.Equal(Slash.SlashService.NotGameMaster, await rig.SlashAsync(session, command));
        session.Set("accountRole", new PyLong(GameMasterRoles.Qa));
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.SlashValueAsync(session, command + ",1|0"));
        Assert.Equal(before.Count, (await rig.Items.InLocationAsync(Rig.Station, pilot.CharacterId)).Count);
        Assert.Equal("Granted 2 multifit stacks.", await rig.SlashAsync(session, command));
        var added = (await rig.Items.InLocationAsync(Rig.Station, pilot.CharacterId)).ExceptBy(before.Select(row => row.Id), row => row.Id).ToList();
        Assert.Equal(2, added.Count);
        Assert.Equal(2, Assert.Single(added, row => row.TypeId == Rig.Ibis && !row.Singleton).Quantity);
        Assert.Equal(4, Assert.Single(added, row => row.TypeId == Turret).Quantity);
    }

    internal static long Id(PyValue value) => value is PyInt number ? number.Value : Assert.IsType<PyLong>(value).Value;
}
