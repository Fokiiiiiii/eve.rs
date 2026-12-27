using System.Text.Json.Nodes;
using Eve.Events;
using Eve.GameStore;
using Npgsql;

namespace Eve.Host;

internal static class WarSovereigntyEvents
{
    internal const string Topic = "war.sovereignty_owners_changed";
    internal sealed record ClaimLost(long SolarSystemId, long CorporationId, long AllianceId);
    internal sealed record OwnersChanged(long[] Corporations, long[] Alliances, ClaimLost[]? LostClaims = null);

    internal static IEnumerable<ClaimLost> LostClaims(JsonObject before, JsonObject after)
    {
        if (before["systems"] is not JsonObject systems) yield break;
        foreach (var (key, row) in systems)
        {
            if (row is not JsonObject old || !long.TryParse(key, out var systemId) || systemId <= 0) continue;
            var alliance = CharacterServicesComposition.WarOwnerId(old["allianceID"]);
            if (alliance <= 0 || (CharacterServicesComposition.WarOwnerId(old["claimStructureID"]) <= 0 &&
                CharacterServicesComposition.WarOwnerId(old["infrastructureHubID"]) <= 0)) continue;
            var current = after["systems"]?[key];
            if (CharacterServicesComposition.WarOwnerId(current?["allianceID"]) == alliance &&
                (CharacterServicesComposition.WarOwnerId(current?["claimStructureID"]) > 0 ||
                 CharacterServicesComposition.WarOwnerId(current?["infrastructureHubID"]) > 0)) continue;
            yield return new ClaimLost(systemId, CharacterServicesComposition.WarOwnerId(old["corporationID"]), alliance);
        }
    }

    internal static async Task BeforeApplyAsync(EventBus events, string schema, NpgsqlConnection connection,
        NpgsqlTransaction transaction, PersistenceOperation operation, CancellationToken token)
    {
        if (operation.Table != "sovereignty") return;
        var keys = operation.Upserts.Select(row => row.Key).Concat(operation.Deletes)
            .Where(key => key is "systems" or "skyhooks" ||
                key.StartsWith("systems" + GameStoreTables.RowKeySeparator, StringComparison.Ordinal) ||
                key.StartsWith("skyhooks" + GameStoreTables.RowKeySeparator, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length == 0) return;
        var previous = new List<KeyValuePair<string, JsonNode?>>();
        var next = new List<KeyValuePair<string, JsonNode?>>();
        using var builder = new NpgsqlCommandBuilder();
        await using (var command = new NpgsqlCommand(
            $"SELECT key, doc::text FROM {builder.QuoteIdentifier(schema)}.sovereignty WHERE key = ANY($1)", connection, transaction))
        {
            command.Parameters.AddWithValue(keys);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                previous.Add(new(reader.GetString(0), JsonNode.Parse(reader.GetString(1))));
        }
        foreach (var row in operation.Upserts.Where(row => keys.Contains(row.Key)))
            next.Add(new(row.Key, JsonNode.Parse(row.Json)));
        var before = RowCodec.Assemble("sovereignty", previous);
        var after = RowCodec.Assemble("sovereignty", next);
        var losses = LostClaims(before, after).ToArray();
        var (oldCorporations, oldAlliances) = CharacterServicesComposition.WarSovereigntyOwners(before);
        var (newCorporations, newAlliances) = CharacterServicesComposition.WarSovereigntyOwners(after);
        if (losses.Length == 0 && oldCorporations.SetEquals(newCorporations) && oldAlliances.SetEquals(newAlliances)) return;
        oldCorporations.UnionWith(newCorporations);
        oldAlliances.UnionWith(newAlliances);
        await events.PublishInTransactionAsync(connection, transaction, Topic,
            new OwnersChanged(oldCorporations.ToArray(), oldAlliances.ToArray(), losses),
            $"sovereignty-operation:{operation.OperationId}", token);
    }
}
