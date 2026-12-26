using System.Reflection;
using System.Text.Json;

namespace Eve.Services.Space.Homefront;

/// <summary>An object of an operation: its type and its place in the operation room, in metres from the room's anchor.</summary>
/// <param name="Quantity">The units of ore of a rock.</param>
public sealed record HomefrontObject(int TypeId, double[] Offset, long Quantity = 0)
{
    public IReadOnlyList<Eve.Ships.WreckContent>? Loot { get; init; }
}

/// <summary>The hostiles of one role: how many are in the room, and the NPC profiles one of them is picked from.</summary>
public sealed record HomefrontRole(string Role, int Count, IReadOnlyList<string> Profiles);

/// <summary>More attackers of the objective come at these times.</summary>
public sealed record HomefrontAttackerWaves(int Add, IReadOnlyList<long> AtMs);

/// <summary>One Homefront operation (a dungeon): its family, its time, its hostiles, the objects of its objective and its reward tables.</summary>
public sealed record HomefrontOperation(
    long DungeonId, long DungeonNameId, string Family, bool Universal, int EmpireFactionId, string RoomKey, long DurationMs, int MaxPilots, double Contribution, double PocketRadius,
    IReadOnlyList<HomefrontRole> Roles, HomefrontAttackerWaves? AttackerWaves, IReadOnlyList<HomefrontObject> Objectives, IReadOnlyList<HomefrontObject> HackTargets,
    IReadOnlyList<HomefrontObject> Rocks, int RewardTable, int ExordiumRewardTable)
{
    public HomefrontObject Target => Objectives.Single(item => !HackTargets.Any(node => node.TypeId == item.TypeId));

    public IReadOnlyList<HomefrontObject> SalvageTargets { get; init; } = [];
    public double[]? DreadOffset { get; init; }
    public int DreadTypeId { get; init; }
}

/// <summary>A group reward table of the client: the corporation that pays, and what each pilot gets when 1, 2, 3 ... of them are paid.</summary>
public sealed record HomefrontRewardTable(int Id, long CorporationId, IReadOnlyList<long> Isk)
{
    public long Each(int pilots) => pilots <= 0 ? 0 : Isk[Math.Min(pilots, Isk.Count) - 1];
}

/// <summary>The 24 Homefront operations of the client (<c>tools/dev/extract-homefront.py</c>).</summary>
public sealed class HomefrontCatalog
{
    public const long ArchetypeId = 70;
    public const int ExordiumRegionId = 10_001_004;

    private const string ResourceName = "homefront.json";
    private readonly Dictionary<long, HomefrontOperation> _operations;
    private readonly Dictionary<int, HomefrontRewardTable> _rewards;

    private HomefrontCatalog(CatalogFile file)
    {
        _operations = file.Operations.Select(WithPlacement).ToDictionary(operation => operation.DungeonId);
        _rewards = file.RewardTables.ToDictionary(table => table.Id);
    }

    private static HomefrontOperation WithPlacement(HomefrontOperation operation)
    {
        if (operation.Family != HomefrontRules.SalvageResearch || operation.SalvageTargets.Count != 0)
            return operation;

        // Three staggered rings leave a clear approach to the Werpost.
        return operation with
        {
            SalvageTargets = Enumerable.Range(0, HomefrontRules.SalvageGoal).Select(i =>
            {
                var ring = i / 10;
                var radius = 8_000 + 8_000 * ring;
                var angle = Math.Tau * (i % 10 + ring * 0.5) / 10;
                return new HomefrontObject(HomefrontRules.WreckType, [radius * Math.Cos(angle), (ring - 1) * 2_000, radius * Math.Sin(angle)]);
            }).ToArray(),
        };
    }

    private sealed record CatalogFile(IReadOnlyList<HomefrontRewardTable> RewardTables, IReadOnlyList<HomefrontOperation> Operations);

    public static HomefrontCatalog Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"missing embedded resource {ResourceName}");
        return new HomefrontCatalog(JsonSerializer.Deserialize<CatalogFile>(stream, JsonSerializerOptions.Web)!);
    }

    public IEnumerable<HomefrontOperation> Operations => _operations.Values;

    public HomefrontOperation? Of(long dungeonId) => _operations.GetValueOrDefault(dungeonId);

    /// <summary>The table an operation pays by in a region: the ones of Exordium pay half.</summary>
    public HomefrontRewardTable RewardOf(HomefrontOperation operation, int regionId) =>
        _rewards[regionId == ExordiumRegionId ? operation.ExordiumRewardTable : operation.RewardTable];

    internal HomefrontRewardTable WaveReward(long corporation, int wave)
    {
        var stage = HomefrontRules.Stage(wave);
        var tables = _rewards.Values.Where(table => table.CorporationId == corporation && table.Id is >= 59 and <= 61 or >= 66 and <= 74)
            .OrderBy(table => table.Id).ToArray();
        if (tables.Length == 3)
            return tables[stage - 1];

        // Approximate a wave with one, two or three tenths of the local normal schedule.
        var normal = _rewards.Values.Single(table => table.CorporationId == corporation && table.Id is >= 62 and <= 65);
        return normal with { Isk = normal.Isk.Select(amount => amount * stage / 10).ToArray() };
    }

    // Universal rooms use the local employer. The six-pilot schedule in the catalogue
    // is shared, and the half-rate tables already identify each empire's corporation.
    public HomefrontRewardTable RewardOf(HomefrontOperation operation, int regionId, int empire)
    {
        if (!operation.Universal)
            return RewardOf(operation, regionId);
        var local = _operations.Values.First(op => op.EmpireFactionId == empire && op.Family == HomefrontRules.DreadAssault);
        if (operation.MaxPilots == local.MaxPilots)
            return RewardOf(local, regionId);
        var employer = RewardOf(local, regionId).CorporationId;
        if (regionId == ExordiumRegionId)
            return _rewards.Values.Single(table => table.CorporationId == employer && table.Isk.Count == operation.MaxPilots + 1
                && table.Each(1) == _rewards[operation.ExordiumRewardTable].Each(1));
        return _rewards.Values.FirstOrDefault(table => table.CorporationId == employer && table.Id is >= 76 and <= 80
            && table.Isk.Count == operation.MaxPilots + 1) ?? _rewards[operation.RewardTable] with { CorporationId = employer };
    }

    /// <summary>The empire whose operations a system has, or 0: high security space of an empire (Khanid and Ammatar space has the Amarr ones).</summary>
    public static int EmpireOf(double security, int factionId) => security < 0.45 ? 0 : factionId switch
    {
        500_001 or 500_002 or 500_003 or 500_004 => factionId,
        500_007 or 500_008 => 500_003,
        _ => 0,
    };
}
