using Eve.Dogma;
using Eve.Inventory;
using Eve.Scheduler;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    private const double ContainerConfigureRange = 5000;
    private const string ContainerAnchorJob = "space.container.anchor";
    private static readonly long AnchoredContainerLifetimeMs = (long)TimeSpan.FromDays(30).TotalMilliseconds;

    private sealed record ContainerAnchorDue(long ItemId, long CompletesAtMs);

    private static bool IsAnchorableContainer(TypeDef type) =>
        IsSecureContainer(type) && type.EffectIds.Contains(649) && type.EffectIds.Contains(650);

    private static ContainerAnchorState ContainerState(SpaceItem spaceItem, Item item) =>
        spaceItem.AnchorState != ContainerAnchorState.Legacy ? spaceItem.AnchorState :
        IsSecureContainerGroup(spaceItem.GroupId) && HasLegacyContainerAnchor(item.CustomInfo)
            ? ContainerAnchorState.Anchored : ContainerAnchorState.Free;

    private static bool MayHandleContainer(Item item, SpaceItem spaceItem, long characterId, long corporationId) =>
        item.OwnerId == characterId && spaceItem.CharacterId == characterId ||
        corporationId > 0 && item.OwnerId == corporationId && spaceItem.CorporationId == corporationId;

    public async Task<bool> ChangeContainerAnchorAsync(ClientSession session, long itemId, bool anchor, CancellationToken token)
    {
        if (_source is null || _scheduler is null || itemId <= 0 ||
            session.CharacterId is not { } character || session.GetInt("shipid") is not { } ship ||
            _space.SolarSystemOf(session) is not { } system || !_space.IsInPublicSystem(session, system) ||
            _space.IsWarping(session))
            return false;

        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await CharacterShips.LockAsync(connection, transaction, character, token);
        if (!_space.IsInPublicSystem(session, system) || session.GetInt("shipid") != ship ||
            !await _ships.IsActiveHullInSystemAsync(character, ship, system, token) ||
            await _ships.CharacterAsync(character, token) is not { } pilot ||
            await _items.LockAndGetAsync(connection, transaction, itemId, token) is not { Singleton: true, Quantity: 1 } item ||
            item.LocationId != system || item.Flag != CharacterShips.InSpaceFlag || item.RunSpaceProvenance is not null ||
            await _spaceItems.GetAsync(connection, transaction, itemId, token) is not { Kind: SpaceItemKind.ContainerOrWreck } spaceItem ||
            spaceItem.SolarSystemId != system || spaceItem.LauncherId <= 0 ||
            !MayHandleContainer(item, spaceItem, character, pilot.CorporationId))
            return false;

        await _statics.EnsureTypesAsync([item.TypeId], token);
        var state = ContainerState(spaceItem, item);
        if (_statics.Type(item.TypeId) is not { } type || type.GroupId != spaceItem.GroupId ||
            !IsAnchorableContainer(type) ||
            state != (anchor ? ContainerAnchorState.Free : ContainerAnchorState.Anchored) ||
            !ContainerRemainsInSpace(spaceItem, state, _nowUnixMs()))
            return false;

        IReadOnlyList<double> position;
        try
        {
            var measure = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.Measure, [itemId], token);
            if (!measure.Accepted || measure.Distance is not { } distance || !double.IsFinite(distance) || distance >= ContainerConfigureRange)
                return false;
            var pose = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.PositionOf, [itemId], token);
            if (!pose.Accepted || pose.Position.Count != 3 || pose.Position.Any(value => !double.IsFinite(value)))
                return false;
            position = pose.Position;
        }
        catch (SimUnavailableException)
        {
            return false;
        }
        if (!_space.IsInPublicSystem(session, system) || session.GetInt("shipid") != ship || _space.IsWarping(session))
            return false;

        var now = _nowUnixMs();
        if (!ContainerRemainsInSpace(spaceItem, state, now))
            return false;
        // menusvc.AnchorObject reads anchoringDelay for both container effects, using the dogma default when absent.
        var delay = type.Attributes.TryGetValue(AnchoringDelayAttribute, out var typeDelay)
            ? typeDelay
            : (_statics.Attribute(AnchoringDelayAttribute)
                ?? throw new InvalidOperationException("The container anchoring delay attribute is missing.")).DefaultValue;
        if (!double.IsFinite(delay) || delay < 0 || delay >= long.MaxValue - now)
            return false;
        var completesAt = now + (long)Math.Ceiling(delay);
        var pending = anchor ? ContainerAnchorState.Anchoring : ContainerAnchorState.Unanchoring;
        await _spaceItems.SetContainerAnchorStateAsync(connection, transaction, itemId, pending, completesAt,
            spaceItem.ExpiresAtMs, position, token);
        await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(ContainerAnchorJob, completesAt)
        {
            Key = itemId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Payload = new ContainerAnchorDue(itemId, completesAt),
            OnDuplicate = OnDuplicate.Replace,
        }, token);
        await transaction.CommitAsync(token);
        _scheduler.Wake();
        await PublishContainerAnchorAsync(itemId, system, CancellationToken.None);
        return true;
    }

    private async Task FinishContainerAnchorAsync(JobContext context, CancellationToken token)
    {
        var due = context.Payload<ContainerAnchorDue>()!;
        if (await _items.LockAndGetAsync(context.Connection, context.Transaction, due.ItemId, token) is not { } item ||
            item.Flag != CharacterShips.InSpaceFlag ||
            await _spaceItems.GetAsync(context.Connection, context.Transaction, due.ItemId, token) is not { } spaceItem ||
            item.LocationId != spaceItem.SolarSystemId || spaceItem.AnchorCompletesAtMs != due.CompletesAtMs ||
            spaceItem.AnchorState is not (ContainerAnchorState.Anchoring or ContainerAnchorState.Unanchoring))
            return;

        await FinishContainerTransitionAsync(context.Connection, context.Transaction, spaceItem, token);
        context.AfterCommit(ct => PublishContainerAnchorAsync(due.ItemId, spaceItem.SolarSystemId, ct));
    }

    private async Task<SpaceItem> FinishContainerTransitionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SpaceItem spaceItem, CancellationToken token)
    {
        var anchored = spaceItem.AnchorState == ContainerAnchorState.Anchoring;
        var completesAt = spaceItem.AnchorCompletesAtMs;
        var expiresAt = anchored ? completesAt + AnchoredContainerLifetimeMs :
            Eve.FactionWarfare.FwRules.NextDowntimeMs(completesAt);
        var state = anchored ? ContainerAnchorState.Anchored : ContainerAnchorState.Free;
        await _spaceItems.SetContainerAnchorStateAsync(connection, transaction, spaceItem.ItemId,
            state, 0, expiresAt, spaceItem.Position, token);
        return spaceItem with { AnchorState = state, AnchorCompletesAtMs = 0, ExpiresAtMs = expiresAt };
    }

    private async Task<bool> PublishContainerAnchorAsync(long itemId, int system, CancellationToken token)
    {
        if (_source is null)
            return false;

        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await _items.LockAndGetAsync(connection, transaction, itemId, token) is not { } item ||
            item.LocationId != system || item.Flag != CharacterShips.InSpaceFlag || item.RunSpaceProvenance is not null ||
            await _spaceItems.GetAsync(connection, transaction, itemId, token) is not { } spaceItem ||
            spaceItem.SolarSystemId != system)
            return false;

        var now = _nowUnixMs();
        if (spaceItem.AnchorCompletesAtMs > 0 && spaceItem.AnchorCompletesAtMs <= now)
            spaceItem = await FinishContainerTransitionAsync(connection, transaction, spaceItem, token);

        var state = ContainerState(spaceItem, item);
        if (!ContainerRemainsInSpace(spaceItem, state, now))
        {
            await transaction.CommitAsync(token);
            return false;
        }

        await _statics.EnsureTypesAsync([item.TypeId], token);
        var type = _statics.Type(item.TypeId);
        var empty = (await _items.InContainerAsync(connection, transaction, itemId, token)).Count == 0;
        var placed = await _sim.QueueOneWayAsync(new SimPlaceWreck(
            SimSceneKey.SolarSystem(system), itemId, spaceItem.GroupId,
            new SimWreckKind(item.TypeId, item.CustomName ?? type?.Name ?? "", type?.GraphicId ?? 0),
            spaceItem.Position, spaceItem.Direction, spaceItem.Radius, spaceItem.LauncherId,
            new SimCredit(spaceItem.CharacterId, spaceItem.CorporationId, spaceItem.AllianceId, spaceItem.WarFactionId),
            empty, spaceItem.LootFleetId, state switch
            {
                ContainerAnchorState.Anchoring => SimContainerAnchor.Anchoring,
                ContainerAnchorState.Anchored => SimContainerAnchor.Anchored,
                ContainerAnchorState.Unanchoring => SimContainerAnchor.Unanchoring,
                _ => SimContainerAnchor.Free,
            }), token);
        await transaction.CommitAsync(token);
        return placed;
    }

    private async Task ExpireSecureContainerAsync(SpaceItem due, long now, CancellationToken token)
    {
        if (_source is null)
            return;

        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var item = await _items.LockAndGetAsync(connection, transaction, due.ItemId, token);
        var current = await _spaceItems.GetAsync(connection, transaction, due.ItemId, token);
        if (current is null || current.ExpiresAtMs > now)
            return;

        if (item is not null && item.Flag == CharacterShips.InSpaceFlag && item.LocationId == current.SolarSystemId)
        {
            if (ContainerRemainsInSpace(current, ContainerState(current, item), now))
                return;
            await _ships.RemoveContainerAsync(connection, transaction, due.ItemId, withContents: true, token);
        }
        await _spaceItems.RemoveAsync(connection, transaction, due.ItemId, token);
        await transaction.CommitAsync(token);
        _placed.TryRemove(due.ItemId, out _);
        _abandonedLoot.TryRemove(due.ItemId, out _);
        await _sim.QueueOneWayAsync(new SimRemoveWreck(due.ItemId, 0), token);
    }

    private Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? ExtendAnchoredContainerLife(
        Item container, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? beforeCommit)
    {
        if (_statics.Type(container.TypeId) is not { } type || !IsAnchorableContainer(type))
            return beforeCommit;

        return async (connection, transaction, token) =>
        {
            if (beforeCommit is not null)
                await beforeCommit(connection, transaction, token);
            await _spaceItems.RefreshAnchoredContainerExpiryAsync(connection, transaction, container.Id,
                _nowUnixMs() + AnchoredContainerLifetimeMs, token);
        };
    }

    private static bool ContainerRemainsInSpace(SpaceItem spaceItem, ContainerAnchorState state, long now) =>
        state is ContainerAnchorState.Anchoring or ContainerAnchorState.Unanchoring ||
        spaceItem.AnchorState == ContainerAnchorState.Legacy && state == ContainerAnchorState.Anchored ||
        spaceItem.ExpiresAtMs > now;
}
