using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

public sealed record SolarSystemInterferenceReading(double Level, long UpdatedAtMs, double Maximum, double FullDecaySeconds)
{
    // The client state uses the scale and tick from solarsysteminterference.const.
    internal const double ClientMaximum = 10_000;
    private const double ClientDecayTickSeconds = 25_200;
    internal const double ClientFullDecaySeconds = ClientMaximum * ClientDecayTickSeconds / 2_800;

    public SolarSystemInterferenceReading At(long nowMs)
    {
        var elapsedSeconds = Math.Max(0, nowMs - UpdatedAtMs) / 1000d;
        return this with
        {
            Level = Math.Max(0, Level - elapsedSeconds * Maximum / FullDecaySeconds),
            UpdatedAtMs = Math.Max(nowMs, UpdatedAtMs),
        };
    }

    public PyValue ToClientValue() => new PyObjectEx(
        ObjectExKind.Ex1,
        Py.Tuple(new PyToken("solarsysteminterference.solarsystemInterferenceState.SolarsystemInterferenceState"), Py.Tuple(
            Py.Number(Level * ClientMaximum / Maximum), Py.FileTimeLong(Py.FileTimeFromUnixMs(UpdatedAtMs)),
            Py.Number(ClientMaximum * ClientDecayTickSeconds / FullDecaySeconds),
            new PyReal(ClientDecayTickSeconds), new PyReal(ClientMaximum), new PyInt(0))),
        [], []);
}

[Service("solarsystemInterferenceMgr")]
public sealed partial class SolarSystemInterferenceMgrService(
    Func<int?, CancellationToken, ValueTask<IReadOnlyDictionary<int, SolarSystemInterferenceReading>>>? readInterferenceAsync = null,
    Func<long>? nowUnixMs = null)
{
    [Method("GetLocalInterferenceState")]
    public async ValueTask<PyValue> GetLocalInterferenceState(ServiceCall call)
    {
        var system = call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid") ?? 0;
        var readings = system is > 0 and <= int.MaxValue
            ? await ReadAsync((int)system, call.Cancellation).ConfigureAwait(false)
            : null;
        var now = Now();
        var reading = readings?.GetValueOrDefault((int)system);
        return (reading ?? new SolarSystemInterferenceReading(
            0, now, SolarSystemInterferenceReading.ClientMaximum, SolarSystemInterferenceReading.ClientFullDecaySeconds))
            .At(now).ToClientValue();
    }

    [Method("GetAllInterferenceBands")]
    public async ValueTask<PyValue> GetAllInterferenceBands(ServiceCall call)
    {
        var readings = await ReadAsync(null, call.Cancellation).ConfigureAwait(false);
        var now = Now();
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var (system, reading) in readings)
        {
            var ratio = reading.At(now).Level / reading.Maximum;
            if (ratio > 0)
                entries.Add(new(new PyInt(system), new PyStr(ratio > 0.66 ? "H" : ratio > 0.33 ? "M" : "L")));
        }
        return new PyDict(entries);
    }

    private ValueTask<IReadOnlyDictionary<int, SolarSystemInterferenceReading>> ReadAsync(int? system, CancellationToken token) =>
        readInterferenceAsync is null
            ? ValueTask.FromResult<IReadOnlyDictionary<int, SolarSystemInterferenceReading>>(
                new Dictionary<int, SolarSystemInterferenceReading>())
            : readInterferenceAsync(system, token);

    private long Now() => nowUnixMs?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
