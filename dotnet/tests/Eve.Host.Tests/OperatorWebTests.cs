using System.Net;
using System.Text.RegularExpressions;
using Eve.Data;
using Eve.Host.Persistence;
using Eve.Identity;
using Eve.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class OperatorWebTests
{
    [Fact]
    public async Task Console_is_opt_in_and_requires_a_staff_session_permission_and_form_token()
    {
        Assert.Null(HostConfiguration.OperatorListen("", "0.0.0.0"));
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 8181), HostConfiguration.OperatorListen("8181", ""));
        Assert.Throws<ArgumentException>(() => HostConfiguration.OperatorListen("0", ""));
        await using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var accounts = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        await accounts.LoginAsync(new LoginAttempt("player", OperatorConsole.PasswordHash("player", "test"), "EN", ""), default);
        await accounts.WithOptions(new AccountOptions { AutoCreate = true, NewAccountRole = GameMasterRoles.Gmh })
            .LoginAsync(new LoginAttempt("staff", OperatorConsole.PasswordHash("staff", "test"), "EN", ""), default);
        string? refusal = null;
        var browser = new Browser(new OperatorWeb(Commands(source, "identity"), accounts.WithOptions(new AccountOptions()),
            (_, _, _) => Task.FromResult(refusal), cache, false));

        Assert.Equal(401, await browser.Get("/audit"));
        Assert.Equal(401, await browser.Post("/ban", ("id", "2"), ("text", "reason")));
        Assert.Equal(200, await browser.Get("/login"));
        Assert.Contains("httponly", browser.CookieHeader.ToLowerInvariant());
        Assert.Contains("samesite=strict", browser.CookieHeader.ToLowerInvariant());
        Assert.Equal(403, await browser.Post("/login", ("name", "staff"), ("password", "test")));
        Assert.Equal(401, await browser.Login("player"));
        var anonymous = browser.Cookie;
        Assert.Equal(303, await browser.Login("staff"));
        Assert.NotEqual(anonymous, browser.Cookie);
        Assert.Equal(403, await browser.Get("/audit"));
        var thread = OperatorPages.Render(new LoggedIn(1, GameMasterRoles.Gmh | GameMasterRoles.Petitionee, "GB"),
            "token", OperatorPages.Pages["/petitions"], "\" autofocus><script>",
            """{"id":2,"subject":"<script>","messages":[{"body":"<img src=x>"}]}""");
        Assert.DoesNotContain("<script>", thread);
        Assert.Contains("&quot; autofocus&gt;&lt;script&gt;", thread);
        Assert.Contains("&lt;img src=x&gt;", thread);
        Assert.Equal(200, await browser.Get("/operations"));
        Assert.Contains("Announce", browser.Body);
        Assert.DoesNotContain("action=\"/stop\"", browser.Body);
        var token = browser.Token;
        Assert.Equal(403, await browser.Post("/stop", ("csrf", token)));
        Assert.Equal(403, await browser.Post("/announce", ("text", "test")));
        Assert.Equal(403, await browser.Post("/announce", ("csrf", "incorrect")));
        Assert.Equal(405, await browser.Get("/announce"));
        Assert.Equal(404, await browser.Post("/backupcheck", ("csrf", token)));
        refusal = LoginRefused.Banned;
        Assert.Equal(401, await browser.Get("/operations"));
        refusal = null;
        Assert.Equal(401, await browser.Get("/operations"));
        Assert.Equal(303, await browser.Login("staff"));
        Assert.Equal(200, await browser.Get("/operations"));
        var logoutToken = browser.Token;
        Assert.Equal(403, await browser.Post("/logout"));
        Assert.Equal(303, await browser.Post("/logout", ("csrf", logoutToken)));
        Assert.Equal(401, await browser.Get("/operations"));
    }

    [PgFact]
    public async Task Web_ban_uses_operator_audit_and_escapes_stored_text_and_revokes_changed_sessions()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "web_" + Guid.NewGuid().ToString("N");
        try
        {
            await PgAccountDirectory.MigrateAsync(source, schema);
            var directory = new PgAccountDirectory(source, new AccountOptions(), schema);
            var actor = await directory.CreateAccountAsync("staff", OperatorConsole.PasswordHash("staff", "test"), default);
            await directory.ChangeRolesAsync(actor, GameMasterRoles.Admin, true, default);
            var target = await directory.CreateAccountAsync("target", new byte[20], default);
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var commands = Commands(source, schema);
            var browser = new Browser(commands.CreateWeb(cache, true));
            Assert.Equal(401, await browser.Login("staff", "incorrect"));
            Assert.Equal(303, await browser.Login("staff"));
            Assert.Contains("secure", browser.CookieHeader.ToLowerInvariant());
            Assert.Equal(200, await browser.Get("/accounts?q=target"));
            Assert.Contains("<dd>target</dd>", browser.Body);
            Assert.DoesNotContain("<dd>staff</dd>", browser.Body);
            Assert.Equal(200, await browser.Post("/ban", ("csrf", browser.Token), ("id", target.ToString()), ("text", "<script>")));
            Assert.Equal("ACCOUNTBANNED:<script>", await directory.CheckSessionAsync(target, 0, default));
            var audit = await commands.ExecuteAsync("audit", $"actor={actor} command=web.ban", null, null, default);
            Assert.Contains($"Banned account {target}.", audit);
            Assert.Equal(200, await browser.Get("/bans"));
            Assert.DoesNotContain("<script>", browser.Body);
            Assert.Contains("&lt;script&gt;", browser.Body);
            await directory.ChangeRolesAsync(actor, GameMasterRoles.Admin, false, default);
            Assert.Equal(401, await browser.Get("/bans"));
            await directory.ChangeRolesAsync(actor, GameMasterRoles.Admin, true, default);
            Assert.Equal(401, await browser.Get("/bans"));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static OperatorCommands Commands(NpgsqlDataSource source, string schema)
    {
        var sessions = new ConnectedSessions();
        var accounts = new PgAccountDirectory(source, new AccountOptions { AutoCreate = true, SkipPasswordCheck = true }, schema);
        var petitions = new Petitions(source, "support", sessions, new StaffAuditStore(source, schema));
        return new OperatorCommands(source, accounts, "support", sessions, new ServerLifecycle(null!, sessions), petitions);
    }

    private sealed class Browser(OperatorWeb web)
    {
        internal string CookieHeader { get; private set; } = "";
        internal string Cookie => CookieHeader.Split(';')[0];
        internal string Body { get; private set; } = "";
        internal string Token => Regex.Match(Body, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;

        internal async Task<int> Login(string name, string password = "test")
        {
            Assert.Equal(200, await Get("/login"));
            Assert.NotEmpty(Token);
            return await Post("/login", ("csrf", Token), ("name", name), ("password", password));
        }

        internal Task<int> Get(string path) => Send(path, null);
        internal Task<int> Post(string path, params (string Key, string Value)[] fields) => Send(path, fields);

        private async Task<int> Send(string path, (string Key, string Value)[]? fields)
        {
            var context = new DefaultHttpContext();
            var parts = path.Split('?', 2);
            context.Request.Path = parts[0];
            if (parts.Length > 1) context.Request.QueryString = new QueryString("?" + parts[1]);
            context.Request.Headers.Cookie = Cookie;
            context.Request.Method = fields is null ? "GET" : "POST";
            if (fields is not null)
            {
                using var form = new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Key, f.Value)));
                var bytes = await form.ReadAsByteArrayAsync();
                context.Request.ContentType = "application/x-www-form-urlencoded";
                context.Request.ContentLength = bytes.Length;
                context.Request.Body = new MemoryStream(bytes);
            }
            using var output = new MemoryStream();
            context.Response.Body = output;
            await web.HandleAsync(context);
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
            Assert.Equal("DENY", context.Response.Headers.XFrameOptions.ToString());
            Assert.Contains("default-src 'none'", context.Response.Headers.ContentSecurityPolicy.ToString());
            if (context.Response.Headers.SetCookie.Count > 0) CookieHeader = context.Response.Headers.SetCookie.ToString();
            Body = System.Text.Encoding.UTF8.GetString(output.ToArray());
            return context.Response.StatusCode;
        }
    }
}
