using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Services;
using Eve.Sde;
using Eve.Ships;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private MapTelemetry? mapTelemetry;
    private RoamingWeather? roamingWeather;

    private async Task InitializeRoamingWeatherAsync()
    {
        stargateGraph ??= await Eve.Universe.StargateGraph.LoadAsync(sde);
        roamingWeather = await RoamingWeather.StartAsync(foundations.Scheduler,
            HostConfiguration.Env("EVE_ROAMING_WEATHER_PLAN", ""), stargateGraph, solarSystems,
            async ids =>
            {
                await dogma.EnsureTypesAsync(ids);
                return ids.ToDictionary(id => id, id => Eve.Dogma.SystemEnvironment.EffectOf(dogma, id)
                    ?? throw new InvalidDataException($"Missing system effect on storm beacon {id}."));
            },
            systems => spaceSessions?.PilotsForSystemEnvironment(systems) ?? [],
            (session, ship, token) => spaceSessions?.RefreshSystemEnvironmentAsync(session, ship, token) ?? Task.CompletedTask);
    }
    private readonly MapKillHistory mapKills = new();
    private readonly object mapHistoryStaticDataGate = new();
    private Task<MapHistoryStaticData>? mapHistoryStaticData;

    private Task<MapHistoryStaticData> LoadMapHistoryStaticDataOnceAsync()
    {
        lock (mapHistoryStaticDataGate)
            return mapHistoryStaticData ??= LoadMapHistoryStaticDataAsync();
    }

    private sealed record MapHistoryStaticData(
        IReadOnlyDictionary<long, int> TypeCategories,
        IReadOnlySet<long> CapsuleTypeIds,
        IReadOnlySet<long> FactionIds);

    private async ValueTask<PyValue?> ReadMapTelemetryRpcDataAsync(ServiceCall call)
    {
        switch (call.Method)
        {
            case "GetMyExtraMapInfoAgents" when call.Session.CharacterId is long characterId && characterId > 0:
                var standings = await foundations.Relations.ToAsync(Eve.Relations.RelationKinds.Standing.Name,
                    characterId, cancellationToken: call.Cancellation);
                return Py.Rowset(["fromID", "rank"], standings.Select(row => (PyValue)Py.Tuple(
                    new PyInt(row.Subject), new PyReal(row.Value / 10))).ToArray());
            case "GetConstellationLPData":
            {
                var constellationId = PositiveMapRpcId(call.Arg(0));
                var occupied = constellationId > 0
                    ? await factionWarfare.OccupiedSystemsAsync(call.Cancellation)
                    : [];
                var rows = occupied
                    .Where(system => system.SolarSystemId is > 0 and <= int.MaxValue &&
                        solarSystems.Get((int)system.SolarSystemId)?.ConstellationId == constellationId)
                    .Select(system => (PyValue)Py.Tuple(Py.Number(system.SolarSystemId), Py.Number(system.LpPool)))
                    .ToArray();
                return Py.Rowset(["solarSystemID", "loyaltyPoints"], rows);
            }
            case "GetSolarSystemVisits":
                return mapTelemetry?.ReadVisits(call.Session.CharacterId ?? 0) ?? MapTelemetryState.CharacterVisits(null);
            case "GetHistory":
            {
                var statId = PositiveMapRpcId(call.Arg(0));
                var hours = PositiveMapRpcId(call.Arg(1));
                var timestamp = now();
                if (statId is 3 or 5)
                {
                    var statics = await LoadMapHistoryStaticDataOnceAsync().WaitAsync(call.Cancellation);
                    return MapTelemetryState.KillHistory(mapKills.During(hours, timestamp), statId,
                        statics.TypeCategories, statics.CapsuleTypeIds, statics.FactionIds);
                }
                return statId == 1
                    ? ReadTelemetry(state => MapTelemetryState.JumpHistory(state, hours, timestamp))
                    : MapTelemetryState.HistoryRows([]);
            }
            case "GetAllRoamingWeatherSystems" when roamingWeather is not null:
                return roamingWeather.MapRows();
            case "GetBeaconCount":
                return await ReadMapBeaconCountsAsync(call.Cancellation);
            default:
                return await ReadMapRpcDataAsync(call);
        }
    }

    private PyValue ReadTelemetry(Func<JsonObject, PyValue> project) =>
        mapTelemetry?.Read(project) ?? project(MapTelemetryState.Empty());

    private async ValueTask<PyValue> ReadMapBeaconCountsAsync(CancellationToken cancellationToken)
    {
        var deployed = new PgDeployedStore(source, spaceSchema);
        var fields = (await deployed.ByKindAsync("cyno_field", cancellationToken))
            .Concat(await deployed.ByKindAsync("mobile_cyno_beacon", cancellationToken));
        var counts = await MapTelemetryState.ActiveBeaconCountsAsync(fields, now(),
            owners => fleetStore.FleetMemberIdsAsync(owners, cancellationToken));
        return new PyDict(counts
            .Select(entry => new KeyValuePair<PyValue, PyValue>(
                new PyInt(entry.Key), new PyInt(entry.Value)))
            .ToArray());
    }

    private async Task<MapHistoryStaticData> LoadMapHistoryStaticDataAsync()
    {
        static long Number(JsonElement doc, string field) =>
            doc.TryGetProperty(field, out var value) && value.TryGetInt64(out var number) && number > 0
                ? number
                : 0;

        var groups = await sde.ReadAsync("groups", cancellationToken: CancellationToken.None);
        var groupCategories = groups.ToDictionary(row => row.Key, row => (int)Number(row.Doc, "categoryID"));
        var capsuleGroups = groups
            .Where(row => row.Doc.TryGetProperty("name", out var name) && SdeReader.English(name) == "Capsule")
            .Select(row => row.Key)
            .ToHashSet();
        var types = await sde.ReadAsync("types", cancellationToken: CancellationToken.None);
        var categories = types.ToDictionary(
            row => row.Key,
            row => groupCategories.GetValueOrDefault(Number(row.Doc, "groupID")));
        var capsules = types
            .Where(row => capsuleGroups.Contains(Number(row.Doc, "groupID")))
            .Select(row => row.Key)
            .ToHashSet();
        var factions = (await sde.ReadAsync("factions", cancellationToken: CancellationToken.None))
            .Where(row => Number(row.Doc, "militiaCorporationID") > 0)
            .Select(row => row.Key)
            .ToHashSet();
        return new MapHistoryStaticData(categories, capsules, factions);
    }
}

internal sealed class MapAccessGuardService(IService inner, Func<ClientSession, bool> isBlocked) : IService
{
    public string Name => inner.Name;

    public bool HasMethod(string method) => inner.HasMethod(method);

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        if (Name == "map" && isBlocked(call.Session))
            throw MachoErrors.ThrowUserError(
                "CustomInfo", ("info", new PyStr("The map does not work inside Abyssal Deadspace.")));
        return await inner.CallAsync(call);
    }
}
