using System.Diagnostics;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Bookmarks.Tests;

/// <summary>
/// Shared (access group) folders: the access levels the lists give, who may write what, the connections and their limits, losing access,
/// the subfolder and copy rules, deleting a folder, and the restart.
/// </summary>
public sealed class SharedFolderTests
{
    private const long Alice = 90000001;
    private const long Bob = 90000002;
    private const long Carol = 90000003;
    private const long Dan = 90000004;
    private const long Eve = 90000005;
    private const long AdminList = 2000000001;
    private const long ManageList = 2000000002;
    private const long UseList = 2000000003;
    private const long ViewList = 2000000004;
    private static readonly BookmarkTarget Station = new(60000001, 1529, 30000142);

    private static AccessLists Lists(params (long Group, int Role)[] roles) => new(roles.ToDictionary(role => role.Group, role => role.Role));

    private static SharedGroups All() => new(AdminList, ManageList, UseList, ViewList);

    /// <summary>Alice holds all four lists as admin, so she may put each on the folder she makes.</summary>
    private static AccessLists AliceLists() => Lists((AdminList, 2), (ManageList, 2), (UseList, 2), (ViewList, 2));

    [PgFact]
    public async Task Losing_view_access_frees_an_active_slot_for_another_known_folder()
    {
        await using var rig = await Rig.CreateAsync();
        var viewer = Lists((ViewList, 0));
        var folders = new List<long>();
        for (var i = 0; i <= BookmarkRules.MaxActiveSharedFolders; i++)
        {
            var id = await SharedFolderAsync(rig);
            folders.Add(id);
            var opened = await rig.Store.AddKnownFolderAsync(Bob, id, true, viewer);
            Assert.Equal(i < BookmarkRules.MaxActiveSharedFolders, opened.Folder.IsActive);
        }
        await rig.Store.UpdateFolderAsync(Alice, folders[0], null, "", All() with { ViewGroupId = null }, AliceLists());

        await rig.Store.SetKnownFolderActiveAsync(Bob, folders[^1], true, viewer);
        var visible = Shared(await rig.Store.ActiveAsync(Bob, viewer));
        Assert.Equal(folders.Skip(1), visible.Where(view => view.IsActive).Select(view => view.Folder.FolderId));
    }

    [PgFact]
    public async Task A_folder_without_view_access_does_not_consume_a_known_slot_after_reload()
    {
        await using var rig = await Rig.CreateAsync();
        var viewer = Lists((ViewList, 0));
        var folders = new List<long>();
        for (var i = 0; i < BookmarkRules.MaxKnownFolders - 1; i++)
        {
            var folder = await SharedFolderAsync(rig);
            folders.Add(folder);
            await rig.Store.AddKnownFolderAsync(Bob, folder, false, viewer);
        }
        var replacement = (await rig.Store.AddFolderAsync(Carol, false, "Replacement", "", All(), AliceLists())).Folder.FolderId;
        var refused = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.AddKnownFolderAsync(Bob, replacement, false, viewer));
        Assert.Equal("TooManyKnownFolders", refused.Code);

        await rig.Store.UpdateFolderAsync(Alice, folders[0], null, "", All() with { ViewGroupId = null }, AliceLists());
        var reopened = rig.Reopen();
        Assert.Equal(BookmarkRules.MaxKnownFolders - 1, (await reopened.KnownFoldersAsync(Bob, viewer)).Count);
        await reopened.AddKnownFolderAsync(Bob, replacement, false, viewer);
        var known = await reopened.KnownFoldersAsync(Bob, viewer);
        Assert.Equal(BookmarkRules.MaxKnownFolders, known.Count);
        Assert.Contains(known, view => view.Folder.FolderId == replacement);
        Assert.DoesNotContain(known, view => view.Folder.FolderId == folders[0]);
        await rig.Store.UpdateFolderAsync(Alice, folders[0], null, "", All(), AliceLists());
        Assert.Equal(known, await reopened.KnownFoldersAsync(Bob, viewer));
    }

    [PgFact]
    public async Task Two_pilots_compete_for_a_shared_slot_freed_by_expiry_before_the_sweep()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        var user = Lists((UseList, 0));
        var expired = await rig.Store.CreateBookmarkAsync(Bob, folder, Station, "Temporary", "", 1, null, user);
        var noManage = await Assert.ThrowsAsync<BookmarkError>(() =>
            rig.Store.MoveBookmarksAsync(Bob, folder, folder, null, [expired.BookmarkId], user));
        Assert.Equal("FolderAccessDenied", noManage.Code);
        await using (var fill = rig.Source.CreateCommand(
            $"INSERT INTO {rig.Schema}.bookmarks(bookmark_id,folder_id,item_id,type_id,location_id,memo,note,creator_id,created_ms) " +
            $"SELECT nextval('{rig.Schema}.bookmark_ids'), $1, 60000001, 1529, 30000142, 'Saved', '', $2, 0 FROM generate_series(1, {BookmarkRules.MaxBookmarksInSharedFolder - 1})"))
        {
            fill.Parameters.Add(new() { Value = folder });
            fill.Parameters.Add(new() { Value = Bob });
            await fill.ExecuteNonQueryAsync();
        }

        rig.Now += 4L * 3_600_000;
        var stale = await Assert.ThrowsAsync<BookmarkError>(() =>
            rig.Store.UpdateBookmarkAsync(Bob, expired.BookmarkId, folder, "Renewed", "", null, folder, 0, user));
        Assert.Equal("BookmarkNotAvailable", stale.Code);

        async Task<bool> SaveAsync(long pilot)
        {
            try
            {
                await rig.Store.CreateBookmarkAsync(pilot, folder, Station, "New location", "", 0, null, user);
                return true;
            }
            catch (BookmarkError error) when (error.Code == "FolderCapacityExceeded")
            {
                return false;
            }
        }

        Assert.Single(await Task.WhenAll(SaveAsync(Bob), SaveAsync(Carol)), saved => saved);
        Assert.Contains((folder, expired.BookmarkId), await rig.Store.ExpireAsync());
    }

    [PgFact]
    public async Task Shared_subfolder_delete_checks_bookmark_ownership_after_a_waiting_save_commits()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        var user = Lists((UseList, 0));
        var subfolder = await rig.Store.CreateSubfolderAsync(Carol, folder, "Shared locations", user);
        var bookmark = await rig.Store.CreateBookmarkAsync(Bob, folder, Station, "Location", "", 0, null, user);

        await using var writer = await rig.Source.OpenConnectionAsync();
        await using var tx = await writer.BeginTransactionAsync();
        await using var save = writer.CreateCommand();
        save.Transaction = tx;
        save.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))";
        save.Parameters.Add(new() { Value = $"bookmarks:{rig.Schema}:folder:{folder}" });
        await save.ExecuteNonQueryAsync();
        save.CommandText = $"UPDATE {rig.Schema}.bookmarks SET subfolder_id=$1 WHERE bookmark_id=$2";
        save.Parameters.Clear();
        save.Parameters.Add(new() { Value = subfolder.SubfolderId });
        save.Parameters.Add(new() { Value = bookmark.BookmarkId });
        Assert.Equal(1, await save.ExecuteNonQueryAsync());

        var deleting = rig.Store.DeleteSubfolderAsync(Carol, folder, subfolder.SubfolderId, user);
        await WaitForBlockedWriters(rig, writer.ProcessID, 1);
        await tx.CommitAsync();

        var refused = await Assert.ThrowsAsync<BookmarkError>(() => deleting);
        Assert.Equal("CouldNotDeleteBookmarksInSubfolder", refused.Code);
        var survivor = Assert.Single((await rig.Store.ActiveAsync(Alice, AliceLists())).Bookmarks);
        Assert.Equal(bookmark with { SubfolderId = subfolder.SubfolderId }, survivor);
    }

    [PgFact]
    public async Task An_edit_waiting_for_a_move_cannot_restore_the_source_folder()
    {
        await using var rig = await Rig.CreateAsync();
        var from = await SharedFolderAsync(rig);
        var to = await SharedFolderAsync(rig);
        var bookmark = await rig.Store.CreateBookmarkAsync(Alice, from, Station, "Original", "", 0, null, AliceLists());
        await using var blocker = await rig.Source.OpenConnectionAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await using var move = blocker.CreateCommand();
        move.CommandText = $"UPDATE {rig.Schema}.bookmarks SET folder_id=$1 WHERE bookmark_id=$2";
        move.Parameters.Add(new() { Value = to });
        move.Parameters.Add(new() { Value = bookmark.BookmarkId });
        Assert.Equal(1, await move.ExecuteNonQueryAsync());

        var edit = rig.Store.UpdateBookmarkAsync(Bob, bookmark.BookmarkId, from, "Renamed", "", null, from, null, Lists((ManageList, 0)));
        await WaitForBlockedWriters(rig, blocker.ProcessID, 1);
        await tx.CommitAsync();
        var refused = await Assert.ThrowsAsync<BookmarkError>(() => edit);
        Assert.Equal("BookmarkNotAvailable", refused.Code);
        Assert.Equal(bookmark with { FolderId = to }, Assert.Single((await rig.Store.ActiveAsync(Alice, AliceLists())).Bookmarks));
    }

    [PgFact]
    public async Task Two_writers_can_create_only_one_last_shared_subfolder()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        for (var i = 1; i < BookmarkRules.MaxSubfolders; i++)
            await rig.Store.CreateSubfolderAsync(Alice, folder, $"Group {i}", AliceLists());

        await using var blocker = await rig.Source.OpenConnectionAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await using var gate = blocker.CreateCommand();
        gate.CommandText = $"LOCK TABLE {rig.Schema}.subfolders IN SHARE MODE";
        await gate.ExecuteNonQueryAsync();
        var first = rig.Store.CreateSubfolderAsync(Alice, folder, "First", AliceLists());
        await WaitForBlockedWriters(rig, blocker.ProcessID, 1);
        var second = rig.Store.CreateSubfolderAsync(Bob, folder, "Second", Lists((UseList, 0)));
        await WaitForBlockedWriters(rig, blocker.ProcessID, 2);
        await tx.CommitAsync();

        await first;
        var refused = await Assert.ThrowsAsync<BookmarkError>(() => second);
        Assert.Equal("MaxSubfolders", refused.Code);
        Assert.Equal(BookmarkRules.MaxSubfolders, (await rig.Store.ActiveAsync(Alice, AliceLists())).Subfolders.Count);
    }

    private static async Task WaitForBlockedWriters(Rig rig, int blocker, int expected)
    {
        // Include indirect waiters: the second creator can be waiting on the first one's folder lock.
        await using var command = rig.Source.CreateCommand("""
            WITH RECURSIVE waiting(pid) AS (
                SELECT $1::int UNION
                SELECT a.pid FROM pg_stat_activity a JOIN waiting w ON w.pid = ANY(pg_blocking_pids(a.pid))
            )
            SELECT count(*) - 1 FROM waiting
            """);
        command.Parameters.Add(new() { Value = blocker });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((long)(await command.ExecuteScalarAsync(timeout.Token))! < expected)
            await Task.Delay(10, timeout.Token);
    }

    [PgFact]
    public async Task Multiple_copies_use_one_insert_and_keep_source_order_and_payloads()
    {
        await using var rig = await Rig.CreateAsync();
        var from = await SharedFolderAsync(rig);
        var to = Assert.Single((await rig.Store.ActiveAsync(Bob)).Folders).Folder.FolderId;
        var sub = await rig.Store.CreateSubfolderAsync(Bob, to, "Copies");
        var first = await rig.Store.CreateBookmarkAsync(Alice, from, Station, "Station", "", 0, null, AliceLists());
        var second = await rig.Store.CreateBookmarkAsync(Alice, from, new(null, 5, Station.LocationId, 1, 2, 3),
            "Point", "Note", BookmarkRules.Expiry4Hours, null, AliceLists());
        rig.Now++;
        using var operation = new Activity("copy bookmarks").Start();
        var writes = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentId == operation.Id && activity.GetTagItem("db.query.text") is string sql &&
                    (sql.Contains($"INSERT INTO {rig.Schema}.bookmarks", StringComparison.Ordinal) ||
                     sql.StartsWith("SELECT nextval", StringComparison.Ordinal)))
                    Interlocked.Increment(ref writes);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var result = await rig.Store.CopyBookmarksAsync(Bob, from, to, sub.SubfolderId,
            [second.BookmarkId, first.BookmarkId, second.BookmarkId, -1], Lists((ViewList, 0)));
        var copies = result.Rows;

        Assert.Equal(1, writes);
        Assert.Equal(2, copies.Count);
        Assert.True(second.BookmarkId < copies[0].BookmarkId && copies[0].BookmarkId < copies[1].BookmarkId);
        Assert.Equal(new[] { first, second }.Select((source, i) => source with
        {
            BookmarkId = copies[i].BookmarkId, FolderId = to, SubfolderId = sub.SubfolderId, CreatorId = Bob, CreatedMs = rig.Now,
        }), copies);
        Assert.Equal(copies.ToArray(), (await rig.Store.ActiveAsync(Bob)).Bookmarks.ToArray());
    }

    [PgFact]
    public async Task A_character_creates_at_most_30_folders_counting_its_default_folder()
    {
        await using var rig = await Rig.CreateAsync();
        for (var i = 0; i < BookmarkRules.MaxCreatedFolders - 1; i++)
            await rig.Store.AddFolderAsync(Bob, true, $"Folder {i}", "");

        var refused = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.AddFolderAsync(Bob, true, "one too many", ""));
        Assert.Equal("TooManyCreatedFolders", refused.Code);
        Assert.Equal(BookmarkRules.MaxCreatedFolders, (await rig.Store.KnownFoldersAsync(Bob)).Count);
    }

    [PgFact]
    public async Task Expiry_removes_a_shared_bookmark_on_its_time_and_answers_the_removed_ids()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        var short_ = await rig.Store.CreateBookmarkAsync(Alice, folder, Station, "short", "", BookmarkRules.Expiry4Hours, null, AliceLists());
        var kept = await rig.Store.CreateBookmarkAsync(Alice, folder, Station, "kept", "", BookmarkRules.ExpiryNone, null, AliceLists());

        Assert.Empty(await rig.Store.ExpireAsync());
        rig.Now += 5L * 3_600_000;
        var removed = await rig.Store.ExpireAsync();

        Assert.Equal([(folder, short_.BookmarkId)], removed);
        var remaining = await rig.Store.ActiveAsync(Alice, AliceLists());
        Assert.Equal([kept.BookmarkId], remaining.Bookmarks.Where(bookmark => bookmark.FolderId == folder).Select(bookmark => bookmark.BookmarkId));
    }

    [PgFact]
    public async Task Connected_folders_of_a_group_are_the_ones_whose_lists_include_it()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        await rig.Store.AddKnownFolderAsync(Bob, folder, true, Lists((ViewList, 0)));

        // the creator is connected too (its folder is active for it)
        Assert.Equal([(folder, Alice), (folder, Bob)], await rig.Store.ConnectedFoldersUsingAsync(ViewList));
        Assert.Equal([(folder, Alice), (folder, Bob)], await rig.Store.ConnectedFoldersUsingAsync(AdminList));
        Assert.Empty(await rig.Store.ConnectedFoldersUsingAsync(3000000009));
    }

    /// <summary>The shared folders in an active view (each character also has its default personal folder).</summary>
    private static List<FolderView> Shared(ActiveBookmarks active) => active.Folders.Where(view => !view.Folder.IsPersonal).ToList();

    private static async Task<long> SharedFolderAsync(Rig rig, string name = "Shared")
    {
        var folder = await rig.Store.AddFolderAsync(Alice, false, name, "fleet", All(), AliceLists());
        return folder.Folder.FolderId;
    }

    [PgFact]
    public async Task Admin_folder_search_returns_only_shared_folders_for_held_admin_lists()
    {
        await using var rig = await Rig.CreateAsync();
        var shared = await SharedFolderAsync(rig);
        var personal = await rig.Store.AddFolderAsync(Alice, true, "Personal", "");

        var folders = await rig.Store.AdminFoldersAsync(Alice, AliceLists());
        Assert.Contains(folders, view => view.Folder.FolderId == shared);
        Assert.DoesNotContain(folders, view => view.Folder.FolderId == personal.Folder.FolderId);
        Assert.DoesNotContain(await rig.Store.AdminFoldersAsync(Bob, Lists()), view => view.Folder.FolderId == shared);
    }

    [PgFact]
    public async Task A_shared_folder_needs_an_admin_list_and_lists_the_creator_may_assign()
    {
        await using var rig = await Rig.CreateAsync();

        var noAdmin = await Assert.ThrowsAsync<BookmarkError>(() =>
            rig.Store.AddFolderAsync(Alice, false, "Shared", "", new SharedGroups(null, ManageList, null, null), AliceLists()));
        Assert.Equal("AdminAccessRequired", noAdmin.Code);
        var member = await Assert.ThrowsAsync<BookmarkError>(() =>
            rig.Store.AddFolderAsync(Alice, false, "Shared", "", All(), Lists((AdminList, 0), (ManageList, 2), (UseList, 2), (ViewList, 2))));
        Assert.Equal("AccessListNotAssignable", member.Code);

        var folder = await rig.Store.AddFolderAsync(Alice, false, "  Shared  ", "fleet", All(), AliceLists());
        Assert.Equal(FolderAccess.Admin, folder.AccessLevel);
        Assert.False(folder.Folder.IsPersonal);
        Assert.Equal("Shared", folder.Folder.Name);
        Assert.Equal(ViewList, folder.Folder.Groups!.ViewGroupId);
        Assert.True(folder.IsActive);

        await rig.Store.ForgetGroupAsync(ViewList);
        await rig.Store.ForgetGroupAsync(AdminList);
        var groups = (await rig.Store.FolderInfoAsync(Alice, folder.Folder.FolderId, AliceLists())).Folder.Groups!;
        Assert.Equal((AdminList, (long?)ManageList, (long?)UseList, (long?)null), (groups.AdminGroupId, groups.ManageGroupId, groups.UseGroupId, groups.ViewGroupId));
    }

    [PgFact]
    public async Task The_level_a_list_gives_decides_what_the_character_may_do_in_the_folder()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        var viewer = Lists((ViewList, 0));
        var user = Lists((UseList, 0));
        var manager = Lists((ManageList, 0));

        Assert.Equal(FolderAccess.View, (await rig.Store.FolderInfoAsync(Bob, folder, viewer)).AccessLevel);
        Assert.Equal(FolderAccess.Use, (await rig.Store.FolderInfoAsync(Carol, folder, user)).AccessLevel);
        Assert.Equal(FolderAccess.Manage, (await rig.Store.FolderInfoAsync(Dan, folder, manager)).AccessLevel);
        var denied = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.FolderInfoAsync(Eve, folder, Lists()));
        Assert.Equal("FolderAccessDenied", denied.Code);

        var made = await rig.Store.CreateBookmarkAsync(Carol, folder, Station, "Jita", "", 0, null, user);
        Assert.Equal(Carol, made.CreatorId);
        var refused = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.CreateBookmarkAsync(Bob, folder, Station, "Jita", "", 0, null, viewer));
        Assert.Equal("FolderAccessDenied", refused.Code);
    }

    [PgFact]
    public async Task Only_the_admin_renames_and_sets_the_lists_and_only_the_admin_deletes_the_folder()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);

        var user = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.UpdateFolderAsync(Carol, folder, "Renamed", "", null, Lists((UseList, 0))));
        Assert.Equal("AdminAccessRequired", user.Code);
        var viewer = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.DeleteFolderAsync(Bob, folder, Lists((ViewList, 0))));
        Assert.Equal("AdminAccessRequired", viewer.Code);

        var renamed = await rig.Store.UpdateFolderAsync(Alice, folder, "Renamed", "d", All(), AliceLists());
        Assert.Equal("Renamed", renamed.View.Folder.Name);
        var emptied = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.UpdateFolderAsync(Alice, folder, "x", "", new SharedGroups(null, null, null, null), AliceLists()));
        Assert.Equal("AdminAccessRequired", emptied.Code);
    }

    [PgFact]
    public async Task A_connection_holds_the_folder_and_the_shared_active_limit_is_three()
    {
        await using var rig = await Rig.CreateAsync();
        var first = await SharedFolderAsync(rig, "One");
        var second = await SharedFolderAsync(rig, "Two");
        var third = await SharedFolderAsync(rig, "Three");
        var fourth = await SharedFolderAsync(rig, "Four");
        var viewer = Lists((ViewList, 0));
        await rig.Store.CreateBookmarkAsync(Alice, first, Station, "Jita", "", 0, null, AliceLists());

        var opened = await rig.Store.AddKnownFolderAsync(Bob, first, true, viewer);
        Assert.True(opened.Folder.IsActive);
        Assert.Single(opened.Bookmarks);
        await rig.Store.AddKnownFolderAsync(Bob, second, true, viewer);
        await rig.Store.AddKnownFolderAsync(Bob, third, true, viewer);
        var overLimit = await rig.Store.AddKnownFolderAsync(Bob, fourth, true, viewer);
        Assert.False(overLimit.Folder.IsActive);
        var setActive = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.SetKnownFolderActiveAsync(Bob, fourth, true, viewer));
        Assert.Equal("TooManyActiveFolders", setActive.Code);

        var active = await rig.Store.ActiveAsync(Bob, viewer);
        var shared = Shared(active);
        Assert.Equal(4, shared.Count);
        Assert.Equal(new[] { first, second, third }.OrderBy(id => id),
            shared.Where(view => view.IsActive).Select(view => view.Folder.FolderId).OrderBy(id => id));
        Assert.Equal(fourth, Assert.Single(shared, view => !view.IsActive).Folder.FolderId);
        Assert.Contains(Bob, await rig.Store.ActiveViewersAsync(first, Alice));
        Assert.DoesNotContain(Alice, await rig.Store.ActiveViewersAsync(first, Alice));
    }

    [PgFact]
    public async Task A_character_that_loses_its_list_no_longer_sees_the_folder()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        await rig.Store.AddKnownFolderAsync(Bob, folder, true, Lists((ViewList, 0)));
        Assert.Single(Shared(await rig.Store.ActiveAsync(Bob, Lists((ViewList, 0)))));

        var active = await rig.Store.ActiveAsync(Bob, Lists());

        Assert.Empty(Shared(active));
        // the connection stays, but the level the lists now give is none: no update reaches Bob
        Assert.Equal(FolderAccess.None, await rig.Store.LevelAsync(folder, Bob, Lists()));
        var denied = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.FolderInfoAsync(Bob, folder, Lists()));
        Assert.Equal("FolderAccessDenied", denied.Code);
    }

    [PgFact]
    public async Task A_user_edits_and_deletes_only_its_own_bookmarks_and_a_manager_edits_all()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        var user = Lists((UseList, 0));
        var manager = Lists((ManageList, 0));
        var mine = await rig.Store.CreateBookmarkAsync(Carol, folder, Station, "mine", "", 0, null, user);
        var theirs = await rig.Store.CreateBookmarkAsync(Alice, folder, Station, "theirs", "", 0, null, AliceLists());

        var deleted = await rig.Store.DeleteBookmarksAsync(Carol, folder, [mine.BookmarkId, theirs.BookmarkId], user);
        Assert.Equal([mine.BookmarkId], deleted);

        var denied = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.UpdateBookmarkAsync(Carol, theirs.BookmarkId, folder, "x", "", null, folder, null, user));
        Assert.Equal("FolderAccessDenied", denied.Code);
        var edited = await rig.Store.UpdateBookmarkAsync(Dan, theirs.BookmarkId, folder, "edited", "", null, folder, null, manager);
        Assert.Equal("edited", edited.Memo);
        Assert.Equal([theirs.BookmarkId], await rig.Store.DeleteBookmarksAsync(Dan, folder, [theirs.BookmarkId], manager));
    }

    [PgFact]
    public async Task A_subfolder_is_made_by_a_user_but_its_bookmarks_must_all_be_its_own_to_delete_it()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        var user = Lists((UseList, 0));
        var manager = Lists((ManageList, 0));
        var subfolder = await rig.Store.CreateSubfolderAsync(Carol, folder, "Carol's", user);
        Assert.Equal(Carol, subfolder.CreatorId);
        await rig.Store.CreateBookmarkAsync(Alice, folder, Station, "theirs", "", 0, subfolder.SubfolderId, AliceLists());

        var refused = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.DeleteSubfolderAsync(Carol, folder, subfolder.SubfolderId, user));
        Assert.Equal("CouldNotDeleteBookmarksInSubfolder", refused.Code);
        var viewer = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.CreateSubfolderAsync(Bob, folder, "x", Lists((ViewList, 0))));
        Assert.Equal("FolderAccessDenied", viewer.Code);

        var removed = await rig.Store.DeleteSubfolderAsync(Dan, folder, subfolder.SubfolderId, manager);
        Assert.Single(removed);
    }

    [PgFact]
    public async Task Copying_from_a_viewed_folder_makes_the_copy_its_maker_owns()
    {
        await using var rig = await Rig.CreateAsync();
        var shared = await SharedFolderAsync(rig);
        var source = await rig.Store.CreateBookmarkAsync(Alice, shared, Station, "Jita", "", 0, null, AliceLists());
        var bobPersonal = (await rig.Store.ActiveAsync(Bob)).Folders.Single().Folder.FolderId;

        var copies = await rig.Store.CopyBookmarksAsync(Bob, shared, bobPersonal, null, [source.BookmarkId], Lists((ViewList, 0)));

        var copy = Assert.Single(copies.Rows);
        Assert.Equal(Bob, copy.CreatorId);
        Assert.Equal(bobPersonal, copy.FolderId);
        Assert.NotEqual(source.BookmarkId, copy.BookmarkId);
    }

    [PgFact]
    public async Task A_shared_folder_holds_500_bookmarks_and_refuses_the_501st()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        var manager = Lists((ManageList, 0));
        for (var i = 0; i < BookmarkRules.MaxBookmarksInSharedFolder; i++)
            await rig.Store.CreateBookmarkAsync(Dan, folder, Station, $"b{i}", "", 0, null, manager);

        var full = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.CreateBookmarkAsync(Dan, folder, Station, "over", "", 0, null, manager));
        Assert.Equal("FolderCapacityExceeded", full.Code);
    }

    [PgFact]
    public async Task Bulk_copy_and_move_return_the_rows_that_fit_and_the_capacity_dialog()
    {
        await using var rig = await Rig.CreateAsync();
        var destination = await SharedFolderAsync(rig);
        var source = Assert.Single(await rig.Store.KnownFoldersAsync(Alice, AliceLists()), view => view.Folder.IsPersonal).Folder.FolderId;
        for (var i = 1; i < BookmarkRules.MaxBookmarksInSharedFolder; i++)
            await rig.Store.CreateBookmarkAsync(Alice, destination, Station, "Location", "", 0, null, AliceLists());
        var first = await rig.Store.CreateBookmarkAsync(Alice, source, Station, "First", "", 0, null);
        var second = await rig.Store.CreateBookmarkAsync(Alice, source, Station, "Second", "", 0, null);
        IService service = new AccessGroupBookmarkMgrService(rig.Store, (_, _) => ValueTask.FromResult<BookmarkTarget?>(null),
            (_, _) => ValueTask.FromResult(AliceLists()), null);
        var session = new ClientSession { CharacterId = Alice };
        async Task<IReadOnlyList<PyValue>> Transfer(string method)
        {
            var reply = Assert.IsType<PyList>(await service.CallAsync(new ServiceCall
            {
                Method = method,
                Session = session,
                Args = [new PyLong(source), new PyLong(destination), PyNone.Instance,
                    new PyList([new PyLong(first.BookmarkId), new PyLong(second.BookmarkId)])],
            })).Items;
            Assert.Equal(2, reply.Count);
            var notice = Assert.IsType<PyList>(reply[1]).Items;
            Assert.Equal(new PyStr("CannotCreateMoreBookmarksInFolder"), notice[0]);
            Assert.Equal(new PyInt(BookmarkRules.MaxBookmarksInSharedFolder), Assert.Single(Assert.IsType<PyDict>(notice[1]).Entries).Value);
            return reply;
        }

        var copied = await Transfer("CopyBookmarksToFolderAndSubfolder");
        Assert.Single(Assert.IsType<PyDict>(copied[0]).Entries);
        var copiedRow = Assert.Single((await rig.Store.ActiveAsync(Alice, AliceLists())).Bookmarks,
            bookmark => bookmark.FolderId == destination && bookmark.Memo == "First");
        Assert.NotEqual(first.BookmarkId, copiedRow.BookmarkId);
        await rig.Store.DeleteBookmarksAsync(Alice, destination, [copiedRow.BookmarkId], AliceLists());

        var moved = await Transfer("MoveBookmarksToFolderAndSubfolder");
        Assert.Single(Assert.IsType<PyList>(moved[0]).Items);
        var saved = (await rig.Store.ActiveAsync(Alice, AliceLists())).Bookmarks;
        Assert.Equal(first with { FolderId = destination }, Assert.Single(saved, bookmark => bookmark.BookmarkId == first.BookmarkId));
        Assert.Equal(second, Assert.Single(saved, bookmark => bookmark.BookmarkId == second.BookmarkId));
        Assert.Empty(Assert.IsType<PyDict>((await Transfer("CopyBookmarksToFolderAndSubfolder"))[0]).Entries);
    }

    [PgFact]
    public async Task Deleting_the_folder_returns_all_connections_and_removes_the_folder()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        await rig.Store.AddKnownFolderAsync(Bob, folder, true, Lists((ViewList, 0)));
        await rig.Store.AddKnownFolderAsync(Carol, folder, false, Lists((UseList, 0)));

        var viewers = await rig.Store.DeleteFolderAsync(Alice, folder, AliceLists());

        Assert.Equal([Bob, Carol], viewers);
        var gone = await Assert.ThrowsAsync<BookmarkError>(() => rig.Store.FolderInfoAsync(Alice, folder, AliceLists()));
        Assert.Equal("BookmarkFolderNoLongerThere", gone.Code);
    }

    [PgFact]
    public async Task The_shared_folders_and_connections_survive_a_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var folder = await SharedFolderAsync(rig);
        await rig.Store.AddKnownFolderAsync(Bob, folder, true, Lists((ViewList, 0)));

        var restarted = rig.Reopen();

        var active = await restarted.ActiveAsync(Bob, Lists((ViewList, 0)));
        Assert.Equal(folder, Assert.Single(Shared(active)).Folder.FolderId);
        Assert.Equal(FolderAccess.View, Assert.Single(Shared(active)).AccessLevel);
    }
}
