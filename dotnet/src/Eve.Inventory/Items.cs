using Eve.Data;
using Eve.Events;
using Eve.Inventory.Mutation;
using Npgsql;

namespace Eve.Inventory;

/// <summary>The client's inventory flags that S2 needs.</summary>
public static class ItemFlags
{
    /// <summary>An item in space rather than in a station inventory.</summary>
    public const int InSpace = 0;

    /// <summary>The hangar of a station.</summary>
    public const int Hangar = 4;

    /// <summary>The cargo hold of a ship (what a character carries loose in its ship).</summary>
    public const int Cargo = 5;

    /// <summary>The construction-material bay on a planetary orbital (eve-logic inventorycommon/const.py).</summary>
    public const int SpecializedMaterialBay = 151;

    public const int AssetSafety = 36;
    public const int CorpDeliveries = 62;
    public const int Locked = 63;
    /// <summary>Personal deliveries at a structure (the client's flagDeliveries).</summary>
    public const int StructureDeliveries = 173;

    /// <summary>Corporation project deliveries (the client's flagCorpGoalDeliveries).</summary>
    public const int Deliveries = 184;
    public const int CapsuleerDeliveries = 187;

    /// <summary>The seven corporation hangar divisions (the client flagCorpSAG1 = 115 to flagCorpSAG7 = 121, eve-logic inventorycommon/const.py).</summary>
    public const int CorpSAG1 = 115;
    public const int CorpSAG2 = 116;
    public const int CorpSAG3 = 117;
    public const int CorpSAG4 = 118;
    public const int CorpSAG5 = 119;
    public const int CorpSAG6 = 120;
    public const int CorpSAG7 = 121;
    public const int DroneBay = 87;
    public const int HiddenModifiers = 156;
    public const int RaffleEscrow = 178;
    public const int StructureFuel = 172;
    public const int StructureDeed = 180;
    public static bool IsCorporationHangar(int flag) => flag is CorpDeliveries or Deliveries or (>= CorpSAG1 and <= CorpSAG7);

    /// <summary>The first of the eight low slots of a ship (11 to 18).</summary>
    public const int LowSlot0 = 11;

    /// <summary>The first of the eight medium slots of a ship (19 to 26).</summary>
    public const int MedSlot0 = 19;

    /// <summary>The first of the eight high slots of a ship (27 to 34).</summary>
    public const int HiSlot0 = 27;
}

public sealed class ItemLockedException(int typeId) : InvalidOperationException("ITEM_LOCKED")
{
    public int TypeId { get; } = typeId;
}

public sealed record Item(long Id, int TypeId, long OwnerId, long LocationId, int Flag, long Quantity,
    bool Singleton, string? CustomName, bool BlueprintCopy = false, bool BlueprintLocked = false,
    int? BlueprintRuns = null, int MaterialEfficiency = 0, int TimeEfficiency = 0, string? CustomInfo = null)
{
    public long QuantityForClient() => BlueprintCopy ? -2 :
        Singleton && (TypeId != ItemVolumes.PlasticWrapTypeId || Quantity > 0) ? -1 : Quantity;

    public RunSpaceItemProvenance? RunSpaceProvenance { get; init; }
}

/// <summary>Authorizes a locked division item at its current office and returns the office ID shown by the client.</summary>
public delegate Task<long?> CorporationOfficeTake(NpgsqlConnection connection, NpgsqlTransaction transaction, long actorId,
    long dockedLocation, long requestedLocation, Item item, CancellationToken token);

public sealed record ItemMergeResult(Item SourceBefore, Item DestinationBefore, Item DestinationAfter, Item? SourceAfter);

public sealed record NewItem(int TypeId, long OwnerId, long LocationId, int Flag, long Quantity = 1,
    bool Singleton = false, string? CustomName = null, bool BlueprintCopy = false, bool BlueprintLocked = false,
    int? BlueprintRuns = null, int MaterialEfficiency = 0, int TimeEfficiency = 0, string? CustomInfo = null)
{
    public RunSpaceItemProvenance? RunSpaceProvenance { get; init; }
}

/// <summary>Identifies the exact Abyssal run and recipient for a space item.</summary>
public sealed record RunSpaceItemScope(
    Guid ContentId,
    long InstanceId,
    int RoomOrdinal,
    int SpaceLocationId,
    long RecipientCharacterId,
    string? SettlementKey = null);

public enum RunSpaceItemRole
{
    Can = 0,
    Wreck = 1,
    Corpse = 2,
    RewardWreck = 3,
}

/// <summary>Authority-derived provenance persisted with a generated can, wreck, or corpse.</summary>
public sealed record RunSpaceItemProvenance(
    RunSpaceItemScope Scope,
    RunSpaceItemRole Role,
    long SourceCharacterId,
    long SourceShipId,
    long SourceItemId);

public enum ShipContractInvalidationReason
{
    OwnerChanged,
    CorporationHangar,
    Repackaged,
}

public interface IShipInsuranceInvalidator
{
    ValueTask InvalidateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long itemId,
        ShipContractInvalidationReason reason,
        CancellationToken cancellationToken);
}

/// <summary>Items in PostgreSQL, in the module's own schema (<c>inventory</c> unless told otherwise).</summary>
public sealed partial class PgItemStore
{
    public const string DefaultSchema = "inventory";

    private const string Columns = "id, type_id, owner_id, location_id, flag, quantity, singleton, custom_name, blueprint_copy, blueprint_locked, blueprint_runs, material_efficiency, time_efficiency, custom_info";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public IShipInsuranceInvalidator? ShipInsuranceInvalidator { get; set; }
    public Func<NpgsqlConnection, NpgsqlTransaction, long, CancellationToken, Task>? ResetShipKillMarksAsync { get; set; }

    /// <summary>
    /// The bus that announces a move (<see cref="ItemMovedTopic"/>), written in the move's own transaction. Null: moves are not announced.
    /// A container's loot leaving it is what a site waits for (<c>site.container.cleared</c>).
    /// </summary>
    public EventBus? Events { get; set; }

    public const string ItemMovedTopic = "inventory.item_moved";
    public const string ItemOwnershipChangedTopic = "inventory.item_ownership_changed";
    public sealed record ItemOwnershipChanged(long ItemId, int TypeId, long PreviousOwnerId, long OwnerId);

    /// <summary>The provenance of the mutated items (<c>item_mutations</c>, in this store's schema): the one way an item's mutation is read.</summary>
    public ItemMutationStore Mutations { get; }

    public PgItemStore(NpgsqlDataSource source, string schema = DefaultSchema, IShipInsuranceInvalidator? shipInsuranceInvalidator = null)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
        ShipInsuranceInvalidator = shipInsuranceInvalidator;
        Mutations = new ItemMutationStore(source, schema);
    }

    public static IReadOnlyList<Migration> MigrationSet() =>
    [
        .. Migrations.Embedded(typeof(PgItemStore).Assembly, "Migrations"),
        new Migration("0002_blueprint_lock_state", """
            ALTER TABLE items
                ADD COLUMN blueprint_copy boolean NOT NULL DEFAULT false,
                ADD COLUMN blueprint_locked boolean NOT NULL DEFAULT false;
            """),
        new Migration("0003_industry_blueprint_quality", """
            ALTER TABLE items
                ADD COLUMN blueprint_runs integer,
                ADD COLUMN material_efficiency integer NOT NULL DEFAULT 0,
                ADD COLUMN time_efficiency integer NOT NULL DEFAULT 0;
            """),
    ];

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private const string RunSpaceItemMetadataFormat = "eve.rs.run-space-item.v1";
    private static readonly System.Text.Json.JsonSerializerOptions RunSpaceItemJson =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    private sealed record RunSpaceItemCustomInfoEnvelope(
        string Format,
        string? LegacyCustomInfo,
        RunSpaceItemProvenance? Provenance);

    private static string? EncodeCustomInfo(string? customInfo, RunSpaceItemProvenance? provenance)
    {
        if (provenance is null)
            return customInfo;

        ValidateRunSpaceItemProvenance(provenance);
        return System.Text.Json.JsonSerializer.Serialize(
            new RunSpaceItemCustomInfoEnvelope(RunSpaceItemMetadataFormat, customInfo, provenance),
            RunSpaceItemJson);
    }

    private static (string? CustomInfo, RunSpaceItemProvenance? Provenance) DecodeCustomInfo(string? customInfo)
    {
        if (customInfo is null)
            return (null, null);
        try
        {
            if (System.Text.Json.JsonSerializer.Deserialize<RunSpaceItemCustomInfoEnvelope>(customInfo, RunSpaceItemJson)
                is { Format: RunSpaceItemMetadataFormat, Provenance: { } provenance } envelope)
                return (envelope.LegacyCustomInfo, provenance);
        }
        catch (System.Text.Json.JsonException)
        {
            // Legacy CustomInfo is arbitrary text, not necessarily JSON.
        }
        return (customInfo, null);
    }

    private static void ValidateRunSpaceItemScope(RunSpaceItemScope scope)
    {
        if (scope is null || scope.ContentId == Guid.Empty || scope.InstanceId <= 0 ||
            scope.RoomOrdinal is < 1 or > 3 || scope.SpaceLocationId <= 0 ||
            scope.RecipientCharacterId <= 0 ||
            (scope.SettlementKey is not null && string.IsNullOrWhiteSpace(scope.SettlementKey)))
        {
            throw new ArgumentException("The run-space item scope is invalid.", nameof(scope));
        }
    }

    private static void ValidateRunSpaceItemProvenance(RunSpaceItemProvenance provenance)
    {
        if (provenance.Scope is null || !Enum.IsDefined(provenance.Role) ||
            provenance.SourceCharacterId <= 0 || provenance.SourceShipId <= 0 || provenance.SourceItemId <= 0)
        {
            throw new ArgumentException("The run-space item provenance is invalid.", nameof(provenance));
        }
        ValidateRunSpaceItemScope(provenance.Scope);
        if (provenance.Role is RunSpaceItemRole.Wreck or RunSpaceItemRole.Corpse &&
            string.IsNullOrWhiteSpace(provenance.Scope.SettlementKey))
        {
            throw new ArgumentException("Death-created run-space items require a settlement key.", nameof(provenance));
        }
    }

    private static Item Read(NpgsqlDataReader r)
    {
        var (customInfo, provenance) = DecodeCustomInfo(r.IsDBNull(13) ? null : r.GetString(13));
        return new Item(
            r.GetInt64(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetInt32(4), r.GetInt64(5),
            r.GetBoolean(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetBoolean(8), r.GetBoolean(9),
            r.IsDBNull(10) ? null : r.GetInt32(10), r.GetInt32(11), r.GetInt32(12), customInfo)
        {
            RunSpaceProvenance = provenance,
        };
    }

    /// <summary>Creates an item inside the caller's transaction and returns its id.</summary>
    public async Task<long> CreateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, NewItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await EnsureRaffleDestinationUnlockedAsync(connection, transaction, item.LocationId, cancellationToken);
        var storedCustomInfo = item.CustomInfo;
        if (item.RunSpaceProvenance is { } provenance)
        {
            ValidateRunSpaceItemProvenance(provenance);
            if (item.OwnerId != provenance.Scope.RecipientCharacterId ||
                item.LocationId != provenance.Scope.SpaceLocationId || !item.Singleton || item.Quantity != 1)
            {
                throw new ArgumentException(
                    "A run-space artifact must be a singleton in its provenance owner's space location.", nameof(item));
            }
            storedCustomInfo = EncodeCustomInfo(item.CustomInfo, provenance);
        }

        await using var command = new NpgsqlCommand(
            $"INSERT INTO {_schema}.items (type_id, owner_id, location_id, flag, quantity, singleton, custom_name, blueprint_copy, blueprint_locked, blueprint_runs, material_efficiency, time_efficiency, custom_info) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13) RETURNING id",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = item.TypeId },
                new() { Value = item.OwnerId },
                new() { Value = item.LocationId },
                new() { Value = item.Flag },
                new() { Value = item.Quantity },
                new() { Value = item.Singleton },
                new() { Value = (object?)item.CustomName ?? DBNull.Value },
                new() { Value = item.BlueprintCopy },
                new() { Value = item.BlueprintLocked },
                new() { Value = (object?)item.BlueprintRuns ?? DBNull.Value },
                new() { Value = item.MaterialEfficiency },
                new() { Value = item.TimeEfficiency },
                new() { Value = (object?)storedCustomInfo ?? DBNull.Value },
            },
        };
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Creates identical non-run-space items in the caller's transaction and returns their IDs.</summary>
    public async Task<IReadOnlyList<long>> CreateCopiesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        NewItem item, int count, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (item.RunSpaceProvenance is not null) throw new ArgumentException("Run-space items cannot be created as copies.", nameof(item));
        await EnsureRaffleDestinationUnlockedAsync(connection, transaction, item.LocationId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {_schema}.items (type_id, owner_id, location_id, flag, quantity, singleton, custom_name, blueprint_copy, blueprint_locked, blueprint_runs, material_efficiency, time_efficiency, custom_info) " +
            "SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13 FROM generate_series(1, $14) RETURNING id", connection, transaction)
        {
            Parameters =
            {
                new() { Value = item.TypeId }, new() { Value = item.OwnerId }, new() { Value = item.LocationId },
                new() { Value = item.Flag }, new() { Value = item.Quantity }, new() { Value = item.Singleton },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)item.CustomName ?? DBNull.Value },
                new() { Value = item.BlueprintCopy }, new() { Value = item.BlueprintLocked },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer, Value = (object?)item.BlueprintRuns ?? DBNull.Value },
                new() { Value = item.MaterialEfficiency }, new() { Value = item.TimeEfficiency },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)item.CustomInfo ?? DBNull.Value },
                new() { Value = count },
            },
        };
        var ids = new List<long>(count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>Puts an item somewhere else (another location, another flag), inside the caller's transaction.</summary>
    public async Task MoveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, long locationId, int flag, CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null) return;
        EnsureUnlocked(item);
        await EnsureRaffleDestinationUnlockedAsync(connection, transaction, locationId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET location_id = $2, flag = $3 WHERE id = $1",
            connection, transaction)
        {
            Parameters = { new() { Value = id }, new() { Value = locationId }, new() { Value = flag } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AnnounceMoveAsync(connection, transaction, item, locationId, flag, cancellationToken);
        if (ItemFlags.IsCorporationHangar(flag) && ShipInsuranceInvalidator is { } invalidator)
            await invalidator.InvalidateAsync(connection, transaction, id, ShipContractInvalidationReason.CorporationHangar, cancellationToken);
    }

    private async Task AnnounceOwnershipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item before, long ownerId, CancellationToken cancellationToken)
    {
        if (Events is null || before.OwnerId == ownerId) return;
        await Events.PublishInTransactionAsync(connection, transaction, ItemOwnershipChangedTopic,
            new ItemOwnershipChanged(before.Id, before.TypeId, before.OwnerId, ownerId),
            key: $"item:{before.Id}", cancellationToken: cancellationToken);
    }

    /// <summary>Locks and returns an item and all inventory items nested inside it.</summary>
    public async Task<IReadOnlyList<Item>> TreeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long rootId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"""
            WITH RECURSIVE tree(id, path) AS (
                SELECT id, ARRAY[id] FROM {_schema}.items WHERE id = $1
                UNION ALL
                SELECT child.id, tree.path || child.id
                FROM {_schema}.items AS child
                JOIN tree ON child.location_id = tree.id
                WHERE NOT child.id = ANY(tree.path)
            )
            SELECT item.id, item.type_id, item.owner_id, item.location_id, item.flag, item.quantity, item.singleton,
                   item.custom_name, item.blueprint_copy, item.blueprint_locked, item.blueprint_runs,
                   item.material_efficiency, item.time_efficiency, item.custom_info
            FROM tree
            JOIN {_schema}.items AS item ON item.id = tree.id
            ORDER BY cardinality(tree.path), item.id
            FOR UPDATE OF item
            """, connection, transaction)
        {
            Parameters = { new() { Value = rootId } },
        };
        var items = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(Read(reader));
        return items;
    }

    /// <summary>Transfers the former owner's contents of a locked item without changing their compartments.</summary>
    public async Task TransferOwnedContentsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item root, long ownerId, CancellationToken cancellationToken)
    {
        if (!root.Singleton || root.OwnerId == ownerId)
            return;

        var tree = await TreeAsync(connection, transaction, root.Id, cancellationToken);
        var ownedParents = new HashSet<long> { root.Id };
        await using var secureWrite = AuthorizeServerSecureContainerItems(connection, transaction);
        foreach (var child in tree)
        {
            if (child.Id != root.Id && child.OwnerId == root.OwnerId && ownedParents.Contains(child.LocationId))
            {
                await MoveToOwnerAsync(connection, transaction, child.Id, ownerId, child.LocationId, child.Flag, cancellationToken);
                ownedParents.Add(child.Id);
            }
        }
    }

    public async Task MoveToOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, long ownerId, long locationId, int flag, CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null) return;
        EnsureUnlocked(item);
        await EnsureRaffleDestinationUnlockedAsync(connection, transaction, locationId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET owner_id = $2, location_id = $3, flag = $4 WHERE id = $1",
            connection, transaction)
        {
            Parameters = { new() { Value = id }, new() { Value = ownerId }, new() { Value = locationId }, new() { Value = flag } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AnnounceMoveAsync(connection, transaction, item, locationId, flag, cancellationToken);
        await AnnounceOwnershipAsync(connection, transaction, item, ownerId, cancellationToken);
        if (item.OwnerId != ownerId && ShipInsuranceInvalidator is { } invalidator)
            await invalidator.InvalidateAsync(connection, transaction, id, ShipContractInvalidationReason.OwnerChanged, cancellationToken);
    }

    /// <summary>Sets an item's custom info (the text the host keeps on it, such as a crystal's damage), inside the caller's transaction.</summary>
    public async Task SetCustomInfoAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, string? customInfo, CancellationToken cancellationToken = default)
    {
        var current = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        var storedCustomInfo = EncodeCustomInfo(customInfo, current?.RunSpaceProvenance);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET custom_info = $2 WHERE id = $1", connection, transaction)
        {
            Parameters = { new() { Value = id }, new() { Value = (object?)storedCustomInfo ?? DBNull.Value } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Allocates an item ID for a unit split directly from inventory into space.</summary>
    public async Task<long> AllocateItemIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT nextval('{_schema}.item_ids')", connection, transaction);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Gives a stack another quantity, inside the caller's transaction.</summary>
    public async Task SetQuantityAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, long quantity, CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null) return;
        EnsureUnlocked(item);
        EnsureNotHeld(item);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET quantity = $2 WHERE id = $1",
            connection, transaction)
        {
            Parameters = { new() { Value = id }, new() { Value = quantity } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Makes an item a singleton (an assembled one: a drone that was launched from a stack is one), inside the caller's transaction.</summary>
    public async Task MakeSingletonAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null) return;
        EnsureUnlocked(item);
        EnsureNotHeld(item);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET singleton = true, quantity = 1 WHERE id = $1",
            connection, transaction)
        {
            Parameters = { new() { Value = id } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> SetCustomNameAsync(long id, string? customName, CancellationToken cancellationToken = default) =>
        await SetCustomNameCoreAsync(id, customName, null, cancellationToken) is not null;

    /// <summary>Renames the exact authorized snapshot, returning real item state only after commit. A stale snapshot does not write.</summary>
    public Task<Item?> SetCustomNameAsync(Item expected, string? customName, CancellationToken cancellationToken = default) =>
        SetCustomNameCoreAsync(expected.Id, customName, expected, cancellationToken);

    private async Task<Item?> SetCustomNameCoreAsync(long id, string? customName, Item? expected, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null || expected is not null && item != expected) return null;
        var updated = await SetLockedCustomNameAsync(connection, transaction, item, customName, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    /// <summary>Updates an item already locked by the caller in the same transaction.</summary>
    public async Task<Item?> SetLockedCustomNameAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item item,
        string? customName, CancellationToken cancellationToken)
    {
        EnsureUnlocked(item);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET custom_name = $2 WHERE id = $1 RETURNING {Columns}", connection, transaction)
        {
            Parameters = { new() { Value = item.Id }, new() { Value = (object?)customName ?? DBNull.Value } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>Who owns something with this flag, once each (what a sweep for items that are in space asks: a ship, a can or a wreck has the flag of no place).</summary>
    public async Task<IReadOnlyList<long>> OwnersWithFlagAsync(int flag, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT DISTINCT owner_id FROM {_schema}.items WHERE flag = $1 ORDER BY owner_id");
        command.Parameters.Add(new NpgsqlParameter { Value = flag });
        var owners = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            owners.Add(reader.GetInt64(0));
        }
        return owners;
    }

    /// <summary>The number of items in a place (what a container still holds), inside the caller's transaction.</summary>
    public async Task<long> CountInLocationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long locationId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {_schema}.items WHERE location_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = locationId } },
        };
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Announces that an item left its place (in the move's transaction, so it commits with the move). Nothing when no bus is attached or the place did not change.</summary>
    private async Task AnnounceMoveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item before, long locationId, int flag, CancellationToken cancellationToken)
    {
        if (Events is null || before.LocationId == locationId) return;
        await Events.PublishInTransactionAsync(connection, transaction, ItemMovedTopic,
            new { itemId = before.Id, ownerId = before.OwnerId, previousLocationId = before.LocationId, locationId, flag }, key: $"item:{before.Id}", cancellationToken: cancellationToken);
    }

    /// <summary>Lock an inventory fact in the caller's transaction before deciding custody or quantity.</summary>
    public async Task<Item?> LockAndGetAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,long id,CancellationToken cancellationToken = default)
    {
        await ApplySecureAccessAsync(connection, transaction, cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_schema}.items WHERE id=$1 FOR UPDATE",connection,transaction)
        {
            Parameters = { new() { Value=id } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private async Task EnsureRaffleDestinationUnlockedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long locationId, CancellationToken cancellationToken)
    {
        var destination = await LockAndGetAsync(connection, transaction, locationId, cancellationToken);
        if (destination is { Flag: ItemFlags.RaffleEscrow }) throw new ItemLockedException(destination.TypeId);
    }

    private static void EnsureUnlocked(Item? item)
    {
        if (item is { BlueprintLocked: true } or { Flag: ItemFlags.RaffleEscrow })
            throw new ItemLockedException(item.TypeId);
    }

    public async Task SetQaLockAsync(long itemId, Func<Item, bool> isInInventory, bool locked,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await LockAndGetAsync(connection, transaction, itemId, cancellationToken) is not { } item
            || !isInInventory(item) || await IsInCustodyAsync(connection, transaction, item, cancellationToken))
            return;

        // Only a QA lock can be removed here. Votes and industry jobs own their locks.
        var predicate = locked ? "NOT blueprint_locked" : "qa_locked";
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET blueprint_locked=$2, qa_locked=$2 WHERE id=$1 AND {predicate}",
            connection, transaction)
        {
            Parameters = { new() { Value = itemId }, new() { Value = locked } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetBlueprintLockedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long corporationId,
        long itemId,
        bool locked,
        CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if (item is null || item.OwnerId != corporationId || item.LocationId <= 0 ||
            !ItemFlags.IsCorporationHangar(item.Flag) || !item.Singleton || item.BlueprintCopy)
            throw new InvalidOperationException("ITEM_NOT_CORPORATION_BLUEPRINT_ORIGINAL");
        if (item.BlueprintLocked == locked)
            throw new InvalidOperationException(locked ? "ITEM_ALREADY_LOCKED" : "ITEM_NOT_LOCKED");

        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET blueprint_locked=$3 WHERE id=$1 AND owner_id=$2 AND NOT qa_locked",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = itemId },
                new() { Value = corporationId },
                new() { Value = locked },
            },
        };
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("ITEM_CHANGED");
    }

/// <summary>Locks any SDE-validated blueprint item for an industry job, including personal and copy blueprints.</summary>
    public async Task SetJobBlueprintLockedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long ownerId,
        long itemId,
        int typeId,
        long locationId,
        int flag,
        bool blueprintCopy,
        bool locked,
        CancellationToken cancellationToken = default,
        bool relicStack = false)
    {
        var item = await LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if (item is null || item.OwnerId != ownerId || item.TypeId != typeId ||
            item.LocationId != locationId || item.Flag != flag || item.BlueprintCopy != blueprintCopy ||
            (relicStack ? item.Singleton || item.Quantity <= 0 : !item.Singleton))
            throw new InvalidOperationException("INDUSTRY_BLUEPRINT_CHANGED");
        if (item.BlueprintLocked == locked)
            throw new InvalidOperationException(locked ? "INDUSTRY_BLUEPRINT_ALREADY_LOCKED" : "INDUSTRY_BLUEPRINT_NOT_LOCKED");

        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET blueprint_locked=$2 WHERE id=$1 AND owner_id=$3 AND NOT qa_locked",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = itemId },
                new() { Value = locked },
                new() { Value = ownerId },
            },
        };
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("INDUSTRY_BLUEPRINT_CHANGED");
    }

    /// <summary>Persists copy runs and research efficiency on the authoritative inventory item row.</summary>
    public async Task SetIndustryBlueprintStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long ownerId,
        long itemId,
        int typeId,
        bool blueprintCopy,
        int? blueprintRuns,
        int materialEfficiency,
        int timeEfficiency,
        CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if (item is null || item.OwnerId != ownerId || item.TypeId != typeId ||
            !item.Singleton || item.BlueprintCopy != blueprintCopy || item.BlueprintLocked)
            throw new InvalidOperationException("INDUSTRY_BLUEPRINT_CHANGED");
        if (blueprintRuns < 0 || materialEfficiency < 0 || timeEfficiency < 0)
            throw new ArgumentOutOfRangeException(nameof(blueprintRuns));

        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET blueprint_runs=$2, material_efficiency=$3, time_efficiency=$4 WHERE id=$1 AND owner_id=$5",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = itemId },
                new() { Value = (object?)blueprintRuns ?? DBNull.Value },
                new() { Value = materialEfficiency },
                new() { Value = timeEfficiency },
                new() { Value = ownerId },
            },
        };
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("INDUSTRY_BLUEPRINT_CHANGED");
    }

    /// <summary>Marks a validated hangar item as raffle escrow without changing its owner or station.</summary>
    public async Task<Item> PutInRaffleEscrowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long id, long ownerId, long stationId, CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null || item.OwnerId != ownerId || item.LocationId != stationId || item.Flag != ItemFlags.Hangar)
            throw new InvalidOperationException("RAFFLE_ITEM_CHANGED");
        EnsureUnlocked(item);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET flag=$2 WHERE id=$1 RETURNING {Columns}", connection, transaction)
        {
            Parameters = { new() { Value = id }, new() { Value = ItemFlags.RaffleEscrow } },
        };
        Item escrowed;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("RAFFLE_ITEM_CHANGED");
            escrowed = Read(reader);
        }
        await AnnounceMoveAsync(connection, transaction, item, stationId, ItemFlags.RaffleEscrow, cancellationToken);
        return escrowed;
    }

    /// <summary>Releases only a raffle-escrowed item whose persisted owner and station still match the raffle record.</summary>
    public async Task<Item> ReleaseRaffleEscrowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long id, long expectedOwnerId, long expectedStationId, long newOwnerId, long newStationId,
        CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null || item.Flag != ItemFlags.RaffleEscrow || item.OwnerId != expectedOwnerId || item.LocationId != expectedStationId)
            throw new InvalidOperationException("RAFFLE_ITEM_CHANGED");
        await using var secureWrite = AuthorizeServerSecureContainerItems(connection, transaction);
        await ApplySecureAccessAsync(connection, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET owner_id=$2,location_id=$3,flag=$4 WHERE id=$1 RETURNING {Columns}", connection, transaction)
        {
            Parameters = { new() { Value = id }, new() { Value = newOwnerId }, new() { Value = newStationId }, new() { Value = ItemFlags.Hangar } },
        };
        Item released;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("RAFFLE_ITEM_CHANGED");
            released = Read(reader);
        }
        await AnnounceMoveAsync(connection, transaction, item, newStationId, ItemFlags.Hangar, cancellationToken);
        await AnnounceOwnershipAsync(connection, transaction, item, newOwnerId, cancellationToken);
        if (item.OwnerId != newOwnerId && ShipInsuranceInvalidator is { } invalidator)
            await invalidator.InvalidateAsync(connection, transaction, id, ShipContractInvalidationReason.OwnerChanged, cancellationToken);
        return released;
    }

    /// <summary>Move or split a packaged stack atomically. A stale expected fact cannot spend the same items twice.</summary>
    public async Task<Item> MoveStackAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,Item expected,long quantity,
        long ownerId,long locationId,int flag,CancellationToken cancellationToken = default)
    {
        if (ownerId <= 0 || locationId <= 0 || flag < 0) throw new ArgumentOutOfRangeException(nameof(ownerId));
        var item = await LockAndGetAsync(connection,transaction,expected.Id,cancellationToken);
        if (item is null || item != expected) throw new InvalidOperationException("ITEM_CHANGED");
        EnsureUnlocked(item);
        await EnsureRaffleDestinationUnlockedAsync(connection, transaction, locationId, cancellationToken);
        if (quantity <= 0 || item.Singleton || item.Quantity < quantity) throw new ArgumentOutOfRangeException(nameof(quantity));
        var sql = item.Quantity == quantity
            ? $"UPDATE {_schema}.items SET owner_id=$3,location_id=$4,flag=$5 WHERE id=$1 AND quantity=$2 RETURNING {Columns}"
            : $"""
              WITH reduced AS (
                  UPDATE {_schema}.items SET quantity=quantity-$2 WHERE id=$1 RETURNING type_id,custom_name,blueprint_copy,custom_info
              )
              INSERT INTO {_schema}.items(type_id,owner_id,location_id,flag,quantity,singleton,custom_name,blueprint_copy,custom_info)
              SELECT type_id,$3,$4,$5,$2,false,custom_name,blueprint_copy,custom_info FROM reduced RETURNING {Columns}
              """;
        Item moved;
        await using (var command = new NpgsqlCommand(sql,connection,transaction)
        {
            Parameters = { new() { Value=item.Id },new() { Value=quantity },new() { Value=ownerId },new() { Value=locationId },new() { Value=flag } },
        })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("ITEM_CHANGED");
            moved = Read(reader);
        }
        await AnnounceMoveAsync(connection, transaction, item, locationId, flag, cancellationToken);
        if (moved.Id == item.Id)
            await AnnounceOwnershipAsync(connection, transaction, item, ownerId, cancellationToken);
        var reason = item.OwnerId != ownerId
            ? ShipContractInvalidationReason.OwnerChanged
            : ItemFlags.IsCorporationHangar(flag) ? ShipContractInvalidationReason.CorporationHangar : (ShipContractInvalidationReason?)null;
        if (reason is { } invalidationReason && ShipInsuranceInvalidator is { } invalidator)
            await invalidator.InvalidateAsync(connection, transaction, moved.Id, invalidationReason, cancellationToken);
        return moved;
    }

    public async Task<ItemMergeResult?> MergeAsync(
        long sourceId, long destinationId, long quantity, long ownerId, long sourceLocationId, long destinationLocationId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var merged = await MergeAsync(connection, transaction, sourceId, destinationId, quantity, ownerId, sourceLocationId, destinationLocationId, cancellationToken);
        if (merged is null) return null;
        await transaction.CommitAsync(cancellationToken);
        return merged;
    }

    public async Task<ItemMergeResult?> MergeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long sourceId, long destinationId, long quantity,
        long ownerId, long sourceLocationId, long destinationLocationId, CancellationToken cancellationToken = default)
    {
        if (sourceId <= 0 || destinationId <= 0 || sourceId == destinationId || ownerId <= 0
            || sourceLocationId <= 0 || destinationLocationId <= 0)
            return null;

        var firstId = Math.Min(sourceId, destinationId);
        var secondId = Math.Max(sourceId, destinationId);
        var first = await LockAndGetAsync(connection, transaction, firstId, cancellationToken);
        var second = await LockAndGetAsync(connection, transaction, secondId, cancellationToken);
        var sourceItem = sourceId == firstId ? first : second;
        var destinationItem = destinationId == firstId ? first : second;
        if (sourceItem is null || destinationItem is null || sourceItem.OwnerId != ownerId || destinationItem.OwnerId != ownerId
            || sourceItem.LocationId != sourceLocationId || destinationItem.LocationId != destinationLocationId
            || sourceItem.TypeId != destinationItem.TypeId || sourceItem.Singleton || destinationItem.Singleton
            || sourceItem.Quantity <= 0 || destinationItem.Quantity <= 0)
            return null;
        EnsureUnlocked(sourceItem);
        EnsureUnlocked(destinationItem);
        var moved = quantity <= 0 ? sourceItem.Quantity : quantity;
        if (moved > sourceItem.Quantity || destinationItem.Quantity > long.MaxValue - moved) return null;

        await SetQuantityAsync(connection, transaction, destinationItem.Id, destinationItem.Quantity + moved, cancellationToken);
        Item? sourceAfter = null;
        if (moved == sourceItem.Quantity)
            await DeleteAsync(connection, transaction, sourceItem.Id, cancellationToken);
        else
        {
            await SetQuantityAsync(connection, transaction, sourceItem.Id, sourceItem.Quantity - moved, cancellationToken);
            sourceAfter = sourceItem with { Quantity = sourceItem.Quantity - moved };
        }
        return new ItemMergeResult(sourceItem, destinationItem, destinationItem with { Quantity = destinationItem.Quantity + moved }, sourceAfter);
    }

    public async Task<Item?> RepackageAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long id,
        bool ship,
        CancellationToken cancellationToken = default,
        bool resetContainerState = false)
    {
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null || !item.Singleton) return null;
        EnsureUnlocked(item);
        await ApplySecureAccessAsync(connection, transaction, cancellationToken);

        var resetName = resetContainerState ? ", custom_name = NULL, custom_info = NULL"
            : ship ? ", custom_name = NULL" : string.Empty;
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.items SET singleton = false, quantity = 1{resetName} WHERE id = $1 AND singleton = true RETURNING {Columns}",
            connection,
            transaction)
        {
            Parameters = { new() { Value = id } },
        };
        Item packaged;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            packaged = Read(reader);
        }

        if (resetContainerState)
            await Sql.ExecuteAsync(connection, transaction, $"DELETE FROM {_schema}.secure_containers WHERE item_id = $1", cancellationToken, id);

        // Persist the void in the same transaction so it is visible only if the repackage commits.
        if (ship && ShipInsuranceInvalidator is { } invalidator)
            await invalidator.InvalidateAsync(connection, transaction, id, ShipContractInvalidationReason.Repackaged, cancellationToken);
        if (ship && ResetShipKillMarksAsync is { } resetKillMarks)
            await resetKillMarks(connection, transaction, id, cancellationToken);
        return packaged;
    }

    public async Task<Item?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.items WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>Changes an item's static type under its inventory row lock.</summary>
    public async Task<Item?> SetTypeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long id, int typeId, CancellationToken cancellationToken = default)
    {
        if (typeId <= 0) throw new ArgumentOutOfRangeException(nameof(typeId));
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null) return null;
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.items SET type_id = $2 WHERE id = $1", connection, transaction)
        {
            Parameters = { new() { Value = id }, new() { Value = typeId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        return item with { TypeId = typeId };
    }

    /// <summary>Reads a bounded set of item rows in one query, preserving their decoded custom info.</summary>
    public async Task<IReadOnlyList<Item>> GetManyAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        var requested = ids.Where(id => id > 0).Distinct().ToArray();
        if (requested.Length == 0) return [];
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await GetManyAsync(connection, null, requested, false, cancellationToken);
    }

    public async Task<IReadOnlyList<Item>> GetManyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long[] ids, bool forUpdate, CancellationToken cancellationToken = default)
    {
        if (ids.Length == 0) return [];
        await using var command = Sql.Command(connection, transaction,
            $"SELECT {Columns} FROM {_schema}.items WHERE id = ANY($1) ORDER BY id{(forUpdate ? " FOR UPDATE" : "")}", ids);
        var found = new List<Item>(ids.Length);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(Read(reader));
        }
        return found;
    }

    /// <summary><see cref="LockAndGetAsync"/> for many items in one query, locked in the order of their ids; an id that has no row is left out.</summary>
    public async Task<IReadOnlyDictionary<long, Item>> LockManyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        await ApplySecureAccessAsync(connection, transaction, cancellationToken);
        return (await GetManyAsync(connection, transaction, [.. ids], forUpdate: true, cancellationToken)).ToDictionary(item => item.Id);
    }

    /// <summary>Finds and locks only items carrying this exact run/room/recipient scope.</summary>
    public async Task<IReadOnlyList<Item>> FindRunSpaceItemsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        RunSpaceItemScope scope,
        CancellationToken cancellationToken = default)
    {
        ValidateRunSpaceItemScope(scope);
        var marker = $"""%"contentId":"{scope.ContentId:D}"%""";
        var candidates = new List<long>();
        await using (var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.items WHERE custom_info LIKE $1 ORDER BY id", connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = marker });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var item = Read(reader);
                if (item.RunSpaceProvenance?.Scope == scope)
                    candidates.Add(item.Id);
            }
        }

        return [.. (await LockManyAsync(connection, transaction, candidates, cancellationToken)).Values
            .Where(item => item.RunSpaceProvenance?.Scope == scope).OrderBy(item => item.Id)];
    }

    /// <summary>Keep the caller's root order and each root's inventory order.</summary>
    public async Task<List<Item>> InLocationsAsync(IEnumerable<long> locationIds, long ownerId, CancellationToken cancellationToken = default)
    {
        var roots = locationIds.Distinct().ToArray();
        if (roots.Length == 0) return [];
        await using var command = _source.CreateCommand($"""
            SELECT {Columns} FROM unnest($1::bigint[]) WITH ORDINALITY AS roots(root_id, ordinal)
            JOIN {_schema}.items ON location_id = root_id
            WHERE owner_id = $2 ORDER BY ordinal, id
            """);
        command.Parameters.AddWithValue(roots);
        command.Parameters.AddWithValue(ownerId);
        var rows = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(Read(reader));
        return rows;
    }

    public async Task<IReadOnlyList<Item>> InLocationAsync(long locationId, long ownerId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.items WHERE location_id = $1 AND owner_id = $2 ORDER BY id");
        command.Parameters.Add(new NpgsqlParameter { Value = locationId });
        command.Parameters.Add(new NpgsqlParameter { Value = ownerId });
        var list = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    /// <summary>Reads items in a flag, used to settle player space items after their simulation scenes are lost.</summary>
    public async Task<IReadOnlyList<Item>> InFlagAsync(int flag, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.items WHERE flag = $1 ORDER BY owner_id, location_id, id");
        command.Parameters.Add(new NpgsqlParameter { Value = flag });
        var list = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            list.Add(Read(reader));
        return list;
    }

    /// <summary>Locks all items in an owner's location in deterministic order for a cross-domain snapshot.</summary>
    public async Task<IReadOnlyList<Item>> LockAllInLocationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long locationId, long ownerId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_schema}.items WHERE location_id=$1 AND owner_id=$2 ORDER BY id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue(locationId); command.Parameters.AddWithValue(ownerId);
        var result = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(Read(reader));
        return result;
    }

    public Task<IReadOnlyList<Item>> LockInLocationFlagRangeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long locationId, long ownerId, int firstFlag, int lastFlag, CancellationToken cancellationToken = default) =>
        InLocationFlagRangeAsync(connection, transaction, locationId, ownerId, firstFlag, lastFlag, true, cancellationToken);

    /// <summary>Reads items in a flag range, locking them in id order when the caller needs to commit a change.</summary>
    public async Task<IReadOnlyList<Item>> InLocationFlagRangeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long locationId,
        long ownerId,
        int firstFlag,
        int lastFlag,
        bool forUpdate,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.items WHERE location_id=$1 AND owner_id=$2 AND flag >= $3 AND flag <= $4 ORDER BY id{(forUpdate ? " FOR UPDATE" : "")}",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = locationId },
                new() { Value = ownerId },
                new() { Value = firstFlag },
                new() { Value = lastFlag },
            },
        };
        var items = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items.Add(Read(reader));
        return items;
    }

/// <summary>Locks candidate material rows in deterministic item order on the caller's transaction.</summary>
    public async Task<IReadOnlyList<Item>> LockInLocationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long locationId,
        long ownerId,
        int flag,
        IReadOnlyCollection<int> typeIds,
        CancellationToken cancellationToken = default)
    {
        var types = typeIds.Distinct().Order().ToArray();
        if (types.Length == 0) return [];
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.items WHERE location_id=$1 AND owner_id=$2 AND flag=$3 AND type_id=ANY($4) ORDER BY id FOR UPDATE",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = locationId },
                new() { Value = ownerId },
                new() { Value = flag },
                new() { Value = types },
            },
        };
        var items = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items.Add(Read(reader));
        return items;
    }

    public async Task<IReadOnlyList<Item>> LockOwnedOfTypeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long ownerId, int typeId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.items WHERE owner_id=$1 AND type_id=$2 ORDER BY id FOR UPDATE",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = ownerId },
                new() { Value = typeId },
            },
        };
        var items = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items.Add(Read(reader));
        return items;
    }

    /// <summary>Locks every item inside a container for an atomic custody change.</summary>
    public Task<IReadOnlyList<Item>> LockContainerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long locationId,
        CancellationToken cancellationToken = default) =>
        LockContentsAsync(connection, transaction, [locationId], cancellationToken);

    public Task LockStructureFuelBayAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId,
        CancellationToken cancellationToken = default)
    {
        if (structureId <= 0) throw new ArgumentOutOfRangeException(nameof(structureId));
        return Sql.ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))",
            cancellationToken, FormattableString.Invariant($"eve:structure-fuel-bay:{_schema}:{structureId}"));
    }

    public async Task<IReadOnlyList<Item>> LockContentsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long[] locationIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.items WHERE location_id=ANY($1) ORDER BY id FOR UPDATE",
            connection, transaction)
        {
            Parameters = { new() { Value = locationIds } },
        };
        var contents = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) contents.Add(Read(reader));
        return contents;
    }

    /// <summary>Everything in a place (a ship, a container, a wreck), whoever owns it, oldest first.</summary>
    public async Task<IReadOnlyList<Item>> InContainerAsync(long locationId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.items WHERE location_id = $1 ORDER BY id");
        command.Parameters.Add(new NpgsqlParameter { Value = locationId });
        var list = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    /// <summary>Reads only the items in the requested flag range, in inventory order.</summary>
    public async Task<IReadOnlyList<Item>> InContainerSlotsAsync(
        long locationId, int firstFlag, int lastFlag, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"SELECT {Columns} FROM {_schema}.items WHERE location_id = $1 AND flag BETWEEN $2 AND $3 ORDER BY id");
        command.Parameters.AddWithValue(locationId);
        command.Parameters.AddWithValue(firstFlag);
        command.Parameters.AddWithValue(lastFlag);
        var list = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            list.Add(Read(reader));
        return list;
    }

    /// <summary>Everything in a place, read inside the caller's transaction (a structure's fuel bay is read and burned under the structure's row lock).</summary>
    public async Task<IReadOnlyList<Item>> InContainerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long locationId, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction, $"SELECT {Columns} FROM {_schema}.items WHERE location_id = $1 ORDER BY id", locationId);
        var list = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    /// <summary>Reads stack totals by type across the requested holds.</summary>
    public async Task<IReadOnlyList<(long LocationId, int TypeId, long Quantity)>> QuantitiesInHoldsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long[] locationIds, int flag, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            SELECT location_id, type_id, sum(CASE WHEN singleton THEN 1 ELSE quantity END)::bigint
            FROM {_schema}.items
            WHERE location_id = ANY($1) AND flag = $2
            GROUP BY location_id, type_id
            """, locationIds, flag);
        var quantities = new List<(long, int, long)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            quantities.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2)));
        return quantities;
    }

    /// <summary>Locks the contents of one hold, including items owned by other parties.</summary>
    public async Task<IReadOnlyList<Item>> LockHoldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long locationId, int flag, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            $"SELECT {Columns} FROM {_schema}.items WHERE location_id = $1 AND flag = $2 ORDER BY id FOR UPDATE", locationId, flag);
        var contents = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            contents.Add(Read(reader));
        return contents;
    }

    /// <summary>Takes an item out of the world, inside the caller's transaction.</summary>
    public async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken cancellationToken = default)
    {
        var item = await LockAndGetAsync(connection, transaction, id, cancellationToken);
        if (item is null) return;
        EnsureUnlocked(item);
        EnsureNotHeld(item);
        await using var command = new NpgsqlCommand(
            $"DELETE FROM {_schema}.items WHERE id = $1",
            connection, transaction)
        {
            Parameters = { new() { Value = id } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AnnounceOwnershipAsync(connection, transaction, item, 0, cancellationToken);
    }

    public async Task DeleteOwnedAtAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long[] ids,
        long ownerId, long locationId, CancellationToken cancellationToken = default)
    {
        if (ids.Length == 0) return;
        await ApplySecureAccessAsync(connection, transaction, cancellationToken);
        const string matches = "owner_id = $1 AND location_id = $2 AND id = ANY($3)";
        var rows = new List<Item>();
        await using (var select = Sql.Command(connection, transaction,
            $"SELECT {Columns} FROM {_schema}.items WHERE {matches} ORDER BY id FOR UPDATE", ownerId, locationId, ids))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var item = Read(reader);
                EnsureUnlocked(item);
                EnsureNotHeld(item);
                rows.Add(item);
            }
        if (rows.Count == 0) return;
        await using var delete = Sql.Command(connection, transaction,
            $"DELETE FROM {_schema}.items WHERE {matches}", ownerId, locationId, rows.Select(item => item.Id).ToArray());
        await delete.ExecuteNonQueryAsync(cancellationToken);
        if (Events is { } events && ownerId != 0)
            await events.PublishBatchInTransactionAsync(connection, transaction, ItemOwnershipChangedTopic,
                rows.Select(item => ($"item:{item.Id}", new ItemOwnershipChanged(item.Id, item.TypeId, ownerId, 0))).ToArray(),
                cancellationToken);
    }

    public async Task<IReadOnlyList<Item>> OwnedByAsync(long ownerId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.items WHERE owner_id = $1 ORDER BY id");
        command.Parameters.Add(new NpgsqlParameter { Value = ownerId });
        var list = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    /// <summary>Reads an owner's item trees at the requested locations, without descending into excluded containers.</summary>
    public async Task<IReadOnlyList<Item>> OwnedUnderLocationsAsync(long ownerId, long[] locationIds,
        long[] excludedContainers, CancellationToken cancellationToken = default)
    {
        if (locationIds.Length == 0) return [];

        await using var command = _source.CreateCommand($"""
            WITH RECURSIVE tree(id) AS (
                SELECT id FROM {_schema}.items WHERE location_id = ANY($2) AND owner_id = $1
                UNION
                SELECT child.id FROM tree AS parent
                JOIN {_schema}.items AS child ON child.location_id = parent.id
                WHERE child.owner_id = $1 AND NOT (parent.id = ANY($3))
            )
            SELECT {Columns} FROM {_schema}.items JOIN tree USING (id)
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerId });
        command.Parameters.Add(new NpgsqlParameter { Value = locationIds });
        command.Parameters.Add(new NpgsqlParameter { Value = excludedContainers });
        var items = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items.Add(Read(reader));
        return items;
    }

    /// <summary>Locks an owner's complete item set in stable id order for an atomic ownership transition.</summary>
    public async Task<IReadOnlyList<Item>> LockOwnedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long ownerId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.items WHERE owner_id=$1 ORDER BY id FOR UPDATE", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerId });
        var items = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(Read(reader));
        return items.AsReadOnly();
    }
}
