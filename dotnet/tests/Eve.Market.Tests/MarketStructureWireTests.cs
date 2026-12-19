using Eve.Marshal;
using Eve.Market;
using Eve.Services.Market;

namespace Eve.Market.Tests;

public sealed class MarketStructureWireTests
{
    [Fact]
    public void Order_rows_preserve_the_64_bit_structure_location_and_describe_it_as_a_long()
    {
        const long structureId=9_000_000_001_001;
        var location=new MarketLocation(structureId,30_000_001,20_000_001,10_000_001);
        var order=new MarketOrder(7,34,false,10m,2,2,1,MarketRules.RangeStation,location,123,90);
        var book = MarketWire.Orders(new MarketBook([order],[]),new MarketTopology([]),location,nowMs:123);
        var asks = Assert.IsType<PyObjectEx>(Assert.IsType<PyTuple>(
            MarshalCodec.Decode(MarshalCodec.Encode(book))).Items[0]);
        var row = Assert.IsType<PyPackedRow>(Assert.Single(asks.List));
        Assert.Equal(20L,row.Columns.Single(column => column.Name == "stationID").DbType);
        Assert.Equal(structureId,Number(row.Values[10]));
    }

    [Fact]
    public void Order_book_preserves_all_three_64_bit_quantities()
    {
        var location=new MarketLocation(60_000_001,30_000_001,20_000_001,10_000_001);
        const long quantity=(long)int.MaxValue+1;
        var order=new MarketOrder(7,34,true,10m,quantity+1,quantity+2,quantity,-1,location,10,90,true);
        var book=MarketWire.Orders(new MarketBook([],[order]),new MarketTopology([]),location,nowMs:10);
        var bids=Assert.IsType<PyObjectEx>(Assert.IsType<PyTuple>(
            MarshalCodec.Decode(MarshalCodec.Encode(book))).Items[1]);
        var row=Assert.IsType<PyPackedRow>(Assert.Single(bids.List));

        Assert.Equal(quantity+1,Number(row.Values[1]));
        Assert.Equal(quantity+2,Number(row.Values[5]));
        Assert.Equal(quantity,Number(row.Values[6]));
    }

    [Fact]
    public void Expired_npc_display_terms_renew_with_the_same_order_id_and_remaining_stock()
    {
        const long day=86_400_000;
        var location=new MarketLocation(60_000_001,30_000_001,20_000_001,10_000_001);
        var npc=new MarketOrder(7,34,false,10m,2,9,1,-1,location,10,1,true);
        var player=npc with { Id=8,IsNpc=false };
        var book=MarketWire.Orders(new MarketBook([npc,player],[]),new MarketTopology([]),location,nowMs:2*day+15);
        var rows=Assert.IsType<PyObjectEx>(book.Items[0]).List;
        var renewed=Assert.IsType<PyPackedRow>(rows[0]);

        Assert.Equal(new PyLong(Eve.Services.Py.FileTimeFromUnixMs(2*day+10)),renewed.Values[8]);
        Assert.Equal(new PyLong(7),renewed.Values[4]);
        Assert.Equal(new PyInt(2),renewed.Values[1]);
        Assert.Equal(new PyLong(Eve.Services.Py.FileTimeFromUnixMs(10)),Assert.IsType<PyPackedRow>(rows[1]).Values[8]);
    }

    [Fact]
    public void Region_best_order_summaries_preserve_structure_ids_as_longs_in_the_keyval_shape()
    {
        const long structureId=9_000_000_001_001;
        var order=new MarketOrder(7,34,false,10m,2,2,1,MarketRules.RangeStation,
            new MarketLocation(structureId,30_000_001,20_000_001,10_000_001),123,90);
        var summary=Assert.IsType<PyObject>(MarketWire.BestByOrder(order,2));
        var fields=Assert.IsType<PyDict>(summary.Args);
        PyValue Field(string name)=>fields.Entries.Single(entry=>entry.Key is PyStr key && key.Value==name).Value;

        Assert.Equal(new PyInt(34),Field("typeID"));
        Assert.Equal(new PyLong(structureId),Field("stationID"));
    }

    [Fact]
    public void Station_and_system_ask_rows_support_named_fields_and_sequence_unpacking_on_the_wire()
    {
        const long structureId=9_000_000_001_001;
        var order=new MarketOrder(7,34,false,10m,2,2,1,MarketRules.RangeStation,
            new MarketLocation(structureId,30_000_001,20_000_001,10_000_001),123,90);

        void AssertRow(PyObjectEx row)
        {
            Assert.Equal(ObjectExKind.Ex2,row.Kind);
            var constructor=Assert.IsType<PyTuple>(row.Header).Items;
            Assert.Equal(new PyToken("carbon.common.script.sys.row.Row"),Assert.Single(Assert.IsType<PyTuple>(constructor[0]).Items));
            var args=Assert.IsType<PyTuple>(constructor[1]).Items;
            var header=Assert.IsType<PyList>(args[0]);
            Assert.Equal(new[]{"price","volRemaining","typeID","stationID"},
                header.Items.Select(Eve.Macho.JsSemantics.PlainText));
            var line=Assert.IsType<PyList>(args[1]);
            Assert.Equal(4,line.Items.Count);
            Assert.Equal(10,Number(line.Items[0]));
            Assert.Equal(2,Number(line.Items[1]));
            Assert.Equal(34,Number(line.Items[2]));
            Assert.Equal(structureId,Number(line.Items[3]));
        }

        var summary=Assert.IsType<PyObjectEx>(MarketWire.BestByOrderRow(order,2));
        AssertRow(summary);
        AssertRow(Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(summary))));
    }

    private static long Number(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyReal number => (long)number.Value,
        _ => throw new InvalidOperationException($"expected a number, got {value.GetType().Name}"),
    };

}
