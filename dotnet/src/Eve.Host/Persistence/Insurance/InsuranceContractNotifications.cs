using System.Text.Json.Nodes;
using Eve.Scheduler;
using Eve.Services;
using Npgsql;

namespace Eve.Host;

internal sealed record InsuranceContractNotice(long ContractId, long ShipId, long TypeId, long RecipientId,
    int NotificationType, int? Reason = null)
{
    internal const int Invalidated = 36;
    internal const int Expired = 54;
    internal const int Issued = 55;

    internal string Key => FormattableString.Invariant($"insurance-contract:{ContractId}:{NotificationType}");

    internal JsonObject WireData()
    {
        var data = new JsonObject { ["typeID"] = TypeId };
        if (NotificationType == Issued)
            data["itemID"] = ShipId;
        if (Reason is { } reason)
            data["reason"] = reason;
        return data;
    }
}

internal sealed class InsuranceContractNotifications(DurableScheduler scheduler)
{
    internal const string Kind = "insurance.contract-notice";
    private sealed record Delivery(InsuranceContractNotice Notice, bool CheckExpiration);

    internal Task ScheduleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        InsuranceContractNotice notice, CancellationToken token, long? expirationFiletime = null)
    {
        if (!HasRecipient(notice))
            return Task.CompletedTask;
        return scheduler.ScheduleAsync(connection, transaction, Spec(notice, expirationFiletime), token);
    }

    internal Task RestoreExpirationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<(InsuranceContractNotice Notice, long Expires)> expirations) =>
        scheduler.EnsureOneShotsAsync(connection, transaction, expirations
            .Where(entry => HasRecipient(entry.Notice))
            .Select(entry => Spec(entry.Notice, entry.Expires) with { OnDuplicate = OnDuplicate.Replace })
            .DistinctBy(job => job.Key).ToArray());

    private static bool HasRecipient(InsuranceContractNotice notice) => notice.RecipientId > 0 && notice.ContractId > 0;

    private JobSpec Spec(InsuranceContractNotice notice, long? expirationFiletime)
    {
        var runAt = expirationFiletime is { } expires
            ? (expires - Py.FileTimeFromUnixMs(0) + 9_999L) / 10_000L
            : scheduler.Now;
        return new JobSpec(Kind, runAt)
        {
            Key = notice.Key,
            // If renewal or invalidation observes expiry first, the notice no longer needs the old policy row.
            OnDuplicate = expirationFiletime is null ? OnDuplicate.Replace : OnDuplicate.Keep,
            Payload = new Delivery(notice, expirationFiletime is not null),
        };
    }

    internal void Register(Func<InsuranceContractNotice, CancellationToken, Task> checkExpirationAsync,
        Func<InsuranceContractNotice, CancellationToken, Task> deliverAsync) =>
        scheduler.Register(Kind, async (context, token) =>
        {
            var delivery = context.Payload<Delivery>() ?? throw new InvalidDataException("Insurance notice payload is missing.");
            if (delivery.CheckExpiration)
                await checkExpirationAsync(delivery.Notice, token);
            else
                await deliverAsync(delivery.Notice, token);
        });

    internal void Wake() => scheduler.Wake();
}
