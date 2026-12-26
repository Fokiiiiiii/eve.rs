using Eve.Inventory;
using Eve.Scheduler;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    public const string TractorJob = "space.deployed.tractor";

    public async Task TractorCycleAsync(JobContext job, CancellationToken ct)
    {
        var id = job.Payload<DisruptorAnchorDue>()!.DeployableId;
        var connection = job.Connection;
        var transaction = job.Transaction;
        if (_deployed is null || await _items.LockAndGetAsync(connection, transaction, id, ct) is not { } unit ||
            await _deployed.LockAndGetAsync(connection, transaction, id, ct) is not { Kind: TractorKind } record ||
            record.ExpiresAtMs <= job.NowMs || record.ActivateAtMs > job.NowMs ||
            unit.LocationId != record.SolarSystemId || unit.OwnerId != record.OwnerId)
            return;
        if (job.NowMs + 5000 < record.ExpiresAtMs)
            job.RunAgainAt(job.NowMs + 5000);

        await _statics.EnsureTypesAsync([unit.TypeId], ct);
        var type = _statics.Type(unit.TypeId)!;
        var velocity = _statics.AttributeId("maxTractorVelocity") is { } speed ? type.Attributes.GetValueOrDefault(speed) : 0;
        var capacity = _statics.AttributeId("capacity") is { } cap ? type.Attributes.GetValueOrDefault(cap) : 0;
        if (velocity <= 0) velocity = 1000;
        if (capacity <= 0 || record.RangeMeters <= 0)
            throw new InvalidOperationException("Missing Mobile Tractor Unit dogma attributes.");
        var held = await _items.InContainerAsync(connection, transaction, id, ct);
        var free = capacity - await _ships.VolumeOfAsync(held, ct);
        if (free <= 0) return;

        var system = record.SolarSystemId;
        double Gap(SpaceItem w) => MetersBetween(w.Position, record.Position) - w.Radius - record.Radius;
        await foreach (var candidate in _spaceItems.TractorWrecksAsync(connection, transaction, system, job.NowMs,
            record.Position, record.Radius, record.RangeMeters, ct))
        {
            if (!await MayTractorAsync(record.OwnerId, candidate, ct))
                continue;
            // Lock in the same order as manual loot. Re-read the pose after waiting for another unit.
            if (await _items.LockAndGetAsync(connection, transaction, candidate.ItemId, ct) is not { } wreck ||
                wreck.LocationId != system || wreck.RunSpaceProvenance is not null ||
                await _spaceItems.GetAsync(connection, transaction, wreck.Id, ct) is not { } current ||
                !current.Position.SequenceEqual(candidate.Position) ||
                !await MayTractorAsync(record.OwnerId, current, ct))
                continue;
            var loot = await _items.LockContainerAsync(connection, transaction, wreck.Id, ct);
            if (loot.Count == 0) continue;
            var position = current.Position.ToArray();
            var distance = MetersBetween(position, record.Position);
            var gap = Gap(current);
            if (gap > OpenRange)
            {
                var step = Math.Min(velocity * 5, gap - OpenRange);
                for (var axis = 0; axis < 3; axis++)
                    position[axis] += (record.Position[axis] - position[axis]) * step / distance;
                await _spaceItems.SaveAsync(connection, transaction, current with { Position = position }, ct);
                gap -= step;
            }
            var moved = new List<ItemChanged>();
            if (gap <= OpenRange)
            {
                await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
                foreach (var stack in loot)
                {
                    var volume = await _ships.VolumeOfAsync([stack], ct);
                    if (volume > free) continue;
                    if (stack.Singleton && stack.OwnerId != unit.OwnerId)
                        await _ships.TransferContainerContentsAsync(connection, transaction, stack.Id, unit.OwnerId, ct);
                    await _items.MoveToOwnerAsync(connection, transaction, stack.Id, unit.OwnerId, id, CargoFlag, ct);
                    moved.Add(new ItemChanged(stack with { OwnerId = unit.OwnerId, LocationId = id, Flag = CargoFlag },
                        wreck.Id, stack.Flag, stack.Quantity, stack.OwnerId));
                    free -= volume;
                }
                if (moved.Count == 0 && Gap(current) <= OpenRange) continue;
            }
            job.AfterCommit(async token =>
            {
                await _sim.QueueOneWayAsync(new SimTractorWreck(system, wreck.Id, position, moved.Count == loot.Count), token);
                foreach (var session in _space.SessionsInSystem(system).Where(session => session.CharacterId == unit.OwnerId))
                    SendContainerItemChanges(session, moved);
            });
            break;
        }
    }

    private async Task<bool> MayTractorAsync(long owner, SpaceItem wreck, CancellationToken ct) =>
        wreck.CharacterId == owner || IsAbandoned(wreck) || await HasSharedLootRightsAsync(owner, wreck, ct);
}
