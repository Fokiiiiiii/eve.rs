using System.Text.Json;
using Eve.Inventory;
using Eve.Scheduler;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    private async Task PlaceStarbaseHealthAsync(DeployedRecord unit, CancellationToken ct)
    {
        await _statics.EnsureTypesAsync([unit.TypeId], ct);
        var type = _statics.Type(unit.TypeId) ?? throw new InvalidOperationException("Missing starbase type.");
        var health = SpaceStructures.HealthOf(type) with
        {
            PerSecondLimit = [double.MaxValue, double.MaxValue, double.MaxValue],
            RepairPause = [double.MaxValue, double.MaxValue, double.MaxValue],
        };
        var state = unit.ReinforcedUntilMs > _nowUnixMs() ? 221 : 220;
        await _sim.QueueOneWayAsync(new SimPlaceStructure(unit.DeployableId, unit.SolarSystemId, unit.Name, unit.TypeId,
            unit.GroupId, unit.Position, unit.Radius, unit.OwnerId, unit.CorporationId, unit.AllianceId, health,
            new SimStructureStatus(state, 0, null, null, null),
            Condition: new SimCondition(1 - unit.HullFraction, 1 - unit.ArmorFraction, unit.ShieldFraction, 1)), ct);
    }

    private async Task TellReinforcementAsync(DeployedRecord tower, CancellationToken ct)
    {
        await QueueControlTowerSlimStateAsync(tower.DeployableId, 3, tower.ReinforcedUntilMs, ct);
        await PlaceStarbaseHealthAsync(tower, ct);
    }

    private async Task<IReadOnlyList<long>> MoveControlTowerBayAsync(ClientSession session, Item container, IReadOnlyList<long> itemIds, long shipId,
        bool toShip, int? flag, long? quantity, CancellationToken ct)
    {
        if (_deployed is null || _source is null || session.CharacterId is not { } pilot ||
            (toShip ? flag is not (null or CargoFlag) : flag is not (null or ContainerFlag or 122)) ||
            await _deployed.GetAsync(container.Id, ct) is not { Kind: ControlTowerKind } preview)
            throw Refuse("That control tower bay is unavailable.");
        var bay = flag ?? ContainerFlag;
        var sight = await PreflightControlTowerAccessAsync(session, preview, false, ct);
        await using var connection = await _source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await CharacterShips.LockAsync(connection, transaction, pilot, ct);
        if (await _deployed.LockAndGetAsync(connection, transaction, container.Id, ct) is not { Kind: ControlTowerKind } tower ||
            tower.ReinforcedUntilMs > _nowUnixMs() ||
            !await _ships.IsActiveHullInSystemAsync(pilot, shipId, tower.SolarSystemId, ct))
            throw Refuse("That control tower bay is unavailable.");
        await RequireTowerAccessUnderLockAsync(session, tower, sight, true, null, connection, transaction, ct);
        await _statics.EnsureTypesAsync([tower.TypeId], ct);
        var resources = await ReadTowerResourcesAsync(connection, transaction, tower.SolarSystemId, _statics.Type(tower.TypeId)!, ct);
        var stacks = new List<(Item Stack, long Count)>(itemIds.Count);
        foreach (var id in itemIds.Distinct())
        {
            if (await _items.LockAndGetAsync(connection, transaction, id, ct) is not { } stack ||
                stack.LocationId != (toShip ? container.Id : shipId) ||
                (toShip ? stack.Flag is not (ContainerFlag or 122) : stack.Flag != CargoFlag) ||
                stack.OwnerId != (toShip ? tower.OwnerId : pilot))
                throw Refuse("That stack is not available in the source bay.");
            var towerFlag = toShip ? stack.Flag : bay;
            if (towerFlag == 122 && (tower.ShieldFraction < 0.5 || stack.TypeId != 16275))
                throw Refuse("Only strontium clathrates may use the strontium bay, and the tower must have at least half its shields.");
            if (!toShip && towerFlag == ContainerFlag && stack.TypeId == 16275)
                throw Refuse("Use the strontium bay to transfer strontium clathrates.");
            if (!toShip && towerFlag == ContainerFlag && stack.TypeId != resources?.FuelTypeId && stack.TypeId != resources?.CharterTypeId)
                throw Refuse("That control tower does not use this item as fuel.");
            var count = quantity ?? stack.Quantity;
            if (count <= 0 || count > stack.Quantity)
                throw Refuse("Invalid transfer quantity.");
            stacks.Add((stack, count));
        }
        var room = toShip ? await _ships.RoomAsync(pilot, shipId, CargoFlag, ct, settleTraining: false)
            : new CharacterShips.Room(_statics.Type(tower.TypeId)!.Attributes.GetValueOrDefault(bay == 122 ? 1233 : 38),
                await _ships.VolumeOfAsync((await _items.LockContainerAsync(connection, transaction, container.Id, ct))
                    .Where(row => row.Flag == bay), ct));
        if (room is not { } available ||
            await _ships.VolumeOfAsync(stacks.Select(entry => entry.Stack with { Quantity = entry.Count }), ct) > available.Free)
            throw Refuse("The destination bay does not have enough room.");

        var movedIds = new List<long>(stacks.Count);
        var changes = new List<ItemChanged>();
        foreach (var (stack, count) in stacks)
        {
            var owner = toShip ? pilot : tower.OwnerId;
            var location = toShip ? shipId : container.Id;
            var destinationFlag = toShip ? CargoFlag : bay;
            Item moved;
            if (stack.Singleton)
            {
                await _items.MoveToOwnerAsync(connection, transaction, stack.Id, owner, location, destinationFlag, ct);
                moved = stack with { OwnerId = owner, LocationId = location, Flag = destinationFlag };
            }
            else
                moved = await _items.MoveStackAsync(connection, transaction, stack, count, owner, location, destinationFlag, ct);
            movedIds.Add(moved.Id);
            if (moved.Id != stack.Id)
            {
                changes.Add(new ItemChanged(stack with { Quantity = stack.Quantity - count },
                    stack.LocationId, stack.Flag, stack.Quantity));
                changes.Add(new ItemChanged(moved, 0, moved.Flag, 0));
            }
            else
                changes.Add(new ItemChanged(moved, stack.LocationId, stack.Flag, stack.Quantity, stack.OwnerId));
        }
        await transaction.CommitAsync(ct);
        SendContainerItemChanges(session, changes);
        return movedIds;
    }

    private async Task<long> SpendStrontiumAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        DeployedRecord tower, long now, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT (resource->>'quantity')::bigint FROM sde."controlTowerResources",
                jsonb_array_elements((doc->'resources')::jsonb) resource
            WHERE key = $1 AND resource->>'purpose' = '4' AND resource->>'resourceTypeID' = '16275'
            """, connection, transaction);
        command.Parameters.AddWithValue(tower.TypeId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (await command.ExecuteScalarAsync(ct) is not long rate || rate <= 0)
            return 0;
        var fuel = (await _items.LockContainerAsync(connection, transaction, tower.DeployableId, ct))
            .Where(item => item.TypeId == 16275 && item.Flag == 122 && item.Quantity > 0).ToArray();
        var units = fuel.Sum(item => item.Quantity);
        if (units == 0) return 0;
        await _statics.EnsureTypesAsync([tower.TypeId], ct);
        var period = ControlTowerFuelRules.PeriodMs(_statics.Type(tower.TypeId)!);
        var changes = new List<ItemChanged>();
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        foreach (var stack in fuel)
        {
            await _items.DeleteAsync(connection, transaction, stack.Id, ct);
            changes.Add(new ItemChanged(stack with { Quantity = 0 }, stack.LocationId, stack.Flag, stack.Quantity));
        }
        await PublishControlTowerFuelInventoryChangedAsync(connection, transaction, tower, now, changes, ct);
        return checked(now + units * period / rate);
    }

    internal async Task StarbaseDamageAsync(SimStructureDamaged damage, CancellationToken ct)
    {
        if (_source is null || _deployed is null || _scheduler is null || damage.Attack is not { } hit)
            return;
        var id = damage.StructureId;
        var now = _nowUnixMs();
        var preview = await _deployed.GetAsync(id, ct);
        if (preview is null) return;
        if (preview.Kind == Beacons.AnalysisBeaconDirector.Kind && AnalysisBeaconDamagedAsync is { } damageBeacon)
        {
            await StructureDamagePersistence.RetryBoundaryAsync(id, () => damageBeacon(damage, ct), _log);
            return;
        }
        await using var connection = await _source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Match the parent-first lock order used by production and module onlining.
        var towerId = preview.Kind == ControlTowerKind ? id : preview.ControlTowerId;
        if (towerId > 0 && towerId != id)
            await _deployed.LockAndGetAsync(connection, transaction, towerId, ct);
        if (await _deployed.LockAndGetAsync(connection, transaction, id, ct) is not { Kind: ControlTowerKind or StarbaseModuleKind } unit ||
            unit.ControlTowerId != preview.ControlTowerId || unit.ReinforcedUntilMs > now || await _items.LockAndGetAsync(connection, transaction, id, ct) is not { } item ||
            item.LocationId != unit.SolarSystemId || item.OwnerId != unit.OwnerId || item.Flag != CharacterShips.InSpaceFlag)
            return;
        var tower = unit.Kind == ControlTowerKind;
        var next = unit with { ShieldFraction = hit.Shield, ArmorFraction = hit.Armor, HullFraction = hit.Hull };
        if (tower && hit.Shield >= 0.5)
            next = next with { ReinforcedUntilMs = 0 };
        if (tower && hit.State == 220 && unit.ShieldFraction > 0.25 && hit.Shield <= 0.25 &&
            unit.ReinforcedUntilMs == 0 && await _deployed.TowerStateAsync(connection, transaction, id, ct) == TowerOnline)
        {
            var until = await SpendStrontiumAsync(connection, transaction, unit, now, ct);
            if (until > now)
            {
                next = unit with { ShieldFraction = 0.25, ReinforcedUntilMs = until };
                if (await _scheduler.FindAsync(connection, transaction, ControlTowerFuelJob, $"tower:{id}", ct, preferPending: true) is { } fuel)
                    await _scheduler.ScheduleAsync(connection, transaction,
                        new JobSpec(ControlTowerFuelJob, Math.Max(fuel.RunAtMs, now) + (until - now))
                        {
                            Key = $"tower:{id}", Payload = new ControlTowerFuelDue(id), OnDuplicate = OnDuplicate.Replace,
                        }, ct);
                await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(AnchorJob, until)
                {
                    Key = $"reinforcement:{id}", Payload = new DisruptorAnchorDue(id), OnDuplicate = OnDuplicate.Replace,
                }, ct);
            }
        }
        var responseChanged = false;
        if (hit.AggressorId > 0 && towerId > 0 && (id != towerId || next.HullFraction > 0) &&
            await _deployed.TowerConfigurationAsync(connection, transaction, towerId, ct) is { } raw &&
            JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) is { Sentry.StatusDrop: true } policy)
        {
            var deadlines = policy.RetaliateUntilMs;
            if (deadlines.GetValueOrDefault(hit.AggressorId) <= now + 14 * 60_000)
            {
                foreach (var old in deadlines.Where(entry => entry.Value <= now).ToArray())
                    deadlines.Remove(old.Key);
                deadlines[hit.AggressorId] = now + 15 * 60_000;
                responseChanged = await _deployed.SetTowerConfigurationAsync(connection, transaction, towerId,
                    JsonSerializer.Serialize(policy, PosMgrJson), ct);
            }
        }
        var notify = hit.AggressorId > 0 && (unit.ShieldFraction == 1 || next.ReinforcedUntilMs > now ||
            unit.ArmorFraction > 0 && next.ArmorFraction == 0 || next.HullFraction == 0);
        if (notify)
        {
            var report = new StructureAttackHit(hit.AggressorId, hit.State, next.ShieldFraction, next.ArmorFraction, next.HullFraction);
            await _events.PublishInTransactionAsync(connection, transaction, StructureTimers.UnderAttackTopic,
                new StructureUnderAttack(id, unit.SolarSystemId, unit.TypeId, unit.CorporationId, hit.State, now, report),
                $"structure:{id}", ct);
        }
        if (next.HullFraction <= 0)
        {
            await DestroyStarbaseAsync(connection, transaction, unit, item, hit.AggressorId, ct);
            return;
        }

        var incapacitated = !tower && next.HullFraction < 1;
        if (incapacitated && unit.HullFraction == 1)
        {
            await _deployed.SetTowerStateAsync(connection, transaction, id, TowerOffline, ct);
            await _deployed.ClearBatteryControlAsync(connection, transaction, id, ct);
            await _scheduler.CancelAsync(connection, transaction, StarbaseModuleOnlineJob, $"module:{id}", ct);
        }
        await _deployed.SaveAsync(connection, transaction, next, ct);
        await transaction.CommitAsync(ct);
        if (notify || next.ReinforcedUntilMs > now) _events.Wake();
        if (next.ReinforcedUntilMs > now)
        {
            _scheduler.Wake();
            await TellReinforcementAsync(next, ct);
        }
        if (tower && (unit.ShieldFraction > 0) != (next.ShieldFraction > 0))
            await ReconcileForceFieldAsync(id, ct);
        if (!tower && (unit.HullFraction < 1) != incapacitated)
        {
            await RestoreControlTowerSlimStateAsync(next, ct);
            await ClearBatteryHolderAsync(id, ct);
        }
        if (responseChanged || (incapacitated && unit.HullFraction == 1))
            await ReconcileSentryAsync(towerId, ct);
    }

    private const int MobileStructureWreckType = 33538; // SDE group 186 is unpublished.

    private async Task DestroyStarbaseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        DeployedRecord unit, Item item, long aggressor, CancellationToken ct)
    {
        var id = unit.DeployableId;
        await _statics.EnsureTypesAsync([MobileStructureWreckType], ct);
        var wreckType = _statics.Type(MobileStructureWreckType) is { GroupId: WreckGroup } type ? type : null;
        var loss = await _ships.DestroySpaceItemAsync(connection, transaction, item, wreckType?.TypeId, $"pos:{id}", ct);
        var wreck = loss.Wreck;
        var now = _nowUnixMs();
        var radius = wreckType?.Attributes.GetValueOrDefault(RadiusAttribute, unit.Radius) ?? unit.Radius;
        if (wreck is not null)
        {
            var record = new SpaceItem(wreck.Id, unit.SolarSystemId, unit.Position, [1, 0, 0], radius,
                WreckGroup, id, 0, unit.CorporationId, unit.AllianceId, 0, now + (long)CanLifetime.TotalMilliseconds);
            await _spaceItems.SaveAsync(connection, transaction, record, ct);
        }
        var attacker = _space.SessionsInSystem(unit.SolarSystemId).FirstOrDefault(session => session.CharacterId == aggressor);
        var killer = attacker is null ? 0 : _space.ShipIdOf(attacker) ?? 0;
        var attackers = _space.TakeKillmailAttackers(id, killer, out var total, out _, consume: false);
        await _events.PublishInTransactionAsync(connection, transaction, ShipKillmailEvent.Topic,
            new ShipKillmailEvent(null, unit.CorporationId, unit.AllianceId, 0, id, unit.TypeId, unit.SolarSystemId,
                now, total, killer, attackers, loss.KillmailItems), $"ship:{id}", ct);
        if (unit.Kind == ControlTowerKind)
        {
            var removed = await RemoveTowerRecordAsync(connection, transaction, null, unit, ct);
            await _events.PublishInTransactionAsync(connection, transaction, ControlTowerEligibilityChangedTopic,
                new ControlTowerEligibilityChanged(unit.CorporationId), $"tower:{id}", ct);
            await transaction.CommitAsync(ct);
            _space.ForgetKillmailDamage(id);
            _events.Wake();
            await TellSimulationOfRemovalAsync(id, removed.Released, removed.RemovedField);
        }
        else
        {
            await _deployed!.RemoveAsync(connection, transaction, id, ct);
            await transaction.CommitAsync(ct);
            _space.ForgetKillmailDamage(id);
            _events.Wake();
            _sim.RemoveDeployed(id);
            await ReconcileSentryAsync(unit.ControlTowerId, ct);
        }
        if (wreck is not null && wreckType is not null)
            await PlacePersistedWreckAsync(new SimPlaceWreck(SimSceneKey.SolarSystem(unit.SolarSystemId), wreck.Id, WreckGroup,
                new SimWreckKind(wreckType.TypeId, wreckType.Name, wreckType.GraphicId), unit.Position, [1, 0, 0], radius, id,
                new SimCredit(0, unit.CorporationId, unit.AllianceId, 0), !loss.Changes.Any(change => !change.Destroyed)), ct);
    }
}
