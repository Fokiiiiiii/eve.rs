using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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
using Eve.Universe;
using ModuleAttributes = Eve.Services.Space.Effects.ModuleAttributes;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    private readonly ConditionalWeakTable<ClientSession, SemaphoreSlim> _ballparkBindGates = new();

    /// <summary>The SDE category of subsystems (a Strategic Cruiser's fit).</summary>
    private const int SubsystemCategory = 32;

    /// <summary>
    /// Sends the session's ship out of its station. The client is told in the order the reference tells it (the ship moved, the objects
    /// bound to the station let go, the session changed, the undocking protection started). The bound call answers None.
    /// </summary>
    public Task<PyValue> UndockAsync(ClientSession session, string? boundObjectId, CancellationToken cancellationToken, bool ignoreContraband = false, long? requestedShipId = null) =>
        UndockFromAsync(session, "stationid", boundObjectId, cancellationToken, ignoreContraband, requestedShipId);

    /// <summary>
    /// The undock from the station or the structure the session is in (<paramref name="placeKey"/> names which): the same ship, simulation and session
    /// changes; a structure is put in the simulation first (its ball is placed when a pilot comes into its system, which the undock may precede).
    /// </summary>
    /// <summary>
    /// The contraband penalty at an undock or a stargate jump (EVE.js inspectContrabandForTransition): the fine goes to the wallet, the contraband leaves the hold, and the
    /// client is told each removed item (OnItemChange with the junk location, as a merge or a removal is told).
    /// </summary>
    private async Task ApplyContrabandAsync(ClientSession session, long characterId, long shipId, int solarSystemId, CancellationToken cancellationToken)
    {
        if (ApplyContrabandPenaltyAsync is not { } apply || await apply(characterId, shipId, solarSystemId, cancellationToken) is not { } penalty)
        {
            return;
        }
        foreach (var item in penalty.Confiscated)
        {
            ShipNotifications.SendItemChange(session,
                new ItemChanged(item with { LocationId = CharacterShips.JunkLocation }, item.LocationId, item.Flag, item.Quantity),
                row => Eve.Services.Dogma.DogmaInfo.RowOf(row, _statics.Type(row.TypeId)));
        }
    }

    private async Task<PyValue> UndockFromAsync(ClientSession session, string placeKey, string? boundObjectId, CancellationToken cancellationToken, bool ignoreContraband = false, long? requestedShipId = null)
    {
        if (session.CharacterId is not { } characterId || session.GetInt(placeKey) is not { } placeId || IsInSpace(session))
        {
            return None;
        }
        var inStructure = placeKey == "structureid";
        var previousStationId = session.GetInt("stationid") ?? 0;
        var previousStructureId = session.GetInt("structureid") ?? 0;
        if (!_sim.IsConnected)
        {
            throw new SimUnavailableException("The simulation link is unavailable.");
        }
        if (await _ships.LoadAsync(characterId, cancellationToken) is not { } snapshot
            || (requestedShipId is { } asked && asked != snapshot.Ship.Id && asked != session.GetInt("shipid")))
        {
            throw MachoErrors.ThrowUserError("ShipNotInHangar");
        }
        if (DeclineAcademyAction(characterId, snapshot.Ship.TypeId, AcademyDecline.Undock, snapshot.Character.SolarSystemId))
            return None;
        if (!ignoreContraband && InspectUndockContrabandAsync is { } inspect)
        {
            var contraband = await inspect(characterId, snapshot.Ship.Id, snapshot.Character.SolarSystemId, cancellationToken);
            if (contraband.Count > 0)
                throw MachoErrors.ThrowUserError("ShipContrabandWarningUndock", ("item", new PyTuple([new PyInt(4), new PyInt(contraband[0])])));
        }
        // a Strategic Cruiser leaves its station only with one subsystem of each class (the reference's STRATEGIC_CRUISER_FIT_INCOMPLETE)
        if (_statics.Type(snapshot.Ship.TypeId)?.GroupId == Eve.Fitting.StrategicCruisers.GroupId
            && Eve.Fitting.StrategicCruisers.IncompleteFit(snapshot.Fitted
                .Where(item => _statics.Type(item.TypeId)?.CategoryId == SubsystemCategory).Select(item => item.Flag)) is { } incomplete)
        {
            throw MachoErrors.Notice(incomplete);
        }
        var systemId = snapshot.Character.SolarSystemId;
        await SyncBuffsAsync(snapshot.World, snapshot.Ship.Id, cancellationToken, enteringPublicSystem: systemId);
        // a ship comes out of its station with its shield and capacitor full; what it has lost of its armor and hull it keeps (the reference's)
        var spec = await PilotShipSpecAsync(snapshot, cancellationToken);
        spec = spec with { Condition = (spec.Condition ?? SimCondition.Full) with { ShieldCharge = 1, Charge = 1 } };
        var sessionId = (ulong)session.SessionId;
        Pilot? pilot = null;
        var naturalBeltsPrepared = false;
        var evacuatedInstead = false;

        using var locationChange = session.BeginLocationChange();
        var transition = await _transitions.ExecuteAsync(
            token => _ships.UndockAsync(characterId, token, snapshot.Ship.Id, inStructure ? placeId : null),
            result => result.Moved is not null,
            async (result, token) =>
            {
                string? refusal;
                try
                {
                    await PrepareSolarSystemAsync(systemId, token);
                    if (inStructure && PlaceStructuresAsync is { } placeStructures)
                        await placeStructures(systemId, token);
                    refusal = await _sim.EnterAsync(new SimEnter(sessionId, SimSceneKey.SolarSystem(systemId), EnterHow.Undock, placeId, spec), token);
                    if (refusal is null)
                        await _sim.SetHeatProfileAsync(sessionId, SimShips.HeatProfileOf(snapshot, _statics), token);
                }
                catch (SimUnavailableException error)
                {
                    refusal = error.Message;
                }
                if (refusal is not null)
                {
                    _log?.Invoke($"the simulation did not take the ship of character {characterId}: {refusal}");
                    if (result.Moved is not { } moved)
                        throw new InvalidOperationException("A refused undock had no committed ship move to recover.");
                    if (moved.PreviousStructureId is not null)
                    {
                        if (!await _ships.RollbackUndockAsync(moved, CancellationToken.None))
                            throw new InvalidOperationException("A refused structure undock could not be rolled back to its original location.");
                        if (StructureExistsAsync is { } exists && !await exists(placeId, CancellationToken.None))
                        {
                            try { await RestoreEvacuatedPilotAsync(session, placeId, CancellationToken.None); }
                            catch { session.Close(); throw; }
                            if (IsInSpace(session))
                            {
                                evacuatedInstead = true;
                                return;
                            }
                        }
                    }
                    else
                    {
                        await _ships.RecoverFromSpaceAsync(characterId, CancellationToken.None);
                    }
                    throw new InvalidOperationException("The simulation refused the undock after the ship move was committed.");
                }
                if (PrepareBeltsForBindAsync is { } prepareBelts)
                {
                    try
                    {
                        await prepareBelts(systemId, CancellationToken.None);
                        naturalBeltsPrepared = true;
                    }
                    catch (Exception error)
                    {
                        _log?.Invoke($"natural belt preparation for undock in {systemId} failed: {error.Message}");
                    }
                }
                TellEnteredBuffs(sessionId, snapshot.Ship.Id, _nowUnixMs());
            },
            (result, _) =>
            {
                if (evacuatedInstead)
                    return Task.FromResult(true);
                var moved = result.Moved!;
                var now = FileTimeNow();
                pilot = new Pilot(session, characterId, moved.Ship.Id, moved.Ship.TypeId,
                    systemId, now + UndockInvulnerabilityTicks, placeId)
                {
                    AwaitingUndockBind = true,
                    PreparedNaturalBeltsSystem = naturalBeltsPrepared ? systemId : 0
                };
                _pilots[sessionId] = pilot;
                SystemEntered?.Invoke(systemId);
                WatchPilotSession(session);
                ArmProtection(pilot, _protection);
                return Task.FromResult(true);
            },
            async (result, _) =>
            {
                if (evacuatedInstead)
                    return;
                var moved = result.Moved!;
                var type = _statics.Type(moved.Ship.TypeId);
                session.SendNotification(
                    "OnItemsChanged", "charid",
                    new PyList([InventoryWire.PackedRow(ShipRow(moved.Ship, type), new PyStr(inStructure ? "UndockingStructure:" : $"Undocking:{placeId}"))]),
                    ChangedFrom(moved), None);
                // The ship inventory follows this hull from the hangar into space.
                await CompleteBoundObjectReleasesAsync(
                    DetachLocationBindings(session, moved.Ship.Id, inStructure ? systemId : null), CancellationToken.None);

                // server value is cleared (characterState: session.stationid2 = null); a later docking announces it from nothing (a pod's death does)
                session.Set("stationid2", None);
                var shipId = session.GetInt("shipid") == moved.Ship.Id
                    ? session.Get("shipid") ?? InventoryWire.Id(moved.Ship.Id)
                    : InventoryWire.Id(moved.Ship.Id);
                session.Change(("shipid", shipId), (placeKey, None), ("locationid", new PyInt(systemId)), ("solarsystemid", new PyInt(systemId)));
                DockedLocationChanged?.Invoke(session, previousStationId, previousStructureId);
                // The structure exterior and inflight views can share a ballpark. Its existing
                // moniker will not bind again when the simulator takes the undocked ship.
                if (inStructure && session.BoundOids.Any(oid => IsSolarSystemBallpark(session, oid, systemId)))
                    await BindAsync(session, CancellationToken.None).ConfigureAwait(false);
                session.SendNotification("OnInvulunOnUndockingUpdated", "shipid", InventoryWire.Id(pilot!.ShipId),
                    new PyLong(pilot.InvulnerableUntil), new PyLong(UndockInvulnerabilityTicks));
                try
                {
                    await ApplyContrabandAsync(session, characterId, moved.Ship.Id, systemId, CancellationToken.None);
                }
                catch (Exception error)
                {
                    _log?.Invoke($"contraband penalty after undock of character {characterId} failed: {error}");
                }
                await ReplayProbesAsync(session);
            },
            cancellationToken,
            sessionId);
        if (transition.Moved is null)
        {
            _log?.Invoke($"undock of character {characterId} refused: {transition.Refusal}");
            throw MachoErrors.ThrowUserError("ShipNotInHangar");
        }
        if (!evacuatedInstead)
        {
            await NotifyPilotEnteredSystemAsync(characterId, (ulong)session.SessionId, systemId);
            await RefreshTetherPolicyAsync(session, cancellationToken);
        }
        return None;
    }

    internal async ValueTask RequireBoardingSkillsAsync(long characterId, long shipId, CancellationToken cancellationToken)
    {
        if (await _ships.MissingBoardingSkillsAsync(characterId, shipId, cancellationToken) is { } missing)
            throw await BoardingSkillErrorAsync(missing, cancellationToken);
        if (await _ships.IncompleteStrategicCruiserAsync(shipId, ownerId: null, cancellationToken) is not null)
            throw MachoErrors.Notice("A strategic cruiser requires a valid Core, Defensive, Offensive, and Propulsion subsystem fit before it can be boarded.");
    }

    private async ValueTask<MachoWrappedException> BoardingSkillErrorAsync(BoardingSkillDeficit result, CancellationToken cancellationToken)
    {
        await _statics.EnsureTypesAsync(result.Missing.Select(required => required.Skill).ToArray(), cancellationToken);
        var names = result.Missing.Select(required =>
        {
            var name = _statics.Type(required.Skill)?.Name;
            return FormattableString.Invariant(
                $"{(string.IsNullOrEmpty(name) ? required.Skill.ToString(System.Globalization.CultureInfo.InvariantCulture) : name)} : Level {required.Level}");
        });
        return MachoErrors.ThrowUserError("ShipHasSkillPrerequisites",
            ("requiredSkills", new PyStr(string.Join(", ", names))),
            ("item", new PyInt(result.ShipTypeId)),
            ("skillCount", new PyInt(result.Missing.Length)));
    }

    private const string ConcordEjectionNotice = "You cannot eject while CONCORD is pursuing you.";

    internal async ValueTask RequireShipLifecycleAsync(
        ShipLifecycleAction action, ClientSession session, long? shipId, CancellationToken cancellationToken)
    {
        var eject = action == ShipLifecycleAction.Eject;
        var unavailable = eject ? "Unable to eject from this ship." : "Unable to board this ship.";
        if (LifecycleBlockers is not { } readBlockers)
            throw MachoErrors.Notice(unavailable);
        IReadOnlyList<string> blockers;
        try
        {
            blockers = await readBlockers(action, session, shipId, cancellationToken);
        }
        catch (Exception error) when (error is not (OperationCanceledException or MachoWrappedException))
        {
            _log?.Invoke($"{action} conditions for session {session.SessionId} could not be checked: {error.Message}");
            throw MachoErrors.Notice(unavailable);
        }
        if (blockers.Contains("concord_pursuit"))
            throw MachoErrors.Notice(eject ? ConcordEjectionNotice
                : "You cannot board another ship while CONCORD is pursuing you.");
        if (action == ShipLifecycleAction.Board && await PursuedByFactionPoliceAsync(session, cancellationToken))
            throw MachoErrors.Notice("You cannot board another ship while faction police are pursuing you.");
        if (eject && blockers.Contains("weapon_timer"))
            throw MachoErrors.ThrowUserError("CannotEjectActiveWeaponsTimer");
        if (blockers.Any(blocker => eject || blocker != "weapon_timer"))
            throw MachoErrors.Notice(unavailable);
    }

    /// <summary>Whether a faction police ship has the pilot's ship locked. CONCORD SWAT shares the police group and is not faction police.</summary>
    private async Task<bool> PursuedByFactionPoliceAsync(ClientSession session, CancellationToken cancellationToken)
    {
        const int policeGroup = 182;
        if (_npcShips.IsEmpty)
            return false;
        var targeters = (await _sim.CommandAsync((ulong)session.SessionId, SimCommands.GetTargeters, [], cancellationToken)).Targets;
        return targeters.Any(id => _npcShips.TryGetValue(id, out var npc)
            && npc.TypeId is not (10035 or 10036 or 11126) && _statics.Type(npc.TypeId)?.GroupId == policeGroup);
    }

    public ValueTask<PyValue> EjectAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (!IsInSpace(session) && (session.GetInt("stationid") ?? session.GetInt("structureid")) is > 0)
            throw MachoErrors.ThrowUserError("NoEjectingToSpaceInStation");
        return EjectPhysicalShipAsync(session, ShipIdOf(session) ?? 0, false, cancellationToken);
    }

    internal async ValueTask<PyValue> StoreVesselAsync(ClientSession session, long shipId, MaintenanceBayStorage storage, CancellationToken token)
    {
        try
        {
            return await EjectPhysicalShipAsync(session, shipId, false, token, storage);
        }
        catch (MaintenanceBayStorageException denied)
        {
            // StoreVessel uses CustomNotify for these refusals (EveJS shipService._throwMaintenanceBayUserError).
            throw denied.Refusal switch
            {
                MaintenanceBayStorageRefusal.DisallowedCargo =>
                    MachoErrors.Notice("That ship contains cargo which is not permitted in a ship maintenance bay."),
                MaintenanceBayStorageRefusal.Full => MachoErrors.Notice("There is not enough room in the ship maintenance bay."),
                _ => throw new ArgumentOutOfRangeException(nameof(denied)),
            };
        }
        catch (MachoWrappedException denied) when (denied.Error.UserErrorMessage == "CustomNotify" &&
            denied.Error.Payload is PyObjectEx { Header: PyTuple { Items.Count: > 1 } header } &&
            header.Items[1] is PyTuple { Items.Count: > 1 } args &&
            !JsSemantics.DictEntries(args.Items[1]).Any(entry =>
                entry.Key is PyStr { Value: "notify" } && entry.Value is PyStr { Value: ConcordEjectionNotice }))
        {
            return None;
        }
    }

    private async ValueTask<PyValue> EjectPhysicalShipAsync(ClientSession session, long expectedSessionShipId,
        bool exitStructure, CancellationToken cancellationToken, MaintenanceBayStorage? storage = null)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot)
            || session.CharacterId != pilot.CharacterId || session.GetInt("shipid") != expectedSessionShipId
            || !IsInSpace(session))
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (DeclineAcademyAction(pilot.CharacterId, pilot.TypeId, AcademyDecline.Eject))
            return None;
        AssertAbyssalShipSwapAllowed(session);
        CancelSafeLogoff(session);
        if (_dying.ContainsKey(pilot.ShipId) || _deaths.ContainsKey(pilot.ShipId))
            throw MachoErrors.Notice("You cannot eject while your ship is being destroyed.");
        if (await _ships.LoadAsync(pilot.CharacterId, cancellationToken) is not { } fitting || fitting.Ship.Id != pilot.ShipId)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (fitting.Ship.TypeId == CharacterShips.CapsuleTypeId)
            return storage is null ? throw MachoErrors.Notice("You are already in a capsule.") : None;
        if (fitting.Fitted.Any(module => pilot.ActiveModules.ContainsKey(module.Id)
            && _statics.Type(module.TypeId)?.EffectIds.Any(effect => _statics.Effect(effect)?.Name == Effects.EntosisLinkEffect.Name) == true))
            throw MachoErrors.Notice("You cannot eject while your Entosis Link is active.");

        await RequireShipLifecycleAsync(ShipLifecycleAction.Eject, session, null, cancellationToken);
        if (await FlownShipAsync(pilot, cancellationToken) is { } flown
            && flown.Fitted.Any(module => pilot.ActiveModules.ContainsKey(module.Id)
                && flown.World.Get(module.Id, ModuleAttributes.DisallowEarlyDeactivation) == 1))
        {
            throw MachoErrors.Notice("You cannot eject while a module that prevents ejection is active.");
        }

        var position = await PositionOfAsync(session, pilot.ShipId, cancellationToken);
        if (position is not { } place || place.SolarSystemId != pilot.SolarSystemId)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");

        double[] coordinates = [place.X, place.Y, place.Z];
        var direction = place.Direction ?? [1d, 0d, 0d];
        var shipType = _statics.Type(fitting.Ship.TypeId);
        var pose = new SpaceItem(pilot.ShipId, pilot.SolarSystemId, coordinates, direction,
            Math.Max(1d, place.Radius ?? shipType?.Attributes.GetValueOrDefault(162) ?? 0),
            shipType?.GroupId ?? 0, 0, pilot.CharacterId, fitting.Character.CorporationId,
            fitting.Character.AllianceId ?? 0, fitting.Character.FactionId ?? 0, long.MaxValue, Kind: SpaceItemKind.EjectedShip);

        var simulationFailed = false;
        PyValue? activationState = null;
        using var locationChange = session.BeginLocationChange();
        await _charges.FlushAllAsync(id).WaitAsync(cancellationToken);
        using var hullGate = await _combatLogoffGates.AcquireAsync(pilot.ShipId, cancellationToken);
        if (!_pilots.TryGetValue(id, out var current) || !ReferenceEquals(current, pilot))
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        var transition = await _transitions.ExecuteAsync(
            token => _ships.EjectAsync(pilot.CharacterId, pilot.ShipId, token,
                _spaceItems is null || storage is not null ? null : pose, storage),
            result => result is not null,
            async (result, _) =>
            {
                var ejected = result!;
                var token = CancellationToken.None;
                var abandoned = new EjectedShip(pilot.CharacterId, fitting.Character.CorporationId,
                    ejected.Ship.TypeId, pilot.SolarSystemId, OwnerAllianceId: fitting.Character.AllianceId ?? 0,
                    OwnerWarFactionId: fitting.Character.FactionId ?? 0);
                if (storage is null)
                    _ejectedShips[ejected.Ship.Id] = abandoned;
                try
                {
                    await CancelRepairsAsync(pilot, token);
                    await _charges.CloseAsync(id);
                    foreach (var moduleId in ejected.ModulesToStop)
                        await _sim.OfflineModuleAsync(id, moduleId, token);
                    if (storage is null)
                        _sim.ShipChanged(id, await PilotShipSpecAsync(ejected.EjectedSnapshot, token));
                    if (!await _sim.QueueOneWayAsync(new SimLeave(id, storage is null ? LeaveWhy.Ejected : LeaveWhy.Stored), token))
                        throw new SimUnavailableException("The simulation did not accept the ejection departure.");
                }
                catch
                {
                    _ejectedShips.TryRemove(new KeyValuePair<long, EjectedShip>(ejected.Ship.Id, abandoned));
                    session.Close();
                    throw;
                }
                finally
                {
                    hullGate.Dispose();
                }
                if (ejected.HullCollapsed)
                {
                    _sim.Destroy(ejected.Ship.Id,
                        new SimCredit(pilot.CharacterId, fitting.Character.CorporationId,
                            fitting.Character.AllianceId ?? 0, fitting.Character.FactionId ?? 0));
                }

                if (await _ships.LoadAsync(pilot.CharacterId, token) is not { } capsule
                    || capsule.Ship.Id != ejected.PilotShip.Id)
                {
                    _log?.Invoke($"the capsule of character {pilot.CharacterId} could not be loaded after ejecting");
                    simulationFailed = true;
                    session.Close();
                    return;
                }
                var refusal = await _sim.RespawnAsync(new SimRespawn(
                    id,
                    await PilotShipSpecAsync(capsule, token),
                    coordinates,
                    direction), token);
                if (refusal is not null)
                {
                    _log?.Invoke($"the simulation did not take the capsule of character {pilot.CharacterId} after ejecting: {refusal}");
                    simulationFailed = true;
                    session.Close();
                }
                else
                {
                    activationState = storage is not null
                        ? new PyLong(ejected.PilotShip.Id)
                        : new Eve.Services.Dogma.DogmaInfo(_statics).ActivationState(capsule, FileTimeNow());
                }
            },
            (result, _) =>
            {
                if (simulationFailed)
                    return Task.FromResult(false);

                var ejected = result!;
                EndTetherPilot(pilot);
                pilot.End();
                var capsulePilot = new Pilot(
                    session, pilot.CharacterId, ejected.PilotShip.Id, ejected.PilotShip.TypeId, pilot.SolarSystemId, 0);
                if (!_pilots.TryUpdate(id, capsulePilot, pilot))
                {
                    simulationFailed = true;
                    session.Close();
                    return Task.FromResult(false);
                }
                if (exitStructure)
                    session.Change(("structureid", None), ("shipid", new PyLong(ejected.PilotShip.Id)), ("locationid", new PyInt(pilot.SolarSystemId)));
                else session.Change(("shipid", new PyLong(ejected.PilotShip.Id)));
                Background(() => RefreshTetherPolicyAsync(session));
                // the pilot's ship changed in space: its battery grants go, as at a dock
                Background(() => ReleaseBatteryControlsOfLeavingPilotAsync(pilot.CharacterId, CancellationToken.None));
                return Task.FromResult(true);
            },
            async (result, _) =>
            {
                var ejected = result!;
                if (ejected.Events.Count != 0)
                {
                    session.SendNotification(
                        "OnMultiEvent", "clientID",
                        Eve.Services.Ships.ShipNotifications.MultiEvent(
                            pilot.CharacterId, pilot.ShipId, ejected.Events, FileTimeNow()));
                }
                if (storage is not null)
                {
                    var old = ejected.Ship;
                    var moved = old with
                    {
                        LocationId = storage.DestinationId,
                        Flag = storage.IsShipBay ? CharacterShips.ShipMaintenanceBayFlag : CharacterShips.ContainerFlag,
                    };
                    ShipNotifications.SendItemChange(session, new ItemChanged(moved, old.LocationId, old.Flag, old.Quantity),
                        item => Eve.Services.Dogma.DogmaInfo.RowOf(item, _statics.Type(item.TypeId)));
                }
                await ReplayProbesAsync(session);
            },
            cancellationToken,
            id);

        return transition is not null && !simulationFailed && activationState is not null
            ? activationState
            : storage is not null ? None : throw MachoErrors.Notice("Unable to eject from this ship.");
    }

    public async ValueTask<PyValue> BoardAsync(ClientSession session, long shipId, long currentShipId, CancellationToken cancellationToken)
    {
        if (_pilots.TryGetValue((ulong)session.SessionId, out var air) && air.AirParticipant)
            return await BoardAirAsync(air, session, shipId, currentShipId, cancellationToken);
        AssertAbyssalShipSwapAllowed(session);
        CancelSafeLogoff(session);
        var id = (ulong)session.SessionId;
        if (session.CharacterId is not { } characterId || currentShipId <= 0 || shipId <= 0
            || session.GetInt("shipid") != currentShipId)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        var inSpace = IsInSpace(session);
        if (inSpace && _transitions.SessionChangeActive(id))
            throw MachoErrors.ThrowUserError("PerformSessionChangeInProgress",
                ("reason", new PyStr("A session change is already in progress.")));
        if (_dying.ContainsKey(currentShipId) || _deaths.ContainsKey(currentShipId)
            || _dying.ContainsKey(shipId) || _deaths.ContainsKey(shipId))
            throw MachoErrors.Notice("The ship is being destroyed.");

        var locationId = session.GetInt("stationid") ?? session.GetInt("structureid");
        if (!inSpace)
        {
            if (locationId is not { } dockLocationId)
                throw MachoErrors.ThrowUserError("ShipNotInHangar");
            using var locationChange = session.BeginLocationChange();
            // The structure client requests fitting state for the capsule already selected by LeaveShip.
            if (shipId == currentShipId)
            {
                if (await _ships.LoadAsync(characterId, cancellationToken) is { } active
                    && active.Ship.Id == shipId && active.Ship.OwnerId == characterId
                    && active.Ship.LocationId == dockLocationId && active.Ship.Flag == ItemFlags.Hangar
                    && active.Ship.Singleton && _statics.Type(active.Ship.TypeId)?.CategoryId == 6)
                    return new Eve.Services.Dogma.DogmaInfo(_statics).ActivationState(active, FileTimeNow());
                throw MachoErrors.ThrowUserError("ShipNotInHangar");
            }
            if (await _ships.IncompleteStrategicCruiserAsync(shipId, characterId, cancellationToken) is { } incomplete)
                throw MachoErrors.Notice(incomplete);

            PyValue? dockedState = null;
            var boarding = await _transitions.ExecuteAsync(
                token => _ships.BoardDockedAsync(characterId, dockLocationId, currentShipId, shipId, token),
                result => result.Changed,
                applySimulation: null,
                applySession: async (result, _) =>
                {
                    if (await _ships.LoadAsync(characterId, CancellationToken.None) is not { } fitting || fitting.Ship.Id != shipId)
                    {
                        session.Close();
                        return false;
                    }
                    dockedState = new Eve.Services.Dogma.DogmaInfo(_statics).ActivationState(fitting, FileTimeNow());
                    var next = fitting.Ship;
                    ShipNotifications.SendItemChange(session, new ItemChanged(next, next.LocationId, next.Flag, next.Quantity),
                        item => ShipRow(item, _statics.Type(item.TypeId)));
                    ChangeActiveShip(session, next, _statics);
                    SendConsumedCapsuleRemoval(session, result.ConsumedCapsule);
                    return true;
                },
                notify: null,
                cancellationToken,
                id);
            if (boarding.MissingSkills is { } missing)
                throw await BoardingSkillErrorAsync(missing, cancellationToken);
            if (!boarding.Changed)
                throw MachoErrors.ThrowUserError("ShipNotInHangar");
            return dockedState ?? throw MachoErrors.Notice("Unable to board this ship.");
        }

        if (!_pilots.TryGetValue(id, out var currentPilot)
            || currentPilot.CharacterId != characterId
            || currentPilot.ShipId != currentShipId)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (!_ejectedShips.TryGetValue(shipId, out var abandoned)
            || abandoned.CombatLogoff || abandoned.StructureControlSessionId is not null
            || abandoned.ShipTypeId == CharacterShips.CapsuleTypeId
            || abandoned.SolarSystemId != currentPilot.SolarSystemId)
            throw MachoErrors.Notice("That ship is not available to board.");

        await RequireBoardingSkillsAsync(characterId, shipId, cancellationToken);
        await RequireShipLifecycleAsync(ShipLifecycleAction.Board, session, shipId, cancellationToken);

        var currentPosition = await PositionOfAsync(session, currentShipId, cancellationToken);
        var shipPosition = await PositionOfAsync(session, shipId, cancellationToken);
        if (currentPosition is not { } from)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        if (shipPosition is not { } to || from.SolarSystemId != to.SolarSystemId)
            throw MachoErrors.Notice("That ship is not available to board.");
        var dx = from.X - to.X;
        var dy = from.Y - to.Y;
        var dz = from.Z - to.Z;
        const double maxBoardingDistance = 6_550;
        var maxCenterDistance = maxBoardingDistance + Math.Max(0d, from.Radius ?? 0d) + Math.Max(0d, to.Radius ?? 0d);
        if (dx * dx + dy * dy + dz * dz > maxCenterDistance * maxCenterDistance)
            throw MachoErrors.ThrowUserError("GenericTooFarAway");

        if (abandoned.OwnerCharacterId != characterId && IsTargetedByAnotherPlayer(id, shipId))
            throw MachoErrors.Notice("You cannot board that ship while another pilot has it locked.");

        var simulationFailed = false;
        var nextShipTypeId = 0;
        PyValue? activationState = null;
        using var boardingChange = session.BeginLocationChange();
        await _charges.FlushAllAsync(id).WaitAsync(cancellationToken);
        using var hullClaim = await _combatLogoffGates.AcquireAsync(shipId, cancellationToken);
        if (!_ejectedShips.TryGetValue(shipId, out var available) || !ReferenceEquals(available, abandoned))
            throw MachoErrors.Notice("That ship is not available to board.");
        var transition = await _transitions.ExecuteAsync(
            token => _ships.BoardInSpaceAsync(
                characterId, currentPilot.SolarSystemId, currentShipId, shipId, abandoned.OwnerCharacterId, token, _spaceItems),
            result => result is not null,
            async (_, _) =>
            {
                // Boarding has committed. A canceled call cannot leave the previous hull active in space.
                var token = CancellationToken.None;
                try
                {
                    await CancelRepairsAsync(currentPilot, token);
                    if (await _ships.LoadAsync(characterId, token) is not { } fitting || fitting.Ship.Id != shipId)
                        throw new InvalidOperationException("The committed boarded ship could not be loaded.");

                    var spec = await PilotShipSpecAsync(fitting, token);
                    // The capsule is used up. Stored keeps the client's view for the respawn; Docked would end it.
                    if (!await _sim.QueueOneWayAsync(new SimLeave(id, LeaveWhy.Stored), token))
                        throw new SimUnavailableException("The simulation did not accept the boarding departure.");

                    var refusal = await _sim.RespawnAsync(new SimRespawn(id, spec, [to.X, to.Y, to.Z], [1.0, 0.0, 0.0]), token);
                    if (refusal is not null)
                        throw new InvalidOperationException(refusal);

                    nextShipTypeId = fitting.Ship.TypeId;
                    activationState = new Eve.Services.Dogma.DogmaInfo(_statics).ActivationState(fitting, FileTimeNow());
                }
                catch (Exception error)
                {
                    _log?.Invoke($"the simulation did not take ship {shipId} after boarding: {error.Message}");
                    simulationFailed = true;
                    session.Close();
                }
                finally
                {
                    _ejectedShips.TryRemove(new KeyValuePair<long, EjectedShip>(shipId, abandoned));
                }
            },
            async (result, _) =>
            {
                if (simulationFailed)
                    return false;

                var nextPilot = new Pilot(
                    session, characterId, shipId, nextShipTypeId, currentPilot.SolarSystemId, 0);
                EndTetherPilot(currentPilot);
                currentPilot.End();
                if (!_pilots.TryUpdate(id, nextPilot, currentPilot))
                {
                    simulationFailed = true;
                    session.Close();
                    return false;
                }
                session.Change(("shipid", new PyLong(shipId)));
                SendConsumedCapsuleRemoval(session, result?.ConsumedCapsule);
                Background(() => RefreshShipLogosAsync(session));
                await ReplayProbesAsync(session);
                Background(() => RefreshTetherPolicyAsync(session));
                // the pilot boarded another ship in space: its battery grants go, as at a dock
                Background(() => ReleaseBatteryControlsOfLeavingPilotAsync(characterId, CancellationToken.None));
                return true;
            },
            async (result, _) =>
            {
                var boarding = result!;
                if (boarding.PreviousOwnerId == characterId || InvalidateInsuranceForBoarding is not { } invalidateInsurance)
                    return;
                var boarded = new ShipBoarded(
                    boarding.ShipId,
                    boarding.PreviousOwnerId,
                    boarding.BoarderCharacterId,
                    boarding.BoarderCorporationId,
                    FileTimeNow());
                try
                {
                    await invalidateInsurance(boarded, CancellationToken.None);
                }
                catch (Exception error)
                {
                    _log?.Invoke($"insurance invalidation after ship {shipId} was boarded failed: {error.Message}");
                }
            },
            cancellationToken,
            id);

        if (transition is null || simulationFailed || activationState is null)
            throw MachoErrors.Notice("Unable to board this ship.");
        hullClaim.Dispose();
        await NotifyPilotEnteredSystemAsync(characterId, id, currentPilot.SolarSystemId);
        return activationState;
    }

    private void SendConsumedCapsuleRemoval(ClientSession session, Item? capsule)
    {
        if (capsule is null)
            return;
        var removed = capsule with { OwnerId = 0, LocationId = 0, Flag = 0, Quantity = 0 };
        ShipNotifications.SendItemChange(session,
            new ItemChanged(removed, capsule.LocationId, capsule.Flag, 0, capsule.OwnerId),
            item =>
            {
                var type = _statics.Type(item.TypeId);
                return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, 0,
                    type?.GroupId ?? 0, type?.CategoryId ?? 0);
            });
    }

    /// <summary>Selects the docked capsule and primes its inventory before announcing the active ship.</summary>
    public async ValueTask<PyValue> LeaveShipAsync(ClientSession session, long shipId, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId || session.GetInt("shipid") != shipId)
            return None;
        // shipService.js:1995-2003 treats LeaveShip in space as an ejection attempt.
        if (IsInSpace(session))
        {
            if (_pilots.TryGetValue((ulong)session.SessionId, out var pilot) &&
                pilot.CharacterId == characterId && pilot.ShipId == shipId)
                DeclineAcademyAction(characterId, pilot.TypeId, AcademyDecline.Eject);
            return None;
        }
        if ((session.GetInt("stationid") ?? session.GetInt("structureid")) is not { } dockLocationId)
            return None;
        if (_dying.ContainsKey(shipId) || _deaths.ContainsKey(shipId))
            throw MachoErrors.Notice("The ship is being destroyed.");

        using var locationChange = session.BeginLocationChange();
        await _statics.EnsureTypesAsync([CharacterShips.CapsuleTypeId], cancellationToken);
        var (capsule, _) = await _transitions.ExecuteAsync(
            token => _ships.LeaveShipAsync(characterId, dockLocationId, shipId, token),
            result => result.Capsule is not null,
            applySimulation: null,
            applySession: (result, _) =>
            {
                var next = result.Capsule!;
                if (result.Created)
                    ShipNotifications.SendItemChange(session, new ItemChanged(next, 0, 0, 0),
                        item => ShipRow(item, _statics.Type(item.TypeId)));
                if (next.Id != shipId)
                    ChangeActiveShip(session, next, _statics);
                return Task.FromResult(true);
            },
            notify: null,
            cancellationToken,
            (ulong)session.SessionId);
        return capsule is null ? None : InventoryWire.Id(capsule.Id);
    }

    internal static void ChangeActiveShip(ClientSession session, Item ship, DogmaStatic statics) =>
        session.Change(("shipid", new PyLong(ship.Id)), ("shipTypeID", new PyInt(ship.TypeId)),
            ("shipName", new PyStr(ship.CustomName ?? statics.Type(ship.TypeId)?.Name ?? "Ship")));

    private static ItemRow ShipRow(Item ship, TypeDef? type) =>
        new(ship.Id, ship.TypeId, ship.OwnerId, ship.LocationId, ship.Flag, -1, type?.GroupId ?? 0, type?.CategoryId ?? 0);

    private static PyDict ChangedFrom(SpaceMove moved) =>
        new([new(new PyInt(3), InventoryWire.Id(moved.PreviousLocationId)), new(new PyInt(4), new PyInt(moved.PreviousFlag))]);

    /// <summary>Tells the client to let go of every object bound to the place it is leaving, and lets them go on this side too.</summary>
    private void ReleaseBoundObjects(ClientSession session)
    {
        foreach (var oid in session.BoundOids)
        {
            session.SendNotification("OnMachoObjectDisconnect", "+clientID", new PyStr(oid), new PyLong(session.ClientId), None);
            if (Registry is not null)
            {
                Registry.UnregisterBoundObject(oid, session);
            }
            else
            {
                session.ForgetBoundObject(oid);
            }
        }
    }

    private bool IsShipInventory(ClientSession session, string oid, long shipId) =>
        Registry?.Lookup(oid, session) is IShipInventoryBinding inventory && inventory.IsShipInventory(oid, session, shipId);

    private bool IsSolarSystemBallpark(ClientSession session, string oid, int system) =>
        Registry is { } registry && registry.Lookup(oid, session) is BeyonceService &&
        Binding.PlaceOf(registry.GetBoundObjectParams(oid) ?? None) == system;

    private List<Func<CancellationToken, ValueTask>> DetachLocationBindings(ClientSession session, long shipId, int? structureSystem) =>
        DetachBoundObjects(session, oid =>
            !IsShipInventory(session, oid, shipId) &&
            !(structureSystem is { } system &&
                (IsSolarSystemBallpark(session, oid, system) ||
                 Registry?.Lookup(oid, session) is IShipInventoryBinding inventory &&
                     inventory.IsSolarSystemInventory(oid, session, system))));

    public Task ReleasePodBindingsAsync(ClientSession session, bool notify) =>
        CompleteBoundObjectReleasesAsync(DetachBoundObjects(session, notify: notify), CancellationToken.None);

    private List<Func<CancellationToken, ValueTask>> DetachBoundObjects(ClientSession session, Func<string, bool>? shouldDetach = null, bool notify = true)
    {
        var receipts = new List<Func<CancellationToken, ValueTask>>();
        foreach (var oid in session.BoundOids)
        {
            // The client caches these monikers across moves, including by planet ID and war owner.
            if (Registry?.Lookup(oid, session) is FleetObjectService or
                { Name: "corpRegistry" or "skillHandler" or "agentMgr" or "planetMgr" or "warRegistry" })
                continue;
            if (shouldDetach is not null && !shouldDetach(oid))
                continue;
            if (notify)
                session.SendNotification("OnMachoObjectDisconnect", "+clientID", new PyStr(oid), new PyLong(session.ClientId), None);
            if (Registry is null) session.ForgetBoundObject(oid);
            else if (Registry.DetachBoundObject(oid, session) is { } receipt) receipts.Add(receipt);
        }
        return receipts;
    }

    private static async Task CompleteBoundObjectReleasesAsync(IEnumerable<Func<CancellationToken, ValueTask>> receipts, CancellationToken ct)
    {
        foreach (var receipt in receipts) await receipt(ct).ConfigureAwait(false);
    }

    // ── what the pilot does ──────────────────────────────────────────────────

    public Func<long, CancellationToken, Task<int>>? ReadKillMarksAsync { get; set; }

    public void DisplayKillMarks(long shipId, int count) =>
        _sim.SetSlimField(shipId, "kills", new SimSlimInt(count));

    /// <summary>The client bound a ballpark; wait until the simulation delivers its scene before answering the bind RPC.</summary>
    public async ValueTask<bool> BindAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (!IsInSpace(session) && !IsStructureObserver(session))
            return false;

        var gate = _ballparkBindGates.GetValue(session, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _pilots.TryGetValue((ulong)session.SessionId, out var pilot);
            if (PrepareBeltsForBindAsync is { } prepare &&
                pilot is not null && pilot.SimulationScene.InstanceId == 0 &&
                SolarSystemOf(session) is { } system)
            {
                var preparedAtUndock = pilot.PreparedNaturalBeltsSystem == system;
                pilot.PreparedNaturalBeltsSystem = 0;
                if (!preparedAtUndock)
                    await prepare(system, cancellationToken).ConfigureAwait(false);
            }
            if (!IsStructureObserver(session) && ReadKillMarksAsync is { } readMarks && _pilots.TryGetValue((ulong)session.SessionId, out var active))
            {
                var count = await readMarks(active.ShipId, cancellationToken).ConfigureAwait(false);
                await _sim.QueueOneWayAsync(new SimSetSlimField(active.ShipId, "kills", new SimSlimInt(count)), cancellationToken);
            }
            var reply = await _sim.BindAsync((ulong)session.SessionId, cancellationToken).ConfigureAwait(false);
            if (!reply.Accepted)
                _log?.Invoke($"ballpark bind for session {session.SessionId} was refused: {reply.Reason}");
            else if (pilot is not null && !IsStructureObserver(session) &&
                _pilots.TryGetValue((ulong)session.SessionId, out var current) && ReferenceEquals(current, pilot))
            {
                pilot.BallparkBound = true;
                session.AfterResponse(() => CompleteUndockBind(pilot));
            }
            return reply.Accepted;
        }
        finally
        {
            gate.Release();
        }
    }

    public void UpdateState(ClientSession session)
    {
        if (IsInSpace(session) || IsStructureObserver(session))
            _sim.UpdateState((ulong)session.SessionId);
    }

    internal Task UpdateStateAsync(ClientSession session, CancellationToken cancellationToken) =>
        IsInSpace(session) || IsStructureObserver(session)
            ? _sim.QueueOneWayAsync(new SimUpdateState((ulong)session.SessionId), cancellationToken)
            : Task.CompletedTask;

    /// <summary>
    /// A movement command. The first one the simulation accepts while the undocking protection lasts ends it (whatever the command is, stopping
    /// included): the client is told after the update the simulation sent for the command, which is the order the reference keeps
    /// (<see cref="OnReceived"/>). A command the simulation refuses costs the pilot nothing.
    /// </summary>
    public void Command(ClientSession session, byte code, params double[] args)
    {
        if (CanSendCommand(session, code, args))
            _sim.Command((ulong)session.SessionId, code, args);
    }

    internal async Task StartMobileJumpAsync(ClientSession session, long unit, CancellationToken ct)
    {
        if (!CanSendCommand(session, SimCommands.MobileMicroJump, [unit]) ||
            !(await _sim.CommandAsync((ulong)session.SessionId, SimCommands.MobileMicroJump, [unit], ct)).Accepted)
            throw MachoErrors.Notice("The Mobile Micro Jump Unit cannot move your ship right now.");
    }

    internal Task QueueCommandAsync(ClientSession session, byte code, CancellationToken cancellationToken, params double[] args) =>
        CanSendCommand(session, code, args)
            ? _sim.QueueOneWayAsync(new SimCommand((ulong)session.SessionId, code, args), cancellationToken)
            : Task.CompletedTask;

    internal async Task FollowForFleetRegroupAsync(ClientSession session, long targetShipId, CancellationToken cancellationToken)
    {
        const double approachRange = 50;
        double[] follow = [targetShipId, approachRange];
        try
        {
            if (!CanSendCommand(session, SimCommands.FollowBall, follow))
                return;
        }
        catch (MachoWrappedException)
        {
            // An unavailable follower does not prevent other members from regrouping.
            return;
        }

        var reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.FollowBall, follow, cancellationToken);
        if (reply.Accepted)
        {
            try
            {
                await QueueCommandAsync(session, SimCommands.SetSpeedFraction, cancellationToken, 1);
            }
            catch (MachoWrappedException)
            {
                // The follower changed state while the simulation processed the approach.
            }
        }
    }

    private bool CanSendCommand(ClientSession session, byte code, double[] args)
    {
        RequirePublicMoveSettled(session);
        if (IsStructureObserver(session))
        {
            if (IsMovementOrder(code, args)) throw MachoErrors.Notice("A controlled structure cannot move.");
            return true;
        }
        CancelSafeLogoff(session);
        if (_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {

            if (IsMovementOrder(code, args) && TournamentRestricted?.Invoke(pilot.CharacterId, TournamentRestriction.Move) == true)
                throw MachoErrors.Notice("Movement is restricted by the tournament referee.");
            if (IsMovementOrder(code, args) && Buffs.IsImmobile(pilot.ShipId, _nowUnixMs()))
            {
                _log?.Invoke($"movement command {code} of session {session.SessionId} refused: the ship is held still by a fleet grant");
                return false;
            }
            return true;
        }
        return false;
    }

    /// <summary>A movement order that takes the ship somewhere: a speed above zero, a direction, a target to follow or orbit, or an alignment.</summary>
    private static bool IsMovementOrder(byte code, double[] args) => code switch
    {
        SimCommands.SetSpeedFraction => args.Length > 0 && args[0] > 0,
        SimCommands.GotoDirection or SimCommands.FollowBall or SimCommands.Orbit
            or SimCommands.AlignTo or SimCommands.ApproachBookmark or SimCommands.MobileMicroJump => true,
        _ => false,
    };

    /// <summary>The effect of a module is offensive: it damages, jams, webs, paints or scrambles another ship (the attacks the crimewatch and the safety judge).</summary>
    private static bool IsOffensive(SimEffect package) =>
        package.Turret is not null || package.Action is SimAction.Strike or SimAction.Doomsday || package.Action is SimAction.Remote { What: SimRemote.Neutralize or SimRemote.Drain or SimRemote.Web or SimRemote.Paint or SimRemote.Damp { RangePercent: < 0 } or SimRemote.Damp { ResolutionPercent: < 0 } or SimRemote.Damp { GravimetricStrengthPercent: < 0 } or SimRemote.Damp { LadarStrengthPercent: < 0 } or SimRemote.Damp { MagnetometricStrengthPercent: < 0 } or SimRemote.Damp { RadarStrengthPercent: < 0 } or SimRemote.Scramble or SimRemote.Jam or SimRemote.Disrupt { RangePercent: < 0 } or SimRemote.Disrupt { FalloffPercent: < 0 } or SimRemote.Disrupt { TrackingPercent: < 0 } or SimRemote.GuidanceDisrupt { VelocityPercent: < 0 } or SimRemote.GuidanceDisrupt { DelayPercent: > 0 } or SimRemote.GuidanceDisrupt { AoeVelocityPercent: < 0 } or SimRemote.GuidanceDisrupt { AoeCloudPercent: > 0 } };

    private void RestoreInvulnerability(Pilot pilot, SimNotify notice, PyTuple? args)
    {
        if (args?.Items is not [var ship, PyLong deadline, _] || WireRead.Whole(ship) != pilot.ShipId)
            return;
        lock (pilot)
        {
            var remaining = deadline.Value - FileTimeNow();
            if (remaining <= 0) return;
            pilot.RestoreProtection(deadline.Value);
            ArmProtection(pilot, TimeSpan.FromTicks(remaining));
            Forward(pilot.Session, notice, args);
        }
    }

    private bool EndInvulnerability(Pilot pilot, bool keepsJumpCloak = false, Action? expiry = null)
    {
        lock (pilot)
        {
            if (expiry is not null && !ReferenceEquals(pilot.CancelExpiry, expiry))
                return false;
            if (keepsJumpCloak && pilot.JumpCloak)
                return false;

            var hasProtection = pilot.InvulnerableUntil > FileTimeNow() || pilot.JumpCloak || pilot.CancelExpiry is not null;
            if (!pilot.End() || !hasProtection)
                return false;

            if (pilot.JumpCloak)
                pilot.Session.SendNotification("OnJumpCloakCancelled", "shipid", InventoryWire.Id(pilot.ShipId));
            pilot.Session.SendNotification("OnInvulnCancelled", "shipid", InventoryWire.Id(pilot.ShipId));
            TetherProtectionEnded(pilot);
            return true;
        }
    }

    /// <summary>The time is up and the pilot has not flown the ship: the client is told, as when a movement ends it.</summary>
    private readonly LocalTimers _timers;
    private readonly bool _ownsTimers;
    private long _protectionTimers;

    /// <summary>Ends the pilot's protection after <paramref name="span"/> unless it has ended before (every pilot's timer has a key of its own, so a ship that jumped does not cancel the timer of the one that arrived).</summary>
    private void ArmProtection(Pilot pilot, TimeSpan span)
    {
        var key = $"space.protection:{Interlocked.Increment(ref _protectionTimers)}";
        Action cancel = () => _timers.Cancel(key);
        pilot.CancelExpiry = cancel;
        _timers.Set(key, span, () => ProtectionRanOut(pilot, cancel));
    }

    private void ProtectionRanOut(Pilot pilot, Action expiry)
    {
        try
        {
            if (_pilots.TryGetValue((ulong)pilot.Session.SessionId, out var current) && ReferenceEquals(current, pilot))
            {
                EndInvulnerability(pilot, expiry: expiry);
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"the end of the protection of session {pilot.Session.SessionId} could not be told: {error.Message}");
        }
    }
}
