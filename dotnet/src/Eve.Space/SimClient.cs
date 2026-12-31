using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Eve.Space;

/// <summary>
/// The service host's end of the link to the simulation process: it connects to the simulation's socket (and again, after a
/// break), says hello, sends what the host asks and hands back what the simulation says. Requests that are answered (an
/// <c>Enter</c>, a <c>Dock</c>) are awaited; the rest are sent and forgotten.
/// </summary>
public sealed class SimClient : ISimulation, IAsyncDisposable
{
    private static long _nextCorrelatedRequestId;

    /// <summary>Allocates a process-wide ID for correlated simulation requests.</summary>
    public static ulong NextRequestId() => checked((ulong)Interlocked.Increment(ref _nextCorrelatedRequestId));
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<CancellationToken, Task<Stream>> _connect;
    private readonly Action<string>? _log;
    private readonly object _pendingGate = new();
    private readonly Action? _afterConnectionCheck;
    private readonly CancellationTokenSource _stop = new();
    // MaxFrame bounds each frame; 64 queued frames cap retained payload at about 64 MiB.
    internal const int OutboundQueueCapacity = 64;
    private readonly Channel<OutboundFrame> _outbox = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(OutboundQueueCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
    });
    // Kept in channel order under _pendingGate so an overflow reports only frames still queued.
    private readonly Queue<string> _queuedMessageTypes = new(OutboundQueueCapacity);

    /// <summary>One-way messages that found the outbox full. They cannot wait themselves, so they wait here and enter it in order.</summary>
    private readonly Queue<(OutboundFrame Frame, string MessageType)> _oneWayBacklog = new();
    internal const int OneWayBacklogCapacity = 16_384;
    private long _lastRoomMs;

    /// <summary>How long the full outbox may take no message before the simulation counts as stalled and the link is given up.</summary>
    internal TimeSpan OutboundStallLimit { get; set; } = TimeSpan.FromSeconds(30);
    private readonly HashSet<(object Map, object Key)> _requestsWaitingForRoom = new();
    private bool _reportedBackpressure;
    private CancellationTokenSource? _activeSession;
    private SimUnavailableException? _outboundFailure;
    private bool _overloadedLinkLostPending;
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<string?>> _entering = new();
    private readonly ConcurrentDictionary<(Type ReplyType, ulong RequestId), TaskCompletionSource<string?>> _abyssal = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimEnsureAbyssalTracePublishedReply>> _publishingAbyssalTraces = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimRemoveAbyssalTraceReply>> _removingAbyssalTraces = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimRemoveAbyssalParticipantReply>> _removingAbyssalParticipants = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimGetAbyssalParticipantPoseReply>> _abyssalParticipantPoses = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimGetSceneBodyReply>> _sceneBodies = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimGetVisibleShipsReply>> _visibleShips = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimDetonateGhostSiteReply>> _ghostDetonations = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimGetDeploymentBallsReply>> _deploymentBalls = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<SimBatteryPlaced>> _batteryPlacements = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimBatteryTargets>> _batteryTargets = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimBatteryFired>> _batteryFires = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<SimForceFieldPlaced>> _forceFieldPlacements = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<SimForceFieldRemoved>> _forceFieldRemovals = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimReleaseTournamentCutoffReply>> _cutoffReleases = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimRegisterTournamentCutoffReply>> _cutoffRegistrations = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimReadTournamentCutoffReply>> _cutoffReads = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimRegisterTournamentMetricsReply>> _metricsRegistrations = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimReadTournamentMetricsReply>> _metricsReads = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimReadTournamentMetricsV2Reply>> _metricsV2Reads = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimReleaseTournamentMetricsReply>> _metricsReleases = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimQueryTournamentWreckReply>> _tournamentWreckQueries = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimRemoveTournamentWreckReply>> _tournamentWreckRemovals = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimRemoveUnpilotedShipReply>> _unpilotedShipRemovals = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimRemoveSpawnedShipReply>> _spawnedShipRemovals = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimEnterPublicParticipantReply>> _publicEnters = new();
    private readonly ConcurrentDictionary<ulong, Action<SimEnterPublicParticipantReply>> _publicEnterInOrder = new();
    private readonly ConcurrentDictionary<ulong, Func<SimEnterPublicParticipantReply, Task>> _publicEnterInOrderAsync = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimMovePublicParticipantReply>> _publicMoves = new();
    private readonly ConcurrentDictionary<ulong, Action<SimMovePublicParticipantReply>> _publicMoveInOrder = new();
    private readonly ConcurrentDictionary<ulong, Action<SimMoveAbyssalParticipantReply>> _abyssalMoveInOrder = new();
    private readonly ConcurrentDictionary<(ulong Session, byte Code), TaskCompletionSource<CommandReply>> _answered = new();
    // The simulation replies in wire order. Keep abandoned slots until their replies arrive or the link closes.
    private readonly Dictionary<(ulong Session, byte Code), Queue<TaskCompletionSource<CommandReply>>> _orderedCommandReplies = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<SimSpawnReply>> _spawning = new();
    private readonly ConcurrentDictionary<ulong, (TaskCompletionSource<SimChargeAdjusted> Completion, Action<SimChargeAdjusted>? InOrder)> _adjusting = new();
    private Task? _run;
    private volatile bool _connected;
    private TimeSpan _retryDelay = RetryDelay;

    private sealed record OutboundFrame(byte[] Bytes, TaskCompletionSource<bool>? Written);

    public SimClient(Func<CancellationToken, Task<Stream>> connect, Action<string>? log = null)
        : this(connect, log, null)
    {
    }

    /// <summary>A client whose requests wait for an answer for at most <paramref name="requestTimeout"/> (20 seconds by default).</summary>
    public SimClient(Func<CancellationToken, Task<Stream>> connect, Action<string>? log, TimeSpan requestTimeout)
        : this(connect, log, null, requestTimeout)
    {
    }

    internal SimClient(Func<CancellationToken, Task<Stream>> connect, Action<string>? log, Action? afterConnectionCheck)
        : this(connect, log, afterConnectionCheck, DefaultRequestTimeout)
    {
    }

    internal SimClient(Func<CancellationToken, Task<Stream>> connect, Action<string>? log, Action? afterConnectionCheck, TimeSpan requestTimeout)
    {
        _connect = connect;
        _log = log;
        _afterConnectionCheck = afterConnectionCheck;
        _requestTimeout = requestTimeout;
    }

    /// <summary>How long a request waits for the simulation's answer by default.</summary>
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(20);
    private readonly TimeSpan _requestTimeout;

    /// <summary>A client of the simulation listening on a Unix socket.</summary>
    public static SimClient ToUnixSocket(string path, Action<string>? log = null) => ToUnixSocket(path, log, null);

    internal static SimClient ToUnixSocket(string path, Action<string>? log, Action? afterConnectionCheck) => new(async cancellationToken =>
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }, log, afterConnectionCheck);

    /// <summary>A client of a simulation listening on a local TCP endpoint.</summary>
    public static SimClient ToTcpSocket(string address, Action<string>? log = null) => new(async cancellationToken =>
    {
        if (!System.Net.IPEndPoint.TryParse(address, out var endpoint))
            throw new ArgumentException("Expected a TCP endpoint in address:port form.", nameof(address));
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }, log);

    public bool IsConnected => _connected;

    public event Action<SimMessage>? Received;

    public event Action? Lost;

    /// <summary>How long to wait before trying to connect again.</summary>
    public TimeSpan RetryAfter
    {
        get => _retryDelay;
        set => _retryDelay = value;
    }

    /// <summary>Starts connecting (and keeps at it).</summary>
    public void Start() => _run ??= Task.Run(() => RunAsync(_stop.Token));

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var reconnecting = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var stream = await _connect(cancellationToken);
                await ServeAsync(stream, reconnecting, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                // Whatever ended the link, the host connects again: nobody watches this task.
                _log?.Invoke(error is IOException or SocketException or SimLinkException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException
                    ? $"the simulation link: {error.Message}"
                    : $"the simulation link: {error}");
            }
            if (FailPendingAfterLinkLoss())
            {
                reconnecting = true;
                foreach (var listener in Lost?.GetInvocationList() ?? [])
                {
                    try
                    {
                        ((Action)listener)();
                    }
                    catch (Exception error)
                    {
                        _log?.Invoke($"the simulation link: a listener failed when the link was lost: {error}");
                    }
                }
            }
            try
            {
                await Task.Delay(_retryDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        FailPending();
    }

    internal static async Task<SimMessage> ReadAsync(Stream stream, Memory<byte> header, CancellationToken cancellationToken)
    {
        const uint MoreFragments = 1u << 31;
        MemoryStream? message = null;
        while (true)
        {
            await stream.ReadExactlyAsync(header, cancellationToken);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header.Span);
            var more = (length & MoreFragments) != 0;
            var size = length & ~MoreFragments;
            if (size > SimCodec.MaxFrame)
                throw new SimLinkException(SimLinkError.FrameTooLarge, $"frame of {size} bytes exceeds {SimCodec.MaxFrame}");
            if (!more && message is null)
            {
                var payload = new byte[size];
                await stream.ReadExactlyAsync(payload, cancellationToken);
                return SimCodec.Decode(payload);
            }
            if (size == 0 || (more && size != SimCodec.MaxFrame))
                throw new SimLinkException(SimLinkError.BadValue, "invalid simulation frame fragment");

            message ??= new MemoryStream();
            var offset = checked((int)message.Length);
            message.SetLength((long)offset + size);
            await stream.ReadExactlyAsync(message.GetBuffer().AsMemory(offset, (int)size), cancellationToken);
            if (!more)
                return SimCodec.Decode(message.GetBuffer().AsMemory(0, checked((int)message.Length)));
        }
    }

    private async Task ServeAsync(Stream stream, bool reconnecting, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(uint)];
        SimHelloAck ack;
        using (var hello = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            hello.CancelAfter(HelloTimeout);
            try
            {
                await stream.WriteAsync(SimCodec.Encode(new SimHello(SimCodec.ProtocolVersion)), hello.Token);
                var message = await ReadAsync(stream, header, hello.Token);
                if (message is not SimHelloAck { Version: SimCodec.ProtocolVersion } ready)
                    throw new SimLinkException(SimLinkError.BadValue, $"the simulation answered hello with {message.GetType().Name}");
                ack = ready;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && hello.IsCancellationRequested)
            {
                throw new IOException($"the simulation hello did not complete within {HelloTimeout.TotalSeconds} seconds");
            }
        }
        _log?.Invoke("connected to the simulation");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_pendingGate)
        {
            // whatever was queued for a link that broke is stale
            FailQueuedOutboundsLocked("the simulation link broke before the queued message was written");
            _outboundFailure = null;
            _overloadedLinkLostPending = false;
            _reportedBackpressure = false;
            _lastRoomMs = Environment.TickCount64;
            _activeSession = session;
            _connected = true;
        }
        var writer = Task.Run(async () =>
        {
            while (await _outbox.Reader.WaitToReadAsync(session.Token))
            {
                OutboundFrame? outbound;
                lock (_pendingGate)
                {
                    if (session.IsCancellationRequested)
                        break;
                    if (!TryDequeueLocked(out outbound))
                        continue;
                }
                try
                {
                    await stream.WriteAsync(outbound.Bytes, session.Token);
                    outbound.Written?.TrySetResult(true);
                }
                catch (Exception error)
                {
                    outbound.Written?.TrySetException(new SimUnavailableException($"the link to the simulation broke before the frame was written: {error.Message}"));
                    session.Cancel();
                    throw;
                }
            }
        }, session.Token);
        try
        {
            if (reconnecting)
                Announce(ack);
            while (true)
            {
                var message = await ReadAsync(stream, header, session.Token);
                var name = message.GetType().Name;
                _readState = new ReadState(name, Environment.TickCount64, Handling: true);
                await DispatchAsync(message);
                _readState = new ReadState(name, Environment.TickCount64, Handling: false);
                if (writer.IsFaulted)
                {
                    await writer;
                }
            }
        }
        finally
        {
            await session.CancelAsync();
            try
            {
                await writer;
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
            finally
            {
                lock (_pendingGate)
                    _activeSession = null;
            }
        }
    }

    /// <summary>Tells every listener. One that fails is logged: its mistake is not the link's, and the others still hear the message.</summary>
    internal void Announce(SimMessage message)
    {
        foreach (var listener in Delegate.EnumerateInvocationList(Received))
        {
            try
            {
                listener(message);
            }
            catch (Exception error)
            {
                _log?.Invoke($"the simulation link: a listener failed on {message.GetType().Name}: {error}");
            }
        }
    }

    private void Dispatch(SimMessage message)
    {
        switch (message)
        {
            case SimEnterReply reply:
                if (_entering.TryRemove(reply.SessionId, out var entering))
                {
                    entering.TrySetResult(reply.Error);
                }
                break;
            case SimSpawnReply spawned:
                if (_spawning.TryRemove(spawned.RequestId, out var spawning))
                {
                    spawning.TrySetResult(spawned);
                }
                break;
            case SimEnsureAbyssalSceneReply reply:
                CompleteAbyssal(reply);
                break;
            case SimEnsureAbyssalSceneObjectReply reply:
                CompleteAbyssal(reply);
                break;
            case SimEnsureAbyssalEnvironmentObjectReply reply:
                CompleteAbyssal(reply.RequestId, typeof(SimEnsureAbyssalEnvironmentObjectReply), reply.Error);
                break;
            case SimRefreshAbyssalNpcReply reply:
                CompleteAbyssal(reply.RequestId, typeof(SimRefreshAbyssalNpcReply), reply.Error);
                break;
            case SimEnsureAbyssalRewardCacheReply reply:
                CompleteAbyssal(reply.RequestId, typeof(SimEnsureAbyssalRewardCacheReply), reply.Error);
                break;
            case SimEnsureAbyssalLootContainerReply reply:
                CompleteAbyssal(reply.RequestId, typeof(SimEnsureAbyssalLootContainerReply), reply.Error);
                break;
            case SimMoveAbyssalParticipantReply reply:
                if (_abyssalMoveInOrder.TryGetValue(reply.RequestId, out var beforeMovementNotifications))
                {
                    try
                    {
                        beforeMovementNotifications(reply);
                    }
                    catch (Exception error)
                    {
                        _log?.Invoke($"Abyssal SessionChange for move {reply.RequestId} failed: {error.Message}");
                        reply = reply with { Error = $"ABYSSAL_SESSION_HANDOFF_FAILED: {error.Message}" };
                    }
                }
                CompleteAbyssal(reply);
                break;
            case SimRebindAbyssalSessionReply reply:
                CompleteAbyssal(reply);
                break;
            case SimRemoveAbyssalSceneReply reply:
                CompleteAbyssal(reply);
                break;
            case SimEnsureAbyssalTracePublishedReply reply when _publishingAbyssalTraces.TryRemove(reply.RequestId, out var publishingTrace):
                publishingTrace.TrySetResult(reply);
                break;
            case SimEnsureAbyssalTracePublishedReply:
                break;
            case SimRemoveAbyssalTraceReply reply when _removingAbyssalTraces.TryRemove(reply.RequestId, out var removingTrace):
                removingTrace.TrySetResult(reply);
                break;
            case SimRemoveAbyssalTraceReply:
                break;
            case SimRemoveAbyssalParticipantReply reply when _removingAbyssalParticipants.TryRemove(reply.RequestId, out var removingParticipant):
                removingParticipant.TrySetResult(reply);
                break;
            case SimRemoveAbyssalParticipantReply:
                break;
            case SimEnsureTournamentBeaconReply reply:
                CompleteAbyssal(reply.RequestId, typeof(SimEnsureTournamentBeaconReply), reply.Error); break;
            case SimRemoveTournamentBeaconReply reply:
                CompleteAbyssal(reply.RequestId, typeof(SimRemoveTournamentBeaconReply), reply.Error); break;
            case SimReleaseTournamentCutoffReply reply when _cutoffReleases.TryRemove(reply.RequestId, out var release):
                release.TrySetResult(reply); break;
            case SimReleaseTournamentCutoffReply: break;
            case SimRegisterTournamentCutoffReply reply when _cutoffRegistrations.TryRemove(reply.RequestId, out var registration):
                registration.TrySetResult(reply); break;
            case SimRegisterTournamentCutoffReply: break;
            case SimReadTournamentCutoffReply reply when _cutoffReads.TryRemove(reply.RequestId, out var cutoff):
                cutoff.TrySetResult(reply); break;
            case SimReadTournamentCutoffReply: break;
            case SimRegisterTournamentMetricsReply reply when _metricsRegistrations.TryRemove(reply.RequestId, out var metricRegistration): metricRegistration.TrySetResult(reply); break;
            case SimRegisterTournamentMetricsReply: break;
            case SimReadTournamentMetricsReply reply when _metricsReads.TryRemove(reply.RequestId, out var metricRead): metricRead.TrySetResult(reply); break;
            case SimReadTournamentMetricsReply: break;
            case SimReadTournamentMetricsV2Reply reply when _metricsV2Reads.TryRemove(reply.RequestId, out var metricV2Read): metricV2Read.TrySetResult(reply); break;
            case SimReadTournamentMetricsV2Reply: break;
            case SimReleaseTournamentMetricsReply reply when _metricsReleases.TryRemove(reply.RequestId, out var metricRelease): metricRelease.TrySetResult(reply); break;
            case SimReleaseTournamentMetricsReply: break;
            case SimQueryTournamentWreckReply reply when _tournamentWreckQueries.TryRemove(reply.RequestId, out var wreckQuery):
                wreckQuery.TrySetResult(reply); break;
            case SimQueryTournamentWreckReply: break;
            case SimRemoveTournamentWreckReply reply when _tournamentWreckRemovals.TryRemove(reply.RequestId, out var wreckRemoval):
                wreckRemoval.TrySetResult(reply); break;
            case SimRemoveTournamentWreckReply: break;
            case SimRemoveUnpilotedShipReply reply when _unpilotedShipRemovals.TryRemove(reply.RequestId, out var unpilotedRemoval):
                unpilotedRemoval.TrySetResult(reply); break;
            case SimRemoveUnpilotedShipReply: break;
            case SimRemoveSpawnedShipReply reply when _spawnedShipRemovals.TryRemove(reply.RequestId, out var spawnedRemoval):
                spawnedRemoval.TrySetResult(reply); break;
            case SimRemoveSpawnedShipReply: break;
            case SimEnterPublicParticipantReply reply when _publicEnters.TryRemove(reply.RequestId, out var publicEnter):
                if (_publicEnterInOrder.TryRemove(reply.RequestId, out var beforeEntryMessages)) beforeEntryMessages(reply);
                publicEnter.TrySetResult(reply); break;
            case SimEnterPublicParticipantReply: break;
            case SimMovePublicParticipantReply reply when _publicMoves.TryRemove(reply.RequestId, out var publicMove):
                if (_publicMoveInOrder.TryRemove(reply.RequestId, out var beforeFollowing)) beforeFollowing(reply);
                publicMove.TrySetResult(reply);
                break;
            case SimMovePublicParticipantReply:
                break;
            case SimGetSceneBodyReply reply when _sceneBodies.TryRemove(reply.RequestId, out var bodyRequest):
                bodyRequest.TrySetResult(reply);
                break;
            case SimGetSceneBodyReply:
                break;
            case SimGetVisibleShipsReply reply when _visibleShips.TryRemove(reply.RequestId, out var visibleShips):
                visibleShips.TrySetResult(reply);
                break;
            case SimGetVisibleShipsReply:
                break;
            case SimDetonateGhostSiteReply reply when _ghostDetonations.TryRemove(reply.SiteId, out var detonation):
                detonation.TrySetResult(reply);
                break;
            case SimDetonateGhostSiteReply:
                break;
            case SimGetDeploymentBallsReply reply when _deploymentBalls.TryRemove(reply.RequestId, out var deploymentRequest):
                deploymentRequest.TrySetResult(reply);
                break;
            case SimGetDeploymentBallsReply:
                break;
            case SimBatteryPlaced placed when _batteryPlacements.TryRemove(placed.BatteryId, out var placement):
                placement.TrySetResult(placed);
                break;
            case SimBatteryPlaced:
                break;
            case SimBatteryTargets targets when _batteryTargets.TryRemove(targets.RequestId, out var order):
                order.TrySetResult(targets);
                break;
            case SimBatteryTargets:
                break;
            case SimBatteryFired fired when _batteryFires.TryRemove(fired.RequestId, out var fire):
                fire.TrySetResult(fired);
                break;
            case SimBatteryFired:
                break;
            case SimForceFieldPlaced placed when _forceFieldPlacements.TryRemove(placed.FieldId, out var fieldPlacement):
                fieldPlacement.TrySetResult(placed);
                break;
            case SimForceFieldPlaced:
                break;
            case SimForceFieldRemoved removed when _forceFieldRemovals.TryRemove(removed.TowerId, out var fieldRemoval):
                fieldRemoval.TrySetResult(removed);
                break;
            case SimForceFieldRemoved:
                break;
            case SimGetAbyssalParticipantPoseReply reply when _abyssalParticipantPoses.TryRemove(reply.RequestId, out var poseRequest):
                poseRequest.TrySetResult(reply);
                break;
            case SimGetAbyssalParticipantPoseReply:
                break;
            case SimChargeAdjusted adjusted:
                if (_adjusting.TryRemove(adjusted.RequestId, out var adjusting))
                {
                    adjusting.InOrder?.Invoke(adjusted);
                    adjusting.Completion.TrySetResult(adjusted);
                }
                break;
            case SimAccepted accepted when _answered.TryRemove((accepted.SessionId, accepted.Command), out var accepting):
                if (accepted.Command is SimCommands.WarpTo or SimCommands.WarpToPoint or SimCommands.AccelerationGateTransit)
                    Announce(accepted);
                accepting.TrySetResult(new CommandReply(true, accepted.At, null));
                break;
            case SimPosition position when TryTakeCommandReply((position.SessionId, position.Command), out var resolving):
                resolving.TrySetResult(new CommandReply(true, 0, null)
                {
                    Position = position.Position,
                    Direction = position.Direction ?? [],
                    Radius = position.Radius,
                });
                break;
            case SimPosition:
                Unmatched(message); break; // nobody is waiting for it
            case SimScanTargets scan when TryTakeCommandReply((scan.SessionId, scan.Command), out var scanning):
                scanning.TrySetResult(new CommandReply(true, 0, null) { ScanTargets = scan.Targets });
                break;
            case SimScanTargets:
                Unmatched(message); break; // nobody is waiting for it
            case SimDirectionalTargets directional when TryTakeCommandReply((directional.SessionId, directional.Command), out var sweeping):
                sweeping.TrySetResult(new CommandReply(true, 0, null) { DirectionalTargets = directional.Targets });
                break;
            case SimDirectionalTargets:
                Unmatched(message); break; // nobody is waiting for it
            case SimRefused refused when TryTakeCommandReply((refused.SessionId, refused.Command), out var refusing):
                refusing.TrySetResult(new CommandReply(false, 0, refused.Reason)
                {
                    Reactivation = refused.Reactivation,
                    CloakBlockingModuleType = refused.CloakBlockingModuleType,
                    JumpCapacitor = refused.JumpCapacitor,
                });
                break;
            case SimAccepted { Command: SimCommands.DepartNpcIfNotTackled }:
            case SimRefused { Command: SimCommands.DepartNpcIfNotTackled }:
                // The session field in this host command is a request ID, even after its waiter times out.
                break;
            case SimApproaching approaching when _answered.TryRemove((approaching.SessionId, approaching.Command), out var approach):
                approach.TrySetResult(new CommandReply(false, 0, null, approaching.Distance));
                break;
            case SimApproaching:
                Unmatched(message); break; // nobody is waiting for it
            case SimJumping jumping when _answered.TryRemove((jumping.SessionId, jumping.Command), out var jump):
                jump.TrySetResult(new CommandReply(true, 0, null, null, jumping.DestinationSystem, jumping.DestinationGate));
                break;
            case SimJumping:
                Unmatched(message); break; // nobody is waiting for it
            case SimTargets targets when TryTakeCommandReply((targets.SessionId, targets.Command), out var answering):
                answering.TrySetResult(new CommandReply(true, 0, null) { Targets = targets.Targets, Pending = targets.Pending });
                break;
            case SimTargets:
                Unmatched(message); break; // nobody is waiting for it
            case SimConditionReply reply when TryTakeCommandReply((reply.SessionId, reply.Command), out var asked):
                asked.TrySetResult(new CommandReply(true, 0, null) { Condition = reply.Condition });
                break;
            case SimConditionReply:
                Unmatched(message); break; // nobody is waiting for it
            case SimTargetRefused refused when _answered.TryRemove((refused.SessionId, refused.Command), out var refusing):
                refusing.TrySetResult(new CommandReply(false, 0, refused.Reason) { TargetType = refused.TargetType, DesiredRange = refused.DesiredRange, ActualDistance = refused.ActualDistance, SourceShip = refused.SourceShip });
                break;
            case SimTargetRefused:
                Unmatched(message); break; // nobody is waiting for it
            case SimContainerPlaced placed when TryTakeCommandReply((placed.SessionId, SimCommands.PlaceContainer), out var placing):
                placing.TrySetResult(new CommandReply(true, 0, null) { Position = placed.Position, Direction = placed.Direction });
                break;
            case SimContainerPlaced:
                Unmatched(message); break; // nobody is waiting for it
            case SimDroneResults results when _answered.TryRemove((results.SessionId, SimDroneCommands.Key(results.Command)), out var droning):
                droning.TrySetResult(new CommandReply(true, 0, null) { Drones = results.Results });
                break;
            case SimDroneResults:
                Unmatched(message); break; // nobody is waiting for it
            case SimFighterResults fighters when _answered.TryRemove((fighters.SessionId, SimFighterOrders.Key(fighters.Command)), out var ordering):
                ordering.TrySetResult(new CommandReply(true, 0, null) { Fighters = fighters.Results });
                break;
            case SimFighterResults:
                Unmatched(message); break; // nobody is waiting for it
            case SimMeasured measured when TryTakeCommandReply((measured.SessionId, measured.Command), out var measuring):
                measuring.TrySetResult(new CommandReply(true, 0, null) { Distance = measured.Distance });
                break;
            case SimMeasured:
                Unmatched(message); break; // nobody is waiting for it
            default:
                Announce(message);
                break;
        }
    }

    private async Task DispatchAsync(SimMessage message)
    {
        if (message is SimEnterPublicParticipantReply reply &&
            _publicEnterInOrderAsync.TryRemove(reply.RequestId, out var beforeFollowingMessages) &&
            _publicEnters.TryRemove(reply.RequestId, out var publicEnter))
        {
            try
            {
                await beforeFollowingMessages(reply).ConfigureAwait(false);
                publicEnter.TrySetResult(reply);
            }
            catch (Exception error)
            {
                publicEnter.TrySetException(error);
            }
            return;
        }
        Dispatch(message);
    }

    private void FailPending()
    {
        lock (_pendingGate)
        {
            _connected = false;
            _activeSession = null;
            FailQueuedOutboundsLocked("the simulation link closed before the queued message was written");
            FailPendingLocked();
        }
    }

    private bool FailPendingAfterLinkLoss()
    {
        lock (_pendingGate)
        {
            if (!_connected && !_overloadedLinkLostPending)
                return false;
            _connected = false;
            _activeSession = null;
            _overloadedLinkLostPending = false;
            FailQueuedOutboundsLocked("the simulation link broke before the queued message was written");
            FailPendingLocked();
            return true;
        }
    }

    private void FailQueuedOutboundsLocked(string message)
    {
        while (TryDequeueLocked(out var outbound))
            outbound.Written?.TrySetException(new SimUnavailableException(message));
    }

    private bool TryDequeueLocked([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out OutboundFrame? outbound)
    {
        if (!_outbox.Reader.TryRead(out outbound))
            return false;
        _queuedMessageTypes.Dequeue();
        _lastRoomMs = Environment.TickCount64;
        // The place goes to the backlog first, so that nothing overtakes a one-way message.
        if (_oneWayBacklog.TryDequeue(out var waiting))
            TryWriteLocked(waiting.Frame, waiting.MessageType);
        return true;
    }

    private bool TryWriteLocked(OutboundFrame outbound, string messageType)
    {
        if (!_outbox.Writer.TryWrite(outbound))
            return false;
        _queuedMessageTypes.Enqueue(messageType);
        return true;
    }

    private void FailPendingLocked()
    {
        foreach (var request in _publishingAbyssalTraces.Keys)
            if (_publishingAbyssalTraces.TryRemove(request, out var publishingTrace)) publishingTrace.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _removingAbyssalTraces.Keys)
            if (_removingAbyssalTraces.TryRemove(request, out var removingTrace)) removingTrace.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _removingAbyssalParticipants.Keys)
            if (_removingAbyssalParticipants.TryRemove(request, out var removingParticipant)) removingParticipant.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _abyssalParticipantPoses.Keys)
            if (_abyssalParticipantPoses.TryRemove(request, out var participantPose)) participantPose.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _publicEnters.Keys)
            if (_publicEnters.TryRemove(request, out var entry)) entry.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _publicMoves.Keys)
            if (_publicMoves.TryRemove(request, out var move)) move.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _cutoffReleases.Keys)
            if (_cutoffReleases.TryRemove(request, out var release)) release.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _cutoffRegistrations.Keys)
            if (_cutoffRegistrations.TryRemove(request, out var registration)) registration.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _cutoffReads.Keys)
            if (_cutoffReads.TryRemove(request, out var cutoff)) cutoff.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _metricsRegistrations.Keys)
            if (_metricsRegistrations.TryRemove(request, out var registration)) registration.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _metricsReads.Keys)
            if (_metricsReads.TryRemove(request, out var read)) read.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _metricsV2Reads.Keys)
            if (_metricsV2Reads.TryRemove(request, out var readV2)) readV2.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _metricsReleases.Keys)
            if (_metricsReleases.TryRemove(request, out var release)) release.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _tournamentWreckQueries.Keys)
            if (_tournamentWreckQueries.TryRemove(request, out var query)) query.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _tournamentWreckRemovals.Keys)
            if (_tournamentWreckRemovals.TryRemove(request, out var removal)) removal.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _unpilotedShipRemovals.Keys)
            if (_unpilotedShipRemovals.TryRemove(request, out var removal)) removal.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _spawnedShipRemovals.Keys)
            if (_spawnedShipRemovals.TryRemove(request, out var removal)) removal.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _sceneBodies.Keys)
        {
            if (_sceneBodies.TryRemove(request, out var pending))
                pending.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        }
        foreach (var request in _deploymentBalls.Keys)
            if (_deploymentBalls.TryRemove(request, out var pending)) pending.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _ghostDetonations.Keys)
            if (_ghostDetonations.TryRemove(request, out var detonation)) detonation.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var request in _visibleShips.Keys)
            if (_visibleShips.TryRemove(request, out var pending)) pending.TrySetException(new SimUnavailableException("the link to the simulation broke"));
        foreach (var session in _entering.Keys)
        {
            if (_entering.TryRemove(session, out var pending))
            {
                pending.TrySetException(new SimUnavailableException("the link to the simulation broke"));
            }
        }
        foreach (var request in _spawning.Keys)
        {
            if (_spawning.TryRemove(request, out var pending))
            {
                pending.TrySetException(new SimUnavailableException("the link to the simulation broke"));
            }
        }
        foreach (var key in _answered.Keys)
        {
            if (_answered.TryRemove(key, out var pending))
            {
                pending.TrySetException(new SimUnavailableException("the link to the simulation broke"));
            }
        }
        foreach (var replies in _orderedCommandReplies.Values)
        {
            foreach (var pending in replies)
            {
                if (!pending.Task.IsCompleted)
                    pending.TrySetException(new SimUnavailableException("the link to the simulation broke"));
            }
        }
        _orderedCommandReplies.Clear();
        foreach (var request in _adjusting.Keys)
        {
            if (_adjusting.TryRemove(request, out var pending))
            {
                pending.Completion.TrySetException(new SimUnavailableException("the link to the simulation broke"));
            }
        }
        foreach (var key in _abyssal.Keys)
        {
            if (_abyssal.TryRemove(key, out var pending))
            {
                pending.TrySetException(new SimUnavailableException("the link to the simulation broke"));
            }
        }
    }

    private static byte[] EncodeOutbound(SimMessage message)
    {
        var frame = SimCodec.Encode(message);
        var payloadLength = frame.Length - sizeof(uint);
        if (payloadLength > SimCodec.MaxFrame)
            throw new ArgumentException($"outbound frame of {payloadLength} bytes exceeds {SimCodec.MaxFrame}", nameof(message));
        return frame;
    }

    private string DescribeFullQueueLocked(string messageType)
    {
        var queued = string.Join(", ", _queuedMessageTypes.GroupBy(type => type).Select(group => $"{group.Key}={group.Count()}"));
        return $"outbound queue is full ({OutboundQueueCapacity} frames) while enqueueing {messageType}; queued: {queued}";
    }

    private void Send(SimMessage message)
    {
        SimUnavailableException failure;
        CancellationTokenSource? sessionToCancel;
        lock (_pendingGate)
        {
            if (!_connected)
                return; // nobody is there to hear it
            var messageType = message.GetType().Name;
            var outbound = new OutboundFrame(EncodeOutbound(message), null);
            if (TryWriteLocked(outbound, messageType))
                return;
            // A burst or a short pause of the simulation is no reason to take every pilot out of space.
            if (_oneWayBacklog.Count < OneWayBacklogCapacity && Environment.TickCount64 - _lastRoomMs < OutboundStallLimit.TotalMilliseconds)
            {
                _oneWayBacklog.Enqueue((outbound, messageType));
                return;
            }

            failure = new SimUnavailableException(DescribeFullQueueLocked(messageType));
            _outboundFailure = failure;
            _connected = false;
            _overloadedLinkLostPending = true;
            sessionToCancel = _activeSession;
            FailQueuedOutboundsLocked("the simulation link broke before the queued message was written");
            FailPendingLocked();
        }
        // One-way operations have no result channel; Lost is their recovery signal.
        try
        {
            sessionToCancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _log?.Invoke($"the simulation link: {failure.Message}");
    }

    private async Task<bool> TrySendOneWayAsync(SimMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var written = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_requestTimeout);
        try
        {
            return await QueueOutboundAsync(message, written, deadline.Token).ConfigureAwait(false)
                && await written.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            var seconds = _requestTimeout.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            _log?.Invoke($"{message.GetType().Name} was not written to the simulation within {seconds} seconds; " +
                $"{PendingRequestCount()} requests pending; last answer with no pending request: {_lastUnmatchedAnswer ?? "none"}; read loop: {ReadLoopState()}");
            throw new SimUnavailableException($"{message.GetType().Name} was not written to the simulation within {seconds} seconds");
        }
    }

    public Task<bool> QueueOneWayAsync(SimMessage message, CancellationToken cancellationToken = default) =>
        QueueOutboundAsync(message, null, cancellationToken);

    private async Task<bool> QueueOutboundAsync(
        SimMessage message, TaskCompletionSource<bool>? written, CancellationToken cancellationToken,
        Action? registerReply = null, Action? onQueued = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var outbound = new OutboundFrame(EncodeOutbound(message), written);
        var messageType = message.GetType().Name;
        CancellationTokenSource session;
        CancellationToken sessionToken;
        string? backpressure = null;
        lock (_pendingGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_connected || _activeSession is not { IsCancellationRequested: false } active)
                return false;
            if (TryAdmitLocked())
                return true;
            session = active;
            sessionToken = active.Token;
            if (!_reportedBackpressure && _log is not null)
            {
                _reportedBackpressure = true;
                backpressure = DescribeFullQueueLocked(messageType);
            }
        }

        if (backpressure is not null)
            _log?.Invoke($"the simulation link: waiting for room; {backpressure}");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken);
        try
        {
            while (await _outbox.Writer.WaitToWriteAsync(wait.Token).ConfigureAwait(false))
            {
                lock (_pendingGate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!_connected || _activeSession != session || sessionToken.IsCancellationRequested)
                        return false;
                    if (TryAdmitLocked())
                        return true;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A queued update belongs to this simulation session only.
        }
        cancellationToken.ThrowIfCancellationRequested();
        return false;

        bool TryAdmitLocked()
        {
            if (_queuedMessageTypes.Count == OutboundQueueCapacity)
                return false;
            registerReply?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryWriteLocked(outbound, messageType))
                return false;
            onQueued?.Invoke();
            return true;
        }
    }

    internal static void CancelPending<TKey, TValue, T>(
        object gate, ConcurrentDictionary<TKey, TValue> pending, TKey key, TValue expected,
        TaskCompletionSource<T> completion, CancellationToken cancellationToken) where TKey : notnull
    {
        lock (gate)
        {
            if (TryRemoveExact(pending, key, expected))
                completion.TrySetCanceled(cancellationToken);
        }
    }

    private static bool TryRemoveExact<TKey, TValue>(ConcurrentDictionary<TKey, TValue> pending, TKey key, TValue expected)
        where TKey : notnull =>
        ((ICollection<KeyValuePair<TKey, TValue>>)pending).Remove(new KeyValuePair<TKey, TValue>(key, expected));

    private Task<T> AwaitAsync<TKey, T>(
        ConcurrentDictionary<TKey, TaskCompletionSource<T>> pending,
        TKey session,
        SimMessage request,
        CancellationToken cancellationToken,
        string? duplicateRequestMessage = null)
        where TKey : notnull
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        return AwaitReplyAsync(pending, session, completion, completion, request, cancellationToken,
            duplicateRequestMessage ?? $"session {session} already has a request of this kind waiting");
    }

    private async Task<T> AwaitReplyAsync<TKey, TValue, T>(
        ConcurrentDictionary<TKey, TValue> pending, TKey key, TValue entry, TaskCompletionSource<T> completion,
        SimMessage request, CancellationToken cancellationToken, string duplicateRequestMessage,
        bool allowOverlap = false, Action? onQueued = null) where TKey : notnull
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_requestTimeout);
        CancellationTokenRegistration registration = default;
        var reservation = (Map: (object)pending, Key: (object)key);
        var reserved = false;
        var queued = false;
        try
        {
            Task<bool> enqueue;
            CancellationTokenSource session;
            lock (_pendingGate)
            {
                if (_outboundFailure is { } linkFailure)
                    throw linkFailure;
                if (!_connected || _activeSession is not { IsCancellationRequested: false } active)
                    throw new SimUnavailableException("the simulation is not running");
                session = active;
            }
            _afterConnectionCheck?.Invoke();
            lock (_pendingGate)
            {
                if (!_connected || _activeSession != session || session.IsCancellationRequested)
                    throw new SimUnavailableException("the link to the simulation broke before the request was registered");
                if (!allowOverlap)
                {
                    if (pending.ContainsKey(key) || !_requestsWaitingForRoom.Add(reservation))
                        throw DuplicateRequest(pending, duplicateRequestMessage);
                    reserved = true;
                }
                enqueue = QueueOutboundAsync(request, null, deadline.Token, allowOverlap ? null : () =>
                {
                    // A late reply must not match a request that is still waiting for room.
                    _requestsWaitingForRoom.Remove(reservation);
                    reserved = false;
                    if (!pending.TryAdd(key, entry))
                        throw DuplicateRequest(pending, duplicateRequestMessage);
                    registration = cancellationToken.Register(() =>
                        CancelPending(_pendingGate, pending, key, entry, completion, cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();
                }, onQueued);
            }

            queued = await enqueue.ConfigureAwait(false);
            if (!queued)
                completion.TrySetException(new SimUnavailableException("the link to the simulation broke before the request was queued"));
            return await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            CancelPending(_pendingGate, pending, key, entry, completion, cancellationToken);
            var seconds = _requestTimeout.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            var state = queued ? "got no answer from the simulation" : "could not enter the outbound queue";
            _log?.Invoke($"{request.GetType().Name} for {key} {state} within {seconds} seconds; " +
                $"{PendingRequestCount()} requests pending; last answer with no pending request: {_lastUnmatchedAnswer ?? "none"}; read loop: {ReadLoopState()}");
            throw new SimUnavailableException($"{request.GetType().Name} {state} within {seconds} seconds");
        }
        finally
        {
            registration.Dispose();
            lock (_pendingGate)
            {
                if (reserved)
                    _requestsWaitingForRoom.Remove(reservation);
                if (!allowOverlap)
                    TryRemoveExact(pending, key, entry);
                if (onQueued is not null)
                    completion.TrySetCanceled();
            }
        }
    }

    private InvalidOperationException DuplicateRequest(object pending, string message) =>
        ReferenceEquals(pending, _spawning) ? new SimDuplicateRequestException(message) : new InvalidOperationException(message);

    /// <summary>The name of the last answer that matched no pending request: it is written to the log when a request times out.</summary>
    private volatile string? _lastUnmatchedAnswer;

    private void Unmatched(SimMessage message) => _lastUnmatchedAnswer = message.GetType().Name;

    private sealed record ReadState(string Message, long Since, bool Handling);

    /// <summary>What the read loop did last: a stalled handler and a silent simulation leave different entries.</summary>
    private volatile ReadState? _readState;

    private string ReadLoopState()
    {
        if (_readState is not { } state) return "nothing read yet";
        var age = ((Environment.TickCount64 - state.Since) / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        return state.Handling ? $"still handling {state.Message} after {age} seconds" : $"last handled {state.Message} {age} seconds ago";
    }

    /// <summary>How many requests are waiting for an answer, across every kind.</summary>
    private int PendingRequestCount()
    {
        lock (_pendingGate)
            return _orderedCommandReplies.Values.Sum(replies => replies.Count(reply => !reply.Task.IsCompleted))
                + _answered.Count(request => request.Key.Code != SimCommands.PlaceContainer)
                + _entering.Count + _spawning.Count + _abyssal.Count + _abyssalParticipantPoses.Count
                + _sceneBodies.Count + _visibleShips.Count + _deploymentBalls.Count + _ghostDetonations.Count
                + _batteryPlacements.Count + _batteryTargets.Count + _batteryFires.Count + _forceFieldPlacements.Count + _forceFieldRemovals.Count
                + _publicEnters.Count + _publicMoves.Count + _cutoffReads.Count + _cutoffRegistrations.Count + _cutoffReleases.Count
                + _metricsRegistrations.Count + _metricsReads.Count + _metricsV2Reads.Count + _metricsReleases.Count + _tournamentWreckQueries.Count
                + _tournamentWreckRemovals.Count + _unpilotedShipRemovals.Count + _publishingAbyssalTraces.Count + _removingAbyssalTraces.Count
                + _removingAbyssalParticipants.Count;
    }

    private void CompleteAbyssal(SimEnsureAbyssalSceneReply reply) =>
        CompleteAbyssal(reply.RequestId, typeof(SimEnsureAbyssalSceneReply), reply.Error);

    private void CompleteAbyssal(SimEnsureAbyssalSceneObjectReply reply) =>
        CompleteAbyssal(reply.RequestId, typeof(SimEnsureAbyssalSceneObjectReply), reply.Error);

    private void CompleteAbyssal(SimMoveAbyssalParticipantReply reply) =>
        CompleteAbyssal(reply.RequestId, typeof(SimMoveAbyssalParticipantReply), reply.Error);

    private void CompleteAbyssal(SimRebindAbyssalSessionReply reply) =>
        CompleteAbyssal(reply.RequestId, typeof(SimRebindAbyssalSessionReply), reply.Error);

    private void CompleteAbyssal(SimRemoveAbyssalSceneReply reply) =>
        CompleteAbyssal(reply.RequestId, typeof(SimRemoveAbyssalSceneReply), reply.Error);

    private void CompleteAbyssal(ulong requestId, Type replyType, string? error)
    {
        if (_abyssal.TryRemove((replyType, requestId), out var pending)) pending.TrySetResult(error);
    }

    private Task<string?> AwaitAbyssalAsync(ulong requestId, Type replyType, SimMessage request, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<string?>(cancellationToken);
        lock (_pendingGate)
        {
            if (!_connected)
                return Task.FromException<string?>(_outboundFailure ?? new SimUnavailableException("the simulation is not running"));
        }
        if (requestId == 0) throw new ArgumentOutOfRangeException(nameof(requestId));
        return AwaitAsync(
            _abyssal,
            (replyType, requestId),
            request,
            cancellationToken,
            $"Abyssal request {requestId} already has a request of this kind waiting");
    }

    public Task<string?> EnterAsync(SimEnter enter, CancellationToken cancellationToken = default) =>
        AwaitAsync(_entering, enter.SessionId, enter, cancellationToken);

    public Task<string?> EnsureAbyssalSceneAsync(SimEnsureAbyssalScene scene, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(scene.RequestId, typeof(SimEnsureAbyssalSceneReply), scene, cancellationToken);

    public Task<string?> EnsureAirObjectAsync(SimEnsureAirObject request, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(request.RequestId, typeof(SimEnsureAbyssalSceneObjectReply), request, cancellationToken);

    public Task<string?> EnsureAbyssalSceneObjectAsync(SimEnsureAbyssalSceneObject sceneObject, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(sceneObject.RequestId, typeof(SimEnsureAbyssalSceneObjectReply), sceneObject, cancellationToken);

    public Task<string?> EnsureAbyssalEnvironmentObjectAsync(SimEnsureAbyssalEnvironmentObject environment, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(environment.RequestId, typeof(SimEnsureAbyssalEnvironmentObjectReply), environment, cancellationToken);

    public Task<string?> RefreshAbyssalNpcAsync(SimRefreshAbyssalNpc npc, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(npc.RequestId, typeof(SimRefreshAbyssalNpcReply), npc, cancellationToken);

    public Task<string?> EnsureAbyssalRewardCacheAsync(SimEnsureAbyssalRewardCache cache, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(cache.RequestId, typeof(SimEnsureAbyssalRewardCacheReply), cache, cancellationToken);

    public Task<string?> EnsureAbyssalLootContainerAsync(SimEnsureAbyssalLootContainer container, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(container.RequestId, typeof(SimEnsureAbyssalLootContainerReply), container, cancellationToken);

    public Task<string?> MoveAbyssalParticipantAsync(SimMoveAbyssalParticipant move, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(move.RequestId, typeof(SimMoveAbyssalParticipantReply), move, cancellationToken);

    public async Task<string?> MoveAbyssalParticipantInOrderAsync(
        SimMoveAbyssalParticipant move,
        Action<SimMoveAbyssalParticipantReply> beforeFollowingMessages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beforeFollowingMessages);
        if (!move.SessionHandoff) throw new ArgumentException("The move does not require a SessionChange handoff.", nameof(move));
        if (!_abyssalMoveInOrder.TryAdd(move.RequestId, beforeFollowingMessages))
            throw new InvalidOperationException($"move {move.RequestId} already has a handoff");
        try
        {
            return await AwaitAbyssalAsync(move.RequestId, typeof(SimMoveAbyssalParticipantReply), move, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _abyssalMoveInOrder.TryRemove(move.RequestId, out _);
        }
    }

    public Task<string?> RebindAbyssalSessionAsync(SimRebindAbyssalSession rebind, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(rebind.RequestId, typeof(SimRebindAbyssalSessionReply), rebind, cancellationToken);

    public Task<string?> RemoveAbyssalSceneAsync(SimRemoveAbyssalScene scene, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(scene.RequestId, typeof(SimRemoveAbyssalSceneReply), scene, cancellationToken);

    public Task<SimEnsureAbyssalTracePublishedReply> EnsureAbyssalTracePublishedAsync(
        SimEnsureAbyssalTracePublished trace, CancellationToken cancellationToken = default) =>
        AwaitAsync(_publishingAbyssalTraces, trace.RequestId, trace, cancellationToken);

    public Task<SimRemoveAbyssalTraceReply> RemoveAbyssalTraceAsync(
        SimRemoveAbyssalTrace trace, CancellationToken cancellationToken = default) =>
        AwaitAsync(_removingAbyssalTraces, trace.RequestId, trace, cancellationToken);

    public Task<SimRemoveAbyssalParticipantReply> RemoveAbyssalParticipantAsync(
        SimRemoveAbyssalParticipant participant, CancellationToken cancellationToken = default) =>
        AwaitAsync(_removingAbyssalParticipants, participant.RequestId, participant, cancellationToken);

    public Task<string?> EnsureTournamentBeaconAsync(SimEnsureTournamentBeacon request, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(request.RequestId, typeof(SimEnsureTournamentBeaconReply), request, cancellationToken);

    public Task<string?> RemoveTournamentBeaconAsync(SimRemoveTournamentBeacon request, CancellationToken cancellationToken = default) =>
        AwaitAbyssalAsync(request.RequestId, typeof(SimRemoveTournamentBeaconReply), request, cancellationToken);

    public async Task<SimEnterPublicParticipantReply> EnterPublicParticipantInOrderAsync(
        SimEnterPublicParticipant request, Action<SimEnterPublicParticipantReply> beforeFollowingMessages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beforeFollowingMessages);
        if (!_publicEnterInOrder.TryAdd(request.RequestId, beforeFollowingMessages))
            throw new InvalidOperationException($"entry {request.RequestId} already has a handoff");
        try { return await AwaitAsync(_publicEnters, request.RequestId, request, cancellationToken).ConfigureAwait(false); }
        finally { _publicEnterInOrder.TryRemove(request.RequestId, out _); }
    }

    public async Task<SimEnterPublicParticipantReply> EnterPublicParticipantInOrderAwaitingAsync(
        SimEnterPublicParticipant request, Func<SimEnterPublicParticipantReply, Task> beforeFollowingMessages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beforeFollowingMessages);
        if (!_publicEnterInOrderAsync.TryAdd(request.RequestId, beforeFollowingMessages))
            throw new InvalidOperationException($"entry {request.RequestId} already has a handoff");
        try { return await AwaitAsync(_publicEnters, request.RequestId, request, cancellationToken).ConfigureAwait(false); }
        finally { _publicEnterInOrderAsync.TryRemove(request.RequestId, out _); }
    }

    public async Task<SimMovePublicParticipantReply> MovePublicParticipantInOrderAsync(
        SimMovePublicParticipant request, Action<SimMovePublicParticipantReply> beforeFollowingMessages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beforeFollowingMessages);
        if (!_publicMoveInOrder.TryAdd(request.RequestId, beforeFollowingMessages))
            throw new InvalidOperationException($"move {request.RequestId} already has a handoff");
        try { return await AwaitAsync(_publicMoves, request.RequestId, request, cancellationToken).ConfigureAwait(false); }
        finally { _publicMoveInOrder.TryRemove(request.RequestId, out _); }
    }

    public async Task<SimRegisterTournamentMetricsReply> RegisterTournamentMetricsAsync(SimRegisterTournamentMetrics request, CancellationToken cancellationToken = default)
    {
        var reply=await AwaitAsync(_metricsRegistrations,request.RequestId,request,cancellationToken).ConfigureAwait(false);
        if(reply.RequestId!=request.RequestId || reply.Scene!=request.Scene || reply.MatchId!=request.MatchId || reply.Generation!=request.Generation || reply.Start!=request.Start || !reply.Roster.SequenceEqual(request.Roster))
            throw new SimLinkException(SimLinkError.BadValue,"metrics registration reply does not match its request");
        return reply;
    }

    public async Task<SimReadTournamentMetricsReply> ReadTournamentMetricsAsync(SimReadTournamentMetrics request, CancellationToken cancellationToken = default)
    {
        var reply=await AwaitAsync(_metricsReads,request.RequestId,request,cancellationToken).ConfigureAwait(false);
        if(reply.RequestId!=request.RequestId || reply.Scene!=request.Scene || reply.MatchId!=request.MatchId || reply.Generation!=request.Generation || reply.Start!=request.Start || !reply.Roster.SequenceEqual(request.Roster))
            throw new SimLinkException(SimLinkError.BadValue,"metrics sample reply does not match its request");
        return reply;
    }

    public async Task<SimReadTournamentMetricsV2Reply> ReadTournamentMetricsV2Async(SimReadTournamentMetricsV2 request, CancellationToken cancellationToken = default)
    {
        var reply=await AwaitAsync(_metricsV2Reads,request.RequestId,request,cancellationToken).ConfigureAwait(false);
        if(reply.RequestId!=request.RequestId || reply.Scene!=request.Scene || reply.MatchId!=request.MatchId || reply.Generation!=request.Generation || reply.Start!=request.Start || !reply.Roster.SequenceEqual(request.Roster))
            throw new SimLinkException(SimLinkError.BadValue,"metrics V2 sample reply does not match its request");
        return reply;
    }

    public async Task<SimReleaseTournamentMetricsReply> ReleaseTournamentMetricsAsync(SimReleaseTournamentMetrics request, CancellationToken cancellationToken = default)
    {
        var reply=await AwaitAsync(_metricsReleases,request.RequestId,request,cancellationToken).ConfigureAwait(false);
        if(reply.RequestId!=request.RequestId || reply.Scene!=request.Scene || reply.MatchId!=request.MatchId || reply.Generation!=request.Generation || reply.Start!=request.Start || !reply.Roster.SequenceEqual(request.Roster))
            throw new SimLinkException(SimLinkError.BadValue,"metrics release reply does not match its request");
        return reply;
    }

    public async Task<SimReleaseTournamentCutoffReply> ReleaseTournamentCutoffAsync(SimReleaseTournamentCutoff request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_cutoffReleases, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene || reply.MatchId != request.MatchId || reply.Generation != request.Generation || reply.Start != request.Start || reply.Deadline != request.Deadline)
            throw new SimLinkException(SimLinkError.BadValue, "cutoff release reply does not match its request");
        return reply;
    }

    public async Task<SimRegisterTournamentCutoffReply> RegisterTournamentCutoffAsync(SimRegisterTournamentCutoff request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_cutoffRegistrations, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene || reply.MatchId != request.MatchId || reply.Generation != request.Generation || reply.Start != request.Start || reply.Deadline != request.Deadline)
            throw new SimLinkException(SimLinkError.BadValue, "cutoff registration reply does not match its request");
        return reply;
    }

    public async Task<SimReadTournamentCutoffReply> ReadTournamentCutoffAsync(SimReadTournamentCutoff request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_cutoffReads, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene || reply.MatchId != request.MatchId || reply.Generation != request.Generation || reply.Start != request.Start || reply.Deadline != request.Deadline)
            throw new SimLinkException(SimLinkError.BadValue, "cutoff evidence reply does not match its request");
        return reply;
    }

    public async Task<SimQueryTournamentWreckReply> QueryTournamentWreckAsync(SimQueryTournamentWreck request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_tournamentWreckQueries, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene || reply.ItemId != request.ItemId)
            throw new SimLinkException(SimLinkError.BadValue, "tournament wreck reply does not match its request");
        return reply;
    }

    public async Task<SimRemoveTournamentWreckReply> RemoveTournamentWreckAsync(SimRemoveTournamentWreck request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_tournamentWreckRemovals, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene || reply.ItemId != request.ItemId)
            throw new SimLinkException(SimLinkError.BadValue, "tournament wreck reply does not match its request");
        return reply;
    }

    public async Task<SimRemoveUnpilotedShipReply> RemoveUnpilotedShipAsync(SimRemoveUnpilotedShip request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_unpilotedShipRemovals, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene || reply.ShipId != request.ShipId)
            throw new SimLinkException(SimLinkError.BadValue, "unpiloted ship removal reply does not match its request");
        return reply;
    }

    public async Task<SimRemoveSpawnedShipReply> RemoveSpawnedShipAsync(SimRemoveSpawnedShip request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_spawnedShipRemovals, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.SolarSystemId != request.SolarSystemId || reply.ShipId != request.ShipId)
            throw new SimLinkException(SimLinkError.BadValue, "spawned ship removal reply does not match its request");
        return reply;
    }

    public Task<SimGetVisibleShipsReply> GetVisibleShipsAsync(SimGetVisibleShips request, CancellationToken cancellationToken = default) =>
        AwaitAsync(_visibleShips, request.RequestId, request, cancellationToken);

    public async Task<SimGetSceneBodyReply> GetSceneBodyAsync(SimGetSceneBody request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_sceneBodies, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene || reply.ItemId != request.ItemId)
            throw new SimLinkException(SimLinkError.BadValue, "scene body reply does not match its request");
        return reply;
    }

    public async Task<SimGetDeploymentBallsReply> GetDeploymentBallsAsync(SimGetDeploymentBalls request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_deploymentBalls, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene)
            throw new SimLinkException(SimLinkError.BadValue, "deployment balls reply does not match its request");
        return reply;
    }

    /// <summary>Places a POS battery in its system's scene, or updates it (protocol 102). The answer is matched by the battery's id.</summary>
    public Task<SimBatteryPlaced> PlaceBatteryAsync(SimPlaceBattery request, CancellationToken cancellationToken = default) =>
        AwaitAsync(_batteryPlacements, request.BatteryId, request, cancellationToken);

    /// <summary>Puts an online POS control tower's force field in its system's scene (protocol 104). The answer is matched by the field's id.</summary>
    public Task<SimForceFieldPlaced> PlaceForceFieldAsync(SimPlaceForceField request, CancellationToken cancellationToken = default) =>
        AwaitAsync(_forceFieldPlacements, request.FieldId, request, cancellationToken);

    /// <summary>Takes a POS control tower's force field out of its system's scene (protocol 104). The answer is matched by the tower's id.</summary>
    public Task<SimForceFieldRemoved> RemoveForceFieldAsync(SimRemoveForceField request, CancellationToken cancellationToken = default) =>
        AwaitAsync(_forceFieldRemovals, request.TowerId, request, cancellationToken);

    /// <summary>Sets who a POS control tower's force field admits (protocol 104). No answer.</summary>
    public void SetForceFieldAccess(SimSetForceFieldAccess access) => Send(access);

    /// <summary>Says whether a pilot's ship password matches a POS control tower's (protocol 104). No answer.</summary>
    public void SetShipForceFieldPassword(SimShipForceFieldPassword password) => Send(password);

    /// <summary>Sets a POS control tower's sentry policy (protocol 106). No answer.</summary>
    public void SetSentryPolicy(SimSentryPolicy policy) => Send(policy);

    /// <summary>Binds a POS battery to a tower's sentry policy (protocol 106). No answer.</summary>
    public void SetSentryBattery(SimSentryBattery battery) => Send(battery);

    /// <summary>Says what the host knows of a pilot's ship toward a tower's sentry policy (protocol 106). No answer.</summary>
    public void SetSentryPilot(SimSentryPilot pilot) => Send(pilot);

    /// <summary>Asks the scene for a battery's lock, removal, clear or cancel (protocol 102). The answer is matched by the request id.</summary>
    public async Task<SimBatteryTargets> BatteryTargetAsync(SimBatteryTarget request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_batteryTargets, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.BatteryId != request.BatteryId)
            throw new SimLinkException(SimLinkError.BadValue, "battery targets reply does not match its request");
        return reply;
    }

    /// <summary>Starts or stops a POS battery's fire (protocol 104). The answer is matched by the request id.</summary>
    public async Task<SimBatteryFired> BatteryFireAsync(SimBatteryFire request, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_batteryFires, request.RequestId, request, cancellationToken).ConfigureAwait(false);
        if (reply.RequestId != request.RequestId || reply.BatteryId != request.BatteryId)
            throw new SimLinkException(SimLinkError.BadValue, "battery fire reply does not match its request");
        return reply;
    }

    public Task<SimGetAbyssalParticipantPoseReply> GetAbyssalParticipantPoseAsync(
        SimGetAbyssalParticipantPose request, CancellationToken cancellationToken = default) =>
        AwaitAsync(_abyssalParticipantPoses, request.RequestId, request, cancellationToken);

    public async Task<string?> ControlStructureAsync(SimControlStructure control, CancellationToken cancellationToken = default)
    {
        var reply = await AwaitAsync(_answered, (control.SessionId, SimCommands.ControlStructure), control, cancellationToken);
        return reply.Accepted ? null : reply.Reason ?? "STRUCTURE_CONTROL_FAILED";
    }

    public Task SetHeatProfileAsync(ulong sessionId, SimHeatProfile profile, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Send(new SimSetHeatProfile(sessionId, profile));
        return Task.CompletedTask;
    }

    public Task UpdateEffectAsync(SimUpdateEffect request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Send(request);
        return Task.CompletedTask;
    }

    public Task SetModuleOverheatAsync(ulong sessionId, long moduleId, bool active, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Send(new SimSetModuleOverheat(sessionId, moduleId, active));
        return Task.CompletedTask;
    }

    public Task OfflineModuleAsync(ulong sessionId, long moduleId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Send(new SimSetModuleOffline(sessionId, moduleId));
        return Task.CompletedTask;
    }

    public Task SetRackOverheatAsync(ulong sessionId, int rack, bool active, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Send(new SimSetRackOverheat(sessionId, rack, active));
        return Task.CompletedTask;
    }

    public Task<CommandReply> CommandAsync(ulong sessionId, byte code, double[] args, CancellationToken cancellationToken = default) =>
        AwaitCommandAsync((sessionId, code), new SimCommand(sessionId, code, args), cancellationToken);

    private static bool IsReadCommand(byte code) => code is
        SimCommands.GetTargets or SimCommands.GetTargeters or SimCommands.GetCondition or SimCommands.Measure or
        SimCommands.ResolveWarpTarget or SimCommands.PositionOf or SimCommands.DropPoint or SimCommands.ScanTargets or
        SimCommands.DirectionalScan;

    private Task<CommandReply> AwaitCommandAsync((ulong Session, byte Code) key, SimMessage request, CancellationToken cancellationToken)
    {
        if (!IsReadCommand(key.Code))
            return AwaitAsync(_answered, key, request, cancellationToken);

        var completion = new TaskCompletionSource<CommandReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        // PlaceContainer shares DirectionalScan's refusal code, so both use the same reply queue.
        return AwaitReplyAsync(_answered, key, completion, completion, request, cancellationToken,
            $"session {key} already has a request of this kind waiting", allowOverlap: request is SimCommand,
            onQueued: () =>
            {
                if (!_orderedCommandReplies.TryGetValue(key, out var replies))
                    _orderedCommandReplies.Add(key, replies = new());
                replies.Enqueue(completion);
            });
    }

    private bool TryTakeCommandReply((ulong Session, byte Code) key,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TaskCompletionSource<CommandReply>? completion)
    {
        if (!IsReadCommand(key.Code))
            return _answered.TryRemove(key, out completion);

        lock (_pendingGate)
        {
            if (!_orderedCommandReplies.TryGetValue(key, out var replies))
            {
                completion = null;
                return false;
            }

            completion = replies.Dequeue();
            if (replies.Count == 0)
                _orderedCommandReplies.Remove(key);
            if (key.Code == SimCommands.PlaceContainer)
                TryRemoveExact(_answered, key, completion);
            return true;
        }
    }

    public Task<CommandReply> ActivateAsync(ulong sessionId, SimEffect effect, CancellationToken cancellationToken = default) =>
        AwaitAsync(_answered, (sessionId, SimCommands.Activate), new SimActivate(sessionId, effect), cancellationToken);

    public Task<SimChargeAdjusted> AdjustChargeAsync(SimAdjustCharge request, Action<SimChargeAdjusted>? inOrder = null, CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<SimChargeAdjusted>(TaskCreationOptions.RunContinuationsAsynchronously);
        return AwaitReplyAsync(_adjusting, request.RequestId, (completion, inOrder), completion, request, cancellationToken,
            $"request {request.RequestId} is already waiting");
    }

    public Task<SimSpawnReply> SpawnAsync(SimSpawn spawn, CancellationToken cancellationToken = default) =>
        AwaitAsync(_spawning, spawn.RequestId, spawn, cancellationToken);

    public Task<SimSpawnReply> LaunchDroneAsync(SimLaunchDrone launch, CancellationToken cancellationToken = default) =>
        AwaitAsync(_spawning, launch.RequestId, launch, cancellationToken);

    public Task<CommandReply> DroneCommandAsync(ulong sessionId, byte command, long targetId, IReadOnlyList<long> droneIds, double controlRange, CancellationToken cancellationToken = default) =>
        AwaitAsync(_answered, (sessionId, SimDroneCommands.Key(command)), new SimDroneCommand(sessionId, command, targetId, droneIds, controlRange), cancellationToken);

    public Task<SimSpawnReply> LaunchFighterAsync(SimLaunchFighter launch, CancellationToken cancellationToken = default) =>
        AwaitAsync(_spawning, launch.RequestId, launch, cancellationToken);

    public Task<CommandReply> FighterOrderAsync(ulong sessionId, byte command, long targetId, IReadOnlyList<long> fighterIds, double range, CancellationToken cancellationToken = default) =>
        AwaitAsync(_answered, (sessionId, SimFighterOrders.Key(command)), new SimFighterOrder(sessionId, command, targetId, fighterIds, range), cancellationToken);

    public Task<CommandReply> FighterGotoPointAsync(ulong sessionId, IReadOnlyList<long> fighterIds, IReadOnlyList<double> point, CancellationToken cancellationToken = default) =>
        AwaitAsync(_answered, (sessionId, SimFighterOrders.Key(SimFighterOrders.GotoPoint)), new SimFighterGotoPoint(sessionId, fighterIds, point), cancellationToken);

    public Task<string?> RespawnAsync(SimRespawn respawn, CancellationToken cancellationToken = default) =>
        AwaitAsync(_entering, respawn.SessionId, respawn, cancellationToken);

    public void PlaceWreck(SimPlaceWreck wreck) => Send(wreck);

    public void PlaceAsteroid(SimPlaceAsteroid asteroid) => Send(asteroid);

    public void DroneWorkResult(SimDroneWorkResult result) => Send(result);

    public void RemoteRepairCycleResult(SimRemoteRepairCycleResult result) => Send(result);

    public void ModuleWorkResult(SimModuleWorkResult result) => Send(result);

    public void StructureDamageCandidatesResult(SimStructureDamageCandidatesResult result) => Send(result);

    public void BuffState(ulong sessionId, long shipId, IReadOnlyList<SimBuffEntry> entries) => Send(new SimBuffState(sessionId, shipId, entries));

    public Task<CommandReply> PlaceContainerAsync(SimPlaceContainer can, CancellationToken cancellationToken = default) =>
        AwaitCommandAsync((can.SessionId, SimCommands.PlaceContainer), can, cancellationToken);

    public Task<CommandReply> ChangeWreckAsync(ulong sessionId, long wreckId, bool? isEmpty, bool? abandoned = null, CancellationToken cancellationToken = default) =>
        AwaitAsync(_answered, (sessionId, SimCommands.ChangeWreck), new SimChangeWreck(sessionId, wreckId, isEmpty, abandoned), cancellationToken);

    public void RemoveWreck(long wreckId, int effect) => Send(new SimRemoveWreck(wreckId, effect));

    public void RestoreDeployed(SimDeployed deployed) => Send(deployed);

    public void RemoveDeployed(long deployableId) => Send(new SimRemoveDeployed(deployableId));

    public Task<bool> RemoveDeployedAsync(long deployableId, CancellationToken cancellationToken = default) =>
        QueueOneWayAsync(new SimRemoveDeployed(deployableId), cancellationToken);

    public void PlaceProbe(SimPlaceProbe probe) => Send(probe);

    public void RemoveProbe(long probeId) => Send(new SimRemoveProbe(probeId));

    public void PlaceStructure(SimPlaceStructure structure) => Send(structure);
    public Task<bool> PlaceStructureAsync(SimPlaceStructure structure, CancellationToken cancellationToken = default) =>
        QueueOneWayAsync(structure, cancellationToken);

    public void PlaceWormhole(SimPlaceWormhole wormhole) => Send(wormhole);

    public void RemoveWormhole(long wormholeId) => Send(new SimRemoveWormhole(wormholeId));

    public void SetTetherPolicy(SimTetherPolicy policy) => Send(policy);

    public void RemoveStructure(long structureId) => Send(new SimRemoveStructure(structureId));

    public void SetStructureState(SimSetStructureState state) => Send(state);

    public void SetStructureMoonMiningState(SimSetStructureMoonMiningState state) => Send(state);

    public void UpsertMoonChunk(SimUpsertMoonChunk chunk) => Send(chunk);

    public void RemoveMoonChunk(SimRemoveMoonChunk removal) => Send(removal);

    public void PlaceDisruptor(SimPlaceDisruptor disruptor) => Send(disruptor);

    public void SetDisruptorActive(long deployableId, bool active) => Send(new SimSetDisruptorActive(deployableId, active));

    public void PlaceAnalysisBeacon(SimPlaceAnalysisBeacon beacon) => Send(beacon);

    public void SetAnalysisBeaconState(long deployableId, SimAnalysisBeaconState state) => Send(new SimSetAnalysisBeaconState(deployableId, state));

    public void SetSlimField(long itemId, string fieldName, SimSlimValue value) => Send(new SimSetSlimField(itemId, fieldName, value));

    public void SetSlimFieldForSession(long itemId, string fieldName, SimSlimValue value, ulong recipient) =>
        Send(new SimSetSlimField(itemId, fieldName, value, recipient));

    public Task<bool> TrySetSlimFieldAsync(long itemId, string fieldName, SimSlimValue value, CancellationToken cancellationToken = default) =>
        TrySendOneWayAsync(new SimSetSlimField(itemId, fieldName, value), cancellationToken);

    public void PlaceInhibitor(SimPlaceInhibitor inhibitor) => Send(inhibitor);

    public void PlaceCynoBeacon(SimPlaceCynoBeacon beacon) => Send(beacon);

    public void PlaceObservatory(SimPlaceObservatory observatory) => Send(observatory);
    public void PlaceControlTower(SimPlaceControlTower tower) => Send(tower);
    public void PlaceDeadspacePocket(SimPlaceDeadspacePocket pocket) => Send(pocket);
    public Task<bool> PlaceDeadspacePocketAsync(SimPlaceDeadspacePocket pocket, CancellationToken cancellationToken = default) =>
        QueueOneWayAsync(pocket, cancellationToken);
    public void PlaceAccelerationGate(SimPlaceAccelerationGate gate) => Send(gate);
    public Task<bool> PlaceAccelerationGateAsync(SimPlaceAccelerationGate gate, CancellationToken cancellationToken = default) =>
        QueueOneWayAsync(gate, cancellationToken);
    public void PlaceCapturePoint(SimPlaceCapturePoint point) => Send(point);
    public void PlaceBattlefieldScoreboard(SimPlaceBattlefieldScoreboard scoreboard) => Send(scoreboard);

    public void RemoveCynoBeacon(int solarSystemId, long structureBeaconId) => Send(new SimRemoveCynoBeacon(solarSystemId, structureBeaconId));

    public void RemoteDecloakPing(int solarSystemId, long observatoryId) => Send(new SimRemoteDecloakPing(solarSystemId, observatoryId));

    public Task<SimDetonateGhostSiteReply> DetonateGhostSiteAsync(ulong siteId, int systemId,
        IReadOnlyList<IReadOnlyList<double>> positions, CancellationToken token) =>
        AwaitAsync(_ghostDetonations, siteId, new SimDetonateGhostSite(siteId, systemId, positions), token);

    public void SetIncursionPenalty(int systemId, double penalty) => Send(new SimIncursionPenalty(systemId, penalty));

    public void Destroy(long shipId, SimCredit credit) => Send(new SimDestroy(shipId, credit));

    public void Leave(ulong sessionId, LeaveWhy why) => Send(new SimLeave(sessionId, why));

    public Task<CommandReply> BindAsync(ulong sessionId, CancellationToken cancellationToken = default) =>
        AwaitAsync(_answered, (sessionId, SimCommands.BindBallpark), new SimBind(sessionId), cancellationToken);

    public void UpdateState(ulong sessionId) => Send(new SimUpdateState(sessionId));

    public void Command(ulong sessionId, byte code, params double[] args) => Send(new SimCommand(sessionId, code, args));

    public void ShipChanged(ulong sessionId, SimShip ship, double? chargeGJ = null, IReadOnlyList<SimNpcWeapon>? droneWeapons = null) =>
        Send(new SimShipChanged(sessionId, ship, chargeGJ, droneWeapons));

    public void CrimewatchFlagActive(ulong sessionId, bool isCriminal, long expiresAtUnixMs) =>
        Send(new SimCrimewatchFlagActive(sessionId, isCriminal, expiresAtUnixMs));

    public void EmpireSentryOffense(ulong sessionId) => Send(new SimEmpireSentryOffense(sessionId));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_run is not null)
        {
            try
            {
                await _run;
            }
            catch (OperationCanceledException)
            {
            }
        }
        _stop.Dispose();
    }
}
