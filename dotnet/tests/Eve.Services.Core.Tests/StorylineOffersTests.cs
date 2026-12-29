using System.Text.Json;
using Eve.Agents;
using Eve.Data;
using Eve.Sde;
using Npgsql;

namespace Eve.Services.Core.Tests;

/// <summary>
/// the pending count, and the acceptance marks it made.
/// </summary>
public class StorylineOffersTests
{
    private const long PilotDeclines = 90000301, PilotAccepts = 90000302;
    private const long StorylineAgent = 3008600, Corporation = 1000002, Faction = 500003, System = 30000001;
    private const int Level = 4;
    private static readonly DateTimeOffset Start = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private const string TradeStep = """
        {"_key": 9601, "name": {"en": "Storyline Trade"}, "nameID": 1250, "hasStandingRewards": false,
         "courierMission": {"objectiveTypeID": 30755, "objectiveQuantity": 1, "objectiveSingleton": 0},
         "missionRewards": {"reward": {"rewardTypeID": 29, "rewardQuantity": 150000}}}
        """;

    [Fact]
    public void A_trade_sequel_requires_the_previous_episode_of_its_own_series()
    {
        static SdeRow Row(long id, string title) => new(id,
            JsonDocument.Parse(TradeStep.Replace("Storyline Trade", title, StringComparison.Ordinal)).RootElement.Clone());
        var catalog = MissionStaticCatalog.FromRows(3405148,
            [Row(1, "Survey - Delivery (2 of 3)"), Row(2, "Survey - Supplies (1 of 3)"),
             Row(3, "Recovery - Supplies (1 of 3)"), Row(4, "Collection")], []);
        var pool = StorylineOffers.TradePool(catalog, id => id is 1 or 4);
        Assert.Equal(4, StorylineOffers.PickTrade(pool, new HashSet<long> { 3 })!.MissionId);
        Assert.Equal(1, StorylineOffers.PickTrade(pool, new HashSet<long> { 2 })!.MissionId);
    }

    [Fact]
    public void Trade_selection_filters_faction_and_level_and_can_repeat_a_completed_mission()
    {
        var levels = MissionLevelTags.FromJson("""
            {"schema":"eve.rs.mission-level-tags.v1","tags":[
              {"missionID":9600,"level":4,"provenance":"client","confidence":"high"},
              {"missionID":9601,"level":4,"provenance":"client","confidence":"high"},
              {"missionID":9602,"level":1,"provenance":"client","confidence":"high"}]}
            """, "fixture");
        var wrongFaction = TradeStep.Replace("\"_key\": 9601", "\"_key\": 9600, \"factionID\": 500001", StringComparison.Ordinal);
        var catalog = MissionStaticCatalog.FromRows(3405148,
            [new SdeRow(9600, JsonDocument.Parse(wrongFaction).RootElement.Clone()),
             new SdeRow(9601, JsonDocument.Parse(TradeStep).RootElement.Clone()),
             new SdeRow(9602, JsonDocument.Parse(TradeStep).RootElement.Clone())], [], levels: levels);
        var pool = StorylineOffers.TradePool(catalog, _ => true);
        Assert.Equal(9601, StorylineOffers.PickTradeForLevel(pool, new HashSet<long>(), catalog, Faction, 4)!.MissionId);
        Assert.Equal(9602, StorylineOffers.PickTradeForLevel(pool, new HashSet<long>(), catalog, Faction, 1)!.MissionId);
        Assert.Equal(9601, StorylineOffers.PickTradeForLevel(pool, new HashSet<long> { 9601 }, catalog, Faction, 4)!.MissionId);
        Assert.Null(StorylineOffers.PickTradeForLevel(pool, new HashSet<long>(), catalog, Faction, 3));
    }

    private static AgentMissionAgentData StorylineAgentData() => new(
        AgentId: StorylineAgent, AgentTypeId: AgentMissionKindRules.TypeStorylineMissionAgent, DivisionId: 22, Level: 1, StationId: 60012607,
        CorporationId: Corporation, IsLocatorAgent: false, IsInSpace: false, CareerId: null, ImportantMission: true, MissionKind: "storyline",
        MissionTypeLabel: "", SpecialityId: null, StationTypeId: 1531, BloodlineId: null, SolarSystemId: System, DungeonId: null,
        SpawnPointId: null, TypeId: null, BaseLocationId: 60015249);

    private sealed class Rig : IAsyncDisposable
    {
        public NpgsqlDataSource Source { get; }
        public string Schema { get; }
        public AgentMissionStore Store { get; }
        public StorylineCounters Counters { get; }
        public StorylineOffers Offers { get; }

        private Rig(NpgsqlDataSource source, string schema, AgentMissionStore store, StorylineCounters counters, StorylineOffers offers)
        {
            Source = source;
            Schema = schema;
            Store = store;
            Counters = counters;
            Offers = offers;
        }

        public static async Task<Rig> CreateAsync(string pgUrl)
        {
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(pgUrl));
            var schema = "sto_" + Guid.NewGuid().ToString("N")[..12];
            await AgentMissionStore.MigrateAsync(source, schema);
            var store = new AgentMissionStore(source, schema);
            var counters = new StorylineCounters(source, schema);
            var levelTags = MissionLevelTags.FromJson("""
                {"schema":"eve.rs.mission-level-tags.v1","tags":[
                  {"missionID":9601,"level":4,"provenance":"client","confidence":"high"},
                  {"missionID":9602,"level":1,"provenance":"client","confidence":"high"},
                  {"missionID":9600,"level":4,"provenance":"client","confidence":"high"}]}
                """, "fixture");
            var wrongFaction = TradeStep.Replace("\"_key\": 9601", "\"_key\": 9600, \"factionID\": 500001", StringComparison.Ordinal);
            var catalog = MissionStaticCatalog.FromRows(3405148,
                [new SdeRow(9601, JsonDocument.Parse(TradeStep).RootElement.Clone()),
                 new SdeRow(9602, JsonDocument.Parse(TradeStep).RootElement.Clone()),
                 new SdeRow(9600, JsonDocument.Parse(wrongFaction).RootElement.Clone())], [], levels: levelTags);
            var offers = new StorylineOffers(store, counters, catalog, id => id is 9601 or 9602 or 9600,
                new Dictionary<long, long> { [Corporation] = Faction });
            return new Rig(source, schema, store, counters, offers);
        }

        /// <summary>One completed regular mission of the faction and level, counted as the completion does (in its transaction).</summary>
        public async Task CompleteRegularAsync(long characterId, long level = Level)
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Counters.IncrementAsync(connection, transaction, characterId, Faction, level);
            await transaction.CommitAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await using (var drop = Source.CreateCommand($"DROP SCHEMA IF EXISTS {Schema} CASCADE"))
            {
                await drop.ExecuteNonQueryAsync();
            }
            await Source.DisposeAsync();
        }
    }

    [AgentsPgFact]
    public async Task The_sixteenth_completion_offers_the_storyline_trade_a_decline_keeps_it_due_and_the_acceptance_consumes_it()
    {
        await using var rig = await Rig.CreateAsync(Environment.GetEnvironmentVariable("EVE_PG_URL")!);
        var agent = StorylineAgentData();

        // fifteen completions: nothing is due
        for (var i = 0; i < 15; i++) await rig.CompleteRegularAsync(PilotDeclines);
        Assert.Null(await rig.Offers.PickAsync(agent, PilotDeclines));

        // the sixteenth: the storyline trade is offered; picking it changes no count
        await rig.CompleteRegularAsync(PilotDeclines);
        var picked = Assert.IsType<AgentMissionContent>(await rig.Offers.PickAsync(agent, PilotDeclines));
        Assert.Equal(9601, picked.MissionId);
        Assert.Equal((16L, 0L), await rig.Counters.ReadAsync(PilotDeclines, Faction, Level));

        // a decline keeps the pending count: the offer is still due after it
        await rig.Store.OfferAsync(PilotDeclines, StorylineAgent, picked, Start, "offer:decline");
        await rig.Store.DeclineAsync(PilotDeclines, StorylineAgent, Start.AddMinutes(1), "decline:storyline");
        await rig.Offers.MarkAcceptedAsync(agent, PilotDeclines);
        Assert.Equal((16L, 0L), await rig.Counters.ReadAsync(PilotDeclines, Faction, Level));
        Assert.NotNull(await rig.Offers.PickAsync(agent, PilotDeclines));

        // the acceptance marks the offer made: the pending count is consumed and no offer is due
        for (var i = 0; i < 16; i++) await rig.CompleteRegularAsync(PilotAccepts);
        await rig.Store.OfferAsync(PilotAccepts, StorylineAgent, picked, Start, "offer:accept");
        await rig.Store.AcceptAsync(PilotAccepts, StorylineAgent, Start.AddMinutes(1), "accept:storyline");
        await rig.Offers.MarkAcceptedAsync(agent, PilotAccepts);
        Assert.Equal((16L, 1L), await rig.Counters.ReadAsync(PilotAccepts, Faction, Level));
        Assert.Null(await rig.Offers.PickAsync(agent, PilotAccepts));
    }

    [AgentsPgFact]
    public async Task Storyline_uses_the_qualifying_level_and_consumes_only_that_counter_after_restart()
    {
        await using var rig = await Rig.CreateAsync(Environment.GetEnvironmentVariable("EVE_PG_URL")!);
        var agent = StorylineAgentData();
        for (var i = 0; i < 16; i++)
        {
            await rig.CompleteRegularAsync(PilotDeclines, 1);
            await rig.CompleteRegularAsync(PilotAccepts, 4);
            await rig.CompleteRegularAsync(PilotAccepts, 1);
        }
        Assert.Equal(9602, (await rig.Offers.PickAsync(agent, PilotDeclines))!.MissionId);
        var picked = (await rig.Offers.PickForLevelAsync(agent, PilotAccepts, 4))!;
        Assert.Equal(9601, picked.MissionId);
        await rig.Store.OfferAsync(PilotAccepts, StorylineAgent, picked, Start, "offer:level-four");
        var accepted = (await rig.Store.AcceptAsync(PilotAccepts, StorylineAgent, Start.AddMinutes(1), "accept:level-four"))!;
        await rig.Offers.MarkAcceptedAsync(agent, accepted);
        await rig.Offers.MarkAcceptedAsync(agent, accepted);
        var reopened = new StorylineCounters(rig.Source, rig.Schema);
        Assert.Equal((16L, 0L), await reopened.ReadAsync(PilotAccepts, Faction, 1));
        Assert.Equal((16L, 1L), await reopened.ReadAsync(PilotAccepts, Faction, 4));
    }

    [AgentsPgFact]
    public async Task Replaying_the_same_accepted_mission_event_consumes_one_storyline_offer()
    {
        await using var rig = await Rig.CreateAsync(Environment.GetEnvironmentVariable("EVE_PG_URL")!);
        var agent = StorylineAgentData();
        for (var i = 0; i < 16; i++) await rig.CompleteRegularAsync(PilotAccepts);
        await rig.Store.OfferAsync(PilotAccepts, StorylineAgent,
            new AgentMissionContent(9601, 1250, "Storyline Trade", "storyline", true), Start, "offer:receipt");
        var accepted = Assert.IsType<AgentMissionChange>(await rig.Store.AcceptAsync(
            PilotAccepts, StorylineAgent, Start.AddMinutes(1), "accept:receipt"));

        await rig.Offers.MarkAcceptedAsync(agent, accepted);
        await rig.Offers.MarkAcceptedAsync(agent, accepted);

        Assert.Equal((16L, 1L), await rig.Counters.ReadAsync(PilotAccepts, Faction, Level));
        await using var receipt = rig.Source.CreateCommand(
            $"SELECT count(*) FROM {rig.Schema}.storyline_offer_receipts WHERE character_id = $1 AND acceptance_reference = $2");
        receipt.Parameters.AddWithValue(PilotAccepts);
        receipt.Parameters.AddWithValue(accepted.Reference);
        Assert.Equal(1L, (long)(await receipt.ExecuteScalarAsync())!);
    }
}
