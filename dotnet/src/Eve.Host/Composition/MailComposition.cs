using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

public static class MailOrganizationAuthorization
{
    public const int MaxExpandedMailRecipients = 5_000;
    internal const int AllianceLabel = 8;

    public static bool TryAddRecipient(
        List<long> recipientIds,
        Dictionary<long, int> recipientLabelMasks,
        long characterId,
        int labelMask,
        int maximum = MaxExpandedMailRecipients)
    {
        if (characterId <= 0)
            return true;
        if (recipientLabelMasks.TryGetValue(characterId, out var prior))
        {
            recipientLabelMasks[characterId] = prior | labelMask;
            return true;
        }
        if (labelMask != AllianceLabel && (maximum <= 0 || recipientIds.Count >= maximum))
            return false;
        recipientIds.Add(characterId);
        recipientLabelMasks.Add(characterId, labelMask);
        return true;
    }

    public static bool CanSendOrganizationMail(
        long recipientId,
        Eve.Corporations.Corporation senderCorporation,
        long? currentCorpRoleMask)
    {
        if (recipientId <= 0 || senderCorporation.IsNpc || senderCorporation.Deleted ||
            currentCorpRoleMask is null)
            return false;
        if (recipientId == senderCorporation.Id)
            return true;
        return senderCorporation.AllianceId == recipientId &&
            (currentCorpRoleMask.Value & Eve.Corporations.CorporationRoles.ChatManager) ==
                Eve.Corporations.CorporationRoles.ChatManager;
    }
}

internal sealed partial class CharacterServicesComposition
{
    async Task<PersistenceMailSendRecipients?> ResolveMailSendRecipientsAsync(
        Eve.Services.Core.MailSendRequest request,
        Eve.Services.ClientSession session,
        CancellationToken cancellationToken)
    {
        if (request.SenderCharacterId == Eve.Services.Core.GmChatPokeMailRequest.SystemSenderId &&
            !request.SaveSenderCopy && Eve.Services.GameMasterRoles.Has(session, Eve.Services.GameMasterRoles.Gml))
        {
            if (request.CharacterRecipientIds.Count != 1 || request.MailingListId is not null ||
                request.CorporationOrAllianceRecipientIds is { Count: > 0 } ||
                request.ReplyToMessageId is not null || request.ForwardedFromMessageId is not null ||
                request.Title != "GM chat request")
                return null;

            var recipientId = request.CharacterRecipientIds[0];
            if (recipientId <= 0 || await characters.GetAsync(recipientId, cancellationToken) is null)
                return null;
            return new PersistenceMailSendRecipients(
                [recipientId], Eve.Services.Core.GmChatPokeMailRequest.SystemSenderName, 2,
                new Dictionary<long, int> { [recipientId] = 1 });
        }

        var recipientIds = new List<long>();
        var recipientLabelMasks = new Dictionary<long, int>();
        void AddRecipient(long characterId, int labelMask)
        {
            if (!MailOrganizationAuthorization.TryAddRecipient(
                    recipientIds, recipientLabelMasks, characterId, labelMask))
                throw Eve.Services.MachoErrors.ThrowUserError("MAIL_RECIPIENT_LIMIT_EXCEEDED");
        }

        if (request.MailingListWelcomeBroadcast)
        {
            if (request.MailingListId is not { } broadcastListId ||
                request.MailingListWelcomeRecipientId is not null ||
                request.SenderCharacterId <= 0 || session.CharacterId != request.SenderCharacterId ||
                request.CharacterRecipientIds.Count != 0 || request.CorporationOrAllianceRecipientIds is { Count: > 0 } ||
                request.SaveSenderCopy || request.ReplyToMessageId is not null || request.ForwardedFromMessageId is not null)
                return null;

            var list = mailCache.Read("mail", $"/mailingLists/{broadcastListId}").Data as JsonObject;
            var welcome = list?["welcomeMail"] as JsonObject;
            var members = list?["members"] as JsonObject;
            if (list is null || MailingListDeleted(list) || !MailingListCanManage(list, request.SenderCharacterId) ||
                members is null ||
                !string.Equals(MailingListJsonText(welcome?["title"]), request.Title, StringComparison.Ordinal) ||
                !string.Equals(MailingListJsonText(welcome?["body"]), request.Body, StringComparison.Ordinal))
                return null;

            foreach (var characterId in await ResolveMailingListMembersAsync(members, 0, characters.GetManyAsync, cancellationToken))
                AddRecipient(characterId, 0);

            return recipientIds.Count == 0
                ? null
                : new PersistenceMailSendRecipients(
                    recipientIds, MailingListJsonText(list["displayName"]), 0, recipientLabelMasks);
        }

        if (request.MailingListWelcomeRecipientId is { } welcomeRecipientId)
        {
            if (request.MailingListId is not { } welcomeListId ||
                request.SenderCharacterId != welcomeRecipientId || session.CharacterId != welcomeRecipientId ||
                request.CharacterRecipientIds.Count != 0 || request.CorporationOrAllianceRecipientIds is { Count: > 0 } ||
                request.SaveSenderCopy || request.ReplyToMessageId is not null || request.ForwardedFromMessageId is not null)
                return null;

            var list = mailCache.Read("mail", $"/mailingLists/{welcomeListId}").Data as JsonObject;
            var welcome = list?["welcomeMail"] as JsonObject;
            var memberKey = welcomeRecipientId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (list is null ||
                list["deleted"] is JsonValue deleted && deleted.TryGetValue<bool>(out var isDeleted) && isDeleted ||
                (list["members"] as JsonObject)?.ContainsKey(memberKey) != true ||
                !string.Equals(MailingListJsonText(welcome?["title"]), request.Title, StringComparison.Ordinal) ||
                !string.Equals(MailingListJsonText(welcome?["body"]), request.Body, StringComparison.Ordinal))
                return null;

            return new PersistenceMailSendRecipients(
                [welcomeRecipientId], MailingListJsonText(list["displayName"]), 0,
                new Dictionary<long, int> { [welcomeRecipientId] = 0 });
        }

        if (request.SenderCharacterId <= 0 || session.CharacterId != request.SenderCharacterId)
            return null;
        var sender = await characters.GetAsync(request.SenderCharacterId, cancellationToken);
        if (sender is null)
            return null;

        if (request.CorporationOrAllianceRecipientIds is { Count: > 0 } requestedOrganizationIds)
        {
            var senderMembership = await corporations.MemberAsync(request.SenderCharacterId, cancellationToken);
            if (senderMembership is null)
                return null;
            var senderCorporation = await corporations.GetAsync(senderMembership.CorporationId, cancellationToken);
            if (senderCorporation is null)
                return null;
            var currentCorpRoleMask = await corporations.MemberCorpRolesAsync(
                senderCorporation.Id, request.SenderCharacterId, cancellationToken);
            if (currentCorpRoleMask is null ||
                requestedOrganizationIds.Distinct().Any(recipientId =>
                    !MailOrganizationAuthorization.CanSendOrganizationMail(recipientId, senderCorporation, currentCorpRoleMask.Value)))
                return null;
        }

        var senderLabelMask = 2;
        var direct = request.CharacterRecipientIds.Distinct().ToArray();
        if (direct.Any(id => id <= 0) || (await characters.GetManyAsync(direct, cancellationToken)).Count != direct.Length)
            return null;
        foreach (var characterId in direct)
        {
            AddRecipient(characterId, 1);
            if (characterId == request.SenderCharacterId)
                senderLabelMask |= 1;
        }

        if (request.MailingListId is { } mailingListId)
        {
            var listKey = mailingListId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var list = mailCache.Read("mail", $"/mailingLists/{listKey}").Data as JsonObject;
            if (list is null || (list["deleted"] is JsonValue deleted && deleted.TryGetValue<bool>(out var isDeleted) && isDeleted))
                return null;
            var members = list["members"] as JsonObject;
            var ownerId = long.TryParse(list["ownerID"]?.ToString(),
                System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedOwner)
                ? parsedOwner : 0;
            var senderRole = 0d;
            if (members?[request.SenderCharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is { } storedRole)
                double.TryParse(storedRole.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out senderRole);
            if (ownerId != request.SenderCharacterId && Math.Truncate(senderRole) <= 0)
                return null;
            foreach (var characterId in await ResolveMailingListMembersAsync(members, ownerId, characters.GetManyAsync, cancellationToken))
                AddRecipient(characterId, 0);
        }

        if (request.CorporationOrAllianceRecipientIds is { Count: > 0 } organizationIds)
        {
            foreach (var organizationId in organizationIds.Distinct())
            {
                if (organizationId <= 0)
                    return null;
                if (await corporations.AllianceAsync(organizationId, cancellationToken) is not null)
                {
                    senderLabelMask |= MailOrganizationAuthorization.AllianceLabel;
                    foreach (var memberId in await corporations.AllianceCharacterIdsAsync(organizationId, cancellationToken))
                        AddRecipient(memberId, MailOrganizationAuthorization.AllianceLabel);
                }
                else if (await corporations.GetAsync(organizationId, cancellationToken) is not null)
                {
                    senderLabelMask |= 4;
                    foreach (var member in await corporations.MembersAsync(organizationId, cancellationToken))
                        AddRecipient(member.CharacterId, 4);
                }
                else
                    return null;
            }
        }

        return recipientIds.Count == 0
            ? null
            : new PersistenceMailSendRecipients(recipientIds, sender.Name, senderLabelMask, recipientLabelMasks);
    }

    internal static async Task<IReadOnlyList<long>> ResolveMailingListMembersAsync(
        JsonObject? members,
        long ownerId,
        Func<IEnumerable<long>, CancellationToken, Task<IReadOnlyList<Character>>> readCharactersAsync,
        CancellationToken cancellationToken)
    {
        var candidates = new List<long>();
        if (members is not null)
            foreach (var (key, _) in members)
                if (long.TryParse(key, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var characterId) && characterId > 0)
                    candidates.Add(characterId);
        if (ownerId > 0)
            candidates.Add(ownerId);

        var ids = candidates.Distinct().ToArray();
        if (ids.Length == 0)
            return [];
        var existing = (await readCharactersAsync(ids, cancellationToken)).Select(character => character.Id).ToHashSet();
        return ids.Where(existing.Contains).ToArray();
    }

    int ReadUnreadMailCount(long characterId)
    {
        var mailState = mailCache.Read("mail", null).Data as JsonObject;
        var messages = mailState?["messages"] as JsonObject;
        var statuses = (mailState?["mailboxes"] as JsonObject)?[
            characterId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is JsonObject mailbox
            ? mailbox["statuses"] as JsonObject
            : null;
        if (messages is null || statuses is null)
            return 0;

        var unread = 0;
        const long readMask = 1;
        const long trashedMask = 8;
        foreach (var (messageId, statusNode) in statuses)
        {
            if (!messages.ContainsKey(messageId) || statusNode is not JsonObject status)
                continue;
            var statusMask = long.TryParse(status["statusMask"]?.ToString(),
                System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture,
                out var parsedMask) ? parsedMask : 0;
            if ((statusMask & readMask) == 0 && (statusMask & trashedMask) == 0)
                unread++;
        }
        return unread;
    }

    async Task SendNewCharacterWelcomeMailAsync(long characterId, CancellationToken cancellationToken)
    {
        try
        {
            var character = await characters.GetAsync(characterId, cancellationToken);
            var corporation = character is null
                ? null
                : await corporations.GetAsync(character.CorporationId, cancellationToken);
            if (character is null || corporation is null ||
                await mailSendWriter.SendWelcomeMailAsync(
                    corporation.Id, corporation.Name, character.Id, character.Name, cancellationToken) is not > 0)
                throw new InvalidOperationException("The new character or starter corporation is unavailable.");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"[CharacterCreation] Welcome mail failed for character {characterId}: {error.Message}");
        }
    }

    private async Task MailSend()
    {
        calendarAudience = new PersistenceCalendarAudienceReader(
            async (corporationId, ct) =>
                (await corporations.MembersAsync(corporationId, ct)).Select(member => member.CharacterId).ToArray(),
            async (allianceId, ct) =>
                (await corporations.AllianceMembersAsync(allianceId, ct)).Select(member => member.CorporationId).ToArray(),
            corporations.AllianceMembersByCharacterIdsAsync);

        await mailStore.InitializeNotificationIdsAsync(
            () => Eve.Host.Persistence.Mail.PersistenceTransactionMailbox.MaximumNotificationId(mailCache), CancellationToken.None);
        mailSendWriter = new PersistenceMailSendHostAdapter(
            table => mailCache.Read(table, null).Data as JsonObject ?? new JsonObject(),
            (table, path, data) => mailCache.Write(table, path, data),
            (table, cancellationToken) => mailCache.FlushTableAndWaitAsync(table, cancellationToken),
            (table, cancellationToken) => mailStore.LoadTableAsync(table, createIfMissing: false, cancellationToken),
            ResolveMailSendRecipientsAsync,
            now,
            (characterId, args) => characterSessions.Of(characterId)?.SendNotification("OnNotificationReceived", "clientID", args),
            mailStore.NextNotificationIdAsync,
            (characterId, args, requestingSession) =>
            {
                var recipientSession = characterSessions.Of(characterId);
                if (recipientSession is null)
                    return;
                if (ReferenceEquals(recipientSession, requestingSession))
                    requestingSession.AfterResponse(() =>
                        requestingSession.SendNotification("OnMailSent", "clientID", args));
                else
                    recipientSession.SendNotification("OnMailSent", "clientID", args);
            }, mailCache.WriteObjectFields,
            (characterId, args) => characterSessions.Of(characterId)?.SendNotification("OnMailSent", "clientID", args))
        {
            ContactCosts = new Eve.Host.Persistence.Mail.PersistenceMailContactCosts(source, mailStore, mailStoreOwner, mailCache,
                new Eve.Services.Core.CalendarCspaBilling(ReadContactCostAsync, (senderId, token) =>
                    CalendarRulesForSender(senderId, token, charMgrReadModel.ReadAsync,
                        async (id, ct) => (await characters.GetAsync(id, ct))?.CorporationId ?? 0), economyWallets), now),
        };
        await mailSendWriter.InitializeMailIdsAsync(CancellationToken.None);
        SubscribeMoonOwnerNotifications();
        CrimewatchKillRightEvents.Subscribe(foundations.Events, notificationMailbox!, characterSessions);
        await mailStore.EnsureWarKillmailIndexAsync();
        SubscribeShipKillmailNotifications();
        if (allianceMaintenanceBillWorker is { } maintenanceWorker)
        {
            maintenanceWorker.BillNotificationWriter = mailSendWriter.WriteAllianceMaintenanceBillNotificationAsync;
            await maintenanceWorker.ReconcileAsync();
        }
    }


    private Eve.Host.Persistence.Mail.PersistenceTransactionMailbox? notificationMailbox;

    private void SubscribeShipKillmailNotifications()
    {
        var mailbox = notificationMailbox ?? throw new InvalidOperationException("The notification mailbox is not composed.");
        mapKills.Load(mailCache.Read("killmails").Data!.AsObject(), now());
        var killMarks = new Eve.Host.Persistence.Killmails.PersistenceShipKillMarks(mailStore, mailStoreOwner, items, now);
        items.ResetShipKillMarksAsync = killMarks.ResetAsync;
        new Eve.Host.Persistence.Killmails.PersistenceShipKillmailRecorder(
            mailStore, mailStoreOwner, mailCache, mailbox, characters, killMarks, crimewatchStore, foundations.Relations,
            ReadBasePricesAsync, securityStatusOf,
            playerBountyKills ?? throw new InvalidOperationException("Player bounty kills are not composed."),
            FleetSharersAsync, SchedulePlayerBountyPayoutAsync,
            (id, row) => mapKills.Record(id, MapKill.From(row), now()),
            (characterId, method, idType, args) =>
                characterSessions.Of(characterId)?.SendNotification(method, idType, args),
            (shipId, count) => spaceSessions?.DisplayKillMarks(shipId, count))
            .Subscribe(foundations.Events);
    }

    private void SubscribeMoonOwnerNotifications()
    {
        var mailbox = new Eve.Host.Persistence.Mail.PersistenceTransactionMailbox(
            source, mailStore, mailCache, mailStoreOwner, mailSendWriter.MutationGate, now,
            (characterId, args) => characterSessions.Of(characterId)?.SendNotification("OnNotificationReceived", "clientID", args));
        notificationMailbox = mailbox;
        new CorporationInboxNotifications(corporations, mailbox).Subscribe(foundations.Events);
        SubscribeFriendlyFireInbox();
        foundations.Events.Subscribe("standing.npc.inbox", ["relation.standing.changed"], async (context, token) =>
        {
            var change = context.Event.Payload<Eve.Relations.RelationChange>()!;
            if (change.NewValue is not { } next || next == (change.OldValue ?? 0d) ||
                await characters.GetAsync(change.Object, token) is not { IsDeleted: false })
                return;
            var owner = change.Subject;
            if (!agentMissionAgentById.ContainsKey(owner) &&
                (owner > int.MaxValue || dogma.FactionName((int)owner) is not { Length: > 0 }) &&
                await corporations.GetAsync(owner, token) is not { IsNpc: true })
                return;

            var amount = StandingSetNotification.RawChange(change.OldValue ?? 0d, next);
            var data = new JsonArray(new JsonArray(owner, change.Object, amount, -10, 10));
            await mailbox.WriteStandingNotificationAsync(owner, change.Object, data, context, token);
        });
        new Eve.Host.Persistence.Billing.CharacterBillNotifications(mailbox).Subscribe(foundations.Events);
        new Eve.Host.Persistence.Mail.CharacterBiomassMailNotifications(characters, corporations, mailSendWriter)
            .Subscribe(foundations.Events);
        new Eve.Host.Persistence.Structures.MoonOwnerNotifications(
            source, structureStore, moonExtractionStore, characters, mailbox).Subscribe(foundations.Events);
        new Eve.Host.Persistence.Structures.ReinforcementChangedNotifications(characters, mailbox)
            .Subscribe(foundations.Events);
        new Eve.Host.Persistence.Structures.StructureLifecycleNotifications(characters, corporations, dogma, mailbox)
            .Subscribe(foundations.Events);
        Eve.Host.Persistence.Structures.StructureLifecycleNotifications.SubscribeAbandonmentWarnings(
            foundations.Events, items, characters, mailbox);
        new Eve.Host.Persistence.Structures.StructureAttackNotifications(characters,
            async (id, token) => (await corporations.GetAsync(id, token))?.Name,
            async (id, token) => (await corporations.AllianceAsync(id, token))?.Name,
            mailbox).Subscribe(foundations.Events);
        var sovereigntyNotifications = new Eve.Host.Persistence.Sovereignty.EntosisOwnerNotifications(
            async (allianceId, ct) => (await corporations.AllianceMembersAsync(allianceId, ct)).Select(member => member.CorporationId).ToArray(),
            characters, mailbox);
        sovereigntyNotifications.Subscribe(foundations.Events);
        sovereigntyNotifications.SubscribeSelfDestruct(foundations.Events);
        sovClaimNotifications = new Eve.Host.Persistence.Sovereignty.SovereigntyClaimNotifications(
            async (allianceId, ct) => (await corporations.AllianceMembersAsync(allianceId, ct)).Select(member => member.CorporationId).ToArray(),
            characters, mailbox);
        sovClaimNotifications.Subscribe(foundations.Events);
        new Eve.Host.Persistence.Structures.StructureFuelOwnerNotifications(structureStore, characters, characterSessions, dogma,
            Eve.Host.Persistence.Structures.StructureFuelOwnerNotifications.ToMailbox(mailbox))
            .Subscribe(foundations.Events);
    }

}
