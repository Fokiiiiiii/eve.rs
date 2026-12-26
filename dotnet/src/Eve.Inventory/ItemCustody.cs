using Npgsql;

namespace Eve.Inventory;

/// <summary>
/// The locations that hold items for the server while a market order, a contract or a direct trade is open. An item there keeps its
/// identity, and in the market and in a trade its owner too, so a request that names the item by id must not spend it.
/// </summary>
public static class ItemCustody
{
    /// <summary>A sell order's goods lie at this base plus the order's id.</summary>
    public const long MarketEscrowBase = 9_200_000_000;

    /// <summary>A contract's goods lie at this base plus the contract's id.</summary>
    public const long ContractEscrowBase = 9_300_000_000;

    private const long ContractEscrowEnd = 9_400_000_000;

    /// <summary>The first id of the trade containers (trade_ids of the trade schema).</summary>
    public const long TradeContainerBase = 9_000_000_000_000_000;

    public static bool IsMarketEscrow(long locationId) => locationId is >= MarketEscrowBase and < ContractEscrowBase;

    public static bool Holds(long locationId) =>
        locationId is >= MarketEscrowBase and < ContractEscrowEnd or >= TradeContainerBase;

    /// <summary>Goods that keep their owner while they are held: only the market and the trade themselves may change their quantity.</summary>
    internal static bool KeepsOwner(long locationId) => IsMarketEscrow(locationId) || locationId >= TradeContainerBase;
}

public sealed partial class PgItemStore
{
    /// <summary>
    /// Whether the item, or a container it lies in, is held by a market order, a contract, a trade or a raffle. Everything that spends an
    /// item by id asks this after it locked the item.
    /// </summary>
    public async Task<bool> IsInCustodyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item item,
        CancellationToken cancellationToken = default)
    {
        if (item.Flag == ItemFlags.RaffleEscrow || ItemCustody.Holds(item.LocationId))
            return true;
        await using var command = new NpgsqlCommand($"""
            WITH RECURSIVE parents(id, location_id, flag, path) AS (
                SELECT id, location_id, flag, ARRAY[id]::bigint[] FROM {_schema}.items WHERE id = $1
                UNION ALL
                SELECT parent.id, parent.location_id, parent.flag, parents.path || parent.id
                FROM {_schema}.items parent
                JOIN parents ON parent.id = parents.location_id
                WHERE NOT parent.id = ANY(parents.path)
            )
            SELECT location_id, flag FROM parents
            """, connection, transaction)
        {
            Parameters = { new() { Value = item.LocationId } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (reader.GetInt32(1) == ItemFlags.RaffleEscrow || ItemCustody.Holds(reader.GetInt64(0)))
                return true;
        return false;
    }

    private static void EnsureNotHeld(Item item)
    {
        if (ItemCustody.KeepsOwner(item.LocationId))
            throw new InvalidOperationException("ITEM_IN_CUSTODY");
    }
}
