using Eve.Characters;
using Eve.Dogma;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Npgsql;

namespace Eve.Host;

/// <summary>One pinned export. Each consumer still owns its connections and on-demand dogma types.</summary>
internal sealed class StaticCatalogCache
{
    internal sealed record Catalogs(CreationCatalog Creation, SkillCatalog Skills, StationCatalog Stations,
        SolarSystemCatalog Systems, Func<SdeReader, DogmaStatic> CreateDogma);

    private readonly SdeReader.CacheScope _rows = new();
    private readonly object _gate = new();
    private (long Build, long? Station, bool ClientFlags) _key;
    private Task<Catalogs>? _loading;

    internal SdeReader Reader(NpgsqlDataSource source) => _rows.CreateReader(source);

    internal Catalogs? Loaded(long build)
    {
        lock (_gate)
            return _key.Build == build && _loading is { IsCompletedSuccessfully: true } ? _loading.Result : null;
    }

    internal Task<Catalogs> GetAsync(SdeReader reader, long build, long? station, bool useEmbeddedFlags)
    {
        lock (_gate)
        {
            var key = (build, station, useEmbeddedFlags);
            if (_key != key || _loading is null or { IsFaulted: true } or { IsCanceled: true })
            {
                _key = key;
                _loading = LoadAsync(reader, station, useEmbeddedFlags);
            }
            return _loading;
        }
    }

    private static async Task<Catalogs> LoadAsync(SdeReader reader, long? station, bool useEmbeddedFlags)
    {
        var creation = await CreationCatalog.LoadAsync(reader, station);
        var skills = await SkillCatalog.LoadAsync(reader);
        var stations = await StationCatalog.LoadAsync(reader);
        var flags = useEmbeddedFlags ? await ClientSystemFlags.LoadAsync(null) : null;
        var systems = await SolarSystemCatalog.LoadAsync(reader, flags);
        var dogma = await DogmaStatic.LoadAsync(reader);
        return new Catalogs(creation, skills, stations, systems, dogma.CreateSessionFactory());
    }
}
