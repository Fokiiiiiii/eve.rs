using System.Text.Json;
using Eve.Data;
using Eve.Dogma;
using Eve.Events;
using Eve.Inventory;
using Eve.Npc;
using Eve.Scheduler;
using Eve.Services.Ships;
using Eve.Services.Space.Waves;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space.Beacons;

/// <summary>What the activation job of a beacon needs: the beacon.</summary>
public sealed record AnalysisBeaconDue(long DeployableId);

/// <summary>
/// The CONCORD Rogue Analysis Beacon (CRAB) of a pilot in low or null security space: deployed from the hold (EVE.js <c>mobileAnalysisBeaconRuntime</c>), active 20 seconds
/// later, linked by a ship (four minutes), and scanning for 10 minutes (16 for the Carrier) after link completion while its Rogue Drones are dead. The first wave is made then; the scan does not move while a drone lives. A completed scan puts its items in the beacon's hold, accessible to the linking pilot for 120 seconds
/// before the beacon self-destructs into a public wreck. An unfinished beacon leaves when its hour is up, with its drones.
/// <para>
/// Each state change is written in one transaction, then told to the simulation (and the client, through its slim item) after the commit. The simulation keeps the ball;
/// this class keeps the rules, the record and the durable jobs (activation, link end, the scan tick) on the shared scheduler.
/// </para>
/// </summary>
public sealed class AnalysisBeaconDirector
{
    /// <summary>The record kind of a beacon in the deployed-record store (the expiry and restore entries of <see cref="SpaceContainers"/>).</summary>
    public const string Kind = "analysis_beacon";

    public const string ActivateJob = "space.analysis_beacon.activate";
    public const string LinkJob = "space.analysis_beacon.link";
    public const string ScanJob = "space.analysis_beacon.scan";
    public const string RewardWreckJob = "space.analysis_beacon.reward_wreck";
    public const string KillSubscriber = "space.analysis_beacon.kills";
    public const string NpcKilledTopic = "npc.killed";

    /// <summary>The category of a ship (SDE category 6): a beacon links a ship and nothing else.</summary>
    private const int ShipCategory = 6;

    /// <summary>The attribute of a skill requirement is in the static data (<see cref="SpaceContainers"/> reads the same ones for the mobile deployables).</summary>
    private const int RadiusAttribute = 162;

    /// <summary>The Unix time of the FILETIME epoch (1601-01-01) in 100 ns ticks: a FILETIME is the Unix milliseconds times 10,000 plus this.</summary>
    private const long FiletimeEpochTicks = 116_444_736_000_000_000;

    private readonly AnalysisBeaconRules _rules;
    private readonly AnalysisBeaconStore _store;
    private readonly DurableScheduler _scheduler;
    private readonly EventBus _bus;
    private readonly ISimulation _sim;
    private readonly CharacterShips _ships;
    private readonly PgItemStore _items;
    private readonly DogmaStatic _statics;
    private readonly SpaceSessions _space;
    private readonly PgDeployedStore _deployed;
    private readonly PgSpaceItemStore _spaceItems;
    private readonly IDungeonNpcSpawner _spawner;
    private readonly NpcSelector _selector;
    private readonly Func<long> _nowUnixMs;
    private readonly Action<string>? _log;
    private readonly NpgsqlDataSource _source;
    private readonly Func<long, long, CharacterEnergyState>? _initialCharacterEnergy;
    private readonly Action<ClientSession, CharacterEnergyState>? _characterEnergyChanged;
    private readonly SemaphoreSlim _interferenceNotifications = new(1);
    public Action<int, double, long>? InterferenceChanged { get; init; }

    public AnalysisBeaconDirector(
        NpgsqlDataSource source, string schema, AnalysisBeaconRules rules, DurableScheduler scheduler, EventBus bus, ISimulation sim, CharacterShips ships,
        PgItemStore items, DogmaStatic statics, SpaceSessions space, PgDeployedStore deployed, IDungeonNpcSpawner spawner, NpcSelector selector, Func<long> nowUnixMs,
        Action<string>? log = null, Func<long, long, CharacterEnergyState>? initialCharacterEnergy = null,
        Action<ClientSession, CharacterEnergyState>? characterEnergyChanged = null)
    {
        (_source, _rules, _scheduler, _bus, _sim, _ships, _items, _statics, _space, _deployed, _spawner, _selector, _nowUnixMs, _log) =
            (source, rules, scheduler, bus, sim, ships, items, statics, space, deployed, spawner, selector, nowUnixMs, log);
        (_initialCharacterEnergy, _characterEnergyChanged) = (initialCharacterEnergy, characterEnergyChanged);
        _store = new AnalysisBeaconStore(source, schema);
        _spaceItems = new PgSpaceItemStore(source, schema);
    }

    /// <summary>Reads the persisted CEQ state for CharacterEnergyMgr, or null when no CRAB has initialized one.</summary>
    public Task<CharacterEnergyState?> ReadCharacterEnergyStateAsync(
        long characterId, CharacterEnergyState template, CancellationToken cancellationToken = default) =>
        _store.ReadCharacterEnergyAsync(characterId, template, _nowUnixMs(), cancellationToken);

    /// <summary>Creates the beacon tables in the space schema (applied once).</summary>
    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema, CancellationToken cancellationToken = default) =>
        AnalysisBeaconStore.MigrateAsync(source, schema, cancellationToken);

    /// <summary>
    /// Registers the jobs and the kill subscriber, and starts the scan tick (every <see cref="AnalysisBeaconRules.ScanTick"/>). Call it before the event bus starts and
    /// before the space sessions take pilots.
    /// </summary>
    public async Task AttachAsync()
    {
        _scheduler.Register(ActivateJob, (context, token) => ActivateAsync(context.Payload<AnalysisBeaconDue>()!.DeployableId, token));
        _scheduler.Register(LinkJob, (context, token) => LinkCompleteAsync(context.Payload<AnalysisBeaconDue>()!.DeployableId, token));
        _scheduler.Register(RewardWreckJob, (context, token) => CreateRewardWreckAsync(context.Payload<AnalysisBeaconDue>()!.DeployableId, token));
        _scheduler.Register(ScanJob, (_, token) => ScanTickAsync(token));
        _bus.Subscribe(KillSubscriber, [NpcKilledTopic], (context, token) => OnKilledAsync(context, token));
        await _scheduler.EnsureRecurringAsync(ScanJob, "scan", AnalysisBeaconRules.ScanTick);
    }

    // ── deploy ──────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>ship.LaunchFromShip</c> of a CRAB in the hold: refused when the pilot lacks the skill, when the system is not low or null security space, or when the item is not in
    /// the hold; otherwise it goes out of the hold 2,500 m ahead of the ship and is active 20 seconds later. Answers the id of the item in space.
    /// </summary>
    public async Task<long?> LaunchAsync(ClientSession session, long itemId, CancellationToken cancellationToken)
    {
        if (await _items.GetAsync(itemId, cancellationToken) is not { } item)
        {
            return null;
        }
        await _statics.EnsureTypesAsync([item.TypeId], cancellationToken);
        if (_statics.Type(item.TypeId) is not { } type || type.GroupId != AnalysisBeaconRules.Group)
        {
            return null;
        }
        if (session.CharacterId is not { } character || session.GetInt("shipid") is not { } shipId || shipId <= 0)
        {
            throw Unavailable();
        }
        var system = (int)(session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0);
        if (system <= 0 || !_space.IsInSpace(session))
        {
            throw Refuse("A CRAB is dropped from a ship in space.");
        }
        if (item.OwnerId != character || item.LocationId != shipId || item.Flag != CharacterShips.CargoFlag)
        {
            throw Refuse("That item is not in your ship's cargo hold.");
        }
        if (await _ships.MissingSkillAsync(character, type.Attributes, cancellationToken) is { } missing)
        {
            await _statics.EnsureTypesAsync([missing.SkillTypeId], cancellationToken);
            throw Refuse($"{type.Name} deployment requires {_statics.Type(missing.SkillTypeId)?.Name ?? "a skill"} {missing.Level}.");
        }
        if (_space.SecurityOfSystem(system) is not { } security || security >= AnalysisBeaconRules.SecurityCutoff)
        {
            throw Refuse("A CRAB can only be deployed in low or null security space.");
        }
        var radius = type.Attributes.GetValueOrDefault(RadiusAttribute);
        if (radius <= 0)
        {
            throw Refuse("That CRAB has no size in the static data.");
        }
        if (await _space.DropPointAsync(session, AnalysisBeaconRules.DeployDistanceMeters, cancellationToken) is not { } point)
        {
            throw Unavailable();
        }
        var position = new[] { point.X, point.Y, point.Z };
        if (await _space.HasAsteroidWithinDistanceAsync(system, position, 10_000_000, cancellationToken))
        {
            throw Refuse("A CRAB cannot be deployed within 10,000 km of an asteroid.");
        }
        var now = _nowUnixMs();
        var dropped = await _ships.DropDisruptorAsync(character, shipId, itemId, system, cancellationToken)
            ?? throw Refuse("That item is no longer in your ship's cargo hold.");
        var (beacon, changes) = dropped;
        foreach (var change in changes)
        {
            ShipNotifications.SendItemChange(session, change, RowOf);
        }

        var activateAt = now + (long)AnalysisBeaconRules.ActivationDelay.TotalMilliseconds;
        var expiresAt = now + (long)AnalysisBeaconRules.Lifetime.TotalMilliseconds;
        var corporation = (int)(session.GetInt("corpid") ?? 0);
        var alliance = (int)(session.GetInt("allianceid") ?? 0);
        await _deployed.SaveAsync(new DeployedRecord(
            beacon.Id, Kind, system, type.Name, item.TypeId, type.GroupId, position, radius, character, corporation, alliance, shipId, expiresAt, activateAt, 0),
            cancellationToken);
        await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await _store.InsertAsync(connection, transaction, new BeaconRow(
                beacon.Id, item.TypeId, system, character, shipId, now, activateAt, false, 1, 0, 0, 0, 0, null, false, 0), cancellationToken);
            await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(ActivateJob, activateAt)
            {
                Key = $"beacon:{beacon.Id}",
                Payload = new AnalysisBeaconDue(beacon.Id),
                OnDuplicate = OnDuplicate.Replace,
            }, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        _sim.PlaceAnalysisBeacon(new SimPlaceAnalysisBeacon(
            beacon.Id, system, type.Name, item.TypeId, type.GroupId, position, radius, character, corporation, alliance, shipId,
            StateOf(new BeaconRow(beacon.Id, item.TypeId, system, character, shipId, now, activateAt, false, 1, 0, 0, 0, 0, null, false, 0))));
        _scheduler.Wake();
        return beacon.Id;
    }

    // ── activation and the wave ─────────────────────────────────────────────

    /// <summary>
    /// The activation time is over (the durable job): the beacon becomes active and can be linked. Scanning and the first wave start when the four-minute link completes.
    /// </summary>
    public async Task ActivateAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        var record = await _deployed.GetAsync(deployableId, cancellationToken);
        if (record is null || record.Kind != Kind)
        {
            return;
        }
        var now = _nowUnixMs();
        BeaconRow row;
        await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            if (await _store.GetAsync(connection, transaction, deployableId, forUpdate: true, cancellationToken) is not { Active: false, Outcome: null })
            {
                return;
            }
            await _store.ActivateAsync(connection, transaction, deployableId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            row = (await _store.GetAsync(connection, null, deployableId, forUpdate: false, cancellationToken))!;
        }
        _sim.SetAnalysisBeaconState(deployableId, StateOf(row));
    }

    /// <summary>
    /// Makes one wave of a beacon's Rogue Drones: they are rows of the beacon (they block its scan until they die), and the wave is counted in the same transaction. A
    /// wave not made in full fails the scan, with the reason; the drones made are returned so the caller takes them out.
    /// </summary>
    private async Task<(string? Failure, IReadOnlyList<long> Made)> MakeWaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BeaconRow row, BeaconWaveRule wave, CancellationToken cancellationToken)
    {
        var (selection, refusal) = WaveComposition.Resolve(_selector, wave.SpawnPool);
        if (selection is null)
        {
            return ($"the wave's pool could not be used: {refusal}", []);
        }
        var record = await _deployed.GetAsync(row.DeployableId, cancellationToken);
        if (record is null)
        {
            return ("the beacon is no longer deployed", []);
        }
        var result = await _spawner.SpawnAsync(row.SolarSystemId, record.Position, selection, wave.Amount, cancellationToken);
        await _store.AddDronesAsync(connection, transaction, row.DeployableId, result.ShipIds, cancellationToken);
        await _store.SetWavesAsync(connection, transaction, row.DeployableId, row.WavesMade + 1, cancellationToken);
        string? failure = result.Error is not null || result.ShipIds.Count < wave.Amount
            ? $"{result.ShipIds.Count} of {wave.Amount} Rogue Drones were made" + (result.Error is null ? "" : $": {result.Error}")
            : null;
        return (failure, result.ShipIds);
    }

    // ── link ───────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>CallComponentFromClient(itemID, 'linkWithShip', 'InitiateLink' | 'InitiateLinkQuick')</c> (EVE.js: the two are the same link): a ship in the beacon's system
    /// links it when the beacon is active, idle, not linked, and the ship is one its link list names (SDE 300 standard, 946 Carrier). The link runs four minutes, then is
    /// complete. A refusal is logged (the client shows its own reasons from the same state).
    /// </summary>
    public async Task InitiateLinkAsync(ClientSession session, long deployableId, CancellationToken cancellationToken = default)
    {
        if (session.CharacterId is not { } character || session.GetInt("shipid") is not { } shipId || shipId <= 0
            || (session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")) is not { } systemId)
        {
            _log?.Invoke($"the link of beacon {deployableId} was refused: no ship in space for the pilot");
            return;
        }
        var now = _nowUnixMs();
        var refusal = (string?)null;
        BeaconRow? row = null;
        CharacterEnergyState? energyAfter = null;
        await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            row = await _store.GetAsync(connection, transaction, deployableId, forUpdate: true, cancellationToken);
            var ship = await _items.GetAsync(shipId, cancellationToken);
            await _statics.EnsureTypesAsync(ship is null ? Array.Empty<int>() : new[] { ship.TypeId }, cancellationToken);
            if (row is null || row.Outcome is not null || !row.Active)
            {
                refusal = "the beacon is not active";
            }
            else if (row.SolarSystemId != (int)systemId)
            {
                refusal = "the beacon is in another system";
            }
            else if (row.LinkState != 1 || row.LinkedShipId != 0)
            {
                refusal = "the beacon is already linked";
            }
            else if (ship is null || _statics.Type(ship.TypeId) is not { } shipType || shipType.CategoryId != ShipCategory
                     || !await _statics.TypeListNamesAsync(AnalysisBeaconRules.LinkTypeListOf(row.TypeId), ship.TypeId, cancellationToken))
            {
                refusal = "the ship cannot link this beacon";
            }
            else if (!_space.IsInSpace(session))
            {
                refusal = "the ship is not in space";
            }
            else
            {
                var initialEnergy = _initialCharacterEnergy?.Invoke(character, now) ?? CharacterEnergyState.Default(now);
                var resources = await _store.TryConsumeLinkResourcesAsync(
                    connection, transaction, character, row.SolarSystemId, row.TypeId, initialEnergy, now, cancellationToken);
                energyAfter = resources.CharacterEnergy;
                if (!resources.Allowed)
                {
                    refusal = "the character lacks Complex Encryption Qubits or system signal interference is saturated";
                }
                else if (!await _store.StartLinkAsync(connection, transaction, deployableId, shipId, character,
                             now + (long)AnalysisBeaconRules.LinkDuration.TotalMilliseconds, cancellationToken))
                {
                    refusal = "the beacon is already linked";
                }
            }
            if (refusal is null)
            {
                await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(LinkJob, now + (long)AnalysisBeaconRules.LinkDuration.TotalMilliseconds)
                {
                    Key = $"link:{deployableId}",
                    Payload = new AnalysisBeaconDue(deployableId),
                    OnDuplicate = OnDuplicate.Replace,
                }, cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            if (refusal is null)
            {
                row = await _store.GetAsync(connection, null, deployableId, forUpdate: false, cancellationToken);
            }
        }
        if (refusal is not null)
        {
            _log?.Invoke($"the link of beacon {deployableId} by ship {shipId} was refused: {refusal}");
            return;
        }
        try
        {
            if (energyAfter is { } energy)
                _characterEnergyChanged?.Invoke(session, energy);
        }
        catch (Exception error)
        {
            _log?.Invoke($"the character energy notification for beacon {deployableId} failed: {error.Message}");
        }
        _sim.SetAnalysisBeaconState(deployableId, StateOf(row!));
        _scheduler.Wake();
        if (InterferenceChanged is { } notify)
        {
            await _interferenceNotifications.WaitAsync();
            try
            {
                var system = row!.SolarSystemId;
                var state = (await _store.ReadInterferenceAsync(system, CancellationToken.None))[system];
                notify(system, state.Amount, state.UpdatedAtMs);
            }
            catch (Exception error)
            {
                _log?.Invoke($"the interference notification for beacon {deployableId} failed: {error.Message}");
            }
            finally
            {
                _interferenceNotifications.Release();
            }
        }
    }

    /// <summary>The link's time is up (the durable job): scanning begins, the first wave appears, and the linked ship remains restricted for its status tail.</summary>
    public async Task LinkCompleteAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        BeaconRow? row;
        IReadOnlyList<long> made = [];
        string? failure = null;
        var now = _nowUnixMs();
        await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            if (await _store.CompleteLinkAsync(connection, transaction, deployableId, cancellationToken) == 0)
            {
                return;
            }
            row = await _store.GetAsync(connection, transaction, deployableId, forUpdate: false, cancellationToken);
            if (row is { Active: true, Outcome: null })
            {
                (failure, made) = await MakeWaveAsync(connection, transaction, row, _rules.For(row.TypeId)!.Waves[0], cancellationToken);
                await _store.SetScanAsync(connection, transaction, deployableId, 0, now, cancellationToken);
                if (failure is not null)
                {
                    await _store.EndAsync(connection, transaction, deployableId, "failed", failure, cancellationToken);
                }
            }
            await transaction.CommitAsync(cancellationToken);
            row = await _store.GetAsync(connection, null, deployableId, forUpdate: false, cancellationToken);
        }
        if (failure is not null)
        {
            _spawner.Remove(made);
            _log?.Invoke($"the beacon {deployableId} failed as its scan began: {failure}");
        }
        if (row is not null)
        {
            _sim.SetAnalysisBeaconState(deployableId, StateOf(row));
        }
    }

    // ── scan ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The scan tick: for each active beacon that has not ended, the progress moves by the time since it last moved, but not while a drone of it lives. A scan that reaches its
    /// time (10 minutes, 16 for the Carrier) is completed in the same transaction as its items: they enter the beacon's hold once, with the linking pilot's 120-second access window scheduled durably.
    /// </summary>
    public async Task ScanTickAsync(CancellationToken cancellationToken = default)
    {
        var now = _nowUnixMs();
        foreach (var id in await _store.ScanningIdsAsync(now, cancellationToken))
            await AdvanceScanAsync(id, now, cancellationToken);
    }

    private async Task AdvanceScanAsync(long id, long now, CancellationToken cancellationToken)
    {
        BeaconRow row;
        IReadOnlyList<long>? failedDrones = null;
        List<ItemChanged>? changes = null;
        await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            if (await _store.GetAsync(connection, transaction, id, forUpdate: true, cancellationToken) is not
                    { Active: true, LinkState: 3, Outcome: null, ScanUpdatedMs: > 0 } scanning || scanning.ScanUpdatedMs >= now)
                return;
            row = scanning;
            var drones = await _store.DronesAliveAsync(connection, transaction, id, cancellationToken);
            var duration = (long)AnalysisBeaconRules.ScanOf(row.TypeId).TotalMilliseconds;
            var advance = drones == 0 ? now - row.ScanUpdatedMs : 0;
            var progress = Math.Min(duration, row.ScanMs + advance);
            await _store.SetScanAsync(connection, transaction, id, progress, now, cancellationToken);
            // The next wave comes when the scan reaches its progress; its drones block the scan until they are dead.
            var rule = _rules.For(row.TypeId)!;
            if (row.WavesMade < rule.Waves.Count && progress >= rule.Waves[row.WavesMade].AtScanProgress * duration)
            {
                var (failure, made) = await MakeWaveAsync(connection, transaction, row, rule.Waves[row.WavesMade], cancellationToken);
                if (failure is not null)
                {
                    await _store.EndAsync(connection, transaction, id, "failed", failure, cancellationToken);
                    failedDrones = made;
                }
            }
            else if (progress >= duration)
            {
                var rewards = rule.Rewards;
                await _statics.EnsureTypesAsync(rewards.Select(reward => reward.TypeId).ToArray(), cancellationToken);
                changes = new List<ItemChanged>();
                foreach (var reward in rewards)
                {
                    var itemId = await _items.CreateAsync(connection, transaction,
                        new NewItem(reward.TypeId, row.LinkedCharacterId, row.DeployableId, CharacterShips.ContainerFlag, reward.Quantity), cancellationToken);
                    changes.Add(new ItemChanged(new Item(itemId, reward.TypeId, row.LinkedCharacterId, row.DeployableId, CharacterShips.ContainerFlag, reward.Quantity, false, null), 0, 0, reward.Quantity));
                }
                await _store.MarkRewardedAsync(connection, transaction, row.DeployableId, cancellationToken);
                await _items.SetCustomInfoAsync(connection, transaction, row.DeployableId,
                    $"analysis_beacon_loot:{row.LinkedCharacterId}:{now + 120_000}", cancellationToken);
                await _store.EndAsync(connection, transaction, row.DeployableId, "completed", "the scan completed; its cargo is reserved for the linking pilot for 120 seconds", cancellationToken);
                await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(RewardWreckJob, now + 120_000)
                {
                    Key = $"reward-wreck:{row.DeployableId}", Payload = new AnalysisBeaconDue(row.DeployableId), OnDuplicate = OnDuplicate.Replace,
                }, cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        if (failedDrones is not null)
        {
            if (failedDrones.Count > 0)
                _spawner.Remove(failedDrones);
            _log?.Invoke($"the beacon {row.DeployableId} failed in its scan: a wave was not made in full");
            _sim.SetAnalysisBeaconState(row.DeployableId, StateOf(row with { Outcome = "failed" }));
        }
        if (changes is not null)
        {
            _scheduler.Wake();
            if (_space.SessionOfShip(row.LinkedShipId) is { } session)
            {
                foreach (var change in changes)
                    ShipNotifications.SendItemChange(session, change, RowOf);
                try
                {
                    await _sim.ChangeWreckAsync((ulong)session.SessionId, row.DeployableId, isEmpty: false, cancellationToken: cancellationToken);
                }
                catch (SimUnavailableException error)
                {
                    _log?.Invoke($"the scene was not told that CRAB {row.DeployableId} contains its rewards: {error.Message}");
                }
            }
            _sim.SetAnalysisBeaconState(row.DeployableId, StateOf(row with { Outcome = "completed" }));
        }
    }

    /// <summary>After the 120-second linking-pilot window, move the beacon cargo intact into its public wreck.</summary>
    public async Task CreateRewardWreckAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        var deployed = await _deployed.GetAsync(deployableId, cancellationToken);
        if (deployed is null || deployed.Kind != Kind) return;
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await _store.GetAsync(connection, transaction, deployableId, forUpdate: true, cancellationToken);
        if (row is not { Outcome: "completed", Rewarded: true }
            || await _items.LockAndGetAsync(connection, transaction, deployableId, cancellationToken) is not { } beacon)
            return;
        var access = beacon.CustomInfo?.Split(':');
        if (access is not { Length: 3 } || access[0] != "analysis_beacon_loot"
            || !long.TryParse(access[2], out var accessUntil) || _nowUnixMs() < accessUntil)
            return;
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        var contents = await _items.InContainerAsync(connection, transaction, deployableId, cancellationToken);
        var wreckId = await _items.CreateAsync(connection, transaction,
            new NewItem(beacon.TypeId, beacon.OwnerId, deployed.SolarSystemId, CharacterShips.InSpaceFlag, 1, true, CustomInfo: "analysis_beacon_wreck"), cancellationToken);
        foreach (var item in contents)
            await _items.MoveAsync(connection, transaction, item.Id, wreckId, CharacterShips.ContainerFlag, cancellationToken);
        await _items.DeleteAsync(connection, transaction, deployableId, cancellationToken);
        var radius = deployed.Radius;
        await _spaceItems.SaveAsync(connection, transaction, new SpaceItem(wreckId, deployed.SolarSystemId, deployed.Position, [0, 0, 0], radius, 186,
            0, 0, 0, 0, 0, _nowUnixMs() + (long)SpaceContainers.CanLifetime.TotalMilliseconds), cancellationToken);
        await _deployed.RemoveAsync(connection, transaction, deployableId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _sim.RemoveDeployed(deployableId);
        _sim.PlaceWreck(new SimPlaceWreck(SimSceneKey.SolarSystem(deployed.SolarSystemId), wreckId, 186,
            new SimWreckKind(beacon.TypeId, beacon.CustomName ?? "CONCORD Rogue Analysis Beacon", _statics.Type(beacon.TypeId)?.GraphicId ?? 0), deployed.Position, [1, 0, 0], radius,
            deployed.ShipId, new SimCredit(0, 0, 0, 0), contents.Count == 0));
    }

    // ── kills, expiry and restore ───────────────────────────────────────────

    /// <summary>An NPC was destroyed: when it was a drone of a beacon, it is no longer alive (its scan can go on once none is).</summary>
    private async Task OnKilledAsync(EventContext context, CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(context.Event.PayloadJson);
        if (!document.RootElement.TryGetProperty("shipId", out var shipElement) || !shipElement.TryGetInt64(out long shipId))
        {
            return;
        }
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await _store.ForgetDroneAsync(connection, transaction, shipId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// The hour of a beacon is up (the sweep of the deployed records): the scan ends as expired (no items), its drones are taken out, and its item is deleted. A scan already
    /// completed keeps its outcome.
    /// </summary>
    public async Task ExpireAsync(DeployedRecord due)
    {
        var now = _nowUnixMs();
        await using (var connection = await _source.OpenConnectionAsync())
        {
            if (await _store.GetAsync(connection, null, due.DeployableId, forUpdate: false, CancellationToken.None) is { Outcome: "completed", Rewarded: true }
                && await _items.GetAsync(due.DeployableId, CancellationToken.None) is { } beacon)
            {
                var fields = beacon.CustomInfo?.Split(':');
                if (fields is { Length: 3 } && fields[0] == "analysis_beacon_loot"
                    && long.TryParse(fields[2], out var accessUntil))
                {
                    if (now < accessUntil)
                    {
                        await _deployed.SaveAsync(due with { ExpiresAtMs = accessUntil }, CancellationToken.None);
                        return;
                    }
                    await CreateRewardWreckAsync(due.DeployableId);
                    return;
                }
            }
        }
        IReadOnlyList<long> drones;
        await using (var connection = await _source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await _store.EndAsync(connection, transaction, due.DeployableId, "expired", "its hour is up", CancellationToken.None);
            drones = await _store.TakeDronesAsync(connection, transaction, due.DeployableId, CancellationToken.None);
            await transaction.CommitAsync();
        }
        if (drones.Count > 0)
        {
            _spawner.Remove(drones);
        }
        await _sim.RemoveDeployedAsync(due.DeployableId);
        await _ships.DeleteDisruptorAsync(due.DeployableId);
    }

    /// <summary>A ship came into the system: a beacon whose hour is not up is put back in space with the state its row keeps (the drones it made are not re-attached).</summary>
    public async Task RestoreAsync(DeployedRecord record, long now)
    {
        BeaconRow? row;
        await using (var connection = await _source.OpenConnectionAsync())
        {
            row = await _store.GetAsync(connection, null, record.DeployableId, forUpdate: false, CancellationToken.None);
        }
        if (row is null)
        {
            return;
        }
        await _sim.QueueOneWayAsync(new SimPlaceAnalysisBeacon(
            record.DeployableId, record.SolarSystemId, record.Name, record.TypeId, record.GroupId, record.Position, record.Radius, record.OwnerId, record.CorporationId,
            record.AllianceId, record.ShipId, StateOf(row)));
    }

    // ── helpers ────────────────────────────────────────────────────────────

    /// <summary>What the simulation and the client are told of a beacon: its activation, its link, and when it was deployed (FILETIME).</summary>
    public static SimAnalysisBeaconState StateOf(BeaconRow row) => new(
        row.Active,
        row.Active ? 0 : FiletimeOf(row.ActivateAtMs),
        FiletimeOf(row.DeployedMs),
        (int)AnalysisBeaconRules.ActivationDelay.TotalSeconds,
        row.LinkState,
        row.LinkCompleteMs == 0 ? 0 : FiletimeOf(row.LinkCompleteMs),
        row.LinkedShipId);

    /// <summary>A Unix time in milliseconds as a FILETIME (100 ns ticks since 1601); 0 is kept as 0 (none).</summary>
    public static long FiletimeOf(long unixMs) => unixMs <= 0 ? 0 : unixMs * 10_000 + FiletimeEpochTicks;

    private ItemRow RowOf(Item item)
    {
        var type = _statics.Type(item.TypeId);
        return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Singleton ? -1 : item.Quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0);
    }

    private static MachoWrappedException Refuse(string text) => MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(text)));

    private static MachoWrappedException Unavailable() => MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Space is not available right now. Try again in a moment.")));
}
