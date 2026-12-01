using System.Net.Sockets;

namespace Eve.Host;

internal static class ListenerAccept
{
    internal static async ValueTask<T> WithRetryAsync<T>(Func<CancellationToken, ValueTask<T>> accept,
        CancellationToken stopping, Action<string>? log)
    {
        while (true)
        {
            stopping.ThrowIfCancellationRequested();
            try
            {
                return await accept(stopping);
            }
            catch (SocketException error) when (error.SocketErrorCode is
                SocketError.ConnectionAborted or SocketError.ConnectionReset or SocketError.ConnectionRefused or
                SocketError.OperationAborted or SocketError.TimedOut or SocketError.NetworkReset or
                SocketError.Interrupted or SocketError.TryAgain or SocketError.WouldBlock or
                SocketError.TooManyOpenSockets or SocketError.NoBufferSpaceAvailable or
                SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostDown or SocketError.HostUnreachable)
            {
                stopping.ThrowIfCancellationRequested();
                log?.Invoke($"accept failed ({error.SocketErrorCode}); retrying");
                await Task.Delay(100, stopping);
            }
        }
    }
}
