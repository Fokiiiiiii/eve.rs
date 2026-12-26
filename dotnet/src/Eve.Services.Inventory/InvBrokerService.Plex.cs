using Eve.Inventory;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Inventory;

public sealed record PlexInventoryTransfer(long EntryId, long ItemId, ItemChanged? Change = null, string? Error = null,
    NpcCorporationOffice? Office = null);

public sealed partial class InvBrokerService
{
    public Func<ServiceCall, bool, Task<PlexInventoryTransfer>>? TransferPlexAsync { get; set; }
    public Action<string, Action>? DelayPlexResult { get; set; }

    [Method("DepositPlexToVault")]
    public ValueTask<PyValue> DepositPlexToVault(ServiceCall call) => CompletePlexTransferAsync(call, deposit: true);

    [Method("WithdrawPlexFromVault")]
    public ValueTask<PyValue> WithdrawPlexFromVault(ServiceCall call) => CompletePlexTransferAsync(call, deposit: false);

    private async ValueTask<PyValue> CompletePlexTransferAsync(ServiceCall call, bool deposit)
    {
        using var access = PgItemStore.AuthorizeSecureContainerItems(call.Session.SecureContainerGrants());
        var result = TransferPlexAsync is { } transfer
            ? await transfer(call, deposit)
            : new PlexInventoryTransfer(0, 0, Error: deposit ? "PlexDepositInternalError" : "PlexWithdrawalInternalError");
        if (result.Change is { } change)
        {
            await statics.EnsureTypesAsync([change.After.TypeId], call.Cancellation);
            if (deposit)
                ShipNotifications.SendItemChange(call.Session, change, DogmaRow);
            else
            {
                var wireChange = result.Office is { } office ? ProjectOfficeChange(change, office) : change;
                call.Session.AfterResponse(() => ShipNotifications.SendItemChange(call.Session, wireChange, DogmaRow));
                if (result.Office is not null)
                    await NotifyCorporationHangarObserversAsync([change], call.Session);
            }
        }

        var reference = result.EntryId > 0
            ? result.EntryId.ToString(System.Globalization.CultureInfo.InvariantCulture) : Guid.NewGuid().ToString("N");
        var answer = new PyStr(reference);
        Action notice = result.Error is { } error
            ? () => call.Session.SendNotification(deposit ? "OnPlexDepositFailed" : "OnPlexWithdrawFailed", "charid", new PyStr(error), answer)
            : deposit
                ? () => call.Session.SendNotification("OnPlexDeposited", "charid", answer)
                : () => call.Session.SendNotification("OnPlexItemAddedToInventory", "charid", InventoryWire.Id(result.ItemId), answer);
        call.Session.AfterResponse(() =>
        {
            if (DelayPlexResult is { } delay)
                delay(reference, notice);
            else
                notice();
        });
        return await CompleteInventoryRpcAsync(call, answer);
    }
}
