using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    Task<Eve.Relations.Affiliation> AffiliationOfAsync(long character, CancellationToken token) =>
        foundations.Relations.AffiliationOfAsync(character, cancellationToken: token);

    Task<JsonObject> ReadGameStoreTableAsync(string table, CancellationToken token) =>
        table == "structures" ? ReadStructuresAsync(token) : ReadGameStoreRawAsync(table, token);

    Task<JsonObject> ReadGameStoreRawAsync(string table, CancellationToken token) =>
        PersistenceReadHelpers.ReadOptionalTableAsync(
            (name, cancellation) => mailStore.LoadTableAsync(name, createIfMissing: false, cancellation),
            table,
            token);

    static long CharMgrJsonLong(JsonNode? value) =>
        long.TryParse(value?.ToString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0;

    static PyValue CharMgrJsonToPy(JsonNode? node) =>
        Py.JsonNodeToPyValue(node, JsonIntegerWireType.Compact);

    static long CharMgrKillmailTime(JsonObject row)
    {
        var value = row["killmailTime"]?.ToString();
        if (long.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var unixMs))
            return unixMs;
        return DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var timestamp)
            ? timestamp.ToUnixTimeMilliseconds()
            : 0;
    }

    async ValueTask<IReadOnlyList<PyValue>> ReadRecentShipKillmailPageAsync(
        long characterId, int num, long beforeKillId, CancellationToken cancellationToken)
    {
        if (characterId <= 0 || num <= 0 || beforeKillId < 0)
            return [];
        var page = await mailStore.ReadKillmailHistoryAsync(
            KillmailHistory.Character, characterId, Math.Min(num, 1000), beforeKillId, cancellationToken);
        return PackRecentShipKillmails(page);
    }

    internal static IReadOnlyList<PyValue> PackRecentShipKillmails(IEnumerable<(long Id, JsonObject Record)> records)
    {
        var page = new List<JsonObject>();
        foreach (var (id, record) in records)
        {
            var row = record;
            if (row["killID"] is null)
            {
                row = (JsonObject)record.DeepClone();
                row["killID"] = id;
            }
            page.Add(row);
        }
        return PersistenceCharMgrReadModel.PackKillmailRows(page, CharMgrJsonToPy);
    }

    async ValueTask<IReadOnlyList<PyValue>> ReadRecentCorporationKillmailPageAsync(
        long corporationId, bool losses, int limit, long? startKillId, CancellationToken cancellationToken)
    {
        if (corporationId <= 0)
            return [];
        var page = await mailStore.ReadKillmailHistoryAsync(
            losses ? KillmailHistory.CorporationLosses : KillmailHistory.CorporationKills,
            corporationId, limit, startKillId ?? 0, cancellationToken);
        return page.Select(entry =>
        {
            var (id, row) = entry;
            row["killID"] ??= JsonValue.Create(id);
            if (row["killTime"] is null && CharMgrKillmailTime(row) is > 0 and var unixMs)
                row["killTime"] = JsonValue.Create(DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToFileTime());
            return CharMgrJsonToPy(row);
        }).ToArray();
    }

      async ValueTask<long> ReadCharacterAllyBaseCostAsync(long characterId,CancellationToken cancellationToken)
      {
          const int diplomaticRelationsTypeId = 3368;
          const int baseCostAttributeId = 1820;
          const int modifierAttributeId = 1821;
          const double defaultBaseCost = 10_000_000;
          var attributes = dogma.Type(diplomaticRelationsTypeId)?.Attributes;
          var baseCost = attributes is not null && attributes.TryGetValue(baseCostAttributeId,out var baseAttribute) &&
              double.IsFinite(baseAttribute)
              ? Math.Round(baseAttribute*100,MidpointRounding.AwayFromZero)/100
              : defaultBaseCost;
          var modifier = attributes is not null && attributes.TryGetValue(modifierAttributeId,out var modifierAttribute) &&
              double.IsFinite(modifierAttribute)
              ? Math.Round(modifierAttribute*100,MidpointRounding.AwayFromZero)/100
              : 0;
          await using var connection = await source.OpenConnectionAsync(cancellationToken);
          await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
          var skillLevel = await skills.LevelAsync(connection,transaction,characterId,diplomaticRelationsTypeId,cancellationToken);
          await transaction.CommitAsync(cancellationToken);
          var multiplier = Math.Max(0,1+(modifier*skillLevel)/100);
          return Math.Max(0,(long)Math.Round(baseCost*multiplier,MidpointRounding.AwayFromZero));
      }

    async ValueTask<string?> ReadCharacterDescriptionAsync(long characterId, CancellationToken cancellationToken)
    {
        if (characterId <= 0)
            return null;
        var key = characterId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var json = await mailStore.ReadRowAsync("characters", key, cancellationToken);
        return json is not null && JsonNode.Parse(json) is JsonObject row && row["description"] is JsonValue value &&
            value.TryGetValue<string>(out var description) ? description : null;
    }

    async ValueTask WriteCharacterDescriptionAsync(long characterId, string description, CancellationToken cancellationToken)
    {
        if (characterId <= 0)
            throw new ArgumentOutOfRangeException(nameof(characterId));
        var key = characterId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var write = mailCache.Write("characters", $"/{key}/description", JsonValue.Create(description));
        if (!write.Success)
            throw new InvalidOperationException($"Could not persist character {characterId} description: {write.ErrorMsg}");
        for (var attempt = 0; attempt < 500; attempt++)
        {
            await mailCache.FlushTableAsync("characters", cancellationToken);
            if (await ReadCharacterDescriptionAsync(characterId, cancellationToken) == description)
                return;
            await Task.Delay(10, cancellationToken);
        }
        throw new TimeoutException($"Character {characterId} description did not become durable.");
    }

    async ValueTask<double> ReadCharacterSecurityStatusAsync(long characterId, CancellationToken cancellationToken) =>
        await securityStatusOf(characterId, cancellationToken);
}
