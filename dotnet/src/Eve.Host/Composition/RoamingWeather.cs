using System.Text.Json;
using Eve.Dogma;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Universe;

namespace Eve.Host;

internal sealed record RoamingWeatherPhase(long StartsAtMs, long EndsAtMs, int CenterSystemId,
    int StrongBeaconTypeId, int StrongJumps, int WeakJumps);

internal sealed class RoamingWeather
{
    private const string JobKind = "space.roaming-weather.advance";
    private const string JobKey = "plan";
    private const string RefreshJob = "space.roaming-weather.refresh-ship";
    private sealed record RefreshDue(ulong SessionId, long ShipId);
    private const int CenterScene = 100;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // SDE 3396210: types in group 920 and system effects 8111–8114.
    private static readonly IReadOnlyDictionary<int, int> WeakBeacons = new Dictionary<int, int>
    {
        [56057] = 56064,
        [56059] = 56058,
        [56061] = 56060,
        [56063] = 56062,
    };

    private sealed record Area(RoamingWeatherPhase Phase, IReadOnlyDictionary<int, (int Scene, EffectDef Effect)> Systems);
    private readonly Area[] areas;
    private readonly long[] boundaries;
    private readonly Func<long> now;

    internal RoamingWeather(RoamingWeatherPhase[] plan, StargateGraph gates, SolarSystemCatalog systems,
        IReadOnlyDictionary<int, EffectDef> beacons, Func<long> now)
    {
        this.now = now;
        areas = plan.Select(phase =>
        {
            if (phase.StartsAtMs < 0 || phase.EndsAtMs <= phase.StartsAtMs
                || phase.StrongJumps < 0 || phase.WeakJumps < phase.StrongJumps || phase.WeakJumps > 10
                || systems.Get(phase.CenterSystemId) is null
                || !WeakBeacons.TryGetValue(phase.StrongBeaconTypeId, out var weak))
                throw new InvalidDataException("Invalid roaming weather phase.");

            var footprint = gates.JumpsFrom(phase.CenterSystemId)
                .Where(pair => pair.Value <= phase.WeakJumps && systems.Get(pair.Key) is not null)
                .ToDictionary(pair => pair.Key, pair => (CenterScene + pair.Value,
                    beacons[pair.Value <= phase.StrongJumps ? phase.StrongBeaconTypeId : weak]));
            return new Area(phase, footprint);
        }).ToArray();
        boundaries = [.. plan.SelectMany(phase => new[] { phase.StartsAtMs, phase.EndsAtMs }).Distinct().Order()];
    }

    private IEnumerable<Area> ActiveAt(long at) =>
        areas.Where(area => area.Phase.StartsAtMs <= at && at < area.Phase.EndsAtMs);

    internal IReadOnlyList<EffectDef> EffectsFor(int system) => EffectsAt(system, now());

    private EffectDef[] EffectsAt(int system, long at) =>
        [.. ActiveAt(at).Where(area => area.Systems.ContainsKey(system))
            .Select(area => area.Systems[system].Effect).DistinctBy(effect => effect.Id).OrderBy(effect => effect.Id)];

    internal PyValue MapRows() => Py.Rowset(["locationID", "sceneType"],
        ActiveAt(now()).SelectMany(area => area.Systems)
            .GroupBy(pair => pair.Key).OrderBy(group => group.Key)
            .Select(group => (PyValue)Py.Tuple(new PyInt(group.Key), new PyInt(group.Min(pair => pair.Value.Scene)))).ToArray());

    internal long? NextChangeAfter(long at)
    {
        foreach (var boundary in boundaries)
            if (boundary > at)
                return boundary;
        return null;
    }

    internal IReadOnlySet<int> ChangedSystems(long before, long after) =>
        ActiveAt(before).Concat(ActiveAt(after)).SelectMany(area => area.Systems.Keys).Distinct()
            .Where(system => !EffectsAt(system, before).SequenceEqual(EffectsAt(system, after))).ToHashSet();

    internal static async Task<RoamingWeather> StartAsync(DurableScheduler scheduler, string configuredPlan,
        StargateGraph gates, SolarSystemCatalog systems,
        Func<int[], Task<IReadOnlyDictionary<int, EffectDef>>> loadBeacons,
        Func<IReadOnlySet<int>, IReadOnlyList<(ulong SessionId, long ShipId)>> pilots,
        Func<ulong, long, CancellationToken, Task> refresh)
    {
        var job = await scheduler.FindAsync(JobKind, JobKey);
        var plan = job is not null ? Parse(job.PayloadJson) : configuredPlan.Length == 0 ? [] : Parse(configuredPlan);
        var typeIds = plan.SelectMany(phase =>
        {
            if (!WeakBeacons.TryGetValue(phase.StrongBeaconTypeId, out var weak))
                throw new InvalidDataException("Unknown roaming weather beacon.");
            return new[] { phase.StrongBeaconTypeId, weak };
        }).Distinct().ToArray();
        var weather = new RoamingWeather(plan, gates, systems, await loadBeacons(typeIds), () => scheduler.Now);
        scheduler.Register(RefreshJob, (context, ct) =>
        {
            var pilot = context.Payload<RefreshDue>()!;
            return refresh(pilot.SessionId, pilot.ShipId, ct);
        });
        scheduler.Register(JobKind, async (context, ct) =>
        {
            var affected = weather.ChangedSystems(context.ScheduledForMs - 1, context.NowMs);
            if (weather.NextChangeAfter(context.NowMs) is { } next)
                context.RunAgainAt(next);
            if (affected.Count == 0)
                return;
            foreach (var (sessionId, shipId) in pilots(affected))
                await context.ScheduleAsync(new JobSpec(RefreshJob, context.NowMs)
                {
                    Key = $"session:{sessionId}:ship:{shipId}",
                    Payload = new RefreshDue(sessionId, shipId),
                    OnDuplicate = OnDuplicate.Keep,
                }, ct);
        });
        if (job is null && weather.NextChangeAfter(scheduler.Now) is { } due)
            await scheduler.ScheduleAsync(new JobSpec(JobKind, due) { Key = JobKey, Payload = plan, OnDuplicate = OnDuplicate.Keep });
        return weather;
    }

    private static RoamingWeatherPhase[] Parse(string json) =>
        JsonSerializer.Deserialize<RoamingWeatherPhase[]>(json, Json) ?? throw new InvalidDataException("Missing roaming weather plan.");
}
