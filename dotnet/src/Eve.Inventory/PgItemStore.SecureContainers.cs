using Eve.Data;
using Npgsql;
using System.Security.Cryptography;

namespace Eve.Inventory;

public sealed record SecureContainerLog(long Id, long TimeMs, long InventoryLocationId, long LocationId, int Flag, long ActorId,
    int Action, long Arg1, long Arg2, bool Success);

public sealed partial class PgItemStore
{
    public const int SecureLockedFlag = 63;
    public const int SecureUnlockedFlag = 64;
    public const string SecurePasswordRequired = "EVPWD";
    public const string SecureItemLocked = "EVLCK";

    private sealed record SecureInventoryAccess(string Revisions, long Actor, long Place, long Time,
        NpgsqlTransaction? ServerTransaction = null, bool SuppressesServer = false);

    private static readonly AsyncLocal<SecureInventoryAccess?> SecureAccess = new();

    public static IDisposable AuthorizeSecureContainerItems(IEnumerable<Guid> revisions, long actor = 0, long place = 0, long time = 0)
    {
        var previous = SecureAccess.Value;
        SecureAccess.Value = new(string.Join(",", revisions), actor, place, time,
            SuppressesServer: previous is { ServerTransaction: not null } or { SuppressesServer: true });
        return new RestoreSecureAccess(previous);
    }

    private sealed class RestoreSecureAccess(SecureInventoryAccess? previous) : IDisposable
    {
        public void Dispose() => SecureAccess.Value = previous;
    }

    private static async Task ApplySecureAccessAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        if (SecureAccess.Value is not { } access)
            return;
        if (access.ServerTransaction is { } serverTransaction)
        {
            if (ReferenceEquals(serverTransaction, transaction))
                await SetServerSecureAccessAsync(connection, transaction, "on", token);
            return;
        }
        if (access.Revisions.Length != 0 || access.Actor != 0 || access.SuppressesServer)
            await SetPilotSecureAccessAsync(connection, transaction, access, token);
    }

    private static async Task SetPilotSecureAccessAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SecureInventoryAccess? access, CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, """
            SELECT set_config('eve.secure_server_write', '', true),
                   set_config('eve.secure_access', $1, true),
                   set_config('eve.secure_actor', CASE WHEN $2::bigint > 0 THEN $2::text ELSE '' END, true),
                   set_config('eve.secure_place', $3::bigint::text, true),
                   set_config('eve.secure_time', $4::bigint::text, true)
            """, access?.Revisions ?? "", access?.Actor ?? 0, access?.Place ?? 0, access?.Time ?? 0);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>Allows a server-owned inventory transition in the caller's transaction.</summary>
    public static IAsyncDisposable AuthorizeServerSecureContainerItems(
        NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var previous = SecureAccess.Value;
        SecureAccess.Value = new("", 0, 0, 0, transaction);
        return new RestoreServerSecureAccess(connection, transaction, previous);
    }

    private static async Task SetServerSecureAccessAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string value, CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction,
            "SELECT set_config('eve.secure_server_write', $1, true)", value);
        await command.ExecuteNonQueryAsync(token);
    }

    private sealed class RestoreServerSecureAccess(
        NpgsqlConnection connection, NpgsqlTransaction transaction, SecureInventoryAccess? previous) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            SecureAccess.Value = previous;
            return ClearAsync();
        }

        private async ValueTask ClearAsync()
        {
            try
            {
                if (ReferenceEquals(previous?.ServerTransaction, transaction))
                    await SetServerSecureAccessAsync(connection, transaction, "on", CancellationToken.None);
                else
                    await SetPilotSecureAccessAsync(connection, transaction,
                        previous?.ServerTransaction is null ? previous : null, CancellationToken.None);
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
            {
                // Rollback clears transaction-local settings after a failed statement.
            }
            catch (InvalidOperationException)
            {
                // The caller committed or rolled back first, which cleared the settings; Npgsql offers no way to ask.
            }
        }
    }

    public async Task<bool> CanReadSecureContainerAsync(long id, IReadOnlySet<Guid> grants, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Sql.Command(connection, null, $"""
            SELECT revision FROM {_schema}.secure_container_protection($1)
            """, id);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            if (!grants.Contains(reader.GetGuid(0)))
                return false;
        return true;
    }

    /// <summary>Transfers a sealed container after the wreck and destination checks have succeeded.</summary>
    public async Task MoveWreckContainerToOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item container, long ownerId, long locationId, int flag, CancellationToken token)
    {
        var tree = await TreeAsync(connection, transaction, container.Id, token);
        var transferredIds = tree.Where(item => item.OwnerId != ownerId).Select(item => item.Id).ToArray();
        if (transferredIds.Length != 0)
        {
            // The reset is visible only if the ownership transfer commits.
            await using var clear = Sql.Command(connection, transaction, $"""
                DELETE FROM {_schema}.secure_container_passwords WHERE item_id = ANY($1) AND password_owner_id <> $2
                """, transferredIds, ownerId);
            await clear.ExecuteNonQueryAsync(token);
        }

        await MoveToOwnerAsync(connection, transaction, container.Id, ownerId, locationId, flag, token);
        foreach (var child in tree)
            if (child.Id != container.Id && child.OwnerId != ownerId)
                await MoveToOwnerAsync(connection, transaction, child.Id, ownerId, child.LocationId, child.Flag, token);
    }

    public async Task<bool> CanOfferSecureItemTreeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long rootId, CancellationToken token)
    {
        var tree = await TreeAsync(connection, transaction, rootId, token);
        await using var command = Sql.Command(connection, transaction, $"""
            SELECT NOT EXISTS (
                SELECT 1 FROM {_schema}.secure_container_passwords
                WHERE item_id = ANY($1) AND password_type = 1
                    AND NOT revision::text = ANY(string_to_array($2, ','))
            )
            """, tree.Select(item => item.Id).ToArray(), SecureAccess.Value?.Revisions ?? "");
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    public async Task<HashSet<long>> SecureLocationsWithoutAccessAsync(long[] locations, IReadOnlySet<Guid> grants, CancellationToken token)
    {
        if (locations.Length == 0)
            return [];
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Sql.Command(connection, null, $"""
            SELECT location FROM unnest($1::bigint[]) AS ids(location)
            WHERE EXISTS (SELECT 1 FROM {_schema}.secure_container_protection(location) p WHERE NOT p.revision = ANY($2::uuid[]))
            """, locations, grants.ToArray());
        await using var reader = await command.ExecuteReaderAsync(token);
        var hidden = new HashSet<long>();
        while (await reader.ReadAsync(token))
            hidden.Add(reader.GetInt64(0));
        return hidden;
    }

    public async Task<T> WithSecureContainerAsync<T>(long itemId, CancellationToken token,
        Func<NpgsqlConnection, NpgsqlTransaction, Item, Task<T>> perform)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var item = await LockAndGetAsync(connection, transaction, itemId, token);
        if (item is not { Singleton: true })
            throw new InvalidOperationException("Secure container no longer exists");
        var result = await perform(connection, transaction, item);
        await transaction.CommitAsync(token);
        return result;
    }

    public async Task<int> AuditDepositFlagAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id,
        CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            INSERT INTO {_schema}.secure_containers (item_id, audit_enabled) VALUES ($1, true)
            ON CONFLICT (item_id) DO UPDATE SET audit_enabled = true WHERE NOT secure_containers.audit_enabled
            """, id);
        await command.ExecuteNonQueryAsync(token);
        var configuration = await ReadSecureConfigurationAsync(connection, transaction, id, token);
        return (configuration & 16) != 0 ? ItemFlags.Locked : SecureUnlockedFlag;
    }

    public async Task<int> ReadSecureConfigurationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            SELECT configuration FROM {_schema}.secure_containers WHERE item_id = $1
            """, id);
        return await command.ExecuteScalarAsync(token) is int configuration ? configuration : 0;
    }

    public async Task SetSecureConfigurationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, int configuration,
        CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            INSERT INTO {_schema}.secure_containers (item_id, configuration, audit_enabled) VALUES ($1, $2, true)
            ON CONFLICT (item_id) DO UPDATE SET configuration = EXCLUDED.configuration, audit_enabled = true
            """, id, configuration);
        await command.ExecuteNonQueryAsync(token);
    }

    public static bool VerifySecurePassword(string? password, byte[] verifier)
    {
        if (password is not { Length: >= 3 and <= 16 })
            return false;
        Span<byte> derived = stackalloc byte[32];
        Rfc2898DeriveBytes.Pbkdf2(password, verifier.AsSpan(0, 16), derived, 600_000, HashAlgorithmName.SHA256);
        return CryptographicOperations.FixedTimeEquals(derived, verifier.AsSpan(16));
    }

    public async Task<(byte[] Verifier, Guid Revision)?> ReadSecurePasswordAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long id, int type, CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            SELECT verifier, revision FROM {_schema}.secure_container_passwords WHERE item_id = $1 AND password_type = $2
            """, id, type);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? (reader.GetFieldValue<byte[]>(0), reader.GetGuid(1)) : null;
    }

    public async Task SetSecurePasswordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id,
        int type, byte[] verifier, Guid revision, bool audit, CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            WITH container AS (
                INSERT INTO {_schema}.secure_containers (item_id, audit_enabled) VALUES ($1, $5)
                ON CONFLICT (item_id) DO UPDATE SET audit_enabled = secure_containers.audit_enabled OR EXCLUDED.audit_enabled
            )
            INSERT INTO {_schema}.secure_container_passwords (item_id, password_type, verifier, revision, password_owner_id)
            SELECT $1, $2, $3, $4, owner_id FROM {_schema}.items WHERE id = $1
            ON CONFLICT (item_id, password_type) DO UPDATE SET
                verifier = EXCLUDED.verifier, revision = EXCLUDED.revision, password_owner_id = EXCLUDED.password_owner_id
            """, id, type, verifier, revision, audit);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task SetSecureItemFlagAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item item, int flag, CancellationToken token)
    {
        await using (var authorize = Sql.Command(connection, transaction,
            "SELECT set_config('eve.secure_lock_target', $1::bigint::text, true)", item.LocationId))
            await authorize.ExecuteNonQueryAsync(token);
        await using var command = Sql.Command(connection, transaction, $"""
            UPDATE {_schema}.items SET flag = $2 WHERE id = $3 AND location_id = $1
            """, item.LocationId, flag, item.Id);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task AppendSecureLogAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id,
        SecureContainerLog entry, CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            INSERT INTO {_schema}.secure_container_log
                (item_id, time_ms, inventory_location_id, location_id, flag, actor_id, action, arg1, arg2, success)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
            """, id, entry.TimeMs, entry.InventoryLocationId, entry.LocationId, entry.Flag, entry.ActorId,
            entry.Action, entry.Arg1, entry.Arg2, entry.Success);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<IReadOnlyList<SecureContainerLog>> ReadSecureLogAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long id, long? fromMs, long? fromId, bool forward, CancellationToken token)
    {
        var idComparison = forward ? ">=" : "<=";
        var dateCursorComparison = forward ? ">" : "<";
        var order = forward ? "ASC" : "DESC";
        await using var command = Sql.Command(connection, transaction, $"""
            SELECT id, time_ms, inventory_location_id, location_id, flag, actor_id, action, arg1, arg2, success
            FROM {_schema}.secure_container_log
            WHERE item_id = $1 AND CASE
                WHEN $2 THEN (time_ms, id) {dateCursorComparison} ($3, $4)
                WHEN $4 > 0 THEN id {idComparison} $4
                ELSE true
            END
            ORDER BY id {order} LIMIT 50
            """, id, fromMs.HasValue, fromMs.GetValueOrDefault(), Math.Max(0, fromId.GetValueOrDefault()));
        var logs = new List<SecureContainerLog>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            logs.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt32(4),
                reader.GetInt64(5), reader.GetInt32(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetBoolean(9)));
        return logs;
    }
}
