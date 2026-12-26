using Eve.Data;
using Eve.Host;
using Eve.Host.Persistence;
using Eve.Identity;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Npgsql;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class InGameReportPersistenceHostTests : IAsyncLifetime
{
    private static readonly string[] SchemaVariables =
    [
        "EVE_ACCESS_GROUPS_SCHEMA", "EVE_AGENTS_SCHEMA", "EVE_ASSET_SAFETY_SCHEMA", "EVE_BOOKMARKS_SCHEMA",
        "EVE_CHARACTERS_SCHEMA", "EVE_CONTRABAND_SCHEMA", "EVE_CONTRACTS_SCHEMA", "EVE_CORPORATIONS_SCHEMA",
        "EVE_CRIMEWATCH_SCHEMA", "EVE_ESS_SCHEMA", "EVE_FACTIONWARFARE_SCHEMA", "EVE_FITTING_SCHEMA",
        "EVE_FLEET_SCHEMA", "EVE_GAMESTORE_SCHEMA", "EVE_GLOBAL_CONFIG_SCHEMA", "EVE_IDENTITY_SCHEMA",
        "EVE_INDUSTRY_SCHEMA", "EVE_INSURGENCY_SCHEMA", "EVE_INVENTORY_SCHEMA", "EVE_LOGIN_SCHEMA",
        "EVE_MARKET_SCHEMA", "EVE_NPC_SCHEMA", "EVE_PLANETS_SCHEMA", "EVE_PROJECT_DISCOVERY_SCHEMA",
        "EVE_RAFFLE_SCHEMA", "EVE_SKILLS_SCHEMA", "EVE_SKINR_SCHEMA", "EVE_SPACE_SCHEMA",
        "EVE_STRUCTURES_SCHEMA", "EVE_SUPPORT_SCHEMA", "EVE_TRADE_SCHEMA", "EVE_WALLET_SCHEMA",
        "EVE_WORMHOLE_SCHEMA", "EVE_XMPP_SCHEMA",
    ];

    private readonly string _prefix = "ir" + Guid.NewGuid().ToString("N")[..10];
    private readonly Dictionary<string, string?> _saved = [];
    private readonly List<string> _schemas = [];
    private HostRuntime? _host;

    private string Schema(string variable) =>
        _prefix + "_" + variable["EVE_".Length..^"_SCHEMA".Length].ToLowerInvariant();

    public Task InitializeAsync()
    {
        foreach (var variable in SchemaVariables)
        {
            _saved[variable] = Environment.GetEnvironmentVariable(variable);
            var schema = Schema(variable);
            _schemas.Add(schema);
            Environment.SetEnvironmentVariable(variable, schema);
        }

        foreach (var (name, value) in new[] { ("EVE_SIM", "off"), ("EVE_MARKET_SEED", "skip"), ("EVE_WORMHOLES", "off") })
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.ShutdownAsync();
            _host = null;
        }

        if (Environment.GetEnvironmentVariable("EVE_PG_URL") is { } url)
        {
            await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
            foreach (var schema in _schemas)
            {
                await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }

        foreach (var (name, value) in _saved)
            Environment.SetEnvironmentVariable(name, value);
    }

    private static HostSettings Settings() => new(
        "", "disabled", new ClusterOptions { NewCharacterExperienceEnabled = false, NewCharacterExperienceMode = "disabled" },
        new AccountOptions { AutoCreate = true }, StrictRpc: true);

    private static ServiceCall Call(ClientSession session, string method, params PyValue[] args) =>
        new() { Session = session, Method = method, Args = args };

    private static async Task<long> ReportCountAsync(NpgsqlDataSource source)
    {
        var schema = Environment.GetEnvironmentVariable("EVE_SUPPORT_SCHEMA")!;
        await using var command = source.CreateCommand($"SELECT count(*) FROM \"{schema}\".ingame_reports");
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [PgFact]
    public async Task ReportBot_is_committed_before_success_and_appears_in_the_open_staff_inbox()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        _host = await HostComposition.BuildAsync(Settings());
        var service = _host.Registry.Lookup("userSvc") ?? throw new InvalidOperationException("userSvc is not registered");
        var reporter = new ClientSession { UserId = 77, CharacterId = 42 };
        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            service.CallAsync(Call(reporter, "ReportBot", new PyLong(42))).AsTask());

        Assert.Same(PyBool.True, await service.CallAsync(Call(reporter, "ReportBot", new PyLong(43))));
        Assert.Equal(1L, await ReportCountAsync(source));

        var identity = Schema("EVE_IDENTITY_SCHEMA");
        var support = Schema("EVE_SUPPORT_SCHEMA");
        var accounts = new PgAccountDirectory(source, new AccountOptions(), identity);
        var sessions = new ConnectedSessions();
        var petitions = new Petitions(source, support, sessions, new StaffAuditStore(source, identity));
        var operators = new OperatorCommands(source, accounts, support, sessions, new ServerLifecycle(null!, sessions), petitions);
        using var report = System.Text.Json.JsonDocument.Parse(await operators.ExecuteAsync("reports", "open", null, null, default));
        Assert.Equal("ReportBot", report.RootElement.GetProperty("method_name").GetString());
        Assert.Equal("macro_use", report.RootElement.GetProperty("report_type").GetString());
        Assert.Equal(42L, report.RootElement.GetProperty("reporter_character_id").GetInt64());
        Assert.Equal(77L, report.RootElement.GetProperty("reporter_account_id").GetInt64());
        Assert.Equal(43L, report.RootElement.GetProperty("target_character_id").GetInt64());
    }

    [PgFact]
    public async Task Registered_spam_report_survives_restart_with_the_original_evidence()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        _host = await HostComposition.BuildAsync(Settings());
        var service = Assert.IsAssignableFrom<IService>(_host.Registry.Lookup("userSvc"));
        var reporter = new ClientSession { UserId = 77, CharacterId = 42 };
        var entries = new PyList([new PyWString("newest"), new PyStr("earlier")]);
        Assert.Same(PyBool.True, await service.CallAsync(Call(reporter, "ReportISKSpammer",
            new PyInt(43), new PyStr("local"), entries)));
        Assert.Equal(1L, await ReportCountAsync(source));
        await _host.ShutdownAsync();
        _host = null;
        _host = await HostComposition.BuildAsync(Settings());
        var schema = Schema("EVE_SUPPORT_SCHEMA");
        await using var command = source.CreateCommand($"""
            SELECT reporter_character_id, reporter_account_id, target_character_id, chat_channel, chat_content
            FROM "{schema}".ingame_reports
            WHERE method_name = 'ReportISKSpammer' AND report_type = 'isk_spam' AND state = 'open'
            """);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(42L, reader.GetInt64(0));
        Assert.Equal(77L, reader.GetInt64(1));
        Assert.Equal(43L, reader.GetInt64(2));
        Assert.Equal("local", reader.GetString(3));
        Assert.Equal("newest\nearlier", reader.GetString(4));
        Assert.False(await reader.ReadAsync());
    }

    [PgFact]
    public async Task Registered_ingame_reports_are_durable_and_preserve_the_client_payload()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        _host = await HostComposition.BuildAsync(Settings());
        var service = _host.Registry.Lookup("ingamereport") ?? throw new InvalidOperationException("ingamereport is not registered");
        var session = new ClientSession { UserId = 77, CharacterId = 42 };

        var methods = new (string Method, PyValue[] Args)[]
        {
            ("report_inappropriate_language", [new PyLong(9001), new PyWString("reason"), new PyWString("time"), new PyWString("channel"), new PyWString("chat content")]),
            ("report_offensive_mail", [new PyLong(9002), new PyWString("mail reason")]),
            ("report_macro_use", [new PyLong(9003), new PyWString("macro reason")]),
            ("report_questionable_transaction", [new PyLong(9004), new PyWString("transaction reason")]),
            ("report_inappropriate_character_name", [new PyLong(9005), new PyWString("name reason")]),
            ("report_exploit_abuse", [new PyLong(9006), new PyWString("exploit reason")]),
            ("report_gambling", [new PyLong(9007), new PyWString("gambling reason")]),
            ("report_other", [new PyLong(9008), new PyWString("other reason")]),
        };

        foreach (var (method, args) in methods)
            Assert.Same(PyNone.Instance, await service.CallAsync(Call(session, method, args)));

        var invalid = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(
            Call(session, "report_other", new PyWString("9009"), new PyWString("not an id"))).AsTask());
        Assert.StartsWith("INGAME_REPORT_", invalid.Error.UserErrorMessage);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(index => service.CallAsync(Call(session, "report_other",
            new PyLong(9100 + index), new PyWString($"concurrent report {index}"))).AsTask()));

        await _host.ShutdownAsync();
        _host = null;

        var schemaName = Schema("EVE_SUPPORT_SCHEMA");
        await using var tableCommand = source.CreateCommand("SELECT to_regclass($1)::text");
        tableCommand.Parameters.AddWithValue($"\"{schemaName}\".ingame_reports");
        var table = await tableCommand.ExecuteScalarAsync();
        Assert.NotNull(table);

        var rows = new List<(string Type, long Reporter, long? Account, long Target, string Comments, string? ChatTime, string? ChatChannel, string? ChatContent)>();
        await using (var command = source.CreateCommand($"""
            SELECT report_type, reporter_character_id, reporter_account_id, target_character_id,
                   comments, chat_time, chat_channel, chat_content
            FROM "{schemaName}".ingame_reports ORDER BY report_id
            """))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetString(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.GetInt64(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
        }

        Assert.Equal(12, rows.Count);
        Assert.Equal("inappropriate_language", rows[0].Type);
        Assert.Equal(42L, rows[0].Reporter);
        Assert.Equal<long?>(77L, rows[0].Account);
        Assert.Equal(9001L, rows[0].Target);
        Assert.Equal("reason", rows[0].Comments);
        Assert.Equal("time", rows[0].ChatTime);
        Assert.Equal("channel", rows[0].ChatChannel);
        Assert.Equal("chat content", rows[0].ChatContent);
        Assert.Equal(methods.Select(method => method.Method.Replace("report_", "", StringComparison.Ordinal)),
            rows.Take(methods.Length).Select(row => row.Type));

        _host = await HostComposition.BuildAsync(Settings());
        service = _host.Registry.Lookup("ingamereport") ?? throw new InvalidOperationException("ingamereport is not registered after restart");
        Assert.Same(PyNone.Instance, await service.CallAsync(Call(session, "report_other", new PyLong(9010), new PyWString("after restart"))));
        Assert.Equal(13, await ReportCountAsync(source));
    }

}
