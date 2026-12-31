using Eve.Dungeons.Incursions;

namespace Eve.Dungeons.Tests;

public sealed class IncursionRewardRulesTests
{
    private static IncursionCrewMember Pilot(long id, long fleet = 1, bool capsule = false, bool cloaked = false) => new(id, fleet, capsule, cloaked);

    private static IncursionRefusal? RefusalOf(long id, IReadOnlyList<IncursionDecision> decisions) => decisions.Single(decision => decision.CharacterId == id).Refusal;

    [Theory]
    [InlineData(IncursionSiteRole.Staging, IncursionBand.HighSec, 5, 3_500_000, 400)]
    [InlineData(IncursionSiteRole.Staging, IncursionBand.NullSec, 6, 0, 0)]
    [InlineData(IncursionSiteRole.Vanguard, IncursionBand.HighSec, 0, 0, 0)]
    [InlineData(IncursionSiteRole.Vanguard, IncursionBand.HighSec, 1, 3_143_448, 423)]
    [InlineData(IncursionSiteRole.Vanguard, IncursionBand.HighSec, 20, 259_875, 35)]
    [InlineData(IncursionSiteRole.Vanguard, IncursionBand.HighSec, 21, 0, 0)]
    [InlineData(IncursionSiteRole.Vanguard, IncursionBand.LowSec, 5, 15_000_000, 2_000)]
    [InlineData(IncursionSiteRole.Headquarters, IncursionBand.HighSec, 10, 0, 0)]
    [InlineData(IncursionSiteRole.Mothership, IncursionBand.HighSec, 32, 0, 0)]
    public void Each_pilot_gets_the_row_of_the_number_of_pilots(IncursionSiteRole role, IncursionBand band, int pilots, long isk, long lp) =>
        Assert.Equal((isk, lp), IncursionRewardRules.GroupOf(role).AmountOf(band, pilots));

    [Fact]
    public void Every_kind_of_site_pays_someone_in_every_band_and_too_large_a_fleet_nothing()
    {
        foreach (var role in Enum.GetValues<IncursionSiteRole>())
            foreach (var band in Enum.GetValues<IncursionBand>())
            {
                var group = IncursionRewardRules.GroupOf(role);
                Assert.Contains(Enumerable.Range(1, 100), pilots => group.AmountOf(band, pilots) is { Isk: > 0, Lp: > 0 });
                Assert.Equal((0, 0), group.AmountOf(band, 200));
            }
        Assert.Equal("Nation Mining Colony", IncursionRewardRules.NameOf(5165));
    }

    [Fact]
    public void The_fleet_with_the_most_damage_is_paid_and_every_other_pilot_there_is_told_why_not()
    {
        IncursionContribution[] parts =
        [
            new(1, 1, 600, false), new(2, 1, 0, true), new(3, 1, 0.5, false), new(4, 2, 500, false), new(5, 0, 5_000, false), new(6, 1, 100, false), new(7, 1, 100, false),
            new(9, 1, 400, false), new(10, 2, 300, false),
        ];
        var decisions = IncursionRewardRules.Decide(parts, [Pilot(1), Pilot(2), Pilot(3), Pilot(4, 2), Pilot(5, 0), Pilot(6, capsule: true), Pilot(7, cloaked: true), Pilot(8), Pilot(10)]);

        Assert.Null(RefusalOf(1, decisions));
        Assert.Null(RefusalOf(2, decisions));
        Assert.Equal(IncursionRefusal.LowContribution, RefusalOf(3, decisions));
        Assert.Equal(IncursionRefusal.NotBestFleet, RefusalOf(4, decisions));
        Assert.Equal(IncursionRefusal.NotInFleet, RefusalOf(5, decisions));
        Assert.Equal(IncursionRefusal.ShipNotAllowed, RefusalOf(6, decisions));
        Assert.Equal(IncursionRefusal.Cloaked, RefusalOf(7, decisions));
        Assert.Equal(IncursionRefusal.LowContribution, RefusalOf(8, decisions));
        // the damage this one did was for the other fleet
        Assert.Equal(IncursionRefusal.LowContribution, RefusalOf(10, decisions));
        // the pilot who has left is not mentioned
        Assert.DoesNotContain(decisions, decision => decision.CharacterId == 9);
    }

    [Fact]
    public void Only_repairs_to_present_damage_dealers_in_the_winning_fleet_add_to_personal_contribution()
    {
        IncursionContribution[] parts =
        [
            new(1, 1, 1, false), new(2, 1, 1, false), new(3, 1, 1, false), new(4, 1, 1, false),
            new(5, 1, 0.25, false, new Dictionary<long, double> { [1] = 0.25, [2] = 0.5 }),
            new(6, 1, 0, false, new Dictionary<long, double> { [1] = 0.75, [3] = 10, [4] = 10, [7] = 10 }),
            new(7, 1, 0, false), new(8, 2, 3, false, new Dictionary<long, double> { [9] = 50 }), new(9, 2, 0.5, false),
        ];
        var decisions = IncursionRewardRules.Decide(parts,
            [Pilot(1), Pilot(2), Pilot(4, 2), Pilot(5), Pilot(6), Pilot(7), Pilot(8, 2), Pilot(9, 2)]);

        Assert.Null(RefusalOf(5, decisions));
        Assert.Equal(IncursionRefusal.LowContribution, RefusalOf(6, decisions));
        Assert.Equal(IncursionRefusal.NotBestFleet, RefusalOf(8, decisions));
    }

    [Fact]
    public void Of_two_equal_fleets_the_one_with_the_lower_id_is_paid()
    {
        var decisions = IncursionRewardRules.Decide([new(1, 8, 100, false), new(2, 3, 100, false)], [Pilot(1, 8), Pilot(2, 3)]);
        Assert.Equal(IncursionRefusal.NotBestFleet, RefusalOf(1, decisions));
        Assert.Null(RefusalOf(2, decisions));
    }
}
