using Eve.Marshal;

namespace Eve.Host.Tests;

internal static class ClientRow
{
    public static (PyList Columns, PyList Values) Decode(PyValue reply)
    {
        var row = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(reply)));
        Assert.Equal(ObjectExKind.Ex2, row.Kind);
        var constructor = Assert.IsType<PyTuple>(row.Header).Items;
        Assert.Equal(2, constructor.Count);
        Assert.Equal(new PyToken("carbon.common.script.sys.row.Row"), Assert.Single(Assert.IsType<PyTuple>(constructor[0]).Items));
        var args = Assert.IsType<PyTuple>(constructor[1]).Items;
        Assert.Equal(2, args.Count);
        var columns = Assert.IsType<PyList>(args[0]);
        var values = Assert.IsType<PyList>(args[1]);
        Assert.Equal(columns.Items.Count, values.Items.Count);
        return (columns, values);
    }
}
