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

public sealed class PersistenceMailSendHostAdapter(
    Func<string, JsonObject> readCacheTable,
    Func<string, string?, JsonNode?, Eve.GameStore.WriteResult> write,
    Func<string, CancellationToken, Task<int>> flushTableAsync,
    Func<string, CancellationToken, Task<JsonObject>> readPersistedTableAsync,
    Func<Eve.Services.Core.MailSendRequest, Eve.Services.ClientSession, CancellationToken, Task<PersistenceMailSendRecipients?>> resolveRecipientsAsync,
    Func<long> nowUnixMs,
    Action<long, Eve.Marshal.PyValue[]> sendNotification,
    Func<CancellationToken, Task<long>> nextNotificationIdAsync,
    Action<long, Eve.Marshal.PyValue[], Eve.Services.ClientSession>? sendMailSentNotification = null,
    Action<string, IReadOnlyDictionary<string, JsonNode>>? writeObjectFields = null,
    Action<long, Eve.Marshal.PyValue[]>? sendServerMail = null)
{
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    internal Eve.Host.Persistence.Mail.PersistenceMailContactCosts? ContactCosts { get; init; }



    private static bool IsGmChatPoke(
        Eve.Services.Core.MailSendRequest request,
        Eve.Services.ClientSession session) =>
        request.SenderCharacterId == Eve.Services.Core.GmChatPokeMailRequest.SystemSenderId &&
        Eve.Services.GameMasterRoles.Has(session, Eve.Services.GameMasterRoles.Gml) &&
        !request.SaveSenderCopy && request.CharacterRecipientIds.Count == 1 &&
        request.MailingListId is null &&
        (request.CorporationOrAllianceRecipientIds is null || request.CorporationOrAllianceRecipientIds.Count == 0) &&
        request.ReplyToMessageId is null && request.ForwardedFromMessageId is null &&
        request.Title == "GM chat request" &&
        request.Body.StartsWith("A GM would like to speak with you.<br><br>Requested channel: ", StringComparison.Ordinal);

    public Task<long?> SendGmChatPokeAsync(
        Eve.Services.Core.GmChatPokeMailRequest request,
        Eve.Services.ClientSession session,
        CancellationToken cancellationToken)
    {
        if (request.CharacterId <= 0 || request.SenderCharacterId != Eve.Services.Core.GmChatPokeMailRequest.SystemSenderId ||
            request.SaveSenderCopy || request.Title != "GM chat request" ||
            request.Body != Eve.Services.Core.GmChatPokeMailRequest.BuildBody(request.ChannelName) ||
            !Eve.Services.GameMasterRoles.Has(session, Eve.Services.GameMasterRoles.Gml))
            return Task.FromResult<long?>(null);

        return SendAsync(new Eve.Services.Core.MailSendRequest(
            request.SenderCharacterId, [request.CharacterId], null, null, request.Title, request.Body,
            null, null, request.SaveSenderCopy), session, cancellationToken);
    }

    public Task<long?> SendAsync(
        Eve.Services.Core.MailSendRequest request,
        Eve.Services.ClientSession session,
        CancellationToken cancellationToken) => SendCoreAsync(request, session, cancellationToken, null);

    internal Task<long?> JoinWithWelcomeAsync(long listId, JsonObject joinedList, long memberId, string title, string body,
        ClientSession session, CancellationToken token) =>
        SendCoreAsync(new MailSendRequest(memberId, [], listId, null, title, body, null, null,
            SaveSenderCopy: false, MailingListWelcomeRecipientId: memberId), session, token, joinedList);

    private async Task<long?> SendCoreAsync(MailSendRequest request, ClientSession session,
        CancellationToken cancellationToken, JsonObject? joinedList)
    {
        var gmChatPoke = IsGmChatPoke(request, session);
        if (request.SenderCharacterId <= 0 || session.CharacterId != request.SenderCharacterId && !gmChatPoke)
            return null;

        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var recipients = joinedList is null
                ? await resolveRecipientsAsync(request, session, cancellationToken)
                : new PersistenceMailSendRecipients([request.SenderCharacterId], Text(joinedList["displayName"]), 0,
                    new Dictionary<long, int> { [request.SenderCharacterId] = 0 });
            if (recipients is null)
                return null;

            var mailState = readCacheTable("mail");
            var messages = mailState["messages"] as JsonObject ?? new JsonObject();
            var mailboxes = mailState["mailboxes"] as JsonObject ?? new JsonObject();
            if (request.ContactCostRequestId is { } requestId)
            {
                foreach (var (_, row) in messages)
                    if (row is JsonObject sent && Number(sent["senderID"]) == request.SenderCharacterId &&
                        Text(sent["contactCostRequestID"]) == requestId)
                        return Number(sent["messageID"]);
            }

            var charges = request.CheckContactCost && ContactCosts is { } billing
                ? await billing.CheckAsync(request, cancellationToken)
                : [];
            var messageId = NextMailId(mailState);
            var sentFiletime = DateTimeOffset.FromUnixTimeMilliseconds(nowUnixMs()).UtcDateTime.ToFileTimeUtc();
            var messageKey = Key(messageId);
            var directRecipients = request.CharacterRecipientIds.Distinct().ToArray();
            var corpOrAllianceIds = request.CorporationOrAllianceRecipientIds?.Distinct().ToArray();
            var isAutomatedMail = request.MailingListWelcomeRecipientId is not null || request.MailingListWelcomeBroadcast;
            var mailSenderId = isAutomatedMail && request.MailingListId is { } welcomeListId
                ? welcomeListId : request.SenderCharacterId;
            var message = new JsonObject
            {
                ["messageID"] = messageId,
                ["senderID"] = mailSenderId,
                ["senderName"] = recipients.SenderName,
                ["toCharacterIDs"] = LongArray(directRecipients),
                ["toListID"] = OptionalLong(request.MailingListId),
                ["toCorpOrAllianceID"] = OptionalLong(
                    corpOrAllianceIds is { Length: > 0 } ? corpOrAllianceIds[0] : null),
                ["title"] = request.Title,
                ["subject"] = request.Title,
                ["body"] = request.Body,
                ["sentDate"] = sentFiletime,
                ["replyToMessageID"] = OptionalLong(request.ReplyToMessageId),
                ["forwardedFromMessageID"] = OptionalLong(request.ForwardedFromMessageId),
                ["statusMask"] = isAutomatedMail ? MailStatusMasks.Automated : 0,
                ["labelMask"] = 0,
                ["read"] = false,
                ["trashed"] = false,
                ["replied"] = false,
                ["forwarded"] = false,
            };

            if (request.ContactCostRequestId is { } receipt)
                message["contactCostRequestID"] = receipt;

            var statuses = new Dictionary<(long CharacterId, long MessageId), JsonObject>();
            foreach (var recipientId in recipients.CharacterIds.Distinct().Where(id => joinedList is not null || id != mailSenderId))
            {
                statuses[(recipientId, messageId)] = new JsonObject
                {
                    ["statusMask"] = isAutomatedMail ? MailStatusMasks.Automated : 0,
                    ["labelMask"] = recipients.LabelMasksByCharacterId.GetValueOrDefault(recipientId, 1),
                };
            }

            if (request.SaveSenderCopy)
            {
                var senderDirectlyIncluded = directRecipients.Contains(request.SenderCharacterId);
                var senderRead = !senderDirectlyIncluded &&
                    request.MailingListId is null &&
                    request.CorporationOrAllianceRecipientIds is not { Count: > 0 };
                statuses[(request.SenderCharacterId, messageId)] = new JsonObject
                {
                    ["statusMask"] = senderRead ? 1 : 0,
                    ["labelMask"] = recipients.SenderLabelMask,
                };
            }

            var sourceFlags = new Dictionary<long, long>();
            if (request.ReplyToMessageId is { } replyId && replyId > 0)
                sourceFlags[replyId] = sourceFlags.GetValueOrDefault(replyId) | 2;
            if (request.ForwardedFromMessageId is { } forwardedId && forwardedId > 0)
                sourceFlags[forwardedId] = sourceFlags.GetValueOrDefault(forwardedId) | 4;
            foreach (var (sourceId, flag) in sourceFlags)
            {
                if (messages[Key(sourceId)] is not JsonObject ||
                    (mailboxes[Key(request.SenderCharacterId)] as JsonObject)?["statuses"] is not JsonObject senderStatuses ||
                    senderStatuses[Key(sourceId)] is not JsonObject sourceStatus)
                    continue;
                var updated = (JsonObject)sourceStatus.DeepClone();
                updated["statusMask"] = Number(sourceStatus["statusMask"]) | flag;
                statuses[(request.SenderCharacterId, sourceId)] = updated;
            }

            var fields = new Dictionary<string, JsonNode>
            {
                ["/_meta/nextMessageID"] = JsonValue.Create(checked(messageId + 1)),
                [$"/messages/{messageKey}"] = message,
            };
            if (joinedList is not null)
                fields[$"/mailingLists/{Key(mailSenderId)}"] = joinedList;
            foreach (var ((characterId, statusMessageId), status) in statuses)
                fields[$"/mailboxes/{Key(characterId)}/statuses/{Key(statusMessageId)}"] = status;
            if (charges.Count > 0)
            {
                await ContactCosts!.CommitAsync(request, messageId, message, mailState, statuses, charges, cancellationToken);
            }
            else
            {
                var save = writeObjectFields ?? throw new InvalidOperationException("Atomic mail storage is required.");
                save("mail", fields);
            }

            if (joinedList is not null)
                await flushTableAsync("mail", cancellationToken);
            else if (charges.Count == 0)
            {
                await FlushUntilVisibleAsync("mail", persisted =>
                {
                    var persistedMessages = persisted["messages"] as JsonObject;
                    if (persistedMessages?[messageKey] is not JsonObject savedMessage ||
                        Number(savedMessage["senderID"]) != mailSenderId ||
                        !string.Equals(Text(savedMessage["title"]), request.Title, StringComparison.Ordinal) ||
                        !string.Equals(Text(savedMessage["body"]), request.Body, StringComparison.Ordinal))
                        return false;

                    var persistedMailboxes = persisted["mailboxes"] as JsonObject;
                    foreach (var ((characterId, statusMessageId), expected) in statuses)
                    {
                        var actual = (persistedMailboxes?[Key(characterId)] as JsonObject)?["statuses"] is JsonObject rows
                            ? rows[Key(statusMessageId)] as JsonObject
                            : null;
                        if (actual is null ||
                            Number(actual["statusMask"]) != Number(expected["statusMask"]) ||
                            Number(actual["labelMask"]) != Number(expected["labelMask"]))
                            return false;
                    }
                    return true;
                }, cancellationToken);
            }

            foreach (var recipientId in recipients.CharacterIds.Distinct())
                if (statuses.TryGetValue((recipientId, messageId), out var recipientStatus))
                    sendMailSentNotification?.Invoke(recipientId,
                        Eve.Services.Core.MailSentNotification.Build(
                            request, messageId, sentFiletime,
                            isAutomatedMail ? MailStatusMasks.Automated : Number(recipientStatus["statusMask"])), session);
            if (request.SaveSenderCopy && request.SenderCharacterId > 0 &&
                !recipients.CharacterIds.Contains(request.SenderCharacterId) &&
                statuses.TryGetValue((request.SenderCharacterId, messageId), out var senderStatus))
                sendMailSentNotification?.Invoke(request.SenderCharacterId,
                    Eve.Services.Core.MailSentNotification.Build(
                        request, messageId, sentFiletime, Number(senderStatus["statusMask"])), session);

            return messageId;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>Sends a character a mail the server wrote itself. False: a mail with this operation key exists already.</summary>
    /// <param name="senderId">An owner the client can name: an NPC corporation or a character.</param>
    internal async Task<bool> SendServerMailAsync(long senderId, long recipientId, string title, string body, string operationKey, CancellationToken cancellationToken)
    {
        const int InboxLabel = 1;
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var mail = readCacheTable("mail");
            if (mail["messages"] is JsonObject messages && messages.Any(entry => entry.Value is JsonObject sent && Text(sent["operationKey"]) == operationKey))
                return false;
            var messageId = NextMailId(mail);
            var sentFiletime = DateTimeOffset.FromUnixTimeMilliseconds(nowUnixMs()).UtcDateTime.ToFileTimeUtc();
            var message = new JsonObject
            {
                ["messageID"] = messageId,
                ["senderID"] = senderId,
                ["toCharacterIDs"] = LongArray([recipientId]),
                ["toListID"] = null,
                ["toCorpOrAllianceID"] = null,
                ["title"] = title,
                ["subject"] = title,
                ["body"] = body,
                ["sentDate"] = sentFiletime,
                ["replyToMessageID"] = null,
                ["forwardedFromMessageID"] = null,
                ["statusMask"] = 0,
                ["labelMask"] = 0,
                ["read"] = false,
                ["trashed"] = false,
                ["replied"] = false,
                ["forwarded"] = false,
                ["operationKey"] = operationKey,
            };
            var save = writeObjectFields ?? throw new InvalidOperationException("Atomic mail storage is required.");
            save("mail", new Dictionary<string, JsonNode>
            {
                ["/_meta/nextMessageID"] = JsonValue.Create(checked(messageId + 1)),
                [$"/messages/{Key(messageId)}"] = message,
                [$"/mailboxes/{Key(recipientId)}/statuses/{Key(messageId)}"] =
                    new JsonObject { ["statusMask"] = 0, ["labelMask"] = InboxLabel },
            });
            await flushTableAsync("mail", cancellationToken);

            // sendNotification carries OnNotificationReceived; the client makes that one itself out of OnMailSent
            sendServerMail?.Invoke(recipientId, MailSentNotification.Build(
                new MailSendRequest(senderId, [recipientId], null, null, title, body, null, null, SaveSenderCopy: false), messageId, sentFiletime, 0));
            return true;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>Persists the corporation mail and its standard new-mail notifications; retries reuse both records.</summary>
    public async Task<long> SendCharacterBiomassMailAsync(
        long characterId,
        string characterName,
        long corporationId,
        string corporationName,
        IEnumerable<long> recipientCharacterIds,
        CancellationToken cancellationToken)
    {
        if (characterId <= 0 || corporationId <= 0 || string.IsNullOrWhiteSpace(characterName) ||
            string.IsNullOrWhiteSpace(corporationName))
            throw new ArgumentException("Biomass mail requires persisted character and corporation identities.");
        ArgumentNullException.ThrowIfNull(recipientCharacterIds);
        var recipients = recipientCharacterIds.Where(id => id > 0 && id != characterId).Distinct().Order().ToArray();
        if (recipients.Length == 0)
            return 0;

        var operationKey = $"character-biomass:{characterId}";
        var title = $"{characterName} has permanently died";
        var body = $"{WebUtility.HtmlEncode(characterName)} has been permanently deleted from {WebUtility.HtmlEncode(corporationName)}.";
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            await flushTableAsync("mail", cancellationToken);
            var mail = await readPersistedTableAsync("mail", cancellationToken);
            var messages = mail["messages"] as JsonObject ?? new JsonObject();
            var mailboxes = mail["mailboxes"] as JsonObject ?? new JsonObject();
            var prior = messages.FirstOrDefault(pair => pair.Value is JsonObject candidate &&
                string.Equals(Text(candidate["biomassOperationKey"]), operationKey, StringComparison.Ordinal));
            JsonObject message;
            long messageId;
            long sentFiletime;
            if (prior.Value is JsonObject existing)
            {
                message = (JsonObject)existing.DeepClone();
                messageId = Number(message["messageID"]);
                sentFiletime = Number(message["sentDate"]);
                if (messageId <= 0 || Number(message["senderID"]) != corporationId ||
                    !string.Equals(Text(message["title"]), title, StringComparison.Ordinal) ||
                    !string.Equals(Text(message["body"]), body, StringComparison.Ordinal) ||
                    !LongArraysEqual(message["toCharacterIDs"] as JsonArray, recipients))
                    throw new InvalidOperationException($"Biomass mail receipt {operationKey} has different terms.");
            }
            else
            {
                messageId = ReserveMailId(mail);
                sentFiletime = DateTimeOffset.FromUnixTimeMilliseconds(nowUnixMs()).UtcDateTime.ToFileTimeUtc();
                message = new JsonObject
                {
                    ["messageID"] = messageId,
                    ["senderID"] = corporationId,
                    ["senderName"] = corporationName,
                    ["toCharacterIDs"] = LongArray(recipients),
                    ["toListID"] = null,
                    ["toCorpOrAllianceID"] = corporationId,
                    ["title"] = title,
                    ["subject"] = title,
                    ["body"] = body,
                    ["sentDate"] = sentFiletime,
                    ["replyToMessageID"] = null,
                    ["forwardedFromMessageID"] = null,
                    ["statusMask"] = 0,
                    ["labelMask"] = 0,
                    ["read"] = false,
                    ["trashed"] = false,
                    ["replied"] = false,
                    ["forwarded"] = false,
                    ["biomassOperationKey"] = operationKey,
                };
                RequireWrite("mail", $"/messages/{Key(messageId)}", message);
            }

            foreach (var recipientId in recipients)
            {
                var statusKey = Key(messageId);
                var status = ((mailboxes[Key(recipientId)] as JsonObject)?["statuses"] as JsonObject)?[statusKey] as JsonObject;
                if (status is null)
                {
                    RequireWrite("mail", $"/mailboxes/{Key(recipientId)}/statuses/{statusKey}", new JsonObject
                    {
                        ["statusMask"] = 0,
                        ["labelMask"] = 1 | 4,
                    });
                }
                else if ((Number(status["labelMask"]) & (1 | 4)) != (1 | 4))
                {
                    var updated = (JsonObject)status.DeepClone();
                    updated["labelMask"] = Number(status["labelMask"]) | 1 | 4;
                    RequireWrite("mail", $"/mailboxes/{Key(recipientId)}/statuses/{statusKey}", updated);
                }
            }

            await FlushUntilVisibleAsync("mail", persisted =>
            {
                var savedMessage = (persisted["messages"] as JsonObject)?[Key(messageId)] as JsonObject;
                if (savedMessage is null ||
                    !string.Equals(Text(savedMessage["biomassOperationKey"]), operationKey, StringComparison.Ordinal) ||
                    Number(savedMessage["senderID"]) != corporationId ||
                    !string.Equals(Text(savedMessage["title"]), title, StringComparison.Ordinal) ||
                    !LongArraysEqual(savedMessage["toCharacterIDs"] as JsonArray, recipients))
                    return false;
                var savedMailboxes = persisted["mailboxes"] as JsonObject;
                return recipients.All(recipientId =>
                    (savedMailboxes?[Key(recipientId)] as JsonObject)?["statuses"] is JsonObject statuses &&
                    statuses[Key(messageId)] is JsonObject savedStatus &&
                    (Number(savedStatus["labelMask"]) & (1 | 4)) == (1 | 4));
            }, cancellationToken);

            await flushTableAsync("notifications", cancellationToken);
            var notificationState = await readPersistedTableAsync("notifications", cancellationToken);
            var boxes = notificationState["boxes"] as JsonObject ?? new JsonObject();
            var notificationIds = new Dictionary<long, long>();
            var createdFiletimes = new Dictionary<long, long>();
            foreach (var recipientId in recipients)
            {
                var rows = (boxes[Key(recipientId)] as JsonObject)?["byID"] as JsonObject;
                var notificationKey = $"{operationKey}:recipient:{recipientId}";
                var priorNotification = rows?.FirstOrDefault(pair => pair.Value is JsonObject candidate &&
                    string.Equals(Text(candidate["idempotencyKey"]), notificationKey, StringComparison.Ordinal));
                if (priorNotification is { Value: JsonObject saved })
                {
                    if (Number(saved["typeID"]) != 1004 || Number(saved["senderID"]) != corporationId ||
                        Number(saved["receiverID"]) != recipientId)
                        throw new InvalidOperationException($"Biomass mail notification {notificationKey} has different terms.");
                    continue;
                }

                var notificationId = await nextNotificationIdAsync(cancellationToken);
                var created = sentFiletime;
                var notificationMessage = (JsonObject)message.DeepClone();
                var notification = new JsonObject
                {
                    ["notificationID"] = notificationId,
                    ["typeID"] = 1004,
                    ["senderID"] = corporationId,
                    ["receiverID"] = recipientId,
                    ["processed"] = false,
                    ["created"] = created,
                    ["data"] = new JsonObject
                    {
                        ["senderName"] = corporationName,
                        ["subject"] = title,
                        ["msg"] = notificationMessage,
                    },
                    ["idempotencyKey"] = notificationKey,
                };
                RequireWrite("notifications", $"/boxes/{Key(recipientId)}/byID/{Key(notificationId)}", notification);
                notificationIds[recipientId] = notificationId;
                createdFiletimes[recipientId] = created;
            }

            if (notificationIds.Count > 0)
            {
                await FlushUntilVisibleAsync("notifications", persisted =>
                {
                    var persistedBoxes = persisted["boxes"] as JsonObject;
                    return notificationIds.All(pair =>
                        (persistedBoxes?[Key(pair.Key)] as JsonObject)?["byID"] is JsonObject rows &&
                        rows[Key(pair.Value)] is JsonObject saved &&
                        Number(saved["typeID"]) == 1004 && Number(saved["receiverID"]) == pair.Key &&
                        string.Equals(Text(saved["idempotencyKey"]), $"{operationKey}:recipient:{pair.Key}", StringComparison.Ordinal));
                }, cancellationToken);

                foreach (var (recipientId, notificationId) in notificationIds)
                {
                    var data = NotificationData(corporationId, corporationName, title, message, sentFiletime);
                    sendNotification(recipientId,
                    [
                        Py.Number(notificationId),
                        new Eve.Marshal.PyInt(1004),
                        Py.Number(corporationId),
                        Py.FileTimeLong(createdFiletimes[recipientId]),
                        data,
                    ]);
                }
            }

            return messageId;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task<long?> SendWelcomeMailAsync(
        long senderId,
        string senderName,
        long recipientCharacterId,
        string characterName,
        CancellationToken cancellationToken)
    {
        if (senderId <= 0 || recipientCharacterId <= 0 ||
            string.IsNullOrWhiteSpace(senderName) || string.IsNullOrWhiteSpace(characterName))
            return null;

        const string title = "Welcome to New Eden";
        var body = $"Welcome to New Eden, {System.Net.WebUtility.HtmlEncode(characterName)}.<br><br>" +
            "Your capsuleer career begins now. Fly safe.";

        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var mailState = readCacheTable("mail");
            var messages = mailState["messages"] as JsonObject ?? new JsonObject();
            var mailboxes = mailState["mailboxes"] as JsonObject ?? new JsonObject();
            var mailboxStatuses = (mailboxes[Key(recipientCharacterId)] as JsonObject)?["statuses"] as JsonObject;
            if (mailboxStatuses is not null)
            {
                foreach (var (statusKey, _) in mailboxStatuses)
                    if (messages[statusKey] is JsonObject existing &&
                        Number(existing["welcomeMailForCharacterID"]) == recipientCharacterId &&
                        Number(existing["senderID"]) == senderId)
                        return Number(existing["messageID"]);
            }

            var messageId = ReserveMailId(mailState);
            var sentFiletime = DateTimeOffset.FromUnixTimeMilliseconds(nowUnixMs()).UtcDateTime.ToFileTimeUtc();
            var messageKey = Key(messageId);
            var message = new JsonObject
            {
                ["messageID"] = messageId,
                ["senderID"] = senderId,
                ["senderName"] = senderName,
                ["toCharacterIDs"] = LongArray([recipientCharacterId]),
                ["toListID"] = null,
                ["toCorpOrAllianceID"] = null,
                ["title"] = title,
                ["subject"] = title,
                ["body"] = body,
                ["sentDate"] = sentFiletime,
                ["replyToMessageID"] = null,
                ["forwardedFromMessageID"] = null,
                ["statusMask"] = 0,
                ["labelMask"] = 0,
                ["read"] = false,
                ["trashed"] = false,
                ["replied"] = false,
                ["forwarded"] = false,
                ["welcomeMailForCharacterID"] = recipientCharacterId,
            };
            var status = new JsonObject
            {
                ["statusMask"] = 0,
                ["labelMask"] = 1,
            };

            RequireWrite("mail", $"/messages/{messageKey}", message);
            RequireWrite("mail", $"/mailboxes/{Key(recipientCharacterId)}/statuses/{messageKey}", status);
            await FlushUntilVisibleAsync("mail", persisted =>
                persisted["messages"] is JsonObject persistedMessages &&
                persistedMessages[messageKey] is JsonObject savedMessage &&
                Number(savedMessage["senderID"]) == senderId &&
                Number(savedMessage["welcomeMailForCharacterID"]) == recipientCharacterId &&
                persisted["mailboxes"] is JsonObject persistedMailboxes &&
                persistedMailboxes[Key(recipientCharacterId)] is JsonObject mailbox &&
                mailbox["statuses"] is JsonObject savedStatuses &&
                savedStatuses[messageKey] is JsonObject savedStatus &&
                Number(savedStatus["statusMask"]) == 0 &&
                Number(savedStatus["labelMask"]) == 1, cancellationToken);

            var notificationId = await nextNotificationIdAsync(cancellationToken);
            var notification = new JsonObject
            {
                ["notificationID"] = notificationId,
                ["typeID"] = 1004,
                ["senderID"] = senderId,
                ["receiverID"] = recipientCharacterId,
                ["processed"] = false,
                ["created"] = sentFiletime,
                ["data"] = new JsonObject
                {
                    ["senderName"] = senderName,
                    ["subject"] = title,
                    ["msg"] = (JsonObject)message.DeepClone(),
                },
            };
            RequireWrite("notifications", $"/boxes/{Key(recipientCharacterId)}/byID/{Key(notificationId)}", notification);
            await FlushUntilVisibleAsync("notifications", persisted =>
                persisted["boxes"] is JsonObject boxes &&
                boxes[Key(recipientCharacterId)] is JsonObject recipientBox &&
                recipientBox["byID"] is JsonObject records &&
                records[Key(notificationId)] is JsonObject saved &&
                Number(saved["typeID"]) == 1004 &&
                Number(saved["receiverID"]) == recipientCharacterId, cancellationToken);

            sendNotification(recipientCharacterId,
            [
                Py.Number(notificationId),
                new Eve.Marshal.PyInt(1004),
                Py.Number(senderId),
                Py.FileTimeLong(sentFiletime),
                NotificationData(senderId, senderName, title, message, sentFiletime),
            ]);
            return messageId;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>Persists and delivers a kill-right notification through the shared notification mailbox.</summary>
    public Task WriteKillRightNotificationAsync(
        long recipientId,
        long senderId,
        int typeId,
        JsonObject data,
        string? idempotencyKey,
        CancellationToken cancellationToken) =>
        WriteNotificationAsync(recipientId, senderId, typeId,
            Eve.Services.Crimewatch.KillRightNotificationTypes.MiscGroup,
            data, idempotencyKey, cancellationToken);

    /// <summary>Persists KillRightEarned and sends its cache invalidation before the standard notification packet.</summary>
    public Task WriteKillRightEarnedNotificationAsync(
        long recipientId,
        long senderId,
        JsonObject data,
        string idempotencyKey,
        Action beforeLiveNotification,
        CancellationToken cancellationToken) =>
        WriteNotificationAsync(recipientId, senderId,
            Eve.Services.Crimewatch.KillRightNotificationTypes.Earned,
            Eve.Services.Crimewatch.KillRightNotificationTypes.MiscGroup,
            data, idempotencyKey, cancellationToken, beforeLiveNotification);


    public Task WriteBountyPlacedNotificationAsync(
        long recipientId,
        long placerId,
        int typeId,
        JsonObject data,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        WriteNotificationAsync(recipientId, placerId, typeId, BountiesGroupId, data, idempotencyKey, cancellationToken);

    public Task WriteInsurancePayoutNotificationAsync(
        long recipientId, long shipId, decimal amount, bool defaultPayout, long lossId, CancellationToken cancellationToken) =>
        WriteNotificationAsync(recipientId, 1_000_113, 35, 11,
            new JsonObject { ["itemID"] = shipId, ["amount"] = amount, ["payout"] = defaultPayout },
            $"insurance-payout:{lossId}", cancellationToken);

    internal Task WriteInsuranceContractNotificationAsync(InsuranceContractNotice notice, CancellationToken token) =>
        WriteNotificationAsync(notice.RecipientId, 1_000_113, notice.NotificationType, 11,
            notice.WireData(), notice.Key, token);

    /// <summary>Persists and delivers a war notice using the V24.01 war notification group.</summary>
    public Task WriteWarNotificationAsync(
        long recipientId, long senderId, int typeId, JsonObject data, string idempotencyKey,
        CancellationToken cancellationToken) =>
        WriteNotificationAsync(recipientId, senderId, typeId, groupId: 8, data, idempotencyKey, cancellationToken);

    public Task WriteJumpCloneDeletedNotificationAsync(
        long characterId,
        long destroyerId,
        long cloneId,
        IReadOnlyList<int> implantTypeIds,
        CancellationToken cancellationToken)
    {
        if (characterId <= 0)
            throw new ArgumentOutOfRangeException(nameof(characterId));
        if (cloneId <= 0)
            throw new ArgumentOutOfRangeException(nameof(cloneId));

        var data = new JsonObject
        {
            ["locationOwnerID"] = characterId,
            ["destroyerID"] = destroyerId,
            ["typeIDs"] = new JsonArray(implantTypeIds.Select(typeId => (JsonNode?)JsonValue.Create(typeId)).ToArray()),
        };
        return WriteNotificationAsync(
            characterId,
            destroyerId,
            typeId: characterId == destroyerId ? 56 : 57,
            groupId: 4,
            data,
            $"jump-clone-deleted:{characterId}:{cloneId}",
            cancellationToken);
    }


    private const int BountiesGroupId = 10;

    public Task WriteAllianceMaintenanceBillNotificationAsync(
        long recipientId, long allianceId, long billId, CancellationToken cancellationToken)
    {
        if (recipientId <= 0 || allianceId <= 0 || billId <= 0)
            return Task.CompletedTask;
        return WriteNotificationAsync(recipientId, 1_000_125, 4, 2,
            new JsonObject { ["allianceID"] = allianceId },
            $"alliance-maintenance-bill:{billId}:receiver:{recipientId}", cancellationToken);
    }

    // Structure delivery holds the same gate until its SQL commit and cache publication finish.
    public SemaphoreSlim MutationGate => _sendGate;


    public Task WriteLocateNotificationAsync(long recipientId, long agentId, JsonObject data, string idempotencyKey, CancellationToken cancellationToken) =>
        WriteNotificationAsync(recipientId, agentId, 69, 1, data, idempotencyKey, cancellationToken);

    private async Task WriteNotificationAsync(
        long recipientId, long senderId, int typeId, int groupId, JsonObject data,
        string? idempotencyKey, CancellationToken cancellationToken, Action? beforeLiveNotification = null)
    {
        if (recipientId <= 0 || senderId <= 0 || typeId <= 0 || groupId < 0)
            return;
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var boxes = readCacheTable("notifications")["boxes"] as JsonObject ?? new JsonObject();
            var recipientKey = Key(recipientId);
            if (idempotencyKey is not null &&
                (boxes[recipientKey] as JsonObject)?["byID"] is JsonObject existingRows &&
                existingRows.FirstOrDefault(entry => entry.Value is JsonObject existing &&
                    string.Equals(Text(existing["idempotencyKey"]), idempotencyKey, StringComparison.Ordinal)) is { Value: JsonObject existing })
            {
                if (beforeLiveNotification is null)
                    return;
                var existingId = Number(existing["notificationID"]);
                if (existingId <= 0 || Number(existing["typeID"]) != typeId ||
                    Number(existing["senderID"]) != senderId || Number(existing["receiverID"]) != recipientId ||
                    Number(existing["groupID"]) != groupId)
                    throw new InvalidOperationException($"Notification idempotency key {idempotencyKey} has different terms.");
                await FlushUntilVisibleAsync("notifications", persisted =>
                {
                    var saved = (persisted["boxes"] as JsonObject)?[recipientKey] is JsonObject recipientBox &&
                        recipientBox["byID"] is JsonObject rows ? rows[Key(existingId)] as JsonObject : null;
                    return saved is not null && Number(saved["typeID"]) == typeId &&
                        Number(saved["senderID"]) == senderId && Number(saved["receiverID"]) == recipientId &&
                        Number(saved["groupID"]) == groupId &&
                        string.Equals(Text(saved["idempotencyKey"]), idempotencyKey, StringComparison.Ordinal);
                }, cancellationToken);
                beforeLiveNotification();
                sendNotification(recipientId,
                [
                    Py.Number(existingId),
                    new Eve.Marshal.PyInt(typeId),
                    Py.Number(senderId),
                    Py.FileTimeLong(Number(existing["created"])),
                    NotificationWireData(data),
                ]);
                return;
            }

            var notificationId = await nextNotificationIdAsync(cancellationToken);
            var created = DateTimeOffset.FromUnixTimeMilliseconds(nowUnixMs()).UtcDateTime.ToFileTimeUtc();
            var notification = new JsonObject
            {
                ["notificationID"] = notificationId,
                ["typeID"] = typeId,
                ["senderID"] = senderId,
                ["receiverID"] = recipientId,
                ["groupID"] = groupId,
                ["processed"] = false,
                ["created"] = created,
                ["data"] = data.DeepClone(),
            };
            if (idempotencyKey is not null)
                notification["idempotencyKey"] = idempotencyKey;
            RequireWrite("notifications", $"/boxes/{recipientKey}/byID/{Key(notificationId)}", notification);
            await FlushUntilVisibleAsync("notifications", persisted =>
            {
                var saved = (persisted["boxes"] as JsonObject)?[recipientKey] is JsonObject box &&
                    box["byID"] is JsonObject rows ? rows[Key(notificationId)] as JsonObject : null;
                return saved is not null && Number(saved["typeID"]) == typeId &&
                    Number(saved["senderID"]) == senderId && Number(saved["receiverID"]) == recipientId &&
                    Number(saved["groupID"]) == groupId;
            }, cancellationToken);
            beforeLiveNotification?.Invoke();
            sendNotification(recipientId,
            [
                Py.Number(notificationId),
                new Eve.Marshal.PyInt(typeId),
                Py.Number(senderId),
                Py.FileTimeLong(created),
                NotificationWireData(data),
            ]);
        }
        finally
        {
            _sendGate.Release();
        }
    }
    private void RequireWrite(string table, string path, JsonNode data)
    {
        var result = write(table, path, data);
        if (!result.Success)
            throw new InvalidOperationException($"Could not persist {table}{path}: {result.ErrorMsg}");
    }

    private async Task FlushUntilVisibleAsync(
        string table,
        Func<JsonObject, bool> isVisible,
        CancellationToken cancellationToken)
    {
        var delayMs = 10;
        while (true)
        {
            await flushTableAsync(table, cancellationToken);
            if (isVisible(await readPersistedTableAsync(table, cancellationToken)))
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken);
            delayMs = Math.Min(delayMs * 2, 250);
        }
    }

    // Seed legacy mailboxes before a client can delete their highest numbered message.
    internal async Task InitializeMailIdsAsync(CancellationToken cancellationToken)
    {
        var mail = readCacheTable("mail");
        var floor = NextExistingMailId(mail);
        if (floor <= 1 || NextStoredMailId(mail) >= floor)
            return;
        RequireWrite("mail", "/_meta/nextMessageID", floor);
        await FlushUntilVisibleAsync("mail", saved => NextStoredMailId(saved) >= floor, cancellationToken);
    }

    private long ReserveMailId(JsonObject mail)
    {
        var id = NextMailId(mail);
        RequireWrite("mail", "/_meta/nextMessageID", checked(id + 1));
        return id;
    }

    private static long NextMailId(JsonObject mail) => NextStoredMailId(mail) is > 0 and var id ? id : NextExistingMailId(mail);

    private static long NextStoredMailId(JsonObject mail) => Number((mail["_meta"] as JsonObject)?["nextMessageID"]);

    private static long NextExistingMailId(JsonObject mail)
    {
        var maximum = mail["messages"] is JsonObject messages ? MaximumNumericKey(messages) : 0;
        if (mail["mailboxes"] is JsonObject mailboxes)
            foreach (var (_, mailboxNode) in mailboxes)
                if (mailboxNode is JsonObject mailbox && mailbox["statuses"] is JsonObject statuses)
                    maximum = Math.Max(maximum, MaximumNumericKey(statuses));
        return checked(maximum + 1);
    }

    private static long MaximumNumericKey(JsonObject rows)
    {
        var maximum = 0L;
        foreach (var (key, _) in rows)
            if (long.TryParse(key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var id) && id > maximum)
                maximum = id;
        return maximum;
    }

    private static long Number(JsonNode? value) =>
        long.TryParse(value?.ToString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : 0;

    private static bool LongArraysEqual(JsonArray? values, IReadOnlyList<long> expected) =>
        values is not null && values.Count == expected.Count &&
        values.Select(Number).SequenceEqual(expected);

    private static string Text(JsonNode? value) => value?.ToString() ?? "";

    private static string Key(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static JsonArray LongArray(IEnumerable<long> values)
    {
        var result = new JsonArray();
        foreach (var value in values)
            result.Add(value);
        return result;
    }

    private static JsonNode? OptionalLong(long? value) => value is { } id ? JsonValue.Create(id) : null;

    private static Eve.Marshal.PyValue NotificationWireData(JsonObject data) =>
        new Eve.Marshal.PyDict([.. data.Select(pair => new KeyValuePair<Eve.Marshal.PyValue, Eve.Marshal.PyValue>(
            new Eve.Marshal.PyStr(pair.Key), NotificationWireValue(pair.Value)))]);

    private static Eve.Marshal.PyValue NotificationWireValue(JsonNode? value) => Py.JsonNodeToPyValue(value);
    private static Eve.Marshal.PyValue NotificationData(
        long senderId,
        string senderName,
        string subject,
        JsonObject message,
        long sentFiletime)
    {
        var messageView = Py.KeyVal(
            ("messageID", Py.Number(Number(message["messageID"]))),
            ("senderID", Py.Number(senderId)),
            ("senderName", new Eve.Marshal.PyStr(senderName)),
            ("sentDate", Py.FileTimeLong(sentFiletime)),
            ("toCharacterIDs", new Eve.Marshal.PyList(
                ((JsonArray)message["toCharacterIDs"]!).Select(value => Py.Number(Number(value))).ToArray())),
            ("toListID", message["toListID"] is null ? Eve.Marshal.PyNone.Instance : Py.Number(Number(message["toListID"]))),
            ("toCorpOrAllianceID", CorporationOrAllianceIds(message["toCorpOrAllianceID"])),
            ("subject", new Eve.Marshal.PyStr(subject)),
            ("statusMask", new Eve.Marshal.PyInt(0)),
            ("labelMask", new Eve.Marshal.PyInt(0)),
            ("read", Eve.Marshal.PyBool.False),
            ("trashed", Eve.Marshal.PyBool.False),
            ("replied", Eve.Marshal.PyBool.False),
            ("forwarded", Eve.Marshal.PyBool.False));
        return Py.Dict(
            ("senderName", new Eve.Marshal.PyStr(senderName)),
            ("subject", new Eve.Marshal.PyStr(subject)),
            ("msg", messageView));
    }

    private static Eve.Marshal.PyValue CorporationOrAllianceIds(JsonNode? value) => value switch
    {
        null => Eve.Marshal.PyNone.Instance,
        JsonArray ids => new Eve.Marshal.PyList(ids.Select(id => Py.Number(Number(id))).ToArray()),
        _ => new Eve.Marshal.PyList([Py.Number(Number(value))]),
    };
}
