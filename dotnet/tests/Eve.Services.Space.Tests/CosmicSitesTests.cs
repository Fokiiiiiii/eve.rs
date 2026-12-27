using System.Text.RegularExpressions;
using Eve.Content;
using Eve.Services;
using Eve.Data;
using Eve.Events;
using Eve.Macho;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services.Space.Scanning;
using Eve.Services.Space.Sites;
using Eve.Universe;
using Eve.Wormholes;
using Npgsql;

namespace Eve.Services.Space.Tests;

/// <summary>The cosmic sites' rules that need no database: the codes, the places and the templates.</summary>
public sealed class CosmicSiteRulesTests
{
    private static readonly Regex CodeForm = new("^[A-Z]{3}-[0-9]{3}$");

    [Fact]
    public void A_seed_gives_the_same_code_and_place_on_every_run_and_another_seed_another_code()
    {
        var anchors = new[] { new SiteAnchor(1, [1e11, 0, 0]) };
        var first = SitePlacement.Place(anchors, "anomaly:combat:30000001:0:0");
        var again = SitePlacement.Place(anchors, "anomaly:combat:30000001:0:0");
        Assert.Equal(first.Position, again.Position);
        Assert.Equal(SiteSeed.Code("x:1"), SiteSeed.Code("x:1"));
        Assert.NotEqual(SiteSeed.Code("x:1"), SiteSeed.Code("x:2"));
    }

    [Fact]
    public void A_code_is_three_letters_a_dash_and_three_digits()
    {
        for (var i = 0; i < 300; i++)
        {
            Assert.True(CodeForm.IsMatch(SiteSeed.Code($"seed:{i}")), SiteSeed.Code($"seed:{i}"));
        }
    }

    [Fact]
    public void A_site_lies_between_half_an_au_and_four_au_from_its_anchor_within_the_pitch_band()
    {
        var anchor = new SiteAnchor(7, [1.0e11, -2.0e10, 3.0e10]);
        for (var i = 0; i < 300; i++)
        {
            var (placed, position) = SitePlacement.Place([anchor], $"seed:{i}");
            var offset = new[] { position[0] - anchor.Position[0], position[1] - anchor.Position[1], position[2] - anchor.Position[2] };
            var distance = Math.Sqrt(offset.Sum(v => v * v));
            Assert.Equal(7, placed.Id);
            Assert.InRange(distance / ProbeScanMath.AuMeters, SitePlacement.MinimumAu, SitePlacement.MaximumAu);
            Assert.InRange(offset[1] / distance, -Math.Sin(0.14) - 1e-9, Math.Sin(0.14) + 1e-9);
        }
    }

    [Fact]
    public void A_system_draws_the_sites_of_its_band_its_pirates_its_security_and_its_region()
    {
        var templates = SiteTemplates.Load();
        Assert.Equal(templates.All.Count, templates.All.Select(template => template.Id).Distinct().Count());
        Assert.Equal([.. Enumerable.Repeat(0, 5)], Draw(-0.5, "guristas").Where(slot => slot.Pool == "combat").Select(_ => 0));

        var low = Draw(0.3, "angels");
        Assert.Equal(["combat", "complex", "data", "ded", "drones", "gas", "ore", "relic"],
            low.Where(slot => slot.Window is null && slot.Candidates.Count > 0).Select(slot => slot.Pool).Distinct().Order(StringComparer.Ordinal));
        Assert.All(low.Where(slot => slot.Pool is "combat" or "data" or "relic" or "ded").SelectMany(slot => slot.Candidates), site => Assert.Equal("angels", site.Pirates));
        Assert.All(low.Where(slot => slot.Pool is not ("ore" or "gas")).SelectMany(slot => slot.Candidates), site => Assert.Contains("lowsec", site.Bands));

        // the ore of low security begins below 0.45, and the safest systems have none; without the wave runtime no site has rooms
        Assert.Contains(Draw(0.47, null), slot => slot.Pool == "ore" && slot.Candidates.All(site => site.Bands.Contains("highsec")));
        Assert.DoesNotContain(Draw(0.9, null), slot => slot.Pool == "ore");
        Assert.DoesNotContain(Draw(0.3, "angels", rooms: false).SelectMany(slot => slot.Candidates), site => site.Gated);

        // a drone region: five anomalies of drones and none of pirates
        var drones = Draw(-0.5, "rogue_drones");
        Assert.DoesNotContain(drones, slot => slot.Pool == "combat");
        Assert.Equal(5, drones.Count(slot => slot.Pool == "drones" && slot.Candidates.Count > 0));

        // the gas of a region is that of its list; a listed gas that is only there is nowhere else
        var moth = templates.All.Single(site => site.Name == "Moth Nebula");
        Assert.Contains(moth, Gas(Draw(-0.5, "guristas", region: 10_000_045)));
        Assert.DoesNotContain(moth, Gas(Draw(-0.5, "guristas", region: 10_000_002)));
        Assert.Empty(Gas(Draw(-0.5, null, region: 10_000_070)));

        IReadOnlyList<SiteTemplate> Gas(IReadOnlyList<SiteSlot> slots) => slots.Single(slot => slot.Pool == "gas").Candidates;
        IReadOnlyList<SiteSlot> Draw(double security, string? pirates, int region = 1, bool rooms = true) =>
            [.. new SiteDraw(templates, new SolarSystemInfo(30_000_001, "Test", 1, region, security),
                security >= 0.45 ? "highsec" : security > 0 ? "lowsec" : "nullsec", pirates, rooms).Slots(0)];
    }

    [Fact]
    public async Task Shattered_ice_uses_the_catalog_deposits_and_the_live_scanner_target_in_both_agency_reads()
    {
        var systems = JSpaceSystems.Load();
        var shattered = systems.Where(system => SiteTemplates.HasShatteredIce(system.Id)).ToArray();
        Assert.Equal(100, shattered.Length);
        Assert.Contains(shattered, system => system.WormholeClass == 13);
        Assert.Contains(shattered, system => system.WormholeClass == 1);
        Assert.DoesNotContain(shattered, system => system.StaticsSource != "wiki-shattered");
        Assert.False(SiteTemplates.HasShatteredIce(30_000_142));

        var templates = SiteTemplates.Load().WithShatteredIce(Eve.Dungeons.DungeonCatalog.LoadEmbedded(), null);
        var field = Assert.IsType<SiteTemplate>(templates.ById(SiteTemplates.ShatteredIceId));
        Assert.True(field.IsAnomaly);
        Assert.Equal(28, field.ArchetypeId);
        Assert.Equal(206, field.Rocks!.Count);
        Assert.Equal(8, field.Rocks.Select(rock => rock.TypeId).Distinct().Count());
        Assert.All(field.Rocks, rock => Assert.True(rock.Quantity > 0 && rock.Offset.Length == 3));
        Assert.Equal(field.Rocks.Count, Assert.Single(CosmicSiteDirector.Definition(field).Objectives).Target);

        var systemId = shattered[0].Id;
        var siteId = CosmicSiteDirector.SiteIdOf(systemId, WormholeSites.MaxSignatures);
        var code = SiteSeed.Code("field");
        var data = System.Text.Json.JsonSerializer.Serialize(new
        {
            siteID = siteId, targetID = code, dungeonID = field.DungeonId, archetypeID = field.ArchetypeId,
            family = field.Family, position = new[] { 10, 20, 30 },
        });
        var active = new ContentInstance(123, "anomaly", field.DefinitionId, systemId, "active", data, 1, 100, null, null);
        long now = 10;
        var model = new Eve.Host.PersistenceDungeonReadModel(
            (_, _) => Task.FromResult<IReadOnlyList<Eve.Sde.SdeRow>>([]),
            (kind, _) => Task.FromResult<IReadOnlyList<ContentInstance>>(kind == "anomaly" ? [active] : []),
            (_, _) => Task.FromResult(new System.Text.Json.Nodes.JsonObject()), () => now);
        var cache = new Eve.Services.Core.DungeonInstanceCacheMgrService(model.ReadCacheSnapshotAsync, () => now);
        async Task<PyDict> Read(string method) => Assert.IsType<PyDict>(
            await cache.CallAsync(new ServiceCall { Session = new ClientSession(), Method = method, Args = [] }));

        var count = Assert.Single((await Read("GetIceBeltsCount")).Entries);
        Assert.Equal(new PyInt(systemId), count.Key);
        Assert.Equal(new PyInt(1), count.Value);
        var rows = Assert.Single((await Read("GetIceBeltInstances")).Entries);
        Assert.Equal(count.Key, rows.Key);
        var row = Assert.IsType<PyObject>(Assert.Single(Assert.IsType<PyList>(rows.Value).Items));
        var fields = Assert.IsType<PyDict>(row.Args).Entries.ToDictionary(pair => Assert.IsType<PyStr>(pair.Key).Value, pair => pair.Value);
        Assert.Equal(Py.Number(siteId), fields["siteID"]);
        Assert.Equal(new PyStr(code), fields["targetID"]);
        Assert.Equal(new PyInt(field.DungeonId), fields["dungeonID"]);
        now = 100;
        Assert.Empty((await Read("GetIceBeltsCount")).Entries);
        Assert.Empty((await Read("GetIceBeltInstances")).Entries);
    }

    [Fact]
    public void Ghost_and_booster_sites_come_to_a_few_systems_and_to_others_with_the_next_window()
    {
        var templates = SiteTemplates.Load();
        IReadOnlyList<string> Windows(long now, string pool) => [.. Enumerable.Range(30_000_001, 3000).SelectMany(id =>
            new SiteDraw(templates, new SolarSystemInfo(id, "Test", 1, 1, 0.3), "lowsec", "angels", true).Slots(now)).Where(slot => slot.Pool == pool).Select(slot => slot.Window!)];
        Assert.InRange(Windows(0, "ghost").Count, 80, 160);
        Assert.InRange(Windows(0, "booster").Count, 105, 195);
        Assert.Empty(Windows(0, "ghost").Intersect(Windows((long)SiteDraw.ChanceWindow.TotalMilliseconds, "ghost")));
    }

    [Theory]
    [InlineData(1, 42)]
    [InlineData(3, 42)]
    [InlineData(4, 72)]
    [InlineData(5, 104)]
    public void A_signature_needs_the_probe_strength_of_its_level(int level, double strength) =>
        Assert.Equal(strength, ProbeScanMath.SignatureStrength(level));
}

public sealed class SignatureScanResultTests
{
    [Theory]
    [InlineData(1, 1.0)]
    [InlineData(3, 1.0)]
    [InlineData(4, 42.0 / 72.0)]
    [InlineData(5, 42.0 / 104.0)]
    public void A_probe_of_strength_42_covers_a_signature_of_each_level_by_its_strength_over_the_level(int level, double expected) =>
        Assert.Equal(expected, ProbeScanMath.Coverage(0, 1e6, 42, ProbeScanMath.SignatureStrength(level)), 9);

    [Fact]
    public void A_weaker_probe_finds_a_signature_in_part_and_a_probe_that_does_not_reach_it_leaves_it_alone()
    {
        var signature = new ScanTargetSite(77, 19728, 502, 3, [0, 0, 0], 42, true, Code: "ABC-123");

        var partial = ProbeScanEngine.Compute([new ScanProbe(1, [0, 0, 0], 1e9, 21, 1e7, false)], [signature], new Random(7));
        Assert.Empty(partial.AbsentTargets);
        var row = Assert.Single(partial.Results);
        Assert.False(row.Perfect);
        Assert.InRange(row.Certainty, 0, 0.249);
        Assert.Equal("ABC-123", row.Key);

        var none = ProbeScanEngine.Compute([new ScanProbe(1, [5e9, 0, 0], 1e6, 42, 1e4, false)], [signature], new Random(7));
        Assert.Empty(none.Results);
        Assert.Empty(none.AbsentTargets);
    }
}

/// <summary>A warp to a scan result: a cosmic site is named by its code (any case), a ship or other target by its number, and only in the system it was scanned in.</summary>
public sealed class ScanResultWarpTests
{
    private const int System = 30_000_001;
    private static readonly double[] SitePlace = [1.0e9, 2.0e9, 3.0e9];

    [Fact]
    public async Task A_ship_bookmark_uses_only_the_callers_perfect_scan_position()
    {
        using var space = new SpaceSessions(new FakeSim(), null!, null!, null!, null!, () => 0);
        var saved = new List<ScanBookmarkTarget>();
        var service = new BeyonceService(space, () => 0)
        {
            ScanSites = NoCosmicSites.Instance,
            SaveBookmarkScanResult = (_, target, _, _, _, _, _) =>
            {
                saved.Add(target);
                return ValueTask.FromResult<PyValue>(new PyLong(123));
            },
        };
        var session = new ClientSession { CharacterId = 1 };
        session.Set("solarsystemid", new PyInt(System));
        var call = new ServiceCall { Method = "BookmarkScanResult", Session = session,
            Args = [new PyInt(System), new PyWString("Ship"), new PyStr(""), new PyLong(55), new PyInt(1), new PyInt(0)] };
        var ship = new ScanResultRow(55, 4, 6, 606, 0, 55, 1, SitePlace, 0, true);
        space.WarpAuthority.Record(new ClientSession { CharacterId = 2 }, System, [ship]);
        space.WarpAuthority.Record(session, System, [ship with { Perfect = false, Certainty = 0.5 }]);
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.BookmarkScanResult(call).AsTask());
        Assert.Equal("BookmarkNotAvailable", error.Error.UserErrorMessage);
        Assert.Empty(saved);

        space.WarpAuthority.Record(session, System, [ship]);
        Assert.Equal(new PyLong(123), await service.BookmarkScanResult(call));
        Assert.Equal(new ScanBookmarkTarget(System, SitePlace[0], SitePlace[1], SitePlace[2]), Assert.Single(saved));
    }

    [Fact]
    public void A_site_is_warped_to_by_its_code_in_any_case_and_only_in_the_system_it_was_scanned_in()
    {
        var authority = new ProbeScanWarpAuthority();
        var session = new ClientSession();
        var site = new ScanResultRow(9001, 3, 502, 19728, 0, 0, 1.0, SitePlace, 0, true, Code: "ABC-123");
        authority.Record(session, System, [site]);

        Assert.Equal(SitePlace, authority.Resolve(session, System, "abc-123"));
        Assert.Equal(SitePlace, authority.Resolve(session, System, " ABC-123 "));
        Assert.Null(authority.Resolve(session, System, "ABC-124"));
        Assert.Null(authority.Resolve(session, System + 1, "ABC-123"));
    }

    [Fact]
    public void A_ship_result_is_still_warped_to_by_its_number_and_a_result_below_100_percent_is_not()
    {
        var authority = new ProbeScanWarpAuthority();
        var session = new ClientSession();
        var ship = new ScanResultRow(55, 1, 6, 606, 0, 55, 1.0, SitePlace, 0, true);
        var partial = new ScanResultRow(56, 3, 502, 19728, 0, 0, 0.6, SitePlace, 4_000, false, Code: "DEF-456");
        authority.Record(session, System, [ship, partial]);

        Assert.Equal(SitePlace, authority.Resolve(session, System, 55L));
        Assert.Null(authority.Resolve(session, System, "DEF-456"));
    }
}

/// <summary>The director and the probe source over PostgreSQL (the content runtime, the scheduler and the bus of their own schemas).</summary>
public sealed class CosmicSiteDirectorTests
{
    private const int NullSystem = 30_000_001;

    [PgFact]
    public async Task Published_sites_are_scannable_across_restart_and_expire_without_replacement()
    {
        await using var rig = await SiteRig.CreateAsync();
        var director = rig.Director;
        var template = director.Templates.All.First(t => !t.IsAnomaly && !t.Gated && t.DungeonId > 0 && t.NpcCount > 0);
        var expiry = director.Now + 60_000;
        Assert.Null(await director.PublishAsync(NullSystem, template.DungeonId, "Event", director.Now));
        Assert.Null(await director.PublishAsync(NullSystem, -1, "Event", expiry));
        Assert.Equal(SiteRig.Anchors[0], await director.AnchorAsync(NullSystem, SiteRig.Anchors[0].Id, default));
        Assert.Null(await director.AnchorAsync(NullSystem, -1, default));
        var sites = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => director.PublishAsync(NullSystem, template.DungeonId, $"Event {i}", expiry)));
        Assert.NotEqual(sites[0]!.Slot, sites[1]!.Slot);
        Assert.NotEqual(sites[0]!.Code, sites[1]!.Code);
        await rig.RestartAsync();
        var scanner = new ContentCosmicSites(rig.Director);
        var targets = await scanner.SitesInAsync(NullSystem);
        var active = await rig.Director.ActiveAsync(NullSystem);
        foreach (var site in sites.OfType<SiteRecord>())
        {
            var restored = Assert.Single(active, s => s.InstanceId == site.InstanceId);
            Assert.Equal(site.Name, restored.Name);
            Assert.Equal(expiry, restored.ExpiresMs);
            Assert.Contains(targets, t => t.Code == site.Code && t.DungeonId == template.DungeonId);
        }
        rig.Advance(TimeSpan.FromMinutes(2));
        await rig.RunDueAndDeliverAsync();
        Assert.DoesNotContain(await rig.Director.ActiveAsync(NullSystem), s => s.Name is not null);
        Assert.DoesNotContain(await scanner.SitesInAsync(NullSystem), t => sites.Any(s => s!.Code == t.Code));
    }

    [PgFact]
    public async Task The_first_pilot_gets_the_smuggler_containers_even_when_the_site_was_saved_without_them()
    {
        await using var rig = await SiteRig.CreateAsync();
        await using var containers = await SiteContainerRig.CreateAsync();
        var template = Assert.Single(SiteTemplates.Load().All, candidate => candidate.DungeonId == 9395) with { Pool = "data" };
        var occupied = false;
        var director = new CosmicSiteDirector(rig.Source, rig.Content, rig.Scheduler, new SiteTemplates([template]),
            new FixedAnchors(), rig.Systems, occupied: _ => occupied);
        var scanner = new ContentCosmicSites(director);
        Assert.Empty(await scanner.SitesInAsync(NullSystem));

        occupied = true;
        await rig.FillAsync(NullSystem, director);
        var saved = Assert.Single(await director.ActiveAsync(NullSystem), site => site.TemplateId == template.Id);
        director.Containers = containers.Store;
        director.ContainerType = (name, relic) => name == "Smuggler Dead Drop" && !relic ? (63_871, 306) : null;
        long itemId = 10_000;
        director.NewContainerAsync = (_, _, _, _) => Task.FromResult(++itemId);

        var signature = Assert.Single(await scanner.SitesInAsync(NullSystem), site => site.Code == saved.Code);
        Assert.Equal(saved.InstanceId, signature.TargetId);
        var placed = await containers.Store.InSystemAsync(NullSystem, siteId: saved.InstanceId);
        Assert.Equal(3, placed.Count);
        Assert.All(placed, row => Assert.Equal((63_871, 306, saved.ExpiresMs!.Value), (row.TypeId, row.GroupId, row.ExpiresAtMs)));
        await director.EnsureAsync(NullSystem);
        Assert.Equal(placed.Select(row => row.ContainerId),
            (await containers.Store.InSystemAsync(NullSystem, siteId: saved.InstanceId)).Select(row => row.ContainerId));
    }

    [PgFact]
    public async Task A_system_gets_one_site_per_slot_once_and_a_second_fill_adds_none_and_a_restart_keeps_them()
    {
        await using var rig = await SiteRig.CreateAsync();
        await rig.FillAsync(NullSystem);
        var first = await rig.Director.ActiveAsync(NullSystem);

        Assert.Equal(rig.ExpectedSlots(NullSystem), first.Select(site => site.Slot).OrderBy(slot => slot).ToArray());
        Assert.All(first, site => Assert.True(Regex.IsMatch(site.Code, "^[A-Z]{3}-[0-9]{3}$"), site.Code));
        Assert.Equal(first.Count, first.Select(site => site.Code).Distinct().Count());
        Assert.All(first, site => Assert.True(SiteRig.NearAnAnchor(site.Position), "a site lies beyond 4 AU of its anchor"));

        await rig.FillAsync(NullSystem);
        var ids = first.Select(site => site.InstanceId).OrderBy(id => id).ToArray();
        Assert.Equal(ids, (await rig.Director.ActiveAsync(NullSystem)).Select(site => site.InstanceId).OrderBy(id => id).ToArray());

        var restarted = rig.NewDirector();
        Assert.Equal(ids, (await restarted.ActiveAsync(NullSystem)).Select(site => site.InstanceId).OrderBy(id => id).ToArray());

        var anomaly = first.Single(site => site.Slot == 0);
        var siteId = CosmicSiteDirector.SiteIdOf(NullSystem, anomaly.Slot);
        Assert.Equal(new WarpCoordinates(NullSystem, anomaly.Position[0], anomaly.Position[1], anomaly.Position[2]),
            await restarted.ResolveAnomalyWarpAsync(NullSystem, siteId, null));
        Assert.Null(await restarted.ResolveAnomalyWarpAsync(NullSystem + 1, siteId, null));
        var signature = first.First(site => !site.IsAnomaly);
        Assert.Null(await restarted.ResolveAnomalyWarpAsync(NullSystem, CosmicSiteDirector.SiteIdOf(NullSystem, signature.Slot), null));
        Assert.Null(await restarted.ResolveAnomalyWarpAsync(NullSystem, 0, signature.Code));
    }

    [PgFact]
    public async Task An_expired_site_is_replaced_at_once_in_its_slot_and_its_replacement_is_elsewhere()
    {
        await using var rig = await SiteRig.CreateAsync();
        await rig.FillAsync(NullSystem);
        var before = await rig.Director.ActiveAsync(NullSystem);

        rig.Advance(CosmicSiteDirector.Lifetime + TimeSpan.FromMinutes(1));
        await rig.RunDueAndDeliverAsync();

        var after = await rig.Director.ActiveAsync(NullSystem);
        Assert.Equal(rig.ExpectedSlots(NullSystem), after.Select(site => site.Slot).OrderBy(slot => slot).ToArray());
        Assert.Empty(after.Select(site => site.InstanceId).Intersect(before.Select(site => site.InstanceId)));
        Assert.Equal(after.Count, after.Select(site => site.Code).Distinct().Count());
        Assert.Empty(after.Select(site => site.Code).Intersect(before.Select(site => site.Code)));
    }

    [PgFact]
    public async Task A_burst_of_expired_sites_across_thirty_two_systems_finishes_within_twenty_seconds()
    {
        const int systemCount = 32;
        await using var rig = await SiteRig.CreateAsync();
        var systems = Enumerable.Range(0, systemCount).Select(index => 30_100_001 + index).ToArray();
        foreach (var systemId in systems)
            await rig.FillAsync(systemId);

        rig.Advance(CosmicSiteDirector.Lifetime + TimeSpan.FromMinutes(1));
        var timer = global::System.Diagnostics.Stopwatch.StartNew();
        await rig.RunDueAndDeliverAsync();
        timer.Stop();

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), $"the site expiries across 32 systems took {timer.Elapsed}");
        foreach (var systemId in systems)
            Assert.Equal(rig.ExpectedSlots(systemId).Length, (await rig.Director.ActiveAsync(systemId)).Count);
    }

    [PgFact]
    public async Task A_system_nobody_is_in_gets_no_site_and_the_first_pilot_brings_them()
    {
        await using var rig = await SiteRig.CreateAsync();
        var occupied = false;
        var director = rig.NewDirector(_ => occupied);
        await director.EnsureAsync(NullSystem);
        Assert.Empty(await director.ActiveAsync(NullSystem));

        occupied = true;
        await director.EnsureAsync(NullSystem);
        Assert.Equal(rig.ExpectedSlots(NullSystem).Length, (await director.ActiveAsync(NullSystem)).Count);
    }

    [PgFact]
    public async Task The_director_keeps_the_sites_of_a_running_array_and_places_a_detectors_signature_once_a_day()
    {
        const int minorArray = 82499, detector = 87953;
        await using var rig = await SiteRig.CreateAsync();
        int[] running = [];
        SovDetector[] detectors = [];
        var director = rig.NewDirector();
        director.Sovereignty = new SovUpgradeSource(_ => running, () => detectors, _ => [NullSystem], _ => "serpentis");
        await rig.FillAsync(NullSystem, director);
        Assert.Equal(rig.ExpectedSlots(NullSystem).Length, (await director.ActiveAsync(NullSystem)).Count);

        running = [minorArray];
        detectors = [new(NullSystem + 1, detector)];
        await rig.FillAsync(NullSystem, director);
        await rig.FillAsync(NullSystem, director);
        var sites = await director.ActiveAsync(NullSystem);
        var security = rig.Systems.Get(NullSystem)!.Security;
        Assert.Equal(new SovUpgradeSites(director.Templates).ThreatDetection(running, NullSystem, security, "serpentis").Select(site => site.Slot),
            sites.Where(site => site.Slot is >= SovUpgradeSites.MinorSlots and < SovUpgradeSites.DetectorSlots).Select(site => site.Slot).Order());
        Assert.Equal([300, 301], sites.Where(site => site.Slot >= SovUpgradeSites.DetectorSlots).Select(site => site.Slot).Order());
        Assert.Equal(sites.Count, sites.Select(site => site.Code).Distinct().Count());
        Assert.All(sites.Where(site => site.Slot is >= 100 and < 300), site => Assert.StartsWith("Serpentis ", director.Templates.ById(site.TemplateId)!.Name, StringComparison.Ordinal));

        // a prospecting array: its deposit with the rocks in space, and the Mercoxit; the one by chance is rolled for once in a window
        var placed = new List<string>();
        director.PlaceResources = (_, _, _, _, template, _) =>
        {
            if (template.Pool is null)
                placed.Add(template.Name);
            return Task.CompletedTask;
        };
        running = [87708];
        for (var window = 0; window < 12; window++)
        {
            await rig.FillAsync(NullSystem, director);
            await rig.FillAsync(NullSystem, director);
            rig.Advance(TimeSpan.FromMinutes(240));
        }
        Assert.Equal("Large Hezorime Deposit", placed[0]);
        Assert.Equal("Enormous Mercoxit Deposit", placed[1]);
        Assert.Contains("Large Mercoxit Deposit", placed);
        Assert.InRange(placed.Count(name => name == "Large Mercoxit Deposit"), 1, 12);
        Assert.DoesNotContain(await director.ActiveAsync(NullSystem), site => site.Slot is >= SovUpgradeSites.MinorSlots and < SovUpgradeSites.MajorSlots);
    }

    [PgFact]
    public async Task Shattered_ice_returns_six_hours_after_the_last_deposit_even_across_restart()
    {
        var system = JSpaceSystems.Load().First(system => system.WormholeClass == 13);
        var templates = SiteTemplates.Load().WithShatteredIce(Eve.Dungeons.DungeonCatalog.LoadEmbedded(), null);
        await using var rig = await SiteRig.CreateAsync(templates, system);
        await using var space = await Rig.CreateAsync();
        void ConnectResources()
        {
            rig.Director.PlaceResources = (connection, transaction, id, site, template, origin) =>
                template.Id == SiteTemplates.ShatteredIceId
                    ? space.Containers.StoreIceFieldAsync(connection, transaction, id, site, template, origin)
                    : Task.CompletedTask;
            rig.Director.RemoveResources = space.Containers.RemoveSiteResourcesAsync;
        }
        ConnectResources();
        async Task<SiteRecord[]> Fields() => (await rig.Director.ActiveAsync(system.Id))
            .Where(site => site.TemplateId == SiteTemplates.ShatteredIceId).ToArray();
        await rig.FillAsync(system.Id);
        await rig.FillAsync(system.Id);
        var field = Assert.Single(await Fields());
        Assert.True(field.IsAnomaly);
        var rocks = templates.ById(field.TemplateId)!.Rocks!;
        var placed = (await space.SpaceItems.InSystemAsync(system.Id)).Where(item => item.LauncherId == field.InstanceId).ToArray();
        Assert.Equal(rocks.Count, placed.Length);
        await space.Containers.RestoreSiteResourcesAsync(system.Id, [field.InstanceId]);
        Assert.Equal(rocks.Count, space.Sim.Heard.OfType<Eve.Space.SimPlaceAsteroid>().Count());
        Task Mine(long launcherId, long asteroidId, long remaining) => rig.Bus.PublishAsync(Eve.Ships.OreMinedEvent.Topic,
            new { solarSystemId = system.Id, launcherId, asteroidId, asteroidRemaining = remaining, yieldKind = "ice" });
        await Mine(field.InstanceId + 1, placed[0].ItemId, 0);
        await Mine(field.InstanceId, placed[0].ItemId, 1);
        foreach (var rock in placed.Skip(1))
            await Mine(field.InstanceId, rock.ItemId, 0);
        await rig.RunDueAndDeliverAsync();
        Assert.Equal(field.InstanceId, Assert.Single(await Fields()).InstanceId);
        await Mine(field.InstanceId, placed[0].ItemId, 0);
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(await Fields());

        Assert.Empty(await space.SpaceItems.InSystemAsync(system.Id));
        await rig.RestartAsync();
        ConnectResources();
        rig.Advance(TimeSpan.FromMinutes(359));
        await rig.FillAsync(system.Id);
        Assert.Empty(await Fields());
        rig.Advance(TimeSpan.FromMinutes(1));
        await rig.RunDueAndDeliverAsync();
        Assert.NotEqual(field.InstanceId, Assert.Single(await Fields()).InstanceId);
    }

    [PgFact]
    public async Task A_wormhole_system_gets_the_sites_of_its_plan_and_its_probe_targets_need_no_strength()
    {
        var system = JSpaceSystems.Load().First(j => j.WormholeClass == 3);
        await using var rig = await SiteRig.CreateAsync();
        var director = rig.NewDirector(_ => true, id => id == system.Id ? 3 : null);
        await rig.FillAsync(system.Id, director);

        // every planned signature is a site: the ores are anomalies (warpable), the combat sites are anomalies, the rest are signatures
        var plan = WormholeSites.Plan(3, drifter: false, (ulong)system.Id);
        var sites = await rig.Director.ActiveAsync(system.Id);
        Assert.Equal(plan.Count, sites.Count);
        for (var index = 0; index < plan.Count; index++)
        {
            var site = sites.Single(candidate => candidate.Slot == index);
            Assert.Equal($"wormhole-{plan[index].DungeonKey}", site.TemplateId);
            Assert.Equal(plan[index].Category is "combat" or "ore", site.IsAnomaly);
        }

        var targets = await new ContentCosmicSites(director).SitesInAsync(system.Id);
        Assert.Equal(plan.Count(signature => signature.Category is not ("combat" or "ore")), targets.Count);
        Assert.All(targets, target => Assert.Equal(WormholeSites.ScanStrength, target.RequiredStrength));
    }

    [PgFact]
    public async Task A_gas_or_ore_site_that_expires_takes_its_resources_out_of_the_world_and_the_others_do_not()
    {
        var system = JSpaceSystems.Load().First(j => j.WormholeClass == 3);
        await using var rig = await SiteRig.CreateAsync();
        var removed = new List<(int System, long Site)>();
        rig.Director.RemoveResources = (_, _, solarSystem, site) =>
        {
            removed.Add((solarSystem, site));
            return Task.CompletedTask;
        };
        await rig.FillAsync(system.Id, rig.NewDirector(_ => true, id => id == system.Id ? 3 : null));
        var before = await rig.Director.ActiveAsync(system.Id);
        var withResources = before.Where(site => rig.Director.Templates.ById(site.TemplateId)!.HasResources).Select(site => site.InstanceId).ToHashSet();
        Assert.NotEmpty(withResources);
        Assert.True(withResources.Count < before.Count, "the combat, data and relic sites have no resources");

        rig.Advance(CosmicSiteDirector.Lifetime + TimeSpan.FromMinutes(1));
        await rig.RunDueAndDeliverAsync();

        Assert.Equal(withResources.Count, removed.Count);
        Assert.Equal(withResources.OrderBy(id => id), removed.Select(entry => entry.Site).OrderBy(id => id));
        Assert.All(removed, entry => Assert.Equal(system.Id, entry.System));
    }

    [PgFact]
    public async Task The_probe_source_lists_each_signature_of_the_system_by_its_code_with_the_strength_of_its_level()
    {
        await using var rig = await SiteRig.CreateAsync();
        var targets = await new ContentCosmicSites(rig.Director).SitesInAsync(NullSystem);
        var signatures = (await rig.Director.ActiveAsync(NullSystem)).Where(site => !site.IsAnomaly).Select(site => site.Code).OrderBy(code => code).ToArray();

                Assert.Equal(signatures, targets.Select(target => target.Code!).OrderBy(code => code).ToArray());
        Assert.All(targets, target =>
        {
            Assert.True(target.IsSignature);
            Assert.Contains(target.RequiredStrength, new double[] { 42, 72, 104 });
        });
    }

    [PgFact]
    public async Task A_site_cleared_by_its_npcs_is_replaced_at_once_elsewhere_and_a_restart_keeps_the_progress()
    {
        await using var rig = await SiteRig.CreateAsync();
        await rig.FillAsync(NullSystem);
        var before = await rig.Director.ActiveAsync(NullSystem);
        var anomaly = before.Single(site => site.Slot == 0);
        var template = rig.Director.Templates.ById(anomaly.TemplateId)!;
        var half = template.NpcCount / 2;

        await rig.KillAsync(anomaly.InstanceId, NullSystem, half);
        await rig.RestartAsync();
        await rig.KillAsync(anomaly.InstanceId, NullSystem, template.NpcCount - half);
        for (var i = 0; i < template.ContainerCount; i++)
        {
            await rig.Bus.PublishAsync(CosmicSiteDirector.ContainerClearedTopic, new { site = anomaly.InstanceId, solarSystemId = NullSystem });
        }
        await rig.RunDueAndDeliverAsync();

        var after = await rig.Director.ActiveAsync(NullSystem);
        Assert.DoesNotContain(after, site => site.InstanceId == anomaly.InstanceId);
        Assert.Equal(rig.ExpectedSlots(NullSystem), after.Select(site => site.Slot).OrderBy(slot => slot).ToArray());
        var replacement = after.Single(site => site.Slot == 0);
        Assert.NotEqual(anomaly.Code, replacement.Code);
        Assert.Equal(after.Count, after.Select(site => site.Code).Distinct().Count());
    }

    /// <summary>The site of the system test: a null-sec system with an anchor pair (the director takes the anchors from the static data, here from a fixture).</summary>
    private sealed class FixedAnchors : ISiteAnchors
    {
        public Task<IReadOnlyList<SiteAnchor>> OfAsync(int solarSystemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SiteAnchor>>(SiteRig.Anchors);
    }

    /// <summary>A content runtime, scheduler and bus over their own schemas, with the director attached and a clock the test moves.</summary>
    private sealed class SiteRig : IAsyncDisposable
    {
        public static readonly SiteAnchor[] Anchors = [new SiteAnchor(40_000_001, [0, 0, 0]), new SiteAnchor(40_000_002, [5.0e11, 0, 0])];

        private long _now = 1_700_000_000_000;

        private readonly SiteTemplates? _templates;
        private readonly JSpaceSystem? _wormhole;

        private SiteRig(NpgsqlDataSource source, string[] schemas, SiteTemplates? templates, JSpaceSystem? wormhole)
        {
            _templates = templates;
            _wormhole = wormhole;
            Source = source;
            _schemas = schemas;
            Scheduler = new DurableScheduler(source, () => _now, null, schemas[0]);
            Bus = new EventBus(source, Scheduler, null, schemas[1]);
            Content = new ContentRuntime(source, Scheduler, Bus, schemas[2]);
            Systems = new SolarSystemCatalog(
            [
                new SolarSystemInfo(NullSystem, "Test Null", 1, 1, -0.5),
                .. Enumerable.Range(0, 32).Select(index =>
                    new SolarSystemInfo(30_100_001 + index, $"Stress {index}", 1, 1, -0.5)),
            ]);
            Director = NewDirector();
        }

        private readonly string[] _schemas;

        public NpgsqlDataSource Source { get; }
        public DurableScheduler Scheduler { get; private set; }
        public EventBus Bus { get; private set; }
        public ContentRuntime Content { get; private set; }
        public SolarSystemCatalog Systems { get; }
        public CosmicSiteDirector Director { get; private set; }

        public static async Task<SiteRig> CreateAsync(SiteTemplates? templates = null, JSpaceSystem? wormhole = null)
        {
            var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
            var id = Guid.NewGuid().ToString("N")[..12];
            string[] schemas = ["sit_sch_" + id, "sit_evt_" + id, "sit_cnt_" + id];
            await DurableScheduler.MigrateAsync(source, schemas[0]);
            await EventBus.MigrateAsync(source, schemas[1]);
            await ContentRuntime.MigrateAsync(source, schemas[2]);
            var rig = new SiteRig(source, schemas, templates, wormhole);
            rig.Director.Attach(rig.Content, rig.Bus);
            await rig.Content.AttachAsync();
            await rig.Bus.PumpAsync();
            return rig;
        }

        /// <summary>A director over the same stores (what a restarted host makes).</summary>
        public CosmicSiteDirector NewDirector(Func<int, bool>? occupied = null, Func<int, int?>? wormholeClassOf = null) =>
            new(Source, Content, Scheduler, _templates ?? SiteTemplates.Load(), new FixedAnchors(), Systems, occupied: occupied,
                wormholeClassOf: wormholeClassOf ?? (id => _wormhole?.Id == id ? _wormhole.WormholeClass : null));

        /// <summary>The slots a system without pirates of its own and without rooms fills now, in order.</summary>
        public int[] ExpectedSlots(int solarSystemId) => [.. new SiteDraw(Director.Templates, Systems.Get(solarSystemId)!, "nullsec", null, false).Slots(_now)
            .Where(slot => slot.Candidates.Count > 0).Select(slot => slot.Index).Order()];

        public void Advance(TimeSpan span) => _now += (long)span.TotalMilliseconds;

        /// <summary>A host restarted over the same schemas: new runtime objects, the same records.</summary>
        public async Task RestartAsync()
        {
            Scheduler = new DurableScheduler(Source, () => _now, null, _schemas[0]);
            Bus = new EventBus(Source, Scheduler, null, _schemas[1]);
            Content = new ContentRuntime(Source, Scheduler, Bus, _schemas[2]);
            Director = NewDirector();
            Director.Attach(Content, Bus);
            await Content.AttachAsync();
            await Bus.PumpAsync();
        }

        /// <summary>A site's NPCs are killed: the kills are announced as the simulation announces them, with the site they belong to.</summary>
        public async Task KillAsync(long site, int solarSystemId, int count)
        {
            for (var i = 0; i < count; i++)
            {
                await Bus.PublishAsync("npc.killed", new { site, solarSystemId, characterId = 1, typeId = 0 });
            }
            await RunDueAndDeliverAsync();
        }

        public async Task FillAsync(int solarSystemId, CosmicSiteDirector? director = null)
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await (director ?? Director).FillAsync(connection, transaction, solarSystemId);
            await transaction.CommitAsync();
        }

        /// <summary>Runs the due jobs (the content's deadlines) and delivers what they publish, until nothing is left.</summary>
        public async Task RunDueAndDeliverAsync()
        {
            for (var round = 0; round < 5; round++)
            {
                var ran = await Scheduler.RunDueAsync();
                for (var i = 0; i < 20 && (await Bus.PumpAsync()).Delivered > 0; i++)
                {
                }
                if (ran == 0)
                {
                    break;
                }
            }
        }

        public static bool NearAnAnchor(double[] position) => Anchors.Any(anchor =>
        {
            var distance = Math.Sqrt(Enumerable.Range(0, 3).Sum(k => Math.Pow(position[k] - anchor.Position[k], 2)));
            return distance >= SitePlacement.MinimumAu * ProbeScanMath.AuMeters - 1 && distance <= SitePlacement.MaximumAu * ProbeScanMath.AuMeters + 1;
        });

        public async ValueTask DisposeAsync()
        {
            foreach (var schema in _schemas)
            {
                try
                {
                    await using var drop = Source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                    await drop.ExecuteNonQueryAsync();
                }
                catch (NpgsqlException)
                {
                    // Leaving a scratch schema behind is better than failing the test.
                }
            }
            await Source.DisposeAsync();
        }
    }
}
