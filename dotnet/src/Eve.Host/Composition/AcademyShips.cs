using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Universe;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private async Task<AcademyShipService> AcademyShipsAsync()
    {
        var directory = Env(ClientStaticData.DirectoryVariable, "");
        var offers = new Dictionary<int, AcademyOffer>();
        if (ClientStaticData.ExportPath(directory, "academyShipAuthority.json") is { } authority)
        {
            await using var stream = File.OpenRead(authority);
            offers = await ReadAcademyAuthorityAsync(stream);
        }
        // The setup export has plain JSONL files together. The client SDE export compresses them under native/.
        foreach (var (folder, suffix) in new[] { ("native/", ".jsonl.gz"), ("", ".jsonl") })
        {
            if (offers.Count > 0)
                break;
            if (ClientStaticData.ExportPath(directory, $"{folder}academyship{suffix}") is not { } academy ||
                ClientStaticData.ExportPath(directory, $"{folder}fittings{suffix}") is not { } fittings)
                continue;
            await using var keys = File.OpenRead(academy);
            await using var rows = File.OpenRead(fittings);
            offers = await ReadAcademyOffersAsync(keys, rows, compressed: suffix == ".jsonl.gz");
        }
        if (offers.Count == 0)
            offers = ReadAcademyAuthority(await ReadGameStoreRawAsync("academyShipAuthority", CancellationToken.None));
        if (offers.Count == 0)
            Console.Error.WriteLine("eve-host: no academy ship fittings found in the client export or academyShipAuthority");
        return new AcademyShipService(ships, dogma, stations, offers);
    }

    internal static async Task<Dictionary<int, AcademyOffer>> ReadAcademyAuthorityAsync(Stream stream) =>
        ReadAcademyAuthority(await JsonNode.ParseAsync(stream));

    private static Dictionary<int, AcademyOffer> ReadAcademyAuthority(JsonNode? table)
    {
        var offers = new Dictionary<int, AcademyOffer>();
        if (table?["offers"] is JsonArray records)
            foreach (var row in records)
            {
                if (row is not JsonObject record)
                    return [];
                var offer = ReadAcademyOffer(record.DeepClone().AsObject());
                if (!Complete(offer) || !offers.TryAdd(offer.FittingId, offer))
                    return [];
            }
        return offers;
    }

    // academyships/common/offer.py:13-19 joins the two client tables by fitting ID.
    internal static async Task<Dictionary<int, AcademyOffer>> ReadAcademyOffersAsync(
        Stream academy, Stream fittings, bool compressed = true)
    {
        var keys = new HashSet<int>();
        await foreach (var row in ClientGateRules.RowsAsync(academy, CancellationToken.None, compressed))
            if (row.TryGetProperty("_key", out var key) &&
                (!int.TryParse(key.ToString(), out var id) || id <= 0 || !keys.Add(id)))
                return [];
        var offers = new Dictionary<int, AcademyOffer>();
        await foreach (var row in ClientGateRules.RowsAsync(fittings, CancellationToken.None, compressed))
        {
            if (!row.TryGetProperty("_key", out var key) || !int.TryParse(key.ToString(), out var id) || !keys.Contains(id))
                continue;
            var offer = ReadAcademyOffer(JsonObject.Create(row)!, id);
            if (!Complete(offer) || !offers.TryAdd(offer.FittingId, offer))
                return [];
        }
        // repository.py:55-57 lists every client offer. Let the host try the next source if the join is incomplete.
        return offers.Count == keys.Count ? offers : [];
    }

    private static bool Complete(AcademyOffer offer) =>
        offer is { FittingId: > 0, ShipTypeId: > 0, Modules.Length: > 0 } &&
        offer.Modules.Concat(offer.Cargo).All(item => item is { TypeId: > 0, Amount: > 0 });

    // evefitting/fitting.py:25-32 and academyShipData.js:32-50.
    internal static AcademyOffer ReadAcademyOffer(JsonObject data, int? fittingId = null)
    {
        if (fittingId is { } id)
            data["fittingID"] = id;
        if (data["shouldOnlineModules"] is JsonValue flag && flag.TryGetValue<int>(out var number))
            data["shouldOnlineModules"] = number == 1;
        var offer = data.Deserialize<AcademyOffer>(JsonSerializerOptions.Web)!;
        return offer with { Modules = offer.Modules ?? [], Cargo = offer.Cargo ?? [] };
    }
}
