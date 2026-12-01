using System.Text.Json;
using Eve.Characters;
using Eve.Sde;

namespace Eve.Corporations;

public sealed partial class CorporationStore
{
    /// <summary>Static NPC corporations are loaded once at host startup; player corporations are never overwritten.</summary>
    public async Task SeedNpcAsync(SdeReader sde, CancellationToken token = default)
    {
        var rows = await sde.ReadAsync("npcCorporations", cancellationToken: token);
        var namedCeos = (await sde.ReadAsync("npcCharacters", cancellationToken: token))
            .Where(row => row.Key > 0 &&
                row.Doc.TryGetProperty("ceo", out var ceo) && ceo.ValueKind == JsonValueKind.True &&
                row.Doc.TryGetProperty("corporationID", out var corp) && corp.ValueKind == JsonValueKind.Number &&
                corp.TryGetInt64(out _))
            .GroupBy(row => row.Doc.GetProperty("corporationID").GetInt64())
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Key);
        await WriteAsync(async (connection, tx) =>
        {
            var seed = rows.Select(row =>
            {
                token.ThrowIfCancellationRequested();
                var doc = row.Doc;
                long Number(string key) => doc.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                var ceoId = Number("ceoID") is > 0 and var ceo ? ceo : namedCeos.GetValueOrDefault(row.Key);
                // EveJS uses the NPC corporation's CEO as its founder when the SDE has no creator.
                var creatorId = Number("creatorID") is > 0 and var creator ? creator : ceoId;
                var name = SdeReader.English(doc.GetProperty("name"));
                var ticker = doc.TryGetProperty("tickerName", out var t) ? t.GetString() ?? "" : "";
                if (ticker.Length == 0) ticker = new string(name.ToUpperInvariant().Where(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9').Take(5).ToArray());
                var settings = JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(doc.GetRawText())!;
                settings["applicationsEnabled"] = JsonSerializer.SerializeToElement(0);
                return new
                {
                    id = row.Key, name, ticker, ceo_id = ceoId, creator_id = creatorId,
                    station_id = Number("stationID"), solar_system_id = (int)Number("solarSystemID"),
                    tax_rate = doc.TryGetProperty("taxRate", out var tax) ? tax.GetDecimal() : 0m,
                    created_ms = _now(), settings
                };
            }).ToArray();
            if (seed.Length == 0) return true;

            await using var owners = Command(connection, tx, $"""
                INSERT INTO {_schema}.owner_names AS o (owner_id,name_key,ticker_key,is_npc)
                SELECT id,name_key,ticker_key,true FROM unnest($1::bigint[], $2::text[], $3::text[]) AS s(id,name_key,ticker_key)
                ON CONFLICT(owner_id) DO UPDATE SET name_key=excluded.name_key,ticker_key=excluded.ticker_key
                WHERE o.is_npc AND (o.name_key,o.ticker_key) IS DISTINCT FROM (excluded.name_key,excluded.ticker_key)
                """, seed.Select(s => s.id).ToArray(), seed.Select(s => Key(s.name)).ToArray(), seed.Select(s => Key(s.ticker)).ToArray());
            await owners.ExecuteNonQueryAsync(token);

            await using var corporations = Command(connection, tx, $"""
                INSERT INTO {_schema}.corporations AS c (id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,
                    lp_tax_rate,description,url,member_limit,is_npc,created_ms,settings)
                SELECT id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,0,'','',-1,true,created_ms,settings
                FROM jsonb_to_recordset($1::jsonb) AS s(id bigint,name text,ticker text,ceo_id bigint,creator_id bigint,
                    station_id bigint,solar_system_id integer,tax_rate numeric,created_ms bigint,settings jsonb)
                ON CONFLICT(id) DO UPDATE SET (name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,settings) =
                    (excluded.name,excluded.ticker,excluded.ceo_id,excluded.creator_id,excluded.station_id,excluded.solar_system_id,excluded.tax_rate,excluded.settings)
                WHERE c.is_npc AND (c.name,c.ticker,c.ceo_id,c.creator_id,c.station_id,c.solar_system_id,c.tax_rate,c.settings) IS DISTINCT FROM
                    (excluded.name,excluded.ticker,excluded.ceo_id,excluded.creator_id,excluded.station_id,excluded.solar_system_id,excluded.tax_rate,excluded.settings)
                """, JsonSerializer.Serialize(seed));
            await corporations.ExecuteNonQueryAsync(token);
            return true;
        },token);
    }

    private static Member NpcMember(Character c) => new(c.Id,c.CorporationId,c.CreatedAt.ToUnixTimeMilliseconds(),"",new RoleMasks(),null,0,false,1000);
    internal static long? Faction(Corporation c) =>
        c.Settings.TryGetProperty("factionID",out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
}
