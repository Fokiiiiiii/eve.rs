using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Sde;
using Eve.Agents;
using Eve.Data;
using Eve.Events;
using Eve.GameStore;
using Eve.Host.Persistence.Mail;
using Eve.Macho;
using Eve.Marshal;
using Eve.Relations;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Core;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class AgentMissionExpiryHostTests
{
    private const long Pilot = 140000401;
    private const long Agent = 3008416;
    private const long Corporation = 1000001;
    private const long Faction = 500003;
    private static readonly DateTimeOffset Start = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    [PgFact]
    public Task Accepted_mission_deadline_survives_restart_and_notifies_only_the_pilot_once() =>
        ExpiryNotifiesOnlyThePilotAsync(accepted: true);

    [PgFact]
    public Task Mission_offer_deadline_survives_restart_and_notifies_only_the_pilot_once() =>
        ExpiryNotifiesOnlyThePilotAsync(accepted: false);

    [PgFact]
    public async Task Completion_waiting_on_a_mission_lock_rechecks_the_deadline()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var agentsSchema = "lock_expiry_" + suffix;
        var schedulerSchema = "lock_sched_" + suffix;
        var eventSchema = "lock_event_" + suffix;
        var relationSchema = "lock_relation_" + suffix;
        try
        {
            await AgentMissionStore.MigrateAsync(source, agentsSchema);
            await DurableScheduler.MigrateAsync(source, schedulerSchema);
            long nowMs = Start.ToUnixTimeMilliseconds();
            await using var scheduler = NewScheduler(source, schedulerSchema, () => nowMs);
            await EventBus.MigrateAsync(source, eventSchema);
            await RelationStore.MigrateAsync(source, relationSchema);
            var events = NewEvents(source, scheduler, eventSchema);
            var relations = new RelationStore(source, scheduler, events, relationSchema);
            var agent = new AgentMissionAgentData(
                Agent, 2, 22, 1, 60000001, Corporation, false, false, null, false,
                "courier", "courier", null, null, null, 30000001, null, null, null);
            var store = new AgentMissionStore(source, agentsSchema, scheduler)
            {
                SettlingFailure = (connection, transaction, record, at, token) =>
                    CharacterServicesComposition.SettleMissionFailureAsync(connection, transaction, relations, events,
                        agent, record, at, token),
            };
            var offer = new AgentMissionContent(5001, 9100, "", "courier", false, 30);
            await store.OfferAsync(Pilot, Agent, offer, Start, "lock:offer");
            await store.AcceptAsync(Pilot, Agent, Start, "lock:accept");
            const long quittingPilot = Pilot + 1;
            await store.OfferAsync(quittingPilot, Agent, offer, Start, "quit:offer");
            await store.AcceptAsync(quittingPilot, Agent, Start, "quit:accept");
            await store.QuitAsync(quittingPilot, Agent, Start.AddMinutes(1), "quit");
            Assert.Null(await store.QuitAsync(quittingPilot, Agent, Start.AddMinutes(1), "quit"));
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var locked = new NpgsqlCommand($"SELECT 1 FROM {agentsSchema}.missions WHERE character_id = $1 AND agent_id = $2 FOR UPDATE", connection, transaction))
            {
                locked.Parameters.AddWithValue(Pilot);
                locked.Parameters.AddWithValue(Agent);
                await locked.ExecuteScalarAsync();
            }
            var completion = store.CompleteAsync(Pilot, Agent, Start.AddMinutes(29), "lock:complete");
            nowMs = Start.AddMinutes(30).ToUnixTimeMilliseconds();
            await transaction.CommitAsync();
            Assert.Null(await completion);
            Assert.Equal(AgentMissionState.Failed, (await store.ReadAsync(Pilot, Agent))!.State);
            Assert.Empty(await store.ExpireDueAsync(Start.AddMinutes(30)));
            foreach (var character in new[] { Pilot, quittingPilot })
            {
                Assert.Equal(-0.409, await relations.ValueAsync(RelationKinds.Standing.Name, Agent, character), 3);
                Assert.Equal(-0.035, await relations.ValueAsync(RelationKinds.Standing.Name, Corporation, character), 3);
            }
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {agentsSchema} CASCADE; DROP SCHEMA IF EXISTS {schedulerSchema} CASCADE; DROP SCHEMA IF EXISTS {eventSchema} CASCADE; DROP SCHEMA IF EXISTS {relationSchema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Expired_arc_step_survives_restart_and_selects_the_failure_branch()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "arc_expiry_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await AgentMissionStore.MigrateAsync(source, schema);
            var store = new AgentMissionStore(source, schema);
            var first = new AgentMissionContent(9301, 0, "", "encounter", true, 30);
            await store.OfferAsync(Pilot, Agent, first, Start, "arc:offer:1");
            await store.AcceptAsync(Pilot, Agent, Start, "arc:accept:1");
            await store.CompleteAsync(Pilot, Agent, Start.AddMinutes(1), "arc:complete:1");
            await store.OfferAsync(Pilot, Agent, first with { MissionId = 9302 }, Start.AddMinutes(2), "arc:offer:2");
            await store.AcceptAsync(Pilot, Agent, Start.AddMinutes(2), "arc:accept:2");
            await store.ExpireDueAsync(Start.AddMinutes(32));
            var restarted = new AgentMissionStore(source, schema);
            using var arc = JsonDocument.Parse("""
                {"_key": 9003, "name": {"en": "Restart Arc"}, "arcRestartInterval": 129600,
                 "missions": [{"_key": 9301, "agentID": 3008416, "nextMissions": [9302]},
                   {"_key": 9302, "agentID": 3008416, "nextMissions": [], "failMissionID": 9301}]}
                """);
            var catalog = MissionStaticCatalog.FromRows(3405148, [], [new SdeRow(9003, arc.RootElement.Clone())],
                includeUnavailableArcs: true);
            Assert.Equal(9301, EpicArcOffers.Pick(catalog, Agent, await restarted.ReadCompletedAsync(Pilot),
                Start.AddMinutes(33), await restarted.ReadFailedAsync(Pilot)));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task ExpiryNotifiesOnlyThePilotAsync(bool accepted)
    {
        var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var agentsSchema = "agent_expiry_" + suffix;
        var schedulerSchema = "agent_expiry_sched_" + suffix;
        var eventsSchema = "agent_expiry_evt_" + suffix;
        var mailSchema = "agent_expiry_mail_" + suffix;
        DurableScheduler? scheduler = null;
        EventBus? events = null;
        AgentMissionAnnouncer? announcer = null;
        try
        {
            await AgentMissionStore.MigrateAsync(source, agentsSchema);
            await DurableScheduler.MigrateAsync(source, schedulerSchema);
            await EventBus.MigrateAsync(source, eventsSchema);
            long nowMs = Start.ToUnixTimeMilliseconds();
            await using var mailStore = new PersistenceStore(source, mailSchema);
            await mailStore.EnsureSchemaAsync();
            await using var owner = await OwnerSession.StartAsync(mailStore, "world", $"mission-expiry-{suffix}",
                new AcquireOptions(LeaseMs: 600_000), renewEvery: TimeSpan.FromHours(1));
            await using var cache = new GameStoreCache(mailStore, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await mailStore.LoadTableAsync("notifications", createIfMissing: true);
            var deliveries = new List<(long Recipient, PyValue[] Args)>();
            var mailbox = new PersistenceTransactionMailbox(source, mailStore, cache, owner, new SemaphoreSlim(1, 1),
                () => nowMs, (recipient, args) => deliveries.Add((recipient, args)));
            scheduler = NewScheduler(source, schedulerSchema, () => nowMs);
            events = NewEvents(source, scheduler, eventsSchema);
            var store = new AgentMissionStore(source, agentsSchema, scheduler);
            var expiryJobs = new AgentMissionExpiryJobs(store, scheduler, events, mailbox);
            expiryJobs.Register();
            await events.PumpAsync();

            var sessions = new CharacterSessions();
            var firstSink = new Sink();
            var firstSession = new ClientSession(firstSink) { UserId = 7, CharacterId = Pilot };
            sessions.Enter(Pilot, firstSession);
            announcer = new AgentMissionAnnouncer(store, sessions);
            await OfferThroughRegisteredServiceAsync(store, scheduler, firstSession, firstSink, () => nowMs, accepted);

            var mission = await store.ReadAsync(Pilot, Agent);
            Assert.Equal(accepted ? AgentMissionState.Accepted : AgentMissionState.Offered, mission!.State);
            Assert.Equal(Start + TimeSpan.FromDays(7), mission.ExpiresAt);
            var pending = Assert.Single(await scheduler.ListAsync(AgentMissionStore.ExpiryJobKind, "pending"));
            Assert.Equal(AgentMissionStore.ExpiryJobKey(Pilot, Agent), pending.Key);
            Assert.Equal(Start.AddDays(7).ToUnixTimeMilliseconds(), pending.RunAtMs);

            await scheduler.DisposeAsync();
            scheduler = NewScheduler(source, schedulerSchema, () => nowMs);
            events = NewEvents(source, scheduler, eventsSchema);
            store = new AgentMissionStore(source, agentsSchema, scheduler);
            expiryJobs = new AgentMissionExpiryJobs(store, scheduler, events, mailbox);
            expiryJobs.Register();
            await expiryJobs.RestoreAsync(_ => null);
            await events.PumpAsync();
            announcer.Dispose();

            var resumedSink = new Sink();
            var resumedSession = new ClientSession(resumedSink) { UserId = 7, CharacterId = Pilot };
            sessions.Enter(Pilot, resumedSession);
            announcer = new AgentMissionAnnouncer(store, sessions);
            nowMs = Start.AddDays(7).AddMilliseconds(1).ToUnixTimeMilliseconds();

            Assert.Equal(1, await scheduler.RunDueAsync());
            Assert.Equal(1, (await events.PumpAsync()).Delivered);
            Assert.Equal(accepted ? AgentMissionState.Failed : AgentMissionState.Allocated, (await store.ReadAsync(Pilot, Agent))!.State);
            var failures = await new AgentMissionStore(source, agentsSchema).ReadFailedAsync(Pilot);
            if (accepted) Assert.Equal(5001, Assert.Single(failures).MissionId);
            else Assert.Empty(failures);
            Assert.Empty(await scheduler.ListAsync(AgentMissionStore.ExpiryJobKind, "pending"));

            var expected = ClientNotification.Build(7, resumedSession.NodeId, "OnAgentMissionChange", "clientID",
                [new PyStr("offer_expired"), new PyInt(Agent)], 0);
            Assert.Equal(MarshalCodec.Encode(expected), MarshalCodec.Encode(Assert.Single(resumedSink.Packets)));

            await scheduler.RunDueAsync();
            await events.PumpAsync();
            var delivery = Assert.Single(deliveries);
            Assert.Equal(Pilot, delivery.Recipient);
            Assert.Equal(new PyInt(accepted ? 72 : 71), delivery.Args[1]);
            Assert.Equal(new PyInt(Agent), delivery.Args[2]);
            var data = Assert.IsType<PyDict>(delivery.Args[4]);
            var keys = data.Entries.Select(entry => Assert.IsType<PyStr>(entry.Key).Value).Order();
            Assert.Equal(accepted ? new[] { "agentID", "missionName" } : new[] { "body", "header" }, keys);
            var box = await mailStore.ReadGroupEntityAsync("notifications", "boxes",
                Pilot.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Single(Assert.IsType<JsonObject>(box!["byID"]));
        }
        finally
        {
            announcer?.Dispose();
            if (scheduler is not null) await scheduler.DisposeAsync();
            await using (var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {agentsSchema} CASCADE; DROP SCHEMA IF EXISTS {schedulerSchema} CASCADE; DROP SCHEMA IF EXISTS {eventsSchema} CASCADE; DROP SCHEMA IF EXISTS {mailSchema} CASCADE"))
                await drop.ExecuteNonQueryAsync();
            await source.DisposeAsync();
        }
    }

    private static DurableScheduler NewScheduler(NpgsqlDataSource source, string schema, Func<long> now) =>
        new(source, now, new SchedulerOptions { MaxPollMs = 50 }, schema);

    private static EventBus NewEvents(NpgsqlDataSource source, DurableScheduler scheduler, string schema) =>
        new(source, scheduler, schema: schema);

    private static async Task OfferThroughRegisteredServiceAsync(
        AgentMissionStore store,
        DurableScheduler scheduler,
        ClientSession session,
        Sink sink,
        Func<long> now,
        bool accept)
    {
        var agent = new AgentMissionAgentData(
            AgentId: Agent, AgentTypeId: 2, DivisionId: 22, Level: 1, StationId: 60000001,
            CorporationId: Corporation, IsLocatorAgent: false, IsInSpace: false, CareerId: null,
            ImportantMission: false, MissionKind: "courier", MissionTypeLabel: "courier", SpecialityId: null,
            StationTypeId: null, BloodlineId: null, SolarSystemId: 30000001, DungeonId: null,
            SpawnPointId: null, TypeId: null);
        var dialogue = new AgentDialogueSources(
            store,
            (_, _, _, _, _) => ValueTask.FromResult(new AgentStandings(10, 10, 10)),
            (_, _, _) => ValueTask.FromResult(0),
            _ => Faction,
            (_, _, _) => ValueTask.FromResult<AgentMissionContent?>(
                new AgentMissionContent(5001, 9100, "", "courier", false)),
            () => DateTimeOffset.FromUnixTimeMilliseconds(now()),
            OnMissionTurnIn: async (characterId, agentId, ct) =>
                await store.CompleteAsync(characterId, agentId, DateTimeOffset.FromUnixTimeMilliseconds(now()),
                    $"expiry-dispatch-turnin:{characterId}:{agentId}", ct) is not null ? 0L : null);
        var service = new AgentMissionService(
            (_, _) => ValueTask.FromResult<JsonObject?>(null),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()),
            (_, _) => ValueTask.FromResult<JsonArray?>(null),
            rpcCallbacks: new AgentMissionRpcCallbacks(ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([agent])),
            dialogue: dialogue);
        var registry = new ServiceRegistry();
        registry.Register(service);
        var dispatcher = new PacketDispatcher(registry, now);

        Assert.True(await dispatcher.DispatchAsync(Request(1, "agentMgr", new PyInt(1), "MachoBindObject",
            new PyTuple([new PyInt(Agent)]), PyNone.Instance), session));
        var binding = Assert.IsType<PyTuple>(ResponseResult(sink.Packets.Last()));
        var oid = BoundObjects.ExtractName(Assert.IsType<PySubStruct>(binding.Items[0]))!;
        Assert.True(await dispatcher.DispatchAsync(Request(2, null, new PyStr(oid), "DoAction", PyNone.Instance), session));
        Assert.True(await dispatcher.DispatchAsync(Request(3, null, new PyStr(oid), "DoAction",
            new PyInt(AgentDialogueToken.Request)), session));
        Assert.Equal(AgentMissionState.Offered, (await store.ReadAsync(Pilot, Agent))!.State);
        if (accept)
        {
            Assert.True(await dispatcher.DispatchAsync(Request(4, null, new PyStr(oid), "DoAction",
                new PyInt(AgentDialogueToken.Accept)), session));
            Assert.Equal(AgentMissionState.Accepted, (await store.ReadAsync(Pilot, Agent))!.State);
        }
        Assert.Single(await scheduler.ListAsync(AgentMissionStore.ExpiryJobKind, "pending"));
    }

    private static PyValue Request(long callId, string? service, PyValue remoteObject, string method, params PyValue[] args)
    {
        var body = new PyTuple([remoteObject, new PyStr(method), new PyTuple(args), PyNone.Instance]);
        var payload = new PyTuple([new PyTuple([PyBool.True, new PySubStream(body)])]);
        var source = new MachoAddress(AddressKind.Client, CallId: new PyInt(callId), ClientId: new PyInt(42));
        var destination = new MachoAddress(AddressKind.Node, Service: service, CallId: new PyInt(callId), NodeId: new PyInt(MachoMessage.ProxyNodeId));
        return new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"), new PyTuple([
            new PyInt(MachoMessage.CallReq), source.Encode(), destination.Encode(), new PyInt(7), payload, new PyDict([]),
            PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
            PyNone.Instance, PyNone.Instance,
        ]));
    }

    private static PyValue ResponseResult(PyValue response)
    {
        var packet = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(response).Args).Items;
        Assert.Equal(MachoMessage.CallRsp, ((PyInt)packet[0]).Value);
        return Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(packet[4]).Items[0]).Decoded!;
    }
}
