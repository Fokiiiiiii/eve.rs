using System.Net;
using System.Security.Cryptography;
using Eve.Identity;
using Eve.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Eve.Host;

internal sealed class OperatorWeb(OperatorCommands commands, IAccountDirectory accounts,
    Func<int, long, CancellationToken, Task<string?>> checkSession, IMemoryCache cache, bool secure)
{
    private const string Cookie = "eve-ops";
    private sealed record Session(string Token, LoggedIn? Actor);
    private readonly Lock _loginLock = new();

    internal static async Task<WebApplication> StartAsync(IPEndPoint endpoint, OperatorCommands operators, CancellationToken ct)
    {
        var remote = !IPAddress.IsLoopback(endpoint.Address);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(endpoint));
        builder.Services.AddMemoryCache();
        var app = builder.Build();
        try
        {
            var web = operators.CreateWeb(app.Services.GetRequiredService<IMemoryCache>(), remote);
            app.Run(web.HandleAsync);
            await app.StartAsync(ct);
            Console.Error.WriteLine($"eve-host: operator console listening on {endpoint}" +
                (remote ? ". A TLS proxy is required. Restrict direct access to the proxy." : ""));
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    internal async Task HandleAsync(HttpContext context)
    {
        var response = context.Response;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        response.Headers.XFrameOptions = "DENY";
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        try
        {
            await DispatchAsync(context);
        }
        catch (UnauthorizedAccessException) { await Error(context, 403, "Permission denied."); }
        catch (FormatException) { await Error(context, 400, "Invalid role or value."); }
        catch (ArgumentException error) { await Error(context, 400, error.Message); }
        catch (InvalidDataException) { await Error(context, 400, "Invalid form."); }
        catch (BadHttpRequestException) { await Error(context, 400, "Invalid request."); }
        catch (PostgresException error) when (error.SqlState.StartsWith("22", StringComparison.Ordinal))
        {
            await Error(context, 400, "Invalid value or filter.");
        }
        catch (NpgsqlException) { await Error(context, 503, "Database unavailable."); }
    }

    private async Task DispatchAsync(HttpContext context)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        var path = request.Path.Value;
        var key = request.Cookies[Cookie] ?? "";
        var session = cache.Get<Session>(key);
        IFormCollection? form = null;
        if (session is not null && HttpMethods.IsPost(request.Method))
        {
            if (!request.HasFormContentType) throw new UnauthorizedAccessException();
            form = await request.ReadFormAsync(ct);
            if (form["csrf"].ToString() != session.Token) throw new UnauthorizedAccessException();
            session = cache.Get<Session>(key);
        }
        if (session?.Actor is { } user &&
            await checkSession(checked((int)user.AccountId), unchecked((long)user.Role), ct) is not null)
        {
            cache.Remove(key);
            session = null;
        }

        if (HttpMethods.IsGet(request.Method) && path == "/login")
        {
            if (session?.Actor is not null) Redirect(context, "/");
            else await context.Response.WriteAsync(OperatorPages.Login(session?.Token ?? Issue(context, null)), ct);
            return;
        }
        if (session is null || (session.Actor is null && path != "/login"))
        {
            await Error(context, 401, "Staff sign-in required.");
            return;
        }
        if (form is not null)
        {
            if (path == "/login" && session.Actor is null)
            {
                var actor = await SignInAsync(form["name"].ToString(), form["password"].ToString(), context);
                if (actor is null)
                {
                    await Error(context, 401, "Sign-in failed.");
                    return;
                }
                cache.Remove(key);
                Issue(context, actor);
                Redirect(context, "/");
                return;
            }
            if (path == "/logout")
            {
                cache.Remove(key);
                context.Response.Cookies.Delete(Cookie, CookieSettings());
                Redirect(context, "/login");
                return;
            }
            if (session.Actor is null || !OperatorPages.Actions.TryGetValue(path ?? "", out var action))
            {
                await Error(context, 404, "Unknown action.");
                return;
            }
            if (!OperatorCommands.CanRun(unchecked((long)session.Actor.Role), action.Command))
                throw new UnauthorizedAccessException();
            var result = await commands.ExecuteWebAsync(session.Actor, action.Command, action.Arguments(form), ct);
            await context.Response.WriteAsync(OperatorPages.Result(session.Actor, session.Token, result), ct);
            return;
        }
        if (!HttpMethods.IsGet(request.Method) || OperatorPages.Actions.ContainsKey(path ?? ""))
        {
            await Error(context, 405, "Method not allowed.");
            return;
        }
        if (session.Actor is null || !OperatorPages.Pages.TryGetValue(path ?? "", out var page))
        {
            await Error(context, 404, "Unknown page.");
            return;
        }
        if (!OperatorCommands.CanRun(unchecked((long)session.Actor.Role), page.Command ?? "announce"))
            throw new UnauthorizedAccessException();
        var query = request.Query["q"].ToString().Trim();
        var command = page.Command == "petitions" && query.Length > 0 ? "petition" : page.Command;
        var rows = command is null ? "" : await commands.ExecuteWebAsync(session.Actor, command,
            page.Search is null ? "" : query, ct);
        await context.Response.WriteAsync(OperatorPages.Render(session.Actor, session.Token, page, query, rows), ct);
    }

    private async Task<LoggedIn?> SignInAsync(string name, string password, HttpContext context)
    {
        if (!AccountNames.IsAcceptable(name) || password.Length == 0) return null;
        // Serialize checks per account so parallel requests cannot overlap the failure delay.
        SemaphoreSlim gate;
        lock (_loginLock)
        {
            gate = cache.GetOrCreate(("login", name), entry =>
            {
                entry.SlidingExpiration = TimeSpan.FromMinutes(5);
                return new SemaphoreSlim(1, 1);
            })!;
        }
        var ct = context.RequestAborted;
        await gate.WaitAsync(ct);
        try
        {
            var attempt = new LoginAttempt(name, OperatorConsole.PasswordHash(name, password), "EN",
                context.Connection.RemoteIpAddress?.ToString() ?? "");
            if (await accounts.LoginAsync(attempt, ct) is LoggedIn actor && (unchecked((long)actor.Role) & GameMasterRoles.Staff) != 0)
                return actor;
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
            return null;
        }
        finally { gate.Release(); }
    }

    private CookieOptions CookieSettings() => new()
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = secure, Path = "/",
    };

    private string Issue(HttpContext context, LoggedIn? actor)
    {
        var key = RandomNumberGenerator.GetHexString(64);
        var token = RandomNumberGenerator.GetHexString(64);
        var lifetime = TimeSpan.FromMinutes(actor is null ? 5 : 30);
        cache.Set(key, new Session(token, actor), lifetime);
        var options = CookieSettings();
        options.MaxAge = lifetime;
        context.Response.Cookies.Append(Cookie, key, options);
        return token;
    }

    private static void Redirect(HttpContext context, string path)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = path;
    }

    private static Task Error(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsync(OperatorPages.Error(message), context.RequestAborted);
    }
}
