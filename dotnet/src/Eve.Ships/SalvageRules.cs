using System.Text.RegularExpressions;

namespace Eve.Ships;

/// <summary>Whose technology a wreck is made of: it decides which materials can be salvaged from it.</summary>
public enum SalvageFamily
{
    /// <summary>A hull no source gives a list for (Mordu's Legion, CONCORD, the Triglavians, a mission hull): only what every wreck has.</summary>
    Generic,
    Angel,
    BloodRaiders,
    Sansha,
    Guristas,
    Serpentis,
    RogueDrone,
    Sleeper,
    Edencom,
    Amarr,
    Caldari,
    Gallente,
    Minmatar,
}

public enum WreckSize
{
    Small,
    Medium,
    Large,
    Capital,
}

/// <summary>How good the ship was: only a wreck above <see cref="Basic"/> can hold intact (Tech II) materials.</summary>
public enum SalvageTier
{
    Basic,
    Elite,
    Officer,
}

/// <summary>What the salvage of a wreck is drawn by.</summary>
public sealed record SalvageProfile(SalvageFamily Family, WreckSize Size, SalvageTier Tier, bool AdvancedSleeper = false);

/// <summary>
/// What can be salvaged from a wreck (DEVIATIONS "Salvage by the family of the wreck"). The materials of a family are the salvage tables players keep;
/// how often each comes up is EveJS's estimate, as nothing published states it.
/// </summary>
public static class SalvageRules
{
    /// <summary>The damaged materials, with the weight each is drawn by.</summary>
    private static readonly IReadOnlyDictionary<int, int> Damaged = new Dictionary<int, int>
    {
        [25588] = 171, // Scorched Telemetry Processor
        [25589] = 85, // Malfunctioning Shield Emitter
        [25590] = 57, // Contaminated Nanite Compound
        [25591] = 263, // Contaminated Lorentz Fluid
        [25592] = 22, // Defective Current Pump
        [25593] = 164, // Smashed Trigger Unit
        [25594] = 14, // Tangled Power Conduit
        [25595] = 71, // Alloyed Tritanium Bar
        [25596] = 172, // Broken Drone Transceiver
        [25597] = 96, // Damaged Artificial Neural Network
        [25598] = 154, // Tripped Power Circuit
        [25599] = 161, // Charred Micro Circuit
        [25600] = 169, // Burned Logic Circuit
        [25601] = 179, // Fried Interface Circuit
        [25602] = 65, // Thruster Console
        [25603] = 18, // Melted Capacitor Console
        [25604] = 97, // Conductive Polymer
        [25605] = 42, // Armor Plates
        [25606] = 111, // Ward Console
    };

    /// <summary>The four damaged circuits every wreck can hold, and the four intact ones every pirate wreck above the basic ones can.</summary>
    private static readonly int[] DamagedCircuits = [25598, 25599, 25600, 25601], IntactCircuits = [25617, 25618, 25619, 25620];

    /// <summary>The damaged materials a region's ships have besides the circuits: its empire's and its pirates' alike.</summary>
    private static readonly int[]
        AmarrDamaged = [25590, 25592, 25594, 25603, 25605],
        MinmatarDamaged = [25589, 25590, 25593, 25595, 25602, 25605],
        CaldariDamaged = [25588, 25589, 25597, 25604, 25606],
        GallenteDamaged = [25590, 25591, 25596, 25597, 25604, 25605];

    /// <summary>The intact materials of each pirate faction besides the circuits.</summary>
    private static readonly int[]
        AngelIntact = [25612, 25614, 25616, 25621],
        BloodIntact = [25613, 25616, 25622],
        SanshaIntact = [25609, 25611, 25616, 25624],
        GuristasIntact = [25607, 25608, 25616, 25625],
        SerpentisIntact = [25610, 25615, 25623];

    /// <summary>Thermoelectric Catalysts: by their own description only the most advanced Sleepers have them.</summary>
    private const int ThermoelectricCatalysts = 30252;

    private static readonly int[] Ancient =
    [
        30018, 30019, 30021, 30022, 30024, 30248, 30251, ThermoelectricCatalysts, 30254, 30258,
        30259, 30268, 30269, 30270, 30271, 45660, 45661, 45662, 45663,
    ];

    /// <summary>Electromagnetic Metaprismatic Sheeting, Hyperbolic Metatransistor Array and Ultraconducting Ablative Nanocable.</summary>
    private static readonly int[] Edencom = [54970, 54971, 54972];

    /// <summary>A family by how the name of its wreck begins, and by a word in the name of the ship, its group or its faction.</summary>
    private static readonly (SalvageFamily Family, Regex Wreck, Regex Ship)[] Families =
    [
        Named(SalvageFamily.BloodRaiders, "blood|bloodraider", "blood raiders?|dark blood|elder blood|corp(?:ii|um|us|ior|atis)"),
        Named(SalvageFamily.Sansha, "sanshas?", "(?:true )?sansha|cent(?:ii|um|us|ior|atis)"),
        Named(SalvageFamily.Angel, "angel", "angel|domination|gist(?:ii|um|ior|atis)?"),
        Named(SalvageFamily.Guristas, "guristas", "guristas|pith(?:i|um|or|atis)?"),
        Named(SalvageFamily.Serpentis, "serpentis", "serpentis|corel(?:i|um|ior|atis)"),
        Named(SalvageFamily.RogueDrone, "rogue|faction drone|pirate drone", "rogue drones?|infested|alv(?:i|um|us|ior|atis)"),
        Named(SalvageFamily.Sleeper, "sleeper", "sleepers?"),
        Named(SalvageFamily.Edencom, "edencom", "edencom"),
        Named(SalvageFamily.Amarr, "(?:mission )?(?:amarr|khanid|imperial navy)", "amarr|khanid|ammatar|imperial navy"),
        Named(SalvageFamily.Caldari, "(?:mission )?(?:caldari|state navy)", "caldari|state navy"),
        Named(SalvageFamily.Gallente, "(?:mission )?(?:gallente|federal navy)", "gallente|federation navy|federal navy"),
        Named(SalvageFamily.Minmatar, "(?:mission )?(?:minmatar|thukker|republic fleet)", "minmatar|thukker|republic fleet"),
    ];

    private static readonly Regex
        CapitalWreck = Word("titan|supercarrier|carrier|dreadnought|freighter|force auxiliary|rorqual"),
        LargeWreck = new(@"\b(?:large|battleship)\b|\bofficer wreck$", Options),
        MediumWreck = Word("medium|battlecruiser|cruiser|mining barge|hauler"),
        SmallWreck = Word("small|frigate|destroyer|shuttle|rookie ship"),
        LargeShip = Word("large|battleship|command ship|marauder|black ops"),
        MediumShip = Word("medium|battlecruiser|cruiser|logistics|recon|industrial"),
        Officer = Word("officer"),
        Elite = Word("commander|elite|overseer"),
        PirateNavy = new(@"^(?:domination|dark blood|dread guristas|true sansha|shadow serpentis)\b", Options),
        AdvancedSleeper = Word("advanced|upgraded");

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static Regex Word(string words) => new($@"\b(?:{words})\b", Options);

    private static (SalvageFamily, Regex, Regex) Named(SalvageFamily family, string wreck, string ship) =>
        (family, new Regex($@"^(?:{wreck})\b", Options), Word(ship));

    /// <summary>The family, size and tier of a wreck. The name of the wreck decides; what was destroyed is asked where the wreck's name says nothing.</summary>
    /// <param name="ship">The name of the destroyed NPC's ship; empty for a wreck that is not an NPC's.</param>
    /// <param name="group">The name of that ship's group.</param>
    /// <param name="faction">The name of the NPC's faction.</param>
    public static SalvageProfile ProfileOf(string wreck, string ship = "", string group = "", string faction = "")
    {
        var source = $"{ship} {group}";
        var family = FamilyBy(entry => entry.Wreck.IsMatch(wreck));
        if (family == SalvageFamily.Generic)
            family = FamilyBy(entry => entry.Ship.IsMatch(source));
        if (family == SalvageFamily.Generic)
            family = FamilyBy(entry => entry.Ship.IsMatch(faction));

        var size = CapitalWreck.IsMatch(wreck) ? WreckSize.Capital
            : LargeWreck.IsMatch(wreck) ? WreckSize.Large
            : MediumWreck.IsMatch(wreck) ? WreckSize.Medium
            : SmallWreck.IsMatch(wreck) ? WreckSize.Small
            : CapitalWreck.IsMatch(source) ? WreckSize.Capital
            : LargeShip.IsMatch(source) ? WreckSize.Large
            : MediumShip.IsMatch(source) ? WreckSize.Medium
            : WreckSize.Small;

        var tier = Officer.IsMatch(wreck) || Officer.IsMatch(source) ? SalvageTier.Officer
            : size == WreckSize.Capital || Elite.IsMatch(wreck) || Elite.IsMatch(source) || PirateNavy.IsMatch(ship) ? SalvageTier.Elite
            : SalvageTier.Basic;
        return new SalvageProfile(family, size, tier, family == SalvageFamily.Sleeper && AdvancedSleeper.IsMatch(wreck));
    }

    private static SalvageFamily FamilyBy(Func<(SalvageFamily Family, Regex Wreck, Regex Ship), bool> matches) =>
        Families.Where(matches).Select(entry => entry.Family).FirstOrDefault();

    /// <summary>What can be drawn from the wreck, damaged or intact, with the weight of each. A family without intact materials gives none.</summary>
    public static IReadOnlyList<(int TypeId, int Weight)> PoolOf(SalvageProfile profile, bool intact)
    {
        if (!intact)
        {
            return profile.Family switch
            {
                SalvageFamily.Angel or SalvageFamily.Minmatar => DamagedPool(MinmatarDamaged),
                SalvageFamily.BloodRaiders or SalvageFamily.Sansha or SalvageFamily.Amarr => DamagedPool(AmarrDamaged),
                SalvageFamily.Guristas or SalvageFamily.Caldari => DamagedPool(CaldariDamaged),
                SalvageFamily.Serpentis or SalvageFamily.Gallente => DamagedPool(GallenteDamaged),
                SalvageFamily.RogueDrone => [.. Damaged.Where(entry => entry.Key != 25597).Select(entry => (entry.Key, entry.Value))],
                SalvageFamily.Sleeper => Even(profile.AdvancedSleeper ? Ancient : [.. Ancient.Where(type => type != ThermoelectricCatalysts)]),
                SalvageFamily.Edencom => Even(Edencom),
                _ => DamagedPool([]),
            };
        }
        return profile.Family switch
        {
            // an empire's Tech II ships are made of what the pirates of its region use
            SalvageFamily.Angel or SalvageFamily.Minmatar => IntactPool(AngelIntact),
            SalvageFamily.BloodRaiders => IntactPool(BloodIntact),
            SalvageFamily.Sansha => IntactPool(SanshaIntact),
            SalvageFamily.Amarr => IntactPool([.. BloodIntact.Union(SanshaIntact)]),
            SalvageFamily.Guristas or SalvageFamily.Caldari => IntactPool(GuristasIntact),
            SalvageFamily.Serpentis or SalvageFamily.Gallente => IntactPool(SerpentisIntact),
            _ => [],
        };

        static (int, int)[] DamagedPool(int[] own) => [.. DamagedCircuits.Concat(own).Select(type => (type, Damaged[type]))];
        static (int, int)[] IntactPool(int[] own) => [.. IntactCircuits.Select(type => (type, 2)), .. own.Select(type => (type, 1))];
        static (int, int)[] Even(int[] types) => [.. types.Select(type => (type, 1))];
    }

    /// <summary>The chance that one draw from a wreck gives an intact material.</summary>
    public static double IntactChance(SalvageProfile profile) => profile.Tier switch
    {
        _ when PoolOf(profile, intact: true).Count == 0 => 0,
        SalvageTier.Officer => 0.35,
        SalvageTier.Elite => 0.15,
        _ => 0,
    };

    /// <summary>What a wreck gives when it is salvaged, merged by type. A small wreck is empty more often and gives less than a large one.</summary>
    public static IReadOnlyList<(int TypeId, long Quantity)> Roll(SalvageProfile profile, Func<double> random)
    {
        var (empty, draws, units) = profile.Size switch
        {
            WreckSize.Capital => (0.02, (Least: 4, Spread: 5), (Least: 2, Spread: 4)),
            WreckSize.Large => (0.08, (1, 3), (1, 3)),
            WreckSize.Medium => (0.14, (1, 2), (1, 2)),
            _ => (0.22, (1, 1), (1, 1)),
        };
        if (Next() < empty)
            return [];
        var intactChance = IntactChance(profile);
        var rewards = new Dictionary<int, long>();
        for (var left = Between(draws); left > 0; left--)
        {
            var type = Draw(PoolOf(profile, intactChance > 0 && Next() < intactChance), Next());
            rewards[type] = rewards.GetValueOrDefault(type) + Between(units);
        }
        return [.. rewards.Select(reward => (reward.Key, reward.Value))];

        double Next()
        {
            var value = random();
            return Math.Clamp(double.IsFinite(value) ? value : 0, 0, Math.BitDecrement(1d));
        }

        int Between((int Least, int Spread) range) => range.Spread == 1 ? range.Least : range.Least + (int)(Next() * range.Spread);
    }

    /// <summary>The entry of the pool that a roll in [0, 1) falls on.</summary>
    internal static int Draw(IReadOnlyList<(int TypeId, int Weight)> pool, double roll)
    {
        var remaining = roll * pool.Sum(entry => entry.Weight);
        foreach (var (typeId, weight) in pool)
        {
            remaining -= weight;
            if (remaining < 0)
                return typeId;
        }
        return pool[^1].TypeId;
    }
}
