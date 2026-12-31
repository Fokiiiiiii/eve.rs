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
using Eve.Services.Space.Scanning;
using Eve.Ships;
using Eve.Space;
using Eve.Universe;
using ModuleAttributes = Eve.Services.Space.Effects.ModuleAttributes;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    // miningRuntime.js and salvagerRuntime.js allow one metre at activation and at the cycle boundary.
    internal const double ModuleWorkRangeGrace = 1;

    public ILookup<long, ActiveModuleEffect>? ActiveEffects(ClientSession session, long shipId) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) && ReferenceEquals(pilot.Session, session)
        && pilot.ShipId == shipId && !pilot.EffectCycles.IsEmpty
            ? pilot.EffectCycles.ToLookup(entry => entry.Key.ModuleId, entry => entry.Value)
            : null;

    private void TrackModuleEffect(Pilot pilot, IReadOnlyList<PyValue> args)
    {
        if (args.Count < 9 || args[5] is not PyTuple { Items.Count: >= 7 } environment
            || ReadEffectInteger(environment.Items[2]) != pilot.ShipId)
            return;
        var moduleId = ReadEffectInteger(args[0]);
        var effect = ReadEffectInteger(args[1]);
        if (moduleId <= 0 || effect is <= 0 or > int.MaxValue)
            return;
        var effectId = (int)effect;
        if (ReadEffectInteger(args[4]) == 0)
        {
            pilot.EffectCycles.TryRemove((moduleId, effectId), out _);
            if (pilot.Overheated.ContainsKey(moduleId) && _statics.Effect(effectId)?.Category == EffectDef.Overload)
                pilot.Overheated.TryRemove(moduleId, out _);
            return;
        }

        // RefreshItemEffects expects the first seven environment fields, with timing at offsets 7 through 9.
        var state = Py.Tuple([.. environment.Items.Take(7), args[6], args[7], args[8]]);
        pilot.EffectCycles[(moduleId, effectId)] = new ActiveModuleEffect(effectId, state);
    }

    private static long ReadEffectInteger(PyValue value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyBool flag => flag.Value ? 1 : 0,
        _ => 0,
    };

    /// <summary>The Warp Disruption Field Generator's group (SDE 899; the effect <c>warpDisruptSphere</c>).</summary>
    private const int WarpDisruptFieldGeneratorGroup = 899;

    /// <summary>The in-game refusal for anchoring near a Jovian stargate (client message 669713, en-us).</summary>
    private const string JovianAnchorNotice = "Cannot be anchored due to gravitational anomalies in the vicinity of an ancient Jovian stargate.";

    /// <summary>
    /// Whether a character is in a fleet, as the host's fleet store has it (the cynosural field generator's rule). Null when the host has no fleets, which
    /// refuses the lighting: no fleet is assumed.
    /// </summary>
    public Func<long, CancellationToken, Task<bool>>? IsInFleetAsync { get; set; }

    /// <summary>Whether a system is jammed for the standard cynosural fields (the structures' cyno jammer, E-03): a field is refused there. Null: no jammer.</summary>
    public Func<long, CancellationToken, ValueTask<bool>>? CynoJammedAsync { get; set; }

    /// <summary>
    /// An order about the ship's targets. The simulation keeps the locks (a lock takes time, and ends when either ship warps or goes); this asks and
    /// hears back. An accepted lock ends the undocking protection and sends one cancellation notice. One order of a pilot is asked
    /// at a time (the answers are matched by what was asked).
    /// </summary>
    public async Task<TargetingResult?> OrderAsync(ClientSession session, TargetingOrder order, IReadOnlyList<long> targets, CancellationToken cancellationToken)
    {
        RequirePublicMoveSettled(session);
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot))
        {
            return null;
        }
        if (order == TargetingOrder.Lock && TournamentRestricted?.Invoke(pilot.CharacterId, TournamentRestriction.Lock) == true)
            throw MachoErrors.Notice("Target locking is restricted by the tournament referee.");
        var gate = _targeting.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync(id, (byte)order, [.. targets.Select(target => (double)target)], cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"targeting of session {session.SessionId}: {error.Message}");
            throw;
        }
        finally
        {
            gate.Release();
        }
        if (!reply.Accepted)
        {
            return TargetingResult.Refusal(reply.Reason ?? "REFUSED", reply.TargetType, reply.DesiredRange, reply.ActualDistance);
        }

        if (order == TargetingOrder.Clear)
            pilot.TargetLocks.Clear();
        else if (order is TargetingOrder.Cancel or TargetingOrder.Remove)
        {
            foreach (var target in targets)
                pilot.TargetLocks.TryRemove(target, out _);
        }
        if (order is not (TargetingOrder.Targeters or TargetingOrder.Clear))
        {
            foreach (var target in reply.Targets)
                if (target > 0) pilot.TargetLocks[target] = TargetLockState.Locked;
        }

        if (order == TargetingOrder.Lock)
        {
            CancelSafeLogoff(session, reasonCode: null, failedConditions: ["UI/Inflight/SafeLogoff/SafeLogoffCantTargetLockBody"]);
            foreach (var targetId in targets)
            {
                // An immediate OnTarget add may have arrived before the pending reply.
                if (reply.Pending && targetId > 0)
                    pilot.TargetLocks.TryAdd(targetId, TargetLockState.Pending);
                var target = _pilots.Values.FirstOrDefault(other => other.ShipId == targetId);
                if (target is not null)
                    CancelSafeLogoff(target.Session, reasonCode: null, failedConditions: ["UI/Inflight/SafeLogoff/SafeLogoffCantBeTargetLockedBody"]);
            }
            if (!IsStructureObserver(session) && !EndInvulnerability(pilot))
                session.SendNotification("OnInvulnCancelled", "shipid", InventoryWire.Id(pilot.ShipId));
        }
        return new TargetingResult(true, reply.Pending, reply.Targets);
    }

    /// <summary>The name of the effect an effect id of the static data names (the superweapon route names the effect by its id), or null when there is none.</summary>
    public string? EffectNameOf(long effectId) => effectId is > 0 and <= int.MaxValue ? _statics.Effect((int)effectId)?.Name : null;

    public Func<ClientSession, ShipSnapshot, CancellationToken, ValueTask<ShipSnapshot?>>? StructureDogmaOf { get; set; }

    public Func<long, long, CancellationToken, Task<WeaponTargetContext>>? StructureWeaponTargetContextOf { get; set; }

    /// <summary>
    /// Starts an effect of a module. The dogma engine works out the package (the cycle, its cost, the ship's numbers with and without the effect) and the
    /// simulation runs it; an effect it accepts ends the undocking protection, as a movement does. A module order is asked one at a time for a pilot.
    /// </summary>
    /// <summary>
    /// Starts an effect of a module of the pilot's ship. <paramref name="aim"/> is the point a point-targeted effect is aimed at (an offset from the ship's centre), or null.
    /// </summary>
    /// <summary>
    /// Whether an activation or deactivation of a module is refused for want of the control grant of the POS battery it names (set by the space containers,
    /// which hold the grants). A module that is not a player-controlled battery is not this check's, and the ship's own refusal stands.
    /// </summary>
    public Func<ClientSession, long, CancellationToken, Task<bool>>? BatteryControlRefused { get; set; }

    private static void ReportNoCharges(ShipSnapshot snapshot, long moduleId, string source, SimTurretCharge? sent = null)
    {
        var module = snapshot.Fitted.FirstOrDefault(item => item.Id == moduleId);
        var charge = module is null ? null : snapshot.ChargeOf(module);
        var found = charge is null ? "none" : $"item:{charge.Id},type:{charge.TypeId},quantity:{charge.Quantity}";
        var packaged = sent is null ? "none" : $"type:{sent.TypeId},quantity:{sent.Rounds},perCycle:{sent.PerCycle}";
        Console.Error.WriteLine($"eve-host: NoCharges source={source} module={moduleId} slot={module?.Flag} found={found} sent={packaged}");
    }

    public Func<long, CancellationToken, Task<bool>>? IsSystemFullyCorruptedAsync { get; set; }

    public async ValueTask<string?> CheckModuleSecurityAsync(long solarSystemId, SecurityClass securityClass,
        Func<int, double> attribute, CancellationToken cancellationToken)
    {
        var refusal = ModuleRestrictions.Check(securityClass, attribute);
        if (refusal is not null && IsSystemFullyCorruptedAsync is { } fullyCorrupted
            && ModuleRestrictions.Check(securityClass, attribute, fullyCorrupted: true) is null
            && await fullyCorrupted(solarSystemId, cancellationToken))
            return null;
        return refusal;
    }

    public async Task<ModuleResult?> ActivateAsync(ClientSession session, long moduleId, string effectName, long targetId, int repeat, CancellationToken cancellationToken, IReadOnlyList<double>? aim = null, IReadOnlyList<double>? aimEnd = null)
    {
        RequirePublicMoveSettled(session);
        if (IsControlTowerOnlineEffect(effectName) && ControlTowerModuleOperation is { } towerOperation
            && await towerOperation(session, moduleId, true, cancellationToken).ConfigureAwait(false) is { } towerResult)
            return towerResult;
        // the client's "Unanchor Structure" (menusvc.UnanchorStructure) is this effect, not a posMgr call
        if ((effectName == "1023" || string.Equals(effectName, "anchorLiftForStructures", StringComparison.OrdinalIgnoreCase)) &&
            ControlTowerUnanchor is { } unanchorTower)
        {
            await unanchorTower(session, moduleId, cancellationToken).ConfigureAwait(false);
            return ModuleResult.Done;
        }
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot) || session.CharacterId is not { } characterId)
        {
            return IsStructureObserver(session) ? ModuleResult.Refusal("REFUSED") : null;
        }
        var structureObserver = IsStructureObserver(session);
        // Read the fit only after earlier cycle charge counts have committed.
        await _charges.FlushAsync(id).ConfigureAwait(false);
        if (await ModuleShipAsync(pilot, cancellationToken) is not { } snapshot)
        {
            return structureObserver || session.GetInt("shipid") != pilot.ShipId ? ModuleResult.Refusal("REFUSED") : null;
        }
        CancelSafeLogoff(session, reasonCode: null, failedConditions: ["UI/Inflight/SafeLogoff/SafeLogoffCantHaveActiveModulesBody"]);

        if (pilot.Repairs.ContainsKey(moduleId) && snapshot.Fitted.FirstOrDefault(m => m.Id == moduleId) is { } repairing)
        {
            return ModuleResult.Refusal("MODULE_REPAIRING", repairing.TypeId, _statics.Type(repairing.TypeId)?.Name ?? "");
        }
        // where the module may be used (the client's dogmaLM refuses before it works out anything)
        if (snapshot.Fitted.Any(m => m.Id == moduleId)
            && _systems.Get(pilot.SolarSystemId) is { } place
            && await CheckModuleSecurityAsync(pilot.SolarSystemId, Security.ClassFromLevel(place.Security),
                attribute => snapshot.World.Get(moduleId, attribute), cancellationToken) is { } forbidden)
        {
            throw MachoErrors.ThrowUserError(forbidden);
        }

        if (snapshot.Fitted.FirstOrDefault(m => m.Id == moduleId) is { } cynoModule
            && _statics.Type(cynoModule.TypeId)?.GroupId == Eve.Services.Space.Effects.CynoFieldTypes.GeneratorGroup)
        {

            if (IsInFleetAsync is not { } inFleet || !await inFleet(pilot.CharacterId, cancellationToken).ConfigureAwait(false))
            {
                return ModuleResult.Refusal("CYNO_NOT_IN_FLEET", cynoModule.TypeId, _statics.Type(cynoModule.TypeId)?.Name ?? "");
            }
            // a jammer of the system refuses the standard field (the covert one is immune); checked before the security rule, so both are reachable
            if (CynoJammedAsync is { } jammed && Eve.Services.Space.Effects.CynoFieldTypes.FieldTypeOf(cynoModule.TypeId) != Eve.Services.Space.Effects.CynoFieldTypes.CovertFieldType
                && await jammed(pilot.SolarSystemId, cancellationToken))
            {
                return ModuleResult.Refusal("CYNO_JAMMED", cynoModule.TypeId, _statics.Type(cynoModule.TypeId)?.Name ?? "");
            }
            if (_systems.Get(pilot.SolarSystemId) is { } cynoPlace && Security.IsHighSecOrHigher(Security.ClassFromLevel(cynoPlace.Security)))
            {
                throw MachoErrors.ThrowUserError(ModuleRestrictions.CantInHighSecSpace);
            }
            // the client's disallowCyno flag (its refusal is CannotLightCynoInSystem, eveuniverse/solar_systems.py), checked after the security rule as the client does
            if (_systems.Get(pilot.SolarSystemId) is { DisallowCyno: true })
            {
                throw MachoErrors.ThrowUserError("CannotLightCynoInSystem");
            }
        }
        // a warp disruption field generator anchors a warp bubble: none near a Jovian stargate (the client's deployBlocker, blockAnchorWarpBubbles,
        // range 100000000 m; the text is the client's message 669713)
        if (GateRules is not null && snapshot.Fitted.FirstOrDefault(m => m.Id == moduleId) is { } fieldModule
            && _statics.Type(fieldModule.TypeId)?.GroupId == WarpDisruptFieldGeneratorGroup
            && await PositionOfAsync(session, pilot.ShipId, cancellationToken) is { } at
            && GateRules.GateBlocking(pilot.SolarSystemId, at.X, at.Y, at.Z, Eve.Services.Space.Gates.AnchorKind.WarpBubble) is not null)
        {
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(JovianAnchorNotice)));
        }
        // a module that may not be used on warp (disallowActivateOnWarp) is refused while the ship aligns to warp or is in it: the host's warp state
        if (snapshot.Fitted.FirstOrDefault(m => m.Id == moduleId) is { } warpModule
            && snapshot.World.Item(moduleId) is { State: >= ItemState.Online }
            && ModuleRestrictions.CheckWarp(attribute => snapshot.World.Get(moduleId, attribute), IsWarping(session)) is { } warpRefusal)
        {
            return ModuleResult.Refusal(warpRefusal, warpModule.TypeId, _statics.Type(warpModule.TypeId)?.Name ?? "");
        }
        // an entosis link works on a sovereignty hub only, and only for a capsuleer of an alliance (EVE.js resolveEntosisLinkActivation: the target is
        // checked before the membership); the simulation keeps the lock and the reach
        if (targetId > 0 && string.Equals(effectName, Eve.Services.Space.Effects.EntosisLinkEffect.Name, StringComparison.OrdinalIgnoreCase)
            && snapshot.Fitted.FirstOrDefault(m => m.Id == moduleId) is { } entosisModule)
        {
            var entosisName = _statics.Type(entosisModule.TypeId)?.Name ?? "";
            var hub = IsSovereigntyHubAsync is { } isHub && await isHub(pilot.SolarSystemId, targetId, cancellationToken).ConfigureAwait(false);
            if (!hub)
            {
                return ModuleResult.Refusal("ENTOSIS_TARGET_NOT_SOV_HUB", entosisModule.TypeId, entosisName);
            }
            if ((session.GetInt("allianceid") ?? 0) <= 0)
            {
                return ModuleResult.Refusal("ALLIANCE_MEMBERSHIP_REQUIRED", entosisModule.TypeId, entosisName);
            }
        }
        // a transport field carries the capsuleer ships of the system and holds the capitals among them: the host lists them (the ships of a system are its own)
        await _statics.EnsureTypesAsync(_pilots.Values.Select(other => other.TypeId), cancellationToken).ConfigureAwait(false);
        var neighbours = _pilots.Values
            .Where(other => other.Session.SessionId != session.SessionId && other.SolarSystemId == pilot.SolarSystemId)
            .Select(other => new TransportNeighbour(other.ShipId, _statics.Type(other.TypeId) is { } type && ShipSnapshot.CapitalGroupIds.Contains(type.GroupId)))
            .ToList();
        var made = ModulePackages.Of(snapshot.WithNeighbours(neighbours), _statics, moduleId, effectName, targetId, repeat,
            aim, aimEnd, AutoReloadsOf(pilot), overheated: pilot.Overheated.ContainsKey(moduleId));
        if (made.Effect is not { } package)
        {
            if (BatteryControlRefused is { } batteryRefused && await batteryRefused(session, moduleId, cancellationToken).ConfigureAwait(false))
                return ModuleResult.Refusal("STARBASE_CONTROL_REQUIRED");
            if (made.Reason == "NO_AMMO")
                ReportNoCharges(snapshot, moduleId, "host");
            return ModuleResult.Refusal(made.Reason ?? "REFUSED", made.ModuleType, made.ModuleName);
        }

        // EVE.js checks force-field containment before it begins a command burst's immediate activation cycle. The
        // cycle settlement check below still covers a ship that enters a field while the burst is running.
        if (package.Action is SimAction.Charged { Action: SimAction.CommandBurst }
            && CommandBurstSourceInForceFieldAsync is { } sourceInForceField
            && await sourceInForceField(session, pilot.ShipId, pilot.SolarSystemId, cancellationToken).ConfigureAwait(false))
        {
            return ModuleResult.Refusal("SHIP_IN_FORCE_FIELD", made.ModuleType, made.ModuleName);
        }

        if (pilot.SimulationScene.InstanceId > 0 && AbyssalRestrictedAction(package.Action) is { } abyssalRefusal)
            return ModuleResult.Refusal(abyssalRefusal, made.ModuleType, made.ModuleName);

        // a mining laser mines the family of its rock only (EVE.js isFamilyCompatibleWithYield): an ore laser takes ore, an ice laser takes ice
        var isHarvesting = package.Action is SimAction.Mining or SimAction.Salvage;
        var workTargetType = isHarvesting && TypeOfSpaceItemAsync is { } typeOfSpaceItem
            ? await typeOfSpaceItem(package.TargetId, cancellationToken).ConfigureAwait(false)
            : null;
        if (package.Action is SimAction.Mining mining && workTargetType is { } rockTypeId)
        {
            await _statics.EnsureTypesAsync([rockTypeId], cancellationToken).ConfigureAwait(false);
            var rock = _statics.Type(rockTypeId);
            byte? rockFamily = rock is null || !MiningTargets.IsMineable(_statics, rock) ? null
                : MiningTargets.IsGasCloud(_statics, rock) ? SimMiningFamilies.Gas
                : _statics.GroupName(rock.GroupId).Equals("Ice", StringComparison.OrdinalIgnoreCase) ? SimMiningFamilies.Ice
                : SimMiningFamilies.Ore;
            if (rockFamily != mining.Family)
            {
                return ModuleResult.Refusal("TARGET_INVALID_FOR_MODULE", made.ModuleType, made.ModuleName);
            }
            // a crystal in the laser takes only the asteroids its list names (EVE.js isCrystalTargetCompatibleWithYield)
            if (snapshot.Fitted.FirstOrDefault(m => m.Id == moduleId) is { } laser && snapshot.ChargeOf(laser) is { Quantity: > 0 } crystal)
            {
                await _statics.EnsureTypesAsync([crystal.TypeId], cancellationToken).ConfigureAwait(false);
                var listId = _statics.AttributeId("specializationAsteroidTypeList") is { } listAttribute && _statics.Type(crystal.TypeId) is { } crystalType
                    ? (int)crystalType.Attributes.GetValueOrDefault(listAttribute, 0d)
                    : 0;
                if (!await _statics.TypeListNamesAsync(listId, rockTypeId, cancellationToken).ConfigureAwait(false))
                {
                    return ModuleResult.Refusal("CHARGE_NOT_COMPATIBLE", made.ModuleType, made.ModuleName);
                }
            }
        }

        async Task<ModuleResult?> CheckReachAsync(double range, int? targetType)
        {
            var measured = await _sim.CommandAsync(id, SimCommands.Measure, [package.TargetId], cancellationToken);
            if (!measured.Accepted || measured.Distance is not { } distance || !double.IsFinite(distance))
                return ModuleResult.Refusal("TARGET_NOT_FOUND", made.ModuleType, made.ModuleName);
            if (distance <= range + ModuleWorkRangeGrace)
                return null;
            return ModuleResult.Refusal("TARGET_OUT_OF_RANGE", made.ModuleType, made.ModuleName) with
            {
                TargetType = targetType ?? 0, ShipType = snapshot.Ship.TypeId,
                DesiredRange = range, ActualDistance = distance, EffectName = effectName,
            };
        }

        if (isHarvesting && await CheckReachAsync(snapshot.World.Get(moduleId, ModuleAttributes.MaxRange), workTargetType) is { } outOfReach)
            return outOfReach;

        // a tractor beam pulls a wreck or a can only when the pilot may take from it (EVE.js hasTractorLootRight); the simulation has the target's place, not the rights
        if (package.Action is SimAction.Tractor)
        {
            bool? mayPull = MayPullAsync is { } mayPullCheck
                ? await mayPullCheck(characterId, package.TargetId, cancellationToken).ConfigureAwait(false)
                : false;
            if (mayPull is false)
            {
                return ModuleResult.Refusal("TARGET_LOOT_RIGHTS_REQUIRED", made.ModuleType, made.ModuleName);
            }
        }

        var targetPilot = _pilots.Values.FirstOrDefault(other => other.ShipId == package.TargetId);
        var attack = IsOffensive(package);
        var offlineCombatTarget = !structureObserver && attack
            ? await OfflineCombatLogoffShipOfAsync(package.TargetId, pilot.SolarSystemId, cancellationToken).ConfigureAwait(false)
            : null;
        var targetCharacterId = targetPilot?.CharacterId ?? offlineCombatTarget?.OwnerCharacterId ?? 0;
        var securityClass = _systems.Get(pilot.SolarSystemId) is { } system
            ? Security.ClassFromLevel(system.Security)
            : (SecurityClass?)null;
        AggressionRequest? assistanceRequest = null;
        Func<AggressionRequest, CancellationToken, Task>? recordAssistance = null;
        var assistanceAction = package.Action is SimAction.Charged charged ? charged.Action : package.Action;
        var assistance = package.TargetId != pilot.ShipId && assistanceAction is SimAction.Remote
        {
            What: SimRemote.Repair or SimRemote.MutadaptiveRepair or SimRemote.Transfer
                or SimRemote.Damp { RangePercent: >= 0, ResolutionPercent: >= 0, GravimetricStrengthPercent: >= 0, LadarStrengthPercent: >= 0, MagnetometricStrengthPercent: >= 0, RadarStrengthPercent: >= 0 }
                or SimRemote.Disrupt { RangePercent: >= 0, FalloffPercent: >= 0, TrackingPercent: >= 0 }
        };
        var targetNpc = _npcShips.GetValueOrDefault(package.TargetId);
        var targetTypeId = targetPilot?.TypeId ?? offlineCombatTarget?.ShipTypeId ?? targetNpc?.TypeId;
        var npcAttack = !structureObserver && attack && targetPilot is null && offlineCombatTarget is null
            && targetNpc?.SolarSystemId == pilot.SolarSystemId;
        var npcOffense = Flag.None;
        long authorityOwnerId = 0;
        var authorityTypeId = targetTypeId;
        if (!structureObserver && attack && securityClass is { } npcWhere)
        {
            var ownerId = targetNpc?.Profile?.CorporationId ?? 0;
            var groupId = targetTypeId is { } npcType ? _statics.Type(npcType)?.GroupId ?? 0 : 0;
            if (targetPilot is null && offlineCombatTarget is null &&
                _simDamageableEntities.TryGetValue(package.TargetId, out var entity) && entity.SolarSystemId == pilot.SolarSystemId)
            {
                ownerId = entity.OwnerId;
                await _statics.EnsureTypesAsync([entity.TypeId], cancellationToken);
                groupId = _statics.Type(entity.TypeId)?.GroupId ?? 0;
                authorityTypeId = entity.TypeId;
                npcAttack |= MatchesKnownNpcCreation(entity);
            }
            if (targetPilot is null && offlineCombatTarget is null && ownerId == 0)
            {
                if (_stations.Get(package.TargetId) is { } station && station.SolarSystemId == pilot.SolarSystemId)
                    (ownerId, groupId, authorityTypeId) = (station.OwnerId, 15, station.TypeId);
                else if (GateRules is { } gates && gates.SolarSystemOf(package.TargetId) == pilot.SolarSystemId)
                    (ownerId, groupId, authorityTypeId) = (1, 10, gates.TypeOf(package.TargetId));
            }
            bool? enforcement = authorityTypeId is { } authorityType && EnforcedNpcFlags.TryGetValue(authorityType, out var criminal)
                ? criminal : null;
            npcOffense = WeaponSafety.NpcOffense(npcWhere, ownerId, groupId, enforcement);
            var authorityStructure = ownerId is > 0 and < 90_000_000 && groupId is 10 or 15;
            npcAttack |= npcOffense != Flag.None || authorityStructure;
            if (npcOffense != Flag.None && authorityStructure)
                authorityOwnerId = ownerId;
        }

        // a drone takes assistance like the ship of its owner, and helping it is helping the owner (the aggression rules below)
        var assistedDrone = assistance && targetTypeId is null ? _drones?.DamageOwnerOf(package.TargetId) : null;
        if (assistedDrone is { } flownDrone)
        {
            await _statics.EnsureTypesAsync([flownDrone.TypeId], cancellationToken).ConfigureAwait(false);
            targetTypeId = flownDrone.TypeId;
        }

        var objective = _npcShips.GetValueOrDefault(package.TargetId)?.Objective;
        if (objective is not null && assistance && (objective, package.Action) is not
            ("homefront aid", SimAction.Remote { What: SimRemote.Repair { Layer: not SimLayer.Structure } or SimRemote.MutadaptiveRepair })
            and not ("homefront charging" or "homefront array", SimAction.Remote { What: SimRemote.Transfer }))
            return ModuleResult.Refusal("REFUSED", made.ModuleType, made.ModuleName);

        IReadOnlyDictionary<int, double>? targetAttributes = null;
        // the target as it flies: the overlays of its running modules (a siege, a triage) are in the numbers it has
        if (targetPilot is { CharacterId: > 0 } resisting && await FlownShipAsync(resisting, cancellationToken) is { } resistingSnapshot)
            targetAttributes = resistingSnapshot.World.Attributes(resisting.ShipId);
        else if (targetTypeId is { } resistingType)
            targetAttributes = _statics.Type(resistingType)?.Attributes;

        if (package.Action is SimAction.Scan scan && targetAttributes is not null && package.TargetId != pilot.ShipId)
        {
            var resistance = targetAttributes.GetValueOrDefault(scan.Kind == SimScanKinds.Cargo
                ? ModuleAttributes.CargoScanResistance : ModuleAttributes.ShipScanResistance);
            if (resistance > 0 && double.IsFinite(resistance))
            {
                // scannerModuleRuntime.resolveScannerActivation checks the lock and range before resistance.
                var locks = await OrderAsync(session, TargetingOrder.Targets, [], cancellationToken);
                if (locks is not { Ok: true } || !locks.Targets.Contains(package.TargetId))
                    return ModuleResult.Refusal("TARGET_NOT_LOCKED", made.ModuleType, made.ModuleName);
                if (await CheckReachAsync(scan.OptimalMeters + scan.FalloffMeters, targetTypeId) is { } tooFar)
                    return tooFar;
                if (ScanRows.IsResisted(Random.Shared.NextDouble(), resistance))
                    return ModuleResult.Refusal("TARGET_RESISTS_SCAN", made.ModuleType, made.ModuleName);
            }
        }

        var remoteMultiplier = 1.0;
        if (assistanceAction is SimAction.Remote remoteAction && targetAttributes is not null && package.TargetId != pilot.ShipId)
        {
            remoteMultiplier = Effects.RemoteResistance.MultiplierOf(
                Effects.RemoteResistance.AttributeOf(remoteAction.What, id => snapshot.World.Get(moduleId, id)), targetAttributes);
            package = package with { Action = Effects.RemoteResistance.Apply(package.Action, remoteMultiplier) };
        }

        if (package.TargetId > 0
            && objective is not ("homefront signal" or "homefront aid")
            && !(objective == "homefront array" && package.Action is SimAction.Remote { What: SimRemote.Neutralize })
            && targetTypeId is { } immuneTypeId
            && _statics.Type(immuneTypeId) is { } immuneType
            && immuneType.Attributes.TryGetValue(ModuleAttributes.DisallowOffensiveModifiers, out var immune) && immune > 0
            && (IsOffensive(package) || snapshot.World.Get(moduleId, ModuleAttributes.DisallowAgainstEwImmuneTarget) > 0))
        {
            // the client's own refusal for a target that cannot be hit by offensive modules (dogma/effects/util.py PreCheckIfImmune)
            throw MachoErrors.ThrowUserError("DeniedActivateTargetModuleDisallowed");
        }
        // a module that the ship's dogma blocks (activationBlocked 1349, a bastion's block on what needs its skill) does not start (fittingDogmaLocation ModuleIsBlocked)
        if (snapshot.World.Get(moduleId, ModuleAttributes.ActivationBlocked) > 0)
        {
            return ModuleResult.Refusal("MODULE_BLOCKED", made.ModuleType, made.ModuleName);
        }
        if (assistance)
        {
            if (targetTypeId is not { } targetTypeIdValue)
            {
                return ModuleResult.Refusal("REFUSED", made.ModuleType, made.ModuleName);
            }
            if (_statics.Type(targetTypeIdValue) is null
                || (objective is null && targetAttributes?.GetValueOrDefault(ModuleAttributes.DisallowAssistance) > 0))
            {
                return ModuleResult.Refusal("REFUSED", made.ModuleType, made.ModuleName);
            }

            var assisted = targetPilot ?? (assistedDrone is { } helped ? _pilots.Values.FirstOrDefault(other => other.CharacterId == helped.CharacterId) : null);
            if (assisted is { CharacterId: > 0 } recipient
                && recipient.CharacterId != characterId
                && securityClass is { } assistanceWhere)
            {
                var request = new AggressionRequest(
                    characterId,
                    recipient.CharacterId,
                    recipient.ShipId,
                    pilot.SolarSystemId,
                    _systems.Get(pilot.SolarSystemId)?.Security ?? 0,
                    assistanceWhere,
                    await IsCapsuleAsync(recipient, assistanceWhere, cancellationToken));
                assistanceRequest = request;
                var policy = RemoteAssistancePolicyOf;
                recordAssistance = RecordRemoteAssistance;
                if (policy is null || recordAssistance is null)
                {
                    return ModuleResult.Refusal(WeaponSafety.Refusal, made.ModuleType, made.ModuleName);
                }
                var decision = await policy(request, SafetyLevel.Full, cancellationToken);
                if (!decision.Allowed && decision.BlockReason == Eve.Crimewatch.PolicyBlockReason.Safety)
                {
                    var level = SafetyLevelOf is { } ask
                        ? await ask(characterId, cancellationToken)
                        : SafetyLevel.Full;
                    decision = await policy(request, level, cancellationToken);
                }
                if (!decision.Allowed)
                {
                    return ModuleResult.Refusal(WeaponSafety.Refusal, made.ModuleType, made.ModuleName);
                }
            }
        }

        // Structure legality of an untargeted smartbomb or ECM burst is not authorized per entity. A guided bomb's blast is: the simulation asks the Host for
        // the ships it may reach when it goes off (StructureDamageCandidates), so the bomb is started here.
        if (structureObserver && package.Action is (SimAction.Smartbomb or SimAction.EcmBurst))
        {
            return ModuleResult.Refusal(WeaponSafety.Refusal, made.ModuleType, made.ModuleName);
        }

        // an ECM burst jams friends too and draws CONCORD in high security space, so it is not activated there unless the pilot's safety is set to none (red)

        if (!structureObserver && package.Action is SimAction.EcmBurst or SimAction.StructureBurst { What: SimRemote.Jam }
            && securityClass is { } burstWhere && Security.IsHighSecOrHigher(burstWhere))
        {
            var burstSafety = SafetyLevelOf is { } askSafety ? await askSafety(characterId, cancellationToken) : SafetyLevel.Full;
            if (burstSafety != SafetyLevel.None)
            {
                return ModuleResult.Refusal(WeaponSafety.Refusal, made.ModuleType, made.ModuleName);
            }
        }

        var victimCharacterId = !structureObserver && attack && targetCharacterId > 0 && targetCharacterId != characterId
            ? targetCharacterId
            : (long?)null;
        if (structureObserver && attack && targetPilot is { CharacterId: > 0 } structureTarget
            && (securityClass is not { } structureSecurity
                || !await StructureAllowsAttackAsync(snapshot, structureTarget, structureSecurity, cancellationToken)))
        {
            return ModuleResult.Refusal(WeaponSafety.Refusal, made.ModuleType, made.ModuleName);
        }

        if (!structureObserver && securityClass is { } empire && (attack || package.Action is SimAction.Smartbomb or SimAction.StructureBurst))
        {
            var level = SafetyLevelOf is { } ask ? await ask(characterId, cancellationToken) : SafetyLevel.Full;
            if (npcOffense == Flag.Criminal && level != SafetyLevel.None ||
                npcOffense == Flag.Suspect && level == SafetyLevel.Full)
            {
                return ModuleResult.Refusal(WeaponSafety.Refusal, made.ModuleType, made.ModuleName);
            }
            if (victimCharacterId is { } victim)
            {
                var targetIsCapsule = targetTypeId == CharacterShips.CapsuleTypeId;
                if (WeaponSafety.RequiredLevel(empire, targetIsCapsule) is not null)
                {
                    var context = await WeaponSafetyContextAsync(characterId, victim, targetIsCapsule, cancellationToken);
                    if (WeaponSafety.StopsFire(empire, level, context))
                    {
                        return ModuleResult.Refusal(WeaponSafety.Refusal, made.ModuleType, made.ModuleName);
                    }
                }
            }
            // An untargeted smartbomb can hit neutral pilots as well as legal opponents, so its pilot-damage safety stays target-independent.
            if (package.Action is SimAction.Smartbomb bomb && WeaponSafety.StopsFire(empire, level))
            {
                package = package with { Action = bomb with { HurtsPilots = false } };
            }
        }
        // a smartbomb is lit only at the red safety in low, high or safe space: the client's GetRequiredSafetyLevelForEffect asks none there for a targetless

        if (package.Action is SimAction.Smartbomb && securityClass is { } bombWhere && Security.IsLowSecOrHigher(bombWhere))
        {
            var bombSafety = SafetyLevelOf is { } askBomb ? await askBomb(characterId, cancellationToken) : SafetyLevel.Full;
            if (bombSafety != SafetyLevel.None)
            {
                return ModuleResult.Refusal(WeaponSafety.Refusal, made.ModuleType, made.ModuleName);
            }
        }

        HackingMgrService? analyzerChecks = null;
        var analyzerReservationPending = false;
        try
        {
            if (string.Equals(effectName, AnalyzerEffectName, StringComparison.OrdinalIgnoreCase) && HackingService is { } analyzerService)
            {
                analyzerChecks = analyzerService;
                var values = AnalyzerValuesOf(snapshot, moduleId, made.ModuleType);
                if (await analyzerService.AnalyzerRefusalAsync(session, characterId, targetId, values, cancellationToken) is { } analyzerRefusal)
                {
                    var refused = ModuleResult.Refusal(analyzerRefusal, made.ModuleType, made.ModuleName);
                    // told with the same values as a refusal of the simulation; the distance is measured again, as the check answers only its reason
                    return analyzerRefusal == "TARGET_OUT_OF_RANGE"
                        ? refused with
                        {
                            TargetType = await analyzerService.TargetTypeAsync(characterId, targetId, cancellationToken),
                            ShipType = snapshot.Ship.TypeId,
                            DesiredRange = values.MaxRange,
                            ActualDistance = await SurfaceDistanceToItemAsync(session, targetId, cancellationToken) ?? 0,
                            EffectName = effectName,
                        }
                        : refused;
                }
                analyzerReservationPending = true;
            }
            // the module is marked active while its start is pending: a start the simulation parks for the host (a fuel ask, a P.A.N.I.C.'s grant) asks the host
            // whether the module runs, and its answer comes only when the start is accepted (track C6); a refused start is unmarked below
            var chargeOwnerTrackedHere = false;
            var structureModuleTrackedHere = false;
            if (structureObserver)
            {
                var fittedModule = snapshot.Fitted.FirstOrDefault(item => item.Id == moduleId);
                if (snapshot.Ship.OwnerId <= 0 || fittedModule is null || fittedModule.OwnerId != snapshot.Ship.OwnerId)
                {
                    return ModuleResult.Refusal("REFUSED", made.ModuleType, made.ModuleName);
                }
                if (pilot.ModuleChargeOwners.TryGetValue(moduleId, out var previousOwner) && previousOwner != fittedModule.OwnerId)
                {
                    return ModuleResult.Refusal("REFUSED", made.ModuleType, made.ModuleName);
                }
                chargeOwnerTrackedHere = pilot.ModuleChargeOwners.TryAdd(moduleId, fittedModule.OwnerId);
                structureModuleTrackedHere = pilot.StructureModuleIds.TryAdd(moduleId, 0);
            }
            var provisional = RunningModule.Of(effectName, targetId, repeat, aim, aimEnd, package) with
            {
                RemoteMultiplier = remoteMultiplier,
            };
            if (package.Turret?.Charge is { CrystalWear: not null } turretCharge
                && snapshot.Charges.FirstOrDefault(item => item.Flag == turretCharge.Flag && item.TypeId == turretCharge.TypeId) is { } loaded)
                provisional = provisional with { Crystal = new RunningModule.LoadedCrystal(loaded.Id) };
            bool markedHere;
            lock (pilot.ModuleLifecycleSync)
            {
                markedHere = pilot.ActiveModules.TryAdd(moduleId, ItemState.Active);
                if (markedHere) pilot.RunningModules[moduleId] = provisional;
            }
            void UndoProvisional()
            {
                lock (pilot.ModuleLifecycleSync)
                {
                    if (markedHere && pilot.RunningModules.TryGetValue(moduleId, out var current) && current.Generation == provisional.Generation)
                    {
                        pilot.RunningModules.TryRemove(moduleId, out _);
                        pilot.ActiveModules.TryRemove(moduleId, out _);
                    }
                }
            }
            CommandReply reply;
            try
            {
                RememberGuidanceChargeKeys(pilot, snapshot, effectName);
                Task<CommandReply> StartCycle() => AskSimAsync(id, () => _sim.ActivateAsync(id, package, cancellationToken), session);
                reply = package.Rules?.GroupId switch
                {
                    CharacterShips.ScanProbeLauncherGroup => await ProbeLauncherFor(session)
                        .LaunchToCapacityAsync(session, moduleId, StartCycle, cancellationToken),
                    CharacterShips.SurveyProbeLauncherGroup => await (Probes ?? throw new InvalidOperationException("Missing probe provider."))
                        .LaunchSurveyAsync(session, moduleId, snapshot, StartCycle, cancellationToken),
                    _ => await StartCycle(),
                };
            }
            catch
            {
                if (analyzerReservationPending && analyzerChecks is not null)
                    await analyzerChecks.CancelAnalyzerReservationAsync(session, targetId, CancellationToken.None);
                UndoProvisional();
                throw;
            }
            if (!reply.Accepted)
            {
                if (analyzerReservationPending && analyzerChecks is not null)
                    await analyzerChecks.CancelAnalyzerReservationAsync(session, targetId, CancellationToken.None);
                if (chargeOwnerTrackedHere)
                    pilot.ModuleChargeOwners.TryRemove(moduleId, out _);
                if (structureModuleTrackedHere)
                    pilot.StructureModuleIds.TryRemove(moduleId, out _);
                UndoProvisional();
                if (reply.Reason == "NO_AMMO")
                    ReportNoCharges(snapshot, moduleId, "simulation", package.Turret?.Charge);
                var refusal = ModuleResult.Refusal(reply.Reason == "ALREADY_ACTIVE" ? "MODULE_ALREADY_ACTIVE" : reply.Reason ?? "REFUSED", made.ModuleType, made.ModuleName);
                // a target out of reach is told with how far the module reaches and how far the target is
                return reply.Reason switch
                {
                    "TARGET_OUT_OF_RANGE" => refusal with { TargetType = reply.TargetType, ShipType = snapshot.Ship.TypeId, DesiredRange = reply.DesiredRange, ActualDistance = reply.ActualDistance, EffectName = effectName },
                    "MODULE_REACTIVATING" when reply.Reactivation is { } cooldown =>
                        refusal with { Reactivation = (moduleId, cooldown.ElapsedMs, cooldown.RemainingMs) },
                    "CLOAK_MODULE_ACTIVE" => refusal with { CloakBlockingModuleType = reply.CloakBlockingModuleType },
                    "MAX_GROUP_ACTIVE" => refusal with
                    {
                        ActiveGroupCount = snapshot.Fitted.Count(item => pilot.ActiveModules.ContainsKey(item.Id)
                            && _statics.Type(item.TypeId)?.GroupId == package.Rules?.GroupId),
                    },
                    _ => refusal,
                };
            }
            if (string.Equals(effectName, Effects.TypeAttributeResistanceEffect.EffectName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(effectName, Effects.TypeAttributeResistanceEffect.BreacherControl, StringComparison.OrdinalIgnoreCase))
            {
                await _ships.BurnOutModuleAsync(characterId, moduleId, cancellationToken).ConfigureAwait(false);
            }
            if (string.Equals(effectName, Effects.TypeAttributeResistanceEffect.BreacherControl, StringComparison.OrdinalIgnoreCase))
            {
                var now = _nowUnixMs();
                ApplyBreacherControl(Buffs, pilot.ShipId, package, now);
                TellEnteredBuffs(id, pilot.ShipId, now);
            }
            if (attack && _npcShips.GetValueOrDefault(package.TargetId)?.TrafficRole is not null)
                Announce(Homefront.HomefrontChange.Topic, new Homefront.HomefrontChange(pilot.SolarSystemId, package.TargetId, characterId, 0, 0, null), $"ship:{package.TargetId}");
            lock (pilot.ModuleLifecycleSync)
            {
                if (markedHere && pilot.RunningModules.TryGetValue(moduleId, out var current) && current.Generation == provisional.Generation)
                    pilot.RunningModules[moduleId] = current with { Confirmed = true };
            }
            AnnounceModeChange(pilot, snapshot, moduleId, started: true);
            await RefreshDogmaAsync(id, pilot, cancellationToken, before: snapshot);
            made.Accepted?.Invoke();

            if (string.Equals(effectName, AnalyzerEffectName, StringComparison.OrdinalIgnoreCase) && analyzerChecks is not null)
            {
                await analyzerChecks.OpenAnalyzerAttemptAsync(session, characterId, targetId, AnalyzerValuesOf(snapshot, moduleId, made.ModuleType), cancellationToken);
            }
            // a module that may run in a gate cloak (canActivateInGateCloak: the warp core stabilizers and interdiction nullifiers) keeps the cloak of a jump
            if (!structureObserver)
                EndInvulnerability(pilot, keepsJumpCloak: snapshot.World.Get(moduleId, ModuleAttributes.CanActivateInGateCloak) > 0);
            if (assistanceRequest is { } remoteRequest && recordAssistance is { } recordRemoteAssistance)
            {
                try
                {
                    await recordRemoteAssistance(remoteRequest, cancellationToken);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _log?.Invoke($"crimewatch could not record remote assistance by {characterId} on {remoteRequest.Target}: {error.Message}");
                }
            }
            if (victimCharacterId is { } victim && securityClass is { } crimeWhere)
            {
                // Crimewatch owns attack timers and flags; the module runs whatever it keeps
                try
                {
                    var security = _systems.Get(pilot.SolarSystemId)?.Security ?? 0;
                    var request = new AggressionRequest(
                        characterId, victim, package.TargetId, pilot.SolarSystemId, security, crimeWhere,
                        targetTypeId == CharacterShips.CapsuleTypeId);
                    if (ModuleAggression is { } recordModule)
                    {
                        await recordModule(request, moduleId, cancellationToken);
                    }
                    else if (Aggression is { } record)
                    {
                        await record(request, cancellationToken);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _log?.Invoke($"crimewatch could not record the attack of {characterId} on {victim}: {error.Message}");
                }
                if (SecurityStatusOf is not null)
                {
                    try
                    {
                        await RefreshDogmaAsync(id, pilot, cancellationToken);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        _log?.Invoke($"the security status of {characterId} could not be refreshed in the simulation: {error.Message}");
                    }
                }
            }
            if (npcAttack && NpcModuleAggression is { } recordNpcModule)
            {
                try
                {
                    var request = new AggressionRequest(characterId, 0, package.TargetId, pilot.SolarSystemId,
                        _systems.Get(pilot.SolarSystemId)?.Security ?? 0, securityClass ?? SecurityClass.ZeroSec, false,
                        authorityOwnerId, authorityTypeId);
                    await recordNpcModule(request, moduleId, npcOffense, CancellationToken.None);
                    if ((!pilot.RunningModules.TryGetValue(moduleId, out var running) || running.Generation != provisional.Generation)
                        && ModuleCombatActivityEnded is { } end)
                    {
                        await end(characterId, moduleId, CancellationToken.None);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _log?.Invoke($"crimewatch could not record the attack of {characterId} on NPC {package.TargetId}: {error.Message}");
                }
            }
            await NotifyCrimewatchFlagActiveAsync(characterId, id, cancellationToken);
            return ModuleResult.Done;
        }
        finally
        {
            if (analyzerReservationPending && analyzerChecks is not null)
                await analyzerChecks.CancelAnalyzerReservationAsync(session, targetId, CancellationToken.None);
        }
    }

    /// <summary>
    /// Told after a pilot's module was started at the ship of another pilot: who attacked whom, where, and whether the ship attacked is a capsule (<see cref="AggressionRequest"/>).
    /// Crimewatch (timers, flags, what a crime brings) hangs here.
    /// </summary>
    public Func<AggressionRequest, CancellationToken, Task>? Aggression { get; set; }

    /// <summary>Host records the accepted offensive module and associates Crimewatch timers with its simulation lifetime.</summary>
    public Func<AggressionRequest, long, CancellationToken, Task>? ModuleAggression { get; set; }

    public IReadOnlyDictionary<int, bool> EnforcedNpcFlags { get; set; } = new Dictionary<int, bool>();

    /// <summary>Host records a module attacking an NPC for the effect's lifetime.</summary>
    public Func<AggressionRequest, long, Flag, CancellationToken, Task>? NpcModuleAggression { get; set; }

    /// <summary>Host ends the Crimewatch combat activity when the simulation reports the final module cycle.</summary>
    public Func<long, long, CancellationToken, Task>? ModuleCombatActivityEnded { get; set; }

    /// <summary>Host refreshes an existing Crimewatch activity while the simulation confirms the module effect is active.</summary>
    public Func<long, long, CancellationToken, Task>? ModuleCombatActivityUpdated { get; set; }

    /// <summary>Host ends every Crimewatch combat activity of a pilot whose ship is gone, a module stopped before its last cycle ended included.</summary>
    public Func<long, CancellationToken, Task>? PilotCombatActivitiesEnded { get; set; }

    private async Task EndActiveModuleCombatActivitiesAsync(Pilot pilot)
    {
        // a module the pilot asked to stop has left ActiveModules but keeps its activity until its cycle ends, which a lost ship never reaches
        if (PilotCombatActivitiesEnded is { } endPilotActivities)
        {
            try
            {
                await endPilotActivities(pilot.CharacterId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"combat activities of character {pilot.CharacterId} could not be closed: {error.Message}");
            }
            return;
        }
        if (ModuleCombatActivityEnded is not { } endCombatActivity) return;
        foreach (var moduleId in pilot.ActiveModules.Keys.Order())
        {
            try
            {
                await endCombatActivity(pilot.CharacterId, moduleId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"combat activity for module {moduleId} of character {pilot.CharacterId} could not be closed: {error.Message}");
            }
        }
    }

    public Func<AggressionRequest, int, CancellationToken, Task<PolicyDecision>>? RemoteAssistancePolicyOf { get; set; }

    public Func<AggressionRequest, CancellationToken, Task>? RecordRemoteAssistance { get; set; }

    /// <summary>Host supplies the persisted Crimewatch state used to enforce criminal movement restrictions.</summary>
    public Func<long, CancellationToken, Task<CombatState>>? CrimewatchStateOf { get; set; }

    /// <summary>Host records the persisted NPC timer when this pilot's ship damages an NPC or an NPC damages this ship.</summary>
    public Func<long, CancellationToken, Task>? RecordNpcTimerAsync { get; set; }

    /// <summary>Host calls this after a criminal with an active timer enters high-security space.</summary>
    public Func<long, long, double, CancellationToken, Task>? PilotEnteredSystem { get; set; }

    public Func<int, CancellationToken, Task>? RefreshIncursionAsync { get; set; }

    public Func<ClientSession, long, CancellationToken, Task>? NotifyIncursionEntryAsync { get; set; }

    public IEnumerable<int> OccupiedSystems() => _pilots.Values.Select(p => p.SolarSystemId).Distinct();

    private async Task NotifyPilotEnteredSystemAsync(long characterId, ulong sessionId, long solarSystemId, int? previousSystem = null)
    {
        if (_pilots.TryGetValue(sessionId, out var pilot) && pilot.SimulationScene.LocationId == solarSystemId)
            await RefreshEnvironmentAsync(pilot.Session, characterId, pilot.ShipId, previousSystem, force: false);

        if (solarSystemId > 0 && solarSystemId <= int.MaxValue &&
            _systems.Get((int)solarSystemId) is { } system && PilotEnteredSystem is { } entered)
        {
            try
            {
                await entered(characterId, solarSystemId, system.Security, CancellationToken.None);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"crimewatch system entry for character {characterId} could not be recorded: {error.Message}");
            }
        }
        await NotifyCrimewatchFlagActiveAsync(characterId, sessionId, CancellationToken.None);
    }

    private async Task NotifyCrimewatchFlagActiveAsync(long characterId, ulong sessionId, CancellationToken cancellationToken)
    {
        if (CrimewatchStateOf is not { } stateOf) return;
        try
        {
            var state = await stateOf(characterId, cancellationToken);
            var flag = state.FlagAt(_nowUnixMs());
            if (flag != Eve.Crimewatch.Flag.None)
                _sim.CrimewatchFlagActive(sessionId, flag == Eve.Crimewatch.Flag.Criminal, state.FlagUntilMs);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the Crimewatch flag of {characterId} could not be refreshed in the simulation: {error.Message}");
        }
    }

    /// <summary>The security status of a character (its relation of that kind; 0 when it is not set). The ship in space shows it in its slim item.</summary>
    public Func<long, CancellationToken, Task<double>>? SecurityStatusOf { get; set; }

    private async Task<double> SecurityStatusAsync(long characterId, CancellationToken cancellationToken) =>
        SecurityStatusOf is { } ask ? await ask(characterId, cancellationToken) : 0;

    /// <summary>The ship safety level of a character (set by the host that keeps them; full when it is not set). See <see cref="WeaponSafety"/>.</summary>
    public Func<long, CancellationToken, Task<int>>? SafetyLevelOf { get; set; }

    /// <summary>Resolves current Crimewatch flags and pair-specific legal permissions for a player ship target.</summary>
    public Func<long, long, CancellationToken, Task<WeaponTargetContext>>? WeaponTargetContextOf { get; set; }

    /// <summary>Whether the pilot's ship is a capsule. Only a low-security attack depends on it (a capsule there is a crime of a criminal), so it is only looked up then.</summary>
    private async Task<WeaponTargetContext> WeaponSafetyContextAsync(
        long attackerCharacterId,
        long targetCharacterId,
        bool targetIsCapsule,
        CancellationToken cancellationToken)
    {
        var ordinaryPlayerAttack = new WeaponTargetContext(
            AttackerIsPlayer: true,
            TargetIsPlayerProperty: true,
            TargetIsCapsule: targetIsCapsule);
        if (WeaponTargetContextOf is not { } read)
        {
            return ordinaryPlayerAttack;
        }

        try
        {
            var resolved = await read(attackerCharacterId, targetCharacterId, cancellationToken);
            return resolved with
            {
                AttackerIsPlayer = true,
                TargetIsPlayerProperty = true,
                TargetIsCapsule = targetIsCapsule,
                SamePilot = false
            };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"weapon safety facts for {attackerCharacterId} -> {targetCharacterId} failed: {error.Message}");
            return ordinaryPlayerAttack;
        }
    }

    private async Task<bool> StructureAllowsAttackAsync(
        ShipSnapshot structure, Pilot target, SecurityClass securityClass, CancellationToken cancellationToken)
    {
        if (structure.Ship.OwnerId <= 0 || StructureWeaponTargetContextOf is not { } read)
            return false;

        var targetIsCapsule = await IsCapsuleAsync(target, securityClass, cancellationToken);
        try
        {
            var facts = await read(structure.Ship.OwnerId, target.CharacterId, cancellationToken);
            if (!facts.AttackerIsPlayer || !facts.TargetIsPlayerProperty)
                return false;
            facts = facts with { TargetIsCapsule = targetIsCapsule, SamePilot = false };
            return !WeaponSafety.StopsFire(securityClass, SafetyLevel.Full, facts);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"structure weapon legality for owner {structure.Ship.OwnerId} -> {target.CharacterId} failed: {error.Message}");
            return false;
        }
    }

    /// <summary>
    /// The attack an ECM burst makes on each pilot it reached: the same record as a module started at the ship of another pilot (EVE.js records the aggression on
    /// every ship a burst reaches, before its roll). A reached ship that is not a pilot's (an NPC's) is not recorded.
    /// </summary>
    private async Task RecordEcmBurstAsync(Pilot burster, IReadOnlyList<SimBurstReach> reached)
    {
        if (Aggression is not { } record || _systems.Get(burster.SolarSystemId) is not { } system)
        {
            return;
        }
        var where = Security.ClassFromLevel(system.Security);
        foreach (var reach in reached)
        {
            var victim = _pilots.Values.FirstOrDefault(other => other.ShipId == reach.ShipId);
            var offline = victim is null
                ? await OfflineCombatLogoffShipOfAsync(reach.ShipId, burster.SolarSystemId, CancellationToken.None).ConfigureAwait(false)
                : null;
            var victimCharacterId = victim?.CharacterId ?? offline?.OwnerCharacterId ?? 0;
            if (victimCharacterId <= 0 || victimCharacterId == burster.CharacterId)
            {
                continue;
            }
            try
            {
                var capsule = victim is not null
                    ? await IsCapsuleAsync(victim, where, CancellationToken.None).ConfigureAwait(false)
                    : Security.IsLowSec(where) && offline is not null
                        && _statics.Type(offline.ShipTypeId)?.GroupId == CapsuleGroup;
                var request = new AggressionRequest(
                    burster.CharacterId,
                    victimCharacterId,
                    reach.ShipId,
                    burster.SolarSystemId,
                    system.Security,
                    where,
                    capsule);
                await record(request, CancellationToken.None);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"crimewatch could not record the ECM burst of {burster.CharacterId} on {victimCharacterId}: {error.Message}");
            }
        }
    }

    /// <summary>The simulation reports the player ships a smartbomb actually hit; the Host applies Crimewatch once per victim.</summary>
    private async Task RecordSmartbombHitAsync(Pilot bomber, SimSmartbombHit hit)
    {
        var recordModuleAggression = ModuleAggression;
        var recordAggression = Aggression;
        if (recordModuleAggression is null && recordAggression is null)
            return;
        if (_systems.Get(bomber.SolarSystemId) is not { } system)
            return;
        var where = Security.ClassFromLevel(system.Security);
        foreach (var target in hit.Targets)
        {
            if (target.ShipId <= 0 || target.CharacterId <= 0 || target.TypeId <= 0 || target.ShipId == bomber.ShipId)
                continue;

            var victim = _pilots.Values.FirstOrDefault(other => other.ShipId == target.ShipId);
            if (victim is not null && victim.CharacterId != target.CharacterId)
                continue;
            var offline = victim is null
                ? await OfflineCombatLogoffShipOfAsync(target.ShipId, bomber.SolarSystemId, CancellationToken.None).ConfigureAwait(false)
                : null;
            if (offline is not null && (offline.OwnerCharacterId != target.CharacterId || offline.ShipTypeId != target.TypeId))
                continue;

            try
            {
                var capsule = victim is not null
                    ? await IsCapsuleAsync(victim, where, CancellationToken.None).ConfigureAwait(false)
                    : Security.IsLowSec(where) && _statics.Type(target.TypeId)?.GroupId == CapsuleGroup;
                var request = new AggressionRequest(
                    bomber.CharacterId,
                    target.CharacterId,
                    target.ShipId,
                    bomber.SolarSystemId,
                    system.Security,
                    where,
                    capsule);
                if (recordModuleAggression is { } recordModule)
                    await recordModule(request, hit.ModuleId, CancellationToken.None).ConfigureAwait(false);
                else
                    await recordAggression!(request, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"crimewatch could not record the smartbomb hit of {bomber.CharacterId} on {target.CharacterId}: {error.Message}");
            }
        }
    }

    /// <summary>Whether a solar system is high security by its SDE security; null when the system is not known.</summary>
    public bool? IsHighSecuritySystem(int solarSystemId) =>
        _systems.Get(solarSystemId) is { } system ? Security.IsHighSecOrHigher(Security.ClassFromLevel(system.Security)) : null;

    private async Task<bool> IsCapsuleAsync(Pilot pilot, SecurityClass securityClass, CancellationToken cancellationToken)
    {
        if (!Security.IsLowSec(securityClass))
        {
            return false;
        }
        var snapshot = await _ships.LoadAsync(pilot.CharacterId, cancellationToken);
        return snapshot is not null && _statics.Type(snapshot.Ship.TypeId)?.GroupId == CapsuleGroup;
    }

    private const int CapsuleGroup = 29;

    /// <summary>Asks for an effect to stop at the end of the cycle it is in.</summary>
    public async Task<ModuleResult?> DeactivateAsync(ClientSession session, long moduleId, string effectName, CancellationToken cancellationToken)
    {
        RequirePublicMoveSettled(session);
        if (IsControlTowerOnlineEffect(effectName) && ControlTowerModuleOperation is { } towerOperation
            && await towerOperation(session, moduleId, false, cancellationToken).ConfigureAwait(false) is { } towerResult)
            return towerResult;
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot) || session.CharacterId is null)
        {
            return IsStructureObserver(session) ? ModuleResult.Refusal("REFUSED") : null;
        }
        var structureObserver = IsStructureObserver(session);
        var snapshot = await ModuleShipAsync(pilot, cancellationToken);
        if (snapshot is null)
        {
            return structureObserver || session.GetInt("shipid") != pilot.ShipId ? ModuleResult.Refusal("REFUSED") : null;
        }
        var module = snapshot.Fitted.FirstOrDefault(item => item.Id == moduleId);
        if (module is null && BatteryControlRefused is { } batteryRefused && await batteryRefused(session, moduleId, cancellationToken).ConfigureAwait(false))
            return ModuleResult.Refusal("STARBASE_CONTROL_REQUIRED");
        if (structureObserver && (snapshot.Ship.OwnerId <= 0 || module is null || module.OwnerId != snapshot.Ship.OwnerId))
        {
            return ModuleResult.Refusal("REFUSED");
        }
        var type = module is null ? null : _statics.Type(module.TypeId);
        if (pilot.RunningModules.TryGetValue(moduleId, out var running)
            && !EffectNameMatches(running.EffectName, effectName))
        {
            return module is null ? ModuleResult.Refusal("MODULE_NOT_FOUND") : ModuleResult.Done;
        }
        var reply = await AskSimAsync(id, () => _sim.CommandAsync(id, SimCommands.Deactivate, [moduleId], cancellationToken), session);
        if (reply.Accepted && running is not null)
        {
            // Acceptance requests a stop. The current cycle still owns its modifiers and any final grant.
            lock (pilot.ModuleLifecycleSync)
            {
                if (pilot.RunningModules.TryGetValue(moduleId, out var current) && current.Generation == running.Generation)
                {
                    pilot.RunningModules[moduleId] = current with { Stopping = true };
                    Effects.ProjectedEffect.MutadaptiveSpool.StopAfterCurrentCycle(moduleId);
                }
            }
        }
        if (reply.Reason == "NOT_ACTIVE")
            return module is null ? ModuleResult.Refusal("MODULE_NOT_FOUND") : ModuleResult.Done;
        return reply.Accepted ? ModuleResult.Done : ModuleResult.Refusal(reply.Reason ?? "REFUSED", module?.TypeId ?? 0, type?.Name ?? "");
    }

    private static bool RemoveRunningGeneration(Pilot pilot, long moduleId, Guid? generation)
    {
        lock (pilot.ModuleLifecycleSync)
        {
            var present = pilot.RunningModules.TryGetValue(moduleId, out var current);
            if (present && current!.Generation != generation || !present && generation is not null) return false;
            if (present) pilot.RunningModules.TryRemove(moduleId, out _);
            return pilot.ActiveModules.TryRemove(moduleId, out _);
        }
    }

    internal static bool EffectNameMatches(string running, string requested) =>
        string.Equals(running, requested, StringComparison.Ordinal);

    private static bool IsControlTowerOnlineEffect(string effectName) =>
        string.Equals(effectName, "onlineForStructures", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(effectName, "901", StringComparison.Ordinal);

    /// <summary>
    /// The ship a pilot flies as dogma has it now: the stored module states, with the modules the pilot has started (<see cref="Pilot.ActiveModules"/>) active.
    /// Null when the ship is not the one the pilot flies.
    /// </summary>
    /// <summary>The group of the siege modules (SDE group 515); a siege module's start and stop are announced as the siege topics as well.</summary>
    private const int SiegeModuleGroupId = 515;

    /// <summary>A module of the ship started or stopped: the bus is told (<see cref="ShipModeTopics"/>), and a siege module's start and stop as the siege topics.</summary>
    private void AnnounceModeChange(Pilot pilot, ShipSnapshot? snapshot, long moduleId, bool started)
    {
        if (snapshot?.Fitted.FirstOrDefault(m => m.Id == moduleId) is not { } module)
        {
            return;
        }
        var payload = new ShipModeEvent(pilot.CharacterId, pilot.ShipId, moduleId, module.TypeId, pilot.SolarSystemId);
        var key = pilot.CharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Announce(started ? ShipModeTopics.ModuleStarted : ShipModeTopics.ModuleStopped, payload, key);
        if (_statics.Type(module.TypeId)?.GroupId == SiegeModuleGroupId)
        {
            Announce(started ? ShipModeTopics.SiegeEntered : ShipModeTopics.SiegeLeft, payload, key);
        }
    }

    private async Task<ShipSnapshot?> ModuleShipAsync(Pilot pilot, CancellationToken cancellationToken)
    {
        if (!IsStructureObserver(pilot.Session))
        {
            if (pilot.Session.GetInt("shipid") != pilot.ShipId) return null;
            return await FlownShipAsync(pilot, cancellationToken);
        }

        if (pilot.Session.CharacterId != pilot.CharacterId
            || pilot.Session.GetInt("shipid") is not { } structureId
            || pilot.Session.GetInt("structureid") != structureId
            || StructureDogmaOf is not { } read
            || await _ships.LoadAsync(pilot.CharacterId, cancellationToken) is not { } personal
            || personal.Character.Id != pilot.CharacterId
            || await read(pilot.Session, personal, cancellationToken) is not { } snapshot
            || snapshot.Character.Id != pilot.CharacterId
            || snapshot.Ship.Id != structureId
            || _statics.CategoryId("Structure") is not { } structureCategory
            || _statics.Type(snapshot.Ship.TypeId)?.CategoryId != structureCategory)
            return null;

        var fittedIds = snapshot.Fitted.Select(module => module.Id).ToHashSet();
        foreach (var (moduleId, state) in pilot.ActiveModules)
            if (fittedIds.Contains(moduleId))
                snapshot.World.SetState(moduleId, state);

        return snapshot;
    }

    private async Task<ShipSnapshot?> FlownShipAsync(Pilot pilot, CancellationToken cancellationToken)
    {
        if (IsStructureObserver(pilot.Session)) return null;
        if (await _ships.LoadAsync(pilot.CharacterId, cancellationToken) is not { } snapshot || snapshot.Ship.Id != pilot.ShipId)
        {
            return null;
        }
        await ApplyFlownShipDogmaAsync(pilot, snapshot, cancellationToken);
        return snapshot;
    }

    /// <summary>Reads the current fitting of the ship flown by this session for a scan.</summary>
    public Task<ShipSnapshot?> ScanFittingAsync(ClientSession session, long shipId, CancellationToken cancellationToken) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) && pilot.ShipId == shipId &&
            pilot.CharacterId == session.CharacterId && ReferenceEquals(pilot.Session, session)
            ? FlownShipAsync(pilot, cancellationToken)
            : Task.FromResult<ShipSnapshot?>(null);

    public bool IsCloneVatAccepting(ClientSession session, long shipId) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) && ReferenceEquals(pilot.Session, session)
        && pilot.ShipId == shipId && session.GetInt("shipid") == shipId
        && pilot.RunningModules.Values.Any(module => module.Confirmed &&
            string.Equals(module.EffectName, Effects.WarpModifierEffect.CloneJumpAccepting, StringComparison.OrdinalIgnoreCase));

    /// <summary>Applies the active fitting and buffs used by the simulation to a flown ship's snapshot.</summary>
    public async Task PrepareFlownShipDogmaAsync(ClientSession session, ShipSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (_pilots.TryGetValue((ulong)session.SessionId, out var pilot) && !IsStructureObserver(session)
            && pilot.CharacterId == snapshot.Character.Id && pilot.ShipId == snapshot.Ship.Id
            && session.GetInt("shipid") == pilot.ShipId)
            await ApplyFlownShipDogmaAsync(pilot, snapshot, cancellationToken);
    }

    private async Task ApplyFlownShipDogmaAsync(Pilot pilot, ShipSnapshot snapshot, CancellationToken cancellationToken)
    {
        foreach (var (moduleId, state) in pilot.ActiveModules)
        {
            snapshot.World.SetState(moduleId, state);
        }
        // an overheated module that runs is Overloaded to dogma: its overload effects apply to what it runs (DogmaWorld runs an Overload effect from Overloaded up)
        foreach (var moduleId in pilot.Overheated.Keys)
        {
            if (snapshot.World.Item(moduleId) is { State: >= ItemState.Active })
            {
                snapshot.World.SetState(moduleId, ItemState.Overloaded);
            }
        }
        // the ship carries the buffs of the command bursts that reach it (track C6), so its numbers are the buffed ones
        await SyncBuffsAsync(snapshot.World, pilot.ShipId, cancellationToken);
        snapshot.World.ClientIncursionPenalty = pilot.SimulationScene.InstanceId == 0
            ? _incursionPenalties.GetValueOrDefault(pilot.SimulationScene.LocationId) : 0;
    }

    /// <summary>The overheat the pilot asked for, kept until it is asked off (FP-C4a); a module that goes offline is not Overloaded to dogma.</summary>
    private static void MarkOverheated(Pilot pilot, IEnumerable<long> moduleIds, bool active)
    {
        foreach (var moduleId in moduleIds)
        {
            if (active)
            {
                pilot.Overheated[moduleId] = 0;
            }
            else
            {
                pilot.Overheated.TryRemove(moduleId, out _);
            }
        }
    }

    private enum RefreshKind { Ship, Buffs, Heat }

    // Serialize snapshot reads and sends so a background effect end cannot overwrite a later committed fit.
    private async Task RefreshDogmaAsync(ulong sessionId, Pilot pilot, CancellationToken cancellationToken,
        RefreshKind kind = RefreshKind.Ship, ShipSnapshot? before = null, double? chargeGJ = null, long? endedModule = null,
        bool systemArrival = false)
    {
        if (!_sim.IsConnected || kind == RefreshKind.Heat && pilot.RunningModules.IsEmpty) return;
        await pilot.DogmaRefresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var scene = pilot.SimulationScene;
            if (await ModuleShipAsync(pilot, cancellationToken) is not { } snapshot
                || _pilots.GetValueOrDefault(sessionId) != pilot || pilot.SimulationScene != scene) return;
            if (systemArrival && NotifyIncursionEntryAsync is { } notify)
            {
                TellSystemEnvironment(pilot, snapshot.World.SystemBeaconTypeIds(pilot.ShipId), start: false);
                await notify(pilot.Session, pilot.CharacterId, cancellationToken);
                if (_pilots.GetValueOrDefault(sessionId) != pilot || pilot.SimulationScene != scene) return;
            }
            if (endedModule is { } stopped) AnnounceModeChange(pilot, snapshot, stopped, started: false);
            if (kind != RefreshKind.Heat)
            {
                var facilities = Effects.CompressionFacilities.Of(snapshot, _statics);
                if (before is null || !SameVitals(SimShips.VitalsOf(before), SimShips.VitalsOf(snapshot))
                    || !facilities.SequenceEqual(Effects.CompressionFacilities.Of(before, _statics)))
                {
                    var structure = IsStructureObserver(pilot.Session);
                    var status = structure ? 0 : await SecurityStatusAsync(pilot.CharacterId, cancellationToken);
                    var faction = structure ? 0 : await ShipWarFactionAsync(snapshot, cancellationToken);
                    var ship = SimShips.Of(snapshot, _statics, status, facilities, faction);
                    _sim.ShipChanged(sessionId, ship, chargeGJ, _drones?.WeaponsOf(sessionId, snapshot));
                    if (kind == RefreshKind.Buffs)
                    {
                        TellSystemEnvironment(pilot, snapshot.World.SystemBeaconTypeIds(pilot.ShipId));
                        TellBuffedDogmaAttributes(pilot.Session, snapshot, ship);
                    }
                }
            }
            await RefreshRunningAsync(pilot, sessionId, snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            pilot.DogmaRefresh.Release();
        }
    }

    /// <summary>Whether two ships take and resist the same (the lists are compared by value; a record's equality would compare them by reference).</summary>
    private static bool SameVitals(SimVitals a, SimVitals b) =>
        a.ShieldCapacity == b.ShieldCapacity && a.ArmorHp == b.ArmorHp && a.StructureHp == b.StructureHp
        && a.MaxVelocity == b.MaxVelocity && a.Mass == b.Mass
        && a.Resonances.Shield.SequenceEqual(b.Resonances.Shield) && a.Resonances.Armor.SequenceEqual(b.Resonances.Armor)
        && a.Resonances.Structure.SequenceEqual(b.Resonances.Structure);

    /// <summary>Whether the pilot's module runs in space: the host started it and the simulation has not ended it (<see cref="SimModuleEnded"/>).</summary>
    public bool IsModuleActive(ulong sessionId, long moduleId) =>
        _pilots.TryGetValue(sessionId, out var pilot) && pilot.ActiveModules.ContainsKey(moduleId);

    /// <summary>
    /// What a ship in space offers as a compression facility right now (its running compressors, see <see cref="CompressionFacilities"/>): the pilot, the
    /// system, the ship's radius and the type lists with their reach. Null when no pilot flies the ship in space or none of its compressors runs.
    /// </summary>
    public async Task<CompressionFacility?> CompressionFacilityOfAsync(long shipId, CancellationToken cancellationToken)
    {
        if (_pilots.Values.FirstOrDefault(pilot => pilot.ShipId == shipId) is not { } found
            || await FlownShipAsync(found, cancellationToken).ConfigureAwait(false) is not { } snapshot)
        {
            return null;
        }
        var lists = Effects.CompressionFacilities.Of(snapshot, _statics);
        return lists.Count == 0 ? null : new CompressionFacility(found.CharacterId, found.SolarSystemId, snapshot.World.Get(shipId, SimShips.Radius), lists);
    }

    /// <inheritdoc/>
    public async Task RefreshShipAsync(ClientSession session, CancellationToken cancellationToken, double? chargeGJ = null)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot))
        {
            return;
        }
        if (IsStructureObserver(session))
        {
            // Isolated SpaceSessions fixtures do not compose the Host read model.
            if (StructureDogmaOf is null)
                return;
            if (!_sim.IsConnected)
                throw new Eve.Space.SimUnavailableException("the simulation is not running");
            if (await ModuleShipAsync(pilot, cancellationToken) is not { } structure)
                throw new InvalidOperationException("The controlled structure snapshot is unavailable.");
            _sim.ShipChanged(id, SimShips.Of(structure, _statics, 0));
            return;
        }
        await RefreshDogmaAsync(id, pilot, cancellationToken, chargeGJ: chargeGJ);
    }

    public async Task<ModuleResult?> OfflineAsync(ClientSession session, long moduleId, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot)) return null;
        if (IsStructureObserver(session) || session.GetInt("shipid") != pilot.ShipId)
            return ModuleResult.Refusal("REFUSED");
        if (!_sim.IsConnected) return ModuleResult.Refusal("SIM_UNAVAILABLE");
        var snapshot = await FlownShipAsync(pilot, cancellationToken);
        if (snapshot is not null)
            await _sim.SetHeatProfileAsync(id, SimShips.HeatProfileOf(snapshot, _statics), cancellationToken);
        pilot.RunningModules.TryGetValue(moduleId, out var beforeOffline);
        await _sim.OfflineModuleAsync(id, moduleId, cancellationToken);
        if (RemoveRunningGeneration(pilot, moduleId, beforeOffline?.Generation))
            AnnounceModeChange(pilot, snapshot, moduleId, started: false);
        Eve.Services.Space.Effects.ProjectedEffect.MutadaptiveSpool.Reset(moduleId);
        pilot.Overheated.TryRemove(moduleId, out _);
        // SwitchAsync refreshes the other modules once the new fit has committed.
        return ModuleResult.Done;
    }

    public async Task<ModuleResult?> OverloadAsync(ClientSession session, long moduleId, int effectId, bool active, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var overheating) || session.CharacterId is not { } characterId) return null;
        if (IsStructureObserver(session) || session.GetInt("shipid") != overheating.ShipId)
            return ModuleResult.Refusal("REFUSED");
        if (!_sim.IsConnected) return ModuleResult.Refusal("SIM_UNAVAILABLE");

        var snapshot = await _ships.LoadAsync(characterId, cancellationToken);
        var module = snapshot?.Fitted.FirstOrDefault(item => item.Id == moduleId);
        if (module is null || snapshot is null) return ModuleResult.Refusal("MODULE_NOT_FOUND");
        var type = _statics.Type(module.TypeId);
        if (active && !overheating.Repairs.IsEmpty) return ModuleResult.Refusal("REPAIR_IN_PROGRESS", module.TypeId, type?.Name ?? "");
        var overload = type?.EffectIds.Select(_statics.Effect)
            .FirstOrDefault(effect => effect is { Category: EffectDef.Overload } && effect.Id == effectId);
        if (overload is null) return ModuleResult.Refusal("MODULE_NOT_OVERLOADABLE", module.TypeId, type?.Name ?? "");
        if (active && (snapshot.ConditionOf(moduleId).Damage >= 1 || snapshot.World.Get(moduleId, 3) >= snapshot.World.Get(moduleId, 9)))
            return ModuleResult.Refusal("MODULE_INCAPACITATED", module.TypeId, type?.Name ?? "");
        if (snapshot.World.Item(moduleId) is not { State: >= ItemState.Online })
            return ModuleResult.Refusal("MODULE_NOT_ONLINE", module.TypeId, type?.Name ?? "");
        if (active && snapshot.Skills.FirstOrDefault(skill => skill.TypeId == 28164)?.Level is not > 0)
            return ModuleResult.Refusal("THERMODYNAMICS_SKILL_REQUIRED", module.TypeId, type?.Name ?? "");

        await _sim.SetHeatProfileAsync(id, SimShips.HeatProfileOf(snapshot, _statics), cancellationToken);
        await _sim.SetModuleOverheatAsync(id, moduleId, active, cancellationToken);
        MarkOverheated(overheating, [moduleId], active);
        await RefreshDogmaAsync(id, overheating, cancellationToken, RefreshKind.Heat).ConfigureAwait(false);
        return ModuleResult.Done;
    }

    public async Task<ModuleResult?> OverloadRackAsync(ClientSession session, long moduleId, bool active, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot)) return null;
        if (IsStructureObserver(session) || session.GetInt("shipid") != pilot.ShipId)
            return ModuleResult.Refusal("REFUSED");
        if (!_sim.IsConnected) return ModuleResult.Refusal("SIM_UNAVAILABLE");
        if (session.CharacterId is not { } characterId) return ModuleResult.Refusal("NO_SHIP_IN_SPACE");

        var snapshot = await _ships.LoadAsync(characterId, cancellationToken);
        var anchor = snapshot?.Fitted.FirstOrDefault(item => item.Id == moduleId);
        if (snapshot is null || anchor is null) return ModuleResult.Refusal("MODULE_NOT_FOUND");
        static int RackOf(int flag) => flag switch { >= 27 and <= 34 => 0, >= 19 and <= 26 => 1, >= 11 and <= 18 => 2, _ => -1 };
        if (active && !pilot.Repairs.IsEmpty) return ModuleResult.Refusal("REPAIR_IN_PROGRESS", anchor.TypeId, _statics.Type(anchor.TypeId)?.Name ?? "");
        var rack = RackOf(anchor.Flag);
        if (rack < 0) return ModuleResult.Refusal("MODULE_NOT_OVERLOADABLE", anchor.TypeId, _statics.Type(anchor.TypeId)?.Name ?? "");
        if (active && snapshot.Skills.FirstOrDefault(skill => skill.TypeId == 28164)?.Level is not > 0)
            return ModuleResult.Refusal("THERMODYNAMICS_SKILL_REQUIRED", anchor.TypeId, _statics.Type(anchor.TypeId)?.Name ?? "");

        bool Overloadable(Eve.Inventory.Item item) =>
            _statics.Type(item.TypeId)?.EffectIds.Select(_statics.Effect).Any(effect => effect?.Category == EffectDef.Overload) == true;
        var modules = snapshot.Fitted
            .Where(item => RackOf(item.Flag) == rack && snapshot.World.Item(item.Id) is { State: >= ItemState.Online } && Overloadable(item))
            .Where(item => !active || (snapshot.ConditionOf(item.Id).Damage < 1 && snapshot.World.Get(item.Id, 3) < snapshot.World.Get(item.Id, 9)))
            .OrderBy(item => item.Flag)
            .Select(item => item.Id)
            .ToArray();
        if (modules.Length == 0) return ModuleResult.Refusal("MODULE_NOT_OVERLOADABLE", anchor.TypeId, _statics.Type(anchor.TypeId)?.Name ?? "");

        await _sim.SetHeatProfileAsync(id, SimShips.HeatProfileOf(snapshot, _statics), cancellationToken);
        await _sim.SetRackOverheatAsync(id, rack, active, cancellationToken);
        MarkOverheated(pilot, modules, active);
        await RefreshDogmaAsync(id, pilot, cancellationToken, RefreshKind.Heat).ConfigureAwait(false);
        return ModuleResult.Done with { ModuleIds = modules };
    }

    /// <summary>What the ship in space has taken now, from the simulation.</summary>
    public async Task<SpaceCondition?> ConditionAsync(ClientSession session, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.ContainsKey(id) && !_structureObservers.ContainsKey(id))
        {
            return null;
        }
        var reply = await AskSimAsync(id, () => _sim.CommandAsync(id, SimCommands.GetCondition, [], cancellationToken), session);
        return reply.Condition is { } condition ? new SpaceCondition(condition.Damage, condition.Charge, condition.ShieldCharge, condition.ArmorDamage) : null;
    }

    /// <summary>Mends the ship in space: the simulation tells the pilot and those who see it before it answers.</summary>
    public async Task<bool> HealAsync(ClientSession session, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot) || IsStructureObserver(session) || session.GetInt("shipid") != pilot.ShipId)
        {
            return false;
        }
        var reply = await AskSimAsync(id, () => _sim.CommandAsync(id, SimCommands.Heal, [], cancellationToken), session);
        return reply.Accepted;
    }

    // ── hulls nobody flies ───────────────────────────────────────────────────
}
