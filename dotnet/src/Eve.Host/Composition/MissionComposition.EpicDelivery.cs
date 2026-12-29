using Eve.Agents;
using Eve.Events;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Ships;
using Eve.Services.Space;
using Eve.Services.Space.Waves;
using Eve.Ships;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private async Task<bool> RecoverLegacyDeliveryPocketAsync(AgentMissionRecord mission, long instanceId, CancellationToken token)
    {
        await using (var connection = await source.OpenConnectionAsync(token))
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            if (await foundations.Content.GetForUpdateAsync(connection, transaction, instanceId, token) is
                { State: "active", Kind: DungeonWaveDirector.Kind } instance)
            {
                if (instance.Owner != mission.CharacterId || instance.Data<DungeonInstanceData>() is not { } data ||
                    data.DungeonID != agentMissionStatic.Mission(mission.Content.MissionId)?.Kill?.DungeonId ||
                    (data.MissionKey is { } key ? key != mission.MissionKey : instance.CreatedMs < mission.AcceptedAt?.ToUnixTimeMilliseconds()))
                    return false;
                await foundations.Content.AbandonAsync(connection, transaction, instanceId, cancellationToken: token);
                await transaction.CommitAsync(token);
                foundations.Events.Wake();
            }
        }

        return await agentMissionStore.ReleaseDungeonAsync(mission, instanceId, token, reopenUndelivered: true);
    }

    private async Task<bool> BindEpicDeliveryDungeonAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId,
        AgentMissionRecord mission, MissionContainerDelivery delivery, CancellationToken token)
    {
        if (dungeonWavesDirector is not { } director ||
            await foundations.Content.GetInTransactionAsync(connection, transaction, instanceId, token) is not { } instance ||
            instance.Data<DungeonInstanceData>() is not { } data ||
            director.LayoutOf(data) is not { } layout)
            return false;

        // The warehouse is through the acceleration gate in An Economy Under Threat.
        var room = layout.Rooms.FirstOrDefault(candidate => data.DungeonID == 3692 ? candidate.RoomId == 21485 : candidate.Index == 0);
        if (room is null || room.Index != 0 && !layout.Gates.Any(gate => gate.DestinationRoomKey == room.Key))
            return false;

        await dogma.EnsureTypesAsync([delivery.ContainerTypeId], token);
        if (dogma.Type(delivery.ContainerTypeId) is not { GroupId: 952 } containerType)
            return false;
        var radius = dogma.AttributeId("radius") is { } radiusId && containerType.Attributes.GetValueOrDefault(radiusId) is > 0 and var published
            ? published : 550d;
        var containerId = await items.CreateAsync(connection, transaction,
            new NewItem(delivery.ContainerTypeId, mission.CharacterId, data.SolarSystemId, ItemFlags.InSpace, Singleton: true,
                CustomInfo: ISpaceContainers.EpicDeliveryMarker), token);
        await spaceItemStore.SaveAsync(connection, transaction, new SpaceItem(containerId, data.SolarSystemId,
            room.Anchor, [1d, 0d, 0d], radius, containerType.GroupId, instanceId, mission.CharacterId, 0, 0, 0,
            instance.ExpiresMs ?? long.MaxValue), token);
        return await agentMissionStore.BindDungeonAsync(connection, transaction, mission, instanceId, token, containerId);
    }

    private async Task<long?> DeliverEpicCargoAsync(ClientSession session, Item destination, long shipId, IReadOnlyList<long> requested,
        long? quantity, CancellationToken token)
    {
        if (session.CharacterId is not { } characterId ||
            (await agentMissionStore.ReadAsync(characterId, token)).SingleOrDefault(mission => mission.DeliveryContainerId == destination.Id)
                is not { State: AgentMissionState.Accepted, ContainerDelivered: false, DungeonInstanceId: { } instanceId } mission ||
            agentMissionStatic.ContainerDelivery(mission.Content.MissionId) is not { } delivery)
            return null;

        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await characters.LockAndGetAsync(connection, transaction, characterId, token) is not { } character || character.ShipId != shipId ||
            await items.LockAndGetAsync(connection, transaction, shipId, token) is not { Flag: ItemFlags.InSpace } ship ||
            ship.OwnerId != characterId || ship.LocationId != character.SolarSystemId ||
            await items.LockAndGetAsync(connection, transaction, destination.Id, token) is not
                { Flag: ItemFlags.InSpace, CustomInfo: ISpaceContainers.EpicDeliveryMarker } container ||
            container.OwnerId != characterId || container.TypeId != delivery.ContainerTypeId || container.LocationId != ship.LocationId ||
            await spaceItemStore.GetAsync(connection, transaction, container.Id, token) is not { } placement ||
            placement.SolarSystemId != ship.LocationId || placement.LauncherId != instanceId ||
            await foundations.Content.GetForUpdateAsync(connection, transaction, instanceId, token) is not
                { State: "active", Kind: DungeonWaveDirector.Kind } pocket ||
            pocket.Owner != characterId || pocket.Data<DungeonInstanceData>()?.MissionKey != mission.MissionKey ||
            pocket.ExpiresMs is { } expires && expires <= foundations.Scheduler.Now)
            return null;

        var result = await ConsumeEpicCargoInAsync(items, agentMissionStore, connection, transaction, mission, delivery, shipId,
            container.Id, requested, quantity, DateTimeOffset.FromUnixTimeMilliseconds(foundations.Scheduler.Now), token);
        if (result is not { } consumed) return null;
        var progressed = delivery.HasFetchObjective
            ? await foundations.Content.ProgressAsync(connection, transaction, instanceId, DungeonWaveDirector.MissionDeliveryObjective,
                cancellationToken: token)
            : await foundations.Content.CompleteAsync(connection, transaction, instanceId, cancellationToken: token);
        if (!progressed) return null;
        await transaction.CommitAsync(token);
        foundations.Scheduler.Wake();
        foundations.Events.Wake();
        foreach (var item in consumed.Items)
            NotifyMissionItem(item);
        agentMissionStore.Announce(consumed.Change);
        return consumed.Items[0].After.Id;
    }

    internal static async Task<(AgentMissionChange Change, IReadOnlyList<ItemChanged> Items)?> ConsumeEpicCargoInAsync(
        PgItemStore items, AgentMissionStore store, NpgsqlConnection connection, NpgsqlTransaction transaction,
        AgentMissionRecord mission, MissionContainerDelivery delivery, long shipId, long containerId,
        IReadOnlyList<long> requested, long? quantity, DateTimeOffset now, CancellationToken token)
    {
        if (quantity is <= 0 || delivery.Quantity <= 0) return null;
        var remaining = delivery.Quantity;
        var takes = new List<(Item Item, long Taken)>();
        foreach (var id in requested.Distinct().Order())
        {
            if (await items.LockAndGetAsync(connection, transaction, id, token) is not { Flag: ItemFlags.Cargo } stack ||
                stack.OwnerId != mission.CharacterId || stack.LocationId != shipId || stack.TypeId != delivery.CargoTypeId ||
                stack.Quantity <= 0)
                return null;
            var taken = Math.Min(remaining, Math.Min(stack.Quantity, quantity ?? stack.Quantity));
            if (taken > 0) takes.Add((stack, taken));
            remaining -= taken;
        }
        if (remaining != 0 || await store.RecordContainerDeliveryInAsync(connection, transaction, mission, containerId, now,
            !delivery.HasFetchObjective, token) is not { } change)
            return null;

        foreach (var (stack, taken) in takes)
        {
            if (taken == stack.Quantity) await items.DeleteAsync(connection, transaction, stack.Id, token);
            else await items.SetQuantityAsync(connection, transaction, stack.Id, stack.Quantity - taken, token);
        }
        return (change, takes.Select(take => MissionItemTaken(take.Item, take.Taken)).ToArray());
    }

    private async Task<PyList?> ReadEpicDeliveryTrackerAsync(long characterId, long agentId, ClientSession session, CancellationToken token)
    {
        if (await agentMissionStore.ReadAsync(characterId, agentId, token) is not { State: AgentMissionState.Accepted } mission ||
            agentMissionStatic.ContainerDelivery(mission.Content.MissionId) is not { } delivery ||
            mission.ContainerDelivered && delivery.HasFetchObjective)
            return null;

        if (mission.ContainerDelivered)
            return new PyList([new PyList([new PyStr("AllObjectivesComplete"), new PyInt(agentId)])]);

        var shipId = spaceSessions?.ShipIdOf(session) ?? session.GetInt("shipid") ?? 0;
        var hasCargo = shipId > 0 && (await items.InContainerAsync(shipId, token))
            .Where(item => item.OwnerId == characterId && item.Flag == ItemFlags.Cargo && item.TypeId == delivery.CargoTypeId)
            .Sum(item => item.Quantity) >= delivery.Quantity;
        var system = agentMissionAgentById.GetValueOrDefault(agentId)?.SolarSystemId ?? 0;
        long? container = null;
        long? gate = null;
        if (hasCargo && mission.DungeonInstanceId is { } instanceId && mission.DeliveryContainerId is { } containerId &&
            await spaceItemStore.GetAsync(containerId, token) is { } placement &&
            await foundations.Content.GetAsync(instanceId, token) is { State: "active" } pocket &&
            pocket.Data<DungeonInstanceData>() is { } data)
        {
            system = placement.SolarSystemId;
            if (spaceSessions is { } space && await space.PositionOfAsync(session, shipId, token) is { } position &&
                position.SolarSystemId == system)
            {
                double DistanceSquared(IReadOnlyList<double> point) =>
                    Math.Pow(position.X - point[0], 2) + Math.Pow(position.Y - point[1], 2) + Math.Pow(position.Z - point[2], 2);

                const double NearRoomSquared = 250_000d * 250_000d;
                if (DistanceSquared(placement.Position) <= NearRoomSquared)
                    container = containerId;
                else if (dungeonWavesDirector?.LayoutOf(data) is { } layout &&
                    layout.Gates.FirstOrDefault(candidate => DistanceSquared(candidate.Position) <= NearRoomSquared) is { } entry)
                    gate = SpaceContainers.AccelerationGateDeployableId(instanceId, entry.GateIndex);
            }
        }

        return MissionTrackerGameStoreProjection.ContainerDeliveryObjectives(agentId, delivery, hasCargo, system, container, gate);
    }

    private async Task<bool> SettleEpicDeliveryRecoveryAsync(EventContext context, long owner, long instanceId, CancellationToken token)
    {
        var mission = (await agentMissionStore.ReadAsync(owner, token)).SingleOrDefault(record =>
            record.State == AgentMissionState.Accepted && record.DungeonInstanceId == instanceId && record.ContainerDelivered);
        if (mission is null || agentMissionStatic.ContainerDelivery(mission.Content.MissionId) is not { HasFetchObjective: true } ||
            agentMissionStatic.Mission(mission.Content.MissionId)?.Kill is not { ObjectiveTypeId: > 0 and var typeId, ObjectiveQuantity: > 0 } fetch)
            return false;

        var connection = context.Connection;
        var transaction = context.Transaction;
        var character = await characters.LockAndGetAsync(connection, transaction, owner, token);
        var ship = character?.ShipId is { } shipId
            ? await items.LockAndGetAsync(connection, transaction, shipId, token)
            : null;
        var shipCargo = ship is { Flag: ItemFlags.InSpace } && ship.OwnerId == owner && ship.LocationId == character!.SolarSystemId;
        var location = shipCargo ? ship!.Id : MissionPlaceOf(mission.AgentId)?.BaseStationId
            ?? throw new InvalidOperationException("The mission recovery item has no ship or agent hangar.");
        var change = await agentMissionStore.MarkObjectiveCompletedInAsync(connection, transaction,
            owner, mission.AgentId, DateTimeOffset.FromUnixTimeMilliseconds(context.Event.OccurredMs),
            FormattableString.Invariant($"objective:{instanceId}"), token, mission.AcceptedAt, instanceId);
        if (change is null) return true;

        var grant = await MissionAgentGifts.CreateAsync(items, connection, transaction,
            new NewItem(checked((int)typeId), owner, location, shipCargo ? ItemFlags.Cargo : ItemFlags.Hangar, fetch.ObjectiveQuantity), token);
        context.AfterCommit(_ =>
        {
            NotifyMissionItem(grant);
            agentMissionStore.Announce(change);
            return Task.CompletedTask;
        });
        return true;
    }

    private async Task RemoveEpicDeliveryContainerAsync(EventContext context, long instanceId, long owner, int system, CancellationToken token)
    {
        foreach (var placement in await spaceItemStore.InSystemAsync(system, token))
        {
            if (placement.LauncherId != instanceId || placement.GroupId != 952 || placement.CharacterId != owner ||
                await items.LockAndGetAsync(context.Connection, context.Transaction, placement.ItemId, token) is not
                    { Flag: ItemFlags.InSpace, CustomInfo: ISpaceContainers.EpicDeliveryMarker } item ||
                item.OwnerId != owner || item.LocationId != system)
                continue;
            if (await ships.RemoveContainerAsync(context.Connection, context.Transaction, item.Id, withContents: false, token) is null)
                continue;
            await spaceItemStore.RemoveAsync(context.Connection, context.Transaction, item.Id, token);
            context.AfterCommit(_ =>
            {
                spaceContainers?.RemoveEpicDeliveryContainer(item.Id);
                return Task.CompletedTask;
            });
        }
    }
}
