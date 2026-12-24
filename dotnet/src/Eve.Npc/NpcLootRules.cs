using System.Text.RegularExpressions;

namespace Eve.Npc;

/// <summary>How special an item is, and of which pirates when it is theirs.</summary>
public enum LootGrade
{
    Normal,
    Faction,
    Deadspace,
    Officer,
    OverseerEffects,

    /// <summary>What no NPC with a rank leaves: the items of the empire navies (loyalty points buy them), storyline ones and the like.</summary>
    Unobtainable,
}

/// <summary>
/// The rules of who leaves what: the grade of an item against the rank of the NPC, the table an NPC rolls in place of one that is not for it, the named modules of the officers, and the tags.
/// The shares and chances are those of EveJS 261223.2, which names them its own choices where CCP publishes nothing (docs/reference/compat/DEVIATIONS.md).
/// </summary>
internal sealed class NpcLootRules
{
    private const double OfficerModuleChance = 0.5, EliteTagChance = 0.1, FactionTagChance = 0.5;
    private const int OfficerMeta = 5, DeadspaceMeta = 6, ModuleCategory = 7;

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly Regex DeadspaceItem = new(@"^(?<stem>pith|gist|corp|cent|core)[a-z]*\s+[abcx]-type\b", Options);
    private static readonly Regex NavyItem = new(@"\b(imperial|caldari|federation|ammatar|khanid) navy\b|\brepublic fleet\b|^navy\b", Options);
    private static readonly Regex Possessive = new(@"^(?<owner>.+?)('s|')\s", Options);
    private static readonly Regex CloneSoldier = new(@"\bClone Soldier (?<kind>Trainer|Recruiter|Transporter|Negotiator)$", Options);
    private static readonly Regex RankedName = new("^(?<name>.+) (?<rank>1st|2nd|3rd) Rank$", Options);
    private static readonly Regex Concord = new("^DED (Army |Special Ops )?(?<name>.+?)( (1st|2nd|3rd) Class)?$", Options);

    private static readonly (Regex Pattern, string Pirate)[] FactionItems =
    [
        (new(@"^(dread )?guristas\b", Options), "guristas"), (new(@"^(domination|arch angel)\b", Options), "angel"), (new(@"^(dark )?blood\b", Options), "blood"),
        (new("^(true )?sansha", Options), "sansha"), (new(@"^shadow \S", Options), "serpentis"),
    ];

    private static readonly HashSet<string> TagGroups = new(StringComparer.OrdinalIgnoreCase) { "criminal tags", "empire insignia drops", "security tags" };

    // the agents' missions and the empire customs had tables that gave nothing, or anything at all
    private static readonly HashSet<string> TablesWithoutLoot = new(StringComparer.Ordinal)
    {
        "generic_random_any", "parity_mission_generic_pending_loot", "parity_mission_amarr_empire_pending_loot", "parity_mission_caldari_state_pending_loot",
        "parity_mission_gallente_federation_pending_loot", "parity_mission_minmatar_republic_pending_loot", "parity_storyline_mission_pending_loot",
        "parity_mission_special_entities_pending_loot",
    };

    private static readonly Regex SpecialTable = new("^(loot_[a-z_]+_belt_commander|parity_[a-z_]+_(officer|deadspace)|parity_deadspace_overseer_pending_loot)$", Options);

    private static readonly Dictionary<string, string> OfficerTables = new()
    {
        ["guristas"] = "parity_guristas_officer", ["angel"] = "parity_angel_officer", ["blood"] = "parity_blood_raider_officer", ["sansha"] = "parity_sansha_officer",
        ["serpentis"] = "parity_serpentis_officer",
    };

    /// <summary>Plain loot of the size of the hull: what an NPC leaves whose own table is of a grade it does not leave.</summary>
    private static readonly LootTable NormalLoot = new(
        "npc_normal_hull_loot", "rule", 1, 3, 0.18, false, false, null, null,
        [Plain("ammo", 6, 25, 100), Plain("module", 3), Plain("utility", 2)], true);

    // Tritanium first; each mineral after it is a third as common and comes in stacks of a third
    private static readonly int[] Minerals = [34, 35, 36, 37, 38, 39, 40, 11399];
    private const double MineralStep = 0.3, LargestTritaniumStack = 25_000_000, LargestCargoBounty = 1_000_000;

    private static readonly (string Family, string FactionFamily, string Pirate)[] TagFamilies =
    [
        ("Angel", "Domination", "angel"), ("Blood", "Dark Blood", "blood"), ("Guristas", "Dread Guristas", "guristas"), ("Sansha", "True Sansha", "sansha"),
        ("Serpentis", "Shadow Serpentis", "serpentis"),
    ];

    private readonly Dictionary<string, LootType> _tags;
    private readonly Dictionary<string, LootType[]> _modulesOfOfficer;
    private readonly HashSet<int> _officerModules;

    /// <param name="officers">The names of the officers' hulls.</param>
    public NpcLootRules(IReadOnlyCollection<LootType> pool, IReadOnlyCollection<string> officers)
    {
        _tags = pool.Where(type => TagGroups.Contains(type.GroupName)).DistinctBy(type => type.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(type => type.Name, StringComparer.OrdinalIgnoreCase);
        // a module is an officer's by its whole name or by a first name no other officer has
        var owners = officers.Distinct().GroupBy(name => name.Split(' ')[0]).Where(group => group.Count() == 1)
            .Select(group => (Owner: group.Key, Officer: group.First()))
            .Concat(officers.Select(name => (Owner: name, Officer: name)))
            .DistinctBy(pair => pair.Owner).ToDictionary(pair => pair.Owner, pair => pair.Officer);
        _modulesOfOfficer = pool.Where(type => type.CategoryId == ModuleCategory)
            .Select(type => (Type: type, Match: Possessive.Match(type.Name)))
            .Where(named => named.Match.Success && owners.ContainsKey(named.Match.Groups["owner"].Value))
            .GroupBy(named => owners[named.Match.Groups["owner"].Value], named => named.Type)
            .ToDictionary(group => group.Key, group => group.ToArray());
        _officerModules = [.. _modulesOfOfficer.Values.SelectMany(types => types).Select(type => type.TypeId)];
    }

    private static LootSelector Plain(string kind, int weight, int? min = null, int? max = null) => new(kind, "", "low", [], [], [], [], weight, min, max);

    public (LootGrade Grade, string? Pirate) GradeOf(LootType type, bool special)
    {
        if (!special || TagGroups.Contains(type.GroupName) || type.CategoryId == 9)
        {
            return (LootGrade.Normal, null);
        }
        if (type.MetaGroupId == OfficerMeta || _officerModules.Contains(type.TypeId))
        {
            return (LootGrade.Officer, null);
        }
        if (DeadspaceItem.Match(type.Name) is { Success: true } deadspace)
        {
            return (LootGrade.Deadspace, deadspace.Groups["stem"].Value.ToLowerInvariant() switch
            {
                "pith" => "guristas", "gist" => "angel", "corp" => "blood", "cent" => "sansha", _ => "serpentis",
            });
        }
        if (type.MetaGroupId == DeadspaceMeta || NavyItem.IsMatch(type.Name))
        {
            return (LootGrade.Unobtainable, null);
        }
        if (Array.Find(FactionItems, item => item.Pattern.IsMatch(type.Name)).Pirate is { } pirate)
        {
            return (LootGrade.Faction, pirate);
        }
        return (type.GroupName.Equals("overseer personal effects", StringComparison.OrdinalIgnoreCase) ? LootGrade.OverseerEffects : LootGrade.Unobtainable, null);
    }

    /// <summary>Whether an NPC leaves an item of that grade: a special one only from the ranks that have it, and a pirate's only from an NPC of the same pirates.</summary>
    public static bool MayLeave(NpcDropper npc, (LootGrade Grade, string? Pirate) item) => item.Grade switch
    {
        LootGrade.Normal => true,
        // an officer's modules come from that officer alone, not from a table
        LootGrade.Officer => false,
        _ when npc.Rank == NpcRank.Own => true,
        LootGrade.Faction => npc.Rank is not NpcRank.Normal && item.Pirate == npc.Pirate,
        LootGrade.Deadspace => npc.Rank is NpcRank.Deadspace or NpcRank.Overseer && item.Pirate == npc.Pirate,
        LootGrade.OverseerEffects => npc.Rank == NpcRank.Overseer,
        _ => false,
    };

    /// <summary>The table the NPC rolls: minerals for a hauler, and plain loot where its own table is empty or of a grade it does not leave.</summary>
    public static LootTable TableOf(LootTable own, NpcDropper npc, Func<string, LootTable?>? tables)
    {
        if (npc.CargoBounty is { } bounty)
        {
            return MineralsFor(bounty, own);
        }
        if (npc.Rank == NpcRank.Own)
        {
            return own;
        }
        if (TablesWithoutLoot.Contains(own.Id) || (npc.Rank == NpcRank.Normal && SpecialTable.IsMatch(own.Id)))
        {
            return NormalLoot with { GuaranteedEntries = own.GuaranteedEntries };
        }
        return npc is { Rank: NpcRank.Officer, Pirate: { } pirate } && own.Selectors.Count == 0 && own.GuaranteedEntries is not { Count: > 0 }
            ? tables?.Invoke(OfficerTables[pirate]) ?? own
            : own;
    }

    private static LootTable MineralsFor(double bounty, LootTable own)
    {
        var stack = Math.Round(LargestTritaniumStack * Math.Pow(Math.Clamp(bounty, 0, LargestCargoBounty) / LargestCargoBounty, 1.5));
        var selectors = Minerals.Select((typeId, tier) =>
        {
            var share = Math.Pow(MineralStep, tier);
            var most = Math.Max(1, (int)Math.Round(stack * share));
            return new LootSelector("cargo", "", "", [], [], [], [], Math.Max(1, (int)Math.Round(10_000 * share)), Math.Max(1, most / 2), most, false, [typeId]);
        }).ToArray();
        return new LootTable("npc_transport_minerals", "rule", 2, 5, 0, false, false, null, null, selectors, true, own.GuaranteedEntries);
    }

    /// <summary>One of the modules that carry the officer's name, in every second wreck, of the size of its hull where there is one.</summary>
    public LootType? OfficerModule(NpcDropper npc, Func<LootType, string?> sizeOf, Func<double> random)
    {
        if (npc.Rank != NpcRank.Officer || !_modulesOfOfficer.TryGetValue(npc.HullName, out var modules) || random() >= OfficerModuleChance)
        {
            return null;
        }
        var fitting = modules.Where(module => sizeOf(module) is not ("small" or "medium" or "large" or "capital") || sizeOf(module) == npc.SizeBand).ToArray();
        return Pick(fitting.Length > 0 ? fitting : modules, random);
    }

    /// <summary>
    /// The tag an NPC leaves, if any: a clone soldier's, the one with the NPC's own name, the insignia of its navy, or the tag of its rank among the pirates, which an overseer always has, a
    /// faction spawn in half of the wrecks and an elite in a tenth.
    /// </summary>
    public LootType? Tag(NpcDropper npc, Func<double> random)
    {
        if (CloneSoldier.Match(npc.Name) is { Success: true } soldier && Named($"Clone Soldier {soldier.Groups["kind"].Value} Tag") is { } security)
        {
            return security;
        }
        if (Named($"{npc.Name}'s Tag") is { } own)
        {
            return own;
        }
        if (InsigniaNames(npc.Name).Select(Named).FirstOrDefault(type => type is not null) is { } insignia)
        {
            return insignia;
        }
        var chance = npc.Rank == NpcRank.Overseer ? 1 : npc.IsFactionSpawn ? FactionTagChance : npc.IsElite ? EliteTagChance : 0;
        if (chance == 0 || npc.Pirate is null || TiersOf(npc.HullClass) is not { } tiers)
        {
            return null;
        }
        var family = Array.Find(TagFamilies, f => f.Pirate == npc.Pirate);
        var name = npc.Rank != NpcRank.Overseer && npc.IsFactionSpawn ? family.FactionFamily : family.Family;
        var tags = tiers.Select(tier => Named($"{name} {tier} Tag")).OfType<LootType>().ToArray();
        return tags.Length == 0 || (chance < 1 && random() >= chance) ? null : Pick(tags, random);
    }

    private LootType? Named(string name) => _tags.GetValueOrDefault(name);

    private static IEnumerable<string> InsigniaNames(string name)
    {
        if (RankedName.Match(name) is { Success: true } ranked)
        {
            yield return $"{ranked.Groups["name"].Value} Insignia {new string('I', ranked.Groups["rank"].Value[0] - '0')}";
            yield break;
        }
        yield return $"{name} Insignia";
        yield return $"{name} Insignia I";
        yield return $"{name}'s Insignia";
        if (Concord.Match(name) is { Success: true } concord)
        {
            yield return $"CONCORD {concord.Groups["name"].Value} Emblem";
        }
    }

    private static string[]? TiersOf(string? hullClass) => hullClass switch
    {
        "frigate" => ["Copper", "Bronze"],
        "destroyer" => ["Silver", "Electrum"],
        "cruiser" => ["Brass", "Gold"],
        "battlecruiser" => ["Palladium", "Platinum"],
        "battleship" or "capital" => ["Crystal", "Diamond"],
        _ => null,
    };

    private static LootType Pick(LootType[] types, Func<double> random) => types.Length == 1 ? types[0] : types[Math.Min(types.Length - 1, (int)(random() * types.Length))];
}
