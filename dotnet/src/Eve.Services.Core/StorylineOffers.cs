using Eve.Agents;
using Npgsql;
using System.Text.RegularExpressions;

namespace Eve.Services.Core;

/// <summary>

/// offers the lowest storyline trade mission the character has not completed. The offer is marked made when the character accepts it; a declined or

/// </summary>
public sealed partial class StorylineOffers(AgentMissionStore store, StorylineCounters counters, MissionStaticCatalog catalog, Func<long, bool> isTrade,
    IReadOnlyDictionary<long, long> factionOfCorporation)
{
    private readonly IReadOnlyList<(MissionStatic Mission, long? Previous)> _pool = TradePool(catalog, isTrade);

    public static bool IsStorylineAgent(AgentMissionAgentData agent) =>
        agent.AgentTypeId == AgentMissionKindRules.TypeGenericStorylineMissionAgent || agent.AgentTypeId == AgentMissionKindRules.TypeStorylineMissionAgent;


    public async Task<AgentMissionContent?> PickAsync(AgentMissionAgentData agent, long characterId, CancellationToken cancellationToken = default)
    {
        if (!IsStorylineAgent(agent) || await DueAsync(agent, characterId, cancellationToken) is not { } due) return null;
        return await PickForLevelAsync(agent, characterId, due.Level, cancellationToken);
    }

    public async Task<AgentMissionContent?> PickForLevelAsync(AgentMissionAgentData agent, long characterId, long level,
        CancellationToken cancellationToken = default)
    {
        if (!IsStorylineAgent(agent) || !factionOfCorporation.TryGetValue(agent.CorporationId, out var faction) || faction <= 0)
            return null;
        var completed = (await store.ReadCompletedAsync(characterId, cancellationToken)).Select(item => item.MissionId).ToHashSet();
        var mission = PickTradeForLevel(_pool, completed, catalog, faction, level);
        if (mission is null) return null;
        return new AgentMissionContent(mission.MissionId, mission.NameId, mission.NameEn, agent.MissionKind, agent.ImportantMission,
            mission.ExpirationMinutes);
    }

    [GeneratedRegex(@"^(.+?)(?: - .*?)?\s*\((\d+) of (\d+)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpisodeTitle();

    private static (string Series, int Part, int Total, long? Faction)? Episode(MissionStatic mission)
    {
        var match = EpisodeTitle().Match(mission.NameEn);
        return match.Success && int.TryParse(match.Groups[2].Value, out var part) && int.TryParse(match.Groups[3].Value, out var total)
            ? (match.Groups[1].Value.Trim(), part, total, mission.FactionId) : null;
    }

    internal static IReadOnlyList<(MissionStatic Mission, long? Previous)> TradePool(MissionStaticCatalog catalog, Func<long, bool> isTrade)
    {
        var missions = catalog.Missions.Where(m => !catalog.IsEpicArcStep(m.MissionId))
            .Select(m => (Mission: m, Episode: Episode(m))).ToArray();
        var episodes = missions.Where(m => m.Episode.HasValue).ToLookup(m => m.Episode!.Value, m => m.Mission.MissionId);
        var pool = new List<(MissionStatic, long?)>();
        foreach (var (mission, episode) in missions.OrderBy(m => m.Mission.MissionId))
        {
            if (mission.Courier is null || !isTrade(mission.MissionId)) continue;
            if (episode is not { Part: > 1 } step) pool.Add((mission, null));
            else
            {
                var previous = episodes[(step.Series, step.Part - 1, step.Total, step.Faction)].Take(2).ToArray();
                if (previous.Length == 1) pool.Add((mission, previous[0]));
            }
        }
        return pool;
    }

    internal static MissionStatic? PickTrade(IReadOnlyList<(MissionStatic Mission, long? Previous)> pool, IReadOnlySet<long> completed,
        Func<MissionStatic, bool>? eligible = null) =>
        pool.FirstOrDefault(entry => !completed.Contains(entry.Mission.MissionId) &&
            (eligible is null || eligible(entry.Mission)) &&
            (entry.Previous is not { } previous || completed.Contains(previous))).Mission;


    internal static MissionStatic? PickTradeForLevel(IReadOnlyList<(MissionStatic Mission, long? Previous)> pool,
        IReadOnlySet<long> completed, MissionStaticCatalog catalog, long faction, long level)
    {
        bool Eligible(MissionStatic candidate) => catalog.Level(candidate.MissionId).Level == level &&
            (candidate.FactionId is not > 0 || candidate.FactionId == faction);
        return PickTrade(pool, completed, Eligible) ?? PickTrade(pool, new HashSet<long>(), Eligible);
    }

    public async Task MarkAcceptedAsync(AgentMissionAgentData agent, long characterId, CancellationToken cancellationToken = default)
    {
        if (!IsStorylineAgent(agent)) return;
        var record = await store.ReadAsync(characterId, agent.AgentId, cancellationToken);
        if (record is null || record.State != AgentMissionState.Accepted || !isTrade(record.Content.MissionId)) return;
        if (!factionOfCorporation.TryGetValue(agent.CorporationId, out var faction) ||
            catalog.Level(record.Content.MissionId).Level is not { } level) return;
        var (completed, offered) = await counters.ReadAsync(characterId, faction, level, cancellationToken);
        if (StorylineCounters.PendingOffers(completed, offered) > 0)
            await counters.MarkOfferedAsync(characterId, faction, level, cancellationToken);
    }

    /// <summary>Consumes a due storyline offer in the accepted-mission event transaction.</summary>
    public async Task MarkAcceptedAsync(
        AgentMissionAgentData agent, AgentMissionChange acceptance,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken = default)
    {
        if (acceptance.Action != "accepted" || !IsStorylineAgent(agent) || !isTrade(acceptance.MissionId) ||
            !factionOfCorporation.TryGetValue(agent.CorporationId, out var faction) || faction <= 0 ||
            catalog.Level(acceptance.MissionId).Level is not { } level) return;
        await counters.MarkOneDueOfferAsync(connection, transaction, acceptance.CharacterId, faction, level,
            acceptance.Reference, cancellationToken);
    }

    /// <summary>Applies a committed acceptance immediately; the same reference is safe when its durable event is replayed later.</summary>
    public async Task MarkAcceptedAsync(
        AgentMissionAgentData agent, AgentMissionChange acceptance, CancellationToken cancellationToken = default)
    {
        if (acceptance.Action != "accepted" || !IsStorylineAgent(agent) || !isTrade(acceptance.MissionId) ||
            !factionOfCorporation.TryGetValue(agent.CorporationId, out var faction) || faction <= 0 ||
            catalog.Level(acceptance.MissionId).Level is not { } level) return;
        await counters.MarkOneDueOfferAsync(acceptance.CharacterId, faction, level, acceptance.Reference, cancellationToken);
    }


    private async Task<(long FactionId, long Level)?> DueAsync(AgentMissionAgentData agent, long characterId, CancellationToken cancellationToken)
    {
        if (!factionOfCorporation.TryGetValue(agent.CorporationId, out var faction) || faction <= 0) return null;
        for (long level = 1; level <= 5; level++)
        {
            var (completed, offered) = await counters.ReadAsync(characterId, faction, level, cancellationToken);
            if (StorylineCounters.PendingOffers(completed, offered) > 0) return (faction, level);
        }
        return null;
    }
}
