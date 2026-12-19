using Npgsql;

namespace Eve.Wallet;

public sealed class InsufficientFundsException : Exception
{
    public long OwnerId { get; }
    public decimal? AvailableBalance { get; }

    public InsufficientFundsException(long ownerId) : this(ownerId, null) { }

    public InsufficientFundsException(long ownerId, decimal? availableBalance)
        : base($"wallet {ownerId} has insufficient funds")
    {
        OwnerId = ownerId;
        AvailableBalance = availableBalance;
    }
}
public sealed class WalletNotFoundException(long ownerId) : Exception($"wallet {ownerId} does not exist");
public sealed class WalletOperationConflictException(string key) : Exception($"wallet operation {key} has different terms");

public sealed record JournalEntry(long Id, long OwnerId, long CounterpartyId, int RefTypeId, decimal Amount,
    decimal Balance, string Reason, long TimeMs, string OperationKey, int AccountKey = 1000, long? ReferenceId = null, int? ReferenceType = null);

/// <summary>Settles ISK and its append-only journal in the caller's transaction. PLEX is never changed.</summary>
public sealed partial class WalletTransactions
{
    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public WalletTransactions(NpgsqlDataSource source, string schema = PgWalletStore.DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
    }

    /// <summary>A caller invokes this hook only after its transaction committed successfully.</summary>
    public event Action<WalletBalanceChange>? BalanceCommitted;
    public void AnnounceCommitted(WalletBalanceChange change) => BalanceCommitted?.Invoke(change);

    /// <summary>Transfer ISK and return both balances in the caller's transaction.</summary>
    public async Task<(decimal FromBalance, decimal ToBalance)> TransferAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long from, long to,
        decimal amount, int refTypeId, string reason, long timeMs, string operationKey, CancellationToken cancellationToken = default,
        string? receiverReason = null)
    {
        if (amount <= 0 || decimal.Round(amount, 2) != amount)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "an ISK amount must be positive whole cents");
        }
        if (from == to)
        {
            throw new ArgumentException("a transfer needs two different wallets", nameof(to));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        ArgumentNullException.ThrowIfNull(reason);
        var creditReason = receiverReason ?? reason;
        var balances = new Dictionary<long, decimal>();
        await using (var command = new NpgsqlCommand(
            $"SELECT owner_id, isk FROM {_schema}.balances WHERE owner_id = ANY($1) AND account_key = 1000 ORDER BY owner_id FOR UPDATE", connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = new[] { from, to } });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                balances[reader.GetInt64(0)] = reader.GetDecimal(1);
            }
        }
        foreach (var owner in new[] { from, to })
        {
            if (!balances.ContainsKey(owner))
            {
                throw new WalletNotFoundException(owner);
            }
        }
        var debit = await FindAsync(connection, transaction, from, operationKey, cancellationToken);
        var credit = await FindAsync(connection, transaction, to, operationKey, cancellationToken);
        if (debit is not null || credit is not null)
        {
            if (debit is null || credit is null || debit.CounterpartyId != to || credit.CounterpartyId != from
                || debit.Amount != -amount || credit.Amount != amount || debit.RefTypeId != refTypeId || credit.RefTypeId != refTypeId
                || debit.Reason != reason || credit.Reason != creditReason)
            {
                throw new WalletOperationConflictException(operationKey);
            }
            return (balances[from], balances[to]);
        }
        if (balances[from] < amount)
        {
            throw new InsufficientFundsException(from, balances[from]);
        }
        if (amount > WalletLimits.MaximumIsk - balances[to]) throw new MoneyLimitException();
        var fromBalance = await ApplyAsync(connection, transaction, from, to, -amount, refTypeId, reason, timeMs, operationKey, cancellationToken);
        var toBalance = await ApplyAsync(connection, transaction, to, from, amount, refTypeId, creditReason, timeMs, operationKey, cancellationToken);
        return (fromBalance, toBalance);
    }

    /// <summary>Settle two opposing transfers against the final balances while journaling each offered amount.</summary>
    public async Task<(decimal FirstBalance, decimal SecondBalance)> TransferOpposingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long first, long second,
        decimal firstAmount, decimal secondAmount, int refTypeId, string firstReason, string secondReason,
        long timeMs, string firstOperationKey, string secondOperationKey, CancellationToken cancellationToken = default)
    {
        if (firstAmount <= 0 || decimal.Round(firstAmount, 2) != firstAmount)
            throw new ArgumentOutOfRangeException(nameof(firstAmount), "opposing ISK amounts must be positive whole cents");
        if (secondAmount <= 0 || decimal.Round(secondAmount, 2) != secondAmount)
            throw new ArgumentOutOfRangeException(nameof(secondAmount), "opposing ISK amounts must be positive whole cents");
        if (first == second) throw new ArgumentException("opposing transfers need two different wallets", nameof(second));
        ArgumentException.ThrowIfNullOrWhiteSpace(firstOperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(secondOperationKey);
        ArgumentNullException.ThrowIfNull(firstReason);
        ArgumentNullException.ThrowIfNull(secondReason);
        if (firstOperationKey == secondOperationKey)
            throw new ArgumentException("opposing transfers need different operation keys", nameof(secondOperationKey));

        var balances = new Dictionary<long, decimal>(2);
        await using (var command = new NpgsqlCommand(
            $"SELECT owner_id, isk FROM {_schema}.balances WHERE owner_id = ANY($1) AND account_key = 1000 ORDER BY owner_id FOR UPDATE", connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = new[] { first, second } });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                balances[reader.GetInt64(0)] = reader.GetDecimal(1);
        }
        foreach (var owner in new[] { first, second })
        {
            if (!balances.ContainsKey(owner)) throw new WalletNotFoundException(owner);
        }

        var firstDebit = await FindAsync(connection, transaction, first, firstOperationKey, cancellationToken);
        var firstCredit = await FindAsync(connection, transaction, second, firstOperationKey, cancellationToken);
        var secondDebit = await FindAsync(connection, transaction, second, secondOperationKey, cancellationToken);
        var secondCredit = await FindAsync(connection, transaction, first, secondOperationKey, cancellationToken);
        if (firstDebit is not null || firstCredit is not null || secondDebit is not null || secondCredit is not null)
        {
            static bool Matches(JournalEntry? entry, long counterparty, decimal amount, int refType, string reason) =>
                entry is not null && entry.CounterpartyId == counterparty && entry.Amount == amount &&
                entry.RefTypeId == refType && entry.Reason == reason;
            if (!Matches(firstDebit, second, -firstAmount, refTypeId, firstReason) ||
                !Matches(firstCredit, first, firstAmount, refTypeId, secondReason) ||
                !Matches(secondDebit, first, -secondAmount, refTypeId, secondReason) ||
                !Matches(secondCredit, second, secondAmount, refTypeId, firstReason))
                throw new WalletOperationConflictException(firstOperationKey);
            return (balances[first], balances[second]);
        }

        if (balances[first] < firstAmount) throw new InsufficientFundsException(first, balances[first]);
        if (balances[second] < secondAmount) throw new InsufficientFundsException(second, balances[second]);
        var firstFinal = balances[first] - firstAmount + secondAmount;
        var secondFinal = balances[second] - secondAmount + firstAmount;
        if (firstFinal > WalletLimits.MaximumIsk || secondFinal > WalletLimits.MaximumIsk) throw new MoneyLimitException();

        await ApplyAsync(connection, transaction, first, second, -firstAmount, refTypeId, firstReason, timeMs,
            firstOperationKey, cancellationToken);
        await ApplyAsync(connection, transaction, second, first, -secondAmount, refTypeId, secondReason, timeMs,
            secondOperationKey, cancellationToken);
        var secondBalance = await ApplyAsync(connection, transaction, second, first, firstAmount, refTypeId, secondReason, timeMs,
            firstOperationKey, cancellationToken);
        var firstBalance = await ApplyAsync(connection, transaction, first, second, secondAmount, refTypeId, firstReason, timeMs,
            secondOperationKey, cancellationToken);
        return (firstBalance, secondBalance);
    }

    /// <summary>Commit an account-to-account transfer and return its journal receipt.</summary>
    public async Task<WalletSettlement> TransferAndCommitAsync(
        WalletAccount from, WalletAccount to, decimal amount, int refTypeId, string reason,
        long timeMs, string operationKey, string reference, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var settlement = await TransferAsync(connection, transaction, from, to, amount, refTypeId, reason,
            timeMs, operationKey, reference, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return settlement;
    }

    public async Task EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long owner, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"INSERT INTO {_schema}.balances(owner_id,account_key,isk,plex) SELECT $1,key,0,0 FROM generate_series(1000,1006) key ON CONFLICT DO NOTHING", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = owner });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Journal a mint, burn, escrow reservation or refund in the same transaction as its owning operation.</summary>
    public async Task<decimal> AdjustAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long owner,
        decimal delta, long counterparty, int refTypeId, string reason, long timeMs, string operationKey, CancellationToken cancellationToken = default,
        long? referenceId = null, int? referenceType = null) =>
        (await AdjustWithReceiptAsync(connection, transaction, owner, delta, counterparty, refTypeId, reason, timeMs, operationKey,
            cancellationToken, referenceId, referenceType)).Balance;

    public async Task<(decimal Balance, bool Replayed)> AdjustWithReceiptAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long owner,
        decimal delta, long counterparty, int refTypeId, string reason, long timeMs, string operationKey, CancellationToken cancellationToken = default,
        long? referenceId = null, int? referenceType = null)
    {
        if (delta == 0 || decimal.Round(delta, 2) != delta)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), "an ISK change must be nonzero whole cents");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        ArgumentNullException.ThrowIfNull(reason);
        await using var command = new NpgsqlCommand($"SELECT isk FROM {_schema}.balances WHERE owner_id = $1 AND account_key = 1000 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = owner } },
        };
        var balance = await command.ExecuteScalarAsync(cancellationToken);
        if (balance is not decimal isk)
        {
            throw new WalletNotFoundException(owner);
        }
        var previous = await FindAsync(connection, transaction, owner, operationKey, cancellationToken);
        if (previous is not null)
        {
            if (previous.Amount != delta || previous.CounterpartyId != counterparty || previous.RefTypeId != refTypeId || previous.Reason != reason
                || previous.ReferenceId != referenceId || previous.ReferenceType != referenceType)
            {
                throw new WalletOperationConflictException(operationKey);
            }
            return (previous.Balance, true);
        }
        if (isk + delta < 0)
        {
            throw new InsufficientFundsException(owner, isk);
        }
        if (delta > WalletLimits.MaximumIsk - isk) throw new MoneyLimitException();
        return (await ApplyAsync(connection, transaction, owner, counterparty, delta, refTypeId, reason, timeMs, operationKey, cancellationToken, referenceId, referenceType), false);
    }

    public async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<long> owners,
        CancellationToken cancellationToken = default)
    {
        var ids = owners.Distinct().Order().ToArray();
        await using var command = new NpgsqlCommand($"SELECT owner_id FROM {_schema}.balances WHERE owner_id = ANY($1) AND account_key = 1000 ORDER BY owner_id FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = ids } },
        };
        var found = new HashSet<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetInt64(0));
        }
        foreach (var owner in ids)
        {
            if (!found.Contains(owner))
            {
                throw new WalletNotFoundException(owner);
            }
        }
    }

    private async Task<decimal> ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long owner, long other,
        decimal amount, int refTypeId, string reason, long timeMs, string key, CancellationToken cancellationToken,
        long? referenceId = null, int? referenceType = null)
    {
        // The caller holds the target wallet row. Each balance update and its journal row are one SQL statement.
        await using var command = new NpgsqlCommand($"""
            WITH changed AS (
                UPDATE {_schema}.balances SET isk = isk + $2
                WHERE owner_id = $1 AND account_key = 1000
                RETURNING isk
            )
            INSERT INTO {_schema}.journal (owner_id, counterparty_id, ref_type_id, amount, balance, reason, time_ms, operation_key, reference_id, reference_type)
            SELECT $1, $3, $4, $2, isk, $5, $6, $7, $8, $9 FROM changed RETURNING balance
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = owner }, new() { Value = amount }, new() { Value = other }, new() { Value = refTypeId },
                new() { Value = reason }, new() { Value = timeMs }, new() { Value = key },
                new() { Value = (object?)referenceId ?? DBNull.Value }, new() { Value = (object?)referenceType ?? DBNull.Value },
            },
        };
        return (decimal)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<JournalEntry?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long owner, string key, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT id, owner_id, counterparty_id, ref_type_id, amount, balance, reason, time_ms, operation_key, account_key, reference_id, reference_type FROM {_schema}.journal WHERE owner_id = $1 AND account_key = 1000 AND operation_key = $2",
            connection, transaction)
        {
            Parameters = { new() { Value = owner }, new() { Value = key } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static JournalEntry Read(NpgsqlDataReader reader) => new(reader.GetInt64(0), reader.GetInt64(1),
        reader.GetInt64(2), reader.GetInt32(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetString(6),
        reader.GetInt64(7), reader.GetString(8),reader.GetInt32(9),reader.IsDBNull(10) ? null : reader.GetInt64(10),reader.IsDBNull(11) ? null : reader.GetInt32(11));

    public async Task<IReadOnlyList<JournalEntry>> JournalForAccountAsync(long ownerId, int accountKey,
        long? beforeId = null, int? limit = 1000, CancellationToken cancellationToken = default,
        long? fromTimeMs = null, long? untilTimeMs = null)
    {
        if (accountKey is < 1000 or > 1006)
            throw new ArgumentOutOfRangeException(nameof(accountKey));
        if (limit is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(limit));
        if (fromTimeMs is { } from && untilTimeMs is { } until && from >= until)
            throw new ArgumentOutOfRangeException(nameof(untilTimeMs));

        var parameters = new List<NpgsqlParameter>
        {
            new() { Value = ownerId },
            new() { Value = accountKey },
            new() { Value = beforeId ?? long.MaxValue },
        };
        var timeRange = "";
        var nextParameter = 4;
        if (fromTimeMs is { } start)
        {
            timeRange += $" AND time_ms >= ${nextParameter++}";
            parameters.Add(new NpgsqlParameter { Value = start });
        }
        if (untilTimeMs is { } end)
        {
            timeRange += $" AND time_ms < ${nextParameter++}";
            parameters.Add(new NpgsqlParameter { Value = end });
        }
        var limitClause = limit is null ? "" : $" LIMIT ${nextParameter}";
        if (limit is { } rowLimit)
            parameters.Add(new NpgsqlParameter { Value = rowLimit });
        await using var command = _source.CreateCommand(
            $"SELECT id, owner_id, counterparty_id, ref_type_id, amount, balance, reason, time_ms, operation_key, account_key, reference_id, reference_type FROM {_schema}.journal WHERE owner_id = $1 AND account_key = $2 AND id < $3{timeRange} ORDER BY id DESC{limitClause}");
        foreach (var parameter in parameters)
            command.Parameters.Add(parameter);
        var entries = new List<JournalEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            entries.Add(Read(reader));
        return entries;
    }

    public Task<IReadOnlyList<JournalEntry>> JournalAsync(long ownerId, long? beforeId = null,
        int limit = 1000, CancellationToken cancellationToken = default) =>
        JournalForAccountAsync(ownerId, 1000, beforeId, limit, cancellationToken);
}
