using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>The simulation as a test plays it: it records what the host asks and says what the test tells it to.</summary>
internal sealed class FakeSim : ISimulation
{
    public bool IsConnected { get; set; } = true;

    public bool DropPublicMoveReply { get; set; }
    public IReadOnlyList<long> VisibleShipIds { get; set; } = [];

    public Task<SimGetVisibleShipsReply> GetVisibleShipsAsync(SimGetVisibleShips request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Heard.Enqueue(request);
        return Task.FromResult(new SimGetVisibleShipsReply(request.RequestId, VisibleShipIds));
    }

    public bool FailNextSlimField { get; set; }
    public Func<CancellationToken, Task>? TetherAdmission { get; set; }
    public Func<CancellationToken, Task>? DroneFinishScoopAdmission { get; set; }

    public TaskCompletionSource? PublicMoveStarted { get; set; }
    public TaskCompletionSource? PublicMoveRelease { get; set; }
    public Action<SimEnter>? OnEnter { get; set; }
    public Func<ulong, CancellationToken, Task<CommandReply>>? BindHandler { get; set; }

    public Task<SimEnterPublicParticipantReply> EnterPublicParticipantInOrderAsync(SimEnterPublicParticipant request,
        Action<SimEnterPublicParticipantReply> beforeFollowingMessages, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(request);
        var reply = new SimEnterPublicParticipantReply(request.RequestId, EnterAnswer);
        beforeFollowingMessages(reply);
        return Task.FromResult(reply);
    }

    public async Task<SimEnterPublicParticipantReply> EnterPublicParticipantInOrderAwaitingAsync(SimEnterPublicParticipant request,
        Func<SimEnterPublicParticipantReply, Task> beforeFollowingMessages, CancellationToken cancellationToken = default)
    {
        var reply = await EnterPublicParticipantInOrderAsync(request, _ => { }, cancellationToken);
        await beforeFollowingMessages(reply);
        return reply;
    }

    public async Task<SimMovePublicParticipantReply> MovePublicParticipantInOrderAsync(SimMovePublicParticipant move,
        Action<SimMovePublicParticipantReply> beforeFollowingMessages, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(move);
        PublicMoveStarted?.TrySetResult();
        if (PublicMoveRelease is { } release) await release.Task.WaitAsync(cancellationToken);
        if (DropPublicMoveReply) throw new SimUnavailableException("test dropped public move reply");
        var reply = new SimMovePublicParticipantReply(move.RequestId, PublicMoveError);
        beforeFollowingMessages(reply);
        return reply;
    }

    public event Action<SimMessage>? Received;

    /// <summary>A message the simulation sends to the host (a test's stand-in for the link's receive loop).</summary>
    public void Deliver(SimMessage message) => Received?.Invoke(message);

    public event Action? Lost;

    public void LoseLink()
    {
        IsConnected = false;
        Lost?.Invoke();
    }

    public System.Collections.Concurrent.ConcurrentQueue<SimMessage> Heard { get; } = new();

    /// <summary>What an <c>Enter</c> is answered with: null (done) or a reason.</summary>
    public string? EnterAnswer { get; set; }
    public string? PublicMoveError { get; set; }

    public Task<string?> EnsureAbyssalSceneAsync(SimEnsureAbyssalScene scene, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(scene, cancellationToken);

    public Task<string?> EnsureAbyssalSceneObjectAsync(SimEnsureAbyssalSceneObject sceneObject, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(sceneObject, cancellationToken);

    public Task<string?> EnsureAbyssalEnvironmentObjectAsync(SimEnsureAbyssalEnvironmentObject environment, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(environment, cancellationToken);

    public Task<string?> RefreshAbyssalNpcAsync(SimRefreshAbyssalNpc npc, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(npc, cancellationToken);

    public Task<string?> EnsureAbyssalRewardCacheAsync(SimEnsureAbyssalRewardCache cache, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(cache, cancellationToken);

    public Task<string?> EnsureAbyssalLootContainerAsync(SimEnsureAbyssalLootContainer container, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(container, cancellationToken);

    public Task<string?> MoveAbyssalParticipantAsync(SimMoveAbyssalParticipant move, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(move, cancellationToken);

    public Task<string?> RebindAbyssalSessionAsync(SimRebindAbyssalSession rebind, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(rebind, cancellationToken);

    public Task<string?> RemoveAbyssalSceneAsync(SimRemoveAbyssalScene scene, CancellationToken cancellationToken = default) =>
        RecordAbyssalAsync(scene, cancellationToken);

    public async Task<string?> MoveAbyssalParticipantInOrderAsync(
        SimMoveAbyssalParticipant move,
        Action<SimMoveAbyssalParticipantReply> beforeFollowingMessages,
        CancellationToken cancellationToken = default)
    {
        var error = await RecordAbyssalAsync(move, cancellationToken).ConfigureAwait(false);
        beforeFollowingMessages(new SimMoveAbyssalParticipantReply(move.RequestId, error));
        return error;
    }

    public Task<SimGetAbyssalParticipantPoseReply> GetAbyssalParticipantPoseAsync(
        SimGetAbyssalParticipantPose request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(request);
        return Task.FromResult(new SimGetAbyssalParticipantPoseReply(
            request.RequestId, request.Scene, request.ShipId, [0.0, 0.0, 0.0], [0.0, 0.0, 1.0], null)
        { Deployment = request.Scene.InstanceId == 0 ? new(false, false, false, false, false, []) : null });
    }

    public Task<SimEnsureAbyssalTracePublishedReply> EnsureAbyssalTracePublishedAsync(
        SimEnsureAbyssalTracePublished trace, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(trace);
        return Task.FromResult(new SimEnsureAbyssalTracePublishedReply(
            trace.RequestId, SimAbyssalTraceStatus.Created, 0, false, null));
    }

    public Task<SimRemoveAbyssalTraceReply> RemoveAbyssalTraceAsync(
        SimRemoveAbyssalTrace trace, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(trace);
        return Task.FromResult(new SimRemoveAbyssalTraceReply(
            trace.RequestId, SimAbyssalTraceStatus.Removed, 0, null));
    }

    public Func<SimRemoveAbyssalParticipant, SimRemoveAbyssalParticipantReply>? RemoveAbyssalParticipantAnswer { get; set; }

    public Task<SimRemoveAbyssalParticipantReply> RemoveAbyssalParticipantAsync(
        SimRemoveAbyssalParticipant participant, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(participant);
        return Task.FromResult(RemoveAbyssalParticipantAnswer?.Invoke(participant)
            ?? new SimRemoveAbyssalParticipantReply(participant.RequestId, false, null));
    }

    public Func<SimRemoveUnpilotedShip, SimRemoveUnpilotedShipReply>? RemoveUnpilotedShipAnswer { get; set; }

    public Task<SimRemoveUnpilotedShipReply> RemoveUnpilotedShipAsync(
        SimRemoveUnpilotedShip removal, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(removal);
        return Task.FromResult(RemoveUnpilotedShipAnswer?.Invoke(removal)
            ?? new SimRemoveUnpilotedShipReply(removal.RequestId, removal.Scene, removal.ShipId, true, null));
    }

    public bool SpawnedShipRemoved { get; set; } = true;

    public Task<SimRemoveSpawnedShipReply> RemoveSpawnedShipAsync(
        SimRemoveSpawnedShip removal, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(removal);
        return Task.FromResult(new SimRemoveSpawnedShipReply(
            removal.RequestId, removal.SolarSystemId, removal.ShipId, SpawnedShipRemoved));
    }

    private Task<string?> RecordAbyssalAsync(SimMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(message);
        return Task.FromResult<string?>(null);
    }

    public CommandReply DockAnswer { get; set; } = new(true, 134351527136350000, null);

    /// <summary>What a warp is answered with.</summary>
    public CommandReply WarpAnswer { get; set; } = new(true, 134351527136350000, null);
    public CommandReply? WarpTargetAnswer { get; set; }
    public Func<ulong, CommandReply?>? WarpReplyForSession { get; set; }
    public Action<ulong>? WarpAcceptedBeforeReply { get; set; }

    /// <summary>What a jump is answered with.</summary>
    public CommandReply JumpAnswer { get; set; } = new(true, 0, null, null, 30100034, 50016839);

    public Func<SimCommand, CancellationToken, Task<CommandReply>>? JumpHandler { get; set; }
    public Func<SimCommand, CancellationToken, Task<CommandReply>>? OpenBridgeHandler { get; set; }
    public Func<SimCommand, CancellationToken, Task<CommandReply>>? BridgeJumpHandler { get; set; }
    public Func<SimCommand, CancellationToken, Task<CommandReply>>? ConduitJumpHandler { get; set; }

    /// <summary>What a cynosural jump (the spool) is answered with.</summary>
    public CommandReply CynoJumpAnswer { get; set; } = new(true, 0, null, null, 30100034, 50016839);

    /// <summary>What a spawn is answered with: the session of the NPC, or a reason.</summary>
    public SimSpawnReply? SpawnAnswer { get; set; }

    /// <summary>When set, a spawn fails as it does when the link to the simulation breaks.</summary>
    public bool SpawnUnavailable { get; set; }

    public Func<CancellationToken, Task>? BeforeSpawnAsync { get; set; }

    public async Task<SimSpawnReply> SpawnAsync(SimSpawn spawn, CancellationToken cancellationToken = default)
    {
        if (SpawnUnavailable)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        if (BeforeSpawnAsync is { } before)
            await before(cancellationToken);
        Heard.Enqueue(spawn);
        return SpawnAnswer is { } answer ? answer with { RequestId = spawn.RequestId } : new SimSpawnReply(spawn.RequestId, (ulong)Heard.Count + (1UL << 62), null);
    }

    /// <summary>What a launched drone is answered with: the session it is known by, or a reason.</summary>
    public SimSpawnReply? LaunchAnswer { get; set; }

    public Task<SimSpawnReply> LaunchDroneAsync(SimLaunchDrone launch, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        Heard.Enqueue(launch);
        return Task.FromResult(LaunchAnswer is { } answer ? answer with { RequestId = launch.RequestId } : new SimSpawnReply(launch.RequestId, (ulong)Heard.Count + (1UL << 62), null));
    }

    /// <summary>What an order to drones is answered with: every drone takes it, unless the test says otherwise.</summary>
    public Func<ulong, byte, long, IReadOnlyList<long>, CommandReply>? DroneAnswer { get; set; }

    public async Task<CommandReply> DroneCommandAsync(ulong sessionId, byte command, long targetId, IReadOnlyList<long> droneIds, double controlRange, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        Heard.Enqueue(new SimDroneCommand(sessionId, command, targetId, droneIds, controlRange));
        if (command == SimDroneCommands.FinishScoop && DroneFinishScoopAdmission is { } finishScoop)
            await finishScoop(cancellationToken);
        return DroneAnswer?.Invoke(sessionId, command, targetId, droneIds)
            ?? new CommandReply(true, 0, null) { Drones = [.. droneIds.Select(id => new SimDroneResult(id, ""))] };
    }

    /// <summary>What a launched fighter squadron is answered with: the session it is known by, or a reason.</summary>
    public SimSpawnReply? FighterLaunchAnswer { get; set; }
    public bool RejectFighterLaunchRegistration { get; set; }

    public Task<SimSpawnReply> LaunchFighterAsync(SimLaunchFighter launch, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        Heard.Enqueue(launch);
        if (RejectFighterLaunchRegistration)
            throw new SimDuplicateRequestException("The spawn request is already registered.");
        return Task.FromResult(FighterLaunchAnswer is { } answer ? answer with { RequestId = launch.RequestId } : new SimSpawnReply(launch.RequestId, (ulong)Heard.Count + (1UL << 62), null));
    }

    /// <summary>What an order to fighter squadrons is answered with: every squadron takes it, unless the test says otherwise.</summary>
    public Func<ulong, byte, long, IReadOnlyList<long>, CommandReply>? FighterAnswer { get; set; }

    public Task<CommandReply> FighterOrderAsync(ulong sessionId, byte command, long targetId, IReadOnlyList<long> fighterIds, double range, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        Heard.Enqueue(new SimFighterOrder(sessionId, command, targetId, fighterIds, range));
        return Task.FromResult(FighterAnswer?.Invoke(sessionId, command, targetId, fighterIds)
            ?? new CommandReply(true, 0, null) { Fighters = [.. fighterIds.Select(id => new SimFighterResult(id, ""))] });
    }

    public Task<CommandReply> FighterGotoPointAsync(ulong sessionId, IReadOnlyList<long> fighterIds, IReadOnlyList<double> point, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        Heard.Enqueue(new SimFighterGotoPoint(sessionId, fighterIds, point));
        return Task.FromResult(new CommandReply(true, 0, null) { Fighters = [.. fighterIds.Select(id => new SimFighterResult(id, ""))] });
    }

    /// <summary>What a respawn is answered with: null (done) or a reason.</summary>
    public string? RespawnAnswer { get; set; }

    /// <summary>When set, a respawn is not answered until the test completes it.</summary>
    public TaskCompletionSource? RespawnGate { get; set; }

    public async Task<string?> RespawnAsync(SimRespawn respawn, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(respawn);
        if (RespawnGate is { } gate)
        {
            await gate.Task;
        }
        return RespawnAnswer;
    }

    public void PlaceWreck(SimPlaceWreck wreck) => Heard.Enqueue(wreck);

    public Func<SimQueryTournamentWreck, bool>? WreckPresence { get; set; }

    public Task<SimQueryTournamentWreckReply> QueryTournamentWreckAsync(SimQueryTournamentWreck request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SimQueryTournamentWreckReply(request.RequestId, request.Scene, request.ItemId,
            WreckPresence?.Invoke(request) ?? false, null));

    /// <summary>What the scene answers a battery placement with: an empty reason when the battery is in the scene, else why not.</summary>
    public string BatteryPlacementReason { get; set; } = "";

    /// <summary>The scene's scripted answers to battery orders, taken in order; with none left an order is accepted with nothing held.</summary>
    public Queue<SimBatteryTargets> BatteryTargetAnswers { get; } = new();

    /// <summary>A hook a test sets to hold a battery placement in the scene: the placement is answered only after the hook returns.</summary>
    public Func<SimPlaceBattery, Task>? PlaceBatteryHook { get; set; }

    public async Task<SimBatteryPlaced> PlaceBatteryAsync(SimPlaceBattery request, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(request);
        if (PlaceBatteryHook is { } hook)
            await hook(request);
        return new SimBatteryPlaced(request.BatteryId, BatteryPlacementReason);
    }

    public Task<SimBatteryTargets> BatteryTargetAsync(SimBatteryTarget request, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(request);
        var answer = BatteryTargetAnswers.Count > 0
            ? BatteryTargetAnswers.Dequeue()
            : new SimBatteryTargets(request.RequestId, request.BatteryId, "", false, []);
        return Task.FromResult(answer with { RequestId = request.RequestId, BatteryId = request.BatteryId });
    }

    /// <summary>Answers to fire orders, dequeued in order; with none queued an order is accepted (the simulation's own rules are tested in eve-space).</summary>
    public Queue<SimBatteryFired> BatteryFireAnswers { get; } = new();

    public Task<SimBatteryFired> BatteryFireAsync(SimBatteryFire request, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(request);
        var answer = BatteryFireAnswers.Count > 0
            ? BatteryFireAnswers.Dequeue()
            : new SimBatteryFired(request.RequestId, request.BatteryId, "", request.On, request.On ? request.Target : 0);
        return Task.FromResult(answer with { RequestId = request.RequestId, BatteryId = request.BatteryId });
    }

    public void PlaceAsteroid(SimPlaceAsteroid asteroid) => Heard.Enqueue(asteroid);

    public void DroneWorkResult(SimDroneWorkResult result) => Heard.Enqueue(result);

    public void RemoteRepairCycleResult(SimRemoteRepairCycleResult result) => Heard.Enqueue(result);

    public void ModuleWorkResult(SimModuleWorkResult result) => Heard.Enqueue(result);

    public TaskCompletionSource<SimStructureDamageCandidatesResult>? StructureDamageCandidatesGate { get; set; }

    public void StructureDamageCandidatesResult(SimStructureDamageCandidatesResult result)
    {
        Heard.Enqueue(result);
        StructureDamageCandidatesGate?.TrySetResult(result);
    }

    /// <summary>The buff states the host sent, in order (a command burst's, protocol 43).</summary>
    public List<SimBuffState> BuffStates { get; } = [];

    public Action<SimBuffState>? OnBuffState { get; set; }

    public void BuffState(ulong sessionId, long shipId, IReadOnlyList<SimBuffEntry> entries)
    {
        var state = new SimBuffState(sessionId, shipId, entries);
        BuffStates.Add(state);
        OnBuffState?.Invoke(state);
    }

    /// <summary>What a can that is placed is answered with: where it lies (the test's own place when none is set), or why not.</summary>
    public CommandReply? PlaceContainerAnswer { get; set; }
    public Func<SimPlaceContainer, Task<CommandReply>>? PlaceContainerHandler { get; set; }

    public Task<CommandReply> PlaceContainerAsync(SimPlaceContainer can, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        Heard.Enqueue(can);
        return PlaceContainerHandler?.Invoke(can) ?? Task.FromResult(PlaceContainerAnswer ?? new CommandReply(true, 0, null) { Position = [1000.0, 2000.0, 3000.0], Direction = [1.0, 0.0, 0.0] });
    }

    /// <summary>What a change of the rounds of a gun is answered with (the default: the gun does not run, the host has its rounds).</summary>
    public List<SimUpdateEffect> Updates { get; } = [];

    public Task UpdateEffectAsync(SimUpdateEffect request, CancellationToken cancellationToken = default)
    {
        Updates.Add(request);
        return Task.CompletedTask;
    }

    public Func<SimAdjustCharge, SimChargeAdjusted> AdjustAnswer { get; set; } = request => new SimChargeAdjusted(request.RequestId, false, 0, 0);

    /// <summary>What the simulation tells right after it has answered a change of rounds (a count of the gun, as it goes on shooting).</summary>
    public Action<SimAdjustCharge>? AfterAnswer { get; set; }

    public Task<SimChargeAdjusted> AdjustChargeAsync(SimAdjustCharge request, Action<SimChargeAdjusted>? inOrder = null, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        Heard.Enqueue(request);
        var answer = AdjustAnswer(request) with { RequestId = request.RequestId };
        inOrder?.Invoke(answer);
        AfterAnswer?.Invoke(request);
        return Task.FromResult(answer);
    }

    public Task<CommandReply> ChangeWreckAsync(ulong sessionId, long wreckId, bool? isEmpty, bool? abandoned = null, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(new SimChangeWreck(sessionId, wreckId, isEmpty, abandoned));
        return Task.FromResult(new CommandReply(true, 0, null));
    }

    public void RemoveWreck(long wreckId, int effect) => Heard.Enqueue(new SimRemoveWreck(wreckId, effect));

    public async Task<bool> QueueOneWayAsync(SimMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (message is SimTetherPolicy && TetherAdmission is { } wait)
            await wait(cancellationToken);
        if (!IsConnected)
            return false;
        if (message is SimSetSlimField slim)
            RecordSlimField(slim);
        else
            Heard.Enqueue(message);
        return true;
    }

    public void RestoreDeployed(SimDeployed deployed) => Heard.Enqueue(deployed);

    public void RemoveDeployed(long deployableId) => Heard.Enqueue(new SimRemoveDeployed(deployableId));

    public Task<bool> RemoveDeployedAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RemoveDeployed(deployableId);
        return Task.FromResult(true);
    }

    public void PlaceProbe(SimPlaceProbe probe) => Heard.Enqueue(probe);

    public void RemoveProbe(long probeId) => Heard.Enqueue(new SimRemoveProbe(probeId));

    public void PlaceStructure(SimPlaceStructure structure) => Heard.Enqueue(structure);

    public Func<SimPlaceStructure, bool>? StructurePlacementAnswer { get; set; }

    public Task<bool> PlaceStructureAsync(SimPlaceStructure structure, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected || StructurePlacementAnswer?.Invoke(structure) == false)
            return Task.FromResult(false);
        PlaceStructure(structure);
        return Task.FromResult(true);
    }

    public void PlaceWormhole(SimPlaceWormhole wormhole) => Heard.Enqueue(wormhole);

    public void RemoveWormhole(long wormholeId) => Heard.Enqueue(new SimRemoveWormhole(wormholeId));

    public void SetTetherPolicy(SimTetherPolicy policy) => Heard.Enqueue(policy);

    public void RemoveStructure(long structureId) => Heard.Enqueue(new SimRemoveStructure(structureId));

    public void SetStructureState(SimSetStructureState state) => Heard.Enqueue(state);

    public void SetStructureMoonMiningState(SimSetStructureMoonMiningState state) => Heard.Enqueue(state);

    public void UpsertMoonChunk(SimUpsertMoonChunk chunk) => Heard.Enqueue(chunk);

    public void RemoveMoonChunk(SimRemoveMoonChunk removal) => Heard.Enqueue(removal);

    public void PlaceDisruptor(SimPlaceDisruptor disruptor) => Heard.Enqueue(disruptor);

    public void SetDisruptorActive(long deployableId, bool active) => Heard.Enqueue(new SimSetDisruptorActive(deployableId, active));

    public void PlaceAnalysisBeacon(SimPlaceAnalysisBeacon beacon) => Heard.Enqueue(beacon);

    public void SetSlimField(long itemId, string fieldName, SimSlimValue value) => RecordSlimField(new SimSetSlimField(itemId, fieldName, value));

    public void SetSlimFieldForSession(long itemId, string fieldName, SimSlimValue value, ulong recipient) =>
        RecordSlimField(new SimSetSlimField(itemId, fieldName, value, recipient));

    private void RecordSlimField(SimSetSlimField field)
    {
        if (!IsConnected)
            return;
        if (FailNextSlimField)
        {
            FailNextSlimField = false;
            throw new InvalidOperationException("test simulation rejected a slim field update");
        }
        Heard.Enqueue(field);
    }

    public Task<bool> TrySetSlimFieldAsync(long itemId, string fieldName, SimSlimValue value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected)
            return Task.FromResult(false);
        SetSlimField(itemId, fieldName, value);
        return Task.FromResult(true);
    }

    public Action<SimGetSceneBody>? SceneBodyRequested { get; set; }

    public Task<SimGetSceneBodyReply> GetSceneBodyAsync(SimGetSceneBody request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Heard.Enqueue(request);
        SceneBodyRequested?.Invoke(request);
        var body = Heard.LastOrDefault(message => message is SimPlaceStructure placement && placement.StructureId == request.ItemId
            || message is SimRemoveStructure removal && removal.StructureId == request.ItemId) as SimPlaceStructure;
        return Task.FromResult(body is null
            ? new SimGetSceneBodyReply(request.RequestId, request.Scene, request.ItemId, 0, 0, 0, [], "SCENE_BODY_NOT_FOUND")
            : new SimGetSceneBodyReply(request.RequestId, request.Scene, request.ItemId, body.TypeId, body.GroupId, 65, body.Position, null));
    }

    public void SetAnalysisBeaconState(long deployableId, SimAnalysisBeaconState state) => Heard.Enqueue(new SimSetAnalysisBeaconState(deployableId, state));

    public void PlaceInhibitor(SimPlaceInhibitor inhibitor) => Heard.Enqueue(inhibitor);
    public void PlaceCynoBeacon(SimPlaceCynoBeacon beacon) => Heard.Enqueue(beacon);

    public void RemoveCynoBeacon(int solarSystemId, long structureBeaconId) => Heard.Enqueue(new SimRemoveCynoBeacon(solarSystemId, structureBeaconId));

    public void PlaceObservatory(SimPlaceObservatory observatory) => Heard.Enqueue(observatory);
    public void PlaceControlTower(SimPlaceControlTower tower) => Heard.Enqueue(tower);

    /// <summary>What a force field placement is answered with: empty (in the scene) or a reason.</summary>
    public string ForceFieldPlacementReason { get; set; } = "";

    /// <summary>What a force field removal is answered with: empty (taken out) or a reason.</summary>
    public string ForceFieldRemovalReason { get; set; } = "";

    /// <summary>The answers to the next removals, in order, before <see cref="ForceFieldRemovalReason"/> is used: a test makes the simulation refuse a removal, then take it.</summary>
    public Queue<string> ForceFieldRemovalAnswers { get; } = new();

    /// <summary>A hold a test sets for the next force field placement: the placement reaches the scene (is recorded) only after this task completes.</summary>
    public Task? ForceFieldPlacementHold { get; set; }

    /// <summary>Completed when the next force field placement arrives at the scene, before its hold.</summary>
    public TaskCompletionSource? ForceFieldPlacementArrived { get; set; }

    public async Task<SimForceFieldPlaced> PlaceForceFieldAsync(SimPlaceForceField field, CancellationToken cancellationToken = default)
    {
        if (ForceFieldPlacementArrived is { } arrived)
        {
            ForceFieldPlacementArrived = null;
            arrived.TrySetResult();
        }
        if (ForceFieldPlacementHold is { } hold)
        {
            ForceFieldPlacementHold = null;
            await hold;
        }
        Heard.Enqueue(field);
        return new SimForceFieldPlaced(field.FieldId, ForceFieldPlacementReason);
    }

    public Task<SimForceFieldRemoved> RemoveForceFieldAsync(SimRemoveForceField removal, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(removal);
        var reason = ForceFieldRemovalAnswers.Count > 0 ? ForceFieldRemovalAnswers.Dequeue() : ForceFieldRemovalReason;
        return Task.FromResult(new SimForceFieldRemoved(removal.TowerId, reason));
    }

    public void SetForceFieldAccess(SimSetForceFieldAccess access) => Heard.Enqueue(access);

    public void SetShipForceFieldPassword(SimShipForceFieldPassword password) => Heard.Enqueue(password);
    public void SetSentryPolicy(SimSentryPolicy policy) => Heard.Enqueue(policy);
    public void SetSentryBattery(SimSentryBattery battery) => Heard.Enqueue(battery);
    public void SetSentryPilot(SimSentryPilot pilot) => Heard.Enqueue(pilot);
    public void PlaceDeadspacePocket(SimPlaceDeadspacePocket pocket) => Heard.Enqueue(pocket);
    public Task<bool> PlaceDeadspacePocketAsync(SimPlaceDeadspacePocket pocket, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PlaceDeadspacePocket(pocket);
        return Task.FromResult(true);
    }
    public void PlaceAccelerationGate(SimPlaceAccelerationGate gate) => Heard.Enqueue(gate);
    public Task<bool> PlaceAccelerationGateAsync(SimPlaceAccelerationGate gate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PlaceAccelerationGate(gate);
        return Task.FromResult(true);
    }
    public void PlaceCapturePoint(SimPlaceCapturePoint point) => Heard.Enqueue(point);
    public void PlaceBattlefieldScoreboard(SimPlaceBattlefieldScoreboard scoreboard) => Heard.Enqueue(scoreboard);

    public void RemoteDecloakPing(int solarSystemId, long observatoryId) => Heard.Enqueue(new SimRemoteDecloakPing(solarSystemId, observatoryId));

    public void Destroy(long shipId, SimCredit credit) => Heard.Enqueue(new SimDestroy(shipId, credit));

    public void Report(SimMessage message) => Received?.Invoke(message);

    public Task SetHeatProfileAsync(ulong sessionId, SimHeatProfile profile, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(new SimSetHeatProfile(sessionId, profile));
        return Task.CompletedTask;
    }

    public Task SetModuleOverheatAsync(ulong sessionId, long moduleId, bool active, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(new SimSetModuleOverheat(sessionId, moduleId, active));
        return Task.CompletedTask;
    }

    public Task OfflineModuleAsync(ulong sessionId, long moduleId, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(new SimSetModuleOffline(sessionId, moduleId));
        return Task.CompletedTask;
    }

    public Task SetRackOverheatAsync(ulong sessionId, int rack, bool active, CancellationToken cancellationToken = default)
    {
        Heard.Enqueue(new SimSetRackOverheat(sessionId, rack, active));
        return Task.CompletedTask;
    }

    public Task<string?> EnterAsync(SimEnter enter, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new SimUnavailableException("the simulation is not running");
        }
        OnEnter?.Invoke(enter);
        Heard.Enqueue(enter);
        return Task.FromResult(EnterAnswer);
    }

    public string? ControlAnswer { get; set; }

    public Task<string?> ControlStructureAsync(SimControlStructure control, CancellationToken cancellationToken = default)
    {
        if (!IsConnected) throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(control);
        return Task.FromResult(ControlAnswer);
    }

    /// <summary>What a targeting order is answered with.</summary>
    public CommandReply TargetAnswer { get; set; } = new(true, 0, null) { Pending = true };

    /// <summary>When set, a targeting order fails as it does when the link to the simulation breaks.</summary>
    public bool TargetsUnavailable { get; set; }

    /// <summary>When set, a targeting order is not answered until the test completes it.</summary>
    public TaskCompletionSource? TargetGate { get; set; }

    /// <summary>What a scan-target query (command 27) is answered with: the targets the scene holds.</summary>
    public IReadOnlyList<SimScanTarget> ScanTargetsAnswer { get; set; } = [];

    /// <summary>What a directional scan (command 28) is answered with: what the scene has that a cone can see.</summary>
    public IReadOnlyList<SimDirectionalTarget> DirectionalAnswer { get; set; } = [];

    public TaskCompletionSource? PositionOfCommandStarted { get; set; }
    public TaskCompletionSource? PositionOfCommandRelease { get; set; }

    public Task<CommandReply> CommandAsync(ulong sessionId, byte code, double[] args, CancellationToken cancellationToken = default)
    {
        if (code == SimCommands.Dock && !IsConnected)
            throw new SimUnavailableException("the simulation is not running");
        Heard.Enqueue(new SimCommand(sessionId, code, args));
        if (code == SimCommands.ReuseConcord)
            return Task.FromResult(new CommandReply(true, 0, null));
        if (code == SimCommands.ConfirmTether)
        {
            var repairs = _tetherRepairs.TryGetValue(sessionId, out var repairing) && repairing;
            return Task.FromResult(new CommandReply(true, repairs ? 2 : 1, null));
        }
        if (code == SimCommands.DirectionalScan)
        {
            return Task.FromResult(new CommandReply(true, 0, null) { DirectionalTargets = DirectionalAnswer });
        }
        if (code == SimCommands.ScanTargets)
        {
            return Task.FromResult(new CommandReply(true, 0, null) { ScanTargets = ScanTargetsAnswer });
        }
        if (code is >= SimCommands.AddTarget and <= SimCommands.GetTargeters)
        {
            if (TargetsUnavailable)
            {
                throw new SimUnavailableException("the link to the simulation broke");
            }
            return TargetGate is { } gate ? gate.Task.ContinueWith(_ => TargetAnswer, cancellationToken) : Task.FromResult(TargetAnswer);
        }
        if (code == SimCommands.GetCondition)
        {
            return Task.FromResult(new CommandReply(true, 0, null) { Condition = ConditionAnswer });
        }
        if (code == SimCommands.Heal)
        {
            return Task.FromResult(HealAnswer);
        }
        if (code == SimCommands.Measure)
        {
            return Task.FromResult(new CommandReply(true, 0, null)
            {
                Distance = MeasureForItem is { } byItem && args.Length > 0 ? byItem((long)args[0]) : MeasureAnswer,
            });
        }
        if (code == SimCommands.ResolveWarpTarget)
        {
            return Task.FromResult(WarpTargetAnswer ?? new CommandReply(true, 0, null) { Position = WarpDestinationAnswer });
        }
        if (code == SimCommands.DropPoint)
        {
            return Task.FromResult(new CommandReply(true, 0, null) { Position = DropPointAnswer(sessionId, args[0]) });
        }
        if (code == SimCommands.PositionOf)
        {
            return PositionOfAsync(args, cancellationToken);
        }
        if (code == SimCommands.Jump && JumpHandler is { } jumpHandler)
        {
            return jumpHandler(new SimCommand(sessionId, code, args), cancellationToken);
        }
        if (code == SimCommands.OpenBridge && OpenBridgeHandler is { } openBridgeHandler)
        {
            return openBridgeHandler(new SimCommand(sessionId, code, args), cancellationToken);
        }
        if (code == SimCommands.BridgeJump && BridgeJumpHandler is { } bridgeJumpHandler)
        {
            return bridgeJumpHandler(new SimCommand(sessionId, code, args), cancellationToken);
        }
        if (code == SimCommands.ConduitJump && ConduitJumpHandler is { } conduitJumpHandler)
        {
            return conduitJumpHandler(new SimCommand(sessionId, code, args), cancellationToken);
        }
        if (code is SimCommands.WarpTo or SimCommands.WarpToPoint or SimCommands.AccelerationGateTransit)
        {
            var answer = WarpReplyForSession?.Invoke(sessionId) ?? WarpAnswer;
            if (answer.Accepted)
            {
                Say(new SimAccepted(sessionId, code, answer.At));
                WarpAcceptedBeforeReply?.Invoke(sessionId);
            }
            return Task.FromResult(answer);
        }
        return Task.FromResult(code switch { SimCommands.Jump => JumpAnswer, SimCommands.CynoJump or SimCommands.OpenBridge or SimCommands.BridgeJump or SimCommands.ConduitJump => CynoJumpAnswer, _ => DockAnswer });
    }

    public Func<long, CommandReply?>? PositionReplyOverride { get; set; }

    private async Task<CommandReply> PositionOfAsync(double[] args, CancellationToken cancellationToken)
    {
        PositionOfCommandStarted?.TrySetResult();
        if (PositionOfCommandRelease is { } release)
            await release.Task.WaitAsync(cancellationToken);
        var targetId = (long)args[0];
        if (PositionReplyOverride?.Invoke(targetId) is { } answer) return answer;
        return new CommandReply(true, 0, null)
        {
            Position = PositionAnswers.GetValueOrDefault(targetId, [0, 0, 0]),
            Direction = PositionDirectionAnswers.GetValueOrDefault(targetId, [1, 0, 0]),
            Radius = PositionRadiusAnswers.GetValueOrDefault(targetId),
        };
    }

    /// <summary>How far a wreck or can is said to be (null: there is none).</summary>
    public double? MeasureAnswer { get; set; } = 100;
    public Func<long, double?>? MeasureForItem { get; set; }

    public IReadOnlyList<double> WarpDestinationAnswer { get; set; } = [1_000_000, 0, 0];

    public Dictionary<long, IReadOnlyList<double>> PositionAnswers { get; } = [];

    public Dictionary<long, IReadOnlyList<double>> PositionDirectionAnswers { get; } = [];

    public Dictionary<long, double?> PositionRadiusAnswers { get; } = [];

    /// <summary>The drop point the simulation answers for a distance ahead of the pilot's ship (the default: along +x).</summary>
    public Func<ulong, double, IReadOnlyList<double>> DropPointAnswer { get; set; } = (_, distance) => [distance, 0, 0];

    /// <summary>What the ship is said to have taken.</summary>
    public SimCondition ConditionAnswer { get; set; } = SimCondition.Full;

    /// <summary>What a heal is answered with.</summary>
    public CommandReply HealAnswer { get; set; } = new(true, 134351527136350000, null);

    /// <summary>What an effect that is started is answered with.</summary>
    public CommandReply ActivateAnswer { get; set; } = new(true, 134351527136350000, null);

    /// <summary>When set, starting an effect is not answered until the test completes it.</summary>
    public TaskCompletionSource? ActivateGate { get; set; }

    /// <summary>When set, starting an effect fails as it does when the link to the simulation breaks.</summary>
    public bool ActivateUnavailable { get; set; }

    public Task<CommandReply> ActivateAsync(ulong sessionId, SimEffect effect, CancellationToken cancellationToken = default)
    {
        if (ActivateUnavailable)
        {
            throw new SimUnavailableException("the link to the simulation broke");
        }
        Heard.Enqueue(new SimActivate(sessionId, effect));
        return ActivateGate is { } gate ? gate.Task.ContinueWith(_ => ActivateAnswer, cancellationToken) : Task.FromResult(ActivateAnswer);
    }

    public void Leave(ulong sessionId, LeaveWhy why) => Heard.Enqueue(new SimLeave(sessionId, why));

    public Task<CommandReply> BindAsync(ulong sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Heard.Enqueue(new SimBind(sessionId));
        return BindHandler?.Invoke(sessionId, cancellationToken) ?? Task.FromResult(new CommandReply(true, 1, null));
    }

    public void UpdateState(ulong sessionId) => Heard.Enqueue(new SimUpdateState(sessionId));

    public void Command(ulong sessionId, byte code, params double[] args) => Heard.Enqueue(new SimCommand(sessionId, code, args));

    public void ShipChanged(ulong sessionId, SimShip ship, double? chargeGJ = null, IReadOnlyList<SimNpcWeapon>? droneWeapons = null) =>
        Heard.Enqueue(new SimShipChanged(sessionId, ship, chargeGJ, droneWeapons));

    public void CrimewatchFlagActive(ulong sessionId, bool isCriminal, long expiresAtUnixMs) =>
        Heard.Enqueue(new SimCrimewatchFlagActive(sessionId, isCriminal, expiresAtUnixMs));

    public void EmpireSentryOffense(ulong sessionId) => Heard.Enqueue(new SimEmpireSentryOffense(sessionId));

    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, bool> _tetherRepairs = new();

    public void Say(SimMessage message)
    {
        if (message is SimTetherChanged tether)
            _tetherRepairs[tether.SessionId] = tether.Repairing;
        Received?.Invoke(message);
    }

    public void Lose() => Lost?.Invoke();
}
