using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Dogma;

/// <summary>
/// The dogma service the client binds to for the place it is in (<c>dogmaIM</c>), and its first call, <c>GetAllInfo</c>: everything
/// the client needs to know about the character's ship, its fitting and the character. Working out attribute values is the job
/// of <c>Eve.Dogma</c>; this only loads what a character has, asks, and puts the answer in the shapes the client reads.
/// </summary>
public delegate ValueTask<bool?> SkillBoosterActivationHandler(
    long characterId,
    long itemId,
    string effectName,
    long? stationId,
    long? shipId,
    CancellationToken cancellationToken);

public sealed record StructureServiceModuleToggleResult(string? Error, IReadOnlyList<DogmaEvent> Events, bool RefreshFitting = false);

public delegate ValueTask<StructureServiceModuleToggleResult?> StructureServiceModuleToggleHandler(
    ClientSession session,
    long boundLocationId,
    long locationId,
    long moduleId,
    bool online,
    CancellationToken cancellationToken);

[Service("dogmaIM")]
public sealed partial class DogmaIMService(
    DogmaStatic statics, CharacterShips ships, Func<long> nowUnixMs, SkillBoosterActivationHandler activateBooster,
    CharacterDogmaSync? sync = null, ISpaceTargeting? space = null, ISpaceModules? modules = null, ISpaceHealth? health = null,
    ISpaceRounds? rounds = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null, Eve.Scheduler.LocalTimers? localTimers = null, Func<ClientSession, IReadOnlyList<long>, CancellationToken, Task<PyValue>>? injectSkillBooks = null,
    Func<ClientSession, CancellationToken, ValueTask>? createNewbieShip = null, ISpaceProbes? probes = null,
    Func<ClientSession, ShipSnapshot, CancellationToken, ValueTask<ShipSnapshot?>>? controlledStructureSnapshot = null,
    PilotAugmentationRpc? augmentations = null,
    Func<ClientSession, ShipSnapshot, CancellationToken, ValueTask<ShipSnapshot?>>? prepareSpaceDogma = null,
    Func<ClientSession, CancellationToken, ValueTask<ShipSnapshot?>>? snapshotProvider = null,
    Func<long, long, IReadOnlyList<long>, long, int?, long?, CancellationToken, Task<ShipOutcome>>? unloadAmmo = null,
    IWeaponBankStore? weaponBankStore = null,
    StructureServiceModuleToggleHandler? structureServiceModuleToggle = null,
    Func<long, IReadOnlyDictionary<int, bool>, CancellationToken, Task>? updateDroneSettings = null,
    Func<ClientSession, long, long, IReadOnlyList<long>, long, long?, int?, long?, CancellationToken, Task<ShipOutcome>>? unloadAmmoToContainer = null,
    Func<ClientSession, long, long, long, CancellationToken, Task<long?>>? ammoContainerSourceOwner = null,
    Func<ClientSession, long, CancellationToken, ValueTask<Item?>>? dockedStructureHull = null,
    Func<long, long, ulong, IReadOnlyCollection<long>, IReadOnlyList<DroneBayCondition>>? controlledDroneDamageConditions = null,
    Func<ClientSession, ShipSnapshot, CancellationToken, ValueTask<ShipSnapshot?>>? dockedStructureSnapshot = null,
    Func<ClientSession, long, bool, CancellationToken, Task<bool>>? changeContainerAnchor = null) : IBoundObjectReleaseHandler
{
    private readonly CharacterDogmaSync _sync = sync ?? new CharacterDogmaSync(statics, ships, nowUnixMs);

    private readonly Func<ClientSession, CancellationToken, ValueTask<ShipSnapshot?>>? _snapshotProvider = snapshotProvider;

    /// <summary>The waits of this service (a module reloading): the one in-memory timer service of the server.</summary>
    private readonly Eve.Scheduler.LocalTimers _timers = localTimers ?? new(log, delay);

    private DogmaInfo _info => _sync.Info;

    /// <summary>What a bound dogma object is: the session that opened it and the place it was opened for.</summary>
    private sealed record Context(long SessionId, long LocationId);

    private readonly ConcurrentDictionary<string, Context> _bound = new(StringComparer.Ordinal);

    private static PyValue None => PyNone.Instance;

    private static long? IdOf(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    /// <summary>A flag the client passes as a boolean, or None for "as usual".</summary>
    private static bool Flag(PyValue? value, bool fallback) => value switch
    {
        PyBool b => b.Value,
        PyInt n => n.Value != 0,
        PyLong n => n.Value != 0,
        _ => fallback,
    };

    public void OnBoundObjectReleased(string oid, ClientSession? session) => _bound.TryRemove(oid, out _);

    /// <summary>The proxy node serves every dogma object.</summary>
    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    private PyValue Bind(long locationId, ClientSession session)
    {
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        _bound[oid] = new Context(session.SessionId, locationId);
        session.Closed += () => _bound.TryRemove(oid, out _);
        return new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid), new PyLong(Py.FileTimeFromUnixMs(nowUnixMs())))));
    }

    /// <summary>
    /// <c>MachoBindObject((locationID, groupID), (method, args, kwargs))</c>: binds dogma for the place the client is in (its station), then makes
    /// the nested call, whose answer goes back with the bound object.
    /// </summary>
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var bindArguments = call.Arg(0) switch { PyTuple t => t.Items, PyList l => l.Items, _ => [] };
        var parameters = bindArguments.Count > 0 ? bindArguments[0] : call.Arg(0);
        // the place the client is in: the station it is docked at, or, when it is in space, the solar system
        var place = call.Session.DockedLocationId ?? (space is not null ? call.Session.GetInt("solarsystemid") : null);
        if (IdOf(parameters) is not > 0 || place is not > 0)
        {
            return None;
        }
        var location = IdOf(parameters)!.Value;
        // Docked Upwell clients still route their Dogma moniker through the enclosing solar system.
        if (place != location && call.Session.GetInt("structureid") == place
            && bindArguments.Count > 1 && IdOf(bindArguments[1]) == 5 && call.Session.GetInt("solarsystemid") == location)
            location = place.Value;
        else if (place != location)
        {
            // A delayed space-prime can arrive after the session has moved again.
            // Prime the current location, while retaining the normal location checks
            // for other binds and for docked sessions.
            if (call.Session.DockedLocationId is not null || space is null
                || call.Arg(0) is not PyTuple { Items.Count: > 1 } bindParameters
                || IdOf(bindParameters.Items[1]) != 5
                || call.Arg(1) is not PyTuple { Items.Count: > 0 } prime
                || JsSemantics.StringValue(prime.Items[0]) != "GetAllInfo")
                return None;
            location = place.Value;
        }
        var bound = Bind(location, call.Session);
        var oid = JsSemantics.StringValue(((PyTuple)((PySubStream)((PySubStruct)bound).Value).Decoded!).Items[0]);
        PyValue result = None;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && JsSemantics.StringValue(nested.Items[0]) is { } method)
        {
            result = await ((IService)this).CallAsync(new ServiceCall
            {
                Method = method,
                Args = nested.Items.Count > 1 && nested.Items[1] is PyTuple or PyList ? (nested.Items[1] is PyTuple a ? a.Items : ((PyList)nested.Items[1]).Items) : [],
                Kwargs = nested.Items.Count > 2 ? nested.Items[2] : None,
                Session = call.Session,
                CallId = call.CallId,
                BoundObjectId = oid,
                Cancellation = call.Cancellation,
            });
        }
        return Py.Tuple(bound, result);
    }

    /// <summary>
    /// <c>GetAllInfo(getCharInfo, getShipInfo, getStructureInfo)</c>: the ship the character sits in, what is fitted to it, the character and
    /// its brain. Each flag left out (None) is asked for, except the structure, which is asked for only inside one. When the character is
    /// asked for the client is then sent its attributes and its brain as events of their own.
    /// </summary>
    [Method("GetAllInfo")]
    public async ValueTask<PyValue> GetAllInfo(ServiceCall call)
    {
        if (BoundContextOf(call) is null || call.Session.CharacterId is not { } character
            || await ReadSnapshotAsync(call.Session, call.Cancellation) is not { } snapshot)
            return None;
        if (prepareSpaceDogma is not null && await prepareSpaceDogma(call.Session, snapshot, call.Cancellation) is { } dogmaSnapshot)
            snapshot = dogmaSnapshot;
        // a ship in space has taken what the simulation says, not what it had when it left the station
        if (health is not null && await health.ConditionAsync(call.Session, call.Cancellation) is { } live)
        {
            snapshot = snapshot.WithCondition(new ShipCondition(live.Damage, live.Charge, live.ShieldCharge, live.ArmorDamage, snapshot.Condition.Incapacitated));
        }
        var fileTime = Py.FileTimeFromUnixMs(nowUnixMs());
        var wantCharacter = Flag(call.Arg(0), true);
        var wantShip = Flag(call.Arg(1), true);
        var structureId = call.Session.GetInt("structureid");
        var wantStructure = Flag(call.Arg(2), structureId is > 0);
        Item? structureHull = null;
        ShipSnapshot? structureSnapshot = null;
        if (wantStructure && structureId is > 0 && structureId != snapshot.Ship.Id && dockedStructureHull is not null)
        {
            structureHull = await dockedStructureHull(call.Session, structureId.Value, call.Cancellation);
            if (structureHull is not null)
            {
                await statics.EnsureTypesAsync([structureHull.TypeId], call.Cancellation);
                if (dockedStructureSnapshot is not null)
                    structureSnapshot = await dockedStructureSnapshot(call.Session, snapshot, call.Cancellation);
            }
        }
        var syncCharacter = wantCharacter || (wantShip && !wantCharacter);
        var brain = syncCharacter ? _info.BuildBrain(snapshot) : null;
        var docked = call.Session.DockedLocationId is not null;
        var answer = _info.GetAllInfo(snapshot, wantCharacter, wantShip, wantStructure, fileTime,
            docked: docked, brain: brain, dockedStructureHull: structureHull, dockedStructureSnapshot: structureSnapshot,
            activeEffects: wantShip && !docked ? modules?.ActiveEffects(call.Session, snapshot.Ship.Id) : null);
        if (syncCharacter)
        {
            // sent after the answer: the client has the character before it is told how the character's attributes came to be
            var version = _sync.NextBrainVersion(character);
            call.Session.AfterResponse(() => _sync.SendCharacter(call.Session, snapshot, fileTime, version, brain));
        }
        return answer;
    }

    private async Task<ShipSnapshot?> ReadSnapshotAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (_snapshotProvider is not null)
            return await _snapshotProvider(session, cancellationToken);
        if (session.CharacterId is not { } character || await ships.LoadAsync(character, cancellationToken) is not { } personal)
            return null;
        if (session.GetInt("structureid") is not { } structureId || structureId <= 0 || session.GetInt("shipid") != structureId)
            return personal;
        if (controlledStructureSnapshot is null
            || await controlledStructureSnapshot(session, personal, cancellationToken) is not { } controlled
            || controlled.Character.Id != character || controlled.Ship.Id != structureId
            || statics.CategoryId("Structure") is not { } category
            || statics.Type(controlled.Ship.TypeId)?.CategoryId != category)
            return null;
        return controlled;
    }

    /// <summary><c>GetRequiredSkillLevels(typeID)</c>: maps each required skill type to the maximum level required by the type.</summary>
    [Method("GetRequiredSkillLevels")]
    public async ValueTask<PyValue> GetRequiredSkillLevels(ServiceCall call)
    {
        var requestedTypeId = IdOf(call.Arg(0)) ?? 0;
        if (requestedTypeId <= 0 || requestedTypeId > int.MaxValue)
        {
            return new PyDict([]);
        }

        var typeId = (int)requestedTypeId;
        await statics.EnsureTypesAsync([typeId], call.Cancellation);
        if (statics.Type(typeId) is not { } type)
        {
            return new PyDict([]);
        }

        return new PyDict(FittingRules.RequiredSkills(type)
            .GroupBy(requirement => requirement.Skill)
            .OrderBy(group => group.Key)
            .Select(group => new KeyValuePair<PyValue, PyValue>(
                new PyInt(group.Key), new PyInt(Math.Max(1, group.Max(requirement => requirement.Level)))))
            .ToArray());
    }

    /// <summary><c>CreateNewbieShip(shipID, locationID)</c>: assembles and boards the session character's rookie ship at its current station.</summary>
    [Method("CreateNewbieShip")]
    public async ValueTask<PyValue> CreateNewbieShip(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Session.CharacterId is not > 0
            || (call.Session.GetInt("stationid") ?? call.Session.GetInt("structureid")) is not > 0)
        {
            throw Eve.Services.MachoErrors.ThrowUserError("MustBeDocked");
        }

        if (createNewbieShip is not null)
        {
            // The reference resolves the character and station from the session; its client IDs are logging data only.
            await createNewbieShip(call.Session, call.Cancellation);
        }
        return None;
    }

    /// <summary>Returns the active ship's remaining turret hardpoints as the integer the fitting UI reads.</summary>
    [Method("GetAvailableTurretSlots")]
    public async ValueTask<PyValue> GetAvailableTurretSlots(ServiceCall call)
    {
        if (BoundContextOf(call) is null
            || await ReadSnapshotAsync(call.Session, call.Cancellation) is not { } snapshot)
        {
            return new PyInt(0);
        }

        var remaining = snapshot.World.Get(snapshot.Ship.Id, BuiltInEffects.TurretSlotsLeft);
        return new PyInt(Math.Max(0L, (long)remaining));
    }

    private Context? BoundContextOf(ServiceCall call) =>
        call.BoundObjectId is { } oid && _bound.TryGetValue(oid, out var context) && context.SessionId == call.Session.SessionId ? context : null;

    /// <summary><c>SetModuleOnline(shipID, moduleID)</c>: switches a fitted module on; the client is told what changed by events.</summary>
    [Method("SetModuleOnline")]
    public ValueTask<PyValue> SetModuleOnline(ServiceCall call) => SwitchAsync(call, online: true);

    /// <summary><c>TakeModuleOffline(shipID, moduleID)</c>: switches a fitted module off.</summary>
    [Method("TakeModuleOffline")]
    public ValueTask<PyValue> TakeModuleOffline(ServiceCall call) => SwitchAsync(call, online: false);

    private async ValueTask<PyValue> SwitchAsync(
        ServiceCall call, bool online, long? shipIdOverride = null, long? moduleIdOverride = null)
    {
        if (BoundContextOf(call) is not { } bound || call.Session.CharacterId is not { } character)
        {
            return None;
        }
        var shipId = shipIdOverride ?? IdOf(call.Arg(0)) ?? 0;
        var moduleId = moduleIdOverride ?? IdOf(call.Arg(1)) ?? 0;
        if (structureServiceModuleToggle is not null
            && await structureServiceModuleToggle(call.Session, bound.LocationId, shipId, moduleId, online, call.Cancellation) is { } structure)
        {
            if (structure.Error is { } error)
            {
                if (error == "CrpAccessDenied")
                    throw MachoErrors.ThrowUserError(error,
                        ("reason", Py.Tuple(new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles"))));
                if (error == "NotEnoughFuel")
                    throw MachoErrors.ThrowUserError("CustomNotify",
                        ("notify", new PyStr("There is not enough fuel in the structure fuel bay to online that service module.")));
                throw MachoErrors.ThrowUserError(error);
            }
            ShipNotifications.SendEvents(call.Session, character, shipId, structure.Events, Py.FileTimeFromUnixMs(nowUnixMs()));
            if (structure.RefreshFitting && modules is not null)
                await modules.RefreshShipAsync(call.Session, call.Cancellation);
            return None;
        }
        // Refuse before changing the durable ship state so the simulation and the client cannot diverge.
        if (!online && modules is not null && await modules.OfflineAsync(call.Session, moduleId, call.Cancellation) is { Ok: false } offlineRefusal)
        {
            throw ModuleRefusals.Of(offlineRefusal, starting: false);
        }
        ShipCondition? inSpaceCondition = null;
        long? inSpaceConditionRevision = null;
        if (online && health is not null && call.Session.DockedLocationId is null
            && call.Session.GetInt("structureid") is null
            && call.Session.GetInt("shipid") == shipId
            && call.Session.GetInt("solarsystemid") == bound.LocationId)
        {
            inSpaceConditionRevision = await ships.ShipConditionRevisionAsync(shipId, call.Cancellation);
            if (await health.ConditionAsync(call.Session, call.Cancellation) is { } liveCondition)
            {
                inSpaceCondition = new ShipCondition(
                    liveCondition.Damage, liveCondition.Charge, liveCondition.ShieldCharge, liveCondition.ArmorDamage, false);
            }
            else
            {
                inSpaceConditionRevision = null;
            }
        }
        switch (await ships.SetOnlineAsync(
            character, shipId, moduleId, online, call.Cancellation, inSpaceCondition, inSpaceConditionRevision))
        {
            case ShipChanged changed:
                if (!online && modules is not null)
                {
                    foreach (var effect in changed.Events.OfType<EffectChanged>())
                        if (effect.ItemId != moduleId && effect.EffectId == BuiltInEffects.Online && !effect.Started)
                            await modules.OfflineAsync(call.Session, effect.ItemId, call.Cancellation);
                }
                ShipNotifications.Send(call.Session, character, changed, item => DogmaInfo.RowOf(item, statics.Type(item.TypeId)), Py.FileTimeFromUnixMs(nowUnixMs()));
                if (modules is not null)
                {
                    var payment = online && inSpaceCondition is not null
                        ? changed.Events.OfType<AttributeChanged>().LastOrDefault(change =>
                            change.ItemId == shipId && change.AttributeId == CharacterShips.CapacitorChargeAttribute)
                        : null;
                    await modules.RefreshShipAsync(call.Session, call.Cancellation, payment?.New);
                }
                return None;
            case ShipRefused refused:
                if ((!online || refused.Reason == ShipRefusal.ConditionChanged) && modules is not null)
                {
                    await modules.RefreshShipAsync(call.Session, call.Cancellation);
                }
                throw ShipErrors.Of(refused, statics);
            default:
                return None;
        }
    }

    private const long DogmaDebugRoles = GameMasterRoles.Gml | GameMasterRoles.WorldMod | GameMasterRoles.Gmh | GameMasterRoles.Programmer;
    private const long DogmaDescriptionRoles = DogmaDebugRoles | GameMasterRoles.Content | GameMasterRoles.Qa;

    [Method("ShipOnlineModules")]
    public async ValueTask<PyValue> ShipOnlineModules(ServiceCall call)
    {
        if (BoundContextOf(call) is null || await ReadSnapshotAsync(call.Session, call.Cancellation) is not { } snapshot)
            return new PyList([]);
        return new PyList([.. snapshot.Fitted.Where(module => snapshot.World.Item(module.Id) is { State: >= ItemState.Online })
            .Select(module => InventoryWire.Id(module.Id))]);
    }

    [Method("QueryAllAttributesForItem")]
    public async ValueTask<PyValue> QueryAllAttributesForItem(ServiceCall call) =>
        GameMasterRoles.Has(call.Session, DogmaDebugRoles) &&
        await ReadInspectionItemAsync(call) is { } item
            ? DogmaWire.Attributes(item.Attributes)
            : new PyDict([]);

    [Method("QueryAttributeValue")]
    public async ValueTask<PyValue> QueryAttributeValue(ServiceCall call) =>
        GameMasterRoles.Has(call.Session, DogmaDebugRoles) && IdOf(call.Arg(1)) is > 0 and <= int.MaxValue and var attribute &&
        await ReadInspectionItemAsync(call) is { } item &&
        item.Attributes.TryGetValue((int)attribute, out var value)
            ? DogmaWire.AttributeValue((int)attribute, value)
            : None;

    [Method("FullyDescribeAttribute")]
    public async ValueTask<PyValue> FullyDescribeAttribute(ServiceCall call)
    {
        if (!GameMasterRoles.Has(call.Session, DogmaDescriptionRoles) || BoundContextOf(call) is null)
            return None;

        var server = "[n/a]";
        var basis = "[n/a]";
        IReadOnlyList<string> modifiers = [];
        var key = call.Arg(0);
        var identifier = key is PyTuple tuple
            ? $"({string.Join(", ", tuple.Items.Select(FormatDiagnosticNumber))})"
            : FormatDiagnosticNumber(key);
        if (IdOf(call.Arg(1)) is > 0 and <= int.MaxValue and var attribute &&
            await ReadInspectionItemAsync(call) is { } item &&
            item.Attributes.TryGetValue((int)attribute, out var value))
        {
            if (key is PyNone)
                identifier = FormattableString.Invariant($"{item.Id}");
            server = FormatDiagnosticNumber(DogmaWire.AttributeValue((int)attribute, value));
            var (baseValue, trace) = item.World.DescribeAttribute(item.Id, (int)attribute);
            basis = FormattableString.Invariant($"{baseValue:G}");
            modifiers = trace;
        }

        return new PyList([
            new PyStr($"Item ID:{identifier}"),
            new PyStr($"Reason:{JsSemantics.StringValue(call.Arg(2)) ?? ""}"),
            new PyStr($"Server value:{server}"),
            new PyStr($"Base value:{basis}"),
            new PyStr("Attribute modification graph:"),
            .. modifiers.Select(line => new PyStr(line)),
        ]);
    }

    private static string FormatDiagnosticNumber(PyValue value) => value switch
    {
        PyReal number => FormatPythonReal(number.Value),
        PyInt number => FormattableString.Invariant($"{number.Value}"),
        PyLong number => FormattableString.Invariant($"{number.Value}"),
        _ => "[n/a]",
    };

    // The inspector compares this text with Python 2's str() of the numeric RPC reply.
    private static string FormatPythonReal(double value)
    {
        var text = FormattableString.Invariant($"{value:g12}");
        return double.IsFinite(value) && !text.Contains('.') && !text.Contains('e') ? text + ".0" : text;
    }

    private async ValueTask<(DogmaWorld World, long Id, IReadOnlyDictionary<int, double> Attributes)?> ReadInspectionItemAsync(ServiceCall call)
    {
        if (await ReadBoundSnapshotAsync(call) is not { } snapshot)
            return null;

        var key = call.Arg(0);
        if (key is PyTuple { Items.Count: 3 } charge)
        {
            if (IdOf(charge.Items[0]) is not { } shipId || shipId <= 0)
                return null;
            var fitted = shipId == snapshot.Ship.Id
                ? snapshot
                : await ships.LoadShipAsync(snapshot.Character.Id, shipId, call.Cancellation);
            var loaded = fitted?.Charges.FirstOrDefault(item =>
                item.Flag == IdOf(charge.Items[1]) && item.TypeId == IdOf(charge.Items[2]));
            return fitted is not null && loaded is not null
                ? (fitted.World, loaded.Id, _info.InspectionAttributes(fitted, loaded.Id))
                : null;
        }

        var id = key is PyNone ? snapshot.Ship.Id : IdOf(key);
        if (id is not > 0)
            return null;
        var itemId = id.Value;
        if (snapshot.World.Item(itemId) is not null)
            return (snapshot.World, itemId, _info.InspectionAttributes(snapshot, itemId));

        if (await ships.ItemAsync(itemId, call.Cancellation) is not { } owned || owned.OwnerId != snapshot.Character.Id)
            return null;
        await statics.EnsureTypesAsync([owned.TypeId], call.Cancellation);
        if (statics.Type(owned.TypeId) is not { } type)
            return null;

        var fittingShipId = type.CategoryId == 6 ? owned.Id : Slots.IsSlotFlag(owned.Flag) ? owned.LocationId : (long?)null;
        if (fittingShipId is { } idOfShip)
        {
            var fitting = await ships.LoadShipAsync(owned.OwnerId, idOfShip, call.Cancellation);
            return fitting?.World.Item(itemId) is not null
                ? (fitting.World, itemId, _info.InspectionAttributes(fitting, itemId))
                : null;
        }

        var world = await ships.LoadInventoryDogmaAsync(owned, call.Cancellation);
        return (world, itemId, world.Attributes(itemId));
    }

    /// <summary>Returns one item's authoritative dogma data for the client's inventory refresh.</summary>
    [Method("ItemGetInfo")]
    public async ValueTask<PyValue> ItemGetInfo(ServiceCall call)
    {
        if (await ReadBoundSnapshotAsync(call) is not { } snapshot)
            return None;
        var itemKey = call.Arg(0) is PyNone ? InventoryWire.Id(snapshot.Ship.Id) : call.Arg(0);
        var docked = call.Session.DockedLocationId is not null;
        return _info.ItemInfo(snapshot, itemKey, Py.FileTimeFromUnixMs(nowUnixMs()), docked,
            docked ? null : modules?.ActiveEffects(call.Session, snapshot.Ship.Id));
    }

    private async ValueTask<ShipSnapshot?> ReadBoundSnapshotAsync(ServiceCall call)
    {
        if (BoundContextOf(call) is null || call.Session.CharacterId is null ||
            await ReadSnapshotAsync(call.Session, call.Cancellation) is not { } snapshot)
            return null;
        if (prepareSpaceDogma is not null && await prepareSpaceDogma(call.Session, snapshot, call.Cancellation) is { } prepared)
            snapshot = prepared;
        if (health is not null && await health.ConditionAsync(call.Session, call.Cancellation) is { } live)
            snapshot = snapshot.WithCondition(new ShipCondition(live.Damage, live.Charge, live.ShieldCharge, live.ArmorDamage, snapshot.Condition.Incapacitated));
        return snapshot;
    }
}
