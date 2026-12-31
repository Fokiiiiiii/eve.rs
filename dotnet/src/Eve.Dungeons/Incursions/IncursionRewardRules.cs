using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eve.Dungeons.Incursions;

/// <summary>Why a pilot of a finished site is not paid: the client's <c>rewardIneligibleReason</c> numbers, which its loyalty point log explains.</summary>
public enum IncursionRefusal
{
    ShipNotAllowed = 2,
    Cloaked = 3,
    NotInFleet = 4,
    NotBestFleet = 5,
    WrongNumberOfPilots = 7,
    LowContribution = 12,
}

/// <summary>Damage and HP restored by target in one fleet. Assisted preserves credits stored before per-target accounting.</summary>
public sealed record IncursionContribution(long CharacterId, long FleetId, double Damage, bool Assisted,
    IReadOnlyDictionary<long, double>? Repairs = null);

/// <summary>A pilot on the grid of the last ship that a site lost.</summary>
public sealed record IncursionCrewMember(long CharacterId, long FleetId, bool Capsule, bool Cloaked);

/// <summary>A pilot of a finished site: paid when there is no refusal.</summary>
public sealed record IncursionDecision(long CharacterId, IncursionRefusal? Refusal);

/// <summary>What one kind of site pays each pilot: rows of a number of pilots and the amount from that number on, by band.</summary>
public sealed record IncursionRewardGroup(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("site")] string Site,
    [property: JsonPropertyName("corporationID")] long CorporationId,
    [property: JsonPropertyName("nameMessageID")] int NameMessageId,
    [property: JsonPropertyName("isk")] IReadOnlyDictionary<string, long[][]> Isk,
    [property: JsonPropertyName("lp")] IReadOnlyDictionary<string, long[][]> Lp)
{
    /// <summary>The ISK and the loyalty points of each pilot when so many are paid. Too few and too many pilots are rows of 0.</summary>
    public (long Isk, long Lp) AmountOf(IncursionBand band, int pilots) => (Row(Isk, band, pilots), Row(Lp, band, pilots));

    private static long Row(IReadOnlyDictionary<string, long[][]> tables, IncursionBand band, int pilots) =>
        tables[IncursionRules.NameOf(band)].Last(row => row[0] <= Math.Max(0, pilots))[1];
}

/// <summary>Who is paid for a site of an incursion, and what: the rules of the payout, in one place.</summary>
public static class IncursionRewardRules
{
    /// <summary>The damage that counts as a part in a site.</summary>
    public const double MinimumDamage = 1;

    /// <summary>The group of a capsule, the one ship that is not paid.</summary>
    public const int CapsuleGroupId = 29;

    private sealed record RewardFile(
        [property: JsonPropertyName("names")] IReadOnlyDictionary<long, string> Names,
        [property: JsonPropertyName("groups")] IReadOnlyList<IncursionRewardGroup> Groups);

    /// <summary>The data of <c>tools/dev/extract-incursion-rewards.py</c>.</summary>
    private static readonly RewardFile Data = Load();

    /// <summary>The reward groups, by the id the client has for them.</summary>
    public static readonly IReadOnlyDictionary<int, IncursionRewardGroup> Groups = Data.Groups.ToDictionary(group => group.Id);

    /// <summary>The name of a site, as the client's log shows it.</summary>
    public static string NameOf(long dungeonId) => Data.Names.GetValueOrDefault(dungeonId, "");

    public static IncursionRewardGroup GroupOf(IncursionSiteRole role) => Groups.Values.Single(group => group.Site == IncursionRules.NameOf(role));

    /// <summary>
    /// The site belongs to the fleet that did the most damage in it (the lowest fleet id of equals). Paid are its members who are on the grid when the site is done, in an
    /// uncloaked ship, and who did damage or aided another member while in that fleet. A pilot who took part and has left gets no answer: the client has no text for it.
    /// </summary>
    public static IReadOnlyList<IncursionDecision> Decide(IReadOnlyList<IncursionContribution> contributions, IReadOnlyList<IncursionCrewMember> crew)
    {
        var winner = contributions.Where(part => part.FleetId > 0).GroupBy(part => part.FleetId)
            .Select(fleet => (Id: fleet.Key, Damage: fleet.Sum(part => part.Damage)))
            .Where(fleet => fleet.Damage > 0)
            .OrderByDescending(fleet => fleet.Damage).ThenBy(fleet => fleet.Id)
            .Select(fleet => fleet.Id).FirstOrDefault();
        var participants = contributions.Where(part => winner > 0 && part.FleetId == winner).ToDictionary(part => part.CharacterId);
        var eligibleTargets = crew.Where(pilot => pilot.FleetId == winner && participants.GetValueOrDefault(pilot.CharacterId)?.Damage > 0)
            .Select(pilot => pilot.CharacterId).ToHashSet();
        IncursionRefusal? RefusalOf(IncursionCrewMember pilot)
        {
            if (pilot.FleetId <= 0) return IncursionRefusal.NotInFleet;
            if (pilot.Capsule) return IncursionRefusal.ShipNotAllowed;
            if (pilot.Cloaked) return IncursionRefusal.Cloaked;
            if (winner > 0 && pilot.FleetId != winner) return IncursionRefusal.NotBestFleet;
            if (!participants.TryGetValue(pilot.CharacterId, out var part)) return IncursionRefusal.LowContribution;
            var restored = part.Repairs?.Where(pair => eligibleTargets.Contains(pair.Key)).Sum(pair => pair.Value) ?? 0;
            return part.Assisted || part.Damage + restored >= MinimumDamage ? null : IncursionRefusal.LowContribution;
        }
        return crew.OrderBy(pilot => pilot.CharacterId).Select(pilot => new IncursionDecision(pilot.CharacterId, RefusalOf(pilot))).ToList();
    }

    private static RewardFile Load()
    {
        using var stream = typeof(IncursionRewardRules).Assembly.GetManifestResourceStream("incursion-rewards.json")
            ?? throw new InvalidDataException("the incursion rewards are not embedded");
        return JsonSerializer.Deserialize<RewardFile>(stream)!;
    }
}
