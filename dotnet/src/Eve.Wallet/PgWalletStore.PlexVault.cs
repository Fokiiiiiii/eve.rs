using Npgsql;

namespace Eve.Wallet;

public sealed record PlexInvoice(Guid Id, int CategoryMessageId, int SummaryMessageId, long CharacterId,
    long? Quantity = null, string? Name = null, long? DurationSeconds = null, long? OtherCharacterId = null);
public sealed record PlexVaultEntry(long Id, long TimestampMs, long Amount, long ResultingBalance, PlexInvoice? Invoice = null);
public sealed record PlexVaultCategoryStatistics(int? CategoryMessageId, long Income, long Expenses, long Count, long EarliestMs);
public sealed record PlexVaultStatistics(long? EarliestMs, long Income, long Expenses, long Count);

public sealed partial class PgWalletStore
{
    /// <summary>Opens a character wallet and records its initial grants while the caller holds the account lock.</summary>
    public async Task OpenWithStartingGrantsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long ownerId, long accountId,
        IReadOnlyCollection<long> existingOwnerIds, decimal isk, long plex, long timestampMs, CancellationToken cancellationToken = default)
    {
        if (isk > WalletLimits.MaximumIsk)
            throw new MoneyLimitException();
        var previousPlex = plex > 0
            ? SumPlex(await ReadPlexBalancesAsync(connection, transaction, existingOwnerIds, cancellationToken))
            : 0L;
        var vaultBalance = checked(previousPlex + plex);

        const int gmCashTransferRefType = 3;
        await using var command = new NpgsqlCommand($"""
            WITH opened AS (
                INSERT INTO {_schema}.balances (owner_id, isk, plex)
                VALUES ($1, $2, $3)
                RETURNING owner_id, isk, plex
            ), isk_grant AS (
                INSERT INTO {_schema}.journal (owner_id, counterparty_id, ref_type_id, amount, balance, reason, time_ms, operation_key, reference_id)
                SELECT owner_id, owner_id, $4, isk, isk, 'Initial character creation ISK grant', $5, '{StartingGrantOperationKey}', owner_id
                FROM opened WHERE isk <> 0
            )
            INSERT INTO {_schema}.plex_vault_log (account_id, timestamp_ms, amount, resulting_balance)
            SELECT $6, $5, plex, $7 FROM opened WHERE plex > 0
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = ownerId }, new() { Value = isk }, new() { Value = plex },
                new() { Value = gmCashTransferRefType }, new() { Value = timestampMs },
                new() { Value = accountId }, new() { Value = vaultBalance },
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> ReadPlexVaultBalanceAsync(
        IReadOnlyCollection<long> ownerIds, CancellationToken cancellationToken = default) =>
        SumPlex(await ReadPlexBalancesAsync(ownerIds, cancellationToken));

    public async Task<PlexVaultEntry> DebitPlexVaultAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long accountId, IReadOnlyCollection<long> ownerIds,
        long actor, long cost, long timestampMs, CancellationToken cancellationToken = default)
    {
        if (cost <= 0) throw new ArgumentOutOfRangeException(nameof(cost));
        if (!ownerIds.Contains(actor)) throw new WalletNotFoundException(actor);

        // Match the balance view and lock every backing wallet in owner order before spending.
        var balances = await ReadPlexBalancesAsync(connection, transaction, ownerIds, cancellationToken);
        var balance = SumPlex(balances);
        if (balance < cost) throw new InsufficientFundsException(actor);

        var remaining = cost;
        var owners = new List<long>();
        var updated = new List<long>();
        foreach (var (owner, available) in balances.OrderBy(pair => pair.Key != actor).ThenBy(pair => pair.Key))
        {
            if (remaining == 0) break;
            var debit = Math.Min(available, remaining);
            if (debit == 0) continue;
            owners.Add(owner);
            updated.Add(available - debit);
            remaining -= debit;
        }

        await using var command = new NpgsqlCommand($"""
            WITH debits AS (
                UPDATE {_schema}.balances AS balance SET plex = changes.plex
                FROM unnest($1::bigint[], $2::bigint[]) AS changes(owner_id, plex)
                WHERE balance.owner_id = changes.owner_id AND balance.account_key = 1000
            )
            INSERT INTO {_schema}.plex_vault_log (account_id, timestamp_ms, amount, resulting_balance)
            VALUES ($3, $4, $5, $6) RETURNING id
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = owners.ToArray() }, new() { Value = updated.ToArray() },
                new() { Value = accountId }, new() { Value = timestampMs },
                new() { Value = -cost }, new() { Value = balance - cost },
            },
        };
        var id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        return new PlexVaultEntry(id, timestampMs, -cost, balance - cost);
    }

    public async Task<PlexVaultEntry> CreditPlexVaultAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long accountId, IReadOnlyCollection<long> ownerIds,
        long actor, long amount, long timestampMs, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        var balances = await ReadPlexBalancesAsync(connection, transaction, ownerIds, cancellationToken);
        if (!balances.TryGetValue(actor, out var actorBalance))
            throw new WalletNotFoundException(actor);
        var balance = checked(SumPlex(balances) + amount);
        await using var command = new NpgsqlCommand($"""
            WITH credit AS (
                UPDATE {_schema}.balances SET plex = $1 WHERE owner_id = $2 AND account_key = 1000
                RETURNING owner_id
            )
            INSERT INTO {_schema}.plex_vault_log (account_id, timestamp_ms, amount, resulting_balance)
            SELECT $3, $4, $5, $6 FROM credit RETURNING id
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = checked(actorBalance + amount) }, new() { Value = actor },
                new() { Value = accountId }, new() { Value = timestampMs },
                new() { Value = amount }, new() { Value = balance },
            },
        };
        var id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        return new PlexVaultEntry(id, timestampMs, amount, balance);
    }

    public async Task RecordPlexInvoiceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long accountId, long entryId,
        PlexInvoice invoice, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {_schema}.plex_vault_log
            SET invoice_id = $3, invoice_category = $4, invoice_summary = $5, invoice_character = $6,
                invoice_quantity = $7, invoice_name = $8, invoice_duration_seconds = $9, invoice_other_character = $10
            WHERE account_id = $1 AND id = $2 AND invoice_id IS NULL
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = accountId }, new() { Value = entryId }, new() { Value = invoice.Id },
                new() { Value = invoice.CategoryMessageId }, new() { Value = invoice.SummaryMessageId },
                new() { Value = invoice.CharacterId },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint, Value = (object?)invoice.Quantity ?? DBNull.Value },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)invoice.Name ?? DBNull.Value },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint, Value = (object?)invoice.DurationSeconds ?? DBNull.Value },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint, Value = (object?)invoice.OtherCharacterId ?? DBNull.Value },
            },
        };
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("The PLEX invoice ledger entry is missing or already classified.");
    }

    public async Task<(string Arguments, long EntryId, long ItemId)?> ReadPlexInventoryTransferAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long accountId, long sessionId, long callId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT inventory_arguments, id, inventory_item_id FROM {_schema}.plex_vault_log
            WHERE account_id = $1 AND inventory_session_id = $2 AND inventory_call_id = $3
            """, connection, transaction)
        {
            Parameters = { new() { Value = accountId }, new() { Value = sessionId }, new() { Value = callId } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)) : null;
    }

    public async Task RecordPlexInventoryTransferAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long entryId, long sessionId, long callId,
        string arguments, long itemId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {_schema}.plex_vault_log
            SET inventory_session_id = $2, inventory_call_id = $3, inventory_arguments = $4, inventory_item_id = $5
            WHERE id = $1
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = entryId }, new() { Value = sessionId }, new() { Value = callId },
                new() { Value = arguments }, new() { Value = itemId },
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(string Arguments, long EntryId, long ItemId)?> ReadPlexWithdrawalAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long accountId, string request, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT inventory_arguments, id, withdrawal_item_id FROM {_schema}.plex_vault_log
            WHERE account_id = $1 AND withdrawal_request = $2
            """, connection, transaction)
        {
            Parameters = { new() { Value = accountId }, new() { Value = request } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)) : null;
    }

    public async Task SavePlexWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long accountId, long entryId, string request, string arguments, long itemId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {_schema}.plex_vault_log SET withdrawal_request = $3, withdrawal_item_id = $4, inventory_arguments = $5
            WHERE account_id = $1 AND id = $2
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = accountId }, new() { Value = entryId }, new() { Value = request },
                new() { Value = itemId }, new() { Value = arguments },
            },
        };
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("The PLEX withdrawal ledger entry is missing.");
    }

    public async Task<IReadOnlyList<long>> ReadPlexLogIdsAsync(long accountId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"SELECT id FROM {_schema}.plex_vault_log WHERE account_id = $1 ORDER BY id DESC");
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>();
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public async Task<PlexVaultEntry?> ReadPlexLogAsync(long accountId, long id, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"SELECT timestamp_ms, amount, resulting_balance, invoice_id, invoice_category, invoice_summary, invoice_character, invoice_quantity, invoice_name, invoice_duration_seconds, invoice_other_character FROM {_schema}.plex_vault_log WHERE account_id = $1 AND id = $2");
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PlexVaultEntry(id, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                reader.IsDBNull(3) ? null : new PlexInvoice(reader.GetGuid(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt64(6),
                    reader.IsDBNull(7) ? null : reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetInt64(9), reader.IsDBNull(10) ? null : reader.GetInt64(10)))
            : null;
    }

    public async Task<PlexVaultStatistics> ReadPlexStatisticsAsync(long accountId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"""
            SELECT min(timestamp_ms), COALESCE(sum(amount) FILTER (WHERE amount > 0), 0)::bigint,
                   COALESCE(-(sum(amount) FILTER (WHERE amount < 0)), 0)::bigint, count(*)
            FROM {_schema}.plex_vault_log WHERE account_id = $1
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new PlexVaultStatistics(reader.IsDBNull(0) ? null : reader.GetInt64(0),
            reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    public async Task<IReadOnlyList<PlexVaultCategoryStatistics>> ReadPlexCategoryStatisticsAsync(
        long accountId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"""
            SELECT invoice_category, COALESCE(sum(amount) FILTER (WHERE amount > 0), 0)::bigint,
                   COALESCE(-(sum(amount) FILTER (WHERE amount < 0)), 0)::bigint, count(*), min(timestamp_ms)
            FROM {_schema}.plex_vault_log WHERE account_id = $1
            GROUP BY invoice_category ORDER BY invoice_category NULLS FIRST
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<PlexVaultCategoryStatistics>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new PlexVaultCategoryStatistics(reader.IsDBNull(0) ? null : reader.GetInt32(0),
                reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
        return result;
    }

    private static long SumPlex(IReadOnlyDictionary<long, long> balances) =>
        balances.Values.Aggregate(0L, (sum, balance) => checked(sum + balance));
}
