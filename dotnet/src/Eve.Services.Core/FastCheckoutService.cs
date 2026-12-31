using System.Text.Json.Nodes;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

/// <summary>The client-facing PLEX checkout endpoints; purchases stay disabled until a payment settlement provider exists.</summary>
[Service("FastCheckoutService")]
public sealed partial class FastCheckoutService(NewEdenStoreCatalog catalog)
{
    private readonly NewEdenStoreCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));

    [Method("IsFastCheckoutEnabledForUser")]
    public PyValue IsFastCheckoutEnabledForUser(ServiceCall call)
    {
        RequireNoArguments(call);
        return PyValue.Of(_catalog.FastCheckoutEnabled);
    }

    /// <summary>The server keeps no per-user fast-checkout cache, so there is nothing to clear: the answer is the client's acknowledgement.</summary>
    [Method("ClearFastCheckoutCacheForUser")]
    public PyValue ClearFastCheckoutCacheForUser(ServiceCall call)
    {
        RequireNoArguments(call);
        return PyBool.True;
    }

    [Method("GetTestingConfiguration")]
    public PyValue GetTestingConfiguration(ServiceCall call)
    {
        RequireNoArguments(call);
        return new PyTuple([
            PyValue.Of(_catalog.ChinaFunnelEnabled),
            new PyStr(_catalog.FakeBuyPlexOfferUrl),
            PyValue.Of(_catalog.UseShellExecuteToBuyPlexOffer),
        ]);
    }

    [Method("GetOffersForUser")]
    public PyValue GetOffersForUser(ServiceCall call)
    {
        RequireNoArguments(call);
        return Py.Dict(("plex", new PyList([.. _catalog.FastCheckoutOffers.OfType<JsonObject>().Select(Pack)])));
    }

    // FastCheckoutService.js:87-131; fastCheckoutClientService.py:108-145 reads the packs even when checkout is disabled.
    private static PyValue Pack(JsonObject offer)
    {
        var id = offer["id"]?.GetValue<long>() ?? 0;
        var quantity = offer["quantity"]?.GetValue<long>() ?? 0;
        var baseQuantity = offer["baseQuantity"]?.GetValue<long>() ?? 0;
        var tags = (offer["tags"] as JsonArray)?.OfType<JsonValue>()
            .Select(tag => tag.GetValue<string>()).Where(tag => tag.Length > 0).Select(tag => (PyValue)new PyStr(tag));
        List<(string, PyValue)> fields =
        [
            ("id", new PyInt(id)), ("offerID", new PyInt(id)),
            ("storeOfferID", new PyStr(offer["storeOfferID"]?.GetValue<string>() ?? "")),
            ("name", new PyStr(offer["name"]?.GetValue<string>() ?? $"Offer {id}")),
            ("price", Py.Number(offer["price"]?.GetValue<double>() ?? 0)),
            ("currency", new PyStr(offer["currency"]?.GetValue<string>() ?? "USD")),
            ("quantity", new PyInt(quantity)), ("baseQuantity", new PyInt(baseQuantity > 0 ? baseQuantity : quantity)),
            ("tags", new PyList([.. tags ?? []])),
            ("imageUrl", Py.JsonNodeToPyValue(offer["imageUrl"])),
        ];
        if (offer["savings"] is { } savings)
            fields.Add(("savings", Py.Number(savings.GetValue<double>())));
        if (offer["highlight"] is { } highlight)
            fields.Add(("highlight", PyValue.Of(highlight.GetValue<bool>())));
        return Py.KeyVal([.. fields]);
    }

    [Method("BuyOffer")]
    public ValueTask<PyValue> BuyOffer(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        throw MachoErrors.ThrowUserError("FAST_CHECKOUT_UNAVAILABLE");
    }

    private static void RequireNoArguments(ServiceCall call)
    {
        if (call.Args.Count != 0 || call.Kwargs is not PyNone)
            throw MachoErrors.ThrowUserError("FAST_CHECKOUT_ARGUMENTS_INVALID");
    }
}
