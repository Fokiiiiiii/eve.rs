using System.Text;
using Eve.Marshal;
using Eve.Services;
using Eve.Host.Xmpp;
using Xunit;

namespace Eve.Host.Tests;

public sealed class XmppPrivateConversationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Private_invite_failures_clear_the_pending_invite(bool recipientOnline)
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token"));
        if (recipientOnline)
            sessions.Add(Character(77, "second-token"));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
            (characterId, _) => ValueTask.FromResult<IReadOnlyList<long>>(characterId == 77 ? [42] : []));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        if (recipientOnline)
            _ = Connect(hub, 77, "second-token", secondOutput);

        first.OnStanza(Parse("<presence to='private_42_77@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        first.OnStanza(Parse("<message to='private_42_77@conference.chat.example'><x xmlns='http://jabber.org/protocol/muc#user'><invite to='77@chat.example'/></x></message>"));

        Assert.Contains(firstOutput, item => item.Contains("not-allowed", StringComparison.Ordinal));
        Assert.DoesNotContain(secondOutput, item => item.Contains("<invite", StringComparison.Ordinal));
        var declined = Parse(Assert.Single(firstOutput, item => item.Contains("<decline", StringComparison.Ordinal)));
        Assert.Equal("private_42_77@conference.chat.example", declined.Attribute("from"));
        var decline = Assert.IsType<XmppElement>(declined.Child("x")?.Child("decline"));
        Assert.Equal("77@chat.example", decline.Attribute("from"));
        Assert.Equal("blocked", decline.Child("reason")?.Text);
    }

    [Fact]
    public void Uninvited_characters_cannot_join_a_private_room_and_repeated_invites_are_rate_limited()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token"));
        sessions.Add(Character(77, "second-token"));
        sessions.Add(Character(78, "third-token"));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var thirdOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var second = Connect(hub, 77, "second-token", secondOutput);
        var third = Connect(hub, 78, "third-token", thirdOutput);
        const string room = "private_42_77";

        first.OnStanza(Parse($"<presence to='{room}@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        first.OnStanza(Parse($"<message to='{room}@conference.chat.example'><x xmlns='http://jabber.org/protocol/muc#user'><invite to='77@chat.example'><reason>Private chat</reason></invite></x></message>"));
        Assert.Contains(secondOutput, item => item.Contains($"from='{room}@conference.chat.example'", StringComparison.Ordinal)
            && item.Contains("<invite from='42@chat.example'>", StringComparison.Ordinal));
        var inviteCount = secondOutput.Count(item => item.Contains("<invite from='42@chat.example'>", StringComparison.Ordinal));
        first.OnStanza(Parse($"<message to='{room}@conference.chat.example'><x xmlns='http://jabber.org/protocol/muc#user'><invite to='77@chat.example'/></x></message>"));
        Assert.Equal(inviteCount, secondOutput.Count(item => item.Contains("<invite from='42@chat.example'>", StringComparison.Ordinal)));

        second.OnStanza(Parse($"<presence to='{room}@conference.chat.example/Beta'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        first.OnStanza(Parse($"<message type='groupchat' to='{room}@conference.chat.example'><body>meet at the station</body></message>"));
        Assert.Contains(secondOutput, item => item.Contains("<body>meet at the station</body>", StringComparison.Ordinal));

        third.OnStanza(Parse($"<presence to='{room}@conference.chat.example/Gamma'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        Assert.Contains(thirdOutput, item => item.Contains("code='407'", StringComparison.Ordinal));
    }

    [Fact]
    public void A_private_invitation_can_be_declined_once_by_its_recipient()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token"));
        sessions.Add(Character(77, "second-token"));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var output = new List<string>();
        var second = Connect(hub, 77, "second-token", output);
        const string room = "private_42_77@conference.chat.example";
        var decline = Parse($"<message to='{room}'><x xmlns='http://jabber.org/protocol/muc#user'><decline to='42@chat.example'><reason>rejected_and_blocked</reason></decline></x></message>");

        first.OnStanza(Parse($"<presence to='{room}/42'/>"));
        second.OnStanza(decline);
        Assert.DoesNotContain(firstOutput, item => item.Contains("<decline", StringComparison.Ordinal));
        first.OnStanza(Parse($"<message to='{room}'><x xmlns='http://jabber.org/protocol/muc#user'><invite to='77@chat.example'/></x></message>"));
        first.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>declined message</body></message>"));
        second.OnStanza(decline);
        second.OnStanza(decline);
        second.OnStanza(Parse($"<presence to='{room}/77'/>"));
        Assert.DoesNotContain(output, item => item.Contains("<body>declined message</body>", StringComparison.Ordinal));

        var message = Parse(Assert.Single(firstOutput, item => item.Contains("<decline", StringComparison.Ordinal)));
        Assert.Equal(room, message.Attribute("from"));
        var forwarded = Assert.IsType<XmppElement>(message.Child("x")?.Child("decline"));
        Assert.Equal("77@chat.example", forwarded.Attribute("from"));
        Assert.Equal("rejected_and_blocked", forwarded.Child("reason")?.Text);
    }

    [Fact]
    public void Private_room_allows_an_invited_third_character_without_revealing_prior_history()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token"));
        sessions.Add(Character(77, "second-token"));
        sessions.Add(Character(88, "third-token"));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var first = Connect(hub, 42, "first-token", []);
        var second = Connect(hub, 77, "second-token", []);
        var output = new List<string>();
        var third = Connect(hub, 88, "third-token", output);
        const string room = "private_42_77@conference.chat.example";

        first.OnStanza(Parse($"<presence to='{room}/42'/>"));
        second.OnStanza(Parse($"<presence to='{room}/77'/>"));
        third.OnStanza(Parse($"<presence id='early' to='{room}/88'/>"));
        Assert.Contains(output, item => item.Contains("id='early'", StringComparison.Ordinal)
            && item.Contains("type='error'", StringComparison.Ordinal));
        second.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>before invitation</body></message>"));
        first.OnStanza(Parse($"<message to='{room}'><x xmlns='http://jabber.org/protocol/muc#user'><invite to='88@chat.example'/></x></message>"));
        Assert.Contains(output, item => item.Contains("<invite from='42@chat.example'", StringComparison.Ordinal));
        first.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>after invitation</body></message>"));
        Assert.DoesNotContain(output, item => item.Contains("<body>", StringComparison.Ordinal));
        third.OnStanza(Parse($"<presence to='{room}/88'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        third.OnStanza(Parse($"<presence to='{room}/88'><x xmlns='http://jabber.org/protocol/muc'><history seconds='60'/></x></presence>"));
        Assert.DoesNotContain(output, item => item.Contains("<body>before invitation</body>", StringComparison.Ordinal));
        Assert.Single(output, item => item.Contains("<body>after invitation</body>", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData('a')]
    [InlineData('\u3042')]
    public void Full_input_field_is_delivered_in_any_script(char letter)
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token"));
        sessions.Add(Character(77, "second-token"));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var first = Connect(hub, 42, "first-token", []);
        var output = new List<string>();
        var second = Connect(hub, 77, "second-token", output);
        const string room = "private_42_77@conference.chat.example";
        first.OnStanza(Parse($"<presence to='{room}/42'/>"));
        second.OnStanza(Parse($"<presence to='{room}/77'/>"));
        var body = new string(letter, 1024);
        first.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>{body}</body></message>"));
        Assert.Single(output, item => item.Contains($"<body>{body}</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void Corporation_change_refreshes_private_presence_without_closing_the_conversation()
    {
        var sessions = new ConnectedSessions();
        var session = Character(42, "first-token");
        session.Set("corpid", new PyLong(100));
        session.Set("characterName", new PyStr("42"));
        sessions.Add(session);
        sessions.Add(Character(77, "second-token"));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var second = Connect(hub, 77, "second-token", secondOutput);
        const string room = "private_42_77@conference.chat.example";

        first.OnStanza(Parse("<presence/>"));
        first.OnStanza(Parse($"<presence to='{room}/42'/>"));
        second.OnStanza(Parse($"<presence to='{room}/77'/>"));
        firstOutput.Clear();
        secondOutput.Clear();
        session.Change(("corpid", new PyLong(101)));

        foreach (var output in new[] { firstOutput, secondOutput })
        {
            var presence = Parse(Assert.Single(output, stanza => stanza.Contains($"from='{room}/42'", StringComparison.Ordinal)));
            Assert.Null(presence.Attribute("type"));
            Assert.Equal("101", presence.Child("eve_user_data")?.Attribute("corpid"));
        }
        Assert.Contains(firstOutput, stanza => stanza.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal)
            && stanza.Contains("type='unavailable'", StringComparison.Ordinal));
        second.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>Still here</body></message>"));
        Assert.Contains(firstOutput, stanza => stanza.Contains("<body>Still here</body>", StringComparison.Ordinal));
    }

    private static ClientSession Character(long characterId, string token)
    {
        var session = new ClientSession { CharacterId = characterId };
        session.Set("chatAuthenticationToken", new PyStr(token));
        return session;
    }

    private static XmppClientSession Connect(XmppChatHub hub, long characterId, string token, List<string> output)
    {
        var client = new XmppClientSession(hub, output.Add, _ => { });
        client.OnStanza(Auth(characterId, token));
        client.OnStanza(Bind($"client-{characterId}"));
        return client;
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
        iq.Attributes["id"] = "bind";
        iq.Attributes["type"] = "set";
        var bind = new XmppElement("bind");
        var resourceElement = new XmppElement("resource");
        resourceElement.AppendText(resource);
        bind.Children.Add(resourceElement);
        iq.Children.Add(bind);
        return iq;
    }

    private static XmppElement Parse(string stanza)
    {
        var parser = new XmppStreamParser();
        parser.Feed(Encoding.UTF8.GetBytes("<stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'>"));
        return Assert.IsType<XmppStanza>(parser.Feed(Encoding.UTF8.GetBytes(stanza)).Single()).Element;
    }
}
