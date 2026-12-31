using System.Text;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterInfo;
using Eve.Host.Xmpp;
using Xunit;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class XmppOrganizationRoomTests
{
    [Theory]
    [InlineData("fleet_300")]
    [InlineData("corp_100")]
    [InlineData("alliance_200")]
    [InlineData("local_30000001")]
    [InlineData("system_263238_263262")]
    [InlineData("private_42_77")]
    public void Room_presence_and_messages_use_authenticated_character_ids(string room)
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token", 100, 200, 300));
        sessions.Add(Character(77, "second-token", 100, 200, 300));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var second = Connect(hub, 77, "second-token", secondOutput);
        var address = $"{room}@conference.chat.example";

        first.OnStanza(Parse($"<presence to='{address}/Eve QA qa2'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        second.OnStanza(Parse($"<presence to='{address}/42'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        Assert.Contains(firstOutput, stanza => stanza.Contains($"from='{address}/42'", StringComparison.Ordinal)
            && stanza.Contains("status code='110'", StringComparison.Ordinal));
        Assert.Contains(secondOutput, stanza => stanza.Contains($"from='{address}/42'", StringComparison.Ordinal)
            && stanza.Contains("jid='42@chat.example/", StringComparison.Ordinal));
        Assert.Contains(firstOutput, stanza => stanza.Contains($"from='{address}/77'", StringComparison.Ordinal));

        first.OnStanza(Parse($"<message to='{address}' type='groupchat'><body>Hello</body></message>"));
        Assert.Contains(secondOutput, stanza => stanza.Contains($"from='{address}/42'", StringComparison.Ordinal)
            && stanza.Contains("<body>Hello</body>", StringComparison.Ordinal));

        first.OnStanza(Parse($"<presence to='{address}/Eve QA qa2' type='unavailable'/>"));
        Assert.Contains(secondOutput, stanza => stanza.Contains($"from='{address}/42'", StringComparison.Ordinal)
            && stanza.Contains("type='unavailable'", StringComparison.Ordinal));
    }

    [Fact]
    public void A_new_corporation_acknowledges_joins_and_exchanges_messages_after_live_affiliation_changes()
    {
        const int corporation = 98_000_071;
        var sessions = new ConnectedSessions();
        var founderSession = Character(42, "first-token", 100, 0, 0);
        var memberSession = Character(77, "second-token", 101, 0, 0);
        sessions.Add(founderSession);
        sessions.Add(memberSession);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var founderOutput = new List<string>();
        var memberOutput = new List<string>();
        var founder = Connect(hub, 42, "first-token", founderOutput);
        var member = Connect(hub, 77, "second-token", memberOutput);
        var room = $"corp_{corporation}@conference.chat.example";

        founder.OnStanza(Parse("<presence id='id1' to='corp_100@conference.chat.example/42'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        var initial = Parse(Assert.Single(founderOutput, stanza => stanza.Contains("id='id1'", StringComparison.Ordinal)));
        Assert.Equal("110", initial.Child("x")?.Child("status")?.Attribute("code"));

        founderSession.Change(("corpid", new PyInt(corporation)));
        member.OnStanza(Parse($"<message id='id2' to='{room}' type='groupchat' xml:lang='en'><body>denied</body></message>"));
        var refusal = Parse(Assert.Single(memberOutput, stanza => stanza.Contains("id='id2'", StringComparison.Ordinal)));
        Assert.Equal("error", refusal.Attribute("type"));
        Assert.Equal("403", refusal.Child("error")?.Attribute("code"));
        Assert.DoesNotContain(founderOutput, stanza => stanza.Contains("<body>denied</body>", StringComparison.Ordinal));

        memberSession.Change(("corpid", new PyInt(corporation)));
        Assert.Contains(founderOutput, stanza => stanza.Contains($"from='{room}/77'", StringComparison.Ordinal)
            && stanza.Contains("role='participant'", StringComparison.Ordinal));
        member.OnStanza(Parse("<presence to='corp_101@conference.chat.example/77' type='unavailable'/>"));
        founder.OnStanza(Parse("<message id='id3' to='corp@conference.chat.example' type='groupchat' xml:lang='en'><body>outbound</body></message>"));
        Assert.Contains(founderOutput, stanza => stanza.Contains("id='id3'", StringComparison.Ordinal)
            && stanza.Contains("<body>outbound</body>", StringComparison.Ordinal));
        Assert.Contains(memberOutput, stanza => stanza.Contains("<body>outbound</body>", StringComparison.Ordinal));

        founder.OnStanza(Parse($"<presence id='id4' to='{room}/42'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        member.OnStanza(Parse($"<presence id='id5' to='CORPID_{corporation}@CONFERENCE.CHAT.EXAMPLE/77'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        var founderJoin = Parse(Assert.Single(founderOutput, stanza => stanza.Contains("id='id4'", StringComparison.Ordinal)));
        var memberJoin = Parse(Assert.Single(memberOutput, stanza => stanza.Contains("id='id5'", StringComparison.Ordinal)));
        Assert.Equal($"{room}/42", founderJoin.Attribute("from"));
        Assert.Equal($"{room}/77", memberJoin.Attribute("from"));
        Assert.Equal("110", founderJoin.Child("x")?.Child("status")?.Attribute("code"));
        Assert.Equal("member", memberJoin.Child("x")?.Child("item")?.Attribute("affiliation"));
        Assert.Equal("110", memberJoin.Child("x")?.Child("status")?.Attribute("code"));

        member.OnStanza(Parse($"<message id='id6' to='{room}' type='groupchat' xml:lang='en'><body>reply</body></message>"));
        Assert.Contains(founderOutput, stanza => stanza.Contains("<body>reply</body>", StringComparison.Ordinal));
        Assert.Contains(memberOutput, stanza => stanza.Contains("id='id6'", StringComparison.Ordinal)
            && stanza.Contains("<body>reply</body>", StringComparison.Ordinal));

        memberSession.Change(("corpid", new PyInt(101)));
        Assert.Contains(founderOutput, stanza => stanza.Contains($"from='{room}/77'", StringComparison.Ordinal)
            && stanza.Contains("type='unavailable'", StringComparison.Ordinal));
        member.OnStanza(Parse($"<message id='id7' to='{room}' type='groupchat' xml:lang='en'><body>former member</body></message>"));
        Assert.DoesNotContain(founderOutput, stanza => stanza.Contains("<body>former member</body>", StringComparison.Ordinal));
        Assert.Contains(memberOutput, stanza => stanza.Contains("id='id7'", StringComparison.Ordinal)
            && stanza.Contains("code='403'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("corp@conference.chat.example")]
    [InlineData("corp_98000071@conference.chat.example")]
    [InlineData("CORPID_98000071@CONFERENCE.CHAT.EXAMPLE")]
    [InlineData("CORP_98000071@conference.chat.example")]
    public void First_corporation_message_reaches_a_signed_in_member_before_either_explicitly_joins(string target)
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token", 98_000_071, 0, 0));
        sessions.Add(Character(77, "second-token", 98_000_071, 0, 0));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var second = Connect(hub, 77, "second-token", secondOutput);
        const string room = "corp_98000071@conference.chat.example";
        second.OnStanza(Parse("<iq type='set' id='id1'><session xmlns='urn:ietf:params:xml:ns:xmpp-session'/></iq>"));
        var beforeAvailability = secondOutput.Count;
        second.OnStanza(Parse("<presence><show/></presence>"));
        Assert.Collection(secondOutput.Skip(beforeAvailability).Select(Parse),
            ready => Assert.Equal("77@chat.example/client-77", ready.Attribute("from")),
            self =>
            {
                Assert.Equal($"{room}/77", self.Attribute("from"));
                Assert.Equal("110", self.Child("x")?.Child("status")?.Attribute("code"));
            },
            local => Assert.Equal("local_30000001@conference.chat.example/77", local.Attribute("from")));

        first.OnStanza(Parse($"<message id='id2' to='{target}' type='groupchat' xml:lang='en'><body>first message</body></message>"));

        var echo = Parse(Assert.Single(firstOutput, stanza => stanza.Contains("id='id2'", StringComparison.Ordinal)));
        Assert.Equal("groupchat", echo.Attribute("type"));
        Assert.Equal($"{room}/42", echo.Attribute("from"));
        Assert.Equal("first message", echo.Child("body")?.Text);
        Assert.Contains(secondOutput, stanza => stanza.Contains($"from='{room}/42'", StringComparison.Ordinal)
            && stanza.Contains("<body>first message</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void Corporation_members_can_join_and_speak_on_a_new_stream_before_the_old_stream_closes()
    {
        const long corporation = 98_000_071;
        const string domain = "chat.example";
        const string resource = "eveclient";
        const long firstId = 42, secondId = 77;
        var room = $"corp_{corporation}@conference.{domain}";
        var sessions = new ConnectedSessions();
        sessions.Add(Character(firstId, "first-token", corporation, 0, 0));
        sessions.Add(Character(secondId, "second-token", corporation, 0, 0));
        var hub = new XmppChatHub(sessions, new XmppChatSettings(domain, domain));

        (XmppClientSession Client, List<string> Output) BindClient(long characterId, string token)
        {
            var output = new List<string>();
            var client = new XmppClientSession(hub, output.Add, _ => { });
            client.OnStanza(Auth(characterId, token));
            client.OnStanza(Parse($"<iq type='set' id='id1'><bind xmlns='urn:ietf:params:xml:ns:xmpp-bind'><resource>{resource}</resource></bind></iq>"));
            var bind = Parse(Assert.Single(output, stanza => stanza.Contains("id='id1'", StringComparison.Ordinal)));
            Assert.Equal($"{characterId}@{domain}/{resource}", bind.Child("bind")?.Child("jid")?.Text);
            client.OnStanza(Parse("<iq type='set' id='id2'><session xmlns='urn:ietf:params:xml:ns:xmpp-session'/></iq>"));
            client.OnStanza(Parse("<presence><show/></presence>"));
            return (client, output);
        }

        void Join((XmppClientSession Client, List<string> Output) connection, long characterId)
        {
            var jid = $"{characterId}@{domain}/{resource}";
            connection.Client.OnStanza(Parse($"<presence from='{jid}' id='id3' to='{room}/{characterId}'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            var presence = Parse(Assert.Single(connection.Output, stanza => stanza.Contains("id='id3'", StringComparison.Ordinal)));
            Assert.Null(presence.Attribute("type"));
            Assert.Equal($"{room}/{characterId}", presence.Attribute("from"));
            Assert.Equal(jid, presence.Attribute("to"));
            var muc = presence.Child("x");
            Assert.Equal("http://jabber.org/protocol/muc#user", muc?.Attribute("xmlns"));
            Assert.Equal("110", muc?.Child("status")?.Attribute("code"));
            Assert.Equal("member", muc?.Child("item")?.Attribute("affiliation"));
            Assert.Equal("participant", muc?.Child("item")?.Attribute("role"));
            Assert.Equal(jid, muc?.Child("item")?.Attribute("jid"));
        }

        var oldFirst = BindClient(firstId, "first-token");
        var oldSecond = BindClient(secondId, "second-token");
        Join(oldFirst, firstId);
        Join(oldSecond, secondId);
        var first = BindClient(firstId, "first-token");
        var second = BindClient(secondId, "second-token");

        oldFirst.Client.OnStanza(Parse($"<message id='retired' to='{room}' type='groupchat'><body>from old stream</body></message>"));
        Assert.Contains(oldFirst.Output, stanza => stanza.Contains("id='retired'", StringComparison.Ordinal)
            && stanza.Contains("code='403'", StringComparison.Ordinal));
        Assert.DoesNotContain(second.Output, stanza => stanza.Contains("<body>from old stream</body>", StringComparison.Ordinal));

        first.Client.OnStanza(Parse($"<message from='{firstId}@{domain}' to='{room}' type='groupchat' xml:lang='en' id='id4'><body>outbound</body></message>"));
        var echo = Parse(Assert.Single(first.Output, stanza => stanza.Contains("id='id4'", StringComparison.Ordinal)));
        Assert.Equal("groupchat", echo.Attribute("type"));
        Assert.Contains(second.Output, stanza => stanza.Contains("<body>outbound</body>", StringComparison.Ordinal));

        oldFirst.Client.OnClosed();
        oldSecond.Client.OnClosed();
        second.Client.OnStanza(Parse($"<message from='{secondId}@{domain}' to='{room}' type='groupchat' xml:lang='en' id='id4'><body>reply</body></message>"));
        Assert.Contains(first.Output, stanza => stanza.Contains("<body>reply</body>", StringComparison.Ordinal));

        // A late explicit join must return its own ID even though the new link is already in the room.
        Join(first, firstId);
        Join(second, secondId);
    }

    [Fact]
    public void Xmpp_refusal_logs_explain_failed_checks_without_stanza_payloads()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "valid-token", 100, 0, 0));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var client = Connect(hub, 42, "valid-token", []);
        using var log = new StringWriter();
        var previousError = Console.Error;
        try
        {
            Console.SetError(log);
            client.OnStanza(Parse("<presence to='CORPID_101@conference.chat.example/42'><x xmlns='http://jabber.org/protocol/muc'><password>private-password</password></x></presence>"));
            client.OnStanza(Parse("<message type='groupchat' to='corp_101@conference.chat.example'><body>private-message</body></message>"));
            client.OnStanza(Parse("<message type='groupchat' to='local_30000002@conference.chat.example'><body>private-message</body></message>"));
            client.OnStanza(Parse("<message type='groupchat' to='corp@conference.other.example'><body>private-message</body></message>"));
            client.OnStanza(Parse("<iq type='get' id='unknown' to='corp_100@conference.chat.example'><query xmlns='urn:unsupported'/></iq>"));
            client.OnStanza(Parse("<iq type='get' id='admin' to='corp_100@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item role='participant'/></query></iq>"));
            new XmppClientSession(hub, _ => { }, _ => { }).OnStanza(Auth(42, "private-token"));
        }
        finally
        {
            Console.SetError(previousError);
        }

        var stderr = log.ToString();
        Assert.Contains("stanza=presence room=CORPID_101 condition=registration-required reason=room join: corporation membership mismatch", stderr);
        Assert.Contains("stanza=message room=corp_101 condition=forbidden reason=corporation membership mismatch", stderr);
        Assert.Contains("stanza=message room=local_30000002 condition=forbidden reason=local room does not match the active solar system", stderr);
        Assert.Contains("stanza=message room=corp condition=feature-not-implemented reason=room JID does not use the configured conference domain", stderr);
        Assert.Contains("stanza=iq room=corp_100 condition=feature-not-implemented reason=unsupported IQ", stderr);
        Assert.Contains("stanza=iq room=corp_100 condition=feature-not-implemented reason=room administrator or chat staff authority is required", stderr);
        Assert.Contains("stanza=auth room=- condition=not-authorized reason=SASL credentials", stderr);
        Assert.DoesNotContain("private-password", stderr);
        Assert.DoesNotContain("private-message", stderr);
        Assert.DoesNotContain("private-token", stderr);
    }

    [Fact]
    public async Task Corporation_motd_is_authorized_broadcast_and_returned_on_join()
    {
        var sessions = new ConnectedSessions();
        var directorSession = Character(42, "director-token", 100, 200, 300);
        directorSession.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.Director));
        var memberSession = Character(77, "member-token", 100, 201, 301);
        var laterSession = Character(88, "later-token", 100, 200, 302);
        laterSession.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.Director));
        sessions.Add(directorSession);
        sessions.Add(memberSession);
        sessions.Add(laterSession);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var directorOutput = new List<string>();
        var memberOutput = new List<string>();
        var laterOutput = new List<string>();
        var director = Connect(hub, 42, "director-token", directorOutput);
        var member = Connect(hub, 77, "member-token", memberOutput);
        director.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Director'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        member.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        director.OnStanza(Parse("<message type='groupchat' to='corp_100@conference.chat.example'><subject>Ops schedule</subject></message>"));
        Assert.Contains(memberOutput, item => item.Contains("<subject>Ops schedule</subject>", StringComparison.Ordinal));
        member.OnStanza(Parse("<message type='groupchat' to='corp_100@conference.chat.example'><subject>Denied notice</subject></message>"));
        Assert.Contains(memberOutput, item => item.Contains("not-allowed", StringComparison.Ordinal));
        Assert.DoesNotContain(directorOutput, item => item.Contains("<subject>Denied notice</subject>", StringComparison.Ordinal));

        var later = Connect(hub, 88, "later-token", laterOutput);
        later.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Director'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        director.OnStanza(Parse("<presence to='alliance_200@conference.chat.example/Director'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        later.OnStanza(Parse("<presence to='alliance_200@conference.chat.example/Later'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        Assert.Contains(laterOutput, item => item.Contains("<subject>Ops schedule</subject>", StringComparison.Ordinal));

        var memberService = new XmppChatMgrService(hub);
        var denied = await memberService.SetMotd(new ServiceCall { Method = "SetMotd", Args = [new PyStr("corp_100@conference.chat.example"), new PyStr("Denied")], Session = memberSession });
        Assert.Same(PyBool.False, denied);
        var directorService = new XmppChatMgrService(hub);
        var accepted = await directorService.SetMotd(new ServiceCall { Method = "SetMotd", Args = [new PyStr("corp_100@conference.chat.example"), new PyStr("New notice")], Session = directorSession });
        Assert.Same(PyBool.True, accepted);
        Assert.Contains(memberOutput, item => item.Contains("<subject>New notice</subject>", StringComparison.Ordinal));

        var allianceDenied = await memberService.SetMotd(new ServiceCall { Method = "SetMotd", Args = [new PyStr("alliance_201@conference.chat.example"), new PyStr("Denied")], Session = memberSession });
        Assert.Same(PyBool.False, allianceDenied);
        var allianceAccepted = await directorService.SetMotd(new ServiceCall { Method = "SetMotd", Args = [new PyStr("alliance_200@conference.chat.example"), new PyStr("Alliance notice")], Session = directorSession });
        Assert.Same(PyBool.True, allianceAccepted);
        Assert.Contains(directorOutput, item => item.Contains("<subject>Alliance notice</subject>", StringComparison.Ordinal));
        Assert.Contains(laterOutput, item => item.Contains("<subject>Alliance notice</subject>", StringComparison.Ordinal));
    }

    [PgFact]
    public async Task Player_room_owner_iq_configures_persists_and_destroys_with_member_presence()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the MUC owner persistence regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_owner_iq_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Pilot room"));
            Assert.True(await store.InviteAsync(channel.RoomName, 77));
            var sessions = new ConnectedSessions();
            var ownerSession = Character(42, "owner-token", 100, 200, 300);
            var memberSession = Character(77, "member-token", 100, 200, 301);
            var guestSession = Character(88, "guest-token", 100, 200, 302);
            sessions.Add(ownerSession);
            sessions.Add(memberSession);
            sessions.Add(guestSession);
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"), motdStore: null, playerChannelStore: store);
            var ownerOutput = new List<string>();
            var memberOutput = new List<string>();
            var guestOutput = new List<string>();
            var owner = Connect(hub, 42, "owner-token", ownerOutput);
            var member = Connect(hub, 77, "member-token", memberOutput);
            var guest = Connect(hub, 88, "guest-token", guestOutput);
            owner.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Owner'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            member.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

            await member.OnStanzaAsync(Parse($"<iq type='set' id='member-destroy' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#owner'><destroy/></query></iq>"), default);
            Assert.Contains(memberOutput, item => item.Contains("id='member-destroy'", StringComparison.Ordinal) && item.Contains("not-allowed", StringComparison.Ordinal));
            Assert.NotNull(store.Get(channel.RoomName));

            owner.OnStanza(Parse($"<iq type='get' id='config' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#owner'/></iq>"));
            Assert.Contains(ownerOutput, item => item.Contains("id='config'", StringComparison.Ordinal)
                && item.Contains("muc#roomconfig_roomname", StringComparison.Ordinal)
                && item.Contains("members_by_default", StringComparison.Ordinal));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='rename' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#owner'><x xmlns='jabber:x:data' type='submit'><field var='FORM_TYPE'><value>http://jabber.org/protocol/muc#roomconfig</value></field><field var='muc#roomconfig_roomname'><value>Saved room</value></field></x></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='rename'", StringComparison.Ordinal));
            foreach (var output in new[] { ownerOutput, memberOutput })
            {
                var changed = Parse(Assert.Single(output, item => item.Contains("code='104'", StringComparison.Ordinal)));
                Assert.Equal($"{channel.RoomName}@conference.chat.example", changed.Attribute("from"));
                Assert.Equal("groupchat", changed.Attribute("type"));
                Assert.Equal("http://jabber.org/protocol/muc#user", changed.Child("x")?.Attribute("xmlns"));
            }
            member.OnStanza(Parse($"<iq type='get' id='renamed' to='conference.chat.example'><query xmlns='http://jabber.org/protocol/disco#info' node='{channel.RoomName}'/></iq>"));
            Assert.Contains(memberOutput, item => item.Contains("id='renamed'", StringComparison.Ordinal)
                && item.Contains("name='Saved room'", StringComparison.Ordinal));
            await owner.OnStanzaAsync(Parse($"<iq type='set' id='configure' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#owner'><x xmlns='jabber:x:data' type='submit'><field var='FORM_TYPE'><value>http://jabber.org/protocol/muc#roomconfig</value></field><field var='muc#roomconfig_roomdesc'><value>Room description</value></field><field var='muc#roomconfig_passwordprotectedroom'><value>1</value></field><field var='muc#roomconfig_roomsecret'><value>opensesame</value></field><field var='muc#roomconfig_membersonly'><value>0</value></field><field var='members_by_default'><value>0</value></field></x></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='configure'", StringComparison.Ordinal));
            Assert.Contains(memberOutput, item => item.Contains("role='participant'", StringComparison.Ordinal));
            Assert.Single(memberOutput, item => item.Contains("code='104'", StringComparison.Ordinal));
            Assert.Equal("Saved room", store.Get(channel.RoomName)?.DisplayName);
            Assert.Equal("Room description", store.Get(channel.RoomName)?.Description);
            Assert.True(store.Get(channel.RoomName)?.PasswordRequired);

            guest.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Guest'><x xmlns='http://jabber.org/protocol/muc'><password>wrong</password></x></presence>"));
            Assert.Contains(guestOutput, item => item.Contains("not-authorized", StringComparison.Ordinal));
            guest.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Guest'><x xmlns='http://jabber.org/protocol/muc'><password>opensesame</password></x></presence>"));
            Assert.Contains(ownerOutput, item => item.Contains("role='visitor'", StringComparison.Ordinal));
            await guest.OnStanzaAsync(Parse($"<message type='groupchat' to='{channel.RoomName}@conference.chat.example'><body>visitor cannot speak</body></message>"), default);
            Assert.DoesNotContain(ownerOutput, item => item.Contains("visitor cannot speak", StringComparison.Ordinal));
            await owner.OnStanzaAsync(Parse($"<iq type='set' id='voice' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='88@chat.example' role='participant'/></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='voice'", StringComparison.Ordinal));
            Assert.Contains(guestOutput, item => item.Contains("role='participant'", StringComparison.Ordinal));
            await owner.OnStanzaAsync(Parse($"<iq type='get' id='visitors' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item role='visitor'/></query></iq>"), default);
            Assert.DoesNotContain("jid='88@chat.example'", Assert.Single(ownerOutput, item => item.Contains("id='visitors'", StringComparison.Ordinal)));
            await guest.OnStanzaAsync(Parse($"<message type='groupchat' to='{channel.RoomName}@conference.chat.example'><body>unmuted guest can speak</body></message>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("<body>unmuted guest can speak</body>", StringComparison.Ordinal));
            await member.OnStanzaAsync(Parse($"<message type='groupchat' to='{channel.RoomName}@conference.chat.example'><body>member can speak</body></message>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("member can speak", StringComparison.Ordinal));

            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var persisted = reopened.Get(channel.RoomName);
            Assert.Equal("Saved room", persisted?.DisplayName);
            Assert.Equal("Room description", persisted?.Description);
            Assert.Equal("opensesame", persisted?.Password);
            Assert.False(persisted?.MembersOnly);
            Assert.False(persisted?.MembersByDefault);
            Assert.Contains(88, persisted!.VoicedCharacterIds);

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='operator' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='77@chat.example' affiliation='admin'/></query></iq>"), default);
            member.OnStanza(Parse($"<iq type='get' id='operator-config' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#owner'/></iq>"));
            var operatorConfig = Parse(Assert.Single(memberOutput, item => item.Contains("id='operator-config'", StringComparison.Ordinal)));
            Assert.Equal("result", operatorConfig.Attribute("type"));
            Assert.Null(operatorConfig.Child("query")?.Child("x"));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='destroy' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#owner'><destroy/></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='destroy'", StringComparison.Ordinal));
            Assert.Contains(memberOutput, item => item.Contains("type='unavailable'", StringComparison.Ordinal));
            Assert.Contains(guestOutput, item => item.Contains("type='unavailable'", StringComparison.Ordinal));
            Assert.Null((await XmppPlayerChannelStore.OpenAsync(source, schema)).Get(channel.RoomName));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Corporation_motd_survives_store_reopen_and_is_sent_on_join()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the MOTD persistence regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_motd_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var firstStore = await XmppMotdStore.OpenAsync(source, schema);
            var sessions = new ConnectedSessions();
            var directorSession = Character(42, "director-token", 100, 200, 300);
            directorSession.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.ChatManager));
            sessions.Add(directorSession);
            var firstHub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"), motdStore: firstStore);
            var service = new XmppChatMgrService(firstHub);
            var persistedMotd = new string('\u6f22', 4000);
            var result = await service.SetMotd(new ServiceCall
            {
                Method = "SetMotd",
                Args = [new PyStr("corp_100@conference.chat.example"), new PyStr(persistedMotd)],
                Session = directorSession,
            });
            Assert.Same(PyBool.True, result);
            Assert.Equal(persistedMotd, (await XmppMotdStore.OpenAsync(source, schema)).RoomMotds["corp_100"]);
            directorSession.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.Director));
            var allianceResult = await service.SetMotd(new ServiceCall
            {
                Method = "SetMotd",
                Args = [new PyStr("alliance_200@conference.chat.example"), new PyStr(persistedMotd)],
                Session = directorSession,
            });
            Assert.Same(PyBool.True, allianceResult);

            var firstOutput = new List<string>();
            var firstClient = Connect(firstHub, 42, "director-token", firstOutput);
            firstClient.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Director'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            firstClient.OnStanza(Parse("<presence to='alliance_200@conference.chat.example/Director'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            await firstClient.OnStanzaAsync(Parse("<message to='corp_100@conference.chat.example/Director' type='groupchat'><subject>Subject notice</subject></message>"), default);
            Assert.Contains(firstOutput, item => item.Contains("<subject>Subject notice</subject>", StringComparison.Ordinal));
            Assert.Contains(firstOutput, item => item.Contains($"<subject>{persistedMotd}</subject>", StringComparison.Ordinal));

            var restartedStore = await XmppMotdStore.OpenAsync(source, schema);
            var restartedHub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"), motdStore: restartedStore);
            var output = new List<string>();
            var client = Connect(restartedHub, 42, "director-token", output);
            client.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Director'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            client.OnStanza(Parse("<presence to='alliance_200@conference.chat.example/Director'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

            Assert.Contains(output, item => item.Contains("<subject>Subject notice</subject>", StringComparison.Ordinal));
            Assert.Contains(output, item => item.Contains($"<subject>{persistedMotd}</subject>", StringComparison.Ordinal));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Corporate_chat_manager_can_set_full_length_subjects_only_for_the_current_corporation()
    {
        var sessions = new ConnectedSessions();
        var manager = Character(42, "manager-token", 100, 200, 300);
        manager.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.ChatManager));
        var member = Character(77, "member-token", 100, 200, 301);
        sessions.Add(manager);
        sessions.Add(member);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var output = new List<string>();
        Connect(hub, 77, "member-token", output).OnStanza(Parse("<presence/>"));
        var service = new XmppChatMgrService(hub);
        Task<PyValue> Set(ClientSession session, string room, string motd) => service.SetMotd(new ServiceCall
        {
            Method = "SetMotd",
            Args = [new PyStr(room + "@conference.chat.example"), new PyStr(motd)],
            Session = session,
        });

        foreach (var subject in new[] { new string('a', 4000), new string('\u6f22', 4000) })
        {
            output.Clear();
            Assert.Same(PyBool.True, await Set(manager, "corp_100", subject));
            Assert.Equal(subject, Parse(Assert.Single(output)).Child("subject")?.Text);
        }
        output.Clear();
        Assert.Same(PyBool.False, await Set(manager, "corp_100", new string('a', 4001)));
        Assert.Same(PyBool.False, await Set(manager, "corp_101", "wrong corporation"));
        Assert.Same(PyBool.False, await Set(manager, "alliance_200", "wrong authority"));
        Assert.Same(PyBool.False, await Set(member, "corp_100", "member"));
        Assert.Empty(output);
    }

    [Fact]
    public async Task Rejoining_corporation_receives_a_subject_cleared_while_disconnected()
    {
        var sessions = new ConnectedSessions();
        var director = Character(42, "director-token", 100, 200, 300);
        director.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.Director));
        sessions.Add(director);
        sessions.Add(Character(77, "member-token", 100, 200, 301));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var service = new XmppChatMgrService(hub);
        Task<PyValue> Set(string motd) => service.SetMotd(new ServiceCall
        {
            Method = "SetMotd",
            Args = [new PyStr("corp_100@conference.chat.example"), new PyStr(motd)],
            Session = director,
        });
        var memberOutput = new List<string>();
        var member = Connect(hub, 77, "member-token", memberOutput);
        member.OnStanza(Parse("<presence/>"));
        Assert.Same(PyBool.True, await Set("Old notice"));
        Assert.Contains(memberOutput, stanza => stanza.Contains("<subject>Old notice</subject>", StringComparison.Ordinal));
        member.OnClosed();
        var directorOutput = new List<string>();
        Connect(hub, 42, "director-token", directorOutput).OnStanza(Parse("<presence/>"));
        Assert.Same(PyBool.True, await Set(""));
        Assert.Contains(directorOutput, stanza => stanza.Contains("<subject></subject>", StringComparison.Ordinal));

        memberOutput.Clear();
        member = Connect(hub, 77, "member-token", memberOutput);
        member.OnStanza(Parse("<presence/>"));
        member.OnStanza(Parse("<presence id='rejoin' to='corp_100@conference.chat.example/77'/>"));
        Assert.Contains(memberOutput, stanza => stanza.Contains("id='rejoin'", StringComparison.Ordinal));
        Assert.Contains(memberOutput, stanza => stanza.Contains("<subject></subject>", StringComparison.Ordinal));
        Assert.DoesNotContain(memberOutput, stanza => stanza.Contains("Old notice", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_ordinary_member_can_invite_to_a_player_room_when_the_room_allows_it()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the player channel invite regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_invite_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Research & Logistics"));
            Assert.True(await store.InviteAsync(channel.RoomName, 77));
            var sessions = new ConnectedSessions();
            sessions.Add(Character(42, "owner-token", 100, 200, 300));
            sessions.Add(Character(77, "member-token", 100, 200, 300));
            sessions.Add(Character(88, "guest-token", 100, 200, 300));
            sessions.Add(Character(99, "other-token", 100, 200, 300));
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, playerChannelStore: store);
            var memberOutput = new List<string>();
            var guestOutput = new List<string>();
            var owner = Connect(hub, 42, "owner-token", []);
            var member = Connect(hub, 77, "member-token", memberOutput);
            var guest = Connect(hub, 88, "guest-token", guestOutput);
            _ = Connect(hub, 99, "other-token", []);
            var room = $"{channel.RoomName}@conference.chat.example";

            guest.OnStanza(Parse("<iq id='find' type='get' to='conference.chat.example'><query xmlns='http://jabber.org/protocol/disco#items' node='byname/Research &amp;amp; Logistics'/></iq>"));
            Assert.Equal(room, Assert.Single(Parse(guestOutput[^1]).Child("query")!.Children).Attribute("jid"));
            guest.OnStanza(Parse($"<iq id='name' type='get' to='conference.chat.example'><query xmlns='http://jabber.org/protocol/disco#info' node='{channel.RoomName}'/></iq>"));
            Assert.Equal(channel.DisplayName, Parse(guestOutput[^1]).Child("query")?.Child("identity")?.Attribute("name"));

            Assert.True(await store.ConfigureAsync(channel.RoomName, channel.DisplayName, "", "", false,
                membersOnly: true, membersByDefault: true, allowInvites: true));
            owner.OnStanza(Parse($"<presence to='{room}/42'/>"));
            member.OnStanza(Parse($"<presence to='{room}/77'/>"));
            guest.OnStanza(Parse($"<presence id='no-invite' to='{room}/88'/>"));
            Assert.Equal("407", Parse(guestOutput[^1]).Child("error")?.Attribute("code"));
            await member.OnStanzaAsync(Parse($"<message to='{room}'><x xmlns='http://jabber.org/protocol/muc#user'><invite to='88@chat.example'/></x></message>"), default);
            Assert.Contains(guestOutput, item => item.Contains("<invite from='77@chat.example'", StringComparison.Ordinal));
            guest.OnStanza(Parse($"<presence id='accept' to='{room}/88'/>"));
            Assert.Contains(guestOutput, item => item.Contains("id='accept'", StringComparison.Ordinal)
                && item.Contains("code='110'", StringComparison.Ordinal));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='configure' to='{room}'><query xmlns='http://jabber.org/protocol/muc#owner'><x xmlns='jabber:x:data' type='submit'><field var='FORM_TYPE'><value>http://jabber.org/protocol/muc#roomconfig</value></field><field var='muc#roomconfig_allowinvites'><value>0</value></field></x></query></iq>"), default);
            await member.OnStanzaAsync(Parse($"<message id='denied' to='{room}'><x xmlns='http://jabber.org/protocol/muc#user'><invite to='99@chat.example'/></x></message>"), default);
            Assert.Contains(memberOutput, item => item.Contains("id='denied'", StringComparison.Ordinal)
                && item.Contains("not-allowed", StringComparison.Ordinal));
            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema);
            Assert.False(reopened.Get(channel.RoomName)?.AllowInvites);
            Assert.True(reopened.Get(channel.RoomName)?.Allows(88));
            Assert.False(reopened.Get(channel.RoomName)?.Allows(99));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Multibyte_channel_names_can_be_created_renamed_and_discovered()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the channel name persistence regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_display_name_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, new string('\u6f22', 60)));
            var name = new string('\u5b57', 50);
            Assert.True(await store.ConfigureAsync(channel.RoomName, name, "", "", false, false, true));
            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var sessions = new ConnectedSessions();
            sessions.Add(Character(42, "owner-token", 100, 0, 0));
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, playerChannelStore: reopened);
            var output = new List<string>();
            var owner = Connect(hub, 42, "owner-token", output);
            owner.OnStanza(Parse($"<iq type='get' id='find-rename' to='conference.chat.example'><query xmlns='http://jabber.org/protocol/disco#items' node='byname/{name}'/></iq>"));
            var result = Parse(Assert.Single(output, item => item.Contains("id='find-rename'", StringComparison.Ordinal)));
            Assert.Equal(name, result.Child("query")?.Child("item")?.Attribute("name"));
            Assert.Equal($"{channel.RoomName}@conference.chat.example", result.Child("query")?.Child("item")?.Attribute("jid"));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task A_password_protected_player_channel_rejoins_with_owner_presence_after_leaving_and_granting_ownership()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the player channel persistence regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_player_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var sessions = new ConnectedSessions();
            var creatorSession = Character(42, "creator-token", 100, 200, 300);
            var staffSession = Character(43, "staff-token", 100, 200, 300);
            staffSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.ChatAdministrator));
            var invitedSession = Character(77, "invited-token", 100, 200, 301);
            sessions.Add(creatorSession);
            sessions.Add(staffSession);
            sessions.Add(invitedSession);
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: store);
            var service = new XmppChatMgrService(hub);
            var created = await service.CreatePlayerOwnedChannel(new ServiceCall
            {
                Method = "CreatePlayerOwnedChannel",
                Args = [new PyStr("Pilot room")],
                Session = creatorSession,
            });
            var room = Assert.IsType<PyStr>(created).Value;
            Assert.StartsWith("player_", room, StringComparison.Ordinal);
            Assert.True(await store.ConfigureAsync(room, "Pilot room", "", "room-secret", true, membersOnly: false, membersByDefault: true));
            var invalidName = await service.CreatePlayerOwnedChannel(new ServiceCall
            {
                Method = "CreatePlayerOwnedChannel",
                Args = [new PyStr(new string('x', XmppPlayerChannelStore.MaxDisplayNameBytes + 1))],
                Session = creatorSession,
            });
            Assert.Same(PyNone.Instance, invalidName);

            var creatorOutput = new List<string>();
            var staffOutput = new List<string>();
            var invitedOutput = new List<string>();
            var creator = Connect(hub, 42, "creator-token", creatorOutput);
            var staff = Connect(hub, 43, "staff-token", staffOutput);
            var invited = Connect(hub, 77, "invited-token", invitedOutput);
            var address = $"{room}@conference.chat.example";

            staff.OnStanza(Parse("<presence id='missing' to='player_999999@conference.chat.example/43'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            var unavailable = Parse(Assert.Single(staffOutput, stanza => stanza.Contains("id='missing'", StringComparison.Ordinal)));
            var joinError = unavailable.Children.Single(child => child.Name == "error");
            Assert.Equal("403", joinError.Attribute("code"));
            Assert.Equal("cancel", joinError.Attribute("type"));
            Assert.Contains(joinError.Children, child => child.Name == "forbidden");
            staffOutput.Clear();

            creator.OnStanza(Join(42, "creator-initial"));
            AssertOwnerPresence(creatorOutput, "creator-initial");
            creator.OnStanza(Parse($"<presence to='{address}/42' type='unavailable'/>"));
            creator.OnStanza(Join(42, "creator-rejoin"));
            AssertOwnerPresence(creatorOutput, "creator-rejoin");

            invited.OnStanza(Join(77, "guest-without-password"));
            Assert.Contains(invitedOutput, stanza => stanza.Contains("id='guest-without-password'", StringComparison.Ordinal)
                && stanza.Contains("code='401'", StringComparison.Ordinal));
            staff.OnStanza(Join(43, "staff-needs-ownership"));
            Assert.Contains(staffOutput, stanza => stanza.Contains("id='staff-needs-ownership'", StringComparison.Ordinal)
                && stanza.Contains("code='407'", StringComparison.Ordinal));
            Assert.False(store.Get(room)?.IsOwner(43));

            Assert.Same(PyBool.True, await service.GrantChannelOwnership(new ServiceCall
            {
                Method = "GrantChannelOwnership",
                Args = [new PyStr(room)],
                Session = staffSession,
            }));
            Assert.Same(PyBool.True, await service.AddCharacterToChannel(new ServiceCall
            {
                Method = "AddCharacterToChannel",
                Args = [new PyStr(room), new PyLong(77), new PyStr("Welcome")],
                Session = staffSession,
            }));
            Assert.Same(PyBool.False, await service.AddCharacterToChannel(new ServiceCall
            {
                Method = "AddCharacterToChannel",
                Args = [new PyStr(room), new PyLong(99), new PyStr("Denied")],
                Session = creatorSession,
            }));
            Assert.Same(PyBool.False, await service.GrantChannelOwnership(new ServiceCall
            {
                Method = "GrantChannelOwnership",
                Args = [new PyStr(room)],
                Session = creatorSession,
            }));
            Assert.Contains(invitedOutput, item => item.Contains("<invite", StringComparison.Ordinal)
                && item.Contains("Welcome", StringComparison.Ordinal));

            staff.OnStanza(Join(43, "staff-first-join"));
            AssertOwnerPresence(staffOutput, "staff-first-join");
            staff.OnStanza(Parse($"<presence to='{address}/43' type='unavailable'/>"));
            staff.OnStanza(Join(43, "staff-rejoin"));
            AssertOwnerPresence(staffOutput, "staff-rejoin");

            Assert.True(await store.ConfigureAsync(room, "Pilot room", "", "room-secret", true, membersOnly: true, membersByDefault: true));
            invited.OnStanza(Parse($"<presence to='{address}/77'><x xmlns='http://jabber.org/protocol/muc'><password>room-secret</password></x></presence>"));
            await staff.OnStanzaAsync(Parse($"<message type='groupchat' to='{room}@conference.chat.example'><body>Joined room</body></message>"), default);
            Assert.Contains(invitedOutput, item => item.Contains("<body>Joined room</body>", StringComparison.Ordinal));

            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema);
            Assert.True(reopened.CanJoin(room, 43));
            Assert.True(reopened.CanJoin(room, 77));
            Assert.False(reopened.CanJoin(room, 99));
            Assert.Equal("Pilot room", reopened.Get(room)?.DisplayName);
            Assert.True(reopened.Get(room)?.IsOwner(43));

            XmppElement Join(long occupant, string id) =>
                Parse($"<presence to='{address}/{occupant}' id='{id}'><x xmlns='http://jabber.org/protocol/muc'/></presence>");

            static void AssertOwnerPresence(List<string> output, string id) =>
                Assert.Contains(output, stanza => stanza.Contains($"id='{id}'", StringComparison.Ordinal)
                    && stanza.Contains("status code='110'", StringComparison.Ordinal)
                    && stanza.Contains("affiliation='owner' role='moderator'", StringComparison.Ordinal));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Gm_mute_and_unmute_apply_the_client_gag_call_to_a_player_channel_for_chat_staff_only()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the player channel persistence regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_gm_mute_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var ownerSession = Character(42, "owner-token", 100, 200, 300);
            var staffSession = Character(43, "staff-token", 100, 200, 300);
            staffSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.ChatAdministrator));
            var memberSession = Character(77, "member-token", 100, 200, 301);
            var sessions = new ConnectedSessions();
            sessions.Add(ownerSession);
            sessions.Add(staffSession);
            sessions.Add(memberSession);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Pilot room"));
            Assert.True(await store.InviteAsync(channel.RoomName, 77));
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: store);
            var service = new XmppChatMgrService(hub);

            // devFunctions.GagPopup sends GMMute(channelID, charID, reason, numMinutes * 60).
            PyValue Mute(ClientSession caller, string room, long target, string reason, long seconds) =>
                service.GMMute(new ServiceCall
                {
                    Method = "GMMute",
                    Args = [new PyStr(room), new PyLong(target), new PyStr(reason), new PyLong(seconds)],
                    Session = caller,
                }).GetAwaiter().GetResult();
            // devFunctions.Ungag sends GMUnmute(channelID, charID).
            PyValue Unmute(ClientSession caller, string room, long target) =>
                service.GMUnmute(new ServiceCall
                {
                    Method = "GMUnmute",
                    Args = [new PyStr(room), new PyLong(target)],
                    Session = caller,
                }).GetAwaiter().GetResult();

            Assert.Same(PyBool.False, Mute(memberSession, channel.RoomName, 77, "self", 600));
            Assert.Same(PyBool.False, Mute(ownerSession, channel.RoomName, 77, "owner is not chat staff", 600));
            Assert.Same(PyBool.False, Mute(staffSession, channel.RoomName, 77, "no duration", 0));
            Assert.Same(PyBool.False, Mute(staffSession, "player_999999", 77, "no such room", 600));
            Assert.Empty(await store.ListTemporaryRestrictionsAsync(channel.RoomName, "mute", default));

            Assert.Same(PyBool.True, Mute(staffSession, channel.RoomName + "@conference.chat.example", 77, "Gagged for Spamming", 600));
            var restriction = Assert.Single(await store.ListTemporaryRestrictionsAsync(channel.RoomName, "mute", default));
            Assert.Equal(77, restriction.CharacterId);
            Assert.Equal("Gagged for Spamming", restriction.Reason);
            Assert.Equal(43, restriction.ByCharacterId);
            Assert.NotNull(restriction.ExpiresAtMs);

            Assert.Same(PyBool.False, Unmute(memberSession, channel.RoomName, 77));
            Assert.Single(await store.ListTemporaryRestrictionsAsync(channel.RoomName, "mute", default));
            Assert.Same(PyBool.True, Unmute(staffSession, channel.RoomName, 77));
            Assert.Empty(await store.ListTemporaryRestrictionsAsync(channel.RoomName, "mute", default));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Player_room_owner_affiliation_adds_a_coowner_and_persists()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the player channel persistence regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_owner_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var ownerSession = Character(42, "owner-token", 100, 200, 300);
            var memberSession = Character(77, "member-token", 100, 200, 301);
            var sessions = new ConnectedSessions();
            sessions.Add(ownerSession);
            sessions.Add(memberSession);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Pilot room"));
            Assert.True(await store.InviteAsync(channel.RoomName, 77));
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: store);
            var ownerOutput = new List<string>();
            var memberOutput = new List<string>();
            var owner = Connect(hub, 42, "owner-token", ownerOutput);
            var member = Connect(hub, 77, "member-token", memberOutput);
            owner.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Owner'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            member.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='bad-jid' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='77@elsewhere.example' affiliation='owner'/></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("id='bad-jid'", StringComparison.Ordinal)
                && item.Contains("not-allowed", StringComparison.Ordinal));
            await member.OnStanzaAsync(Parse($"<iq type='set' id='denied' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='77@chat.example' affiliation='owner'/></query></iq>"), default);
            var denied = Parse(Assert.Single(memberOutput, item => item.Contains("id='denied'", StringComparison.Ordinal)));
            Assert.Equal("cancel", denied.Child("error")?.Attribute("type"));
            Assert.NotNull(denied.Child("error")?.Child("not-authorized"));
            Assert.Equal(42, store.Get(channel.RoomName)?.OwnerCharacterId);

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='transfer' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='77@chat.example' affiliation='owner'><reason>character</reason></item></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='transfer'", StringComparison.Ordinal));
            Assert.Contains(memberOutput, item => item.Contains("affiliation='owner'", StringComparison.Ordinal));
            await owner.OnStanzaAsync(Parse($"<iq type='get' id='owners' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item affiliation='owner'/></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("id='owners'", StringComparison.Ordinal)
                && item.Contains("jid='42@chat.example'", StringComparison.Ordinal)
                && item.Contains("jid='77@chat.example'", StringComparison.Ordinal));

            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema);
            Assert.Equal(42, reopened.Get(channel.RoomName)?.OwnerCharacterId);
            Assert.Contains(77, reopened.Get(channel.RoomName)!.OwnerCharacterIds);
            Assert.True(reopened.CanJoin(channel.RoomName, 42));
            Assert.True(reopened.CanJoin(channel.RoomName, 77));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='third-owner' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='88@chat.example' affiliation='owner'/></query></iq>"), default);
            await owner.OnStanzaAsync(Parse($"<iq type='set' id='first-demotion' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='42@chat.example' affiliation='member'/></query></iq>"), default);
            Assert.Equal(77, store.Get(channel.RoomName)?.OwnerCharacterId);
            Assert.DoesNotContain(77, store.Get(channel.RoomName)!.OwnerCharacterIds);
            await member.OnStanzaAsync(Parse($"<iq type='set' id='second-demotion' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='77@chat.example' affiliation='member'/></query></iq>"), default);

            var afterDemotions = (await XmppPlayerChannelStore.OpenAsync(source, schema)).Get(channel.RoomName)!;
            Assert.Equal(88, afterDemotions.OwnerCharacterId);
            Assert.Empty(afterDemotions.OwnerCharacterIds);
            Assert.False(afterDemotions.IsOwner(42));
            Assert.False(afterDemotions.IsOwner(77));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Player_room_subject_requires_room_authority_and_survives_restart()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_subject_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Test room"));
            var sessions = new ConnectedSessions();
            sessions.Add(Character(42, "owner-token", 100, 200, 300));
            sessions.Add(Character(77, "member-token", 100, 200, 301));
            XmppChatHub Hub(XmppPlayerChannelStore channels) => new(sessions,
                new XmppChatSettings("chat.example", "127.0.0.1"), motdStore: null, readBlockedOwners: null, playerChannelStore: channels);
            var hub = Hub(store);
            var ownerOutput = new List<string>();
            var memberOutput = new List<string>();
            var owner = Connect(hub, 42, "owner-token", ownerOutput);
            var member = Connect(hub, 77, "member-token", memberOutput);
            var room = channel.RoomName + "@conference.chat.example";
            owner.OnStanza(Parse($"<presence to='{room}/42'/>"));
            member.OnStanza(Parse($"<presence to='{room}/77'/>"));
            XmppElement Subject(string value) => Parse($"<message type='groupchat' to='{room}'><subject>{value}</subject></message>");
            await owner.OnStanzaAsync(Subject("First"), default);
            Assert.Contains(memberOutput, item => item.Contains("<subject>First</subject>", StringComparison.Ordinal));
            await member.OnStanzaAsync(Subject("Refused"), default);
            Assert.DoesNotContain(ownerOutput, item => item.Contains("<subject>Refused</subject>", StringComparison.Ordinal));
            Assert.Equal("First", store.Get(channel.RoomName)?.Subject);
            Assert.NotNull(await store.SetAffiliationAsync(channel.RoomName, 77, "admin"));
            var fullSubject = new string('\u3042', 4000);
            await member.OnStanzaAsync(Subject(fullSubject), default);
            Assert.Contains(ownerOutput, item => item.Contains($"<subject>{fullSubject}</subject>", StringComparison.Ordinal));
            var output = new List<string>();
            var later = Connect(Hub(await XmppPlayerChannelStore.OpenAsync(source, schema)), 42, "owner-token", output);
            later.OnStanza(Parse($"<presence to='{room}/42'/>"));
            Assert.Contains(output, item => item.Contains($"<subject>{fullSubject}</subject>", StringComparison.Ordinal));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Player_room_affiliation_changes_persist_access_rules_and_disconnect_banned_members()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the player channel ACL regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_acl_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "ACL room"));
            Assert.True(await store.InviteAsync(channel.RoomName, 77));
            Assert.True(await store.InviteAsync(channel.RoomName, 88));
            Assert.True(await store.ConfigureAsync(channel.RoomName, "ACL room", "", "", false, false, true));

            var sessions = new ConnectedSessions();
            var ownerSession = Character(42, "acl-owner-token", 100, 200, 300);
            var memberSession = Character(77, "acl-member-token", 100, 200, 301);
            var offlineMemberSession = Character(88, "acl-offline-token", 100, 200, 302);
            sessions.Add(ownerSession);
            sessions.Add(memberSession);
            sessions.Add(offlineMemberSession);
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: store);
            var ownerOutput = new List<string>();
            var memberOutput = new List<string>();
            var owner = Connect(hub, 42, "acl-owner-token", ownerOutput);
            var member = Connect(hub, 77, "acl-member-token", memberOutput);
            owner.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Owner'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            member.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='ban' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='77@chat.example' affiliation='outcast'><reason>spam</reason></item></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='ban'", StringComparison.Ordinal));
            Assert.Contains(memberOutput, item => item.Contains("type='unavailable'", StringComparison.Ordinal));
            Assert.False(store.CanJoin(channel.RoomName, 77));

            await owner.OnStanzaAsync(Parse($"<iq type='get' id='banned' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item affiliation='outcast'/></query></iq>"), default);
            Assert.True(ownerOutput.Any(item => item.Contains("id='banned'", StringComparison.Ordinal)
                && item.Contains("jid='77@chat.example'", StringComparison.Ordinal)
                && item.Contains("affiliation='outcast'", StringComparison.Ordinal)), string.Join("\n", ownerOutput));
            await owner.OnStanzaAsync(Parse($"<iq type='get' id='members' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item affiliation='member'/></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("id='members'", StringComparison.Ordinal)
                && item.Contains("jid='88@chat.example'", StringComparison.Ordinal)
                && item.Contains("affiliation='member'", StringComparison.Ordinal));
            Assert.DoesNotContain(ownerOutput, item => item.Contains("jid='77@chat.example' affiliation='member'", StringComparison.Ordinal));

            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema);
            Assert.False(reopened.CanJoin(channel.RoomName, 77));
            Assert.True(reopened.CanJoin(channel.RoomName, 88));

            var reopenedHub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: reopened);
            var reconnectOutput = new List<string>();
            var reconnect = Connect(reopenedHub, 77, "acl-member-token", reconnectOutput);
            reconnect.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            Assert.Contains(reconnectOutput, item => item.Contains("type='error'", StringComparison.Ordinal)
                && item.Contains("code='407'", StringComparison.Ordinal));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='unban' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='77@chat.example' affiliation='none'/></query></iq>"), default);
            Assert.True(store.CanJoin(channel.RoomName, 77));
            member.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            ownerOutput.Clear();
            memberOutput.Clear();
            await owner.OnStanzaAsync(Parse($"<iq type='set' id='mute' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item nick='77' role='visitor'><reason>spam</reason></item></query></iq>"), default);
            foreach (var output in new[] { ownerOutput, memberOutput })
                Assert.Contains("/77'", Assert.Single(output, item => item.StartsWith("<presence", StringComparison.Ordinal)), StringComparison.Ordinal);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='mute'", StringComparison.Ordinal));
            Assert.Contains(memberOutput, item => item.Contains("affiliation='member' role='visitor'", StringComparison.Ordinal));
            await owner.OnStanzaAsync(Parse($"<iq type='get' id='muted' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item role='visitor'/></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("id='muted'", StringComparison.Ordinal)
                && item.Contains("jid='77@chat.example'", StringComparison.Ordinal));
            await member.OnStanzaAsync(Parse($"<message type='groupchat' to='{channel.RoomName}@conference.chat.example'><body>muted message</body></message>"), default);
            Assert.DoesNotContain(ownerOutput, item => item.Contains("<body>muted message</body>", StringComparison.Ordinal));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='unmute' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item nick='77' role='participant'/></query></iq>"), default);
            await member.OnStanzaAsync(Parse($"<message type='groupchat' to='{channel.RoomName}@conference.chat.example'><body>unmuted message</body></message>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("<body>unmuted message</body>", StringComparison.Ordinal));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Player_room_corporation_affiliation_grants_and_revokes_current_and_reconnecting_members()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the player-channel organization ACL regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_org_acl_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Corporation room"));
            var sessions = new ConnectedSessions();
            var ownerSession = Character(42, "org-acl-owner", 101, 201, 301);
            var memberSession = Character(77, "org-acl-member", 100, 200, 302);
            sessions.Add(ownerSession);
            sessions.Add(memberSession);
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: store);
            var ownerOutput = new List<string>();
            var memberOutput = new List<string>();
            var owner = Connect(hub, 42, "org-acl-owner", ownerOutput);
            var member = Connect(hub, 77, "org-acl-member", memberOutput);
            owner.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Owner'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='allow-corp' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='100@chat.example' affiliation='member'><reason>corporation</reason></item></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='allow-corp'", StringComparison.Ordinal));
            member.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/CorpMember'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            Assert.DoesNotContain(memberOutput, item => item.Contains("type='error'", StringComparison.Ordinal));
            Assert.Contains(ownerOutput, item => item.Contains($"from='{channel.RoomName}@conference.chat.example/77'", StringComparison.Ordinal)
                && item.Contains("affiliation='member'", StringComparison.Ordinal));

            await owner.OnStanzaAsync(Parse($"<iq type='get' id='corp-members' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item affiliation='member'/></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("id='corp-members'", StringComparison.Ordinal)
                && item.Contains("jid='100@chat.example'", StringComparison.Ordinal)
                && item.Contains("affiliation='member'", StringComparison.Ordinal));

            Assert.True(await store.ConfigureAsync(channel.RoomName, channel.DisplayName, "", "", false, true, true));
            memberOutput.Clear();
            memberSession.Change(("corpid", new PyLong(102)));
            Assert.Contains(memberOutput, item => item.Contains("type='unavailable'", StringComparison.Ordinal)
                && item.Contains($"from='{channel.RoomName}@conference.chat.example/77'", StringComparison.Ordinal));
            memberSession.Change(("corpid", new PyLong(100)));
            member.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/CorpMember'/>"));
            memberOutput.Clear();
            memberSession.Change(("allianceid", new PyLong(203)));
            Assert.DoesNotContain(memberOutput, item => item.Contains("type='unavailable'", StringComparison.Ordinal)
                && item.Contains($"from='{channel.RoomName}@conference.chat.example/77'", StringComparison.Ordinal));
            memberOutput.Clear();

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='deny-corp' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item jid='100@chat.example' affiliation='outcast'><reason>corporation</reason></item></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='deny-corp'", StringComparison.Ordinal));
            Assert.Contains(memberOutput, item => item.Contains("type='unavailable'", StringComparison.Ordinal)
                && item.Contains($"from='{channel.RoomName}@conference.chat.example/77'", StringComparison.Ordinal));
            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema);
            var reopenedHub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: reopened);
            var reconnectOutput = new List<string>();
            var reconnect = Connect(reopenedHub, 77, "org-acl-member", reconnectOutput);
            reconnect.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/CorpMember'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            Assert.Contains(reconnectOutput, item => item.Contains("type='error'", StringComparison.Ordinal)
                && item.Contains("code='407'", StringComparison.Ordinal));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Player_room_temporary_mute_is_listed_and_expires_after_store_reopen()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the player-channel temporary restriction regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_temp_acl_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema, nowMs: () => now);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Temporary restriction room"));
            Assert.True(await store.InviteAsync(channel.RoomName, 77));
            var sessions = new ConnectedSessions();
            var ownerSession = Character(42, "temp-acl-owner", 101, 201, 301);
            var memberSession = Character(77, "temp-acl-member", 101, 201, 302);
            sessions.Add(ownerSession);
            sessions.Add(memberSession);
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: store);
            var ownerOutput = new List<string>();
            var memberOutput = new List<string>();
            var owner = Connect(hub, 42, "temp-acl-owner", ownerOutput);
            var member = Connect(hub, 77, "temp-acl-member", memberOutput);
            owner.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Owner'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            member.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='mute-role' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item nick='77' role='visitor'><reason>noise &amp; spam</reason></item></query></iq>"), default);
            var mutePresence = Parse(Assert.Single(memberOutput, item => item.Contains("affiliation='member' role='visitor'", StringComparison.Ordinal)));
            Assert.Equal("noise & spam", mutePresence.Child("x")?.Child("item")?.Child("reason")?.Text);
            await owner.OnStanzaAsync(Parse($"<iq type='set' id='mute-expiry' to='chat.example'><query xmlns='urn:xmpp:expiring_record' jid='77@chat.example' room='{channel.RoomName}@conference.chat.example' duration='1' action='set' category='mute'/></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='mute-expiry'", StringComparison.Ordinal));
            await owner.OnStanzaAsync(Parse($"<iq type='get' id='muted-list' to='chat.example'><query xmlns='urn:xmpp:expiring_record#search' room='{channel.RoomName}@conference.chat.example' category='mute'/></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("id='muted-list'", StringComparison.Ordinal)
                && item.Contains("jid='77@chat.example'", StringComparison.Ordinal)
                && item.Contains("reason='noise &amp; spam'", StringComparison.Ordinal)
                && item.Contains("expires_at_ms='", StringComparison.Ordinal)
                && item.Contains("by='42'", StringComparison.Ordinal));

            await member.OnStanzaAsync(Parse($"<message type='groupchat' to='{channel.RoomName}@conference.chat.example'><body>muted during expiry</body></message>"), default);
            Assert.DoesNotContain(ownerOutput, item => item.Contains("muted during expiry", StringComparison.Ordinal));
            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema, nowMs: () => now);
            var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeSpan? scheduledDelay = null;
            using var timers = new Eve.Scheduler.LocalTimers(delay: (delay, _) =>
            {
                scheduledDelay = delay;
                return deadline.Task;
            });
            var reopenedHub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: reopened, localTimers: timers);
            Assert.Equal(TimeSpan.FromSeconds(1), scheduledDelay);
            var reopenedOwnerOutput = new List<string>();
            var reopenedMemberOutput = new List<string>();
            var ownerNotice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var memberNotice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool IsUnmute(string stanza) => stanza.Contains($"from='{channel.RoomName}@conference.chat.example/77'", StringComparison.Ordinal)
                && stanza.Contains("role='participant'", StringComparison.Ordinal);
            var reopenedOwner = Connect(reopenedHub, 42, "temp-acl-owner", reopenedOwnerOutput,
                stanza => { if (IsUnmute(stanza)) ownerNotice.TrySetResult(); });
            var reopenedMember = Connect(reopenedHub, 77, "temp-acl-member", reopenedMemberOutput,
                stanza => { if (IsUnmute(stanza)) memberNotice.TrySetResult(); });
            reopenedOwner.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Owner'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            reopenedMember.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            Assert.Contains(reopenedMemberOutput, item => item.Contains("role='visitor'", StringComparison.Ordinal)
                && item.Contains("<reason>noise &amp; spam</reason>", StringComparison.Ordinal));
            Assert.False(memberNotice.Task.IsCompleted);
            now += 1_000;
            deadline.SetResult();
            await Task.WhenAll(ownerNotice.Task, memberNotice.Task).WaitAsync(TimeSpan.FromSeconds(5));
            await reopenedMember.OnStanzaAsync(Parse($"<message type='groupchat' to='{channel.RoomName}@conference.chat.example'><body>mute expired</body></message>"), default);
            Assert.Contains(reopenedOwnerOutput, item => item.Contains("<body>mute expired</body>", StringComparison.Ordinal));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Player_room_temporary_ban_survives_affiliation_none_and_expires_after_store_reopen()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required for the player-channel temporary restriction regression");
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_temp_ban_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema, nowMs: () => now);
            var channel = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Temporary ban room"));
            Assert.True(await store.InviteAsync(channel.RoomName, 77));
            Assert.True(await store.ConfigureAsync(channel.RoomName, channel.DisplayName, "", "", false, true, true));
            var sessions = new ConnectedSessions();
            sessions.Add(Character(42, "temp-ban-owner", 101, 201, 301));
            sessions.Add(Character(77, "temp-ban-member", 101, 201, 302));
            var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: store);
            var ownerOutput = new List<string>();
            var memberOutput = new List<string>();
            var owner = Connect(hub, 42, "temp-ban-owner", ownerOutput);
            var member = Connect(hub, 77, "temp-ban-member", memberOutput);
            owner.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Owner'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            member.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

            await owner.OnStanzaAsync(Parse($"<iq type='set' id='ban-affiliation' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item nick='77' affiliation='outcast'><reason>griefing</reason></item></query></iq>"), default);
            await owner.OnStanzaAsync(Parse($"<iq type='set' id='ban-expiry' to='chat.example'><query xmlns='urn:xmpp:expiring_record' jid='77@chat.example' room='{channel.RoomName}@conference.chat.example' duration='1' action='set' category='ban'/></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='ban-expiry'", StringComparison.Ordinal));
            await owner.OnStanzaAsync(Parse($"<iq type='set' id='clear-outcast' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item nick='77' affiliation='none'/></query></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("type='result' id='clear-outcast'", StringComparison.Ordinal));
            await member.OnStanzaAsync(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"), default);
            Assert.Contains(memberOutput, item => item.Contains("code='407'", StringComparison.Ordinal));
            await owner.OnStanzaAsync(Parse($"<iq type='get' id='banned-list' to='chat.example'><query xmlns='urn:xmpp:expiring_record#search' room='{channel.RoomName}@conference.chat.example' category='ban'/></iq>"), default);
            Assert.Contains(ownerOutput, item => item.Contains("id='banned-list'", StringComparison.Ordinal)
                && item.Contains("jid='77@chat.example'", StringComparison.Ordinal)
                && item.Contains("reason='griefing'", StringComparison.Ordinal)
                && item.Contains("expires_at_ms='", StringComparison.Ordinal));
            foreach (var (id, filter) in new[] { ("member-list", "affiliation='member'"), ("participant-list", "role='participant'") })
            {
                await owner.OnStanzaAsync(Parse($"<iq type='get' id='{id}' to='{channel.RoomName}@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item {filter}/></query></iq>"), default);
                var result = Assert.Single(ownerOutput, stanza => stanza.Contains($"type='result' id='{id}'", StringComparison.Ordinal));
                Assert.DoesNotContain("jid='77@chat.example'", result, StringComparison.Ordinal);
            }

            now += 1_000;
            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema, nowMs: () => now);
            var reopenedHub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
                motdStore: null, readBlockedOwners: null, playerChannelStore: reopened);
            Assert.True(reopened.CanJoin(channel.RoomName, 77, 101, 201),
                $"members-only={reopened.Get(channel.RoomName)?.MembersOnly}, permanent ban={reopened.Get(channel.RoomName)?.DeniedCharacterIds.Contains(77)}, temporary ban={reopened.Get(channel.RoomName)?.TemporaryBannedCharacterIds.Contains(77)}");
            var reopenedMemberOutput = new List<string>();
            var reopenedMember = Connect(reopenedHub, 77, "temp-ban-member", reopenedMemberOutput);
            reopenedMember.OnStanza(Parse($"<presence to='{channel.RoomName}@conference.chat.example/Member'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
            Assert.DoesNotContain(reopenedMemberOutput, item => item.Contains("type='error'", StringComparison.Ordinal));
            Assert.Contains(reopenedMemberOutput, item => item.Contains("affiliation='member' role='participant'", StringComparison.Ordinal));

            // A trailing affiliation clear can arrive after the deadline and a restart.
            await reopened.SetAffiliationAsync(channel.RoomName, 77, "outcast");
            await reopened.SetTemporaryRestrictionAsync(channel.RoomName, 77, "ban", 1, "", 42);
            now += 1_000;
            reopened = await XmppPlayerChannelStore.OpenAsync(source, schema, nowMs: () => now);
            await reopened.SetAffiliationAsync(channel.RoomName, 77, "none");
            Assert.True(reopened.CanJoin(channel.RoomName, 77));
            await reopened.SetAffiliationAsync(channel.RoomName, 77, "none");
            Assert.False(reopened.CanJoin(channel.RoomName, 77));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Player_channel_reads_are_room_scoped_and_drop_expired_and_deleted_restrictions()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
        var schema = "xmpp_restrictions_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var store = await XmppPlayerChannelStore.OpenAsync(source, schema, nowMs: () => now);
            var first = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "First room"));
            var second = Assert.IsType<XmppPlayerChannel>(await store.CreateAsync(42, "Second room"));
            Assert.NotNull(await store.SetTemporaryRestrictionAsync(first.RoomName, 77, "ban", 1, "", 42));
            Assert.NotNull(await store.SetTemporaryRestrictionAsync(second.RoomName, 77, "mute", 10, "", 42));
            Assert.True(store.CanJoin(second.RoomName, 77));
            Assert.False(store.Get(first.RoomName)?.IsMuted(77));
            Assert.Collection(store.AvailableTo(77), room => Assert.Equal(second.Id, room.Id));

            now += 1_000;
            Assert.True(store.CanJoin(first.RoomName, 77));
            Assert.Equal(first.Id, Assert.Single(store.TakeExpiredRestrictions()).ChannelId);
            var reopened = await XmppPlayerChannelStore.OpenAsync(source, schema, nowMs: () => now);
            Assert.Empty(reopened.TakeExpiredRestrictions());
            Assert.Equal(TimeSpan.FromSeconds(9), reopened.TimeUntilRestrictionExpiry());
            Assert.True(reopened.Get(second.RoomName)?.IsMuted(77));
            Assert.True(await reopened.DeleteAsync(second.RoomName));
            Assert.Null(reopened.TimeUntilRestrictionExpiry());
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void Groupchat_delivery_respects_the_persisted_block_list_of_each_recipient()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "sender-token", 100, 200, 300));
        sessions.Add(Character(77, "blocked-token", 100, 200, 301));
        sessions.Add(Character(88, "allowed-token", 100, 200, 302));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
            (characterId, _) => ValueTask.FromResult<IReadOnlyList<long>>(characterId == 77 ? [42] : []));
        var senderOutput = new List<string>();
        var blockedOutput = new List<string>();
        var allowedOutput = new List<string>();
        var sender = Connect(hub, 42, "sender-token", senderOutput);
        var blocked = Connect(hub, 77, "blocked-token", blockedOutput);
        var allowed = Connect(hub, 88, "allowed-token", allowedOutput);
        sender.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Sender'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        blocked.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Blocked'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        allowed.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Allowed'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        sender.OnStanza(Parse("<message type='groupchat' to='corp_100@conference.chat.example'><body>message to members</body></message>"));

        Assert.DoesNotContain(blockedOutput, item => item.Contains("<body>message to members</body>", StringComparison.Ordinal));
        Assert.Contains(allowedOutput, item => item.Contains("<body>message to members</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void Groupchat_rejects_oversized_bodies_and_enforces_the_per_character_cadence()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "sender-token", 100, 200, 300));
        sessions.Add(Character(77, "recipient-token", 100, 200, 301));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var senderOutput = new List<string>();
        var recipientOutput = new List<string>();
        var sender = Connect(hub, 42, "sender-token", senderOutput);
        var recipient = Connect(hub, 77, "recipient-token", recipientOutput);
        sender.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Sender'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        recipient.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Recipient'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        var oversized = new string('x', 2049);
        sender.OnStanza(Parse($"<message type='groupchat' to='corp_100@conference.chat.example'><body>{oversized}</body></message>"));
        Assert.Contains(senderOutput, item => item.Contains("resource-constraint", StringComparison.Ordinal));
        Assert.DoesNotContain(recipientOutput, item => item.Contains(oversized, StringComparison.Ordinal));

        sender.OnStanza(Parse("<message type='groupchat' to='corp_100@conference.chat.example'><body>first</body></message>"));
        sender.OnStanza(Parse("<message id='rate-limited' type='groupchat' to='corp_100@conference.chat.example'><body>too soon</body></message>"));
        Assert.Contains(recipientOutput, item => item.Contains("<body>first</body>", StringComparison.Ordinal));
        Assert.DoesNotContain(recipientOutput, item => item.Contains("<body>too soon</body>", StringComparison.Ordinal));
        var error = Parse(Assert.Single(senderOutput, item => item.Contains("id='rate-limited'", StringComparison.Ordinal))).Child("error");
        Assert.Equal("500", error?.Attribute("code"));
        Assert.NotNull(error?.Child("resource-constraint"));
        Assert.Equal("Rate limited", error?.Child("text")?.Text);
    }

    [Fact]
    public void Fleet_subject_is_sent_when_both_chat_and_fleet_state_are_ready()
    {
        var sessions = new ConnectedSessions();
        var pilot = Character(42, "fleet-token", 100, 200, 0);
        sessions.Add(pilot);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var output = new List<string>();
        var connection = Connect(hub, 42, "fleet-token", output);
        const string fleetSubject = "from='fleet_300@conference.chat.example/admin'";

        pilot.Change(("fleetid", new PyLong(300)));
        Assert.DoesNotContain(output, item => item.Contains(fleetSubject, StringComparison.Ordinal));
        hub.MarkFleetChatReady(pilot, 300);
        Assert.Single(output, item => item.Contains(fleetSubject, StringComparison.Ordinal)
            && item.Contains("<subject></subject>", StringComparison.Ordinal));

        connection.OnClosed();
        output.Clear();
        var reconnected = Connect(hub, 42, "fleet-token", output);
        reconnected.OnStanza(Parse("<presence to='fleet_300@conference.chat.example/42'/>"));
        Assert.Single(output, item => item.Contains(fleetSubject, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData('x')]
    [InlineData('\u6f22')]
    public async Task Alliance_motd_accepts_the_client_character_limit_and_sends_it_on_join(char letter)
    {
        var sessions = new ConnectedSessions();
        var director = Character(42, "director-token", 100, 200, 0);
        director.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.Director));
        sessions.Add(director);
        sessions.Add(Character(77, "member-token", 101, 200, 0));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        const string room = "alliance_200";
        var motd = new string(letter, 4000);
        Assert.True(await hub.SetOrganizationMotdAsync(director, room, motd, CancellationToken.None));
        Assert.False(await hub.SetOrganizationMotdAsync(director, room, motd + letter, CancellationToken.None));
        var output = new List<string>();
        var member = Connect(hub, 77, "member-token", output);
        member.OnStanza(Parse("<presence to='alliance_200@conference.chat.example/77'/>"));
        Assert.Equal(motd, Parse(Assert.Single(output, item => item.Contains("<subject>", StringComparison.Ordinal))).Child("subject")?.Text);
    }

    [Fact]
    public void Moving_to_a_corporation_without_a_motd_clears_the_subject()
    {
        var sessions = new ConnectedSessions();
        var pilot = Character(42, "pilot-token", 100, 200, 0);
        pilot.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.Director));
        sessions.Add(pilot);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        Assert.True(hub.SetOrganizationMotd(pilot, "corp_100", "Old notice"));
        var output = new List<string>();
        var connection = Connect(hub, 42, "pilot-token", output);
        connection.OnStanza(Parse("<presence to='corp_100@conference.chat.example/42'/>"));
        Assert.Contains(output, item => item.Contains("<subject>Old notice</subject>", StringComparison.Ordinal));
        output.Clear();

        pilot.Change(("corpid", new PyLong(101)));

        Assert.Single(output, item => item.Contains("from='corp_101@conference.chat.example/admin'", StringComparison.Ordinal)
            && item.Contains("<subject></subject>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Corporation_alliance_and_fleet_rooms_follow_live_session_membership()
    {
        var sessions = new ConnectedSessions();
        var firstSession = Character(42, "first-token", 100, 200, 300);
        var secondSession = Character(77, "second-token", 100, 201, 301);
        var thirdSession = Character(78, "third-token", 101, 200, 302);
        sessions.Add(firstSession);
        sessions.Add(secondSession);
        sessions.Add(thirdSession);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var thirdOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var second = Connect(hub, 77, "second-token", secondOutput);
        var third = Connect(hub, 78, "third-token", thirdOutput);

        first.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        second.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Beta'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        third.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Gamma'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        Assert.Single(thirdOutput, item => item.Contains("code='407'", StringComparison.Ordinal));

        first.OnStanza(Parse("<presence to='alliance_200@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        third.OnStanza(Parse("<presence to='alliance_200@conference.chat.example/Gamma'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        first.OnStanza(Parse("<presence to='fleet_300@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        third.OnStanza(Parse("<presence to='fleet_300@conference.chat.example/Gamma'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        Assert.Equal(2, thirdOutput.Count(item => item.Contains("code='407'", StringComparison.Ordinal)));

        first.OnStanza(Parse("<message type='groupchat' to='corp_100@conference.chat.example'><body>corp</body></message>"));
        Assert.Contains(secondOutput, item => item.Contains("<body>corp</body>", StringComparison.Ordinal));
        await Task.Delay(TimeSpan.FromMilliseconds(800));
        first.OnStanza(Parse("<message type='groupchat' to='alliance_200@conference.chat.example'><body>alliance</body></message>"));
        Assert.Contains(thirdOutput, item => item.Contains("<body>alliance</body>", StringComparison.Ordinal));

        firstSession.Set("corpid", new PyLong(101));
        firstSession.Set("allianceid", new PyLong(201));
        firstSession.Set("fleetid", new PyLong(301));
        var service = new XmppChatMgrService(hub);
        var call = new ServiceCall { Method = "ResyncSystemChannelAccess", Args = [], Session = firstSession };
        service.ResyncSystemChannelAccess(call);
        Assert.Contains(secondOutput, item => item.Contains("type='unavailable'", StringComparison.Ordinal)
            && item.Contains("corp_100@conference.chat.example/42", StringComparison.Ordinal));
        Assert.Contains(thirdOutput, item => item.Contains("type='unavailable'", StringComparison.Ordinal)
            && item.Contains("alliance_200@conference.chat.example/42", StringComparison.Ordinal));
        first.OnStanza(Parse("<message type='groupchat' to='corp_100@conference.chat.example'><body>old corp</body></message>"));
        Assert.DoesNotContain(secondOutput, item => item.Contains("<body>old corp</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void Resync_from_a_replaced_session_does_not_remove_the_current_session_from_chat()
    {
        var sessions = new ConnectedSessions();
        var previous = Character(42, "previous-token", 100, 0, 0);
        sessions.Add(previous);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        sessions.Remove(previous);

        var current = Character(42, "current-token", 100, 0, 0);
        sessions.Add(current);
        var output = new List<string>();
        var connection = Connect(hub, 42, "current-token", output);
        connection.OnStanza(Parse("<presence to='corp_100@conference.chat.example/42'/>"));
        Assert.Contains(output, stanza => stanza.Contains("code='110'", StringComparison.Ordinal));
        output.Clear();

        var service = new XmppChatMgrService(hub);
        var reply = service.ResyncSystemChannelAccess(new ServiceCall
        {
            Method = "ResyncSystemChannelAccess", Args = [], Session = previous,
        });

        Assert.Empty(Assert.IsType<PyList>(reply).Items);
        Assert.Empty(output);
        connection.OnStanza(Parse("<message type='groupchat' to='corp_100@conference.chat.example'><body>Still joined</body></message>"));
        Assert.Contains(output, stanza => stanza.Contains("<body>Still joined</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void Faction_warfare_session_changes_move_live_xmpp_occupants_to_the_new_militia_channel()
    {
        var eventOrder = new List<string>();
        var sessions = new ConnectedSessions();
        var changingSession = Character(42, "changing-token", 100, 200, 300);
        changingSession.Sink = new DelegatePacketSink(_ => eventOrder.Add("session-change"));
        changingSession.Set("warfactionid", new PyLong(500_001));
        var formerMemberSession = Character(77, "former-token", 101, 201, 301);
        formerMemberSession.Set("warfactionid", new PyLong(500_001));
        var destinationMemberSession = Character(88, "destination-token", 102, 202, 302);
        destinationMemberSession.Set("warfactionid", new PyLong(500_002));
        sessions.Add(changingSession);
        sessions.Add(formerMemberSession);
        sessions.Add(destinationMemberSession);

        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var changingOutput = new List<string>();
        var formerMemberOutput = new List<string>();
        var destinationMemberOutput = new List<string>();
        var changing = Connect(hub, 42, "changing-token", changingOutput, _ => eventOrder.Add("xmpp-presence"));
        var formerMember = Connect(hub, 77, "former-token", formerMemberOutput);
        var destinationMember = Connect(hub, 88, "destination-token", destinationMemberOutput);

        changing.OnStanza(Parse("<presence to='faction_500001@conference.chat.example/Changing'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        formerMember.OnStanza(Parse("<presence to='faction_500001@conference.chat.example/Former'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        destinationMember.OnStanza(Parse("<presence to='faction_500002@conference.chat.example/Destination'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        eventOrder.Clear();
        changingSession.Change(("warfactionid", new PyLong(500_002)));

        Assert.Equal("session-change", eventOrder.First());
        Assert.True(eventOrder.IndexOf("session-change") < eventOrder.IndexOf("xmpp-presence"));
        Assert.Contains(changingOutput, item => item.Contains("from='faction_500001@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("type='unavailable'", StringComparison.Ordinal));
        Assert.Contains(formerMemberOutput, item => item.Contains("from='faction_500001@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("type='unavailable'", StringComparison.Ordinal));
        Assert.Contains(changingOutput, item => item.Contains("from='faction_500002@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("code='110'", StringComparison.Ordinal));
        Assert.Contains(destinationMemberOutput, item => item.Contains("from='faction_500002@conference.chat.example/42'", StringComparison.Ordinal));

        changing.OnStanza(Parse("<message type='groupchat' to='faction_500001@conference.chat.example'><body>stale militia</body></message>"));
        Assert.DoesNotContain(formerMemberOutput, item => item.Contains("<body>stale militia</body>", StringComparison.Ordinal));
        changing.OnStanza(Parse("<message type='groupchat' to='faction_500002@conference.chat.example'><body>new militia</body></message>"));
        Assert.Contains(destinationMemberOutput, item => item.Contains("<body>new militia</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void Muc_presence_and_user_data_iq_publish_client_roster_metadata()
    {
        var sessions = new ConnectedSessions();
        var pilot = Character(42, "pilot-token", 100, 200, 300);
        pilot.Set("role", new PyLong(1_048_576));
        pilot.Set("warfactionid", new PyLong(500_001));
        sessions.Add(pilot);

        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"), motdStore: null,
            readChatUserData: (characterId, _) => ValueTask.FromResult<CharMgrChatUserData?>(characterId switch
            {
                42 => new CharMgrChatUserData(42, "Pilot & One", 1376, true, 100, 200, 500_001),
                43 => new CharMgrChatUserData(43, "Offline Pilot", 1377, false, 101, 201, 0),
                _ => null,
            }));
        var output = new List<string>();
        var client = Connect(hub, 42, "pilot-token", output);
        client.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        var presence = Parse(output.Single(item => item.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("<presence", StringComparison.Ordinal)));
        var presenceData = Assert.IsType<XmppElement>(presence.Child("eve_user_data"));
        Assert.Equal("[42,\"Pilot & One\",1376,true,null]", presenceData.Attribute("info"));
        Assert.Equal("100", presenceData.Attribute("corpid"));
        Assert.Equal("1048576", presenceData.Attribute("role"));
        Assert.Equal("500001", presenceData.Attribute("warfactionid"));
        Assert.Equal("200", presenceData.Attribute("allianceid"));
        Assert.Equal("42@chat.example/client-42", presence.Child("x")?.Child("item")?.Attribute("jid"));

        client.OnStanza(Parse("<iq type='get' id='userdata' to='chat.example'><query xmlns='urn:xmpp:eve_user_data' jid='43@chat.example'/></iq>"));
        var response = Parse(output.Single(item => item.Contains("id='userdata'", StringComparison.Ordinal)));
        Assert.Equal("result", response.Attribute("type"));
        var query = Assert.IsType<XmppElement>(response.Child("query"));
        Assert.Equal("urn:xmpp:eve_user_data", query.Attribute("xmlns"));
        Assert.Equal("43@chat.example", query.Attribute("jid"));
        var iqData = Assert.IsType<XmppElement>(query.Child("eve_user_data"));
        Assert.Equal("[43,\"Offline Pilot\",1377,false,null]", iqData.Attribute("info"));
        Assert.Equal("101", iqData.Attribute("corpid"));
        Assert.Equal("0", iqData.Attribute("role"));
        Assert.Equal("None", iqData.Attribute("warfactionid"));
        Assert.Equal("201", iqData.Attribute("allianceid"));
    }

    [Fact]
    public void Chat_role_session_changes_refresh_each_occupied_room_presence()
    {
        var sessions = new ConnectedSessions();
        var pilotSession = Character(42, "pilot-token", 100, 200, 300);
        pilotSession.Set("characterName", new PyStr("Pilot"));
        pilotSession.Set("role", new PyLong(1));
        var observerSession = Character(77, "observer-token", 100, 201, 301);
        observerSession.Set("characterName", new PyStr("Observer"));
        sessions.Add(pilotSession);
        sessions.Add(observerSession);

        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var pilotOutput = new List<string>();
        var observerOutput = new List<string>();
        var pilot = Connect(hub, 42, "pilot-token", pilotOutput);
        var observer = Connect(hub, 77, "observer-token", observerOutput);
        pilot.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        observer.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Observer'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        pilotSession.Change(("role", new PyLong(2)));

        Assert.DoesNotContain(pilotOutput, item => item.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("type='unavailable'", StringComparison.Ordinal));
        Assert.DoesNotContain(observerOutput, item => item.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("type='unavailable'", StringComparison.Ordinal));
        Assert.Contains(pilotOutput, item => item.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("role='2'", StringComparison.Ordinal));
        Assert.Contains(observerOutput, item => item.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("role='2'", StringComparison.Ordinal));
    }

    [Fact]
    public void Chat_role_session_changes_refresh_an_invisible_occupants_own_roster()
    {
        var sessions = new ConnectedSessions();
        var pilotSession = Character(42, "pilot-token", 100, 200, 300);
        pilotSession.Set("characterName", new PyStr("Pilot"));
        pilotSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.ChtInvisible));
        pilotSession.Set("role", new PyLong(1));
        var observerSession = Character(77, "observer-token", 100, 201, 301);
        observerSession.Set("characterName", new PyStr("Observer"));
        sessions.Add(pilotSession);
        sessions.Add(observerSession);

        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var pilotOutput = new List<string>();
        var observerOutput = new List<string>();
        var pilot = Connect(hub, 42, "pilot-token", pilotOutput);
        var observer = Connect(hub, 77, "observer-token", observerOutput);
        observer.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Observer'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        pilot.OnStanza(Parse("<presence to='corp_100@conference.chat.example/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        pilotOutput.Clear();
        observerOutput.Clear();

        pilotSession.Change(("role", new PyLong(2)));

        Assert.DoesNotContain(pilotOutput, item => item.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("type='unavailable'", StringComparison.Ordinal));
        Assert.Contains(pilotOutput, item => item.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal)
            && item.Contains("role='2'", StringComparison.Ordinal));
        Assert.DoesNotContain(observerOutput, item => item.Contains("from='corp_100@conference.chat.example/42'", StringComparison.Ordinal));
    }

    private static ClientSession Character(long characterId, string token, long corporationId, long allianceId, long fleetId)
    {
        var session = new ClientSession { CharacterId = characterId };
        session.Set("chatAuthenticationToken", new PyStr(token));
        session.Set("solarsystemid2", new PyLong(30_000_001));
        session.Set("corpid", new PyLong(corporationId));
        session.Set("allianceid", new PyLong(allianceId));
        session.Set("fleetid", new PyLong(fleetId));
        return session;
    }

    private static XmppClientSession Connect(XmppChatHub hub, long characterId, string token, List<string> output, Action<string>? onSend = null)
    {
        var client = new XmppClientSession(hub, stanza =>
        {
            output.Add(stanza);
            onSend?.Invoke(stanza);
        }, _ => { });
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

    private sealed class DelegatePacketSink(Action<PyValue> send) : IPacketSink
    {
        public void Send(PyValue packet) => send(packet);
    }
}
