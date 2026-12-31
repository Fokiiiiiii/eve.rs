using System.Text.Json;
using Eve.Agents;
using Eve.Data;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Npgsql;

namespace Eve.Services.Core.Tests;

/// <summary>
/// </summary>
public class EpicArcDialogueTests
{
    private const long Pilot = 140000021;
    private const long Agent = 5001;
    private static readonly DateTimeOffset Start = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    private const string Arc = """
        {"_key": 9001, "name": {"en": "Fixture Arc"}, "arcRestartInterval": 129600,
         "missions": [
           {"_key": 9101, "agentID": 5001, "nextMissions": [9102]},
           {"_key": 9102, "agentID": 5001, "nextMissions": [9104]},
           {"_key": 9104, "agentID": 5001, "nextMissions": []}
         ]}
        """;

    [AgentsPgFact]
    public async Task The_arc_offers_its_current_step_and_the_next_after_completion_through_the_dialogue()
    {
        var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "arcdlg_" + Guid.NewGuid().ToString("N")[..12];
        await using var cleanup = new Cleanup(source, schema);
        await AgentMissionStore.MigrateAsync(source, schema);
        var store = new AgentMissionStore(source, schema);
        var catalog = MissionStaticCatalog.FromRows(
            3405148,
            new long[] { 9101, 9102, 9104 }.Select(id => new SdeRow(id, JsonDocument.Parse($$"""{"_key": {{id}}, "name": {"en": "Step {{id}}"}, "nameID": {{id + 1000}}}""").RootElement.Clone())).ToArray(),
            [new SdeRow(9001, JsonDocument.Parse(Arc).RootElement.Clone())],
            includeUnavailableArcs: true,
            siteStatus: new Dictionary<long, string> { [9101] = MissionSiteStatus.Generic, [9102] = MissionSiteStatus.Generic },
            includeGenericArcs: true);
        var now = Start;
        var sources = new AgentDialogueSources(
            store,
            (_, _, _, _, _) => ValueTask.FromResult(new AgentStandings(0, 0, 0)),
            (_, _, _) => ValueTask.FromResult(0),
            _ => 0,
            async (agent, characterId, ct) =>
            {
                var completed = await store.ReadCompletedAsync(characterId, ct);
                return EpicArcOffers.Pick(catalog, agent.AgentId, completed, now) is { } missionId
                    ? new AgentMissionContent(missionId, catalog.Mission(missionId)!.NameId, catalog.Mission(missionId)!.NameEn, "", false)
                    : null;
            },
            () => now);
        var machine = new AgentDialogueMachine(sources);
        var agentData = new AgentMissionAgentData(
            AgentId: Agent, AgentTypeId: 2, DivisionId: 22, Level: 1, StationId: 60000001, CorporationId: 1000001,
            IsLocatorAgent: false, IsInSpace: false, CareerId: null, ImportantMission: false, MissionKind: "courier",
            MissionTypeLabel: "courier", SpecialityId: null, StationTypeId: null, BloodlineId: null, SolarSystemId: 30000001,
            DungeonId: null, SpawnPointId: null, TypeId: null);

        await machine.DoActionAsync(Pilot, agentData, new PyInt(AgentDialogueToken.Request), true, default);
        Assert.Equal(9101, (await store.ReadAsync(Pilot, Agent))!.Content.MissionId);

        await machine.DoActionAsync(Pilot, agentData, new PyInt(AgentDialogueToken.Accept), true, default);
        Assert.Equal(AgentMissionState.Accepted, (await store.ReadAsync(Pilot, Agent))!.State);

        now = Start + TimeSpan.FromHours(1);
        await store.CompleteAsync(Pilot, Agent, now, "complete:9101");
        await machine.DoActionAsync(Pilot, agentData, new PyInt(AgentDialogueButton.ViewMission), true, default);
        Assert.Equal(9102, (await store.ReadAsync(Pilot, Agent))!.Content.MissionId);
        var history = AgentMissionStoreRecords.EpicHistory(catalog,
            await store.ReadTransitionsAsync(Pilot, [9101, 9102], default));
        var first = history.StepsByArc["9001"]!["9101"]!;
        Assert.Equal(Start.ToFileTime(), first["acceptedDate"]!.GetValue<long>());
        Assert.Equal(now.ToFileTime(), first["completedDate"]!.GetValue<long>());
        Assert.Null(history.StepsByArc["9001"]!["9102"]!["acceptedDate"]);
    }

    [AgentsPgFact]
    public async Task A_branch_action_persists_the_chosen_successor_before_the_talk_step_completes()
    {
        var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "arcchoice_" + Guid.NewGuid().ToString("N")[..12];
        await using var cleanup = new Cleanup(source, schema);
        await AgentMissionStore.MigrateAsync(source, schema);
        var store = new AgentMissionStore(source, schema);
        var catalog = BranchCatalog();
        var agent = new AgentMissionAgentData(Agent, 10, 22, 1, 100, 200, false, false, null, true,
            "", "", null, null, null, 300, null, null, null);
        await store.OfferAsync(Pilot, Agent, new(9101, 0, "Step", "", true), Start, "offer");
        await store.AcceptAsync(Pilot, Agent, Start, "accept");
        var sources = new AgentDialogueSources(store, (_, _, _, _, _) => ValueTask.FromResult(new AgentStandings(0, 0, 0)),
            (_, _, _) => ValueTask.FromResult(0), _ => 0, (_, _, _) => ValueTask.FromResult<AgentMissionContent?>(null),
            () => Start, DialogueBranches: catalog.DialogueBranches);
        var machine = new AgentDialogueMachine(sources);
        var greeting = await machine.DoActionAsync(Pilot, agent, PyNone.Instance, true, default);
        Assert.Equal(2, greeting.BranchActions.Count);
        await machine.DoActionAsync(Pilot, agent, new PyInt(-9999), true, default);
        Assert.Null((await store.ReadAsync(Pilot, Agent))!.ChosenSuccessorId);
        var selected = Assert.IsType<PyTuple>(greeting.BranchActions[1]).Items[0];
        await machine.DoActionAsync(Pilot, agent, selected, true, default);
        Assert.Equal(9104, (await store.ReadAsync(Pilot, Agent))!.ChosenSuccessorId);
        await store.CompleteAsync(Pilot, Agent, Start.AddMinutes(1), "complete");
        var reopened = await new AgentMissionStore(source, schema).ReadAsync(Pilot, Agent);
        Assert.Equal(9104, catalog.SelectedBranch(catalog.Mission(9102)!, reopened).MissionId);
    }

    [AgentsPgFact]
    public async Task A_remote_mission_is_turned_in_away_from_its_agent_and_another_is_not()
    {
        var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "arcremote_" + Guid.NewGuid().ToString("N")[..12];
        await using var cleanup = new Cleanup(source, schema);
        await AgentMissionStore.MigrateAsync(source, schema);
        var store = new AgentMissionStore(source, schema);
        var catalog = MissionStaticCatalog.FromRows(1, [], []);
        var turnedIn = new List<long>();
        var sources = new AgentDialogueSources(store, (_, _, _, _, _) => ValueTask.FromResult(new AgentStandings(0, 0, 0)),
            (_, _, _) => ValueTask.FromResult(0), _ => 0, (_, _, _) => ValueTask.FromResult<AgentMissionContent?>(null),
            () => Start,
            OnMissionTurnIn: (_, agentId, _) => { turnedIn.Add(agentId); return ValueTask.FromResult<long?>(null); },
            CanCompleteRemotely: mission => catalog.CanCompleteRemotely(mission.Content.MissionId));
        var machine = new AgentDialogueMachine(sources);
        foreach (var (agentId, missionId, remote) in new[] { (Agent, 14117L, true), (Agent + 1, 14118L, false) })
        {
            var agent = new AgentMissionAgentData(agentId, 10, 22, 1, 100, 200, false, false, null, true,
                "", "", null, null, null, 300, null, null, null);
            await store.OfferAsync(Pilot, agentId, new(missionId, 0, "Step", "", true), Start, $"offer:{agentId}");
            await store.AcceptAsync(Pilot, agentId, Start, $"accept:{agentId}");
            await store.MarkObjectiveCompletedAsync(Pilot, agentId, Start, $"objective:{agentId}");

            var away = await machine.DoActionAsync(Pilot, agent, PyNone.Instance, false, default);
            Assert.Equal(remote, away.Actions.Any(action => action.ButtonType == AgentDialogueButton.CompleteRemotely));
            var present = await machine.DoActionAsync(Pilot, agent, PyNone.Instance, true, default);
            Assert.Contains(present.Actions, action => action.ButtonType == AgentDialogueButton.Complete);
            await machine.DoActionAsync(Pilot, agent, new PyInt(AgentDialogueToken.CompleteReady), false, default);
        }
        Assert.Equal([Agent], turnedIn);
    }

    private static MissionStaticCatalog BranchCatalog() => MissionStaticCatalog.FromRows(1,
        new long[] { 9101, 9102, 9104 }.Select(id => new SdeRow(id, JsonSerializer.SerializeToElement(new { name = new { en = $"Step {id}" } }))).ToArray(),
        [new SdeRow(9001, JsonDocument.Parse(Arc.Replace("[9102]", "[9102,9104]", StringComparison.Ordinal)).RootElement.Clone())],
        includeUnavailableArcs: true);

    [Fact]
    public void The_selected_sibling_replaces_the_default_offer_only_for_its_own_branch()
    {
        var catalog = BranchCatalog();
        var parent = new AgentMissionRecord(Pilot, Agent, AgentMissionState.Completed, new(9101, 0, "", "", true),
            Start, null, Start, Start.AddMinutes(1), null, null, ChosenSuccessorId: 9104);
        Assert.Equal(new long[] { 9102, 9104 }, catalog.DialogueBranches(9101, Agent).Select(m => m.MissionId));
        Assert.Equal(9104, catalog.SelectedBranch(catalog.Mission(9102)!, parent).MissionId);
        Assert.Equal(9101, catalog.SelectedBranch(catalog.Mission(9101)!, parent).MissionId);
        Assert.Empty(catalog.DialogueBranches(9101, Agent + 1));
    }

    private sealed class Cleanup(NpgsqlDataSource source, string schema) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using (var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE"))
            {
                await drop.ExecuteNonQueryAsync();
            }
            await source.DisposeAsync();
        }
    }
}
