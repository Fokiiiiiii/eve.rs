using System.Text.Json;
using Eve.Market;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host;

internal static class NpcCorporationMarketActivity
{
    internal static PyList Build(JsonElement corporation, IReadOnlyList<MarketOrder> stationQuotes)
    {
        var tradeSides = new Dictionary<int, bool>();
        if (corporation.ValueKind == JsonValueKind.Object &&
            corporation.TryGetProperty("corporationTrades", out var trades) && trades.ValueKind == JsonValueKind.Array)
        {
            foreach (var trade in trades.EnumerateArray())
            {
                if (trade.TryGetProperty("_key", out var key) && key.ValueKind == JsonValueKind.Number &&
                    key.TryGetInt32(out var typeId) && typeId > 0 &&
                    trade.TryGetProperty("_value", out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetDouble(out var coefficient) && double.IsFinite(coefficient) && coefficient != 0)
                    tradeSides[typeId] = coefficient < 0;
            }
        }

        var rows = new List<PyValue>();
        foreach (var type in stationQuotes.Where(order => !tradeSides.TryGetValue(order.TypeId, out var bid) || order.Bid == bid)
                     .GroupBy(order => order.TypeId).OrderBy(group => group.Key))
        {
            var sell = type.FirstOrDefault(order => !order.Bid);
            var buy = type.FirstOrDefault(order => order.Bid);
            rows.Add(Py.KeyVal(
                ("typeID", new PyInt(type.Key)),
                ("sellPrice", Price(sell)), ("sellQuantity", Quantity(sell)),
                ("sellDate", Date(sell)), ("sellStationID", StationId(sell)),
                ("buyPrice", Price(buy)), ("buyQuantity", Quantity(buy)),
                ("buyDate", Date(buy)), ("buyStationID", StationId(buy))));
        }

        return new PyList(rows);
    }

    private static PyValue Price(MarketOrder? order) => order is null ? PyNone.Instance : new PyReal((double)order.Price);
    private static PyValue Quantity(MarketOrder? order) => order is null ? PyNone.Instance : Py.Number(order.VolumeRemaining);
    private static PyValue Date(MarketOrder? order) => order is null ? PyNone.Instance : Py.FileTimeLong(Py.FileTimeFromUnixMs(order.IssuedMs));
    private static PyValue StationId(MarketOrder? order) => order is null ? PyNone.Instance : Py.Number(order.Location.StationId);
}
