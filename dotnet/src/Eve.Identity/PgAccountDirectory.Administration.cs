using Eve.Data;

namespace Eve.Identity;

public static class AccountBan
{
    public static string? Refusal(bool banned, string? reason, DateTimeOffset? until, DateTimeOffset now) =>
        !banned || until <= now ? null : string.IsNullOrEmpty(reason) ? LoginRefused.Banned : $"{LoginRefused.Banned}:{reason}";
}

public sealed partial class PgAccountDirectory
{
    public async Task<int> CreateAccountAsync(string name, byte[] hash, CancellationToken ct)
    {
        if (!AccountNames.IsAcceptable(name) || hash.Length != LoginAttempt.PasswordHashLength)
            throw new ArgumentException("Invalid account name or password hash.");
        await using var connection = await _source.OpenConnectionAsync(ct);
        await using var create = Sql.Command(connection, null, _create, name, hash, unchecked((long)_options.NewAccountRole),
            _options.CountryCode, SubscriptionPolicy.NewAccountSubscriptionEnd);
        return (await ReadRowAsync(create, ct))?.Id ?? throw new ArgumentException("Account already exists.");
    }

    public Task<int> ChangePasswordAsync(string name, byte[] hash, CancellationToken ct) =>
        hash.Length == LoginAttempt.PasswordHashLength
            ? UpdateAsync("password_hash = $2 WHERE user_name = $1", ct, name, hash)
            : throw new ArgumentException("Invalid password hash.");

    public Task<int> ChangeRolesAsync(int id, long mask, bool grant, CancellationToken ct) =>
        UpdateAsync(grant ? "role = role | $2 WHERE id = $1" : "role = role & ~($2::bigint) WHERE id = $1", ct, id, mask);

    public Task<int> SetBanAsync(int id, string? reason, DateTimeOffset? until, CancellationToken ct) =>
        UpdateAsync("banned = $2, ban_reason = $3, ban_until = $4 WHERE id = $1", ct, id, reason is not null, reason, until);

    private async Task<int> UpdateAsync(string clause, CancellationToken ct, params object?[] values)
    {
        await using var connection = await _source.OpenConnectionAsync(ct);
        return await Sql.ScalarAsync(connection, null, $"UPDATE {Schema}.accounts SET {clause} RETURNING id", ct, values)
            is int id ? id : throw new ArgumentException("No such account.");
    }

    public async Task<string?> CheckSessionAsync(int id, long roles, CancellationToken ct)
    {
        await using var connection = await _source.OpenConnectionAsync(ct);
        await using var command = Sql.Command(connection, null,
            $"SELECT role, banned, ban_reason, ban_until FROM {Schema}.accounts WHERE id = $1", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return LoginRefused.BadCredentials;
        return AccountBan.Refusal(reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetDateTime(3), DateTimeOffset.UtcNow)
            ?? (reader.GetInt64(0) == roles ? null : "Account roles changed. Please reconnect.");
    }
}
