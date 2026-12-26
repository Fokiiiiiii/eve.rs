using Npgsql;

namespace Eve.Host.Tests;

internal static class HostTestDatabase
{
    // Composition tests change process-wide settings and run serially. Never carry a snapshot to another database.
    private static string? _url;
    private static StaticCatalogCache? _catalogs;
    private static (long Build, Eve.Universe.StationCatalog Value)? _stations;

    internal static StaticCatalogCache Catalogs
    {
        get
        {
            var url = Environment.GetEnvironmentVariable("EVE_PG_URL");
            if (_url != url)
            {
                _url = url;
                _catalogs = null;
                _stations = null;
            }
            return _catalogs ??= new StaticCatalogCache();
        }
    }

    internal static HostSettings Settings() => new(
        "", "disabled", new ClusterOptions { NewCharacterExperienceEnabled = false, NewCharacterExperienceMode = "disabled" },
        new Eve.Identity.AccountOptions { AutoCreate = true }, StrictRpc: true) { Catalogs = Catalogs };

    internal static Task<Eve.Universe.StationCatalog> StationsAsync(NpgsqlDataSource source) =>
        StationsAsync(Catalogs.Reader(source));

    internal static async Task<Eve.Universe.StationCatalog> StationsAsync(Eve.Sde.SdeReader reader)
    {
        var build = await reader.BuildAsync() ?? throw new InvalidOperationException("No SDE is loaded.");
        if (Catalogs.Loaded(build) is { } loaded)
            return loaded.Stations;
        if (_stations is { } previous && previous.Build == build)
            return previous.Value;
        var stations = await Eve.Universe.StationCatalog.LoadAsync(reader);
        _stations = (build, stations);
        return stations;
    }

    internal static async Task DropSchemasAsync(NpgsqlDataSource source, IEnumerable<string> schemas)
    {
        var names = string.Join(", ", schemas.Distinct().Select(Eve.Data.Sql.QuoteSchema));
        await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {names} CASCADE");
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task AttachSdeAsync(NpgsqlDataSource target, NpgsqlConnectionStringBuilder source)
    {
        static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
        var user = $"user {Literal(source.Username!)}";
        if (!string.IsNullOrEmpty(source.Password)) user += $", password {Literal(source.Password)}";
        await using var setup = target.CreateCommand($"""
            CREATE EXTENSION postgres_fdw;
            CREATE SERVER sde_source FOREIGN DATA WRAPPER postgres_fdw
                OPTIONS (host {Literal(source.Host!)}, port {Literal(source.Port.ToString())}, dbname {Literal(source.Database!)});
            CREATE USER MAPPING FOR CURRENT_USER SERVER sde_source OPTIONS ({user});
            CREATE SCHEMA sde;
            IMPORT FOREIGN SCHEMA sde FROM SERVER sde_source INTO sde;
            CREATE SCHEMA sde_mission;
            IMPORT FOREIGN SCHEMA sde_mission FROM SERVER sde_source INTO sde_mission;
            """);
        await setup.ExecuteNonQueryAsync();
    }
}
