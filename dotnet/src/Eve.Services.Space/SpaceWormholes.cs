using System.Collections.Concurrent;
using Eve.Crimewatch;
using Eve.Events;
using Eve.Inventory;
using Eve.Scheduler;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Macho;
using Eve.Marshal;
using Eve.Npc;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;
using Eve.Services.Space.Pochven;
using Eve.Universe;
using ModuleAttributes = Eve.Services.Space.Effects.ModuleAttributes;
using Eve.Wormholes;

namespace Eve.Services.Space;

/// <summary>
/// starts or a ship arrives in it, publishes the opening and collapse of a connection, and runs a pilot's jump through a wormhole end: the mass
/// of the ship is checked and taken from the wormhole (<see cref="WormholeWorld.TransitAsync"/>), and the simulation takes the jump as it takes a stargate's.
/// </summary>
public sealed partial class SpaceSessions
{

    public Func<int, IReadOnlyList<Eve.Dogma.EffectDef>>? SystemEnvironment { get; set; }

    private readonly ConcurrentDictionary<int, double> _incursionPenalties = new();

    public bool SetIncursionPenalty(int system, double penalty)
    {
        var previous = _incursionPenalties.GetValueOrDefault(system);
        if (penalty > 0)
            _incursionPenalties[system] = penalty;
        else
            _incursionPenalties.TryRemove(system, out _);
        return previous != penalty;
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClientSession, AdvertisedEnvironment> _advertisedEnvironments = new();

    private sealed class AdvertisedEnvironment
    {
        public long CharacterId { get; set; }
        public (int Effect, long Source, int Type)[] Effects { get; set; } = [];
    }

    private void TellSystemEnvironment(Pilot pilot, IEnumerable<int> beaconTypes, bool start = true)
    {
        var system = pilot.SimulationScene.LocationId;
        var next = beaconTypes.Distinct().Order().SelectMany(typeId =>
            (_statics.Type(typeId)?.EffectIds ?? []).Distinct().Order().Select(effectId =>
                (Effect: effectId, Source: ((long)system << 32) | (uint)typeId, Type: typeId))).ToArray();
        var advertised = _advertisedEnvironments.GetValue(pilot.Session, static _ => new AdvertisedEnvironment());
        lock (advertised)
        {
            if (_pilots.GetValueOrDefault((ulong)pilot.Session.SessionId) != pilot || pilot.SimulationScene.LocationId != system)
                return;
            if (advertised.CharacterId != pilot.CharacterId)
            {
                advertised.CharacterId = pilot.CharacterId;
                advertised.Effects = [];
            }
            foreach (var old in advertised.Effects.Except(next))
                Send("OnSystemWideEffectStop", old);
            if (start)
            {
                foreach (var effect in next.Except(advertised.Effects))
                    Send("OnSystemWideEffectStart", effect);
                advertised.Effects = next;
            }
            else
            {
                advertised.Effects = advertised.Effects.Intersect(next).ToArray();
            }
        }

        void Send(string name, (int Effect, long Source, int Type) effect) =>
            pilot.Session.SendNotification(name, "charid", new PyInt(effect.Effect), InventoryWire.Id(effect.Source), new PyInt(effect.Type));
    }

    /// <summary>The environment effects of the system the ship is in, from the pilot that flies it (no pilot, no environment).</summary>
    private IReadOnlyList<Eve.Dogma.EffectDef> EnvironmentOf(long shipId)
    {
        var flown = _pilots.Values.FirstOrDefault(pilot => pilot.ShipId == shipId);
        var offline = _abyssalOfflineResidents.GetValueOrDefault(shipId);
        var scene = flown?.SimulationScene ?? offline?.Scene;
        if (scene is null) return [];
        if (scene.Value.InstanceId > 0)
        {
            var contentId = flown?.AbyssalContentId ?? offline?.ContentId;
            var weather = _abyssalEnvironmentByScene.TryGetValue(scene.Value, out var effects)
                ? effects : contentId is not null ? AbyssalEnvironmentEffects?.Invoke(contentId, scene.Value.LocationId) ?? [] : [];
            return [.. weather, .. LocalAbyssalEffects(scene.Value, shipId)];
        }
        var system = scene.Value.LocationId;
        var environment = SystemEnvironment?.Invoke(system) ?? [];
        return _homefrontFields.TryGetValue(system, out var field) && field.Ships.Contains(shipId)
            ? [.. environment, .. field.Effects] : environment;
    }

    /// <summary>
    /// The ship is given to the simulation again after it changes system: its buffs are synced to the system it is in now (the environment of its
    /// wormhole), and the simulation flies it with the ship's attributes from then on (its spec is kept from when it entered).
    /// </summary>
    private async Task RefreshEnvironmentAsync(ClientSession session, long characterId, long shipId, int? previousSystem = null, bool force = true)
    {
        try
        {
            var sessionId = (ulong)session.SessionId;
            if (_pilots.TryGetValue(sessionId, out var pilot) && pilot.CharacterId == characterId && pilot.ShipId == shipId)
            {
                var scene = pilot.SimulationScene;
                if (scene.InstanceId == 0 && RefreshIncursionAsync is { } refresh)
                {
                    try { await refresh(scene.LocationId, CancellationToken.None); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        _log?.Invoke($"incursion effects for system {scene.LocationId} will retry on the next refresh: {error.Message}");
                    }
                }
                if (_pilots.GetValueOrDefault(sessionId) != pilot || pilot.SimulationScene != scene) return;

                var advertised = _advertisedEnvironments.TryGetValue(session, out var known)
                    && known.CharacterId == characterId && known.Effects.Length > 0;
                if (force || advertised || EnvironmentOf(shipId).Count > 0 || _incursionPenalties.ContainsKey(scene.LocationId)
                    || previousSystem is { } origin && _incursionPenalties.ContainsKey(origin))
                    await RefreshDogmaAsync(sessionId, pilot, CancellationToken.None, RefreshKind.Buffs, systemArrival: true);
                else if (NotifyIncursionEntryAsync is { } notify)
                    await notify(session, characterId, CancellationToken.None);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the environment of ship {shipId} could not be given to the simulation: {error.Message}");
        }
    }

    public IReadOnlyList<(ulong SessionId, long ShipId)> PilotsForSystemEnvironment(IReadOnlySet<int> systems) =>
        [.. _pilots.Values.Where(pilot => pilot.SimulationScene.InstanceId == 0 && systems.Contains(pilot.SimulationScene.LocationId))
            .Select(pilot => ((ulong)pilot.Session.SessionId, pilot.ShipId))];

    public async Task RefreshSystemEnvironmentAsync(ulong sessionId, long shipId, CancellationToken cancellationToken)
    {
        if (!_pilots.TryGetValue(sessionId, out var active) || active.ShipId != shipId ||
            active.SimulationScene.InstanceId != 0)
            return;
        if (!_sim.IsConnected)
            throw new SimUnavailableException("The simulation is disconnected during the system environment refresh.");
        await BuffedAsync(active.Session, cancellationToken);
    }

    /// <summary>The wormhole world, or null when the host has no client data for it (then no wormhole exists).</summary>
    public WormholeWorld? Wormholes { get; private set; }

    /// <summary>Connects the Host-owned world to the simulation, including the scheduler's retryable state-delivery path.</summary>
    public void BindWormholes(WormholeWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (ReferenceEquals(Wormholes, world))
            return;
        if (Wormholes is { } previous)
        {
            previous.Jobs.ReservationExpired -= ExpireJumpReservation;
            previous.Changed -= PublishWormholeChangeAsync;
            previous.StateChanged -= PublishWormholeStateChangeAsync;
            previous.SlimStateSyncRequested -= PublishWormholeStateChangeForRetryAsync;
        }
        Wormholes = world;
        world.Jobs.ReservationExpired += ExpireJumpReservation;
        world.Changed += PublishWormholeChangeAsync;
        world.StateChanged += PublishWormholeStateChangeAsync;
        world.SlimStateSyncRequested += PublishWormholeStateChangeForRetryAsync;
    }

    private readonly EntityGates _wormholeTransitGates = new();

    private sealed record WormholePassage(double MassKg, long StartedMs, string? RefundKey)
    {
        public int ArrivalClaimed;
    }

    private async Task<WormholePassage?> WormholePassageAsync(Pilot pilot, SimJumped arrival)
    {
        // The arrival may beat the command reply or timeout. Wait for the reservation transaction first.
        var gate = await _wormholeTransitGates.EnterAsync(arrival.FromGate / 2, CancellationToken.None);
        try
        {
            return pilot.WormholePassages?.GetValueOrDefault(arrival);
        }
        finally
        {
            gate.Dispose();
        }
    }

    /// <summary>The wormhole scene and its state, serialized independently for each solar system.</summary>
    private sealed class WormholeSystemScene
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly HashSet<long> Placed = [];
        public bool Prepared;
    }

    private sealed class WormholeScenes
    {
        public readonly CancellationTokenSource Lost = new();
        public readonly ConcurrentDictionary<int, WormholeSystemScene> Systems = new();
    }

    private WormholeScenes _wormholeScenes = new();

    private void ForgetWormholeScenes() => Interlocked.Exchange(ref _wormholeScenes, new WormholeScenes()).Lost.Cancel();

    public static SimPlaceWormhole ToSim(WormholeEnd end) => new(end.BodyId, end.SolarSystemId, end.Name, end.TypeId, end.GroupId, end.Position, end.Radius,
        end.DestinationSystemId, end.DestinationEnd, end.DestinationClass, end.NebulaTypeId, end.AgeState, end.Size,
        end.MaxShipJumpMassCategory, end.DestinationPosition, end.DestinationRadius, end.MaxJumpMass);

    /// <summary>The local active mouth selected by the GM warp shortcut.</summary>
    public async Task<long?> WormholeEndForGmAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (Wormholes is not { } world || SolarSystemOf(session) is not { } systemId)
            return null;

        var ends = await world.EndsInSystemAsync(systemId, cancellationToken);
        return ends.Count == 0 ? null : ends.Min(end => end.BodyId);
    }

    /// <summary>Loads the active ends once before the system is used on this simulation link.</summary>
    internal async Task PlaceWormholeEndsAsync(int systemId, CancellationToken cancellationToken)
    {
        if (Wormholes is not { } world)
            return;
        var scenes = Volatile.Read(ref _wormholeScenes);
        var scene = scenes.Systems.GetOrAdd(systemId, static _ => new WormholeSystemScene());
        using var link = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scenes.Lost.Token);
        var gateHeld = false;
        try
        {
            await scene.Gate.WaitAsync(link.Token);
            gateHeld = true;
            if (!_sim.IsConnected)
                throw new SimUnavailableException("the simulation disconnected while preparing wormholes");
            if (scene.Prepared)
                return;
            var ends = await world.EndsInSystemAsync(systemId, link.Token);
            foreach (var end in ends)
                if (!await QueueWormholeEndAsync(scene, end, link.Token))
                    throw new SimUnavailableException("the simulation disconnected while preparing wormholes");
            scene.Prepared = true;
        }
        catch (OperationCanceledException) when (scenes.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new SimUnavailableException("the simulation disconnected while preparing wormholes");
        }
        finally
        {
            if (gateHeld)
                scene.Gate.Release();
        }
    }

    private async Task<bool> QueueWormholeEndAsync(WormholeSystemScene scene, WormholeEnd end, CancellationToken cancellationToken)
    {
        if (scene.Placed.Contains(end.BodyId))
            return true;
        if (!await _sim.QueueOneWayAsync(ToSim(end), cancellationToken))
            return false;
        scene.Placed.Add(end.BodyId);
        return true;
    }

    /// <summary>Updates prepared scenes; systems first visited later load the current ends from the store.</summary>
    private async Task PublishWormholeChangeAsync(WormholeChange change, CancellationToken cancellationToken)
    {
        if (!_sim.IsConnected || Wormholes is not { } world)
            return;
        var scenes = Volatile.Read(ref _wormholeScenes);
        using var link = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scenes.Lost.Token);
        var stored = change.Opened ?? change.Collapsed;
        if (stored is null)
            return;
        List<(int SystemId, WormholeSystemScene Scene)> systemScenes = [];
        try
        {
            systemScenes = await AcquireWormholeSystemScenesAsync(scenes, [stored.SourceSystemId, stored.DestinationSystemId], link.Token);
            if (change.Opened is not null)
            {
                var sourceScene = scenes.Systems[stored.SourceSystemId];
                var destinationScene = scenes.Systems[stored.DestinationSystemId];
                if (!sourceScene.Prepared && !destinationScene.Prepared)
                    return;
                var ends = await world.EndsForConnectionAsync(change.ConnectionId, link.Token);
                foreach (var end in ends)
                {
                    var scene = scenes.Systems.GetOrAdd(end.SolarSystemId, static _ => new WormholeSystemScene());
                    if (scene.Prepared && !await QueueWormholeEndAsync(scene, end, link.Token))
                        return;
                }
            }
            else
            {
                var near = change.ConnectionId * 2;
                var sourceScene = scenes.Systems[stored.SourceSystemId];
                var destinationScene = scenes.Systems[stored.DestinationSystemId];
                if (!sourceScene.Placed.Contains(near) && !destinationScene.Placed.Contains(near + 1))
                    return;
                if (!await _sim.QueueOneWayAsync(new SimRemoveWormhole(near), link.Token))
                    return;
                sourceScene.Placed.Remove(near);
                if (await _sim.QueueOneWayAsync(new SimRemoveWormhole(near + 1), link.Token))
                    destinationScene.Placed.Remove(near + 1);
            }
        }
        catch (OperationCanceledException) when (scenes.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The next link starts with empty scenes.
        }
        finally { ReleaseWormholeSystemScenes(systemScenes); }
    }

    /// <summary>Publishes a committed age or mass-state change to the slim item of both active ends.</summary>
    public async Task PublishWormholeStateChangeAsync(long connectionId, CancellationToken cancellationToken = default)
    {
        if (_sim is null || Wormholes is not { } world)
            return;
        try
        {
            await ApplyWormholeStateChangeAsync(world, connectionId, waitForWrite: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the slim state of wormhole connection {connectionId} could not be sent to the simulation: {error.Message}");
        }
    }

    /// <summary>A durable state job uses this path so a failed DB read or simulation send reaches the Scheduler for retry.</summary>
    public Task PublishWormholeStateChangeForRetryAsync(long connectionId, CancellationToken cancellationToken = default) =>
        Wormholes is { } world ? ApplyWormholeStateChangeAsync(world, connectionId, waitForWrite: true, cancellationToken) : Task.CompletedTask;

    private async Task ApplyWormholeStateChangeAsync(WormholeWorld world, long connectionId, bool waitForWrite, CancellationToken cancellationToken)
    {
        var scenes = Volatile.Read(ref _wormholeScenes);
        using var link = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scenes.Lost.Token);
        List<(int SystemId, WormholeSystemScene Scene)> systemScenes = [];
        try
        {
            // Resolve the lock set, then reread after acquiring it so an older state cannot be sent after a newer update.
            var initialEnds = await world.EndsForConnectionAsync(connectionId, link.Token);
            if (initialEnds.Count == 0)
                return;
            systemScenes = await AcquireWormholeSystemScenesAsync(scenes, initialEnds.Select(end => end.SolarSystemId), link.Token);
            var ends = await world.EndsForConnectionAsync(connectionId, link.Token);
            foreach (var end in ends)
            {
                var age = new SimSlimInt(end.AgeState);
                var size = new SimSlimReal(end.Size);
                if (waitForWrite)
                {
                    if (!await _sim.TrySetSlimFieldAsync(end.BodyId, "wormholeAge", age, link.Token).ConfigureAwait(false))
                        throw new SimUnavailableException($"the simulation link could not queue the wormholeAge update for end {end.BodyId}");
                    if (!await _sim.TrySetSlimFieldAsync(end.BodyId, "wormholeSize", size, link.Token).ConfigureAwait(false))
                        throw new SimUnavailableException($"the simulation link could not queue the wormholeSize update for end {end.BodyId}");
                }
                else if (!await _sim.QueueOneWayAsync(new SimSetSlimField(end.BodyId, "wormholeAge", age), link.Token) ||
                    !await _sim.QueueOneWayAsync(new SimSetSlimField(end.BodyId, "wormholeSize", size), link.Token))
                    return;
            }
        }
        catch (OperationCanceledException) when (scenes.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new SimUnavailableException("the simulation disconnected while updating wormholes");
        }
        finally { ReleaseWormholeSystemScenes(systemScenes); }
    }

    private static async Task<List<(int SystemId, WormholeSystemScene Scene)>> AcquireWormholeSystemScenesAsync(WormholeScenes scenes, IEnumerable<int> systemIds, CancellationToken cancellationToken)
    {
        var acquired = new List<(int SystemId, WormholeSystemScene Scene)>();
        try
        {
            // A stable order prevents deadlocks when a connection spans two systems.
            foreach (var systemId in systemIds.Distinct().Order())
            {
                var scene = scenes.Systems.GetOrAdd(systemId, static _ => new WormholeSystemScene());
                await scene.Gate.WaitAsync(cancellationToken);
                acquired.Add((systemId, scene));
            }
            return acquired;
        }
        catch
        {
            ReleaseWormholeSystemScenes(acquired);
            throw;
        }
    }

    private static void ReleaseWormholeSystemScenes(List<(int SystemId, WormholeSystemScene Scene)> scenes)
    {
        for (var index = scenes.Count - 1; index >= 0; index--)
            scenes[index].Scene.Gate.Release();
    }

    /// <summary>The polarization of an end for a character, or null when it has none (<c>GetWormholePolarization</c>).</summary>
    public async Task<WormholePolarization?> PolarizationOfAsync(long endId, long characterId, CancellationToken cancellationToken = default)
    {
        var now = _nowUnixMs();
        var until = Wormholes is { } world
            ? await world.PolarizedUntilAsync(endId, characterId, now, cancellationToken)
            : null;
        return until is > 0
            // the client's timer counts the end time down over this duration, so it is the whole polarization and not what is left of it
            ? new WormholePolarization(until.Value, (int)WormholeRules.Polarization.TotalSeconds)
            : null;
    }

    /// <summary>
    /// <c>wormholeMgr.WormholeJump(itemID)</c>: the pilot goes into the wormhole end it picked. The ship's mass is checked against the wormhole (refused
    /// over its individual limit) and taken from it when the simulation takes the jump; a wormhole that empties collapses behind the ship, and both its
    /// ends are taken out. The simulation takes the jump as it takes a stargate's (<see cref="JumpAsync"/>).
    /// Jumps through this connection are serialized until the accepted jump's mass debit and collapse state are committed.
    /// </summary>
    public async Task<PyValue> WormholeJumpAsync(ClientSession session, long endId, string? boundObjectId, CancellationToken cancellationToken)
    {
        RequirePublicMoveSettled(session);
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            throw JumpRefused("NOT_IN_SPACE");
        }
        // The menu calls wormholeMgr unbound. The reference answers with a live
        // space moniker, which is released when the destination session is published.
        if (boundObjectId is null)
        {
            var bound = session.BoundOids;
            boundObjectId = bound.LastOrDefault(oid => Registry?.Lookup(oid, session)?.Name == "ship")
                ?? bound.LastOrDefault(oid => Registry?.Lookup(oid, session)?.Name == "beyonce")
                ?? bound.LastOrDefault();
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
        var world = Wormholes ?? throw JumpRefused("STARGATE_NOT_FOUND");
        var end = await world.EndAsync(endId, cancellationToken);
        if (end is { } activeEnd)
        {
            try
            {
                await PrepareSolarSystemAsync(activeEnd.DestinationSystemId, cancellationToken);
            }
            catch (SimUnavailableException error)
            {
                _log?.Invoke($"wormhole jump of session {session.SessionId}: {error.Message}");
                throw JumpRefused("SCENE_NOT_FOUND");
            }
        }
        var connectionId = endId / 2;
        var transitGate = await _wormholeTransitGates.EnterAsync(connectionId, cancellationToken);
        // This gate avoids duplicate database work within one Host. AttemptJumpAsync also locks the connection row, which serializes other Hosts.
        try
        {
            var now = _nowUnixMs();
            var mass = await ShipMassAsync(pilot, cancellationToken);
            var arrival = end is null ? null : new SimJumped((ulong)session.SessionId, pilot.SolarSystemId, endId,
                end.DestinationSystemId, end.DestinationEnd);
            CommandReply? reply = null;
            var refundKey = Guid.NewGuid().ToString("N");
            WormholeJumpAttempt attempt;
            try
            {
                attempt = await world.AttemptJumpAsync(endId, pilot.SolarSystemId, pilot.CharacterId, mass, now, async token =>
                {
                    try
                    {
                        reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.Jump, [endId, 0], token);
                    }
                    catch (Exception error) when (arrival is not null && error is SimUnavailableException or OperationCanceledException)
                    {
                        // Only a matching arrival proves an unanswered command actually took this passage.
                        LazyInitializer.EnsureInitialized(ref pilot.WormholePassages).TryAdd(arrival, new(mass, now, null));
                        throw;
                    }
                    if (arrival is null || !reply.Accepted || reply.DestinationSystem != arrival.ToSystem)
                        return false;
                    LazyInitializer.EnsureInitialized(ref pilot.WormholePassages)[arrival] = new(mass, now, refundKey);
                    return true;
                }, cancellationToken, (refundKey, now + SpaceJumpDrive.SpoolGraceMs));
            }
            catch (SimUnavailableException error)
            {
                _log?.Invoke($"wormhole jump of session {session.SessionId}: {error.Message}");
                throw JumpRefused("SCENE_NOT_FOUND");
            }

            switch (attempt.Rejection)
            {
                case WormholeJumpRejection.Collapsed:
                case WormholeJumpRejection.Expired:
                    // No jump was accepted. The caller rolls back its session timer when the RPC throws.
                    throw MachoErrors.Notice("This wormhole has collapsed and can no longer be used.");
                case WormholeJumpRejection.Polarized:
                    throw MachoErrors.Notice("You are polarized to this wormhole: you cannot go into it from this side yet.");
                case WormholeJumpRejection.ShipTooMassive:
                    throw MachoErrors.Notice("Your ship is too large for this wormhole.");
                case WormholeJumpRejection.UnknownEnd:
                case WormholeJumpRejection.WrongSystem:
                    throw JumpRefused("STARGATE_NOT_FOUND");
                case WormholeJumpRejection.SimulationRefused:
                    _log?.Invoke($"wormhole jump of session {session.SessionId} through {endId} refused: {reply?.Reason}");
                    throw reply?.Reason switch
                    {
                        "DESTINATION_UNAVAILABLE" => MachoErrors.Notice("The wormhole's destination is unavailable. Please try again."),
                        "TOO_FAR_FROM_STARGATE" => MachoErrors.Notice("You are too far from the wormhole. Move to within 5,000 m to jump."),
                        "IN_WARP" => MachoErrors.Notice("The wormhole jump could not be completed. Please try again."),
                        _ => JumpRefused(string.IsNullOrWhiteSpace(reply?.Reason) ? "SCENE_NOT_FOUND" : reply.Reason),
                    };
            }

            var destination = reply?.DestinationSystem ?? throw JumpRefused("SCENE_NOT_FOUND");
            await CancelShipSelfDestructAsync(pilot.ShipId, cancellationToken);
            SendJumpQueueUpdate(session, pilot.CharacterId, destination);
            return Py.Tuple(boundObjectId is null ? None : new PyStr(boundObjectId), new PyLong(Py.FileTimeFromUnixMs(now + SessionChangeCooldownMs)));
        }
        finally
        {
            transitGate.Dispose();
        }
    }
}
