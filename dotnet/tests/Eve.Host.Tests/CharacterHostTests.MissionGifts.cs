using Eve.Agents;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task Accepting_a_mission_at_the_agent_hands_over_its_items_and_a_quit_leaves_them()
    {
        // the last kill step of an epic arc (a supply crate), and a courier mission of a career agent (a blueprint)
        const long arcAgent = 3020237, arcMission = 17186, careerAgent = 3018920, careerMission = 3105;
        const int crate = 93643, blueprint = 946;
        await using var rig = await CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var sink = new RecordingPacketSink();
        var session = new ClientSession { CharacterId = character, UserId = 1, Sink = sink };
        session.Set("charid", new PyLong(character));
        rig.Sessions.Enter(character, session);
        var agents = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("agentMgr"));
        var store = new AgentMissionStore(rig.Source, rig.AgentsSchema);
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        var sde = new SdeReader(rig.Source);
        var catalog = await MissionStaticCatalog.LoadAsync(new SdeReader(rig.Source, MissionStaticCatalog.DefaultSchema));
        var now = DateTimeOffset.UtcNow;

        var arcStation = await StationOfAsync(arcAgent);
        await TakeAsync(arcAgent, arcMission, arcStation, "first");
        var first = Assert.Single(await items.InLocationAsync(arcStation, character));
        Assert.Equal((crate, ItemFlags.Hangar, 1L, false), (first.TypeId, first.Flag, first.Quantity, first.Singleton));
        Assert.Contains("\"crateLoot\"", first.CustomInfo);
        Assert.Single(Notifications(sink), notification => notification.Name == "OnItemChange");

        // a quit leaves the items with the pilot, and the mission taken again hands them over again
        await store.QuitAsync(character, arcAgent, now, "gift:quit");
        Assert.Single(await items.InLocationAsync(arcStation, character));
        await TakeAsync(arcAgent, arcMission, arcStation, "second");
        Assert.Equal(2, (await items.InLocationAsync(arcStation, character)).Where(item => item.TypeId == crate).Sum(item => item.Quantity));

        var careerStation = await StationOfAsync(careerAgent);
        await TakeAsync(careerAgent, careerMission, careerStation, "career");
        var copy = Assert.Single(await items.InLocationAsync(careerStation, character), item => item.TypeId == blueprint);
        Assert.Equal((true, true, (int?)5), (copy.Singleton, copy.BlueprintCopy, copy.BlueprintRuns));

        async Task<long> StationOfAsync(long agent) =>
            (await sde.ReadAsync("npcCharacters", [agent])).Single().Doc.GetProperty("locationID").GetInt64();

        async Task TakeAsync(long agent, long missionId, long station, string key)
        {
            session.Set("stationid", new PyLong(station));
            var mission = catalog.Mission(missionId)!;
            await store.OfferAsync(character, agent, new AgentMissionContent(mission.MissionId, mission.NameId, mission.NameEn, "encounter", false), now, $"gift:{key}");
            await CallAsync(agents, "MachoBindObject", session, new PyInt(agent),
                Py.Tuple(new PyStr("DoAction"), Py.Tuple(new PyInt(AgentDialogueToken.Accept)), PyNone.Instance));
            Assert.Equal(AgentMissionState.Accepted, (await store.ReadAsync(character, agent))!.State);
        }
    }
}
