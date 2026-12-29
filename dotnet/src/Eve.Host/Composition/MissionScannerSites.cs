using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Content;
using Eve.Dungeons;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Services.Space.Scanning;
using Eve.Services.Space.Sites;
using Eve.Services.Space.Waves;

namespace Eve.Host;

internal sealed class MissionScannerSites(
    AgentMissionStore missions, ContentRuntime content, DungeonCatalog catalog,
    Func<CancellationToken, Task<IReadOnlyDictionary<long, long>>> dungeonNames,
    Func<long> now,
    Func<long, CancellationToken, Task<JsonObject?>>? legacyMissions = null,
    Func<long, JsonObject?>? legacyInstance = null)
{
    // Training sites in the local dungeon catalog. The SDE names 4087 Anomaly Training Site.
    private const int AnomalyTrainingDungeon = 4087, RelicTrainingDungeon = 4091, DataTrainingDungeon = 4092;
    private const int AnomalyScanGroup = 8; // probescanning.const.probeScanGroupAnomalies

    public async Task<IReadOnlyList<ScanTargetSite>> ReadAsync(int system, long character, CancellationToken token)
    {
        if (system <= 0 || character <= 0)
            return [];
        var time = now();
        var storedMissions = await missions.ReadAsync(character, token);
        var accepted = storedMissions
            .Where(mission => mission.State == AgentMissionState.Accepted && mission.DungeonInstanceId > 0 &&
                (mission.ExpiresAt is null || mission.ExpiresAt.Value.ToUnixTimeMilliseconds() > time))
            .ToLookup(mission => mission.DungeonInstanceId);
        var sites = new Dictionary<long, ScanTargetSite>();
        if (accepted.Count > 0)
            foreach (var instance in await content.ActiveOfAsync(DungeonWaveDirector.Kind, character, token))
            {
                if (instance.ExpiresMs <= time ||
                    instance.Data<DungeonInstanceData>() is not { } data || data.SolarSystemId != system ||
                    !accepted[instance.Id].Any(mission => data.MissionKey is { } key ? key == mission.MissionKey
                        : mission.AcceptedAt is { } since && instance.CreatedMs >= since.ToUnixTimeMilliseconds()))
                    continue;
                if (await ProjectAsync(system, instance.Id, data.DungeonID, data.Origin, token) is { } site)
                    sites.Add(site.TargetId, site);
            }

        if (legacyMissions is not null && legacyInstance is not null &&
            (await legacyMissions(character, token))?["missionsByAgentID"] is JsonObject legacyRows)
            foreach (var (key, value) in legacyRows)
            {
                if (value is not JsonObject row || !long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var agent))
                    continue;
                var id = Id(row["dungeonInstanceID"]);
                if (row["runtimeStatus"]?.ToString() != "accepted" || id <= 0 || sites.ContainsKey(id) ||
                    (storedMissions.Any(mission => mission.AgentId == agent) && !accepted[id].Any(mission => mission.AgentId == agent)) ||
                    legacyInstance(id) is not { } instance || LegacyOwner(instance) != character ||
                    instance["lifecycleState"]?.ToString() is not ("active" or "seeded" or "paused") ||
                    Id(instance["solarSystemID"]) != system ||
                    Id((instance["timers"] as JsonObject)?["expiresAtMs"]) is > 0 and var expiry && expiry <= time ||
                    instance["position"] is not JsonObject position ||
                    Coordinate(position["x"]) is not { } x || Coordinate(position["y"]) is not { } y ||
                    Coordinate(position["z"]) is not { } z)
                    continue;
                var dungeon = Id(instance["sourceDungeonID"] ?? instance["dungeonID"]);
                if (await ProjectAsync(system, id, dungeon, [x, y, z], token) is { } site)
                    sites.TryAdd(site.TargetId, site);
            }
        return sites.Values.ToArray();
    }

    internal static bool IsPrivateLegacy(JsonObject instance)
    {
        var flatScope = instance["instanceScope"]?.ToString();
        var visibility = (instance["ownership"] as JsonObject)?["visibilityScope"]?.ToString();
        return string.Equals(flatScope, "character", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(flatScope, "private", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(visibility, "private", StringComparison.OrdinalIgnoreCase);
    }

    private static long LegacyOwner(JsonObject instance)
    {
        if (!IsPrivateLegacy(instance))
            return 0;
        var flatOwner = Id(instance["characterID"] ?? instance["ownerCharacterID"]);
        var ownership = instance["ownership"] as JsonObject;
        var nestedOwner = Id(ownership?["missionOwnerCharacterID"] ?? ownership?["characterID"]);
        if (flatOwner > 0 && nestedOwner > 0 && flatOwner != nestedOwner)
            return 0;
        return Math.Max(flatOwner, nestedOwner);
    }

    private static long Id(JsonNode? value) =>
        long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0;

    private static double? Coordinate(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<double>(out var coordinate) ? coordinate : null;

    private async ValueTask<ScanTargetSite?> ProjectAsync(int system, long id, long dungeonId, double[] point, CancellationToken token)
    {
        if (dungeonId is not (AnomalyTrainingDungeon or RelicTrainingDungeon or DataTrainingDungeon) ||
            catalog.GetDungeon(dungeonId) is not DungeonFound { Dungeon: var dungeon } ||
            point.Length != 3 || !point.All(double.IsFinite))
            return null;

        var isSignature = dungeonId != AnomalyTrainingDungeon;
        var difficulty = dungeon.Difficulty ?? 1;
        var name = (await dungeonNames(token)).GetValueOrDefault(dungeonId);
        return new ScanTargetSite(id,
            isSignature ? CosmicSiteDirector.SignatureTypeId : CosmicSiteDirector.AnomalyTypeId,
            isSignature ? CosmicSiteDirector.SignatureGroupId : CosmicSiteDirector.AnomalyGroupId,
            isSignature ? ContentCosmicSites.SignatureScanGroup : AnomalyScanGroup,
            point, ProbeScanMath.SignatureStrength(Math.Clamp(difficulty, 1, 5)), isSignature,
            SiteTemplate.StrengthAttributeForFamily(dungeon.SiteFamily), SiteSeed.Code($"mission:{system}:{id}"),
            (int)dungeonId, name > 0 ? (int)name : null, (int?)dungeon.ArchetypeID, Difficulty: difficulty);
    }

    public static PyList? TrackerState(int system, IReadOnlyList<ScanTargetSite> sites)
    {
        if (sites.Count == 0)
            return null;
        var anomalies = new PyDict([.. sites.Where(site => !site.IsSignature).Select(site =>
            new KeyValuePair<PyValue, PyValue>(Py.Number(site.TargetId), IncursionAnomalyService.BuildAnomalyInfo(new JsonObject
            {
                ["position"] = new JsonArray(site.Position[0], site.Position[1], site.Position[2]),
                ["targetID"] = site.Code,
                ["dungeonID"] = site.DungeonId,
                ["dungeonNameID"] = site.DungeonNameId,
                ["archetypeID"] = site.ArchetypeId,
                ["difficulty"] = site.Difficulty,
                ["scanStrengthAttribute"] = site.StrengthAttributeId,
                ["entryObjectTypeID"] = site.TypeId,
            }, system, site.TargetId)))]);
        return new PyList([anomalies, SpaceProbeScans.SignalTrackerSignatures(sites), new PyDict([]), new PyDict([])]);
    }
}
