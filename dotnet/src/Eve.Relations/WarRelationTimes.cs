using System.Globalization;
using System.Text.Json;

namespace Eve.Relations;

/// <summary>Reads client FILETIME attributes and older millisecond timestamps from war relations.</summary>
public static class WarRelationTimes
{
    private const long FileTimeEpoch = 116_444_736_000_000_000L;

    public static bool IsHostile(Relation relation, long nowMs)
    {
        if (relation.SinceMs > nowMs || relation.UntilMs <= nowMs)
            return false;

        var attrs = relation.Attrs<JsonElement>();
        return !(ReadUnixMs(attrs, "timeStarted") >= nowMs) &&
            !(ReadUnixMs(attrs, "timeFinished") <= nowMs);
    }

    public static long? ReadUnixMs(JsonElement attrs, string name)
    {
        var time = ReadLong(attrs, name);
        return time >= 100_000_000_000_000_000L ? (time - FileTimeEpoch) / TimeSpan.TicksPerMillisecond : time;
    }

    public static long? ReadLong(JsonElement attrs, string name)
    {
        if (attrs.ValueKind != JsonValueKind.Object || !attrs.TryGetProperty(name, out var value))
            return null;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number > 0)
            return number;
        return value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text) &&
            text > 0 ? text : null;
    }
}
