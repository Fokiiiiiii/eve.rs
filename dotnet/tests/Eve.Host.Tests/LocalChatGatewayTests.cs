using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using Eve.Host.PublicGateway;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host.Tests;

public sealed class LocalChatGatewayTests
{
    private const string Prefix = "eve_public.chat.local.api.";
    private const string MembersRequest = Prefix + "GetMembershipListRequest";
    private const string MembersResponse = Prefix + "GetMembershipListResponse";
    private const string BroadcastRequest = Prefix + "BroadcastMessageRequest";
    private const string BroadcastResponse = Prefix + "BroadcastMessageResponse";
    private const string MessageNotice = Prefix + "MessageBroadcastNotice";
    private const string MembershipNotice = Prefix + "MembershipListNotice";

    [Fact]
    public async Task Local_entry_notices_wait_for_character_entry_commit()
    {
        var sessions = new ConnectedSessions();
        var notices = new NoticeHub();
        var observer = Session(1001, 2001, 30_000_001, 0);
        var entering = Session(0, 2002, 30_000_001, 0);
        var subscriber = notices.Subscribe(9001);
        subscriber.Character = 1001;
        _ = new LocalChatGateway(sessions, notices).Handlers();
        sessions.Add(observer);
        sessions.Add(entering);
        while (subscriber.Frames.Reader.TryRead(out _)) { }

        var before = entering.SnapshotAttributes();
        using (entering.DeferNotifications())
        {
            entering.Change(("charid", new PyLong(1002)));
            Assert.False(subscriber.Frames.Reader.TryRead(out _));
            entering.RestoreAttributes(before);
        }
        Assert.False(subscriber.Frames.Reader.TryRead(out _));

        using (var batch = entering.DeferNotifications())
        {
            entering.Change(("charid", new PyLong(1002)));
            Assert.False(subscriber.Frames.Reader.TryRead(out _));
            batch.Commit();
        }
        Assert.True(subscriber.Frames.Reader.TryRead(out var frame));
        Assert.Equal(Prefix + "JoinNotice", (await ReadNoticeAsync(new MemoryStream(frame))).Type);
    }

    [Fact]
    public void Broadcast_resuming_after_disconnect_does_not_keep_the_session_alive()
    {
        var sessions = new ConnectedSessions();
        var gateway = new LocalChatGateway(sessions, new NoticeHub());
        var disconnected = ResumeAfterDisconnect(gateway, sessions);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(disconnected.IsAlive);
        GC.KeepAlive(gateway);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ResumeAfterDisconnect(LocalChatGateway gateway, ConnectedSessions sessions)
    {
        var session = Session(1001, 2001, 3001, 0);
        sessions.Add(session);
        session.Close();
        sessions.Remove(session);
        // This is the next step of a broadcast that already resolved the old session.
        Assert.True(gateway.PermitMessage(session, DateTimeOffset.UtcNow));
        return new WeakReference(session);
    }

    [Fact]
    public void Notices_follow_stream_identity_changes_and_do_not_frame_payloads_for_absent_characters()
    {
        var hub = new NoticeHub();
        var first = hub.Subscribe(1);
        var second = hub.Subscribe(1);
        first.Character = second.Character = 10;
        Assert.True(hub.Publish(MessageNotice, [1], character: 10));
        Assert.True(first.Frames.Reader.TryRead(out var frame));
        Assert.True(second.Frames.Reader.TryRead(out var copy));
        Assert.Same(frame, copy);

        first.Character = 11;
        Assert.True(hub.Publish(MessageNotice, [2], character: 10));
        Assert.False(first.Frames.Reader.TryPeek(out _));
        Assert.True(second.Frames.Reader.TryRead(out _));
        second.Character = null;
        Assert.True(hub.Publish(MessageNotice, [3], character: 11));
        Assert.True(first.Frames.Reader.TryRead(out _));
        Assert.True(hub.Publish(MessageNotice, [4], account: 1));
        Assert.True(first.Frames.Reader.TryRead(out _));
        Assert.True(second.Frames.Reader.TryRead(out _));
        hub.Unsubscribe(first);
        first.Character = 10;
        second.Character = 12;

        var payload = new byte[64 * 1024];
        var before = GC.GetAllocatedBytesForCurrentThread();
        var published = hub.Publish(MessageNotice, payload, character: 10, account: 1);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.False(published);
        Assert.True(allocated < payload.Length);
        Assert.False(second.Frames.Reader.TryPeek(out _));
        Assert.False(hub.Publish(MessageNotice, [], character: 11));
    }

    [Fact]
    public async Task Local_delivery_uses_current_session_attributes_even_without_a_membership_event()
    {
        const long system = 31_000_007;
        var sessions = new ConnectedSessions();
        var listener = Session(12, 0, system + 1, 0);
        sessions.Add(listener);
        sessions.Add(Session(10, 0, system, 0));
        var hub = new NoticeHub();
        var gateway = new LocalChatGateway(sessions, hub).Handlers();
        var stream = hub.Subscribe(1);
        stream.Character = 12;
        var body = new ProtoWriter();
        body.String(1, "message");
        var request = Request(BroadcastRequest, 10, body.ToArray());

        Assert.Equal(200U, (await gateway[BroadcastRequest](request, CancellationToken.None)).StatusCode);
        Assert.False(stream.Frames.Reader.TryPeek(out _));
        listener.Set("solarsystemid2", new PyLong(system));
        Assert.Equal(200U, (await gateway[BroadcastRequest](request, CancellationToken.None)).StatusCode);
        Assert.True(stream.Frames.Reader.TryRead(out var frame));
        var notice = await ReadNoticeAsync(new MemoryStream(frame));
        Assert.Equal(MessageNotice, notice.Type);
        Assert.Equal(system, IdentifierValue(ProtoReader.Fields(notice.Payload).Single(field => field.Number == 2).Bytes));
        Assert.False(stream.Frames.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task K_space_lists_present_pilots_and_delivers_escaped_messages()
    {
        var sessions = new ConnectedSessions();
        var first = Session(1001, 2001, 3001, 0);
        var second = Session(1002, 2002, 3001, 0);
        sessions.Add(first);
        sessions.Add(second);
        var notices = new NoticeHub();
        var subscriber = notices.Subscribe(9001);
        subscriber.Character = 1002;
        var gateway = new LocalChatGateway(sessions, notices).Handlers();

        var list = await gateway[MembersRequest](Request(MembersRequest, 1002), CancellationToken.None);
        Assert.Equal(200U, list.StatusCode);
        Assert.Equal(MembersResponse, list.ResponseTypeName);
        Assert.Equal(new long[] { 1001, 1002 }, MemberIds(list.Payload));

        var body = new ProtoWriter();
        body.String(1, "<b>hello</b>");
        var sent = await gateway[BroadcastRequest](Request(BroadcastRequest, 1001, body.ToArray()), CancellationToken.None);
        Assert.Equal(200U, sent.StatusCode);
        Assert.Equal(BroadcastResponse, sent.ResponseTypeName);

        var frameText = "";
        while (!frameText.Contains("&lt;b&gt;hello&lt;/b&gt;", StringComparison.Ordinal))
        {
            var frame = await subscriber.Frames.Reader.ReadAsync();
            frameText = Encoding.UTF8.GetString(frame);
        }
        Assert.Contains(GatewayEnvelope.TypeUrlPrefix + MessageNotice, frameText);
    }

    [Theory]
    [InlineData(31_000_123L)]
    [InlineData(30_100_000L)]
    public void Delayed_local_silent_departure_does_not_publish_a_leave_notice(long systemId)
    {
        var sessions = new ConnectedSessions();
        var observer = Session(1001, 2001, systemId, 0);
        var silent = Session(1002, 2002, systemId, 0);
        sessions.Add(observer);
        sessions.Add(silent);
        var notices = new NoticeHub();
        var subscriber = notices.Subscribe(9001);
        subscriber.Character = 1001;
        _ = new LocalChatGateway(sessions, notices).Handlers();
        while (subscriber.Frames.Reader.TryRead(out _)) { }

        silent.Change(("solarsystemid2", new PyLong(31_000_124)));

        Assert.False(subscriber.Frames.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Closing_a_session_sends_only_a_leave_and_excludes_it_from_roster_reads()
    {
        var sessions = new ConnectedSessions();
        var notices = new NoticeHub();
        var observer = Session(1001, 2001, 30_000_001, 0);
        var leaving = Session(1002, 2002, 30_000_001, 0);
        var subscriber = notices.Subscribe(9001);
        subscriber.Character = 1001;
        var gateway = new LocalChatGateway(sessions, notices).Handlers();
        sessions.Add(observer);
        sessions.Add(leaving);
        leaving.Closed += () => sessions.Remove(leaving);
        while (subscriber.Frames.Reader.TryRead(out _)) { }

        leaving.Close();

        Assert.True(subscriber.Frames.Reader.TryRead(out var frame));
        var leave = await ReadNoticeAsync(new MemoryStream(frame));
        Assert.Equal(Prefix + "LeaveNotice", leave.Type);
        Assert.Equal(1002, IdentifierValue(ProtoReader.Fields(leave.Payload).Single(field => field.Number == 1).Bytes));
        Assert.False(subscriber.Frames.Reader.TryRead(out _));
        var result = await gateway[MembersRequest](Request(MembersRequest, 1001), CancellationToken.None);
        Assert.Equal(new long[] { 1001 }, MemberIds(result.Payload));
    }

    [Theory]
    [InlineData(31_000_123L)]
    [InlineData(30_100_000L)]
    public async Task Delayed_local_lists_only_speakers_and_leaving_removes_membership(long systemId)
    {
        var sessions = new ConnectedSessions();
        var first = Session(1001, 2001, systemId, 0);
        var second = Session(1002, 2002, systemId, 0);
        sessions.Add(first);
        sessions.Add(second);
        var notices = new NoticeHub();
        var subscriber = notices.Subscribe(9001);
        subscriber.Character = 1002;
        var gateway = new LocalChatGateway(sessions, notices).Handlers();
        while (subscriber.Frames.Reader.TryRead(out _)) { }

        var initial = await gateway[MembersRequest](Request(MembersRequest, 1002), CancellationToken.None);
        Assert.Empty(MemberIds(initial.Payload));

        var body = new ProtoWriter();
        body.String(1, "hello from the hole");
        await gateway[BroadcastRequest](Request(BroadcastRequest, 1001, body.ToArray()), CancellationToken.None);
        var afterSpeak = await gateway[MembersRequest](Request(MembersRequest, 1002), CancellationToken.None);
        Assert.Equal(new long[] { 1001 }, MemberIds(afterSpeak.Payload));
        Assert.Equal(Prefix + "JoinNotice",
            (await ReadNoticeAsync(new MemoryStream(await subscriber.Frames.Reader.ReadAsync()))).Type);
        Assert.Equal("eve_public.chat.local.api.MessageBroadcastNotice",
            (await ReadNoticeAsync(new MemoryStream(await subscriber.Frames.Reader.ReadAsync()))).Type);

        first.Change(("solarsystemid2", new PyLong(31_000_124)));
        var leave = await ReadNoticeAsync(new MemoryStream(await subscriber.Frames.Reader.ReadAsync()));
        Assert.Equal("eve_public.chat.local.api.LeaveNotice", leave.Type);
        Assert.Equal(1001, IdentifierValue(ProtoReader.Fields(leave.Payload).Single(field => field.Number == 1).Bytes));
        Assert.False(subscriber.Frames.Reader.TryRead(out _));
        var afterLeave = await gateway[MembersRequest](Request(MembersRequest, 1002), CancellationToken.None);
        Assert.Empty(MemberIds(afterLeave.Payload));
    }

    [Fact]
    public async Task First_delayed_message_announces_the_speakers_organizations_before_the_body()
    {
        const long systemId = 31_000_123;
        var sessions = new ConnectedSessions();
        var notices = new NoticeHub();
        var firstNotices = notices.Subscribe(9001);
        firstNotices.Character = 1001;
        var secondNotices = notices.Subscribe(9002);
        secondNotices.Character = 1002;
        var gateway = new LocalChatGateway(sessions, notices).Handlers();
        var speaker = Session(1001, 2001, systemId, 0);
        speaker.Set("allianceid", new PyLong(3001));
        sessions.Add(speaker);
        sessions.Add(Session(1002, 0, systemId, 0));
        var body = new ProtoWriter();
        body.String(1, "hello from the hole");

        var response = await gateway[BroadcastRequest](Request(BroadcastRequest, 1001, body.ToArray()), CancellationToken.None);
        Assert.Equal(200U, response.StatusCode);

        var firstMembership = await ReadNoticeAsync(new MemoryStream(await firstNotices.Frames.Reader.ReadAsync()));
        Assert.Equal("eve_public.chat.local.api.MembershipListNotice", firstMembership.Type);
        Assert.Equal(new long[] { 1001 }, MemberIds(firstMembership.Payload));
        var firstMessage = await ReadNoticeAsync(new MemoryStream(await firstNotices.Frames.Reader.ReadAsync()));
        var joined = await ReadNoticeAsync(new MemoryStream(await secondNotices.Frames.Reader.ReadAsync()));
        Assert.Equal(Prefix + "JoinNotice", joined.Type);
        var member = ProtoReader.Fields(ProtoReader.Fields(joined.Payload).Single(field => field.Number == 1).Bytes);
        Assert.Equal(2001, IdentifierValue(member.Single(field => field.Number == 2).Bytes));
        Assert.Equal(3001, IdentifierValue(member.Single(field => field.Number == 4).Bytes));
        var secondMessage = await ReadNoticeAsync(new MemoryStream(await secondNotices.Frames.Reader.ReadAsync()));
        Assert.Equal("eve_public.chat.local.api.MessageBroadcastNotice", firstMessage.Type);
        Assert.Equal("eve_public.chat.local.api.MessageBroadcastNotice", secondMessage.Type);
    }

    [Fact]
    public async Task Triglavian_local_uses_the_sde_faction_for_visibility_and_the_xmpp_room()
    {
        const long systemId = 30_000_123;
        using var system = System.Text.Json.JsonDocument.Parse("""{"factionID":500026}""");
        using var otherSystem = System.Text.Json.JsonDocument.Parse("""{"factionID":500001}""");
        var rooms = LocalChatRooms.FromSde([new(systemId, system.RootElement), new(systemId + 1, otherSystem.RootElement)]);
        var sessions = new ConnectedSessions();
        var first = Session(1001, 2001, systemId, 0);
        sessions.Add(first);
        sessions.Add(Session(1002, 2002, systemId, 0));
        var gateway = new LocalChatGateway(sessions, new NoticeHub(), rooms: rooms).Handlers();
        var memberRequest = Request(MembersRequest, 1002);
        Assert.Empty(MemberIds((await gateway[MembersRequest](memberRequest, CancellationToken.None)).Payload));
        var hub = new Eve.Host.Xmpp.XmppChatHub(sessions, new("chat.example", "127.0.0.1"), motdStore: null, localChatRooms: rooms);
        Assert.Contains("triglavian_30000123", hub.StaticAccessChannels(first));

        first.Set("solarsystemid2", new PyLong(systemId + 1));
        Assert.Contains("local_30000124", hub.StaticAccessChannels(first));
    }

    [Fact]
    public async Task Delayed_roster_expires_for_a_late_observer_after_the_latest_message()
    {
        const long systemId = 31_000_123;
        const long start = 1_000_000;
        var now = start;
        var delays = System.Threading.Channels.Channel.CreateUnbounded<(TimeSpan Duration, TaskCompletionSource Ready)>();
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            delays.Writer.TryWrite((duration, ready));
            return ready.Task.WaitAsync(token);
        });
        var sessions = new ConnectedSessions();
        var notices = new NoticeHub();
        var gateway = new LocalChatGateway(sessions, notices, () => Interlocked.Read(ref now), localTimers: timers).Handlers();
        sessions.Add(Session(1001, 2001, systemId, 0));
        var body = new ProtoWriter();
        body.String(1, "delayed local");
        var request = Request(BroadcastRequest, 1001, body.ToArray());
        Assert.Equal(200U, (await gateway[BroadcastRequest](request, CancellationToken.None)).StatusCode);
        var initialDelay = await delays.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromMinutes(15), initialDelay.Duration);

        Interlocked.Exchange(ref now, start + 60_000);
        Assert.Equal(200U, (await gateway[BroadcastRequest](request, CancellationToken.None)).StatusCode);
        sessions.Add(Session(1002, 2002, systemId, 0));
        var observer = notices.Subscribe(9001);
        observer.Character = 1002;
        var members = Request(MembersRequest, 1002);
        Assert.Equal(new long[] { 1001 }, MemberIds((await gateway[MembersRequest](members, CancellationToken.None)).Payload));

        Interlocked.Exchange(ref now, start + 900_000);
        initialDelay.Ready.SetResult();
        var extension = await delays.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromMinutes(1), extension.Duration);
        Assert.False(observer.Frames.Reader.TryRead(out _));
        Interlocked.Exchange(ref now, start + 960_000);
        extension.Ready.SetResult();

        var frame = await observer.Frames.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var leave = await ReadNoticeAsync(new MemoryStream(frame));
        Assert.Equal(Prefix + "LeaveNotice", leave.Type);
        Assert.Empty(MemberIds((await gateway[MembersRequest](members, CancellationToken.None)).Payload));
    }

    [Fact]
    public async Task Broadcast_enforces_size_and_per_session_flood_limit()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Session(1001, 2001, 30_000_001, 0));
        var gateway = new LocalChatGateway(sessions, new NoticeHub()).Handlers();
        var oversized = new ProtoWriter();
        oversized.String(1, new string('x', 1025));
        var tooLarge = await gateway[BroadcastRequest](Request(BroadcastRequest, 1001, oversized.ToArray()), CancellationToken.None);
        Assert.Equal(400U, tooLarge.StatusCode);

        var valid = new ProtoWriter();
        valid.String(1, "hello");
        for (var i = 0; i < 3; i++)
            Assert.Equal(200U, (await gateway[BroadcastRequest](Request(BroadcastRequest, 1001, valid.ToArray()), CancellationToken.None)).StatusCode);
        Assert.Equal(429U, (await gateway[BroadcastRequest](Request(BroadcastRequest, 1001, valid.ToArray()), CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task Only_moderators_can_mute_local_speech_until_expiry_in_their_system()
    {
        var sessions = new ConnectedSessions();
        var member = Session(1001, 0, 30_000_001, 0);
        sessions.Add(member);
        sessions.Add(Session(1002, 0, 30_000_001, GameMasterRoles.Gml));
        var mutes = new Dictionary<(string, long), long>();
        long now = 5000;
        var gateway = new LocalChatGateway(sessions, new NoticeHub(), () => now,
            (room, id) => mutes.TryGetValue((room, id), out var expiry) ? expiry : null,
            (room, id, actor, until, reason, _) =>
            {
                Assert.Equal(1002, actor);
                Assert.Equal("test reason", reason);
                mutes[(room, id)] = until;
                return Task.CompletedTask;
            }).Handlers();
        const string mute = Prefix + "admin.MuteRequest";
        var target = new ProtoWriter();
        target.Uint(1, 1001);
        var duration = new ProtoWriter();
        duration.Uint(1, 60);
        var command = new ProtoWriter();
        command.Message(1, target.ToArray());
        command.Message(2, duration.ToArray());
        command.String(3, "test reason");
        Assert.Equal(403U, (await gateway[mute](Request(mute, 1001, command.ToArray()), default)).StatusCode);
        Assert.Empty(mutes);
        Assert.Equal(200U, (await gateway[mute](Request(mute, 1002, command.ToArray()), default)).StatusCode);
        var body = new ProtoWriter();
        body.String(1, "message");
        Task<GatewayAnswer> Send() => gateway[BroadcastRequest](Request(BroadcastRequest, 1001, body.ToArray()), default);
        Assert.Equal(403U, (await Send()).StatusCode);
        member.Set("solarsystemid2", new PyLong(30_000_002));
        Assert.Equal(200U, (await Send()).StatusCode);
        member.Set("solarsystemid2", new PyLong(30_000_001));
        now += 60_000;
        Assert.Equal(200U, (await Send()).StatusCode);
    }

    [Fact]
    public async Task Local_delivers_one_message_from_each_of_31_speakers()
    {
        var sessions = new ConnectedSessions();
        foreach (var id in Enumerable.Range(1001, 31))
            sessions.Add(Session(id, 2001, 30_000_001, 0));
        var notices = new NoticeHub();
        var gateway = new LocalChatGateway(sessions, notices, () => 1000).Handlers();
        var listener = notices.Subscribe(9001);
        listener.Character = 1001;
        var body = new ProtoWriter();
        body.String(1, "hello");

        foreach (var id in Enumerable.Range(1001, 31))
        {
            Assert.Equal(200U, (await gateway[BroadcastRequest](Request(BroadcastRequest, id, body.ToArray()), CancellationToken.None)).StatusCode);
            Assert.True(listener.Frames.Reader.TryRead(out var frame));
            var notice = await ReadNoticeAsync(new MemoryStream(frame));
            Assert.Equal(MessageNotice, notice.Type);
            Assert.Equal(id, IdentifierValue(ProtoReader.Fields(notice.Payload).Single(field => field.Number == 1).Bytes));
        }
    }

    [Fact]
    public async Task Organization_and_fleet_channels_derive_membership_from_session_authority()
    {
        var sessions = new ConnectedSessions();
        var first = Session(1001, 2001, 30_000_001, 0);
        var second = Session(1002, 2001, 30_000_001, 0);
        var outsider = Session(1003, 2002, 30_000_001, 0);
        foreach (var session in new[] { first, second })
        {
            session.Set("allianceid", new PyLong(3001));
            session.Set("fleetid", new PyLong(4001));
            session.Set("wingid", new PyLong(5001));
            session.Set("squadid", new PyLong(6001));
        }
        outsider.Set("allianceid", new PyLong(3002));
        outsider.Set("fleetid", new PyLong(4002));
        outsider.Set("wingid", new PyLong(5001));
        outsider.Set("squadid", new PyLong(6001));
        sessions.Add(first);
        sessions.Add(second);
        sessions.Add(outsider);

        var notices = new NoticeHub();
        var recipient = notices.Subscribe(9002);
        recipient.Character = 1002;
        var gateway = new LocalChatGateway(sessions, notices).Handlers();
        foreach (var kind in new ulong[] { 1, 2, 3, 4, 5 })
        {
            var filter = new ProtoWriter();
            filter.Uint(1, kind);
            var members = await gateway[MembersRequest](Request(MembersRequest, 1001, filter.ToArray()), CancellationToken.None);
            Assert.Equal(200U, members.StatusCode);
            Assert.Equal(new long[] { 1001, 1002 }, MemberIds(members.Payload));
        }

        var body = new ProtoWriter();
        body.String(1, "corporation hello");
        body.Uint(2, 1);
        var sent = await gateway[BroadcastRequest](Request(BroadcastRequest, 1001, body.ToArray()), CancellationToken.None);
        Assert.Equal(200U, sent.StatusCode);
        var frames = new List<byte[]>();
        while (recipient.Frames.Reader.TryRead(out var frame))
            frames.Add(frame);
        var roster = Assert.Single(frames, frame => Encoding.UTF8.GetString(frame)
            .Contains(GatewayEnvelope.TypeUrlPrefix + MembershipNotice, StringComparison.Ordinal));
        using var rosterStream = new MemoryStream(roster);
        var notice = await ReadNoticeAsync(rosterStream);
        Assert.Equal(30_000_001, IdentifierValue(ProtoReader.Fields(notice.Payload).Single(field => field.Number == 2).Bytes));
        Assert.DoesNotContain(ProtoReader.Fields(notice.Payload), field => field.Number > 2);
        var frameText = Assert.Single(frames.Select(Encoding.UTF8.GetString),
            frame => frame.Contains("corporation hello", StringComparison.Ordinal));
        Assert.Contains(GatewayEnvelope.TypeUrlPrefix + MessageNotice, frameText);

        var channelMembers = Enumerable.Range(0, 11)
            .Select(index => Session(2000 + index, 2010, 30_000_001, 0))
            .ToArray();
        foreach (var member in channelMembers)
            sessions.Add(member);
        var groupMessage = new ProtoWriter();
        groupMessage.String(1, "limited group message");
        groupMessage.Uint(2, 1);
        for (var index = 0; index < 10; index++)
            for (var message = 0; message < 3; message++)
                Assert.Equal(200U, (await gateway[BroadcastRequest](Request(BroadcastRequest, 2000 + index, groupMessage.ToArray()), CancellationToken.None)).StatusCode);
        Assert.Equal(429U, (await gateway[BroadcastRequest](Request(BroadcastRequest, 2010, groupMessage.ToArray()), CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task Membership_uses_client_chat_classifications_and_hides_invisible_roles()
    {
        var sessions = new ConnectedSessions();
        sessions.Add(Session(1001, 2001, 30_000_001, 1L << 52)); // QA / developer
        sessions.Add(Session(1002, 2001, 30_000_001, 1L << 53)); // GMH / game master
        sessions.Add(Session(1003, 2001, 30_000_001, 1L << 11)); // centurion / volunteer
        sessions.Add(Session(1004, 2001, 30_000_001, 1L << 6)); // pink chat / NPC
        sessions.Add(Session(1005, 2001, 30_000_001, 1L << 20)); // chat invisible
        var gateway = new LocalChatGateway(sessions, new NoticeHub()).Handlers();

        var members = await gateway[MembersRequest](Request(MembersRequest, 1001), CancellationToken.None);
        var records = ProtoReader.Fields(members.Payload)
            .Where(field => field.Number == 1 && field.WireType == 2)
            .Select(field => ProtoReader.Fields(field.Bytes))
            .ToDictionary(fields => (long)ProtoReader.Fields(fields.First(f => f.Number == 1).Bytes).First(f => f.Number == 1).Scalar,
                fields => (int)fields.First(f => f.Number == 7).Scalar);

        Assert.Equal(new Dictionary<long, int> { [1001] = 2, [1002] = 4, [1003] = 5, [1004] = 6 }, records);
    }

    [Fact]
    public async Task Public_gateway_local_chat_wires_two_members_in_join_message_and_leave_order()
    {
        const long firstCharacterId = 1001;
        const long secondCharacterId = 1002;
        const long corporationId = 0;
        const long systemId = 30_000_001;
        var identified = new Dictionary<long, TaskCompletionSource>();
        foreach (var characterId in new[] { firstCharacterId, secondCharacterId })
            identified[characterId] = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var sessions = new ConnectedSessions();
        var notices = new NoticeHub();
        var localChat = new LocalChatGateway(sessions, notices);
        var authority = new GatewayAuthority((characterId, _) =>
        {
            if (identified.TryGetValue(characterId, out var ready)) ready.TrySetResult();
            return Task.FromResult<long?>(identified.ContainsKey(characterId) ? 1 : null);
        }, () => DateTimeOffset.UtcNow);
        await using var server = await PublicGatewayServer.StartAsync(
            IPAddress.Loopback, 0, new PublicGatewayRoutes(localChat.Handlers(), notices, authority));
        using var handler = new SocketsHttpHandler();
        using var http = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(10),
        };
        var token = GatewayTokens.Issue(1, null, DateTimeOffset.UtcNow);

        async Task<(CancellationTokenSource Cancellation, HttpRequestMessage Request,
            HttpResponseMessage Response, Stream Output)> StartNoticeStream(long characterId)
        {
            var cancellation = new CancellationTokenSource();
            var requestFrame = RequestFrame("eve_public.gateway.Notices.Consume", [], characterId);
            Assert.Equal(characterId, GatewayEnvelope.DecodeRequest(requestFrame.AsMemory(5)).CharacterId);
            var request = new HttpRequestMessage(
                HttpMethod.Post, $"http://127.0.0.1:{server.Port}/eve_public.gateway.Notices/Consume")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(requestFrame),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token)
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException("Public gateway notice response headers timed out.", error);
            }
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(HttpVersion.Version20, response.Version);
            var output = await response.Content.ReadAsStreamAsync(cancellation.Token);
            try
            {
                await identified[characterId].Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException("Public gateway did not authenticate the notice stream character.", error);
            }
            return (cancellation, request, response, output);
        }

        var firstStream = await StartNoticeStream(firstCharacterId);
        var secondStream = await StartNoticeStream(secondCharacterId);
        try
        {
            var first = Session(firstCharacterId, corporationId, systemId, 0);
            var second = Session(secondCharacterId, corporationId, systemId, 0);
            sessions.Add(first);
            var firstInitial = await ReadNoticeAsync(firstStream.Output);
            Assert.Equal("eve_public.chat.local.api.MembershipListNotice", firstInitial.Type);
            Assert.Equal(new long[] { firstCharacterId }, MemberIds(firstInitial.Payload));

            sessions.Add(second);
            var join = await ReadNoticeAsync(firstStream.Output);
            Assert.Equal("eve_public.chat.local.api.JoinNotice", join.Type);
            Assert.Equal(new[] { 1, 2 }, ProtoReader.Fields(join.Payload).Select(field => field.Number));
            var joinedMember = ProtoReader.Fields(join.Payload).Single(field => field.Number == 1).Bytes;
            Assert.Equal(secondCharacterId, IdentifierValue(
                ProtoReader.Fields(joinedMember).Single(field => field.Number == 1).Bytes));
            var secondMembers = await ReadNoticeAsync(secondStream.Output);
            Assert.Equal("eve_public.chat.local.api.MembershipListNotice", secondMembers.Type);
            Assert.Equal(new long[] { firstCharacterId, secondCharacterId }, MemberIds(secondMembers.Payload));

            var membership = await SendGatewayRequest(
                http, server.Port, token, "eve_public.chat.local.api.GetMembershipListRequest",
                [], firstCharacterId);
            Assert.Equal("eve_public.chat.local.api.GetMembershipListResponse", membership.Type);
            Assert.Equal(new long[] { firstCharacterId, secondCharacterId }, MemberIds(membership.Payload));

            var message = new ProtoWriter();
            message.String(1, "<b>hello</b>");
            var broadcast = await SendGatewayRequest(
                http, server.Port, token, "eve_public.chat.local.api.BroadcastMessageRequest",
                message.ToArray(), firstCharacterId, emptyResponse: true);
            Assert.Equal("eve_public.chat.local.api.BroadcastMessageResponse", broadcast.Type);

            foreach (var stream in new[] { firstStream.Output, secondStream.Output })
            {
                var delivered = await ReadNoticeAsync(stream);
                Assert.Equal("eve_public.chat.local.api.MessageBroadcastNotice", delivered.Type);
                var fields = ProtoReader.Fields(delivered.Payload);
                Assert.Equal(new[] { 1, 2, 3 }, fields.Select(field => field.Number));
                Assert.Equal(firstCharacterId, IdentifierValue(fields.Single(field => field.Number == 1).Bytes));
                Assert.Equal("&lt;b&gt;hello&lt;/b&gt;", Encoding.UTF8.GetString(fields.Single(field => field.Number == 3).Bytes.Span));
            }

            sessions.Remove(second);
            var leave = await ReadNoticeAsync(firstStream.Output);
            Assert.Equal("eve_public.chat.local.api.LeaveNotice", leave.Type);
            Assert.Equal(new[] { 1, 2 }, ProtoReader.Fields(leave.Payload).Select(field => field.Number));
            Assert.Equal(secondCharacterId, IdentifierValue(
                ProtoReader.Fields(leave.Payload).Single(field => field.Number == 1).Bytes));
            var updatedMembers = await SendGatewayRequest(http, server.Port, token, MembersRequest, [], firstCharacterId);
            Assert.Equal(new long[] { firstCharacterId }, MemberIds(updatedMembers.Payload));
        }
        finally
        {
            firstStream.Cancellation.Cancel();
            secondStream.Cancellation.Cancel();
            firstStream.Output.Dispose();
            secondStream.Output.Dispose();
            firstStream.Response.Dispose();
            secondStream.Response.Dispose();
            firstStream.Request.Dispose();
            secondStream.Request.Dispose();
            firstStream.Cancellation.Dispose();
            secondStream.Cancellation.Dispose();
        }
    }

    private static async Task<(string Type, byte[] Payload)> SendGatewayRequest(
        HttpClient http, int port, string token, string typeName, byte[] payload, long characterId, bool emptyResponse = false)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"http://127.0.0.1:{port}/eve_public.gateway.Requests/Send")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(RequestFrame(typeName, payload, characterId)),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpVersion.Version20, response.Version);
        var decoded = ProtoReader.Fields(await ReadGrpcFrameAsync(await response.Content.ReadAsStreamAsync()));
        Assert.Equal(200UL, decoded.Single(field => field.Number == 3).Scalar);
        var any = ProtoReader.Fields(decoded.Single(field => field.Number == 5).Bytes);
        Assert.Equal(emptyResponse ? new[] { 1 } : new[] { 1, 2 }, any.Select(field => field.Number));
        return (Encoding.UTF8.GetString(any.Single(field => field.Number == 1).Bytes.Span)
            .Replace(GatewayEnvelope.TypeUrlPrefix, "", StringComparison.Ordinal),
            emptyResponse ? [] : any.Single(field => field.Number == 2).Bytes.ToArray());
    }

    private static byte[] RequestFrame(string typeName, byte[] payload, long characterId)
    {
        var identifier = new ProtoWriter();
        identifier.Uint(1, (ulong)characterId);
        var identity = new ProtoWriter();
        identity.Message(1, identifier.ToArray());
        var context = new ProtoWriter();
        context.Message(10, identity.ToArray());
        var any = new ProtoWriter();
        any.String(1, GatewayEnvelope.TypeUrlPrefix + typeName);
        any.Bytes(2, payload);
        var request = new ProtoWriter();
        request.Bytes(2, Guid.NewGuid().ToByteArray());
        request.Message(3, any.ToArray());
        request.Message(6, context.ToArray());
        return GatewayEnvelope.Frame(request.ToArray());
    }

    private static async Task<byte[]> ReadGrpcFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancellationToken);
        Assert.Equal(0, header[0]);
        var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1)));
        var message = new byte[length];
        await stream.ReadExactlyAsync(message, cancellationToken);
        return message;
    }

    private static async Task<(string Type, byte[] Payload)> ReadNoticeAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fields = ProtoReader.Fields(await ReadGrpcFrameAsync(stream, timeout.Token));
        var any = ProtoReader.Fields(fields.Single(field => field.Number == 5).Bytes);
        return (Encoding.UTF8.GetString(any.Single(field => field.Number == 1).Bytes.Span)
            .Replace(GatewayEnvelope.TypeUrlPrefix, "", StringComparison.Ordinal),
            any.Single(field => field.Number == 2).Bytes.ToArray());
    }

    private static long IdentifierValue(ReadOnlyMemory<byte> payload) =>
        (long)ProtoReader.Fields(payload).Single(field => field.Number == 1).Scalar;

    private static ClientSession Session(long characterId, long corporationId, long systemId, long role)
    {
        var session = new ClientSession { SessionId = characterId, ClientId = characterId };
        session.Set("charid", new PyLong(characterId));
        session.Set("corpid", new PyLong(corporationId));
        session.Set("accountRole", new PyLong(role));
        session.Set("allianceid", PyNone.Instance);
        session.Set("warfactionid", PyNone.Instance);
        session.Set("solarsystemid2", new PyLong(systemId));
        return session;
    }

    private static GatewayRequest Request(string typeName, long characterId, byte[]? payload = null) =>
        new([], GatewayEnvelope.TypeUrlPrefix + typeName, payload ?? [], characterId);

    private static long[] MemberIds(byte[] payload) => ProtoReader.Fields(payload)
        .Where(field => field.Number == 1 && field.WireType == 2)
        .Select(field => ProtoReader.Fields(field.Bytes).First(f => f.Number == 1).Bytes)
        .Select(encodedId => ProtoReader.Fields(encodedId).First(f => f.Number == 1).Scalar)
        .Select(value => (long)value)
        .ToArray();
}
