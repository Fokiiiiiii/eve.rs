using Eve.Services.Space;
using Xunit;

namespace Eve.Services.Space.Tests;

public sealed class EntityGatesTests
{
    [Fact]
    public async Task Waiters_remain_serialized_when_another_waiter_cancels()
    {
        var gates = new EntityGates();
        var first = await gates.EnterAsync(42, CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        var second = gates.EnterAsync(42, cancelled.Token);
        var third = gates.EnterAsync(42, CancellationToken.None);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.False(third.IsCompleted);
        Assert.Equal(1, gates.Count);
        first.Dispose();
        using var next = await third.WaitAsync(TimeSpan.FromSeconds(2));
        var fourth = gates.EnterAsync(42, CancellationToken.None);
        Assert.False(fourth.IsCompleted);
        next.Dispose();
        using var last = await fourth.WaitAsync(TimeSpan.FromSeconds(2));
        last.Dispose();
        Assert.Equal(0, gates.Count);
    }

    [Fact]
    public async Task Idle_entities_are_retired_without_blocking_other_entities()
    {
        var gates = new EntityGates();
        using var held = await gates.EnterAsync(1, CancellationToken.None);
        for (var id = 2; id < 1002; id++)
        {
            using var lease = await gates.EnterAsync(id, CancellationToken.None);
        }
        Assert.Equal(1, gates.Count);
        held.Dispose();
        Assert.Equal(0, gates.Count);
    }
}
