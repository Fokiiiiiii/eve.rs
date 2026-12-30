using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;
using Eve.Universe;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    /// <summary>How far off a pilot's ship a game master's relocation puts the game master, metres: the place is along x, facing the ship (a rule of this host).</summary>
    public const double RelocationOffsetMeters = 2_500d;

    /// <summary>
    /// A game master's relocation of the session's pilot into a solar system (EVE.js <c>jumpSessionToSolarSystem</c>, behind <c>/solar</c> and <c>/tele</c>). The
    /// active ship goes into space there, from its station hangar or from the scene it was in: the scene it left lets it go, the simulation takes it in the
    /// new one, and the pilot is told the session change and the item change as a jump or an undock tells them. With a <paramref name="position"/> the ship is
    /// put there facing <paramref name="direction"/>; without one it is put at the system's anchor. No gate, range, fuel or timer rule applies, and the session
    /// change timer starts as after a jump. Returns null when the pilot is there, else the words to tell the game master.
    /// </summary>
    private sealed record PublicMoveReceipt(string OperationId, long ShipId, SimSceneKey Source, SimSceneKey Destination,
        double[]? Position, double[]? Direction);
    private sealed class PendingDockedEntry(string operationId, ClientSession session, long characterId, SimEnter enter, long previousStationId, long previousStructureId)
    {
        public string OperationId { get; } = operationId;
        public ClientSession Session { get; } = session;
        public long CharacterId { get; } = characterId;
        public SimEnter Enter { get; } = enter;
        public long PreviousStationId { get; } = previousStationId;
        public long PreviousStructureId { get; } = previousStructureId;
        public SpaceMove? Moved { get; set; }
        public bool Attached { get; set; }
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, PendingDockedEntry> _pendingDockedEntries = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClientSession, SemaphoreSlim> _relocationGates = new();

    private sealed record PendingDockableTransfer(int System, long LocationId, bool IsStructure,
        IReadOnlyList<double>? Position, double? StructureRadius, string TimerKey);
    private static readonly TimeSpan UndockStationTransferTimeout = TimeSpan.FromSeconds(30);
    private long _undockStationTransferTimers;

    public async Task<string?> RelocateToStationAsync(ClientSession session, int solarSystemId, long stationId,
        long expectedShipId, CancellationToken cancellationToken)
    {
        if (_stations.Get(stationId) is not { } station || station.SolarSystemId != solarSystemId)
            return "The requested station is invalid.";
        if (!_pilots.ContainsKey((ulong)session.SessionId) && session.GetInt("stationid") == stationId) return null;
        if (_pilots.TryGetValue((ulong)session.SessionId, out var pilot) && pilot.AwaitingUndockBind)
            return await RelocateToDockableAsync(session, solarSystemId, station.Id, station.ConstellationId, station.RegionId,
                expectedShipId, isStructure: false, position: [station.X, station.Y, station.Z], structureRadius: null, cancellationToken);

        if (session.CharacterId is not { } characterId ||
            await _ships.LoadAsync(characterId, cancellationToken) is not { } snapshot)
            return "Active ship not found for this character.";
        await _statics.EnsureTypesAsync([station.TypeId, snapshot.Ship.TypeId], cancellationToken);
        var stationType = _statics.Type(station.TypeId);
        var shipType = _statics.Type(snapshot.Ship.TypeId);
        if (shipType is not null && shipType.PackagedVolume > station.MaxShipVolumeDockable)
            return "This ship is too large for this station.";
        if (stationType is null || shipType is null ||
            !stationType.Attributes.TryGetValue(162, out var stationRadius) || !double.IsFinite(stationRadius) || stationRadius <= 0 ||
            !shipType.Attributes.TryGetValue(162, out var shipRadius) || !double.IsFinite(shipRadius) || shipRadius <= 0 ||
            SafeDockingPose([station.X, station.Y, station.Z], stationRadius, shipRadius) is not { } pose)
            return "A safe docking position for this station is unavailable.";

        var moved = await RelocateAsync(session, solarSystemId, pose.Position, pose.Direction, cancellationToken);
        if (moved is not null) return moved;
        return await RelocateToDockableAsync(session, solarSystemId, station.Id, station.ConstellationId, station.RegionId,
            expectedShipId, isStructure: false, position: [station.X, station.Y, station.Z], structureRadius: null, cancellationToken);
    }

    public async Task<string?> RelocateToStructureAsync(ClientSession session, int solarSystemId, long structureId,
        IReadOnlyList<double> position, double structureRadius, long expectedShipId, CancellationToken cancellationToken)
    {
        if (session.GetInt("structureid") == structureId) return null;
        if (StructureExistsAsync is null || !await StructureExistsAsync(structureId, cancellationToken) ||
            StructureDockingAllowedAsync is { } allowed && !await allowed(session.CharacterId ?? 0, structureId, cancellationToken) ||
            _systems.Get(solarSystemId) is null)
            return "The requested structure is invalid or docking access is denied.";
        if (position.Count != 3 || position.Any(value => !double.IsFinite(value)) || !double.IsFinite(structureRadius) || structureRadius <= 0)
            return "A safe docking position for the structure is unavailable.";

        if (_pilots.TryGetValue((ulong)session.SessionId, out var pendingPilot) && pendingPilot.AwaitingUndockBind)
            return await RelocateToDockableAsync(session, solarSystemId, structureId, 0, 0, expectedShipId, isStructure: true,
                position: position, structureRadius: structureRadius, cancellationToken);

        if (session.CharacterId is not { } characterId ||
            await _ships.LoadAsync(characterId, cancellationToken) is not { } snapshot ||
            _statics.Type(snapshot.Ship.TypeId) is not { } shipType ||
            !shipType.Attributes.TryGetValue(162, out var shipRadius) || !double.IsFinite(shipRadius) || shipRadius <= 0)
            return "A safe docking position for the structure is unavailable.";

        if (SafeDockingPose(position, structureRadius, shipRadius) is not { } pose)
            return "A safe docking position for the structure is unavailable.";
        var moved = await RelocateAsync(session, solarSystemId, pose.Position, pose.Direction, cancellationToken);
        if (moved is not null) return moved;
        if (StructureExistsAsync is null || !await StructureExistsAsync(structureId, cancellationToken) ||
            StructureDockingAllowedAsync is { } recheck && !await recheck(characterId, structureId, cancellationToken))
            return "The requested structure is invalid or docking access is denied.";
        return await RelocateToDockableAsync(session, solarSystemId, structureId, 0, 0, expectedShipId, isStructure: true,
            position: position, structureRadius: structureRadius, cancellationToken);
    }


    private static (IReadOnlyList<double> Position, IReadOnlyList<double> Direction)? SafeDockingPose(
        IReadOnlyList<double> center, double structureRadius, double shipRadius)
    {
        if (center.Count != 3 || center.Any(value => !double.IsFinite(value)) ||
            !double.IsFinite(structureRadius) || structureRadius <= 0 || !double.IsFinite(shipRadius) || shipRadius <= 0)
            return null;
        var centerLength = Math.Sqrt(center.Sum(value => value * value));
        var outward = centerLength > 0
            ? center.Select(value => value / centerLength).ToArray()
            : [1d, 0d, 0d];
        var distance = structureRadius + shipRadius + 1_000d;
        var position = center.Select((value, axis) => value + outward[axis] * distance).ToArray();
        return (position, outward.Select(value => -value).ToArray());
    }

    private async Task<string?> RelocateToDockableAsync(ClientSession session, int solarSystemId, long locationId,
        int constellationId, int regionId, long expectedShipId, bool isStructure, IReadOnlyList<double>? position,
        double? structureRadius, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        var gate = _relocationGates.GetValue(session, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken)) return "A space relocation is still being resolved.";
        try
        {
            if (_pendingDockedEntries.ContainsKey(id)) return "A space relocation is still being resolved.";
            if (!_pilots.TryGetValue(id, out var pilot))
                return "Station-to-station relocation is not available for a docked pilot.";
            if (!ReferenceEquals(pilot.Session, session) || session.CharacterId != pilot.CharacterId ||
                session.GetInt("shipid") != expectedShipId || pilot.ShipId != expectedShipId || pilot.SimulationScene.InstanceId != 0)
                return "The active pilot is not in a public space scene.";
            // StationToSpaceTransition waits for the undocked ship model. The session inbox is serial:
            // let the pending Michelle bind run before removing that ship or disconnecting its moniker.
            lock (pilot)
            {
                if (session.IsClosed || _dying.ContainsKey(pilot.ShipId))
                    return "The active pilot is no longer available.";
                if (pilot.AwaitingUndockBind)
                {
                    if (pilot.DockableAfterUndock is { } pending)
                        pilot.DockableAfterUndock = pending with
                        {
                            System = solarSystemId, LocationId = locationId, IsStructure = isStructure,
                            Position = position?.ToArray(), StructureRadius = structureRadius,
                        };
                    else
                    {
                        var key = $"space.dockable-after-undock:{Interlocked.Increment(ref _undockStationTransferTimers)}";
                        pilot.DockableAfterUndock = new PendingDockableTransfer(solarSystemId, locationId, isStructure,
                            position?.ToArray(), structureRadius, key);
                        _timers.Set(key, UndockStationTransferTimeout, () =>
                        {
                            if (ClearDockableAfterUndock(pilot, key) is not null && !session.IsClosed &&
                                _pilots.TryGetValue(id, out var current) && ReferenceEquals(current, pilot))
                                NotifyStationTransferFailure(session, isStructure
                                    ? "Structure transfer expired before the undock ballpark was ready."
                                    : "Station transfer expired before the undock ballpark was ready.");
                        });
                    }
                    return isStructure
                        ? "Structure transfer queued until the undock ballpark is ready."
                        : "Station transfer queued until the undock ballpark is ready.";
                }
            }
            if (isStructure)
            {
                await DockStructureAsync(session, locationId, expectedShipId, cancellationToken);
                return null;
            }
            if (Interlocked.CompareExchange(ref pilot.PublicMoveInFlight, 1, 0) != 0)
                return "A space relocation is still being resolved.";
            try
            {
                await RequestStationDockAsync(id, locationId, cancellationToken);
                CommandReply condition;
                try { condition = await _sim.CommandAsync(id, SimCommands.GetCondition, [], cancellationToken); }
                catch (SimUnavailableException) { return "Space is not available right now. Try again in a moment."; }
                if (!condition.Accepted || condition.Condition is null)
                    return "The ship condition could not be saved.";
                await FinishDockingAsync(pilot, locationId, condition.Condition,
                    (solarSystemId, constellationId, regionId));
                if (session.GetInt("stationid") != locationId)
                    return "The pilot could not be moved to the station.";
                _sim.Leave(id, LeaveWhy.Jumped);
                return null;
            }
            finally { Volatile.Write(ref pilot.PublicMoveInFlight, 0); }
        }
        finally { gate.Release(); }
    }

    private PendingDockableTransfer? ClearDockableAfterUndock(Pilot pilot, string? timerKey = null)
    {
        lock (pilot)
        {
            if (pilot.DockableAfterUndock is not { } pending || (timerKey is not null && pending.TimerKey != timerKey))
                return null;
            pilot.DockableAfterUndock = null;
            _timers.Cancel(pending.TimerKey);
            return pending;
        }
    }

    private void CompleteUndockBind(Pilot pilot)
    {
        PendingDockableTransfer? destination;
        lock (pilot)
        {
            pilot.AwaitingUndockBind = false;
            destination = ClearDockableAfterUndock(pilot);
        }
        if (destination is null) return;

        var session = pilot.Session;
        Background(async () =>
        {
            if (session.IsClosed || _dying.ContainsKey(pilot.ShipId) ||
                !_pilots.TryGetValue((ulong)session.SessionId, out var current) || !ReferenceEquals(current, pilot))
                return;
            var failure = destination.IsStructure
                ? destination.Position is { } position && destination.StructureRadius is { } radius
                    ? await RelocateToStructureAsync(session, destination.System, destination.LocationId, position, radius,
                        pilot.ShipId, CancellationToken.None)
                    : "A safe docking position for the structure is unavailable."
                : await RelocateToStationAsync(session, destination.System, destination.LocationId, pilot.ShipId, CancellationToken.None);
            if (failure is not null)
                NotifyStationTransferFailure(session, failure);
        });
    }

    private static void NotifyStationTransferFailure(ClientSession session, string failure) =>
        session.SendNotification("OnRemoteMessage", "clientID", new PyStr("CustomNotify"),
            Py.Dict(("notify", new PyStr(failure))));

    public async Task<string?> RelocateAsync(
        ClientSession session,
        int solarSystemId,
        IReadOnlyList<double>? position,
        IReadOnlyList<double>? direction,
        CancellationToken cancellationToken,
        string? operationId = null)
    {
        var id = (ulong)session.SessionId;
        var gate = _relocationGates.GetValue(session, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken)) return "A space relocation is still being resolved.";
        using var locationChange = session.BeginLocationChange();
        try
        {
            if (_pendingDockedEntries.TryGetValue(id, out var pending))
            {
                if (!ReferenceEquals(pending.Session, session) || operationId is null || !Guid.TryParse(operationId, out var parsed) || parsed.ToString("D") != pending.OperationId ||
                    pending.Enter.Scene.LocationId != solarSystemId ||
                    !(pending.Enter.Position is null ? position is null : position is not null && pending.Enter.Position.SequenceEqual(position)) ||
                    !(pending.Enter.Direction is null ? direction is null : direction is not null && pending.Enter.Direction.SequenceEqual(direction)))
                    return "A different space relocation is still being resolved.";
                return await FinishDockedPublicEntryAsync(pending, cancellationToken);
            }
            if (!_pilots.TryGetValue(id, out var pilot))
                return await RelocateCoreAsync(session, solarSystemId, position, direction, cancellationToken, operationId);
            if (Interlocked.CompareExchange(ref pilot.PublicMoveInFlight, 1, 0) != 0)
                return "A space relocation is still being resolved.";
            try { return await RelocateCoreAsync(session, solarSystemId, position, direction, cancellationToken, operationId); }
            finally { Volatile.Write(ref pilot.PublicMoveInFlight, 0); }
        }
        finally { gate.Release(); }
    }

    /// <summary>Moves a docked capsule into a ship clone's system, settling the clone jump before the space entry is announced.</summary>
    public async Task<string?> RelocateForCloneJumpAsync(ClientSession session, int solarSystemId,
        IReadOnlyList<double> position, IReadOnlyList<double> direction,
        Func<CancellationToken, ValueTask<string?>> settle, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        var gate = _relocationGates.GetValue(session, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken)) return "A space relocation is still being resolved.";
        try
        {
            if (IsInSpace(session) || _pendingDockedEntries.ContainsKey(id))
                return "Dock before jumping to a ship clone.";
            return await RelocateCoreAsync(session, solarSystemId, position, direction, cancellationToken, null,
                settlement: settle);
        }
        finally { gate.Release(); }
    }

    public async Task<string?> RelocatePersistedAsync(ClientSession session, SpaceMove moved, string operationId, CancellationToken cancellationToken)
    {
        var gate = _relocationGates.GetValue(session, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var sessionId = (ulong)session.SessionId;
            if (session.CharacterId is not { } characterId || !_pilots.TryGetValue(sessionId, out var pilot) ||
                !ReferenceEquals(pilot.Session, session) || pilot.CharacterId != characterId || pilot.ShipId != moved.Ship.Id ||
                moved.Ship.LocationId is <= 0 or > int.MaxValue || moved.PreviousLocationId is <= 0 or > int.MaxValue)
                return "The persisted space move does not match the active pilot.";
            if (IsInPublicSystem(session, moved.Ship.LocationId))
                return null;
            var resumingMove = pilot.LastPublicMove?.OperationId == operationId;
            if ((!resumingMove && pilot.SolarSystemId != moved.PreviousLocationId) || pilot.SimulationScene.InstanceId != 0)
                return "The active pilot is no longer in the move's source system.";
            if (Interlocked.CompareExchange(ref pilot.PublicMoveInFlight, 1, 0) != 0)
                return "A space relocation is still being resolved.";
            try { return await RelocateCoreAsync(session, (int)moved.Ship.LocationId, null, null, cancellationToken, operationId, moved); }
            finally { Volatile.Write(ref pilot.PublicMoveInFlight, 0); }
        }
        finally { gate.Release(); }
    }

    public void SchedulePersistedRelocationRetry(ClientSession session, SpaceMove moved, string operationId, string firstFailure)
    {
        Background(async () =>
        {
            var error = await RelocatePersistedAsync(session, moved, operationId, CancellationToken.None);
            if (error is not null)
                throw new InvalidOperationException($"Persisted relocation retry failed after '{firstFailure}': {error}");
        });
    }

    private async Task<string?> RelocateCoreAsync(
        ClientSession session, int solarSystemId, IReadOnlyList<double>? position, IReadOnlyList<double>? direction,
        CancellationToken cancellationToken, string? operationId, SpaceMove? persistedMove = null,
        Func<CancellationToken, ValueTask<string?>>? settlement = null)
    {
        if ((position is null && direction is not null) ||
            (position is not null && (position.Count != 3 || position.Any(x => !double.IsFinite(x)) ||
                direction is null || direction.Count != 3 || direction.Any(x => !double.IsFinite(x)) || direction.All(x => x == 0))))
            return "The requested relocation position or direction is invalid.";
        if (session.CharacterId is not { } characterId)
        {
            return "Select a character before relocating.";
        }
        if (!_sim.IsConnected)
        {
            return "Space is not available right now. Try again in a moment.";
        }
        if (_systems.Get(solarSystemId) is not { } place)
        {
            return $"Solar system not found: {solarSystemId}.";
        }
        if (await _ships.LoadAsync(characterId, cancellationToken) is not { } snapshot)
        {
            return "Active ship not found for this character.";
        }

        var sessionId = (ulong)session.SessionId;
        var previousStationId = session.GetInt("stationid") ?? 0;
        var previousStructureId = session.GetInt("structureid") ?? 0;
        var wasInSpace = _pilots.TryGetValue(sessionId, out var pilot);
        var previousSystemId = wasInSpace ? pilot!.SolarSystemId : snapshot.Character.SolarSystemId;
        if (settlement is not null && wasInSpace)
            return "Dock before jumping to a ship clone.";
        if (operationId is not null && !Guid.TryParse(operationId, out _))
            return "The relocation operation is invalid.";
        if (wasInSpace && (pilot!.ShipId != snapshot.Ship.Id || pilot.SimulationScene.InstanceId != 0))
            return "The active ship is not in a public space scene.";
        var normalizedOperation = operationId is null ? Guid.NewGuid().ToString("D") : Guid.Parse(operationId).ToString("D");
        try
        {
            await PrepareSolarSystemAsync(solarSystemId, cancellationToken);
        }
        catch (SimUnavailableException)
        {
            return "Space is not available right now. Try again in a moment.";
        }
        if (!wasInSpace && operationId is not null)
        {
            await SyncBuffsAsync(snapshot.World, snapshot.Ship.Id, cancellationToken);
            var shipSpec = await PilotShipSpecAsync(snapshot, cancellationToken);
            var enter = new SimEnter(sessionId, SimSceneKey.SolarSystem(solarSystemId), position is null ? EnterHow.Anchor : EnterHow.InSpace,
                0, shipSpec, position?.ToArray(), direction?.ToArray());
            var pending = new PendingDockedEntry(normalizedOperation, session, characterId, enter, previousStationId, previousStructureId);
            if (!_pendingDockedEntries.TryAdd(sessionId, pending)) return "A space relocation is still being resolved.";
            return await FinishDockedPublicEntryAsync(pending, cancellationToken);
        }
        if (wasInSpace && pilot!.LastPublicEntry is { } lastEntry && lastEntry.OperationId == normalizedOperation)
        {
            if (pilot.ShipId != lastEntry.Enter.Ship.ShipId || pilot.SimulationScene != lastEntry.Enter.Scene || lastEntry.Enter.Scene.LocationId != solarSystemId ||
                !(lastEntry.Enter.Position is null ? position is null : position is not null && lastEntry.Enter.Position.SequenceEqual(position)) ||
                !(lastEntry.Enter.Direction is null ? direction is null : direction is not null && lastEntry.Enter.Direction.SequenceEqual(direction)))
                return "The relocation operation does not match its previous destination.";
            try
            {
                var replay = await _sim.EnterPublicParticipantInOrderAsync(new SimEnterPublicParticipant(SimClient.NextRequestId(), normalizedOperation, lastEntry.Enter), _ => { }, cancellationToken);
                return replay.Error is null ? null : "Space is not available right now. Try again in a moment.";
            }
            catch (SimUnavailableException) { return "Space is not available right now. Try again in a moment."; }
        }
        if (wasInSpace && pilot!.PendingPublicMove is { } unresolved && unresolved.OperationId != normalizedOperation)
            return "A different space relocation is still being resolved.";
        if (wasInSpace && pilot!.LastPublicMove is { } previous && previous.OperationId == normalizedOperation)
        {
            var destination = SimSceneKey.SolarSystem(solarSystemId);
            if (previous.ShipId != pilot.ShipId || previous.Destination != destination || pilot.SimulationScene != destination ||
                !(previous.Position is null ? position is null : position is not null && previous.Position.SequenceEqual(position)) ||
                !(previous.Direction is null ? direction is null : direction is not null && previous.Direction.SequenceEqual(direction)))
                return "The relocation operation does not match its previous destination.";
            var replay = new SimMovePublicParticipant(SimClient.NextRequestId(), normalizedOperation, sessionId, pilot.ShipId,
                previous.Source, previous.Destination, previous.Position is null, previous.Position ?? [], previous.Direction ?? []);
            try
            {
                var replayed = await _sim.MovePublicParticipantInOrderAsync(replay, _ => { }, cancellationToken);
                if (replayed.Error is not null) return "Space is not available right now. Try again in a moment.";
                if (pilot.PendingPublicMove is not null)
                {
                    if (!await SaveRelocatedConditionAsync(session, characterId, pilot.ShipId, solarSystemId, normalizedOperation, cancellationToken))
                        return "The relocated ship condition could not be saved. Try again in a moment.";
                    await AnnounceSpaceRelocationAsync(session, snapshot.Ship, previous.Source.LocationId, place);
                    SystemEntered?.Invoke(solarSystemId);
                    if (previous.Source != previous.Destination)
                        await ReplayProbesAsync(session);
                }
                return null;
            }
            catch (SimUnavailableException) { return "Space is not available right now. Try again in a moment."; }
        }

        if (wasInSpace)
        {
            var destination = SimSceneKey.SolarSystem(solarSystemId);
            if (pilot!.PendingPublicMove is { } pending)
            {
                if (pending.OperationId != normalizedOperation || pending.ShipId != pilot.ShipId || pending.Destination != destination ||
                    !(pending.Position is null ? position is null : position is not null && pending.Position.SequenceEqual(position)) ||
                    !(pending.Direction is null ? direction is null : direction is not null && pending.Direction.SequenceEqual(direction)))
                    return "A different space relocation is still being resolved.";
            }
            else
                pilot.PendingPublicMove = new PublicMoveReceipt(normalizedOperation, pilot.ShipId, pilot.SimulationScene, destination,
                    position?.ToArray(), direction?.ToArray());
        }
        SpaceMove moved;
        if (persistedMove is { } recorded)
        {
            if (!wasInSpace || recorded.Ship.Id != snapshot.Ship.Id || recorded.Ship.LocationId != solarSystemId ||
                recorded.PreviousLocationId != previousSystemId)
            {
                if (wasInSpace) pilot!.PendingPublicMove = null;
                return "The persisted space move no longer matches the pilot.";
            }
            moved = recorded;
        }
        else
        {
            var relocation = await _ships.RelocateAsync(characterId, solarSystemId, place.ConstellationId, place.RegionId, cancellationToken);
            if (relocation.Moved is not { } newlyMoved)
            {
                if (wasInSpace) pilot!.PendingPublicMove = null;
                return relocation.Refusal == "NO_SHIP" ? "Active ship not found for this character." : "Solar-system jump failed.";
            }
            moved = newlyMoved;
        }

        await SyncBuffsAsync(snapshot.World, snapshot.Ship.Id, cancellationToken);
        var spec = await PilotShipSpecAsync(snapshot, cancellationToken);
        if (wasInSpace)
        {
            await CancelShipSelfDestructAsync(pilot!.ShipId, cancellationToken);
            EndTetherPilot(pilot);
            await CancelRepairsAsync(pilot, cancellationToken);
            await _charges.CloseAsync(sessionId);
            var destination = SimSceneKey.SolarSystem(solarSystemId);
            var request = new SimMovePublicParticipant(SimClient.NextRequestId(), normalizedOperation,
                sessionId, pilot.ShipId, pilot.SimulationScene, destination, position is null,
                position?.ToArray() ?? [], direction?.ToArray() ?? []);
            SimMovePublicParticipantReply answer;
            try
            {
                answer = await _sim.MovePublicParticipantInOrderAsync(request, result =>
                {
                    if (result.Error is not null) return;
                    pilot.LastPublicMove = new PublicMoveReceipt(normalizedOperation, pilot.ShipId, request.Source, destination,
                        position?.ToArray(), direction?.ToArray());
                    pilot.SimulationScene = destination;
                    pilot.SolarSystemId = solarSystemId;
                    _warping.TryRemove(sessionId, out _);
                }, cancellationToken);
            }
            catch (SimUnavailableException error)
            {
                _log?.Invoke($"the relocation of character {characterId} is pending: {error.Message}");
                return "Space is not available right now. Try again in a moment.";
            }
            if (answer.Error is not null)
            {
                _log?.Invoke($"the relocation of character {characterId} was refused: {answer.Error}");
                if (answer.Error is "PUBLIC_MOVE_IN_TRANSITION" or "ABYSSAL_PARTICIPANT_IN_TRANSITION" && persistedMove is null &&
                    moved.PreviousFlag == moved.Ship.Flag)
                {
                    // The simulator refused the move before changing the live pilot: a ship already saved in the other system goes back.
                    if (moved.PreviousLocationId != moved.Ship.LocationId &&
                        (_systems.Get(previousSystemId) is not { } source ||
                         (await _ships.RelocateAsync(characterId, previousSystemId, source.ConstellationId, source.RegionId, CancellationToken.None)).Moved is null))
                        return "Space is not available right now. Try again in a moment.";
                    pilot.PendingPublicMove = null;
                    return "Wait for the current ship movement to finish before relocating.";
                }
                return "Space is not available right now. Try again in a moment.";
            }
            if (!await SaveRelocatedConditionAsync(session, characterId, pilot.ShipId, solarSystemId, normalizedOperation, cancellationToken))
                return "The relocated ship condition could not be saved. Try again in a moment.";
            await AnnounceSpaceRelocationAsync(session, moved.Ship, previousSystemId, place);
            SystemEntered?.Invoke(solarSystemId);
            if (previousSystemId != solarSystemId)
                await ReplayProbesAsync(session);
            return null;
        }

        var spaceEnter = new SimEnter(sessionId, SimSceneKey.SolarSystem(solarSystemId), position is null ? EnterHow.Anchor : EnterHow.InSpace,
            0, spec, position, direction);
        var origin = snapshot.Character;
        (int SolarSystemId, int ConstellationId, int RegionId)? RecoveryPlace(long stationId) =>
            settlement is not null && stationId == origin.StationId
                ? (origin.SolarSystemId, origin.ConstellationId, origin.RegionId)
                : PlaceOfStation(stationId);
        string? refusal;
        string? settlementRefusal = null;
        Exception? settlementError = null;
        var attachedInHandoff = false;
        List<Func<CancellationToken, ValueTask>> entryReleases = [];

        void AttachEnteredShip()
        {
            TellEnteredBuffs(sessionId, snapshot.Ship.Id, _nowUnixMs());
            _pilots[sessionId] = new Pilot(session, characterId, moved.Ship.Id, moved.Ship.TypeId, solarSystemId, FileTimeNow());
            WatchPilotSession(session);
            entryReleases = AnnounceDockedRelocation(session, moved, place, previousStationId, previousStructureId);
        }

        try
        {
            if (settlement is null)
            {
                refusal = await _sim.EnterAsync(spaceEnter, cancellationToken);
            }
            else
            {
                var request = new SimEnterPublicParticipant(SimClient.NextRequestId(), normalizedOperation, spaceEnter);
                var answer = await _sim.EnterPublicParticipantInOrderAwaitingAsync(request, async result =>
                {
                    if (result.Error is not null)
                        return;
                    try
                    {
                        settlementRefusal = await settlement(cancellationToken);
                    }
                    catch (Exception error)
                    {
                        settlementError = error;
                        return;
                    }
                    if (settlementRefusal is null)
                    {
                        // The capsule entered with the departing body's dogma. Replace it before publishing the
                        // space session, so a command sent after that notification sees the arriving body's attributes.
                        try
                        {
                            var arrived = await _ships.LoadAfterTrainingSettledAsync(characterId, CancellationToken.None);
                            if (arrived is null || arrived.Ship.Id != moved.Ship.Id)
                                throw new InvalidOperationException("The committed clone jump capsule could not be loaded.");
                            await SyncBuffsAsync(arrived.World, arrived.Ship.Id, CancellationToken.None);
                            _sim.ShipChanged(sessionId, SimShips.Of(arrived, _statics, spec.SecurityStatus, warFactionId: spec.WarFactionId));
                        }
                        catch (Exception error)
                        {
                            // Settlement committed. Keep its destination in storage and discard the stale simulator pilot.
                            if (_sim.IsConnected)
                                _sim.Leave(sessionId, LeaveWhy.Jumped);
                            throw new InvalidOperationException("The clone jump committed but its destination could not be opened.", error);
                        }
                        AttachEnteredShip();
                        attachedInHandoff = true;
                    }
                }, cancellationToken);
                refusal = answer.Error;
            }
        }
        catch (SimUnavailableException error)
        {
            refusal = error.Message;
        }

        if (refusal is null && (settlementRefusal is not null || settlementError is not null))
        {
            _sim.Leave(sessionId, LeaveWhy.Jumped);
            if (!await _ships.RecoverFromSpaceAsync(characterId, RecoveryPlace, CancellationToken.None))
                throw new InvalidOperationException("A refused ship clone jump could not recover its capsule to the origin station.", settlementError);
            if (settlementError is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(settlementError).Throw();
            return settlementRefusal;
        }
        if (refusal is not null)
        {
            _log?.Invoke($"the relocation of character {characterId} to system {solarSystemId} was refused by the simulation: {refusal}");
            // the ship is not in any scene: it is recovered to the station its character last was at, as a ship the simulation loses is
            if (!await _ships.RecoverFromSpaceAsync(characterId, RecoveryPlace, CancellationToken.None))
                throw new InvalidOperationException("The capsule could not be recovered to the origin station after a refused relocation.");
            return "Space is not available right now. Try again in a moment.";
        }

        if (!attachedInHandoff)
            AttachEnteredShip();
        // the objects bound to the old place let go, as a jump's arrival lets them go (the client binds the new ballpark)
        await CompleteBoundObjectReleasesAsync(entryReleases, cancellationToken);
        SystemEntered?.Invoke(solarSystemId);
        await ReplayProbesAsync(session);
        _transitions.StartSessionChange(sessionId);
        await RefreshTetherPolicyAsync(session, cancellationToken);
        return null;
    }

    private async Task<string?> FinishDockedPublicEntryAsync(PendingDockedEntry pending, CancellationToken cancellationToken)
    {
        var session = pending.Session;
        var id = (ulong)session.SessionId;
        var solarSystemId = pending.Enter.Scene.LocationId;
        if (_systems.Get(solarSystemId) is not { } place) return "Solar system not found.";
        try
        {
            await PrepareSolarSystemAsync(solarSystemId, cancellationToken);
        }
        catch (SimUnavailableException)
        {
            return "Space is not available right now. Try again in a moment.";
        }
        if (pending.Moved is null)
        {
            var relocation = await _ships.RelocateAsync(pending.CharacterId, solarSystemId, place.ConstellationId, place.RegionId, cancellationToken);
            if (relocation.Moved is not { } moved)
            {
                _pendingDockedEntries.TryRemove(id, out _);
                return "Solar-system jump failed.";
            }
            if (moved.Ship.Id != pending.Enter.Ship.ShipId) return "The active ship changed during relocation.";
            pending.Moved = moved;
        }
        var request = new SimEnterPublicParticipant(SimClient.NextRequestId(), pending.OperationId, pending.Enter);
        SimEnterPublicParticipantReply answer;
        try
        {
            answer = await _sim.EnterPublicParticipantInOrderAsync(request, result =>
            {
                if (result.Error is not null || pending.Attached) return;
                var moved = pending.Moved!;
                var pilot = new Pilot(session, pending.CharacterId, moved.Ship.Id, moved.Ship.TypeId, solarSystemId, FileTimeNow());
                pilot.LastPublicEntry = pending;
                pilot.PendingPublicMove = new PublicMoveReceipt(pending.OperationId, moved.Ship.Id, pending.Enter.Scene, pending.Enter.Scene,
                    pending.Enter.Position?.ToArray(), pending.Enter.Direction?.ToArray());
                _pilots[id] = pilot;
                pending.Attached = true;
                WatchPilotSession(session);
                TellEnteredBuffs(id, moved.Ship.Id, _nowUnixMs());
            }, cancellationToken);
        }
        catch (SimUnavailableException) { return "Space is not available right now. Try again in a moment."; }
        if (answer.Error is not null) return "Space is not available right now. Try again in a moment.";
        if (!_pilots.TryGetValue(id, out var attached) || attached.ShipId != pending.Enter.Ship.ShipId ||
            !await SaveRelocatedConditionAsync(session, pending.CharacterId, attached.ShipId, solarSystemId, pending.OperationId, cancellationToken))
            return "The relocated ship condition could not be saved. Try again in a moment.";
        _pendingDockedEntries.TryRemove(id, out _);
        var releases = AnnounceDockedRelocation(session, pending.Moved!, place, pending.PreviousStationId, pending.PreviousStructureId);
        await CompleteBoundObjectReleasesAsync(releases, CancellationToken.None);
        SystemEntered?.Invoke(solarSystemId);
        await ReplayProbesAsync(session);
        _transitions.StartSessionChange(id);
        await RefreshTetherPolicyAsync(session, cancellationToken);
        return null;
    }

    // The client replaces its location monikers on the session change. It can still call already-held
    // Dogma, inventory and entity objects during that transition, so release only the ship and ballpark.
    private List<Func<CancellationToken, ValueTask>> DetachRelocationBindings(ClientSession session) =>
        DetachBoundObjects(session, oid => Registry?.Lookup(oid, session) is ShipService or BeyonceService);

    private List<Func<CancellationToken, ValueTask>> AnnounceDockedRelocation(ClientSession session, SpaceMove moved,
        SolarSystemInfo destination, long previousStationId, long previousStructureId, bool keepStructureBallpark = false)
    {
        var type = _statics.Type(moved.Ship.TypeId);
        var row = InventoryWire.PackedRow(ShipRow(moved.Ship, type),
            new PyStr(previousStructureId > 0 ? "UndockingStructure:" : $"Undocking:{previousStationId}"));
        session.SendNotification("OnItemsChanged", "charid", new PyList([row]), ChangedFrom(moved), None);
        var releases = keepStructureBallpark
            ? DetachLocationBindings(session, moved.Ship.Id, destination.Id)
            : DetachRelocationBindings(session);
        var system = new PyInt(destination.Id);
        session.Set("stationid2", None);
        (string Name, PyValue Value)[] attributes =
        [
            ("stationid", None), ("structureid", None), ("solarsystemid", system),
            ("solarsystemid2", system), ("constellationid", new PyInt(destination.ConstellationId)),
            ("regionid", new PyInt(destination.RegionId)), ("locationid", system),
        ];
        if (keepStructureBallpark && session.GetInt("shipid") != moved.Ship.Id)
            attributes = [.. attributes, ("shipid", InventoryWire.Id(moved.Ship.Id)),
                ("shipTypeID", new PyInt(moved.Ship.TypeId)), ("shipName", new PyStr(moved.Ship.CustomName ?? type?.Name ?? "Ship"))];
        session.Change(attributes);
        DockedLocationChanged?.Invoke(session, previousStationId, previousStructureId);
        return releases;
    }

    private async Task AnnounceSpaceRelocationAsync(ClientSession session, Item ship, int origin, SolarSystemInfo destination)
    {
        var clientSystem = session.GetInt("solarsystemid");
        if (origin == destination.Id && clientSystem == destination.Id)
            return;
        var previousLocation = clientSystem ?? origin;
        var type = _statics.Type(ship.TypeId);
        var row = InventoryWire.PackedRow(ShipRow(ship, type), new PyStr($"Undocking:{previousLocation}"));
        session.SendNotification("OnItemChange", "clientID", row,
            new PyDict([new(new PyInt(3), InventoryWire.Id(previousLocation))]), None);
        var releases = DetachRelocationBindings(session);
        // Publish only after settlement: the client's immediate MachoBindObject must find an active destination pilot.
        var system = new PyInt(destination.Id);
        session.Change(("solarsystemid", system), ("solarsystemid2", system), ("constellationid", new PyInt(destination.ConstellationId)),
            ("regionid", new PyInt(destination.RegionId)), ("locationid", system));
        await CompleteBoundObjectReleasesAsync(releases, CancellationToken.None);
    }

    private async Task<bool> SaveRelocatedConditionAsync(ClientSession session, long characterId, long shipId, int solarSystemId, string operationId, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot) || !ReferenceEquals(pilot.Session, session) ||
            pilot.ShipId != shipId || pilot.SolarSystemId != solarSystemId || pilot.PendingPublicMove?.OperationId != operationId)
            return false;
        var revision = await _ships.ShipConditionRevisionAsync(shipId, cancellationToken);
        var reply = await _sim.CommandAsync(id, SimCommands.GetCondition, [], cancellationToken);
        if (!reply.Accepted || reply.Condition is not { } condition ||
            pilot.PendingPublicMove?.OperationId != operationId || pilot.ShipId != shipId || pilot.SolarSystemId != solarSystemId)
            return false;
        if (!await _ships.TrySaveSpaceConditionAsync(characterId, shipId, solarSystemId, revision,
            new ShipCondition(condition.Damage, condition.Charge, condition.ShieldCharge, condition.ArmorDamage, false), cancellationToken))
            return false;
        pilot.PendingPublicMove = null;
        return true;
    }

    /// <summary>
    /// Where a connected pilot is, exactly (<c>/tr</c>): the place of its ship in space, or only its system (a null place) when it is docked; null when it is
    /// in no system.
    /// </summary>
    public async Task<(int SolarSystemId, IReadOnlyList<double>? Position)?> PilotPlaceAsync(ClientSession target, CancellationToken cancellationToken)
    {
        if (IsInSpace(target) && ShipIdOf(target) is { } shipId && await ScenePositionOfAsync(target, shipId, cancellationToken) is { } at)
        {
            return (at.SolarSystemId, new double[] { at.X, at.Y, at.Z });
        }
        if (target.GetInt("solarsystemid2") is { } system and > 0)
        {
            return ((int)system, null);
        }
        return null;
    }

    /// <summary>
    /// Where an item of the pilot's solar system is (<c>/warpto</c>): the simulation's position of a celestial or of a pilot's ship. Null when the pilot is in no
    /// system or the simulation does not know the item there.
    /// </summary>
    public async Task<(int SolarSystemId, IReadOnlyList<double> Position)?> ItemPlaceAsync(ClientSession caller, long itemId, CancellationToken cancellationToken)
    {
        if (SolarSystemOf(caller) is not { } system)
        {
            return null;
        }
        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)caller.SessionId, SimCommands.PositionOf, [itemId], cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"item position query of session {caller.SessionId}: {error.Message}");
            throw;
        }
        return reply.Accepted && reply.Position.Count >= 3 ? (system, new double[] { reply.Position[0], reply.Position[1], reply.Position[2] }) : null;
    }

    /// <summary>
    /// Where a game master goes to be with a connected pilot (<c>/tele</c>): <see cref="RelocationOffsetMeters"/> off the pilot's ship in space, facing it; a pilot
    /// that is docked is found at the anchor of its system. Null when the pilot is in no system.
    /// </summary>
    public async Task<(int SolarSystemId, IReadOnlyList<double>? Position, IReadOnlyList<double>? Direction)?> PilotDestinationAsync(ClientSession target, CancellationToken cancellationToken)
    {
        if (IsInSpace(target) && ShipIdOf(target) is { } shipId && await ScenePositionOfAsync(target, shipId, cancellationToken) is { } at)
        {
            return (at.SolarSystemId, [at.X + RelocationOffsetMeters, at.Y, at.Z], [-1d, 0d, 0d]);
        }
        if (target.GetInt("solarsystemid2") is { } system and > 0)
        {
            // the anchor: no place given, so the simulation puts the ship at the system's anchor
            IReadOnlyList<double>? noPlace = null;
            return ((int)system, noPlace, noPlace);
        }
        return null;
    }
}
