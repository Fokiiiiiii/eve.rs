using System.Text.Json;
using Eve.Data;
using Eve.Wallet;
using Npgsql;
using NpgsqlTypes;

namespace Eve.Npc;

/// <summary>
/// The bounties that are earned and not yet paid, kept in PostgreSQL so that a restart loses none (the reference keeps them in a file and a durable scheduler
/// that it reconciles at start): a kill is added to the killer's bucket, and a bucket that has come due is paid into the character's wallet in the same
/// transaction that deletes it, with a journal entry under a key of its own, so that it is paid exactly once however it is interrupted. A bucket that cannot be
/// paid (no wallet, the balance ceiling) stays and is tried again at the next payout.
/// </summary>
public sealed class PgBountyStore
{
    public const string DefaultSchema = "npc";

    private readonly NpgsqlDataSource _source;
    private readonly WalletTransactions _wallet;
    private readonly string _schema;
    private readonly Action<string>? _log;
    private readonly Func<long, CancellationToken, Task<BountyTaxTerms?>>? _taxTerms;

    /// <param name="taxTerms">The corporation and tax rate of a character at payout; null (or no corporation) pays the whole bounty.</param>
    public PgBountyStore(NpgsqlDataSource source, WalletTransactions wallet, string schema = DefaultSchema, Action<string>? log = null,
        Func<long, CancellationToken, Task<BountyTaxTerms?>>? taxTerms = null)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _wallet = wallet;
        _schema = schema;
        _log = log;
        _taxTerms = taxTerms;
    }

    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(PgBountyStore).Assembly, "Migrations");

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    public async Task<long> ReservePlacementAsync(string owner, int system, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command("INSERT INTO {schema}.placed_npcs (owner_key, solar_system_id) VALUES ($1, $2) RETURNING ship_id", connection, null, owner, system);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    public async Task<IReadOnlyList<(long Ship, int System)>> PlacementsAsync(CancellationToken token, string? owner = null)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command("SELECT ship_id, solar_system_id FROM {schema}.placed_npcs WHERE $1::text IS NULL OR owner_key = $1",
            connection, null, (object?)owner ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<(long, int)>();
        while (await reader.ReadAsync(token))
            result.Add((reader.GetInt64(0), reader.GetInt32(1)));
        return result;
    }

    public async Task<int?> PlacementSystemAsync(string mod, long ship, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command("SELECT solar_system_id FROM {schema}.placed_npcs WHERE owner_key = $1 AND ship_id = $2", connection, null, mod, ship);
        return await command.ExecuteScalarAsync(token) as int?;
    }

    public async Task ForgetPlacementAsync(long ship, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command("DELETE FROM {schema}.placed_npcs WHERE ship_id = $1", connection, null, ship);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<long> NextNpcShipIdAsync(CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT nextval('{_schema}.npc_ship_id_seq')");
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<long>> ReserveNpcShipIdsAsync(int count, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand($"SELECT nextval('{_schema}.npc_ship_id_seq') FROM generate_series(1, $1)");
        command.Parameters.AddWithValue(count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>(count);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    private NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction, params object[] values)
    {
        var command = new NpgsqlCommand(sql.Replace("{schema}", _schema), connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
        return command;
    }

    private static BountyBucket ReadBucket(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetDecimal(5), reader.GetInt32(6),
        (JsonSerializer.Deserialize<Dictionary<string, int>>(reader.GetString(7)) ?? []).ToDictionary(pair => int.Parse(pair.Key, System.Globalization.CultureInfo.InvariantCulture), pair => pair.Value),
        reader.GetFieldValue<long[]>(8), reader.IsDBNull(9) ? null : JsonSerializer.Deserialize<BountyTaxSplit>(reader.GetString(9)));

    private const string Columns = "key, character_id, solar_system_id, payout_at_ms, payout_time, amount, kills, npc_types::text, source_references, tax_split::text";

    /// <summary>
    /// Adds a kill to the killer's bucket (<c>recordNpcBountyKill</c>): the bucket of the solar system that comes due first, a new one a window from now when
    /// there is none. A victim that is in a bucket already is not counted again.
    /// </summary>
    public async Task<BountyAdded> RecordAsync(
        BountyKill kill, long nowMs, CancellationToken cancellationToken = default, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? inTransaction = null)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var added = await RecordInTransactionAsync(connection, transaction, kill, nowMs, cancellationToken, inTransaction);
        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    public async Task<BountyAdded> RecordInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, BountyKill kill, long nowMs, CancellationToken cancellationToken,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? inTransaction)
    {
        if (kill.ReceiptShipId > 0 && await AlreadyRecordedAsync(connection, transaction, kill.ReceiptShipId, cancellationToken) is { } payoutTime)
            return new BountyAdded(kill.EnemyTypeId, kill.Amount, payoutTime, kill.IsModified, AlreadyRecorded: true);

        var added = await RecordRecipientAsync(connection, transaction, kill, nowMs, cancellationToken);
        await CompleteKillAsync(connection, transaction, kill.ReceiptShipId, added.PayoutTime, cancellationToken, inTransaction);
        return added;
    }

    public async Task<IReadOnlyList<BountyAdded>> RecordSharesAsync(IReadOnlyList<BountyKill> shares, long nowMs,
        CancellationToken cancellationToken, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task> inTransaction)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var added = await RecordSharesInTransactionAsync(connection, transaction, shares, nowMs, cancellationToken, inTransaction);
        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    /// <summary>Records every recipient and the system share under one receipt for the victim.</summary>
    public async Task<IReadOnlyList<BountyAdded>> RecordSharesInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<BountyKill> shares, long nowMs,
        CancellationToken cancellationToken, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task> inTransaction)
    {
        if (shares.Count == 0) return [];
        var victim = shares[0].ReceiptShipId;
        if (victim > 0 && await AlreadyRecordedAsync(connection, transaction, victim, cancellationToken) is not null)
            return [];

        var added = new BountyAdded[shares.Count];
        // Concurrent kills can share recipients. Lock their buckets in the same order in every transaction.
        foreach (var (kill, index) in shares.Select((kill, index) => (kill, index)).OrderBy(row => row.kill.CharacterId))
            added[index] = await RecordRecipientAsync(connection, transaction, kill, nowMs, cancellationToken, secondaryFleetRecipient: index != 0);
        await CompleteKillAsync(connection, transaction, victim, added[0].PayoutTime, cancellationToken, inTransaction);
        return added;
    }

    private async Task<BountyAdded> RecordRecipientAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, BountyKill kill, long nowMs, CancellationToken cancellationToken,
        bool secondaryFleetRecipient = false)
    {
        // one character's kills are recorded one at a time, so that two of them do not make two buckets of one window
        await using (var gate = Command("SELECT pg_advisory_xact_lock($1)", connection, transaction, kill.CharacterId))
        {
            await gate.ExecuteNonQueryAsync(cancellationToken);
        }
        var pending = new List<long>();
        await using (var windows = Command("SELECT payout_at_ms FROM {schema}.pending_bounties WHERE character_id = $1", connection, transaction, kill.CharacterId))
        await using (var reader = await windows.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                pending.Add(reader.GetInt64(0));
            }
        }
        var empty = NpcBounty.Empty(kill.CharacterId, kill.SolarSystemId, NpcBounty.PayoutAt(pending, nowMs));
        BountyBucket? existing = null;
        await using (var find = Command($"SELECT {Columns} FROM {{schema}}.pending_bounties WHERE key = $1 FOR UPDATE", connection, transaction, empty.Key))
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                existing = ReadBucket(reader);
            }
        }
        var bucket = NpcBounty.Add(existing ?? empty, kill);
        await using (var save = Command(
            """
            INSERT INTO {schema}.pending_bounties AS pending
                (key, character_id, solar_system_id, payout_at_ms, payout_time, amount, kills, npc_types, source_references, secondary_fleet_kills)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
            ON CONFLICT (key) DO UPDATE SET amount = EXCLUDED.amount, kills = EXCLUDED.kills, npc_types = EXCLUDED.npc_types,
                source_references = EXCLUDED.source_references, tax_split = NULL,
                secondary_fleet_kills = pending.secondary_fleet_kills + EXCLUDED.secondary_fleet_kills
            """,
            connection, transaction, bucket.Key, bucket.CharacterId, bucket.SolarSystemId, bucket.PayoutAtMs, bucket.PayoutTime, bucket.Amount, bucket.Kills,
            JsonSerializer.Serialize(bucket.NpcTypes), bucket.SourceReferences.ToArray(), secondaryFleetRecipient ? 1 : 0))
        {
            save.Parameters[7].NpgsqlDbType = NpgsqlDbType.Jsonb;
            await save.ExecuteNonQueryAsync(cancellationToken);
        }
        return new BountyAdded(kill.EnemyTypeId, kill.Amount, bucket.PayoutTime, kill.IsModified, AlreadyRecorded: false);
    }

    private async Task CompleteKillAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long victimShipId,
        long payoutTime, CancellationToken cancellationToken, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? inTransaction)
    {
        if (victimShipId > 0)
        {
            await using var source = Command("UPDATE {schema}.bounty_kill_sources SET payout_time = $2 WHERE victim_ship_id = $1", connection, transaction, victimShipId, payoutTime);
            await source.ExecuteNonQueryAsync(cancellationToken);
        }
        // what belongs with this kill (the ESS share of it) commits or fails with the bucket, never one without the other
        if (inTransaction is not null)
        {
            await inTransaction(connection, transaction, cancellationToken);
        }
    }

    /// <summary>Commits an ESS-only kill and its dynamic bounty input once, without creating a zero-value pilot bucket.</summary>
    public async Task<bool> RecordWithoutPilotShareAsync(
        long victimShipId, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task> inTransaction, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var recorded = await RecordWithoutPilotShareInTransactionAsync(connection, transaction, victimShipId, inTransaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return recorded;
    }

    public async Task<bool> RecordWithoutPilotShareInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long victimShipId,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task> inTransaction, CancellationToken cancellationToken)
    {
        if (victimShipId > 0 && await AlreadyRecordedAsync(connection, transaction, victimShipId, cancellationToken) is not null)
            return false;
        await inTransaction(connection, transaction, cancellationToken);
        return true;
    }

    private async Task<long?> AlreadyRecordedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long victimShipId, CancellationToken cancellationToken)
    {
        await using var reserve = Command(
            "INSERT INTO {schema}.bounty_kill_sources (victim_ship_id, payout_time) VALUES ($1, 0) ON CONFLICT (victim_ship_id) DO NOTHING RETURNING payout_time",
            connection, transaction, victimShipId);
        if (await reserve.ExecuteScalarAsync(cancellationToken) is long)
            return null;
        await using var seen = Command("SELECT payout_time FROM {schema}.bounty_kill_sources WHERE victim_ship_id = $1", connection, transaction, victimShipId);
        return await seen.ExecuteScalarAsync(cancellationToken) is long payoutTime ? payoutTime : null;
    }

    /// <summary>Every bucket that is waiting, soonest first.</summary>
    public async Task<IReadOnlyList<BountyBucket>> PendingAsync(CancellationToken cancellationToken = default) => await ListAsync(null, cancellationToken);

    public async Task<IReadOnlyDictionary<int, long>> PendingKillsBySystemAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            "SELECT solar_system_id, SUM(GREATEST(kills - secondary_fleet_kills, 0)) FROM {schema}.pending_bounties GROUP BY solar_system_id",
            connection, null);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var kills = new Dictionary<int, long>();
        while (await reader.ReadAsync(cancellationToken))
            kills.Add(reader.GetInt32(0), reader.GetInt64(1));
        return kills;
    }

    /// <summary>The buckets whose time has come at <paramref name="nowMs"/>, soonest first.</summary>
    public async Task<IReadOnlyList<BountyBucket>> DueAsync(long nowMs, CancellationToken cancellationToken = default) => await ListAsync(nowMs, cancellationToken);

    private async Task<IReadOnlyList<BountyBucket>> ListAsync(long? dueAtMs, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = dueAtMs is { } now
            ? Command($"SELECT {Columns} FROM {{schema}}.pending_bounties WHERE payout_at_ms <= $1 ORDER BY payout_at_ms, key", connection, null, now)
            : Command($"SELECT {Columns} FROM {{schema}}.pending_bounties ORDER BY payout_at_ms, key", connection, null);
        var buckets = new List<BountyBucket>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            buckets.Add(ReadBucket(reader));
        }
        return buckets;
    }

    /// <summary>Persists the first attempt's tax terms before wallet changes; null when the bucket is gone or another payer holds it.</summary>
    private async Task<BountyBucket?> LockTaxSplitAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        BountyBucket? bucket = null;
        await using (var find = Command($"SELECT {Columns} FROM {{schema}}.pending_bounties WHERE key = $1 FOR UPDATE SKIP LOCKED", connection, transaction, key))
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                bucket = ReadBucket(reader);
            }
        }
        if (bucket is null)
        {
            return null;
        }
        if (bucket.TaxSplit is null)
        {
            var terms = _taxTerms is null ? null : await _taxTerms(bucket.CharacterId, cancellationToken);
            var split = NpcBounty.SplitOf(bucket.Amount, terms);
            await using var save = Command("UPDATE {schema}.pending_bounties SET tax_split = $2 WHERE key = $1", connection, transaction, key,
                JsonSerializer.Serialize(split));
            save.Parameters[1].NpgsqlDbType = NpgsqlDbType.Jsonb;
            await save.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return bucket with { TaxSplit = split };
        }
        await transaction.CommitAsync(cancellationToken);
        return bucket;
    }

    /// <summary>
    /// Pays one bucket into the wallet of its character and deletes it, in one transaction (<c>payoutBucket</c>); null when it is gone or another payout has it.
    /// A bucket that cannot be paid raises what the wallet raised (<see cref="WalletNotFoundException"/>, <see cref="MoneyLimitException"/>) and stays.
    /// </summary>
    public async Task<BountyPaid?> PayAsync(string key, long nowMs, CancellationToken cancellationToken = default)
    {
        if (await LockTaxSplitAsync(key, cancellationToken) is null)
        {
            return null;
        }
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        BountyBucket? bucket = null;
        await using (var find = Command($"SELECT {Columns} FROM {{schema}}.pending_bounties WHERE key = $1 FOR UPDATE SKIP LOCKED", connection, transaction, key))
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                bucket = ReadBucket(reader);
            }
        }
        if (bucket is null)
        {
            return null;
        }
        // The tax split was committed before wallet writes, so it remains unchanged when this transaction fails.
        if (bucket.TaxSplit is not { } split || split.Gross != bucket.Amount)
        {
            return null;
        }
        var corporationId = split.CorporationId ?? 0;
        decimal balance;
        var pilotChanged = false;
        if (split.Net > 0)
        {
            var adjustment = await _wallet.AdjustWithReceiptAsync(
                connection, transaction, bucket.CharacterId, split.Net, bucket.CharacterId, NpcBounty.RefType(bucket.Kills),
                split.Tax > 0 ? NpcBounty.DescriptionWithTax(bucket, corporationId, split.Tax) : NpcBounty.Description(bucket), nowMs,
                NpcBounty.OperationKey(bucket.Key), cancellationToken,
                referenceId: bucket.Kills > 1 ? bucket.SolarSystemId : null);
            balance = adjustment.Balance;
            pilotChanged = !adjustment.Replayed;
        }
        else
        {
            balance = (await _wallet.LockBalancesAsync(connection, transaction, [new WalletAccount(bucket.CharacterId)], cancellationToken))[new WalletAccount(bucket.CharacterId)];
        }
        WalletSettlement? corporationSettlement = null;
        if (split.Credit)
        {
            corporationSettlement = await _wallet.AdjustAsync(
                connection, transaction, new WalletAccount(corporationId), split.Tax, bucket.CharacterId, NpcBounty.CorporationTaxRefType,
                "Corporation tax on pirate bounties", nowMs, NpcBounty.OperationKey(bucket.Key) + ":corp-tax",
                NpcBounty.OperationKey(bucket.Key) + ":corp-tax", cancellationToken);
        }
        await using (var delete = Command("DELETE FROM {schema}.pending_bounties WHERE key = $1", connection, transaction, bucket.Key))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (pilotChanged)
            _wallet.AnnounceCommitted(new(bucket.CharacterId, 1000, balance));
        _wallet.AnnounceSettlements(corporationSettlement);
        return new BountyPaid(bucket.CharacterId, bucket.Amount, bucket.Kills, balance, bucket.Key);
    }

    /// <summary>Pays every bucket that is due at <paramref name="nowMs"/>; one that cannot be paid is logged and left for the next time, and does not hold up the others.</summary>
    public async Task<IReadOnlyList<BountyPaid>> PayDueAsync(long nowMs, CancellationToken cancellationToken = default)
    {
        var paid = new List<BountyPaid>();
        foreach (var bucket in await DueAsync(nowMs, cancellationToken))
        {
            try
            {
                if (await PayAsync(bucket.Key, nowMs, cancellationToken) is { } payment)
                {
                    paid.Add(payment);
                }
            }
            catch (Exception error) when (error is WalletNotFoundException or MoneyLimitException or NpgsqlException or WalletOperationConflictException)
            {
                _log?.Invoke($"the bounty {bucket.Key} of {bucket.Amount} could not be paid and stays: {error.Message}");
            }
        }
        return paid;
    }
}
