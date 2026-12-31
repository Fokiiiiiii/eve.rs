using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;

namespace Eve.Host.PublicGateway;

/// <summary>What a request type answers: the status (the reference's codes, 200 for success), its message and the response type name.</summary>
internal sealed record GatewayAnswer(uint StatusCode, string StatusMessage, string ResponseTypeName, byte[] Payload, Func<Task>? AfterWritten = null);

/// <summary>Answers one request type; the request is the decoded envelope (its character is the active identity).</summary>
internal delegate Task<GatewayAnswer> GatewayHandler(GatewayRequest request, CancellationToken cancellationToken);

/// <summary>What the listener serves: the answers by request type, the notices of the open Notices.Consume streams, and who a request is for.</summary>
internal sealed record PublicGatewayRoutes(IReadOnlyDictionary<string, GatewayHandler> Handlers, NoticeHub Notices, GatewayAuthority Authority)
{
    public Modding.ModWebhooks? Webhooks { get; init; }
    public CharacterTitleRewardService? CharacterTitleRewards { get; init; }
    public bool AcademyShipsEnabled { get; init; }
    public DefinitionGateway Definitions { get; init; } = DefinitionGateway.Unavailable;
}

/// <summary>
/// The V24.01 public protobuf gateway. Its HTTP/2 listener uses TLS when a certificate is configured and h2c for the client's local address
/// override. Requests are answered by their type; Notices/Consume stays open for notices routed to the authenticated account and active
/// character. Request characters are checked against the verified bearer-token identity and persisted account ownership.
/// </summary>
internal sealed class PublicGatewayServer : IAsyncDisposable
{
    private const string GrpcContentType = "application/grpc+proto";
    private const int StatusUnimplemented = 12;
    private const int StatusUnauthenticated = 16;

    private readonly WebApplication _app;
    private readonly WebApplication? _cdn;

    private PublicGatewayServer(WebApplication app, WebApplication? cdn, int port, int? cdnPort)
    {
        _app = app;
        _cdn = cdn;
        Port = port;
        CdnPort = cdnPort;
    }

    /// <summary>The port the listener is bound to (the one asked for, or the one the system chose for 0).</summary>
    public int Port { get; }

    /// <summary>The bound asset port, if the HTTPS gateway or a separate listener is serving it.</summary>
    public int? CdnPort { get; }

    public static async Task<PublicGatewayServer> StartAsync(
        IPAddress address,
        int port,
        PublicGatewayRoutes routes,
        CancellationToken cancellationToken = default,
        X509Certificate2? certificate = null,
        int? cdnPort = null)
    {
        WebApplication? cdn = null;
        try
        {
            var sharedPort = certificate is not null && port != 0
                && (port == cdnPort || port == GatewayCdnAsset.ClientPort);
            if (certificate is not null && cdnPort is { } assetPort && (assetPort != port || port == 0))
                cdn = await TryStartCdnAsync(address, assetPort, certificate, routes, cancellationToken);

            var boundCdnPort = cdn is null ? (int?)null : BoundPort(cdn);
            var cdnOnClientPort = boundCdnPort == GatewayCdnAsset.ClientPort;
            var app = await ListenAsync(address, port, certificate, certificate is null ? HttpProtocols.Http2 : HttpProtocols.Http1AndHttp2,
                context => Route(context, routes, cdnOnClientPort), cancellationToken);
            return new PublicGatewayServer(app, cdn, BoundPort(app), boundCdnPort ?? (sharedPort ? port : null));
        }
        catch
        {
            if (cdn is not null)
                await cdn.DisposeAsync();
            throw;
        }
    }

    private static async Task<WebApplication?> TryStartCdnAsync(
        IPAddress address, int port, X509Certificate2 certificate, PublicGatewayRoutes routes, CancellationToken cancellationToken)
    {
        try
        {
            var app = await ListenAsync(address, port, certificate, HttpProtocols.Http1, context => ServeCdn(context, routes), cancellationToken);
            Console.Error.WriteLine($"eve-host: public gateway CDN listening on {address}:{BoundPort(app)} (HTTPS)");
            return app;
        }
        catch (Exception error) when (error is IOException or SocketException)
        {
            Console.Error.WriteLine($"eve-host: could not bind public gateway CDN on {address}:{port}: {error.Message}");
            return null;
        }
    }

    private static async Task<WebApplication> ListenAsync(
        IPAddress address, int port, X509Certificate2? certificate, HttpProtocols protocols, RequestDelegate route,
        CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.WebHost.ConfigureKestrel(options =>
        {
            // The client's request and notice streams stay open and are silent most of the time. The default minimum rate of a request body
            // resets such a stream after five seconds, and the notices sent until the client opens it again are lost.
            options.Limits.MinRequestBodyDataRate = null;
            options.Listen(address, port, listen =>
            {
                listen.Protocols = protocols;
                if (certificate is not null)
                    listen.UseHttps(certificate);
            });
        });
        var app = builder.Build();
        app.Run(route);
        try
        {
            await app.StartAsync(cancellationToken);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static int BoundPort(WebApplication app)
    {
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Uri(url).Port;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(_app);
        }
        finally
        {
            if (_cdn is not null)
                await StopAsync(_cdn);
        }
    }

    private static async Task StopAsync(WebApplication app)
    {
        try
        {
            await app.StopAsync();
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static Task Route(HttpContext context, PublicGatewayRoutes routes, bool cdnOnClientPort)
    {
        if (routes.Webhooks is { } hooks && context.Request.Path.StartsWithSegments("/mods"))
            return hooks.DispatchAsync(context);
        if (AssetResponse(context, routes) is { } response)
            return response;

        return context.Request.Path.Value switch
        {
            "/eve_public.gateway.Requests/Ping" or "/eve_public.gateway.Notices/Ping" or "/eve_public.gateway.Events/Ping" => Guard(context, () => AnswerEmpty(context, false)),
            "/eve_public.gateway.Requests/Send" => Guard(context, () => Send(context, routes, cdnOnClientPort)),
            "/eve_public.gateway.Notices/Consume" => Guard(context, () => Consume(context, routes)),
            "/eve_public.gateway.Events/Publish" => Guard(context, () => PublishEvents(context, routes)),
            _ => Unimplemented(context),
        };
    }

    private static Task ServeCdn(HttpContext context, PublicGatewayRoutes routes)
    {
        if (AssetResponse(context, routes) is { } response)
            return response;
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    private static Task? AssetResponse(HttpContext context, PublicGatewayRoutes routes)
    {
        if (AcademyFlags(context, routes.AcademyShipsEnabled) is { } flags)
            return flags;
        if (!HttpMethods.IsGet(context.Request.Method))
            return null;
        var path = context.Request.Path.Value;
        var asset = path == MapTagsGateway.Asset.Path ? MapTagsGateway.Asset : routes.Definitions.AssetAt(path);
        return asset is null ? null : ServeAsset(context, asset.Content);
    }

    // academyships/client/feature_flag.py:9-10 and express/server.js:268-292,329-361.
    internal static Task? AcademyFlags(HttpContext context, bool enabled)
    {
        var request = context.Request;
        if (!enabled ||
            request.Host.Host.ToLowerInvariant() is not ("localhost" or "127.0.0.1" or "[::1]"))
            return null;

        var path = new PathString("/" + request.Path.Value?.TrimStart('/'));
        var stream = path.StartsWithSegments("/meval") || path.StartsWithSegments("/eval") ||
            path.StartsWithSegments("/mping") || path.StartsWithSegments("/ping") || path.StartsWithSegments("/all");
        var evaluationPath = stream || path.StartsWithSegments("/msdk/evalx/contexts") ||
            path.StartsWithSegments("/msdk/evalx/context") || path.StartsWithSegments("/sdk/latest-all") ||
            path.StartsWithSegments("/flags");
        var eventPath = path.StartsWithSegments("/events/bulk") || path.StartsWithSegments("/diagnostic") ||
            path.StartsWithSegments("/mobile") || path.StartsWithSegments("/bulk");
        if (HttpMethods.IsOptions(request.Method) && (evaluationPath || eventPath) ||
            HttpMethods.IsPost(request.Method) && eventPath)
        {
            context.Response.StatusCode = HttpMethods.IsOptions(request.Method)
                ? StatusCodes.Status204NoContent : StatusCodes.Status202Accepted;
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        }
        if (!evaluationPath || request.Method is not ("GET" or "REPORT"))
            return null;

        var evaluation = new
        {
            value = true, variation = 0, version = 1, flagVersion = 1, trackEvents = false,
            trackReason = false, debugEventsUntilDate = (long?)null, reason = new { kind = "OFF" },
        };
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            academy_ships_enabled = evaluation,
            academy_ships_tutorial_enabled = evaluation,
        });
        context.Response.Headers.CacheControl = "no-store";
        if (stream || request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            return StreamFlagsAsync(context, json);
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(json, context.RequestAborted);
    }

    private static async Task StreamFlagsAsync(HttpContext context, string json)
    {
        context.Response.ContentType = "text/event-stream";
        var token = context.RequestAborted;
        try
        {
            await context.Response.WriteAsync($"event: put\ndata: {json}\n\n", token);
            using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await heartbeat.WaitForNextTickAsync(token))
                await context.Response.WriteAsync(":\n\n", token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task ServeAsset(HttpContext context, ReadOnlyMemory<byte> asset)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = asset.Length;
        context.Response.Headers.CacheControl = "public, max-age=300";
        await context.Response.Body.WriteAsync(asset, context.RequestAborted);
    }

    /// <summary>A failure outside the handlers resets the stream (the client sees INTERNAL); the cause goes to the host's log first.</summary>
    private static async Task Guard(HttpContext context, Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (IOException error) when (error.Message == "The request stream was aborted.")
        {
            return;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Only a transport failure's message is safe to write: others may quote request data.
            var detail = error is IOException ? $": {error.Message}" : "";
            Console.Error.WriteLine($"eve-host: public gateway {context.Request.Path} failed ({error.GetType().Name}{detail})");
            throw;
        }
    }

    private static async Task Send(HttpContext context, PublicGatewayRoutes routes, bool cdnOnClientPort)
    {
        await StartGrpc(context);
        var identity = routes.Authority.IdentityOf(context.Request.Headers["authorization"], context.Connection.RemoteIpAddress);
        var cdnHost = cdnOnClientPort || (context.Request.IsHttps && context.Connection.LocalPort == GatewayCdnAsset.ClientPort)
            ? context.Request.Host.Host
            : null;
        var pending = new List<byte>();
        var reader = context.Request.BodyReader;
        while (true)
        {
            var read = await reader.ReadAsync(context.RequestAborted);
            foreach (var segment in read.Buffer)
                pending.AddRange(segment.ToArray());
            reader.AdvanceTo(read.Buffer.End);
            foreach (var frame in GatewayEnvelope.TakeFrames(pending))
            {
                var (response, afterWritten) = await Answer(frame, routes, identity, cdnHost, context.Connection.Id, context.RequestAborted);
                await WriteAnswerAsync(context.Response.BodyWriter, response, afterWritten, context.RequestAborted);
            }
            if (read.IsCompleted)
                break;
        }
        await FinishGrpc(context, 0);
    }

    internal static async Task WriteAnswerAsync(System.IO.Pipelines.PipeWriter writer, byte[] response,
        Func<Task>? afterWritten, CancellationToken cancellationToken)
    {
        try { await writer.WriteAsync(GatewayEnvelope.Frame(response), cancellationToken); }
        finally
        {
            if (afterWritten is not null)
            {
                try { await afterWritten(); }
                catch (Exception error) { Console.Error.WriteLine($"eve-host: public gateway response follow-up failed: {error.GetType().Name}"); }
            }
        }
    }

    /// <summary>Acknowledges each request frame with an empty response frame, as the reference does (Events/Publish and the Ping calls).</summary>
    private static async Task AnswerEmpty(HttpContext context, bool perFrame)
    {
        await StartGrpc(context);
        var reader = context.Request.BodyReader;
        var pending = new List<byte>();
        while (true)
        {
            var read = await reader.ReadAsync(context.RequestAborted);
            foreach (var segment in read.Buffer)
                pending.AddRange(segment.ToArray());
            reader.AdvanceTo(read.Buffer.End);
            if (perFrame)
            {
                foreach (var _ in GatewayEnvelope.TakeFrames(pending))
                    await context.Response.BodyWriter.WriteAsync(GatewayEnvelope.Frame(ReadOnlySpan<byte>.Empty), context.RequestAborted);
            }
            if (read.IsCompleted)
                break;
        }
        if (!perFrame)
            await context.Response.BodyWriter.WriteAsync(GatewayEnvelope.Frame(ReadOnlySpan<byte>.Empty), context.RequestAborted);
        await FinishGrpc(context, 0);
    }


    private static async Task PublishEvents(HttpContext context, PublicGatewayRoutes routes)
    {
        if (routes.Authority.IdentityOf(context.Request.Headers["authorization"], context.Connection.RemoteIpAddress) is null)
        {
            await RefuseGrpc(context, StatusUnauthenticated);
            return;
        }
        await AnswerEmpty(context, true);
    }

    private static async Task RefuseGrpc(HttpContext context, int status)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = GrpcContentType;
        context.Response.Headers["grpc-status"] = status.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.Response.CompleteAsync();
    }

    /// <summary>A trailers-only gRPC answer with the status UNIMPLEMENTED.</summary>
    private static Task Unimplemented(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = GrpcContentType;
        context.Response.Headers["grpc-status"] = StatusUnimplemented.ToString();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Notices/Consume: the stream stays open until the client goes. The request frames are read beside it (each names the active character,
    /// which counts only when the token's account owns it); the notices routed to the stream are written as they come.
    /// </summary>
    private static async Task Consume(HttpContext context, PublicGatewayRoutes routes)
    {
        var identity = routes.Authority.IdentityOf(context.Request.Headers["authorization"], context.Connection.RemoteIpAddress);
        if (identity is not { } verified)
        {
            await RefuseGrpc(context, StatusUnauthenticated);
            return;
        }

        await StartGrpc(context);
        // The client waits for these headers before consuming notices, so flush the open stream immediately.
        await context.Response.BodyWriter.FlushAsync(context.RequestAborted);
        var subscriber = routes.Notices.Subscribe(verified.AccountId, context.Connection.Id);
        var identifying = IdentifyAsync(context, subscriber, routes.Authority, verified);
        try
        {
            await foreach (var frame in subscriber.Frames.Reader.ReadAllAsync(context.RequestAborted))
            {
                var flushed = await context.Response.BodyWriter.WriteAsync(frame, context.RequestAborted);
                if (!flushed.IsCanceled && !flushed.IsCompleted)
                    routes.Notices.Acknowledge(subscriber, frame);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        finally
        {
            routes.Notices.Unsubscribe(subscriber);
        }
        await identifying.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    internal static async Task IdentifyAsync(HttpContext context, NoticeSubscriber subscriber, GatewayAuthority authority, GatewayTokenIdentity identity)
    {
        var reader = context.Request.BodyReader;
        var pending = new List<byte>();
        while (true)
        {
            System.IO.Pipelines.ReadResult read;
            try
            {
                read = await reader.ReadAsync(context.RequestAborted);
            }
            // The client ends this stream by aborting it, which is not a fault of the host: left to escape, the faulted task
            // was reported once for every stream the client dropped.
            catch (Exception error) when (error is IOException || (error is OperationCanceledException && context.RequestAborted.IsCancellationRequested))
            {
                return;
            }
            foreach (var segment in read.Buffer)
                pending.AddRange(segment.ToArray());
            reader.AdvanceTo(read.Buffer.End);
            foreach (var frame in GatewayEnvelope.TakeFrames(pending))
            {
                var request = GatewayEnvelope.DecodeRequest(frame);
                subscriber.Character = request.CharacterId is { } character
                    && await authority.OwnsAsync(identity, character, context.RequestAborted)
                    ? character
                    : null;
            }
            if (read.IsCompleted)
                break;
        }
    }

    private static async Task<(byte[] Response, Func<Task>? AfterWritten)> Answer(byte[] frame, PublicGatewayRoutes routes, GatewayTokenIdentity? identity, string? cdnHost, string connection, CancellationToken cancellationToken)
    {
        GatewayRequest request;
        try
        {
            request = GatewayEnvelope.DecodeRequest(frame, cdnHost);
        }
        catch (FormatException error)
        {
            Console.Error.WriteLine($"eve-host: public gateway request frame ({frame.Length} bytes) undecodable ({error.GetType().Name})");
            throw;
        }
        GatewayAnswer answer;
        var refusal = await routes.Authority.RefusalAsync(identity, request.CharacterId, cancellationToken);
        if (refusal is null && request.CharacterId is { } character)
            routes.Notices.IdentifyConnection(connection, identity!.Value.AccountId, character);
        if (refusal is not null)
        {
            answer = refusal;
        }
        else if (!routes.Handlers.TryGetValue(request.TypeName, out var handler))
        {
            HostLogging.Plain.WriteLine($"eve-host: public gateway unregistered request {request.TypeName}");
            Sentry.SentrySdk.CaptureMessage($"public gateway unregistered request {request.TypeName}", Sentry.SentryLevel.Warning);
            answer = new GatewayAnswer(404, $"no public gateway answer for {request.TypeName}", "", []);
        }
        else
        {
            try
            {
                answer = await handler(request with { AuthenticatedAccountId = identity!.Value.AccountId }, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Exception messages may contain request data or credentials.
                Console.Error.WriteLine($"eve-host: public gateway handler {request.TypeName} failed: {error.GetType().FullName}\n{error.StackTrace}");
                answer = new GatewayAnswer(500, "internal error", "", []);
            }
        }
        return (GatewayEnvelope.EncodeResponse(request.CorrelationUuid, answer.StatusCode, answer.StatusMessage, answer.ResponseTypeName, answer.Payload, DateTimeOffset.UtcNow), answer.AfterWritten);
    }

    private static async Task StartGrpc(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = GrpcContentType;
        context.Response.Headers["grpc-encoding"] = "identity";
        context.Response.Headers["grpc-accept-encoding"] = "identity";
        await context.Response.StartAsync(context.RequestAborted);
    }

    private static async Task FinishGrpc(HttpContext context, int status)
    {
        context.Response.AppendTrailer("grpc-status", status.ToString());
        await context.Response.CompleteAsync();
    }
}
