using System.Collections.Concurrent;
using Eve.Characters;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;

namespace Eve.Services.Core;

/// <summary>
/// Online time is checkpointed while the account is connected and frozen on departure.
/// A new host resumes the last saved total without counting time spent offline.
/// </summary>
[Service("milestoneMgr")]
public sealed partial class MilestoneMgrService(ILoginMilestoneStore store, LocalTimers timers, Func<long> nowMs,
    Func<long>? elapsedMs = null) : ICharacterEntryHook
{
    public const int MilestoneId = 1;
    public const int RewardIsk = 500_000;

    private const long CheckpointMs = 60_000;
    private long ElapsedNow() => (elapsedMs ?? nowMs)();

    private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<long, Interval> _intervals = new();
    // A detached interval holds an absolute checkpoint. Repeating its write is safe even if only the acknowledgement was lost.
    private sealed record Interval(ClientSession? Session, long OnlineMs, long StartedMs)
    {
        public long TotalAt(long now) => Session is null ? OnlineMs :
            Math.Min(LoginMilestoneStore.DurationMs, OnlineMs + Math.Max(0, now - StartedMs));
    }

    private static string TimerKey(long accountId) => $"milestone:{accountId}";

    [Method("ProcessCharacterLogon")]
    public async ValueTask<PyValue> ProcessCharacterLogon(ServiceCall call)
    {
        if (call.Session.UserId is { } account and > 0)
            await WithAccountAsync(account, () => StartTimerAsync(account, call.Session, call.Cancellation));
        return PyNone.Instance;
    }

    [Method("ClaimRewards")]
    public async ValueTask<PyValue> ClaimRewards(ServiceCall call)
    {
        if (call.Arg(0) is not PyInt { Value: MilestoneId } || call.Session.UserId is not { } account || account <= 0
            || call.Session.CharacterId is not { } character)
            return PyNone.Instance;
        await WithAccountAsync(account, async () =>
        {
            if (!_intervals.TryGetValue(account, out var interval))
            {
                var stored = await store.ReadAsync(account, call.Cancellation);
                if (!stored.Claimed && !stored.Achieved && stored.OnlineMs >= LoginMilestoneStore.DurationMs)
                    _intervals[account] = interval = new Interval(call.Session, stored.OnlineMs, ElapsedNow());
            }
            if (interval is not null && interval.TotalAt(ElapsedNow()) >= LoginMilestoneStore.DurationMs)
                await SaveAsync(account, interval, call.Cancellation);
            await store.ClaimAsync(account, character, MilestoneId, RewardIsk, nowMs(), call.Cancellation);
        });
        return PyNone.Instance;
    }

    public ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>The character leaves: its time is written, and a milestone it reached meanwhile is kept as reached.</summary>
    public ValueTask OnCharacterLeavingAsync(ClientSession session, long characterId, CancellationToken cancellationToken) =>
        new(StopAsync(session, cancellationToken));

    public Task OnSessionDisconnectedAsync(ClientSession session) => StopAsync(session, CancellationToken.None);

    private Task StopAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (session.UserId is not { } account)
            return Task.CompletedTask;
        var ended = ElapsedNow();
        return WithAccountAsync(account, async () =>
        {
            if (!_intervals.TryGetValue(account, out var interval) || !ReferenceEquals(interval.Session, session))
                return;
            var stopped = new Interval(null, interval.TotalAt(ended), ended);
            _intervals[account] = stopped;
            try { await SaveAsync(account, stopped, cancellationToken); }
            catch (Exception error)
            {
                // The retry owns the frozen checkpoint. Other logoff hooks can finish.
                Console.Error.WriteLine($"milestone: logoff checkpoint pending ({error.GetType().Name})");
            }
        });
    }

    private async Task StartTimerAsync(long accountId, ClientSession session, CancellationToken cancellationToken)
    {
        // the time of a timer that was running is counted first (the same account logged on again, or on another character)
        var progress = await store.ReadAsync(accountId, cancellationToken);
        if (progress.Claimed || progress.Achieved)
        {
            Clear(accountId);
            if (!progress.Claimed) NotifyAchieved(session);
            return;
        }
        var started = ElapsedNow();
        var total = _intervals.TryGetValue(accountId, out var previous)
            ? Math.Max(progress.OnlineMs, previous.TotalAt(started)) : progress.OnlineMs;
        var remaining = LoginMilestoneStore.DurationMs - total;
        if (remaining <= 0)
        {
            var current = new Interval(session, total, started);
            _intervals[accountId] = current;
            await SaveAsync(accountId, current, cancellationToken);
            return;
        }
        await store.WriteAsync(accountId, progress with { OnlineMs = total }, nowMs(), cancellationToken);
        started = ElapsedNow();
        var running = new Interval(session, total, started);
        _intervals[accountId] = running;
        Schedule(accountId, running, TimeSpan.FromMilliseconds(Math.Min(remaining, CheckpointMs)));
        session.SendNotification("OnMilestoneTimerStarted", "clientID", new PyLong(Py.FileTimeFromUnixMs(nowMs() + remaining)));
    }

    private void Schedule(long accountId, Interval interval, TimeSpan delay) =>
        timers.Set(TimerKey(accountId), delay, () => WithAccountAsync(accountId, async () =>
        {
            if (_intervals.TryGetValue(accountId, out var current) && ReferenceEquals(current, interval) &&
                interval.Session is not { IsClosed: true })
                await SaveAsync(accountId, interval, CancellationToken.None);
        }));

    private async Task SaveAsync(long accountId, Interval interval, CancellationToken cancellationToken)
    {
        var now = ElapsedNow();
        var total = interval.TotalAt(now);
        var achieved = total >= LoginMilestoneStore.DurationMs;
        if (interval.Session is not null && interval.OnlineMs != total)
            _intervals[accountId] = interval = new Interval(interval.Session, total, now);
        try
        {
            await store.WriteAsync(accountId, new(total, achieved, false), nowMs(), cancellationToken);
        }
        catch
        {
            Schedule(accountId, interval, TimeSpan.FromSeconds(5));
            throw;
        }
        if (interval.Session is not null && !achieved)
        {
            var remaining = LoginMilestoneStore.DurationMs - interval.TotalAt(ElapsedNow());
            Schedule(accountId, interval, TimeSpan.FromMilliseconds(Math.Min(remaining, CheckpointMs)));
            return;
        }
        Clear(accountId);
        if (interval.Session is { } session) NotifyAchieved(session);
    }

    private void Clear(long accountId)
    {
        timers.Cancel(TimerKey(accountId));
        _intervals.TryRemove(accountId, out _);
    }

    private async Task WithAccountAsync(long accountId, Func<Task> action)
    {
        var gate = _gates[(int)((ulong)accountId % (uint)_gates.Length)];
        await gate.WaitAsync();
        try { await action(); }
        finally { gate.Release(); }
    }

    private static void NotifyAchieved(ClientSession session) =>
        session.SendNotification("OnLoginMilestoneAchieved", "clientID", new PyInt(MilestoneId), new PyInt(RewardIsk));
}
