using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Space;

public sealed record ShipFittingInfo(string Name, string Icon, long ShipTypeId, PyValue? Insurance);

/// <summary>
/// The <c>ship</c> service the client binds to for the station it is docked at, and its <c>Undock</c>: the ship leaves the hangar, the
/// character is in space, and the simulation takes over (<see cref="SpaceSessions"/>).
/// </summary>
[Service("ship")]
public sealed partial class ShipService(
    SpaceSessions space,
    Func<long> nowUnixMs,
    ISpaceContainers? containers = null,
    ISpaceDrones? drones = null,
    Func<long, CancellationToken, ValueTask<ShipFittingInfo?>>? getShipFittingInfo = null,
    CharacterShips? ships = null,
    Func<Eve.Inventory.Item, ItemRow>? rowOf = null,
    PgShipConfigurationStore? shipConfigurations = null,
    PgShipDirtStore? shipDirts = null,
    Func<ServiceCall, ValueTask<PyValue>>? fitShips = null) : IBoundObjectReleaseHandler
{
    private readonly Binding _binding = new(nowUnixMs);

    private static PyValue None => PyNone.Instance;

    public void OnBoundObjectReleased(string oid, ClientSession? session) => _binding.Release(oid);

    /// <summary>
    /// <c>GetDirtTimestamp(itemID)</c> (the hangar's dirt level): the ship's stored dirt timestamp, or the current EVE FILETIME when the ship has no
    /// stored record yet.
    /// </summary>
    [Method("GetDirtTimestamp")]
    public async ValueTask<PyValue> GetDirtTimestamp(ServiceCall call)
    {
        if (shipDirts is not null && WireRead.Integer(call.Arg(0)) is { } shipId && shipId > 0
            && await shipDirts.GetAsync(shipId, call.Cancellation) is { } stored)
            return new PyLong(stored);
        return new PyLong(CurrentFileTime());
    }

    /// <summary>
    /// <c>ResetDirtTimestamp(shipID)</c> cleans the caller's ship selected in the fitting window (<c>cleanShipButton.py:29</c>).
    /// </summary>
    [Method("ResetDirtTimestamp")]
    public async ValueTask<PyValue> ResetDirtTimestamp(ServiceCall call)
    {
        if (shipDirts is null)
            throw new InvalidOperationException("The ship dirt provider is missing.");
        if (!_binding.Owns(call) || WireRead.Integer(call.Arg(0)) is not { } shipId || shipId <= 0
            || call.Session.CharacterId is not { } characterId || characterId <= 0 || ships is null
            || await ships.ShipTypeOfAsync(characterId, shipId, call.Cancellation) is null)
            return new PyLong(0);
        var now = CurrentFileTime();
        await shipDirts.SetAsync(shipId, now, call.Cancellation);
        return new PyLong(now);
    }

    private long CurrentFileTime() => checked(116444736000000000L + nowUnixMs() * 10_000L);

    [Method("GetShipConfiguration")]
    public async ValueTask<PyValue> GetShipConfiguration(ServiceCall call)
    {
        if (shipConfigurations is null)
            throw ConfigurationUnavailable();
        var shipId = WireRead.Integer(call.Arg(0)) ?? call.Session.GetInt("shipid");
        if (shipId is not > 0)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("No active ship is available.")));

        var configuration = await shipConfigurations.GetAsync(shipId.Value, call.Cancellation);
        return new PyDict(
        [
            new(new PyStr("allowFleetSMBUsage"), configuration.SmbFleetAccess ? PyBool.True : PyBool.False),
            new(new PyStr("SMB_AllowFleetAccess"), configuration.SmbFleetAccess ? PyBool.True : PyBool.False),
            new(new PyStr("allowCorpSMBUsage"), configuration.SmbCorpAccess ? PyBool.True : PyBool.False),
            new(new PyStr("SMB_AllowCorpAccess"), configuration.SmbCorpAccess ? PyBool.True : PyBool.False),
            new(new PyStr("FleetHangar_AllowFleetAccess"), configuration.FleetHangarFleetAccess ? PyBool.True : PyBool.False),
            new(new PyStr("FleetHangar_AllowCorpAccess"), configuration.FleetHangarCorpAccess ? PyBool.True : PyBool.False),
        ]);
    }

    [Method("ConfigureShip")]
    public async ValueTask<PyValue> ConfigureShip(ServiceCall call)
    {
        if (shipConfigurations is null)
            throw ConfigurationUnavailable();
        if (!_binding.Owns(call) || call.Session.GetInt("shipid") is not { } shipId || shipId <= 0 || call.Arg(0) is not PyDict input)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Ship configuration cannot be changed in this session.")));

        bool? smbFleet = null, smbCorp = null, hangarFleet = null, hangarCorp = null;
        foreach (var (rawKey, value) in input.Entries)
        {
            var key = Eve.Macho.JsSemantics.StringValue(rawKey);
            if (key is null)
                continue;
            var enabled = BooleanValue(value);
            switch (key)
            {
                case "allowFleetSMBUsage":
                case "SMB_AllowFleetAccess":
                    smbFleet = enabled;
                    break;
                case "allowCorpSMBUsage":
                case "SMB_AllowCorpAccess":
                    smbCorp = enabled;
                    break;
                case "FleetHangar_AllowFleetAccess":
                    hangarFleet = enabled;
                    break;
                case "FleetHangar_AllowCorpAccess":
                    hangarCorp = enabled;
                    break;
            }
        }

        await shipConfigurations.PatchAsync(shipId, smbFleet, smbCorp, hangarFleet, hangarCorp, call.Cancellation);
        return None;
    }

    private static bool BooleanValue(PyValue value) => value switch
    {
        PyNone => false,
        PyBool boolean => boolean.Value,
        PyInt integer => integer.Value != 0,
        PyLong integer => integer.Value != 0,
        PyReal real => real.Value != 0,
        PyStr text => text.Value.Length != 0,
        PyBytes bytes => !bytes.Value.IsEmpty,
        PyBuffer buffer => !buffer.Value.IsEmpty,
        _ => true,
    };

    private static InvalidOperationException ConfigurationUnavailable() => new("The ship configuration provider is missing.");

    /// <summary>The proxy node serves every ship object.</summary>
    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    /// <summary>
    /// <c>MachoBindObject((stationID, groupID), (method, args, kwargs))</c>: binds to the place the character is at (its station, or the
    /// solar system it is in space), then makes the nested call.
    /// </summary>
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var place = Binding.PlaceOf(call.Arg(0));
        var atRequestedPlace = place is > 0 && (call.Session.GetInt("stationid") == place
            || call.Session.GetInt("solarsystemid") == place
            || call.Session.GetInt("structureid") == place && !space.IsInSpace(call.Session));
        var nested = call.Arg(1) as PyTuple;
        var method = nested is { Items.Count: > 0 } ? JsSemantics.StringValue(nested.Items[0]) : null;
        // The old hangar can finish loading after a move has changed the session location.
        var readsActiveShipDirt = place is > 0 && method == "GetDirtTimestamp"
            && nested is { Items: [_, PyTuple { Items: [var ship] }, ..] }
            && WireRead.Integer(ship) is > 0 && WireRead.Integer(ship) == call.Session.GetInt("shipid");
        if (!atRequestedPlace && !readsActiveShipDirt)
        {
            if (method is "Board" or "ActivateShip" or "BoardStoredShip" or "LeaveShip" or "Eject")
                throw MachoErrors.ThrowUserError("DeniedShipChanged");
            return None;
        }
        var (bound, oid) = _binding.Bind(call.Session);
        try
        {
            if (atRequestedPlace && call.Session.GetInt("stationid") is null)
                await space.RefreshSelfDestructCountdownAsync(call.Session, call.Cancellation);
            return Py.Tuple(bound, await Binding.NestedAsync(this, call, oid));
        }
        catch
        {
            _binding.Release(oid);
            throw;
        }
    }

    /// <summary>
    /// <c>AssembleShip(itemIDs, name=, subSystems=)</c>: packaged ships in the hangar or the active ship's cargo become
    /// assembled. Strategic Cruisers require a hangar and a valid subsystem selection. Returns the assembled id or list of ids.
    /// If nothing could be assembled, a station call returns None and a cargo call reports the refusal.
    /// </summary>
    [Method("AssembleShip")]
    public async ValueTask<PyValue> AssembleShip(ServiceCall call)
    {
        if (ships is null || rowOf is null || !_binding.Owns(call) || call.Session.CharacterId is not { } character)
        {
            return None;
        }
        var dockedLocation = call.Session.DockedLocationId;
        if ((dockedLocation ?? space.ShipIdOf(call.Session)) is not { } location)
            return None;
        var shipIds = SpaceDrones.IdsOf(call.Arg(0));
        var subsystemIds = SpaceDrones.IdsOf(call.Kwarg("subSystems") ?? call.Arg(2));
        var name = (call.Kwarg("name") ?? call.Arg(1)) switch
        {
            var text when Eve.Macho.JsSemantics.StringValue(text) is not null => Eve.Macho.JsSemantics.StringValue(text)!,
            _ => null,
        };
        var changes = await ships.AssembleAsync(character, location, shipIds, subsystemIds, shipIds.Count == 1 ? name : null, call.Cancellation, inShipCargo: dockedLocation is null);
        if (dockedLocation is null && changes.Count == 0)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("No selected ship can be assembled in your cargo hold. Check the hull and available space.")));
        var fileTime = Py.FileTimeFromUnixMs(nowUnixMs());
        foreach (var changed in changes)
        {
            ShipNotifications.Send(call.Session, character, changed, rowOf, fileTime);
            foreach (var stack in changed.Stacks ?? [])
            {
                ShipNotifications.SendItemChange(call.Session, stack, rowOf);
            }
        }
        return changes.Count switch
        {
            0 => None,
            1 => InventoryWire.Id(changes[0].ItemId),
            _ => new PyList([.. changes.Select(change => InventoryWire.Id(change.ItemId))]),
        };
    }

    /// <summary><c>GetShipFittingInfo(fittingID)</c> returns name, icon, hull type and insurance in the fitting UI's tuple shape.</summary>
    [Method("GetShipFittingInfo")]
    public async ValueTask<PyValue> GetShipFittingInfo(ServiceCall call)
    {
        var fittingId = Math.Max(0, WireRead.Integer(call.Arg(0)) ?? 0);
        var fitting = fittingId > 0 && getShipFittingInfo is not null
            ? await getShipFittingInfo(fittingId, call.Cancellation)
            : null;
        fitting ??= new ShipFittingInfo(
            $"Fitting {fittingId}",
            "res:/UI/Texture/classes/Fitting/tabFittings.png",
            0,
            PyNone.Instance);
        return Py.Tuple(
            new PyStr(fitting.Name),
            new PyStr(fitting.Icon),
            new PyInt(fitting.ShipTypeId),
            fitting.Insurance ?? PyNone.Instance);
    }

    /// <summary>
    /// <c>Jettison(itemIDs)</c>: the stacks of the hold go into a can ahead of the ship. Answers <c>(the ids that went into a can, the ids launched as cans of their own)</c>; the client
    /// counts what is in neither as not jettisoned.
    /// </summary>
    [Method("Jettison")]
    public async ValueTask<PyValue> Jettison(ServiceCall call)
    {
        if (containers is null || !_binding.Owns(call))
        {
            return None;
        }
        var asked = (call.Arg(0) switch { PyTuple t => t.Items, PyList l => l.Items, _ => [] }).Select(WireRead.Integer).OfType<long>().ToList();
        var (toCan, launched) = await containers.JettisonItemsAsync(call.Session, asked, call.Cancellation);
        return Py.Tuple(new PyTuple([.. toCan.Select(InventoryWire.Id)]), new PyTuple([.. launched.Select(InventoryWire.Id)]));
    }

    /// <summary>
    /// <c>LaunchDrones([(itemID, quantity)], ...)</c>: drones go out of the drone bay. Answers a dictionary of item to the ids of the drones that went out and the refusals of the rest
    /// (<c>("CustomNotify", {notify})</c>); an empty one when the ship is not in space.
    /// </summary>
    [Method("LaunchDrones")]
    public async ValueTask<PyValue> LaunchDrones(ServiceCall call)
    {
        if (drones is null || !_binding.Owns(call))
        {
            return None;
        }
        var asked = (call.Arg(0) switch { PyTuple t => t.Items, PyList l => l.Items, _ => [] })
            .Select(entry => entry switch { PyTuple t => t.Items, PyList l => l.Items, var other => [other] })
            .Where(parts => parts.Count > 0 && WireRead.Integer(parts[0]) is > 0)
            .Select(parts => new DroneRequest(WireRead.Integer(parts[0])!.Value, parts.Count > 1 && WireRead.Integer(parts[1]) is { } quantity ? (int)Math.Clamp(quantity, 1, int.MaxValue) : 1))
            .ToList();
        return await drones.LaunchAsync(call.Session, asked, call.Cancellation);
    }

    /// <summary><c>LaunchFromShip(itemIDs)</c>: the mobile warp disruptors of the hold go out into space. Answers a tuple of the ids that went out and an empty list of refusals
    /// (a refusal is the client's notice).</summary>
    [Method("LaunchFromShip")]
    public async ValueTask<PyValue> LaunchFromShip(ServiceCall call)
    {
        if (containers is null || !_binding.Owns(call))
        {
            return None;
        }
        var launched = new List<PyValue>();
        foreach (var id in SpaceDrones.IdsOf(call.Arg(0)))
        {
            if (await containers.LaunchFromShipAsync(call.Session, id, call.Cancellation) is { } disruptor)
            {
                launched.Add(new PyLong(disruptor));
            }
        }
        return Py.Tuple(new PyList(launched), new PyList(new List<PyValue>()));
    }

    /// <summary><c>LaunchFromContainer(sourceID, itemID)</c>: launches an assembled ship from a visible, accessible maintenance bay or POS array.</summary>
    [Method("LaunchFromContainer")]
    public async ValueTask<PyValue> LaunchFromContainer(ServiceCall call)
    {
        if (containers is null || !_binding.Owns(call) || WireRead.Integer(call.Arg(0)) is not { } sourceId ||
            WireRead.Integer(call.Arg(1)) is not { } itemId || sourceId <= 0 || itemId <= 0)
            return None;
        await containers.LaunchFromContainerAsync(call.Session, sourceId, itemId, call.Cancellation);
        return None;
    }

    /// <summary><c>ScoopDrone(droneIDs)</c>: drones that nobody commands are taken into the drone bay. Answers a dictionary of the drones that could not be.</summary>
    [Method("ScoopDrone")]
    public async ValueTask<PyValue> ScoopDrone(ServiceCall call) =>
        drones is null || !_binding.Owns(call) ? None : await drones.ScoopAsync(call.Session, SpaceDrones.IdsOf(call.Arg(0)), call.Cancellation);

    /// <summary><c>Scoop(itemID, password=)</c>: takes an eligible space artifact into the active ship cargo hold.</summary>
    [Method("Scoop")]
    public async ValueTask<PyValue> Scoop(ServiceCall call)
    {
        if (containers is null || !_binding.Owns(call) || WireRead.Integer(call.Arg(0)) is not { } itemId || itemId <= 0)
        {
            return None;
        }
        var password = call.Arg(1) is PyStr text ? text.Value : null;
        await containers.ScoopAsync(call.Session, itemId, password, call.Cancellation);
        return None;
    }

    /// <summary><c>ScoopToFleetHangar(itemID)</c>: recovers a scoopable space item into the active ship's fleet hangar.</summary>
    [Method("ScoopToFleetHangar")]
    public async ValueTask<PyValue> ScoopToFleetHangar(ServiceCall call) =>
        await ScoopToHoldAsync(call, CharacterShips.FleetHangarFlag, call.Arg(1) is PyStr password ? password.Value : null);

    /// <summary><c>ScoopToInfrastructureHold(itemID)</c>: recovers a scoopable item accepted by the infrastructure hold.</summary>
    [Method("ScoopToInfrastructureHold")]
    public async ValueTask<PyValue> ScoopToInfrastructureHold(ServiceCall call) =>
        await ScoopToHoldAsync(call, 185);

    /// <summary><c>ScoopToMobileDepotHold(itemID)</c>: recovers an owned, active Mobile Depot into the Mobile Depot hold.</summary>
    [Method("ScoopToMobileDepotHold")]
    public async ValueTask<PyValue> ScoopToMobileDepotHold(ServiceCall call) =>
        await ScoopToHoldAsync(call, SpaceContainers.MobileDepotHoldFlag);

    private async ValueTask<PyValue> ScoopToHoldAsync(ServiceCall call, int destinationFlag, string? password = null)
    {
        if (containers is null || !_binding.Owns(call) || rowOf is null)
            return None;
        // An item id that is not a positive number is refused with the scoop notice, not answered with a silent success.
        if (WireRead.Integer(call.Arg(0)) is not { } itemId || itemId <= 0)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Unable to scoop this item.")));
        await containers.ScoopToHoldAsync(call.Session, itemId, destinationFlag, password, call.Cancellation);
        return None;
    }

    /// <summary><c>FitShips(...)</c> assembles and fits the requested packaged hulls. The host provider owns service authorization and the transactional fitting flow.</summary>
    [Method("FitShips")]
    public async ValueTask<PyValue> FitShips(ServiceCall call)
    {
        if (!_binding.Owns(call) || call.Session.CharacterId is null)
            return None;
        if (fitShips is null)
            throw MachoErrors.ThrowUserError("CannotLoadFittingInSpace");
        return await fitShips(call);
    }

    /// <summary><c>SetShipPassword(password)</c> caches the piloted ship's force-field credential for this session.</summary>
    [Method("SetShipPassword")]
    public async ValueTask<PyValue> SetShipPassword(ServiceCall call) =>
        _binding.Owns(call) ? await space.SetShipPasswordAsync(call.Session, call.Arg(0), call.Cancellation) : None;

    /// <summary><c>ScoopToSMA(shipID)</c>: takes an abandoned ship into the active ship's maintenance bay.</summary>
    [Method("ScoopToSMA")]
    public async ValueTask<PyValue> ScoopToSMA(ServiceCall call)
    {
        if (!_binding.Owns(call) || WireRead.Integer(call.Arg(0)) is not { } shipId || shipId <= 0 || rowOf is null || call.Session.CharacterId is null)
            return None;
        var changed = containers is SpaceContainers spaceContainers
            ? await spaceContainers.ScoopToMaintenanceBayAsync(call.Session, shipId, call.Cancellation)
            : await space.ScoopToSMAAsync(call.Session, shipId, call.Cancellation);
        ShipNotifications.SendItemChange(call.Session, changed, rowOf);
        return None;
    }

    /// <summary><c>Undock(shipID, ignoreContraband, onlineModules=)</c>: answers the bound object and the time it can be used from again.</summary>
    /// <summary>The client call <c>Board(shipID, oldShipID)</c> used by its active-ship switch.</summary>
    /// <summary>The client call <c>LeaveShip(shipID)</c> returns the capsule made active by the session.</summary>
    [Method("Undock")]
    public async ValueTask<PyValue> Undock(ServiceCall call)
    {
        if (!_binding.Owns(call))
            return None;
        if (WireRead.Integer(call.Arg(0)) is not { } shipId || shipId <= 0)
            throw MachoErrors.ThrowUserError("ShipNotInHangar");
        return await space.UndockAsync(call.Session, call.BoundObjectId, call.Cancellation, call.Arg(1).Equals(PyBool.True), shipId);
    }

    /// <summary><c>Board(shipID, currentShipID)</c>: boards from the ship the session currently controls.</summary>
    [Method("Board")]
    public async ValueTask<PyValue> Board(ServiceCall call)
    {
        if (!_binding.Owns(call) || WireRead.Integer(call.Arg(0)) is not { } shipId || shipId <= 0)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        var currentShipId = call.Session.GetInt("shipid");
        if (currentShipId is not > 0)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        return await space.BoardAsync(call.Session, shipId, currentShipId.Value, call.Cancellation);
    }

    /// <summary>Activates a ship in the current dock, using the same state response as <c>Board</c>.</summary>
    [Method("ActivateShip")]
    public ValueTask<PyValue> ActivateShip(ServiceCall call)
    {
        if (!_binding.Owns(call) || WireRead.Integer(call.Arg(0)) is not { } shipId || shipId <= 0)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (space.IsInSpace(call.Session) || (call.Session.GetInt("stationid") ?? call.Session.GetInt("structureid")) is not > 0)
            throw MachoErrors.ThrowUserError("ShipNotInHangar");
        var currentShipId = call.Session.GetInt("shipid");
        if (currentShipId is not > 0)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        return space.BoardAsync(call.Session, shipId, currentShipId.Value, call.Cancellation);
    }

    [Method("StoreVessel")]
    public ValueTask<PyValue> StoreVessel(ServiceCall call) =>
        _binding.Owns(call) && WireRead.Integer(call.Arg(0)) is { } destination && destination > 0 && containers is SpaceContainers spaceContainers
            ? spaceContainers.StoreVesselAsync(call.Session, destination, call.Cancellation)
            : ValueTask.FromResult(None);

    /// <summary><c>BoardStoredShip(sourceID, shipID)</c> swaps the active ship with a ship stored in an accessible maintenance bay.</summary>
    [Method("BoardStoredShip")]
    public async ValueTask<PyValue> BoardStoredShip(ServiceCall call)
    {
        if (!_binding.Owns(call) || WireRead.Integer(call.Arg(0)) is not { } sourceId || sourceId <= 0
            || WireRead.Integer(call.Arg(1)) is not { } shipId || shipId <= 0)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (!space.IsInSpace(call.Session))
            return call.Session.GetInt("shipid") is { } currentShipId
                ? await space.BoardAsync(call.Session, shipId, currentShipId, call.Cancellation)
                : throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (containers is null)
            throw new InvalidOperationException("The ship maintenance bay provider is missing.");
        return await containers.BoardStoredShipAsync(call.Session, sourceId, shipId, call.Cancellation);
    }

    /// <summary><c>LeaveShip(shipID)</c>: selects the docked capsule and returns its ID.</summary>
    [Method("LeaveShip")]
    public async ValueTask<PyValue> LeaveShip(ServiceCall call)
    {
        if (!_binding.Owns(call) || WireRead.Integer(call.Arg(0)) is not { } shipId || shipId <= 0)
            return None;
        return await space.LeaveShipAsync(call.Session, shipId, call.Cancellation);
    }

    /// <summary><c>SelfDestruct(shipID)</c> starts the ship's durable two-minute self-destruct countdown.</summary>
    [Method("SelfDestruct")]
    public ValueTask<PyValue> SelfDestruct(ServiceCall call) =>
        _binding.Owns(call)
            ? space.StartSelfDestructAsync(call.Session, WireRead.Integer(call.Arg(0)), call.Cancellation)
            : ValueTask.FromResult<PyValue>(None);

    /// <summary><c>AbortSelfDestruct(shipID)</c> cancels a pending ship self-destruct countdown.</summary>
    [Method("AbortSelfDestruct")]
    public ValueTask<PyValue> AbortSelfDestruct(ServiceCall call) =>
        _binding.Owns(call)
            ? space.AbortSelfDestructAsync(call.Session, WireRead.Integer(call.Arg(0)), call.Cancellation)
            : ValueTask.FromResult<PyValue>(None);

    /// <summary><c>SafeLogoff()</c> starts the space logoff countdown when all server-side conditions allow it.</summary>
    [Method("SafeLogoff")]
    public ValueTask<PyValue> SafeLogoff(ServiceCall call) =>
        _binding.Owns(call) ? space.SafeLogoffAsync(call.Session, call.Cancellation) : ValueTask.FromResult<PyValue>(None);

    /// <summary><c>AbortSafeLogoff()</c> cancels a pending safe logoff countdown.</summary>
    [Method("AbortSafeLogoff")]
    public PyValue AbortSafeLogoff(ServiceCall call) =>
        _binding.Owns(call) ? space.AbortSafeLogoff(call.Session) : None;

    /// <summary><c>Eject()</c> leaves the piloted hull in space and continues in a capsule.</summary>
    [Method("Eject")]
    public async ValueTask<PyValue> Eject(ServiceCall call)
    {
        if (!_binding.Owns(call))
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        await space.EjectAsync(call.Session, call.Cancellation);
        return None;
    }
}
