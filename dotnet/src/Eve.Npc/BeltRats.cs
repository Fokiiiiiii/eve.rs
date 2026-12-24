using System.Text.RegularExpressions;

namespace Eve.Npc;

/// <summary>What a solar system is to the rats of its asteroid belts: how safe it is, which region and which empire faction it belongs to.</summary>
public sealed record BeltSystem(int SolarSystemId, double SecurityStatus, int RegionId, int FactionId);

/// <summary>
/// How asteroid belt rats are rolled (<c>config/npc.json</c> of the reference: <c>asteroidBeltNpcRat*</c>): a pilot arriving at a belt makes one roll; a belt has no more than
/// <see cref="MaxActiveGroupsPerBelt"/> groups at once, is rolled again after <see cref="RollCooldownMs"/> and a new group comes after <see cref="RespawnCooldownMs"/> at the earliest. Eligible arrivals
/// first roll for hauler, commander, officer and capital groups; a chosen special group does not also roll the ordinary spawn chance.
/// </summary>
public sealed record BeltRatConfig(
    bool Enabled, double ChanceHighSec, double ChanceLowSec, double ChanceNullSec, long RollCooldownMs, long RespawnCooldownMs, int MaxActiveGroupsPerBelt, double LandingRadiusMeters,
    double SpawnDistanceMeters,
    bool SpecialsEnabled = true,
    double HaulerChance = 0.02,
    double CommanderChance = 0.015,
    double OfficerChance = 0.0005,
    double OfficerMaxSecurity = -0.7,
    bool OfficerRequireHomeRegion = true,
    bool CapitalEnabled = true,
    double CapitalChance = 0.00025,
    double CapitalMaxSecurity = 0,
    string CapitalClasses = "dreadnought",
    int CapitalMaxActiveGroupsPerSystem = 1,
    int HaulerMinCount = 2,
    int HaulerMaxCount = 4,
    double EliteChance = 0.01,
    double EliteBountyFactor = 4)
{
    /// <summary>The reference's own values.</summary>
    public static readonly BeltRatConfig Reference = new(true, 0.25, 0.35, 0.45, 120_000, 1_200_000, 1, 250_000, 30_000);

    /// <summary>
    /// The reference's values with what the environment changes: <c>EVE_BELT_RATS</c>, ordinary <c>EVE_BELT_RAT_CHANCE</c> and cooldown variables, and the <c>EVE_BELT_RAT_SPECIALS</c>,
    /// <c>EVE_BELT_RAT_{HAULER,COMMANDER,OFFICER}_CHANCE</c>, officer eligibility, and capital eligibility, class and system-cap variables, and <c>EVE_BELT_RAT_ELITE_{CHANCE,BOUNTY_FACTOR}</c> (a factor of 0 makes no difference between plain and elite rats). A number outside its documented range is ignored.
    /// The landing radius is the simulation's (it decides where a warp has arrived at a belt) and is not changed here.
    /// </summary>
    public static BeltRatConfig FromEnvironment(Func<string, string?> get)
    {
        var config = Reference;
        if (get("EVE_BELT_RATS") is { Length: > 0 } enabled)
        {
            config = config with { Enabled = enabled.Trim().ToLowerInvariant() is not ("off" or "0" or "false") };
        }
        if (Number(get("EVE_BELT_RAT_CHANCE")) is { } chance and >= 0 and <= 1)
        {
            config = config with { ChanceHighSec = chance, ChanceLowSec = chance, ChanceNullSec = chance };
        }
        if (Number(get("EVE_BELT_RAT_ROLL_COOLDOWN_MS")) is { } roll and >= 0)
        {
            config = config with { RollCooldownMs = (long)roll };
        }
        if (Number(get("EVE_BELT_RAT_RESPAWN_COOLDOWN_MS")) is { } respawn and >= 0)
        {
            config = config with { RespawnCooldownMs = (long)respawn };
        }
        if (get("EVE_BELT_RAT_SPECIALS") is { Length: > 0 } specials)
        {
            config = config with { SpecialsEnabled = On(specials) };
        }
        if (Number(get("EVE_BELT_RAT_HAULER_CHANCE")) is { } hauler and >= 0 and <= 1)
        {
            config = config with { HaulerChance = hauler };
        }
        if (Number(get("EVE_BELT_RAT_COMMANDER_CHANCE")) is { } commander and >= 0 and <= 1)
        {
            config = config with { CommanderChance = commander };
        }
        if (Number(get("EVE_BELT_RAT_OFFICER_CHANCE")) is { } officer and >= 0 and <= 1)
        {
            config = config with { OfficerChance = officer };
        }
        if (Number(get("EVE_BELT_RAT_OFFICER_MAX_SECURITY")) is { } officerSecurity and >= -1 and <= 1)
        {
            config = config with { OfficerMaxSecurity = officerSecurity };
        }
        if (get("EVE_BELT_RAT_OFFICER_REQUIRE_HOME_REGION") is { Length: > 0 } officerHome)
        {
            config = config with { OfficerRequireHomeRegion = On(officerHome) };
        }
        if (get("EVE_BELT_RAT_CAPITAL_ENABLED") is { Length: > 0 } capitalEnabled)
        {
            config = config with { CapitalEnabled = On(capitalEnabled) };
        }
        if (Number(get("EVE_BELT_RAT_CAPITAL_CHANCE")) is { } capitalChance and >= 0 and <= 1)
        {
            config = config with { CapitalChance = capitalChance };
        }
        if (Number(get("EVE_BELT_RAT_CAPITAL_MAX_SECURITY")) is { } capitalSecurity and >= -1 and <= 1)
        {
            config = config with { CapitalMaxSecurity = capitalSecurity };
        }
        if (get("EVE_BELT_RAT_CAPITAL_CLASSES") is { Length: > 0 } capitalClasses)
        {
            config = config with { CapitalClasses = capitalClasses.Trim() };
        }
        if (Number(get("EVE_BELT_RAT_CAPITAL_MAX_ACTIVE_GROUPS_PER_SYSTEM")) is { } maxCapitalGroups and >= 0)
        {
            config = config with { CapitalMaxActiveGroupsPerSystem = (int)Math.Min(int.MaxValue, maxCapitalGroups) };
        }
        if (Number(get("EVE_BELT_RAT_HAULER_MIN_COUNT")) is { } haulerMin and >= 1)
        {
            config = config with { HaulerMinCount = (int)Math.Min(int.MaxValue, haulerMin) };
        }
        if (Number(get("EVE_BELT_RAT_HAULER_MAX_COUNT")) is { } haulerMax and >= 1)
        {
            config = config with { HaulerMaxCount = (int)Math.Min(int.MaxValue, haulerMax) };
        }
        if (Number(get("EVE_BELT_RAT_ELITE_CHANCE")) is { } elite and >= 0 and <= 1)
        {
            config = config with { EliteChance = elite };
        }
        if (Number(get("EVE_BELT_RAT_ELITE_BOUNTY_FACTOR")) is { } eliteFactor and >= 0)
        {
            config = config with { EliteBountyFactor = eliteFactor };
        }
        config = config with { HaulerMaxCount = Math.Max(config.HaulerMinCount, config.HaulerMaxCount) };
        return config;
    }

    private static bool On(string value) => value.Trim().ToLowerInvariant() is not ("off" or "0" or "false");

    private static double? Number(string? text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;
}

public enum BeltSpecialKind
{
    Hauler,
    Commander,
    Officer,
    Capital,
}

/// <summary>A group chosen for a belt: what holds the system, how safe it is, which pool supplied it and the profile of each rat.</summary>
public sealed record BeltRatPlan(string Faction, string Band, double SecurityStatus, IReadOnlyList<NpcProfile> Profiles, BeltSpecialKind? SpecialKind = null, string? PoolId = null);

/// <summary>What came of an arrival at a belt.</summary>
public enum BeltOutcome
{

    Spawn,
    Disabled,
    /// <summary>The belt has a group already (as many as the configuration allows).</summary>
    ActiveGroupPresent,
    /// <summary>A group was spawned here not long ago.</summary>
    RespawnCooldown,
    /// <summary>The belt was rolled not long ago.</summary>
    RollCooldown,
    /// <summary>Wormhole space has none.</summary>
    NotEligible,
    /// <summary>No rat could be made for the faction (its pool has no profile of the hulls this security takes).</summary>
    PlanFailed,
    ChanceMiss,
    /// <summary>A planned group had no ships accepted by the simulation.</summary>
    SpawnFailed,
    /// <summary>A capital belt spawn is already active in this solar system.</summary>
    CapitalSystemLimit,
}

public sealed record BeltDecision(BeltOutcome Outcome, BeltRatPlan? Plan = null, string? Faction = null, string? Band = null);

/// <summary>
/// The rats of asteroid belts (<c>beltRatRuntime.js</c> and <c>pirateFactionPolicy.js</c> of the reference, ADR 0009): a pilot who arrives at a belt may find a group of pirates of the faction that holds
/// the region, as many and as big as the system's security allows, or an eligible rare hauler, commander, officer or capital group.
/// </summary>
public sealed partial class BeltRats
{
    private sealed record Band(double MinSecurity, string Name, int MinCount, int MaxCount, (string Hull, int Weight)[] Hulls);

    // `SECURITY_PROFILES`: the first whose limit the security reaches
    private static readonly Band[] Bands =
    [
        new(0.8, "highsec", 1, 1, [("frigate", 12)]),
        new(0.45, "highsec", 1, 2, [("frigate", 10), ("destroyer", 3)]),
        new(0.1, "lowsec", 2, 3, [("frigate", 8), ("destroyer", 5), ("cruiser", 3)]),
        new(0, "lowsec", 2, 4, [("destroyer", 5), ("cruiser", 6), ("battlecruiser", 2)]),
        new(-0.45, "nullsec", 3, 4, [("cruiser", 5), ("battlecruiser", 5), ("battleship", 2)]),
        new(double.NegativeInfinity, "nullsec", 3, 5, [("cruiser", 2), ("battlecruiser", 5), ("battleship", 5)]),
    ];

    // `PIRATE_FACTION_BY_FACTION_ID`: a system that belongs to a pirate faction; `EMPIRE_FALLBACK_PIRATE_BY_FACTION_ID`: an empire's system in a region no pirate holds
    private static readonly Dictionary<int, string> PirateOfFaction = new() { [500010] = "guristas", [500011] = "angels", [500012] = "blood", [500019] = "sanshas", [500020] = "serpentis", [500025] = "rogue_drones" };
    private static readonly Dictionary<int, string> PirateNextToEmpire = new() { [500001] = "guristas", [500002] = "angels", [500004] = "serpentis", [500007] = "sanshas", [500008] = "sanshas" };

    /// <summary>The factions a system that no faction owns draws from, <c>STANDARD_PIRATE_FACTIONS</c>.</summary>
    private static readonly string[] AnyPirate = ["guristas", "serpentis", "angels", "blood", "sanshas", "rogue_drones"];

    private static readonly Dictionary<string, string> HaulerPoolByFaction = new(StringComparer.Ordinal)
    {
        ["blood"] = "blood_asteroid_haulers", ["sanshas"] = "sanshas_asteroid_haulers", ["serpentis"] = "serpentis_asteroid_haulers",
        ["angels"] = "angels_asteroid_haulers", ["guristas"] = "guristas_asteroid_haulers",
    };

    private static readonly Dictionary<string, string> CommanderPoolByFaction = new(StringComparer.Ordinal)
    {
        ["blood"] = "blood_deadspace", ["sanshas"] = "sanshas_deadspace", ["serpentis"] = "serpentis_deadspace",
        ["angels"] = "angels_deadspace", ["guristas"] = "guristas_deadspace",
    };

    private static readonly Dictionary<string, string> OfficerPoolByFaction = new(StringComparer.Ordinal)
    {
        ["blood"] = "blood_officer", ["sanshas"] = "sanshas_officer", ["serpentis"] = "serpentis_officer",
        ["angels"] = "angels_officer", ["guristas"] = "guristas_officer",
    };

    private static readonly Dictionary<string, string> CapitalPoolByFaction = new(StringComparer.Ordinal)
    {
        ["blood"] = "capital_npc_blood", ["sanshas"] = "capital_npc_sanshas", ["serpentis"] = "capital_npc_serpentis",
        ["angels"] = "capital_npc_angels", ["guristas"] = "capital_npc_guristas",
    };

    private static readonly Dictionary<string, int> OfficerHomeRegionByFaction = new(StringComparer.Ordinal)
    {
        ["guristas"] = 10000015, ["angels"] = 10000012, ["blood"] = 10000060, ["sanshas"] = 10000022, ["serpentis"] = 10000058,
    };

    private readonly NpcAuthority _authority;
    private readonly Func<int, bool> _hasHull;
    private readonly Func<int, string?>? _hullClassOf;
    private readonly Dictionary<(int System, long Belt), BeltState> _belts = [];

    private sealed class BeltState
    {
        public long LastRollMs = long.MinValue / 2;
        public long LastSpawnMs = long.MinValue / 2;
    }

    /// <param name="hasHull">Whether a ship type has hit points a weapon can work on (a profile whose hull has none is never chosen: nothing could kill it).</param>
    /// <param name="hullClassOf">The class of ship the group of a type names; a name can mislead (the Guristas Destroyer is a battleship). Without it the names decide.</param>
    public BeltRats(NpcAuthority authority, BeltRatConfig? config = null, Func<int, bool>? hasHull = null, Func<int, string?>? hullClassOf = null)
    {
        _hullClassOf = hullClassOf;
        _authority = authority;
        Config = config ?? BeltRatConfig.Reference;
        _hasHull = hasHull ?? (_ => true);
    }

    public BeltRatConfig Config { get; }

    /// <summary>The ship types of ordinary and special pools: their hulls are known (<c>hasHull</c>) before a group is rolled.</summary>
    public IReadOnlyList<int> PoolShipTypes() =>
    [
        .. AnyPirate.Select(_authority.Pool).OfType<NpcPool>()
            .Concat(SpecialPoolIds().Select(_authority.Pool).OfType<NpcPool>())
            .SelectMany(pool => pool.Entries)
            .Select(entry => _authority.Profile(entry.ProfileId)).OfType<NpcProfile>().Select(profile => profile.ShipTypeId).Distinct(),
    ];

    /// <summary>How a pilot's arrival at a belt comes out: the checks the reference makes, in its order, and then one roll of chance. A group that is to be spawned is told by <see cref="Spawned"/> when it was.</summary>
    /// <param name="activeGroups">How many groups of rats the belt has now.</param>
    public BeltDecision Decide(BeltSystem system, long beltId, long nowMs, int activeGroups, Func<double> random, int activeCapitalGroups = 0)
    {
        if (!Config.Enabled)
        {
            return new BeltDecision(BeltOutcome.Disabled);
        }
        var state = StateOf(system.SolarSystemId, beltId);
        if (activeGroups >= Config.MaxActiveGroupsPerBelt)
        {
            return new BeltDecision(BeltOutcome.ActiveGroupPresent);
        }
        if (Config.RespawnCooldownMs > 0 && nowMs - state.LastSpawnMs < Config.RespawnCooldownMs)
        {
            return new BeltDecision(BeltOutcome.RespawnCooldown);
        }
        if (Config.RollCooldownMs > 0 && nowMs - state.LastRollMs < Config.RollCooldownMs)
        {
            return new BeltDecision(BeltOutcome.RollCooldown);
        }
        if (IsWormholeSpace(system.SolarSystemId))
        {
            return new BeltDecision(BeltOutcome.NotEligible);
        }
        var band = BandOf(system.SecurityStatus);
        var faction = FactionOf(system, random);
        var specialKind = RollSpecialKind(system, band, faction, random);
        var plan = specialKind is { } kind
            ? SpecialPlanOf(system, band, faction, kind, random)
            : PlanOf(system, band, faction, random);
        if (plan is null)
        {
            return new BeltDecision(BeltOutcome.PlanFailed, Faction: faction, Band: band.Name);
        }
        if (specialKind == BeltSpecialKind.Capital && Config.CapitalMaxActiveGroupsPerSystem > 0 && activeCapitalGroups >= Config.CapitalMaxActiveGroupsPerSystem)
        {
            return new BeltDecision(BeltOutcome.CapitalSystemLimit, plan, faction, band.Name);
        }
        state.LastRollMs = nowMs;
        if (specialKind is not null)
        {
            return new BeltDecision(BeltOutcome.Spawn, plan, faction, band.Name);
        }
        var chance = band.Name switch { "highsec" => Config.ChanceHighSec, "lowsec" => Config.ChanceLowSec, "nullsec" => Config.ChanceNullSec, _ => 0 };
        return random() >= Math.Clamp(chance, 0, 1)
            ? new BeltDecision(BeltOutcome.ChanceMiss, Faction: faction, Band: band.Name)
            : new BeltDecision(BeltOutcome.Spawn, plan, faction, band.Name);
    }

    /// <summary>A group was spawned at the belt: no other comes before the respawn cooldown has passed.</summary>
    public void Spawned(int solarSystemId, long beltId, long nowMs) => StateOf(solarSystemId, beltId).LastSpawnMs = nowMs;

    private BeltState StateOf(int system, long belt)
    {
        lock (_belts)
        {
            if (!_belts.TryGetValue((system, belt), out var state))
            {
                _belts[(system, belt)] = state = new BeltState();
            }
            return state;
        }
    }

    private static bool IsWormholeSpace(int solarSystemId) => solarSystemId is >= 31_000_000 and <= 31_999_999;

    private static Band BandOf(double security) => Bands.First(band => security >= band.MinSecurity);

    /// <summary><c>resolvePirateFactionKeyForSystem</c>: the faction that owns the system, else the one that holds its region, else the one beside the empire it belongs to, else any of them.</summary>
    internal string FactionOf(BeltSystem system, Func<double> random)
    {
        if (PirateOfFaction.TryGetValue(system.FactionId, out var owner))
        {
            return owner;
        }
        if (_authority.PirateOfRegion(system.RegionId) is { } holder)
        {
            return holder;
        }
        if (PirateNextToEmpire.TryGetValue(system.FactionId, out var neighbour))
        {
            return neighbour;
        }
        return AnyPirate[Math.Min(AnyPirate.Length - 1, (int)Math.Floor(random() * AnyPirate.Length))];
    }

    private BeltRatPlan? PlanOf(BeltSystem system, Band band, string faction, Func<double> random)
    {
        var count = band.MinCount == band.MaxCount ? band.MinCount : band.MinCount + (int)Math.Floor(random() * (band.MaxCount - band.MinCount + 1));
        var profiles = new List<NpcProfile>();
        for (var i = 0; i < count; i++)
        {
            var hull = ChooseWeighted(band.Hulls, h => h.Weight, random).Hull;
            if (ProfileOf(faction, hull, random) is { } profile)
            {
                profiles.Add(profile);
            }
        }
        return profiles.Count == 0 ? null : new BeltRatPlan(faction, band.Name, system.SecurityStatus, profiles);
    }

    private BeltRatPlan? SpecialPlanOf(BeltSystem system, Band band, string faction, BeltSpecialKind kind, Func<double> random)
    {
        var poolId = PoolIdOf(kind, faction);
        if (poolId is null || _authority.Pool(poolId) is not { } pool)
        {
            return null;
        }
        var allowedCapitalClasses = kind == BeltSpecialKind.Capital ? CapitalClassesOf(Config.CapitalClasses) : null;
        var candidates = pool.Entries
            .Where(entry => entry.Weight > 0 && _authority.Profile(entry.ProfileId) is { } profile && _hasHull(profile.ShipTypeId)
                && (kind != BeltSpecialKind.Capital || profile.CapitalClassId is { } classId && allowedCapitalClasses!.Contains(CapitalClassOf(classId))))
            .Select(entry => (Entry: entry, Profile: _authority.Profile(entry.ProfileId)!))
            .ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }
        var minCount = kind == BeltSpecialKind.Hauler ? Math.Max(1, Config.HaulerMinCount) : 1;
        var maxCount = kind == BeltSpecialKind.Hauler ? Math.Max(minCount, Config.HaulerMaxCount) : minCount;
        var count = minCount == maxCount ? minCount : minCount + (int)Math.Floor(random() * (maxCount - minCount + 1));
        var profiles = new List<NpcProfile>(count);
        for (var index = 0; index < count; index++)
        {
            profiles.Add(ChooseWeighted(candidates, candidate => candidate.Entry.Weight, random).Profile);
        }
        return new BeltRatPlan(faction, band.Name, system.SecurityStatus, profiles, kind, poolId);
    }

    private BeltSpecialKind? RollSpecialKind(BeltSystem system, Band band, string faction, Func<double> random)
    {
        if (!Config.SpecialsEnabled)
        {
            return null;
        }
        // The reference checks these independent chances in this order. A selected special spawn bypasses the ordinary group chance.
        (BeltSpecialKind Kind, double Chance)[] candidates =
        [
            (BeltSpecialKind.Capital, Config.CapitalChance),
            (BeltSpecialKind.Officer, Config.OfficerChance),
            (BeltSpecialKind.Commander, Config.CommanderChance),
            (BeltSpecialKind.Hauler, Config.HaulerChance),
        ];
        foreach (var candidate in candidates)
        {
            if (candidate.Chance > 0 && IsEligible(candidate.Kind, system, band, faction) && random() < Math.Clamp(candidate.Chance, 0, 1))
            {
                return candidate.Kind;
            }
        }
        return null;
    }

    private bool IsEligible(BeltSpecialKind kind, BeltSystem system, Band band, string faction) => kind switch
    {
        BeltSpecialKind.Hauler => band.Name is "highsec" or "lowsec" or "nullsec" && HaulerPoolByFaction.ContainsKey(faction),
        BeltSpecialKind.Commander => CommanderPoolByFaction.ContainsKey(faction),
        BeltSpecialKind.Officer => OfficerPoolByFaction.ContainsKey(faction) && band.Name == "nullsec"
            && (OfficerHomeRegionByFaction.TryGetValue(faction, out var homeRegion) && system.RegionId == homeRegion
                || !Config.OfficerRequireHomeRegion && system.SecurityStatus <= Config.OfficerMaxSecurity),
        BeltSpecialKind.Capital => Config.CapitalEnabled && CapitalPoolByFaction.ContainsKey(faction) && band.Name == "nullsec"
            && system.SecurityStatus <= Config.CapitalMaxSecurity,
        _ => false,
    };

    private static string? PoolIdOf(BeltSpecialKind kind, string faction) => kind switch
    {
        BeltSpecialKind.Hauler => HaulerPoolByFaction.GetValueOrDefault(faction),
        BeltSpecialKind.Commander => CommanderPoolByFaction.GetValueOrDefault(faction),
        BeltSpecialKind.Officer => OfficerPoolByFaction.GetValueOrDefault(faction),
        BeltSpecialKind.Capital => CapitalPoolByFaction.GetValueOrDefault(faction),
        _ => null,
    };

    private static string CapitalClassOf(string value)
    {
        var token = Regex.Replace(value.Trim().ToLowerInvariant(), "[\\s_-]+", "");
        return token switch
        {
            "dread" or "dreads" or "dreadnoughts" => "dreadnought",
            "titans" => "titan",
            "super" or "supers" or "supercarriers" or "carrier" or "carriers" => "supercarrier",
            _ => token,
        };
    }

    private static IReadOnlySet<string> CapitalClassesOf(string classes)
    {
        var raw = classes.Trim().ToLowerInvariant();
        if (raw.Length == 0)
        {
            return new HashSet<string>(["dreadnought"], StringComparer.Ordinal);
        }
        if (raw is "all" or "any" or "*")
        {
            return new HashSet<string>(["dreadnought", "titan", "supercarrier"], StringComparer.Ordinal);
        }
        var allowed = classes.Split([',', '|', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(CapitalClassOf).Where(value => value is "dreadnought" or "titan" or "supercarrier").ToHashSet(StringComparer.Ordinal);
        return allowed.Count > 0 ? allowed : new HashSet<string>(["dreadnought"], StringComparer.Ordinal);
    }

    private IEnumerable<string> SpecialPoolIds() =>
        [.. HaulerPoolByFaction.Values, .. CommanderPoolByFaction.Values, .. OfficerPoolByFaction.Values, .. CapitalPoolByFaction.Values];

    /// <summary><c>chooseStandardPoolProfileIDForFactionHull</c>: a profile of the faction's standard pool whose hull class is the one asked for, by its weight in the pool.</summary>
    private NpcProfile? ProfileOf(string faction, string hull, Func<double> random)
    {
        if (_authority.Pool(faction) is not { } pool)
        {
            return null;
        }
        var candidates = new List<(NpcProfile Profile, int Weight)>();
        foreach (var entry in pool.Entries)
        {
            if (_authority.Profile(entry.ProfileId) is { } profile && entry.Weight > 0 && (_hullClassOf is null ? MatchesHull(profile, hull) : _hullClassOf(profile.ShipTypeId) == hull) && _hasHull(profile.ShipTypeId))
            {
                candidates.Add((profile, entry.Weight));
            }
        }
        return candidates.Count == 0 ? null : ChooseWeighted(TierOf(candidates, random), c => c.Weight, random).Profile;
    }

    /// <summary>
    /// Whether a plain or an elite rat of the class comes, before which one: a third of the Guristas frigates of the pool are elites, and they are to be rare. The two are told apart by the bounty, an elite
    /// being worth several times the cheapest of the class; a class with one kind makes no roll.
    /// </summary>
    private List<(NpcProfile Profile, int Weight)> TierOf(List<(NpcProfile Profile, int Weight)> candidates, Func<double> random)
    {
        var least = candidates.Where(c => c.Profile.Bounty > 0).Select(c => c.Profile.Bounty).DefaultIfEmpty(0).Min() * Config.EliteBountyFactor;
        var tiers = candidates.ToLookup(c => c.Profile.Bounty >= least);
        return least <= 0 || !tiers[true].Any() || !tiers[false].Any() ? candidates : [.. tiers[random() > 1 - Config.EliteChance]];
    }

    [GeneratedRegex("[_-]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary><c>profileMatchesHullClass</c>: the name of the hull class stands as a word in what names the profile (its id, name, ship name and aliases; "battle cruiser" is a battlecruiser too).</summary>
    internal static bool MatchesHull(NpcProfile profile, string hullClass)
    {
        var hull = Regex.Replace(hullClass.Trim().ToLowerInvariant(), "[\\s_-]+", "");
        if (hull.Length == 0)
        {
            return false;
        }
        var haystack = Spaces().Replace(Separators().Replace(string.Join(' ', [profile.Id, profile.Name, profile.ShipNameTemplate, .. profile.Aliases]).ToLowerInvariant(), " "), " ");
        var pattern = hull == "battlecruiser" ? "(^|[^a-z])battle\\s*cruiser([^a-z]|$)" : $"(^|[^a-z]){Regex.Escape(hull)}([^a-z]|$)";
        return Regex.IsMatch(haystack, pattern, RegexOptions.ECMAScript);
    }

    private static T ChooseWeighted<T>(IReadOnlyList<T> entries, Func<T, int> weight, Func<double> random)
    {
        long total = 0;
        foreach (var entry in entries)
        {
            total += Math.Max(0, weight(entry));
        }
        var roll = random() * total;
        foreach (var entry in entries)
        {
            roll -= Math.Max(0, weight(entry));
            if (roll < 0)
            {
                return entry;
            }
        }
        return entries[^1];
    }
}
