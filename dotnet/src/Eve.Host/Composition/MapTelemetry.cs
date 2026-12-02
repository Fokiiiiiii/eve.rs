using System.Globalization;
using System.Text.Json.Nodes;
using Eve.GameStore;
using Eve.Marshal;
using Eve.Services;
using Eve.Ships;

namespace Eve.Host;

public static class MapTelemetryState
{
    private const long FiletimeEpochMs = 11_644_473_600_000;
    private const long FiletimeEpochTicks = 116_444_736_000_000_000;
    private const long JumpRetentionMs = 7 * 24 * 60 * 60 * 1000;
    private const long HourMs = 3_600_000;
    internal static readonly string[] JumpStatePaths = Enumerable
        .Range(0, (int)(JumpRetentionMs / HourMs + 1)).Select(slot => $"/{JumpSlot(slot)}").ToArray();

    public static JsonObject Empty() => new()
    {
        ["_meta"] = new JsonObject { ["schemaVersion"] = 1 },
        ["visitsByCharacterID"] = new JsonObject(),
    };

    public static void RecordLocation(JsonObject state, long characterId, long solarSystemId, long nowMs)
    {
        if (characterId <= 0 || solarSystemId <= 0)
            return;

        RecordCharacterLocation(ChildObject(ChildObject(state, "visitsByCharacterID"), CharacterKey(characterId)), solarSystemId, nowMs);
    }

    internal static void RecordCharacterLocation(JsonObject character, long solarSystemId, long nowMs)
    {
        var previousSystemId = PositiveLong(character["lastSolarSystemID"]);
        var systems = ChildObject(character, "systems");
        var key = solarSystemId.ToString(CultureInfo.InvariantCulture);
        var entry = ChildObject(systems, key);
        var visits = (int)Math.Min(int.MaxValue, PositiveLong(entry["visits"]));
        if (previousSystemId != solarSystemId || visits <= 0)
            visits++;

        character["lastSolarSystemID"] = solarSystemId;
        entry["solarSystemID"] = solarSystemId;
        entry["visits"] = visits;
        entry["lastDateTime"] = FiletimeFromUnixMs(nowMs).ToString(CultureInfo.InvariantCulture);
        entry["lastDateTimeMs"] = nowMs;
    }

    internal static string VisitPath(long characterId) => $"/visitsByCharacterID/{CharacterKey(characterId)}";

    private static string CharacterKey(long characterId) => characterId.ToString(CultureInfo.InvariantCulture);

    public static void RecordJump(JsonObject state, long characterId, long fromSystemId, long toSystemId, long nowMs,
        Action<string, JsonNode>? persist = null)
    {
        if (characterId <= 0 || fromSystemId <= 0 || toSystemId <= 0 || fromSystemId == toSystemId)
            return;

        AddJump(state, toSystemId, nowMs, persist);
    }

    internal static void MigrateJumpEvents(JsonObject state, long nowMs)
    {
        if (state["jumpEvents"] is not JsonArray legacy)
            return;
        foreach (var row in legacy.OfType<JsonObject>())
        {
            var at = PositiveLong(row["atMs"]);
            var system = PositiveLong(row["toSolarSystemID"] ?? row["solarSystemID"]);
            if (at >= nowMs - JumpRetentionMs && system > 0)
                AddJump(state, system, at, null);
        }
        state.Remove("jumpEvents");
    }

    private static void AddJump(JsonObject state, long toSystemId, long nowMs, Action<string, JsonNode>? persist)
    {
        var hour = nowMs / HourMs;
        var slot = JumpSlot(hour);
        var fresh = state[slot] is not JsonObject existing || (long?)existing["hour"] != hour;
        if (fresh)
            state[slot] = new JsonObject { ["hour"] = hour };
        var bucket = state[slot]!.AsObject();
        var system = toSystemId.ToString(CultureInfo.InvariantCulture);
        var ticks = ChildObject(ChildObject(bucket, "systems"), system);
        var timestamp = nowMs.ToString(CultureInfo.InvariantCulture);
        ticks[timestamp] = ((long?)ticks[timestamp] ?? 0) + 1;
        if (fresh)
            persist?.Invoke($"/{slot}", bucket);
        else
            persist?.Invoke($"/{slot}/systems/{system}/{timestamp}", ticks[timestamp]!);
    }

    private static string JumpSlot(long hour) =>
        "jumpHour" + (hour % (JumpRetentionMs / HourMs + 1)).ToString(CultureInfo.InvariantCulture);

    public static PyValue SolarSystemVisits(JsonObject state, long characterId) =>
        CharacterVisits((state["visitsByCharacterID"] as JsonObject)?[CharacterKey(characterId)] as JsonObject);

    internal static PyValue CharacterVisits(JsonObject? character)
    {
        var systems = character?["systems"] as JsonObject;
        var rows = systems?.Select(pair => pair.Value as JsonObject)
            .Where(row => row is not null)
            .Select(row => (Row: row!, SystemId: PositiveLong(row!["solarSystemID"]), Visits: PositiveLong(row!["visits"])))
            .Where(entry => entry.SystemId > 0 && entry.Visits > 0 && IsPublicSystem(entry.SystemId))
            .OrderBy(entry => entry.SystemId)
            .Select(entry => (PyValue)Py.Tuple(
                new PyLong(ParseFiletime(entry.Row["lastDateTime"])),
                new PyInt(entry.SystemId),
                new PyInt(entry.Visits)))
            .ToArray() ?? [];

        return Py.Rowset(["lastDateTime", "solarSystemID", "visits"], rows);
    }

    internal static long HistoryCutoff(long hours, long nowMs) =>
        nowMs - Math.Clamp(hours > 0 ? hours : 1, 1, 24) * HourMs;

    internal static PyValue JumpHistory(JsonObject telemetry, long hours, long nowMs)
    {
        var counts = new SortedDictionary<long, (long Total, long Faction, long Pods)>();
        var cutoff = HistoryCutoff(hours, nowMs);
        for (var hour = cutoff / HourMs; hour <= (nowMs + 60_000) / HourMs; hour++)
        {
            if (telemetry[JumpSlot(hour)] is not JsonObject bucket || (long?)bucket["hour"] != hour ||
                bucket["systems"] is not JsonObject systems)
                continue;
            foreach (var (system, times) in systems)
            {
                if (!long.TryParse(system, out var id) || !IsPublicSystem(id) || times is not JsonObject ticks)
                    continue;
                foreach (var (timestamp, count) in ticks)
                    if (long.TryParse(timestamp, out var at) && at >= cutoff && at <= nowMs + 60_000)
                        counts[id] = (counts.GetValueOrDefault(id).Total + PositiveLong(count), 0, 0);
            }
        }
        return HistoryRows(counts);
    }

    internal static PyValue KillHistory(IEnumerable<MapKill> kills, long statId,
        IReadOnlyDictionary<long, int> typeCategories, IReadOnlySet<long> capsuleTypeIds, IReadOnlySet<long> factionIds)
    {
        var counts = new SortedDictionary<long, (long Total, long Faction, long Pods)>();
        foreach (var (systemId, shipTypeId, victimCharacterId, factionId, _) in kills)
        {
            if (!IsPublicSystem(systemId) || shipTypeId <= 0 ||
                !typeCategories.TryGetValue(shipTypeId, out var category))
                continue;
            var npcEntity = statId == 3 && category == 11 && victimCharacterId == 0;
            if (category != 6 && !npcEntity)
                continue;

            var capsule = capsuleTypeIds.Contains(shipTypeId);
            if (statId == 3)
            {
                if (capsule)
                    Add(systemId, 0, 0, 1);
                else
                    Add(systemId, 1, victimCharacterId > 0 ? 0 : 1, 0);
            }
            else if (!capsule && factionIds.Contains(factionId))
            {
                Add(systemId, 1, victimCharacterId > 0 ? 0 : 1, 0);
            }
        }
        return HistoryRows(counts);

        void Add(long systemId, long total, long faction, long pods)
        {
            counts.TryGetValue(systemId, out var current);
            counts[systemId] = (current.Total + total, current.Faction + faction, current.Pods + pods);
        }
    }

    internal static PyValue HistoryRows(IEnumerable<KeyValuePair<long, (long Total, long Faction, long Pods)>> counts) =>
        Py.Rowset(
            ["solarSystemID", "value1", "value2", "value3"],
            counts.Select(pair => (PyValue)Py.Tuple(
                new PyInt(pair.Key),
                new PyInt(pair.Value.Total),
                new PyInt(pair.Value.Faction),
                new PyInt(pair.Value.Pods))).ToArray());

    public static async Task<IReadOnlyDictionary<long, int>> ActiveBeaconCountsAsync(
        IEnumerable<DeployedRecord> fields,
        long nowMs,
        Func<long[], Task<IReadOnlySet<long>>> readFleetMembers)
    {
        var active = fields.Where(field => IsPublicSystem(field.SolarSystemId) && field.ExpiresAtMs > nowMs &&
            (field.Kind == "cyno_field" || field.Kind == "mobile_cyno_beacon" && field.ActivateAtMs <= nowMs)).ToArray();
        var counts = new SortedDictionary<long, int>();
        if (active.Length == 0)
            return counts;
        var fleetOwnerIds = await readFleetMembers(active.Select(field => field.OwnerId).Distinct().ToArray());
        foreach (var field in active)
        {
            if (!fleetOwnerIds.Contains(field.OwnerId))
                continue;
            counts[field.SolarSystemId] = counts.GetValueOrDefault(field.SolarSystemId) + 1;
        }
        return counts;
    }

    public static bool IsPublicSystem(long systemId) =>
        systemId > 0 && systemId is not (>= 32_000_001 and <= 32_000_200);

    public static long PositiveLong(JsonNode? value) =>
        long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : 0;

    private static JsonObject ChildObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject child)
            return child;
        parent[key] = child = new JsonObject();
        return child;
    }

    private static long FiletimeFromUnixMs(long unixMs) => checked((unixMs + FiletimeEpochMs) * 10_000);

    private static long ParseFiletime(JsonNode? node)
    {
        var value = node?.ToString();
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var filetime) && filetime > 0
            ? filetime
            : 0;
    }

    internal static long UnixMs(JsonNode? node)
    {
        var value = node?.ToString();
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return number > FiletimeEpochTicks
                ? (number - FiletimeEpochTicks) / 10_000
                : number;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUnixTimeMilliseconds()
            : 0;
    }

}

internal sealed class MapTelemetry : ICharacterEntryHook
{
    private readonly GameStoreCache cache;
    private readonly Func<long> nowUnixMs;
    private readonly Action<string>? log;
    private readonly JsonObject _state;
    private readonly object _gate = new();
    private readonly Dictionary<ClientSession, (long CharacterId, Action Closed)> _sessions = new();

    public MapTelemetry(GameStoreCache cache, Func<long> nowUnixMs, Action<string>? log = null)
    {
        this.cache = cache;
        this.nowUnixMs = nowUnixMs;
        this.log = log;
        if (cache.Read("mapTelemetry", "/jumpEvents").Data is JsonArray &&
            cache.Read("mapTelemetry", "/").Data is JsonObject legacy)
        {
            MapTelemetryState.MigrateJumpEvents(legacy, nowUnixMs());
            Persist("/", legacy);
            legacy.Remove("visitsByCharacterID");
            _state = legacy;
            return;
        }

        _state = new JsonObject();
        var jumpPaths = MapTelemetryState.JumpStatePaths;
        var jumps = cache.ReadMany("mapTelemetry", jumpPaths);
        for (var i = 0; i < jumpPaths.Length; i++)
            if (jumps[i] is { } value)
                _state[jumpPaths[i][1..]] = value;
    }

    public ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Track(session, characterId);
        RecordLocation(characterId, CurrentSystem(session), recordJump: false);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnCharacterLeavingAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Untrack(session);
        return ValueTask.CompletedTask;
    }

    public PyValue Read(Func<JsonObject, PyValue> project)
    {
        lock (_gate)
            return project(_state);
    }

    public PyValue ReadVisits(long characterId) =>
        MapTelemetryState.CharacterVisits(cache.Read("mapTelemetry", MapTelemetryState.VisitPath(characterId)).Data as JsonObject);

    public void RecordJump(long characterId, long fromSystemId, long toSystemId)
    {
        lock (_gate)
            MapTelemetryState.RecordJump(_state, characterId, fromSystemId, toSystemId, nowUnixMs(), Persist);
    }

    private static long CurrentSystem(ClientSession session) =>
        session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;

    private void Track(ClientSession session, long characterId)
    {
        Untrack(session);
        Action closed = () => Untrack(session);
        lock (_gate)
            _sessions[session] = (characterId, closed);
        session.AttributesChanged += OnAttributesChanged;
        session.Closed += closed;
    }

    private void Untrack(ClientSession session)
    {
        (long CharacterId, Action Closed) tracking;
        lock (_gate)
        {
            if (!_sessions.Remove(session, out tracking))
                return;
        }
        session.AttributesChanged -= OnAttributesChanged;
        session.Closed -= tracking.Closed;
    }

    private void OnAttributesChanged(ClientSession session, IReadOnlyList<string> changed)
    {
        if (!changed.Contains("solarsystemid2", StringComparer.Ordinal) &&
            !changed.Contains("solarsystemid", StringComparer.Ordinal))
            return;
        var systemId = CurrentSystem(session);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session, out var tracking))
                return;
            RecordLocation(tracking.CharacterId, systemId, recordJump: true);
        }
    }

    private void RecordLocation(long characterId, long solarSystemId, bool recordJump)
    {
        if (characterId <= 0 || solarSystemId <= 0)
            return;
        lock (_gate)
        {
            var path = MapTelemetryState.VisitPath(characterId);
            var character = cache.Read("mapTelemetry", path).Data as JsonObject ?? new JsonObject();
            var previous = MapTelemetryState.PositiveLong(character["lastSolarSystemID"]);
            var now = nowUnixMs();
            if (recordJump && previous > 0 && previous != solarSystemId)
                MapTelemetryState.RecordJump(_state, characterId, previous, solarSystemId, now, Persist);
            MapTelemetryState.RecordCharacterLocation(character, solarSystemId, now);
            Persist(path, character);
        }
    }

    private void Persist(string path, JsonNode value)
    {
        var result = cache.Write("mapTelemetry", path, value);
        if (!result.Success)
            log?.Invoke($"map telemetry could not be stored: {result.ErrorMsg}");
    }
}
