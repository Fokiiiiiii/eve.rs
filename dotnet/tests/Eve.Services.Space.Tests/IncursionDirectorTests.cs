using Eve.Content;
using Eve.Data;
using Eve.Host;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Dungeons;
using Eve.Dungeons.Incursions;
using Eve.Events;
using Eve.Npc;
using Eve.Scheduler;
using Eve.Services.Space.Incursions;
using Eve.Services.Space.Waves;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using System.Text.Json.Nodes;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The Sansha incursions on the durable runtime (B-L1, B-S1): the capacity of each band, the phases in time, the respawn window, the staging sites as dungeons of the wave
/// runtime, a restart over the same records, and the rows the map and the rewards read. The clock is the test's and the NPCs are the test's fake spawner's.
/// </summary>
public sealed partial class IncursionDirectorTests
{
    [Fact]
    public void Combat_penalties_scale_with_role_and_decay_without_affecting_staging()
    {
        const long hour = 3_600_000;
        Assert.Equal(0.25, IncursionRules.CombatPenalty(IncursionRules.HeadquartersSceneType, 0.5, 0));
        Assert.Equal(0.25, IncursionRules.CombatPenalty(IncursionRules.AssaultSceneType, 0, hour));
        Assert.Equal(0, IncursionRules.CombatPenalty(IncursionRules.StagingSceneType, 0, hour));
        Assert.Equal(0.1 * IncursionRules.DecayPerHour, IncursionRules.CombatPenalty(IncursionRules.VanguardSceneType, 1, hour), 9);
        Assert.Equal(0, IncursionRules.CombatPenalty(IncursionRules.VanguardSceneType, 1, -hour));
    }

    private const long Start = 1_700_000_000_000;
    private static readonly TimeSpan Mobilized = TimeSpan.FromHours(48);
    private static readonly TimeSpan Established = TimeSpan.FromDays(1);
    private static readonly TimeSpan Withdrawing = TimeSpan.FromHours(24);
    private const double CelestialEdge = 10_000_000_000;

    [PgFact]
    public async Task Bounty_penalty_applies_to_systems_inside_the_incursion_at_kill_time()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var reports = await rig.ReadActiveAsync();
        var systems = reports.SelectMany(row => row["incursedSystems"]!.AsArray())
            .Select(system => (int)system!.GetValue<long>()).ToHashSet();
        var affected = systems.First();
        var unaffected = rig.Systems.Systems.First(system => !systems.Contains(system.Id)).Id;
        var end = Start + (long)(Mobilized + Established + Withdrawing).TotalMilliseconds;

        Assert.Equal(1m, await rig.Director.BountyMultiplierAsync(affected, Start - 1, null, CancellationToken.None));
        Assert.Equal(0.5m, await rig.Director.BountyMultiplierAsync(affected, Start, null, CancellationToken.None));
        Assert.Equal(1m, await rig.Director.BountyMultiplierAsync(unaffected, Start, null, CancellationToken.None));
        Assert.All(reports, report =>
        {
            var effects = report["effects"]!.AsArray();
            var effect = Assert.Single(effects, row => row!["name"]!.GetValue<string>() == "effectIcon_tax")!.AsObject();
            Assert.Equal(2, effects.Count(row => row!["isScalable"]!.GetValue<bool>()));
            Assert.Equal(IncursionRules.DecayPerHour, report["decayRate"]!.GetValue<double>());
            Assert.Equal("effectIcon_tax", effect["name"]!.GetValue<string>());
            Assert.Equal("res:/UI/Texture/classes/InfluenceBar/effectTax.png", effect["texturePath"]!.GetValue<string>());
            Assert.Equal("UI/Incursion/HUD/SystemEffectTaxHint", effect["hint"]!.GetValue<string>());
            Assert.False(effect["isScalable"]!.GetValue<bool>());
        });

        rig.Advance(Mobilized + Established + Withdrawing);
        await rig.RunDueAsync();

        Assert.Equal(0.5m, await rig.Director.BountyMultiplierAsync(affected, end - 1, null, CancellationToken.None));
        Assert.Equal(1m, await rig.Director.BountyMultiplierAsync(affected, end, null, CancellationToken.None));
    }

    [PgFact]
    public async Task Each_band_is_filled_to_its_capacity_with_a_staging_incursion_and_its_five_staging_sites()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();

        var rows = await rig.ReadActiveAsync();
        Assert.Equal(5, rows.Count);
        Assert.Equal(1, rows.Count(row => rig.BandOf(row) == IncursionBand.HighSec));
        Assert.Equal(1, rows.Count(row => rig.BandOf(row) == IncursionBand.LowSec));
        Assert.Equal(3, rows.Count(row => rig.BandOf(row) == IncursionBand.NullSec));
        // the constellations of the five incursions are distinct: no two share a system
        var systems = rows.SelectMany(row => row["incursedSystems"]!.AsArray().Select(system => system!.GetValue<long>())).ToList();
        Assert.Equal(systems.Count, systems.Distinct().Count());
        Assert.All(rows, row =>
        {
            Assert.Equal((long)IncursionRules.StateEstablished, row["state"]!.GetValue<long>());
            Assert.Equal(0.0, row["influence"]!.GetValue<double>());
            Assert.Equal(row["taleID"]!.GetValue<long>(), row["rewardGroupID"]!.GetValue<long>());
            var band = rig.BandOf(row);
            Assert.All(row["incursedSystems"]!.AsArray(), system =>
                Assert.Equal(band, IncursionRules.BandOf(rig.Systems.Get((int)system!.GetValue<long>())!.Security)));
        });

        var sites = await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind);
        Assert.Equal(ExpectedSites(rows), sites.Count);
        Assert.All(sites, site => Assert.Equal(DungeonWaveDirector.NoPilotOwner, site.Owner));
        Assert.All(sites, site => Assert.Contains(site.Definition.Replace("dungeon.", ""), AllSiteTemplates().Select(id => id.ToString())));
        var catalog = DungeonCatalog.LoadEmbedded();
        Assert.All(sites, site =>
        {
            var data = site.Data<DungeonInstanceData>()!;
            var dungeon = Assert.IsType<DungeonFound>(catalog.GetDungeon(data.DungeonID)).Dungeon;
            var layout = DungeonRoomLayout.Build(dungeon, data.Origin, rig.Waves.GateRadii);
            Assert.All(layout.Rooms, room => Assert.True(room.Anchor[1] > CelestialEdge));
            Assert.All(layout.Gates, gate => Assert.True(gate.Position[1] - gate.Radius > CelestialEdge));
        });

        Assert.Equal(sites.Count, rig.Spawner.Batches.Count);

        Assert.All(rig.Spawner.Batches, batch => Assert.All(batch.Profiles, profile => Assert.StartsWith("parity_incursion_sansha_", profile)));
    }

    [PgFact]
    public async Task Concurrent_failed_spawn_slots_keep_separate_retries_across_restart()
    {
        await using var rig = await IncursionRig.CreateAsync(isolateNullSystem: true);
        await rig.RunDueAsync();
        Assert.Single(await rig.ReadActiveAsync(), row => rig.BandOf(row) == IncursionBand.NullSec);

        rig.RandomUnit = 0;
        rig.Advance(IncursionDirector.NoConstellationRetry);
        await rig.RestartAsync();
        await rig.RunDueAsync();
        Assert.Equal(2, (await rig.ReadActiveAsync()).Count(row => rig.BandOf(row) == IncursionBand.NullSec));

        rig.RandomUnit = 0.99;
        rig.Advance(IncursionDirector.NoConstellationRetry);
        await rig.RunDueAsync();
        Assert.Equal(3, (await rig.ReadActiveAsync()).Count(row => rig.BandOf(row) == IncursionBand.NullSec));
    }

    [PgFact]
    public async Task Restart_fills_a_slot_whose_retry_was_lost_without_moving_the_remaining_retry()
    {
        await using var rig = await IncursionRig.CreateAsync(isolateNullSystem: true);
        await rig.RunDueAsync();
        var waiting = await rig.Scheduler.ListAsync(IncursionDirector.SpawnJob, "pending");
        Assert.Equal(2, waiting.Count);
        Assert.True(await rig.Scheduler.CancelAsync(IncursionDirector.SpawnJob, waiting[0].Key!));

        rig.RandomUnit = 0;
        await rig.RestartAsync();
        await rig.RunDueAsync();

        Assert.Equal(2, (await rig.ReadActiveAsync()).Count(row => rig.BandOf(row) == IncursionBand.NullSec));
        var retry = Assert.Single(await rig.Scheduler.ListAsync(IncursionDirector.SpawnJob, "pending"));
        Assert.Equal(waiting[1].Id, retry.Id);
        Assert.Equal(waiting[1].RunAtMs, retry.RunAtMs);
    }

    [PgFact]
    public async Task Phases_last_48_hours_then_a_day_then_24_hours_and_the_incursion_is_gone_after_its_withdrawal()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();

        rig.Advance(Established - TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        Assert.All(await rig.ReadActiveAsync(), row => Assert.Equal((long)IncursionRules.StateEstablished, row["state"]!.GetValue<long>()));

        rig.Advance(TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        Assert.All(await rig.ReadActiveAsync(), row => Assert.Equal((long)IncursionRules.StateMobilizing, row["state"]!.GetValue<long>()));

        rig.Advance(Mobilized);
        await rig.RunDueAsync();
        Assert.All(await rig.ReadActiveAsync(), row => Assert.Equal((long)IncursionRules.StateWithdrawing, row["state"]!.GetValue<long>()));

        rig.Advance(Withdrawing - TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        Assert.Equal(5, (await rig.ReadActiveAsync()).Count);

        rig.Advance(TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        await rig.SweepAsync();
        Assert.Empty(await rig.ReadActiveAsync());
        Assert.Empty(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
        // the NPCs of the staging sites were made, and every one is taken out once the sites are ended
        Assert.Equal(rig.Spawner.Batches.Sum(batch => batch.Ships.Count), rig.Spawner.Removed.Count);
        Assert.Equal(rig.Spawner.Removed.Distinct().Count(), rig.Spawner.Removed.Count);
    }

    [PgFact]
    public async Task A_band_respawns_in_the_same_band_12_to_36_hours_after_its_incursion_ended()
    {
        await using var rig = await IncursionRig.CreateAsync(unit: 0.5);
        await rig.RunDueAsync();
        rig.Advance(Mobilized + Established + Withdrawing);
        await rig.RunDueAsync();
        Assert.Empty(await rig.ReadActiveAsync());

        // 0.5 of the window is 24 hours after the end
        rig.Advance(TimeSpan.FromHours(23));
        await rig.RunDueAsync();
        Assert.Empty(await rig.ReadActiveAsync());

        rig.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await rig.RunDueAsync();
        var rows = await rig.ReadActiveAsync();
        Assert.Equal(5, rows.Count);
        Assert.Equal(1, rows.Count(row => rig.BandOf(row) == IncursionBand.HighSec));
        Assert.Equal(3, rows.Count(row => rig.BandOf(row) == IncursionBand.NullSec));
    }

    [PgFact]
    public async Task A_respawn_at_the_shortest_delay_comes_at_12_hours_and_not_before()
    {
        await using var rig = await IncursionRig.CreateAsync(unit: 0.0);
        await rig.RunDueAsync();
        rig.Advance(Mobilized + Established + Withdrawing);
        await rig.RunDueAsync();

        rig.Advance(TimeSpan.FromHours(11) + TimeSpan.FromMinutes(59));
        await rig.RunDueAsync();
        Assert.Empty(await rig.ReadActiveAsync());

        rig.Advance(TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        Assert.Equal(5, (await rig.ReadActiveAsync()).Count);
    }

    [PgFact]
    public async Task A_restart_resumes_the_phases_where_they_were_and_adds_no_incursion()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        rig.Advance(TimeSpan.FromHours(24));
        await rig.RunDueAsync();

        await rig.RestartAsync();
        rig.Advance(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();

        var rows = await rig.ReadActiveAsync();
        Assert.Equal(5, rows.Count);
        Assert.All(rows, row => Assert.Equal((long)IncursionRules.StateMobilizing, row["state"]!.GetValue<long>()));
        Assert.Equal(1, rows.Count(row => rig.BandOf(row) == IncursionBand.HighSec));
        Assert.Equal(3, rows.Count(row => rig.BandOf(row) == IncursionBand.NullSec));
        Assert.Equal(ExpectedSites(rows), await rig.CountSitesAsync());
    }

    [PgFact]
    public async Task A_restart_during_a_respawn_gap_keeps_the_gap_and_the_band_comes_back_when_it_is_due()
    {
        await using var rig = await IncursionRig.CreateAsync(unit: 0.0);
        await rig.RunDueAsync();
        rig.Advance(Mobilized + Established + Withdrawing);
        await rig.RunDueAsync();
        Assert.Empty(await rig.ReadActiveAsync());

        rig.Advance(TimeSpan.FromHours(6));
        await rig.RestartAsync();
        await rig.RunDueAsync();
        Assert.Empty(await rig.ReadActiveAsync());

        rig.Advance(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        Assert.Equal(5, (await rig.ReadActiveAsync()).Count);
    }

    [PgFact]
    public async Task The_map_reports_the_live_incursions_through_the_host_read_model_and_nothing_once_they_are_gone()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var map = MapService(rig);

        var report = Assert.IsType<PyList>(await map.CallAsync(WireCall("GetIncursionGlobalReport")));
        Assert.Equal(5, report.Items.Count);
        Assert.All(report.Items, item =>
        {
            var fields = FieldsOf(item);
            Assert.Equal((long)IncursionRules.StateEstablished, Int(fields["state"]));
            Assert.Equal(Int(fields["taleID"]), Int(fields["rewardGroupID"]));
        });
        var rowset = Assert.IsType<PyObject>(await map.CallAsync(WireCall("GetSystemsInIncursions")));
        var lines = Assert.IsType<PyList>(FieldsOf(rowset)["lines"]).Items;
        var expectedSystems = new List<(long System, long Scene)>();
        foreach (var row in await rig.ReadActiveAsync())
        {
            foreach (var site in await rig.SitesOfAsync(row["taleID"]!.GetValue<long>()))
            {
                expectedSystems.Add((site.System, site.Role switch
                {
                    "headquarters" => 1,
                    "assault" => 2,
                    "vanguard" => 3,
                    "staging" => 4,
                    _ => throw new InvalidOperationException($"Unexpected role {site.Role}"),
                }));
            }
        }
        var reportedSystems = lines.Select(line => Assert.IsType<PyList>(line).Items)
            .Select(fields => (System: Int(fields[0]), Scene: Int(fields[1])));
        Assert.Equal(expectedSystems.Distinct().OrderBy(row => row.System), reportedSystems.OrderBy(row => row.System));

        rig.Advance(IncursionRules.MaximumLifetime + TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        await rig.SweepAsync();
        Assert.Empty(Assert.IsType<PyList>(await map.CallAsync(WireCall("GetIncursionGlobalReport"))).Items);
        Assert.Empty(Assert.IsType<PyList>(FieldsOf(await map.CallAsync(WireCall("GetSystemsInIncursions")))["lines"]).Items);
    }

    /// <summary>Every incursion has its five staging sites, one headquarters, and one site per other system of its constellation (the layout gives each one a role).</summary>
    private static int ExpectedSites(IEnumerable<JsonObject> rows) => rows.Sum(row => row["incursedSystems"]!.AsArray().Count + 4);

    private static IEnumerable<long> AllSiteTemplates() =>
        IncursionRules.StagingDungeonIds.Concat(IncursionRules.VanguardDungeonIds).Concat(IncursionRules.AssaultDungeonIds).Concat(IncursionRules.HeadquartersDungeonIds);

    [PgFact]
    public async Task Completing_a_site_raises_reported_player_influence_once()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var row = (await rig.ReadActiveAsync()).First();
        long tale = row["taleID"]!.GetValue<long>();
        var sites = await rig.SitesOfAsync(tale);
        int total = sites.Count(site => site.Role != "mothership");
        Assert.Equal(ExpectedSites([row]), total);

        var staging = sites.First(site => site.Role == "staging").Instance;
        await rig.CompleteAsync(staging);
        await rig.CompleteAsync(staging);
        var after = (await rig.ReadActiveAsync()).Single(r => r["taleID"]!.GetValue<long>() == tale);
        Assert.Equal(1.0 / total, after["influence"]!.GetValue<double>(), 9);
        Assert.Equal((long)IncursionRules.StateEstablished, after["state"]!.GetValue<long>());

        foreach (var site in sites.Where(site => site.Instance != staging).Take(total / 2 - 1))
            await rig.CompleteAsync(site.Instance);
        var halfway = (await rig.ReadActiveAsync()).Single(r => r["taleID"]!.GetValue<long>() == tale);
        Assert.Equal((double)(total / 2) / total, halfway["influence"]!.GetValue<double>(), 9);
    }

    [PgFact]
    public async Task Reevaluating_sites_does_not_spawn_another_dungeon_in_a_cleared_slot()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var row = (await rig.ReadActiveAsync()).First();
        long tale = row["taleID"]!.GetValue<long>();
        var sites = await rig.SitesOfAsync(tale);
        var cleared = sites.First(site => site.Role == "staging");
        var activeBefore = await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind);
        Assert.Contains(activeBefore, site => site.Id == cleared.Instance);

        await rig.CompleteAsync(cleared.Instance);

        Assert.Equal(sites, await rig.SitesOfAsync(tale));
        var activeAfter = await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind);
        Assert.Equal(activeBefore.Select(site => site.Id).Where(id => id != cleared.Instance), activeAfter.Select(site => site.Id));
    }

    [PgFact]
    public async Task The_map_reports_a_final_encounter_only_while_the_mothership_dungeon_is_active()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var map = MapService(rig);
        var row = (await rig.ReadActiveAsync()).First(r => rig.BandOf(r) == IncursionBand.NullSec);
        long tale = row["taleID"]!.GetValue<long>();
        Assert.False(await HasFinalEncounterAsync());

        foreach (var site in await rig.SitesOfAsync(tale))
        {
            await rig.CompleteAsync(site.Instance);
        }
        var mothership = (await rig.SitesOfAsync(tale)).Single(site => site.Role == "mothership");
        Assert.True(await HasFinalEncounterAsync());

        await rig.FailDungeonAsync(mothership.Instance);
        Assert.False(await HasFinalEncounterAsync());

        async Task<bool> HasFinalEncounterAsync()
        {
            var report = Assert.IsType<PyList>(await map.CallAsync(WireCall("GetIncursionGlobalReport")));
            var fields = report.Items.Select(FieldsOf).Single(fields => Int(fields["taleID"]) == tale);
            return Assert.IsType<PyBool>(fields["hasFinalEncounter"]).Value;
        }
    }

    [PgFact]
    public async Task A_null_incursion_s_mothership_starts_in_its_headquarters_when_all_its_sites_are_done_and_its_completion_ends_the_incursion()
    {
        await using var rig = await IncursionRig.CreateAsync(unit: 0.5);
        await rig.RunDueAsync();
        var row = (await rig.ReadActiveAsync()).First(r => rig.BandOf(r) == IncursionBand.NullSec);
        long tale = row["taleID"]!.GetValue<long>();
        var sites = await rig.SitesOfAsync(tale);
        var headquarters = sites.Single(site => site.Role == "headquarters");
        Assert.DoesNotContain(sites, site => site.Role == "mothership");

        foreach (var site in sites.Where(site => site.Role != "mothership"))
        {
            await rig.CompleteAsync(site.Instance);
        }
        var mothership = (await rig.SitesOfAsync(tale)).Single(site => site.Role == "mothership");
        Assert.Equal(headquarters.System, mothership.System);
        Assert.Equal(1.0, (await rig.ReadActiveAsync()).Single(r => r["taleID"]!.GetValue<long>() == tale)["influence"]!.GetValue<double>());

        var escortObjective = Assert.Single(await rig.Content.ObjectivesOfAsync(mothership.Instance), objective => objective.State == "active");
        await rig.ProgressAsync(mothership.Instance, escortObjective.Id, escortObjective.Target);
        Assert.Null(await rig.EndReasonAsync(tale));
        var mothershipObjective = Assert.Single(await rig.Content.ObjectivesOfAsync(mothership.Instance), objective => objective.State == "active");
        Assert.Equal(1d, mothershipObjective.Target);

        await rig.CompleteAsync(mothership.Instance);
        Assert.DoesNotContain(await rig.ReadActiveAsync(), r => r["taleID"]!.GetValue<long>() == tale);
        Assert.Equal("mothership_defeated", await rig.EndReasonAsync(tale));
        // no loyalty point is owed: CCP pays by fleet damage and gives no amount, so the pending value stays zero

        // the band's next incursion comes 12 to 36 hours later, as after any end
        rig.Advance(TimeSpan.FromHours(36) + TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        Assert.Equal(3, (await rig.ReadActiveAsync()).Count(r => rig.BandOf(r) == IncursionBand.NullSec));
    }

    [PgFact]
    public async Task A_highsec_mothership_waits_three_days_after_the_start_even_when_the_influence_is_gone()
    {
        await using var rig = await IncursionRig.CreateAsync(unit: 0.5);
        await rig.RunDueAsync();
        var row = (await rig.ReadActiveAsync()).First(r => rig.BandOf(r) == IncursionBand.HighSec);
        long tale = row["taleID"]!.GetValue<long>();
        foreach (var site in (await rig.SitesOfAsync(tale)).Where(site => site.Role != "mothership"))
        {
            await rig.CompleteAsync(site.Instance);
        }
        Assert.DoesNotContain(await rig.SitesOfAsync(tale), site => site.Role == "mothership");

        rig.Advance(TimeSpan.FromDays(3) - TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        Assert.DoesNotContain(await rig.SitesOfAsync(tale), site => site.Role == "mothership");

        rig.Advance(TimeSpan.FromMinutes(1));
        await rig.RunDueAsync();
        Assert.Single(await rig.SitesOfAsync(tale), site => site.Role == "mothership");
    }

    [PgFact]
    public async Task Each_wave_of_a_site_comes_in_its_room_and_its_gates_open_as_the_rooms_are_cleared_across_a_restart()
    {
        await using var rig = await IncursionRig.CreateAsync(unit: 0.0);
        await rig.RunDueAsync();
        long tale = (await rig.ReadActiveAsync()).First(row => rig.BandOf(row) == IncursionBand.NullSec)["taleID"]!.GetValue<long>();
        var headquarters = (await rig.SitesOfAsync(tale)).Single(site => site.Role == "headquarters").Instance;
        var pocket = Assert.Single(await rig.Waves.ActivePocketsAsync(), pocket => pocket.InstanceId == headquarters);
        var dungeon = Assert.IsType<DungeonFound>(DungeonCatalog.LoadEmbedded().GetDungeon(pocket.DungeonId)).Dungeon;
        Assert.Equal(5114, pocket.DungeonId);
        Assert.Equal((4, 3, 5), (pocket.Layout!.Rooms.Count, pocket.Layout.Gates.Count, dungeon.Waves.Count));

        foreach (var wave in dungeon.Waves)
        {
            var room = pocket.Layout.Room(wave.RoomKey!)!;
            var anchor = room.Anchor;
            Assert.NotEqual(0, room.Index);
            Assert.Equal(wave.Amount, Assert.Single(rig.Spawner.Batches, batch => batch.System == pocket.SolarSystemId && batch.Query == wave.SpawnQuery && batch.Origin.SequenceEqual(anchor)).Amount);
            var cleared = await rig.Waves.ClearedRoomKeysAsync(headquarters);
            Assert.Contains(dungeon.EntryRoomKey!, cleared);
            Assert.DoesNotContain(wave.RoomKey!, cleared);
            // the gate into the room of the wave is open: the room it stands in is cleared
            Assert.Contains(Assert.Single(pocket.Layout.Gates, gate => gate.DestinationRoomKey == wave.RoomKey).ClearanceRoomKey!, cleared);

            await rig.RestartAsync();
            var objective = Assert.Single(await rig.Content.ObjectivesOfAsync(headquarters), objective => objective.State == "active");
            await rig.ProgressAsync(headquarters, objective.Id, objective.Target);
        }

        Assert.Equal("completed", (await rig.Content.GetAsync(headquarters))!.State);
        int total = (await rig.SitesOfAsync(tale)).Count;
        Assert.Equal(1.0 / total, (await rig.ReadActiveAsync()).Single(row => row["taleID"]!.GetValue<long>() == tale)["influence"]!.GetValue<double>(), 9);
    }

    [PgFact]
    public async Task Every_site_of_an_incursion_can_start_and_each_of_its_rooms_can_be_entered()
    {
        await using var rig = await IncursionRig.CreateAsync();
        var catalog = DungeonCatalog.LoadEmbedded();
        foreach (var id in AllSiteTemplates().Concat([5158L, 5201L]))
        {
            Assert.Null(rig.Waves.StartRefusalOf(id));
            var dungeon = Assert.IsType<DungeonFound>(catalog.GetDungeon(id)).Dungeon;
            var layout = DungeonRoomLayout.Build(dungeon, [0, 0, 0], rig.Waves.GateRadii);
            Assert.Equal(dungeon.Gates.Count, layout.Gates.Count);
            // walk the site as its waves come: a wave is only reached through gates whose room is cleared by the waves before it
            var entered = new HashSet<string> { layout.Rooms[0].Key };
            for (var done = 0; done <= dungeon.Waves.Count; done++)
            {
                var ahead = dungeon.Waves.Skip(done).Select(wave => wave.RoomKey).ToHashSet();
                for (var i = 0; i < layout.Gates.Count; i++)
                    entered.UnionWith(layout.Gates.Where(gate => entered.Contains(gate.SourceRoomKey) && !ahead.Contains(gate.ClearanceRoomKey)).Select(gate => gate.DestinationRoomKey));
                if (done < dungeon.Waves.Count)
                    Assert.True(entered.Contains(dungeon.Waves[done].RoomKey!), $"dungeon {id}: wave {done + 1} waits in {dungeon.Waves[done].RoomKey}, which is still closed");
            }
            Assert.Equal(layout.Rooms.Count, entered.Count);
        }
    }

    [PgFact]
    public async Task A_site_started_before_its_rooms_were_known_goes_on_and_counts()
    {
        await using var rig = await IncursionRig.CreateAsync(unit: 0.0, catalog: PlainDungeons.Without("dungeons-incursions.json"));
        await rig.RunDueAsync();
        long tale = (await rig.ReadActiveAsync()).First(row => rig.BandOf(row) == IncursionBand.NullSec)["taleID"]!.GetValue<long>();
        var sites = await rig.SitesOfAsync(tale);
        var (_, headquarters, system) = sites.Single(site => site.Role == "headquarters");
        var origin = (await rig.Content.GetAsync(headquarters))!.Data<DungeonInstanceData>()!.Origin;
        Assert.Equal(7, Assert.Single(rig.Spawner.Batches, batch => batch.System == system && batch.Origin.SequenceEqual(origin)).Amount);

        rig.Catalog = DungeonCatalog.LoadEmbedded();
        await rig.RestartAsync();
        foreach (var site in sites)
            await rig.CompleteAsync(site.Instance);

        Assert.Equal([7, 8, 9, 10, 11], rig.Spawner.Batches.Where(batch => batch.System == system && batch.Origin.SequenceEqual(origin)).Select(batch => batch.Amount));
        // the mothership starts with the rooms: she comes once, alone, in the room behind the gate, when her escorts are gone
        var mothership = (await rig.SitesOfAsync(tale)).Single(site => site.Role == "mothership").Instance;
        var layout = Assert.Single(await rig.Waves.ActivePocketsAsync(), pocket => pocket.InstanceId == mothership).Layout!;
        await rig.CompleteAsync(mothership);
        Assert.Equal([37, 1], rig.Spawner.Batches.Where(batch => batch.System == system && batch.Origin.SequenceEqual(layout.Rooms[1].Anchor)).Select(batch => batch.Amount));
        Assert.Single(rig.Spawner.Batches, batch => batch.Profiles.Contains(IncursionRules.MothershipProfile(5158)!));
        Assert.Equal("mothership_defeated", await rig.EndReasonAsync(tale));
    }

    private static ServiceCall WireCall(string method) => new() { Method = method, Args = [], Session = new ClientSession(new DiscardingSink()) };

    private static IncursionAnomalyService MapService(IncursionRig rig)
    {
        var readModel = new PersistenceIncursionAnomalyReadModel(
            (_, _, _) => Task.FromResult<IReadOnlyList<ContentInstance>>([]),
            (_, _) => Task.FromResult(new JsonObject()),
            () => Start,
            rig.Director.ReadActiveAsync);
        return new IncursionAnomalyService("map", readModel.ReadIncursionsAsync, readModel.ReadAnomaliesAsync);
    }

    private static Dictionary<string, PyValue> FieldsOf(PyValue entry) =>
        Assert.IsType<PyDict>(Assert.IsType<PyObject>(entry).Args).Entries.ToDictionary(pair => Assert.IsType<PyStr>(pair.Key).Value, pair => pair.Value);

    private static long Int(PyValue value) => Assert.IsType<PyInt>(value).Value;

    private sealed class DiscardingSink : IPacketSink
    {
        public void Send(PyValue packet)
        {
        }
    }

    /// <summary>A synthetic universe: one highsec, one lowsec and four nullsec constellations, so every band has room to respawn in a constellation of its own.</summary>
    private static SolarSystemCatalog Universe() => new(
    [
        new SolarSystemInfo(1000, "High A", 100, 10, 0.9),
        new SolarSystemInfo(1001, "High B", 100, 10, 0.6),
        new SolarSystemInfo(1002, "High C", 100, 10, 0.7),
        new SolarSystemInfo(1003, "High D", 100, 10, 0.8),
        new SolarSystemInfo(1004, "High E", 100, 10, 0.55),
        new SolarSystemInfo(1005, "High F", 100, 10, 0.5),
        new SolarSystemInfo(2000, "Low A", 200, 10, 0.3),
        new SolarSystemInfo(2001, "Low B", 200, 10, 0.1),
        new SolarSystemInfo(2002, "Low C", 200, 10, 0.2),
        new SolarSystemInfo(2003, "Low D", 200, 10, 0.35),
        new SolarSystemInfo(2004, "Low E", 200, 10, 0.15),
        new SolarSystemInfo(2005, "Low F", 200, 10, 0.25),
        new SolarSystemInfo(3010, "Null A", 301, 11, -0.4),
        new SolarSystemInfo(3011, "Null B", 301, 11, -0.2),
        new SolarSystemInfo(3012, "Null B2", 301, 11, -0.5),
        new SolarSystemInfo(3013, "Null B3", 301, 11, -0.6),
        new SolarSystemInfo(3014, "Null B4", 301, 11, -0.7),
        new SolarSystemInfo(3015, "Null B5", 301, 11, -0.8),
        new SolarSystemInfo(3020, "Null C", 302, 11, -0.9),
        new SolarSystemInfo(3021, "Null C2", 302, 11, -0.3),
        new SolarSystemInfo(3022, "Null C3", 302, 11, -0.6),
        new SolarSystemInfo(3023, "Null C4", 302, 11, -0.7),
        new SolarSystemInfo(3024, "Null C5", 302, 11, -0.8),
        new SolarSystemInfo(3025, "Null C6", 302, 11, -0.5),
        new SolarSystemInfo(3030, "Null D", 303, 11, -0.1),
        new SolarSystemInfo(3031, "Null D2", 303, 11, -0.2),
        new SolarSystemInfo(3032, "Null D3", 303, 11, -0.7),
        new SolarSystemInfo(3033, "Null D4", 303, 11, -0.4),
        new SolarSystemInfo(3034, "Null D5", 303, 11, -0.8),
        new SolarSystemInfo(3035, "Null D6", 303, 11, -0.9),
        new SolarSystemInfo(3040, "Null E", 304, 11, 0.0),
        new SolarSystemInfo(3041, "Null E2", 304, 11, -0.3),
        new SolarSystemInfo(3042, "Null E3", 304, 11, -0.8),
        new SolarSystemInfo(3043, "Null E4", 304, 11, -0.5),
        new SolarSystemInfo(3044, "Null E5", 304, 11, -0.6),
        new SolarSystemInfo(3045, "Null E6", 304, 11, -0.7),
        new SolarSystemInfo(4000, "Mixed High A", 400, 12, 0.7),
        new SolarSystemInfo(4001, "Mixed High B", 400, 12, 0.6),
        new SolarSystemInfo(4002, "Mixed High C", 400, 12, 0.5),
        new SolarSystemInfo(4003, "Mixed High D", 400, 12, 0.8),
        new SolarSystemInfo(4004, "Mixed High E", 400, 12, 0.55),
        new SolarSystemInfo(4005, "Mixed High F", 400, 12, 0.9),
        new SolarSystemInfo(4006, "Mixed Low", 400, 12, 0.3),
    ]);

    /// <summary>A synthetic gate chain through every system of the universe, in id order: each system is some jumps from every other.</summary>
    private static StargateGraph Stargates(SolarSystemCatalog systems, bool isolateNullSystem)
    {
        var ids = systems.Systems.Select(s => s.Id).OrderBy(id => id).ToList();
        return new StargateGraph(ids.Zip(ids.Skip(1), (a, b) => (a, b))
            .Where(edge => !isolateNullSystem || (edge.a != 3025 && edge.b != 3025)));
    }

    /// <summary>The incursion runtime over its own schemas, the director attached, a clock the test moves; a restart makes new runtime objects over the same records.</summary>
    private sealed partial class IncursionRig : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _source;
        private readonly string[] _schemas;
        private readonly bool _isolateNullSystem;
        private readonly Random _random = new(7);
        private long _now = Start;

        private IncursionRig(NpgsqlDataSource source, string[] schemas, double unit, bool isolateNullSystem, DungeonCatalog? catalog)
        {
            Catalog = catalog ?? DungeonCatalog.LoadEmbedded();
            _source = source;
            _schemas = schemas;
            RandomUnit = unit;
            _isolateNullSystem = isolateNullSystem;
            Spawner = new FakeSpawner();
            Systems = Universe();
            Scheduler = new DurableScheduler(source, () => _now, null, schemas[0]);
            Bus = new EventBus(source, Scheduler, null, schemas[1]);
            Content = new ContentRuntime(source, Scheduler, Bus, schemas[2]);
            Director = NewDirector();
        }

        public FakeSpawner Spawner { get; }
        public double RandomUnit { get; set; }
        /// <summary>The dungeons the runtime reads from its next start on.</summary>
        public DungeonCatalog Catalog { get; set; }
        public SolarSystemCatalog Systems { get; }
        public DurableScheduler Scheduler { get; private set; }
        public EventBus Bus { get; private set; }
        public ContentRuntime Content { get; private set; }
        public DungeonWaveDirector Waves { get; private set; } = null!;
        public IncursionDirector Director { get; private set; }

        public static async Task<IncursionRig> CreateAsync(double unit = 0.5, bool isolateNullSystem = false, DungeonCatalog? catalog = null)
        {
            var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
            var id = Guid.NewGuid().ToString("N")[..12];
            string[] schemas = ["inc_sch_" + id, "inc_evt_" + id, "inc_cnt_" + id, "inc_wav_" + id, "inc_inc_" + id, "inc_wal_" + id];
            await DurableScheduler.MigrateAsync(source, schemas[0]);
            await EventBus.MigrateAsync(source, schemas[1]);
            await ContentRuntime.MigrateAsync(source, schemas[2]);
            await DungeonWaveDirector.MigrateAsync(source, schemas[3]);
            await IncursionDirector.MigrateAsync(source, schemas[4]);
            await PgWalletStore.MigrateAsync(source, schemas[5]);
            var rig = new IncursionRig(source, schemas, unit, isolateNullSystem, catalog);
            await rig.AttachAsync();
            return rig;
        }

        private IncursionDirector NewDirector()
        {
            Waves = new DungeonWaveDirector(_source, Content, Scheduler, Bus, Catalog, WaveRules.LoadEmbedded(), new NpcSelector(NpcAuthority.Load()), Spawner, _schemas[3])
            {
                GateRadii = new Dictionary<long, double> { [DungeonRoomLayout.AccelerationGateTypeId] = 12_706 },
            };
            return new IncursionDirector(_source, Content, Scheduler, Waves, Bus, Systems, Stargates(Systems, _isolateNullSystem), _schemas[4],
                (_, _, systems, _) => Task.FromResult<IReadOnlyDictionary<int, double>>(systems.ToDictionary(system => system, _ => CelestialEdge)),
                () => RandomUnit < 0 ? _random.NextDouble() : RandomUnit) { Rewards = NewRewards() };
        }

        private async Task AttachAsync()
        {
            await Waves.AttachAsync();
            SubscribeDeaths();
            await Director.AttachAsync();
            await Content.AttachAsync();
            await Bus.PumpAsync();
        }

        public void Advance(TimeSpan span) => _now += (long)span.TotalMilliseconds;

        /// <summary>A host restarted over the same schemas: new runtime objects, the same records.</summary>
        public async Task RestartAsync()
        {
            Scheduler = new DurableScheduler(_source, () => _now, null, _schemas[0]);
            Bus = new EventBus(_source, Scheduler, null, _schemas[1]);
            Content = new ContentRuntime(_source, Scheduler, Bus, _schemas[2]);
            Director = NewDirector();
            await AttachAsync();
        }

        /// <summary>Runs the due jobs and delivers what they publish, until nothing is left.</summary>
        public async Task RunDueAsync()
        {
            for (var round = 0; round < 10; round++)
            {
                var ran = await Scheduler.RunDueAsync();
                var delivered = 0;
                for (var i = 0; i < 20; i++)
                {
                    var pumped = (await Bus.PumpAsync()).Delivered;
                    if (pumped == 0)
                    {
                        break;
                    }
                    delivered += pumped;
                }
                if (ran == 0 && delivered == 0)
                {
                    break;
                }
            }
        }

        /// <summary>The sweep of the dungeon waves takes the NPCs of ended sites out; it runs every ten seconds, so the test moves the clock past one run.</summary>
        public async Task SweepAsync()
        {
            Advance(DungeonWaveDirector.Sweep);
            await RunDueAsync();
        }

        public async Task<IReadOnlyList<JsonObject>> ReadActiveAsync() => await Director.ReadActiveAsync();

        public async Task<int> CountSitesAsync() => (await Content.ActiveByKindAsync(DungeonWaveDirector.Kind)).Count;

        public async Task FailDungeonAsync(long instanceId)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.True(await Content.FailAsync(connection, transaction, instanceId));
            await transaction.CommitAsync();
        }

        /// <summary>The sites of an incursion as the director recorded them: their role, their dungeon instance and their system.</summary>
        public async Task<List<SiteRow>> SitesOfAsync(long incursionId)
        {
            var rows = new List<SiteRow>();
            await using var connection = await _source.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT role, instance_id, solar_system_id FROM \"{_schemas[4]}\".incursion_sites WHERE incursion_id = $1 ORDER BY site_index";
            command.Parameters.AddWithValue(incursionId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add(new SiteRow(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2)));
            }
            return rows;
        }

        /// <summary>The reason an incursion ended with, as the director stored it.</summary>
        public async Task<string?> EndReasonAsync(long incursionId)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT end_reason FROM \"{_schemas[4]}\".incursions WHERE id = $1";
            command.Parameters.AddWithValue(incursionId);
            var result = await command.ExecuteScalarAsync();
            return result is DBNull ? null : Assert.IsType<string>(result);
        }

        public async Task ProgressAsync(long instanceId, string objectiveId, double amount)
        {
            await using (var connection = await _source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await Content.ProgressAsync(connection, transaction, instanceId, objectiveId, amount);
                await transaction.CommitAsync();
            }
            await RunDueAsync();
        }

        public async Task CompleteAsync(long instanceId)
        {
            for (var round = 0; round < 20; round++)
            {
                var active = (await Content.ObjectivesOfAsync(instanceId)).Where(o => o.State == "active").ToList();
                if (active.Count == 0)
                {
                    break;
                }
                // the connection is closed before the due jobs run: the pool of a test is small
                await using (var connection = await _source.OpenConnectionAsync())
                await using (var transaction = await connection.BeginTransactionAsync())
                {
                    foreach (var objective in active)
                    {
                        await Content.ProgressAsync(connection, transaction, instanceId, objective.Id, objective.Target - objective.Progress);
                    }
                    await transaction.CommitAsync();
                }
                await RunDueAsync();
            }
        }

        public sealed record SiteRow(string Role, long Instance, int System);

        /// <summary>The band of a report row, from its staging system.</summary>
        public IncursionBand BandOf(JsonObject row) =>
            IncursionRules.BandOf(Systems.Get((int)row["stagingSolarSystemID"]!.GetValue<long>())!.Security);

        public async ValueTask DisposeAsync()
        {
            foreach (var schema in _schemas)
            {
                try
                {
                    await using var drop = _source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                    await drop.ExecuteNonQueryAsync();
                }
                catch (NpgsqlException)
                {
                    // Leaving a scratch schema behind is better than failing the test.
                }
            }
            await _source.DisposeAsync();
        }
    }

    /// <summary>The NPC spawner the test plays: it records each batch the director asks for and makes ids of its own.</summary>
    private sealed class FakeSpawner : IDungeonNpcSpawner
    {
        private readonly object _gate = new();
        private long _next = 4_300_000_000_000_000;

        public List<(int Amount, string Query, IReadOnlyList<long> Ships, int System, double[] Origin, IReadOnlyList<string> Profiles)> Batches { get; } = [];

        public List<long> Removed { get; } = [];

        public async Task<DungeonSpawnResult> SpawnAsync(int solarSystemId, double[] origin, NpcSelection selection, int amount,
            CancellationToken cancellationToken, Func<IReadOnlyList<long>, CancellationToken, Task<bool>>? register = null)
        {
            List<long> ships;
            lock (_gate)
                ships = Enumerable.Range(0, amount).Select(_ => ++_next).ToList();
            if (register is not null && !await register(ships, cancellationToken))
                return new([], null);
            lock (_gate)
            {
                Batches.Add((amount, selection.Name, ships, solarSystemId, origin, [.. selection.Candidates.Select(profile => profile.Id)]));
            }
            return new(ships, null);
        }

        public bool HasPilotsInSystem(int solarSystemId) => true;

        public bool IsPilotInSystem(long characterId, int solarSystemId) => false;

        public bool IsNpcTracked(int solarSystemId, long shipId) => true;

        public void Remove(IReadOnlyList<long> shipIds)
        {
            lock (_gate)
            {
                Removed.AddRange(shipIds);
            }
        }
    }
}
