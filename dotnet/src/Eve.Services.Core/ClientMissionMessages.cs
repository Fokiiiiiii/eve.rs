using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Universe;

namespace Eve.Services.Core;

/// <summary>
/// The localization IDs of a mission's texts (briefing, journal), from the client's own static export (<c>native/missions.jsonl.gz</c>:
/// the embedded copy, or the export named by <c>EVE_CLIENT_SDE_DIR</c> where it holds the file). The client shows the text itself from these
/// IDs, so the server sends IDs and no text.
/// </summary>
public static class ClientMissionMessages
{
    public const string OfferedAgentSaysKey = "messages.mission.offered.agentsays";
    public const string InProgressAgentSaysKey = "messages.root.missioninprogress.agentsays";
    public const string AcceptedAgentSaysKey = "messages.mission.accepted.agentsays";
    public const string CompletedAgentSaysKey = "messages.mission.completed.agentsays";
    public const string CompletedNextMissionAgentSaysKey = "messages.mission.completed.nextmission.agentsays";
    public const string BriefingKey = "messages.mission.briefing";

    /// <summary>The missions file of the client data (see <see cref="ClientStaticData"/>).</summary>
    public static Stream Open(string? directory) =>
        ClientStaticData.Open(typeof(ClientMissionMessages).Assembly, directory, "native/missions.jsonl.gz", "client-missions.jsonl.gz");

    public static JsonObject EpicArcJournalMaps(IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> messages)
    {
        var maps = new JsonObject();
        foreach (var messageType in MissionDataGaps.EpicJournalMessageTypes)
        {
            var byMission = new JsonObject();
            foreach (var (missionId, ids) in messages)
                if (ids.TryGetValue(messageType, out var id) && id > 0)
                    byMission[missionId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = id;
            maps[messageType] = byMission;
        }
        return maps;
    }

    /// <summary>The message IDs by mission ID (message key to localization ID). A row without a <c>messages</c> object is skipped and counted.</summary>
    public static (IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> Messages, int Skipped) Parse(Stream gzipped)
    {
        using var gzip = new GZipStream(gzipped, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        var messages = new Dictionary<long, IReadOnlyDictionary<string, long>>();
        var skipped = 0;
        while (reader.ReadLine() is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("_key", out var key) || !key.TryGetInt64(out var missionId)) continue;
            if (!root.TryGetProperty("messages", out var raw) || raw.ValueKind != JsonValueKind.Object)
            {
                skipped++;
                continue;
            }
            var ids = new Dictionary<string, long>();
            foreach (var property in raw.EnumerateObject())
            {
                if (property.Value.TryGetInt64(out var id)) ids[property.Name] = id;
            }
            messages[missionId] = ids;
        }
        return (messages, skipped);
    }
}
