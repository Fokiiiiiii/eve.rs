using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

public sealed class FastCheckoutServiceTests
{
    [Fact]
    public async Task Checkout_lists_catalog_packs_independently_of_payment_availability()
    {
        IService service = new FastCheckoutService(NewEdenStoreCatalog.Default);

        Assert.Equal(PyBool.False, await service.CallAsync(Call("IsFastCheckoutEnabledForUser")));
        Assert.Equal(PyBool.True, await service.CallAsync(Call("ClearFastCheckoutCacheForUser")));
        var offers = Assert.IsType<PyList>(Field(
            Assert.IsType<PyDict>(await service.CallAsync(Call("GetOffersForUser"))), "plex")).Items;
        Assert.Equal(9, offers.Count);
        var pack = Assert.IsType<PyObject>(offers[2]);
        Assert.Equal(new PyStr("util.KeyVal"), pack.Name);
        var fields = Assert.IsType<PyDict>(pack.Args);
        Assert.Equal(new PyInt(400300), Field(fields, "id"));
        Assert.Equal(new PyInt(400300), Field(fields, "offerID"));
        Assert.Equal(new PyStr("cash_plex_500_usd"), Field(fields, "storeOfferID"));
        Assert.Equal(new PyInt(500), Field(fields, "quantity"));
        Assert.Equal(new PyInt(100), Field(fields, "baseQuantity"));
        Assert.Equal(new PyInt(25), Field(fields, "price"));
        Assert.Equal(new PyList([new PyStr("plex"), new PyStr("popular")]), Field(fields, "tags"));
    }

    [Fact]
    public async Task Checkout_maps_optional_fields_and_defaults_from_each_offer()
    {
        var catalog = NewEdenStoreCatalog.Parse("""
            {"meta":{"schema":"eve.rs.new-eden-store.v1"},"config":{},"stores":{},"publicOffers":{},
             "fastCheckout":{"offers":[{"id":7,"quantity":34,"price":4.75,"highlight":false,"savings":5}]}}
            """);
        IService service = new FastCheckoutService(catalog);
        var offers = Assert.IsType<PyDict>(await service.CallAsync(Call("GetOffersForUser")));
        var pack = Assert.IsType<PyObject>(Assert.Single(Assert.IsType<PyList>(Field(offers, "plex")).Items));
        var fields = Assert.IsType<PyDict>(pack.Args);
        Assert.Equal(new PyInt(34), Field(fields, "baseQuantity"));
        Assert.Equal(new PyReal(4.75), Field(fields, "price"));
        Assert.Equal(new PyStr("USD"), Field(fields, "currency"));
        Assert.Empty(Assert.IsType<PyList>(Field(fields, "tags")).Items);
        Assert.Same(PyNone.Instance, Field(fields, "imageUrl"));
        Assert.Equal(PyBool.False, Field(fields, "highlight"));
        Assert.Equal(new PyInt(5), Field(fields, "savings"));
    }

    [Theory]
    [InlineData("IsFastCheckoutEnabledForUser")]
    [InlineData("ClearFastCheckoutCacheForUser")]
    [InlineData("GetTestingConfiguration")]
    [InlineData("GetOffersForUser")]
    public async Task Fixed_fast_checkout_reads_refuse_client_arguments(string method)
    {
        IService service = new FastCheckoutService(NewEdenStoreCatalog.Default);
        foreach (var call in new[]
        {
            new ServiceCall { Method = method, Args = [new PyInt(42)], Session = new ClientSession() },
            new ServiceCall { Method = method, Args = [], Kwargs = Py.Dict(("userID", new PyInt(42))), Session = new ClientSession() },
        })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal("FAST_CHECKOUT_ARGUMENTS_INVALID", error.Error.UserErrorMessage);
        }
    }

    [Fact]
    public async Task Buy_offer_fails_closed_even_for_a_valid_offer()
    {
        IService service = new FastCheckoutService(NewEdenStoreCatalog.Default);
        var exception = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await service.CallAsync(new ServiceCall
            {
                Method = "BuyOffer",
                Args = [],
                Kwargs = Py.Dict(("offer", Py.KeyVal(("id", new PyInt(400100)))), ("password", new PyStr("ignored"))),
                Session = new ClientSession { CharacterId = 100, UserId = 9001 },
                CallId = new PyInt(77),
            }));

        Assert.Equal("FAST_CHECKOUT_UNAVAILABLE", exception.Error.UserErrorMessage);
    }

    private static ServiceCall Call(string method) => new()
    {
        Method = method,
        Args = [],
        Session = new ClientSession { CharacterId = 100, UserId = 9001 },
    };

    private static PyValue Field(PyDict dict, string name) =>
        dict.Entries.Single(entry => JsSemantics.StringValue(entry.Key) == name).Value;
}
