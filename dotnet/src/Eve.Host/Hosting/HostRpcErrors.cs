using Eve.Corporations;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host;

internal static class HostRpcErrors
{
    private const int UserErrorTypeId = 4;

    public static MachoError? Map(Exception exception) => exception switch
    {
        CorporationError error => MapCorporation(error.Code),
        ItemLockedException error => MachoErrors.UserError("ItemLocked",
            ("item", Py.Tuple(new PyInt(UserErrorTypeId), new PyInt(error.TypeId)))),
        Eve.Wallet.InsufficientFundsException => MachoErrors.CustomNotify("Not enough ISK."),
        _ => null,
    };

    private static MachoError? MapCorporation(string code) => code switch
    {
        "CORPORATION_ACCESS_DENIED" or "CUSTOM_CORPORATION_REQUIRED" or "MEMBER_NOT_FOUND" =>
            MachoErrors.UserError("CrpAccessDenied",
            ("reason", Py.Tuple(new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles")))),
        "OFFICE_STATION_REQUIRED" => MachoErrors.CustomNotify("A station or structure is required to access corporation offices."),
        "OFFICE_STATION_NOT_FOUND" => MachoErrors.CustomNotify("The station or structure for this corporation office no longer exists."),
        "CORPORATION_NAME_REQUIRED" => MachoErrors.UserError("EnterCorporationName"),
        "BILL_NOT_PAYABLE" => MachoErrors.CustomNotify("This bill cannot be paid."),
        "CORPORATION_LABEL_INVALID" => MachoErrors.CustomNotify("The corporation label is invalid."),
        "CORPORATION_BULK_ARGUMENT_INVALID" or "CORPMGR_BULK_ARGUMENT_INVALID" =>
            MachoErrors.CustomNotify("The corporation request contains invalid arguments."),
        "CORPORATION_INVALID_VOTE_ARGUMENT" => MachoErrors.CustomNotify("The corporation vote request is invalid."),
        _ => null,
    };
}
