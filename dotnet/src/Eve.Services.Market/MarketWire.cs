using Eve.Marshal;
using Eve.Market;

namespace Eve.Services.Market;

public static class MarketWire
{
    private static readonly (string Name,int Type)[] Columns = [
        ("price",5),("volRemaining",20),("typeID",3),("range",3),("orderID",20),("volEntered",20),("minVolume",20),
        ("bid",3),("issueDate",64),("duration",3),("stationID",20),("regionID",3),("solarSystemID",3),("constellationID",3),("jumps",3)];
    private static readonly Descriptor OrderDescriptor = Descriptor.FromHeader(RowHeader(Columns));

    internal static PyValue RowHeader(IEnumerable<(string Name,int Type)> columns) => new PyObjectEx(ObjectExKind.Ex1,
        Py.Tuple(new PyToken("blue.DBRowDescriptor"),Py.Tuple(Py.Tuple([.. columns.Select(c => (PyValue)Py.Tuple(new PyStr(c.Name),new PyInt(c.Type)))]))),[],[]);

    internal static PyValue DbRowset(PyValue header,IEnumerable<(string Name,int Type)> columns,IEnumerable<PyValue> rows) =>
        new PyObject(new PyStr("eve.common.script.sys.rowset.Rowset"),Py.Dict(
            ("header",header),("columns",new PyList([.. columns.Select(c => (PyValue)new PyStr(c.Name))])),
            ("RowClass",new PyToken("blue.DBRow")),("lines",new PyList([.. rows]))));

    public static PyTuple Orders(MarketBook book,MarketTopology topology,MarketLocation viewer,long nowMs)
    {
        var distances = topology.DistancesFrom(viewer.SolarSystemId,
            book.Asks.Concat(book.Bids).Select(o => o.Location.SolarSystemId));
        return Py.Tuple(Rows(book.Asks),Rows(book.Bids));

        PyValue Rows(IReadOnlyList<MarketOrder> orders) => Py.CRowset(OrderDescriptor,orders.Select(o =>
        {
            var (issued,duration)=DisplayLifetime(o,nowMs);
            return new PyPackedRow(OrderDescriptor,[
                Py.Number((double)o.Price),new PyInt(o.VolumeRemaining),new PyInt(o.TypeId),new PyInt(MarketRules.RangeForClient(o.Range)),new PyLong(o.Id),
                new PyInt(o.VolumeEntered),new PyInt(o.MinimumVolume),new PyInt(o.Bid ? 1 : 0),new PyLong(Py.FileTimeFromUnixMs(issued)),
                new PyInt(duration),new PyLong(o.Location.StationId),new PyInt(o.Location.RegionId),new PyInt(o.Location.SolarSystemId),
                new PyInt(o.Location.ConstellationId),new PyInt(viewer.StationId > 0 && viewer.StationId == o.Location.StationId
                    ? -1 : distances[o.Location.SolarSystemId])]);
        }));
    }

    private static (long IssuedMs,int Duration) DisplayLifetime(MarketOrder order,long nowMs)
    {
        if (!order.IsNpc)
            return (order.IssuedMs,order.Duration);
        // Finite, persistent NPC stock stays on the book until sold. Advance its displayed term without resetting stock or priority.
        var duration=Math.Max(1,order.Duration);
        var period=duration*86_400_000L;
        var issued=order.IssuedMs;
        if (issued<=nowMs-period)
            issued=nowMs-(long)(((decimal)nowMs-issued)%period);
        return (issued,duration);
    }

    public static PyValue TransactionRow(MarketFill fill, bool bought)
    {
        // The client compares account IDs for direction, but names the division from keyID.
        var buyerAccountId = checked(fill.BuyerWallet * 16 + (fill.BuyerAccount - 1000));
        var sellerAccountId = checked(fill.SellerWallet * 16 + (fill.SellerAccount - 1000));
        if (buyerAccountId == sellerAccountId)
            sellerAccountId += 8; // Two legs of a fill through the same division.
        return Py.KeyVal(
            ("transactionID", new PyLong(fill.Id)),
            ("transactionDate", new PyLong(Py.FileTimeFromUnixMs(fill.TimeMs))),
            ("typeID", new PyInt(fill.TypeId)),
            ("quantity", new PyInt(fill.Quantity)),
            ("price", Py.Number((double)fill.Price)),
            ("stationID", new PyLong(fill.StationId)),
            ("locationID", new PyLong(fill.StationId)),
            ("buyerID", new PyLong(fill.BuyerId)),
            ("sellerID", new PyLong(fill.SellerId)),
            ("accountID", new PyLong(bought ? buyerAccountId : sellerAccountId)),
            ("buyerAccountID", new PyLong(buyerAccountId)),
            ("sellerAccountID", new PyLong(sellerAccountId)),
            ("journalRefID", new PyInt(-1)),
            ("keyID", new PyInt(bought ? fill.BuyerAccount : fill.SellerAccount)));
    }

    public static PyValue BestByOrder(MarketOrder order,long quantity) => Py.KeyVal(
        ("price",Py.Number(MarketRules.RoundIsk((double)order.Price))),
        ("volRemaining",Py.Number(quantity)),
        ("typeID",new PyInt(order.TypeId)),
        ("stationID",new PyLong(order.Location.StationId)));

    public static PyValue BestByOrderRow(MarketOrder order,long quantity) =>
        Py.Row(["price","volRemaining","typeID","stationID"],
        [
            Py.Number(MarketRules.RoundIsk((double)order.Price)),
            Py.Number(quantity),
            new PyInt(order.TypeId),
            new PyLong(order.Location.StationId),
        ]);
}

internal static class MarketHistoryWire
{
    private static readonly (string Name,int Type)[] Columns = [
        ("historyDate",64),("lowPrice",5),("highPrice",5),("avgPrice",5),("volume",20),("orders",3)];
    private static readonly PyValue Header = MarketWire.RowHeader(Columns);

    public static PyValue Rowset(IEnumerable<MarketHistory> rows) => MarketWire.DbRowset(Header,Columns,
        rows.Select(row => (PyValue)Py.Tuple(
                new PyLong(Py.FileTimeFromUnixMs(checked(row.UnixDay*86_400_000))),Py.Number((double)row.Low),
                Py.Number((double)row.High),Py.Number((double)row.Average),new PyLong(row.Volume),new PyInt(row.Orders))));

    /// <summary>
    /// History is split by calendar day: "old" holds prior days and "new" holds today (none when nothing traded today). The client fills
    /// missing days after the last "old" row, then appends "new".
    /// </summary>
    public static (PyValue Old,PyValue New) Pair(long nowMs,IEnumerable<MarketHistory> rows)
    {
        var today=nowMs/86_400_000;
        return (Rowset(rows.Where(row => row.UnixDay<today)),Rowset(rows.Where(row => row.UnixDay>=today)));
    }
}
