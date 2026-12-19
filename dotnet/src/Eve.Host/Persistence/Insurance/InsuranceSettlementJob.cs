using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Npgsql;

namespace Eve.Host;

internal static class InsuranceSettlementJob
{
    internal const string Kind = "insurance.settle";

    internal static Task ScheduleAsync(DurableScheduler scheduler, NpgsqlConnection connection,
        NpgsqlTransaction transaction, ShipLoss loss, long runAtMs, CancellationToken token) =>
        scheduler.ScheduleAsync(connection, transaction, Spec(loss, runAtMs), token);

    internal static JobSpec Spec(ShipLoss loss, long runAtMs) =>
        new(Kind, runAtMs)
        {
            Key = $"ship:{loss.ShipId}",
            OnDuplicate = OnDuplicate.Keep,
            Payload = new InsuranceLossSettlementRequest(loss.ShipId, loss.ShipId,
                loss.OccurredAtFiletime > 0 ? loss.OccurredAtFiletime : Py.FileTimeFromUnixMs(runAtMs),
                loss.Cause == ShipLossCause.Concord, loss.CharacterId, 0, loss.ShipTypeId),
        };

    internal static void Register(DurableScheduler scheduler,
        Func<InsuranceLossSettlementRequest, CancellationToken, ValueTask<InsuranceMutationResult>> settle) =>
        scheduler.Register(Kind, async (context, token) =>
        {
            var loss = context.Payload<InsuranceLossSettlementRequest>()
                ?? throw new InvalidDataException("Insurance settlement job has no loss.");
            var result = await settle(loss, token);
            if (result.Status is not (InsuranceMutationStatus.Applied or InsuranceMutationStatus.AlreadyApplied
                or InsuranceMutationStatus.NotEligible))
                throw new InvalidOperationException($"Insurance settlement failed: {result.Status}");
        });
}
