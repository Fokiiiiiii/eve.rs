using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private async Task<int> ReadAirCheckpointAsync(long character, CancellationToken ct)
    {
        await using var query = source.CreateCommand($"SELECT air_checkpoint FROM {characterSchema}.characters WHERE id=$1");
        query.Parameters.AddWithValue(character);
        if (await query.ExecuteScalarAsync(ct) is int saved) return saved;
        return await ImportedAirCheckpointAsync(character, ct);
    }

    private async Task<int> ImportedAirCheckpointAsync(long character, CancellationToken ct)
    {
        var json = await mailStore.ReadRowAsync("characters", character.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        return json is not null && JsonNode.Parse(json) is JsonObject row &&
            row["serverNodeGraphCheckpoints"] is JsonObject checkpoints &&
            Py.TryGetJsonInteger(checkpoints["49"], out var id) && id is > 0 and <= int.MaxValue ? (int)id : 0;
    }

    internal sealed class AirRuntime(CharacterServicesComposition host, AirGraphProgram program) : IAirGraphRuntime
    {
        private readonly ConditionalWeakTable<ClientSession, Binding> bindings = new();

        private sealed class Binding(ClientSession session, long character)
        {
            public ClientSession Session { get; } = session;
            public long Character { get; } = character;
            public string Server { get; } = Guid.NewGuid().ToString("N");
            public PyStr Client { get; set; } = new(Guid.NewGuid().ToString("N"));
            public string? System { get; set; }
            public int Dungeon { get; set; }
            public string? SkippableScene { get; set; }
            public bool Presenting { get; set; }
            public bool Attached { get; set; }
            public SemaphoreSlim Serial { get; } = new(1);
            public Action? Closed { get; set; }
        }

        public bool ChatEnabled { get; set; }

        public bool TryStageCommand(ClientSession session, long character, string body, Action<string> answer)
        {
            if (!body.Trim().Equals("!airskip", StringComparison.OrdinalIgnoreCase) ||
                !bindings.TryGetValue(session, out var binding) || binding.Character != character ||
                session.CharacterId != character) return false;
            if (binding.SkippableScene is { } scene) _ = AdvanceAsync(scene);
            else answer("This lesson has no available stage skip.");
            return true;

            async Task AdvanceAsync(string expected)
            {
                try
                {
                    await TurnAsync(binding, null, null, CancellationToken.None, skipScene: expected);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"AIR stage skip failed: {error.Message}");
                    answer("Could not skip the lesson. Reconnect to resume your saved progress.");
                }
            }
        }

        public Task<int> EnterAsync(ClientSession session, long character, AirNpeCharacterState entry, CancellationToken cancellation)
        {
            if (host.spaceSessions is { } space) space.AirDestroyedAsync = LostAsync;
            if (bindings.TryGetValue(session, out var previous) && previous.Character != character) Detach(session);
            var binding = bindings.GetValue(session, s => new Binding(s, character));
            return TurnAsync(binding, entry, null, cancellation);
        }

        public async Task<int?> SkipAsync(ClientSession session, long character, CancellationToken cancellation)
        {
            await using var connection = await host.source.OpenConnectionAsync(cancellation);
            await using var tx = await connection.BeginTransactionAsync(cancellation);
            await using var query = new NpgsqlCommand(
                $"SELECT air_graph::text, station_id, ship_id FROM {host.characterSchema}.characters " +
                "WHERE id=$1 AND tutorial_entry_mode='tutorial' AND air_npe_state=1 FOR UPDATE", connection, tx);
            query.Parameters.AddWithValue(character);
            await using var row = await query.ExecuteReaderAsync(cancellation);
            if (!await row.ReadAsync(cancellation)) return null;
            var state = row.IsDBNull(0) ? new AirGraphState() : JsonSerializer.Deserialize<AirGraphState>(row.GetString(0))!;
            var station = row.GetInt64(1);
            var ship = row.IsDBNull(2) ? 0 : row.GetInt64(2);
            await row.CloseAsync();
            var interpreter = new AirGraphInterpreter(program, state, host.now(),
                effect => program.ApplyWorld(state, effect, state.Board["solar_system_id"]!.GetValue<int>()));
            if (program.Graphs.Count != 0) interpreter.Event(305, new JsonObject { ["character_id"] = character });
            interpreter.Skip();
            await host.PrepareAirPocketAsync(connection, tx, program, state, character, ship, cancellation);
            await using var save = new NpgsqlCommand(
                $"UPDATE {host.characterSchema}.characters SET air_npe_state=3, air_graph=NULL, " +
                "tutorial_first_login_handoff='none', air_npe_reveal_on_first_login=false WHERE id=$1", connection, tx);
            save.Parameters.AddWithValue(character);
            await save.ExecuteNonQueryAsync(cancellation);
            await tx.CommitAsync(cancellation);
            Detach(session);
            await host.PublishAirPocketAsync(session, character, station, program, state, false, new HashSet<long>(), new Dictionary<long, (bool, bool)>(), CancellationToken.None);
            return 3;
        }

        public void Detach(ClientSession session)
        {
            if (!bindings.TryGetValue(session, out var binding) || !bindings.Remove(session)) return;
            session.AttributesChanged -= Changed;
            session.Closed -= binding.Closed;
            host.foundations.LocalTimers.Cancel("air:" + binding.Server);
            if (binding.Dungeon > 0 && !session.IsClosed && session.CharacterId == binding.Character)
                session.SendNotification("OnExitingDungeon", "shipid", new PyInt(binding.Dungeon));
            Stop(binding);
        }

        private static void Stop(Binding binding)
        {
            if (binding.Presenting && !binding.Session.IsClosed && binding.Session.CharacterId == binding.Character)
                binding.Session.SendNotification("OnStopClientNodeGraph", "charid", binding.Client);
            binding.Presenting = false;
        }

        private void Changed(ClientSession session, IReadOnlyList<string> names)
        {
            if (!bindings.TryGetValue(session, out var binding)) return;
            if (session.CharacterId != binding.Character || session.IsClosed) Detach(session);
            else if (names.Contains("shipid") || names.Contains("solarsystemid2") || names.Contains("solarsystemid"))
                _ = RefreshAsync(binding, names.Contains("shipid"));
        }

        private async Task LostAsync(ClientSession session, Eve.Space.SimDestroyed destroyed)
        {
            if (bindings.TryGetValue(session, out var binding))
                await TurnAsync(binding, null, null, CancellationToken.None, destroyed: destroyed);
        }

        private async Task RefreshAsync(Binding binding, bool boarded)
        {
            try
            {
                await TurnAsync(binding, null, null, CancellationToken.None, boarded);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"AIR: refresh failed: {e.Message}");
            }
        }

        public async ValueTask<PyValue> ProcessAsync(ServiceCall call)
        {
            if (!bindings.TryGetValue(call.Session, out var binding) ||
                binding.Character != call.Session.CharacterId || call.Session.IsClosed ||
                NodeGraphService.GraphText(call.Arg(1)) != binding.Server) return PyNone.Instance;
            PyValue result = PyNone.Instance;
            await TurnAsync(binding, null, call, call.Cancellation, reply: value => result = value);
            return result;
        }

        private async Task<int> TurnAsync(Binding binding, AirNpeCharacterState? entry, ServiceCall? call,
            CancellationToken ct, bool boarded = false, Action<PyValue>? reply = null, Eve.Space.SimDestroyed? destroyed = null,
            string? skipScene = null)
        {
            await binding.Serial.WaitAsync(ct);
            try
            {
                var session = binding.Session;
                var id = binding.Character;
                bool Current() => !session.IsClosed && session.CharacterId == id &&
                    bindings.TryGetValue(session, out var active) && active == binding;
                if (!Current()) return 3;
                await using var connection = await host.source.OpenConnectionAsync(ct);
                await using var tx = await connection.BeginTransactionAsync(ct);
                await using var query = new NpgsqlCommand(
                    $"SELECT air_npe_state, air_graph::text, air_checkpoint, solar_system_id, station_id, ship_id " +
                    $"FROM {host.characterSchema}.characters WHERE id=$1 AND tutorial_entry_mode='tutorial' FOR UPDATE", connection, tx);
                query.Parameters.AddWithValue(id);
                await using var row = await query.ExecuteReaderAsync(ct);
                if (!await row.ReadAsync(ct)) return 2;
                var status = row.GetInt16(0);
                if (status != 1) { Detach(session); return status; }
                var fresh = row.IsDBNull(1);
                var state = fresh ? new AirGraphState() : JsonSerializer.Deserialize<AirGraphState>(row.GetString(1))!;
                var checkpoint = row.IsDBNull(2) ? 0 : row.GetInt32(2);
                var system = row.GetInt32(3);
                var station = row.GetInt64(4);
                var ship = row.IsDBNull(5) ? 0 : row.GetInt64(5);
                await row.CloseAsync();
                var attach = entry is not null && !binding.Attached;
                if (!attach && state.Connection != binding.Server) return 1;
                if (entry is not null && !attach) return 1;
                if (program.Graphs.Count == 0)
                {
                    await tx.RollbackAsync(ct);
                    if (await SkipAsync(session, id, ct) is { } skipped)
                    {
                        session.SendNotification("OnTutorialSkipped", "clientID");
                        AirNpeNotifications.NotifyStateChanged(session, id, skipped);
                        return skipped;
                    }
                    return (await host.characters.GetAsync(id, ct))?.AirNpeState ?? 2;
                }
                if (fresh)
                {
                    if (entry is null) return 1;
                    if (checkpoint == 0) checkpoint = await host.ImportedAirCheckpointAsync(id, ct);
                    state.Checkpoint = checkpoint > 0 ? checkpoint : null;
                    state.Board["character_id"] = id;
                    state.Board["birth_station_id"] = entry.BirthStationId;
                    state.Board["birth_system_id"] = entry.BirthSystemId;
                    state.Board["root_graph_instance_id"] = state.Instance;
                    state.Board["airnpe_started_by"] = "character_login";
                }
                if (attach) await host.ReserveAirRoomsAsync(connection, tx, program, state.Pocket, system, ct);
                state.Connection = binding.Server;
                state.Board["solar_system_id"] = system;
                var previous = new Dictionary<long, (bool Visible, bool Targetable)>();
                if (state.ClientGraph != 0 && state.Pocket.Rooms.TryGetValue(state.Pocket.Current, out var previousRoom)
                    && (previousRoom.Visitor > 0 || state.Pocket.Capsule != 0 && !state.Pocket.Released))
                    foreach (var item in previousRoom.Items.Values)
                        previous[item] = (!previousRoom.Hidden.Contains(item) && !previousRoom.Destroyed.Contains(item),
                            !previousRoom.Untargetable.Contains(item));
                var existingNpcs = state.Pocket.Rooms.Values.SelectMany(r => r.Npcs.Values).ToHashSet();
                var interpreter = new AirGraphInterpreter(program, state, host.now(),
                    effect => program.ApplyWorld(state, effect, system));
                if (fresh) interpreter.Start(49);
                else if (skipScene is not null)
                {
                    if (!interpreter.SkipStage(skipScene)) return 1;
                }
                else if (call is not null)
                {
                    var graph = call.Arg(0) switch { PyInt i => i.Value, PyLong l => l.Value, _ => 0L };
                    if (graph <= 0 || graph > int.MaxValue || NodeGraphService.GraphText(call.Arg(2)) is not { } key) return 1;
                    if (call.Method == "process_client_blackboard_request")
                    {
                        if (state.ClientGraph != 0 && program.Reachable(state.ClientGraph).Any(p =>
                                p.GraphId == graph && p.Node.NodeType == 63 && p.Node.Literal("blackboard_key") == key))
                            reply?.Invoke(Py.JsonNodeToPyValue(state.Board.GetValueOrDefault(key)));
                        return 1;
                    }
                    var value = NodeGraphService.GraphText(call.Arg(3));
                    if (!await host.VerifyAirStepAsync(connection, tx, id, station, ship, state, program, (int)graph, key, value, ct)) return 1;
                    if (!interpreter.Message((int)graph, key, value) && interpreter.Error is null) return 1;
                }
                else
                {
                    if (destroyed is not null)
                    {
                        var pocket = state.Pocket;
                        if (!pocket.Lose(ship, destroyed.ShipId, destroyed.Position)) return 1;
                        if (destroyed.ShipId == pocket.Hull)
                            await host.characters.SetShipAsync(connection, tx, id, pocket.Capsule, ct);
                    }
                    if (boarded && ship > 0 && session.GetInt("shipid") == ship &&
                        await host.items.LockAndGetAsync(connection, tx, ship, ct) is { } hull && hull.OwnerId == id)
                        interpreter.Event(190, new JsonObject { ["character_id"] = id, ["solar_system_id"] = system, ["type_id"] = hull.TypeId });
                    interpreter.Wake();
                }
                if (fresh && state.ClientGraph == 0 && !state.Frames.Values.Any(f => f.Delays.Count != 0) && state.Status == 1)
                {
                    Console.Error.WriteLine("AIR: no entry for the stored checkpoint");
                    interpreter.Skip();
                }
                if (interpreter.Signals.Any(s => s.Key == "local" && s.Value?.ToString() == "ready_for_player_character"))
                    state.Pocket.Current = state.Pocket.Rooms.Single(pair => JsonNode.DeepEquals(
                        JsonValue.Create(pair.Value.Entry), state.Board.GetValueOrDefault("start_coordinates"))).Key;
                if (state.Pocket.Hull != 0 && !state.Pocket.Released && !state.Pocket.CapsuleLost && interpreter.Signals.Any(s => s.Key == "server_start_scene"))
                {
                    var spawn = state.Frames.Values.SelectMany(f => program.Graphs[f.Graph].Nodes.Values)
                        .Where(n => n.Atom == 278).Select(n => n.AtomParameters.GetValueOrDefault("dungeon_spawn_id")?["connection"]?["node"]?.ToString())
                        .OfType<string>().SelectMany(k => state.Frames.Values.Select(f => program.Graphs[f.Graph].Nodes.GetValueOrDefault(k)))
                        .OfType<AirGraphProgram.Node>().Select(n => n.Literal("blackboard_key")).OfType<string>()
                        .Select(k => state.Board.GetValueOrDefault(k)?.GetValue<int>()).FirstOrDefault();
                    if (spawn is not null)
                        state.Pocket.Current = state.Pocket.Rooms.Single(p => p.Value.SpawnId == spawn).Key;
                    else state.Pocket.Current = 0;
                }
                await host.PrepareAirVisitAsync(session, state, program, system, ship, ct);
                await host.PrepareAirPocketAsync(connection, tx, program, state, id, ship, ct);
                var announce = new List<Func<Task>>();
                foreach (var effect in interpreter.Effects)
                    await host.SettleAirEffectAsync(connection, tx, session, id, station, ship, effect, announce, ct);
                await using var save = new NpgsqlCommand(
                    $"UPDATE {host.characterSchema}.characters SET air_npe_state=$2, air_graph=$3::jsonb, air_checkpoint=$4, " +
                    "tutorial_first_login_handoff='none', air_npe_reveal_on_first_login=false WHERE id=$1", connection, tx);
                save.Parameters.AddWithValue(id);
                save.Parameters.AddWithValue((short)state.Status);
                save.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, state.Status == 1 ? JsonSerializer.Serialize(state) : DBNull.Value);
                save.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Integer, (object?)state.Checkpoint ?? DBNull.Value);
                if (!Current()) return 3;
                await save.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                foreach (var action in announce) await action();
                if (!Current()) return state.Status;
                if (attach)
                {
                    binding.Attached = true;
                    binding.Closed = () => Detach(session);
                    session.Closed += binding.Closed;
                    session.AttributesChanged += Changed;
                }
                try
                {
                    await host.PublishAirPocketAsync(session, id, station, program, state, attach, existingNpcs, previous, CancellationToken.None);
                }
                catch (Exception error) when (error is not OperationCanceledException && state.Status == 1)
                {
                    Console.Error.WriteLine($"AIR: private scene failed: {error.Message}");
                    if (await SkipAsync(session, id, CancellationToken.None) is { } skipped)
                    {
                        session.SendNotification("OnTutorialSkipped", "clientID");
                        AirNpeNotifications.NotifyStateChanged(session, id, skipped);
                    }
                    return 3;
                }
                var gap = interpreter.StageGap();
                if (gap is not null && binding.SkippableScene != state.Scene)
                {
                    var hint = ChatEnabled ? " Type !airskip in chat to skip this lesson without its rewards."
                        : " Chat is disabled. Use Skip Tutorial to leave the introduction.";
                    session.SendNotification("OnRemoteMessage", "clientID", new PyStr("CustomNotify"),
                        Py.Dict(("notify", new PyStr(gap + hint))));
                }
                binding.SkippableScene = gap is null ? null : state.Scene;
                Publish(binding, state, interpreter.Signals, attach && !fresh);
                if (state.Status != 1)
                {
                    Detach(session);
                    if (state.Status == 3) session.SendNotification("OnTutorialSkipped", "clientID");
                    AirNpeNotifications.NotifyStateChanged(session, id, state.Status);
                }
                else if (state.Frames.Values.SelectMany(f => f.Delays.Values).Cast<long?>().Min() is { } due)
                {
                    host.foundations.LocalTimers.Set("air:" + binding.Server,
                        TimeSpan.FromMilliseconds(Math.Max(0, due - host.now())), () => RefreshAsync(binding, false));
                }
                return state.Status;
            }
            catch (Exception e) when (e is InvalidDataException or KeyNotFoundException or FormatException or OverflowException)
            {
                Console.Error.WriteLine($"AIR: cannot continue scene: {e.Message}");
                if (await SkipAsync(binding.Session, binding.Character, ct) is { } skipped &&
                    binding.Session.CharacterId == binding.Character && !binding.Session.IsClosed)
                {
                    binding.Session.SendNotification("OnTutorialSkipped", "clientID");
                    AirNpeNotifications.NotifyStateChanged(binding.Session, binding.Character, skipped);
                }
                return 3;
            }
            finally { binding.Serial.Release(); }
        }

        private static void Publish(Binding binding, AirGraphState state, List<AirSignal> signals, bool resume)
        {
            var session = binding.Session;
            if (binding.Presenting && state.Board.TryGetValue("solar_system_id", out var currentSystem) &&
                binding.System != currentSystem?.ToString())
                session.SendNotification("OnClientNodeGraphUpdate", "charid", binding.Client,
                    Py.Dict(("solar_system_id", Py.JsonNodeToPyValue(currentSystem))));
            binding.System = state.Board.GetValueOrDefault("solar_system_id")?.ToString();
            var dungeon = state.Status == 1 && (state.Pocket.Capsule != 0 ||
                state.Pocket.Rooms.GetValueOrDefault(state.Pocket.Current)?.Visitor > 0) ? state.Pocket.Current : 0;
            if (binding.Dungeon != dungeon)
            {
                if (binding.Dungeon > 0) session.SendNotification("OnExitingDungeon", "shipid", new PyInt(binding.Dungeon));
                binding.Dungeon = dungeon;
                if (dungeon > 0)
                {
                    var room = state.Pocket.Rooms[dungeon];
                    session.SendNotification("OnEnteringDungeonRoom", "shipid", new PyInt(dungeon),
                        room.RoomId is { } roomId ? new PyInt(roomId) : PyNone.Instance,
                        new PyTuple([.. room.Anchor.Select(n => (PyValue)new PyReal(n))]),
                        new PyLong(room.Beacon), Py.JsonNodeToPyValue(JsonSerializer.SerializeToNode(room.Context)));
                }
            }
            void Start(int graph)
            {
                Stop(binding);
                binding.Client = new PyStr(Guid.NewGuid().ToString("N"));
                var board = new JsonObject { ["server_graph_instance_id"] = binding.Server };
                foreach (var (key, value) in state.Board) board[key] = value?.DeepClone();
                session.SendNotification("OnStartClientNodeGraph", "charid", new PyInt(graph), binding.Client, Py.JsonNodeToPyValue(board));
                binding.Presenting = true;
            }
            void Message(string key, JsonNode? value) =>
                session.SendNotification("OnClientNodeGraphMessage", "charid", binding.Client, new PyStr(key), Py.JsonNodeToPyValue(value));
            var replay = resume && state.ClientGraph != 0 && !signals.Any(s => s.Key == "start");
            if (replay)
            {
                Start(state.ClientGraph);
                if (state.Scene is not null) Message("server_start_scene", state.Scene);
                if (state.TaskKey is not null) Message(state.TaskKey, state.TaskValue);
            }
            foreach (var signal in signals)
            {
                switch (signal.Key)
                {
                    case "start": Start(signal.Value!.GetValue<int>()); break;
                    case "stop": Stop(binding); break;
                    case "local": break;
                    case "analytics": Console.WriteLine($"AIR: {signal.Value}"); break;
                    case "checkpoint":
                        session.SendNotification("OnAirNpeCheckpointChanged", "charid", new PyInt(binding.Character), Py.JsonNodeToPyValue(signal.Value));
                        break;
                    default:
                        if (binding.Presenting && !replay) Message(signal.Key, signal.Value);
                        break;
                }
            }
        }
    }
}
