using Eve.Universe;

namespace Eve.Dungeons.Incursions;

/// <summary>The security band an incursion is focused in. Its capacity and its respawn are per band.</summary>
public enum IncursionBand
{
    HighSec,
    LowSec,
    NullSec,
}

/// <summary>Where an incursion is in its life (the phases of the official mechanics; <c>Ended</c> is the incursion gone from the universe).</summary>
public enum IncursionPhase
{
    Mobilized,
    Established,
    Withdrawing,
    Ended,
}

public enum IncursionSiteRole
{
    Staging,
    Vanguard,
    Assault,
    Headquarters,
    Mothership,
}

public static class IncursionRules
{
    /// <summary>The report states of the client (<c>appConst.incursionStateWithdrawing</c>, <c>Mobilizing</c>, <c>Established</c>).</summary>
    public const int StateWithdrawing = 0;
    public const int StateMobilizing = 1;
    public const int StateEstablished = 2;

    // Sansha system scene types on the map wire (the client's talecommon.const.scenesTypes).
    public const int HeadquartersSceneType = 1;
    public const int AssaultSceneType = 2;
    public const int VanguardSceneType = 3;
    public const int StagingSceneType = 4;

    public const long AggressorFactionId = 500019;

    public const long TemplateClassId = 2;

    // Fraction of player control lost per hour, in the units used by CalculateDecayedInfluenceWithTime.
    public const double DecayPerHour = 0.01;

    public static double CombatPenalty(int scene, double playerControl, long elapsedMs)
    {
        double maximum = scene switch
        {
            HeadquartersSceneType => 0.50,
            AssaultSceneType => 0.25,
            VanguardSceneType => 0.10,
            _ => 0,
        };
        var remaining = Math.Clamp(playerControl - DecayPerHour * Math.Max(0, elapsedMs) / TimeSpan.FromHours(1).TotalMilliseconds, 0, 1);
        return maximum * (1 - (remaining < 0.0001 ? 0 : remaining));
    }

    public const double FullInfluence = 1.0;

    public static readonly IReadOnlyList<long> StagingDungeonIds = [5188, 5190, 5191, 5193];

    public const int StagingSiteCount = 5;

    public static readonly TimeSpan MobilizedLength = TimeSpan.FromHours(48);

    public static readonly TimeSpan EstablishedLength = TimeSpan.FromDays(1);

    public static readonly TimeSpan WithdrawingLength = TimeSpan.FromHours(24);

    /// <summary>A new incursion of a band spawns 12 to 36 hours after the one it replaces ended (CCP launch article).</summary>
    public static readonly TimeSpan RespawnMin = TimeSpan.FromHours(12);
    public static readonly TimeSpan RespawnMax = TimeSpan.FromHours(36);

    /// <summary>How long a staging site lives at the most: the whole life of an incursion (the site is ended with its incursion before then).</summary>
    public static TimeSpan MaximumLifetime => MobilizedLength + EstablishedLength + WithdrawingLength;

    public static readonly IReadOnlyList<long> VanguardDungeonIds = [5164, 5165, 5166];
    public static readonly IReadOnlyList<long> AssaultDungeonIds = [5167, 5168, 5172];
    public static readonly IReadOnlyList<long> HeadquartersDungeonIds = [5114, 5171, 5175];

    public static long MothershipDungeonId(IncursionBand band) => band == IncursionBand.LowSec ? 5201 : 5158;

    /// <summary>
    /// The name of an incursion's site and that name's message in the client's localization (<c>dungeonNameID</c>, which the client names the site by), or null
    /// for a dungeon that is not one.
    /// </summary>
    public static (string Name, long NameId)? SiteName(long dungeonId) => dungeonId switch
    {
        5114 => ("True Power Provisional Headquarters", 114111),
        5158 => ("The Kundalini Manifest", 114113),
        5164 => ("Override Transfer Array", 114107),
        5165 => ("Nation Mining Colony", 114105),
        5166 => ("Nation Commander Outpost", 114106),
        5167 => ("Overwhelmed Civilian Facility", 114108),
        5168 => ("Nation Commander Stronghold", 114110),
        5171 => ("Nation Rebirth Facility", 114112),
        5172 => ("Nation Consolidation Network", 114109),
        5175 => ("True Creations Research Center", 114133),
        5188 => ("Forward Reconnaissance Outpost", 114115),
        5190 => ("Propaganda Cluster", 114116),
        5191 => ("Nation Industrial Proxy", 114114),
        5193 => ("Distress Beacon", 114117),
        5201 => ("Uroborus", 114128),
        _ => null,
    };

    /// <summary>The mothership of a final encounter: the last wave of its dungeon is she alone (<c>dungeons-incursions.json</c>).</summary>
    public static string? MothershipProfile(long dungeonId) => dungeonId switch
    {
        5158 => "parity_incursion_sansha_2192_the_kundalini_manifest",
        5201 => "parity_incursion_sansha_3071_uroborus",
        _ => null,
    };

    public static TimeSpan MothershipProtection(IncursionBand band) => band switch
    {
        IncursionBand.HighSec => TimeSpan.FromDays(3),
        IncursionBand.LowSec => TimeSpan.FromDays(1),
        _ => TimeSpan.Zero,
    };

    public const int MinimumLayoutSystems = 6;

    /// <summary>
    /// id); the vanguard and assault systems are the nearest of the rest, in counts that grow with the constellation's size. <paramref name="others"/> carries each
    /// system other than the staging one with its distance from it.
    /// </summary>
    public static (int Headquarters, IReadOnlyList<int> Vanguard, IReadOnlyList<int> Assault) LayoutOf(IReadOnlyList<(int Id, double Distance)> others)
    {
        var byFarthest = others.OrderByDescending(o => o.Distance).ThenBy(o => o.Id).ToList();
        int headquarters = byFarthest[0].Id;
        var nearest = others.Where(o => o.Id != headquarters).OrderBy(o => o.Distance).ThenBy(o => o.Id).Select(o => o.Id).ToList();
        int vanguards = 1, assaults = 1;
        for (var index = 0; index < nearest.Count - 2; index++)
        {
            if (vanguards < 3) vanguards++;
            else if (assaults < 2) assaults++;
            else if (vanguards < 4) vanguards++;
            else if (assaults < 3) assaults++;
            else vanguards++;
        }
        var vanguard = nearest.Take(vanguards).ToList();
        var assault = nearest.Skip(vanguard.Count).Take(assaults).ToList();
        return (headquarters, vanguard, assault);
    }

    public static int Capacity(IncursionBand band) => band == IncursionBand.NullSec ? 3 : 1;

    public static IncursionBand BandOf(double security) => Security.ClassFromLevel(security) switch
    {
        SecurityClass.ZeroSec => IncursionBand.NullSec,
        SecurityClass.LowSec => IncursionBand.LowSec,
        _ => IncursionBand.HighSec,
    };

    public static TimeSpan? LengthOf(IncursionPhase phase) => phase switch
    {
        IncursionPhase.Mobilized => MobilizedLength,
        IncursionPhase.Established => EstablishedLength,
        IncursionPhase.Withdrawing => WithdrawingLength,
        _ => null,
    };

    /// <summary>The delay before the next incursion of a band, from a uniform number in [0, 1).</summary>
    public static TimeSpan RespawnDelay(double unit)
    {
        var clamped = Math.Clamp(unit, 0d, 1d);
        return RespawnMin + (RespawnMax - RespawnMin) * clamped;
    }

    public static int StateOf(IncursionPhase phase) => phase switch
    {
        IncursionPhase.Mobilized => StateMobilizing,
        IncursionPhase.Established => StateEstablished,
        _ => StateWithdrawing,
    };

    /// <summary>The stable name of a band, as it is stored.</summary>
    public static string NameOf(IncursionBand band) => band switch
    {
        IncursionBand.HighSec => "highsec",
        IncursionBand.LowSec => "lowsec",
        _ => "nullsec",
    };

    /// <summary>The stable name of a site role, as it is stored.</summary>
    public static string NameOf(IncursionSiteRole role) => role switch
    {
        IncursionSiteRole.Staging => "staging",
        IncursionSiteRole.Vanguard => "vanguard",
        IncursionSiteRole.Assault => "assault",
        IncursionSiteRole.Headquarters => "headquarters",
        _ => "mothership",
    };

    /// <summary>The band of a stored name, or null.</summary>
    public static IncursionBand? BandNamed(string name) => name switch
    {
        "highsec" => IncursionBand.HighSec,
        "lowsec" => IncursionBand.LowSec,
        "nullsec" => IncursionBand.NullSec,
        _ => null,
    };

    public static string NameOf(IncursionPhase phase) => phase switch
    {
        IncursionPhase.Mobilized => "mobilized",
        IncursionPhase.Established => "established",
        IncursionPhase.Withdrawing => "withdrawing",
        _ => "ended",
    };

    public static IncursionPhase? PhaseNamed(string name) => name switch
    {
        "mobilized" => IncursionPhase.Mobilized,
        "established" => IncursionPhase.Established,
        "withdrawing" => IncursionPhase.Withdrawing,
        "ended" => IncursionPhase.Ended,
        _ => null,
    };
}
