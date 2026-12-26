using Eve.Marshal;

namespace Eve.Services.Inventory;

public sealed partial class InvBrokerService
{
    public Func<ServiceCall, long, IReadOnlySet<long>?, Task<decimal?>>? AssetSafetySelectionPriceAsync { get; set; }

    [Method("GetPriceForItems")]
    public async ValueTask<PyValue> GetPriceForItems(ServiceCall call)
    {
        var ids = call.Arg(0) switch { PyList list => list.Items, PyTuple tuple => tuple.Items, _ => [] };
        var selected = ids.Select(IdOf).OfType<long>().ToHashSet();
        if (ContextOf(call) is not { Kind: Kind.AssetSafetyWrap } wrap
            || selected.Count == 0 || ids.Any(id => IdOf(id) is not > 0)
            || AssetSafetySelectionPriceAsync is not { } price
            || await price(call, wrap.ItemId, selected) is not { } fee)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        return Py.Number((double)fee);
    }
}
