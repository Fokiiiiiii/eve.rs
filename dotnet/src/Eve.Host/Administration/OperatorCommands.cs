using System.Diagnostics;
using System.Globalization;
using Eve.Data;
using Eve.Host.Persistence;
using Eve.Identity;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Slash;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using static Eve.Services.GameMasterRoles;

namespace Eve.Host;

internal sealed partial class OperatorCommands(NpgsqlDataSource source, PgAccountDirectory accounts, string supportSchema,
    ConnectedSessions sessions, ServerLifecycle lifecycle, Petitions petitions, string? database = null, SovDevelopmentIndex? developmentIndex = null)
{
    private readonly StaffAuditStore _audit = new(source, accounts.Schema);
    private readonly string _identity = Sql.QuoteSchema(accounts.Schema);
    private readonly string _support = Sql.QuoteSchema(supportSchema);
    private readonly long _started = Stopwatch.GetTimestamp();
    internal ServerLifecycle Lifecycle => lifecycle;

    private static readonly Dictionary<string, long> Roles = new(StringComparer.Ordinal)
    {
        ["accounts"] = Admin | AccountManagement, ["account"] = Admin | AccountManagement,
        ["grant"] = Admin, ["revoke"] = Admin, // a role administrator could make itself an administrator
        ["ban"] = Admin | Banning, ["unban"] = Admin | Banning, ["bans"] = Admin | Banning,
        ["audit"] = Admin, ["boostsov"] = Qa | Gmh | Admin,
        ["incursions"] = Admin | Gmh, ["economy"] = Admin | Gmh, ["players"] = Admin | Gmh,
        ["stop"] = Admin, ["restart"] = Admin, ["cancelstop"] = Admin, ["maintenance"] = Admin,
        ["announce"] = Admin | Gmh, ["pilots"] = Staff, ["status"] = Staff,
        ["reports"] = Admin | Gmh, ["report"] = Admin | Gmh,
        ["petitions"] = Petitionee, ["petition"] = Petitionee, ["answer"] = Petitionee, ["closepetition"] = Petitionee,
    };

    // Never inherit development password bypass or automatic account creation from game login.
    internal OperatorWeb CreateWeb(IMemoryCache cache, bool secure) =>
        new(this, new PgAccountDirectory(source, new AccountOptions(), accounts.Schema), accounts.CheckSessionAsync, cache, secure);

    internal static bool CanRun(long roles, string name) =>
        (roles & Staff) != 0 && Roles.TryGetValue(name, out var mask) && (roles & mask) != 0;

    internal void Register(SlashService slash)
    {
        foreach (var (name, mask) in Roles)
            slash.AddOperatorCommand(name, mask, async (call, args) =>
            {
                try { return await ExecuteAsync(name, args, null, call, call.Cancellation); }
                catch (ArgumentException error) { return error.Message; }
                catch (FormatException) { return "Invalid role or value."; }
            });
    }

    internal Task<string> ExecuteAsync(string name, string args, byte[]? hash, ServiceCall? call, CancellationToken ct) =>
        ExecuteCoreAsync(name, args, hash, call, null, ct);

    internal async Task<string> ExecuteWebAsync(LoggedIn actor, string name, string args, CancellationToken ct)
    {
        if (!CanRun(unchecked((long)actor.Role), name)) throw new UnauthorizedAccessException();
        if (name is "accounts" or "account" or "bans" or "petitions" or "petition" or "reports" or "audit" or "status")
            return await _audit.RecordAsync<string>(actor.AccountId, null, $"web.{name}", args,
                async () => await ExecuteCoreAsync(name, args, null, null, actor.AccountId, ct), _ => "read", ct);
        return await ExecuteCoreAsync(name, args, null, null, actor.AccountId, ct);
    }

    private async Task<string> ExecuteCoreAsync(string name, string args, byte[]? hash, ServiceCall? call, long? webAccount, CancellationToken ct)
    {
        if (call is not null)
        {
            if (!Roles.TryGetValue(name, out var mask)) throw new ArgumentException("Unknown command.");
            Require(call.Session, mask);
        }
        if (!Roles.ContainsKey(name) && name is not ("createaccount" or "passwd" or "marketdiff" or "backupcheck"))
            throw new ArgumentException("Unknown command.");
        var words = args.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var actor = webAccount ?? (call is null ? 0 : call.Session.UserId ?? throw new InvalidOperationException("Missing account."));
        var character = call?.Session.CharacterId;
        switch (name)
        {
            case "accounts" or "account" or "bans":
                return await RowsAsync($"""
                    SELECT id, user_name, role, created_at, last_login_at,
                        banned AND (ban_until IS NULL OR ban_until > now()) AS active_ban, ban_reason, ban_until
                    FROM {_identity}.accounts
                    WHERE ($1::integer IS NULL OR id = $1)
                      AND (NOT $2 OR (banned AND (ban_until IS NULL OR ban_until > now())))
                      AND ($3 = '' OR id::text = $3 OR strpos(lower(user_name), lower($3)) > 0)
                    ORDER BY id
                    """, ct, name == "account" ? Id(args) : null, name == "bans", name == "accounts" ? args : "");
            case "backupcheck":
                return await BackupCheck.RunAsync(source, database ?? throw new InvalidOperationException(), accounts.Schema,
                    supportSchema, args, ct);
            case "marketdiff":
                return await MarketDiffAsync(args, ct);
            case "incursions":
                if (words.Length != 0) throw new ArgumentException("incursions takes no arguments.");
                return await IncursionsAsync(ct);
            case "economy":
                return await EconomyAsync(ReportDays(args), ct);
            case "players":
                return await PlayersAsync(ReportDays(args), ct);
            case "audit":
                return await AuditAsync(words, ct);
            case "reports":
                if (args is not ("" or "open" or "done")) throw new ArgumentException("reports [open|done]");
                return await RowsAsync($"SELECT * FROM {_support}.ingame_reports WHERE $1 = '' OR state = $1 ORDER BY report_id DESC", ct, args);
            case "status":
                return await StatusAsync(webAccount is not null, ct);
            case "pilots":
                return string.Join('\n', sessions.Snapshot().Select(s =>
                    $"account={s.UserId} character={s.CharacterId} system={SystemId(s)} docked={s.DockedLocationId} corporation={s.GetInt("corpid")}"));
            case "petitions" or "petition":
                return await petitions.ReadAsync(name == "petition" ? Id(args) : null, ct);
        }

        if (name == "boostsov" && words.Length == 0 && call is not null)
            args = SystemId(call.Session)?.ToString(CultureInfo.InvariantCulture) ?? "";

        var command = webAccount is not null ? $"web.{name}" : call is null ? $"cli.{name}" : "/" + name;
        return await _audit.RecordAsync<string>(actor, character, command,
            name == "answer" ? words.FirstOrDefault() ?? "" : args,
            ChangeAsync, result => result, ct);

        async ValueTask<string> ChangeAsync()
        {
            switch (name)
            {
                case "createaccount" or "passwd" when call is null && hash is not null:
                    var changed = name == "createaccount" ? await accounts.CreateAccountAsync(args, hash, ct)
                        : await accounts.ChangePasswordAsync(args, hash, ct);
                    return $"Account {changed} updated.";
                case "grant" or "revoke" when words.Length == 2:
                    var id = Id(words[0]);
                    if (words[1].Contains(',')) throw new ArgumentException("Use ROLE+ROLE.");
                    var mask = ParseGrants("account=" + words[1]).Single().Mask;
                    await accounts.ChangeRolesAsync(id, mask, name == "grant", ct);
                    Disconnect(id, "Account roles changed. Please reconnect.");
                    return $"Roles updated for account {id}.";
                case "ban" when words.Length >= 2:
                    var target = Id(words[0]);
                    var timed = words[1] == "until";
                    if (timed && words.Length < 4) throw new ArgumentException("ban ID [until UTC] REASON");
                    DateTimeOffset? until = timed ? Future(words[2]) : null;
                    var reason = string.Join(' ', words.Skip(timed ? 3 : 1));
                    await accounts.SetBanAsync(target, reason, until, ct);
                    Disconnect(target, $"{LoginRefused.Banned}:{reason}");
                    return $"Banned account {target}.";
                case "unban":
                    await accounts.SetBanAsync(Id(args), null, null, ct);
                    return "Ban lifted.";
                case "boostsov":
                    var system = Id(args);
                    if (developmentIndex is null || !await developmentIndex.BoostAsync(system, ct))
                        throw new ArgumentException("A claimed system with a sovereignty hub is required.");
                    foreach (var session in sessions.Snapshot().Where(s => SystemId(s) == system))
                        session.SendNotification("OnSolarSystemDevIndexChanged", "clientID", new PyInt(system));
                    return $"System {system}: military and industrial indices raised to {SovIndexRules.MaxPoints} points.";
                case "announce":
                    return Announce(words);
                case "maintenance" when args is "on" or "off":
                    return lifecycle.Maintenance(args == "on");
                case "stop" or "restart" when words.Length >= 2:
                    return await lifecycle.ScheduleAsync(new PlannedStop(Future(words[0]).ToUnixTimeMilliseconds(),
                        name == "restart", string.Join(' ', words.Skip(1))), ct);
                case "cancelstop" when words.Length == 0:
                    return await lifecycle.ScheduleAsync(null, ct);
                case "report" when words.Length == 2 && words[1] is "open" or "done":
                    await using (var connection = await source.OpenConnectionAsync(ct))
                    {
                        if (await Sql.ExecuteAsync(connection, null,
                            $"UPDATE {_support}.ingame_reports SET state = $2 WHERE report_id = $1", ct, LongId(words[0]), words[1]) == 0)
                            throw new ArgumentException("No such report.");
                    }
                    return $"Report {words[0]} is {words[1]}.";
                case "answer" when words.Length >= 2:
                    return await petitions.AnswerAsync(Id(words[0]), character, string.Join(' ', words.Skip(1)), false, ct);
                case "closepetition":
                    return await petitions.CloseAsync(Id(args), ct, character);
                default:
                    throw new ArgumentException("Unknown command or invalid arguments.");
            }
        }
    }

    private void Disconnect(int id, string reason)
    {
        foreach (var session in sessions.Snapshot().Where(s => s.UserId == id))
            session.RequestDisconnect(reason);
    }

    private static long? SystemId(ClientSession session) => session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid");

    private string Announce(string[] words)
    {
        var all = words.Length >= 2 && words[0] == "all";
        if (!all && (words.Length < 3 || words[0] is not ("system" or "corp")))
            throw new ArgumentException("announce all|system ID|corp ID MESSAGE");
        var id = all ? 0 : LongId(words[1]);
        var message = new PyStr(string.Join(' ', words.Skip(all ? 1 : 2)));
        var count = 0;
        foreach (var session in sessions.Snapshot())
        {
            if (!all && (words[0] == "system" ? SystemId(session) : session.GetInt("corpid")) != id) continue;
            session.SendNotification("OnServerMessage", "clientID", message);
            count++;
        }
        return $"Sent to {count} sessions.";
    }

    private Task<string> AuditAsync(string[] filters, CancellationToken ct)
    {
        var clauses = new List<string>();
        var values = new List<object>();
        foreach (var filter in filters)
        {
            var pair = filter.Split('=', 2);
            if (pair.Length != 2) throw new ArgumentException("Expected filter=value.");
            var parameter = "$" + (values.Count + 1);
            clauses.Add(pair[0] switch
            {
                "actor" => $"account_id = {parameter}::bigint",
                "character" => $"character_id = {parameter}::bigint",
                "command" => $"command = {parameter}",
                "target" => $"strpos(target, {parameter}) > 0",
                "since" => $"occurred_at >= {parameter}::timestamptz",
                "before" => $"id < {parameter}::bigint",
                _ => throw new ArgumentException("Unknown audit filter."),
            });
            values.Add(pair[1]);
        }
        var where = clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
        return RowsAsync($"SELECT * FROM {_identity}.staff_action_audit{where} ORDER BY id DESC LIMIT 100", ct, values.ToArray());
    }

    private async Task<string> StatusAsync(bool forWeb, CancellationToken ct)
    {
        var events = Sql.QuoteSchema(HostConfiguration.Env("EVE_EVENTS_SCHEMA", Eve.Events.EventBus.DefaultSchema));
        var scheduler = Sql.QuoteSchema(HostConfiguration.Env("EVE_SCHEDULER_SCHEMA", Eve.Scheduler.DurableScheduler.DefaultSchema));
        var backlog = await RowsAsync($"""
            SELECT (SELECT count(*) FROM {events}.outbox o WHERE EXISTS (
                SELECT 1 FROM {events}.subscribers s WHERE s.cursor_id < o.id AND
                  (s.exact_topics IS NULL OR o.topic = ANY(s.exact_topics) OR
                    EXISTS (SELECT 1 FROM unnest(s.topic_prefixes) p WHERE starts_with(o.topic, p))))) AS pending_events,
                count(*) FILTER (WHERE state = 'pending' AND run_at_ms <= extract(epoch FROM now()) * 1000) AS due_jobs,
                count(*) FILTER (WHERE state = 'running') AS running_jobs,
                count(*) FILTER (WHERE state = 'failed') AS failed_jobs
            FROM {scheduler}.jobs
            """, ct);
        var snapshot = sessions.Snapshot();
        var uptime = Stopwatch.GetElapsedTime(_started);
        if (forWeb)
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                players_online = OnlineCount(snapshot), sessions = snapshot.Count, uptime, operations = lifecycle.Status,
            }) + "\n" + backlog;
        return $"uptime={uptime:c} sessions={snapshot.Count} {lifecycle.Status} {backlog}";
    }

    private async Task<string> RowsAsync(string query, CancellationToken ct, params object?[] values)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = Sql.Command(connection, null, $"SELECT row_to_json(r)::text FROM ({query}) r", values);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetString(0));
        return rows.Count == 0 ? "No rows." : string.Join('\n', rows);
    }

    private static int Id(string text) => int.TryParse(text, out var id) && id > 0 ? id : throw new ArgumentException("Expected a positive ID.");
    private static long LongId(string text) => long.TryParse(text, out var id) && id > 0 ? id : throw new ArgumentException("Expected a positive ID.");
    private static DateTimeOffset Future(string text) =>
        DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when) && when > DateTimeOffset.UtcNow
            ? when : throw new ArgumentException("Expected a future UTC time: yyyy-MM-ddTHH:mm:ssZ.");
}
