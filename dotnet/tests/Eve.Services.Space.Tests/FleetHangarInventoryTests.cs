using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Space.Tests;

public class FleetHangarInventoryTests
{
    [PgFact]
    public async Task The_shared_maintenance_bay_can_be_listed_without_fleet_hangar_access()
    {
        await using var rig = await Rig.CreateAsync();
        await PgShipConfigurationStore.MigrateAsync(rig.Source, rig.SpaceItems.Schema);
        var settings = new PgShipConfigurationStore(rig.Source, rig.SpaceItems.Schema);
        var owner = await rig.NewCharacterAsync(shipTypeId: 28_606);
        var guest = await rig.NewCharacterAsync(name: nameof(FleetHangarInventoryTests)[..16], account: 2);
        rig.Containers.FleetIdForCharacterAsync = (_, _) => Task.FromResult<long?>(1);
        long storedShip;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            storedShip = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(603, owner.CharacterId, owner.ShipId, CharacterShips.ShipMaintenanceBayFlag, 1, Singleton: true));
            await rig.Items.CreateAsync(connection, transaction,
                new NewItem(34, owner.CharacterId, owner.ShipId, CharacterShips.FleetHangarFlag, 1, Singleton: false));
            await transaction.CommitAsync();
        }
        _ = await rig.GiveCargoAsync(owner.CharacterId, owner.ShipId);
        var ownerSession = await rig.SessionAsync(owner, 1);
        var guestSession = await rig.SessionAsync(guest, 2);
        foreach (var (session, shipId) in new[] { (ownerSession, owner.ShipId), (guestSession, guest.ShipId) })
        {
            var ship = await rig.BindShipAsync(session);
            await rig.ShipCallAsync(session, "Undock", ship, InventoryWire.Id(shipId), PyBool.False);
            await rig.BindBeyonceAsync(session);
        }
        await settings.PatchAsync(owner.ShipId, true, false, false, false);

        var shared = Rig.OidOf(await rig.InventoryCallAsync(guestSession, "GetInventoryFromId", null,
            [InventoryWire.Id(owner.ShipId), new PyInt(0)]));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(
            await rig.InventoryCallAsync(guestSession, "List", shared, [])).Items));
        Assert.Equal(storedShip, Events.Number(row.Values[0]));
        var maintenanceFlag = new PyInt(CharacterShips.ShipMaintenanceBayFlag);
        Assert.IsType<PyObject>(await rig.InventoryCallAsync(guestSession, "GetCapacity", shared, [maintenanceFlag]));
        Assert.Same(PyNone.Instance, await rig.InventoryCallAsync(guestSession, "GetCapacity", shared, [new PyInt(CharacterShips.FleetHangarFlag)]));

        await settings.PatchAsync(owner.ShipId, false, null, null, null);
        Assert.Empty(Assert.IsType<PyList>(await rig.InventoryCallAsync(guestSession, "List", shared, [])).Items);
        Assert.Same(PyNone.Instance, await rig.InventoryCallAsync(guestSession, "GetCapacity", shared, [maintenanceFlag]));
    }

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
        long containerId;
        long nestedId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            containerId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(3293, guest.CharacterId, guest.ShipId, ItemFlags.Cargo, 1, Singleton: true));
            nestedId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(34, guest.CharacterId, containerId, CharacterShips.ContainerFlag, 1, Singleton: false));
            await transaction.CommitAsync();
        }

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

        Assert.Equal(InventoryWire.Id(containerId), await rig.InventoryCallAsync(guestSession, "Add", shared,
            [InventoryWire.Id(containerId), InventoryWire.Id(guest.ShipId)], fleet));
        var nested = (await rig.Items.GetAsync(nestedId))!;
        Assert.Equal((owner.CharacterId, containerId, CharacterShips.ContainerFlag), (nested.OwnerId, nested.LocationId, nested.Flag));
        Assert.Equal(PyBool.True, await rig.InventoryCallAsync(guestSession, "MultiAdd", own,
            [new PyList([InventoryWire.Id(containerId)]), InventoryWire.Id(owner.ShipId)], cargo));
        Assert.Equal(guest.CharacterId, (await rig.Items.GetAsync(nestedId))!.OwnerId);

        await settings.PatchAsync(owner.ShipId, null, null, false, null);
        Assert.Equal(PyNone.Instance, await rig.InventoryCallAsync(guestSession, "GetCapacity", shared, [], fleet));
        Assert.Equal(PyNone.Instance, await rig.InventoryCallAsync(guestSession, "Add", shared,
            [InventoryWire.Id(contents.Id), InventoryWire.Id(guest.ShipId)], fleet));
        Assert.Equal(guest.ShipId, (await rig.Items.GetAsync(contents.Id))!.LocationId);
    }
}
