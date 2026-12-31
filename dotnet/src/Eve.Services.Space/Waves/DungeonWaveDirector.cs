using System.Text.Json;
using Eve.Content;
using Eve.Data;
using Eve.Dungeons;
using Eve.Events;
using Eve.Npc;
using Eve.Scheduler;
using Npgsql;

namespace Eve.Services.Space.Waves;

/// <summary>What the director asks of the space: the NPCs of a wave made beside a point of a system, whether a pilot is in space in a system, and the NPCs taken out of space.</summary>
public interface IDungeonNpcSpawner
{
    /// <summary>
    /// Makes <paramref name="amount"/> NPCs rolled from <paramref name="selection"/> beside <paramref name="origin"/>. The answer lists the ships the simulation made; when fewer than
    /// <paramref name="amount"/> were made, or the simulation was not reachable, <see cref="DungeonSpawnResult.Error"/> says why.
    /// If supplied, <paramref name="register"/> persists the batch's IDs before any of them are exposed to the simulation.
    /// </summary>
    Task<DungeonSpawnResult> SpawnAsync(int solarSystemId, double[] origin, NpcSelection selection, int amount, CancellationToken cancellationToken,
        Func<IReadOnlyList<long>, CancellationToken, Task<bool>>? register = null);

    /// <summary>Whether any pilot is in space in the solar system.</summary>
    bool HasPilotsInSystem(int solarSystemId);

    /// <summary>Whether the character is in space in the solar system.</summary>
    bool IsPilotInSystem(long characterId, int solarSystemId);

    /// <summary>Whether the ship is still tracked in the simulation or its kill is being recorded.</summary>
    bool IsNpcTracked(int solarSystemId, long shipId);

    /// <summary>Takes NPCs out of space. No kill is announced for them.</summary>
    void Remove(IReadOnlyList<long> shipIds);
}

public interface IDungeonRoomActivity
{
    Task<bool> IsNearAsync(long owner, int systemId, double[] point, double meters, CancellationToken token);
    void WatchAttack(long shipId, Func<Task> attacked);
}

public sealed record DungeonSpawnResult(IReadOnlyList<long> ShipIds, string? Error, bool SceneUnavailable = false);

/// <summary>What a dungeon instance keeps of its start: the dungeon, where its NPCs come, and the waves (what each asks for).</summary>
public sealed record DungeonInstanceData(long DungeonID, int SolarSystemId, double[] Origin, IReadOnlyList<DungeonWaveData> Waves, string? MissionKey = null)
{
    /// <summary>The cosmic site whose rooms the dungeon is (its content instance), or null.</summary>
    public long? SiteId { get; init; }

    /// <summary>What started the dungeon, for the feature that waits for its end, or null.</summary>
    public string? StartedBy { get; init; }
    public DungeonDesign? Design { get; init; }
    public long? Revision { get; init; }
    public string? ModId { get; init; }
    public bool UsesMissionDelivery { get; init; }
    public bool HasHackingObjective { get; init; }
    public DungeonExpedition? Expedition { get; init; }
    public long? EditorSession { get; init; }
    public long? EditorShip { get; init; }
}

public sealed record DungeonExpedition(long SourceDungeonId, long SourceNameId, long DestinationNameId, int FactionId,
    int Difficulty, long? JournalEntryTemplateId);

/// <param name="Origin">Where the wave comes when it is not the dungeon's origin (the anchor of its room).</param>
public sealed record DungeonWaveData(int WaveIndex, string SpawnQuery, int Amount, double[]? Origin = null,
    int? AfterClear = null, int? OnAttack = null)
{
    public IReadOnlyList<DungeonSpawn>? AuthoredSpawns { get; init; }
}

/// <summary>The answer of <see cref="DungeonWaveDirector.StartAsync"/>: started (or the instance the pilot already has), or refused with the reason.</summary>
public sealed record DungeonStart(bool Started, long? InstanceId, string? Refusal);

/// <summary>An active dungeon as a deadspace pocket: its instance, its system and its origin in the scene (metres).</summary>
public sealed record DungeonPocket(
    long InstanceId,
    int SolarSystemId,
    double[] Origin,
    Eve.Dungeons.DungeonLayout? Layout = null,
    long? ArchetypeId = null,
    long OwnerId = 0,
    long DungeonId = 0,
    long? EntryObjectTypeId = null,
    IReadOnlyList<DesignObject>? Objects = null);

/// <summary>
/// Runs the NPC waves of a dungeon in order, on the shared content runtime (<c>Eve.Content</c>): one definition per dungeon, one sequential objective per wave whose target is the
/// number of its NPCs. A wave's objective spawns its NPCs in a scheduler job when it becomes the one to do (at once, or after its delay, so a timer wave is a delayed job), and each
/// NPC killed (its ship id is in <c>dungeon_wave_npcs</c>, and the kill is announced on the bus as <c>npc.killed</c>) advances that wave's objective. The next wave starts when the
/// objective is done: the content runtime sequences the waves, the durable scheduler handles timers, and PostgreSQL keeps the state.
/// The sweep restores surviving NPCs when a pilot returns to a recreated scene.
/// A sweep job ends the instance when its pilot is no longer in space in its system, and takes out the NPCs of every instance that has ended (completed, failed, abandoned or expired).
/// </summary>
public sealed partial class DungeonWaveDirector
{
    public Func<long, long, long, double, CancellationToken, Task<bool>>? EditorProtectionAsync { get; set; }

    private async Task ProtectAsync(DungeonInstanceData data, long id, double seconds, CancellationToken token)
    {
        if (data is not { StartedBy: "levelEditor", EditorSession: long session, EditorShip: long ship }) return;
        if (EditorProtectionAsync is not { } protect || (!await protect(session, ship, id, seconds, token) && seconds > 0))
            throw new InvalidDataException("The simulation could not protect the editor ship.");
    }

    public const string Kind = "dungeon";
    public const string DefinitionPrefix = "dungeon.";
    public const string WaveObjectiveName = "dungeon.wave";
    public const string SpawnJob = "dungeon.wave.spawn";
    public const string SweepJob = "dungeon.waves.sweep";
    public const string KillSubscriber = "dungeon.waves.kills";
    public const string NpcKilledTopic = "npc.killed";
    public const string AbandonReason = "the pilot left the system";
    public const string MissionEndedReason = "the mission of the dungeon is over";

    /// <summary>Mission dungeon keys that remain accepted, read in one batch for each sweep.</summary>
    public Func<IReadOnlyList<(long Owner, string MissionKey)>, CancellationToken,
        Task<IReadOnlySet<(long Owner, string MissionKey)>>>? MissionKeysStillNeeded { get; set; }
    public Func<CancellationToken, Task<IReadOnlyList<ContentInstance>>>? ClearedSharedSitesAsync { get; set; }
    public Func<IReadOnlyList<int>, CancellationToken, Task<IReadOnlySet<int>>>? DamageableMissionTypesAsync { get; set; }

    /// <summary>How long a dungeon lasts when it is not finished (its content expires then, and its NPCs are taken out by the sweep).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>How long a wave waits before it looks again for its pilot in the system.</summary>
    private const long WaveRetryMs = 15_000;

    /// <summary>How often the sweep looks at the pilots and the NPCs of the dungeons.</summary>
    public static readonly TimeSpan Sweep = TimeSpan.FromSeconds(10);

    private const string MigrationText = """
        CREATE TABLE dungeon_wave_spawns (
            instance_id bigint NOT NULL,
            wave_index integer NOT NULL,
            spawned_ms bigint NOT NULL,
            npc_count integer NOT NULL,
            PRIMARY KEY (instance_id, wave_index)
        );
        CREATE TABLE dungeon_wave_npcs (
            ship_id bigint PRIMARY KEY,
            instance_id bigint NOT NULL,
            wave_index integer NOT NULL
        );
        CREATE INDEX dungeon_wave_npcs_instance ON dungeon_wave_npcs (instance_id);
        """;

    private sealed record WaveDue(long InstanceId, int WaveIndex, double? Range = null, long DelayMs = 0)
    {
        public JobSpec At(long when) => new(SpawnJob, when) { Key = $"{InstanceId}:{WaveIndex}", Payload = this, OnDuplicate = OnDuplicate.Keep };
    }

    private readonly NpgsqlDataSource _source;
    private readonly ContentRuntime _content;
    private readonly DurableScheduler _scheduler;
    private readonly EventBus _bus;
    private readonly DungeonCatalog _catalog;
    private readonly WaveRules _rules;
    private readonly NpcSelector _selector;
    private readonly IDungeonNpcSpawner _spawner;
    private readonly string _schema;
    private readonly Action<string>? _log;
    private readonly Func<DateTimeOffset> _clock;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTimeOffset> _absentSince = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _restoring = new();

    /// <summary>
    /// How long a pilot may be out of the system before the dungeon ends. A logoff in space is an absence of the pilot's session, and a pilot
    /// who logs back in within this time is still in the system: the dungeon goes on (project rule, DEVIATIONS "Mission execution X13").
    /// </summary>
    public static readonly TimeSpan PilotAbsenceGrace = TimeSpan.FromSeconds(60);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _refusalsLogged = new();

    public DungeonWaveDirector(
        NpgsqlDataSource source, ContentRuntime content, DurableScheduler scheduler, EventBus bus, DungeonCatalog catalog, WaveRules rules, NpcSelector selector,
        IDungeonNpcSpawner spawner, string schema, Action<string>? log = null, Func<DateTimeOffset>? clock = null)
    {
        (_source, _content, _scheduler, _bus, _catalog, _rules, _selector, _spawner) = (source, content, scheduler, bus, catalog, rules, selector, spawner);
        _log = log;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _schema = Sql.CheckSchema(schema);
    }

    private string Q(string text) => Sql.In(_schema, text);

    public static string DefinitionOf(long dungeonID) => DefinitionPrefix + dungeonID;

    public static string ObjectiveOf(int waveIndex) => $"wave{waveIndex}";

    /// <summary>Creates the director's tables in the schema (the space schema of the host). Applied once; a second start changes nothing.</summary>
    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema, CancellationToken cancellationToken = default) =>
        Eve.Data.Migrations.ApplyAsync(source, schema, [
            new Eve.Data.Migration("001_dungeon_waves", MigrationText),
            new Eve.Data.Migration("002_dungeon_wave_spawn_order", "ALTER TABLE dungeon_wave_npcs ADD COLUMN spawn_ordinal integer"),
            new Eve.Data.Migration("003_dungeon_designs", DesignMigration),
        ], cancellationToken);

    /// <summary>
    /// Registers the objective type, the jobs and the subscriber, and defines the content of every dungeon the wave planner can run. Call it before the content runtime attaches
    /// (<see cref="ContentRuntime.AttachAsync"/>) and before the event bus starts.
    /// </summary>
    public async Task AttachAsync()
    {
        _content.RegisterObjectiveType(new WaveObjective());
        _scheduler.Register(SpawnJob, (context, token) => SpawnWaveAsync(context, token));
        _scheduler.Register(SweepJob, (context, token) => SweepAsync(context, token));
        foreach (Dungeon dungeon in _catalog.Dungeons)
        {
            if (WavePlanner.Plan(dungeon, _rules).Plan is { } plan)
            {
                _content.Define(Definition(plan));
            }
        }
        _bus.Subscribe("dungeon.editor.end", ["content.dungeon.completed", "content.dungeon.failed",
            "content.dungeon.expired", "content.dungeon.abandoned"], async (context, token) =>
        {
            var ended = context.Event.Json();
            if (ended.TryGetProperty("data", out var data) && data.TryGetProperty("editorShip", out var ship)
                && ship.ValueKind == JsonValueKind.Number && data.GetProperty("startedBy").GetString() == "levelEditor"
                && EditorProtectionAsync is { } protect)
                await protect(data.GetProperty("editorSession").GetInt64(), ship.GetInt64(),
                    ended.GetProperty("instanceId").GetInt64(), 0, token);
        });
        _bus.Subscribe(KillSubscriber, [NpcKilledTopic], (context, token) => OnKilledAsync(context, token));
        await _scheduler.EnsureRecurringAsync(SweepJob, "sweep", Sweep);
    }

    public const string MissionDeliveryObjective = "mission-container-delivery";

    /// <summary>
    /// Starts a dungeon for a pilot who is in space in the system: its waves are checked first (a wave the planner refuses, or a spawn query that names no pool or profile of the
    /// authority, refuses the whole dungeon, and nothing is started), then the instance is made in one transaction.
    /// </summary>
    public async Task<DungeonStart> StartAsync(long characterId, int solarSystemId, double[] origin, long dungeonID, CancellationToken cancellationToken = default,
        string? missionKey = null, Func<NpgsqlConnection, NpgsqlTransaction, long, CancellationToken, Task<bool>>? bindMission = null, TimeSpan? lifetime = null,
        long? editorRoomId = null, long? revision = null, long? editorSession = null, long? editorShip = null,
        bool? deliveryBeforeCombat = null, bool hasHackingObjective = false)
    {
        var saved = await ReadDesignAsync(dungeonID, revision, cancellationToken);
        var authored = saved?.Design.Build(Installed(dungeonID));
        if (ValidatedPlan(dungeonID, out var plan, authored, allowTrainingSite: hasHackingObjective) is { } refusal)
        {
            // a refused start is retried by every sweep of its mission: the reason is logged once per pilot and dungeon
            if (_refusalsLogged.TryAdd($"{characterId}:{dungeonID}", true))
                _log?.Invoke($"dungeon {dungeonID} of pilot {characterId} did not start: {refusal}");
            return Refused(refusal);
        }
        if (!_spawner.IsPilotInSystem(characterId, solarSystemId))
        {
            return Refused("the pilot is not in space in this system");
        }
        if (editorRoomId is { } selected)
        {
            if (DungeonRoomLayout.Build(authored ?? Installed(dungeonID), [0, 0, 0], GateRadii).Rooms.FirstOrDefault(room => room.RoomId == selected) is not { } room)
                return Refused("the requested room is not installed");
            // Place the requested room's entry at the pilot, preserving the layout of the entire site.
            origin = [origin[0] - room.EntryPoint[0], origin[1] - room.EntryPoint[1], origin[2] - room.EntryPoint[2]];
        }
        var data = InRooms(InstanceOf(dungeonID, solarSystemId, origin, plan!) with
        {
            Design = saved?.Design, Revision = saved?.Revision, EditorSession = editorSession, EditorShip = editorShip,
        }) with
        {
            MissionKey = missionKey, StartedBy = editorRoomId is null ? null : "levelEditor",
            UsesMissionDelivery = deliveryBeforeCombat.HasValue, HasHackingObjective = hasHackingObjective,
        };
        if (missionKey is not null)
            data = await WithAuthoredMissionSpawnsAsync(data, cancellationToken);
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var definition = Definition(plan!);
        if (deliveryBeforeCombat is { } first)
        {
            var delivery = new ObjectiveDef(MissionDeliveryObjective, "manual");
            definition = definition with { Objectives = first ? [delivery, .. definition.Objectives] : [.. definition.Objectives, delivery] };
        }
        if (hasHackingObjective)
            definition = definition with { Objectives = [.. definition.Objectives, new ObjectiveDef("recover-hacking-loot", "manual")] };
        StartResult started = await _content.StartSnapshotAsync(connection, transaction, definition, characterId, data, editorRoomId is null
            ? $"dungeon:{characterId}:{dungeonID}" : $"levelEditor:{characterId}",
            (long)(lifetime ?? Lifetime).TotalMilliseconds, cancellationToken);
        if (started.Created && bindMission is not null && !await bindMission(connection, transaction, started.Id, cancellationToken))
            return Refused("the mission no longer needs a dungeon");
        if (started.Created && data.EditorShip.HasValue)
        {
            try
            {
                await ProtectAsync(data, started.Id, (lifetime ?? Lifetime).TotalSeconds, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await ProtectAsync(data, started.Id, 0, CancellationToken.None);
                throw;
            }
        }
        else await transaction.CommitAsync(cancellationToken);
        _scheduler.Wake();
        return new DungeonStart(started.Created, started.Id, started.Created ? null : "the pilot already has this dungeon running");
    }

    public async Task<(long Dungeon, long Room, long Instance)?> CurrentEditorRoomAsync(long owner, int system,
        double[] position, CancellationToken token)
    {
        foreach (var instance in await _content.ActiveOfAsync(Kind, owner, token))
        {
            if (instance.Data<DungeonInstanceData>() is not { StartedBy: "levelEditor" } data ||
                data.SolarSystemId != system || Snapshot(data) is not { } snapshot)
                continue;
            var rooms = DungeonRoomLayout.Build(snapshot, data.Origin, GateRadii).Rooms;
            static double DistanceSquared(double[] a, double[] b) =>
                Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2) + Math.Pow(a[2] - b[2], 2);
            var nearest = rooms.MinBy(room => DistanceSquared(room.Anchor, position));
            if (nearest?.RoomId is { } roomId &&
                DistanceSquared(nearest.Anchor, position) <= Math.Pow(DungeonRoomLayout.RoomBaseDistanceMeters / 4, 2))
                return (data.DungeonID, roomId, instance.Id);
        }
        return null;
    }

    public async ValueTask StopEditorAsync(long owner, long? instanceId, CancellationToken token)
    {
        instanceId ??= (await _content.ActiveOfAsync(Kind, owner, token))
            .FirstOrDefault(instance => instance.Data<DungeonInstanceData>()?.StartedBy == "levelEditor")?.Id;
        if (instanceId is not { } id)
            return;

        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var instance = await _content.GetForUpdateAsync(connection, transaction, id, token);
        if (instance is null || instance.Kind != Kind || instance.Owner != owner || instance.Data<DungeonInstanceData>()?.StartedBy != "levelEditor")
            return;
        if (instance.State == "active")
            await _content.AbandonAsync(connection, transaction, id, "level editor reset", token);
        var ships = new List<long>();
        await using (var command = Sql.Command(connection, transaction,
            Q("DELETE FROM {schema}.dungeon_wave_npcs WHERE instance_id=$1 RETURNING ship_id"), id))
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) ships.Add(reader.GetInt64(0));
        await transaction.CommitAsync(token);
        if (ships.Count != 0) _spawner.Remove(ships);
        await ProtectAsync(instance.Data<DungeonInstanceData>()!, id, 0, CancellationToken.None);
        _absentSince.TryRemove(id, out _);
    }

    /// <summary>
    /// The rooms of a running site whose waves are all done (a room with no wave in the run is cleared). An acceleration gate out of a room is locked until
    /// </summary>
    public async Task<IReadOnlySet<string>> ClearedRoomKeysAsync(long instanceId, CancellationToken cancellationToken = default)
    {
        var instance = await _content.GetAsync(instanceId, cancellationToken);
        if (instance is not { Kind: Kind, State: "active" or "completed" }
            || instance.Data<DungeonInstanceData>() is not { } data || Snapshot(data) is not { } snapshot)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
        var layout = Eve.Dungeons.DungeonRoomLayout.Build(snapshot, data.Origin, GateRadii);
        var objectives = await _content.ObjectivesOfAsync(instanceId, cancellationToken);
        var planned = objectives.Where(o => o.Type == WaveObjectiveName).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        var done = objectives.Where(o => o.Type == WaveObjectiveName && o.State == "done").Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        var cleared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var room in layout.Rooms)
        {
            var waves = snapshot.Waves.Where(wave => wave.WaveIndex is { } index && planned.Contains(ObjectiveOf(index))
                && (wave.RoomKey ?? layout.Rooms[0].Key) == room.Key);
            if (waves.All(wave => done.Contains(ObjectiveOf(wave.WaveIndex!.Value))))
            {
                cleared.Add(room.Key);
            }
        }
        return cleared;
    }

    /// <summary>The radius of each gate type, from the SDE (type id to metres): the gates of a type not here are not placed.</summary>
    public IReadOnlyDictionary<long, double> GateRadii { get; set; } = new Dictionary<long, double>();

    public DungeonLayout? LayoutOf(DungeonInstanceData data) =>
        Snapshot(data) is { } dungeon ? DungeonRoomLayout.Build(dungeon, data.Origin, GateRadii) : null;

    /// <summary>
    /// The active dungeons: a mission pocket (its origin is 20 km ahead of the pilot) or an incursion site. Each is a deadspace pocket in the scene at its origin.
    /// </summary>
    public async Task<IReadOnlyList<DungeonPocket>> ActivePocketsAsync(CancellationToken cancellationToken = default)
    {
        var pockets = new List<DungeonPocket>();
        var active = await _content.ActiveByKindAsync(Kind, cancellationToken);
        var cleared = ClearedSharedSitesAsync is { } readCleared ? await readCleared(cancellationToken) : [];
        foreach (var instance in active.Concat(cleared).DistinctBy(instance => instance.Id))
        {
            if (instance.Data<DungeonInstanceData>() is { } data)
            {
                var dungeon = Snapshot(data);
                var layout = dungeon is null ? null : DungeonRoomLayout.Build(dungeon, data.Origin, GateRadii);
                pockets.Add(new DungeonPocket(instance.Id, data.SolarSystemId, data.Origin, layout, dungeon?.ArchetypeID,
                    instance.Owner, data.DungeonID, dungeon?.EntryObjectTypeID, data.Design?.Objects));
            }
        }
        return pockets;
    }

    internal Task<bool> HasVisitorAsync(int system, double[] origin, CancellationToken token) =>
        _spawner is IDungeonRoomActivity activity
            ? activity.IsNearAsync(NoPilotOwner, system, origin, DungeonRoomLayout.RoomBaseDistanceMeters / 4, token)
            : Task.FromResult(false);

    public const long NoPilotOwner = 0;

    /// <summary>
    /// Starts a dungeon that belongs to no pilot (an incursion's staging site): its waves are checked as <see cref="StartAsync"/> checks them, it lasts for
    /// <paramref name="lifetime"/> unless its feature ends it, and no pilot leaving its system abandons it. It is started once per <paramref name="uniqueKey"/>: a second
    /// start answers the instance that is running (its <see cref="DungeonStart.InstanceId"/>).
    /// </summary>
    public async Task<DungeonStart> StartForSystemAsync(int solarSystemId, double[] origin, long dungeonID, string uniqueKey, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await StartForSystemAsync(solarSystemId, origin, dungeonID, uniqueKey, lifetime, connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _scheduler.Wake();
        return result;
    }

    public async Task<StartResult?> GrantExpeditionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long sourceInstanceId, int system, double[] origin, long dungeonId,
        DungeonExpedition expedition, CancellationToken token)
    {
        if (ValidatedPlan(dungeonId, out var plan) is not null)
            return null;
        var data = InRooms(InstanceOf(dungeonId, system, origin, plan!)) with { Expedition = expedition };
        return await _content.StartSnapshotAsync(connection, transaction, Definition(plan!), characterId, data,
            FormattableString.Invariant($"expedition:{sourceInstanceId}"), (long)TimeSpan.FromDays(1).TotalMilliseconds, token);
    }

    /// <summary>The dungeon instance an NPC's ship came in a wave of, in the caller's transaction, or null. Its kill ends that: after <c>npc.killed</c> there is none.</summary>
    public async Task<long?> InstanceOfShipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, CancellationToken cancellationToken = default) =>
        await Sql.ScalarAsync(connection, transaction, Q("SELECT instance_id FROM {schema}.dungeon_wave_npcs WHERE ship_id = $1"), cancellationToken, shipId) as long?;

    public async Task<IReadOnlyList<long>> NpcShipsOfAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT ship_id FROM {schema}.dungeon_wave_npcs WHERE instance_id = $1"), instanceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>The dungeon an NPC's ship came in a wave of, or null.</summary>
    public async Task<long?> DungeonOfShipAsync(long shipId, CancellationToken cancellationToken = default) =>
        (await DataOfShipAsync(shipId, cancellationToken))?.DungeonID;

    public async Task<DungeonInstanceData?> DataOfShipAsync(long shipId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("SELECT instance_id FROM {schema}.dungeon_wave_npcs WHERE ship_id = $1"), shipId);
        return await command.ExecuteScalarAsync(cancellationToken) is long instanceId && await _content.GetAsync(instanceId, cancellationToken) is { } instance
            ? instance.Data<DungeonInstanceData>()
            : null;
    }

    /// <summary>
    /// <see cref="StartForSystemAsync(int, double[], long, string, TimeSpan, CancellationToken)"/> in the caller's transaction (a feature's job starts its sites in the same
    /// commit as its own rows, and holds no second connection while it does). The rooms of a cosmic site (<paramref name="siteId"/>) hold their own waves: each comes
    /// at the anchor of its room; so do the waves of a dungeon with <paramref name="startedBy"/>, which its end carries (<see cref="DungeonInstanceData.StartedBy"/>).
    /// </summary>
    public async Task<DungeonStart> StartForSystemAsync(int solarSystemId, double[] origin, long dungeonID, string uniqueKey, TimeSpan lifetime, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken = default, long? siteId = null, string? startedBy = null,
        DungeonDesign? design = null, string? modId = null)
    {
        var saved = design is null ? await ReadDesignAsync(connection, transaction, dungeonID, null, cancellationToken) : null;
        design ??= saved?.Design;
        if (ValidatedPlan(dungeonID, out var plan, design?.Build(Installed(dungeonID))) is { } refusal)
        {
            return Refused(refusal);
        }
        var data = InstanceOf(dungeonID, solarSystemId, origin, plan!) with
        {
            Design = design, Revision = saved?.Revision, ModId = modId,
        };
        if (siteId is not null || startedBy is not null || design is not null)
        {
            data = InRooms(data) with { SiteId = siteId, StartedBy = startedBy };
        }
        StartResult started = await _content.StartSnapshotAsync(connection, transaction, Definition(plan!), NoPilotOwner, data, uniqueKey, (long)lifetime.TotalMilliseconds, cancellationToken);
        return new DungeonStart(started.Created, started.Id, started.Created ? null : "the dungeon is already running");
    }

    /// <summary>The waves at the anchors of their rooms. A room no placed gate leads to cannot be entered: its waves come at the dungeon's origin.</summary>
    private DungeonInstanceData InRooms(DungeonInstanceData data)
    {
        if (Snapshot(data) is not { } dungeon)
        {
            return data;
        }
        var layout = Eve.Dungeons.DungeonRoomLayout.Build(dungeon, data.Origin, GateRadii);
        var led = layout.Gates.Select(gate => gate.DestinationRoomKey).ToHashSet(StringComparer.Ordinal);
        var anchors = layout.Rooms.Where(room => room.Index == 0 || led.Contains(room.Key)).ToDictionary(room => room.Key, room => room.Anchor, StringComparer.Ordinal);
        var roomOf = dungeon.Waves.Where(wave => wave is { WaveIndex: not null, RoomKey: not null }).ToDictionary(wave => wave.WaveIndex!.Value, wave => wave.RoomKey!);
        return data with
        {
            Waves = [.. data.Waves.Select(wave => roomOf.TryGetValue(wave.WaveIndex, out var room) && anchors.TryGetValue(room, out var anchor) ? wave with { Origin = anchor } : wave)],
        };
    }

    private async Task<DungeonInstanceData> WithAuthoredMissionSpawnsAsync(DungeonInstanceData data, CancellationToken token)
    {
        if (DamageableMissionTypesAsync is not { } damageable || _catalog.GetDungeon(data.DungeonID) is not DungeonFound { Dungeon: var dungeon })
            return data;
        var authored = dungeon.Waves
            .Select(wave => (wave.WaveIndex, Spawns: WaveComposition.AuthoredMissionSpawns(wave)))
            .Where(wave => wave.WaveIndex.HasValue && wave.Spawns is not null)
            .ToDictionary(wave => wave.WaveIndex!.Value, wave => wave.Spawns!);
        if (authored.Count == 0)
            return data;

        var types = await damageable([.. authored.Values.SelectMany(spawns => spawns).Select(spawn => (int)spawn.TypeID!.Value).Distinct()], token);
        return data with
        {
            Waves = [.. data.Waves.Select(wave => authored.TryGetValue(wave.WaveIndex, out var spawns) &&
                spawns.All(spawn => types.Contains((int)spawn.TypeID!.Value))
                    ? wave with { AuthoredSpawns = spawns } : wave)],
        };
    }

    /// <summary>The waves of a dungeon, checked against the planner and the NPC authority: the plan, or why there is none (nothing starts then).</summary>
    private string? ValidatedPlan(long dungeonID, out WavePlan? plan, Dungeon? authored = null, bool allowTrainingSite = false)
    {
        plan = null;
        if (_catalog.GetDungeon(dungeonID) is not DungeonFound found)
        {
            return $"dungeon {dungeonID} is not in the catalog";
        }
        var dungeon = authored ?? found.Dungeon;
        if (allowTrainingSite && dungeonID is (4091 or 4092) && dungeon.Waves.Count == 0 && dungeon.SiteFamily is ("data" or "relic"))
        {
            plan = new WavePlan(dungeonID, []);
            return null;
        }
        WavePlanAnswer answer = WavePlanner.Plan(dungeon, authored is null ? _rules : null);
        if (answer.Plan is not { } checkedPlan)
        {
            return answer.Refusal!;
        }
        foreach (PlannedWave wave in checkedPlan.Waves)
        {
            var (_, refusal) = WaveComposition.Resolve(_selector, wave.SpawnQuery);
            if (refusal is not null)
            {
                return $"wave {wave.WaveIndex}: {refusal}";
            }
        }
        plan = checkedPlan;
        return null;
    }

    /// <summary>Where the rooms of a dungeon are, by key, when the dungeon is at the origin.</summary>
    public IReadOnlyDictionary<string, double[]> RoomAnchorsOf(long dungeonID, double[] origin) => _catalog.GetDungeon(dungeonID) is DungeonFound { Dungeon: var dungeon }
        ? Eve.Dungeons.DungeonRoomLayout.Build(dungeon, origin, GateRadii).Rooms.ToDictionary(room => room.Key, room => room.Anchor, StringComparer.Ordinal)
        : new Dictionary<string, double[]>();

    private static DungeonInstanceData InstanceOf(long dungeonID, int solarSystemId, double[] origin, WavePlan plan) =>
        new(dungeonID, solarSystemId, origin, plan.Waves.Select(w => new DungeonWaveData(w.WaveIndex, w.SpawnQuery, w.Amount,
            AfterClear: w.Trigger == WaveTrigger.WaveCleared && plan.Parallel ? w.Prerequisite ?? w.WaveIndex - 1 : null,
            OnAttack: w.Trigger == WaveTrigger.Attacked ? w.Prerequisite : null)).ToList());

    /// <summary>Independent groups count their own casualties even when later groups are already fighting.</summary>
    private static ContentDefinition Definition(WavePlan plan)
    {
        var objectives = plan.Waves
            .Select(wave => new ObjectiveDef(ObjectiveOf(wave.WaveIndex), WaveObjectiveName, new
            {
                waveIndex = wave.WaveIndex,
                delayMs = (long)wave.DelaySeconds * 1000,
                deferred = plan.Parallel && wave.Trigger is WaveTrigger.Attacked or WaveTrigger.WaveCleared,
                range = wave.Trigger is WaveTrigger.RoomEntered or WaveTrigger.RoomTimer
                    ? DungeonRoomLayout.RoomBaseDistanceMeters / 4 : wave.RangeMeters,
            }, Target: wave.Amount))
            .ToList();
        return new ContentDefinition(Kind, DefinitionOf(plan.DungeonID), objectives)
        {
            DurationMs = (long)Lifetime.TotalMilliseconds,
            Order = plan.Parallel ? ObjectiveOrder.Parallel : ObjectiveOrder.Sequential,
        };
    }

    private static DungeonStart Refused(string reason) => new(false, null, reason);

    /// <summary>The wave plan of a dungeon, or why it has none.</summary>
    /// <summary>
    /// Why the dungeon cannot start now (no plan, or a spawn query the NPC authority does not resolve), or null when it can start. The same check
    /// <see cref="StartAsync"/> makes before it creates the instance; an offer uses it so that an accepted mission can always start.
    /// </summary>
    public string? StartRefusalOf(long dungeonID) => ValidatedPlan(dungeonID, out _, allowTrainingSite: true);

    public WavePlanAnswer PlanOf(long dungeonID) => _catalog.GetDungeon(dungeonID) switch
    {
        DungeonFound found => WavePlanner.Plan(found.Dungeon, _rules),
        var other => new WavePlanAnswer(null, $"dungeon {dungeonID}: {(other as DungeonNoTemplate)?.Reason ?? (other as DungeonNotInCatalog)?.Reason}"),
    };

    /// <summary>The objective of a wave: it spawns the wave's NPCs when it becomes the one to do (a delayed job for a timer wave), and counts their kills.</summary>
    public sealed class WaveObjective : Eve.Content.ObjectiveType
    {
        public override string Name => WaveObjectiveName;

        public override async Task ActivatedAsync(ActivationContext context, CancellationToken cancellationToken)
        {
            int waveIndex = context.Objective.Params.GetProperty("waveIndex").GetInt32();
            long delayMs = context.Objective.Params.TryGetProperty("delayMs", out var delay) ? delay.GetInt64() : 0;
            if (context.Objective.Params.TryGetProperty("deferred", out var deferred) && deferred.GetBoolean())
                return;
            double? range = context.Objective.Params.TryGetProperty("range", out var radius) && radius.ValueKind == JsonValueKind.Number
                ? radius.GetDouble() : null;
            var due = new WaveDue(context.Objective.InstanceId, waveIndex, range, delayMs);
            await context.Scheduler.ScheduleAsync(context.Connection, context.Transaction,
                due.At(context.Scheduler.Now + (range is null ? delayMs : 0)), cancellationToken);
        }
    }

    private async Task SpawnWaveAsync(JobContext context, CancellationToken cancellationToken)
    {
        WaveDue due = context.Payload<WaveDue>()!;
        var instance = (await _content.ReadInstancesAsync(context.Connection, context.Transaction, [due.InstanceId], cancellationToken)).SingleOrDefault();
        if (instance is not { State: "active" } || instance.Data<DungeonInstanceData>() is not { } data)
        {
            return;   // the dungeon ended before its wave came: nothing to spawn
        }
        // once per wave, in the transaction of the job: a wave that has its row is not made again (a restart, a retry)
        if (await Sql.ScalarAsync(context.Connection, context.Transaction, Q("SELECT 1 FROM {schema}.dungeon_wave_spawns WHERE instance_id = $1 AND wave_index = $2"),
                cancellationToken, due.InstanceId, due.WaveIndex) is not null)
        {
            return;
        }
        DungeonWaveData wave = data.Waves.Single(w => w.WaveIndex == due.WaveIndex);
        (NpcSelection? selection, string? refusal) = wave.AuthoredSpawns is { } spawns
            ? (WaveComposition.ResolveAuthored(_selector, wave.SpawnQuery, spawns), null)
            : WaveComposition.Resolve(_selector, wave.SpawnQuery);
        if (selection is null)
        {
            await _content.FailAsync(context.Connection, context.Transaction, instance.Id, $"wave {due.WaveIndex}: {refusal}", cancellationToken);
            return;
        }
        // The simulation keeps a system's scene only while a pilot is in it; system-owned waves wait for any pilot, while character-owned waves wait for their owner.
        bool sceneLoaded = instance.Owner == NoPilotOwner
            ? _spawner.HasPilotsInSystem(data.SolarSystemId)
            : _spawner.IsPilotInSystem(instance.Owner, data.SolarSystemId);
        if (!sceneLoaded)
        {
            context.RunAgainAt(context.NowMs + WaveRetryMs);
            return;
        }
        if ((data.StartedBy == "levelEditor" || data.ModId is not null) &&
            await _content.GetForUpdateAsync(context.Connection, context.Transaction, instance.Id, cancellationToken) is not { State: "active" })
            return;
        if (due.Range is { } range && (instance.Owner != NoPilotOwner || data.Design is not null))
        {
            if (_spawner is not IDungeonRoomActivity activity || !await activity.IsNearAsync(instance.Owner, data.SolarSystemId, wave.Origin ?? data.Origin, range, cancellationToken))
            {
                context.RunAgainAt(context.NowMs + 1000);
                return;
            }
            if (due.DelayMs > 0)
            {
                context.RunAgainAt(context.NowMs + due.DelayMs, due with { Range = null, DelayMs = 0 });
                return;
            }
        }
        DungeonSpawnResult result = await _spawner.SpawnAsync(data.SolarSystemId, wave.Origin ?? data.Origin, selection, wave.Amount, cancellationToken);
        if (result.SceneUnavailable)
        {
            if (result.ShipIds.Count > 0)
            {
                _spawner.Remove(result.ShipIds);
            }
            context.RunAgainAt(context.NowMs + WaveRetryMs);
            return;
        }
        await Sql.ExecuteAsync(context.Connection, context.Transaction, Q("INSERT INTO {schema}.dungeon_wave_spawns (instance_id, wave_index, spawned_ms, npc_count) VALUES ($1, $2, $3, $4)"),
            cancellationToken, instance.Id, due.WaveIndex, context.NowMs, result.ShipIds.Count);
        for (var ordinal = 0; ordinal < result.ShipIds.Count; ordinal++)
        {
            await Sql.ExecuteAsync(context.Connection, context.Transaction, Q("INSERT INTO {schema}.dungeon_wave_npcs (ship_id, instance_id, wave_index, spawn_ordinal) VALUES ($1, $2, $3, $4)"),
                cancellationToken, result.ShipIds[ordinal], instance.Id, due.WaveIndex, ordinal);
        }
        WatchAttacks(instance.Id, data, wave.WaveIndex, result.ShipIds);
        if (result.Error is not null || result.ShipIds.Count < wave.Amount)
        {
            string reason = $"{result.ShipIds.Count} of {wave.Amount} NPCs were made" + (result.Error is null ? "" : $": {result.Error}");
            await _content.FailAsync(context.Connection, context.Transaction, instance.Id, $"wave {due.WaveIndex}: {reason}", cancellationToken);
        }
    }

    private void WatchAttacks(long instanceId, DungeonInstanceData data, int group, IReadOnlyList<long> ships)
    {
        var reinforcements = data.Waves.Where(w => w.OnAttack == group).ToArray();
        if (reinforcements.Length == 0 || _spawner is not IDungeonRoomActivity activity) return;
        foreach (var ship in ships)
            activity.WatchAttack(ship, async () =>
            {
                foreach (var wave in reinforcements)
                    await _scheduler.ScheduleAsync(new WaveDue(instanceId, wave.WaveIndex).At(_scheduler.Now));
            });
    }

    /// <summary>An NPC was destroyed: when it belongs to a wave, that wave's objective counts it (once: its row goes with the count).</summary>
    private async Task OnKilledAsync(EventContext context, CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(context.Event.PayloadJson);
        if (!document.RootElement.TryGetProperty("shipId", out var shipElement) || !shipElement.TryGetInt64(out long shipId))
        {
            return;
        }
        long instanceId;
        int waveIndex;
        await using (var command = Sql.Command(context.Connection, context.Transaction, Q("DELETE FROM {schema}.dungeon_wave_npcs WHERE ship_id = $1 RETURNING instance_id, wave_index"), shipId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return;
            }
            (instanceId, waveIndex) = (reader.GetInt64(0), reader.GetInt32(1));
        }
        await _content.ProgressAsync(context.Connection, context.Transaction, instanceId, ObjectiveOf(waveIndex), 1, cancellationToken);
        if (await Sql.ScalarAsync(context.Connection, context.Transaction,
                Q("SELECT 1 FROM {schema}.dungeon_wave_npcs WHERE instance_id = $1 AND wave_index = $2 LIMIT 1"),
                cancellationToken, instanceId, waveIndex) is not null)
            return;
        var instance = (await _content.ReadInstancesAsync(context.Connection, context.Transaction, [instanceId], cancellationToken)).SingleOrDefault();
        if (instance is not { State: "active" } || instance.Data<DungeonInstanceData>() is not { } data) return;
        foreach (var wave in data.Waves.Where(w => w.AfterClear == waveIndex || w.OnAttack == waveIndex))
            await _scheduler.ScheduleAsync(context.Connection, context.Transaction,
                new WaveDue(instanceId, wave.WaveIndex).At(_scheduler.Now), cancellationToken);
    }

    private async Task RestoreWaveNpcsAsync(long instanceId, DungeonInstanceData data, CancellationToken cancellationToken)
    {
        if (!_spawner.HasPilotsInSystem(data.SolarSystemId) || !_restoring.TryAdd(instanceId, 0))
            return;

        try
        {
            var missing = new List<(long ShipId, int WaveIndex, int? SpawnOrdinal)>();
            await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
            await using (var command = Sql.Command(connection, null,
                Q("SELECT ship_id, wave_index, spawn_ordinal FROM {schema}.dungeon_wave_npcs WHERE instance_id = $1"), instanceId))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var shipId = reader.GetInt64(0);
                    if (!_spawner.IsNpcTracked(data.SolarSystemId, shipId))
                        missing.Add((shipId, reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt32(2)));
                }
            }

            foreach (var group in missing.GroupBy(npc => npc.WaveIndex))
            {
                var wave = data.Waves.Single(wave => wave.WaveIndex == group.Key);
                (NpcSelection? selection, string? refusal) = wave.AuthoredSpawns is { } spawns
                    ? (WaveComposition.ResolveAuthored(_selector, wave.SpawnQuery, group.Select(npc => spawns[npc.SpawnOrdinal!.Value])), null)
                    : WaveComposition.Resolve(_selector, wave.SpawnQuery);
                if (selection is null)
                {
                    _log?.Invoke($"dungeon {instanceId} wave {group.Key} could not be restored: {refusal}");
                    continue;
                }

                var oldIds = group.Select(npc => npc.ShipId).ToArray();
                var result = await _spawner.SpawnAsync(data.SolarSystemId, wave.Origin ?? data.Origin, selection, oldIds.Length, cancellationToken,
                    (newIds, token) => RegisterRestoredNpcsAsync(instanceId, data.SolarSystemId, oldIds, newIds, token));
                WatchAttacks(instanceId, data, group.Key, result.ShipIds);
                if (result.SceneUnavailable)
                    break;
                if (result.Error is not null)
                    _log?.Invoke($"dungeon {instanceId} wave {group.Key} could not be fully restored: {result.Error}");
            }
        }
        finally
        {
            _restoring.TryRemove(instanceId, out _);
        }
    }

    private async Task<bool> RegisterRestoredNpcsAsync(long instanceId, int systemId, long[] oldIds, IReadOnlyList<long> newIds, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (newIds.Count != oldIds.Length || oldIds.Any(id => _spawner.IsNpcTracked(systemId, id))
            || await _bus.HasUnprocessedAsync(connection, transaction, SpaceSessions.NpcDeathSubscriber, SpaceSessions.NpcDeathTopic, long.MaxValue, cancellationToken)
            || await _bus.HasUnprocessedAsync(connection, transaction, KillSubscriber, NpcKilledTopic, long.MaxValue, cancellationToken))
            return false;

        var updated = await Sql.ExecuteAsync(connection, transaction, Q("""
            UPDATE {schema}.dungeon_wave_npcs AS npc SET ship_id = replacement.new_id
            FROM unnest($1::bigint[], $2::bigint[]) AS replacement(old_id, new_id)
            WHERE npc.ship_id = replacement.old_id AND npc.instance_id = $3
            """), cancellationToken, oldIds, newIds.ToArray(), instanceId);
        if (updated != oldIds.Length || await _content.GetForUpdateAsync(connection, transaction, instanceId, cancellationToken) is not { State: "active" })
            return false;

        // A kill can arrive as soon as the simulation sees a replacement. Unspawned IDs remain eligible for the next sweep.
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task SweepAsync(JobContext context, CancellationToken cancellationToken)
    {
        var abandoned = new List<long>();
        var active = await _content.ActiveByKindAsync(Kind, cancellationToken);
        var missionKeys = new List<(long Owner, string MissionKey)>();
        foreach (var instance in active)
        {
            if (instance.Owner != NoPilotOwner && instance.Data<DungeonInstanceData>() is { MissionKey: { } missionKey })
                missionKeys.Add((instance.Owner, missionKey));
        }
        var stillNeeded = MissionKeysStillNeeded is { } readMissionKeys
            ? await readMissionKeys(missionKeys.Distinct().ToArray(), cancellationToken)
            : null;
        foreach (ContentInstance instance in active)
        {
            if (instance.Owner == NoPilotOwner || instance.Data<DungeonInstanceData>() is not { } data) continue;
            // A mission that was quit, expired, failed or turned in no longer needs its pocket: it must not keep its NPCs in space or hold the unique key
            // that a later acceptance of the same dungeon starts under.
            if (data.MissionKey is { } missionKey && stillNeeded is not null && !stillNeeded.Contains((instance.Owner, missionKey)))
            {
                if (await _content.AbandonAsync(context.Connection, context.Transaction, instance.Id, MissionEndedReason, cancellationToken))
                {
                    abandoned.Add(instance.Id);
                    _absentSince.TryRemove(instance.Id, out _);
                    _log?.Invoke($"dungeon {instance.Definition} (instance {instance.Id}) of pilot {instance.Owner} abandoned: its mission {missionKey} is over");
                }
                continue;
            }
            if (data.Expedition is not null || data.UsesMissionDelivery || _spawner.IsPilotInSystem(instance.Owner, data.SolarSystemId))
            {
                _absentSince.TryRemove(instance.Id, out _);
                continue;
            }
            var now = _clock();
            var since = _absentSince.GetOrAdd(instance.Id, now);
            if (now - since < PilotAbsenceGrace) continue;
            if (await _content.AbandonAsync(context.Connection, context.Transaction, instance.Id, AbandonReason, cancellationToken))
            {
                abandoned.Add(instance.Id);
                _absentSince.TryRemove(instance.Id, out _);
                _log?.Invoke($"dungeon {instance.Definition} (instance {instance.Id}) of pilot {instance.Owner} abandoned: the pilot has been out of system {data.SolarSystemId} for {(now - since).TotalSeconds:0} s");
            }
        }
        var withNpcs = new List<(long InstanceId, long[] ShipIds)>();
        await using (var command = Sql.Command(context.Connection, context.Transaction,
            Q("SELECT instance_id, array_agg(ship_id) FROM {schema}.dungeon_wave_npcs GROUP BY instance_id")))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                withNpcs.Add((reader.GetInt64(0), reader.GetFieldValue<long[]>(1)));
            }
        }
        var removed = new List<long>();
        foreach (var (instanceId, shipIds) in withNpcs)
        {
            if (_restoring.ContainsKey(instanceId))
                continue;
            if (!abandoned.Contains(instanceId) && await _content.GetAsync(instanceId, cancellationToken) is { State: "active" } instance)
            {
                if (instance.Data<DungeonInstanceData>() is { } data && _spawner.HasPilotsInSystem(data.SolarSystemId)
                    && shipIds.Any(shipId => !_spawner.IsNpcTracked(data.SolarSystemId, shipId)))
                {
                    context.AfterCommit(token => RestoreWaveNpcsAsync(instanceId, data, token));
                }
                continue;
            }
            await using var command = Sql.Command(context.Connection, context.Transaction, Q("DELETE FROM {schema}.dungeon_wave_npcs WHERE instance_id = $1 RETURNING ship_id"), instanceId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                removed.Add(reader.GetInt64(0));
            }
        }
        if (removed.Count > 0)
        {
            _spawner.Remove(removed);
        }
    }
}
