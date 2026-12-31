using System.Text;
using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Data;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Npgsql;

namespace Eve.Services.Core.Tests;

public class AgentDialogueTests
{
    private const long Pilot = 140000021;
    private const long Agent = 3008416;
    private const long Corporation = 1000001;
    private const long Faction = 500003;
    private static readonly DateTimeOffset Start = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly AgentMissionContent Courier = new(5001, 9100, "", "courier", false);

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly string _schema = "dlg_" + Guid.NewGuid().ToString("N")[..12];
        private readonly NpgsqlDataSource _source;
        public DateTimeOffset Now { get; set; } = Start;
        public AgentStandings Standings { get; set; } = new(0, 0, 0);
        public AgentMissionContent? Pool { get; set; }
        public long? MissionMessageId { get; set; }
        public int TurnIns { get; private set; }
        public AgentMissionStore Store { get; }

        public async Task<bool> DeclineAsync(long pilot, DateTimeOffset at, string reference, CancellationToken token)
        {
            await using var connection = await _source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            var decline = await Store.DeclineInAsync(connection, transaction, pilot, Agent, at, reference, token);
            await transaction.CommitAsync(token);
            return decline!.Penalized;
        }

        private World(NpgsqlDataSource source)
        {
            _source = source;
            Store = new AgentMissionStore(source, _schema);
        }

        public static async Task<World> CreateAsync()
        {
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            return new World(source);
        }

        public async Task MigrateAsync()
        {
            await AgentMissionStore.MigrateAsync(_source, _schema);
        }

        public AgentDialogueSources Sources() => new(
            Store,
            (_, _, _, _, _) => ValueTask.FromResult(Standings),
            (_, _, _) => ValueTask.FromResult(0),
            _ => Faction,
            (_, _, _) => ValueTask.FromResult(Pool),
            () => Now,
            ReadMissionMessageId: (_, key) => key is ClientMissionMessages.OfferedAgentSaysKey or ClientMissionMessages.BriefingKey
                ? MissionMessageId
                : null,
            OnMissionTurnIn: async (characterId, agentId, cancellationToken) =>
            {
                TurnIns++;
                return await Store.CompleteAsync(characterId, agentId, Now,
                    $"dialogue-turnin:{characterId}:{agentId}:{Now.ToUnixTimeMilliseconds()}", cancellationToken) is not null ? 0L : null;
            });

        public async ValueTask DisposeAsync()
        {
            await using (var drop = _source.CreateCommand($"DROP SCHEMA IF EXISTS {_schema} CASCADE"))
            {
                await drop.ExecuteNonQueryAsync();
            }
            await _source.DisposeAsync();
        }
    }

    private static AgentMissionAgentData Basic(long level = 1, long type = 2) => new(
        AgentId: Agent, AgentTypeId: type, DivisionId: 22, Level: level, StationId: 60000001, CorporationId: Corporation,
        IsLocatorAgent: false, IsInSpace: false, CareerId: null, ImportantMission: false, MissionKind: "courier",
        MissionTypeLabel: "courier", SpecialityId: null, StationTypeId: null, BloodlineId: null, SolarSystemId: 30000001,
        DungeonId: null, SpawnPointId: null, TypeId: null);

    private static PyValue Button(long id) => new PyInt(id);

    /// <summary>The user error's text: the payload is marshalled, and the message is in it.</summary>
    private static string Info(Exception exception) => exception is MachoWrappedException wrapped
        ? Encoding.UTF8.GetString(MarshalCodec.Encode(wrapped.Error.Payload))
        : exception.ToString();

    private static PyTuple SaysOf(AgentDialogueReply reply) =>
        Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(reply.ToWire()).Items[0]).Items[0] is PyTuple says ? says : throw new InvalidOperationException("no agent line");

    private static (long ActionId, int ButtonType)[] Pairs(params (long ActionId, int ButtonType)[] pairs) => pairs;

    private static AgentDialogueMachine Machine(World world) => new(world.Sources());

    [AgentsPgFact]
    public async Task Level_one_mission_greeting_does_not_read_standings_or_social_skills()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        world.Pool = Courier;
        var machine = new AgentDialogueMachine(world.Sources() with
        {
            ReadStandings = (_, _, _, _, _) => throw new InvalidOperationException("Standing lookup"),
            ReadSkillLevel = (_, _, _) => throw new InvalidOperationException("Skill lookup"),
        });

        var reply = await machine.DoActionAsync(Pilot, Basic(), PyNone.Instance, true, CancellationToken.None);

        Assert.Contains(reply.Actions, action => action.ButtonType == AgentDialogueButton.RequestMission);
    }

    [AgentsPgFact]
    public async Task The_first_contact_greets_and_asks_for_a_mission_only_when_one_can_be_offered()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        var machine = Machine(world);

        var none = await machine.DoActionAsync(Pilot, Basic(), PyNone.Instance, false, default);
        world.Pool = Courier;
        var offered = await machine.DoActionAsync(Pilot, Basic(), PyNone.Instance, false, default);

        Assert.Empty(none.Actions);
        Assert.Equal(Pairs((AgentDialogueToken.Request, AgentDialogueButton.RequestMission)), offered.Actions.ToArray());
        var parts = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(offered.ToWire()).Items[0]);
        var says = Assert.IsType<PyTuple>(parts.Items[0]);
        var message = Assert.IsType<PyTuple>(says.Items[0]);
        Assert.Equal(AgentDialogueMachine.GreetingLabel, ((PyStr)message.Items[0]).Value);
        Assert.Null(await world.Store.ReadAsync(Pilot, Agent));
    }

    [AgentsPgFact]
    public async Task The_captured_courier_accept_flow_offers_remote_quit_and_requires_confirmation()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        world.Pool = Courier;
        world.MissionMessageId = 9100;
        var machine = Machine(world);

        static IReadOnlyList<PyValue> WireActions(AgentDialogueReply reply)
        {
            var wire = Assert.IsType<PyTuple>(MarshalCodec.Decode(MarshalCodec.Encode(reply.ToWire())));
            var conversation = Assert.IsType<PyTuple>(wire.Items[0]);
            return Assert.IsType<PyList>(conversation.Items[1]).Items;
        }

        var requested = await machine.DoActionAsync(Pilot, Basic(), Button(376), false, default);
        Assert.Equal(new PyValue[] { Py.Tuple(Button(377),Button(3)), Py.Tuple(Button(378),Button(9)),
            Py.Tuple(Button(379),Button(10)) }, WireActions(requested));
        Assert.Equal(AgentMissionState.Offered, (await world.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Equal(new PyTuple([new PyInt(9100), new PyInt(Courier.MissionId)]), requested.AgentSays);

        var deferred = await machine.DoActionAsync(Pilot, Basic(), Button(AgentDialogueToken.Defer), false, default);
        Assert.Equal(requested.Actions.ToArray(), deferred.Actions.ToArray());
        Assert.Equal(requested.AgentSays, deferred.AgentSays);
        Assert.Equal(AgentMissionState.Offered, (await world.Store.ReadAsync(Pilot, Agent))!.State);

        var accepted = await machine.DoActionAsync(Pilot, Basic(), Button(377), false, default);
        Assert.Equal(new PyValue[] { Py.Tuple(Button(380),Button(6)), Py.Tuple(Button(381),Button(11)) },
            WireActions(accepted));
        Assert.Equal(PyBool.False, accepted.LastActionInfo.Entries.Single(entry => entry.Key is PyStr { Value: "missionCompleted" }).Value);
        Assert.Equal(PyBool.False, accepted.LastActionInfo.Entries.Single(entry => entry.Key is PyStr { Value: "missionQuit" }).Value);
        Assert.Equal(PyBool.False, accepted.LastActionInfo.Entries.Single(entry => entry.Key is PyStr { Value: "missionDeclined" }).Value);
        Assert.Equal(AgentMissionState.Accepted, (await world.Store.ReadAsync(Pilot, Agent))!.State);

        // The client can send Complete after a direct Accept response, but an incomplete objective cannot settle.
        var prematureTurnIn = await machine.DoActionAsync(Pilot, Basic(), Button(AgentDialogueToken.Complete), true, default);
        Assert.Equal(AgentMissionState.Accepted, (await world.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Equal(0, world.TurnIns);
        Assert.Contains((AgentDialogueToken.CompleteReady, AgentDialogueButton.Complete), prematureTurnIn.Actions);

        var away = await machine.DoActionAsync(Pilot, Basic(), PyNone.Instance, false, default);
        Assert.Equal(new PyValue[] { Py.Tuple(Button(383),Button(11)) }, WireActions(away));

        var shown = await machine.DoActionAsync(Pilot, Basic(), PyNone.Instance, true, default);
        Assert.Equal(Pairs(
            (AgentDialogueToken.CompleteReady, AgentDialogueButton.Complete),
            (AgentDialogueToken.QuitReady, AgentDialogueButton.Quit)), shown.Actions.ToArray());
        // Quit asks the client first (YesNo); a yes quits the mission.
        var directPrompt = await machine.StepAsync(Pilot, Basic(), Button(381), false, default);
        Assert.Equal("YesNo", directPrompt.Prompt!.Method);
        var kept = (await directPrompt.Prompt.Then(PyBool.False)).Reply!;
        Assert.Equal(WireActions(away), WireActions(kept));
        var asked = await machine.StepAsync(Pilot, Basic(), Button(383), false, default);
        Assert.Equal("YesNo", asked.Prompt!.Method);
        Assert.Equal(AgentMissionState.Accepted, (await world.Store.ReadAsync(Pilot, Agent))!.State);
        var quit = Assert.IsType<AgentDialogueStep>(await asked.Prompt.Then(PyBool.True)).Reply!;
        Assert.Equal(AgentMissionState.Quit, (await world.Store.ReadAsync(Pilot, Agent))!.State);
        var quitInfo = quit.LastActionInfo;
        Assert.Equal(PyBool.True, quitInfo.Entries.Single(entry => entry.Key is PyStr { Value: "missionQuit" }).Value);
    }

    [AgentsPgFact]
    public async Task A_courier_conversation_reopens_with_complete_at_the_dropoff_and_quit_at_any_location()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        const long dropoff = 60000010;
        var hasCargo = false;
        var attempts = 0;
        var machine = new AgentDialogueMachine(world.Sources() with
        {
            CourierTurnInStation = _ => dropoff,
            OnCourierTurnIn = async (record, station, token) =>
            {
                Assert.Equal(dropoff, station);
                attempts++;
                return hasCargo && await world.Store.CompleteAsync(record.CharacterId, record.AgentId, Start,
                    "courier:delivery", token) is not null ? 0L : null;
            },
        });
        await world.Store.OfferAsync(Pilot, Agent, Courier, Start, "courier:offer");
        await world.Store.AcceptAsync(Pilot, Agent, Start, "courier:accept");

        var atAgent = (await machine.StepAsync(Pilot, Basic(), PyNone.Instance, true, default, 60000001)).Reply!;
        Assert.Equal(Pairs((AgentDialogueToken.QuitReady, AgentDialogueButton.Quit)), atAgent.Actions.ToArray());
        var away = (await machine.StepAsync(Pilot, Basic(), Button(AgentDialogueToken.CompleteReady), false, default, dropoff + 1)).Reply!;
        Assert.Equal(Pairs((AgentDialogueToken.QuitReady, AgentDialogueButton.Quit)), away.Actions.ToArray());
        Assert.Equal(0, attempts);

        var atDropoff = (await machine.StepAsync(Pilot, Basic(), PyNone.Instance, false, default, dropoff)).Reply!;
        Assert.Equal(Pairs((AgentDialogueToken.CompleteReady, AgentDialogueButton.Complete),
            (AgentDialogueToken.QuitReady, AgentDialogueButton.Quit)), atDropoff.Actions.ToArray());
        await machine.StepAsync(Pilot, Basic(), Button(AgentDialogueToken.CompleteReady), false, default, dropoff);
        Assert.Equal(1, attempts);
        Assert.Equal(AgentMissionState.Accepted, (await world.Store.ReadAsync(Pilot, Agent))!.State);
        hasCargo = true;
        await machine.StepAsync(Pilot, Basic(), Button(AgentDialogueToken.CompleteReady), false, default, dropoff);
        Assert.Equal(2, attempts);
        Assert.Equal(AgentMissionState.Completed, (await world.Store.ReadAsync(Pilot, Agent))!.State);
    }

    [AgentsPgFact]
    public async Task A_completed_objective_offers_turn_in_only_at_the_issuing_agent()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        var machine = Machine(world);
        await world.Store.OfferAsync(Pilot, Agent, Courier with { MissionTypeLabel = "encounter" }, Start, "offer:turnin");
        await world.Store.AcceptAsync(Pilot, Agent, Start, "accept:turnin");
        await world.Store.MarkObjectiveCompletedAsync(Pilot, Agent, Start, "objective:turnin");

        var away = await machine.DoActionAsync(Pilot, Basic(), PyNone.Instance, false, default);
        Assert.Empty(away.Actions);
        Assert.Equal(0, world.TurnIns);

        var atAgent = await machine.DoActionAsync(Pilot, Basic(), PyNone.Instance, true, default);
        Assert.Contains((AgentDialogueToken.CompleteReady, AgentDialogueButton.Complete), atAgent.Actions);
        var turnedIn = await machine.DoActionAsync(Pilot, Basic(), Button(AgentDialogueToken.CompleteReady), true, default);
        Assert.Equal(1, world.TurnIns);
        Assert.Equal(AgentMissionState.Completed, (await world.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Equal(PyBool.True, turnedIn.LastActionInfo.Entries.Single(entry => entry.Key is PyStr { Value: "missionCompleted" }).Value);
    }

    [AgentsPgFact]
    public async Task A_fetch_for_an_agent_in_space_is_turned_in_docked_at_the_agents_base_station()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        var machine = new AgentDialogueMachine(world.Sources() with { IsFetchMission = _ => true });
        await world.Store.OfferAsync(Pilot, Agent, Courier with { MissionTypeLabel = "encounter" }, Start, "offer:fetch");
        await world.Store.AcceptAsync(Pilot, Agent, Start, "accept:fetch");
        // the agent is in space, and the objective items were granted at its base station: the pilot docked there is not beside the agent
        var inSpace = Basic() with { IsInSpace = true, StationId = null, BaseLocationId = 60000001 };

        await machine.StepAsync(Pilot, inSpace, Button(AgentDialogueToken.CompleteReady), false, default, 60000002);
        Assert.Equal(0, world.TurnIns);

        var docked = (await machine.StepAsync(Pilot, inSpace, PyNone.Instance, false, default, 60000001)).Reply!;
        Assert.Contains((AgentDialogueToken.CompleteReady, AgentDialogueButton.Complete), docked.Actions);
        await machine.StepAsync(Pilot, inSpace, Button(AgentDialogueToken.CompleteReady), false, default, 60000001);
        Assert.Equal(1, world.TurnIns);
        Assert.Equal(AgentMissionState.Completed, (await world.Store.ReadAsync(Pilot, Agent))!.State);
    }

    [AgentsPgFact]
    public async Task A_no_to_the_quit_confirmation_keeps_the_mission()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        world.Pool = Courier;
        var machine = Machine(world);
        await machine.DoActionAsync(Pilot, Basic(), Button(AgentDialogueToken.Request), false, default);
        await machine.DoActionAsync(Pilot, Basic(), Button(AgentDialogueToken.Accept), false, default);

        var asked = await machine.StepAsync(Pilot, Basic(), Button(AgentDialogueToken.Quit), true, default);
        var kept = Assert.IsType<AgentDialogueStep>(await asked.Prompt!.Then(PyBool.False)).Reply!;

        Assert.Equal(AgentMissionState.Accepted, (await world.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Equal(Pairs(
            (AgentDialogueToken.CompleteReady, AgentDialogueButton.Complete),
            (AgentDialogueToken.QuitReady, AgentDialogueButton.Quit)), kept.Actions.ToArray());
    }

    [AgentsPgFact]
    public async Task Confirming_a_mission_action_at_expiry_does_not_turn_expiry_into_a_decline_or_quit()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        world.Pool = Courier with { ExpirationMinutes = 30 };
        var machine = Machine(world);
        foreach (var (pilot, button, state) in new[]
                 {
                     (Pilot, AgentDialogueToken.Decline, AgentMissionState.Offered),
                     (Pilot + 1, AgentDialogueToken.Quit, AgentMissionState.Accepted),
                 })
        {
            world.Now = Start;
            await machine.DoActionAsync(pilot, Basic(), Button(AgentDialogueToken.Request), false, default);
            if (state == AgentMissionState.Accepted)
                await machine.DoActionAsync(pilot, Basic(), Button(AgentDialogueToken.Accept), false, default);
            var pending = (await world.Store.ReadAsync(pilot, Agent))!;
            Assert.Equal(state, pending.State);
            var asked = await machine.StepAsync(pilot, Basic(), Button(button), true, default);
            world.Now = pending.ExpiresAt!.Value;
            await asked.Prompt!.Then(PyBool.True);
            Assert.Equal(state, (await world.Store.ReadAsync(pilot, Agent))!.State);
            await world.Store.ExpireDueAsync(world.Now);
            var expired = (await world.Store.ReadAsync(pilot, Agent))!;
            Assert.Equal(state == AgentMissionState.Offered ? AgentMissionState.Allocated : AgentMissionState.Failed, expired.State);
            Assert.Null(expired.DeclineUntil);
            Assert.Null(expired.QuitAt);
        }
    }

    [AgentsPgFact]
    public async Task A_decline_allows_a_new_offer_while_the_remaining_four_hour_warning_is_preserved()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        world.Pool = Courier;
        var machine = Machine(world);
        await machine.DoActionAsync(Pilot, Basic(), Button(AgentDialogueToken.Request), false, default);

        // Decline asks the client first (YesNo); the yes declines, and the four-hour replay starts from there.
        var asked = await machine.StepAsync(Pilot, Basic(), Button(AgentDialogueToken.Decline), false, default);
        Assert.Equal("YesNo", asked.Prompt!.Method);
        var declined = Assert.IsType<AgentDialogueStep>(await asked.Prompt.Then(PyBool.True)).Reply!;
        Assert.Contains((AgentDialogueToken.Request, AgentDialogueButton.RequestMission), declined.Actions);
        world.Now = Start + TimeSpan.FromHours(1);
        var during = await machine.DoActionAsync(Pilot, Basic(), Button(AgentDialogueToken.Request), false, default);

        Assert.Equal(Pairs(
            (AgentDialogueToken.Accept, AgentDialogueButton.Accept),
            (AgentDialogueToken.Decline, AgentDialogueButton.Decline),
            (AgentDialogueToken.Defer, AgentDialogueButton.Defer)), during.Actions.ToArray());
        Assert.Equal(AgentMissionState.Offered, (await world.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Equal(Start + AgentMissionStore.DeclineReplayDelay, (await world.Store.ReadAsync(Pilot, Agent))!.DeclineUntil);
    }

    [AgentsPgFact]
    public async Task The_decline_penalty_and_next_deadline_use_the_time_of_the_answer()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        var deadline = Start + AgentMissionStore.DeclineReplayDelay;
        bool? penalized = null;
        var machine = new AgentDialogueMachine(world.Sources() with
        {
            OnMissionDecline = async (pilot, _, at, reference, ct) =>
                { penalized = await world.DeclineAsync(pilot, at, reference, ct); },
        });
        foreach (var offset in new[] { -1, 1 })
        {
            var pilot = Pilot + offset;
            await world.Store.OfferAsync(pilot, Agent, Courier, Start, "offer:1");
            await world.Store.DeclineAsync(pilot, Agent, Start, "decline:1");
            world.Now = deadline.AddSeconds(-2);
            await world.Store.OfferAsync(pilot, Agent, Courier, world.Now, "offer:2");
            var prompt = await machine.StepAsync(pilot, Basic(), Button(AgentDialogueToken.Decline), false, default);
            world.Now = deadline.AddSeconds(offset);
            await prompt.Prompt!.Then(PyBool.True);
            Assert.Equal(offset < 0, penalized);
            Assert.Equal(world.Now + AgentMissionStore.DeclineReplayDelay, (await world.Store.ReadAsync(pilot, Agent))!.DeclineUntil);
        }
    }

    [AgentsPgFact]
    public async Task A_standing_below_the_level_is_refused_in_the_reference_text_and_a_research_agent_in_its_label()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        world.Pool = Courier;
        world.Standings = new AgentStandings(0, 0, 0);
        var machine = Machine(world);

        var basic = await machine.DoActionAsync(Pilot, Basic(level: 2), PyNone.Instance, false, default);
        var research = await machine.DoActionAsync(Pilot, Basic(level: 2, type: AgentAccessRule.ResearchAgentType), PyNone.Instance, false, default);

        Assert.Empty(basic.Actions);
        Assert.Empty(research.Actions);
        var basicMessage = Assert.IsType<PyStr>(SaysOf(basic).Items[0]);
        Assert.Equal(AgentDialogueMachine.TooLowStandingsText, basicMessage.Value);
        var researchMessage = Assert.IsType<PyTuple>(SaysOf(research).Items[0]);
        Assert.Equal(AgentDialogueMachine.ResearchTooLowLabel, ((PyStr)researchMessage.Items[0]).Value);
    }

    [AgentsPgFact]
    public async Task Research_and_locator_buttons_are_refused_by_name_and_change_nothing()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        world.Pool = Courier;
        var machine = Machine(world);

        foreach (var button in new long[] { AgentDialogueButton.StartResearch, AgentDialogueButton.LocateCharacter })
        {
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => machine.DoActionAsync(Pilot, Basic(), Button(button), false, default).AsTask());
            Assert.Contains("not available on this server yet", Info(refused));
        }
        Assert.Null(await world.Store.ReadAsync(Pilot, Agent));
    }

    [Fact]
    public async Task Binding_an_unknown_agent_returns_an_unavailable_conversation()
    {
        var service = new AgentMissionService(
            (_, _) => ValueTask.FromResult<JsonObject?>(null),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()),
            (_, _) => ValueTask.FromResult<JsonArray?>(null));
        var session = new ClientSession { CharacterId = Pilot };
        session.Set("charid", new PyInt(Pilot));

        var unknown = Assert.IsType<PyTuple>(await service.CallAsync(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = [new PyInt(3008999), new PyTuple([new PyStr("DoAction"), new PyTuple([]), PyNone.Instance])],
            Session = session, CallId = new PyInt(2), Kwargs = PyNone.Instance,
        }));
        Assert.IsType<PySubStruct>(unknown.Items[0]);
        var conversation = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(unknown.Items[1]).Items[0]);
        Assert.Equal(new PyTuple([new PyStr("This agent is unavailable right now."), PyNone.Instance]), conversation.Items[0]);
        Assert.Empty(Assert.IsType<PyList>(conversation.Items[1]).Items);
    }

    [AgentsPgFact]
    public async Task DoAction_on_a_bound_agent_persists_the_offer()
    {
        await using var world = await World.CreateAsync();
        await world.MigrateAsync();
        world.Pool = Courier;
        var service = new AgentMissionService(
            (_, _) => ValueTask.FromResult<JsonObject?>(null),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()),
            (_, _) => ValueTask.FromResult<JsonArray?>(null),
            (_, _, _) => true,
            new AgentMissionRpcCallbacks(ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([Basic()])),
            world.Sources());
        var sink = new Sink();
        var session = new ClientSession(sink) { UserId = 7, CharacterId = Pilot };
        session.Set("charid", new PyInt(Pilot));

        var bound = await service.CallAsync(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = [new PyInt(Agent), new PyTuple([new PyStr("DoAction"), new PyTuple([Button(AgentDialogueToken.Request)]), PyNone.Instance])],
            Session = session, CallId = new PyInt(1), Kwargs = PyNone.Instance,
        });
        var reply = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(bound).Items[1]);

        Assert.Equal(2, reply.Items.Count);
        Assert.Equal(AgentMissionState.Offered, (await world.Store.ReadAsync(Pilot, Agent))!.State);
    }
}
