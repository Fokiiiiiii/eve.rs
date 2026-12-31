using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class BeyonceService
{
    /// <summary>The link of a CRAB, from a client's component call (<c>InitiateLink</c> and <c>InitiateLinkQuick</c> are one link in EVE.js); set by the composition.</summary>
    public Func<ClientSession, long, Task>? InitiateBeaconLink { get; set; }

    /// <summary>A call of the <c>mercenaryDen</c> component: the den, the method and its arguments; set by the composition.</summary>
    public Func<ClientSession, long, string, IReadOnlyList<PyValue>, CancellationToken, Task<PyValue>>? CallMercenaryDen { get; set; }

    public Func<ClientSession, long, string, IReadOnlyList<PyValue>, CancellationToken, Task<PyValue>>? CallSkyhook { get; set; }

    /// <summary>
    /// <c>CallComponentFromClient(itemID, componentName, methodName)</c> (eve-logic <c>remoteBallpark.CallComponentFromClient</c>): the host currently serves
    /// filament gates, CRAB linking and extraction from orbital skyhooks and mercenary dens; component calls without a host provider return None.
    /// </summary>
    [Method("CallComponentFromClient")]
    public async ValueTask<PyValue> CallComponentFromClient(ServiceCall call)
    {
        // the names are the client's Python strings (PyBytes on the wire) or string-table items (PyStr)
        if (!_binding.Owns(call) || WireRead.Number(call.Arg(0)) is not { } itemId || TextOf(call.Arg(1)) is not { } component || TextOf(call.Arg(2)) is not { } method)
        {
            return None;
        }
        if (component == "structureJumpBridge" && method == "GetJumpBridgeInfo" && space.ReadJumpBridgeInfo is { } bridge)
            return await bridge(call, (long)itemId);
        if (component == "filamentSpoolup" && method == "JumpThroughRandomFilamentGate" && space.JumpThroughFilament is { } jump)
            return await jump(call.Session, (long)itemId, call.Cancellation);
        if (component == "microJumpDriver" && method == "StartMicroJumpDriveForShip")
        {
            await space.StartMobileJumpAsync(call.Session, (long)itemId, call.Cancellation);
            return None;
        }
        if (component == "linkWithShip" && method is "InitiateLink" or "InitiateLinkQuick" && InitiateBeaconLink is { } link)
        {
            await link(call.Session, (long)itemId);
        }
        if (component == "orbitalSkyhook" && CallSkyhook is { } skyhook)
        {
            return await skyhook(call.Session, (long)itemId, method, [call.Arg(3), call.Arg(4)], call.Cancellation);
        }
        if (component == "mercenaryDen" && CallMercenaryDen is { } den)
        {
            return await den(call.Session, (long)itemId, method, [.. Enumerable.Range(3, 2).Select(call.Arg)], call.Cancellation);
        }
        return None;
    }

    private static string? TextOf(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyBytes bytes => System.Text.Encoding.UTF8.GetString(bytes.Value.Span),
        PyWString wide => wide.Value,
        _ => null,
    };
}
