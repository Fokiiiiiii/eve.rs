using System.Text.RegularExpressions;
using Eve.Dogma;

namespace Eve.Npc;

/// <summary>What an NPC is as far as its loot goes. <see cref="Own"/> are the NPCs whose loot is of their own kind (rogue drones, Sleepers, Triglavians, Drifters, abyssal ones).</summary>
public enum NpcRank
{
    Normal,
    Own,
    Faction,
    Deadspace,
    Overseer,
    Officer,
}

/// <summary>
/// The NPC that leaves a wreck, read once from the type of its hull and its profile: its rank, the pirates it belongs to (<c>guristas</c>, <c>angel</c>, <c>blood</c>, <c>sansha</c>,
/// <c>serpentis</c>), the size of its hull, the weapons it uses and the layer it tanks on. The facts behind it are of EveJS 261223.2 (docs/reference/compat/DEVIATIONS.md).
/// </summary>
public sealed record NpcDropper(string Name, string HullName, NpcRank Rank, string? Pirate, string? HullClass, IReadOnlySet<string> Weapons, string? Tank, double? CargoBounty)
{
    private const int GfxTurret = 245, EntityMissileType = 507, Capacity = 38, MissileLaunching = 569;
    private const double FreighterCapacity = 100_000, FreighterBounty = 250_000, TransportBounty = 25_000;
    private static readonly int[] TurretAttacks = [10, 6995];
    private static readonly int[] TurretDamages = [114, 116, 117, 118];
    private static readonly int[] ShieldRepairs = [876, 2192, 2193, 2194, 5371, 6990];
    private static readonly int[] ArmorRepairs = [878, 2195, 2196, 2197, 5370, 6884];

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly Regex OwnGroup = new(@"\b(rogue drones?|sleepers?|triglavian|drifters?|abyssal)\b", Options);
    private static readonly Regex OfficerGroup = new("^asteroid .+ officer( (?<hull>frigate|cruiser))?$", Options);
    private static readonly Regex CommanderGroup = new("^asteroid .+ commander (frigate|destroyer|cruiser|battlecruiser|battleship)$", Options);
    private static readonly Regex HaulerGroup = new("^asteroid (?!rogue drone).+ hauler$", Options);
    private static readonly Regex TransportGroup = new("^(convoy|mission faction (haulers|transports))$", Options);
    private static readonly Regex MixedGroup = new("^(deadspace (?!overseer)|mission |storyline )", Options);
    private static readonly Regex TransportName = new(@"\b(transport|hauler|freighter|courier)\b", Options);
    private static readonly Regex NeverTransport = new(@"\b(clone soldier|orca|hulk)\b", Options);

    // the first that matches counts: a battlecruiser is also a cruiser by its word
    private static readonly (Regex Pattern, string Class)[] HullWords =
    [
        (new(@"\b(dreadnought|carrier|super ?carrier|titan|force auxiliary|capital)s?\b", Options), "capital"),
        (new(@"\bbattle ?cruisers?\b", Options), "battlecruiser"),
        (new(@"\bbattleships?\b", Options), "battleship"),
        (new(@"\bcruisers?\b", Options), "cruiser"),
        (new(@"\bdestroyers?\b", Options), "destroyer"),
        (new(@"\bfrigates?\b", Options), "frigate"),
    ];

    private static readonly (Regex Pattern, string Pirate)[] PirateGroups =
    [
        (new(@"\bangel cartel\b", Options), "angel"), (new(@"\bblood raiders?\b", Options), "blood"), (new(@"\bguristas\b", Options), "guristas"),
        (new(@"\bsansha's nation\b", Options), "sansha"), (new(@"\bserpentis\b", Options), "serpentis"),
    ];

    private static readonly (Regex Pattern, string Pirate)[] FactionSpawns =
    [
        (new(@"^dread (guristas|pith[a-z]*)\b", Options), "guristas"), (new(@"^(gist[a-z]* )?domination\b", Options), "angel"),
        (new(@"^dark (blood|corp[a-z]*)\b", Options), "blood"), (new("^true (sansha|cent[a-z]*)", Options), "sansha"),
        (new(@"^shadow (serpentis|core[a-z]*)\b", Options), "serpentis"),
    ];

    private static readonly (Regex Pattern, string Pirate)[] Elites =
    [
        (new(@"^dire (guristas|pith[a-z]*)\b", Options), "guristas"), (new(@"^arch (angel|gist[a-z]*)\b", Options), "angel"),
        (new(@"^elder (blood|corp[a-z]*)\b", Options), "blood"), (new(@"^(sansha's|cent[a-z]*) loyal\b", Options), "sansha"),
        (new(@"^(core[a-z]* )?guardian (?!angels\b)", Options), "serpentis"),
    ];

    // the name of a pirate or of the deadspace hulls it flies, first in the name or after the word of a faction spawn
    private static readonly (Regex Pattern, string Pirate)[] NameRoots =
    [
        (new(@"^((dark|dread|true|shadow) )?(angel|domination|gist|gistii|gistum|gistior|gistatis)\b", Options), "angel"),
        (new(@"^((dark|dread|true|shadow) )?(blood|corpii|corpum|corpus|corpior|corpatis)\b", Options), "blood"),
        (new(@"^((dark|dread|true|shadow) )?(guristas?|pith|pithi|pithum|pithior|pithatis)\b", Options), "guristas"),
        (new(@"^((dark|dread|true|shadow) )?(sansha|centii|centum|centus|centior|centatis)\b", Options), "sansha"),
        (new(@"^((dark|dread|true|shadow) )?(serpentis|coreli|corelum|corelior|corelatis)\b", Options), "serpentis"),
    ];

    // two overseers whose names and profiles say nothing of their pirates: Captain Blood Raven and the 5/10 DED Angel Big Boss
    private static readonly Dictionary<int, string> PirateOfHull = new() { [26832] = "blood", [3891] = "angel" };

    private static readonly Dictionary<int, string> PirateOfFaction = new()
    {
        [500010] = "guristas", [500011] = "angel", [500012] = "blood", [500019] = "sansha", [500020] = "serpentis",
    };

    public int HullTypeId { get; init; }

    /// <summary>Whether the NPC is a commander of the asteroid belts ("Asteroid ... Commander Cruiser").</summary>
    public bool IsCommander { get; init; }

    /// <summary>The size of what fits the hull: <c>small</c>, <c>medium</c>, <c>large</c> or <c>capital</c>; <c>unsized</c> for a hull that is no ship (only what has no size comes from it).</summary>
    public string SizeBand => HullClass switch
    {
        "frigate" or "destroyer" => "small",
        "cruiser" or "battlecruiser" => "medium",
        "battleship" => "large",
        "capital" => "capital",
        _ => "unsized",
    };

    /// <summary>Whether the NPC is one of the faction spawns of its own pirates (a Dread Guristas of the Guristas).</summary>
    public bool IsFactionSpawn => Pirate is not null && First(Name, FactionSpawns) == Pirate;

    /// <summary>Whether the NPC flies the elite hull of its own pirates (a Dire Guristas, an Arch Gistii).</summary>
    public bool IsElite => Pirate is not null && First(Name, Elites) == Pirate;

    public static bool IsOfficerGroup(string groupName) => OfficerGroup.IsMatch(groupName);

    /// <param name="groupNameOf">The name of the group of a type, for the turret a hull shows.</param>
    public static NpcDropper Of(NpcProfile profile, TypeDef hull, string hullName, string groupName, Func<int, string?> groupNameOf)
    {
        var name = profile.Name.Trim().Length > 0 ? profile.Name.Trim() : hullName;
        var hullClass = HullClassOf(groupName);
        var pirateOfGroup = First(groupName, PirateGroups);
        var rank = OwnGroup.IsMatch(groupName) ? NpcRank.Own
            : OfficerGroup.IsMatch(groupName) ? NpcRank.Officer
            : groupName.StartsWith("deadspace overseer", StringComparison.OrdinalIgnoreCase) ? NpcRank.Overseer
            : groupName.StartsWith("deadspace ", StringComparison.OrdinalIgnoreCase) && pirateOfGroup is not null && hullClass is not (null or "capital") ? NpcRank.Deadspace
            : First(hullName, FactionSpawns) is not null || (groupName.StartsWith("asteroid ", StringComparison.OrdinalIgnoreCase) && pirateOfGroup is not null && hullClass == "capital") ? NpcRank.Faction
            : NpcRank.Normal;
        var pirate = rank == NpcRank.Own ? null
            : profile.FactionId > 0 ? PirateOfFaction.GetValueOrDefault(profile.FactionId)
            : PirateOfHull.GetValueOrDefault(hull.TypeId) ?? (rank == NpcRank.Officer ? pirateOfGroup : null) ?? First(name, NameRoots);
        return new NpcDropper(name, hullName, rank, pirate, hullClass, WeaponsOf(hull, groupNameOf), TankOf(hull), CargoBountyOf(profile, hull, name, hullName, groupName))
        {
            HullTypeId = hull.TypeId,
            IsCommander = CommanderGroup.IsMatch(groupName),
        };
    }

    /// <summary>The class of ship the group of a hull names (<c>frigate</c> to <c>battleship</c>, or <c>capital</c>), or nothing.</summary>
    public static string? HullClassOf(string groupName)
    {
        var officer = OfficerGroup.Match(groupName);
        return !officer.Success ? First(groupName, HullWords) : officer.Groups["hull"] is { Success: true } hull ? hull.Value.ToLowerInvariant() : "battleship";
    }

    /// <summary>What the cargo of a hauler or a transport is measured by, or nothing for an NPC that fights: its own bounty, else the one of the belt hauler of its size.</summary>
    private static double? CargoBountyOf(NpcProfile profile, TypeDef hull, string name, string hullName, string groupName)
    {
        if (NeverTransport.IsMatch(name) || NeverTransport.IsMatch(hullName)
            || !(HaulerGroup.IsMatch(groupName) || TransportGroup.IsMatch(groupName) || (MixedGroup.IsMatch(groupName) && TransportName.IsMatch(name))))
        {
            return null;
        }
        return profile.Bounty > 0 ? profile.Bounty : hull.Attributes.GetValueOrDefault(Capacity) >= FreighterCapacity ? FreighterBounty : TransportBounty;
    }

    private static HashSet<string> WeaponsOf(TypeDef hull, Func<int, string?> groupNameOf)
    {
        var weapons = new HashSet<string>(StringComparer.Ordinal);
        if (groupNameOf((int)hull.Attributes.GetValueOrDefault(GfxTurret)) is { } turret && LootWeapons.OfModuleGroup(turret) is { } family
            && (family == LootWeapons.Mining || ShootsWithDamage(hull)))
        {
            weapons.Add(family);
        }
        if (hull.EffectIds.Contains(MissileLaunching) && hull.Attributes.GetValueOrDefault(EntityMissileType) > 0)
        {
            weapons.Add(LootWeapons.Missile);
        }
        return weapons;
    }

    private static bool ShootsWithDamage(TypeDef hull) =>
        hull.EffectIds.Any(TurretAttacks.Contains) && TurretDamages.Sum(id => Math.Max(0, hull.Attributes.GetValueOrDefault(id))) > 0
        && (!hull.Attributes.TryGetValue(NpcArmament.DamageMultiplier, out var multiplier) || multiplier > 0);

    /// <summary>The layer the hull repairs; with neither or both, the one that takes more damage.</summary>
    private static string? TankOf(TypeDef hull)
    {
        var (shieldRepair, armorRepair) = (hull.EffectIds.Any(ShieldRepairs.Contains), hull.EffectIds.Any(ArmorRepairs.Contains));
        if (shieldRepair != armorRepair)
        {
            return shieldRepair ? "shield" : "armor";
        }
        var (shield, armor) = (Endurance(hull, 263, 271), Endurance(hull, 265, 267));
        return shield > armor ? "shield" : armor > shield ? "armor" : null;
    }

    private static double Endurance(TypeDef hull, int hitPoints, int firstResonance)
    {
        var points = Math.Max(0, hull.Attributes.GetValueOrDefault(hitPoints));
        var resonance = Enumerable.Range(firstResonance, 4).Average(id => Math.Max(0, hull.Attributes.GetValueOrDefault(id, 1)));
        return points <= 0 ? 0 : resonance > 0 ? points / resonance : double.PositiveInfinity;
    }

    private static string? First(string text, (Regex Pattern, string Value)[] patterns) => Array.Find(patterns, p => p.Pattern.IsMatch(text)).Value;
}

/// <summary>The kinds of weapon a module or a charge belongs to, and the layer a tank module is for.</summary>
public static class LootWeapons
{
    public const string Mining = "mining", Missile = "missile";
    private const int ModuleCategory = 7, ChargeCategory = 8;

    private static readonly Dictionary<string, string> ModuleGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["energy weapon"] = "energy", ["hybrid weapon"] = "hybrid", ["projectile weapon"] = "projectile", ["precursor weapon"] = "precursor", ["vorton projector"] = "vorton",
        ["mining laser"] = Mining, ["citizen mining laser"] = Mining, ["frequency mining laser"] = Mining, ["strip miner"] = Mining,
    };

    private static readonly Dictionary<string, string> ChargeGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["frequency crystal"] = "energy", ["advanced beam laser crystal"] = "energy", ["advanced pulse laser crystal"] = "energy",
        ["hybrid charge"] = "hybrid", ["advanced railgun charge"] = "hybrid", ["advanced blaster charge"] = "hybrid",
        ["projectile ammo"] = "projectile", ["advanced autocannon ammo"] = "projectile", ["advanced artillery ammo"] = "projectile",
        ["exotic plasma charge"] = "precursor", ["advanced exotic plasma charge"] = "precursor", ["condenser pack"] = "vorton", ["advanced condenser pack"] = "vorton",
        ["mining crystal"] = Mining, ["mercoxit mining crystal"] = Mining,
    };

    private static readonly HashSet<string> ShieldGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "shield booster", "ancillary shield booster", "shield boost amplifier", "shield extender", "shield hardener", "flex shield hardener", "shield resistance amplifier",
    };

    private static readonly HashSet<string> ArmorGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "armor repair unit", "ancillary armor repairer", "armor plate", "armor hardener", "flex armor hardener", "armor resistance shift hardener", "armor coating", "energized armor membrane",
    };

    private static readonly Regex MissileGroup = new(@"\b(missiles?|rocket|torpedo)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string? OfModuleGroup(string groupName) =>
        ModuleGroups.GetValueOrDefault(groupName) ?? (groupName.StartsWith("missile launcher ", StringComparison.OrdinalIgnoreCase) ? Missile : null);

    public static string? Of(LootType type) => type.CategoryId switch
    {
        ModuleCategory => OfModuleGroup(type.GroupName),
        ChargeCategory => ChargeGroups.GetValueOrDefault(type.GroupName)
            ?? (MissileGroup.IsMatch(type.GroupName) && !type.GroupName.Contains("script", StringComparison.OrdinalIgnoreCase) ? Missile : null),
        _ => null,
    };

    public static string? TankLayerOf(LootType type) =>
        type.CategoryId != ModuleCategory ? null : ShieldGroups.Contains(type.GroupName) ? "shield" : ArmorGroups.Contains(type.GroupName) ? "armor" : null;
}
