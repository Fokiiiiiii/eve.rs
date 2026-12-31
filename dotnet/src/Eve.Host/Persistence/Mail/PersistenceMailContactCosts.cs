using System.Globalization;
using System.Text.Json.Nodes;
using Eve.GameStore;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Persistence.Mail;

internal sealed class PersistenceMailContactCosts(
    NpgsqlDataSource source,
    PersistenceStore store,
    OwnerSession owner,
    GameStoreCache cache,
    CalendarCspaBilling billing,
    Func<long> nowUnixMs)
{
    private const int ContactCostReferenceType = 35;

    public async Task<IReadOnlyList<(long RecipientId, int Cost)>> CheckAsync(MailSendRequest request, CancellationToken token)
    {
        var rules = billing.RulesForSender(request.SenderCharacterId, token);
        var charges = new List<(long RecipientId, int Cost)>();
        foreach (var recipient in request.CharacterRecipientIds.Where(id => id != request.SenderCharacterId).Distinct().Order())
        {
            var rule = await rules(recipient);
            if (rule == CalendarCspaRecipientRule.Exempt)
                continue;
            if (rule == CalendarCspaRecipientRule.Blocked || await billing.ReadContactCostAsync(recipient, token) is not { } cost)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("A recipient blocks mail from your character.")));
            if (cost > 0)
                charges.Add((recipient, cost));
        }

        var total = charges.Sum(charge => (long)charge.Cost);
        if (total > 0 && (request.ApprovedContactCost is not { } approved || approved < total))
            throw MachoErrors.ThrowUserError("ContactCostNotApproved",
                ("totalCost", new PyLong(total)), ("totalCostISK", new PyStr(total.ToString("N2", CultureInfo.InvariantCulture) + " ISK")));
        return charges;
    }

    public async Task CommitAsync(MailSendRequest request, long messageId, JsonObject message, JsonObject mail,
        IReadOnlyDictionary<(long CharacterId, long MessageId), JsonObject> statuses,
        IReadOnlyList<(long RecipientId, int Cost)> charges, CancellationToken token)
    {
        var wallets = billing.Wallets ?? throw new InvalidOperationException("Paid mail requires the wallet transaction provider.");
        await cache.FlushTableAndWaitAsync("mail", token);
        owner.AssertHealthy();

        var savedMailboxes = new JsonObject();
        var meta = mail["_meta"]?.DeepClone() as JsonObject ?? new JsonObject();
        meta["nextMessageID"] = checked(messageId + 1);
        var fields = new Dictionary<string, JsonNode>
        {
            ["/_meta/nextMessageID"] = JsonValue.Create(checked(messageId + 1)),
            [FormattableString.Invariant($"/messages/{messageId}")] = message,
        };
        foreach (var rows in statuses.GroupBy(pair => pair.Key.CharacterId))
        {
            var character = rows.Key.ToString(CultureInfo.InvariantCulture);
            var box = (mail["mailboxes"] as JsonObject)?[character]?.DeepClone() as JsonObject ?? new JsonObject();
            if (box["statuses"] is not JsonObject mailboxStatuses)
                box["statuses"] = mailboxStatuses = new JsonObject();
            foreach (var (key, status) in rows)
            {
                var id = key.MessageId.ToString(CultureInfo.InvariantCulture);
                mailboxStatuses[id] = status.DeepClone();
                fields[$"/mailboxes/{character}/statuses/{id}"] = status;
            }
            savedMailboxes[character] = box;
        }

        var changed = new JsonObject
        {
            ["_meta"] = meta,
            ["messages"] = new JsonObject { [messageId.ToString(CultureInfo.InvariantCulture)] = message.DeepClone() },
            ["mailboxes"] = savedMailboxes,
        };
        var upserts = RowCodec.EnumerateRows("mail", changed)
            .Where(row => row.Key is not ("messages" or "mailboxes"))
            .Select(row => new RowUpsert(row.Key, row.Value!.ToJsonString()));

        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var balance = 0m;
        var debited = 0m;
        try
        {
            foreach (var (recipient, cost) in charges)
            {
                var key = FormattableString.Invariant($"mail-cspa:{request.SenderCharacterId}:{request.ContactCostRequestId ?? messageId.ToString(CultureInfo.InvariantCulture)}:{recipient}");
                var receipt = await wallets.AdjustWithReceiptAsync(connection, transaction, request.SenderCharacterId, -cost, 0,
                    ContactCostReferenceType, string.Empty, nowUnixMs(), key, token, referenceId: recipient);
                if (receipt.Replayed)
                    throw new InvalidOperationException("The mail contact-cost operation has already settled.");
                balance = receipt.Balance;
                debited += cost;
            }
        }
        catch (Exception error) when (error is InsufficientFundsException or WalletNotFoundException)
        {
            var originalBalance = debited + ((error as InsufficientFundsException)?.AvailableBalance ?? 0m);
            throw MachoErrors.ThrowUserError("NotEnoughMoney",
                ("amount", Py.Number(charges.Sum(charge => (double)charge.Cost))),
                ("balance", Py.Number((double)originalBalance)));
        }

        await store.ApplyChangesAsync(connection, transaction, "mail", upserts, [], owner.Fence, token);
        await transaction.CommitAsync(token);
        cache.WriteObjectFields("mail", fields);
        wallets.AnnounceCommitted(new WalletBalanceChange(request.SenderCharacterId, 1000, balance));
    }
}
