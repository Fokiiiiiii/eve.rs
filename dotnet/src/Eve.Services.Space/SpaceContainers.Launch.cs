using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    // inventorycommon/const.py: typeHangarContainer, used by OfferLaunchShipFromSpaceContainer.
    private const int LaunchHangarContainerTypeId = 41567;

    private readonly SemaphoreSlim[] _launchItemGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Launches a ship or a single container item from a visible wreck or container. Inventory and its durable space pose commit together;
    /// simulation placement follows the commit and can be retried from the persisted pose.
    /// </summary>
    public async Task LaunchShipOrContainerFromWreckOrContainerAsync(
        ClientSession session,
        long sourceId,
        long itemId,
        CancellationToken cancellationToken)
    {
        if (sourceId <= 0 || itemId <= 0 || sourceId == itemId ||
            session.CharacterId is not { } characterId ||
            session.GetInt("shipid") is not { } shipId || shipId <= 0 ||
            !_space.IsInSpace(session) ||
            _space.SolarSystemOf(session) is not { } systemId)
        {
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        }
        if (_space.IsWarping(session))
        {
            throw MachoErrors.ThrowUserError("ShipInWarp");
        }
        if (_space.IsInAbyssalRun(session))
        {
            throw new InvalidOperationException("Launch from a space container requires a non-Abyssal scene.");
        }
        if (_source is null)
        {
            throw Unavailable();
        }

        var gate = _launchItemGates[(int)((ulong)itemId % (uint)_launchItemGates.Length)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = await _items.GetAsync(itemId, cancellationToken);
            if (current is { LocationId: var currentLocation, Flag: CharacterShips.InSpaceFlag } &&
                currentLocation == systemId &&
                await _spaceItems.GetAsync(itemId, cancellationToken) is { LauncherId: var launchedBy, Kind: var kind } existing &&
                launchedBy == shipId && existing.SourceContainerId == sourceId &&
                kind is SpaceItemKind.LaunchedShip or SpaceItemKind.MaintenanceBayLaunchedShip or SpaceItemKind.ContainerOrWreck)
            {
                await _statics.EnsureTypesAsync([current.TypeId], cancellationToken);
                if (_statics.Type(current.TypeId) is not { } retryType ||
                    !await EnsureLaunchedItemPlacedAsync(current, existing, retryType, cancellationToken))
                {
                    throw Unavailable();
                }
                await NotifyLaunchedItemAsync(session, current, sourceId, cancellationToken);
                return;
            }

            var source = await OpenAsync(session, sourceId, cancellationToken)
                ?? throw MachoErrors.ThrowUserError("FakeItemNotFound");
            if (await _items.GetAsync(itemId, cancellationToken) is not { LocationId: var itemLocation } before ||
                itemLocation != sourceId)
            {
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            }

            await _statics.EnsureTypesAsync([before.TypeId, source.TypeId], cancellationToken);
            var type = _statics.Type(before.TypeId)
                ?? throw new InvalidOperationException($"SDE type {before.TypeId} for launchable item {itemId} is missing.");
            var sourceType = _statics.Type(source.TypeId)
                ?? throw new InvalidOperationException($"SDE type {source.TypeId} for source container {sourceId} is missing.");
            var isShip = string.Equals(_statics.CategoryName(type.CategoryId), "Ship", StringComparison.Ordinal);
            var isContainer = _statics.GroupName(type.GroupId).Contains("container", StringComparison.OrdinalIgnoreCase);
            // The client also offers Launch Ship for a packaged non-modular hull in a wreck or hangar container.
            var canAssemble = isShip && type.GroupId != Eve.Fitting.StrategicCruisers.GroupId &&
                (sourceType.GroupId == WreckGroup || source.TypeId == LaunchHangarContainerTypeId);
            var splitHull = canAssemble && !before.Singleton && before.Quantity > 1;
            if ((!splitHull && before.Quantity != 1) || !(isShip && (before.Singleton || canAssemble) || isContainer))
                throw new InvalidOperationException("The item is not eligible to launch from this container.");
            var theft = await SpaceLootTheftAsync(session, characterId, source, cancellationToken);

            CommandReply pose;
            try
            {
                pose = await _sim.CommandAsync(
                    (ulong)session.SessionId, SimCommands.PositionOf, [sourceId], cancellationToken);
            }
            catch (SimUnavailableException)
            {
                throw Unavailable();
            }
            if (_space.IsWarping(session))
            {
                throw MachoErrors.ThrowUserError("ShipInWarp");
            }
            if (!pose.Accepted || pose.Position.Count < 3 || pose.Direction.Count < 3 ||
                pose.Position.Take(3).Any(value => !double.IsFinite(value)) ||
                pose.Direction.Take(3).Any(value => !double.IsFinite(value)))
            {
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            }
            var directionLength = Math.Sqrt(pose.Direction.Take(3).Sum(value => value * value));
            if (!double.IsFinite(directionLength) || directionLength <= 0)
            {
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            }
            var direction = pose.Direction.Take(3).Select(value => value / directionLength).ToArray();
            var sourceRadius = Math.Max(0, sourceType.Attributes.GetValueOrDefault(162, 0));
            var offset = sourceRadius + 50;
            var position = new[]
            {
                pose.Position[0] + direction[0] * offset,
                pose.Position[1] + direction[1] * offset,
                pose.Position[2] + direction[2] * offset,
            };

            var owner = await _ships.CharacterAsync(before.OwnerId, cancellationToken);
            var rightsCharacter = owner?.Id ?? 0;
            var rightsCorporation = owner?.CorporationId ?? (before.OwnerId == characterId ? 0 : before.OwnerId);
            var secureContainer = IsSecureContainer(type);
            var assemble = isShip || secureContainer;
            var spaceItem = new SpaceItem(
                before.Id, systemId, position, direction, Math.Max(1, type.Attributes.GetValueOrDefault(162, 0)),
                type.GroupId, shipId, rightsCharacter, rightsCorporation, owner?.AllianceId ?? 0, owner?.FactionId ?? 0,
                secureContainer ? Eve.FactionWarfare.FwRules.NextDowntimeMs(_nowUnixMs()) : long.MaxValue,
                Kind: isShip ? SpaceItemKind.LaunchedShip : SpaceItemKind.ContainerOrWreck, SourceContainerId: sourceId,
                AnchorState: secureContainer ? ContainerAnchorState.Free : ContainerAnchorState.Legacy);

            if (_space.IsWarping(session))
            {
                throw MachoErrors.ThrowUserError("ShipInWarp");
            }
            Item? remainder = null;
            await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
            {
                var lockedSource = await _items.LockAndGetAsync(connection, transaction, sourceId, cancellationToken);
                if (lockedSource is null || lockedSource.LocationId != systemId ||
                    lockedSource.Flag != CharacterShips.InSpaceFlag || lockedSource.TypeId != source.TypeId)
                {
                    throw MachoErrors.ThrowUserError("FakeItemNotFound");
                }
                await _items.LockContainerAsync(connection, transaction, sourceId, cancellationToken);
                var locked = await _items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
                if (locked is null || locked.LocationId != sourceId || locked.OwnerId != before.OwnerId ||
                    locked.TypeId != before.TypeId || locked.Quantity != before.Quantity || locked.Flag != before.Flag ||
                    locked.Singleton != before.Singleton ||
                    await _items.IsInCustodyAsync(connection, transaction, locked, cancellationToken))
                {
                    throw MachoErrors.ThrowUserError("FakeItemNotFound");
                }
                // Keep the requested ID on the launched hull so replay cannot launch a second hull.
                if (splitHull)
                    remainder = await _items.MoveStackAsync(connection, transaction, locked, locked.Quantity - 1,
                        locked.OwnerId, sourceId, locked.Flag, cancellationToken);
                await _items.MoveAsync(connection, transaction, itemId, systemId, CharacterShips.InSpaceFlag, cancellationToken);
                if (assemble && !locked.Singleton)
                    await _items.MakeSingletonAsync(connection, transaction, itemId, cancellationToken);
                await _spaceItems.SaveAsync(connection, transaction, spaceItem, cancellationToken);
                if (theft is not null)
                    await theft(connection, transaction, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            if (remainder is not null)
                ShipNotifications.SendItemChange(session, new ItemChanged(remainder, 0, remainder.Flag, 0), RowOf);

            if (theft is not null && SyncCrimewatchAsync is { } sync)
                await sync(characterId, CancellationToken.None);

            var launched = before with
            {
                LocationId = systemId,
                Flag = CharacterShips.InSpaceFlag,
                Singleton = before.Singleton || assemble,
                Quantity = 1,
            };
            if (!await EnsureLaunchedItemPlacedAsync(launched, spaceItem, type, cancellationToken))
                throw Unavailable();

            await NotifyLaunchedItemAsync(session, launched, sourceId, cancellationToken, before.Flag, before.Quantity);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<long> LaunchCargoContainerAsync(ClientSession session, Item item, TypeDef type, CancellationToken ct)
    {
        if (_source is null || session.CharacterId is not { } character || session.GetInt("shipid") is not { } ship ||
            _space.SolarSystemOf(session) is not { } system || !_space.IsInPublicSystem(session, system))
            throw LaunchRefuse("A cargo container can only be launched from a ship in normal space.");
        if (_space.IsWarping(session))
            throw MachoErrors.ThrowUserError("ShipInWarp");
        if (await _ships.CharacterAsync(character, ct) is not { } pilot)
            throw Unavailable();

        var pose = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.PositionOf, [ship], ct);
        if (!pose.Accepted || pose.Position is not [var x, var y, var z, ..] ||
            pose.Direction is not [var dx, var dy, var dz, ..])
            throw Unavailable();
        var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (!double.IsFinite(length) || length <= 0)
            throw Unavailable();
        double[] direction = [dx / length, dy / length, dz / length];
        var distance = Math.Max(0, pose.Radius ?? 0) + 275;
        double[] position = [x + direction[0] * distance, y + direction[1] * distance, z + direction[2] * distance];
        if (position.Any(value => !double.IsFinite(value)))
            throw Unavailable();

        await using var connection = await _source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await CharacterShips.LockAsync(connection, transaction, character, ct);
        if (!_space.IsInPublicSystem(session, system) || session.GetInt("shipid") != ship || _space.IsWarping(session) ||
            !await _ships.IsActiveHullInSystemAsync(character, ship, system, ct) ||
            await _items.LockAndGetAsync(connection, transaction, item.Id, ct) is not { Quantity: > 0 } before ||
            before.OwnerId != character || before.LocationId != ship || before.TypeId != type.TypeId ||
            !(CharacterShips.IsJettisonable(before.Flag) || before.Flag == CharacterShips.FleetHangarFlag) ||
            await _items.IsInCustodyAsync(connection, transaction, before, ct))
            throw LaunchRefuse("That container is not available in your ship.");

        Item launched;
        if (before.Singleton)
        {
            await _items.MoveAsync(connection, transaction, before.Id, system, CharacterShips.InSpaceFlag, ct);
            launched = before with { LocationId = system, Flag = CharacterShips.InSpaceFlag };
        }
        else
        {
            var unit = await _items.MoveStackAsync(connection, transaction, before, 1, character, system, CharacterShips.InSpaceFlag, ct);
            await _items.MakeSingletonAsync(connection, transaction, unit.Id, ct);
            launched = unit with { Singleton = true };
        }
        var spaceItem = new SpaceItem(launched.Id, system, position, direction, Math.Max(1, type.Attributes.GetValueOrDefault(162, 0)),
            type.GroupId, ship, character, pilot.CorporationId, pilot.AllianceId ?? 0, pilot.FactionId ?? 0,
            Eve.FactionWarfare.FwRules.NextDowntimeMs(_nowUnixMs()),
            AnchorState: IsSecureContainer(type) ? ContainerAnchorState.Free : ContainerAnchorState.Legacy);
        await _spaceItems.SaveAsync(connection, transaction, spaceItem, ct);
        await transaction.CommitAsync(ct);

        if (launched.Id != before.Id)
            ShipNotifications.SendItemChange(session, new ItemChanged(before with { Quantity = before.Quantity - 1 },
                before.LocationId, before.Flag, before.Quantity), RowOf);
        ShipNotifications.SendItemChange(session, new ItemChanged(launched, launched.Id == before.Id ? before.LocationId : 0,
            before.Flag, launched.Id == before.Id ? before.Quantity : 0), RowOf);
        if (!await EnsureLaunchedItemPlacedAsync(launched, spaceItem, type, CancellationToken.None))
            throw LaunchRefuse("The container left your hold but could not be shown in space yet.");
        return launched.Id;
    }

    private async Task NotifyLaunchedItemAsync(
        ClientSession session,
        Item launched,
        long sourceId,
        CancellationToken cancellationToken,
        int previousFlag = 0,
        long? previousQuantity = null)
    {
        ShipNotifications.SendItemChange(
            session,
            new ItemChanged(launched, sourceId, previousFlag, previousQuantity ?? launched.Quantity),
            RowOf);
        if (await _items.GetAsync(sourceId, cancellationToken) is not { } source)
            return;

        var sourceEmpty = (await _items.InContainerAsync(sourceId, cancellationToken)).Count == 0;
        await TellChangeAsync((ulong)session.SessionId, sourceId, sourceEmpty);
        if (sourceEmpty && IsCan(source))
            await RemoveEmptyCanAsync(session, source, cancellationToken);
    }

    internal async Task<ItemChanged> ScoopToMaintenanceBayAsync(ClientSession session, long itemId, CancellationToken token)
    {
        var gate = _launchItemGates[(int)((ulong)itemId % (uint)_launchItemGates.Length)];
        await gate.WaitAsync(token);
        try
        {
            var changed = await _space.ScoopToSMAAsync(session, itemId, token);
            _placed.TryRemove(itemId, out _);
            return changed;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RestoreLaunchedShipAsync(long itemId, int system)
    {
        var gate = _launchItemGates[(int)((ulong)itemId % (uint)_launchItemGates.Length)];
        await gate.WaitAsync();
        try
        {
            if (_placed.ContainsKey(itemId) || await _spaceItems.GetAsync(itemId) is not
                    { Kind: SpaceItemKind.LaunchedShip or SpaceItemKind.MaintenanceBayLaunchedShip } placement ||
                placement.SolarSystemId != system)
                return;
            var now = _nowUnixMs();
            if (placement.ExpiresAtMs <= now)
            {
                await RemoveExpiredContainerAsync(placement, now, CancellationToken.None);
                return;
            }
            if (await _items.GetAsync(itemId) is not { } ship)
            {
                await ForgetAsync(itemId);
                return;
            }
            if (ship.LocationId != system || ship.Flag != CharacterShips.InSpaceFlag || ship.RunSpaceProvenance is not null)
                return;
            await _statics.EnsureTypesAsync([ship.TypeId]);
            if (_statics.Type(ship.TypeId) is not { CategoryId: 6 } type)
                return;

            var boardable = placement.SourceContainerId > 0 || placement.Kind == SpaceItemKind.MaintenanceBayLaunchedShip;
            if (boardable && await _ships.CharacterAsync(ship.OwnerId) is { ShipId: var activeId, SolarSystemId: var activeSystem }
                && activeId == itemId && activeSystem == system)
                return; // The character entry hook restores the active ship.

            await EnsureLaunchedItemPlacedAsync(ship, placement, type, CancellationToken.None, boardable);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> EnsureLaunchedItemPlacedAsync(
        Item item,
        SpaceItem spaceItem,
        TypeDef type,
        CancellationToken cancellationToken,
        bool boardable = true)
    {
        if (IsSecureContainer(type) && _source is not null)
            return await PublishContainerAnchorAsync(item.Id, spaceItem.SolarSystemId, cancellationToken);
        if (!_placed.TryAdd(item.Id, 0))
        {
            return true;
        }
        try
        {
            if (spaceItem.Kind is SpaceItemKind.LaunchedShip or SpaceItemKind.MaintenanceBayLaunchedShip)
            {
                if (!await _space.PlaceLaunchedShipAsync(item.Id, item.OwnerId, spaceItem.SolarSystemId, type,
                        spaceItem.Position, spaceItem.Direction, cancellationToken,
                        boardable: boardable))
                {
                    _placed.TryRemove(item.Id, out _);
                    return false;
                }
                return true;
            }

            var empty = (await _items.InContainerAsync(item.Id, cancellationToken)).Count == 0;
            if (await _sim.QueueOneWayAsync(new SimPlaceWreck(
                SimSceneKey.SolarSystem(spaceItem.SolarSystemId), item.Id, spaceItem.GroupId,
                new SimWreckKind(item.TypeId, item.CustomName ?? type.Name ?? "Cargo Container", type.GraphicId),
                spaceItem.Position, spaceItem.Direction, spaceItem.Radius, spaceItem.LauncherId,
                new SimCredit(spaceItem.CharacterId, spaceItem.CorporationId, spaceItem.AllianceId, spaceItem.WarFactionId), empty),
                cancellationToken))
                return true;
            _placed.TryRemove(item.Id, out _);
            return false;
        }
        catch (SimUnavailableException)
        {
            _placed.TryRemove(item.Id, out _);
            throw Unavailable();
        }
        catch
        {
            _placed.TryRemove(item.Id, out _);
            throw;
        }
    }

    private static MachoWrappedException LaunchRefuse(string message) =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(message)));
}
