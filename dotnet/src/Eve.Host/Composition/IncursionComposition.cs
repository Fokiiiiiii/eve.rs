using Eve.Data;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    /// <summary>The top of each system's collidable celestial bodies on the Y axis, using the simulation's SDE coordinates.</summary>
    private static async Task<IReadOnlyDictionary<int, double>> ReadIncursionCelestialEdgesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<int> systems, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH stars AS (
                SELECT doc FROM sde."mapStars" WHERE (doc->>'solarSystemID')::integer = ANY($1)
            ), bodies AS (
                SELECT doc FROM stars
                UNION ALL
                SELECT doc FROM sde."mapPlanets" WHERE (doc->>'solarSystemID')::integer = ANY($1)
                UNION ALL
                SELECT doc FROM sde."mapMoons" WHERE (doc->>'solarSystemID')::integer = ANY($1)
            )
            SELECT (b.doc->>'solarSystemID')::integer,
                MAX(COALESCE((b.doc->'position'->>'y')::double precision, 0)
                    + COALESCE((b.doc->>'radius')::double precision, (t.doc->>'radius')::double precision, 0))
            FROM bodies b
            LEFT JOIN sde.types t ON t.key = b.doc->>'typeID'
            GROUP BY 1
            HAVING (b.doc->>'solarSystemID')::integer IN (SELECT (doc->>'solarSystemID')::integer FROM stars)
            """;
        var edges = new Dictionary<int, double>(systems.Count);
        await using var command = Sql.Command(connection, transaction, sql, systems.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            edges.Add(reader.GetInt32(0), reader.GetDouble(1));
        return edges;
    }
}
