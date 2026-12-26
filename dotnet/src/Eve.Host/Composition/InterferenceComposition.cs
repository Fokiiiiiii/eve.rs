using Eve.Marshal;
using Eve.Services.Core;
using Eve.Services.Space.Beacons;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private AnalysisBeaconStore interferenceStore = null!;

    private async ValueTask<IReadOnlyDictionary<int, SolarSystemInterferenceReading>> ReadInterferenceAsync(
        int? systemId, CancellationToken token)
    {
        var rows = await interferenceStore.ReadInterferenceAsync(systemId, token);
        var readings = rows.ToDictionary(row => row.Key, row => Reading(row.Value.Amount, row.Value.UpdatedAtMs));
        if (systemId is { } id)
            readings.TryAdd(id, Reading(0, now()));
        return readings;
    }

    private static SolarSystemInterferenceReading Reading(double amount, long updatedAtMs) =>
        new(amount, updatedAtMs, AnalysisBeaconRules.MaximumSignalInterference,
            AnalysisBeaconRules.SignalInterferenceFullDecay.TotalSeconds);

    private void NotifyInterferenceChanged(int systemId, double amount, long updatedAtMs) =>
        SendAtSystems([systemId], "OnSolarsystemInterferenceChanged", new PyInt(systemId),
            Reading(amount, updatedAtMs).ToClientValue());
}
