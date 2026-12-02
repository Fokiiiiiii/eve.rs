using Eve.Inventory;
using Npgsql;

namespace Eve.Host.Persistence;

public sealed partial class PersistenceContractWriteModel
{
    // Closed contracts no longer have an authoritative escrow inventory to reconstruct.
    internal async Task<int> UpgradeActiveManifestsAsync(CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        var pending = new List<long>();
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_id FROM {_schema}.contract_records WHERE NOT manifest_recorded
                AND contract_type IN (1, 3) AND status IN (0, 1) ORDER BY contract_id
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) pending.Add(reader.GetInt64(0));

        var unresolved = 0;
        foreach (var id in pending)
        {
            await using var tx = await connection.BeginTransactionAsync(token);
            short type, status;
            long wrapId, issuer, acceptor;
            await using (var command = new NpgsqlCommand($"""
                SELECT contract_type, status, plastic_wrap_item_id,
                       CASE WHEN is_corporation_issued THEN issuer_corporation_id ELSE issuer_id END, acceptor_id
                FROM {_schema}.contract_records WHERE contract_id=$1 AND NOT manifest_recorded
                    AND status IN (0, 1) FOR UPDATE
                """, connection, tx))
            {
                command.Parameters.AddWithValue(id);
                await using var reader = await command.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token)) continue;
                type = reader.GetInt16(0); status = reader.GetInt16(1); wrapId = reader.GetInt64(2);
                issuer = reader.GetInt64(3); acceptor = reader.GetInt64(4);
            }
            var escrow = checked(EscrowLocationBase + id);
            var roots = (await items.LockAllInLocationAsync(connection, tx, escrow, EscrowOwnerId, token))
                .Where(item => item.Id != wrapId).ToDictionary(item => item.Id);
            var matched = 0;
            await using (var command = new NpgsqlCommand($"""
                SELECT item_id, type_id, quantity FROM {_schema}.contract_items WHERE contract_id=$1 AND in_crate
                """, connection, tx))
            {
                command.Parameters.AddWithValue(id);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    if (!roots.TryGetValue(reader.GetInt64(0), out var item) || item.TypeId != reader.GetInt32(1)
                        || (item.Singleton ? 1L : item.Quantity) != reader.GetInt64(2))
                    {
                        matched = -1;
                        break;
                    }
                    matched++;
                }
            }
            if (matched != roots.Count || type == 3 && matched == 0)
            {
                unresolved++;
                continue;
            }
            decimal? volume = null;
            if (type == 3)
            {
                var wrap = await items.LockAndGetAsync(connection, tx, wrapId, token);
                if (wrap is not { Singleton: true, TypeId: ItemVolumes.PlasticWrapTypeId } ||
                    (status == 0 ? wrap.OwnerId != EscrowOwnerId || wrap.LocationId != escrow : wrap.OwnerId != acceptor)
                    || await CourierCentiVolumeAsync(connection, tx, roots.Values.ToArray(), token) is not { } centiVolume)
                {
                    unresolved++;
                    continue;
                }
                volume = centiVolume / 100m;
                if (wrap.BlueprintLocked || wrap.Flag == ItemFlags.RaffleEscrow)
                {
                    unresolved++;
                    continue;
                }
                await items.SetQuantityAsync(connection, tx, wrapId, -centiVolume, token);
            }
            else
            {
                try
                {
                    foreach (var root in roots.Values.Where(item => item.Singleton))
                        await ContractContents.StageAsync(items, _schema, connection, tx, id, root.Id, issuer, EscrowOwnerId, token);
                }
                catch (InvalidOperationException error) when (error.Message == "ITEM_LOCKED")
                {
                    unresolved++;
                    continue;
                }
            }

            await using var update = new NpgsqlCommand($"""
                UPDATE {_schema}.contract_records SET courier_volume=$2, manifest_recorded=true WHERE contract_id=$1
                """, connection, tx);
            update.Parameters.AddWithValue(id);
            update.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Numeric, (object?)volume ?? DBNull.Value);
            await update.ExecuteNonQueryAsync(token);
            await tx.CommitAsync(token);
        }
        return unresolved;
    }
}
