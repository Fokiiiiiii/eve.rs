using Eve.Marshal;

namespace Eve.Services.Tests;

public sealed class RpcDiagnosticsTests
{
    [Fact]
    public void Argument_logging_limits_the_number_and_length_of_rendered_values()
    {
        var args = new PyValue[] { new PyToken(new string('x', 10_000)), new PyInt(1), new PyInt(2),
            new PyInt(3), new PyInt(4), new PyInt(5), new PyInt(6), new PyInt(7), new PyStr("omitted") };

        var text = RpcDiagnostics.Args(args);

        Assert.Contains("token:" + new string('x', 40) + "...", text);
        Assert.Contains("int(7)", text);
        Assert.DoesNotContain("omitted", text);
        Assert.EndsWith("+1]", text);
    }

    [Fact]
    public void Object_and_substream_wrappers_use_the_same_depth_limit_as_collections()
    {
        PyValue value = new PyStr("omitted");
        for (var i = 0; i < 10; i++)
            value = new PyObject(new PyStr("wrapper"), new PySubStream(value));

        var text = RpcDiagnostics.Describe(value);

        Assert.StartsWith("object(str'wrapper', substream(", text);
        Assert.Contains("substream[0]", text);
        Assert.DoesNotContain("omitted", text);
    }
}
