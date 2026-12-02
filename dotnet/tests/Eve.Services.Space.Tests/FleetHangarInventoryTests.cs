using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Space.Tests;

public class FleetHangarInventoryTests
{
    [PgFact]
    public async Task A_fleet_member_can_use_only_the_shared_ship_hangar_until_access_is_revoked()
    {
        await using var rig = await Rig.CreateAsync();
        await PgShipConfigurationStore.MigrateAsync(rig.Source, rig.SpaceItems.Schema);
        var settings = new PgShipConfigurationStore(rig.Source, rig.SpaceItems.Schema);
        var owner = await rig.NewCharacterAsync(shipTypeId: 23757);
        var guest = await rig.NewCharacterAsync(name: nameof(FleetHangarInventoryTests)[..16], account: 2);
        rig.Containers.FleetIdForCharacterAsync = (_, _) => Task.FromResult<long?>(1);
        var contents = (await rig.Ships.GrantAsync(guest.CharacterId, 34, 10, singleton: false))!.Single().After;
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(guest.CharacterId, contents.Id, Rig.Station, guest.ShipId, ItemFlags.Cargo, null));
        var privateCargo = await rig.GiveCargoAsync(owner.CharacterId, owner.ShipId);

        var ownerSession = await rig.SessionAsync(owner, 1);
        var guestSession = await rig.SessionAsync(guest, 2);
        foreach (var (session, shipId) in new[] { (ownerSession, owner.ShipId), (guestSession, guest.ShipId) })
        {
            var ship = await rig.BindShipAsync(session);
            await rig.ShipCallAsync(session, "Undock", ship, InventoryWire.Id(shipId), PyBool.False);
            await rig.BindBeyonceAsync(session);
        }

        var fromId = new PyValue[] { InventoryWire.Id(owner.ShipId), new PyInt(0) };
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(guestSession, "GetInventoryFromId", null, fromId).AsTask());
        await settings.PatchAsync(owner.ShipId, null, null, true, null);
        var shared = Rig.OidOf(await rig.InventoryCallAsync(guestSession, "GetInventoryFromId", null, fromId));
        var own = await rig.BindInventoryShipInSpaceAsync(guestSession);
        var fleet = Py.Dict(("flag", new PyInt(CharacterShips.FleetHangarFlag)));
        var cargo = Py.Dict(("flag", new PyInt(ItemFlags.Cargo)));
        Assert.IsType<PyObject>(await rig.InventoryCallAsync(guestSession, "GetCapacity", shared, [], fleet));
        Assert.Equal(PyNone.Instance, await rig.InventoryCallAsync(guestSession, "GetCapacity", shared, [], cargo));
        Assert.Empty(Assert.IsType<PyList>(await rig.InventoryCallAsync(guestSession, "List", shared, [])).Items);

        Assert.Equal(InventoryWire.Id(contents.Id), await rig.InventoryCallAsync(guestSession, "Add", shared,
            [InventoryWire.Id(contents.Id), InventoryWire.Id(guest.ShipId)], fleet));
        var deposited = (await rig.Items.GetAsync(contents.Id))!;
        Assert.Equal((owner.CharacterId, owner.ShipId, CharacterShips.FleetHangarFlag), (deposited.OwnerId, deposited.LocationId, deposited.Flag));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(
            await rig.InventoryCallAsync(guestSession, "List", shared, [])).Items));
        Assert.Equal(contents.Id, Events.Number(row.Values[0]));
        Assert.Equal(PyNone.Instance, await rig.InventoryCallAsync(guestSession, "Add", own,
            [InventoryWire.Id(privateCargo), InventoryWire.Id(owner.ShipId)], cargo));
        Assert.Equal(PyBool.True, await rig.InventoryCallAsync(guestSession, "MultiAdd", own,
            [new PyList([InventoryWire.Id(contents.Id)]), InventoryWire.Id(owner.ShipId)], cargo));
        Assert.Equal(guest.CharacterId, (await rig.Items.GetAsync(contents.Id))!.OwnerId);

        await settings.PatchAsync(owner.ShipId, null, null, false, null);
        Assert.Equal(PyNone.Instance, await rig.InventoryCallAsync(guestSession, "GetCapacity", shared, [], fleet));
        Assert.Equal(PyNone.Instance, await rig.InventoryCallAsync(guestSession, "Add", shared,
            [InventoryWire.Id(contents.Id), InventoryWire.Id(guest.ShipId)], fleet));
        Assert.Equal(guest.ShipId, (await rig.Items.GetAsync(contents.Id))!.LocationId);
    }
}
