using Eve.Agents;

namespace Eve.Services.Core;

/// <summary>




/// </summary>
public static class BasicKillOffers
{
    /// <summary>Security agents from levels 1 through 5 can receive basic kill missions.</summary>
    public const long MinLevel = 1;

    public const long MaxLevel = 5;

    /// <summary>
    /// shortcut: the replay delay after a completion is EveJS's REPLAY_DELAY_MS (4 h, missionRuntimeState.js:26), not read from the client's
    /// replay rule; upgrade when the client's rule is read.
    /// </summary>
    public static readonly TimeSpan ReplayDelay = AgentMissionStore.DeclineReplayDelay;


    public static long? Pick(
        MissionStaticCatalog catalog,
        AgentMissionAgentData agent,
        IReadOnlyDictionary<long, DateTimeOffset> completedAt,
        DateTimeOffset now,
        Func<long, bool> canStartDungeon,
        Func<int, int>? selectIndex = null)
    {
        if (!catalog.IsLoaded) return null;
        if (agent.AgentTypeId != AgentMissionKindRules.TypeBasicAgent || agent.MissionKind != "encounter") return null;
        if (agent.Level is < MinLevel or > MaxLevel) return null;

        var candidates = new List<long>();
        foreach (var mission in catalog.Missions)
        {
            if (mission.Kill?.DungeonId is not { } dungeonId) continue;
            if (catalog.Level(mission.MissionId).Level is not { } level || level != agent.Level) continue;
            if (catalog.MissionAvailability(mission.MissionId).ArcId is not null) continue;
            if (completedAt.TryGetValue(mission.MissionId, out var at) && at + ReplayDelay > now) continue;
            if (!canStartDungeon(dungeonId)) continue;
            if (catalog.Chains.IsContinuation(mission.MissionId, id => CanBeOffered(catalog, id, canStartDungeon))) continue;
            candidates.Add(mission.MissionId);
        }
        if (candidates.Count == 0) return null;
        candidates.Sort();
        return candidates[(selectIndex ?? Random.Shared.Next)(candidates.Count)];
    }

    /// <summary>



    /// </summary>
    public static long? PickMining(MissionStaticCatalog catalog, AgentMissionAgentData agent, IReadOnlyDictionary<long, DateTimeOffset> completedAt,
        DateTimeOffset now, Func<long, bool> canStartDungeon, Func<long, bool> isMining, Func<int, int>? selectIndex = null)
    {
        if (!catalog.IsLoaded || agent.AgentTypeId != AgentMissionKindRules.TypeBasicAgent || agent.MissionKind != "mining") return null;
        if (MissionCourierRules.JumpRange(agent.Level) is null) return null;

        var candidates = new List<long>();
        foreach (var mission in catalog.Missions)
        {
            if (mission.Kill?.DungeonId is not { } dungeonId || !isMining(mission.MissionId)) continue;
            if (catalog.Level(mission.MissionId).Level is not { } level || level != agent.Level) continue;
            if (catalog.MissionAvailability(mission.MissionId).ArcId is not null) continue;
            if (completedAt.TryGetValue(mission.MissionId, out var at) && at + ReplayDelay > now) continue;
            if (!canStartDungeon(dungeonId)) continue;
            if (catalog.Chains.IsContinuation(mission.MissionId, id => CanBeOffered(catalog, id, canStartDungeon))) continue;
            candidates.Add(mission.MissionId);
        }
        if (candidates.Count == 0) return null;
        candidates.Sort();
        return candidates[(selectIndex ?? Random.Shared.Next)(candidates.Count)];
    }

    /// <summary>


    /// (241 of the 1155 courier records carry one, levels 1 to 4); a level the destination rule does not state gets no offer.
    /// </summary>
    public static long? PickCourier(MissionStaticCatalog catalog, AgentMissionAgentData agent, IReadOnlyDictionary<long, DateTimeOffset> completedAt, DateTimeOffset now,
        Func<long, bool>? canStart = null, Func<int, int>? selectIndex = null)
    {
        var canStartDungeon = canStart ?? (_ => true);
        if (!catalog.IsLoaded || agent.AgentTypeId != AgentMissionKindRules.TypeBasicAgent || agent.MissionKind != "courier") return null;
        if (MissionCourierRules.JumpRange(agent.Level) is null) return null;

        var candidates = new List<long>();
        foreach (var mission in catalog.Missions)
        {
            if (mission.Courier is null) continue;
            if (catalog.Level(mission.MissionId).Level is not { } level || level != agent.Level) continue;
            if (catalog.MissionAvailability(mission.MissionId).ArcId is not null) continue;
            if (completedAt.TryGetValue(mission.MissionId, out var at) && at + ReplayDelay > now) continue;
            if (catalog.Chains.IsContinuation(mission.MissionId, id => CanBeOffered(catalog, id, canStartDungeon))) continue;
            candidates.Add(mission.MissionId);
        }
        if (candidates.Count == 0) return null;
        candidates.Sort();
        return candidates[(selectIndex ?? Random.Shared.Next)(candidates.Count)];
    }

    /// <summary>
    /// The next part of the story whose last part the pilot has just completed for this agent (<see cref="MissionChains"/>): an agent goes on with it before anything
    /// else, whether the part is a fight or a courier job. Null when the mission had no next part or none of its versions can be offered. A part the pilot declined,
    /// failed or quit ends the story, so the caller asks only when the last mission with the agent was completed.
    /// </summary>
    public static long? PickNextPart(MissionStaticCatalog catalog, AgentMissionAgentData agent, long completedMissionId, Func<long, bool> canStartDungeon)
    {
        if (!catalog.IsLoaded || agent.AgentTypeId != AgentMissionKindRules.TypeBasicAgent) return null;
        if (catalog.Level(completedMissionId).Level is not { } level || level != agent.Level) return null;
        foreach (var next in catalog.Chains.Next(completedMissionId))
        {
            if (catalog.Mission(next)?.Courier is not null && MissionCourierRules.JumpRange(agent.Level) is null) continue;
            if (CanBeOffered(catalog, next, canStartDungeon)) return next;
        }
        return null;
    }

    private static bool CanBeOffered(MissionStaticCatalog catalog, long missionId, Func<long, bool> canStartDungeon) =>
        catalog.Mission(missionId) is { } mission && (mission.Kill?.DungeonId is { } dungeonId ? canStartDungeon(dungeonId) : mission.Courier is not null);
}
