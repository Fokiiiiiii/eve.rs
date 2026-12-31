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

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    /// <summary>Told after a pilot has docked (the mission runtime's courier delivery); null when nothing listens.</summary>
    public Func<long, long, CancellationToken, Task>? PilotDocked { get; set; }
    public Func<long, CancellationToken, Task>? ApplyPendingCorporationRemoval { get; set; }

    public async Task<PyValue> DockAsync(ClientSession session, long stationId, CancellationToken cancellationToken)
    {
        RequirePublicMoveSettled(session);
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot))
        {
            return None;
        }
        if (_stations.Get(stationId) is null)
        {
            if (await IsStructureAsync(stationId, cancellationToken))
                await DockStructureAsync(session, stationId, pilot.ShipId, cancellationToken);
            return None;
        }
        // a ship that its buffs keep from docking (disallowDocking 2354 on the ship, a fleet grant of the invulnerability core); the wording is the module's (see below)
        if (await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.DisallowDocking, cancellationToken))
        {
            throw DockingRequestDenied("You cannot dock while a module that prevents docking is active.");
        }
        var policy = await MovementPolicyAsync(pilot, PolicyAction.Dock, cancellationToken);
        if (!policy.Allowed)
        {
            throw StationDockingPolicyRefused(policy);
        }
        return await RequestStationDockAsync(id, stationId, cancellationToken);
    }

    private static MachoWrappedException StationDockingPolicyRefused(PolicyDecision decision) => decision.BlockReason switch
    {
        PolicyBlockReason.WeaponsTimer => DockingRequestDenied("You cannot dock until your weapons timer expires."),
        PolicyBlockReason.CriminalTimer => DockingRequestDenied("You cannot dock while you are criminally flagged."),
        _ => MovementRefused(decision, "dock"),
    };

    internal async Task<PyValue> RequestStationDockAsync(ulong sessionId, long stationId, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await _sim.CommandAsync(sessionId, SimCommands.Dock, [stationId], cancellationToken);
            if (reply.Accepted)
            {
                return None;
            }
            if (reply.ApproachDistance is { } distance)
            {
                // the ship is on its way to the station; the client is told how far it was (the reference rounds half up)
                throw MachoErrors.ThrowUserError("DockingApproach", ("distance", new PyInt((long)Math.Max(0, Math.Floor(distance + 0.5)))));
            }

            if (reply.Reason == "DOCKING_DISALLOWED_BY_MODULE")
            {
                throw DockingRequestDenied("You cannot dock while a module that prevents docking is active.");
            }
            _log?.Invoke($"docking of session {sessionId} at {stationId} refused: {reply.Reason}");
            throw DockingRequestDenied(reply.Reason switch
            {
                "IMMOBILE" => "Your ship is immobilized.",
                "DOCKING_BLOCKED" => "Your ship is temporarily blocked from docking.",
                "DOCKING_DISRUPTED" => "Your ship's docking has been disrupted.",
                "JUMPING" => "You cannot dock during a jump.",
                "IN_WARP" => "You cannot dock while in warp.",
                "STATION_NOT_FOUND" => "The station is unavailable.",
                _ => "Unable to dock right now. Try again in a moment.",
            });
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"docking of session {sessionId}: {error.Message}");
            throw MachoErrors.Notice("Space is not available right now. Try again in a moment.");
        }
    }

    /// <summary>Called after the simulation accepts a character's warp command.</summary>
    public Func<long, CancellationToken, Task>? WarpAcceptedAsync { get; set; }

    /// <summary>
    /// <c>CmdWarpToStuff</c> to a body of the system: the answer is nothing whether the ship goes or not, and a warp that cannot be done is a message
    /// the client shows ("You cannot warp there right now."). A ship that is in warp already is told so and nothing else happens. The first movement
    /// the simulation accepts ends the undocking protection, and a warp is one.
    /// </summary>
    public async Task<PyValue> WarpAsync(ClientSession session, long targetId, double range, CancellationToken cancellationToken)
    {
        await TryWarpAsync(session, targetId, range, cancellationToken);
        return None;
    }

    internal async Task<PyValue> AutopilotWarpAsync(ClientSession session, long targetId, CancellationToken cancellationToken)
    {
        await WarpCommandAsync(session, SimCommands.WarpTo, [targetId, 10_000], $"to {targetId}", cancellationToken, targetId);
        return None;
    }

    public async Task<PyValue> WarpToPointAsync(
        ClientSession session,
        double x,
        double y,
        double z,
        double range,
        CancellationToken cancellationToken)
    {
        await TryWarpToPointAsync(session, x, y, z, range, cancellationToken);
        return None;
    }

    internal Task<bool> TryWarpAsync(ClientSession session, long targetId, double range, CancellationToken cancellationToken) =>
        WarpCommandAsync(session, SimCommands.WarpTo, [targetId, range], $"to {targetId}", cancellationToken);

    internal Task<bool> TryWarpToPointAsync(ClientSession session, double x, double y, double z, double range,
        CancellationToken cancellationToken) =>
        WarpCommandAsync(session, SimCommands.WarpToPoint, [x, y, z, range], "to coordinates", cancellationToken);

    internal Task<WarpCoordinates?> WarpFormationAnchorAsync(ClientSession session, CancellationToken cancellationToken) =>
        QueryPositionAsync(session, SimCommands.ResolveWarpTarget, [], cancellationToken);

    public Task<WarpCoordinates?> WarpTargetPointAsync(
        ClientSession session,
        long targetId,
        double range,
        CancellationToken cancellationToken) =>
        QueryPositionAsync(session, SimCommands.ResolveWarpTarget, [targetId, range], cancellationToken);

    /// <summary>The point <paramref name="distance"/> metres ahead of the pilot's ship along its heading, as the simulation has it (protocol 49).</summary>
    public Task<WarpCoordinates?> DropPointAsync(ClientSession session, double distance, CancellationToken cancellationToken) =>
        QueryPositionAsync(session, SimCommands.DropPoint, [distance], cancellationToken);

    /// <summary>Whether a candidate deployment point is within the checkpoint's 10,000 km asteroid exclusion radius.</summary>
    public async Task<bool> HasAsteroidWithinDistanceAsync(int solarSystemId, IReadOnlyList<double> position, double distanceMeters, CancellationToken cancellationToken = default)
    {
        if (_spaceItems is null)
        {
            throw new InvalidOperationException("space item storage is required for asteroid placement checks");
        }
        if (solarSystemId <= 0 || position.Count != 3 || position.Any(value => !double.IsFinite(value)) || !double.IsFinite(distanceMeters) || distanceMeters < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(position), "a solar system, finite 3D point and nonnegative finite radius are required");
        }

        var asteroidGroups = (await _statics.TypesInCategoryAsync("Asteroid", cancellationToken))
            .Select(type => type.GroupId)
            .ToHashSet();
        var radiusSquared = distanceMeters * distanceMeters;
        foreach (var item in await _spaceItems.InSystemAsync(solarSystemId, cancellationToken))
        {
            if (!asteroidGroups.Contains(item.GroupId) || item.Position.Count != 3)
            {
                continue;
            }
            var x = position[0] - item.Position[0];
            var y = position[1] - item.Position[1];
            var z = position[2] - item.Position[2];
            if (x * x + y * y + z * z <= radiusSquared)
            {
                return true;
            }
        }
        return false;
    }

    public Task<WarpCoordinates?> PositionOfAsync(
        ClientSession session,
        long targetId,
        CancellationToken cancellationToken) =>
        QueryPositionAsync(session, SimCommands.PositionOf, [targetId], cancellationToken);

    /// <summary>
    /// answers the pilot of a ship only and the return to the ship asks for the place later (<see cref="ScenePositionOfAsync"/>). Called while the session still pilots it.
    /// </summary>
    private async Task RecordBoardingPlaceAsync(ClientSession session, long shipId, CancellationToken cancellationToken)
    {
        if (_spaceItems is null || SolarSystemOf(session) is not { } system ||
            await PositionOfAsync(session, shipId, cancellationToken) is not { } at || at.SolarSystemId != system)
        {
            return;
        }
        var existing = await _spaceItems.GetAsync(shipId, cancellationToken);
        await _spaceItems.SaveAsync(new SpaceItem(
            shipId, system, [at.X, at.Y, at.Z], at.Direction ?? [1d, 0d, 0d], at.Radius ?? existing?.Radius ?? 0, existing?.GroupId ?? 0, 0,
            session.CharacterId ?? 0, session.GetInt("corpid") ?? 0, session.GetInt("allianceid") ?? 0, 0, long.MaxValue,
            Kind: SpaceItemKind.ActiveShip), cancellationToken);
    }

    /// <summary>
    /// Where a ship of the scene is, asked by a session that may no longer pilot it: a structure observer's own ship, boarded from space, stays in the scene
    /// </summary>
    public async Task<WarpCoordinates?> ScenePositionOfAsync(ClientSession session, long shipId, CancellationToken cancellationToken)
    {
        if (SolarSystemOf(session) is not { } system)
        {
            return null;
        }
        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.PositionOf, [shipId], cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"position query of session {session.SessionId}: {error.Message}");
            throw;
        }
        if (reply.Accepted && reply.Position.Count >= 3)
        {
            return new WarpCoordinates(system, reply.Position[0], reply.Position[1], reply.Position[2])
            {
                Direction = reply.Direction.Count >= 3 ? reply.Direction : null,
                Radius = reply.Radius,
            };
        }
        // the simulation answers the pilot of a ship only: a boarded ship is put where its saved place is (the place its pilot left it at)
        return _spaceItems is null || await _spaceItems.GetAsync(shipId, cancellationToken) is not { } saved || saved.SolarSystemId != system || saved.Position.Count < 3
            ? null
            : new WarpCoordinates(system, saved.Position[0], saved.Position[1], saved.Position[2])
            {
                Direction = saved.Direction.Count >= 3 ? saved.Direction : null,
                Radius = saved.Radius,
            };
    }

    private async Task<WarpCoordinates?> QueryPositionAsync(
        ClientSession session,
        byte command,
        double[] args,
        CancellationToken cancellationToken)
    {
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            return null;
        }
        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)session.SessionId, command, args, cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"position query of session {session.SessionId}: {error.Message}");
            throw;
        }
        return reply.Accepted && reply.Position.Count >= 3
            ? new WarpCoordinates(pilot.SolarSystemId, reply.Position[0], reply.Position[1], reply.Position[2])
            {
                Direction = reply.Direction.Count >= 3 ? reply.Direction : null,
                Radius = reply.Radius,
            }
            : null;
    }

    private async Task<bool> WarpCommandAsync(
        ClientSession session,
        byte command,
        double[] args,
        string destination,
        CancellationToken cancellationToken,
        long? autopilotTargetId = null)
    {
        RequirePublicMoveSettled(session);
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            return false;
        }
        if (DeclineAcademyAction(pilot.CharacterId, pilot.TypeId, AcademyDecline.Warp, pilot.SolarSystemId))
            return false;
        if (TournamentRestricted?.Invoke(pilot.CharacterId, TournamentRestriction.Warp) == true)
            throw MachoErrors.Notice("Warping is restricted by the tournament referee.");
        if (pilot.SimulationScene.InstanceId > 0) throw MachoErrors.Notice(AbyssalWarpBlockedMessage);
        if (_homefrontFields.TryGetValue(pilot.SolarSystemId, out var field) && field.WarpBlocked
            && await PositionOfAsync(session, pilot.ShipId, cancellationToken) is { } at
            && Homefront.HomefrontRules.WithinField(field.Center, [at.X, at.Y, at.Z]))
            throw MachoErrors.Notice("Deplete the remaining asteroids or leave the disruption field before warping.");
        // a ship that its buffs scramble (warpScrambleStatus 104, the warp penalty of a fleet grant) cannot warp: the same refusal as a scrambler's
        if (await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.WarpScrambleStatus, cancellationToken))
        {
            throw MachoErrors.Notice("You cannot warp because you are warp scrambled.");
        }
        var policy = await MovementPolicyAsync(pilot, PolicyAction.Warp, cancellationToken);
        if (!policy.Allowed)
        {
            throw MovementRefused(policy, "warp");
        }
        var sessionId = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, pilot)
            || !IsInPublicSystem(session, pilot.SolarSystemId))
            return false;

        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)session.SessionId, command, args, cancellationToken);
            if (!reply.Accepted && reply.Reason == "WARP_DISTANCE_TOO_CLOSE" && autopilotTargetId is { } targetId)
            {
                // A bubble can also shorten a legal warp. Check the unobstructed landing before issuing an approach.
                var planned = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.ResolveWarpTarget, args, cancellationToken);
                if (!planned.Accepted && planned.Reason == "WARP_DISTANCE_TOO_CLOSE")
                {
                    // Keep the warp refusal so the client's autopilot skips its warp announcement.
                    await QueueCommandAsync(session, SimCommands.SetSpeedFraction, cancellationToken, 1);
                    await QueueCommandAsync(session, SimCommands.FollowBall, cancellationToken, targetId, 0);
                }
            }
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"warp of session {session.SessionId}: {error.Message}");
            throw MachoErrors.Notice("Space is not available right now. Try again in a moment.");
        }
        if (reply.Accepted)
        {
            EndInvulnerability(pilot);
            var warpHistoryNeedsPersistence = pilot.Session.GetInt("hasEverWarpedPersisted") != 1;
            pilot.Session.Set("hasEverWarped", new PyInt(1));
            if (warpHistoryNeedsPersistence && WarpAcceptedAsync is { } acceptedWarp)
            {
                try
                {
                    await acceptedWarp(pilot.CharacterId, CancellationToken.None).ConfigureAwait(false);
                    pilot.Session.Set("hasEverWarpedPersisted", new PyInt(1));
                }
                catch (Exception error)
                {
                    _log?.Invoke($"accepted warp history for character {pilot.CharacterId} could not be saved: {error.Message}");
                }
            }
            return true;
        }
        _log?.Invoke($"warp of session {session.SessionId} {destination} refused: {reply.Reason}");
        if (reply.Reason == "IN_WARP")
        {
            TellShipInWarp(session);
            return false;
        }
        if (reply.Reason == "WARP_SCRAMBLED")
        {
            throw MachoErrors.Notice("You cannot warp because you are warp scrambled.");
        }
        // the reference's errors for a bubble (the user error WarpDisrupted) and for a cloak that holds the ship (the notice of its text)
        if (reply.Reason == "WARP_DISRUPTED_BY_BUBBLE")
        {
            // the client's text names both: "get {range} meters from {object} to warp"
            if (reply is not { DesiredRange: > 0, TargetType: > 0 })
                throw MachoErrors.Notice("You are inside a warp disruption field. Move outside the field before warping.");
            if (reply.SourceShip > 0 && _pilots.Values.FirstOrDefault(other => other.ShipId == reply.SourceShip) is { CharacterId: > 0 } generator)
                throw MachoErrors.ThrowUserError("WarpScrambledByWarpDisruptionFieldGenerator",
                    ("range", new PyInt((int)Math.Ceiling(reply.DesiredRange))),
                    ("pilot", new PyLong(generator.CharacterId)), ("ship", new PyInt(reply.TargetType)));
            const int typeIdKind = 4; // UE_TYPEID of the client's eveexceptions/const.py
            throw MachoErrors.ThrowUserError(
                "WarpDisrupted",
                ("range", new PyInt((int)Math.Ceiling(reply.DesiredRange))), ("object", Py.Tuple(new PyInt(typeIdKind), new PyInt(reply.TargetType))));
        }
        if (reply.Reason == "WARP_BLOCKED_BY_CLOAK")
        {
            throw MachoErrors.Notice("You cannot warp while cloaked. Deactivate your cloaking device first.");
        }
        if (reply.Reason == "WARP_CAPACITOR_TOO_LOW")
        {
            throw MachoErrors.Notice("Your capacitor does not have enough charge to enter warp.");
        }
        if (reply.Reason == "TARGET_NOT_FOUND")
        {
            throw MachoErrors.ThrowUserError("WarpDestinationGone");
        }
        if (reply.Reason == "WARP_DISTANCE_TOO_CLOSE")
        {
            throw MachoErrors.Notice("You are already close enough. Approach instead of warping.");
        }
        throw MachoErrors.Notice("You cannot warp there right now.");
    }

    /// <summary>Whether the pilot's ship carries an attribute of its own above zero, as it flies (its buffs; a fleet grant sets the ship's attributes).</summary>
    private async Task<bool> ShipAttributeAsync(Pilot pilot, int attributeId, CancellationToken cancellationToken) =>
        await FlownShipAsync(pilot, cancellationToken) is { } flown && flown.World.Get(flown.Ship.Id, attributeId) > 0;

    public async ValueTask<bool> IsWarpScrambledAsync(ClientSession session, CancellationToken cancellationToken) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) &&
        await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.WarpScrambleStatus, cancellationToken).ConfigureAwait(false);

    private async Task<PolicyDecision> MovementPolicyAsync(Pilot pilot, PolicyAction action, CancellationToken cancellationToken)
    {
        var securityClass = _systems.Get(pilot.SolarSystemId) is { } system
            ? Security.ClassFromLevel(system.Security)
            : SecurityClass.ZeroSec;
        var state = CrimewatchStateOf is { } readState
            ? await readState(pilot.CharacterId, cancellationToken)
            : CombatState.Idle;
        var now = _nowUnixMs();
        return PolicyEngine.Evaluate(new PolicyRequest(
            action,
            securityClass,
            new PolicyFacts(
                HasWeaponsTimer: state.HasWeaponsTimer(now),
                HasCriminalTimer: state.IsCriminal(now),
                ActorIsCapsule: pilot.TypeId == CharacterShips.CapsuleTypeId,
                HasSessionChangeTimer: _transitions.SessionChangeActive((ulong)pilot.Session.SessionId))));
    }

    // ── jumping ──────────────────────────────────────────────────────────────

    private sealed record GateJump(long FromGate)
    {
        public (long CharacterId, string Key, decimal Amount)? Toll { get; set; }
    }

    /// <summary>
    /// <c>CmdStargateJump(fromGate, toGate, shipID)</c>: the ship goes into the gate. The client is told the jump-out effect (the simulation's update),
    /// the queue of the system it goes to, and answers with the bound object and the time it can be used from again; the ship is in the other
    /// system a few seconds on (<see cref="FinishJumpAsync"/>). What cannot be done is one of the messages the reference tells.
    /// </summary>
    public async Task<PyValue> JumpAsync(ClientSession session, long gateId, long toGateId, long shipId, string? boundObjectId, CancellationToken cancellationToken)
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
        var targetSystem = GateRules?.DestinationOf(gateId) is { } destinationGate
            ? GateRules.SolarSystemOf(destinationGate) : null;
        if (targetSystem is { } target && DeclineAcademyAction(pilot.CharacterId, pilot.TypeId, AcademyDecline.Travel, target))
            return None;
        // a ship that its buffs keep from jumping (disallowDriveJumping 2453, a fleet grant of the invulnerability core); the client's wording for it is not in the tables read
        if (await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.DisallowDriveJumping, cancellationToken))
        {
            throw MachoErrors.Notice("You cannot jump at this time.");
        }
        var policy = await MovementPolicyAsync(pilot, PolicyAction.GateJump, cancellationToken);
        if (!policy.Allowed)
        {
            throw GatePolicyRefused(policy);
        }
        await CheckGateRulesAsync(pilot, gateId, cancellationToken);
        if (targetSystem is { } destinationSystem)
        {
            try
            {
                await PrepareSolarSystemAsync(destinationSystem, cancellationToken);
            }
            catch (SimUnavailableException error)
            {
                _log?.Invoke($"jump of session {session.SessionId}: {error.Message}");
                throw JumpRefused("SCENE_NOT_FOUND");
            }
        }
        var pending = new GateJump(gateId);
        if (Interlocked.CompareExchange(ref pilot.PendingGateJump, pending, null) is not null)
            throw JumpRefused("STARGATE_JUMP_IN_PROGRESS");

        try
        {
            pending.Toll = await ChargeTollAsync(session, pilot, gateId, cancellationToken);
            policy = await MovementPolicyAsync(pilot, PolicyAction.GateJump, cancellationToken);
            if (!policy.Allowed)
                throw GatePolicyRefused(policy);
        }
        catch
        {
            Interlocked.CompareExchange(ref pilot.PendingGateJump, null, pending);
            await RefundTollAsync(pending.Toll, CancellationToken.None);
            throw;
        }

        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.Jump, [gateId, toGateId], cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            // A lost reply does not establish whether the simulation accepted the jump.
            session.Close();
            _log?.Invoke($"jump of session {session.SessionId}: {error.Message}");
            throw JumpRefused("SCENE_NOT_FOUND");
        }
        catch
        {
            session.Close();
            throw;
        }
        if (!reply.Accepted || reply.DestinationSystem is not { } destination)
        {
            Interlocked.CompareExchange(ref pilot.PendingGateJump, null, pending);
            await RefundTollAsync(pending.Toll, CancellationToken.None);
            _log?.Invoke($"jump of session {session.SessionId} through {gateId} refused: {reply.Reason}");
            throw JumpRefused(reply.Reason);
        }
        _warping.TryRemove((ulong)session.SessionId, out _);
        await CancelDepartedShipCountdownAsync(pilot.ShipId, _nowUnixMs());
        SendJumpQueueUpdate(session, pilot.CharacterId, destination);
        return Py.Tuple(boundObjectId is null ? None : new PyStr(boundObjectId), new PyLong(Py.FileTimeFromUnixMs(_nowUnixMs() + SessionChangeCooldownMs)));
    }

    public void ExpireJumpReservation(long characterId, string refundKey)
    {
        foreach (var pilot in _pilots.Values)
        {
            if (pilot.CharacterId != characterId)
                continue;
            if (pilot.WormholePassages?.Values.Any(passage => passage.RefundKey == refundKey) == true ||
                Volatile.Read(ref pilot.PendingStructureJump)?.RefundKey == refundKey ||
                (Volatile.Read(ref pilot.PendingGateJump)?.Toll is { } toll && toll.Key + ":refund" == refundKey))
                pilot.Session.Close();
        }
    }

    /// <summary>
    /// The gate toll of the gate (the client's alignment-based toll, computed as the client computes it), charged to the pilot's wallet. Null when the
    /// </summary>
    private async Task<(long CharacterId, string Key, decimal Amount)?> ChargeTollAsync(ClientSession session, Pilot pilot, long gateId, CancellationToken cancellationToken)
    {
        if (GateRules?.TollOf(gateId) is not { } toll || ChargeGateToll is null)
        {
            return null;
        }
        var aligned = Gates.GateRules.IsAligned(toll, session.GetInt("warfactionid"));
        var amount = decimal.Round((decimal)Gates.GateRules.TollAmount(toll, await ShipMassAsync(pilot, cancellationToken), aligned), 2, MidpointRounding.AwayFromZero);
        if (amount <= 0)
        {
            return null;
        }
        var key = $"gate-toll:{pilot.CharacterId}:{gateId}:{_nowUnixMs()}:{Guid.NewGuid():N}";
        if (!await ChargeGateToll(pilot.CharacterId, amount, key, cancellationToken))
        {
            throw MachoErrors.Notice("You cannot pay the toll of this stargate.");
        }
        return (pilot.CharacterId, key, amount);
    }

    private async Task RefundTollAsync((long CharacterId, string Key, decimal Amount)? toll, CancellationToken cancellationToken)
    {
        if (toll is { } charged && RefundGateToll is not null)
        {
            await RefundGateToll(charged.CharacterId, charged.Amount, charged.Key + ":refund", cancellationToken);
        }
    }

    /// <summary>The ship's mass as it flies (dogma attribute 4, its fittings included): the mass the client's toll is computed from.</summary>
    private async Task<double> ShipMassAsync(Pilot pilot, CancellationToken cancellationToken) =>
        await FlownShipAsync(pilot, cancellationToken) is { } flown ? flown.World.Get(flown.Ship.Id, Eve.Services.Space.Effects.ModuleAttributes.Mass) : 0;

    /// <summary>The flown ship's authoritative mass, including its fitting and active dogma modifiers.</summary>
    public async ValueTask<double?> ActiveShipMassAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot) || pilot.CharacterId != session.CharacterId ||
            await FlownShipAsync(pilot, cancellationToken) is not { } flown)
            return null;
        var mass = flown.World.Get(flown.Ship.Id, Eve.Services.Space.Effects.ModuleAttributes.Mass);
        return double.IsFinite(mass) && mass > 0 ? mass : null;
    }

    /// against the gate's list, and the emanation lock of the system it is in.</summary>
    private async Task CheckGateRulesAsync(Pilot pilot, long gateId, CancellationToken cancellationToken)
    {
        await _statics.EnsureTypesAsync([pilot.TypeId], cancellationToken);
        var group = _statics.Type(pilot.TypeId)?.GroupId ?? 0;
        if (RegionOfSystem(pilot.SolarSystemId) is { } region && PochvenRules.StargateRefusal(region, group) is { } refusal)
        {
            throw MachoErrors.Notice(refusal);
        }
        if (GateRules is not null && !GateRules.ShipAllowed(gateId, group))
        {
            throw MachoErrors.Notice("Capital ships cannot use this stargate.");
        }
        if (PochvenRules.IsCapitalGroup(group) && GateRules?.DestinationOf(gateId) is { } exit && GateRules.SolarSystemOf(exit) is { } next
            && _systems.Get(next) is { } nextSystem && Security.IsHighSecOrHigher(Security.ClassFromLevel(nextSystem.Security)))
        {
            throw MachoErrors.ThrowUserError("CantEnterHighSec", ("typeID", new PyInt(pilot.TypeId)));
        }
        if (TriglavianStandingOf is { } standingOf && GateRules?.DestinationOf(gateId) is { } conduit
            && GateRules.SolarSystemOf(conduit) is { } home && PochvenRules.IsHomeSystem(home)
            && RegionOfSystem(pilot.SolarSystemId) is { } from && PochvenRules.IsPochvenRegion(from)
            && await standingOf(pilot.CharacterId, cancellationToken) is var standing && standing < PochvenRules.HomeConduitStanding)
        {
            throw MachoErrors.ThrowUserError("SystemCheck_JumpFailed_StandingsTooLow",
                ("ownerID", new PyInt(PochvenRules.TriglavianFactionId)),
                ("standingsAccessValue", new PyInt(PochvenRules.HomeConduitStanding)), ("standingsValue", new PyReal(standing)));
        }
        var now = _nowUnixMs();
        if (_emanationLocks.Active(pilot.CharacterId, pilot.SolarSystemId, now) is { } gateLock && gateLock.GateId != gateId)
        {
            const int locationIdParameter = 3; // eveexceptions.UE_LOCID
            throw MachoErrors.ThrowUserError("CantJumpEmanationLockedToAnotherGate",
                ("gateName", Py.Tuple(new PyInt(locationIdParameter), InventoryWire.Id(gateLock.GateId))),
                ("timeLeft", new PyLong((gateLock.ExpiresMs - now) * 10_000)));
        }
    }

    public Gates.EmanationLocks.Lock? ActiveEmanationLock(ClientSession session) =>
        session.CharacterId is { } characterId && session.GetInt("solarsystemid2") is > 0 and <= int.MaxValue and { } system
            ? _emanationLocks.Active(characterId, (int)system, _nowUnixMs())
            : null;

    /// <summary>The message the client shows for a jump that cannot be done (the reference's mapping of what went wrong).</summary>
    private static MachoWrappedException GatePolicyRefused(PolicyDecision decision) => decision.BlockReason switch
    {
        PolicyBlockReason.WeaponsTimer => MachoErrors.ThrowUserError("CustomInfo",
            ("info", new PyStr("You cannot jump until your weapons timer expires."))),
        PolicyBlockReason.CriminalTimer => MachoErrors.ThrowUserError("CustomInfo",
            ("info", new PyStr("You cannot jump while you are criminally flagged."))),
        _ => MovementRefused(decision, "jump"),
    };

    private static MachoWrappedException JumpRefused(string? reason) => reason switch
    {
        "NOT_IN_SPACE" or "NO_SHIP_IN_SPACE" or "SHIP_NOT_FOUND" or "SHIP_ID_MISMATCH" or "WRONG_SOLAR_SYSTEM" => MachoErrors.ThrowUserError("DeniedShipChanged"),
        "STARGATE_NOT_FOUND" or "STARGATE_DESTINATION_MISMATCH" => MachoErrors.ThrowUserError("TargetingAttemptCancelled"),
        "TOO_FAR_FROM_STARGATE" => MachoErrors.ThrowUserError("NotCloseEnoughToJump", ("maxdist", new PyInt(StructureJumpRangeMeters))),
        "STARGATE_NOT_ACTIVE" => MachoErrors.ThrowUserError("CustomInfo", ("info", Py.Tuple(new PyInt(101), new PyStr("UI/GateIcons/GateClosed")))),
        "IN_WARP" => MachoErrors.ThrowUserError("ShipInWarp"),
        "STARGATE_JUMP_IN_PROGRESS" => MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("Stargate jump already in progress."))),
        _ => MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("The stargate jump could not be completed."))),
    };

    /// <summary>
    /// The ship has come out of the gate in the other system: the ship and the character are moved there and the client is told in the reference's
    /// order (the objects bound to the old system let go, the ship's item, the jump cloak, the session change). The client then binds the ballpark
    /// of the new system, and the simulation sends it the scene.
    /// </summary>
    private async Task FinishJumpAsync(Pilot pilot, SimJumped jumped, SpaceMove? committedMove = null)
    {
        var session = pilot.Session;
        var gateJump = Volatile.Read(ref pilot.PendingGateJump);
        var inspectContraband = gateJump?.FromGate == jumped.FromGate;
        var tollKey = inspectContraband ? gateJump?.Toll?.Key : null;
        var structureJump = Volatile.Read(ref pilot.PendingStructureJump);
        try
        {
            if (structureJump?.SourceId == jumped.FromGate && !await structureJump.Ready.Task)
                return;

            var passage = await WormholePassageAsync(pilot, jumped);
            if (passage is not null && Interlocked.Exchange(ref passage.ArrivalClaimed, 1) != 0)
                return;
            var world = Wormholes;
            Eve.Wormholes.WormholeChange? collapse = null;
            var arrivedAt = _nowUnixMs();
            var fleetBridgeArrival = jumped.FromGate == 0 ? pilot.FleetBridgeArrival : null;
            var bridgeRejected = false;
            JumpFatigueState? driveTimers = null;
            async Task<bool> SettleGateAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, CancellationToken token)
            {
                if (fleetBridgeArrival is { } arrival && !await arrival.Check(token))
                {
                    bridgeRejected = true;
                    return false;
                }
                if (passage is not null)
                {
                    if (world is null)
                        return false;
                    var id = jumped.FromGate / 2;
                    if (passage.RefundKey is { } refund)
                    {
                        if (!await world.Jobs.SettleAsync(connection, transaction, id, refund, token))
                            return false;
                    }
                    else
                    {
                        // The command timed out without a reservation. Debit only on this confirmed arrival.
                        var transit = await world.Jobs.TransitAsync(connection, transaction, id, passage.MassKg,
                            passage.StartedMs, token, change => collapse = change, pilot.CharacterId);
                        if (transit.Outcome == Eve.Wormholes.TransitOutcome.Refused)
                            return false;
                    }
                }
                if (jumped.FromGate != 0 && tollKey is { } key && SettleGateToll is { } settle &&
                    !await settle(connection, transaction, key, token))
                    return false;
                if (structureJump?.SourceId == jumped.FromGate && structureJump.Complete is { } complete &&
                    !await complete(connection, transaction, token))
                    return false;
                if (jumped.FromGate == 0 && pilot.DriveJump is { } drive && pilot.DriveFatigue is { } driveFatigue)
                {
                    var (fatigueMs, cooldownMs) = JumpDriveRules.AfterJump(
                        Math.Max(0, drive.Spool.Prior.FatigueUntilMs - arrivedAt), driveFatigue.Distance);
                    driveTimers = new JumpFatigueState(arrivedAt + fatigueMs, arrivedAt + cooldownMs, arrivedAt);
                    await driveFatigue.Store.SaveAsync(connection, transaction, pilot.CharacterId, driveTimers, token);
                }
                if (TimedActions is { } scheduler)
                    await Gates.EmanationLocks.RecordJumpAsync(scheduler, connection, transaction, pilot.CharacterId,
                        jumped.FromSystem, jumped.ToSystem, inspectContraband ? jumped.ToGate : 0, arrivedAt, token);
                return true;
            }

            var transition = await _transitions.ExecuteAsync(
                token =>
                {
                    if (!_pilots.TryGetValue(jumped.SessionId, out var current) || !ReferenceEquals(current, pilot))
                        return Task.FromResult(SpaceTransition.Refused("STALE_JUMP_ARRIVAL"));
                    if (committedMove is not null)
                        return Task.FromResult(SpaceTransition.Done(committedMove));
                    var place = _systems.Get(jumped.ToSystem);
                    return _ships.JumpAsync(
                        pilot.CharacterId,
                        jumped.ToSystem,
                        place?.ConstellationId ?? 0,
                        place?.RegionId ?? 0,
                        token,
                        jumped.FromGate == 0 ? pilot.DriveJump : null,
                        SettleGateAsync, passage is null ? null : (pilot.ShipId, jumped.FromSystem));
                },
                result => result.Moved is not null,
                (_, token) => CancelRepairsAsync(pilot, token),
                async (result, _) =>
                {
                    var moved = result.Moved!;
                    if (structureJump?.SourceId == jumped.FromGate)
                        structureJump.AfterCommit?.Invoke();
                    if (passage is { RefundKey: null } && world is not null)
                    {
                        if (collapse is not null)
                            await PublishWormholeChangeAsync(collapse, CancellationToken.None);
                        else
                            await world.Jobs.PublishStateChangedAsync(jumped.FromGate / 2);
                    }
                    var arrivalFileTime = FileTimeNow();
                    var jumpCloak = jumped.FromGate != 0;
                    var arrived = new Pilot(session, pilot.CharacterId, pilot.ShipId, pilot.TypeId,
                        jumped.ToSystem, jumpCloak ? arrivalFileTime + JumpCloakTicks : 0, pilot.UndockedFrom, jumpCloak)
                    { CynoArrival = pilot.CynoJumpPending };
                    if (!_pilots.TryUpdate((ulong)session.SessionId, arrived, pilot))
                        return false;
                    if (jumped.FromGate == 0)
                        Interlocked.Exchange(ref pilot.DriveFuelChange, null)?.Invoke();
                    pilot.End();
                    if (jumpCloak)
                        ArmProtection(arrived, _jumpCloak);
                    BeginCynoTetherProtection(arrived);
                    Background(() => RefreshShipLogosAsync(session));
                    SystemEntered?.Invoke(jumped.ToSystem);
                    await CompleteBoundObjectReleasesAsync(
                        DetachLocationBindings(session, moved.Ship.Id, structureSystem: null), CancellationToken.None);
                    var type = _statics.Type(moved.Ship.TypeId);
                    session.SendNotification(
                        "OnItemChange", "clientID",
                        InventoryWire.PackedRow(ShipRow(moved.Ship, type), new PyStr($"Undocking:{pilot.UndockedFrom}")),
                        new PyDict([new(new PyInt(3), InventoryWire.Id(moved.PreviousLocationId))]),
                        None);
                    if (jumpCloak)
                        session.SendNotification(
                            "OnJumpCloakUpdated", "shipid",
                            InventoryWire.Id(pilot.ShipId),
                            new PyLong(arrivalFileTime + JumpCloakTicks),
                            new PyLong(JumpCloakTicks));
                    Gates.EmanationLocks.Lock? activated = null;
                    if (_emanationLocks.Left(pilot.CharacterId, jumped.FromSystem) is { } previous && previous.ExpiresMs > arrivedAt)
                        EmanationLockChanged?.Invoke(pilot.CharacterId, previous, false);
                    if (inspectContraband)
                    {
                        if (jumped.ToGate > 0)
                            activated = _emanationLocks.Entered(pilot.CharacterId, jumped.ToSystem, jumped.ToGate, arrivedAt);
                        StargateTraversed?.Invoke(pilot.CharacterId, jumped.FromSystem, jumped.ToSystem);
                    }
                    var system = new PyInt(jumped.ToSystem);
                    session.Change(
                        ("stationid", None),
                        ("stationid2", None),
                        ("structureid", None),
                        ("solarsystemid", system),
                        ("solarsystemid2", system),
                        ("constellationid", new PyInt(moved.Character.ConstellationId)),
                        ("regionid", new PyInt(moved.Character.RegionId)),
                        ("locationid", system));
                    if (driveTimers is not null)
                        SpaceBridges.SendJumpTimers(session, driveTimers, arrivedAt);
                    if (activated is not null)
                        EmanationLockChanged?.Invoke(pilot.CharacterId, activated, true);
                    await ReplayProbesAsync(session);
                    Background(() => RefreshTetherPolicyAsync(session));
                    return true;
                },
                null,
                CancellationToken.None,
                (ulong)session.SessionId);
            if (transition.Moved is null)
            {
                if (bridgeRejected && fleetBridgeArrival is { } arrival)
                    await arrival.Refund();
                _log?.Invoke($"jump of character {pilot.CharacterId} to system {jumped.ToSystem} failed: {transition.Refusal}");
                if (transition.Refusal != "STALE_JUMP_ARRIVAL")
                    session.Close();
            }
            else
            {
                await ReleaseBatteryControlsOfLeavingPilotAsync(pilot.CharacterId, CancellationToken.None);
                await NotifyPilotEnteredSystemAsync(pilot.CharacterId, (ulong)session.SessionId, jumped.ToSystem, jumped.FromSystem);
                if (inspectContraband)
                    await ApplyContrabandAsync(session, pilot.CharacterId, pilot.ShipId, jumped.ToSystem, CancellationToken.None);
                TellEnteredBuffs((ulong)session.SessionId, pilot.ShipId, _nowUnixMs());
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"jump of character {pilot.CharacterId} to system {jumped.ToSystem} failed: {error}");
            session.Close();
        }
    }

    // ── docking ──────────────────────────────────────────────────────────────

    private async Task ResolveDockingAsync(Pilot pilot, long stationId)
    {
        var sessionId = (ulong)pilot.Session.SessionId;
        var allowed = false;
        var shouldEndClientDocking = false;
        try
        {
            if (_pilots.TryGetValue(sessionId, out var current) && ReferenceEquals(current, pilot))
            {
                shouldEndClientDocking = true;
                if (!await ShipAttributeAsync(pilot, Eve.Services.Space.Effects.ModuleAttributes.DisallowDocking, CancellationToken.None))
                {
                    allowed = _stations.Get(stationId) is not null
                        || (await IsStructureAsync(stationId, CancellationToken.None)
                            && (StructureDockingAllowedAsync is not { } check
                                || await check(pilot.CharacterId, stationId, CancellationToken.None)));
                    if (allowed)
                    {
                        var policy = await MovementPolicyAsync(pilot, PolicyAction.Dock, CancellationToken.None);
                        allowed = policy.Allowed;
                        if (!allowed)
                            _log?.Invoke($"docking of character {pilot.CharacterId} at {stationId} was no longer allowed: {policy.BlockReason}");
                    }
                }
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"final docking checks for character {pilot.CharacterId} at {stationId} failed: {error.Message}");
        }

        await _sim.QueueOneWayAsync(new SimCommand(sessionId, SimCommands.DockingDecision, [stationId, allowed ? 1 : 0]));
        if (!allowed && shouldEndClientDocking)
        {
            // The V24 client clears its docking travel state only on this terminal notification; location remains in space.
            pilot.Session.SendNotification("OnDockingFinished", "charid", InventoryWire.Id(stationId));
        }
    }

    /// <summary>
    /// The ship has docked (or is being brought home): what the reference tells the client at the end of a docking, in its order, with the
    /// ship in the station's hangar and the session in the station.
    /// </summary>
    private async Task FinishDockingAsync(Pilot pilot, long stationId, SimCondition? condition,
        (int SolarSystemId, int ConstellationId, int RegionId)? destination = null)
    {
        var session = pilot.Session;
        using var locationChange = session.BeginLocationChange();
        try
        {
            var previousStationId = session.GetInt("stationid") ?? 0;
            var previousStructureId = session.GetInt("structureid") ?? 0;
            // an Upwell structure takes the ship the same way a station does (its id is the place the ship and the character are in)
            var inStructure = _stations.Get(stationId) is null;
            var transition = await _transitions.ExecuteAsync(
                async cancellationToken =>
                {
                    await CancelRepairsAsync(pilot, cancellationToken);
                    await _charges.CloseAsync((ulong)session.SessionId).ConfigureAwait(false);
                    var shipCondition = condition is null
                        ? null
                        : new ShipCondition(condition.Damage, condition.Charge, condition.ShieldCharge, condition.ArmorDamage, false);
                    var docked = inStructure
                        ? await _ships.DockAtStructureAsync(pilot.CharacterId, stationId, shipCondition, cancellationToken, destination)
                        : destination is { } place
                            ? await _ships.DockAtStationAsync(pilot.CharacterId, stationId, shipCondition, place, cancellationToken)
                            : await _ships.DockAsync(pilot.CharacterId, stationId, shipCondition, cancellationToken);
                    if (docked.Moved is not null)
                    {
                        await CancelDepartedShipCountdownAsync(pilot.ShipId, _nowUnixMs());
                        if (PilotDocked is { } onDocked)
                        {
                            try { await onDocked(pilot.CharacterId, stationId, cancellationToken); }
                            catch (Exception error) { _log?.Invoke($"mission update after docking character {pilot.CharacterId} failed: {error.Message}"); }
                        }
                    }
                    return docked;
                },
                result => result.Moved is not null,
                applySimulation: null,
                applySession: async (result, token) =>
                {
                    if (!_pilots.TryRemove((ulong)session.SessionId, out _))
                        return false;
                    session.SendNotification("OnInvulnCancelled", "shipid", InventoryWire.Id(pilot.ShipId));
                    pilot.End();
                    await CompleteBoundObjectReleasesAsync(
                        DetachLocationBindings(session, pilot.ShipId, inStructure && (destination?.SolarSystemId ?? pilot.SolarSystemId) == pilot.SolarSystemId
                            ? pilot.SolarSystemId : null), CancellationToken.None);
                    var moved = result.Moved!;
                    var type = _statics.Type(moved.Ship.TypeId);
                    session.SendNotification(
                        "OnItemsChanged", "charid",
                        new PyList([InventoryWire.PackedRow(ShipRow(moved.Ship, type))]),
                        ChangedFrom(moved),
                        inStructure
                            ? Py.Tuple(new PyStr("Structure"), InventoryWire.Id(stationId), new PyStr("StructureShipHangar"))
                            : Py.Tuple(new PyStr("Station"), InventoryWire.Id(stationId), new PyStr("StationHangar")));

                    if (destination is { } place)
                        CharacterSessionRelocation.Docked(session, stationId, place.SolarSystemId, place.ConstellationId, place.RegionId, pilot.ShipId, inStructure);
                    else if (inStructure)
                        session.Change(("stationid", None), ("structureid", InventoryWire.Id(stationId)),
                            ("locationid", new PyInt(pilot.SolarSystemId)), ("solarsystemid", new PyInt(pilot.SolarSystemId)),
                            ("stationid2", None), ("solarsystemid2", new PyInt(pilot.SolarSystemId)));
                    else
                        session.Change(("stationid", new PyInt(stationId)), ("locationid", new PyInt(stationId)), ("solarsystemid", None));
                    return true;
                },
                notify: (_, _) =>
                {
                    session.SendNotification("OnDockingFinished", "charid", InventoryWire.Id(stationId));
                    DockedLocationChanged?.Invoke(session, previousStationId, previousStructureId);
                    return Task.CompletedTask;
                },
                cancellationToken: CancellationToken.None,
                sessionId: (ulong)session.SessionId);
            locationChange.Dispose();
            if (transition.Moved is null)
            {
                _log?.Invoke($"docking of character {pilot.CharacterId} at {stationId} failed: {transition.Refusal}");
            }
            else
            {
                if (inStructure && !await IsStructureAsync(stationId, CancellationToken.None))
                    await RestoreEvacuatedPilotAsync(session, stationId, CancellationToken.None);
                await ReleaseBatteryControlsOfLeavingPilotAsync(pilot.CharacterId, CancellationToken.None);
                if (ApplyPendingCorporationRemoval is { } applyRemoval)
                    await applyRemoval(pilot.CharacterId, CancellationToken.None);
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"docking of character {pilot.CharacterId} at {stationId} failed: {error}");
        }
    }

    // ── death ────────────────────────────────────────────────────────────────
}
