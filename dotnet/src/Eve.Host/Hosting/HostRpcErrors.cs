using Eve.Corporations;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host;

internal static class HostRpcErrors
{
    public static MachoError? Map(Exception exception) => exception switch
    {
        CorporationError error => MapCorporation(error.Code),
        _ => null,
    };

    private static MachoError MapCorporation(string code) => code switch
    {
        "CORPORATION_ACCESS_DENIED" => MachoErrors.UserError("CrpAccessDenied",
            ("reason", Py.Tuple(new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles")))),
        "CORPORATION_NAME_REQUIRED" => MachoErrors.UserError("EnterCorporationName"),
        "BILL_NOT_PAYABLE" => MachoErrors.CustomNotify("This bill cannot be paid."),
        "CORPORATION_LABEL_INVALID" => MachoErrors.CustomNotify("The corporation label is invalid."),
        "CORPORATION_BULK_ARGUMENT_INVALID" or "CORPMGR_BULK_ARGUMENT_INVALID" =>
            MachoErrors.CustomNotify("The corporation request contains invalid arguments."),
        "CORPORATION_INVALID_VOTE_ARGUMENT" => MachoErrors.CustomNotify("The corporation vote request is invalid."),
        _ => MachoErrors.CustomNotify($"Corporation operation refused ({code})."),
    };
}
