using Eve.Content;
using Npgsql;

namespace Eve.Host;

/// <summary>Reads active runs and terminal runs that have no durable cleanup receipt.</summary>
public sealed class AbyssalStartupReadModel(string schema)
{
    public async Task<IReadOnlyList<ContentInstance>> ReadAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
            throw new ArgumentException("Invalid ContentRuntime schema.", nameof(schema));
        await using var command = new NpgsqlCommand($"""
            SELECT id, kind, definition, owner, state, data::text, created_ms, expires_ms, finished_ms, result
            FROM {schema}.instances
            WHERE kind = 'abyssal' AND (state = 'active' OR data->>'terminalCleanupCompletedAtMs' IS NULL)
            ORDER BY id
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<ContentInstance>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new ContentInstance(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6),
                reader.IsDBNull(7) ? null : reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        return result;
    }
}
