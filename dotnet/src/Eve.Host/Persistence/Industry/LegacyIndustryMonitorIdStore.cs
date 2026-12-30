using System.Globalization;
using System.Text.Json.Nodes;
using Eve.GameStore;

namespace Eve.Host;

internal sealed class LegacyIndustryMonitorIdStore(GameStoreCache cache) : IIndustryMonitorIdStore
{
    public long ReadNextId()
    {
        var stored = cache.Read("industryRuntime", "/_meta/nextMonitorID").Data;
        return long.TryParse(stored?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }

    public void WriteNextId(long nextId)
    {
        var write = cache.Write("industryRuntime", "/_meta/nextMonitorID", JsonValue.Create(nextId));
        if (!write.Success)
            throw new InvalidOperationException($"Could not save next industry monitor ID: {write.ErrorMsg}");
    }

    internal static async Task RemoveLegacyMonitorsAsync(GameStoreCache store)
    {
        var removed = store.Remove("industryRuntime", "/monitors");
        if (removed.Success)
            await store.FlushTableAndWaitAsync("industryRuntime");
        else if (removed.ErrorMsg != "ENTRY_NOT_FOUND")
            throw new InvalidOperationException($"Could not remove legacy industry monitors: {removed.ErrorMsg}");
    }
}
