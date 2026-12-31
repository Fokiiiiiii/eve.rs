using System.Globalization;
using System.Text.Json.Nodes;

namespace Eve.Data;

/// <summary>What a stored JSON document says. The game store's tables hold numbers both as numbers and as text.</summary>
public static class StoredJson
{
    public static long Integer(JsonNode? node, long fallback = 0) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) ||
        long.TryParse(node?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number : fallback;

    public static double Number(JsonNode? node, double fallback = 0) =>
        double.TryParse(node?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number : fallback;

    /// <summary>The text of a string; empty for anything else.</summary>
    public static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}
