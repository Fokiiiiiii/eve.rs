using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Data;
using Eve.Events;
using Eve.Ships;
using Npgsql;

namespace Eve.Host;

/// <summary>How fast the indices of a server move; 1 is the reference's own rate.</summary>
public sealed record SovDevelopmentIndexRates(double Gain = 1, double Decay = 1)
{
    public static SovDevelopmentIndexRates FromEnvironment(Func<string, string?> get)
    {
        double Rate(string name) => get(name) is not { Length: > 0 } text ? 1
            : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) && double.IsFinite(rate) && rate is >= 0 and <= 1000 ? rate
            : throw new InvalidOperationException($"{name} must be a number from 0 to 1000");
        return new SovDevelopmentIndexRates(Rate("EVE_SOV_INDEX_GAIN"), Rate("EVE_SOV_INDEX_DECAY"));
    }
}

/// <summary>The points of a system's two operational indices, with the daily losses up to <see cref="SettledMs"/> taken off.</summary>
public readonly record struct SovIndexPoints(long Military, long Industrial, long MilitaryGained, long IndustrialGained, long SettledMs);

/// <summary>
/// The rules of the military and industrial development index. The scale is the client's (<c>devIndexUtil.py</c>: 100,000 points an hour, 96 hours a level, five levels and the room above
/// the last). CCP publishes no gains; those and the daily loss of 24 hours are the reference's (<c>sovIndexActivity.js</c>).
/// </summary>
public static class SovIndexRules
{
    public const long LevelWidth = 100_000L * 96;
    public const long MaxPoints = LevelWidth * 6;
    public const long PointsPerNpcKill = 40_000;
    public const long PointsPerCubicMeter = 20;
    public const long DailyLoss = 100_000L * 24;

    private const long DayMs = 86_400_000;
    private const long LossTimeOfDayMs = 11 * 3_600_000L;

    /// <summary>The last 11:00 UTC at or before a time.</summary>
    public static long LossTimeBefore(long nowMs) => nowMs - (((nowMs - LossTimeOfDayMs) % DayMs) + DayMs) % DayMs;

    /// <summary>Takes off the loss of every 11:00 UTC that has passed. Nothing has to run at that time: whoever reads or changes the points settles them first.</summary>
    public static SovIndexPoints Settle(SovIndexPoints points, long nowMs, double decay)
    {
        var last = LossTimeBefore(nowMs);
        var days = (last - points.SettledMs) / DayMs;
        if (days <= 0)
            return points;
        var loss = (long)Math.Min(MaxPoints, days * Math.Round(DailyLoss * decay));
        return new SovIndexPoints(Math.Max(0, points.Military - loss), Math.Max(0, points.Industrial - loss), 0, 0, last);
    }

    public static SovIndexPoints Add(SovIndexPoints points, long military, long industrial) => points with
    {
        Military = Math.Min(MaxPoints, points.Military + military),
        Industrial = Math.Min(MaxPoints, points.Industrial + industrial),
        MilitaryGained = Math.Min(MaxPoints, points.MilitaryGained + military),
        IndustrialGained = Math.Min(MaxPoints, points.IndustrialGained + industrial),
    };

    /// <summary>Whether an index grows: more was gained since the last loss than the next one takes.</summary>
    public static bool Increasing(long gained, double decay) => gained > Math.Round(DailyLoss * decay);
}

/// <summary>
/// Raises the indices of claimed systems: the military one with the bounty kills of pilots, the industrial one with the volume they mine. The bus delivers each kill and mining cycle
/// once, and the points are written in that delivery's transaction. A system without a row has the points of the legacy <c>sovereignty</c> table, which are its start.
/// </summary>
public sealed class SovDevelopmentIndex(
    NpgsqlDataSource source, Func<string, CancellationToken, Task<JsonObject>> readTable, Func<int, CancellationToken, Task<double>> volumeOf,
    Func<long> nowMs, SovDevelopmentIndexRates rates, string schema = SovDevelopmentIndex.DefaultSchema,
    Action<int>? notifyChanged = null)
{
    public const string DefaultSchema = "sovereignty";
    public const string SubscriberName = "sovereignty.development-index";
    public const string NpcKilledTopic = "npc.killed";

    private sealed record Kill(long CharacterId, int SolarSystemId, decimal Bounty);

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema) =>
        Migrations.ApplyAsync(source, schema, Migrations.Embedded(typeof(SovDevelopmentIndex).Assembly, "SovereigntyMigrations"));

    public void Attach(EventBus events) => events.Subscribe(SubscriberName, [NpcKilledTopic, OreMinedEvent.Topic], RecordAsync);

    private string Q(string text) => Sql.In(schema, text);

    private async Task RecordAsync(EventContext context, CancellationToken cancellationToken)
    {
        if (context.Event.Topic == NpcKilledTopic)
        {
            if (context.Event.Payload<Kill>() is { CharacterId: > 0, Bounty: > 0 } kill)
                await AddAsync(context, kill.SolarSystemId, (long)(SovIndexRules.PointsPerNpcKill * rates.Gain), 0, cancellationToken);
        }
        else if (context.Event.Payload<OreMinedEvent>() is { CharacterId: > 0, Quantity: > 0 } mined)
        {
            var volume = mined.Quantity * await volumeOf(mined.OreTypeId, cancellationToken);
            await AddAsync(context, mined.SolarSystemId, 0, (long)Math.Min(SovIndexRules.MaxPoints, volume * SovIndexRules.PointsPerCubicMeter * rates.Gain), cancellationToken);
        }
    }

    internal async Task<bool> BoostAsync(int solarSystemId, CancellationToken ct)
    {
        if (((await readTable("sovereignty", ct))["systems"] as JsonObject)?[solarSystemId.ToString(CultureInfo.InvariantCulture)] is not JsonObject system
            || Number(system["allianceID"]) <= 0 || Number(system["infrastructureHubID"]) <= 0)
            return false;
        await using var connection = await source.OpenConnectionAsync(ct);
        await Sql.ExecuteAsync(connection, null, Q("""
            INSERT INTO {schema}.development_indices AS current
                (solar_system_id, military_points, industrial_points, military_gained, industrial_gained, settled_ms)
            VALUES ($1, $2, $2, 0, 0, $3)
            ON CONFLICT (solar_system_id) DO UPDATE SET military_points = $2, industrial_points = $2,
                military_gained = CASE WHEN current.settled_ms = $3 THEN current.military_gained ELSE 0 END,
                industrial_gained = CASE WHEN current.settled_ms = $3 THEN current.industrial_gained ELSE 0 END,
                settled_ms = $3
            """), ct, solarSystemId, SovIndexRules.MaxPoints, SovIndexRules.LossTimeBefore(nowMs()));
        return true;
    }

    private async Task AddAsync(EventContext context, int solarSystemId, long military, long industrial, CancellationToken cancellationToken)
    {
        if (military <= 0 && industrial <= 0)
            return;
        if (((await readTable("sovereignty", cancellationToken))["systems"] as JsonObject)?[solarSystemId.ToString(CultureInfo.InvariantCulture)] is not JsonObject system
            || Number(system["allianceID"]) <= 0 || Number(system["infrastructureHubID"]) <= 0)
            return;
        var legacy = system["devIndices"] as JsonObject;
        await Sql.ExecuteAsync(context.Connection, context.Transaction, Q("""
            INSERT INTO {schema}.development_indices (solar_system_id, military_points, industrial_points, military_gained, industrial_gained, settled_ms)
            VALUES ($1, $2, $3, 0, 0, $4) ON CONFLICT DO NOTHING
            """), cancellationToken, solarSystemId, Points(legacy?["militaryPoints"]), Points(legacy?["industrialPoints"]), SovIndexRules.LossTimeBefore(nowMs()));
        SovIndexPoints points;
        await using (var command = Sql.Command(context.Connection, context.Transaction, Q(Select + " WHERE solar_system_id = $1 FOR UPDATE"), solarSystemId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            points = PointsOf(reader);
        }
        var previous = points;
        points = SovIndexRules.Add(SovIndexRules.Settle(points, nowMs(), rates.Decay), military, industrial);
        if (points == previous)
            return;
        await Sql.ExecuteAsync(context.Connection, context.Transaction, Q("""
            UPDATE {schema}.development_indices
            SET military_points = $2, industrial_points = $3, military_gained = $4, industrial_gained = $5, settled_ms = $6 WHERE solar_system_id = $1
            """), cancellationToken, solarSystemId, points.Military, points.Industrial, points.MilitaryGained, points.IndustrialGained, points.SettledMs);
        context.AfterCommit(_ =>
        {
            notifyChanged?.Invoke(solarSystemId);
            return Task.CompletedTask;
        });
    }

    private const string Select =
        "SELECT solar_system_id, military_points, industrial_points, military_gained, industrial_gained, settled_ms FROM {schema}.development_indices";

    private static SovIndexPoints PointsOf(NpgsqlDataReader reader) =>
        new(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));

    private static long Number(JsonNode? value) => value?.GetValueKind() == JsonValueKind.Number && value.AsValue().TryGetValue(out long number) ? number : 0;

    private static long Points(JsonNode? value) => Math.Clamp(Number(value), 0, SovIndexRules.MaxPoints);

    /// <summary>The indices of the systems that gained points, as they are now.</summary>
    public async Task<IReadOnlyDictionary<long, SovIndexPoints>> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q(Select));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var systems = new Dictionary<long, SovIndexPoints>();
        while (await reader.ReadAsync(cancellationToken))
            systems.Add(reader.GetInt32(0), SovIndexRules.Settle(PointsOf(reader), nowMs(), rates.Decay));
        return systems;
    }

    public bool Increasing(long gained) => SovIndexRules.Increasing(gained, rates.Decay);
}
