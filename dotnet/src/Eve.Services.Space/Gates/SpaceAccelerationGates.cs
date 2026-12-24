using Eve.Dungeons;
using Eve.Macho;
using Eve.Marshal;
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
/// order: the gate is one of the pilot's running dungeon, the ship may use it (the race list of the gate, else the blacklisted ship groups), and the simulation
/// checks the reach and the warp.
/// </summary>
public sealed class SpaceAccelerationGates(
    Func<CancellationToken, Task<IReadOnlyList<DungeonPocket>>> activePockets,
    Func<ClientSession, int?> solarSystemOf,
    Func<long, CancellationToken, Task<IReadOnlySet<string>>> clearedRooms,
    Func<ClientSession, CancellationToken, Task<ShipClass?>> shipClassOf,
    Func<ClientSession, long, double[], CancellationToken, Task<CommandReply>> transit,
    Func<long, string, long, CancellationToken, Task> recordRoom,
    Func<CancellationToken, Task<IReadOnlyList<(string Name, ShipClass Ship)>>>? publishedHulls = null)
{

    public static readonly IReadOnlySet<int> BlacklistedGroups = new HashSet<int> { 29, 30, 485, 513, 547, 659, 883, 902, 1538, 4594, 5120 };

    /// <summary>Whether an SDE ship type is allowed by a battlefield gate (T1 or empire faction hull only).</summary>
    public static bool IsBattlefieldAllowed(int categoryId, int? metaGroupId, long? factionId) =>
        categoryId == 6 && (metaGroupId is null or 1 ||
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
            throw MachoErrors.ThrowUserError("DeniedTargetAttemptFailed");
        if (solarSystemOf(session) is not { } solarSystemId)
            throw MachoErrors.ThrowUserError("DeniedTargetAttemptFailed");
        var pocket = (await activePockets(cancellationToken)).FirstOrDefault(p =>
            p.InstanceId == where.InstanceId && p.SolarSystemId == solarSystemId);
        if (pocket?.Layout is not { } layout || layout.Gates.FirstOrDefault(g => g.GateIndex == where.GateIndex) is not { } gate)
            throw MachoErrors.ThrowUserError("DeniedTargetAttemptFailed");
        var clearanceRoomKey = gate.ClearanceRoomKey ?? gate.SourceRoomKey;
        if (layout.Room(gate.DestinationRoomKey)?.Index != 0 && !(await clearedRooms(where.InstanceId, cancellationToken)).Contains(clearanceRoomKey))
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("The acceleration gate is locked.")));
        if (await shipClassOf(session, cancellationToken) is not { } ship)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (pocket.ArchetypeId == 68 && !MayEnterBattlefield(ship))
            throw await ShipCannotWarpAsync(ship, MayEnterBattlefield, cancellationToken);
        if (gate.AllowedRaces.Count > 0)
        {
            if (!gate.AllowedRaces.Contains(ship.RaceId))
                throw await ShipCannotWarpAsync(ship, hull => gate.AllowedRaces.Contains(hull.RaceId), cancellationToken);
        }
        else if (BlacklistedGroups.Contains(ship.GroupId))
        {
            throw MachoErrors.ThrowUserError("DunBlacklistCannotWarp");
        }
        if (layout.Room(gate.DestinationRoomKey) is not { } room)
            throw MachoErrors.ThrowUserError("DeniedTargetAttemptFailed");
        var reply = await transit(session, gateId, room.EntryPoint, cancellationToken);
        if (!reply.Accepted)
            throw Refused(reply.Reason);
        await recordRoom(where.InstanceId, room.Key, room.RoomId ?? 0, cancellationToken);
        return PyNone.Instance;
    }

    private static bool MayEnterBattlefield(ShipClass ship) => ship.BattlefieldAllowed && !BlacklistedGroups.Contains(ship.GroupId);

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
        "TOO_FAR_FROM_GATE" => MachoErrors.ThrowUserError("TargetTooFar"),
        "IN_WARP" => MachoErrors.ThrowUserError("ShipInWarp"),
        "NO_SHIP_IN_SPACE" or "NOT_IN_SPACE" => MachoErrors.ThrowUserError("DeniedShipChanged"),
        _ => MachoErrors.ThrowUserError("DeniedTargetAttemptFailed"),
    };
}
