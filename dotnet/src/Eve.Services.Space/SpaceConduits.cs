using Eve.Dogma;
using Eve.Fitting;
using Eve.Macho;
using Eve.Marshal;
using Eve.Ships;
using Eve.Skills;
using Eve.Universe;
using Npgsql;

namespace Eve.Services.Space;

/// <summary>
/// A fleet conduit uses the anchor hull for fuel and capacity and its generator for passenger eligibility.
/// </summary>
public sealed class SpaceConduits(
    CharacterShips ships,
    PgModuleStateStore moduleStates,
    DogmaStatic statics,
    PgDeployedStore deployed,
    PgJumpFatigueStore fatigue,
    SolarSystemCatalog systems,
    PgSkillStore skills,
    NpgsqlDataSource source,
    SpaceSessions space,
    FleetStore fleets,
    Func<long> nowUnixMs,
    Action<string>? log = null,
    Func<long, ClientSession?>? sessionOf = null)
{
    /// <summary>
    /// The conduit jump of the session's ship to the lit cynosural field <paramref name="fieldId"/> in <paramref name="destinationSystem"/> (command
    /// <c>CmdGroupJumpToFleetModuleBeacon</c>, or the deployable variant by the field's id).
    /// </summary>
    public Task<PyValue> GroupJumpAsync(
        ClientSession session, long fieldId, int destinationSystem, string? boundObjectId, CancellationToken cancellationToken, long? lighterId = null) =>
        GroupJumpCoreAsync(session, fieldId, destinationSystem, boundObjectId, null, cancellationToken, lighterId);

    public Task<PyValue> GroupJumpToStructureBeaconAsync(
        ClientSession session, long structureId, int structureTypeId, int destinationSystem, string? boundObjectId, CancellationToken cancellationToken) =>
        GroupJumpCoreAsync(session, structureId, destinationSystem, boundObjectId, structureTypeId, cancellationToken);

    private async Task<PyValue> GroupJumpCoreAsync(
        ClientSession session, long fieldId, int destinationSystem, string? boundObjectId, int? structureTypeId, CancellationToken cancellationToken, long? lighterId = null)
    {
        if (session.CharacterId is not { } character || session.GetInt("shipid") is not { } shipId || shipId <= 0)
            throw Refusal("DeniedShipChanged");
        var origin = (int)(session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0);
        if (origin <= 0 || await space.PositionOfAsync(session, shipId, cancellationToken) is not { } anchorAt)
            throw Refusal("DeniedShipChanged");

        var targetTypeId = 0;
        long? targetOwnerId = null;
        if (structureTypeId is { } targetStructureTypeId)
        {
            if (targetStructureTypeId != StructureBeaconTravel.PharoluxCynoBeaconType || destinationSystem == origin)
                throw MachoErrors.Notice("That cynosural beacon is no longer available.");
            targetTypeId = targetStructureTypeId;
        }
        else
        {
            if (await deployed.GetAsync(fieldId, cancellationToken) is not { } field
                || !SpaceContainers.IsLitField(field, nowUnixMs())
                || lighterId is { } lighter && (field.Kind != SpaceContainers.CynoFieldKind || field.OwnerId != lighter || field.ActivateAtMs > nowUnixMs())
                || field.SolarSystemId != destinationSystem
                || field.SolarSystemId == origin)
                throw MachoErrors.Notice("That cynosural field is not lit.");
            targetTypeId = field.TypeId;
            targetOwnerId = field.OwnerId;
        }

        var fleet = await fleets.FleetIdForCharacterAsync(character, cancellationToken);
        if (fleet is null || targetOwnerId is { } owner && fleet != await fleets.FleetIdForCharacterAsync(owner, cancellationToken))
            throw Refusal("FleetNotInFleet");
        if (await space.ScanFittingAsync(session, shipId, cancellationToken) is not { } flown
            || statics.Type(flown.Ship.TypeId) is not { } hull)
            throw Refusal("DeniedShipChanged");

        var baseRange = hull.Attributes.GetValueOrDefault(JumpDriveRules.RangeAttribute);
        var fuelType = flown.World.Get(shipId, JumpDriveRules.FuelTypeAttribute);
        var fuelPerLightYear = flown.World.Get(shipId, JumpDriveRules.ConduitFuelAttribute);
        var limit = (int)flown.World.Get(shipId, JumpDriveRules.ConduitPassengerCountAttribute);
        var hullCapacitorShare = flown.World.Get(shipId, JumpDriveRules.CapacitorNeedAttribute);
        if (systems.Get(origin) is { } here && JumpDriveRules.IsWormholeRegion(here.RegionId))
            throw MachoErrors.Notice("Jump drives cannot be used in wormhole space.");
        if (HasActiveIndustrialCore(flown))
            throw MachoErrors.Notice("Your ship cannot perform a conduit jump while an Industrial Core is active.");
        if (flown.World.Get(shipId, JumpDriveRules.CanJumpAttribute) <= 0
            || baseRange <= 0 || fuelType <= 0 || fuelPerLightYear <= 0 || limit <= 0 || hullCapacitorShare <= 0)
            throw MachoErrors.Notice("Your ship is not capable of performing a conduit jump.");

        var passengerAttribute = (int)hull.Attributes.GetValueOrDefault(JumpDriveRules.ConduitPassengerRequirementAttribute);
        var industrial = hull.GroupId == JumpDriveRules.CapitalIndustrialGroup;
        if (industrial || hull.Attributes.GetValueOrDefault(JumpDriveRules.ConduitEnableAttribute) <= 0 || passengerAttribute <= 0)
        {
            var fitted = await ships.FittedModulesAsync(character, shipId, cancellationToken);
            var moduleStatesById = await moduleStates.StatesAsync(fitted.Select(module => module.ItemId), cancellationToken);
            var generator = fitted.FirstOrDefault(module => moduleStatesById[module.ItemId] == ItemState.Online
                && (!industrial || module.TypeId == JumpDriveRules.IndustrialGeneratorType
                    && module.Attributes.GetValueOrDefault(JumpDriveRules.ConduitPassengerRequirementAttribute) == Effects.ModuleAttributes.IsIndustrialJumpConduitPassenger)
                && module.Attributes.GetValueOrDefault(JumpDriveRules.ConduitEnableAttribute) > 0
                && module.Attributes.GetValueOrDefault(JumpDriveRules.ConduitPassengerRequirementAttribute) > 0
                && (module.Attributes.GetValueOrDefault(1298) == hull.GroupId || module.Attributes.GetValueOrDefault(1299) == hull.GroupId));
            if (generator.Attributes is null)
                throw MachoErrors.Notice("Your ship is not capable of performing a conduit jump.");
            if (await skills.LevelAsync(source, JumpDriveRules.JumpPortalGenerationSkill, character, cancellationToken) < 1)
                throw MachoErrors.Notice("Your pilot cannot use a jump portal generator yet (Jump Portal Generation at level one).");
            passengerAttribute = (int)generator.Attributes[JumpDriveRules.ConduitPassengerRequirementAttribute];
        }
        if (!JumpDriveRules.MayJumpTo(JumpDriveRules.KindOf(targetTypeId), hull.GroupId))
            throw MachoErrors.Notice("That cynosural field does not take this ship.");
        if (systems.Get(destinationSystem) is { } entered && JumpDriveRules.EntryRefusal(entered.RegionId) is { } entry)
            throw MachoErrors.Notice(entry);

        var now = nowUnixMs();
        var anchorState = await fatigue.GetAsync(character, cancellationToken);
        if (anchorState.CooldownUntilMs > now)
            throw MachoErrors.Notice("Your jump drive is still cooling down.");
        var lightYears = systems.LightYearsBetween(origin, destinationSystem) ?? throw Refusal("DeniedShipChanged");
        var calibration = await skills.LevelAsync(source, JumpDriveRules.CalibrationSkill, character, cancellationToken);
        if (lightYears > JumpDriveRules.Range(baseRange, calibration, await statics.PerLevelAsync(JumpDriveRules.CalibrationSkill, JumpDriveRules.CalibrationPerLevelAttribute, cancellationToken)))
            throw MachoErrors.Notice("That cynosural field is out of your jump drive's range.");
        var quantity = JumpDriveRules.FuelQuantity(lightYears, fuelPerLightYear);
        if (await ships.FuelHeldAsync(character, shipId, (int)fuelType, cancellationToken) < quantity)
            throw MachoErrors.Notice("Your ship does not have enough jump fuel.");

        var capacitorShare = JumpDriveRules.CapacitorNeed(
            hullCapacitorShare,
            await skills.LevelAsync(source, JumpDriveRules.OperationSkill, character, cancellationToken),
            await statics.PerLevelAsync(JumpDriveRules.OperationSkill, JumpDriveRules.CapacitorNeedPerLevelAttribute, cancellationToken));

        var passengers = new List<(long Character, long Ship, ClientSession Session, double Multiplier)>();
        var members = await fleets.MembersAsync(fleet.Value, cancellationToken);
        foreach (var member in members)
        {
            if (passengers.Count >= limit)
                break;
            if (member.CharacterId == character || !member.AcceptsConduitJumps)
                continue;
            if (sessionOf?.Invoke(member.CharacterId) is not { } memberSession || memberSession.GetInt("shipid") is not { } memberShip || memberShip <= 0)
                continue;
            if (await space.PositionOfAsync(memberSession, memberShip, cancellationToken) is not { } memberAt
                || memberAt.SolarSystemId != origin
                || !anchorAt.WithinSurfaceRange(memberAt, JumpDriveRules.ConduitRangeMeters))
                continue;
            if (await space.ScanFittingAsync(memberSession, memberShip, cancellationToken) is not { } memberFitting
                || memberFitting.World.Get(memberShip, passengerAttribute) <= 0
                || HasActiveIndustrialCore(memberFitting))
                continue;
            var memberState = await fatigue.GetAsync(member.CharacterId, cancellationToken);
            if (memberState.CooldownUntilMs > now)
                continue;
            var memberMultiplier = memberFitting.World.Get(memberShip, JumpDriveRules.FatigueMultiplierAttribute);
            passengers.Add((member.CharacterId, memberShip, memberSession, memberMultiplier));
        }

        var latest = await fleets.MembersAsync(fleet.Value, cancellationToken);
        if (!latest.Any(member => member.CharacterId == character)
            || targetOwnerId is { } beaconOwner && !latest.Any(member => member.CharacterId == beaconOwner))
            throw Refusal("FleetNotInFleet");
        var consenting = latest.Where(member => member.AcceptsConduitJumps).Select(member => member.CharacterId).ToHashSet();
        passengers.RemoveAll(passenger => !consenting.Contains(passenger.Character));

        var distances = passengers.ToDictionary(passenger => passenger.Character,
            passenger => lightYears * passenger.Multiplier);
        distances.Add(character, lightYears * flown.World.Get(shipId, JumpDriveRules.FatigueMultiplierAttribute));
        var participants = passengers.Select(passenger => (passenger.Character, passenger.Ship)).Append((character, shipId)).ToArray();

        long? activationTime = null;
        JumpFatigueState? AfterJump(long id, JumpFatigueState locked)
        {
            var jumpAt = activationTime ??= nowUnixMs();
            if (locked.CooldownUntilMs > jumpAt)
                return null;
            var (fatigueMs, cooldownMs) = JumpDriveRules.AfterJump(Math.Max(0, locked.FatigueUntilMs - jumpAt), distances[id]);
            return new JumpFatigueState(jumpAt + fatigueMs, jumpAt + cooldownMs, jumpAt);
        }

        PyValue answer;
        IReadOnlyDictionary<long, JumpFatigueState> states;
        try
        {
            if (structureTypeId is not null)
                await space.RestoreJumpDestinationAsync(destinationSystem, cancellationToken);
            (answer, states) = await space.SettleConduitJumpAsync(session, character, shipId, fieldId, origin, destinationSystem,
                boundObjectId, fatigue, (int)fuelType, quantity, capacitorShare, participants, AfterJump, cancellationToken);
        }
        catch (Exception error) when (error is not MachoWrappedException and not OperationCanceledException)
        {
            log?.Invoke($"conduit settlement for ship {shipId} failed: {error.Message}");
            throw;
        }

        SpaceBridges.SendJumpTimers(session, states[character], states[character].UpdatedAtMs);
        foreach (var passenger in passengers)
        {
            var state = states[passenger.Character];
            SpaceBridges.SendJumpTimers(passenger.Session, state, state.UpdatedAtMs);
            sessionOf?.Invoke(passenger.Character)?.SendNotification(
                "OnGroupJumpedPassenger", "clientID", new PyLong(character), new PyInt(destinationSystem));
        }
        session.SendNotification("OnGroupJumpAnchorActivated", "clientID", new PyInt(destinationSystem), new PyInt(passengers.Count));
        return answer;
    }

    private bool HasActiveIndustrialCore(ShipSnapshot snapshot) => snapshot.Fitted.Any(module =>
        snapshot.World.Item(module.Id) is { State: >= ItemState.Active }
        && statics.Type(module.TypeId)?.EffectIds.Any(id => Effects.ShipEffect.IsIndustrialCore(statics.Effect(id)?.Name)) == true);

    private static MachoWrappedException Refusal(string name) => MachoErrors.ThrowUserError(name);
}
