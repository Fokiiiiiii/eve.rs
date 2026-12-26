using Eve.Marshal;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private async ValueTask<PyValue> ReadNpcCorporationMarketActivityAsync(long corporationId, CancellationToken token)
    {
        var stationIds = stations.All.Where(station => station.OwnerId == corporationId).Select(station => station.Id).ToArray();
        var quotes = await market.ReadNpcStationQuotesAsync(stationIds, token);
        if (quotes.Count == 0)
            return new PyList([]);

        var corporations = await sde.ReadAsync("npcCorporations", [corporationId], token);
        return NpcCorporationMarketActivity.Build(corporations.Count == 0 ? default : corporations[0].Doc, quotes);
    }
}
