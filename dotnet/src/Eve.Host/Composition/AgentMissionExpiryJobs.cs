using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Host.Persistence.Mail;
using Eve.Events;
using Eve.Scheduler;

namespace Eve.Host;

/// <summary>Schedules mission offer and accepted-mission deadlines and announces the committed expiry transition.</summary>
internal sealed class AgentMissionExpiryJobs(
    AgentMissionStore store,
    DurableScheduler scheduler,
    EventBus events,
    PersistenceTransactionMailbox? mailbox = null)
{
    public const string ExpiredTopic = AgentMissionStore.ExpiredTopic;
    private const string ExpiredSubscriber = "agents.mission.expired.notify";

    public void Register()
    {
        scheduler.Register(AgentMissionStore.ExpiryJobKind, async (job, cancellationToken) =>
        {
            var expiry = job.Payload<AgentMissionExpiry>()
                ?? throw new InvalidOperationException("agent mission expiry job has no deadline payload");
            var change = await store.ExpireInAsync(
                job.Connection, job.Transaction, expiry,
                DateTimeOffset.FromUnixTimeMilliseconds(job.NowMs), cancellationToken);
            if (change is null) return;
            await events.PublishAsync(job.Connection, job.Transaction, ExpiredTopic, change,
                AgentMissionStore.ExpiryJobKey(change.CharacterId, change.AgentId), cancellationToken);
            events.Wake();
        });

        events.Subscribe(ExpiredSubscriber, [ExpiredTopic], async (context, token) =>
        {
            var change = context.Event.Payload<AgentMissionChange>()
                ?? throw new InvalidOperationException("agent mission expiry event has no transition");
            if (mailbox is not null)
            {
                var offered = change.From == AgentMissionState.Offered;
                var data = offered
                    ? new JsonObject
                    {
                        ["header"] = new JsonArray("Notifications/NotificationNames/MissionOfferExpiration", new JsonObject()),
                        ["body"] = change.MissionNameId > 0 ? JsonValue.Create(change.MissionNameId) : JsonValue.Create(change.MissionTitle),
                    }
                    : new JsonObject { ["agentID"] = change.AgentId, ["missionName"] = change.MissionTitle };
                await mailbox.WriteNotificationsAsync(change.AgentId, offered ? 71 : 72, 1, [change.CharacterId],
                    $"mission-expiry:{change.Reference}", data, token, context);
            }
            context.AfterCommit(_ =>
            {
                store.Announce(change);
                return Task.CompletedTask;
            });
        });
    }

    public async Task RestoreAsync(Func<long, long?> expirationMinutesOf, CancellationToken cancellationToken = default)
    {
        foreach (var mission in await store.ReadActiveAsync(cancellationToken))
            await store.EnsureExpiryScheduledAsync(mission, expirationMinutesOf(mission.Content.MissionId), cancellationToken);
    }
}
