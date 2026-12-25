using System.Text.RegularExpressions;
using Eve.Sde;

namespace Eve.Services.Space.Sites;

/// <summary>A container of a site as far as its loot goes: its site, its type, its role and where it is (the band, and the class in J-space).</summary>
public sealed record SiteCan(SiteTemplate Site, string TypeName, string Role, bool Relic, string? Band, int WormholeClass = 0);

/// <summary>
/// What a hacked container of a site holds: the salvage of the site's pirates in a relic container by its size, their materials, datacores and decryptors in a data container, Sleeper
/// relics in J-space, research tools in a ghost site, boosters in a booster site, and blueprint copies in some. CCP publishes no such table; the pools and the chances are of
/// EveJS 261223.2 (docs/reference/compat/DEVIATIONS.md, "What a site's containers hold").
/// </summary>
public sealed class SiteCanLoot
{
    private sealed record Chance(double Of, int Minimum = 1, int Maximum = 1)
    {
        public Chance Times(double scale) => this with { Of = Of * scale };
    }

    /// <summary>What one kind of pirates leaves. <see cref="Advanced"/> and <see cref="Damaged"/> are the salvage of its own ships.</summary>
    private sealed record Pirates(
        string[] Advanced, string[] Damaged, string[] Datacores, string[] Materials, string[] Condensers, string EncryptionBook, (string Name, int Weight)[] RiggingBooks,
        string[] Ancient, string[] Artifacts, string BlueprintPrefixes);

    private sealed record DataCan(Chance Datacore, Chance? Condenser, Chance First, Chance Second, Chance? Third);

    private static readonly string[] CommonAdvanced = ["Artificial Neural Network", "Interface Circuit", "Logic Circuit", "Micro Circuit", "Power Circuit"];
    private static readonly string[] CommonDamaged = ["Damaged Artificial Neural Network", "Fried Interface Circuit", "Burned Logic Circuit", "Charred Micro Circuit", "Tripped Power Circuit"];

    private static readonly string[] Takmahl =
    [
        "Takmahl Binary Texts", "Takmahl Centrifugal Primer", "Takmahl Cohere Cord", "Takmahl Diamond Rod", "Takmahl Gyro Ballast", "Takmahl Magnetic Slab",
        "Takmahl Phrenic Appendix", "Takmahl Solid Mox", "Takmahl Tri-polished Lens",
    ];

    private static readonly string[] AmarrCores = Datacores(
        "Mechanical Engineering", "Hydromagnetic Physics", "Molecular Engineering", "Nanite Engineering", "Quantum Physics", "Amarrian Starship Engineering", "High Energy Physics",
        "Laser Physics");

    private static readonly Dictionary<string, Pirates> OfPirates = new(StringComparer.Ordinal)
    {
        ["angel"] = new(
            ["Impetus Console", "Single-crystal Superalloy I-beam", "Trigger Unit"], ["Thruster Console", "Alloyed Tritanium Bar", "Smashed Trigger Unit"],
            Datacores("Mechanical Engineering", "Molecular Engineering", "Nanite Engineering", "Rocket Science", "Minmatar Starship Engineering", "Nuclear Physics"),
            ["Electric Conduit", "Mechanic Parts", "Energy Cells"], Condensers("AV", "CV"), "Minmatar Encryption Methods",
            [("Jury Rigging", 37), ("Projectile Weapon Rigging", 9), ("Astronautics Rigging", 3)],
            [
                "Sleeper Cryo Batteries", "Sleeper Data Crystals", "Sleeper Data Interface Protocol", "Sleeper Foundation Block", "Sleeper Heat Nullifying Coil", "Sleeper Micro Circuits",
                "Sleeper Nanite Cluster", "Sleeper Technical Schematics",
            ],
            ["Angel Simple Trigger Mechanism", "Angel Standard Trigger Mechanism", "Angel Advanced Trigger Mechanism"], "Angel|Domination"),
        ["blood"] = new(
            ["Capacitor Console", "Power Conduit"], ["Melted Capacitor Console", "Tangled Power Conduit"], AmarrCores,
            ["Positron Cord", "Auxiliary Parts", "Force Cable"], Condensers("LM"), "Amarr Encryption Methods",
            [("Jury Rigging", 37), ("Armor Rigging", 8), ("Energy Weapon Rigging", 8)], Takmahl, [], "Blood|Dark Blood"),
        ["guristas"] = new(
            ["Enhanced Ward Console", "Intact Shield Emitter", "Telemetry Processor"], ["Ward Console", "Malfunctioning Shield Emitter", "Scorched Telemetry Processor"],
            Datacores(
                "Mechanical Engineering", "Hydromagnetic Physics", "Quantum Physics", "Electromagnetic Physics", "Electronic Engineering", "Graviton Physics", "Rocket Science",
                "Caldari Starship Engineering"),
            ["Electronic Link", "Spare Parts", "Power Couplings"], Condensers("AG", "CV"), "Caldari Encryption Methods",
            [("Jury Rigging", 37), ("Electronic Superiority Rigging", 6), ("Launcher Rigging", 5)],
            [
                "Talocan Info Shards", "Talocan Mathematical Schematics", "Talocan Mechanical Gears", "Talocan Partition Plates", "Talocan Perpetual Clock", "Talocan Reflective Sheets",
                "Talocan Solid Atomizer",
            ],
            ["Guristas Graviton Hardening", "Guristas Light Weapon Console"], "Guristas|Dread Guristas"),
        ["sansha"] = new(
            ["Current Pump", "Intact Armor Plates", "Nanite Compound"], ["Defective Current Pump", "Armor Plates", "Contaminated Nanite Compound"], AmarrCores,
            ["Positron Cord", "Auxiliary Parts", "Force Cable"], Condensers("AG", "LM"), "Amarr Encryption Methods",
            [("Jury Rigging", 37), ("Energy Weapon Rigging", 4), ("Armor Rigging", 2)], Takmahl, [], "Sansha|True Sansha"),
        ["serpentis"] = new(
            ["Conductive Thermoplastic", "Drone Transceiver", "Lorentz Fluid"],
            ["Conductive Polymer", "Broken Drone Transceiver", "Contaminated Lorentz Fluid", "Malfunctioning Shield Emitter"],
            Datacores("Mechanical Engineering", "Electromagnetic Physics", "Electronic Engineering", "Graviton Physics", "Gallentean Starship Engineering", "Plasma Physics"),
            ["Current Amplifier", "Second-hand Parts", "Heat Depressor"], Condensers("AV", "CV"), "Gallente Encryption Methods",
            [("Jury Rigging", 37), ("Hybrid Weapon Rigging", 11), ("Drones Rigging", 8)],
            [
                "Yan Jung Nano Fabric", "Yan Jung Paradox Box", "Yan Jung Plenary Wire", "Yan Jung Semiotic Theory", "Yan Jung Silk Armor", "Yan Jung Thunder Kite",
                "Yan Jung Trigonometric Laws", "Yan Jung Vellum Etch", "Yan Jung Void Machine",
            ],
            ["Serpentis Plain Target Guider", "Serpentis Complex Target Guider", "Serpentis Modified Capital Microprocessor"], "Serpentis|Shadow"),
    };

    /// <summary>The chances of each salvage item in a relic container of a size: the damaged kind and the advanced kind.</summary>
    private static readonly Dictionary<string, (Chance? Damaged, Chance Advanced)> RelicCans = new(StringComparer.Ordinal)
    {
        ["debris"] = (new(0.30, 3, 10), new(0.032, 1, 2)), ["rubble"] = (new(0.25, 3, 20), new(0.055, 1, 3)), ["remains"] = (new(0.50, 5, 40), new(0.125, 1, 5)),
        ["ruins"] = (null, new(0.25, 1, 15)),
    };

    private static readonly Dictionary<string, DataCan> DataCans = new(StringComparer.Ordinal)
    {
        ["info shard"] = new(new(0.05, 1, 2), new(0.22, 4, 8), new(0.56, 16, 35), new(0.44, 7, 15), null),
        ["com tower"] = new(new(0.05, 2, 4), null, new(0.56, 35, 75), new(0.44, 15, 32), new(0.40, 7, 15)),
        ["mainframe"] = new(new(0.06, 2, 5), null, new(0.56, 45, 90), new(0.44, 20, 40), new(0.40, 10, 20)),
        ["databank"] = new(new(0.07, 3, 6), null, new(0.56, 55, 110), new(0.44, 25, 50), new(0.40, 12, 25)),
    };

    private static readonly (string Name, int Weight)[] Decryptors =
    [
        ("Symmetry Decryptor", 683), ("Process Decryptor", 207), ("Parity Decryptor", 87), ("Accelerant Decryptor", 85), ("Augmentation Decryptor", 70),
        ("Optimized Attainment Decryptor", 2), ("Optimized Augmentation Decryptor", 2), ("Attainment Decryptor", 2),
    ];

    private static readonly (string Name, int Weight)[] Needlejacks = [("Noise-5 'Needlejack' Filament", 213), ("Signal-5 'Needlejack' Filament", 94)];
    private static readonly string[] HighTech = ["High-Tech Manufacturing Tools", "High-Tech Data Chip", "High-Tech Scanner"];
    private static readonly string[] Weathers = ["Dark", "Electrical", "Exotic", "Firestorm", "Gamma"];
    private static readonly string[] CalmFilaments = [.. Weathers.Select(weather => $"Calm {weather} Filament")];
    private static readonly string[] TranquilFilaments = [.. Weathers.Select(weather => $"Tranquil {weather} Filament")];

    private static readonly string[] SubsystemCores = Datacores(
        "Defensive Subsystems Engineering", "Propulsion Subsystems Engineering", "Core Subsystems Engineering", "Offensive Subsystems Engineering");

    private static readonly string[] AncientSalvage =
    [
        "Melted Nanoribbons", "Fused Nanomechanical Engines", "Powdered C-540 Graphite", "Modified Fluid Router", "Heuristic Selfassemblers", "Cartesian Temporal Coordinator",
        "Thermoelectric Catalysts", "Electromechanical Hull Sheeting",
    ];

    private static readonly string[] RareAncientSalvage =
    [
        "Emergent Combat Analyzer", "Neurovisual Input Matrix", "Resonance Calibration Matrix", "Defensive Control Node", "Jump Drive Control Nexus", "Central System Controller",
        "Emergent Combat Intelligence",
    ];

    private static readonly string[] SleeperSalvage = ["Intact Armor Plates", "Tripped Power Circuit", "Burned Logic Circuit", "Charred Micro Circuit"];

    private static readonly string[] HullRelics = ["{0} Hull Section", "Small {0} Hull Section"];
    private static readonly string[] AllRelics = [.. HullRelics, "{0} Thruster Sections", "{0} Power Cores", "{0} Armor Nanobot", "{0} Weapon Subroutines"];

    /// <summary>How likely a Sleeper relic is intact, malfunctioning or wrecked, by the depth of the wormhole (classes 1-2, 3-4, 5-6).</summary>
    private static readonly (int Intact, int Malfunctioning, int Wrecked)[] RelicQuality = [(0, 25, 75), (5, 40, 55), (20, 45, 35)];

    private static readonly Dictionary<string, (Chance Tools, double Wheel, Chance? Component)> GhostTiers = new(StringComparer.Ordinal)
    {
        ["lesser"] = (new(0.85, 2, 5), 0.10, null), ["standard"] = (new(0.85, 3, 7), 0.12, new(0.10, 1, 2)), ["improved"] = (new(0.85, 4, 9), 0.15, new(0.12, 1, 2)),
        ["superior"] = (new(0.85, 5, 12), 0.18, new(0.15, 1, 3)),
    };

    private static readonly string[] BoosterFamilies = ["Crash", "Exile", "Mindflood", "X-Instinct", "Sooth Sayer", "Blue Pill", "Drop", "Frentix"];

    private static readonly Regex Pirate = new("(?<angel>angel|cartel)|(?<blood>blood)|(?<guristas>guristas|pith)|(?<sansha>sansha)|(?<serpentis>serpentis|corelum)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DroneComplex = new(@"^(?:Detected )?(Abandoned|Derelict) Research Complex D([ACGM])\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SleeperCache = new("^(Limited|Standard|Superior) Sleeper Cache$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ResearchCan = new("lab|research|science|think tank", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ShipRig = new("^(Small|Medium|Large|Capital) .+ II Blueprint$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>The groups of the blueprints of starbase modules, and of rigs.</summary>
    private static readonly HashSet<int> StarbaseBlueprints = [841, 853, 854, 855, 856, 857, 858, 859, 860, 871, 1048];
    private const int RigBlueprints = 787, BlueprintCategory = 9;

    /// <summary>A module copy in a pirate data container comes this often in 1400 containers: in high security, and elsewhere. The prototypes have 3 to 50 runs.</summary>
    private static readonly (string Name, int Highsec, int Elsewhere, bool Prototype)[] ModuleCopies =
    [
        ("Ligature Integrated Analyzer Blueprint", 20, 20, false), ("Small Ancillary Armor Repairer Blueprint", 15, 15, false), ("Medium Micro Jump Drive Blueprint", 4, 4, false),
        ("Reactive Armor Hardener Blueprint", 4, 4, true), ("Large Micro Jump Drive Blueprint", 2, 2, false), ("Medium Ancillary Remote Shield Booster Blueprint", 2, 2, false),
        ("Small Ancillary Remote Shield Booster Blueprint", 1, 1, false), ("Small Ancillary Remote Armor Repairer Blueprint", 1, 1, false),
        ("Large Ancillary Armor Repairer Blueprint", 1, 1, false), ("Small Ancillary Shield Booster Blueprint", 1, 1, true), ("Medium Ancillary Shield Booster Blueprint", 1, 1, true),
        ("Large Ancillary Shield Booster Blueprint", 1, 1, true), ("X-Large Ancillary Shield Booster Blueprint", 1, 1, true), ("Signature Radius Suppressor I Blueprint", 1, 1, true),
        ("Medium Ancillary Armor Repairer Blueprint", 1, 15, false), ("Zeugma Integrated Analyzer Blueprint", 0, 5, false),
    ];
    private const int ModuleCopyCans = 1400;
    private const double CopyChance = 0.1;

    private static readonly string[] Polarized =
    [
        "Small Focused Pulse Laser", "Heavy Pulse Laser", "Mega Pulse Laser", "Light Neutron Blaster", "Heavy Neutron Blaster", "Neutron Blaster Cannon", "200mm AutoCannon",
        "425mm AutoCannon", "800mm Repeating Cannon", "Rocket Launcher", "Heavy Assault Missile Launcher", "Torpedo Launcher",
    ];

    private readonly Dictionary<string, SdeTypeSummary> _types;
    private readonly HashSet<int> _blueprintGroups;
    private readonly SdeTypeSummary[] _rigs, _starbases;

    /// <param name="types">The published types of the static data.</param>
    /// <param name="blueprintGroups">The groups whose types are blueprints (never those of reaction formulas, which have no copies).</param>
    public SiteCanLoot(IEnumerable<SdeTypeSummary> types, IEnumerable<int> blueprintGroups)
    {
        _types = new(StringComparer.Ordinal);
        foreach (var type in types.OrderBy(type => type.TypeId))
        {
            _types.TryAdd(type.Name, type);
        }
        _blueprintGroups = [.. blueprintGroups];
        _rigs = [.. _types.Values.Where(type => type.GroupId == RigBlueprints && ShipRig.IsMatch(type.Name)).OrderBy(type => type.TypeId)];
        _starbases = [.. _types.Values.Where(type => StarbaseBlueprints.Contains(type.GroupId) && type.Name.EndsWith(" Blueprint", StringComparison.Ordinal)).OrderBy(type => type.TypeId)];
    }

    public static async Task<SiteCanLoot> LoadAsync(SdeReader sde, CancellationToken cancellationToken = default)
    {
        var groups = (await sde.ReadAsync("groups", cancellationToken: cancellationToken))
            .Where(row => row.Doc.GetProperty("categoryID").GetInt32() == BlueprintCategory
                && !SdeReader.English(row.Doc.GetProperty("name")).Contains("reaction formula", StringComparison.OrdinalIgnoreCase))
            .Select(row => (int)row.Key);
        return new SiteCanLoot((await sde.ReadTypeSummariesAsync(cancellationToken)).Where(type => type.Published), groups);
    }

    /// <summary>What the container holds; one that is not covered (<see cref="Covers"/>) has the plain loot of <see cref="SiteLoot"/>.</summary>
    public IReadOnlyList<HackingLootItem> Roll(SiteCan can, Func<double> random)
    {
        var draw = new Draw(this, random);
        switch (can.Role)
        {
            case "sleeper_artifact": SleeperRelics(draw, can.WormholeClass, AllRelics); break;
            case "talocan_hull": SleeperRelics(draw, can.WormholeClass, HullRelics); break;
            case "sleeper_databank": SleeperData(draw); break;
            case "research_cache" or "bonus_research_cache": Ghost(draw, can); break;
            case "booster": Booster(draw, can); break;
            default: KnownSpace(draw, can); break;
        }
        return draw.Items;
    }

    /// <summary>Whether <see cref="Roll"/> has a rule for the container.</summary>
    public static bool Covers(SiteCan can) =>
        can.Role is "sleeper_artifact" or "talocan_hull" or "sleeper_databank" or "research_cache" or "bonus_research_cache" or "booster"
        || SleeperCache.IsMatch(can.Site.Name) || PiratesOf(can.Site) is not null || (can.Relic && can.Site.Name.Contains("Rogue Drone", StringComparison.Ordinal));

    /// <summary>The copies in the containers of a rogue drone research complex, which else have the plain loot.</summary>
    public IReadOnlyList<HackingLootItem> DroneCopies(SiteCan can, Func<double> random)
    {
        if (DroneComplex.Match(can.Site.Name) is not { Success: true } complex)
        {
            return [];
        }
        var draw = new Draw(this, random);
        string[] drones = complex.Groups[2].Value switch
        {
            "A" => ["Acolyte", "Infiltrator", "Praetor"],
            "C" => ["Hornet", "Vespa", "Wasp"],
            "G" => ["Hobgoblin", "Hammerhead", "Ogre"],
            _ => ["Warrior", "Valkyrie", "Berserker"],
        };
        var grade = complex.Groups[1].Value == "Derelict" ? "Augmented" : "Integrated";
        draw.Copy(CopyChance, [.. drones.Select(drone => $"'{grade}' {drone} Blueprint")], can.Role == "research_laboratory" ? new Copied(120, 120) : null);
        return draw.Items;
    }

    private static string? PiratesOf(SiteTemplate site) =>
        Pirate.Match(site.Name) is { Success: true } match ? OfPirates.Keys.First(name => match.Groups[name].Success) : null;

    private void KnownSpace(Draw draw, SiteCan can)
    {
        if (SleeperCache.IsMatch(can.Site.Name))
        {
            if (can.Relic)
            {
                SleeperRelics(draw, 0, null);
            }
            else
            {
                SleeperData(draw);
            }
            draw.Copy(CopyChance, [.. Polarized.Select(name => $"Polarized {name} Blueprint")], null);
            return;
        }
        var scale = can.Band switch { "highsec" => 0.5, "lowsec" => 0.75, _ => 1.0 };
        var pirates = PiratesOf(can.Site) is { } name ? OfPirates[name] : null;
        if (can.Relic)
        {
            PirateRelics(draw, can, pirates, scale);
        }
        else if (pirates is not null)
        {
            PirateData(draw, can, pirates, scale);
        }
    }

    private void PirateRelics(Draw draw, SiteCan can, Pirates? pirates, double scale)
    {
        var (damaged, advanced) = RelicCans[SizeOf(can.TypeName, RelicCans.Keys, "remains")];
        // a site of the rogue drones has the salvage of everyone
        IEnumerable<Pirates> owners = pirates is null ? OfPirates.Values : [pirates];
        if (damaged is not null)
        {
            draw.Each([.. CommonDamaged.Concat(owners.SelectMany(owner => owner.Damaged)).Distinct()], damaged.Times(scale));
        }
        draw.Each([.. CommonAdvanced.Concat(owners.SelectMany(owner => owner.Advanced)).Distinct()], advanced.Times(scale));
        draw.One(["Metal Scraps"], new Chance(0.12, 1, 2).Times(scale));
        draw.One(["Spatial Attunement Unit"], new Chance(0.12, 1, 3).Times(scale));
        if (can.Band != "highsec")
        {
            draw.Copy(CopyChance, [.. _rigs.Concat(StarbasesOf(pirates)).Select(type => type.Name)], null);
        }
    }

    private void PirateData(Draw draw, SiteCan can, Pirates pirates, double scale)
    {
        var size = DataCans[SizeOf(can.TypeName, DataCans.Keys, "mainframe")];
        draw.Each(pirates.Datacores, size.Datacore.Times(scale));
        draw.One(pirates.Condensers, size.Condenser?.Times(scale));
        draw.One([pirates.Materials[0]], size.First.Times(scale));
        draw.One([pirates.Materials[1]], size.Second.Times(scale));
        draw.One([pirates.Materials[2]], size.Third?.Times(scale));
        // the decryptors and the Pochven filaments are as common in high security as elsewhere
        draw.Weighted(Decryptors, new Chance(0.80));
        draw.One([pirates.EncryptionBook], new Chance(0.024 * scale));
        draw.Weighted(pirates.RiggingBooks, new Chance(0.076 * scale));
        draw.One(HighTech, new Chance(0.114 * scale));
        draw.One(CalmFilaments, new Chance(0.128 * scale));
        draw.One(TranquilFilaments, new Chance(0.008 * scale));
        draw.Weighted(Needlejacks, new Chance(0.20));
        draw.Each(pirates.Ancient, new Chance(0.04 * scale));
        draw.Each(pirates.Artifacts, new Chance(0.02 * scale));
        DataCopies(draw, can.Band == "highsec", pirates);
    }

    /// <summary>At most one copy a container: one draw says whether there is one and which.</summary>
    private void DataCopies(Draw draw, bool highsec, Pirates pirates)
    {
        var slot = (int)(draw.Random() * ModuleCopyCans);
        foreach (var (name, inHighsec, elsewhere, prototype) in ModuleCopies)
        {
            var weight = highsec ? inHighsec : elsewhere;
            if (slot < weight)
            {
                draw.Copy(1, [name], prototype ? new Copied(3, 50) : null);
                return;
            }
            slot -= weight;
        }
        if (highsec)
        {
            return;
        }
        // the starbase modules have the share they had when one container in ten held one of them or of nine modules
        var starbases = StarbasesOf(pirates).Select(type => type.Name).ToArray();
        if (slot < Math.Round(ModuleCopyCans * CopyChance * starbases.Length / (starbases.Length + 9)))
        {
            draw.Copy(1, starbases, null);
        }
    }

    private IEnumerable<SdeTypeSummary> StarbasesOf(Pirates? pirates)
    {
        var prefixes = (pirates is null ? OfPirates.Values.SelectMany(owner => owner.BlueprintPrefixes.Split('|')) : pirates.BlueprintPrefixes.Split('|')).ToArray();
        return _starbases.Where(type => prefixes.Any(prefix => type.Name.StartsWith(prefix + " ", StringComparison.Ordinal)));
    }

    private static void SleeperRelics(Draw draw, int wormholeClass, string[]? relics)
    {
        var depth = wormholeClass >= 5 ? 2 : wormholeClass >= 3 ? 1 : 0;
        if (relics is not null)
        {
            var (intact, malfunctioning, wrecked) = RelicQuality[depth];
            // the hull of a Talocan ship always has one or two sections
            var chance = relics == HullRelics ? new Chance(1, 1, 2) : new Chance(0.5 + depth * 0.1);
            draw.Weighted(
                [.. relics.SelectMany(relic => new[] { (Name(relic, "Intact"), intact), (Name(relic, "Malfunctioning"), malfunctioning), (Name(relic, "Wrecked"), wrecked) })], chance);
        }
        draw.Each(AncientSalvage, new Chance(0.18 + depth * 0.06, 2, 6));
        draw.Each(RareAncientSalvage, new Chance(depth switch { 0 => 0.04, 1 => 0.06, _ => 0.09 }, 1, 2));
        if (relics != HullRelics)
        {
            draw.Each(SleeperSalvage, new Chance(0.10, 1, 4));
        }

        static string Name(string relic, string quality) => relic.Replace("{0}", quality, StringComparison.Ordinal);
    }

    private static void SleeperData(Draw draw)
    {
        draw.Each(SubsystemCores, new Chance(0.15, 1, 4));
        draw.Weighted(Decryptors, new Chance(0.08));
    }

    private static void Ghost(Draw draw, SiteCan can)
    {
        var tier = can.Site.Tier is { } named && GhostTiers.ContainsKey(named) ? named : "standard";
        var (tools, wheel, component) = GhostTiers[tier];
        var bonus = can.Role == "bonus_research_cache";
        draw.One(["Covert Research Tools"], bonus ? tools with { Minimum = tools.Minimum + 2, Maximum = tools.Maximum + 2 } : tools);
        draw.One(["Shattered Villard Wheel"], new Chance(wheel * (bonus ? 1.5 : 1), 1, 2));
        draw.One(["Electro-Neural Signaller", "Nano Regulation Gate"], component);
        if (bonus)
        {
            if (can.Band != "highsec")
            {
                draw.One(["Electro-Neural Signaller"], new Chance(1));
            }
            return;
        }
        string[] all = ["Alpha", "Beta", "Gamma", "Delta", "Epsilon"], some = ["Delta", "Epsilon", "Gamma", "Omega"];
        var copies = new List<string>();
        void Implants(string grade, params string[] parts) => copies.AddRange(parts.Select(part => $"{grade}-grade Ascendancy {part} Blueprint"));
        switch (tier)
        {
            case "lesser": Implants("Mid", all); break;
            case "standard": Implants("Mid", some); Implants("High", "Alpha", "Beta"); break;
            case "improved": Implants("Mid", some); Implants("High", all); break;
            default: Implants("High", "Delta", "Epsilon", "Gamma"); break;
        }
        if (tier == "superior" && Is("Secure Vault"))
        {
            Implants("High", "Omega");
        }
        if (tier != "lesser")
        {
            copies.Add("'Wetu' Mobile Depot Blueprint");
        }
        if (tier is "improved" or "superior")
        {
            copies.Add("'Yurt' Mobile Depot Blueprint");
        }
        if (tier is "standard" or "improved" && Is("Secure Databank"))
        {
            copies.Add("'Packrat' Mobile Tractor Unit Blueprint");
        }
        if (tier is "improved" or "superior" && Is("Secure Mainframe"))
        {
            copies.Add("'Magpie' Mobile Tractor Unit Blueprint");
        }
        draw.Copy(CopyChance, [.. copies], null);

        bool Is(string type) => can.TypeName.Contains(type, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A container of a booster site: what is of the booster the site is named after, or of any.</summary>
    private void Booster(Draw draw, SiteCan can)
    {
        string[] families = BoosterFamilies.FirstOrDefault(family => can.Site.Name.Contains(family, StringComparison.OrdinalIgnoreCase)) is { } own ? [own] : BoosterFamilies;
        string[] strengths = can.Site.Tier switch
        {
            "chemical_lab" or "gas_processing_site" => [],
            "distribution_base" => ["Synth", "Standard", "Improved"],
            _ => ["Standard", "Improved", "Strong"],
        };
        var copies = Known(strengths.SelectMany(strength => families.Select(family => $"{strength} {family} Booster Blueprint")));
        if (copies.Length > 0)
        {
            var copy = copies[draw.Index(copies.Length)];
            draw.Copy(1, [copy], copy.StartsWith("Synth ", StringComparison.Ordinal) ? new Copied(500, 500) : new Copied(50, 50));
        }
        draw.One(Known(families.Select(family => $"Standard {family} Booster Reaction Formula")), new Chance(1));
        if (ResearchCan.IsMatch(can.TypeName))
        {
            draw.One(Known(["Biology", "Drug Manufacturing", "Neurotoxin Recovery", "Neurotoxin Control"]), new Chance(1));
        }
        else
        {
            draw.One(Known(families.SelectMany(family => new[] { $"Standard {family} Booster", $"Improved {family} Booster", $"Synth {family} Booster" })), new Chance(1, 1, 2));
        }
    }

    private string[] Known(IEnumerable<string> names) => [.. names.Where(_types.ContainsKey)];

    private static string SizeOf(string typeName, IEnumerable<string> sizes, string otherwise) =>
        sizes.FirstOrDefault(size => typeName.EndsWith(size, StringComparison.OrdinalIgnoreCase)) ?? otherwise;

    private static string[] Datacores(params string[] fields) => [.. fields.Select(field => $"Datacore - {field}")];

    private static string[] Condensers(params string[] kinds) => [.. kinds.Select(kind => $"{kind}-Composite Molecular Condenser")];

    /// <summary>The runs a copy has; one whose runs are not known has 1 to 5 and is researched at random.</summary>
    private sealed record Copied(int Minimum, int Maximum);

    /// <summary>One container being filled. A name the static data does not have is not in it.</summary>
    private sealed class Draw(SiteCanLoot loot, Func<double> random)
    {
        private readonly List<HackingLootItem> _copies = [];
        private readonly Dictionary<int, long> _stacks = [];

        public IReadOnlyList<HackingLootItem> Items => [.. _stacks.Select(stack => new HackingLootItem(stack.Key, stack.Value)), .. _copies];

        public double Random() => random();

        public int Index(int count) => Math.Min(count - 1, (int)(random() * count));

        /// <summary>Every item on its own chance.</summary>
        public void Each(string[] names, Chance chance)
        {
            foreach (var name in names)
            {
                One([name], chance);
            }
        }

        /// <summary>One item of the names, each as likely.</summary>
        public void One(string[] names, Chance? chance)
        {
            if (chance is not null && names.Length > 0 && random() < chance.Of)
            {
                Put(names[Index(names.Length)], chance);
            }
        }

        public void Weighted((string Name, int Weight)[] names, Chance chance)
        {
            if (random() >= chance.Of)
            {
                return;
            }
            var left = random() * names.Sum(name => name.Weight);
            foreach (var (name, weight) in names)
            {
                left -= weight;
                if (left < 0)
                {
                    Put(name, chance);
                    return;
                }
            }
        }

        public void Copy(double chance, string[] names, Copied? runs)
        {
            var known = names.Where(name => loot._types.TryGetValue(name, out var type) && loot._blueprintGroups.Contains(type.GroupId)).ToArray();
            if (random() >= chance || known.Length == 0)
            {
                return;
            }
            var typeId = loot._types[known[Index(known.Length)]].TypeId;
            _copies.Add(runs is null
                ? new HackingLootItem(typeId, 1, 1 + Index(5), Index(11), 2 * Index(11))
                : new HackingLootItem(typeId, 1, runs.Minimum + Index(runs.Maximum - runs.Minimum + 1)));
        }

        private void Put(string name, Chance chance)
        {
            if (loot._types.TryGetValue(name, out var type))
            {
                _stacks[type.TypeId] = _stacks.GetValueOrDefault(type.TypeId) + chance.Minimum + Index(chance.Maximum - chance.Minimum + 1);
            }
        }
    }
}
