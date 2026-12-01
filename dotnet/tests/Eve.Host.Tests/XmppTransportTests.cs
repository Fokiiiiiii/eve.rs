using System.Net;
using System.Net.Sockets;
using System.Text;
using Eve.Host;
using Eve.Host.Xmpp;
using Eve.Services;
using Eve.Marshal;

namespace Eve.Host.Tests;

public sealed class XmppTransportTests
{
    [Fact]
    public async Task Chat_accept_recovers_and_serves_the_next_stream()
    {
        var hub = new XmppChatHub(new ConnectedSessions(), new XmppChatSettings("chat.example", "127.0.0.1"));
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var attempts = 0;
        await using var listener = new XmppListener(tcp, hub, null, ct => ++attempts == 1
            ? ValueTask.FromException<TcpClient>(new SocketException((int)SocketError.ConnectionReset))
            : tcp.AcceptTcpClientAsync(ct));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, listener.Port, timeout.Token);
        var stream = client.GetStream();
        await stream.WriteAsync("<stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'>"u8.ToArray(), timeout.Token);
        using var reader = new StreamReader(stream);
        var response = new StringBuilder();
        var buffer = new char[512];
        while (!response.ToString().Contains("<stream:features>", StringComparison.Ordinal))
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), timeout.Token);
            Assert.NotEqual(0, count);
            response.Append(buffer, 0, count);
        }
    }

    [Fact]
    public void Parser_handles_partial_and_coalesced_stream_stanzas()
    {
        var parser = new XmppStreamParser();
        var first = parser.Feed(Encoding.UTF8.GetBytes("<stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'><message><body>hel"));
        var second = parser.Feed(Encoding.UTF8.GetBytes("lo</body></message><presence/>"));

        Assert.Collection(first, item => Assert.IsType<XmppStreamOpened>(item));
        Assert.Collection(second,
            item => Assert.Equal("hello", Assert.IsType<XmppStanza>(item).Element.Child("body")?.Text),
            item => Assert.Equal("presence", Assert.IsType<XmppStanza>(item).Element.Name));
    }


    [Fact]
    public void Parser_restarts_the_stream_after_sasl_without_closing_the_socket()
    {
        var parser = new XmppStreamParser();
        parser.Feed(Encoding.UTF8.GetBytes("<stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'><auth/>"));

        parser.Restart();
        var events = parser.Feed(Encoding.UTF8.GetBytes("<stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'><iq/>"));

        Assert.Collection(events,
            item => Assert.IsType<XmppStreamOpened>(item),
            item => Assert.Equal("iq", Assert.IsType<XmppStanza>(item).Element.Name));
    }

    [Theory]
    [InlineData("<!DOCTYPE x [<!ENTITY e 'expanded'>]><x>&e;</x>")]
    [InlineData("<x><y></x>")]
    [InlineData("<x><y/></z>")]
    [InlineData("<x a='one' a='two'/>")]
    public void Parser_rejects_restricted_or_malformed_xml(string stanza)
    {
        var parser = new XmppStreamParser();
        parser.Feed(Encoding.UTF8.GetBytes("<stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'>"));

        Assert.Throws<XmppStreamException>(() => parser.Feed(Encoding.UTF8.GetBytes(stanza)));
    }

    [Fact]
    public void Parser_rejects_a_stanza_over_the_character_limit()
    {
        var parser = new XmppStreamParser();
        parser.Feed(Encoding.UTF8.GetBytes("<stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'>"));
        var stanza = "<message><body>" + new string('x', XmppStreamParser.MaxStanzaChars) + "</body></message>";

        Assert.Throws<XmppStreamException>(() => parser.Feed(Encoding.UTF8.GetBytes(stanza)));
    }

    [Fact]
    public void Parser_rejects_an_oversized_incomplete_tag_buffer()
    {
        var parser = new XmppStreamParser();
        parser.Feed(Encoding.UTF8.GetBytes("<stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'>"));
        var partialTag = "<message" + new string(' ', XmppStreamParser.MaxBufferedChars + 1);

        Assert.Throws<XmppStreamException>(() => parser.Feed(Encoding.UTF8.GetBytes(partialTag)));
    }

    [Fact]
    public void Session_authenticates_token_binds_resource_and_releases_link()
    {
        const long characterId = 42;
        const string token = "session-token";
        var sessions = new ConnectedSessions();
        var character = new ClientSession { CharacterId = characterId };
        character.Set("chatAuthenticationToken", new PyStr(token));
        sessions.Add(character);

        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var sent = new List<string>();
        string? closeCondition = "pending";
        var closeCount = 0;
        var client = new XmppClientSession(hub, sent.Add, condition => closeCondition = condition);
        client.OnStreamOpened();
        client.OnStanza(Auth(characterId, "wrong-token"));
        Assert.Contains(sent, item => item.Contains("<failure", StringComparison.Ordinal));
        Assert.Null(closeCondition);

        sent.Clear();
        closeCondition = "pending";
        client = new XmppClientSession(hub, sent.Add, condition => closeCondition = condition);
        client.OnStreamOpened();
        client.OnStanza(Auth(characterId, token));
        Assert.Contains(sent, item => item.Contains("<success", StringComparison.Ordinal));

        client.OnStanza(Bind("room-client"));
        Assert.Contains(sent, item => item.Contains("42@chat.example/room-client", StringComparison.Ordinal));

        client.OnClosed();
        Assert.NotNull(hub.Bind(characterId, "reconnected", sent.Add, () => closeCount++));
        Assert.Equal(0, closeCount);
    }

    private static XmppElement Auth(long characterId, string token)
    {
        var auth = new XmppElement("auth");
        auth.Attributes["mechanism"] = "PLAIN";
        auth.AppendText(Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0{characterId}\0{token}")));
        return auth;
    }

    private static XmppElement Bind(string resource)
    {
        var iq = new XmppElement("iq");
        iq.Attributes["id"] = "bind-1";
        iq.Attributes["type"] = "set";
        var bind = new XmppElement("bind");
        var resourceElement = new XmppElement("resource");
        resourceElement.AppendText(resource);
        bind.Children.Add(resourceElement);
        iq.Children.Add(bind);
        return iq;
    }
}
