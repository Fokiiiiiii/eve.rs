using System.Collections.Concurrent;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;
using Eve.Space;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    private sealed class SharedBoundService(string name = "sessionOwnedSvc") : IService, IBoundObjectReleaseHandler
    {
        public const string Oid = "N=ProxyNode:session-owned-test";

        private long _refId;

        public string Name => name;

        public int BoundCalls { get; private set; }

        public ConcurrentQueue<long?> ReleasedBySession { get; } = new();

        public bool HasMethod(string method) => method is "MachoBindObject" or "ReadBound";

        public ValueTask<PyValue> CallAsync(ServiceCall call)
        {
            if (call.Method == "MachoBindObject")
            {
                var registration = new PySubStruct(new PySubStream(
                    new PyTuple([new PyStr(Oid), new PyLong(Interlocked.Increment(ref _refId))])));
                return ValueTask.FromResult<PyValue>(new PyTuple([registration, PyNone.Instance]));
            }

            BoundCalls++;
            return ValueTask.FromResult<PyValue>(new PyInt(41));
        }

        public void OnBoundObjectReleased(string oid, ClientSession? session) =>
            ReleasedBySession.Enqueue(session?.SessionId);
    }

    private sealed class BoundCallSink : IPacketSink
    {
        public List<PyValue> Sent { get; } = [];
        public void Send(PyValue packet) => Sent.Add(packet);
    }

    [Theory]
    [InlineData("planetMgr")]
    [InlineData("warRegistry")]
    public async Task A_cached_moniker_survives_an_older_release_and_location_cleanup_until_its_current_release(string name)
    {
        var service = new SharedBoundService(name);
        var registry = new ServiceRegistry();
        registry.Register(service);
        var dispatcher = new PacketDispatcher(registry, () => FixedNowMs);
        using var space = new SpaceSessions(System.Reflection.DispatchProxy.Create<ISimulation, InertWormholeSimulation>(),
            null!, null!, null!, null!, () => FixedNowMs) { Registry = registry };
        var sink = new BoundCallSink();
        var open = Open(101);
        var other = Open(102, 43);
        var owner = new ClientSession(sink) { SessionId = 101, ClientId = (long)open.ClientId };
        var foreign = new ClientSession(sink) { SessionId = 102, ClientId = (long)other.ClientId };
        var callId = 0;

        async Task<BoundObjectRegistration> Bind()
        {
            var request = Packets.Call(open, ++callId, name, "MachoBindObject", new PyLong(42), PyNone.Instance);
            Assert.True(await dispatcher.DispatchAsync(request, owner));
            return Assert.Single(BoundObjects.Registrations(Result(sink.Sent[^1])));
        }

        async Task Release(BoundObjectRegistration binding)
        {
            var notification = Packets.ReleaseBoundObject(open, binding);
            Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(notification)), owner));
        }

        var first = await Bind();
        var second = await Bind();
        Assert.Equal(first.Oid, second.Oid);
        Assert.True(Assert.IsType<PyLong>(first.RefId).Value < Assert.IsType<PyLong>(second.RefId).Value);

        async Task<PyValue> Read(ClientSession session)
        {
            var request = Packets.BoundCall(session == owner ? open : other, ++callId, second.Oid,
                "ReadBound", Py.Tuple(), PyNone.Instance);
            Assert.True(await dispatcher.DispatchAsync(request, session));
            return sink.Sent[^1];
        }

        static void AssertRefused(PyValue response)
        {
            var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(response));
            Assert.Equal(MachoMessage.ErrorResponse, packet.Type);
            var wrapped = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(packet.Payload).Items[2]);
            var error = Assert.IsType<PySubStream>(Assert.Single(wrapped.Items));
            Assert.Equal("UnMachoDestination", new MachoError(MachoErrorType.WrappedException, error.Decoded!).UserErrorMessage);
        }

        await Release(first);
        Assert.Equal(new PyInt(41), Result(await Read(owner)));

        var beforeMove = sink.Sent.Count;
        await space.ReleasePodBindingsAsync(owner, notify: true);
        Assert.Empty(sink.Sent.Skip(beforeMove));
        Assert.Empty(service.ReleasedBySession);
        AssertRefused(await Read(foreign));
        Assert.Equal(new PyInt(41), Result(await Read(owner)));
        await Release(second);
        AssertRefused(await Read(owner));
        Assert.Equal(2, service.BoundCalls);
        Assert.Equal([owner.SessionId], service.ReleasedBySession);
    }

    [Fact]
    public async Task Bound_oids_are_session_owned_and_released_after_the_last_holding_session_closes()
    {
        var service = new SharedBoundService();
        var opened = new ConcurrentDictionary<long, TaskCompletionSource<bool>>();
        var closed = new ConcurrentDictionary<long, TaskCompletionSource<bool>>();
        Start(
            configure: registry => registry.Register(service),
            maxConnections: 2,
            sessionOpened: session => opened.GetOrAdd(
                session.SessionId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(true),
            sessionClosed: session =>
            {
                closed.GetOrAdd(session.SessionId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(true);
                return Task.CompletedTask;
            });

        var first = await Handshaken(await ConnectAsync());
        var second = await Handshaken(await ConnectAsync());
        var firstSession = Open(101, 42);
        var secondSession = Open(102, 43);
        await first.SendAsync(firstSession);
        Assert.IsType<Send>(await first.ReceiveAsync());
        await opened.GetOrAdd(101, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            .WaitAsync(TimeSpan.FromSeconds(5));
        await second.SendAsync(secondSession);
        Assert.IsType<Send>(await second.ReceiveAsync());
        await opened.GetOrAdd(102, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            .WaitAsync(TimeSpan.FromSeconds(5));

        await first.SendAsync(new Packet(firstSession.SessionId, MarshalCodec.Encode(
            Packets.Call(firstSession, 1, service.Name, "MachoBindObject"))));
        Assert.Equal(MachoMessage.CallRsp, Command(Assert.IsType<Send>(await first.ReceiveAsync())));

        await second.SendAsync(new Packet(secondSession.SessionId, MarshalCodec.Encode(
            Packets.BoundCall(secondSession, 1, SharedBoundService.Oid, "ReadBound", new PyTuple([]), PyNone.Instance))));
        var foreignCall = Assert.IsType<Send>(await second.ReceiveAsync());
        Assert.Equal(MachoMessage.ErrorResponse, Command(foreignCall));
        var foreignPacket = Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(foreignCall.Payload)));
        var errorArguments = Assert.IsType<PyTuple>(foreignPacket.Payload);
        var wrapped = Assert.IsType<PyTuple>(errorArguments.Items[2]);
        var exception = Assert.IsType<PySubStream>(Assert.Single(wrapped.Items));
        var userError = Assert.IsType<PyObjectEx>(exception.Decoded);
        Assert.Equal("UnMachoDestination", new MachoError(MachoErrorType.WrappedException, userError).UserErrorMessage);
        var header = Assert.IsType<PyTuple>(userError.Header);
        var arguments = Assert.IsType<PyTuple>(header.Items[1]);
        var substitution = Assert.Single(Assert.IsType<PyDict>(arguments.Items[1]).Entries);
        Assert.Equal("what", JsSemantics.StringValue(substitution.Key));
        Assert.Contains(SharedBoundService.Oid, JsSemantics.StringValue(substitution.Value));
        Assert.Equal(0, service.BoundCalls);

        await second.SendAsync(new Packet(secondSession.SessionId, MarshalCodec.Encode(
            Packets.Call(secondSession, 2, service.Name, "MachoBindObject"))));
        Assert.Equal(MachoMessage.CallRsp, Command(Assert.IsType<Send>(await second.ReceiveAsync())));

        await first.SendAsync(new Packet(firstSession.SessionId, MarshalCodec.Encode(
            Packets.BoundCall(firstSession, 2, SharedBoundService.Oid, "ReadBound", new PyTuple([]), PyNone.Instance))));
        var firstRead = Assert.IsType<Send>(await first.ReceiveAsync());
        Assert.Equal(MachoMessage.CallRsp, Command(firstRead));
        Assert.Equal(new PyInt(41), Result(MarshalCodec.Decode(firstRead.Payload)));

        await second.SendAsync(new Packet(secondSession.SessionId, MarshalCodec.Encode(
            Packets.BoundCall(secondSession, 3, SharedBoundService.Oid, "ReadBound", new PyTuple([]), PyNone.Instance))));
        var secondRead = Assert.IsType<Send>(await second.ReceiveAsync());
        Assert.Equal(MachoMessage.CallRsp, Command(secondRead));
        Assert.Equal(new PyInt(41), Result(MarshalCodec.Decode(secondRead.Payload)));
        Assert.Equal(2, service.BoundCalls);

        first.Dispose();
        await closed.GetOrAdd(101, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(SharedBoundService.Oid, _testRegistry.BoundObjects.Keys);
        Assert.Empty(service.ReleasedBySession);

        second.Dispose();
        await closed.GetOrAdd(102, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(SharedBoundService.Oid, _testRegistry.BoundObjects.Keys);
        Assert.Equal([102L], service.ReleasedBySession);
    }

    private static int Command(Send send) =>
        Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(send.Payload))).Type;
}
