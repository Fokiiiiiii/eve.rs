using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.GameStore;
using Eve.Services.Core;
using Npgsql;

namespace Eve.Host;

public static class PersistenceCharacterRpcReadModel
{
    private const long FileTimeEpochOffset = 116_444_736_000_000_000;
    private const long FileTimeTicksPerMillisecond = 10_000;

    public static JumpTimerState? ReadJumpTimers(JsonObject? character, DateTimeOffset? nowUtc = null)
    {
        if (character is null)
            return null;

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var timers = character["jumpTimers"] as JsonObject;
        var activation = ActiveTimer(FirstTruthy(
            timers?["jumpActivation"],
            timers?["jumpActivationExpireDate"],
            character["jumpActivation"],
            character["jumpActivationExpireDate"]), now);
        var fatigue = ActiveTimer(FirstTruthy(
            timers?["jumpFatigue"],
            timers?["jumpFatigueExpireDate"],
            character["jumpFatigue"],
            character["jumpFatigueExpireDate"]), now);
        if (activation is null && fatigue is null)
            return null;

        var updated = FileTime(FirstTruthy(
            timers?["lastUpdated"],
            timers?["lastUpdateDate"],
            character["jumpTimersLastUpdated"],
            character["lastJumpTimerUpdate"]));
        return new JumpTimerState(
            activation,
            fatigue,
            updated ?? FileTimeNow(now));
    }

    private const string NonDiminishingField = "nonDiminishingInjectionsRemaining";

    public static int ReadNonDiminishingInjections(JsonObject? table, long characterId) =>
        characterId > 0 ? ReadNonDiminishingCount(table?[characterId.ToString(CultureInfo.InvariantCulture)] as JsonObject) : 0;

    private static int ReadNonDiminishingCount(JsonObject? state)
    {
        if (!long.TryParse(state?[NonDiminishingField]?.ToString(),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var remaining))
            return 0;

        return (int)Math.Clamp(remaining, 0, int.MaxValue);
    }

    internal static async Task<int> UseNonDiminishingInjectionsAsync(PersistenceStore store, OwnerFence fence,
        NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, int quantity, CancellationToken cancellationToken)
    {
        const string table = "skillTradingState";
        var key = characterId.ToString(CultureInfo.InvariantCulture);
        var saved = await store.ReadRowAsync(connection, transaction, table, key, cancellationToken);
        var state = saved is null ? null : JsonNode.Parse(saved) as JsonObject;
        var remaining = ReadNonDiminishingCount(state);
        if (state is not null && remaining > 0 && quantity > 0)
        {
            state[NonDiminishingField] = remaining - Math.Min(remaining, quantity);
            await store.ApplyChangesAsync(connection, transaction, table, [new RowUpsert(key, state.ToJsonString())],
                [], fence, cancellationToken);
        }
        return remaining;
    }

    private static JsonNode? FirstTruthy(params JsonNode?[] values) => values.FirstOrDefault(IsTruthy);

    private static bool IsTruthy(JsonNode? value)
    {
        if (value is null)
            return false;
        if (value is JsonObject or JsonArray)
            return true;
        return value.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => double.TryParse(value.ToJsonString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var number) && number != 0 && !double.IsNaN(number),
            JsonValueKind.String => value.GetValue<string>().Length > 0,
            _ => false,
        };
    }

    private static long? ActiveTimer(JsonNode? value, DateTimeOffset nowUtc)
    {
        var fileTime = FileTime(value);
        if (fileTime is null || fileTime <= FileTimeEpochOffset)
            return null;
        var milliseconds = (fileTime.Value - FileTimeEpochOffset) / FileTimeTicksPerMillisecond;
        return milliseconds > nowUtc.ToUnixTimeMilliseconds() ? fileTime : null;
    }

    private static long? FileTime(JsonNode? value)
    {
        if (value is JsonObject { } wrapper && wrapper["type"]?.ToString() == "long")
            value = wrapper["value"];
        return long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
    }

    private static long FileTimeNow(DateTimeOffset nowUtc) =>
        nowUtc.ToUnixTimeMilliseconds() * FileTimeTicksPerMillisecond + FileTimeEpochOffset;
}
