using Eve.Calendar;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private sealed record FuelBayMove(long PreviousLocationId, long LocationId);

    private void SubscribeControlTowerFuelCalendar()
    {
        foundations.Events.Subscribe("space.control_tower.fuel_calendar",
            [PgItemStore.ItemMovedTopic, SpaceContainers.ControlTowerEligibilityChangedTopic, StructureTimers.UnderAttackTopic], async (context, ct) =>
            {
                if (context.Event.Topic == PgItemStore.ItemMovedTopic && context.Event.Payload<FuelBayMove>() is { } move)
                {
                    // One event can affect two towers. Lock them in the same order for every move.
                    foreach (var id in new[] { move.PreviousLocationId, move.LocationId }.Distinct().Order())
                        await ReconcileControlTowerFuelCalendarAsync(context.Connection, context.Transaction, id, null,
                            context.AfterCommit, ct, isLifecycleChange: false);
                }
                else if (context.Event.Topic == StructureTimers.UnderAttackTopic &&
                    context.Event.Payload<StructureUnderAttack>() is { } hit)
                {
                    await ReconcileControlTowerFuelCalendarAsync(context.Connection, context.Transaction, hit.StructureId, null,
                        context.AfterCommit, ct, isLifecycleChange: false);
                }
                else if (context.Event.Key is { } key && key.StartsWith("tower:", StringComparison.Ordinal) &&
                    long.TryParse(key.AsSpan(6), out var towerId))
                {
                    await ReconcileControlTowerFuelCalendarAsync(context.Connection, context.Transaction, towerId, null,
                        context.AfterCommit, ct);
                }
            });
    }

    private async Task RefreshControlTowerFuelCalendarAsync(long towerId, CancellationToken ct)
    {
        Func<CancellationToken, Task>? publish = null;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ReconcileControlTowerFuelCalendarAsync(connection, transaction, towerId, null, callback => publish = callback, ct);
        await transaction.CommitAsync(ct);
        if (publish is not null)
            await publish(CancellationToken.None);
    }

    private async Task ReconcileControlTowerFuelCalendarAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long towerId, long? completedJobId, Action<Func<CancellationToken, Task>> afterCommit, CancellationToken ct,
        bool isLifecycleChange = true)
    {
        var deadline = await spaceContainers!.ReadControlTowerFuelDeadlineAsync(connection, transaction, towerId, completedJobId, ct);
        if (deadline is null && !isLifecycleChange)
            return;
        var change = await calendarStore.SetControlTowerFuelEventAsync(connection, transaction, towerId,
            deadline?.CorporationId ?? 0, deadline?.TowerName ?? "",
            deadline?.ExpiresMs is { } expires ? Py.FileTimeFromUnixMs(expires) : null, Py.FileTimeFromUnixMs(now()), ct);
        if (change is null)
            return;

        afterCommit(_ =>
        {
            var eventId = new PyLong(change.EventId);
            var ownerId = new PyLong(change.CorporationId);
            var title = new PyStr(CalendarStore.PosFuelEventTitle);
            var kind = new PyInt(CalendarStore.PosFuelAutoEventType);
            foreach (var member in characterSessions.OfCorporation(change.CorporationId))
            {
                if (change.OldDateTime is { } oldDate)
                    member.SendNotification("OnRemoveCalendarEvent", "clientID", eventId, new PyLong(oldDate), PyBool.False);
                if (change.NewDateTime is { } newDate)
                    member.SendNotification("OnNewCalendarEvent", "clientID", eventId, ownerId, new PyLong(newDate),
                        PyNone.Instance, title, new PyInt(0), kind, PyBool.False);
            }
            return Task.CompletedTask;
        });
    }
}
