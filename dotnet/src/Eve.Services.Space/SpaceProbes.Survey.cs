using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services.Space.Effects;
using Eve.Services.Space.Scanning;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space;

public sealed partial class SpaceProbes
{
    private const int MaxScanRange = 2697;
    private const int MoonGroup = 8;

    public Func<int, long, IReadOnlyDictionary<long, double>>? MoonResources { get; set; }

    internal async Task<CommandReply> LaunchSurveyAsync(ClientSession session, long moduleId, ShipSnapshot fit,
        Func<Task<CommandReply>> startCycle, CancellationToken token) =>
        await LaunchCoreAsync(session, moduleId, 1, startCycle, token, fit)
            ?? throw new InvalidOperationException("The survey launcher cycle returned no reply.");

    private async Task<ScanProbeRecord> PrepareSurveyAsync(ClientSession session, ShipSnapshot fit,
        ProbeLaunchState state, WarpCoordinates origin, CancellationToken token)
    {
        if (fit.Ship.Id != session.GetInt("shipid") || !fit.Charges.Any(c => c.Id == state.ChargeId && c.TypeId == state.ProbeTypeId))
            throw Refusal("DeniedShipChanged");
        var type = _statics.Type(state.ProbeTypeId) ?? throw new InvalidDataException("Missing survey probe type.");
        var delay = fit.World.Get(state.ChargeId, ModuleAttributes.ExplosionDelay);
        if (delay <= 0) delay = type.Attributes.GetValueOrDefault(ModuleAttributes.ExplosionDelay);
        var range = type.Attributes.GetValueOrDefault(MaxScanRange);
        var speed = type.Attributes.GetValueOrDefault(ModuleAttributes.MaxVelocity);
        if (!(delay > 0 && range > 0 && speed > 0) || !double.IsFinite(delay + range + speed))
            throw MachoErrors.Notice("The survey probe's scan profile is unavailable.");
        if (origin.Direction is not { Count: 3 } heading || SpaceDirectionalScans.Normalize([.. heading]) is not { } direction)
            throw MachoErrors.Notice("Unable to resolve a launch direction for the survey probe.");

        var scene = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.DirectionalScan, [], token);
        if (!scene.Accepted) throw Refusal("DeniedShipChanged");
        var hit = SurveyIntersection(origin, direction, range, scene.DirectionalTargets);
        Dictionary<long, double>? resources = null;
        if (hit is not null)
        {
            await _statics.EnsureTypesAsync([hit.TypeId], token);
            if (_statics.Type(hit.TypeId)?.GroupId == MoonGroup)
            {
                var resolve = MoonResources ?? throw new InvalidOperationException("Missing moon resource authority.");
                resources = new(resolve(origin.SolarSystemId, hit.Id));
            }
        }

        var duration = Math.Max(1, checked((long)Math.Round(delay, MidpointRounding.AwayFromZero)));
        var travel = Math.Max(range, speed * duration / 1000d);
        double[] position = [origin.X, origin.Y, origin.Z];
        var destination = position.Select((v, i) => v + direction[i] * travel).ToArray();
        var flight = new MoonSurvey(duration, [.. direction.Select(v => v * speed)], hit?.Id, resources);
        return new ScanProbeRecord(0, fit.Ship.OwnerId, origin.SolarSystemId, state.ProbeTypeId, CharacterShips.SurveyProbeGroup,
            state.ModuleId, fit.Ship.Id, position, destination, range, 0, 0, 0, flight);
    }

    // ballparkCommon.intersection filters by centre distance, then compares the nearer sphere intersections.
    internal static SimDirectionalTarget? SurveyIntersection(WarpCoordinates origin, double[] direction, double range,
        IReadOnlyList<SimDirectionalTarget> targets)
    {
        SimDirectionalTarget? hit = null;
        var nearest = double.PositiveInfinity;
        foreach (var body in targets)
        {
            if (body.Kind != SpaceDirectionalScans.KindCelestial || body.Position.Count != 3) continue;
            var x = body.Position[0] - origin.X;
            var y = body.Position[1] - origin.Y;
            var z = body.Position[2] - origin.Z;
            var distanceSquared = x * x + y * y + z * z;
            var along = x * direction[0] + y * direction[1] + z * direction[2];
            if (along < 0 || distanceSquared > range * range) continue;
            var chordSquared = body.Radius * body.Radius - Math.Max(0, distanceSquared - along * along);
            if (chordSquared < 0) continue;
            var distance = Math.Abs(along - Math.Sqrt(chordSquared));
            if (distance < nearest)
            {
                hit = body;
                nearest = distance;
            }
        }
        return hit;
    }

    private Task ScheduleSurveyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ScanProbeRecord probe, CancellationToken token)
    {
        var scheduler = _space.TimedActions ?? throw new InvalidOperationException("Missing survey scheduler.");
        return scheduler.ScheduleAsync(connection, transaction, new JobSpec("space.probes.sweep", probe.ExpiresAtMs)
        {
            Key = $"survey:{probe.ProbeId}",
        }, token);
    }

    // MoonScanSvc.OnBallAdded looks up this entry before reading the new ball's velocity.
    private static void TellSurvey(ClientSession session, ScanProbeRecord probe) =>
        session.SendNotification("OnNewMoonProbe", "clientID", Py.KeyVal(
            ("probeID", new PyLong(probe.ProbeId)), ("typeID", new PyInt(probe.TypeId)),
            ("pos", Reals(probe.Position)), ("expiry", new PyLong(Py.FileTimeFromUnixMs(probe.ExpiresAtMs))),
            ("delay", new PyLong(probe.Survey!.DelayMs)), ("maxScanRange", new PyReal(probe.ScanRange))));

    private async Task CompleteSurveyAsync(ScanProbeRecord probe, CancellationToken token)
    {
        var session = _space.ProbeSessionOf(probe.CharacterId, probe.SolarSystemId);
        if (session is null && _nowUnixMs() - probe.ExpiresAtMs < TimeSpan.FromDays(1).TotalMilliseconds) return;
        if (!await _store.RemoveAsync(probe.ProbeId, token)) return;
        if (session is not null)
        {
            var survey = probe.Survey!;
            if (survey.HitId is { } hit)
            {
                if (survey.Resources is { Count: > 0 } resources)
                    session.SendNotification("OnMoonScanComplete", "clientID", InventoryWire.Id(hit),
                        new PyDict([.. resources.OrderBy(pair => pair.Key)
                            .Select(pair => new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(pair.Key), new PyReal(pair.Value)))]));
                else
                    session.SendNotification("OnScanNoMaterials", "clientID", InventoryWire.Id(hit));
            }
            session.SendNotification("OnRemoveMoonProbe", "clientID", new PyLong(probe.ProbeId));
        }
        await _sim.QueueOneWayAsync(new SimRemoveProbe(probe.ProbeId), CancellationToken.None);
    }
}
