using Eve.Data;
using Eve.Inventory;
using Eve.Sde;
using Eve.Services.Space.Sites;
using Npgsql;

namespace Eve.Services.Space.Tests;

/// <summary>What the containers of each kind of site hold, with the items of the real static data.</summary>
public sealed class SiteCanLootTests
{
    private static readonly SiteTemplates Sites = SiteTemplates.Load();

    private static readonly Lazy<Task<(SiteCanLoot Loot, Dictionary<int, SdeTypeSummary> Types)>> Shared = new(async () =>
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var sde = new SdeReader(source);
        return (await SiteCanLoot.LoadAsync(sde), (await sde.ReadTypeSummariesAsync()).ToDictionary(type => type.TypeId));
    });

    private static SiteCan Can(string site, string type, string band, string? role = null, int wormholeClass = 0)
    {
        var template = Sites.All.First(template => template.Name.Trim() == site);
        var container = template.Containers.First(container => role is null || container.Role == role);
        return new SiteCan(template, type, container.Role, container.Analyzer == "relic", band, wormholeClass);
    }

    private static async Task<List<(string Name, HackingLootItem Item)>> OpenAsync(SiteCan can, int cans = 4000)
    {
        var (loot, types) = await Shared.Value;
        Assert.True(SiteCanLoot.Covers(can));
        var random = new Random(11);
        return [.. Enumerable.Range(0, cans).SelectMany(_ => loot.Roll(can, random.NextDouble)).Select(item => (types[item.TypeId].Name, item))];
    }

    [PgFact]
    public async Task A_relic_container_holds_the_salvage_of_its_pirates_by_its_size_and_half_as_often_in_high_security()
    {
        var ruins = await OpenAsync(Can("Ruined Angel Crystal Quarry", "Angel Ruins", "nullsec"));
        var crumbling = await OpenAsync(Can("Crumbling Angel Crystal Quarry", "Angel Rubble", "highsec"));
        var rubble = await OpenAsync(Can("Crumbling Angel Crystal Quarry", "Angel Rubble", "nullsec"));

        Assert.InRange(ruins.Count(drop => drop.Name == "Trigger Unit") / 4000.0, 0.22, 0.28);
        Assert.DoesNotContain(ruins, drop => drop.Name is "Smashed Trigger Unit" or "Power Conduit");
        Assert.All(ruins.Where(drop => drop.Name == "Trigger Unit"), drop => Assert.InRange(drop.Item.Quantity, 1, 15));
        Assert.InRange(rubble.Count(drop => drop.Name == "Smashed Trigger Unit") / 4000.0, 0.22, 0.28);
        Assert.InRange(crumbling.Count(drop => drop.Name == "Smashed Trigger Unit") / 4000.0, 0.10, 0.15);
        Assert.DoesNotContain(crumbling, drop => drop.Item.BlueprintRuns is not null);

        var copies = ruins.Where(drop => drop.Item.BlueprintRuns is not null).ToList();
        Assert.InRange(copies.Count / 4000.0, 0.08, 0.12);
        Assert.Contains(copies, drop => drop.Name.EndsWith(" II Blueprint", StringComparison.Ordinal));
        Assert.All(copies, drop =>
        {
            Assert.InRange(drop.Item.BlueprintRuns!.Value, 1, 5);
            Assert.InRange(drop.Item.MaterialEfficiency, 0, 10);
            Assert.True(drop.Item.TimeEfficiency is >= 0 and <= 20 && drop.Item.TimeEfficiency % 2 == 0);
        });
    }

    [PgFact]
    public async Task A_data_container_holds_the_materials_of_its_pirates_a_decryptor_and_now_and_then_a_module_copy()
    {
        var opened = await OpenAsync(Can("Central Guristas Survey Site", "Guristas Mainframe", "nullsec"));

        Assert.InRange(opened.Count(drop => drop.Name == "Electronic Link") / 4000.0, 0.53, 0.59);
        Assert.InRange(opened.Count(drop => drop.Name.EndsWith("Decryptor", StringComparison.Ordinal)) / 4000.0, 0.77, 0.83);
        Assert.DoesNotContain(opened, drop => drop.Name is "Positron Cord" or "Datacore - Laser Physics");
        var copies = opened.Where(drop => drop.Item.BlueprintRuns is not null).ToList();
        Assert.Contains(copies, drop => drop.Name == "Zeugma Integrated Analyzer Blueprint");
        Assert.All(copies.Where(drop => drop.Name == "Reactive Armor Hardener Blueprint"), drop => Assert.InRange(drop.Item.BlueprintRuns!.Value, 3, 50));

        var highsec = await OpenAsync(Can("Central Guristas Survey Site", "Guristas Com Tower", "highsec"));
        Assert.DoesNotContain(highsec, drop => drop.Name is "Zeugma Integrated Analyzer Blueprint" || drop.Name.StartsWith("Dread Guristas", StringComparison.Ordinal));
        Assert.Contains(highsec, drop => drop.Name == "Ligature Integrated Analyzer Blueprint");
    }

    [PgFact]
    public async Task Sleeper_relics_come_from_wormholes_and_intact_ones_only_from_the_deeper_ones()
    {
        var site = Sites.All.First(template => template.Containers.Any(container => container.Role == "sleeper_artifact"));
        var shallow = await OpenAsync(new SiteCan(site, "Sleeper Artifact", "sleeper_artifact", true, null, 1));
        var deep = await OpenAsync(new SiteCan(site, "Sleeper Artifact", "sleeper_artifact", true, null, 6));
        var hull = await OpenAsync(new SiteCan(site, "Derelict Talocan Frigate", "talocan_hull", true, null, 6), 200);

        Assert.DoesNotContain(shallow, drop => drop.Name.Contains("Intact", StringComparison.Ordinal) && drop.Name != "Intact Armor Plates");
        Assert.Contains(shallow, drop => drop.Name == "Wrecked Power Cores");
        Assert.Contains(deep, drop => drop.Name == "Intact Weapon Subroutines");
        Assert.InRange(hull.Where(drop => drop.Name.Contains("Hull Section", StringComparison.Ordinal)).Sum(drop => drop.Item.Quantity), 200, 400);
        Assert.DoesNotContain(hull, drop => drop.Name.EndsWith("Power Cores", StringComparison.Ordinal));
    }

    [PgFact]
    public async Task A_ghost_site_holds_research_tools_and_implant_copies_and_its_bonus_container_a_signaller()
    {
        var superior = await OpenAsync(Can("Superior Angel Covert Research Facility", "Secure Vault", "nullsec"));
        var lesser = await OpenAsync(Can("Lesser Angel Covert Research Facility", "Secure Depot", "highsec"));
        var bonus = await OpenAsync(Can("Standard Angel Covert Research Facility", "Secure Databank", "lowsec", "bonus_research_cache"), 300);

        Assert.InRange(superior.Count(drop => drop.Name == "Covert Research Tools") / 4000.0, 0.82, 0.88);
        Assert.Contains(superior, drop => drop.Name == "High-grade Ascendancy Omega Blueprint" && drop.Item.BlueprintRuns is not null);
        Assert.DoesNotContain(superior, drop => drop.Name.StartsWith("Mid-grade", StringComparison.Ordinal));
        Assert.All(lesser.Where(drop => drop.Item.BlueprintRuns is not null), drop => Assert.StartsWith("Mid-grade Ascendancy", drop.Name));
        Assert.True(bonus.Count(drop => drop.Name == "Electro-Neural Signaller") >= 300);
        Assert.DoesNotContain(bonus, drop => drop.Item.BlueprintRuns is not null);
    }

    [PgFact]
    public async Task A_booster_site_holds_what_is_of_the_booster_it_is_named_after()
    {
        var facility = await OpenAsync(Can("Core Runner Drop Production Facility", "Com Relay", "lowsec"), 100);
        var distribution = await OpenAsync(Can("Core Runner Exile Distribution Base", "Com Relay", "lowsec"), 100);

        Assert.Equal(100, facility.Count(drop => drop.Item.BlueprintRuns == 50 && drop.Name.EndsWith("Drop Booster Blueprint", StringComparison.Ordinal)));
        Assert.DoesNotContain(facility, drop => drop.Name.StartsWith("Synth Drop Booster Bl", StringComparison.Ordinal));
        Assert.Contains(distribution, drop => drop is { Name: "Synth Exile Booster Blueprint", Item.BlueprintRuns: 500 });
        Assert.All(facility, drop => Assert.Contains("Drop Booster", drop.Name));
    }

    [PgFact]
    public async Task A_rogue_drone_complex_has_the_plain_loot_and_one_container_in_ten_a_drone_copy()
    {
        var (loot, types) = await Shared.Value;
        var can = Can("Abandoned Research Complex DG003", "Research Cache", "nullsec", "research_laboratory");
        Assert.False(SiteCanLoot.Covers(can));

        var random = new Random(5);
        var copies = Enumerable.Range(0, 2000).SelectMany(_ => loot.DroneCopies(can, random.NextDouble)).ToList();
        Assert.InRange(copies.Count, 160, 240);
        Assert.All(copies, copy => Assert.Equal(120, copy.BlueprintRuns));
        Assert.Contains(copies, copy => types[copy.TypeId].Name == "'Integrated' Hobgoblin Blueprint");
    }

    [PgFact]
    public async Task A_hacked_container_keeps_the_copy_with_its_runs_and_an_attempt_settled_again_finds_the_same()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        var (loot, _) = await Shared.Value;
        var site = Sites.All.First(template => template.Name == "Core Runner Drop Production Facility");
        const long container = 5_300_000_100_001;
        await rig.InsertAsync(new SiteContainerRecord(container, 5_300_000_000_901, SiteContainerRig.SolarSystemId, "booster", false, 17, 306, [0, 0, 0], 50, 3, 0, "secure", rig.Now + 60_000)
        {
            Template = site.Id,
        });
        var hacks = rig.Hacks();
        hacks.Loot = () => Task.FromResult(loot);
        hacks.CanOf = record => new SiteCan(Sites.ById(record.Template!)!, "Com Relay", record.Role, record.Relic, "lowsec");
        var target = (await hacks.FindAsync(container, CancellationToken.None))!;
        var reservation = Guid.NewGuid();
        Assert.True(await hacks.TryReserveAsync(target, reservation, 99_001, 1, CancellationToken.None));

        var won = await hacks.EndedAsync(target, reservation, true, 99_001, CancellationToken.None);
        Assert.Equal(won, await hacks.EndedAsync(target, reservation, true, 99_001, CancellationToken.None));

        var copy = Assert.Single(await new PgItemStore(rig.Source, rig.ItemsSchema).InContainerAsync(container), item => item.BlueprintCopy);
        Assert.Equal((50, 0, 0, true), (copy.BlueprintRuns, copy.MaterialEfficiency, copy.TimeEfficiency, copy.Singleton));
        Assert.Contains(won, item => item.TypeId == copy.TypeId && item.BlueprintRuns == 50);
    }
}
