using Eve.Marshal;

namespace Eve.Services;

public delegate ValueTask<PyValue> StaffActionAudit(
    ServiceCall call, string command, string target, Func<ValueTask<PyValue>> action);
