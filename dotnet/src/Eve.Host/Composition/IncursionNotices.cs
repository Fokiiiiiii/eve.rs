using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Eve.Dungeons.Incursions;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host;

internal sealed class IncursionNotices(
    CharacterSessions sessions,
    Func<int?, CancellationToken, Task<IReadOnlyList<JsonObject>>> readActive,
    Action<string> log) : ICharacterEntryHook
{
    private sealed record Tale(int System, long Id, bool HasFinalEncounter, double Influence);

    private sealed class Projection
    {
        public long CharacterId;
        public long Version;
        public Tale? Tale;
    }

    private readonly ConditionalWeakTable<ClientSession, Projection> _projections = new();
    private long _version;
    private readonly object _influenceGate = new();
    private readonly Dictionary<long, long> _influenceVersions = new();

    public ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        var projection = _projections.GetValue(session, static _ => new Projection());
        lock (projection)
            projection.CharacterId = characterId;
        session.AttributesChanged -= OnAttributesChanged;
        session.AttributesChanged += OnAttributesChanged;
        return new ValueTask(RefreshEntryAsync(session, characterId, cancellationToken));
    }

    public ValueTask OnCharacterLeavingAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        session.AttributesChanged -= OnAttributesChanged;
        if (_projections.TryGetValue(session, out var projection))
        {
            lock (projection)
            {
                projection.CharacterId = 0;
                projection.Version = Interlocked.Increment(ref _version);
                projection.Tale = null;
            }
        }
        return ValueTask.CompletedTask;
    }

    public async Task OnChangedAsync(IReadOnlyList<int> affectedSystems, long? endedTale, CancellationToken cancellationToken, bool influenceChanged = true)
    {
        var affected = affectedSystems.ToHashSet();
        var recipients = sessions.All()
            .Select(session => (Session: session, Character: session.CharacterId, System: SystemOf(session)))
            .Where(recipient => recipient.Character.HasValue && !recipient.Session.IsClosed).ToArray();
        if (recipients.Length == 0)
            return;
        var version = Interlocked.Increment(ref _version);
        var reports = await readActive(null, cancellationToken);
        var bySystem = reports.SelectMany(report => report["incursedSystems"]!.AsArray()
            .Select(system => (System: (int)system!.GetValue<long>(), Report: report))).ToLookup(entry => entry.System);
        foreach (var (session, character, system) in recipients.Where(r => affected.Contains(r.System)))
            Publish(session, character!.Value, system, version, bySystem[system].Select(entry => entry.Report).FirstOrDefault(), endedTale, sendInfluence: false);

        // Agency lists incursions globally, whereas the tale and penalty projections remain system-local.
        if (!influenceChanged)
            return;
        var changedReports = affected.SelectMany(system => bySystem[system]).Select(entry => entry.Report)
            .DistinctBy(report => report["taleID"]!.GetValue<long>());
        // Keep each tale's globally visible projection ordered, even when an earlier
        // read completes after a later update (or after that tale ended).
        lock (_influenceGate)
        {
            if (endedTale is { } ended && _influenceVersions.GetValueOrDefault(ended) < version)
            {
                _influenceVersions[ended] = version;
                // Agency also refreshes when a tale ends, but the incursion service
                // clears its active incursion on this event without matching the tale ID.
                // Outside the affected systems, notify only sessions with no other active tale.
                foreach (var (session, character, system) in recipients.Where(r => !affected.Contains(r.System) && !bySystem[r.System].Any()))
                {
                    if (session.IsClosed || session.CharacterId != character || system != SystemOf(session))
                        continue;
                    if (_projections.TryGetValue(session, out var projection))
                    {
                        lock (projection)
                        {
                            if (projection.Tale is not null && projection.Tale.Id != ended)
                                continue;
                            session.SendNotification("OnTaleRemove", "solarsystemid2", Py.Number(ended), Py.Number(IncursionRules.TemplateClassId), new PyInt(0));
                        }
                    }
                    else
                        session.SendNotification("OnTaleRemove", "solarsystemid2", Py.Number(ended), Py.Number(IncursionRules.TemplateClassId), new PyInt(0));
                }
            }
            foreach (var report in changedReports)
            {
                var taleId = report["taleID"]!.GetValue<long>();
                if (_influenceVersions.GetValueOrDefault(taleId) >= version)
                    continue;
                _influenceVersions[taleId] = version;
                var data = IncursionAnomalyService.BuildInfluenceData(report);
                foreach (var (session, character, _) in recipients)
                    if (!session.IsClosed && session.CharacterId == character)
                        session.SendNotification("OnInfluenceUpdate", "charid", Py.Number(taleId), data);
            }
        }
    }

    private void OnAttributesChanged(ClientSession session, IReadOnlyList<string> changed)
    {
        if (changed.Contains("solarsystemid2", StringComparer.Ordinal) && session.CharacterId is { } characterId)
            _ = RefreshEntryAsync(session, characterId, CancellationToken.None);
    }

    private async Task RefreshEntryAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        var system = SystemOf(session);
        if (system == 0)
            return;
        var version = Interlocked.Increment(ref _version);
        try
        {
            var reports = await readActive(system, cancellationToken);
            Publish(session, characterId, system, version, reports.FirstOrDefault(), null, sendInfluence: true);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            log($"incursion system entry could not be projected: {error.Message}");
        }
    }

    private void Publish(ClientSession session, long characterId, int system, long version, JsonObject? report, long? endedTale, bool sendInfluence)
    {
        if (session.IsClosed || !_projections.TryGetValue(session, out var projection))
            return;
        lock (projection)
        {
            if (version <= projection.Version || characterId != projection.CharacterId ||
                characterId != session.CharacterId || system != SystemOf(session))
                return;

            var previous = projection.Tale;
            var next = report is null ? null : new Tale(system, report["taleID"]!.GetValue<long>(),
                report["hasFinalEncounter"]!.GetValue<bool>(), report["influence"]!.GetValue<double>());
            if (next is null && (previous?.Id ?? endedTale) is { } removed)
            {
                session.SendNotification("OnTaleRemove", "solarsystemid2", Py.Number(removed), Py.Number(IncursionRules.TemplateClassId), new PyInt(0));
            }
            else if (next is not null && next != previous)
            {
                if (previous is not null && previous.Id != next.Id)
                    session.SendNotification("OnTaleRemove", "solarsystemid2", Py.Number(previous.Id), Py.Number(IncursionRules.TemplateClassId), new PyInt(0));
                var needsFullTale = previous is null || previous.Id != next.Id || previous.System != system ||
                    previous.HasFinalEncounter != next.HasFinalEncounter;
                if (needsFullTale)
                    IncursionAnomalyService.PublishTaleData(session, system, [report!]);
                // Agency refreshes its list on influence changes, including when the final encounter becomes available.
                if (sendInfluence && !needsFullTale)
                    session.SendNotification("OnInfluenceUpdate", "charid", Py.Number(next.Id), IncursionAnomalyService.BuildInfluenceData(report!));
            }
            projection.Tale = next;
            projection.Version = version;
        }
    }

    private static int SystemOf(ClientSession session) =>
        (session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")) is > 0 and <= int.MaxValue and { } system ? (int)system : 0;
}
