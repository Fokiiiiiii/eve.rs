using System.Collections.Concurrent;
using System.Text.Json;
using Eve.Characters;
using Eve.Inventory;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Wallet;

/// <summary>Who buys an offer: the character, or a corporation's wallets (the character still receives the goods).</summary>
public sealed record LpStorePurchaseRequest(
    long CharacterId,
    long PayerCorporationId,
    int AccountKey,
    long StoreCorporationId,
    long OfferId,
    long NumberOfOffers,
    long LocationId);

/// <summary>An item the purchase changed: the stack after the change, and where and how much it was before it.</summary>
public sealed record LpStoreItemChange(
    long ItemId,
    int TypeId,
    int GroupId,
    int CategoryId,
    long OwnerId,
    long LocationId,
    int Flag,
    long Quantity,
    bool Singleton,
    long PreviousLocationId,
    long PreviousQuantity,
    bool Created,
    bool Removed,
    bool BlueprintCopy = false);

/// <summary>A committed purchase: its id, currency costs, and the items it consumed and created.</summary>
public sealed record LpStorePurchaseReceipt(
    string PurchaseId,
    long LpCost,
    decimal IskCost,
    IReadOnlyList<LpStoreItemChange> ItemChanges,
    long AkCost = 0);

public sealed class LpStorePurchaseRefusedException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>
/// The loyalty store purchase (<c>TakeOfferForCharacter</c> and <c>TakeOfferForCorporation</c>), settled in one PostgreSQL
/// transaction: the loyalty points, the ISK, the required items in the character's hangar at an authorized station or structure,
/// and the granted item in that hangar. A refusal rolls the transaction back, so a purchase that is refused changes nothing. The purchase row and the
/// journal rows share one id (the purchase id), so each committed purchase is journalled once. Announcements go out after the
/// commit only. No standing condition is checked because the offer source supplies none.
/// </summary>
public sealed class LpStorePurchases
{
    /// <summary>The ISK journal reference type of an LP store payment: the client's <c>refPaymentToLPStore</c> (eve-logic eve/common/lib/appConst.py:667).</summary>
    public const int PaymentToLpStoreRefType = 26;

    private const string Reason = "LP store purchase";
    private const long JunkLocation = 6;
    private const int ItemBatchSize = 256;

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;
    private readonly WalletTransactions _wallets;
    private readonly LoyaltyPointStore _loyalty;
    private readonly PgItemStore _items;
    private readonly Func<int, CancellationToken, Task<ItemType?>> _itemTypes;
    private readonly LpStoreOfferCache _offers;
    private readonly ProjectDiscoveryTutorialStore _progress;
    private readonly Func<long> _nowMs;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _lanes = new();

    public Func<NpgsqlConnection, NpgsqlTransaction, LpStorePurchaseRequest, ItemType, CancellationToken, Task<Action?>>? GrantEmblem { get; init; }

    public LpStorePurchases(
        NpgsqlDataSource source,
        string schema,
        WalletTransactions wallets,
        LoyaltyPointStore loyalty,
        PgItemStore items,
        Func<int, CancellationToken, Task<ItemType?>> itemTypes,
        LpStoreOfferCache offers,
        Func<long>? nowMs = null,
        ProjectDiscoveryTutorialStore? progress = null)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
        _wallets = wallets;
        _loyalty = loyalty;
        _items = items;
        _itemTypes = itemTypes;
        _offers = offers;
        _progress = progress ?? new ProjectDiscoveryTutorialStore(source, PgCharacterStore.DefaultSchema);
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>Buys an offer. Throws <see cref="LpStorePurchaseRefusedException"/> for every refusal, with nothing written.</summary>
    public async Task<LpStorePurchaseReceipt> TakeAsync(LpStorePurchaseRequest request, CancellationToken cancellationToken = default)
    {
        if (request.CharacterId <= 0) throw Refused("INVALID_CHARACTER");
        if (request.StoreCorporationId <= 0 || request.LocationId <= 0) throw Refused("INVALID_STORE");
        if (request.NumberOfOffers <= 0) throw Refused("INVALID_QUANTITY");

        var lane = _lanes.GetOrAdd(request.CharacterId, _ => new SemaphoreSlim(1, 1));
        await lane.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                var offer = await _offers.GetOfferAsync(request.StoreCorporationId, request.OfferId, cancellationToken)
                    ?? throw Refused("OFFER_NOT_FOUND");
                if (offer.TypeId is <= 0 or > int.MaxValue) throw Refused("ITEM_GRANT_FAILED");
                var rewardType = await _itemTypes((int)offer.TypeId, cancellationToken) ?? throw Refused("ITEM_GRANT_FAILED");
                if (await TakeCurrentOfferAsync(request, offer, rewardType, cancellationToken) is { } receipt)
                    return receipt;
            }
        }
        finally
        {
            lane.Release();
        }
    }

    private async Task<LpStorePurchaseReceipt?> TakeCurrentOfferAsync(LpStorePurchaseRequest request,
        LpStoreOffer offer, ItemType rewardType, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await _offers.GetLockedOfferAsync(connection, transaction, offer.CorporationId, offer.OfferId, cancellationToken);
        if (current is null || offer != (current with { RequiredItems = offer.RequiredItems }) ||
            !offer.RequiredItems.SequenceEqual(current.RequiredItems))
            return null;

        long lpCost, akCost, grantedQuantity;
        int? blueprintRuns;
        decimal iskCost;
        var requiredByType = new Dictionary<int, long>();
        try
        {
            lpCost = checked(offer.LpCost * request.NumberOfOffers);
            iskCost = checked(offer.IskCost * request.NumberOfOffers);
            akCost = checked(offer.AkCost * request.NumberOfOffers);
            blueprintRuns = rewardType.CategoryId == 9 ? checked((int)offer.Quantity) : null;
            grantedQuantity = blueprintRuns.HasValue ? request.NumberOfOffers : checked(offer.Quantity * request.NumberOfOffers);
            foreach (var requirement in offer.RequiredItems)
            {
                if (requirement.TypeId is <= 0 or > int.MaxValue) throw Refused("REQ_ITEMS_UNSUPPORTED");
                var typeId = (int)requirement.TypeId;
                requiredByType[typeId] = checked((requiredByType.GetValueOrDefault(typeId)) + requirement.Quantity * request.NumberOfOffers);
            }
        }
        catch (OverflowException)
        {
            throw Refused("INVALID_QUANTITY");
        }

        // InventoryWire stores a stack's quantity in a signed 32-bit column on the client.
        var singleton = rewardType.CategoryId is 6 or 9;
        if (!singleton && grantedQuantity > int.MaxValue) throw Refused("INVALID_QUANTITY");

        var payerCorporation = request.PayerCorporationId > 0;
        var holder = payerCorporation
            ? new LoyaltyHolder(LoyaltyHolderKind.Corporation, request.PayerCorporationId)
            : new LoyaltyHolder(LoyaltyHolderKind.Character, request.CharacterId);
        var account = payerCorporation
            ? new WalletAccount(request.PayerCorporationId, request.AccountKey)
            : new WalletAccount(request.CharacterId);
        var purchaseId = Guid.NewGuid().ToString("N");
        var now = _nowMs();

        LoyaltyPointChange? lpChange = null;
        IReadOnlyList<JournalEntry> iskEntries = [];
        var changes = new List<LpStoreItemChange>();

        // Project Discovery rewards lock progress before the ISK wallet as well.
        if (akCost > 0 && !await _progress.TrySpendAnalysisKreditsAsync(connection, transaction, request.CharacterId, akCost, cancellationToken))
            throw Refused("INSUFFICIENT_AK");

        if (lpCost > 0)
        {
            try
            {
                lpChange = await _loyalty.ApplyAsync(connection, transaction, holder, offer.CorporationId, -lpCost,
                    Reason, $"lp-store:{purchaseId}:lp", cancellationToken);
            }
            catch (InsufficientLoyaltyPointsException)
            {
                throw Refused("INSUFFICIENT_LP");
            }
        }

        if (iskCost > 0)
        {
            try
            {
                var settlement = await _wallets.AdjustAsync(connection, transaction, account, -iskCost,
                    offer.CorporationId, PaymentToLpStoreRefType, Reason, now, $"lp-store:{purchaseId}:isk",
                    $"lp-store:{purchaseId}", cancellationToken, referenceId: offer.OfferId);
                iskEntries = settlement.Entries;
            }
            catch (InsufficientFundsException)
            {
                throw Refused("INSUFFICIENT_ISK");
            }
            catch (WalletNotFoundException)
            {
                throw Refused(payerCorporation ? "CORPORATION_NOT_FOUND" : "CHARACTER_NOT_FOUND");
            }
        }

        if (requiredByType.Count > 0)
        {
            var stacks = await _items.LockInLocationAsync(connection, transaction, request.LocationId,
                request.CharacterId, ItemFlags.Hangar, requiredByType.Keys.ToArray(), cancellationToken);
            foreach (var (typeId, quantityNeeded) in requiredByType.OrderBy(pair => pair.Key))
            {
                // The V24.01 LP store counts the largest non-singleton hangar stack for a type
                // (lpStoreSvc.GetInvenoryItemQuantity), never the sum of separate stacks.
                var stack = stacks
                    .Where(candidate => candidate.TypeId == typeId && !candidate.Singleton && candidate.Quantity > 0)
                    .OrderByDescending(candidate => candidate.Quantity)
                    .ThenBy(candidate => candidate.Id)
                    .FirstOrDefault();
                if (stack is null || stack.Quantity < quantityNeeded)
                    throw Refused("INSUFFICIENT_REQUIRED_ITEMS");

                var available = stack.Quantity;
                var type = await _itemTypes(stack.TypeId, cancellationToken);
                if (available == quantityNeeded)
                {
                    await _items.DeleteAsync(connection, transaction, stack.Id, cancellationToken);
                    changes.Add(Change(stack.Id, stack.TypeId, type, stack.OwnerId, JunkLocation, stack.Flag, available,
                        stack.Singleton, stack.LocationId, available, removed: true));
                }
                else
                {
                    await _items.SetQuantityAsync(connection, transaction, stack.Id, available - quantityNeeded, cancellationToken);
                    changes.Add(Change(stack.Id, stack.TypeId, type, stack.OwnerId, stack.LocationId, stack.Flag, available - quantityNeeded,
                        stack.Singleton, stack.LocationId, available));
                }
            }
        }

        var announceEmblem = GrantEmblem is { } grantEmblem && rewardType.GroupId == 4471
            ? await grantEmblem(connection, transaction, request, rewardType, cancellationToken)
            : null;
        // Blueprint offers quote runs per copy; ships quote units per offer.
        var itemCount = announceEmblem is not null ? 0 : singleton ? grantedQuantity : 1;
        var stackQuantity = singleton ? 1 : grantedQuantity;
        var reward = new NewItem(rewardType.TypeId, request.CharacterId, request.LocationId, ItemFlags.Hangar, stackQuantity, singleton,
            BlueprintCopy: blueprintRuns.HasValue, BlueprintRuns: blueprintRuns);
        for (var remaining = itemCount; remaining > 0;)
        {
            var batchSize = (int)Math.Min(remaining, ItemBatchSize);
            var itemIds = await _items.CreateCopiesAsync(connection, transaction, reward, batchSize, cancellationToken);
            foreach (var itemId in itemIds)
                changes.Add(new LpStoreItemChange(itemId, rewardType.TypeId, rewardType.GroupId, rewardType.CategoryId,
                    request.CharacterId, request.LocationId, ItemFlags.Hangar, stackQuantity, singleton, 0, 0, Created: true, Removed: false,
                    BlueprintCopy: blueprintRuns.HasValue));
            remaining -= batchSize;
        }

        var required = requiredByType.OrderBy(pair => pair.Key).Select(pair => new { typeId = pair.Key, quantity = pair.Value }).ToArray();
        var granted = new { itemTypeId = rewardType.TypeId, quantity = grantedQuantity, count = itemCount };
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO {_schema}.lp_store_purchases (purchase_id, character_id, payer_corporation_id, account_key, store_corporation_id,
                offer_id, number_of_offers, lp_cost, isk_cost, location_id, required_items, granted_items, created_at_ms, ak_cost)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11::jsonb, $12::jsonb, $13, $14)
            """, connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = purchaseId });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.CharacterId });
            insert.Parameters.Add(new NpgsqlParameter { Value = payerCorporation ? (object)request.PayerCorporationId : DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.AccountKey });
            insert.Parameters.Add(new NpgsqlParameter { Value = offer.CorporationId });
            insert.Parameters.Add(new NpgsqlParameter { Value = offer.OfferId });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.NumberOfOffers });
            insert.Parameters.Add(new NpgsqlParameter { Value = lpCost });
            insert.Parameters.Add(new NpgsqlParameter { Value = iskCost });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.LocationId });
            insert.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(required) });
            insert.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(granted) });
            insert.Parameters.Add(new NpgsqlParameter { Value = now });
            insert.Parameters.AddWithValue(akCost);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        if (lpChange is not null) _loyalty.AnnounceCommitted(lpChange);
        announceEmblem?.Invoke();
        foreach (var entry in iskEntries)
        {
            _wallets.AnnounceCommitted(new WalletBalanceChange(entry.OwnerId, entry.AccountKey, entry.Balance));
        }
        return new LpStorePurchaseReceipt(purchaseId, lpCost, iskCost, changes, akCost);
    }

    private static LpStoreItemChange Change(long itemId, int typeId, ItemType? type, long ownerId, long locationId, int flag, long quantity,
        bool singleton, long previousLocationId, long previousQuantity, bool removed = false) =>
        new(itemId, typeId, type?.GroupId ?? 0, type?.CategoryId ?? 0, ownerId, locationId, flag, quantity, singleton,
            previousLocationId, previousQuantity, Created: false, Removed: removed);

    private static LpStorePurchaseRefusedException Refused(string code) => new(code);
}
