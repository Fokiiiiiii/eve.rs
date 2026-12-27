using Eve.Agents;

namespace Eve.Services.Core;

/// <summary>Configurable approximations for missing mission LP bases and basic mission fallback rewards.</summary>
public sealed record ApproximateMissionBasicReward(long Isk, double AgentIncrease, double CorporationIncrease);

public sealed record ApproximateMissionCashReward(long Isk, long BonusIsk, int BonusIntervalMinutes);

public sealed record MissionRewardQuote(
    MissionStaticReward Terms,
    decimal RewardQuantity,
    decimal BonusRewardQuantity,
    bool IsEstimated)
{
    public static MissionRewardQuote FromSnapshot(AgentMissionRewards rewards) =>
        new(new MissionStaticReward(rewards.RewardTypeId, (long)rewards.RewardQuantity,
                rewards.BonusRewardTypeId, (long)rewards.BonusRewardQuantity, rewards.BonusIntervalMinutes),
            rewards.RewardQuantity, rewards.BonusRewardQuantity, false);

    public long RewardTypeId => Terms.RewardTypeId ?? MissionDungeonRuntime.IskTypeId;

    public long? BonusRewardTypeId => Terms.BonusRewardTypeId;

    public bool RequiresNegotiation =>
        (RewardTypeId == MissionDungeonRuntime.IskTypeId && Terms.RewardQuantity > 0) ||
        (BonusRewardTypeId == MissionDungeonRuntime.IskTypeId && Terms.BonusRewardQuantity > 0);

    public TimeSpan? BonusRemaining(DateTimeOffset? acceptedAt, DateTimeOffset now) =>
        Terms.BonusRemaining(acceptedAt, now);
}

public sealed record ApproximateMissionRewardConfiguration(
    decimal SystemSecurityFactor = 1.6288m,
    decimal SecurityConnectionsBonusPerLevel = 0.10m,
    IReadOnlyDictionary<(string Kind, int Level), decimal>? BaseLoyaltyPoints = null,
    IReadOnlyDictionary<int, ApproximateMissionBasicReward>? BasicMissionRewards = null,
    IReadOnlyDictionary<(string Kind, int Level), ApproximateMissionCashReward>? MissionCashRewards = null)
{
    public static ApproximateMissionRewardConfiguration Default { get; } = new();

    public decimal BaseLoyaltyPointsFor(string kind, int level)
    {
        var table = BaseLoyaltyPoints ?? ApproximateMissionRewardRules.DefaultBaseLoyaltyPoints;
        return table.GetValueOrDefault((kind, level));
    }

    public ApproximateMissionBasicReward? BasicMissionRewardFor(int level)
    {
        var table = BasicMissionRewards ?? ApproximateMissionRewardRules.DefaultBasicMissionRewards;
        return table.GetValueOrDefault(level);
    }

    public ApproximateMissionCashReward? MissionCashRewardFor(string kind, int level)
    {
        var table = MissionCashRewards ?? ApproximateMissionRewardRules.DefaultMissionCashRewards;
        return table.GetValueOrDefault((AgentMissionKindRules.MissionKindOf(kind), level));
    }
}


public static class ApproximateMissionRewardRules
{
    public const int NegotiationSkillTypeId = ResearchRules.NegotiationSkillTypeId;
    private static readonly MissionStaticReward NoReward = new(MissionDungeonRuntime.IskTypeId, 0, null, 0, null);
    private static readonly ApproximateMissionCashReward[] SecurityCashRewards =
    [
        new(65_000, 80_000, 120),
        new(142_000, 175_000, 150),
        new(310_000, 381_000, 180),
        new(675_000, 830_000, 240),
        new(1_470_000, 1_808_000, 300),
    ];
    private static readonly ApproximateMissionCashReward[] DistributionCashRewards =
    [
        new(13_800, 17_000, 60),
        new(30_000, 37_000, 75),
        new(65_500, 81_000, 90),
        new(143_000, 176_000, 120),
        new(312_000, 384_000, 150),
    ];

    public static IReadOnlyDictionary<(string Kind, int Level), ApproximateMissionCashReward> DefaultMissionCashRewards { get; } =
        CreateDefaultMissionCashRewards();

    public static decimal NegotiatedIskReward(decimal reward, int negotiationLevel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(negotiationLevel);
        return decimal.Round(reward * (1m + 0.05m * Math.Min(5, negotiationLevel)), 2, MidpointRounding.AwayFromZero);
    }

    public static MissionRewardQuote Resolve(
        MissionStaticReward? official,
        long agentTypeId,
        string missionKind,
        int? missionLevel,
        bool importantMission,
        int negotiationLevel,
        ApproximateMissionBasicReward? legacyFallback = null,
        ApproximateMissionRewardConfiguration? configuration = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(negotiationLevel);
        var settings = configuration ?? ApproximateMissionRewardConfiguration.Default;
        var terms = official;
        var isEstimated = false;
        if (terms is null && agentTypeId == AgentMissionKindRules.TypeBasicAgent && missionLevel is { } level &&
            settings.MissionCashRewardFor(missionKind, level) is { } cash)
        {
            var importantMultiplier = importantMission ? 1.3m : 1m;
            terms = new MissionStaticReward(MissionDungeonRuntime.IskTypeId,
                decimal.ToInt64(decimal.Round(cash.Isk * importantMultiplier, 0, MidpointRounding.AwayFromZero)),
                MissionDungeonRuntime.IskTypeId,
                decimal.ToInt64(decimal.Round(cash.BonusIsk * importantMultiplier, 0, MidpointRounding.AwayFromZero)),
                cash.BonusIntervalMinutes);
            isEstimated = true;
        }
        else if (terms is null && legacyFallback is { } fallback)
        {
            terms = new MissionStaticReward(MissionDungeonRuntime.IskTypeId, fallback.Isk, null, 0, null);
            isEstimated = true;
        }

        terms ??= NoReward;
        var rewardTypeId = terms.RewardTypeId ?? MissionDungeonRuntime.IskTypeId;
        var rewardQuantity = rewardTypeId == MissionDungeonRuntime.IskTypeId
            ? NegotiatedIskReward(terms.RewardQuantity, negotiationLevel)
            : terms.RewardQuantity;
        var bonusRewardQuantity = terms.BonusRewardTypeId == MissionDungeonRuntime.IskTypeId
            ? NegotiatedIskReward(terms.BonusRewardQuantity, negotiationLevel)
            : terms.BonusRewardQuantity;
        return new MissionRewardQuote(terms, rewardQuantity, bonusRewardQuantity, isEstimated);
    }

    public static async Task<AgentMissionRewards> QuoteOfferAsync(
        MissionStaticCatalog catalog, AgentMissionContent content, MissionAgentPlace? place, long characterId,
        Func<long, CancellationToken, Task<int>>? negotiationLevelOf,
        Func<long, string, CancellationToken, Task<int>>? divisionConnectionsLevelOf,
        Func<int, decimal?>? systemSecurityOf, IReadOnlyDictionary<long, long>? fixedLoyaltyPoints,
        ApproximateMissionRewardConfiguration? configuration, CancellationToken cancellationToken)
    {
        var settings = configuration ?? ApproximateMissionRewardConfiguration.Default;
        var official = catalog.Mission(content.MissionId)?.Reward;
        var taggedLevel = catalog.Level(content.MissionId).Level;
        int? agentLevel = place?.AgentLevel is >= 1 and <= 5 and { } rank ? (int)rank : null;
        var fallback = official is null && taggedLevel is { } tagged ? settings.BasicMissionRewardFor(tagged) : null;
        var kind = content.MissionTypeLabel;
        var quote = Resolve(official, place?.AgentTypeId ?? 0, kind, agentLevel ?? taggedLevel,
            content.Important, 0, fallback, settings);
        var negotiation = place is not null && quote.RequiresNegotiation && negotiationLevelOf is not null
            ? await negotiationLevelOf(characterId, cancellationToken) : 0;
        var normal = quote.RewardTypeId == MissionDungeonRuntime.IskTypeId
            ? NegotiatedIskReward(quote.RewardQuantity, negotiation) : quote.RewardQuantity;
        var bonus = quote.BonusRewardTypeId == MissionDungeonRuntime.IskTypeId
            ? NegotiatedIskReward(quote.BonusRewardQuantity, negotiation) : quote.BonusRewardQuantity;

        long lp = 0;
        if (place is { CorporationId: > 0 })
        {
            if (fixedLoyaltyPoints?.TryGetValue(content.MissionId, out var fixedLp) == true)
                lp = fixedLp;
            else if (!content.Important && (taggedLevel ?? agentLevel) is { } level &&
                systemSecurityOf?.Invoke(checked((int)place.SolarSystemId)) is { } security)
            {
                var connections = divisionConnectionsLevelOf is null ? 0
                    : await divisionConnectionsLevelOf(characterId, kind, cancellationToken);
                lp = LoyaltyPoints(kind, level, security, connections, settings);
            }
        }

        return new(quote.RewardTypeId, normal, quote.BonusRewardTypeId, bonus, quote.Terms.BonusIntervalMinutes, lp);
    }

    public static int DivisionConnectionsSkillTypeId(string kind) => kind switch
    {
        "encounter" or "security" => 3895,
        "courier" or "distribution" => 3894,
        "mining" => 3893,
        _ => 0,
    };

    public static IReadOnlyDictionary<(string Kind, int Level), decimal> DefaultBaseLoyaltyPoints { get; } =
        new Dictionary<(string Kind, int Level), decimal>
        {
            [("encounter", 1)] = 105, [("encounter", 2)] = 250, [("encounter", 3)] = 600,
            [("encounter", 4)] = 1450, [("encounter", 5)] = 3500,
            [("courier", 1)] = 53, [("courier", 2)] = 125, [("courier", 3)] = 310,
            [("courier", 4)] = 730, [("courier", 5)] = 1750,
            [("distribution", 1)] = 53, [("distribution", 2)] = 125, [("distribution", 3)] = 310,
            [("distribution", 4)] = 730, [("distribution", 5)] = 1750,
            [("mining", 1)] = 53, [("mining", 2)] = 125, [("mining", 3)] = 310,
            [("mining", 4)] = 730, [("mining", 5)] = 1750,
        };

    public static IReadOnlyDictionary<int, ApproximateMissionBasicReward> DefaultBasicMissionRewards { get; } =
        new Dictionary<int, ApproximateMissionBasicReward>
        {
            [4] = new(675_000, 0.028, 0.055),
            [5] = new(1_470_000, 0.036, 0.072),
        };

    private static IReadOnlyDictionary<(string Kind, int Level), ApproximateMissionCashReward> CreateDefaultMissionCashRewards()
    {
        var rewards = new Dictionary<(string Kind, int Level), ApproximateMissionCashReward>();
        Add("encounter", SecurityCashRewards);
        Add("mining", SecurityCashRewards);
        Add("courier", DistributionCashRewards);
        return rewards;

        void Add(string kind, IReadOnlyList<ApproximateMissionCashReward> levels)
        {
            for (var index = 0; index < levels.Count; index++)
                rewards[(kind, index + 1)] = levels[index];
        }
    }

    public static long LoyaltyPoints(string kind, int level, decimal systemSecurity, int divisionConnectionsLevel,
        ApproximateMissionRewardConfiguration? configuration = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(divisionConnectionsLevel);
        var settings = configuration ?? new ApproximateMissionRewardConfiguration();
        var basePoints = settings.BaseLoyaltyPointsFor(kind, level);
        if (basePoints <= 0) return 0;
        var displayedSecurity = decimal.Round(systemSecurity, 1, MidpointRounding.AwayFromZero);
        var securityFactor = Math.Max(0.1m, settings.SystemSecurityFactor - displayedSecurity);
        var skillFactor = 1m + settings.SecurityConnectionsBonusPerLevel * Math.Min(5, divisionConnectionsLevel);
        return decimal.ToInt64(decimal.Round(basePoints * securityFactor * skillFactor,
            0, MidpointRounding.AwayFromZero));
    }

    public static decimal LoyaltyPoints(decimal basePoints, decimal systemSecurity, decimal divisionSkillBonus,
        int securityConnectionsLevel, ApproximateMissionRewardConfiguration? configuration = null)
    {
        var settings = configuration ?? new ApproximateMissionRewardConfiguration();
        var securityConnections = 1m + settings.SecurityConnectionsBonusPerLevel * securityConnectionsLevel;
        return basePoints * (settings.SystemSecurityFactor - systemSecurity) * (1m + divisionSkillBonus) * securityConnections;
    }
}

/// <summary>Report-supplied, approximate and unconfirmed per-level contract capacity configuration.</summary>
public sealed record ApproximateContractLimitConfiguration(int AdvancedContractingPerLevel = 4);

/// <summary>The contract system's skill-level limit hook; base capacity remains owned by its contract provider.</summary>
public static class ApproximateContractLimitRules
{
    public static int AdditionalOutstandingContracts(int advancedContractingLevel, ApproximateContractLimitConfiguration? configuration = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(advancedContractingLevel);
        var settings = configuration ?? new ApproximateContractLimitConfiguration();
        return checked(advancedContractingLevel * settings.AdvancedContractingPerLevel);
    }
}
