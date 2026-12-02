using System.Diagnostics;
using Eve.AccessGroups;
using Eve.Bookmarks;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.AccessGroups.Tests;

public sealed class OwnerGroupManagerServiceTests
{
    private const long Alice = 90000001;
    private const long Bob = 90000002;
    private const long Carol = 90000003;
    private const long Stranger = 90000004;
    private const long CorpA = 98000001;
    private const long CorpB = 98000002;
    private const long Unknown = 99999999;

    private static readonly Dictionary<long, MemberKind> Kinds = new()
    {
        [Bob] = MemberKind.Character,
        [Carol] = MemberKind.Character,
        [Stranger] = MemberKind.Character,
        [CorpA] = MemberKind.Corporation,
        [CorpB] = MemberKind.Corporation,
        [0] = MemberKind.Everyone,
    };

    [PgFact]
    public async Task A_created_group_answers_the_client_keyval_with_the_creator_as_admin()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var service = Service(rig, sessions);
        var alice = Connect(sessions, Alice, CorpA, new Sink());

        var created = Fields(await Call(service, alice, "Create", new PyWString("Haulers"), new PyWString("fleet")));
        Assert.Equal("Haulers", Text(created["name"]));
        Assert.Equal(2, Num(created["membershipType"]));
        Assert.Equal(Alice, Num(created["creatorID"]));

        var mine = Assert.IsType<PyList>(await Call(service, alice, "GetMyGroups"));
        var listed = mine.Items.Select(Fields).Single(fields => Text(fields["name"]) == "Haulers");
        Assert.Equal(2, Num(listed["membershipType"]));
        Assert.Equal(Num(created["groupID"]), Num(listed["groupID"]));
        var history = Assert.IsType<PyList>(await Call(service, alice, "GetGroupLogs", created["groupID"]));
        var createdLog = Assert.IsType<PyPackedRow>(Assert.Single(history.Items)).Fields().ToDictionary();
        Assert.Equal(Alice, Num(createdLog["characterID"]));
        Assert.Equal(AccessGroupChanges.Created, Num(createdLog["actionID"]));
        Assert.Equal(Py.FileTimeFromUnixMs(rig.Now), Num(createdLog["logDate"]));
    }

    [PgFact]
    public async Task Private_group_summaries_require_a_role_and_everyone_membership_makes_a_summary_readable()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var service = Service(rig, sessions);
        var alice = Connect(sessions, Alice, CorpA, new Sink());
        var privateGroup = Num(Fields(await Call(service, alice, "Create", new PyWString("Private"), new PyWString("")))["groupID"]);
        var publicGroup = Num(Fields(await Call(service, alice, "Create", new PyWString("Public"), new PyWString("")))["groupID"]);
        await Call(service, alice, "AddMembers", new PyLong(publicGroup), Dict((0, 0)));
        var stranger = Connect(sessions, Stranger, CorpB, new Sink());

        foreach (var unavailable in new[] { privateGroup, Unknown })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
                Call(service, stranger, "GetGroup", new PyLong(unavailable)));
            Assert.Equal("GroupNotFound", error.Error.UserErrorMessage);
        }
        var publicSummary = Fields(await Call(service, stranger, "GetGroup", new PyLong(publicGroup)));
        Assert.Equal(publicGroup, Num(publicSummary["groupID"]));
        Assert.Equal((long)MembershipType.Member, Num(publicSummary["membershipType"]));
        Assert.Equal(new[] { Alice }, Assert.IsType<PyList>(publicSummary["admins"]).Items.Select(Num));

        var summaries = Assert.IsType<PyList>(await Call(service, stranger, "GetGroupsMany", new PyList(
            [new PyLong(privateGroup), new PyLong(publicGroup), new PyLong(Unknown)])));
        Assert.Equal(publicGroup, Num(Fields(Assert.Single(summaries.Items))["groupID"]));
        Assert.Empty(Assert.IsType<PyList>(await Call(service, new ClientSession(), "GetMyGroups")).Items);
    }

    [PgFact]
    public async Task Adding_members_answers_the_refused_ones_as_member_and_reason_pairs()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var service = Service(rig, sessions);
        var alice = Connect(sessions, Alice, CorpA, new Sink());
        var group = Num(Fields(await Call(service, alice, "Create", new PyWString("G"), new PyWString(""))) ["groupID"]);

        var failures = Assert.IsType<PyList>(await Call(service, alice, "AddMembers", new PyLong(group),
            Dict((Bob, 0), (Unknown, 0), (CorpB, 2))));

        var refused = failures.Items.Select(item => (Num(((PyTuple)item).Items[0]), Text(((PyTuple)item).Items[1]))).OrderBy(pair => pair.Item1).ToArray();
        Assert.Equal(new[] { (Unknown, "InvalidMember") }, refused.Where(pair => pair.Item1 == Unknown).ToArray());
        Assert.Equal(new[] { (CorpB, "NotAllowed") }, refused.Where(pair => pair.Item1 == CorpB).ToArray());
        var members = Assert.IsType<PyList>(await Call(service, alice, "GetMembers", new PyLong(group)));
        Assert.Contains(members.Items.Select(Fields), fields => Num(fields["memberID"]) == Bob && Num(fields["membershipType"]) == 0);
        Assert.DoesNotContain(members.Items.Select(Fields), fields => Num(fields["memberID"]) == CorpB);
    }

    [PgFact]
    public async Task A_member_who_renames_the_list_is_refused_with_the_notice()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var service = Service(rig, sessions);
        var alice = Connect(sessions, Alice, CorpA, new Sink());
        var group = Num(Fields(await Call(service, alice, "Create", new PyWString("G"), new PyWString(""))) ["groupID"]);
        await Call(service, alice, "AddMembers", new PyLong(group), Dict((Bob, 0)));
        var bob = Connect(sessions, Bob, CorpB, new Sink());

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(service, bob, "UpdateName", new PyLong(group), new PyWString("Mine")));
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
    }

    [PgFact]
    public async Task A_change_is_heard_after_the_response_by_the_sessions_it_names_only()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var service = Service(rig, sessions);
        var aliceSink = new Sink();
        var bobSink = new Sink();
        var carolSink = new Sink();
        var alice = Connect(sessions, Alice, CorpA, aliceSink);
        var bob = Connect(sessions, Bob, CorpB, bobSink);
        var carol = Connect(sessions, Carol, CorpB, carolSink);

        var group = Num(Fields(await Call(service, alice, "Create", new PyWString("G"), new PyWString(""))) ["groupID"]);
        Assert.Empty(bobSink.Packets);
        alice.RunAfterResponse();
        var created = Assert.Single(Notifications(aliceSink));
        Assert.Equal(new[] { 1 }, Codes(created, group));
        Assert.Empty(Notifications(bobSink));

        await Call(service, alice, "AddMembers", new PyLong(group), Dict((Bob, 0)));
        alice.RunAfterResponse();
        bob.RunAfterResponse();
        Assert.Equal(new[] { 2, 8 }, Codes(Assert.Single(Notifications(bobSink)), group));
        Assert.Equal(new[] { 2, 8 }, Codes(Assert.Single(Notifications(aliceSink).Skip(1)), group));
        Assert.Empty(Notifications(carolSink));
        carol.RunAfterResponse();
        Assert.Empty(Notifications(carolSink));
    }

    [PgFact]
    public async Task Removing_a_member_whose_list_gave_a_shared_folder_its_view_sends_the_loss_after_the_response()
    {
        await using var rig = await Rig.CreateAsync();
        var bookmarkSchema = "bm_" + Guid.NewGuid().ToString("N")[..12];
        await BookmarkStore.MigrateAsync(rig.Source, bookmarkSchema);
        try
        {
            var bookmarks = new BookmarkStore(rig.Source, bookmarkSchema, () => rig.Now);
            var sessions = new CharacterSessions();
            async ValueTask<AccessLists> ListsOf(Affiliation who, CancellationToken token) =>
                new(await rig.Store.MemberRolesAsync(who, token), who.CorporationId);
            var service = new OwnerGroupRefusals(new OwnerGroupManagerService(rig.Store,
                id => ValueTask.FromResult<MemberKind?>(Kinds.TryGetValue(id, out var kind) ? kind : null), sessions,
                new SharedFolderNotifier(bookmarks, ListsOf, sessions)));
            var alice = Connect(sessions, Alice, CorpA, new Sink());
            var bobSink = new Sink();
            var bob = Connect(sessions, Bob, CorpB, bobSink);
            var admin = Num(Fields(await Call(service, alice, "Create", new PyWString("Admin"), new PyWString(""))) ["groupID"]);
            var view = Num(Fields(await Call(service, alice, "Create", new PyWString("View"), new PyWString(""))) ["groupID"]);
            await Call(service, alice, "AddMembers", new PyLong(view), Dict((Bob, 0)));
            var folder = await bookmarks.AddFolderAsync(Alice, false, "Shared", "", new SharedGroups(admin, admin, admin, view),
                await ListsOf(new Affiliation(Alice, CorpA, 0), default));
            await bookmarks.AddKnownFolderAsync(Bob, folder.Folder.FolderId, true, await ListsOf(new Affiliation(Bob, CorpB, 0), default));
            alice.RunAfterResponse();
            bob.RunAfterResponse();

            await Call(service, alice, "DeleteMembers", new PyLong(view), new PyList([new PyLong(Bob)]));
            Assert.DoesNotContain(SharedNotices(bobSink), heard => heard.Name == "OnSharedBookmarksFoldersAccessLost");
            alice.RunAfterResponse();
            var lost = Assert.Single(SharedNotices(bobSink), heard => heard.Name == "OnSharedBookmarksFoldersAccessLost");
            Assert.Equal(folder.Folder.FolderId, Num(Assert.Single(Assert.IsType<PyList>(Assert.IsType<PyTuple>(lost.Args).Items[0]).Items)));
        }
        finally
        {
            await using var command = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {bookmarkSchema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Group_summary_and_member_addition_inputs_refuse_over_500_raw_ids_before_callbacks()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var callbackCount = 0;
        var inner = new OwnerGroupManagerService(rig.Store, id =>
        {
            callbackCount++;
            return ValueTask.FromResult<MemberKind?>(Kinds.TryGetValue(id, out var kind) ? kind : null);
        }, sessions);
        var service = new OwnerGroupRefusals(inner);
        var alice = Connect(sessions, Alice, CorpA, new Sink());
        var manyIds = new PyList(Enumerable.Range(1, 501).Select(id => (PyValue)new PyLong(id)).ToArray());
        var groupsError = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(service, alice, "GetGroupsMany", manyIds));
        Assert.Equal("CustomNotify", groupsError.Error.UserErrorMessage);
        Assert.Equal(0, callbackCount);

        var manyMembers = new PyDict(Enumerable.Range(1, 501).Select(id => new KeyValuePair<PyValue, PyValue>(new PyLong(id), new PyInt(0))).ToArray());
        var membersError = await Assert.ThrowsAsync<MachoWrappedException>(() => Call(service, alice, "AddMembers", new PyLong(1), manyMembers));
        Assert.Equal("CustomNotify", membersError.Error.UserErrorMessage);
        Assert.Equal(0, callbackCount);
    }

    [PgFact]
    public async Task Bulk_delete_and_search_accept_selections_above_500_and_include_the_last_result()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var service = Service(rig, sessions);
        var admin = Connect(sessions, Alice, CorpA, new Sink());
        var group = Num(Fields(await Call(service, admin, "Create", new PyWString("Roster"), new PyWString("")))["groupID"]);
        await using var seed = rig.Source.CreateCommand($"""
            INSERT INTO {rig.Schema}.members (group_id, member_id, member_kind, membership_type)
            SELECT $1, id, 1, 0 FROM generate_series(1, 501) AS id
            """);
        seed.Parameters.AddWithValue(group);
        await seed.ExecuteNonQueryAsync();

        var requested = Enumerable.Range(1, 999).Select(id => (PyValue)new PyLong(id)).Append(new PyLong(group)).ToArray();
        var search = Assert.IsType<PyDict>(await Call(service, admin, "GetMembersForMultipleGroups", new PyList(requested)));
        var found = Assert.Single(search.Entries);
        Assert.Equal(group, Num(found.Key));
        Assert.Equal(502, Assert.IsType<PyList>(found.Value).Items.Count);

        var selected = Enumerable.Range(1, 502).Select(id => (PyValue)new PyLong(id)).ToArray();
        var deleted = Assert.IsType<PyList>(await Call(service, admin, "DeleteMembers", new PyLong(group), new PyList(selected)));
        var failure = Assert.IsType<PyTuple>(Assert.Single(deleted.Items));
        Assert.Equal(502, Num(failure.Items[0]));
        Assert.Equal("NotAMember", Text(failure.Items[1]));
        var remaining = Assert.IsType<PyList>(await Call(service, admin, "GetMembers", new PyLong(group)));
        Assert.Equal(Alice, Num(Fields(Assert.Single(remaining.Items))["memberID"]));
    }

    [PgFact]
    public async Task Corporation_group_links_read_the_current_player_corporation_name()
    {
        await using var rig = await Rig.CreateAsync();
        var sessions = new CharacterSessions();
        var name = "Original corporation";
        var service = new OwnerGroupManagerService(rig.Store, _ => ValueTask.FromResult<MemberKind?>(null), sessions,
            playerCorporationName: (id, _) => ValueTask.FromResult<string?>(id == CorpA ? name : null));
        var caller = Connect(sessions, Alice, CorpA, new Sink());
        var mine = Assert.IsType<PyList>(await Call(service, caller, "GetMyGroups"));
        Assert.Equal(name, Text(Fields(Assert.Single(mine.Items))["name"]));
        name = "Renamed corporation";
        var linked = Fields(await Call(service, caller, "GetGroup", new PyLong(CorpA)));
        Assert.Equal(name, Text(linked["name"]));
    }

    [PgFact]
    public async Task Batch_rosters_preserve_management_visibility_and_the_empty_fixed_list()
    {
        await using var rig = await Rig.CreateAsync();
        var creator = new Affiliation(Bob, CorpB, 0);
        var reader = new Affiliation(Alice, CorpA, 0);
        var requested = new List<long> { CorpA, CorpB, Unknown };
        var managed = new List<long>();
        foreach (var role in new[] { MembershipType.Admin, MembershipType.Manager, MembershipType.Member, MembershipType.Excluded })
        {
            var id = (await rig.Store.CreateAsync(creator, "Roster", "")).Result.GroupId;
            await rig.Store.AddMembersAsync(creator, id, [new(reader.CharacterId, MemberKind.Character, role)]);
            requested.Add(id);
            if (role is MembershipType.Admin or MembershipType.Manager) managed.Add(id);
        }
        var sessions = new CharacterSessions();
        var caller = Connect(sessions, reader.CharacterId, reader.CorporationId, new Sink());
        using var search = new Activity("group roster search").Start();
        var rosterReads = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentId == search.Id && activity.GetTagItem("db.query.text") is string sql &&
                    sql.Contains(rig.Schema + ".members", StringComparison.Ordinal))
                    Interlocked.Increment(ref rosterReads);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var response = Assert.IsType<PyDict>(await Call(Service(rig, sessions), caller, "GetMembersForMultipleGroups",
            new PyList(requested.Select(id => (PyValue)new PyLong(id)).ToArray())));
        Assert.Equal(1, rosterReads);
        var rosters = response.Entries.ToDictionary(entry => Num(entry.Key), entry => Assert.IsType<PyList>(entry.Value).Items);
        Assert.Equal(managed.Append(CorpA).Order(), rosters.Keys.Order());
        Assert.Empty(rosters[CorpA]);
        foreach (var id in managed)
            Assert.Equal((await rig.Store.MembersAsync(reader, id)).Select(member => (member.MemberId, (long)member.Type)),
                rosters[id].Select(Fields).Select(fields => (Num(fields["memberID"]), Num(fields["membershipType"]))));
    }

    private static IService Service(Rig rig, CharacterSessions sessions) =>
        new OwnerGroupRefusals(new OwnerGroupManagerService(rig.Store,
            id => ValueTask.FromResult<MemberKind?>(Kinds.TryGetValue(id, out var kind) ? kind : null), sessions));

    private static ClientSession Connect(CharacterSessions sessions, long characterId, long corporationId, Sink sink)
    {
        var session = new ClientSession(sink) { CharacterId = characterId };
        session.Set("corpid", new PyInt((int)corporationId));
        sessions.Enter(characterId, session);
        return session;
    }

    private static PyDict Dict(params (long Member, int Type)[] entries) => new(entries.Select(entry =>
        new KeyValuePair<PyValue, PyValue>(new PyLong(entry.Member), new PyInt(entry.Type))).ToArray());

    private static async Task<PyValue> Call(IService service, ClientSession session, string method, params PyValue[] args) =>
        await service.CallAsync(new ServiceCall { Method = method, Args = args, Session = session });

    private static Dictionary<string, PyValue> Fields(PyValue keyVal) =>
        ((PyDict)((PyObject)keyVal).Args).Entries.ToDictionary(e => Eve.Macho.JsSemantics.StringValue(e.Key)!, e => e.Value);

    private static long Num(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => throw new InvalidOperationException($"not a number: {value}"),
    };

    private static string Text(PyValue value) => Eve.Macho.JsSemantics.StringValue(value) ?? "";

    /// <summary>The change codes a notification names for one group.</summary>
    private static int[] Codes(PyValue arguments, long group)
    {
        var dict = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(arguments).Items[0]);
        var entry = Assert.Single(dict.Entries, e => Num(e.Key) == group);
        return ((PyList)entry.Value).Items.Select(code => (int)Num(code)).ToArray();
    }

    private static List<(string Name, PyValue Args)> SharedNotices(Sink sink)
    {
        var heard = new List<(string Name, PyValue Args)>();
        foreach (var packet in sink.Packets)
        {
            var nodes = Walk(packet).ToList();
            if (nodes.OfType<PyStr>().FirstOrDefault(node => node.Value.StartsWith("OnShared", StringComparison.Ordinal)) is not { } name) continue;
            var stream = Assert.IsType<PyTuple>(MarshalCodec.Decode(nodes.OfType<PyBuffer>().Single().Value));
            heard.Add((name.Value, Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(stream.Items[1]).Items[1])));
        }
        return heard;
    }

    private static List<PyValue> Notifications(Sink sink)
    {
        var heard = new List<PyValue>();
        foreach (var packet in sink.Packets)
        {
            if (!Walk(packet).Any(node => node is PyStr { Value: "OnOwnerGroupsUpdated" })) continue;
            var buffer = Walk(packet).OfType<PyBuffer>().Single();
            var stream = Assert.IsType<PyTuple>(MarshalCodec.Decode(buffer.Value));
            var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(stream.Items[1]).Items[1]);
            heard.Add(args);
        }
        return heard;
    }

    private static IEnumerable<PyValue> Walk(PyValue value)
    {
        yield return value;
        switch (value)
        {
            case PyTuple tuple:
                foreach (var item in tuple.Items) foreach (var node in Walk(item)) yield return node;
                break;
            case PyList list:
                foreach (var item in list.Items) foreach (var node in Walk(item)) yield return node;
                break;
            case PyObject obj:
                foreach (var node in Walk(obj.Args)) yield return node;
                break;
        }
    }

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];

        public void Send(PyValue packet) => Packets.Add(packet);
    }
}
