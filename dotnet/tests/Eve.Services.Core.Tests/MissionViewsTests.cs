using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Eve.Agents;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

/// <summary>The client's text IDs (a synthetic export, never the client's own data) and the briefing and objective answers of a held kill mission.</summary>
public class MissionViewsTests
{
    private static MemoryStream Gzip(string text)
    {
        var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            gzip.Write(bytes, 0, bytes.Length);
        }
        buffer.Position = 0;
        return buffer;
    }

    [Fact]
    public void The_message_ids_are_read_and_a_row_that_is_not_json_is_counted_and_skipped()
    {
        var export = """
            {"_key": 9201, "messages": {"messages.mission.briefing": 140982}}
            {"_key": 9202, "messages": "not an object"}
            """;
        var (messages, skipped) = ClientMissionMessages.Parse(Gzip(export));
        Assert.Equal(140982, messages[9201][ClientMissionMessages.BriefingKey]);
        Assert.False(messages.ContainsKey(9202));
        Assert.Equal(1, skipped);
    }

    [Fact]
    public void Epic_journal_message_maps_use_the_embedded_client_localization_ids()
    {
        var (messages, _) = ClientMissionMessages.Parse(ClientMissionMessages.Open(null));
        var journal = ClientMissionMessages.EpicArcJournalMaps(messages);
        Assert.Equal(140784, journal["messages.epicMission.journalText.chapterTitle"]!["14117"]!.GetValue<long>());
        Assert.Equal(140983, journal["messages.epicMission.journalText.inProgressMessage"]!["14117"]!.GetValue<long>());
        Assert.Equal(140853, journal["messages.epicMission.journalText.completedMessage"]!["14117"]!.GetValue<long>());
    }

    private const string KillStep = """
        {"_key": 9301, "name": {"en": "Kill Step"}, "nameID": 57289, "factionID": 500021,
         "killMission": {"dungeonID": 3509, "objectiveQuantity": 0},
         "missionRewards": {"reward": {"rewardTypeID": 29, "rewardQuantity": 100000}}}
        """;

    private static MissionStatic Kill() => MissionStaticCatalog.FromRows(3405148,
        [new SdeRow(9301, JsonDocument.Parse(KillStep).RootElement.Clone())], []).Mission(9301)!;

    [Theory]
    [InlineData(false, 15, 30)]
    [InlineData(true, 15, 15)]
    [InlineData(true, 30, 0)]
    public void Objective_lists_the_item_reward_and_negotiated_bonus_with_its_remaining_ticks(bool accepted, int elapsed, int remaining)
    {
        var start = DateTimeOffset.UnixEpoch;
        var record = new AgentMissionRecord(1, 2, accepted ? AgentMissionState.Accepted : AgentMissionState.Offered,
            new AgentMissionContent(9301, 0, "", "", false), start, null, accepted ? start : null, null, null, null);
        var mission = Kill() with { Reward = new MissionStaticReward(34, 2, 29, 100, 30) };
        var fields = MissionViews.Objective(new HeldMissionView(mission, record, null, NegotiationLevel: 2,
            RewardAsOf: start.AddMinutes(elapsed))).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        Assert.Equal(new PyTuple([new PyInt(34), new PyInt(2), PyNone.Instance]),
            Assert.Single(Assert.IsType<PyList>(fields["normalRewards"]).Items));
        Assert.Equal(new PyTuple([new PyLong(TimeSpan.FromMinutes(remaining).Ticks), new PyInt(29), new PyInt(110),
            PyNone.Instance, new PyInt(30)]), Assert.Single(Assert.IsType<PyList>(fields["bonusRewards"]).Items));
    }

    [Theory]
    [InlineData(AgentMissionState.Offered)]
    [InlineData(AgentMissionState.Accepted)]
    public void Mission_gift_is_in_the_client_objective_for_offers_and_acceptances(AgentMissionState state)
    {
        var mission = Kill() with { InitialAgentGiftTypeId = 34, InitialAgentGiftQuantity = 5 };
        var agent = new AgentMissionAgentData(2, 2, 22, 1, null, 2, false, false, null, false, "courier", "",
            null, null, null, null, null, null, null);
        var record = new AgentMissionRecord(1, 2, state, new AgentMissionContent(9301, 0, "", "", false),
            null, null, null, null, null, null);
        var fields = MissionViews.Objective(new HeldMissionView(mission, record, null,
            Gift: MissionGiftRules.Resolve(mission, agent, 4))).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        Assert.Equal(new PyTuple([new PyInt(34), new PyInt(5), PyNone.Instance]),
            Assert.Single(Assert.IsType<PyList>(fields["agentGift"]).Items));
    }

    [Fact]
    public void Career_blueprint_gift_shows_one_copy_with_the_authored_number_of_runs()
    {
        var mission = Kill() with { InitialAgentGiftTypeId = 100, InitialAgentGiftQuantity = 5 };
        var agent = new AgentMissionAgentData(2, 12, 22, 1, null, 2, false, false, null, false, "courier", "",
            null, null, null, null, null, null, null);
        var record = new AgentMissionRecord(1, 2, AgentMissionState.Offered, new AgentMissionContent(9301, 0, "", "", false),
            null, null, null, null, null, null);
        var fields = MissionViews.Objective(new HeldMissionView(mission, record, null,
            Gift: MissionGiftRules.Resolve(mission, agent, 9))).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        var gift = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(fields["agentGift"]).Items));
        Assert.Equal(new PyInt(100), gift.Items[0]);
        Assert.Equal(new PyInt(1), gift.Items[1]);
        var extra = Assert.IsType<PyDict>(gift.Items[2]).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        var blueprint = Assert.IsType<PyDict>(extra["blueprintInfo"]).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        Assert.Equal(new PyInt(5), blueprint["licensedProductionRunsRemaining"]);
        Assert.Equal(new PyInt(1), blueprint["copy"]);
    }

    [Fact]
    public void A_level_one_standing_reward_matches_the_preview_without_a_wallet_fallback()
    {
        var mission = Kill() with { HasStandingRewards = true, Reward = null };
        var agent = new AgentMissionAgentData(1, 2, 22, 1, null, 2, false, false, null, false, "courier", "",
            null, null, null, null, null, null, null);
        var gains = AgentMissionStandingRules.CompletionGainsFor(mission, agent.AgentId, agent.CorporationId, null, 1);
        Assert.Equal(0.1, gains.Single(gain => gain.EntityId == agent.AgentId).ResultingStanding(0), 10);
        Assert.Equal(0.18, gains.Single(gain => gain.EntityId == agent.CorporationId).ResultingStanding(0), 10);
        Assert.Equal(gains.ToArray(), AgentMissionStandingRules.PreviewGainsFor(mission, agent, null, 1).ToArray());
        Assert.Empty(AgentMissionStandingRules.PreviewGainsFor(mission with { HasStandingRewards = false }, agent, null, 1));
    }

    [Theory]
    [InlineData(1, 0, 0.080, 0.144, 0.006)]
    [InlineData(2, 3, 0.129, 0.232, 0.009)]
    [InlineData(3, 5, 0.200, 0.360, 0.014)]
    public void Tagged_combat_missions_apply_social_to_the_level_gain_and_its_derived_faction(
        int level, int social, double agentDelta, double corporationDelta, double factionDelta)
    {
        var mission = Kill() with { HasStandingRewards = true, Reward = null };
        var agent = new AgentMissionAgentData(1, 2, 24, level, null, 1_000_036, false, false, null, false,
            "encounter", "", null, null, null, null, null, null, null, FactionId: 500_001);
        var gains = AgentMissionStandingRules.PreviewGainsFor(mission, agent, null, level, social);

        Assert.Equal(3, gains.Count);
        Assert.Equal(2 + agentDelta, gains.Single(gain => gain.EntityId == agent.AgentId).ResultingStanding(2), 10);
        Assert.Equal(2 + corporationDelta, gains.Single(gain => gain.EntityId == agent.CorporationId).ResultingStanding(2), 10);
        Assert.Equal(2 + factionDelta, gains.Single(gain => gain.EntityId == agent.FactionId).ResultingStanding(2), 10);
    }

    [Fact]
    public void Standing_preview_uses_completion_deltas_for_the_owners_the_client_accepts()
    {
        var agent = new AgentMissionAgentData(
            2, 2, 24, 3, null, 1_000_036, false, false, null, false, "encounter", "Encounter",
            null, null, null, 30_000_165, null, null, null, FactionId: 500_001);
        var mission = Kill() with { ExtraStandings = [(500_001, 1.25), (500_002, -1.25)] };
        var gain = Assert.Single(AgentMissionStandingRules.PreviewGainsFor(mission, agent, null));
        Assert.Equal(500_001, gain.EntityId);
        Assert.Equal(4.125, gain.ResultingStanding(4), 6);

        var basic = new ApproximateMissionBasicReward(100, 0.01, 0.02);
        var basicGains = AgentMissionStandingRules.PreviewGainsFor(Kill() with { Reward = null }, agent, basic);
        Assert.Equal(3, basicGains.Count);
        Assert.Equal(4.06, Assert.Single(basicGains, item => item.EntityId == agent.AgentId).ResultingStanding(4), 6);
        Assert.Equal(4.12, Assert.Single(basicGains, item => item.EntityId == agent.CorporationId).ResultingStanding(4), 6);
        var derived = Assert.Single(basicGains, item => item.EntityId == agent.FactionId);
        Assert.Equal(agent.CorporationId, derived.DerivedFromCorporationId);
        Assert.Equal(4.005, derived.ResultingStanding(4), 6);
        Assert.DoesNotContain(AgentMissionStandingRules.PreviewGainsFor(Kill(),
            agent with { ImportantMission = true }, basic), item => item.EntityId == agent.FactionId);
    }

    [Fact]
    public void The_briefing_of_a_held_mission_carries_its_title_and_briefing_IDs()
    {
        var view = new HeldMissionView(Kill(), new AgentMissionRecord(1, 2, AgentMissionState.Accepted,
            new AgentMissionContent(9301, 57289, "Kill Step", "", false), null, null, null, null, null, null), 140982);
        var agent = new AgentMissionAgentData(
            2, 8, 24, 3, null, 1000036, false, true, 17, false, "courier", "Courier",
            18, 1531, 1, 30000165, 416, 4239, 20520);
        var fields = MissionViews.Briefing(agent, view, DateTimeOffset.UnixEpoch)
            .Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        Assert.Equal(57289, ((PyInt)fields["Mission Title ID"]).Value);
        Assert.Equal(140982, ((PyInt)fields["Mission Briefing ID"]).Value);
    }

    [Fact]
    public void The_objective_of_a_held_kill_mission_names_its_dungeon_and_the_ISK_reward()
    {
        var view = new HeldMissionView(Kill(), new AgentMissionRecord(1, 2, AgentMissionState.Accepted,
            new AgentMissionContent(9301, 57289, "Kill Step", "", false), null, null, null, null, null, null), null,
            LoyaltyPoints: 153, DungeonLocation: new MissionDungeonLocation(30005204, 12.5, -8, 400), NegotiationLevel: 1);
        var fields = MissionViews.Objective(view).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        var dungeon = Assert.IsType<PyDict>(Assert.IsType<PyList>(fields["dungeons"]).Items[0]);
        Assert.DoesNotContain(dungeon.Entries, entry => entry.Key is PyStr { Value: "completed" });
        Assert.Equal(PyNone.Instance, dungeon.Entries.Single(entry => ((PyStr)entry.Key).Value == "objectiveCompleted").Value);
        Assert.Equal(3509, ((PyInt)dungeon.Entries.Single(entry => ((PyStr)entry.Key).Value == "dungeonID").Value).Value);
        Assert.Equal(500021, ((PyInt)dungeon.Entries.Single(entry => ((PyStr)entry.Key).Value == "ownerID").Value).Value);
        var location = Assert.IsType<PyDict>(dungeon.Entries.Single(entry => ((PyStr)entry.Key).Value == "location").Value);
        Assert.Equal(30005204, ((PyInt)location.Entries.Single(entry => ((PyStr)entry.Key).Value == "locationID").Value).Value);
        Assert.Equal(30005204, ((PyInt)location.Entries.Single(entry => ((PyStr)entry.Key).Value == "solarsystemID").Value).Value);
        Assert.Equal(new PyInt(5), location.Entries.Single(entry => ((PyStr)entry.Key).Value == "typeID").Value);
        Assert.Equal(new PyStr("dungeon"), location.Entries.Single(entry => ((PyStr)entry.Key).Value == "locationType").Value);
        Assert.Equal(2, ((PyInt)location.Entries.Single(entry => ((PyStr)entry.Key).Value == "agentID").Value).Value);
        var coordinates = Assert.IsType<PyTuple>(location.Entries.Single(entry => ((PyStr)entry.Key).Value == "coords").Value);
        Assert.Equal(12.5, ((PyReal)coordinates.Items[0]).Value);
        Assert.Equal(-8, ((PyReal)coordinates.Items[1]).Value);
        Assert.Equal(400, ((PyReal)coordinates.Items[2]).Value);
        var locations = Assert.IsType<PyList>(fields["locations"]);
        Assert.Equal(30005204, ((PyInt)Assert.Single(locations.Items)).Value);
        var reward = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(fields["normalRewards"]).Items));
        Assert.Equal(105000, ((PyInt)reward.Items[1]).Value);
        Assert.Equal(2, ((PyInt)fields["missionState"]).Value);
        Assert.Equal(153, ((PyInt)fields["loyaltyPoints"]).Value);
    }

    [Theory]
    [InlineData(AgentMissionState.Offered)]
    [InlineData(AgentMissionState.Accepted)]
    [InlineData(AgentMissionState.Completed)]
    public void Courier_locations_use_each_stations_system_and_type_in_objective_and_journal(AgentMissionState state)
    {
        var record = new AgentMissionRecord(1, 2, state,
            new AgentMissionContent(9301, 57289, "Courier", "courier", false), null, null, null, null, null, null);
        var view = new HeldMissionView(Kill() with { Kill = null }, record, null,
            Courier: new CourierObjectiveView(34, 3, 0.1, true,
                new(60000001, 1531, 30000001), new(60000002, 1532, 30000002), 1000035));
        var direct = MissionViews.Objective(view);
        var journal = MissionViews.JournalInfo(view);
        var journalObjective = Assert.IsType<PyDict>(journal.Entries.Single(entry => entry.Key is PyStr { Value: "objectives" }).Value);
        foreach (var objective in new[] { direct, journalObjective })
        {
            var fields = objective.Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
            var transport = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(fields["objectives"]).Items));
            var details = Assert.IsType<PyTuple>(transport.Items[1]);
            AssertStation(details.Items[1], 60000001, 1531, 30000001);
            AssertStation(details.Items[3], 60000002, 1532, 30000002);
            var systems = Assert.IsType<PyList>(fields["locations"]);
            Assert.Equal(new PyInt(30000001), systems.Items[0]);
            Assert.Equal(new PyInt(30000002), systems.Items[1]);
        }
    }

    [Fact]
    public void Courier_objective_volume_is_the_unit_volume_times_the_required_quantity()
    {
        var record = new AgentMissionRecord(1, 2, AgentMissionState.Accepted,
            new AgentMissionContent(9301, 57289, "Courier", "courier", false), null, null, null, null, null, null);
        var view = new HeldMissionView(Kill() with { Kill = null }, record, null,
            Courier: new CourierObjectiveView(2599, 4, 40.0, false,
                new(60000001, 1531, 30000001), new(60000002, 1532, 30000002), 1000035));

        var fields = MissionViews.Objective(view).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        var transport = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(fields["objectives"]).Items));
        var details = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(transport.Items[1]).Items[4]);

        Assert.Equal(new PyReal(160.0), details.Entries.Single(entry => entry.Key is PyStr { Value: "volume" }).Value);
    }

    [Fact]
    public void Objective_keywords_and_journal_share_the_negotiated_estimated_courier_reward()
    {
        var start = DateTimeOffset.UnixEpoch;
        var record = new AgentMissionRecord(1, 2, AgentMissionState.Accepted,
            new AgentMissionContent(9301, 57289, "Courier", "courier", false), start, null, start, null, null, null);
        var quote = ApproximateMissionRewardRules.Resolve(null, AgentMissionKindRules.TypeBasicAgent,
            "courier", 1, false, 2);
        var view = new HeldMissionView(Kill() with { Kill = null }, record, null,
            Courier: new CourierObjectiveView(34, 4, 40.0, false,
                new(60000001, 1531, 30000001), new(60000002, 1532, 30000002), 1000035),
            NegotiationLevel: 2, RewardAsOf: start.AddMinutes(15), RewardQuote: quote);
        var agent = new AgentMissionAgentData(2, AgentMissionKindRules.TypeBasicAgent, 22, 1, null, 1000035,
            false, false, null, false, "courier", "", null, null, null, 30000001, null, null, null);

        static IReadOnlyDictionary<string, PyValue> Fields(PyDict value) =>
            value.Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);

        static decimal RewardAmount(PyValue value) => value switch
        {
            PyInt integer => integer.Value,
            PyReal real => (decimal)real.Value,
            _ => throw new Xunit.Sdk.XunitException("mission reward amount was not numeric"),
        };

        var objective = Fields(MissionViews.Objective(view));
        var normal = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(objective["normalRewards"]).Items));
        var bonus = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(objective["bonusRewards"]).Items));
        var keywords = Fields(MissionViews.Keywords(agent, view));
        var journal = Fields(MissionViews.JournalInfo(view));
        var journalObjective = Fields(Assert.IsType<PyDict>(journal["objectives"]));
        var journalNormal = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(journalObjective["normalRewards"]).Items));

        Assert.True(quote.IsEstimated);
        Assert.Equal(15_180m, RewardAmount(normal.Items[1]));
        Assert.Equal(15_180m, RewardAmount(keywords["rewardQuantity"]));
        Assert.Equal(15_180m, RewardAmount(journalNormal.Items[1]));
        Assert.Equal(18_700m, RewardAmount(bonus.Items[2]));
    }

    private static void AssertStation(PyValue value, long id, long type, long system)
    {
        var fields = Assert.IsType<PyDict>(value).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        Assert.Equal(new PyInt(id), fields["locationID"]);
        Assert.Equal(new PyInt(type), fields["typeID"]);
        Assert.Equal(new PyInt(system), fields["solarsystemID"]);
    }

    [Fact]
    public void Mission_journal_text_and_dungeon_briefing_use_the_V24_client_shapes()
    {
        var mission = Kill() with { NameId = 0 };
        var record = new AgentMissionRecord(1, 2, AgentMissionState.Accepted,
            new AgentMissionContent(9301, 0, "Kill Step", "encounter", false), null, null, null, null, null, null);
        var view = new HeldMissionView(mission, record, 140982,
            DungeonLocation: new MissionDungeonLocation(30005204, 12.5, -8, 400));

        var journal = MissionViews.JournalInfo(view).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        Assert.Equal(new PyStr("Kill Step"), journal["missionNameID"]);
        Assert.Contains("killmission.png", ((PyStr)journal["missionImage"]).Value);
        var bookmarks = Assert.IsType<PyList>(journal["bookmarks"]);
        var bookmark = Assert.IsType<PyObject>(Assert.Single(bookmarks.Items));
        Assert.Equal(new PyStr("util.KeyVal"), bookmark.Name);
        var bookmarkFields = Assert.IsType<PyDict>(bookmark.Args);
        Assert.Contains(bookmarkFields.Entries, entry => entry.Key is PyStr { Value: "locationType" } && entry.Value == new PyStr("dungeon"));
        Assert.Contains(bookmarkFields.Entries, entry => entry.Key is PyStr { Value: "x" } && entry.Value == new PyReal(12.5));

        var objectives = Assert.IsType<PyDict>(journal["objectives"]);
        Assert.DoesNotContain(objectives.Entries, entry => entry.Key is PyStr { Value: "missionExtra" });
        var dungeon = Assert.IsType<PyDict>(Assert.Single(Assert.IsType<PyList>(objectives.Entries
            .Single(entry => entry.Key is PyStr { Value: "dungeons" }).Value).Items));
        var briefing = Assert.IsType<PyTuple>(dungeon.Entries.Single(entry => entry.Key is PyStr { Value: "briefingMessage" }).Value);
        Assert.Equal(new PyInt(140982), briefing.Items[0]);
        Assert.Equal(new PyInt(9301), briefing.Items[1]);

        var agent = new AgentMissionAgentData(
            2, 2, 22, 1, 60000001, 1000036, false, false, null, false, "encounter", "Encounter",
            null, 1531, null, 30005204, null, null, null);
        var keywords = MissionViews.Keywords(agent, view).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        Assert.Equal(new PyInt(30005204), keywords["dungeonLocationID"]);
        Assert.Equal(new PyInt(30005204), keywords["dungeonSolarSystemID"]);
        Assert.Equal(new PyStr("UI/Agents/MissionTypes/Encounter"), keywords["missionTypeLabel"]);
    }

    [Theory]
    [InlineData(2, "encounter", "", "UI/Agents/MissionTypes/Encounter")]
    [InlineData(2, "courier", "", "UI/Agents/MissionTypes/Courier")]
    [InlineData(4, "encounter", "", "UI/Agents/MissionTypes/ResearchEncounter")]
    [InlineData(6, "courier", "", "UI/Agents/MissionTypes/StorylineCourier")]
    [InlineData(10, "mining", "", "UI/Agents/MissionTypes/EpicArcMining")]
    public void Mission_type_labels_match_the_V24_localization_paths(long agentTypeId, string kind, string configured,
        string expected)
    {
        Assert.Equal(expected, AgentMissionKindRules.ClientMissionTypeLabel(agentTypeId, kind, configured));
    }

    [Fact]
    public void A_completed_dungeon_objective_is_visible_while_the_mission_is_still_accepted()
    {
        var record = new AgentMissionRecord(1, 2, AgentMissionState.Accepted,
            new AgentMissionContent(9301, 57289, "Kill Step", "", false), null, null, null, null, null, null,
            ObjectiveCompleted: true);
        var fields = MissionViews.Objective(new HeldMissionView(Kill(), record, null))
            .Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);

        Assert.Equal(1, ((PyInt)fields["completionStatus"]).Value);
        Assert.Equal((int)AgentMissionState.Accepted, ((PyInt)fields["missionState"]).Value);
        var dungeon = Assert.IsType<PyDict>(Assert.Single(Assert.IsType<PyList>(fields["dungeons"]).Items));
        Assert.Equal(new PyInt(1), dungeon.Entries.Single(entry => ((PyStr)entry.Key).Value == "completed").Value);
        Assert.Equal(new PyInt(1), dungeon.Entries.Single(entry => ((PyStr)entry.Key).Value == "objectiveCompleted").Value);
    }

    [Fact]
    public void The_objective_of_a_held_fetch_step_is_the_client_fetch_entry_with_the_drop_off_and_the_cargo()
    {
        var view = new HeldMissionView(Kill(), new AgentMissionRecord(1, 2, AgentMissionState.Accepted,
            new AgentMissionContent(9301, 57289, "Kill Step", "", false), null, null, null, null, null, null), null,
            new FetchObjectiveView(30755, 1, 0.1, 0, new(60015249, 1532, 30005204), 1000035));
        var fields = MissionViews.Objective(view).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        var fetch = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(fields["objectives"]).Items));
        Assert.Equal("fetch", ((PyStr)fetch.Items[0]).Value);
        var target = Assert.IsType<PyTuple>(fetch.Items[1]);
        Assert.Equal(1000035, ((PyInt)target.Items[0]).Value);
        var location = Assert.IsType<PyDict>(target.Items[1]);
        Assert.Equal(60015249, ((PyInt)location.Entries.Single(entry => ((PyStr)entry.Key).Value == "locationID").Value).Value);
        Assert.Equal(new PyInt(1532), location.Entries.Single(entry => ((PyStr)entry.Key).Value == "typeID").Value);
        Assert.Equal(new PyInt(30005204), location.Entries.Single(entry => ((PyStr)entry.Key).Value == "solarsystemID").Value);
        var cargo = Assert.IsType<PyDict>(target.Items[2]);
        Assert.Equal(1, ((PyInt)cargo.Entries.Single(entry => ((PyStr)entry.Key).Value == "quantity").Value).Value);
        Assert.False(((PyBool)cargo.Entries.Single(entry => ((PyStr)entry.Key).Value == "hasCargo").Value).Value);
        Assert.Equal(0.1, ((PyReal)cargo.Entries.Single(entry => ((PyStr)entry.Key).Value == "volume").Value).Value, 10);
    }

    /// <summary>The embedded client copy (build 3396210): the message IDs of 2,886 missions (6 rows carry none), the briefing of mission 14117 and the templates.</summary>
    [Fact]
    public void The_embedded_client_data_gives_the_message_IDs_and_the_templates_of_the_build()
    {
        var (messages, skipped) = ClientMissionMessages.Parse(ClientMissionMessages.Open(""));
        Assert.Equal(2886, messages.Count);
        Assert.Equal(6, skipped);
        Assert.Equal(140982, messages[14117][ClientMissionMessages.BriefingKey]);

        var templates = ClientMissionTemplates.Parse(ClientMissionMessages.Open(""));
        Assert.Equal(2892, templates.Count);
        Assert.Equal(443, templates.Values.Count(template => template == ClientMissionTemplates.TradeTemplate));
        Assert.Equal(42, templates.Values.Count(template => template == ClientMissionTemplates.MiningTemplate));
    }
}
