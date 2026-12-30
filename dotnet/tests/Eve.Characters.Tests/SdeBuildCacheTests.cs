using System.Reflection;
using Eve.Sde;

namespace Eve.Characters.Tests;

public sealed class SdeBuildCacheTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Abandoned_failed_load_is_replaced(bool summaries, bool cancelLoad)
    {
        if (summaries)
            await CheckAbandonedLoad<SdeTypeSummary>(summaries, cancelLoad);
        else
            await CheckAbandonedLoad<SdeRow>(summaries, cancelLoad);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Canceling_one_waiter_preserves_the_active_shared_load(bool summaries)
    {
        if (summaries)
            await CheckActiveLoad<SdeTypeSummary>(summaries);
        else
            await CheckActiveLoad<SdeRow>(summaries);
    }

    private static object NewCache() =>
        Activator.CreateInstance(typeof(SdeReader).GetNestedType("SdeBuildCache", BindingFlags.NonPublic)!, nonPublic: true)!;

    private static Task<IReadOnlyList<T>> Read<T>(
        object cache, bool summaries, Func<Task<IReadOnlyList<T>>> load, CancellationToken token)
    {
        var method = cache.GetType().GetMethod(summaries ? "ReadSummariesAsync" : "ReadAsync")!;
        object?[] args = summaries ? ["sde", 1L, load, token] : ["sde", 1L, "types", load, token];
        return (Task<IReadOnlyList<T>>)method.Invoke(cache, args)!;
    }

    private static async Task CheckAbandonedLoad<T>(bool summaries, bool cancelLoad)
    {
        var cache = NewCache();
        var initial = new TaskCompletionSource<IReadOnlyList<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyList<T> replacement = new List<T>();
        var calls = 0;
        Task<IReadOnlyList<T>> Load() => ++calls == 1 ? initial.Task : Task.FromResult(replacement);

        using var waiter = new CancellationTokenSource();
        var abandoned = Read(cache, summaries, Load, waiter.Token);
        Assert.Equal(1, calls);
        waiter.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.False(initial.Task.IsCompleted);

        if (cancelLoad)
        {
            initial.SetCanceled();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initial.Task);
        }
        else
        {
            initial.SetException(new InvalidOperationException("synthetic load failure"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => initial.Task);
        }

        Assert.Same(replacement, await Read(cache, summaries, Load, CancellationToken.None));
        Assert.Same(replacement, await Read(cache, summaries, Load, CancellationToken.None));
        Assert.Equal(2, calls);
    }

    private static async Task CheckActiveLoad<T>(bool summaries)
    {
        var cache = NewCache();
        var initial = new TaskCompletionSource<IReadOnlyList<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyList<T> result = new List<T>();
        var calls = 0;
        Task<IReadOnlyList<T>> Load()
        {
            calls++;
            return initial.Task;
        }

        using var waiter = new CancellationTokenSource();
        var abandoned = Read(cache, summaries, Load, waiter.Token);
        var active = Read(cache, summaries, Load, CancellationToken.None);
        Assert.Equal(1, calls);
        waiter.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.False(initial.Task.IsCompleted);

        initial.SetResult(result);
        Assert.Same(result, await active);
        Assert.Same(result, await Read(cache, summaries, Load, CancellationToken.None));
        Assert.Equal(1, calls);
    }
}
