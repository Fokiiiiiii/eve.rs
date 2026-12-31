using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Planets;

namespace Eve.Host.Tests;

public sealed class PlanetMgrAuthorizationTests
{
    private sealed class Capture : IPacketSink
    {
        public PyValue? Last { get; private set; }
        public void Send(PyValue packet) => Last = packet;
    }

    [Fact]
    public async Task Planet_bind_parameters_expire_with_their_own_registry_entry()
    {
        const long planetId = 40_486_618;
        var service = new PlanetMgrService(null!, null!, null!, null!, null!, null!, null!,
            () => 0, (_, _) => Task.CompletedTask, _ => Task.CompletedTask, "unused");
        var registry = new ServiceRegistry();
        registry.Register(service);
        var dispatcher = new PacketDispatcher(registry, () => 0);
        var capture = new Capture();
        var session = new ClientSession(capture) { SessionId = 1 };

        async Task<string> Bind()
        {
            var alreadyBound = session.BoundOids.ToHashSet();
            var body = Py.Tuple(new PyInt(1), new PyStr("MachoBindObject"), Py.Tuple(new PyLong(planetId), PyNone.Instance), PyNone.Instance);
            var source = Py.Tuple(new PyInt(MachoAddress.TypeClient), new PyLong(1), new PyInt(1), PyNone.Instance);
            await dispatcher.DispatchAsync(Py.Tuple(new PyInt(MachoMessage.CallReq), source, MachoAddress.Any("planetMgr").Encode(),
                new PyInt(42), Py.Tuple(Py.Tuple(new PyInt(0), new PySubStream(body))), PyNone.Instance), session);
            Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(capture.Last!)).Type);
            var oid = session.BoundOids.Single(id => !alreadyBound.Contains(id));
            Assert.Equal(new PyLong(planetId), registry.GetBoundObjectParams(oid));
            return oid;
        }

        var retained = await Bind();
        for (var i = 0; i < 3; i++)
        {
            var released = await Bind();
            var notification = Py.Tuple(Py.Tuple(new PyStr(released), new PyStr("ClientHasReleasedTheseObjects"), Py.Tuple(), PyNone.Instance));
            await dispatcher.DispatchAsync(Py.Tuple(new PyInt(MachoMessage.Notification), PyNone.Instance, PyNone.Instance, PyNone.Instance,
                notification, Py.Dict(("OID-", Py.Dict((released, new PyLong(Py.FileTimeFromUnixMs(0))))))), session);
            Assert.Null(registry.GetBoundObjectParams(released));
            Assert.Equal(retained, Assert.Single(session.BoundOids));

            // An OID alone must not let the handler recover a planet after the registry drops it.
            var result = await service.GetResourceData(new ServiceCall
            {
                Method = "GetResourceData", Session = session, BoundObjectId = released,
                Args = [Py.KeyVal(("resourceTypeID", new PyInt(2268)), ("newBand", new PyInt(1)))],
            });
            var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(result).Args);
            Assert.Contains(new KeyValuePair<PyValue, PyValue>(new PyStr("data"), PyNone.Instance), fields.Entries);
        }
        Assert.Equal(new PyLong(planetId), registry.GetBoundObjectParams(retained));
    }

    [Fact]
    public async Task Planet_GM_Rpcs_refuse_a_session_without_the_server_set_GML_role()
    {
        var service = new PlanetMgrService(
            null!, null!, null!, null!, null!, null!, null!,
            () => 0,
            (_, _) => Task.CompletedTask,
            _ => Task.CompletedTask,
            "inventory");
        var methods = new (string Name, Func<ServiceCall, ValueTask<PyValue>> Invoke)[]
        {
            ("GMForceInstallProgram", service.GMForceInstallProgram),
            ("GMAddCommodity", service.GMAddCommodity),
            ("GMConvertCommandCenter", service.GMConvertCommandCenter),
            ("GMGetSynchedServerState", service.GMGetSynchedServerState),
            ("GMGetLocalDistributionReport", service.GMGetLocalDistributionReport),
            ("GMRunDepletionSim", service.GMRunDepletionSim),
            ("GMCreateNuggetLayer", call => ValueTask.FromResult(service.GMCreateNuggetLayer(call))),
        };

        foreach (var (name, invoke) in methods)
        {
            var call = new ServiceCall
            {
                Method = name,
                Args = [],
                Session = new ClientSession(),
            };
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await invoke(call));
        }
    }
}
