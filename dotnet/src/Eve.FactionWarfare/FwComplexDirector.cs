using Eve.Events;
using Eve.Scheduler;
using Eve.Wallet;

namespace Eve.FactionWarfare;

/// <summary>
/// Runs the complexes on the durable scheduler: a recurring tick (<see cref="FwComplexes.Tick"/>) spawns the missing complexes and advances their capture timers in its
/// job transaction. Each resolved complex is published in that transaction (<see cref="ResolvedTopic"/>), so its notices go out after the commit.
/// </summary>
public sealed class FwComplexDirector
{
    public const string TickJob = "factionwarfare.complexes.tick";
    public const string ResolvedTopic = "factionwarfare.complex_resolved";
    public const string CaptureStateTopic = "factionwarfare.complex_capture_state";
    /// <summary>A battlefield's balls and score after a tick (the host places and updates the balls; a closed battlefield's are taken out).</summary>
    public const string BattlefieldStateTopic = "factionwarfare.battlefield_state";
    /// <summary>A battlefield won in a tick (the host notifies its system).</summary>
    public const string BattlefieldWonTopic = "factionwarfare.battlefield_won";

    /// <summary>Counts the deaths of the complexes' guards.</summary>
    public const string GuardKillSubscriber = "factionwarfare.guard-kills";
    public const string NpcKilledTopic = "npc.killed";

    private readonly FwStore _store;
    private readonly DurableScheduler _scheduler;
    private readonly EventBus _bus;
    private readonly IFwComplexSites _sites;
    private readonly IFwRewards _rewards;
    private readonly LoyaltyPointStore _loyalty;
    private readonly long _captureEpochMs;
    public Func<CancellationToken, ValueTask<IReadOnlyDictionary<long, IReadOnlyCollection<long>>>>? ReadWarzoneNeighborsAsync { get; init; }

    public FwComplexDirector(FwStore store, DurableScheduler scheduler, EventBus bus, IFwComplexSites sites, IFwRewards rewards, LoyaltyPointStore loyalty)
    {
        (_store, _scheduler, _bus, _sites, _rewards, _loyalty) = (store, scheduler, bus, sites, rewards, loyalty);
        _captureEpochMs = scheduler.Now;
    }

    /// <summary>Registers the tick job and the guards' subscriber, and schedules the tick. Call it before the scheduler and the event bus start.</summary>
    public async Task AttachAsync()
    {
        _scheduler.Register(TickJob, (context, token) => TickAsync(context, token));
        _bus.Subscribe(GuardKillSubscriber, [NpcKilledTopic], async (context, token) =>
        {
            if (context.Event.Json().TryGetProperty("shipId", out var ship) && ship.TryGetInt64(out long shipId))
                await _store.GuardKilledAsync(context.Connection, context.Transaction, shipId, context.Event.OccurredMs, token);
        });
        await _scheduler.EnsureRecurringAsync(TickJob, "tick", FwComplexes.Tick);
    }

    private async Task TickAsync(JobContext context, CancellationToken cancellationToken)
    {
        var credited = new List<LoyaltyPointChange>();
        var resolved = await FwComplexTicker.TickAsync(_store, _sites, context.Connection, context.Transaction, context.NowMs, cancellationToken,
            (state, token) => _bus.PublishInTransactionAsync(context.Connection, context.Transaction, CaptureStateTopic, state,
                $"{state.ComplexId}:{context.NowMs}", token), ReadWarzoneNeighborsAsync, _rewards, credited, _captureEpochMs);
        foreach (var resolution in resolved)
            await _bus.PublishInTransactionAsync(context.Connection, context.Transaction, ResolvedTopic, resolution, resolution.ComplexId.ToString(), cancellationToken);
        var (states, wins, loyaltyChanges) = await FwBattlefieldTicker.TickAsync(
            _store, _sites, _rewards, context.Connection, context.Transaction, context.NowMs, cancellationToken, _captureEpochMs);
        foreach (var change in credited.Concat(loyaltyChanges))
            context.AfterCommit(_ =>
            {
                _loyalty.AnnounceCommitted(change);
                return Task.CompletedTask;
            });
        foreach (var state in states)
            await _bus.PublishInTransactionAsync(context.Connection, context.Transaction, BattlefieldStateTopic, state, $"{state.BattlefieldId}:{context.NowMs}", cancellationToken);
        foreach (var win in wins)
            await _bus.PublishInTransactionAsync(context.Connection, context.Transaction, BattlefieldWonTopic, win, win.BattlefieldId.ToString(), cancellationToken);
    }
}
