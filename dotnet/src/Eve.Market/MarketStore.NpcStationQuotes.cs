using Npgsql;

namespace Eve.Market;

public sealed partial class MarketStore
{
    public async Task<IReadOnlyList<MarketOrder>> ReadNpcStationQuotesAsync(long[] stationIds, CancellationToken token)
    {
        if (stationIds.Length == 0)
            return [];

        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand($"""
            SELECT DISTINCT ON (type_id, bid) {BookColumns}
            FROM {_schema}.orders
            WHERE station_id = ANY($1) AND is_npc AND seed_key IS NOT NULL AND state = 0 AND vol_remaining > 0
            ORDER BY type_id, bid, CASE WHEN bid THEN -price ELSE price END, station_id, id
            """, connection);
        command.Parameters.Add(new() { Value = stationIds });
        await using var reader = await command.ExecuteReaderAsync(token);
        var quotes = new List<MarketOrder>();
        while (await reader.ReadAsync(token))
            quotes.Add(Read(reader));
        return quotes;
    }
}
