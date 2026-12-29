using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Services.Core;

namespace Eve.Host;

/// <summary>Projects durable research projects into the seven-column rows read by the V24.01 research browser.</summary>
internal static class AgentResearchJournalRows
{
    public static async ValueTask<JsonArray?> ReadAsync(
        ResearchProjectStore projects,
        IReadOnlyDictionary<long, AgentMissionAgentData> agentsById,
        long characterId,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        Func<long, long, DateTimeOffset, CancellationToken, ValueTask<ResearchProject?>>? refresh = null)
    {
        var projectsForCharacter = await projects.ReadAllAsync(characterId, cancellationToken);
        var rows = new JsonArray();
        foreach (var saved in projectsForCharacter)
        {
            if (!agentsById.TryGetValue(saved.AgentId, out var agent)) continue;
            var project = refresh is null ? saved : await refresh(characterId, saved.AgentId, now, cancellationToken);
            if (project is null) continue;
            rows.Add(new JsonArray(
                JsonValue.Create(agent.AgentId),
                JsonValue.Create(project.SkillTypeId),
                JsonValue.Create(project.PointsPerDay),
                JsonValue.Create(ResearchProjectStore.AccruedPoints(project, now)),
                JsonValue.Create(agent.Level),
                JsonValue.Create(0),
                agent.StationId is > 0 ? JsonValue.Create(agent.StationId.Value) : null));
        }
        return rows;
    }
}
