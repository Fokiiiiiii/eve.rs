using System.Collections.Concurrent;
using Eve.Host.Modding;
using Eve.Services;
using Xunit;

namespace Eve.Host.Tests;

public sealed class ModPlayersOrderingTests
{
    [Fact]
    public async Task Reconnect_waits_for_the_previous_session_callbacks_without_blocking_other_characters()
    {
        var players = new ModPlayers(new CharacterSessions(), null!);
        var registrations = new ModRegistrations();
        var facet = players.For(registrations, null!);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<string>();
        var entries = 0;
        facet.OnEntered(async (player, _) =>
        {
            if (player.CharacterId != 100)
            {
                otherStarted.TrySetResult();
                return;
            }
            if (Interlocked.Increment(ref entries) == 1)
            {
                order.Enqueue("first");
                firstStarted.TrySetResult();
                await releaseFirst.Task;
            }
            else
            {
                order.Enqueue("second");
                secondStarted.TrySetResult();
            }
        });
        facet.OnLeft((_, _) =>
        {
            order.Enqueue("left");
            return Task.CompletedTask;
        });
        await registrations.ApplyAsync(CancellationToken.None);
        var first = new ClientSession();
        var second = new ClientSession();
        try
        {
            await players.OnCharacterEnteredAsync(first, 100, CancellationToken.None);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await players.OnCharacterLeavingAsync(first, 100, CancellationToken.None);
            await players.OnCharacterEnteredAsync(second, 100, CancellationToken.None);
            await players.OnCharacterEnteredAsync(new ClientSession(), 101, CancellationToken.None);
            await otherStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(secondStarted.Task.IsCompleted);
            releaseFirst.TrySetResult();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new[] { "first", "left", "second" }, order.ToArray());
        }
        finally
        {
            releaseFirst.TrySetResult();
            players.Stop();
        }
    }
}
