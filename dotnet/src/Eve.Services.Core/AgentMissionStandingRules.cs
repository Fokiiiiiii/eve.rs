using System.Globalization;

namespace Eve.Services.Core;

/// <summary>
/// The second-decline fallback standing loss. EveJS v0.12.9 applies the level's raw agent reward as a negative change
/// and one tenth of it to the corporation for every mission outcome, including important and non-basic agents.
/// CCP's exact per-mission decline magnitude is not present in the pinned SDE.
/// </summary>
public static class AgentMissionStandingRules
{
    public const int SocialSkillTypeId = 3355;
    private const double SocialGainPerLevel = 0.05;
    private const double EstimatedCorporationToAgentRatio = 1.8;
    private static readonly double[] AgentStandingByLevel = [0, 0.01, 0.014, 0.02, 0.028, 0.036];
    // EveJS standingRuntime.js applies four percent of the ordinary corporation gain to its faction.
    private const double DerivedFactionFactor = 0.04;

    internal static IReadOnlyList<MissionStandingGain> CompletionGainsFor(
        MissionStatic mission, long agentId, long? corporationId, ApproximateMissionBasicReward? basic,
        int? missionLevel = null, long? ordinaryFactionId = null, int socialLevel = 0)
    {
        var message = string.IsNullOrWhiteSpace(mission.NameEn) ? "Agent mission standing" : mission.NameEn;
        if (mission.ExtraStandings.Count > 0)
            return mission.ExtraStandings.Select(item => new MissionStandingGain(item.Id, item.Value / 10, false, message)).ToArray();
        if (corporationId is not > 0)
            return [];
        var level = missionLevel.GetValueOrDefault();
        if (basic is null && (!mission.HasStandingRewards || level < 1 || level >= AgentStandingByLevel.Length))
            return [];
        // Where configured gains are absent, estimate corporation gain using the existing level-one ratio.
        var agentRaw = basic?.AgentIncrease ?? AgentStandingByLevel[level];
        var corporationRaw = basic?.CorporationIncrease ?? agentRaw * EstimatedCorporationToAgentRatio;
        var socialMultiplier = 1 + SocialGainPerLevel * Math.Clamp(socialLevel, 0, 5);
        var agentGain = new MissionStandingGain(agentId, agentRaw > 0 ? agentRaw * socialMultiplier : agentRaw, true, message);
        var corporationGain = new MissionStandingGain(corporationId.Value,
            corporationRaw > 0 ? corporationRaw * socialMultiplier : corporationRaw, true, message);
        if (ordinaryFactionId is not > 0 || corporationGain.Amount == 0)
            return [agentGain, corporationGain];

        return [agentGain, corporationGain,
            new MissionStandingGain(ordinaryFactionId.Value, corporationGain.Amount * DerivedFactionFactor, true,
                "Derived standings", corporationId)];
    }

    public static IReadOnlyList<MissionStandingGain> PreviewGainsFor(
        MissionStatic mission, AgentMissionAgentData agent, ApproximateMissionBasicReward? basic, int? missionLevel = null,
        int socialLevel = 0) =>
        CompletionGainsFor(mission, agent.AgentId, agent.CorporationId, basic, missionLevel,
                OrdinaryFaction(agent.AgentTypeId, agent.ImportantMission, agent.FactionId), socialLevel)
            .Where(gain => gain.EntityId > 0 && (gain.EntityId == agent.AgentId ||
                gain.EntityId == agent.CorporationId || gain.EntityId == agent.FactionId))
            .ToArray();

    internal static long? OrdinaryFaction(long agentTypeId, bool important, long? factionId) =>
        agentTypeId == AgentMissionKindRules.TypeBasicAgent && !important ? factionId : null;

    public static IReadOnlyList<MissionStandingGain> FailureLossesFor(
        AgentMissionAgentData agent, Eve.Agents.AgentMissionContent content)
    {
        if (content.IsAnomic) return [];

        // Ordinary quit and accepted-mission expiry share the observed direct standing losses.
        var message = MissionTitle(content);
        return
        [
            new MissionStandingGain(agent.CorporationId, -0.003505365, Diminishing: true, message),
            new MissionStandingGain(agent.AgentId, -0.04089592555998041, Diminishing: true, message),
        ];
    }

    private static string MissionTitle(Eve.Agents.AgentMissionContent content) =>
        string.IsNullOrWhiteSpace(content.Title)
            ? content.MissionId.ToString(CultureInfo.InvariantCulture)
            : content.Title.Trim();

    /// <summary>Returns the reference's direct agent and corporation raw changes for a supported agent level.</summary>
    public static IReadOnlyList<MissionStandingGain> DeclinePenaltyFor(
        AgentMissionAgentData agent, Eve.Agents.AgentMissionContent content)
    {
        if (content.IsAnomic || agent.Level is < 1 or > 5)
            return [];

        var agentLoss = -AgentStandingByLevel[agent.Level];
        var message = MissionTitle(content);
        return
        [
            new MissionStandingGain(agent.CorporationId, agentLoss / 10, Diminishing: true, message),
            new MissionStandingGain(agent.AgentId, agentLoss, Diminishing: true, message),
        ];
    }
}
