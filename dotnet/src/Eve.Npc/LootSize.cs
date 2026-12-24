using System.Globalization;
using System.Text.RegularExpressions;

namespace Eve.Npc;

/// <summary>
/// The hull size a module or a charge is made for: <c>small</c>, <c>medium</c>, <c>large</c> or <c>capital</c>, <see cref="Any"/> for what has no sizes (hardeners, relays) and nothing for a sized
/// item whose size cannot be told. A turret and its charges say it themselves (their charge size); launchers say it by their group, the rest by name.
/// </summary>
public static class LootSize
{
    public const string Any = "any";

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly HashSet<string> WithoutSizes = new(StringComparer.OrdinalIgnoreCase)
    {
        "armor hardener", "armor coating", "energized armor membrane", "shield hardener", "shield resistance amplifier", "capacitor recharger", "capacitor power relay",
        "capacitor flux coil", "shield power relay", "shield flux coil",
    };

    private static readonly HashSet<string> Turrets = new(StringComparer.OrdinalIgnoreCase) { "energy weapon", "hybrid weapon", "projectile weapon" };

    // a rapid launcher is fitted a size above its missiles
    private static readonly (Regex Pattern, string Size)[] MissileGroups =
    [
        (new(@"\bxl\b", Options), "capital"), (new(@"\brapid heavy\b", Options), "large"), (new(@"\brapid light\b", Options), "medium"),
        (new(@"\b(light|rocket)\b", Options), "small"), (new(@"\bheavy\b", Options), "medium"), (new(@"\b(cruise|torpedo)\b", Options), "large"),
    ];

    private static readonly (Regex Pattern, string Size)[] ModuleNames =
    [
        (new(@"^lux |\bcapital\b", Options), "capital"), (new("^civilian ", Options), "small"), (new(@"\b(x-large|large|heavy)\b", Options), "large"),
        (new(@"\bmedium\b", Options), "medium"), (new(@"\b(small|micro)\b", Options), "small"),
    ];

    // only for a turret or a charge whose data has no charge size
    private static readonly (Regex Pattern, string Size)[] TurretNames =
    [
        (new(@"\b(s|small|light|125mm|150mm|200mm)\b", Options), "small"), (new(@"\b(m|medium|heavy|250mm|350mm|425mm)\b", Options), "medium"),
        (new(@"\b(l|large|mega|800mm|1200mm|1400mm)\b", Options), "large"),
    ];

    private static readonly Regex Thrust = new(@"\b(?<size>\d+)mn\b", Options);
    private static readonly Regex Thickness = new(@"\b(?<size>\d+)mm\b", Options);

    public static string? Of(LootType type)
    {
        if (type.ChargeSize is >= 1 and <= 4 && (type.CategoryId == 8 || Turrets.Contains(type.GroupName)))
        {
            return type.ChargeSize switch { 1 => "small", 2 => "medium", 3 => "large", _ => "capital" };
        }
        if (type.CategoryId == 8)
        {
            return LootWeapons.Of(type) == LootWeapons.Missile ? First(type.GroupName, MissileGroups) : First(type.Name, TurretNames);
        }
        if (WithoutSizes.Contains(type.GroupName))
        {
            return Any;
        }
        if (Turrets.Contains(type.GroupName))
        {
            return First(type.Name, TurretNames);
        }
        if (LootWeapons.OfModuleGroup(type.GroupName) == LootWeapons.Mining)
        {
            // a strip miner is for barges, any other mining laser for frigates
            return $"{type.GroupName} {type.Name}".Contains("strip miner", StringComparison.OrdinalIgnoreCase) ? "medium" : "small";
        }
        if (type.GroupName.StartsWith("missile launcher", StringComparison.OrdinalIgnoreCase))
        {
            return First(type.GroupName, MissileGroups);
        }
        if (type.GroupName.Equals("propulsion module", StringComparison.OrdinalIgnoreCase))
        {
            return Number(Thrust, type.Name) is { } thrust ? thrust >= 10_000 ? "capital" : thrust >= 100 ? "large" : thrust >= 10 ? "medium" : "small" : null;
        }
        if (type.GroupName.Equals("armor plate", StringComparison.OrdinalIgnoreCase) && Number(Thickness, type.Name) is { } thickness)
        {
            return thickness >= 25_000 ? "capital" : thickness >= 1_600 ? "large" : thickness >= 400 ? "medium" : "small";
        }
        return First(type.Name, ModuleNames);
    }

    private static int? Number(Regex pattern, string name) =>
        pattern.Match(name) is { Success: true } match ? int.Parse(match.Groups["size"].Value, CultureInfo.InvariantCulture) : null;

    private static string? First(string text, (Regex Pattern, string Size)[] patterns) => Array.Find(patterns, p => p.Pattern.IsMatch(text)).Size;
}
