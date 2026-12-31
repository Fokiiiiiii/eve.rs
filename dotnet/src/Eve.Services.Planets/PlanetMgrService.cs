using System.Buffers.Binary;
using System.Collections.Concurrent;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Dogma;
using Eve.Planets;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Skills;
using Eve.Space;
using Eve.Structures;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Planets;

/// <summary>
/// The client's <c>planetMgr</c>: the planetary interaction of a character. Unbound calls list the colonies and launches; a
/// planet's bound object (<c>eveMoniker.GetPlanet</c>) reads and changes one planet. A change (<c>UserUpdateNetwork</c> and the
/// other user calls) runs in one transaction: the colony document, the pin items, the launch records and the ISK it costs.
/// Notifications go out after the commit.
/// </summary>
[Service("planetMgr")]
public sealed partial class PlanetMgrService(NpgsqlDataSource source, PlanetStore store, PlanetCatalog catalog, IResourceField field,
    PgItemStore items, WalletTransactions wallets, PgSkillStore skills, Func<long> nowMs, Func<long, PyValue?, Task> notify, Func<long, Task> notifyLaunches, string inventorySchema,
    ISimulation? simulation = null, PgSpaceItemStore? spaceItems = null, DogmaStatic? dogma = null,
    Func<long, long, CancellationToken, Task<bool>>? canManageCustomsOffice = null,
    Func<long, PyValue?, Task>? notifyColonyPresence = null, CharacterShips? orbitalShips = null)
    : Eve.Services.Inventory.ICustomsOffices
{
    private const long UnboundPlanetKey = -1;
    private readonly ConcurrentDictionary<long, PlanetBody> _bodies = new();
    private DurableScheduler? _scheduler;

    private const string LaunchPlacementJobKind = "planet.launch.place";
    private const long LaunchPlacementRetryMs = 5_000;

    private sealed record LaunchPlacementPayload(long OwnerId, LaunchRecord Launch);

    /// <summary>Registers the durable launch placement worker before the host starts the shared scheduler.</summary>
    public void RegisterJobs(DurableScheduler scheduler)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        if (Interlocked.CompareExchange(ref _scheduler, scheduler, null) is not null)
            throw new InvalidOperationException("The planet launch placement handler is already registered.");
        scheduler.Register(LaunchPlacementJobKind, PlaceLaunchCanJobAsync);
        RegisterOrbitalJobs(scheduler);
        scheduler.Register(CustomsReinforcementJob, CompleteCustomsReinforcementAsync);
        scheduler.Register(CustomsRemovalJob, RemoveCustomsBallAsync);
    }

    /// <summary><c>MachoBindObject(planetID, (method, args, kwargs))</c>: binds the planet, then makes the nested call.</summary>
    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        var bound = new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid), new PyLong(Py.FileTimeFromUnixMs(nowMs())))));
        PyValue result = PyNone.Instance;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && JsSemantics.StringValue(nested.Items[0]) is { } method)
        {
            result = await ((IService)this).CallAsync(new ServiceCall
            {
                Method = method,
                Args = [.. ArgsOf(nested.Items.Count > 1 ? nested.Items[1] : PyNone.Instance)],
                Kwargs = nested.Items.Count > 2 ? nested.Items[2] : PyNone.Instance,
                Session = call.Session,
                CallId = call.CallId,
                BoundObjectId = oid,
                BoundObjectParameters = call.Arg(0),
                Cancellation = call.Cancellation,
            });
        }
        return Py.Tuple(bound, result);
    }

    /// <summary>GetPlanetsForChar: the planets the character has a colony on (planetSvc.py:65).</summary>
    [Method("GetPlanetsForChar")]
    public async ValueTask<PyValue> GetPlanetsForChar(ServiceCall call)
    {
        var owner = call.Session.CharacterId ?? 0;
        var colonies = owner == 0 ? [] : await store.ColonySummariesAsync(owner, call.Cancellation);
        var missing = colonies.Select(c => c.PlanetId).Where(id => !_bodies.ContainsKey(id)).ToArray();
        if (missing.Length > 0)
            foreach (var body in await PlanetCatalogLoader.PlanetsAsync(source, missing, call.Cancellation))
                _bodies[body.PlanetId] = body;
        var rows = new List<PyValue>();
        foreach (var colony in colonies)
        {
            if (!_bodies.TryGetValue(colony.PlanetId, out var body))
                throw UnknownPlanet(colony.PlanetId);
            rows.Add(new PyPackedRow(PlanetRowDescriptor, [new PyInt(body.SolarSystemId), new PyInt(colony.PlanetId), new PyInt(colony.PlanetTypeId),
                new PyInt(colony.PinCount), new PyInt(body.CelestialIndex)]));
        }
        return CRowset(PlanetRowDescriptor, rows);
    }

    /// <summary>GetMyLaunchesDetails: the journal includes burned-up launches until removed.</summary>
    [Method("GetMyLaunchesDetails")]
    public async ValueTask<PyValue> GetMyLaunchesDetails(ServiceCall call)
    {
        var owner = call.Session.CharacterId ?? 0;
        if (owner != 0) await store.PruneLaunchHistoryAsync(owner, Ticks(), call.Cancellation);
        var launches = owner == 0 ? [] : await store.LaunchesOfAsync(owner, call.Cancellation);
        return CRowset(LaunchRowDescriptor, [.. launches.Select(l => (PyValue)new PyPackedRow(LaunchRowDescriptor,
            [new PyInt(l.LaunchId), new PyInt(l.SolarSystemId), new PyLong(l.ItemId), new PyInt(l.OwnerId), new PyInt(l.PlanetId),
             PyValue.Of(l.Status), new PyLong(l.LaunchTime), new PyReal(l.X), new PyReal(l.Y), new PyReal(l.Z)]))]);
    }

    /// <summary>Resolves a warp destination only from the calling character's live launch record in the current system.</summary>
    public async Task<PlanetLaunchWarpTarget?> ResolveLaunchWarpTargetAsync(
        long ownerId, long launchId, int currentSystemId, CancellationToken cancellationToken = default)
    {
        if (ownerId <= 0 || launchId <= 0 || currentSystemId <= 0)
            return null;

        var now = Ticks();
        var launch = await store.LaunchOfAsync(ownerId, launchId, now, cancellationToken);
        return PlanetLaunchWarpTarget.Resolve(launch, ownerId, launchId, currentSystemId, now);
    }

    [Method("DeleteLaunch")]
    public async ValueTask<PyValue> DeleteLaunch(ServiceCall call)
    {
        var owner = call.Session.CharacterId ?? 0;
        var launchId = Integral(call.Arg(0)) ?? 0;
        return PyValue.Of(owner != 0 && launchId > 0 && await store.DeleteLaunchAsync(owner, launchId, call.Cancellation));
    }

    /// <summary>GetPlanetInfo: the planet's body, and the colony of the calling character when it has one (clientPlanet.PreparePlanet).</summary>
    [Method("GetPlanetInfo")]
    public async ValueTask<PyValue> GetPlanetInfo(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var body = await BodyAsync(planetId, call.Cancellation);
        var fields = new List<(string, PyValue)>
        {
            ("planetID", new PyLong(planetId)),
            ("solarSystemID", new PyInt(body.SolarSystemId)),
            ("planetTypeID", new PyInt(body.TypeId)),
            ("radius", new PyReal(body.Radius)),
            ("celestialIndex", new PyInt(body.CelestialIndex)),
        };
        var owner = call.Session.CharacterId ?? 0;
        var colony = owner == 0 ? null : await SnapshotAsync(owner, planetId, call.Cancellation);
        if (colony is not null)
        {
            fields.Add(("ownerID", new PyLong(owner)));
            fields.AddRange(colony);
        }
        return Py.KeyVal([.. fields]);
    }

    [Method("GetFullNetworkForOwner")]
    public async ValueTask<PyValue> GetFullNetworkForOwner(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var owner = Integral(call.Arg(1)) ?? 0;
        var colony = owner == 0 ? null : await store.ReadAsync(owner, planetId, call.Cancellation);
        if (colony is null) return Py.Tuple(new PyList([]), new PyList([]));
        var pins = colony.Pins.OrderBy(p => p.Id).Select(PinRow);
        var links = colony.Links.OrderBy(l => l.End1).ThenBy(l => l.End2)
            .Select(l => (PyValue)new PyList([new PyLong(l.End1), new PyLong(l.End2)]));
        return Py.Tuple(new PyList([.. pins]), new PyList([.. links]));
    }

    /// <summary>GetCommandPinsForPlanet(planetID): the command centers on the planet (planetSvc.py:116).</summary>
    [Method("GetCommandPinsForPlanet")]
    public async ValueTask<PyValue> GetCommandPinsForPlanet(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var pins = await store.MapPinsOnAsync(planetId, PinKind.CommandCenter, call.Cancellation);
        return new PyDict([.. pins.DistinctBy(pin => pin.ColonyOwnerId)
            .Select(pin => new KeyValuePair<PyValue, PyValue>(new PyLong(pin.ColonyOwnerId), PinSummary(pin)))]);
    }

    /// <summary>GetExtractorsForPlanet(planetID): the extraction control units on the planet (planetSvc.py:126).</summary>
    [Method("GetExtractorsForPlanet")]
    public async ValueTask<PyValue> GetExtractorsForPlanet(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var pins = await store.MapPinsOnAsync(planetId, PinKind.Ecu, call.Cancellation);
        return new PyList([.. pins.Select(PinSummary)]);
    }

    /// <summary>GetProgramResultInfo(pinID, typeID, heads, headRadius): what a program would distribute (clientPlanet.InstallProgram).</summary>
    [Method("GetProgramResultInfo")]
    public async ValueTask<PyValue> GetProgramResultInfo(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var owner = call.Session.CharacterId ?? 0;
        var requestedPin = call.Arg(0);
        var temporary = TemporaryId(requestedPin) is (1, > 0);
        var pinId = Integral(requestedPin) ?? 0;
        var resourceType = (int)(Integral(call.Arg(1)) ?? 0);
        var pins = await store.ReadProgramPinsAsync(owner, planetId, pinId, resourceType, call.Cancellation);
        var heads = ReadHeads(call.Arg(2));
        try
        {
            if (temporary && owner > 0)
            {
                var body = await BodyAsync(planetId, call.Cancellation);
                var ecu = catalog.TypesInGroup(PlanetGroups.Ecu)
                    .FirstOrDefault(type => type.Attr(PlanetAttr.PlanetRestriction, -1) == body.TypeId);
                // The client can preview a program before submitting the edit that creates its ECU.
                if (ecu is not null)
                    pins = [.. (pins ?? []), new Pin { Id = pinId, TypeId = ecu.TypeId, Kind = PinKind.Ecu, OwnerId = owner }];
            }
            if (pins is null)
                throw MachoErrors.ThrowUserError("CannotManagePlanetWithoutCommandCenter");
            var headRadius = Number(call.Arg(3));
            if (!double.IsFinite(headRadius)) headRadius = PlanetRules.RadiusMin;
            var depleted = await DepletedFieldAsync(planetId, call.Cancellation);
            var result = Colony.ProgramResult(catalog, depleted, planetId, pins, pinId, resourceType, heads,
                Math.Clamp(headRadius, PlanetRules.RadiusMin, PlanetRules.RadiusMax));
            return Py.Tuple(new PyInt(result.MaxValue), new PyLong(result.CycleTime), new PyInt(result.NumCycles));
        }
        catch (PlanetRefusal refusal)
        {
            throw UserErrorOf(refusal);
        }
    }

    /// <summary>GetResourceData(info): a fresh scan, including when an equal-resolution scan has expired.</summary>
    [Method("GetResourceData")]
    public async ValueTask<PyValue> GetResourceData(ServiceCall call)
    {
        var info = call.Arg(0);
        var entries = JsSemantics.DictEntries(info is PyObject obj ? obj.Args : info);
        PyValue? Read(string name) => entries.FirstOrDefault(pair => JsSemantics.StringValue(pair.Key) == name).Value;
        var bands = (int)Math.Clamp(Integral(Read("newBand")) ?? 0, 0, ResourceHarmonics.MaxBands);
        var planetId = PlanetOf(call);
        var type = Integral(Read("resourceTypeID"));
        var proximity = Read("proximity") ?? PyNone.Instance;
        if (bands > 0 && planetId > 0 && type is > 0 and <= int.MaxValue)
        {
            var body = await BodyAsync(planetId, call.Cancellation);
            if (PlanetSurvey.ResourcesOf(body.TypeId).Contains((int)type.Value))
            {
                return await ResourceLayerAsync(planetId, (int)type.Value, bands, proximity, call.Cancellation);
            }
        }
        return Py.KeyVal(("data", PyNone.Instance), ("numBands", new PyInt(Integral(Read("oldBand")) ?? 0)), ("proximity", proximity));
    }

    private async Task<ResourceDepletion> DepletedFieldAsync(long planetId, CancellationToken cancellationToken)
    {
        var depleted = new ResourceDepletion(field, planetId, Ticks());
        depleted.Load(await store.ReadDepletionAsync(planetId, cancellationToken));
        return depleted;
    }

    private async Task<PyValue> ResourceLayerAsync(long planetId, int resourceType, int bands, PyValue proximity, CancellationToken cancellationToken)
    {
        var depleted = await DepletedFieldAsync(planetId, cancellationToken);
        var coefficients = ResourceHarmonics.Project(depleted, planetId, resourceType, bands);
        var bytes = new byte[coefficients.Length * sizeof(float)];
        for (var i = 0; i < coefficients.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), coefficients[i]);
        return Py.KeyVal(("data", new PyBytes(bytes)), ("numBands", new PyInt(bands)), ("proximity", proximity));
    }

    [Method("GMGetLocalDistributionReport")]
    public async ValueTask<PyValue> GMGetLocalDistributionReport(ServiceCall call)
    {
        RequireGameMaster(call);
        if (call.Arg(1) is not PyTuple { Items.Count: 2 } point)
            return PyNone.Instance;
        var theta = Number(point.Items[0]);
        var phi = Number(point.Items[1]);
        if (!double.IsFinite(theta) || !double.IsFinite(phi))
            return PyNone.Instance;

        var planetId = PlanetOf(call);
        var body = await BodyAsync(planetId, call.Cancellation);
        var resourceTypes = PlanetSurvey.ResourcesOf(body.TypeId);
        PyDict Map(Func<int, double> value) => new([.. resourceTypes.Select(type =>
            new KeyValuePair<PyValue, PyValue>(new PyInt(type), new PyReal(value(type))))]);

        var depleted = await DepletedFieldAsync(planetId, call.Cancellation);
        double Base(int type) => field.ValueAt(planetId, type, theta, phi);
        double Pressure(int type) => depleted.PressureAt(planetId, type, theta, phi);
        return Py.Dict(
            ("base", Map(Base)),
            ("quality", Map(type => PlanetSurvey.QualityOf(field, planetId, type))),
            ("deplete", Map(Pressure)),
            ("raw", Map(type => Base(type) - Pressure(type))),
            ("final", Map(type => depleted.ValueAt(planetId, type, theta, phi))));
    }

    [Method("GMGetCompleteResource")]
    public async ValueTask<PyValue> GMGetCompleteResource(ServiceCall call)
    {
        if (!GameMasterRoles.Has(call.Session, GameMasterRoles.Gml) ||
            call.BoundObjectParameters is not { } bound || Integral(bound) is not > 0 ||
            Integral(call.Arg(0)) is not { } type || type is <= 0 or > int.MaxValue)
            return PyNone.Instance;

        var planetId = PlanetOf(call);
        var body = await BodyAsync(planetId, call.Cancellation);
        return PlanetSurvey.ResourcesOf(body.TypeId).Contains((int)type)
            ? await ResourceLayerAsync(planetId, (int)type, ResourceHarmonics.MaxBands, PyNone.Instance, call.Cancellation)
            : PyNone.Instance;
    }

    /// <summary>
    /// GetPlanetResourceInfo: the planet's client-defined resources and their quality on the client's display scale (resourceController lists them).
    /// The type set follows the client resource distribution; the numeric qualities remain based on the deterministic field (PI_DESIGN.md D1).
    /// </summary>
    [Method("GetPlanetResourceInfo")]
    public async ValueTask<PyValue> GetPlanetResourceInfo(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var body = await BodyAsync(planetId, call.Cancellation);
        var survey = PlanetSurvey.ResourcesOf(body.TypeId)
            .Select(type => new KeyValuePair<PyValue, PyValue>(new PyInt(type), new PyReal(PlanetSurvey.QualityOf(field, planetId, type))));
        return new PyDict([.. survey]);
    }

    /// <summary>UserUpdateNetwork(changes): the batch of the client's command stream, applied in one transaction (clientPlanet.SubmitChanges).</summary>
    [Method("UserUpdateNetwork")]
    public async ValueTask<PyValue> UserUpdateNetwork(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var owner = RequireOwner(call);
        var changes = Changes(call.Arg(0));
        var snapshot = await ChangeAsync(owner, planetId, async (colony, context) =>
        {
            var commands = new List<ColonyCommand>();
            foreach (var change in changes) commands.Add(await DecodeAsync(change, colony, context, call.Cancellation));
            return commands;
        }, call.Cancellation, session: call.Session, returnSnapshot: true);
        return Py.KeyVal([.. snapshot.Snapshot]);
    }

    /// <summary>
    /// GMForceInstallProgram(pinID, typeID, cycleTime, lifetimeHours, qtyPerCycle, headRadius): the game master's program on an extractor
    /// control unit of the caller's colony. Served to ROLE_GML only (the client shows the deposit designer to that role alone).
    /// </summary>
    [Method("GMForceInstallProgram")]
    public async ValueTask<PyValue> GMForceInstallProgram(ServiceCall call)
    {
        RequireGameMaster(call);
        var planetId = PlanetOf(call);
        var owner = RequireOwner(call);
        var pinId = Integral(call.Arg(0)) ?? 0;
        var typeId = (int)(Integral(call.Arg(1)) ?? 0);
        var cycleTime = Integral(call.Arg(2)) ?? 0;
        var hours = Math.Min(Integral(call.Arg(3)) ?? 0, long.MaxValue / PlanetRules.Hour);
        var qtyPerCycle = Integral(call.Arg(4)) ?? 0;
        var headRadius = Number(call.Arg(5));
        await ChangeAsync(owner, planetId, (_, _) => Task.FromResult<List<ColonyCommand>>(
            [new GmForceInstallProgramCommand(pinId, typeId, cycleTime, hours * PlanetRules.Hour, qtyPerCycle, headRadius)]), call.Cancellation);
        return PyNone.Instance;
    }

    /// <summary>GMAddCommodity(pinID, typeID, quantity): the game master's commodity on a pin of the caller's colony (ROLE_GML only).</summary>
    [Method("GMAddCommodity")]
    public async ValueTask<PyValue> GMAddCommodity(ServiceCall call)
    {
        RequireGameMaster(call);
        var planetId = PlanetOf(call);
        var owner = RequireOwner(call);
        var pinId = Integral(call.Arg(0)) ?? 0;
        var typeId = (int)(Integral(call.Arg(1)) ?? 0);
        var quantity = Integral(call.Arg(2)) ?? 0;
        await ChangeAsync(owner, planetId, (_, _) => Task.FromResult<List<ColonyCommand>>([new GmAddCommodityCommand(pinId, typeId, quantity)]), call.Cancellation);
        return PyNone.Instance;
    }

    /// <summary>GMConvertCommandCenter(pinID): the command center takes the type of its planet (ROLE_GML only).</summary>
    [Method("GMConvertCommandCenter")]
    public async ValueTask<PyValue> GMConvertCommandCenter(ServiceCall call)
    {
        RequireGameMaster(call);
        var planetId = PlanetOf(call);
        var owner = RequireOwner(call);
        var pinId = Integral(call.Arg(0)) ?? 0;
        await ChangeAsync(owner, planetId, (_, _) => Task.FromResult<List<ColonyCommand>>([new GmConvertCommandCenterCommand(pinId)]), call.Cancellation);
        return PyNone.Instance;
    }

    [Method("GMGetSynchedServerState")]
    public async ValueTask<PyValue> GMGetSynchedServerState(ServiceCall call)
    {
        RequireGameMaster(call);
        var planetId = PlanetOf(call);
        var owner = Integral(call.Arg(0)) ?? call.Session.CharacterId ?? 0;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var colony = owner == 0 ? null : await SnapshotAsync(owner, planetId, call.Cancellation);
        var duration = System.Diagnostics.Stopwatch.GetElapsedTime(started).Ticks;
        var fields = colony ??
        [
            ("level", new PyInt(0)),
            ("currentSimTime", new PyLong(Ticks())),
            ("pins", new PyList([])),
            ("links", new PyList([])),
            ("routes", new PyList([])),
        ];
        return Py.Tuple(new PyLong(duration), Py.KeyVal([("ownerID", new PyLong(owner)), .. fields]));
    }

    /// <summary>
    /// GMRunDepletionSim(typeID, info): the depletion pin window's points (longitude, latitude, amount, duration in minutes, headRadius)
    /// extract from the planet's shared resource layer for info.totalDuration.
    /// </summary>
    [Method("GMRunDepletionSim")]
    public async ValueTask<PyValue> GMRunDepletionSim(ServiceCall call)
    {
        RequireGameMaster(call);
        static IReadOnlyList<KeyValuePair<PyValue, PyValue>> Fields(PyValue value) =>
            [.. JsSemantics.DictEntries(value is PyObject obj ? obj.Args : value)];
        static PyValue? Read(IReadOnlyList<KeyValuePair<PyValue, PyValue>> fields, string name) =>
            fields.FirstOrDefault(pair => JsSemantics.StringValue(pair.Key) == name).Value;
        var info = Fields(call.Arg(1));
        var total = Integral(Read(info, "totalDuration")) ?? 0;
        var rows = Read(info, "points") switch { PyList list => list.Items, PyTuple tuple => tuple.Items, _ => [] };
        var points = new List<(Head Head, double Amount, long Duration, double HeadRadius)>();
        foreach (var row in rows.Take(PlanetRules.EcuMaxHeads * 10))
        {
            var fields = Fields(row);
            var (longitude, latitude) = (Number(Read(fields, "longitude")), Number(Read(fields, "latitude")));
            var (amount, minutes, radius) = (Number(Read(fields, "amount")), Number(Read(fields, "duration")), Number(Read(fields, "headRadius")));
            if (double.IsFinite(longitude) && double.IsFinite(latitude) && double.IsFinite(amount) && amount > 0 &&
                minutes is >= 1 and <= 525_600 && double.IsFinite(radius))
                points.Add((new Head(points.Count, latitude, longitude), amount, (long)minutes * TimeSpan.TicksPerMinute,
                    Math.Clamp(radius, PlanetRules.RadiusMin, PlanetRules.RadiusMax)));
        }
        var planetId = PlanetOf(call);
        var body = await BodyAsync(planetId, call.Cancellation);
        if (Integral(call.Arg(0)) is not (> 0 and <= int.MaxValue and { } type) || !PlanetSurvey.ResourcesOf(body.TypeId).Contains((int)type) ||
            total is <= 0 or > 3650 * TimeSpan.TicksPerDay || points.Count == 0)
            return PyNone.Instance;

        await using var connection = await source.OpenConnectionAsync(call.Cancellation);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation);
        var depleted = new ResourceDepletion(field, planetId, Ticks());
        depleted.Load(await store.LockDepletionAsync(connection, transaction, planetId, call.Cancellation));
        depleted.Simulate((int)type, catalog.TypesInGroup(PlanetGroups.Ecu).MinBy(extractor => extractor.TypeId)!, total, points);
        if (depleted.Changed)
            await store.SaveDepletionAsync(connection, transaction, planetId, depleted.Events, call.Cancellation);
        await transaction.CommitAsync(call.Cancellation);
        return PyNone.Instance;
    }

    /// <summary>
    /// GMCreateNuggetLayer(planetID, typeID): the client shows the layer with GMGetCompleteResource right after. The resource field already
    /// holds its rich spots, so nothing is generated.
    /// </summary>
    [Method("GMCreateNuggetLayer")]
    public PyValue GMCreateNuggetLayer(ServiceCall call)
    {
        RequireGameMaster(call);
        return PyNone.Instance;
    }

    private static void RequireGameMaster(ServiceCall call)
    {
        if (!GameMasterRoles.Has(call.Session, GameMasterRoles.Gml))
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("This planet command requires a staff account.")));
    }

    /// <summary>UserAbandonPlanet: the colony goes; its pins' items go with it.</summary>
    [Method("UserAbandonPlanet")]
    public async ValueTask<PyValue> UserAbandonPlanet(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var owner = RequireOwner(call);
        await ChangeAsync(owner, planetId, (colony, _) => Task.FromResult<List<ColonyCommand>>([new RemovePinCommand(CommandCenterOf(colony))]), call.Cancellation);
        return PyNone.Instance;
    }

    /// <summary>UserLaunchCommodities(commandPinID, {typeID: qty}): the commodities go into orbit; the launch time comes back.</summary>
    [Method("UserLaunchCommodities")]
    public async ValueTask<PyValue> UserLaunchCommodities(ServiceCall call)
    {
        var scheduler = _scheduler ?? throw new InvalidOperationException("The planet launch placement handler has not been registered.");
        var planetId = PlanetOf(call);
        var owner = RequireOwner(call);
        var pinId = Integral(call.Arg(0)) ?? 0;
        var commodities = Commodities(call.Arg(1));
        var body = await BodyAsync(planetId, call.Cancellation);
        long launchTime = 0;
        decimal exportTax = 0;
        await ChangeAsync(owner, planetId, (colony, _) =>
        {
            launchTime = colony.Launch(pinId, commodities);
            exportTax = Math.Round((decimal)Customs.ExportTax(catalog, colony.Pins[pinId].TypeId, commodities, PlanetRules.LaunchTaxRate),
                2, MidpointRounding.AwayFromZero);
            return Task.FromResult<List<ColonyCommand>>([]);
        }, call.Cancellation, extra: async (connection, transaction, nowUnixMs) =>
        {
            decimal? balance = null;
            if (exportTax > 0)
            {
                try
                {
                    balance = await wallets.AdjustAsync(connection, transaction, owner, -exportTax, planetId, RefPlanetaryExportTax,
                        "Planetary export tax", nowUnixMs, $"pi-launch:{owner}:{planetId}:{launchTime}:{Guid.NewGuid():N}", call.Cancellation, planetId);
                }
                catch (InsufficientFundsException error)
                {
                    throw NotEnoughPlanetaryFunds(exportTax, error.AvailableBalance ?? 0m);
                }
            }
            var container = await items.CreateAsync(connection, transaction, new NewItem(LaunchContainerType, owner, body.SolarSystemId, ContainerFlag, 1, Singleton: true), call.Cancellation);
            foreach (var (type, quantity) in commodities)
                await items.CreateAsync(connection, transaction, new NewItem(type, owner, container, ContainerFlag, quantity), call.Cancellation);
            var position = body.LaunchPosition(Random.Shared);
            var launch = new LaunchRecord(0, owner, planetId, body.SolarSystemId, container, true,
                launchTime, launchTime + PlanetRules.LaunchLifetime, position.X, position.Y, position.Z,
                System.Text.Json.JsonSerializer.Serialize(commodities.ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value)));
            var launchId = await store.InsertLaunchAsync(connection, transaction, launch, call.Cancellation);
            await scheduler.ScheduleAsync(connection, transaction, new JobSpec(LaunchPlacementJobKind, nowMs())
            {
                Key = $"launch:{launchId}",
                Payload = new LaunchPlacementPayload(owner, launch with { LaunchId = launchId }),
            }, call.Cancellation);
            return balance;
        });
        // The scheduler may run the job immediately; start it only after the client's RPC response is on the wire.
        call.Session.AfterResponse(scheduler.Wake);
        return new PyLong(launchTime);
    }

    /// <summary>
    /// Puts a launch's can in space two radii out from its planet, where the launch record says: the simulation's ball of a can, and its space row
    /// </summary>
    private async Task PlaceLaunchCanJobAsync(JobContext job, CancellationToken cancellationToken)
    {
        var payload = job.Payload<LaunchPlacementPayload>()
            ?? throw new InvalidDataException("Planet launch placement job payload is missing.");
        try
        {
            await PlaceLaunchCanAsync(payload.Launch, payload.OwnerId, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine($"eve-host: launch can {payload.Launch.ItemId} placement failed; retrying: {error.Message}");
            job.RunAgainAt(job.NowMs + LaunchPlacementRetryMs, payload);
            return;
        }
        job.AfterCommit(_ => notifyLaunches(payload.OwnerId));
    }

    private async Task PlaceLaunchCanAsync(LaunchRecord launch, long owner, CancellationToken cancellationToken)
    {
        if (simulation is null || spaceItems is null || dogma is null)
            throw new InvalidOperationException("Planet launch placement needs the simulation, space item store, and dogma data.");
        await dogma.EnsureTypesAsync([LaunchContainerType], cancellationToken);
        var type = dogma.Type(LaunchContainerType);
        var radius = type?.Attributes.GetValueOrDefault(162, LaunchCanRadius) ?? LaunchCanRadius;
        double[] position = [launch.X, launch.Y, launch.Z];
        double[] direction = [1, 0, 0];
        var expiresMs = (launch.ExpiresTicks - FileTimeUnixEpochTicks) / FileTimeTicksPerMillisecond;
        await spaceItems.SaveAsync(new SpaceItem(launch.ItemId, (int)launch.SolarSystemId, position, direction, radius, LaunchCanGroup, 0, owner, 0, 0, 0, expiresMs),
            cancellationToken);
        // The space-item sweep also removes inventory for launches first handled after expiry.
        if (expiresMs <= nowMs())
            return;

        simulation.PlaceWreck(new SimPlaceWreck(SimSceneKey.SolarSystem((int)launch.SolarSystemId), launch.ItemId, LaunchCanGroup,
            new SimWreckKind(LaunchContainerType, type?.Name ?? "Cargo Container", type?.GraphicId ?? 0), position, direction, radius, 0,
            new SimCredit(owner, 0, 0, 0), false));
    }

    private const long FileTimeUnixEpochTicks = 116_444_736_000_000_000L;
    private const long FileTimeTicksPerMillisecond = 10_000L;

    /// <summary>UserTransferCommodities(path, commodities): an expedited transfer between two of the colony's pins.</summary>
    [Method("UserTransferCommodities")]
    public async ValueTask<PyValue> UserTransferCommodities(ServiceCall call)
    {
        var planetId = PlanetOf(call);
        var owner = RequireOwner(call);
        var path = Ids(call.Arg(0));
        var commodities = Commodities(call.Arg(1));
        var times = (0L, 0L);
        await ChangeAsync(owner, planetId, (colony, _) =>
        {
            times = colony.ExpeditedTransfer(path, commodities);
            return Task.FromResult<List<ColonyCommand>>([]);
        }, call.Cancellation);
        return Py.Tuple(new PyLong(times.Item1), new PyLong(times.Item2));
    }

    /// <summary>A colony rule's refusal as the client's dialog, with the values its text names.</summary>
    internal static MachoWrappedException UserErrorOf(PlanetRefusal refusal) => MachoErrors.ThrowUserError(refusal.Key,
        [.. refusal.Values.Select(entry => (entry.Name, entry.Value switch
        {
            string text => (PyValue)new PyStr(text),
            int type when entry.Name is "typeName" or "ecu" or "skillName" => Py.Tuple(new PyInt(4), new PyInt(type)),
            _ => new PyLong(Convert.ToInt64(entry.Value, System.Globalization.CultureInfo.InvariantCulture)),
        }))]);

    private sealed class ChangeContext(NpgsqlConnection connection, NpgsqlTransaction transaction, long owner, long planetId, ClientSession? session)
    {
        public NpgsqlConnection Connection { get; } = connection;
        public NpgsqlTransaction Transaction { get; } = transaction;
        public long Owner { get; } = owner;
        public long PlanetId { get; } = planetId;
        public ClientSession? Session { get; } = session;
        public Dictionary<(long Kind, long Number), long> PinIds { get; } = [];
        public Dictionary<(long Kind, long Number), long> RouteIds { get; } = [];
        public List<ItemChanged> InventoryChanges { get; } = [];
    }

    private sealed record ChangeResult(long Owner, long PlanetId, IReadOnlyList<(string, PyValue)> Snapshot);

    public Task<IReadOnlyList<ColonyDocument>> GmColoniesAsync(long owner, CancellationToken cancellationToken) => store.ColoniesOfAsync(owner, cancellationToken);

    public async Task GmChangeAsync(long owner, long planetId, ColonyCommand command, CancellationToken cancellationToken) =>
        await ChangeAsync(owner, planetId, (_, _) => Task.FromResult<List<ColonyCommand>>([command]), cancellationToken);

    /// <summary>
    /// One change of a colony: locks it, runs the colony to now, lets <paramref name="build"/> make the commands (and the direct
    /// </summary>
    private async Task<ChangeResult> ChangeAsync(long owner, long planetId, Func<Colony, ChangeContext, Task<List<ColonyCommand>>> build,
        CancellationToken cancellationToken, Func<NpgsqlConnection, NpgsqlTransaction, long, Task<decimal?>>? extra = null, ClientSession? session = null,
        bool returnSnapshot = false)
    {
        try
        {
            return await ChangeCoreAsync(owner, planetId, build, cancellationToken, extra, session, returnSnapshot);
        }
        catch (PlanetRefusal refusal)
        {
            throw UserErrorOf(refusal);
        }
    }

    private async Task<ChangeResult> ChangeCoreAsync(long owner, long planetId, Func<Colony, ChangeContext, Task<List<ColonyCommand>>> build,
        CancellationToken cancellationToken, Func<NpgsqlConnection, NpgsqlTransaction, long, Task<decimal?>>? extra, ClientSession? session,
        bool returnSnapshot)
    {
        var body = await BodyAsync(planetId, cancellationToken);
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var context = new ChangeContext(connection, transaction, owner, planetId, session);
        await LockOwnerColoniesAsync(connection, transaction, owner, cancellationToken);
        var doc = await store.LockAsync(connection, transaction, owner, planetId, cancellationToken);
        var nowUnixMs = nowMs();
        var now = Py.FileTimeFromUnixMs(nowUnixMs);
        var depleted = new ResourceDepletion(field, planetId, now);
        var colony = doc?.ToColony(catalog, depleted) ??
            new Colony(catalog, depleted, planetId, body.TypeId, body.Radius, owner) { CurrentSimTime = now };
        colony.RunTo(now);
        var hadPins = colony.Pins.Count > 0;
        var commands = await build(colony, context);
        var beforeRemoval = commands.Any(command => command is RemovePinCommand) ? colony.Pins.Keys.ToArray() : [];
        var placesCenter = commands.Any(command => command is CreatePinCommand pin && catalog.KindOf(pin.TypeId) == PinKind.CommandCenter);
        var otherColonies = placesCenter ? await store.OtherColoniesAsync(connection, transaction, owner, planetId, cancellationToken) : 0;
        var consolidation = otherColonies > 0 ? await SkillLevelAsync(connection, transaction, owner, TypeInterplanetaryConsolidation, cancellationToken) : 0;
        var upgrades = commands.Any(command => command is UpgradeCommandCenterCommand)
            ? await SkillLevelAsync(connection, transaction, owner, TypeCommandCenterUpgrade, cancellationToken) : 0;
        if (commands.Any(command => command is InstallProgramCommand { TypeId: not null }))
            depleted.Load(await store.LockDepletionAsync(connection, transaction, planetId, cancellationToken));
        var outcome = colony.ApplyCommands(commands, new ColonyContext(otherColonies, consolidation, upgrades, long.MaxValue));
        if (depleted.Changed)
            await store.SaveDepletionAsync(connection, transaction, planetId, depleted.Events, cancellationToken);
        var balance = extra is null ? null : await extra(connection, transaction, nowUnixMs);
        if (beforeRemoval.Length != 0)
            await items.DeleteOwnedAtAsync(connection, transaction, beforeRemoval.Where(id => !colony.Pins.ContainsKey(id)).ToArray(),
                owner, planetId, cancellationToken);
        if (outcome.IskCost > 0)
        {
            try
            {
                balance = await wallets.AdjustAsync(connection, transaction, owner, -outcome.IskCost, 0, PlanetaryConstructionRef, "planetary interaction",
                    nowUnixMs, $"pi:{owner}:{planetId}:{now}:{Guid.NewGuid():N}", cancellationToken, planetId);
            }
            catch (InsufficientFundsException error)
            {
                throw NotEnoughPlanetaryFunds(outcome.IskCost, error.AvailableBalance ?? 0m);
            }
        }
        var snapshot = returnSnapshot && !outcome.Abandoned ? Snapshot(colony) : [];
        await store.SaveAsync(connection, transaction, owner, planetId, outcome.Abandoned ? null : ColonyDocument.From(colony), now, cancellationToken);
        // a planet with pins has its customs office (the client's launchpad reaches it through the office's ball in space)
        var hasPins = !outcome.Abandoned && colony.Pins.Count > 0;
        var office = hasPins ? await EnsureOfficeAsync(connection, transaction, planetId, body.SolarSystemId, cancellationToken) : null;
        var inventoryTypes = new Dictionary<int, TypeDef>();
        if (context.Session is not null && context.InventoryChanges.Count > 0)
        {
            var staticData = dogma ?? throw new InvalidOperationException("Planet command-center inventory notifications require item type static data.");
            await staticData.EnsureTypesAsync(context.InventoryChanges.Select(change => change.After.TypeId).Distinct().ToArray(), cancellationToken);
            foreach (var typeId in context.InventoryChanges.Select(change => change.After.TypeId).Distinct())
                inventoryTypes[typeId] = staticData.Type(typeId) ?? throw new InvalidOperationException($"The SDE has no item type {typeId}.");
        }
        await transaction.CommitAsync(cancellationToken);
        await connection.CloseAsync();
        if (balance is { } committedBalance)
            wallets.AnnounceCommitted(new(owner, 1000, committedBalance));
        if (context.Session is { } changedSession)
        {
            foreach (var change in context.InventoryChanges)
            {
                var type = inventoryTypes[change.After.TypeId];
                try
                {
                    ShipNotifications.SendItemChange(changedSession, change, item => new ItemRow(
                        item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
                        item.Singleton ? -1 : item.Quantity, type.GroupId, type.CategoryId));
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"eve-host: command-center inventory notification failed for item {change.After.Id}: {error.Message}");
                }
            }
        }
        if (office is not null)
        {
            try { await RestoreCustomsOrbitalAsync(office.Id, cancellationToken); }
            catch (Exception error) { Console.Error.WriteLine($"eve-host: customs office placement failed after planet {planetId} committed: {error.Message}"); }
        }
        if (hadPins || hasPins)
        {
            try
            {
                var notifyChange = hadPins != hasPins && notifyColonyPresence is not null ? notifyColonyPresence : notify;
                await notifyChange(owner, new PyInt(planetId));
            }
            catch (Exception error) { Console.Error.WriteLine($"eve-host: planet {planetId} notification failed after colony commit: {error.Message}"); }
        }
        return new ChangeResult(owner, planetId, snapshot);
    }

    private static MachoWrappedException NotEnoughPlanetaryFunds(decimal amount, decimal balance) =>
        MachoErrors.ThrowUserError("NotEnoughMoney", ("amount", new PyReal((double)amount)), ("balance", new PyReal((double)balance)));

    private static async Task LockOwnerColoniesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('eve.pi.owner:' || $1::text, 0))", connection, transaction)
        {
            Parameters = { new() { Value = owner } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<int> SkillLevelAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long owner, int typeId, CancellationToken cancellationToken) =>
        await skills.LevelAsync(connection, transaction, owner, typeId, cancellationToken);

    // ----- the client's command stream -----

    /// <summary>One change as the client sends it: the command id and its argument tuple.</summary>
    private static List<(int Id, PyTuple Args)> Changes(PyValue value)
    {
        var list = new List<(int, PyTuple)>();
        var items = value switch { PyList l => l.Items, PyTuple t => t.Items, _ => [] };
        foreach (var entry in items)
            if (entry is PyTuple { Items.Count: 2 } pair && pair.Items[0] is PyInt id && pair.Items[1] is PyTuple args)
                list.Add(((int)id.Value, args));
            else if (entry is PyTuple { Items.Count: >= 2 } fallback && Integral(fallback.Items[0]) is { } fid)
                list.Add(((int)fid, new PyTuple([.. fallback.Items.Skip(1)])));
        return list;
    }

    private static (long Kind, long Number)? TemporaryId(PyValue value) =>
        value is PyTuple { Items.Count: 2 } pair && Integral(pair.Items[0]) is { } kind && Integral(pair.Items[1]) is { } number ? (kind, number) : null;

    private static long Real(ChangeContext c, PyValue value, Dictionary<(long, long), long> map) =>
        TemporaryId(value) is { } temp ? map.TryGetValue(temp, out var real) ? real : throw MachoErrors.ThrowUserError("PinDoesNotExist") : Integral(value) ?? 0;

    /// <summary>Decodes one command of the stream, creating the pins' items and mapping the client's temporary ids.</summary>
    private async Task<ColonyCommand> DecodeAsync((int Id, PyTuple Args) change, Colony colony, ChangeContext c, CancellationToken cancellationToken)
    {
        var a = change.Args.Items;
        PyValue At(int i) => i < a.Count ? a[i] : PyNone.Instance;
        switch (change.Id)
        {
            case 1:
            {
                var typeId = (int)(Integral(At(1)) ?? 0);
                var kind = colony.Catalog.KindOf(typeId) ?? throw MachoErrors.ThrowUserError("InvalidPinType");
                long pinId;
                // the client names the command center in its ship by its item id; only what the colony builds itself gets a temporary id
                if (kind != PinKind.CommandCenter && TemporaryId(At(0)) is { } temp)
                {
                    pinId = await items.CreateAsync(c.Connection, c.Transaction, new NewItem(typeId, c.Owner, c.PlanetId, 0), cancellationToken);
                    c.PinIds[temp] = pinId;
                }
                else
                {
                    pinId = Integral(At(0)) ?? 0;
                    if (kind == PinKind.CommandCenter)
                    {
                        var hold = await items.LockAndGetAsync(c.Connection, c.Transaction, pinId, cancellationToken)
                            ?? throw MachoErrors.ThrowUserError("CannotBuildCommandPin");
                        if (hold.OwnerId != c.Owner || hold.TypeId != typeId || !await InShipAtPlanetAsync(c, hold, cancellationToken))
                            throw MachoErrors.ThrowUserError("CannotBuildCommandPin");
                        if (!hold.Singleton && hold.Quantity > 1)
                        {
                            var after = hold with { Quantity = hold.Quantity - 1 };
                            await items.SetQuantityAsync(c.Connection, c.Transaction, pinId, after.Quantity, cancellationToken);
                            c.InventoryChanges.Add(new ItemChanged(after, hold.LocationId, hold.Flag, hold.Quantity));
                        }
                        else
                        {
                            await items.DeleteAsync(c.Connection, c.Transaction, pinId, cancellationToken);
                            // Clear the hold flag as well so flag-filtered client lists cannot show the consumed item.
                            c.InventoryChanges.Add(new ItemChanged(hold with { LocationId = CharacterShips.JunkLocation, Flag = ItemFlags.InSpace },
                                hold.LocationId, hold.Flag, hold.Quantity));
                        }
                    }
                }
                return new CreatePinCommand(pinId, typeId, Number(At(2)), Number(At(3)));
            }
            case 2:
                return new RemovePinCommand(Real(c, At(0), c.PinIds));
            case 3:
                return new CreateLinkCommand(Real(c, At(0), c.PinIds), Real(c, At(1), c.PinIds), colony.Catalog.LinkTypeId, (int)(Integral(At(2)) ?? 0));
            case 4:
                return new RemoveLinkCommand(Real(c, At(0), c.PinIds), Real(c, At(1), c.PinIds));
            case 5:
                return new SetLinkLevelCommand(Real(c, At(0), c.PinIds), Real(c, At(1), c.PinIds), (int)(Integral(At(2)) ?? 0));
            case 6:
            {
                long routeId;
                if (TemporaryId(At(0)) is { } temp)
                {
                    routeId = colony.NewRouteId();
                    c.RouteIds[temp] = routeId;
                }
                else routeId = Integral(At(0)) ?? 0;
                var path = (At(1) switch { PyList l => l.Items, PyTuple t => t.Items, _ => [] }).Select(v => Real(c, v, c.PinIds)).ToList();
                return new CreateRouteCommand(routeId, path, (int)(Integral(At(2)) ?? 0), Integral(At(3)) ?? 0);
            }
            case 7:
                return new RemoveRouteCommand(Real(c, At(0), c.RouteIds));
            case 8:
                return new SetSchematicCommand(Real(c, At(0), c.PinIds), (int)(Integral(At(1)) ?? 0));
            case 9:
                return new UpgradeCommandCenterCommand(Real(c, At(0), c.PinIds), (int)(Integral(At(1)) ?? 0));
            case 10:
                return new AddExtractorHeadCommand(Real(c, At(0), c.PinIds), (int)(Integral(At(1)) ?? 0), Number(At(2)), Number(At(3)));
            case 11:
                return new KillExtractorHeadCommand(Real(c, At(0), c.PinIds), (int)(Integral(At(1)) ?? 0));
            case 12:
                return new MoveExtractorHeadCommand(Real(c, At(0), c.PinIds), (int)(Integral(At(1)) ?? 0), Number(At(2)), Number(At(3)));
            case 13: // InstallProgram(pinID, typeID or None, headRadius)
                return new InstallProgramCommand(Real(c, At(0), c.PinIds), Integral(At(1)) is { } type ? (int)type : null, Number(At(2)));
            default:
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr($"Unknown planetary change {change.Id}")));
        }
    }

    /// <summary>The colony as the client reads it (clientPlanet._PrimeColony), run to now, not saved.</summary>
    /// <summary>
    /// Whether the command center lies in a hold of the pilot's ship, in space in the planet's system: what the client offers
    /// (planetEditModeContainer.py GetBuildEntryDisabledHint).
    /// </summary>
    private async Task<bool> InShipAtPlanetAsync(ChangeContext c, Item center, CancellationToken cancellationToken) =>
        center.Flag is ItemFlags.Cargo or CommandCenterHoldFlag or ColonyResourcesHoldFlag
        && c.Session?.GetInt("shipid") is { } shipId && center.LocationId == shipId
        && await items.LockAndGetAsync(c.Connection, c.Transaction, shipId, cancellationToken) is { } ship
        && ship.OwnerId == c.Owner && ship.Flag == ItemFlags.InSpace
        && ship.LocationId == (await BodyAsync(c.PlanetId, cancellationToken)).SolarSystemId;

    private const int CommandCenterHoldFlag = 148;
    private const int ColonyResourcesHoldFlag = 185;

    private async Task<List<(string, PyValue)>?> SnapshotAsync(long owner, long planetId, CancellationToken cancellationToken)
    {
        var doc = await store.ReadAsync(owner, planetId, cancellationToken);
        if (doc is null) return null;
        var colony = doc.ToColony(catalog, field);
        colony.RunTo(Ticks());
        return Snapshot(colony);
    }

    private List<(string, PyValue)> Snapshot(Colony colony) =>
    [
        ("level", new PyInt(colony.Level)),
        ("currentSimTime", new PyLong(colony.CurrentSimTime)),
        ("pins", new PyList([.. PinRows(colony, null)])),
        ("links", new PyList([.. colony.Links.Values.OrderBy(l => l.End1).ThenBy(l => l.End2).Select(l => (PyValue)Py.KeyVal(
            ("typeID", new PyInt(l.TypeId)), ("endpoint1", new PyInt(l.End1)), ("endpoint2", new PyInt(l.End2)), ("level", new PyInt(l.Level))))])),
        ("routes", new PyList([.. colony.Routes.Values.OrderBy(r => r.Id).Select(r => (PyValue)Py.KeyVal(
            ("routeID", new PyLong(r.Id)), ("charID", new PyInt(r.OwnerId)), ("path", new PyList([.. r.Path.Select(p => (PyValue)new PyLong(p))])),
            ("commodityTypeID", new PyInt(r.TypeId)), ("commodityQuantity", new PyLong(r.Quantity))))])),
    ];

    private static List<PyValue> PinRows(Colony colony, PinKind? kind) =>
        [.. colony.Pins.Values.OrderBy(p => p.Id).Where(p => kind is null || p.Kind == kind).Select(PinRow)];

    /// <summary>One pin as the client's <c>RestorePinFromRow</c> reads it: the common fields, and the ones of its kind.</summary>
    private static PyValue PinRow(Pin p)
    {
        var fields = new List<(string, PyValue)>
        {
            ("pinID", new PyLong(p.Id)),
            ("id", new PyLong(p.Id)),
            ("typeID", new PyInt(p.TypeId)),
            ("ownerID", new PyInt(p.OwnerId)),
            ("latitude", new PyReal(p.Latitude)),
            ("longitude", new PyReal(p.Longitude)),
            ("lastRunTime", p.LastRunTime is { } run ? new PyLong(run) : PyNone.Instance),
            ("state", new PyInt(p.State)),
            ("contents", new PyDict([.. p.Contents.Select(kv => new KeyValuePair<PyValue, PyValue>(new PyInt(kv.Key), new PyInt(kv.Value)))])),
        };
        switch (p.Kind)
        {
            case PinKind.CommandCenter:
            case PinKind.Launchpad:
                fields.Add(("lastLaunchTime", p.LastLaunchTime is { } last ? new PyLong(last) : PyNone.Instance));
                break;
            case PinKind.Processor:
                fields.Add(("schematicID", p.SchematicId is { } schematic ? new PyInt(schematic) : PyNone.Instance));
                fields.Add(("hasReceivedInputs", PyValue.Of(p.HasReceivedInputs)));
                fields.Add(("receivedInputsLastCycle", PyValue.Of(p.ReceivedInputsLastCycle)));
                break;
            case PinKind.Ecu:
                fields.Add(("heads", new PyList([.. p.Heads.Select(h => (PyValue)Py.Tuple(new PyInt(h.Id), new PyReal(h.Latitude), new PyReal(h.Longitude)))])));
                fields.Add(("programType", p.ProgramType is { } type ? new PyInt(type) : PyNone.Instance));
                fields.Add(("cycleTime", p.ProgramType is null ? PyNone.Instance : new PyLong(p.CycleTime)));
                fields.Add(("expiryTime", p.ExpiryTime is { } expiry ? new PyLong(expiry) : PyNone.Instance));
                fields.Add(("installTime", p.InstallTime is { } install ? new PyLong(install) : PyNone.Instance));
                fields.Add(("qtyPerCycle", new PyLong(p.QtyPerCycle)));
                fields.Add(("headRadius", new PyReal(p.HeadRadius)));
                break;
        }
        return Py.KeyVal([.. fields]);
    }

    /// <summary>The compact pin summary used by planetSvc's other-owner views.</summary>
    private static PyValue PinSummary(MapPin pin) => Py.KeyVal(
        ("pinID", new PyLong(pin.Id)),
        ("id", new PyLong(pin.Id)),
        ("typeID", new PyInt(pin.TypeId)),
        ("ownerID", new PyLong(pin.OwnerId)),
        ("latitude", new PyReal(pin.Latitude)),
        ("longitude", new PyReal(pin.Longitude)));

    private async Task<PlanetBody> BodyAsync(long planetId, CancellationToken cancellationToken)
    {
        if (_bodies.TryGetValue(planetId, out var known)) return known;
        var body = await PlanetCatalogLoader.PlanetAsync(source, planetId, cancellationToken)
            ?? throw UnknownPlanet(planetId);
        _bodies[planetId] = body;
        return body;
    }

    private static MachoWrappedException UnknownPlanet(long planetId) =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr($"Unknown planet {planetId}")));

    private static long PlanetOf(ServiceCall call) =>
        call.BoundObjectParameters is { } parameters ? Integral(parameters) ?? 0 : Integral(call.Arg(0)) ?? UnboundPlanetKey;

    private static long RequireOwner(ServiceCall call) =>
        call.Session.CharacterId is { } owner ? owner : throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("No character selected")));

    private static long CommandCenterOf(Colony colony) =>
        colony.CommandCenter?.Id ?? throw MachoErrors.ThrowUserError("CannotManagePlanetWithoutCommandCenter");

    private long Ticks() => Py.FileTimeFromUnixMs(nowMs());

    private static long? Integral(PyValue? value) => value switch
    {
        PyInt i => i.Value,
        PyLong l => l.Value,
        PyReal r => (long)r.Value,
        _ => null,
    };

    private static double Number(PyValue? value) => value switch
    {
        PyReal r => r.Value,
        PyInt i => i.Value,
        PyLong l => l.Value,
        _ => 0,
    };

    private static List<long> Ids(PyValue value) =>
        (value switch { PyList l => l.Items, PyTuple t => t.Items, _ => [] }).Select(v => Integral(v) ?? 0).ToList();

    private static Dictionary<int, long> Commodities(PyValue value)
    {
        var result = new Dictionary<int, long>();
        if (value is PyDict dict)
            foreach (var (key, quantity) in dict.Entries)
                result[(int)(Integral(key) ?? 0)] = Integral(quantity) ?? 0;
        return result;
    }

    private static List<Head> ReadHeads(PyValue value) =>
        (value switch { PyList l => l.Items, PyTuple t => t.Items, _ => [] })
        .Select(h => h is PyTuple { Items.Count: >= 3 } head
            ? new Head((int)(Integral(head.Items[0]) ?? 0), Number(head.Items[1]), Number(head.Items[2]))
            : new Head(0, 0, 0)).ToList();

    private static IEnumerable<PyValue> ArgsOf(PyValue value) => value switch
    {
        PyTuple t => t.Items,
        PyList l => l.Items,
        _ => [],
    };

    // ----- the rowset descriptors (CRowset) of the planetMgr lists -----

    private static readonly Descriptor PlanetRowDescriptor = MakeDescriptor(["solarSystemID", "planetID", "typeID", "numberOfPins", "celestialIndex"], [3, 3, 3, 3, 3]);
    private static readonly Descriptor LaunchRowDescriptor = MakeDescriptor(
        ["launchID", "solarSystemID", "itemID", "ownerID", "planetID", "status", "launchTime", "x", "y", "z"], [3, 3, 20, 3, 3, 17, 64, 5, 5, 5]);

    private static PyValue CRowset(Descriptor descriptor, IReadOnlyList<PyValue> rows) => new PyObjectEx(ObjectExKind.Ex2,
        Py.Tuple(Py.Tuple(new PyToken("carbon.common.script.sys.crowset.CRowset")), Py.Dict(("header", descriptor.Header))), rows, []);

    private static Descriptor MakeDescriptor(string[] columns, long[] types) => Descriptor.FromHeader(new PyObjectEx(ObjectExKind.Ex1,
        Py.Tuple(new PyToken("blue.DBRowDescriptor"), Py.Tuple(Py.Tuple([.. columns.Select((name, index) =>
            (PyValue)Py.Tuple(new PyStr(name), new PyInt(types[index])))]))), [], []));

    /// <summary>The wallet reference of a planetary construction charge (appConst refPlanetaryConstruction).</summary>
    private const int PlanetaryConstructionRef = 98;
    private const int TypeInterplanetaryConsolidation = 2495;
    /// <summary>The can a launch is put in (Cargo Container, the type of the cans of CharacterShips), and its flag in space (0).</summary>
    private const int LaunchContainerType = 23;
    /// <summary>The group of a can (Cargo Container, SDE group 12) and its radius when the type has no radius attribute (162).</summary>
    private const int LaunchCanGroup = 12;
    private const double LaunchCanRadius = 14;
    private const int ContainerFlag = 0;
    private const int TypeCommandCenterUpgrade = 2505;
}
