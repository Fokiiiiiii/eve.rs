using Eve.GameStore;
using Eve.Host.Persistence;
using Eve.Host.PublicGateway;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Ships;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task Ship_appearance_docked_leave_primes_the_new_capsule_before_its_session_change()
    {
        await using var simulation = IdleSimulationLink.Start();
        await using var rig = await CharacterHostRig.CreateAsync(simSocket: simulation.Endpoint);
        var character = await rig.CreateCharacterAsync();
        var ship = await GiveItemAsync(rig, character, 603, rig.Station, ItemFlags.Hangar, singleton: true);
        await SetShipAsync(rig, character, ship);
        var sink = new RecordingPacketSink();
        var session = ShipAppearanceSession(rig, sink, character, ship);

        var capsuleResult = await ShipAppearanceBoundAsync(rig, session, sink, "ship", "LeaveShip", new PyLong(ship));
        var capsule = (long)JsSemantics.NumberValue(capsuleResult);
        Assert.NotEqual(ship, capsule);
        Assert.Equal(capsule, session.GetInt("shipid"));
        var itemChange = Assert.Single(Notifications(sink), notice => notice.Name == "OnItemChange");
        Assert.Equal(capsule, ShipAppearanceItemId(itemChange.Args[0]));
        Assert.Equal(
            [MachoMessage.Notification, MachoMessage.SessionChangeNotification, MachoMessage.CallRsp],
            sink.Sent.Select(ShipAppearancePacketType));

        // The structure client explicitly asks for boarding state after LeaveShip selected the capsule.
        var state = await ShipAppearanceBoundAsync(rig, session, sink, "ship", "Board", new PyLong(capsule), new PyLong(capsule));
        Assert.Equal(4, Assert.IsType<PyTuple>(state).Items.Count);
        Assert.Empty(Notifications(sink));
        Assert.DoesNotContain(sink.Sent, packet => ShipAppearancePacketType(packet) == MachoMessage.SessionChangeNotification);

        foreach (var hull in new[] { ship, capsule })
            Assert.Equal(hull, ShipAppearanceItemId(await ShipAppearanceInventoryItemAsync(rig, session, sink, hull)));
    }

    [PgFact]
    public async Task Docked_boarding_primes_each_hull_before_announcing_the_active_ship()
    {
        await using var simulation = IdleSimulationLink.Start();
        await using var rig = await CharacterHostRig.CreateAsync(simSocket: simulation.Endpoint);
        var character = await rig.CreateCharacterAsync();
        await rig.SetSkillLevelAsync(character, 3327, 5);
        await rig.SetSkillLevelAsync(character, 3330, 5);
        var first = await GiveItemAsync(rig, character, 603, rig.Station, ItemFlags.Hangar, singleton: true);
        var second = await GiveItemAsync(rig, character, 603, rig.Station, ItemFlags.Hangar, singleton: true);
        await SetShipAsync(rig, character, first);
        var sink = new RecordingPacketSink();
        var session = ShipAppearanceSession(rig, sink, character, first);

        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        var previous = first;
        foreach (var next in new[] { second, first, second })
        {
            var state = await ShipAppearanceBoundAsync(rig, session, sink, "ship", "Board", new PyLong(next), new PyLong(previous));
            Assert.Equal(4, Assert.IsType<PyTuple>(state).Items.Count);
            Assert.Equal(next, session.GetInt("shipid"));
            Assert.NotNull(await items.GetAsync(previous));
            var primed = Assert.Single(Notifications(sink), notice => notice.Name == "OnItemChange");
            Assert.Equal(next, ShipAppearanceItemId(primed.Args[0]));
            Assert.Empty(Assert.IsType<PyDict>(primed.Args[1]).Entries);
            Assert.Equal("OnItemChange", string.Join(",", Notifications(sink).Select(n => n.Name)));
            Assert.Equal(
                [MachoMessage.Notification, MachoMessage.SessionChangeNotification, MachoMessage.CallRsp],
                sink.Sent.Select(ShipAppearancePacketType));
            Assert.Equal(next, ShipAppearanceItemId(await ShipAppearanceInventoryItemAsync(rig, session, sink, next)));
            previous = next;
        }
    }

    [PgFact]
    public async Task Docked_boarding_consumes_capsules_and_golden_pods_but_keeps_old_ships()
    {
        await using var simulation = IdleSimulationLink.Start();
        await using var rig = await CharacterHostRig.CreateAsync(simSocket: simulation.Endpoint);
        foreach (var capsuleTypeId in new[] { 670, 33328 })
        {
            var character = await rig.CreateCharacterAsync();
            await rig.SetSkillLevelAsync(character, 3327, 5);
            await rig.SetSkillLevelAsync(character, 3330, 5);
            var capsule = await GiveItemAsync(rig, character, capsuleTypeId, rig.Station, ItemFlags.Hangar, singleton: true);
            var ship = await GiveItemAsync(rig, character, 603, rig.Station, ItemFlags.Hangar, singleton: true);
            await SetShipAsync(rig, character, capsule);
            var sink = new RecordingPacketSink();
            var session = ShipAppearanceSession(rig, sink, character, capsule);

            await ShipAppearanceBoundAsync(rig, session, sink, "ship", "Board", new PyLong(ship), new PyLong(capsule));

            var items = new PgItemStore(rig.Source, rig.InventorySchema);
            Assert.Null(await items.GetAsync(capsule));
            Assert.NotNull(await items.GetAsync(ship));
            var itemChanges = Notifications(sink).Where(notice => notice.Name == "OnItemChange").ToArray();
            Assert.Equal([ship, capsule], itemChanges.Select(notice => ShipAppearanceItemId(notice.Args[0])));
            var removal = Assert.Single(itemChanges, notice => ShipAppearanceItemId(notice.Args[0]) == capsule);
            var removalFields = Assert.IsType<PyPackedRow>(removal.Args[0]).Fields();
            Assert.Equal(0, JsSemantics.NumberValue(removalFields.Single(field => field.Key == "quantity").Value));
            Assert.DoesNotContain(
                Assert.IsType<PyDict>(removal.Args[1]).Entries,
                entry => JsSemantics.NumberValue(entry.Key) == 9);
            Assert.Equal(
                [MachoMessage.Notification, MachoMessage.SessionChangeNotification, MachoMessage.Notification, MachoMessage.CallRsp],
                sink.Sent.Select(ShipAppearancePacketType));
        }
    }

    [PgFact]
    public async Task Ship_appearance_emblem_empty_read_display_notice_and_clear_use_the_same_hull_slot()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        const int merlinType = 603;
        var ship = await GiveItemAsync(rig, character, merlinType, rig.Station, ItemFlags.Hangar, singleton: true);
        var capsule = await GiveItemAsync(rig, character, CharacterShips.CapsuleTypeId, rig.Station, ItemFlags.Hangar, singleton: true);
        var sink = new RecordingPacketSink();
        var session = ShipAppearanceSession(rig, sink, character, ship);
        const string entitlement = "eve_public.entitlement.character.GetAll";
        const string logo = "eve_public.cosmetic.ship.logo.";
        var logos = new PgShipLogoStore(rig.Source, new PgItemStore(rig.Source, rig.InventorySchema), rig.SkinrSchema);

        async Task<PyDict> ReadEnabledAsync(long hull) => Assert.IsType<PyDict>(await ShipAppearanceCallAsync(
            rig, session, sink, "shipCosmeticsMgr", "GetEnabledCosmetics", new PyLong(hull)));

        Assert.Empty((await ReadEnabledAsync(ship)).Entries);
        Assert.Empty((await ReadEnabledAsync(capsule)).Entries);
        Assert.Empty((await ShipAppearanceGatewayAsync(rig, character, entitlement, [])).Payload);

        Assert.True(await logos.ChangeEntitlementAsync(character, merlinType, 1, true, CancellationToken.None));
        Assert.NotEmpty((await ShipAppearanceGatewayAsync(rig, character, entitlement, [])).Payload);
        var identifier = new ProtoWriter();
        identifier.Message(1, ProtoWriter.Identifier(ship));
        // The client omits the proto3 default index for corporation slot zero.
        var display = new ProtoWriter();
        display.Message(1, identifier.ToArray());
        var attributes = new ProtoWriter();
        attributes.Message(2, []);
        display.Message(2, attributes.ToArray());

        async Task ChangeAsync(string method, byte[] payload, PyValue expected, bool displayed)
        {
            sink.Sent.Clear();
            await ShipAppearanceGatewayAsync(rig, character, logo + method, payload);
            Assert.Collection(Notifications(sink),
                notice =>
                {
                    Assert.Equal("OnShipCosmeticChanged", notice.Name);
                    Assert.Equal<PyValue>([new PyLong(ship), new PyInt(0), expected], notice.Args);
                },
                notice =>
                {
                    Assert.Equal("OnShipCosmeticsChanged", notice.Name);
                    Assert.Equal(new PyLong(ship), notice.Args[0]);
                    Assert.Equal(displayed ? 1 : 0, Assert.IsType<PyDict>(notice.Args[1]).Entries.Count);
                });
            var fitted = await ReadEnabledAsync(ship);
            if (displayed)
                Assert.Equal(new KeyValuePair<PyValue, PyValue>(new PyInt(0), new PyInt(1)), Assert.Single(fitted.Entries));
            else
                Assert.Empty(fitted.Entries);
        }

        await ChangeAsync("Display", display.ToArray(), new PyInt(1), displayed: true);
        var clear = new ProtoWriter();
        clear.Message(1, identifier.ToArray());
        await ChangeAsync("Clear", clear.ToArray(), PyNone.Instance, displayed: false);
    }

    [PgFact]
    public async Task Ship_appearance_first_party_license_menu_flows_consume_once_apply_and_clear()
    {
        await using var simulation = IdleSimulationLink.Start();
        await using var rig = await CharacterHostRig.CreateAsync(simSocket: simulation.Endpoint);
        var account = await rig.CreateAccountAsync();
        var character = await rig.CreateCharacterAsync(accountId: account);
        const int licenseType = 40771, merlinType = 603;
        var catalog = await ShipCosmeticsCatalog.LoadAsync(new Eve.Sde.SdeReader(rig.Source));
        var skinId = catalog.LicenseTypes[licenseType].SkinId;
        Assert.Contains(merlinType, catalog.Skins[skinId].ShipTypeIds);
        await rig.SetSkillLevelAsync(character, 3327, 1); // Spaceship Command
        await rig.SetSkillLevelAsync(character, 3330, 1); // Caldari Frigate
        var hull = await GiveItemAsync(rig, character, merlinType, rig.Station, ItemFlags.Hangar, singleton: true);
        await SetShipAsync(rig, character, hull);
        var uniqueLicense = await GiveItemAsync(rig, character, licenseType, rig.Station, ItemFlags.Hangar, singleton: false);
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        var sink = new RecordingPacketSink();
        var session = ShipAppearanceSession(rig, sink, character, hull, account);

        async Task AssertSkinStateAsync(long? expected)
        {
            var payload = new ProtoWriter();
            payload.Message(1, ProtoWriter.Identifier(hull));
            var response = await ShipAppearanceGatewayAsync(rig, character, "eve_public.cosmetic.ship.api.Get", payload.ToArray());
            var state = SkillPlanWire.Message(response.Payload, 1)!.Value;
            var active = SkillPlanWire.Message(state, 3)!.Value;
            if (expected is { } applied)
                Assert.Equal(applied, SkillPlanWire.VarintOf(SkillPlanWire.Message(SkillPlanWire.Message(active, 1)!.Value, 1)!.Value, 1));
            else
                Assert.Equal(1, SkillPlanWire.VarintOf(active, 3));
        }

        var licenseArgs = new PyList([new PyLong(uniqueLicense)]);
        Assert.Same(PyNone.Instance, await ShipAppearanceCallAsync(rig, session, sink, "shipCosmeticsMgr", "ActivateSkinLicense", licenseArgs));
        Assert.Null(await items.GetAsync(uniqueLicense));
        Assert.Collection(Notifications(sink),
            changed => Assert.Equal("OnItemChange", changed.Name),
            activated =>
            {
                Assert.Equal("OnSkinLicenseActivated", activated.Name);
                Assert.Equal<PyValue>([new PyInt(skinId), new PyInt(character)], activated.Args);
            });
        await AssertSkinStateAsync(null);

        var shipItem = await ShipAppearanceInventoryItemAsync(rig, session, sink, hull);
        Assert.Equal(hull, ShipAppearanceItemId(shipItem));
        var subscriber = rig.Gateway.Notices.Subscribe(account);
        subscriber.Character = character;
        Assert.Same(PyNone.Instance, await ShipAppearanceCallAsync(rig, session, sink, "shipCosmeticsMgr", "ApplySkinToShip", new PyLong(hull), new PyInt(skinId)));
        Assert.Empty(Notifications(sink));
        Assert.True(subscriber.Frames.Reader.TryRead(out var appliedNotice));
        Assert.Contains("eve_public.cosmetic.ship.api.SetNotice", System.Text.Encoding.UTF8.GetString(appliedNotice));

        var duplicate = await GiveItemAsync(rig, character, licenseType, rig.Station, ItemFlags.Hangar, singleton: false);
        var retry = await ShipAppearanceDispatchAsync(rig, session, sink, open => Packets.Call(open, 1,
            "shipCosmeticsMgr", "ActivateSkinLicense", new PyList([new PyLong(duplicate)])));
        Assert.Equal(MachoMessage.ErrorResponse, ShipAppearancePacketType(retry));
        Assert.Equal(1L, (await items.GetAsync(duplicate))!.Quantity);
        Assert.Empty(Notifications(sink));

        await ShipAppearanceBoundAsync(rig, session, sink, "ship", "LeaveShip", new PyLong(hull));
        Assert.NotEqual(hull, session.GetInt("shipid"));
        await AssertSkinStateAsync(skinId);
        session.Close();

        var reentered = new ClientSession(sink) { UserId = account, SessionId = character + 1, ClientId = character + 2 };
        Assert.Same(PyNone.Instance, await ShipAppearanceCallAsync(rig, reentered, sink,
            "charUnboundMgr", "SelectCharacterID", new PyLong(character)));
        Assert.Equal(character, reentered.CharacterId);
        var licenses = Assert.IsType<PyList>(await ShipAppearanceCallAsync(rig, reentered, sink, "shipCosmeticsMgr", "GetLicencedSkins"));
        Assert.Equal(new PyInt(skinId), Field(Assert.Single(licenses.Items), "skinID"));
        Assert.IsType<PyTuple>(await ShipAppearanceBoundAsync(rig, reentered, sink, "ship", "ActivateShip", new PyLong(hull)));
        Assert.Equal(hull, reentered.GetInt("shipid"));

        await using var persistence = new PersistenceStore(rig.Source, rig.GameStoreSchema);
        var saved = await persistence.LoadTableAsync("shipCosmetics");
        Assert.Equal((long)skinId, saved["ships"]?[hull.ToString(System.Globalization.CultureInfo.InvariantCulture)]?["skinID"]?.GetValue<long>());
        await AssertSkinStateAsync(skinId);
        Assert.Same(PyNone.Instance, await ShipAppearanceCallAsync(rig, reentered, sink,
            "shipCosmeticsMgr", "ApplySkinToShip", new PyLong(hull), PyNone.Instance));
        await AssertSkinStateAsync(null);
    }

    private static ClientSession ShipAppearanceSession(CharacterHostRig rig, RecordingPacketSink sink, long character, long ship, int account = 1)
    {
        var session = new ClientSession(sink) { SessionId = character, ClientId = character, UserId = account, CharacterId = character };
        session.Set("stationid", new PyLong(rig.Station));
        session.Set("locationid", new PyLong(rig.Station));
        session.Set("solarsystemid2", new PyInt(30000142));
        session.Set("shipid", new PyLong(ship));
        rig.Sessions.Enter(character, session);
        return session;
    }

    private static async Task<GatewayAnswer> ShipAppearanceGatewayAsync(CharacterHostRig rig, long character, string method, byte[] payload)
    {
        var request = new GatewayRequest([], GatewayEnvelope.TypeUrlPrefix + method + "Request", payload, character);
        var answer = await rig.Gateway.Handlers[method + "Request"](request, CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal(method + "Response", answer.ResponseTypeName);
        return answer;
    }

    private static async Task<PyValue> ShipAppearanceInventoryItemAsync(CharacterHostRig rig, ClientSession session, RecordingPacketSink sink, long id)
    {
        var bound = await ShipAppearanceBoundAsync(rig, session, sink, "invbroker", "GetInventoryFromId", new PyLong(id), new PyInt(0));
        var oid = BoundObjects.ExtractName(bound);
        Assert.NotNull(oid);
        return ShipAppearanceResponse(await ShipAppearanceDispatchAsync(rig, session, sink,
            open => Packets.BoundCall(open, 1, oid, "GetSelfInvItem", Py.Tuple([]), new PyDict([]))));
    }

    private static long ShipAppearanceItemId(PyValue item) =>
        (long)JsSemantics.NumberValue(Assert.IsType<PyPackedRow>(item).Fields().Single(field => field.Key == "itemID").Value);

    private static async Task<PyValue> ShipAppearanceBoundAsync(
        CharacterHostRig rig, ClientSession session, RecordingPacketSink sink, string service, string method, params PyValue[] args)
    {
        var response = await ShipAppearanceCallAsync(rig, session, sink, service, "MachoBindObject",
            Py.Tuple(new PyLong(rig.Station), new PyInt(15)), Py.Tuple(new PyStr(method), Py.Tuple(args), new PyDict([])));
        return Assert.IsType<PyTuple>(response).Items[1];
    }

    private static async Task<PyValue> ShipAppearanceCallAsync(
        CharacterHostRig rig, ClientSession session, RecordingPacketSink sink, string service, string method, params PyValue[] args) =>
        ShipAppearanceResponse(await ShipAppearanceDispatchAsync(rig, session, sink, open => Packets.Call(open, 1, service, method, args)));

    private static async Task<PyValue> ShipAppearanceDispatchAsync(
        CharacterHostRig rig, ClientSession session, RecordingPacketSink sink, Func<SessionOpen, PyValue> request)
    {
        sink.Sent.Clear();
        var open = new SessionOpen((ulong)session.SessionId, (ulong)session.ClientId, (uint)(session.UserId ?? 0), 0, "127.0.0.1", "EN", "GB");
        var raw = MarshalCodec.Decode(MarshalCodec.Encode(request(open)));
        Assert.True(await new PacketDispatcher(rig.Registry).DispatchAsync(raw, session));
        return Assert.Single(sink.Sent, packet => ShipAppearancePacketType(packet) is MachoMessage.CallRsp or MachoMessage.ErrorResponse);
    }

    private static long ShipAppearancePacketType(PyValue packet) =>
        Assert.IsType<PyInt>(Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args).Items[0]).Value;

    private static PyValue ShipAppearanceResponse(PyValue packet)
    {
        Assert.Equal(MachoMessage.CallRsp, ShipAppearancePacketType(packet));
        var decoded = Assert.IsType<PyObject>(MarshalCodec.Decode(MarshalCodec.Encode(packet)));
        var payload = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(decoded.Args).Items[4]);
        return payload.Items[0] is PySubStream { Decoded: { } result } ? result : payload.Items[0];
    }
}
