using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;

namespace Eve.Host;

public sealed class IndustryInventoryChangePublisher(IService inner, IndustryMonitorRpcService monitors) : IService, IBoundObjectReleaseHandler, IShipInventoryBinding
{
    private static readonly HashSet<string> MutationMethods = new(StringComparer.Ordinal)
    {
        "Add",
        "MultiAdd",
        "MultiMerge",
        "StackAll",
        "StripFitting",
        "RepackageItems",
    };

    internal IService InnerService => inner;

    public string Name => inner.Name;
    public bool HasMethod(string method) => inner.HasMethod(method);

    public bool IsShipInventory(string oid, ClientSession session, long shipId) =>
        inner is IShipInventoryBinding inventory && inventory.IsShipInventory(oid, session, shipId);

    public bool IsSolarSystemInventory(string oid, ClientSession session, long solarSystemId) =>
        inner is IShipInventoryBinding inventory && inventory.IsSolarSystemInventory(oid, session, solarSystemId);

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        var result = await inner.CallAsync(call);
        if (MutationMethods.Contains(call.Method))
            await monitors.InventoryChangedAsync(call.Session, call.Cancellation);
        return result;
    }

    public void OnBoundObjectReleased(string oid, ClientSession? session)
    {
        if (inner is IBoundObjectReleaseHandler releaseHandler)
            releaseHandler.OnBoundObjectReleased(oid, session);
    }
}
