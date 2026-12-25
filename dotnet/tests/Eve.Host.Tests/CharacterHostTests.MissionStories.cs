using Eve.Agents;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    /// <summary>A level 1 security agent who sits in a station.</summary>
    private const long StoryAgent = 3008418;

    [PgFact]
    public async Task An_agent_goes_on_with_the_story_it_began_and_a_declined_part_ends_it()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var session = new ClientSession { CharacterId = character, UserId = 1, Sink = new RecordingPacketSink() };
        session.Set("charid", new PyLong(character));
        session.Set("stationid", new PyLong(rig.Station));
        var agents = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("agentMgr"));
        var store = new AgentMissionStore(rig.Source, rig.AgentsSchema);
        var catalog = await MissionStaticCatalog.LoadAsync(new SdeReader(rig.Source, MissionStaticCatalog.DefaultSchema));

        // the agent does not begin in the middle of a story
        await TalkAsync(AgentDialogueToken.Request);
        var first = (await store.ReadAsync(character, StoryAgent))!;
        Assert.Equal(AgentMissionState.Offered, first.State);
        Assert.False(catalog.Chains.IsContinuation(first.Content.MissionId, _ => true));

        // the pilot has done the first part of a story for the agent
        var opening = catalog.Missions.Where(mission => catalog.Level(mission.MissionId).Level == 1 && mission.Kill?.DungeonId is not null
                && !catalog.Chains.IsContinuation(mission.MissionId, _ => true) && catalog.Chains.Next(mission.MissionId).Count > 0)
            .OrderBy(mission => mission.MissionId).First();
        var now = DateTimeOffset.UtcNow;
        await store.RemoveOfferAsync(character, StoryAgent, now);
        await store.OfferAsync(character, StoryAgent, new AgentMissionContent(opening.MissionId, opening.NameId, opening.NameEn, "encounter", false), now, "story:offer");
        await store.AcceptAsync(character, StoryAgent, now, "story:accept");
        await store.CompleteAsync(character, StoryAgent, now, "story:complete");

        await TalkAsync(AgentDialogueToken.Request);
        var second = (await store.ReadAsync(character, StoryAgent))!;
        Assert.Equal(AgentMissionState.Offered, second.State);
        Assert.Equal(catalog.Chains.Next(opening.MissionId)[0], second.Content.MissionId);
        Assert.Equal(catalog.Mission(second.Content.MissionId)!.Courier is null ? "encounter" : "courier", second.Content.MissionTypeLabel);

        await store.DeclineAsync(character, StoryAgent, now, "story:decline");
        Assert.Equal((second.Content.MissionId, AgentMissionState.Declined), await store.ReadLastOutcomeAsync(character, StoryAgent));

        async Task TalkAsync(int action) =>
            await CallAsync(agents, "MachoBindObject", session, new PyInt(StoryAgent), Py.Tuple(new PyStr("DoAction"), Py.Tuple(new PyInt(action)), PyNone.Instance));
    }
}
