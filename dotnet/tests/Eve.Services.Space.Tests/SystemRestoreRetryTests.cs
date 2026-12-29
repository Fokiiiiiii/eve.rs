using Xunit;

namespace Eve.Services.Space.Tests;

public sealed class SystemRestoreRetryTests
{
    [Fact]
    public async Task Failed_restore_is_retried_without_another_entry()
    {
        using var stopping = new CancellationTokenSource();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var retry = new SystemRestoreRetry(_ => true, (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("unavailable");
            completed.TrySetResult();
            return Task.CompletedTask;
        }, (_, _) => { }, stopping.Token);

        retry.Request(1);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Retry_stops_when_the_system_becomes_empty()
    {
        using var stopping = new CancellationTokenSource();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var occupied = true;
        var attempts = 0;
        var retry = new SystemRestoreRetry(_ => Volatile.Read(ref occupied), (_, _) =>
        {
            Interlocked.Increment(ref attempts);
            failed.TrySetResult();
            throw new InvalidOperationException("unavailable");
        }, (_, _) => { }, stopping.Token);

        retry.Request(1);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Volatile.Write(ref occupied, false);
        await Task.Delay(1200);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Stopping_cancels_pending_retries()
    {
        using var stopping = new CancellationTokenSource();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var retry = new SystemRestoreRetry(_ => true, (_, _) =>
        {
            Interlocked.Increment(ref attempts);
            failed.TrySetResult();
            throw new InvalidOperationException("unavailable");
        }, (_, _) => { }, stopping.Token);

        retry.Request(1);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await stopping.CancelAsync();
        await Task.Delay(1200);
        Assert.Equal(1, attempts);
    }
}
