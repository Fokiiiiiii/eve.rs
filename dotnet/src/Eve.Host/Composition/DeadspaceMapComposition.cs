using System.Text.Json;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private readonly object deadspaceMapGate = new();
    private DeadspaceMapReadModel? deadspaceMap;
    private readonly Dictionary<string, Task<PyValue>> deadspaceAgentRows = new(StringComparer.Ordinal);

    private async ValueTask<PyValue> ReadDeadspaceComplexesAsync(ServiceCall call)
    {
        if (spaceSessions is not { } space || cosmicSites is not { } sites)
            return PyNone.Instance;
        DeadspaceMapReadModel model;
        lock (deadspaceMapGate)
            model = deadspaceMap ??= new(sites.ActiveAsync, sites.Templates, space.WarpAuthority, now,
                dungeonReadModel.ReadEditorCatalogAsync);
        return await model.ComplexesAsync(call.Session, DeadspaceMapLanguage(call), call.Cancellation);
    }

    private async ValueTask<PyValue> ReadDeadspaceAgentsAsync(ServiceCall call)
    {
        var language = DeadspaceMapLanguage(call);
        Task<PyValue> rows;
        lock (deadspaceMapGate)
        {
            if (!deadspaceAgentRows.TryGetValue(language, out rows!) || rows.IsFaulted || rows.IsCanceled)
                deadspaceAgentRows[language] = rows = LoadDeadspaceAgentsAsync(language);
        }
        return await rows.WaitAsync(call.Cancellation);
    }

    private static string DeadspaceMapLanguage(ServiceCall call)
    {
        var requested = JsSemantics.StringValue(call.Arg(0));
        return requested is "de" or "es" or "fr" or "ja" or "ko" or "ru" or "zh" ? requested : "en";
    }

    private async Task<PyValue> LoadDeadspaceAgentsAsync(string language)
    {
        var localized = npcCharacterRows.Where(row => agentsInSpaceById.ContainsKey(row.Key) &&
                row.Doc.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.Object)
            .ToDictionary(row => row.Key, row =>
                row.Doc.GetProperty("name").TryGetProperty(language, out var name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString() : null);
        return DeadspaceMapReadModel.Agents(agentMissionAgentRows,
            await dungeonReadModel.ReadEditorCatalogAsync(CancellationToken.None),
            language, agent => localized.GetValueOrDefault(agent.AgentId));
    }
}
