using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Eve.Host.DailyGoals;

/// <summary>What advances a goal; the number is the field of the client's <c>dailygoal.ContributionConfiguration</c>.</summary>
public enum GoalActivity
{
    KillNpc = 1,
    MineOre = 3,
    ScanSignature = 8,
    InstallManufacturingJob = 9,
    CompleteDailyGoal = 10,
    SalvageWreck = 11,
    EarnLoyaltyPoints = 12,
    Jump = 13,
}

/// <summary>What a goal or a milestone pays.</summary>
public sealed record GoalReward(long Isk = 0, int SkillPoints = 0, int Evermarks = 0, int ItemTypeId = 0, int ItemQuantity = 0);

/// <summary>A goal: the client's message ids of its name, description and help, its career path (0 none, 1 explorer, 2 industrialist, 3 enforcer, 4 soldier of fortune).</summary>
public sealed record GoalTemplate(string Key, int NameId, int DescriptionId, int HelpId, int Career, GoalActivity Activity, int Target, GoalReward Reward);

/// <summary>A milestone of the monthly reward track, reached with the daily bonus on <see cref="Target"/> days of a month.</summary>
public sealed record GoalMilestone(string Key, int NameId, int HelpId, bool Omega, int Target, GoalReward Reward);

/// <summary>
/// The goals of the client's daily goals window. Names, targets and texts are the client's own; which goal of a career path a day offers, and what the milestones pay, is
/// not published, so both follow EveJS 261223.2 (DEVIATIONS "Daily goals and the monthly reward track").
/// </summary>
public sealed class DailyGoalCatalog
{
    /// <summary>The corporation whose loyalty points are the client's EverMarks (Paragon).</summary>
    public const long EvermarkIssuer = 1000419;

    public const int DailiesForBonus = 2;
    public const int MonthlyDescriptionId = 712843;

    /// <summary>What finishing a goal without doing it costs in EverMarks: the first and the second of a day. There is no third.</summary>
    public static IReadOnlyList<int> PaidCompletionCosts { get; } = [2500, 4500];

    private const int DowntimeHourUtc = 11;
    private const long DayMs = 24L * 60 * 60 * 1000;

    private static readonly GoalReward Daily = new(Isk: 500_000, Evermarks: 500);

    /// <summary>The goals of each career path. The name is part of the draw, so a day offers the goals the reference offers on it.</summary>
    private static readonly (string Path, GoalTemplate[] Pool)[] Careers =
    [
        ("explorer", [new("scan_signatures", 697658, 697689, 697934, 1, GoalActivity.ScanSignature, 5, Daily)]),
        ("industrialist",
        [
            new("mine_ore", 697670, 697683, 697940, 2, GoalActivity.MineOre, 2000, Daily),
            new("manufacture_item", 697671, 697684, 697939, 2, GoalActivity.InstallManufacturingJob, 1, Daily),
            new("salvage_wrecks", 712791, 712835, 712844, 2, GoalActivity.SalvageWreck, 5, Daily),
        ]),
        ("enforcer", [new("destroy_noncapsuleers", 697667, 697720, 697943, 3, GoalActivity.KillNpc, 25, Daily)]),
        ("soldierOfFortune", [new("earn_lp", 712805, 712842, 712850, 4, GoalActivity.EarnLoyaltyPoints, 50, Daily)]),
    ];

    private static readonly GoalTemplate Jumps = new("complete_jumps", 1004953, 1004954, 1004955, 0, GoalActivity.Jump, 3, Daily);

    public static GoalTemplate Bonus { get; } =
        new("daily_completion_bonus", 699211, 699209, 699210, 0, GoalActivity.CompleteDailyGoal, DailiesForBonus, new GoalReward(SkillPoints: 10_000));

    public IReadOnlyList<GoalMilestone> Milestones { get; }

    /// <param name="items">Items that take the place of a milestone's reward, by the milestone's key.</param>
    public DailyGoalCatalog(IReadOnlyDictionary<string, (int TypeId, int Quantity)>? items = null)
    {
        GoalMilestone[] milestones =
        [
            new("alpha_3", 712806, 712846, false, 3, new(Isk: 1_000_000)),
            new("alpha_6", 712831, 712847, false, 6, new(SkillPoints: 5_000)),
            new("alpha_9", 712833, 712848, false, 9, new(Isk: 2_000_000)),
            new("alpha_12", 712834, 712849, false, 12, new(SkillPoints: 10_000)),
            new("omega_3", 722337, 712846, true, 3, new(Isk: 2_000_000)),
            new("omega_6", 722338, 712847, true, 6, new(SkillPoints: 10_000)),
            new("omega_9", 722339, 712848, true, 9, new(Isk: 5_000_000)),
            new("omega_12", 722340, 712849, true, 12, new(SkillPoints: 25_000)),
        ];
        if (items?.Keys.FirstOrDefault(key => milestones.All(milestone => milestone.Key != key)) is { } unknown)
            throw new ArgumentException($"there is no milestone '{unknown}': they are {string.Join(", ", milestones.Select(milestone => milestone.Key))}", nameof(items));
        Milestones = [.. milestones.Select(milestone => items is not null && items.TryGetValue(milestone.Key, out var item)
            ? milestone with { Reward = new(ItemTypeId: item.TypeId, ItemQuantity: item.Quantity) }
            : milestone)];
    }

    /// <summary>
    /// The catalog with the items of a setting such as <c>{"alpha_6":{"typeID":44992,"quantity":1}}</c>: the item is given in place of the ISK or skill points of that milestone.
    /// </summary>
    public static DailyGoalCatalog FromSetting(string setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return new();
        try
        {
            using var document = JsonDocument.Parse(setting);
            var items = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                var (type, quantity) = (entry.Value.GetProperty("typeID").GetInt32(), entry.Value.GetProperty("quantity").GetInt32());
                if (type <= 0 || quantity <= 0)
                    throw new FormatException($"'{entry.Name}' needs a positive typeID and quantity");
                items.Add(entry.Name, (type, quantity));
            }
            return new(items);
        }
        catch (Exception error) when (error is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException("EVE_DAILY_GOAL_MONTHLY_ITEM_REWARDS is not usable: " + error.Message, error);
        }
    }

    /// <summary>The period a moment falls in: from the last downtime to the next one.</summary>
    public static (long AfterMs, long UntilMs) PeriodAt(long nowMs)
    {
        var day = DateTimeOffset.FromUnixTimeMilliseconds(nowMs).UtcDateTime.Date;
        var boundary = new DateTimeOffset(day.AddHours(DowntimeHourUtc), TimeSpan.Zero).ToUnixTimeMilliseconds();
        return nowMs >= boundary ? (boundary, boundary + DayMs) : (boundary - DayMs, boundary);
    }

    /// <summary>The month of a period: from the first downtime of the month its period began in to the first one of the next.</summary>
    public static (long AfterMs, long UntilMs) MonthAt(long nowMs)
    {
        var period = DateTimeOffset.FromUnixTimeMilliseconds(PeriodAt(nowMs).AfterMs);
        var first = new DateTimeOffset(period.Year, period.Month, 1, DowntimeHourUtc, 0, 0, TimeSpan.Zero);
        return (first.ToUnixTimeMilliseconds(), first.AddMonths(1).ToUnixTimeMilliseconds());
    }

    /// <summary>The five goals of a period, the same for every pilot: one of each career path, and the jumps.</summary>
    public static IReadOnlyList<GoalTemplate> GoalsOf(long periodMs) =>
        [.. Careers.Select(career => career.Pool[(int)(BinaryPrimitives.ReadUInt32BigEndian(Hash($"{periodMs}:{career.Path}")) % (uint)career.Pool.Length)]), Jumps];

    /// <summary>The id the client knows a character's goal or milestone by. It is made from what it names, so an untouched goal needs no row.</summary>
    public static Guid IdOf(long characterId, long fromMs, string key) => new(Hash($"daily-goal:{characterId}:{fromMs}:{key}").AsSpan(0, 16));

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
}
