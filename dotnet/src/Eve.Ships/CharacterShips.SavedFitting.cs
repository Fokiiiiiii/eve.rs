using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    /// <summary>Applies the module leg of a docked fitting against one ship snapshot and commits before returning.</summary>
    public async Task<bool> WithDockedFittingAsync(long characterId, long shipId, long stationId,
        Func<DockedFitting, Task> apply, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship
            || ship.OwnerId != characterId || ship.LocationId != stationId || ship.Flag != ItemFlags.Hangar
            || await LoadShipAsync(characterId, shipId, cancellationToken) is not { } snapshot
            || (snapshot.Character.StructureId ?? snapshot.Character.StationId) != stationId
            || snapshot.Character.ShipId is not { } activeShipId
            || activeShipId != shipId && (ship.Quantity != 1
                || await items.GetAsync(activeShipId, cancellationToken) is not { } activeShip
                || activeShip.OwnerId != characterId || activeShip.LocationId != stationId))
            return false;

        await apply(new DockedFitting(this, items, connection, transaction, snapshot, cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>The slot and online operations of one saved fitting, with each successful move reflected in its Dogma world.</summary>
    public sealed class DockedFitting
    {
        private readonly CharacterShips _ships;
        private readonly PgItemStore _items;
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;
        private readonly CancellationToken _ct;
        private readonly List<Item> _fitted;
        private readonly List<Item> _charges;
        private ShipSnapshot _snapshot;

        internal DockedFitting(CharacterShips ships, PgItemStore items, NpgsqlConnection connection, NpgsqlTransaction transaction,
            ShipSnapshot snapshot, CancellationToken ct)
        {
            _ships = ships;
            _items = items;
            _connection = connection;
            _transaction = transaction;
            _ct = ct;
            _fitted = [.. snapshot.Fitted];
            _charges = [.. snapshot.Charges];
            _snapshot = snapshot.WithFitting(snapshot.Ship, _fitted, _charges);
        }

        public IEnumerable<Item> SlottedItems => _fitted.Concat(_charges).OrderBy(item => item.Id);

        public async Task<ShipOutcome> MoveAsync(long itemId, long from, long to, int flag, long? quantity, long typeId,
            bool replaceOccupiedSlot)
        {
            if (await _items.LockAndGetAsync(_connection, _transaction, itemId, _ct) is not { } item || item.OwnerId != _snapshot.Character.Id
                || item.LocationId != from || item.TypeId != typeId
                || item.Id == _snapshot.Character.ShipId || item.Flag == ItemFlags.StructureDeed)
                return new NothingHappened();

            var ship = _snapshot.Ship;
            var world = _snapshot.World;
            var original = world.Item(item.Id);
            var occupants = replaceOccupiedSlot
                ? _fitted.Concat(_charges).Where(row => row.Flag == flag && row.Id != item.Id).Select(row => world.Item(row.Id)).ToArray()
                : [];
            var result = await _ships.MoveWithSnapshotAsync(_connection, _transaction, _snapshot, item,
                _snapshot.Character.Id, from, to, flag, quantity, ship.LocationId, ship.LocationId, _ct,
                reuseSnapshot: true, replacementTypeId: replaceOccupiedSlot ? item.TypeId : null);
            if (result is not ShipChanged changed)
            {
                // The next candidate must see the fitting as it was before this attempt.
                if (original is not null)
                    world.Add(original);
                else
                    world.Remove(item.Id);
                foreach (var occupant in occupants)
                    if (occupant is not null && world.Item(occupant.Id) is null)
                        world.Add(occupant);
                return result;
            }

            foreach (var move in changed.Items)
            {
                var moved = move.After;
                _fitted.RemoveAll(row => row.Id == moved.Id);
                _charges.RemoveAll(row => row.Id == moved.Id);
                if (moved.LocationId == ship.Id && Slots.IsSlotFlag(moved.Flag))
                    _fitted.Add(moved); // fitting charges directly to a slot is refused by FittingRules
            }
            if (!ship.Singleton && changed.Stacks?.FirstOrDefault(row => row.After.Id == ship.Id) is { } assembled)
                _snapshot = _snapshot.WithFitting(assembled.After, _fitted, _charges);
            return result;
        }

        public Task<ShipOutcome> OnlineAsync(long itemId) =>
            _ships.SetOnlineWithSnapshotAsync(_connection, _transaction, _snapshot, itemId, true, _ct);
    }
}
