using Eve.Crimewatch;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;
using Eve.Universe;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    public const int NeedlejackTraceType = 53451;
    private static readonly Lazy<Task<long?>> TraceDecay = new(() =>
        ClientGateRules.FilamentDecayMsAsync(Environment.GetEnvironmentVariable(ClientStaticData.DirectoryVariable), NeedlejackTraceType));

    // Without the full client export, close the gate when the linked pilots' activation timer ends.
    public static async Task<long> FilamentLifetimeMsAsync() => await TraceDecay.Value ?? CombatState.PvpDurationMs;

    public Func<ClientSession, long, CancellationToken, Task<PyValue>>? JumpThroughFilament { get; set; }

    public async Task ShowFilamentAsync(DeployedRecord trace, long now, CancellationToken cancellationToken)
    {
        if (trace.ExpiresAtMs <= now)
            return;
        var id = trace.DeployableId;
        var placement = new SimDeployed(trace.SolarSystemId, id, trace.Name, trace.TypeId, trace.GroupId, trace.Position,
            trace.Radius, trace.OwnerId, trace.CorporationId, trace.AllianceId, trace.ShipId, trace.ExpiresAtMs - now);
        var created = trace.ExpiresAtMs - await FilamentLifetimeMsAsync();
        if (!await _sim.QueueOneWayAsync(placement, cancellationToken)
            || !await _sim.TrySetSlimFieldAsync(id, "activate_comp_durationSeconds", new SimSlimInt((trace.ActivateAtMs - created) / 1000), cancellationToken)
            || !await _sim.TrySetSlimFieldAsync(id, "component_decay", new SimSlimInt(Py.FileTimeFromUnixMs(trace.ExpiresAtMs)), cancellationToken))
            throw new SimUnavailableException("Could not publish the filament trace.");
        await SetFilamentActiveAsync(trace, _nowUnixMs(), cancellationToken);
    }

    internal async Task SetFilamentActiveAsync(DeployedRecord trace, long now, CancellationToken cancellationToken)
    {
        var active = trace.ActivateAtMs <= now;
        var state = new SimSlimTuple([new SimSlimBool(active), active ? new SimSlimNone() : new SimSlimInt(Py.FileTimeFromUnixMs(trace.ActivateAtMs))]);
        if (!await _sim.TrySetSlimFieldAsync(trace.DeployableId, "component_activate", state, cancellationToken))
            throw new SimUnavailableException("Could not update the filament trace.");
    }

    public async Task RemoveFilamentAsync(long traceId)
    {
        if (!await _sim.RemoveDeployedAsync(traceId))
            throw new SimUnavailableException("Could not remove the filament trace.");
    }
}
