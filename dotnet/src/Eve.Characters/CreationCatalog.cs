using System.Text.Json;
using Eve.Sde;
using Npgsql;

namespace Eve.Characters;

public sealed record Race(int Id, int ShipTypeId, string ShipName);

public sealed record Bloodline(int Id, int RaceId);

/// <summary>A school: which race it takes and the corporation its pupils join.</summary>
public sealed record School(int Id, int RaceId, long CorporationId);

/// <summary>Where a new character of a corporation starts.</summary>
public sealed record StarterLocation(long CorporationId, long? FactionId, long StationId, int SolarSystemId, int ConstellationId, int RegionId);

/// <summary>
/// What character creation needs from the static data: the four playable races and the rookie ship each starts
/// in, the bloodlines, the schools and their starting stations.
/// </summary>
public sealed class CreationCatalog
{
    /// <summary>
    /// The default schools for the newer creation flow, in fallback order.
    /// </summary>
    public static readonly IReadOnlyList<School> Schools =
    [
        new(31, 4, 1000165), new(32, 4, 1000077),
        new(33, 2, 1000171), new(34, 2, 1000172),
        new(35, 1, 1000045), new(36, 1, 1000044),
        new(37, 8, 1000115), new(38, 8, 1000169),
    ];

    /// <summary>The "character" item type the client shows for each bloodline (a legacy numbering it still expects).</summary>
    private static readonly Dictionary<int, int> CharacterTypes = new()
    {
        [1] = 1373, [2] = 1374, [3] = 1375, [4] = 1376, [5] = 1377, [6] = 1378, [7] = 1379, [8] = 1380,
        [11] = 1383, [12] = 1384, [13] = 1385, [14] = 1386,
    };

    private const int DefaultCharacterType = 1373;

    private readonly Dictionary<int, Race> _races;
    private readonly Dictionary<int, Bloodline> _bloodlines;
    private readonly Dictionary<long, StarterLocation> _starters;
    private readonly Dictionary<int, School> _schools;
    private readonly IReadOnlyDictionary<int, StarterLocation>? _schoolStarters;
    private readonly Dictionary<int, StarterLocation> _qaStarters;

    public CreationCatalog(IEnumerable<Race> races, IEnumerable<Bloodline> bloodlines, IEnumerable<StarterLocation> starters,
        IEnumerable<School>? schools = null, IReadOnlyDictionary<int, StarterLocation>? schoolStarters = null)
    {
        _races = races.ToDictionary(r => r.Id);
        _bloodlines = bloodlines.ToDictionary(b => b.Id);
        _starters = starters.ToDictionary(s => s.CorporationId);
        _schools = (schools ?? Schools).ToDictionary(s => s.Id);
        _schoolStarters = schoolStarters;
        _qaStarters = Schools.Select(school => StarterFor(school.CorporationId))
            .OfType<StarterLocation>()
            .Where(location => location.SolarSystemId > 0)
            .GroupBy(location => location.SolarSystemId)
            .ToDictionary(group => group.Key, group => group.OrderBy(location => location.StationId).First());
    }

    public IReadOnlyCollection<Race> Races => _races.Values;

    public IReadOnlyCollection<Bloodline> Bloodlines => _bloodlines.Values;

    public Race? Race(int id) => _races.GetValueOrDefault(id);

    /// <summary>The name of a rookie ship type, or "" for any other type.</summary>
    public string ShipName(int typeId) => _races.Values.FirstOrDefault(r => r.ShipTypeId == typeId)?.ShipName ?? "";

    public Bloodline? Bloodline(int id) => _bloodlines.GetValueOrDefault(id);

    public StarterLocation? StarterFor(long corporationId) => _starters.GetValueOrDefault(corporationId);

    public IEnumerable<int> QaStarterSystemIds => _qaStarters.Keys;

    public StarterLocation? QaStarterFor(int systemId) => _qaStarters.GetValueOrDefault(systemId);

    public StarterLocation? StarterForSchool(School school) =>
        _schoolStarters is null ? StarterFor(school.CorporationId) : _schoolStarters.GetValueOrDefault(school.Id);

    public School? SchoolFor(int requested, int raceId) =>
        _schools.GetValueOrDefault(requested) is { } school && school.RaceId == raceId
            ? school
            : Schools.Where(s => s.RaceId == raceId).Select(s => _schools.GetValueOrDefault(s.Id)).FirstOrDefault(s => s is not null);

    public static int CharacterTypeId(int bloodlineId) => CharacterTypes.GetValueOrDefault(bloodlineId, DefaultCharacterType);

    public static int CharacterTypeId(int bloodlineId, int fallback) => CharacterTypes.GetValueOrDefault(bloodlineId, fallback);

    /// <summary>
    /// The school a new character joins: the one asked for if it takes that race, else the race's first. Null when the
    /// race has none (only the four playable races do).
    /// </summary>
    public static School? ResolveSchool(int requested, int raceId) =>
        Schools.FirstOrDefault(s => s.Id == requested && s.RaceId == raceId) ?? Schools.FirstOrDefault(s => s.RaceId == raceId);

    /// <summary>
    /// Reads the catalog from the static data. Every new character starts at <paramref name="startStationId"/> when it
    /// is given (as on the reference, which starts everyone at one station), and otherwise at the headquarters of its
    /// school's corporation for the newer flow, or at the school's starting station for the legacy flow.
    /// </summary>
    public static async Task<CreationCatalog> LoadAsync(SdeReader sde, long? startStationId = null, CancellationToken cancellationToken = default)
    {
        var races = new List<(int Id, int ShipType)>();
        foreach (var row in await sde.ReadAsync("races", cancellationToken: cancellationToken))
        {
            // Only the playable races have a rookie ship.
            if (row.Doc.TryGetProperty("shipTypeID", out var ship) && ship.ValueKind == JsonValueKind.Number)
            {
                races.Add(((int)row.Key, ship.GetInt32()));
            }
        }
        var shipNames = (await sde.ReadAsync("types", races.Select(r => (long)r.ShipType), cancellationToken))
            .ToDictionary(r => r.Key, r => SdeReader.English(r.Doc.GetProperty("name")));

        var bloodlines = (await sde.ReadAsync("bloodlines", cancellationToken: cancellationToken))
            .Select(row => new Bloodline((int)row.Key, row.Doc.GetProperty("raceID").GetInt32()))
            .ToList();

        var playableRaces = races.Select(r => r.Id).ToHashSet();
        var schools = (await ReadSchoolsAsync(sde, cancellationToken))
            .Where(row => playableRaces.Contains(row.School.RaceId))
            .ToArray();
        var corporations = (await sde.ReadAsync("npcCorporations", schools.Select(s => s.School.CorporationId).Distinct(), cancellationToken))
            .ToDictionary(row => row.Key, row => row.Doc);

        var headquarters = corporations
            .Where(row => row.Value.TryGetProperty("stationID", out var station) && station.ValueKind == JsonValueKind.Number)
            .ToDictionary(row => row.Key, row => row.Value.GetProperty("stationID").GetInt64());
        var stations = new Dictionary<int, long>();
        foreach (var row in schools)
        {
            if (!corporations.ContainsKey(row.School.CorporationId))
                continue;
            var station = startStationId ?? (row.NewFlow || row.Station == 0
                ? headquarters.GetValueOrDefault(row.School.CorporationId, row.Station)
                : row.Station);
            if (station > 0)
                stations[row.School.Id] = station;
        }
        var stationRows = (await sde.ReadAsync("npcStations", stations.Values.Concat(startStationId is null ? headquarters.Values : []).Distinct(), cancellationToken))
            .ToDictionary(r => r.Key, r => r.Doc.GetProperty("solarSystemID").GetInt32());
        var systems = (await sde.ReadAsync("mapSolarSystems", stationRows.Values.Distinct().Select(v => (long)v), cancellationToken))
            .ToDictionary(r => (int)r.Key, r => (Constellation: r.Doc.GetProperty("constellationID").GetInt32(), Region: r.Doc.GetProperty("regionID").GetInt32()));

        StarterLocation? Locate(long corporationId, long station)
        {
            if (!stationRows.TryGetValue(station, out var systemId) || !systems.TryGetValue(systemId, out var place))
                return null;
            long? faction = corporations[corporationId].TryGetProperty("factionID", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() : null;
            return new StarterLocation(corporationId, faction, station, systemId, place.Constellation, place.Region);
        }

        var schoolStarters = schools.Where(row => stations.ContainsKey(row.School.Id))
            .Select(row => (row.School.Id, Location: Locate(row.School.CorporationId, stations[row.School.Id])))
            .Where(row => row.Location is not null).ToDictionary(row => row.Id, row => row.Location!);
        var starters = corporations.Keys.Select(id => Locate(id, startStationId ?? headquarters.GetValueOrDefault(id))).OfType<StarterLocation>();
        return new CreationCatalog(races.Select(r => new Race(r.Id, r.ShipType, shipNames.GetValueOrDefault(r.ShipType, ""))), bloodlines, starters,
            schools.Select(row => row.School), schoolStarters);
    }

    private static async Task<IEnumerable<(School School, bool NewFlow, long Station)>> ReadSchoolsAsync(SdeReader sde, CancellationToken cancellationToken)
    {
        try
        {
            return (await sde.ReadAsync("schools", cancellationToken: cancellationToken)).Select(row => (
                new School((int)row.Key, row.Doc.GetProperty("raceID").GetInt32(), row.Doc.GetProperty("corporationID").GetInt64()),
                row.Doc.TryGetProperty("isStarterSpaceSchool", out var starterSpace) && starterSpace.ValueKind == JsonValueKind.True,
                row.Doc.TryGetProperty("startingStations", out var startingStations) && startingStations.ValueKind == JsonValueKind.Array
                    ? startingStations.EnumerateArray().Select(station => station.GetInt64()).FirstOrDefault()
                    : 0));
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Older static data builds did not export schools.
            return Schools.Select(school => (school, true, 0L));
        }
    }
}
