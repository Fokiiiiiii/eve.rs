namespace Eve.Market.Tests;

public class MatchingTests
{
    [Theory]
    [InlineData(false, 10)]
    [InlineData(true, 12)]
    public void A_sell_uses_its_quoted_price_for_player_bids_and_the_book_price_for_npc_bids(bool npc, int price)
    {
        var location = new MarketLocation(10, 1, 100, 1000);
        var topology = new MarketTopology([]);
        var bid = new MarketOrder(1, 34, true, 12m, 10, 10, 1, -1, location, 0, 1, npc);

        var fill = Assert.Single(MarketMatching.Plan([bid], topology, 34, false, location, 10m, 8, -1, 1));

        Assert.Equal(8m * price, fill.GrossAmount);
    }

    [Fact]
    public void Matching_merges_seed_and_player_prices_then_issue_time_and_id_and_respects_minimum_volume_and_expiry()
    {
        var topology = new MarketTopology([(1,2),(2,3)]);
        var here = new MarketLocation(10,1,100,1000);
        var away = new MarketLocation(20,2,100,1000);
        const long now = 100000000;
        MarketOrder Order(long id,decimal price,long remaining,bool bid = false,long min = 1) =>
            new(id,34,bid,price,remaining,remaining,min,32767,here,now,90);
        var seed = Order(9,10,2) with { IsNpc=true,IssuedMs=0,Duration=0 };
        var player = Order(4,10,3);
        var askElsewhere = Order(1,10,5) with { Location=away };
        var expensive = Order(5,11,2);
        var expired = Order(2,1,100) with { Duration=1,IssuedMs=now-86400000 };
        var otherRegion = Order(3,1,100) with { Location=here with { RegionId=2000 } };
        var fills = MarketMatching.Plan([askElsewhere,seed,player,expensive,expired,otherRegion],topology,34,true,here,10,6,32767,now);
        // Q5: the seed is the oldest (issued at 0); the two issued now are taken by id: 1 before 4
        Assert.Equal([9L,1L],fills.Select(f => f.Order.Id));
        Assert.Equal([2L,4L],fills.Select(f => f.Quantity));
        Assert.Equal(60m,fills.Sum(f => f.GrossAmount));
        Assert.Equal(3,player.VolumeRemaining); // a plan does not mutate its input book
        Assert.Equal([9L,4L],MarketMatching.Plan([seed,player,askElsewhere],topology,34,true,here,10,20,-1,now).Select(f => f.Order.Id)); // Q5: oldest first; the station-range buy takes no away ask
        var largeBid = Order(1,12,10,true,8);
        var smallRemainder = Order(2,11,3,true,8);
        Assert.Empty(MarketMatching.Plan([largeBid],topology,34,false,here,10,7,-1,now));
        Assert.Equal(3,Assert.Single(MarketMatching.Plan([largeBid,smallRemainder],topology,34,false,here,10,7,-1,now)).Quantity);
        Assert.Empty(MarketMatching.Plan([smallRemainder],topology,34,false,here,10,2,-1,now));
        Assert.Equal(8,Assert.Single(MarketMatching.Plan([largeBid,smallRemainder],topology,34,false,here,10,8,-1,now)).Quantity);
        Assert.Throws<ArgumentOutOfRangeException>(() => MarketMatching.Plan([],topology,34,true,here,10,0,-1,now));
    }
}
