using Eve.Data;
using Eve.Host.Persistence;
using Eve.Host.PublicGateway;
using Eve.Identity;
using Eve.Scheduler;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Slash;
using Npgsql;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class OperatorTests
{
    [Fact]
    public async Task Staff_rules_use_account_bits_and_stop_deadlines_skip_missed_notices()
    {
        Assert.Equal((1L << 58) | (1L << 29) | 2, Assert.Single(GameMasterRoles.ParseGrants("user=ROLEADMIN+ACCOUNTMANAGEMENT+BANNING")).Mask);
        Assert.Throws<FormatException>(() => GameMasterRoles.ParseGrants("user=ADMIN+UNKNOWN"));
        var now = DateTimeOffset.UnixEpoch;
        Assert.Null(AccountBan.Refusal(false, "reason", null, now));
        Assert.Null(AccountBan.Refusal(true, "reason", now, now));
        Assert.Equal("ACCOUNTBANNED:reason", AccountBan.Refusal(true, "reason", now.AddSeconds(1), now));
        Assert.Equal("ACCOUNTBANNED:reason", AccountBan.Refusal(true, "reason", null, now));
        Assert.Equal("ACCOUNTBANNED", AccountBan.Refusal(true, null, null, now));

        var stop = new PlannedStop(7_200_000, true, "upgrade");
        Assert.Equal(3_600_000, stop.Next(0));
        Assert.Equal(6_300_000, stop.Next(3_600_000));
        Assert.Equal(6_900_000, stop.Next(6_400_000));
        Assert.Equal(stop.When, stop.Next(6_900_000));
        Assert.False(stop.Due(stop.When - 1));
        Assert.True(stop.Due(stop.When));
        Assert.Equal(75, stop.ExitCode);
        Assert.Equal(0, (stop with { Restart = false }).ExitCode);

        var slash = new SlashService(null!, hasLegacyAccess: _ => true);
        var invoked = 0;
        slash.AddOperatorCommand("grant", GameMasterRoles.Admin, (_, _) => Task.FromResult((++invoked).ToString()));
        var session = new ClientSession { UserId = 1 };
        session.Set("role", new PyLong(GameMasterRoles.Admin));
        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        var call = new ServiceCall { Method = "SlashCmd", Session = session, Args = [new PyStr("/grant 2 ADMIN")] };
        Assert.Equal(new PyStr(SlashService.NotGameMaster), await slash.SlashCmd(call));
        Assert.Equal(0, invoked);
        session.Set("accountRole", new PyLong(GameMasterRoles.Admin));
        Assert.Equal(new PyStr("1"), await slash.SlashCmd(call));
        Assert.Equal(1, invoked);
        Assert.True(ServerLifecycle.MayLogin(true, GameMasterRoles.Gml));
        Assert.False(ServerLifecycle.MayLogin(true, 0));
        Assert.True(ServerLifecycle.MayLogin(false, 0));
    }

    [Fact]
    public async Task Operator_permissions_and_report_bounds()
    {
        Assert.Equal(7, OperatorCommands.ReportDays(""));
        Assert.Equal(31, OperatorCommands.ReportDays("31"));
        foreach (var invalid in new[] { "-1", "0", "32", "1 2" })
            Assert.Throws<ArgumentException>(() => OperatorCommands.ReportDays(invalid));
        Assert.Throws<ArgumentException>(() => BackupCheck.CheckNames("live", "live"));
        Assert.Throws<ArgumentException>(() => BackupCheck.CheckNames("live", "LIVE"));
        BackupCheck.CheckNames("live", "eve_restore_test");

        await using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var sessions = new ConnectedSessions();
        var directory = new PgAccountDirectory(source, new AccountOptions());
        var inbox = new Petitions(source, "support", sessions, new StaffAuditStore(source, directory.Schema));
        var commands = new OperatorCommands(source, directory, "support", sessions, new ServerLifecycle(null!, sessions), inbox);
        var player = new ClientSession { UserId = 1, CharacterId = 42 };
        player.Set("role", new PyLong(long.MaxValue));
        ServiceCall Call(string method) => new() { Session = player, Method = method, Args = [new PyInt(1), new PyInt(2)] };
        foreach (var command in new[] { "marketdiff", "backupcheck", "incursions", "economy", "players", "boostsov", "answer", "closepetition" })
            if (command is "marketdiff" or "backupcheck")
                await Assert.ThrowsAsync<ArgumentException>(() => commands.ExecuteAsync(command, "", null, Call("SlashCmd"), default));
            else
                await Assert.ThrowsAsync<MachoWrappedException>(() => commands.ExecuteAsync(command, "", null, Call("SlashCmd"), default));

        IService service = new Eve.Services.Core.PetitionerService(inbox.InvokeAsync);
        foreach (var method in new[] { "ClaimPetition", "UnClaimPetition", "PetitioneeChat", "ClosePetition", "GetPetitionQueue", "GetClaimedPetitions" })
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await service.CallAsync(Call(method)));
        IService registry = new Eve.Services.Corporations.WarRegistryService(source, null!, null!, null!, null, () => 0);
        foreach (var method in new[] { "GMSetDeclareTime", "GMSetWarFinishTime", "GMJoinDefender", "GMActivateDefender", "GMDeactivateDefender", "GMExtendAllyContract" })
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await registry.CallAsync(Call(method)));

        var slash = new SlashService(null!, hasLegacyAccess: _ => true);
        commands.Register(slash);
        Assert.Equal(new PyStr(SlashService.NotGameMaster), await slash.SlashCmd(new ServiceCall
            { Session = player, Method = "SlashCmd", Args = [new PyStr("/boostsov")] }));

        var handlers = new SovHubGateway(new Dictionary<int, SovHubUpgradeDefinition>(), (_, _) => throw new InvalidOperationException(),
            (account, character) => player.UserId == account && player.CharacterId == character &&
                GameMasterRoles.Has(player, GameMasterRoles.Programmer),
            hub => hub == 7 ? new SovWorkforce("export", 42, 300, true, 125, new Dictionary<long, ulong>()) : null).Handlers();
        const string api = "eve_public.sovereignty.hub.workforce.api.";
        async Task<GatewayAnswer> Read(string method, long account)
        {
            var type = api + method + "Request";
            return await handlers[type](new GatewayRequest([], type, [10, 2, 8, 7], 42) { AuthenticatedAccountId = account }, default);
        }
        Assert.Equal(403u, (await Read("GetState", 1)).StatusCode);
        Assert.Equal(403u, (await Read("GetConfiguration", 1)).StatusCode);
        player.Set("accountRole", new PyLong(GameMasterRoles.Programmer));
        Assert.Equal(403u, (await Read("GetState", 2)).StatusCode);
        static ProtoField Field(ReadOnlyMemory<byte> bytes, int number) =>
            Assert.Single(ProtoReader.Fields(bytes), f => f.Number == number);
        var state = await Read("GetState", 1);
        Assert.Equal(api + "GetStateResponse", state.ResponseTypeName);
        var connected = Field(Field(Field(state.Payload, 1).Bytes, 3).Bytes, 5).Bytes;
        Assert.Equal(125ul, Field(connected, 2).Scalar);
        var config = await Read("GetConfiguration", 1);
        Assert.Equal(300ul, Field(Field(Field(config.Payload, 1).Bytes, 3).Bytes, 2).Scalar);
    }

    [PgFact]
    public async Task Operator_reports_use_session_intervals_and_journal_types_and_backup_reads_detect_drift()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var identity = "ops_identity_" + suffix;
        var support = "ops_support_" + suffix;
        var names = new[] { "EVE_LOGIN_SCHEMA", "EVE_WALLET_SCHEMA", "EVE_SPACE_SCHEMA",
            "EVE_INVENTORY_SCHEMA", "EVE_MARKET_SCHEMA", "EVE_CHARACTERS_SCHEMA" };
        var saved = names.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name));
        var schemas = names.Select((_, i) => $"ops_{suffix}_{i}").ToArray();
        try
        {
            for (var i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], schemas[i]);
            await PgAccountDirectory.MigrateAsync(source, identity);
            await PersistenceInGameReportStore.MigrateAsync(source, support);
            var history = new PgAccruedTimeStore(source, schemas[0]);
            await history.MigrateAsync();
            await Eve.Wallet.PgWalletStore.MigrateAsync(source, schemas[1]);
            await Eve.Services.Space.Incursions.IncursionDirector.MigrateAsync(source, schemas[2]);
            await Eve.Inventory.PgItemStore.MigrateAsync(source, schemas[3]);
            await Eve.Market.MarketStore.MigrateAsync(source, schemas[4]);
            await Eve.Characters.PgCharacterStore.MigrateAsync(source, schemas[5]);
            var directory = new PgAccountDirectory(source, new AccountOptions(), identity);
            var sessions = new ConnectedSessions();
            var inbox = new Petitions(source, support, sessions, new StaffAuditStore(source, identity));
            var commands = new OperatorCommands(source, directory, support, sessions, new ServerLifecycle(null!, sessions), inbox);
            Task<string> Run(string name, string args = "") => commands.ExecuteAsync(name, args, null, null, default);
            await using var db = await source.OpenConnectionAsync();
            var baseline = await BackupCheck.ReadAsync(db, identity, support, default);
            var account = await directory.CreateAccountAsync("report-test", new byte[20], default);
            var midnight = DateTime.UtcNow.Date.Ticks;
            await history.CloseAsync(await history.OpenAsync(account, midnight - 1), midnight + 1);
            await history.CloseAsync(await history.OpenAsync(account, midnight + 2), midnight + 3);
            var players = (await Run("players", "2")).Split('\n');
            Assert.Equal(3, players.Length);
            Assert.Contains("\"online\":1", players[1]);
            Assert.Contains("\"online\":1", players[2]);
            Assert.Contains("\"new_accounts\":1", players[1]);
            Assert.DoesNotContain("report-test", string.Join("", players));
            await Sql.ExecuteAsync(db, null, $"""
                INSERT INTO {schemas[1]}.balances(owner_id, isk, plex) VALUES (10, 7, 0);
                """, default);
            await Sql.ExecuteAsync(db, null, $"""
                INSERT INTO {schemas[1]}.journal(owner_id, counterparty_id, ref_type_id, amount, balance, reason, time_ms, operation_key)
                VALUES (10, 20, 42, 10, 10, 'private', $1, 'one'), (10, 20, 42, -3, 7, 'private', $1, 'two');
                """, default, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await Sql.ExecuteAsync(db, null, $"""
                INSERT INTO {schemas[2]}.incursions(band, constellation_id, staging_system_id, systems, phase,
                    phase_since_ms, phase_due_ms, influence, reward_group_id, started_ms)
                VALUES ('high', 1, 2, ARRAY[2], 'mobilized', 0, 1000, 0.5, 1, 0);
                """, default);
            var economy = await Run("economy", "1");
            Assert.DoesNotContain("private", economy);
            using var row = System.Text.Json.JsonDocument.Parse(economy);
            Assert.Equal(42, row.RootElement.GetProperty("reason").GetInt32());
            Assert.Equal(10m, row.RootElement.GetProperty("isk_in").GetDecimal());
            Assert.Equal(3m, row.RootElement.GetProperty("isk_out").GetDecimal());
            Assert.Contains("mobilized", await Run("incursions"));
            await Sql.ExecuteAsync(db, null, $"INSERT INTO {support}.migrations(name) VALUES ('test_drift')", default);
            var changed = await BackupCheck.ReadAsync(db, identity, support, default);
            Assert.NotEqual(baseline[$"{identity}.accounts"], changed[$"{identity}.accounts"]);
            Assert.NotEqual(baseline[$"{support}.migrations"], changed[$"{support}.migrations"]);
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
            foreach (var schema in schemas.Append(identity).Append(support))
                await using (var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE"))
                    await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class Sink : IPacketSink
    {
        internal List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    [PgFact]
    public async Task Stop_restores_notices_cancels_and_commits_before_exit()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "operator_jobs_" + Guid.NewGuid().ToString("N");
        await DurableScheduler.MigrateAsync(source, schema);
        try
        {
            long now = 0;
            var sessions = new ConnectedSessions();
            var plan = new PlannedStop(7_200_000, true, "upgrade");
            await using (var first = new DurableScheduler(source, () => now, schema: schema))
            {
                var initial = new ServerLifecycle(first, sessions);
                await initial.InitializeAsync();
                await initial.ScheduleAsync(plan, default);
            }
            await using var scheduler = new DurableScheduler(source, () => now, schema: schema);
            var lifecycle = new ServerLifecycle(scheduler, sessions);
            await lifecycle.InitializeAsync();
            var sink = new Sink();
            var player = new ClientSession(sink) { UserId = 1 };
            sessions.Add(player);
            player.AttributesChanged += lifecycle.OnSessionChanged;
            player.ChangeLocally(("charid", new PyInt(42)));
            Assert.Equal(["OnClusterShutdownInitiated"], sink.Packets.Select(NoticeName));
            now = 3_600_000;
            Assert.Equal(1, await scheduler.RunDueAsync());
            Assert.Equal(["OnClusterShutdownInitiated", "OnClusterShutdownInitiated"], sink.Packets.Select(NoticeName));
            await lifecycle.ScheduleAsync(null, default);
            Assert.Equal(["OnClusterShutdownInitiated", "OnClusterShutdownInitiated", "OnClusterShutdownCancelled"],
                sink.Packets.Select(NoticeName));

            static string NoticeName(PyValue packet)
            {
                var state = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args);
                var address = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(state.Items[2]).Args);
                return Assert.IsType<PyStr>(address.Items[1]).Value;
            }
            now = plan.When;
            Assert.Equal(0, await scheduler.RunDueAsync());
            Assert.False(lifecycle.Exit.IsCompleted);
            await lifecycle.ScheduleAsync(plan with { When = now + 1000 }, default);
            now += 1000;
            Assert.Equal(1, await scheduler.RunDueAsync());
            Assert.True(lifecycle.Exit.IsCompletedSuccessfully);
            Assert.Equal(75, await lifecycle.Exit);
            Assert.Null(await scheduler.FindAsync("host.shutdown", "cluster"));

            // The stop fell into a time when the host was down: the next start must not stop again.
            var before = new ServerLifecycle(scheduler, sessions);
            await before.ScheduleAsync(plan with { When = now + 1000 }, default);
            now += 2000;
            await using var restarted = new DurableScheduler(source, () => now, schema: schema);
            var after = new ServerLifecycle(restarted, sessions);
            await after.InitializeAsync();
            Assert.Equal(0, await restarted.RunDueAsync());
            Assert.False(after.Exit.IsCompleted);
            Assert.EndsWith("plan=none", after.Status, StringComparison.Ordinal);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Operator_inbox_scopes_messages_and_records_cli_actions()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var identity = "operator_id_" + Guid.NewGuid().ToString("N");
        var support = "operator_support_" + Guid.NewGuid().ToString("N");
        await PgAccountDirectory.MigrateAsync(source, identity);
        try
        {
            await PersistenceInGameReportStore.MigrateAsync(source, support);
            var directory = new PgAccountDirectory(source, new AccountOptions(), identity);
            var sessions = new ConnectedSessions();
            var sink = new Sink();
            var player = new ClientSession(sink) { UserId = 1, CharacterId = 42 };
            player.Set("solarsystemid2", new PyInt(10));
            player.Set("corpid", new PyInt(11));
            string? disconnected = null;
            player.AttachDisconnectClient(reason => disconnected = reason);
            sessions.Add(player);
            var petitions = new Petitions(source, support, sessions, new StaffAuditStore(source, identity));
            var commands = new OperatorCommands(source, directory, support, sessions, new ServerLifecycle(null!, sessions), petitions);
            Task<string> Run(string name, string args) => commands.ExecuteAsync(name, args, null, null, default);
            ValueTask<PyValue?> Call(string method, params PyValue[] args) =>
                petitions.InvokeAsync(new ServiceCall { Method = method, Session = player, Args = args });

            await Run("announce", "system 9 test");
            Assert.Empty(sink.Packets);
            await Run("announce", "corp 11 test");
            Assert.Single(sink.Packets);
            await new PersistenceInGameReportStore(source, support).SubmitAsync(new("report_other", "other", 42, 1, 43, "review"), default);
            Assert.Contains("review", await Run("reports", "open"));
            await Run("report", "1 done");
            Assert.Equal("No rows.", await Run("reports", "open"));
            Assert.Contains("review", await Run("reports", "done"));

            Assert.Equal(PyBool.True, await Call("CreatePetition", new PyStr("subject"), new PyStr("body"), new PyInt(1)));
            Assert.Single(Assert.IsType<PyList>(await Call("GetMyPetitionsEx")).Items);
            var staff = new ClientSession { UserId = 2, CharacterId = 50 };
            staff.Set("accountRole", new PyLong(GameMasterRoles.Petitionee));
            IService inbox = new Eve.Services.Core.PetitionerService(petitions.InvokeAsync);
            ValueTask<PyValue> Staff(string method, params PyValue[] args) =>
                inbox.CallAsync(new ServiceCall { Session = staff, Method = method, Args = args });
            Assert.Single(Assert.IsType<PyList>(await Staff("GetPetitionQueue", new PyInt(1))).Items);
            Assert.Equal(new PyInt(1), await Staff("ClaimPetition", new PyInt(1)));
            Assert.Single(Assert.IsType<PyList>(await Staff("GetClaimedPetitions")).Items);
            Assert.Empty(Assert.IsType<PyList>(await Staff("GetPetitionQueue", new PyInt(1))).Items);
            await Assert.ThrowsAsync<ArgumentException>(() => petitions.AnswerAsync(1, 51, "other", false, default));
            await Staff("PetitioneeChat", new PyInt(1), new PyStr("private"), PyBool.True);
            await Run("answer", "1 reply");
            Assert.Single(Assert.IsType<PyList>(await Call("GetUnreadMessages")).Items);
            Assert.Single(Assert.IsType<PyList>(await Call("GetPetitionMessages", new PyInt(1))).Items);
            await Call("MarkAsRead", new PyInt(2));
            Assert.Empty(Assert.IsType<PyList>(await Call("GetUnreadMessages")).Items);
            player.CharacterId = 43;
            Assert.Empty(Assert.IsType<PyList>(await Call("GetPetitionMessages", new PyInt(1))).Items);
            await Staff("ClosePetition", new PyInt(1));
            Assert.Contains("returned: None", await Run("audit", "actor=2 command=petitioner.ClosePetition"));
            Assert.DoesNotContain("reply", await Run("audit", "actor=0 command=cli.answer"));
            player.CharacterId = 42;
            petitions = new Petitions(source, support, sessions, new StaffAuditStore(source, identity));
            var closed = Assert.IsType<PyObject>(Assert.Single(Assert.IsType<PyList>(await Call("GetMyPetitionsEx")).Items));
            Assert.Equal(new PyInt(1), Assert.IsType<PyDict>(closed.Args).Entries.Single(e => e.Key.Equals(new PyStr("closed"))).Value);
            Assert.Single(Assert.IsType<PyList>(await Call("GetPetitionMessages", new PyInt(1))).Items);
            await Assert.ThrowsAsync<ArgumentException>(() => Run("answer", "1 late"));
            await commands.ExecuteAsync("createaccount", "user", new byte[20], null, default);
            await Run("ban", "1 review");
            Assert.Equal("ACCOUNTBANNED:review", disconnected);
            Assert.Contains("review", await Run("audit", "actor=0 command=cli.ban"));
            Assert.DoesNotContain("password_hash", await Run("accounts", ""));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {identity}, {support} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Petition_rating_requires_the_closed_owner_and_round_trips_after_update()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var support = "rating_" + Guid.NewGuid().ToString("N");
        var sessions = new ConnectedSessions();
        var audit = new StaffAuditStore(source, "identity");
        var petitions = new Petitions(source, support, sessions, audit);
        var owner = new ClientSession { UserId = 1, CharacterId = 42 };
        var other = new ClientSession { UserId = 2, CharacterId = 43 };

        try
        {
            await PersistenceInGameReportStore.MigrateAsync(source, support);
            IService service = new Eve.Services.Core.PetitionerService(petitions.InvokeAsync);
            Task<PyValue> Call(ClientSession pilot, string method, params PyValue[] args) =>
                service.CallAsync(new ServiceCall { Method = method, Session = pilot, Args = args }).AsTask();
            var groups = Assert.IsType<PyDict>(Assert.IsType<PyList>(await Call(owner, "GetCategoryHierarchicalInfo")).Items[0]);
            Assert.Equal(new PyStr("en-us"), Assert.IsType<PyTuple>(Assert.Single(groups.Entries).Value).Items[1]);
            await Call(owner, "CreatePetition", new PyStr("subject"), new PyStr("body"), new PyInt(1));

            var id = new PyInt(1);
            var at = new PyLong(133000000000000000L);
            PyValue[] add = [id, new PyInt(0), new PyInt(80), new PyInt(100), new PyWString(""), at];
            PyValue[] update = [id, new PyInt(90), new PyInt(60), new PyInt(70), new PyWString("updated")];
            await Assert.ThrowsAsync<MachoWrappedException>(() => Call(owner, "AddPetitionRating", add));
            await petitions.CloseAsync(1, default);
            await Assert.ThrowsAsync<MachoWrappedException>(() => Call(other, "AddPetitionRating", add));
            await Assert.ThrowsAsync<MachoWrappedException>(() => Call(owner, "UpdatePetitionRating", update));
            Assert.Same(PyNone.Instance, await Call(owner, "AddPetitionRating", add));
            Assert.Equal(new PyInt(0), (await History())["responseTimeRating"]);
            await Assert.ThrowsAsync<MachoWrappedException>(() => Call(other, "UpdatePetitionRating", update));
            Assert.Same(PyNone.Instance, await Call(owner, "UpdatePetitionRating", update));
            Assert.Same(PyNone.Instance, await Call(owner, "AddPetitionRating", add));

            service = new Eve.Services.Core.PetitionerService(new Petitions(source, support, sessions, audit).InvokeAsync);
            var rating = await History();
            Assert.Equal(new PyInt(90), rating["responseTimeRating"]);
            Assert.Equal(new PyInt(60), rating["helpfulnessRating"]);
            Assert.Equal(new PyInt(70), rating["attitudeRating"]);
            Assert.Equal(new PyWString("updated"), rating["ratingComment"]);
            Assert.Equal(at, rating["ratingDateTime"]);

            async Task<Dictionary<string, PyValue>> History()
            {
                var list = Assert.IsType<PyList>(await Call(owner, "GetMyPetitionsEx"));
                var row = Assert.IsType<PyObject>(Assert.Single(list.Items));
                return Assert.IsType<PyDict>(row.Args).Entries.ToDictionary(entry => Assert.IsType<PyStr>(entry.Key).Value, entry => entry.Value);
            }
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {support} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Account_changes_survive_reopening_and_expired_bans_allow_login()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "operator_" + Guid.NewGuid().ToString("N");
        await PgAccountDirectory.MigrateAsync(source, schema);
        try
        {
            var directory = new PgAccountDirectory(source, new AccountOptions(), schema);
            var hash = new byte[LoginAttempt.PasswordHashLength];
            var attempt = new LoginAttempt("user", hash, "EN", "");
            var id = await directory.CreateAccountAsync("user", hash, default);
            await directory.ChangeRolesAsync(id, GameMasterRoles.Gml | GameMasterRoles.Qa, true, default);
            await directory.ChangeRolesAsync(id, GameMasterRoles.Qa, false, default);
            await directory.SetBanAsync(id, "review", null, default);
            directory = new PgAccountDirectory(source, new AccountOptions(), schema);
            Assert.Equal(new LoginRefused("ACCOUNTBANNED:review"), await directory.LoginAsync(attempt, default));
            await directory.SetBanAsync(id, null, null, default);
            Assert.Equal((ulong)GameMasterRoles.Gml, Assert.IsType<LoggedIn>(await directory.LoginAsync(attempt, default)).Role);
            await directory.SetBanAsync(id, "expired", DateTimeOffset.UnixEpoch, default);
            Assert.IsType<LoggedIn>(await directory.LoginAsync(attempt, default));
            await directory.ChangePasswordAsync("user", Enumerable.Repeat((byte)1, hash.Length).ToArray(), default);
            Assert.Equal(new LoginRefused(LoginRefused.BadCredentials), await directory.LoginAsync(attempt, default));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
