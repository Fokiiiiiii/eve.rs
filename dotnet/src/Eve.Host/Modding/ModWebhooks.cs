using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eve.Data;
using Eve.Modding;
using Microsoft.AspNetCore.Http;

namespace Eve.Host.Modding;

internal sealed partial class ModContext
{
    private sealed record Endpoint(string? Url, string? Secret);
    private sealed class HookConfig
    {
        public Dictionary<string, Endpoint>? Webhooks { get; init; }
    }

    private readonly HashSet<string> _targets = new(StringComparer.Ordinal);

    private Endpoint ReadEndpoint(string name)
    {
        if (!CommandPattern().IsMatch(name) || name.Contains('\n'))
            throw new ArgumentException("Expected a webhook name of 2 to 32 lower-case letters, digits or underscores.");
        HookConfig config;
        try { config = Config.Get<HookConfig>(); }
        catch (ModLoadException) { throw new ModLoadException("Cannot read webhook settings in config.json."); }
        if (config.Webhooks?.GetValueOrDefault(name) is not { } endpoint || string.IsNullOrWhiteSpace(endpoint.Secret))
            throw new ModLoadException($"Missing webhook secret for {name} in config.json.");
        return endpoint;
    }

    void IModWebhooks.Target(string name)
    {
        var endpoint = ReadEndpoint(name);
        if (!Uri.TryCreate(endpoint.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.Host.Length == 0)
            throw new ModLoadException($"Invalid webhook URL for {name} in config.json.");
        Handle("webhook." + name, (job, token) => _host.Webhooks.SendAsync(url, endpoint.Secret!,
            job.Payload<ModWebhooks.Delivery>()!, job.NowMs / 1000, token));
        _targets.Add(name);
    }

    private ModWebhooks.Delivery Delivery(string name, object body)
    {
        if (!_targets.Contains(name))
            throw new InvalidOperationException("Register the webhook target first.");
        return ModWebhooks.Encode(body);
    }

    Task<long> IModWebhooks.EnqueueAsync(string name, object body, CancellationToken cancellationToken) =>
        ScheduleAsync("webhook." + name, TimeSpan.Zero, Delivery(name, body), null, cancellationToken);

    Task<long> IModWebhooks.EnqueueAsync(ModWork work, string name, object body, CancellationToken cancellationToken) =>
        ScheduleAsync(work, "webhook." + name, TimeSpan.Zero, Delivery(name, body), null, cancellationToken);

    void IModWebhooks.Receive(string name, Func<ModWebhook, ModWork, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var endpoint = ReadEndpoint(name);
        Registrations.Claim("webhook", name);
        Registrations.Add(() => _host.Webhooks.Map($"/mods/{Manifest.Id}/{name}", endpoint.Secret!, () => NowMs,
            (hook, token) => InTransactionAsync(async work =>
            {
                var now = NowMs;
                string Q(string sql) => Sql.In(_services.StorageSchema, sql);
                await Sql.ExecuteAsync(work.Connection, work.Transaction,
                    Q("DELETE FROM {schema}.webhook_receipts WHERE received_ms < $1"), token, now - 86_400_000);
                var claimed = await Sql.ScalarAsync(work.Connection, work.Transaction, Q("""
                    INSERT INTO {schema}.webhook_receipts (mod_id, endpoint, delivery_id, received_ms)
                    VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING RETURNING 1
                    """), token, Manifest.Id, name, hook.Id, now);
                if (claimed is null)
                    return;
                await handler(hook, work, token);
                token.ThrowIfCancellationRequested();
            }, token), Log));
    }
}

internal sealed class ModWebhooks
{
    private const int MaxBytes = 64 * 1024;
    private const string Timestamp = "X-Eve-Timestamp", Signature = "X-Eve-Signature", Id = "Idempotency-Key";
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    internal HttpClient Transport { get; set; } = Client;
    internal sealed record Delivery(Guid Id, byte[] Body);
    private readonly Dictionary<string, RequestDelegate> _routes = new(StringComparer.Ordinal);

    internal static Delivery Encode(object body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        if (bytes.Length > MaxBytes)
            throw new ArgumentException("Webhook JSON exceeds 64 KiB.", nameof(body));
        return new(Guid.NewGuid(), bytes);
    }

    private static byte[] Sign(string secret, string timestamp, string id, byte[] body)
    {
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        mac.AppendData(Encoding.ASCII.GetBytes($"{timestamp}.{id}."));
        mac.AppendData(body);
        return mac.GetHashAndReset();
    }

    internal static HttpRequestMessage Request(Uri url, string secret, Delivery delivery, long seconds)
    {
        var timestamp = seconds.ToString(CultureInfo.InvariantCulture);
        var id = delivery.Id.ToString("D");
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(delivery.Body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(Id, id);
        request.Headers.Add(Timestamp, timestamp);
        request.Headers.Add(Signature, Convert.ToHexStringLower(Sign(secret, timestamp, id, delivery.Body)));
        return request;
    }

    internal async Task SendAsync(Uri url, string secret, Delivery delivery, long seconds, CancellationToken token)
    {
        try
        {
            using var request = Request(url, secret, delivery, seconds);
            using var response = await Transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode)
                return;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception) { } // Transport exceptions may include the configured URL.
        throw new InvalidOperationException("Webhook delivery failed.");
    }

    internal void Map(string path, string secret, Func<long> clock, Func<ModWebhook, CancellationToken, Task> receive, IModLog log) =>
        _routes.Add(path, async context =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                context.Response.StatusCode = await AcceptAsync(context.Request, secret, clock, receive, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { context.Response.StatusCode = 408; }
            catch (Exception)
            {
                log.Warning("incoming webhook failed");
                context.Response.StatusCode = 500;
            }
        });

    internal Task DispatchAsync(HttpContext context)
    {
        if (_routes.TryGetValue(context.Request.Path.Value ?? "", out var route))
            return route(context);
        context.Response.StatusCode = 404;
        return Task.CompletedTask;
    }

    private static async Task<int> AcceptAsync(HttpRequest request, string secret, Func<long> clock,
        Func<ModWebhook, CancellationToken, Task> receive, CancellationToken token)
    {
        if (!HttpMethods.IsPost(request.Method))
            return 405;
        if (request.ContentLength > MaxBytes)
            return 413;
        var timestamp = request.Headers[Timestamp].ToString();
        var id = request.Headers[Id].ToString();
        var signature = request.Headers[Signature].ToString();
        var now = clock() / 1000;
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds < now - 300 || seconds > now + 300 || !Guid.TryParseExact(id, "D", out var delivery)
            || signature.Length != 64 || !signature.All(Uri.IsHexDigit))
            return 401;
        var buffer = new byte[MaxBytes + 1];
        var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: token);
        if (count > MaxBytes)
            return 413;
        var body = buffer[..count];
        if (!CryptographicOperations.FixedTimeEquals(Sign(secret, timestamp, id, body), Convert.FromHexString(signature)))
            return 401;
        JsonElement json;
        try { json = JsonSerializer.Deserialize<JsonElement>(body); }
        catch (JsonException) { return 400; }
        await receive(new(delivery, seconds, json), token);
        return 204;
    }
}
