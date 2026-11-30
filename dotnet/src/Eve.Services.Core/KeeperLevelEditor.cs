using System.Runtime.CompilerServices;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

public sealed partial class KeeperService : IBoundObjectReleaseHandler
{
    private sealed class EditorState(string id, long userId, long characterId)
    {
        public string Id { get; } = id;
        public long UserId { get; } = userId;
        public long CharacterId { get; } = characterId;
        public long RefId { get; set; }
        public IReadOnlyList<DungeonEditorRoom> Rooms { get; set; } = [];
        public DungeonEditorRoom? Room { get; set; }
        public IReadOnlyList<long> Selection { get; set; } = [];
    }

    private readonly ConditionalWeakTable<ClientSession, EditorState> _levelEditors = new();

    [Method("GetLevelEditor")]
    public PyValue GetLevelEditor(ServiceCall call)
    {
        var session = call.Session;
        if (_readEditorCatalog is null || !GameMasterRoles.Has(session, GameMasterRoles.Content)
            || session.UserId is not > 0 || session.CharacterId is not > 0)
            return PyNone.Instance;

        lock (_levelEditors)
        {
            var userId = session.UserId.GetValueOrDefault();
            var characterId = session.CharacterId.GetValueOrDefault();
            if (!_levelEditors.TryGetValue(session, out var editor) ||
                editor.UserId != userId || editor.CharacterId != characterId)
            {
                _levelEditors.Remove(session);
                editor = new EditorState($"N={session.NodeId}:{BoundObjectIds.Next()}", userId, characterId);
                _levelEditors.Add(session, editor);
            }
            editor.RefId = Math.Max(editor.RefId + 1, DateTime.UtcNow.ToFileTimeUtc());
            return new PySubStruct(new PySubStream(Py.Tuple(new PyStr(editor.Id), Py.FileTimeLong(editor.RefId))));
        }
    }

    [Method("Bind")]
    public PyValue BindEditor(ServiceCall call)
    {
        RequireEditor(call);
        return PyNone.Instance;
    }

    [Method("GetCurrentlyEditedRoomID")]
    public PyValue GetCurrentlyEditedRoomId(ServiceCall call) =>
        RequireEditor(call).Room is { } room ? Py.Number(room.Id) : PyNone.Instance;

    [Method("EditDungeon")]
    public async ValueTask<PyValue> EditDungeon(ServiceCall call)
    {
        var editor = RequireEditor(call);
        var catalog = await _readEditorCatalog!(call.Cancellation).ConfigureAwait(false);
        var dungeonId = Positive(call.Arg(0));
        var requested = call.Kwarg("roomID") ?? call.Arg(1);
        if (!catalog.RoomsByDungeonId.TryGetValue(dungeonId, out var rooms) ||
            (requested is PyNone ? rooms.FirstOrDefault() : rooms.FirstOrDefault(room => room.Id == Positive(requested))) is not { } room)
            throw EditorError("No installed room belongs to that dungeon selection.");
        RequireEditor(call);
        editor.Rooms = rooms;
        editor.Room = room;
        editor.Selection = [];
        return PyNone.Instance;
    }

    [Method("GotoRoom")]
    public PyValue GotoRoom(ServiceCall call)
    {
        var editor = RequireEditor(call);
        var roomId = Positive(call.Arg(0));
        editor.Room = editor.Rooms.FirstOrDefault(room => room.Id == roomId)
            ?? throw EditorError("That room does not belong to this dungeon.");
        editor.Selection = [];
        return PyNone.Instance;
    }

    [Method("ObjectSelection")]
    public PyValue ObjectSelection(ServiceCall call)
    {
        var editor = RequireEditor(call);
        var ids = call.Arg(0) switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => null,
        };
        if (ids is null || ids.Count > 256 || ids.Any(id => editor.Room?.ObjectIds?.Contains(Positive(id)) != true))
            throw EditorError("Selection must contain installed objects from the current room.");
        editor.Selection = ids.Select(Positive).Distinct().ToArray();
        return PyNone.Instance;
    }

    [Method("Reset")]
    public PyValue ResetEditor(ServiceCall call)
    {
        var editor = RequireEditor(call);
        editor.Rooms = [];
        editor.Room = null;
        editor.Selection = [];
        return PyNone.Instance;
    }

    [Method("PlayDungeon")]
    public PyValue RefuseEditorPlay(ServiceCall call)
    {
        RequireEditor(call);
        throw EditorError("Dungeon editor playtests are not supported by this binding.");
    }

    [Method("SaveRoom")]
    public PyValue RefuseEditorSave(ServiceCall call)
    {
        RequireEditor(call);
        throw EditorError("Dungeon editor publishing is not supported by this binding.");
    }

    public void OnBoundObjectReleased(string oid, ClientSession? session)
    {
        if (session is null)
            return;
        lock (_levelEditors)
            if (_levelEditors.TryGetValue(session, out var editor) && editor.Id == oid)
                _levelEditors.Remove(session);
    }

    private EditorState RequireEditor(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        if (_levelEditors.TryGetValue(call.Session, out var editor) && editor.Id == call.BoundObjectId &&
            call.Session.CharacterId == editor.CharacterId && call.Session.UserId == editor.UserId &&
            GameMasterRoles.Has(call.Session, GameMasterRoles.Content))
            return editor;
        throw EditorError("This dungeon editor binding is unavailable to this session.");
    }

    private static MachoWrappedException EditorError(string message) =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(message)));
}
