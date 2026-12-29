using System.Text.Json.Nodes;
using Eve.Host;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

public sealed class SignalTrackerRegistrationProviderTests
{
    [Fact]
    public async Task Refresh_sends_a_structure_delta_when_a_structure_appears_in_the_system()
    {
        const long systemId = 30_000_142;
        const long structureId = 1_000_000_000_001;
        var sessions = new CharacterSessions();
        var sink = new RecordingSink();
        var session = CreateSession(sessions, 42, systemId, sink);
        var provider = new SignalTrackerRegistrationProvider(sessions);
        var current = FullStateWithStructures(null);
        provider.ReadFullState = (_, _) => ValueTask.FromResult<PyValue>(current);

        await provider.RegisterAsync(RegisterCall(session), (_, _) => ValueTask.FromResult<PyValue>(current));
        session.RunAfterResponse();
        Assert.Single(sink.Packets);

        current = FullStateWithStructures(structureId);
        await provider.RefreshAsync();

        Assert.Equal(2, sink.Packets.Count);
        var args = DeltaArguments(sink.Packets[1], "OnSignalTrackerStructureUpdate");
        Assert.Equal(3, args.Count);
        Assert.Equal(systemId, Assert.IsType<PyInt>(args[0]).Value);
        var added = Assert.IsType<PyDict>(args[1]);
        Assert.Equal(new PyLong(structureId), Assert.Single(added.Entries).Key);
        Assert.Empty(Assert.IsType<PyList>(args[2]).Items);
    }

    [Fact]
    public async Task Mission_site_registration_and_updates_go_only_to_its_owner_in_the_same_system()
    {
        const long system = 30_000_142;
        const long owner = 42;
        var sessions = new CharacterSessions();
        var ownerSink = new RecordingSink();
        var otherSink = new RecordingSink();
        var ownerSession = CreateSession(sessions, owner, system, ownerSink);
        var otherSession = CreateSession(sessions, 43, system, otherSink);
        var shared = FullStateWithStructures(null);
        var instance = new PyLong(6_000_000_000);
        var anomaly = Py.KeyVal(("targetID", new PyStr("AAA-123")));
        var signature = Py.KeyVal(("targetID", new PyStr("BBB-123")));
        var privateState = new PyList([
            new PyDict([new(instance, anomaly)]), new PyDict([new(new PyLong(instance.Value + 1), signature)]),
            new PyDict([]), new PyDict([]),
        ]);
        var active = true;
        var provider = new SignalTrackerRegistrationProvider(sessions)
        {
            ReadFullState = (_, _) => ValueTask.FromResult<PyValue>(shared),
            ReadPrivateState = (character, _, _) => ValueTask.FromResult<PyList?>(active && character == owner ? privateState : null),
        };
        await provider.RegisterAsync(RegisterCall(ownerSession), provider.ReadFullState);
        await provider.RegisterAsync(RegisterCall(otherSession), provider.ReadFullState);
        ownerSession.RunAfterResponse();
        otherSession.RunAfterResponse();
        var initial = AssertSignalTrackerNotification(Assert.Single(ownerSink.Packets), system, null);
        Assert.Equal(instance, Assert.Single(Assert.IsType<PyDict>(initial.Items[0]).Entries).Key);
        Assert.Equal(new PyLong(instance.Value + 1), Assert.Single(Assert.IsType<PyDict>(initial.Items[1]).Entries).Key);
        Assert.Equal(shared, AssertSignalTrackerNotification(Assert.Single(otherSink.Packets), system, null));

        active = false;
        await provider.RefreshAsync();
        var removed = DeltaArguments(ownerSink.Packets[1], "OnSignalTrackerAnomalyUpdate");
        Assert.Equal(instance, Assert.Single(Assert.IsType<PyList>(removed[2]).Items));
        Assert.Empty(Assert.IsType<PyDict>(removed[1]).Entries);
        Assert.Equal(new PyLong(instance.Value + 1), Assert.Single(Assert.IsType<PyList>(
            DeltaArguments(ownerSink.Packets[2], "OnSignalTrackerSignatureUpdate")[2]).Items));
        Assert.Single(otherSink.Packets);

        active = true;
        await provider.RefreshAsync();
        Assert.Equal(5, ownerSink.Packets.Count);
        var added = DeltaArguments(ownerSink.Packets[3], "OnSignalTrackerAnomalyUpdate");
        Assert.Equal(instance, Assert.Single(Assert.IsType<PyDict>(added[1]).Entries).Key);
        Assert.Equal(new PyLong(instance.Value + 1), Assert.Single(Assert.IsType<PyDict>(
            DeltaArguments(ownerSink.Packets[4], "OnSignalTrackerSignatureUpdate")[1]).Entries).Key);
        Assert.Single(otherSink.Packets);
    }

    [Fact]
    public async Task Refresh_highlights_new_sites_without_repeating_updates_for_existing_sites()
    {
        const long systemId = 30_000_142;
        var sessions = new CharacterSessions();
        var sink = new RecordingSink();
        var session = CreateSession(sessions, 42, systemId, sink);
        var provider = new SignalTrackerRegistrationProvider(sessions);
        PyList current = new([new PyDict([]), new PyDict([]), new PyDict([]), new PyDict([])]);
        provider.ReadFullState = (_, _) => ValueTask.FromResult<PyValue>(current);
        await provider.RegisterAsync(RegisterCall(session), (_, _) => ValueTask.FromResult<PyValue>(current));
        session.RunAfterResponse();

        var anomaly = Py.KeyVal(("targetID", new PyStr("ABC-123")));
        var signature = Py.KeyVal(("targetID", new PyStr("DEF-456")));
        current = new PyList([
            new PyDict([new(new PyInt(1), anomaly)]),
            new PyDict([new(new PyInt(2), signature)]),
            new PyDict([]), new PyDict([])]);
        await provider.RefreshAsync();

        Assert.Equal(5, sink.Packets.Count);
        var anomalyEvent = Assert.IsType<PyObject>(Assert.Single(DeltaArguments(sink.Packets[3], "OnCosmicAnomalyAdded")));
        var fields = Assert.IsType<PyDict>(anomalyEvent.Args);
        Assert.Equal("ABC-123", Str(Assert.Single(fields.Entries).Value));
        Assert.Equal("DEF-456", Str(Assert.Single(DeltaArguments(sink.Packets[4], "OnCosmicSignatureAdded"))));
        await provider.RefreshAsync();
        Assert.Equal(5, sink.Packets.Count);

        current = new PyList([
            new PyDict([new(new PyInt(1), anomaly)]),
            new PyDict([new(new PyInt(2), Py.KeyVal(("targetID", new PyStr("DEF-456")), ("difficulty", new PyInt(2))))]),
            new PyDict([]), new PyDict([])]);
        await provider.RefreshAsync();
        Assert.Equal(6, sink.Packets.Count);
        _ = DeltaArguments(sink.Packets[5], "OnSignalTrackerSignatureUpdate");
    }

    private static PyList FullStateWithStructures(long? structureId)
    {
        var structures = new List<KeyValuePair<PyValue, PyValue>>();
        if (structureId is { } id)
            structures.Add(new(new PyLong(id), Py.KeyVal(("typeID", new PyInt(35_832)), ("targetID", new PyStr("ABC-123")))));
        return new PyList([new PyDict([]), new PyDict([]), new PyDict([]), new PyDict(structures)]);
    }

    private static IReadOnlyList<PyValue> DeltaArguments(PyValue packetValue, string notification)
    {
        var packet = Assert.IsType<PyObject>(packetValue);
        Assert.Equal(ClientNotification.ClassName, Str(packet.Name));
        var packetItems = Assert.IsType<PyTuple>(packet.Args).Items;
        var destination = Assert.IsType<PyObject>(packetItems[2]);
        var destinationItems = Assert.IsType<PyTuple>(destination.Args).Items;
        Assert.Equal(notification, Str(destinationItems[1]));
        var envelope = Assert.IsType<PyTuple>(packetItems[4]).Items[0];
        var payload = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(envelope).Items[1]);
        var decoded = Assert.IsType<PyTuple>(MarshalCodec.DecodeExact(payload.Value));
        var eventCall = Assert.IsType<PyTuple>(decoded.Items[1]);
        return Assert.IsType<PyTuple>(eventCall.Items[1]).Items;
    }

    [Fact]
    public async Task Scan_manager_callback_registers_per_character_and_publishes_full_state_as_notification()
    {
        const long systemId = 30_000_142;
        var sessions = new CharacterSessions();
        var firstSink = new RecordingSink();
        var secondSink = new RecordingSink();
        var first = CreateSession(sessions, 42, systemId, firstSink);
        var second = CreateSession(sessions, 43, systemId + 1, secondSink);
        var provider = new SignalTrackerRegistrationProvider(sessions);
        var service = new IncursionAnomalyService(
            "scanMgr",
            _ => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
            (_, _) => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
            signalTrackerRegister: provider.RegisterAsync);

        Assert.Equal(PyNone.Instance, await service.CallAsync(RegisterCall(first)));
        first.RunAfterResponse();
        Assert.Equal(PyNone.Instance, await service.CallAsync(RegisterCall(second)));
        second.RunAfterResponse();
        AssertSignalTrackerNotification(Assert.Single(firstSink.Packets), systemId, shouldRemoveOldSites: null);
        AssertSignalTrackerNotification(Assert.Single(secondSink.Packets), systemId + 1, shouldRemoveOldSites: null);

        var fullState = new PyList([new PyDict([]), new PyDict([]), new PyDict([]), new PyDict([])]);
        await provider.PublishFullStateAsync(systemId, fullState, shouldRemoveOldSites: true);

        AssertSignalTrackerNotification(firstSink.Packets[1], systemId, shouldRemoveOldSites: true);
        Assert.Single(secondSink.Packets);
    }

    [Fact]
    public async Task Registration_rejects_stale_session_and_prunes_session_that_changed_system()
    {
        const long systemId = 30_000_142;
        var sessions = new CharacterSessions();
        var liveSink = new RecordingSink();
        var staleSink = new RecordingSink();
        var live = CreateSession(sessions, 42, systemId, liveSink);
        var stale = new ClientSession(staleSink) { UserId = 7, CharacterId = 42 };
        stale.Set("solarsystemid2", new PyInt(systemId));
        var provider = new SignalTrackerRegistrationProvider(sessions);

        await provider.RegisterAsync(RegisterCall(stale), (_, _) => ValueTask.FromResult<PyValue>(new PyList([])));
        await provider.RegisterAsync(RegisterCall(live), (_, _) => ValueTask.FromResult<PyValue>(new PyList([])));
        live.Set("solarsystemid2", new PyInt(systemId + 1));
        await provider.PublishFullStateAsync(systemId, new PyList([]));

        Assert.Empty(liveSink.Packets);
        Assert.Empty(staleSink.Packets);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Registration_after_a_refresh_sends_the_latest_snapshot_before_any_deltas(bool refreshDuringRead)
    {
        const long systemId = 30_000_142;
        var sessions = new CharacterSessions();
        var firstSink = new RecordingSink();
        var secondSink = new RecordingSink();
        var first = CreateSession(sessions, 42, systemId, firstSink);
        var second = CreateSession(sessions, 43, systemId, secondSink);
        PyValue expired = new PyList([
            new PyDict([new(new PyInt(10), new PyInt(1))]), new PyDict([]), new PyDict([]), new PyDict([]),
        ]);
        PyValue current = new PyList([new PyDict([]), new PyDict([]), new PyDict([]), new PyDict([])]);
        var provider = new SignalTrackerRegistrationProvider(sessions) { ReadFullState = (_, _) => ValueTask.FromResult(current) };
        await provider.RegisterAsync(RegisterCall(first), (_, _) => ValueTask.FromResult(expired));
        first.RunAfterResponse();

        var read = new TaskCompletionSource<PyValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = provider.RegisterAsync(RegisterCall(second), (_, _) => new ValueTask<PyValue>(read.Task)).AsTask();
        if (refreshDuringRead)
            await provider.RefreshAsync();
        read.SetResult(expired);
        await pending;
        if (!refreshDuringRead)
            await provider.RefreshAsync();

        Assert.Empty(secondSink.Packets);
        Assert.Equal(2, firstSink.Packets.Count);
        second.RunAfterResponse();
        var state = AssertSignalTrackerNotification(Assert.Single(secondSink.Packets), systemId, shouldRemoveOldSites: true);
        Assert.Empty(Assert.IsType<PyDict>(state.Items[0]).Entries);
        await provider.RefreshAsync();
        Assert.Single(secondSink.Packets);
    }

    [Fact]
    public async Task Refresh_reads_legacy_dungeons_once_and_publishes_changes_only_to_their_system()
    {
        const long systemId = 30_000_142;
        var sessions = new CharacterSessions();
        var firstSink = new RecordingSink();
        var secondSink = new RecordingSink();
        var first = CreateSession(sessions, 42, systemId, firstSink);
        var second = CreateSession(sessions, 43, systemId + 1, secondSink);
        var reads = 0;
        var instances = new JsonObject();
        var model = new PersistenceIncursionAnomalyReadModel(
            (_, _, _) => Task.FromResult<IReadOnlyList<Eve.Content.ContentInstance>>([]),
            (_, _) =>
            {
                reads++;
                return Task.FromResult(new JsonObject { ["instancesByID"] = instances.DeepClone() });
            },
            () => 0);
        var provider = new SignalTrackerRegistrationProvider(sessions);
        var service = new IncursionAnomalyService("scanMgr", model.ReadIncursionsAsync, model.ReadAnomaliesAsync,
            signalTrackerRegister: provider.RegisterAsync);
        provider.PrepareRefresh = async token =>
        {
            var read = await model.PrepareAnomalyReadAsync(token);
            return (system, cancellation) => service.ReadFullStateForSystemAsync(system, read, cancellation);
        };

        await provider.RefreshAsync();
        Assert.Equal(0, reads);
        await service.CallAsync(RegisterCall(first));
        await service.CallAsync(RegisterCall(second));
        first.RunAfterResponse();
        second.RunAfterResponse();

        instances["101"] = new JsonObject
        {
            ["solarSystemID"] = systemId, ["siteID"] = 201, ["targetID"] = "ABC-123",
            ["lifecycleState"] = "active", ["siteKind"] = "anomaly",
        };
        instances["102"] = new JsonObject
        {
            ["solarSystemID"] = systemId, ["siteID"] = 202, ["targetID"] = "DEF-456",
            ["lifecycleState"] = "active", ["siteKind"] = "anomaly",
            ["ownership"] = new JsonObject { ["visibilityScope"] = "private", ["missionOwnerCharacterID"] = 42 },
        };
        instances["103"] = new JsonObject
        {
            ["solarSystemID"] = systemId, ["siteID"] = 203, ["targetID"] = "GHI-789",
            ["lifecycleState"] = "active", ["siteKind"] = "anomaly", ["instanceScope"] = "character",
            ["ownerCharacterID"] = 42,
        };
        await provider.RefreshAsync();

        Assert.Equal(3, reads);
        Assert.Equal(3, firstSink.Packets.Count);
        var update = DeltaArguments(firstSink.Packets[1], "OnSignalTrackerAnomalyUpdate");
        Assert.Equal(new PyInt(201), Assert.Single(Assert.IsType<PyDict>(update[1]).Entries).Key);
        var notification = Assert.IsType<Eve.Macho.MachoPacket>(Eve.Macho.MachoPacket.Decode(firstSink.Packets[1]));
        Assert.Equal("OnSignalTrackerAnomalyUpdate", notification.Dest.BroadcastId);
        var discovery = Assert.IsType<PyObject>(Assert.Single(DeltaArguments(firstSink.Packets[2], "OnCosmicAnomalyAdded")));
        var fields = Assert.IsType<PyDict>(discovery.Args);
        Assert.Equal("ABC-123", Str(Assert.Single(fields.Entries, field => (field.Key is PyStr or PyBytes) && Str(field.Key) == "targetID").Value));
        Assert.Single(secondSink.Packets);
    }

    private static ClientSession CreateSession(CharacterSessions sessions, long characterId, long systemId, RecordingSink sink)
    {
        var session = new ClientSession(sink) { UserId = 7, CharacterId = characterId };
        session.Set("solarsystemid2", new PyInt(systemId));
        sessions.Enter(characterId, session);
        return session;
    }

    private static ServiceCall RegisterCall(ClientSession session) => new()
    {
        Method = "SignalTrackerRegister",
        Args = [],
        Session = session,
    };

    private static PyList AssertSignalTrackerNotification(PyValue packetValue, long systemId, bool? shouldRemoveOldSites)
    {
        var packet = Assert.IsType<PyObject>(packetValue);
        Assert.Equal(ClientNotification.ClassName, Str(packet.Name));
        var packetItems = Assert.IsType<PyTuple>(packet.Args).Items;
        var destination = Assert.IsType<PyObject>(packetItems[2]);
        var destinationItems = Assert.IsType<PyTuple>(destination.Args).Items;
        Assert.Equal("OnSignalTrackerFullState", Str(destinationItems[1]));
        Assert.Equal("charid", Str(destinationItems[3]));

        var envelope = Assert.IsType<PyTuple>(packetItems[4]).Items[0];
        var payload = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(envelope).Items[1]);
        var decoded = Assert.IsType<PyTuple>(MarshalCodec.DecodeExact(payload.Value));
        var eventCall = Assert.IsType<PyTuple>(decoded.Items[1]);
        var args = Assert.IsType<PyTuple>(eventCall.Items[1]).Items;
        Assert.Equal(systemId, Assert.IsType<PyInt>(args[0]).Value);
        var state = Assert.IsType<PyList>(args[1]);
        if (shouldRemoveOldSites is { } removeOldSites)
        {
            Assert.Equal(3, args.Count);
            Assert.Equal(removeOldSites, Assert.IsType<PyBool>(args[2]).Value);
        }
        else
        {
            Assert.Equal(2, args.Count);
        }
        return state;
    }

    private static string Str(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyBytes bytes => System.Text.Encoding.UTF8.GetString(bytes.Value.Span),
        _ => throw new InvalidOperationException($"Expected a marshaled string, got {value.GetType().Name}."),
    };

    private sealed class RecordingSink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }
}
