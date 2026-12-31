using System.Text.Json;
using Eve.Content;
using Eve.Marshal;
using Eve.Npc;
using Eve.Services;
using Eve.Services.Space.Sites;
using Eve.Sde;
using Eve.Space;
using Eve.Universe;

namespace Eve.Services.Space.Tests;

/// <summary>The NPC waves of the cosmic sites through the host's own NPC path: the spawner, the simulation's kills and the content runtime.</summary>
public sealed class SiteNpcTests
{
    // a wave is spread by the spawner's formation: a base of 5 km, a window of 2 km and 1.25 km for each NPC of the batch, at most 12 km more
    private const double NearMeters = 20_000;

    /// <summary>Every wave query of the site table names an NPC profile or pool that the selector can roll.</summary>
    [Fact]
    public void Every_wave_of_the_site_table_names_an_npc_profile_or_pool()
    {
        var selector = new NpcSelector(NpcAuthority.Load());
        var queries = SiteTemplates.Load().All.SelectMany(template => template.Waves).Select(wave => wave.Query).Distinct().ToArray();
        Assert.NotEmpty(queries);
        Assert.All(queries, query => Assert.NotNull(selector.Select(query).Selection));
        Assert.All(SiteTemplates.Load().All.SelectMany(template => template.Waves.Concat(template.Response)).SelectMany(wave => wave.ProfileCounts ?? []),
            profile => Assert.NotNull(selector.Authority.Profile(profile.ProfileId)));
    }

    [PgTheory]
    [InlineData("item", 0)]
    [InlineData("scan", 30_000)]
    public async Task A_listed_anomaly_is_warpable_without_a_probe_result_or_a_scene_ball(string subject, int range)
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        await host.Director.EnsureAsync(system);
        var site = Assert.Single((await host.Director.ActiveAsync(system)), site => site.Slot == 0);
        using var published = JsonDocument.Parse((await host.Content.GetAsync(site.InstanceId))!.DataJson);
        PyValue target = subject == "item"
            ? new PyLong(published.RootElement.GetProperty("siteID").GetInt64())
            : new PyStr(published.RootElement.GetProperty("targetID").GetString()!);
        rig.Beyonce.AnomalyWarpForSystem = host.Director.ResolveAnomalyWarpAsync;
        var oid = await rig.BindBeyonceAsync(session);
        var before = rig.Sim.Heard.Count;

        var answer = await rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid, [new PyStr(subject), target],
            ("minRange", new PyInt(range)));

        Assert.Equal(PyNone.Instance, answer);
        var warp = Assert.Single(rig.Sim.Heard.Skip(before).OfType<SimCommand>());
        Assert.Equal(SimCommands.WarpToPoint, warp.Code);
        Assert.Equal(new[] { site.Position[0], site.Position[1], site.Position[2], range }, warp.Args.ToArray());
    }

    [PgFact]
    public async Task An_occupied_public_ore_anomaly_rolls_again_without_a_new_warp()
    {
        var config = BeltRatConfig.Reference with { ChanceHighSec = 1, ChanceLowSec = 1, ChanceNullSec = 1, SpecialsEnabled = false };
        var (rig, character, session) = await InSpaceAsync(config);
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var template = host.Templates.All.First(site => site is { IsAnomaly: true, Family: "ore", Gated: false, Waves.Count: 0 });
        var ore = await host.StartSiteAsync(system, template);
        SimSpawn[] Rats() => rig.Sim.Heard.OfType<SimSpawn>().Where(spawn => spawn.Behavior == "belt rat").ToArray();

        rig.Sim.PositionAnswers[character.ShipId] = [ore.Position[0] + config.LandingRadiusMeters + 1, ore.Position[1], ore.Position[2]];
        await rig.Space.CheckOccupiedOreSitesAsync(host.Director, default);
        Assert.Empty(Rats());

        rig.Sim.PositionAnswers[character.ShipId] = ore.Position;
        await rig.Space.CheckOccupiedOreSitesAsync(host.Director, default);
        var first = Rats();
        Assert.NotEmpty(first);
        foreach (var rat in first)
            rig.Sim.Say(new SimDamageableEntityRemoved(system, rat.Ship.ShipId));
        rig.Now += Math.Max(config.RollCooldownMs, config.RespawnCooldownMs);
        await rig.Space.CheckOccupiedOreSitesAsync(host.Director, default);
        Assert.True(Rats().Length > first.Length);
    }

    [PgFact]
    public async Task A_pilot_in_a_system_brings_the_first_wave_of_each_site_to_its_place_once()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        await host.FillAsync(system);
        var sites = await host.Director.ActiveAsync(system);
        var first = sites.Sum(site => FirstWave(host, site));

        await host.Waves.SpawnForSystemAsync(system);
        var spawns = SiteSpawns(rig, sites);
        Assert.Equal(first, spawns.Length);

        await host.Waves.SpawnForSystemAsync(system);
        Assert.Equal(first, SiteSpawns(rig, sites).Length);
    }

    [PgFact]
    public async Task Core_citadel_spawns_its_documented_sleeper_types_and_restores_the_remaining_types_after_a_scene_rebuild()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var site = await host.StartCoreCitadelAsync(system);

        await host.Waves.SpawnForSystemAsync(system);
        var firstWave = SiteSpawns(rig, [site]);
        Assert.Equal([30196, 30197, 30198], firstWave.Select(spawn => spawn.Ship.TypeId).Order().ToArray());

        var keeper = firstWave.Single(spawn => spawn.Ship.TypeId == 30197);
        rig.Sim.Say(Destroyed(keeper, character.ShipId));
        await WaitForAsync(rig, async () =>
            (await host.Content.ObjectivesOfAsync(site.InstanceId)).Single(objective => objective.Index == 0).Progress == 1);
        using (var state = JsonDocument.Parse((await host.Content.GetAsync(site.InstanceId))!.DataJson))
        {
            Assert.Equal(1, state.RootElement.GetProperty("npcTypeKills").GetProperty("30197").GetInt32());
        }

        foreach (var spawn in firstWave.Where(spawn => spawn.Ship.ShipId != keeper.Ship.ShipId))
            rig.Sim.Say(new SimDamageableEntityRemoved(system, spawn.Ship.ShipId));
        var beforeRebuild = SiteSpawns(rig, [site]).Length;
        await host.Waves.SpawnForSystemAsync(system);
        var restored = SiteSpawns(rig, [site]).Skip(beforeRebuild).ToArray();
        Assert.Equal([30196, 30198], restored.Select(spawn => spawn.Ship.TypeId).Order().ToArray());
        Assert.Equal(1, SiteSpawns(rig, [site]).Count(spawn => spawn.Ship.TypeId == 30197));

        foreach (var spawn in restored)
        {
            rig.Sim.Say(Destroyed(spawn, character.ShipId));
        }
        var template = host.Templates.ById(site.TemplateId)!;
        await WaitForAsync(rig, () => Task.FromResult(SiteSpawns(rig, [site]).Length == firstWave.Length + restored.Length + template.Waves[1].Amount));
        var secondWave = SiteSpawns(rig, [site]).Skip(firstWave.Length + restored.Length).ToArray();
        Assert.Equal(8, secondWave.Count(spawn => spawn.Ship.TypeId == 30216));
        Assert.Equal(3, secondWave.Count(spawn => spawn.Ship.TypeId == 30196));
        Assert.Equal(1, secondWave.Count(spawn => spawn.Ship.TypeId == 30198));

        foreach (var spawn in secondWave)
        {
            rig.Sim.Say(Destroyed(spawn, character.ShipId));
        }
        var thirdWaveEnd = firstWave.Length + restored.Length + secondWave.Length + template.Waves[2].Amount;
        await WaitForAsync(rig, () => Task.FromResult(SiteSpawns(rig, [site]).Length == thirdWaveEnd));
        var thirdWave = SiteSpawns(rig, [site]).Skip(firstWave.Length + restored.Length + secondWave.Length).ToArray();
        Assert.Equal(8, thirdWave.Count(spawn => spawn.Ship.TypeId == 30216));
        Assert.Equal(3, thirdWave.Count(spawn => spawn.Ship.TypeId == 30197));
        Assert.Equal(3, thirdWave.Count(spawn => spawn.Ship.TypeId == 30198));

        foreach (var spawn in thirdWave)
        {
            rig.Sim.Say(Destroyed(spawn, character.ShipId));
        }
        var fourthWaveEnd = thirdWaveEnd + template.Waves[3].Amount;
        await WaitForAsync(rig, () => Task.FromResult(SiteSpawns(rig, [site]).Length == fourthWaveEnd));
        var fourthWave = SiteSpawns(rig, [site]).Skip(thirdWaveEnd).ToArray();
        Assert.Equal(8, fourthWave.Count(spawn => spawn.Ship.TypeId == 30216));
        Assert.Equal(2, fourthWave.Count(spawn => spawn.Ship.TypeId == 30199));
    }

    [PgTheory]
    [InlineData(true, 37473, false)]
    [InlineData(false, 86498, false)]
    [InlineData(true, 37473, true)]
    [InlineData(false, 86498, true)]
    public async Task A_capital_escalates_a_site_once_and_the_relay_brings_the_drifter_that_fits(
        bool capitalStays, int drifter, bool restoreRelay)
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var site = await host.StartCoreCitadelAsync(system);
        // the test's own ship stands for the capital
        var rules = SiteEscalationRules.Load() with
        {
            ShipGroups = [rig.Statics.Type(rig.Space.ShipTypeIdOf(session)!.Value)!.GroupId],
        };
        var escalations = new SiteEscalations(rig.Source, host.Director, host.Content, rig.Space, rules);
        escalations.Register(rig.Bus!);
        await rig.Bus!.PumpAsync();
        SimSpawn[] Of(int typeId) => [.. rig.Sim.Heard.OfType<SimSpawn>().Where(spawn => spawn.Ship.TypeId == typeId)];

        rig.Sim.PositionAnswers[character.ShipId] = [site.Position[0] + 150_000, site.Position[1], site.Position[2]];
        await escalations.WatchCapitalsAsync();
        Assert.Empty(Of(37472));

        rig.Sim.PositionAnswers[character.ShipId] = [site.Position[0] + 50_000, site.Position[1], site.Position[2]];
        await host.Waves.SpawnForSystemAsync(system);
        await escalations.WatchCapitalsAsync();
        await escalations.WatchCapitalsAsync();
        Assert.Equal(4, Of(37472).Length);
        Assert.All(Of(37472), spawn => Assert.Equal("wormhole avenger", spawn.Behavior));

        // the ships of the escalation do not count for the first wave
        rig.Sim.Say(Destroyed(Of(37472)[0], character.ShipId));
        var waves = host.Templates.ById(site.TemplateId)!.Waves;
        var seen = 0;
        foreach (var amount in waves.Select(wave => wave.Amount))
        {
            SimSpawn[] Sleepers() => [.. SiteSpawns(rig, [site]).Where(spawn => spawn.Ship.TypeId is not (37472 or 41589))];
            await WaitForAsync(rig, () => Task.FromResult(Sleepers().Length == seen + amount));
            Assert.Empty(Of(41589));
            foreach (var spawn in Sleepers().Skip(seen))
                rig.Sim.Say(Destroyed(spawn, character.ShipId));
            seen += amount;
        }
        await WaitForAsync(rig, () => Task.FromResult(Of(41589).Length == 1));

        if (restoreRelay)
        {
            var previous = Assert.Single(Of(41589));
            Assert.Equal(1, await rig.Space.RemoveAsync([previous.Ship.ShipId], default));
            var reopened = new SiteEscalations(rig.Source, host.Director, host.Content, rig.Space, rules);
            await reopened.RestoreRelaysAsync();
            await reopened.RestoreRelaysAsync();
            Assert.Equal(2, Of(41589).Length);
            Assert.NotEqual(previous.Ship.ShipId, Of(41589)[^1].Ship.ShipId);
            escalations = reopened;
        }

        if (!capitalStays)
            rig.Sim.PositionAnswers[character.ShipId] = [site.Position[0] + 150_000, site.Position[1], site.Position[2]];
        rig.Sim.Say(Destroyed(Of(41589)[^1], character.ShipId));
        await WaitForAsync(rig, () => Task.FromResult(Of(drifter).Length == 1));
        Assert.Empty(Of(drifter == 37473 ? 86498 : 37473));
        await escalations.RestoreRelaysAsync();
        Assert.Equal(restoreRelay ? 2 : 1, Of(41589).Length);
        Assert.Equal("wormhole drifter", Assert.Single(Of(drifter)).Behavior);
    }

    [PgFact]
    public async Task Capital_response_restores_only_surviving_ship_ids_after_scene_loss()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var site = await host.StartCoreCitadelAsync(system);
        var rules = SiteEscalationRules.Load() with
        {
            ShipGroups = [rig.Statics.Type(rig.Space.ShipTypeIdOf(session)!.Value)!.GroupId],
        };
        var escalations = new SiteEscalations(rig.Source, host.Director, host.Content, rig.Space, rules);
        escalations.Register(rig.Bus!);
        await rig.Bus!.PumpAsync();
        rig.Sim.PositionAnswers[character.ShipId] = [site.Position[0] + 50_000, site.Position[1], site.Position[2]];
        await escalations.WatchCapitalsAsync();
        var initial = rig.Sim.Heard.OfType<SimSpawn>().Where(spawn => spawn.Ship.TypeId == 37472).ToArray();
        Assert.Equal(4, initial.Length);
        rig.Sim.Say(Destroyed(initial[0], character.ShipId));
        await WaitForAsync(rig, async () =>
        {
            var instance = await host.Content.GetAsync(site.InstanceId);
            using var data = System.Text.Json.JsonDocument.Parse(instance!.DataJson);
            return data.RootElement.GetProperty("capitalGuestIds").GetArrayLength() == 3;
        });
        var survivors = initial.Skip(1).Select(spawn => spawn.Ship.ShipId).Order().ToArray();
        Assert.Equal(3, await rig.Space.RemoveAsync(survivors, default));
        rig.Sim.PositionAnswers[character.ShipId] = [site.Position[0] + 150_000, site.Position[1], site.Position[2]];
        var reopened = new SiteEscalations(rig.Source, host.Director, host.Content, rig.Space, rules);
        var before = rig.Sim.Heard.Count;
        await reopened.WatchCapitalsAsync();
        await reopened.WatchCapitalsAsync();
        var restored = rig.Sim.Heard.Skip(before).OfType<SimSpawn>().Where(spawn => spawn.Ship.TypeId == 37472)
            .Select(spawn => spawn.Ship.ShipId).Order().ToArray();
        Assert.Equal(survivors, restored);
        Assert.DoesNotContain(initial[0].Ship.ShipId, restored);
    }

    [Fact]
    public void Every_site_that_escalates_is_known_and_its_ships_leave_their_loot()
    {
        var rules = SiteEscalationRules.Load();
        var sites = SiteTemplates.Load();
        Assert.Equal(16, rules.CapitalNpcs.Count);
        Assert.All(rules.CapitalNpcs.Keys, id => Assert.NotNull(sites.ById(id)));
        var npcs = NpcAuthority.Load();
        Assert.NotNull(npcs.Profile(rules.RelayProfile));
        Assert.All([rules.CapitalProfile, rules.DrifterProfile, rules.ResponseProfile], id =>
            Assert.Equal(4, npcs.LootTable(npcs.Profile(id)!.LootTableId)!.GuaranteedEntries!.Count));
    }

    [PgFact]
    public async Task A_kill_of_a_site_npc_counts_for_its_wave_and_the_next_wave_is_made_at_the_site()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        await host.FillAsync(system);
        await host.Waves.SpawnForSystemAsync(system);
        var anomaly = (await host.Director.ActiveAsync(system)).Single(site => site.Slot == 0);
        var waves = host.Templates.ById(anomaly.TemplateId)!.Waves;
        var anomalySpawns = rig.Sim.Heard.OfType<SimSpawn>().Where(spawn => Near(spawn.Position, anomaly.Position)).ToArray();
        Assert.Equal(waves[0].Amount, anomalySpawns.Length);

        var announced = new List<JsonElement>();
        rig.Bus!.Subscribe("test.site.kills", ["npc.killed"], (context, _) =>
        {
            announced.Add(context.Event.Json());
            return Task.CompletedTask;
        });
        // a subscriber starts at the bus's horizon when it is first pumped: pump it before the kills, or the kills published before it are never delivered to it
        await rig.Bus.PumpAsync();
        var spawnsBefore = SiteSpawns(rig, await host.Director.ActiveAsync(system)).Length;
        foreach (var spawn in anomalySpawns)
        {
            rig.Sim.Say(Destroyed(spawn, c.ShipId));
        }

        // the kills are announced in the background: wait until the subscriber has every one of them, then the objective they complete
        int AnnouncedKills() => announced.Count(kill => kill.TryGetProperty("site", out var site) && site.GetInt64() == anomaly.InstanceId);
        await WaitForAsync(rig, () => Task.FromResult(AnnouncedKills() == anomalySpawns.Length));
        await WaitForAsync(rig, async () => (await host.Content.ObjectivesOfAsync(anomaly.InstanceId)).Any(objective => objective.Index == 0 && objective.State == "done"));
        var sites = await host.Director.ActiveAsync(system);
        await WaitForAsync(rig, () => Task.FromResult(SiteSpawns(rig, sites).Length == spawnsBefore + (waves.Count > 1 ? waves[1].Amount : 0)));
        var next = SiteSpawns(rig, sites).Skip(spawnsBefore).ToArray();
        Assert.Equal(waves[1].Amount, next.Length);
        Assert.All(next, spawn => Assert.True(Near(spawn.Position, anomaly.Position)));
        Assert.Equal(anomalySpawns.Length, AnnouncedKills());
    }

    [PgFact]
    public async Task A_scene_rebuilt_before_death_settlement_does_not_respawn_the_victim()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var cleanup = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var site = await host.StartCoreCitadelAsync(system);
        await host.Waves.SpawnForSystemAsync(system);
        var first = SiteSpawns(rig, [site]);
        Assert.Equal(3, first.Length);
        var victim = first.Single(spawn => spawn.Ship.TypeId == 30197);
        rig.Sim.Say(Destroyed(victim, character.ShipId));
        await rig.Space.QuiesceAsync();
        foreach (var survivor in first.Where(spawn => spawn != victim))
            rig.Sim.Say(new SimDamageableEntityRemoved(system, survivor.Ship.ShipId));

        await host.Waves.SpawnForSystemAsync(system);
        Assert.Equal(first.Length, SiteSpawns(rig, [site]).Length);
        await WaitForAsync(rig, () => Task.FromResult(SiteSpawns(rig, [site]).Length == first.Length + 2));
        await host.Waves.SpawnForSystemAsync(system);
        Assert.Equal([30196, 30198], SiteSpawns(rig, [site]).Skip(first.Length).Select(spawn => spawn.Ship.TypeId).Order().ToArray());
        Assert.Equal(1, (await host.Content.ObjectivesOfAsync(site.InstanceId)).Single(objective => objective.Index == 0).Progress);
    }

    [PgFact]
    public async Task A_scene_made_again_brings_back_only_the_kills_still_to_come()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        await host.FillAsync(system);
        await host.Waves.SpawnForSystemAsync(system);
        var sites = await host.Director.ActiveAsync(system);
        var anomaly = sites.Single(site => site.Slot == 0);
        var anomalyWave = host.Templates.ById(anomaly.TemplateId)!.Waves[0].Amount;
        var half = anomalyWave / 2;
        var anomalySpawns = rig.Sim.Heard.OfType<SimSpawn>().Where(spawn => Near(spawn.Position, anomaly.Position)).Take(half).ToArray();
        foreach (var spawn in anomalySpawns)
        {
            rig.Sim.Say(Destroyed(spawn, c.ShipId));
        }
        await WaitForAsync(rig, async () => (await host.Content.ObjectivesOfAsync(anomaly.InstanceId)).Any(objective => objective.Index == 0 && objective.Progress == half));

        // Reentry into a retained scene must leave its current wave alone.
        var live = SiteSpawns(rig, sites);
        await host.Waves.SpawnForSystemAsync(system);
        Assert.Equal(live.Length, SiteSpawns(rig, sites).Length);

        foreach (var spawn in live)
            rig.Sim.Say(new SimDamageableEntityRemoved(system, spawn.Ship.ShipId));
        var before = SiteSpawns(rig, sites).Length;
        await host.Waves.SpawnForSystemAsync(system);

        var expected = sites.Sum(site => FirstWave(host, site)) - half;
        var made = SiteSpawns(rig, sites).Skip(before).ToArray();
        Assert.Equal(expected, made.Length);
        Assert.Equal(anomalyWave - half, made.Count(spawn => Near(spawn.Position, anomaly.Position)));
    }

    [PgFact]
    public async Task A_published_wave_leaves_no_ships_or_reservations_after_expiry()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        var host = await SiteHost.CreateAsync(rig);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var template = host.Templates.All.First(t => t.DungeonId > 0 && !t.Gated && t.IsAnomaly && t.NpcCount > 0);
        var site = Assert.IsType<SiteRecord>(await host.Director.PublishAsync(system, template.DungeonId, "Event", rig.Now + 60_000));
        await host.Waves.SpawnForSystemAsync(system);
        var ids = SiteSpawns(rig, [site]).Select(spawn => spawn.Ship.ShipId).Order().ToArray();
        Assert.NotEmpty(ids);
        Assert.Equal(ids, (await rig.Bounties.PlacementsAsync(default)).Select(row => row.Ship).Order().ToArray());
        rig.Now += 61_000;
        await rig.Scheduler.RunDueAsync();
        await WaitForAsync(rig, async () => (await rig.Bounties.PlacementsAsync(default)).Count == 0);
        Assert.All(ids, id => Assert.Contains(rig.Sim.Heard.OfType<SimRemoveSpawnedShip>(), removal => removal.ShipId == id));
    }

    [PgFact]
    public async Task Without_a_pilot_in_the_system_no_wave_is_made()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.UseBusAsync();
        var host = await SiteHost.CreateAsync(rig);
        const int jita = 30000142;
        await host.FillAsync(jita);
        Assert.NotEmpty(await host.Director.ActiveAsync(jita));

        await host.Waves.SpawnForSystemAsync(jita);
        Assert.Empty(SiteSpawns(rig, await host.Director.ActiveAsync(jita)));
    }

    /// <summary>The NPCs of a site's first objective: nothing when the site starts with its containers (a data or relic site may hold no NPCs).</summary>
    private static int FirstWave(SiteHost host, SiteRecord site) =>
        host.Templates.ById(site.TemplateId)!.Waves is { Count: > 0 } waves ? waves[0].Amount : 0;

    /// <summary>The spawns made near one of the sites (the belt mechanism makes its own rats at the belts, which no site is near).</summary>
    private static SimSpawn[] SiteSpawns(Rig rig, IReadOnlyList<SiteRecord> sites) =>
        rig.Sim.Heard.OfType<SimSpawn>().Where(spawn => sites.Any(site => Near(spawn.Position, site.Position))).ToArray();

    private static bool Near(IReadOnlyList<double> position, double[] site) =>
        Math.Sqrt(Enumerable.Range(0, 3).Sum(k => Math.Pow(position[k] - site[k], 2))) <= NearMeters;

    private static SimDestroyed Destroyed(SimSpawn spawn, long killerShip) =>
        new(1UL << 62, spawn.Ship.ShipId, 4_300_000_000_000_001, [0, 0, 0], [1, 0, 0], 47, killerShip);

    private static async Task<(Rig Rig, Eve.Characters.Created Character, ClientSession Session)> InSpaceAsync(BeltRatConfig? beltRats = null)
    {
        var rig = await Rig.CreateAsync(beltRats: beltRats);
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        await rig.UseBusAsync();
        Events.Of(session);
        return (rig, character, session);
    }

    /// <summary>Delivers the bus until the condition holds (the kills are announced in the background).</summary>
    private static async Task WaitForAsync(Rig rig, Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            await rig.Bus!.PumpAsync();
            if (await condition())
            {
                return;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException("the site's NPC wave did not come in time");
    }

    /// <summary>A host's cosmic sites over the rig: the content runtime, the director and the NPC waves on the rig's own bus and scheduler.</summary>
    private sealed class SiteHost
    {
        private SiteHost(Rig rig, CosmicSiteDirector director, ContentRuntime content, SiteNpcs waves, SiteTemplates templates)
        {
            Rig = rig;
            Director = director;
            Content = content;
            Waves = waves;
            Templates = templates;
        }

        public Rig Rig { get; }
        public CosmicSiteDirector Director { get; }
        public ContentRuntime Content { get; }
        public SiteNpcs Waves { get; }
        public SiteTemplates Templates { get; }

        public static async Task<SiteHost> CreateAsync(Rig rig)
        {
            var schema = "site_npc_" + Guid.NewGuid().ToString("N")[..12];
            rig.KeepSchemas(schema);
            await ContentRuntime.MigrateAsync(rig.Source, schema);
            var content = new ContentRuntime(rig.Source, rig.Scheduler, rig.Bus!, schema);
            var templates = SiteTemplates.Load();
            var director = new CosmicSiteDirector(rig.Source, content, rig.Scheduler, templates, new SdeSiteAnchors(new SdeReader(rig.Source)), rig.Systems);
            director.Attach(content, rig.Bus!);
            await content.AttachAsync();
            var waves = new SiteNpcs(director, content, rig.Space);
            waves.Register(rig.Bus!);
            await rig.Bus!.PumpAsync();
            return new SiteHost(rig, director, content, waves, templates);
        }

        public async Task FillAsync(int solarSystemId)
        {
            await using var connection = await Rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Director.FillAsync(connection, transaction, solarSystemId);
            await transaction.CommitAsync();
        }

        public Task<SiteRecord> StartCoreCitadelAsync(int solarSystemId) =>
            StartSiteAsync(solarSystemId, Templates.ById("wormhole-3704")!);

        public async Task<SiteRecord> StartSiteAsync(int solarSystemId, SiteTemplate template)
        {
            await using var connection = await Rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var started = await Content.StartAsync(connection, transaction, template.DefinitionId, solarSystemId, new
            {
                siteID = CosmicSiteDirector.SiteIdOf(solarSystemId, 0),
                solarSystemID = solarSystemId,
                template = template.Id,
                family = template.Family,
                slot = 0,
                targetID = $"test-{template.Id}",
                position = new[] { 12_000d, 24_000d, 36_000d },
                anchorID = 1,
                difficulty = template.Difficulty,
                dungeonID = template.DungeonId,
                entryObjectTypeID = template.EntryObjectTypeId,
            });
            await transaction.CommitAsync();
            return (await Director.ActiveAsync(solarSystemId)).Single(site => site.InstanceId == started.Id);
        }
    }
}
