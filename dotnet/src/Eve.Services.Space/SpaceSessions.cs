using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Eve.Characters;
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
using Eve.Services;
using Eve.Ships;
using Eve.Space;
using Eve.Universe;
using ModuleAttributes = Eve.Services.Space.Effects.ModuleAttributes;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions : IDisposable, ISpaceTargeting, ISpaceModules, ISpaceHealth, ISpaceHulls, ISpaceNpcs, ISpaceDeath, ISpaceRounds, ISpaceProbes, Eve.Services.ICharacterEntryHook
{
    /// <summary>How long a ship that has undocked cannot be hurt (the reference's: 30 seconds).</summary>
    public const long UndockInvulnerabilityTicks = 300_000_000;

    /// <summary>How long a ship that has come through a stargate is cloaked and cannot be hurt (the reference's: 60 seconds).</summary>
    public const long JumpCloakTicks = 600_000_000;

    /// <summary>How long after an undock or a jump the client is told the session change is over (the reference's: 10 seconds).</summary>
    private const long SessionChangeCooldownMs = 10_000;

    /// <summary>The queue of a system the client is told of when its pilot jumps there: how many entries it can hold and how long one is kept.</summary>
    private const int JumpQueueSpace = 1000;
    private const int JumpQueueTimeoutSeconds = 180;
    private const ulong SimUnpilotedSessionBase = 1UL << 61;
    private readonly CancellationTokenSource _restorationStop = new();
    public CancellationToken RestorationStopping => _restorationStop.Token;

    private sealed class Pilot(ClientSession session, long characterId, long shipId, int typeId, int solarSystemId, long invulnerableUntil, long undockedFrom = 0, bool jumpCloak = false)
    {
        public ClientSession Session { get; } = session;

        public long CharacterId { get; } = characterId;

        public long ShipId { get; } = shipId;

        public int TypeId { get; } = typeId;

        public int SolarSystemId { get; set; } = solarSystemId;

        public ConcurrentDictionary<SimJumped, WormholePassage>? WormholePassages;

        /// <summary>The scene the simulator currently owns for this ship; unlike SolarSystemId it includes an Abyssal run and room.</summary>
        public SimSceneKey SimulationScene { get; set; } = SimSceneKey.SolarSystem(solarSystemId);

        /// <summary>The domain content id for an active Abyssal participant; null outside a run.</summary>
        public string? AbyssalContentId { get; set; }
        public long AirBoardingHull { get; set; }
        public bool AirParticipant { get; set; }

        /// <summary>The exact most recent Abyssal scene move, retained for Host receipt retries.</summary>
        public AbyssalMoveReceipt? LastAbyssalMove { get; set; }
        public PublicMoveReceipt? LastPublicMove { get; set; }
        public PendingDockedEntry? LastPublicEntry { get; set; }
        public PublicMoveReceipt? PendingPublicMove { get; set; }
        public int PublicMoveInFlight;

        public Task? StructureControlDeath { get; set; }

        public Func<Task>? RetryStructureControlDeath { get; set; }

        public IReadOnlyList<double>? StructureControlCapsulePosition { get; set; }

        public IReadOnlyList<double>? StructureControlCapsuleDirection { get; set; }

        /// <summary>A FILETIME: until when the ship cannot be hurt, unless a command of its pilot breaks it first.</summary>
        public long InvulnerableUntil { get; } = invulnerableUntil;

        /// <summary>The station the ship undocked from (the reference keeps saying so in the custom info of the ship's item).</summary>
        public long UndockedFrom { get; } = undockedFrom;

        /// <summary>Whether the protection is the cloak of a ship that has come through a stargate (its end is told with one more notification).</summary>
        public bool JumpCloak { get; } = jumpCloak;

        /// <summary>Marks the protection ended; false when it had ended already (each ending is told once).</summary>
        public bool ProtectionEnded;
        public long LinkInterruptions;
        public long LastHackingReachCheckAt;
        public Action? PendingGateArrival;
        public long GateRestrictionDungeon;
        public int PreparedNaturalBeltsSystem;
        public GateJump? PendingGateJump;
        public StructureJumpReservation? PendingStructureJump;
        public bool CynoJumpPending;
        public (Func<CancellationToken, Task<bool>> Check, Func<Task> Refund)? FleetBridgeArrival;
        public (PgJumpSpoolStore Store, JumpSpool Spool)? DriveJump;
        public (PgJumpFatigueStore Store, double Distance)? DriveFatigue;
        public Action? DriveFuelChange;
        public ConduitArrival? ConduitArrival;
        public bool CynoArrival;
        public long TetherDelayUntilMs;
        public long TetherStructureId;
        public long TetherOfferVersion;
        public long TetherPolicyExpiresMs;
        public long TetherPolicyBlockedUntilMs;
        public IReadOnlyList<SimTetherCandidate> TetherAllowedCandidates = [];
        public bool TetherRepairing;
        public bool BallparkBound;
        public bool AwaitingUndockBind;
        public PendingStationTransfer? StationAfterUndock;
        public TetherGeometry? TetherGeometry;
        public SemaphoreSlim TetherPolicyGate { get; } = new(1, 1);
        public int TetherPeriodicRefresh;
        public SemaphoreSlim LogoGate { get; } = new(1, 1);
        public object TetherSync { get; } = new();
        public Task TetherWork { get; set; } = Task.CompletedTask;

        private int _ended;

        /// <summary>Stops the timer that ends the protection when it runs out (set when the timer is; the pilot ends it by hand first when a command breaks the protection).</summary>
        public Action? CancelExpiry { get; set; }

        /// <summary>
        /// The modules whose cycles have not ended, including those stopping at the next boundary. Their state is Active in dogma, so the
        /// numbers the ship is told (its resonances, the hardeners) are those of the effects that run. A new pilot (undock, eject, boarding) starts with none.
        /// </summary>
        public ConcurrentDictionary<long, ItemState> ActiveModules { get; } = new();

        /// <summary>The effects the pilot's modules run, as asked and as the simulation holds them (<see cref="RunningModule"/>): a refresh rebuilds them.</summary>
        public ConcurrentDictionary<long, RunningModule> RunningModules { get; } = new();
        public ConcurrentDictionary<(long ModuleId, int EffectId), ActiveModuleEffect> EffectCycles { get; } = new();
        public volatile IReadOnlyDictionary<long, PyTuple>? GuidanceChargeKeys;
        public object ModuleLifecycleSync { get; } = new();
        public Task IncomingNpcCombatWork = Task.CompletedTask;
        public SemaphoreSlim DogmaRefresh { get; } = new(1, 1);

        /// <summary>The module repairs under way (nanite paste): what each began with. Ended by a stop, or by the pilot leaving the ship (<see cref="CancelRepairsAsync"/>).</summary>
        public ConcurrentDictionary<long, ModuleRepairRecord> Repairs { get; } = new();

        /// <summary>The modules whose overheat the pilot asked for (accepted by the simulation as the request, applied at its next cycle): dogma sees them Overloaded.</summary>
        public ConcurrentDictionary<long, byte> Overheated { get; } = new();

        public ConcurrentDictionary<long, long> ModuleChargeOwners { get; } = new();

        /// <summary>Module IDs activated on a controlled structure; cleared when structure control is released.</summary>
        public ConcurrentDictionary<long, byte> StructureModuleIds { get; } = new();

        public bool End()
        {
            CancelExpiry?.Invoke();
            Interlocked.Increment(ref LinkInterruptions);
            return Interlocked.Exchange(ref _ended, 1) == 0;
        }
    }

    private readonly ISimulation _sim;
    private SpaceDrones? _drones;
    private readonly CharacterShips _ships;
    public DurableScheduler? TimedActions { get; set; }
    private readonly PgSpaceItemStore? _spaceItems;
    /// <summary>The persisted deployables used for force-field password matching.</summary>
    public PgDeployedStore? DeployedRecords { get; set; }
    public Func<long, CancellationToken, Task<bool>>? StructureExistsAsync { get; set; }

    /// <summary>The solar system a deployed structure is in, or null when the host has no such structure.</summary>
    public Func<long, CancellationToken, Task<int?>>? StructureSystemAsync { get; set; }

    /// <summary>The fleet a character is in (its id), or null when it is in none: a command burst reaches the ships of its source's fleet (track C6).</summary>
    public Func<long, CancellationToken, Task<long?>>? FleetIdOfAsync { get; set; }
    public Func<long, long[], CancellationToken, Task<IReadOnlySet<long>>>? FleetMatesAmongAsync { get; set; }

    /// <summary>Whether a command burst's source is contained by an online control-tower force field (the EVE.js activation check).</summary>
    public Func<ClientSession, long, int, CancellationToken, Task<bool>>? CommandBurstSourceInForceFieldAsync { get; set; }

    /// <summary>
    /// The accounts whose guns the host reloads from their holds when the rounds run out (FP-C8): a bot with no client UI, named by the operator (EVE_AUTO_RELOAD_ACCOUNTS).
    /// Any other pilot's gun stops when its rounds are spent, and the client reloads it (<c>shipmodulebutton.py</c>), so the host does not load it twice.
    /// </summary>
    public IReadOnlySet<long> AutoReloadUsers { get; set; } = new HashSet<long>();

    private bool AutoReloadsOf(Pilot pilot) =>
        pilot.Session.UserId is { } user && AutoReloadUsers.Contains(user) && !IsStructureObserver(pilot.Session);

    /// <summary>The timed buffs of the ships in space (the command bursts', track C6). In memory: a restart drops them.</summary>
    public ShipBuffs Buffs { get; } = new();
    private readonly DogmaStatic _statics;
    private readonly StationCatalog _stations;
    private readonly SolarSystemCatalog _systems;
    private readonly Func<long> _nowUnixMs;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<ulong, Pilot> _pilots = new();
    private readonly ConcurrentDictionary<ulong, byte> _warping = new();
    private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _targeting = new();
    private readonly ConcurrentDictionary<ulong, IReadOnlySet<long>> _lockedTargets = new();
    /// <summary>The ship ids whose destruction is being processed (each ship is handled once).</summary>
    private readonly ConcurrentDictionary<long, byte> _dying = new();
    private readonly ConcurrentDictionary<long, byte> _concordDestroyed = new();
    /// <summary>Who waits to hear what became of a ship they had destroyed (<c>/suicide</c>), by ship.</summary>
    private readonly ConcurrentDictionary<long, TaskCompletionSource<SelfDestruct?>> _deaths = new();
    private readonly TimeSpan _protection;
    private readonly TimeSpan _jumpCloak;
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<long, (long FileTime, long ExpiresAtMs)>> _queues = new();
    /// <summary>The rounds the guns of the pilots in space have spent, written in the order the simulation tells them, a lane for each session.</summary>
    private readonly ChargeSpentQueue _charges;

    /// <param name="protection">How long a ship that has just undocked is protected if its pilot does not fly it first (the client is told when it ends); <see cref="Timeout.InfiniteTimeSpan"/> for never.</param>
    /// <param name="jumpCloak">How long a ship that has come through a stargate stays cloaked if its pilot does not fly it first.</param>
    private readonly ConcurrentDictionary<ulong, byte> _safeLogoffs = new();
    private sealed record ShipStarbaseCredential(long CharacterId, long ShipId, byte[] PasswordDigest);
    private readonly ConcurrentDictionary<ulong, ShipStarbaseCredential> _shipStarbaseCredentials = new();

    /// <summary>Caches the piloted ship's force-field credential for this session and applies its matching tower harmonic.</summary>
    public async Task<PyValue> SetShipPasswordAsync(ClientSession session, PyValue? value, CancellationToken cancellationToken)
    {
        // every attempt counts, valid or not, before the password is looked at
        if (session.CharacterId is { } limitedCharacter && limitedCharacter > 0 && !TryTakePasswordAttempt(limitedCharacter, DateTimeOffset.UtcNow))
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Too many starbase password attempts. Try again in a few minutes.")));
        if (value is not PyStr { Value: var password } || password.Length is < 1 or > 50)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("The starbase password cannot exceed 50 characters.")));

        var sessionId = (ulong)session.SessionId;
        var characterId = session.CharacterId;
        var shipId = session.GetInt("shipid");
        if (characterId is not > 0 || shipId is not > 0 || session.GetInt("stationid") is > 0 ||
            !_pilots.TryGetValue(sessionId, out var pilot) || pilot.CharacterId != characterId || pilot.ShipId != shipId ||
            !IsInSpace(session) || SolarSystemOf(session) is not { } systemId ||
            await _ships.LoadAsync(characterId.Value, cancellationToken) is not { } fitting || fitting.Ship.Id != shipId ||
            await PositionOfAsync(session, shipId.Value, cancellationToken) is not { SolarSystemId: var positionSystem } || positionSystem != systemId)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("You must be piloting a ship in space to set its starbase password.")));

        var credential = new ShipStarbaseCredential(characterId.Value, shipId.Value, SHA256.HashData(Encoding.UTF8.GetBytes(password)));
        // the match and its sends hold the system's gate: a tower's saved-password change is sent before them or after them, never between
        return await RunInSystemPasswordGateAsync<PyValue>(systemId, async () =>
        {
            _shipStarbaseCredentials[sessionId] = credential;
            // every control tower of the system is matched and the simulation is told each match: the simulation decides the ship's harmonic from them
            var matches = await MatchShipPasswordAsync(systemId, credential.PasswordDigest, cancellationToken);
            if (AfterShipPasswordMatch is { } hold)
                await hold(cancellationToken);

            if (!_shipStarbaseCredentials.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, credential) ||
                session.GetInt("shipid") != shipId || !_pilots.TryGetValue(sessionId, out pilot) || pilot.ShipId != shipId)
                return PyNone.Instance;
            foreach (var (towerId, matched) in matches)
                _sim.SetShipForceFieldPassword(new SimShipForceFieldPassword(sessionId, towerId, systemId, matched));
            return PyNone.Instance;
        }, cancellationToken);
    }

    /// <summary>How many starbase password attempts a pilot may make in a minute, and the first and longest block once it has made too many.</summary>
    private const int PasswordAttemptsPerMinute = 5;
    private static readonly TimeSpan PasswordAttemptWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PasswordBlockFirst = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PasswordBlockLongest = TimeSpan.FromHours(1);

    private sealed class PasswordAttempts
    {
        public System.Collections.Generic.List<DateTimeOffset> Recent { get; } = [];
        public int Blocks { get; set; }
        public DateTimeOffset BlockedUntil { get; set; }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, PasswordAttempts> _passwordAttempts = new();

    /// <summary>
    /// Takes one attempt at the starbase password for a character, keyed by character id. Five attempts in a minute are allowed; after them the character is
    /// blocked for a minute, and each further trip doubles the block up to an hour. Returns false while the character is blocked.
    /// </summary>
    private bool TryTakePasswordAttempt(long characterId, DateTimeOffset now)
    {
        var attempts = _passwordAttempts.GetOrAdd(characterId, _ => new PasswordAttempts());
        lock (attempts)
        {
            if (attempts.BlockedUntil != default && now - attempts.BlockedUntil >= PasswordBlockLongest)
                attempts.Blocks = 0; // a character quiet for an hour starts its blocks again from the first
            if (now < attempts.BlockedUntil)
                return false;
            attempts.Recent.RemoveAll(at => now - at >= PasswordAttemptWindow);
            if (attempts.Recent.Count < PasswordAttemptsPerMinute)
            {
                attempts.Recent.Add(now);
                return true;
            }
            var block = TimeSpan.FromTicks(Math.Min(PasswordBlockLongest.Ticks, PasswordBlockFirst.Ticks << Math.Min(attempts.Blocks, 16)));
            attempts.Blocks++;
            attempts.BlockedUntil = now + block;
            attempts.Recent.Clear();
            return false;
        }
    }

    /// <summary>Blockers owned by adjacent systems (crime timers, targeting, fleet, drone and movement state).</summary>
    public Func<ShipLifecycleAction, ClientSession, long?, CancellationToken, ValueTask<IReadOnlyList<string>>>? LifecycleBlockers { get; set; }

    public Func<ShipBoarded, CancellationToken, ValueTask>? InvalidateInsuranceForBoarding { get; set; }

    private sealed record EjectedShip(
        long OwnerCharacterId,
        long OwnerCorporationId,
        int ShipTypeId,
        int SolarSystemId,
        ulong? StructureControlSessionId = null,
        long OwnerAllianceId = 0,
        long OwnerWarFactionId = 0,
        bool CombatLogoff = false,
        bool SpawnedHull = false);
    private readonly ConcurrentDictionary<long, EjectedShip> _ejectedShips = new();
    private readonly CombatLogoffLocks _combatLogoffGates = new();

private readonly TransitionRuntime _transitions;

    public SpaceSessions(ISimulation sim, CharacterShips ships, DogmaStatic statics, StationCatalog stations, SolarSystemCatalog systems, Func<long> nowUnixMs, Action<string>? log = null, TimeSpan? protection = null, TimeSpan? jumpCloak = null, Eve.Scheduler.LocalTimers? localTimers = null, PgSpaceItemStore? spaceItems = null)
    {
        _timers = localTimers ?? new LocalTimers(log);
        _transitions = new TransitionRuntime(_timers);
        _ownsTimers = localTimers is null;
        _protection = protection ?? TimeSpan.FromTicks(UndockInvulnerabilityTicks);
        _jumpCloak = jumpCloak ?? TimeSpan.FromTicks(JumpCloakTicks);
        _sim = sim;
        _ships = ships;
        _spaceItems = spaceItems;
        _statics = statics;
        _stations = stations;
        _systems = systems;
        _nowUnixMs = nowUnixMs;
        _log = log;
        _charges = new ChargeSpentQueue((character, module, rounds) => (ChargeWriter ?? ((c, m, r) => _ships.SpendChargeAsync(c, m, r)))(character, module, rounds), log,
            (owner, ship, damage) => HeatWriter?.Invoke(owner, ship, damage) ?? _ships.RecordModuleHeatDamageAsync(owner, ship, damage));
        CrystalWriter = (owner, item, type, damage) => _ships.ApplyWeaponCrystalDamageAsync(owner, item, type, damage);
        _sim.Received += OnReceived;
        _sim.Lost += OnLost;
    }

    private long _adjustRequests;

    public bool IsCurrent(SpentGun gun) =>
        !gun.Session.IsClosed
        && _pilots.TryGetValue((ulong)gun.Session.SessionId, out var pilot)
        && ReferenceEquals(pilot.Session, gun.Session)
        && pilot.CharacterId == gun.CharacterId && pilot.ShipId == gun.ShipId
        && pilot.RunningModules.TryGetValue(gun.ModuleId, out var running)
        && running.Generation == gun.Generation && !running.Stopping && running.Reloads
        && running.ChargeTypeId == gun.ChargeTypeId;

    /// <summary>
    /// Changes the rounds of a gun of the pilot's ship (a load that ended, an unload) in the simulation and runs what follows on the pilot's lane of counts, where the answer came in:
    /// every count of rounds the simulation told before it is written first. A pilot who is not in space has no gun that runs.
    /// </summary>
    public async Task<T> AdjustAsync<T>(ClientSession session, long moduleId, int chargeType, RoundsChange change, Func<GunRounds, Task<T>> afterwards, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot))
        {
            await _charges.FlushAsync(id).ConfigureAwait(false);
            return await afterwards(GunRounds.Idle).ConfigureAwait(false);
        }
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var binding = pilot.RunningModules.GetValueOrDefault(moduleId)?.Crystal;
        var request = new SimAdjustCharge(
            (ulong)Interlocked.Increment(ref _adjustRequests), id, moduleId, chargeType,
            change switch
            {
                RoundsChange.Add add => new SimChargeOp.Add(add.Capacity, add.Available,
                    add.CrystalWear is { } wear ? new SimCrystalWear(wear.VolatilityChance, wear.VolatilityDamage, wear.HitPoints, wear.Damage) : null),
                RoundsChange.Remove remove => new SimChargeOp.Remove(remove.Quantity),
                _ => throw new ArgumentException($"unknown change {change}"),
            });
        // the answer is handled where the simulation's link delivers it, in the order of the counts it told: what follows is queued on the lane from there
        await _sim.AdjustChargeAsync(request, answer => _charges.EnqueueWork(id, async () =>
        {
            try
            {
                var removedWear = answer.RemovedWear is { } wear ? new CrystalWear(wear.VolatilityChance, wear.VolatilityDamage, wear.HitPoints, wear.Damage) : null;
                var result = await afterwards(new GunRounds(answer.Running, answer.Before, answer.After, answer.ChargeTypeId, removedWear)).ConfigureAwait(false);
                if (answer.Running && result is Reloaded reloaded && binding is not null)
                    binding.ItemId = reloaded.ChargeItemId;
                done.SetResult(result);
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        }), cancellationToken).ConfigureAwait(false);
        return await done.Task.ConfigureAwait(false);
    }

    /// <summary>The inventory could not give a gun that runs all the rounds the simulation added to it: the simulation takes them back (nothing waits for it).</summary>
    public void GiveBack(ClientSession session, long moduleId, long rounds)
    {
        var request = new SimAdjustCharge((ulong)Interlocked.Increment(ref _adjustRequests), (ulong)session.SessionId, moduleId, 0, new SimChargeOp.Remove(rounds));
        Background(async () =>
        {
            try
            {
                await _sim.AdjustChargeAsync(request).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _log?.Invoke($"the {rounds} rounds that module {moduleId} of session {session.SessionId} was short of could not be taken back: {error.Message}");
            }
        });
    }

    /// <summary>Where the rounds a gun has spent are written (the ships' store; a test puts its own).</summary>
    internal Func<long, long, long, Task>? ChargeWriter { get; set; }
    internal Func<long, long, int, double, Task> CrystalWriter { get; set; }

    internal Task FlushModuleStateAsync(ClientSession session) => _charges.FlushAllAsync((ulong)session.SessionId);

    internal void EnqueueForTest(ulong session, long characterId, long moduleId, long roundsLeft) => _charges.Enqueue(session, characterId, moduleId, roundsLeft);

    /// <summary>Marks a module of a pilot as running, as an activation the simulation accepted does (the work-cycle host tests need a running module).</summary>
    internal void StartModuleForTest(ulong session, long moduleId) => _pilots[session].ActiveModules[moduleId] = ItemState.Active;

    /// <summary>Adds the authoritative pilot state needed by host tests that exercise an in-space command.</summary>
    internal void EnterPilotForTest(ClientSession session, long characterId, long shipId, int typeId, int solarSystemId) =>
        _pilots[(ulong)session.SessionId] = new Pilot(session, characterId, shipId, typeId, solarSystemId, 0);

    /// <summary>Adds a pilot whose gate-cloak protection is active, for scan visibility tests.</summary>
    internal void EnterJumpCloakedPilotForTest(ClientSession session, long characterId, long shipId, int typeId, int solarSystemId, long expiresAt) =>
        _pilots[(ulong)session.SessionId] = new Pilot(session, characterId, shipId, typeId, solarSystemId, expiresAt, jumpCloak: true);

internal void StartStructureDamageModuleForTest(ulong session, long moduleId, string effectName, SimEffect effect)
    {
        var pilot = _pilots[session];
        pilot.ActiveModules[moduleId] = ItemState.Active;
        pilot.RunningModules[moduleId] = RunningModule.Of(effectName, 0, Math.Max(1, effect.Repeat), null, null, effect);
    }

    /// <summary>A ship has come into the scene of a solar system (an undock, a jump): what lies there that the simulation does not have yet can be put in it.</summary>
    public event Action<int>? SystemEntered;
    public event Action<long, int, int>? StargateTraversed;
    public event Action<long, Gates.EmanationLocks.Lock, bool>? EmanationLockChanged;

    public Action<ClientSession, long, long>? DockedLocationChanged { get; set; }

    public Func<long, long, int, CancellationToken, Task<IReadOnlyList<int>>>? InspectUndockContrabandAsync { get; set; }

    public Func<long, long, int, CancellationToken, Task<ContrabandPenalty?>>? ApplyContrabandPenaltyAsync { get; set; }

    /// <summary>The host put the wreck of a destroyed ship (or the corpse of a pilot) in space.</summary>
    public event Action<SimPlaceWreck, bool>? WreckPlaced;

    // NPC death finishers run on separate tasks; keep synchronous event subscribers serialized.
    private readonly object _npcDestroyedGate = new();
    private readonly ConcurrentDictionary<long, long> _pendingNpcKills = new();

    /// <summary>
    /// An NPC the host spawned was destroyed. Raised on a thread of the host after its wreck and bounty were done, so a handler should be quick (or hand its work on) and must not
    /// throw: what it throws is logged and nothing else.
    /// </summary>
    public event Action<NpcKill>? NpcDestroyed;

    /// <summary>
    /// A pilot's ship (not its capsule) was destroyed in space, raised once the database has the loss (what the ship held is in its wreck or gone) and before the client is told, on a
    /// thread of the host: a handler should be quick (or hand its work on) and must not throw: what it throws is logged and nothing else.
    /// </summary>
    public event Action<ShipLoss>? ShipLost;

    /// <summary>
    /// A pilot's capsule was destroyed in space (a loss of its own, not the ship's), raised once the database has the pod's replacement and before the client is
    /// told, on a thread of the host, with the same rules as <see cref="ShipLost"/>.
    /// </summary>
    public event Action<PodLoss>? PodLost;

    public Sites.SiteExpeditions? Expeditions { get; set; }

    /// <summary>
    /// The domain events bus (set by the host that has one). What happens in space is announced on it as well (<c>npc.killed</c>, <c>ship.lost</c>, <c>bounty.paid</c>) so that
    /// missions, crimewatch and the rest subscribe instead of hooking this class; the C# events above stay for the code that needs a synchronous call.
    /// </summary>
    public EventBus? Events
    {
        get => _transitions.Events;
        set
        {
            if (value is not null && value != _transitions.Events)
            {
                value.Subscribe(NpcDeathSubscriber, [NpcDeathTopic], CompleteNpcDeathAsync, StartAt.Beginning);
                value.Subscribe("space.npc.settle-resident", [ResidentDeathTopic], CompleteResidentDeathAsync, StartAt.Beginning);
                value.Subscribe("space.npc.settle-pochven-wreck", [PochvenWreckDeathTopic], CompletePochvenWreckDeathAsync, StartAt.Beginning);
            }
            _transitions.Events = value;
        }
    }

    public TransitionRuntime Transitions => _transitions;

    /// <summary>Publishes an event on the bus without waiting for it; a failure is logged (the thing it announces has happened already).</summary>
    private void Announce(string topic, object payload, string key)
    {
        if (Events is not { } bus)
        {
            return;
        }
        Background(async () =>
        {
            try
            {
                await bus.PublishAsync(topic, payload, key);
            }
            catch (Exception error)
            {
                _log?.Invoke($"the event {topic} could not be published: {error.Message}");
            }
        });
    }

    private void Raise<T>(Action<T>? handlers, T value, string what)
    {
        foreach (var handler in handlers?.GetInvocationList().Cast<Action<T>>() ?? [])
        {
            try
            {
                handler(value);
            }
            catch (Exception error)
            {
                _log?.Invoke($"a handler of {what} failed: {error.Message}");
            }
        }
    }

    private void PlaceWreck(SimPlaceWreck wreck, bool persisted = false)
    {
        _sim.PlaceWreck(wreck);
        WreckPlaced?.Invoke(wreck, persisted);
    }

    /// <summary>The service registry the bound objects of a session are released from when it leaves a place (set once the registry exists).</summary>
    public ServiceRegistry? Registry { get; set; }

    /// <summary>
    /// The work the space sessions run off the simulation's receive loop (a death, a dock, a jump, a command's answer): it is started as <see cref="Background"/> and kept
    /// until it is done, so <see cref="QuiesceAsync"/> can wait for it and a shutdown does not leave it running after the teardown.
    /// </summary>
    private readonly ConcurrentDictionary<Task, string> _background = new();

    /// <summary>Starts <paramref name="work"/> off the caller; the call site (its line) names it when a wait for it fails.</summary>
    internal void Background(Func<Task> work, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _log?.Invoke($"background work of the space sessions (line {line}) failed: {error.Message}");
            }
        });
        _background[task] = $"line {line}";
        _ = task.ContinueWith(finished => _background.TryRemove(finished, out _), TaskScheduler.Default);
    }

    /// <summary>
    /// Waits until the background work started so far, and what it starts in turn, is done. Bounded: work still running after <paramref name="timeout"/> fails the
    /// wait with the call sites of that work (the production path stays asynchronous; this is for the tests and the shutdown).
    /// </summary>
    public async Task QuiesceAsync(TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            var pending = _background.Where(entry => !entry.Key.IsCompleted).ToArray();
            if (pending.Length == 0)
            {
                return;
            }
            var remaining = deadline - DateTime.UtcNow;
            var all = Task.WhenAll(pending.Select(entry => entry.Key));
            if (remaining <= TimeSpan.Zero || await Task.WhenAny(all, Task.Delay(remaining)) != all)
            {
                throw new TimeoutException($"the background work of the space sessions did not finish: {string.Join(", ", pending.Select(entry => entry.Value))}");
            }
        }
    }

    public void Dispose()
{
    _restorationStop.Cancel();
    StopTetherRefresh();
    if (_ownsTimers) _timers.Dispose();
    _sim.Received -= OnReceived;
    _sim.Lost -= OnLost;
    FlushProjectHits();
    ForgetMutadaptiveSpools();
    // the host stops: the work the sessions started is done first (nothing runs after the teardown), then the rounds that were spent are written
    try
    {
        QuiesceAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    catch (TimeoutException error)
    {
        _log?.Invoke(error.Message);
    }
    if (Interlocked.Exchange(ref _npcDeathRetries, null) is { } retries)
    {
        retries.Cancel();
        retries.Dispose();
    }
    _charges.CloseAllAsync().GetAwaiter().GetResult();
}

    internal void AttachDrones(SpaceDrones drones) => _drones = drones;

    internal void DetachDrones(SpaceDrones drones)
    {
        if (ReferenceEquals(_drones, drones))
        {
            _drones = null;
        }
    }

    private static PyValue None => PyNone.Instance;

    private long FileTimeNow() => Py.FileTimeFromUnixMs(_nowUnixMs());

    /// <summary>Whether the session's ship is in space.</summary>
    public bool IsInSpace(ClientSession session) => !_pendingDockedEntries.ContainsKey((ulong)session.SessionId) && _pilots.TryGetValue((ulong)session.SessionId, out var pilot) && pilot.PendingPublicMove is null;

    /// <summary>Whether this exact live pilot occupies the public scene of the requested system.</summary>
    public bool IsInPublicSystem(ClientSession session, long systemId) =>
        systemId is > 0 and <= int.MaxValue && _pilots.TryGetValue((ulong)session.SessionId, out var pilot) &&
        ReferenceEquals(pilot.Session, session) && session.CharacterId == pilot.CharacterId &&
        session.GetInt("shipid") == pilot.ShipId && pilot.PendingPublicMove is null &&
        pilot.SimulationScene == SimSceneKey.SolarSystem((int)systemId);

    public void RequirePublicMoveSettled(ClientSession session)
    {
        if (_pendingDockedEntries.ContainsKey((ulong)session.SessionId) || (_pilots.TryGetValue((ulong)session.SessionId, out var pilot) && pilot.PendingPublicMove is not null))
            throw Notify("A space relocation is still being resolved.");
    }

    /// <summary>The solar system the session's ship is in, or null when it is not in space.</summary>
    public int? SolarSystemOf(ClientSession session) => !_pendingDockedEntries.ContainsKey((ulong)session.SessionId) && _pilots.TryGetValue((ulong)session.SessionId, out var pilot) && pilot.PendingPublicMove is null ? pilot.SolarSystemId : null;

    public long? ShipIdOf(ClientSession session) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) ? pilot.ShipId : null;

    /// <summary>Primes client ship appearance before the simulation's ballpark update is forwarded.</summary>
    public Action<ClientSession, long>? BeforeShipsVisible { get; set; }

    public async Task<IReadOnlyList<long>> VisibleShipIdsAsync(ClientSession session, CancellationToken cancellationToken)
    {
        var sessionId = (ulong)session.SessionId;
        if (!IsInSpace(session) || !_pilots.TryGetValue(sessionId, out var pilot) ||
            !ReferenceEquals(pilot.Session, session) || pilot.CharacterId != session.CharacterId)
            return [];
        var scene = pilot.SimulationScene;
        var request = new SimGetVisibleShips(NextSpawnRequest(), sessionId, scene, pilot.ShipId);
        var reply = await _sim.GetVisibleShipsAsync(request, cancellationToken);
        return IsInSpace(session) && _pilots.TryGetValue(sessionId, out var current) &&
            ReferenceEquals(current, pilot) && current.SimulationScene == scene && current.CharacterId == session.CharacterId
            ? reply.ShipIds : [];
    }

    public async Task<Func<ClientSession, bool>> GridRecipientsAsync(ClientSession sender, CancellationToken cancellationToken)
    {
        var sessionId = (ulong)sender.SessionId;
        if (!IsInSpace(sender) || !_pilots.TryGetValue(sessionId, out var pilot) ||
            !ReferenceEquals(pilot.Session, sender) || pilot.CharacterId != sender.CharacterId ||
            pilot.ShipId != sender.GetInt("shipid"))
            return static _ => false;
        var scene = pilot.SimulationScene;
        var reply = await _sim.GetVisibleShipsAsync(
            new SimGetVisibleShips(NextSpawnRequest(), sessionId, scene, pilot.ShipId, SameGrid: true), cancellationToken);
        if (!IsInSpace(sender) || !_pilots.TryGetValue(sessionId, out var current) ||
            !ReferenceEquals(current, pilot) || current.SimulationScene != scene ||
            current.CharacterId != sender.CharacterId || current.ShipId != sender.GetInt("shipid"))
            return static _ => false;

        var shipIds = reply.ShipIds.ToHashSet();
        return recipient => IsInSpace(recipient) && _pilots.TryGetValue((ulong)recipient.SessionId, out var recipientPilot) &&
            ReferenceEquals(recipientPilot.Session, recipient) && recipientPilot.CharacterId == recipient.CharacterId &&
            recipientPilot.SimulationScene == scene && recipientPilot.ShipId == recipient.GetInt("shipid") &&
            shipIds.Contains(recipientPilot.ShipId);
    }

    /// <summary>The type of the ship the session flies in space, or null when it is not in space.</summary>
    public int? ShipTypeIdOf(ClientSession session) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) ? pilot.TypeId : null;

    // A short warp or a departure and re-entry between distance samples also breaks a link.
    public Func<bool>? TrackShipLink(ClientSession session, long shipId, int system)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot) || pilot.ShipId != shipId || !ReferenceEquals(pilot.Session, session))
            return null;
        var generation = Interlocked.Read(ref pilot.LinkInterruptions);
        return () => !session.IsClosed && session.CharacterId == pilot.CharacterId && session.GetInt("shipid") == shipId
            && _sim.IsConnected && SolarSystemOf(session) == system && !IsInAbyssalRun(session) && !IsWarping(session)
            && !IsTethered(session) && !IsCloaked(session) && !_dying.ContainsKey(shipId) && !_deaths.ContainsKey(shipId)
            && _pilots.TryGetValue(id, out var current) && ReferenceEquals(current, pilot)
            && Interlocked.Read(ref pilot.LinkInterruptions) == generation;
    }

    public bool IsWarping(ClientSession session) => _warping.ContainsKey((ulong)session.SessionId);

    public bool IsSessionChanging(ClientSession session) => _transitions.SessionChangeActive((ulong)session.SessionId);

    public bool IsInvulnerable(ClientSession session) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) && ReferenceEquals(pilot.Session, session) &&
        !pilot.ProtectionEnded && pilot.InvulnerableUntil > FileTimeNow();

    public bool IsCloaked(ClientSession session) =>
        _pilots.TryGetValue((ulong)session.SessionId, out var pilot) && ReferenceEquals(pilot.Session, session) &&
        IsCloaked(pilot, FileTimeNow());

    /// <summary>The ships whose current Host-owned cloak state hides them from scans, sampled at one instant for a scan response.</summary>
    internal IReadOnlySet<long> CloakedShipIds()
    {
        var now = FileTimeNow();
        return _pilots.Values.Where(pilot => IsCloaked(pilot, now)).Select(pilot => pilot.ShipId).ToHashSet();
    }

    internal IEnumerable<long> MaintenanceBayShipsInScene(ClientSession session, int capacityAttribute)
    {
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
            yield break;

        var scene = pilot.SimulationScene;
        foreach (var candidate in _pilots.Values)
        {
            if (candidate.SimulationScene == scene && _statics.Type(candidate.TypeId) is { CategoryId: 6 } type
                && type.Attributes.GetValueOrDefault(capacityAttribute) > 0)
                yield return candidate.ShipId;
        }
    }

    private static bool IsCloaked(Pilot pilot, long now) =>
        (!pilot.ProtectionEnded && pilot.JumpCloak && pilot.InvulnerableUntil > now) ||
        pilot.RunningModules.Values.Any(module => Effects.CloakingEffect.IsCloakingEffect(module.EffectName));

    public bool IsModuleActive(ClientSession session, long moduleId) =>
        moduleId > 0 && _pilots.TryGetValue((ulong)session.SessionId, out var pilot) && pilot.ActiveModules.ContainsKey(moduleId);

    internal long? EntosisCycleDurationMs(ulong sessionId, long shipId, long moduleId) =>
        _pilots.TryGetValue(sessionId, out var pilot) && pilot.ShipId == shipId
        && pilot.RunningModules.TryGetValue(moduleId, out var running)
        && running.EffectName == Effects.EntosisLinkEffect.Name && running.DurationMs > 0
            ? checked((long)Math.Ceiling(running.DurationMs))
            : null;

    public ClientSession? ClientSessionOf(ulong sessionId) =>
        _pilots.TryGetValue(sessionId, out var pilot) ? pilot.Session : null;

    /// <summary>The scanner probes of the ships in space (set by the composition root). A launch or a recall is refused as not wired while there are none.</summary>
    public SpaceProbes? Probes { get; set; }

    /// <summary>The unanchoring of a player control tower by its corporation (posMgr.UnanchorStructure); the host's space composition sets it.</summary>
    public Func<ClientSession, long, CancellationToken, Task>? ControlTowerUnanchor { get; set; }

    /// <summary>The anchoring of a player control tower through posMgr.AnchorStructure; set by the space composition.</summary>
    public Func<ClientSession, long, IReadOnlyList<double>, CancellationToken, Task>? ControlTowerAnchor { get; set; }

    /// <summary>The legacy POS tower's explicit online/offline dogma effect; unrelated fitted-module effects return null to the normal module path.</summary>
    public Func<ClientSession, long, bool, CancellationToken, Task<ModuleResult?>>? ControlTowerModuleOperation { get; set; }

    /// <summary>The posMgr calls whose state owner is the deployed control-tower module.</summary>
    public Func<ServiceCall, ValueTask<PyValue>>? PosMgrControlTowerOperation { get; set; }
    /// <summary>Releases the POS battery control grants a pilot holds when that pilot leaves (set by the space composition).</summary>
    public Func<long, CancellationToken, Task>? ReleaseBatteryControl { get; set; }

    /// <summary>The probe scan of the probes in space (set by the composition root): the scanMgr requests answer through it.</summary>
    public SpaceProbeScans? ProbeScans { get; set; }

    /// <summary>The destinations the pilot has resolved to 100 percent and may still warp to.</summary>
    public Scanning.ProbeScanWarpAuthority WarpAuthority { get; } = new();

    /// <summary>The directional scan (set by the composition root): the scanMgr's ConeScan answers through it.</summary>
    public Scanning.SpaceDirectionalScans? DirectionalScans { get; set; }

    /// <summary>The stargate rules of the client data and the SDE (set by the composition root): the ship lists of the gates, the tolls and the destinations.</summary>
    public Gates.GateRules? GateRules { get; set; }

    /// <summary>A pilot's own standing with the Triglavian Collective, without skills.</summary>
    public Func<long, CancellationToken, Task<double>>? TriglavianStandingOf { get; set; }

    /// <summary>Prepares a public solar-system scene before a ship enters it (the Host uses this for persisted structures such as an ESS).</summary>
    public Func<int, CancellationToken, Task>? PrepareSolarSystemForEntryAsync { get; set; }

    private async Task PrepareSolarSystemAsync(int solarSystemId, CancellationToken cancellationToken)
    {
        if (PrepareSolarSystemForEntryAsync is { } prepare)
            await prepare(solarSystemId, cancellationToken);
        await PlaceWormholeEndsAsync(solarSystemId, cancellationToken);
    }

    /// <summary>Charges a gate toll to a character's wallet (set by the composition root): false when the wallet cannot pay.</summary>
    public Func<long, decimal, string, CancellationToken, Task<bool>>? ChargeGateToll { get; set; }

    public Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, string, CancellationToken, Task<bool>>? SettleGateToll { get; set; }

    /// <summary>Refunds a gate toll whose jump the simulation did not take (set by the composition root).</summary>
    public Func<long, decimal, string, CancellationToken, Task>? RefundGateToll { get; set; }

    /// <summary>The active emanation locks, restored from their expiry jobs at character selection.</summary>
    private readonly Gates.EmanationLocks _emanationLocks = new();

    public void RegisterEmanationExpiry(DurableScheduler scheduler) =>
        _emanationLocks.Register(scheduler, (characterId, gateLock) => EmanationLockChanged?.Invoke(characterId, gateLock, false));

    /// <summary>Whether the session's system allows scanning (the client's disallowScanning flag is not set; no system is false for nothing).</summary>
    public bool ScanningAllowedFor(ClientSession session) =>
        SolarSystemOf(session) is not int system || _systems.Get(system) is not { DisallowScanning: true };

    public Task LaunchAsync(ClientSession session, long moduleId, int count, CancellationToken cancellationToken)
    {
        // the client's disallowScanning flag: its probe window closes in such a system and it names no refusal, so the wording is ours
        if (!ScanningAllowedFor(session))
        {
            throw Notify("Scanner probes cannot be launched in this system.");
        }
        return (Probes ?? throw new InvalidOperationException("The scanner probe provider is missing.")).LaunchAsync(session, moduleId, count, cancellationToken);
    }

    public Task RecallAsync(ClientSession session, long probeId, CancellationToken cancellationToken) =>
        (Probes ?? throw new InvalidOperationException("The scanner probe provider is missing.")).RecallAsync(session, probeId, cancellationToken);

    /// <summary>The session of the pilot whose ship is <paramref name="shipId"/> and is in space, or null (a ship a scanner reads the capacitor of).</summary>
    public ClientSession? SessionOfShip(long shipId) =>
        _pilots.Values.FirstOrDefault(pilot => pilot.ShipId == shipId)?.Session;

    internal int? ProbeControlSystemOf(ClientSession session) =>
        !session.IsClosed && _pilots.TryGetValue((ulong)session.SessionId, out var pilot) &&
        ReferenceEquals(pilot.Session, session) && session.CharacterId == pilot.CharacterId &&
        session.GetInt("stationid") is null && session.GetInt("structureid") is null &&
        session.GetInt("shipid") == pilot.ShipId &&
        (pilot.SimulationScene.InstanceId > 0 || session.GetInt("solarsystemid") == pilot.SolarSystemId) &&
        pilot.TypeId != CharacterShips.CapsuleTypeId && _statics.Type(pilot.TypeId)?.GroupId != CapsuleGroup
            ? SolarSystemOf(session) : null;

    internal ClientSession? ProbeSessionOf(long characterId, int system) =>
        _pilots.Values.FirstOrDefault(pilot => pilot.CharacterId == characterId && pilot.SolarSystemId == system &&
            ProbeControlSystemOf(pilot.Session) == system)?.Session;

    // The client clears its probe tracker on a session change. Replay only after the new pilot and session are published.
    private async Task ReplayProbesAsync(ClientSession session)
    {
        if (Probes is not { } probes)
            return;
        try
        {
            await probes.ReconnectAsync(session, CancellationToken.None);
        }
        catch (Exception error)
        {
            _log?.Invoke($"probe replay for session {session.SessionId} failed: {error.Message}");
        }
    }

    public double? SecurityOfSystem(int solarSystemId) => _systems.Get(solarSystemId)?.Security;

    internal IReadOnlyList<SolarSystemBelt> BeltsOfSystem(int solarSystemId) => _systems.Get(solarSystemId)?.Belts ?? [];

    internal Func<int, CancellationToken, Task>? PrepareBeltsForBindAsync { get; set; }

    /// <summary>The region of a solar system (for the Pochven and wormhole rules), or null when the system is not known.</summary>
    public int? RegionOfSystem(int solarSystemId) => _systems.Get(solarSystemId)?.RegionId;

    private static MachoWrappedException Notify(string text) => MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(text)));

    private static MachoWrappedException MovementRefused(PolicyDecision decision, string action) =>
        Notify(decision.BlockReason switch
        {
            PolicyBlockReason.WeaponsTimer => $"You cannot {action} while your weapons timer is active.",
            PolicyBlockReason.CriminalTimer => $"You cannot {action} while your criminal timer is active in high-security space.",
            PolicyBlockReason.SessionChangeTimer => $"You cannot {action} while your session change timer is active.",
            _ => $"You cannot {action} at this time.",
        });

    // ── character entry ─────────────────────────────────────────────────────

    /// <summary>Projects the character selection location without moving the ship or consuming its saved space state.</summary>
    public async ValueTask<(long? Station, int System, int Constellation, int Region)> ReadSelectionLocationAsync(
        ClientSession session, Character character, Item? ship, CancellationToken cancellationToken)
    {
        if (ship is not null && IsStoredInPublicSpace(character, ship))
        {
            if ((await ReadPublicSpaceRestoreAsync(session, character, ship, cancellationToken)).CanRestore ||
                await ReadAbyssalReconnectAsync(session, character.Id, ship, cancellationToken) is not null)
                return (null, character.SolarSystemId, character.ConstellationId, character.RegionId);
            if (PlaceOfStation(character.StationId) is { } station)
                return (character.StationId, station.SolarSystemId, station.ConstellationId, station.RegionId);
            if (PlaceOfStation(character.HomeStationId) is { } home)
                return (character.HomeStationId, home.SolarSystemId, home.ConstellationId, home.RegionId);
        }
        return (character.StructureId ?? character.StationId, character.SolarSystemId, character.ConstellationId, character.RegionId);
    }

    /// <summary>Builds the selected character's session location and ship state, including any deferred restore.</summary>
    public async ValueTask<IReadOnlyList<(string Name, PyValue Value)>> GetSessionAttributesAsync(
        ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        var (snapshot, gate) = await LockSelectedShipForRestoreAsync(characterId, cancellationToken).ConfigureAwait(false);
        using var restoreGate = gate;
        if (snapshot is null)
            return [];

        var character = snapshot.Character;
        if (TimedActions is { } scheduler)
            await _emanationLocks.RestoreAsync(scheduler, characterId, character.SolarSystemId, cancellationToken, _log);
        var ship = snapshot.Ship;
        var type = _statics.Type(ship.TypeId);
        List<(string Name, PyValue Value)> attributes =
        [
            ("shipTypeID", new PyInt(ship.TypeId)),
            ("shipName", new PyStr(ship.CustomName ?? type?.Name ?? "Ship")),
            ("shipid", new PyLong(ship.Id)),
        ];

        if (IsStoredInPublicSpace(character, ship))
        {
            if (await ReadAbyssalReconnectAsync(session, characterId, ship, cancellationToken).ConfigureAwait(false) is { } reconnect)
            {
                if (!reconnect.Scene.IsValid || reconnect.Scene.InstanceId <= 0)
                    throw new InvalidDataException("The Abyssal reconnect returned an invalid scene key.");
                var system = _systems.Get(reconnect.Scene.LocationId)
                    ?? throw new InvalidDataException($"Abyssal reconnect system {reconnect.Scene.LocationId} is absent from the location catalog.");
                attributes.AddRange([
                    ("stationid", None),
                    ("stationid2", None),
                    ("structureid", None),
                ]);
                attributes.AddRange(AbyssalSessionLocationAttributes(reconnect.Scene, system));
                return attributes;
            }

            var restore = await ReadPublicSpaceRestoreAsync(session, character, ship, cancellationToken, settleCombatLogoff: true);
            if (restore.CanRestore)
            {
                if (!_sim.IsConnected)
                    throw new SimUnavailableException("The simulation link is unavailable.");
                attributes.AddRange([
                    ("stationid", None),
                    ("stationid2", None),
                    ("structureid", None),
                    ("solarsystemid", new PyInt(character.SolarSystemId)),
                    ("solarsystemid2", new PyInt(character.SolarSystemId)),
                    ("constellationid", new PyInt(character.ConstellationId)),
                    ("regionid", new PyInt(character.RegionId)),
                    ("locationid", new PyInt(character.SolarSystemId)),
                    ("worldspaceid", None),
                ]);
                return attributes;
            }

            if (_spaceItems is not null && restore.HasSavedRow)
                await _spaceItems.RemoveAsync(ship.Id, cancellationToken);
            if (!await _ships.RecoverFromSpaceAsync(characterId, PlaceOfStation, cancellationToken))
                throw new InvalidOperationException("The ship's persisted location could not be recovered.");
            if (await _ships.LoadAsync(characterId, cancellationToken) is not { } recovered)
                return attributes;
            snapshot = recovered;
            character = snapshot.Character;
            ship = snapshot.Ship;
            type = _statics.Type(ship.TypeId);
            attributes[0] = ("shipTypeID", new PyInt(ship.TypeId));
            attributes[1] = ("shipName", new PyStr(ship.CustomName ?? type?.Name ?? "Ship"));
            attributes[2] = ("shipid", new PyLong(ship.Id));
        }

        var dockedStructureId = character.StructureId ?? character.StationId;
        if (character.StructureId is null && _stations.Get(character.StationId) is not null)
        {
            attributes.AddRange([
                ("stationid", new PyInt(character.StationId)),
                ("stationid2", new PyInt(character.StationId)),
                ("structureid", None),
                ("solarsystemid", None),
                ("solarsystemid2", new PyInt(character.SolarSystemId)),
                ("constellationid", new PyInt(character.ConstellationId)),
                ("regionid", new PyInt(character.RegionId)),
                ("locationid", new PyInt(character.StationId)),
                ("worldspaceid", None),
            ]);
        }
        else if (StructureExistsAsync is not null &&
                 await StructureExistsAsync(dockedStructureId, cancellationToken))
        {
            attributes.AddRange([
                ("stationid", None),
                ("stationid2", None),
                ("structureid", new PyLong(dockedStructureId)),
                ("solarsystemid", new PyInt(character.SolarSystemId)),
                ("solarsystemid2", new PyInt(character.SolarSystemId)),
                ("constellationid", new PyInt(character.ConstellationId)),
                ("regionid", new PyInt(character.RegionId)),
                ("locationid", new PyInt(character.SolarSystemId)),
                ("worldspaceid", None),
            ]);
        }
        return attributes;
    }

    /// <summary>
    /// Releases the POS battery control grants of a pilot that has left space, for any reason that takes it out of the scene: a logoff, a dock (at a station
    /// or a structure) or a jump to another system. The grants go as a logoff's do: the battery's holder is cleared in the scene, so the former holder's
    /// locks go with it.
    /// </summary>
    private async Task ReleaseBatteryControlsOfLeavingPilotAsync(long characterId, CancellationToken cancellationToken)
    {
        if (ReleaseBatteryControl is { } release)
            await release(characterId, cancellationToken);
    }

    public async ValueTask OnCharacterLeavingAsync(
        ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        await OnSessionClosedAsync(session);
        await ReleaseBatteryControlsOfLeavingPilotAsync(characterId, cancellationToken);
    }

    /// <summary>What a pilot that enters space does once it is in the scene (the squadrons its character has out there are taken up again).</summary>
    public Func<ClientSession, long, Task>? PilotEntered { get; set; }

    /// <summary>Completes stored drone-bay moves for a returning character before its ship is loaded.</summary>
    public Func<long, CancellationToken, Task>? WaitForDroneScoopsAsync { get; set; }

    public ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken) =>
        RestorePilotAsync(session, characterId, null, cancellationToken);

    public async Task RestoreEvacuatedPilotAsync(ClientSession session, long structureId, CancellationToken cancellationToken)
    {
        var gate = _relocationGates.GetValue(session, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        using var locationChange = session.BeginLocationChange();
        try
        {
            if (!session.IsClosed && session.CharacterId is { } characterId && session.GetInt("structureid") == structureId)
                await RestorePilotAsync(session, characterId, structureId, cancellationToken);
        }
        finally { gate.Release(); }
    }

    private async ValueTask RestorePilotAsync(ClientSession session, long characterId, long? evacuatedFrom,
        CancellationToken cancellationToken)
    {
        var sessionId = (ulong)session.SessionId;
        if (_pilots.TryGetValue(sessionId, out var current) && current.CharacterId == characterId)
            return;
        var isSpaceSession = evacuatedFrom.HasValue || IsSpaceSession(session);
        // Character selection may carry only solarsystemid2 for a persisted private run.
        // Resolve its authoritative run binding before requiring the ordinary-space session shape.
        var canRestoreAbyssal = FindAbyssalReconnectAsync is not null &&
            session.GetInt("stationid") is null && session.GetInt("structureid") is null &&
            session.GetInt("worldspaceid") is null && session.GetInt("solarsystemid2") is > 0 &&
            session.GetInt("locationid") == session.GetInt("solarsystemid2");
        if (!isSpaceSession && !canRestoreAbyssal) return;

        if (isSpaceSession && WaitForDroneScoopsAsync is { } waitForDroneScoops)
            await waitForDroneScoops(characterId, cancellationToken).ConfigureAwait(false);

        var (snapshot, gate) = await LockSelectedShipForRestoreAsync(characterId, cancellationToken).ConfigureAwait(false);
        using var restoreGate = gate;
        if (snapshot is null)
        {
            _log?.Invoke($"space login for character {characterId} has no persisted ship restore state");
            throw new InvalidOperationException("Space login has no persisted ship restore state.");
        }
        if (evacuatedFrom is null && await ReconnectAbyssalBeforeNormalEntryAsync(session, characterId, snapshot, cancellationToken).ConfigureAwait(false))
            return;
        if (!isSpaceSession) return;

        // Preflight can be abandoned or invalidated by leaving the previous character; reload the durable restore at entry.
        var spaceItems = _spaceItems;
        if (spaceItems is null)
        {
            _log?.Invoke($"space login for character {characterId} has no persisted ship restore state");
            throw new InvalidOperationException("Space login has no persisted ship restore state.");
        }
        var state = await spaceItems.GetAsync(snapshot.Ship.Id, cancellationToken);
        if (evacuatedFrom is { } structureId &&
            (state is not { Kind: SpaceItemKind.ActiveShip } || state.SourceContainerId != structureId ||
                state.CharacterId != characterId || snapshot.Character.StructureId is not null))
            return;
        if (state is not null && HasValidSpacePose(snapshot.Character, snapshot.Ship, state))
            state = await ResolveCombatLogoffExpiryAsync(state).ConfigureAwait(false);
        if (state is null || !HasValidSpaceRestore(snapshot, state))
        {
            _log?.Invoke($"space login for character {characterId} has no valid persisted pose");
            throw new InvalidOperationException("Space login cannot restore a ship without a valid persisted pose.");
        }

        await DetachCombatLogoffShipForEntryAsync(state, cancellationToken).ConfigureAwait(false);
        var systemId = state.SolarSystemId;
        await SyncBuffsAsync(snapshot.World, snapshot.Ship.Id, cancellationToken, enteringPublicSystem: systemId);
        var ship = await PilotShipSpecAsync(snapshot, cancellationToken);
        string? refusal;
        try
        {
            await PrepareSolarSystemAsync(systemId, cancellationToken);
            refusal = await _sim.EnterAsync(
                new SimEnter(
                    sessionId,
                    SimSceneKey.SolarSystem(systemId),
                    EnterHow.InSpace,
                    0,
                    ship,
                    state.Position,
                    state.Direction),
                cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            refusal = error.Message;
        }
        if (refusal is not null)
        {
            _log?.Invoke($"space login for character {characterId} was refused: {refusal}");
            throw new InvalidOperationException("The simulation refused to restore the ship for space login.");
        }
        TellEnteredBuffs(sessionId, snapshot.Ship.Id, _nowUnixMs());

        try
        {
            await _sim.SetHeatProfileAsync(
                sessionId,
                SimShips.HeatProfileOf(snapshot, _statics),
                cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"heat profile restore for character {characterId}: {error.Message}");
        }

        _pilots[sessionId] = new Pilot(
            session, characterId, snapshot.Ship.Id, snapshot.Ship.TypeId,
            systemId, FileTimeNow(), snapshot.Character.StationId);
        if (evacuatedFrom is { } origin && _systems.Get(systemId) is { } system)
        {
            var moved = new SpaceMove(snapshot.Ship, origin, ItemFlags.Hangar, snapshot.Character);
            var releases = AnnounceDockedRelocation(session, moved, system, 0, origin, keepStructureBallpark: true);
            await CompleteBoundObjectReleasesAsync(releases, CancellationToken.None);
            if (session.BoundOids.Any(oid => IsSolarSystemBallpark(session, oid, systemId)))
                await BindAsync(session, cancellationToken);
        }
        else if (session.GetInt("shipid") != snapshot.Ship.Id)
        {
            session.Change(("shipid", new PyLong(snapshot.Ship.Id)), ("shipTypeID", new PyInt(snapshot.Ship.TypeId)),
                ("shipName", new PyStr(snapshot.Ship.CustomName ?? _statics.Type(snapshot.Ship.TypeId)?.Name ?? "Ship")));
        }
        _log?.Invoke($"pilot {characterId} entered space in system {systemId} (session {sessionId})");
        await RefreshTetherPolicyAsync(session, cancellationToken);
        if (PilotEntered is { } entered)
        {
            try
            {
                await entered(session, characterId);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"space login for character {characterId}: the squadrons in space could not be taken up: {error.Message}");
            }
        }
        WatchPilotSession(session);
        await spaceItems.RemoveAsync(snapshot.Ship.Id, cancellationToken);
        if (state.Kind == SpaceItemKind.CombatLogoffShip)
            _ejectedShips.TryRemove(snapshot.Ship.Id, out _);
        SystemEntered?.Invoke(systemId);
        await ReplayProbesAsync(session);
        await NotifyPilotEnteredSystemAsync(characterId, (ulong)session.SessionId, systemId);
    }

    private static bool IsStoredInPublicSpace(Character character, Item ship) =>
        character.ShipId == ship.Id && ship.LocationId == character.SolarSystemId && ship.Flag == CharacterShips.InSpaceFlag;

    private Task<AbyssalReconnectBinding?> ReadAbyssalReconnectAsync(
        ClientSession session, long characterId, Item ship, CancellationToken cancellationToken) =>
        FindAbyssalReconnectAsync is { } find && ship.OwnerId == characterId && ship.Singleton && ship.Quantity == 1
            ? find(session, characterId, ship.Id, cancellationToken) : Task.FromResult<AbyssalReconnectBinding?>(null);

    private async ValueTask<(bool CanRestore, bool HasSavedRow)> ReadPublicSpaceRestoreAsync(
        ClientSession session, Character character, Item ship, CancellationToken cancellationToken, bool settleCombatLogoff = false)
    {
        if (_pilots.TryGetValue((ulong)session.SessionId, out var pilot) &&
            pilot.CharacterId == character.Id && pilot.ShipId == ship.Id && pilot.SolarSystemId == character.SolarSystemId)
            return (true, false);
        if (_spaceItems is not null && await _spaceItems.GetAsync(ship.Id, cancellationToken) is { } saved)
        {
            if (!HasValidSpacePose(character, ship, saved))
                return (false, true);
            if (settleCombatLogoff)
                saved = await ResolveCombatLogoffExpiryAsync(saved).ConfigureAwait(false);
            // Character selection only previews the location. Entry settles any due hull under its gate.
            return (saved.Kind == SpaceItemKind.CombatLogoffShip || saved.ExpiresAtMs > _nowUnixMs(), true);
        }
        return (false, false);
    }

    private bool HasValidSpaceRestore(ShipSnapshot snapshot, SpaceItem state) =>
        HasValidSpacePose(snapshot.Character, snapshot.Ship, state) && state.ExpiresAtMs > _nowUnixMs();

    private static bool HasValidSpacePose(Character character, Item ship, SpaceItem state) =>
        IsStoredInPublicSpace(character, ship) && state.SolarSystemId == character.SolarSystemId &&
        (state.Kind != SpaceItemKind.CombatLogoffShip || state.CharacterId == character.Id) &&
        state.Position.Count >= 3 && state.Direction.Count >= 3;

    private static bool IsSpaceSession(ClientSession session) =>
        session.GetInt("stationid") is null &&
        session.GetInt("structureid") is null &&
        session.GetInt("worldspaceid") is null &&
        session.GetInt("solarsystemid") is { } systemId &&
        session.GetInt("locationid") == systemId;

    // ── undocking ────────────────────────────────────────────────────────────

    /// <summary>
    /// Tells the client who is queued to jump into a system, including this pilot. The
    /// queue is the host's, not the simulation's (it is made of characters).
    /// </summary>
    private void SendJumpQueueUpdate(ClientSession session, long characterId, int destination, long spoolMs = 0)
    {
        var nowMs = _nowUnixMs();
        var timeoutSeconds = JumpQueueTimeoutSeconds + (int)Math.Ceiling(spoolMs / 1000.0);
        var queue = _queues.GetOrAdd(destination, _ => new());
        foreach (var (queued, entry) in queue.ToArray())
        {
            if (entry.ExpiresAtMs <= nowMs)
            {
                queue.TryRemove(queued, out _);
            }
        }
        queue[characterId] = (FileTimeNow(), nowMs + timeoutSeconds * 1000L);
        var entries = queue.ToArray().OrderBy(e => e.Value.FileTime).ThenBy(e => e.Key).ToArray();
        session.SendNotification(
            "OnJumpQueueUpdate", "clientID",
            new PyInt(destination),
            new PyInt(JumpQueueSpace),
            Py.Tuple([.. entries.Select(e => InventoryWire.Id(e.Key))]),
            new PyDict([.. entries.Select(e => new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(e.Key), new PyLong(e.Value.FileTime)))]),
            new PyInt(timeoutSeconds));
    }

    /// <summary>The message the client shows when it gives an order to a ship that is in warp.</summary>
    private static void TellShipInWarp(ClientSession session) => session.SendNotification("OnRemoteMessage", "clientID", new PyStr("ShipInWarp"), None);

    // ── what the simulation says ─────────────────────────────────────────────

    private void ForgetLockedTarget(long shipId)
    {
        foreach (var pair in _lockedTargets.ToArray())
            RemoveLockedTarget(pair.Key, shipId);
    }

    private void AddLockedTargets(ulong sessionId, IEnumerable<long> targets)
    {
        var additions = targets.Where(target => target > 0).ToHashSet();
        if (additions.Count == 0)
            return;

        _lockedTargets.AddOrUpdate(sessionId, additions, (_, current) =>
        {
            if (additions.All(current.Contains))
                return current;
            var merged = new HashSet<long>(current);
            merged.UnionWith(additions);
            return merged;
        });
    }

    private void RemoveLockedTargets(ulong sessionId, IEnumerable<long> targets)
    {
        foreach (var target in targets)
            RemoveLockedTarget(sessionId, target);
    }

    private void RemoveLockedTarget(ulong sessionId, long shipId)
    {
        while (_lockedTargets.TryGetValue(sessionId, out var current))
        {
            if (!current.Contains(shipId))
                return;

            var remaining = current.Where(target => target != shipId).ToHashSet();
            if (remaining.Count == 0)
            {
                if (((ICollection<KeyValuePair<ulong, IReadOnlySet<long>>>)_lockedTargets).Remove(new(sessionId, current)))
                    return;
            }
            else if (_lockedTargets.TryUpdate(sessionId, remaining, current))
            {
                return;
            }
        }
    }

    private void TrackTargetingNotification(SimNotify notify, PyTuple args, string? action)
    {
        // SimNotify contains positional arguments only. ClientSession adds the
        // Macho notification envelope after this simulator callback.
        switch (action)
        {
            case "add" when args.Items.Count > 1 && TryTargetId(args.Items[1], out var targetId):
                AddLockedTargets(notify.SessionId, [targetId]);
                if (_pilots.TryGetValue(notify.SessionId, out var source))
                    CancelSafeLogoff(source.Session, reasonCode: null, failedConditions: ["UI/Inflight/SafeLogoff/SafeLogoffCantTargetLockBody"]);
                var target = _pilots.Values.FirstOrDefault(other => other.ShipId == targetId);
                if (target is not null)
                    CancelSafeLogoff(target.Session, reasonCode: null, failedConditions: ["UI/Inflight/SafeLogoff/SafeLogoffCantBeTargetLockedBody"]);
                break;
            case "lost" when args.Items.Count > 1 && TryTargetId(args.Items[1], out var lostTargetId):
                RemoveLockedTarget(notify.SessionId, lostTargetId);
                break;
            case "clear":
                _lockedTargets.TryRemove(notify.SessionId, out _);
                break;
            case "otheradd" when _pilots.TryGetValue(notify.SessionId, out var targetPilot):
                CancelSafeLogoff(targetPilot.Session, reasonCode: null, failedConditions: ["UI/Inflight/SafeLogoff/SafeLogoffCantBeTargetLockedBody"]);
                break;
        }
    }

    /// <summary>
    /// A lock the simulation gave up while it was pending (<c>target.FailLockTarget</c>: the lock window broke, the ship warped, the target went) is told by that service
    /// notification alone, with no <c>OnTarget</c> (nothing was held). The target was counted as locked when the order was accepted, so it is let go of here, or the pilot (and the
    /// ship it was locking) would be kept from a safe logoff and a hacking analyzer would see a lock that never was.
    /// </summary>
    private void TrackFailedLock(SimServiceNotify notify)
    {
        if (notify.Service != "target" || notify.Method != "FailLockTarget"
            || MarshalCodec.Decode(notify.Args.ToArray()) is not PyTuple { Items.Count: > 0 } args
            || !TryTargetId(args.Items[0], out var targetId))
        {
            return;
        }
        RemoveLockedTarget(notify.SessionId, targetId);
    }

    private void TrackHackingReach(SimNotify notify, Pilot pilot)
    {
        if (notify.Name is not ("DoDestinyUpdate" or "OnTarget")
            || HackingService is not { } hacking
            || !hacking.HasOpenAttempt(pilot.Session, pilot.CharacterId))
        {
            return;
        }

        // Destiny movement updates can be frequent. Match the reference's scene tick cadence without making a pair of
        // position queries for every packet while a hacker is drifting in range.
        var now = Environment.TickCount64;
        while (true)
        {
            var last = Interlocked.Read(ref pilot.LastHackingReachCheckAt);
            if (now - last < 1_000)
                return;
            if (Interlocked.CompareExchange(ref pilot.LastHackingReachCheckAt, now, last) == last)
                break;
        }

        Background(() => hacking.RecheckReachAsync(pilot.Session, pilot.CharacterId, CancellationToken.None).AsTask());
    }

    private void TrackWarpArrival(SimNotify notify, Pilot pilot, PyTuple? args)
    {
        if (notify.Name != "DoDestinyUpdate" || !_warping.ContainsKey(notify.SessionId)
            || args is not { Items.Count: > 0 }
            || args.Items[0] is not PyList actions)
            return;

        foreach (var action in actions.Items)
        {
            if (action is PyTuple { Items.Count: 2 } entry
                && entry.Items[1] is PyTuple { Items.Count: 2 } call
                && JsSemantics.StringValue(call.Items[0]) == "Stop"
                && call.Items[1] is PyTuple { Items.Count: > 0 } values
                && TryTargetId(values.Items[0], out var shipId) && shipId == pilot.ShipId)
            {
                _warping.TryRemove(notify.SessionId, out _);
                return;
            }
        }
    }

    private static bool TryTargetId(PyValue value, out long targetId)
    {
        targetId = value switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => 0,
        };
        return targetId > 0;
    }

    private void TrackIncomingNpcCombat(SimServiceNotify notify, Pilot pilot)
    {
        if (MarshalCodec.Decode(notify.Args.ToArray()) is not PyTuple { Items.Count: 2 } args
            || !TryTargetId(args.Items[0], out var target) || target != pilot.ShipId
            || !TryTargetId(args.Items[1], out var nonce))
            return;

        lock (pilot.ModuleLifecycleSync)
        {
            var previous = pilot.IncomingNpcCombatWork;
            var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pilot.IncomingNpcCombatWork = handled.Task;
            Background(async () =>
            {
                try
                {
                    await previous;
                    if (!_pilots.TryGetValue(notify.SessionId, out var current) || !ReferenceEquals(current, pilot)
                        || pilot.ShipId != target)
                        return;
                    // Negative keys distinguish simulation activations from fitted module IDs.
                    if (notify.Method == "NpcCombatEnded" && ModuleCombatActivityEnded is { } end)
                        await end(pilot.CharacterId, -nonce, CancellationToken.None);
                    else if (notify.Method == "NpcCombatActive" && NpcModuleAggression is { } record)
                    {
                        var request = new AggressionRequest(pilot.CharacterId, 0, target, pilot.SolarSystemId, 0,
                            SecurityClass.ZeroSec, false);
                        await record(request, -nonce, Flag.None, CancellationToken.None);
                    }
                }
                finally { handled.SetResult(); }
            });
        }
    }

    private void RecordNpcCombatTimer(SimNotify notify, Pilot pilot, PyTuple? args)
    {
        if (notify.Name != "OnDamageMessage" || (_npcShips.IsEmpty && _simDamageableEntities.IsEmpty)
            || args is not { Items.Count: 1 }
            || args.Items[0] is not PyDict damage)
        {
            return;
        }

        static string? Text(PyValue value) => JsSemantics.StringValue(value);

        long? Number(string name)
        {
            foreach (var (key, value) in damage.Entries)
            {
                if (Text(key) != name)
                {
                    continue;
                }
                return value switch
                {
                    PyInt integer => integer.Value,
                    PyLong integer => integer.Value,
                    _ => null,
                };
            }
            return null;
        }

        string? AttackType()
        {
            foreach (var (key, value) in damage.Entries)
            {
                if (Text(key) == "attackType")
                {
                    return Text(value);
                }
            }
            return null;
        }

        var attackType = AttackType();
        var source = Number("source");
        var target = Number("target");
        var playerFiredAtNpc = attackType == "me" && target is { } npcTarget && _npcShips.ContainsKey(npcTarget);
        if (playerFiredAtNpc)
            NoteAttackOn(target!.Value);
        if (RecordNpcTimerAsync is not { } recordNpcTimer)
            return;
        var npcFiredAtPlayer = attackType == "otherPlayerWeapons"
            && target == pilot.ShipId && source is { } npcSource && _npcShips.ContainsKey(npcSource);
        if (playerFiredAtNpc || npcFiredAtPlayer)
        {
            Background(() => recordNpcTimer(pilot.CharacterId, CancellationToken.None));
        }
        else if (attackType == "otherPlayerWeapons" && target == pilot.ShipId && source is { } sentryId
            && _simDamageableEntities.TryGetValue(sentryId, out var entity) && entity.SolarSystemId == pilot.SolarSystemId)
        {
            Background(async () =>
            {
                if (_statics.Type(entity.TypeId) is null)
                    await _statics.EnsureTypesAsync([entity.TypeId]);
                // Group 99 is the invulnerable Empire sentry group used by the simulation.
                if (_statics.Type(entity.TypeId)?.GroupId == 99)
                    await recordNpcTimer(pilot.CharacterId, CancellationToken.None);
            });
        }
    }

    private void OnReceived(SimMessage message)
    {
        var knownSpawn = false;
        if (message is SimDestroyed removedEntity)
        {
            RemoveSimDamageableEntity(removedEntity.ShipId);
            FlushProjectHits(removedEntity.ShipId);
            knownSpawn = _spawned.TryRemove(removedEntity.ShipId, out _);
        }

        try
        {
            switch (message)
            {
                case SimHelloAck:
                    Background(RestoreAbyssalTracesAsync);
                    break;
                case SimDamageableEntityUpserted upserted:
                    UpsertSimDamageableEntity(upserted);
                    break;
                case SimDamageableEntityRemoved removed:
                    RemoveSimDamageableEntity(removed.SolarSystemId, removed.EntityId);
                    FlushProjectHits(removed.EntityId);
                    ForgetSpawnedShip(removed.SolarSystemId, removed.EntityId);
                    break;
                case SimStructureDamageCandidatesRequest candidates:
                    Background(() => ReplyToStructureDamageCandidatesAsync(candidates));
                    break;
                case SimShipForceFieldHarmonic harmonic:
                    HandleShipForceFieldHarmonic(harmonic);
                    break;
                case SimTetherChanged tether:
                    HandleTetherChanged(tether);
                    break;
                case SimRemoteRepairCycle cycle:
                    HandleMutadaptiveRepairCycle(cycle);
                    break;
                case SimNotify notify when _structureObservers.TryGetValue(notify.SessionId, out var structureObserver):
                    Forward(structureObserver, notify, MarshalCodec.Decode(notify.Args) as PyTuple);
                    break;
                case SimNotify notify when _pilots.TryGetValue(notify.SessionId, out var pilot):
                    var args = MarshalCodec.Decode(notify.Args) as PyTuple;
                    TrackWarpArrival(notify, pilot, args);
                    RecordHeatDamage(notify, pilot, args);
                    RecordKillmailDamage(notify, pilot, args);
                    Forward(pilot.Session, notify, args, trackTarget: true);
                    TrackHackingReach(notify, pilot);
                    RecordNpcCombatTimer(notify, pilot, args);
                    break;
                case SimServiceNotify { Service: "homefront", Method: "TrafficCharge" } scan when scan.SessionId >= SimNpcSessionBase:
                    RecordTrafficCharge(scan);
                    break;
                case SimServiceNotify { Service: "homefront", Method: "RemoteArmorRepaired" or "RemoteShieldBoosted" } repair:
                    RecordProjectRepair(repair);
                    RecordObjectiveChange(repair);
                    break;
                case SimServiceNotify { Service: "homefront", Method: "ObjectiveChanged" } change:
                    RecordObjectiveChange(change);
                    break;
                case SimServiceNotify { Service: "npc", Method: "BeltOccupied" } occupied:
                    CheckOccupiedBelt(occupied);
                    break;
                case SimServiceNotify { Service: "crimewatch", Method: "NpcCombatActive" or "NpcCombatEnded" } npcCombat:
                    if (_pilots.TryGetValue(npcCombat.SessionId, out var npcCombatPilot))
                        TrackIncomingNpcCombat(npcCombat, npcCombatPilot);
                    break;
                case SimServiceNotify serviceNotify when _pilots.TryGetValue(serviceNotify.SessionId, out var servicePilot):
                    TrackFailedLock(serviceNotify);
                    Forward(servicePilot.Session, serviceNotify);
                    break;
                case SimAccepted accepted when accepted.Command is not (SimCommands.ControlStructure or SimCommands.DockingReady or SimCommands.ConfirmTether or SimCommands.ReuseConcord)
                    && _pilots.TryGetValue(accepted.SessionId, out var mover):
                    var isWarp = accepted.Command is SimCommands.WarpTo or SimCommands.WarpToPoint or SimCommands.AccelerationGateTransit;
                    if (isWarp)
                    {
                        // Track accepted pilot warps even during structure observation, in link order with warp exits.
                        _warping[accepted.SessionId] = 0;
                        // The node graph of the client compares the room once, when its warp ends: a room told at the dropout comes too late.
                        var gateDungeon = Interlocked.Exchange(ref mover.GateRestrictionDungeon, 0);
                        if (gateDungeon != 0)
                            mover.Session.SendNotification("OnExitingDungeon", "shipid", new PyInt(gateDungeon));
                        if (accepted.Command == SimCommands.AccelerationGateTransit)
                            Interlocked.Exchange(ref mover.PendingGateArrival, null)?.Invoke();
                        Interlocked.Increment(ref mover.LinkInterruptions);
                    }
                    if (_structureObservers.ContainsKey(accepted.SessionId))
                        break;
                    if (accepted.Command == SimCommands.Stop)
                        _warping.TryRemove(accepted.SessionId, out _);
                    if (accepted.Command != SimCommands.Dock)
                        EndInvulnerability(mover);

                    if (isWarp && HackingService is { } hackingWindow)
                        Background(() => hackingWindow.CloseOnWarpAsync(mover.Session, mover.CharacterId, CancellationToken.None).AsTask());
                    break;
                case SimArrived arrived when _pilots.ContainsKey(arrived.SessionId):
                    _warping.TryRemove(arrived.SessionId, out _);
                    Background(async () =>
                    {
                        try
                        {
                            await BeltArrivalAsync(arrived.SessionId, arrived.BeltId, arrived.Position);
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            _log?.Invoke($"the arrival of session {arrived.SessionId} at belt {arrived.BeltId} could not be dealt with: {error.Message}");
                        }
                    });
                    break;
                case SimWarpExited exited:
                    _warping.TryRemove(exited.SessionId, out _);
                    break;
                case SimAccepted ready when ready.Command == SimCommands.DockingReady:
                    if (_pilots.TryGetValue(ready.SessionId, out var dockingPilot))
                        Background(() => ResolveDockingAsync(dockingPilot, ready.At));
                    else
                    {
                        var refused = _sim.QueueOneWayAsync(new SimCommand(ready.SessionId, SimCommands.DockingDecision, [ready.At, 0]));
                        if (!refused.IsCompletedSuccessfully)
                            Background(() => refused);
                    }
                    break;
                case SimDocked docked when _pilots.TryGetValue(docked.SessionId, out var pilot):
                    _warping.TryRemove(docked.SessionId, out _);
                    FlushProjectHits(pilot.ShipId);
                    Interlocked.Increment(ref pilot.LinkInterruptions);
                    EndTetherPilot(pilot);
                    Background(() => FinishDockingAsync(pilot, docked.StationId, docked.Condition));
                    break;
                case SimJumped jumped when _pilots.TryGetValue(jumped.SessionId, out var jumper)
                    && jumper.SolarSystemId == jumped.FromSystem:
                    _warping.TryRemove(jumped.SessionId, out _);
                    Interlocked.Increment(ref jumper.LinkInterruptions);
                    EndTetherPilot(jumper);
                    FlushProjectHits(jumper.ShipId);
                    if (jumped.FromGate == 0 && Volatile.Read(ref jumper.ConduitArrival) is { } arrival
                        && jumped.ToSystem == arrival.Destination)
                        arrival.Receipt.TrySetResult(jumped);
                    else
                        Background(() => FinishJumpAsync(jumper, jumped));
                    break;
                case SimAbyssalFieldMembership membership:
                    Background(() => ApplyAbyssalFieldMembershipAsync(membership));
                    break;
                case SimDestroyed destroyed when _abyssalRewardCaches.TryGetValue(destroyed.ShipId, out var cache):
                    Background(() => FinishAbyssalRewardCacheDestroyedAsync(cache, destroyed));
                    break;
                case SimDestroyed destroyed when _pilots.TryGetValue(destroyed.SessionId, out var victim) && victim.ShipId == destroyed.ShipId
                    && !_ejectedShips.ContainsKey(destroyed.ShipId):
                    _warping.TryRemove(destroyed.SessionId, out _);
                    Interlocked.Increment(ref victim.LinkInterruptions);
                    EndTetherPilot(victim);
                    ForgetLockedTarget(destroyed.ShipId);
                    _lockedTargets.TryRemove(destroyed.SessionId, out _);
                    if (victim.AirParticipant)
                        Background(() => AirLossAsync(victim, destroyed));
                    else if (victim.SimulationScene.InstanceId > 0 && victim.AbyssalContentId is not null)
                        Background(() => FinishAbyssalParticipantDeathAsync(victim, null, destroyed));
                    else
                        QueuePublicHullDeath(victim.CharacterId, destroyed);
                    break;
                case SimDestroyed destroyed
                    when _abyssalOfflineResidents.TryGetValue(destroyed.ShipId, out var offline)
                        && offline.SessionId == destroyed.SessionId
                        && offline.ContentId is not null:
                    _abyssalOfflineResidents.TryRemove(destroyed.ShipId, out _);
                    ForgetLockedTarget(destroyed.ShipId);
                    Background(() => FinishAbyssalParticipantDeathAsync(null, offline, destroyed));
                    break;
                case SimDestroyed destroyed when _ejectedShips.TryGetValue(destroyed.ShipId, out var abandoned):
                {
                    ForgetLockedTarget(destroyed.ShipId);
                    if (abandoned.CombatLogoff)
                    {
                        QueuePublicHullDeath(abandoned.OwnerCharacterId, destroyed);
                        break;
                    }
                    if (abandoned.StructureControlSessionId is null)
                    {
                        QueuePublicHullDeath(abandoned.OwnerCharacterId, destroyed, abandoned);
                        break;
                    }
                    if (!_ejectedShips.TryRemove(new KeyValuePair<long, EjectedShip>(destroyed.ShipId, abandoned)))
                        break;
                    TaskCompletionSource? completion = null;
                    if (abandoned.StructureControlSessionId is { } controllerSessionId
                        && _pilots.TryGetValue(controllerSessionId, out var controller))
                    {
                        completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        controller.StructureControlDeath = completion.Task;
                        controller.RetryStructureControlDeath = () => FinishAbandonedShipDeathAsync(abandoned, destroyed);
                        controller.StructureControlCapsulePosition = destroyed.Position;
                        controller.StructureControlCapsuleDirection = destroyed.Direction;
                    }
                    Background(async () =>
                    {
                        try
                        {
                            await FinishAbandonedShipDeathAsync(abandoned, destroyed);
                        }
                        finally
                        {
                            completion?.TrySetResult();
                        }
                    });
                    break;
                }
                case SimDestroyed destroyed
                    when destroyed.SessionId >= SimUnpilotedSessionBase && destroyed.SessionId < SimNpcSessionBase:
                    QueuePublicHullDeath(null, destroyed);
                    break;
                case SimDestroyed destroyed when _npcShips.TryGetValue(destroyed.ShipId, out var dyingNpc):
                    if (!_pendingNpcKills.TryAdd(destroyed.ShipId, dyingNpc.SiteId))
                        break;
                    if (!_npcShips.TryRemove(destroyed.ShipId, out var npc))
                    {
                        _pendingNpcKills.TryRemove(destroyed.ShipId, out _);
                        break;
                    }
                    ForgetLockedTarget(destroyed.ShipId);
                    NoteAttackOn(destroyed.ShipId);
                    var finalBlow = FinalBlowPilot(destroyed.KillerShipId);
                    Background(async () =>
                    {
                        try
                        {
                            if (npc.Abyssal is { } room && _pilots.Values.FirstOrDefault(p => p.AirParticipant &&
                                p.SimulationScene.InstanceId == room.InstanceId && p.SimulationScene.RoomIndex == room.RoomIndex) is { } owner)
                                await AirLossAsync(owner, destroyed);
                            else
                                await FinishNpcDeathAsync(npc, destroyed, finalBlow);
                        }
                        finally { _pendingNpcKills.TryRemove(destroyed.ShipId, out _); }
                    });
                    break;
                // Replays of Host-owned kills are settled only through their original event.
                case SimDestroyed destroyed when destroyed.SessionId >= SimNpcSessionBase && (destroyed.SimulationOwned != false || knownSpawn):
                    ForgetLockedTarget(destroyed.ShipId);
                    var residentFinalBlow = FinalBlowPilot(destroyed.KillerShipId);
                    Background(() => FinishSimNpcDeathAsync(destroyed, residentFinalBlow));
                    break;
                case SimChargeSpent spent when _pilots.TryGetValue(spent.SessionId, out var shooter):
                    var chargeOwnerId = shooter.ModuleChargeOwners.TryGetValue(spent.ModuleId, out var moduleOwner) ? moduleOwner : shooter.CharacterId;
                    if (spent.CrystalDamage is { } crystalDamage)
                    {
                        if (shooter.RunningModules.GetValueOrDefault(spent.ModuleId)?.Crystal is { } crystal)
                        {
                            _charges.EnqueueCrystal(spent.SessionId, chargeOwnerId, spent.ModuleId,
                                () => CrystalWriter(chargeOwnerId, crystal.ItemId, spent.ChargeTypeId, crystalDamage));
                        }
                        else
                            _log?.Invoke($"no active crystal item for wear report from module {spent.ModuleId}");
                    }
                    else
                    {
                        _charges.Enqueue(spent.SessionId, chargeOwnerId, spent.ModuleId, spent.RoundsLeft);
                    }

                    if (!IsStructureObserver(shooter.Session)
                        && shooter.RunningModules.TryGetValue(spent.ModuleId, out var gun) && gun.Reloads && spent.RoundsLeft < gun.PerCycle)
                    {
                        GunRanDry?.Invoke(new SpentGun(shooter.Session, shooter.CharacterId, shooter.ShipId, spent.ModuleId, gun.ChargeTypeId, gun.Generation));
                    }
                    break;
                // an ECM burst reached ships: the attack is recorded on each pilot it reached, as for a module started at their ship (FP-C7)
                case SimEcmBurst burst when _pilots.TryGetValue(burst.SessionId, out var burster) && burster.ShipId == burst.ShipId:
                    Background(() => RecordEcmBurstAsync(burster, burst.Reached));
                    break;
                case SimSmartbombHit hit when _pilots.TryGetValue(hit.SessionId, out var bomber) && bomber.ShipId == hit.ShipId:
                    Background(() => RecordSmartbombHitAsync(bomber, hit));
                    break;
                case SimModuleActivityRefresh refresh when _pilots.TryGetValue(refresh.SessionId, out var activePilot)
                    && activePilot.ActiveModules.ContainsKey(refresh.ModuleId):
                    if (ModuleCombatActivityUpdated is { } updateCombatActivity)
                    {
                        Background(() => updateCombatActivity(activePilot.CharacterId, refresh.ModuleId, CancellationToken.None));
                    }
                    break;
                // an effect the simulation ended on its own account (the cycles done, the capacitor short, the target gone): the module is taken out of the
                // numbers the ship is sent with, and the ship is sent again so the simulation drops the module's modifiers (FP-C1)
                case SimModuleEnded ended when _pilots.TryGetValue(ended.SessionId, out var endedPilot):
                    if (ModuleCombatActivityEnded is { } endCombatActivity)
                    {
                        Background(() => endCombatActivity(endedPilot.CharacterId, ended.ModuleId, CancellationToken.None));
                    }
                    bool moduleRemoved;
                    lock (endedPilot.ModuleLifecycleSync)
                    {
                        moduleRemoved = endedPilot.ActiveModules.TryRemove(ended.ModuleId, out _);
                        if (moduleRemoved) endedPilot.RunningModules.TryRemove(ended.ModuleId, out _);
                    }
                    if (moduleRemoved)
                    {
                        Eve.Services.Space.Effects.ProjectedEffect.MutadaptiveSpool.Reset(ended.ModuleId);
                        Background(() => RefreshDogmaAsync(ended.SessionId, endedPilot, CancellationToken.None, endedModule: ended.ModuleId));
                    }
                    break;
                case SimRefused { Command: SimCommands.Stop, Reason: "IN_WARP" } inWarp when _pilots.TryGetValue(inWarp.SessionId, out var warping):
                    _warping[inWarp.SessionId] = 0;
                    TellShipInWarp(warping.Session);
                    break;
                case SimRefused { Command: SimCommands.StructureJump, Reason: "DESTINATION_UNAVAILABLE" } failedStructureJump
                    when _pilots.TryGetValue(failedStructureJump.SessionId, out var structurePilot):
                    CancelStructureJump(Interlocked.Exchange(ref structurePilot.PendingStructureJump, null));
                    break;
                case SimRefused { Command: SimCommands.Jump, Reason: "DESTINATION_UNAVAILABLE" } failedJump
                    when _pilots.TryGetValue(failedJump.SessionId, out var failedPilot):
                    if (Interlocked.Exchange(ref failedPilot.PendingGateJump, null)?.Toll is { } toll)
                        Background(() => RefundTollAsync(toll, CancellationToken.None));
                    _log?.Invoke($"the simulation refused arrival of session {failedJump.SessionId}: {failedJump.Reason}");
                    break;
                case SimRefused { Command: SimCommands.ConduitJump, Reason: "DESTINATION_UNAVAILABLE" } failedConduit
                    when _pilots.TryGetValue(failedConduit.SessionId, out var conduitPilot)
                    && Volatile.Read(ref conduitPilot.ConduitArrival) is { } failedArrival:
                    failedArrival.Receipt.TrySetResult(failedConduit);
                    break;
                case SimRefused refused:
                    _log?.Invoke($"the simulation refused command {refused.Command} of session {refused.SessionId}: {refused.Reason}");
                    break;
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"a message of the simulation could not be handled: {error}");
        }
    }

    private void HandleMutadaptiveRepairCycle(SimRemoteRepairCycle cycle)
    {
        var amount = 0d;
        var sessionExists = _pilots.ContainsKey(cycle.SessionId);
        var accepted = sessionExists
            && Eve.Services.Space.Effects.ProjectedEffect.MutadaptiveSpool.TryNextCycle(
                cycle.ModuleId,
                cycle.TargetId,
                cycle.CycleId,
                cycle.CycleNumber,
                cycle.BaseAmount,
                cycle.RepairMultiplierBonusPerCycle,
                cycle.RepairMultiplierBonusMax,
                cycle.CycleAtMs,
                cycle.CycleDurationMs,
                out amount);
        var reason = accepted ? string.Empty : sessionExists ? "STALE_CYCLE" : "STALE_SESSION";
        _sim.RemoteRepairCycleResult(new SimRemoteRepairCycleResult(
            cycle.SessionId, cycle.ModuleId, cycle.TargetId, cycle.CycleId, accepted, reason, amount));
        if (cycle.EndsEffectAfterCycle)
        {
            Eve.Services.Space.Effects.ProjectedEffect.MutadaptiveSpool.CompleteCycle(cycle.ModuleId, cycle.CycleId);
        }
    }

    private void Forward(ClientSession session, SimNotify notify, PyTuple? tuple, bool trackTarget = false)
    {
        var args = tuple?.Items ?? [];
        if (notify.Name == "OnDroneStateChange")
        {
            _drones?.BeforeDroneStateChange(session, notify, args);
        }
        if (notify.Name == "OnGodmaShipEffect" && _pilots.TryGetValue(notify.SessionId, out var pilot))
            TrackModuleEffect(pilot, args);
        if (notify.Name == "OnModuleAttributeChanges" && args is [PyList changes]
            && _pilots.TryGetValue(notify.SessionId, out var chargePilot) && chargePilot.GuidanceChargeKeys is { } keys)
        {
            session.SendNotification(notify.Name, notify.IdType, AddressGuidanceChargeChanges(changes, keys));
            return;
        }
        if (notify.Name == "OnTarget" && tuple is { Items.Count: > 0 })
        {
            var action = JsSemantics.StringValue(args[0]);
            if (trackTarget)
                TrackTargetingNotification(notify, tuple, action);
            var reason = args.Count > 2 ? JsSemantics.StringValue(args[2]) : null;
            // TQ sends only the exploding locker's "otherlost" event as a plain
            // notification. The other target events are Dogma events batched
            // through OnMultiEvent for godma.OnMultiEvent to dispatch.
            if (action != "otherlost" || reason != "Exploding")
            {
                var targetEvent = Py.Tuple([new PyStr("OnTarget"), .. args]);
                session.SendNotification("OnMultiEvent", "clientID", new PyList(
                    [Py.Tuple(targetEvent, new PyLong(FileTimeNow()))]));
                return;
            }
        }
        if (notify.Name == "OnDamageMessage" && args is [PyDict damage])
        {
            session.SendNotification(notify.Name, notify.IdType, [ClientDamageMessage(damage)]);
            return;
        }
        if (trackTarget && BeforeShipsVisible is { } prime)
            PrimeVisibleShips(session, notify.Name, args, prime);
        session.SendNotification(notify.Name, notify.IdType, [.. args]);
        if (!IsStructureObserver(session) && (notify.Name == "SetState" || notify.Name == "DoDestinyUpdate" && args.Any(HasBallparkState))) ReplayTetherFx(session);
    }

    private static void PrimeVisibleShips(ClientSession session, string name, IReadOnlyList<PyValue> args,
        Action<ClientSession, long> prime)
    {
        if (name == "SetState" && args is [PyObject { Args: PyDict state }])
            PrimeSnapshot(state);
        else if (name == "DoDestinyUpdate" && args.Count > 0 && args[0] is PyList actions)
            foreach (var action in actions.Items)
            {
                if (action is not PyTuple { Items: [_, PyTuple { Items: [var method, PyTuple { Items: [var argument] }] }] })
                    continue;
                switch (JsSemantics.StringValue(method))
                {
                    case "SetState" when argument is PyObject { Args: PyDict snapshot }:
                        PrimeSnapshot(snapshot);
                        break;
                    case "AddBalls2" when argument is PyTuple { Items: [_, PyList slims] }:
                        foreach (var slim in slims.Items)
                            PrimeSlim(slim is PyTuple { Items: [var row, _] } ? row : slim);
                        break;
                }
            }

        void PrimeSnapshot(PyDict snapshot)
        {
            if (Field(snapshot, "slims") is PyList slims)
                foreach (var slim in slims.Items)
                    if (slim is PyObject { Args: PyDict row })
                        PrimeSlim(row);
        }

        void PrimeSlim(PyValue value)
        {
            const int shipCategory = 6;
            if (value is PyDict slim && Field(slim, "categoryID") is { } category && ReadEffectInteger(category) == shipCategory &&
                Field(slim, "itemID") is { } id && ReadEffectInteger(id) is > 0 and var shipId)
                prime(session, shipId);
        }

        static PyValue? Field(PyDict row, string name) =>
            row.Entries.FirstOrDefault(entry => JsSemantics.StringValue(entry.Key) == name).Value;
    }

    // The killmail and combat timer handlers receive the original simulation payload.
    private PyDict ClientDamageMessage(PyDict damage)
    {
        PyValue? attackType = null;
        long source = 0;
        long weapon = 0;
        foreach (var (key, value) in damage.Entries)
        {
            if (DamageTextIs(key, "attackType", "attackType"u8)) attackType = value;
            else if (DamageTextIs(key, "source", "source"u8)) source = ReadEffectInteger(value);
            else if (DamageTextIs(key, "weapon", "weapon"u8)) weapon = ReadEffectInteger(value);
        }

        if (attackType is null) return damage;
        if (DamageTextIs(attackType, "me", "me"u8))
        {
            // Godma uses source and owner to select the enemy damage setting.
            return new PyDict(damage.Entries.Where(entry => !DamageTextIs(entry.Key, "source", "source"u8) &&
                !DamageTextIs(entry.Key, "owner", "owner"u8)).ToArray());
        }
        if (!DamageTextIs(attackType, "otherPlayerWeapons", "otherPlayerWeapons"u8)) return damage;

        var usesNpcHullAsWeapon = weapon > 0 &&
            (_npcShips.TryGetValue(source, out var npc) && npc.TypeId == weapon ||
             _simDamageableEntities.TryGetValue(source, out var entity) && entity.TypeId == weapon);
        // Godma uses target to select the pilot's own turrets and owner to look up a player ship.
        // An NPC hull weapon must go directly to the source ball's turret sets.
        return new PyDict(damage.Entries.Where(entry => !DamageTextIs(entry.Key, "target", "target"u8) &&
            (!usesNpcHullAsWeapon || !DamageTextIs(entry.Key, "weapon", "weapon"u8) &&
                !DamageTextIs(entry.Key, "owner", "owner"u8))).ToArray());
    }

    // Marshal decodes inline strings as bytes and string table references as text.
    private static bool DamageTextIs(PyValue value, string text, ReadOnlySpan<byte> utf8) =>
        value is PyBytes bytes ? bytes.Value.Span.SequenceEqual(utf8) : JsSemantics.StringValue(value) == text;

    private static void Forward(ClientSession session, SimServiceNotify notify)
    {
        var args = MarshalCodec.Decode(notify.Args.ToArray()) is PyTuple tuple ? tuple.Items : [];
        session.SendServiceNotification(notify.Service, notify.Method, args);
    }

    // ── the end of a jump ────────────────────────────────────────────────────

    /// <summary>
    /// A pilot's corporation, alliance, war faction or security status changed while it flies: the simulation is given its ship again with what the character has now, so the ship is what
    /// everybody who looks at it from then on sees and what the rules of aggression read. A change of the security status is shown to those who see the ship (an `OnSlimItemChange`, as the
    /// reference does when a crime costs some); the others of an affiliation are not (the reference's way of telling them is not recorded).
    /// Nothing is done for a character that is not flying a ship in space.
    /// </summary>
    public async Task AffiliationChangedAsync(long characterId, CancellationToken cancellationToken = default)
    {
        var pilot = _pilots.Values.FirstOrDefault(p => p.CharacterId == characterId);
        if (pilot is null || await _ships.LoadAsync(characterId, cancellationToken) is not { } flown || flown.Ship.Id != pilot.ShipId)
        {
            return;
        }
        _sim.ShipChanged((ulong)pilot.Session.SessionId, await PilotShipSpecAsync(flown, cancellationToken));
    }

    public Func<long, CancellationToken, ValueTask<long?>>? ReadCorporationWarFactionAsync { get; set; }

    private async ValueTask<SimShip> PilotShipSpecAsync(ShipSnapshot snapshot, CancellationToken cancellationToken)
    {
        var security = await SecurityStatusAsync(snapshot.Character.Id, cancellationToken);
        return SimShips.Of(snapshot, _statics, security, warFactionId: await ShipWarFactionAsync(snapshot, cancellationToken));
    }

    private async ValueTask<int> ShipWarFactionAsync(ShipSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Character.DirectFactionId is > 0 and var direct)
            return checked((int)direct);
        return ReadCorporationWarFactionAsync is { } readFaction
            ? checked((int)(await readFaction(snapshot.Character.CorporationId, cancellationToken) ?? 0))
            : 0;
    }

    /// <summary>
    /// The spools of the modules this host runs are forgotten (the spool is process-wide, keyed by module, so another host's spools are not touched).
    /// </summary>
    private void ForgetMutadaptiveSpools()
    {
        foreach (var pilot in _pilots.Values)
        {
            foreach (var moduleId in pilot.RunningModules.Keys)
            {
                Eve.Services.Space.Effects.ProjectedEffect.MutadaptiveSpool.Reset(moduleId);
            }
        }
    }

    /// <summary>The simulation was lost: every ship it held is gone, so each is brought home to the station its character last was at.</summary>
    private void OnLost()
    {
        FlushProjectHits();
        if (Bridges is { } bridges) Background(bridges.CloseAfterSimulationLossAsync);
        ForgetWormholeScenes();
        foreach (var observer in _structureObservers.Values.ToArray())
            Background(async () =>
            {
                try { await EndStructureControlAsync(observer, true, CancellationToken.None); }
                finally { ForgetStructureObserver(observer); observer.Close(); }
            });
        ClearSimDamageableEntities();
        foreach (var (shipId, npc) in _npcShips)
            if (npc.Abyssal is null)
                _npcShips.TryRemove(shipId, out _);
        _spawned.Clear();
        _firstAttacks.Clear();
        _warping.Clear();
        foreach (var pilot in _pilots.Values)
        {
            Volatile.Read(ref pilot.ConduitArrival)?.Receipt.TrySetResult(null);
            pilot.EffectCycles.Clear();
        }
        ForgetMutadaptiveSpools();

        var abyssal = new List<(AbyssalSimulationParticipantLost Participant, Pilot? Pilot, AbyssalOfflineResident? Offline)>();
        foreach (var pilot in _pilots.Values.Where(pilot => pilot.SimulationScene.InstanceId > 0 && pilot.AbyssalContentId is not null).ToArray())
        {
            var sessionId = (ulong)pilot.Session.SessionId;
            if (pilot.AbyssalContentId is not { } contentId) continue;
            _pilots.TryRemove(sessionId, out _);
            _warping.TryRemove(sessionId, out _);
            _lockedTargets.TryRemove(sessionId, out _);
            EndTetherPilot(pilot);
            pilot.End();
            abyssal.Add((new AbyssalSimulationParticipantLost(pilot.CharacterId, pilot.ShipId,
                pilot.SimulationScene.LocationId, pilot.SimulationScene.RoomIndex, pilot.Session), pilot, null));
        }
        foreach (var offline in _abyssalOfflineResidents.Values.ToArray())
        {
            if (offline.ContentId is null) continue;
            abyssal.Add((new AbyssalSimulationParticipantLost(offline.CharacterId, offline.ShipId,
                offline.Scene.LocationId, offline.Scene.RoomIndex, null), null, offline));
        }
        foreach (var run in abyssal.GroupBy(entry => (entry.Offline?.ContentId ?? entry.Pilot?.AbyssalContentId, entry.Offline?.Scene.InstanceId ?? entry.Pilot?.SimulationScene.InstanceId)))
        {
            if (run.Key.Item1 is not { } contentId || run.Key.Item2 is not { } instanceId) continue;
            var entries = run.ToArray();
            var notice = new AbyssalSimulationRunLost(instanceId, contentId, entries.Select(entry => entry.Participant).ToArray());
            Background(async () =>
            {
                try
                {
                    foreach (var entry in entries)
                    {
                        if (entry.Pilot is not { } pilot) continue;
                        await _charges.CloseAsync((ulong)pilot.Session.SessionId).ConfigureAwait(false);
                        await CancelRepairsAsync(pilot, CancellationToken.None).ConfigureAwait(false);
                    }
                    if (AbyssalSimulationLostAsync is not { } reconcile)
                        throw new InvalidOperationException("Abyssal simulation loss requires Host restart reconciliation.");
                    await reconcile(notice, CancellationToken.None).ConfigureAwait(false);
                    foreach (var entry in entries)
                    {
                        if (entry.Offline is { } offline) _abyssalOfflineResidents.TryRemove(offline.ShipId, out _);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _log?.Invoke($"Abyssal restart reconciliation for run {instanceId} failed: {error.Message}");
                }
            });
        }

        foreach (var pilot in _pilots.Values.ToArray())
        {
            if (pilot.AirParticipant)
            {
                // A disconnected simulation cannot dock a private tutorial hull in public space.
                pilot.Session.Close();
                continue;
            }
            if (Volatile.Read(ref pilot.ConduitArrival) is not null)
            {
                pilot.Session.Close();
                continue;
            }
            Background(async () =>
            {
                var recovered = false;
                try
                {
                    var home = _stations.Get(pilot.Session.GetInt("stationid2") ?? pilot.UndockedFrom);
                    if (home?.SolarSystemId != pilot.SolarSystemId)
                        home = _stations.All.FirstOrDefault(station => station.SolarSystemId == pilot.SolarSystemId) ?? home;
                    if (home is null && await _ships.LoadAsync(pilot.CharacterId, CancellationToken.None) is { } snapshot)
                        home = _stations.Get(snapshot.Character.StationId) ?? _stations.Get(snapshot.Character.HomeStationId);
                    if (!_pilots.TryGetValue((ulong)pilot.Session.SessionId, out var current) || !ReferenceEquals(current, pilot))
                    {
                        recovered = true;
                        return;
                    }
                    if (home is null)
                    {
                        pilot.Session.Close();
                        return;
                    }
                    _log?.Invoke($"the simulation was lost: docking character {pilot.CharacterId} at station {home.Id}");
                    await FinishDockingAsync(pilot, home.Id, null, (home.SolarSystemId, home.ConstellationId, home.RegionId));
                    recovered = pilot.Session.GetInt("stationid") == home.Id
                        && (!_pilots.TryGetValue((ulong)pilot.Session.SessionId, out var remaining) || !ReferenceEquals(remaining, pilot));
                }
                finally
                {
                    if (!recovered)
                    {
                        try { pilot.Session.RequestDisconnect("NODEDEATH"); }
                        catch (InvalidOperationException) { pilot.Session.Close(); }
                    }
                }
            });
        }
    }

    /// <summary>Where a station is (its solar system, constellation and region), for putting a character back in the system of its station.</summary>
    private (int SolarSystemId, int ConstellationId, int RegionId)? PlaceOfStation(long stationId) =>
        _stations.Get(stationId) is { } station ? (station.SolarSystemId, station.ConstellationId, station.RegionId) : null;

    private void StartShipSessionChange(ulong sessionId) => _transitions.StartSessionChange(sessionId);

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClientSession, SpaceSessions> _watchedPilotSessions = new();

    public Func<long, long, CancellationToken, Task<IReadOnlyList<(int Slot, int Kind)>>>? ReadShipLogos { get; set; }

    public async Task RefreshShipLogosAsync(ClientSession session)
    {
        var id = (ulong)session.SessionId;
        if (ReadShipLogos is not { } read || !_pilots.TryGetValue(id, out var pilot) || !ReferenceEquals(pilot.Session, session))
            return;

        // Serialize the read and publish together so an entry refresh cannot undo a later clear or revoke.
        await pilot.LogoGate.WaitAsync();
        try
        {
            var fittings = await read(pilot.ShipId, pilot.CharacterId, CancellationToken.None);
            if (_pilots.TryGetValue(id, out var current) && ReferenceEquals(current, pilot))
                _sim.SetSlimField(pilot.ShipId, "cosmeticsItems",
                    new SimSlimTuple([.. fittings.Select(row => row.Kind).Distinct().Select(kind => new SimSlimInt(kind))]));
        }
        finally
        {
            pilot.LogoGate.Release();
        }
    }

    private void WatchPilotSession(ClientSession session)
    {
        if (ReadShipLogos is not null)
            Background(() => RefreshShipLogosAsync(session));
        if (_watchedPilotSessions.TryAdd(session, this))
            session.Closed += () => Background(() => OnSessionClosedAsync(session));
    }

    private async Task<bool> SaveSpaceStateAsync(
        Pilot pilot,
        long expiresAtMs = long.MaxValue,
        SpaceItemKind kind = SpaceItemKind.ActiveShip)
    {
        if (_spaceItems is null)
            return false;

        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync(
                (ulong)pilot.Session.SessionId,
                SimCommands.PositionOf,
                [pilot.ShipId],
                CancellationToken.None);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"position of character {pilot.CharacterId} could not be saved: {error.Message}");
            return false;
        }

        if (!reply.Accepted || reply.Position.Count < 3 || reply.Position.Take(3).Any(value => !double.IsFinite(value)) ||
            await _ships.LoadAsync(pilot.CharacterId, CancellationToken.None) is not { } snapshot ||
            snapshot.Ship.Id != pilot.ShipId)
            return false;

        var ship = SimShips.Of(snapshot, _statics);
        var direction = await _spaceItems.GetAsync(pilot.ShipId, CancellationToken.None) is { SolarSystemId: var oldSystem } oldState &&
                        oldSystem == pilot.SolarSystemId && oldState.Direction.Count >= 3
            ? oldState.Direction
            : [0d, 0d, 1d];
        var state = new SpaceItem(
            pilot.ShipId,
            pilot.SolarSystemId,
            reply.Position.Take(3).ToArray(),
            direction,
            Math.Max(1d, ship.Radius),
            ship.GroupId,
            0,
            pilot.CharacterId,
            ship.CorporationId,
            ship.AllianceId,
            ship.WarFactionId,
            // An ordinary active ship is kept until entry; a combat logoff is kept until its timer expires.
            expiresAtMs,
            Kind: kind);
        try
        {
            var revision = await _ships.ShipConditionRevisionAsync(pilot.ShipId, CancellationToken.None).ConfigureAwait(false);
            ShipCondition? condition = null;
            try
            {
                var health = await _sim.CommandAsync((ulong)pilot.Session.SessionId, SimCommands.GetCondition,
                    [], CancellationToken.None).ConfigureAwait(false);
                if (health.Accepted && health.Condition is { } seen)
                    condition = new ShipCondition(seen.Damage, seen.Charge, seen.ShieldCharge, seen.ArmorDamage, false);
            }
            catch (SimUnavailableException error)
            {
                _log?.Invoke($"condition of ship {pilot.ShipId} could not be sampled on disconnect: {error.Message}");
            }

            return await _ships.SaveDepartureAsync(revision, condition, _spaceItems, state, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _log?.Invoke($"space position of character {pilot.CharacterId} could not be saved: {error.Message}");
            return false;
        }
    }

    private async Task OnSessionClosedAsync(ClientSession session)
    {
        if (_pilots.TryGetValue((ulong)session.SessionId, out var closing) && ReferenceEquals(closing.Session, session))
            ClearStationAfterUndock(closing);
        try { await EndStructureControlAsync(session, true, CancellationToken.None); }
        catch (Exception error) { _log?.Invoke($"structure control cleanup on disconnect failed: {error.Message}"); }
        finally { ForgetStructureObserver(session); }
        var id = (ulong)session.SessionId;
        var abyssalResident = _pilots.TryGetValue(id, out var resident)
            && resident.SimulationScene.InstanceId > 0;
        CancelSafeLogoff(session, reasonCode: null);
        _transitions.EndSessionChange(id);
        _lockedTargets.TryRemove(id, out _);
        _targeting.TryRemove(id, out _); // not disposed: an order may still be waiting on it
        if (!_pilots.TryGetValue(id, out var currentPilot) || !ReferenceEquals(currentPilot.Session, session))
            return;
        if (currentPilot.AirParticipant)
        {
            await LeaveAirAsync(session, currentPilot.SimulationScene.InstanceId, 0, 0, CancellationToken.None);
            return;
        }
        var combatLogoffUntil = abyssalResident ? null : await CombatLogoffUntilAsync(currentPilot.CharacterId).ConfigureAwait(false);
        using var hullGate = abyssalResident
            ? null
            : await _combatLogoffGates.AcquireAsync(currentPilot.ShipId, CancellationToken.None).ConfigureAwait(false);
        if (!_pilots.TryGetValue(id, out var pilot) || !ReferenceEquals(pilot.Session, session))
            return;
        if (!ReferenceEquals(pilot, currentPilot))
        {
            hullGate?.Dispose();
            await OnSessionClosedAsync(session).ConfigureAwait(false);
            return;
        }

        var conduitArrival = Volatile.Read(ref pilot.ConduitArrival);
        var retainForCombatLogoff = conduitArrival is null && combatLogoffUntil is { } until && until > _nowUnixMs();
        EjectedShip? retained = null;
        if (retainForCombatLogoff)
        {
            // SimDestroyed may still carry the old session ID while the charge writer drains.
            retained = new EjectedShip(pilot.CharacterId, session.GetInt("corpid") ?? 0, pilot.TypeId, pilot.SolarSystemId,
                OwnerAllianceId: session.GetInt("allianceid") ?? 0, OwnerWarFactionId: WarFactionOf(session), CombatLogoff: true);
            _ejectedShips[pilot.ShipId] = retained;
        }
        if (!_pilots.TryRemove(new KeyValuePair<ulong, Pilot>(id, pilot)))
        {
            if (retained is not null)
                _ejectedShips.TryRemove(new KeyValuePair<long, EjectedShip>(pilot.ShipId, retained));
            return;
        }
        CancelStructureJump(Interlocked.Exchange(ref pilot.PendingStructureJump, null));
        _shipStarbaseCredentials.TryRemove(id, out _);
        conduitArrival?.Receipt.TrySetResult(null);
        FlushProjectHits(pilot.ShipId);
        await EndActiveModuleCombatActivitiesAsync(pilot).ConfigureAwait(false);
        try { await CancelShipSelfDestructAsync(pilot.ShipId, CancellationToken.None); }
        catch (Exception error) { _log?.Invoke($"self-destruct cleanup on disconnect failed: {error.Message}"); }

        if (abyssalResident && pilot.AbyssalContentId is { } disconnectedContent)
        {
            _abyssalOfflineResidents[pilot.ShipId] = new AbyssalOfflineResident(
                id,
                pilot.CharacterId,
                pilot.ShipId,
                disconnectedContent,
                pilot.SimulationScene,
                pilot.LastAbyssalMove);
        }

        if (pilot.CynoArrival) TetherProtectionEnded(pilot);
        EndTetherPilot(pilot);
        pilot.End();
        try
        {
            try { await pilot.TetherWork.ConfigureAwait(false); }
            catch (Exception error) { _log?.Invoke($"tether work on disconnect failed: {error.Message}"); }
            await CancelRepairsAsync(pilot, CancellationToken.None).ConfigureAwait(false);
            var chargesSaved = true;
            try
            {
                await _charges.CloseAsync(id).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                chargesSaved = false;
                _log?.Invoke($"the rounds of character {pilot.CharacterId} could not be written on disconnect: {error.Message}");
            }

            // A conduit with an unresolved arrival may already be in the other scene. Keep the committed location.
            var spaceStateSaved = conduitArrival is null && chargesSaved && !abyssalResident && await SaveSpaceStateAsync(
                pilot,
                retainForCombatLogoff ? combatLogoffUntil!.Value : long.MaxValue,
                retainForCombatLogoff ? SpaceItemKind.CombatLogoffShip : SpaceItemKind.ActiveShip).ConfigureAwait(false);
            if (abyssalResident)
            {
                if (pilot.AbyssalContentId is not { } contentId || AbyssalParticipantDisconnectedAsync is not { } disconnected)
                    throw new InvalidOperationException("Abyssal disconnect persistence is not configured for this resident participant.");
                await disconnected(new AbyssalParticipantDisconnectedNotice(
                    pilot.SimulationScene.InstanceId,
                    contentId,
                    pilot.CharacterId,
                    pilot.ShipId,
                    pilot.SimulationScene.LocationId,
                    pilot.SimulationScene.RoomIndex), CancellationToken.None).ConfigureAwait(false);
            }
            _log?.Invoke(abyssalResident
                ? $"Abyssal pilot {pilot.CharacterId} disconnected in run {pilot.AbyssalContentId}; the resident ship remains in its room scene"
                : $"pilot {pilot.CharacterId} left space in system {pilot.SolarSystemId} (session {id}): position saved {spaceStateSaved}");
            if (conduitArrival is null && !abyssalResident && !spaceStateSaved && chargesSaved && !retainForCombatLogoff)
            {
                _log?.Invoke($"pilot {pilot.CharacterId} (session {id}): the ship is recovered to its station, its position was not saved");
                await _ships.RecoverFromSpaceAsync(pilot.CharacterId, PlaceOfStation, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"the ship of character {pilot.CharacterId} could not be preserved after the session ended: {error.Message}");
        }
        finally
        {
            if (!abyssalResident)
            {
                _sim.Leave(id, retainForCombatLogoff ? LeaveWhy.CombatLogoff : LeaveWhy.LoggedOff);
            }
        }
    }

}
