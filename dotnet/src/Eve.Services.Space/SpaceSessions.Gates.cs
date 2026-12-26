using Eve.Dungeons;
using Eve.Marshal;
using Eve.Services.Space.Waves;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    public async ValueTask TellGateRestrictionRoomAsync(ClientSession session, DungeonPocket pocket, RoomPlacement room, CancellationToken token)
    {
        if (pocket.ArchetypeId == Homefront.HomefrontCatalog.ArchetypeId ||
            !_pilots.TryGetValue((ulong)session.SessionId, out var pilot) || IsWarping(session))
            return;
        if (await PositionOfAsync(session, pilot.ShipId, token) is not { } at || at.SolarSystemId != pocket.SolarSystemId ||
            Math.Pow(at.X - room.Anchor[0], 2) + Math.Pow(at.Y - room.Anchor[1], 2) + Math.Pow(at.Z - room.Anchor[2], 2) >
                Math.Pow(DungeonRoomLayout.RoomBaseDistanceMeters / 4, 2))
            return;

        var previous = Interlocked.Exchange(ref pilot.GateRestrictionDungeon, pocket.DungeonId);
        if (previous != 0 && previous != pocket.DungeonId)
            session.SendNotification("OnExitingDungeon", "shipid", new PyInt(previous));
        session.SendNotification("OnEnteringDungeonRoom", "shipid", new PyInt(pocket.DungeonId), new PyInt(room.RoomId ?? 0),
            new PyTuple([.. room.Anchor.Select(value => (PyValue)new PyReal(value))]), new PyInt(pocket.InstanceId), new PyDict([]));
    }

    public void PrepareHomefrontGateArrival(ClientSession session, Action arrived)
    {
        if (_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
            pilot.PendingGateArrival = arrived;
    }

    /// <summary>
    /// The walk of a pilot through an acceleration gate into the room the gate leads to (<see cref="SimCommands.AccelerationGateTransit"/>): the simulation
    /// checks the pilot's reach to the gate and that the ship can warp, then begins the warp with the modules stopped and the locks let go.
    /// </summary>
    public async Task<CommandReply> AccelerationGateTransitAsync(ClientSession session, long gateId, double[] destination, CancellationToken cancellationToken)
    {
        var sessionId = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(sessionId, out var pilot))
            return new CommandReply(false, 0, "NO_SHIP_IN_SPACE");

        try
        {
            if (!IsInPublicSystem(session, pilot.SolarSystemId) || _dying.ContainsKey(pilot.ShipId) || _deaths.ContainsKey(pilot.ShipId))
                return new CommandReply(false, 0, "NO_SHIP_IN_SPACE");

            var reply = await _sim.CommandAsync(sessionId, SimCommands.AccelerationGateTransit, [gateId, destination[0], destination[1], destination[2]], cancellationToken);
            if (!reply.Accepted)
                _log?.Invoke($"gate transit of session {session.SessionId} through {gateId} refused: {reply.Reason}");
            return reply;
        }
        finally
        {
            Interlocked.Exchange(ref pilot.PendingGateArrival, null);
        }
    }
}
