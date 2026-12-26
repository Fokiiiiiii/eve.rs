using Eve.Data;
using Eve.Inventory;
using Eve.Services;
using Eve.Marshal;
using Npgsql;

namespace Eve.Host.Persistence;

internal sealed class PgShipLogoStore(NpgsqlDataSource source, PgItemStore items, string schema)
{
    public Task<IReadOnlyList<(int ShipType, int Kind)>> EntitlementsAsync(long character, CancellationToken token) =>
        ReadAsync("SELECT ship_type_id, kind FROM {schema}.ship_logo_entitlements WHERE character_id = $1 ORDER BY ship_type_id, kind",
            token, character);

    public async Task<IReadOnlyList<(int Slot, int Kind)>> FittingsAsync(long ship, long character, CancellationToken token)
    {
        if (await items.GetAsync(ship, token) is not { } item || item.OwnerId != character)
            return [];
        return await ReadAsync("""
            SELECT slot, kind FROM {schema}.ship_logo_fittings
            WHERE ship_id = $1 AND character_id = $2 AND ship_type_id = $3 ORDER BY slot
            """, token, ship, character, item.TypeId);
    }

    public async Task<PyValue> EnabledAsync(ServiceCall call)
    {
        var ship = call.Arg(0) switch
        {
            PyInt id => id.Value,
            PyLong id when id.Value > 0 && id.Value <= long.MaxValue => (long)id.Value,
            _ => 0,
        };
        return call.Session.CharacterId is { } character && ship > 0
            ? Wire(await FittingsAsync(ship, character, call.Cancellation))
            : new PyDict([]);
    }

    internal static PyDict Wire(IReadOnlyList<(int Slot, int Kind)> fittings) =>
        new([.. fittings.Select(logo => new KeyValuePair<PyValue, PyValue>(new PyInt(logo.Slot), new PyInt(logo.Kind)))]);

    public async Task<bool> ChangeEntitlementAsync(long character, int shipType, int kind, bool grant, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var affected = await ChangeEntitlementAsync(connection, transaction, character, shipType, kind, grant, token);
        await transaction.CommitAsync(token);
        return affected;
    }

    internal async Task<bool> ChangeEntitlementAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long character, int shipType, int kind, bool grant, CancellationToken token) =>
        await Sql.ExecuteAsync(connection, transaction, Sql.In(schema, grant
            ? "INSERT INTO {schema}.ship_logo_entitlements VALUES ($1, $2, $3) ON CONFLICT DO NOTHING"
            : "DELETE FROM {schema}.ship_logo_entitlements WHERE character_id = $1 AND ship_type_id = $2 AND kind = $3"),
            token, character, shipType, kind) != 0;

    public async Task<bool> SetAsync(long character, long shipId, int slot, int? kind, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await items.LockAndGetAsync(connection, transaction, shipId, token) is not { } ship || ship.OwnerId != character)
            return false;
        if (kind is { } logo)
        {
            await using var entitlement = Sql.Command(connection, transaction, Sql.In(schema, """
                SELECT kind FROM {schema}.ship_logo_entitlements
                WHERE character_id = $1 AND ship_type_id = $2 AND kind = $3 FOR KEY SHARE
                """), character, ship.TypeId, logo);
            if (await entitlement.ExecuteScalarAsync(token) is null)
                return false;
            await Sql.ExecuteAsync(connection, transaction, Sql.In(schema, """
                INSERT INTO {schema}.ship_logo_fittings (ship_id, slot, character_id, ship_type_id, kind)
                VALUES ($1, $2, $3, $4, $5)
                ON CONFLICT (ship_id, slot) DO UPDATE SET character_id = EXCLUDED.character_id,
                    ship_type_id = EXCLUDED.ship_type_id, kind = EXCLUDED.kind
                """), token, shipId, slot, character, ship.TypeId, logo);
        }
        else
        {
            await Sql.ExecuteAsync(connection, transaction, Sql.In(schema,
                "DELETE FROM {schema}.ship_logo_fittings WHERE ship_id = $1 AND slot = $2 AND character_id = $3"),
                token, shipId, slot, character);
        }
        await transaction.CommitAsync(token);
        return true;
    }

    private async Task<IReadOnlyList<(int, int)>> ReadAsync(string sql, CancellationToken token, params object[] values)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var command = Sql.Command(connection, null, Sql.In(schema, sql), values);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<(int, int)>();
        while (await reader.ReadAsync(token))
            rows.Add((reader.GetInt32(0), reader.GetInt32(1)));
        return rows;
    }
}
