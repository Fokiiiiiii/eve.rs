namespace Eve.Market.Tests;

public class TopologyTests
{
    [Fact]
    public void A_book_uses_shortest_distances_for_shared_cached_and_unreachable_destinations()
    {
        var topology = new MarketTopology([(1,2),(2,3),(3,4),(1,4),(7,8)]);
        Assert.Equal(1,topology.Jumps(2,1));
        var distances = topology.DistancesFrom(1,[3,2,3,4,7,1,0]);
        Assert.Equal(new[] {2,1,1,32767,0,32767},new[] {3,2,4,7,1,0}.Select(id => distances[id]));
    }

    [Fact]
    public void Distances_and_range_special_cases_follow_the_reference()
    {
        var topology = new MarketTopology([(1,2),(2,3),(3,4),(1,2),(7,8)]);
        var here = new MarketLocation(10,1,100,1000);
        var sameSystem = new MarketLocation(11,1,100,1000);
        var neighbor = new MarketLocation(12,2,100,1000);
        var otherConstellation = new MarketLocation(13,3,200,1000);
        var otherRegion = new MarketLocation(14,4,300,2000);
        Assert.Equal(-1,topology.OrderDistance(here,here));
        Assert.Equal(0,topology.OrderDistance(here,sameSystem));
        Assert.Equal(3,topology.Jumps(1,4));
        Assert.Equal(3,topology.Jumps(4,1));
        Assert.Equal(32767,topology.Jumps(1,7));
        Assert.Equal(32767,topology.Jumps(0,0));
        Assert.True(topology.BidInRange(here,-1,here));
        Assert.False(topology.BidInRange(here,-1,sameSystem));
        Assert.True(topology.BidInRange(here,0,sameSystem));
        Assert.True(topology.BidInRange(here,4,neighbor));
        Assert.True(topology.BidInRange(here,4,otherConstellation));
        Assert.True(topology.BidInRange(here,2,otherConstellation));
        Assert.False(topology.BidInRange(here,2,otherRegion));
        Assert.True(topology.BidInRange(here,32767,otherConstellation));
        Assert.False(topology.BidInRange(here,32767,otherRegion));
        Assert.True(topology.AskInRange(neighbor,here,4));
        Assert.False(topology.AskInRange(otherRegion,here,32767));
        Assert.True(topology.AskInRange(default,here,32767)); // reference fallback when regional metadata is absent
        Assert.False(topology.BidInRange(default,32767,here));
    }

    [Fact]
    public void Four_jump_orders_cross_constellations_within_range_and_exclude_distant_systems()
    {
        var topology=new MarketTopology([(1,2),(2,3),(3,4),(4,5),(5,6)]);
        var origin=new MarketLocation(10,1,100,1000);
        var fourJumps=new MarketLocation(11,5,200,1000);
        var fiveJumps=new MarketLocation(12,6,100,1000);

        Assert.True(topology.BidInRange(origin,4,fourJumps));
        Assert.False(topology.BidInRange(origin,4,fiveJumps));
        Assert.True(topology.AskInRange(fourJumps,origin,4));
        Assert.False(topology.AskInRange(fiveJumps,origin,4));
        Assert.True(topology.BidInRange(origin,MarketRules.RangeEsiFourJumps,fourJumps));
        Assert.False(topology.BidInRange(origin,MarketRules.RangeEsiFourJumps,fiveJumps));
        Assert.Equal(4,MarketRules.RangeForClient(MarketRules.RangeEsiFourJumps));
    }

    [Fact]
    public void Structure_location_resolves_region_and_constellation_from_the_pinned_system_map()
    {
        var topology=new MarketTopology(
            [(10,11)],
            [(10,100,1000),(11,101,1000)]);

        Assert.Equal(new MarketLocation(9_000_000_001,10,100,1000),
            topology.StructureLocation(9_000_000_001,10));
        Assert.Null(topology.StructureLocation(9_000_000_001,12));
    }
}
