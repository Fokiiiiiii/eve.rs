using Eve.Inventory;
using Npgsql;

namespace Eve.Host.Persistence;

internal static class ContractContents
{
    public static Task StageAsync(PgItemStore items, string schema, NpgsqlConnection connection,
        NpgsqlTransaction transaction, long contractId, long rootId, long ownerId, long escrowOwner,
        CancellationToken token, Func<int, bool>? isAcademyType = null) =>
        MoveChildrenAsync(items, connection, transaction, rootId, ownerId, escrowOwner, token, isAcademyType,
            async (child, parent) =>
            {
                await using var insert = new NpgsqlCommand($"""
                    INSERT INTO {schema}.contract_item_contents (contract_id, item_id, parent_id, type_id, quantity, flag)
                    VALUES ($1, $2, $3, $4, $5, $6)
                    """, connection, transaction);
                insert.Parameters.AddWithValue(contractId);
                insert.Parameters.AddWithValue(child.Id);
                insert.Parameters.AddWithValue(parent);
                insert.Parameters.AddWithValue(child.TypeId);
                insert.Parameters.AddWithValue(child.Singleton ? 1L : child.Quantity);
                insert.Parameters.AddWithValue(child.Flag);
                await insert.ExecuteNonQueryAsync(token);
            });

    public static Task TransferAsync(PgItemStore items, NpgsqlConnection connection, NpgsqlTransaction transaction,
        long rootId, long oldOwner, long newOwner, CancellationToken token, Func<int, bool>? isAcademyType) =>
        MoveChildrenAsync(items, connection, transaction, rootId, oldOwner, newOwner, token, isAcademyType);

    /// <summary>
    /// Gives everything inside a courier's item to the owner the item went to. It goes by what is there, so that it also settles a contract
    /// made before the contents of courier items were taken into escrow.
    /// </summary>
    public static async Task SettleTreeAsync(PgItemStore items, NpgsqlConnection connection, NpgsqlTransaction transaction,
        long rootId, long ownerId, CancellationToken token)
    {
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        foreach (var child in await items.TreeAsync(connection, transaction, rootId, token))
            if (child.Id != rootId && child.OwnerId != ownerId)
                await items.MoveToOwnerAsync(connection, transaction, child.Id, ownerId, child.LocationId, child.Flag, token);
    }

    /// <summary>Destroys an item and everything inside it (the package was lost), contents first.</summary>
    public static async Task DestroyTreeAsync(PgItemStore items, NpgsqlConnection connection, NpgsqlTransaction transaction,
        long rootId, CancellationToken token)
    {
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        foreach (var item in (await items.TreeAsync(connection, transaction, rootId, token)).Reverse())
            await items.DeleteAsync(connection, transaction, item.Id, token);
    }

    private static async Task MoveChildrenAsync(PgItemStore items, NpgsqlConnection connection,
        NpgsqlTransaction transaction, long rootId, long ownerId, long newOwner, CancellationToken token,
        Func<int, bool>? isAcademyType, Func<Item, long, Task>? record = null)
    {
        var parents = new Queue<long>();
        parents.Enqueue(rootId);
        while (parents.TryDequeue(out var parent))
        {
            var children = await items.LockAllInLocationAsync(connection, transaction, parent, ownerId, token);
            if (isAcademyType is not null && children.Count > 0)
                PersistenceContractWriteModel.CheckAcademyItems(children.Select(item => item.TypeId), isAcademyType);
            foreach (var child in children)
            {
                if (record is not null)
                    await record(child, parent);
                await items.MoveToOwnerAsync(connection, transaction, child.Id, newOwner, parent, child.Flag, token);
                if (child.Singleton) parents.Enqueue(child.Id);
            }
        }
    }

    public static async Task ReleaseAsync(PgItemStore items, string schema, NpgsqlConnection connection,
        NpgsqlTransaction transaction, long contractId, long escrowOwner, long ownerId, CancellationToken token)
    {
        var contents = new List<(long Id, long Parent, int Flag, int Type, long Quantity)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT item_id, parent_id, flag, type_id, quantity FROM {schema}.contract_item_contents WHERE contract_id = $1 ORDER BY item_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                contents.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt64(4)));
        }
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        var locked = await items.LockManyAsync(connection, transaction, contents.Select(row => row.Item1), token);
        foreach (var (id, parent, flag, type, quantity) in contents)
        {
            var child = locked.GetValueOrDefault(id);
            if (child is null || child.OwnerId != escrowOwner || child.LocationId != parent || child.Flag != flag ||
                child.TypeId != type || (child.Singleton ? 1 : child.Quantity) != quantity)
                throw new InvalidOperationException("Contract escrow contents changed.");
            await items.MoveToOwnerAsync(connection, transaction, id, ownerId, parent, flag, token);
        }
    }
}
