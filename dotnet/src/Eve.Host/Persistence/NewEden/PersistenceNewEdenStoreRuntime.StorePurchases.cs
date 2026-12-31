using Eve.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.GameStore;
using Eve.Host.PublicGateway;
using Eve.Identity;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Skills;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host;

public sealed partial class PersistenceNewEdenStoreRuntime
{
    private const string StorePurchaseTable = "newEdenStorePurchases";
    private const long InGameStoreId = 4;

    private sealed record StorePurchaseTerms(
        long OfferId,
        string StoreOfferId,
        long PlexPrice,
        string Kind,
        long DurationDays,
        long SlotCount,
        int TypeId,
        long ItemQuantity);

    public bool SupportsStoreOfferPurchase(long storeId, JsonObject offer) =>
        storeId == InGameStoreId && TryReadStorePurchaseTerms(offer, out _);

    public async ValueTask<PyValue> PurchaseStoreOfferAsync(
        StoreOfferPurchaseRequest request,
        CancellationToken cancellationToken)
    {
        if (request.AuthenticatedUserId <= 0 || request.AuthenticatedCharacterId <= 0 ||
            request.CentsPerPlex <= 0 || !SupportsStoreOfferPurchase(StoreId(request.Store), request.OfferData))
            return PyNone.Instance;

        var currency = Eve.Macho.JsSemantics.Truthy(request.Currency)
            ? CurrencyText(request.Currency).Trim().ToUpperInvariant()
            : "PLX";
        if (currency.Length == 0)
            currency = "PLX";
        if (currency != "PLX")
            return PyNone.Instance;

        var terms = ReadStorePurchaseTerms(request.OfferData);
        var quantity = PurchaseQuantity(request.Qty);
        var callId = PositiveInteger(request.OperationId);
        var payerId = PositiveInteger(request.Sender);
        var targetId = PositiveInteger(request.Recipient);
        payerId = payerId > 0 ? payerId : request.AuthenticatedCharacterId;
        targetId = targetId > 0 ? targetId : payerId;
        if (quantity <= 0 || callId <= 0 || payerId <= 0 || targetId <= 0)
            return PyNone.Instance;

        var fingerprint = RequestFingerprint(request, terms, quantity, payerId, targetId, request.CentsPerPlex);
        var receiptKey = FormattableString.Invariant($"{request.AuthenticatedUserId}:{request.SessionId}:{callId}");
        try
        {
            return await SettleStorePurchaseAsync(request.AuthenticatedUserId, payerId, targetId, terms, request.OfferData,
                quantity, request.CentsPerPlex, receiptKey, fingerprint, cancellationToken, request.AfterResponse);
        }
        catch (InsufficientFundsException)
        {
            return PyNone.Instance;
        }
    }

    internal async ValueTask<bool> PurchasePlexVaultAsync(PlexVaultOrder order, CancellationToken cancellationToken)
    {
        if (!TryReadStorePurchaseTerms(order.Offer, out var terms))
            return false;
        var catalog = NewEdenStoreCatalog.Default.Root;
        var scale = PositiveJson(catalog["config"]?["centsPerPlex"]);
        if (scale <= 0 || terms.PlexPrice <= 0 ||
            PositiveJson(catalog["publicOffers"]?[terms.StoreOfferId]?["plexPriceInCents"]) != checked(terms.PlexPrice * scale))
            return false;

        // A user request can arrive before character selection (storeState.js:562-587).
        var actor = order.CharacterId ?? sessions.OfUser(order.AccountId).FirstOrDefault(s => !s.IsClosed)?.CharacterId
            ?? (await characters.ForAccountAsync(checked((int)order.AccountId), cancellationToken)).FirstOrDefault()?.Id;
        if (actor is not > 0)
            return false;
        var receiptKey = FormattableString.Invariant($"vault:{order.AccountId}:{order.CorrelationId}");
        var fingerprint = FormattableString.Invariant($"{terms.StoreOfferId}|{order.Quantity}|{order.CharacterId}|{order.RecipientId}");
        return await SettleStorePurchaseAsync(order.AccountId, actor.Value, order.RecipientId ?? actor.Value, terms,
            order.Offer, order.Quantity, scale, receiptKey, fingerprint, cancellationToken) is not PyNone;
    }

    private async ValueTask<PyValue> SettleStorePurchaseAsync(long payerAccountId, long payerId, long targetId,
        StorePurchaseTerms terms, JsonObject offer, long quantity, long centsPerPlex, string receiptKey, string fingerprint,
        CancellationToken cancellationToken, Action<Action>? afterResponse = null)
    {
        long totalCost;
        long itemQuantity;
        long mctSlotCount;
        TimeSpan subscriptionExtension;
        try
        {
            totalCost = checked(terms.PlexPrice * quantity);
            itemQuantity = terms.Kind == "item" ? checked(terms.ItemQuantity * quantity) : 0;
            mctSlotCount = terms.Kind == "mct" ? checked(terms.SlotCount * quantity) : 0;
            subscriptionExtension = terms.Kind == "omega"
                ? TimeSpan.FromDays(checked(terms.DurationDays * quantity))
                : TimeSpan.Zero;
            _ = checked(totalCost * centsPerPlex);
        }
        catch (OverflowException)
        {
            return PyNone.Instance;
        }

        var payer = await characters.GetAsync(payerId, cancellationToken).ConfigureAwait(false);
        var target = await characters.GetAsync(targetId, cancellationToken).ConfigureAwait(false);
        if (payer is null || target is null || payer.AccountId != payerAccountId)
            return PyNone.Instance;
        var fulfillmentAccountId = checked((uint)target.AccountId);

        var itemType = terms.Kind == "item"
            ? await itemTypes.GetAsync(terms.TypeId, cancellationToken).ConfigureAwait(false)
            : null;
        if (terms.Kind == "item" && (itemType is null || itemQuantity <= 0))
            return PyNone.Instance;
        var giftLocationId = terms.Kind == "item" && targetId != payerId
            ? DeliveryStationId(target, targetId)
            : 0;

        var now = DateTimeOffset.FromUnixTimeMilliseconds(nowUnixMs());
        var balance = 0L;
        PlexVaultEntry? payment = null;
        DateTimeOffset? previousSubscriptionEnd = null;
        DateTimeOffset? subscriptionEnd = null;
        var redeemGateHeld = false;
        var giftedItemRows = new List<ItemRow>();

        try
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await LockPurchaseReceiptAsync(connection, transaction, receiptKey, cancellationToken).ConfigureAwait(false);
            var existing = await store.ReadRowAsync(
                connection, transaction, StorePurchaseTable, receiptKey, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                var receipt = JsonNode.Parse(existing) as JsonObject;
                if (receipt?["fingerprint"]?.GetValue<string>() != fingerprint || receipt["response"] is not JsonObject savedResponse)
                    return PyNone.Instance;
                return ToPyValue(savedResponse);
            }

            if (terms.Kind == "item" && targetId != payerId)
            {
                if (ResolveGiftLocationAsync is { } resolve)
                    giftLocationId = await resolve(connection, transaction, target, giftLocationId, cancellationToken).ConfigureAwait(false);
                if (giftLocationId <= 0)
                    return PyNone.Instance;
            }

            var accountId = checked((int)payerAccountId);
            await PgCharacterStore.LockAccountAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
            var accountCharacterIds = await characters.PlexOwnerIdsAsync(
                accountId, cancellationToken, connection, transaction, payerId).ConfigureAwait(false);
            if (!accountCharacterIds.Contains(payerId))
                return PyNone.Instance;
            if (totalCost > 0)
            {
                payment = await plexWallets.DebitPlexVaultAsync(connection, transaction, payerAccountId,
                    accountCharacterIds, payerId, totalCost, now.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
                balance = payment.ResultingBalance;
                _ = checked(balance * 100);
                if (terms.Kind == "omega")
                {
                    var invoice = new PlexInvoice(Guid.NewGuid(), 1021281, 1021307, payerId,
                        DurationSeconds: subscriptionExtension.Ticks / TimeSpan.TicksPerSecond);
                    await plexWallets.RecordPlexInvoiceAsync(connection, transaction, payerAccountId, payment.Id,
                        invoice, cancellationToken).ConfigureAwait(false);
                }
                else if (StoredJson.Text(offer["name"]) is { Length: > 0 } offerName)
                {
                    var gifted = targetId != payerId;
                    var invoice = new PlexInvoice(Guid.NewGuid(), 1021275, gifted ? 1028862 : 1021292, payerId,
                        Quantity: quantity, Name: offerName, OtherCharacterId: gifted ? targetId : null);
                    await plexWallets.RecordPlexInvoiceAsync(connection, transaction, payerAccountId, payment.Id,
                        invoice, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                var balances = await plexWallets.ReadPlexBalancesAsync(
                    connection, transaction, accountCharacterIds, cancellationToken).ConfigureAwait(false);
                balance = balances.Values.Aggregate(0L, (sum, value) => checked(sum + value));
            }

            switch (terms.Kind)
            {
                case "omega":
                    previousSubscriptionEnd = await ReadSubscriptionEndForUpdateAsync(
                        connection, transaction, fulfillmentAccountId, cancellationToken).ConfigureAwait(false);
                    if (previousSubscriptionEnd is null)
                        return PyNone.Instance;
                    subscriptionEnd = await accountDirectory.ExtendSubscriptionAsync(
                        connection, transaction, fulfillmentAccountId, subscriptionExtension, now, cancellationToken).ConfigureAwait(false);
                    break;
                case "mct":
                    previousSubscriptionEnd = await ReadSubscriptionEndForUpdateAsync(
                        connection, transaction, fulfillmentAccountId, cancellationToken).ConfigureAwait(false);
                    if (previousSubscriptionEnd is not { } mctSubscriptionEnd || mctSubscriptionEnd <= now)
                        return PyNone.Instance;
                    for (var unit = 0L; unit < mctSlotCount; unit++)
                        await GrantTrainingSlotAsync(
                            connection, transaction, fulfillmentAccountId, null, TimeSpan.FromDays(terms.DurationDays), now, cancellationToken).ConfigureAwait(false);
                    break;
                case "item":
                {
                    if (targetId != payerId)
                    {
                        var giftType = itemType!;
                        var singleton = giftType.CategoryId is 6 or 9;
                        var itemCount = singleton ? itemQuantity : 1;
                        var stackQuantity = singleton ? 1 : itemQuantity;
                        for (var index = 0L; index < itemCount; index++)
                        {
                            var itemId = await items.CreateAsync(
                                connection, transaction,
                                new NewItem(terms.TypeId, targetId, giftLocationId, ItemFlags.Hangar,
                                    stackQuantity, singleton),
                                cancellationToken).ConfigureAwait(false);
                            giftedItemRows.Add(new ItemRow(itemId, terms.TypeId, targetId, giftLocationId,
                                ItemFlags.Hangar, singleton ? -1 : stackQuantity, giftType.GroupId, giftType.CategoryId));
                        }
                        break;
                    }

                    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    redeemGateHeld = true;
                    var redeemState = await store.ReadRowAsync(
                        connection, transaction, RedeemTable, RedeemRow, cancellationToken).ConfigureAwait(false);
                    var accounts = JsonNode.Parse(redeemState ?? "{}") as JsonObject ?? new JsonObject();
                    var accountKey = fulfillmentAccountId.ToString(CultureInfo.InvariantCulture);
                    var accountTokens = accounts[accountKey] as JsonObject ?? new JsonObject();
                    var tokenId = checked(MaximumRedeemTokenId(accountTokens) + 1);
                    var tokenKey = tokenId.ToString(CultureInfo.InvariantCulture);
                    var availableAt = Py.FileTimeFromUnixMs(now.ToUnixTimeMilliseconds());
                    accountTokens[tokenKey] = new JsonObject
                    {
                        ["tokenID"] = tokenId,
                        ["massTokenID"] = tokenId,
                        ["typeID"] = terms.TypeId,
                        ["quantity"] = itemQuantity,
                        ["stationID"] = 0,
                        ["dateTime"] = availableAt.ToString(CultureInfo.InvariantCulture),
                        ["expireDateTime"] = 0,
                        ["availableDateTime"] = availableAt.ToString(CultureInfo.InvariantCulture),
                        ["label"] = "",
                        ["description"] = "",
                        ["blueprintRuns"] = 0,
                        ["blueprintMaterialLevel"] = 0,
                        ["blueprintProductivityLevel"] = 0,
                        ["soulbound"] = false,
                        ["available"] = true,
                        ["addedByContext"] = 0,
                        ["addedByExtra"] = null,
                        ["isAutoInject"] = IsAutoInjectRedeemType(terms.TypeId),
                        ["status"] = "pending",
                    };
                    accounts[accountKey] = accountTokens;
                    await store.ApplyChangesAsync(
                        connection, transaction, RedeemTable,
                        [new RowUpsert(RedeemRow, accounts.ToJsonString())], [], ownerFence, cancellationToken).ConfigureAwait(false);
                    break;
                }
            }

            var response = PurchaseResponse(terms, quantity, totalCost, balance, payerId, targetId);
            var receiptRow = new JsonObject
            {
                ["fingerprint"] = fingerprint,
                ["response"] = response,
            };
            await store.ApplyChangesAsync(
                connection, transaction, StorePurchaseTable,
                [new RowUpsert(receiptKey, receiptRow.ToJsonString())], [], ownerFence, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WalletNotFoundException or MoneyLimitException)
        {
            return PyNone.Instance;
        }
        catch (OverflowException)
        {
            return PyNone.Instance;
        }
        finally
        {
            if (redeemGateHeld)
                _gate.Release();
        }

        if (sessions.Of(payerId) is { } payerSession)
        {
            payerSession.Set("plexBalance", Py.Number(balance));
            payerSession.Set("balanceChange", Py.Number(-totalCost));
        }
        if (payment is not null)
            publishNotice(PlexVaultGateway.BalanceChangedNotice, PlexVaultGateway.EncodeBalanceChanged(payment), payerAccountId);

        if (subscriptionEnd is { } newEnd && previousSubscriptionEnd is { } oldEnd)
        {
            var oldGrade = oldEnd > now ? 1L : 0L;
            var newGrade = newEnd > now ? 1L : 0L;
            var endFileTime = Py.FileTimeFromUnixMs(newEnd.ToUnixTimeMilliseconds());
            foreach (var session in sessions.OfUser(fulfillmentAccountId))
                SubscriptionMgrService.AnnouncePurchasedSubscription(session, oldGrade, newGrade, endFileTime);
            foreach (var licenseNotice in PublicGateway.UserLicenseGateway.ForSubscriptionTransition(oldEnd, newEnd, now, now))
                publishNotice(licenseNotice.TypeName, licenseNotice.Payload, fulfillmentAccountId);
        }
        else if (terms.Kind == "mct")
        {
            foreach (var session in sessions.OfUser(fulfillmentAccountId))
                SkillNotifications.MultipleCharactersTrainingUpdated(session);
        }
        else if (terms.Kind == "item" && targetId != payerId)
        {
            if (sessions.Of(targetId) is { } recipientSession)
            {
                foreach (var row in giftedItemRows)
                    recipientSession.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(row),
                        new PyDict([]), PyNone.Instance);
            }
        }
        else if (terms.Kind == "item")
        {
            // storePurchaseSettlementState.js:504-522; redeemsvc.py:162-168 reloads the queue
            // before scattering OnRedeemingTokensUpdated locally.
            void RefreshQueue() => sessions.Of(targetId)?.SendNotification("OnRedeemingQueueUpdated", "clientID");
            if (afterResponse is null)
                RefreshQueue();
            else
                afterResponse(RefreshQueue);
        }

        return ToPyValue(PurchaseResponse(terms, quantity, totalCost, balance, payerId, targetId));
    }

    private static bool TryReadStorePurchaseTerms(JsonObject offer, out StorePurchaseTerms terms)
    {
        terms = null!;
        if (offer["canPurchase"] is not JsonValue flag || !flag.TryGetValue<bool>(out var canPurchase) || !canPurchase ||
            offer["products"] is not JsonArray { Count: > 0 } products ||
            products.Any(product => product is not JsonObject p || PositiveJson(p["id"]) <= 0 || PositiveJson(p["typeId"]) <= 0 || PositiveJson(p["quantity"]) <= 0))
            return false;

        var price = (offer["offerPricings"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(value => string.Equals(StoredJson.Text(value["currency"]), "PLX", StringComparison.OrdinalIgnoreCase));
        var fulfillment = offer["fulfillment"] as JsonObject;
        var offerId = PositiveJson(offer["id"]);
        var storeOfferId = StoredJson.Text(offer["storeOfferID"]);
        var plexPrice = StoredJson.Integer(price?["price"], -1);
        var kind = StoredJson.Text(fulfillment?["kind"]);
        if (offerId <= 0 || storeOfferId.Length == 0 || plexPrice < 0)
            return false;

        switch (kind)
        {
            case "omega":
            case "mct":
            {
                var durationDays = PositiveJson(fulfillment?["durationDays"]);
                var slotCount = kind == "mct" ? Math.Max(1, PositiveJson(fulfillment?["slotCount"], 1)) : 0;
                if (durationDays <= 0)
                    return false;
                terms = new StorePurchaseTerms(offerId, storeOfferId, plexPrice, kind, durationDays, slotCount, 0, 0);
                return true;
            }
            case "item":
            {
                var typeId = PositiveJson(fulfillment?["typeID"]);
                var itemQuantity = Math.Max(1, PositiveJson(fulfillment?["quantity"], 1));
                if (typeId <= 0 || products.Count != 1 || PositiveJson((products[0] as JsonObject)?["typeId"]) != typeId)
                    return false;
                terms = new StorePurchaseTerms(offerId, storeOfferId, plexPrice, kind, 0, 0, checked((int)typeId), itemQuantity);
                return true;
            }
            default:
                return false;
        }
    }

    private static StorePurchaseTerms ReadStorePurchaseTerms(JsonObject offer) =>
        TryReadStorePurchaseTerms(offer, out var terms)
            ? terms
            : throw new InvalidOperationException("The trusted store offer has unsupported fulfillment data.");

    private static long PurchaseQuantity(PyValue value)
    {
        var number = Eve.Macho.JsSemantics.ToNumber(value);
        if (double.IsNaN(number) || number == 0)
            return 1;
        if (double.IsPositiveInfinity(number))
            return 0;
        var quantity = Math.Max(1, Math.Truncate(number));
        return quantity < long.MaxValue ? (long)quantity : 0;
    }

    private static long PositiveInteger(PyValue value)
    {
        var number = Eve.Macho.JsSemantics.ToNumber(value);
        return double.IsFinite(number) && number > 0 && number == Math.Truncate(number) && number < long.MaxValue
            ? (long)number
            : 0;
    }

    private static string CurrencyText(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyBytes bytes => Encoding.UTF8.GetString(bytes.Value.Span),
        PyBuffer buffer => Encoding.UTF8.GetString(buffer.Value.Span),
        PyToken token => token.Value,
        PyInt integer => integer.Value.ToString(CultureInfo.InvariantCulture),
        PyLong integer => integer.Value.ToString(CultureInfo.InvariantCulture),
        PyReal real => real.Value.ToString("G", CultureInfo.InvariantCulture),
        PyBool boolean => boolean.Value ? "true" : "false",
        _ => value.ToString(),
    };

    private static long StoreId(PyValue value)
    {
        var id = PositiveInteger(value);
        return id > 0 ? id : InGameStoreId;
    }

    private static string RequestFingerprint(
        StoreOfferPurchaseRequest request,
        StorePurchaseTerms terms,
        long quantity,
        long payerId,
        long targetId,
        long centsPerPlex)
    {
        var semanticRequest = string.Join('|',
            request.AuthenticatedUserId.ToString(CultureInfo.InvariantCulture),
            StoreId(request.Store).ToString(CultureInfo.InvariantCulture),
            terms.OfferId.ToString(CultureInfo.InvariantCulture),
            terms.StoreOfferId,
            "PLX",
            quantity.ToString(CultureInfo.InvariantCulture),
            payerId.ToString(CultureInfo.InvariantCulture),
            targetId.ToString(CultureInfo.InvariantCulture),
            centsPerPlex.ToString(CultureInfo.InvariantCulture),
            request.GameTime.ToString());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(semanticRequest)));
    }

    private static async Task LockPurchaseReceiptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string receiptKey,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = receiptKey });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<DateTimeOffset?> ReadSubscriptionEndForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        uint accountId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT subscription_end_at FROM {accountDirectory.Schema}.accounts WHERE id = $1 FOR UPDATE", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = checked((int)accountId) });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && !reader.IsDBNull(0)
            ? reader.GetFieldValue<DateTimeOffset>(0)
            : null;
    }

    private static JsonObject PurchaseResponse(
        StorePurchaseTerms terms,
        long quantity,
        long spent,
        long balance,
        long payerId,
        long targetId) => new()
    {
        ["success"] = true,
        ["offer_id"] = terms.OfferId,
        ["store_offer_id"] = terms.StoreOfferId,
        ["quantity"] = quantity,
        ["currency"] = "PLX",
        ["spent"] = spent,
        ["balance"] = balance,
        ["payer_character_id"] = payerId,
        ["character_id"] = targetId,
    };

    private static long PositiveJson(JsonNode? value, long fallback = 0)
    {
        var parsed = StoredJson.Integer(value, fallback);
        return parsed > 0 ? parsed : fallback;
    }

    private static PyValue ToPyValue(JsonNode? node) => Py.JsonNodeToPyValue(node);
}
