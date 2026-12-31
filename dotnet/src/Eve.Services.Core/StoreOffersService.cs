using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

/// <summary>
/// storeManager catalog reads and buy_offer dispatch to a settlement provider. The reader returns the existing GameStore
/// newEdenStore authority snapshot; absent stores use the empty catalog.
/// </summary>
public sealed class StoreOffersService(
    Func<CancellationToken, ValueTask<JsonObject?>> readStoreState,
    Func<StoreOfferPurchaseRequest, CancellationToken, ValueTask<PyValue>>? purchaseOffer = null,
    Func<long, JsonObject, bool>? supportsPurchase = null) : IService
{
    private const long DefaultStoreId = 4;
    private readonly Func<CancellationToken, ValueTask<JsonObject?>> readStoreState =
        readStoreState ?? throw new ArgumentNullException(nameof(readStoreState));

    public string Name => "storeManager";

    public bool HasMethod(string method) => method is
        "get_offers" or "GetOffers" or
        "get_categories" or "GetCategories" or
        "get_products" or "GetProducts" or
        "can_purchase_offer" or "CanPurchaseOffer" or
        "buy_offer";

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        if (!HasMethod(call.Method))
            return PyNone.Instance;

        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Method == "buy_offer")
            return await PurchaseAsync(call).ConfigureAwait(false);

        var state = await readStoreState(call.Cancellation).ConfigureAwait(false);
        var storeId = call.Method is "can_purchase_offer" or "CanPurchaseOffer"
            ? PositiveId(call.Kwarg("store_id"), DefaultStoreId)
            : PositiveId(call.Arg(0), DefaultStoreId);
        var store = (state?["stores"] as JsonObject)?[storeId.ToString(CultureInfo.InvariantCulture)] as JsonObject;

        return call.Method switch
        {
            "get_offers" or "GetOffers" => Offers(store?["offers"] as JsonArray, storeId, state),
            "get_categories" or "GetCategories" => List(store?["categories"]),
            "get_products" or "GetProducts" => List(store?["products"]),
            "can_purchase_offer" or "CanPurchaseOffer" => PurchaseAvailability(state, store, call.Arg(0), storeId),
            _ => PyNone.Instance,
        };
    }

    private async ValueTask<PyValue> PurchaseAsync(ServiceCall call)
    {
        if (purchaseOffer is null)
            return PyNone.Instance;
        var requestedStoreId = call.Kwarg("store_id");
        var storeId = requestedStoreId is null ? DefaultStoreId : PositiveId(requestedStoreId, 0);
        var state = await readStoreState(call.Cancellation).ConfigureAwait(false);
        var store = (state?["stores"] as JsonObject)?[storeId.ToString(CultureInfo.InvariantCulture)] as JsonObject;
        var offer = FindOffer(store?["offers"] as JsonArray, call.Arg(0));
        if (offer is null || !HasValidProducts(offer))
            return PyNone.Instance;
        if (!Purchasable(state, storeId, offer))
            return PyNone.Instance;

        if (call.Session.UserId is not { } authenticatedUserId || authenticatedUserId <= 0)
            throw new UnauthorizedAccessException("An authenticated account is required to buy a store offer.");
        if (call.Session.CharacterId is not { } authenticatedCharacterId || authenticatedCharacterId <= 0)
            throw new UnauthorizedAccessException("An authenticated character is required to buy a store offer.");
        var request = new StoreOfferPurchaseRequest(
            authenticatedCharacterId,
            call.Arg(0),
            call.Arg(1),
            call.Arg(2),
            call.Kwarg("from_character_id") ?? new PyInt(authenticatedCharacterId),
            call.Kwarg("to_character_id") ?? PyNone.Instance,
            call.Kwarg("message") ?? PyNone.Instance,
            call.Kwarg("is_game_time") ?? PyBool.False,
            requestedStoreId ?? new PyInt(DefaultStoreId))
        {
            AuthenticatedUserId = authenticatedUserId,
            OperationId = call.CallId,
            SessionId = call.Session.SessionId,
            AfterResponse = call.Session.AfterResponse,
            Products = OfferProducts(offer),
            OfferData = (JsonObject)offer.DeepClone(),
            CentsPerPlex = PositiveId((state?["config"] as JsonObject)?["centsPerPlex"], 0),
            ThirdPartyGoodsId = ToPyValue((offer["thirdpartyinfo"] as JsonObject)?["goodsid"]),
        };
        var result = await purchaseOffer(request, call.Cancellation).ConfigureAwait(false);
        if (!JsSemantics.Truthy(result))
            return PyNone.Instance;

        return result;
    }

    private static bool HasValidProducts(JsonObject offer) =>
        offer["products"] is JsonArray { Count: > 0 } products &&
        products.All(product =>
            product is JsonObject item &&
            PositiveId(item["id"], 0) > 0 &&
            PositiveId(item["typeId"], 0) > 0 &&
            PositiveId(item["quantity"], 0) > 0);

    private static PyValue OfferProducts(JsonObject? offer) =>
        offer?["products"] is JsonArray products
            ? new PyList([.. products.Select(ToPyValue)])
            : new PyList([]);



    private static PyValue List(JsonNode? node) => node is JsonArray values
        ? new PyList([.. values.Select(ToPyValue)])
        : new PyList([]);

    private PyValue Offers(JsonArray? offers, long storeId, JsonObject? state)
    {
        if (offers is null)
            return new PyList([]);

        return new PyList([.. offers.Select(node =>
        {
            if (node is not JsonObject offer)
                return ToPyValue(node);

            var visible = (JsonObject)offer.DeepClone();
            if (!visible.ContainsKey("imageUrl"))
                visible["imageUrl"] = null;
            // the client indexes offer["label"] and takes None for an offer without one
            if (!visible.ContainsKey("label"))
                visible["label"] = null;
            visible["canPurchase"] = Purchasable(state, storeId, offer);
            return ToPyValue(visible);
        })]);
    }

    private PyValue PurchaseAvailability(JsonObject? state, JsonObject? store, PyValue requestedValue, long storeId)
    {
        var storeDisabled = (state?["config"] as JsonObject)?["enabled"] is JsonValue enabledValue &&
            enabledValue.TryGetValue<bool>(out var enabled) && !enabled;
        var offer = storeDisabled ? null : FindOffer(store?["offers"] as JsonArray, requestedValue);
        var canPurchase = offer is not null && Purchasable(state, storeId, offer);
        var offerId = offer is null ? 0 : PositiveId(offer["id"], 0);
        var storeOfferValue = offer?["storeOfferID"];
        var storeOfferId = JsTruthy(storeOfferValue) ? JsString(storeOfferValue) : null;

        return Py.Dict(
            ("canPurchase", canPurchase ? PyBool.True : PyBool.False),
            ("offerID", canPurchase ? new PyInt(offerId) : PyNone.Instance),
            ("storeOfferID", canPurchase && storeOfferId is not null ? new PyStr(storeOfferId) : PyNone.Instance),
            ("purchaseLimitedReason", canPurchase ? PyNone.Instance : new PyStr(storeDisabled ? "store_disabled" : offer is null ? "offer_unavailable" : "payment_unavailable")));
    }

    private bool Purchasable(JsonObject? state, long storeId, JsonObject offer)
    {
        var enabled = (state?["config"] as JsonObject)?["enabled"] is not JsonValue enabledValue ||
            !enabledValue.TryGetValue<bool>(out var value) || value;
        var offerEnabled = offer["canPurchase"] is JsonValue canPurchaseValue &&
            canPurchaseValue.TryGetValue<bool>(out var canPurchase) && canPurchase;
        return enabled && offerEnabled && purchaseOffer is not null && (supportsPurchase?.Invoke(storeId, offer) ?? true);
    }

    private static JsonObject? FindOffer(JsonArray? offers, PyValue requestedValue)
    {
        var raw = JsString(requestedValue).Trim();
        if (raw.Length == 0)
            return null;

        var lookup = raw.StartsWith("VEVC-", StringComparison.OrdinalIgnoreCase) ? raw[5..] : raw;
        var numericId = PositiveId(new PyStr(lookup), 0);
        foreach (var node in offers ?? [])
        {
            if (node is not JsonObject offer)
                continue;

            var offerId = PositiveId(offer["id"], 0);
            var storeOfferValue = offer["storeOfferID"];
            var storeOfferId = JsTruthy(storeOfferValue) ? JsString(storeOfferValue).Trim() : string.Empty;
            if ((numericId > 0 && offerId == numericId) ||
                (storeOfferId.Length > 0 && storeOfferId.Equals(lookup, StringComparison.OrdinalIgnoreCase)) ||
                (offerId > 0 && $"VEVC-{offerId}".Equals(raw, StringComparison.OrdinalIgnoreCase)) ||
                (storeOfferId.Length > 0 && $"VEVC-{storeOfferId}".Equals(raw, StringComparison.OrdinalIgnoreCase)))
                return offer;
        }

        return null;
    }

    private static long PositiveId(PyValue? value, long fallback)
    {
        var number = JsSemantics.ToNumber(value);
        return double.IsFinite(number) && number > 0 && number == Math.Truncate(number) && number < long.MaxValue
            ? (long)number
            : fallback;
    }

    private static long PositiveId(JsonNode? node, long fallback) =>
        PositiveId(node is null ? PyNone.Instance : ToPyValue(node), fallback);

    private static string JsString(PyValue value) => value switch
    {
        var text when Eve.Macho.JsSemantics.StringValue(text) is not null => Eve.Macho.JsSemantics.StringValue(text)!,
        PyInt number => number.Value.ToString(CultureInfo.InvariantCulture),
        PyLong number => number.Value.ToString(CultureInfo.InvariantCulture),
        PyReal number => number.Value.ToString("G", CultureInfo.InvariantCulture),
        PyBool boolean => boolean.Value ? "true" : "false",
        _ => string.Empty,
    };

    private static string JsString(JsonNode? node) => ToPyValue(node) is PyStr text
        ? text.Value
        : ToPyValue(node) switch
        {
            PyInt number => number.Value.ToString(CultureInfo.InvariantCulture),
            PyLong number => number.Value.ToString(CultureInfo.InvariantCulture),
            PyReal number => number.Value.ToString("G", CultureInfo.InvariantCulture),
            PyBool boolean => boolean.Value ? "true" : "false",
            _ => string.Empty,
        };

private static bool JsTruthy(JsonNode? node)
    {
        if (node is null)
            return false;
        if (node is JsonObject or JsonArray)
            return true;
        if (node is not JsonValue value)
            return false;
        if (value.TryGetValue<bool>(out var boolean))
            return boolean;
        if (value.TryGetValue<string>(out var text))
            return text.Length > 0;
        if (value.TryGetValue<int>(out var integer))
            return integer != 0;
        if (value.TryGetValue<long>(out var longInteger))
            return longInteger != 0;
        if (value.TryGetValue<double>(out var real))
            return real != 0 && !double.IsNaN(real);
        if (value.TryGetValue<decimal>(out var decimalValue))
            return decimalValue != 0;
        return true;
    }

    private static PyValue ToPyValue(JsonNode? node)
    {
        if (node is JsonObject obj)
            return new PyDict([.. obj.Select(entry => new KeyValuePair<PyValue, PyValue>(new PyStr(entry.Key), ToPyValue(entry.Value)))]);
        if (node is JsonArray array)
            return new PyList([.. array.Select(ToPyValue)]);
        if (node is not JsonValue value)
            return PyNone.Instance;
        if (value.TryGetValue<string>(out var text))
            return new PyStr(text);
        if (value.TryGetValue<bool>(out var boolean))
            return boolean ? PyBool.True : PyBool.False;
        if (value.TryGetValue<int>(out var integer))
            return Py.Number(integer);
        if (value.TryGetValue<long>(out var longInteger))
            return Py.Number(longInteger);
        if (value.TryGetValue<double>(out var real))
            return Py.Number(real);
        if (value.TryGetValue<decimal>(out var decimalValue))
            return Py.Number((double)decimalValue);
        return PyNone.Instance;
    }
}

/// <summary>The authenticated caller and exact positional fields for one storeManager.buy_offer settlement.</summary>
/// <remarks>
/// The Host provider must use the full request, including GameTime, as its durable idempotency identity;
/// validate Sender against AuthenticatedCharacterId; and return the provider response only after atomic
/// currency debit and product fulfillment have committed.
/// </remarks>
public sealed record StoreOfferPurchaseRequest(
    long AuthenticatedCharacterId,
    PyValue Offer,
    PyValue Currency,
    PyValue Qty,
    PyValue Sender,
    PyValue Recipient,
    PyValue Message,
    PyValue GameTime,
    PyValue Store)
{
    public long AuthenticatedUserId { get; init; }

    /// <summary>Original ServiceCall.CallId; pair with AuthenticatedUserId and SessionId for idempotent settlement.</summary>
    public required PyValue OperationId { get; init; }

    /// <summary>The session that sent the call: the client counts its call ids from 1 again at every start.</summary>
    public long SessionId { get; init; }

    /// <summary>Run a committed purchase's queue update after the caller receives buy_offer.</summary>
    public Action<Action>? AfterResponse { get; init; }

    /// <summary>The offer JSON products array, preserved with id, typeId, quantity and optional display fields.</summary>
    public PyValue Products { get; init; } = new PyList([]);

    /// <summary>The trusted catalog offer used to derive price and fulfillment; client-supplied products are display data only.</summary>
    public JsonObject OfferData { get; init; } = new();

    /// <summary>The catalog's PLEX gateway conversion scale.</summary>
    public long CentsPerPlex { get; init; }

    /// <summary>The optional offer thirdpartyinfo.goodsid value, preserved for the Host fulfillment provider.</summary>
    public PyValue ThirdPartyGoodsId { get; init; } = PyNone.Instance;
}


public interface IRedeemCallbacks
{
    ValueTask<PyValue> GetRedeemTokensAsync(
        long authenticatedUserId,
        CancellationToken cancellationToken);

    ValueTask<PyValue> ClaimRedeemTokensAsync(
        long authenticatedUserId,
        PyValue tokens,
        long characterId,
        bool useHomeStation,
        CancellationToken cancellationToken);

    ValueTask ReverseRedeemAsync(
        long authenticatedUserId,
        PyValue itemId,
        CancellationToken cancellationToken);

    ValueTask TrashRedeemTokensAsync(
        long authenticatedUserId,
        PyValue tokens,
        CancellationToken cancellationToken);
}

[Service("userSvc")]
public sealed partial class RedeemService(IRedeemCallbacks callbacks, Func<long, CancellationToken, ValueTask<string?>>? readUserName = null, Func<long, CancellationToken, ValueTask<long?>>? readAccountCreateFileTime = null, Func<ServiceCall, CancellationToken, ValueTask<PyValue?>>? userRpcHandler = null, IMultipleTrainingCallbacks? multipleTraining = null)
{
    private readonly IRedeemCallbacks _callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
    private readonly IMultipleTrainingCallbacks? _multipleTraining = multipleTraining;

    /// <summary>
    /// Uses a re-sculpt certificate of an account's character (<c>ActivateCharacterReSculpt</c>): the item is consumed and the character's recustomization
    /// state is set. Answers false, and changes nothing, when the item is not such a certificate of one of the account's characters.
    /// </summary>
    public Func<long, ServiceCall, long, CancellationToken, ValueTask<bool>>? ActivateReSculpt { get; init; }

    [Method("GetRedeemTokens")]
    public async ValueTask<PyValue> GetRedeemTokens(ServiceCall call)
    {
        var tokens = await _callbacks.GetRedeemTokensAsync(AuthenticatedUserId(call), call.Cancellation).ConfigureAwait(false);
        return UserSvcCompatibility.RedeemTokenRowset(tokens);
    }

    [Method("ClaimRedeemTokens")]
    public ValueTask<PyValue> ClaimRedeemTokens(ServiceCall call)
    {
        var tokens = call.Arg(0);
        var characterId = PositiveId(call.Arg(1));
        var useHomeStation = call.Kwarg("useHomeStation") is { } homeStation && JsSemantics.Truthy(homeStation);
        return _callbacks.ClaimRedeemTokensAsync(
            AuthenticatedUserId(call),
            tokens,
            characterId,
            useHomeStation,
            call.Cancellation);
    }

    [Method("ReverseRedeem")]
    public async ValueTask<PyValue> ReverseRedeem(ServiceCall call)
    {
        await _callbacks.ReverseRedeemAsync(
            AuthenticatedUserId(call),
            call.Arg(0),
            call.Cancellation).ConfigureAwait(false);
        return PyBool.True;
    }

    [Method("TrashRedeemTokens")]
    public async ValueTask<PyValue> TrashRedeemTokens(ServiceCall call)
    {
        await _callbacks.TrashRedeemTokensAsync(
            AuthenticatedUserId(call),
            call.Arg(0),
            call.Cancellation).ConfigureAwait(false);
        return PyBool.True;
    }

    private static long AuthenticatedUserId(ServiceCall call) =>
        call.Session.UserId is { } userId && userId > 0
            ? userId
            : throw new UnauthorizedAccessException("An authenticated account is required to access redeeming items.");

    private static long PositiveId(PyValue value) => value switch
    {
        PyInt { Value: > 0 } id => id.Value,
        PyLong { Value: > 0 } id => id.Value,
        _ => throw new RpcArgumentException("A positive character ID is required."),
    };
}


public interface IVaultManagerCallbacks
{
    ValueTask<long> GetPlexBalanceAsync(long authenticatedUserId, CancellationToken cancellationToken);
}

[Service("vaultManager")]
public sealed partial class VaultManagerService(IVaultManagerCallbacks callbacks)
{
    private readonly IVaultManagerCallbacks _callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));

    [Method("get_account_balance")]
    public async ValueTask<PyValue> GetAccountBalance(ServiceCall call)
    {
        // the client sends the currency as a byte string (PyBytes), as its other text arguments (JsSemantics.StringValue)
        if (Eve.Macho.JsSemantics.StringValue(call.Arg(0)) != "PLX")
            throw new RpcArgumentException("Only PLX account balances are supported.");

        var authenticatedUserId = call.Session.UserId is { } userId && userId > 0
            ? userId
            : throw new UnauthorizedAccessException("An authenticated account is required to read the PLEX balance.");
        var balance = await _callbacks.GetPlexBalanceAsync(authenticatedUserId, call.Cancellation).ConfigureAwait(false);
        return new PyLong(balance);
    }
}
