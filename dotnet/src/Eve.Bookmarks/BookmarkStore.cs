using System.Text.RegularExpressions;
using Eve.Data;
using Npgsql;

namespace Eve.Bookmarks;

/// <summary>
/// A bookmark refusal. <see cref="Code"/> is the client's user error (the reference's <c>bookmarkError</c> code); <see cref="Notice"/> is the
/// text shown when the client needs one (the reference's text is the code alone, so a few carry their own).
/// </summary>
public sealed class BookmarkError(string code, string? notice = null) : Exception(code)
{
    public string Code { get; } = code;

    public string? Notice { get; } = notice;
}

public sealed record BookmarkFolder(long FolderId, long OwnerId, string Name, string Description, bool IsPersonal, bool IsActive, long CreatedMs,
    SharedGroups? Groups = null);

public sealed record FolderConnection(long CharacterId, bool IsActive);

public sealed record FolderUpdate(BookmarkFolder Previous, FolderView View, IReadOnlyList<FolderConnection> Connections);

public sealed record BookmarkSubfolder(long SubfolderId, long FolderId, string Name, long CreatorId, long CreatedMs);

public sealed record Bookmark(long BookmarkId, long FolderId, long? SubfolderId, long? ItemId, int TypeId, long LocationId,
    string Memo, string Note, long CreatorId, long CreatedMs, long? ExpiryMs, double? X = null, double? Y = null, double? Z = null);

public sealed record BookmarkTransfer(IReadOnlyList<Bookmark> Rows, int? CapacityReached = null);

/// <summary>The place a static bookmark points at: a station, a solar system (its own location).</summary>
public sealed record BookmarkTarget(long? ItemId, int TypeId, long LocationId, double? X = null, double? Y = null, double? Z = null);

/// <summary>A folder with what the client shows of it: the character's access level to it, its active state.</summary>
public sealed record FolderView(BookmarkFolder Folder, int AccessLevel, bool IsActive);

/// <summary>The character's active view; <see cref="Expired"/> lists the bookmarks the read removed as expired (folder and bookmark ids).</summary>
public sealed record ActiveBookmarks(IReadOnlyList<FolderView> Folders, IReadOnlyList<Bookmark> Bookmarks, IReadOnlyList<BookmarkSubfolder> Subfolders,
    IReadOnlyList<(long FolderId, long BookmarkId)>? Expired = null);

/// <summary>What a folder change answers the client with: the folder and, when it is active, its bookmarks and subfolders.</summary>
public sealed record FolderOpened(FolderView Folder, IReadOnlyList<Bookmark> Bookmarks, IReadOnlyList<BookmarkSubfolder> Subfolders);

/// <summary>The limits and text rules of the reference (<c>bookmarkConstants.js</c>, <c>bookmarkRuntimeState.js</c>).</summary>
public static class BookmarkRules
{
    public const int MaxActivePersonalFolders = 5;
    public const int MaxActiveSharedFolders = 3;
    public const int MaxKnownFolders = 30;
    public const int MaxCreatedFolders = 30;
    public const int MaxSubfolders = 30;
    public const int MaxBookmarksInPersonalFolder = 3000;
    public const int MaxBookmarksInSharedFolder = 500;
    public const long SharedBookmarkDelayMs = 120_000;
    public const int MaxFolderNameLength = 40;
    public const int MaxBookmarkNameLength = 100;
    public const int MaxDescriptionLength = 3900;
    public const int AccessPersonal = 1;
    public const int AccessNone = 0;

    public const int ExpiryNone = 0;
    public const int Expiry4Hours = 1; // The V24 client label and EveJS reference both specify four hours.
    public const int Expiry2Days = 2;
    public const int Expiry24Hours = 3;

    public const string DefaultFolderName = "Personal Locations";

    public static readonly IReadOnlySet<long> DisabledSystems = new HashSet<long> { 30_100_000 };

    /// <summary>The expiry an expiry mode gives a bookmark made at <paramref name="nowMs"/>, or null for none (the reference's <c>translateExpiryToFiletime</c>).</summary>
    public static long? ExpiryMs(int mode, long nowMs) => mode switch
    {
        Expiry4Hours => nowMs + 4L * 3_600_000,
        Expiry24Hours => nowMs + 24L * 3_600_000,
        Expiry2Days => nowMs + 48L * 3_600_000,
        _ => null,
    };

    /// <summary>The text as stored: trimmed and cut to <paramref name="max"/>, or the fallback when empty.</summary>
    public static string Name(string? value, int max, string fallback)
    {
        var text = (value ?? fallback).Trim();
        if (text.Length > max) text = text[..max];
        return text.Length == 0 ? fallback : text;
    }

    /// <summary>A description as stored: not trimmed, cut to the limit.</summary>
    public static string Description(string? value) =>
        value is null ? "" : value.Length > MaxDescriptionLength ? value[..MaxDescriptionLength] : value;
}

/// <summary>
/// Character-scoped operations run under a transaction and character lock, serializing default-folder creation and per-character limits.
/// Writes that add bookmarks to shared folders also lock the target while checking capacity. Expiry cleanup removes overdue bookmarks globally.
/// Access rules are in <see cref="FolderAccess"/>.
/// </summary>
public sealed partial class BookmarkStore
{
    public const string DefaultSchema = "bookmarks";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;
    private readonly Func<long> _nowMs;

    public BookmarkStore(NpgsqlDataSource source, string schema, Func<long> nowMs)
    {
        if (!Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        _source = source;
        _schema = schema;
        _nowMs = nowMs;
    }

    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(BookmarkStore).Assembly, "Migrations");

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    public bool IsUsable(Bookmark bookmark, long characterId) => bookmark.CreatorId == characterId || bookmark.CreatedMs <= 0 ||
        bookmark.CreatedMs + BookmarkRules.SharedBookmarkDelayMs < _nowMs();

    /// <summary>The folders the character has in its list (its personal folders and its shared connections), with their active state.</summary>
    public Task<IReadOnlyList<FolderView>> KnownFoldersAsync(long characterId, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, (connection, tx) =>
            KnownViewsAsync(connection, tx, characterId, lists ?? AccessLists.Empty, token), token);

    /// <summary>The character's known folders, with contents only from active folders; expired bookmarks are removed first.</summary>
    public Task<ActiveBookmarks> ActiveAsync(long characterId, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            var expired = await DeleteExpiredAsync(connection, tx, token);
            var folders = await KnownViewsAsync(connection, tx, characterId, lists ?? AccessLists.Empty, token);
            var ids = folders.Where(view => view.IsActive).Select(view => view.Folder.FolderId).ToArray();
            return new ActiveBookmarks(folders, await BookmarksInAsync(connection, tx, ids, token), await SubfoldersInAsync(connection, tx, ids, token), expired);
        }, token);

    /// <summary>Reads one usable bookmark for movement. Expiry cleanup is owned by the regular upkeep and folder reads.</summary>
    public async Task<Bookmark?> FindUsableBookmarkAsync(long characterId, long bookmarkId, AccessLists lists, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null,
            $"SELECT {BookmarkColumnsB}, {FolderColumnsF} FROM {_schema}.bookmarks b JOIN {_schema}.folders f ON f.folder_id=b.folder_id " +
            "WHERE b.bookmark_id=$1 AND (b.expiry_ms IS NULL OR b.expiry_ms>$3) AND " +
            $"((f.is_personal AND f.owner_id=$2 AND f.known AND f.is_active) OR (NOT f.is_personal AND EXISTS (" +
            $"SELECT 1 FROM {_schema}.connections c WHERE c.folder_id=f.folder_id AND c.character_id=$2 AND c.is_active)))",
            bookmarkId, characterId, _nowMs());
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token) || !FolderAccess.CanView(FolderAccess.LevelOf(ReadFolder(reader, offset: 14), characterId, lists)))
            return null;
        var bookmark = ReadBookmark(reader);
        return IsUsable(bookmark, characterId) ? bookmark : null;
    }

    /// <summary>The folders the character searches as admin: its personal folders and the shared folders whose admin list it holds.</summary>
    public Task<IReadOnlyList<FolderView>> AdminFoldersAsync(long characterId, AccessLists? lists = null, CancellationToken token = default)
    {
        var access = lists ?? AccessLists.Empty;
        var heldLists = access.RoleByGroup.Keys.ToArray();
        return InTransactionAsync(characterId, (connection, tx) =>
            ViewsAsync(connection, tx, characterId, access,
                "NOT f.is_personal AND f.admin_group_id = ANY($2)", token, heldLists), token);
    }

    /// <summary>One folder the character can see, with its level and state; a folder it cannot see is refused as access denied.</summary>
    public Task<FolderView> FolderInfoAsync(long characterId, long folderId, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            var level = RequireLevel(folder, characterId, lists ?? AccessLists.Empty, FolderAccess.CanView);
            var active = folder.IsPersonal ? folder.IsActive : await ConnectionActiveAsync(connection, tx, folderId, characterId, token);
            return new FolderView(folder, level, active);
        }, token);

    /// <summary>
    /// A personal folder, known to the character and active when the active limit allows it (the reference's <c>addFolder</c>), or a shared
    /// folder on the access lists given: the admin list is required, and each list must be one the character may assign.
    /// </summary>
    public Task<FolderView> AddFolderAsync(long characterId, bool isPersonal, string? name, string? description, SharedGroups? groups = null,
        AccessLists? lists = null, CancellationToken token = default)
    {
        var access = lists ?? AccessLists.Empty;
        if (!isPersonal)
        {
            if (groups?.AdminGroupId is null) throw new BookmarkError("AdminAccessRequired");
            RequireAssignable(groups, access);
        }
        return InTransactionAsync(characterId, async (connection, tx) =>
        {
            if (await CountAsync(connection, tx, $"SELECT count(*) FROM {_schema}.folders WHERE owner_id=$1", token, characterId) >= BookmarkRules.MaxCreatedFolders)
                throw new BookmarkError("TooManyCreatedFolders", "You have created too many bookmark folders.");
            var known = await KnownViewsAsync(connection, tx, characterId, access, token, includeHidden: true);
            await MakeRoomForKnownFolderAsync(connection, tx, characterId, known, token);
            var folderId = await NextIdAsync(connection, tx, token);
            var now = _nowMs();
            var folderName = BookmarkRules.Name(name, BookmarkRules.MaxFolderNameLength, BookmarkRules.DefaultFolderName);
            if (isPersonal)
            {
                var active = await ActiveCountAsync(connection, tx, characterId, token) < BookmarkRules.MaxActivePersonalFolders;
                var folder = new BookmarkFolder(folderId, characterId, folderName, BookmarkRules.Description(description), true, active, now);
                await Execute(connection, tx,
                    $"INSERT INTO {_schema}.folders(folder_id,owner_id,folder_name,description,is_personal,known,is_active,created_ms) VALUES($1,$2,$3,$4,true,true,$5,$6)",
                    token, folderId, characterId, folder.Name, folder.Description, active, now);
                return new FolderView(folder, BookmarkRules.AccessPersonal, active);
            }
            var shared = new BookmarkFolder(folderId, characterId, folderName, BookmarkRules.Description(description), false, false, now, groups);
            await Execute(connection, tx,
                $"INSERT INTO {_schema}.folders(folder_id,owner_id,folder_name,description,is_personal,known,is_active,created_ms,admin_group_id,manage_group_id,use_group_id,view_group_id) VALUES($1,$2,$3,$4,false,false,false,$5,$6,$7,$8,$9)",
                token, folderId, characterId, shared.Name, shared.Description, now, groups!.AdminGroupId, groups.ManageGroupId, groups.UseGroupId, groups.ViewGroupId);
            var connected = await SharedActiveCountAsync(connection, tx, characterId, access, token) < BookmarkRules.MaxActiveSharedFolders;
            await Execute(connection, tx, $"INSERT INTO {_schema}.connections(folder_id,character_id,is_active) VALUES($1,$2,$3)", token, folderId, characterId, connected);
            return new FolderView(shared, FolderAccess.LevelOf(shared, characterId, access), connected);
        }, token);
    }

    /// <summary>
    /// Renames a folder, sets its description and, for a shared folder, its lists (an empty name keeps the old one). Only the admin changes it.
    /// Answers the folder with the character's level after the change (none when the change took its access away).
    /// </summary>
    public Task<FolderUpdate> UpdateFolderAsync(long characterId, long folderId, string? name, string? description, SharedGroups? groups = null,
        AccessLists? lists = null, CancellationToken token = default)
    {
        var access = lists ?? AccessLists.Empty;
        return InTransactionAsync(characterId, async (connection, tx) =>
        {
            await LockFolderAsync(connection, tx, _schema, folderId, token);
            var folder = await FolderOfAsync(connection, tx, folderId, token, forUpdate: true);
            RequireAdmin(folder, characterId, access);
            if (groups is not null && !folder.IsPersonal)
            {
                if (groups.AdminGroupId is null) throw new BookmarkError("AdminAccessRequired");
                RequireAssignable(groups, access);
            }
            var updated = folder with
            {
                Name = BookmarkRules.Name(name, BookmarkRules.MaxFolderNameLength, folder.Name),
                Description = BookmarkRules.Description(description),
                Groups = folder.IsPersonal || groups is null ? folder.Groups : groups,
            };
            await Execute(connection, tx,
                $"UPDATE {_schema}.folders SET folder_name=$2, description=$3, admin_group_id=$4, manage_group_id=$5, use_group_id=$6, view_group_id=$7 WHERE folder_id=$1",
                token, folderId, updated.Name, updated.Description, updated.Groups?.AdminGroupId, updated.Groups?.ManageGroupId,
                updated.Groups?.UseGroupId, updated.Groups?.ViewGroupId);
            var active = updated.IsPersonal ? updated.IsActive : await ConnectionActiveAsync(connection, tx, folderId, characterId, token);
            var viewers = updated.IsPersonal ? [] : await FolderConnectionsAsync(connection, tx, folderId, characterId, token);
            return new FolderUpdate(folder, new FolderView(updated, FolderAccess.LevelOf(updated, characterId, access), active), viewers);
        }, token);
    }

    /// <summary>Deletes the folder and returns other characters who knew it for the service's post-response deletion notice.</summary>
    public Task<IReadOnlyList<long>> DeleteFolderAsync(long characterId, long folderId, AccessLists? lists = null, CancellationToken token = default)
    {
        var access = lists ?? AccessLists.Empty;
        return InTransactionAsync<IReadOnlyList<long>>(characterId, async (connection, tx) =>
        {
            await LockFolderAsync(connection, tx, _schema, folderId, token);
            var folder = await FolderOfAsync(connection, tx, folderId, token, forUpdate: true);
            RequireAdmin(folder, characterId, access);
            var viewers = await IdsAsync(connection, tx,
                $"SELECT character_id FROM {_schema}.connections WHERE folder_id=$1 AND character_id<>$2 ORDER BY character_id",
                token, folderId, characterId);
            await Execute(connection, tx, $"DELETE FROM {_schema}.folders WHERE folder_id=$1", token, folderId);
            return viewers;
        }, token);
    }

    /// <summary>
    /// Puts a folder in the character's list and active when the active limit allows it (the reference's <c>addKnownFolder</c>). A shared
    /// folder needs a level that can view it.
    /// </summary>
    public Task<FolderOpened> AddKnownFolderAsync(long characterId, long folderId, bool isActive, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            var level = RequireLevel(folder, characterId, lists ?? AccessLists.Empty, FolderAccess.CanView);
            if (folder.IsPersonal)
            {
                var active = isActive && (folder.IsActive ||
                    await ActiveCountAsync(connection, tx, characterId, token) < BookmarkRules.MaxActivePersonalFolders);
                await Execute(connection, tx, $"UPDATE {_schema}.folders SET known=true, is_active=$2 WHERE folder_id=$1", token, folderId, active);
                return await OpenedAsync(connection, tx, folder with { IsActive = active }, level, active, token);
            }
            var known = await KnownViewsAsync(connection, tx, characterId, lists ?? AccessLists.Empty, token, includeHidden: true);
            var existing = known.FirstOrDefault(view => view.Folder.FolderId == folderId);
            if (existing is null)
                await MakeRoomForKnownFolderAsync(connection, tx, characterId, known, token);
            var connected = isActive && (existing?.IsActive == true ||
                known.Count(view => !view.Folder.IsPersonal && view.IsActive && FolderAccess.CanView(view.AccessLevel)) < BookmarkRules.MaxActiveSharedFolders);
            await Execute(connection, tx,
                $"INSERT INTO {_schema}.connections(folder_id,character_id,is_active) VALUES($1,$2,$3) ON CONFLICT (folder_id, character_id) DO UPDATE SET is_active=EXCLUDED.is_active",
                token, folderId, characterId, connected);
            return await OpenedAsync(connection, tx, folder, level, connected, token);
        }, token);

    /// <summary>Takes a folder out of the character's list. A personal folder stays; a shared folder's connection is removed.</summary>
    public Task RemoveKnownFolderAsync(long characterId, long folderId, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            if (folder.IsPersonal)
            {
                RequireLevel(folder, characterId, lists ?? AccessLists.Empty, level => level != FolderAccess.None);
                await Execute(connection, tx, $"UPDATE {_schema}.folders SET known=false, is_active=false WHERE folder_id=$1", token, folderId);
            }
            else
            {
                await Execute(connection, tx, $"DELETE FROM {_schema}.connections WHERE folder_id=$1 AND character_id=$2", token, folderId, characterId);
            }
            return 0;
        }, token);

    /// <summary>Sets whether a known folder is active. Making one active when the limit is reached is refused.</summary>
    public Task<FolderOpened> SetKnownFolderActiveAsync(long characterId, long folderId, bool isActive, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            var level = RequireLevel(folder, characterId, lists ?? AccessLists.Empty, FolderAccess.CanView);
            if (folder.IsPersonal)
            {
                if (isActive && !folder.IsActive &&
                    await ActiveCountAsync(connection, tx, characterId, token) >= BookmarkRules.MaxActivePersonalFolders)
                    throw new BookmarkError("TooManyActiveFolders");
                await Execute(connection, tx, $"UPDATE {_schema}.folders SET known=true, is_active=$2 WHERE folder_id=$1", token, folderId, isActive);
                return await OpenedAsync(connection, tx, folder with { IsActive = isActive }, level, isActive, token);
            }
            var already = await ConnectionActiveAsync(connection, tx, folderId, characterId, token);
            if (isActive && !already && await SharedActiveCountAsync(connection, tx, characterId, lists ?? AccessLists.Empty, token) >= BookmarkRules.MaxActiveSharedFolders)
                throw new BookmarkError("TooManyActiveFolders");
            await Execute(connection, tx,
                $"INSERT INTO {_schema}.connections(folder_id,character_id,is_active) VALUES($1,$2,$3) ON CONFLICT (folder_id, character_id) DO UPDATE SET is_active=EXCLUDED.is_active",
                token, folderId, characterId, isActive);
            return await OpenedAsync(connection, tx, folder, level, isActive, token);
        }, token);

    public Task<BookmarkSubfolder> CreateSubfolderAsync(long characterId, long folderId, string? name, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            await LockFolderAsync(connection, tx, _schema, folderId, token);
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            RequireLevel(folder, characterId, lists ?? AccessLists.Empty, FolderAccess.CanUse);
            if (await CountAsync(connection, tx, $"SELECT count(*) FROM {_schema}.subfolders WHERE folder_id=$1", token, folderId) >= BookmarkRules.MaxSubfolders)
                throw new BookmarkError("MaxSubfolders", "A folder can hold at most 30 subfolders.");
            var subfolder = new BookmarkSubfolder(await NextIdAsync(connection, tx, token), folderId,
                BookmarkRules.Name(name, BookmarkRules.MaxFolderNameLength, "Subfolder"), characterId, _nowMs());
            await Execute(connection, tx, $"INSERT INTO {_schema}.subfolders(subfolder_id,folder_id,subfolder_name,creator_id,created_ms) VALUES($1,$2,$3,$4,$5)",
                token, subfolder.SubfolderId, folderId, subfolder.Name, characterId, subfolder.CreatedMs);
            return subfolder;
        }, token);

    /// <summary>
    /// Renames a subfolder of the folder: the manager renames any, a user renames its own. False when the subfolder is not in that folder
    /// (the reference's answer).
    /// </summary>
    public Task<bool> UpdateSubfolderAsync(long characterId, long folderId, long subfolderId, string? name, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            await LockFolderAsync(connection, tx, _schema, folderId, token);
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            var level = RequireLevel(folder, characterId, lists ?? AccessLists.Empty, FolderAccess.CanUse);
            var current = await SubfolderAsync(connection, tx, subfolderId, token);
            if (current is null || current.FolderId != folderId) return false;
            if (!FolderAccess.CanManage(level) && current.CreatorId != characterId) throw new BookmarkError("FolderAccessDenied");
            await Execute(connection, tx, $"UPDATE {_schema}.subfolders SET subfolder_name=$2 WHERE subfolder_id=$1",
                token, subfolderId, BookmarkRules.Name(name, BookmarkRules.MaxFolderNameLength, current.Name));
            return true;
        }, token);

    /// <summary>
    /// Deletes a subfolder and its bookmarks, answering the ids of the bookmarks that went with it. A user deletes its own subfolder, and only
    /// when every bookmark in it is its own (the reference's <c>CouldNotDeleteBookmarksInSubfolder</c>).
    /// </summary>
    public Task<IReadOnlyList<long>> DeleteSubfolderAsync(long characterId, long folderId, long subfolderId, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            await LockFolderAsync(connection, tx, _schema, folderId, token);
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            var level = RequireLevel(folder, characterId, lists ?? AccessLists.Empty, FolderAccess.CanUse);
            var current = await SubfolderAsync(connection, tx, subfolderId, token);
            if (current is null || current.FolderId != folderId) throw new BookmarkError("BookmarkSubfolderNoLongerThere");
            if (!FolderAccess.CanManage(level) && current.CreatorId != characterId) throw new BookmarkError("FolderAccessDenied");
            if (!FolderAccess.CanManage(level) && await CountAsync(connection, tx,
                    $"SELECT count(*) FROM {_schema}.bookmarks WHERE subfolder_id=$1 AND creator_id<>$2", token, subfolderId, characterId) > 0)
                throw new BookmarkError("CouldNotDeleteBookmarksInSubfolder");
            var removed = await IdsAsync(connection, tx, $"DELETE FROM {_schema}.bookmarks WHERE subfolder_id=$1 RETURNING bookmark_id", token, subfolderId);
            await Execute(connection, tx, $"DELETE FROM {_schema}.subfolders WHERE subfolder_id=$1", token, subfolderId);
            return (IReadOnlyList<long>)removed;
        }, token);

    /// <summary>Makes a bookmark of a static place (a station or a solar system) in a folder the character can use.</summary>
    public Task<Bookmark> CreateBookmarkAsync(long characterId, long folderId, BookmarkTarget target, string? memo, string? note,
        int expiryMode, long? subfolderId, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            await LockFolderAsync(connection, tx, _schema, folderId, token);
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            RequireLevel(folder, characterId, lists ?? AccessLists.Empty, FolderAccess.CanUse);
            if (await AvailableSlotsAsync(connection, tx, folder, token) == 0)
                throw new BookmarkError("FolderCapacityExceeded", "This folder is full.");
            await RequireSubfolderInAsync(connection, tx, folderId, subfolderId, token);
            if ((target.X is null) != (target.Y is null) || (target.X is null) != (target.Z is null))
                throw new ArgumentException("Bookmark coordinates must be all present or all absent.", nameof(target));
            var now = _nowMs();
            var bookmark = new Bookmark(await NextIdAsync(connection, tx, token), folderId, subfolderId, target.ItemId, target.TypeId, target.LocationId,
                BookmarkRules.Name(memo, BookmarkRules.MaxBookmarkNameLength, "Location"), BookmarkRules.Description(note),
                characterId, now, BookmarkRules.ExpiryMs(expiryMode, now), target.X, target.Y, target.Z);
            await InsertBookmarkAsync(connection, tx, bookmark, token);
            return bookmark;
        }, token);

    /// <summary>
    /// The character can edit a bookmark if it manages the source folder, or can use the folder and created the bookmark.
    /// The destination must be usable.
    /// </summary>
    public Task<Bookmark> UpdateBookmarkAsync(long characterId, long bookmarkId, long oldFolderId, string? memo, string? note,
        long? subfolderId, long newFolderId, int? expiryMode, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            var access = lists ?? AccessLists.Empty;
            foreach (var folderId in new[] { oldFolderId, newFolderId }.Distinct().Order())
                await LockFolderAsync(connection, tx, _schema, folderId, token);
            var current = await BookmarkAsync(connection, tx, bookmarkId, token);
            if (current is null || current.FolderId != oldFolderId)
                throw new BookmarkError("BookmarkNotAvailable");
            var oldFolder = await FolderOfAsync(connection, tx, oldFolderId, token);
            RequireEditable(oldFolder, current, characterId, access);
            var newFolder = oldFolderId == newFolderId ? oldFolder : await FolderOfAsync(connection, tx, newFolderId, token);
            RequireLevel(newFolder, characterId, access, FolderAccess.CanUse);
            if (newFolderId != oldFolderId && await AvailableSlotsAsync(connection, tx, newFolder, token) == 0)
                throw new BookmarkError("FolderCapacityExceeded", "This folder is full.");
            await RequireSubfolderInAsync(connection, tx, newFolderId, subfolderId, token);
            var updated = current with
            {
                FolderId = newFolderId,
                Memo = BookmarkRules.Name(memo, BookmarkRules.MaxBookmarkNameLength, current.Memo),
                Note = BookmarkRules.Description(note),
                SubfolderId = subfolderId,
                ExpiryMs = expiryMode is { } mode ? BookmarkRules.ExpiryMs(mode, _nowMs()) : current.ExpiryMs,
            };
            var changed = await Execute(connection, tx,
                $"UPDATE {_schema}.bookmarks SET folder_id=$2, memo=$3, note=$4, subfolder_id=$5, expiry_ms=$6 WHERE bookmark_id=$1 AND folder_id=$7",
                token, bookmarkId, updated.FolderId, updated.Memo, updated.Note, updated.SubfolderId, updated.ExpiryMs, oldFolderId);
            if (changed == 0) throw new BookmarkError("BookmarkNotAvailable");
            return updated;
        }, token);

    /// <summary>
    /// Deletes the listed bookmarks of a folder. A character that manages the folder deletes any of them; one that uses it deletes its own.
    /// Answers the ids that were removed (the others are left alone).
    /// </summary>
    public Task<IReadOnlyList<long>> DeleteBookmarksAsync(long characterId, long folderId, IReadOnlyList<long> bookmarkIds, AccessLists? lists = null,
        CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            await LockFolderAsync(connection, tx, _schema, folderId, token);
            var folder = await FolderOfAsync(connection, tx, folderId, token);
            var deletable = await DeletableAsync(connection, tx, folder, characterId, bookmarkIds, lists ?? AccessLists.Empty, token);
            if (deletable.Count == 0) return (IReadOnlyList<long>)[];
            return (IReadOnlyList<long>)await IdsAsync(connection, tx,
                $"DELETE FROM {_schema}.bookmarks WHERE folder_id=$1 AND bookmark_id = ANY($2) RETURNING bookmark_id", token, folderId, deletable.ToArray());
        }, token);

    /// <summary>
    /// Moves the listed bookmarks from a folder the character can manage to a folder the character can use. Answers the moved bookmarks.
    /// </summary>
    public Task<BookmarkTransfer> MoveBookmarksAsync(long characterId, long fromFolderId, long toFolderId, long? subfolderId,
        IReadOnlyList<long> bookmarkIds, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            var access = lists ?? AccessLists.Empty;
            foreach (var folderId in new[] { fromFolderId, toFolderId }.Distinct().Order())
                await LockFolderAsync(connection, tx, _schema, folderId, token);
            var from = await FolderOfAsync(connection, tx, fromFolderId, token);
            var to = await FolderOfAsync(connection, tx, toFolderId, token);
            RequireLevel(from, characterId, access, FolderAccess.CanManage);
            RequireLevel(to, characterId, access, FolderAccess.CanUse);
            var movable = await DeletableAsync(connection, tx, from, characterId, bookmarkIds, access, token);
            if (movable.Count == 0) return new BookmarkTransfer([]);
            await RequireSubfolderInAsync(connection, tx, toFolderId, subfolderId, token);
            var slots = fromFolderId == toFolderId ? movable.Count : await AvailableSlotsAsync(connection, tx, to, token);
            var capacityReached = slots < movable.Count ? CapacityOf(to) : (int?)null;
            if (slots == 0) return new BookmarkTransfer([], capacityReached);
            var moved = await BookmarkRowsAsync(connection, tx,
                $"UPDATE {_schema}.bookmarks SET folder_id=$2, subfolder_id=$3 WHERE folder_id=$1 AND bookmark_id = ANY($4) AND (expiry_ms IS NULL OR expiry_ms>$5) RETURNING {BookmarkColumns}",
                token, fromFolderId, toFolderId, subfolderId, SelectTransferIds(bookmarkIds, movable, slots), _nowMs());
            return new BookmarkTransfer(moved, capacityReached);
        }, token);

    /// <summary>
    /// Copies the listed bookmarks of one folder into another (new ids, made by the character). The source must be viewable and the target
    /// usable. Answers the copies.
    /// </summary>
    public Task<BookmarkTransfer> CopyBookmarksAsync(long characterId, long fromFolderId, long toFolderId, long? subfolderId,
        IReadOnlyList<long> bookmarkIds, AccessLists? lists = null, CancellationToken token = default) =>
        InTransactionAsync(characterId, async (connection, tx) =>
        {
            var access = lists ?? AccessLists.Empty;
            foreach (var folderId in new[] { fromFolderId, toFolderId }.Distinct().Order())
                await LockFolderAsync(connection, tx, _schema, folderId, token);
            var from = await FolderOfAsync(connection, tx, fromFolderId, token);
            var to = await FolderOfAsync(connection, tx, toFolderId, token);
            RequireLevel(from, characterId, access, FolderAccess.CanView);
            RequireLevel(to, characterId, access, FolderAccess.CanUse);
            var sources = await IdsAsync(connection, tx,
                $"SELECT bookmark_id FROM {_schema}.bookmarks WHERE folder_id=$1 AND bookmark_id = ANY($2) AND (expiry_ms IS NULL OR expiry_ms>$3) ORDER BY bookmark_id FOR SHARE",
                token, fromFolderId, bookmarkIds.ToArray(), _nowMs());
            if (sources.Count == 0) return new BookmarkTransfer([]);
            await RequireSubfolderInAsync(connection, tx, toFolderId, subfolderId, token);
            var slots = await AvailableSlotsAsync(connection, tx, to, token);
            var capacityReached = slots < sources.Count ? CapacityOf(to) : (int?)null;
            if (slots == 0) return new BookmarkTransfer([], capacityReached);
            var copied = await BookmarkRowsAsync(connection, tx, $"""
                WITH copies AS (
                    INSERT INTO {_schema}.bookmarks({BookmarkColumns})
                    SELECT nextval('{_schema}.bookmark_ids'), $2, $3, item_id, type_id, location_id, memo, note, $4, $5, expiry_ms, x, y, z
                    FROM {_schema}.bookmarks WHERE bookmark_id = ANY($1) ORDER BY bookmark_id
                    RETURNING {BookmarkColumns}
                )
                SELECT {BookmarkColumns} FROM copies ORDER BY bookmark_id
                """, token, SelectTransferIds(bookmarkIds, sources, slots), toFolderId, subfolderId, characterId, _nowMs());
            return new BookmarkTransfer(copied, capacityReached);
        }, token);

    /// <summary>
    /// Removes expired bookmarks globally and returns their folder and bookmark ids for notifications to active viewers who still have view
    /// access.
    /// </summary>
    public async Task<IReadOnlyList<(long FolderId, long BookmarkId)>> ExpireAsync(CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        return await DeleteExpiredAsync(connection, null!, token);
    }

    /// <summary>The shared folders the character has a connection to (any state): what a change to its affiliation can change.</summary>
    public async Task<IReadOnlyList<long>> ConnectedFoldersOfAsync(long characterId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null!, $"SELECT folder_id FROM {_schema}.connections WHERE character_id=$1 ORDER BY folder_id", characterId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var folders = new List<long>();
        while (await reader.ReadAsync(token)) folders.Add(reader.GetInt64(0));
        return folders;
    }

    /// <summary>The characters with a connection to any of the shared folders whose lists include the group (their state is what a list change can change).</summary>
    public async Task<IReadOnlyList<(long FolderId, long CharacterId)>> ConnectedFoldersUsingAsync(long groupId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null!,
            $"SELECT f.folder_id, c.character_id FROM {_schema}.connections c JOIN {_schema}.folders f ON f.folder_id=c.folder_id " +
            "WHERE f.admin_group_id=$1 OR f.manage_group_id=$1 OR f.use_group_id=$1 OR f.view_group_id=$1 ORDER BY f.folder_id, c.character_id", groupId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var pairs = new List<(long, long)>();
        while (await reader.ReadAsync(token)) pairs.Add((reader.GetInt64(0), reader.GetInt64(1)));
        return pairs;
    }

    /// <summary>Takes a deleted access list out of the shared folders. The administration list stays, because every shared folder has one.</summary>
    public async Task ForgetGroupAsync(long groupId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await Execute(connection, null!, $"UPDATE {_schema}.folders SET manage_group_id=NULLIF(manage_group_id,$1), use_group_id=NULLIF(use_group_id,$1), " +
            "view_group_id=NULLIF(view_group_id,$1) WHERE $1 IN (manage_group_id, use_group_id, view_group_id)", token, groupId);
    }

    /// <summary>The other characters with an active connection to this folder; callers use these ids to select notification recipients.</summary>
    public async Task<IReadOnlyList<long>> ActiveViewersAsync(long folderId, long excludeCharacterId, CancellationToken token = default)
    {
        // Read active connections directly; this viewer lookup must not create a default folder.
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var viewers = await ActiveViewersAsync(connection, transaction, folderId, excludeCharacterId, token);
        await transaction.CommitAsync(token);
        return viewers;
    }

    /// <summary>The level the lists give the character in the folder right now (none when the folder is gone or the lists give nothing).</summary>
    public async Task<int> LevelAsync(long folderId, long characterId, AccessLists lists, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null!, $"SELECT {FolderColumns} FROM {_schema}.folders WHERE folder_id=$1", folderId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? FolderAccess.LevelOf(ReadFolder(reader), characterId, lists) : FolderAccess.None;
    }

    private async Task<IReadOnlyList<long>> ActiveViewersAsync(NpgsqlConnection connection, NpgsqlTransaction tx, long folderId, long excludeCharacterId,
        CancellationToken token) =>
        await IdsAsync(connection, tx, $"SELECT character_id FROM {_schema}.connections WHERE folder_id=$1 AND is_active AND character_id<>$2 ORDER BY character_id",
            token, folderId, excludeCharacterId);

    private async Task<IReadOnlyList<FolderConnection>> FolderConnectionsAsync(NpgsqlConnection connection, NpgsqlTransaction tx, long folderId,
        long excludeCharacterId, CancellationToken token)
    {
        await using var command = Command(connection, tx,
            $"SELECT character_id, is_active FROM {_schema}.connections WHERE folder_id=$1 AND character_id<>$2 ORDER BY character_id",
            folderId, excludeCharacterId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var connections = new List<FolderConnection>();
        while (await reader.ReadAsync(token)) connections.Add(new FolderConnection(reader.GetInt64(0), reader.GetBoolean(1)));
        return connections;
    }

    /// <summary>The bookmark can be edited by the character: it manages the folder, or it uses the folder and made the bookmark.</summary>
    private static void RequireEditable(BookmarkFolder folder, Bookmark bookmark, long characterId, AccessLists lists)
    {
        var level = FolderAccess.LevelOf(folder, characterId, lists);
        if (!FolderAccess.CanManage(level) && !(FolderAccess.CanUse(level) && bookmark.CreatorId == characterId))
            throw new BookmarkError("FolderAccessDenied");
    }

    /// <summary>The listed bookmarks of the folder the character may delete or move: all when it manages the folder, its own when it uses it.</summary>
    private async Task<List<long>> DeletableAsync(NpgsqlConnection connection, NpgsqlTransaction tx, BookmarkFolder folder, long characterId,
        IReadOnlyList<long> bookmarkIds, AccessLists lists, CancellationToken token)
    {
        var level = RequireLevel(folder, characterId, lists, FolderAccess.CanView);
        if (bookmarkIds.Count == 0) return [];
        var rows = await BookmarkRowsAsync(connection, tx,
            $"SELECT {BookmarkColumns} FROM {_schema}.bookmarks WHERE folder_id=$1 AND bookmark_id = ANY($2) AND (expiry_ms IS NULL OR expiry_ms>$3)",
            token, folder.FolderId, bookmarkIds.ToArray(), _nowMs());
        return rows.Where(bookmark => FolderAccess.CanManage(level) || (FolderAccess.CanUse(level) && bookmark.CreatorId == characterId))
            .Select(bookmark => bookmark.BookmarkId).ToList();
    }
}
