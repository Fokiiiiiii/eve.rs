using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Eve.Host.Modding;
using Eve.Host.Xmpp;
using Eve.Marshal;
using Eve.Modding;
using Eve.Services;
using Eve.Services.Space.Sites;
using Microsoft.AspNetCore.Http;

namespace Eve.Host.Tests;

public sealed class ModExtensionTests
{
    [Fact]
    public async Task Only_the_filtered_line_reaches_the_room_and_system_replies_can_be_private()
    {
        var sessions = new ConnectedSessions();
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "localhost"));
        const string room = "local_30000142";
        XmppLink Join(long id, List<string> output)
        {
            var session = new ClientSession { CharacterId = id };
            session.Set("solarsystemid2", new PyInt(30_000_142));
            sessions.Add(session);
            var link = hub.Bind(id, "test", output.Add, () => { })!;
            Assert.True(hub.TryJoinRoom(link, room, $"{id}", "", out _));
            return link;
        }

        var first = new List<string>();
        var second = new List<string>();
        var a = Join(42, first);
        var b = Join(43, second);
        var chat = new ModChat { Hub = hub };
        hub.Moderate = chat.ProcessAsync;
        var log = new ModLog("test", _ => { });
        var original = new TaskCompletionSource<ModChatLine>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.Observe(log, (line, _) => { original.TrySetResult(line); return Task.CompletedTask; });
        chat.Add(log, (line, _) => Task.FromResult<string?>(line.CharacterId == 42 ? "new & safe" : null));
        await hub.SendRoomMessageAsync(a, room, "original", "one", default);
        var seen = await original.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(room, seen.Channel);
        Assert.Equal("original", seen.Text);
        Assert.True(seen.TimeMs > 0);
        Assert.Contains(second, x => x.Contains("new &amp; safe", StringComparison.Ordinal));
        Assert.DoesNotContain(second, x => x.Contains("original", StringComparison.Ordinal));
        Assert.Equal(XmppChatHub.RoomMessageResult.Forbidden, (await hub.SendRoomMessageAsync(b, room, "hidden", "two", default)).Result);
        Assert.DoesNotContain(first, x => x.Contains("hidden", StringComparison.Ordinal));
        Assert.Equal(2, hub.SendSystem(room, null, "News", "all"));
        Assert.Equal(1, hub.SendSystem(room, 42, "News", "private"));
        Assert.DoesNotContain(second, x => x.Contains("private", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(XElement.Parse(first.Last()).Element("body")!.Value);
        Assert.Equal("speak", body.RootElement.GetProperty("cmd").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("charid").GetInt32());
        Assert.Equal("[News] private", body.RootElement.GetProperty("messageText").GetString());
    }

    [Fact]
    public async Task Failed_and_blocking_handlers_fail_open()
    {
        var chat = new ModChat();
        var messages = new List<string>();
        var log = new ModLog("test", messages.Add);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.Add(log, (_, _) => throw new InvalidOperationException());
        chat.Add(log, (_, _) => Task.FromResult<string?>("\u0000"));
        chat.Add(log, (_, _) => { release.Task.GetAwaiter().GetResult(); return Task.FromResult<string?>(null); });
        try
        {
            Assert.Equal("original", await chat.ProcessAsync(new("room", 42, "original", 123), default).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(3, messages.Count);
        }
        finally { release.SetResult(); }
    }

    internal static async Task<int> PostAsync(ModWebhooks hooks, HttpRequestMessage request, byte[]? body = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = request.RequestUri!.AbsolutePath;
        foreach (var header in request.Headers)
            context.Request.Headers[header.Key] = header.Value.Single();
        context.Request.Body = new MemoryStream(body ?? await request.Content!.ReadAsByteArrayAsync());
        await hooks.DispatchAsync(context);
        return context.Response.StatusCode;
    }

    [Fact]
    public async Task The_receiver_checks_the_body_id_time_and_size_before_dispatch()
    {
        var hooks = new ModWebhooks();
        var url = new Uri("https://example.invalid/mods/test/updates");
        var message = ModWebhooks.Encode(new { count = 12 });
        var secret = Guid.NewGuid().ToString();
        var calls = new List<ModWebhook>();
        hooks.Map(url.AbsolutePath, secret, () => 1_000_000, (hook, _) =>
        {
            calls.Add(hook);
            return Task.CompletedTask;
        }, new ModLog("test", _ => { }));
        using var request = ModWebhooks.Request(url, secret, message, 1000);
        using var stale = ModWebhooks.Request(url, secret, message, 699);
        using var retry = ModWebhooks.Request(url, secret, message, 1010);
        Assert.Equal(request.Headers.GetValues("Idempotency-Key"), retry.Headers.GetValues("Idempotency-Key"));
        Assert.Equal(401, await PostAsync(hooks, stale));
        Assert.Equal(401, await PostAsync(hooks, request, "{}"u8.ToArray()));
        Assert.Equal(413, await PostAsync(hooks, request, new byte[65537]));
        Assert.Throws<ArgumentException>(() => ModWebhooks.Encode(new string('x', 65536)));
        Assert.Equal(204, await PostAsync(hooks, request));
        request.Headers.Remove("Idempotency-Key");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(401, await PostAsync(hooks, request));
        var received = Assert.Single(calls);
        Assert.Equal(message.Id, received.Id);
        Assert.Equal(12, received.Body.GetProperty("count").GetInt32());
    }

    internal sealed class Receiver(HttpStatusCode status) : HttpMessageHandler
    {
        internal TaskCompletionSource<string> Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.TrySetResult(request.Headers.GetValues("Idempotency-Key").Single());
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    [Fact]
    public async Task Redirects_are_failures_and_the_error_has_no_endpoint_details()
    {
        var receiver = new Receiver(HttpStatusCode.Redirect);
        using var client = new HttpClient(receiver);
        var hooks = new ModWebhooks { Transport = client };
        var delivery = ModWebhooks.Encode(new { value = true });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            hooks.SendAsync(new Uri("https://example.invalid/private"), Guid.NewGuid().ToString(), delivery, 123, default));
        Assert.Equal("Webhook delivery failed.", error.Message);
        Assert.Equal(delivery.Id.ToString(), await receiver.Seen.Task);
    }

    [Fact]
    public void A_published_site_keeps_its_label_and_scanner_identity_when_read_back()
    {
        var data = JsonSerializer.Serialize(new { position = new[] { 1, 2, 3 }, slot = 500, template = "event", targetID = "ABC-123", name = "Event" });
        var instance = new Eve.Content.ContentInstance(10, "anomaly", "site.event", 30_000_142, "active", data, 100, 200, null, null);
        var site = Assert.IsType<SiteRecord>(SiteRecord.Of(instance));
        Assert.True(site.IsAnomaly);
        Assert.Equal("Event", site.Name);
        Assert.Equal("ABC-123", site.Code);
        Assert.Equal(200, site.ExpiresMs);
        Assert.Null(SiteRecord.Of(instance with { Definition = "other.event" }));
    }

    [Fact]
    public void Rules_compose_for_the_killer_and_system_only()
    {
        var rules = new ModRules();
        var log = new ModLog("test", _ => { });
        Assert.Equal(1m, rules.Bounty(42, 7));
        rules.Add(ModRule.Bounty, (_, _) => 2, log);
        rules.Add(ModRule.Bounty, (who, where) => who == 42 && where == 7 ? 1.5m : 1, log);
        rules.Add(ModRule.Bounty, (_, _) => throw new InvalidOperationException(), log);
        Assert.Equal(3m, rules.Bounty(42, 7));
        Assert.Equal(2m, rules.Bounty(43, 7));
        Assert.Equal(1m, rules.Loot(42, 7));
    }
}
