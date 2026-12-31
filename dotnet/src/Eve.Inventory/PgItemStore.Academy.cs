using Npgsql;

namespace Eve.Inventory;

public sealed record AcademyLoan(long ShipId, int ShipTypeId, int? FittingId, long LocationId);

public sealed partial class PgItemStore
{
    public async Task<AcademyLoan?> AcademyLoanAsync(long characterId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        return (await AcademyLoansAsync(connection, null, characterId, [], [], token)).FirstOrDefault();
    }

    public async Task<IReadOnlyList<AcademyLoan>> AcademyLoansAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, long characterId, int[] hullTypes, long[] stations, CancellationToken token)
    {
        // Tracked loans follow the hull in space. Older hangar loans have no fitting record.
        var sql = $"""
            SELECT i.id, i.type_id, l.fitting_id, i.location_id
            FROM {_schema}.items i
            LEFT JOIN {_schema}.academy_loans l ON l.ship_id = i.id AND l.character_id = i.owner_id
            WHERE i.owner_id = $1 AND (l.ship_id IS NOT NULL OR
                (i.flag = $2 AND i.singleton AND i.type_id = ANY($3) AND i.location_id = ANY($4)))
            ORDER BY i.id DESC
            """;
        if (transaction is not null)
            sql += " FOR UPDATE OF i";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(characterId);
        command.Parameters.AddWithValue(ItemFlags.Hangar);
        command.Parameters.AddWithValue(hullTypes);
        command.Parameters.AddWithValue(stations);
        await using var reader = await command.ExecuteReaderAsync(token);
        var loans = new List<AcademyLoan>();
        while (await reader.ReadAsync(token))
            loans.Add(new(reader.GetInt64(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.GetInt64(3)));
        return loans;
    }

    public async Task RegisterAcademyLoanAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long shipId, int fittingId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO {_schema}.academy_loans AS loan (character_id, ship_id, fitting_id) VALUES ($1, $2, $3)
            ON CONFLICT (character_id) DO UPDATE SET ship_id = EXCLUDED.ship_id, fitting_id = EXCLUDED.fitting_id
            WHERE NOT EXISTS (
                SELECT FROM {_schema}.items WHERE id = loan.ship_id AND owner_id = loan.character_id
            )
            """,
            connection, transaction);
        command.Parameters.AddWithValue(characterId);
        command.Parameters.AddWithValue(shipId);
        command.Parameters.AddWithValue(fittingId);
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("The pilot already has an academy loan.");
    }
}
