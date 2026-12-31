using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    /// <summary>Applies the simulation, session, notifications and insurance effects after the stored-ship transaction commits.</summary>
    public async Task<PyValue> ApplyStoredShipBoardingAsync(
        ClientSession session,
        StoredShipBoarding boarding,
        IReadOnlyList<double> position,
        IReadOnlyList<double> direction,
        CancellationToken cancellationToken)
    {
        AssertAbyssalShipSwapAllowed(session);
        CancelSafeLogoff(session);
        var id = (ulong)session.SessionId;
        if (session.CharacterId is not { } characterId ||
            !_pilots.TryGetValue(id, out var currentPilot) ||
            currentPilot.CharacterId != characterId ||
            session.GetInt("shipid") != currentPilot.ShipId ||
            _transitions.SessionChangeActive(id) || position.Count < 3 || direction.Count < 3)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");

        var simulationFailed = false;
        var nextShipTypeId = 0;
        PyValue? activationState = null;
        var transition = await _transitions.ExecuteAsync(
            _ => Task.FromResult(boarding),
            _ => true,
            async (result, _) =>
            {
                // Inventory is committed. Finish removing the stored hull even if the RPC was canceled.
                var token = CancellationToken.None;
                try
                {
                    await CancelRepairsAsync(currentPilot, token);
                    var leavesCapsule = currentPilot.TypeId == CharacterShips.CapsuleTypeId;
                    if (leavesCapsule)
                    {
                        _ejectedShips[currentPilot.ShipId] = new EjectedShip(
                            characterId,
                            result.Boarding.BoarderCorporationId,
                            currentPilot.TypeId,
                            currentPilot.SolarSystemId,
                            OwnerAllianceId: session.GetInt("allianceid") ?? session.GetInt("allianceID") ?? 0,
                            OwnerWarFactionId: session.GetInt("warfactionid") ?? session.GetInt("warFactionID") ?? 0);
                    }
                    var departure = leavesCapsule ? LeaveWhy.Boarded : LeaveWhy.Stored;
                    if (!await _sim.QueueOneWayAsync(new SimLeave(id, departure), token))
                        throw new SimUnavailableException("The simulation did not accept the stored-ship departure.");
                    if (await _ships.LoadAsync(characterId, token) is not { } fitting || fitting.Ship.Id != result.Boarding.ShipId)
                        throw new InvalidOperationException("The committed stored ship could not be loaded.");

                    nextShipTypeId = fitting.Ship.TypeId;
                    activationState = new Eve.Services.Dogma.DogmaInfo(_statics).ActivationState(fitting, FileTimeNow());
                    var refusal = await _sim.RespawnAsync(new SimRespawn(
                        id,
                        await PilotShipSpecAsync(fitting, token),
                        position.Take(3).ToArray(),
                        direction.Take(3).ToArray()), token);
                    if (refusal is not null)
                        throw new InvalidOperationException(refusal);
                }
                catch (Exception error)
                {
                    _log?.Invoke($"the simulation did not take stored ship {result.Boarding.ShipId} for character {characterId}: {error.Message}");
                    simulationFailed = true;
                    session.Close();
                }
            },
            async (result, _) =>
            {
                if (simulationFailed)
                    return false;
                var nextPilot = new Pilot(session, characterId, result.Boarding.ShipId, nextShipTypeId, currentPilot.SolarSystemId, 0);
                EndTetherPilot(currentPilot);
                currentPilot.End();
                if (!_pilots.TryUpdate(id, nextPilot, currentPilot))
                {
                    simulationFailed = true;
                    session.Close();
                    return false;
                }
                session.Change(("shipid", new PyLong(result.Boarding.ShipId)));
                Background(() => RefreshShipLogosAsync(session));
                _ejectedShips.TryRemove(result.Boarding.ShipId, out var _removedBoarding);
                await ReplayProbesAsync(session);
                Background(() => RefreshTetherPolicyAsync(session));
                return true;
            },
            async (result, _) =>
            {
                foreach (var change in result.Change.Stacks ?? [])
                {
                    ShipNotifications.SendItemChange(session, change,
                        item => Eve.Services.Dogma.DogmaInfo.RowOf(item, _statics.Type(item.TypeId)));
                }
                if (result.Boarding.PreviousOwnerId != characterId && InvalidateInsuranceForBoarding is { } invalidateInsurance)
                {
                    try
                    {
                        await invalidateInsurance(new ShipBoarded(
                            result.Boarding.ShipId,
                            result.Boarding.PreviousOwnerId,
                            result.Boarding.BoarderCharacterId,
                            result.Boarding.BoarderCorporationId,
                            FileTimeNow()), CancellationToken.None);
                    }
                    catch (Exception error)
                    {
                        _log?.Invoke($"insurance for stored ship {result.Boarding.ShipId} could not be invalidated: {error.Message}");
                    }
                }
            },
            cancellationToken,
            id);

        return transition is not null && !simulationFailed && activationState is not null
            ? activationState
            : throw MachoErrors.Notice("Unable to board this ship from the maintenance bay.");
    }
}
