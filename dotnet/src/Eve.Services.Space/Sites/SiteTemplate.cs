using System.Text.Json;
using Eve.Dogma;

namespace Eve.Services.Space.Sites;

public sealed record SiteNpcCount(string ProfileId, int Count);

public sealed record SiteExpeditionAward(int DestinationDungeonId, long? JournalEntryTemplateId, double Chance,
    long? DestinationNameId = null);

public sealed record SiteWave(string Query, int Amount, IReadOnlyList<SiteNpcCount>? ProfileCounts = null);

/// <summary>A rock of a deposit site: its ore type, its quantity, and its offset from the site's origin (metres).</summary>
public sealed record SiteRock(int TypeId, long Quantity, double[] Offset);

/// <summary>A container of a site: what it is for (<c>data</c> or <c>relic</c> are opened with the matching analyzer), how many there are and the type names it may have.</summary>
public sealed record SiteContainer(string Role, string? Analyzer, int Count, IReadOnlyList<string> Types)
{
    /// <summary>Where the container is from the site's origin, or from the origin of its <see cref="Room"/> (metres); null: beside the site.</summary>
    public double[]? Offset { get; init; }

    public string? Room { get; init; }
}

/// <summary>A place of a gas site: a region or one constellation of it (0: all), or only the low security of it.</summary>
public sealed record SitePlace(int Region, int Constellation, bool LowsecOnly);

/// <summary>
/// A site the host can spawn: a dungeon of the static data with the NPCs it holds. <see cref="Kind"/> is <c>anomaly</c> (seen in the system scanner without probes) or <c>signature</c>
/// (found with probes); <see cref="Family"/> is <c>combat</c>, <c>data</c> or <c>relic</c>. The table is made by <c>tools/dev/extract-site-templates.py</c>.
/// </summary>
public sealed record SiteTemplate(
    string Id, int DungeonId, string Name, string Kind, string Family, int Difficulty, IReadOnlyList<string> Bands, int? ArchetypeId, int? FactionId,
    int? DungeonNameId, int? EntryObjectTypeId, IReadOnlyList<SiteWave> Waves, IReadOnlyList<SiteContainer> Containers,
    IReadOnlyList<SiteRock>? Rocks = null, IReadOnlyList<int>? Clouds = null)
{
    /// <summary>The part of a known-space system's sites the site is drawn for (<see cref="SiteDraw"/>), or null when it is never drawn.</summary>
    public string? Pool { get; init; }

    /// <summary>The pirates of the site (the keys of <c>NpcAuthority.PirateOfRegion</c>); it comes only where they are at home.</summary>
    public string? Pirates { get; init; }

    public IReadOnlyList<SitePlace> Places { get; init; } = [];

    /// <summary>Whether the site comes nowhere but in its <see cref="Places"/>.</summary>
    public bool OnlyThere { get; init; }

    /// <summary>The NPCs that come when a ghost site's time is up.</summary>
    public IReadOnlyList<SiteWave> Response { get; init; } = [];

    public string? Tier { get; init; }

    /// <summary>The DED rating (1 to 10).</summary>
    public int? Rating { get; init; }
    public SiteExpeditionAward? ExpeditionAward { get; init; }

    /// <summary>Whether the site has rooms behind acceleration gates: its waves are those of its dungeon in the catalogue.</summary>
    public bool Gated { get; init; }

    public const string Anomaly = "anomaly";
    public const string Signature = "signature";

    /// <summary>The band of the J-space sites (the wormhole templates): their sites are the plan of <c>WormholeSites</c>, never a draw of a band.</summary>
    public const string WormholeBand = "wormhole";

    public bool IsWormhole => Bands.Contains(WormholeBand);

    public bool IsAnomaly => Kind == Anomaly;

    public int Level => Math.Clamp(Difficulty, 1, 5);

    /// <summary>The ids of the content definition of the site and of the objectives its NPCs are counted by.</summary>
    public string DefinitionId => $"site.{Id}";

    public int NpcCount => Waves.Sum(wave => wave.Amount);

    public int ContainerCount => Containers.Sum(container => container.Count);

    /// <summary>Whether the site places resources when it starts: the rocks of a deposit, or a reservoir's cloud (one of <see cref="Clouds"/>).</summary>
    public bool HasResources => Rocks is { Count: > 0 } || Clouds is { Count: > 0 };

    /// <summary>The scanner identifies an exploration site's family independently of its solar system.</summary>
    public int StrengthAttribute => StrengthAttributeForFamily(Family);

    public static int StrengthAttributeForFamily(string? family) => family switch
    {
        "data" => 208,
        "gas" => 209,
        "relic" => 210,
        "ore" => 211,
        _ => 1136,
    };
}

/// <summary>The sites the host can spawn, by the security band they appear in.</summary>
public sealed class SiteTemplates
{
    private readonly IReadOnlyList<SiteTemplate> _all;
    private readonly Dictionary<string, SiteTemplate> _byId;

    public const int ShatteredIceDungeon = 5633;
    public const string ShatteredIceId = "wormhole-5633";

    // The embedded list identifies all 100 shattered systems, including the ordinary classes.
    private static readonly HashSet<int> ShatteredSystems = Eve.Universe.JSpaceSystems.Load()
        .Where(system => system.StaticsSource == "wiki-shattered").Select(system => system.Id).ToHashSet();

    public static bool HasShatteredIce(int systemId) => ShatteredSystems.Contains(systemId);

    public SiteTemplates WithShatteredIce(Eve.Dungeons.DungeonCatalog catalog, int? nameId)
    {
        var field = catalog.Dungeons.Single(dungeon => dungeon.DungeonID == ShatteredIceDungeon);
        var rocks = field.MiningLocks.Select(rock =>
        {
            if (rock is not { Count: 1, Quantity: >= 1, PositionOffset: { X: { } x, Y: { } y, Z: { } z } } ||
                !field.Resources.Ice.Contains(rock.TypeID))
                throw new InvalidDataException($"Invalid ice deposit {rock.Key} in dungeon {field.DungeonID}.");
            return new SiteRock(checked((int)rock.TypeID), checked((long)rock.Quantity.Value), [x, y, z]);
        }).ToArray();
        var template = new SiteTemplate(ShatteredIceId, ShatteredIceDungeon, "Shattered Ice Field", SiteTemplate.Anomaly,
            "ice", field.Difficulty!.Value, [SiteTemplate.WormholeBand], (int?)field.ArchetypeID, null, nameId,
            (int?)field.EntryObjectTypeID, [], [], Rocks: rocks);
        return new SiteTemplates(_all.Append(template));
    }

    public SiteTemplates(IEnumerable<SiteTemplate> templates)
    {
        _all = [.. templates];
        _byId = _all.ToDictionary(template => template.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<SiteTemplate> All => _all;

    public SiteTemplate? ById(string id) => _byId.GetValueOrDefault(id);

    /// <summary>Fill unnamed analyzer containers from SDE scatter containers with the matching required skill.</summary>
    public SiteTemplates WithHackableContainers(IEnumerable<TypeDef> types)
    {
        const int scatterContainer = 1207, hackable = 1927, requiredSkill1 = 182;
        var candidates = types.Where(type => type.GroupId == scatterContainer && type.Attributes.GetValueOrDefault(hackable) == 1)
            .OrderBy(type => type.TypeId).ToLookup(type => type.Attributes.GetValueOrDefault(requiredSkill1), type => type.Name);
        string[] data = [.. candidates[21718]], relic = [.. candidates[13278]];

        SiteContainer Resolve(SiteContainer container)
        {
            if (container.Types.Count != 0 || container.Analyzer is not ("data" or "relic"))
                return container;
            var names = container.Analyzer == "relic" ? relic : data;
            if (names.Length == 0)
                throw new InvalidOperationException($"The SDE has no hackable scatter containers for the {container.Analyzer} analyzer.");
            return container with { Types = names };
        }
        return new SiteTemplates(_all.Select(site => site with { Containers = site.Containers.Select(Resolve).ToArray() }));
    }

    /// <summary>The sites of a kind and family that appear in a band (<c>highsec</c>, <c>lowsec</c>, <c>nullsec</c>), in the table's order.</summary>
    public IReadOnlyList<SiteTemplate> For(string kind, string family, string band) =>
        [.. _all.Where(template => template.Kind == kind && template.Family == family && template.Bands.Contains(band))];

    /// <summary>The sites an exploration detector finds: those the client names "Detected ...".</summary>
    public IReadOnlyList<SiteTemplate> Detected(string family) =>
        [.. _all.Where(template => template.Kind == SiteTemplate.Signature && template.Family == family && template.Name.StartsWith("Detected ", StringComparison.Ordinal))];

    private sealed record File(List<SiteTemplate> Templates);

    public static SiteTemplates Load()
    {
        var known = Read("kspace-site-templates.json").Templates;
        // SDE 3396210 gives dungeons 2249 and 2400 identical localized names and factions.
        // The public Scout Outpost's client label also names its expedition version.
        const int ScoutOutpostExpedition = 2400;
        var scoutName = known.Single(site => site.DungeonId == 2249).DungeonNameId;
        for (var i = 0; i < known.Count; i++)
        {
            if (known[i].DungeonId is 14211 or 14212)
                known[i] = known[i] with { ExpeditionAward = new(ScoutOutpostExpedition, null, 0.05, scoutName) };
        }
        var ids = known.Select(site => site.Id).ToHashSet(StringComparer.Ordinal);
        // the older table: its sites stay known (one may be running), but only the unrated complexes are still drawn
        var older = Read("site-templates.json").Templates.Where(site => !ids.Contains(site.Id))
            .Select(site => site is { Kind: SiteTemplate.Signature, Family: "combat" } ? site with { Pool = "complex" } : site);
        return new SiteTemplates(known.Concat(older).Concat(Read("wormhole-site-templates.json").Templates).Concat(Read("sov-ore-site-templates.json").Templates));
    }

    private static File Read(string resource)
    {
        using var stream = typeof(SiteTemplates).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"{resource} is not in the assembly");
        return JsonSerializer.Deserialize<File>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException($"{resource} is empty");
    }
}
