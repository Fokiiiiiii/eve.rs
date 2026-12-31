using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Skills;
using Eve.Universe;
using Npgsql;

namespace Eve.Services.Space;

/// <summary>
/// cynosural field lit in another system, and the fleet ships within 2 500 metres of it jump through to the field. The numbers are the SDE's (the generator's
/// The bridge lives in the simulation (command 30) and is kept here for its fleet and its isotopes; a restart ends it, as the simulation's does.
/// </summary>
public sealed class SpaceBridges(
    CharacterShips ships,
    PgModuleStateStore moduleStates,
    DogmaStatic statics,
    PgDeployedStore deployed,
    PgJumpFatigueStore fatigue,
    PgJumpSpoolStore spools,
    DurableScheduler scheduler,
    SolarSystemCatalog systems,
    PgSkillStore skills,
    NpgsqlDataSource source,
    SpaceSessions space,
    FleetStore fleets,
    Func<long> nowUnixMs,
    Action<string>? log = null,
    Func<long, ClientSession?>? sessionOf = null)
{
    private const string ActivationRefund = "space.jump_bridge.activation_refund";
    private sealed record Activation(long CharacterId, long ShipId, int FuelType, long Quantity);

    public void RegisterActivationRecovery() =>
        scheduler.Register(ActivationRefund, async (job, token) =>
        {
            var activation = job.Payload<Activation>();
            if (activation is not { CharacterId: > 0, ShipId: > 0, FuelType: > 0, Quantity: > 0 })
                throw new InvalidDataException("Invalid bridge activation.");
            if (await RefundActivationAsync(job.Connection, job.Transaction, activation, token) is { } change)
                job.AfterCommit(_ =>
                {
                    SendFuelChanges(activation.CharacterId, [change]);
                    return Task.CompletedTask;
                });
        });

    private async Task<ItemChanged?> RefundActivationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Activation activation, CancellationToken token)
    {
        await CharacterShips.LockAsync(connection, transaction, activation.CharacterId, token);
        return await ships.RefundFuelAsync(connection, transaction, activation.CharacterId, activation.ShipId,
            activation.FuelType, activation.Quantity, token);
    }

    /// <summary>An open bridge: its ship, its fleet, the systems, the field it goes to, the fuel rules of the bridging ship, and when it ends.</summary>
    public sealed record JumpBridgeRecord(
        long BridgerCharacterId, long BridgerShipId, long FleetId, int OriginSystemId, int DestinationSystemId, long BeaconId, long FieldId,
        int PassengerAttribute, int FuelTypeId, double FuelPerLightYear, double PortalMassFactor, double AdditionalConsumption, double FatigueMultiplier,
        long ExpiresAtMs)
    {
        internal SemaphoreSlim FuelGate { get; } = new(1, 1);
        internal bool StructureDestination { get; init; }
    }

    private readonly ConcurrentDictionary<long, JumpBridgeRecord> _bridges = new();
    private readonly SemaphoreSlim _activationGate = new(1, 1);
    private readonly object _bridgeNotifications = new();

    /// <summary>Reads the current state of a structure beacon used by an open fleet bridge.</summary>
    public Func<long, CancellationToken, ValueTask<StructureBeaconInfo?>>? StructureBeaconAsync { get; set; }

    /// <summary>The bridges open now, by the ship that opened each.</summary>
    public IReadOnlyCollection<JumpBridgeRecord> Open => _bridges.Values.ToArray();

    /// <summary>
    /// The ship of the session opens a bridge to the lit cynosural field <paramref name="fieldId"/> in <paramref name="destinationSystem"/> (command
    /// <c>CmdBridgeToFleetModuleBeacon</c>, or the deployable variant by the field's id). It needs the matching portal generator fitted, the skill, a lit field of
    /// its own fleet, a Titan only to a standard field and not in high security, the range of its jump drive, and the isotopes of the activation.
    /// </summary>
    public Task OpenAsync(ClientSession session, long fieldId, int destinationSystem, CancellationToken cancellationToken) =>
        OpenAsync(session, fieldId, destinationSystem, null, cancellationToken);

    public Task OpenStructureAsync(
        ClientSession session, long structureId, int structureTypeId, int destinationSystem, CancellationToken cancellationToken) =>
        OpenAsync(session, structureId, destinationSystem, structureTypeId, cancellationToken);

    private async Task OpenAsync(
        ClientSession session, long fieldId, int destinationSystem, int? structureTypeId, CancellationToken cancellationToken)
    {
        await _activationGate.WaitAsync(cancellationToken);
        try
        {
            await OpenLockedAsync(session, fieldId, destinationSystem, structureTypeId, cancellationToken);
        }
        finally
        {
            _activationGate.Release();
        }
    }

    private async Task OpenLockedAsync(
        ClientSession session, long fieldId, int destinationSystem, int? structureTypeId, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || session.GetInt("shipid") is not { } shipId || shipId <= 0)
            throw Refusal("DeniedShipChanged");
        var origin = (int)(session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0);
        if (origin <= 0 || await space.PositionOfAsync(session, shipId, cancellationToken) is null)
            throw Refusal("DeniedShipChanged");

        var now = nowUnixMs();
        var field = structureTypeId is null ? await deployed.GetAsync(fieldId, cancellationToken) : null;
        if (structureTypeId is null
            ? field is null || !SpaceContainers.IsLitField(field, now) || field.SolarSystemId != destinationSystem
            : structureTypeId != StructureBeaconTravel.PharoluxCynoBeaconType || destinationSystem <= 0)
            throw Notify("That cynosural field is not lit.");

        var fleet = await fleets.FleetIdForCharacterAsync(character, cancellationToken);
        if (fleet is null || field is not null && fleet != await fleets.FleetIdForCharacterAsync(field.OwnerId, cancellationToken))
            throw Notify("You are not in the fleet of that cynosural field.");
        if (await ships.ShipTypeOfAsync(character, shipId, cancellationToken) is not { } hullType)
            throw Refusal("DeniedShipChanged");

        await statics.EnsureTypesAsync([hullType], cancellationToken);
        if (statics.Type(hullType) is not { } hull || !hull.Attributes.TryGetValue(JumpDriveRules.RangeAttribute, out var baseRange) || baseRange <= 0
            || !hull.Attributes.ContainsKey(JumpDriveRules.FuelPerLightYearAttribute)
            || !hull.Attributes.TryGetValue(JumpDriveRules.FuelTypeAttribute, out var jumpFuel))
            throw Notify("Your ship has no jump drive.");

        var fitted = await ships.FittedModulesAsync(character, shipId, cancellationToken);
        var moduleStatesById = await moduleStates.StatesAsync(fitted.Select(module => module.ItemId), cancellationToken);
        var generator = fitted.FirstOrDefault(module => moduleStatesById[module.ItemId] == Eve.Dogma.ItemState.Online
            && (structureTypeId is not null
                ? module.TypeId == JumpDriveRules.TitanGeneratorType
                : module.TypeId is JumpDriveRules.TitanGeneratorType or JumpDriveRules.CovertGeneratorType or JumpDriveRules.IndustrialGeneratorType));
        if (generator.Attributes is null || !generator.Attributes.TryGetValue(JumpDriveRules.PortalDurationAttribute, out var lifetime) || lifetime <= 0
            || !generator.Attributes.TryGetValue(JumpDriveRules.PortalPassengerAttribute, out var passengerAttribute)
            || !generator.Attributes.TryGetValue(1298, out var fitsGroup) || (int)fitsGroup != hull.GroupId)
            throw Notify("Your ship is not fitted with an online jump portal generator for that cynosural field.");

        await SweepAsync();
        if (_bridges.ContainsKey(shipId))
            throw Notify("That jump portal generator is already active.");

        var titan = generator.TypeId == JumpDriveRules.TitanGeneratorType;
        var industrial = generator.TypeId == JumpDriveRules.IndustrialGeneratorType;
        var kind = JumpDriveRules.KindOf(structureTypeId ?? field!.TypeId);
        if (titan && kind != JumpDriveRules.FieldKind.Standard && field?.Kind != SpaceContainers.BeaconKind)
            throw Notify("A titan jump bridge goes only to a standard cynosural field or a beacon.");
        if (industrial && kind != JumpDriveRules.FieldKind.Industrial)
            throw Notify("An industrial jump bridge goes only to an industrial cynosural field.");
        if (!JumpDriveRules.MayJumpTo(kind, hull.GroupId))
            throw Notify("That cynosural field does not take this ship.");
        if (systems.Get(destinationSystem) is { } entered && JumpDriveRules.EntryRefusal(entered.RegionId) is { } entry)
            throw Notify(entry);
        if ((titan || industrial) && systems.Get(origin) is { } place && Security.IsHighSecOrHigher(Security.ClassFromLevel(place.Security)))
            throw Notify("Jump drives cannot be used in high-security space.");
        var portalLevel = await LevelAsync(JumpDriveRules.JumpPortalGenerationSkill, character, cancellationToken);
        if (portalLevel < 1)
            throw Notify("Your pilot cannot use a jump portal generator yet (Jump Portal Generation at level one).");

        var lightYears = systems.LightYearsBetween(origin, destinationSystem) ?? throw Refusal("DeniedShipChanged");
        var calibration = await LevelAsync(JumpDriveRules.CalibrationSkill, character, cancellationToken);
        if (lightYears > JumpDriveRules.Range(baseRange, calibration, await PerLevelAsync(JumpDriveRules.CalibrationSkill, JumpDriveRules.CalibrationPerLevelAttribute, cancellationToken)))
            throw Notify("That cynosural field is out of your jump drive's range.");

        var activationFuel = generator.Attributes.TryGetValue(JumpDriveRules.PortalFuelQuantityAttribute, out var baseActivationFuel)
            ? (long)Math.Ceiling(Math.Round(baseActivationFuel * (1 + portalLevel *
                await PerLevelAsync(JumpDriveRules.JumpPortalGenerationSkill, JumpDriveRules.JumpPortalGenerationPerLevelAttribute, cancellationToken)), 6))
            : 0;
        var activationType = generator.Attributes.TryGetValue(JumpDriveRules.PortalFuelTypeAttribute, out var strontium) ? (int)strontium : 0;
        if (activationFuel > 0 && await ships.FuelHeldAsync(character, shipId, activationType, cancellationToken) < activationFuel)
            throw Notify("The bridge ship does not have enough jump portal activation fuel.");

        var capacitor = generator.Attributes.TryGetValue(JumpDriveRules.ModuleCapacitorAttribute, out var need) ? need : 0;
        var immobile = titan ? (long)lifetime : 0;
        var provider = await space.ScanFittingAsync(session, shipId, cancellationToken) ?? throw Refusal("DeniedShipChanged");
        var fuelPerLightYear = provider.World.Get(shipId, JumpDriveRules.FuelPerLightYearAttribute);
        if (!double.IsFinite(fuelPerLightYear) || fuelPerLightYear <= 0)
            throw new InvalidOperationException("The bridge ship has no valid fuel consumption rate.");
        var activation = new Activation(character, shipId, activationType, activationFuel);
        var key = $"bridge-open:{shipId}:{Guid.NewGuid():N}";
        if (activationFuel > 0)
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await CharacterShips.LockAsync(connection, transaction, character, cancellationToken);
            if (!await ships.ReserveBridgeActivationFuelAsync(connection, transaction, character, shipId, activationType, activationFuel, cancellationToken))
                throw Notify("The bridge ship does not have enough jump portal activation fuel.");
            await scheduler.ScheduleAsync(connection, transaction, new JobSpec(ActivationRefund, scheduler.Now + SpaceJumpDrive.SpoolGraceMs)
                { Key = key, Payload = activation }, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        try
        {
            await space.OpenBridgeAsync(session, shipId, fieldId, destinationSystem, (long)lifetime, immobile, JumpDriveRules.BridgeRangeMeters, capacitor, cancellationToken);
        }
        catch
        {
            if (activationFuel > 0)
            {
                try
                {
                    await using var connection = await source.OpenConnectionAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    if (await scheduler.CancelAsync(connection, transaction, ActivationRefund, key))
                    {
                        var change = await RefundActivationAsync(connection, transaction, activation, CancellationToken.None);
                        await transaction.CommitAsync();
                        if (change is not null) SendFuelChanges(character, [change]);
                    }
                }
                catch (Exception refundError)
                {
                    log?.Invoke($"the activation fuel of character {character} could not be refunded after bridge refusal: {refundError.Message}");
                }
            }
            throw;
        }
        if (activationFuel > 0 && !await scheduler.CancelAsync(ActivationRefund, key, CancellationToken.None))
            throw new InvalidOperationException("The bridge activation refund could not be canceled after simulation acceptance.");

        var record = new JumpBridgeRecord(
            character,
            shipId,
            fleet.Value,
            origin,
            destinationSystem,
            fieldId,
            fieldId,
            (int)passengerAttribute,
            (int)jumpFuel,
            fuelPerLightYear,
            generator.Attributes.TryGetValue(JumpDriveRules.PortalMassFactorAttribute, out var massFactor) ? massFactor : 0,
            generator.Attributes.TryGetValue(JumpDriveRules.PortalAdditionalConsumptionAttribute, out var additional) ? additional : 0,
            hull.Attributes.TryGetValue(JumpDriveRules.JumpThroughFatigueAttribute, out var bridgeMultiplier) ? bridgeMultiplier : 1.0,
            now + (long)lifetime)
        {
            StructureDestination = structureTypeId is not null,
        };
        _bridges[shipId] = record;
        await AnnounceAsync(record, true);
        session.SendNotification("OnGroupJumpAnchorActivated", "clientID", new PyInt(destinationSystem), new PyInt(0));
    }

    /// <summary>
    /// The passenger of the session jumps through the bridge of the ship <paramref name="bridgerShipId"/> to the field <paramref name="beaconId"/> in
    /// <paramref name="solarSystemId"/> (command <c>CmdJumpThroughFleet</c>). The passenger is in the bridge's fleet, in its system, of a kind the portal takes
    /// passenger's hull multipliers (1972 and 1971).
    /// </summary>
    public async Task<PyValue> JumpThroughAsync(
        ClientSession session, long bridgerShipId, long beaconId, int solarSystemId, string? boundObjectId, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || session.GetInt("shipid") is not { } shipId || shipId <= 0)
        {
            throw Refusal("DeniedShipChanged");
        }
        var origin = (int)(session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0);
        var passengerPosition = await space.PositionOfAsync(session, shipId, cancellationToken);
        if (origin <= 0 || passengerPosition is null)
        {
            throw Refusal("DeniedShipChanged");
        }
        var now = nowUnixMs();
        if (!_bridges.TryGetValue(bridgerShipId, out var bridge) || bridge.ExpiresAtMs <= now || bridge.DestinationSystemId != solarSystemId
            || bridge.BeaconId != beaconId || bridge.OriginSystemId != origin)
        {
            throw Notify("That fleet bridge is no longer available.");
        }
        if (await fleets.FleetIdForCharacterAsync(character, cancellationToken) != bridge.FleetId)
        {
            throw Notify("You are not in the fleet of that bridge.");
        }
        if (shipId == bridge.BridgerShipId)
        {
            throw Notify("You cannot jump through your own fleet bridge.");
        }
        if (!bridge.StructureDestination &&
            (await deployed.GetAsync(bridge.FieldId, cancellationToken) is not { } target ||
             target.SolarSystemId != solarSystemId || !SpaceContainers.IsLitField(target, nowUnixMs())))
        {
            throw Notify("That cynosural field is not lit.");
        }
        var bridgePosition = await space.PositionOfAsync(session, bridge.BridgerShipId, cancellationToken);
        if (bridgePosition is null)
        {
            throw Notify("That fleet bridge is no longer available.");
        }
        if (!passengerPosition.Value.WithinSurfaceRange(bridgePosition.Value, JumpDriveRules.BridgeRangeMeters))
        {
            throw Notify("You are too far away from the fleet bridge.");
        }
        if (await ships.ShipTypeOfAsync(character, shipId, cancellationToken) is not { } passengerType)
        {
            throw Refusal("DeniedShipChanged");
        }
        await statics.EnsureTypesAsync([passengerType], cancellationToken);
        if (statics.Type(passengerType) is not { } hull)
        {
            throw Refusal("DeniedShipChanged");
        }
        if (!JumpDriveRules.IsPassenger(bridge.PassengerAttribute, hull.Attributes))
        {
            throw Notify("Your ship cannot pass through that jump bridge.");
        }
        var state = await fatigue.GetAsync(character, cancellationToken);
        if (state.CooldownUntilMs > now)
        {
            throw Notify("Your jump drive is still cooling down.");
        }
        var passenger = await space.ScanFittingAsync(session, shipId, cancellationToken) ?? throw Refusal("DeniedShipChanged");
        var mass = Math.Max(hull.Attributes.GetValueOrDefault(JumpDriveRules.MassAttribute),
            passenger.World.Get(shipId, JumpDriveRules.MassAttribute));
        if (!double.IsFinite(mass) || mass <= 0)
        {
            throw new InvalidOperationException("The passenger hull has no valid jump bridge mass.");
        }
        var lightYears = systems.LightYearsBetween(origin, solarSystemId) ?? throw Refusal("DeniedShipChanged");
        var quantity = JumpDriveRules.BridgeFuelQuantity(lightYears, mass, bridge.PortalMassFactor, bridge.FuelPerLightYear, bridge.AdditionalConsumption);
        if (await ships.FuelHeldAsync(bridge.BridgerCharacterId, bridge.BridgerShipId, bridge.FuelTypeId, cancellationToken) < quantity)
        {
            throw Notify("The bridge ship does not have enough jump portal fuel.");
        }
        var passengerMultiplier = hull.Attributes.TryGetValue(JumpDriveRules.FatigueMultiplierAttribute, out var own) ? own : 1.0;
        var (fatigueMs, cooldownMs) = JumpDriveRules.AfterJump(
            Math.Max(0, state.FatigueUntilMs - now), lightYears * passengerMultiplier * bridge.FatigueMultiplier);
        var next = new JumpFatigueState(now + fatigueMs, now + cooldownMs, now);

        var pending = new JumpSpool(character, shipId, bridge.FieldId, solarSystemId, now,
            bridge.FuelTypeId, quantity, state, bridge.BridgerCharacterId, bridge.BridgerShipId);
        if (bridge.StructureDestination)
            await space.RestoreJumpDestinationAsync(solarSystemId, cancellationToken);
        await bridge.FuelGate.WaitAsync(cancellationToken);
        try
        {
            await CheckStructureDestinationAsync(bridge, cancellationToken);
            var fuelChanges = new List<ItemChanged>();
            if (!await ships.DebitJumpAsync(fatigue, spools, pending, next, cancellationToken, fuelChanges))
                throw Notify("The bridge ship does not have enough jump portal fuel.");
            SendFuelChanges(bridge.BridgerCharacterId, fuelChanges);
        }
        finally
        {
            bridge.FuelGate.Release();
        }
        var accepted = false;
        try
        {
            await CheckStructureDestinationAsync(bridge, cancellationToken);
            var passage = await space.BridgeJumpAsync(session, shipId, bridge.BridgerShipId, bridge.FieldId, solarSystemId, boundObjectId, cancellationToken,
                () => accepted = true, (spools, pending),
                bridge.StructureDestination ? (token => StructureDestinationAvailableAsync(bridge, token), RefundAsync) : null);
            // the passenger's client replaces its cached jump timers with the fatigue just written, as a clone jump tells its pilot
            SendJumpTimers(session, next, now);
            return passage;
        }
        catch when (!accepted)
        {
            await RefundAsync();
            throw;
        }

        async Task RefundAsync()
        {
            try
            {
                await bridge.FuelGate.WaitAsync(CancellationToken.None);
                try
                {
                    var restored = new List<ItemChanged>();
                    if (await ships.CancelJumpAsync(fatigue, spools, pending, CancellationToken.None, restored) is not null)
                        SendFuelChanges(bridge.BridgerCharacterId, restored);
                }
                finally
                {
                    bridge.FuelGate.Release();
                }
            }
            catch (Exception refundError)
            {
                log?.Invoke($"the bridge fuel and fatigue of passenger {character} could not be restored after refusal: {refundError.Message}");
            }
        }
    }

    private async Task CheckStructureDestinationAsync(JumpBridgeRecord bridge, CancellationToken token)
    {
        if (bridge.StructureDestination && !await StructureDestinationAvailableAsync(bridge, token))
            throw new InvalidOperationException();
    }

    private async Task<bool> StructureDestinationAvailableAsync(JumpBridgeRecord bridge, CancellationToken token) =>
        StructureBeaconAsync is { } readBeacon && space.CynoJammedAsync is { } jammed &&
        await readBeacon(bridge.FieldId, token) is { TypeId: StructureBeaconTravel.PharoluxCynoBeaconType, ServiceOnline: true } beacon &&
        beacon.SolarSystemId == bridge.DestinationSystemId && !await jammed(bridge.DestinationSystemId, token);

    internal void SendFuelChanges(long characterId, IReadOnlyList<ItemChanged> changes)
    {
        if (sessionOf?.Invoke(characterId) is { } session)
            SendFuelChanges(session, changes, statics, log);
    }

    internal static void SendFuelChanges(ClientSession session, IReadOnlyList<ItemChanged> changes, DogmaStatic statics, Action<string>? log)
    {
        ItemRow FuelRow(Item item)
        {
            var type = statics.Type(item.TypeId);
            return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
                item.Singleton ? -1 : item.Quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0);
        }

        try
        {
            foreach (var change in changes)
                ShipNotifications.SendItemChange(session, change, FuelRow);
        }
        catch (Exception error)
        {
            log?.Invoke($"the jump fuel changes for character {session.CharacterId} could not be sent: {error.Message}");
        }
    }

    /// <summary>Tells the jumping pilot's client its jump timers (the GetTimers tuple: activation, fatigue, and when they were written) once a jump has settled.</summary>
    internal static void SendJumpTimers(ClientSession session, JumpFatigueState state, long nowMs)
    {
        session.SendNotification("OnJumpTimersUpdated", "clientID",
            TimerFileTime(state.CooldownUntilMs, nowMs), TimerFileTime(state.FatigueUntilMs, nowMs),
            new PyLong(Py.FileTimeFromUnixMs(state.UpdatedAtMs > 0 ? state.UpdatedAtMs : nowMs)));
    }

    /// <summary>A jump timer as the client reads it: the FILETIME it ends at, or none once it has run out.</summary>
    private static PyValue TimerFileTime(long untilMs, long nowMs) =>
        untilMs > nowMs ? new PyLong(Py.FileTimeFromUnixMs(untilMs)) : PyNone.Instance;

    internal async Task CloseAfterSimulationLossAsync()
    {
        await _activationGate.WaitAsync();
        try
        {
            foreach (var bridge in _bridges.Values.ToArray())
                if (_bridges.TryRemove(new KeyValuePair<long, JumpBridgeRecord>(bridge.BridgerShipId, bridge)))
                    await AnnounceAsync(bridge, false);
        }
        finally
        {
            _activationGate.Release();
        }
    }

    /// <summary>The bridges whose time is up are closed: their fleet is told (OnBridgeModeChange, not active). Run by the scheduler.</summary>
    public async Task SweepAsync()
    {
        var now = nowUnixMs();
        foreach (var bridge in _bridges.Values.Where(bridge => bridge.ExpiresAtMs <= now).ToArray())
        {
            if (_bridges.TryRemove(new KeyValuePair<long, JumpBridgeRecord>(bridge.BridgerShipId, bridge)))
            {
                await AnnounceAsync(bridge, false);
            }
        }
    }

    /// <summary>Tells every member of the bridge's fleet that the bridge is open or closed (the client keeps the bridge for its jump menu).</summary>
    private async Task AnnounceAsync(JumpBridgeRecord bridge, bool active)
    {
        if (sessionOf is null || await fleets.SnapshotAsync(bridge.FleetId) is not { } snapshot)
        {
            return;
        }
        lock (_bridgeNotifications)
        {
            if (active ? _bridges.GetValueOrDefault(bridge.BridgerShipId) != bridge : _bridges.ContainsKey(bridge.BridgerShipId))
                return;
            foreach (var member in snapshot.Members)
            {
                if (sessionOf(member.CharacterId) is { } session)
                    SendBridge(session, bridge, active);
            }
        }
    }

    public void ReplayFleetBridges(ClientSession session, long fleetId, IReadOnlyList<FleetMemberSnapshot> members)
    {
        var memberIds = members.Select(member => member.CharacterId).ToHashSet();
        lock (_bridgeNotifications)
        {
            var now = nowUnixMs();
            foreach (var bridge in _bridges.Values)
            {
                if (bridge.FleetId == fleetId && bridge.ExpiresAtMs > now && memberIds.Contains(bridge.BridgerCharacterId))
                    SendBridge(session, bridge, true);
            }
        }
    }

    private static void SendBridge(ClientSession session, JumpBridgeRecord bridge, bool active) =>
        session.SendNotification("OnBridgeModeChange", "fleetid",
            new PyLong(bridge.BridgerShipId), new PyInt(bridge.DestinationSystemId), new PyLong(bridge.BeaconId), active ? PyBool.True : PyBool.False);

    /// <summary>A skill's level of a character, 0 when it lacks the skill.</summary>
    private async Task<int> LevelAsync(int skillTypeId, long characterId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await skills.LevelAsync(connection, null!, characterId, skillTypeId, cancellationToken);
    }

    /// <summary>A skill's percentage a level as a fraction, from its own SDE attribute.</summary>
    private async Task<double> PerLevelAsync(int skillTypeId, int attribute, CancellationToken cancellationToken)
    {
        await statics.EnsureTypesAsync([skillTypeId], cancellationToken);
        return statics.Type(skillTypeId) is { } skill && skill.Attributes.TryGetValue(attribute, out var percent)
            ? percent / 100
            : throw new InvalidOperationException($"skill {skillTypeId} has no attribute {attribute} in the SDE");
    }

    private static MachoWrappedException Refusal(string name) => MachoErrors.ThrowUserError(name);

    private static MachoWrappedException Notify(string text) => MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(text)));
}
