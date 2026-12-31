using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Macho;
using Eve.Marshal;
using Eve.Inventory;
using Eve.Services;
using Eve.Services.Dogma;
using Eve.Services.Ships;
using Eve.Services.Space.Scanning;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>
/// The scanner probes of the ships in space (EVE.js <c>probeRuntimeState</c> and <c>Handle_LaunchProbes</c>): a launch from a probe launcher that the pilot has online
/// puts up to eight probes around the ship, each as a record and a ball in space; a probe is recalled, or leaves when its time is up, and the pilot is told.
/// </summary>
public sealed partial class SpaceProbes : ISpaceProbes
{
    /// <summary>The most probes a character controls in a system (EVE.js <c>MAX_ACTIVE_PROBES</c>).</summary>
    public const int MaxActiveProbes = 8;

    /// <summary>The ring a launch spreads its probes on, in metres (EVE.js <c>DEFAULT_LAUNCH_RING_RADIUS_METERS</c>).</summary>
    public const double LaunchRingRadiusMeters = 10_000;

    private const int LaunchRangeStep = 7;

    /// <summary>The state of an idle probe (EVE.js <c>probeStateIdle</c>, the client's <c>probeStateIdle</c>).</summary>
    private const int IdleState = 1;

    private readonly CharacterShips _ships;
    private readonly DogmaStatic _statics;
    private readonly PgProbeStore _store;
    private readonly SpaceSessions _space;
    private readonly ISimulation _sim;
    private readonly Func<long> _nowUnixMs;
    private readonly Action<string>? _log;

    /// <summary>Test seam: a restore waits here after it has read the records, before it places them (null in the host).</summary>
    internal Func<Task>? AfterRead { get; set; }
    /// <summary>One gate per solar system (see <see cref="Gate"/>).</summary>
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _gates = new();

    public SpaceProbes(
        CharacterShips ships, DogmaStatic statics, PgProbeStore store, SpaceSessions space, ISimulation sim, Func<long> nowUnixMs, Action<string>? log = null)
    {
        (_ships, _statics, _store, _space, _sim, _nowUnixMs, _log) = (ships, statics, store, space, sim, nowUnixMs, log);
        // a ship coming into a system finds the probes of the pilots there put back in space (their balls do not outlive a restart)
        space.SystemEntered += system => _ = RestoreAsync(system);
    }

    /// <summary>
    /// The probes whose records are still in their life in a system are put back in space when a ship comes into it: the same id, the place they were launched
    /// at and what is left of their life. The simulation keeps a ball that is already there as it is.
    /// </summary>
    public async Task RestoreAsync(int system, CancellationToken cancellationToken = default)
    {
        // held per system with the launches (see LaunchAsync): taken at once when the system is entered, so a launch that follows the entry waits for it
        var gate = Gate(system);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var records = await _store.InSystemAsync(system, _nowUnixMs(), cancellationToken);
            if (AfterRead is { } hold)
            {
                await hold();
            }
            foreach (var record in records)
            {
                if (!await _sim.QueueOneWayAsync(BallOf(record), cancellationToken))
                    return;
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"the scanner probes of system {system} were not put back: {error.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Serializes placement, replay and removal in a system so replay cannot tell the client about a probe that just left.</summary>
    private SemaphoreSlim Gate(int system) => _gates.GetOrAdd(system, _ => new SemaphoreSlim(1, 1));

    /// <summary>Puts a probe's ball in space where its record says it is (the type's name and radius, the pilot's ids).</summary>
    internal void PlaceBall(ScanProbeRecord record) => _sim.PlaceProbe(BallOf(record));

    private SimPlaceProbe BallOf(ScanProbeRecord record)
    {
        var type = _statics.Type(record.TypeId);
        var position = record.Position;
        SimProbeFlight? flight = null;
        if (record.Survey is { } survey)
        {
            var seconds = Math.Clamp(_nowUnixMs() - (record.ExpiresAtMs - survey.DelayMs), 0, survey.DelayMs) / 1000d;
            position = [.. position.Select((value, i) => value + seconds * survey.Velocity[i])];
            flight = new SimProbeFlight(survey.Velocity, record.Destination);
        }
        return new SimPlaceProbe(
            record.ProbeId, record.SolarSystemId, type?.Name ?? "Scanner Probe", record.TypeId, record.GroupId, position, RadiusOf(type),
            record.CharacterId, 0, 0, record.ShipId, flight);
    }

    internal async Task CompleteScanWarpAsync(long[] probeIds, long characterId, int system, int warpingState, int scanningState,
        CancellationToken cancellationToken)
    {
        var gate = Gate(system);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var arrived = await _store.ArriveForScanAsync(probeIds, characterId, system, _nowUnixMs(), warpingState, scanningState, cancellationToken);
            foreach (var record in arrived)
            {
                _sim.RemoveProbe(record.ProbeId);
                PlaceBall(record);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The offset of the <paramref name="index"/>th probe on the ring of <paramref name="count"/> (EVE.js <c>buildLaunchOffset</c>).</summary>
    internal static double[] RingOffset(int index, int count, double radius)
    {
        var angle = 2 * Math.PI * Math.Max(0, index) / Math.Max(1, count);
        return [Math.Cos(angle) * radius, 0, Math.Sin(angle) * radius];
    }

    public Task LaunchAsync(ClientSession session, long moduleId, int count, CancellationToken cancellationToken) =>
        LaunchCoreAsync(session, moduleId, count, null, cancellationToken);

    internal static int ProbesToLaunch(long loaded, int active) =>
        (int)Math.Min(loaded, Math.Max(0, MaxActiveProbes - active));

    internal async Task<CommandReply> LaunchToCapacityAsync(ClientSession session, long moduleId,
        Func<Task<CommandReply>> startCycle, CancellationToken cancellationToken) =>
        await LaunchCoreAsync(session, moduleId, MaxActiveProbes, startCycle, cancellationToken)
            ?? throw new InvalidOperationException("The launcher cycle returned no reply.");

    private async Task<CommandReply?> LaunchCoreAsync(ClientSession session, long moduleId, int count,
        Func<Task<CommandReply>>? startCycle, CancellationToken cancellationToken, ShipSnapshot? surveyFit = null)
    {
        // Expired records must not consume launch slots while the periodic sweep is pending.
        await SweepAsync(cancellationToken);
        var system = (int)(session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0);
        var gate = Gate(system);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await LaunchInSystemAsync(session, system, moduleId, count, startCycle, cancellationToken, surveyFit);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<CommandReply?> LaunchInSystemAsync(ClientSession session, int system, long moduleId, int count,
        Func<Task<CommandReply>>? startCycle, CancellationToken cancellationToken, ShipSnapshot? surveyFit)
    {
        if (session.CharacterId is not { } character || session.GetInt("shipid") is not { } shipId || shipId <= 0)
        {
            throw Refusal("DeniedShipChanged");
        }
        // the reference's order: in space first, then the launcher, its online state, its charge, the rounds asked for, and the cap
        if (system <= 0 || !IsCurrentPilot(session, character, shipId, system) ||
            await _space.PositionOfAsync(session, shipId, cancellationToken) is not { } origin)
        {
            throw Refusal("DeniedShipChanged");
        }
        var state = await _ships.ProbeLaunchStateAsync(character, shipId, moduleId, cancellationToken, surveyFit is not null);
        if (state.Refusal is { } refusal)
        {
            throw RefusalOf(refusal, state.ModuleTypeId);
        }
        if (startCycle is not null && surveyFit is null)
        {
            var active = await _store.ActiveCountAsync(character, system, cancellationToken);
            count = ProbesToLaunch(state.Quantity, active);
            if (count == 0)
                throw MachoErrors.Notice("You cannot control more than eight active probes.");
        }
        if (count > state.Quantity)
        {
            if (surveyFit is not null) throw RefusalOf("NO_CHARGES", state.ModuleTypeId);
            throw MachoErrors.Notice("You do not have enough loaded scanner probes.");
        }
        var survey = surveyFit is null ? null : await PrepareSurveyAsync(session, surveyFit, state, origin, cancellationToken);
        var bonuses = survey is null
            ? (await ReadScanProfilesAsync(session, shipId, [state.ProbeTypeId], cancellationToken)).GetValueOrDefault(state.ProbeTypeId)?.Bonuses
            : null;
        if (!IsCurrentPilot(session, character, shipId, system))
            throw Refusal("DeniedShipChanged");
        var reply = startCycle is null ? null : await startCycle();
        if (reply is { Accepted: false })
            return reply;

        ProbeLaunchCommit committed;
        try
        {
            if (!IsCurrentPilot(session, character, shipId, system))
                throw Refusal("DeniedShipChanged");
            committed = await _ships.LaunchProbesAndRecordAsync(character, shipId, system, state, count, MaxActiveProbes, _store,
                (active, ids) =>
                {
                    var now = _nowUnixMs();
                    if (survey is not null)
                        return [survey with { ProbeId = ids[0], ExpiresAtMs = now + survey.Survey!.DelayMs }];
                    var records = new List<ScanProbeRecord>(count);
                    for (var index = 0; index < count; index++)
                    {
                        var offset = RingOffset(active + index, MaxActiveProbes, LaunchRingRadiusMeters);
                        var position = new[] { origin.X + offset[0], origin.Y + offset[1], origin.Z + offset[2] };
                        records.Add(new ScanProbeRecord(
                            ids[index], character, system, state.ProbeTypeId, CharacterShips.ScanProbeGroup, moduleId, shipId,
                            position, [.. position], 0, LaunchRangeStep, IdleState, now + state.LifetimeMs));
                    }
                    return records;
                }, reply is null ? cancellationToken : CancellationToken.None, survey is null ? null : ScheduleSurveyAsync);
            if (committed.Refusal is { } commitRefusal)
            {
                if (commitRefusal == "ACTIVE_PROBE_LIMIT")
                    throw MachoErrors.Notice("You cannot control more than eight active probes.");
                if (commitRefusal == "NO_CHARGES" && survey is null)
                    throw MachoErrors.Notice("You do not have enough loaded scanner probes.");
                throw RefusalOf(commitRefusal, state.ModuleTypeId);
            }
        }
        catch
        {
            if (reply is not null)
                await _sim.OfflineModuleAsync((ulong)session.SessionId, moduleId, CancellationToken.None);
            throw;
        }
        if (committed.Charge is { } spent && IsCurrentPilot(session, character, shipId, system))
        {
            ShipNotifications.SendItemChange(session, spent, RowOf);
            TellProbeCharge(session, character, shipId, spent);
        }
        foreach (var record in committed.Records)
        {
            var current = IsCurrentPilot(session, character, shipId, system);
            if (current && record.Survey is not null)
                TellSurvey(session, record);
            PlaceBall(record);
            if (current && record.Survey is null)
                session.SendNotification("OnNewProbe", "clientID", ProbeKeyVal(record, bonuses));
        }
        return reply;
    }

    /// <summary>The ball radius of a probe: its radius attribute (162), or a fallback when its type gives none (the Core probes of the SDE have none).</summary>
    private const double ProbeRadiusFallback = 40;

    private const int RadiusAttribute = 162;

    private static double RadiusOf(TypeDef? type) =>
        type is not null && type.Attributes.TryGetValue(RadiusAttribute, out var radius) && radius > 0 ? radius : ProbeRadiusFallback;

    public async Task RecallAsync(ClientSession session, long probeId, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || _space.ProbeControlSystemOf(session) is not { } system)
        {
            return;
        }
        var gate = Gate(system);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (await _store.GetAsync(probeId, cancellationToken) is { Survey: null } record && record.CharacterId == character &&
                record.SolarSystemId == system && session.CharacterId == character && _space.ProbeControlSystemOf(session) == system &&
                await _store.RemoveAsync(probeId, cancellationToken))
            {
                // DestroyProbe removes the local entry when the RPC returns.
                await _sim.QueueOneWayAsync(new SimRemoveProbe(probeId), CancellationToken.None);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The probes whose time is up leave space, and their pilots (when they are in space) are told (the sweep's job).</summary>
    public async Task SweepAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            foreach (var record in await _store.DueAsync(_nowUnixMs(), cancellationToken))
            {
                var gate = Gate(record.SolarSystemId);
                await gate.WaitAsync(cancellationToken);
                try
                {
                    if (record.Survey is not null)
                        await CompleteSurveyAsync(record, cancellationToken);
                    else
                        await Forget(record, cancellationToken);
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the scanner probes whose time ran out were not removed: {error.Message}");
        }
    }

    /// <summary>
    /// <c>RecoverProbes(probeIDs)</c> (EVE.js <c>Handle_RecoverProbes</c>): the pilot's probes in the system are recalled, and their charges go back into the launcher
    /// they came from while it has room, the rest into the ship's cargo hold (<see cref="CharacterShips.RestoreProbesAsync"/>). The pilot is told the stacks that
    /// changed, then each probe that left. Answers the ids that left; a probe of another pilot, or of another system, is left alone.
    /// </summary>
    public async Task<IReadOnlyList<long>> RecoverAsync(ClientSession session, IReadOnlyCollection<long> probeIds, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || _space.ShipIdOf(session) is not { } shipId || _space.ProbeControlSystemOf(session) is not { } system)
        {
            return [];
        }
        var gate = Gate(system);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!IsCurrentPilot(session, character, shipId, system))
                return [];
            var recovered = await _ships.RecoverProbesAsync(character, shipId, system, probeIds, _store, cancellationToken);
            foreach (var change in recovered.Changes)
            {
                ShipNotifications.SendItemChange(session, change, RowOf);
                if (change.After.Flag != ItemFlags.Cargo)
                    TellProbeCharge(session, character, shipId, change);
            }
            foreach (var record in recovered.Probes)
                await TellRemovedAsync(record, CancellationToken.None);
            return recovered.Probes.Select(record => record.ProbeId).ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// <c>ReconnectToLostProbes()</c> (EVE.js <c>Handle_ReconnectToLostProbes</c> and <c>scheduleProbeReplayNotifications</c>): the pilot's probes in the system that are
    /// still in their life and not inactive are put back on the pilot's screen: each is told as new (<c>OnNewProbe</c>), then all are told idle (<c>OnProbesIdle</c>).
    /// Their balls are put in space again where they are (the simulation keeps a ball already there as it is).
    /// </summary>
    public async Task ReconnectAsync(ClientSession session, CancellationToken cancellationToken, bool replaySurveys = false)
    {
        if (session.CharacterId is not { } character || _space.ShipIdOf(session) is not { } shipId || _space.ProbeControlSystemOf(session) is not { } system)
        {
            return;
        }
        var gate = Gate(system);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (replaySurveys)
            {
                foreach (var survey in await _store.SurveysAsync(character, system, cancellationToken))
                {
                    if (!IsCurrentPilot(session, character, shipId, system)) return;
                    if (survey.ExpiresAtMs <= _nowUnixMs())
                        await CompleteSurveyAsync(survey, cancellationToken);
                    else
                    {
                        TellSurvey(session, survey);
                        PlaceBall(survey);
                    }
                }
            }
            var records = await _store.CharacterInSystemAsync(character, system, cancellationToken);
            var now = _nowUnixMs();
            var probes = records.Where(record => record.State > 0 && record.ExpiresAtMs > now).ToArray();
            if (probes.Length == 0 || !IsCurrentPilot(session, character, shipId, system))
                return;

            var profiles = await ReadScanProfilesAsync(session, shipId, probes.Select(probe => probe.TypeId), cancellationToken);
            if (!IsCurrentPilot(session, character, shipId, system))
                return;
            var rows = new List<PyValue>(probes.Length);
            foreach (var record in probes)
            {
                PlaceBall(record);
                var row = ProbeKeyVal(record, profiles.GetValueOrDefault(record.TypeId)?.Bonuses);
                rows.Add(row);
                session.SendNotification("OnNewProbe", "clientID", row);
            }
            session.SendNotification("OnProbesIdle", "clientID", new PyList(rows));
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsCurrentPilot(ClientSession session, long character, long ship, int system) =>
        session.CharacterId == character && _space.ShipIdOf(session) == ship && _space.ProbeControlSystemOf(session) == system;

    private void TellProbeCharge(ClientSession session, long character, long shipId, ItemChanged change)
    {
        var charge = change.After;
        var fileTime = Py.FileTimeFromUnixMs(_nowUnixMs());
        if (change.PreviousQuantity == 0 && _statics.Type(charge.TypeId) is { } type)
        {
            var attributes = new Dictionary<int, double>(type.Attributes) { [ShipSnapshot.QuantityCharge] = 0 };
            DogmaWire.SendChargePrime(session, new ChargePrimed(shipId, charge.Flag, charge.TypeId, attributes), fileTime);
        }
        DogmaWire.SendChargeQuantity(session, character,
            new ChargeQuantityChanged(shipId, charge.Flag, charge.TypeId, charge.Quantity, change.PreviousQuantity), fileTime);
    }

    private ItemRow RowOf(Eve.Inventory.Item item) => ItemRows.Of(item, _statics);

    /// <summary>A probe leaves: its record goes, its ball is taken out of space and its pilot is told (<c>OnRemoveProbe</c>).</summary>
    private async Task Forget(ScanProbeRecord record, CancellationToken cancellationToken)
    {
        if (!await _store.RemoveAsync(record.ProbeId, cancellationToken))
            return;
        await TellRemovedAsync(record, cancellationToken);
    }

    private async Task TellRemovedAsync(ScanProbeRecord record, CancellationToken cancellationToken)
    {
        await _sim.QueueOneWayAsync(new SimRemoveProbe(record.ProbeId), cancellationToken);
        _space.ProbeSessionOf(record.CharacterId, record.SolarSystemId)
            ?.SendNotification("OnRemoveProbe", "clientID", new PyLong(record.ProbeId));
    }

    private static MachoWrappedException Refusal(string name) => MachoErrors.ThrowUserError(name);

    /// <summary>Maps launch refusals to the client's user errors.</summary>
    private MachoWrappedException RefusalOf(string reason, int launcherTypeId) => reason switch
    {
        "NOT_IN_SPACE" or "MODULE_NOT_FOUND" or "SHIP_NOT_FOUND" => Refusal("DeniedShipChanged"),
        "MODULE_NOT_ONLINE" => MachoErrors.Notice($"{_statics.Type(launcherTypeId)?.Name ?? "That module"} is offline."),
        "INVALID_LAUNCHER" => MachoErrors.Notice("That module cannot launch scanner probes."),
        "NO_CHARGES" => ModuleRefusals.Of(ModuleResult.Refusal("NO_AMMO", launcherTypeId), starting: true),
        "INVALID_CHARGE" when _statics.Type(launcherTypeId)?.GroupId == CharacterShips.SurveyProbeLauncherGroup =>
            MachoErrors.Notice("The loaded charge is not a valid survey probe."),
        "INVALID_CHARGE" => MachoErrors.Notice("The loaded charge is not a valid scanner probe."),
        _ => MachoErrors.Notice("That scanner probe does not fit in this probe launcher."),
    };

    internal async Task<Dictionary<int, ProbeScanProfile>> ReadScanProfilesAsync(ClientSession session, long shipId,
        IEnumerable<int> types, CancellationToken cancellationToken)
    {
        var typeIds = types.Distinct().ToArray();
        await _statics.EnsureTypesAsync(typeIds, cancellationToken);
        var snapshot = await _space.ScanFittingAsync(session, shipId, cancellationToken);
        var profiles = new Dictionary<int, ProbeScanProfile>(typeIds.Length);
        foreach (var typeId in typeIds)
        {
            if (_statics.Type(typeId) is { } type)
                profiles.Add(typeId, ProbeScanProfile.Read(_statics, type, snapshot));
        }
        return profiles;
    }

    /// <summary>The probe as the client's <c>util.KeyVal</c>: its id, type, place, range, state and scan bonuses.</summary>
    internal static PyValue ProbeKeyVal(ScanProbeRecord probe, ProbeScanBonuses? bonuses) => Py.KeyVal(
        ("probeID", new PyLong(probe.ProbeId)),
        ("typeID", new PyInt(probe.TypeId)),
        ("pos", Reals(probe.Position)),
        ("destination", Reals(probe.Destination)),
        ("scanRange", new PyReal(probe.ScanRange)),
        ("rangeStep", new PyInt(probe.RangeStep)),
        ("state", new PyInt(probe.State)),
        ("scanBonuses", (bonuses ?? ProbeScanBonuses.Empty).ToWire()),
        ("expiry", new PyLong(Py.FileTimeFromUnixMs(probe.ExpiresAtMs))));

    private static PyValue Reals(IEnumerable<double> values) => new PyList([.. values.Select(v => (PyValue)new PyReal(v))]);
}
