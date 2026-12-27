using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

public sealed class ApproximateMissionRewardRulesTests
{
    [Fact]
    public void Mission_isk_uses_the_negotiation_bonus_and_cent_rounding()
    {
        Assert.Equal(100_000m, ApproximateMissionRewardRules.NegotiatedIskReward(100_000m, 0));
        Assert.Equal(110_000m, ApproximateMissionRewardRules.NegotiatedIskReward(100_000m, 2));
        Assert.Equal(105.01m, ApproximateMissionRewardRules.NegotiatedIskReward(100.01m, 1));
        Assert.Equal(125_000m, ApproximateMissionRewardRules.NegotiatedIskReward(100_000m, 5));
    }

    [Fact]
    public void Mission_isk_reads_the_negotiation_skill_not_the_connections_skill()
    {
        Assert.Equal(3356, ApproximateMissionRewardRules.NegotiationSkillTypeId);
        Assert.Equal(ResearchRules.NegotiationSkillTypeId, ApproximateMissionRewardRules.NegotiationSkillTypeId);
        Assert.NotEqual(AgentAccessRule.ConnectionsSkill, ApproximateMissionRewardRules.NegotiationSkillTypeId);
    }

    [Fact]
    public void Missing_courier_rewards_use_the_configured_level_estimate_and_negotiation_once()
    {
        var quote = ApproximateMissionRewardRules.Resolve(null, AgentMissionKindRules.TypeBasicAgent,
            "courier", 1, false, 2);

        Assert.Equal(15_180m, quote.RewardQuantity);
        Assert.Equal(18_700m, quote.BonusRewardQuantity);
        Assert.Equal(60L, quote.Terms.BonusIntervalMinutes!.Value);
        Assert.True(quote.IsEstimated);
    }

    [Fact]
    public async Task A_level_two_courier_offer_uses_negotiation_for_isk_and_security_and_connections_for_lp()
    {
        using var data = System.Text.Json.JsonDocument.Parse("""{"_key":2654,"courierMission":{"objectiveTypeID":2608,"objectiveQuantity":4}}""");
        var catalog = MissionStaticCatalog.FromRows(3720952, [new Eve.Sde.SdeRow(2654, data.RootElement)], []);
        var content = new Eve.Agents.AgentMissionContent(2654, 0, "", "courier", false);
        var agent = new MissionAgentPlace(30_000_001, 1_000_001, AgentLevel: 2,
            AgentTypeId: AgentMissionKindRules.TypeBasicAgent, MissionKind: "courier");

        var quote = await ApproximateMissionRewardRules.QuoteOfferAsync(catalog, content, agent, 1,
            (_, _) => Task.FromResult(3), (_, _, _) => Task.FromResult(2), _ => 0.5m, null, null, CancellationToken.None);

        Assert.Equal(34_500m, quote.RewardQuantity);
        Assert.Equal(42_550m, quote.BonusRewardQuantity);
        Assert.Equal(169L, quote.LoyaltyPoints);
    }

    [Fact]
    public void An_authored_mission_reward_wins_over_the_estimate_and_uses_negotiation_once()
    {
        var official = new MissionStaticReward(29, 100_000, 29, 200_000, 60);
        var quote = ApproximateMissionRewardRules.Resolve(official, AgentMissionKindRules.TypeBasicAgent,
            "courier", 1, false, 2);

        Assert.Equal(110_000m, quote.RewardQuantity);
        Assert.Equal(220_000m, quote.BonusRewardQuantity);
        Assert.False(quote.IsEstimated);
    }

    [Fact]
    public void An_authored_zero_reward_does_not_fall_back_to_an_estimate()
    {
        var official = new MissionStaticReward(29, 0, 29, 0, 60);
        var legacyFallback = new ApproximateMissionBasicReward(675_000, 0.028, 0.055);
        var quote = ApproximateMissionRewardRules.Resolve(official, AgentMissionKindRules.TypeBasicAgent,
            "courier", 4, false, 3, legacyFallback);

        Assert.Equal(0m, quote.RewardQuantity);
        Assert.Equal(0m, quote.BonusRewardQuantity);
        Assert.False(quote.IsEstimated);
    }

    [Fact]
    public void Career_agent_authored_rewards_remain_authoritative()
    {
        var official = new MissionStaticReward(29, 42_000, null, 0, null);
        var quote = ApproximateMissionRewardRules.Resolve(official, AgentMissionKindRules.TypeCareerAgent,
            "courier", 1, false, 0);

        Assert.Equal(42_000m, quote.RewardQuantity);
        Assert.False(quote.IsEstimated);
    }

    [Fact]
    public void Mission_cash_reward_defaults_are_configurable_by_kind_and_level()
    {
        var configured = new ApproximateMissionCashReward(25_000, 30_000, 75);
        var configuration = new ApproximateMissionRewardConfiguration(
            MissionCashRewards: new Dictionary<(string Kind, int Level), ApproximateMissionCashReward>
            {
                [("courier", 1)] = configured,
            });

        Assert.Equal(configured, configuration.MissionCashRewardFor("distribution", 1));
        Assert.Equal(new ApproximateMissionCashReward(13_800, 17_000, 60),
            ApproximateMissionRewardConfiguration.Default.MissionCashRewardFor("courier", 1));
    }

    [Fact]
    public void Other_agent_types_keep_their_existing_reward_path()
    {
        var quote = ApproximateMissionRewardRules.Resolve(null, AgentMissionKindRules.TypeCareerAgent,
            "courier", 1, false, 0);

        Assert.Equal(0m, quote.RewardQuantity);
        Assert.False(quote.IsEstimated);
    }


    [Fact]
    public void Mission_lp_uses_configured_security_division_and_security_connections_factors()
    {
        Assert.Equal(1_625.472m, ApproximateMissionRewardRules.LoyaltyPoints(1_000m, 0.5m, 0.2m, 2));
    }

    [Fact]
    public void Mission_lp_factors_can_be_replaced_by_configuration()
    {
        var configuration = new ApproximateMissionRewardConfiguration(1.7m, 0.05m);

        Assert.Equal(1_584m, ApproximateMissionRewardRules.LoyaltyPoints(1_000m, 0.5m, 0.2m, 2, configuration));
    }

    [Theory]
    [InlineData("encounter", 1, 0.9, 0, 77)]
    [InlineData("encounter", 4, 0.7, 5, 2_020)]
    [InlineData("courier", 4, 0.9, 0, 532)]
    [InlineData("mining", 5, 0.5, 2, 2_370)]
    public void Mission_lp_uses_configured_kind_level_security_and_division_skill_values(
        string kind, int level, decimal security, int skillLevel, long expected)
    {
        Assert.Equal(expected, ApproximateMissionRewardRules.LoyaltyPoints(kind, level, security, skillLevel));
    }

    [Fact]
    public void Mission_lp_base_table_can_be_replaced()
    {
        var configuration = new ApproximateMissionRewardConfiguration(
            BaseLoyaltyPoints: new Dictionary<(string Kind, int Level), decimal> { [("encounter", 1)] = 100 });

        Assert.Equal(113, ApproximateMissionRewardRules.LoyaltyPoints("encounter", 1, 0.5m, 0, configuration));
        Assert.Equal(0, ApproximateMissionRewardRules.LoyaltyPoints("courier", 1, 0.5m, 0, configuration));
    }

    [Fact]
    public void Mission_lp_uses_displayed_security_precision_and_floor()
    {
        Assert.Equal(77, ApproximateMissionRewardRules.LoyaltyPoints("encounter", 1, 0.94m, 0));
        Assert.Equal(11, ApproximateMissionRewardRules.LoyaltyPoints("encounter", 1, 2.0m, 0));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 4)]
    [InlineData(5, 20)]
    public void Advanced_contracting_capacity_uses_the_configured_per_level_limit(int level, int additional)
    {
        Assert.Equal(additional, ApproximateContractLimitRules.AdditionalOutstandingContracts(level));
    }

    [Fact]
    public void Advanced_contracting_limit_can_be_replaced_by_configuration()
    {
        Assert.Equal(15, ApproximateContractLimitRules.AdditionalOutstandingContracts(5, new ApproximateContractLimitConfiguration(3)));
    }


    [Fact]
    public void Basic_mission_isk_and_standing_rewards_can_be_replaced_by_configuration()
    {
        var reward = new ApproximateMissionBasicReward(920_000, 0.031, 0.062);
        var configuration = new ApproximateMissionRewardConfiguration(
            BasicMissionRewards: new Dictionary<int, ApproximateMissionBasicReward> { [4] = reward });

        Assert.Equal(reward, configuration.BasicMissionRewardFor(4));
        Assert.Null(configuration.BasicMissionRewardFor(5));
        Assert.Equal(new ApproximateMissionBasicReward(675_000, 0.028, 0.055),
            ApproximateMissionRewardConfiguration.Default.BasicMissionRewardFor(4));
    }
}
