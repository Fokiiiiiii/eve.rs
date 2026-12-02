using System.Globalization;
using System.Text.Json.Nodes;
using Eve.GameStore;
using Eve.Inventory;
using Eve.Services.Core;
using Npgsql;
using static Eve.Host.PersistenceInsuranceWriteModel;

namespace Eve.Host;

sealed class PersistenceInsuranceReadModel(NpgsqlDataSource source, PersistenceStore store, ItemTypeCatalog itemTypes) : IInsuranceReadModel
{
    internal const string OwnerIdSql = "(doc->>'ownerID')";
    internal const string CorporationOwnerSql = "(COALESCE(lower(doc->>'ownerKind') = 'corporation', false))";

    public async ValueTask<IReadOnlyDictionary<long, long>> GetInsurancePricesCentsAsync(
        IReadOnlyCollection<long> typeIds, CancellationToken cancellationToken)
    {
        // The reference's insurance table is built from the SDE base price of ship types.
        var types = await itemTypes.GetAsync(
            typeIds.Where(id => id is > 0 and <= int.MaxValue).Select(id => (int)id), cancellationToken);
        var prices = new Dictionary<long, long>();
        foreach (var type in types.Values)
        {
            if (type.CategoryId != 6 || type.BasePrice <= 0)
                continue;
            var cents = checked((long)decimal.Round(type.BasePrice * 100m, 0, MidpointRounding.AwayFromZero));
            if (cents > 0)
                prices[type.TypeId] = cents;
        }
        return prices;
    }

    public async ValueTask<IReadOnlyList<InsuranceContractSnapshot>> GetContractsAsync(
        long ownerId, InsuranceOwnerKind ownerKind, long atFileTime, CancellationToken cancellationToken)
    {
        // Legacy policies may omit status or store FILETIMEs as strings. An invalid date
        // makes that policy ineligible; it must not abort the owner's whole list.
        await using var command = source.CreateCommand($"""
            SELECT key, doc::text FROM "{store.Schema}"."{Table}"
            WHERE {OwnerIdSql} = $1 AND {CorporationOwnerSql} = $2 AND starts_with(key, $3)
              AND (jsonb_typeof(doc->'status') <> 'string' OR
                   COALESCE(doc->>'status', '') ~* '^[[:space:]]*(active)?[[:space:]]*$')
              AND CASE WHEN pg_input_is_valid(doc->>'startDate', 'bigint')
                       THEN (doc->>'startDate')::bigint END BETWEEN 1 AND $4
              AND CASE WHEN pg_input_is_valid(doc->>'endDate', 'bigint')
                       THEN (doc->>'endDate')::bigint END > $4
            """);
        command.Parameters.AddWithValue(ownerId.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue(ownerKind == InsuranceOwnerKind.Corporation);
        command.Parameters.AddWithValue(ContractPrefix);
        command.Parameters.AddWithValue(atFileTime);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var contracts = new List<InsuranceContractSnapshot>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetString(0);
            long.TryParse(key.AsSpan(ContractPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var shipId);
            if (JsonNode.Parse(reader.GetString(1)) is JsonObject row &&
                Contract(row, shipId) is { } contract && contract.OwnerId == ownerId && contract.OwnerKind == ownerKind)
                contracts.Add(contract);
        }
        return contracts;
    }

    public async ValueTask<InsuranceContractSnapshot?> GetContractForShipAsync(
        long shipId, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand(
            $"""SELECT doc::text FROM "{store.Schema}"."{Table}" WHERE key = $1""");
        command.Parameters.AddWithValue(ContractKey(shipId));
        return await command.ExecuteScalarAsync(cancellationToken) is string json && JsonNode.Parse(json) is JsonObject row
            ? Contract(row, shipId)
            : null;
    }

    private static InsuranceContractSnapshot? Contract(JsonObject row, long fallbackShipId)
    {
        var shipId = Integer(row["shipID"]);
        if (shipId <= 0) shipId = fallbackShipId;
        var ownerKind = Text(row["ownerKind"]).Equals("corporation", StringComparison.OrdinalIgnoreCase)
            ? InsuranceOwnerKind.Corporation
            : InsuranceOwnerKind.Character;
        var ownerId = Integer(row["ownerID"]);
        var typeId = Integer(row["typeID"]);
        if (shipId <= 0 || ownerId <= 0 || typeId <= 0)
            return null;
        return new InsuranceContractSnapshot(
            Integer(row["contractID"]), shipId, typeId, ownerId, ownerKind,
            Number(row["fraction"]), Integer(row["startDate"]), Integer(row["endDate"]),
            Text(row["status"]) is { Length: > 0 } status ? status : "active");
    }

    private static long Integer(JsonNode? value) =>
        long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer) ? integer : 0;

    private static double Number(JsonNode? value) =>
        double.TryParse(value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : 0;

    private static string Text(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : "";
}
