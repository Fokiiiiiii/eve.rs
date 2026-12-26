using Eve.Inventory;
using Npgsql;

namespace Eve.Host.Persistence;

public sealed partial class PersistenceContractWriteModel
{
    internal async Task UpgradeOutstandingAssignmentsAsync(
        Func<long, long, CancellationToken, ValueTask<bool>> isMember, CancellationToken token)
    {
        var assignments = new List<(long Assignee, long Corporation)>();
        await using (var connection = await source.OpenConnectionAsync(token))
        await using (var command = new NpgsqlCommand($"""
            SELECT DISTINCT assignee_id, issuer_corporation_id FROM {_schema}.contract_records
            WHERE internal_assignment IS NULL AND status = 0 AND date_expired_filetime >= $1
            """, connection))
        {
            command.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(nowUnixMs()));
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                assignments.Add((reader.GetInt64(0), reader.GetInt64(1)));
        }
        if (assignments.Count == 0)
            return;

        var internalAssignments = new bool[assignments.Count];
        for (var i = 0; i < assignments.Count; i++)
            internalAssignments[i] = await isMember(assignments[i].Assignee, assignments[i].Corporation, token);

        await using var update = source.CreateCommand($"""
            UPDATE {_schema}.contract_records c SET internal_assignment = a.internal_assignment
            FROM unnest($1::bigint[], $2::bigint[], $3::boolean[]) a(assignee_id, corporation_id, internal_assignment)
            WHERE c.internal_assignment IS NULL AND c.assignee_id = a.assignee_id AND c.issuer_corporation_id = a.corporation_id
            """);
        update.Parameters.AddWithValue(assignments.Select(row => row.Assignee).ToArray());
        update.Parameters.AddWithValue(assignments.Select(row => row.Corporation).ToArray());
        update.Parameters.AddWithValue(internalAssignments);
        await update.ExecuteNonQueryAsync(token);
    }

    // Closed contracts no longer have an authoritative escrow inventory to reconstruct.
    internal async Task<int> UpgradeActiveManifestsAsync(CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        var pending = new List<long>();
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_id FROM {_schema}.contract_records WHERE NOT manifest_recorded
                AND ((contract_type IN (1, 3) AND status IN (0, 1) AND date_completed_filetime = 0)
                    OR (contract_type = 2 AND status IN (0, 2))) ORDER BY contract_id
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
                    AND ((contract_type IN (1, 3) AND status IN (0, 1) AND date_completed_filetime = 0)
                        OR (contract_type = 2 AND status IN (0, 2))) FOR UPDATE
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
            await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, tx);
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
