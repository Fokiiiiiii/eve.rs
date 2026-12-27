using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Eve.Services.Space;

/// <summary>
/// Keeps the rounds a turret in space has spent. The simulation tells the host after every shot how many rounds a gun has left; this writes them to the stack of the
/// charge, for each session on a lane of its own and in the order they were told, so a later count is never overwritten by an earlier one and a message never waits on
/// the database. What is told in a burst is written once (the last count of each module). A lane is flushed (every count told so far is written) before something reads
/// or moves what the guns hold: the ship docks, dies or leaves, a gun is started, and the host stops. Work that changes what a gun holds (a pilot loads or unloads it in
/// space) is queued on the lane too, at the place the simulation's answer came in: it runs after every count that was told before the answer is written, and before any
/// that is told after it. Heat damage and repairs share a separate lane per session so their writes cannot stall a reload.
/// </summary>
internal sealed class ChargeSpentQueue(Func<long, long, long, Task> persist, Action<string>? log,
    Func<long, long, IReadOnlyDictionary<long, double>, Task>? persistHeat = null)
{
    /// <summary>How often a waiting flush reports that the lane is still waiting for the database.</summary>
    private static readonly TimeSpan FlushLogInterval = TimeSpan.FromSeconds(15);

    internal const int BatchLimit = 32;
    private static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(50);
    private const int InitialRetryDelayMilliseconds = 100;
    private const int MaximumRetryDelayMilliseconds = 10_000;

    private readonly record struct Entry(long CharacterId, long ModuleId, long RoundsLeft, TaskCompletionSource? Flushed,
        Func<Task>? Work = null, Func<Task>? Crystal = null, Dictionary<long, double>? Heat = null);

    private sealed class Lane
    {
        public Channel<Entry> Channel { get; } = System.Threading.Channels.Channel.CreateUnbounded<Entry>(new UnboundedChannelOptions { SingleReader = true });

        public Task Worker { get; set; } = Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<(ulong Session, bool Heat), Lane> _lanes = new();

    /// <summary>Queues the count of one module of a session. Never waits.</summary>
    public void Enqueue(ulong session, long characterId, long moduleId, long roundsLeft)
    {
        Write((session, false), new Entry(characterId, moduleId, roundsLeft, null));
    }

    /// <summary>
    /// Queues work for the session's lane: it runs when the counts queued before it are written, alone, and the counts queued after it are written after it. Never waits. The work
    /// must not throw (it is the caller's to see to its own errors).
    /// </summary>
    public void EnqueueWork(ulong session, Func<Task> work) =>
        Write((session, false), new Entry(0, 0, 0, null, work));

    public void EnqueueCrystal(ulong session, long characterId, long moduleId, Func<Task> write) =>
        Write((session, false), new Entry(characterId, moduleId, 0, null, Crystal: write));

    public void EnqueueHeat(ulong session, long characterId, long shipId, Dictionary<long, double> damage) =>
        Write((session, true), new Entry(characterId, shipId, 0, null, Heat: damage));

    public void EnqueueHeatWork(ulong session, Func<Task> work) =>
        Write((session, true), new Entry(0, 0, 0, null, work));

    private void Write((ulong Session, bool Heat) key, Entry entry)
    {
        // A lane closed between lookup and write has already been removed. Retry on its replacement.
        var spin = new SpinWait();
        while (!LaneOf(key).Channel.Writer.TryWrite(entry))
        {
            spin.SpinOnce();
        }
    }

    private Lane LaneOf((ulong Session, bool Heat) key) => _lanes.GetOrAdd(key, _ =>
    {
        var lane = new Lane();
        lane.Worker = Task.Run(() => RunAsync(lane));
        return lane;
    });

    /// <summary>Completes when every count queued for the session before the call is written (at once when there are none).</summary>
    public Task FlushAsync(ulong session) => FlushAsync(session, heat: false);

    public Task FlushHeatAsync(ulong session) => FlushAsync(session, heat: true);

    private async Task FlushAsync(ulong session, bool heat)
    {
        if (!_lanes.TryGetValue((session, heat), out var lane))
        {
            return;
        }
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!lane.Channel.Writer.TryWrite(new Entry(0, 0, 0, flushed)))
        {
            await WaitAsync(lane.Worker, session).ConfigureAwait(false); // closed: what it held is written when its worker ends
            return;
        }
        await WaitAsync(flushed.Task, session).ConfigureAwait(false);
    }

    public Task FlushAllAsync(ulong session) => Task.WhenAll(FlushAsync(session), FlushHeatAsync(session));

    /// <summary>Drain both lanes when the session leaves space.</summary>
    public Task CloseAsync(ulong session) =>
        Task.WhenAll(CloseLaneAsync((session, false)), CloseLaneAsync((session, true)));

    private async Task CloseLaneAsync((ulong Session, bool Heat) key)
    {
        if (!_lanes.TryRemove(key, out var lane))
        {
            return;
        }
        lane.Channel.Writer.TryComplete();
        await WaitAsync(lane.Worker, key.Session).ConfigureAwait(false);
    }

    /// <summary>Flushes and closes every lane: the host stops.</summary>
    public async Task CloseAllAsync()
    {
        await Task.WhenAll(_lanes.Keys.Select(CloseLaneAsync)).ConfigureAwait(false);
    }

    private async Task WaitAsync(Task task, ulong session)
    {
        while (true)
        {
            try
            {
                await task.WaitAsync(FlushLogInterval).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                if (task.IsCompleted)
                {
                    await task.ConfigureAwait(false);
                    return;
                }
                log?.Invoke($"the rounds spent by session {session} are still waiting for the database after {FlushLogInterval.TotalSeconds:0} seconds");
            }
        }
    }

    private async Task RunAsync(Lane lane)
    {
        var reader = lane.Channel.Reader;
        var batch = new Dictionary<(long Character, long Item, bool Crystal), Entry>();
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            Entry barrier = default;
            using var deadline = new CancellationTokenSource(BatchWindow);
            for (var count = 0; count < BatchLimit && !deadline.IsCancellationRequested; count++)
            {
                if (!reader.TryRead(out var entry))
                {
                    try
                    {
                        if (!await reader.WaitToReadAsync(deadline.Token).ConfigureAwait(false) || !reader.TryRead(out entry))
                            break;
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                    {
                        break;
                    }
                }
                if (entry.Flushed is not null || entry.Work is not null)
                {
                    barrier = entry;
                    break;
                }

                // Counts and crystal wear are absolute. Heat notifications carry deltas.
                var key = (entry.CharacterId, entry.ModuleId, entry.Crystal is not null);
                if (entry.Heat is { } heat && batch.TryGetValue(key, out var previous) && previous.Heat is { } accumulated)
                {
                    foreach (var (module, amount) in heat)
                        accumulated[module] = accumulated.GetValueOrDefault(module) + amount;
                }
                else
                    batch[key] = entry;
            }
            foreach (var entry in batch.Values)
            {
                Task Write() => entry.Heat is { } heat
                    ? persistHeat!(entry.CharacterId, entry.ModuleId, heat)
                    : entry.Crystal?.Invoke() ?? persist(entry.CharacterId, entry.ModuleId, entry.RoundsLeft);
                await RetryWriteAsync(entry.ModuleId, Write).ConfigureAwait(false);
            }
            if (barrier.Work is { } work)
                await work().ConfigureAwait(false);
            barrier.Flushed?.TrySetResult();
        }
    }

    internal async Task RetryWriteAsync(long moduleId, Func<Task> write)
    {
        var retryDelayMilliseconds = InitialRetryDelayMilliseconds;
        while (true)
        {
            try
            {
                await write().ConfigureAwait(false);
                return;
            }
            catch (Exception error)
            {
                log?.Invoke($"the rounds of module {moduleId} could not be written; retrying in {retryDelayMilliseconds} ms: {error.Message}");
                await Task.Delay(retryDelayMilliseconds).ConfigureAwait(false);
                retryDelayMilliseconds = Math.Min(retryDelayMilliseconds * 2, MaximumRetryDelayMilliseconds);
            }
        }
    }
}
