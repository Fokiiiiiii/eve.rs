using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Eve.Dogma;
using Eve.Sde;

namespace Eve.Npc;

/// <param name="MetaGroupId">2 tech two, 3 storyline, 4 faction, 5 officer, 6 deadspace; 0 when the type names none.</param>
/// <param name="ChargeSize">1 small to 4 extra large for a turret and its charges, else 0.</param>
/// <param name="WearsOut">Whether the charge is a crystal that is damaged by use.</param>
public sealed record LootType(int TypeId, string Name, string GroupName, int CategoryId, int MetaGroupId = 0, int ChargeSize = 0, bool WearsOut = false);

/// <summary>
/// One rule of a loot table: a kind of item (how big, how rare, what it is called) drawn at a weight, and how many of it. <see cref="Kind"/> is <c>ammo</c>, <c>module</c>, <c>utility</c>,
/// <c>trash</c> or anything else for no restriction on the kind; <see cref="Grade"/> lets the special grades (faction, deadspace, officer, ...) in.
/// </summary>
public sealed record LootSelector(
    string Kind, string SizeBand, string Grade, IReadOnlyList<string> NameIncludes, IReadOnlyList<string> NameExcludes, IReadOnlyList<string> GroupNames,
    IReadOnlyList<int> CategoryIds, int? Weight, int? QuantityMin, int? QuantityMax, bool? Singleton = null, IReadOnlyList<int>? TypeIds = null);

public sealed record LootGuaranteedEntry(int TypeId, int Quantity, bool Singleton, int? MaxQuantity = null);

public sealed record LootTable(
    string Id, string Mode, int? MinEntries, int? MaxEntries, double EmptyChance, bool AllowDuplicates, bool DisableRandomLoot, int? StackableMin, int? StackableMax,
    IReadOnlyList<LootSelector> Selectors, bool HasSelectors, IReadOnlyList<LootGuaranteedEntry>? GuaranteedEntries = null);

/// <summary>An item an NPC leaves: what it is, how many (a stack of them) and whether it is a single unit item (a module or a ship: one each, not a stack).</summary>
public sealed record LootDrop(int TypeId, string Name, long Quantity, bool Singleton)
{
    /// <summary>The runs of a blueprint copy (its efficiencies are 0), or null for anything else.</summary>
    public int? BlueprintRuns { get; init; }
}

public sealed class NpcLoot
{
    private const int MunitionCategory = 8, ModuleCategory = 7, BlueprintCategory = 9, MostSpares = 8;

    // JavaScript's \b and \w are ASCII, and the reference's patterns are JavaScript's
    private const RegexOptions Js = RegexOptions.ECMAScript | RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly HashSet<string> AmmoGroups =
    [
        "projectile ammo", "hybrid charge", "frequency crystal", "light missile", "heavy missile", "cruise missile", "rocket", "torpedo", "heavy assault missile",
        "mining crystal", "mercoxit mining crystal",
    ];

    private static readonly HashSet<string> UtilityGroups =
    [
        "armor repair unit", "armor plate", "armor hardener", "armor coating", "energized armor membrane", "shield booster", "shield extender", "shield hardener",
        "shield resistance amplifier", "capacitor recharger", "capacitor battery", "capacitor booster", "capacitor power relay", "capacitor flux coil", "shield power relay",
        "shield flux coil", "propulsion module",
    ];

    private static readonly HashSet<string> ModuleGroups =
    [
        "energy weapon", "hybrid weapon", "projectile weapon", "missile launcher light", "missile launcher rapid light", "missile launcher heavy", "missile launcher heavy assault",
        "missile launcher cruise", "missile launcher rocket", "missile launcher torpedo",
        "mining laser", "citizen mining laser", "frequency mining laser", "strip miner", .. UtilityGroups,
    ];

    private static readonly Regex SpecialGrade = new(
        string.Join('|',
        [
            @"\bdread guristas\b", @"\bdomination\b", @"\bdark blood\b", @"\btrue sansha", @"\bshadow serpentis\b", @"\bofficer\b", @"\boverseer\b", @"\bdeadspace\b", @"\bcommander\b",
            @"\bblueprint\b", @"\bmutaplasmid\b", @"\babyssal\b", @"\barch angel\b", @"\bguardian\b", @"\bimperial navy\b", @"\bcaldari navy\b", @"\bfederation navy\b",
            @"\brepublic fleet\b", @"\bnavy\b", @"\bguristas\b", @"\bserpentis\b", @"\bblood\b", @"\bsansha", @"\bfleet\b", @"\bshadow\b", @"\bpolarized\b", @"\bconcord\b",
            @"\bthukker\b", @"\bsisters\b", @"\bmordu", @"\bammatar\b", @"\bkhanid\b", @"\baugmented\b", @"\bintegrated\b", @"\bmodified\b", @"\b[abcx]-type\b", @"\bcivilian\b",
            @"\bsyndicate\b", @"\bsmuggler", @"\bcosmos\b", @"\bfestival\b", @"\bevent\b",
        ]), Js);

    private static readonly Regex TechTwo = new(@"\bII\b", RegexOptions.ECMAScript | RegexOptions.Compiled);
    private static readonly Regex NotTrash = new("skill|skin|blueprint|plex|extractor|injector|biomass", Js);
    private static readonly Regex MetalScraps = new("^metal scraps$", Js);
    private readonly LootType[] _pool;
    private readonly Dictionary<int, LootType> _typesById;
    private readonly Dictionary<int, LootType> _catalogue;
    private readonly NpcLootRules _rules;
    private readonly ConcurrentDictionary<LootSelector, LootType[]> _candidates = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<int, (LootGrade Grade, string? Pirate)> _grades = new();

    /// <summary>The types everything is drawn from; a type without a name, and a wreck, is never drawn (the caller leaves out what is not published).</summary>
    /// <param name="hulls">The types that are never drawn but say what an NPC is: the hulls of the NPCs and the turrets they show, published or not.</param>
    public NpcLoot(IEnumerable<LootType> types, IEnumerable<LootType>? hulls = null)
    {
        _pool = [.. types.Where(t => t.TypeId > 0 && t.Name.Trim().Length > 0 && !t.GroupName.Trim().Equals("wreck", StringComparison.OrdinalIgnoreCase))];
        _typesById = _pool.ToDictionary(type => type.TypeId);
        _catalogue = new Dictionary<int, LootType>(_typesById);
        foreach (var hull in hulls ?? [])
        {
            _catalogue.TryAdd(hull.TypeId, hull);
        }
        _rules = new NpcLootRules(_pool, [.. _catalogue.Values.Where(type => NpcDropper.IsOfficerGroup(type.GroupName)).Select(type => type.Name)]);
    }

    public int PoolSize => _pool.Length;

    /// <summary>The types of the static data a plain draw and the rules choose from: every published type with the name and the category of its group.</summary>
    public static async Task<NpcLoot> LoadAsync(SdeReader sde, CancellationToken cancellationToken = default)
    {
        const int chargeSize = 128, crystalsGetDamaged = 786;
        var groups = (await sde.ReadAsync("groups", cancellationToken: cancellationToken))
            .ToDictionary(g => (int)g.Key, g => (Name: g.Doc.TryGetProperty("name", out var n) ? SdeReader.English(n) : "", Category: g.Doc.GetProperty("categoryID").GetInt32()));
        var sizes = await AttributeAsync(chargeSize);
        var damaged = await AttributeAsync(crystalsGetDamaged);
        var types = (await sde.ReadTypeSummariesAsync(cancellationToken)).Where(t => groups.ContainsKey(t.GroupId)).ToLookup(
            t => t.Published,
            t => new LootType(t.TypeId, t.Name, groups[t.GroupId].Name, groups[t.GroupId].Category, t.MetaGroupId, (int)sizes.GetValueOrDefault(t.TypeId), damaged.GetValueOrDefault(t.TypeId) > 0));
        return new NpcLoot(types[true], types[false]);

        async Task<Dictionary<int, double>> AttributeAsync(int attributeId) =>
            (await sde.ReadContainingAsync("typeDogma", $$"""{"dogmaAttributes":[{"attributeID":{{attributeId}}}]}""", cancellationToken)).ToDictionary(
                row => (int)row.Key,
                row => row.Doc.GetProperty("dogmaAttributes").EnumerateArray().First(a => a.GetProperty("attributeID").GetInt32() == attributeId).GetProperty("value").GetDouble());
    }

    /// <summary>What the NPC of a profile is as far as its loot goes; nothing when the hull is not in the static data.</summary>
    public NpcDropper? DropperOf(NpcProfile profile, TypeDef? hull) =>
        hull is not null && _catalogue.TryGetValue(hull.TypeId, out var type)
            ? NpcDropper.Of(profile, hull, type.Name, type.GroupName, id => _catalogue.GetValueOrDefault(id)?.GroupName)
            : null;

    /// <summary>
    /// What an NPC leaves: the table that is for it (<see cref="NpcLootRules.TableOf"/>), with nothing in it that an NPC of its rank, its pirates, its size and its weapons does not have, at most one
    /// stack of charges and no salvage; then the module of an officer and the tag.
    /// </summary>
    /// <param name="tables">The authored tables by id, for an officer whose own is empty.</param>
    /// <param name="place">Where it died: with it, the blueprint copies the NPC leaves (<see cref="NpcBlueprints"/>) are added.</param>
    public IReadOnlyList<LootDrop> Roll(LootTable? table, NpcDropper? npc, Func<double> random, Func<string, LootTable?>? tables = null, NpcDeathPlace? place = null)
    {
        var drops = RollTables(table, npc, random, tables);
        return npc is null || place is null ? drops : [.. drops, .. NpcBlueprints.Roll(npc, place, random, id => _typesById.GetValueOrDefault(id)?.Name)];
    }

    private IReadOnlyList<LootDrop> RollTables(LootTable? table, NpcDropper? npc, Func<double> random, Func<string, LootTable?>? tables)
    {
        if (npc is null || table is null || _pool.Length == 0)
        {
            return Roll(table, random);
        }
        var drops = new List<LootDrop>(RollTable(NpcLootRules.TableOf(table, npc, tables), random, npc));
        foreach (var extra in (LootType?[])[_rules.OfficerModule(npc, LootSize.Of, random), _rules.Tag(npc, random)])
        {
            if (extra is not null)
            {
                drops.Add(new LootDrop(extra.TypeId, extra.Name, 1, SingletonOf(extra)));
            }
        }
        return drops;
    }

    /// <summary>What the table leaves this time; <paramref name="random"/> gives numbers from 0 up to (not including) 1.</summary>
    public IReadOnlyList<LootDrop> Roll(LootTable? table, Func<double> random) => table is null || _pool.Length == 0 ? [] : RollTable(table, random, null);

    private IReadOnlyList<LootDrop> RollTable(LootTable table, Func<double> random, NpcDropper? npc)
    {
        if (table.Mode.Trim().Equals("rule", StringComparison.OrdinalIgnoreCase) || table.HasSelectors)
        {
            return RollRules(table, random, npc);
        }
        if (table.DisableRandomLoot || (NonNegative(table.MinEntries, 1) == 0 && NonNegative(table.MaxEntries, 1) == 0))
        {
            return [];
        }
        var min = Positive(table.MinEntries, 1);
        var max = Math.Max(min, Positive(table.MaxEntries, min));
        var count = min + (int)Math.Floor(random() * (max - min + 1));
        var stackMin = Positive(table.StackableMin, 1);
        var stackMax = Math.Max(stackMin, Positive(table.StackableMax, stackMin));
        var drops = new List<LootDrop>(count);
        var pool = npc is null ? _pool : [.. _pool.Where(type => Leaves(npc, type, sized: false))];
        for (var i = 0; i < count && pool.Length > 0; i++)
        {
            var type = Choose(pool, random);
            var stackable = IsStackable(type);
            drops.Add(new LootDrop(type.TypeId, type.Name, stackable ? RollQuantity(type, stackMin, stackMax, random) : 1, SingletonOf(type)));
            if (npc is not null && type.CategoryId == MunitionCategory)
            {
                pool = [.. pool.Where(other => other.CategoryId != MunitionCategory)];
            }
        }
        return drops;
    }

    private List<LootDrop> RollRules(LootTable table, Func<double> random, NpcDropper? npc)
    {
        var drops = new List<LootDrop>();
        var emptyChance = Math.Clamp(table.EmptyChance, 0, 1);
        if (emptyChance > 0 && random() < emptyChance)
        {
            return drops;
        }
        if (table.Selectors.Count == 0 && table.GuaranteedEntries is not { Count: > 0 })
        {
            return drops;
        }
        if (table.GuaranteedEntries is { } guaranteed)
        {
            foreach (var entry in guaranteed)
            {
                if (entry.TypeId > 0 && _typesById.TryGetValue(entry.TypeId, out var type) && (npc is null || (!IsSalvage(type) && NpcLootRules.MayLeave(npc, GradeOf(type)))))
                {
                    var quantity = entry.Singleton ? 1 : RollQuantity(type, entry.Quantity, entry.MaxQuantity ?? entry.Quantity, random);
                    drops.Add(new LootDrop(type.TypeId, type.Name, quantity, entry.Singleton));
                }
            }
        }
        if (table.Selectors.Count == 0)
        {
            return drops;
        }
        var min = NonNegative(table.MinEntries, 0);
        var max = Math.Max(min, NonNegative(table.MaxEntries, min));
        var count = min + (int)Math.Floor(random() * (max - min + 1));
        var candidates = table.Selectors
            .Select(selector => (Selector: selector, Weight: Math.Max(1, Positive(selector.Weight, 1)), Pool: CandidatesOf(selector, npc)))
            .Where(c => c.Pool.Length > 0)
            .ToList();
        var used = new HashSet<int>();
        var hasCharges = npc is not null && drops.Exists(drop => _typesById[drop.TypeId].CategoryId == MunitionCategory);
        for (var i = 0; i < count; i++)
        {
            if (candidates.Count == 0)
            {
                break;
            }
            var chosen = ChooseWeighted(candidates, c => c.Weight, random);
            var available = table.AllowDuplicates && !hasCharges
                ? chosen.Pool
                : [.. chosen.Pool.Where(t => (table.AllowDuplicates || !used.Contains(t.TypeId)) && !(hasCharges && t.CategoryId == MunitionCategory))];
            if (available.Length == 0)
            {
                // nothing left for this rule: it is not asked again, and the draw is made again
                candidates.Remove(chosen);
                i--;
                continue;
            }
            var type = npc is { Weapons.Count: > 1 } ? ChooseForWeapons(available, random) : Choose(available, random);
            var stackable = chosen.Selector.Singleton != true && (IsStackable(type) || chosen.Selector.Singleton == false);
            used.Add(type.TypeId);
            hasCharges |= npc is not null && type.CategoryId == MunitionCategory;
            drops.Add(new LootDrop(
                type.TypeId, type.Name,
                stackable ? RollQuantity(type, chosen.Selector.QuantityMin ?? table.StackableMin, chosen.Selector.QuantityMax ?? table.StackableMax, random) : 1,
                SingletonOf(type, chosen.Selector.Singleton)));
        }
        return drops;
    }

    /// <summary>The types a rule draws from, and for an NPC only those it leaves; a rule for ammunition or a module that names no size takes the size of the NPC's hull.</summary>
    private LootType[] CandidatesOf(LootSelector selector, NpcDropper? npc)
    {
        // the exact types a rule names are looked up: such rules are also made for one roll
        var pool = selector.TypeIds is { } exact
            ? [.. exact.Select(id => _typesById.GetValueOrDefault(id)).OfType<LootType>()]
            : _candidates.GetOrAdd(selector, s => [.. _pool.Where(type => Matches(type, s))]);
        if (npc is null)
        {
            return selector.TypeIds is not null || !IsSized(selector) ? pool : [.. pool.Where(type => LootWeapons.Of(type) != LootWeapons.Mining)];
        }
        var size = IsSized(selector) && string.IsNullOrWhiteSpace(selector.SizeBand) ? npc.SizeBand : null;
        return [.. pool.Where(type => Leaves(npc, type, IsSized(selector)) && (size is null || FitsSize(npc, type, size)))];
    }

    private static bool IsSized(LootSelector selector) => Lower(selector.Kind) is "ammo" or "charge" or "module" or "utility" or "tank";

    /// <summary>Whether the NPC leaves such an item at all: no salvage, no grade above its own, no weapon or charge it does not use, no tank of the other layer.</summary>
    /// <param name="sized">Whether the rule already chose the size of what it draws.</param>
    private bool Leaves(NpcDropper npc, LootType type, bool sized)
    {
        var weapon = LootWeapons.Of(type);
        return !IsSalvage(type)
            && (weapon is null || (npc.Weapons.Contains(weapon) && (sized || FitsSize(npc, type, npc.SizeBand))))
            && (npc.Tank is null || LootWeapons.TankLayerOf(type) is not { } layer || layer == npc.Tank)
            && NpcLootRules.MayLeave(npc, GradeOf(type));
    }

    // what a miner mines with has no size
    private static bool FitsSize(NpcDropper npc, LootType type, string size) =>
        LootSize.Of(type) is { } own && (own == LootSize.Any || own == size) || (LootWeapons.Of(type) == LootWeapons.Mining && npc.Weapons.Contains(LootWeapons.Mining));

    private (LootGrade Grade, string? Pirate) GradeOf(LootType type) => _grades.GetOrAdd(type.TypeId, _ => _rules.GradeOf(type, IsSpecialGrade(type)));

    private static bool IsSpecialGrade(LootType type) => type.MetaGroupId > 1 || SpecialGrade.IsMatch($"{type.Name} {type.GroupName}");

    private static bool IsSalvage(LootType type) => Lower(type.GroupName) == "salvaged materials" || MetalScraps.IsMatch(type.Name);

    /// <summary>A draw for an NPC of more than one kind of weapon: a draw that comes to a weapon or a charge is made again among the kinds, each as likely, however many items each has.</summary>
    private static LootType ChooseForWeapons(LootType[] pool, Func<double> random)
    {
        var type = Choose(pool, random);
        if (LootWeapons.Of(type) is null)
        {
            return type;
        }
        var kinds = pool.Where(t => LootWeapons.Of(t) is not null).GroupBy(t => LootWeapons.Of(t)).OrderBy(kind => kind.Key, StringComparer.Ordinal).Select(kind => kind.ToArray()).ToArray();
        return kinds.Length < 2 ? type : Choose(Choose(kinds, random), random);
    }

    private static bool Matches(LootType type, LootSelector selector)
    {
        if (selector.TypeIds is { } exactTypeIds)
        {
            return exactTypeIds.Contains(type.TypeId);
        }
        if (!IsEligible(type, selector) || !MatchesText(type, selector))
        {
            return false;
        }
        var kind = Lower(selector.Kind.Length == 0 ? "any" : selector.Kind);
        var group = Lower(type.GroupName);
        return kind switch
        {
            "ammo" or "charge" => type.CategoryId == MunitionCategory && AmmoGroups.Contains(group) && MatchesSize(type, selector.SizeBand),
            "module" => type.CategoryId == ModuleCategory && ModuleGroups.Contains(group) && MatchesSize(type, selector.SizeBand),
            "utility" or "tank" => type.CategoryId == ModuleCategory && UtilityGroups.Contains(group) && MatchesSize(type, selector.SizeBand),
            "trash" or "salvage" => IsSalvage(type) && !NotTrash.IsMatch(type.Name),
            _ => true,
        };
    }

    /// <summary>A type a rule may give: not a blueprint, not tech two, and not of a special grade unless the rule lets those in.</summary>
    private static bool IsEligible(LootType type, LootSelector selector) =>
        !IsBlueprint(type) && (AllowsSpecialGrade(selector) || !IsSpecialGrade(type)) && !TechTwo.IsMatch(type.Name);

    private static bool IsBlueprint(LootType type) =>
        type.CategoryId == BlueprintCategory || Lower(type.GroupName).Contains("blueprint", StringComparison.Ordinal) || Lower(type.Name).Contains("blueprint", StringComparison.Ordinal);

    private static bool AllowsSpecialGrade(LootSelector selector) => Lower(selector.Grade) is "faction" or "commander" or "deadspace" or "officer" or "special";

    private static bool MatchesText(LootType type, LootSelector selector)
    {
        var name = Lower(type.Name);
        var group = Lower(type.GroupName);
        var text = $"{name} {group}";
        var includes = selector.NameIncludes.Select(Lower).Where(s => s.Length > 0).ToArray();
        if (includes.Length > 0 && !includes.Any(needle => text.Contains(needle, StringComparison.Ordinal)))
        {
            return false;
        }
        if (selector.NameExcludes.Select(Lower).Where(s => s.Length > 0).Any(needle => text.Contains(needle, StringComparison.Ordinal)))
        {
            return false;
        }
        var groups = selector.GroupNames.Select(Lower).Where(s => s.Length > 0).ToArray();
        if (groups.Length > 0 && !groups.Contains(group))
        {
            return false;
        }
        return selector.CategoryIds.Count == 0 || selector.CategoryIds.Contains(type.CategoryId);
    }

    private static bool MatchesSize(LootType type, string sizeBand) =>
        Lower(sizeBand) is not { Length: > 0 } wanted || (LootSize.Of(type) is { } size && (size == LootSize.Any || size == wanted));

    /// <summary>Charges, ammunition, minerals and the like are stacks of many; anything else is one unit of its own.</summary>
    private static bool IsStackable(LootType type) => type.CategoryId is 4 or 5 or 8 or 17 or 25;

    /// <summary>Generated modules are packaged unless a loot selector explicitly asks for a singleton item.</summary>
    private static bool SingletonOf(LootType type, bool? authored = null) => authored ?? (type.CategoryId != ModuleCategory && !IsStackable(type));

    private static T Choose<T>(IReadOnlyList<T> entries, Func<double> random) => entries[Math.Min(entries.Count - 1, (int)Math.Floor(random() * entries.Count))];

    private static T ChooseWeighted<T>(IReadOnlyList<T> entries, Func<T, int> weight, Func<double> random)
    {
        long total = 0;
        foreach (var entry in entries)
        {
            total += weight(entry);
        }
        var roll = random() * total;
        foreach (var entry in entries)
        {
            roll -= weight(entry);
            if (roll < 0)
            {
                return entry;
            }
        }
        return entries[^1];
    }

    /// <summary>A crystal or a script is kept and used again, not shot: there are a few spares of it, never a stack of rounds.</summary>
    private static long RollQuantity(LootType type, int? minimum, int? maximum, Func<double> random)
    {
        if (type.CategoryId == MunitionCategory && (type.WearsOut || Lower(type.GroupName) is var group && (group.EndsWith("crystal", StringComparison.Ordinal) || group.EndsWith("script", StringComparison.Ordinal))))
        {
            (minimum, maximum) = (1, Math.Min(MostSpares, Positive(maximum, Positive(minimum, 1))));
        }
        var min = Math.Max(1, Positive(minimum, 1));
        var max = Math.Max(min, Positive(maximum, min));
        return min + (long)Math.Floor(random() * (max - min + 1));
    }

    private static string Lower(string? value) => (value ?? "").Trim().ToLowerInvariant();

    /// <summary><c>toPositiveInt</c>: the number cut to a whole one when it is above nothing, else the fallback.</summary>
    private static int Positive(int? value, int fallback) => value is > 0 ? value.Value : fallback;

    /// <summary><c>toNonNegativeInt</c>: a number that is not there is nothing, not the fallback (which only a number below nothing gets).</summary>
    private static int NonNegative(int? value, int fallback) => value is < 0 ? fallback : value ?? 0;
}
