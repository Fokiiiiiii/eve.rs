using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>
/// The deployables the host keeps a record of (ADR 0012): a cynosural field the simulation says it lit. The record is the host's own, on its own clock: the
/// expiry sweep takes the field out when its time is up, and a restart puts a field back in space for what is left of its life. A record of a kind is run by its
/// entry in <see cref="_deployedExpiry"/> (one per kind, not an if chain).
/// </summary>
public sealed partial class SpaceContainers
{
    /// <summary>The record kind of a cynosural field (the only kind the simulation says it lit).</summary>
    internal const string CynoFieldKind = "cyno_field";

    public const string FilamentTraceKind = "needlejack_trace";

    /// <summary>The restore entries of the record kinds that have their own runtime (a CRAB): put back in space when a ship comes into the system, with what is left of the record's life.</summary>
    private readonly Dictionary<string, Func<DeployedRecord, long, Task>> _deployedRestore = new();

    /// <summary>The launch of a CRAB from the hold, set by the composition (<see cref="Beacons.AnalysisBeaconDirector.LaunchAsync"/>).</summary>
    public Func<ClientSession, long, CancellationToken, Task<long?>>? LaunchAnalysisBeacon { get; set; }

    public Func<SimStructureDamaged, CancellationToken, Task>? AnalysisBeaconDamagedAsync { get; set; }

    /// <summary>Deploys an Orbital Skyhook or a Mercenary Den, which have services of their own: the session, the item, its type and its group. Set by the composition.</summary>
    public Func<ClientSession, long, int, int, CancellationToken, Task<long?>>? LaunchOrbital { get; set; }

    public Func<ClientSession, long, long, CancellationToken, Task<long?>>? LaunchCustomsGantry { get; set; }

    /// <summary>
    /// Gives a record kind that has its own runtime its expiry (run by the sweep, before the record is forgotten) and its restore (run when a ship comes into the system).
    /// </summary>
    public void RegisterDeployedKind(string kind, Func<DeployedRecord, Task> expire, Func<DeployedRecord, long, Task> restore)
    {
        _deployedExpiry[kind] = expire;
        _deployedRestore[kind] = restore;
    }

    /// <summary>
    /// Whether a cynosural target is lit at <paramref name="now"/>: a cynosural field whose time is not up, or a Mobile Cynosural Beacon that is anchored (its
    /// activation time is past) and whose time is not up. The jump drive, the bridges and the conduit all take the same rule.
    /// </summary>
    internal static bool IsLitField(DeployedRecord field, long now) =>
        field.ExpiresAtMs > now && (field.Kind == CynoFieldKind || (field.Kind == BeaconKind && field.ActivateAtMs <= now));

    /// <summary>A cynosural field was lit: its record is kept until its time is up, for the life it had when it was lit.</summary>
    private async Task KeepDeployedAsync(SimDeployed lit)
    {
        if (_deployed is null)
        {
            return;
        }
        try
        {
            var now = _nowUnixMs();
            var record = new DeployedRecord(
                lit.DeployableId, CynoFieldKind, lit.SolarSystemId, lit.Name, lit.TypeId, lit.GroupId, [.. lit.Position], lit.Radius, lit.OwnerId, lit.CorporationId,
                lit.AllianceId, lit.ShipId, now + (long)lit.LifetimeMs, ActivateAtMs: now);
            await _deployed.SaveAsync(record);
            await AnnounceFieldAsync(record, true);
        }
        catch (Exception error)
        {
            _log?.Invoke($"the cynosural field {lit.DeployableId} was not kept: {error.Message}");
        }
    }

    /// <summary>
    /// Tells the fleet of a field's lighter that the field is lit (or gone): the client's jump menu lists the fields it is told of (track A6). Set by the composition;
    /// a failure to tell is logged and does not undo the record.
    /// </summary>
    public Func<DeployedRecord, bool, Task>? FieldAnnounced { get; set; }

    private async Task AnnounceFieldAsync(DeployedRecord field, bool lit)
    {
        if (FieldAnnounced is not { } announce)
        {
            return;
        }
        try
        {
            await announce(field, lit);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the cynosural field {field.DeployableId} was not announced: {error.Message}");
        }
    }

    /// <summary>
    /// A ship came into a system: the cynosural fields whose records say they are there and whose time is not up are put back in space, with the id they had and
    /// what is left of their life. A record whose time is up is left to the sweep.
    /// </summary>
    internal async Task RestoreDeployedAsync(int system)
    {
        if (_deployed is null)
        {
            return;
        }
        try
        {
            foreach (var (body, prop) in _designBodies.Values)
                if (body.SolarSystemId == system)
                    await GiveObjectAsync(body, prop, CancellationToken.None);
            await SweepBatteryControlsOnceAsync(CancellationToken.None);
            var now = _nowUnixMs();
            var restoredTower = false;
            foreach (var record in await _deployed.InSystemAsync(system))
            {
                if (record.ExpiresAtMs <= now)
                {
                    continue;
                }
                if (_deployedRestore.TryGetValue(record.Kind, out var restore))
                {
                    await restore(record, now);
                    continue;
                }
                if (record.Kind == AccelerationGateKind)
                {
                    // Always given: the reconciling job may have sent it before the system had a scene, and the simulation drops it then. A gate it has is not
                    // placed twice, and the job keeps the record while the dungeon runs.
                    await GiveAccelerationGateAsync(record, CancellationToken.None);
                    continue;
                }
                if (record.Kind == DeadspacePocketKind)
                {
                    // always given, for the reason of the gate above
                    await _sim.PlaceDeadspacePocketAsync(new SimPlaceDeadspacePocket(record.DeployableId, record.SolarSystemId, record.Name, record.Position, record.Radius));
                    continue;
                }
                if (record.Kind == SiteBeaconKind)
                {
                    // always given, for the reason of the gate above; one this host has not read yet is given by the reconciling job
                    await GiveSiteBeaconAsync(record, CancellationToken.None);
                    continue;
                }
                if (record.Kind is ControlTowerKind or StarbaseModuleKind)
                {
                    // POS structures share the persistent ball and state presentation; their association remains in the deployed row.
                    if (!await _sim.QueueOneWayAsync(new SimPlaceControlTower(
                        record.DeployableId, record.SolarSystemId, record.Name, record.TypeId, record.GroupId, record.Position, record.Radius, record.ActivateAtMs != NeverAnchored,
                        record.OwnerId, record.CorporationId, record.AllianceId, record.ShipId)))
                        return;
                    await PlaceStarbaseHealthAsync(record, CancellationToken.None);
                    await RestoreControlTowerSlimStateAsync(record, CancellationToken.None);
                    if (record.Kind == StarbaseModuleKind)
                        await RestoreBatteryHolderlessAsync(record.DeployableId, CancellationToken.None);
                    if (record.Kind == ControlTowerKind)
                    {
                        // a restarted simulation has none of the access a tower saved: it is told again, then an online tower's field is put back, and a field a
                        // stale record still holds is taken out
                        await SendSavedForceFieldAccessAsync(record, CancellationToken.None);
                        try
                        {
                            await ReconcileForceFieldAsync(record.DeployableId, CancellationToken.None);
                        }
                        catch (Exception error)
                        {
                            // a field the simulation refuses is logged, and the records of the system that follow are still put back
                            _log?.Invoke($"the force field of control tower {record.DeployableId} was not put back: {error.Message}");
                        }
                        restoredTower = true;
                    }
                    continue;
                }
                if (record.Kind == InhibitorKind)
                {
                    if (!await _sim.QueueOneWayAsync(new SimPlaceInhibitor(
                        record.DeployableId, record.SolarSystemId, record.Name, record.TypeId, record.GroupId, record.Position, record.Radius, record.RangeMeters,
                        record.ActivateAtMs <= now, record.OwnerId, record.CorporationId, record.AllianceId, record.ShipId)))
                        return;
                    continue;
                }
                if (record.Kind is MobileDepotKind or TractorKind or JumpUnitKind or ScanInhibitorKind)
                {
                    await PlaceUtilityAsync(record, now, CancellationToken.None);
                    continue;
                }
                if (record.Kind == DisruptorKind)
                {
                    // anchored when its record says so; a disruptor still waiting to anchor is anchored by its durable job, which outlives the restart
                    if (!await _sim.QueueOneWayAsync(new SimPlaceDisruptor(
                        record.DeployableId, record.SolarSystemId, record.Name, record.TypeId, record.GroupId, record.Position, record.Radius, record.RangeMeters,
                        record.ActivateAtMs <= now, record.OwnerId, record.CorporationId, record.AllianceId, record.ShipId)))
                        return;
                    continue;
                }
                if (record.Kind == ObservatoryKind)
                {
                    // anchored when its record says so; its ping job is durable and outlives the restart
                    if (!await _sim.QueueOneWayAsync(new SimPlaceObservatory(
                        record.DeployableId, record.SolarSystemId, record.Name, record.TypeId, record.GroupId, record.Position, record.Radius, record.ActivateAtMs <= now,
                        record.OwnerId, record.CorporationId, record.AllianceId, record.ShipId)))
                        return;
                    continue;
                }
                if (record.Kind == BeaconKind)
                {
                    if (!await _sim.QueueOneWayAsync(new SimPlaceCynoBeacon(
                        record.DeployableId, record.SolarSystemId, record.Name, record.TypeId, record.GroupId, record.Position, record.Radius, record.ActivateAtMs <= now,
                        record.OwnerId, record.CorporationId, record.AllianceId, record.ShipId)))
                        return;
                    continue;
                }
                if (record.Kind != CynoFieldKind)
                {
                    _log?.Invoke($"unknown deployed kind {record.Kind} for {record.DeployableId}; not restoring it as a cynosural field");
                    continue;
                }
                if (!await _sim.QueueOneWayAsync(new SimDeployed(
                    record.SolarSystemId, record.DeployableId, record.Name, record.TypeId, record.GroupId, record.Position, record.Radius, record.OwnerId,
                    record.CorporationId, record.AllianceId, record.ShipId, record.ExpiresAtMs - now)))
                    return;
            }
            // a restarted simulation is told each pilot's ship password match again, as the password save tells it
            if (restoredTower)
                await _space.RunInSystemPasswordGateAsync(system, async () =>
                {
                    await _space.RematchShipPasswordsAsync(system, CancellationToken.None);
                    return true;
                }, CancellationToken.None);
        }
        catch (Exception error)
        {
            _log?.Invoke($"what deployed lies in system {system} was not put back: {error.Message}");
        }
    }

    /// <summary>The POS battery control grants are swept once per composition, before the first restore reads them.</summary>
    private readonly SemaphoreSlim _batteryControlSweepGate = new(1, 1);
    private bool _batteryControlsSwept;

    /// <summary>
    /// The startup sweep of the POS battery control grants. A host restart leaves no pilot logged in, so a grant written before this composition started
    /// belongs to a host that has gone, and is deleted. A grant written after it belongs to a pilot of this host and is kept. Runs once per composition,
    /// before the first restore reads the records; a sweep that fails is tried again by the next restore.
    /// </summary>
    private async Task SweepBatteryControlsOnceAsync(CancellationToken cancellationToken)
    {
        if (_batteryControlsSwept || _deployed is null)
            return;
        await _batteryControlSweepGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_batteryControlsSwept)
                return;
            var released = await _deployed.ReleaseBatteryControlsGrantedBeforeAsync(_startedAtMs, cancellationToken).ConfigureAwait(false);
            _batteryControlsSwept = true;
            if (released.Count > 0)
                _log?.Invoke($"{released.Count} POS battery control grant(s) written before this start were released");
        }
        finally
        {
            _batteryControlSweepGate.Release();
        }
    }

    /// <summary>
    /// Places a restored POS battery that is online in the scene with no holder, when no pilot holds its grant. A battery with a grant is left alone: its
    /// holder's order placed it with that holder. Nothing is sent for a battery that is not online.
    /// </summary>
    private async Task RestoreBatteryHolderlessAsync(long batteryId, CancellationToken cancellationToken)
    {
        if (_deployed is null)
            return;
        var state = await _deployed.TowerStateAsync(batteryId, cancellationToken).ConfigureAwait(false);
        if (state is TowerOnline or TowerOnlining)
            await ClearBatteryHolderAsync(batteryId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The sweep's part for the records: each one whose time is up goes by its kind's entry, and the record is forgotten.</summary>
    private async Task ExpireDeployedAsync(long nowUnixMs)
    {
        if (_deployed is null)
        {
            return;
        }
        foreach (var due in await _deployed.DueAsync(nowUnixMs))
        {
            if (_deployedExpiry.TryGetValue(due.Kind, out var expire))
            {
                await expire(due);
            }
            if (await _deployed.GetAsync(due.DeployableId) is { } current && current.ExpiresAtMs > nowUnixMs)
            {
                continue;
            }
            await _deployed.RemoveAsync(due.DeployableId);
        }
    }

    /// <summary>A cynosural field whose time is up is taken out of space (the simulation removes it too, at the same time, and this is then a no-op).</summary>
    private async Task ExpireCynoFieldAsync(DeployedRecord due)
    {
        await _sim.RemoveDeployedAsync(due.DeployableId);
        await AnnounceFieldAsync(due, false);
    }
}
