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
    public async Task The_agent_window_learns_which_ships_the_gates_of_a_site_take()
    {
        const int rifter = 587, raven = 638, capsule = 670;
        await using var rig = await CharacterHostRig.CreateAsync();
        var session = new ClientSession { CharacterId = await rig.CreateCharacterAsync(), UserId = 1, Sink = new RecordingPacketSink() };
        var agents = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("agentMgr"));

        // the last gate of Pith Merchant Depot takes frigates and destroyers
        var special = await RestrictionsAsync(43);
        Assert.Contains(rifter, special.Allowed);
        Assert.Contains(raven, special.Restricted);
        Assert.True(special.NonDefault);

        // a gate without a list of its own takes every ship but the capitals and the capsule
        var normal = await RestrictionsAsync(43, 596411);
        Assert.Contains(raven, normal.Allowed);
        Assert.Contains(capsule, normal.Restricted);
        Assert.False(normal.NonDefault);

        // a site without a gate has none
        Assert.IsType<PyNone>(await AskAsync(1));

        Task<PyValue> AskAsync(params long[] arguments) => CallAsync(agents, "GetDungeonShipRestrictions", session, [.. arguments.Select(argument => (PyValue)new PyLong(argument))]);

        async Task<(long[] Allowed, long[] Restricted, bool NonDefault)> RestrictionsAsync(params long[] arguments)
        {
            var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(await AskAsync(arguments)).Args).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
            long[] Types(string name) => [.. Assert.IsType<PyList>(fields[name]).Items.Select(item => ((PyInt)item).Value)];
            return (Types("allowedShipTypes"), Types("restrictedShipTypes"), fields["nonDefaultShipRestrictions"] is PyBool { Value: true });
        }
    }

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
