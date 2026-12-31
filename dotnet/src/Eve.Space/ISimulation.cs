namespace Eve.Space;

/// <summary>
/// The answer to a command the caller waits for (a <c>Dock</c>, a warp): accepted (with the time it was), refused (with why), or, for a dock from
/// too far, not possible from here: the ship approaches the station and <paramref name="ApproachDistance"/> is how far off it was. A jump that
/// was accepted says where the ship is going (<paramref name="DestinationSystem"/>, <paramref name="DestinationGate"/>).
/// </summary>
public sealed record CommandReply(bool Accepted, long At, string? Reason, double? ApproachDistance = null, int? DestinationSystem = null, long DestinationGate = 0)
{
    /// <summary>The answer to a targeting order: what the ship has locked (or who has it locked) and whether a lock is going.</summary>
    public IReadOnlyList<long> Targets { get; init; } = [];

    public bool Pending { get; init; }

    public (long ElapsedMs, long RemainingMs)? Reactivation { get; init; }
    public int? CloakBlockingModuleType { get; init; }
    public (double Need, double Got)? JumpCapacitor { get; init; }

    /// <summary>What the ship has taken (the answer to <see cref="SimCommands.GetCondition"/>).</summary>
    public SimCondition? Condition { get; init; }

    /// <summary>What a refused targeting order says of the target: its type, and (out of range only) the range and the distance.</summary>
    public int TargetType { get; init; }

    public double DesiredRange { get; init; }

    public double ActualDistance { get; init; }

    /// <summary>The ship whose field generator holds a refused warp, or 0.</summary>
    public long SourceShip { get; init; }

    /// <summary>Where a can that was placed lies and how it faces (the answer to a <see cref="SimPlaceContainer"/>).</summary>
    public IReadOnlyList<double> Position { get; init; } = [];

    public IReadOnlyList<double> Direction { get; init; } = [];

    public double? Radius { get; init; }

    /// <summary>What each drone did with an order to drones (<see cref="SimDroneResult.Reason"/> is empty for one that took it).</summary>
    public IReadOnlyList<SimDroneResult> Drones { get; init; } = [];

    /// <summary>What the scene holds that a probe scan can find (command 27, protocol 52).</summary>
    public IReadOnlyList<SimScanTarget> ScanTargets { get; init; } = [];

    /// <summary>What the scene has that a directional scan can see (command 28, protocol 54).</summary>
    public IReadOnlyList<SimDirectionalTarget> DirectionalTargets { get; init; } = [];

    /// <summary>What each fighter squadron did with an order to fighters (<see cref="SimFighterResult.Reason"/> is empty for one that took it).</summary>
    public IReadOnlyList<SimFighterResult> Fighters { get; init; } = [];

    /// <summary>Surface distance from the current ship: one Measure argument selects a wreck/can, two select [structureId, shipId] for Cargo Deposit; null means unavailable.</summary>
    public double? Distance { get; init; }
}

/// <summary>The simulation cannot be reached (it is not running, or the link broke).</summary>
public sealed class SimUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A request could not be registered because another request already has the same spawn ID.</summary>
public sealed class SimDuplicateRequestException(string message) : InvalidOperationException(message);

/// <summary>What the service host asks of the space simulation and hears back from it.</summary>
public interface ISimulation
{
    /// <summary>Whether the simulation is reachable now.</summary>
    bool IsConnected { get; }

    /// <summary>Simulation events in link order, including client notifications, accepted warps and warp exits.</summary>
    event Action<SimMessage>? Received;

    /// <summary>The link broke: every ship the simulation held is gone.</summary>
    event Action? Lost;

    /// <summary>Puts a ship in a solar system. Returns null when it was done and the reason when it was not; throws <see cref="SimUnavailableException"/> when the simulation cannot be reached.</summary>
    Task<string?> EnterAsync(SimEnter enter, CancellationToken cancellationToken = default);

    /// <summary>Creates or refreshes one private, static-free Abyssal room scene from host-verified location and mechanics.</summary>
    Task<string?> EnsureAbyssalSceneAsync(SimEnsureAbyssalScene scene, CancellationToken cancellationToken = default);
    Task<string?> EnsureAirObjectAsync(SimEnsureAirObject request, CancellationToken cancellationToken = default) =>
        Task.FromException<string?>(new NotSupportedException("AIR room objects are unavailable."));
    Task<string?> EnsureAbyssalSceneObjectAsync(SimEnsureAbyssalSceneObject sceneObject, CancellationToken cancellationToken = default);
    Task<string?> EnsureAbyssalRewardCacheAsync(SimEnsureAbyssalRewardCache cache, CancellationToken cancellationToken = default);
    Task<string?> EnsureAbyssalLootContainerAsync(SimEnsureAbyssalLootContainer container, CancellationToken cancellationToken = default);
    Task<string?> EnsureAbyssalEnvironmentObjectAsync(SimEnsureAbyssalEnvironmentObject environment, CancellationToken cancellationToken = default);
    Task<string?> RefreshAbyssalNpcAsync(SimRefreshAbyssalNpc npc, CancellationToken cancellationToken = default);

    /// <summary>Moves one resident participant and its live simulation state between rooms of the same Abyssal run.</summary>
    Task<string?> MoveAbyssalParticipantAsync(SimMoveAbyssalParticipant move, CancellationToken cancellationToken = default);

    /// <summary>Moves across the Abyssal boundary and runs the client SessionChange after sim acceptance but before its movement notifications.</summary>
    Task<string?> MoveAbyssalParticipantInOrderAsync(
        SimMoveAbyssalParticipant move,
        Action<SimMoveAbyssalParticipantReply> beforeFollowingMessages,
        CancellationToken cancellationToken = default);

    /// <summary>Ensures or removes a persisted tournament beacon in a loaded public scene.</summary>
    Task<SimRegisterTournamentMetricsReply> RegisterTournamentMetricsAsync(SimRegisterTournamentMetrics request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimRegisterTournamentMetricsReply>(new NotSupportedException("Tournament metrics registration is unavailable."));
    Task<SimReadTournamentMetricsReply> ReadTournamentMetricsAsync(SimReadTournamentMetrics request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimReadTournamentMetricsReply>(new NotSupportedException("Tournament metrics sample is unavailable."));
    Task<SimReadTournamentMetricsV2Reply> ReadTournamentMetricsV2Async(SimReadTournamentMetricsV2 request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimReadTournamentMetricsV2Reply>(new NotSupportedException("Tournament metrics V2 sample is unavailable."));
    Task<SimReleaseTournamentMetricsReply> ReleaseTournamentMetricsAsync(SimReleaseTournamentMetrics request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimReleaseTournamentMetricsReply>(new NotSupportedException("Tournament metrics release is unavailable."));
    Task<SimReleaseTournamentCutoffReply> ReleaseTournamentCutoffAsync(SimReleaseTournamentCutoff request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimReleaseTournamentCutoffReply>(new NotSupportedException("Tournament cutoff release is unavailable."));
    Task<SimRegisterTournamentCutoffReply> RegisterTournamentCutoffAsync(SimRegisterTournamentCutoff request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimRegisterTournamentCutoffReply>(new NotSupportedException("Tournament cutoff registration is unavailable."));
    Task<SimReadTournamentCutoffReply> ReadTournamentCutoffAsync(SimReadTournamentCutoff request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimReadTournamentCutoffReply>(new NotSupportedException("Tournament cutoff evidence is unavailable."));
    Task<string?> EnsureTournamentBeaconAsync(SimEnsureTournamentBeacon request, CancellationToken cancellationToken = default) =>
        Task.FromException<string?>(new NotSupportedException("Tournament beacon placement is unavailable."));
    Task<string?> RemoveTournamentBeaconAsync(SimRemoveTournamentBeacon request, CancellationToken cancellationToken = default) =>
        Task.FromException<string?>(new NotSupportedException("Tournament beacon removal is unavailable."));

    Task<SimEnterPublicParticipantReply> EnterPublicParticipantInOrderAsync(SimEnterPublicParticipant request,
        Action<SimEnterPublicParticipantReply> beforeFollowingMessages, CancellationToken cancellationToken = default) =>
        Task.FromException<SimEnterPublicParticipantReply>(new NotSupportedException("Public participant entry is unavailable."));

    Task<SimEnterPublicParticipantReply> EnterPublicParticipantInOrderAwaitingAsync(SimEnterPublicParticipant request,
        Func<SimEnterPublicParticipantReply, Task> beforeFollowingMessages, CancellationToken cancellationToken = default) =>
        Task.FromException<SimEnterPublicParticipantReply>(new NotSupportedException("Awaited public participant entry is unavailable."));

    Task<SimMovePublicParticipantReply> MovePublicParticipantInOrderAsync(SimMovePublicParticipant request,
        Action<SimMovePublicParticipantReply> beforeFollowingMessages, CancellationToken cancellationToken = default) =>
        Task.FromException<SimMovePublicParticipantReply>(new NotSupportedException("Public participant moves are unavailable."));

    Task<SimQueryTournamentWreckReply> QueryTournamentWreckAsync(SimQueryTournamentWreck request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimQueryTournamentWreckReply>(new NotSupportedException("Tournament wreck queries are unavailable."));
    Task<SimRemoveTournamentWreckReply> RemoveTournamentWreckAsync(SimRemoveTournamentWreck request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimRemoveTournamentWreckReply>(new NotSupportedException("Tournament wreck removal is unavailable."));

    /// <summary>Removes a ship that the scene currently holds under an unpiloted synthetic session.</summary>
    Task<SimRemoveUnpilotedShipReply> RemoveUnpilotedShipAsync(SimRemoveUnpilotedShip request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimRemoveUnpilotedShipReply>(new NotSupportedException("Unpiloted ship removal is unavailable."));

    Task<SimRemoveSpawnedShipReply> RemoveSpawnedShipAsync(SimRemoveSpawnedShip request, CancellationToken cancellationToken = default);

    /// <summary>Reads a body from a loaded public solar-system scene.</summary>
    Task<SimGetVisibleShipsReply> GetVisibleShipsAsync(SimGetVisibleShips request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimGetVisibleShipsReply>(new NotSupportedException("Visible ship queries are unavailable."));
    Task<SimGetSceneBodyReply> GetSceneBodyAsync(SimGetSceneBody request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimGetSceneBodyReply>(new NotSupportedException("Scene body queries are unavailable."));
    Task<SimGetDeploymentBallsReply> GetDeploymentBallsAsync(SimGetDeploymentBalls request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimGetDeploymentBallsReply>(new NotSupportedException("Deployment ball queries are unavailable."));

    /// <summary>Places a POS battery in its system's scene, or updates it (protocol 102).</summary>
    Task<SimBatteryPlaced> PlaceBatteryAsync(SimPlaceBattery request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimBatteryPlaced>(new NotSupportedException("POS battery placement is unavailable."));

    /// <summary>Asks the scene for a POS battery's lock, removal, clear or cancel (protocol 102).</summary>
    Task<SimBatteryTargets> BatteryTargetAsync(SimBatteryTarget request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimBatteryTargets>(new NotSupportedException("POS battery targeting is unavailable."));

    /// <summary>Starts or stops a POS battery's fire at a target it holds (protocol 104).</summary>
    Task<SimBatteryFired> BatteryFireAsync(SimBatteryFire request, CancellationToken cancellationToken = default) =>
        Task.FromException<SimBatteryFired>(new NotSupportedException("POS battery fire is unavailable."));

    /// <summary>Reads the authoritative pose of a resident ship from its expected private scene.</summary>
    Task<SimGetAbyssalParticipantPoseReply> GetAbyssalParticipantPoseAsync(
        SimGetAbyssalParticipantPose request, CancellationToken cancellationToken = default);

    /// <summary>Rebinds a reconnecting session to the already resident ship and room of its Abyssal run.</summary>
    Task<string?> RebindAbyssalSessionAsync(SimRebindAbyssalSession rebind, CancellationToken cancellationToken = default);

    /// <summary>Removes a private room after its NPCs, participants and loot containers have been settled.</summary>
    Task<string?> RemoveAbyssalSceneAsync(SimRemoveAbyssalScene scene, CancellationToken cancellationToken = default);

    /// <summary>Materializes or confirms a persisted public Abyssal trace and publishes its AddBalls2 to visible sessions.</summary>
    Task<SimEnsureAbyssalTracePublishedReply> EnsureAbyssalTracePublishedAsync(
        SimEnsureAbyssalTracePublished trace, CancellationToken cancellationToken = default);

    /// <summary>Removes a public Abyssal trace from its solar-system scene; an already-absent item is an explicit idempotent result.</summary>
    Task<SimRemoveAbyssalTraceReply> RemoveAbyssalTraceAsync(
        SimRemoveAbyssalTrace trace, CancellationToken cancellationToken = default);

    /// <summary>Removes a settled participant by resident ship identity, without requiring a live client session.</summary>
    Task<SimRemoveAbyssalParticipantReply> RemoveAbyssalParticipantAsync(
        SimRemoveAbyssalParticipant participant, CancellationToken cancellationToken = default);

    Task SetHeatProfileAsync(ulong sessionId, SimHeatProfile profile, CancellationToken cancellationToken = default);

    Task SetModuleOverheatAsync(ulong sessionId, long moduleId, bool active, CancellationToken cancellationToken = default);

    Task OfflineModuleAsync(ulong sessionId, long moduleId, CancellationToken cancellationToken = default);

    Task SetRackOverheatAsync(ulong sessionId, int rack, bool active, CancellationToken cancellationToken = default);

    void Leave(ulong sessionId, LeaveWhy why);

    /// <summary>Sends a bound ballpark and completes after its scene notifications have been delivered.</summary>
    Task<CommandReply> BindAsync(ulong sessionId, CancellationToken cancellationToken = default);

    void UpdateState(ulong sessionId);

    /// <summary>A movement command (<see cref="SimCommands"/>); the simulation answers it with <see cref="SimAccepted"/> or <see cref="SimRefused"/> (<see cref="Received"/>).</summary>
    void Command(ulong sessionId, byte code, params double[] args);

    /// <summary>Gives a command that is answered to the caller (a dock, a warp) and waits for the simulation to accept or refuse it.</summary>
    Task<CommandReply> CommandAsync(ulong sessionId, byte code, double[] args, CancellationToken cancellationToken = default);

    /// <summary>Asks the simulation to run an effect; it answers <see cref="SimAccepted"/> or <see cref="SimRefused"/> under <see cref="SimCommands.Activate"/>.</summary>
    Task<CommandReply> ActivateAsync(ulong sessionId, SimEffect effect, CancellationToken cancellationToken = default);

    void ShipChanged(ulong sessionId, SimShip ship, double? chargeGJ = null, IReadOnlyList<SimNpcWeapon>? droneWeapons = null);

    void CrimewatchFlagActive(ulong sessionId, bool isCriminal, long expiresAtUnixMs);

    /// <summary>Reports an applied local illegal attack so Empire sentries can react immediately.</summary>
    void EmpireSentryOffense(ulong sessionId);

    /// <summary>Spawns an NPC in the scene of a system and waits for the answer (the session it is known by, or why it could not be done).</summary>
    Task<SimSpawnReply> SpawnAsync(SimSpawn spawn, CancellationToken cancellationToken = default);

    /// <summary>Launches a drone beside the ship of a pilot and waits for the answer (the session the drone is known by, or why it could not be done).</summary>
    Task<SimSpawnReply> LaunchDroneAsync(SimLaunchDrone launch, CancellationToken cancellationToken = default);

    /// <summary>Gives a pilot's drones an order (<see cref="SimDroneCommands"/>) and waits for what each did with it (<see cref="CommandReply.Drones"/>).</summary>
    Task<CommandReply> DroneCommandAsync(ulong sessionId, byte command, long targetId, IReadOnlyList<long> droneIds, double controlRange, CancellationToken cancellationToken = default);

    /// <summary>Launches a pilot's fighter squadron beside its ship (answered with <see cref="SimSpawnReply"/>: the session it is known by, or why not).</summary>
    Task<SimSpawnReply> LaunchFighterAsync(SimLaunchFighter launch, CancellationToken cancellationToken = default);

    /// <summary>Gives a pilot's fighter squadrons an order (<see cref="SimFighterOrders"/>) and waits for what each did with it (<see cref="CommandReply.Fighters"/>).</summary>
    Task<CommandReply> FighterOrderAsync(ulong sessionId, byte command, long targetId, IReadOnlyList<long> fighterIds, double range, CancellationToken cancellationToken = default);

    /// <summary>Sends a pilot's fighter squadrons to a point (GOTO_POINT) and waits for what each did with it (<see cref="CommandReply.Fighters"/>).</summary>
    Task<CommandReply> FighterGotoPointAsync(ulong sessionId, IReadOnlyList<long> fighterIds, IReadOnlyList<double> point, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives a session whose ship was destroyed another (the capsule the host made), at rest at the place; null when it was done, else why not.
    /// </summary>
    Task<string?> RespawnAsync(SimRespawn respawn, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the rounds of a gun that runs and waits for what the simulation says they come to. <paramref name="inOrder"/> is called with the answer on the thread that reads the
    /// link, before anything the simulation told after it is handled: what it does is ordered with every <see cref="SimChargeSpent"/> the simulation told before the answer.
    /// </summary>
    Task<SimChargeAdjusted> AdjustChargeAsync(SimAdjustCharge request, Action<SimChargeAdjusted>? inOrder = null, CancellationToken cancellationToken = default);

    /// <summary>Refreshes a running effect (protocol 38): the simulation applies it at the start of the effect's next cycle. Nothing is answered.</summary>
    Task UpdateEffectAsync(SimUpdateEffect request, CancellationToken cancellationToken = default);

    /// <summary>Puts a wreck the host made in space (where the ship was destroyed), in the scene of its system if there is one.</summary>
    void PlaceWreck(SimPlaceWreck wreck);

    void PlaceAsteroid(SimPlaceAsteroid asteroid);

    void DroneWorkResult(SimDroneWorkResult result);

    /// <summary>Returns the host-calculated repair amount for one pending mutadaptive remote-repair cycle.</summary>
    void RemoteRepairCycleResult(SimRemoteRepairCycleResult result);

    void ModuleWorkResult(SimModuleWorkResult result);

    /// <summary>Returns the Host-authorized candidate subset for one controlled-structure point-defense cycle.</summary>
    void StructureDamageCandidatesResult(SimStructureDamageCandidatesResult result);

    /// <summary>The timed buffs of a ship of this session (a command burst's, protocol 43): the simulation tells the client what they are.</summary>
    void BuffState(ulong sessionId, long shipId, IReadOnlyList<SimBuffEntry> entries);

    /// <summary>Puts a can the host made ahead of a pilot's ship and waits for the answer: where it lies (<see cref="CommandReply.Position"/>), or why it could not be done.</summary>
    Task<CommandReply> PlaceContainerAsync(SimPlaceContainer can, CancellationToken cancellationToken = default);

    /// <summary>Tells the scene that what is in a wreck or a can changed (it has something to take, or nothing) and waits until whoever sees it has been told: accepted, or refused when there is no such wreck.</summary>
    Task<CommandReply> ChangeWreckAsync(ulong sessionId, long wreckId, bool? isEmpty, bool? abandoned = null, CancellationToken cancellationToken = default);

    /// <summary>Takes a wreck or a can out of space, with the destruction effect <paramref name="effect"/> played first when it is not 0.</summary>
    void RemoveWreck(long wreckId, int effect);
    /// <summary>Queues a message with no reply, waiting for room. Returns false if the current link closes before admission.</summary>
    Task<bool> QueueOneWayAsync(SimMessage message, CancellationToken cancellationToken = default);
    /// <summary>Puts a cynosural field back in space after a restart (what is left of its life is <see cref="SimDeployed.LifetimeMs"/>).</summary>
    void RestoreDeployed(SimDeployed deployed);
    /// <summary>Takes a cynosural field out of space (its record's time is up).</summary>
    void RemoveDeployed(long deployableId);
    /// <summary>Queues taking a deployed object out of the scene without dropping the link when the outbound queue is full.</summary>
    Task<bool> RemoveDeployedAsync(long deployableId, CancellationToken cancellationToken = default);
    /// <summary>Puts a scanner probe in space where it was launched (protocol 45).</summary>
    void PlaceProbe(SimPlaceProbe probe);
    /// <summary>Takes a scanner probe out of space (protocol 45).</summary>
    void RemoveProbe(long probeId);

    /// <summary>The host puts an Upwell structure in space (protocol 59).</summary>
    void PlaceStructure(SimPlaceStructure structure);

    /// <summary>Puts an Upwell structure in space without dropping the simulation link when the outbound queue is full.</summary>
    Task<bool> PlaceStructureAsync(SimPlaceStructure structure, CancellationToken cancellationToken = default);

    /// <summary>The host puts a wormhole end in space (protocol 63).</summary>
    void PlaceWormhole(SimPlaceWormhole wormhole);

    /// <summary>The host takes a wormhole end out of space (protocol 63).</summary>
    void RemoveWormhole(long wormholeId);

    void SetTetherPolicy(SimTetherPolicy policy);

    Task<string?> ControlStructureAsync(SimControlStructure control, CancellationToken cancellationToken = default);

    /// <summary>The host takes a structure out of space (protocol 59).</summary>
    void RemoveStructure(long structureId);

    /// <summary>The host changes a structure's slim state (protocol 59).</summary>
    void SetStructureState(SimSetStructureState state);

    /// <summary>Updates the client-visible moon drill fit and moon on a structure already in space.</summary>
    void SetStructureMoonMiningState(SimSetStructureMoonMiningState state);

    /// <summary>Places a moon chunk or advances its position and drill effect phase (protocol 94).</summary>
    void UpsertMoonChunk(SimUpsertMoonChunk chunk);

    /// <summary>Takes a moon chunk out of space, optionally with the fracture explosion (protocol 94).</summary>
    void RemoveMoonChunk(SimRemoveMoonChunk removal);
    /// <summary>Puts a mobile warp disruptor in space where its pilot dropped it, anchored or not (protocol 48).</summary>
    void PlaceDisruptor(SimPlaceDisruptor disruptor);
    /// <summary>Says a mobile warp disruptor is anchored or not (protocol 48).</summary>
    void SetDisruptorActive(long deployableId, bool active);
    /// <summary>Puts a CRAB the host keeps a record of in space (protocol 61).</summary>
    void PlaceAnalysisBeacon(SimPlaceAnalysisBeacon beacon);
    /// <summary>The host sets a CRAB's state (protocol 61).</summary>
    void SetAnalysisBeaconState(long deployableId, SimAnalysisBeaconState state);
    /// <summary>The host sets a dynamic field of a deployable's slim item (protocol 76).</summary>
    void SetSlimField(long itemId, string fieldName, SimSlimValue value);
    /// <summary>Sends a slim-field update only to the given session, without changing the shared slim item.</summary>
    void SetSlimFieldForSession(long itemId, string fieldName, SimSlimValue value, ulong recipient);
    /// <summary>Queues a slim-field update and completes after its frame is written to the connected simulation stream.</summary>
    Task<bool> TrySetSlimFieldAsync(long itemId, string fieldName, SimSlimValue value, CancellationToken cancellationToken = default);
    /// <summary>Puts a Mobile Cynosural Inhibitor in space where its pilot dropped it, anchored or not (protocol 50).</summary>
    void PlaceInhibitor(SimPlaceInhibitor inhibitor);
    /// <summary>Puts a Mobile Cynosural Beacon in space where its pilot dropped it, anchored or not (protocol 58).</summary>
    void PlaceCynoBeacon(SimPlaceCynoBeacon beacon);

    /// <summary>Puts a Mobile Observatory in space where its pilot dropped it, anchored or not (protocol 72).</summary>
    void PlaceObservatory(SimPlaceObservatory observatory);
    void PlaceControlTower(SimPlaceControlTower tower);

    /// <summary>Puts an online POS control tower's force field in its system's scene (protocol 104). Answered by the field's id.</summary>
    Task<SimForceFieldPlaced> PlaceForceFieldAsync(SimPlaceForceField field, CancellationToken cancellationToken = default);
    /// <summary>Takes a POS control tower's force field out of its system's scene (protocol 104). Answered by the tower's id.</summary>
    Task<SimForceFieldRemoved> RemoveForceFieldAsync(SimRemoveForceField removal, CancellationToken cancellationToken = default);
    /// <summary>Sets who a POS control tower's force field admits by corporation and alliance (protocol 104). No answer.</summary>
    void SetForceFieldAccess(SimSetForceFieldAccess access);
    /// <summary>Says whether a pilot's ship password matches a POS control tower's (protocol 104). No answer.</summary>
    void SetShipForceFieldPassword(SimShipForceFieldPassword password);
    /// <summary>Sets a POS control tower's sentry policy in its system's scene (protocol 106). No answer.</summary>
    void SetSentryPolicy(SimSentryPolicy policy);
    /// <summary>Binds a POS battery to a tower's sentry policy; tower 0 unbinds it (protocol 106). No answer.</summary>
    void SetSentryBattery(SimSentryBattery battery);
    /// <summary>Says what the host knows of a pilot's ship toward a tower's sentry policy (protocol 106). No answer.</summary>
    void SetSentryPilot(SimSentryPilot pilot);


    /// <summary>Puts a deadspace pocket of a dungeon in its system's scene at its origin (protocol 74).</summary>
    void PlaceDeadspacePocket(SimPlaceDeadspacePocket pocket);
    /// <summary>Queues a deadspace pocket, waiting for outbound queue room when needed.</summary>
    Task<bool> PlaceDeadspacePocketAsync(SimPlaceDeadspacePocket pocket, CancellationToken cancellationToken = default);

    /// <summary>Puts an acceleration gate of a dungeon room in its system's space (protocol 75).</summary>
    void PlaceAccelerationGate(SimPlaceAccelerationGate gate);
    /// <summary>Queues an acceleration gate, waiting for outbound queue room when needed.</summary>
    Task<bool> PlaceAccelerationGateAsync(SimPlaceAccelerationGate gate, CancellationToken cancellationToken = default);

    /// <summary>Puts a battlefield's capture point in its system's space (protocol 77).</summary>
    void PlaceCapturePoint(SimPlaceCapturePoint point);

    /// <summary>Puts a battlefield's scoreboard in its system's space (protocol 78).</summary>
    void PlaceBattlefieldScoreboard(SimPlaceBattlefieldScoreboard scoreboard);

    /// <summary>Removes the structure-owned cyno beacon from a specific solar-system scene.</summary>
    void RemoveCynoBeacon(int solarSystemId, long structureBeaconId);

    /// <summary>A Mobile Observatory pings its system (protocol 72): the cloaked ships there may be decloaked.</summary>
    void RemoteDecloakPing(int solarSystemId, long observatoryId);

    /// <summary>Destroys a ship: the explosion, the wreck (for <paramref name="credit"/> to loot), and (for a player's ship) a <see cref="SimDestroyed"/> that comes back through <see cref="Received"/>.</summary>
    void Destroy(long shipId, SimCredit credit);
}
