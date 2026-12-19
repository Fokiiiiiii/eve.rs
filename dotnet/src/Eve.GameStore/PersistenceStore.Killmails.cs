using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace Eve.GameStore;

public enum KillmailHistory
{
    Character,
    CorporationKills,
    CorporationLosses,
}

public sealed partial class PersistenceStore
{
    /// <summary>Reads one ID-ordered page, keeping a separate kill and loss budget for character history.</summary>
    public async Task<IReadOnlyList<(long Id, JsonObject Record)>> ReadKillmailHistoryAsync(
        KillmailHistory history, long ownerId, int limit, long beforeKillId, CancellationToken ct = default)
    {
        const string groupSeparator = "chr(31)";
        var table = Qualified("killmails");
        // Some imported rows contain decimal IDs encoded as strings or omit the ID in the document.
        static string Id(string value) =>
            $"CASE WHEN pg_input_is_valid({value}, 'bigint') THEN ({value})::bigint END";

        var primaryId = Id("doc->>'killID'");
        var alternateId = Id("doc->>'killmailID'");
        await using var connection = await _source.OpenConnectionAsync(ct);
        await using var command = Command(connection, null, $"""
            WITH entities AS (
                SELECT split_part(key, {groupSeparator}, 1) AS kind,
                       split_part(key, {groupSeparator}, 2) AS entity, doc
                FROM {table}
                WHERE starts_with(key, 'records' || {groupSeparator}) OR starts_with(key, 'pending' || {groupSeparator})
                UNION ALL
                SELECT legacy.key, entry.entity, entry.doc
                FROM {table} legacy
                CROSS JOIN LATERAL (
                    SELECT key, value FROM jsonb_each(
                        CASE WHEN jsonb_typeof(legacy.doc) = 'object' THEN legacy.doc ELSE jsonb_build_object() END)
                    UNION ALL
                    SELECT (ordinality - 1)::text, value FROM jsonb_array_elements(
                        CASE WHEN jsonb_typeof(legacy.doc) = 'array' THEN legacy.doc ELSE '[]'::jsonb END)
                        WITH ORDINALITY
                ) AS entry(entity, doc)
                WHERE legacy.key IN ('records', 'pending')
                  AND NOT EXISTS (
                      SELECT 1 FROM {table} stored
                      WHERE stored.key = legacy.key || {groupSeparator} || entry.entity)
            ), ids AS (
                SELECT kind, entity, doc, COALESCE(
                    CASE WHEN ({primaryId}) > 0 THEN ({primaryId}) END,
                    CASE WHEN (@history <> 'Character' OR doc->>'killID' IS NULL)
                         AND ({alternateId}) > 0 THEN ({alternateId}) END,
                    {Id("entity")}) AS id,
                    {Id("doc->>'victimCharacterID'")} AS victim_character,
                    {Id("doc->>'victimCorporationID'")} AS victim_corporation
                FROM entities
                WHERE jsonb_typeof(doc) = 'object'
            ), matches AS (
                SELECT kind, entity, doc, id,
                    CASE WHEN @history = 'Character'
                         THEN victim_character > 0 AND ({Id("doc->>'finalCharacterID'")}) = @owner
                         WHEN @history = 'CorporationKills'
                         THEN (victim_character > 0 OR victim_corporation >= 2000000)
                              AND ((({Id("doc->>'finalCorporationID'")}) = @owner
                                    AND doc->'selfDestructed' IS DISTINCT FROM 'true'::jsonb) OR EXISTS (
                                  SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(doc->'attackers') = 'array'
                                      THEN doc->'attackers' ELSE '[]'::jsonb END) AS attacker(value)
                                  WHERE ({Id("attacker.value->>'corporationID'")}) = @owner))
                         ELSE false END AS is_kill,
                    CASE WHEN @history = 'Character' THEN victim_character = @owner
                         WHEN @history = 'CorporationLosses' THEN victim_corporation = @owner
                         ELSE false END AS is_loss
                FROM ids
                WHERE id > 0 AND (@before = 0 OR id < @before)
            ), matching_records AS (
                SELECT DISTINCT ON (id) id, doc, is_kill, is_loss
                FROM matches WHERE is_kill OR is_loss
                ORDER BY id DESC, (kind = 'records') DESC, entity
            ), page_ids AS (
                (SELECT id FROM matching_records WHERE is_kill ORDER BY id DESC LIMIT NULLIF(@limit, 0))
                UNION
                (SELECT id FROM matching_records WHERE is_loss ORDER BY id DESC LIMIT NULLIF(@limit, 0))
            )
            SELECT matching_records.id, doc::text FROM page_ids JOIN matching_records USING (id)
            ORDER BY matching_records.id DESC
            """, ("history", NpgsqlDbType.Text, history.ToString()), ("owner", NpgsqlDbType.Bigint, ownerId),
            ("before", NpgsqlDbType.Bigint, beforeKillId), ("limit", NpgsqlDbType.Integer, limit));
        try
        {
            var page = new List<(long, JsonObject)>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                page.Add((reader.GetInt64(0), JsonNode.Parse(reader.GetString(1))!.AsObject()));
            return page;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];
        }
    }
}
