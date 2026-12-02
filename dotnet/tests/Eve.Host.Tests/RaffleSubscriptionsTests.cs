using Eve.Host.Persistence;
using Eve.Services;

namespace Eve.Host.Tests;

public sealed class RaffleSubscriptionsTests
{
    [Fact]
    public void Closing_and_reopening_details_keeps_only_current_raffle_subscriptions()
    {
        var subscriptions = new RaffleSubscriptions();
        var first = new ClientSession { SessionId = 1 };
        var second = new ClientSession { SessionId = 2 };
        for (var i = 1; i < 100; i++)
        {
            subscriptions.Subscribe(first, i);
            subscriptions.Unsubscribe(first, i);
        }
        Assert.Equal(0, subscriptions.ActiveRaffleCount);

        subscriptions.Subscribe(first, null);
        subscriptions.Subscribe(first, 100);
        subscriptions.Subscribe(first, 101);
        subscriptions.Subscribe(second, 100);
        var recipients = new Dictionary<long, ClientSession>();
        subscriptions.AddRecipients(100, recipients);
        Assert.Equal(2, recipients.Count);

        first.Close();
        subscriptions.Subscribe(first, 102);
        Assert.Equal(1, subscriptions.ActiveRaffleCount);
        recipients.Clear();
        subscriptions.AddRecipients(100, recipients);
        Assert.Same(second, Assert.Single(recipients).Value);
        second.Close();
        Assert.Equal(0, subscriptions.ActiveRaffleCount);
    }
}
