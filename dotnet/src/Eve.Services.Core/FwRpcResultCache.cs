using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

/// <summary>Shares the marshalled data for a faction warfare list across client sessions.</summary>
public sealed class FwRpcResultCache(Func<long> nowMs)
{
    private readonly object _gate = new();
    private Task<PyValue>? _result;

    public void Invalidate()
    {
        lock (_gate)
            _result = null;
    }

    public async ValueTask<PyValue> ReadAsync(Func<CancellationToken, ValueTask<PyValue>> read, CancellationToken cancellationToken)
    {
        Task<PyValue> result;
        lock (_gate)
        {
            if (_result is null || _result.IsFaulted || _result.IsCanceled)
                _result = LoadAsync(read);
            result = _result;
        }
        return await result.WaitAsync(cancellationToken);
    }

    private async Task<PyValue> LoadAsync(Func<CancellationToken, ValueTask<PyValue>> read) =>
        ObjectCaching.MethodResult(await read(CancellationToken.None), nowMs(), "1 minute", reuseEncodedPayload: true);
}
