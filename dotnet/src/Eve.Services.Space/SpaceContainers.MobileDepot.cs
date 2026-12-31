using Eve.Inventory;
using Eve.Scheduler;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    private const int MobileDepotGroup = 1246, TractorGroup = 1250, JumpUnitGroup = 1276, ScanInhibitorGroup = 1275;
    private const string TractorKind = "mobile_tractor_unit";
    private const string JumpUnitKind = "mobile_jump_unit", ScanInhibitorKind = "mobile_scan_inhibitor";

    private static bool AvailableStorage(DeployedRecord record, int system, long owner, long now) =>
        record.OwnerId == owner && record.SolarSystemId == system &&
        record.ActivateAtMs <= now && record.ExpiresAtMs > now;

    public async Task<bool> HasDepotFittingAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (_deployed is null || !_space.IsInSpace(session) || session.CharacterId is not { } owner ||
            _space.SolarSystemOf(session) is not { } system)
            return false;
        foreach (var record in await _deployed.InSystemAsync(system, cancellationToken))
        {
            if (record.Kind != MobileDepotKind || record.ReinforcedUntilMs > _nowUnixMs() || !AvailableStorage(record, system, owner, _nowUnixMs()))
                continue;
            var reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.Measure, [record.DeployableId], cancellationToken);
            if (reply.Accepted && reply.Distance is >= 0 and <= 3000)
                return true;
        }
        return false;
    }

    private async Task<Item?> LockFittingDepotAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        Item ship, long? requestedId, CancellationToken ct)
    {
        if (_deployed is null || _space.SessionOfShip(ship.Id) is not { } session ||
            session.CharacterId != ship.OwnerId || _space.SolarSystemOf(session) is not { } system || system != ship.LocationId
            || _space.IsCloaked(session))
            return null;
        foreach (var candidate in await _deployed.InSystemAsync(connection, transaction, system, ct))
        {
            if (candidate.Kind != MobileDepotKind || requestedId is { } id && id != candidate.DeployableId ||
                !AvailableStorage(candidate, system, ship.OwnerId, _nowUnixMs()))
                continue;
            if (await _items.LockAndGetAsync(connection, transaction, candidate.DeployableId, ct) is not { } item ||
                item.OwnerId != ship.OwnerId || item.LocationId != system || item.Flag != CharacterShips.InSpaceFlag ||
                await _deployed.LockAndGetAsync(connection, transaction, item.Id, ct) is not { Kind: MobileDepotKind } current ||
                current.ReinforcedUntilMs > _nowUnixMs() || !AvailableStorage(current, system, ship.OwnerId, _nowUnixMs()))
                continue;
            var reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.Measure, [item.Id], ct);
            if (reply.Accepted && reply.Distance is >= 0 and <= 3000)
                return item;
        }
        return null;
    }

    private async Task<long?> DepositIntoDepotAsync(ClientSession session, long owner, Item depot,
        IReadOnlyList<long> itemIds, long? quantity, CancellationToken cancellationToken)
    {
        switch (await _ships.MoveAllInSpaceAsync(owner, itemIds, depot.Id, CargoFlag, cancellationToken,
            quantity, authorizeDepotDeposit: async (item, connection, transaction, token) =>
            {
                if (_deployed is null ||
                    await _deployed.LockAndGetAsync(connection, transaction, item.Id, token) is not { Kind: MobileDepotKind } record)
                    return false;
                var now = _nowUnixMs();
                return record.ReinforcedUntilMs <= now && AvailableStorage(record, (int)item.LocationId, owner, now);
            }))
        {
            case ShipChanged { Stacks: { } stacks } changed:
                SendContainerItemChanges(session, stacks, depot.Id);
                return changed.ItemId;
            case ShipRefused refused:
                throw ShipErrors.Of(refused, _statics);
            default:
                return null;
        }
    }

    private async Task<long> DropUtilityAsync(ClientSession session, Item item, DeployedRecord record, CancellationToken ct)
    {
        var system = record.SolarSystemId;
        var landmarkRange = record.GroupId switch { TractorGroup => 0, JumpUnitGroup => 20_000, ScanInhibitorGroup => 75_000, _ => 50_000 };
        var spacing = record.GroupId switch { ScanInhibitorGroup => 100_000, TractorGroup => 0, _ => 6000 };
        if (landmarkRange > 0 && ReadObservatoryLandmarks is { } landmarks &&
            (await landmarks(system, ct)).Any(p => MetersBetween(p, record.Position) - record.Radius < landmarkRange))
            throw Refuse("The deployable is too close to a station or stargate.");
        var dropped = await _ships.DropDisruptorAsync(record.OwnerId, record.ShipId, item.Id, system, ct,
            sourceFlag: item.Flag, persist: async (connection, transaction, deployed) =>
            {
                // Serialize nearby launches even when two different pilots drop from stacks.
                await using var guard = new Npgsql.NpgsqlCommand("SELECT pg_advisory_xact_lock($1, $2)", connection, transaction);
                guard.Parameters.AddWithValue(record.GroupId);
                guard.Parameters.AddWithValue(system);
                await guard.ExecuteNonQueryAsync(ct);
                foreach (var other in await _deployed!.InSystemAsync(connection, transaction, system, ct))
                {
                    if ((other.Kind != record.Kind && other.Kind != ControlTowerKind) || other.ExpiresAtMs <= _nowUnixMs())
                        continue;
                    var separation = MetersBetween(record.Position, other.Position) - record.Radius - other.Radius;
                    if (record.Kind != TractorKind && separation < (other.Kind == record.Kind ? spacing : 40_000))
                        throw Refuse("The deployable is too close to another unit or control tower.");
                }
                record = record with { DeployableId = deployed.Id };
                await _deployed.SaveAsync(connection, transaction, record, ct);
                if (record.Kind is MobileDepotKind or TractorKind)
                    await _spaceItems.SaveAsync(connection, transaction, new SpaceItem(deployed.Id, system, record.Position,
                        [0, 0, 0], record.Radius, record.GroupId, record.ShipId, record.OwnerId, record.CorporationId,
                        record.AllianceId, session.GetInt("warfactionid") ?? 0, NeverExpires), ct);
                if (record.Kind == TractorKind)
                    await _scheduler!.ScheduleAsync(connection, transaction, new JobSpec(TractorJob, record.ActivateAtMs + 5000)
                    {
                        Key = $"tractor:{deployed.Id}",
                        Payload = new DisruptorAnchorDue(deployed.Id),
                        OnDuplicate = OnDuplicate.Replace,
                    }, ct);
                await _scheduler!.ScheduleAsync(connection, transaction, new JobSpec(AnchorJob, record.ActivateAtMs)
                {
                    Key = $"deployable:{deployed.Id}",
                    Payload = new DisruptorAnchorDue(deployed.Id),
                    OnDuplicate = OnDuplicate.Replace,
                }, ct);
            }) ?? throw Refuse("That item is no longer in your ship's hold.");
        foreach (var change in dropped.Changes)
            ShipNotifications.SendItemChange(session, change, RowOf);
        await PlaceUtilityAsync(record, _nowUnixMs(), CancellationToken.None);
        return record.DeployableId;
    }

    private async Task PlaceUtilityAsync(DeployedRecord record, long now, CancellationToken ct)
    {
        if (record.Kind == MobileDepotKind)
        {
            await _statics.EnsureTypesAsync([record.TypeId], ct);
            var type = _statics.Type(record.TypeId) ?? throw new InvalidOperationException("Missing Mobile Depot type.");
            var health = SpaceStructures.HealthOf(type) with
            {
                PerSecondLimit = [double.MaxValue, double.MaxValue, double.MaxValue],
                RepairPause = [double.MaxValue, double.MaxValue, double.MaxValue],
            };
            if (await _sim.QueueOneWayAsync(new SimPlaceStructure(record.DeployableId, record.SolarSystemId, record.Name,
                record.TypeId, record.GroupId, record.Position, record.Radius, record.OwnerId, record.CorporationId,
                record.AllianceId, health, DepotStatus(record, now),
                Condition: new SimCondition(1 - record.HullFraction, 1 - record.ArmorFraction, record.ShieldFraction, 1)), ct))
                await SetUtilityActivationAsync(record, now, ct);
            return;
        }
        if (await _sim.QueueOneWayAsync(new SimPlaceDisruptor(record.DeployableId, record.SolarSystemId, record.Name,
            record.TypeId, record.GroupId, record.Position, record.Radius, record.RangeMeters, record.ActivateAtMs <= now,
            record.OwnerId, record.CorporationId, record.AllianceId, record.ShipId), ct))
            await SetUtilityActivationAsync(record, now, ct);
    }

    private async Task SetUtilityActivationAsync(DeployedRecord record, long now, CancellationToken ct)
    {
        var active = record.ActivateAtMs <= now;
        if (record.Kind == MobileDepotKind)
        {
            var reinforced = record.ReinforcedUntilMs > now;
            await _sim.QueueOneWayAsync(new SimSetStructureState(record.SolarSystemId, record.DeployableId, DepotStatus(record, now)), ct);
            await _sim.QueueOneWayAsync(new SimSetSlimField(record.DeployableId, "component_reinforce",
                new SimSlimTuple([new SimSlimBool(reinforced), reinforced ? new SimSlimInt(Py.FileTimeFromUnixMs(record.ReinforcedUntilMs)) : new SimSlimNone()])), ct);
        }
        else
            await _sim.QueueOneWayAsync(new SimSetDisruptorActive(record.DeployableId, active), ct);
        await _sim.QueueOneWayAsync(new SimSetSlimField(record.DeployableId, "component_activate",
            new SimSlimTuple([new SimSlimBool(active), active ? new SimSlimNone() : new SimSlimInt(Py.FileTimeFromUnixMs(record.ActivateAtMs))])), ct);
    }

    private static SimStructureStatus DepotStatus(DeployedRecord record, long now) =>
        new(record.ReinforcedUntilMs == 0 ? 210 : record.ReinforcedUntilMs > now ? 211 : 212, 0, null, null, null);

    private readonly StructureDamagePersistence _damageWrites = new();

    private Task PersistDamageAsync(SimStructureDamaged damage)
    {
        var starbase = damage.Attack?.State is 220 or 222;
        Task WriteAsync() => starbase
            ? StarbaseDamageAsync(damage, CancellationToken.None)
            : DepotDamageAsync(damage, CancellationToken.None);
        var boundary = starbase ? damage.Attack!.Hull <= 0
            : damage is { Depleted: 1, Attack.State: 210 } or { Depleted: 3, Attack.State: 212 };
        return _damageWrites.Enqueue(damage.StructureId, () => boundary
            ? StructureDamagePersistence.RetryBoundaryAsync(damage.StructureId, WriteAsync, _log)
            : WriteAsync());
    }

    internal async Task DepotDamageAsync(SimStructureDamaged damage, CancellationToken ct)
    {
        if (_deployed is null || _source is null || _scheduler is null ||
            await _deployed.GetAsync(damage.StructureId, ct) is not { Kind: MobileDepotKind })
            return;
        await using var connection = await _source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var id = damage.StructureId;
        var now = _nowUnixMs();
        if (await _items.LockAndGetAsync(connection, transaction, id, ct) is not { } item ||
            await _deployed.LockAndGetAsync(connection, transaction, id, ct) is not { Kind: MobileDepotKind } record ||
            item.LocationId != record.SolarSystemId || record.ExpiresAtMs <= now)
            return;
        if (record.ReinforcedUntilMs > now)
            return;
        if (damage.Attack is { } hit)
            record = record with { ShieldFraction = hit.Shield, ArmorFraction = hit.Armor, HullFraction = hit.Hull };
        if (damage.Depleted == 1 && record.ReinforcedUntilMs == 0)
        {
            record = record with { ShieldFraction = 0.25, ReinforcedUntilMs = now + (long)TimeSpan.FromHours(48).TotalMilliseconds };
            await _deployed.SaveAsync(connection, transaction, record, ct);
            await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(AnchorJob, record.ReinforcedUntilMs)
            {
                Key = $"reinforcement:{id}",
                Payload = new DisruptorAnchorDue(id),
                OnDuplicate = OnDuplicate.Replace,
            }, ct);
            await transaction.CommitAsync(ct);
            await SetUtilityActivationAsync(record, now, ct);
        }
        else if (damage.Depleted == 3 && record.ReinforcedUntilMs > 0 && record.ReinforcedUntilMs <= now)
        {
            await _ships.RemoveContainerAsync(connection, transaction, id, withContents: true, ct);
            await _spaceItems.RemoveAsync(connection, transaction, id, ct);
            await _deployed.RemoveAsync(connection, transaction, id, ct);
            await transaction.CommitAsync(ct);
            await _sim.RemoveDeployedAsync(id, ct);
        }
        else if (damage.Attack is not null)
        {
            await _deployed.SaveAsync(connection, transaction, record, ct);
            await transaction.CommitAsync(ct);
        }
    }

    private async Task ExpireUtilityAsync(DeployedRecord record)
    {
        var id = record.DeployableId;
        await using var connection = await (_source ?? throw Unavailable()).OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var item = await _items.LockAndGetAsync(connection, transaction, id, CancellationToken.None);
        if (await _deployed!.LockAndGetAsync(connection, transaction, id) is not { } current ||
            current.Kind != record.Kind || current.ExpiresAtMs != record.ExpiresAtMs)
            return;
        if (item is not null && item.LocationId == current.SolarSystemId && item.Flag == CharacterShips.InSpaceFlag)
            await _ships.RemoveContainerAsync(connection, transaction, id, withContents: true);
        if (record.Kind is MobileDepotKind or TractorKind)
            await _spaceItems.RemoveAsync(connection, transaction, id);
        await _deployed.RemoveAsync(connection, transaction, id);
        await transaction.CommitAsync();
        await _sim.RemoveDeployedAsync(id);
    }
}
