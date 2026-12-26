using System.Diagnostics;
using Eve.Data;
using Npgsql;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal static class BackupCheck
{
    internal static void CheckNames(string live, string scratch)
    {
        if (string.IsNullOrWhiteSpace(live) || string.Equals(live, scratch, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The restore database must differ from the live database.");
        Sql.CheckSchema(scratch);
    }

    internal static async Task<string> RunAsync(NpgsqlDataSource source, string connectionString, string identity,
        string support, string path, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new ArgumentException("backupcheck ABSOLUTE_CUSTOM_DUMP_PATH");
        var scratch = $"eve_restore_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        await using var live = await source.OpenConnectionAsync(ct);
        CheckNames(live.Database, scratch);
        if (settings.Host is not { Length: > 0 } host || host.Contains(','))
            throw new ArgumentException("Backup verification requires one PostgreSQL host.");
        settings.Database = live.Database == "postgres" ? "template1" : "postgres";
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync(ct);
        // Keep the maintenance audit outside the database being checked.
        Console.Error.WriteLine($"audit actor=0 command=cli.backupcheck database={scratch} result=started");
        var result = "failed";
        await Sql.ExecuteAsync(admin, null, $"CREATE DATABASE {scratch} TEMPLATE template0", CancellationToken.None);
        object? oid = null;
        try
        {
            oid = await Sql.ScalarAsync(admin, null, "SELECT oid FROM pg_database WHERE datname = $1", CancellationToken.None, scratch)
                ?? throw new InvalidOperationException("Restore database missing.");
            settings.Database = scratch;
            await RestoreAsync(settings, path, ct);
            await using var restored = new NpgsqlConnection(settings.ConnectionString);
            await restored.OpenAsync(ct);
            var expected = await ReadAsync(live, identity, support, ct);
            var actual = await ReadAsync(restored, identity, support, ct);
            var differences = expected.Keys.Union(actual.Keys).Where(k => expected.GetValueOrDefault(k) != actual.GetValueOrDefault(k)).ToArray();
            if (differences.Length != 0)
                throw new ArgumentException("Restored, but it differs from the live database (rows written after the backup count too): " +
                    string.Join(", ", differences.Select(k => k.EndsWith(".migrations", StringComparison.Ordinal) ? k
                        : $"{k} live={expected.GetValueOrDefault(k)} backup={actual.GetValueOrDefault(k)}")) + ".");
            result = "matched";
            return $"Backup matched {expected.Count} checks (row counts and migration histories).";
        }
        finally
        {
            if (oid is null || !Equals(oid, await Sql.ScalarAsync(admin, null, "SELECT oid FROM pg_database WHERE datname = $1",
                CancellationToken.None, scratch)))
                throw new InvalidOperationException("Restore database identity changed. Cleanup refused.");
            await Sql.ExecuteAsync(admin, null, $"DROP DATABASE {scratch}", CancellationToken.None);
            Console.Error.WriteLine($"audit actor=0 command=cli.backupcheck database={scratch} result={result} removed=true");
        }
    }

    private static async Task RestoreAsync(NpgsqlConnectionStringBuilder settings, string path, CancellationToken ct)
    {
        var start = new ProcessStartInfo("pg_restore")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "--format=custom", "--exit-on-error", "--no-owner", "--no-privileges", "--no-password",
                "--host", settings.Host!, "--port", settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--dbname", settings.Database!, "--", path }
        };
        if (settings.Username is { } user) start.Environment["PGUSER"] = user;
        if (settings.Password is { } password) start.Environment["PGPASSWORD"] = password;
        start.Environment.Remove("PGSERVICE");
        start.Environment.Remove("PGHOSTADDR");
        start.Environment.Remove("PGOPTIONS");
        start.Environment["PGSSLMODE"] = settings.SslMode switch
        {
            SslMode.VerifyFull => "verify-full", SslMode.VerifyCA => "verify-ca",
            _ => settings.SslMode.ToString().ToLowerInvariant(),
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pg_restore.");
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        finally { await drain; }
        if (process.ExitCode != 0) throw new ArgumentException($"pg_restore failed with exit code {process.ExitCode}.");
    }

    internal static async Task<Dictionary<string, string>> ReadAsync(NpgsqlConnection connection, string identity,
        string support, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await Sql.ExecuteAsync(connection, tx, "SET TRANSACTION READ ONLY", ct);
        var wallet = Env("EVE_WALLET_SCHEMA", Eve.Wallet.PgWalletStore.DefaultSchema);
        (string Schema, string Table)[] tables =
        [
            (identity, "accounts"), (Env("EVE_CHARACTERS_SCHEMA", Eve.Characters.PgCharacterStore.DefaultSchema), "characters"),
            (Env("EVE_INVENTORY_SCHEMA", Eve.Inventory.PgItemStore.DefaultSchema), "items"),
            (wallet, "balances"), (wallet, "journal"), (Env("EVE_MARKET_SCHEMA", Eve.Market.MarketStore.DefaultSchema), "orders"),
            (support, "petitions"), (support, "petition_messages")
        ];
        var values = new Dictionary<string, string>();
        foreach (var (schema, table) in tables)
            values[$"{schema}.{table}"] = (string)(await Sql.ScalarAsync(connection, tx,
                $"SELECT count(*)::text FROM {Sql.QuoteSchema(schema)}.{table}", ct))!;
        foreach (var schema in tables.Select(t => t.Schema).Distinct())
            values[$"{schema}.migrations"] = (string)(await Sql.ScalarAsync(connection, tx,
                $"SELECT coalesce(json_agg(name ORDER BY name)::text, '[]') FROM {Sql.QuoteSchema(schema)}.migrations", ct))!;
        return values;
    }
}
