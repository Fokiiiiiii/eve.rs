using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Events;
using Eve.Scheduler;
using Npgsql;
using static Eve.Host.Persistence.Billing.CharacterBillNotifications;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private const string FriendlyFireTimerTopic = "corporation.friendly-fire.timer";
    private sealed record FriendlyFireTimer(long CorporationId, long CharacterId, bool Enable, long Finish, bool Completed = false);

    private async Task WriteFriendlyFireTimerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long corporationId, long actor, bool enable, long finish, CancellationToken token)
    {
        var timer = new FriendlyFireTimer(corporationId, actor, enable, finish);
        await foundations.Events.PublishInTransactionAsync(connection, transaction, FriendlyFireTimerTopic, timer,
            $"corporation:{corporationId}", token);
        await foundations.Scheduler.ScheduleAsync(connection, transaction,
            new JobSpec(FriendlyFireTimerTopic, (finish - DateTime.UnixEpoch.ToFileTimeUtc()) / TimeSpan.TicksPerMillisecond)
            {
                Key = $"corporation:{corporationId}",
                Payload = timer,
                OnDuplicate = OnDuplicate.Replace,
            }, token);
    }

    private void SubscribeFriendlyFireInbox()
    {
        foundations.Scheduler.Register(FriendlyFireTimerTopic, async (job, token) =>
        {
            var timer = job.Payload<FriendlyFireTimer>()!;
            var corporation = await corporations.GetForUpdateAsync(job.Connection, job.Transaction, timer.CorporationId, token);
            if (corporation is not { Deleted: false } || corporation.Settings.ValueKind != JsonValueKind.Object ||
                !corporation.Settings.TryGetProperty("aggressionSettings", out var settings) ||
                settings.ValueKind != JsonValueKind.Object ||
                !settings.TryGetProperty(timer.Enable ? "enableAfter" : "disableAfter", out var finish) ||
                !long.TryParse(finish.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var current) ||
                current != timer.Finish)
                return;

            await foundations.Events.PublishOnceInTransactionAsync(job.Connection, job.Transaction, FriendlyFireTimerTopic,
                timer with { Completed = true }, $"friendly-fire:{timer.CorporationId}:{timer.Finish}:{timer.Enable}", token);
        });

        foundations.Events.Subscribe("corporation.friendly-fire.inbox", [FriendlyFireTimerTopic], async (context, token) =>
        {
            var timer = context.Event.Payload<FriendlyFireTimer>()!;
            var type = timer.Completed ? (timer.Enable ? 145 : 146) : (timer.Enable ? 143 : 144);
            var data = new JsonObject { ["corpID"] = timer.CorporationId };
            if (!timer.Completed)
            {
                data["charID"] = timer.CharacterId;
                data["timeFinished"] = FiletimeLong(timer.Finish);
            }
            var recipients = await corporations.ActiveMemberCharacterIdsAsync(context.Connection, context.Transaction, timer.CorporationId, token);
            await notificationMailbox!.WriteNotificationsAsync(timer.Completed ? timer.CorporationId : timer.CharacterId,
                type, 3, recipients, $"friendly-fire:{context.Event.Id}", data, token, context);
        });
    }
}
