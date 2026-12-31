using System.Collections.Concurrent;
using Eve.Crimewatch;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Planets;
using Eve.Scheduler;
using Eve.Services.Ships;
using Eve.Ships;
using Npgsql;
using Eve.Space;
using Eve.Structures;
using Eve.Universe;

namespace Eve.Services.Space;

/// <summary>
/// The cans and wrecks beside a pilot's ship: opened from where the ship is, emptied into the hold, filled from it, and made when cargo is jettisoned. The items are the host's
/// (a can is an item in the solar system, what is in it is in it); the simulation has the ball of each and tells those who see it what is in it (ADR 0007). The rules are the
/// reference's: a container is opened within 2,500 m of its surface (<c>TargetTooFar</c> beyond, <c>FakeItemNotFound</c> when the pilot does not see it), what is in one that is
/// not the pilot's own or its corporation's is not taken while the safety is on (<c>SafetyActivated</c>), a jettisoned can lasts two hours and a new one is made once in three minutes,
/// and a can that is emptied goes at once.
/// </summary>
public sealed partial class SpaceContainers : ISpaceContainers, IDisposable
{
    /// <summary>How far from the surface of a container a pilot can open it.</summary>
    public const double OpenRange = 2500;

    /// <summary>How far ahead of the ship a jettisoned can is put.</summary>
    public const double JettisonDistance = 275;

    // a can has no faction at war: only a pilot that fights in a faction's war gives one (the faction a character is of is not it)

    /// <summary>How long a jettisoned can stays in space.</summary>
    public static readonly TimeSpan CanLifetime = TimeSpan.FromHours(2);

    /// <summary>How long a pilot waits before it can jettison into another can.</summary>
    public static readonly TimeSpan JettisonCooldown = TimeSpan.FromMinutes(3);

    private const int CanGroup = 12;
    private const int WreckGroup = 186;
    private const int SiphonUnitGroup = 1247;
    private const long NpcCorporationFirst = 1_000_000, NpcCorporationLimit = 2_000_000;
    private const int AnalysisBeaconGroup = 4137;
    private const int CanDestructionEffect = 3;
    private const int RemovedCanLocation = 10;
    private const int CargoFlag = CharacterShips.CargoFlag;
    private const int ContainerFlag = CharacterShips.ContainerFlag;
    private const double CanRadiusFallback = 14;

    /// <summary>The drone control distance (attribute 458): how far from its pilot a drone may be sent to work.</summary>
    private const int DroneControlDistanceAttribute = 458;
    /// <summary>The module's maxRange (attribute 54): how far a module's work reaches.</summary>
    private const int ModuleMaxRangeAttribute = 54;

    private readonly NpgsqlDataSource? _source;
    private readonly ISimulation _sim;
    private readonly CharacterShips _ships;
    private readonly PgItemStore _items;
    private readonly PgSpaceItemStore _spaceItems;
    private readonly PgShipConfigurationStore? _shipConfigurations;
    private readonly PgWorkCycleLedger _cycles;
    private readonly PgDeployedStore? _deployed;
    private readonly Dictionary<string, Func<DeployedRecord, Task>> _deployedExpiry;
    private readonly DurableScheduler? _scheduler;
    private readonly IFactBus _events;
    private readonly DogmaStatic _statics;
    private readonly SpaceSessions _space;
    private readonly Func<long> _nowUnixMs;
    /// <summary>When this composition started: a POS battery grant written before it belongs to a host that has gone (see SweepBatteryControlsOnceAsync).</summary>
    private readonly long _startedAtMs;
    private readonly Action<string>? _log;
    private const byte PlacedStarbaseWreck = 1, CheckingStarbaseWreck = 2;
    private readonly ConcurrentDictionary<long, byte> _placed = new();
    private readonly EntityGates _restoreGates = new();
    /// <summary>The belts whose rocks are being seeded now (a second arrival does not seed the same belt twice). Whether a belt has rocks is read from the store.</summary>
    private readonly ConcurrentDictionary<(int SystemId, long BeltId), byte> _seedingBelts = new();
    private readonly ConcurrentDictionary<ulong, long> _cooldownUntil = new();

    /// <summary>The roll of a mining crystal's volatility (a number in 0 to 1, a hit at or under the chance): the host draws it, as EVE.js does.</summary>
    public Func<double> VolatilityRoll { get; set; } = Random.Shared.NextDouble;
    public PgCrimewatchStore? CrimewatchStore { get; set; }
    public Func<long, CancellationToken, Task>? SyncCrimewatchAsync { get; set; }
    public Func<long, CancellationToken, Task<IReadOnlyList<long>>>? FleetMembersOfAsync { get; set; }
    public Func<long, ClientSession?>? FleetSessionOf { get; set; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _abandonedLoot = new();

    internal async Task<(double Capacity, double Used)> ReadSiphonCapacityAsync(ClientSession session, long itemId, CancellationToken token)
    {
        if (_space.SolarSystemOf(session) is not { } system ||
            await _items.GetAsync(itemId, token) is not { Flag: CharacterShips.InSpaceFlag } item ||
            item.LocationId != system)
            return default;

        await _statics.EnsureTypesAsync([item.TypeId], token);
        var capacityAttribute = _statics.AttributeId("capacity") ?? 38;
        if (_statics.Type(item.TypeId) is not { GroupId: SiphonUnitGroup } type ||
            !type.Attributes.TryGetValue(capacityAttribute, out var capacity) || capacity <= 0 || !double.IsFinite(capacity) ||
            await _space.ScenePositionOfAsync(session, itemId, token) is null)
            return default;

        var contents = await _items.InContainerAsync(itemId, token);
        await _statics.EnsureTypesAsync(contents.Select(row => row.TypeId), token);
        var volumeAttribute = _statics.AttributeId("volume") ?? 161;
        var used = contents.Sum(row =>
            Math.Max(0, _statics.Type(row.TypeId)?.Attributes.GetValueOrDefault(volumeAttribute) ?? 0) *
            (row.Singleton ? 1 : Math.Max(0, row.Quantity)));
        return (capacity, used);
    }

    public SpaceContainers(
        ISimulation sim, CharacterShips ships, PgItemStore items, PgSpaceItemStore spaceItems, PgWorkCycleLedger cycles, IFactBus events, DogmaStatic statics,
        SpaceSessions space, Func<long> nowUnixMs, Action<string>? log = null, TimeSpan? sweepEvery = null, PgDeployedStore? deployed = null,
        DurableScheduler? scheduler = null, NpgsqlDataSource? source = null)
    {
        (_sim, _ships, _items, _spaceItems, _cycles, _events, _statics, _space, _nowUnixMs, _log) = (sim, ships, items, spaceItems, cycles, events, statics, space, nowUnixMs, log);
        (_deployed, _scheduler, _source) = (deployed, scheduler, source);
        _scheduler?.Register(ContainerAnchorJob, FinishContainerAnchorAsync);
        _ships.LockFittingDepotAsync = LockFittingDepotAsync;
        _ships.LockMaintenanceBayFittingAsync = LockMaintenanceBayFittingAsync;
        _startedAtMs = _nowUnixMs();
        _shipConfigurations = source is null ? null : new PgShipConfigurationStore(source, spaceItems.Schema);
        _deployedExpiry = new() { [MobileDepotKind] = ExpireUtilityAsync, [TractorKind] = ExpireUtilityAsync, [JumpUnitKind] = ExpireUtilityAsync, [ScanInhibitorKind] = ExpireUtilityAsync, [CynoFieldKind] = ExpireCynoFieldAsync, [DisruptorKind] = ExpireDisruptorAsync, [InhibitorKind] = ExpireDisruptorAsync, [BeaconKind] = ExpireBeaconAsync, [ObservatoryKind] = ExpireDisruptorAsync };
        RegisterDeployedKind(FilamentTraceKind, record => _space.RemoveFilamentAsync(record.DeployableId),
            (record, now) => _space.ShowFilamentAsync(record, now, CancellationToken.None));
        // what the simulation held is gone with it; a scene that is made gets what lies in its system, and a wreck the host puts in space is kept
        _sim.Received += OnReceived;
        _sim.Lost += Forgotten;
        _space.SystemEntered += SystemEntered;
        _space.WreckPlaced += WreckPlaced;
        _space.PlacePersistedWreckAsync = PlacePersistedWreckAsync;
        // the rocks of a belt are items of the store: a module's target is looked up here (SpaceSessions.ActivateAsync)
        _space.TypeOfSpaceItemAsync = async (id, _) => (await _items.GetAsync(id))?.TypeId;
        _space.MayPullAsync = MayPullAsync;
        _space.CommandBurstSourceInForceFieldAsync = IsCommandBurstSourceInForceFieldAsync;
        _space.BatteryTargetingHandler = BatteryTargetingAsync;
        _space.BatteryControlRefused = BatteryControlRefusedAsync;
        _space.BatteryFireHandler = BatteryFireAsync;
        _space.PrepareBeltsForBindAsync = PrepareNaturalBeltsAsync;
    }

    public void Dispose()
    {
        _sim.Received -= OnReceived;
        if (_ships.LockFittingDepotAsync == LockFittingDepotAsync) _ships.LockFittingDepotAsync = null;
        if (_ships.LockMaintenanceBayFittingAsync == LockMaintenanceBayFittingAsync) _ships.LockMaintenanceBayFittingAsync = null;
        _sim.Lost -= Forgotten;
        _space.SystemEntered -= SystemEntered;
        _space.WreckPlaced -= WreckPlaced;
        if (_space.PlacePersistedWreckAsync == PlacePersistedWreckAsync)
            _space.PlacePersistedWreckAsync = null;
        if (_space.CommandBurstSourceInForceFieldAsync == IsCommandBurstSourceInForceFieldAsync)
            _space.CommandBurstSourceInForceFieldAsync = null;
        if (_space.PrepareBeltsForBindAsync == PrepareNaturalBeltsAsync)
            _space.PrepareBeltsForBindAsync = null;
    }

    private void Forgotten()
    {
        _placed.Clear();
        Interlocked.Increment(ref _sentryEpoch);
    }

    public bool IsInSpace(ClientSession session) => _space.IsInSpace(session);

    public Task FlushModuleStateAsync(ClientSession session) => _space.FlushModuleStateAsync(session);

    public void RequirePublicMoveSettled(ClientSession session) => _space.RequirePublicMoveSettled(session);

    public int? SolarSystemOf(ClientSession session) => _space.SolarSystemOf(session);

    private static InvalidOperationException Unavailable() => new("The space container operation lacks simulation or storage state.");

    private ItemRow RowOf(Item item)
    {
        var type = _statics.Type(item.TypeId);
        var quantity = item.Singleton && !item.BlueprintCopy ? -1 : item.QuantityForClient();
        return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0);
    }

    private bool IsCan(Item container) => container.TypeId == CharacterShips.CargoContainerTypeId;

    private static bool IsStructureDropContainer(Item item) =>
        StructureUnanchorDrop.IsFittingsContainer(item.TypeId, item.CustomInfo) ||
        StructureDestructionLoot.IsContainer(item.TypeId, item.CustomInfo);

    // ── opening ──────────────────────────────────────────────────────────────

    public Func<long, CancellationToken, ValueTask<bool>>? IsActiveSkyhookCustomsAsync { get; set; }

    public async Task<Item?> OpenAsync(ClientSession session, long containerId, CancellationToken cancellationToken) =>
        (await OpenContainerAsync(session, containerId, "NotCloseEnoughToOpen", cancellationToken))?.Item;

    private async Task<(Item Item, bool IsSite)?> OpenContainerAsync(
        ClientSession session, long containerId, string siteRangeError, CancellationToken cancellationToken, bool abandoning = false)
    {
        var inSpace = _space.IsInSpace(session);
        var system = _space.SolarSystemOf(session);
        var item = await _items.GetAsync(containerId, cancellationToken);
        if (!inSpace || system is not { } solarSystem || item is null || item.LocationId != solarSystem)
            return null;

        await _statics.EnsureTypesAsync([item.TypeId], cancellationToken);
        var type = _statics.Type(item.TypeId);
        if (type is null) return null;
        if (item.CustomInfo == ISpaceContainers.EpicDeliveryMarker &&
            (item.OwnerId != session.CharacterId || !_space.IsInPublicSystem(session, solarSystem)))
            return null;
        if (type.GroupId is MobileDepotGroup or TractorGroup)
        {
            if (item.OwnerId != session.CharacterId || _deployed is null ||
                await _deployed.GetAsync(containerId, cancellationToken) is not { Kind: MobileDepotKind or TractorKind } depot ||
                depot.GroupId != type.GroupId || !AvailableStorage(depot, solarSystem, item.OwnerId, _nowUnixMs()))
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            if (await MeasureContainerAsync(session, [containerId], cancellationToken) > OpenRange)
                throw MachoErrors.ThrowUserError(siteRangeError, ("maxdist", new PyInt((int)OpenRange)));
            return (item, false);
        }
        if (type.GroupId == ControlTowerGroup && _deployed is not null &&
            await _deployed.GetAsync(containerId, cancellationToken) is { Kind: ControlTowerKind } tower)
        {
            await RequireControlTowerAccessAsync(session, tower, false, cancellationToken);
            return (item, false);
        }
        if (type is { CategoryId: StarbaseCategoryId, GroupId: ShipMaintenanceArrayGroup })
        {
            await CheckPosShipMaintenanceInventoryAsync(session, item, cancellationToken);
            return (item, false);
        }
        if (!IsStructureDropContainer(item) && IsSiteContainerGroup(type.GroupId) && SiteContainers is { } siteStore
            && await siteStore.GetAsync(containerId, cancellationToken) is { } site)
        {
            if (site.TypeId != item.TypeId || site.GroupId != type.GroupId || site.SolarSystemId != solarSystem)
                return null;
            await CheckSiteContainerAccessAsync(session, site, siteRangeError, cancellationToken);
            return (item, true);
        }
        if (type is { CategoryId: StarbaseCategoryId, GroupId: SiloGroupId })
        {
            if (!await ValidatePosProductionInventoryAsync(session, item, "viewput", cancellationToken))
                throw MachoErrors.ThrowUserError("STARBASE_PRODUCTION_ACCESS_DENIED");
            return (item, false);
        }
        if (IsPosStorage(item))
        {
            await RequireCorporateHangarAccessAsync(session, item, cancellationToken);
            return (item, false);
        }
        var skyhook = item.TypeId == Customs.SkyhookTypeId;
        if (skyhook && (IsActiveSkyhookCustomsAsync is not { } isActive || !await isActive(containerId, cancellationToken)))
            return null;

        var customs = type.GroupId == Customs.OfficeGroupId || skyhook;
        var groupName = _statics.GroupName(type.GroupId);
        if (type.GroupId != CanGroup && type.GroupId != WreckGroup && type.GroupId != AnalysisBeaconGroup && !customs &&
            type.GroupId is not 340 and not 448 and not 649 and not MissionContainerGroup &&
            !groupName.Equals("Biomass", StringComparison.OrdinalIgnoreCase) &&
            !IsStructureDropContainer(item))
            return null;
        if (type.GroupId == AnalysisBeaconGroup && item.CustomInfo != "analysis_beacon_wreck"
            && !HasAnalysisBeaconLootAccess(item, session.CharacterId)) return null;

        var args = customs
            ? new[] { (double)containerId, (double)session.GetInt("shipid")!.Value }
            : [(double)containerId];
        if (await MeasureContainerAsync(session, args, cancellationToken) > OpenRange
            && !(abandoning && type.GroupId is CanGroup or WreckGroup))
            throw MachoErrors.ThrowUserError(siteRangeError, ("maxdist", new PyInt((int)OpenRange)));
        return (item, false);
    }

    private async Task<double> MeasureContainerAsync(ClientSession session, double[] args, CancellationToken cancellationToken)
    {
        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.Measure, args, cancellationToken);
        }
        catch (SimUnavailableException)
        {
            throw Unavailable();
        }
        // not in the scene, or not in view: the reference answers as for an item that is not there
        if (!reply.Accepted || reply.Distance is not { } distance || !double.IsFinite(distance))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        return distance;
    }

    private async Task<bool> MayTakeFromAsync(long characterId, Item container, CancellationToken cancellationToken, SpaceItem? rights = null)
    {
        if (container.CustomInfo == "analysis_beacon_wreck")
        {
            return true;
        }
        if (container.CustomInfo?.StartsWith("analysis_beacon_loot:", StringComparison.Ordinal) == true)
            return HasAnalysisBeaconLootAccess(container, characterId);
        if (Eve.Structures.StructureUnanchorDrop.IsFittingsContainer(container.TypeId, container.CustomInfo) ||
            _abandonedLoot.ContainsKey(container.Id) || container.OwnerId == characterId)
        {
            return true;
        }
        rights ??= await _spaceItems.GetAsync(container.Id, cancellationToken);
        return rights is not null && (IsAbandoned(rights) || await HasSharedLootRightsAsync(characterId, rights, cancellationToken));
    }

    private async Task<bool> HasSharedLootRightsAsync(long characterId, SpaceItem rights, CancellationToken cancellationToken)
    {
        if (rights.LootFleetId > 0 && _space.FleetIdOfAsync is { } fleetOf &&
            await fleetOf(characterId, cancellationToken) == rights.LootFleetId)
        {
            return true;
        }
        return rights.CorporationId > 0 && rights.CorporationId is not (>= NpcCorporationFirst and < NpcCorporationLimit)
            && await _ships.CharacterAsync(characterId, cancellationToken) is { } pilot
            && rights.CorporationId == pilot.CorporationId;
    }

    public async Task<bool> MayTakeFromAsync(ClientSession session, Item container, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId) return false;
        if (container.RunSpaceProvenance is { Role: RunSpaceItemRole.RewardWreck, Scope: var scope })
            return IsInRewardWreckRoom(session, scope);
        if (IsPosStorage(container))
            return false; // POS withdrawals check ownership and permissions inside the inventory transaction.
        if (IsPosProductionInventory(container))
            return await ValidatePosProductionInventoryAsync(session, container, "viewputtake", cancellationToken);
        if (_statics.Type(container.TypeId)?.GroupId == ControlTowerGroup)
            return await OpenAsync(session, container.Id, cancellationToken) is not null;
        if (_statics.Type(container.TypeId)?.GroupId is MobileDepotGroup or TractorGroup)
            return await OpenAsync(session, container.Id, cancellationToken) is not null;
        if (IsStructureDropContainer(container))
            return await OpenAsync(session, container.Id, cancellationToken) is not null
                && (IsFreeSpaceLoot(session, container) || await MayTakeFromAsync(characterId, container, cancellationToken));
        if (_statics.Type(container.TypeId) is { } type && IsSiteContainerGroup(type.GroupId))
            return await OpenContainerAsync(session, container.Id, "NotCloseEnoughToOpen", cancellationToken) is { IsSite: true };
        return IsFreeSpaceLoot(session, container) || await MayTakeFromAsync(characterId, container, cancellationToken);
    }

    public async Task<bool> MayViewFromAsync(ClientSession session, Item container, CancellationToken cancellationToken)
    {
        if (container.RunSpaceProvenance is { Role: RunSpaceItemRole.RewardWreck, Scope: var scope })
            return IsInRewardWreckRoom(session, scope);
        if (IsPosStorage(container))
        {
            await RequireCorporateHangarAccessAsync(session, container, cancellationToken);
            return true;
        }
        if (IsPosShipMaintenanceArray(container))
            return await CheckPosShipMaintenanceInventoryAsync(session, container, cancellationToken);
        if (IsPosProductionInventory(container))
            return await ValidatePosProductionInventoryAsync(session, container, "viewput", cancellationToken);
        return await MayTakeFromAsync(session, container, cancellationToken)
            || (SpaceLootTheftSystem(session, container) is not null
                && await OpenContainerAsync(session, container.Id, "NotCloseEnoughToOpen", cancellationToken) is not null);
    }

    private bool IsFreeSpaceLoot(ClientSession session, Item container, bool scooping = false) =>
        (IsCan(container) || IsStructureDropContainer(container) || _statics.Type(container.TypeId)?.GroupId == WreckGroup || scooping)
        && container.CustomInfo?.StartsWith("analysis_beacon_", StringComparison.Ordinal) != true
        && _space.SolarSystemOf(session) is { } system && container.LocationId == system
        && _space.SecurityOfSystem(system) is { } security && Security.IsZeroSec(Security.ClassFromLevel(security));

    private int? SpaceLootTheftSystem(ClientSession session, Item container, bool scooping = false) =>
        (IsCan(container) || IsStructureDropContainer(container) || _statics.Type(container.TypeId)?.GroupId == WreckGroup || scooping)
        && container.CustomInfo?.StartsWith("analysis_beacon_", StringComparison.Ordinal) != true
        && _space.SolarSystemOf(session) is { } system && container.LocationId == system
        && _space.SecurityOfSystem(system) is > 0
            ? system : null;

    private async Task<Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>?> SpaceLootTheftAsync(
        ClientSession session, long characterId, Item container, CancellationToken cancellationToken, bool scooping = false)
    {
        if (container.RunSpaceProvenance is { Role: RunSpaceItemRole.RewardWreck, Scope: var scope })
        {
            if (IsInRewardWreckRoom(session, scope))
                return null;
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        }
        if (IsFreeSpaceLoot(session, container, scooping) || await MayTakeFromAsync(characterId, container, cancellationToken))
            return null;
        if (SpaceLootTheftSystem(session, container, scooping) is not { } system || CrimewatchStore is not { } crimewatch)
            throw MachoErrors.ThrowUserError("SafetyActivated");
        if (_space.WeaponTargetContextOf is { } readTarget &&
            await _spaceItems.GetAsync(container.Id, cancellationToken) is { CharacterId: > 0 } rights &&
            rights.CharacterId == container.OwnerId &&
            await readTarget(characterId, rights.CharacterId, cancellationToken) is { TargetIsPlayerProperty: true } target &&
            (target.TargetIsCriminal || target.TargetIsSuspect || target.TargetIsOutlaw ||
             target.ActiveLimitedEngagement || target.ActiveWar))
            return null;
        if (await crimewatch.SafetyOfAsync(characterId, cancellationToken) > SafetyLevel.Partial)
        {
            const int typeIdKind = 4; // UE_TYPEID
            throw MachoErrors.ThrowUserError("LootTheftDeniedSafetyPreventsSuspect",
                ("containerName", Py.Tuple(new PyInt(typeIdKind), new PyInt(container.TypeId))));
        }
        return (connection, transaction, token) =>
            crimewatch.FlagAsSuspectAsync(connection, transaction, characterId, system, _nowUnixMs(), token);
    }

    private bool IsInRewardWreckRoom(ClientSession session, RunSpaceItemScope scope) =>
        _space.RunSpaceScopeOf(session) is { } current &&
        current.ContentId == scope.ContentId && current.InstanceId == scope.InstanceId &&
        current.RoomOrdinal == scope.RoomOrdinal && current.SpaceLocationId == scope.SpaceLocationId;

    public async Task<bool> MayDepositIntoAsync(ClientSession session, Item container, Item item, CancellationToken cancellationToken) =>
        !IsPosProductionInventory(container)
            ? RequireDelivery(container, item)
            : await ValidatePosSiloDepositAsync(session, container, item, cancellationToken);

    private bool HasAnalysisBeaconLootAccess(Item item, long? characterId)
    {
        var fields = item.CustomInfo?.Split(':');
        return characterId is > 0 && fields is { Length: 3 } && fields[0] == "analysis_beacon_loot"
            && long.TryParse(fields[1], out var linkedPilot) && linkedPilot == characterId.Value
            && long.TryParse(fields[2], out var accessUntil) && _nowUnixMs() < accessUntil;
    }

    /// <summary>
    /// Whether the pilot has the stored rights to pull the wreck or can with a tractor beam.
    /// </summary>
    private async Task<bool?> MayPullAsync(long characterId, long wreckId, CancellationToken cancellationToken)
    {
        var item = await _items.GetAsync(wreckId, cancellationToken);
        if (item is not null && Eve.Structures.StructureUnanchorDrop.IsArtifact(item.CustomInfo))
        {
            return true;
        }
        if (await _spaceItems.GetAsync(wreckId, cancellationToken) is not { } rights)
        {
            return null;
        }
        if (item is not null && IsSecureContainerGroup(rights.GroupId) && ContainerState(rights, item) != ContainerAnchorState.Free)
            return false;
        if (IsAbandoned(rights) || rights.CharacterId == characterId)
        {
            return true;
        }
        return await HasSharedLootRightsAsync(characterId, rights, cancellationToken);
    }

    private static bool IsAbandoned(SpaceItem? item) =>
        item is { CharacterId: 0, CorporationId: 0, AllianceId: 0, WarFactionId: 0, LootFleetId: 0 };

    private static SpaceItem Abandon(SpaceItem item) =>
        item with { CharacterId = 0, CorporationId = 0, AllianceId = 0, WarFactionId = 0, LootFleetId = 0 };

    /// <summary>Validates the whole request before releasing any loot rights; contents stay in their container.</summary>
    public async Task AbandonLootAsync(ClientSession session, IReadOnlyList<long> containerIds, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId || !_space.IsInSpace(session))
        {
            return;
        }

        var targets = new List<(Item Container, SpaceItem? Rights)>();
        foreach (var containerId in containerIds.Distinct())
        {
            if (await OpenContainerAsync(session, containerId, "NotCloseEnoughToOpen", cancellationToken, abandoning: true)
                is not { Item: var container })
            {
                continue;
            }
            if (IsPosShipMaintenanceArray(container) || _statics.Type(container.TypeId) is { } type && IsSecureContainer(type))
                continue;
            var rights = await _spaceItems.GetAsync(containerId, cancellationToken);
            if (!IsFreeSpaceLoot(session, container) && !await MayTakeFromAsync(characterId, container, cancellationToken, rights))
            {
                throw MachoErrors.ThrowUserError("AbandonWreckNotOwner");
            }
            targets.Add((container, rights));
        }

        foreach (var (container, rights) in targets)
        {
            var current = await _spaceItems.GetAsync(container.Id, cancellationToken) ?? rights;
            var saved = false;
            if (current is not null && !IsAbandoned(current))
            {
                await _spaceItems.SaveAsync(Abandon(current), cancellationToken);
                saved = true;
            }
            var addedToAbandonedCache = _abandonedLoot.TryAdd(container.Id, 0);
            CommandReply reply;
            try
            {
                reply = await _sim.ChangeWreckAsync((ulong)session.SessionId, container.Id, isEmpty: null, abandoned: true, cancellationToken: cancellationToken);
            }
            catch (SimUnavailableException)
            {
                if (addedToAbandonedCache)
                    _abandonedLoot.TryRemove(container.Id, out _);
                if (saved && current is not null)
                    await _spaceItems.SaveAsync(current, CancellationToken.None);
                throw Unavailable();
            }
            catch
            {
                if (addedToAbandonedCache)
                    _abandonedLoot.TryRemove(container.Id, out _);
                if (saved && current is not null)
                    await _spaceItems.SaveAsync(current, CancellationToken.None);
                throw;
            }
            if (!reply.Accepted)
            {
                if (addedToAbandonedCache)
                    _abandonedLoot.TryRemove(container.Id, out _);
                if (saved && current is not null)
                    await _spaceItems.SaveAsync(current, CancellationToken.None);
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            }
        }
    }

    // ── moving goods ─────────────────────────────────────────────────────────

    public Task<long?> MoveAsync(ClientSession session, long itemId, long sourceId, long destinationId, long? quantity, CancellationToken cancellationToken) =>
        MoveAsync(session, itemId, sourceId, destinationId, quantity, null, cancellationToken);

    public async Task<long?> MoveAsync(ClientSession session, long itemId, long sourceId, long destinationId, long? quantity,
        int? destinationFlag, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId || session.GetInt("shipid") is not { } shipId || !_space.IsInSpace(session))
            return null;
        var toShip = destinationId == shipId;
        if (toShip == (sourceId == shipId)) return null;
        var containerId = toShip ? sourceId : destinationId;
        if (await OpenContainerAsync(session, containerId, toShip ? "NotCloseEnoughToLoot" : "NotCloseEnoughToAdd", cancellationToken) is not { } opened)
            return await MoveSharedFleetHangarAsync(session, characterId, shipId, containerId, !toShip,
                [itemId], quantity, destinationFlag ?? CargoFlag, cancellationToken);
        var (container, site) = opened;
        if (container.CustomInfo == ISpaceContainers.EpicDeliveryMarker)
            return !toShip && destinationFlag is (null or CargoFlag or ContainerFlag) && DeliverEpicCargoAsync is { } deliver
                ? await deliver(session, container, shipId, [itemId], quantity, cancellationToken)
                : null;
        if (!toShip)
        {
            switch (_statics.Type(container.TypeId)?.GroupId)
            {
                case TractorGroup:
                    return null;
                case MobileDepotGroup:
                    return await DepositIntoDepotAsync(session, characterId, container, [itemId], quantity, cancellationToken);
            }
        }
        if (IsPosStorage(container))
            return await MoveCorporateHangarAsync(session, container, characterId, shipId, toShip,
                [itemId], destinationFlag, quantity, cancellationToken);
        if (_statics.Type(container.TypeId)?.GroupId == ControlTowerGroup)
            return (await MoveControlTowerBayAsync(session, container, [itemId], shipId, toShip, destinationFlag, quantity, cancellationToken))[0];
        var maintenanceArray = IsPosShipMaintenanceArray(container);
        var customs = container.TypeId is Customs.OfficeTypeId or Customs.SkyhookTypeId;
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? theft = null;
        if (customs && !toShip)
            return null;
        if (toShip && !customs && !maintenanceArray)
        {
            if (IsPosProductionInventory(container))
            {
                if (!await MayTakeFromAsync(session, container, cancellationToken))
                    throw MachoErrors.ThrowUserError("STARBASE_PRODUCTION_ACCESS_DENIED");
            }
            else if (!site)
                theft = await SpaceLootTheftAsync(session, characterId, container, cancellationToken);
        }
        else if (!toShip)
        {
            if (site)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("This site container only holds loot.")));
            if (await _items.GetAsync(itemId, cancellationToken) is not { } item)
                return null;
            if (!await MayDepositIntoAsync(session, container, item, cancellationToken))
                throw MachoErrors.ThrowUserError("STARBASE_PRODUCTION_PROVISION_INVALID");
        }
        var wasEmpty = !customs && !maintenanceArray && (await _items.InContainerAsync(containerId, cancellationToken)).Count == 0;
        var containerGroup = _statics.Type(container.TypeId)?.GroupId;
        var targetFlag = toShip ? destinationFlag ?? CargoFlag
            : containerGroup is MobileDepotGroup or TractorGroup ? CargoFlag : ContainerFlag;
        switch (await _ships.MoveInSpaceAsync(characterId, itemId, sourceId, destinationId, quantity, targetFlag, cancellationToken,
            personalSourceFlag: customs ? ItemFlags.Hangar : null, beforeCommit: ExtendAnchoredContainerLife(container, theft),
            authorizeMaintenanceArray: maintenanceArray ? (locked, connection, transaction, token) =>
                AuthorizePosMaintenanceInventoryMoveAsync(session, locked, !toShip, connection, transaction, token) : null))
        {
            case ShipRefused refused:
                throw ShipErrors.Of(refused, _statics);
            case ShipChanged { Stacks: { } stacks } changed:
                if (theft is not null && SyncCrimewatchAsync is { } sync)
                    await sync(characterId, CancellationToken.None);
                if (customs || maintenanceArray || containerGroup is MobileDepotGroup or TractorGroup)
                    SendContainerItemChanges(session, stacks, containerGroup is MobileDepotGroup or TractorGroup ? container.Id : null);
                else
                {
                    await TellMoveAsync(session, shipId, container, toShip, site, wasEmpty, stacks, targetFlag, cancellationToken);
                    if (toShip)
                        await TellFleetLootAsync(session, characterId, shipId, container, stacks);
                }
                return changed.ItemId;
            default:
                if (maintenanceArray) throw MachoErrors.ThrowUserError("FakeItemNotFound");
                return null;
        }
    }

    private async Task TellMoveAsync(ClientSession session, long shipId, Item container, bool toShip, bool site, bool wasEmpty,
        IReadOnlyList<ItemChanged> stacks, int destinationFlag, CancellationToken cancellationToken)
    {
        var ulongSession = (ulong)session.SessionId;
        var context = Py.Tuple(new PyStr("Ship"), InventoryWire.Id(shipId), new PyStr("ShipCargo"));
        foreach (var stack in stacks)
        {
            if (toShip)
                Eve.Services.Ships.ShipNotifications.SendItemsChanged(session, stack, RowOf, context);
            else
                Eve.Services.Ships.ShipNotifications.SendItemChange(session, stack, RowOf);
        }
        var empty = (await _items.InContainerAsync(container.Id, cancellationToken)).Count == 0;
        var disposed = toShip && empty && IsCan(container);
        if (!site && !disposed && (toShip || wasEmpty))
            await TellChangeAsync(ulongSession, container.Id, empty);
        if (toShip)
            session.SendNotification("OnClientEvent_MoveFromCargoToHangar", "clientID", InventoryWire.Id(container.Id), InventoryWire.Id(shipId), new PyInt(destinationFlag));
        if (site && toShip && empty)
            TellLootWindowEmpty(session, container, stacks);
        if (disposed)
            await RemoveEmptyCanAsync(session, container, cancellationToken);
    }

    public Task<bool?> MoveAllAsync(ClientSession session, IReadOnlyList<long> itemIds, long sourceId, long destinationId, CancellationToken cancellationToken) =>
        MoveAllAsync(session, itemIds, sourceId, destinationId, null, cancellationToken);

    public Task<bool?> MoveAllAsync(ClientSession session, IReadOnlyList<long> itemIds, long sourceId, long destinationId,
        int? destinationFlag, CancellationToken cancellationToken) =>
        MoveAllAsync(session, itemIds, sourceId, destinationId, destinationFlag, null, cancellationToken);

    public async Task<bool?> MoveAllAsync(ClientSession session, IReadOnlyList<long> itemIds, long sourceId, long destinationId,
        int? destinationFlag, long? quantity, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId || session.GetInt("shipid") is not { } shipId || !_space.IsInSpace(session)
            || destinationId != shipId && sourceId != shipId)
            return null;
        var flag = destinationFlag ?? CargoFlag;
        if (destinationId != shipId)
        {
            if (flag is CargoFlag or ContainerFlag &&
                await _items.GetAsync(destinationId, cancellationToken) is { } candidate)
            {
                if (candidate.CustomInfo == ISpaceContainers.EpicDeliveryMarker)
                    return await OpenContainerAsync(session, destinationId, "NotCloseEnoughToAdd", cancellationToken) is { } delivery &&
                        DeliverEpicCargoAsync is { } deliver &&
                        await deliver(session, delivery.Item, shipId, itemIds, quantity, cancellationToken) is not null
                        ? true : null;

                await _statics.EnsureTypesAsync([candidate.TypeId], cancellationToken);
                if (_statics.Type(candidate.TypeId)?.GroupId == MobileDepotGroup &&
                    await OpenContainerAsync(session, destinationId, "NotCloseEnoughToAdd", cancellationToken) is { } depot)
                    return await DepositIntoDepotAsync(session, characterId, depot.Item, itemIds, quantity, cancellationToken) is not null
                        ? true : null;
            }
            if ((flag is 0 or CargoFlag or ContainerFlag or 122 or ItemFlags.Hangar or ItemFlags.HiSlot0 or (>= ItemFlags.CorpSAG1 and <= ItemFlags.CorpSAG7))
                && await OpenContainerAsync(session, destinationId, "NotCloseEnoughToAdd", cancellationToken) is { } target)
            {
                if (IsPosStorage(target.Item))
                    return await MoveCorporateHangarAsync(session, target.Item, characterId, shipId, false,
                        itemIds, destinationFlag, quantity, cancellationToken) > 0;
                if (flag is ContainerFlag or 122 && _statics.Type(target.Item.TypeId)?.GroupId == ControlTowerGroup)
                    return (await MoveControlTowerBayAsync(session, target.Item, itemIds, shipId, false, flag, quantity, cancellationToken)).Count > 0;
                if (!target.IsSite && flag is 0 or CargoFlag or ContainerFlag &&
                    _statics.Type(target.Item.TypeId) is { } type && _ships.IsCargoContainerType(type))
                    return await DepositIntoCargoContainerAsync(session, target.Item, characterId, shipId, itemIds, quantity, cancellationToken);
            }
            return await MoveSharedFleetHangarAsync(session, characterId, shipId, destinationId, true,
                itemIds, quantity, flag, cancellationToken) is not null ? true : null;
        }
        if (sourceId == shipId)
        {
            switch (await _ships.MoveAllInSpaceAsync(characterId, itemIds, sourceId, flag, cancellationToken, quantity, betweenHolds: true))
            {
                case ShipRefused refused:
                    throw ShipErrors.Of(refused, _statics);
                case ShipChanged { Stacks: { } stacks }:
                    foreach (var stack in stacks)
                        ShipNotifications.SendItemChange(session, stack, RowOf);
                    return true;
                default:
                    return null;
            }
        }
        if (await OpenContainerAsync(session, sourceId, "NotCloseEnoughToLoot", cancellationToken) is not { } opened)
            return await MoveSharedFleetHangarAsync(session, characterId, shipId, sourceId, false,
                itemIds, quantity, flag, cancellationToken) is not null ? true : null;
        var (container, site) = opened;
        if (container.CustomInfo == ISpaceContainers.EpicDeliveryMarker)
            return null;
        if (IsPosStorage(container))
            return await MoveCorporateHangarAsync(session, container, characterId, shipId, true,
                itemIds, flag, quantity, cancellationToken) > 0;
        if (_statics.Type(container.TypeId)?.GroupId == ControlTowerGroup)
            return (await MoveControlTowerBayAsync(session, container, itemIds, shipId, true, flag, quantity, cancellationToken)).Count > 0;
        if (IsPosShipMaintenanceArray(container))
            return null; // Stored hulls use the single-item move or launch and board operations.
        var customs = container.TypeId is Customs.OfficeTypeId or Customs.SkyhookTypeId;
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? theft = null;
        if (!customs)
        {
            if (IsPosProductionInventory(container))
            {
                if (!await MayTakeFromAsync(session, container, cancellationToken))
                    throw MachoErrors.ThrowUserError("STARBASE_PRODUCTION_ACCESS_DENIED");
            }
            else if (!site)
                theft = await SpaceLootTheftAsync(session, characterId, container, cancellationToken);
        }
        switch (await _ships.MoveAllInSpaceAsync(characterId, itemIds, sourceId, flag, cancellationToken, quantity,
            personalSourceFlag: customs ? ItemFlags.Hangar : null, beforeCommit: ExtendAnchoredContainerLife(container, theft)))
        {
            case ShipRefused refused:
                throw ShipErrors.Of(refused, _statics);
            case ShipChanged { Stacks: { } stacks }:
                if (theft is not null && SyncCrimewatchAsync is { } sync)
                    await sync(characterId, CancellationToken.None);
                var containerGroup = _statics.Type(container.TypeId)?.GroupId;
                if (customs || containerGroup is MobileDepotGroup or TractorGroup)
                    SendContainerItemChanges(session, stacks, containerGroup is MobileDepotGroup or TractorGroup ? container.Id : null);
                else
                {
                    await TellMoveAllAsync(session, shipId, container, site, stacks, flag, cancellationToken);
                    await TellFleetLootAsync(session, characterId, shipId, container, stacks);
                }
                return true;
            default:
                return false;
        }
    }

    private async Task<bool?> DepositIntoCargoContainerAsync(ClientSession session, Item container, long characterId, long shipId,
        IReadOnlyList<long> ids, long? quantity, CancellationToken token)
    {
        var wasEmpty = (await _items.InContainerAsync(container.Id, token)).Count == 0;
        switch (await _ships.MoveAllInSpaceAsync(characterId, ids, container.Id, cancellationToken: token,
            quantity: quantity, beforeCommit: ExtendAnchoredContainerLife(container, null), cargoContainerDeposit: container))
        {
            case ShipRefused refused:
                throw ShipErrors.Of(refused, _statics);
            case ShipChanged { Stacks: { } stacks }:
                await TellMoveAsync(session, shipId, container, toShip: false, site: false, wasEmpty, stacks, ContainerFlag, token);
                return true;
            default:
                return null;
        }
    }

    private async Task TellFleetLootAsync(ClientSession session, long characterId, long shipId, Item container, IReadOnlyList<ItemChanged> stacks)
    {
        if (FleetMembersOfAsync is not { } membersOf || (!IsCan(container) && _statics.Type(container.TypeId)?.GroupId != WreckGroup))
            return;

        try
        {
            var members = await membersOf(characterId, CancellationToken.None);
            if (members.Count == 0)
                return;

            var entries = stacks.Where(stack => stack.After.LocationId == shipId && stack.After.OwnerId == characterId)
                .GroupBy(stack => stack.After.TypeId)
                .Select(items => new KeyValuePair<PyValue, PyValue>(Py.Tuple(InventoryWire.Id(characterId), new PyInt(items.Key)),
                    InventoryWire.Id(items.Sum(stack => stack.After.Quantity))))
                .ToArray();
            if (entries.Length == 0)
                return;

            var payload = new PyDict(entries);
            foreach (var member in members)
            {
                var recipient = member == characterId ? session : FleetSessionOf?.Invoke(member);
                if (recipient?.CharacterId == member)
                    recipient.SendNotification("OnFleetLootEvent", "fleetid", payload);
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"loot from {container.Id} was moved but its fleet notification failed: {error.Message}");
        }
    }

    private void SendContainerItemChanges(ClientSession session, IReadOnlyList<ItemChanged> stacks, long? mobileStorageId = null)
    {
        foreach (var stack in stacks)
        {
            var change = stack;
            if (stack.PreviousLocationId == mobileStorageId && stack.PreviousFlag == ContainerFlag)
                change = change with { PreviousFlag = CargoFlag };
            if (stack.After.LocationId == mobileStorageId && stack.After.Flag == ContainerFlag)
                change = change with { After = stack.After with { Flag = CargoFlag } };
            ShipNotifications.SendItemChange(session, change, RowOf);
        }
    }

    public Task RefreshShipNameAsync(ClientSession session, long itemId, CancellationToken cancellationToken) =>
        session.GetInt("shipid") == itemId && _space.IsInSpace(session)
            ? _space.RefreshShipAsync(session, cancellationToken)
            : Task.CompletedTask;

    public async Task<Item?> RenameStarbaseAsync(ClientSession session, Item expected, string name, CancellationToken cancellationToken)
    {
        var character = session.CharacterId;
        long? CorporationOfPilot() => session.GetInt("corporationID") is { } id && id != 0 ? id : session.GetInt("corpid");
        var corporation = CorporationOfPilot();
        var roles = session.GetInt("corprole");
        if (_source is null || _deployed is null || character is null ||
            _space.SolarSystemOf(session) is not { } system || expected.LocationId != system ||
            !_space.IsInPublicSystem(session, system) ||
            await _space.PositionOfAsync(session, expected.Id, cancellationToken) is not { } visible ||
            visible.SolarSystemId != system)
            return null;

        var gate = _launchItemGates[(int)((ulong)expected.Id % (uint)_launchItemGates.Length)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            Item? renamed;
            await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
            {
                if (await _deployed.LockAndGetAsync(connection, transaction, expected.Id, cancellationToken) is not
                        { Kind: ControlTowerKind or StarbaseModuleKind } deployed ||
                    deployed.SolarSystemId != system || deployed.TypeId != expected.TypeId || deployed.OwnerId != expected.OwnerId ||
                    expected.OwnerId != character && expected.OwnerId != corporation ||
                    session.CharacterId != character || CorporationOfPilot() != corporation ||
                    session.GetInt("corprole") != roles || !_space.IsInPublicSystem(session, system) ||
                    await _items.LockAndGetAsync(connection, transaction, expected.Id, cancellationToken) is not { } current ||
                    current.OwnerId != expected.OwnerId || current.LocationId != system || current.TypeId != expected.TypeId ||
                    current.Flag != ItemFlags.InSpace)
                    return null;

                renamed = await _items.SetLockedCustomNameAsync(connection, transaction, current, name, cancellationToken);
                if (renamed is null)
                    return null;
                await _deployed.SaveAsync(connection, transaction, deployed with { Name = name }, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            await RefreshContainerNameAsync(expected.Id, name);
            return renamed;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RefreshContainerNameAsync(long itemId, string name)
    {
        if (!await _sim.QueueOneWayAsync(new SimSetSlimField(itemId, "name", new SimSlimText(name))))
            _log?.Invoke($"the scene was not told the new name of cargo container {itemId}");
    }

    /// <summary>
    /// What the client is told of a batch that was taken from a can or a wreck (recorded: <c>loot.json</c>): each stack that moved (<c>OnItemsChanged</c>, to the character, with no place for the
    /// loot window), the scene's word for each of them of what is in the container now, the single <c>OnClientEvent_MoveFromCargoToHangar</c>, and when nothing is left the single
    /// <c>OnWreckLootAll</c> with every item that was taken; last a can that is empty goes.
    /// </summary>
    private async Task TellMoveAllAsync(ClientSession session, long shipId, Item container, bool site, IReadOnlyList<ItemChanged> stacks,
        int destinationFlag, CancellationToken cancellationToken)
    {
        var ulongSession = (ulong)session.SessionId;
        foreach (var stack in stacks)
            Eve.Services.Ships.ShipNotifications.SendItemsChanged(session, stack, RowOf, idType: "charid");
        var empty = (await _items.InContainerAsync(container.Id, cancellationToken)).Count == 0;
        if (!site)
        {
            foreach (var _ in stacks)
                await TellChangeAsync(ulongSession, container.Id, empty);
        }
        session.SendNotification("OnClientEvent_MoveFromCargoToHangar", "clientID", InventoryWire.Id(container.Id), InventoryWire.Id(shipId), new PyInt(destinationFlag));
        if (empty)
            TellLootWindowEmpty(session, container, stacks);
        if (empty && IsCan(container))
            await RemoveEmptyCanAsync(session, container, cancellationToken);
    }

    private void TellLootWindowEmpty(ClientSession session, Item container, IReadOnlyList<ItemChanged> stacks) =>
        session.SendNotification(
            "OnWreckLootAll", "clientID", Py.Tuple(new PyStr(_statics.Type(container.TypeId)?.GroupId == WreckGroup ? "ItemWreck" : "ItemFloatingCargo"), InventoryWire.Id(container.Id)),
            Py.Tuple([.. stacks.Select(stack => InventoryWire.Tuple(RowOf(stack.After with
            {
                OwnerId = stack.PreviousOwnerId ?? stack.After.OwnerId,
                LocationId = stack.PreviousLocationId,
                Flag = stack.PreviousFlag,
                Quantity = stack.PreviousQuantity,
            })))]));

    /// <summary>The scene is told what is in the wreck now; a scene that is not reached is no reason to fail what was moved.</summary>
    private async Task TellChangeAsync(ulong session, long wreckId, bool isEmpty)
    {
        try
        {
            await _sim.ChangeWreckAsync(session, wreckId, isEmpty);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"the scene was not told that {wreckId} is {(isEmpty ? "empty" : "not empty")}: {error.Message}");
        }
    }

    /// <summary>A can with nothing in it goes at once (what the reference does for a jettisoned can: a wreck stays until its time is up): the item, the ball, and the client is told the item is gone.</summary>
    private async Task RemoveEmptyCanAsync(ClientSession session, Item can, CancellationToken cancellationToken)
    {
        if (await _ships.RemoveContainerAsync(can.Id, withContents: false, cancellationToken) is not { } removed)
        {
            return;
        }
        await ForgetAsync(can.Id);
        session.SendNotification(
            "OnItemsChanged", "charid",
            // the row of what has gone has no custom info (recorded: `loot.json`)
            new PyList([InventoryWire.PackedRow(RowOf(removed with { LocationId = RemovedCanLocation, Flag = 0, Quantity = 1 }), PyNone.Instance)]),
            new PyDict([new(new PyInt(3), InventoryWire.Id(can.LocationId))]), PyNone.Instance);
        _sim.RemoveWreck(can.Id, CanDestructionEffect);
    }

    // ── jettison ─────────────────────────────────────────────────────────────

    public async Task<bool> ChangeContainerAsync(ClientSession session, StaffContainerAction action, long itemId,
        long? ownerId, CancellationToken token)
    {
        var roles = action switch
        {
            StaffContainerAction.Fetch => GameMasterRoles.WorldMod | GameMasterRoles.Gml,
            StaffContainerAction.ChangeOwner => GameMasterRoles.WorldMod,
            StaffContainerAction.Destroy => GameMasterRoles.HealOthers | GameMasterRoles.WorldMod,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        GameMasterRoles.Require(session, roles | GameMasterRoles.Admin);
        if (_source is null || _space.SolarSystemOf(session) is not { } system ||
            !_space.IsInPublicSystem(session, system) || _space.ShipIdOf(session) is not { } ship ||
            await _space.PositionOfAsync(session, ship, token) is not { } at || at.SolarSystemId != system ||
            await _spaceItems.GetAsync(itemId, token) is not { Kind: SpaceItemKind.ContainerOrWreck } candidate ||
            candidate.SolarSystemId != system || candidate.GroupId is not (CanGroup or WreckGroup))
            return false;
        await MeasureContainerAsync(session, [itemId], token);

        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await _items.LockAndGetAsync(connection, transaction, itemId, token) is not { } item ||
            item.LocationId != system || item.RunSpaceProvenance is not null ||
            await _spaceItems.GetAsync(connection, transaction, itemId, token) is not
                { Kind: SpaceItemKind.ContainerOrWreck, MoonExtractionId: 0 } row ||
            row.SolarSystemId != system || (!IsCan(item) && row.GroupId != WreckGroup) ||
            !_space.IsInPublicSystem(session, system))
            return false;

        SimMessage message;
        if (action == StaffContainerAction.Destroy)
        {
            if (await _ships.RemoveContainerAsync(connection, transaction, itemId, true, token) is null)
                return false;
            await _spaceItems.RemoveAsync(connection, transaction, itemId, token);
            message = new SimRemoveWreck(itemId, CanDestructionEffect);
        }
        else
        {
            var empty = (await _items.LockContainerAsync(connection, transaction, itemId, token)).Count == 0;
            if (action == StaffContainerAction.Fetch)
            {
                row = row with { Position = new[] { at.X + JettisonDistance, at.Y, at.Z } };
                message = new SimTractorWreck(system, itemId, row.Position, empty);
            }
            else
            {
                if (ownerId is not > 0 || await _ships.CharacterAsync(ownerId.Value, token) is not { } owner)
                    return false;
                await _statics.EnsureTypesAsync([item.TypeId], token);
                if (_statics.Type(item.TypeId) is not { } type) return false;
                await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
                await _ships.TransferContainerContentsAsync(connection, transaction, itemId, owner.Id, token);
                await _items.MoveToOwnerAsync(connection, transaction, itemId, owner.Id, system, item.Flag, token);
                row = row with { CharacterId = owner.Id, CorporationId = owner.CorporationId,
                    AllianceId = owner.AllianceId ?? 0, WarFactionId = 0, LootFleetId = 0 };
                message = new SimPlaceWreck(SimSceneKey.SolarSystem(system), itemId, row.GroupId,
                    new SimWreckKind(item.TypeId, item.CustomName ?? type.Name, type.GraphicId),
                    row.Position, row.Direction, row.Radius, row.LauncherId,
                    new SimCredit(owner.Id, row.CorporationId, row.AllianceId, 0), empty);
            }
            await _spaceItems.SaveAsync(connection, transaction, row, token);
        }
        await transaction.CommitAsync(token);
        if (action == StaffContainerAction.Destroy) _placed.TryRemove(itemId, out _);
        if (action != StaffContainerAction.Fetch) _abandonedLoot.TryRemove(itemId, out _);
        if (!await _sim.QueueOneWayAsync(message, CancellationToken.None))
            throw Unavailable();
        return true;
    }

    public Task<IReadOnlyList<long>> JettisonAsync(ClientSession session, IReadOnlyList<long> itemIds, CancellationToken cancellationToken) =>
        JettisonAsync(session, itemIds, false, cancellationToken);

    public async Task<(IReadOnlyList<long> ToCan, IReadOnlyList<long> Launched)> JettisonItemsAsync(
        ClientSession session, IReadOnlyList<long> itemIds, CancellationToken cancellationToken)
    {
        if (itemIds.Count == 0 || session.CharacterId is not { } character || session.GetInt("shipid") is not { } ship ||
            !_space.IsInSpace(session))
            return ([], []);

        var held = (await _items.GetManyAsync(itemIds, cancellationToken))
            .Where(item => item.OwnerId == character && item.LocationId == ship).ToDictionary(item => item.Id);
        await _statics.EnsureTypesAsync(held.Values.Select(item => item.TypeId).Distinct().ToArray(), cancellationToken);
        var loose = new List<long>();
        var launched = new List<long>();
        foreach (var id in itemIds.Distinct())
        {
            if (!held.TryGetValue(id, out var item) ||
                _statics.Type(item.TypeId) is not { GroupId: 12 or 340 or 448 or 649 } containerType)
            {
                loose.Add(id);
                continue;
            }

            try
            {
                await LaunchCargoContainerAsync(session, item, containerType, cancellationToken);
                // invItemFunctions compares the response to the requested IDs, including a source stack that was split.
                launched.Add(id);
            }
            catch (MachoWrappedException error) when (error.Error.IsUserError)
            {
                // The client reports IDs absent from both result lists using NotAllItemsWereJettisoned.
            }
        }

        if (loose.Count == 0)
            return ([], launched);
        try
        {
            return (await JettisonAsync(session, loose, cancellationToken), launched);
        }
        catch (MachoWrappedException error) when (launched.Count > 0 && error.Error.UserErrorMessage == "ShpJettisonPending")
        {
            return ([], launched);
        }
    }

    public async Task<long> SpawnCargoContainerAsync(ClientSession session, CancellationToken token)
    {
        GameMasterRoles.Require(session, GameMasterRoles.WorldMod | GameMasterRoles.Admin | GameMasterRoles.Spawn | GameMasterRoles.Gmh);
        if (_space.SolarSystemOf(session) is not { } system || !_space.IsInPublicSystem(session, system) ||
            await JettisonAsync(session, [], true, token) is not [var id])
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Could not place a cargo container.")));
        return id;
    }

    private async Task<IReadOnlyList<long>> JettisonAsync(ClientSession session, IReadOnlyList<long> itemIds,
        bool emptyCan, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId || session.GetInt("shipid") is not { } shipId || _space.SolarSystemOf(session) is not { } system || (!emptyCan && itemIds.Count == 0))
        {
            return [];
        }
        var runSpaceScope = _space.RunSpaceScopeOf(session);
        var expectedScene = runSpaceScope is { } scope
            ? new SimSceneKey(scope.SpaceLocationId, scope.InstanceId, scope.RoomOrdinal)
            : SimSceneKey.SolarSystem(system);
        var now = _nowUnixMs();
        var id = (ulong)session.SessionId;
        if (!emptyCan && _cooldownUntil.TryGetValue(id, out var until) && until > now)
        {
            throw MachoErrors.ThrowUserError("ShpJettisonPending", ("eta", new PyStr(Eta(until - now))));
        }
        if (await _ships.CharacterAsync(characterId, cancellationToken) is not { } pilot)
        {
            return [];
        }
        await _statics.EnsureTypesAsync([CharacterShips.CargoContainerTypeId], cancellationToken);
        var canType = _statics.Type(CharacterShips.CargoContainerTypeId);
        var can = await _ships.CreateCanAsync(characterId, system, cancellationToken, runSpaceScope: runSpaceScope);

        // the can comes into space first (the client is told the ball and the effect), then the stacks go into it
        CommandReply placed;
        try
        {
            placed = await _sim.PlaceContainerAsync(new SimPlaceContainer(
                id, can.Id, new SimWreckKind(CharacterShips.CargoContainerTypeId, canType?.Name ?? "Cargo Container", canType?.GraphicId ?? 0),
                canType?.Attributes.GetValueOrDefault(162, CanRadiusFallback) ?? CanRadiusFallback, shipId,
                new SimCredit(pilot.Id, pilot.CorporationId, pilot.AllianceId ?? 0, 0), JettisonDistance)
                { ExpectedScene = expectedScene }, cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"the can of session {session.SessionId} was not put in space: {error.Message}");
            placed = new CommandReply(false, 0, "SIM_UNAVAILABLE");
        }
        if (!placed.Accepted)
        {
            await _ships.RemoveContainerAsync(can.Id, withContents: false, CancellationToken.None);
            return [];
        }
        var radius = canType?.Attributes.GetValueOrDefault(162, CanRadiusFallback) ?? CanRadiusFallback;
        await _spaceItems.SaveAsync(new SpaceItem(
            can.Id, system, placed.Position, placed.Direction, radius, CanGroup, shipId, pilot.Id, pilot.CorporationId, pilot.AllianceId ?? 0, 0, now + (long)CanLifetime.TotalMilliseconds), cancellationToken);
        _placed[can.Id] = 0;

        if (emptyCan)
        {
            await TellChangeAsync(id, can.Id, isEmpty: true);
            return [can.Id];
        }
        var moved = await _ships.JettisonIntoAsync(characterId, shipId, can.Id, itemIds, cancellationToken);
        foreach (var stack in moved)
        {
            Eve.Services.Ships.ShipNotifications.SendItemsChanged(session, stack, RowOf);
        }
        if (moved.Count == 0)
        {
            // nothing could be jettisoned: the can goes as it came
            await _ships.RemoveContainerAsync(can.Id, withContents: false, CancellationToken.None);
            await ForgetAsync(can.Id);
            _sim.RemoveWreck(can.Id, 0);
            return [];
        }
        await TellChangeAsync(id, can.Id, isEmpty: false);
        var next = now + (long)JettisonCooldown.TotalMilliseconds;
        if (_cooldownUntil.TryAdd(id, next))
        {
            session.Closed += () => _cooldownUntil.TryRemove(id, out _);
        }
        else
        {
            _cooldownUntil[id] = next;
        }
        return [.. moved.Select(m => m.After.Id)];
    }

    /// <summary>How long the pilot waits, as the client's message says it: "2 minutes and 5 seconds".</summary>
    internal static string Eta(long remainingMs)
    {
        var total = Math.Max(1, (long)Math.Ceiling(remainingMs / 1000d));
        var (minutes, seconds) = (total / 60, total % 60);
        var parts = new List<string>();
        if (minutes > 0)
        {
            parts.Add($"{minutes} minute{(minutes == 1 ? "" : "s")}");
        }
        if (seconds > 0 || minutes == 0)
        {
            parts.Add($"{seconds} second{(seconds == 1 ? "" : "s")}");
        }
        return string.Join(" and ", parts);
    }

    // ── time running out ─────────────────────────────────────────────────────

    /// <summary>Takes out of space what has run out of time (a periodic job: the host schedules it on the shared scheduler). A failure is logged, not thrown: the next run tries again.</summary>
    public async Task SweepAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await RetryCleanupRuntimeAsync(cancellationToken);
            await ExpireDueAsync(_nowUnixMs(), cancellationToken);
            await ExpireBuffsAsync(_nowUnixMs());
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the cans whose time ran out were not removed: {error.Message}");
        }
    }

    /// <summary>What is due to go by <paramref name="nowUnixMs"/> (the cans whose two hours are up, the wrecks) is taken out of the world with what is in it and out of space.</summary>
    internal async Task ExpireDueAsync(long nowUnixMs, CancellationToken cancellationToken = default)
    {
        foreach (var due in await _spaceItems.DueAsync(nowUnixMs, cancellationToken))
            await ExpireSpaceItemAsync(due, nowUnixMs, cancellationToken);
        await ExpireDeployedAsync(nowUnixMs);
    }

    private async Task ExpireSpaceItemAsync(SpaceItem due, long now, CancellationToken cancellationToken)
    {
        // The extraction's durable job removes the complete moon field and publishes its asteroid removal wire.
        if (due.MoonExtractionId > 0)
            return;
        if (due.Kind == SpaceItemKind.CombatLogoffShip)
        {
            await _space.ExpireCombatLogoffShipAsync(due);
            return;
        }
        if (await RemoveExpiredContainerAsync(due, now, cancellationToken))
        {
            await _sim.QueueOneWayAsync(new SimRemoveWreck(due.ItemId, 0), cancellationToken);
        }
    }

    private async Task<bool> RemoveExpiredContainerAsync(SpaceItem due, long now, CancellationToken cancellationToken)
    {
        if (!await _ships.RemoveExpiredSpaceContainerAsync(_spaceItems, due, now,
            (current, item) => IsSecureContainerGroup(current.GroupId) && ContainerRemainsInSpace(current, ContainerState(current, item), now),
            cancellationToken))
            return false;

        _placed.TryRemove(due.ItemId, out _);
        _abandonedLoot.TryRemove(due.ItemId, out _);
        return true;
    }

    /// <summary>An item that is not in space any more is forgotten: its place is not kept and the simulation will not be given it again.</summary>
    private async Task ForgetAsync(long itemId)
    {
        _placed.TryRemove(itemId, out _);
        _abandonedLoot.TryRemove(itemId, out _);
        await _spaceItems.RemoveAsync(itemId);
    }

    // ── keeping what lies in space ───────────────────────────────────────────

    /// <summary>The host put the wreck of a destroyed ship (or a corpse) in space: where it lies is kept, for two hours.</summary>
private void OnReceived(SimMessage message)
    {
        if (message is SimDroneWorkCycle cycle)
        {
            _ = HandleWorkCycleAsync(WorkCycle.OfDrone(cycle));
        }
        else if (message is SimModuleWorkCycle moduleCycle)
        {
            _ = HandleWorkCycleAsync(WorkCycle.OfModule(moduleCycle));
        }
        else if (message is SimModuleEnded ended && EntosisCaptures is not null)
        {
            _ = EndEntosisLinkAsync(ended.ModuleId);
        }
        else if (message is SimArrived arrived)
        {
            var pending = SeedAsteroidBeltAsync(arrived);
            _space.Background(() => pending);
        }
        else if (message is SimStructureDamaged { Attack.State: 210 or 212 or 220 or 222 } damage)
        {
            // Queue in simulation order before dispatching the asynchronous database writes.
            var pending = PersistDamageAsync(damage);
            _space.Background(() => pending);
        }
        else if (message is SimSentryShotRequest shot)
        {
            var pending = AuthorizeSentryShotAsync(shot, Volatile.Read(ref _sentryEpoch));
            _space.Background(() => pending);
        }
        else if (message is SimDeployed lit)
        {
            _ = KeepDeployedAsync(lit);
        }
    }

    public Eve.Services.Space.Entosis.EntosisCaptureService? EntosisCaptures { get; set; }

    /// <summary>A module's end report: an entosis link stops counting (its capture is moved to now first). A failure is logged; the capture is then moved at its next event.</summary>
    private async Task EndEntosisLinkAsync(long moduleId)
    {
        try
        {
            await EntosisCaptures!.LinkEndedAsync(moduleId, CancellationToken.None);
        }
        catch (Exception error)
        {
            _log?.Invoke($"entosis link of module {moduleId} was not ended: {error.Message}");
        }
    }

    private void WreckPlaced(SimPlaceWreck wreck, bool persisted)
    {
        _placed[wreck.WreckId] = 0;
        if (!persisted)
            _space.Background(() => KeepAsync(wreck));
    }

    private async Task PlacePersistedWreckAsync(SimPlaceWreck wreck, CancellationToken cancellationToken)
    {
        if (!_placed.TryAdd(wreck.WreckId, 0))
            return;
        var queued = false;
        try
        {
            queued = await _sim.QueueOneWayAsync(wreck, cancellationToken);
            if (queued && wreck.Kind.TypeId == MobileStructureWreckType)
                _placed.TryUpdate(wreck.WreckId, PlacedStarbaseWreck, 0);
        }
        finally
        {
            if (!queued)
                _placed.TryRemove(wreck.WreckId, out _);
        }
    }

    private async Task KeepAsync(SimPlaceWreck wreck)
    {
        try
        {
            if (wreck.Scene.InstanceId > 0)
            {
                // Abyssal loot is owned by the run's persisted entity plan, not the normal solar-system restore table.
                return;
            }
            if (Eve.Structures.StructureUnanchorDrop.IsArtifact((await _items.GetAsync(wreck.WreckId))?.CustomInfo))
            {
                // The transactional handoff wrote an unbounded space row; don't replace it with a jettison lifetime.
                return;
            }
            var item = new SpaceItem(
                wreck.WreckId, wreck.Scene.LocationId, wreck.Position, wreck.Direction, wreck.Radius, wreck.GroupId, wreck.LauncherId, wreck.Credit.CharacterId, wreck.Credit.CorporationId,
                wreck.Credit.AllianceId, wreck.Credit.WarFactionId, _nowUnixMs() + (long)CanLifetime.TotalMilliseconds,
                LootFleetId: wreck.LootFleetId);
            var saved = _abandonedLoot.ContainsKey(wreck.WreckId) ? Abandon(item) : item;
            await _spaceItems.SaveAsync(saved);
            if (_abandonedLoot.ContainsKey(wreck.WreckId) && !IsAbandoned(saved))
            {
                await _spaceItems.SaveAsync(Abandon(saved));
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"where wreck {wreck.WreckId} lies was not kept: {error.Message}");
        }
    }

    private void SystemEntered(int system)
    {
        var pending = Task.WhenAll(RestoreAsync(system), RestoreDeployedAsync(system), ReconcileSystemSentriesAsync(system));
        _space.Background(() => pending);
    }

    /// <summary>
    /// A ship has come into the scene of a solar system: what lies there (the cans and the wrecks that were put in space before the host last started, or before the
    /// simulation was last made) and that the simulation does not have is put in it, as it was and with what is in it told. What has run out of time goes instead.
    /// </summary>
    internal async Task RestoreAsync(int system, IReadOnlyCollection<long>? resourceIds = null)
    {
        using var gate = await _restoreGates.EnterAsync(system, CancellationToken.None);
        const int mutaniteGroup = 4568;
        if (resourceIds is not null && resourceIds.All(_placed.ContainsKey))
            return;
        try
        {
            var now = _nowUnixMs();
            foreach (var item in await _spaceItems.InSystemAsync(system))
            {
                if (resourceIds is not null && !resourceIds.Contains(item.ItemId))
                    continue;
                if (item.GroupId is MobileDepotGroup or TractorGroup)
                    continue; // Restored by the deployed record, never as a wreck.
                if (item.Kind is SpaceItemKind.LaunchedShip or SpaceItemKind.MaintenanceBayLaunchedShip)
                {
                    await RestoreLaunchedShipAsync(item.ItemId, system);
                    continue;
                }
                if (item.Kind == SpaceItemKind.EjectedShip)
                {
                    if (resourceIds is null)
                        await _space.RestoreEjectedHullAsync(item, CancellationToken.None);
                    continue;
                }
                if (resourceIds is null && IsSecureContainerGroup(item.GroupId) && _source is not null)
                {
                    await PublishContainerAnchorAsync(item.ItemId, system, CancellationToken.None);
                    continue;
                }
                // The placement cache survives scene eviction; check live wrecks before replaying them.
                var replay = resourceIds is null && item.GroupId == mutaniteGroup;
                var alreadyPlaced = !_placed.TryAdd(item.ItemId, 0);
                var priorPlacement = _placed.GetValueOrDefault(item.ItemId);
                var checkWreck = alreadyPlaced && resourceIds is null && item.ExpiresAtMs > now
                    && (priorPlacement == PlacedStarbaseWreck || (priorPlacement == 0 && item.GroupId == WreckGroup))
                    && _placed.TryUpdate(item.ItemId, CheckingStarbaseWreck, priorPlacement);
                if (alreadyPlaced && !replay && !checkWreck)
                    continue;
                try
                {
                    if (checkWreck)
                    {
                        // Query by scene and item before replaying so a live wreck keeps its movement and lifetime.
                        var query = await _sim.QueryTournamentWreckAsync(new SimQueryTournamentWreck(
                            SimClient.NextRequestId(), SimSceneKey.SolarSystem(system), item.ItemId));
                        if (query.Error is not null)
                        {
                            _log?.Invoke($"wreck {item.ItemId} could not be checked: {query.Error}");
                            continue;
                        }
                        if (query.Present)
                            continue;
                    }
                    if (item.ExpiresAtMs <= now)
                    {
                        await ExpireSpaceItemAsync(item, now, CancellationToken.None);
                        _placed.TryRemove(item.ItemId, out _);
                        continue;
                    }
                    var stored = await _items.GetAsync(item.ItemId);
                    if (stored is null)
                    {
                        if (item.MoonExtractionId == 0)
                            await ForgetAsync(item.ItemId);
                        continue;
                    }
                    // Private-run items are restored/settled by their exact durable run scope, never as public solar-system balls.
                    if (stored.RunSpaceProvenance is not null) continue;
                    if (item.Kind == SpaceItemKind.CombatLogoffShip)
                    {
                        if (!await _space.RestoreCombatLogoffShipAsync(item, CancellationToken.None))
                            _placed.TryRemove(item.ItemId, out _);
                        continue;
                    }
                    await _statics.EnsureTypesAsync([stored.TypeId]);
                    var type = _statics.Type(stored.TypeId);
                    if (type?.GroupId == MissionContainerGroup)
                    {
                        if (!await _sim.QueueOneWayAsync(MissionContainerBody(item, type)))
                        {
                            _placed.TryRemove(item.ItemId, out _);
                            return;
                        }
                        continue;
                    }
                    if (type is not null && MiningTargets.IsMineable(_statics, type))
                    {
                        // Natural belt ores are restored before SetState. Gas belongs to resource sites.
                        if (stored.Quantity <= 0 || _space.BeltsOfSystem(system).Any(belt => belt.Id == item.LauncherId))
                        {
                            continue;
                        }
                        if (!await _sim.QueueOneWayAsync(new SimPlaceAsteroid(
                            system, item.ItemId, stored.TypeId, type.GroupId, type.CategoryId, stored.CustomName ?? type.Name ?? "",
                            item.MoonGraphicId > 0 ? item.MoonGraphicId : type.GraphicId,
                            item.Position, item.Direction, item.Radius, stored.Quantity)))
                        {
                            _placed.TryRemove(item.ItemId, out _);
                            return;
                        }
                        continue;
                    }
                    if (type is not null && _statics.CategoryName(type.CategoryId) == "Ship")
                    {
                        // An active ship is restored by its character session, and a ship wreck remains a wreck.
                        if (item.GroupId != WreckGroup)
                        {
                            _placed.TryRemove(item.ItemId, out _);
                            continue;
                        }
                    }
                    var empty = (await _items.InContainerAsync(item.ItemId)).Count == 0;
                    if (!await _sim.QueueOneWayAsync(new SimPlaceWreck(
                        SimSceneKey.SolarSystem(system), item.ItemId, item.GroupId,
                        new SimWreckKind(stored.TypeId, stored.CustomName ?? type?.Name ?? "", type?.GraphicId ?? 0),
                        item.Position, item.Direction, item.Radius, item.LauncherId,
                        new SimCredit(item.CharacterId, item.CorporationId, item.AllianceId, item.WarFactionId), empty, item.LootFleetId,
                        Persistent: item.ExpiresAtMs == long.MaxValue && (StructureUnanchorDrop.IsArtifact(stored.CustomInfo) ||
                            StructureDestructionLoot.IsContainer(stored.TypeId, stored.CustomInfo)))))
                    {
                        _placed.TryRemove(item.ItemId, out _);
                        return;
                    }
                    if (stored.TypeId == MobileStructureWreckType || StructureUnanchorDrop.IsArtifact(stored.CustomInfo) ||
                        StructureDestructionLoot.IsContainer(stored.TypeId, stored.CustomInfo))
                        _placed.TryUpdate(item.ItemId, PlacedStarbaseWreck, 0);
                }
                catch
                {
                    if (!checkWreck)
                        _placed.TryRemove(item.ItemId, out _);
                    throw;
                }
                finally
                {
                    if (checkWreck)
                        _placed.TryUpdate(item.ItemId, priorPlacement, CheckingStarbaseWreck);
                }
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"what lies in space in system {system} was not put back: {error.Message}");
        }
    }

    internal void RemoveMoonFieldRocks(IEnumerable<long> asteroidIds)
    {
        foreach (var asteroidId in asteroidIds)
        {
            if (asteroidId <= 0) continue;
            _placed.TryRemove(asteroidId, out _);
            _sim.RemoveWreck(asteroidId, 2);
        }
    }
}
