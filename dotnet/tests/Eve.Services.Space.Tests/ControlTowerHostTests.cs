using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Eve.Dogma;
using Eve.Host;
using Eve.Identity;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Ships;
using Eve.Sde;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Services.Space.Tests;

/// <summary>
/// It is anchored when its anchoring time is over (the SDE's: 30 minutes for the Amarr Control Tower), never ends by time, and only its launching corporation
/// </summary>
public class ControlTowerHostTests
{
    /// <summary>The Amarr Control Tower (SDE group 365, radius 3394 m, anchoring delay 1 800 000 ms).</summary>
    private const int ControlTower = 12235, Observatory = 58904, Anchoring = 11584, AnchoringLevel = 3;
    /// <summary>Asabona (Derelik, security 0.32): below the cutoff, so an observatory may be dropped there.</summary>
    private const long LowSecSystem = 30000012;
    private const long TestCorporation = 98000001;
    private const long AnchoringMs = 1_800_000;
    private const long OnliningMs = 1_800_000;
    private const long HourMs = 3_600_000;

    /// <summary>A real Host socket wired to the registered posMgr service and this test's PostgreSQL-backed SpaceContainers provider.</summary>
    private sealed class PosMgrHostWire : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly Socket _listener;
        private readonly Socket _client;
        private readonly NetworkStream _stream;
        private readonly Task _serving;
        private long _callId;

        private PosMgrHostWire(Socket listener, Socket client, NetworkStream stream, Task serving,
            CancellationTokenSource cancellation, ServiceRegistry registry, SessionOpen open)
        {
            (_listener, _client, _stream, _serving, _cancellation, Registry, Open) =
                (listener, client, stream, serving, cancellation, registry, open);
        }

        public ServiceRegistry Registry { get; }
        public SessionOpen Open { get; }
        public ClientSession Session { get; private set; } = null!;
        public List<MachoPacket> Notifications { get; } = [];

        public static async Task<PosMgrHostWire> StartAsync(PosMgrService service, ClientSession sourceSession,
            Func<long> nowUnixMs, params IService[] additionalServices)
        {
            var registry = new ServiceRegistry();
            registry.Register(service);
            foreach (var extra in additionalServices) registry.Register(extra);
            ClientSession? hostSession = null;
            var dispatcher = new PacketDispatcher(registry, nowUnixMs);
            var server = new HostServer(new HostOptions
            {
                SessionOpened = opened =>
                {
                    hostSession = opened;
                    opened.CharacterId = sourceSession.CharacterId;
                    foreach (var key in new[] { "corpid", "solarsystemid", "solarsystemid2", "shipid", "isCEO", "corprole", "role", "allianceid" })
                        if (sourceSession.Get(key) is { } value) opened.Set(key, value);
                },
            }, dispatcher, new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true }),
                () => MarshalCodec.Encode(new PyDict([])));
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(4);
            var cancellation = new CancellationTokenSource();
            var serving = server.ServeAsync(listener, cancellation.Token);
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await client.ConnectAsync((IPEndPoint)listener.LocalEndPoint!);
            var stream = new NetworkStream(client);
            var userId = checked((uint)sourceSession.UserId!.Value);
            var open = new SessionOpen(checked((ulong)sourceSession.SessionId), checked((ulong)sourceSession.ClientId), userId,
                0, "127.0.0.1", "EN", "GB");
            var wire = new PosMgrHostWire(listener, client, stream, serving, cancellation, registry, open);
            await wire.SendAsync(new Hello(HostCodec.ProtocolVersion, 0xFFAA));
            _ = Assert.IsType<HelloAck>(await wire.ReceiveAsync());
            _ = Assert.IsType<ClusterConfig>(await wire.ReceiveAsync());
            await wire.SendAsync(open);
            _ = await wire.ReceiveAsync();
            wire.Session = hostSession ?? throw new InvalidOperationException("Host session was not opened.");
            return wire;
        }

        public async Task<PyValue> CallAsync(string method, params PyValue[] args)
            => await CallServiceAsync("posMgr", method, args);

        public async Task<PyValue> CallServiceAsync(string service, string method, params PyValue[] args)
        {
            var body = MarshalCodec.Encode(Py.Tuple(new PyInt(1), new PyStr(method), new PyTuple(args), PyNone.Instance));
            var source = Py.Tuple(new PyInt(2), new PyLong((long)Open.ClientId), new PyInt(checked((int)++_callId)), PyNone.Instance);
            var destination = Py.Tuple(new PyInt(8), new PyStr(service), PyNone.Instance);
            var payload = Py.Tuple(Py.Tuple(new PyInt(0), new PySubStream(body)));
            PyValue[] head =
            [
                new PyInt(MachoMessage.CallReq), source, destination, new PyInt(Open.UserId), payload, PyNone.Instance,
            ];
            var packet = new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
                new PyTuple([.. head, .. Enumerable.Repeat<PyValue>(PyNone.Instance, 14 - head.Length)]));
            await SendAsync(new Packet(Open.SessionId, MarshalCodec.Encode(packet)));
            while (true)
            {
                var message = await ReceiveAsync();
                if (message is not Send response) continue;
                var macho = MachoPacket.Decode(MarshalCodec.Decode(response.Payload))
                    ?? throw new InvalidOperationException("Host returned a non-Macho packet for posMgr.");
                if (macho.Type == MachoMessage.Notification)
                {
                    Notifications.Add(macho);
                    continue;
                }
                if (macho.Type == MachoMessage.ErrorResponse)
                {
                    var error = Assert.IsType<PyTuple>(macho.Payload);
                    var errorCode = checked((int)Assert.IsType<PyInt>(error.Items[1]).Value);
                    var wrapped = Assert.IsType<PyTuple>(error.Items[2]).Items[0];
                    var errorPayload = wrapped is PySubStream substream ? substream.Decoded ?? PyNone.Instance : wrapped;
                    throw new MachoWrappedException(new MachoError(errorCode, errorPayload));
                }
                Assert.Equal(MachoMessage.CallRsp, macho.Type);
                var result = Assert.IsType<PyTuple>(macho.Payload).Items[0];
                return result is PySubStream substreamResult ? substreamResult.Decoded ?? PyNone.Instance : result;
            }
        }

        public Task<PyValue> BoundCallAsync(string oid, string method, params PyValue[] args) =>
            BoundCallWithKwargsAsync(oid, method, PyNone.Instance, args);

        public async Task<PyValue> BoundCallWithKwargsAsync(string oid, string method, PyValue kwargs, params PyValue[] args)
        {
            var body = MarshalCodec.Encode(Py.Tuple(new PyStr(oid), new PyStr(method), new PyTuple(args), kwargs));
            var source = Py.Tuple(new PyInt(2), new PyLong((long)Open.ClientId), new PyInt(checked((int)++_callId)), PyNone.Instance);
            var destination = Py.Tuple(new PyInt(8), PyNone.Instance, PyNone.Instance);
            var payload = Py.Tuple(Py.Tuple(new PyInt(0), new PySubStream(body)));
            PyValue[] head =
            [
                new PyInt(MachoMessage.CallReq), source, destination, new PyInt(Open.UserId), payload, PyNone.Instance,
            ];
            var packet = new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
                new PyTuple([.. head, .. Enumerable.Repeat<PyValue>(PyNone.Instance, 14 - head.Length)]));
            await SendAsync(new Packet(Open.SessionId, MarshalCodec.Encode(packet)));
            while (true)
            {
                var message = await ReceiveAsync();
                if (message is not Send response) continue;
                var macho = MachoPacket.Decode(MarshalCodec.Decode(response.Payload))
                    ?? throw new InvalidOperationException("Host returned a non-Macho packet for a bound inventory call.");
                if (macho.Type == MachoMessage.Notification)
                {
                    Notifications.Add(macho);
                    continue;
                }
                if (macho.Type == MachoMessage.ErrorResponse)
                {
                    var error = Assert.IsType<PyTuple>(macho.Payload);
                    var errorCode = checked((int)Assert.IsType<PyInt>(error.Items[1]).Value);
                    var wrapped = Assert.IsType<PyTuple>(error.Items[2]).Items[0];
                    var errorPayload = wrapped is PySubStream substream ? substream.Decoded ?? PyNone.Instance : wrapped;
                    throw new MachoWrappedException(new MachoError(errorCode, errorPayload));
                }
                Assert.Equal(MachoMessage.CallRsp, macho.Type);
                var result = Assert.IsType<PyTuple>(macho.Payload).Items[0];
                return result is PySubStream substreamResult ? substreamResult.Decoded ?? PyNone.Instance : result;
            }
        }

        private Task SendAsync(HostMessage message) => _stream.WriteAsync(HostCodec.Encode(message)).AsTask();

        private async Task<HostMessage> ReceiveAsync()
        {
            var header = new byte[4];
            await _stream.ReadExactlyAsync(header);
            var body = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header)];
            await _stream.ReadExactlyAsync(body);
            return HostCodec.Decode(body);
        }

        public async ValueTask DisposeAsync()
        {
            _stream.Dispose();
            _client.Dispose();
            _cancellation.Cancel();
            _listener.Dispose();
            await _serving;
            _cancellation.Dispose();
        }
    }

    [PgFact]
    public async Task PosMgr_battery_control_is_held_by_one_pilot_over_host_wire_and_is_released_by_relinquish_or_logoff()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Containers.CharacterSessions = rig.CharacterSessions;
        var batteryTypeId = await PlayerControlledBatteryTypeAsync(rig);
        int siloTypeId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var siloCommand = new NpgsqlCommand(
            "SELECT key FROM sde.\"types\" WHERE (doc->>'groupID')::int = 404 AND doc->>'published' = 'true' ORDER BY key LIMIT 1", connection))
        {
            siloTypeId = int.Parse((string)(await siloCommand.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        }

        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, batteryTypeId, siloTypeId], LowSecSystem);
        var (tower, battery, silo) = (items[0], items[1], items[2]);
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        var towerRecord = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        var (other, _) = await PilotWithItemsAsync(rig, [], LowSecSystem, account: 2, name: "Second Tester", sessionId: 2);

        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var host = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        await using var otherHost = await PosMgrHostWire.StartAsync(posMgr, other, () => rig.Now);

        // Anchor a battery and a silo through the real starbase anchoring call; each one sits beside the tower.
        async Task AnchorModuleAsync(long moduleId, double offset)
        {
            Assert.Equal(moduleId, await rig.Containers.LaunchFromShipAsync(session, moduleId, CancellationToken.None));
            var position = new[] { towerRecord.Position[0] + offset, towerRecord.Position[1], towerRecord.Position[2] };
            rig.Sim.PositionAnswers[moduleId] = position;
            rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = position;
            await host.CallAsync("AnchorStructure", new PyLong(moduleId), new PyTuple(position.Select(value => (PyValue)new PyReal(value)).ToArray()));
            rig.Now += AnchoringMs;
            await rig.Scheduler.RunDueAsync();
        }
        await AnchorModuleAsync(battery, 10_000);
        await AnchorModuleAsync(silo, 20_000);
        var batteryPosition = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[other.GetInt("shipid")!.Value] = batteryPosition;

        // A battery is refused until it is online; a silo is never a battery, whatever its state.
        var offline = await Assert.ThrowsAsync<MachoWrappedException>(() => host.CallAsync("AssumeStructureControl", new PyLong(battery)));
        AssertBatteryRefusal("StructureNotControllableUntilOnline", batteryTypeId, offline);
        Assert.Null(await HeldByAsync(rig, battery));
        await rig.Deployed.SetTowerStateAsync(battery, "online");
        await rig.Deployed.SetTowerStateAsync(silo, "online");
        var notBattery = await Assert.ThrowsAsync<MachoWrappedException>(() => host.CallAsync("AssumeStructureControl", new PyLong(silo)));
        Assert.Equal("CustomNotify", notBattery.Error.UserErrorMessage);
        Assert.Null(await HeldByAsync(rig, battery));

        // The first pilot takes the online battery; the grant is persisted under the battery's row.
        Assert.IsType<PyNone>(await host.CallAsync("AssumeStructureControl", new PyLong(battery)));
        Assert.Equal(session.CharacterId, await HeldByAsync(rig, battery));
        var prime = Assert.Single(host.Notifications, notice => notice.Dest.BroadcastId == "ProcessGodmaPrimeLocation");
        Assert.Equal("clientID", prime.Dest.IdType);
        Assert.DoesNotContain(otherHost.Notifications, notice => notice.Dest.BroadcastId == "ProcessGodmaPrimeLocation");
        // Taking a grant the pilot already holds is idempotent.
        Assert.IsType<PyNone>(await host.CallAsync("AssumeStructureControl", new PyLong(battery)));
        Assert.Equal(session.CharacterId, await HeldByAsync(rig, battery));

        // A second pilot cannot take a battery another pilot holds, and relinquishing a grant it does not hold changes nothing.
        var taken = await Assert.ThrowsAsync<MachoWrappedException>(() => otherHost.CallAsync("AssumeStructureControl", new PyLong(battery)));
        AssertBatteryRefusal("StructureControlled", batteryTypeId, taken);
        Assert.Equal(session.CharacterId, await HeldByAsync(rig, battery));
        Assert.IsType<PyNone>(await otherHost.CallAsync("RelinquishStructureControl", new PyLong(battery)));
        Assert.Equal(session.CharacterId, await HeldByAsync(rig, battery));

        // The holder relinquishes; the battery is free and the other pilot takes it.
        Assert.IsType<PyNone>(await host.CallAsync("RelinquishStructureControl", new PyLong(battery)));
        Assert.Null(await HeldByAsync(rig, battery));
        Assert.IsType<PyNone>(await otherHost.CallAsync("AssumeStructureControl", new PyLong(battery)));
        Assert.Equal(other.CharacterId, await HeldByAsync(rig, battery));

        // A pilot that leaves the cluster releases its grants, so the battery is not locked to an absent pilot.
        await rig.Containers.ReleaseBatteryControlAsync(other.CharacterId!.Value, CancellationToken.None);
        Assert.Null(await HeldByAsync(rig, battery));
        Assert.IsType<PyNone>(await host.CallAsync("AssumeStructureControl", new PyLong(battery)));
        Assert.Equal(session.CharacterId, await HeldByAsync(rig, battery));
    }

    [PgFact]
    public async Task A_host_restart_leaves_no_battery_grant_and_places_the_online_battery_with_no_holder()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        Assert.Equal(fixture.Session.CharacterId, await HeldByAsync(rig, fixture.Battery));
        rig.Sim.Heard.Clear();

        // the host restarts: a new composition over the same database, and no pilot is logged in
        using var restarted = new SpaceContainers(rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space,
            () => rig.Now, deployed: rig.Deployed, source: rig.Source);
        await restarted.RestoreDeployedAsync((int)LowSecSystem);

        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(battery => battery.BatteryId == fixture.Battery);
        Assert.Equal((0UL, true), (placed.HolderSession, placed.Online));

        // a second restore changes nothing: the battery is still holderless and still has no grant
        rig.Sim.Heard.Clear();
        await restarted.RestoreDeployedAsync((int)LowSecSystem);
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var again = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(battery => battery.BatteryId == fixture.Battery);
        Assert.Equal((0UL, true), (again.HolderSession, again.Online));
    }

    /// <summary>The stargate a holder jumps through in the jump test, its far gate, and the system the far gate leads to.</summary>
    private const long HolderJumpGate = 50016630;
    private const long HolderJumpFarGate = 50016839;
    private const int HolderJumpDestinationSystem = 30100034;

    /// <summary>Records the battery grants that a pilot leaving space releases, through the same release the composition wires.</summary>
    private static void AssertBatteryRefusal(string message, int batteryTypeId, MachoWrappedException refused)
    {
        Assert.Equal(message, refused.Error.UserErrorMessage);
        var arguments = (PyTuple)((PyTuple)((PyObjectEx)refused.Error.Payload).Header).Items[1];
        var item = Assert.Single(((PyDict)arguments.Items[1]).Entries);
        Assert.True(Assert.IsType<PyBytes>(item.Key).Value.Span.SequenceEqual("item"u8));
        Assert.Equal(new PyValue[] { new PyInt(4), new PyInt(batteryTypeId) }, ((PyTuple)item.Value).Items);
    }

    private static List<long> RecordBatteryReleases(Rig rig)
    {
        var released = new List<long>();
        rig.Space.ReleaseBatteryControl = async (characterId, cancellationToken) =>
        {
            await rig.Containers.ReleaseBatteryControlAsync(characterId, cancellationToken);
            released.Add(characterId);
        };
        return released;
    }

    /// <summary>Waits, for a bounded time, until a pilot's leaving space has released its grants (the release is made in the background).</summary>
    private static async Task UntilBatteryReleasedAsync(List<long> released)
    {
        for (var attempt = 0; attempt < 500 && released.Count == 0; attempt++)
            await Task.Delay(10);
    }

    [PgFact]
    public async Task A_holder_that_docks_gives_up_its_battery_grant_so_the_scene_tells_the_battery_it_has_no_holder()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var released = RecordBatteryReleases(rig);
        Assert.Equal(fixture.Session.CharacterId, await HeldByAsync(rig, fixture.Battery));
        rig.Sim.Heard.Clear();

        // the simulation reports the dock; the pilot leaves space and its grant goes, as it does at a logoff
        rig.Sim.Say(new SimDocked((ulong)fixture.Session.SessionId, Rig.Station, SimCondition.Full));
        await UntilBatteryReleasedAsync(released);

        Assert.False(rig.Space.IsInSpace(fixture.Session));
        Assert.Equal(new[] { fixture.Session.CharacterId!.Value }, released);
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(battery => battery.BatteryId == fixture.Battery);
        Assert.Equal((0UL, true), (placed.HolderSession, placed.Online));
    }

    [PgFact]
    public async Task A_holder_that_jumps_to_another_system_gives_up_its_battery_grant_so_the_scene_tells_the_battery_it_has_no_holder()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var released = RecordBatteryReleases(rig);
        Assert.Equal(fixture.Session.CharacterId, await HeldByAsync(rig, fixture.Battery));
        rig.Sim.Heard.Clear();

        // the simulation reports the jump through a gate; the pilot is in the far system, and its grant has gone with the old one
        rig.Sim.Say(new SimJumped((ulong)fixture.Session.SessionId, (int)LowSecSystem, HolderJumpGate, HolderJumpDestinationSystem, HolderJumpFarGate));
        await UntilBatteryReleasedAsync(released);

        Assert.Equal(new[] { fixture.Session.CharacterId!.Value }, released);
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(battery => battery.BatteryId == fixture.Battery);
        Assert.Equal((0UL, true), (placed.HolderSession, placed.Online));
    }

    [PgFact]
    public async Task A_holder_that_ejects_from_its_ship_gives_up_its_battery_grant_so_the_scene_tells_the_battery_it_has_no_holder()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var released = RecordBatteryReleases(rig);
        Assert.Equal(fixture.Session.CharacterId, await HeldByAsync(rig, fixture.Battery));
        rig.Sim.Heard.Clear();
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var shipBefore = fixture.Session.GetInt("shipid");

        // the pilot ejects from its ship into a capsule: its ship changes in space, and the grant goes as it does at a dock
        Assert.IsType<PyTuple>(await rig.Space.EjectAsync(fixture.Session, CancellationToken.None));
        await UntilBatteryReleasedAsync(released);

        Assert.Equal(new[] { fixture.Session.CharacterId!.Value }, released);
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(battery => battery.BatteryId == fixture.Battery);
        Assert.Equal((0UL, true), (placed.HolderSession, placed.Online));
        Assert.NotEqual(shipBefore, fixture.Session.GetInt("shipid"));
    }

    [PgFact]
    public async Task A_holder_whose_ship_is_destroyed_gives_up_its_battery_grant_so_the_scene_tells_the_battery_it_has_no_holder()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var released = RecordBatteryReleases(rig);
        Assert.Equal(fixture.Session.CharacterId, await HeldByAsync(rig, fixture.Battery));
        rig.Sim.Heard.Clear();

        // the simulation reports the holder's ship destroyed in space: the pilot is handed a survivor, so its ship changes, and the grant goes
        var shipId = fixture.Session.GetInt("shipid")!.Value;
        rig.Sim.Say(new SimDestroyed((ulong)fixture.Session.SessionId, shipId, 0, [100.0, 200.0, 300.0], [0.0, 0.0, 1.0], 47.0, 0));
        await UntilBatteryReleasedAsync(released);

        Assert.Equal(new[] { fixture.Session.CharacterId!.Value }, released);
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(battery => battery.BatteryId == fixture.Battery);
        Assert.Equal((0UL, true), (placed.HolderSession, placed.Online));
    }

    [PgFact]
    public async Task A_relinquish_made_while_the_holders_lock_order_is_in_the_scene_takes_the_lock_back_and_refuses_the_order()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        rig.Sim.Heard.Clear();
        rig.Sim.BatteryTargetAnswers.Enqueue(new SimBatteryTargets(0, fixture.Battery, "", true, []));
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        // a second wire of the same pilot: the holder's first wire answers its order only when the scene does, so the relinquish goes over this one
        await using var relinquishing = await PosMgrHostWire.StartAsync(posMgr, fixture.Session, () => rig.Now);

        // the scene holds the holder's placement of the battery (made under the battery's gate) until the test lets it go
        var placementHeld = new TaskCompletionSource();
        var letPlacementGo = new TaskCompletionSource();
        var holder = (ulong)fixture.Session.SessionId;
        rig.Sim.PlaceBatteryHook = async request =>
        {
            if (request.HolderSession == holder)
            {
                placementHeld.TrySetResult();
                await letPlacementGo.Task;
            }
        };
        var order = fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO", new PyLong(fixture.Battery), new PyLong(fixture.Target));
        await placementHeld.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // the holder relinquishes while its order waits: the grant goes in the database, and the battery's clear waits for the battery's gate
        var relinquish = relinquishing.CallAsync("RelinquishStructureControl", new PyLong(fixture.Battery));
        var grantGone = false;
        for (var attempt = 0; attempt < 500 && !grantGone; attempt++)
        {
            grantGone = await HeldByAsync(rig, fixture.Battery) is null;
            if (!grantGone)
                await Task.Delay(10);
        }
        letPlacementGo.SetResult();
        Assert.True(grantGone, "the relinquish did not release the grant while the order waited");

        // the order's pilot no longer holds the grant when the scene answers: its lock is taken back and the order is refused
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => order);
        Assert.Equal("DeniedShipChanged", refused.Error.UserErrorMessage);
        Assert.IsType<PyNone>(await relinquish);
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        Assert.Equal(
            new[] { (fixture.Battery, (byte)1, fixture.Target), (fixture.Battery, (byte)2, fixture.Target) },
            rig.Sim.Heard.OfType<SimBatteryTarget>().Select(target => (target.BatteryId, target.Order, target.Target)));
        var last = rig.Sim.Heard.OfType<SimPlaceBattery>().Last();
        Assert.Equal((0UL, true), (last.HolderSession, last.Online));
    }

    [PgFact]
    public async Task A_battery_activate_and_deactivate_are_refused_for_want_of_the_control_grant_once_the_grant_is_gone()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        rig.Sim.Heard.Clear();

        // the grant is checked before the effect's name, as the reference checks it before anything else of a battery's operation
        var activated = await rig.Space.ActivateAsync(fixture.Session, fixture.Battery, "projectileFire", 0, 1, CancellationToken.None);
        Assert.Equal(ModuleResult.Refusal("STARBASE_CONTROL_REQUIRED"), activated);
        var deactivated = await rig.Space.DeactivateAsync(fixture.Session, fixture.Battery, "projectileFire", CancellationToken.None);
        Assert.Equal(ModuleResult.Refusal("STARBASE_CONTROL_REQUIRED"), deactivated);
        Assert.Empty(rig.Sim.Heard.OfType<SimCommand>());
    }

    [PgFact]
    public async Task A_battery_activate_is_not_refused_for_the_grant_while_its_holder_holds_the_grant()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var typeId = await PlayerControlledBatteryTypeAsync(rig);
        var effect = (await rig.Statics.OffensiveEffectNameAsync(typeId))!;

        // the ship's module lookup holds no battery, so the grant gate does not refuse the holder there: the refusal is not the control one
        var activated = await rig.Space.ActivateAsync(fixture.Session, fixture.Battery, effect, 0, 1, CancellationToken.None);
        Assert.NotEqual(ModuleResult.Refusal("STARBASE_CONTROL_REQUIRED"), activated);

        // through the dogma location the holder fires its battery: the battery's fire path takes the order, not the ship's module path
        Assert.Equal(new PyInt(1), await fixture.Holder.BoundCallAsync(fixture.Oid, "Activate",
            new PyLong(fixture.Battery), new PyStr(effect), new PyLong(fixture.Target), new PyInt(1)));
        var fired = Assert.Single(rig.Sim.Heard.OfType<SimBatteryFire>());
        Assert.Equal((fixture.Battery, true), (fired.BatteryId, fired.On));
    }

    [PgTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Battery_lifecycle_uses_saved_tower_permissions_and_firing_requires_control(int permission)
    {
        const int smallRailgunBattery = 16690;
        const long alliance = 99000001;
        const long fuelTechnician = 1L << 58;
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, smallRailgunBattery], LowSecSystem);
        var (tower, battery) = (items[0], items[1]);
        var ship = session.GetInt("shipid")!.Value;
        session.Set("allianceid", new PyLong(alliance));
        session.Set("solarsystemid", new PyInt(LowSecSystem));
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Deployed.SetTowerStateAsync(tower, SpaceContainers.TowerOnline);
        var towerRecord = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));

        await rig.Containers.LaunchFromShipAsync(session, battery, CancellationToken.None);
        var position = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[battery] = position;
        rig.Sim.PositionAnswers[ship] = position;
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, at, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, at, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        var dogma = new DogmaIMService(rig.Statics, rig.Ships, () => rig.Now,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null), space: rig.Space, modules: rig.Space);
        await using var host = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now, dogma);
        var towerId = new PyLong(tower);
        var batteryId = new PyLong(battery);
        var onlineEffect = new PyInt(901);
        var unanchorEffect = new PyInt(1023);
        var anchorPosition = new PyTuple(position.Select(value => (PyValue)new PyReal(value)).ToArray());

        PyDict DeployFlags(int unanchor) => Py.Dict(("anchor", new PyInt(permission)), ("unanchor", new PyInt(unanchor)),
            ("online", new PyInt(permission)), ("offline", new PyInt(permission)));
        PyValue UsageFlags(int use) => Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
            [Py.List(towerId, new PyInt(permission), new PyInt(permission), new PyInt(use))]);

        Assert.IsType<PyNone>(await host.CallAsync("SetStarbasePermissions", towerId, DeployFlags(permission), UsageFlags(permission)));
        var saved = await ReadConfigurationAsync(rig, tower);
        var permissions = Assert.IsType<PyTuple>(await host.CallAsync("GetStarbasePermissions", towerId));
        var deploy = Assert.IsType<PyDict>(permissions.Items[0]);
        foreach (var key in new[] { "anchor", "unanchor", "online", "offline" })
            Assert.Equal(new PyInt(permission), Field(deploy, key));
        var rowset = Assert.IsType<PyDict>(Assert.IsType<PyObject>(permissions.Items[1]).Args);
        var row = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyList>(Field(rowset, "lines")).Items));
        Assert.Equal(new[] { tower, (long)permission, permission, permission }, row.Items.Select(Events.Number));

        foreach (var (flags, usage) in new[] { (DeployFlags(4), UsageFlags(permission)), (DeployFlags(permission), UsageFlags(4)) })
        {
            var invalid = await Assert.ThrowsAsync<MachoWrappedException>(() => host.CallAsync("SetStarbasePermissions", towerId, flags, usage));
            Assert.Equal("CustomNotify", invalid.Error.UserErrorMessage);
            Assert.Contains("The starbase settings contain an invalid value.", Texts(invalid.Error.Payload));
        }
        Assert.Equal(saved, await ReadConfigurationAsync(rig, tower));

        var bound = Assert.IsType<PyTuple>(await host.CallServiceAsync("dogmaIM", "MachoBindObject",
            Py.Tuple(new PyLong(LowSecSystem), new PyInt(5)), PyNone.Instance));
        var oid = BoundOid(bound.Items[0]);
        host.Session.Set("isCEO", PyBool.False);
        host.Session.Set("corprole", new PyLong(0));
        if (permission is 0 or 3)
            await AssertAccessDeniedAsync(() => host.CallAsync("AnchorStructure", batteryId, anchorPosition));
        host.Session.Set("isCEO", permission == 0 ? PyBool.True : PyBool.False);
        host.Session.Set("corprole", new PyLong(permission == 3 ? fuelTechnician : 0));
        if (permission == 2)
            host.Session.Set("corpid", new PyLong(TestCorporation + 1));

        Assert.IsType<PyNone>(await host.CallAsync("AnchorStructure", batteryId, anchorPosition));
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(SpaceContainers.TowerOffline, await rig.Deployed.TowerStateAsync(battery));

        if (permission == 3)
        {
            host.Session.Set("corprole", new PyLong(0));
            await AssertAccessDeniedAsync(() => host.BoundCallAsync(oid, "Activate", batteryId, onlineEffect));

            host.Session.Set("corprole", new PyLong(fuelTechnician));
            host.Session.Set("corpid", new PyLong(TestCorporation + 1));
            await AssertAccessDeniedAsync(() => host.BoundCallAsync(oid, "Activate", batteryId, onlineEffect));
            host.Session.Set("corpid", new PyLong(TestCorporation));

            rig.Sim.PositionAnswers[ship] = [position[0] + 100_000, position[1], position[2]];
            var far = await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(oid, "Activate", batteryId, onlineEffect));
            Assert.Contains("too far away", Texts(far.Error.Payload));
            rig.Sim.PositionAnswers[ship] = position;
            Assert.Equal(SpaceContainers.TowerOffline, await rig.Deployed.TowerStateAsync(battery));
        }

        Assert.Equal(new PyInt(1), await host.BoundCallAsync(oid, "Activate", batteryId, onlineEffect));
        var onlineJob = await rig.Scheduler.FindAsync(SpaceContainers.StarbaseModuleOnlineJob, $"module:{battery}");
        Assert.NotNull(onlineJob);
        rig.Now = onlineJob.RunAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(SpaceContainers.TowerOnline, await rig.Deployed.TowerStateAsync(battery));

        var effect = await rig.Statics.OffensiveEffectNameAsync(smallRailgunBattery);
        Assert.NotNull(effect);
        var firing = await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(oid, "Activate",
            batteryId, new PyStr(effect), towerId, new PyInt(1)));
        Assert.Equal("CustomNotify", firing.Error.UserErrorMessage);
        Assert.Contains("You must assume control of this starbase battery before operating it.", Texts(firing.Error.Payload));
        Assert.Empty(rig.Sim.Heard.OfType<SimBatteryFire>());
        Assert.Null(await HeldByAsync(rig, battery));

        if (permission == 3)
        {
            host.Session.Set("corprole", new PyLong(0));
            await AssertAccessDeniedAsync(() => host.BoundCallAsync(oid, "Deactivate", batteryId, onlineEffect));
            Assert.Equal(SpaceContainers.TowerOnline, await rig.Deployed.TowerStateAsync(battery));
            host.Session.Set("corprole", new PyLong(fuelTechnician));
        }
        Assert.Equal(new PyInt(1), await host.BoundCallAsync(oid, "Deactivate", batteryId, onlineEffect));
        Assert.Equal(SpaceContainers.TowerOffline, await rig.Deployed.TowerStateAsync(battery));
        if (permission == 3)
        {
            host.Session.Set("corprole", new PyLong(0));
            await AssertAccessDeniedAsync(() => host.BoundCallAsync(oid, "Activate", batteryId, unanchorEffect));
            host.Session.Set("corprole", new PyLong(fuelTechnician));
        }

        var startedAt = rig.Now;
        Assert.Equal(new PyInt(1), await host.BoundCallAsync(oid, "Activate", batteryId, unanchorEffect));
        Assert.Equal(SpaceContainers.TowerUnanchoring, await rig.Deployed.TowerStateAsync(battery));
        var unanchorJob = await rig.Scheduler.FindAsync(SpaceContainers.ControlTowerUnanchorJob, $"module:{battery}");
        Assert.NotNull(unanchorJob);
        Assert.Equal(startedAt + 5_000, unanchorJob.RunAtMs);
        AssertControlTowerSlimState(rig, battery, 0, startedAt);
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(SpaceContainers.TowerUnanchoring, await rig.Deployed.TowerStateAsync(battery));

        rig.Now = unanchorJob.RunAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(SpaceContainers.TowerUnanchored, await rig.Deployed.TowerStateAsync(battery));
        var unanchored = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(battery));
        Assert.Equal(0, unanchored.ControlTowerId);
        Assert.Equal(SpaceContainers.NeverAnchored, unanchored.ActivateAtMs);
        AssertControlTowerSlimState(rig, battery, 0, null);
        Assert.Contains(rig.Sim.Heard.OfType<SimPlaceControlTower>(), ball => ball.DeployableId == battery && !ball.Active);
        Assert.IsType<PyNone>(await host.CallAsync("AnchorStructure", batteryId, anchorPosition));
        Assert.Equal(SpaceContainers.TowerAnchoring, await rig.Deployed.TowerStateAsync(battery));

        static async Task AssertAccessDeniedAsync(Func<Task<PyValue>> call)
        {
            var denied = await Assert.ThrowsAsync<MachoWrappedException>(call);
            Assert.Equal("CrpAccessDenied", denied.Error.UserErrorMessage);
        }
    }

    /// <summary>The pilot holding a POS battery's control grant, read from PostgreSQL.</summary>
    private static async Task<long?> HeldByAsync(Rig rig, long battery)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        return await rig.Deployed.BatteryControllerAsync(connection, null, battery);
    }

    /// <summary>A published starbase-category type that carries the player-control attribute (a POS battery), read from the pinned SDE.</summary>
    private static async Task<int> PlayerControlledBatteryTypeAsync(Rig rig)
    {
        var candidates = new List<int>();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT t.key FROM sde.\"types\" t JOIN sde.groups g ON g.key = t.doc->>'groupID' WHERE (g.doc->>'categoryID')::int = 23 AND t.doc->>'published' = 'true' ORDER BY t.key", connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                candidates.Add(int.Parse(reader.GetString(0), System.Globalization.CultureInfo.InvariantCulture));
        }
        await rig.Statics.EnsureTypesAsync(candidates.ToArray());
        var battery = candidates.FirstOrDefault(id => rig.Statics.Type(id) is { } type && type.Attributes.GetValueOrDefault(1167) > 0);
        Assert.True(battery > 0, "the pinned SDE has no starbase type carrying posPlayerControlStructure (attribute 1167)");
        return battery;
    }

    /// <summary>The fuel blocks of the Amarr tower's race (Helium) and of the Caldari (Nitrogen), SDE 4247 and 4051.</summary>
    private const int HeliumFuelBlock = 4247, NitrogenFuelBlock = 4051;

    /// <summary>Puts fuel blocks in a tower's fuel bay: its container, the items at its id.</summary>
    private static async Task FuelAsync(Rig rig, long tower, int fuelType, long quantity, long owner)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(fuelType, owner, tower, 0, quantity));
        await transaction.CommitAsync();
    }

    /// <summary>The quantity of one fuel block type in a tower's fuel bay.</summary>
    private static async Task<long> BayAsync(Rig rig, long tower, int fuelType) =>
        (await rig.Items.InContainerAsync(tower)).Where(stack => stack.TypeId == fuelType).Sum(stack => stack.Quantity);

    /// <summary>A pilot with the given types in its hold, in space in <paramref name="system"/>, with Anchoring III.</summary>
    private static async Task<(ClientSession Session, long[] Items)> PilotWithItemsAsync(
        Rig rig, int[] typeIds, long system, int account = 1, string name = "Space Tester", long sessionId = 1)
    {
        var character = await rig.NewCharacterAsync(name: name, account: account);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, [new Eve.Skills.CharacterSkill(Anchoring, AnchoringLevel, 0)]);
            await transaction.CommitAsync();
        }
        var items = new long[typeIds.Length];
        for (var index = 0; index < typeIds.Length; index++)
        {
            var granted = (await rig.Ships.GrantAsync(character.CharacterId, typeIds[index], 1, singleton: true))!.Single().After;
            var moved = await rig.Ships.MoveAsync(character.CharacterId, granted.Id, Rig.Station, character.ShipId, CharacterShips.CargoFlag, 1);
            Assert.True(moved is Eve.Ships.ShipChanged, moved.ToString());
            items[index] = granted.Id;
        }
        await PlaceCharacterAtSystemStationAsync(rig, character, (int)system);

        var session = await rig.SessionAsync(character, sessionId);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Events.Of(session);
        session.Set("solarsystemid2", new PyInt(system));
        session.Set("corpid", new PyLong(TestCorporation));
        session.Set("isCEO", PyBool.True);
        session.Set("corprole", new PyLong(1));
        return (session, items);
    }

    private static async Task PlaceCharacterAtSystemStationAsync(Rig rig, Eve.Characters.Created character, int systemId)
    {
        long stationId;
        int constellationId;
        int regionId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await using var stationCommand = new NpgsqlCommand(
                "SELECT key FROM sde.\"npcStations\" WHERE (doc->>'solarSystemID')::int = $1 ORDER BY key LIMIT 1", connection);
            stationCommand.Parameters.Add(new NpgsqlParameter { Value = systemId });
            var stationKey = await stationCommand.ExecuteScalarAsync() as string
                ?? throw new InvalidOperationException($"SDE has no NPC station in system {systemId}");
            stationId = long.Parse(stationKey, System.Globalization.CultureInfo.InvariantCulture);

            await using var systemCommand = new NpgsqlCommand(
                "SELECT (doc->>'constellationID')::int, (doc->>'regionID')::int FROM sde.\"mapSolarSystems\" WHERE key = $1", connection);
            systemCommand.Parameters.Add(new NpgsqlParameter { Value = systemId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            await using var reader = await systemCommand.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                throw new InvalidOperationException($"SDE has no solar system {systemId}");
            constellationId = reader.GetInt32(0);
            regionId = reader.GetInt32(1);
        }

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStationAsync(connection, transaction, character.CharacterId, stationId);
            await rig.Characters.SetLocationAsync(connection, transaction, character.CharacterId, systemId, constellationId, regionId);
            await rig.Items.MoveToOwnerAsync(connection, transaction, character.ShipId, character.CharacterId, stationId, Eve.Inventory.ItemFlags.Hangar);
            await transaction.CommitAsync();
        }
    }

    private static async Task<double[]> MoonWarpPointAsync(Rig rig, ClientSession session, bool surface = false)
    {
        var systemId = (int)(session.GetInt("solarsystemid2") ?? 0);
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT key, (doc->>'radius')::float8, (doc->'position'->>'x')::float8, (doc->'position'->>'y')::float8, (doc->'position'->>'z')::float8 " +
            "FROM sde.\"mapMoons\" WHERE (doc->>'solarSystemID')::int = $1 ORDER BY key LIMIT 1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = systemId });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), $"SDE has no moon in system {systemId}");
        var radius = reader.GetDouble(1);
        var x = reader.GetDouble(2);
        var y = reader.GetDouble(3);
        var z = reader.GetDouble(4);
        if (surface) return [x + radius, y, z];
        var warpRadius = radius + 5_000_000;
        return
        [
            x + warpRadius * Math.Cos(radius),
            y + 1.3 * radius - 7_500,
            z - warpRadius * Math.Sin(radius),
        ];
    }

    /// <summary>Places the unanchored test tower at a real SDE moon warp-in point and sends the explicit posMgr anchor request.</summary>
    private static async Task AnchorAtMoonAsync(Rig rig, ClientSession session, long towerId)
    {
        var warpPoint = await MoonWarpPointAsync(rig, session);
        var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(towerId));
        await rig.Deployed.SaveAsync(record with { Position = warpPoint });
        rig.Sim.PositionAnswers[towerId] = warpPoint;
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = warpPoint;
        var previousMessages = rig.Sim.Heard.Count;
        await rig.Containers.AnchorControlTowerAsync(session, towerId, [0, 0, 0], CancellationToken.None);
        Assert.DoesNotContain(rig.Sim.Heard.Skip(previousMessages).OfType<SimRemoveDeployed>(), message => message.DeployableId == towerId);
        var anchoredRecord = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(towerId));
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = anchoredRecord.Position;
        rig.Sim.DropPointAnswer = (_, distance) =>
            [anchoredRecord.Position[0] + distance, anchoredRecord.Position[1], anchoredRecord.Position[2]];
        AssertControlTowerSlimState(rig, towerId, 1, rig.Now);
    }

    [PgFact]
    public async Task SetLabel_renames_the_starbase_inventory_and_scene_for_an_equipment_configurator()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        var towerId = items[0];
        rig.Registry.Register(rig.Inventory);
        Assert.Equal(towerId, await rig.Containers.LaunchFromShipAsync(session, towerId, CancellationToken.None));
        var before = (await rig.Deployed.GetAsync(towerId))!;
        rig.Sim.PositionAnswers[towerId] = before.Position;
        Events.Of(session);

        Task<PyValue> RenameAsync(string name) =>
            rig.WireCallAsync(session, "invbroker", "SetLabel", [new PyLong(towerId), new PyWString(name)]);

        session.Set("corprole", new PyLong(0));
        await RenameAsync("Denied test name");
        Assert.Equal(before.Name, (await rig.Deployed.GetAsync(towerId))!.Name);
        Assert.DoesNotContain(Events.Of(session), notice => notice.Name == "OnCfgDataChanged");

        session.Set("corprole", new PyLong(1L << 41));
        const string label = "Test tower";
        Assert.Same(PyNone.Instance, await RenameAsync(label));
        Assert.Equal(label, (await rig.Items.GetAsync(towerId))!.CustomName);
        Assert.Equal(label, (await rig.Deployed.GetAsync(towerId))!.Name);
        Assert.Contains(rig.Sim.Heard, message => message is SimSetSlimField
            { FieldName: "name", Value: SimSlimText { Value: label } } update && update.ItemId == towerId);
        Assert.Contains(Events.Of(session), notice => notice.Name == "OnCfgDataChanged");
    }

    [PgFact]
    public async Task Pos_bind_anchors_at_the_live_moon_surface_and_ship_scoops_an_unanchored_tower()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        await rig.Characters.SetCorporationAsync(session.CharacterId!.Value, TestCorporation);
        rig.Sim.MeasureAnswer = 0;
        var tower = items[0];
        var ship = session.GetInt("shipid")!.Value;
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        var bound = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "ship", "MachoBindObject",
            [Py.Tuple(new PyInt(LowSecSystem), new PyInt(5)), PyNone.Instance]));
        Events.Of(session);
        Assert.IsType<PyNone>(await rig.WireCallAsync(session, "ship", "Scoop", [InventoryWire.Id(tower)],
            Rig.OidOf(bound.Items[0])));
        var packets = ((Sink)session.Sink!).Sent.Select(MachoPacket.Decode).OfType<MachoPacket>();
        Assert.Equal([MachoMessage.Notification, MachoMessage.CallRsp], packets.Select(p => p.Type));
        var change = Assert.Single(Events.Of(session));
        Assert.Equal(("OnItemsChanged", "charid"), (change.Name, change.IdType));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(change.Args[0]).Items));
        Assert.Equal((tower, ship, (long)CharacterShips.CargoFlag),
            (Events.Number(row.Values[0]), Events.Number(row.Values[3]), Events.Number(row.Values[4])));
        Assert.Null(await rig.Deployed.GetAsync(tower));
        Assert.Contains(new SimRemoveDeployed(tower), rig.Sim.Heard);

        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        var surface = await MoonWarpPointAsync(rig, session, surface: true);
        rig.Sim.PositionAnswers[ship] = rig.Sim.PositionAnswers[tower] = surface;
        rig.Registry.Register(new PosMgrService(anchorControlTower: (pilot, id, xyz, token) =>
            new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, id, xyz, token))));
        var nested = Py.Tuple(new PyStr("AnchorStructure"),
            Py.Tuple(InventoryWire.Id(tower), Py.Tuple(new PyInt(0), new PyInt(0), new PyInt(0))), new PyDict([]));
        Events.Of(session);
        var start = rig.Sim.Heard.Count;
        var result = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "posMgr", "MachoBindObject",
            [new PyInt(LowSecSystem), nested]));
        Assert.IsType<PySubStruct>(result.Items[0]);
        Assert.IsType<PyNone>(result.Items[1]);
        Assert.Empty(Events.Of(session));
        Assert.Equal(["posState", "posTimestamp"], rig.Sim.Heard.Skip(start).OfType<SimSetSlimField>()
            .Where(field => field.ItemId == tower).Select(field => field.FieldName));
        AssertControlTowerSlimState(rig, tower, 1, rig.Now);
        Assert.Equal(rig.Now + AnchoringMs, (await rig.Deployed.GetAsync(tower))!.ActivateAtMs);
    }

    [PgFact]
    public async Task A_tower_dropped_forward_at_the_moon_warp_range_limit_anchors_through_pos_mgr()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        var tower = items[0];
        var warpPoint = await MoonWarpPointAsync(rig, session);
        var shipId = session.GetInt("shipid")!.Value;
        rig.Sim.PositionAnswers[shipId] = [warpPoint[0] + 100_000, warpPoint[1], warpPoint[2]];
        rig.Sim.DropPointAnswer = (_, distance) => [warpPoint[0] + 100_000 + distance, warpPoint[1], warpPoint[2]];
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        var launched = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        rig.Sim.PositionAnswers[tower] = launched.Position;

        await using var host = await PosMgrHostWire.StartAsync(new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token))),
            session, () => rig.Now);
        await host.CallAsync("AnchorStructure", new PyLong(tower), Py.Tuple(new PyInt(0), new PyInt(0), new PyInt(0)));

        var anchored = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        var offset = anchored.Position.Zip(warpPoint, (axis, origin) => Math.Pow(axis - origin, 2)).Sum();
        Assert.InRange(Math.Sqrt(offset), 99_999.99, 100_000.01);
        AssertControlTowerSlimState(rig, tower, 1, rig.Now);
    }

    private static void AssertControlTowerSlimState(Rig rig, long towerId, int state, long? startedAtMs)
    {
        var fields = rig.Sim.Heard.OfType<SimSetSlimField>().Where(field => field.ItemId == towerId).ToArray();
        var stateField = fields.Last(field => field.FieldName == "posState");
        Assert.Equal(state, Assert.IsType<SimSlimInt>(stateField.Value).Value);
        var timestampField = fields.Last(field => field.FieldName == "posTimestamp");
        if (startedAtMs is { } started)
            Assert.Equal(Py.FileTimeFromUnixMs(started), Assert.IsType<SimSlimInt>(timestampField.Value).Value);
        else
            Assert.IsType<SimSlimNone>(timestampField.Value);
    }

    [PgFact]
    public async Task PosMgr_control_tower_calls_roundtrip_client_shapes_persist_configuration_and_notify_after_commit()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Containers.CharacterSessions = rig.CharacterSessions;
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        var tower = items[0];
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();

        ValueTask<IReadOnlyList<ControlTowerRow>> ReadTowers(ClientSession pilot, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyList<ControlTowerRow>>(
                pilot.GetInt("corpid") == TestCorporation
                    ? [new ControlTowerRow(ControlTower, tower, (int)LowSecSystem)]
                    : []);
        }

        await using var posMgrHost = await PosMgrHostWire.StartAsync(new PosMgrService(readControlTowers: ReadTowers,
            unanchorControlTower: (pilot, itemId, token) => new ValueTask(rig.Containers.UnanchorControlTowerAsync(pilot, itemId, token)),
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync), session, () => rig.Now);

        async Task<PyValue> Call(string method, params PyValue[] args) => await posMgrHost.CallAsync(method, args);
        void SetBothSessions(string key, PyValue value)
        {
            session.Set(key, value);
            posMgrHost.Session.Set(key, value);
        }

        var towerRows = Assert.IsType<PyList>(await Call("GetControlTowers"));
        var towerRow = Assert.IsType<PyList>(Assert.Single(towerRows.Items));
        Assert.Equal(new long[] { ControlTower, tower, LowSecSystem }, towerRow.Items.Select(Events.Number));

        Assert.Equal(1.0, Assert.IsType<PyReal>(await Call("GetConsumptionFactor", new PyLong(tower))).Value);
        var moon = Assert.IsType<PyTuple>(await Call("GetMoonForTower", new PyLong(tower)));
        Assert.True(Events.Number(moon.Items[0]) > 0);
        Assert.IsType<PyNone>(moon.Items[1]);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT key FROM sde.\"types\" WHERE (doc->>'groupID')::int = 404 AND doc->>'published' = 'true' ORDER BY key LIMIT 1", connection))
        {
            var typeId = int.Parse((string)(await command.ExecuteScalarAsync())!);
            var silo = (await rig.Ships.GrantAsync(session.CharacterId!.Value, typeId, 1, singleton: true))!.Single().After;
            await rig.Statics.EnsureTypesAsync([typeId]);
            var capacityAttribute = Assert.IsType<int>(rig.Statics.AttributeId("capacity"));
            var expectedCapacity = rig.Statics.Type(typeId)!.Attributes[capacityAttribute];
            var capacity = Assert.IsType<PyReal>(await Call("GetSiloCapacityByItemID", new PyLong(silo.Id))).Value;
            Assert.Equal(expectedCapacity, capacity, 8);
        }

        await Call("SetTowerSentrySettings", new PyLong(tower), new PyReal(5.5), new PyReal(-2.5),
            PyBool.True, PyBool.False, PyBool.False);
        var sentryReply = await Call("GetTowerSentrySettings", new PyLong(tower));
        var sentry = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(sentryReply)));
        Assert.Equal(ObjectExKind.Ex2, sentry.Kind);
        var constructor = Assert.IsType<PyTuple>(sentry.Header).Items;
        Assert.Equal(new PyToken("carbon.common.script.sys.row.Row"), Assert.Single(Assert.IsType<PyTuple>(constructor[0]).Items));
        var sentryFields = Assert.IsType<PyTuple>(constructor[1]).Items;
        var sentryHeader = Assert.IsType<PyList>(sentryFields[0]);
        Assert.Equal(new[] { "standing", "status", "statusDrop", "war", "standingOwnerID" },
            sentryHeader.Items.Select(JsSemantics.StringValue));
        var sentryLine = Assert.IsType<PyList>(sentryFields[1]);
        Assert.Equal(5.5, Assert.IsType<PyReal>(sentryLine.Items[0]).Value);
        Assert.Equal(-2.5, Assert.IsType<PyReal>(sentryLine.Items[1]).Value);
        Assert.Equal(PyBool.True, sentryLine.Items[2]);
        Assert.Equal(PyBool.False, sentryLine.Items[3]);
        Assert.Equal(TestCorporation, Events.Number(sentryLine.Items[4]));

        var calendarUpdates = new List<string>();
        rig.Events.Subscribe("test.tower.notification_settings", [SpaceContainers.ControlTowerEligibilityChangedTopic],
            async (context, token) =>
            {
                if (context.Event.Key == $"tower:{tower}")
                    calendarUpdates.Add((await rig.Deployed.TowerConfigurationAsync(context.Connection, context.Transaction, tower, token))!);
            });
        await rig.Events.PumpAsync();
        calendarUpdates.Clear();
        await Call("SetTowerNotifications", new PyLong(tower), PyBool.True, PyBool.False);
        await rig.Events.PumpAsync();
        using (var calendarConfiguration = System.Text.Json.JsonDocument.Parse(Assert.Single(calendarUpdates)))
            Assert.True(calendarConfiguration.RootElement.GetProperty("notifications").GetProperty("showInCalendar").GetBoolean());
        var notifications = Assert.IsType<PyObject>(await Call("GetTowerNotificationSettings", new PyLong(tower)));
        var notificationFields = Assert.IsType<PyDict>(notifications.Args);
        Assert.Equal(PyBool.True, Field(notificationFields, "showInCalendar"));
        Assert.Equal(PyBool.False, Field(notificationFields, "sendFuelNotifications"));

        // playerOwned.EnterTowerPassword uses the two-argument form; omitted
        // access flags must retain the tower's saved policy (V24.01 playerOwned.py:173-180).
        await Call("SetTowerPassword", new PyLong(tower), new PyStr("entry-password"));
        using (var entryConfig = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower)))
        {
            Assert.True(entryConfig.RootElement.GetProperty("allowCorp").GetBoolean());
            Assert.True(entryConfig.RootElement.GetProperty("allowAlliance").GetBoolean());
            Assert.NotNull(entryConfig.RootElement.GetProperty("passwordHash").GetString());
        }

        await Call("SetTowerPassword", new PyLong(tower), new PyStr("tower-secret"), PyBool.True, PyBool.False);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        using (var json = System.Text.Json.JsonDocument.Parse(
            (await rig.Deployed.TowerConfigurationAsync(connection, null, tower))!))
        {
            var saved = json.RootElement.GetProperty("passwordHash").GetString();
            Assert.NotNull(saved);
            Assert.NotEqual("tower-secret", saved);
            Assert.Equal(64, saved.Length);
            Assert.Equal(32, json.RootElement.GetProperty("passwordSalt").GetString()!.Length);
        }
        var passwordConfigBeforeDisable = await ReadConfigurationAsync(rig, tower);
        using (var passwordConfigJson = System.Text.Json.JsonDocument.Parse(passwordConfigBeforeDisable))
        {
            var existingHash = passwordConfigJson.RootElement.GetProperty("passwordHash").GetString();
            await Call("SetTowerPassword", new PyLong(tower), PyBool.False, PyBool.False, PyBool.False);
            using var passwordConfigAfterDisable = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower));
            Assert.Equal(existingHash, passwordConfigAfterDisable.RootElement.GetProperty("passwordHash").GetString());
            Assert.False(passwordConfigAfterDisable.RootElement.GetProperty("allowCorp").GetBoolean());
            Assert.False(passwordConfigAfterDisable.RootElement.GetProperty("allowAlliance").GetBoolean());
        }

        var deployFlags = Py.Dict(("anchor", new PyInt(1)), ("unanchor", new PyInt(1)),
            ("online", new PyInt(1)), ("offline", new PyInt(0)));
        var usageFlags = Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
            [Py.List(new PyLong(tower), new PyInt(2), new PyInt(3), new PyInt(3))]);
        await Call("SetStarbasePermissions", new PyLong(tower), deployFlags, usageFlags);
        var permissions = Assert.IsType<PyTuple>(await Call("GetStarbasePermissions", new PyLong(tower)));
        var savedDeployFlags = Assert.IsType<PyDict>(permissions.Items[0]);
        Assert.Equal(new PyInt(1), savedDeployFlags.Entries.Single(entry => JsSemantics.StringValue(entry.Key) == "unanchor").Value);
        var permissionRowset = Assert.IsType<PyObject>(permissions.Items[1]);
        var rowsetFields = Assert.IsType<PyDict>(permissionRowset.Args);
        Assert.Equal(new[] { "structureID", "viewput", "viewputtake", "use" },
            Assert.IsType<PyList>(Field(rowsetFields, "header")).Items.Select(JsSemantics.StringValue));
        var permissionRows = Assert.IsType<PyList>(Field(rowsetFields, "lines"));
        var permissionRow = Assert.IsType<PyList>(Assert.Single(permissionRows.Items));
        Assert.Equal(new PyToken("util.Row"), Field(rowsetFields, "RowClass"));
        Assert.Equal(new long[] { tower, 2, 3, 3 }, permissionRow.Items.Select(Events.Number));

        var editedUsage = Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
            [Py.List(permissionRow.Items[0], new PyInt(1), new PyInt(2), permissionRow.Items[3])]);
        await Call("SetStarbasePermissions", new PyLong(tower), savedDeployFlags, editedUsage);
        var reopened = Assert.IsType<PyTuple>(await Call("GetStarbasePermissions", new PyLong(tower)));
        var reopenedFields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(reopened.Items[1]).Args);
        var reopenedRow = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyList>(Field(reopenedFields, "lines")).Items));
        Assert.Equal(new long[] { tower, 1, 2, 3 }, reopenedRow.Items.Select(Events.Number));

        var priorConfig = await ReadConfigurationAsync(rig, tower);
        var invalidProvisionError = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(
            "ChangeStructureProvisionType", new PyLong(tower), new PyLong(tower + 100), new PyInt(34)));
        Assert.Equal("CustomNotify", invalidProvisionError.Error.UserErrorMessage);
        Assert.Equal(priorConfig, await ReadConfigurationAsync(rig, tower));

        _ = Events.Of(session);
        var malformedConfig = await ReadConfigurationAsync(rig, tower);
        var malformedLinks = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(
            "LinkResourceForTower", new PyLong(tower), new PyStr("invalid-links")));
        Assert.Equal("CustomNotify", malformedLinks.Error.UserErrorMessage);
        Assert.Equal(malformedConfig, await ReadConfigurationAsync(rig, tower));
        Assert.Empty(Events.Of(session));

        var seededLinks = System.Text.Json.Nodes.JsonNode.Parse(malformedConfig)!;
        seededLinks["links"] = new System.Text.Json.Nodes.JsonArray
        {
            new System.Text.Json.Nodes.JsonObject
            {
                ["fromItemId"] = 980_000_101,
                ["toItemId"] = 980_000_102,
                ["typeId"] = 34,
            },
        };
        await using (var linkConnection = await rig.Source.OpenConnectionAsync())
        await using (var linkTransaction = await linkConnection.BeginTransactionAsync())
        {
            Assert.True(await rig.Deployed.SetTowerConfigurationAsync(linkConnection, linkTransaction, tower,
                seededLinks.ToJsonString()));
            await linkTransaction.CommitAsync();
        }

        var observer = new ClientSession(new Sink()) { SessionId = 42, ClientId = 42, UserId = 43, NodeId = 1 };
        observer.CharacterId = 980_000_042;
        observer.Set("corpid", new PyLong(TestCorporation));
        observer.Set("solarsystemid2", new PyInt((int)LowSecSystem));
        rig.CharacterSessions.Enter(observer.CharacterId.Value, observer);
        var linkResult = Assert.IsType<PyBool>(await Call("LinkResourceForTower", new PyLong(tower), new PyList([])));
        Assert.True(linkResult.Value);
        var wireNotification = Assert.Single(posMgrHost.Notifications);
        Assert.Equal("OnMoonProcessChange", wireNotification.Dest.BroadcastId);
        Assert.Equal("clientID", wireNotification.Dest.IdType);
        var linkEvent = Assert.Single(Events.Of(session));
        Assert.Equal("OnMoonProcessChange", linkEvent.Name);
        Assert.Equal("clientID", linkEvent.IdType);
        Assert.Equal(2, linkEvent.Args.Length);
        Assert.Equal(tower, Events.Number(linkEvent.Args[0]));
        Assert.Empty(Assert.IsType<PyList>(linkEvent.Args[1]).Items);
        using (var clearedLinks = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower)))
            Assert.Empty(clearedLinks.RootElement.GetProperty("links").EnumerateArray());
        var observerEvent = Assert.Single(Events.Of(observer));
        Assert.Equal("OnMoonProcessChange", observerEvent.Name);
        Assert.Equal(tower, Events.Number(observerEvent.Args[0]));

        var cycleError = await Assert.ThrowsAsync<MachoWrappedException>(() => Call("RunMoonProcessCycleforTower", new PyLong(tower)));
        Assert.Equal("CustomNotify", cycleError.Error.UserErrorMessage);
        Assert.Empty(Assert.IsType<PyList>(await Call("GetMoonProcessInfoForTower", new PyLong(tower))).Items);
        SetBothSessions("role", new PyLong(1L << 54));
        var gmCycleError = await Assert.ThrowsAsync<MachoWrappedException>(() => Call("RunMoonProcessCycleforTower", new PyLong(tower)));
        Assert.Equal("CustomNotify", gmCycleError.Error.UserErrorMessage);
        Assert.Contains("No production links are configured", Texts(gmCycleError.Error.Payload));
        SetBothSessions("role", new PyInt(0));

        var rebuilt = new PosMgrService(readControlTowers: ReadTowers,
            unanchorControlTower: (pilot, itemId, token) => new ValueTask(rig.Containers.UnanchorControlTowerAsync(pilot, itemId, token)),
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        posMgrHost.Registry.Register(rebuilt);
        var persistedNotifications = Assert.IsType<PyObject>(await Call("GetTowerNotificationSettings", new PyLong(tower)));
        var persistedNotificationFields = Assert.IsType<PyDict>(persistedNotifications.Args);
        Assert.Equal(PyBool.True, Field(persistedNotificationFields, "showInCalendar"));
        Assert.Equal(PyBool.False, Field(persistedNotificationFields, "sendFuelNotifications"));

        await Call("SetStarbasePermissions", new PyLong(tower),
            Py.Dict(("anchor", new PyInt(1)), ("unanchor", new PyInt(0)), ("online", new PyInt(1)), ("offline", new PyInt(0))),
            usageFlags);
        SetBothSessions("isCEO", PyBool.False);
        SetBothSessions("corprole", new PyLong(0));
        var deniedUnanchor = await Assert.ThrowsAsync<MachoWrappedException>(() => Call("UnanchorStructure", new PyLong(tower)));
        Assert.Equal("CrpAccessDenied", deniedUnanchor.Error.UserErrorMessage);
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));

        SetBothSessions("isCEO", PyBool.True);
        await Call("SetStarbasePermissions", new PyLong(tower), deployFlags, usageFlags);
        session.Set("isCEO", PyBool.False);
        Assert.IsType<PyNone>(await Call("UnanchorStructure", new PyLong(tower)));
        Assert.Equal("unanchoring", await rig.Deployed.TowerStateAsync(tower));
    }

    [PgFact]
    public async Task PosMgr_anchors_POS_modules_and_roundtrips_module_permissions_and_production_links_over_host_wire()
    {
        await using var rig = await Rig.CreateAsync();
        int siloTypeId;
        int materialTypeId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await using var siloCommand = new NpgsqlCommand(
                "SELECT key FROM sde.\"types\" WHERE (doc->>'groupID')::int = 404 AND doc->>'published' = 'true' ORDER BY key LIMIT 1", connection);
            siloTypeId = int.Parse((string)(await siloCommand.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
            await using var materialCommand = new NpgsqlCommand(
                "SELECT key FROM sde.\"types\" WHERE (doc->>'groupID')::int = 427 AND doc->>'published' = 'true' ORDER BY key LIMIT 1", connection);
            materialTypeId = int.Parse((string)(await materialCommand.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        }

        rig.Containers.CharacterSessions = rig.CharacterSessions;
        int moonHarvesterTypeId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await using var harvesterCommand = new NpgsqlCommand(
                "SELECT key FROM sde.\"types\" WHERE (doc->>'groupID')::int = 416 AND doc->>'published' = 'true' ORDER BY key LIMIT 1", connection);
            moonHarvesterTypeId = int.Parse((string)(await harvesterCommand.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        }
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, siloTypeId, siloTypeId, moonHarvesterTypeId], LowSecSystem);
        var (tower, sourceSilo, destinationSilo, moonHarvester) = (items[0], items[1], items[2], items[3]);
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();

        var towerRecord = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var host = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        await using var concurrentHost = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        async Task<PyValue> Call(string method, params PyValue[] args) => await host.CallAsync(method, args);

        // The production UI manages modules attached by the starbase anchoring flow.
        // This must create authoritative space state before posMgr accepts module IDs.
        Assert.Equal(sourceSilo, await rig.Containers.LaunchFromShipAsync(session, sourceSilo, CancellationToken.None));
        Assert.Equal(destinationSilo, await rig.Containers.LaunchFromShipAsync(session, destinationSilo, CancellationToken.None));
        var sourcePosition = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        var destinationPosition = new[] { towerRecord.Position[0] + 20_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[sourceSilo] = sourcePosition;
        rig.Sim.PositionAnswers[destinationSilo] = destinationPosition;
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = sourcePosition;
        await Call("AnchorStructure", new PyLong(sourceSilo), new PyTuple(sourcePosition.Select(value => (PyValue)new PyReal(value)).ToArray()));
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = destinationPosition;
        await Call("AnchorStructure", new PyLong(destinationSilo), new PyTuple(destinationPosition.Select(value => (PyValue)new PyReal(value)).ToArray()));
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();

        Assert.Equal(moonHarvester, await rig.Containers.LaunchFromShipAsync(session, moonHarvester, CancellationToken.None));
        var harvesterPosition = new[] { towerRecord.Position[0] + 30_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[moonHarvester] = harvesterPosition;
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = harvesterPosition;
        await Call("AnchorStructure", new PyLong(moonHarvester), new PyTuple(harvesterPosition.Select(value => (PyValue)new PyReal(value)).ToArray()));
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();

        // V24 can clear a moon harvester provision even when no historical abundance profile exists.
        await Call("ChangeStructureProvisionType", new PyLong(tower), new PyLong(moonHarvester), PyNone.Instance);
        using (var clearedProvision = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower)))
            Assert.False(clearedProvision.RootElement.GetProperty("provisionTypes").TryGetProperty(moonHarvester.ToString(), out _));

        var beforeInvalidProvision = await ReadConfigurationAsync(rig, tower);
        var invalidProvision = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(
            "ChangeStructureProvisionType", new PyLong(tower), new PyLong(sourceSilo), new PyInt(moonHarvesterTypeId)));
        Assert.Equal("CustomNotify", invalidProvision.Error.UserErrorMessage);
        Assert.Equal(beforeInvalidProvision, await ReadConfigurationAsync(rig, tower));

        await Task.WhenAll(
            host.CallAsync("ChangeStructureProvisionType", new PyLong(tower), new PyLong(sourceSilo), new PyInt(materialTypeId)),
            concurrentHost.CallAsync("ChangeStructureProvisionType", new PyLong(tower), new PyLong(destinationSilo), new PyInt(materialTypeId)));
        // A retried request is idempotent and preserves the other module's committed provision.
        await Call("ChangeStructureProvisionType", new PyLong(tower), new PyLong(sourceSilo), new PyInt(materialTypeId));
        using (var concurrentProvisions = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower)))
        {
            var provisions = concurrentProvisions.RootElement.GetProperty("provisionTypes");
            Assert.Equal(materialTypeId, provisions.GetProperty(sourceSilo.ToString()).GetInt32());
            Assert.Equal(materialTypeId, provisions.GetProperty(destinationSilo.ToString()).GetInt32());
        }
        var deployFlags = Py.Dict(("anchor", new PyInt(1)), ("unanchor", new PyInt(1)),
            ("online", new PyInt(1)), ("offline", new PyInt(1)));
        var usageFlags = Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
        [
            Py.List(new PyLong(tower), new PyInt(1), new PyInt(0), new PyInt(0)),
            Py.List(new PyLong(sourceSilo), new PyInt(2), new PyInt(1), new PyInt(1)),
            Py.List(new PyLong(destinationSilo), new PyInt(1), new PyInt(2), new PyInt(3)),
        ]);
        var duplicateUsageFlags = Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
        [
            Py.List(new PyLong(sourceSilo), new PyInt(2), new PyInt(1), new PyInt(1)),
            Py.List(new PyLong(sourceSilo), new PyInt(1), new PyInt(0), new PyInt(0)),
        ]);
        var duplicatePermissions = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(
            "SetStarbasePermissions", new PyLong(tower), deployFlags, duplicateUsageFlags));
        Assert.Equal("CustomNotify", duplicatePermissions.Error.UserErrorMessage);
        var unassociatedUsageFlags = Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
            [Py.List(new PyLong(tower + 100), new PyInt(1), new PyInt(0), new PyInt(0))]);
        var beforeUnassociatedPermissions = await ReadConfigurationAsync(rig, tower);
        var unassociatedPermissions = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(
            "SetStarbasePermissions", new PyLong(tower), deployFlags, unassociatedUsageFlags));
        Assert.Equal("CustomNotify", unassociatedPermissions.Error.UserErrorMessage);
        Assert.Equal(beforeUnassociatedPermissions, await ReadConfigurationAsync(rig, tower));
        await Call("SetStarbasePermissions", new PyLong(tower), deployFlags, usageFlags);
        var permissions = Assert.IsType<PyTuple>(await Call("GetStarbasePermissions", new PyLong(tower)));
        var permissionFields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(permissions.Items[1]).Args);
        var rows = Assert.IsType<PyList>(Field(permissionFields, "lines"));
        Assert.Equal(new[] { tower, sourceSilo, destinationSilo, moonHarvester }, rows.Items
            .Select(row => Events.Number(Assert.IsType<PyList>(row).Items[0])).ToArray());
        Assert.Equal(new long[][]
        {
            [tower, 1, 0, 0], [sourceSilo, 2, 1, 1], [destinationSilo, 1, 2, 3], [moonHarvester, 3, 0, 0],
        }, rows.Items.Select(row => Assert.IsType<PyList>(row).Items.Select(Events.Number).ToArray()).ToArray());

        var beforeInvalidLink = await ReadConfigurationAsync(rig, tower);
        var mismatchedLink = await Assert.ThrowsAsync<MachoWrappedException>(() => Call("LinkResourceForTower", new PyLong(tower), new PyList
        ([Py.List(new PyLong(sourceSilo), new PyLong(destinationSilo), new PyInt(moonHarvesterTypeId))])));
        Assert.Equal("CustomNotify", mismatchedLink.Error.UserErrorMessage);
        Assert.Equal(beforeInvalidLink, await ReadConfigurationAsync(rig, tower));
        var cycleError = await Assert.ThrowsAsync<MachoWrappedException>(() => Call("LinkResourceForTower", new PyLong(tower), new PyList
        ([Py.List(new PyLong(sourceSilo), new PyLong(destinationSilo), new PyInt(materialTypeId)),
            Py.List(new PyLong(destinationSilo), new PyLong(sourceSilo), new PyInt(materialTypeId))])));
        Assert.Equal("CustomNotify", cycleError.Error.UserErrorMessage);
        host.Notifications.Clear();
        Assert.Equal(PyBool.True, await Call("LinkResourceForTower", new PyLong(tower), new PyList
        ([Py.List(new PyLong(sourceSilo), new PyLong(destinationSilo), new PyInt(materialTypeId))])));
        var notification = Assert.Single(host.Notifications, notice => notice.Dest.BroadcastId == "OnMoonProcessChange");
        Assert.Equal("clientID", notification.Dest.IdType);
        var notificationArguments = NotificationArguments(notification);
        Assert.Equal(tower, Events.Number(notificationArguments[0]));
        Assert.Empty(Assert.IsType<PyList>(notificationArguments[1]).Items);
        using var persisted = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower));
        Assert.Equal(materialTypeId, persisted.RootElement.GetProperty("provisionTypes").GetProperty(sourceSilo.ToString()).GetInt32());
        Assert.Equal(1, persisted.RootElement.GetProperty("links").GetArrayLength());
        Assert.Equal(sourceSilo, persisted.RootElement.GetProperty("links")[0].GetProperty("fromItemId").GetInt64());
        Assert.Equal(tower, (await rig.Deployed.GetAsync(sourceSilo))!.ControlTowerId);
        Assert.Equal(tower, (await rig.Deployed.GetAsync(destinationSilo))!.ControlTowerId);
        Assert.Equal(tower, (await rig.Deployed.GetAsync(moonHarvester))!.ControlTowerId);

        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreDeployedAsync((int)LowSecSystem);
        var restoredModules = rig.Sim.Heard.OfType<SimPlaceControlTower>().Where(ball =>
            ball.DeployableId == sourceSilo || ball.DeployableId == destinationSilo || ball.DeployableId == moonHarvester).ToArray();
        Assert.Equal(3, restoredModules.Length);
        Assert.All(restoredModules, ball => Assert.True(ball.Active));
        AssertControlTowerSlimState(rig, sourceSilo, 1, null);
        AssertControlTowerSlimState(rig, destinationSilo, 1, null);
        AssertControlTowerSlimState(rig, moonHarvester, 1, null);
    }

    [PgFact]
    public async Task PosMgr_forced_production_cycle_moves_configured_material_between_online_silos_over_host_wire()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Containers.CharacterSessions = rig.CharacterSessions;
        int siloTypeId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT key FROM sde.\"types\" WHERE (doc->>'groupID')::int = 404 AND doc->>'published' = 'true' ORDER BY key LIMIT 1", connection))
        {
            siloTypeId = int.Parse((string)(await command.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        }
        await rig.Statics.EnsureTypesAsync([ControlTower]);
        var periodAttribute = Assert.IsType<int>(rig.Statics.AttributeId("posControlTowerPeriod"));
        var productionPeriodMs = checked((long)rig.Statics.Type(ControlTower)!.Attributes[periodAttribute]);

        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, siloTypeId, siloTypeId], LowSecSystem);
        var (tower, sourceSilo, destinationSilo) = (items[0], items[1], items[2]);
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        var towerRecord = (await rig.Deployed.GetAsync(tower))!;

        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var host = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        async Task<PyValue> Call(string method, params PyValue[] args) => await host.CallAsync(method, args);

        foreach (var (module, offset) in new[] { (sourceSilo, 10_000.0), (destinationSilo, 20_000.0) })
        {
            Assert.Equal(module, await rig.Containers.LaunchFromShipAsync(session, module, CancellationToken.None));
            var position = new[] { towerRecord.Position[0] + offset, towerRecord.Position[1], towerRecord.Position[2] };
            rig.Sim.PositionAnswers[module] = position;
            rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = position;
            await Call("AnchorStructure", new PyLong(module),
                new PyTuple(position.Select(value => (PyValue)new PyReal(value)).ToArray()));
            rig.Now += AnchoringMs;
            await rig.Scheduler.RunDueAsync();
        }

        await Call("ChangeStructureProvisionType", new PyLong(tower), new PyLong(sourceSilo), new PyInt(34));
        await Call("ChangeStructureProvisionType", new PyLong(tower), new PyLong(destinationSilo), new PyInt(34));
        Assert.Equal(PyBool.True, await Call("LinkResourceForTower", new PyLong(tower), new PyList
        ([Py.List(new PyLong(sourceSilo), new PyLong(destinationSilo), new PyInt(34))])));
        Assert.Null(await rig.Scheduler.FindAsync(SpaceContainers.ControlTowerProductionCycleJob, $"tower:{tower}"));

        var sourceRecord = (await rig.Deployed.GetAsync(sourceSilo))!;
        var destinationRecord = (await rig.Deployed.GetAsync(destinationSilo))!;
        await rig.Deployed.SetTowerStateAsync(tower, "online");
        await rig.Deployed.SetTowerStateAsync(sourceSilo, "online");
        await rig.Deployed.SetTowerStateAsync(destinationSilo, "offline");
        await rig.Containers.RestoreProductionCyclesAsync();
        var productionJob = await rig.Scheduler.FindAsync(SpaceContainers.ControlTowerProductionCycleJob, $"tower:{tower}");
        Assert.NotNull(productionJob);
        Assert.Equal(rig.Now + productionPeriodMs + 1, productionJob.RunAtMs);
        await FuelAsync(rig, tower, HeliumFuelBlock, 80, towerRecord.OwnerId);
        await rig.Scheduler.ScheduleAsync(new Eve.Scheduler.JobSpec(SpaceContainers.ControlTowerFuelJob, productionJob.RunAtMs - 1)
        {
            Key = $"tower:{tower}",
            Payload = new SpaceContainers.ControlTowerFuelDue(tower),
        });
        await rig.Statics.EnsureTypesAsync([siloTypeId, 34]);
        var capacityAttribute = Assert.IsType<int>(rig.Statics.AttributeId("capacity"));
        var volumeAttribute = Assert.IsType<int>(rig.Statics.AttributeId("volume"));
        var capacity = rig.Statics.Type(siloTypeId)!.Attributes[capacityAttribute];
        var materialVolume = rig.Statics.Type(34)!.Attributes[volumeAttribute];
        var existingQuantity = checked((long)Math.Floor(capacity / materialVolume) - 5);
        Assert.True(existingQuantity > 0);
        var expectedTransfer = Math.Min(12L,
            checked((long)Math.Floor(Math.Max(0, (capacity - existingQuantity * materialVolume) / materialVolume))));
        Assert.InRange(expectedTransfer, 1, 12);
        long fullDestinationStack;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            _ = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(34, sourceRecord.OwnerId, sourceSilo, 0, 12));
            fullDestinationStack = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(34, destinationRecord.OwnerId, destinationSilo, 0, existingQuantity));
            await transaction.CommitAsync();
        }
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = sourceRecord.Position;
        rig.CharacterSessions.Enter(host.Session.CharacterId!.Value, host.Session);

        host.Session.Set("role", new PyLong(0));
        var deniedCycle = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Call("RunMoonProcessCycleforTower", new PyLong(tower)));
        Assert.Contains("Only a Game Master", Texts(deniedCycle.Error.Payload));
        Assert.Equal(12, Assert.Single(await rig.Items.InContainerAsync(sourceSilo)).Quantity);

        host.Session.Set("role", new PyLong(1L << 54));
        host.Notifications.Clear();
        Assert.IsType<PyNone>(await Call("RunMoonProcessCycleforTower", new PyLong(tower)));
        Assert.Equal(12, (await rig.Items.InContainerAsync(sourceSilo)).Single().Quantity);
        Assert.Equal(existingQuantity, Assert.Single(await rig.Items.InContainerAsync(destinationSilo)).Quantity);
        Assert.Empty(host.Notifications);

        await rig.Deployed.SetTowerStateAsync(destinationSilo, "online");
        var (concurrentSession, _) = await PilotWithItemsAsync(rig, [], LowSecSystem,
            account: 2, name: "POS Cycle Observer", sessionId: 2);
        await using var concurrentHost = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        concurrentHost.Session.Set("role", new PyLong(1L << 54));
        host.Notifications.Clear();
        concurrentHost.Notifications.Clear();
        rig.CharacterSessions.Enter(host.Session.CharacterId!.Value, host.Session);
        rig.CharacterSessions.Enter(concurrentSession.CharacterId!.Value, concurrentSession);
        var concurrentCycles = await Task.WhenAll(
            Call("RunMoonProcessCycleforTower", new PyLong(tower)),
            concurrentHost.CallAsync("RunMoonProcessCycleforTower", new PyLong(tower)));
        Assert.All(concurrentCycles, result => Assert.IsType<PyNone>(result));
        Assert.Equal(12 - expectedTransfer, Assert.Single(await rig.Items.InContainerAsync(sourceSilo)).Quantity);
        var destinationContents = await rig.Items.InContainerAsync(destinationSilo);
        Assert.Equal(2, destinationContents.Count);
        Assert.Equal(existingQuantity, Assert.Single(destinationContents, item => item.Id == fullDestinationStack).Quantity);
        var moved = Assert.Single(destinationContents, item => item.Id != fullDestinationStack);
        Assert.Equal(34, moved.TypeId);
        Assert.Equal(expectedTransfer, moved.Quantity);
        Assert.Equal(destinationSilo, moved.LocationId);
        Assert.Equal(sourceRecord.OwnerId, moved.OwnerId);
        var callerRefreshes = host.Notifications.Concat(concurrentHost.Notifications)
            .Where(notice => notice.Dest.BroadcastId == "OnMoonProcessChange").ToArray();
        Assert.Single(host.Notifications, notice => notice.Dest.BroadcastId == "OnMoonProcessChange");
        var observerRefreshes = Events.Of(concurrentSession).Where(notification => notification.Name == "OnMoonProcessChange").ToArray();
        var directConcurrentRefreshes = concurrentHost.Notifications
            .Where(notice => notice.Dest.BroadcastId == "OnMoonProcessChange").ToArray();
        Assert.Single(observerRefreshes);
        Assert.InRange(directConcurrentRefreshes.Length, 0, 1);
        Assert.Equal(2 + directConcurrentRefreshes.Length, callerRefreshes.Length + observerRefreshes.Length);
        Assert.All(callerRefreshes, refresh =>
        {
            Assert.Equal("clientID", refresh.Dest.IdType);
            var refreshArguments = NotificationArguments(refresh);
            Assert.Equal(tower, Events.Number(refreshArguments[0]));
            Assert.IsType<PyList>(refreshArguments[1]);
        });
        Assert.All(observerRefreshes, refresh =>
        {
            Assert.Equal("clientID", refresh.IdType);
            Assert.Equal(tower, Events.Number(refresh.Args[0]));
            Assert.IsType<PyList>(refresh.Args[1]);
        });

        rig.CharacterSessions.Enter(session.CharacterId!.Value, host.Session);
        host.Notifications.Clear();
        Assert.IsType<PyNone>(await Call("RunMoonProcessCycleforTower", new PyLong(tower)));
        Assert.Equal(12 - expectedTransfer, Assert.Single(await rig.Items.InContainerAsync(sourceSilo)).Quantity);
        Assert.Equal(2, (await rig.Items.InContainerAsync(destinationSilo)).Count);
        Assert.Empty(host.Notifications);
        using var persistedCycle = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower));
        Assert.Equal(4, persistedCycle.RootElement.GetProperty("production").GetProperty("cyclesCompleted").GetInt64());
        Assert.Equal("waiting", persistedCycle.RootElement.GetProperty("production").GetProperty("status").GetString());
        Assert.True(persistedCycle.RootElement.GetProperty("production").GetProperty("lastCycleAtMs").GetInt64() > 0);

        await using var restartedScheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now,
            new Eve.Scheduler.SchedulerOptions { Concurrency = 1 }, rig.SchedulerSchema);
        restartedScheduler.Register(SpaceContainers.ControlTowerProductionCycleJob,
            async (context, token) => await rig.Containers.RunScheduledProductionCycleAsync(context, token));
        rig.Now = productionJob.RunAtMs;
        host.Notifications.Clear();
        await restartedScheduler.RunDueAsync();
        Assert.Equal(12 - expectedTransfer, Assert.Single(await rig.Items.InContainerAsync(sourceSilo)).Quantity);
        Assert.Equal(2, (await rig.Items.InContainerAsync(destinationSilo)).Count);
        Assert.Empty(host.Notifications);
        var deferredProductionJob = await restartedScheduler.FindAsync(SpaceContainers.ControlTowerProductionCycleJob, $"tower:{tower}");
        Assert.NotNull(deferredProductionJob);
        Assert.Equal(rig.Now + 1, deferredProductionJob.RunAtMs);
        restartedScheduler.Register(SpaceContainers.ControlTowerFuelJob, async (context, token) =>
        {
            if (await rig.Containers.ControlTowerFuelAsync(context.Connection, context.Transaction,
                context.Payload<SpaceContainers.ControlTowerFuelDue>()!.DeployableId, context.ScheduledForMs, token))
                context.AfterCommit(_ => { rig.Events.Wake(); return Task.CompletedTask; });
        });
        rig.Now = deferredProductionJob.RunAtMs;
        await restartedScheduler.RunDueAsync();
        Assert.Equal(40, await BayAsync(rig, tower, HeliumFuelBlock));
        using (var firstScheduledCycle = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower)))
            Assert.Equal(5, firstScheduledCycle.RootElement.GetProperty("production").GetProperty("cyclesCompleted").GetInt64());

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            foreach (var item in await rig.Items.LockContainerAsync(connection, transaction, destinationSilo, CancellationToken.None))
                await rig.Items.DeleteAsync(connection, transaction, item.Id, CancellationToken.None);
            await transaction.CommitAsync();
        }
        var nextProductionJob = await restartedScheduler.FindAsync(SpaceContainers.ControlTowerProductionCycleJob, $"tower:{tower}");
        Assert.NotNull(nextProductionJob);
        Assert.Equal(rig.Now + productionPeriodMs + 1, nextProductionJob.RunAtMs);
        rig.Now = nextProductionJob.RunAtMs;
        host.Notifications.Clear();
        await restartedScheduler.RunDueAsync();
        _ = await Call("GetTowerNotificationSettings", new PyLong(tower));
        Assert.Empty(await rig.Items.InContainerAsync(sourceSilo));
        var scheduledOutput = Assert.Single(await rig.Items.InContainerAsync(destinationSilo));
        var details = Assert.IsType<PyList>(await Call("GetMoonProcessInfoForTower", new PyLong(tower)));
        var transfer = Assert.IsType<PyTuple>(Assert.Single(details.Items));
        Assert.Equal(new long[] { sourceSilo, destinationSilo, 34, scheduledOutput.Quantity, 0, scheduledOutput.Quantity },
            transfer.Items.Select(Events.Number).ToArray());
        Assert.Equal(34, scheduledOutput.TypeId);
        Assert.Equal(12 - expectedTransfer, scheduledOutput.Quantity);
        Assert.Equal(towerRecord.OwnerId, scheduledOutput.OwnerId);
        Assert.Equal(destinationSilo, scheduledOutput.LocationId);
        var scheduledRefresh = Assert.Single(host.Notifications);
        Assert.Equal("OnMoonProcessChange", scheduledRefresh.Dest.BroadcastId);
        Assert.Equal("clientID", scheduledRefresh.Dest.IdType);
        var scheduledRefreshArguments = NotificationArguments(scheduledRefresh);
        Assert.Equal(tower, Events.Number(scheduledRefreshArguments[0]));
        Assert.Empty(Assert.IsType<PyList>(scheduledRefreshArguments[1]).Items);
        using var scheduledCycleState = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower));
        var productionState = scheduledCycleState.RootElement.GetProperty("production");
        Assert.Equal(6, productionState.GetProperty("cyclesCompleted").GetInt64());
        Assert.Equal("operating", productionState.GetProperty("status").GetString());
        Assert.Equal(rig.Now, productionState.GetProperty("lastCycleAtMs").GetInt64());
        Assert.Equal(rig.Now + productionPeriodMs + 1, productionState.GetProperty("nextCycleAtMs").GetInt64());
    }

    [PgFact]
    public async Task PosMgr_onlineForStructures_reserves_resources_and_transitions_associated_modules_through_registered_dogma_host_wire()
    {
        await using var rig = await Rig.CreateAsync();
        var systemId = (int)LowSecSystem;
        int siloTypeId;
        int reactorTypeId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT key FROM sde.\"types\" WHERE (doc->>'groupID')::int = 404 AND doc->>'published' = 'true' ORDER BY key LIMIT 1", connection))
        {
            siloTypeId = int.Parse((string)(await command.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        }
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT t.key FROM sde.\"types\" t JOIN sde.\"typeDogma\" d ON d.key = t.key " +
            "CROSS JOIN LATERAL jsonb_array_elements(d.doc->'dogmaAttributes') a " +
            "WHERE (t.doc->>'groupID')::int = 438 AND t.doc->>'published' = 'true' AND a->>'attributeID' = '50' " +
            "ORDER BY (a->>'value')::double precision DESC, t.key LIMIT 1", connection))
        {
            reactorTypeId = int.Parse((string)(await command.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        }
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, siloTypeId, reactorTypeId, reactorTypeId], LowSecSystem);
        var (tower, module, firstReactor, secondReactor) = (items[0], items[1], items[2], items[3]);
        session.Set("solarsystemid", new PyInt(systemId));
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        var towerRecord = (await rig.Deployed.GetAsync(tower))!;

        Assert.Equal(module, await rig.Containers.LaunchFromShipAsync(session, module, CancellationToken.None));
        var modulePosition = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[module] = modulePosition;
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = modulePosition;
        await rig.Containers.AnchorControlTowerAsync(session, module, modulePosition, CancellationToken.None);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Deployed.SetTowerStateAsync(tower, "online");

        var dogma = new DogmaIMService(rig.Statics, rig.Ships, () => rig.Now,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null), space: rig.Space, modules: rig.Space);
        var posMgr = new PosMgrService(operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var host = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now, dogma);
        var boundResult = Assert.IsType<PyTuple>(await host.CallServiceAsync("dogmaIM", "MachoBindObject",
            new PyTuple([new PyLong(systemId), new PyInt(5)]), PyNone.Instance));
        var dogmaOid = BoundOid(boundResult.Items[0]);

        // the client's button sends the effect's number and nothing after it (menusvc.ToggleObjectOnline)
        Assert.Equal(new PyInt(1), await host.BoundCallAsync(dogmaOid, "Activate", new PyLong(module), new PyInt(901)));

        Assert.Equal("onlining", await rig.Deployed.TowerStateAsync(module));
        var onliningJob = await rig.Scheduler.FindAsync("space.starbase_module.online", $"module:{module}");
        Assert.NotNull(onliningJob);
        Assert.Equal(rig.Now + rig.Statics.Type(siloTypeId)!.Attributes[Assert.IsType<int>(rig.Statics.AttributeId("onliningDelay"))], onliningJob.RunAtMs);
        AssertControlTowerSlimState(rig, module, 2, rig.Now);

        Assert.Equal(new PyInt(1), await host.BoundCallAsync(dogmaOid, "Activate",
            new PyLong(module), new PyStr("onlineForStructures"), PyNone.Instance, new PyInt(1)));
        Assert.Equal(onliningJob.RunAtMs, (await rig.Scheduler.FindAsync(SpaceContainers.StarbaseModuleOnlineJob, $"module:{module}"))!.RunAtMs);
        rig.Now = onliningJob.RunAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(module));
        Assert.Null(await rig.Scheduler.FindAsync(SpaceContainers.StarbaseModuleOnlineJob, $"module:{module}"));
        AssertControlTowerSlimState(rig, module, 4, null);

        Assert.Equal(new PyInt(1), await host.BoundCallAsync(dogmaOid, "Deactivate", new PyLong(module), new PyInt(901)));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(module));
        AssertControlTowerSlimState(rig, module, 1, null);

        async Task AnchorAssociatedModuleAsync(long moduleId, double offset)
        {
            Assert.Equal(moduleId, await rig.Containers.LaunchFromShipAsync(session, moduleId, CancellationToken.None));
            var position = new[] { towerRecord.Position[0] + offset, towerRecord.Position[1], towerRecord.Position[2] };
            rig.Sim.PositionAnswers[moduleId] = position;
            rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = position;
            await rig.Containers.AnchorControlTowerAsync(session, moduleId, position, CancellationToken.None);
        }

        var towerType = rig.Statics.Type(ControlTower)!;
        var reactorType = rig.Statics.Type(reactorTypeId)!;
        var cpuOutputAttribute = Assert.IsType<int>(rig.Statics.AttributeId("cpuOutput"));
        var cpuUsageAttribute = Assert.IsType<int>(rig.Statics.AttributeId("cpu"));
        var cpuOutput = towerType.Attributes[cpuOutputAttribute];
        var reactorCpu = reactorType.Attributes[cpuUsageAttribute];
        Assert.True(reactorCpu > 0 && reactorCpu * 2 > cpuOutput,
            "The pinned SDE fixture must require more CPU for two selected reactor arrays than this control tower supplies.");
        await AnchorAssociatedModuleAsync(firstReactor, 20_000);
        await AnchorAssociatedModuleAsync(secondReactor, 30_000);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Deployed.SetTowerStateAsync(tower, "online");

        Assert.Equal(new PyInt(1), await host.BoundCallAsync(dogmaOid, "Activate",
            new PyLong(firstReactor), new PyStr("onlineForStructures"), PyNone.Instance, new PyInt(1)));
        var reactorJob = await rig.Scheduler.FindAsync(SpaceContainers.StarbaseModuleOnlineJob, $"module:{firstReactor}");
        Assert.NotNull(reactorJob);
        rig.Now = reactorJob.RunAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(firstReactor));

        var overCapacity = await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(dogmaOid, "Activate",
            new PyLong(secondReactor), new PyStr("onlineForStructures"), PyNone.Instance, new PyInt(1)));
        Assert.Equal("STARBASE_CPU_INSUFFICIENT", overCapacity.Error.UserErrorMessage);
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(secondReactor));
        Assert.Null(await rig.Scheduler.FindAsync(SpaceContainers.StarbaseModuleOnlineJob, $"module:{secondReactor}"));

        Assert.Equal(new PyInt(1), await host.BoundCallAsync(dogmaOid, "Deactivate",
            new PyLong(firstReactor), new PyStr("onlineForStructures")));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(firstReactor));
        Assert.Equal(new PyInt(1), await host.BoundCallAsync(dogmaOid, "Activate",
            new PyLong(secondReactor), new PyStr("onlineForStructures"), PyNone.Instance, new PyInt(1)));
        reactorJob = await rig.Scheduler.FindAsync(SpaceContainers.StarbaseModuleOnlineJob, $"module:{secondReactor}");
        Assert.NotNull(reactorJob);
        rig.Now = reactorJob.RunAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(secondReactor));

        // The hourly fuel job is authoritative for all associated modules. With an empty fuel bay it shuts the tower and
        // modules down in one PostgreSQL transaction, then publishes the committed state to their live slim items.
        await rig.Scheduler.ScheduleAsync(new Eve.Scheduler.JobSpec(SpaceContainers.ControlTowerFuelJob, rig.Now)
        {
            Key = $"tower:{tower}",
            Payload = new SpaceContainers.ControlTowerFuelDue(tower),
            OnDuplicate = Eve.Scheduler.OnDuplicate.Replace,
        });
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(firstReactor));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(secondReactor));
        AssertControlTowerSlimState(rig, tower, 1, null);
        AssertControlTowerSlimState(rig, firstReactor, 1, null);
        AssertControlTowerSlimState(rig, secondReactor, 1, null);
    }

    private static PyValue? Field(PyDict fields, string name) => fields.Entries
        .Single(entry => JsSemantics.StringValue(entry.Key) == name).Value;

    private static string BoundOid(PyValue value)
    {
        var substruct = Assert.IsType<PySubStruct>(value);
        var fields = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(substruct.Value).Decoded);
        return JsSemantics.StringValue(fields.Items[0]) ?? throw new Xunit.Sdk.XunitException("The bound inventory has no object ID.");
    }

    [PgFact]
    public async Task Ship_maintenance_array_inventory_requires_online_state_and_current_use_permissions()
    {
        await using var rig = await Rig.CreateAsync();
        const int arrayType = 12237;
        var (session, ids) = await PilotWithItemsAsync(rig, [ControlTower, arrayType], LowSecSystem);
        var (tower, array) = (ids[0], ids[1]);
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();

        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var host = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now, rig.Inventory);
        Assert.Equal(array, await rig.Containers.LaunchFromShipAsync(session, array, CancellationToken.None));
        var towerRecord = (await rig.Deployed.GetAsync(tower))!;
        var position = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        var shipId = session.GetInt("shipid")!.Value;
        rig.Sim.PositionAnswers[array] = position;
        rig.Sim.PositionAnswers[shipId] = position;
        await host.CallAsync("AnchorStructure", new PyLong(array), new PyTuple(position.Select(value => (PyValue)new PyReal(value)).ToArray()));
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Deployed.SetTowerStateAsync(tower, "online");

        var flags = Py.Dict(("anchor", new PyInt(0)), ("unanchor", new PyInt(0)),
            ("online", new PyInt(0)), ("offline", new PyInt(0)));
        var usage = Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
            [Py.List(new PyLong(array), new PyInt(1), new PyInt(1), new PyInt(1))]);
        await host.CallAsync("SetStarbasePermissions", new PyLong(tower), flags, usage);
        host.Session.Set("isCEO", PyBool.False);
        host.Session.Set("corprole", new PyLong(0));
        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            host.CallServiceAsync("invbroker", "GetInventoryFromId", new PyLong(array)));
        await rig.Deployed.SetTowerStateAsync(array, "online");

        long storedShip;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            storedShip = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(11129, session.CharacterId!.Value, array, CharacterShips.ContainerFlag, 1, Singleton: true));
            await transaction.CommitAsync();
        }
        var inventory = BoundOid(await host.CallServiceAsync("invbroker", "GetInventoryFromId", new PyLong(array)));
        var contents = Assert.IsType<PyList>(await host.BoundCallAsync(inventory, "List"));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(contents.Items));
        Assert.Equal(storedShip, Events.Number(row.Fields().Single(field => field.Key == "itemID").Value));

        rig.Sim.MeasureAnswer = 100_000;
        rig.Sim.PositionAnswers[tower] = towerRecord.Position.ToArray();
        rig.Sim.PositionAnswers[shipId] = [position[0] + 100_000, position[1], position[2]];
        await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(inventory, "List"));
        rig.Sim.MeasureAnswer = 100;

        host.Session.Set("corpid", new PyLong(TestCorporation + 1));
        await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(inventory, "List"));
        Assert.Equal(array, (await rig.Items.GetAsync(storedShip))!.LocationId);

        rig.Sim.PositionAnswers[shipId] = position;
        await using var holder = await rig.Source.OpenConnectionAsync();
        await using var holderTransaction = await holder.BeginTransactionAsync();
        Assert.NotNull(await rig.Deployed.LockAndGetAsync(holder, holderTransaction, array, CancellationToken.None));
        var launch = rig.Containers.LaunchFromContainerAsync(session, array, storedShip, CancellationToken.None);
        await Task.Delay(300);
        Assert.False(launch.IsCompleted);
        await using var probe = await rig.Source.OpenConnectionAsync();
        await using var probeTransaction = await probe.BeginTransactionAsync();
        await using (var timeout = new NpgsqlCommand("SET LOCAL lock_timeout = '300ms'", probe, probeTransaction))
            await timeout.ExecuteNonQueryAsync();
        var blocked = await Record.ExceptionAsync(() => rig.Deployed.LockAndGetAsync(probe, probeTransaction, tower, CancellationToken.None));
        Assert.NotNull(blocked);
        Assert.Contains("lock timeout", blocked.Message);
        await holderTransaction.RollbackAsync();
        await launch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LowSecSystem, (await rig.Items.GetAsync(storedShip))!.LocationId);
    }

    [PgFact]
    public async Task Corporate_hangar_array_transfers_a_division_stack_and_rechecks_access()
    {
        await using var rig = await Rig.CreateAsync();
        const int arrayType = 17621;
        const int division = ItemFlags.CorpSAG2;
        var (session, ids) = await PilotWithItemsAsync(rig, [ControlTower, arrayType], LowSecSystem);
        var (tower, array) = (ids[0], ids[1]);
        var ship = session.GetInt("shipid")!.Value;
        var pilot = session.CharacterId!.Value;
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Deployed.SetTowerStateAsync(tower, "online");

        var posMgr = new PosMgrService(
            anchorControlTower: (client, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(client, itemId, position, token)));
        await using var host = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now, rig.Inventory);
        Task<PyValue> OpenArrayAsync() =>
            host.CallServiceAsync("invbroker", "GetInventoryFromId", new PyLong(array), new PyInt(0));

        Assert.Equal(array, await rig.Containers.LaunchFromShipAsync(session, array, CancellationToken.None));
        await Assert.ThrowsAsync<MachoWrappedException>(OpenArrayAsync);
        var towerPosition = (await rig.Deployed.GetAsync(tower))!.Position;
        var position = new[] { towerPosition[0] + 10_000, towerPosition[1], towerPosition[2] };
        rig.Sim.PositionAnswers[tower] = towerPosition.ToArray();
        rig.Sim.PositionAnswers[array] = position;
        rig.Sim.PositionAnswers[ship] = position;
        await host.CallAsync("AnchorStructure", new PyLong(array), new PyTuple(position.Select(value => (PyValue)new PyReal(value)).ToArray()));
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(array));
        await Assert.ThrowsAsync<MachoWrappedException>(OpenArrayAsync);
        await rig.Deployed.SetTowerStateAsync(array, "online");
        rig.Sim.MeasureAnswer = 0;

        long cargo;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            cargo = await rig.Items.CreateAsync(connection, transaction, new NewItem(34, pilot, ship, ItemFlags.Cargo, 3));
            await transaction.CommitAsync();
        }

        var inventory = BoundOid(await OpenArrayAsync());
        var shipInventory = BoundOid(await host.CallServiceAsync("invbroker", "GetInventoryFromId", new PyLong(ship)));
        Assert.Empty(Assert.IsType<PyList>(await host.BoundCallAsync(inventory, "List")).Items);
        host.Notifications.Clear();
        Assert.Equal(cargo, Events.Number(await host.BoundCallWithKwargsAsync(inventory, "Add",
            Py.Dict(("flag", new PyInt(division))), new PyLong(cargo), new PyLong(ship))));
        Assert.Equal("OnItemChange", Assert.Single(host.Notifications).Dest.BroadcastId);
        var deposited = Assert.IsType<Item>(await rig.Items.GetAsync(cargo));
        Assert.Equal((array, TestCorporation, division, 3L),
            (deposited.LocationId, deposited.OwnerId, deposited.Flag, deposited.Quantity));

        inventory = BoundOid(await OpenArrayAsync());
        var rows = Assert.IsType<PyList>(await host.BoundCallWithKwargsAsync(inventory, "List", Py.Dict(("flag", new PyInt(division)))));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(rows.Items));
        Assert.Equal(cargo, Events.Number(row.Fields().Single(field => field.Key == "itemID").Value));

        host.Session.Set("corpid", new PyLong(TestCorporation + 1));
        await Assert.ThrowsAsync<MachoWrappedException>(OpenArrayAsync);
        await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(inventory, "List"));
        host.Session.Set("corpid", new PyLong(TestCorporation));
        host.Session.Set("isCEO", PyBool.False);
        host.Session.Set("corprole", new PyLong(0));
        await Assert.ThrowsAsync<MachoWrappedException>(OpenArrayAsync);
        host.Session.Set("corprole", new PyLong(1L << 21)); // Division two Query without Take.
        Assert.Single(Assert.IsType<PyList>(await host.BoundCallAsync(BoundOid(await OpenArrayAsync()), "List")).Items);
        await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(shipInventory, "Add", new PyLong(cargo), new PyLong(array)));
        host.Session.Set("corprole", new PyLong(1));

        rig.Sim.MeasureAnswer = 100_000;
        rig.Sim.PositionAnswers[ship] = [position[0] + 100_000, position[1], position[2]];
        var tooFar = await Assert.ThrowsAsync<MachoWrappedException>(OpenArrayAsync);
        Assert.Equal("NotCloseEnoughToOpen", tooFar.Error.UserErrorMessage);
        rig.Sim.MeasureAnswer = 0;
        rig.Sim.PositionAnswers[ship] = position;
        await rig.Deployed.SetTowerStateAsync(array, "offline");
        await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(inventory, "List"));
        await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(shipInventory, "Add", new PyLong(cargo), new PyLong(array)));
        await rig.Deployed.SetTowerStateAsync(array, "online");

        host.Notifications.Clear();
        Assert.Equal(cargo, Events.Number(await host.BoundCallAsync(shipInventory, "Add", new PyLong(cargo), new PyLong(array))));
        Assert.Equal("OnItemChange", Assert.Single(host.Notifications).Dest.BroadcastId);
        var withdrawn = Assert.IsType<Item>(await rig.Items.GetAsync(cargo));
        Assert.Equal((ship, pilot, ItemFlags.Cargo, 3L),
            (withdrawn.LocationId, withdrawn.OwnerId, withdrawn.Flag, withdrawn.Quantity));
        Assert.Empty(Assert.IsType<PyList>(await host.BoundCallAsync(BoundOid(await OpenArrayAsync()), "List")).Items);
    }

    [Theory]
    [InlineData(16690, 449, 230, 85, 12)]
    [InlineData(17167, 430, 247, 86, 1)]
    public void Starbase_control_primes_the_location_and_only_the_loaded_charge(
        int typeId, int group, int chargeTypeId, int chargeGroup, int quantity)
    {
        var type = new TypeDef(typeId, group, 23, new Dictionary<int, double> { [604] = chargeGroup, [128] = 2, [38] = 120 }, []);
        var chargeType = new TypeDef(chargeTypeId, chargeGroup, 8, new Dictionary<int, double> { [128] = 2, [161] = 1 }, []);
        var statics = new DogmaStatic([], [], [type, chargeType]);
        var battery = new Item(100, typeId, TestCorporation, LowSecSystem, CharacterShips.InSpaceFlag, 1, true, null);
        var loaded = new Item(101, chargeTypeId, TestCorporation, battery.Id, ItemFlags.HiSlot0, quantity, group == 430, null);
        var reserve = loaded with { Id = 102, Flag = CharacterShips.ContainerFlag };
        var session = new ClientSession(new Sink());

        session.SendNotification(SpaceContainers.ControlledBatteryPrime(statics, battery, [reserve, loaded], Rig.ClockMs));

        var prime = Assert.Single(Events.Of(session));
        Assert.Equal(("ProcessGodmaPrimeLocation", "clientID"), (prime.Name, prime.IdType));
        Assert.Equal(2, prime.Args.Length);
        Assert.Equal(battery.Id, Events.Number(prime.Args[0]));
        var entries = Assert.IsType<PyDict>(prime.Args[1]).Entries;
        Assert.Equal(2, entries.Count);
        Assert.Equal(battery.Id, Events.Number(entries[0].Key));
        var parent = Assert.IsType<PyDict>(Assert.IsType<PyObject>(entries[0].Value).Args);
        Assert.IsType<PyPackedRow>(Field(parent, "invItem"));
        Assert.Equal(BuiltInEffects.Online, Events.Number(Assert.Single(Assert.IsType<PyDict>(Field(parent, "activeEffects")).Entries).Key));
        var charge = Assert.IsType<PyDict>(Assert.IsType<PyObject>(entries[1].Value).Args);
        Assert.Equal(entries[1].Key, Field(charge, "itemID"));
        if (group == 430)
            Assert.Equal(loaded.Id, Events.Number(entries[1].Key));
        else
            Assert.Equal(new long[] { battery.Id, 27, chargeTypeId }, Assert.IsType<PyTuple>(entries[1].Key).Items.Select(Events.Number));
        var attributes = Assert.IsType<PyDict>(Field(charge, "attributes"));
        Assert.Equal(quantity, Events.Number(Assert.Single(attributes.Entries, pair => Events.Number(pair.Key) == 805).Value));
    }

    [Fact]
    public void Starbase_storage_matches_pinned_charge_bays()
    {
        // SDE 3720952, types and typeDogma. Missile launchers specify a group without a charge size.
        var statics = new DogmaStatic([], [], []);
        var rail = new TypeDef(16690, 449, 23, new Dictionary<int, double> { [604] = 85, [128] = 2, [38] = 120 }, []);
        var medium = new TypeDef(230, 85, 8, new Dictionary<int, double> { [128] = 2, [161] = 0.0125 }, []);
        var small = new TypeDef(222, 85, 8, new Dictionary<int, double> { [128] = 1, [161] = 0.0025 }, []);
        var artillery = new TypeDef(16631, 426, 23, new Dictionary<int, double> { [604] = 83, [128] = 2 }, []);
        var laser = new TypeDef(17167, 430, 23, new Dictionary<int, double> { [604] = 86, [128] = 2 }, []);
        var launcher = new TypeDef(16222, 417, 23, new Dictionary<int, double> { [604] = 384 }, []);
        var missile = new TypeDef(210, 384, 8, new Dictionary<int, double> { [161] = 0.015 }, []);
        foreach (var battery in new[] { rail, artillery, laser, launcher })
        {
            Assert.Equal(ItemFlags.HiSlot0, CharacterShips.PosStorageFlag(battery));
            Assert.Equal(battery == laser, CharacterShips.IsPosStorageBay(battery, 0));
        }
        Assert.True(CharacterShips.BatteryAccepts(statics, rail, medium));
        Assert.False(CharacterShips.BatteryAccepts(statics, rail, small));
        Assert.False(CharacterShips.BatteryAccepts(statics, artillery, medium));
        Assert.True(CharacterShips.BatteryAccepts(statics, artillery, medium with { TypeId = 193, GroupId = 83 }));
        Assert.True(CharacterShips.BatteryAccepts(statics, laser, new TypeDef(247, 86, 8, new Dictionary<int, double> { [128] = 2, [161] = 1 }, [])));
        Assert.True(CharacterShips.BatteryAccepts(statics, launcher, missile));
        Assert.Null(CharacterShips.PosStorageFlag(rail with { Attributes = new Dictionary<int, double>() }));
        Assert.Equal(ItemFlags.CorpSAG1, CharacterShips.PosStorageFlag(new TypeDef(16216, 413, 23, new Dictionary<int, double>(), [])));
    }

    [PgFact]
    public async Task Automatic_POS_battery_spends_each_round_once_and_reopens_empty()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, tower) = await OnlineTowerAsync(rig);
        var battery = await CreateStarbaseStorageAsync(rig, tower, 16690, 449);
        var owner = (await rig.Deployed.GetAsync(tower))!.OwnerId;
        var rounds = await CreateStorageStackAsync(rig, 230, owner, battery, ItemFlags.HiSlot0, 2);
        var system = (await rig.Deployed.GetAsync(tower))!.SolarSystemId;

        async Task<SimSentryShotAuthorization> RequestAsync(ulong requestId)
        {
            rig.Sim.Report(new SimSentryShotRequest(requestId, battery, system, tower));
            await rig.Space.QuiesceAsync();
            return Assert.Single(rig.Sim.Heard.OfType<SimSentryShotAuthorization>(),
                reply => reply.RequestId == requestId);
        }

        Assert.Equal(230, (await RequestAsync(1)).ChargeTypeId);
        Assert.Equal(1L, (await rig.Items.GetAsync(rounds))!.Quantity);
        Assert.Equal(230, (await RequestAsync(1)).ChargeTypeId);
        Assert.Equal(1L, (await rig.Items.GetAsync(rounds))!.Quantity);
        Assert.Equal(230, (await RequestAsync(2)).ChargeTypeId);
        Assert.Equal(0, (await RequestAsync(3)).ChargeTypeId);
        Assert.Null(await rig.Items.GetAsync(rounds));

        rig.Containers.Dispose();
        await using var restartedScheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        using var restarted = new SpaceContainers(rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space,
            () => rig.Now, deployed: rig.Deployed, scheduler: restartedScheduler, source: rig.Source);
        await restarted.RestoreDeployedAsync(system);
        Assert.Equal(0, (await RequestAsync(4)).ChargeTypeId);
        Assert.Empty(await rig.Items.InContainerAsync(battery));
    }

    [PgFact]
    public async Task Starbase_battery_loads_compatible_charges_and_reads_them_after_reopening()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var battery = await CreateStarbaseStorageAsync(rig, tower, 16690, 449);
        var ship = session.GetInt("shipid")!.Value;
        var pilot = session.CharacterId!.Value;
        var compatible = await CreateStorageStackAsync(rig, 230, pilot, ship, ItemFlags.Cargo, 8);
        var wrongGroup = await CreateStorageStackAsync(rig, 193, pilot, ship, ItemFlags.Cargo, 1);
        var wrongSize = await CreateStorageStackAsync(rig, 222, pilot, ship, ItemFlags.Cargo, 1);
        var flag = Py.Dict(("flag", new PyInt(ItemFlags.HiSlot0)));
        var inventory = await OpenStarbaseInventoryAsync(rig, session, battery);

        foreach (var wrong in new[] { wrongGroup, wrongSize })
        {
            await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(session, "Add", inventory,
                [new PyLong(wrong), new PyLong(ship)], flag).AsTask());
            Assert.Equal(ship, (await rig.Items.GetAsync(wrong))!.LocationId);
        }

        Assert.Equal(compatible, Events.Number(await rig.InventoryCallAsync(session, "Add", inventory,
            [new PyLong(compatible), new PyLong(ship)], flag)));
        var sentry = rig.Sim.Heard.OfType<SimSentryBattery>().Last(frame => frame.BatteryId == battery);
        Assert.Equal(432d, sentry.Damage);
        await rig.Statics.EnsureTypesAsync([230, 16690], CancellationToken.None);
        var ammoType = rig.Statics.Type(230)!;
        var multiplier = rig.Statics.Type(16690)!.Attributes.GetValueOrDefault(64, 1);
        Assert.Equal(new[] { 114, 118, 117, 116 }.Select(attribute => multiplier * ammoType.Attributes.GetValueOrDefault(attribute)),
            Assert.IsAssignableFrom<IReadOnlyList<double>>(sentry.DamageComponents));
        var overflow = await CreateStorageStackAsync(rig, 230, pilot, ship, ItemFlags.Cargo, 9593);
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(session, "Add", inventory,
            [new PyLong(overflow), new PyLong(ship)], flag).AsTask());
        Assert.Equal(ship, (await rig.Items.GetAsync(overflow))!.LocationId);

        inventory = await OpenStarbaseInventoryAsync(rig, session, battery);
        var rows = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", inventory, [], flag));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(rows.Items));
        Assert.Equal(compatible, Events.Number(row.Fields().Single(field => field.Key == "itemID").Value));
        var reload = await CreateStorageStackAsync(rig, 230, pilot, ship, ItemFlags.Cargo, 4);
        Assert.IsType<PyBool>(await rig.InventoryCallAsync(session, "MultiAdd", inventory,
            [new PyList([new PyLong(reload)]), new PyLong(ship)], flag));
        Assert.Equal(12L, (await rig.Items.InContainerAsync(battery)).Sum(item => item.Quantity));

        var shipInventory = await OpenStarbaseInventoryAsync(rig, session, ship);
        await rig.InventoryCallAsync(session, "MultiAdd", shipInventory,
            [new PyList([new PyLong(compatible), new PyLong(reload)]), new PyLong(battery)]);
        Assert.Empty(await rig.Items.InContainerAsync(battery));
        Assert.Equal(0d, rig.Sim.Heard.OfType<SimSentryBattery>().Last(frame => frame.BatteryId == battery).Damage);
        await rig.Deployed.SetTowerStateAsync(battery, "offline");
        await OpenStarbaseInventoryAsync(rig, session, battery);
        session.Set("corpid", new PyLong(TestCorporation + 1));
        await Assert.ThrowsAsync<MachoWrappedException>(() => OpenStarbaseInventoryAsync(rig, session, battery));
        session.Set("corpid", new PyLong(TestCorporation));

        session.Set("isCEO", PyBool.False);
        session.Set("corprole", new PyLong(0));
        await Assert.ThrowsAsync<MachoWrappedException>(() => OpenStarbaseInventoryAsync(rig, session, battery));
    }

    [PgFact]
    public async Task Starbase_laser_uses_only_the_active_crystal_and_lists_reserves_separately()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var battery = await CreateStarbaseStorageAsync(rig, tower, 17167, 430);
        var ship = session.GetInt("shipid")!.Value;
        var pilot = session.CharacterId!.Value;
        var reserve = await CreateStorageStackAsync(rig, 247, pilot, ship, ItemFlags.Cargo, 3);
        var active = await CreateStorageStackAsync(rig, 254, pilot, ship, ItemFlags.Cargo, 1);
        var inventory = await OpenStarbaseInventoryAsync(rig, session, battery);
        var storage = Py.Dict(("flag", new PyInt(0)));
        var slot = Py.Dict(("flag", new PyInt(ItemFlags.HiSlot0)));
        Assert.Equal(reserve, Events.Number(await rig.InventoryCallAsync(session, "Add", inventory,
            [new PyLong(reserve), new PyLong(ship)], storage)));
        Assert.Equal(0d, rig.Sim.Heard.OfType<SimSentryBattery>().Last(frame => frame.BatteryId == battery).Damage);
        Assert.Equal(active, Events.Number(await rig.InventoryCallAsync(session, "Add", inventory,
            [new PyLong(active), new PyLong(ship)], slot)));
        Assert.True(rig.Sim.Heard.OfType<SimSentryBattery>().Last(frame => frame.BatteryId == battery).Damage > 0);
        var rows = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", inventory, [], storage));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(rows.Items));
        Assert.Equal(reserve, Events.Number(row.Fields().Single(field => field.Key == "itemID").Value));
    }

    [PgFact]
    public async Task Starbase_assembly_array_deposits_and_withdraws_from_a_corporate_division()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var array = await CreateStarbaseStorageAsync(rig, tower, 24658, 397);
        var ship = session.GetInt("shipid")!.Value;
        var pilot = session.CharacterId!.Value;
        const int division = ItemFlags.CorpSAG2;
        var cargo = await CreateStorageStackAsync(rig, 34, pilot, ship, ItemFlags.Cargo, 3);
        var inventory = await OpenStarbaseInventoryAsync(rig, session, array);
        var shipInventory = await OpenStarbaseInventoryAsync(rig, session, ship);
        var flag = Py.Dict(("flag", new PyInt(division)));

        Assert.Equal(cargo, Events.Number(await rig.InventoryCallAsync(session, "Add", inventory,
            [new PyLong(cargo), new PyLong(ship)], flag)));
        var deposited = Assert.IsType<Item>(await rig.Items.GetAsync(cargo));
        Assert.Equal((array, TestCorporation, division), (deposited.LocationId, deposited.OwnerId, deposited.Flag));

        await rig.Deployed.SetTowerStateAsync(array, "offline");
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(session, "List", inventory, [], flag).AsTask());
        await rig.Deployed.SetTowerStateAsync(array, "online");
        rig.Sim.MeasureAnswer = 100_000;
        rig.Sim.PositionAnswers[tower] = [0, 0, 0];
        rig.Sim.PositionAnswers[ship] = [100_000, 0, 0];
        var far = await Assert.ThrowsAsync<MachoWrappedException>(() => OpenStarbaseInventoryAsync(rig, session, array));
        Assert.Equal("NotCloseEnoughToOpen", far.Error.UserErrorMessage);
        rig.Sim.MeasureAnswer = 0;
        session.Set("isCEO", PyBool.False);
        session.Set("corprole", new PyLong(1L << 21));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(session, "Add", shipInventory,
            [new PyLong(cargo), new PyLong(array)]).AsTask());
        session.Set("corprole", new PyLong((1L << 21) | (1L << 14)));

        Assert.Equal(cargo, Events.Number(await rig.InventoryCallAsync(session, "Add", shipInventory,
            [new PyLong(cargo), new PyLong(array)])));
        var withdrawn = Assert.IsType<Item>(await rig.Items.GetAsync(cargo));
        Assert.Equal((ship, pilot, ItemFlags.Cargo), (withdrawn.LocationId, withdrawn.OwnerId, withdrawn.Flag));
    }

    [PgFact]
    public async Task Starbase_personal_hangar_lists_and_transfers_only_the_current_pilots_items()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var (other, _) = await PilotWithItemsAsync(rig, [], LowSecSystem, account: 2, name: nameof(ItemFlags.Hangar), sessionId: 2);
        var array = await CreateStarbaseStorageAsync(rig, tower, 33149, 1212);
        var ship = session.GetInt("shipid")!.Value;
        var pilot = session.CharacterId!.Value;
        session.Set("isCEO", PyBool.False);
        session.Set("corprole", new PyLong(0));
        var own = await CreateStorageStackAsync(rig, 34, pilot, ship, ItemFlags.Cargo, 2);
        // The other pilot fills a full 50,000 m³ allocation without using any of this pilot's space.
        var foreign = await CreateStorageStackAsync(rig, 34, other.CharacterId!.Value, array, ItemFlags.Hangar, 5_000_000);

        var inventory = await OpenStarbaseInventoryAsync(rig, session, array);
        var shipInventory = await OpenStarbaseInventoryAsync(rig, session, ship);
        var flag = Py.Dict(("flag", new PyInt(ItemFlags.Hangar)));
        Assert.Equal(own, Events.Number(await rig.InventoryCallAsync(session, "Add", inventory,
            [new PyLong(own), new PyLong(ship)], flag)));
        Assert.Equal(pilot, (await rig.Items.GetAsync(own))!.OwnerId);
        var rows = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", inventory, [], flag));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(rows.Items));
        Assert.Equal(own, Events.Number(row.Fields().Single(field => field.Key == "itemID").Value));

        var otherInventory = await OpenStarbaseInventoryAsync(rig, other, array);
        var otherRows = Assert.IsType<PyList>(await rig.InventoryCallAsync(other, "List", otherInventory, []));
        var otherRow = Assert.IsType<PyPackedRow>(Assert.Single(otherRows.Items));
        Assert.Equal(foreign, Events.Number(otherRow.Fields().Single(field => field.Key == "itemID").Value));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(session, "Add", shipInventory,
            [new PyLong(foreign), new PyLong(array)]).AsTask());
        Assert.Equal(array, (await rig.Items.GetAsync(foreign))!.LocationId);
        Assert.Equal(own, Events.Number(await rig.InventoryCallAsync(session, "Add", shipInventory,
            [new PyLong(own), new PyLong(array)])));
        Assert.Equal(ship, (await rig.Items.GetAsync(own))!.LocationId);
    }

    private static async Task<string> OpenStarbaseInventoryAsync(Rig rig, ClientSession session, long id) =>
        Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [new PyLong(id), new PyInt(0)]));

    private static async Task<long> CreateStarbaseStorageAsync(Rig rig, long towerId, int typeId, int groupId)
    {
        var tower = (await rig.Deployed.GetAsync(towerId))!;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await rig.Items.CreateAsync(connection, transaction, new NewItem(typeId, tower.OwnerId,
            tower.SolarSystemId, CharacterShips.InSpaceFlag, 1, true));
        await rig.Deployed.SaveAsync(connection, transaction, tower with
        {
            DeployableId = id, Kind = SpaceContainers.StarbaseModuleKind, TypeId = typeId,
            GroupId = groupId, Name = "", ControlTowerId = towerId,
        });
        await rig.Deployed.SetTowerStateAsync(connection, transaction, id, "online");
        await transaction.CommitAsync();
        rig.Sim.MeasureAnswer = 0;
        return id;
    }

    private static async Task<long> CreateStorageStackAsync(Rig rig, int typeId, long owner, long location, int flag, long quantity)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await rig.Items.CreateAsync(connection, transaction, new NewItem(typeId, owner, location, flag, quantity));
        await transaction.CommitAsync();
        return id;
    }

    [PgFact]
    public async Task PosMgr_saved_usage_permissions_control_POS_inventory_over_registered_host_wire()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Containers.CharacterSessions = rig.CharacterSessions;
        int siloTypeId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await using var typeCommand = new NpgsqlCommand(
                "SELECT key FROM sde.\"types\" WHERE (doc->>'groupID')::int = 404 AND doc->>'published' = 'true' ORDER BY key LIMIT 1", connection);
            siloTypeId = int.Parse((string)(await typeCommand.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        }
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, siloTypeId], LowSecSystem);
        var (tower, silo) = (items[0], items[1]);
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        var towerRecord = (await rig.Deployed.GetAsync(tower))!;

        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var host = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now, rig.Inventory);
        async Task<PyValue> PosCall(string method, params PyValue[] args) => await host.CallAsync(method, args);

        Assert.Equal(silo, await rig.Containers.LaunchFromShipAsync(session, silo, CancellationToken.None));
        var modulePosition = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[silo] = modulePosition;
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = modulePosition;
        await PosCall("AnchorStructure", new PyLong(silo), new PyTuple(modulePosition.Select(value => (PyValue)new PyReal(value)).ToArray()));
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Deployed.SetTowerStateAsync(tower, "online");
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(silo));

        await PosCall("ChangeStructureProvisionType", new PyLong(tower), new PyLong(silo), new PyInt(34));

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(34, TestCorporation, silo, 0, 3));
            var cargo = new Eve.Inventory.NewItem(34, session.CharacterId!.Value, session.GetInt("shipid")!.Value,
                CharacterShips.CargoFlag, 2);
            await rig.Items.CreateAsync(connection, transaction, cargo);
            var wrongProvisionCargo = new Eve.Inventory.NewItem(35, session.CharacterId!.Value, session.GetInt("shipid")!.Value,
                CharacterShips.CargoFlag, 1);
            await rig.Items.CreateAsync(connection, transaction, wrongProvisionCargo);
            await transaction.CommitAsync();
        }

        var deployFlags = Py.Dict(("anchor", new PyInt(0)), ("unanchor", new PyInt(0)),
            ("online", new PyInt(0)), ("offline", new PyInt(0)));
        var usageFlags = Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
            [Py.List(new PyLong(silo), new PyInt(1), new PyInt(0), new PyInt(0))]);
        await PosCall("SetStarbasePermissions", new PyLong(tower), deployFlags, usageFlags);

        host.Session.Set("isCEO", PyBool.False);
        host.Session.Set("corprole", new PyLong(0));
        await rig.Deployed.SetTowerStateAsync(silo, "online");
        var onlineSiloError = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            host.CallServiceAsync("invbroker", "GetInventoryFromId", new PyLong(silo)));
        Assert.Equal("STARBASE_PRODUCTION_MUST_BE_OFFLINE", onlineSiloError.Error.UserErrorMessage);
        await rig.Deployed.SetTowerStateAsync(silo, "offline");
        var siloInventory = BoundOid(await host.CallServiceAsync("invbroker", "GetInventoryFromId", new PyLong(silo)));
        var shipInventory = BoundOid(await host.CallServiceAsync("invbroker", "GetInventoryFromId", new PyLong(session.GetInt("shipid")!.Value)));
        var siloContents = Assert.IsType<PyObject>(await host.BoundCallAsync(siloInventory, "GetContainerContents"));
        var siloLines = Assert.IsType<PyList>(Field(Assert.IsType<PyDict>(siloContents.Args), "lines"));
        Assert.Single(siloLines.Items);

        var cargoItem = Assert.Single(await rig.Items.InContainerAsync(session.GetInt("shipid")!.Value), item => item.TypeId == 34);
        host.Notifications.Clear();
        Assert.Equal(cargoItem.Id, Events.Number(await host.BoundCallAsync(siloInventory, "Add",
            new PyLong(cargoItem.Id), new PyLong(session.GetInt("shipid")!.Value))));
        var deposited = (await rig.Items.GetAsync(cargoItem.Id))!;
        Assert.Equal(silo, deposited.LocationId);
        Assert.Equal(session.CharacterId, deposited.OwnerId);
        Assert.Equal("OnItemChange", Assert.Single(host.Notifications).Dest.BroadcastId);

        var wrongProvisionStack = Assert.Single(await rig.Items.InContainerAsync(session.GetInt("shipid")!.Value), item => item.TypeId == 35);
        host.Notifications.Clear();
        var invalidDeposit = await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(siloInventory, "Add",
            new PyLong(wrongProvisionStack.Id), new PyLong(session.GetInt("shipid")!.Value)));
        Assert.Equal("STARBASE_PRODUCTION_PROVISION_INVALID", invalidDeposit.Error.UserErrorMessage);
        Assert.Equal(session.GetInt("shipid"), (await rig.Items.GetAsync(wrongProvisionStack.Id))!.LocationId);
        Assert.Empty(host.Notifications);

        var storedCargo = Assert.Single(await rig.Items.InContainerAsync(silo), item => item.Id == cargoItem.Id);
        host.Notifications.Clear();
        var prohibitedTake = await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(shipInventory, "Add",
            new PyLong(storedCargo.Id), new PyLong(silo)));
        Assert.Equal("STARBASE_PRODUCTION_ACCESS_DENIED", prohibitedTake.Error.UserErrorMessage);
        var prohibitedMultiTake = await Assert.ThrowsAsync<MachoWrappedException>(() => host.BoundCallAsync(shipInventory, "MultiAdd",
            new PyList([new PyLong(storedCargo.Id)]), new PyLong(silo)));
        Assert.Equal("STARBASE_PRODUCTION_ACCESS_DENIED", prohibitedMultiTake.Error.UserErrorMessage);
        Assert.Equal(2, (await rig.Items.GetAsync(cargoItem.Id))!.Quantity);
        Assert.Empty(host.Notifications);

        host.Session.Set("isCEO", PyBool.True);
        var caretakerTakeFlags = Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
            [Py.List(new PyLong(silo), new PyInt(1), new PyInt(3), new PyInt(0))]);
        await PosCall("SetStarbasePermissions", new PyLong(tower), deployFlags, caretakerTakeFlags);
        host.Session.Set("isCEO", PyBool.False);
        host.Session.Set("corprole", new PyLong(288_230_376_151_711_744L));
        Assert.Equal(cargoItem.Id, Events.Number(await host.BoundCallAsync(shipInventory, "Add",
            new PyLong(storedCargo.Id), new PyLong(silo))));
        var taken = (await rig.Items.GetAsync(cargoItem.Id))!;
        Assert.Equal(session.GetInt("shipid"), taken.LocationId);
        Assert.Equal(session.CharacterId, taken.OwnerId);
        Assert.Equal(2, taken.Quantity);
        Assert.Equal(new[] { "OnItemsChanged", "OnClientEvent_MoveFromCargoToHangar" },
            host.Notifications.Select(notification => notification.Dest.BroadcastId).ToArray());
    }

    private static IReadOnlyList<PyValue> NotificationArguments(MachoPacket packet)
    {
        var envelope = Assert.IsType<PyTuple>(packet.Payload).Items[0];
        var buffer = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(envelope).Items[1]);
        var decoded = Assert.IsType<PyTuple>(MarshalCodec.DecodeExact(buffer.Value));
        var eventCall = Assert.IsType<PyTuple>(decoded.Items[1]);
        return Assert.IsType<PyTuple>(eventCall.Items[1]).Items;
    }

    private static async Task<string> ReadConfigurationAsync(Rig rig, long tower)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        return (await rig.Deployed.TowerConfigurationAsync(connection, null, tower))!;
    }

    /// <summary>Every text inside a wrapped error's payload, joined (the refusal's words).</summary>
    private static string Texts(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyWString text => text.Value,
        PyBytes text => System.Text.Encoding.UTF8.GetString(text.Value.Span),
        PyTuple tuple => string.Join("|", tuple.Items.Select(Texts)),
        PyList list => string.Join("|", list.Items.Select(Texts)),
        PyDict dict => string.Join("|", dict.Entries.SelectMany(entry => new[] { Texts(entry.Key), Texts(entry.Value) })),
        PyObjectEx ex => string.Join("|", new[] { Texts(ex.Header) }.Concat(ex.List.Select(Texts)).Concat(ex.Dict.SelectMany(entry => new[] { Texts(entry.Key), Texts(entry.Value) }))),
        PyObject obj => Texts(obj.Args),
        _ => "",
    };

    [PgFact]
    public async Task Ship_scoop_moves_a_tower_and_module_only_after_their_unanchor_jobs_finish()
    {
        const int smallRailgunBattery = 16690;
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, smallRailgunBattery], LowSecSystem);
        var characterId = session.CharacterId!.Value;
        var shipId = session.GetInt("shipid")!.Value;
        await rig.Characters.SetCorporationAsync(characterId, TestCorporation);
        var (tower, module) = (items[0], items[1]);
        var ship = await rig.BindShipInSpaceAsync(session);
        rig.Sim.MeasureAnswer = 0;

        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();

        await rig.Containers.LaunchFromShipAsync(session, module, CancellationToken.None);
        var position = (await rig.Deployed.GetAsync(tower))!.Position.ToArray();
        position[0] += 10_000;
        rig.Sim.PositionAnswers[shipId] = position;
        rig.Sim.PositionAnswers[module] = position;
        await rig.Containers.AnchorControlTowerAsync(session, module, position, CancellationToken.None);
        rig.Now = (await rig.Deployed.GetAsync(module))!.ActivateAtMs;
        await rig.Scheduler.RunDueAsync();

        foreach (var id in new[] { module, tower })
        {
            rig.Sim.PositionAnswers[shipId] = (await rig.Deployed.GetAsync(id))!.Position;
            await rig.Containers.UnanchorControlTowerAsync(session, id);
            await Assert.ThrowsAsync<MachoWrappedException>(() => rig.ShipCallAsync(session, "Scoop", ship, new PyLong(id)));
            var job = await rig.Scheduler.FindAsync(SpaceContainers.ControlTowerUnanchorJob, $"{(id == tower ? "tower" : "module")}:{id}");
            Assert.NotNull(job);
            rig.Now = job.RunAtMs;
            await rig.Scheduler.RunDueAsync();

            Assert.Equal(SpaceContainers.TowerUnanchored, await rig.Deployed.TowerStateAsync(id));
            Assert.DoesNotContain(rig.Sim.Heard.OfType<SimRemoveDeployed>(), message => message.DeployableId == id);
            Assert.False(rig.Sim.Heard.OfType<SimPlaceControlTower>().Last(ball => ball.DeployableId == id).Active);
            await rig.ShipCallAsync(session, "Scoop", ship, new PyLong(id));
            var item = Assert.IsType<Item>(await rig.Items.GetAsync(id));
            Assert.Equal((characterId, shipId, CharacterShips.CargoFlag), (item.OwnerId, item.LocationId, item.Flag));
            Assert.Null(await rig.Deployed.GetAsync(id));
            Assert.Single(rig.Sim.Heard.OfType<SimRemoveDeployed>(), message => message.DeployableId == id);
            await Assert.ThrowsAsync<MachoWrappedException>(() => rig.ShipCallAsync(session, "Scoop", ship, new PyLong(id)));
        }
    }

    [PgFact]
    public async Task A_dropped_control_tower_stays_unanchored_until_the_pilot_requests_anchor()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        var tower = items[0];
        var launchedAt = rig.Now;

        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));

        var ball = Assert.Single(rig.Sim.Heard.OfType<SimPlaceControlTower>());
        Assert.False(ball.Active, "a control tower is dropped unanchored");
        Assert.Equal(new[] { 2_500.0, 0.0, 0.0 }, ball.Position.ToArray());
        Assert.Equal(3_394.0, ball.Radius);
        var record = (await rig.Deployed.GetAsync(tower))!;
        Assert.Equal("control_tower", record.Kind);
        Assert.Equal(long.MaxValue, record.ActivateAtMs);
        Assert.Equal(long.MaxValue, record.ExpiresAtMs);
        Assert.Equal("unanchored", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 0, null);

        rig.Sim.Heard.Clear();
        rig.Now += AnchoringMs + 100_000;
        await rig.Scheduler.RunDueAsync();
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimSetDisruptorActive anchored && anchored.DeployableId == tower && anchored.Active);

        // no time takes it out: a sweep a hundred days later leaves it in space
        rig.Sim.Heard.Clear();
        rig.Now = launchedAt + 100L * 24 * 60 * 60 * 1000;
        await rig.Containers.SweepAsync();
        Assert.NotNull(await rig.Items.GetAsync(tower));
        Assert.Empty(rig.Sim.Heard.OfType<SimRemoveDeployed>());
    }

    [PgFact]
    public async Task A_control_tower_refuses_a_mobile_observatory_within_100_km_until_its_corporation_removes_it()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, Observatory], LowSecSystem);
        var (tower, observatory) = (items[0], items[1]);
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Containers.LaunchFromShipAsync(session, observatory, CancellationToken.None));
        Assert.Contains("control tower", Texts(refused.Error.Payload));
        Assert.Equal(CharacterShips.CargoFlag, (await rig.Items.GetAsync(observatory))!.Flag);

        // the requested anchor completes after the SDE delay; it stays offline until explicitly onlined. Another corporation may not unanchor it.
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        var launching = session.GetInt("corpid") ?? 0;
        session.Set("corpid", new PyInt(launching + 1));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Containers.UnanchorControlTowerAsync(session, tower));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        session.Set("corpid", new PyInt(launching));
        rig.Sim.Heard.Clear();
        // the client's menu asks with the dogma effect 1023 (menusvc.UnanchorStructure)
        rig.Space.ControlTowerUnanchor = rig.Containers.UnanchorControlTowerAsync;
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, tower, "1023", 0, 1, CancellationToken.None));
        Assert.Equal("unanchoring", await rig.Deployed.TowerStateAsync(tower));

        // the unanchoring runs for the SDE's hour (attribute 676): the tower is still in space until then
        await rig.Scheduler.RunDueAsync();
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimRemoveDeployed);
        rig.Now += HourMs;
        await rig.Scheduler.RunDueAsync();
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimRemoveDeployed>(), message => message.DeployableId == tower);
        Assert.Equal(SpaceContainers.TowerUnanchored, await rig.Deployed.TowerStateAsync(tower));
        Assert.Equal(CharacterShips.InSpaceFlag, (await rig.Items.GetAsync(tower))!.Flag);
        Assert.Contains(rig.Sim.Heard.OfType<SimPlaceControlTower>(), ball => ball.DeployableId == tower && !ball.Active);

        // A fully unanchored tower no longer prevents an observatory deployment.
        Assert.Equal(observatory, await rig.Containers.LaunchFromShipAsync(session, observatory, CancellationToken.None));
    }

    [PgFact]
    public async Task A_control_tower_in_space_comes_back_after_a_restart_unanchored_or_anchored_as_its_record_says()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        await rig.Containers.LaunchFromShipAsync(session, items[0], CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, items[0]);
        rig.Sim.Heard.Clear();

        rig.Now += 1_000;
        await rig.Containers.RestoreDeployedAsync(system);
        Assert.True(Assert.Single(rig.Sim.Heard.OfType<SimPlaceControlTower>()).Active);
        AssertControlTowerSlimState(rig, items[0], 1, rig.Now - 1_000);

        rig.Sim.Heard.Clear();
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Containers.RestoreDeployedAsync(system);
        Assert.True(Assert.Single(rig.Sim.Heard.OfType<SimPlaceControlTower>()).Active);
        AssertControlTowerSlimState(rig, items[0], 1, null);

        var tower = items[0];
        var corporationId = session.GetInt("corpid")!.Value;
        await FuelAsync(rig, tower, HeliumFuelBlock, 40, corporationId);
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, tower, "onlineForStructures", 0, 1, CancellationToken.None));
        var onlineStartedAtMs = rig.Now;
        Assert.Equal(onlineStartedAtMs, await rig.Deployed.TowerStateStartedAtMsAsync(tower));

        await using var restartedScheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        using var restartedContainers = new SpaceContainers(rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space,
            () => rig.Now, deployed: rig.Deployed, scheduler: restartedScheduler, source: rig.Source);
        restartedScheduler.Register(SpaceContainers.ControlTowerOnlineJob, async (context, token) =>
        {
            var due = context.Payload<SpaceContainers.ControlTowerOnlineDue>()!;
            if (await restartedContainers.CompleteControlTowerOnlineAsync(context.Connection, context.Transaction, due.DeployableId, due.StartedAtMs, token))
                context.AfterCommit(async afterCommitToken =>
                {
                    await restartedContainers.SynchronizeControlTowerSlimStateAsync(due.DeployableId, afterCommitToken);
                    rig.Events.Wake();
                });
        });
        restartedScheduler.Register(SpaceContainers.ControlTowerFuelJob, async (context, token) =>
        {
            if (await restartedContainers.ControlTowerFuelAsync(context.Connection, context.Transaction,
                context.Payload<SpaceContainers.ControlTowerFuelDue>()!.DeployableId, context.ScheduledForMs, token))
            {
                var towerId = context.Payload<SpaceContainers.ControlTowerFuelDue>()!.DeployableId;
                context.AfterCommit(async afterCommitToken =>
                {
                    await restartedContainers.SynchronizeControlTowerSlimStateAsync(towerId, afterCommitToken);
                    rig.Events.Wake();
                });
            }
        });

        rig.Sim.Heard.Clear();
        rig.Now += 1_000;
        await restartedContainers.RestoreDeployedAsync(system);
        Assert.True(Assert.Single(rig.Sim.Heard.OfType<SimPlaceControlTower>()).Active);
        AssertControlTowerSlimState(rig, tower, 2, onlineStartedAtMs);
        Assert.Equal("onlining", await rig.Deployed.TowerStateAsync(tower));

        rig.Now += OnliningMs - 1_000;
        await restartedScheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 4, null);
        Assert.Equal(0, await BayAsync(rig, tower, HeliumFuelBlock));
    }

    [PgFact]
    public async Task Tower_eligibility_events_follow_deadline_and_transactional_removal()
    {
        await using var rig = await Rig.CreateAsync();
        var bus = new Eve.Events.EventBus(rig.Source, rig.Scheduler,
            new Eve.Events.EventBusOptions { MaxAttempts = 3 }, rig.EventsSchema, _ => { });
        var seen = new List<long>();
        bus.Subscribe("test.tower.eligibility", [SpaceContainers.ControlTowerEligibilityChangedTopic], (context, _) =>
        {
            var payload = context.Event.Payload<SpaceContainers.ControlTowerEligibilityChanged>()!;
            context.AfterCommit(_ => { seen.Add(payload.CorporationId); return Task.CompletedTask; });
            return Task.CompletedTask;
        });
        await bus.PumpAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        var tower = items[0];
        const long corporation = 98_000_001;
        session.Set("corpid", new PyLong(corporation));
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Containers.PublishControlTowerAnchoredAsync(connection, transaction, bus, tower);
            await transaction.CommitAsync();
        }
        await bus.PumpAsync();
        Assert.Empty(seen);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Containers.PublishControlTowerAnchoredAsync(connection, transaction, bus, tower);
            await transaction.CommitAsync();
        }
        await bus.PumpAsync();
        Assert.Equal(corporation, Assert.Single(seen));
        await rig.Containers.UnanchorControlTowerAsync(session, tower);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.DeleteAsync(connection, transaction, tower);
            await transaction.CommitAsync();
        }
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Containers.CompleteControlTowerUnanchorAsync(tower, connection, transaction, bus);
            await transaction.RollbackAsync();
        }
        await bus.PumpAsync();
        Assert.NotNull(await rig.Deployed.GetAsync(tower));
        Assert.Single(seen);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Containers.CompleteControlTowerUnanchorAsync(tower, connection, transaction, bus);
            await transaction.CommitAsync();
        }
        await bus.PumpAsync();
        Assert.Null(await rig.Deployed.GetAsync(tower));
        Assert.Equal(new[] { corporation, corporation }, seen);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Containers.CompleteControlTowerUnanchorAsync(tower, connection, transaction, bus);
            await transaction.CommitAsync();
        }
        await bus.PumpAsync();
        Assert.Equal(2, seen.Count);
    }

    [PgFact]
    public async Task Late_online_completion_charges_every_started_fuel_period_without_shifting_the_deadline()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        var tower = items[0];
        await FuelAsync(rig, tower, HeliumFuelBlock, 160, session.GetInt("corpid") ?? 0);
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Space.ActivateAsync(session, tower, "onlineForStructures", 0, 1, CancellationToken.None);

        rig.Now += OnliningMs + 3 * HourMs - 1;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(40, await BayAsync(rig, tower, HeliumFuelBlock));
        rig.Now++;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(0, await BayAsync(rig, tower, HeliumFuelBlock));
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(tower));
    }

    [PgFact]
    public async Task A_control_tower_burns_one_period_of_its_race_fuel_and_goes_offline_when_the_bay_cannot_pay()
    {
        await using var rig = await Rig.CreateAsync();
        _ = await rig.Events.PumpAsync(); // establish the subscriber's StartAt.Now cursor before publishing the fuel delta
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        var tower = items[0];
        var owner = session.GetInt("corpid") ?? 0;

        // the Amarr Control Tower is large: 40 Helium Fuel Blocks an hour (SDE attribute 1031 = 3). The bay holds 39 of its race's block and 40 of Nitrogen,
        // the Caldari block, which does not fuel an Amarr tower
        await FuelAsync(rig, tower, HeliumFuelBlock, 39, owner);
        await FuelAsync(rig, tower, NitrogenFuelBlock, 40, owner);
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);

        // Anchoring completes offline and does not debit fuel. An explicit online request refuses the 39-block bay.
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 1, null);
        Assert.Equal(39, await BayAsync(rig, tower, HeliumFuelBlock));
        Assert.Equal(40, await BayAsync(rig, tower, NitrogenFuelBlock));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.ActivateAsync(session, tower, "onlineForStructures", 0, 1, CancellationToken.None));

        // One explicit Online request starts the SDE onlining delay. Startup fuel is paid only when the transition completes.
        await FuelAsync(rig, tower, HeliumFuelBlock, 2, owner);
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, tower, "onlineForStructures", 0, 1, CancellationToken.None));
        Assert.Equal("onlining", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 2, rig.Now);
        Assert.Equal(41, await BayAsync(rig, tower, HeliumFuelBlock));
        Assert.Equal(ModuleResult.Done, await rig.Space.DeactivateAsync(session, tower, "onlineForStructures", CancellationToken.None));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 1, null);
        rig.Now += OnliningMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        Assert.Equal(41, await BayAsync(rig, tower, HeliumFuelBlock));
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, tower, "onlineForStructures", 0, 1, CancellationToken.None));
        Assert.Equal("onlining", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 2, rig.Now);
        _ = Events.Of(session);
        rig.Now += OnliningMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 4, null);
        Assert.Equal(1, await BayAsync(rig, tower, HeliumFuelBlock));
        Assert.Equal(40, await BayAsync(rig, tower, NitrogenFuelBlock));
        var pumped = await rig.Events.PumpAsync();
        Assert.Equal(1, pumped.Delivered);
        var fuelChanges = Events.Of(session);
        Assert.Equal(2, fuelChanges.Count(change => change.Name == "OnItemChange"));
        var changedQuantities = new List<long>();
        Assert.All(fuelChanges, change =>
        {
            Assert.Equal("OnItemChange", change.Name);
            var row = Assert.IsType<PyPackedRow>(change.Args[0]);
            changedQuantities.Add(Events.Number(row.Fields().Single(field => field.Key == "quantity").Value));
            var previous = Assert.IsType<PyDict>(change.Args[1]);
            Assert.Contains(previous.Entries, field => field.Key.Equals(new PyInt(9)) && Events.Number(field.Value) > 0);
        });
        Assert.Equal(new long[] { 0, 1 }, changedQuantities.OrderBy(quantity => quantity));

        // an online tower cannot be unanchored
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Containers.UnanchorControlTowerAsync(session, tower));
        Assert.Contains("offline", Texts(refused.Error.Payload));
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(tower));

        // the next hourly period finds the bay empty: offline again, and the unanchoring may be asked
        rig.Now += HourMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 1, null);
        await rig.Containers.UnanchorControlTowerAsync(session, tower);
        Assert.Equal("unanchoring", await rig.Deployed.TowerStateAsync(tower));
        AssertControlTowerSlimState(rig, tower, 0, rig.Now);

        // an unanchoring tower burns no more fuel: its next period job does nothing
        await FuelAsync(rig, tower, HeliumFuelBlock, 40, owner);
        rig.Now += HourMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(41, await BayAsync(rig, tower, HeliumFuelBlock));
    }
    /// <summary>A battery and the two pilots around it, over the real registered PosMgr and dogma services: the holder's bound dogma location is <see cref="Oid"/>.</summary>
    private sealed record BatteryObo(PosMgrHostWire Holder, PosMgrHostWire Other, ClientSession Session, ClientSession OtherSession, long Battery, long Target, string Oid, long Tower) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Holder.DisposeAsync();
            await Other.DisposeAsync();
        }
    }

    /// <summary>
    /// An online battery beside its tower and a pilot that holds its grant (when asked): the pilot binds the dogma location of its system, the place a
    /// battery's lock is asked of. The second pilot's ship is the target.
    /// </summary>
    private async Task<BatteryObo> OnlineBatteryAsync(Rig rig, bool grant = true)
    {
        rig.Containers.CharacterSessions = rig.CharacterSessions;
        var batteryTypeId = await PlayerControlledBatteryTypeAsync(rig);
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, batteryTypeId], LowSecSystem);
        var (tower, battery) = (items[0], items[1]);
        session.Set("solarsystemid", new PyInt(LowSecSystem));
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        var towerRecord = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        var (other, _) = await PilotWithItemsAsync(rig, [], LowSecSystem, account: 2, name: "Second Tester", sessionId: 2);

        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        var dogma = new DogmaIMService(rig.Statics, rig.Ships, () => rig.Now,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null), space: rig.Space, modules: rig.Space);
        var holder = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now, dogma);
        var otherHost = await PosMgrHostWire.StartAsync(posMgr, other, () => rig.Now, dogma);

        Assert.Equal(battery, await rig.Containers.LaunchFromShipAsync(session, battery, CancellationToken.None));
        var position = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[battery] = position;
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = position;
        await holder.CallAsync("AnchorStructure", new PyLong(battery), new PyTuple(position.Select(value => (PyValue)new PyReal(value)).ToArray()));
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        // a battery is online only under an online tower: the sentry places it offline otherwise
        await rig.Deployed.SetTowerStateAsync(tower, "online");
        await rig.Deployed.SetTowerStateAsync(battery, "online");
        if (grant)
        {
            Assert.IsType<PyNone>(await holder.CallAsync("AssumeStructureControl", new PyLong(battery)));
        }
        var bound = Assert.IsType<PyTuple>(await holder.CallServiceAsync("dogmaIM", "MachoBindObject",
            new PyTuple([new PyLong(LowSecSystem), new PyInt(5)]), PyNone.Instance));
        return new BatteryObo(holder, otherHost, session, other, battery, other.GetInt("shipid")!.Value, BoundOid(bound.Items[0]), tower);
    }

    [PgFact]
    public async Task Battery_obo_is_refused_without_the_grant_and_its_lock_is_placed_with_the_batterys_numbers_once_granted()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        Assert.Equal("DeniedShipChanged", denied.Error.UserErrorMessage);
        Assert.Empty(rig.Sim.Heard.OfType<SimBatteryTarget>());

        Assert.IsType<PyNone>(await fixture.Holder.CallAsync("AssumeStructureControl", new PyLong(fixture.Battery)));
        rig.Sim.BatteryTargetAnswers.Enqueue(new SimBatteryTargets(0, fixture.Battery, "", true, []));
        var going = Assert.IsType<PyTuple>(await fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        Assert.Equal(new PyInt(1), going.Items[0]);
        Assert.Equal(new PyList([]), going.Items[1]);

        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last();
        Assert.Equal((fixture.Battery, true, (ulong)fixture.Session.SessionId), (placed.BatteryId, placed.Online, placed.HolderSession));
        Assert.Equal((LowSecSystem, 500_000.0, 1, 250.0), (placed.SolarSystemId, placed.MaxTargetRange, placed.MaxLockedTargets, placed.ScanResolution));
        var order = Assert.Single(rig.Sim.Heard.OfType<SimBatteryTarget>());
        Assert.Equal((fixture.Battery, (byte)1, fixture.Target), (order.BatteryId, order.Order, order.Target));
    }

    [PgFact]
    public async Task Battery_obo_refuses_an_offline_battery_and_places_it_offline_so_the_scene_drops_its_locks()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        await rig.Deployed.SetTowerStateAsync(fixture.Battery, "offline");
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        Assert.False(rig.Sim.Heard.OfType<SimPlaceBattery>().Last().Online);
        Assert.Empty(rig.Sim.Heard.OfType<SimBatteryTarget>());
    }

    [PgFact]
    public async Task Battery_obo_is_placed_offline_in_the_simulation_when_its_tower_runs_out_of_fuel_outside_an_order()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimPlaceBattery>(), placed => !placed.Online);

        // the tower is online and its hourly fuel job finds an empty fuel bay: the tower and its battery go offline in one transaction, and the
        // committed state is then placed in the simulation offline, with no holder, so the simulation releases the battery's locks and tells its holder
        await rig.Deployed.SetTowerStateAsync(fixture.Tower, "online");
        await rig.Scheduler.ScheduleAsync(new Eve.Scheduler.JobSpec(SpaceContainers.ControlTowerFuelJob, rig.Now)
        {
            Key = $"tower:{fixture.Tower}",
            Payload = new SpaceContainers.ControlTowerFuelDue(fixture.Tower),
            OnDuplicate = Eve.Scheduler.OnDuplicate.Replace,
        });
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(fixture.Battery));
        var offline = Assert.Single(rig.Sim.Heard.OfType<SimPlaceBattery>(), placed => !placed.Online);
        Assert.Equal((fixture.Battery, 0UL, LowSecSystem), (offline.BatteryId, offline.HolderSession, offline.SolarSystemId));
    }

    [PgFact]
    public async Task Battery_obo_refuses_an_invalid_target_and_passes_the_scenes_refusal_of_a_missing_one()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var none = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyInt(0)));
        Assert.Equal("TargetingAttemptCancelled", none.Error.UserErrorMessage);
        Assert.Empty(rig.Sim.Heard.OfType<SimBatteryTarget>());

        rig.Sim.BatteryTargetAnswers.Enqueue(new SimBatteryTargets(0, fixture.Battery, "TARGET_NOT_FOUND", false, []));
        var missing = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyLong(999_999_999)));
        Assert.Equal("TargetingAttemptCancelled", missing.Error.UserErrorMessage);
        Assert.Single(rig.Sim.Heard.OfType<SimBatteryTarget>());
    }

    [PgFact]
    public async Task Battery_obo_lock_and_remove_follow_the_scenes_answers()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        rig.Sim.BatteryTargetAnswers.Enqueue(new SimBatteryTargets(0, fixture.Battery, "", false, [fixture.Target]));
        var locked = Assert.IsType<PyTuple>(await fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        Assert.Equal(new PyInt(0), locked.Items[0]);
        Assert.Equal(new[] { fixture.Target }, Assert.IsType<PyList>(locked.Items[1]).Items.Select(item => item switch
        {
            PyInt number => (long)number.Value,
            PyLong number => number.Value,
            _ => -1,
        }));

        rig.Sim.BatteryTargetAnswers.Enqueue(new SimBatteryTargets(0, fixture.Battery, "", false, []));
        Assert.IsType<PyNone>(await fixture.Holder.BoundCallAsync(fixture.Oid, "RemoveTargetOBO",
            new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        Assert.Equal(new byte[] { 1, 2 }, rig.Sim.Heard.OfType<SimBatteryTarget>().Select(order => order.Order).ToArray());
    }

    [PgFact]
    public async Task Battery_obo_notifications_reach_only_the_holder()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var add = MarshalCodec.Encode(Py.Tuple(new PyStr("add"), new PyLong(fixture.Battery), new PyLong(fixture.Target), PyNone.Instance));
        rig.Sim.Say(new SimNotify((ulong)fixture.Session.SessionId, "OnTargetOBO", "charid", add));

        // the notification reaches the holder's session and nobody else's (the rig's sessions keep what they are sent: Events.Of)
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        var told = Events.Of(fixture.Session).Where(item => item.Name == "OnTargetOBO").ToArray();
        var added = Assert.Single(told);
        Assert.Equal("add", Texts(added.Args[0]));
        Assert.Equal(new PyLong(fixture.Battery), added.Args[1]);
        Assert.Equal(new PyLong(fixture.Target), added.Args[2]);
        Assert.DoesNotContain(Events.Of(fixture.OtherSession), item => item.Name == "OnTargetOBO");
    }

    [PgFact]
    public async Task Battery_control_is_released_when_its_tower_runs_out_of_fuel_so_the_old_holder_cannot_order_it_back_online()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        await rig.Deployed.SetTowerStateAsync(fixture.Tower, "online");
        await rig.Scheduler.ScheduleAsync(new Eve.Scheduler.JobSpec(SpaceContainers.ControlTowerFuelJob, rig.Now)
        {
            Key = $"tower:{fixture.Tower}",
            Payload = new SpaceContainers.ControlTowerFuelDue(fixture.Tower),
            OnDuplicate = Eve.Scheduler.OnDuplicate.Replace,
        });
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(fixture.Battery));

        // the tower and its battery come back online, but nobody assumed the battery again: the offline transition released the old grant
        await rig.Deployed.SetTowerStateAsync(fixture.Tower, "online");
        await rig.Deployed.SetTowerStateAsync(fixture.Battery, "online");
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        Assert.Equal("DeniedShipChanged", refused.Error.UserErrorMessage);
        Assert.Empty(rig.Sim.Heard.OfType<SimBatteryTarget>());
    }

    [PgFact]
    public async Task Battery_control_relinquished_or_left_by_its_pilot_tells_the_scene_it_has_no_holder()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        rig.Sim.BatteryTargetAnswers.Enqueue(new SimBatteryTargets(0, fixture.Battery, "", true, []));
        await fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO", new PyLong(fixture.Battery), new PyLong(fixture.Target));

        // the pilot relinquishes: the scene must stop naming it as the holder, or its pending lock keeps being told to a pilot that gave control up
        Assert.IsType<PyNone>(await fixture.Holder.CallAsync("RelinquishStructureControl", new PyLong(fixture.Battery)));
        var relinquished = rig.Sim.Heard.OfType<SimPlaceBattery>().Last();
        Assert.Equal((fixture.Battery, 0UL, true), (relinquished.BatteryId, relinquished.HolderSession, relinquished.Online));

        // the pilot assumes it again and then leaves the cluster: the scene is told no holder once more
        Assert.IsType<PyNone>(await fixture.Holder.CallAsync("AssumeStructureControl", new PyLong(fixture.Battery)));
        var before = rig.Sim.Heard.OfType<SimPlaceBattery>().Count();
        await rig.Containers.ReleaseBatteryControlAsync(fixture.Session.CharacterId!.Value, CancellationToken.None);
        var left = rig.Sim.Heard.OfType<SimPlaceBattery>().ToArray();
        Assert.True(left.Length > before, "the scene was not told that the pilot left the battery");
        Assert.Equal((fixture.Battery, 0UL, true), (left[^1].BatteryId, left[^1].HolderSession, left[^1].Online));
    }

    [PgFact]
    public async Task Battery_order_is_refused_once_its_holder_is_in_another_system_than_its_battery()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        const long OtherSystem = 30000013;
        fixture.Holder.Session.Set("solarsystemid", new PyInt(OtherSystem));
        fixture.Holder.Session.Set("solarsystemid2", new PyInt(OtherSystem));
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        Assert.Equal("DeniedShipChanged", refused.Error.UserErrorMessage);
        Assert.Empty(rig.Sim.Heard.OfType<SimBatteryTarget>());
    }

    [PgFact]
    public async Task Battery_order_is_refused_once_its_holder_has_left_the_owning_corporation()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        fixture.Holder.Session.Set("corpid", new PyInt(987654));
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO",
            new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        Assert.Equal("DeniedShipChanged", refused.Error.UserErrorMessage);
        Assert.Empty(rig.Sim.Heard.OfType<SimBatteryTarget>());
    }

    /// <summary>
    /// A battery's fire (protocol 104) through the registered dogma location: the holder of the grant starts and stops it, a refused effect is refused, and a
    /// pilot without the grant is refused, with nothing sent to the simulation.
    /// </summary>
    [PgFact]
    public async Task Battery_fire_is_held_by_the_grant_holder_and_refused_for_other_pilots()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var typeId = await PlayerControlledBatteryTypeAsync(rig);
        var effect = await rig.Statics.OffensiveEffectNameAsync(typeId);
        Assert.False(string.IsNullOrEmpty(effect));
        var bound = Assert.IsType<PyTuple>(await fixture.Other.CallServiceAsync("dogmaIM", "MachoBindObject",
            new PyTuple([new PyLong(LowSecSystem), new PyInt(5)]), PyNone.Instance));
        var otherOid = BoundOid(bound.Items[0]);

        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Other.BoundCallAsync(otherOid, "Activate",
            new PyLong(fixture.Battery), new PyStr(effect!), new PyLong(fixture.Target), new PyInt(1)));
        Assert.Equal("CustomNotify", denied.Error.UserErrorMessage);
        Assert.Empty(rig.Sim.Heard.OfType<SimBatteryFire>());

        Assert.Equal(new PyInt(1), await fixture.Holder.BoundCallAsync(fixture.Oid, "Activate",
            new PyLong(fixture.Battery), new PyStr(effect!), new PyLong(fixture.Target), new PyInt(1)));
        var started = Assert.Single(rig.Sim.Heard.OfType<SimBatteryFire>());
        Assert.Equal((fixture.Battery, true, fixture.Target), (started.BatteryId, started.On, started.Target));

        var wrongEffect = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "Activate",
            new PyLong(fixture.Battery), new PyStr("notAnEffect"), new PyLong(fixture.Target), new PyInt(1)));
        Assert.Equal("CustomNotify", wrongEffect.Error.UserErrorMessage);
        Assert.Single(rig.Sim.Heard.OfType<SimBatteryFire>());

        Assert.Equal(new PyInt(1), await fixture.Holder.BoundCallAsync(fixture.Oid, "Deactivate",
            new PyLong(fixture.Battery), new PyStr(effect!)));
        var stopped = rig.Sim.Heard.OfType<SimBatteryFire>().ToArray();
        Assert.Equal(2, stopped.Length);
        Assert.Equal((fixture.Battery, false, 0L), (stopped[1].BatteryId, stopped[1].On, stopped[1].Target));
    }

    /// <summary>A battery fire the simulation refuses reaches the holder as the client's error; an offline battery is refused before the simulation fires.</summary>
    [PgFact]
    public async Task Battery_fire_refusals_from_the_simulation_and_offline_batteries_reach_the_holder_as_errors()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var typeId = await PlayerControlledBatteryTypeAsync(rig);
        var effect = (await rig.Statics.OffensiveEffectNameAsync(typeId))!;

        rig.Sim.BatteryFireAnswers.Enqueue(new SimBatteryFired(0, fixture.Battery, "TARGET_NOT_LOCKED", false, 0));
        var notLocked = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "Activate",
            new PyLong(fixture.Battery), new PyStr(effect), new PyLong(fixture.Target), new PyInt(1)));
        Assert.Equal("CustomNotify", notLocked.Error.UserErrorMessage);

        await rig.Deployed.SetTowerStateAsync(fixture.Battery, "offline");
        var offline = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.BoundCallAsync(fixture.Oid, "Activate",
            new PyLong(fixture.Battery), new PyStr(effect), new PyLong(fixture.Target), new PyInt(1)));
        Assert.Equal("CustomNotify", offline.Error.UserErrorMessage);
        Assert.Single(rig.Sim.Heard.OfType<SimBatteryFire>());
        Assert.Contains(rig.Sim.Heard.OfType<SimPlaceBattery>(), placed => !placed.Online);
    }

    /// <summary>
    /// A stop of a battery's fire (protocol 104) is always accepted: the holder's stop of an offline battery reaches the simulation, and so does the stop of an
    /// unheld battery by a pilot without the grant. Another pilot's stop of a battery that is held stays refused, with nothing sent to the simulation.
    /// </summary>
    [PgFact]
    public async Task Battery_fire_stop_is_accepted_for_an_offline_or_unheld_battery_and_refused_for_another_pilots_held_one()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var typeId = await PlayerControlledBatteryTypeAsync(rig);
        var effect = (await rig.Statics.OffensiveEffectNameAsync(typeId))!;
        Assert.Equal(new PyInt(1), await fixture.Holder.BoundCallAsync(fixture.Oid, "Activate",
            new PyLong(fixture.Battery), new PyStr(effect), new PyLong(fixture.Target), new PyInt(1)));
        Assert.Single(rig.Sim.Heard.OfType<SimBatteryFire>());

        // offline: the holder's stop is accepted and is sent to the simulation
        await rig.Deployed.SetTowerStateAsync(fixture.Battery, "offline");
        Assert.Equal(new PyInt(1), await fixture.Holder.BoundCallAsync(fixture.Oid, "Deactivate",
            new PyLong(fixture.Battery), new PyStr(effect)));
        var offlineStop = rig.Sim.Heard.OfType<SimBatteryFire>().ToArray();
        Assert.Equal(2, offlineStop.Length);
        Assert.Equal((fixture.Battery, false, 0L), (offlineStop[1].BatteryId, offlineStop[1].On, offlineStop[1].Target));

        // unheld: the grant is let go, and the stop is accepted from the pilot that held it
        await rig.Containers.ReleaseBatteryControlAsync(fixture.Session.CharacterId!.Value, CancellationToken.None);
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        Assert.Equal(new PyInt(1), await fixture.Holder.BoundCallAsync(fixture.Oid, "Deactivate",
            new PyLong(fixture.Battery), new PyStr(effect)));
        var unheldStop = rig.Sim.Heard.OfType<SimBatteryFire>().ToArray();
        Assert.Equal(3, unheldStop.Length);
        Assert.Equal((fixture.Battery, false, 0L), (unheldStop[2].BatteryId, unheldStop[2].On, unheldStop[2].Target));

        // held by the pilot again, online again: another pilot's stop is refused and nothing is sent
        await rig.Deployed.SetTowerStateAsync(fixture.Battery, "online");
        Assert.IsType<PyNone>(await fixture.Holder.CallAsync("AssumeStructureControl", new PyLong(fixture.Battery)));
        var bound = Assert.IsType<PyTuple>(await fixture.Other.CallServiceAsync("dogmaIM", "MachoBindObject",
            new PyTuple([new PyLong(LowSecSystem), new PyInt(5)]), PyNone.Instance));
        var otherOid = BoundOid(bound.Items[0]);
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Other.BoundCallAsync(otherOid, "Deactivate",
            new PyLong(fixture.Battery), new PyStr(effect)));
        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        Assert.Equal(3, rig.Sim.Heard.OfType<SimBatteryFire>().Count());
    }

    /// <summary>The Amarr Control Tower's shield radius (SDE attribute 680, shieldRadius): the radius of its force field, not of the tower's ball.</summary>
    private const double TowerShieldRadius = 30_000d;
    /// <summary>The SDE's Force Field type (group 411), which every POS control tower's field is an item of.</summary>
    [PgFact]
    public async Task Sentry_policy_batteries_and_pilot_facts_follow_the_tower_and_its_saved_settings_into_the_simulation()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        var owner = fixture.Session.GetInt("corpid") ?? 0;
        var pilot = fixture.OtherSession;
        // the anchored tower is fuelled and brought online, as OnlineTowerAsync does
        await FuelAsync(rig, fixture.Tower, HeliumFuelBlock, 39, owner);
        await FuelAsync(rig, fixture.Tower, NitrogenFuelBlock, 40, owner);
        await FuelAsync(rig, fixture.Tower, HeliumFuelBlock, 2, owner);
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(fixture.Session, fixture.Tower, "onlineForStructures", 0, 1, CancellationToken.None));
        rig.Now += OnliningMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(fixture.Tower));

        // the online tower's policy is sent with no thresholds set: nothing is named until the owner saves its settings
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(fixture.Tower);
        var unset = rig.Sim.Heard.OfType<SimSentryPolicy>().Last();
        Assert.Equal((fixture.Tower, true, (int)LowSecSystem, false, false, owner), (unset.TowerId, unset.Online, unset.SolarSystemId, unset.War, unset.HighSecurity, unset.OwnerCorporationId));
        Assert.Null(unset.Standing);
        Assert.Null(unset.SecurityStatus);

        // the battery no pilot holds is placed with no holder, online, and bound to its tower
        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last();
        Assert.Equal((fixture.Battery, true, 0UL), (placed.BatteryId, placed.Online, placed.HolderSession));
        var bound = rig.Sim.Heard.OfType<SimSentryBattery>().Last();
        Assert.Equal((fixture.Battery, (int)LowSecSystem, fixture.Tower), (bound.BatteryId, bound.SolarSystemId, bound.TowerId));

        // the owner saves its settings over the registered wire: the simulation is told the saved thresholds, the war flag and the owner
        Assert.IsType<PyNone>(await fixture.Holder.CallAsync("SetTowerSentrySettings", new PyLong(fixture.Tower), new PyReal(5.5), new PyReal(-2.5),
            PyBool.False, PyBool.True, PyBool.False));
        var saved = rig.Sim.Heard.OfType<SimSentryPolicy>().Last();
        Assert.Equal(5.5, saved.Standing);
        Assert.Equal(-2.5, saved.SecurityStatus);
        Assert.True(saved.War);
        Assert.True(saved.Online);

        // the pilot the policy names: its facts go to the simulation, and the tower's old facts are forgotten first
        rig.Containers.SentryPilotFactsOf = (request, _) => Task.FromResult<SpaceContainers.SentryPilotFacts?>(
            request.CharacterId == pilot.CharacterId ? new SpaceContainers.SentryPilotFacts(98_000_002, 0, -4.9, -2.0, false) : null);
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(fixture.Tower);
        var fact = Assert.Single(rig.Sim.Heard.OfType<SimSentryPilot>(), message => message.ShipId != 0);
        Assert.Equal((fixture.Tower, fixture.Target, 98_000_002L, (double?)(-4.9), -2.0, false), (fact.TowerId, fact.ShipId, fact.CorporationId, fact.SecurityStatus, fact.Standing, fact.AtWar));
        Assert.Equal(fixture.Tower, rig.Sim.Heard.OfType<SimSentryPilot>().Last(message => message.ShipId == 0).TowerId);

        // the tower goes offline by request: its policy is sent offline, so the simulation lets its sentries go
        await rig.Space.DeactivateAsync(fixture.Session, fixture.Tower, "onlineForStructures", CancellationToken.None);
        var offline = rig.Sim.Heard.OfType<SimSentryPolicy>().Last();
        Assert.Equal((fixture.Tower, false), (offline.TowerId, offline.Online));
    }

    [PgFact]
    public async Task A_battery_a_pilot_still_controls_is_no_sentrys_when_its_tower_comes_back_online()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        var owner = fixture.Session.GetInt("corpid") ?? 0;
        await FuelAsync(rig, fixture.Tower, HeliumFuelBlock, 39, owner);
        await FuelAsync(rig, fixture.Tower, NitrogenFuelBlock, 40, owner);
        await FuelAsync(rig, fixture.Tower, HeliumFuelBlock, 2, owner);
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(fixture.Session, fixture.Tower, "onlineForStructures", 0, 1, CancellationToken.None));
        rig.Now += OnliningMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(fixture.Tower);
        Assert.Equal((fixture.Battery, fixture.Tower), (rig.Sim.Heard.OfType<SimSentryBattery>().Last().BatteryId, rig.Sim.Heard.OfType<SimSentryBattery>().Last().TowerId));

        // a pilot takes the battery's control, then the tower goes offline: the simulation is told the battery is offline with no holder
        Assert.IsType<PyNone>(await fixture.Holder.CallAsync("AssumeStructureControl", new PyLong(fixture.Battery)));
        await rig.Space.DeactivateAsync(fixture.Session, fixture.Tower, "onlineForStructures", CancellationToken.None);
        var offline = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(placed => placed.BatteryId == fixture.Battery);
        Assert.Equal((false, 0UL), (offline.Online, offline.HolderSession));

        // the tower comes back online (its fuel and charter were used by the first onlining); the pilot's grant still stands, so the battery is not
        // the sentry's and the simulation must not be told to drive it
        await FuelAsync(rig, fixture.Tower, HeliumFuelBlock, 39, owner);
        await FuelAsync(rig, fixture.Tower, NitrogenFuelBlock, 40, owner);
        await FuelAsync(rig, fixture.Tower, HeliumFuelBlock, 2, owner);
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(fixture.Session, fixture.Tower, "onlineForStructures", 0, 1, CancellationToken.None));
        rig.Now += OnliningMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(fixture.Tower));
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(fixture.Tower);
        var rebound = rig.Sim.Heard.OfType<SimSentryBattery>().Last(bound => bound.BatteryId == fixture.Battery);
        Assert.Equal(0L, rebound.TowerId);
    }

    /// <summary>A sentry pass that has read no grant, and is placing the battery with no holder, is not overtaken by a pilot taking control: the pilot's grant
    /// waits for the battery gate, and once the grant stands the sentry is unbound instead of driving the pilot's battery.</summary>
    [PgFact]
    public async Task A_pilot_taking_control_during_a_sentry_placement_leaves_the_battery_with_no_sentry()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        var owner = fixture.Session.GetInt("corpid") ?? 0;
        await FuelAsync(rig, fixture.Tower, HeliumFuelBlock, 39, owner);
        await FuelAsync(rig, fixture.Tower, NitrogenFuelBlock, 40, owner);
        await FuelAsync(rig, fixture.Tower, HeliumFuelBlock, 2, owner);
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(fixture.Session, fixture.Tower, "onlineForStructures", 0, 1, CancellationToken.None));
        rig.Now += OnliningMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(fixture.Tower));

        // the sentry pass places the battery with no holder; while that placement is in the scene, the holder asks for the battery's control
        Task? assume = null;
        rig.Sim.PlaceBatteryHook = request =>
        {
            if (request.HolderSession == 0 && assume is null)
                assume = fixture.Holder.CallAsync("AssumeStructureControl", new PyLong(fixture.Battery));
            return Task.CompletedTask;
        };
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(fixture.Tower);
        Assert.NotNull(assume);
        await assume.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Sim.PlaceBatteryHook = null;

        // the grant stands, and the simulation is not told that the tower's sentry drives the pilot's battery
        Assert.Equal(fixture.Session.CharacterId, await HeldByAsync(rig, fixture.Battery));
        var last = rig.Sim.Heard.OfType<SimSentryBattery>().Last(bound => bound.BatteryId == fixture.Battery);
        Assert.Equal(0L, last.TowerId);
    }

    /// <summary>A battery order that waited for the battery gate reads its holder once it has the gate: a grant released while the order waited is not
    /// placed in the scene with its old holder.</summary>
    [PgFact]
    public async Task A_battery_order_that_waited_for_the_gate_is_not_placed_with_a_holder_relinquished_while_it_waited()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        var holder = (ulong)fixture.Session.SessionId;
        static async Task Refused(Task task)
        {
            try
            {
                await task;
            }
            catch (MachoWrappedException)
            {
            }
        }

        Task? secondOrder = null;
        Task? relinquish = null;
        int? released = null;
        rig.Sim.PlaceBatteryHook = async request =>
        {
            if (request.HolderSession != holder || secondOrder is not null)
                return;
            // a second order from the same holder starts while this one holds the battery gate; unfixed, it reads its holder before it waits for the gate
            secondOrder = Refused(rig.Space.BatteryOrderAsync(fixture.Session, fixture.Battery, Eve.Services.TargetingOrder.Lock, fixture.Target, CancellationToken.None));
            await Task.Delay(300);
            relinquish = rig.Containers.ReleaseBatteryControlAsync(fixture.Session.CharacterId!.Value, CancellationToken.None);
            // the grant is gone before this placement returns: the relinquish waits for the gate this order holds
            for (var waited = 0; await HeldByAsync(rig, fixture.Battery) is not null; waited++)
                Assert.True(waited < 1000, "the relinquish never released the grant");
            released = rig.Sim.Heard.Count;
        };

        await Refused(fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO", new PyLong(fixture.Battery), new PyLong(fixture.Target)));
        rig.Sim.PlaceBatteryHook = null;
        Assert.NotNull(secondOrder);
        Assert.NotNull(relinquish);
        await relinquish.WaitAsync(TimeSpan.FromSeconds(10));
        await secondOrder.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(released);
        Assert.DoesNotContain(rig.Sim.Heard.Skip(released.Value).OfType<SimPlaceBattery>(), placed => placed.HolderSession == holder);
    }

    /// <summary>Completing a control tower's unanchor takes its modules offline: their battery grants are released, and the simulation is told each battery is
    /// offline with no holder.</summary>
    [PgFact]
    public async Task Completing_a_tower_unanchor_releases_its_batteries_grants_and_tells_the_simulation_they_are_offline()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        Assert.Equal(fixture.Session.CharacterId, await HeldByAsync(rig, fixture.Battery));
        await rig.Deployed.SetTowerStateAsync(fixture.Tower, "unanchoring");

        await rig.Containers.CompleteControlTowerUnanchorAsync(fixture.Tower, CancellationToken.None);

        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(battery => battery.BatteryId == fixture.Battery);
        Assert.Equal((false, 0UL), (placed.Online, placed.HolderSession));
    }

    /// <summary>A battery taken offline on its own loses its control grant, and the simulation is told it is offline with no holder.</summary>
    [PgFact]
    public async Task Taking_a_battery_offline_alone_clears_its_grant_and_tells_the_simulation()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        Assert.Equal(fixture.Session.CharacterId, await HeldByAsync(rig, fixture.Battery));

        await rig.Space.DeactivateAsync(fixture.Session, fixture.Battery, "onlineForStructures", CancellationToken.None);

        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var placed = rig.Sim.Heard.OfType<SimPlaceBattery>().Last(battery => battery.BatteryId == fixture.Battery);
        Assert.Equal((false, 0UL), (placed.Online, placed.HolderSession));
    }

    /// <summary>A force field placement decided while the tower was online does not reach the scene after a later reconcile has removed the field: the
    /// reconciles of one tower run one at a time, so the removal is sent after the placement it follows.</summary>
    [PgFact]
    public async Task A_force_field_placement_decided_while_the_tower_was_online_does_not_overtake_the_removal_decided_after_it()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, tower) = await OnlineTowerAsync(rig);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceForceField>());
        rig.Sim.Heard.Clear();

        // the online tower's reconcile decides to place its field, and the placement is held before it reaches the scene
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sim.ForceFieldPlacementHold = release.Task;
        rig.Sim.ForceFieldPlacementArrived = arrived;
        var placing = rig.Containers.SynchronizeControlTowerSlimStateAsync(tower);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // the tower goes offline after that placement was decided; a later reconcile decides to remove the field it has placed
        await rig.Deployed.SetTowerStateAsync(tower, "offline");
        var removing = rig.Containers.SynchronizeControlTowerSlimStateAsync(tower);
        await Task.Delay(300);
        release.SetResult();
        await placing.WaitAsync(TimeSpan.FromSeconds(10));
        await removing.WaitAsync(TimeSpan.FromSeconds(10));

        // the scene hears the placement first and the removal last, so the field is not left in space
        var fieldMessages = rig.Sim.Heard.Where(message => message is SimPlaceForceField or SimRemoveForceField).ToArray();
        Assert.Equal(2, fieldMessages.Length);
        Assert.IsType<SimPlaceForceField>(fieldMessages[0]);
        Assert.IsType<SimRemoveForceField>(fieldMessages[1]);
    }

    /// <summary>A pilot who may not configure a tower is refused before its password is checked or hashed: an over-long password gets the same refusal as a
    /// short one, not the invalid-settings error.</summary>
    [PgFact]
    public async Task An_unauthorized_pilot_is_refused_a_tower_password_before_the_password_is_checked()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        var refusedShort = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Other.CallAsync("SetTowerPassword",
            new PyLong(fixture.Tower), new PyStr("short")));
        var refusedLong = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Other.CallAsync("SetTowerPassword",
            new PyLong(fixture.Tower), new PyStr(new string('x', 51))));
        Assert.Equal(refusedShort.Error.Payload, refusedLong.Error.Payload);
    }

    [PgFact]
    public async Task Sentry_settings_and_policy_follow_the_tower_owners_current_alliance()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        var tower = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(fixture.Tower));
        Assert.Equal(0, tower.AllianceId);
        const long allianceId = 99_000_777;
        var currentAlliance = allianceId;
        rig.Containers.AllianceOfCorporationAsync = (corporationId, _) =>
            Task.FromResult(corporationId == tower.CorporationId ? currentAlliance : 0L);
        var requests = new List<SpaceContainers.SentryFactsRequest>();
        rig.Containers.SentryPilotFactsOf = (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult<SpaceContainers.SentryPilotFacts?>(null);
        };

        Assert.IsType<PyNone>(await fixture.Holder.CallAsync("SetTowerSentrySettings", new PyLong(fixture.Tower),
            new PyReal(5.5), PyNone.Instance, PyBool.False, PyBool.True, PyBool.True));
        var allianceSettings = await ReadSettingsAsync();
        Assert.Equal(allianceId, Events.Number(allianceSettings[4]));
        Assert.Equal(allianceId, rig.Sim.Heard.OfType<SimSentryPolicy>().Last().OwnerAllianceId);
        Assert.NotEmpty(requests);
        Assert.All(requests, request => Assert.Equal(allianceId, request.OwnerAllianceId));

        currentAlliance = 0;
        rig.Sim.Heard.Clear();
        requests.Clear();
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.CallAsync(
            "SetTowerSentrySettings", new PyLong(fixture.Tower), new PyReal(1.0), PyNone.Instance,
            PyBool.False, PyBool.False, PyBool.True));
        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        Assert.Contains("Your corporation must belong to an alliance to use alliance access or standings.", Texts(refused.Error.Payload));
        Assert.Empty(rig.Sim.Heard.OfType<SimSentryPolicy>());

        var corporationSettings = await ReadSettingsAsync();
        Assert.Equal(new PyReal(5.5), corporationSettings[0]);
        Assert.Equal(tower.OwnerId, Events.Number(corporationSettings[4]));
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(fixture.Tower);
        Assert.Equal(0, rig.Sim.Heard.OfType<SimSentryPolicy>().Last().OwnerAllianceId);
        Assert.NotEmpty(requests);
        Assert.All(requests, request => Assert.Equal(0, request.OwnerAllianceId));

        async Task<IReadOnlyList<PyValue>> ReadSettingsAsync()
        {
            var reply = Assert.IsType<PyObjectEx>(await fixture.Holder.CallAsync("GetTowerSentrySettings", new PyLong(fixture.Tower)));
            var fields = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(reply.Header).Items[1]);
            return Assert.IsType<PyList>(fields.Items[1]).Items;
        }
    }

    /// <summary>A sentry threshold that is not a number is refused as invalid settings, the same refusal as an out-of-range threshold.</summary>
    [PgFact]
    public async Task A_sentry_threshold_that_is_not_a_number_is_refused_as_invalid_settings_like_an_out_of_range_one()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        var outOfRange = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.CallAsync("SetTowerSentrySettings",
            new PyLong(fixture.Tower), new PyReal(11.0), new PyReal(-2.5), PyBool.False, PyBool.False, PyBool.False));
        var notANumber = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.CallAsync("SetTowerSentrySettings",
            new PyLong(fixture.Tower), new PyStr("standing"), new PyReal(-2.5), PyBool.False, PyBool.False, PyBool.False));
        Assert.Equal(outOfRange.Error.Payload, notANumber.Error.Payload);
    }

    /// <summary>A pilot who sets the starbase password more than five times in a minute is refused with a user error until its block passes.</summary>
    [PgFact]
    public async Task A_pilot_who_sets_the_starbase_password_too_often_is_refused_with_a_user_error()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        for (var attempt = 0; attempt < 5; attempt++)
            Assert.IsType<PyNone>(await rig.Space.SetShipPasswordAsync(fixture.Session, new PyStr("field-secret"), CancellationToken.None));

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.SetShipPasswordAsync(fixture.Session, new PyStr("field-secret"), CancellationToken.None));
        Assert.True(refused.Error.IsUserError);
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.SetShipPasswordAsync(fixture.Session, new PyStr("field-secret"), CancellationToken.None));
    }

    /// <summary>A usage count too large for an int is refused as invalid settings, the same refusal as a count out of the 0 to 3 range.</summary>
    [PgFact]
    public async Task A_usage_count_too_large_for_an_int_is_refused_as_invalid_settings_like_one_out_of_range()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig, grant: false);
        PyValue Usage(long viewPut) => Py.Rowset(["structureID", "viewput", "viewputtake", "use"],
            [Py.List(new PyLong(fixture.Tower), new PyLong(viewPut), new PyInt(0), new PyInt(0))]);
        var deploy = Py.Dict(("anchor", new PyInt(0)), ("unanchor", new PyInt(0)), ("online", new PyInt(0)), ("offline", new PyInt(0)));
        var outOfRange = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.CallAsync("SetStarbasePermissions",
            new PyLong(fixture.Tower), deploy, Usage(9)));
        var tooLarge = await Assert.ThrowsAsync<MachoWrappedException>(() => fixture.Holder.CallAsync("SetStarbasePermissions",
            new PyLong(fixture.Tower), deploy, Usage(1L << 40)));
        Assert.Equal(outOfRange.Error.Payload, tooLarge.Error.Payload);
    }

    [PgFact]
    public async Task Relinquishing_a_battery_takes_its_holder_out_of_the_simulation_so_its_sentry_may_take_it_again()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        rig.Sim.BatteryTargetAnswers.Enqueue(new SimBatteryTargets(0, fixture.Battery, "", true, []));
        await fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO", new PyLong(fixture.Battery), new PyLong(fixture.Target));
        Assert.Equal((ulong)fixture.Session.SessionId, rig.Sim.Heard.OfType<SimPlaceBattery>().Last().HolderSession);

        // the pilot lets go of the battery: the grant is gone, and the simulation must be told the battery has no holder, so its locks and fire are let go
        Assert.IsType<PyNone>(await fixture.Holder.CallAsync("RelinquishStructureControl", new PyLong(fixture.Battery)));
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var released = rig.Sim.Heard.OfType<SimPlaceBattery>().Last();
        Assert.Equal((fixture.Battery, 0UL), (released.BatteryId, released.HolderSession));
    }

    [PgFact]
    public async Task A_pilot_leaving_the_cluster_takes_its_batteries_out_of_the_simulation()
    {
        await using var rig = await Rig.CreateAsync();
        await using var fixture = await OnlineBatteryAsync(rig);
        rig.Sim.BatteryTargetAnswers.Enqueue(new SimBatteryTargets(0, fixture.Battery, "", true, []));
        await fixture.Holder.BoundCallAsync(fixture.Oid, "AddTargetOBO", new PyLong(fixture.Battery), new PyLong(fixture.Target));
        Assert.Equal((ulong)fixture.Session.SessionId, rig.Sim.Heard.OfType<SimPlaceBattery>().Last().HolderSession);

        // the pilot leaves the cluster: its grants are gone, and the simulation must be told the battery has no holder
        await rig.Containers.ReleaseBatteryControlAsync(fixture.Session.CharacterId!.Value, CancellationToken.None);
        Assert.Null(await HeldByAsync(rig, fixture.Battery));
        var released = rig.Sim.Heard.OfType<SimPlaceBattery>().Last();
        Assert.Equal((fixture.Battery, 0UL), (released.BatteryId, released.HolderSession));
    }

    private const int ForceFieldType = 16_103, ForceFieldGroup = 411;

    /// <summary>An online control tower at a moon of <see cref="LowSecSystem"/>, with the pilot that manages it (the fuel test's path).</summary>
    [PgFact]
    public async Task A_battery_hit_into_hull_stays_offline_until_repaired_and_explicitly_restarted()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, towerId) = await OnlineTowerAsync(rig);
        var tower = (await rig.Deployed.GetAsync(towerId))!;
        var type = rig.Statics.Type(await PlayerControlledBatteryTypeAsync(rig))!;
        long id;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            id = await rig.Items.CreateAsync(connection, transaction, new NewItem(type.TypeId, tower.OwnerId,
                tower.SolarSystemId, CharacterShips.InSpaceFlag, 1, true));
            await rig.Deployed.SaveAsync(connection, transaction, tower with
            {
                DeployableId = id, Kind = SpaceContainers.StarbaseModuleKind, TypeId = type.TypeId,
                GroupId = type.GroupId, Name = type.Name, ControlTowerId = towerId,
            });
            await rig.Deployed.SetTowerStateAsync(connection, transaction, id, "online");
            await transaction.CommitAsync();
        }
        await rig.Containers.StarbaseDamageAsync(new SimStructureDamaged(id, 0, false,
            new SimStructureAttack(0, 220, 0, 0, 0.8)), CancellationToken.None);
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(id));
        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreDeployedAsync(tower.SolarSystemId);
        Assert.Contains(rig.Sim.Heard, row => row is SimSetSlimField { FieldName: "incapacitated", Value: SimSlimBool { Value: true } });
        await rig.Containers.StarbaseDamageAsync(new SimStructureDamaged(id, 0, false,
            new SimStructureAttack(0, 222, 0, 0, 1)), CancellationToken.None);
        Assert.Equal(1, (await rig.Deployed.GetAsync(id))!.HullFraction);
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(id));
        Assert.Contains(rig.Sim.Heard, row => row is SimSetSlimField { FieldName: "incapacitated", Value: SimSlimBool { Value: false } });
    }

    [PgFact]
    public async Task Drop_launches_one_secure_container_and_explains_why_a_hub_cannot_launch()
    {
        await using var rig = await Rig.CreateAsync();
        const int secureContainer = 11489, nullSecuritySystem = 30000903;
        var (session, _) = await PilotWithItemsAsync(rig, [], nullSecuritySystem);
        var ship = session.GetInt("shipid")!.Value;
        var pilot = session.CharacterId!.Value;
        long stack, hub;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            stack = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(secureContainer, pilot, ship, CharacterShips.CargoFlag, 2));
            hub = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(SpaceSovHubs.TypeSovereigntyHub, pilot, ship, CharacterShips.CargoFlag, 1));
            await transaction.CommitAsync();
        }
        var bound = await rig.BindShipInSpaceAsync(session);
        var dropped = Assert.IsType<PyDict>(await rig.ShipCallAsync(session, "Drop", bound,
            new PyList([Py.Tuple(new PyLong(stack), new PyInt(1))]), new PyLong(pilot), PyBool.False));
        var launched = Assert.IsType<PyLong>(Assert.Single(Assert.IsType<PyList>(Assert.Single(dropped.Entries).Value).Items)).Value;

        Assert.Equal(1L, (await rig.Items.GetAsync(stack))!.Quantity);
        Assert.True((await rig.Items.GetAsync(launched))!.Singleton);
        Assert.Equal(nullSecuritySystem, (await rig.Items.GetAsync(launched))!.LocationId);
        Assert.NotNull(await rig.SpaceItems.GetAsync(launched));
        Assert.Contains(rig.Sim.Heard, message => message is SimPlaceWreck placement &&
            placement.WreckId == launched && placement.Kind.TypeId == secureContainer);

        var refused = Assert.IsType<PyDict>(await rig.ShipCallAsync(session, "Drop", bound,
            new PyList([Py.Tuple(new PyLong(hub), new PyInt(1))]), new PyLong(TestCorporation), PyBool.False));
        var error = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(Assert.Single(refused.Entries).Value).Items));
        Assert.Equal("CustomNotify", Assert.IsType<PyStr>(error.Items[0]).Value);
        Assert.Contains("Sovereignty Hubs", Assert.IsType<PyStr>(Assert.Single(Assert.IsType<PyDict>(error.Items[1]).Entries).Value).Value);
        Assert.Equal(ship, (await rig.Items.GetAsync(hub))!.LocationId);
    }

    [PgFact]
    public async Task Tower_fuel_bay_add_uses_flag_zero_and_keeps_strontium_separate()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var ship = session.GetInt("shipid")!.Value;
        var towerOwner = (await rig.Deployed.GetAsync(tower))!.OwnerId;
        long fuel, tritanium;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            fuel = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(HeliumFuelBlock, session.CharacterId!.Value, ship, CharacterShips.CargoFlag, 4));
            tritanium = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(34, session.CharacterId!.Value, ship, CharacterShips.CargoFlag, 1));
            await rig.Items.CreateAsync(connection, transaction, new NewItem(16275, towerOwner, tower, 122, 1));
            await transaction.CommitAsync();
        }
        var bound = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [new PyLong(tower)]));
        var before = (await rig.Items.InContainerAsync(tower)).Where(item => item.TypeId == HeliumFuelBlock).Sum(item => item.Quantity);
        var args = new PyValue[] { new PyLong(fuel), new PyLong(ship) };
        await rig.InventoryCallAsync(session, "Add", bound, args, Py.Dict(("flag", new PyInt(0)), ("qty", new PyInt(2))));
        await rig.InventoryCallAsync(session, "Add", bound, args);
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.InventoryCallAsync(session, "Add", bound, [new PyLong(tritanium), new PyLong(ship)]));

        var contents = await rig.Items.InContainerAsync(tower);
        Assert.Equal(before + 4, contents.Where(item => item.TypeId == HeliumFuelBlock && item.Flag == 0 && item.OwnerId == towerOwner)
            .Sum(item => item.Quantity));
        var listed = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", bound, [], Py.Dict(("flag", new PyInt(0)))));
        Assert.Equal(contents.Count(item => item.Flag == 0), listed.Items.Count);
    }

    [PgFact]
    public async Task Strontium_multiadd_checks_the_whole_batch_before_changing_either_bay()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var ship = session.GetInt("shipid")!.Value;
        var pilot = session.CharacterId!.Value;
        const int strontium = 16275;
        const int strontiumBay = 122;
        long valid, invalid;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            valid = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(strontium, pilot, ship, CharacterShips.CargoFlag, 2));
            invalid = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(34, pilot, ship, CharacterShips.CargoFlag, 1));
            await transaction.CommitAsync();
        }
        var bound = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [new PyLong(tower)]));
        var kwargs = Py.Dict(("flag", new PyInt(strontiumBay)), ("qty", new PyInt(1)));
        Events.Of(session);

        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.InventoryCallAsync(session, "MultiAdd", bound,
            [new PyList([new PyLong(valid), new PyLong(invalid)]), new PyLong(ship)], kwargs).AsTask());

        Assert.Equal(2L, (await rig.Items.GetAsync(valid))!.Quantity);
        Assert.Equal(0L, await BayAsync(rig, tower, strontium));
        Assert.DoesNotContain(Events.Of(session), message => message.Name == "OnItemChange");
    }

    [PgFact]
    public async Task Claimed_tower_fuel_cycle_does_not_replace_the_cycle_postponed_by_reinforcement()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, id) = await OnlineTowerAsync(rig);
        var tower = (await rig.Deployed.GetAsync(id))!;
        await FuelAsync(rig, id, HeliumFuelBlock, 80, tower.OwnerId);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.CreateAsync(connection, transaction, new NewItem(16275, tower.OwnerId, id, 122, 800));
            await transaction.CommitAsync();
        }
        var key = $"tower:{id}";
        var claimed = (await rig.Scheduler.FindAsync(SpaceContainers.ControlTowerFuelJob, key))!;
        rig.Now = claimed.RunAtMs;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await rig.Deployed.SetTowerConfigurationAsync(connection, transaction, id,
                """{"notifications":{"showInCalendar":true}}"""));
            await using var markRunning = new NpgsqlCommand(
                $"UPDATE {rig.SchedulerSchema}.jobs SET state = 'running', lease_owner = 'test', lease_until_ms = $2 WHERE id = $1",
                connection, transaction);
            markRunning.Parameters.Add(new NpgsqlParameter { Value = claimed.Id });
            markRunning.Parameters.Add(new NpgsqlParameter { Value = rig.Now + HourMs });
            Assert.Equal(1, await markRunning.ExecuteNonQueryAsync());
            await transaction.CommitAsync();
        }
        await rig.Containers.StarbaseDamageAsync(new SimStructureDamaged(id, 0, false,
            new SimStructureAttack(0, 220, 0.2, 1, 1)), CancellationToken.None);
        var postponed = Assert.Single(await rig.Scheduler.ListAsync(SpaceContainers.ControlTowerFuelJob, "pending"));
        Assert.True(postponed.RunAtMs > claimed.RunAtMs + HourMs);
        Assert.Equal(claimed.Id, (await rig.Scheduler.FindAsync(SpaceContainers.ControlTowerFuelJob, key))!.Id);
        var before = await BayAsync(rig, id, HeliumFuelBlock);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var forecast = await rig.Containers.ReadControlTowerFuelDeadlineAsync(connection, transaction, id, null, CancellationToken.None);
            Assert.Equal(postponed.RunAtMs + 2 * HourMs, forecast!.ExpiresMs);
            Assert.False(await rig.Containers.ControlTowerFuelAsync(connection, transaction, id, claimed.RunAtMs));
            await transaction.CommitAsync();
        }

        Assert.Equal(before, await BayAsync(rig, id, HeliumFuelBlock));
        Assert.Equal(postponed.Id, Assert.Single(await rig.Scheduler.ListAsync(SpaceContainers.ControlTowerFuelJob, "pending")).Id);
    }

    [PgFact]
    public async Task One_lethal_tower_report_retries_the_failed_commit_without_duplicating_the_wreck()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, id) = await OnlineTowerAsync(rig);
        var tower = (await rig.Deployed.GetAsync(id))!;
        await using (var command = rig.Source.CreateCommand($"""
            CREATE SEQUENCE {rig.SpaceSchema}.tower_destruction_attempt;
            CREATE FUNCTION {rig.SpaceSchema}.fail_tower_destruction_once() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('{rig.SpaceSchema}.tower_destruction_attempt') = 1 THEN
                    RAISE EXCEPTION 'temporary tower destruction failure' USING ERRCODE = '40001';
                END IF;
                RETURN OLD;
            END;
            $$;
            CREATE CONSTRAINT TRIGGER fail_tower_destruction_once AFTER DELETE ON {rig.SpaceSchema}.deployed
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {rig.SpaceSchema}.fail_tower_destruction_once();
            """))
            await command.ExecuteNonQueryAsync();

        rig.Sim.Report(new SimStructureDamaged(id, 3, false, new SimStructureAttack(0, 220, 0, 0, 0)));
        await rig.Space.QuiesceAsync(TimeSpan.FromSeconds(10));

        Assert.Null(await rig.Deployed.GetAsync(id));
        Assert.Null(await rig.Items.GetAsync(id));
        var wreck = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), placement => placement.LauncherId == id);
        Assert.Equal(wreck.WreckId, Assert.Single(await rig.SpaceItems.InSystemAsync(tower.SolarSystemId),
            item => item.LauncherId == id).ItemId);
    }

    [PgFact]
    public async Task Tower_spends_only_its_strontium_bay_once_and_restores_the_reinforced_shield()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, id) = await OnlineTowerAsync(rig);
        var tower = (await rig.Deployed.GetAsync(id))!;
        await FuelAsync(rig, id, 16275, 50, tower.OwnerId);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(16275, tower.OwnerId, id, 122, 800));
            await transaction.CommitAsync();
        }
        var hit = new SimStructureDamaged(id, 0, false, new SimStructureAttack(0, 220, 0.2, 1, 1));
        await rig.Containers.StarbaseDamageAsync(hit, CancellationToken.None);
        await rig.Containers.StarbaseDamageAsync(hit, CancellationToken.None);
        var saved = (await rig.Deployed.GetAsync(id))!;
        Assert.Equal(rig.Now + 2 * HourMs, saved.ReinforcedUntilMs);
        Assert.Equal(0.25, saved.ShieldFraction);
        Assert.Equal(50, await BayAsync(rig, id, 16275));
        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreDeployedAsync(tower.SolarSystemId);
        Assert.Contains(rig.Sim.Heard, m => m is SimPlaceStructure { Status.State: 221, Condition.ShieldCharge: 0.25 });
        rig.Now = saved.ReinforcedUntilMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Containers.StarbaseDamageAsync(hit, CancellationToken.None);
        Assert.Equal(0.2, (await rig.Deployed.GetAsync(id))!.ShieldFraction);
        await rig.Containers.StarbaseDamageAsync(new SimStructureDamaged(id, 1, false,
            new SimStructureAttack(0, 220, 0, 0.6, 1)), CancellationToken.None);
        Assert.Empty(await ForceFieldItemsAsync(rig));
        var lethal = new SimStructureDamaged(id, 3, false, new SimStructureAttack(0, 220, 0, 0, 0));
        await rig.Containers.StarbaseDamageAsync(lethal, CancellationToken.None);
        await rig.Containers.StarbaseDamageAsync(lethal, CancellationToken.None);
        Assert.Null(await rig.Deployed.GetAsync(id));
        Assert.Null(await rig.Items.GetAsync(id));
        var wreck = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), row => row.LauncherId == id);
        Assert.Equal(186, wreck.GroupId);
        Assert.Equal(33538, wreck.Kind.TypeId);
        Assert.Equal(wreck.Kind.TypeId, (await rig.Items.GetAsync(wreck.WreckId))!.TypeId);
        Assert.NotNull(await rig.SpaceItems.GetAsync(wreck.WreckId));

        rig.Sim.WreckPresence = query => query.ItemId == wreck.WreckId && query.Scene == wreck.Scene;
        await rig.Containers.RestoreAsync(tower.SolarSystemId);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), row => row.WreckId == wreck.WreckId);

        // The scene can be evicted without losing the simulation connection.
        rig.Sim.WreckPresence = _ => false;
        await rig.Containers.RestoreAsync(tower.SolarSystemId);
        var replays = rig.Sim.Heard.OfType<SimPlaceWreck>().Where(row => row.WreckId == wreck.WreckId).ToArray();
        Assert.Equal(2, replays.Length);
        Assert.Equal(wreck.Scene, replays[1].Scene);
        Assert.Equal(wreck.Position, replays[1].Position);
    }

    private static async Task<(ClientSession Session, long Tower)> OnlineTowerAsync(Rig rig, long allianceId = 0)
    {
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower], LowSecSystem);
        if (allianceId > 0) session.Set("allianceid", new PyLong(allianceId));
        var tower = items[0];
        var owner = session.GetInt("corpid") ?? 0;
        await FuelAsync(rig, tower, HeliumFuelBlock, 39, owner);
        await FuelAsync(rig, tower, NitrogenFuelBlock, 40, owner);
        await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None);
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await FuelAsync(rig, tower, HeliumFuelBlock, 2, owner);
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, tower, "onlineForStructures", 0, 1, CancellationToken.None));
        rig.Now += OnliningMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(tower));
        return (session, tower);
    }

    /// <summary>The force field items of the test system (their kind is <see cref="SpaceItemKind.ForceField"/>).</summary>
    private static async Task<SpaceItem[]> ForceFieldItemsAsync(Rig rig) =>
        (await rig.SpaceItems.InSystemAsync((int)LowSecSystem)).Where(item => item.Kind == SpaceItemKind.ForceField).ToArray();

    [PgFact]
    public async Task Force_field_follows_its_online_tower_once_and_is_taken_out_when_the_tower_goes_offline_by_fuel_or_by_request()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var owner = session.GetInt("corpid") ?? 0;
        var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));

        // one field for the online tower: the simulation is told its id, type, system, pose and the SDE shield radius, and the database holds one item for it
        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceForceField>());
        Assert.Equal(tower, placed.TowerId);
        Assert.Equal((int)LowSecSystem, placed.SolarSystemId);
        Assert.Equal(ForceFieldType, placed.TypeId);
        Assert.Equal(ForceFieldGroup, placed.GroupId);
        Assert.Equal("Force Field", placed.DisplayName);
        Assert.Equal(TowerShieldRadius, placed.Radius);
        Assert.Equal(record.Position, placed.Position);
        var item = Assert.Single(await ForceFieldItemsAsync(rig));
        Assert.Equal(placed.FieldId, item.ItemId);
        Assert.Equal(tower, item.LauncherId);
        Assert.Equal(TowerShieldRadius, item.Radius);

        // a repeat sync keeps the same item (no second field) and sends the same placement again, which the simulation takes as unchanged
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(tower);
        Assert.Equal(placed.FieldId, rig.Sim.Heard.OfType<SimPlaceForceField>().Last().FieldId);
        Assert.Single(await ForceFieldItemsAsync(rig));

        // a restarted system (an empty simulation) puts the same field back in its scene
        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreDeployedAsync((int)LowSecSystem);
        Assert.Equal(placed.FieldId, Assert.Single(rig.Sim.Heard.OfType<SimPlaceForceField>()).FieldId);
        Assert.Single(await ForceFieldItemsAsync(rig));

        // the hourly period finds the bay short: the tower goes offline, and its field leaves the scene and the database
        rig.Now += HourMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        Assert.Equal(new SimRemoveForceField(tower, (int)LowSecSystem), Assert.Single(rig.Sim.Heard.OfType<SimRemoveForceField>()));
        Assert.Empty(await ForceFieldItemsAsync(rig));
        Assert.Null(await rig.SpaceItems.GetAsync(placed.FieldId));

        // back online by request: a field again, and an explicit offline takes it out again
        await FuelAsync(rig, tower, HeliumFuelBlock, 40, owner);
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, tower, "onlineForStructures", 0, 1, CancellationToken.None));
        rig.Now += OnliningMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal("online", await rig.Deployed.TowerStateAsync(tower));
        var replaced = rig.Sim.Heard.OfType<SimPlaceForceField>().Last();
        Assert.Equal(replaced.FieldId, Assert.Single(await ForceFieldItemsAsync(rig)).ItemId);

        Assert.Equal(ModuleResult.Done, await rig.Space.DeactivateAsync(session, tower, "onlineForStructures", CancellationToken.None));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        Assert.Equal(2, rig.Sim.Heard.OfType<SimRemoveForceField>().Count());
        Assert.Empty(await ForceFieldItemsAsync(rig));
    }

    [PgFact]
    public async Task A_field_the_simulation_refuses_is_an_error_and_is_placed_again_once_the_simulation_accepts_it()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, tower) = await OnlineTowerAsync(rig);
        var item = Assert.Single(await ForceFieldItemsAsync(rig));

        rig.Sim.ForceFieldPlacementReason = "FORCE_FIELD_ID_TAKEN";
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Containers.SynchronizeControlTowerSlimStateAsync(tower));
        Assert.Contains("FORCE_FIELD_ID_TAKEN", refused.Message);
        // the simulation holds no field of the tower, so the item the refused placement wrote is taken back: an item exists only with a field in the scene
        Assert.Empty(await ForceFieldItemsAsync(rig));
        Assert.Null(await rig.SpaceItems.GetAsync(item.ItemId));

        // the next sync writes a new item and sends its placement, which the simulation now accepts
        rig.Sim.ForceFieldPlacementReason = "";
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(tower);
        var placed = rig.Sim.Heard.OfType<SimPlaceForceField>().Last();
        Assert.Equal(placed.FieldId, Assert.Single(await ForceFieldItemsAsync(rig)).ItemId);
    }

    [PgFact]
    public async Task A_refused_field_in_a_restore_does_not_stop_the_other_records_of_the_system_being_put_back()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, tower) = await OnlineTowerAsync(rig);
        // a cynosural field of the same system, on record: the restore puts it back after the tower's field
        const long cynoField = 4_250_000_000_000_777;
        await rig.Deployed.SaveAsync(new DeployedRecord(cynoField, "cyno_field", (int)LowSecSystem, "Cynosural Field", 21_094, 2_020, [1, 2, 3], 250,
            1_790_646_377_000_015, 98_000_001, 0, 9_988_400_001_943, rig.Now + 3_600_000));

        // a restarted simulation refuses the tower's field: the refusal is logged, and the restore goes on to the cynosural field
        rig.Sim.ForceFieldPlacementReason = "SYSTEM_UNKNOWN";
        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreDeployedAsync((int)LowSecSystem);
        Assert.Equal(tower, Assert.Single(rig.Sim.Heard.OfType<SimPlaceForceField>()).TowerId);
        Assert.Equal(cynoField, Assert.Single(rig.Sim.Heard.OfType<SimDeployed>()).DeployableId);
        Assert.Contains(rig.Log, line => line.Contains("force field") && line.Contains("was not put back"));
        Assert.Empty(await ForceFieldItemsAsync(rig));
    }

    [PgFact]
    public async Task Tower_access_reaches_the_simulation_each_time_the_posMgr_password_is_saved_over_host_wire()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var holder = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);

        // the corporation admitted, the alliance not, and a new password: the simulation is told the access, never the password
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("field-secret"), PyBool.True, PyBool.False));
        Assert.Equal(new SimSetForceFieldAccess(tower, (int)LowSecSystem, (int)record.CorporationId, (int)record.AllianceId, true, false),
            Assert.Single(rig.Sim.Heard.OfType<SimSetForceFieldAccess>()));

        // a password of false keeps the saved password and an alliance of None keeps the saved alliance access: only the corporation changes
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), PyBool.False, PyBool.False, PyNone.Instance));
        Assert.Equal(new SimSetForceFieldAccess(tower, (int)LowSecSystem, (int)record.CorporationId, (int)record.AllianceId, false, false),
            rig.Sim.Heard.OfType<SimSetForceFieldAccess>().Last());
        Assert.Equal(2, rig.Sim.Heard.OfType<SimSetForceFieldAccess>().Count());

        // The alliance preference can be saved before the corporation joins an alliance.
        Assert.Equal(0, record.AllianceId);
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), PyBool.False, PyNone.Instance, PyBool.True));
        Assert.Equal(new SimSetForceFieldAccess(tower, (int)LowSecSystem, (int)record.CorporationId, 0, false, true),
            rig.Sim.Heard.OfType<SimSetForceFieldAccess>().Last());
        using var saved = System.Text.Json.JsonDocument.Parse(await ReadConfigurationAsync(rig, tower));
        Assert.True(saved.RootElement.GetProperty("allowAlliance").GetBoolean());

        const long newAllianceId = 99_000_077;
        rig.Containers.AllianceOfCorporationAsync = (corporationId, _) =>
            Task.FromResult(corporationId == record.CorporationId ? newAllianceId : 0L);
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(tower);
        Assert.Equal(new SimSetForceFieldAccess(tower, (int)LowSecSystem, (int)record.CorporationId, (int)newAllianceId, false, true),
            rig.Sim.Heard.OfType<SimSetForceFieldAccess>().Last());
    }

    [PgFact]
    public async Task Concurrent_control_towers_serialize_anchoring_at_the_same_moon()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, towers) = await PilotWithItemsAsync(rig, [ControlTower, ControlTower], LowSecSystem);
        var position = await MoonWarpPointAsync(rig, session);
        foreach (var tower in towers)
        {
            Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
            var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
            await rig.Deployed.SaveAsync(record with { Position = position });
            rig.Sim.PositionAnswers[tower] = position;
        }
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = position;

        await using var holder = await rig.Source.OpenConnectionAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using var guard = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('eve.rs:control-tower-moon:' || key, 0)) " +
            "FROM sde.\"mapMoons\" WHERE (doc->>'solarSystemID')::int = $1 ORDER BY key LIMIT 1", holder, transaction);
        guard.Parameters.AddWithValue(LowSecSystem);
        await guard.ExecuteNonQueryAsync();

        var first = Record.ExceptionAsync(() => rig.Containers.AnchorControlTowerAsync(session, towers[0], [0, 0, 0]));
        var second = Record.ExceptionAsync(() => rig.Containers.AnchorControlTowerAsync(session, towers[1], [0, 0, 0]));
        await Task.Delay(1000);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        await transaction.CommitAsync();

        var outcomes = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Single(outcomes, error => error is null);
        Assert.Single(outcomes, error => error is not null);
        var states = await Task.WhenAll(towers.Select(id => rig.Deployed.TowerStateAsync(id)));
        Assert.Single(states, state => state == SpaceContainers.TowerAnchoring);
        Assert.Single(states, state => state == SpaceContainers.TowerUnanchored);
        await using var restartedScheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        using var restarted = new SpaceContainers(rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space,
            () => rig.Now, deployed: rig.Deployed, scheduler: restartedScheduler, source: rig.Source);
        await restarted.RestoreDeployedAsync((int)LowSecSystem);
        var restoredStates = await Task.WhenAll(towers.Select(id => rig.Deployed.TowerStateAsync(id)));
        Assert.Equal(states, restoredStates);
    }

    [PgFact]
    public async Task A_starbase_module_outlives_its_unanchored_tower_offline_and_still_names_it()
    {
        // EveJS keeps an anchored module with its stored tower, and the V24.01 client shows a module whose tower is gone as an orphan it can unanchor;
        // so the unanchor keeps the module as an offline record that names the removed tower
        await using var rig = await Rig.CreateAsync();
        rig.Containers.CharacterSessions = rig.CharacterSessions;
        var batteryTypeId = await PlayerControlledBatteryTypeAsync(rig);
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, batteryTypeId], LowSecSystem);
        var (tower, battery) = (items[0], items[1]);
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        var towerRecord = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        Assert.Equal(battery, await rig.Containers.LaunchFromShipAsync(session, battery, CancellationToken.None));
        var position = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[battery] = position;
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = position;
        await rig.Containers.AnchorControlTowerAsync(session, battery, position, CancellationToken.None);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        await rig.Deployed.SetTowerStateAsync(battery, "online");
        await rig.Deployed.SetTowerStateAsync(tower, "online");
        Assert.Equal(tower, Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(battery)).ControlTowerId);

        await rig.Deployed.SetTowerStateAsync(tower, "offline");
        await rig.Containers.UnanchorControlTowerAsync(session, tower);
        await rig.Containers.CompleteControlTowerUnanchorAsync(tower, CancellationToken.None);

        Assert.Equal(SpaceContainers.TowerUnanchored, await rig.Deployed.TowerStateAsync(tower));
        var orphan = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(battery));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(battery));
        Assert.Equal(tower, orphan.ControlTowerId);

        rig.Sim.MeasureAnswer = 0;
        await rig.Characters.SetCorporationAsync(session.CharacterId!.Value, TestCorporation);
        var bound = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "ship", "MachoBindObject",
            [Py.Tuple(new PyInt(LowSecSystem), new PyInt(5)), PyNone.Instance]));
        Assert.IsType<PyNone>(await rig.WireCallAsync(session, "ship", "Scoop", [InventoryWire.Id(tower)],
            Rig.OidOf(bound.Items[0])));
        Assert.Null(await rig.Deployed.GetAsync(tower));
        await using var restartedScheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        using var restarted = new SpaceContainers(rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space,
            () => rig.Now, deployed: rig.Deployed, scheduler: restartedScheduler, source: rig.Source);
        await restarted.RestoreDeployedAsync((int)LowSecSystem);
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = position;
        await restarted.UnanchorControlTowerAsync(session, battery);
        Assert.Equal(SpaceContainers.TowerUnanchoring, await rig.Deployed.TowerStateAsync(battery));
        await restarted.CompleteControlTowerUnanchorAsync(battery);
        var unanchored = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(battery));
        Assert.Equal(0, unanchored.ControlTowerId);
        Assert.Equal(SpaceContainers.TowerUnanchored, await rig.Deployed.TowerStateAsync(battery));
        Assert.IsType<PyNone>(await rig.WireCallAsync(session, "ship", "Scoop", [InventoryWire.Id(battery)],
            Rig.OidOf(bound.Items[0])));
        Assert.Null(await rig.Deployed.GetAsync(battery));
    }

    [PgFact]
    public async Task Completing_an_unanchor_removes_the_force_field_but_keeps_the_tower_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        Assert.Single(await ForceFieldItemsAsync(rig));

        // The unanchored tower remains in space, but its offline force field must be removed.
        await rig.Deployed.SetTowerStateAsync(tower, "offline");
        await rig.Containers.UnanchorControlTowerAsync(session, tower);
        Assert.Equal("unanchoring", await rig.Deployed.TowerStateAsync(tower));

        await rig.Containers.CompleteControlTowerUnanchorAsync(tower, CancellationToken.None);

        Assert.Equal(SpaceContainers.TowerUnanchored, await rig.Deployed.TowerStateAsync(tower));
        Assert.Empty(await ForceFieldItemsAsync(rig));
    }

    [PgFact]
    public async Task An_unauthorized_pilot_is_refused_within_two_seconds_while_another_transaction_holds_the_tower_row()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, tower) = await OnlineTowerAsync(rig);
        var (other, _) = await PilotWithItemsAsync(rig, [], LowSecSystem, account: 2, name: "Second Tester", sessionId: 2);
        // the pilot is in the tower's system but belongs to another corporation, so the tower is not its to read
        other.Set("corpid", new PyLong(TestCorporation + 1));
        other.Set("isCEO", PyBool.False);
        other.Set("corprole", new PyLong(0));
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var otherHost = await PosMgrHostWire.StartAsync(posMgr, other, () => rig.Now);

        // another transaction holds the tower's row for as long as the refusal takes
        await using var holder = await rig.Source.OpenConnectionAsync();
        await using var holderTransaction = await holder.BeginTransactionAsync();
        Assert.NotNull(await rig.Deployed.LockAndGetAsync(holder, holderTransaction, tower, CancellationToken.None));

        await Assert.ThrowsAsync<MachoWrappedException>(() => otherHost.CallAsync("GetTowerSentrySettings", new PyLong(tower)))
            .WaitAsync(TimeSpan.FromSeconds(2));
        await holderTransaction.RollbackAsync();
    }

    [PgFact]
    public async Task A_starbase_module_anchor_takes_the_tower_row_before_the_module_row()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Containers.CharacterSessions = rig.CharacterSessions;
        var batteryTypeId = await PlayerControlledBatteryTypeAsync(rig);
        var (session, items) = await PilotWithItemsAsync(rig, [ControlTower, batteryTypeId], LowSecSystem);
        var (tower, battery) = (items[0], items[1]);
        Assert.Equal(tower, await rig.Containers.LaunchFromShipAsync(session, tower, CancellationToken.None));
        await AnchorAtMoonAsync(rig, session, tower);
        rig.Now += AnchoringMs;
        await rig.Scheduler.RunDueAsync();
        var towerRecord = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        Assert.Equal(battery, await rig.Containers.LaunchFromShipAsync(session, battery, CancellationToken.None));
        var position = new[] { towerRecord.Position[0] + 10_000, towerRecord.Position[1], towerRecord.Position[2] };
        rig.Sim.PositionAnswers[battery] = position;
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = position;

        // another transaction holds the battery's row, so the anchor waits on it
        await using var holder = await rig.Source.OpenConnectionAsync();
        await using var holderTransaction = await holder.BeginTransactionAsync();
        Assert.NotNull(await rig.Deployed.LockAndGetAsync(holder, holderTransaction, battery, CancellationToken.None));
        var anchor = rig.Containers.AnchorControlTowerAsync(session, battery, position, CancellationToken.None);
        await Task.Delay(300);
        Assert.False(anchor.IsCompleted);

        // the lock order is tower row, then module row: while the anchor waits, the tower's row is already held by the anchor
        await using var probe = await rig.Source.OpenConnectionAsync();
        await using var probeTransaction = await probe.BeginTransactionAsync();
        await using (var setTimeout = new NpgsqlCommand("SET LOCAL lock_timeout = '300ms'", probe, probeTransaction))
            await setTimeout.ExecuteNonQueryAsync();
        var blocked = await Record.ExceptionAsync(() => rig.Deployed.LockAndGetAsync(probe, probeTransaction, tower, CancellationToken.None));
        Assert.NotNull(blocked);
        Assert.Contains("lock timeout", blocked.Message);

        // once the battery's row is free, the anchor completes
        await holderTransaction.RollbackAsync();
        await anchor.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [PgFact]
    public async Task Tower_password_change_rematches_a_pilot_and_the_ship_harmonic_follows_the_simulation_answer()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Space.DeployedRecords = rig.Deployed;
        var (session, tower) = await OnlineTowerAsync(rig);
        var shipId = session.GetInt("shipid")!.Value;
        var systemId = (int)LowSecSystem;
        var sessionId = (ulong)session.SessionId;
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var holder = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        IEnumerable<SimSetSlimField> HarmonicWrites() =>
            rig.Sim.Heard.OfType<SimSetSlimField>().Where(field => field.FieldName == "harmonic");

        // the pilot sets the tower's password: the simulation is told the match, and the Host writes no harmonic before the simulation answers
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("field-secret"), PyBool.True, PyBool.False));
        await rig.Space.SetShipPasswordAsync(session, new PyStr("field-secret"), CancellationToken.None);
        Assert.Equal(new SimShipForceFieldPassword(sessionId, tower, systemId, true), rig.Sim.Heard.OfType<SimShipForceFieldPassword>().Last());
        Assert.Empty(HarmonicWrites());

        // the simulation puts the ship inside the admitted field: its harmonic is the slim field's value
        rig.Sim.Report(new SimShipForceFieldHarmonic(sessionId, shipId, tower));
        await rig.Space.QuiesceAsync();
        Assert.Equal(new SimSetSlimField(shipId, "harmonic", new SimSlimInt(tower)), Assert.Single(HarmonicWrites()));

        // the tower takes another password: the pilot's digest no longer matches, the refusal is told, and the simulation takes the harmonic away
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("tower-secret-two"), PyBool.True, PyBool.False));
        Assert.Equal(new SimShipForceFieldPassword(sessionId, tower, systemId, false), rig.Sim.Heard.OfType<SimShipForceFieldPassword>().Last());
        rig.Sim.Report(new SimShipForceFieldHarmonic(sessionId, shipId, -1));
        await rig.Space.QuiesceAsync();
        Assert.Equal(new SimSetSlimField(shipId, "harmonic", new SimSlimInt(-1)), HarmonicWrites().Last());

        // the tower takes the pilot's password again: matched again, and the simulation gives the ship the tower's harmonic back
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("field-secret"), PyBool.True, PyBool.False));
        Assert.Equal(new SimShipForceFieldPassword(sessionId, tower, systemId, true), rig.Sim.Heard.OfType<SimShipForceFieldPassword>().Last());
        rig.Sim.Report(new SimShipForceFieldHarmonic(sessionId, shipId, tower));
        await rig.Space.QuiesceAsync();
        Assert.Equal(new SimSetSlimField(shipId, "harmonic", new SimSlimInt(tower)), HarmonicWrites().Last());
        // one slim write per answer the simulation gave, in order: the Host adds none of its own
        Assert.Equal(3, HarmonicWrites().Count());
    }

    [PgFact]
    public async Task A_restarted_simulation_is_given_the_access_the_tower_saves_again_with_its_field()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var holder = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        // the corporation admitted, the alliance not: the simulation is told it when the password is saved
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("field-secret"), PyBool.True, PyBool.False));
        Assert.Single(rig.Sim.Heard.OfType<SimSetForceFieldAccess>());

        // a restarted simulation has no access: the restore puts the access back with the field, as the tower saved it
        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreDeployedAsync((int)LowSecSystem);
        Assert.Equal(new SimSetForceFieldAccess(tower, (int)LowSecSystem, (int)record.CorporationId, (int)record.AllianceId, true, false),
            Assert.Single(rig.Sim.Heard.OfType<SimSetForceFieldAccess>()));
        Assert.Equal(tower, Assert.Single(rig.Sim.Heard.OfType<SimPlaceForceField>()).TowerId);
    }

    [PgFact]
    public async Task A_restarted_simulation_is_told_again_the_ship_password_matches_of_the_pilots_in_the_system()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Space.DeployedRecords = rig.Deployed;
        var (session, tower) = await OnlineTowerAsync(rig);
        var systemId = (int)LowSecSystem;
        var sessionId = (ulong)session.SessionId;
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var holder = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("field-secret"), PyBool.True, PyBool.False));
        await rig.Space.SetShipPasswordAsync(session, new PyStr("field-secret"), CancellationToken.None);
        Assert.Equal(new SimShipForceFieldPassword(sessionId, tower, systemId, true), rig.Sim.Heard.OfType<SimShipForceFieldPassword>().Last());

        // the restarted simulation is told the pilot's match again, so the pilot who entered the password is admitted without typing it again
        rig.Sim.Heard.Clear();
        await rig.Containers.RestoreDeployedAsync(systemId);
        Assert.Contains(new SimShipForceFieldPassword(sessionId, tower, systemId, true), rig.Sim.Heard.OfType<SimShipForceFieldPassword>());
    }

    [PgFact]
    public async Task A_gun_reload_keeps_the_pilot_ship_password_so_a_later_tower_password_change_refuses_it()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Space.DeployedRecords = rig.Deployed;
        var (session, tower) = await OnlineTowerAsync(rig);
        var systemId = (int)LowSecSystem;
        var sessionId = (ulong)session.SessionId;
        const long gun = 9_000_000_001;
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var holder = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("field-secret"), PyBool.True, PyBool.False));
        await rig.Space.SetShipPasswordAsync(session, new PyStr("field-secret"), CancellationToken.None);
        Assert.Equal(new SimShipForceFieldPassword(sessionId, tower, systemId, true), rig.Sim.Heard.OfType<SimShipForceFieldPassword>().Last());

        // the pilot's gun is reloaded: a reload is no change of the password the pilot entered
        await rig.Space.AdjustAsync(session, gun, 0, new Eve.Services.Ships.RoundsChange.Add(0, 0), _ => Task.FromResult(0), CancellationToken.None);

        // the owner changes the tower's password: the pilot, who knows only the old one, is matched again and refused
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("tower-secret-two"), PyBool.True, PyBool.False));
        Assert.Equal(new SimShipForceFieldPassword(sessionId, tower, systemId, false), rig.Sim.Heard.OfType<SimShipForceFieldPassword>().Last());
    }

    [PgFact]
    public async Task An_offline_tower_without_a_field_item_is_still_told_to_take_its_field_out()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        Assert.Equal(ModuleResult.Done, await rig.Space.DeactivateAsync(session, tower, "onlineForStructures", CancellationToken.None));
        Assert.Equal("offline", await rig.Deployed.TowerStateAsync(tower));
        Assert.Empty(await ForceFieldItemsAsync(rig));
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveForceField>());

        // the item is gone, but the simulation may still hold the field (its removal was not answered): the next sync asks again
        rig.Sim.Heard.Clear();
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(tower);
        Assert.Equal(new SimRemoveForceField(tower, (int)LowSecSystem), Assert.Single(rig.Sim.Heard.OfType<SimRemoveForceField>()));
        Assert.Empty(await ForceFieldItemsAsync(rig));
    }

    [PgFact]
    public async Task An_offline_tower_whose_removal_is_refused_is_asked_again_until_the_simulation_says_the_field_is_gone()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);
        Assert.Equal(ModuleResult.Done, await rig.Space.DeactivateAsync(session, tower, "onlineForStructures", CancellationToken.None));
        Assert.Empty(await ForceFieldItemsAsync(rig));

        // the simulation refuses the next two removals, then answers that the field is not in space: the sync is not failed, and each answer is asked for
        rig.Sim.Heard.Clear();
        rig.Sim.ForceFieldRemovalAnswers.Enqueue("SIMULATION_BUSY");
        rig.Sim.ForceFieldRemovalAnswers.Enqueue("SIMULATION_BUSY");
        rig.Sim.ForceFieldRemovalAnswers.Enqueue("FORCE_FIELD_NOT_IN_SPACE");
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(tower);
        var removal = new SimRemoveForceField(tower, (int)LowSecSystem);
        Assert.Equal(new[] { removal, removal, removal }, rig.Sim.Heard.OfType<SimRemoveForceField>().ToArray());
    }

    [PgFact]
    public async Task A_tower_password_change_is_the_last_word_on_a_pilot_whose_ship_password_match_was_still_running()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Space.DeployedRecords = rig.Deployed;
        var (session, tower) = await OnlineTowerAsync(rig);
        var systemId = (int)LowSecSystem;
        var sessionId = (ulong)session.SessionId;
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var holder = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("field-secret"), PyBool.True, PyBool.False));

        // the pilot's match of the old password is held after it has been computed against the tower's saved password
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Space.AfterShipPasswordMatch = async _ =>
        {
            held.TrySetResult();
            await release.Task;
        };
        var pilotMatch = rig.Space.SetShipPasswordAsync(session, new PyStr("field-secret"), CancellationToken.None);
        await held.Task;

        // the owner changes the tower's password meanwhile: its rematch is sent now, or it waits for the pilot's match in flight
        var change = holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("tower-secret-two"), PyBool.True, PyBool.False);
        await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(2)));
        release.SetResult();
        await pilotMatch;
        Assert.IsType<PyNone>(await change);

        // the password saved last is the last word: the pilot who holds the old one is refused, and the simulation is not told a stale match
        Assert.Equal(new SimShipForceFieldPassword(sessionId, tower, systemId, false), rig.Sim.Heard.OfType<SimShipForceFieldPassword>().Last());
    }

    [PgFact]
    public async Task A_tower_whose_offline_sync_could_not_take_its_field_out_of_the_simulation_has_it_taken_out_when_its_unanchor_completes()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig);

        // the offline sync takes the item out of the database, and the simulation refuses to take its field out: the field stays in its scene
        rig.Sim.ForceFieldRemovalReason = "SYSTEM_UNKNOWN";
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Space.DeactivateAsync(session, tower, "onlineForStructures", CancellationToken.None));
        Assert.Empty(await ForceFieldItemsAsync(rig));

        // the tower is unanchored, and its unanchor completes once the simulation takes removals again: the field goes with the tower
        rig.Sim.ForceFieldRemovalReason = "";
        await rig.Containers.UnanchorControlTowerAsync(session, tower);
        rig.Sim.Heard.Clear();
        await rig.Containers.CompleteControlTowerUnanchorAsync(tower);
        Assert.Equal(new SimRemoveForceField(tower, (int)LowSecSystem), Assert.Single(rig.Sim.Heard.OfType<SimRemoveForceField>()));
        // the hull stays in space, unanchored, until it is scooped
        Assert.Equal("unanchored", await rig.Deployed.TowerStateAsync(tower));
        Assert.Empty(await ForceFieldItemsAsync(rig));
    }

    [PgFact]
    public async Task A_tower_admits_its_owner_alliance_by_the_live_membership_of_the_owner_corporation_and_takes_it_away_when_the_corporation_leaves()
    {
        const long allianceId = 990000777;
        await using var rig = await Rig.CreateAsync();
        var (session, tower) = await OnlineTowerAsync(rig, allianceId);
        var record = Assert.IsType<DeployedRecord>(await rig.Deployed.GetAsync(tower));
        Assert.Equal((int)allianceId, record.AllianceId);

        // the owner corporation is in the alliance now (EVE.js getTowerAllianceID resolves it live, not from the record)
        var inAlliance = true;
        rig.Containers.AllianceOfCorporationAsync = (corporation, token) =>
            Task.FromResult(inAlliance && corporation == record.CorporationId ? allianceId : 0L);
        var posMgr = new PosMgrService(
            anchorControlTower: (pilot, itemId, position, token) => new ValueTask(rig.Containers.AnchorControlTowerAsync(pilot, itemId, position, token)),
            operation: rig.Containers.PosMgrControlTowerOperationAsync);
        await using var holder = await PosMgrHostWire.StartAsync(posMgr, session, () => rig.Now);

        rig.Sim.Heard.Clear();
        Assert.IsType<PyNone>(await holder.CallAsync("SetTowerPassword", new PyLong(tower), new PyStr("field-secret"), PyBool.True, PyBool.True));
        Assert.Equal(new SimSetForceFieldAccess(tower, (int)LowSecSystem, (int)record.CorporationId, (int)allianceId, true, true),
            Assert.Single(rig.Sim.Heard.OfType<SimSetForceFieldAccess>()));

        // the owner corporation leaves the alliance while the record still names it: the next sync gives the simulation the admission without the alliance
        inAlliance = false;
        rig.Sim.Heard.Clear();
        await rig.Containers.SynchronizeControlTowerSlimStateAsync(tower);
        Assert.Equal(new SimSetForceFieldAccess(tower, (int)LowSecSystem, (int)record.CorporationId, 0, true, true),
            Assert.Single(rig.Sim.Heard.OfType<SimSetForceFieldAccess>()));
    }

    [PgFact]
    public async Task A_restore_puts_back_the_field_of_an_online_tower_whose_item_is_gone_and_writes_its_item_again()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, tower) = await OnlineTowerAsync(rig);
        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceForceField>());
        var item = Assert.Single(await ForceFieldItemsAsync(rig));

        // the item is lost from the database while the tower stays online: a restart of the system must reconcile the two
        Assert.True(await rig.SpaceItems.RemoveAsync(item.ItemId));
        Assert.Empty(await ForceFieldItemsAsync(rig));
        rig.Sim.Heard.Clear();

        await rig.Containers.RestoreDeployedAsync((int)LowSecSystem);

        // the restore places the tower's field in the restored system again and writes its item again; the item was gone, so the field gets a new id
        var replaced = Assert.Single(rig.Sim.Heard.OfType<SimPlaceForceField>());
        Assert.Equal(tower, replaced.TowerId);
        Assert.Equal((int)LowSecSystem, replaced.SolarSystemId);
        var restored = Assert.Single(await ForceFieldItemsAsync(rig));
        Assert.Equal(replaced.FieldId, restored.ItemId);
        Assert.Equal(tower, restored.LauncherId);
    }
}


