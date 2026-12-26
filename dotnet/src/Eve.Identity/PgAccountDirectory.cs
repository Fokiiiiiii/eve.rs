using System.Reflection;
using System.Text.RegularExpressions;
using Eve.Data;
using Npgsql;

namespace Eve.Identity;

/// <summary>Accounts in PostgreSQL, in the module's own schema (<c>identity</c> unless told otherwise).</summary>
public sealed partial class PgAccountDirectory : IAccountDirectory, IAccountLookup, IAccountSubscriptions, ISsoAccountDirectory, ISsoIdentityLinker
{
    public const string DefaultSchema = "identity";

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex SchemaName();

    private readonly NpgsqlDataSource _source;
    private readonly AccountOptions _options;
    private readonly string _find;
    private readonly string _create;
    private readonly string _touch;
    private readonly string _info;

    public PgAccountDirectory(NpgsqlDataSource source, AccountOptions options, string schema = DefaultSchema)
    {
        if (!SchemaName().IsMatch(schema))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _options = options;
        Schema = schema;
        const string Columns = "id, password_hash, role, banned, country_code, ban_reason, ban_until";
        _find = $"SELECT {Columns} FROM {schema}.accounts WHERE user_name = $1";
        _create = $"INSERT INTO {schema}.accounts (user_name, password_hash, role, country_code, subscription_end_at) VALUES ($1, $2, $3, $4, $5) " +
                  $"ON CONFLICT (user_name) DO NOTHING RETURNING {Columns}";
        _info = $"SELECT id, user_name, created_at, subscription_end_at FROM {schema}.accounts WHERE id = $1";
        _touch = $"UPDATE {schema}.accounts SET last_login_at = now() WHERE id = $1";
    }

    public string Schema { get; }

    /// <summary>Adds role bits to an existing account (the operator's grant; nothing is taken away). False when no account has the name.</summary>
    public async Task<bool> GrantRolesAsync(string userName, long roles, CancellationToken cancellationToken = default) =>
        await GrantRolesAndGetIdAsync(userName, roles, cancellationToken) is not null;

    public async Task<int?> GrantRolesAndGetIdAsync(string userName, long roles, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"UPDATE {Schema}.accounts SET role = role | @roles WHERE user_name = @name RETURNING id", connection);
        command.Parameters.AddWithValue("roles", roles);
        command.Parameters.AddWithValue("name", userName);
        return await command.ExecuteScalarAsync(cancellationToken) is int id ? id : null;
    }

    /// <summary>The migrations of this module.</summary>
    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(PgAccountDirectory).Assembly, "Migrations");

    /// <summary>Creates the schema and brings it up to date.</summary>
    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private sealed record Row(int Id, byte[] Hash, long Role, string? Refusal, string CountryCode);

    private static string? ReadBan(NpgsqlDataReader reader, int flag) =>
        AccountBan.Refusal(reader.GetBoolean(flag), reader.IsDBNull(flag + 2) ? null : reader.GetString(flag + 2),
            reader.IsDBNull(flag + 3) ? null : reader.GetDateTime(flag + 3), DateTimeOffset.UtcNow);

    private static async Task<Row?> ReadRowAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new Row(reader.GetInt32(0), (byte[])reader[1], reader.GetInt64(2), ReadBan(reader, 3), reader.GetString(4))
            : null;
    }

    public async ValueTask<AccountInfo?> FindAsync(uint accountId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand(_info);
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new AccountInfo((uint)reader.GetInt32(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetFieldValue<DateTimeOffset>(3))
            : null;
    }

    // The character selection and the Omega readers are synchronous (a session change or a rule check cannot await); one
    // primary-key read is cheap, so they use the blocking ADO.NET calls of the same data source.
    public DateTimeOffset? SubscriptionEndsAt(uint accountId)
    {
        using var command = _source.CreateCommand($"SELECT subscription_end_at FROM {Schema}.accounts WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        using var reader = command.ExecuteReader();
        DateTimeOffset? endsAt = reader.Read() ? reader.GetFieldValue<DateTimeOffset>(0) : null;
        return endsAt;
    }

    /// <summary>Reads the current subscription and its latest recorded change, falling back to account creation time.</summary>
    public AccountSubscriptionState? SubscriptionState(uint accountId)
    {
        using var command = _source.CreateCommand(
            $"SELECT account.subscription_end_at, GREATEST(account.created_at, COALESCE(history.effective_at, account.created_at)) " +
            $"FROM {Schema}.accounts AS account " +
            $"LEFT JOIN LATERAL (SELECT effective_at FROM {Schema}.account_omega_training_history " +
            "WHERE account_id = account.id ORDER BY effective_at DESC LIMIT 1) AS history ON true " +
            "WHERE account.id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new AccountSubscriptionState(reader.GetFieldValue<DateTimeOffset>(0), reader.GetFieldValue<DateTimeOffset>(1))
            : null;
    }

    /// <summary>Sets a fixture/import's initial entitlement frame, with no claimed transition time.</summary>
    public void SetSubscriptionEndsAt(uint accountId, DateTimeOffset endsAt) =>
        SetInitialSubscriptionEndAsync(accountId, endsAt, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Changes subscription state at a known time and records that transition in the same account transaction.</summary>
    public void SetSubscriptionEndsAt(uint accountId, DateTimeOffset endsAt, DateTimeOffset effectiveAt) =>
        SetSubscriptionEndAtAsync(accountId, endsAt, effectiveAt, CancellationToken.None).GetAwaiter().GetResult();

    private async Task SetInitialSubscriptionEndAsync(uint accountId, DateTimeOffset endsAt, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await TryLockAccountAsync(connection, transaction, accountId, cancellationToken) is null)
            return;
        await using (var update = new NpgsqlCommand($"UPDATE {Schema}.accounts SET subscription_end_at = $2 WHERE id = $1", connection, transaction)
        {
            Parameters = { new() { Value = checked((int)accountId) }, new() { Value = endsAt.ToUniversalTime() } },
        })
            await update.ExecuteNonQueryAsync(cancellationToken);
        await using (var delete = new NpgsqlCommand($"DELETE FROM {Schema}.account_omega_training_history WHERE account_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = checked((int)accountId) } },
        })
            await delete.ExecuteNonQueryAsync(cancellationToken);
        await InsertSubscriptionHistoryFrameAsync(
            connection, transaction, accountId, DateTimeOffset.FromFileTime(0).ToUniversalTime(), endsAt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task SetSubscriptionEndAtAsync(
        uint accountId, DateTimeOffset endsAt, DateTimeOffset effectiveAt, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var previous = await TryLockAccountAsync(connection, transaction, accountId, cancellationToken);
        if (previous is null)
            return;
        if (previous.Value != endsAt)
        {
            await using (var update = new NpgsqlCommand($"UPDATE {Schema}.accounts SET subscription_end_at = $2 WHERE id = $1", connection, transaction)
            {
                Parameters = { new() { Value = checked((int)accountId) }, new() { Value = endsAt.ToUniversalTime() } },
            })
                await update.ExecuteNonQueryAsync(cancellationToken);
            await AppendSubscriptionHistoryAsync(
                connection, transaction, accountId, previous.Value, endsAt, effectiveAt, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>The Omega training intervals with the current expiry, read in one statement snapshot.</summary>
    public IReadOnlyList<(long FromFileTime, long ExpiryFileTime)> SubscriptionTrainingHistory(uint accountId)
    {
        using var command = _source.CreateCommand(
            $"SELECT history.effective_at, history.expiry_at, account.subscription_end_at " +
            $"FROM {Schema}.accounts AS account LEFT JOIN {Schema}.account_omega_training_history AS history " +
            "ON history.account_id = account.id WHERE account.id = $1 ORDER BY history.effective_at NULLS LAST");
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        using var reader = command.ExecuteReader();
        var result = new List<(long FromFileTime, long ExpiryFileTime)>();
        DateTimeOffset? currentExpiry = null;
        while (reader.Read())
        {
            currentExpiry = reader.GetFieldValue<DateTimeOffset>(2);
            if (!reader.IsDBNull(0))
            {
                result.Add((reader.GetFieldValue<DateTimeOffset>(0).ToFileTime(), reader.GetFieldValue<DateTimeOffset>(1).ToFileTime()));
            }
        }
        if (result.Count == 0 && currentExpiry is { } expiry)
            result.Add((0, expiry.ToFileTime()));
        return result;
    }

    /// <summary>The account's authoritative age gate state, or false for an unknown account.</summary>
    public async Task<bool> IsUnderageAsync(uint accountId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand($"SELECT underage FROM {Schema}.accounts WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is true;
    }

    /// <summary>Sets the account age gate state received from the account verification provider.</summary>
    public async Task<bool> SetUnderageAsync(uint accountId, bool underage, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"UPDATE {Schema}.accounts SET underage = $2 WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        command.Parameters.Add(new NpgsqlParameter { Value = underage });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>The account's stored end time, or null when the account does not exist.</summary>
    public async Task<DateTimeOffset?> SubscriptionEndsAtAsync(uint accountId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand($"SELECT subscription_end_at FROM {Schema}.accounts WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? reader.GetFieldValue<DateTimeOffset>(0) : null;
    }

    /// <summary>
    /// Extends the account's stored end time inside the caller's transaction, so it is written with the receipt of the purchase
    /// (the account row is locked for the grant). Returns the end time now stored.
    /// </summary>
    public async Task<DateTimeOffset> ExtendSubscriptionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, uint accountId, TimeSpan extension, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stored = await LockAccountAsync(connection, transaction, accountId, cancellationToken);
        var endsAt = SubscriptionPolicy.Extend(stored, now, extension);
        if (endsAt != stored)
        {
            await using var update = new NpgsqlCommand($"UPDATE {Schema}.accounts SET subscription_end_at = $2 WHERE id = $1", connection, transaction)
            {
                Parameters = { new() { Value = checked((int)accountId) }, new() { Value = endsAt } },
            };
            await update.ExecuteNonQueryAsync(cancellationToken);
            await AppendSubscriptionHistoryAsync(
                connection, transaction, accountId, stored, endsAt, now, cancellationToken);
        }
        return endsAt;
    }

    /// <summary>The account's extra training queues: each slot with its end time (slots whose time has passed are included).</summary>
    public async Task<IReadOnlyDictionary<int, DateTimeOffset>> TrainingSlotsAsync(uint accountId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand($"SELECT slot, ends_at FROM {Schema}.account_training_slots WHERE account_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var slots = new Dictionary<int, DateTimeOffset>();
        while (await reader.ReadAsync(cancellationToken))
        {
            slots[reader.GetInt16(0)] = reader.GetFieldValue<DateTimeOffset>(1);
        }
        return slots;
    }

    /// <summary>Returns persisted slot expiries for Host scheduler recovery.</summary>
    public async Task<IReadOnlyList<(uint AccountId, DateTimeOffset EndsAt)>> TrainingSlotExpiriesAsync(CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand($"SELECT account_id, ends_at FROM {Schema}.account_training_slots ORDER BY account_id, slot");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var slots = new List<(uint AccountId, DateTimeOffset EndsAt)>();
        while (await reader.ReadAsync(cancellationToken))
            slots.Add((checked((uint)reader.GetInt32(0)), reader.GetFieldValue<DateTimeOffset>(1)));
        return slots;
    }

    /// <summary>How many of the account's extra training queues run at <paramref name="now"/> (synchronous: the training rules read it).</summary>
    public int ActiveTrainingSlotCount(uint accountId, DateTimeOffset now)
    {
        using var command = _source.CreateCommand($"SELECT count(*) FROM {Schema}.account_training_slots WHERE account_id = $1 AND ends_at > $2");
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        command.Parameters.Add(new NpgsqlParameter { Value = now });
        return (int)(long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// Adds one unit of extra training time to a slot (the one named, else the planned one: see <see cref="MultipleTrainingRules.Plan"/>)
    /// inside the caller's transaction. Returns the slot and its new end time.
    /// </summary>
    public async Task<(int Slot, DateTimeOffset EndsAt)> ExtendTrainingSlotAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, uint accountId, int? requested, TimeSpan duration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await LockAccountAsync(connection, transaction, accountId, cancellationToken);
        var stored = new Dictionary<int, DateTimeOffset>();
        await using (var read = new NpgsqlCommand($"SELECT slot, ends_at FROM {Schema}.account_training_slots WHERE account_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = checked((int)accountId) } },
        })
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                stored[reader.GetInt16(0)] = reader.GetFieldValue<DateTimeOffset>(1);
            }
        }
        var (slot, endsAt) = MultipleTrainingRules.Plan(stored, requested, now, duration);
        await using var upsert = new NpgsqlCommand(
            $"INSERT INTO {Schema}.account_training_slots (account_id, slot, ends_at) VALUES ($1, $2, $3) " +
            "ON CONFLICT (account_id, slot) DO UPDATE SET ends_at = EXCLUDED.ends_at", connection, transaction)
        {
            Parameters =
            {
                new() { Value = checked((int)accountId) },
                new() { Value = (short)slot },
                new() { Value = endsAt },
            },
        };
        await upsert.ExecuteNonQueryAsync(cancellationToken);
        return (slot, endsAt);
    }

    /// <summary>Locks the account row for the rest of the transaction and returns its stored end time.</summary>
    private async Task<DateTimeOffset> LockAccountAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, uint accountId, CancellationToken cancellationToken)
    {
        return await TryLockAccountAsync(connection, transaction, accountId, cancellationToken)
            ?? throw new InvalidOperationException($"Account {accountId} does not exist.");
    }

    private async Task<DateTimeOffset?> TryLockAccountAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, uint accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT subscription_end_at FROM {Schema}.accounts WHERE id = $1 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = checked((int)accountId) } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? reader.GetFieldValue<DateTimeOffset>(0) : null;
    }

    private async Task AppendSubscriptionHistoryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, uint accountId,
        DateTimeOffset previousExpiry, DateTimeOffset nextExpiry, DateTimeOffset effectiveAt,
        CancellationToken cancellationToken)
    {
        var frames = new List<(DateTimeOffset EffectiveAt, DateTimeOffset ExpiryAt)>();
        await using (var read = new NpgsqlCommand(
            $"SELECT effective_at, expiry_at FROM {Schema}.account_omega_training_history WHERE account_id = $1 ORDER BY effective_at FOR UPDATE",
            connection, transaction)
        {
            Parameters = { new() { Value = checked((int)accountId) } },
        })
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                frames.Add((reader.GetFieldValue<DateTimeOffset>(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }

        if (frames.Count == 0)
        {
            frames.Add((DateTimeOffset.FromFileTime(0).ToUniversalTime(), previousExpiry));
            await InsertSubscriptionHistoryFrameAsync(
                connection, transaction, accountId, frames[0].EffectiveAt, frames[0].ExpiryAt, cancellationToken);
        }
        var last = frames[^1];
        if (last.ExpiryAt != previousExpiry || effectiveAt < last.EffectiveAt)
            throw new InvalidOperationException($"The Omega training history for account {accountId} is not in step with its subscription.");

        if (effectiveAt == last.EffectiveAt)
        {
            await using var update = new NpgsqlCommand(
                $"UPDATE {Schema}.account_omega_training_history SET expiry_at = $3 WHERE account_id = $1 AND effective_at = $2",
                connection, transaction)
            {
                Parameters =
                {
                    new() { Value = checked((int)accountId) },
                    new() { Value = effectiveAt.ToUniversalTime() },
                    new() { Value = nextExpiry.ToUniversalTime() },
                },
            };
            await update.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        await InsertSubscriptionHistoryFrameAsync(
            connection, transaction, accountId, effectiveAt, nextExpiry, cancellationToken);
    }

    private async Task InsertSubscriptionHistoryFrameAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, uint accountId,
        DateTimeOffset effectiveAt, DateTimeOffset expiryAt, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand(
            $"INSERT INTO {Schema}.account_omega_training_history (account_id, effective_at, expiry_at) VALUES ($1, $2, $3)",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = checked((int)accountId) },
                new() { Value = effectiveAt.ToUniversalTime() },
                new() { Value = expiryAt.ToUniversalTime() },
            },
        };
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask<LoginResult> LoginAsync(LoginAttempt attempt, CancellationToken cancellationToken)
    {
        if (!AccountNames.IsAcceptable(attempt.UserName))
        {
            return new LoginRefused(LoginRefused.BadCredentials);
        }
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);

        await using var find = new NpgsqlCommand(_find, connection) { Parameters = { new() { Value = attempt.UserName } } };
        var row = await ReadRowAsync(find, cancellationToken);
        if (row is null)
        {
            if (!_options.AutoCreate)
            {
                return new LoginRefused(LoginRefused.BadCredentials);
            }
            await using var create = new NpgsqlCommand(_create, connection)
            {
                Parameters =
                {
                    new() { Value = attempt.UserName },
                    new() { Value = attempt.PasswordHash.ToArray() },
                    new() { Value = unchecked((long)_options.NewAccountRole) },
                    new() { Value = _options.CountryCode },
                    new() { Value = SubscriptionPolicy.NewAccountSubscriptionEnd },
                },
            };
            // Another login may have created the account since the lookup: then the insert returns nothing.
            row = await ReadRowAsync(create, cancellationToken);
            if (row is null)
            {
                await using var again = new NpgsqlCommand(_find, connection) { Parameters = { new() { Value = attempt.UserName } } };
                row = await ReadRowAsync(again, cancellationToken);
            }
            if (row is null)
            {
                return new LoginRefused(LoginRefused.Unavailable);
            }
        }

        if (row.Refusal is { } refusal) return new LoginRefused(refusal);
        var result = InMemoryAccountDirectory.Decide(false, row.Hash, (uint)row.Id, unchecked((ulong)row.Role), attempt, _options, row.CountryCode);
        if (result is LoggedIn)
        {
            await using var touch = new NpgsqlCommand(_touch, connection) { Parameters = { new() { Value = row.Id } } };
            await touch.ExecuteNonQueryAsync(cancellationToken);
        }
        return result;
    }

    public async ValueTask<bool> LinkSsoIdentityAsync(
        uint accountId, VerifiedSsoIdentity identity, CancellationToken cancellationToken)
    {
        if (!SsoIdentityRules.IsAcceptable(identity))
            return false;

        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO {Schema}.external_identity_links (issuer, subject, account_id) " +
            $"SELECT $1, $2, id FROM {Schema}.accounts WHERE id = $3 " +
            "ON CONFLICT (issuer, subject) DO NOTHING RETURNING account_id",
            connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = identity.Issuer });
            insert.Parameters.Add(new NpgsqlParameter { Value = identity.Subject });
            insert.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
            if (await insert.ExecuteScalarAsync(cancellationToken) is int insertedAccountId)
            {
                await transaction.CommitAsync(cancellationToken);
                return insertedAccountId == checked((int)accountId);
            }
        }

        await using var existing = new NpgsqlCommand(
            $"SELECT account_id FROM {Schema}.external_identity_links WHERE issuer = $1 AND subject = $2",
            connection, transaction);
        existing.Parameters.Add(new NpgsqlParameter { Value = identity.Issuer });
        existing.Parameters.Add(new NpgsqlParameter { Value = identity.Subject });
        var linkedAccountId = await existing.ExecuteScalarAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return linkedAccountId is int account && account == checked((int)accountId);
    }

    public async ValueTask<LoginResult> LoginSsoAsync(VerifiedSsoIdentity identity, CancellationToken cancellationToken)
    {
        if (!SsoIdentityRules.IsAcceptable(identity))
            return new LoginRefused(LoginRefused.BadCredentials);

        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        int? accountId = null;
        long role = 0;
        string? refusal = null;
        string? countryCode = null;
        await using (var find = new NpgsqlCommand(
            $"SELECT a.id, a.role, a.banned, a.country_code, a.ban_reason, a.ban_until " +
            $"FROM {Schema}.external_identity_links l JOIN {Schema}.accounts a ON a.id = l.account_id " +
            "WHERE l.issuer = $1 AND l.subject = $2 FOR UPDATE OF a",
            connection, transaction))
        {
            find.Parameters.Add(new NpgsqlParameter { Value = identity.Issuer });
            find.Parameters.Add(new NpgsqlParameter { Value = identity.Subject });
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                accountId = reader.GetInt32(0);
                role = reader.GetInt64(1);
                refusal = ReadBan(reader, 2);
                countryCode = reader.GetString(3);
            }
        }

        if (accountId is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new LoginRefused(LoginRefused.BadCredentials);
        }

        if (refusal is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new LoginRefused(refusal);
        }

        await using (var touch = new NpgsqlCommand($"UPDATE {Schema}.accounts SET last_login_at = now() WHERE id = $1", connection, transaction))
        {
            touch.Parameters.Add(new NpgsqlParameter { Value = accountId.Value });
            await touch.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new LoggedIn((uint)accountId.Value, unchecked((ulong)role), countryCode!);
    }
}
