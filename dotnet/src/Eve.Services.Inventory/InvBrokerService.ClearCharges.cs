using Eve.Fitting;
using Eve.Marshal;

namespace Eve.Services.Inventory;

public sealed partial class InvBrokerService
{
    public Func<ClientSession, long, int, CancellationToken, Task>? ClearFittedChargesAsync { get; set; }

    [Method("ClearCharges")]
    public async ValueTask<PyValue> ClearCharges(ServiceCall call)
    {
        GameMasterRoles.Require(call.Session, GameMasterRoles.Gml);
        if (ContextOf(call) is { Kind: Kind.Ship } context
            && call.Session.GetInt("shipid") == context.ItemId
            && WireRead.Integer(call.Arg(0)) is >= 0 and <= int.MaxValue and { } flag
            && Slots.IsSlotFlag((int)flag)
            && ClearFittedChargesAsync is { } clear)
            await clear(call.Session, context.ItemId, (int)flag, call.Cancellation);
        return None;
    }
}
