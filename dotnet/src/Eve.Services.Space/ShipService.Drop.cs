using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Space;

public sealed partial class ShipService
{
    /// <summary>
    /// The V24 <c>eveMisc.LaunchFromShip</c> path calls <c>ship.Drop</c>. Each launched item is keyed to its item id and returned in the per-item list
    /// the client consumes; launch refusals retain their UserError arguments in the per-item tuple.
    /// </summary>
    [Method("Drop")]
    public async ValueTask<PyValue> Drop(ServiceCall call)
    {
        if (containers is null || !_binding.Owns(call))
        {
            return None;
        }

        IReadOnlyList<PyValue> requests = call.Arg(0) switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => [],
        };
        var onBehalfOf = WireRead.Integer(call.Arg(1));
        var response = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var request in requests)
        {
            IReadOnlyList<PyValue> parts = request switch
            {
                PyTuple tuple => tuple.Items,
                PyList list => list.Items,
                _ => [request],
            };
            if (parts.Count == 0 || WireRead.Integer(parts[0]) is not { } itemId || itemId <= 0)
            {
                continue;
            }

            var quantity = parts.Count > 1 && WireRead.Integer(parts[1]) is { } requestedQuantity
                ? Math.Max(1, requestedQuantity)
                : 1;
            var values = new List<PyValue>();
            for (var launched = 0L; launched < quantity; launched++)
            {
                try
                {
                    if (await containers.LaunchFromShipAsync(call.Session, itemId, call.Cancellation, onBehalfOf) is not { } launchedId)
                    {
                        break;
                    }
                    values.Add(new PyLong(launchedId));
                }
                catch (MachoWrappedException error) when (error.Error.IsUserError)
                {
                    if (error.Error.Payload is PyObjectEx { Header: PyTuple { Items: [_, PyTuple arguments, ..] } })
                        values.Add(arguments);
                    break;
                }
            }
            response.Add(new(new PyLong(itemId), new PyList(values)));
        }

        return new PyDict(response);
    }
}
