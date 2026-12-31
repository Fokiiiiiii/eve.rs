using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

public sealed record EpicMissionHistory(JsonObject StepsByArc, IReadOnlySet<long> RestartedArcs);

/// <summary>
/// The agents store's missions in the shape the mission journal reads (the game store's <c>missionsByAgentID</c> records, see
/// <see cref="AgentMissionService"/>). Offered, accepted and completed missions are journalled; declined, quit, failed and
/// allocated ones are not, so they are removed from the character's journal view.
/// </summary>
public static class AgentMissionStoreRecords
{
    /// <summary>The character's game-store record with the store's missions laid over its <c>missionsByAgentID</c>.</summary>
    public static JsonObject Overlay(JsonObject? character, IReadOnlyList<AgentMissionRecord> stored, MissionStaticCatalog? catalog = null)
    {
        var merged = character?.DeepClone() as JsonObject ?? new JsonObject();
        if (merged["missionsByAgentID"] is not JsonObject missions)
        {
            missions = new JsonObject();
            merged["missionsByAgentID"] = missions;
        }

        foreach (var record in stored)
        {
            var key = record.AgentId.ToString(CultureInfo.InvariantCulture);
            if (StatusOf(record.State) is { } status)
            {
                var row = Record(record, status, missions[key] as JsonObject);
                if (catalog is not null)
                {
                    row["remoteCompletable"] = catalog.CanCompleteRemotely(record.Content.MissionId);
                    row["clientMissionRecord"] = new JsonObject
                    {
                        ["remoteOfferable"] = catalog.CanAcceptRemotely(record.Content.MissionId, record.Content.MissionTypeLabel),
                    };
                }
                missions[key] = row;
            }
            else
            {
                missions.Remove(key);
            }

            if (record.DeclineUntil is { } declineUntil)
            {
                if (merged["declineTimersByAgentID"] is not JsonObject replayTimers)
                {
                    replayTimers = new JsonObject();
                    merged["declineTimersByAgentID"] = replayTimers;
                }
                replayTimers[key] = FileTime(declineUntil);
            }
        }
        return merged;
    }

    /// <summary>The client's runtimeStatus for a journalled state, or null when the journal does not show it.</summary>
    public static string? StatusOf(AgentMissionState state) => state switch
    {
        AgentMissionState.Offered => "offered",
        AgentMissionState.Accepted => "accepted",
        AgentMissionState.Completed => "completed",
        _ => null,
    };

    public static JsonObject Record(AgentMissionRecord record, string status, JsonObject? legacy)
    {
        var content = record.Content;
        var json = new JsonObject
        {
            ["agentID"] = record.AgentId,
            ["runtimeStatus"] = status,
            ["offeredAtFileTime"] = FileTime(record.OfferedAt),
            ["dungeonInstanceID"] = record.DungeonInstanceId,
            ["objectiveCompleted"] = record.ObjectiveCompleted,
            ["missionID"] = content.MissionId,
            ["contentID"] = content.MissionId.ToString(CultureInfo.InvariantCulture),
            ["missionTypeLabel"] = content.MissionTypeLabel,
            ["importantMission"] = content.Important,
            ["expiresAtFileTime"] = FileTime(record.ExpiresAt),
            ["acceptedAtFileTime"] = FileTime(record.AcceptedAt),
            ["completedAtFileTime"] = FileTime(record.CompletedAt),
        };
        if (record.DungeonInstanceId is null && legacy is not null &&
            (legacy["missionID"] is not { } legacyId || legacyId.ToString() == content.MissionId.ToString(CultureInfo.InvariantCulture)))
        {
            json["missionPosition"] = legacy["missionPosition"]?.DeepClone();
            json["missionSystemID"] = legacy["missionSystemID"]?.DeepClone();
        }
        if (content.NameId > 0) json["missionNameID"] = content.NameId;
        if (content.Title.Length > 0) json["missionTitle"] = content.Title;
        return json;
    }

    public static EpicMissionHistory EpicHistory(MissionStaticCatalog catalog,
        IReadOnlyList<(long MissionId, AgentMissionState State, DateTimeOffset At)> transitions)
    {
        var history = new JsonObject();
        var restarted = new HashSet<long>();
        foreach (var (id, state, at) in transitions)
        {
            if (catalog.MissionAvailability(id).ArcId is not { } arcId) continue;
            var arcKey = arcId.ToString(CultureInfo.InvariantCulture);
            var key = id.ToString(CultureInfo.InvariantCulture);
            if (history[arcKey] is not JsonObject steps)
                history[arcKey] = steps = new JsonObject();
            if (state == AgentMissionState.Offered && catalog.EpicArc(arcId) is { } arc &&
                !arc.Steps.Any(step => step.NextMissionIds.Contains(id)))
            {
                restarted.Add(arcId);
                steps.Clear();
            }
            if (steps[key] is not JsonObject status || state == AgentMissionState.Offered)
                steps[key] = status = new JsonObject();
            if (catalog.Mission(id)?.NameId is > 0 and var nameId) status["nameID"] = nameId;
            switch (state)
            {
                case AgentMissionState.Offered:
                    status["acceptedDate"] = status["completedDate"] = status["quitDate"] = null;
                    break;
                case AgentMissionState.Accepted: status["acceptedDate"] = FileTime(at); break;
                case AgentMissionState.Completed: status["completedDate"] = FileTime(at); break;
                case AgentMissionState.Quit:
                case AgentMissionState.Declined:
                case AgentMissionState.Failed: status["quitDate"] = FileTime(at); break;
                case AgentMissionState.Allocated: steps[key] = null; break;
            }
        }
        return new(history, restarted);
    }

    private static JsonNode? FileTime(DateTimeOffset? at) =>
        at is { } time ? JsonValue.Create(time.UtcDateTime.ToFileTimeUtc()) : null;
}

/// <summary>

/// eve-logic agents.py:688). Only committed changes are announced (the store raises them after the commit).
/// </summary>
public sealed class AgentMissionAnnouncer : IDisposable
{
    private readonly AgentMissionStore _store;
    private readonly CharacterSessions _sessions;
    private readonly Func<long, bool>? _isEpicStep;

    public AgentMissionAnnouncer(AgentMissionStore store, CharacterSessions sessions, Func<long, bool>? isEpicStep = null)
    {
        _store = store;
        _sessions = sessions;
        _isEpicStep = isEpicStep;
        store.Committed += Changed;
    }

    private void Changed(AgentMissionChange change)
    {
        if (_sessions.Of(change.CharacterId) is not { } session)
            return;

        var agentId = new PyInt(change.AgentId);
        var objectiveCompleted = change.Action == "objective_completed";
        if (change.From != change.To && _isEpicStep?.Invoke(change.MissionId) == true)
            session.SendNotification("OnEpicJournalChange", "clientID");
        session.SendNotification("OnAgentMissionChange", "clientID", new PyStr(objectiveCompleted ? "modified" : change.Action), agentId);
        if (objectiveCompleted)
            session.SendNotification("OnAgentMissionObjectivesCompleted", "charid", agentId);
    }

    public void Dispose() => _store.Committed -= Changed;
}
