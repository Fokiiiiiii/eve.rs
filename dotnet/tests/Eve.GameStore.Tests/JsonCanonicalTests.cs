using System.Text.Json.Nodes;

namespace Eve.GameStore.Tests;

public sealed class JsonCanonicalTests
{
    [Fact]
    public void Escaped_strings_and_decoded_strings_are_canonicalized_identically()
    {
        const string escaped = """{"z":"\u0061\u002f\u00E9\uD83D\uDE00","a":"\u000A\u0009\u0022\u005c"}""";
        const string literal = """{"a":"\n\t\"\\","z":"a/é😀"}""";
        var canonical = JsonCanonical.ToText(escaped);
        Assert.Equal(JsonCanonical.ToText(literal), canonical);
        var parsed = JsonNode.Parse(canonical)!;
        Assert.Equal("a/é😀", parsed["z"]!.GetValue<string>());
        Assert.Equal("\n\t\"\\", parsed["a"]!.GetValue<string>());
        Assert.Equal(canonical, JsonCanonical.ToText(canonical));
        Assert.NotEqual(JsonCanonical.ToText("\"a\""), JsonCanonical.ToText("\"A\""));
    }

    [Fact]
    public void Constructed_values_match_parsed_values_without_changing_the_source()
    {
        var constructed = new JsonObject
        {
            ["z"] = new JsonArray(JsonValue.Create(1L), JsonValue.Create(1.25m),
                JsonValue.Create(true), JsonValue.Create("é😀"), null),
            ["a"] = JsonValue.Create(false),
        };
        var before = constructed.ToJsonString();
        var expected = JsonCanonical.ToText("""{"a":false,"z":[1.0,1.250,true,"é😀",null]}""");
        Assert.Equal(expected, JsonCanonical.ToText(constructed));
        Assert.Equal(before, constructed.ToJsonString());
        Assert.NotEqual(expected, JsonCanonical.ToText("""{"a":false,"z":[1.25,1,true,"é😀",null]}"""));
    }

    [Fact]
    public void Constructed_scalar_values_and_null_are_supported()
    {
        Assert.Equal("1", JsonCanonical.ToText(JsonValue.Create(1)));
        Assert.Equal("1.25", JsonCanonical.ToText(JsonValue.Create(1.25d)));
        Assert.Equal("true", JsonCanonical.ToText(JsonValue.Create(true)));
        Assert.Equal("null", JsonCanonical.ToText((JsonNode?)null));
        Assert.Equal(JsonCanonical.ToText("\"a\""), JsonCanonical.ToText(JsonValue.Create("a")));
    }

    [Fact]
    public void Signed_zero_is_canonicalized_without_changing_nonzero_numbers()
    {
        Assert.Equal("[0,0,0,0,0,0]", JsonCanonical.ToText("[-0,-0.0,-0e5,0,-1e-400,1e-400]"));
        Assert.Equal("0", JsonCanonical.ToText(JsonValue.Create(-0.0d)));
        Assert.Equal("-1.25", JsonCanonical.ToText("-1.250"));
        Assert.Equal((-double.Epsilon).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            JsonCanonical.ToText("-5e-324"));
    }

    [Theory]
    [InlineData("\"\\uD800\"")]
    [InlineData("\"\\uDC00\"")]
    public void Invalid_unicode_escape_keeps_legacy_text(string json)
    {
        Assert.Equal(json, JsonCanonical.ToText(json));
    }
}
