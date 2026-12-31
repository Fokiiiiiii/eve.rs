using Eve.Agents;
using Eve.Data;
using Eve.Events;
using Eve.GameStore;
using Eve.Host;
using Eve.Inventory;
using Eve.Marshal;
using Eve.ReadSide;
using Eve.Relations;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Corporations;
using Eve.Services.Core;
using Eve.Ships;
using Eve.Wallet;
using Eve.Universe;
using Eve.Sde;
using System.Text.Json;
using Npgsql;

namespace Eve.Host.Tests;

/// <summary>The completion of a mission and its standing writes are one transaction: the composition's own path, not a copy of it.</summary>
public class MissionCompletionTransactionTests
{
    private const long Pilot = 90000101;
    private const long Agent = 3008416;
    private const long Corporation = 1000002;
    private const int Datacore = 30755;
    private static readonly DateTimeOffset Start = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly AgentMissionContent Kill = new(MissionId: 5101, NameId: 9100, Title: "", MissionTypeLabel: "kill", Important: false);
    private static readonly MissionStandingGain[] Gains = [new(Agent, 0.028, true), new(Corporation, 0.055, true)];

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string[] _schemas;

        private Fixture(NpgsqlDataSource source, string[] schemas, DurableScheduler scheduler, EventBus bus, DurableScheduler otherScheduler,
            EventBus otherBus, string missingRelationsSchema)
        {
            Source = source;
            Events = bus;
            Scheduler = scheduler;
            Store = new AgentMissionStore(source, schemas[3]);
            Relations = new RelationStore(source, scheduler, bus, schemas[2]);
            Loyalty = new LoyaltyPointStore(source, schemas[5]);
            MissingRelations = new RelationStore(source, otherScheduler, otherBus, missingRelationsSchema);
            _schemas = [.. schemas, "mo_" + missingRelationsSchema[4..], missingRelationsSchema];
        }

        public NpgsqlDataSource Source { get; }
        public EventBus Events { get; }
        public DurableScheduler Scheduler { get; }
        public string EventsSchema => _schemas[1];
        public string SchedulerSchema => _schemas[0];
        public AgentMissionStore Store { get; }
        public PgItemStore Items { get; set; } = default!;
        public Eve.Agents.StorylineCounters Counters { get; set; } = default!;

        /// <summary>Puts items of the type into the pilot's hangar (a station of the agent).</summary>
        public async Task GrantAsync(int typeId, long quantity, string? customInfo = null)
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Items.CreateAsync(connection, transaction, new NewItem(typeId, Pilot, 60015249, ItemFlags.Hangar, quantity, CustomInfo: customInfo));
            await transaction.CommitAsync();
        }
        public RelationStore Relations { get; }
        public string RelationSchema => _schemas[2];
        public LoyaltyPointStore Loyalty { get; }
        public string LoyaltySchema => _schemas[5];
        /// <summary>A relation store on a schema that does not exist: its first standing read fails inside the completion's transaction.</summary>
        public RelationStore MissingRelations { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            var id = Guid.NewGuid().ToString("N")[..12];
            string[] schemas = ["msch_" + id, "mevt_" + id, "mrel_" + id, "magt_" + id, "mitm_" + id, "mwal_" + id];
            await DurableScheduler.MigrateAsync(source, schemas[0]);
            await EventBus.MigrateAsync(source, schemas[1]);
            await RelationStore.MigrateAsync(source, schemas[2]);
            await AgentMissionStore.MigrateAsync(source, schemas[3]);
            await PgItemStore.MigrateAsync(source, schemas[4]);
            await PgWalletStore.MigrateAsync(source, schemas[5]);
            var scheduler = new DurableScheduler(source, () => Start.ToUnixTimeMilliseconds(), new SchedulerOptions { Concurrency = 1 }, schemas[0]);
            var bus = new EventBus(source, scheduler, null, schemas[1]);
            // a relation store registers its jobs on its scheduler, so the store on the missing schema has a scheduler and a bus of its own
            var otherScheduler = new DurableScheduler(source, () => Start.ToUnixTimeMilliseconds(), new SchedulerOptions { Concurrency = 1 }, "mo_" + id);
            var otherBus = new EventBus(source, otherScheduler, null, "mob_" + id);
            var fixture = new Fixture(source, schemas, scheduler, bus, otherScheduler, otherBus, "mis_" + id) { Items = new PgItemStore(source, schemas[4]), Counters = new Eve.Agents.StorylineCounters(source, schemas[3]) };
            await fixture.Store.OfferAsync(Pilot, Agent, Kill, Start, "offer:x6");
            await fixture.Store.AcceptAsync(Pilot, Agent, Start, "accept:x6");
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var schema in _schemas)
            {
                await using var command = Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
            await Source.DisposeAsync();
        }
    }

    [PgFact]
    public async Task Season_selection_and_mission_rewards_survive_retries_and_reopening_the_store()
    {
        await using var fixture = await Fixture.CreateAsync();
        var schema = "season_" + Guid.NewGuid().ToString("N");
        await using var gifts = new PersistenceStore(fixture.Source, schema);
        try
        {
            await gifts.EnsureSchemaAsync();
            await using var owner = await OwnerSession.StartAsync(gifts, PersistenceRoles.World, schema);
            var runtime = new PersistenceNewEdenStoreRuntime(fixture.Source, gifts, owner.Fence,
                null!, null!, null!, null!, null!, null!, () => Start.ToUnixTimeMilliseconds(), null!, (_, _, _) => { });
            PersistenceNewEdenStoreRuntime.SeasonStore Open() => new(fixture.Source,
                new AgentMissionStore(fixture.Source, fixture.Store.Schema), runtime);
            var seasons = Open();
            var now = Start.ToFileTime();
            var choice = new MissionSeason(900129, now - 1, now + 100, now);
            Assert.Equal(choice, await seasons.SelectAsync(Pilot, choice, default));
            Assert.Null(await Open().SelectAsync(Pilot, choice with { SeasonId = 900130 }, default));

            for (var i = 1; i <= 3; i++)
            {
                var agent = Agent + i;
                await fixture.Store.OfferAsync(Pilot, agent, Kill with { MissionTypeLabel = "UI/Agents/MissionTypes/Encounter" },
                    Start, $"offer:season:{i}");
                await fixture.Store.AcceptAsync(Pilot, agent, Start, $"accept:season:{i}");
                Task<long?> Deliver() => CharacterServicesComposition.CompleteInTransactionAsync(
                    fixture.Source, fixture.Store, fixture.Relations, fixture.Items, Pilot, agent, Start,
                    $"complete:season:{i}", [], [], default, seasonCompletion: async (connection, transaction, token) =>
                    {
                        var advanced = await seasons.CompleteInAsync(connection, transaction, Pilot, agent, choice, now, token);
                        Assert.Equal(i, advanced?.Count);
                        return null;
                    });
                Assert.NotNull(await Deliver());
                Assert.Null(await Deliver());
            }

            var ore = new OreMinedEvent(Pilot, 0, 30004967, 123, 456, 789, 0, MiningSource.Drone,
                1228, "ore", 199999, 100, 0);
            await using (var connection = await fixture.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var mined = await seasons.MineInAsync(connection, transaction, choice, ore, now, 500004, 0.15m, default);
                Assert.Equal(29999.85m, mined?.Volume);
                await transaction.CommitAsync();
            }
            Assert.Equal(29999.85m, (await Open().ReadAsync(Pilot, choice.Start, choice.End, default))?.Volume);
            var claims = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                seasons.ClaimAsync(Pilot, 35, choice, 93000000, false, now, default)));
            Assert.Single(claims.OfType<SeasonClaim>());
            var reopened = Open();
            var advanced = await reopened.ReadAsync(Pilot, choice.Start, choice.End, default);
            Assert.Equal(50, advanced?.Points);
            Assert.Equal(29999.85m, advanced?.Volume);
            Assert.True((await reopened.ClaimAsync(Pilot, 35, choice, 0, true, now, default))!.Granted);
            Assert.False((await Open().ClaimAsync(Pilot, 35, choice, 0, true, now, default))!.Granted);
            Assert.Null(await Open().ReadAsync(Pilot + 1, choice.Start, choice.End, default));
            var tokens = Assert.IsType<PyList>(await runtime.GetRedeemTokensAsync(35, default));
            var ids = tokens.Items.Select(item => Assert.IsType<PyInt>(Assert.IsType<PyDict>(item).Entries
                .Single(pair => pair.Key is PyStr { Value: "typeID" }).Value).Value);
            Assert.Equal(new long[] { 92181, 92391 }, ids.Order());
        }
        finally
        {
            await using var drop = fixture.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Epic_container_delivery_rejects_wrong_or_short_cargo_and_commits_once()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long agent = 3019358;
        const long shipId = 123;
        const long containerId = 456;
        const int antibiotics = 43;
        var store = fixture.Store;
        var delivery = new MissionContainerDelivery(30783, antibiotics, 1, false);
        await store.OfferAsync(Pilot, agent, new AgentMissionContent(14128, 0, "Rendering Assistance", "kill", false),
            Start, "offer:epic-delivery");
        await store.AcceptAsync(Pilot, agent, Start, "accept:epic-delivery");
        await store.MarkObjectiveCompletedAsync(Pilot, agent, Start, "old-dungeon-clear");
        var old = (await store.ReadAsync(Pilot, agent))!;
        Assert.True(old.ObjectiveCompleted);

        long cargoId;
        long wrongId;
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await store.BindDungeonAsync(connection, transaction, old, 77, default, containerId));
            cargoId = await fixture.Items.CreateAsync(connection, transaction, new NewItem(antibiotics, Pilot, shipId, ItemFlags.Cargo, 3));
            wrongId = await fixture.Items.CreateAsync(connection, transaction, new NewItem(Datacore, Pilot, shipId, ItemFlags.Cargo, 3));
            await transaction.CommitAsync();
        }
        var mission = (await store.ReadAsync(Pilot, agent))!;
        Assert.False(mission.ObjectiveCompleted);

        async Task<AgentMissionChange?> Deliver(long[] ids, long? count, bool commit)
        {
            await using var connection = await fixture.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var result = await CharacterServicesComposition.ConsumeEpicCargoInAsync(fixture.Items, store, connection, transaction,
                mission, delivery, shipId, containerId, ids, count, Start, default);
            if (commit && result is not null) await transaction.CommitAsync();
            return result?.Change;
        }

        Assert.Null(await Deliver([wrongId], null, true));
        Assert.Null(await Deliver([cargoId, wrongId], null, true));
        Assert.Null(await Deliver([cargoId], 0, true));
        Assert.Null(await Deliver([], null, true));
        Assert.NotNull(await Deliver([cargoId], 1, false));
        Assert.False((await store.ReadAsync(Pilot, agent))!.ContainerDelivered);
        Assert.Equal(3L, (await fixture.Items.GetAsync(cargoId))!.Quantity);

        var deliveries = await Task.WhenAll(Deliver([cargoId], null, true), Deliver([cargoId], null, true));
        Assert.Single(deliveries.OfType<AgentMissionChange>());
        var reopened = new AgentMissionStore(fixture.Source, store.Schema);
        var ready = (await reopened.ReadAsync(Pilot, agent))!;
        Assert.True(ready.ContainerDelivered);
        Assert.True(ready.ObjectiveCompleted);
        Assert.Equal(2L, (await fixture.Items.GetAsync(cargoId))!.Quantity);
        Assert.Equal(3L, (await fixture.Items.GetAsync(wrongId))!.Quantity);

        var wallet = new WalletTransactions(fixture.Source, fixture.LoyaltySchema);
        var account = new WalletAccount(Pilot);
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallet.EnsureAsync(connection, transaction, Pilot);
            await transaction.CommitAsync();
        }
        var balance = await wallet.AccountBalanceAsync(account);
        Assert.Equal(0m, balance);
        const decimal reward = 100000m;
        Task<long?> TurnIn(AgentMissionRecord expected) => CharacterServicesComposition.CompleteInTransactionAsync(
            fixture.Source, reopened, fixture.Relations, fixture.Items,
            Pilot, agent, Start, "complete:epic-delivery", [], [], default, deliveredMission: expected,
            walletRewards: [new MissionWalletReward(reward, Corporation, 33, "Rendering Assistance", "wallet:epic-delivery")],
            settleWalletRewards: async (connection, transaction, rewards, token) =>
            {
                foreach (var entry in rewards)
                    await wallet.AdjustAsync(connection, transaction, Pilot, entry.Amount, entry.CounterpartyId, entry.RefTypeId,
                        entry.Reason, Start.ToUnixTimeMilliseconds(), entry.OperationKey, token);
            });
        Assert.Null(await TurnIn(ready with { AcceptedAt = Start.AddMilliseconds(-1) }));
        Assert.NotNull(await TurnIn(ready));
        Assert.Null(await TurnIn(ready));
        Assert.Equal(reward, await wallet.AccountBalanceAsync(account));
    }

    [PgFact]
    public async Task Level_two_combat_standings_are_saved_for_all_three_owners_before_the_notification()
    {
        await using var fixture = await Fixture.CreateAsync();
        var mission = new MissionStatic(Kill.MissionId, "Encounter", true, null, null, null, null,
            new MissionStaticKill(10, null, 0, null), null, null, null, 0, [], new Dictionary<string, string>(), 0);
        const long faction = 500001;
        var agent = new AgentMissionAgentData(Agent, 2, 24, 2, null, Corporation, false, false, null, false,
            "encounter", "", null, null, null, null, null, null, null, FactionId: faction);
        var gains = AgentMissionStandingRules.PreviewGainsFor(mission, agent, null, 2, socialLevel: 3);
        (long Owner, double Standing)[] expected = [(Agent, 0.161), (Corporation, 0.290), (faction, 0.012)];
        var notifications = 0;

        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations,
            fixture.Items, Pilot, Agent, Start.AddMinutes(1), "complete:combat-standing", gains, [], default,
            afterStandingCommit: async modifications =>
            {
                notifications++;
                var rows = Assert.IsType<PyList>(modifications);
                Assert.Equal(expected.Length, rows.Items.Count);
                foreach (var (value, entry) in rows.Items.Zip(expected))
                {
                    var row = Assert.IsType<PyList>(value);
                    Assert.Equal(5, row.Items.Count);
                    Assert.Equal(new PyInt(entry.Owner), row.Items[0]);
                    Assert.Equal(new PyInt(Pilot), row.Items[1]);
                    Assert.Equal(entry.Standing / 10, Assert.IsType<PyReal>(row.Items[2]).Value, 10);
                }
                foreach (var (owner, standing) in expected)
                    Assert.Equal(standing, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, owner, Pilot, 0), 10);
                Assert.Equal(AgentMissionState.Completed, (await fixture.Store.ReadAsync(Pilot, Agent))!.State);
            }));
        Assert.Equal(1, notifications);
    }

    [PgFact]
    public async Task Level_one_standing_rewards_commit_agent_corporation_and_derived_faction_history()
    {
        await using var fixture = await Fixture.CreateAsync();
        var mission = new MissionStatic(Kill.MissionId, "Delivery", true, null, null, null, null, null,
            new MissionStaticCourier(34, 1, false), null, null, 0, [], new Dictionary<string, string>(), 0);
        const long faction = 500001;
        var agent = new AgentMissionAgentData(Agent, 2, 22, 1, null, Corporation, false, false, null, false,
            "courier", "", null, null, null, null, null, null, null, FactionId: faction);
        var gains = AgentMissionStandingRules.PreviewGainsFor(mission, agent, null, 1);
        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations,
            fixture.Items, Pilot, Agent, Start.AddMinutes(1), "complete:level-one", gains, [], default));
        Assert.Equal(0.1, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Agent, Pilot, 0), 10);
        Assert.Equal(0.18, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Corporation, Pilot, 0), 10);
        Assert.Equal(0.007, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, faction, Pilot, 0), 10);
        var history = Assert.Single(await fixture.Relations.HistoryAsync(RelationKinds.Standing.Name, faction, Pilot));
        using var reason = System.Text.Json.JsonDocument.Parse(history.Reason!);
        Assert.Equal(82, reason.RootElement.GetProperty("eventTypeID").GetInt32());
        Assert.Equal(Corporation, reason.RootElement.GetProperty("int_1").GetInt64());
        Assert.Equal(new PyReal(0.01), KeyValField(Assert.Single((await StandingTransactionsAsync(fixture)).Items), "modification"));
    }

    [Theory]
    [InlineData(0.010, -0.001, 0)]
    [InlineData(0.009, -0.001, -0.001)]
    [InlineData(4, 0.0008, 4.005)]
    public void Standing_notification_reconstructs_the_rounded_value(double previous, double amount, double expected)
    {
        var saved = new MissionStandingGain(Agent, amount, true).ResultingStanding(previous);
        var raw = StandingSetNotification.RawChange(previous, saved);
        var scaled = previous / 10d;
        var clientValue = raw < 0
            ? 10d * (scaled + (1d + scaled) * raw)
            : 10d * (1d - (1d - scaled) * (1d - raw));

        Assert.Equal(expected, saved);
        Assert.Equal(saved, clientValue, 12);
        Assert.Equal(Math.Sign(saved), Math.Sign(clientValue));
    }

    [PgFact]
    public async Task An_active_expert_system_unlocks_level_two_agents_until_expiry()
    {
        await using var fixture = await Fixture.CreateAsync();
        var schema = "standing_skills_" + Guid.NewGuid().ToString("N")[..12];
        await Eve.Skills.PgSkillStore.MigrateAsync(fixture.Source, schema);
        try
        {
            const long faction = 500001;
            const int expertType = 100001;
            var clock = Start.ToUnixTimeMilliseconds();
            var skillStore = new Eve.Skills.PgSkillStore(fixture.Source, schema);
            var experts = new Eve.Skills.PgExpertSystemStore(fixture.Source, schema);
            var catalog = new Eve.Skills.ExpertSystemCatalog(3, 30,
                [new(expertType, "Standing skills", 1, false, false, [new(AgentAccessRule.ConnectionsSkill, 4)])]);
            var expertSystems = new Eve.Skills.ExpertSystems(catalog, experts, () => clock);
            var expires = clock + Eve.Skills.ExpertSystemRules.Day;
            var standings = new AgentStandings(0, 0, 0);
            async Task<bool> CanUse(Eve.Skills.ExpertSystems? active)
            {
                var levels = await Eve.Skills.ExpertSystems.EffectiveLevelsAsync(skillStore, active, Pilot,
                    AgentAccessRule.BonusSkills(standings, faction), default);
                return AgentAccessRule.CanUse(2, AgentMissionKindRules.TypeBasicAgent, standings, faction, levels.GetValueOrDefault);
            }

            await using (var connection = await fixture.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await skillStore.GrantAsync(connection, transaction, Pilot, [new(AgentAccessRule.ConnectionsSkill, 1, 250)]);
                await experts.UpsertAsync(connection, transaction, new(Pilot, expertType, clock, expires, null, "test", clock));
                await transaction.CommitAsync();
            }
            Assert.False(await CanUse(null));
            Assert.True(await CanUse(expertSystems));
            clock = expires;
            Assert.False(await CanUse(expertSystems));
        }
        finally
        {
            await using var drop = fixture.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Sixteenth_completion_issues_one_level_matched_storyline_and_replays_after_restart()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long faction = 500003;
        const long nearAgent = 3008501;
        const long farAgent = 3008502;
        const int sourceSystem = 30000001;
        const int otherSystem = 30000002;
        var sourceAgent = new AgentMissionAgentData(Agent, 2, 24, 4, 60000001, Corporation, false, false, null,
            false, "encounter", "", null, null, null, sourceSystem, null, null, null, BaseLocationId: 60000001);
        var near = new AgentMissionAgentData(nearAgent, AgentMissionKindRules.TypeStorylineMissionAgent, 22, 1, 60000002,
            Corporation, false, false, null, true, "storyline", "", null, null, null, sourceSystem, null, null, null,
            BaseLocationId: 60000002);
        var far = near with { AgentId = farAgent, SolarSystemId = otherSystem, BaseLocationId = 60000003 };
        var agents = new Dictionary<long, AgentMissionAgentData> { [Agent] = sourceAgent, [nearAgent] = near, [farAgent] = far };
        var factions = new Dictionary<long, long> { [Corporation] = faction };
        var levels = MissionLevelTags.FromJson("""
            {"schema":"eve.rs.mission-level-tags.v1","tags":[
              {"missionID":9601,"level":4,"provenance":"client","confidence":"high"},
              {"missionID":9602,"level":1,"provenance":"client","confidence":"high"}]}
            """, "fixture");
        using var mission = JsonDocument.Parse("""
            {"name":{"en":"Storyline"},"nameID":1250,"courierMission":{"objectiveTypeID":34,"objectiveQuantity":1},
             "missionRewards":{"reward":{"rewardTypeID":29,"rewardQuantity":150000}}}
            """);
        var catalog = MissionStaticCatalog.FromRows(3405148,
            [new SdeRow(9601, mission.RootElement.Clone()), new SdeRow(9602, mission.RootElement.Clone())], [], levels: levels);
        var store = new AgentMissionStore(fixture.Source, fixture.Store.Schema, events: fixture.Events);
        var counters = fixture.Counters;
        var offers = new StorylineOffers(store, counters, catalog, id => id is 9601 or 9602, factions);
        var graph = new StargateGraph([(sourceSystem, otherSystem), (otherSystem, sourceSystem)]);
        Task<AgentMissionRewards> Quote(long characterId, long agentId, AgentMissionContent content, CancellationToken token) =>
            Task.FromResult(new AgentMissionRewards(29, 150000, null, 0, null, 0));
        var deliveries = new List<AgentMissionChange>();
        void Register(EventBus bus, DurableScheduler scheduler)
        {
            StorylineMilestones.Register(bus, scheduler, store, counters, offers, catalog, agents, factions, id => id is 9601 or 9602,
                () => graph, _ => 0.7m, () => Start.AddMinutes(1), Quote);
            bus.Subscribe("test.storyline-offer", [AgentMissionStore.OfferedTopic], (context, _) =>
            {
                if (context.Event.Payload<AgentMissionChange>() is { AgentId: nearAgent } offer) deliveries.Add(offer);
                return Task.CompletedTask;
            });
        }
        Register(fixture.Events, fixture.Scheduler);
        await fixture.Events.PumpAsync();
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            for (var i = 0; i < 15; i++) await counters.IncrementAsync(connection, transaction, Pilot, faction, 4);
            await transaction.CommitAsync();
        }
        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, store, fixture.Relations,
            fixture.Items, Pilot, Agent, Start.AddMinutes(1), "storyline:completion", [], [], default,
            counters: counters, counted: (faction, 4)));
        await fixture.Events.PumpAsync();
        var offered = (await store.ReadAsync(Pilot, nearAgent))!;
        Assert.Equal((AgentMissionState.Offered, 9601L, 150000m),
            (offered.State, offered.Content.MissionId, offered.Content.Rewards!.RewardQuantity));
        Assert.Null(await store.ReadAsync(Pilot, farAgent));
        Assert.Empty(deliveries);

        await using var scheduler = new DurableScheduler(fixture.Source, () => Start.AddMinutes(1).ToUnixTimeMilliseconds(), schema: fixture.SchedulerSchema);
        var restarted = new EventBus(fixture.Source, scheduler, schema: fixture.EventsSchema);
        Register(restarted, scheduler);
        await restarted.PumpAsync();
        await restarted.PumpAsync();
        Assert.Single(deliveries);
        Assert.Equal(9601, (await new AgentMissionStore(fixture.Source, fixture.Store.Schema).ReadAsync(Pilot, nearAgent))!.Content.MissionId);
    }

    [PgFact]
    public async Task Storyline_retry_survives_restart_until_an_agent_is_available()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long faction = 500003;
        const long storylineAgent = 3008501;
        const int system = 30000001;
        var sourceAgent = new AgentMissionAgentData(Agent, 2, 24, 4, 60000001, Corporation, false, false, null,
            false, "encounter", "", null, null, null, system, null, null, null, BaseLocationId: 60000001);
        var target = new AgentMissionAgentData(storylineAgent, AgentMissionKindRules.TypeStorylineMissionAgent, 22, 1, 60000002,
            Corporation, false, false, null, true, "storyline", "", null, null, null, system, null, null, null,
            BaseLocationId: 60000002);
        var agents = new Dictionary<long, AgentMissionAgentData> { [Agent] = sourceAgent, [storylineAgent] = target };
        var factions = new Dictionary<long, long> { [Corporation] = faction };
        var levels = MissionLevelTags.FromJson("""
            {"schema":"eve.rs.mission-level-tags.v1","tags":[
              {"missionID":9601,"level":4,"provenance":"client","confidence":"high"},
              {"missionID":9602,"level":1,"provenance":"client","confidence":"high"}]}
            """, "fixture");
        using var mission = JsonDocument.Parse("""
            {"name":{"en":"Storyline"},"nameID":1250,"courierMission":{"objectiveTypeID":34,"objectiveQuantity":1},
             "missionRewards":{"reward":{"rewardTypeID":29,"rewardQuantity":150000}}}
            """);
        var catalog = MissionStaticCatalog.FromRows(3405148,
            [new SdeRow(9601, mission.RootElement.Clone()), new SdeRow(9602, mission.RootElement.Clone())], [], levels: levels);
        var store = new AgentMissionStore(fixture.Source, fixture.Store.Schema, events: fixture.Events);
        var offers = new StorylineOffers(store, fixture.Counters, catalog, id => id is 9601 or 9602, factions);
        var graph = new StargateGraph([]);
        long clock = Start.AddMinutes(1).ToUnixTimeMilliseconds();
        Task<AgentMissionRewards> Quote(long characterId, long agentId, AgentMissionContent content, CancellationToken token) =>
            Task.FromResult(new AgentMissionRewards(29, 150000, null, 0, null, 0));
        void Register(EventBus bus, DurableScheduler scheduler) =>
            StorylineMilestones.Register(bus, scheduler, store, fixture.Counters, offers, catalog, agents, factions,
                id => id is 9601 or 9602, () => graph, _ => 0.7m, () => DateTimeOffset.FromUnixTimeMilliseconds(clock), Quote);
        await using var firstScheduler = new DurableScheduler(fixture.Source, () => clock, schema: fixture.SchedulerSchema);
        Register(fixture.Events, firstScheduler);
        await fixture.Events.PumpAsync();
        await store.OfferAsync(Pilot, storylineAgent, new AgentMissionContent(9602, 1250, "", "storyline", true), Start, "busy:offer");
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            for (var i = 0; i < 15; i++) await fixture.Counters.IncrementAsync(connection, transaction, Pilot, faction, 4);
            await transaction.CommitAsync();
        }
        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, store, fixture.Relations,
            fixture.Items, Pilot, Agent, Start.AddMinutes(1), "retry:completion", [], [], default,
            counters: fixture.Counters, counted: (faction, 4)));
        await fixture.Events.PumpAsync();
        Assert.Single(await firstScheduler.ListAsync(StorylineMilestones.RetryKind, "pending"));
        clock = Start.AddMinutes(2).ToUnixTimeMilliseconds();
        await store.OfferAsync(Pilot, Agent, Kill, Start.AddMinutes(2), "retry:second-offer");
        await store.AcceptAsync(Pilot, Agent, Start.AddMinutes(2), "retry:second-accept");
        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, store, fixture.Relations,
            fixture.Items, Pilot, Agent, Start.AddMinutes(2), "retry:second-completion", [], [], default,
            counters: fixture.Counters, counted: (faction, 4)));
        await fixture.Events.PumpAsync();
        Assert.Single(await firstScheduler.ListAsync(StorylineMilestones.RetryKind, "pending"));

        await using var restartedScheduler = new DurableScheduler(fixture.Source, () => clock, schema: fixture.SchedulerSchema);
        var restartedEvents = new EventBus(fixture.Source, restartedScheduler, schema: fixture.EventsSchema);
        Register(restartedEvents, restartedScheduler);
        for (var i = 0; i < 10; i++)
        {
            clock += 60_000;
            Assert.Equal(1, await restartedScheduler.RunDueAsync());
            Assert.Single(await restartedScheduler.ListAsync(StorylineMilestones.RetryKind, "pending"));
        }
        await store.RemoveOfferAsync(Pilot, storylineAgent, DateTimeOffset.FromUnixTimeMilliseconds(clock));
        clock += 60_000;
        Assert.Equal(1, await restartedScheduler.RunDueAsync());
        Assert.Empty(await restartedScheduler.ListAsync(StorylineMilestones.RetryKind, "pending"));
        var offer = (await new AgentMissionStore(fixture.Source, fixture.Store.Schema).ReadAsync(Pilot, storylineAgent))!;
        Assert.Equal((AgentMissionState.Offered, 9601L), (offer.State, offer.Content.MissionId));
        await restartedEvents.PumpAsync();
        await restartedEvents.PumpAsync();
        Assert.Equal(9601, (await store.ReadAsync(Pilot, storylineAgent))!.Content.MissionId);
    }

    [PgFact]
    public async Task Former_mission_cargo_cleanup_replays_after_restart_and_a_new_offer()
    {
        await VerifyCargoCleanupAsync(expires: false);
        await VerifyCargoCleanupAsync(expires: true);
    }

    private static async Task VerifyCargoCleanupAsync(bool expires)
    {
        await using var fixture = await Fixture.CreateAsync();
        var changes = new List<ItemChanged>();
        Task Cleanup(AgentMissionRecord record, CancellationToken token) =>
            CharacterServicesComposition.TakeCargoAsync(fixture.Source, fixture.Items, record.CharacterId,
                MissionCourierRules.CargoTag(record), Datacore, token, changes.Add);
        CharacterServicesComposition.RegisterMissionQuitCleanup(fixture.Events, Cleanup);
        await fixture.Events.PumpAsync();
        var store = new AgentMissionStore(fixture.Source, fixture.Store.Schema, events: fixture.Events);
        var agent = Agent + 1;
        var content = new AgentMissionContent(9401, 0, "Courier", "courier", false, ExpirationMinutes: 30);
        await store.OfferAsync(Pilot, agent, content, Start, "cleanup:offer");
        await store.AcceptAsync(Pilot, agent, Start, "cleanup:accept");
        var record = (await store.ReadAsync(Pilot, agent))!;
        var tag = MissionCourierRules.CargoTag(record);
        await fixture.GrantAsync(Datacore, 3, tag);
        await fixture.GrantAsync(Datacore, 7, "unrelated");
        if (expires)
            await store.ExpireDueAsync(Start.AddMinutes(30));
        else
            await store.QuitAsync(Pilot, agent, Start.AddMinutes(1), "cleanup:quit");
        await store.OfferAsync(Pilot, agent, content with { MissionId = 9402 }, Start.AddMinutes(31), "cleanup:next");

        await using var scheduler = new DurableScheduler(fixture.Source, () => Start.ToUnixTimeMilliseconds(), schema: fixture.SchedulerSchema);
        var restarted = new EventBus(fixture.Source, scheduler, schema: fixture.EventsSchema);
        CharacterServicesComposition.RegisterMissionQuitCleanup(restarted, Cleanup);
        await restarted.PumpAsync();
        await restarted.PumpAsync();
        var items = (await fixture.Items.OwnedByAsync(Pilot)).Where(item => item.TypeId == Datacore).ToArray();
        Assert.Equal("unrelated", Assert.Single(items).CustomInfo);
        Assert.Equal(7, items[0].Quantity);
        Assert.Single(changes);
        Assert.Equal(9402, (await store.ReadAsync(Pilot, agent))!.Content.MissionId);
    }

    [PgFact]
    public async Task Turn_in_at_or_after_deadline_cannot_pay_and_records_failure()
    {
        await using var fixture = await Fixture.CreateAsync();
        foreach (var (offset, character, agent) in new[] { (-1, Pilot + 1, Agent + 1), (0, Pilot + 2, Agent + 2), (1, Pilot + 3, Agent + 3) })
        {
            var content = Kill with { MissionId = Kill.MissionId + offset + 2, ExpirationMinutes = 30 };
            await fixture.Store.OfferAsync(character, agent, content, Start, $"offer:{character}");
            await fixture.Store.AcceptAsync(character, agent, Start, $"accept:{character}");
            var rewards = 0;
            var gains = new[] { new MissionStandingGain(agent, 0.01, true) };
            var result = await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations,
                fixture.Items, character, agent, Start.AddMinutes(30).AddMilliseconds(offset), $"complete:{character}", gains, [], default,
                walletRewards: [new MissionWalletReward(100, Corporation, 1, "", $"reward:{character}")],
                settleWalletRewards: (_, _, _, _) => { rewards++; return Task.CompletedTask; });
            var record = (await new AgentMissionStore(fixture.Source, fixture.Store.Schema).ReadAsync(character, agent))!;
            if (offset < 0)
            {
                Assert.NotNull(result);
                Assert.Equal(1, rewards);
                Assert.Equal(AgentMissionState.Completed, record.State);
                Assert.Equal(0.1, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, agent, character, 0), 10);
            }
            else
            {
                Assert.Null(result);
                Assert.Equal(0, rewards);
                Assert.Equal(AgentMissionState.Failed, record.State);
                Assert.True(await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, agent, character, 0) <= 0);
                Assert.Equal(content.MissionId, Assert.Single(await fixture.Store.ReadFailedAsync(character)).MissionId);
            }
        }
    }

    [PgFact]
    public async Task A_completion_and_its_standing_writes_are_committed_together()
    {
        await using var fixture = await Fixture.CreateAsync();

        var done = await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:x6", Gains, [], CancellationToken.None);

        Assert.NotNull(done);
        Assert.Equal(AgentMissionState.Completed, (await fixture.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Equal(0.28, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Agent, Pilot, 0), 10);
        Assert.Equal(0.55, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Corporation, Pilot, 0), 10);
    }

    [PgFact]
    public async Task Concurrent_couriers_with_the_same_template_keep_separate_cargo_through_quit_and_delivery()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long station = 60015249;
        await fixture.Store.OfferAsync(Pilot, Agent + 1, Kill, Start, "second-offer");
        await fixture.Store.AcceptAsync(Pilot, Agent + 1, Start, "second-accept");
        var first = MissionCourierRules.CargoTag((await fixture.Store.ReadAsync(Pilot, Agent))!);
        var second = MissionCourierRules.CargoTag((await fixture.Store.ReadAsync(Pilot, Agent + 1))!);
        var notices = new System.Collections.Concurrent.ConcurrentQueue<ItemChanged>();
        Task Grant(string tag) => CharacterServicesComposition.GrantCargoAsync(fixture.Source, fixture.Items, Pilot,
            tag, Datacore, 2, false, station, CancellationToken.None, notices.Enqueue);

        await Task.WhenAll(Grant(first), Grant(second), Grant(first));
        var cargo = await fixture.Items.OwnedByAsync(Pilot);
        Assert.Equal(2, cargo.Count);
        Assert.Equal(cargo.OrderBy(item => item.Id), notices.Select(change => change.After).OrderBy(item => item.Id));
        Assert.All(notices, change => Assert.Equal((0L, 0, 0L),
            (change.PreviousLocationId, change.PreviousFlag, change.PreviousQuantity)));
        notices.Clear();
        await fixture.Store.QuitAsync(Pilot, Agent, Start, "quit-first");
        await CharacterServicesComposition.TakeCargoAsync(fixture.Source, fixture.Items, Pilot, first, Datacore, CancellationToken.None, notices.Enqueue);
        var quit = Assert.Single(notices);
        Assert.Equal(Assert.Single(cargo, item => item.CustomInfo == first).Id, quit.After.Id);
        Assert.Equal((station, ItemFlags.Hangar, 2L, CharacterShips.JunkLocation),
            (quit.PreviousLocationId, quit.PreviousFlag, quit.PreviousQuantity, quit.After.LocationId));
        notices.Clear();
        Assert.Equal(second, Assert.Single(await fixture.Items.OwnedByAsync(Pilot)).CustomInfo);
        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations,
            fixture.Items, Pilot, Agent + 1, Start, "deliver", [], [(Datacore, 2, second)], CancellationToken.None,
            deliveryStationId: station, afterItemCommit: notices.Enqueue));
        Assert.Empty(await fixture.Items.OwnedByAsync(Pilot));
        var delivered = Assert.Single(notices);
        Assert.Equal(Assert.Single(cargo, item => item.CustomInfo == second).Id, delivered.After.Id);
        Assert.Equal(CharacterShips.JunkLocation, delivered.After.LocationId);
    }

    [PgFact]
    public async Task Fetch_turn_in_requires_local_items_and_grants_the_item_reward_once_after_commit()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long station = 60015249;
        await fixture.GrantAsync(Datacore, 3);
        var original = Assert.Single(await fixture.Items.OwnedByAsync(Pilot));
        var notices = new List<ItemChanged>();
        var order = new List<string>();
        fixture.Store.Committed += change => order.Add(change.Action);
        Task<long?> TurnIn(long destination) => CharacterServicesComposition.CompleteInTransactionAsync(
            fixture.Source, fixture.Store, fixture.Relations, fixture.Items, Pilot, Agent, Start, "claim", [],
            [(Datacore, 2, null)], CancellationToken.None, deliveryStationId: destination,
            afterWalletCommit: () => order.Add("wallet"),
            itemRewards: [new MissionItemReward(34, 3, station)], afterItemCommit: change =>
            {
                order.Add("inventory");
                notices.Add(change);
            });

        Assert.Null(await TurnIn(station + 1));
        Assert.Empty(notices);
        Assert.NotNull(await TurnIn(station));
        Assert.Null(await TurnIn(station));
        var remaining = await fixture.Items.OwnedByAsync(Pilot);
        var reward = Assert.Single(remaining, item => item.TypeId == 34);
        Assert.Equal(original with { Quantity = 1 }, Assert.Single(remaining, item => item.Id == original.Id));
        Assert.Equal((34, 3L, station, ItemFlags.Hangar), (reward.TypeId, reward.Quantity, reward.LocationId, reward.Flag));
        Assert.Equal([new ItemChanged(original with { Quantity = 1 }, station, ItemFlags.Hangar, 3),
            new ItemChanged(reward, 0, 0, 0)], notices);
        Assert.Equal(["wallet", "completed", "inventory", "inventory"], order);
    }

    [PgFact]
    public async Task Concurrent_mission_completions_apply_diminishing_gain_to_the_latest_standing()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long otherAgent = 3008417;
        await fixture.Store.OfferAsync(Pilot, otherAgent, Kill, Start, "offer:standing-race");
        await fixture.Store.AcceptAsync(Pilot, otherAgent, Start, "accept:standing-race");
        await fixture.Relations.SetAsync(RelationKinds.Standing.Name, Agent, Pilot, 5.0, "seed");

        var completions = await Task.WhenAll(
            CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
                Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:standing-race-a", [new(Agent, 0.028, true)], [], CancellationToken.None),
            CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
                Pilot, otherAgent, Start + TimeSpan.FromHours(1), "complete:standing-race-b", [new(Agent, 0.028, true)], [], CancellationToken.None));

        Assert.All(completions, done => Assert.NotNull(done));
        Assert.Equal(5.276, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Agent, Pilot, 0), 10);
    }

    [PgFact]
    public async Task Standing_at_the_cap_and_zero_rewards_write_no_history_or_notification()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long otherAgent = 3008417;
        await fixture.Store.OfferAsync(Pilot, otherAgent, Kill, Start, "offer:standing-zero");
        await fixture.Store.AcceptAsync(Pilot, otherAgent, Start, "accept:standing-zero");
        await fixture.Relations.SetAsync(RelationKinds.Standing.Name, Agent, Pilot, 10, "seed");
        var notifications = 0;

        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:standing-cap", [new(Agent, 0.028, true, "Mission at the cap")], [], CancellationToken.None,
            afterStandingCommit: _ => { notifications++; return Task.CompletedTask; }));
        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, otherAgent, Start + TimeSpan.FromHours(1), "complete:standing-zero", [new(Agent, 0, true)], [], CancellationToken.None,
            afterStandingCommit: _ => { notifications++; return Task.CompletedTask; }));

        Assert.Empty((await StandingTransactionsAsync(fixture)).Items);
        Assert.Single(await fixture.Relations.HistoryAsync(RelationKinds.Standing.Name, Agent, Pilot));
        Assert.Equal(10, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Agent, Pilot, 0), 10);
        Assert.Equal(0, notifications);
    }

    [PgFact]
    public async Task Mission_standing_history_is_returned_after_reopening_the_read_side()
    {
        await using var fixture = await Fixture.CreateAsync();
        var eventTime = Start + TimeSpan.FromHours(1);
        const string message = "The completed mission";

        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, eventTime, "complete:standing-history", [new(Agent, 0.028, true, message)], [], CancellationToken.None));

        var transaction = Assert.Single((await StandingTransactionsAsync(fixture)).Items);
        Assert.Equal(new PyInt(73), KeyValField(transaction, "eventTypeID"));
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(eventTime.ToUnixTimeMilliseconds())), KeyValField(transaction, "eventDateTime"));
        Assert.Equal(0.028, Assert.IsType<PyReal>(KeyValField(transaction, "modification")).Value, 10);
        Assert.Equal(new PyInt(Agent), KeyValField(transaction, "fromID"));
        Assert.Equal(new PyInt(Pilot), KeyValField(transaction, "toID"));
        Assert.Equal(message, Assert.IsType<PyWString>(KeyValField(transaction, "msg")).Value);
        Assert.Same(PyNone.Instance, KeyValField(transaction, "int_1"));
        Assert.Same(PyNone.Instance, KeyValField(transaction, "int_2"));
        Assert.Same(PyNone.Instance, KeyValField(transaction, "int_3"));
    }

    [PgFact]
    public async Task Standing_notification_is_sent_after_commit_once_with_the_client_row_shape()
    {
        await using var fixture = await Fixture.CreateAsync();
        var order = new List<string>();
        PyValue? payload = null;
        fixture.Store.Committed += _ => order.Add("mission");
        async Task StandingNotification(PyValue modifications)
        {
            Assert.Equal(0.28, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Agent, Pilot, 0), 10);
            payload = modifications;
            order.Add("standing");
        }

        Assert.NotNull(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:standing-notify", [new(Agent, 0.028, true)], [], CancellationToken.None,
            afterStandingCommit: StandingNotification));
        Assert.Null(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:standing-notify-retry", [new(Agent, 0.028, true)], [], CancellationToken.None,
            afterStandingCommit: StandingNotification));

        Assert.Equal(["standing", "mission"], order);
        var row = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyList>(payload).Items));
        Assert.Equal(5, row.Items.Count);
        Assert.Equal(new PyInt(Agent), row.Items[0]);
        Assert.Equal(new PyInt(Pilot), row.Items[1]);
        Assert.Equal(0.028, Assert.IsType<PyReal>(row.Items[2]).Value, 12);
        Assert.Equal(new PyInt(-10), row.Items[3]);
        Assert.Equal(new PyInt(10), row.Items[4]);
        Assert.Single((await StandingTransactionsAsync(fixture)).Items);
    }

    [PgFact]
    public async Task Completion_dialogue_displays_the_committed_loyalty_award_after_corporation_tax()
    {
        await using var fixture = await Fixture.CreateAsync();
        var completedAt = Start.AddMinutes(1);
        await fixture.Store.MarkObjectiveCompletedAsync(Pilot, Agent, completedAt, "objective:lp");
        var agent = new AgentMissionAgentData(Agent, 2, 24, 2, null, Corporation, false, false, null, false,
            "encounter", "", null, null, null, null, null, null, null);
        var dialogue = new AgentDialogueMachine(new AgentDialogueSources(
            fixture.Store, (_, _, _, _, _) => ValueTask.FromResult(new AgentStandings(10, 10, 10)),
            (_, _, _) => ValueTask.FromResult(0), _ => 0,
            (_, _, _) => ValueTask.FromResult<AgentMissionContent?>(null), () => completedAt,
            OnMissionTurnIn: async (characterId, agentId, token) =>
                await CharacterServicesComposition.CompleteInTransactionAsync(
                    fixture.Source, fixture.Store, fixture.Relations, fixture.Items, characterId, agentId, completedAt,
                    "complete:lp", Gains, [], token, loyalty: fixture.Loyalty, loyaltyAmount: 100,
                    issuerCorporationId: Corporation, taxCorporationId: 90000202, loyaltyTaxRate: 0.2m)));

        var reply = await dialogue.DoActionAsync(Pilot, agent, new PyInt(AgentDialogueToken.CompleteReady), true, default);
        Assert.Equal(PyBool.True, reply.LastActionInfo.Entries.Single(entry => entry.Key is PyStr { Value: "missionCompleted" }).Value);
        var paid = reply.LastActionInfo.Entries.Single(entry => entry.Key is PyStr { Value: "loyaltyPoints" }).Value;
        Assert.Equal(Py.Number(80L), paid);
        Assert.Equal([new LoyaltyPointBalance(Corporation, 80)], await fixture.Loyalty.ReadAsync(new LoyaltyHolder(LoyaltyHolderKind.Character, Pilot)));
        Assert.Equal([new LoyaltyPointBalance(Corporation, 20)], await fixture.Loyalty.ReadAsync(new LoyaltyHolder(LoyaltyHolderKind.Corporation, 90000202)));
        Assert.Equal(AgentMissionState.Completed, (await fixture.Store.ReadAsync(Pilot, Agent))!.State);

        var replay = await dialogue.DoActionAsync(Pilot, agent, new PyInt(AgentDialogueToken.CompleteReady), true, default);
        Assert.Equal(Py.Number(0L), replay.LastActionInfo.Entries.Single(entry => entry.Key is PyStr { Value: "loyaltyPoints" }).Value);
        Assert.Null(await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, completedAt, "complete:lp", Gains, [], CancellationToken.None,
            loyalty: fixture.Loyalty, loyaltyAmount: 100, issuerCorporationId: Corporation, taxCorporationId: 90000202, loyaltyTaxRate: 0.2m));
        var reopenedLoyalty = new LoyaltyPointStore(fixture.Source, fixture.LoyaltySchema);
        Assert.Equal([new LoyaltyPointBalance(Corporation, 80)], await reopenedLoyalty.ReadAsync(new LoyaltyHolder(LoyaltyHolderKind.Character, Pilot)));
    }

    [PgFact]
    public async Task Concurrent_mission_completions_serialize_credits_to_the_same_lp_balance()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long otherAgent = 3008417;
        await fixture.Store.OfferAsync(Pilot, otherAgent, Kill, Start, "offer:lp-race");
        await fixture.Store.AcceptAsync(Pilot, otherAgent, Start, "accept:lp-race");

        var completions = await Task.WhenAll(
            CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
                Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:lp-race-a", [], [], CancellationToken.None,
                loyalty: fixture.Loyalty, loyaltyAmount: 125, issuerCorporationId: Corporation),
            CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
                Pilot, otherAgent, Start + TimeSpan.FromHours(1), "complete:lp-race-b", [], [], CancellationToken.None,
                loyalty: fixture.Loyalty, loyaltyAmount: 125, issuerCorporationId: Corporation));

        Assert.All(completions, done => Assert.NotNull(done));
        Assert.Equal([new LoyaltyPointBalance(Corporation, 250)], await fixture.Loyalty.ReadAsync(new LoyaltyHolder(LoyaltyHolderKind.Character, Pilot)));
    }

    [PgFact]
    public async Task Mission_loyalty_reward_rolls_back_when_a_later_completion_write_fails()
    {
        await using var fixture = await Fixture.CreateAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store,
            fixture.MissingRelations, fixture.Items, Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:lp-rollback", Gains, [], CancellationToken.None,
            loyalty: fixture.Loyalty, loyaltyAmount: 100, issuerCorporationId: Corporation));

        Assert.Empty(await fixture.Loyalty.ReadAsync(new LoyaltyHolder(LoyaltyHolderKind.Character, Pilot)));
        Assert.Equal(AgentMissionState.Accepted, (await fixture.Store.ReadAsync(Pilot, Agent))!.State);
    }

    [PgFact]
    public async Task A_standing_write_that_fails_rolls_the_completion_back_and_the_mission_stays_accepted()
    {
        await using var fixture = await Fixture.CreateAsync();
        var notifications = 0;
        await fixture.GrantAsync(Datacore, 1);

        await Assert.ThrowsAnyAsync<Exception>(() => CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store,
            fixture.MissingRelations, fixture.Items, Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:x6-fail", Gains, [(Datacore, 1, null)], CancellationToken.None,
            afterStandingCommit: _ => { notifications++; return Task.CompletedTask; },
            itemRewards: [new MissionItemReward(34, 3, 60015249)], afterItemCommit: _ => notifications++));

        Assert.Equal(Datacore, Assert.Single(await fixture.Items.OwnedByAsync(Pilot)).TypeId);

        Assert.Equal(AgentMissionState.Accepted, (await fixture.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Empty(await fixture.Store.ReadCompletedAsync(Pilot));
        Assert.Equal(0, notifications);
        Assert.Equal(0.0, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Agent, Pilot, 0), 10);
    }

    [PgFact]
    public async Task A_completion_that_consumes_the_objective_item_takes_it_with_the_completion()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.GrantAsync(Datacore, 1);

        var done = await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:x8", Gains, [(Datacore, 1L, (string?)null)], CancellationToken.None);

        Assert.NotNull(done);
        Assert.Equal(AgentMissionState.Completed, (await fixture.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Empty(await fixture.Items.OwnedByAsync(Pilot));
    }

    [PgFact]
    public async Task Two_turn_ins_racing_for_one_item_consume_it_once()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long OtherAgent = 3008417;
        await fixture.Store.OfferAsync(Pilot, OtherAgent, Kill, Start, "offer:x9-race");
        await fixture.Store.AcceptAsync(Pilot, OtherAgent, Start, "accept:x9-race");
        await fixture.GrantAsync(Datacore, 1);

        var results = await Task.WhenAll(
            CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
                Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:x9-a", Gains, [(Datacore, 1L, (string?)null)], CancellationToken.None),
            CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
                Pilot, OtherAgent, Start + TimeSpan.FromHours(1), "complete:x9-b", Gains, [(Datacore, 1L, (string?)null)], CancellationToken.None));

        Assert.Equal(1, results.Count(done => done.HasValue));
        Assert.Empty(await fixture.Items.OwnedByAsync(Pilot));
    }

    [PgFact]
    public async Task A_counted_completion_adds_one_to_its_faction_and_level_and_an_uncounted_one_adds_nothing()
    {
        await using var fixture = await Fixture.CreateAsync();

        var done = await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:x15", Gains, [], CancellationToken.None, fixture.Counters, (500003L, 4L));

        Assert.NotNull(done);
        Assert.Equal((1L, 0L), await fixture.Counters.ReadAsync(Pilot, 500003L, 4L));
        Assert.Equal((0L, 0L), await fixture.Counters.ReadAsync(Pilot, 500003L, 3L));
    }

    [PgFact]
    public async Task A_courier_consumption_takes_only_the_tagged_stack_and_leaves_the_pilots_own_stacks()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.GrantAsync(Datacore, 1, "courier:9401");
        await fixture.GrantAsync(Datacore, 1);

        var done = await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:x12", Gains, [(Datacore, 1L, "courier:9401")], CancellationToken.None);

        Assert.NotNull(done);
        var left = Assert.Single(await fixture.Items.OwnedByAsync(Pilot));
        Assert.Null(left.CustomInfo);
    }

    [PgFact]
    public async Task A_courier_consumption_with_only_the_pilots_own_stacks_is_refused_and_writes_nothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.GrantAsync(Datacore, 1);

        var done = await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:x12-own", Gains, [(Datacore, 1L, "courier:9401")], CancellationToken.None);

        Assert.Null(done);
        Assert.Equal(AgentMissionState.Accepted, (await fixture.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Single(await fixture.Items.OwnedByAsync(Pilot));
    }

    [PgFact]
    public async Task A_completion_with_the_objective_item_short_is_refused_and_writes_nothing()
    {
        await using var fixture = await Fixture.CreateAsync();

        var done = await CharacterServicesComposition.CompleteInTransactionAsync(fixture.Source, fixture.Store, fixture.Relations, fixture.Items,
            Pilot, Agent, Start + TimeSpan.FromHours(1), "complete:x8-short", Gains, [(Datacore, 1L, (string?)null)], CancellationToken.None);

        Assert.Null(done);
        Assert.Equal(AgentMissionState.Accepted, (await fixture.Store.ReadAsync(Pilot, Agent))!.State);
        Assert.Equal(0.0, await fixture.Relations.ValueAsync(RelationKinds.Standing.Name, Agent, Pilot, 0), 10);
    }

    [PgFact]
    public async Task History_decodes_legacy_slash_and_contraband_rows_and_omits_zero_changes()
    {
        await using var fixture = await Fixture.CreateAsync();
        const long faction = 500001;
        const int system = 30000142;
        var kind = RelationKinds.Standing.Name;
        await fixture.Relations.SetAsync(kind, faction, Pilot, 2.5, "GM /setstanding 2.50");
        await fixture.Relations.SetAsync(kind, faction, Pilot, 0.5,
            $$"""{"eventTypeID":126,"int_1":{{system}},"int_2":null,"int_3":2}""");
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await fixture.Relations.SetAsync(connection, transaction, kind, faction, Pilot, 0.5,
                """{"eventTypeID":73}""", recordHistoryWhenUnchanged: true);
            await transaction.CommitAsync();
        }

        var rows = (await StandingTransactionsAsync(fixture, faction)).Items;
        Assert.Equal(2, rows.Count);
        Assert.Equal(new PyInt(126), KeyValField(rows[0], "eventTypeID"));
        Assert.Equal(new PyInt(faction), KeyValField(rows[0], "int_1"));
        Assert.Equal(new PyInt(system), KeyValField(rows[0], "int_2"));
        Assert.Equal(new PyReal(-0.2), KeyValField(rows[0], "modification"));
        Assert.Equal(new PyInt(84), KeyValField(rows[1], "eventTypeID"));
        Assert.Equal(new PyInt(faction), KeyValField(rows[1], "int_1"));
        Assert.Equal(new PyReal(0.25), KeyValField(rows[1], "modification"));
    }

    private static async Task<PyList> StandingTransactionsAsync(Fixture fixture, long from = Agent)
    {
        var readSide = new Eve.ReadSide.ReadSide(fixture.Source, new Dictionary<string, string> { ["relations"] = fixture.RelationSchema });
        var service = new StandingMgrService(readSide, null!, () => Start.ToUnixTimeMilliseconds());
        return Assert.IsType<PyList>(await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "GetStandingTransactions",
            Args = [new PyLong(from), new PyLong(Pilot)],
            Session = new ClientSession { CharacterId = Pilot },
        }));
    }

    private static PyValue KeyValField(PyValue value, string name)
    {
        var dictionary = Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args);
        return dictionary.Entries.Single(entry => Assert.IsType<PyStr>(entry.Key).Value == name).Value;
    }
}
