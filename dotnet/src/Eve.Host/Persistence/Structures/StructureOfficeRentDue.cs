using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Corporations;
using Eve.Events;
using Eve.Host.Persistence.Mail;
using static Eve.Host.Persistence.Billing.CharacterBillNotifications;
using Eve.Scheduler;
using Eve.Structures;
using Eve.Services;
using Eve.Services.Corporations;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host;

/// <summary>

/// renews the office; an unpaid one (auto-pay off, or short of funds) gives the office up: the corporation's items at the structure go to asset safety and the office

/// does: its items go to the Impounded location and the office ends. The corporation hears of the due rent and of the eviction by a notification (type 10, group

/// </summary>
internal sealed class StructureOfficeRentDue(
    NpgsqlDataSource source,
    CorporationOfficeStore offices,
    WalletTransactions wallets,
    DurableScheduler scheduler,
    EventBus events,
    IStructureOffices structures,
    Eve.Inventory.PgItemStore items,
    PgCharacterStore characters,
    PersistenceTransactionMailbox mailbox,
    CharacterSessions? characterSessions = null)
{
    public const string JobKind = "office.rent_due";
    internal const string RentUnpaidTopic = "office.rent_unpaid";
    internal const string StationOfficeExpiredTopic = "office.station_lease_expired";
    private const int RentalBillTypeId = 2;
    private const int BillNotificationTypeId = 10;
    private const int BillsNotificationGroupId = 2;
    private const long RetryMs = 60L * 60 * 1000;

    private sealed record Payload(long OfficeId);

    public void Register() => scheduler.Register(JobKind, async (job, token) =>
    {
        var officeId = job.Payload<Payload>()!.OfficeId;
        try
        {
            await RunAsync(officeId, token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // the last attempt must not end the office's only job: the rent and the eviction are tried again later
            Console.Error.WriteLine($"eve-host: office rent of office {officeId} failed and is tried again: {error.Message}");
            await ScheduleAsync(officeId, scheduler.Now + RetryMs, token);
        }
    });

    /// <summary>One run for an office: waits for the open bill's due time, pays it by auto-pay, or gives the office up.</summary>
    public async Task RunAsync(long officeId, CancellationToken cancellationToken)
    {
        await using var read = await source.OpenConnectionAsync(cancellationToken);
        if (await offices.OpenBillForOfficeAsync(read, null, officeId, forUpdate: false, cancellationToken) is not { } bill || bill.CreditorId is null)
            return;
        var now = scheduler.Now;
        // a destroyed or unanchored structure is given up at once: nothing is paid for it, and its due time does not wait
        var gone = (await structures.ReadAsync(bill.StationId, cancellationToken))?.Gone == true;
        if (!gone && bill.DueAtMs > now)
        {
            await ScheduleAsync(officeId, bill.DueAtMs, cancellationToken);
            return;
        }
        if (!gone && await TryAutoPayAsync(bill, now, cancellationToken))
        {
            // the paid bill renewed the office: the job waits for the next bill's due time
            await RescheduleAsync(officeId, cancellationToken);
            if (characterSessions is { } sessions)
                CorporationOfficeNotifications.BillReceived(sessions, bill.CorporationId);
            return;
        }
        await GiveUpAsync(officeId, now, cancellationToken);
    }

    /// <summary>The corporation's auto-pay for rental bills: the bill is paid from its division when the setting is on and the funds are there.</summary>
    private async Task<bool> TryAutoPayAsync(CorporationOfficeRentBill bill, long now, CancellationToken cancellationToken)
    {
        var settings = (await offices.AutomaticPaySettingsAsync([bill.CorporationId], cancellationToken))[bill.CorporationId];
        if (!settings.EnabledBillTypes.TryGetValue(RentalBillTypeId, out var enabled) || !enabled) return false;
        try
        {
            var changes = new List<WalletBalanceChange>();
            var paid = await offices.PayBillAsync(bill.BillId, bill.CorporationId, bill.CorporationId, now,
                async (connection, transaction, open) =>
                {
                    changes.AddRange(await OfficeRentSettlement.SettleAsync(wallets, connection, transaction, open,
                        new WalletAccount(bill.CorporationId, settings.DivisionId), open.CreditorId!.Value, now, cancellationToken));
                },
                cancellationToken);
            if (paid)
            {
                foreach (var change in changes)
                    wallets.AnnounceCommitted(change);
            }
            return paid;
        }
        catch (InsufficientFundsException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gives an office up for an unpaid bill: the items go to asset safety and the office ends in one transaction. A bill that was paid or given up meanwhile is
    /// left alone; a refused asset safety wrap is tried again in an hour.
    /// </summary>
    private async Task GiveUpAsync(long officeId, long now, CancellationToken cancellationToken)
    {
        await using var read = await source.OpenConnectionAsync(cancellationToken);
        if (await offices.OpenBillForOfficeAsync(read, null, officeId, forUpdate: false, cancellationToken) is not { } bill) return;
        var site = await structures.ReadAsync(bill.StationId, cancellationToken);
        if (site is null)
        {
            await ImpoundStationAsync(officeId, now, cancellationToken);
            return;
        }

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var open = await offices.OpenBillForOfficeAsync(connection, transaction, officeId, forUpdate: true, cancellationToken);
        var office = await offices.GetAsync(connection, transaction, bill.CorporationId, bill.StationId, forUpdate: true, cancellationToken);
        if (open is null || office is null || office.OfficeId != officeId) return;
        var evicted = false;
        var cancelledBill = false;
        if (!site.Gone && open.DueAtMs > now)
        {
            await structures.ScheduleRentDueAsync(connection, transaction, officeId, open.DueAtMs, cancellationToken);
        }
        else if (await structures.MoveOfficeToSafetyAsync(connection, transaction, site, bill.CorporationId, cancellationToken))
        {
            cancelledBill = await offices.UnrentAsync(connection, transaction, office, now, cancellationToken);
            await events.PublishInTransactionAsync(connection, transaction, RentUnpaidTopic, open,
                $"office:{officeId}", cancellationToken);
            evicted = true;
        }
        else
        {
            await structures.ScheduleRentDueAsync(connection, transaction, officeId, now + RetryMs, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (evicted && characterSessions is { } sessions)
        {
            CorporationOfficeNotifications.RentalChanged(sessions, bill.CorporationId, bill.StationId, office.OfficeFolderId);
            if (cancelledBill)
                CorporationOfficeNotifications.BillReceived(sessions, bill.CorporationId);
        }
    }

    /// <summary>
    /// An unpaid station office is impounded at its due time (EVE.js impoundStationOfficeForUnpaidBill): the corporation's hangar items at the station go to the
    /// Impounded location, the folder goes and the office ends with its bills. Released by the release fee (GetItemsFromImpound).
    /// </summary>
    private async Task ImpoundStationAsync(long officeId, long now, CancellationToken cancellationToken)
    {
        await using var read = await source.OpenConnectionAsync(cancellationToken);
        if (await offices.OpenBillForOfficeAsync(read, null, officeId, forUpdate: false, cancellationToken) is not { } bill) return;

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await offices.LockStationAsync(connection, transaction, bill.StationId, cancellationToken);
        var open = await offices.OpenBillForOfficeAsync(connection, transaction, officeId, forUpdate: true, cancellationToken);
        var office = await offices.GetAsync(connection, transaction, bill.CorporationId, bill.StationId, forUpdate: true, cancellationToken);
        if (open is null || office is null || office.OfficeId != officeId) return;
        if (open.DueAtMs > now)
        {
            await structures.ScheduleRentDueAsync(connection, transaction, officeId, open.DueAtMs, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var impound = await StationOfficeImpound.ImpoundAsync(items, offices, connection, transaction, office, now, cancellationToken);
        await events.PublishInTransactionAsync(connection, transaction, StationOfficeExpiredTopic, open,
            $"office:{officeId}", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (characterSessions is { } sessions)
        {
            CorporationOfficeNotifications.RentalChanged(sessions, bill.CorporationId, bill.StationId, office.OfficeFolderId);
            if (impound.CancelledBill)
                CorporationOfficeNotifications.BillReceived(sessions, bill.CorporationId);
        }
    }

    internal static JsonObject BillData(CorporationOfficeRentBill bill, long creditor) => new()
    {
        ["officeID"] = bill.OfficeId,
        ["stationID"] = bill.StationId,
        ["billID"] = bill.BillId,
        ["billTypeID"] = RentalBillTypeId,
        ["creditorID"] = creditor,
        ["debtorID"] = bill.CorporationId,
        ["amount"] = (double)bill.AmountIsk,
        ["interest"] = 0,
        ["externalID"] = CorporationOfficeNotifications.OfficeTypeId,
        ["externalID2"] = bill.StationId,
        ["dueDate"] = FiletimeLong(Py.FileTimeFromUnixMs(bill.DueAtMs)),
        ["dueDateTime"] = FiletimeLong(Py.FileTimeFromUnixMs(bill.DueAtMs)),
    };

    /// <summary>
    /// Delivers the committed eviction notice to the corporation's members. The mailbox writes and subscriber cursor share a transaction.
    /// </summary>
    private async Task NotifyAsync(CorporationOfficeRentBill bill, EventContext context, CancellationToken cancellationToken)
    {
        var recipients = (await characters.ForCorporationAsync(bill.CorporationId, cancellationToken))
            .Select(character => character.Id)
            .Distinct()
            .ToArray();
        if (recipients.Length == 0 || bill.CreditorId is not { } creditor) return;
        foreach (var (outcome, text) in new[] { ("rent-due", "unpaid"), ("evicted", "evicted") })
        {
            var data = BillData(bill, creditor);
            data["outcome"] = text;
            await mailbox.WriteNotificationsAsync(creditor, BillNotificationTypeId, BillsNotificationGroupId, recipients,
                $"office-rent:{bill.OfficeId}:{outcome}:{bill.BillId}", data, cancellationToken, context);
        }
    }

    /// <summary>

    /// office up (its corporation's items go to asset safety, its bills are cancelled). The job runs right after the commit.
    /// </summary>
    public void SubscribeClosures()
    {
        events.Subscribe("office.rent-unpaid-notices", [RentUnpaidTopic], (context, token) =>
            NotifyAsync(context.Event.Payload<CorporationOfficeRentBill>()!, context, token), StartAt.Beginning);

        events.Subscribe("office.station-lease-expiration-inbox", [StationOfficeExpiredTopic], async (context, token) =>
        {
            var bill = context.Event.Payload<CorporationOfficeRentBill>()!;
            if (bill.CreditorId is not { } creditor) return;
            var recipients = (await characters.ForCorporationAsync(bill.CorporationId, token)).Select(member => member.Id);
            await mailbox.WriteNotificationsAsync(creditor, 50, 3, recipients, $"office-lease-expired:{bill.BillId}",
                new JsonObject
                {
                    ["typeID"] = 26, // Office rental, distinct from the office folder inventory type.
                    ["stationID"] = bill.StationId,
                    ["corpID"] = bill.CorporationId,
                    ["errorText"] = "",
                }, token, context);
        });

        events.Subscribe("office.structure_gone", [StructureTimers.StateChangedTopic], async (context, cancellation) =>
        {
            var change = context.Event.Payload<StructureStateChanged>()!;
            if (change.Removal is not ("destroyed" or "unanchored"))
                return;
            foreach (var corporationId in await offices.CorporationsAtStationAsync(change.StructureId, cancellation))
            {
                if (await offices.GetAsync(context.Connection, context.Transaction, corporationId, change.StructureId, forUpdate: false, cancellation) is { } office)
                    await structures.ScheduleRentDueAsync(context.Connection, context.Transaction, office.OfficeId, scheduler.Now, cancellation);
            }
        });
    }

    /// <summary>


    /// structure) is left alone. A second run changes nothing.
    /// </summary>
    public async Task CreditStationBillsAsync(Func<long, long?> stationOwnerOf, CancellationToken cancellationToken = default)
    {
        foreach (var stationId in await offices.StationsWithoutCreditorAsync(cancellationToken))
        {
            if (stationOwnerOf(stationId) is not { } owner || owner <= 0) continue;
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            foreach (var bill in await offices.CreditStationBillsAsync(connection, transaction, stationId, owner, cancellationToken))
            {
                await structures.ScheduleRentDueAsync(connection, transaction, bill.OfficeId, bill.DueAtMs, cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <summary>Gives every office with an overdue bill its job back, for one that ended after its last failed attempt.</summary>
    public async Task EnsureOverdueAsync(CancellationToken cancellationToken = default)
    {
        var now = scheduler.Now;
        var overdue = await offices.OverdueOfficesAsync(now, cancellationToken);
        await scheduler.EnsureScheduledAsync(JobKind,
            overdue.Select(officeId => ("office:" + officeId, now, new Payload(officeId))).ToArray(), cancellationToken);
    }

    private async Task RescheduleAsync(long officeId, CancellationToken cancellationToken)
    {
        await using var read = await source.OpenConnectionAsync(cancellationToken);
        if (await offices.OpenBillForOfficeAsync(read, null, officeId, forUpdate: false, cancellationToken) is { } open)
            await ScheduleAsync(officeId, open.DueAtMs, cancellationToken);
    }

    private async Task ScheduleAsync(long officeId, long dueAtMs, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await structures.ScheduleRentDueAsync(connection, transaction, officeId, dueAtMs, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
