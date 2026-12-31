using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Ships;

namespace Eve.Services.Inventory.Tests;

/// <summary>RPC contracts over real item state; the parent runs these PostgreSQL regressions.</summary>
public class InventoryRpcFixTests
{
    private static async Task<PyValue> Call(Rig rig, ClientSession session, string method,
        string? bound, PyValue[] args, params (string Name, PyValue Value)[] kwargs) =>
        await ((IService)rig.Service).CallAsync(new ServiceCall
        {
            Method = method, Session = session, BoundObjectId = bound, Args = args,
            Kwargs = new PyDict([.. kwargs.Select(pair =>
                new KeyValuePair<PyValue, PyValue>(new PyStr(pair.Name), pair.Value))]),
        });

    private static long Number(PyValue value) => value switch
    {
        PyInt n => n.Value, PyLong n => n.Value, _ => throw new InvalidOperationException(),
    };

    private static Dictionary<string, PyValue> Fields(PyValue row) =>
        Assert.IsType<PyPackedRow>(row).Fields().ToDictionary(field => field.Key, field => field.Value);

    private static IReadOnlyList<PyValue> Rows(PyValue rows) => Assert.IsType<PyList>(rows).Items;

    private static IReadOnlyList<PyValue> SetRows(PyValue value)
    {
        var set = Assert.IsType<PyObjectEx>(value);
        Assert.Equal(ObjectExKind.Ex1, set.Kind);
        var header = Assert.IsType<PyTuple>(set.Header);
        Assert.Equal(new PyToken("__builtin__.set"), header.Items[0]);
        return Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyTuple>(header.Items[1]).Items)).Items;
    }

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public Action<PyValue>? OnSend { get; set; }
        public void Send(PyValue packet) { OnSend?.Invoke(packet); Packets.Add(packet); }
    }

    private static IEnumerable<PyValue> Descendants(PyValue value)
    {
        yield return value;
        IEnumerable<PyValue> children = value switch
        {
            PyObject obj => [obj.Args],
            PyPackedRow row => row.Fields().Select(field => field.Value),
            PyBuffer buffer => [MarshalCodec.Decode(buffer.Value.ToArray())],
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            PyDict dict => dict.Entries.SelectMany(pair => new[] { pair.Key, pair.Value }),
            _ => [],
        };
        foreach (var child in children)
            foreach (var nested in Descendants(child)) yield return nested;
    }

    private static bool Named(PyValue packet, string name) =>
        Descendants(packet).OfType<PyStr>().Any(text => text.Value == name);

    private static ClientSession Session(Sink sink, long? corporation = null)
    {
        var session = new ClientSession(sink) { SessionId = 41, ClientId = 41, UserId = 34, CharacterId = Rig.Character };
        session.Set("stationid", new PyInt(Rig.Station));
        if (corporation is { } corp) session.Set("corporationID", new PyLong(corp));
        return session;
    }

    [PgFact]
    public async Task Flags_kwargs_populate_the_uncached_client_flags_and_positional_flags_take_precedence()
    {
        await using var rig = await Rig.CreateAsync();
        var item = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
        await rig.AddAsync(Rig.Tritanium, Rig.Character + 1, Rig.Station, quantity: 10);
        var session = Rig.Session();
        var bound = await rig.HangarAsync(session);
        var flags = new PyList([new PyInt(ItemFlags.Hangar), new PyInt(ItemFlags.Hangar)]);
        foreach (var args in new[] { Array.Empty<PyValue>(), new PyValue[] { PyNone.Instance } })
        {
            var rows = SetRows(await Call(rig, session, "ListByFlags", bound, args, ("flags", flags)));
            Assert.Equal(item, Number(Fields(Assert.Single(rows))["itemID"]));
        }
        Assert.Empty(SetRows(await Call(rig, session, "ListByFlags", bound, [new PyList([])], ("flags", flags))));
        Assert.Empty(SetRows(await Call(rig, session, "ListByFlags", bound, [], ("flags", new PyInt(ItemFlags.Hangar)))));
        Assert.Equal(PyNone.Instance, await Call(rig, Rig.Session(id: 99), "ListByFlags", bound, [], ("flags", flags)));
    }

    [PgFact]
    public async Task Active_ship_fitted_charges_use_the_dogma_identity_in_both_listing_calls()
    {
        await using var rig = await Rig.CreateAsync();
        const int chargeType = 230;
        const int slot = 27;
        var ship = await rig.AddAsync(Rig.Cockroach, Rig.Character, Rig.Station, singleton: true);
        var inactiveShip = await rig.AddAsync(Rig.Cockroach, Rig.Character, Rig.Station, singleton: true);
        var charge = await rig.AddAsync(chargeType, Rig.Character, ship, flag: slot, quantity: 8);
        var cargo = await rig.AddAsync(chargeType, Rig.Character, ship, flag: CharacterShips.CargoFlag, quantity: 2);
        var inactiveCharge = await rig.AddAsync(chargeType, Rig.Character, inactiveShip, flag: slot, quantity: 4);
        var session = Rig.Session();
        session.Set("shipid", new PyLong(ship));
        var active = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, new PyLong(ship)));
        var inactive = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, new PyLong(inactiveShip)));
        var expected = Py.Tuple(InventoryWire.Id(ship), new PyInt(slot), new PyInt(chargeType));
        var all = SetRows(await Call(rig, session, "List", active, []));
        var fitted = SetRows(await Call(rig, session, "ListByFlags", active, [new PyList([new PyInt(slot)])]));
        foreach (var row in new[] { Assert.Single(all, value => Fields(value)["flagID"] == new PyInt(slot)), Assert.Single(fitted) })
        {
            var decoded = MarshalCodec.Decode(MarshalCodec.Encode(row));
            Assert.Equal(expected, Fields(decoded)["itemID"]);
            Assert.Equal(8, Number(Fields(decoded)["stacksize"]));
        }
        Assert.Equal(cargo, Number(Fields(Assert.Single(all, value => Fields(value)["flagID"] == new PyInt(CharacterShips.CargoFlag)))["itemID"]));
        var other = SetRows(await Call(rig, session, "ListByFlags", inactive, [new PyList([new PyInt(slot)])]));
        Assert.Equal(inactiveCharge, Number(Fields(Assert.Single(other))["itemID"]));
        Assert.Equal(8, (await rig.Items.GetAsync(charge))!.Quantity);
    }

    [PgFact]
    public async Task ListByFlags_returns_a_python_set_on_the_wire()
    {
        await using var rig = await Rig.CreateAsync();
        var item = await rig.AddAsync(Rig.Cockroach, Rig.Character, Rig.Station, singleton: true);
        var session = Session(new Sink());
        var bound = await rig.HangarAsync(session);

        var response = await Call(rig, session, "ListByFlags", bound, [new PyTuple([new PyInt(ItemFlags.Hangar)])]);
        var set = Assert.IsType<PyObjectEx>(response);
        Assert.Equal(ObjectExKind.Ex1, set.Kind);
        var header = Assert.IsType<PyTuple>(set.Header);
        Assert.Equal(new PyToken("__builtin__.set"), header.Items[0]);
        var constructorArgs = Assert.IsType<PyTuple>(header.Items[1]);
        var rows = Assert.IsType<PyList>(Assert.Single(constructorArgs.Items));
        Assert.Equal(item, Number(Fields(Assert.Single(rows.Items))["itemID"]));
        Assert.Empty(set.List);
        Assert.Empty(set.Dict);
        var decoded = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(response)));
        Assert.Equal(ObjectExKind.Ex1, decoded.Kind);
        Assert.Equal(item, Number(Fields(Assert.Single(SetRows(decoded)))["itemID"]));

        var empty = await Call(rig, session, "ListByFlags", bound, [new PyTuple([new PyInt(ItemFlags.Cargo)])]);
        Assert.Equal(InventoryWire.EmptySet(), empty);
    }

    [PgFact]
    public async Task GetInventory_binds_the_docked_capsuleer_deliveries_container()
    {
        var canManageDeliveries = false;
        await using var rig = await Rig.CreateAsync(activeShip: true,
            capsuleerDeliveriesAccess: (character, corporation, _) =>
                ValueTask.FromResult(character == Rig.Character && corporation == Rig.Corporation && canManageDeliveries));
        var delivered = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station,
            flag: ItemFlags.CapsuleerDeliveries);
        const long structureId = 900_001_888;
        var structureDelivery = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, structureId,
            flag: ItemFlags.CapsuleerDeliveries);
        await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.OtherStation,
            flag: ItemFlags.CapsuleerDeliveries);
        await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station, flag: ItemFlags.CorpDeliveries);
        var session = Session(new Sink(), Rig.Corporation);

        var bound = await rig.CallAsync(session, "GetInventory", null, new PyInt(10015));
        var oid = Rig.OidOf(bound);
        Assert.Equal(InventoryWire.EmptySet(), await Call(rig, session, "List", oid, [new PyInt(ItemFlags.CapsuleerDeliveries)]));

        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var shipInventory = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));
        Assert.Equal(PyBool.False, await Call(rig, session, "MultiAdd", shipInventory,
            [new PyList([InventoryWire.Id(delivered)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag))));
        Assert.Equal((Rig.Corporation, Rig.Station, ItemFlags.CapsuleerDeliveries),
            ((await rig.Items.GetAsync(delivered))!.OwnerId, (await rig.Items.GetAsync(delivered))!.LocationId, (await rig.Items.GetAsync(delivered))!.Flag));

        canManageDeliveries = true;
        var visible = Assert.IsType<PyList>(await Call(rig, session, "List", oid,
            [new PyInt(ItemFlags.CapsuleerDeliveries)]));
        Assert.Equal(delivered, Number(Fields(Assert.Single(visible.Items))["itemID"]));

        var structureSession = Rig.Session(station: null, corporation: Rig.Corporation);
        structureSession.Set("structureid", InventoryWire.Id(structureId));
        var structureInventory = Rig.OidOf(await rig.CallAsync(structureSession, "GetInventory", null,
            new PyInt(InvBrokerService.ContainerStructure)));
        var structureRows = SetRows(await Call(rig, structureSession, "ListByFlags", structureInventory,
            [new PyList([new PyInt(ItemFlags.CapsuleerDeliveries)])]));
        Assert.Equal(structureDelivery, Number(Fields(Assert.Single(structureRows))["itemID"]));

        Assert.Equal(PyBool.True, await Call(rig, session, "MultiAdd", shipInventory,
            [new PyList([InventoryWire.Id(delivered)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag))));
        var moved = (await rig.Items.GetAsync(delivered))!;
        Assert.Equal((Rig.Character, ship, CharacterShips.CargoFlag), (moved.OwnerId, moved.LocationId, moved.Flag));

        Assert.IsType<PySubStruct>(bound);
    }

    [PgFact]
    public async Task Add_from_capsuleer_deliveries_checks_take_access_again_under_lock()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var allowLockedTake = false;
        var lockedChecks = 0;
        IService service = new InvBrokerService(rig.Items, new ItemTypeCatalog(new SdeReader(rig.Source)), Rig.Stations,
            rig.Ships, rig.Statics, () => Rig.ClockMs,
            capsuleerDeliveriesAccess: (character, corporation, _) =>
                ValueTask.FromResult(character == Rig.Character && corporation == Rig.Corporation))
        {
            LockCorporationHangarTakeAsync = (_, _, character, corporation, location, flag, _) =>
            {
                Assert.Equal((Rig.Character, Rig.Corporation, Rig.Station, ItemFlags.CapsuleerDeliveries),
                    (character, corporation, location, flag));
                lockedChecks++;
                return Task.FromResult(allowLockedTake);
            },
        };
        var delivered = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station, ItemFlags.CapsuleerDeliveries, 5);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var sink = new Sink();
        var session = Session(sink, Rig.Corporation);
        var inventory = Rig.OidOf(await service.CallAsync(new ServiceCall
        {
            Method = "GetInventoryFromId", Session = session, Args = [InventoryWire.Id(ship)],
        }));
        var add = new ServiceCall
        {
            Method = "Add", Session = session, BoundObjectId = inventory,
            Args = [InventoryWire.Id(delivered), InventoryWire.Id(Rig.Station)],
            Kwargs = new PyDict([new(new PyStr("flag"), new PyInt(CharacterShips.CargoFlag)),
                new(new PyStr("qty"), new PyInt(2))]),
        };

        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(add).AsTask());
        Assert.Equal("FakeItemNotFound", denied.Error.UserErrorMessage);
        Assert.Equal(5, (await rig.Items.GetAsync(delivered))!.Quantity);
        Assert.DoesNotContain(sink.Packets, packet => Named(packet, "OnItemChange"));

        allowLockedTake = true;
        var moved = (await rig.Items.GetAsync(Number(await service.CallAsync(add))))!;
        Assert.Equal((Rig.Character, ship, CharacterShips.CargoFlag, 2L),
            (moved.OwnerId, moved.LocationId, moved.Flag, moved.Quantity));
        var remaining = (await rig.Items.GetAsync(delivered))!;
        Assert.Equal((Rig.Corporation, Rig.Station, ItemFlags.CapsuleerDeliveries, 3L),
            (remaining.OwnerId, remaining.LocationId, remaining.Flag, remaining.Quantity));
        Assert.Equal(2, lockedChecks);
        Assert.Equal(2, sink.Packets.Count(packet => Named(packet, "OnItemChange")));
    }

    [PgFact]
    public async Task MultiAdd_skips_a_denied_corporation_item_and_moves_later_personal_items()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var first = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 4);
        var denied = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station,
            flag: ItemFlags.CorpSAG1, quantity: 4);
        var last = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 6);
        var sink = new Sink();
        var session = Session(sink, Rig.Corporation);
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));

        var response = await Call(rig, session, "MultiAdd", bound,
            [new PyList([InventoryWire.Id(first), InventoryWire.Id(denied), InventoryWire.Id(last)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag)));

        Assert.Equal(PyBool.True, response);
        Assert.Equal((ship, 4L, Rig.Character),
            ((await rig.Items.GetAsync(first))!.LocationId, (await rig.Items.GetAsync(first))!.Quantity, (await rig.Items.GetAsync(first))!.OwnerId));
        Assert.Equal((Rig.Station, 4L, Rig.Corporation),
            ((await rig.Items.GetAsync(denied))!.LocationId, (await rig.Items.GetAsync(denied))!.Quantity, (await rig.Items.GetAsync(denied))!.OwnerId));
        Assert.Equal((ship, 6L, Rig.Character),
            ((await rig.Items.GetAsync(last))!.LocationId, (await rig.Items.GetAsync(last))!.Quantity, (await rig.Items.GetAsync(last))!.OwnerId));
        var itemChanges = sink.Packets.Where(packet => Named(packet, "OnItemChange")).ToArray();
        Assert.Equal(2, itemChanges.Length);
        Assert.Equal([first, last], itemChanges.SelectMany(Descendants).OfType<PyPackedRow>()
            .Select(row => Number(Fields(row)["itemID"])).Distinct().ToArray());
    }

    [PgFact]
    public async Task GetAssetWorth_counts_dockable_asset_roots_only_and_keeps_fractional_isk()
    {
        await using var rig = await Rig.CreateAsync();
        const int fractionalPriceTypeId = 353774; // V24.01 SDE types: unpublished 20GJ Neutron Blaster, basePrice 16873.5.
        const long systemId = 30_100_032;
        var catalog = new ItemTypeCatalog(new SdeReader(rig.Source));
        var prices = await catalog.GetAsync([fractionalPriceTypeId, Rig.Cockroach]);
        var fractionalPrice = Assert.IsType<ItemType>(prices.GetValueOrDefault(fractionalPriceTypeId)).BasePrice;
        var shipPrice = Assert.IsType<ItemType>(prices.GetValueOrDefault(Rig.Cockroach)).BasePrice;
        Assert.NotEqual(decimal.Truncate(fractionalPrice), fractionalPrice);

        var dockedItem = await rig.AddAsync(fractionalPriceTypeId, Rig.Character, Rig.Station);
        var dockedShip = await rig.AddAsync(Rig.Cockroach, Rig.Character, Rig.Station, singleton: true);
        var dockedCargo = await rig.AddAsync(fractionalPriceTypeId, Rig.Character, dockedShip,
            flag: CharacterShips.CargoFlag, quantity: 2);
        var spaceShip = await rig.AddAsync(Rig.Cockroach, Rig.Character, systemId, singleton: true);
        var spaceCargo = await rig.AddAsync(fractionalPriceTypeId, Rig.Character, spaceShip,
            flag: CharacterShips.CargoFlag, quantity: 3);
        Assert.All([dockedItem, dockedShip, dockedCargo, spaceShip, spaceCargo], id => Assert.True(id > 0));

        var session = Session(new Sink());
        var binding = Assert.IsType<PyTuple>(await rig.CallAsync(session, "MachoBindObject", null,
            new PyTuple([InventoryWire.Id(Rig.Character), new PyInt(10002)]),
            new PyTuple([new PyStr("ListStations"), new PyTuple([]), PyNone.Instance])));
        var bound = Rig.OidOf(binding.Items[0]);
        var response = Assert.IsType<PyTuple>(await Call(rig, session, "GetAssetWorth", bound, []));

        Assert.Equal(new PyReal((double)Math.Round(fractionalPrice * 3m + shipPrice, 2, MidpointRounding.AwayFromZero)), response.Items[0]);
    }

    [PgFact]
    public async Task GetDamageForCrystals_omits_invalid_entries_without_discarding_a_valid_crystal()
    {
        await using var rig = await Rig.CreateAsync();
        var session = Session(new Sink());
        const int crystalType = 12552;
        var crystal = await rig.AddAsync(crystalType, Rig.Character, Rig.Station, singleton: true);
        await rig.Ships.SetCustomInfoAsync(crystal, "0.375");

        var empty = Assert.IsType<PyDict>(await Call(rig, session, "GetDamageForCrystals", null, [PyNone.Instance]));
        Assert.Empty(empty.Entries);
        var requested = new PyList([new PyInt(-1), Py.Tuple(new PyLong(crystal), PyNone.Instance)]);
        var result = Assert.IsType<PyDict>(await Call(rig, session, "GetDamageForCrystals", null, [requested]));
        Assert.Equal(new KeyValuePair<PyValue, PyValue>(new PyLong(crystal), new PyReal(0.375)), Assert.Single(result.Entries));
    }

    [PgFact]
    public async Task MultiMerge_rejects_a_full_hold_and_a_batch_that_exceeds_its_remaining_room()
    {
        await using var rig = await Rig.CreateAsync();
        // SDE type 588 holds 120 m3 and Tritanium takes 0.01 m3 per unit.
        const long capacityUnits = 12_000;
        var ship = await rig.AddAsync(588, Rig.Character, Rig.Station, singleton: true);
        var destination = await rig.AddAsync(Rig.Tritanium, Rig.Character, ship,
            flag: CharacterShips.CargoFlag, quantity: capacityUnits - 3);
        var first = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 5);
        var second = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 5);
        var sink = new Sink();
        var session = Session(sink);
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));
        Task<PyValue> Merge(params (long Id, long Quantity)[] moves) => Call(rig, session, "MultiMerge", bound,
            [new PyList(moves.Select(move => (PyValue)Py.Tuple(InventoryWire.Id(move.Id),
                InventoryWire.Id(destination), new PyLong(move.Quantity))).ToArray()), InventoryWire.Id(Rig.Station)]);

        var crowded = await Assert.ThrowsAsync<MachoWrappedException>(() => Merge((first, 2), (second, 2)));
        Assert.Equal("NotEnoughCargoSpace", crowded.Error.UserErrorMessage);
        Assert.Equal(capacityUnits - 3, (await rig.Items.GetAsync(destination))!.Quantity);
        Assert.Equal(5, (await rig.Items.GetAsync(first))!.Quantity);
        Assert.Equal(5, (await rig.Items.GetAsync(second))!.Quantity);
        Assert.DoesNotContain(sink.Packets, packet => Named(packet, "OnItemChange"));

        Assert.Equal(PyBool.True, await Merge((first, 2), (second, 1)));
        Assert.Equal(capacityUnits, (await rig.Items.GetAsync(destination))!.Quantity);
        Assert.Equal(3, (await rig.Items.GetAsync(first))!.Quantity);
        Assert.Equal(4, (await rig.Items.GetAsync(second))!.Quantity);
        Assert.Equal("NotEnoughCargoSpace", (await Assert.ThrowsAsync<MachoWrappedException>(
            () => Merge((first, 1)))).Error.UserErrorMessage);
        Assert.Equal(capacityUnits, (await rig.Items.GetAsync(destination))!.Quantity);
    }

    [PgFact]
    public async Task Corporation_office_stack_calls_cover_legacy_roots_and_project_the_displayed_location()
    {
        const long officeId = 61_000_041, folderId = 62_000_041;
        const int division = ItemFlags.CorpSAG1;
        var office = new NpcCorporationOffice(officeId, folderId, Rig.Corporation, Rig.Station);
        var allowTake = false;
        await using var rig = await Rig.CreateAsync(
            corporationHangarAccess: (_, corporation, station, flag, operation, _) =>
                ValueTask.FromResult(corporation == office.CorporationId && station == office.StationId
                    && flag is division or ItemFlags.CorpSAG2 && (operation != CorporationHangarOperation.Take || allowTake)),
            readOffice: (corporation, station, _) => ValueTask.FromResult<NpcCorporationOffice?>(
                corporation == office.CorporationId && station == office.StationId ? office : null));
        var stationStack = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station, division, 5);
        var officeStack = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, officeId, division, 7);
        var folderStack = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, folderId, division, 11);
        var otherDivision = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, folderId, ItemFlags.CorpSAG2, 13);
        var sink = new Sink();
        var session = Session(sink, Rig.Corporation);
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(officeId)));
        var operation = Py.Tuple(InventoryWire.Id(stationStack), InventoryWire.Id(officeStack), new PyInt(2));
        Task<PyValue> Merge() => Call(rig, session, "MultiMerge", bound, [new PyList([operation]), InventoryWire.Id(officeId)]);
        Task<PyValue> Stack() => Call(rig, session, "StackAll", bound, [new PyInt(division)]);

        Assert.IsType<PyNone>(await Merge());
        Assert.IsType<PyNone>(await Call(rig, session, "StackAll", bound, []));
        Assert.Equal("CrpAccessDenied", (await Assert.ThrowsAsync<MachoWrappedException>(Stack)).Error.UserErrorMessage);
        Assert.Equal(5, (await rig.Items.GetAsync(stationStack))!.Quantity);
        Assert.DoesNotContain(sink.Packets, packet => Named(packet, "OnItemChange"));

        allowTake = true;
        var crossDivision = Py.Tuple(InventoryWire.Id(otherDivision), InventoryWire.Id(officeStack), new PyInt(2));
        Assert.IsType<PyNone>(await Call(rig, session, "MultiMerge", bound,
            [new PyList([crossDivision]), InventoryWire.Id(officeId)]));
        Assert.Equal(PyBool.True, await Merge());
        Assert.Equal(9, (await rig.Items.GetAsync(officeStack))!.Quantity);
        Assert.Equal(3, (await rig.Items.GetAsync(stationStack))!.Quantity);
        Assert.Equal(PyBool.True, await Stack());
        Assert.Equal(23, (await rig.Items.GetAsync(stationStack))!.Quantity);
        Assert.Null(await rig.Items.GetAsync(officeStack));
        Assert.Null(await rig.Items.GetAsync(folderStack));
        Assert.Equal(13, (await rig.Items.GetAsync(otherDivision))!.Quantity);

        var displayed = Fields(Assert.Single(Rows(await rig.CallAsync(session, "List", bound, new PyInt(division)))));
        Assert.Equal(officeId, Number(displayed["locationID"]));
        Assert.Equal(23, Number(displayed["stacksize"]));
        var notices = sink.Packets.Where(packet => Named(packet, "OnItemChange")).ToArray();
        Assert.Equal(6, notices.Length);
        Assert.All(notices.SelectMany(Descendants).OfType<PyPackedRow>(), row =>
            Assert.Contains(Number(Fields(row)["locationID"]), new[] { officeId, CharacterShips.JunkLocation }));
    }

    [PgFact]
    public async Task Large_inventory_requests_move_and_find_visible_items()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var item = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
        var session = Session(new Sink());
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));
        var ids = new PyList([.. Enumerable.Range(1, 500).Select(id => (PyValue)new PyLong(id)), InventoryWire.Id(item)]);

        Assert.Equal(PyBool.True, await Call(rig, session, "MultiAdd", bound, [ids, InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag))));
        Assert.Equal(ship, (await rig.Items.GetAsync(item))!.LocationId);
        Assert.Equal(item, Number(Fields(Assert.Single(Rows(await Call(rig, session, "GetItems", bound, [ids]))))["itemID"]));
        var flags = new PyList([.. Enumerable.Repeat<PyValue>(new PyInt(CharacterShips.CargoFlag), 501)]);
        Assert.Equal(item, Number(Fields(Assert.Single(SetRows(await Call(rig, session, "ListByFlags", bound, [flags]))))["itemID"]));
        Assert.Empty(Assert.IsType<PyDict>(await Call(rig, session, "GetDamageForCrystals", null, [ids])).Entries);
    }

    [PgFact]
    public async Task MultiAdd_honors_both_quantity_names_and_publishes_only_committed_real_split_rows()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var sink = new Sink();
        var session = Session(sink);
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));
        foreach (var key in new[] { "qty", "quantity" })
        {
            var id = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
            sink.Packets.Clear();
            sink.OnSend = packet =>
            {
                foreach (var row in Descendants(packet).OfType<PyPackedRow>())
                {
                    var fields = Fields(row);
                    var saved = Task.Run(() => rig.Items.GetAsync(Number(fields["itemID"]))).GetAwaiter().GetResult();
                    Assert.NotNull(saved);
                    Assert.Equal(saved.Quantity, Number(fields["quantity"]));
                    Assert.Equal(saved.LocationId, Number(fields["locationID"]));
                    Assert.Equal(saved.Flag, Number(fields["flagID"]));
                    Assert.Equal(saved.OwnerId, Number(fields["ownerID"]));
                }
            };
            Assert.Equal(PyBool.True, await Call(rig, session, "MultiAdd", bound,
                [new PyList([InventoryWire.Id(id), InventoryWire.Id(id)]), InventoryWire.Id(Rig.Station)],
                ("flag", new PyInt(CharacterShips.CargoFlag)), (key, key == "qty" ? new PyInt(3) : new PyLong(3))));
            Assert.Equal(7, (await rig.Items.GetAsync(id))!.Quantity);
            Assert.Equal(Rig.Station, (await rig.Items.GetAsync(id))!.LocationId);
            var cargo = (await rig.Items.InContainerAsync(ship)).Where(i => i.TypeId == Rig.Tritanium).ToArray();
            Assert.Contains(cargo, i => i.Id != id && i.Quantity == 3 && i.OwnerId == Rig.Character);
            var next = Rows(await rig.CallAsync(session, "List", bound, new PyInt(CharacterShips.CargoFlag)));
            Assert.Equal(cargo.Select(i => i.Id).Order(), next.Select(row => Number(Fields(row)["itemID"])).Order());
            Assert.Equal(2, sink.Packets.Count(packet => Named(packet, "OnItemChange")));
            sink.OnSend = null;
        }
    }

    [PgFact]
    public async Task MultiAdd_to_personal_hangar_accepts_the_client_hangar_flag()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var first = await rig.AddAsync(Rig.Tritanium, Rig.Character, ship, CharacterShips.CargoFlag, quantity: 10);
        var second = await rig.AddAsync(Rig.Tritanium, Rig.Character, ship, CharacterShips.CargoFlag, quantity: 20);
        var sink = new Sink();
        var session = Session(sink);
        session.Set("shipid", InventoryWire.Id(ship));
        var bound = await rig.HangarAsync(session);
        sink.Packets.Clear();

        Assert.Equal(PyBool.True, await Call(rig, session, "MultiAdd", bound,
            [new PyList([InventoryWire.Id(first), InventoryWire.Id(second)]), InventoryWire.Id(ship)],
            ("flag", new PyInt(ItemFlags.Hangar))));

        Assert.Equal((Rig.Station, ItemFlags.Hangar, 10L),
            ((await rig.Items.GetAsync(first))!.LocationId, (await rig.Items.GetAsync(first))!.Flag, (await rig.Items.GetAsync(first))!.Quantity));
        Assert.Equal((Rig.Station, ItemFlags.Hangar, 20L),
            ((await rig.Items.GetAsync(second))!.LocationId, (await rig.Items.GetAsync(second))!.Flag, (await rig.Items.GetAsync(second))!.Quantity));
        var notifications = sink.Packets.Where(packet => Named(packet, "OnItemChange")).ToArray();
        Assert.Equal(2, notifications.Length);
        Assert.Equal([first, second], notifications.Select(packet =>
            Number(Fields(Assert.Single(Descendants(packet).OfType<PyPackedRow>()))["itemID"])));
    }

    [PgFact]
    public async Task MultiAdd_rejects_nested_cargo_containers_before_moving_any_items()
    {
        await using var rig = await Rig.CreateAsync();
        var containerType = await ContainerType(rig);
        var container = await rig.AddAsync(containerType, Rig.Character, Rig.Station, singleton: true);
        var item = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
        var nested = await rig.AddAsync(containerType, Rig.Character, Rig.Station, singleton: true);
        var sink = new Sink();
        var session = Session(sink);
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(container)));
        sink.Packets.Clear();

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(rig, session, "MultiAdd", bound,
            [new PyList([InventoryWire.Id(item), InventoryWire.Id(nested)]), InventoryWire.Id(Rig.Station)]));

        Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);
        var payload = ((PyTuple)((PyTuple)((PyObjectEx)refusal.Error.Payload).Header).Items[1]).Items;
        Assert.Equal("A cargo container cannot be placed inside another cargo container.",
            ((PyStr)((PyDict)payload[1]).Entries.Single().Value).Value);
        Assert.Empty(sink.Packets);
        Assert.Empty(await rig.Items.InContainerAsync(container));
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(item))!.LocationId);
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(nested))!.LocationId);
    }

    [PgFact]
    public async Task MultiAdd_qty_precedence_null_fallback_and_invalid_amount_keep_existing_authority_rules()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var session = Rig.Session();
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));
        foreach (var (qty, amount) in new (PyValue, long)[] { (new PyInt(2), 2), (PyNone.Instance, 4), (new PyInt(0), 10) })
        {
            var id = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
            Assert.Equal(PyBool.True, await Call(rig, session, "MultiAdd", bound,
                [new PyList([InventoryWire.Id(id)]), InventoryWire.Id(Rig.Station)],
                ("flag", new PyInt(CharacterShips.CargoFlag)), ("qty", qty), ("quantity", new PyInt(4))));
            var source = (await rig.Items.GetAsync(id))!;
            Assert.Equal(amount == 10 ? ship : Rig.Station, source.LocationId);
            Assert.Equal(amount == 10 ? 10 : 10 - amount, source.Quantity);
        }
        var tooSmall = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 2);
        Assert.Equal(PyBool.False, await Call(rig, session, "MultiAdd", bound,
            [new PyList([InventoryWire.Id(tooSmall)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag)), ("qty", new PyInt(3))));
        Assert.Equal(2, (await rig.Items.GetAsync(tooSmall))!.Quantity);
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(tooSmall))!.LocationId);
    }

    [PgFact]
    public async Task MultiAdd_preserves_prior_commits_and_notifications_when_a_later_owner_is_refused()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var own = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
        var foreign = await rig.AddAsync(Rig.Tritanium, Rig.Character + 1, Rig.Station, quantity: 10);
        var elsewhere = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.OtherStation, quantity: 10);
        var sink = new Sink();
        var session = Session(sink);
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));
        Assert.Equal(PyNone.Instance, await Call(rig, session, "MultiAdd", bound,
            [new PyList([InventoryWire.Id(elsewhere), InventoryWire.Id(own), InventoryWire.Id(foreign)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag)), ("qty", new PyInt(3))));
        Assert.Equal(7, (await rig.Items.GetAsync(own))!.Quantity);
        Assert.Equal(10, (await rig.Items.GetAsync(foreign))!.Quantity);
        Assert.Equal(Rig.OtherStation, (await rig.Items.GetAsync(elsewhere))!.LocationId);
        Assert.Equal(2, sink.Packets.Count(packet => Named(packet, "OnItemChange")));
        Assert.Single(Rows(await rig.CallAsync(session, "List", bound, new PyInt(CharacterShips.CargoFlag))));
    }

    private static async Task<int> ContainerType(Rig rig) =>
        (await rig.Statics.TypesInGroupsAsync(["Cargo Container", "Secure Cargo Container", "Freight Container", "Audit Log Secure Container"]))
        .First(type => type.Attributes.GetValueOrDefault(rig.Statics.AttributeId("capacity")!.Value) > 0).TypeId;

    [PgFact]
    public async Task MultiAdd_into_a_docked_container_uses_the_same_real_stack_authority()
    {
        await using var rig = await Rig.CreateAsync();
        var container = await rig.AddAsync(await ContainerType(rig), Rig.Character, Rig.Station, singleton: true);
        var id = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
        var session = Rig.Session();
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(container)));
        Assert.Equal(PyBool.True, await Call(rig, session, "MultiAdd", bound,
            [new PyList([InventoryWire.Id(id)]), InventoryWire.Id(Rig.Station)], ("qty", new PyInt(3))));
        Assert.Equal(7, (await rig.Items.GetAsync(id))!.Quantity);
        var moved = Assert.Single(await rig.Items.InContainerAsync(container));
        Assert.NotEqual(id, moved.Id);
        Assert.Equal((Rig.Character, 3L, 0), (moved.OwnerId, moved.Quantity, moved.Flag));
        Assert.Equal(moved.Id, Number(Fields(Assert.Single(Rows(await rig.CallAsync(session, "List", bound))))["itemID"]));
    }

    [PgFact]
    public async Task Shift_drag_splits_a_stack_inside_the_same_full_docked_container()
    {
        await using var rig = await Rig.CreateAsync();
        // SDE type 3293 holds 390 m3 and Tritanium takes 0.01 m3 per unit.
        const long capacityUnits = 39_000;
        var container = await rig.AddAsync(3293, Rig.Character, Rig.Station, singleton: true);
        var original = await rig.AddAsync(Rig.Tritanium, Rig.Character, container, CharacterShips.ContainerFlag, 10);
        await rig.AddAsync(Rig.Tritanium, Rig.Character, container, CharacterShips.ContainerFlag, capacityUnits - 10);
        var sink = new Sink();
        var session = Session(sink);
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(container)));

        var moved = Number(await Call(rig, session, "Add", bound,
            [InventoryWire.Id(original), InventoryWire.Id(container)], ("qty", new PyInt(3))));
        Assert.NotEqual(original, moved);
        var remainder = (await rig.Items.GetAsync(original))!;
        var split = (await rig.Items.GetAsync(moved))!;
        Assert.Equal((container, Rig.Character, CharacterShips.ContainerFlag, 7L),
            (remainder.LocationId, remainder.OwnerId, remainder.Flag, remainder.Quantity));
        Assert.Equal((container, Rig.Character, CharacterShips.ContainerFlag, 3L),
            (split.LocationId, split.OwnerId, split.Flag, split.Quantity));
        Assert.Equal(capacityUnits, (await rig.Items.InContainerAsync(container)).Sum(item => item.Quantity));
        Assert.Equal(2, sink.Packets.Count(packet => Named(packet, "OnItemChange")));
        Assert.Equal(3, (await rig.Items.InContainerAsync(container)).Count);
    }

    [PgFact]
    public async Task Add_tops_up_a_fitted_charge_from_the_selected_stack_and_only_takes_what_fits()
    {
        const int railgun = 10678, antimatter = 222, slot = ItemFlags.HiSlot0 + 1;
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        await rig.AddAsync(railgun, Rig.Character, ship, flag: slot, singleton: true);
        var fittedCharge = await rig.AddAsync(antimatter, Rig.Character, ship, flag: slot, quantity: 57);
        var source = await rig.AddAsync(antimatter, Rig.Character, ship, flag: CharacterShips.CargoFlag, quantity: 917);
        var sink = new Sink();
        var session = Session(sink);
        session.Set("shipid", InventoryWire.Id(ship));
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));

        async Task<PyValue> TopUpAsync() => await Call(rig, session, "Add", bound,
            [InventoryWire.Id(source), InventoryWire.Id(ship)], ("flag", new PyInt(slot)));

        Assert.Equal(InventoryWire.Id(fittedCharge), await TopUpAsync());
        Assert.Equal(80, (await rig.Items.GetAsync(fittedCharge))!.Quantity);
        Assert.Equal(894, (await rig.Items.GetAsync(source))!.Quantity);
        var notices = sink.Packets.Where(packet => Named(packet, "OnModuleAttributeChanges")).ToArray();
        var chargeKey = Py.Tuple(InventoryWire.Id(ship), new PyInt(slot), new PyInt(antimatter));
        Assert.Contains(notices.SelectMany(Descendants).OfType<PyTuple>(), tuple =>
            tuple.Items.Count == 8 && tuple.Items[2].Equals(chargeKey) &&
            tuple.Items[3].Equals(new PyInt(805)) && tuple.Items[5].Equals(new PyInt(80)) && tuple.Items[6].Equals(new PyInt(57)));

        sink.Packets.Clear();
        Assert.Equal(InventoryWire.Id(fittedCharge), await TopUpAsync());
        Assert.Equal(894, (await rig.Items.GetAsync(source))!.Quantity);
        Assert.Empty(sink.Packets);
    }

    [PgFact]
    public async Task SetLabel_normalizes_ship_names_then_publishes_the_committed_location_name()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var sink = new Sink();
        var session = Session(sink);
        session.Set("shipid", InventoryWire.Id(ship));
        sink.OnSend = packet =>
        {
            if (!Named(packet, "OnCfgDataChanged")) return;
            var saved = Task.Run(() => rig.Items.GetAsync(ship)).GetAwaiter().GetResult()!;
            Assert.Equal("A B", saved.CustomName);
            var row = Assert.Single(Descendants(packet).OfType<PyList>(), value => value.Items.Count == 7);
            Assert.Equal(new PyList([InventoryWire.Id(ship), new PyWString(saved.CustomName!),
                PyNone.Instance, new PyReal(0), new PyReal(0), new PyReal(0), PyNone.Instance]), row);
        };
        Assert.Equal(PyNone.Instance, await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(ship), new PyStr("  A\r\nB  ")));
        Assert.Single(sink.Packets, packet => Named(packet, "OnCfgDataChanged"));
        Assert.Equal(new PyStr("A B"), session.Get("shipName"));
        sink.OnSend = null;
        sink.Packets.Clear();
        foreach (var empty in new PyValue[] { PyNone.Instance, new PyStr(" \r\n ") })
            Assert.Equal(PyNone.Instance, await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(ship), empty));
        Assert.Empty(sink.Packets);
        Assert.Equal("A B", (await rig.Items.GetAsync(ship))!.CustomName);
        await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(ship), new PyStr(new string('x', 40)));
        Assert.Equal(new string('x', 32), (await rig.Items.GetAsync(ship))!.CustomName);
        var hangar = await rig.HangarAsync(session);
        Assert.Contains(Rows(await rig.CallAsync(session, "List", hangar)), row => Number(Fields(row)["itemID"]) == ship);
    }

    [PgFact]
    public async Task SetLabel_container_sends_item_change_before_cfg_and_refuses_foreign_ownership()
    {
        await using var rig = await Rig.CreateAsync();
        var type = await ContainerType(rig);
        var container = await rig.AddAsync(type, Rig.Character, Rig.Station, singleton: true);
        var foreign = await rig.AddAsync(type, Rig.Character + 1, Rig.Station, singleton: true);
        var remote = await rig.AddAsync(type, Rig.Character, Rig.OtherStation, singleton: true);
        var sink = new Sink();
        var session = Session(sink);
        sink.OnSend = packet =>
        {
            if (Named(packet, "OnItemChange") || Named(packet, "OnCfgDataChanged"))
                Assert.Equal(new string('c', 100), Task.Run(() => rig.Items.GetAsync(container)).GetAwaiter().GetResult()!.CustomName);
        };
        await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(container), new PyStr(" " + new string('c', 105) + " "));
        Assert.Equal(2, sink.Packets.Count);
        Assert.True(Named(sink.Packets[0], "OnItemChange"));
        Assert.True(Named(sink.Packets[1], "OnCfgDataChanged"));
        sink.OnSend = null;
        sink.Packets.Clear();
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(foreign), new PyStr("Denied")));
        Assert.Equal("SetNameNotYourStuff", refused.Error.UserErrorMessage);
        var missing = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(long.MaxValue), new PyStr("Missing")));
        Assert.Equal("FakeItemNotFound", missing.Error.UserErrorMessage);
        Assert.Equal(PyNone.Instance, await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(remote), new PyStr("Remote")));
        Assert.Null((await rig.Items.GetAsync(foreign))!.CustomName);
        Assert.Null((await rig.Items.GetAsync(remote))!.CustomName);
        Assert.Empty(sink.Packets);
    }

    [PgFact]
    public async Task SetLabel_corporation_container_requires_take_role_and_keeps_the_authoritative_owner()
    {
        var allowTake = false;
        await using var rig = await Rig.CreateAsync(corporationHangarAccess: (character, corp, station, division, operation, _) =>
            ValueTask.FromResult(character == Rig.Character && corp == Rig.Corporation && station == Rig.Station
                && division == ItemFlags.CorpSAG1 && operation == CorporationHangarOperation.Take && allowTake));
        var container = await rig.AddAsync(await ContainerType(rig), Rig.Corporation, Rig.Station, ItemFlags.CorpSAG1, singleton: true);
        var sink = new Sink();
        var session = Session(sink, Rig.Corporation);
        var denied = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(container), new PyStr("Corp")));
        Assert.Equal("CrpAccessDenied", denied.Error.UserErrorMessage);
        Assert.Empty(sink.Packets);
        Assert.Null((await rig.Items.GetAsync(container))!.CustomName);
        allowTake = true;
        await rig.CallAsync(session, "SetLabel", null, InventoryWire.Id(container), new PyStr("Corp"));
        var saved = (await rig.Items.GetAsync(container))!;
        Assert.Equal((Rig.Corporation, Rig.Station, ItemFlags.CorpSAG1, "Corp"),
            (saved.OwnerId, saved.LocationId, saved.Flag, saved.CustomName));
        Assert.Equal(2, sink.Packets.Count);
    }

    [PgFact]
    public async Task Guarded_name_update_refuses_a_stale_item_instead_of_announcing_a_fabricated_rename()
    {
        await using var rig = await Rig.CreateAsync();
        var id = await rig.AddAsync(Rig.Cockroach, Rig.Character, Rig.Station, singleton: true);
        var before = (await rig.Items.GetAsync(id))!;
        Assert.True(await rig.Items.SetCustomNameAsync(id, "Concurrent"));
        Assert.Null(await rig.Items.SetCustomNameAsync(before, "Stale"));
        Assert.Equal("Concurrent", (await rig.Items.GetAsync(id))!.CustomName);
        var current = (await rig.Items.GetAsync(id))!;
        Assert.Equal(current with { CustomName = "Committed" }, await rig.Items.SetCustomNameAsync(current, "Committed"));
    }

    [PgFact]
    public async Task Guarded_name_update_refuses_changed_custody_and_only_one_concurrent_writer_can_rename_a_snapshot()
    {
        await using var rig = await Rig.CreateAsync();
        var id = await rig.AddAsync(Rig.Cockroach, Rig.Character, Rig.Station, singleton: true);
        var before = (await rig.Items.GetAsync(id))!;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveToOwnerAsync(connection, transaction, id, Rig.Character + 1, Rig.OtherStation, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }
        Assert.Null(await rig.Items.SetCustomNameAsync(before, "Unauthorized"));
        var current = (await rig.Items.GetAsync(id))!;
        Assert.Null(current.CustomName);
        var results = await Task.WhenAll(rig.Items.SetCustomNameAsync(current, "First"), rig.Items.SetCustomNameAsync(current, "Second"));
        var written = Assert.Single(results.OfType<Item>());
        Assert.Equal(written, await rig.Items.GetAsync(id));
        Assert.Equal((Rig.Character + 1, Rig.OtherStation), (written.OwnerId, written.LocationId));
    }

    private static async Task<(long Ship, long Can, long First, long Second)> SpaceBatch(Rig rig)
    {
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var system = Rig.Stations.Get(Rig.Station)!.SolarSystemId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, ship, system, CharacterShips.InSpaceFlag);
            await transaction.CommitAsync();
        }
        var can = await rig.AddAsync(CharacterShips.CargoContainerTypeId, Rig.Character + 1, system,
            CharacterShips.ContainerFlag, singleton: true);
        var first = await rig.AddAsync(Rig.Tritanium, Rig.Character + 1, can, CharacterShips.ContainerFlag, 10);
        var second = await rig.AddAsync(Rig.Tritanium, Rig.Character + 1, can, CharacterShips.ContainerFlag, 10);
        return (ship, can, first, second);
    }

    [PgFact]
    public async Task Space_batch_quantity_splits_real_rows_and_transfers_only_the_selected_units_to_the_pilot()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var batch = await SpaceBatch(rig);
        var changed = Assert.IsType<ShipChanged>(await rig.Ships.MoveAllInSpaceAsync(Rig.Character,
            [batch.First, batch.Second, batch.First, 424242], batch.Can, CharacterShips.CargoFlag, quantity: 3));
        Assert.Equal(4, changed.Stacks!.Count);
        Assert.Contains(changed.Stacks, change => change.After.Id == changed.ItemId && change.After.LocationId == batch.Ship);
        foreach (var id in new[] { batch.First, batch.Second })
        {
            var remaining = (await rig.Items.GetAsync(id))!;
            Assert.Equal((Rig.Character + 1, batch.Can, 7L), (remaining.OwnerId, remaining.LocationId, remaining.Quantity));
        }
        var cargo = await rig.Items.InContainerAsync(batch.Ship);
        Assert.Equal(2, cargo.Count);
        Assert.All(cargo, item => Assert.Equal((Rig.Character, 3L, CharacterShips.CargoFlag), (item.OwnerId, item.Quantity, item.Flag)));
        foreach (var change in changed.Stacks)
            Assert.Equal(change.After, await rig.Items.GetAsync(change.After.Id));
    }

    [PgFact]
    public async Task Space_batch_capacity_is_checked_for_all_selected_units_before_any_item_is_changed()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var batch = await SpaceBatch(rig);
        var snapshot = (await rig.Ships.LoadAsync(Rig.Character))!;
        var capacity = snapshot.World.Get(batch.Ship, rig.Statics.AttributeId("capacity")!.Value);
        // Leave 0.05 m3: one selection of three units fits, two selections together do not.
        await rig.AddAsync(Rig.Tritanium, Rig.Character, batch.Ship, CharacterShips.CargoFlag,
            checked((long)Math.Round((capacity - 0.05) / 0.01)));
        var refused = Assert.IsType<ShipRefused>(await rig.Ships.MoveAllInSpaceAsync(Rig.Character,
            [batch.First, batch.Second], batch.Can, CharacterShips.CargoFlag, quantity: 3));
        Assert.Equal(ShipRefusal.NotEnoughCargoSpace, refused.Reason);
        foreach (var id in new[] { batch.First, batch.Second })
        {
            var untouched = (await rig.Items.GetAsync(id))!;
            Assert.Equal((batch.Can, 10L), (untouched.LocationId, untouched.Quantity));
        }
        Assert.Single(await rig.Items.InContainerAsync(batch.Ship));
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAllInSpaceAsync(Rig.Character,
            [batch.First, batch.Second], batch.Can, CharacterShips.CargoFlag, quantity: 2));
        Assert.All(await rig.Items.InContainerAsync(batch.Can), item => Assert.Equal(8, item.Quantity));
    }

    [PgFact]
    public async Task MultiAdd_keeps_the_first_split_committed_when_the_next_stack_exceeds_remaining_capacity()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var snapshot = (await rig.Ships.LoadAsync(Rig.Character))!;
        var ship = snapshot.Ship.Id;
        var capacity = snapshot.World.Get(ship, rig.Statics.AttributeId("capacity")!.Value);
        await rig.AddAsync(Rig.Tritanium, Rig.Character, ship, CharacterShips.CargoFlag,
            checked((long)Math.Round((capacity - 0.05) / 0.01)));
        var first = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
        var second = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
        var sink = new Sink();
        var session = Session(sink);
        var bound = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(rig, session, "MultiAdd", bound,
            [new PyList([InventoryWire.Id(first), InventoryWire.Id(second)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag)), ("qty", new PyInt(4))));
        Assert.Equal("NotEnoughCargoSpace", refused.Error.UserErrorMessage);
        Assert.Equal(6, (await rig.Items.GetAsync(first))!.Quantity);
        Assert.Equal(10, (await rig.Items.GetAsync(second))!.Quantity);
        Assert.Equal(2, sink.Packets.Count(packet => Named(packet, "OnItemChange")));
        Assert.Equal(2, Rows(await rig.CallAsync(session, "List", bound, new PyInt(CharacterShips.CargoFlag))).Count);
    }

    [PgFact]
    public async Task MultiAdd_corporation_split_keeps_source_custody_and_requires_take_role_for_the_reverse_move()
    {
        var allowTake = false;
        await using var rig = await Rig.CreateAsync(activeShip: true, corporationHangarAccess: (character, corp, station, division, operation, _) =>
            ValueTask.FromResult(character == Rig.Character && corp == Rig.Corporation && station == Rig.Station
                && division == ItemFlags.CorpSAG1 && (operation != CorporationHangarOperation.Take || allowTake)));
        var id = await rig.AddAsync(Rig.Tritanium, Rig.Character, Rig.Station, quantity: 10);
        var session = Rig.Session(corporation: Rig.Corporation);
        var hangar = await rig.HangarAsync(session);
        Assert.Equal(PyBool.True, await Call(rig, session, "MultiAdd", hangar,
            [new PyList([InventoryWire.Id(id)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(ItemFlags.CorpSAG1)), ("qty", new PyInt(3))));
        var original = (await rig.Items.GetAsync(id))!;
        Assert.Equal((Rig.Character, 7L), (original.OwnerId, original.Quantity));
        var corporate = Assert.Single(await rig.Items.InContainerAsync(Rig.Station), item => item.OwnerId == Rig.Corporation);
        Assert.Equal((3L, ItemFlags.CorpSAG1), (corporate.Quantity, corporate.Flag));
        var ship = (await rig.Ships.LoadAsync(Rig.Character))!.Ship.Id;
        var cargo = Rig.OidOf(await rig.CallAsync(session, "GetInventoryFromId", null, InventoryWire.Id(ship)));
        Assert.Equal(PyBool.False, await Call(rig, session, "MultiAdd", cargo,
            [new PyList([InventoryWire.Id(corporate.Id)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag)), ("quantity", new PyInt(1))));
        Assert.Equal(corporate, await rig.Items.GetAsync(corporate.Id));
        allowTake = true;
        Assert.Equal(PyBool.True, await Call(rig, session, "MultiAdd", cargo,
            [new PyList([InventoryWire.Id(corporate.Id)]), InventoryWire.Id(Rig.Station)],
            ("flag", new PyInt(CharacterShips.CargoFlag)), ("quantity", new PyInt(1))));
        Assert.Equal((Rig.Corporation, 2L), ((await rig.Items.GetAsync(corporate.Id))!.OwnerId, (await rig.Items.GetAsync(corporate.Id))!.Quantity));
        var received = Assert.Single(await rig.Items.InContainerAsync(ship));
        Assert.Equal((Rig.Character, 1L), (received.OwnerId, received.Quantity));
    }

    private sealed class RouteSpace : Eve.Services.Ships.ISpaceContainers
    {
        public long? Quantity { get; private set; }
        public int? DestinationFlag { get; private set; }
        public bool BatchAccepted { get; init; }
        public Item? Container { get; init; }
        public (long Source, long Destination, IReadOnlyList<long> Items)? LastMove { get; private set; }
        public Func<ClientSession, long, Task>? Renamed { get; set; }
        public bool IsInSpace(ClientSession session) => true;
        public int? SolarSystemOf(ClientSession session) => Rig.Stations.Get(Rig.Station)!.SolarSystemId;
        public Task<Item?> OpenAsync(ClientSession session, long id, CancellationToken cancellationToken) =>
            Task.FromResult(Container?.Id == id ? Container : null);
        public Task<long?> MoveAsync(ClientSession session, long itemId, long sourceId, long destinationId, long? quantity, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("MultiAdd must keep the batch path.");
        public Task<bool?> MoveAllAsync(ClientSession session, IReadOnlyList<long> ids, long sourceId, long destinationId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Quantity must not be discarded.");
        public Task<bool?> MoveAllAsync(ClientSession session, IReadOnlyList<long> ids, long sourceId, long destinationId,
            int? flag, long? quantity, CancellationToken cancellationToken)
        {
            Quantity = quantity;
            DestinationFlag = flag;
            LastMove = (sourceId, destinationId, ids);
            return Task.FromResult<bool?>(BatchAccepted);
        }
        public Task RefreshShipNameAsync(ClientSession session, long id, CancellationToken cancellationToken) =>
            Renamed?.Invoke(session, id) ?? Task.CompletedTask;
        public Task<IReadOnlyList<long>> JettisonAsync(ClientSession session, IReadOnlyList<long> ids, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static IService Service(Rig rig, RouteSpace space) =>
        new InvBrokerService(rig.Items, new ItemTypeCatalog(new Eve.Sde.SdeReader(rig.Source)), Rig.Stations,
            rig.Ships, rig.Statics, () => Rig.ClockMs, space);

    [Fact]
    public async Task MultiAdd_forwards_a_move_between_holds_of_the_active_ship()
    {
        const long ship = 70_000_001;
        var session = Rig.Session(station: null);
        session.Set("shipid", InventoryWire.Id(ship));
        var space = new RouteSpace { BatchAccepted = true };
        IService service = new InvBrokerService(null!, null!, Rig.Stations, null!, null!, () => Rig.ClockMs, space);
        var bound = Rig.OidOf(await service.CallAsync(new ServiceCall
        {
            Session = session, Method = "GetInventoryFromId", Args = [InventoryWire.Id(ship)],
        }));

        ValueTask<PyValue> Move(long from) => service.CallAsync(new ServiceCall
        {
            Session = session, Method = "MultiAdd", BoundObjectId = bound,
            Args = [new PyList([InventoryWire.Id(ship + 2), InventoryWire.Id(ship + 3)]), InventoryWire.Id(from)],
            Kwargs = Py.Dict(("flag", new PyInt(CharacterShips.DroneBayFlag))),
        });

        Assert.Equal(PyNone.Instance, await Move(ship + 1));
        Assert.Null(space.DestinationFlag);
        Assert.Equal(PyBool.True, await Move(ship));
        Assert.Equal(CharacterShips.DroneBayFlag, space.DestinationFlag);
    }

    [Fact]
    public async Task MultiAdd_routes_ordinary_container_deposits_as_one_batch()
    {
        const long ship = 70_000_001, can = 70_000_002;
        var session = Rig.Session(station: null);
        session.Set("shipid", InventoryWire.Id(ship));
        var space = new RouteSpace
        {
            BatchAccepted = true,
            Container = new Item(can, 23, Rig.Character, Rig.Stations.Get(Rig.Station)!.SolarSystemId,
                ItemFlags.InSpace, 1, true, null),
        };
        IService service = new InvBrokerService(null!, null!, Rig.Stations, null!, new Eve.Dogma.DogmaStatic([], [], []),
            () => Rig.ClockMs, space);
        var bound = Rig.OidOf(await service.CallAsync(new ServiceCall
        {
            Session = session, Method = "GetInventoryFromId", Args = [InventoryWire.Id(can)],
        }));
        long[] ids = [70_000_003, 70_000_004];
        var answer = await service.CallAsync(new ServiceCall
        {
            Session = session, Method = "MultiAdd", BoundObjectId = bound,
            Args = [new PyList(ids.Select(InventoryWire.Id).ToArray()), InventoryWire.Id(ship)],
            Kwargs = Py.Dict(("flag", new PyInt(CharacterShips.ContainerFlag)), ("qty", new PyInt(2))),
        });

        Assert.Equal(PyBool.True, answer);
        var moved = Assert.IsType<(long Source, long Destination, IReadOnlyList<long> Items)>(space.LastMove);
        Assert.Equal((ship, can, 2L), (moved.Source, moved.Destination, space.Quantity!.Value));
        Assert.Equal(ids, moved.Items);
    }

    [PgFact]
    public async Task MultiAdd_moves_assembled_hulls_to_the_active_ships_maintenance_bay_as_a_batch()
    {
        await using var rig = await Rig.CreateAsync();
        var ship = await rig.AddAsync(28606, Rig.Character, Rig.Stations.Get(Rig.Station)!.SolarSystemId,
            CharacterShips.InSpaceFlag, singleton: true);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetShipAsync(connection, transaction, Rig.Character, ship);
            await transaction.CommitAsync();
        }
        var first = await rig.AddAsync(11129, Rig.Character, ship, ItemFlags.Cargo, singleton: true);
        var second = await rig.AddAsync(11129, Rig.Character, ship, ItemFlags.Cargo, singleton: true);
        var packaged = await rig.AddAsync(11129, Rig.Character, ship, ItemFlags.Cargo);
        var session = Rig.Session(station: null);
        session.Set("shipid", InventoryWire.Id(ship));
        var service = Service(rig, new RouteSpace());
        var bound = Rig.OidOf(await service.CallAsync(new ServiceCall
        {
            Session = session, Method = "GetInventoryFromId", Args = [InventoryWire.Id(ship)],
        }));
        Task<PyValue> Move(params long[] ids) => service.CallAsync(new ServiceCall
        {
            Session = session, Method = "MultiAdd", BoundObjectId = bound,
            Args = [new PyList([.. ids.Select(InventoryWire.Id)]), InventoryWire.Id(ship)],
            Kwargs = Py.Dict(("flag", new PyInt(CharacterShips.ShipMaintenanceBayFlag))),
        }).AsTask();

        await Assert.ThrowsAsync<MachoWrappedException>(() => Move(first, packaged));
        Assert.Equal(ItemFlags.Cargo, (await rig.Items.GetAsync(first))!.Flag);
        Assert.Same(PyBool.True, await Move(first, second));
        Assert.Equal(new[] { first, second }, (await rig.Items.InContainerAsync(ship))
            .Where(item => item.Flag == CharacterShips.ShipMaintenanceBayFlag).Select(item => item.Id).Order().ToArray());
        Assert.Equal(ItemFlags.Cargo, (await rig.Items.GetAsync(packaged))!.Flag);
    }

    private static (IService Service, NpcCorporationOffice Office) CorporationDeliveries(Rig rig, CorporationHangarAccess access,
        CharacterSessions? sessions = null)
    {
        var office = new NpcCorporationOffice(60010001, 60010002, Rig.Corporation, Rig.Station);
        var service = new InvBrokerService(rig.Items, new ItemTypeCatalog(new SdeReader(rig.Source)), Rig.Stations,
            rig.Ships, rig.Statics, () => Rig.ClockMs, corporationHangarAccess: access,
            hasCorporationOffice: (corp, station, _) => ValueTask.FromResult(corp == Rig.Corporation && station == Rig.Station),
            characterSessions: sessions,
            readNpcCorporationOffice: (corp, station, _) => ValueTask.FromResult<NpcCorporationOffice?>(
                corp == Rig.Corporation && station == Rig.Station ? office : null))
        {
            LockCorporationHangarTakeAsync = (_, _, character, corporation, station, flag, token) =>
                access(character, corporation, station, flag, CorporationHangarOperation.Take, token).AsTask(),
        };
        var registry = new ServiceRegistry();
        registry.Register(service);
        return (registry.Lookup("invbroker")!, office);
    }

    [PgFact]
    public async Task Office_stack_calls_recheck_take_access_before_writing()
    {
        await using var rig = await Rig.CreateAsync();
        var office = new NpcCorporationOffice(61_000_041, 62_000_041, Rig.Corporation, Rig.Station);
        var lockedChecks = 0;
        IService service = new InvBrokerService(rig.Items, new ItemTypeCatalog(new SdeReader(rig.Source)), Rig.Stations,
            rig.Ships, rig.Statics, () => Rig.ClockMs,
            corporationHangarAccess: (_, _, _, _, _, _) => ValueTask.FromResult(true),
            readNpcCorporationOffice: (_, _, _) => ValueTask.FromResult<NpcCorporationOffice?>(office))
        {
            LockCorporationHangarTakeAsync = (_, _, character, corporation, station, flag, _) =>
            {
                Assert.Equal((Rig.Character, Rig.Corporation, (long)Rig.Station, ItemFlags.CorpSAG1),
                    (character, corporation, station, flag));
                lockedChecks++;
                return Task.FromResult(false);
            },
        };
        var sink = new Sink();
        var session = Session(sink, Rig.Corporation);
        var bound = Rig.OidOf(await service.CallAsync(new ServiceCall
        {
            Method = "GetInventoryFromId", Session = session, Args = [InventoryWire.Id(office.OfficeId)],
        }));
        var first = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station, ItemFlags.CorpSAG1, quantity: 5);
        var second = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, office.ItemId, ItemFlags.CorpSAG1, quantity: 7);

        Assert.IsType<PyNone>(await service.CallAsync(new ServiceCall
        {
            Method = "MultiMerge", Session = session, BoundObjectId = bound,
            Args = [new PyList([Py.Tuple(InventoryWire.Id(second), InventoryWire.Id(first), new PyInt(3))]),
                InventoryWire.Id(office.OfficeId)],
        }));
        Assert.IsType<PyNone>(await service.CallAsync(new ServiceCall
        {
            Method = "StackAll", Session = session, BoundObjectId = bound, Args = [new PyInt(ItemFlags.CorpSAG1)],
        }));
        Assert.Equal(2, lockedChecks);
        Assert.Equal(5, (await rig.Items.GetAsync(first))!.Quantity);
        Assert.Equal(7, (await rig.Items.GetAsync(second))!.Quantity);
        Assert.DoesNotContain(sink.Packets, packet => Named(packet, "OnItemChange"));
    }

    [PgFact]
    public async Task Contract_split_notifications_reach_only_authorized_office_observers()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var office = new NpcCorporationOffice(60010001, 60010002, Rig.Corporation, Rig.Station);
        var allowDenied = true;
        var service = new InvBrokerService(rig.Items, new ItemTypeCatalog(new SdeReader(rig.Source)), Rig.Stations,
            rig.Ships, rig.Statics, () => Rig.ClockMs,
            corporationHangarAccess: (character, _, _, flag, _, _) =>
                ValueTask.FromResult((character != Rig.Character + 2 || allowDenied) && flag == ItemFlags.CorpSAG1),
            characterSessions: sessions,
            readNpcCorporationOffice: (corp, station, _) => ValueTask.FromResult<NpcCorporationOffice?>(
                corp == Rig.Corporation && station == Rig.Station ? office : null));
        var actorSink = new Sink();
        var observerSink = new Sink();
        var deniedSink = new Sink();
        ClientSession Member(long character, long id, Sink sink)
        {
            var session = new ClientSession(sink) { CharacterId = character, SessionId = id, ClientId = id };
            session.Set("stationid", new PyInt(Rig.Station));
            session.Set("corporationID", new PyLong(Rig.Corporation));
            sessions.Enter(character, session);
            return session;
        }
        var actor = Member(Rig.Character, 1, actorSink);
        var observer = Member(Rig.Character + 1, 2, observerSink);
        var denied = Member(Rig.Character + 2, 3, deniedSink);
        var original = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station, ItemFlags.CorpSAG1, quantity: 3);
        var split = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station, ItemFlags.CorpSAG1, quantity: 2);
        var oldItem = (await rig.Items.GetAsync(original))!;
        var newItem = (await rig.Items.GetAsync(split))!;
        var bound = Rig.OidOf(await service.GetInventoryFromId(new ServiceCall
        {
            Method = "GetInventoryFromId", Session = observer, Args = [new PyLong(office.OfficeId)],
        }));
        await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "List", Session = observer, BoundObjectId = bound, Args = [new PyInt(ItemFlags.CorpSAG1)],
        });
        var deniedBound = Rig.OidOf(await service.GetInventoryFromId(new ServiceCall
        {
            Method = "GetInventoryFromId", Session = denied, Args = [new PyLong(office.OfficeId)],
        }));
        await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "List", Session = denied, BoundObjectId = deniedBound, Args = [new PyInt(ItemFlags.CorpSAG1)],
        });
        allowDenied = false;
        await service.NotifyContractSplitAsync(actor.CharacterId!.Value,
        [
            new ItemChanged(oldItem, oldItem.LocationId, oldItem.Flag, 5),
            new ItemChanged(newItem, 0, newItem.Flag, 0, newItem.OwnerId),
        ]);

        Assert.Equal(2, actorSink.Packets.Count(packet => Named(packet, "OnItemChange")));
        Assert.Equal(2, observerSink.Packets.Count(packet => Named(packet, "OnItemChange")));
        Assert.Empty(deniedSink.Packets);
    }

    [PgFact]
    public async Task DeliverToCorpHangar_resolves_the_displayed_office_to_the_station_and_folder_rows()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var mayTake = false;
        var mayDeposit = false;
        var (service, office) = CorporationDeliveries(rig, (_, _, _, flag, operation, _) =>
            ValueTask.FromResult(mayDeposit && operation == CorporationHangarOperation.Deposit && flag == ItemFlags.CorpSAG2 ||
                mayTake && operation == CorporationHangarOperation.Take && flag == ItemFlags.CorpSAG1));
        var first = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, Rig.Station, ItemFlags.CorpSAG1, quantity: 5);
        var second = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, office.ItemId, ItemFlags.CorpSAG1, quantity: 7);
        var session = Rig.Session(corporation: Rig.Corporation);
        var call = new ServiceCall
        {
            Method = "DeliverToCorpHangar", Session = session,
            Args = [new PyLong(office.OfficeId), new PyLong(Rig.Station),
                new PyList([new PyLong(first), new PyLong(second)]), PyNone.Instance,
                new PyLong(Rig.Corporation), new PyInt(ItemFlags.CorpSAG2)],
        };
        async Task AssertDenied(ServiceCall request, string message)
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(request).AsTask());
            Assert.Equal(message, error.Error.UserErrorMessage);
            Assert.Equal(ItemFlags.CorpSAG1, (await rig.Items.GetAsync(first))!.Flag);
            Assert.Equal(ItemFlags.CorpSAG1, (await rig.Items.GetAsync(second))!.Flag);
        }

        await AssertDenied(call, "CrpAccessDenied");
        mayDeposit = true;
        await AssertDenied(call, "CrpAccessDenied");
        var directSource = new ServiceCall
        {
            Method = "DeliverToCorpHangar", Session = session,
            Args = [new PyLong(Rig.Station), new PyLong(Rig.Station),
                new PyList([new PyLong(first)]), PyNone.Instance,
                new PyLong(Rig.Corporation), new PyInt(ItemFlags.CorpSAG2)],
        };
        await AssertDenied(directSource, "CrpAccessDenied");
        mayTake = true;
        var missing = new ServiceCall
        {
            Method = "DeliverToCorpHangar", Session = session,
            Args = [new PyLong(Rig.Station), new PyLong(Rig.Station),
                new PyList([new PyLong(first), new PyLong(long.MaxValue)]), PyNone.Instance,
                new PyLong(Rig.Corporation), new PyInt(ItemFlags.CorpSAG2)],
        };
        await AssertDenied(missing, "FakeItemNotFound");
        Assert.Same(PyBool.True, await service.CallAsync(call));
        var moved = await rig.Items.GetManyAsync([first, second]);
        Assert.Equal(2, moved.Count);
        Assert.All(moved,
            item => Assert.Equal((Rig.Corporation, Rig.Station, ItemFlags.CorpSAG2), (item.OwnerId, item.LocationId, item.Flag)));
    }

    [PgFact]
    public async Task Corporation_deliveries_at_a_structure_require_access_and_deliver_to_a_member()
    {
        await using var rig = await Rig.CreateAsync();
        const long structure = 1_000_000_000_001;
        const long observerId = Rig.Character + 10;
        var mayQuery = false;
        var mayTake = false;
        var sessions = new CharacterSessions();
        var service = new InvBrokerService(rig.Items, new ItemTypeCatalog(new SdeReader(rig.Source)), Rig.Stations,
            rig.Ships, rig.Statics, () => Rig.ClockMs,
            corporationHangarAccess: (character, corporation, location, flag, operation, _) => ValueTask.FromResult(
                (character == Rig.Character || character == observerId) && corporation == Rig.Corporation
                && location == structure && flag == ItemFlags.CorpDeliveries
                && (operation == CorporationHangarOperation.Query && mayQuery || operation == CorporationHangarOperation.Take && mayTake)),
            characterSessions: sessions);
        var station = Rig.Stations.Get(Rig.Station)!;
        long recipient;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStructureAsync(connection, transaction, Rig.Character, structure);
            recipient = await rig.Characters.InsertAsync(connection, transaction,
                new Eve.Characters.NewCharacter(2, Guid.NewGuid().ToString("N")[..20], 1, 1, 1, 1, 1, 1,
                    Rig.Corporation + 1, null, station.Id, station.SolarSystemId, station.ConstellationId, station.RegionId, null, null));
            await transaction.CommitAsync();
        }
        var session = Rig.Session(station: null, corporation: Rig.Corporation);
        session.Set("structureid", new PyLong(structure));
        var recipientSink = new Sink();
        sessions.Enter(recipient, new ClientSession(recipientSink) { SessionId = 2, CharacterId = recipient });
        var stack = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, structure, ItemFlags.CorpDeliveries, quantity: 10);
        await rig.AddAsync(Rig.Tritanium, Rig.Corporation + 1, structure, ItemFlags.CorpDeliveries, quantity: 4);
        await rig.AddAsync(Rig.Tritanium, Rig.Corporation, structure, ItemFlags.CorpSAG1, quantity: 4);
        var bound = Rig.OidOf(service.GetInventory(new ServiceCall
        {
            Method = "GetInventory", Session = session, Args = [new PyInt(InvBrokerService.ContainerCorpMarket)],
        }));
        async Task<PyValue> List() => await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "List", Session = session, BoundObjectId = bound, Args = [],
        });
        Assert.Empty(Rows(await List()));
        mayQuery = true;
        Assert.Equal(stack, Number(Fields(Assert.Single(Rows(await List())))["itemID"]));
        var observerSink = new Sink();
        var observer = new ClientSession(observerSink) { CharacterId = observerId, SessionId = 3, ClientId = 3 };
        observer.Set("corporationID", new PyLong(Rig.Corporation));
        observer.Set("structureid", new PyLong(structure));
        sessions.Enter(observerId, observer);
        var observerBound = Rig.OidOf(service.GetInventory(new ServiceCall
        {
            Method = "GetInventory", Session = observer, Args = [new PyInt(InvBrokerService.ContainerCorpMarket)],
        }));
        await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "List", Session = observer, BoundObjectId = observerBound, Args = [],
        });
        var call = new ServiceCall
        {
            Method = "DeliverToCorpMember", Session = session,
            Args = [new PyLong(recipient), new PyLong(structure), new PyList([new PyLong(stack)]), new PyInt(3),
                new PyLong(Rig.Corporation), new PyInt(ItemFlags.CorpDeliveries)],
        };
        await Assert.ThrowsAsync<MachoWrappedException>(() => ((IService)service).CallAsync(call).AsTask());
        mayTake = true;
        await Assert.ThrowsAsync<MachoWrappedException>(() => ((IService)service).CallAsync(call).AsTask());
        Assert.Equal(10, (await rig.Items.GetAsync(stack))!.Quantity);
        await rig.Characters.SetCorporationAsync(recipient, Rig.Corporation);
        Assert.Same(PyBool.True, await ((IService)service).CallAsync(call));
        Assert.Equal(7, (await rig.Items.GetAsync(stack))!.Quantity);
        var received = Assert.Single(await rig.Items.InLocationAsync(structure, recipient));
        Assert.Equal((Rig.Tritanium, ItemFlags.Hangar, 3L), (received.TypeId, received.Flag, received.Quantity));
        Assert.Single(recipientSink.Packets, packet => Named(packet, "OnItemChange"));
        Assert.Single(observerSink.Packets, packet => Named(packet, "OnItemChange"));
    }

    [Fact]
    public async Task DeliverToCorpMember_ignores_an_empty_selection()
    {
        var service = new InvBrokerService(null!, null!, null!, null!, null!, () => 0);
        var result = await service.DeliverToCorpMember(new ServiceCall
        {
            Method = "DeliverToCorpMember", Session = new ClientSession(),
            Args = [new PyLong(900002), new PyLong(6000001), new PyList([])],
        });
        Assert.Same(PyNone.Instance, result);
    }

    [PgFact]
    public async Task DeliverToCorpMember_checks_membership_and_splits_the_requested_stack_to_the_recipients_hangar()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var (service, office) = CorporationDeliveries(rig, (_, _, _, flag, operation, _) =>
            ValueTask.FromResult(flag == ItemFlags.CorpSAG1 && operation == CorporationHangarOperation.Take), sessions);
        var station = Rig.Stations.Get(Rig.Station)!;
        long recipient;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            recipient = await rig.Characters.InsertAsync(connection, transaction,
                new Eve.Characters.NewCharacter(2, Guid.NewGuid().ToString("N")[..20], 1, 1, 1, 1, 1, 1,
                    Rig.Corporation + 1, null, station.Id, station.SolarSystemId, station.ConstellationId, station.RegionId, null, null));
            await transaction.CommitAsync();
        }
        var sender = Rig.Session(corporation: Rig.Corporation);
        var recipientSink = new Sink();
        sessions.Enter(recipient, new ClientSession(recipientSink) { SessionId = 2, CharacterId = recipient });
        var stack = await rig.AddAsync(Rig.Tritanium, Rig.Corporation, office.ItemId, ItemFlags.CorpSAG1, quantity: 10);
        var call = new ServiceCall
        {
            Method = "DeliverToCorpMember", Session = sender,
            Args = [new PyLong(recipient), new PyLong(station.Id), new PyList([new PyLong(stack)]), new PyInt(3),
                new PyLong(Rig.Corporation), new PyInt(ItemFlags.CorpSAG1)],
        };
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
        Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);
        var payload = ((PyTuple)((PyTuple)((PyObjectEx)refusal.Error.Payload).Header).Items[1]).Items;
        Assert.Equal(new PyStr("That character is not a member of your corporation."),
            Assert.Single(Assert.IsType<PyDict>(payload[1]).Entries).Value);
        Assert.Empty(recipientSink.Packets);
        Assert.Equal(10, (await rig.Items.GetAsync(stack))!.Quantity);

        await rig.Characters.SetCorporationAsync(recipient, Rig.Corporation);
        Assert.Same(PyBool.True, await service.CallAsync(call));
        Assert.Equal(7, (await rig.Items.GetAsync(stack))!.Quantity);
        var delivered = Assert.Single(await rig.Items.InLocationAsync(station.Id, recipient));
        Assert.Equal((Rig.Tritanium, ItemFlags.Hangar, 3L), (delivered.TypeId, delivered.Flag, delivered.Quantity));
        Assert.Single(recipientSink.Packets, packet => Named(packet, "OnItemChange"));
    }

    [PgFact]
    public async Task MultiAdd_forwards_quantity_to_the_space_batch_callback_and_preserves_its_refusal()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var batch = await SpaceBatch(rig);
        var session = Rig.Session(station: null);
        session.Set("shipid", InventoryWire.Id(batch.Ship));
        var space = new RouteSpace();
        var service = Service(rig, space);
        var bound = Rig.OidOf(await service.CallAsync(new ServiceCall
        {
            Session = session, Method = "GetInventoryFromId", Args = [InventoryWire.Id(batch.Ship)],
        }));
        Assert.Equal(PyBool.False, await service.CallAsync(new ServiceCall
        {
            Session = session, Method = "MultiAdd", BoundObjectId = bound,
            Args = [new PyList([InventoryWire.Id(batch.First)]), InventoryWire.Id(batch.Can)],
            Kwargs = Py.Dict(("qty", new PyInt(3)), ("flag", new PyInt(CharacterShips.CargoFlag))),
        }));
        Assert.Equal(3L, space.Quantity);
        Assert.Equal((batch.Can, 10L), ((await rig.Items.GetAsync(batch.First))!.LocationId, (await rig.Items.GetAsync(batch.First))!.Quantity));
    }

    [PgFact]
    public async Task SetLabel_space_presentation_callback_reads_committed_name_after_the_cfg_notification()
    {
        await using var rig = await Rig.CreateAsync(activeShip: true);
        var batch = await SpaceBatch(rig);
        var sink = new Sink();
        var session = new ClientSession(sink) { SessionId = 42, ClientId = 42, UserId = 34, CharacterId = Rig.Character };
        session.Set("shipid", InventoryWire.Id(batch.Ship));
        var called = false;
        var space = new RouteSpace
        {
            Renamed = async (_, id) =>
            {
                Assert.Equal(batch.Ship, id);
                Assert.Equal("Flying", (await rig.Items.GetAsync(id))!.CustomName);
                Assert.Single(sink.Packets, packet => Named(packet, "OnCfgDataChanged"));
                Assert.Equal(new PyStr("Flying"), session.Get("shipName"));
                called = true;
            },
        };
        await Service(rig, space).CallAsync(new ServiceCall
        {
            Session = session, Method = "SetLabel", Args = [InventoryWire.Id(batch.Ship), new PyStr("Flying")],
        });
        Assert.True(called);
    }
}
