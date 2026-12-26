using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private Eve.Services.Space.Waves.DungeonWaveDirector EditorDirector() => dungeonWavesDirector ??
        throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Dungeon storage is unavailable.")));

    private static IReadOnlyList<DungeonEditorRoom> EditorRooms(Eve.Dungeons.DungeonDesign design) =>
        [.. design.Rooms.Select(room => new DungeonEditorRoom(room.Id, room.Name,
            design.Objects.Where(o => o.RoomId == room.Id).Select(o => o.Id)
                .Concat(design.Gates.Where(g => g.RoomId == room.Id).Select(g => g.Id)).ToHashSet()))];

    private async ValueTask<DungeonEditorCatalog> ReadEditorRoomsAsync(CancellationToken token)
    {
        var catalog = await dungeonReadModel.ReadEditorCatalogAsync(token);
        if (dungeonWavesDirector is not { } director) return catalog;
        var published = await director.PublishedAsync(token);
        if (published.Count == 0) return catalog;
        var rooms = catalog.RoomsByDungeonId.ToDictionary();
        foreach (var (id, design) in published)
            rooms[id] = EditorRooms(design);
        return catalog with { RoomsByDungeonId = rooms };
    }

    private Task IncursionsDungeonsKeeper()
    {
        incursionAnomalyReadModel = new PersistenceIncursionAnomalyReadModel(
            async (kind, owner, token) =>
            {
                // the anomalies of a system the system scanner asks about exist by then (the sites are made when a system is first looked at)
                if (kind == "anomaly" && cosmicSites is { } director && owner is > 0 and <= int.MaxValue)
                    await director.EnsureAsync((int)owner, token);
                return await foundations.Content.ActiveOfAsync(kind, owner, token);
            },
            ReadGameStoreTableAsync,
            now,
            activeComplexes: ReadGatedSitesAsync,
            activeIncursions: async token => incursionDirector is { } directorOfIncursions
                ? await directorOfIncursions.ReadActiveAsync(token)
                : Array.Empty<JsonObject>());
        dungeonReadModel = new Eve.Host.PersistenceDungeonReadModel(
            (table, token) => sde.ReadAsync(table, cancellationToken: token),
            foundations.Content.ActiveByKindAsync,
            ReadGameStoreTableAsync,
            now,
            includeClientEditorData: true,
            countSharedAnomalies: foundations.Content.CountSharedAnomaliesAsync,
            readFwSites: token => ReadGatedSitesAsync(0, token));
        keeperRpcCallbacks = new Eve.Services.Core.KeeperRpcCallbacks(
            ReadCurrentDungeonAsync: CurrentDungeonPayloadAsync,
            ReadEditorCatalogAsync: ReadEditorRoomsAsync,
            SaveDesignAsync: (id, json, author, token) => EditorDirector().SaveDesignAsync(id, json, author, token),
            LoadDesignAsync: async (id, revision, token) => await EditorDirector().ReadDesignAsync(id, revision, token) is { } saved
                ? new EditorRevision(saved.Revision, saved.Design.ToJson(), EditorRooms(saved.Design)) : null,
            PublishDesignAsync: (id, revision, token) => EditorDirector().PublishDesignAsync(id, revision, token),
            PlayEditorAsync: async (session, dungeonId, roomId, revision, godmode, token) =>
            {
                if (dungeonWavesDirector is not { } waves || spaceSessions is not { } space ||
                    session.CharacterId is not { } owner || space.ShipIdOf(session) is not { } ship ||
                    await space.PositionOfAsync(session, ship, token) is not { } at ||
                    !space.IsInPublicSystem(session, at.SolarSystemId) || space.IsWarping(session))
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Stop in a solar system before playing a dungeon.")));
                var result = await waves.StartAsync(owner, at.SolarSystemId, [at.X, at.Y, at.Z], dungeonId, token,
                    editorRoomId: roomId, revision: revision, editorSession: godmode ? (long)session.SessionId : null,
                    editorShip: godmode ? ship : null);
                if (!result.Started || result.InstanceId is not { } instance)
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(result.Refusal ?? "The dungeon could not start.")));
                return instance;
            },
            StopEditorAsync: (owner, instance, token) => dungeonWavesDirector is { } waves
                ? waves.StopEditorAsync(owner, instance, token)
                : ValueTask.CompletedTask,
            ActivateAccelerationGateAsync: async (session, gate, cancellationToken) =>
            {
                if (accelerationGates is null)
                {
                    throw Eve.Services.MachoErrors.ThrowUserError("DeniedShipChanged");
                }
                var gateId = gate switch
                {
                    PyInt asInt => asInt.Value,
                    PyLong asLong => asLong.Value,
                    _ => throw Eve.Services.MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("This gate cannot be activated."))),
                };
                return await accelerationGates.ActivateAsync(session, gateId, cancellationToken);
            });
        return Task.CompletedTask;
    }

    /// <summary>The acceleration gates of the dungeon rooms: set once the space and the dungeons are composed (see the space composition).</summary>
    private Eve.Services.Space.Gates.SpaceAccelerationGates? accelerationGates;

    /// <summary>The client's current dungeon for the session (the keeper's answer), or null when it is in none.</summary>
    private async ValueTask<PyValue?> CurrentDungeonPayloadAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (spaceSessions is null || session.CharacterId is not { } characterId)
            return null;
        var abyssalDungeon = await abyssalDungeonReadModel
            .ReadCurrentDungeonForCharacterAsync(session, cancellationToken).ConfigureAwait(false);
        if (abyssalDungeon is not null)
            return abyssalDungeon;
        if (homefront is not null && await homefront.CurrentAsync(characterId, cancellationToken).ConfigureAwait(false) is { } operation)
            return operation;
        var shipId = spaceSessions.ShipIdOf(session);
        if (shipId is not > 0)
            return null;
        var position = await spaceSessions.PositionOfAsync(session, shipId.Value, cancellationToken)
            .ConfigureAwait(false);
        if (position is { } at && GameMasterRoles.Has(session, GameMasterRoles.Content) &&
            dungeonWavesDirector is { } waves && !spaceSessions.IsWarping(session) &&
            spaceSessions.IsInPublicSystem(session, at.SolarSystemId) &&
            await waves.CurrentEditorRoomAsync(characterId, at.SolarSystemId, [at.X, at.Y, at.Z], cancellationToken) is { } current)
            return Py.Tuple(Py.Number(current.Dungeon), Py.Number(current.Room), Py.Number(current.Instance), Py.Dict());
        var currentSystemId = position?.SolarSystemId ??
            session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;
        return await dungeonReadModel.ReadCurrentDungeonAsync(
            characterId, shipId.Value, currentSystemId,
            position?.X, position?.Y, position?.Z,
            spaceSessions.IsWarping(session), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the room a dungeon instance's pilot is in to the game store's dungeon state (<c>currentRoomID</c>, the room's id, 0 for a room without one, and
    /// <c>currentRoomKey</c>), which the keeper's current-dungeon answer and the presence queries read.
    /// </summary>
    private async Task WriteCurrentRoomAsync(long instanceId, string roomKey, long roomId, CancellationToken cancellationToken)
    {
        var path = $"instancesByID/{instanceId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var id = mailCache.Write("dungeonRuntimeState", $"{path}/currentRoomID", System.Text.Json.Nodes.JsonValue.Create(roomId));
        var key = mailCache.Write("dungeonRuntimeState", $"{path}/currentRoomKey", System.Text.Json.Nodes.JsonValue.Create(roomKey));
        if (!id.Success || !key.Success)
        {
            throw new InvalidOperationException($"the dungeon state of instance {instanceId} was not written: {id.ErrorMsg ?? key.ErrorMsg}");
        }
        await mailCache.FlushTableAsync("dungeonRuntimeState", cancellationToken);
    }
}
