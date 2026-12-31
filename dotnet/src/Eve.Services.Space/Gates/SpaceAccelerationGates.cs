using Eve.Dungeons;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services.Space.Waves;
using Eve.Space;

namespace Eve.Services.Space.Gates;

/// <summary>The group and the race of a ship's type (the static data the gate's rules read).</summary>
public sealed record ShipClass(int GroupId, int RaceId)
{
    public int TypeId { get; init; }

    public bool BattlefieldAllowed { get; init; }
}

/// <summary>
/// pilot in a dungeon site walks the acceleration gate of one of its rooms and comes out in the room the gate leads to. The checks are the reference's, in its
/// order: the gate is one of the pilot's running dungeon, the ship may use it (the ships and races the client's data names for the gate, else every ship
/// but the blacklisted groups), it has nothing fitted that the gate bars, and the simulation checks the reach and the warp.
/// </summary>
public sealed class SpaceAccelerationGates(
    Func<CancellationToken, Task<IReadOnlyList<DungeonPocket>>> activePockets,
    Func<ClientSession, int?> solarSystemOf,
    Func<long, CancellationToken, Task<IReadOnlySet<string>>> clearedRooms,
    Func<ClientSession, CancellationToken, Task<ShipClass?>> shipClassOf,
    Func<ClientSession, long, double[], CancellationToken, Task<CommandReply>> transit,
    Func<long, string, long, CancellationToken, Task> recordRoom,
    Func<CancellationToken, Task<IReadOnlyList<(string Name, ShipClass Ship)>>>? publishedHulls = null,
    Func<int, CancellationToken, Task<SdeTypeList?>>? typeListOf = null,
    Func<ClientSession, CancellationToken, Task<IReadOnlyList<(int TypeId, int GroupId, int CategoryId)>>>? fittedTypesOf = null)
{
    private const int ShipCategory = 6;

    /// <summary>Why a pilot may not go into an instance that is another pilot's (the text the client shows), or null.</summary>
    public Func<long, long, CancellationToken, Task<string?>>? RefusalAsync { get; init; }

    public Func<ClientSession, DungeonPocket, RoomPlacement, CancellationToken, ValueTask>? TellRestrictionRoom { get; init; }

    /// <summary>Prepares a room notification to accompany the simulation's arrival.</summary>
    public Action<ClientSession, DungeonPocket, RoomPlacement, RoomPlacement>? PrepareHomefrontArrival { get; init; }

    /// <summary>A pilot went through a gate of an instance.</summary>
    public Func<long, long, CancellationToken, RoomPlacement?, Task>? EnteredAsync { get; init; }

    /// <summary>The ship groups no gate without a list of its own takes, with their names (the client's <c>ACCELERATION_GATE_BLACKLISTED_GROUPS</c>).</summary>
    public static readonly IReadOnlyDictionary<int, string> BlacklistedGroups = new Dictionary<int, string>
    {
        [29] = "Capsule", [30] = "Titan", [485] = "Dreadnought", [513] = "Freighter", [547] = "Carrier", [659] = "Supercarrier", [883] = "Capital Industrial Ship",
        [902] = "Jump Freighter", [1538] = "Force Auxiliary", [4594] = "Lancer Dreadnought", [5120] = "Command Carrier",
    };

    /// <summary>Whether an SDE ship type is allowed by a battlefield gate (T1 or empire faction hull only).</summary>
    public static bool IsBattlefieldAllowed(int categoryId, int? metaGroupId, long? factionId) =>
        categoryId == ShipCategory && (metaGroupId is null or 1 ||
            (metaGroupId == 4 && factionId is { } faction && Eve.FactionWarfare.FwFactions.IsOccupier(faction)));

    /// <summary>The instance and the gate's place in its dungeon's list, for a gate id of the host (null when the id is not one of a gate).</summary>
    public static (long InstanceId, int GateIndex)? GateOf(long gateId)
    {
        var slot = gateId - SpaceContainers.AccelerationGateDeployableId(0, 0);
        return slot >= 0 ? (slot / SpaceContainers.IdSlotsPerInstance, (int)(slot % SpaceContainers.IdSlotsPerInstance)) : null;
    }

    /// <summary>Walks the pilot through the gate; the answer is the client's <c>None</c> (the pilot is warping to the other room).</summary>
    public async Task<PyValue> ActivateAsync(ClientSession session, long gateId, CancellationToken cancellationToken)
    {
        if (GateOf(gateId) is not { } where)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("This gate cannot be activated.")));
        if (solarSystemOf(session) is not { } solarSystemId)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("This gate cannot be activated.")));
        var shipId = session.GetInt("shipid");
        var pocket = (await activePockets(cancellationToken)).FirstOrDefault(p =>
            p.InstanceId == where.InstanceId && p.SolarSystemId == solarSystemId);
        if (pocket?.Layout is not { } layout || layout.Gates.FirstOrDefault(g => g.GateIndex == where.GateIndex) is not { } gate)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("This gate cannot be activated.")));
        var clearanceRoomKey = gate.ClearanceRoomKey ?? gate.SourceRoomKey;
        if (layout.Room(gate.DestinationRoomKey)?.Index != 0 && !(await clearedRooms(where.InstanceId, cancellationToken)).Contains(clearanceRoomKey))
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("The acceleration gate is locked.")));
        if (await shipClassOf(session, cancellationToken) is not { } ship)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (pocket.ArchetypeId == 68 && !MayEnterBattlefield(ship))
        {
            await TellRestrictionRoomAsync(session, pocket, gate, cancellationToken);
            throw await ShipCannotWarpAsync(ship, MayEnterBattlefield, cancellationToken);
        }
        var ships = await TypeListAsync(gate.TypeLists.Ships, cancellationToken);
        if (ships is not null || gate.AllowedRaces.Count > 0)
        {
            // as the client reads the two fields: a ship without a race is of every race
            bool Takes(ShipClass hull) => ships?.Names(hull.TypeId, hull.GroupId, ShipCategory) != false
                && (gate.AllowedRaces.Count == 0 || hull.RaceId == 0 || gate.AllowedRaces.Contains(hull.RaceId));
            if (!Takes(ship))
            {
                await TellRestrictionRoomAsync(session, pocket, gate, cancellationToken);
                throw await ShipCannotWarpAsync(ship, Takes, cancellationToken);
            }
        }
        else if (BlacklistedGroups.ContainsKey(ship.GroupId))
        {
            await TellRestrictionRoomAsync(session, pocket, gate, cancellationToken);
            throw MachoErrors.ThrowUserError("DunBlacklistCannotWarp", ("ship", new PyInt(ship.TypeId)), ("list", new PyWString(string.Join(", ", BlacklistedGroups.Values))));
        }
        if (fittedTypesOf is not null && await TypeListAsync(gate.TypeLists.Fitted, cancellationToken) is { } barred
            && (await fittedTypesOf(session, cancellationToken)).Any(type => barred.Names(type.TypeId, type.GroupId, type.CategoryId)))
        {
            // the client has no message of its own for this; the list has a text that says it
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyWString(barred.Description ?? "This site blocks certain types from being fitted to your ship.")));
        }
        if (layout.Room(gate.DestinationRoomKey) is not { } room)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("This gate cannot be activated.")));
        if (session.CharacterId is { } visitor && RefusalAsync is not null && await RefusalAsync(where.InstanceId, visitor, cancellationToken) is { } refusal)
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyWString(refusal)));
        if (session.GetInt("shipid") != shipId || solarSystemOf(session) != solarSystemId)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        var sourceRoom = layout.Room(gate.SourceRoomKey);
        if (pocket.ArchetypeId == Homefront.HomefrontCatalog.ArchetypeId && sourceRoom is not null)
            PrepareHomefrontArrival?.Invoke(session, pocket, sourceRoom, room);
        var reply = await transit(session, gateId, room.EntryPoint, cancellationToken);
        if (!reply.Accepted)
            throw Refused(reply.Reason);
        if (session.CharacterId is { } pilot && EnteredAsync is not null)
            await EnteredAsync(where.InstanceId, pilot, CancellationToken.None, sourceRoom);
        await recordRoom(where.InstanceId, room.Key, room.RoomId ?? 0, cancellationToken);
        return PyNone.Instance;
    }

    private async ValueTask TellRestrictionRoomAsync(ClientSession session, DungeonPocket pocket, GatePlacement gate, CancellationToken token)
    {
        if (pocket.DungeonId > 0 && pocket.Layout?.Room(gate.SourceRoomKey) is { } room && TellRestrictionRoom is { } tell)
            await tell(session, pocket, room, token);
    }

    private static bool MayEnterBattlefield(ShipClass ship) => ship.BattlefieldAllowed && !BlacklistedGroups.ContainsKey(ship.GroupId);

    private Task<SdeTypeList?> TypeListAsync(int? listId, CancellationToken cancellationToken) =>
        listId is { } id && typeListOf is not null ? typeListOf(id, cancellationToken) : Task.FromResult<SdeTypeList?>(null);

    /// <summary>The refusal of a hull. The client's text names the ship and lists the hulls the gate takes, so both are arguments of the message.</summary>
    private async Task<MachoWrappedException> ShipCannotWarpAsync(ShipClass ship, Func<ShipClass, bool> allowed, CancellationToken cancellationToken)
    {
        var hulls = publishedHulls is null ? [] : await publishedHulls(cancellationToken);
        var names = string.Join(", ", hulls.Where(hull => allowed(hull.Ship)).Select(hull => hull.Name).Order(StringComparer.Ordinal));
        return MachoErrors.ThrowUserError("DunShipCannotWarp", ("ship", new PyInt(ship.TypeId)), ("whitelist", new PyWString(names.Length > 0 ? names : "No ships")));
    }

    /// <summary>The client's message for a walk that cannot be done (the reference's mapping of the simulation's reasons).</summary>
    private static MachoWrappedException Refused(string? reason) => reason switch
    {
        "TOO_FAR_FROM_GATE" => MachoErrors.ThrowUserError("DunGateTooFarAway", ("maxdist", new PyInt((int)SpaceContainers.OpenRange))),
        "IN_WARP" => MachoErrors.ThrowUserError("ShipInWarp"),
        "NO_SHIP_IN_SPACE" or "NOT_IN_SPACE" => MachoErrors.ThrowUserError("DeniedShipChanged"),
        _ => MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("This gate cannot be activated."))),
    };
}
