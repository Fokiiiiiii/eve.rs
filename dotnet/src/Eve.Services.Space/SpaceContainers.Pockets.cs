using Eve.Dungeons;
using Eve.Ships;
using Eve.Services.Space.Waves;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>
/// and a simulation body with no client ball. A running dungeon with a room layout also has a pocket for each room after the entry, and an acceleration gate
/// placed when their dungeon is active, and taken out when it is not. An observatory is refused inside a pocket by its record.
/// </summary>
public sealed partial class SpaceContainers
{
    /// <summary>The deployed record kind of a dungeon's pocket (migration 0017).</summary>
    public const string DeadspacePocketKind = "dungeon_pocket";

    /// <summary>The deployed record kind of an acceleration gate of a dungeon room (migration 0018).</summary>
    public const string AccelerationGateKind = "dungeon_gate";

    /// <summary>The deployable id of a pocket is this base plus its dungeon instance's id (instance ids are small, item ids are not in this range).</summary>
    private const long PocketIdBase = 4_500_000_000_000_000_000L;

    /// <summary>The pockets of the rooms after the entry: this base plus the instance's slot (<see cref="IdSlotsPerInstance"/>).</summary>
    private const long RoomPocketIdBase = 4_490_000_000_000_000_000L;

    /// <summary>
    /// The gates' deployable ids: this base plus the instance's slot. The host sends a gate's id to the simulation as a double in its transit command, so it is
    /// below 2^53 (the simulation takes an id only that small).
    /// </summary>
    private const long AccelerationGateIdBase = 8_000_000_000_000_000L;

    /// <summary>The ids a dungeon instance has for its rooms and its gates (a site has fewer gates than this).</summary>
    public const int IdSlotsPerInstance = 256;

    private const string PocketName = "Deadspace Pocket";
    private const string AccelerationGateName = "Acceleration Gate";

    private const int AccelerationGateGroupId = 366;

    /// <summary>The deployable id of a pocket.</summary>
    public static long PocketDeployableId(long instanceId) => PocketIdBase + instanceId;

    /// <summary>The deployable id of the pocket of a dungeon's room after the entry (its index is 1 or more).</summary>
    public static long RoomPocketDeployableId(long instanceId, int roomIndex) => RoomPocketIdBase + instanceId * IdSlotsPerInstance + roomIndex;

    internal static long PocketInstanceId(long deployableId) => deployableId switch
    {
        > PocketIdBase => deployableId - PocketIdBase,
        > RoomPocketIdBase and < PocketIdBase => (deployableId - RoomPocketIdBase) / IdSlotsPerInstance,
        _ => 0,
    };

    /// <summary>The deployable id of an acceleration gate of a dungeon: the instance and the gate's place in its dungeon's gate list.</summary>
    public static long AccelerationGateDeployableId(long instanceId, int gateIndex) => AccelerationGateIdBase + instanceId * IdSlotsPerInstance + gateIndex;

    /// <summary>Places a dungeon pocket and its record. Direct calls always send the body; periodic reconciliation sends it once per simulator link.</summary>
    public Task PlaceDeadspacePocketAsync(int solarSystemId, long instanceId, double[] origin, CancellationToken cancellationToken = default) =>
        PlacePocketAsync(solarSystemId, PocketDeployableId(instanceId), origin, false, cancellationToken);

    /// <summary>Places an acceleration gate of a dungeon room. Direct calls always send the body.</summary>
    public Task PlaceAccelerationGateAsync(int solarSystemId, long deployableId, long typeId, double radius, double[] position, CancellationToken cancellationToken = default) =>
        PlaceGateAsync(solarSystemId, deployableId, typeId, radius, position, null, false, cancellationToken);

    private async Task PlaceGateAsync(int solarSystemId, long deployableId, long typeId, double radius, double[] position, long? dungeonObjectId,
        bool periodic, CancellationToken cancellationToken)
    {
        if (_deployed is null)
        {
            return;
        }
        var previous = await _deployed.GetAsync(deployableId, cancellationToken);
        // A dungeon gate has no launching ship. Its record uses that slot for the authored object ID.
        var objectId = dungeonObjectId ?? previous?.ShipId ?? 0;
        var record = new DeployedRecord(deployableId, AccelerationGateKind, solarSystemId, AccelerationGateName, checked((int)typeId),
            AccelerationGateGroupId, position, radius, 0, 0, 0, objectId, NeverExpires);
        if (previous is null || previous.ShipId != objectId)
        {
            await _deployed.SaveAsync(record, cancellationToken);
            _placed.TryRemove(deployableId, out _);
        }
        await GiveBodyAsync(deployableId, periodic, () => GiveAccelerationGateAsync(record, cancellationToken));
    }

    private async Task<bool> GiveAccelerationGateAsync(DeployedRecord gate, CancellationToken cancellationToken) =>
        await _sim.PlaceAccelerationGateAsync(new SimPlaceAccelerationGate(gate.DeployableId, gate.SolarSystemId, gate.Name, gate.TypeId,
            gate.GroupId, gate.Position, gate.Radius), cancellationToken)
        && (gate.ShipId == 0 || await _sim.TrySetSlimFieldAsync(gate.DeployableId, "dunObjectID", new SimSlimInt(gate.ShipId), cancellationToken));

    /// <summary>
    /// and gates when its layout is known, and each pocket or gate whose dungeon is not active any more is taken out of the scene and forgotten.
    /// </summary>
    public async Task ReconcileDeadspacePocketsAsync(IReadOnlyList<DungeonPocket> active, CancellationToken cancellationToken = default)
    {
        if (_deployed is null)
        {
            return;
        }
        var running = new HashSet<long>();
        var beaconSystems = new HashSet<int>();
        foreach (var pocket in active)
        {
            running.Add(PocketDeployableId(pocket.InstanceId));
            await PlacePocketAsync(pocket.SolarSystemId, PocketDeployableId(pocket.InstanceId), pocket.Origin, true, cancellationToken);
            if (pocket.Layout is { } layout)
            {
                await PlaceObjectsAsync(pocket, layout, running, cancellationToken);
                await PlaceLayoutAsync(pocket, layout, running, true, cancellationToken);
            }
            if (await PlaceSiteBeaconAsync(pocket, running, cancellationToken))
            {
                beaconSystems.Add(pocket.SolarSystemId);
            }
        }
        foreach (var (key, value) in _designBodies.Where(pair => !running.Contains(pair.Value.Body.DeployableId)).ToArray())
        {
            var id = value.Body.DeployableId;
            await _sim.RemoveDeployedAsync(id, cancellationToken);
            _placed.TryRemove(id, out _);
            _designBodies.TryRemove(key, out _);
        }
        foreach (var kind in new[] { DeadspacePocketKind, AccelerationGateKind, SiteBeaconKind })
        {
            foreach (var record in await _deployed.ByKindAsync(kind, cancellationToken))
            {
                if (!running.Contains(record.DeployableId))
                {
                    await _sim.RemoveDeployedAsync(record.DeployableId, cancellationToken);
                    _placed.TryRemove(record.DeployableId, out _);
                    await _deployed.RemoveAsync(record.DeployableId, cancellationToken);
                    if (_siteBeacons.TryRemove(record.DeployableId, out _) || kind == SiteBeaconKind)
                    {
                        beaconSystems.Add(record.SolarSystemId);
                    }
                }
            }
        }
        if (beaconSystems.Count > 0 && SiteBeaconsChangedAsync is { } changed)
        {
            await changed([.. beaconSystems], cancellationToken);
        }
    }

    // Object identities belong to the active simulation. The immutable layout is stored with the instance.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(long Instance, long Object),
        (SimDeployed Body, DesignObject Prop)> _designBodies = new();
    private long _nextDesignBody = 6_500_000_000_000_000L;

    private async Task PlaceObjectsAsync(DungeonPocket pocket, DungeonLayout layout, HashSet<long> running, CancellationToken token)
    {
        if (pocket.Objects is not { Count: > 0 } objects) return;
        await _statics.EnsureTypesAsync(objects.Select(o => o.TypeId).Distinct().ToArray(), token);
        var anchors = layout.Rooms.Where(room => room.RoomId.HasValue).ToDictionary(room => room.RoomId!.Value, room => room.Anchor);
        foreach (var prop in objects)
        {
            if (_statics.Type(prop.TypeId) is not { } type || !anchors.TryGetValue(prop.RoomId, out var anchor))
                throw new InvalidDataException($"Missing dungeon object type or room for {prop.Id}.");
            var (body, _) = _designBodies.GetOrAdd((pocket.InstanceId, prop.Id), _ =>
            {
                var offset = prop.Position;
                double[] point = [anchor[0] + offset.X!.Value, anchor[1] + offset.Y!.Value, anchor[2] + offset.Z!.Value];
                return (new SimDeployed(pocket.SolarSystemId, Interlocked.Increment(ref _nextDesignBody), type.Name,
                    type.TypeId, type.GroupId, point, type.Attributes.GetValueOrDefault(162, 1), 0, 0, 0, 0, AgentInSpaceLifetimeMs), prop);
            });
            running.Add(body.DeployableId);
            await GiveBodyAsync(body.DeployableId, true, () => GiveObjectAsync(body, prop, token));
        }
    }

    private async Task<bool> GiveObjectAsync(SimDeployed body, DesignObject prop, CancellationToken token) =>
        await _sim.QueueOneWayAsync(body, token)
        && await _sim.TrySetSlimFieldAsync(body.DeployableId, "dunObjectID", new SimSlimInt(prop.Id), token)
        && await _sim.TrySetSlimFieldAsync(body.DeployableId, "dunX", new SimSlimReal(prop.Position.X!.Value), token)
        && await _sim.TrySetSlimFieldAsync(body.DeployableId, "dunY", new SimSlimReal(prop.Position.Y!.Value), token)
        && await _sim.TrySetSlimFieldAsync(body.DeployableId, "dunZ", new SimSlimReal(prop.Position.Z!.Value), token);

    private async Task PlaceLayoutAsync(DungeonPocket pocket, DungeonLayout layout, HashSet<long> running, bool periodic, CancellationToken cancellationToken)
    {
        foreach (var room in layout.Rooms.Where(room => room.Index > 0))
        {
            var id = RoomPocketDeployableId(pocket.InstanceId, room.Index);
            running.Add(id);
            await PlacePocketAsync(pocket.SolarSystemId, id, room.Anchor, periodic, cancellationToken);
        }
        foreach (var gate in layout.Gates)
        {
            var id = AccelerationGateDeployableId(pocket.InstanceId, gate.GateIndex);
            running.Add(id);
            await PlaceGateAsync(pocket.SolarSystemId, id, gate.TypeId, gate.Radius, gate.Position, gate.DungeonObjectId, periodic, cancellationToken);
        }
    }

    private async Task PlacePocketAsync(int solarSystemId, long id, double[] origin, bool periodic, CancellationToken cancellationToken)
    {
        if (_deployed is null)
        {
            return;
        }
        if (await _deployed.GetAsync(id, cancellationToken) is null)
        {
            await _deployed.SaveAsync(new DeployedRecord(
                id, DeadspacePocketKind, solarSystemId, PocketName, 0, 0, origin, DeadspaceSiteRadiusMeters, 0, 0, 0, 0, NeverExpires), cancellationToken);
        }
        await GiveBodyAsync(id, periodic, () => _sim.PlaceDeadspacePocketAsync(
            new SimPlaceDeadspacePocket(id, solarSystemId, PocketName, origin, DeadspaceSiteRadiusMeters), cancellationToken));
    }

    private async Task GiveBodyAsync(long id, bool periodic, Func<Task<bool>> give)
    {
        if (!periodic)
        {
            await give();
            return;
        }
        if (!_sim.IsConnected || !_placed.TryAdd(id, 0))
        {
            return;
        }
        try
        {
            if (!await give())
                _placed.TryRemove(id, out _);
        }
        catch
        {
            _placed.TryRemove(id, out _);
            throw;
        }
    }
}
