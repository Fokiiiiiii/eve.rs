using System.Globalization;
using System.Text.Json.Nodes;
using Eve.GameStore;
using Eve.Inventory;
using Eve.Services.Space;
using Npgsql;

namespace Eve.Host.Persistence.Killmails;

internal sealed class PersistenceShipKillMarks(PersistenceStore store, OwnerSession owner, PgItemStore items, Func<long> now)
{
    internal const string Table = "shipKillCounters";
    private const string Ships = "ships";

    private static string Key(long shipId) => shipId.ToString(CultureInfo.InvariantCulture);
    private static string Row(long shipId) => Ships + GameStoreTables.RowKeySeparator + Key(shipId);

    internal static async Task<int> ReadCountAsync(PersistenceStore store, long shipId, CancellationToken token)
    {
        var row = await store.ReadRowAsync(Table, Row(shipId), token);
        JsonNode? record = row is null ? null : JsonNode.Parse(row);
        if (row is null && await store.ReadRowAsync(Table, Ships, token) is { } legacy)
            record = JsonNode.Parse(legacy)?[Key(shipId)];
        return double.TryParse(record?["playerKills"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var count)
            && double.IsFinite(count) ? (int)Math.Clamp(Math.Truncate(count), 0, int.MaxValue) : 0;
    }

    internal async Task<int?> RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ShipKillmailEvent loss, ShipKillmailAttacker? final, CancellationToken token)
    {
        if (loss.CharacterId is not > 0)
            return null;

        var awardsMark = loss.ShipTypeId != Eve.Ships.CharacterShips.CapsuleTypeId &&
            final is { CharacterId: > 0, SourceShipId: > 0 } &&
            final.CharacterId != loss.CharacterId && final.SourceShipId != loss.ShipId &&
            await items.LockAndGetAsync(connection, transaction, final.SourceShipId, token) is { Singleton: true };

        var victimRow = await ReadAsync(connection, transaction, loss.ShipId, token);
        if (victimRow is not null)
        {
            await WriteAsync(connection, transaction, loss.ShipId, new JsonObject
            {
                ["itemID"] = loss.ShipId,
                ["playerKills"] = 0,
            }, token);
        }

        if (!awardsMark)
            return null;

        var shipId = final!.SourceShipId;
        var row = await ReadAsync(connection, transaction, shipId, token) ?? new JsonObject();
        if (long.TryParse(row["resetAtMs"]?.ToString(), out var resetAt) && loss.OccurredAtMs <= resetAt)
            return null;

        var previous = double.TryParse(row["playerKills"]?.ToString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var stored) && double.IsFinite(stored) ? stored : 0;
        row["itemID"] = shipId;
        row["playerKills"] = (int)Math.Clamp(Math.Truncate(previous), 0, int.MaxValue - 1d) + 1;
        row["npcKills"] ??= 0;
        await WriteAsync(connection, transaction, shipId, row, token);
        return row["playerKills"]!.GetValue<int>();
    }

    internal Task ResetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, CancellationToken token) =>
        WriteAsync(connection, transaction, shipId, new JsonObject
        {
            ["itemID"] = shipId,
            ["playerKills"] = 0,
            ["npcKills"] = 0,
            ["resetAtMs"] = now(),
        }, token);

    private async Task<JsonObject?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, CancellationToken token)
    {
        var row = await store.ReadRowAsync(connection, transaction, Table, Row(shipId), token);
        if (row is not null)
            return JsonNode.Parse(row) as JsonObject;

        var legacy = await store.ReadRowAsync(connection, transaction, Table, Ships, token);
        return legacy is null ? null : JsonNode.Parse(legacy)?[Key(shipId)] as JsonObject;
    }

    private Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, JsonObject row, CancellationToken token)
    {
        owner.AssertHealthy();
        return store.ApplyChangesAsync(connection, transaction, Table,
            [new RowUpsert(Row(shipId), row.ToJsonString())], [], owner.Fence, token);
    }
}
