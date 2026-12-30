using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eve.GameStore;

/// <summary>
/// A canonical text of a JSON value: object keys sorted, numbers as doubles.
/// Two documents are equal here when they mean the same thing whatever their key
/// order or number formatting, which is what stored and re-read documents need
/// (PostgreSQL jsonb reorders keys and normalises whitespace).
/// </summary>
public static class JsonCanonical
{
    public static string ToText(JsonNode? node)
    {
        var builder = new StringBuilder();
        Write(builder, node);
        return builder.ToString();
    }

    public static string ToText(string json) => ToText(JsonNode.Parse(json));

    private static void Write(StringBuilder builder, JsonNode? node)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case JsonObject obj:
                builder.Append('{');
                var first = true;
                foreach (var (key, value) in obj.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }
                    first = false;
                    builder.Append(JsonSerializer.Serialize(key)).Append(':');
                    Write(builder, value);
                }
                builder.Append('}');
                break;
            case JsonArray array:
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }
                    Write(builder, array[i]);
                }
                builder.Append(']');
                break;
            case JsonValue value:
                if (!value.TryGetValue<JsonElement>(out var element))
                {
                    Write(builder, JsonNode.Parse(value.ToJsonString()));
                    break;
                }

                builder.Append(element.ValueKind switch
                {
                    JsonValueKind.Number => CanonicalNumber(element),
                    JsonValueKind.String => CanonicalString(element),
                    _ => element.GetRawText(),
                });
                break;
        }
    }

    private static string CanonicalNumber(JsonElement element)
    {
        var number = element.GetDouble();
        return number == 0d ? "0" : number.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string CanonicalString(JsonElement element)
    {
        string? value;
        try
        {
            value = element.GetString();
        }
        catch (InvalidOperationException)
        {
            // Preserve the legacy spelling of an undecodable string token.
            return element.GetRawText();
        }
        return JsonSerializer.Serialize(value);
    }
}
