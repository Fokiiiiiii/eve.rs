using System.Text.Json.Nodes;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Services;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private async Task ReserveAirRoomsAsync(NpgsqlConnection connection, NpgsqlTransaction tx, AirGraphProgram program,
        AirPocket pocket, int system, CancellationToken ct)
    {
        foreach (var dungeon in program.SiteIds())
        {
            if (pocket.Instance == 0) pocket.Instance = await items.AllocateItemIdAsync(connection, tx, ct);
            if (!pocket.Rooms.TryGetValue(dungeon, out var room))
            {
                var beacon = await items.AllocateItemIdAsync(connection, tx, ct);
                var index = pocket.Rooms.Count + 1;
                room = new AirRoom
                {
                    Beacon = beacon,
                    SpawnId = index + 1,
                    Scene = index <= 3 ? new SimSceneKey(system, pocket.Instance, index) : new SimSceneKey(system, beacon, 1)
                };
                pocket.Rooms.Add(dungeon, room);
            }
            if (room.SpawnId == 0) room.SpawnId = room.Scene.RoomIndex;
            if (!program.Dungeons.TryGetValue(dungeon, out var site)) continue;
            foreach (var key in site.Entry.Objects.Keys)
                if (!room.Items.ContainsKey(key))
                    room.Items[key] = key == site.EntryObjectId ? room.Beacon : await items.AllocateItemIdAsync(connection, tx, ct);
        }
    }

    private async Task PrepareAirVisitAsync(ClientSession session, AirGraphState state, AirGraphProgram program,
        int system, long ship, CancellationToken ct)
    {
        if (spaceSessions is null || state.Status != 1 || state.ClientGraph == 0) return;
        var pocket = state.Pocket;
        var scene = program.ClientChild(state.ClientGraph, "active_scene", state.Scene);
        if (scene is null) return;
        var task = program.ClientChild(scene.Value, "active_task", state.TaskValue);
        if (task is null) return;
        var sites = program.Reachable(task.Value).Where(p => p.Node.Atom == 146)
            .Select(p => p.Node.AtomParameters.GetValueOrDefault("dungeon_id")?["value"]?.GetValue<int>())
            .OfType<int>().Distinct().ToArray();
        foreach (var (id, previous) in pocket.Rooms)
            if (previous.Visitor != 0 && !sites.Contains(id) && !previous.Removed)
            {
                previous.Removed = true;
                if (pocket.Current == id) pocket.Current = 0;
            }
        if (sites.Length != 1 || !pocket.Rooms.TryGetValue(sites[0], out var room) || room.Removed ||
            room.Visitor > 0 || session.GetInt("solarsystemid") != system || ship == pocket.Hull || ship == pocket.Capsule) return;
        if (room.RoomId is null)
        {
            // Client-only pickup operations have no server spawn node. A server-owned site must wait for its own action.
            if (program.Reachable(49).Any(p => p.Node.Atom is 211 or 409 &&
                p.Node.AtomParameters["dungeon_id"]["value"]!.GetValue<int>() == sites[0])) return;
            program.ApplyWorld(state, new AirEffect("pickup", 211, new JsonObject { ["dungeon_id"] = sites[0] }), system);
            pocket.Current = sites[0];
        }
        if (pocket.Current != sites[0] || room.Scene.LocationId != system) return;
        var pose = await spaceSessions.GetAbyssalDeploymentPoseAsync(ship, SimSceneKey.SolarSystem(system), ct);
        if (!pose.Found || pose.SessionChanging || pose.SelfDestructPending || pose.Tethered) return;
        room.ReturnPosition = pose.Position.ToArray();
        room.Visitor = ship;
    }

    private async Task PrepareAirPocketAsync(NpgsqlConnection connection, NpgsqlTransaction tx, AirGraphProgram program,
        AirGraphState state, long character, long ship, CancellationToken ct)
    {
        var pocket = state.Pocket;
        if (state.Status == 1 && pocket.Rooms.GetValueOrDefault(pocket.Current)?.Visitor > 0) return;
        if (state.Status != 1 || pocket.Current == 0 || pocket.CapsuleLost)
        {
            if (pocket.Starter == 0 || pocket.Released) return;
            foreach (var id in pocket.Fitted)
                if (await items.LockAndGetAsync(connection, tx, id, ct) is { } module &&
                    module.OwnerId == character && module.LocationId == pocket.Hull)
                    await items.DeleteAsync(connection, tx, id, ct);
            pocket.Released = true;
            if (ship == pocket.Capsule || ship == pocket.Hull)
                await characters.SetShipAsync(connection, tx, character, pocket.Starter, ct);
            foreach (var temporary in new[] { pocket.Capsule, pocket.Hull })
                if (await items.LockAndGetAsync(connection, tx, temporary, ct) is { } item && item.OwnerId == character &&
                    item.Flag == ItemFlags.InSpace && item.LocationId == pocket.Rooms.Values.First().Scene.LocationId)
                    await items.DeleteAsync(connection, tx, item.Id, ct);
            pocket.Current = 0;
            return;
        }
        var room = pocket.Rooms[pocket.Current];
        var scene = program.ClientChild(state.ClientGraph, "active_scene", state.Scene);
        if (scene is null) return;
        if (pocket.Starter == 0 && state.Frames.Values.Any(f => f.Listeners.Any(k =>
                program.Graphs[f.Graph].Nodes[k] is { NodeType: 5, Atom: 190 })))
        {
            // The boarding event's type condition must agree with the client's object search.
            var candidates = program.Graphs[scene.Value].Nodes.Values.Where(n => n is { NodeType: 30, Atom: 182 })
                .Select(n => n.AtomParameters.GetValueOrDefault("type_id")?["value"]?.GetValue<int>()).OfType<int>();
            var required = state.Frames.Values.SelectMany(f => program.Graphs[f.Graph].Nodes.Values)
                .Where(n => n is { NodeType: 9, Atom: 308 } && n.AtomParameters.GetValueOrDefault("value_b")?["connection"]?["parameter"]?.ToString() == "type_id")
                .Select(n => n.AtomParameters["value_a"]["value"]!.ToString());
            var types = candidates.Where(t => required.Contains(t.ToString(System.Globalization.CultureInfo.InvariantCulture))).Distinct().ToArray();
            if (types.Length != 1) throw new InvalidDataException("Missing or ambiguous AIR boarding hull");
            var hullType = types[0];
            if (ship <= 0 || await items.LockAndGetAsync(connection, tx, ship, ct) is not { Flag: ItemFlags.Hangar } original ||
                original.OwnerId != character || (await itemTypes.GetAsync(hullType, ct))?.CategoryId != 6)
                throw new InvalidDataException("Cannot establish AIR boarding inventory");
            pocket.Starter = ship;
            pocket.Capsule = await items.CreateAsync(connection, tx,
                new NewItem(CharacterShips.CapsuleTypeId, character, room.Scene.LocationId, ItemFlags.InSpace, Singleton: true), ct);
            pocket.Hull = await items.CreateAsync(connection, tx,
                new NewItem(hullType, character, room.Scene.LocationId, ItemFlags.InSpace, Singleton: true), ct);
            var boarding = program.Dungeons[pocket.Current].Entry.Objects.Values.Single(o => o.TypeId == hullType);
            room.Items[boarding.ObjectId] = pocket.Hull;
            var equipment = program.RequiredModules(state);
            await dogma.EnsureTypesAsync(equipment.Append(hullType), ct);
            var fitting = new DogmaWorld(dogma);
            fitting.Add(new DogmaItem(pocket.Hull, hullType, character, room.Scene.LocationId));
            var occupied = new HashSet<int>();
            foreach (var type in equipment)
            {
                if (dogma.Type(type) is not { } module || Slots.FamilyOfType(module) is not { } family)
                    throw new InvalidDataException($"Missing AIR module definition {type}");
                var flag = Slots.Flags(fitting, pocket.Hull, family).FirstOrDefault(occupied.Add);
                if (flag == 0) throw new InvalidDataException($"No AIR slot for module {type}");
                var fitted = await items.CreateAsync(connection, tx,
                    new NewItem(type, character, pocket.Hull, flag, Singleton: true), ct);
                await modules.SetAsync(connection, tx, fitted, ItemState.Online, ct);
                pocket.Fitted.Add(fitted);
            }
            await characters.SetShipAsync(connection, tx, character, pocket.Capsule, ct);
        }

        var task = program.ClientChild(scene.Value, "active_task", state.TaskValue);
        if (task is null || pocket.Hull == 0 || pocket.Released) return;
        var placements = program.Dungeons[pocket.Current].Entry.Objects;
        var triggers = program.Reachable(task.Value).Where(p => p.Node.Atom == 183)
            .Select(p => p.Node.AtomParameters.GetValueOrDefault("dungeon_object_id")?["value"]?.GetValue<int>())
            .OfType<int>().Distinct().Where(key => placements.TryGetValue(key, out var point) &&
                point.Entities.Values.Any(e => e.TriggerSpawn != 0)).ToArray();
        foreach (var node in program.Graphs[task.Value].Nodes.Values)
        {
            if (node.Atom is not (182 or 98) || node.AtomParameters.GetValueOrDefault("type_id")?["value"] is not { } value) continue;
            var type = value.GetValue<int>();
            if (placements.Values.Any(o => o.TypeId == type) ||
                room.Npcs.ContainsKey(type) || (await itemTypes.GetAsync(type, ct))?.CategoryId != 11) continue;
            // A movement target shared by the guidance tasks must not acquire the hostile NPC AI.
            if (program.Reachable(state.ClientGraph).Any(p => p.Node.Atom == 114 &&
                p.Node.AtomParameters.GetValueOrDefault("type_id")?["value"]?.GetValue<int>() == type))
                room.Guides.Add(type);
            if (triggers.Length == 1 && !room.SpawnPoints.ContainsValue(triggers[0]))
                room.SpawnPoints[type] = triggers[0];
            room.Npcs[type] = await items.AllocateItemIdAsync(connection, tx, ct);
        }
    }

    private async Task PublishAirPocketAsync(ClientSession session, long character, long station, AirGraphProgram program, AirGraphState state,
        bool restore, IReadOnlySet<long> existingNpcs, IReadOnlyDictionary<long, (bool Visible, bool Targetable)> previous,
        CancellationToken ct)
    {
        var pocket = state.Pocket;
        if (spaceSessions is null || pocket.Instance == 0) return;
        var visiting = pocket.Rooms.GetValueOrDefault(pocket.Current)?.Visitor > 0;
        var leaving = state.Status != 1 || !visiting && (pocket.CapsuleLost || pocket.Current == 0 && pocket.Starter != 0);
        if (leaving) await spaceSessions.LeaveAirAsync(session, pocket.Instance, pocket.Starter, station, ct);
        foreach (var (id, room) in pocket.Rooms)
        {
            if (room.Entry.Length == 0) continue;
            if (room.Removed || state.Status != 1)
            {
                if (room.Visitor > 0 && session.GetInt("shipid") == room.Visitor && session.GetInt("solarsystemid") == room.Scene.LocationId)
                    await spaceSessions.MoveAirVisitorAsync(session, room.Visitor, room.Scene, false, room.ReturnPosition, ct);
                if (await spaceSessions.RemoveAbyssalSceneAsync(room.Scene, room.Npcs.Values.ToArray(), [], ct) is { } error)
                    Console.Error.WriteLine($"AIR room cleanup: {error}");
                continue;
            }
            if (leaving || id != pocket.Current || state.ClientGraph == 0) continue;
            // Private scene transport requires a boundary. AIR has no Abyssal weather, damage or expiry.
            var boundary = new SimAbyssalBoundaryProfile(room.Anchor, double.MaxValue, 1000, [new(0, 0)]);
            var spec = new SimAbyssalSceneSpec(room.Scene, new([], []), boundary, long.MaxValue);
            if (await spaceSessions.EnsureAbyssalSceneAsync(spec, ct) is { } refusal)
                throw new InvalidDataException(refusal);
            var placements = program.Dungeons[id].Entry.Objects;
            foreach (var (key, placement) in placements)
            {
                var item = room.Items[key];
                if (item == pocket.Hull) continue;
                var visible = !room.Destroyed.Contains(item) && !room.Hidden.Contains(item);
                var targetable = !room.Untargetable.Contains(item);
                if (!restore && previous.TryGetValue(item, out var sent) && sent == (visible, targetable)) continue;
                await spaceSessions.EnsureAirObjectAsync(room.Scene, character, item, key, placement.TypeId,
                    placement.At(room.Anchor), [placement.Yaw, placement.Pitch, placement.Roll], placement.Radius,
                    visible, targetable, ct);
            }
            if (room.Visitor > 0)
                await spaceSessions.MoveAirVisitorAsync(session, room.Visitor, room.Scene, true, room.Entry, ct);
            else if (pocket.Capsule != 0 && !pocket.Released)
                await spaceSessions.EnterAirAsync(session, character, room.Scene, pocket.Capsule, pocket.HullLost ? 0 : pocket.Hull, room.Entry,
                    program.Dungeons[id].Entry.Objects.Values.SingleOrDefault(o => room.Items[o.ObjectId] == pocket.Hull)?.At(room.Anchor)
                        ?? room.Anchor, ct);
            foreach (var (type, npc) in room.Npcs)
            {
                if (room.Destroyed.Contains(npc) || !restore && existingNpcs.Contains(npc)) continue;
                var position = room.SpawnPoints.TryGetValue(type, out var point) ? placements[point].At(room.Anchor) : room.Anchor;
                var spawn = room.Guides.Contains(type)
                    ? await spaceSessions.SpawnAirGuideAsync(state.Instance, room.Scene, npc, type, position, ct)
                    : await spaceSessions.SpawnAbyssalNpcAsync(state.Instance, room.Scene, npc, type, position, [1, 0, 0], ct);
                if (spawn.Error is not null) throw new InvalidDataException(spawn.Error);
            }
        }
    }
}
