using System.Threading.Channels;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host;

/// <summary>Serializes presence notices after their character-session map changes.</summary>
internal sealed class OnlineStatusNotifications : IAsyncDisposable
{
    private abstract record Work;
    private sealed record Changed(long CharacterId, bool Online, IReadOnlyList<(long CharacterId, ClientSession Session)> Recipients,
        long? WatchObserver = null, bool RemovedWatch = false) : Work;
    private sealed record Barrier(TaskCompletionSource Completion) : Work;
    private sealed record Retry : Work;

    private readonly Channel<Work> _queue = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions
    {
        SingleReader = true,
        AllowSynchronousContinuations = false,
    });
    private readonly Func<long, CancellationToken, ValueTask<IReadOnlyCollection<long>>> _readWatchlist;
    private readonly Func<long, ClientSession?> _currentSession;
    private readonly Action<string> _log;
    private readonly Task _worker;

    public OnlineStatusNotifications(
        Func<long, CancellationToken, ValueTask<IReadOnlyCollection<long>>> readWatchlist,
        Func<long, ClientSession?> currentSession,
        Action<string>? log = null)
    {
        _readWatchlist = readWatchlist;
        _currentSession = currentSession;
        _log = log ?? (message => Console.Error.WriteLine($"eve-host: {message}"));
        _worker = RunAsync();
    }

    public void Enqueue(long characterId, bool online, IReadOnlyList<(long CharacterId, ClientSession Session)> recipients) =>
        _queue.Writer.TryWrite(new Changed(characterId, online, recipients));

    internal void WatchAdded(long owner, long observer)
    {
        if (owner != observer && _currentSession(owner) is not null && _currentSession(observer) is { } session)
            _queue.Writer.TryWrite(new Changed(owner, true, [(observer, session)], WatchObserver: observer));
    }

    internal void WatchRemoved(long owner, long observer)
    {
        if (owner != observer && _currentSession(observer) is { } session)
            _queue.Writer.TryWrite(new Changed(owner, false, [(observer, session)], WatchObserver: observer, RemovedWatch: true));
    }

    internal async Task FlushAsync()
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _queue.Writer.WriteAsync(new Barrier(barrier));
        await barrier.Task;
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _worker;
    }

    private async Task RunAsync()
    {
        var pending = new Dictionary<(long Owner, long? Observer), Changed>();
        using var timer = new Timer(_ => _queue.Writer.TryWrite(new Retry()));
        var retryScheduled = false;
        await foreach (var work in _queue.Reader.ReadAllAsync())
        {
            try
            {
                if (work is Changed changed)
                {
                    pending.Remove(Key(changed));
                    await DeliverAsync(changed, reconcile: false);
                }
                else if (work is Retry)
                {
                    retryScheduled = false;
                    foreach (var change in pending.Values.ToArray())
                    {
                        pending.Remove(Key(change));
                        await DeliverAsync(change, reconcile: true);
                    }
                }
                else if (work is Barrier barrier)
                    barrier.Completion.TrySetResult();
            }
            catch (Exception error)
            {
                _log($"online-status notification failed: {error.Message}");
                if (work is Barrier barrier)
                    barrier.Completion.TrySetException(error);
            }
            if (pending.Count > 0 && !retryScheduled)
            {
                timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                retryScheduled = true;
            }
        }

        async Task DeliverAsync(Changed change, bool reconcile)
        {
            if (await NotifyAsync(change, reconcile) is { } failed)
                pending[Key(change)] = failed;
        }
        static (long, long?) Key(Changed change) => (change.CharacterId, change.WatchObserver);
    }

    private async Task<Changed?> NotifyAsync(Changed change, bool reconcile)
    {
        if (change.CharacterId <= 0)
            return null;

        var recipients = change.Recipients.Where(recipient =>
            recipient.CharacterId > 0 && recipient.CharacterId != change.CharacterId &&
            IsCurrent(recipient.CharacterId, recipient.Session)).ToArray();
        if (recipients.Length == 0)
            return null;

        IReadOnlyCollection<long> targetWatchlist;
        try
        {
            targetWatchlist = await _readWatchlist(change.CharacterId, CancellationToken.None);
        }
        catch (Exception error)
        {
            _log($"online-status watchlist read failed: {error.Message}");
            return change with { Recipients = recipients };
        }
        ClientNotification.Prepared? loggedOn = null, loggedOff = null;
        List<(long CharacterId, ClientSession Session)>? failed = null;
        foreach (var (observerId, session) in recipients)
        {
            try
            {
                var expectsWatch = !change.RemovedWatch;
                if (targetWatchlist.Contains(observerId) != expectsWatch ||
                    !(await _readWatchlist(observerId, CancellationToken.None)).Contains(change.CharacterId) ||
                    !IsCurrent(observerId, session))
                    continue;
            }
            catch (Exception error)
            {
                _log($"online-status watchlist read for {observerId} failed: {error.Message}");
                (failed ??= []).Add((observerId, session));
                continue;
            }
            try
            {
                var online = !change.RemovedWatch && (reconcile || change.WatchObserver is not null
                    ? _currentSession(change.CharacterId) is { } target && IsCurrent(change.CharacterId, target)
                    : change.Online);
                if (change.WatchObserver is not null && !change.RemovedWatch && !online)
                    continue;
                session.SendNotification(online
                    ? loggedOn ??= new("OnContactLoggedOn", "clientID", new PyLong(change.CharacterId))
                    : loggedOff ??= new("OnContactLoggedOff", "clientID", new PyLong(change.CharacterId)));
            }
            catch (Exception error)
            {
                _log($"online-status notification to {observerId} failed: {error.Message}");
            }
        }
        return failed is null ? null : change with { Recipients = failed };
    }

    private bool IsCurrent(long characterId, ClientSession session) =>
        !session.IsClosed && session.CharacterId == characterId && ReferenceEquals(_currentSession(characterId), session);
}
