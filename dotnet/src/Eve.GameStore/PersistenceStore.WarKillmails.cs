using System.Globalization;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace Eve.GameStore;

public sealed partial class PersistenceStore
{
    private const string WarKillId = "CASE WHEN split_part(key, chr(31), 2) ~ '^[0-9]{1,19}$' THEN split_part(key, chr(31), 2)::numeric END";
    private const string WarKillRows = "starts_with(key, 'records' || chr(31)) AND doc->>'warID' IS NOT NULL";

    public async Task EnsureWarKillmailIndexAsync(CancellationToken token = default)
    {
        await EnsureTableAsync("killmails", token);
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, "table:killmails", token);
        // Older tables kept all reports in one JSON row. Promote reports with a war ID to
        // the keyed layout so reads can use the same index for both old and new reports.
        await ExecuteAsync(connection, transaction, $"""
            INSERT INTO {Qualified("killmails")} (key, doc)
            SELECT 'records' || chr(31) || legacy.id, legacy.report
            FROM {Qualified("killmails")} packed
            CROSS JOIN LATERAL jsonb_each(
                CASE WHEN jsonb_typeof(packed.doc) = 'object' THEN packed.doc ELSE jsonb_build_object() END
            ) AS legacy(id, report)
            WHERE packed.key = 'records' AND legacy.id ~ '^[0-9]+$' AND length(legacy.id) <= 19
              AND jsonb_typeof(legacy.report) = 'object' AND legacy.report->>'warID' IS NOT NULL
            ON CONFLICT (key) DO NOTHING
            """, token);
        await ExecuteAsync(connection, transaction, $"""
            CREATE INDEX IF NOT EXISTS killmails_by_war_and_id
            ON {Qualified("killmails")} ((doc->>'warID'), ({WarKillId}) DESC)
            WHERE {WarKillRows}
            """, token);
        await transaction.CommitAsync(token);
    }

    public async Task<IReadOnlyList<(long TypeId, bool AttackerLoss, long Count, decimal Isk)>> ReadWarKillmailLossesAsync(
        long warId, long attacker, long[] defenders, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = WarKillCommand(connection, warId, attacker, defenders, $"""
            SELECT type_id, side, count(*), SUM(isk)
            FROM (
                SELECT CASE WHEN pg_input_is_valid(doc->>'victimShipTypeID', 'bigint')
                        THEN (doc->>'victimShipTypeID')::bigint ELSE 0 END AS type_id,
                    {WarLossSide} AS side,
                    CASE WHEN pg_input_is_valid(doc->>'iskLost', 'numeric')
                        AND doc->>'iskLost' ~ '^[0-9]+([.][0-9]+)?$' THEN (doc->>'iskLost')::numeric ELSE 0 END AS isk
                FROM {Qualified("killmails")}
                WHERE {WarKillRows} AND doc->>'warID' = @war
            ) losses
            WHERE side IS NOT NULL
            GROUP BY type_id, side
            """);
        var losses = new List<(long, bool, long, decimal)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            losses.Add((reader.GetInt64(0), reader.GetBoolean(1), reader.GetInt64(2), reader.GetDecimal(3)));
        return losses;
    }

    public async Task<IReadOnlyList<(long Id, JsonObject Record)>> ReadWarKillmailPageAsync(
        long warId, long attacker, long[] defenders, bool? attackerLoss, long[]? shipTypeIds,
        long beforeKillId, int limit, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        var cursor = beforeKillId > 0 ? $"AND ({WarKillId}) < @before" : "";
        await using var command = WarKillCommand(connection, warId, attacker, defenders, $"""
            SELECT ({WarKillId})::bigint, doc::text FROM {Qualified("killmails")}
            WHERE {WarKillRows} AND doc->>'warID' = @war AND ({WarKillId}) BETWEEN 1 AND 9223372036854775807
              {cursor}
              AND (@side IS NULL OR ({WarLossSide}) = @side)
              AND (@allTypes OR doc->>'victimShipTypeID' = ANY(@types))
            ORDER BY ({WarKillId}) DESC LIMIT @limit
            """,
            ("before", NpgsqlDbType.Numeric, (decimal)beforeKillId),
            ("side", NpgsqlDbType.Boolean, (object?)attackerLoss ?? DBNull.Value),
            ("allTypes", NpgsqlDbType.Boolean, shipTypeIds is null),
            ("types", NpgsqlDbType.Array | NpgsqlDbType.Text,
                (shipTypeIds ?? []).Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray()),
            ("limit", NpgsqlDbType.Integer, limit));
        var page = new List<(long, JsonObject)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            page.Add((reader.GetInt64(0), JsonNode.Parse(reader.GetString(1))!.AsObject()));
        return page;
    }

    private const string WarLossSide = """
        CASE doc->>'warVictimSide'
            WHEN 'attacker' THEN true WHEN 'defender' THEN false
            ELSE CASE
                WHEN @attacker IN (doc->>'victimCorporationID', doc->>'victimAllianceID') THEN true
                WHEN doc->>'victimCorporationID' = ANY(@defenders) OR doc->>'victimAllianceID' = ANY(@defenders) THEN false
            END
        END
        """;

    private static NpgsqlCommand WarKillCommand(NpgsqlConnection connection, long warId, long attacker,
        long[] defenders, string sql, params (string Name, NpgsqlDbType Type, object Value)[] parameters) =>
        Command(connection, null, sql,
            [("war", NpgsqlDbType.Text, warId.ToString(CultureInfo.InvariantCulture)),
             ("attacker", NpgsqlDbType.Text, attacker.ToString(CultureInfo.InvariantCulture)),
             ("defenders", NpgsqlDbType.Array | NpgsqlDbType.Text,
                defenders.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray()), .. parameters]);
}
