using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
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
