using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Bookmarks.Tests;

/// <summary>
/// The shared folder notifications: the characters with the folder active hear a change after the response (not the actor), a character
/// whose lists no longer give a view hears nothing more, and a deleted folder reaches the characters who knew it.
/// </summary>
public sealed class SharedFolderNotificationTests
{
    private const long Alice = 90000001;
    private const long Bob = 90000002;
    private const long Carol = 90000003;
    private const long Dan = 90000004;
    private const long AdminList = 2000000001;
    private const long ManageList = 2000000002;
    private const long UseList = 2000000003;
    private const long ViewList = 2000000004;
    private static readonly BookmarkTarget Station = new(60000001, 1529, 30000142);

    [PgFact]
    public async Task A_change_reaches_the_active_viewers_after_the_response_and_stops_when_their_lists_stop_giving_a_view()
    {
        await using var rig = await Rig.CreateAsync();
        var lists = new Dictionary<long, AccessLists>
        {
            [Alice] = new(new Dictionary<long, int> { [AdminList] = 2, [ManageList] = 2, [UseList] = 2, [ViewList] = 2 }),
            [Bob] = new(new Dictionary<long, int> { [ViewList] = 0 }),
        };
        var sessions = new CharacterSessions();
        var aliceSink = new Sink();
        var bobSink = new Sink();
        var alice = Connect(sessions, Alice, aliceSink);
        var bob = Connect(sessions, Bob, bobSink);
        var service = Service(rig, sessions, lists);

        var folder = Num(Fields(await Call(service, alice, "AddFolder", PyValue.Of(false), new PyWString("Shared"), new PyWString(""),
            new PyLong(AdminList), new PyLong(ManageList), new PyLong(UseList), new PyLong(ViewList)))["folderID"]);
        await Call(service, bob, "AddToKnownFolders", new PyLong(folder), PyValue.Of(true));
        Assert.Empty(bobSink.Packets);

        await Call(service, alice, "BookmarkStaticLocation", new PyLong(Station.ItemId.GetValueOrDefault()), new PyLong(folder), new PyStr("Jita"), new PyStr(""), new PyInt(0));
        Assert.Empty(bobSink.Packets);
        alice.RunAfterResponse();
        var heard = Assert.Single(Notifications(bobSink));
        Assert.Equal("OnSharedBookmarksFolderUpdated", heard.Name);
        var payload = Assert.IsType<PyList>(Assert.IsType<PyTuple>(heard.Args).Items[0]);
        var update = Assert.IsType<PyList>(Assert.Single(payload.Items));
        Assert.Equal(folder, Num(Assert.Single(Assert.IsType<PyList>(update.Items[0]).Items)));
        Assert.Equal("bookmarksAdded", Text(update.Items[1]));
        Assert.Empty(Notifications(aliceSink));

        lists[Bob] = new(new Dictionary<long, int>());
        await Call(service, alice, "BookmarkStaticLocation", new PyLong(Station.ItemId.GetValueOrDefault()), new PyLong(folder), new PyStr("Amarr"), new PyStr(""), new PyInt(0));
        alice.RunAfterResponse();
        Assert.Single(Notifications(bobSink));
    }

    [PgFact]
    public async Task A_member_can_find_and_subscribe_to_the_corporation_folder_without_relogging()
    {
        await using var rig = await Rig.CreateAsync();
        const int corporation = 98_000_071;
        var lists = new AccessLists(new Dictionary<long, int> { [corporation] = 0 }, corporation);
        var sessions = new CharacterSessions();
        var founder = Connect(sessions, Alice, new Sink());
        founder.Change(("corpid", new PyInt(corporation)));
        var memberSink = new Sink();
        var member = Connect(sessions, Bob, memberSink);
        var service = new BookmarkRefusals(new AccessGroupBookmarkMgrService(rig.Store,
            (id, _) => ValueTask.FromResult<BookmarkTarget?>(id == Station.ItemId ? Station : null),
            (who, _) => ValueTask.FromResult(who.CorporationId == corporation ? lists : AccessLists.Empty), sessions));
        var group = new PyInt(corporation);
        var folder = Num(Fields(await Call(service, founder, "AddFolder", PyBool.False, new PyWString("Shared"), new PyWString(""),
            group, group, group, group))["folderID"]);
        var folderId = new PyInt(folder);
        async Task<PyTuple> AddLocation(string name) => Assert.IsType<PyTuple>(await service.CallAsync(new ServiceCall
        {
            Method = "BookmarkStaticLocation",
            Args = [new PyInt(Station.ItemId.GetValueOrDefault()), folderId, new PyWString(name), new PyWString(""), new PyInt(0)],
            Kwargs = Eve.Services.Py.Dict(("subfolderID", PyNone.Instance)),
            Session = founder,
        }));

        var created = await AddLocation("Shared location");
        Assert.Equal(8, created.Items.Count);
        founder.RunAfterResponse();
        Assert.Empty(Notifications(memberSink));

        async Task<IReadOnlyList<PyValue>> Prime() =>
            Assert.IsType<PyList>(await Call(service, member, "GetMyActiveBookmarks")).Items;
        static IReadOnlyList<PyValue> Entries(PyValue value) => Assert.IsType<PyList>(value).Items;
        bool IsSharedFolder(PyValue row) => Num(Fields(row)["folderID"]) == folder;
        Assert.DoesNotContain(Entries(await Call(service, member, "SearchFoldersWithAdminAccess")), IsSharedFolder);

        member.Change(("corpid", group));
        Assert.DoesNotContain(Entries((await Prime())[0]), IsSharedFolder);
        var found = Fields(Assert.Single(Entries(await Call(service, member, "SearchFoldersWithAdminAccess")), IsSharedFolder));
        Assert.Equal(FolderAccess.Admin, Num(found["accessLevel"]));
        var info = Fields(await Call(service, member, "GetFolderInfo", folderId));
        Assert.Same(PyBool.False, info["isActive"]);
        await Call(service, member, "AddToKnownFolders", folderId, PyBool.False);
        var inactive = await Prime();
        Assert.Equal(3, inactive.Count);
        Assert.Same(PyBool.False, Fields(Assert.Single(Entries(inactive[0]), IsSharedFolder))["isActive"]);
        Assert.Empty(Entries(inactive[1]));

        var activated = Entries(await Call(service, member, "UpdateKnownFolderState", folderId, PyBool.True));
        Assert.Equal(Num(created.Items[0]), Num(Fields(Assert.Single(Entries(activated[1])))["bookmarkID"]));
        var active = await Prime();
        Assert.Same(PyBool.True, Fields(Assert.Single(Entries(active[0]), IsSharedFolder))["isActive"]);
        Assert.Equal(Num(created.Items[0]), Num(Fields(Assert.Single(Entries(active[1])))["bookmarkID"]));

        var next = await AddLocation("Another location");
        Assert.Empty(Notifications(memberSink));
        founder.RunAfterResponse();
        var notice = Assert.Single(Notifications(memberSink));
        Assert.Equal("OnSharedBookmarksFolderUpdated", notice.Name);
        var updates = Entries(Assert.Single(Assert.IsType<PyTuple>(notice.Args).Items));
        var update = Entries(Assert.Single(updates));
        Assert.Equal(folder, Num(Assert.Single(Entries(update[0]))));
        Assert.Equal("bookmarksAdded", Text(update[1]));
        Assert.Equal(Num(next.Items[0]), Num(Fields(Assert.Single(Entries(update[2])))["bookmarkID"]));
    }

    [PgFact]
    public async Task Editing_folder_groups_notifies_viewers_who_lose_access_or_keep_a_different_level()
    {
        await using var rig = await Rig.CreateAsync();
        var lists = new Dictionary<long, AccessLists>
        {
            [Alice] = new(new Dictionary<long, int> { [AdminList] = 2, [ManageList] = 2, [UseList] = 2, [ViewList] = 2 }),
            [Bob] = new(new Dictionary<long, int> { [ViewList] = 0 }),
            [Carol] = new(new Dictionary<long, int> { [ManageList] = 0, [UseList] = 0 }),
            [Dan] = new(new Dictionary<long, int> { [ViewList] = 0 }),
        };
        var sessions = new CharacterSessions();
        var aliceSink = new Sink();
        var bobSink = new Sink();
        var carolSink = new Sink();
        var danSink = new Sink();
        var alice = Connect(sessions, Alice, aliceSink);
        var bob = Connect(sessions, Bob, bobSink);
        var carol = Connect(sessions, Carol, carolSink);
        var dan = Connect(sessions, Dan, danSink);
        var service = Service(rig, sessions, lists);
        var folder = Num(Fields(await Call(service, alice, "AddFolder", PyBool.False, new PyWString("Shared"), new PyWString(""),
            new PyLong(AdminList), new PyLong(ManageList), new PyLong(UseList), new PyLong(ViewList)))["folderID"]);
        var id = new PyLong(folder);
        await Call(service, bob, "AddToKnownFolders", id, PyBool.True);
        await Call(service, carol, "AddToKnownFolders", id, PyBool.True);
        await Call(service, dan, "AddToKnownFolders", id, PyBool.False);

        Assert.Equal(FolderAccess.Admin, Num(await Call(service, alice, "UpdateFolder", id, new PyWString("Renamed"), new PyWString("Description"),
            new PyLong(AdminList), PyNone.Instance, PyNone.Instance, new PyLong(UseList))));
        Assert.All(new[] { aliceSink, bobSink, carolSink, danSink }, sink => Assert.Empty(Notifications(sink)));
        Assert.DoesNotContain(await rig.Reopen().KnownFoldersAsync(Dan, lists[Dan]), view => view.Folder.FolderId == folder);
        alice.RunAfterResponse();

        foreach (var sink in new[] { bobSink, danSink })
        {
            var lost = Assert.Single(Notifications(sink));
            Assert.Equal("OnSharedBookmarksFoldersAccessLost", lost.Name);
            var ids = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyTuple>(lost.Args).Items));
            Assert.Equal(folder, Num(Assert.Single(ids.Items)));
        }
        var notices = Notifications(carolSink);
        Assert.Equal(new[] { "OnSharedBookmarksFoldersAccessChanged", "OnSharedBookmarksFolderUpdated" }, notices.Select(notice => notice.Name));
        var levels = Assert.IsType<PyDict>(Assert.Single(Assert.IsType<PyTuple>(notices[0].Args).Items));
        var entry = Assert.Single(levels.Entries);
        Assert.Equal(folder, Num(entry.Key));
        Assert.Equal(FolderAccess.View, Num(entry.Value));
        var updates = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyTuple>(notices[1].Args).Items));
        var update = Assert.IsType<PyList>(Assert.Single(updates.Items));
        Assert.Equal("folderUpdated", Text(update.Items[1]));
        Assert.Equal(new[] { "Renamed", "Description" }, Assert.IsType<PyList>(update.Items[2]).Items.Select(Text));
        Assert.Empty(Notifications(aliceSink));
    }

    [PgFact]
    public async Task Deleting_the_folder_reaches_active_and_inactive_connections()
    {
        await using var rig = await Rig.CreateAsync();
        var lists = new Dictionary<long, AccessLists>
        {
            [Alice] = new(new Dictionary<long, int> { [AdminList] = 2, [ManageList] = 2, [UseList] = 2, [ViewList] = 2 }),
            [Bob] = new(new Dictionary<long, int> { [ViewList] = 0 }),
            [Carol] = new(new Dictionary<long, int> { [UseList] = 0 }),
        };
        var sessions = new CharacterSessions();
        var aliceSink = new Sink();
        var bobSink = new Sink();
        var carolSink = new Sink();
        var danSink = new Sink();
        var alice = Connect(sessions, Alice, aliceSink);
        var bob = Connect(sessions, Bob, bobSink);
        var carol = Connect(sessions, Carol, carolSink);
        Connect(sessions, Dan, danSink);
        var service = Service(rig, sessions, lists);
        var folder = Num(Fields(await Call(service, alice, "AddFolder", PyValue.Of(false), new PyWString("Shared"), new PyWString(""),
            new PyLong(AdminList), new PyLong(ManageList), new PyLong(UseList), new PyLong(ViewList)))["folderID"]);
        await Call(service, bob, "AddToKnownFolders", new PyLong(folder), PyValue.Of(true));
        await Call(service, carol, "AddToKnownFolders", new PyLong(folder), PyBool.True);
        await Call(service, carol, "UpdateKnownFolderState", new PyLong(folder), PyBool.False);

        await Call(service, alice, "DeleteFolder", new PyLong(folder));
        Assert.All(new[] { aliceSink, bobSink, carolSink, danSink }, sink => Assert.Empty(Notifications(sink)));
        alice.RunAfterResponse();

        foreach (var sink in new[] { bobSink, carolSink })
        {
            var heard = Assert.Single(Notifications(sink));
            Assert.Equal("OnSharedBookmarksFolderDeleted", heard.Name);
            Assert.Equal(folder, Num(Assert.Single(Assert.IsType<PyTuple>(heard.Args).Items)));
        }
        Assert.Empty(Notifications(danSink));
        Assert.Empty(Notifications(aliceSink));
    }

    [PgFact]
    public async Task A_list_change_tells_a_connected_character_it_lost_the_folder_or_its_new_level()
    {
        await using var rig = await Rig.CreateAsync();
        var lists = new Dictionary<long, AccessLists>
        {
            [Alice] = new(new Dictionary<long, int> { [AdminList] = 2, [ManageList] = 2, [UseList] = 2, [ViewList] = 2 }),
            [Bob] = new(new Dictionary<long, int> { [ViewList] = 0 }),
            [Carol] = new(new Dictionary<long, int> { [ViewList] = 0 }),
        };
        var sessions = new CharacterSessions();
        var bobSink = new Sink();
        var carolSink = new Sink();
        Connect(sessions, Alice, new Sink());
        Connect(sessions, Bob, bobSink);
        Connect(sessions, Carol, carolSink);
        var folder = await rig.Store.AddFolderAsync(Alice, false, "Shared", "", new SharedGroups(AdminList, ManageList, UseList, ViewList),
            lists[Alice]);
        await rig.Store.AddKnownFolderAsync(Bob, folder.Folder.FolderId, true, lists[Bob]);
        await rig.Store.AddKnownFolderAsync(Carol, folder.Folder.FolderId, true, lists[Carol]);
        var notifier = new SharedFolderNotifier(rig.Store, (who, _) => ValueTask.FromResult(lists.TryGetValue(who.CharacterId, out var found) ? found : AccessLists.Empty), sessions);

        lists[Bob] = new(new Dictionary<long, int>());
        (await notifier.PlanAccessChangesAsync(ViewList))!.Invoke();
        var lost = Assert.Single(Notifications(bobSink));
        Assert.Equal("OnSharedBookmarksFoldersAccessLost", lost.Name);
        Assert.Equal(folder.Folder.FolderId, Num(Assert.Single(Assert.IsType<PyList>(Assert.IsType<PyTuple>(lost.Args).Items[0]).Items)));
        // Carol still views the folder, so it hears its level (never a loss)
        Assert.DoesNotContain(Notifications(carolSink), heard => heard.Name == "OnSharedBookmarksFoldersAccessLost");

        lists[Carol] = new(new Dictionary<long, int> { [UseList] = 0 });
        (await notifier.PlanAccessChangesAsync(UseList))!.Invoke();
        var changed = Notifications(carolSink).Last();
        Assert.Equal("OnSharedBookmarksFoldersAccessChanged", changed.Name);
        var levels = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(changed.Args).Items[0]);
        var entry = Assert.Single(levels.Entries);
        Assert.Equal(folder.Folder.FolderId, Num(entry.Key));
        Assert.Equal(FolderAccess.Use, Num(entry.Value));
    }

    [PgFact]
    public async Task An_expired_shared_bookmark_is_removed_for_the_connected_viewers_who_hold_a_view()
    {
        await using var rig = await Rig.CreateAsync();
        var lists = new Dictionary<long, AccessLists>
        {
            [Alice] = new(new Dictionary<long, int> { [AdminList] = 2, [ManageList] = 2, [UseList] = 2, [ViewList] = 2 }),
            [Bob] = new(new Dictionary<long, int> { [ViewList] = 0 }),
        };
        var sessions = new CharacterSessions();
        var aliceSink = new Sink();
        var bobSink = new Sink();
        Connect(sessions, Alice, aliceSink);
        Connect(sessions, Bob, bobSink);
        var folder = (await rig.Store.AddFolderAsync(Alice, false, "Shared", "", new SharedGroups(AdminList, ManageList, UseList, ViewList),
            lists[Alice])).Folder.FolderId;
        await rig.Store.AddKnownFolderAsync(Bob, folder, true, lists[Bob]);
        var bookmark = await rig.Store.CreateBookmarkAsync(Alice, folder, Station, "short", "", BookmarkRules.Expiry4Hours, null, lists[Alice]);
        var notifier = new SharedFolderNotifier(rig.Store, (who, _) => ValueTask.FromResult(lists.TryGetValue(who.CharacterId, out var found) ? found : AccessLists.Empty), sessions);

        rig.Now += 5L * 3_600_000;
        await notifier.UpkeepAsync();

        var heard = Assert.Single(Notifications(bobSink));
        Assert.Equal("OnSharedBookmarksFolderUpdated", heard.Name);
        var update = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyList>(Assert.IsType<PyTuple>(heard.Args).Items[0]).Items));
        Assert.Equal(folder, Num(Assert.Single(Assert.IsType<PyList>(update.Items[0]).Items)));
        Assert.Equal("bookmarksRemoved", Text(update.Items[1]));
        Assert.Equal(bookmark.BookmarkId, Num(Assert.Single(Assert.IsType<PyList>(update.Items[2]).Items)));
        // the creator holds the folder active too, so it hears the removal as well
        Assert.Equal("OnSharedBookmarksFolderUpdated", Assert.Single(Notifications(aliceSink)).Name);
    }

    [PgFact]
    public async Task A_character_that_leaves_its_corporation_loses_the_folder_its_corporations_list_gave_it()
    {
        await using var rig = await Rig.CreateAsync();
        const long corporation = 98000007;
        var affiliation = new Dictionary<long, (long CorporationId, long AllianceId)> { [Bob] = (corporation, 0) };
        var sessions = new CharacterSessions();
        var bobSink = new Sink();
        Connect(sessions, Bob, bobSink);
        var corporationLists = new AccessLists(new Dictionary<long, int> { [corporation] = 0 }, corporation);
        var folder = await rig.Store.AddFolderAsync(Alice, false, "Corporation", "",
            new SharedGroups(AdminList, ManageList, UseList, corporation),
            new AccessLists(new Dictionary<long, int> { [AdminList] = 2, [ManageList] = 2, [UseList] = 2 }, corporation));
        await rig.Store.AddKnownFolderAsync(Bob, folder.Folder.FolderId, true, corporationLists);
        var notifier = new SharedFolderNotifier(rig.Store,
            (who, _) => ValueTask.FromResult(who.CorporationId == corporation ? corporationLists : AccessLists.Empty),
            sessions,
            (ids, _) => Task.FromResult<IReadOnlyDictionary<long, (long CorporationId, long AllianceId)>>(
                ids.Where(id => affiliation.ContainsKey(id)).ToDictionary(id => id, id => affiliation[id])));

        // the first check only records where the character is
        Assert.Null(await notifier.PlanAffiliationChangesAsync());
        Assert.Empty(Notifications(bobSink));

        affiliation[Bob] = (0, 0);
        (await notifier.PlanAffiliationChangesAsync())!.Invoke();
        var lost = Assert.Single(Notifications(bobSink));
        Assert.Equal("OnSharedBookmarksFoldersAccessLost", lost.Name);
        Assert.Equal(folder.Folder.FolderId, Num(Assert.Single(Assert.IsType<PyList>(Assert.IsType<PyTuple>(lost.Args).Items[0]).Items)));

        // nothing changed since: no further notice
        Assert.Null(await notifier.PlanAffiliationChangesAsync());
        Assert.Single(Notifications(bobSink));
    }

    private static IService Service(Rig rig, CharacterSessions sessions, Dictionary<long, AccessLists> lists) =>
        new BookmarkRefusals(new AccessGroupBookmarkMgrService(rig.Store, (id, _) => ValueTask.FromResult<BookmarkTarget?>(id == Station.ItemId ? Station : null),
            (who, _) => ValueTask.FromResult(lists.TryGetValue(who.CharacterId, out var found) ? found : AccessLists.Empty), sessions));

    private static ClientSession Connect(CharacterSessions sessions, long characterId, Sink sink)
    {
        var session = new ClientSession(sink) { CharacterId = characterId };
        session.Set("corpid", new PyInt(98000001));
        sessions.Enter(characterId, session);
        return session;
    }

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

    /// <summary>The name and the arguments of each notification the session received.</summary>
    private static List<(string Name, PyValue Args)> Notifications(Sink sink)
    {
        var heard = new List<(string, PyValue)>();
        foreach (var packet in sink.Packets)
        {
            var nodes = Walk(packet).ToList();
            if (nodes.OfType<PyStr>().FirstOrDefault(node => node.Value.StartsWith("OnShared", StringComparison.Ordinal)) is not { } name) continue;
            var stream = Assert.IsType<PyTuple>(MarshalCodec.Decode(nodes.OfType<PyBuffer>().Single().Value));
            heard.Add((name.Value, Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(stream.Items[1]).Items[1])));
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
