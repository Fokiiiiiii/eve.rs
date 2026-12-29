using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Content;
using Eve.Marshal;
using Eve.Services.Space.Sites;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host;

public sealed class PersistenceDungeonReadModel(
    Func<string, CancellationToken, Task<IReadOnlyList<SdeRow>>> readSde,
    Func<string, CancellationToken, Task<IReadOnlyList<ContentInstance>>> activeByKind,
    Func<string, CancellationToken, Task<JsonObject>> readGameStoreTable,
    Func<long> nowUnixMs,
    bool includeClientEditorData = false,
    Func<long, long, CancellationToken, Task<IReadOnlyDictionary<long, int>?>>? countSharedAnomalies = null,
    Func<CancellationToken, Task<IReadOnlyList<JsonObject>>>? readFwSites = null)
{
    private readonly object _catalogLock = new();
    private readonly object _paletteLock = new();
    private Task<DungeonEditorCatalog>? _catalogTask;
    private Task<PyValue>? _paletteTask;

    private static readonly HashSet<long> EditorPaletteCategories = [2, 3, 6, 11, 18, 22, 23, 25, 40, 46, 65, 87];

    public async ValueTask<PyValue> ReadRoomObjectPaletteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<PyValue> task;
        lock (_paletteLock)
            task = _paletteTask ??= LoadRoomObjectPaletteAsync();
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (task.IsFaulted)
        {
            lock (_paletteLock)
                if (ReferenceEquals(_paletteTask, task))
                    _paletteTask = null;
            throw;
        }
    }

    private async Task<PyValue> LoadRoomObjectPaletteAsync()
    {
        var groupsTask = readSde("groups", CancellationToken.None);
        var typesTask = readSde("types", CancellationToken.None);
        await Task.WhenAll(groupsTask, typesTask).ConfigureAwait(false);
        var groups = (await groupsTask.ConfigureAwait(false))
            .Where(row => row.Key > 0 && OptionalInteger(row.Doc, "categoryID") is { } category &&
                EditorPaletteCategories.Contains(category))
            .ToDictionary(row => row.Key, row => English(row.Doc, "name"));
        var entries = (await typesTask.ConfigureAwait(false))
            .Select(row => (row.Key, GroupId: OptionalInteger(row.Doc, "groupID"), Name: English(row.Doc, "name")))
            .Where(type => type.Key > 0 && type.Name.Length > 0 && type.GroupId is { } groupId && groups.ContainsKey(groupId))
            .GroupBy(type => type.GroupId.GetValueOrDefault())
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var name = groups[group.Key];
                return new KeyValuePair<PyValue, PyValue>(
                    Py.Tuple(Py.Number(group.Key), new PyStr(name.Length > 0 ? name : $"Group {group.Key}")),
                    new PyList(group.OrderBy(type => type.Key)
                        .Select(type => (PyValue)Py.Tuple(Py.Number(type.Key), new PyStr(type.Name))).ToArray()));
            }).ToArray();
        return new PyDict(entries);
    }

    public async ValueTask<DungeonEditorCatalog> ReadEditorCatalogAsync(CancellationToken cancellationToken)
    {
        Task<DungeonEditorCatalog> task;
        lock (_catalogLock)
            task = _catalogTask ??= LoadEditorCatalogAsync(cancellationToken);
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_catalogLock)
                if (ReferenceEquals(_catalogTask, task))
                    _catalogTask = null;
            throw;
        }
    }

    public async ValueTask<IReadOnlyDictionary<long, int>?> ReadSharedAnomalyCountsAsync(
        long archetypeId, CancellationToken cancellationToken)
    {
        if (countSharedAnomalies is null)
            return null;
        var dungeonState = await readGameStoreTable("dungeonRuntimeState", cancellationToken).ConfigureAwait(false);
        if (dungeonState["instancesByID"] is JsonObject instances && instances.Any(entry =>
            entry.Value is JsonObject instance && (instance["siteKind"] is JsonObject ||
                Text(instance["siteKind"]).Trim().Equals("anomaly", StringComparison.OrdinalIgnoreCase))))
            return null;
        return await countSharedAnomalies(archetypeId, nowUnixMs(), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<DungeonCacheSnapshot> ReadCacheSnapshotAsync(CancellationToken cancellationToken)
    {
        var catalogTask = ReadEditorCatalogAsync(cancellationToken);
        var anomaliesTask = activeByKind("anomaly", cancellationToken);
        var signaturesTask = activeByKind("signature", cancellationToken);
        var fwSitesTask = readFwSites?.Invoke(cancellationToken) ?? Task.FromResult<IReadOnlyList<JsonObject>>([]);
        var dungeonStateTask = readGameStoreTable("dungeonRuntimeState", cancellationToken);
        await Task.WhenAll(catalogTask.AsTask(), anomaliesTask, signaturesTask, dungeonStateTask, fwSitesTask).ConfigureAwait(false);

        var byId = new Dictionary<long, JsonObject>();
        var now = nowUnixMs();
        AddContentInstances(anomaliesTask.Result, "anomaly", now, byId);
        AddContentInstances(signaturesTask.Result, "signature", now, byId);
        foreach (var site in fwSitesTask.Result)
            byId[Positive(site["instanceID"])] = site;

        var instancesById = dungeonStateTask.Result["instancesByID"] as JsonObject;
        if (instancesById is not null)
        {
            foreach (var (key, node) in instancesById)
            {
                if (node is not JsonObject source || MissionScannerSites.IsPrivateLegacy(source))
                    continue;
                var instance = (JsonObject)source.DeepClone();
                if (instance["instanceID"] is null &&
                    long.TryParse(key, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var keyId) && keyId > 0)
                    instance["instanceID"] = keyId;
                var instanceId = Positive(instance["instanceID"]);
                if (instanceId > 0)
                    byId.TryAdd(instanceId, instance);
            }
        }

        var iceSystems = new Dictionary<long, DungeonIceSystemAuthority>();
        foreach (var field in anomaliesTask.Result)
        {
            if (field.Definition == CosmicSiteDirector.DefinitionPrefix + SiteTemplates.ShatteredIceId &&
                field.Owner is > 0 and <= int.MaxValue && SiteTemplates.HasShatteredIce((int)field.Owner) &&
                byId.TryGetValue(field.Id, out var data) && Positive(data["solarSystemID"]) == field.Owner &&
                Positive(data["dungeonID"]) == SiteTemplates.ShatteredIceDungeon)
                iceSystems[field.Owner] = new DungeonIceSystemAuthority(SiteTemplates.ShatteredIceDungeon, 1);
        }

        return new DungeonCacheSnapshot(
            catalogTask.Result,
            byId.Values.ToArray(),
            new Dictionary<long, int>(),
            iceSystems,
            new Dictionary<long, int>());
    }

    public async ValueTask<PyValue?> ReadCurrentDungeonAsync(
        long characterId,
        long shipId,
        long currentSystemId,
        double? shipX,
        double? shipY,
        double? shipZ,
        bool isWarping,
        CancellationToken cancellationToken)
    {
        if (characterId <= 0 || shipId <= 0 || currentSystemId <= 0 ||
            shipX is null || shipY is null || shipZ is null || isWarping)
            return null;

        var missionStateTask = readGameStoreTable("missionRuntimeState", cancellationToken);
        var dungeonStateTask = readGameStoreTable("dungeonRuntimeState", cancellationToken);
        var catalogTask = ReadEditorCatalogAsync(cancellationToken);
        await Task.WhenAll(missionStateTask, dungeonStateTask, catalogTask.AsTask()).ConfigureAwait(false);

        var character = (missionStateTask.Result["charactersByID"] as JsonObject)?
            [characterId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;
        var missions = character?["missionsByAgentID"] as JsonObject;
        var instances = dungeonStateTask.Result["instancesByID"] as JsonObject;
        if (missions is null || instances is null)
            return null;

        foreach (var mission in missions.Select(pair => pair.Value).OfType<JsonObject>())
        {
            if (!string.Equals(Text(mission["runtimeStatus"]), "accepted", StringComparison.OrdinalIgnoreCase))
                continue;

            var instanceId = Positive(mission["dungeonInstanceID"]);
            if (instanceId <= 0 ||
                MissionTrackerGameStoreProjection.IsInActiveMissionDungeon(
                    mission, dungeonStateTask.Result, characterId, currentSystemId, shipId,
                    shipX, shipY, shipZ, isWarping) is not true ||
                instances[instanceId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonObject instance)
                continue;

            var dungeonId = Positive(instance["dungeonID"] ?? instance["sourceDungeonID"] ??
                mission["dungeonID"] ?? (mission["killMission"] as JsonObject)?["dungeonID"]);
            if (dungeonId <= 0 || !catalogTask.Result.Dungeons.Any(dungeon => dungeon.DungeonId == dungeonId))
                continue;

            var roomId = Positive(instance["currentRoomID"] ?? instance["roomID"] ?? instance["pocketID"]);
            return Py.Tuple(Py.Number(dungeonId), Py.Number(roomId), Py.Number(instanceId), Py.Dict());
        }

        return null;
    }

    private async Task<DungeonEditorCatalog> LoadEditorCatalogAsync(CancellationToken cancellationToken)
    {
        var dungeonsTask = readSde("dungeons", cancellationToken);
        var archetypesTask = readSde("archetypes", cancellationToken);
        var factionsTask = readSde("factions", cancellationToken);
        await Task.WhenAll(dungeonsTask, archetypesTask, factionsTask).ConfigureAwait(false);

        var dungeons = dungeonsTask.Result
            .Select(row => new DungeonEditorDungeon(
                row.Key,
                OptionalInteger(row.Doc, "dungeonNameID"),
                English(row.Doc, "name"),
                OptionalInteger(row.Doc, "factionID"),
                OptionalInteger(row.Doc, "archetypeID"))
            {
                LocalizedNames = ReadLocalizedNames(row.Doc),
            })
            .Where(dungeon => dungeon.DungeonId > 0)
            .ToDictionary(dungeon => dungeon.DungeonId);
        var archetypes = archetypesTask.Result
            .Select(row => new DungeonEditorOption(English(row.Doc, "title"), row.Key))
            .Where(option => option.Id > 0 && option.Name.Length > 0)
            .ToDictionary(option => option.Id);
        var factions = factionsTask.Result
            .Select(row => row.Key)
            .Where(id => id > 0)
            .Distinct()
            .Order()
            .ToArray();

        // The palette is derived separately from item types.
        return new DungeonEditorCatalog(
            dungeons.Values.OrderBy(dungeon => dungeon.DungeonId).ToArray(),
            archetypes.Values.OrderBy(option => option.Id).ToArray(),
            factions,
            includeClientEditorData ? DungeonEditorClientData.ReadInstalledRooms() : new Dictionary<long, IReadOnlyList<DungeonEditorRoom>>(),
            new PyDict([]));
    }

    private static void AddContentInstances(
        IReadOnlyList<ContentInstance> instances,
        string siteKind,
        long now,
        Dictionary<long, JsonObject> byId)
    {
        foreach (var content in instances)
        {
            if (content.ExpiresMs is { } expires && expires <= now || ParseObject(content.DataJson) is not { } data)
                continue;
            data["solarSystemID"] ??= content.Owner > 0 ? JsonValue.Create(content.Owner) : null;
            data["instanceID"] ??= JsonValue.Create(content.Id);
            data["siteKind"] ??= JsonValue.Create(siteKind);
            data["instanceScope"] ??= JsonValue.Create("shared");
            data["lifecycleState"] ??= JsonValue.Create(content.State);
            var instanceId = Positive(data["instanceID"]);
            if (instanceId > 0)
                byId.TryAdd(instanceId, data);
        }
    }

    private static JsonObject? ParseObject(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, string> ReadLocalizedNames(JsonElement document)
    {
        if (!document.TryGetProperty("name", out var names) || names.ValueKind != JsonValueKind.Object)
            return new Dictionary<string, string>();

        return names.EnumerateObject()
            .Where(entry => entry.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.Value.GetString()))
            .ToDictionary(entry => entry.Name, entry => entry.Value.GetString()!, StringComparer.Ordinal);
    }

    private static string English(JsonElement document, string property) =>
        document.TryGetProperty(property, out var value) ? SdeReader.English(value) : "";

    private static long? OptionalInteger(JsonElement document, string property)
    {
        if (!document.TryGetProperty(property, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(),
                System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out number))
            return number;
        return null;
    }

    private static long Positive(JsonNode? value)
    {
        if (value is JsonObject wrapper && wrapper["value"] is { } wrapped)
            return Positive(wrapped);
        if (value is not JsonValue json)
            return 0;
        if (json.TryGetValue<int>(out var smallInteger))
            return Math.Max(0, smallInteger);
        if (json.TryGetValue<long>(out var integer))
            return Math.Max(0, integer);
        return json.TryGetValue<string>(out var text) && long.TryParse(text,
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out integer)
            ? Math.Max(0, integer)
            : 0;
    }

    private static string Text(JsonNode? value) =>
        value is JsonValue json && json.TryGetValue<string>(out var text) ? text : "";
}
