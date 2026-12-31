using System.Text.Json;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Services.Space;

/// <summary>
/// its vitals and limits from the static data, and its slim state from the record. A change of the record's state is given to the simulation, and a
/// damage notice of the simulation is a state event of the record, applied in the transaction of the record's own event (FOUNDATIONS rule 1).
/// </summary>
public sealed class SpaceStructures
{
    /// <summary>The bus subscriber's name: a name is a contract, so it is never renamed.</summary>
    public const string SubscriberName = "structure.space";

    // the attributes of a structure's points, resonances, damage limits and repair pauses (SDE dogma attributes)
    private const int ShieldCapacity = 263, ArmorHitPoints = 265, HullPoints = 9, Radius = 162, ShieldRechargeRate = 479;
    private const int ShieldDamageLimit = 2034, ArmorDamageLimit = 2035, StructureDamageLimit = 2036;
    private const int ShieldRepairPause = 3354, ArmorRepairPause = 3355, HullRepairPause = 3356;
    private static readonly int[] ShieldResonances = [271, 274, 273, 272];
    private static readonly int[] ArmorResonances = [267, 270, 269, 268];
    private static readonly int[] HullResonances = [113, 110, 109, 111];

    /// <summary>Unix milliseconds to the client's file time (100 ns since 1601), the timers of a structure.</summary>
    private const long UnixEpochFileTime = 116_444_736_000_000_000L;

    private readonly ISimulation _sim;
    private readonly SpaceSessions _space;
    private readonly NpgsqlDataSource _source;
    private readonly StructureStore _store;
    private readonly StructureTimers _timers;
    private readonly DogmaStatic _statics;
    private readonly PgItemStore? _items;
    private readonly MoonExtractionStore? _moonExtractions;
    private readonly Action<string>? _log;
    private readonly SystemRestoreRetry _restoreRetry;
    private readonly StructureDamagePersistence _damage = new();
    private volatile Task _previousLinkWrites = Task.CompletedTask;

    public SpaceStructures(ISimulation sim, SpaceSessions space, NpgsqlDataSource source, StructureStore store, StructureTimers timers, DogmaStatic statics,
        Action<string>? log = null, PgItemStore? items = null, MoonExtractionStore? moonExtractions = null)
    {
        _sim = sim;
        _space = space;
        _source = source;
        _store = store;
        _timers = timers;
        _timers.HasPendingDamage = id => !_damage.DrainAsync(id).IsCompleted;
        _timers.SynchronizeRepairDamageAsync = SynchronizeRepairDamageAsync;
        _statics = statics;
        _items = items;
        _moonExtractions = moonExtractions;
        _log = log;
        _restoreRetry = new SystemRestoreRetry(space.HasPilotsIn, RestoreOnceAsync,
            (system, error) => _log?.Invoke($"the structures of system {system} were not put back: {error.Message}"),
            space.RestorationStopping);
        _sim.Received += OnReceived;
        _sim.Lost += () => _previousLinkWrites = _damage.DrainAsync();
        _space.SystemEntered += SystemEntered;
        _space.RestoreStructuresAsync = RestoreAsync;
    }

    /// <summary>Subscribes to the structures' state and name changes before the foundations start.</summary>
    public void Subscribe(Eve.Events.EventBus events)
    {
        events.Subscribe(SubscriberName, [StructureTimers.StateChangedTopic], (context, _) =>
        {
            OnStateChanged(context.Event.Payload<StructureStateChanged>()!);
            return Task.CompletedTask;
        });
        events.Subscribe("structure.rename.space", [StructureStore.RenamedTopic], (context, cancellation) =>
            PlaceAsync(context.Event.Payload<StructureRenamed>()!.StructureId, cancellation));
    }

    /// <summary>
    /// The structures of a system that are in space are put in its scene, with their state as the record has it (a structure still being anchored
    /// is in space; one not yet anchored is not). Pending hits from the previous simulation must be durable before placement.
    /// </summary>
    public async Task RestoreAsync(int solarSystemId, CancellationToken cancellationToken = default)
    {
        try { await RestoreOnceAsync(solarSystemId, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            _log?.Invoke($"the structures of system {solarSystemId} were not put back: {error.Message}");
            _restoreRetry.Request(solarSystemId);
        }
    }

    private async Task RestoreOnceAsync(int solarSystemId, CancellationToken cancellationToken)
    {
        await _previousLinkWrites.WaitAsync(cancellationToken);
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        var inSpace = (await _store.ListAsync(connection, null, includeGone: false, cancellationToken))
            .Where(record => record.SolarSystemId == solarSystemId && record.Snapshot.State != StructureState.Unanchored)
            .ToList();
        if (inSpace.Count == 0) return;
        await _statics.EnsureTypesAsync(inSpace.Select(record => record.TypeId), cancellationToken);
        Exception? failure = null;
        foreach (var record in inSpace)
        {
            if (_statics.Type(record.TypeId) is not { } type)
            {
                _log?.Invoke($"structure {record.Snapshot.StructureId} of type {record.TypeId} is not in the static data and is not put in space");
                continue;
            }
            try
            {
                if (!await _sim.PlaceStructureAsync(await PlacementAsync(connection, record, type, cancellationToken), cancellationToken))
                    throw new InvalidOperationException($"structure {record.Snapshot.StructureId} placement failed");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) { failure ??= error; }
        }
        if (failure is not null) throw failure;
    }

    /// <summary>
    /// A structure that was just anchored is put in space when a pilot is in its system (a system without pilots gets it on entry, <see cref="RestoreAsync"/>).
    /// Repeating a placement refreshes the name and jump bridge destination without rebuilding the body.
    /// </summary>
    public async Task PlaceAsync(long structureId, CancellationToken cancellationToken = default)
    {
        try
        {
            await _previousLinkWrites.WaitAsync(cancellationToken);
            await using var connection = await _source.OpenConnectionAsync(cancellationToken);
            var record = await _store.GetAsync(connection, null, structureId, forUpdate: false, cancellationToken);
            if (record is null || record.Snapshot.State == StructureState.Unanchored || record.Snapshot.DestroyedMs > 0 || !_space.HasPilotsIn(record.SolarSystemId))
            {
                return;
            }
            await _statics.EnsureTypesAsync([record.TypeId], cancellationToken);
            if (_statics.Type(record.TypeId) is { } type)
            {
                _sim.PlaceStructure(await PlacementAsync(connection, record, type, cancellationToken));
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"the anchored structure {structureId} was not put in space: {error.Message}");
        }
    }

    /// <summary>
    /// A hit on a structure: the record applies it as a damage event, in one transaction with the event it publishes. A depleted layer is the layer that was
    /// emptied; a hit that only paused the repair lands on the layer the state names.
    /// </summary>
    public async Task DamageAsync(SimStructureDamaged damaged, CancellationToken cancellationToken = default)
    {
        await StructureDamagePersistence.RetryBoundaryAsync(damaged.StructureId, PersistAsync, _log);

        async Task PersistAsync()
        {
            await using var connection = await _source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var id = damaged.StructureId;
            var record = await _store.GetAsync(connection, transaction, id, forUpdate: true, cancellationToken);
            if (record is null || record.Snapshot.DestroyedMs > 0)
                return;
            var saved = damaged.Checkpoint;
            var state = record.Snapshot.State;
            long? damageAtMs = null;
            if (saved is not null)
            {
                if (saved.State != state || !StructureState.IsVulnerable(state) || saved.At < UnixEpochFileTime ||
                    record.Doc["damageCheckpoint"]?["At"]?.GetValue<long>() > saved.At)
                    return;
                damageAtMs = (saved.At - UnixEpochFileTime) / 10_000;
                if (damageAtMs < record.Snapshot.StateStartedMs)
                    return;
            }

            // A sample below the attack threshold records health without starting a repair timer.
            if (saved is null || damaged.Depleted != 0 || damaged.OverThreshold || damaged.Attack is not null)
            {
                var layer = damaged.Depleted switch
                {
                    1 => StructureLayer.Shield,
                    2 => StructureLayer.Armor,
                    3 => StructureLayer.Hull,
                    _ => LayerOf(state),
                };
                var attack = damaged.Attack is { } hit
                    ? new StructureAttackHit(hit.AggressorId, hit.State, hit.Shield, hit.Armor, hit.Hull)
                    : null;
                var change = await _timers.ApplyAsync(connection, transaction, id,
                    new Damaged(layer, damaged.Depleted != 0, damaged.OverThreshold, attack), cancellationToken, damageAtMs);
                if (change is null || change.Refusal is not null)
                    return;
                // One shot can cross several vulnerable layers. Commit the whole hit before the next notice.
                if (damaged.Depleted != 0 && saved is not null)
                {
                    if (change.Next.State == StructureState.ArmorVulnerable && saved.Condition.ArmorDamage >= 1)
                        change = await _timers.ApplyAsync(connection, transaction, id,
                            new Damaged(StructureLayer.Armor, true, damaged.OverThreshold), cancellationToken, damageAtMs);
                    if (change?.Next.State == StructureState.HullVulnerable && saved.Condition.Damage >= 1)
                        await _timers.ApplyAsync(connection, transaction, id,
                            new Damaged(StructureLayer.Hull, true, damaged.OverThreshold), cancellationToken, damageAtMs);
                }
            }
            if (saved is not null && damaged.Depleted == 0)
                await _store.SaveDamageAsync(connection, transaction, id, JsonSerializer.Serialize(saved), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <summary>The record's state changed: the simulation shows it, or takes the structure out of space when it has gone.</summary>
    public void OnStateChanged(StructureStateChanged change)
    {
        if (change.Removal is not null)
        {
            _sim.RemoveStructure(change.StructureId);
            return;
        }
        _sim.SetStructureState(new SimSetStructureState(change.SolarSystemId, change.StructureId, StatusOf(change.State, change.Upkeep,
            change.Timer, change.UnanchorEndsMs, change.DeployStartedMs, change.DeployEndsMs)));
    }

    private async Task<bool> SynchronizeRepairDamageAsync(int system, long structureId, CancellationToken token)
    {
        if (!_sim.IsConnected)
            return true;
        try
        {
            // The scene-body reply follows any damage already emitted on this simulation link.
            await _sim.GetSceneBodyAsync(new SimGetSceneBody(SimClient.NextRequestId(), SimSceneKey.SolarSystem(system), structureId), token);
            return true;
        }
        catch (SimUnavailableException)
        {
            return !_sim.IsConnected;
        }
    }

    private void OnReceived(SimMessage message)
    {
        if (message is SimStructureDamaged damaged)
        {
            var write = _damage.Enqueue(damaged.StructureId, () => DamageAsync(damaged));
            _space.Background(() => write);
        }
    }

    private void SystemEntered(int solarSystemId) => _space.Background(() => RestoreAsync(solarSystemId));

    internal static SimStructureHealth HealthOf(Eve.Dogma.TypeDef type)
    {
        var attributes = type.Attributes;
        double Attribute(int id) => attributes.GetValueOrDefault(id, 0d);
        double[] Layer(int[] ids) => [.. ids.Select(id => Math.Max(0, attributes.GetValueOrDefault(id, 1d)))];
        return new SimStructureHealth(
            Attribute(ShieldCapacity),
            Attribute(ArmorHitPoints),
            Attribute(HullPoints),
            [.. Layer(ShieldResonances), .. Layer(ArmorResonances), .. Layer(HullResonances)],
            Attribute(ShieldRechargeRate),
            [Attribute(ShieldDamageLimit), Attribute(ArmorDamageLimit), Attribute(StructureDamageLimit)],
            [Attribute(ShieldRepairPause), Attribute(ArmorRepairPause), Attribute(HullRepairPause)]);
    }

    private async Task<SimPlaceStructure> PlacementAsync(NpgsqlConnection connection, StructureRecord record, Eve.Dogma.TypeDef type,
        CancellationToken cancellationToken)
    {
        var health = HealthOf(type);
        var snapshot = record.Snapshot;
        var moonMining = _items is not null && _moonExtractions is not null
            ? await StructureMoonMiningSlim.ReadAsync(connection, _items, _moonExtractions, _statics, snapshot.StructureId, cancellationToken)
            : new StructureMoonMiningSlimState(Array.Empty<SimStructureModule>(), 0);
        return new SimPlaceStructure(
            snapshot.StructureId,
            record.SolarSystemId,
            record.Name,
            record.TypeId,
            type.GroupId,
            [record.X, record.Y, record.Z],
            type.Attributes.GetValueOrDefault(Radius),
            record.OwnerCorporationId,
            (int)record.OwnerCorporationId,
            (int)record.AllianceId,
            health,
            StatusOf(snapshot.State, snapshot.Upkeep, snapshot.StateEndsMs > 0
                ? new StructureTimerInfo(snapshot.StateStartedMs, snapshot.StateEndsMs, snapshot.TimerPausedMs)
                : null, snapshot.UnanchorEndsMs, snapshot.DeployStartedMs, snapshot.DeployEndsMs),
            PlanetId: type.GroupId == 4736 && long.TryParse(record.Doc["planetID"]?.ToString(),
                System.Globalization.CultureInfo.InvariantCulture, out var planetId) ? planetId : 0,
            Modules: moonMining.Modules,
            ClosestMoonId: moonMining.ClosestMoonId,
            JumpBridgeDestination: record.TypeId == StructureStore.AnsiblexJumpBridgeTypeId
                ? StructureStore.JumpBridgeDestination(record.Doc)
                : 0,
            Checkpoint: record.Doc["damageCheckpoint"]?.Deserialize<SimStructureCheckpoint>(), Yaw: record.Yaw);
    }

    /// <summary>The structure's operating state and timers as shown on its slim item.</summary>
    private static SimStructureStatus StatusOf(int state, int upkeep, StructureTimerInfo? timer, long unanchorEndsMs,
        long deployStartedMs, long deployEndsMs) => new(
        state,
        upkeep,
        timer is { EndsMs: > 0 }
            ? (FileTime(timer.StartedMs), FileTime(timer.EndsMs), timer.PausedMs > 0 ? FileTime(timer.PausedMs) : null)
            : null,
        unanchorEndsMs > 0 ? FileTime(unanchorEndsMs) : null,
        state == StructureState.DeployVulnerable && deployEndsMs > 0 && timer is { EndsMs: > 0 }
            ? timer.PausedMs == 0 : null,
        state == StructureState.DeployVulnerable && deployEndsMs > 0
            ? (FileTime(deployStartedMs), FileTime(deployEndsMs))
            : null);

    private static long FileTime(long unixMs) => unixMs * 10_000 + UnixEpochFileTime;

    /// <summary>The layer a hit lands on while the structure is vulnerable in this state: shield, then armor, then hull.</summary>
    private static StructureLayer LayerOf(int state) => state switch
    {
        StructureState.ArmorReinforce or StructureState.ArmorVulnerable => StructureLayer.Armor,
        StructureState.HullReinforce or StructureState.HullVulnerable or StructureState.DeployVulnerable => StructureLayer.Hull,
        _ => StructureLayer.Shield,
    };
}
