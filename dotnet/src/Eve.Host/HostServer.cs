using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Eve.Identity;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host;

public sealed record HostOptions
{
    /// <summary>A session that has this many inbound packets waiting is cut off.</summary>
    public int MaxPendingPacketsPerSession { get; init; } = 10_000;

    /// <summary>Maximum bytes held by one session actor, including the packet being processed.</summary>
    public long MaxPendingBytesPerSession { get; init; } = 16 * 1024 * 1024;

    /// <summary>Maximum queued packets sent to one session.</summary>
    public int MaxQueuedOutboundPacketsPerSession { get; init; } = 512;

    /// <summary>Maximum serialized bytes queued to one session.</summary>
    public long MaxQueuedOutboundBytesPerSession { get; init; } = 8 * 1024 * 1024;

    /// <summary>Maximum queued packets sent through one front connection.</summary>
    public int MaxQueuedOutboundPacketsPerConnection { get; init; } = 8_192;

    /// <summary>Maximum simultaneous accepted front connections.</summary>
    public int MaxFrontConnections { get; init; } = 1_024;

    /// <summary>Maximum serialized bytes queued through one front connection.</summary>
    public long MaxQueuedOutboundBytesPerConnection { get; init; } = 64 * 1024 * 1024;

    /// <summary>Verifies the inbound CCP SSO token when an SSO credential is presented.</summary>
    public ISsoTokenVerifier? SsoTokenVerifier { get; init; }
    internal Func<long, string?>? LoginRefusal { get; init; }
    internal Func<int, long, CancellationToken, Task<string?>>? CheckSessionAsync { get; init; }

    /// <summary>Called with a problem worth logging.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Called for every new session, before its first packet: attach what must be released when it ends.</summary>
    public Action<ClientSession>? SessionOpened { get; init; }

    /// <summary>Persist account session start before the initial state is sent.</summary>
    public Func<ClientSession, CancellationToken, Task>? SessionOpenedAsync { get; init; }

    /// <summary>Persist character logoff state before close handlers announce the character as offline.</summary>
    public Func<ClientSession, Task>? SessionClosingAsync { get; init; }

    /// <summary>Persist account session end when its actor closes.</summary>
    public Func<ClientSession, Task>? SessionClosedAsync { get; init; }
}

/// <summary>
/// The service host: it accepts network fronts, and serves each front's sessions. Packets of one session
/// are handled one at a time, in order; different sessions run in parallel.
/// </summary>
internal sealed class LoginAttemptLimiter
{
    private const long WindowMilliseconds = 15 * 60 * 1000;
    private const int AccountFailureLimit = 10;
    private const int AddressFailureLimit = 50;
    private const int MaximumKeys = 4096;

    private sealed class Failures(int limit)
    {
        public int Limit { get; } = limit;
        public Queue<long> Times { get; } = new();
        public long LastFailure { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Failures> _failures = new(StringComparer.Ordinal);

    public bool IsAllowed(string accountName, string address)
    {
        var now = Environment.TickCount64;
        var accountKey = AccountKey(accountName);
        var addressKey = AddressKey(address);
        lock (_gate)
            return (accountKey is null || Count(accountKey, now) < AccountFailureLimit)
                && Count(addressKey, now) < AddressFailureLimit;
    }

    public void RecordFailure(string accountName, string address)
    {
        var now = Environment.TickCount64;
        var accountKey = AccountKey(accountName);
        var addressKey = AddressKey(address);
        lock (_gate)
        {
            if (accountKey is not null) Add(accountKey, AccountFailureLimit, now);
            Add(addressKey, AddressFailureLimit, now);
        }
    }

    public void ClearAccountFailures(string accountName)
    {
        var accountKey = AccountKey(accountName);
        if (accountKey is null) return;
        lock (_gate) _failures.Remove(accountKey);
    }

    private int Count(string key, long now)
    {
        if (!_failures.TryGetValue(key, out var failures)) return 0;
        while (failures.Times.TryPeek(out var timestamp) && now - timestamp >= WindowMilliseconds)
            failures.Times.Dequeue();
        if (failures.Times.Count == 0)
        {
            _failures.Remove(key);
            return 0;
        }
        return failures.Times.Count;
    }

    private void Add(string key, int limit, long now)
    {
        _ = Count(key, now);
        if (!_failures.TryGetValue(key, out var failures))
        {
            if (_failures.Count >= MaximumKeys)
            {
                var oldest = _failures.MinBy(entry => entry.Value.LastFailure).Key;
                _failures.Remove(oldest);
            }
            failures = new Failures(limit);
            _failures.Add(key, failures);
        }
        failures.Times.Enqueue(now);
        failures.LastFailure = now;
    }

    private static string? AccountKey(string accountName) =>
        Eve.Identity.AccountNames.IsAcceptable(accountName)
            ? Digest("account:", accountName.ToUpperInvariant())
            : null;

    private static string AddressKey(string address)
    {
        var identity = System.Net.IPEndPoint.TryParse(address, out var endpoint)
            ? endpoint.Address.MapToIPv6().ToString()
            : System.Net.IPAddress.TryParse(address, out var ip)
                ? ip.MapToIPv6().ToString()
                : address;
        return Digest("address:", identity);
    }

    private static string Digest(string prefix, string value) =>
        prefix + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
}

public sealed class HostServer(
    HostOptions options,
    PacketDispatcher dispatcher,
    IAccountDirectory accounts,
    Func<ReadOnlyMemory<byte>> clusterConfig)
{
    private readonly int _maxFrontConnections = options.MaxFrontConnections > 0
        ? options.MaxFrontConnections
        : throw new ArgumentOutOfRangeException(nameof(options), "MaxFrontConnections must be positive.");
    private int _connections;
    private readonly ConcurrentDictionary<FrontConnection, byte> _fronts = new();

    public int ConnectedFronts => Volatile.Read(ref _connections);

    /// <summary>
    /// Sends every connected front the cluster configuration again (a front keeps the one it was sent when it connected,
    /// and the handshake's <c>config_vals</c> comes from it). Call it after the configuration changed.
    /// </summary>
    public void PublishClusterConfig()
    {
        foreach (var front in _fronts.Keys)
        {
            front.PublishClusterConfig();
        }
    }

    private readonly LoginAttemptLimiter _loginAttemptLimiter = new();

    /// <summary>Accepts fronts until cancelled and drains their sessions before returning.</summary>
    public Task ServeAsync(Socket listener, CancellationToken cancellationToken) =>
        ServeAsync(listener.AcceptAsync, cancellationToken);

    internal async Task ServeAsync(Func<CancellationToken, ValueTask<Socket>> accept, CancellationToken cancellationToken)
    {
        using var stopping = new CancellationTokenSource();
        var active = new HashSet<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var socket = await ListenerAccept.WithRetryAsync(accept, cancellationToken, options.Log);
                if (!TryReserveConnection())
                {
                    socket.Dispose();
                    continue;
                }
                if (socket.AddressFamily != AddressFamily.Unix)
                {
                    socket.NoDelay = true;
                }
                NetworkStream stream;
                try { stream = new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
                var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var serving = Task.Run(() => RunReservedAsync(stream, stopping.Token, registered), CancellationToken.None);
                lock (active) active.Add(serving);
                _ = serving.ContinueWith(task =>
                {
                    if (task.Exception is { } error)
                        options.Log?.Invoke($"front link failed: {error.GetBaseException().Message}");
                    lock (active) active.Remove(task);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                await registered.Task;
            }
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
        finally
        {
            try { await PrepareShutdownAsync(); }
            finally
            {
                await stopping.CancelAsync();
                Task drained;
                lock (active) drained = Task.WhenAll(active);
                // Each failed front is logged independently of the listener's shutdown.
                await drained.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    internal async Task PrepareShutdownAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        async Task PrepareFrontAsync(FrontConnection front)
        {
            try { await front.PrepareShutdownAsync(timeout.Token); }
            catch (Exception error) when (error is OperationCanceledException or ChannelClosedException or IOException or ObjectDisposedException) { }
        }
        await Task.WhenAll(_fronts.Keys.Select(PrepareFrontAsync));
    }

    /// <summary>Serves one front over <paramref name="stream"/> until it disconnects or the link breaks.</summary>
    public async Task RunAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (!TryReserveConnection())
        {
            await stream.DisposeAsync();
            return;
        }
        await RunReservedAsync(stream, cancellationToken);
    }

    private bool TryReserveConnection()
    {
        while (true)
        {
            var current = Volatile.Read(ref _connections);
            if (current >= _maxFrontConnections)
                return false;
            if (Interlocked.CompareExchange(ref _connections, current + 1, current) == current)
                return true;
        }
    }

    private async Task RunReservedAsync(Stream stream, CancellationToken cancellationToken, TaskCompletionSource? registered = null)
    {
        FrontConnection? activeConnection = null;
        try
        {
            var connection = new FrontConnection(stream, options, dispatcher, accounts, clusterConfig, _loginAttemptLimiter);
            activeConnection = connection;
            _fronts[connection] = 0;
            registered?.TrySetResult();
            await using (connection)
            {
                try
                {
                    await connection.RunAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception error) when (error is HostLinkException or IOException or ObjectDisposedException)
                {
                    options.Log?.Invoke($"front link ended: {error.Message}");
                }
            }
        }
        finally
        {
            registered?.TrySetResult();
            if (activeConnection is not null)
            {
                _fronts.TryRemove(activeConnection, out _);
            }
            else
            {
                await stream.DisposeAsync();
            }
            Interlocked.Decrement(ref _connections);
        }
    }
}

/// <summary>One front's link: reads its frames, keeps its sessions, and writes what they send.</summary>
internal sealed class FrontConnection : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly HostOptions _options;
    private readonly PacketDispatcher _dispatcher;
    private readonly IAccountDirectory _accounts;
    private readonly Func<ReadOnlyMemory<byte>> _clusterConfig;
    private readonly Channel<QueuedFrame> _outgoing;
    private readonly QueueBudget _connectionQueueBudget = new();
    private readonly ConcurrentDictionary<ulong, FrontSession> _sessions = new();
    private readonly FrontLifecycle _lifecycle;
    private readonly object _handshakeGate = new();
    private bool _handshaken;
    private bool _draining;
    private readonly CancellationTokenSource _stop = new();
    private Task _writer = Task.CompletedTask;

private readonly LoginAttemptLimiter _loginAttemptLimiter;

    public FrontConnection(Stream stream, HostOptions options, PacketDispatcher dispatcher, IAccountDirectory accounts, Func<ReadOnlyMemory<byte>> clusterConfig, LoginAttemptLimiter loginAttemptLimiter)
    {
        _stream = stream;
        _options = options;
        _dispatcher = dispatcher;
        _accounts = accounts;
        _clusterConfig = clusterConfig;
        _loginAttemptLimiter = loginAttemptLimiter;
        _lifecycle = new FrontLifecycle(error =>
        {
            _options.Log?.Invoke($"front link ended: session lifecycle failed ({error.GetType().Name})");
            _stop.Cancel();
        });
        if (options.MaxFrontConnections <= 0 || options.MaxPendingPacketsPerSession <= 0 || options.MaxPendingBytesPerSession <= 0 || options.MaxQueuedOutboundPacketsPerSession <= 0 || options.MaxQueuedOutboundBytesPerSession <= 0 || options.MaxQueuedOutboundPacketsPerConnection <= 0 || options.MaxQueuedOutboundBytesPerConnection <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Front connection, session and outbound queue limits must be positive.");
        _outgoing = Channel.CreateBounded<QueuedFrame>(new BoundedChannelOptions(options.MaxQueuedOutboundPacketsPerConnection)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var ct = linked.Token;
        _writer = Task.Run(() => WriteLoopAsync(ct), CancellationToken.None);
        var header = new byte[sizeof(uint)];
        try
        {
            if (await ReadFrameAsync(header, ct) is not { } first || HostCodec.Decode(first) is not Hello hello)
            {
                throw new HostLinkException(HostLinkError.UnknownKind, "the front did not start with Hello");
            }
            if (hello.Version != HostCodec.ProtocolVersion)
            {
                throw new HostLinkException(HostLinkError.BadStatus, $"the front speaks version {hello.Version}, this host {HostCodec.ProtocolVersion}");
            }
            // The front's first two messages are the acknowledgement and the configuration: a publish waits for them.
            lock (_handshakeGate)
            {
                Post(new HelloAck(HostCodec.ProtocolVersion));
                Post(new ClusterConfig(_clusterConfig()));
                _handshaken = true;
            }

            while (await ReadFrameAsync(header, ct) is { } frame)
            {
                Handle(HostCodec.Decode(frame), ct);
            }
        }
        finally
        {
            Task drained;
            lock (_sessions)
            {
                foreach (var (id, session) in _sessions)
                    QueueClose(id, session);
                _sessions.Clear();
                drained = _lifecycle.DrainAsync();
            }
            await drained;
            _outgoing.Writer.TryComplete();
            try
            {
                await _writer;
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }

    private void Handle(HostMessage message, CancellationToken ct)
    {
        switch (message)
        {
            case AuthRequest request:
                lock (_sessions)
                {
                    if (_draining)
                        Post(new AuthReply(request.Corr, new Rejected("ACL_SHUTTINGDOWN")));
                    else
                        _ = AuthenticateAsync(request, ct);
                }
                break;
            case SessionOpen open:
                OpenSession(open, ct);
                break;
            case SessionClose close:
                lock (_sessions)
                {
                    if (_sessions.TryRemove(close.SessionId, out var closing))
                        QueueClose(close.SessionId, closing);
                }
                break;
            case Packet packet:
                if (_sessions.TryGetValue(packet.SessionId, out var session) && session.Actor.TryReserve(packet.Payload.Length))
                {
                    if (_lifecycle.HasPendingChange(session.AccountId))
                        PostAfterChange(packet, session);
                    else
                        session.Actor.PostReserved(packet.Payload);
                }
                break;
            default:
                throw new HostLinkException(HostLinkError.UnknownKind, $"a front may not send {message.GetType().Name}");
        }
    }

    private void PostAfterChange(Packet packet, FrontSession route) =>
        _lifecycle.Enqueue(packet.SessionId, route.AccountId, () =>
        {
            // A preceding login for this account can disconnect the intended recipient.
            if (route.Sink.Stopped)
                route.Actor.Release(packet.Payload.Length);
            else
                route.Actor.PostReserved(packet.Payload);
            return Task.CompletedTask;
        });

    private async Task AuthenticateAsync(AuthRequest request, CancellationToken ct)
    {
        var accountName = request.CredentialKind == AuthCredentialKind.Password ? request.UserName : string.Empty;
        if (!_loginAttemptLimiter.IsAllowed(accountName, request.Address))
        {
            Post(new AuthReply(request.Corr, new Rejected(LoginRefused.BadCredentials)));
            return;
        }
        if (request.CredentialKind == AuthCredentialKind.Password &&
            request.PasswordHash.Length != LoginAttempt.PasswordHashLength)
        {
            _loginAttemptLimiter.RecordFailure(accountName, request.Address);
            Post(new AuthReply(request.Corr, new Rejected(LoginRefused.BadCredentials)));
            return;
        }

        AuthOutcome outcome;
        try
        {
            LoginResult result;
            if (request.CredentialKind == AuthCredentialKind.Password)
            {
                result = await _accounts.LoginAsync(
                    new LoginAttempt(request.UserName, request.PasswordHash, request.Language, request.Address), ct);
            }
            else if (request.SsoToken is null ||
                     _options.SsoTokenVerifier is not { } verifier ||
                     _accounts is not ISsoAccountDirectory ssoAccounts)
            {
                result = new LoginRefused(LoginRefused.BadCredentials);
            }
            else
            {
                var identity = await verifier.VerifyAsync(request.SsoToken, ct);
                result = identity is null
                    ? new LoginRefused(LoginRefused.BadCredentials)
                    : await ssoAccounts.LoginSsoAsync(identity, ct);
            }

            if (result is LoggedIn && request.CredentialKind == AuthCredentialKind.Password)
                _loginAttemptLimiter.ClearAccountFailures(accountName);
            else if (result is LoginRefused { Reason: LoginRefused.BadCredentials })
                _loginAttemptLimiter.RecordFailure(accountName, request.Address);
            outcome = result switch
            {
                LoggedIn login when _options.LoginRefusal?.Invoke(unchecked((long)login.Role)) is { } reason => new Rejected(reason),
                LoggedIn login => new Accepted(login.AccountId, login.Role, login.CountryCode),
                LoginRefused refused => new Rejected(refused.Reason),
                _ => new Rejected(LoginRefused.Unavailable),
            };
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            _options.Log?.Invoke("account authentication failed due to a host error");
            outcome = new Rejected(LoginRefused.Unavailable);
        }
        Post(new AuthReply(request.Corr, outcome));
    }

    private void OpenSession(SessionOpen open, CancellationToken ct)
    {
        var session = new ClientSession { SessionId = unchecked((long)open.SessionId), ClientId = unchecked((long)open.ClientId) };
        var sink = new LinkSink(this, open.SessionId);
        session.Sink = sink;
        session.AttachDisconnectClient(sink.Disconnect);
        session.UserId = open.UserId;
        session.Set("clientID", new PyLong(unchecked((long)open.ClientId)));
        // The account's role is kept apart: the client's own `role` only comes with a character (SelectCharacterID).
        session.Set("accountRole", new PyLong(unchecked((long)open.Role)));
        session.Set("hqID", new PyInt(0));
        session.Set("address", new PyStr(open.Address));
        session.Set("languageID", new PyStr(open.Language));
        session.Set("countryCode", new PyStr(open.CountryCode));

        var actor = new SessionActor(session, _dispatcher, _options, sink.Disconnect, ct);
        var route = new FrontSession(open.UserId, actor, sink);
        lock (_sessions)
        {
            if (_draining)
            {
                sink.Stop();
                Post(new Disconnect(open.SessionId, "ACL_SHUTTINGDOWN"));
                return;
            }
            if (!_sessions.TryAdd(open.SessionId, route))
                throw new HostLinkException(HostLinkError.BadStatus, $"session {open.SessionId} is already open");
            _lifecycle.Enqueue(open.SessionId, open.UserId, () => Task.Run(InitializeAsync));
        }

        async Task InitializeAsync()
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                _options.SessionOpened?.Invoke(session);
                // Close the gap between authentication and session registration for bans and role changes.
                var roles = unchecked((long)open.Role);
                var refusal = _options.LoginRefusal?.Invoke(roles);
                if (refusal is null && _options.CheckSessionAsync is { } check)
                    refusal = await check(checked((int)open.UserId), roles, ct);
                if (refusal is not null)
                {
                    sink.Disconnect(refusal);
                    session.Close();
                    return;
                }
                if (_options.SessionOpenedAsync is { } opened)
                    await opened(session, ct);
                session.Send(SessionInitialState.Build(open.SessionId, open.ClientId, open.UserId, open.Role, open.Address, open.Language, open.CountryCode));
                actor.Start();
            }
            catch
            {
                route.Complete();
                session.Close();
                throw;
            }
        }
    }

    private sealed record FrontSession(uint AccountId, SessionActor Actor, LinkSink Sink)
    {
        public void Complete()
        {
            Sink.Stop();
            Actor.Complete();
        }
    }

    private void QueueClose(ulong id, FrontSession route) =>
        _lifecycle.Enqueue(id, route.AccountId, () =>
        {
            route.Complete();
            return route.Actor.Completion;
        });

    private void Disconnect(ulong id, LinkSink sink, string reason)
    {
        sink.Stop();
        lock (_sessions)
        {
            if (_sessions.TryGetValue(id, out var route) && route.Sink == sink && _sessions.TryRemove(id, out _))
            {
                route.Actor.Complete();
                QueueClose(id, route);
            }
        }
        Post(new Disconnect(id, reason));
    }

    internal async Task PrepareShutdownAsync(CancellationToken token)
    {
        var closing = new List<ulong>();
        lock (_sessions)
        {
            _draining = true;
            foreach (var (id, route) in _sessions.ToArray())
            {
                route.Sink.Stop();
                if (_sessions.TryRemove(id, out _))
                {
                    route.Actor.Complete();
                    QueueClose(id, route);
                    closing.Add(id);
                }
            }
        }
        foreach (var id in closing)
        {
            var frame = HostCodec.Encode(new Disconnect(id, "ACL_SHUTTINGDOWN"));
            await _outgoing.Writer.WriteAsync(new QueuedFrame(frame, null, null), token);
        }
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _outgoing.Writer.WriteAsync(new QueuedFrame([], null, null, flushed), token);
        await flushed.Task.WaitAsync(token);
    }

    /// <summary>Queues a control frame for the front.</summary>
    private void Post(HostMessage message) => PostFrame(HostCodec.Encode(message), disconnect: message is Disconnect);

    private void PostFrame(byte[] frame, LinkSink? sink = null, bool disconnect = false)
    {
        if (sink?.Stopped == true)
            return;
        QueueBudget? sessionBudget = null;
        if (sink is not null)
        {
            sessionBudget = sink.Budget;
            if (!sessionBudget.TryReserve(frame.Length, _options.MaxQueuedOutboundPacketsPerSession, _options.MaxQueuedOutboundBytesPerSession))
            {
                sink.Disconnect("OutgoingOverloaded");
                return;
            }
        }

        if (!_connectionQueueBudget.TryReserve(frame.Length, _options.MaxQueuedOutboundPacketsPerConnection, _options.MaxQueuedOutboundBytesPerConnection))
        {
            sessionBudget?.Release(frame.Length);
            if (sink is not null)
                sink.Disconnect("OutgoingOverloaded");
            else if (disconnect)
                _stop.Cancel();
            return;
        }

        if (!_outgoing.Writer.TryWrite(new QueuedFrame(frame, sessionBudget, _connectionQueueBudget)))
        {
            sessionBudget?.Release(frame.Length);
            _connectionQueueBudget.Release(frame.Length);
            if (sink is not null)
                sink.Disconnect("OutgoingOverloaded");
            else if (disconnect)
                _stop.Cancel();
        }
    }

    private sealed record QueuedFrame(byte[] Bytes, QueueBudget? SessionBudget, QueueBudget? ConnectionBudget, TaskCompletionSource? Flushed = null);

    private sealed class QueueBudget
    {
        private int _packets;
        private long _bytes;

        public bool TryReserve(int bytes, int maxPackets, long maxBytes)
        {
            lock (this)
            {
                if (_packets >= maxPackets || bytes > maxBytes - _bytes)
                    return false;
                _packets++;
                _bytes += bytes;
                return true;
            }
        }

        public void Release(int bytes)
        {
            lock (this)
            {
                _packets--;
                _bytes -= bytes;
            }
        }
    }

    /// <summary>Sends the front the cluster configuration as it is now, once the front has its first two messages.</summary>
    public void PublishClusterConfig()
    {
        lock (_handshakeGate)
        {
            if (_handshaken)
            {
                Post(new ClusterConfig(_clusterConfig()));
            }
        }
    }

    private sealed class LinkSink(FrontConnection connection, ulong sessionId) : IPacketSink
    {
        private volatile bool _stopped;
        public QueueBudget Budget { get; } = new();
        public bool Stopped => _stopped;

        public void Stop() => _stopped = true;

        public void Disconnect(string reason) => connection.Disconnect(sessionId, this, reason);

        public void Send(PyValue packet)
        {
            if (_stopped)
                return;

            // Account for the frame prefix, kind and session id before allocating the payload.
            const int envelope = sizeof(uint) + sizeof(byte) + sizeof(ulong);
            var maxFrame = Math.Min(
                Math.Min(connection._options.MaxQueuedOutboundBytesPerSession, connection._options.MaxQueuedOutboundBytesPerConnection),
                sizeof(uint) + HostCodec.MaxFrame);
            var maxPayload = (int)Math.Max(0, maxFrame - envelope);
            try
            {
                connection.PostFrame(HostCodec.EncodeSendPacket(sessionId, packet, maxPayload), this);
            }
            catch (MarshalException error) when (error.Kind == MarshalErrorKind.EncodedSizeLimitExceeded)
            {
                Disconnect("OutgoingOverloaded");
            }
        }
    }

    // ── framing ─────────────────────────────────────────────────────────────

    /// <summary>The next frame's payload, or null when the front closed cleanly between frames.</summary>
    private async Task<byte[]?> ReadFrameAsync(byte[] header, CancellationToken ct)
    {
        var read = 0;
        while (read < header.Length)
        {
            var count = await _stream.ReadAsync(header.AsMemory(read), ct);
            if (count == 0)
            {
                return read == 0 ? null : throw new HostLinkException(HostLinkError.Truncated, "the front closed in the middle of a frame");
            }
            read += count;
        }
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length > HostCodec.MaxFrame)
        {
            throw new HostLinkException(HostLinkError.FrameTooLarge, $"a frame of {length} bytes exceeds {HostCodec.MaxFrame}");
        }
        var payload = new byte[length];
        try
        {
            await _stream.ReadExactlyAsync(payload, ct);
        }
        catch (EndOfStreamException)
        {
            throw new HostLinkException(HostLinkError.Truncated, "the front closed in the middle of a frame");
        }
        return payload;
    }

    /// <summary>Writes queued frames, batching whatever has piled up into one write.</summary>
    private async Task WriteLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var used = 0;
        var reader = _outgoing.Reader;
        while (await reader.WaitToReadAsync(ct))
        {
            while (reader.TryRead(out var queued))
            {
                var frame = queued.Bytes;
                if (queued.Flushed is { } flushed)
                {
                    if (used > 0)
                    {
                        await _stream.WriteAsync(buffer.AsMemory(0, used), ct);
                        used = 0;
                    }
                    await _stream.FlushAsync(ct);
                    flushed.TrySetResult();
                    continue;
                }
                queued.SessionBudget?.Release(frame.Length);
                queued.ConnectionBudget?.Release(frame.Length);
                if (used > 0 && used + frame.Length > buffer.Length)
                {
                    await _stream.WriteAsync(buffer.AsMemory(0, used), ct);
                    used = 0;
                }
                if (frame.Length > buffer.Length)
                {
                    await _stream.WriteAsync(frame, ct);
                    continue;
                }
                frame.CopyTo(buffer.AsSpan(used));
                used += frame.Length;
            }
            if (used > 0)
            {
                await _stream.WriteAsync(buffer.AsMemory(0, used), ct);
                used = 0;
            }
            await _stream.FlushAsync(ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await _writer;
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        _stop.Dispose();
        await _stream.DisposeAsync();
    }
}

/// <summary>Runs one session's packets one at a time, in the order they arrived.</summary>
internal sealed class SessionActor
{
    private readonly ClientSession _session;
    private readonly PacketDispatcher _dispatcher;
    private readonly HostOptions _options;
    private readonly Action<string> _disconnect;
    private readonly CancellationToken _ct;
    private readonly Channel<ReadOnlyMemory<byte>> _inbox = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new UnboundedChannelOptions { SingleReader = true });
    private int _pending;
    private long _pendingBytes;

    public SessionActor(ClientSession session, PacketDispatcher dispatcher, HostOptions options, Action<string> Disconnect, CancellationToken ct)
    {
        _session = session;
        _dispatcher = dispatcher;
        _options = options;
        _disconnect = Disconnect;
        _ct = ct;
    }

    public Task Completion { get; private set; } = Task.CompletedTask;

    public void Start() => Completion = Task.Run(RunAsync, CancellationToken.None);

    public bool TryReserve(int length)
    {
        var pending = Interlocked.Increment(ref _pending);
        var pendingBytes = Interlocked.Add(ref _pendingBytes, length);
        if (pending > _options.MaxPendingPacketsPerSession || pendingBytes > _options.MaxPendingBytesPerSession)
        {
            Release(length);
            _options.Log?.Invoke($"session {_session.SessionId}: inbound queue exceeded its packet or byte budget; cutting it off");
            _disconnect("Overloaded");
            return false;
        }
        return true;
    }

    public void Release(int length)
    {
        Interlocked.Decrement(ref _pending);
        Interlocked.Add(ref _pendingBytes, -length);
    }

    public void PostReserved(ReadOnlyMemory<byte> packet)
    {
        if (!_inbox.Writer.TryWrite(packet))
            Release(packet.Length);
    }

    public void Complete() => _inbox.Writer.TryComplete();

    private async Task RunAsync()
    {
        try
        {
            await RunLoopAsync();
        }
        finally
        {
            if (_options.SessionClosingAsync is { } closing)
            {
                try
                {
                    await closing(_session);
                }
                catch (Exception error)
                {
                    _options.Log?.Invoke($"session {_session.SessionId}: could not persist character logoff ({error.GetType().Name})");
                }
            }
            _session.Close();
            try
            {
                using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var released = await _dispatcher.ReleaseSessionBoundObjectsAsync(_session, cleanupTimeout.Token);
                if (released > 0)
                    _options.Log?.Invoke($"session {_session.SessionId}: released {released} bound objects at disconnect");
            }
            catch (Exception error)
            {
                _options.Log?.Invoke($"session {_session.SessionId}: bound-object cleanup remains pending ({error.GetType().Name})");
            }
            if (_options.SessionClosedAsync is { } closed)
            {
                try
                {
                    await closed(_session);
                }
                catch (Exception error)
                {
                    _options.Log?.Invoke($"session {_session.SessionId}: could not persist session end ({error.GetType().Name})");
                }
            }
        }
    }

    private async Task RunLoopAsync()
    {
        await foreach (var payload in _inbox.Reader.ReadAllAsync())
        {
            try
            {
                if (Environment.GetEnvironmentVariable("EVE_TRACE_LOGIN") == "1"
                    && !payload.IsEmpty
                    && payload.Span[0] == 0x78)
                {
                    _options.Log?.Invoke(
                        $"[login-trace] zlib-inbound session={_session.SessionId} bytes={payload.Length}");
                }
                var value = MarshalCodec.DecodeInbound(payload);
                await _dispatcher.DispatchAsync(value, _session, _ct);
            }
            catch (MarshalException error) when (error.Kind == MarshalErrorKind.AllocationBudgetExceeded)
            {
                _options.Log?.Invoke($"session {_session.SessionId}: refused an over-budget marshal packet");
                _disconnect("InvalidPacket");
                return;
            }
            catch (MarshalException error)
            {
                _options.Log?.Invoke($"session {_session.SessionId}: refused an undecodable packet: {error.Message}");
                _disconnect("InvalidPacket");
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                _options.Log?.Invoke($"session {_session.SessionId}: refused an invalid packet ({error.GetType().Name})");
                _disconnect("InvalidPacket");
                return;
            }
            finally
            {
                Release(payload.Length);
            }
        }
    }
}
