using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace Eve.GameStore;

public sealed partial class PersistenceStore
{
    private const string NotificationIdSequence = "notification_ids";
    private volatile bool _notificationIdsReady;

    /// <summary>Seeds the sequence once, after the notification table has been recovered and loaded.</summary>
    public async Task InitializeNotificationIdsAsync(Func<long> maximumExistingId, CancellationToken token = default)
    {
        if (_notificationIdsReady)
            return;

        var sequence = Qualified(NotificationIdSequence);
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, NotificationIdSequence, token);
        await using var lookup = Command(connection, transaction, "SELECT to_regclass(@sequence)::text",
            ("sequence", NpgsqlDbType.Text, sequence));
        if (await lookup.ExecuteScalarAsync(token) is null or DBNull)
        {
            var start = checked(maximumExistingId() + 1).ToString(CultureInfo.InvariantCulture);
            await ExecuteAsync(connection, transaction, $"CREATE SEQUENCE {sequence} START WITH {start}", token);
        }
        await transaction.CommitAsync(token);
        _notificationIdsReady = true;
    }

    public async Task<long[]> NextNotificationIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        int count, CancellationToken token)
    {
        if (count == 0) return [];
        await using var command = Command(connection, transaction,
            "SELECT nextval(CAST(@sequence AS regclass)) FROM generate_series(1, @count)",
            ("sequence", NpgsqlDbType.Text, Qualified(NotificationIdSequence)), ("count", NpgsqlDbType.Integer, count));
        var ids = new long[count];
        await using var reader = await command.ExecuteReaderAsync(token);
        for (var i = 0; i < count; i++)
        {
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Missing notification id.");
            ids[i] = reader.GetInt64(0);
        }
        return ids;
    }

    public async Task<long> NextNotificationIdAsync(CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        return await NextNotificationIdAsync(connection, null, token);
    }

    public async Task<long> NextNotificationIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken token)
    {
        await using var command = Command(connection, transaction, "SELECT nextval(CAST(@sequence AS regclass))",
            ("sequence", NpgsqlDbType.Text, Qualified(NotificationIdSequence)));
        return (long)(await command.ExecuteScalarAsync(token))!;
    }
}
