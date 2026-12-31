using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Asset_safety_allows_docked_pilots_to_store_assets_and_wrap_name_lookup_does_not_advance_delivery()
    {
        const long characterId = 900001;
        const long systemId = 30000142;
        const long structureId = 7000001;
        var callbacks = new WireAssetSafetyReadCallbacks(systemId, 6000001);
        var notices = new List<string>();
        var service = new StructureAssetSafetyService(callbacks, (_, _, _, name, _) => notices.Add(name));
        var session = new ClientSession { CharacterId = characterId };
        session.Set("structureid", new PyLong(structureId));

        ValueTask<PyValue> Call(string method, params PyValue[] args) =>
            service.CallAsync(new ServiceCall { Session = session, Method = method, Args = args });

        Assert.Same(PyNone.Instance, await Call("MovePersonalAssetsToSafety", new PyLong(systemId), new PyLong(structureId)));
        Assert.Equal("OnAssetSafetyCreated", Assert.Single(notices));
        var deliveries = callbacks.AutomaticDeliveryChecks;

        var names = Assert.IsType<PyDict>(await Call("GetWrapNames", new PyList([new PyLong(callbacks.PersonalWrapId)])));
        Assert.Equal("Personal safety wrap", T(Assert.Single(names.Entries).Value));
        Assert.Equal(deliveries, callbacks.AutomaticDeliveryChecks);
    }

    [Theory]
    [InlineData("MovePersonalAssetsToSafety")]
    [InlineData("MoveCorpAssetsToSafety")]
    public async Task Asset_ejection_does_not_report_that_a_safety_wrap_was_created(string method)
    {
        const long systemId = 31000001;
        var callbacks = new WireAssetSafetyReadCallbacks(systemId, 6000001) { EjectItems = true };
        var notices = new List<string>();
        var service = new StructureAssetSafetyService(callbacks, (_, _, _, name, _) => notices.Add(name));
        var session = new ClientSession { CharacterId = 900001 };
        session.Set("corpid", new PyLong(980001));

        Assert.Same(PyNone.Instance, await service.CallAsync(new ServiceCall
        {
            Session = session,
            Method = method,
            Args = [new PyLong(systemId), new PyLong(7000001)],
        }));
        Assert.Empty(notices);
    }

    [Fact]
    public async Task Asset_safety_timer_command_ignores_requests_that_cannot_change_a_wrap()
    {
        var callbacks = new WireAssetSafetyReadCallbacks(30000142, 6000001);
        var service = new StructureAssetSafetyService(callbacks);
        var session = new ClientSession { CharacterId = 900001 };
        ValueTask<PyValue> Shift(long wrapId) => service.CallAsync(new ServiceCall
        {
            Session = session,
            Method = "MoveEjectTimeGM",
            Args = [new PyLong(wrapId), new PyInt(30)],
        });

        Assert.Same(PyNone.Instance, await Shift(callbacks.PersonalWrapId));
        Assert.Equal(5, callbacks.PersonalWrapEjectDays);

        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        session.Set("role", new PyLong(GameMasterRoles.Gml));
        Assert.Same(PyNone.Instance, await Shift(callbacks.PersonalWrapId + 1));
        Assert.Equal(5, callbacks.PersonalWrapEjectDays);
        Assert.Same(PyNone.Instance, await Shift(callbacks.PersonalWrapId));
        Assert.Equal(30, callbacks.PersonalWrapEjectDays);
    }

    [Fact]
    public async Task Structure_asset_safety_remote_calls_cross_the_registered_host_with_client_shapes()
    {
        const long characterId = 900001;
        const long corporationId = 980001;
        const long systemId = 30000142;
        const long sourceStructureId = 7000001;
        const long destinationId = 6000001;
        var callbacks = new WireAssetSafetyReadCallbacks(systemId, destinationId);
        var connected = new ConnectedSessions();
        void NotifyOwner(ClientSession actor, long ownerId, bool corporation, string name, IReadOnlyList<PyValue> arguments)
        {
            foreach (var recipient in connected.Snapshot())
            {
                if ((corporation ? recipient.GetInt("corpid") : recipient.CharacterId) != ownerId)
                    continue;
                var args = arguments.ToArray();
                if (ReferenceEquals(recipient, actor))
                    recipient.AfterResponse(() => recipient.SendNotification(name, "clientID", args));
                else
                    recipient.SendNotification(name, "clientID", args);
            }
        }
        Start(
            configure: registry => registry.Register(new StructureAssetSafetyService(callbacks, NotifyOwner)),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("corpid", new PyInt(corporationId));
                session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
                session.Set("role", new PyLong(GameMasterRoles.Gml));
                connected.Add(session);
            });
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        await front.ReceiveAsync();

        async Task<PyValue?> Call(string method, PyValue[] args, params (string Key, PyValue Value)[] extraKeywords)
        {
            var keywords = new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
                .. extraKeywords.Select(pair => new KeyValuePair<PyValue, PyValue>(new PyStr(pair.Key), pair.Value)),
            ]);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, callbacks.NextCallId++, "structureAssetSafety", method, new PyTuple(args), keywords))));
            var result = Result(MarshalCodec.Decode(Assert.IsType<Send>(await front.ReceiveAsync()).Payload));
            if (method is "MovePersonalAssetsToSafety" or "MoveCorpAssetsToSafety" or "MoveSafetyWrapToStructure")
            {
                var notice = ReadNotification(Assert.IsType<Send>(await front.ReceiveAsync()));
                Assert.Equal(method == "MoveSafetyWrapToStructure" ? "OnAssetSafetyDelivered" : "OnAssetSafetyCreated", notice.Name);
                Assert.Equal(method == "MoveCorpAssetsToSafety" ? corporationId : characterId, Number(notice.Args[0]));
            }
            return result;
        }

        Assert.Same(PyNone.Instance, await Call("MovePersonalAssetsToSafety",
            [new PyLong(systemId), new PyLong(sourceStructureId)]));
        Assert.Same(PyNone.Instance, await Call("MoveCorpAssetsToSafety",
            [new PyLong(systemId), new PyLong(sourceStructureId)]));

        var names = Assert.IsType<PyDict>(await Call("GetWrapNames", [new PyList([
            new PyLong(callbacks.PersonalWrapId), new PyLong(callbacks.CorporationWrapId)])]));
        Assert.Equal(2, names.Entries.Count);
        Assert.Contains(names.Entries, entry => Number(entry.Key) == callbacks.PersonalWrapId && T(entry.Value) == "Personal safety wrap");
        Assert.Contains(names.Entries, entry => Number(entry.Key) == callbacks.CorporationWrapId && T(entry.Value) == "Corporation safety wrap");

        var defaultStation = Assert.IsType<PyDict>(await Call("GetDefaultAssetSafetyDestination", [new PyLong(systemId), new PyInt(78260)]));
        Assert.Equal(30100000, Number(Assert.Single(defaultStation.Entries, entry => T(entry.Key) == "solarSystemID").Value));
        var targets = Assert.IsType<PyList>(await Call("GetStructuresICanDeliverTo", [new PyLong(systemId), new PyInt(78260)]));
        var destination = Assert.IsType<PyDict>(Assert.Single(targets.Items));
        var item = Assert.Single(destination.Entries, entry => T(entry.Key) == "itemID").Value;
        var system = Assert.Single(destination.Entries, entry => T(entry.Key) == "solarSystemID").Value;
        Assert.Equal(destinationId, Number(item));

        Assert.Same(PyNone.Instance, await Call("MoveEjectTimeGM",
            [new PyLong(callbacks.PersonalWrapId), new PyInt(30)]));
        Assert.Equal(30, callbacks.PersonalWrapEjectDays);

        Assert.Same(PyNone.Instance, await Call("MoveSafetyWrapToStructure",
            [new PyLong(callbacks.PersonalWrapId), system],
            ("destinationID", item)));
        Assert.Equal((callbacks.PersonalWrapId, destinationId), callbacks.DeliveredWrap);
    }

    private static (string Name, PyValue[] Args) ReadNotification(Send send)
    {
        var state = ((PyTuple)((PyObject)MarshalCodec.Decode(send.Payload)).Args).Items;
        Assert.Equal(MachoMessage.Notification, Number(state[0]));
        var destination = ((PyTuple)((PyObject)state[2]).Args).Items;
        var body = (PyBuffer)((PyTuple)((PyTuple)state[4]).Items[0]).Items[1];
        var inner = (PyTuple)MarshalCodec.Decode(body.Value.ToArray());
        return (T(destination[1])!, [.. ((PyTuple)((PyTuple)inner.Items[1]).Items[1]).Items]);
    }

    private sealed class WireAssetSafetyReadCallbacks(long systemId, long destinationId) : IStructureAssetSafetyReadCallbacks
    {
        private readonly List<WireAssetSafetyWrap> _wraps = [];
        public long NextCallId { get; set; } = 1;
        public long PersonalWrapId => 8000001;
        public long CorporationWrapId => 8000002;
        public int PersonalWrapEjectDays { get; private set; } = 5;
        public int AutomaticDeliveryChecks { get; private set; }
        public bool EjectItems { get; init; }
        public (long WrapId, long DestinationId) DeliveredWrap { get; private set; }

        private static PyDict Entry(params (string Key, PyValue Value)[] values) => new([
            .. values.Select(value => new KeyValuePair<PyValue, PyValue>(new PyStr(value.Key), value.Value)),
        ]);

        private PyValue WrapRow(WireAssetSafetyWrap wrap) => new PyObject(new PyStr("util.KeyVal"), Entry(
            ("assetWrapID", new PyLong(wrap.Id)),
            ("solarSystemID", new PyLong(wrap.SystemId)),
            ("wrapName", new PyStr(wrap.Name)),
            ("ejectTime", new PyLong(wrap.EjectTime)),
            ("structureTypeID", new PyInt(78260)),
            ("daysUntilCanDeliver", new PyInt(5)),
            ("daysUntilAutoMove", new PyInt(20)),
            ("defaultDestinationInfo", Entry(("itemID", new PyLong(destinationId)), ("typeID", new PyInt(1531))))));

        public ValueTask<PyList> GetItemsInSafetyForCharacterAsync(long id, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PyList([.. _wraps.Where(wrap => !wrap.Delivered && !wrap.Corporation && wrap.OwnerId == id).Select(WrapRow)]));

        public ValueTask<PyList> GetItemsInSafetyForCorpAsync(long characterId, long id, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PyList([.. _wraps.Where(wrap => !wrap.Delivered && wrap.Corporation && wrap.OwnerId == id).Select(WrapRow)]));

        public ValueTask<PyDict> GetWrapNamesAsync(long characterId, long corporationId, IReadOnlyList<long> wrapIds, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PyDict([
                .. _wraps.Where(wrap => !wrap.Delivered && wrapIds.Contains(wrap.Id) &&
                    (wrap.OwnerId == characterId || wrap.Corporation && wrap.OwnerId == corporationId))
                    .Select(wrap => new KeyValuePair<PyValue, PyValue>(new PyLong(wrap.Id), new PyStr(wrap.Name))),
            ]));

        public ValueTask<PyValue> GetDefaultAssetSafetyDestinationAsync(long requestedSystemId, long typeId, CancellationToken token) =>
            ValueTask.FromResult<PyValue>(Entry(("solarSystemID", new PyLong(
                requestedSystemId == systemId && typeId == 78260 ? 30100000 : 0))));

        public ValueTask<PyList> GetStructuresICanDeliverToAsync(long characterId, long corporationId, long requestedSystemId, long typeId, CancellationToken cancellationToken)
        {
            var targets = requestedSystemId == systemId && _wraps.Any(wrap => !wrap.Delivered && wrap.SystemId == requestedSystemId)
                ? new PyList([Entry(
                    ("itemID", new PyLong(destinationId)),
                    ("typeID", new PyInt(1531)),
                    ("solarSystemID", new PyLong(systemId)),
                    ("name", new PyStr("Test NPC station")))])
                : new PyList([]);
            return ValueTask.FromResult(targets);
        }

        public ValueTask<AssetSafetyActionState> MovePersonalAssetsToSafetyAsync(ServiceCall call, long requestedSystemId, long structureId, CancellationToken cancellationToken)
        {
            if (requestedSystemId != systemId || structureId <= 0)
                return ValueTask.FromResult(AssetSafetyActionState.StructureUnavailable);
            if (EjectItems)
                return ValueTask.FromResult(AssetSafetyActionState.ItemsEjected);
            _wraps.Add(new WireAssetSafetyWrap(PersonalWrapId, call.Session!.CharacterId!.Value, false, systemId, "Personal safety wrap"));
            return ValueTask.FromResult(AssetSafetyActionState.PersonalWrapCreated);
        }

        public ValueTask<AssetSafetyActionState> MoveCorpAssetsToSafetyAsync(ServiceCall call, long requestedSystemId, long structureId, CancellationToken cancellationToken)
        {
            if (requestedSystemId != systemId || structureId <= 0)
                return ValueTask.FromResult(AssetSafetyActionState.StructureUnavailable);
            if (EjectItems)
                return ValueTask.FromResult(AssetSafetyActionState.ItemsEjected);
            _wraps.Add(new WireAssetSafetyWrap(CorporationWrapId, call.Session!.GetInt("corpid")!.Value, true, systemId, "Corporation safety wrap"));
            return ValueTask.FromResult(AssetSafetyActionState.CorporationWrapCreated);
        }

        public ValueTask<AssetSafetyActionState> MoveSafetyWrapToStructureAsync(ServiceCall call, long wrapId, long requestedSystemId, long targetId, CancellationToken cancellationToken)
        {
            var wrap = _wraps.SingleOrDefault(candidate => candidate.Id == wrapId);
            if (wrap is null || wrap.SystemId != requestedSystemId || targetId != destinationId)
                return ValueTask.FromResult(AssetSafetyActionState.InvalidDestination);
            wrap.Delivered = true;
            DeliveredWrap = (wrapId, targetId);
            return ValueTask.FromResult(AssetSafetyActionState.WrapDelivered);
        }

        public ValueTask<bool> MoveEjectTimeGMAsync(ServiceCall call, long wrapId, int days, CancellationToken cancellationToken)
        {
            if (wrapId != PersonalWrapId || days is not (5 or 30))
                return ValueTask.FromResult(false);
            PersonalWrapEjectDays = days;
            return ValueTask.FromResult(true);
        }

        public ValueTask ProcessDueAutomaticDeliveriesAsync(CancellationToken cancellationToken)
        {
            AutomaticDeliveryChecks++;
            return ValueTask.CompletedTask;
        }

        private sealed class WireAssetSafetyWrap(long id, long ownerId, bool corporation, long systemId, string name)
        {
            public long Id { get; } = id;
            public long OwnerId { get; } = ownerId;
            public bool Corporation { get; } = corporation;
            public long SystemId { get; } = systemId;
            public string Name { get; } = name;
            public long EjectTime { get; } = FixedNowMs;
            public bool Delivered { get; set; }
        }
    }
}
