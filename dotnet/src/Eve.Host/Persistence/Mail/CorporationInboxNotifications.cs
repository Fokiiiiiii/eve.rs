using System.Text.Json.Nodes;
using Eve.Corporations;
using Eve.Events;
using Eve.Host.Persistence.Mail;
using static Eve.Host.Persistence.Billing.CharacterBillNotifications;

namespace Eve.Host;

internal sealed class CorporationInboxNotifications(CorporationStore corporations, PersistenceTransactionMailbox mailbox)
{
    public void Subscribe(EventBus events)
    {
        events.Subscribe("corporation.medal.inbox", [CorporationStore.MedalAwardedTopic], async (context, token) =>
        {
            var award = context.Event.Payload<CorporationStore.MedalAwarded>()!;
            await mailbox.WriteNotificationsAsync(award.IssuerId, 3, 3, [award.CharacterId],
                $"medal:{context.Event.Id}", new JsonObject
                {
                    ["medalID"] = award.MedalId, ["corpID"] = award.CorporationId,
                }, token, context);
        });
        events.Subscribe("corporation.application.inbox", [CorporationStore.ApplicationTopic], ApplicationAsync);
        events.Subscribe("corporation.members.inbox",
            [CorporationStore.TaxChangedTopic, CorporationStore.CeoChangedTopic, CorporationStore.MemberKickedTopic,
             CorporationStore.DividendPaidTopic], MembersAsync);
        events.Subscribe("corporation.bill.inbox", [CorporationStore.BillPaidTopic], BillAsync);
    }

    internal static int ApplicationType(Application application) => application.Status switch
    {
        0 => 16,
        2 => 128,
        3 => 129,
        4 => string.IsNullOrWhiteSpace(application.Response) ? 17 : 142,
        6 => 18,
        7 => 130,
        8 => 139,
        _ => 0,
    };

    private async Task ApplicationAsync(EventContext context, CancellationToken token)
    {
        var change = context.Event.Payload<CorporationStore.ApplicationChange>()!;
        var application = change.Application;
        var type = ApplicationType(application);
        if (type == 0) return;
        var applicant = application.CharacterId;
        var corporation = application.CorporationId;
        var data = new JsonObject { ["corpID"] = corporation, ["charID"] = applicant };
        if (type == 139) data["invokingCharID"] = change.ActorId;
        else data["applicationText"] = application.Text;
        if (type == 142) data["customMessage"] = application.Response;

        var sender = corporation;
        var recipients = new HashSet<long>();
        if (type is 16 or 128 or 129 or 130)
        {
            if (await corporations.GetAsync(corporation, token) is not { Deleted: false, IsNpc: false } corp) return;
            sender = applicant;
            recipients.Add(corp.CeoId);
            var titles = await corporations.TitlesAsync(corporation, token);
            foreach (var member in await corporations.MembersAsync(corporation, token))
                if ((CorporationRoles.Session(corp, member, null, titles).AtAll &
                    (CorporationRoles.PersonnelManager | CorporationRoles.Director)) != 0)
                    recipients.Add(member.CharacterId);
            recipients.Remove(applicant);
        }
        else
            recipients.Add(applicant);
        await mailbox.WriteNotificationsAsync(sender, type, 3, recipients,
            $"application:{application.Id}:{type}", data, token, context);
    }

    private async Task MembersAsync(EventContext context, CancellationToken token)
    {
        long corporation;
        long? excluded;
        int type;
        var data = new JsonObject();
        IReadOnlyList<long> recipients;
        switch (context.Event.Topic)
        {
            case CorporationStore.MemberKickedTopic:
                var kick = context.Event.Payload<CorporationStore.MemberKicked>()!;
                corporation = kick.CorporationId;
                recipients = [kick.CharacterId];
                type = 92;
                break;
            case CorporationStore.DividendPaidTopic:
                var dividend = context.Event.Payload<CorporationStore.DividendPaid>()!;
                corporation = dividend.CorporationId;
                recipients = [dividend.CharacterId];
                type = 23;
                data["amount"] = (double)dividend.Amount;
                data["isMembers"] = dividend.IsMembers;
                break;
            default:
                if (context.Event.Topic == CorporationStore.TaxChangedTopic)
                {
                    var tax = context.Event.Payload<CorporationStore.TaxChange>()!;
                    corporation = tax.CorporationId;
                    excluded = null;
                    type = 19;
                    data["oldTaxRate"] = (double)decimal.Round(tax.Previous * 100, 2, MidpointRounding.AwayFromZero);
                    data["newTaxRate"] = (double)decimal.Round(tax.Current * 100, 2, MidpointRounding.AwayFromZero);
                    if (tax.LoyaltyPoints) data["currencyNameLabel"] = "UI/Journal/JournalWindow/Agents/LoyaltyPoints";
                }
                else
                {
                    var ceo = context.Event.Payload<CorporationStore.CeoChange>()!;
                    corporation = ceo.CorporationId;
                    excluded = ceo.FormerCeoId;
                    type = 22;
                }
                var members = await corporations.ActiveMemberCharacterIdsAsync(context.Connection, context.Transaction, corporation, token);
                recipients = excluded is { } excludedId ? members.Where(id => id != excludedId).ToArray() : members;
                break;
        }
        data["corpID"] = corporation;
        await mailbox.WriteNotificationsAsync(corporation, type, 3, recipients, $"corp:{type}:{context.Event.Id}", data, token, context);
    }

    private async Task BillAsync(EventContext context, CancellationToken token)
    {
        var bill = context.Event.Payload<CorporationBill>()!;
        var recipients = await corporations.AllianceAsync(bill.DebtorId, token) is { Deleted: false }
            ? await corporations.AllianceCharacterIdsAsync(bill.DebtorId, token)
            : await corporations.ActiveMemberCharacterIdsAsync(context.Connection, context.Transaction, bill.DebtorId, token);
        await mailbox.WriteNotificationsAsync(bill.CreditorId, 13, 2, recipients,
            $"bill-paid:{bill.DebtorId}:{bill.BillTypeId}:{bill.BillId}", new JsonObject
            {
                ["billID"] = bill.BillId, ["billTypeID"] = bill.BillTypeId,
                ["amount"] = (double)bill.AmountIsk, ["interest"] = (double)bill.Interest,
                ["creditorID"] = bill.CreditorId, ["debtorID"] = bill.DebtorId,
                ["externalID"] = bill.ExternalId, ["externalID2"] = bill.ExternalId2,
                ["dueDate"] = FiletimeLong(bill.DueFiletime), ["dueDateTime"] = FiletimeLong(bill.DueFiletime),
                ["paidDateTime"] = FiletimeLong(bill.PaidFiletime!.Value), ["paidByOwnerID"] = bill.PaidByOwnerId,
            }, token, context);
    }
}
