using System.Text;
using Eve.Marshal;
using Eve.Services;
using Eve.Host.Xmpp;
using Xunit;

namespace Eve.Host.Tests;

public sealed class XmppLocalRoomTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(32)]
    public void Local_membership_uses_one_snapshot_and_addresses_each_observer(int count)
    {
        const string room = "local_30000142";
        var sessions = new ConnectedSessions();
        var entrant = Character(42, "token", 30_000_142);
        entrant.Set("characterName", new PyStr("42"));
        entrant.Set("corpid", new PyLong(901));
        sessions.Add(entrant);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var received = new List<(long Id, string Stanza)>();
        for (var i = 0; i < count; i++)
        {
            var id = 100L + i;
            sessions.Add(Character(id, "token", 30_000_142));
            var observer = hub.Bind(id, "observer", stanza =>
            {
                if (!stanza.StartsWith("<presence ", StringComparison.Ordinal) ||
                    !stanza.Contains("chat.example/42'", StringComparison.Ordinal)) return;
                received.Add((id, stanza));
                // A change during delivery belongs to the next presence.
                entrant.Set("corpid", new PyLong(902));
            }, () => { })!;
            Assert.True(hub.TryJoinRoom(observer, room, id.ToString(), "", out _));
        }
        var link = hub.Bind(42, "entrant", _ => { }, () => { })!;
        Assert.True(hub.TryJoinRoom(link, room, "42", "", out _));
        Assert.Equal(count, received.Count);
        Assert.All(received, entry =>
        {
            Assert.Contains($"to='{entry.Id}@chat.example/observer'", entry.Stanza);
            Assert.Contains("corpid='901'", entry.Stanza);
            Assert.DoesNotContain("code='110'", entry.Stanza);
        });
        received.Clear();
        hub.LeaveRoom(link, room);
        Assert.Equal(count, received.Count);
        Assert.All(received, entry =>
        {
            Assert.Contains("type='unavailable'", entry.Stanza);
            Assert.Contains("corpid='902'", entry.Stanza);
        });
    }

    [Fact]
    public void Muc_admin_member_queries_return_live_members_and_server_roles()
    {
        const long systemId = 30_000_142;
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "pilot-token", systemId));
        var administratorSession = Character(43, "admin-token", systemId);
        administratorSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.ChatAdministrator));
        sessions.Add(administratorSession);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var pilotOutput = new List<string>();
        var pilot = Connect(hub, 42, "pilot-token", pilotOutput);
        var adminOutput = new List<string>();
        var administrator = Connect(hub, 43, "admin-token", adminOutput);
        const string room = "local_30000142@conference.chat.example";

        pilot.OnStanza(Parse($"<presence to='{room}/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        administrator.OnStanza(Parse($"<presence to='{room}/Admin'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        administrator.OnStanza(Parse("<iq id='members' type='get' to='local_30000142@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item affiliation='member'/></query></iq>"));
        administrator.OnStanza(Parse("<iq id='admins' type='get' to='local_30000142@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item affiliation='admin'/></query></iq>"));

        Assert.Contains(adminOutput, item => item.Contains("id='members'", StringComparison.Ordinal)
            && item.Contains("jid='42@chat.example' affiliation='member' role='participant'", StringComparison.Ordinal));
        Assert.Contains(adminOutput, item => item.Contains("id='admins'", StringComparison.Ordinal)
            && item.Contains("jid='43@chat.example' affiliation='admin' role='moderator'", StringComparison.Ordinal));
        pilot.OnStanza(Parse("<iq id='denied' type='get' to='local_30000142@conference.chat.example'><query xmlns='http://jabber.org/protocol/muc#admin'><item affiliation='admin'/></query></iq>"));
        Assert.Contains(pilotOutput, item => item.Contains("id='denied'", StringComparison.Ordinal)
            && item.Contains("type='error'", StringComparison.Ordinal)
            && item.Contains("feature-not-implemented", StringComparison.Ordinal));
    }

    [Fact]
    public void Public_help_rooms_accept_group_messages()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "pilot-token", 30_000_142));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var output = new List<string>();
        var client = Connect(hub, 42, "pilot-token", output);
        const string room = "system_263238_263262";

        client.OnStanza(Parse($"<presence to='{room}@conference.chat.example/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        client.OnStanza(Parse($"<message type='groupchat' to='{room}@conference.chat.example'><body>help room check</body></message>"));

        Assert.Contains(output, item => item.Contains("help room check", StringComparison.Ordinal));
    }

    [Fact]
    public void Discovery_by_name_returns_only_matching_rooms_and_keeps_the_personal_list()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "token", 30_000_142));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var output = new List<string>();
        var client = Connect(hub, 42, "token", output);

        XmppElement Discover(string node)
        {
            client.OnStanza(Parse($"<iq id='discover' type='get' to='conference.chat.example'><query xmlns='http://jabber.org/protocol/disco#items' node='{node}'/></iq>"));
            return Assert.IsType<XmppElement>(Parse(output[^1]).Child("query"));
        }

        Assert.Empty(Discover("byname/Unlisted room").Children);
        Assert.Equal("English Help", Assert.Single(Discover("byname/english help").Children).Attribute("name"));
        Assert.Contains(Discover("forme").Children, item => item.Attribute("jid") == "local_30000142@conference.chat.example");
    }

    [Fact]
    public void Room_info_counts_only_discoverable_occupants()
    {
        const long systemId = 31_000_142;
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token", systemId));
        sessions.Add(Character(43, "second-token", systemId));
        var hiddenSession = Character(44, "hidden-token", systemId);
        hiddenSession.Set("accountRole", new PyLong(GameMasterRoles.ChtInvisible));
        sessions.Add(hiddenSession);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var output = new List<string>();
        var first = Connect(hub, 42, "first-token", output);
        var second = Connect(hub, 43, "second-token", []);
        var hidden = Connect(hub, 44, "hidden-token", []);
        const string room = "wormhole_31000142@conference.chat.example";

        first.OnStanza(Parse($"<presence to='{room}/42'/>"));
        second.OnStanza(Parse($"<presence to='{room}/43'/>"));
        hidden.OnStanza(Parse($"<presence to='{room}/44'/>"));
        second.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>visible speaker</body></message>"));
        hidden.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>invisible speaker</body></message>"));
        first.OnStanza(Parse($"<iq id='info' type='get' to='{room}'><query xmlns='http://jabber.org/protocol/disco#info'/></iq>"));

        var query = Assert.IsType<XmppElement>(Parse(output[^1]).Child("query"));
        var field = Assert.Single(Assert.IsType<XmppElement>(query.Child("x")).Children,
            item => item.Attribute("var") == "muc#roominfo_occupants");
        Assert.Equal("1", field.Child("value")?.Text);
    }

    [Fact]
    public void Requested_history_replays_missed_messages_in_order_without_repeating_delivered_or_blocked_messages()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token", 30_000_142));
        sessions.Add(Character(43, "second-token", 30_000_142));
        sessions.Add(Character(44, "third-token", 30_000_142));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"),
            (id, _) => ValueTask.FromResult<IReadOnlyList<long>>(id == 42 ? [44] : []));
        var output = new List<string>();
        var first = Connect(hub, 42, "first-token", output);
        var second = Connect(hub, 43, "second-token", []);
        var third = Connect(hub, 44, "third-token", []);
        const string room = "system_263238_263262@conference.chat.example";

        first.OnStanza(Parse($"<presence to='{room}/42'/>"));
        second.OnStanza(Parse($"<presence to='{room}/43'/>"));
        third.OnStanza(Parse($"<presence to='{room}/44'/>"));
        first.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>already received</body></message>"));
        first.OnClosed();
        output.Clear();
        second.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>missed &amp; recovered</body></message>"));
        third.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>blocked</body></message>"));
        second.OnClosed();
        second = Connect(hub, 43, "second-token", []);
        second.OnStanza(Parse($"<presence to='{room}/43'/>"));
        second.OnStanza(Parse($"<message to='{room}' type='groupchat'><body>also missed</body></message>"));
        first = Connect(hub, 42, "first-token", output);
        var rejoin = Parse($"<presence id='rejoin' to='{room}/42'><x xmlns='http://jabber.org/protocol/muc'><history seconds='60'/></x></presence>");
        first.OnStanza(rejoin);
        first.OnStanza(rejoin);

        Assert.Equal(new[] { "missed & recovered", "also missed" }, output.Select(Parse)
            .Where(stanza => stanza.Child("body") is not null).Select(stanza => stanza.Child("body")!.Text));
    }

    [Fact]
    public void Room_fanout_reads_blocks_once_and_preserves_character_and_organization_blocks()
    {
        var sessions = new ConnectedSessions();
        var sender = Character(42, "sender-token", 30_000_142);
        sender.Set("corpid", new PyLong(9001));
        sender.Set("allianceid", new PyLong(9002));
        sessions.Add(sender);
        for (var id = 43; id <= 46; id++)
            sessions.Add(Character(id, "recipient-token", 30_000_142));
        var reads = new List<long[]>();
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"), motdStore: null,
            readRoomBlocks: (ids, _) =>
            {
                reads.Add(ids.ToArray());
                return ValueTask.FromResult<IReadOnlyDictionary<long, IReadOnlyList<long>>>(
                    new Dictionary<long, IReadOnlyList<long>> { [43] = [42], [44] = [9001], [45] = [9002] });
            });
        const string room = "system_263238_263262@conference.chat.example";
        var senderOutput = new List<string>();
        var client = Connect(hub, 42, "sender-token", senderOutput);
        client.OnStanza(Parse($"<presence to='{room}/42'/>"));
        var outputs = new Dictionary<int, List<string>>();
        for (var id = 43; id <= 46; id++)
        {
            outputs[id] = [];
            Connect(hub, id, "recipient-token", outputs[id]).OnStanza(Parse($"<presence to='{room}/{id}'/>"));
        }

        client.OnStanza(Parse($"<message id='send' type='groupchat' to='{room}'><body>room fanout</body></message>"));

        Assert.Equal(new long[] { 43, 44, 45, 46 }, Assert.Single(reads).Order());
        Assert.Contains(senderOutput, item => item.Contains("id='send'", StringComparison.Ordinal) && item.Contains("<body>room fanout", StringComparison.Ordinal));
        for (var id = 43; id <= 45; id++)
            Assert.DoesNotContain(outputs[id], item => item.Contains("<body>room fanout", StringComparison.Ordinal));
        Assert.Contains(outputs[46], item => item.Contains("<body>room fanout", StringComparison.Ordinal));
    }

    [Fact]
    public void Active_characters_in_one_system_discover_join_and_exchange_local_messages()
    {
        const long systemId = 30_000_142;
        var sessions = new ConnectedSessions();
        var firstSession = Character(42, "first-token", systemId);
        var secondSession = Character(43, "second-token", systemId);
        sessions.Add(firstSession);
        sessions.Add(secondSession);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var second = Connect(hub, 43, "second-token", secondOutput);

        first.OnStanza(Parse("<iq id='items' type='get' to='conference.chat.example'><query xmlns='http://jabber.org/protocol/disco#items'/></iq>"));
        Assert.Contains(firstOutput, item => item.Contains("local_30000142@conference.chat.example", StringComparison.Ordinal));

        first.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        second.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/Beta'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        Assert.Contains(secondOutput, item => item.Contains("local_30000142@conference.chat.example/42", StringComparison.Ordinal));
        Assert.Contains(firstOutput, item => item.Contains("local_30000142@conference.chat.example/43", StringComparison.Ordinal));

        first.OnStanza(Parse("<message type='groupchat' to='local_30000142@conference.chat.example'><body>Hello &amp; welcome</body></message>"));
        Assert.Contains(secondOutput, item => item.Contains("type='groupchat'", StringComparison.Ordinal)
            && item.Contains("Hello &amp; welcome", StringComparison.Ordinal));
    }

    [Fact]
    public void Local_room_join_is_rejected_when_session_is_in_another_system()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "token", 30_000_142));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var output = new List<string>();
        var client = Connect(hub, 42, "token", output);

        var beforeInitialPresence = output.Count;
        client.OnStanza(Parse("<presence><show/></presence>"));
        var availability = Parse(output[beforeInitialPresence]);
        Assert.Equal("presence", availability.Name);
        Assert.Equal("42@chat.example/client-42", availability.Attribute("from"));
        Assert.Equal(availability.Attribute("from"), availability.Attribute("to"));

        client.OnStanza(Parse("<presence from='42@chat.example/r' to='local_30000143@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        var rejection = Parse(Assert.Single(output, item => item.Contains("type='error'", StringComparison.Ordinal)
            && item.Contains("from='local_30000143@conference.chat.example/Alpha'", StringComparison.Ordinal)));
        var error = Assert.IsType<XmppElement>(rejection.Child("error"));
        Assert.Equal("403", error.Attribute("code"));
        Assert.NotNull(error.Child("forbidden"));
        Assert.Null(error.Child("not-authorized"));
    }

    [Theory]
    [InlineData("login")]
    [InlineData("jump")]
    [InlineData("restart")]
    [InlineData("replacement")]
    public void Current_local_accepts_messages_without_an_explicit_join(string scenario)
    {
        var sessions = new ConnectedSessions();
        var session = Character(42, "token", 30_000_142);
        session.UserId = 17;
        session.Set("stationid", new PyInt(60_000_001));
        sessions.AddExclusive(session);
        var settings = new XmppChatSettings("chat.example", "127.0.0.1");
        var hub = new XmppChatHub(sessions, settings);
        var output = new List<string>();
        var client = Connect(hub, 42, "token", output);
        client.OnStanza(Parse("<presence/>"));

        var system = 30_000_142;
        if (scenario == "jump")
        {
            system = 30_000_143;
            session.Change(("solarsystemid2", new PyInt(system)), ("stationid", PyNone.Instance),
                ("solarsystemid", new PyInt(system)));
        }
        if (scenario == "restart")
        {
            client.OnClosed();
            hub = new XmppChatHub(sessions, settings);
            client = Connect(hub, 42, "token", output);
        }
        if (scenario == "replacement")
        {
            var replacement = Character(42, "new-token", system);
            replacement.UserId = 17;
            Assert.Same(session, sessions.AddExclusive(replacement));
            client = Connect(hub, 42, "new-token", output);
        }

        client.OnStanza(Parse($"<message id='hello' type='groupchat' to='local_{system}@conference.chat.example'><body>hello</body></message>"));
        var response = Parse(Assert.Single(output, stanza => stanza.Contains("id='hello'", StringComparison.Ordinal)));
        Assert.Equal("groupchat", response.Attribute("type"));
        Assert.Equal("hello", response.Child("body")?.Text);
    }

    [Fact]
    public void Local_membership_moves_on_jump_and_removes_departed_members()
    {
        var sessions = new ConnectedSessions();
        var moving = Character(42, "moving-token", 30_000_142);
        sessions.Add(moving);
        sessions.Add(Character(77, "old-token", 30_000_142));
        sessions.Add(Character(88, "new-token", 30_000_143));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var movingOutput = new List<string>();
        var oldOutput = new List<string>();
        var newOutput = new List<string>();
        var mover = Connect(hub, 42, "moving-token", movingOutput);
        var oldNeighbor = Connect(hub, 77, "old-token", oldOutput);
        var newNeighbor = Connect(hub, 88, "new-token", newOutput);
        mover.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/42'/>"));
        oldNeighbor.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/77'/>"));
        newNeighbor.OnStanza(Parse("<presence to='local_30000143@conference.chat.example/88'/>"));
        movingOutput.Clear();
        oldOutput.Clear();
        newOutput.Clear();

        moving.Change(("solarsystemid2", new PyInt(30_000_143)));

        Assert.Contains(oldOutput, stanza => stanza.Contains("{\"cmd\":\"leave\",\"charid\":42}", StringComparison.Ordinal));
        Assert.Contains(movingOutput, stanza => stanza.Contains("local_30000143@conference.chat.example/88", StringComparison.Ordinal));
        mover.OnStanza(Parse("<message type='groupchat' to='local_30000143@conference.chat.example'><body>after jump</body></message>"));
        Assert.Contains(newOutput, stanza => stanza.Contains("<body>after jump</body>", StringComparison.Ordinal));
        Assert.DoesNotContain(oldOutput, stanza => stanza.Contains("<body>after jump</body>", StringComparison.Ordinal));

        mover.OnClosed();
        Assert.Contains(newOutput, stanza => stanza.Contains("{\"cmd\":\"leave\",\"charid\":42}", StringComparison.Ordinal));
    }

    [Fact]
    public void Rejoining_the_previous_local_after_a_system_change_does_not_request_a_password()
    {
        var sessions = new ConnectedSessions();
        var session = Character(42, "token", 30_000_142);
        session.Set("accountRole", new PyLong(GameMasterRoles.ChatAdministrator));
        sessions.Add(session);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var output = new List<string>();
        var client = Connect(hub, 42, "token", output);
        client.OnStanza(Parse("<presence id='initial' to='local_30000142@conference.chat.example/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        Assert.Contains(output, stanza => stanza.Contains("id='initial'", StringComparison.Ordinal)
            && stanza.Contains("status code='110'", StringComparison.Ordinal));

        session.Set("solarsystemid2", new PyInt(30_000_143));
        client.OnStanza(Parse("<presence id='retry' to='local_30000142@conference.chat.example/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        var response = Parse(Assert.Single(output, stanza => stanza.Contains("id='retry'", StringComparison.Ordinal)));
        Assert.Equal("error", response.Attribute("type"));
        Assert.Equal("403", response.Child("error")?.Attribute("code"));

        client.OnStanza(Parse("<presence id='current' to='local_30000143@conference.chat.example/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        Assert.Contains(output, stanza => stanza.Contains("id='current'", StringComparison.Ordinal)
            && stanza.Contains("status code='110'", StringComparison.Ordinal));
    }

    [Fact]
    public void Reconnected_session_starts_a_fresh_room_message_budget()
    {
        const long systemId = 30_000_142;
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token", systemId));
        sessions.Add(Character(43, "second-token", systemId));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var second = Connect(hub, 43, "second-token", secondOutput);
        first.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        second.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/Beta'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        first.OnStanza(Parse("<message type='groupchat' to='local_30000142@conference.chat.example'><body>before reconnect</body></message>"));
        Assert.Contains(secondOutput, item => item.Contains("before reconnect", StringComparison.Ordinal));

        first.OnClosed();
        firstOutput.Clear();
        first = Connect(hub, 42, "first-token", firstOutput);
        first.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/Alpha'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        first.OnStanza(Parse("<message type='groupchat' to='local_30000142@conference.chat.example'><body>after reconnect</body></message>"));

        Assert.Contains(secondOutput, item => item.Contains("after reconnect", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(31_000_142L)]
    [InlineData(30_100_000L)]
    public void Delayed_local_hides_silent_occupants_until_they_speak(long systemId)
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "first-token", systemId));
        sessions.Add(Character(43, "second-token", systemId));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var firstOutput = new List<string>();
        var secondOutput = new List<string>();
        var first = Connect(hub, 42, "first-token", firstOutput);
        var second = Connect(hub, 43, "second-token", secondOutput);

        Assert.Contains($"wormhole_{systemId}", hub.ResyncChannels(sessions.Snapshot().First()));
        var room = $"wormhole_{systemId}@conference.chat.example";
        first.OnStanza(Parse($"<presence to='{room}/42'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        second.OnStanza(Parse($"<presence to='{room}/43'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        Assert.Contains(firstOutput, item => item.Contains($"from='{room}/42'", StringComparison.Ordinal));
        Assert.DoesNotContain(secondOutput, item => item.Contains($"from='{room}/42'", StringComparison.Ordinal));

        first.OnStanza(Parse($"<message type='groupchat' to='{room}'><body>Present</body></message>"));
        Assert.Contains(secondOutput, item => item.Contains($"from='{room}/42'", StringComparison.Ordinal)
            && item.Contains("<presence", StringComparison.Ordinal));
        Assert.Contains(secondOutput, item => item.Contains("<body>Present</body>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Xmpp_delayed_speaker_expires_for_existing_and_late_occupants()
    {
        const int systemId = 31_000_123;
        const string room = "wormhole_31000123";
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "speaker-token", systemId));
        sessions.Add(Character(77, "observer-token", systemId));
        sessions.Add(Character(88, "late-token", systemId));
        var now = 1_000_000L;
        var due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (_, token) => due.Task.WaitAsync(token));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"), motdStore: null,
            localTimers: timers, nowMs: () => Interlocked.Read(ref now));
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var speaker = hub.Bind(42, "speaker", _ => { }, () => { })!;
        var observer = hub.Bind(77, "observer", stanza =>
        {
            if (stanza.Contains("type='unavailable'", StringComparison.Ordinal)
                && stanza.Contains($"{room}@conference.chat.example/42", StringComparison.Ordinal))
                expired.TrySetResult();
        }, () => { })!;
        Assert.True(hub.TryJoinRoom(speaker, room, "42", "", out _));
        Assert.True(hub.TryJoinRoom(observer, room, "77", "", out _));
        Assert.Equal(XmppChatHub.RoomMessageResult.Sent,
            (await hub.SendRoomMessageAsync(speaker, room, "delayed local", null, CancellationToken.None)).Result);

        Interlocked.Add(ref now, 900_000);
        due.SetResult();
        await expired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var late = hub.Bind(88, "late", _ => { }, () => { })!;
        Assert.True(hub.TryJoinRoom(late, room, "88", "", out var occupants));
        Assert.Empty(occupants);
    }

    [Fact]
    public void A_command_is_answered_below_the_line_of_the_player_and_nobody_else_hears_it()
    {
        const string room = "local_30000142@conference.chat.example";
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "pilot-token", 30_000_142));
        sessions.Add(Character(43, "other-token", 30_000_142));
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"))
        {
            TryCommand = (_, character, text, reply) =>
            {
                if (text != "!top 5")
                    return false;
                reply($"First & \"best\"\n<b>{character}</b>");
                return true;
            },
        };
        var pilotOutput = new List<string>();
        var otherOutput = new List<string>();
        var pilot = Connect(hub, 42, "pilot-token", pilotOutput);
        var other = Connect(hub, 43, "other-token", otherOutput);
        pilot.OnStanza(Parse($"<presence to='{room}/42'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        other.OnStanza(Parse($"<presence to='{room}/43'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        pilotOutput.Clear();
        otherOutput.Clear();

        pilot.OnStanza(Parse($"<message id='m1' type='groupchat' to='{room}'><body>!top 5</body></message>"));

        Assert.Equal(2, pilotOutput.Count);
        Assert.Contains($"from='{room}/42'", pilotOutput[0]);
        Assert.Contains("id='m1'", pilotOutput[0]);
        var answer = Parse(pilotOutput[1]);
        Assert.Equal($"{room}/admin", answer.Attribute("from"));
        using var command = System.Text.Json.JsonDocument.Parse(answer.Children.Single(child => child.Name == "body").Text);
        Assert.Equal("speak", command.RootElement.GetProperty("cmd").GetString());
        Assert.Equal(1, command.RootElement.GetProperty("charid").GetInt32());
        Assert.Equal("First & \"best\"<br><b>42</b>", command.RootElement.GetProperty("messageText").GetString());
        Assert.Empty(otherOutput);

        other.OnStanza(Parse($"<message id='m2' type='groupchat' to='{room}'><body>!wow</body></message>"));
        Assert.Contains(pilotOutput, item => item.Contains("<body>!wow</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void Staff_and_invisible_presence_uses_server_account_roles()
    {
        const long systemId = 30_000_142;
        var sessions = new ConnectedSessions();
        sessions.Add(Character(42, "pilot-token", systemId));
        var staffSession = Character(43, "staff-token", systemId);
        staffSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.ChatAdministrator));
        sessions.Add(staffSession);
        var hiddenSession = Character(44, "hidden-token", systemId);
        hiddenSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.Gml | Eve.Services.GameMasterRoles.ChtInvisible));
        sessions.Add(hiddenSession);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var pilotOutput = new List<string>();
        var staffOutput = new List<string>();
        var hiddenOutput = new List<string>();
        var pilot = Connect(hub, 42, "pilot-token", pilotOutput);
        var staff = Connect(hub, 43, "staff-token", staffOutput);
        var hidden = Connect(hub, 44, "hidden-token", hiddenOutput);
        pilot.OnStanza(Parse(" <presence to='local_30000142@conference.chat.example/Pilot'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        staff.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/Staff'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));
        hidden.OnStanza(Parse("<presence to='local_30000142@conference.chat.example/Hidden'><x xmlns='http://jabber.org/protocol/muc'/></presence>"));

        Assert.Contains(pilotOutput, item => item.Contains("local_30000142@conference.chat.example/43", StringComparison.Ordinal)
            && item.Contains("affiliation='admin'", StringComparison.Ordinal) && item.Contains("role='moderator'", StringComparison.Ordinal));
        Assert.DoesNotContain(pilotOutput, item => item.Contains("local_30000142@conference.chat.example/44", StringComparison.Ordinal));
        Assert.Contains(hiddenOutput, item => item.Contains("local_30000142@conference.chat.example/44", StringComparison.Ordinal)
            && item.Contains("status code='110'", StringComparison.Ordinal));
    }

    [Fact]
    public void Local_membership_does_not_use_the_optional_room_limit()
    {
        var sessions = new ConnectedSessions();
        var session = Character(45, "many-rooms-token", 30_000_142);
        sessions.Add(session);
        var hub = new XmppChatHub(sessions, new XmppChatSettings("chat.example", "127.0.0.1"));
        var output = new List<string>();
        var client = Connect(hub, 45, "many-rooms-token", output);

        for (var index = 1; index <= 32; index++)
        {
            var room = hub.EnsureResourceWarsChannel(index);
            client.OnStanza(Parse($"<presence to='{room}@conference.chat.example/Pilot'/>"));
            Assert.Contains(output, item => item.Contains($"from='{room}@conference.chat.example/45'", StringComparison.Ordinal)
                && item.Contains("status code='110'", StringComparison.Ordinal));
        }

        client.OnStanza(Parse("<message id='local' type='groupchat' to='local_30000142@conference.chat.example'><body>hello</body></message>"));
        Assert.Equal("groupchat", Parse(Assert.Single(output, item => item.Contains("id='local'", StringComparison.Ordinal))).Attribute("type"));

        var excessRoom = hub.EnsureResourceWarsChannel(33);
        client.OnStanza(Parse($"<presence to='{excessRoom}@conference.chat.example/Pilot'/>"));
        var rejection = Parse(Assert.Single(output, item => item.Contains(
            $"from='{excessRoom}@conference.chat.example/Pilot'", StringComparison.Ordinal)));
        Assert.Equal("error", rejection.Attribute("type"));
        Assert.NotNull(rejection.Child("error")?.Child("resource-constraint"));
    }

    private static ClientSession Character(long characterId, string token, long systemId)
    {
        var session = new ClientSession { CharacterId = characterId };
        session.Set("chatAuthenticationToken", new PyStr(token));
        session.Set("solarsystemid2", new PyInt(systemId));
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
