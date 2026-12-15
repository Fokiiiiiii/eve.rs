using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Tests;

public sealed class PyJsonNodeConversionTests
{
    [Fact]
    public void Json_node_values_convert_equally_before_and_after_json_round_trip()
    {
        var timestampNode = JsonValue.Create(new DateTime(2026, 12, 15, 12, 30, 0, DateTimeKind.Utc))!;
        var timestamp = JsonSerializer.Deserialize<string>(timestampNode.ToJsonString())!;
        var node = new JsonObject
        {
            ["int"] = JsonValue.Create(588),
            ["long"] = JsonValue.Create(3_000_000_000L),
            ["short"] = JsonValue.Create((short)-7),
            ["byte"] = JsonValue.Create((byte)255),
            ["uint"] = JsonValue.Create(4_000_000_000U),
            ["float"] = JsonValue.Create(0.5F),
            ["double"] = JsonValue.Create(1.25D),
            ["decimal"] = JsonValue.Create(12.75M),
            ["true"] = JsonValue.Create(true),
            ["false"] = JsonValue.Create(false),
            ["string"] = JsonValue.Create("sample"),
            ["timestamp"] = timestampNode,
            ["null"] = null,
            ["nested"] = new JsonObject
            {
                ["value"] = JsonValue.Create((short)21),
                ["enabled"] = JsonValue.Create(false),
            },
            ["array"] = new JsonArray(
                JsonValue.Create((byte)1),
                null,
                new JsonObject { ["real"] = JsonValue.Create(2.5D) }),
        };
        var expected = Py.Dict(
            ("int", new PyInt(588)),
            ("long", new PyInt(3_000_000_000L)),
            ("short", new PyInt(-7)),
            ("byte", new PyInt(255)),
            ("uint", new PyInt(4_000_000_000L)),
            ("float", new PyReal(0.5)),
            ("double", new PyReal(1.25)),
            ("decimal", new PyReal(12.75)),
            ("true", PyBool.True),
            ("false", PyBool.False),
            ("string", new PyStr("sample")),
            ("timestamp", new PyStr(timestamp)),
            ("null", PyNone.Instance),
            ("nested", Py.Dict(("value", new PyInt(21)), ("enabled", PyBool.False))),
            ("array", new PyList([
                new PyInt(1),
                PyNone.Instance,
                Py.Dict(("real", new PyReal(2.5))),
            ])));

        Assert.Equal(expected, Py.JsonNodeToPyValue(node));
        Assert.Equal(expected, Py.JsonNodeToPyValue(JsonNode.Parse(node.ToJsonString())));
    }

    [Fact]
    public void Type_140_notification_data_keeps_an_integer_victim_ship_type()
    {
        var notification = new JsonObject
        {
            ["typeID"] = JsonValue.Create(140),
            ["data"] = new JsonObject
            {
                ["victimID"] = null,
                ["victimShipTypeID"] = JsonValue.Create(588),
                ["killMailID"] = JsonValue.Create(60),
                ["killMailHash"] = JsonValue.Create("sample-hash"),
            },
        };
        var expectedData = Py.Dict(
            ("victimID", PyNone.Instance),
            ("victimShipTypeID", new PyInt(588)),
            ("killMailID", new PyInt(60)),
            ("killMailHash", new PyStr("sample-hash")));

        Assert.Equal(expectedData, Py.JsonNodeToPyValue(notification["data"]));
        var parsed = JsonNode.Parse(notification.ToJsonString())!;
        Assert.Equal(expectedData, Py.JsonNodeToPyValue(parsed["data"]));
    }

    [Fact]
    public void Json_node_conversion_can_keep_large_character_manager_integers_as_py_long()
    {
        var node = JsonValue.Create(3_000_000_000L)!;
        var expected = new PyLong(3_000_000_000L);

        Assert.Equal(expected, Py.JsonNodeToPyValue(node, JsonIntegerWireType.Compact));
        Assert.Equal(expected, Py.JsonNodeToPyValue(JsonNode.Parse(node.ToJsonString()), JsonIntegerWireType.Compact));
        Assert.Equal(new PyInt(588), Py.JsonNodeToPyValue(JsonValue.Create(588), JsonIntegerWireType.Compact));
    }
}
