using System.Text.Json;
using Eve.Sde;
using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

/// <summary>The basic kill pool of security agents, using committed official mission level tags.</summary>
public class BasicKillOffersTests
{
    private static SdeRow Kill(long id, long dungeon) => new(id, JsonDocument.Parse(
        "{\"_key\": " + id + ", \"name\": {\"en\": \"Kill " + id + "\"}, \"nameID\": " + (id + 100000) +
        ", \"killMission\": {\"dungeonID\": " + dungeon + ", \"objectiveQuantity\": 0}}").RootElement.Clone());

    private static readonly MissionStaticCatalog Catalog = MissionStaticCatalog.FromRows(
        3405148, [Kill(875, 213), Kill(888, 214), Kill(890, 190), Kill(891, 216), Kill(3318, 2147), Kill(3319, 2189)], []);

    private static AgentMissionAgentData Agent(long level, long type = 2, long division = 24, string kind = "encounter") => new(
        AgentId: 3008001, AgentTypeId: type, DivisionId: division, Level: level, StationId: 60000001, CorporationId: 1000001,
        IsLocatorAgent: false, IsInSpace: false, CareerId: null, ImportantMission: false, MissionKind: kind,
        MissionTypeLabel: "", SpecialityId: null, StationTypeId: null, BloodlineId: null, SolarSystemId: 30000001,
        DungeonId: null, SpawnPointId: null, TypeId: null);

    private static readonly Func<long, bool> AllStart = _ => true;
    private static readonly Dictionary<long, DateTimeOffset> NoneDone = new();
    private static readonly DateTimeOffset Now = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_mission_completed_before_the_replay_delay_is_offered_again()
    {
        var completedLongAgo = new Dictionary<long, DateTimeOffset> { [3318] = Now - BasicKillOffers.ReplayDelay - TimeSpan.FromMinutes(1) };
        Assert.Equal(3318, BasicKillOffers.Pick(Catalog, Agent(5), completedLongAgo, Now, AllStart, _ => 0));
    }

    [Fact]
    public void A_level_5_security_agent_can_offer_either_eligible_mission()
    {
        Assert.Equal(3318, BasicKillOffers.Pick(Catalog, Agent(5), NoneDone, Now, AllStart, _ => 0));
        Assert.Equal(3319, BasicKillOffers.Pick(Catalog, Agent(5), NoneDone, Now, AllStart, _ => 1));
    }

    [Fact]
    public void A_level_1_security_agent_offers_a_level_1_mission_from_the_official_level_tags()
    {
        Assert.Equal(875, BasicKillOffers.Pick(Catalog, Agent(1), NoneDone, Now, AllStart));
    }

    [Fact]
    public void Basic_security_agents_can_receive_missions_at_each_tagged_level()
    {
        Assert.Equal(875, BasicKillOffers.Pick(Catalog, Agent(1), NoneDone, Now, AllStart));
        Assert.Equal(888, BasicKillOffers.Pick(Catalog, Agent(2), NoneDone, Now, AllStart));
        Assert.Equal(890, BasicKillOffers.Pick(Catalog, Agent(3), NoneDone, Now, AllStart));
        Assert.Equal(891, BasicKillOffers.Pick(Catalog, Agent(4), NoneDone, Now, AllStart));
        Assert.Equal(3318, BasicKillOffers.Pick(Catalog, Agent(5), NoneDone, Now, AllStart, _ => 0));
        Assert.Null(BasicKillOffers.Pick(Catalog, Agent(0), NoneDone, Now, AllStart));
        Assert.Null(BasicKillOffers.Pick(Catalog, Agent(6), NoneDone, Now, AllStart));
    }

    [Fact]
    public void Mining_and_courier_selection_can_choose_each_eligible_mission()
    {
        var mining = MissionStaticCatalog.FromRows(3405148, [Kill(891, 891), Kill(1376, 1376)], []);
        var courier = MissionStaticCatalog.FromRows(3405148, [Part(891, "First", courier: true), Part(1376, "Second", courier: true)], []);
        var miningAgent = Agent(4, kind: "mining");
        var courierAgent = Agent(4, kind: "courier");
        Assert.Equal(891, BasicKillOffers.PickMining(mining, miningAgent, NoneDone, Now, AllStart, _ => true, _ => 0));
        Assert.Equal(1376, BasicKillOffers.PickMining(mining, miningAgent, NoneDone, Now, AllStart, _ => true, _ => 1));
        Assert.Equal(891, BasicKillOffers.PickCourier(courier, courierAgent, NoneDone, Now, AllStart, _ => 0));
        Assert.Equal(1376, BasicKillOffers.PickCourier(courier, courierAgent, NoneDone, Now, AllStart, _ => 1));
        Assert.Equal(1376, BasicKillOffers.PickMining(mining, miningAgent, new Dictionary<long, DateTimeOffset> { [891] = Now },
            Now, AllStart, _ => true, _ => 0));
        Assert.Equal(1376, BasicKillOffers.PickCourier(courier, courierAgent, new Dictionary<long, DateTimeOffset> { [891] = Now },
            Now, AllStart, _ => 0));
    }

    [Fact]
    public void A_mission_whose_dungeon_cannot_start_is_not_offered()
    {
        Assert.Equal(3319, BasicKillOffers.Pick(Catalog, Agent(5), NoneDone, Now, dungeon => dungeon != 2147));
    }

    [Fact]
    public void A_mission_completed_within_the_replay_delay_is_not_offered_again()
    {
        Assert.Equal(3319, BasicKillOffers.Pick(Catalog, Agent(5), new Dictionary<long, DateTimeOffset> { [3318] = Now - TimeSpan.FromHours(1) }, Now, AllStart));
    }

    [Fact]
    public void A_level_4_agent_offers_a_level_4_mission()
    {
        Assert.Equal(891, BasicKillOffers.Pick(Catalog, Agent(4), NoneDone, Now, AllStart));
    }

    private static SdeRow Part(long id, string name, bool courier = false, long? faction = null) => new(id, JsonDocument.Parse(
        "{\"_key\": " + id + ", \"name\": {\"en\": \"" + name + "\"}, \"nameID\": " + (id + 100000) + (faction is null ? "" : ", \"factionID\": " + faction) +
        (courier ? ", \"courierMission\": {\"objectiveTypeID\": 34, \"objectiveQuantity\": 1}}" : ", \"killMission\": {\"dungeonID\": " + id + ", \"objectiveQuantity\": 0}}")).RootElement.Clone());

    /// <summary>A story of three parts with a courier job in the middle, made of missions the committed tags call level 4 (the later the part, the lower the ID), and a mission of its own.</summary>
    private static MissionStaticCatalog Story(long? firstFaction = null, long? secondFaction = null) => MissionStaticCatalog.FromRows(3405148,
        [Part(891, "A Tale - The End (3 of 3)"), Part(892, "A Tale \u2013 Under Way (2 of 3)", courier: true, faction: secondFaction),
            Part(899, "A Tale - The Start (1 of 3)", faction: firstFaction), Kill(1376, 2189)], []);

    [Fact]
    public void An_agent_begins_a_story_with_its_first_part_and_goes_on_part_by_part()
    {
        var story = Story();
        Assert.Equal(899, BasicKillOffers.Pick(story, Agent(4), NoneDone, Now, AllStart, _ => 0));
        Assert.Null(BasicKillOffers.PickCourier(story, Agent(4, division: 22, kind: "courier"), NoneDone, Now, AllStart));
        Assert.Equal(892, BasicKillOffers.PickNextPart(story, Agent(4), 899, AllStart));
        Assert.Equal(891, BasicKillOffers.PickNextPart(story, Agent(4), 892, AllStart));
        Assert.Null(BasicKillOffers.PickNextPart(story, Agent(4), 891, AllStart));
        Assert.Null(BasicKillOffers.PickNextPart(story, Agent(4), 1376, AllStart));
        Assert.Null(BasicKillOffers.PickNextPart(story, Agent(3), 899, AllStart));
        Assert.Null(BasicKillOffers.PickNextPart(story, Agent(4), 892, dungeon => dungeon != 891));
    }

    [Fact]
    public void A_later_part_is_offered_on_its_own_when_no_part_leads_to_it()
    {
        // the site of the first part cannot be flown: the courier part begins the story, and the last part stays behind it
        Assert.Equal(1376, BasicKillOffers.Pick(Story(), Agent(4), NoneDone, Now, dungeon => dungeon != 899));
        Assert.Equal(892, BasicKillOffers.PickCourier(Story(), Agent(4, division: 22, kind: "courier"), NoneDone, Now, dungeon => dungeon != 899));
        var tail = MissionStaticCatalog.FromRows(3405148, [Part(891, "A Tale - The End (3 of 3)"), Kill(1376, 2189)], []);
        Assert.Equal(891, BasicKillOffers.Pick(tail, Agent(4), NoneDone, Now, AllStart, _ => 0));
    }

    [Fact]
    public void Parts_of_different_factions_are_not_one_story()
    {
        Assert.Empty(Story(500001, 500002).Chains.Next(899));
        Assert.Equal([892L], Story(500001, 500001).Chains.Next(899));
        Assert.Equal([892L], Story(500001).Chains.Next(899));
    }

    [Fact]
    public void Only_basic_security_agents_offer_these_missions()
    {
        Assert.Null(BasicKillOffers.Pick(Catalog, Agent(5, type: 9), NoneDone, Now, AllStart));
        Assert.Null(BasicKillOffers.Pick(Catalog, Agent(5, division: 22, kind: "courier"), NoneDone, Now, AllStart));
        Assert.Null(BasicKillOffers.Pick(MissionStaticCatalog.Unavailable("no build"), Agent(5), NoneDone, Now, AllStart));
    }
}
