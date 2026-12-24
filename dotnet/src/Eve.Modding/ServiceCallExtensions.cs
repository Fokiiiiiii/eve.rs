using Eve.Marshal;
using Eve.Services;

namespace Eve.Modding;

/// <summary>Helpers for the filters of <see cref="IModRpc"/>.</summary>
public static class ServiceCallExtensions
{
    /// <summary>The same call with other arguments, to pass on to the server.</summary>
    public static ServiceCall WithArgs(this ServiceCall call, IReadOnlyList<PyValue> args)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(args);
        return new ServiceCall
        {
            Method = call.Method,
            Args = args,
            Kwargs = call.Kwargs,
            Session = call.Session,
            CallId = call.CallId,
            BoundObjectId = call.BoundObjectId,
            BoundObjectParameters = call.BoundObjectParameters,
            Cancellation = call.Cancellation,
        };
    }
}
