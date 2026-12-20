using System.Globalization;

namespace Eve.Services.Core;

/// <summary>
/// The second-decline fallback standing loss. EveJS v0.12.9 applies the level's raw agent reward as a negative change
/// and one tenth of it to the corporation for every mission outcome, including important and non-basic agents.
/// CCP's exact per-mission decline magnitude is not present in the pinned SDE.
/// </summary>
public static class AgentMissionStandingRules
{
    private static readonly double[] AgentStandingByLevel = [0, 0.01, 0.014, 0.02, 0.028, 0.036];
    // EveJS standingRuntime.js applies four percent of the ordinary corporation gain to its faction.
    private const double DerivedFactionFactor = 0.04;

    internal static IReadOnlyList<MissionStandingGain> CompletionGainsFor(
        MissionStatic mission, long agentId, long? corporationId, ApproximateMissionBasicReward? basic,
        int? missionLevel = null, long? ordinaryFactionId = null)
    {
        var message = string.IsNullOrWhiteSpace(mission.NameEn) ? "Agent mission standing" : mission.NameEn;
        if (mission.ExtraStandings.Count > 0)
            return mission.ExtraStandings.Select(item => new MissionStandingGain(item.Id, item.Value / 10, false, message)).ToArray();
        if (corporationId is not > 0)
            return [];
        // The reference's ordinary level-one completion grants 1% to the agent and 1.8% to the corporation.
        // This standing reward does not imply a fallback wallet payment.
        (double Agent, double Corporation)? increase = basic is not null ? (basic.AgentIncrease, basic.CorporationIncrease)
            : mission.HasStandingRewards && missionLevel == 1 ? (AgentStandingByLevel[1], 0.018) : null;
        if (increase is not { } gains) return [];
        var agentGain = new MissionStandingGain(agentId, gains.Agent, true, message);
        var corporationGain = new MissionStandingGain(corporationId.Value, gains.Corporation, true, message);
        if (ordinaryFactionId is not > 0 || gains.Corporation == 0)
            return [agentGain, corporationGain];

        return [agentGain, corporationGain,
            new MissionStandingGain(ordinaryFactionId.Value, gains.Corporation * DerivedFactionFactor, true,
                "Derived standings", corporationId)];
    }

    public static IReadOnlyList<MissionStandingGain> PreviewGainsFor(
        MissionStatic mission, AgentMissionAgentData agent, ApproximateMissionBasicReward? basic, int? missionLevel = null) =>
        CompletionGainsFor(mission, agent.AgentId, agent.CorporationId, basic, missionLevel,
                OrdinaryFaction(agent.AgentTypeId, agent.ImportantMission, agent.FactionId))
            .Where(gain => gain.EntityId > 0 && (gain.EntityId == agent.AgentId ||
                gain.EntityId == agent.CorporationId || gain.EntityId == agent.FactionId))
            .ToArray();

    internal static long? OrdinaryFaction(long agentTypeId, bool important, long? factionId) =>
        agentTypeId == AgentMissionKindRules.TypeBasicAgent && !important ? factionId : null;

    /// <summary>Returns the reference's direct agent and corporation raw changes for a supported agent level.</summary>
    public static IReadOnlyList<MissionStandingGain> DeclinePenaltyFor(
        AgentMissionAgentData agent, Eve.Agents.AgentMissionContent content)
    {
        if (agent.Level is < 1 or > 5)
            return [];

        var agentLoss = -AgentStandingByLevel[agent.Level];
        var message = string.IsNullOrWhiteSpace(content.Title)
            ? content.MissionId.ToString(CultureInfo.InvariantCulture)
            : content.Title.Trim();
        return
        [
            new MissionStandingGain(agent.CorporationId, agentLoss / 10, Diminishing: true, message),
            new MissionStandingGain(agent.AgentId, agentLoss, Diminishing: true, message),
        ];
    }
}
