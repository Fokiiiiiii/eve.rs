using System.Reflection;
using Eve.Services.Space;
using Xunit;

namespace Eve.Services.Space.Tests;

public sealed class ShipBuffsConcurrencyTests
{
    [Fact]
    public async Task Effects_reads_wait_for_the_registry_update_lock()
    {
        var buffs = new ShipBuffs();
        var gate = typeof(ShipBuffs).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(buffs)!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (gate)
            {
                entered.Set();
                release.Wait();
            }
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(() =>
        {
            started.SetResult();
            return buffs.EffectsOf(1, 0);
        });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(100);
            Assert.False(reader.IsCompleted);
        }
        finally
        {
            release.Set();
        }
        await holder.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(await reader.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}
