using Eve.Dogma;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Space.Scanning;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>
/// The probe scan of the scanner probes in space (EVE.js <c>scanMgrService</c> <c>RequestScans</c>, <c>probeScanRuntime</c>): the probes a pilot has idle are moved
/// to where the client put them, scan for the duration the launcher and the scanning skills give, and the pilot is told what they found. The timed phases are
/// durable jobs (<see cref="StartJob"/> when the probes have arrived, <see cref="StopJob"/> when the scan is over), so a restart keeps them.
/// </summary>
public sealed class SpaceProbeScans
{
    /// <summary>The job that starts the scan once the probes have moved (<c>OnProbeWarpEnd</c>, then <c>OnSystemScanStarted</c>).</summary>
    public const string StartJob = "space.probes.scan.start";

    /// <summary>The job that ends the scan: the targets are read and the results told (<c>OnSystemScanStopped</c>).</summary>
    public const string StopJob = "space.probes.scan.stop";

    /// <summary>How long probes take to move to where the client put them (EVE.js <c>DEFAULT_PROBE_MOVE_DURATION_MS</c>).</summary>
    public const long MoveDurationMs = 1_250;

    /// <summary>The scan duration when the launcher gives none (EVE.js <c>DEFAULT_PROBE_SCAN_DURATION_MS</c>; the SDE gives one to every launcher).</summary>
    public const long DefaultDurationMs = 8_000;

    /// <summary>The client's probe states used during a scan.</summary>
    private const int IdleState = 1;
    private const int WarpingState = 3;
    private const int ScanningState = 4;

    /// <summary>The probe scan group ids the client names results with (the client's <c>probescanning.const</c>).</summary>
    private const int GroupFighters = 2;
    private const int GroupShips = 4;
    private const int GroupDrones = 6;
    private const int GroupNpcs = 10;
    private const int GroupDeployables = 12;
    private const int GroupAbyssalTraces = 14;
    internal const int AbyssalTraceGroupId = 1991;

    /// <summary>The kinds of scan target the simulation answers with (<c>crate::scene::scan_targets</c>).</summary>
    private const byte KindShip = 1;
    private const byte KindDrone = 2;
    private const byte KindFighter = 3;

    /// <summary>The scan-target query on the simulation (command 27, protocol 52).</summary>
    private const byte ScanTargetsCommand = 27;

    /// <summary>The SDE attributes a probe scan reads (the numbers of the SDE, the ids of the reference's constants).</summary>
    private const int AttrBaseScanRange = 1370, AttrRangeFactor = 1373, AttrProbeCanScanShips = 1413;
    private const int AttrSignatureRadius = 552, AttrRadius = 162;
    private static readonly int[] SensorStrengthAttributes = [208, 209, 210, 211];

    private readonly SpaceSessions _space;
    private readonly ISimulation _sim;
    private readonly DogmaStatic _statics;
    private readonly PgProbeStore _store;
    private readonly DurableScheduler _scheduler;
    private readonly SpaceProbes _probes;
    private readonly ICosmicSiteSource _sites;
    private readonly Func<long> _nowUnixMs;
    private readonly Random _random;

    /// <summary>A pilot scanned a cosmic signature down to 100%: the character, the system and the signature's target id.</summary>
    public Action<long, int, long, int>? SignatureResolved { get; set; }

    public Func<int, long, CancellationToken, Task<IReadOnlyList<ScanTargetSite>>>? PrivateMissionSites { get; set; }

    public Task<IReadOnlyList<ScanTargetSite>> ReadPrivateSitesAsync(int system, long character, CancellationToken token) =>
        system > 0 && character > 0 && PrivateMissionSites is { } read
            ? read(system, character, token)
            : Task.FromResult<IReadOnlyList<ScanTargetSite>>([]);

    private async Task<IReadOnlyList<ScanTargetSite>> SignaturesForPilotAsync(int system, long character, CancellationToken token) =>
        [.. await _sites.SitesInAsync(system, token), .. (await ReadPrivateSitesAsync(system, character, token)).Where(site => site.IsSignature)];

    public SpaceProbeScans(
        SpaceSessions space, ISimulation sim, DogmaStatic statics, PgProbeStore store, DurableScheduler scheduler,
        SpaceProbes probes, Func<long> nowUnixMs, ICosmicSiteSource? sites = null, Random? random = null)
    {
        (_space, _sim, _statics, _store, _scheduler, _probes, _nowUnixMs) =
            (space, sim, statics, store, scheduler, probes, nowUnixMs);
        _sites = sites ?? NoCosmicSites.Instance;
        _random = random ?? Random.Shared;
    }

    /// <summary>The payload of both jobs: whose scan it is, in which system and ship, the probes it scans, which of them moved, and how long it lasts.</summary>
    internal sealed record ScanRequest(long CharacterId, int SolarSystemId, long ShipId, ScanProbe[] Probes, long[] Moved, long DurationMs,
        Dictionary<int, ProbeScanBonuses>? Bonuses = null);

    /// <summary>Registers the two jobs with the scheduler (the composition calls this before the scheduler starts).</summary>
    public void Register()
    {
        _scheduler.Register(StartJob, async (context, token) => await BeginAsync(context.Payload<ScanRequest>()!, token));
        _scheduler.Register(StopJob, async (context, token) => await FinishAsync(context.Payload<ScanRequest>()!, token));
    }

    /// <summary>The scanMgr methods the probe scan answers (the bound object of the system scan manager).</summary>
    public ValueTask<PyValue> HandleAsync(string method, ServiceCall call) => method switch
    {
        "RequestScans" => RequestScansAsync(call.Session, call.Arg(0), call.Cancellation),
        "SetActivityState" => SetActivityStateAsync(call.Session, call.Arg(0), call.Arg(1), call.Cancellation),
        "RecoverProbes" => RecoverProbesAsync(call.Session, call.Arg(0), call.Cancellation),
        "ReconnectToLostProbes" => ReconnectAsync(call.Session, call.Cancellation),
        "QAOverrideProbeExpiry" => OverrideProbeExpiryAsync(call.Session, call.Arg(0), call.Cancellation),
        "QAScanSites" => QAScanSitesAsync(call.Session, call.Arg(0), call.Cancellation),
        "GetScanTargetID" => GetScanTargetIDAsync(call),
        _ => ValueTask.FromResult<PyValue>(PyNone.Instance),
    };

    public async ValueTask<PyDict> ReadSignalTrackerSignaturesAsync(long solarSystemId, CancellationToken cancellationToken)
    {
        if (solarSystemId is <= 0 or > int.MaxValue)
            return new PyDict([]);

        return SignalTrackerSignatures(await _sites.SitesInAsync((int)solarSystemId, cancellationToken));
    }

    public static PyDict SignalTrackerSignatures(IEnumerable<ScanTargetSite> sites)
    {
        const double deviation = 4 * ProbeScanMath.AuMeters;
        return new PyDict([.. sites.Where(site => site.IsSignature && site.TargetId > 0).Select(site =>
            new KeyValuePair<PyValue, PyValue>(
                new PyLong(site.TargetId),
                Py.KeyVal(
                    // the hint, not the signature's own place: the client draws the deviation sphere around it
                    ("position", new PyTuple([.. ProbeScanMath.SignatureHint(site.Position, site.Code ?? site.TargetId.ToString(System.Globalization.CultureInfo.InvariantCulture), deviation)
                        .Select(value => (PyValue)new PyReal(value))])),
                    ("targetID", new PyStr(site.Code ?? "")),
                    ("difficulty", new PyInt(site.Difficulty)),
                    ("dungeonID", PyNone.Instance),
                    ("archetypeID", PyNone.Instance),
                    ("deviation", new PyReal(deviation)))))]);
    }

    private async ValueTask<PyValue> OverrideProbeExpiryAsync(ClientSession session, PyValue duration, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || _space.SolarSystemOf(session) is not { } system)
            return PyNone.Instance;

        var durationMilliseconds = QaNumber(duration) ?? 0;
        if (!double.IsFinite(durationMilliseconds) || durationMilliseconds < 0)
            return PyNone.Instance;
        var now = _nowUnixMs();
        var durationSeconds = durationMilliseconds / 1_000;
        if (durationSeconds > (long.MaxValue - now) / 1_000d)
            return PyNone.Instance;
        var expiresAt = now + (long)Math.Truncate(durationSeconds) * 1_000;
        foreach (var probe in await _store.CharacterInSystemAsync(character, system, cancellationToken))
            await _store.SaveAsync(probe with { ExpiresAtMs = expiresAt }, cancellationToken);
        return PyNone.Instance;
    }

    private async ValueTask<PyValue> QAScanSitesAsync(ClientSession session, PyValue siteIDs, CancellationToken cancellationToken)
    {
        if (_space.SolarSystemOf(session) is not { } system)
            return new PyList([]);

        var sites = await SignaturesForPilotAsync(system, session.CharacterId ?? 0, cancellationToken);
        var keys = ReadSiteKeys(siteIDs);
        return new PyList([.. sites
            .Where(site => site.IsSignature && (keys.Count == 0
                || keys.Contains(site.TargetId.ToString(System.Globalization.CultureInfo.InvariantCulture))
                || site.Code is { } code && keys.Contains(code.Trim().ToUpperInvariant())))
            .Select(site => (PyValue)ResultRow(new ScanResultRow(
                site.TargetId, site.ScanGroupId, site.GroupId, site.TypeId, site.StrengthAttributeId, site.TargetId, 1,
                site.Position, 0, true, site.Code, site.DungeonId, site.DungeonNameId, site.ArchetypeId, site.FactionId, site.Difficulty)))]);
    }

    private async ValueTask<PyValue> GetScanTargetIDAsync(ServiceCall call)
    {
        var siteID = QaNumber(call.Arg(0)) ?? 0;
        if (!double.IsFinite(siteID) || siteID <= 0 || siteID > long.MaxValue)
            return new PyStr("");
        var numericSiteID = (long)Math.Truncate(siteID);
        var targetSeed = call.Kwarg("targetSeedID");
        var seedNumber = targetSeed is null or PyNone ? siteID : QaNumber(targetSeed) ?? siteID;
        if (!double.IsFinite(seedNumber) || seedNumber <= 0 || seedNumber > long.MaxValue)
            return new PyStr("");
        var seedID = (long)Math.Truncate(seedNumber);
        var systemId = _space.SolarSystemOf(call.Session) ?? 0;
        if (systemId > 0)
        {
            var sites = await _sites.SitesInAsync(systemId, call.Cancellation);
            var privateSites = await ReadPrivateSitesAsync(systemId, call.Session.CharacterId ?? 0, call.Cancellation);
            if (sites.Concat(privateSites).FirstOrDefault(site => site.TargetId == numericSiteID) is { } site)
                return new PyStr(site.Code?.Trim().ToUpperInvariant() ?? "");
        }
        return new PyStr(EncodeTargetID(systemId, seedID));
    }

    private static string EncodeTargetID(long solarSystemId, long seedID)
    {
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        uint state = 0;
        foreach (var character in $"site:{solarSystemId}:{seedID}")
            state = unchecked(state * 31 + character);
        const int letterSpan = 26 * 26 * 26;
        var value = (int)(state % (letterSpan * 1_000));
        var letterValue = value / 1_000;
        var digits = value % 1_000;
        var code = new char[3];
        for (var index = 2; index >= 0; index--)
        {
            code[index] = letters[letterValue % letters.Length];
            letterValue /= letters.Length;
        }
        return $"{new string(code)}-{digits:000}";
    }

    private static HashSet<string> ReadSiteKeys(PyValue? value)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(PyValue? current)
        {
            if (current is PyTuple tuple)
            {
                foreach (var item in tuple.Items) Add(item);
                return;
            }
            if (current is PyList list)
            {
                foreach (var item in list.Items) Add(item);
                return;
            }
            if (current is null || current is PyNone)
                return;
            var text = Eve.Macho.JsSemantics.StringValue(current)?.Trim();
            if (string.IsNullOrEmpty(text))
                return;
            if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var numeric)
                && double.IsFinite(numeric) && numeric > 0)
                keys.Add(((long)Math.Truncate(numeric)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            keys.Add(text.ToUpperInvariant());
        }
        Add(value);
        return keys;
    }

    private static double? QaNumber(PyValue? value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyReal real => real.Value,
        PyBool boolean => boolean.Value ? 1 : 0,
        PyNone => 0,
        PyStr text when double.TryParse(text.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        PyBytes bytes when double.TryParse(Eve.Macho.JsSemantics.StringValue(bytes), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };

    /// <summary><c>RecoverProbes(probeIDs)</c>: the probes that left, as the list the client counts (see <see cref="SpaceProbes.RecoverAsync"/>).</summary>
    private async ValueTask<PyValue> RecoverProbesAsync(ClientSession session, PyValue probes, CancellationToken cancellationToken) =>
        new PyList([.. (await _probes.RecoverAsync(session, ProbeIds(probes), cancellationToken)).Select(id => (PyValue)new PyLong(id))]);

    /// <summary><c>ReconnectToLostProbes()</c>: the pilot's probes are told again (see <see cref="SpaceProbes.ReconnectAsync"/>).</summary>
    private async ValueTask<PyValue> ReconnectAsync(ClientSession session, CancellationToken cancellationToken)
    {
        await _probes.ReconnectAsync(session, cancellationToken);
        return PyNone.Instance;
    }

    /// <summary>
    /// <c>RequestScans(probes)</c>: the probes the pilot has idle in the system (the client's dict of probe id to probe) are moved to where they are and scan. Answers
    /// none when a scan is running or has started. The client sends None for an analysis without active probes.
    /// </summary>
    public async ValueTask<PyValue> RequestScansAsync(ClientSession session, PyValue asking, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || _space.ShipIdOf(session) is not { } shipId || _space.SolarSystemOf(session) is not { } system)
        {
            return PyNone.Instance;
        }
        var now = _nowUnixMs();
        var own = (await _store.LiveOwnedInSystemAsync(character, system, now, cancellationToken)).ToDictionary(record => record.ProbeId);
        if (own.Values.Any(record => record.State is WarpingState or ScanningState))
        {
            return PyNone.Instance;
        }
        if (asking is PyNone)
        {
            var snapshot = await _space.ScanFittingAsync(session, shipId, cancellationToken);
            var duration = ProbeScanProfile.Read(_statics, null, snapshot).DurationMs;
            await BeginAsync(new ScanRequest(character, system, shipId, [], [], duration), session, cancellationToken, afterResponse: true);
            return PyNone.Instance;
        }

        var asked = ReadProbeRequests(asking);
        var chosen = asked.Keys.Where(id => own.TryGetValue(id, out var record) && record.State == IdleState).OrderBy(id => id).ToList();
        if (chosen.Count == 0)
        {
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Activate a probe before starting a scan.")));
        }

        var profiles = await _probes.ReadScanProfilesAsync(session, shipId, chosen.Select(id => own[id].TypeId), cancellationToken);
        var probes = new List<ScanProbe>();
        var updates = new List<ScanProbeRecord>(chosen.Count);
        var warps = new List<(long ProbeId, double[] From, double[] To)>();
        foreach (var id in chosen)
        {
            var record = own[id];
            var patch = asked[id];
            var destination = ProbeScanMath.ClampDestination(patch.Destination ?? record.Destination);
            var step = patch.RangeStep is >= 1 and <= ProbeScanMath.RangeStepCount ? patch.RangeStep.Value : record.RangeStep;
            var type = _statics.Type(record.TypeId) ?? throw new InvalidOperationException($"the probe type {record.TypeId} is not in the static data");
            var profile = profiles[record.TypeId];
            var baseRange = type.Attributes.GetValueOrDefault(AttrBaseScanRange);
            var factor = type.Attributes.GetValueOrDefault(AttrRangeFactor, 2);
            var scanRange = ProbeScanMath.ScanRangeMeters(baseRange, factor, step);
            var strength = ProbeScanMath.StrengthAtStep(profile.Strength, factor, step, 0);
            var deviation = ProbeScanMath.MaxDeviationMeters(profile.DeviationAu, baseRange, scanRange, 1);
            var combat = type.Attributes.GetValueOrDefault(AttrProbeCanScanShips) > 0;

            var moving = !SamePlace(record.Position, destination);
            var updated = record with
            {
                Destination = destination,
                ScanRange = scanRange,
                RangeStep = step,
                State = moving ? WarpingState : ScanningState,
            };
            if (moving)
                warps.Add((id, record.Position, destination));
            updates.Add(updated);
            probes.Add(new ScanProbe(id, destination, scanRange, strength, deviation, combat));
        }
        ScanRequest? request = null;
        long startedAt = 0;
        await _store.StartScanAsync(updates, _nowUnixMs(), IdleState, WarpingState, ScanningState, cancellationToken,
            async (connection, transaction, claimed, token) =>
            {
                probes.RemoveAll(probe => !claimed.Contains(probe.ProbeId));
                warps.RemoveAll(warp => !claimed.Contains(warp.ProbeId));
                request = new ScanRequest(character, system, shipId, [.. probes], [.. warps.Select(warp => warp.ProbeId)],
                    profiles[own[probes[0].ProbeId].TypeId].DurationMs, profiles.ToDictionary(entry => entry.Key, entry => entry.Value.Bonuses));
                startedAt = _nowUnixMs();
                var job = warps.Count == 0 ? ScanJob(StopJob, startedAt + request.DurationMs, request)
                    : ScanJob(StartJob, startedAt + MoveDurationMs, request);
                await _scheduler.ScheduleAsync(connection, transaction, job, token);
            });
        if (request is null)
            return PyNone.Instance;

        _scheduler.Wake();
        if (warps.Count == 0)
        {
            await TellStartedAsync(request, session, startedAt, cancellationToken, afterResponse: true);
            return PyNone.Instance;
        }

        session.AfterResponse(() =>
        {
            // RequestScans marks the probes moving on the client as it returns.
            var startTime = Py.FileTimeFromUnixMs(startedAt);
            foreach (var (probeId, _, _) in warps)
                session.SendNotification("OnProbeStateChanged", "charid", new PyLong(probeId), new PyInt(WarpingState));
            foreach (var (probeId, from, to) in warps)
                session.SendNotification("OnProbeWarpStart", "charid", new PyLong(probeId), Vector(from), Vector(to), new PyLong(startTime), new PyInt(MoveDurationMs));
        });
        return PyNone.Instance;
    }

    /// <summary>The probes' activity (<c>SetActivityState(probeIDs, active)</c>): an idle probe is made inactive, an inactive one idle again; a probe that scans is left.</summary>
    private async ValueTask<PyValue> SetActivityStateAsync(ClientSession session, PyValue probes, PyValue activity, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || _space.ProbeControlSystemOf(session) is not { } system ||
            activity is not PyBool active)
            return PyNone.Instance;

        var from = active.Value ? 0 : IdleState;
        var to = active.Value ? IdleState : 0;
        await _store.ChangeActivityAsync(ProbeIds(probes), character, system, _nowUnixMs(), from, to, cancellationToken);
        return PyNone.Instance;
    }

    /// <summary>The start job: the probes that moved have arrived, and the scan starts (<c>OnSystemScanStarted</c>).</summary>
    private async Task BeginAsync(ScanRequest request, CancellationToken cancellationToken) =>
        await BeginAsync(request, ScanSessionOf(request), cancellationToken);

    private ClientSession? ScanSessionOf(ScanRequest request) =>
        _space.SessionOfShip(request.ShipId) is { } session && session.CharacterId == request.CharacterId &&
        _space.ProbeControlSystemOf(session) == request.SolarSystemId ? session : null;

    private async Task BeginAsync(ScanRequest request, ClientSession? session, CancellationToken cancellationToken, bool afterResponse = false)
    {
        if (request.Moved.Length > 0)
            await _probes.CompleteScanWarpAsync(request.Moved, request.CharacterId, request.SolarSystemId, WarpingState, ScanningState, cancellationToken);

        var now = _nowUnixMs();
        await _scheduler.ScheduleAsync(ScanJob(StopJob, now + request.DurationMs, request), cancellationToken);
        if (session is not null)
            await TellStartedAsync(request, session, now, cancellationToken, afterResponse);
    }

    private static JobSpec ScanJob(string kind, long runAt, ScanRequest request) => new(kind, runAt)
    {
        Key = request.CharacterId.ToString(),
        Payload = request,
        OnDuplicate = OnDuplicate.Replace,
    };

    private async Task TellStartedAsync(ScanRequest request, ClientSession session, long now, CancellationToken cancellationToken,
        bool afterResponse)
    {
        var probes = new List<KeyValuePair<PyValue, PyValue>>();
        var present = new HashSet<long>();
        foreach (var probe in request.Probes)
        {
            if (await _store.GetAsync(probe.ProbeId, cancellationToken) is not { State: ScanningState } record || record.ExpiresAtMs <= now)
                continue;

            present.Add(probe.ProbeId);
            probes.Add(new(new PyLong(probe.ProbeId), SpaceProbes.ProbeKeyVal(record, request.Bonuses?.GetValueOrDefault(record.TypeId))));
        }
        void NotifyStarted()
        {
            if (!ReferenceEquals(session, ScanSessionOf(request)))
                return;

            foreach (var probeId in request.Moved.Where(present.Contains))
                session.SendNotification("OnProbeWarpEnd", "charid", new PyLong(probeId));

            session.SendNotification("OnSystemScanStarted", "charid", new PyLong(Py.FileTimeFromUnixMs(now)), new PyLong(request.DurationMs), new PyDict(probes));
        }
        if (afterResponse)
            session.AfterResponse(NotifyStarted);
        else
            NotifyStarted();
    }

    /// <summary>The stop job: the targets are read from the simulation, the probes are worked out and set idle, and the results are told (<c>OnSystemScanStopped</c>).</summary>
    private async Task FinishAsync(ScanRequest request, CancellationToken cancellationToken)
    {
        var session = ScanSessionOf(request);
        var targets = new List<ScanTargetSite>();
        var hasProbes = request.Probes.Length > 0;
        if (hasProbes && session is not null)
        {
            targets.AddRange(await SimulationTargetsAsync(session, cancellationToken));
        }
        var signatures = hasProbes && session is not null ? await _sites.SitesInAsync(request.SolarSystemId, cancellationToken) : [];
        var privateSignatures = hasProbes && session is not null
            ? (await ReadPrivateSitesAsync(request.SolarSystemId, request.CharacterId, cancellationToken)).Where(site => site.IsSignature).ToArray() : [];
        targets.AddRange(signatures);
        targets.AddRange(privateSignatures);

        // Only probes still scanning after the target reads can contribute. The update cannot recreate a recalled probe.
        var completed = await _store.ChangeActivityAsync(request.Probes.Select(probe => probe.ProbeId).ToArray(),
            request.CharacterId, request.SolarSystemId, _nowUnixMs(), ScanningState, IdleState, cancellationToken);
        if (session is null || !ReferenceEquals(session, ScanSessionOf(request)))
        {
            return;
        }
        var scanned = request.Probes.Where(probe => completed.Contains(probe.ProbeId)).ToArray();
        var outcome = ProbeScanEngine.Compute(scanned, targets, _random);
        if (hasProbes)
        {
            _space.WarpAuthority.Record(session, request.SolarSystemId, outcome.Results,
                signatures.Concat(privateSignatures).Select(site => site.TargetId).ToHashSet(),
                privateSignatures.Select(site => site.TargetId).ToHashSet());
        }
        foreach (var found in outcome.Results.Where(result => result.Perfect &&
            signatures.Concat(privateSignatures).Any(site => site.IsSignature && site.TargetId == result.Id)))
        {
            SignatureResolved?.Invoke(request.CharacterId, request.SolarSystemId, found.Id, found.StrengthAttributeId);
        }
        session.SendNotification(
            "OnSystemScanStopped", "charid",
            new PyList([.. scanned.Select(probe => (PyValue)new PyLong(probe.ProbeId))]),
            new PyList([.. outcome.Results.Select(ResultRow)]),
            new PyList([.. outcome.AbsentTargets.Select(id => (PyValue)new PyStr(ScanResultRow.ItemKey(id)))]));
    }

    /// <summary>The targets of the system as the simulation sees them (<c>ScanTargets</c>, command 27), with the signal each needs.</summary>
    private async Task<IReadOnlyList<ScanTargetSite>> SimulationTargetsAsync(ClientSession session, CancellationToken cancellationToken)
    {
        var reply = await _sim.CommandAsync((ulong)session.SessionId, ScanTargetsCommand, [], cancellationToken);
        var cloakedShips = _space.CloakedShipIds();
        var sites = new List<ScanTargetSite>();
        foreach (var target in reply.ScanTargets)
        {
            if (target.Kind == KindShip && cloakedShips.Contains(target.Id))
            {
                continue;
            }
            await _statics.EnsureTypesAsync([target.TypeId], cancellationToken);
            if (_statics.Type(target.TypeId) is not { } type)
            {
                continue;
            }
            var group = target.Kind switch
            {
                KindDrone => GroupDrones,
                KindFighter => GroupFighters,
                KindShip when _space.SessionOfShip(target.Id) is null => GroupNpcs,
                KindShip => GroupShips,
                _ when type.GroupId == AbyssalTraceGroupId => GroupAbyssalTraces,
                _ => GroupDeployables,
            };
            var sensor = SensorStrengthAttributes.Max(attribute => type.Attributes.GetValueOrDefault(attribute));
            var signature = type.Attributes.GetValueOrDefault(AttrSignatureRadius, type.Attributes.GetValueOrDefault(AttrRadius, 1));
            sites.Add(new ScanTargetSite(
                target.Id, target.TypeId, type.GroupId, group, [.. target.Position],
                ProbeScanMath.RequiredStrength(sensor, signature), IsSignature: false));
        }
        return sites;
    }

    /// <summary>A result as the client's row, including the geometry measured by the probes that reached it.</summary>
    internal static PyValue ResultRow(ScanResultRow row)
    {
        var certainty = row.Certainty;
        var named = certainty >= ProbeScanMath.ResultGroup;
        var typed = certainty >= ProbeScanMath.ResultName;
        var (data, position) = row.Geometry switch
        {
            ProbeSphere sphere => ((PyValue)new PyReal(sphere.Radius), Vector(sphere.Center)),
            ProbeCircle circle => (Py.KeyVal(("point", Vector(circle.Center)), ("radius", new PyReal(circle.Radius)),
                ("normal", Vector(circle.Normal))), Vector(circle.Center)),
            ProbePoints points => (new PyList([Vector(points.First), Vector(points.Second)]), Vector(row.Position)),
            ProbePoint point => (Vector(point.Position), Vector(point.Position)),
            _ => (Vector(row.Position), Vector(row.Position)),
        };
        return Py.KeyVal(
            ("id", new PyStr(row.Key)),
            ("scanGroupID", new PyInt(row.ScanGroupId)),
            ("groupID", named ? new PyInt(row.GroupId) : PyNone.Instance),
            ("typeID", typed ? new PyInt(row.TypeId) : PyNone.Instance),
            // the kind of a cosmic site (data, relic, ...) is known with its group; its dungeon, with its name
            ("strengthAttributeID", row.Code is not null && !named ? PyNone.Instance : new PyInt(row.StrengthAttributeId)),
            ("dungeonID", typed ? Optional(row.DungeonId) : PyNone.Instance),
            ("dungeonNameID", typed ? Optional(row.DungeonNameId) : PyNone.Instance),
            ("archetypeID", named ? Optional(row.ArchetypeId) : PyNone.Instance),
            ("factionID", typed ? Optional(row.FactionId) : PyNone.Instance),
            ("itemID", row.Code is not null ? PyNone.Instance : new PyLong(row.ItemId)),
            ("difficulty", new PyInt(row.Difficulty)),
            ("certainty", new PyReal(certainty)),
            ("data", data),
            ("pos", position));
    }

    private static PyValue Optional(int? value) => value is { } number ? new PyInt(number) : PyNone.Instance;

    /// <summary>A position as the client's vector (a tuple of three reals).</summary>
    private static PyValue Vector(double[] v) => new PyTuple([new PyReal(v[0]), new PyReal(v[1]), new PyReal(v[2])]);

    private static bool SamePlace(double[] a, double[] b) =>
        Math.Abs(a[0] - b[0]) < 0.001 && Math.Abs(a[1] - b[1]) < 0.001 && Math.Abs(a[2] - b[2]) < 0.001;

    private static Dictionary<long, ProbeRequest> ReadProbeRequests(PyValue? value)
    {
        var asked = new Dictionary<long, ProbeRequest>();
        if (value is not PyDict dict)
        {
            return asked;
        }
        foreach (var (key, probe) in dict.Entries)
        {
            if (Number(key) is not { } id || probe is not PyObject { Name: var name, Args: PyDict fields }
                || Eve.Macho.JsSemantics.StringValue(name) is not ("util.KeyVal" or "utillib.KeyVal"))
            {
                continue;
            }
            var field = fields.Entries.ToDictionary(entry => Eve.Macho.JsSemantics.StringValue(entry.Key) ?? "", entry => entry.Value);
            asked[(long)id] = new ProbeRequest(
                field.TryGetValue("destination", out var destination) ? Vector3(destination) : null,
                field.TryGetValue("rangeStep", out var step) && Number(step) is { } number ? (int)number : null);
        }
        return asked;
    }

    private sealed record ProbeRequest(double[]? Destination, int? RangeStep);

    private static IReadOnlyList<long> ProbeIds(PyValue value) =>
        (value is PyList list ? list.Items : value is PyTuple tuple ? tuple.Items : []).Select(item => Number(item) is { } id ? (long)id : 0).Where(id => id > 0).ToList();

    private static double? Number(PyValue value) => value switch
    {
        PyInt i => i.Value,
        PyLong l => l.Value,
        PyReal r => r.Value,
        _ => null,
    };

    private static double[]? Vector3(PyValue value)
    {
        var items = value switch { PyTuple t => t.Items, PyList l => l.Items, _ => null };
        if (items is null || items.Count != 3)
        {
            return null;
        }
        var coordinates = items.Select(Number).ToArray();
        if (coordinates.Any(number => !number.HasValue || !double.IsFinite(number.Value)))
        {
            return null;
        }
        return [coordinates[0]!.Value, coordinates[1]!.Value, coordinates[2]!.Value];
    }
}
