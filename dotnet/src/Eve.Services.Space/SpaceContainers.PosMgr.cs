using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Dogma;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space;

/// <summary>The legacy POS management calls whose durable state belongs to the control tower deployment.</summary>
public sealed partial class SpaceContainers
{
    /// <summary>The connected clients that may have the control tower management window open.</summary>
    public CharacterSessions? CharacterSessions { get; set; }

    private const int SiloGroupId = 404;
    private const int ReactorGroupId = 438;
    private const int MoonHarvesterGroupId = 416;
    private const int StarbaseCategoryId = 23;
    /// <summary>The dogma attribute a POS battery carries when a pilot may take its control (V24.01 dogma/const.py attributePosPlayerControlStructure).</summary>
    private const int PlayerControlStructureAttributeId = 1167;
    /// <summary>The durable one-shot runner for configured POS production graphs.</summary>
    public const string ControlTowerProductionCycleJob = "space.control_tower.production_cycle";
    private static readonly string[] DeployFlagNames = ["anchor", "unanchor", "online", "offline"];
    private static readonly string[] UsageFlagNames = ["viewput", "viewputtake", "use"];
    private static readonly JsonSerializerOptions PosMgrJson = new(JsonSerializerDefaults.Web);

    private sealed record SentrySettings(double? Standing = null, double? SecurityStatus = null, bool StatusDrop = false,
        bool War = false, bool UseAllianceStandings = false);
    private sealed record TowerNotifications(bool ShowInCalendar = false, bool SendFuelNotifications = false);
    private sealed record ProductionCycleState(long? LastCycleAtMs = null, long? NextCycleAtMs = null, long CyclesCompleted = 0,
        string Status = "unconfigured", string? LastError = null, ProductionTransfer[]? LastTransfers = null);
    private sealed record ProductionTransfer(long FromItemId, long ToItemId, int TypeId, long Quantity,
        long SourceRemaining, long DestinationQuantity);
    private sealed record TowerUsage(long StructureId, int ViewPut = 3, int ViewPutTake = 0, int Use = 0);
    private sealed record TowerLink(long FromItemId, long ToItemId, int TypeId);
    /// <summary>The tower whose next persisted POS production interval is due.</summary>
    public sealed record ControlTowerProductionCycleDue(long TowerId);
    private sealed class ProductionCycleNode(DeployedRecord record, bool online, double capacity,
        IReadOnlyList<Item> contents, double foreignVolume)
    {
        public DeployedRecord Record { get; } = record;
        public bool Online { get; } = online;
        public double Capacity { get; } = capacity;
        public IReadOnlyList<Item> Contents { get; } = contents;
        public double ForeignVolume { get; } = foreignVolume;
        public Dictionary<int, long> Initial { get; } = [];
        public Dictionary<int, long> Pool { get; } = [];
    }
    private sealed record PosMgrTowerConfiguration
    {
        public int Version { get; init; } = 1;
        public bool AllowCorp { get; init; } = true;
        public bool AllowAlliance { get; init; } = true;
        public string? PasswordSalt { get; init; }
        public string? PasswordHash { get; init; }
        public SentrySettings Sentry { get; init; } = new();
        public Dictionary<long, long> RetaliateUntilMs { get; init; } = [];
        public TowerNotifications Notifications { get; init; } = new();
        public ProductionCycleState Production { get; init; } = new();
        public Dictionary<string, int> DeployFlags { get; init; } = new(StringComparer.Ordinal)
        {
            ["anchor"] = 0, ["unanchor"] = 0, ["online"] = 0, ["offline"] = 0,
        };
        public List<TowerUsage> UsageFlags { get; init; } = [];
        public Dictionary<long, int?> ProvisionTypes { get; init; } = [];
        public List<TowerLink> Links { get; init; } = [];
    }

    /// <summary>Routes the POS-facing methods registered by posMgr to this module's durable owner.</summary>
    public async ValueTask<PyValue> PosMgrControlTowerOperationAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        return call.Method switch
        {
            "GetConsumptionFactor" => new PyReal(1.0),
            "GetTowerSentrySettings" => await GetSentrySettingsAsync(call).ConfigureAwait(false),
            "SetTowerSentrySettings" => await SetSentrySettingsAsync(call).ConfigureAwait(false),
            "GetTowerNotificationSettings" => await GetNotificationSettingsAsync(call).ConfigureAwait(false),
            "SetTowerNotifications" => await SetNotificationSettingsAsync(call).ConfigureAwait(false),
            "SetTowerPassword" => await SetTowerPasswordAsync(call).ConfigureAwait(false),
            "GetStarbasePermissions" => await GetStarbasePermissionsAsync(call).ConfigureAwait(false),
            "SetStarbasePermissions" => await SetStarbasePermissionsAsync(call).ConfigureAwait(false),
            "GetMoonForTower" => await GetMoonForTowerAsync(call).ConfigureAwait(false),
            "GetSiloCapacityByItemID" => await GetSiloCapacityAsync(call).ConfigureAwait(false),
            "ChangeStructureProvisionType" => await ChangeProvisionTypeAsync(call).ConfigureAwait(false),
            "LinkResourceForTower" => await LinkResourcesAsync(call).ConfigureAwait(false),
            "RunMoonProcessCycleforTower" => await RunMoonCycleAsync(call).ConfigureAwait(false),
            "GetMoonProcessInfoForTower" => await ProcessInfoAsync(call).ConfigureAwait(false),
            "AssumeStructureControl" => await AssumeStructureControlAsync(call).ConfigureAwait(false),
            "RelinquishStructureControl" => await RelinquishStructureControlAsync(call).ConfigureAwait(false),
            _ => throw new NotSupportedException("The POS operation is unsupported."),
        };
    }

    private async Task<PyValue> GetSentrySettingsAsync(ServiceCall call)
    {
        var (tower, configuration) = await ReadTowerConfigurationAsync(call, ReadPositiveId(call.Arg(0)), false).ConfigureAwait(false);
        var sentry = configuration.Sentry;
        var allianceId = sentry.UseAllianceStandings ? await LiveAllianceAsync(tower, call.Cancellation).ConfigureAwait(false) : 0;
        var standingOwner = allianceId > 0 ? allianceId : tower.OwnerId;
        return Py.Row(["standing", "status", "statusDrop", "war", "standingOwnerID"],
            [NumberOrNone(sentry.Standing), NumberOrNone(sentry.SecurityStatus), PyValue.Of(sentry.StatusDrop),
             PyValue.Of(sentry.War), InventoryWire.Id(standingOwner)]);
    }

    private async Task<PyValue> SetSentrySettingsAsync(ServiceCall call)
    {
        var id = ReadPositiveId(call.Arg(0));
        var standing = OptionalFiniteNumber(call.Arg(1));
        var security = OptionalFiniteNumber(call.Arg(2));
        if (standing is < -10 or > 10 || security is < -10 or > 10 ||
            !WireRead.TryBoolean(call.Arg(3), out var statusDrop) || !WireRead.TryBoolean(call.Arg(4), out var war) ||
            !WireRead.TryBoolean(call.Arg(5), out var useAlliance))
            throw SettingsInvalid();
        await UpdateTowerConfigurationAsync(call, id, async (record, config, _, _, token) =>
        {
            if (useAlliance && await LiveAllianceAsync(record, token).ConfigureAwait(false) <= 0)
                throw MachoErrors.Notice("Your corporation must belong to an alliance to use alliance access or standings.");
            return config with { Sentry = new SentrySettings(standing, security, statusDrop, war, useAlliance) };
        }).ConfigureAwait(false);
        // the sentry is published after the commit, so a refused change is never sent
        await ReconcileSentryAsync(id, call.Cancellation).ConfigureAwait(false);
        return PyNone.Instance;
    }

    private async Task<PyValue> GetNotificationSettingsAsync(ServiceCall call)
    {
        var (_, configuration) = await ReadTowerConfigurationAsync(call, ReadPositiveId(call.Arg(0)), false).ConfigureAwait(false);
        return Py.KeyVal(("showInCalendar", PyValue.Of(configuration.Notifications.ShowInCalendar)),
            ("sendFuelNotifications", PyValue.Of(configuration.Notifications.SendFuelNotifications)));
    }

    private async Task<PyValue> SetNotificationSettingsAsync(ServiceCall call)
    {
        if (!WireRead.TryBoolean(call.Arg(1), out var showCalendar) || !WireRead.TryBoolean(call.Arg(2), out var sendFuel))
            throw SettingsInvalid();
        await UpdateTowerConfigurationAsync(call, ReadPositiveId(call.Arg(0)), async (tower, configuration, connection, transaction, ct) =>
        {
            await _events.PublishInTransactionAsync(connection, transaction, ControlTowerEligibilityChangedTopic,
                new ControlTowerEligibilityChanged(tower.CorporationId), $"tower:{tower.DeployableId}", ct).ConfigureAwait(false);
            return configuration with { Notifications = new TowerNotifications(showCalendar, sendFuel) };
        }).ConfigureAwait(false);
        _events.Wake();
        return PyNone.Instance;
    }

    private async Task<PyValue> SetTowerPasswordAsync(ServiceCall call)
    {
        // the pilot is authorized before the password is checked or hashed, so a refused pilot costs no derivation; the saving transaction authorizes again
        var towerId = ReadPositiveId(call.Arg(0));
        if (_deployed is null || towerId <= 0 || await _deployed.GetAsync(towerId, call.Cancellation).ConfigureAwait(false) is not { Kind: ControlTowerKind } authorized)
            throw TowerNotFound();
        await RequireControlTowerAccessAsync(call.Session, authorized, false, call.Cancellation).ConfigureAwait(false);
        var password = call.Arg(1);
        string? passwordSalt = null;
        string? passwordHash = null;
        if (password is not PyBool { Value: false })
        {
            var plain = JsSemantics.StringValue(password);
            if (plain is null || plain.Length is < 1 or > 50) throw SettingsInvalid();
            var saltBytes = RandomNumberGenerator.GetBytes(16);
            passwordSalt = Convert.ToHexString(saltBytes).ToLowerInvariant();
            var hash = await StarbasePasswordHash.DeriveAsync(plain, passwordSalt, call.Cancellation).ConfigureAwait(false);
            passwordHash = Convert.ToHexString(hash).ToLowerInvariant();
        }

        var allowCorp = OptionalBoolean(call.Arg(2));
        var allowAlliance = OptionalBoolean(call.Arg(3));
        if (call.Arg(2) is not PyNone && allowCorp is null ||
            call.Arg(3) is not PyNone && allowAlliance is null)
            throw SettingsInvalid();

        var access = (Corporation: false, Alliance: false);
        // the save, the rematch and the access send run under the system's gate, so two saves reach the simulation in their commit order
        await _space.RunInSystemPasswordGateAsync((int)authorized.SolarSystemId, async () =>
        {
            var updated = await UpdateTowerConfigurationAsync(call, towerId, (_, configuration) =>
            {
                var nextAllowCorp = allowCorp ?? configuration.AllowCorp;
                var nextAllowAlliance = allowAlliance ?? configuration.AllowAlliance;
                access = (nextAllowCorp, nextAllowAlliance);
                return configuration with
                {
                    AllowCorp = nextAllowCorp,
                    AllowAlliance = nextAllowAlliance,
                    PasswordSalt = passwordSalt ?? configuration.PasswordSalt,
                    PasswordHash = passwordHash ?? configuration.PasswordHash,
                };
            }).ConfigureAwait(false);
            // a changed password is matched again for the pilots holding a ship password here (after the commit, so a refused change matches nothing)
            if (passwordHash is not null)
                await _space.RematchShipPasswordsAsync(updated.SolarSystemId, call.Cancellation).ConfigureAwait(false);
            // the simulation admits by the access the tower now saves (after the commit, so a refused change is never told)
            var liveAlliance = await LiveAllianceAsync(updated, call.Cancellation).ConfigureAwait(false);
            _forceFieldAccessAlliances[towerId] = liveAlliance;
            _sim.SetForceFieldAccess(new SimSetForceFieldAccess(towerId, updated.SolarSystemId, updated.CorporationId, liveAlliance,
                access.Corporation, access.Alliance));
            return PyNone.Instance;
        }, call.Cancellation).ConfigureAwait(false);
        return PyNone.Instance;
    }

    /// <summary>
    /// Tells the simulation the access a tower saves for its force field: who it admits by corporation and by alliance. A restarted simulation has none of it,
    /// so the restore gives it back with the field, as the password save does.
    /// </summary>
    private async Task SendSavedForceFieldAccessAsync(DeployedRecord tower, CancellationToken cancellationToken)
    {
        if (_deployed is null)
            return;
        // the read and the send run under the system's gate, as a save's do: the access read here is never sent after a newer one
        await _space.RunInSystemPasswordGateAsync((int)tower.SolarSystemId, async () =>
        {
            var raw = await _deployed.TowerConfigurationAsync(tower.DeployableId, cancellationToken).ConfigureAwait(false);
            var configuration = Normalize(raw is null ? new PosMgrTowerConfiguration() :
                JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());
            var alliance = await LiveAllianceAsync(tower, cancellationToken).ConfigureAwait(false);
            _forceFieldAccessAlliances[tower.DeployableId] = alliance;
            _sim.SetForceFieldAccess(new SimSetForceFieldAccess(tower.DeployableId, tower.SolarSystemId, tower.CorporationId, alliance,
                configuration.AllowCorp, configuration.AllowAlliance));
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The alliance a tower's owner corporation admits by now: the live one when the host resolves it (EVE.js <c>getTowerAllianceID</c>), else the one the record saved.</summary>
    private async Task<int> LiveAllianceAsync(DeployedRecord tower, CancellationToken cancellationToken)
    {
        if (AllianceOfCorporationAsync is null)
            return tower.AllianceId;
        return (int)await AllianceOfCorporationAsync(tower.CorporationId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gives the simulation a tower's admission again when its owner corporation's live alliance is not the one it was last given. No message carries a membership change, so the next sync of the tower takes it up.</summary>
    private async Task RefreshForceFieldAccessAsync(long towerId, CancellationToken cancellationToken)
    {
        // a tower whose access the simulation was never given has nothing to correct: its first access is sent when it is saved or restored
        if (!_forceFieldAccessAlliances.TryGetValue(towerId, out var given))
            return;
        if (_deployed is null || await _deployed.GetAsync(towerId, cancellationToken).ConfigureAwait(false) is not { Kind: ControlTowerKind } tower)
            return;
        if (await LiveAllianceAsync(tower, cancellationToken).ConfigureAwait(false) != given)
            await SendSavedForceFieldAccessAsync(tower, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The alliance each tower's force field admission was last given to the simulation, by tower.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> _forceFieldAccessAlliances = new();

    private async Task<PyValue> GetStarbasePermissionsAsync(ServiceCall call)
    {
        var (tower, configuration) = await ReadTowerConfigurationAsync(call, ReadPositiveId(call.Arg(0)), false).ConfigureAwait(false);
        var deployFlags = configuration.DeployFlags;
        var deploy = new PyDict([.. DeployFlagNames.Select(key => new KeyValuePair<PyValue, PyValue>(new PyStr(key),
            new PyInt(deployFlags.GetValueOrDefault(key))))]);
        var savedUsage = configuration.UsageFlags.ToDictionary(row => row.StructureId);
        var structures = new[] { tower.DeployableId }
            .Concat(_deployed is null ? [] : (await _deployed.ByControlTowerAsync(tower.DeployableId, call.Cancellation).ConfigureAwait(false)).Select(module => module.DeployableId));
        var usage = structures.Select(id => savedUsage.GetValueOrDefault(id) ?? new TowerUsage(id)).ToArray();
        var rows = usage.OrderBy(row => row.StructureId).Select(row => (PyValue)Py.List(InventoryWire.Id(row.StructureId),
            new PyInt(row.ViewPut), new PyInt(row.ViewPutTake), new PyInt(row.Use)));
        return Py.Tuple(deploy, Py.Rowset(["structureID", "viewput", "viewputtake", "use"], rows));
    }

    private async Task<PyValue> SetStarbasePermissionsAsync(ServiceCall call)
    {
        if (call.Arg(1) is not PyDict deployInput) throw SettingsInvalid();
        var deploy = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in DeployFlagNames)
        {
            var raw = DictValue(deployInput, key);
            if (!TryInteger(raw, out var value) || !IsValidStarbasePermission(value)) throw SettingsInvalid();
            deploy[key] = (int)value;
        }
        var usageInput = ReadUsageRows(call.Arg(2));
        var towerId = ReadPositiveId(call.Arg(0));
        await UpdateTowerConfigurationAsync(call, towerId, async (record, configuration, connection, transaction, cancellationToken) =>
        {
            var moduleIds = _deployed is null ? new HashSet<long>() :
                (await _deployed.ByControlTowerAsync(connection, transaction, record.DeployableId, cancellationToken).ConfigureAwait(false))
                    .Select(module => module.DeployableId).ToHashSet();
            var seen = new HashSet<long>();
            foreach (var row in usageInput)
            {
                if (row.StructureId != record.DeployableId && !moduleIds.Contains(row.StructureId) ||
                    !seen.Add(row.StructureId))
                    throw SettingsInvalid();
            }
            return configuration with { DeployFlags = deploy,
                UsageFlags = usageInput.Count == 0 ? [new TowerUsage(record.DeployableId)] : usageInput };
        }).ConfigureAwait(false);
        return PyNone.Instance;
    }

    private async Task<PyValue> GetMoonForTowerAsync(ServiceCall call)
    {
        if (_deployed is null || _source is null) throw NotAvailable();
        var id = ReadPositiveId(call.Arg(0));
        await using var connection = await _source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        var record = await _deployed.LockAndGetAsync(connection, transaction, id, call.Cancellation).ConfigureAwait(false);
        if (record is not { Kind: ControlTowerKind }) throw TowerNotFound();
        await RequireControlTowerAccessAsync(call.Session, record, false, call.Cancellation, requireConfigurationRole: false).ConfigureAwait(false);
        var moons = await ReadMoonAnchorPointsAsync(connection, transaction, record.SolarSystemId, call.Cancellation).ConfigureAwait(false);
        var nearest = NearestMoon(moons, record.Position);
        await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
        if (nearest is null) throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("No moon is available for this control tower.")));
        // The pinned SDE has moon positions, not the removed legacy abundance profiles. EveJS returns null when no verified profile is loaded.
        return Py.Tuple(InventoryWire.Id(nearest.Moon.MoonId), PyNone.Instance);
    }

    private async Task<PyValue> GetSiloCapacityAsync(ServiceCall call)
    {
        if (_statics is null) throw NotAvailable();
        var id = ReadPositiveId(call.Arg(0));
        var item = await _items.GetAsync(id, call.Cancellation).ConfigureAwait(false);
        if (item is null) throw MachoErrors.ThrowUserError("FakeItemNotFound");
        await _statics.EnsureTypesAsync([item.TypeId], call.Cancellation).ConfigureAwait(false);
        var type = _statics.Type(item.TypeId);
        if (type is not { CategoryId: StarbaseCategoryId, GroupId: SiloGroupId }) throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (_statics.AttributeId("capacity") is not { } capacityAttribute ||
            !type.Attributes.TryGetValue(capacityAttribute, out var capacity))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (!double.IsFinite(capacity) || capacity < 0) throw MachoErrors.ThrowUserError("FakeItemNotFound");
        return new PyReal(capacity);
    }

    private async Task<PyValue> ChangeProvisionTypeAsync(ServiceCall call)
    {
        var towerId = ReadPositiveId(call.Arg(0));
        var moduleId = ReadPositiveId(call.Arg(1));
        long? chosen = call.Arg(2) is PyNone ? null : ReadPositiveId(call.Arg(2));
        var tower = await UpdateTowerConfigurationAsync(call, towerId, async (towerRecord, configuration, connection, transaction, cancellationToken) =>
        {
            var module = await RequireAssociatedModuleAsync(call, towerRecord, moduleId, connection, transaction).ConfigureAwait(false);
            if (module.GroupId == MoonHarvesterGroupId && chosen is not null)
                throw LegacyMoonAuthorityUnavailable();
            if (module.GroupId == ReactorGroupId)
                throw LegacyReactionAuthorityUnavailable();
            if (module.GroupId is not (SiloGroupId or MoonHarvesterGroupId) || chosen is <= 0 && call.Arg(2) is not PyNone)
                throw ProductionProvisionInvalid();
            if (chosen is { } typeId)
            {
                if (typeId > int.MaxValue) throw ProductionProvisionInvalid();
                var productTypeId = (int)typeId;
                await _statics.EnsureTypesAsync([productTypeId], cancellationToken).ConfigureAwait(false);
                var productType = _statics.Type(productTypeId);
                if (productType is null || module.GroupId == SiloGroupId && !CanSiloStoreType(module.TypeId, productType))
                    throw ProductionProvisionInvalid();
            }
            var contents = await _items.InContainerAsync(connection, transaction, moduleId, cancellationToken).ConfigureAwait(false);
            if (contents.Any(item => chosen != item.TypeId))
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("The structure contains items that do not match the selected provision type.")));
            var provisions = new Dictionary<long, int?>(configuration.ProvisionTypes);
            if (chosen is { } type) provisions[moduleId] = checked((int)type);
            else provisions.Remove(moduleId);
            var next = configuration with
            {
                ProvisionTypes = provisions,
                Links = [.. configuration.Links.Where(link => link.FromItemId != moduleId && link.ToItemId != moduleId)],
            };
            return await PersistProductionScheduleAsync(towerRecord, next, connection, transaction, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        _scheduler?.Wake();
        NotifyMoonProcessChange(call.Session, tower, new PyList([]));
        return PyNone.Instance;
    }

    /// <summary>Grants a pilot the control of an online POS battery (V24.01 playerOwned.AssumeStructureControl). The grant is one row written under the battery's lock.</summary>
    private async Task<PyValue> AssumeStructureControlAsync(ServiceCall call)
    {
        var moduleId = ReadPositiveId(call.Arg(0));
        var characterId = call.Session.CharacterId ?? 0;
        if (_deployed is null || _source is null || moduleId <= 0 || characterId <= 0) throw TowerNotFound();
        // the pilot checks and the simulation's position come before the battery's gate and row lock
        if (await _deployed.GetAsync(moduleId, call.Cancellation).ConfigureAwait(false) is not { Kind: StarbaseModuleKind } preview) throw TowerNotFound();
        var sight = await PreflightControlTowerAccessAsync(call.Session, preview, false, call.Cancellation,
            requireConfigurationRole: false).ConfigureAwait(false);
        long towerId;
        // the battery gate is the one a sentry pass and the battery's own orders take, so a grant cannot land between a sentry's read and its placement
        var batteryGate = await _batteryGates.EnterAsync(moduleId, call.Cancellation).ConfigureAwait(false);
        try
        {
            await using var connection = await _source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
            var battery = await _deployed.LockAndGetAsync(connection, transaction, moduleId, call.Cancellation).ConfigureAwait(false);
            if (battery is not { Kind: StarbaseModuleKind }) throw TowerNotFound();
            await _statics.EnsureTypesAsync([battery.TypeId], call.Cancellation).ConfigureAwait(false);
            if (!IsPlayerControlledBattery(battery.TypeId)) throw BatteryNotControllable();
            await RequireTowerAccessUnderLockAsync(call.Session, battery, sight, requireConfigurationRole: false, operation: null,
                connection, transaction, call.Cancellation).ConfigureAwait(false);
            var state = await _deployed.TowerStateAsync(connection, transaction, moduleId, call.Cancellation).ConfigureAwait(false);
            if (state is not (TowerOnline or TowerOnlining)) throw MachoErrors.ThrowUserError("StructureNotControllableUntilOnline",
                ("item", Py.Tuple(new PyInt(4), new PyInt(battery.TypeId))));
            var holder = await _deployed.BatteryControllerAsync(connection, transaction, moduleId, call.Cancellation).ConfigureAwait(false);
            if (holder is { } other && other != characterId) throw MachoErrors.ThrowUserError("StructureControlled",
                ("item", Py.Tuple(new PyInt(4), new PyInt(battery.TypeId))));
            var item = await _items.LockAndGetAsync(connection, transaction, moduleId, call.Cancellation).ConfigureAwait(false);
            if (item is null || item.TypeId != battery.TypeId || item.OwnerId != battery.OwnerId)
                throw new InvalidOperationException("The controlled structure does not match its inventory row.");
            var contents = await _items.InContainerAsync(connection, transaction, moduleId, call.Cancellation).ConfigureAwait(false);
            await _statics.EnsureTypesAsync(contents.Where(row => row.Flag == ItemFlags.HiSlot0).Select(row => row.TypeId),
                call.Cancellation).ConfigureAwait(false);
            var prime = ControlledBatteryPrime(_statics, item, contents, _nowUnixMs());
            if (holder is null)
                await _deployed.GrantBatteryControlAsync(connection, transaction, moduleId, characterId, _nowUnixMs(), call.Cancellation).ConfigureAwait(false);
            await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
            towerId = battery.ControlTowerId;
            call.Session.SendNotification(prime);
        }
        finally
        {
            batteryGate.Dispose();
        }
        // the sentry is reconciled once the gate is released: a reconcile takes the same gate, so it cannot be called while the gate is held here
        if (towerId > 0)
            await ReconcileSentryAsync(towerId, call.Cancellation).ConfigureAwait(false);
        return PyNone.Instance;
    }

    internal static ClientNotification.Prepared ControlledBatteryPrime(DogmaStatic statics, Item battery,
        IReadOnlyList<Item> contents, long nowMs)
    {
        var type = statics.Type(battery.TypeId) ?? throw new InvalidOperationException("Missing controlled structure type.");
        var now = Py.FileTimeFromUnixMs(nowMs);
        var location = InventoryWire.Id(battery.Id);
        var world = new DogmaWorld(statics, structureId: battery.Id);
        world.Add(new DogmaItem(battery.Id, battery.TypeId, battery.OwnerId, battery.LocationId, battery.Flag, ItemState.Online));
        world.SetValue(battery.Id, BuiltInEffects.IsOnline, 1);
        var loaded = contents.Where(item => item.Flag == ItemFlags.HiSlot0 && item.Quantity > 0 &&
            CharacterShips.BatteryAccepts(statics, type, statics.Type(item.TypeId))).ToArray();
        foreach (var item in loaded)
        {
            world.Add(new DogmaItem(item.Id, item.TypeId, item.OwnerId, battery.Id, item.Flag));
            world.SetValue(item.Id, ShipSnapshot.QuantityCharge, item.Quantity);
        }

        var online = DogmaWire.RunningEffect(battery.Id, battery.OwnerId, battery.LocationId, BuiltInEffects.Online, now);
        var parent = DogmaWire.ItemInfo(battery.Id, InventoryWire.PackedRow(ItemRows.Of(battery, type)),
            new PyDict([new(new PyInt(BuiltInEffects.Online), online)]), DogmaWire.Attributes(world.Attributes(battery.Id)), now);
        var entries = new List<KeyValuePair<PyValue, PyValue>> { new(location, parent) };
        foreach (var item in loaded)
        {
            // slotsContainer.InitStructureSlots reads crystals as items and other charges as sublocations.
            var crystal = type.GroupId == CharacterShips.PosLaserBatteryGroup;
            var row = ItemRows.Of(item, statics);
            var key = crystal ? InventoryWire.Id(item.Id) : Py.Tuple(location, new PyInt(item.Flag), new PyInt(item.TypeId));
            var invItem = crystal ? InventoryWire.PackedRow(row) : InventoryWire.PackedChargeRow(row);
            entries.Add(new(key, DogmaWire.ItemInfo(item.Id, invItem, new PyDict([]),
                DogmaWire.Attributes(world.Attributes(item.Id)), now, key)));
        }
        return new ClientNotification.Prepared("ProcessGodmaPrimeLocation", "clientID", location, new PyDict(entries));
    }

    /// <summary>Releases the control grant the calling pilot holds on a POS battery (V24.01 playerOwned.RelinquishStructureControl). Releasing a grant
    /// the pilot does not hold changes nothing, so a relinquish after the battery left the pilot's hands is harmless.</summary>
    private async Task<PyValue> RelinquishStructureControlAsync(ServiceCall call)
    {
        var moduleId = ReadPositiveId(call.Arg(0));
        var characterId = call.Session.CharacterId ?? 0;
        if (_deployed is null || _source is null || moduleId <= 0 || characterId <= 0) throw TowerNotFound();
        await using var connection = await _source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        var released = await _deployed.ReleaseBatteryControlAsync(connection, transaction, moduleId, characterId, call.Cancellation).ConfigureAwait(false);
        await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
        if (released)
            await ClearBatteryHolderAsync(moduleId, call.Cancellation).ConfigureAwait(false);
        // the simulation must learn the battery has no holder, or its holder's locks and fire run on and its tower's sentry cannot take it
        if (released && await _deployed.GetAsync(moduleId, call.Cancellation).ConfigureAwait(false) is { ControlTowerId: > 0 } battery)
            await ReconcileSentryAsync(battery.ControlTowerId, call.Cancellation).ConfigureAwait(false);
        return PyNone.Instance;
    }

    /// <summary>Releases every POS battery control grant a pilot holds when the pilot leaves the cluster, so no battery stays locked to an absent pilot.</summary>
    public async Task ReleaseBatteryControlAsync(long characterId, CancellationToken cancellationToken)
    {
        if (_deployed is null || characterId <= 0) return;
        // the simulation must learn each released battery has no holder, as RelinquishStructureControlAsync tells it
        var released = await _deployed.ReleaseBatteryControlsOfCharacterAsync(characterId, cancellationToken).ConfigureAwait(false);
        foreach (var (batteryId, _) in released)
            await ClearBatteryHolderAsync(batteryId, cancellationToken).ConfigureAwait(false);
        foreach (var tower in released.Select(entry => entry.ControlTowerId).Where(tower => tower > 0).Distinct())
            await ReconcileSentryAsync(tower, cancellationToken).ConfigureAwait(false);
    }

    private bool IsPlayerControlledBattery(int typeId) =>
        _statics.Type(typeId) is { } type && type.Attributes.GetValueOrDefault(PlayerControlStructureAttributeId) > 0;

    private static MachoWrappedException BatteryNotControllable() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("Only a POS battery can be placed under a pilot's control.")));

    private async Task<PyValue> LinkResourcesAsync(ServiceCall call)
    {
        var towerId = ReadPositiveId(call.Arg(0));
        if (call.Arg(1) is not (PyList or PyTuple)) throw SettingsInvalid();
        var requested = WireRead.Items(call.Arg(1)).Select(row => WireRead.Items(row)).ToArray();
        if (requested.Length > 1_024) throw SettingsInvalid();
        if (requested.Any(row => row.Count != 3 || row.Any(value => !TryInteger(value, out var parsed) || parsed <= 0)))
            throw SettingsInvalid();
        var tower = await UpdateTowerConfigurationAsync(call, towerId, async (towerRecord, configuration, connection, transaction, cancellationToken) =>
        {
            var modules = _deployed is null ? [] : await _deployed.ByControlTowerAsync(connection, transaction,
                towerRecord.DeployableId, cancellationToken).ConfigureAwait(false);
            var modulesById = modules.ToDictionary(module => module.DeployableId);
            var links = new List<TowerLink>();
            var outgoing = new HashSet<(long ModuleId, int TypeId)>();
            var incoming = new HashSet<(long ModuleId, int TypeId)>();
            var graph = new Dictionary<long, List<long>>();
            foreach (var row in requested)
            {
                var fromId = ReadPositiveId(row[0]);
                var toId = ReadPositiveId(row[1]);
                var requestedTypeId = ReadPositiveId(row[2]);
                if (requestedTypeId > int.MaxValue) throw ProductionLinkInvalid();
                var typeId = (int)requestedTypeId;
                if (fromId == toId || !modulesById.TryGetValue(fromId, out var from) || !modulesById.TryGetValue(toId, out var to))
                    throw ProductionLinkInvalid();
                if (from.GroupId is MoonHarvesterGroupId or ReactorGroupId || to.GroupId is MoonHarvesterGroupId or ReactorGroupId)
                    throw from.GroupId == MoonHarvesterGroupId || to.GroupId == MoonHarvesterGroupId
                        ? LegacyMoonAuthorityUnavailable()
                        : LegacyReactionAuthorityUnavailable();
                if (from.GroupId != SiloGroupId || to.GroupId != SiloGroupId ||
                    configuration.ProvisionTypes.GetValueOrDefault(fromId) != typeId || configuration.ProvisionTypes.GetValueOrDefault(toId) != typeId)
                    throw ProductionLinkTypeMismatch();
                if (!outgoing.Add((fromId, typeId)) || !incoming.Add((toId, typeId)))
                    throw ProductionLinkDuplicate();
                links.Add(new TowerLink(fromId, toId, typeId));
                if (!graph.TryGetValue(fromId, out var next)) graph[fromId] = next = [];
                next.Add(toId);
            }
            if (HasLinkCycle(graph)) throw ProductionLinkCycle();
            links.Sort((left, right) => left.FromItemId != right.FromItemId
                ? left.FromItemId.CompareTo(right.FromItemId)
                : left.TypeId.CompareTo(right.TypeId));
            return await PersistProductionScheduleAsync(towerRecord, configuration with { Links = links },
                connection, transaction, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        _scheduler?.Wake();
        NotifyMoonProcessChange(call.Session, tower, new PyList([]));
        return PyBool.True;
    }

    private async Task<PosMgrTowerConfiguration> PersistProductionScheduleAsync(DeployedRecord tower,
        PosMgrTowerConfiguration configuration, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (_scheduler is null)
            return configuration with { Production = configuration.Production with { NextCycleAtMs = null } };

        var key = $"tower:{tower.DeployableId}";
        if (configuration.Links.Count == 0)
        {
            await _scheduler.CancelAsync(connection, transaction, ControlTowerProductionCycleJob, key, cancellationToken).ConfigureAwait(false);
            return configuration with
            {
                Production = configuration.Production with { NextCycleAtMs = null, Status = "unconfigured", LastError = null },
            };
        }

        if (await _deployed!.TowerStateAsync(connection, transaction, tower.DeployableId, cancellationToken).ConfigureAwait(false) != TowerOnline)
        {
            await _scheduler.CancelAsync(connection, transaction, ControlTowerProductionCycleJob, key, cancellationToken).ConfigureAwait(false);
            return configuration with
            {
                Production = configuration.Production with
                {
                    NextCycleAtMs = null,
                    Status = "paused",
                    LastError = "STARBASE_PRODUCTION_TOWER_UNAVAILABLE",
                },
            };
        }

        var nextCycleAtMs = checked(_nowUnixMs() + await ProductionPeriodMsAsync(tower, cancellationToken).ConfigureAwait(false) + 1);
        var production = configuration.Production with
        {
            NextCycleAtMs = nextCycleAtMs,
            Status = "waiting",
            LastError = null,
        };
        await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(ControlTowerProductionCycleJob, nextCycleAtMs)
        {
            Key = key,
            Payload = new ControlTowerProductionCycleDue(tower.DeployableId),
            OnDuplicate = OnDuplicate.Replace,
        }, cancellationToken).ConfigureAwait(false);
        return configuration with { Production = production };
    }

    private async Task UpdateProductionScheduleForTowerStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        DeployedRecord tower, bool online, CancellationToken cancellationToken)
    {
        if (_deployed is null || _scheduler is null) return;
        var raw = await _deployed.TowerConfigurationAsync(connection, transaction, tower.DeployableId, cancellationToken).ConfigureAwait(false);
        var configuration = Normalize(raw is null ? new PosMgrTowerConfiguration() :
            JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());
        PosMgrTowerConfiguration next;
        if (online)
        {
            next = await PersistProductionScheduleAsync(tower, configuration, connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _scheduler.CancelAsync(connection, transaction, ControlTowerProductionCycleJob,
                $"tower:{tower.DeployableId}", cancellationToken).ConfigureAwait(false);
            next = configuration with
            {
                Production = configuration.Production with
                {
                    NextCycleAtMs = null,
                    Status = configuration.Links.Count == 0 ? "unconfigured" : "paused",
                    LastError = configuration.Links.Count == 0 ? null : "STARBASE_PRODUCTION_TOWER_UNAVAILABLE",
                },
            };
        }
        if (!await _deployed.SetTowerConfigurationAsync(connection, transaction, tower.DeployableId,
                JsonSerializer.Serialize(next, PosMgrJson), cancellationToken).ConfigureAwait(false))
            throw TowerNotFound();
    }

    /// <summary>Rebuilds the durable one-shot clocks from persisted tower configurations when the Host starts.</summary>
    public async Task RestoreProductionCyclesAsync(CancellationToken cancellationToken = default)
    {
        if (_deployed is null || _source is null || _scheduler is null) return;
        foreach (var candidate in await _deployed.ByKindAsync(ControlTowerKind, cancellationToken).ConfigureAwait(false))
        {
            await using var connection = await _source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var tower = await _deployed.LockAndGetAsync(connection, transaction, candidate.DeployableId, cancellationToken).ConfigureAwait(false);
            if (tower is not { Kind: ControlTowerKind })
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            var raw = await _deployed.TowerConfigurationAsync(connection, transaction, tower.DeployableId, cancellationToken).ConfigureAwait(false);
            var configuration = Normalize(raw is null ? new PosMgrTowerConfiguration() :
                JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());
            if (configuration.Links.Count == 0)
            {
                await _scheduler.CancelAsync(connection, transaction, ControlTowerProductionCycleJob,
                    $"tower:{tower.DeployableId}", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await UpdateProductionScheduleForTowerStateAsync(connection, transaction, tower,
                    await _deployed.TowerStateAsync(connection, transaction, tower.DeployableId, cancellationToken).ConfigureAwait(false) == TowerOnline,
                    cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        _scheduler.Wake();
    }

    private void NotifyMoonProcessChange(ClientSession? caller, DeployedRecord tower, PyValue structures)
    {
        var recipients = new HashSet<ClientSession>();
        if (caller is not null) recipients.Add(caller);
        if (CharacterSessions is { } sessions)
        {
            foreach (var session in sessions.InSolarSystem(tower.SolarSystemId))
            {
                if (session.CharacterId is null || session.DockedLocationId is not null ||
                    session.GetInt("corpid") != tower.CorporationId)
                    continue;
                recipients.Add(session);
            }
        }

        foreach (var recipient in recipients)
            recipient.SendNotification("OnMoonProcessChange", "clientID", InventoryWire.Id(tower.DeployableId), structures);
    }

    private async Task<PyValue> RunMoonCycleAsync(ServiceCall call)
    {
        if (_deployed is null || _source is null) throw NotAvailable();
        var towerId = ReadPositiveId(call.Arg(0));
        // the pilot checks and the simulation's position come before the row lock
        if (await _deployed.GetAsync(towerId, call.Cancellation).ConfigureAwait(false) is not { Kind: ControlTowerKind } preview) throw TowerNotFound();
        var sight = await PreflightControlTowerAccessAsync(call.Session, preview, false, call.Cancellation,
            requireConfigurationRole: true).ConfigureAwait(false);
        await using var connection = await _source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        var moved = await ExecuteMoonCycleAsync(call, towerId, true, null, null, connection, transaction, sight).ConfigureAwait(false);
        await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
        if (moved && await _deployed.GetAsync(towerId, call.Cancellation).ConfigureAwait(false) is { } tower)
            NotifyMoonProcessChange(call.Session, tower, new PyList([]));
        return PyNone.Instance;
    }

    /// <summary>Runs the persisted POS production clock in the scheduler's transaction.</summary>
    public async Task RunScheduledProductionCycleAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        if (_deployed is null) throw NotAvailable();
        var due = context.Payload<ControlTowerProductionCycleDue>()
            ?? throw new InvalidDataException("A POS production cycle has no tower payload.");
        if (await DeferProductionUntilDueFuelAsync(context, due.TowerId, cancellationToken).ConfigureAwait(false))
            return;
        var call = new ServiceCall
        {
            Method = "RunMoonProcessCycleforTower",
            Args = [new PyLong(due.TowerId)],
            Session = null!,
            Cancellation = cancellationToken,
        };
        var moved = await ExecuteMoonCycleAsync(call, due.TowerId, false, context.ScheduledForMs, context,
            context.Connection, context.Transaction).ConfigureAwait(false);
        if (moved)
        {
            var tower = await _deployed.GetAsync(due.TowerId, cancellationToken).ConfigureAwait(false);
            if (tower is not null)
                context.AfterCommit(_ =>
                {
                    NotifyMoonProcessChange(null, tower, new PyList([]));
                    return Task.CompletedTask;
                });
        }
    }

    private async Task<bool> DeferProductionUntilDueFuelAsync(JobContext context, long towerId, CancellationToken cancellationToken)
    {
        if (_scheduler is null) return false;
        var fuelJob = await _scheduler.FindAsync(ControlTowerFuelJob, $"tower:{towerId}", cancellationToken).ConfigureAwait(false);
        if (fuelJob is null || fuelJob.RunAtMs > context.NowMs && fuelJob.LastError is null) return false;

        var tower = await _deployed!.LockAndGetAsync(context.Connection, context.Transaction, towerId, cancellationToken).ConfigureAwait(false);
        if (tower is not { Kind: ControlTowerKind }) return true;
        var raw = await _deployed.TowerConfigurationAsync(context.Connection, context.Transaction, towerId, cancellationToken).ConfigureAwait(false);
        var configuration = Normalize(raw is null ? new PosMgrTowerConfiguration() :
            JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());
        if (configuration.Production.NextCycleAtMs != context.ScheduledForMs) return true;

        var deferredAtMs = checked(Math.Max(context.NowMs, fuelJob.RunAtMs) + 1);
        var production = configuration.Production with { NextCycleAtMs = deferredAtMs };
        await SaveProductionCycleStateAsync(context.Connection, context.Transaction, towerId, configuration,
            production, cancellationToken).ConfigureAwait(false);
        await context.ScheduleAsync(new JobSpec(ControlTowerProductionCycleJob, deferredAtMs)
        {
            Key = $"tower:{towerId}",
            Payload = new ControlTowerProductionCycleDue(towerId),
            OnDuplicate = OnDuplicate.Replace,
        }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ExecuteMoonCycleAsync(ServiceCall call, long towerId, bool forced, long? scheduledForMs,
        JobContext? jobContext, NpgsqlConnection connection, NpgsqlTransaction transaction, ControlTowerSight? sight = null)
    {
        if (_deployed is null) throw NotAvailable();
        var tower = await _deployed.LockAndGetAsync(connection, transaction, towerId, call.Cancellation).ConfigureAwait(false);
        if (tower is not { Kind: ControlTowerKind }) throw TowerNotFound();
        if (forced)
        {
            await RequireTowerAccessUnderLockAsync(call.Session, tower,
                sight ?? throw new InvalidOperationException("A forced moon cycle needs its pilot check before the row lock."),
                requireConfigurationRole: true, operation: null, connection, transaction, call.Cancellation).ConfigureAwait(false);
            if (((call.Session.GetInt("role") ?? 0) & (1L << 54)) == 0)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Only a Game Master may force a starbase production cycle.")));
        }

        var raw = await _deployed.TowerConfigurationAsync(connection, transaction, towerId, call.Cancellation).ConfigureAwait(false);
        var configuration = Normalize(raw is null ? new PosMgrTowerConfiguration() :
            JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());
        if (!forced && configuration.Production.NextCycleAtMs != scheduledForMs)
            return false;
        if (configuration.Links.Count == 0)
        {
            if (forced) throw ProductionGraphRequired();
            await SaveProductionCycleStateAsync(connection, transaction, towerId, configuration,
                configuration.Production with { NextCycleAtMs = null, Status = "unconfigured", LastError = null }, call.Cancellation).ConfigureAwait(false);
            return false;
        }

        if (await _deployed.TowerStateAsync(connection, transaction, towerId, call.Cancellation).ConfigureAwait(false) != TowerOnline)
        {
            await SaveProductionCycleStateAsync(connection, transaction, towerId, configuration,
                configuration.Production with { NextCycleAtMs = null, Status = "paused", LastError = "STARBASE_PRODUCTION_TOWER_UNAVAILABLE" }, call.Cancellation).ConfigureAwait(false);
            return false;
        }

        var nodes = new Dictionary<long, ProductionCycleNode>();
        foreach (var link in configuration.Links.OrderBy(link => link.FromItemId).ThenBy(link => link.TypeId))
        {
            if (link.TypeId <= 0) throw ProductionLinkInvalid();
            if (configuration.ProvisionTypes.GetValueOrDefault(link.FromItemId) != link.TypeId ||
                configuration.ProvisionTypes.GetValueOrDefault(link.ToItemId) != link.TypeId)
                throw ProductionLinkTypeMismatch();
            foreach (var moduleId in new[] { link.FromItemId, link.ToItemId })
            {
                if (nodes.ContainsKey(moduleId)) continue;
                var module = await RequireAssociatedModuleAsync(call, tower, moduleId, connection, transaction,
                    requireOffline: false).ConfigureAwait(false);
                if (module.GroupId == MoonHarvesterGroupId) throw LegacyMoonAuthorityUnavailable();
                if (module.GroupId == ReactorGroupId) throw LegacyReactionAuthorityUnavailable();
                if (module.GroupId != SiloGroupId) throw ProductionStructureInvalid();
                await _statics.EnsureTypesAsync([module.TypeId], call.Cancellation).ConfigureAwait(false);
                if (_statics.AttributeId("capacity") is not { } capacityAttribute ||
                    !_statics.Type(module.TypeId)!.Attributes.TryGetValue(capacityAttribute, out var capacity) ||
                    !double.IsFinite(capacity) || capacity < 0)
                    throw ProductionStaticDataUnavailable();
                var contents = await _items.LockContainerAsync(connection, transaction, moduleId, call.Cancellation).ConfigureAwait(false);
                await _statics.EnsureTypesAsync(contents.Select(item => item.TypeId).Distinct().ToArray(), call.Cancellation).ConfigureAwait(false);
                var volumeAttribute = _statics.AttributeId("volume");
                if (volumeAttribute is null) throw ProductionStaticDataUnavailable();
                double VolumeOf(Item item)
                {
                    if (_statics.Type(item.TypeId) is not { } itemType ||
                        !itemType.Attributes.TryGetValue(volumeAttribute.Value, out var volume) ||
                        !double.IsFinite(volume) || volume < 0)
                        throw ProductionStaticDataUnavailable();
                    return volume * (item.Singleton ? 1 : Math.Max(0, item.Quantity));
                }

                var foreignVolume = contents.Where(item => item.OwnerId != tower.OwnerId || item.Flag != 0).Sum(VolumeOf);
                var node = new ProductionCycleNode(module, await _deployed.TowerStateAsync(connection, transaction,
                    moduleId, call.Cancellation).ConfigureAwait(false) == TowerOnline, capacity, contents, foreignVolume);
                foreach (var item in contents.Where(item => item.OwnerId == tower.OwnerId && item.Flag == 0))
                {
                    var quantity = item.Singleton ? 1 : item.Quantity;
                    node.Initial[item.TypeId] = checked(node.Initial.GetValueOrDefault(item.TypeId) + quantity);
                    node.Pool[item.TypeId] = checked(node.Pool.GetValueOrDefault(item.TypeId) + quantity);
                }
                nodes.Add(moduleId, node);
            }
        }

        var outgoing = nodes.Keys.ToDictionary(id => id, _ => new List<TowerLink>());
        var indegree = nodes.Keys.ToDictionary(id => id, _ => 0);
        foreach (var link in configuration.Links)
        {
            if (link.FromItemId == link.ToItemId || !nodes.ContainsKey(link.FromItemId) || !nodes.ContainsKey(link.ToItemId) ||
                outgoing[link.FromItemId].Any(existing => existing.TypeId == link.TypeId) ||
                configuration.Links.Count(existing => existing.ToItemId == link.ToItemId && existing.TypeId == link.TypeId) > 1)
                throw ProductionLinkInvalid();
            outgoing[link.FromItemId].Add(link);
            indegree[link.ToItemId]++;
        }
        if (HasLinkCycle(outgoing.ToDictionary(pair => pair.Key, pair => pair.Value.Select(link => link.ToItemId).ToList())))
            throw ProductionLinkCycle();

        var ready = new SortedSet<long>(indegree.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        var order = new List<long>(nodes.Count);
        while (ready.Count > 0)
        {
            var current = ready.Min;
            ready.Remove(current);
            order.Add(current);
            foreach (var edge in outgoing[current])
                if (--indegree[edge.ToItemId] == 0) ready.Add(edge.ToItemId);
        }
        var volumeAttributeId = _statics.AttributeId("volume") ?? throw ProductionStaticDataUnavailable();
        double UnitVolume(int typeId)
        {
            if (_statics.Type(typeId) is not { } type || !type.Attributes.TryGetValue(volumeAttributeId, out var volume) ||
                !double.IsFinite(volume) || volume <= 0)
                throw ProductionStaticDataUnavailable();
            return volume;
        }

        var transfers = new List<ProductionTransfer>();
        foreach (var moduleId in order)
        {
            var source = nodes[moduleId];
            if (!source.Online) continue;
            foreach (var link in outgoing[moduleId].OrderBy(link => link.TypeId).ThenBy(link => link.ToItemId))
            {
                var destination = nodes[link.ToItemId];
                if (!destination.Online) continue;
                var available = source.Pool.GetValueOrDefault(link.TypeId);
                if (available <= 0) continue;
                var volume = UnitVolume(link.TypeId);
                var used = destination.ForeignVolume + destination.Pool.Sum(stack => stack.Value * UnitVolume(stack.Key));
                var free = Math.Max(0, destination.Capacity - used);
                var room = free >= long.MaxValue * volume ? long.MaxValue : (long)Math.Floor(free / volume);
                var transfer = Math.Min(available, room);
                if (transfer <= 0) continue;
                source.Pool[link.TypeId] = available - transfer;
                destination.Pool[link.TypeId] = checked(destination.Pool.GetValueOrDefault(link.TypeId) + transfer);
                transfers.Add(new ProductionTransfer(moduleId, link.ToItemId, link.TypeId, transfer,
                    source.Pool[link.TypeId], destination.Pool[link.TypeId]));
            }
        }

        foreach (var node in nodes.Values.OrderBy(node => node.Record.DeployableId))
        {
            foreach (var typeId in node.Initial.Keys.Union(node.Pool.Keys).Order())
            {
                var delta = checked(node.Pool.GetValueOrDefault(typeId) - node.Initial.GetValueOrDefault(typeId));
                if (delta < 0)
                {
                    var remaining = -delta;
                    foreach (var stack in node.Contents.Where(item => item.TypeId == typeId && item.OwnerId == tower.OwnerId && item.Flag == 0)
                                 .OrderBy(item => item.Id))
                    {
                        var quantity = stack.Singleton ? 1 : stack.Quantity;
                        var consumed = Math.Min(remaining, quantity);
                        if (consumed == quantity)
                        {
                            await _items.DeleteAsync(connection, transaction, stack.Id, call.Cancellation).ConfigureAwait(false);
                        }
                        else
                        {
                            await _items.SetQuantityAsync(connection, transaction, stack.Id, quantity - consumed, call.Cancellation).ConfigureAwait(false);
                        }
                        remaining -= consumed;
                        if (remaining == 0) break;
                    }
                    if (remaining != 0) throw ProductionGraphRequired();
                }
                else if (delta > 0)
                {
                    _ = await _items.CreateAsync(connection, transaction,
                        new NewItem(typeId, tower.OwnerId, node.Record.DeployableId, 0, delta), call.Cancellation).ConfigureAwait(false);
                }
            }
        }

        var nextCycle = configuration.Production with
        {
            LastCycleAtMs = _nowUnixMs(),
            CyclesCompleted = checked(configuration.Production.CyclesCompleted + 1),
            Status = transfers.Count > 0 ? "operating" : "waiting",
            LastError = null,
            LastTransfers = [.. transfers],
        };
        if (jobContext is not null)
        {
            var nextCycleAtMs = checked(_nowUnixMs() + await ProductionPeriodMsAsync(tower, call.Cancellation).ConfigureAwait(false) + 1);
            nextCycle = nextCycle with { NextCycleAtMs = nextCycleAtMs };
            await jobContext.ScheduleAsync(new JobSpec(ControlTowerProductionCycleJob, nextCycleAtMs)
            {
                Key = $"tower:{towerId}",
                Payload = new ControlTowerProductionCycleDue(towerId),
                OnDuplicate = OnDuplicate.Replace,
            }, call.Cancellation).ConfigureAwait(false);
        }
        await SaveProductionCycleStateAsync(connection, transaction, towerId, configuration, nextCycle, call.Cancellation).ConfigureAwait(false);
        return transfers.Count > 0;
    }

    private async Task<long> ProductionPeriodMsAsync(DeployedRecord tower, CancellationToken cancellationToken)
    {
        await _statics.EnsureTypesAsync([tower.TypeId], cancellationToken).ConfigureAwait(false);
        if (_statics.AttributeId("posControlTowerPeriod") is not { } periodAttribute ||
            _statics.Type(tower.TypeId) is not { } towerType ||
            !towerType.Attributes.TryGetValue(periodAttribute, out var periodMs) ||
            !double.IsFinite(periodMs) || periodMs <= 0 || periodMs != Math.Truncate(periodMs) || periodMs > long.MaxValue)
            throw ProductionStaticDataUnavailable();
        return (long)periodMs;
    }

    private async Task SaveProductionCycleStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long towerId, PosMgrTowerConfiguration configuration, ProductionCycleState production, CancellationToken cancellationToken)
    {
        if (_deployed is null || !await _deployed.SetTowerConfigurationAsync(connection, transaction, towerId,
                JsonSerializer.Serialize(configuration with { Production = production }, PosMgrJson), cancellationToken).ConfigureAwait(false))
            throw TowerNotFound();
    }

    private async Task<PyValue> ProcessInfoAsync(ServiceCall call)
    {
        var (_, configuration) = await ReadTowerConfigurationAsync(call, ReadPositiveId(call.Arg(0)), true).ConfigureAwait(false);
        // RunProcessCycle in moonmining.py formats each record as six positional values.
        return new PyList((configuration.Production.LastTransfers ?? []).Select(transfer => (PyValue)Py.Tuple(
            InventoryWire.Id(transfer.FromItemId), InventoryWire.Id(transfer.ToItemId), new PyInt(transfer.TypeId),
            InventoryWire.Id(transfer.Quantity), InventoryWire.Id(transfer.SourceRemaining), InventoryWire.Id(transfer.DestinationQuantity))).ToArray());
    }

    private async Task<(DeployedRecord Record, PosMgrTowerConfiguration Configuration)> ReadTowerConfigurationAsync(
        ServiceCall call, long towerId, bool write)
    {
        if (_deployed is null || _source is null || towerId <= 0) throw TowerNotFound();
        // the pilot checks and the simulation's position come before the row lock
        if (await _deployed.GetAsync(towerId, call.Cancellation).ConfigureAwait(false) is not { Kind: ControlTowerKind } preview) throw TowerNotFound();
        var sight = await PreflightControlTowerAccessAsync(call.Session, preview, false, call.Cancellation,
            requireConfigurationRole: write).ConfigureAwait(false);
        await using var connection = await _source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        var record = await _deployed.LockAndGetAsync(connection, transaction, towerId, call.Cancellation).ConfigureAwait(false);
        if (record is not { Kind: ControlTowerKind }) throw TowerNotFound();
        await RequireTowerAccessUnderLockAsync(call.Session, record, sight, requireConfigurationRole: write, operation: null,
            connection, transaction, call.Cancellation).ConfigureAwait(false);
        var raw = await _deployed.TowerConfigurationAsync(connection, transaction, towerId, call.Cancellation).ConfigureAwait(false);
        var configuration = raw is null ? new PosMgrTowerConfiguration() :
            JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration();
        await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
        return (record, Normalize(configuration));
    }

    private Task<DeployedRecord> UpdateTowerConfigurationAsync(ServiceCall call, long towerId,
        Func<DeployedRecord, PosMgrTowerConfiguration, PosMgrTowerConfiguration> update) =>
        UpdateTowerConfigurationAsync(call, towerId,
            (record, configuration, _, _, _) => Task.FromResult(update(record, configuration)));

    private async Task<DeployedRecord> UpdateTowerConfigurationAsync(ServiceCall call, long towerId,
        Func<DeployedRecord, PosMgrTowerConfiguration, NpgsqlConnection, NpgsqlTransaction, CancellationToken,
            Task<PosMgrTowerConfiguration>> update)
    {
        if (_deployed is null || _source is null || towerId <= 0) throw TowerNotFound();
        // the pilot checks and the simulation's position come before the row lock
        if (await _deployed.GetAsync(towerId, call.Cancellation).ConfigureAwait(false) is not { Kind: ControlTowerKind } preview) throw TowerNotFound();
        var sight = await PreflightControlTowerAccessAsync(call.Session, preview, false, call.Cancellation).ConfigureAwait(false);
        await using var connection = await _source.OpenConnectionAsync(call.Cancellation).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation).ConfigureAwait(false);
        var record = await _deployed.LockAndGetAsync(connection, transaction, towerId, call.Cancellation).ConfigureAwait(false);
        if (record is not { Kind: ControlTowerKind }) throw TowerNotFound();
        await RequireTowerAccessUnderLockAsync(call.Session, record, sight, requireConfigurationRole: true, operation: null,
            connection, transaction, call.Cancellation).ConfigureAwait(false);
        var raw = await _deployed.TowerConfigurationAsync(connection, transaction, towerId, call.Cancellation).ConfigureAwait(false);
        var current = Normalize(raw is null ? new PosMgrTowerConfiguration() :
            JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());
        var next = Normalize(await update(record, current, connection, transaction, call.Cancellation).ConfigureAwait(false));
        var json = JsonSerializer.Serialize(next, PosMgrJson);
        if (!await _deployed.SetTowerConfigurationAsync(connection, transaction, towerId, json, call.Cancellation).ConfigureAwait(false))
            throw TowerNotFound();
        await transaction.CommitAsync(call.Cancellation).ConfigureAwait(false);
        return record;
    }

    private async Task<DeployedRecord> RequireAssociatedModuleAsync(ServiceCall call, DeployedRecord tower, long moduleId,
        NpgsqlConnection connection, NpgsqlTransaction transaction, bool requireOffline = true)
    {
        if (_deployed is null || moduleId <= 0 ||
            await _deployed.LockAndGetAsync(connection, transaction, moduleId, call.Cancellation).ConfigureAwait(false) is not { Kind: StarbaseModuleKind } module ||
            module.ControlTowerId != tower.DeployableId || module.OwnerId != tower.OwnerId || module.CorporationId != tower.CorporationId ||
            module.SolarSystemId != tower.SolarSystemId || module.ActivateAtMs == NeverAnchored || module.ActivateAtMs > _nowUnixMs())
            throw ProductionStructureInvalid();
        var state = await _deployed.TowerStateAsync(connection, transaction, moduleId, call.Cancellation).ConfigureAwait(false);
        if (requireOffline && state != TowerOffline)
            throw ProductionMustBeOffline();
        if (!requireOffline && state is not (TowerOffline or TowerOnline or TowerOnlining))
            throw ProductionStructureInvalid();
        return module;
    }

    private bool CanSiloStoreType(int siloTypeId, TypeDef materialType)
    {
        var siloType = _statics.Type(siloTypeId);
        if (siloType is null) return false;
        var cargoGroupAttribute = _statics.AttributeId("cargoGroup") ?? 629;
        var cargoGroup2Attribute = _statics.AttributeId("cargoGroup2") ?? 1846;
        var cargoGroup = siloType.Attributes.GetValueOrDefault(cargoGroupAttribute);
        var cargoGroup2 = siloType.Attributes.GetValueOrDefault(cargoGroup2Attribute);
        var allowed = cargoGroup > 0
            ? new[] { cargoGroup, cargoGroup2 }.Where(group => group > 0)
            : new double[] { 427, 429, 428, 422, 18 };
        return allowed.Contains(materialType.GroupId);
    }

    private bool IsPosStorage(Item item) => CharacterShips.PosStorageFlag(_statics.Type(item.TypeId)) is not null;

    public bool MayViewCorporateHangarDivision(ClientSession session, int flag) =>
        HasCorporateHangarDivisionRole(session, flag, take: false);

    private static bool HasCorporateHangarDivisionRole(ClientSession session, int flag, bool take)
    {
        if (flag is < ItemFlags.CorpSAG1 or > ItemFlags.CorpSAG7)
            return false;
        var roles = session.GetInt("corprole") ?? 0;
        var otherRoles = session.GetInt("rolesAtOther") ?? roles;
        return (roles & DirectorRole) != 0 || session.Get("isCEO") is PyBool { Value: true } ||
            (otherRoles & (1L << ((take ? 13 : 20) + flag - ItemFlags.CorpSAG1))) != 0;
    }

    private async Task<long> RequireCorporateHangarAccessAsync(ClientSession session, Item item, CancellationToken token,
        NpgsqlConnection? connection = null, NpgsqlTransaction? transaction = null, int? depositFlag = null)
    {
        var corporation = session.GetInt("corpid") ?? session.GetInt("corporationid");
        var type = _statics.Type(item.TypeId);
        var storageFlag = CharacterShips.PosStorageFlag(type);
        var battery = storageFlag == ItemFlags.HiSlot0;
        if (_deployed is not { } deployed || type is null || storageFlag is null ||
            session.CharacterId is not > 0 || session.GetInt("shipid") is not { } ship ||
            corporation is not > 0 || item.OwnerId != corporation || item.Flag != CharacterShips.InSpaceFlag ||
            _space.SolarSystemOf(session) is not { } system || item.LocationId != system ||
            !_space.IsInSpace(session) ||
            storageFlag == ItemFlags.CorpSAG1 && (depositFlag is { } division
                ? !MayViewCorporateHangarDivision(session, division)
                : !Enumerable.Range(ItemFlags.CorpSAG1, ItemFlags.CorpSAG7 - ItemFlags.CorpSAG1 + 1)
                    .Any(flag => MayViewCorporateHangarDivision(session, flag))) ||
            await deployed.GetAsync(item.Id, token) is not { ControlTowerId: > 0 } preview)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (_space.IsWarping(session))
            throw MachoErrors.ThrowUserError("ShipInWarp");

        var tower = connection is not null && transaction is not null
            ? await deployed.LockAndGetAsync(connection, transaction, preview.ControlTowerId, token)
            : await deployed.GetAsync(preview.ControlTowerId, token);
        var module = connection is not null && transaction is not null
            ? await deployed.LockAndGetAsync(connection, transaction, item.Id, token)
            : preview;
        var now = _nowUnixMs();
        if (tower is not { Kind: ControlTowerKind, GroupId: ControlTowerGroup } ||
            tower.SolarSystemId != system || tower.OwnerId != corporation || tower.CorporationId != corporation ||
            tower.ActivateAtMs > now ||
            module is not { Kind: StarbaseModuleKind } || module.GroupId != type.GroupId ||
            module.SolarSystemId != system || module.OwnerId != corporation || module.CorporationId != corporation ||
            module.TypeId != item.TypeId || module.ControlTowerId != tower.DeployableId || module.ActivateAtMs > now)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");

        // The client offers ammunition and crystal access to anchored guns even while offline.
        var towerState = await StateOfAsync(tower.DeployableId);
        var moduleState = await StateOfAsync(item.Id);
        if (!Available(towerState) || !Available(moduleState))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (battery)
        {
            if (_source is null)
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            await using var owned = connection is null ? await _source.OpenConnectionAsync(token) : null;
            var raw = await deployed.TowerConfigurationAsync(connection ?? owned!, transaction, tower.DeployableId, token);
            var configuration = Normalize(raw is null ? new PosMgrTowerConfiguration() :
                JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());
            var take = transaction is not null && depositFlag is null;
            if (!await PosModulePermissionAsync(session, tower, configuration, item.Id, take ? "viewputtake" : "viewput",
                session.CharacterId.Value, token))
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
        }

        if (transaction is null)
        {
            var attribute = _statics.AttributeId("maxOperationalDistance") ?? 715;
            var range = type.Attributes.GetValueOrDefault(attribute, OpenRange);
            if (await MeasureContainerAsync(session, [item.Id], token) > range &&
                (towerState != TowerOnline || !await IsWithinMaintenanceTowerShieldAsync(session, ship, tower, system, token)))
                throw MachoErrors.ThrowUserError("NotCloseEnoughToOpen", ("maxdist", Py.Number(range)));
        }
        return tower.DeployableId;

        bool Available(string? state) => state == TowerOnline || battery && state is TowerOffline or TowerOnlining;
        Task<string?> StateOfAsync(long id) => connection is null
            ? deployed.TowerStateAsync(id, token)
            : deployed.TowerStateAsync(connection, transaction, id, token);
    }

    private async Task<long> MoveCorporateHangarAsync(ClientSession session, Item array, long pilot, long ship, bool toShip,
        IReadOnlyList<long> ids, int? flag, long? quantity, CancellationToken token)
    {
        var storageFlag = CharacterShips.PosStorageFlag(_statics.Type(array.TypeId)) ?? throw MachoErrors.ThrowUserError("FakeItemNotFound");
        var destination = flag ?? (toShip ? CargoFlag : storageFlag);
        long towerId = 0;
        switch (await _ships.MoveCorporateHangarStacksAsync(pilot, ship, array, !toShip, ids, quantity, destination,
            async (connection, transaction, ct) => towerId = await RequireCorporateHangarAccessAsync(session, array, ct,
                connection, transaction, toShip ? null : destination),
            division => HasCorporateHangarDivisionRole(session, division, take: true), token))
        {
            case ShipChanged { Stacks: { } changes } moved:
                SendContainerItemChanges(session, changes);
                if (storageFlag == ItemFlags.HiSlot0)
                    await ReconcileSentryAsync(towerId, token);
                return moved.ItemId;
            case ShipRefused refused:
                throw ShipErrors.Of(refused, _statics);
            default:
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
        }
    }

    private bool IsPosProductionInventory(Item item) =>
        _statics.Type(item.TypeId) is { CategoryId: StarbaseCategoryId, GroupId: SiloGroupId };

    /// <summary>
    /// POS production inventories use their deployed tower association and saved module usage row. A silo is usable only while offline,
    /// matching EveJS validateProductionInventoryAccess; each operation re-reads persisted state so a retained binding cannot keep stale access.
    /// </summary>
    private async Task<bool> ValidatePosProductionInventoryAsync(ClientSession session, Item item, string operation,
        CancellationToken cancellationToken)
    {
        if (!IsPosProductionInventory(item) || _deployed is null || _source is null || session.CharacterId is not { } characterId ||
            _space.SolarSystemOf(session) is not { } systemId || item.LocationId != systemId)
            return false;

        if (await _deployed.GetAsync(item.Id, cancellationToken).ConfigureAwait(false) is not { Kind: StarbaseModuleKind } module ||
            module.SolarSystemId != systemId || module.ActivateAtMs > _nowUnixMs() || module.ControlTowerId <= 0)
            throw MachoErrors.ThrowUserError("STARBASE_INVENTORY_OFFLINE");
        var moduleState = await _deployed.TowerStateAsync(module.DeployableId, cancellationToken).ConfigureAwait(false);
        if (moduleState != TowerOffline)
            throw MachoErrors.ThrowUserError("STARBASE_PRODUCTION_MUST_BE_OFFLINE");
        var towerState = await _deployed.TowerStateAsync(module.ControlTowerId, cancellationToken).ConfigureAwait(false);
        if (await _deployed.GetAsync(module.ControlTowerId, cancellationToken).ConfigureAwait(false) is not { Kind: ControlTowerKind } tower ||
            tower.OwnerId != module.OwnerId || tower.CorporationId != module.CorporationId || tower.SolarSystemId != systemId ||
            tower.ActivateAtMs > _nowUnixMs() || towerState is not (TowerOnline or TowerOffline or TowerOnlining))
            throw MachoErrors.ThrowUserError("STARBASE_INVENTORY_TOWER_UNAVAILABLE");

        await using var connection = await _source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var raw = await _deployed.TowerConfigurationAsync(connection, null, tower.DeployableId, cancellationToken).ConfigureAwait(false);
        var configuration = Normalize(raw is null ? new PosMgrTowerConfiguration() :
            JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());

        if (!await PosModulePermissionAsync(session, tower, configuration, module.DeployableId, operation, characterId, cancellationToken).ConfigureAwait(false))
            return false;

        var maximumDistance = _statics.AttributeId("maxOperationalDistance") is { } distanceAttribute &&
            _statics.Type(item.TypeId) is { } moduleType
                ? moduleType.Attributes.GetValueOrDefault(distanceAttribute, OpenRange)
                : OpenRange;
        if (!double.IsFinite(maximumDistance) || maximumDistance < 0)
            return false;
        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync((ulong)session.SessionId, SimCommands.Measure, [(double)item.Id], cancellationToken).ConfigureAwait(false);
        }
        catch (SimUnavailableException)
        {
            throw Unavailable();
        }
        if (!reply.Accepted || reply.Distance is not { } distance)
            throw MachoErrors.ThrowUserError("CONTAINER_NOT_VISIBLE");
        if (distance > maximumDistance)
            throw MachoErrors.ThrowUserError("STARBASE_INVENTORY_TOO_FAR");
        return true;
    }

    private async Task<bool> ValidatePosSiloDepositAsync(ClientSession session, Item silo, Item item, CancellationToken cancellationToken)
    {
        if (!await ValidatePosProductionInventoryAsync(session, silo, "viewput", cancellationToken).ConfigureAwait(false))
            throw MachoErrors.ThrowUserError("STARBASE_PRODUCTION_ACCESS_DENIED");
        if (_deployed is null || _source is null ||
            await _deployed.GetAsync(silo.Id, cancellationToken).ConfigureAwait(false) is not { Kind: StarbaseModuleKind } module ||
            module.ControlTowerId <= 0)
            return false;
        await using var connection = await _source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var raw = await _deployed.TowerConfigurationAsync(connection, null, module.ControlTowerId, cancellationToken).ConfigureAwait(false);
        var configuration = Normalize(raw is null ? new PosMgrTowerConfiguration() :
            JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson) ?? new PosMgrTowerConfiguration());
        if (configuration.ProvisionTypes.GetValueOrDefault(silo.Id) is not { } provisionType || item.TypeId != provisionType)
            return false;
        await _statics.EnsureTypesAsync([item.TypeId], cancellationToken).ConfigureAwait(false);
        return _statics.Type(item.TypeId) is { } materialType && CanSiloStoreType(silo.TypeId, materialType);
    }

    private async Task<bool> PosModulePermissionAsync(ClientSession session, DeployedRecord tower,
        PosMgrTowerConfiguration configuration, long moduleId, string operation, long characterId, CancellationToken cancellationToken)
    {
        var corporationId = session.GetInt("corpid") ?? session.GetInt("corporationid") ?? 0;
        var roles = session.GetInt("corprole") ?? 0;
        var isCeo = session.Get("isCEO") switch
        {
            PyBool value => value.Value,
            PyInt value => value.Value != 0,
            PyLong value => value.Value != 0,
            _ => false,
        };
        var sameCorporation = corporationId > 0 && corporationId == tower.CorporationId && characterId > 0;
        if (sameCorporation && (isCeo || (roles & (DirectorRole | StarbaseConfigRole)) != 0))
            return true;

        var row = configuration.UsageFlags.FirstOrDefault(candidate => candidate.StructureId == moduleId) ?? new TowerUsage(moduleId);
        var permission = operation switch
        {
            "viewput" => row.ViewPut,
            "viewputtake" => row.ViewPutTake,
            "use" => row.Use,
            _ => 0,
        };
        bool Allowed(int value)
        {
            if (value == 1) return sameCorporation;
            if (value == 2)
            {
                var allianceId = session.GetInt("allianceid") ?? session.GetInt("allianceID") ?? 0;
                return sameCorporation || tower.AllianceId > 0 && allianceId == tower.AllianceId;
            }
            const long caretakerRole = 288_230_376_151_711_744L;
            return value == 3 && sameCorporation && (roles & caretakerRole) != 0;
        }
        return operation == "viewput" ? Allowed(permission) || Allowed(row.ViewPutTake) : Allowed(permission);
    }

    private static bool HasLinkCycle(IReadOnlyDictionary<long, List<long>> graph)
    {
        var visiting = new HashSet<long>();
        var visited = new HashSet<long>();
        bool Visit(long node)
        {
            if (visiting.Contains(node)) return true;
            if (!visited.Add(node)) return false;
            visiting.Add(node);
            if (graph.TryGetValue(node, out var next) && next.Any(Visit)) return true;
            visiting.Remove(node);
            return false;
        }
        return graph.Keys.Any(Visit);
    }

    private static PosMgrTowerConfiguration Normalize(PosMgrTowerConfiguration source) => source with
    {
        Version = 1,
        DeployFlags = DeployFlagNames.ToDictionary(key => key,
            key => ValidPermission(source.DeployFlags.GetValueOrDefault(key)),
            StringComparer.Ordinal),
        UsageFlags = [.. source.UsageFlags.Where(row => row.StructureId > 0)
            .Select(row => row with { ViewPut = ValidPermission(row.ViewPut), ViewPutTake = ValidPermission(row.ViewPutTake), Use = ValidPermission(row.Use) })
            .DistinctBy(row => row.StructureId)],
        ProvisionTypes = source.ProvisionTypes.Where(pair => pair.Key > 0 && pair.Value is > 0).ToDictionary(pair => pair.Key, pair => pair.Value),
        Links = [.. source.Links.Where(link => link.FromItemId > 0 && link.ToItemId > 0 && link.TypeId > 0)
            .DistinctBy(link => (link.FromItemId, link.ToItemId, link.TypeId))],
        Sentry = source.Sentry ?? new SentrySettings(),
        Notifications = source.Notifications ?? new TowerNotifications(),
        Production = source.Production ?? new ProductionCycleState(),
    };

    private static List<TowerUsage> ReadUsageRows(PyValue? value)
    {
        var result = new List<TowerUsage>();
        var rowset = ObjectFields(value);
        var header = WireRead.Items(Find(rowset, "header")).Select(JsSemantics.StringValue).ToArray();
        foreach (var rawRow in WireRead.Items(Find(rowset, "lines")))
        {
            var rowFields = ObjectFields(rawRow);
            var values = WireRead.Items(Find(rowFields, "line"));
            if (values.Count == 0) values = WireRead.Items(rawRow);
            PyValue? Column(string name, int fallback)
            {
                var index = Array.IndexOf(header, name);
                if (index < 0) index = fallback;
                return index < values.Count ? values[index] : null;
            }
            if (!TryInteger(Column("structureID", 0), out var id) || id <= 0 ||
                !TryInteger(Column("viewput", 1), out var viewPut) ||
                !TryInteger(Column("viewputtake", 2), out var viewPutTake) || !TryInteger(Column("use", 3), out var use))
                throw SettingsInvalid();
            if (!IsValidStarbasePermission(viewPut) || !IsValidStarbasePermission(viewPutTake) || !IsValidStarbasePermission(use))
                throw SettingsInvalid();
            result.Add(new TowerUsage(id, (int)viewPut, (int)viewPutTake, (int)use));
        }
        // Some client serializers send just the row list rather than a Rowset object.
        if (result.Count == 0 && value is PyList or PyTuple)
        {
            foreach (var rawRow in WireRead.Items(value))
            {
                var values = WireRead.Items(Find(ObjectFields(rawRow), "line"));
                if (values.Count == 0) values = WireRead.Items(rawRow);
                if (values.Count != 4 || !TryInteger(values[0], out var id) || id <= 0 ||
                    !TryInteger(values[1], out var a) || !IsValidStarbasePermission(a) ||
                    !TryInteger(values[2], out var b) || !IsValidStarbasePermission(b) ||
                    !TryInteger(values[3], out var c) || !IsValidStarbasePermission(c))
                    throw SettingsInvalid();
                result.Add(new TowerUsage(id, (int)a, (int)b, (int)c));
            }
        }
        return result;
    }

    private static PyDict? ObjectFields(PyValue? value) => value switch
    {
        PyObject obj => obj.Args as PyDict,
        PyObjectEx obj => new PyDict([.. obj.Dict]),
        _ => null,
    };

    private static PyValue? Find(PyDict? fields, string name) => fields?.Entries
        .FirstOrDefault(pair => JsSemantics.StringValue(pair.Key) == name).Value;

    private static PyValue? DictValue(PyDict fields, string name) => Find(fields, name);

    private static bool TryInteger(PyValue? value, out long result)
    {
        switch (value)
        {
            case PyInt integer: result = integer.Value; return true;
            case PyLong integer: result = integer.Value; return true;
            case PyReal real when double.IsFinite(real.Value) && real.Value == Math.Truncate(real.Value) && real.Value >= long.MinValue && real.Value <= long.MaxValue:
                result = (long)real.Value; return true;
            case PyBool boolean: result = boolean.Value ? 1 : 0; return true;
            default: result = 0; return false;
        }
    }

    private static bool? OptionalBoolean(PyValue? value) => value switch
    {
        PyNone => null,
        _ when WireRead.TryBoolean(value, out var parsed) => parsed,
        _ => null,
    };

    private static double? OptionalFiniteNumber(PyValue? value) => value switch
    {
        PyNone => null,
        PyReal real when double.IsFinite(real.Value) => real.Value,
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        // anything else (a string, a non-finite real) is not a number: refused, never sent as NaN
        _ => throw SettingsInvalid(),
    };

    private static long ReadPositiveId(PyValue? value) => TryInteger(value, out var id) && id > 0 ? id : 0;
    private static PyValue NumberOrNone(double? value) => value is { } number ? new PyReal(number) : PyNone.Instance;
    private static bool IsValidStarbasePermission(long value) => value is >= 0 and <= 3;
    private static int ValidPermission(int value) => IsValidStarbasePermission(value) ? value : 0;

    private static MachoWrappedException SettingsInvalid() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("The starbase settings contain an invalid value.")));
    private static MachoWrappedException TowerNotFound() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("The control tower could not be found or is not available in this system.")));
    private static NotSupportedException LegacyProductionUnavailable() =>
        new("The legacy POS production provider is unavailable.");
    private static MachoWrappedException ProductionGraphRequired() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("No production links are configured for this control tower. No cycle was run.")));
    private static InvalidOperationException ProductionStaticDataUnavailable() =>
        new("A required POS silo or material value is missing from the SDE.");
    private static MachoWrappedException ProductionStructureInvalid() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("Production links must connect valid structures belonging to this control tower.")));
    private static MachoWrappedException ProductionMustBeOffline() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("Offline this starbase production structure before changing its material type.")));
    private static MachoWrappedException ProductionProvisionInvalid() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("This material cannot be stored in that silo.")));
    private static InvalidOperationException LegacyMoonAuthorityUnavailable() =>
        new("Verified historical POS moon abundance is missing.");
    private static InvalidOperationException LegacyReactionAuthorityUnavailable() =>
        new("Historical POS reaction recipes are missing from the pinned data.");
    private static MachoWrappedException ProductionLinkInvalid() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("Production links must connect valid structures belonging to this control tower.")));
    private static MachoWrappedException ProductionLinkTypeMismatch() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("Both linked silos must be configured for the same material.")));
    private static MachoWrappedException ProductionLinkDuplicate() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("A material may have only one source and one destination at each production connection.")));
    private static MachoWrappedException ProductionLinkCycle() => MachoErrors.ThrowUserError("CustomNotify",
        ("notify", new PyStr("Production links cannot form a circular chain.")));
    private static InvalidOperationException NotAvailable() => new("The POS management provider is missing.");
}
