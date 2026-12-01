using Xunit;

namespace Eve.Crimewatch.Tests;

public class PlayerBountySplitTests
{
    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 1)]
    [InlineData(3, 1, 3)]
    [InlineData(5, 3, 3)]
    public void Every_cent_is_paid_once_without_zero_value_jobs(int cents, int finalBlowCents, int recipients)
    {
        var shares = PlayerBountyStore.SplitPayout(cents / 100m, 1, [2, 1, 3, 2]).ToArray();
        Assert.Equal(recipients, shares.Length);
        Assert.Equal((1L, finalBlowCents / 100m), shares[0]);
        Assert.All(shares, share => Assert.True(share.Amount > 0));
        Assert.Equal(cents / 100m, shares.Sum(share => share.Amount));
    }
}
