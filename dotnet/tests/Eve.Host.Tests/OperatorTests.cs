using Eve.Data;
using Eve.Host.Persistence;
using Eve.Identity;
using Eve.Scheduler;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Slash;
using Npgsql;

namespace Eve.Host.Tests;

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
            Assert.Equal(2, sink.Packets.Count);
            now = 3_600_000;
            Assert.Equal(1, await scheduler.RunDueAsync());
            Assert.Equal(4, sink.Packets.Count);
            await lifecycle.ScheduleAsync(null, default);
            Assert.Equal(6, sink.Packets.Count);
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
            await petitions.AnswerAsync(1, 50, "private", true, default);
            await Run("answer", "1 reply");
            Assert.Single(Assert.IsType<PyList>(await Call("GetUnreadMessages")).Items);
            Assert.Single(Assert.IsType<PyList>(await Call("GetPetitionMessages", new PyInt(1))).Items);
            await Call("MarkAsRead", new PyInt(2));
            Assert.Empty(Assert.IsType<PyList>(await Call("GetUnreadMessages")).Items);
            player.CharacterId = 43;
            Assert.Empty(Assert.IsType<PyList>(await Call("GetPetitionMessages", new PyInt(1))).Items);
            await Run("closepetition", "1");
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
