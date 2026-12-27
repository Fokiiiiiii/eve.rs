using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Npc;
using Eve.Services.Dogma;
using Eve.Services.Space.Effects;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>A drone a pilot asks to launch: the item (a stack in the drone bay, or a drone of its own) and how many of it.</summary>
public readonly record struct DroneRequest(long ItemId, int Quantity);

/// <summary>What the client can ask of the drones of its ship (<c>ship.LaunchDrones</c>, <c>ship.ScoopDrone</c>, the <c>entity</c> service).</summary>
public interface ISpaceDrones
{
    /// <summary>Launches the drones asked for; answers the dictionary the client reads: for each item asked, the ids of the drones that went out and the refusals (as <c>(key, {notify})</c>) of the rest.</summary>
    Task<PyValue> LaunchAsync(ClientSession session, IReadOnlyList<DroneRequest> requests, CancellationToken cancellationToken);

    /// <summary>Gives drones an order (<see cref="SimDroneCommands"/>); answers a dictionary of the drones that refused it, each with why.</summary>
    Task<PyValue> CommandAsync(ClientSession session, byte command, long targetId, IReadOnlyList<long> droneIds, CancellationToken cancellationToken);

    /// <summary>Reconnects the selected nearby abandoned drones owned by the character.</summary>
    Task<PyValue> ReconnectAsync(ClientSession session, IReadOnlyList<long> droneIds, CancellationToken cancellationToken);

    /// <summary>Takes nearby controlled or abandoned drones into the bay (<c>ship.ScoopDrone</c>); returns the drones that could not be scooped.</summary>
    Task<PyValue> ScoopAsync(ClientSession session, IReadOnlyList<long> droneIds, CancellationToken cancellationToken);
}

/// <summary>
/// The drones of the pilots in space, as the host has them: a drone is an item that leaves the drone bay for the solar system when it is launched and goes back when it is scooped, and a ball of
/// the simulation (<c>eve_space::drones</c>) that circles its ship, goes at what the pilot sends it at and shoots it. What the simulation tells of the drones of a session (a drone that was taken
/// in, one that was let go, one that was destroyed) decides what becomes of the item.
/// </summary>
public sealed class SpaceDrones : ISpaceDrones, ISpaceDroneBays, IDisposable
{
    private const int MaxVelocityAttribute = 37;
    private const int FlyRangeAttribute = 416;
    private const int OrbitRangeAttribute = 157;
    private const int CruiseSpeedAttribute = 508;
    private const int EntityAttackRangeAttribute = 247;
    // The current SDE has no Drone Control Unit type; do not synthesize a max-active-drone bonus.
    private const int MaxActiveDronesAttribute = 352;
    private const int DroneControlDistanceAttribute = 458;
    private const double DefaultDroneControlRange = 20_000;
    private const int DroneBandwidthAttribute = 1271;
    private const int DroneBandwidthUsedAttribute = 1272;
    private const int QuantityAttribute = 805;
    private const int MassAttribute = 4;
    private const int VolumeAttribute = 161;
    private const int RadiusAttribute = 162;

    /// <summary>Where a drone circles when its type says nothing of it (the reference's minimum).</summary>
    private const double MinimumOrbitMeters = 500;

    private const double MaximumOrbitMeters = 5_000;

    /// <summary>How long after a drone's item moved the client is sent its row again (the reference's window refresh).</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);
    // The simulation forwards drone launch actions on its whole-second update boundary before the inventory rows.
    internal static readonly TimeSpan LaunchSettle = TimeSpan.FromMilliseconds(1200);

    /// <summary>Where the items of what is gone are told to be (the client's junkyard).</summary>
    private const long Junkyard = 6;

    private const string NotUnderControl = "That drone is not currently under this ship's control.";

    /// <summary>A drone that is out: the item it is, the ship it belongs to and the pilot to tell.</summary>
    private sealed record Launched(
        long ItemId, int TypeId, long CharacterId, long CorporationId, long AllianceId, long WarFactionId,
        long ShipId, int SolarSystemId, ulong Controller, ClientSession Pilot, IReadOnlyDictionary<int, double> Attributes, ModuleCondition Condition,
        Eve.Inventory.Mutation.ItemMutationRecord? Mutation, bool Armed);

    internal IReadOnlyList<SimNpcWeapon>? WeaponsOf(ulong controller, ShipSnapshot snapshot)
    {
        // Add all hulls before evaluating dogma. Adding an item invalidates the world's attribute cache.
        List<(long Id, TypeDef Type)>? hulls = null;
        foreach (var (_, drone) in _launched)
        {
            if (!drone.Armed || drone.Controller != controller || drone.ShipId != snapshot.Ship.Id || drone.CharacterId != snapshot.Character.Id
                || _statics.Type(drone.TypeId) is not { } type) continue;
            var item = new Item(drone.ItemId, drone.TypeId, drone.CharacterId, drone.ShipId, CharacterShips.DroneBayFlag, 1, true, null);
            snapshot.World.Add(ItemDogma.Of(item, drone.CharacterId, drone.ShipId, item.Flag, mutation: drone.Mutation));
            (hulls ??= []).Add((item.Id, type));
        }
        if (hulls is null) return null;
        var weapons = new List<SimNpcWeapon>(hulls.Count);
        foreach (var (id, type) in hulls)
        {
            var flown = type with { Attributes = snapshot.World.Attributes(id) };
            if (NpcArmament.HullWeapon(flown, id, _statics) is { } weapon) weapons.Add(weapon);
        }
        return weapons;
    }

    private sealed class PendingScoop(Launched drone, ClientSession pilot, long characterId, long shipId, int solarSystemId, bool abandoned = false)
    {
        public Launched Drone { get; } = drone;
        public ClientSession Pilot { get; } = pilot;
        public long CharacterId { get; } = characterId;
        public long ShipId { get; } = shipId;
        public int SolarSystemId { get; } = solarSystemId;
        public bool Abandoned { get; } = abandoned;
        public TaskCompletionSource<DroneScoop> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PendingReconnectPrime(Launched drone, ClientSession pilot, long shipId)
    {
        private int _sent;

        public Launched Drone { get; } = drone;
        public ClientSession Pilot { get; } = pilot;
        public long ShipId { get; } = shipId;
        public bool TryMarkSent() => Interlocked.Exchange(ref _sent, 1) == 0;
    }

    private readonly ISimulation _sim;
    private readonly CharacterShips _ships;
    private readonly DogmaStatic _statics;
    private readonly SpaceSessions _space;
    private readonly Func<long> _nowUnixMs;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<long, Launched> _launched = new();
private readonly ConcurrentDictionary<long, Launched> _abandoned = new();
    private readonly ConcurrentDictionary<long, PendingScoop> _pendingScoops = new();
    private readonly ConcurrentDictionary<long, PendingScoop> _returning = new();
    private readonly ConcurrentDictionary<long, byte> _pendingBayItems = new();
    private readonly ConcurrentDictionary<(ulong SessionId, long DroneId), PendingReconnectPrime> _pendingReconnectPrimes = new();
    private CancellationTokenSource _sceneLifetime = new();
    private readonly object _lossRecoveryLock = new();
    private Task _lossRecovery = Task.CompletedTask;
    internal Func<long, long, long, int, IReadOnlyCollection<long>, ModuleCondition?, CancellationToken, Task<DroneScoop>> ReturnToBay { get; set; }
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _scoopLocks = new();
    private readonly ConcurrentDictionary<long, byte> _letGo = new();

    private readonly Func<long, CancellationToken, Task<IReadOnlyDictionary<int, bool>>>? _readSettings;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClientSession, SemaphoreSlim> _settingsLocks = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClientSession, SemaphoreSlim> _controlLocks = new();

    public SpaceDrones(ISimulation sim, CharacterShips ships, DogmaStatic statics, SpaceSessions space, Func<long> nowUnixMs, Action<string>? log = null,
        Func<long, CancellationToken, Task<IReadOnlyDictionary<int, bool>>>? readSettings = null)
    {
        _readSettings = readSettings;
        _sim = sim;
        _ships = ships;
        ReturnToBay = ships.ScoopDroneAsync;
        _statics = statics;
        _space = space;
        _nowUnixMs = nowUnixMs;
        _log = log;
        _space.AttachDrones(this);
        _sim.Received += OnReceived;
        _sim.Lost += OnLost;
    }

public (long CharacterId, int TypeId, int SolarSystemId, long CorporationId, long AllianceId, long WarFactionId)? DamageOwnerOf(long droneId)
    {
        if (droneId <= 0)
            return null;
        if (_launched.TryGetValue(droneId, out var launched))
            return (launched.CharacterId, launched.TypeId, launched.SolarSystemId, launched.CorporationId, launched.AllianceId, launched.WarFactionId);
        if (_abandoned.TryGetValue(droneId, out var abandoned))
            return (abandoned.CharacterId, abandoned.TypeId, abandoned.SolarSystemId, abandoned.CorporationId, abandoned.AllianceId, abandoned.WarFactionId);
        return null;
    }

    /// <summary>Whether a drone row in a bay is still waiting for its simulation ball to be removed.</summary>
    public bool IsScoopPending(long droneId) => _pendingBayItems.ContainsKey(droneId);

    public IReadOnlyList<DroneBayCondition> DamageConditionsOf(
        long characterId, long shipId, ulong controller, IReadOnlyCollection<long> droneIds)
    {
        var requested = droneIds.ToHashSet();
        return [.. _launched.Values
            .Where(drone => requested.Contains(drone.ItemId) && drone.CharacterId == characterId
                && drone.ShipId == shipId && drone.Controller == controller)
            .Select(drone => new DroneBayCondition(
                new Item(drone.ItemId, drone.TypeId, drone.CharacterId, drone.SolarSystemId, CharacterShips.InSpaceFlag, 1, true, null),
                drone.Condition,
                drone.Attributes))];
    }

    public void Dispose()
    {
        _sim.Received -= OnReceived;
        _sim.Lost -= OnLost;
        _space.DetachDrones(this);
        _sceneLifetime.Cancel();
        foreach (var scoop in _pendingScoops.Values)
            scoop.Completion.TrySetCanceled();
        _pendingBayItems.Clear();
    }

    private static PyValue None => PyNone.Instance;

    private static PyValue Dict(IEnumerable<KeyValuePair<PyValue, PyValue>> entries) => new PyDict([.. entries]);

    /// <summary>The answer to an order that is not served: every drone it names refuses it with this text (the client shows each refusal as a message).</summary>
    internal static PyValue RefuseAll(IEnumerable<long> droneIds, string text) => Dict(droneIds.Select(id => new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(id), Refusal(text))));

    private static PyValue Refusal(string text) => Py.Tuple(new PyStr("CustomNotify"), new PyDict([new(new PyStr("notify"), new PyStr(text))]));

    private long FileTimeNow() => Py.FileTimeFromUnixMs(_nowUnixMs());

    private ItemRow RowOf(Item item)
    {
        var type = _statics.Type(item.TypeId);
        return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Singleton ? -1 : item.Quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0);
    }

    /// <summary>The ids a drone order names, as the reference reads them: lists, tuples, sets and the keys of a dictionary, flattened, each once.</summary>
    public static IReadOnlyList<long> IdsOf(PyValue value)
    {
        var ids = new List<long>();
        void Walk(PyValue part, int depth)
        {
            if (depth > 8)
            {
                return;
            }
            switch (part)
            {
                case PyInt number:
                    ids.Add(number.Value);
                    break;
                case PyLong number:
                    ids.Add(number.Value);
                    break;
                case PyList list:
                    list.Items.ToList().ForEach(item => Walk(item, depth + 1));
                    break;
                case PyTuple tuple:
                    tuple.Items.ToList().ForEach(item => Walk(item, depth + 1));
                    break;
                case PyDict dict:
                    dict.Entries.ToList().ForEach(entry => Walk(entry.Key, depth + 1));
                    break;
                case PyObjectEx set:
                    Walk(set.Header, depth + 1);
                    set.List.ToList().ForEach(item => Walk(item, depth + 1));
                    break;
            }
        }
        Walk(value, 0);
        return [.. ids.Where(id => id > 0).Distinct()];
    }

    // ── launching ────────────────────────────────────────────────────────────

    public async Task SyncAggressionAsync(ClientSession session, long characterId, CancellationToken token)
    {
        if (_readSettings is null || _statics.AttributeId("droneIsAgressive") is not { } attribute) return;
        var gate = _settingsLocks.GetValue(session, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            var settings = await _readSettings(characterId, token);
            var enabled = settings.GetValueOrDefault(attribute, _statics.Attribute(attribute)?.DefaultValue != 0);
            await _sim.DroneCommandAsync((ulong)session.SessionId, SimDroneCommands.SetAggression, enabled ? 1 : 0, [], 0, token);
        }
        finally { gate.Release(); }
    }

    private async Task<PyValue> AllocateControlAsync(ClientSession session, Func<Task<PyValue>> allocate, CancellationToken token)
    {
        await WaitForLossRecoveryAsync(token).ConfigureAwait(false);
        var gate = _controlLocks.GetValue(session, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try { return await allocate(); }
        finally { gate.Release(); }
    }

    public Task<PyValue> LaunchAsync(ClientSession session, IReadOnlyList<DroneRequest> requests, CancellationToken cancellationToken) =>
        AllocateControlAsync(session, () => LaunchCoreAsync(session, requests, cancellationToken), cancellationToken);

    private async Task<PyValue> LaunchCoreAsync(ClientSession session, IReadOnlyList<DroneRequest> requests, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId || session.GetInt("shipid") is not { } shipId || _space.SolarSystemOf(session) is not { } system
            || await _ships.LoadAsync(characterId, cancellationToken).ConfigureAwait(false) is not { } snapshot || snapshot.Ship.Id != shipId)
        {
            _log?.Invoke($"drones: session {session.SessionId} launched drones without an active ship in space");
            return Dict([]);
        }
        var controller = (ulong)session.SessionId;
        // the limit is the pilot's (the Drones skill gives it to the character: the client reads it there, DEVIATIONS #12) unless the ship has one of its own
        foreach (var request in requests)
            if (_returning.TryGetValue(request.ItemId, out var returning))
                await returning.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var maxActive = Math.Max(0, (int)Math.Max(snapshot.World.Get(shipId, MaxActiveDronesAttribute), snapshot.World.Get(snapshot.Character.Id, MaxActiveDronesAttribute)));
        var bandwidth = Math.Max(0, snapshot.World.Get(shipId, DroneBandwidthAttribute));
        var alreadyOut = _launched.Values.Where(d => d.Controller == controller).ToList();
        var syncAggression = !alreadyOut.Any(d => d.ShipId == shipId);
        var active = alreadyOut.Count;
        var used = alreadyOut.Sum(d => BandwidthOf(d.Attributes));

        var answer = new List<KeyValuePair<PyValue, PyValue>>();
        var launchedNow = new List<(DroneLaunch Launch, Launched Drone)>();
        foreach (var request in requests)
        {
            var results = new List<PyValue>();
            answer.Add(new(InventoryWire.Id(request.ItemId), new PyList(results)));
            if (await _ships.ItemAsync(request.ItemId, cancellationToken).ConfigureAwait(false) is not { } source || source.OwnerId != characterId || source.LocationId != shipId
                || source.Flag != CharacterShips.DroneBayFlag)
            {
                results.Add(Refusal("That drone is not available in the active ship drone bay."));
                continue;
            }
            await _statics.EnsureTypesAsync([source.TypeId], cancellationToken).ConfigureAwait(false);
            if (_statics.Type(source.TypeId) is not { CategoryId: 18 } type)
            {
                results.Add(Refusal("That drone is not available in the active ship drone bay."));
                continue;
            }
            // a drone flies with the numbers dogma has of it: a mutated one takes its base from its input and its rolls from its own record
            var attributes = await _ships.DroneAttributesAsync(source, cancellationToken).ConfigureAwait(false);
            var stats = type with { Attributes = attributes };
            for (var count = 0; count < Math.Max(1, request.Quantity); count++)
            {
                if (_space.TournamentRestricted?.Invoke(characterId, TournamentRestriction.Drone) == true)
                {
                    results.Add(Refusal("Drone launches are restricted for this tournament match."));
                    break;
                }
                if (maxActive <= 0 || active >= maxActive)
                {
                    results.Add(Refusal("Maximum active drones already in space."));
                    break;
                }
                var load = BandwidthOf(attributes);
                if ((load > 0 && bandwidth <= 0) || used + load > bandwidth)
                {
                    results.Add(Refusal("Not enough drone bandwidth to launch that drone."));
                    break;
                }
                var previewWeapon = NpcArmament.HullWeapon(stats, source.Id, _statics);
                var cycleMs = StaticDogma(stats, "duration");
                var workCapable = cycleMs > 0
                    && (StaticDogma(stats, "miningAmount") > 0 || StaticDogma(stats, "accessDifficultyBonus") > 0);
                if (previewWeapon is null && !workCapable && RemoteOf(stats, attribute => attributes.GetValueOrDefault(attribute, 0)) is null)
                {
                    results.Add(Refusal("That drone has no supported operation profile."));
                    break;
                }
                if (syncAggression)
                {
                    try
                    {
                        await SyncAggressionAsync(session, characterId, cancellationToken);
                        syncAggression = false;
                    }
                    catch (SimUnavailableException error)
                    {
                        _log?.Invoke($"drones: {error.Message}");
                        results.Add(Refusal("Unable to materialize drone in space."));
                        break;
                    }
                }
                var launch = await _ships.LaunchDroneAsync(characterId, shipId, source.Id, system, cancellationToken).ConfigureAwait(false);
                if (launch is null)
                {
                    results.Add(Refusal("The requested drone stack is no longer available."));
                    break;
                }
                var drone = launch.Drone;
                snapshot.World.Add(ItemDogma.Of(drone, characterId, shipId, CharacterShips.DroneBayFlag, mutation: launch.Mutation));
                // what the ship's world does to the drone (its modules' bonuses) is part of the numbers the client and the simulation are given
                var effective = snapshot.World.Attributes(drone.Id);
                var flown = type with { Attributes = effective };
                SendPrime(session, InventoryWire.Id(shipId), drone with { LocationId = shipId, Flag = CharacterShips.DroneBayFlag }, effective);
                var weapon = previewWeapon is null ? null : NpcArmament.HullWeapon(flown, drone.Id, _statics);
                var remote = RemoteOf(flown, attribute => snapshot.World.Get(drone.Id, attribute));
                if (await SpawnAsync(session, snapshot, launch, flown, weapon, remote, cancellationToken).ConfigureAwait(false) is { } failure)
                {
                    // a ship in warp launches no drone: the client's own notice, not the generic one
                    results.Add(failure == "IN_WARP" ? Py.Tuple(new PyStr("ShipInWarp"), new PyDict([])) : Refusal("Unable to materialize drone in space."));
                    await _ships.ScoopDroneAsync(characterId, shipId, drone.Id, system, [], cancellationToken: CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                var entry = new Launched(
                    drone.Id, drone.TypeId, characterId,
                    snapshot.Character.CorporationId, snapshot.Character.AllianceId ?? 0, snapshot.Character.FactionId ?? 0,
                    shipId, system, controller, session, effective,
                    launch.Condition is { } stored ? stored with { ShieldCharge = 1, Incapacitated = false } : ModuleCondition.Mended,
                    launch.Mutation, weapon is not null);
                _launched[drone.Id] = entry;
                launchedNow.Add((launch, entry));
                results.Add(InventoryWire.Id(drone.Id));
                active++;
                used += load;
            }
        }

        foreach (var (launch, drone) in launchedNow)
        {
            var sceneToken = _sceneLifetime.Token;
            Later(() =>
            {
                if (!IsPilotInScene(drone, sceneToken))
                {
                    return;
                }
                foreach (var change in launch.Changes)
                {
                    if (change.After.Id == drone.ItemId && !IsCurrentInSpace(drone, sceneToken))
                    {
                        continue;
                    }
                    ShipNotifications.SendItemChange(drone.Pilot, change, RowOf);
                }
            }, LaunchSettle);
        }
        return Dict(answer);
    }

    /// <summary>Asks the simulation for the drone's ball: null when it came out, else why it did not (the simulation's reason, empty when it was not given).</summary>
    private async Task<string?> SpawnAsync(ClientSession session, ShipSnapshot snapshot, DroneLaunch launched, TypeDef type, SimNpcWeapon? weapon, SimDroneEffect? remote, CancellationToken cancellationToken)
    {
        var drone = launched.Drone;
        var character = snapshot.Character;
        var hull = SimShips.OfType(drone.Id, type);
        var ship = hull with
        {
            OwnerId = character.Id, CorporationId = (int)character.CorporationId, AllianceId = (int)(character.AllianceId ?? 0), WarFactionId = (int)(character.FactionId ?? 0),
            Condition = launched.Condition is { } condition
                ? SimCondition.Full with { Damage = condition.Damage, ArmorDamage = condition.ArmorDamage }
                : SimCondition.Full,
        };
        var maxVelocity = type.Attributes.GetValueOrDefault(MaxVelocityAttribute, 0);
        var cruise = type.Attributes.TryGetValue(CruiseSpeedAttribute, out var speed) ? Math.Max(0, speed) : maxVelocity;
        var fraction = maxVelocity > 0 ? Math.Clamp(cruise / maxVelocity, 0, 1) : 0;
        // how far it can shoot: its type's attack range, at least what its weapon reaches (`resolveDroneCombatSnapshot`)
        var remoteReach = remote?.Action is SimAction.Remote reach ? reach.Optimal : 0;
        var attackRange = Math.Max(type.Attributes.GetValueOrDefault(EntityAttackRangeAttribute, 0), Math.Max(weapon?.OptimalRange ?? 0, remoteReach));
        var mining = MiningProfile.From(snapshot.World, _statics, drone.Id);
        var work = new SimDroneWorkProfile(mining.MiningAmountM3, mining.CycleTimeMs, mining.WasteVolumeMultiplier, mining.WasteProbability, mining.AccessDifficultyBonus);
        var launch = new SimLaunchDrone(SimClient.NextRequestId(), (ulong)session.SessionId, ship, weapon, type.GraphicId, OrbitOf(type), attackRange, fraction, work, remote);
        try
        {
            var reply = await _sim.LaunchDroneAsync(launch, cancellationToken).ConfigureAwait(false);
            if (reply.Session is not null)
            {
                return null;
            }
            _log?.Invoke($"drones: the simulation refused drone {drone.Id}: {reply.Error}");
            return reply.Error ?? string.Empty;
        }
        catch (Exception error) when (error is SimUnavailableException or SimDuplicateRequestException)
        {
            _log?.Invoke($"drones: {error.Message}");
            return string.Empty;
        }
    }

    /// <summary>
    /// The remote effect a drone's type carries: the first of its effects that is a projected effect (the same rows that serve the ship modules), worked out from the drone's own
    /// dogma; null when the type has none.
    /// </summary>
    private SimDroneEffect? RemoteOf(TypeDef type, Func<int, double> value) =>
        type.EffectIds.Select(_statics.Effect).Select(effect => effect is null ? null : ProjectedEffect.ForDrone(effect, value)).FirstOrDefault(remote => remote is not null);

    private double StaticDogma(TypeDef type, string attributeName) =>
        _statics.AttributeId(attributeName) is { } attribute
            ? type.Attributes.GetValueOrDefault(attribute, _statics.Attribute(attribute)?.DefaultValue ?? 0d)
            : 0d;

    /// <summary>How far a drone circles (<c>resolveDroneMovementProfile</c>): its type's fly range, else its orbit range, else the least.</summary>
    internal static double OrbitOf(TypeDef type)
    {
        if (type.Attributes.TryGetValue(FlyRangeAttribute, out var fly))
        {
            return Math.Min(MaximumOrbitMeters, Math.Max(0, fly));
        }
        return type.Attributes.TryGetValue(OrbitRangeAttribute, out var orbit) && orbit > 0 ? Math.Clamp(orbit, MinimumOrbitMeters, MaximumOrbitMeters) : MinimumOrbitMeters;
    }

    private static double BandwidthOf(IReadOnlyDictionary<int, double> attributes) => attributes.GetValueOrDefault(DroneBandwidthUsedAttribute, 0);

    /// <summary>
    /// <c>OnGodmaPrimeItem</c> of a drone: what dogma has of it (its attributes as the ship's world gives them), and the quantity, with the item as it is now. The client needs it before the drone comes into space or is told to
    /// come back; <paramref name="location"/> is where the reference says it is primed (the ship for a drone in the bay, the solar system for one in space).
    /// </summary>
    private void SendPrime(ClientSession session, PyValue location, Item drone, IReadOnlyDictionary<int, double> dogma)
    {
        // what the reference primes is the type's dogma attributes and the quantity: not the mass, volume and radius that the type's own columns give (they are told with the numbers of a whole as the
        // JavaScript marshal writes them: an int when whole, the same for the ones that are reals in the ship's own info)
        var attributes = dogma.Where(a => a.Key is not (MassAttribute or VolumeAttribute or RadiusAttribute)).ToDictionary(a => a.Key, a => a.Value);
        attributes[QuantityAttribute] = 1;
        var fileTime = FileTimeNow();
        session.SendNotification(
            "OnGodmaPrimeItem", "clientID", location,
            Py.KeyVal(
                ("itemID", InventoryWire.Id(drone.Id)),
                ("invItem", InventoryWire.PackedRow(RowOf(drone))),
                ("activeEffects", new PyDict([])),
                ("attributes", new PyDict([.. attributes.OrderBy(a => a.Key).Select(a => new KeyValuePair<PyValue, PyValue>(new PyInt(a.Key), Py.Number(a.Value)))])),
                ("description", new PyStr("drone")),
                ("time", new PyLong(fileTime)),
                ("wallclockTime", new PyLong(fileTime))));
    }

    internal void BeforeDroneStateChange(ClientSession session, SimNotify notify, IReadOnlyList<PyValue> args)
    {
        if (notify.SessionId != (ulong)session.SessionId || notify.Name != "OnDroneStateChange" || args.Count == 0)
        {
            return;
        }

        var droneId = args[0] switch
        {
            PyInt id => id.Value,
            PyLong id => id.Value,
            _ => 0,
        };
        if (_pendingReconnectPrimes.TryGetValue((notify.SessionId, droneId), out var pending))
        {
            PrimeReconnectDrone(pending);
        }
    }

    private void PrimeReconnectDrone(PendingReconnectPrime pending)
    {
        if (!pending.TryMarkSent())
        {
            return;
        }

        var drone = pending.Drone;
        var bayItem = new Item(drone.ItemId, drone.TypeId, drone.CharacterId, pending.ShipId, CharacterShips.DroneBayFlag, 1, true, null);
        SendPrime(pending.Pilot, InventoryWire.Id(pending.ShipId), bayItem, drone.Attributes);
    }

    private void Later(Action action, TimeSpan? delay = null) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(delay ?? Settle).ConfigureAwait(false);
            action();
        }
        catch (Exception error)
        {
            _log?.Invoke($"drones: a notification could not be sent: {error.Message}");
        }
    });

    private bool IsPilotInScene(Launched drone, CancellationToken sceneToken) =>
        !sceneToken.IsCancellationRequested
        && _space.IsInSpace(drone.Pilot)
        && _space.SolarSystemOf(drone.Pilot) == drone.SolarSystemId
        && drone.Pilot.GetInt("shipid") == drone.ShipId;

    private bool IsCurrentInSpace(Launched drone, CancellationToken sceneToken) =>
        IsPilotInScene(drone, sceneToken)
        && _launched.TryGetValue(drone.ItemId, out var current)
        && ReferenceEquals(current, drone)
        && !_returning.ContainsKey(drone.ItemId)
        && !_pendingBayItems.ContainsKey(drone.ItemId)
        && !_letGo.ContainsKey(drone.ItemId);

    private void ScheduleReconnectItemChange(Launched drone)
    {
        var sceneToken = _sceneLifetime.Token;
        Later(() =>
        {
            if (!IsCurrentInSpace(drone, sceneToken))
            {
                return;
            }

            var inSpace = new Item(drone.ItemId, drone.TypeId, drone.CharacterId, drone.SolarSystemId, CharacterShips.InSpaceFlag, 1, true, null);
            ShipNotifications.SendItemChange(drone.Pilot, new ItemChanged(inSpace, drone.ShipId, CharacterShips.DroneBayFlag, 1), RowOf);
        }, LaunchSettle);
    }

    // ── orders ───────────────────────────────────────────────────────────────

    public async Task<PyValue> CommandAsync(ClientSession session, byte command, long targetId, IReadOnlyList<long> droneIds, CancellationToken cancellationToken)
    {
        if (droneIds.Count == 0 || !_space.IsInSpace(session))
        {
            return Dict([]);
        }
        var controller = (ulong)session.SessionId;
        if (command is SimDroneCommands.ReturnHome or SimDroneCommands.ReturnBay)
        {
            // the client is told what the drone is before it is told it is on its way home
            foreach (var id in droneIds)
            {
                if (_launched.TryGetValue(id, out var drone) && drone.Controller == controller)
                {
                    var inSpace = new Item(drone.ItemId, drone.TypeId, drone.CharacterId, drone.SolarSystemId, CharacterShips.InSpaceFlag, 1, true, null);
                    SendPrime(session, new PyInt(drone.SolarSystemId), inSpace, drone.Attributes);
                }
            }
        }
        if (command == SimDroneCommands.Abandon)
        {
            foreach (var id in droneIds.Where(id => _launched.TryGetValue(id, out var drone) && drone.Controller == controller))
            {
                _letGo[id] = 0;
            }
        }
        var controlRange = DefaultDroneControlRange;
        if (session.CharacterId is { } characterId
            && session.GetInt("shipid") is { } shipId
            && await _ships.LoadAsync(characterId, cancellationToken).ConfigureAwait(false) is { } snapshot
            && snapshot.Ship.Id == shipId)
        {
            var range = snapshot.World.Get(characterId, DroneControlDistanceAttribute);
            if (double.IsFinite(range) && range > 0)
            {
                controlRange = range;
            }
        }
        CommandReply reply;
        try
        {
            reply = await _sim.DroneCommandAsync(controller, command, targetId, droneIds, controlRange, cancellationToken).ConfigureAwait(false);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"drones: {error.Message}");
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Space is not available right now. Try again in a moment.")));
        }
        var refused = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var result in reply.Drones.Where(r => r.Reason.Length > 0))
        {
            _letGo.TryRemove(result.DroneId, out _);
            refused.Add(new(InventoryWire.Id(result.DroneId), Refusal(Describe(result.Reason, command))));
        }
        return Dict(refused);
    }

    private static string Describe(string reason, byte command) => reason switch
    {
        "NOT_CONTROLLED" when command == SimDroneCommands.Scoop => "That drone cannot currently be scooped into the drone bay.",
        "NOT_CONTROLLED" => NotUnderControl,
        "NO_PILOT" => "That pilot is not in space.",
        "NO_WRECK" => "No salvageable wreck was found.",
        "NO_TARGET" when command == SimDroneCommands.Engage => "That target cannot be engaged by drones.",
        "OUT_OF_RANGE" when command == SimDroneCommands.Reconnect => "That drone is too far away to reconnect.",
        "OUT_OF_RANGE" when command == SimDroneCommands.Scoop => "Drone is too far away to scoop into the bay.",
        "OUT_OF_RANGE" => "That target is out of drone control range.",
        "NO_OPPONENT" => "The drones found nothing to attack.",
        _ => "The drone cannot do that.",
    };

    public Task<PyValue> ReconnectAsync(ClientSession session, IReadOnlyList<long> droneIds, CancellationToken cancellationToken) =>
        droneIds.Count == 0
            ? Task.FromResult<PyValue>(Dict([]))
            : AllocateControlAsync(session, () => ReconnectCoreAsync(session, droneIds, cancellationToken), cancellationToken);

    private async Task<PyValue> ReconnectCoreAsync(ClientSession session, IReadOnlyList<long> droneIds, CancellationToken cancellationToken)
    {
        if (!_space.IsInSpace(session) || session.CharacterId is not { } characterId || session.GetInt("shipid") is not { } shipId
            || _space.SolarSystemOf(session) is not { } system
            || await _ships.LoadAsync(characterId, cancellationToken).ConfigureAwait(false) is not { } snapshot
            || snapshot.Ship.Id != shipId)
        {
            return Dict([]);
        }

        var controller = (ulong)session.SessionId;
        var maxActive = Math.Max(0, (int)Math.Max(
            snapshot.World.Get(shipId, MaxActiveDronesAttribute),
            snapshot.World.Get(snapshot.Character.Id, MaxActiveDronesAttribute)));
        var controlled = _launched.Values.Where(drone => drone.Controller == controller).ToList();
        var controlSlots = Math.Max(0, maxActive - controlled.Count);

        var bandwidth = Math.Max(0, snapshot.World.Get(shipId, DroneBandwidthAttribute));
        var usedBandwidth = controlled.Sum(drone => BandwidthOf(drone.Attributes));
        var controlRange = snapshot.World.Get(characterId, DroneControlDistanceAttribute);
        if (!double.IsFinite(controlRange) || controlRange <= 0)
            controlRange = DefaultDroneControlRange;

        string? refusal = null;
        var pending = droneIds.Distinct().Where(id =>
            _abandoned.TryGetValue(id, out var drone) && drone.CharacterId == characterId && drone.SolarSystemId == system).ToList();
        var synced = false;
        while (controlSlots > 0 && pending.Count > 0)
        {
            var batch = new List<long>();
            var deferred = new List<long>();
            var reserved = usedBandwidth;
            foreach (var id in pending)
            {
                if (!_abandoned.TryGetValue(id, out var drone) || drone.CharacterId != characterId || drone.SolarSystemId != system) continue;
                var load = BandwidthOf(drone.Attributes);
                if (batch.Count == controlSlots || (load > 0 && reserved + load > bandwidth))
                {
                    deferred.Add(id);
                    continue;
                }
                reserved += load;
                batch.Add(id);
            }
            if (batch.Count == 0)
            {
                pending = deferred;
                break;
            }
            CommandReply reply;
            var announcements = new Dictionary<long, PendingReconnectPrime>();
            foreach (var id in batch)
            {
                if (_abandoned.TryGetValue(id, out var drone))
                {
                    var announcement = new PendingReconnectPrime(drone, session, shipId);
                    announcements[id] = announcement;
                    _pendingReconnectPrimes[(controller, id)] = announcement;
                }
            }
            try
            {
                try
                {
                    if (!synced) await SyncAggressionAsync(session, characterId, cancellationToken);
                    synced = true;
                    reply = await _sim.DroneCommandAsync(controller, SimDroneCommands.Reconnect, 0, batch, controlRange, cancellationToken);
                }
                catch (SimUnavailableException error)
                {
                    _log?.Invoke($"drones: {error.Message}");
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Space is not available right now. Try again in a moment.")));
                }
                foreach (var result in reply.Drones)
                {
                    if (result.Reason.Length == 0 && _abandoned.TryRemove(result.DroneId, out var drone))
                    {
                        var reconnected = drone with { ShipId = shipId, Controller = controller, Pilot = session };
                        _launched[result.DroneId] = reconnected;
                        usedBandwidth += BandwidthOf(drone.Attributes);
                        controlSlots--;
                        if (announcements.TryGetValue(result.DroneId, out var announcement))
                        {
                            PrimeReconnectDrone(announcement);
                        }
                        ScheduleReconnectItemChange(reconnected);
                    }
                    else
                        refusal ??= Describe(result.Reason.Length == 0 ? "NOT_RECONNECTABLE" : result.Reason, SimDroneCommands.Reconnect);
                }
            }
            finally
            {
                foreach (var (id, announcement) in announcements)
                {
                    _pendingReconnectPrimes.TryRemove(new KeyValuePair<(ulong SessionId, long DroneId), PendingReconnectPrime>((controller, id), announcement));
                }
            }
            pending = deferred;
        }
        if (pending.Count > 0)
        {
            refusal ??= controlSlots == 0
                ? "Maximum active drones already in space."
                : "Not enough drone bandwidth to reconnect to those drones.";
        }
        return refusal is null ? Dict([]) : Dict([new(new PyStr("CustomNotify"), new PyDict([new(new PyStr("notify"), new PyStr(refusal))]))]);
    }

    public async Task<PyValue> ScoopAsync(ClientSession session, IReadOnlyList<long> droneIds, CancellationToken cancellationToken)
    {
        await WaitForLossRecoveryAsync(cancellationToken).ConfigureAwait(false);
        if (!_space.IsInSpace(session) || session.CharacterId is not { } characterId || session.GetInt("shipid") is not { } shipId
            || _space.SolarSystemOf(session) is not { } system)
        {
            return RefuseAll(droneIds, "That drone is not in local space.");
        }

        var gate = _scoopLocks.GetOrAdd(characterId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var refused = new List<KeyValuePair<PyValue, PyValue>>();
            var controller = (ulong)session.SessionId;
            foreach (var id in droneIds.Distinct())
            {
                var abandoned = !_launched.TryGetValue(id, out var drone);
                if (drone is not null && (drone.Controller != controller || drone.ShipId != shipId
                    || drone.CharacterId != characterId || _letGo.ContainsKey(id)))
                {
                    refused.Add(new(InventoryWire.Id(id), Refusal(Describe("NOT_CONTROLLED", SimDroneCommands.Scoop))));
                    continue;
                }
                if ((abandoned && !_abandoned.TryGetValue(id, out drone)) || drone is null || drone.SolarSystemId != system)
                {
                    refused.Add(new(InventoryWire.Id(id), Refusal("That drone is not in local space.")));
                    continue;
                }

                var stillOut = _launched.Values.Where(d => d.Controller == controller).Select(d => d.ItemId).ToArray();
                switch (await _ships.CheckAbandonedDroneScoopAsync(characterId, shipId, id, system, stillOut, cancellationToken).ConfigureAwait(false))
                {
                    case DroneBayFull:
                        refused.Add(new(InventoryWire.Id(id), NotEnoughDroneBaySpace()));
                        continue;
                    case not DroneScoopReady:
                        refused.Add(new(InventoryWire.Id(id), Refusal("That drone is not in local space.")));
                        continue;
                }

                var pending = new PendingScoop(drone, session, characterId, shipId, system, abandoned);
                if (!_pendingScoops.TryAdd(id, pending))
                {
                    refused.Add(new(InventoryWire.Id(id), Refusal("That drone is already being scooped.")));
                    continue;
                }

                CommandReply reply;
                try
                {
                    reply = await _sim.DroneCommandAsync(controller, SimDroneCommands.Scoop, shipId, [id], 0, CancellationToken.None).ConfigureAwait(false);
                }
                catch (SimUnavailableException error)
                {
                    _pendingScoops.TryRemove(id, out _);
                    _log?.Invoke($"drones: {error.Message}");
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Space is not available right now. Try again in a moment.")));
                }

                var result = reply.Drones.FirstOrDefault(r => r.DroneId == id);
                if (result is null || result.Reason.Length > 0)
                {
                    _pendingScoops.TryRemove(id, out _);
                    refused.Add(new(InventoryWire.Id(id), Refusal(Describe(result?.Reason ?? "NOT_CONTROLLED", SimDroneCommands.Scoop))));
                    continue;
                }

                DroneScoop outcome;
                try
                {
                    outcome = await pending.Completion.Task.ConfigureAwait(false);
                }
                finally
                {
                    _pendingScoops.TryRemove(new KeyValuePair<long, PendingScoop>(id, pending));
                }
                if (outcome is DroneBayFull)
                {
                    refused.Add(new(InventoryWire.Id(id), NotEnoughDroneBaySpace()));
                }
                else if (outcome is not DroneScooped)
                {
                    refused.Add(new(InventoryWire.Id(id), Refusal("Unable to scoop that drone.")));
                }
            }
            return Dict(refused);
        }
        finally
        {
            gate.Release();
        }
    }

    private static PyValue NotEnoughDroneBaySpace() => Py.Tuple(new PyStr("NotEnoughDroneBaySpace"), new PyDict([]));

    /// <summary>Capacity for the active ship's in-space drone-bay inventory (flag 87).</summary>
    public async Task<CharacterShips.Room?> RoomAsync(ClientSession session, long shipId, int flag, CancellationToken cancellationToken)
    {
        await WaitForLossRecoveryAsync(cancellationToken).ConfigureAwait(false);
        if (flag != CharacterShips.DroneBayFlag || !_space.IsInSpace(session)
            || session.CharacterId is not { } characterId
            || _space.SolarSystemOf(session) is not { } system)
        {
            return null;
        }
        return await _ships.DroneBayRoomInSpaceAsync(characterId, shipId, system, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Routes an in-space drone-bay Add through its live controlling scene object. The simulation owns distance and completion;
    /// its scoop event performs the reserved-capacity transaction and the normal item-change notifications.
    /// </summary>
    public async Task<long?> AddAsync(
        ClientSession session, long itemId, long sourceId, long destinationId, int destinationFlag, long? quantity,
        CancellationToken cancellationToken)
    {
        await WaitForLossRecoveryAsync(cancellationToken).ConfigureAwait(false);
        if (destinationFlag != CharacterShips.DroneBayFlag || quantity is { } requested && requested != 1
            || !_space.IsInSpace(session) || session.CharacterId is not { } characterId
            || _space.SolarSystemOf(session) is not { } system || sourceId != system
            || await _ships.LoadAsync(characterId, cancellationToken).ConfigureAwait(false) is not { } snapshot
            || snapshot.Ship.Id != destinationId || snapshot.Ship.LocationId != system
            || !_launched.TryGetValue(itemId, out var drone)
            || drone.CharacterId != characterId || drone.ShipId != destinationId || drone.SolarSystemId != system
            || drone.Controller != (ulong)session.SessionId || _letGo.ContainsKey(itemId)
            || await _ships.ItemAsync(itemId, cancellationToken).ConfigureAwait(false) is not { } item
            || item.OwnerId != characterId || item.LocationId != system || item.Flag != CharacterShips.InSpaceFlag || !item.Singleton)
        {
            return null;
        }

        var reply = await CommandAsync(session, SimDroneCommands.ReturnBay, destinationId, [itemId], cancellationToken).ConfigureAwait(false);
        return reply is PyDict { Entries.Count: 0 } ? itemId : null;
    }

    // ── what the simulation says ─────────────────────────────────────────────

    private void OnReceived(SimMessage message)
    {
        try
        {
            switch (message)
            {
                case SimDroneScooped scooped when _pendingScoops.TryGetValue(scooped.DroneId, out var pending)
                    && (ulong)pending.Pilot.SessionId == scooped.SessionId:
                    QueueScoop(pending, scooped.Condition, abandoned: pending.Abandoned);
                    break;
                case SimDroneScooped scooped when _launched.TryGetValue(scooped.DroneId, out var taken) && taken.Controller == scooped.SessionId:
                    QueueScoop(new PendingScoop(taken, taken.Pilot, taken.CharacterId, taken.ShipId, taken.SolarSystemId), scooped.Condition, abandoned: false);
                    break;
                case SimDroneReleased released when _launched.TryRemove(released.DroneId, out var gone):
                    _letGo.TryRemove(released.DroneId, out _);
                    _abandoned[released.DroneId] = gone;
                    NotifyLetGo(gone);
                    break;
                case SimDestroyed destroyed when _launched.TryRemove(destroyed.ShipId, out var lost):
                    Run(() => LoseAsync(lost), destroyed.ShipId, "destroyed");
                    break;
                case SimDestroyed destroyed when _abandoned.TryRemove(destroyed.ShipId, out var lost):
                    Run(() => LoseAsync(lost), destroyed.ShipId, "destroyed");
                    break;
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"drones: a message of the simulation could not be handled: {error}");
        }
    }

    private void Run(Func<Task> work, long droneId, string what) => _ = Task.Run(async () =>
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"drones: drone {droneId} {what} could not be dealt with: {error.Message}");
        }
    });

    /// <summary>The simulation lost its scenes: settle every in-space drone item, including rows absent from this process's maps.</summary>
    private void OnLost()
    {
        var tracked = _launched.Values.Concat(_abandoned.Values).DistinctBy(drone => drone.ItemId).ToArray();
        var lifetime = new CancellationTokenSource();
        lock (_lossRecoveryLock)
        {
            Interlocked.Exchange(ref _sceneLifetime, lifetime).Cancel();
            foreach (var scoop in _pendingScoops.Values)
                scoop.Completion.TrySetCanceled();
            _launched.Clear();
            _abandoned.Clear();
            _letGo.Clear();
            _pendingBayItems.Clear();
            _lossRecovery = RecoverLostDronesAsync(tracked, lifetime.Token);
        }
    }

    private Task WaitForLossRecoveryAsync(CancellationToken cancellationToken)
    {
        Task recovery;
        lock (_lossRecoveryLock)
            recovery = _lossRecovery;
        return recovery.WaitAsync(cancellationToken);
    }

    private async Task RecoverLostDronesAsync(IReadOnlyList<Launched> tracked, CancellationToken cancellationToken)
    {
        var delay = 100;
        while (true)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var changes = await _ships.RecoverStrandedDronesAfterSimulationLossAsync(cancellationToken).ConfigureAwait(false);
                var pilots = tracked.GroupBy(drone => drone.CharacterId).ToDictionary(group => group.Key, group => group.First().Pilot);
                foreach (var change in changes)
                {
                    if (pilots.TryGetValue(change.After.OwnerId, out var pilot))
                        NotifyRecoveredDrone(pilot, change);
                }
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                _log?.Invoke($"drones: retrying recovery after simulation loss: {error.Message}");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = Math.Min(delay * 2, 10_000);
            }
        }
    }

    private void NotifyRecoveredDrone(ClientSession pilot, ItemChanged change)
    {
        try
        {
            ShipNotifications.SendItemChange(pilot, change, RowOf);
        }
        catch (Exception error)
        {
            _log?.Invoke($"drones: recovered drone {change.After.Id} could not be announced: {error.Message}");
        }
    }

    /// <summary>Waits for this character's in-flight scoops before a reconnect reads the drone bay.</summary>
    public async Task WaitForPendingScoopsAsync(long characterId, CancellationToken cancellationToken)
    {
        while (true)
        {
            await WaitForLossRecoveryAsync(cancellationToken).ConfigureAwait(false);
            var pending = _returning.Values
                .Where(scoop => scoop.CharacterId == characterId && !scoop.Completion.Task.IsCompleted)
                .Select(scoop => scoop.Completion.Task)
                .ToArray();
            if (pending.Length == 0)
                return;

            try
            {
                await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                _log?.Invoke($"drones: a pending scoop for character {characterId} ended without a stored drone: {error.Message}");
            }
        }
    }

    private void QueueScoop(PendingScoop pending, SimCondition condition, bool abandoned)
    {
        var token = _sceneLifetime.Token;
        if (!pending.Completion.Task.IsCompleted && _returning.TryAdd(pending.Drone.ItemId, pending))
            _ = Task.Run(() => CompleteScoopAsync(pending, condition, abandoned, token));
    }

    private async Task CompleteScoopAsync(PendingScoop pending, SimCondition condition, bool abandoned, CancellationToken token)
    {
        var id = pending.Drone.ItemId;
        var controller = (ulong)pending.Pilot.SessionId;
        // Stowing a drone restores shields and capacitor; armor and hull still need repair.
        var stored = condition.Damage == 0 && condition.ArmorDamage == 0
            ? ModuleCondition.Untouched
            : new ModuleCondition(condition.Damage, condition.ArmorDamage, 1, false);
        var delay = 100;
        try
        {
            DroneScoop outcome;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var stillOut = _launched.Values.Where(d => d.Controller == controller && d.ItemId != id).Select(d => d.ItemId).ToArray();
                    outcome = abandoned
                        ? await _ships.ScoopAbandonedDroneAsync(pending.CharacterId, pending.ShipId, id, pending.SolarSystemId, stillOut, stored, token)
                        : await ReturnToBay(pending.CharacterId, pending.ShipId, id, pending.SolarSystemId, stillOut, stored, token);
                    // Commit may have succeeded before the connection reported a failure.
                    if (outcome is DroneNotThere && await _ships.ItemAsync(id, token) is { } row
                        && row.OwnerId == pending.CharacterId && row.LocationId == pending.ShipId && row.Flag == CharacterShips.DroneBayFlag)
                        outcome = new DroneScooped(new ItemChanged(row, pending.SolarSystemId, CharacterShips.InSpaceFlag, row.Quantity));
                    break;
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    _log?.Invoke($"drones: retrying scoop of {id}: {error.Message}");
                    await Task.Delay(delay, token);
                    delay = Math.Min(delay * 2, 10000);
                }
            }
            if (outcome is DroneScooped)
            {
                (abandoned ? _abandoned : _launched).TryRemove(new KeyValuePair<long, Launched>(id, pending.Drone));
                _pendingBayItems[id] = 0;
            }
            while (true)
            {
                try
                {
                    var finished = await _sim.DroneCommandAsync(
                        controller, SimDroneCommands.FinishScoop, outcome is DroneScooped ? 1 : 0, [id], 0, token).ConfigureAwait(false);
                    var reason = finished.Drones.FirstOrDefault(result => result.DroneId == id)?.Reason;
                    if (reason == "SCOOP_NOT_PENDING" && outcome is not DroneScooped)
                        break;
                    if (reason == "NOT_CONTROLLED")
                    {
                        // A lost scene or a lost acknowledgment cannot undo a committed inventory move.
                        if (outcome is not DroneScooped)
                        {
                            var drone = pending.Drone;
                            var recovered = await _ships.RecoverStrandedDroneAsync(drone.CharacterId, id, drone.SolarSystemId, token);
                            (abandoned ? _abandoned : _launched).TryRemove(new KeyValuePair<long, Launched>(id, drone));
                            if (recovered is not null)
                                NotifyRecoveredDrone(drone.Pilot, recovered);
                        }
                        break;
                    }
                    if (reason != "")
                        throw new SimUnavailableException($"the simulation did not finish the scoop of drone {id}");
                    break;
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    _log?.Invoke($"drones: retrying simulation scoop completion for {id}: {error.Message}");
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    delay = Math.Min(delay * 2, 10_000);
                }
            }
            if (outcome is DroneScooped scooped)
            {
                _pendingBayItems.TryRemove(id, out _);
                try
                {
                    ShipNotifications.SendItemChange(pending.Pilot, scooped.Change, RowOf);
                    await Task.Delay(Settle, token);
                    var settled = scooped.Change with { PreviousLocationId = scooped.Change.After.LocationId, PreviousFlag = scooped.Change.After.Flag };
                    ShipNotifications.SendItemChange(pending.Pilot, settled, RowOf);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    _log?.Invoke($"drones: notifying the pilot of committed scoop {id} failed: {error.Message}");
                }
            }
            pending.Completion.TrySetResult(outcome);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            pending.Completion.TrySetCanceled(token);
        }
        catch (Exception error)
        {
            _log?.Invoke($"drones: drone {id} could not be scooped: {error.Message}");
            pending.Completion.TrySetException(error);
        }
        finally
        {
            if (token.IsCancellationRequested)
                _pendingBayItems.TryRemove(id, out _);
            _returning.TryRemove(new KeyValuePair<long, PendingScoop>(id, pending));
        }
    }

    /// <summary>The reference reports the lost controller through <c>OnDroneStateChange</c>; Michelle derives <c>OnDroneControlLost</c> and the drone window consumes the cleared activity.</summary>
    private static void NotifyLetGo(Launched drone)
    {
        drone.Pilot.SendNotification(
            "OnDroneStateChange", "charid", InventoryWire.Id(drone.ItemId),
            new PyInt(0), new PyInt(0), new PyInt(0), new PyInt(drone.TypeId), new PyInt(0), None);
        drone.Pilot.SendNotification("OnDroneActivityChange", "charid", InventoryWire.Id(drone.ItemId), None, None);
    }

    /// <summary>A drone the simulation destroyed is removed from inventory; a let-go drone stays in space until it is scooped or destroyed.</summary>
    private async Task LoseAsync(Launched drone)
    {
        _letGo.TryRemove(drone.ItemId, out _);
        var delay = 100;
        Item? removed;
        while (true)
        {
            try
            {
                removed = await _ships.RemoveDroneAsync(drone.CharacterId, drone.ItemId).ConfigureAwait(false);
                break;
            }
            catch (Exception error)
            {
                _log?.Invoke($"drones: retrying removal of destroyed drone {drone.ItemId}: {error.Message}");
                await Task.Delay(delay).ConfigureAwait(false);
                delay = Math.Min(delay * 2, 10_000);
            }
        }
        if (removed is null)
            return;
        await _statics.EnsureTypesAsync([removed.TypeId]).ConfigureAwait(false);
        try
        {
            ShipNotifications.SendItemChange(drone.Pilot, new ItemChanged(removed with { LocationId = Junkyard }, removed.LocationId, removed.Flag, removed.Quantity), RowOf);
        }
        catch (Exception error)
        {
            _log?.Invoke($"drones: destroyed drone {drone.ItemId} was removed but its loss could not be announced: {error.Message}");
        }
    }
}
