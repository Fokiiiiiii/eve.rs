using Eve.Events;
using Eve.Modding;
using Eve.Services.Core;
using Eve.Ships;
using Eve.Wallet;

namespace Eve.Host.DailyGoals;

/// <summary>
/// What advances the daily goals. Mining, salvage, dead NPCs and manufacturing jobs are events of the bus, counted in the subscriber's own transaction, so each counts once.
/// Loyalty points, jumps and scanned signatures have no event; they are counted as they happen.
/// </summary>
public static class DailyGoalEvents
{
    /// <summary>The name keeps the cursor of the recorder that came before.</summary>
    public const string SubscriberName = "mining.daily_goal";

    private const int JobInstalled = 1;

    public static void Subscribe(DailyGoalService goals, EventBus events, LoyaltyPointStore loyalty)
    {
        events.Subscribe(SubscriberName, [OreMinedEvent.Topic, SalvageWreckedEvent.Topic, GameTopics.NpcKilled, IndustryJobEvents.Changed],
            (context, token) => RecordAsync(goals, context, token));
        loyalty.BalanceCommitted += change =>
        {
            if (change.Holder.Kind == LoyaltyHolderKind.Character && change.After > change.Before && change.IssuerCorpId != DailyGoalCatalog.EvermarkIssuer)
                _ = goals.RecordAsync(change.Holder.Id, GoalActivity.EarnLoyaltyPoints, change.After - change.Before);
        };
    }

    private static async Task RecordAsync(DailyGoalService goals, EventContext context, CancellationToken cancellationToken)
    {
        if (CountOf(context.Event) is not { } count)
            return;
        var afterCommit = new List<Action>();
        await goals.RecordAsync(context.Connection, context.Transaction, count.CharacterId, count.Activity, count.Amount, context.Event.OccurredMs, afterCommit, cancellationToken);
        if (afterCommit.Count > 0)
        {
            context.AfterCommit(_ =>
            {
                afterCommit.ForEach(action => action());
                return Task.CompletedTask;
            });
        }
    }

    /// <summary>Whom an event counts for, and what; null when it counts for nobody. Ice and gas are not ore.</summary>
    public static (long CharacterId, GoalActivity Activity, long Amount)? CountOf(DomainEvent fact) => fact.Topic switch
    {
        OreMinedEvent.Topic when fact.Payload<OreMinedEvent>() is { YieldKind: "ore" } ore => (ore.CharacterId, GoalActivity.MineOre, ore.Quantity),
        SalvageWreckedEvent.Topic when fact.Payload<SalvageWreckedEvent>() is { } wreck => (wreck.CharacterId, GoalActivity.SalvageWreck, 1),
        GameTopics.NpcKilled when fact.Payload<NpcKilledEvent>() is { } kill => (kill.CharacterId, GoalActivity.KillNpc, 1),
        IndustryJobEvents.Changed when fact.Payload<IndustryJobChangedEvent>() is { Status: JobInstalled, InstalledActivityId: IndustryRules.Manufacturing } job
            => (job.InstallerId, GoalActivity.InstallManufacturingJob, 1),
        _ => null,
    };
}
