using Eve.Crimewatch;
using Eve.Macho;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    public const int StructureJumpRangeMeters = 2_500;
    public Func<ServiceCall, long, ValueTask<PyValue>>? ReadJumpBridgeInfo { get; set; }

    private sealed record StructureJumpReservation(long SourceId, string? RefundKey,
        Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, CancellationToken, Task<bool>>? Complete, Action? AfterCommit,
        Func<CancellationToken, Task>? Cancel)
    {
        public TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    /// <summary>
    /// Runs the accepted Ansiblex jump through the scene's ordinary jump-out and arrival path.
    /// The caller has checked persisted link, access, fuel, fee, mass and range policy.
    /// </summary>
    public async Task<PyValue> StructureJumpAsync(
        ClientSession session,
        long structureId,
        int destinationSystem,
        long destinationStructureId,
        string? boundObjectId,
        CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask>? reserve = null,
        Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, CancellationToken, Task<bool>>? complete = null,
        string? refundKey = null,
        bool shipcaster = false,
        Action? afterCommit = null,
        Func<CancellationToken, Task>? cancel = null,
        bool destinationRestored = false)
    {
        RequirePublicMoveSettled(session);
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
            throw JumpRefused("NOT_IN_SPACE");
        if (await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.DisallowDriveJumping, cancellationToken))
            throw MachoErrors.Notice("You cannot jump at this time.");
        var policy = await MovementPolicyAsync(pilot, PolicyAction.GateJump, cancellationToken);
        if (!policy.Allowed)
            throw MovementRefused(policy, "jump");

        await PrepareSolarSystemAsync(destinationSystem, cancellationToken);
        if (!destinationRestored)
            await RestoreJumpDestinationAsync(destinationSystem, cancellationToken);
        var reservation = new StructureJumpReservation(structureId, refundKey, complete, afterCommit, cancel);
        if (Interlocked.CompareExchange(ref pilot.PendingStructureJump, reservation, null) is not null)
            throw JumpRefused("STARGATE_JUMP_IN_PROGRESS");

        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.StructureJump,
                [structureId, destinationSystem, destinationStructureId], cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            reservation.Ready.TrySetResult(false);
            session.Close();
            _log?.Invoke($"Ansiblex jump of session {session.SessionId} through {structureId}: {error.Message}");
            throw JumpRefused("SCENE_NOT_FOUND");
        }
        catch
        {
            reservation.Ready.TrySetResult(false);
            session.Close();
            throw;
        }

        if (!reply.Accepted || reply.DestinationSystem is not { } destination)
        {
            reservation.Ready.TrySetResult(false);
            Interlocked.CompareExchange(ref pilot.PendingStructureJump, null, reservation);
            _log?.Invoke($"Ansiblex jump of session {session.SessionId} through {structureId} refused: {reply.Reason}");
            throw StructureBridgeRefusal(reply.Reason, shipcaster);
        }

        try
        {
            if (reserve is not null)
                await reserve(CancellationToken.None);
            reservation.Ready.TrySetResult(true);
        }
        catch
        {
            reservation.Ready.TrySetResult(false);
            session.Close();
            throw;
        }
        await CancelDepartedShipCountdownAsync(pilot.ShipId, _nowUnixMs());
        SendJumpQueueUpdate(session, pilot.CharacterId, destination);
        return Py.Tuple(boundObjectId is null ? None : new PyStr(boundObjectId),
            new PyLong(Py.FileTimeFromUnixMs(_nowUnixMs() + SessionChangeCooldownMs)));
    }

    public void JumpBridgeChargeChanged(long structureId, long version) =>
        _sim.SetSlimField(structureId, "component_jumpBridge", new SimSlimInt(version));

    public Task RestoreJumpDestinationAsync(int solarSystemId, CancellationToken cancellationToken) =>
        PlaceStructuresAsync?.Invoke(solarSystemId, cancellationToken) ?? Task.CompletedTask;

    private void CancelStructureJump(StructureJumpReservation? reservation)
    {
        if (reservation?.Cancel is not { } cancel) return;
        Background(async () =>
        {
            await reservation.Ready.Task;
            await cancel(CancellationToken.None);
        });
    }

    public bool IsStructureJumpPending(ClientSession session, long structureId) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) &&
        Volatile.Read(ref pilot.PendingStructureJump)?.SourceId == structureId;

    private static MachoWrappedException CynoDestinationRefusal(string? reason) => reason == "DESTINATION_UNAVAILABLE"
        ? MachoErrors.ThrowUserError("TargetingAttemptCancelled")
        : JumpRefused(reason);

    private static MachoWrappedException StructureBridgeRefusal(string? reason, bool shipcaster) => reason switch
    {
        "TOO_FAR_FROM_STRUCTURE" when !shipcaster =>
            MachoErrors.ThrowUserError("NotCloseEnoughToJump", ("maxdist", new PyInt(StructureJumpRangeMeters))),
        "TOO_FAR_FROM_STRUCTURE" => MachoErrors.Notice("You are too far away from the jump bridge."),
        "WARP_DISRUPTED_BY_BUBBLE" => MachoErrors.Notice("You cannot use an Ansiblex while inside a warp disruption field."),
        "JUMP_DISRUPTED" => MachoErrors.Notice("You cannot use an Ansiblex while warp disrupted."),
        "IN_WARP" => MachoErrors.Notice("You cannot use an Ansiblex while in warp."),
        "STRUCTURE_NOT_FOUND" => MachoErrors.Notice("That jump bridge is no longer available."),
        "WRONG_SOLAR_SYSTEM" => MachoErrors.Notice("You are not in the same solar system as that jump bridge."),
        _ => CynoDestinationRefusal(reason),
    };

    /// <summary>The jump bridges the fleets open and pass through (set by the composition; null when the host has no space).</summary>
    public SpaceBridges? Bridges { get; set; }

    /// <summary>The fleet conduit jumps (set by the composition; null when the host has no space).</summary>
    public SpaceConduits? Conduits { get; set; }

    /// <summary>
    /// The ship opens a jump bridge where it is (command 30): the simulation keeps the bridge for <paramref name="lifetimeMs"/>, holds the ship still for
    /// <paramref name="immobileMs"/> and takes <paramref name="capacitor"/> GJ. The isotopes are the bridge's own (<see cref="SpaceBridges"/>).
    /// </summary>
    public async Task OpenBridgeAsync(
        ClientSession session, long shipId, long fieldId, int destinationSystem, long lifetimeMs, long immobileMs, double rangeMeters, double capacitor, CancellationToken cancellationToken)
    {
        RequirePublicMoveSettled(session);
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            throw JumpRefused("NOT_IN_SPACE");
        }
        if (shipId > 0 && shipId != pilot.ShipId)
        {
            throw JumpRefused("SHIP_ID_MISMATCH");
        }
        if (await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.DisallowDriveJumping, cancellationToken))
        {
            throw MachoErrors.Notice("You cannot jump at this time.");
        }
        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.OpenBridge, [fieldId, destinationSystem, lifetimeMs, immobileMs, rangeMeters, capacitor], cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"bridge of session {session.SessionId}: {error.Message}");
            throw JumpRefused("SCENE_NOT_FOUND");
        }
        if (!reply.Accepted)
        {
            _log?.Invoke($"bridge of session {session.SessionId} to field {fieldId} refused: {reply.Reason}");
            throw BridgeRefusal(reply.Reason);
        }
    }

    /// <summary>
    /// The passenger's jump through the bridge of the ship <paramref name="bridgeShipId"/> (command 31): the ship leaves at once for the field in
    /// <paramref name="destinationSystem"/>, and the arrival is the simulation's, as a cynosural jump's.
    /// </summary>
    public async Task<PyValue> BridgeJumpAsync(
        ClientSession session, long shipId, long bridgeShipId, long fieldId, int destinationSystem, string? boundObjectId, CancellationToken cancellationToken,
        Action? onAccepted = null, (PgJumpSpoolStore Store, JumpSpool Spool)? driveJump = null,
        (Func<CancellationToken, Task<bool>> Check, Func<Task> Refund)? fleetBridgeArrival = null)
    {
        RequirePublicMoveSettled(session);
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            throw JumpRefused("NOT_IN_SPACE");
        }
        if (shipId > 0 && shipId != pilot.ShipId)
        {
            throw JumpRefused("SHIP_ID_MISMATCH");
        }
        if (await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.DisallowDriveJumping, cancellationToken))
        {
            throw MachoErrors.Notice("You cannot jump at this time.");
        }
        var policy = await MovementPolicyAsync(pilot, PolicyAction.GateJump, cancellationToken);
        if (!policy.Allowed)
        {
            throw MovementRefused(policy, "jump");
        }
        await PrepareSolarSystemAsync(destinationSystem, cancellationToken);
        CommandReply reply;
        try
        {
            pilot.DriveJump = driveJump;
            pilot.CynoJumpPending = true;
            pilot.FleetBridgeArrival = fleetBridgeArrival;
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.BridgeJump, [bridgeShipId, fieldId, destinationSystem], cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            session.Close();
            _log?.Invoke($"bridge jump of session {session.SessionId}: {error.Message}");
            throw JumpRefused("SCENE_NOT_FOUND");
        }
        catch
        {
            session.Close();
            throw;
        }
        if (reply.Accepted) onAccepted?.Invoke();
        if (!reply.Accepted || reply.DestinationSystem is not { } destination)
        {
            pilot.CynoJumpPending = false;
            pilot.DriveJump = null;
            pilot.FleetBridgeArrival = null;
            _log?.Invoke($"bridge jump of session {session.SessionId} through ship {bridgeShipId} refused: {reply.Reason}");
            throw BridgeRefusal(reply.Reason);
        }
        await CancelDepartedShipCountdownAsync(pilot.ShipId, _nowUnixMs());
        SendJumpQueueUpdate(session, pilot.CharacterId, destination);
        return Py.Tuple(boundObjectId is null ? None : new PyStr(boundObjectId), new PyLong(Py.FileTimeFromUnixMs(_nowUnixMs() + SessionChangeCooldownMs)));
    }

    /// <summary>
    /// The conduit jump of the session's ship (command 32): it and the ships in <paramref name="passengers"/> (ship ids) jump to the field at once, the
    /// passengers within the conduit's range. Refused as a whole when the simulation finds one that is not.
    /// </summary>
    public async Task<PyValue> ConduitJumpAsync(
        ClientSession session, long shipId, long fieldId, int destinationSystem, IReadOnlyList<long> passengers, string? boundObjectId, CancellationToken cancellationToken,
        Action? onAccepted = null)
    {
        var (anchor, group) = await PrepareConduitJumpAsync(session, shipId, destinationSystem, passengers, cancellationToken);
        var answer = await RequestConduitJumpAsync(anchor, group, fieldId, destinationSystem, passengers, boundObjectId, 0, cancellationToken,
            reply => { if (reply.Accepted) onAccepted?.Invoke(); });
        var departedAtMs = _nowUnixMs();
        foreach (var jumper in group)
            await CancelDepartedShipCountdownAsync(jumper.ShipId, departedAtMs);
        return answer;
    }

    private async Task<(Pilot Anchor, Pilot[] Group)> PrepareConduitJumpAsync(
        ClientSession session, long shipId, int destinationSystem, IReadOnlyList<long> passengers, CancellationToken cancellationToken)
    {
        RequirePublicMoveSettled(session);
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
            throw JumpRefused("NOT_IN_SPACE");
        if (shipId > 0 && shipId != pilot.ShipId)
            throw JumpRefused("SHIP_ID_MISMATCH");
        if (await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.DisallowDriveJumping, cancellationToken))
            throw MachoErrors.Notice("You cannot jump at this time.");

        var group = _pilots.Values.Where(p => ReferenceEquals(p, pilot) || passengers.Contains(p.ShipId)).ToArray();
        foreach (var jumper in group) RequirePublicMoveSettled(jumper.Session);
        await PrepareSolarSystemAsync(destinationSystem, cancellationToken);
        return (pilot, group);
    }

    private async Task<PyValue> RequestConduitJumpAsync(
        Pilot anchor, Pilot[] group, long fieldId, int destinationSystem, IReadOnlyList<long> passengers, string? boundObjectId,
        double capacitorShare, CancellationToken cancellationToken, Action<CommandReply> onReply)
    {
        var session = anchor.Session;
        var args = new List<double> { fieldId, destinationSystem, JumpDriveRules.ConduitRangeMeters, capacitorShare };
        args.AddRange(passengers.Select(ship => (double)ship));
        CommandReply reply;
        try
        {
            foreach (var jumper in group) jumper.CynoJumpPending = true;
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.ConduitJump, args.ToArray(), cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            foreach (var jumper in group) jumper.CynoJumpPending = false;
            _log?.Invoke($"conduit jump of session {session.SessionId}: {error.Message}");
            throw JumpRefused("SCENE_NOT_FOUND");
        }
        catch
        {
            foreach (var jumper in group) jumper.CynoJumpPending = false;
            throw;
        }
        onReply(reply);
        if (!reply.Accepted || reply.DestinationSystem is not { } destination)
        {
            foreach (var jumper in group) jumper.CynoJumpPending = false;
            _log?.Invoke($"conduit jump of session {session.SessionId} to field {fieldId} refused: {reply.Reason}");
            throw reply.Reason == "NOT_ENOUGH_CAPACITOR" ? JumpCapacitorRefusal(reply) : BridgeRefusal(reply.Reason);
        }
        SendJumpQueueUpdate(session, anchor.CharacterId, destination);
        return Py.Tuple(boundObjectId is null ? None : new PyStr(boundObjectId), new PyLong(Py.FileTimeFromUnixMs(_nowUnixMs() + SessionChangeCooldownMs)));
    }

    private sealed record ConduitArrival(int Destination, TaskCompletionSource<SimMessage?> Receipt);

    internal async Task<(PyValue Reply, IReadOnlyDictionary<long, JumpFatigueState> Fatigue)> SettleConduitJumpAsync(
        ClientSession session, long anchorCharacter, long anchorShip, long fieldId, int origin, int destination, string? boundObjectId,
        PgJumpFatigueStore fatigue, int fuelType, long quantity, double capacitorShare, IReadOnlyList<(long CharacterId, long ShipId)> participants,
        Func<long, JumpFatigueState, JumpFatigueState?> afterJump, CancellationToken cancellationToken)
    {
        var passengerShips = participants.Where(member => member.CharacterId != anchorCharacter).Select(member => member.ShipId).ToArray();
        var (anchor, group) = await PrepareConduitJumpAsync(session, anchorShip, destination, passengerShips, cancellationToken);
        var arrivals = new Dictionary<Pilot, ConduitArrival>();
        var place = _systems.Get(destination);
        PyValue answer = None;
        var mayHaveMoved = false;
        var committed = false;
        var fuelChanges = new List<ItemChanged>();
        try
        {
            var result = await _ships.CommitGroupJumpAsync(fatigue, anchorCharacter, anchorShip, fuelType, quantity,
                participants, origin, destination, place?.ConstellationId ?? 0, place?.RegionId ?? 0, afterJump, async token =>
                {
                    token.ThrowIfCancellationRequested();
                    if (group.Length != participants.Count || group.Any(jumper =>
                        jumper.Session.IsClosed || jumper.SimulationScene != SimSceneKey.SolarSystem(origin)
                        || jumper.CynoJumpPending || Volatile.Read(ref jumper.ConduitArrival) is not null
                        || !_pilots.TryGetValue((ulong)jumper.Session.SessionId, out var current) || !ReferenceEquals(current, jumper)
                        || !participants.Contains((jumper.CharacterId, jumper.ShipId))))
                        throw JumpRefused("NOT_IN_SPACE");
                    foreach (var jumper in group) RequirePublicMoveSettled(jumper.Session);
                    foreach (var jumper in group)
                    {
                        var arrival = new ConduitArrival(destination, new(TaskCreationOptions.RunContinuationsAsynchronously));
                        arrivals.Add(jumper, arrival);
                        Volatile.Write(ref jumper.ConduitArrival, arrival);
                    }

                    mayHaveMoved = true;
                    answer = await RequestConduitJumpAsync(anchor, group, fieldId, destination, passengerShips, boundObjectId,
                        capacitorShare, CancellationToken.None, reply => mayHaveMoved = reply.Accepted);

                    SimMessage?[] receipts;
                    try
                    {
                        receipts = await Task.WhenAll(arrivals.Values.Select(arrival => arrival.Receipt.Task))
                            .WaitAsync(SimClient.DefaultRequestTimeout);
                    }
                    catch (TimeoutException)
                    {
                        throw JumpRefused("SCENE_NOT_FOUND");
                    }
                    if (receipts.Any(receipt => receipt is not SimJumped))
                    {
                        mayHaveMoved = receipts.Any(receipt => receipt is not SimRefused);
                        throw BridgeRefusal(receipts.OfType<SimRefused>().FirstOrDefault()?.Reason);
                    }
                }, cancellationToken, fuelChanges);

            if (result.Moved is not { } moved)
                throw result.Refusal switch
                {
                    "JUMP_COOLDOWN" => MachoErrors.Notice("Your jump drive is still cooling down."),
                    "NOT_ENOUGH_FUEL" => MachoErrors.Notice("Your ship does not have enough jump fuel."),
                    _ => JumpRefused(result.Refusal),
                };

            committed = true;
            SpaceBridges.SendFuelChanges(session, fuelChanges, _statics, _log);
            var departedAtMs = _nowUnixMs();
            foreach (var (jumper, arrival) in arrivals)
            {
                await CancelDepartedShipCountdownAsync(jumper.ShipId, departedAtMs);
                await FinishJumpAsync(jumper, (SimJumped)(await arrival.Receipt.Task)!, moved[jumper.CharacterId].Move);
            }

            return (answer, moved.ToDictionary(entry => entry.Key, entry => entry.Value.Fatigue));
        }
        finally
        {
            foreach (var jumper in arrivals.Keys)
            {
                if (!committed && mayHaveMoved)
                {
                    // Keep ignoring late arrivals for the old pilot until its session is removed.
                    jumper.Session.Close();
                    continue;
                }
                if (!committed) jumper.CynoJumpPending = false;
                Volatile.Write(ref jumper.ConduitArrival, null);
            }
        }
    }

    // JumpNotEnoughCap displays both absolute GJ values from the simulation's refusal.
    private static MachoWrappedException JumpCapacitorRefusal(CommandReply reply)
    {
        var capacitor = reply.JumpCapacitor ??
            throw new InvalidDataException("Missing jump capacitor values in the simulation refusal.");
        return MachoErrors.ThrowUserError("JumpNotEnoughCap",
            ("need", new PyReal(Math.Round(capacitor.Need, 6))),
            ("got", new PyReal(Math.Round(capacitor.Got, 6))));
    }

    private static MachoWrappedException BridgeRefusal(string? reason) => reason switch
    {
        "NOT_ENOUGH_CAPACITOR" => MachoErrors.Notice("Your ship does not have enough capacitor to open the jump bridge."),
        "WARP_DISRUPTED_BY_BUBBLE" => MachoErrors.Notice("Your ship cannot use a jump bridge inside a warp bubble."),
        "BRIDGE_NOT_FOUND" => MachoErrors.Notice("That fleet bridge is no longer available."),
        "OUT_OF_BRIDGE_RANGE" => MachoErrors.Notice("You are too far from the jump bridge."),
        "ACTIVE_INDUSTRIAL_CORE" => MachoErrors.Notice("Your ship cannot perform a conduit jump while an Industrial Core is active."),
        "OUT_OF_CONDUIT_RANGE" => MachoErrors.Notice("A ship in the group is too far from the conduit."),
        "PASSENGER_NOT_IN_SPACE" => MachoErrors.Notice("A ship in the group is not in space."),
        _ => CynoDestinationRefusal(reason),
    };

    /// <summary>The jump drive's cynosural jumps (set by the composition after the fleets; null when the host has no space).</summary>
    public SpaceJumpDrive? JumpDrive { get; set; }

    /// <summary>
    /// The jump drive's jump to a cynosural field or accessible structure beacon: the drive is set spooling to the
    /// system of the field, and the ship appears by the field after <paramref name="spoolMs"/>. The checks are the stargate jump's (the ship, the restrictions of
    /// the movement policy, the drive's disallowed state); the answer is the bound object and the time the ship can be used from again, as a stargate jump's.
    /// The ship is in the other system when the simulation says it has jumped (<see cref="FinishJumpAsync"/>). The host has checked the target, its applicable access rule, the range,
    /// the fuel and the cooldown first (<see cref="SpaceJumpDrive"/>).
    /// </summary>
    /// <summary>Places the structure's published Pharolux beacon in the matching loaded solar system.</summary>
    internal async Task PlaceCynoBeaconAsync(SimPlaceCynoBeacon beacon, CancellationToken cancellationToken)
    {
        if (!await _sim.QueueOneWayAsync(beacon, cancellationToken))
            throw new SimUnavailableException($"Cynosural beacon {beacon.DeployableId} could not be sent to the simulation.");
    }

    /// <summary>Removes only this structure beacon from its known solar-system scene.</summary>
    public void RemoveCynoBeacon(int solarSystemId, long structureBeaconId) => _sim.RemoveCynoBeacon(solarSystemId, structureBeaconId);

    public async Task<PyValue> CynoJumpAsync(
        ClientSession session, long shipId, long fieldId, int destinationSystem, long spoolMs, double capacitorShare, string? boundObjectId,
        CancellationToken cancellationToken, (PgJumpSpoolStore Store, JumpSpool Spool)? driveJump = null,
        Action? onAccepted = null, (PgJumpFatigueStore Store, double Distance)? driveFatigue = null, Action? onFuelChange = null)
    {
        RequirePublicMoveSettled(session);
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            throw JumpRefused("NOT_IN_SPACE");
        }
        if (shipId > 0 && shipId != pilot.ShipId)
        {
            throw JumpRefused("SHIP_ID_MISMATCH");
        }
        if (await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.DisallowDriveJumping, cancellationToken))
        {
            throw MachoErrors.Notice("You cannot jump at this time.");
        }
        var policy = await MovementPolicyAsync(pilot, PolicyAction.GateJump, cancellationToken);
        if (!policy.Allowed)
        {
            throw MovementRefused(policy, "jump");
        }
        await PrepareSolarSystemAsync(destinationSystem, cancellationToken);
        CommandReply reply;
        try
        {
            pilot.DriveJump = driveJump;
            pilot.DriveFatigue = driveFatigue;
            pilot.DriveFuelChange = onFuelChange;
            pilot.CynoJumpPending = true;
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.CynoJump, [fieldId, destinationSystem, spoolMs, capacitorShare], cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            session.Close();
            _log?.Invoke($"cynosural jump of session {session.SessionId}: {error.Message}");
            throw JumpRefused("SCENE_NOT_FOUND");
        }
        catch
        {
            session.Close();
            throw;
        }
        if (!reply.Accepted || reply.DestinationSystem is not { } destination)
        {
            pilot.CynoJumpPending = false;
            pilot.DriveJump = null;
            pilot.DriveFatigue = null;
            pilot.DriveFuelChange = null;
            _log?.Invoke($"cynosural jump of session {session.SessionId} to field {fieldId} refused: {reply.Reason}");

            if (reply.Reason == "NOT_ENOUGH_CAPACITOR")
                throw JumpCapacitorRefusal(reply);
            throw CynoDestinationRefusal(reply.Reason);
        }
        onAccepted?.Invoke();
        await CancelDepartedShipCountdownAsync(pilot.ShipId, _nowUnixMs());
        SendJumpQueueUpdate(session, pilot.CharacterId, destination, spoolMs);
        return Py.Tuple(boundObjectId is null ? None : new PyStr(boundObjectId), new PyLong(Py.FileTimeFromUnixMs(_nowUnixMs() + SessionChangeCooldownMs)));
    }
}
