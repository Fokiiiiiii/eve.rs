using Eve.Agents;
using Eve.Host;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Universe;
using Eve.Services.Space.Sites;
using Eve.Content;
using Eve.Data;
using Eve.Dungeons;
using Eve.Events;
using Eve.Npc;
using Eve.Scheduler;
using Eve.Services.Space.Waves;
using Npgsql;
using System.Diagnostics;

namespace Eve.Services.Space.Tests;

/// <summary>The spawn queries of the catalog against the NPC authority: a query is an exact pool or profile name or it is refused, never guessed.</summary>
public sealed class WaveCompositionTests
{
    private static readonly NpcSelector Selector = new(NpcAuthority.Load());

    [Theory]
    [InlineData("npc_deadspace_hostiles")]
    [InlineData("sanshas_deadspace_pve")]
    [InlineData("npc_hostiles")]
    public void A_pool_named_exactly_resolves_to_its_selection(string query)
    {
        var (selection, refusal) = WaveComposition.Resolve(Selector, query);

        Assert.Null(refusal);
        Assert.Equal(NpcSelection.PoolKind, selection!.Kind);
        Assert.NotEmpty(selection.Entries);
    }

    [Theory]
    [InlineData("parity_drifter_dungeon_family")]
    [InlineData("no such rat at all")]
    [InlineData("dead")]
    public void A_name_that_is_no_pool_or_profile_exactly_is_refused_with_the_name(string query)
    {
        var (selection, refusal) = WaveComposition.Resolve(Selector, query);

        Assert.Null(selection);
        Assert.Contains($"'{query}'", refusal);
    }

    [Fact]
    public void Mission_wave_uses_named_batteries_and_structures_only_when_the_data_names_every_spawn()
    {
        var dungeon = Assert.IsType<DungeonFound>(DungeonCatalog.LoadEmbedded().GetDungeon(209)).Dungeon;
        var wave = Assert.Single(dungeon.Waves);
        var authored = Assert.IsType<DungeonSpawn[]>(WaveComposition.AuthoredMissionSpawns(wave));
        Assert.Equal(new long?[] { 18028, 16852 }, authored.Where(spawn => spawn.EntityKind == "killableStructure").Select(spawn => spawn.TypeID));
        Assert.Null(WaveComposition.AuthoredMissionSpawns(wave with { Amount = wave.Amount + 1 }));
        Assert.Null(WaveComposition.AuthoredMissionSpawns(wave with { Spawns = [.. authored.Skip(1), new DungeonSpawn(null, "npc")] }));
    }

    [Fact]
    public void The_catalog_spawn_queries_resolve_exactly_or_are_listed_as_unresolved()
    {
        var catalog = DungeonCatalog.LoadEmbedded();
        var queries = catalog.Dungeons.SelectMany(dungeon => dungeon.Waves).Select(wave => wave.SpawnQuery ?? "").Distinct().ToArray();

        var unresolved = queries.Where(query => WaveComposition.Resolve(Selector, query).Refusal is not null).OrderBy(query => query).ToArray();

        Assert.Equal(["parity_drifter_dungeon_family"], unresolved);
        Assert.Contains("npc_deadspace_hostiles", queries);
    }
}

/// <summary>
/// The dungeon waves over PostgreSQL with a clock the test moves and an NPC spawner the test plays: the waves in order, the triggers, the kills, the restart, the pilot who leaves
/// and the expiry. What the spawner would make is recorded in order, so a test asserts the counts, the order and that each wave came once.
/// </summary>
public sealed class DungeonWaveTests
{
    private const int SystemId = 30_000_001;
    private const long Pilot = 1001;
    private static readonly double[] Origin = [0, 0, 0];
    private static readonly Lazy<DungeonCatalog> Catalog = new(PlainDungeons.Load);
    private static readonly Lazy<WaveRules> Rules = new(WaveRules.LoadEmbedded);

    [PgFact]
    public async Task The_Breeding_Facility_timer_scenario_spawns_each_wave_once_in_order_and_completes_once()
    {
        await using var rig = await WaveRig.CreateAsync();
        var start = await rig.Director.StartAsync(Pilot, SystemId, Origin, 2158);
        Assert.True(start.Started, start.Refusal);

        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Spawner.Batches);   // the timer of the first wave has not run out
        rig.Advance(TimeSpan.FromSeconds(239));
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Spawner.Batches);

        rig.Advance(TimeSpan.FromSeconds(1));
        await rig.RunDueAndDeliverAsync();
        await rig.RunDueAndDeliverAsync();   // a second run of the due jobs makes nothing more
        Assert.Equal(new[] { 7 }, rig.Spawner.Batches.Select(batch => batch.Amount).ToArray());

        for (var wave = 1; wave <= 4; wave++)
        {
            var ships = rig.Spawner.Batches[wave - 1].Ships;
            await rig.KillAsync(ships.Take(ships.Count - 1));
            Assert.Equal(wave, rig.Spawner.Batches.Count);   // all but one killed: the wave is not cleared
            Assert.Empty(rig.Completions);
            await rig.KillAsync([ships[^1]]);
            if (wave < 4)
            {
                Assert.Equal(wave + 1, rig.Spawner.Batches.Count);
            }
        }

        Assert.Equal(new[] { 7, 8, 9, 10 }, rig.Spawner.Batches.Select(batch => batch.Amount).ToArray());
        Assert.Equal(new[] { "content.dungeon.completed" }, rig.Completions.Select(completion => completion.Topic).ToArray());
        Assert.Empty(rig.Spawner.Removed);
    }

    [PgFact]
    public async Task Final_blow_grants_one_private_expedition_and_its_journal_row_expires()
    {
        const int destination = SystemId + 1;
        var catalog = DungeonCatalog.LoadEmbedded();
        var template = SiteTemplates.Load().All.Single(site => site.DungeonId == 14211);
        var sourceSite = template with
        {
            Waves = [new("guristas_deadspace_pve", 1)],
            ExpeditionAward = (template.ExpeditionAward ?? throw new InvalidDataException("The site has no award.")) with { Chance = 1 },
        };
        await using var rig = await WaveRig.CreateAsync(sourceSite, catalog);
        var notifications = new List<(long Character, long? Instance, PyValue? Transmission)>();
        SiteExpeditions Reader() => new(rig.Content, rig.Director, new SiteTemplates([sourceSite]), catalog,
            new StargateGraph([(SystemId, destination)]),
            new SolarSystemCatalog([new SolarSystemInfo(destination, "Destination", 1, 1, 0.8)]),
            (_, _) => Task.FromResult<double[]?>(Origin),
            _ => Task.FromResult<IReadOnlyDictionary<long, long>>(new Dictionary<long, long>()),
            () => rig.Scheduler.Now, (owner, instance, transmission) => notifications.Add((owner, instance, transmission)));
        var expeditions = Reader();
        expeditions.Register(rig.Bus);

        long site;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            site = (await rig.Content.StartAsync(connection, transaction, sourceSite.DefinitionId, SystemId)).Id;
            await transaction.CommitAsync();
        }

        for (var attempt = 0; attempt < 2; attempt++)
            await rig.Bus.PublishAsync("npc.killed", new { characterId = Pilot, solarSystemId = SystemId, site });
        await rig.RunDueAndDeliverAsync();

        var notification = Assert.Single(notifications);
        Assert.Equal(Pilot, notification.Character);
        Assert.Null(notification.Instance);
        static PyValue Field(PyValue? keyVal, string key) =>
            Assert.IsType<PyDict>(Assert.IsType<PyObject>(keyVal).Args).Entries
                .Single(pair => pair.Key.Equals(new PyStr(key))).Value;
        Assert.Equal(sourceSite.ExpeditionAward!.DestinationNameId.GetValueOrDefault(),
            Assert.IsType<PyLong>(Field(notification.Transmission, "header")).Value);
        var popup = Field(Field(notification.Transmission, "rec"), "rec");
        Assert.Equal(new PyInt(destination), Field(popup, "solarSystemID"));
        Assert.Equal(new PyInt(1), Field(popup, "pathStep"));
        var owner = new ClientSession { CharacterId = Pilot };
        var other = new ClientSession { CharacterId = Pilot + 1 };
        static PyList Lines(PyValue? rowset) =>
            Assert.IsType<PyList>(Assert.IsType<PyDict>(Assert.IsType<PyObject>(rowset).Args).Entries
                .Single(pair => pair.Key.Equals(new PyStr("lines"))).Value);

        await rig.RestartAsync();
        expeditions = Reader();
        var row = Assert.IsType<PyList>(Assert.Single(Lines(await expeditions.ReadAsync(owner, default)).Items));
        var instance = Assert.IsType<PyLong>(row.Items[0]).Value;
        Assert.Same(PyNone.Instance, row.Items[4]);
        Assert.Equal(new PyLong(instance), Field(popup, "instanceID"));
        Assert.Empty(Lines(await expeditions.ReadAsync(other, default)).Items);
        Assert.NotNull(await expeditions.WarpAsync(Pilot, instance, destination, default));
        Assert.Null(await expeditions.WarpAsync(Pilot + 1, instance, destination, default));
        Assert.Null(await expeditions.WarpAsync(Pilot, instance, SystemId, default));

        rig.Advance(TimeSpan.FromDays(1));
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(Lines(await expeditions.ReadAsync(owner, default)).Items);
        Assert.Null(await expeditions.WarpAsync(Pilot, instance, destination, default));
    }

    private static DungeonDesign TwoRooms() => new(
        [new(1, "Entrance"), new(2, "Vault", new(2000000, 0, 0))],
        [new(7, 1231, 2, new(-10, 20, 30))],
        [new(8, 17831, 1, 2, new(5000, 0, 0))],
        [new(1, "npc_hostiles", 1, "on_load"), new(2, "npc_hostiles", 2, "wave_cleared", Prerequisite: 1)],
        [new(34, 3)]);

    [Fact]
    public void Authored_design_round_trips_and_rejects_invalid_objects_gates_and_groups()
    {
        var basis = Assert.IsType<DungeonFound>(DungeonCatalog.LoadEmbedded().GetDungeon(213)).Dungeon;
        var design = DungeonDesign.Parse(TwoRooms().ToJson());
        var built = design.Build(basis);
        Assert.Equal("Vault", Assert.Single(built.Props).RoomKey);
        Assert.Equal(-10, built.Props[0].PositionOffset!.X);
        Assert.Equal(1, WavePlanner.Plan(built, null).Plan!.Waves[1].Prerequisite);
        Assert.Throws<InvalidDataException>(() => (design with { Gates = [] }).Build(basis));
        Assert.Throws<InvalidDataException>(() => (design with { Objects = [new(8, 34, 1, new(0, 0, 0))] }).Build(basis));
        Assert.Throws<InvalidDataException>(() => (design with { Objects = [new(7, 34, 1, new(0, double.NaN, 0))] }).Build(basis));
        Assert.Throws<InvalidDataException>(() => (design with { Groups = [new(1, "npc_hostiles", 1, "bad")] }).Build(basis));
        Assert.Throws<InvalidDataException>(() => (design with { Loot = [new(34, -1)] }).Build(basis));
    }

    [PgFact]
    public async Task Saved_design_is_private_until_published_and_running_instances_keep_their_revision()
    {
        await using var rig = await WaveRig.CreateAsync(catalog: DungeonCatalog.LoadEmbedded());
        var token = CancellationToken.None;
        var design = TwoRooms();
        rig.Director.KnownTypesAsync = (_, _) => Task.FromResult<IReadOnlySet<int>>(new HashSet<int> { 34, 1231 });
        var revision = await rig.Director.SaveDesignAsync(213, design.ToJson(), Pilot, token);
        Assert.Null(await rig.Director.ReadDesignAsync(213, null, token));
        Assert.Equal(design.ToJson(), (await rig.Director.ReadDesignAsync(213, revision, token))!.Design.ToJson());
        await Assert.ThrowsAsync<InvalidDataException>(() => rig.Director.PublishDesignAsync(213, revision + 1, token));
        await rig.Director.PublishDesignAsync(213, revision, token);
        await rig.RestartAsync();
        var first = await rig.Director.StartAsync(Pilot, SystemId, Origin, 213);
        Assert.True(first.Started, first.Refusal);
        await rig.Director.PublishDesignAsync(213, null, token);
        var next = await rig.Director.StartAsync(Pilot + 1, SystemId, Origin, 213);
        Assert.True(next.Started, next.Refusal);
        var pockets = await rig.Director.ActivePocketsAsync();
        var pinned = pockets.Single(p => p.InstanceId == first.InstanceId);
        Assert.Equal(7, Assert.Single(pinned.Objects!).Id);
        Assert.Equal("Vault", Assert.Single(pinned.Layout!.Gates).DestinationRoomKey);
        Assert.Null(pockets.Single(p => p.InstanceId == next.InstanceId).Objects);
    }

    [PgFact]
    public async Task Mod_site_checks_types_ownership_visits_clear_and_removal()
    {
        var template = SiteTemplates.Load().All.First(t => t.Gated);
        await using var rig = await WaveRig.CreateAsync(template);
        var sites = rig.Sites!;
        var token = CancellationToken.None;
        var design = TwoRooms() with { Groups = [new(1, "npc_hostiles", 1)] };
        var until = sites.Now + 60000;
        rig.Director.KnownTypesAsync = (_, _) => Task.FromResult<IReadOnlySet<int>>(new HashSet<int> { 34, 1231 });
        Task<SiteRecord?> Place(DungeonDesign value) => sites.PlaceDesignAsync("test", SystemId, "Vault", value, until, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => Place(design with { Loot = [new(999999, 1)] }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Place(design with { Groups = [new(1, "unknown-pool", 1)] }));
        Assert.Null(await sites.PlaceDesignAsync("test", SystemId, "Vault", design, sites.Now, token));
        rig.Spawner.InRoom = false;
        var first = (await Place(design))!;
        Assert.Null(await sites.RemoveModSiteAsync("another", first.InstanceId, token));
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Spawner.Batches);
        Assert.Empty(rig.SiteEvents);
        rig.Spawner.InRoom = true;
        rig.Advance(TimeSpan.FromSeconds(2));
        await rig.RunDueAndDeliverAsync();
        var ships = Assert.Single(rig.Spawner.Batches).Ships;
        Assert.Equal(34, Assert.Single((await rig.Director.DataOfShipAsync(ships[0]))!.Design!.Loot).TypeId);
        await rig.KillAsync(ships);
        Assert.Equal(new[] { "entered", "cleared", "ended" }, rig.SiteEvents);
        var second = (await Place(design))!;
        Assert.Equal(SystemId, await sites.RemoveModSiteAsync("test", second.InstanceId, token));
        Assert.Null(await sites.RemoveModSiteAsync("test", second.InstanceId, token));
        var third = (await Place(design))!;
        await sites.RemoveMissingModsAsync(new HashSet<string>(), token);
        Assert.DoesNotContain(await sites.ActiveAsync(SystemId), site => site.InstanceId == third.InstanceId);
    }

    [PgFact]
    public async Task Editor_protection_is_bound_to_the_ship_and_ends_on_reset_or_expiry()
    {
        await using var rig = await WaveRig.CreateAsync(catalog: DungeonCatalog.LoadEmbedded());
        var protectedRuns = new HashSet<long>();
        rig.Director.EditorProtectionAsync = (session, ship, id, seconds, _) =>
        {
            Assert.Equal((123L, 456L), (session, ship));
            if (seconds > 0) protectedRuns.Add(id);
            else protectedRuns.Remove(id);
            return Task.FromResult(true);
        };
        Task<DungeonStart> Start() => rig.Director.StartAsync(Pilot, SystemId, Origin, 213,
            lifetime: TimeSpan.FromSeconds(2), editorRoomId: 2710, editorSession: 123, editorShip: 456);
        var first = (await Start()).InstanceId!.Value;
        Assert.Contains(first, protectedRuns);
        await rig.Director.StopEditorAsync(Pilot, first, CancellationToken.None);
        Assert.Empty(protectedRuns);
        var second = (await Start()).InstanceId!.Value;
        await rig.RunDueAndDeliverAsync();
        Assert.Contains(second, protectedRuns);
        rig.Advance(TimeSpan.FromSeconds(3));
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(protectedRuns);
    }

    [PgFact]
    public async Task Editor_room_uses_live_waves_and_only_its_owner_can_reset_the_instance()
    {
        await using var rig = await WaveRig.CreateAsync(catalog: DungeonCatalog.LoadEmbedded());
        var start = await rig.Director.StartAsync(Pilot, SystemId, Origin, 213, editorRoomId: 2710);
        Assert.True(start.Started, start.Refusal);
        var instance = start.InstanceId!.Value;
        await rig.RunDueAndDeliverAsync();
        var spawned = Assert.Single(rig.Spawner.Batches).Ships;
        Assert.NotEmpty(spawned);
        var current = await rig.Director.CurrentEditorRoomAsync(Pilot, SystemId, Origin, CancellationToken.None);
        Assert.Equal((213L, 2710L, instance), current!.Value);
        await rig.Director.StopEditorAsync(Pilot + 1, instance, CancellationToken.None);
        Assert.Empty(rig.Spawner.Removed);
        await rig.Director.StopEditorAsync(Pilot + 1, null, CancellationToken.None);
        Assert.Empty(rig.Spawner.Removed);
        await rig.Director.StopEditorAsync(Pilot, null, CancellationToken.None);
        await rig.Director.StopEditorAsync(Pilot, instance, CancellationToken.None);
        Assert.Equal(spawned.Order(), rig.Spawner.Removed.Order());
        Assert.Empty(await rig.Director.ActivePocketsAsync());
        Assert.True((await rig.Director.StartAsync(Pilot, SystemId, Origin, 213, editorRoomId: 2710)).Started);
    }

    [PgFact]
    public async Task A_site_with_rooms_holds_each_wave_in_its_room_and_is_done_when_the_rooms_are_cleared()
    {
        var templates = SiteTemplates.Load().All.Where(site => site.Gated).ToArray();
        await using var rig = await WaveRig.CreateAsync(templates.First(site => site.Pool == "ded" && site.Bands.Contains("nullsec")));
        // every site with rooms can start
        Assert.All(templates, site => Assert.Null(rig.Director.StartRefusalOf(site.DungeonId)));

        await rig.Sites!.EnsureAsync(SystemId);
        var site = Assert.Single(await rig.Sites.ActiveAsync(SystemId));
        await rig.RunDueAndDeliverAsync();
        var pocket = Assert.Single(await rig.Director.ActivePocketsAsync());
        Assert.Equal(site.Position, pocket.Origin);

        var dungeon = Assert.IsType<DungeonFound>(Catalog.Value.GetDungeon(pocket.DungeonId)).Dungeon;
        for (var wave = 0; wave < dungeon.Waves.Count; wave++)
        {
            Assert.Equal(wave + 1, rig.Spawner.Batches.Count);
            Assert.Equal(pocket.Layout!.Room(dungeon.Waves[wave].RoomKey!)!.Anchor, rig.Spawner.Origins[wave]);
            Assert.Contains(await rig.Sites.ActiveAsync(SystemId), running => running.InstanceId == site.InstanceId);
            await rig.KillAsync(rig.Spawner.Batches[wave].Ships);
        }
        await rig.RunDueAndDeliverAsync();
        Assert.DoesNotContain(await rig.Sites.ActiveAsync(SystemId), running => running.InstanceId == site.InstanceId);
    }

    [PgTheory]
    [InlineData(213, 2)]     // "The Guristas Spies", level 1: the ships of its second room wait behind the gate
    [InlineData(14097, 4)]   // "Golgothan Fields", a site of the epic arc "Visions of Greatness"
    [InlineData(10346, 2)]   // a Homefront operation: the client's entry room and operation room
    public async Task A_mission_with_rooms_holds_each_wave_in_its_room_and_lasts_as_long_as_its_mission(long dungeonId, int rooms)
    {
        var catalog = DungeonCatalog.LoadEmbedded();
        await using var rig = await WaveRig.CreateAsync(catalog: catalog);
        var dungeon = Assert.IsType<DungeonFound>(catalog.GetDungeon(dungeonId)).Dungeon;
        Assert.Equal(rooms, dungeon.Rooms.Count);
        Assert.Equal(dungeon.EntryRoomKey, Assert.Single(dungeon.Rooms, room => room.Entry).Key);

        var start = await rig.Director.StartAsync(Pilot, SystemId, Origin, dungeonId, missionKey: "1:1", lifetime: TimeSpan.FromDays(7));
        Assert.True(start.Started, start.Refusal);
        rig.Advance(TimeSpan.FromHours(3));
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Completions);

        var layout = Assert.Single(await rig.Director.ActivePocketsAsync()).Layout!;
        for (var wave = 0; wave < dungeon.Waves.Count; wave++)
        {
            Assert.Equal(wave + 1, rig.Spawner.Batches.Count);
            Assert.Equal(layout.Room(dungeon.Waves[wave].RoomKey!)!.Anchor, rig.Spawner.Origins[wave]);
            await rig.KillAsync(rig.Spawner.Batches[wave].Ships);
        }
        Assert.Equal(["content.dungeon.completed"], rig.Completions.Select(completion => completion.Topic));
        Assert.Contains(rig.Spawner.Origins, origin => !origin.SequenceEqual(Origin));
    }

    [Fact]
    public void Mission_plans_retain_sentries_and_independent_room_conditions()
    {
        var catalog = DungeonCatalog.LoadEmbedded();
        WavePlan Plan(long id) => WavePlanner.Plan(Assert.IsType<DungeonFound>(catalog.GetDungeon(id)).Dungeon, Rules.Value).Plan!;
        var sentries = Assert.Single(Plan(5654).Waves);
        Assert.Equal(380, sentries.Amount);
        Assert.Contains("autoturret*356", sentries.SpawnQuery);
        Assert.Equal(15_800d, Assert.Single(Plan(2090).Waves).RangeMeters);
        Assert.Equal([45, 90, 135, 180, 225], Plan(3677).Waves.Skip(1).Select(w => w.DelaySeconds));
        var attack = Plan(2082);
        Assert.True(attack.Parallel);
        Assert.Equal([1, 1, 2], attack.Waves.Skip(1).Select(w => w.Prerequisite!.Value));
    }

    [PgFact]
    public async Task Attacking_one_group_brings_both_responses_and_only_the_named_clear_brings_the_last_group()
    {
        await using var rig = await WaveRig.CreateAsync(catalog: DungeonCatalog.LoadEmbedded());
        Assert.True((await rig.Director.StartAsync(Pilot, SystemId, Origin, 2082, missionKey: "1:1")).Started);
        await rig.RunDueAndDeliverAsync();
        var initial = Assert.Single(rig.Spawner.Batches);
        foreach (var id in initial.Ships) await rig.Spawner.Attacks[id]();
        await rig.RunDueAndDeliverAsync();
        Assert.Equal(3, rig.Spawner.Batches.Count);
        await rig.KillAsync(rig.Spawner.Batches.Single(b => b.Amount == 3).Ships);
        Assert.Equal(4, rig.Spawner.Batches.Count);
        Assert.Empty(rig.Completions);
    }

    [PgFact]
    public async Task A_room_timer_starts_on_arrival_and_does_not_wait_for_kills()
    {
        await using var rig = await WaveRig.CreateAsync(catalog: DungeonCatalog.LoadEmbedded());
        rig.Spawner.InRoom = false;
        Assert.True((await rig.Director.StartAsync(Pilot, SystemId, Origin, 968, missionKey: "1:1")).Started);
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Spawner.Batches);
        rig.Spawner.InRoom = true;
        rig.Advance(TimeSpan.FromMinutes(5));
        await rig.RunDueAndDeliverAsync();
        Assert.Equal(9, Assert.Single(rig.Spawner.Batches).Amount);
        rig.Advance(TimeSpan.FromSeconds(155));
        await rig.RunDueAndDeliverAsync();
        Assert.Equal([9, 4], rig.Spawner.Batches.Select(b => b.Amount));
    }

    [PgFact]
    public async Task Every_mission_dungeon_of_the_packs_can_start()
    {
        var catalog = DungeonCatalog.LoadEmbedded();
        await using var rig = await WaveRig.CreateAsync(catalog: catalog);
        var exact = catalog.Dungeons.Where(dungeon => dungeon.Waves.Count > 0 && dungeon.Waves.All(wave => wave.SpawnQuery?.StartsWith('=') == true)).ToArray();

        Assert.True(exact.Length >= 964, $"{exact.Length} dungeons with exact waves");
        Assert.Empty(exact.Select(dungeon => rig.Director.StartRefusalOf(dungeon.DungeonID)).OfType<string>());
        // a room is only listed when a gate leads to it, and every such gate is of a type that is placed
        Assert.All(exact, dungeon => Assert.All(dungeon.Gates, gate => Assert.True(rig.Director.GateRadii.ContainsKey(gate.TypeID!.Value), $"{dungeon.DungeonID}: gate type {gate.TypeID}")));
        Assert.All(exact, dungeon => Assert.All(dungeon.Rooms, room => Assert.True(room.Entry || dungeon.Gates.Any(gate => gate.DestinationRoomKey == room.Key))));
    }

    [PgFact]
    public async Task Sixteen_four_wave_dungeons_progress_and_complete_with_bounded_database_work()
    {
        await using var rig = await WaveRig.CreateAsync();
        const int dungeonCount = 16;
        for (var index = 0; index < dungeonCount; index++)
        {
            var start = await rig.Director.StartAsync(Pilot + index, SystemId, Origin, 2158);
            Assert.True(start.Started, start.Refusal);
        }

        var timer = Stopwatch.StartNew();
        rig.Advance(TimeSpan.FromSeconds(240));
        for (var wave = 0; wave < 4; wave++)
        {
            await rig.RunDueAndDeliverAsync();
            var batches = rig.Spawner.Batches.Skip(wave * dungeonCount).Take(dungeonCount).ToArray();
            Assert.Equal(dungeonCount, batches.Length);
            foreach (var batch in batches)
            {
                foreach (var ship in batch.Ships)
                {
                    await rig.Bus.PublishAsync("npc.killed", new { shipId = ship, solarSystemId = SystemId, characterId = Pilot, typeId = 0, profile = "load" });
                }
            }
        }
        await rig.RunDueAndDeliverAsync();
        timer.Stop();

        Assert.Equal(16 * 4, rig.Spawner.Batches.Count);
        Assert.Equal(16 * (7 + 8 + 9 + 10), rig.Spawner.Batches.Sum(batch => batch.Amount));
        Assert.Equal(dungeonCount, rig.Completions.Count(completion => completion.Topic == "content.dungeon.completed"));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), $"16 four-wave dungeons progressed in {timer.Elapsed}");
    }

    [PgFact]
    public async Task The_sites_take_the_end_of_a_dungeon_that_belongs_to_no_site()
    {
        await using var rig = await WaveRig.CreateAsync(SiteTemplates.Load().All.First(site => site.Gated && site.Pool == "ded"));
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173);
        await rig.RunDueAndDeliverAsync();
        await rig.KillAsync(Assert.Single(rig.Spawner.Batches).Ships);

        Assert.Equal(["content.dungeon.completed"], rig.Completions.Select(completion => completion.Topic));
        Assert.Empty(rig.BusLog);
    }

    [PgFact]
    public async Task A_kill_count_wave_is_cleared_by_its_last_npc_once_and_a_repeated_or_foreign_kill_counts_nothing()
    {
        await using var rig = await WaveRig.CreateAsync();
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173);
        await rig.RunDueAndDeliverAsync();
        var ships = Assert.Single(rig.Spawner.Batches).Ships;
        Assert.Equal(8, ships.Count);

        await rig.KillAsync(ships.Take(7));
        Assert.Empty(rig.Completions);
        await rig.KillAsync([ships[0], 4_299_999_999_999_999]);   // the same ship again, and an NPC of nobody's dungeon
        Assert.Empty(rig.Completions);

        await rig.KillAsync([ships[7]]);
        await rig.KillAsync([ships[7]]);
        Assert.Equal(new[] { "content.dungeon.completed" }, rig.Completions.Select(completion => completion.Topic).ToArray());
        Assert.Single(rig.Spawner.Batches);
    }

    [PgFact]
    public async Task A_mission_keeps_its_living_structure_and_requires_its_destruction_after_restart()
    {
        await using var rig = await WaveRig.CreateAsync(catalog: DungeonCatalog.LoadEmbedded());
        rig.Director.DamageableMissionTypesAsync = (types, _) => Task.FromResult<IReadOnlySet<int>>(types.ToHashSet());
        var started = await rig.Director.StartAsync(Pilot, SystemId, Origin, 209, missionKey: "test-mission");
        Assert.True(started.Started, started.Refusal);
        await rig.RunDueAndDeliverAsync();
        var ships = Assert.Single(rig.Spawner.Batches).Ships;
        var profiles = Assert.Single(rig.Spawner.Selections).Candidates;
        Assert.Equal(8, ships.Count);
        Assert.Equal(new[] { 18028, 16852 }, profiles.Where(profile => profile.EntityType == "killableStructure").Select(profile => profile.ShipTypeId));
        var surviving = profiles.Select((profile, index) => (profile, index)).Single(entry => entry.profile.ShipTypeId == 16852).index;
        await rig.KillAsync(ships.Where((_, index) => index != surviving));
        Assert.Empty(rig.Completions);

        rig.Spawner.ForgetScene();
        await rig.RestartAsync();
        rig.Advance(DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();
        Assert.Equal(16852, Assert.Single(rig.Spawner.Selections[1].Candidates).ShipTypeId);
        await rig.KillAsync(rig.Spawner.Batches[1].Ships);
        Assert.Single(rig.Completions);
        Assert.Equal("completed", (await rig.Content.GetAsync(started.InstanceId!.Value))!.State);
    }

    [PgFact]
    public async Task A_restart_restores_only_the_living_npcs_when_a_pilot_returns()
    {
        await using var rig = await WaveRig.CreateAsync();
        var started = await rig.Director.StartForSystemAsync(SystemId, Origin, 2173, "restart", DungeonWaveDirector.Lifetime);
        Assert.True(started.Started, started.Refusal);
        await rig.RunDueAndDeliverAsync();
        var original = Assert.Single(rig.Spawner.Batches).Ships;
        Assert.Equal(8, original.Count);
        await rig.KillAsync(original.Take(2));

        rig.Spawner.ForgetScene();
        rig.Spawner.Present = false;
        await rig.RestartAsync();
        rig.Advance(DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();
        Assert.Single(rig.Spawner.Batches);

        rig.Spawner.Present = true;
        // This kill is durable but the wave subscriber has not consumed it yet.
        await rig.Bus.PublishAsync(DungeonWaveDirector.NpcKilledTopic, new { shipId = original[2] });
        rig.Advance(DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();
        Assert.Single(rig.Spawner.Batches);

        rig.Advance(DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();
        Assert.Equal(2, rig.Spawner.Batches.Count);
        var restored = rig.Spawner.Batches[1].Ships;
        Assert.Equal(5, restored.Count);
        Assert.Empty(restored.Intersect(original));

        await rig.KillAsync(original.Skip(3));
        Assert.Empty(rig.Completions);
        await rig.KillAsync(restored);
        Assert.Single(rig.Completions);
        Assert.Equal("completed", (await rig.Content.GetAsync(started.InstanceId!.Value))!.State);
    }

    [PgFact]
    public async Task Restoration_tracks_immediate_kills_without_blocking_a_different_system()
    {
        await using var rig = await WaveRig.CreateAsync();
        var restoring = await rig.Director.StartForSystemAsync(SystemId, Origin, 2173, "restore", DungeonWaveDirector.Lifetime);
        var other = await rig.Director.StartForSystemAsync(SystemId + 1, Origin, 2173, "other", DungeonWaveDirector.Lifetime);
        Assert.True(restoring.Started, restoring.Refusal);
        Assert.True(other.Started, other.Refusal);
        await rig.RunDueAndDeliverAsync();
        var otherShip = rig.Spawner.ShipIn(SystemId + 1);
        rig.Spawner.ForgetSystem = SystemId;
        var appeared = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Spawner.OnRestored = async ships =>
        {
            appeared.TrySetResult(ships[0]);
            await release.Task;
        };
        rig.Advance(DungeonWaveDirector.Sweep);
        var sweep = rig.Scheduler.RunDueAsync();
        try
        {
            var replacement = await appeared.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await rig.Bus.PublishAsync(DungeonWaveDirector.NpcKilledTopic, new { shipId = otherShip });
            await rig.Bus.PublishAsync(DungeonWaveDirector.NpcKilledTopic, new { shipId = replacement });
            await rig.Bus.PumpAsync(timeout.Token);
            Assert.Equal(1d, Assert.Single(await rig.Content.ObjectivesOfAsync(other.InstanceId!.Value)).Progress);
            Assert.Equal(1d, Assert.Single(await rig.Content.ObjectivesOfAsync(restoring.InstanceId!.Value)).Progress);
        }
        finally
        {
            release.TrySetResult();
            await sweep;
        }
    }

    [PgFact]
    public async Task A_restart_keeps_the_wave_in_progress_and_does_not_spawn_it_again()
    {
        await using var rig = await WaveRig.CreateAsync();
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2158);
        rig.Advance(TimeSpan.FromSeconds(240));
        await rig.RunDueAndDeliverAsync();
        var first = Assert.Single(rig.Spawner.Batches).Ships;

        await rig.RestartAsync();
        await rig.RunDueAndDeliverAsync();
        Assert.Single(rig.Spawner.Batches);   // the first wave came once, before the restart

        await rig.KillAsync(first.Take(3));
        await rig.RestartAsync();
        await rig.KillAsync(first.Skip(3));
        await rig.RunDueAndDeliverAsync();
        Assert.Equal(new[] { 7, 8 }, rig.Spawner.Batches.Select(batch => batch.Amount).ToArray());
        Assert.Empty(rig.Completions);
    }

    [PgFact]
    public async Task A_pilot_who_leaves_the_system_ends_the_dungeon_and_no_wave_comes_after()
    {
        await using var rig = await WaveRig.CreateAsync();
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2158);
        rig.Advance(TimeSpan.FromSeconds(10));
        await rig.RunDueAndDeliverAsync();
        rig.Spawner.Present = false;

        // out for ten seconds, then past the absence grace: the dungeon ends before its first wave (240 s) comes
        rig.Advance(TimeSpan.FromSeconds(10));
        await rig.RunDueAndDeliverAsync();
        rig.Advance(DungeonWaveDirector.PilotAbsenceGrace);
        await rig.RunDueAndDeliverAsync();
        rig.Advance(TimeSpan.FromMinutes(10));
        await rig.RunDueAndDeliverAsync();

        Assert.Equal(new[] { "content.dungeon.abandoned" }, rig.Completions.Select(completion => completion.Topic).ToArray());
        Assert.Empty(rig.Spawner.Batches);
        Assert.Empty(rig.Spawner.Removed);
        Assert.Empty(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
    }

    [PgFact]
    public async Task Cleared_epic_delivery_pocket_waits_for_delivery_across_absence_and_restart()
    {
        await using var rig = await WaveRig.CreateAsync();
        var started = await rig.Director.StartAsync(Pilot, SystemId, Origin, 3651, missionKey: "14128:3019358:1",
            deliveryBeforeCombat: false);
        Assert.True(started.Started, started.Refusal);
        var instanceId = started.InstanceId!.Value;
        await rig.RunDueAndDeliverAsync();
        await rig.KillAsync(Assert.Single(rig.Spawner.Batches).Ships);
        Assert.Equal("active", (await rig.Content.GetAsync(instanceId))!.State);

        rig.Spawner.Present = false;
        rig.Advance(DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();
        await rig.RestartAsync();
        rig.Advance(DungeonWaveDirector.PilotAbsenceGrace + DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Completions);
        var pending = Assert.Single(await rig.Content.ObjectivesOfAsync(instanceId), objective => objective.State == "active");
        Assert.Equal(DungeonWaveDirector.MissionDeliveryObjective, pending.Id);

        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.True(await rig.Content.CompleteAsync(connection, transaction, instanceId));
        await transaction.CommitAsync();
        await rig.RunDueAndDeliverAsync();
        Assert.Equal("content.dungeon.completed", Assert.Single(rig.Completions).Topic);
    }

    [PgFact]
    public async Task A_mission_dungeon_whose_mission_is_over_is_ended_with_its_NPCs_and_the_dungeon_can_start_again()
    {
        await using var rig = await WaveRig.CreateAsync();
        var needed = true;
        rig.Director.MissionKeysStillNeeded = (keys, _) => Task.FromResult<IReadOnlySet<(long Owner, string MissionKey)>>(
            keys.Where(key => needed || key.MissionKey != "9101:77:1").ToHashSet());
        var first = await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173, missionKey: "9101:77:1");
        Assert.True(first.Started, first.Refusal);
        await rig.RunDueAndDeliverAsync();
        var ships = Assert.Single(rig.Spawner.Batches).Ships;

        // the mission is still accepted: the sweep leaves its dungeon and its NPCs alone, and a second start is the same instance
        rig.Advance(DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Completions);
        Assert.Empty(rig.Spawner.Removed);
        Assert.False((await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173, missionKey: "9101:77:2")).Started);

        // the mission was quit: the pilot is still in the system, yet the dungeon ends and its NPCs leave space
        needed = false;
        rig.Advance(DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();
        Assert.Equal(new[] { "content.dungeon.abandoned" }, rig.Completions.Select(completion => completion.Topic).ToArray());
        Assert.Equal(ships.OrderBy(ship => ship), rig.Spawner.Removed.OrderBy(ship => ship));
        Assert.Empty(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));

        // the next acceptance of the same mission starts its own dungeon
        var second = await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173, missionKey: "9101:77:2");
        Assert.True(second.Started, second.Refusal);
        Assert.NotEqual(first.InstanceId, second.InstanceId);
    }

    [PgFact]
    public async Task Fetch_mission_pocket_binding_and_journal_location_survive_restart()
    {
        await using var rig = await WaveRig.CreateAsync();
        var schema = "fetch_mission_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await AgentMissionStore.MigrateAsync(rig.Source, schema);
            var store = new AgentMissionStore(rig.Source, schema);
            var start = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
            await store.OfferAsync(Pilot, 77, new AgentMissionContent(9511, 1246, "Mining Step", "mining", false), start, "offer:fetch");
            await store.AcceptAsync(Pilot, 77, start, "accept:fetch");
            var mission = (await store.ReadAsync(Pilot, 77))!;
            var started = await CharacterServicesComposition.StartBoundMissionDungeonAsync(rig.Director, store, mission,
                SystemId, Origin, 2173, TimeSpan.FromDays(7), CancellationToken.None);
            Assert.True(started.Started, started.Refusal);
            await rig.RestartAsync();
            var restored = (await new AgentMissionStore(rig.Source, schema).ReadAsync(Pilot, 77))!;
            Assert.Equal(started.InstanceId, restored.DungeonInstanceId);
            var instance = (await rig.Content.GetAsync(restored.DungeonInstanceId!.Value))!;
            var data = instance.Data<DungeonInstanceData>()!;
            Assert.Equal((SystemId, 0d, 0d, 0d), (data.SolarSystemId, data.Origin[0], data.Origin[1], data.Origin[2]));
            var bookmarks = MissionViews.Bookmarks(Pilot, 77, start.ToFileTime(),
                new MissionDungeonLocation(data.SolarSystemId, data.Origin[0], data.Origin[1], data.Origin[2]));
            Assert.Single(bookmarks.Items);
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task A_pilot_who_returns_within_the_absence_grace_keeps_the_dungeon_running()
    {
        await using var rig = await WaveRig.CreateAsync();
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173);
        await rig.RunDueAndDeliverAsync();
        var ships = Assert.Single(rig.Spawner.Batches).Ships;

        // a logoff in space: the pilot is out of the system for two sweeps, then logs back in
        rig.Spawner.Present = false;
        rig.Advance(TimeSpan.FromSeconds(10));
        await rig.RunDueAndDeliverAsync();
        rig.Advance(TimeSpan.FromSeconds(10));
        await rig.RunDueAndDeliverAsync();
        rig.Spawner.Present = true;
        rig.Advance(TimeSpan.FromSeconds(10));
        await rig.RunDueAndDeliverAsync();

        Assert.Empty(rig.Completions);
        Assert.Empty(rig.Spawner.Removed);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
        Assert.NotEmpty(ships);
    }

    [PgFact]
    public async Task A_wave_that_comes_due_while_its_pilot_is_away_waits_and_spawns_when_the_pilot_is_back()
    {
        await using var rig = await WaveRig.CreateAsync();
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173);

        // the first wave comes due while the pilot is out of the system: it is not refused, failed or spawned yet
        rig.Spawner.Present = false;
        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Spawner.Batches);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
        Assert.Empty(rig.Completions);

        // back in the system: the wave is retried and spawns its NPCs once
        rig.Spawner.Present = true;
        rig.Advance(TimeSpan.FromSeconds(15));
        await rig.RunDueAndDeliverAsync();
        Assert.Single(rig.Spawner.Batches);
        Assert.NotEmpty(Assert.Single(rig.Spawner.Batches).Ships);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
    }

    [PgFact]
    public async Task A_dungeon_that_is_captured_has_no_waves_stays_active_and_leaves_its_gate_open()
    {
        await using var rig = await WaveRig.CreateAsync();
        const long amarrScoutBasic = 14043;

        var start = await rig.Director.StartForSystemAsync(SystemId, Origin, amarrScoutBasic, "factionwarfare:test", DungeonWaveDirector.Lifetime);
        Assert.True(start.Started, start.Refusal);
        await rig.RunDueAndDeliverAsync();

        Assert.Empty(rig.Spawner.Batches);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
        Assert.Equal(2, (await rig.Director.ClearedRoomKeysAsync(start.InstanceId!.Value)).Count);
    }

    [PgFact]
    public async Task A_system_owned_wave_waits_until_a_pilot_loads_its_scene()
    {
        await using var rig = await WaveRig.CreateAsync();
        rig.Spawner.Present = false;

        var start = await rig.Director.StartForSystemAsync(SystemId, Origin, 2173, "incursion:test", DungeonWaveDirector.Lifetime);
        Assert.True(start.Started, start.Refusal);

        await rig.RunDueAndDeliverAsync();
        Assert.Empty(rig.Spawner.Batches);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
        Assert.Empty(rig.Completions);

        rig.Spawner.Present = true;
        rig.Advance(TimeSpan.FromSeconds(15));
        await rig.RunDueAndDeliverAsync();

        Assert.Single(rig.Spawner.Batches);
        Assert.NotEmpty(Assert.Single(rig.Spawner.Batches).Ships);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
        Assert.Empty(rig.Completions);
    }

    [PgFact]
    public async Task A_scene_disappearing_during_a_wave_retries_and_removes_any_partial_spawn()
    {
        await using var rig = await WaveRig.CreateAsync();
        Assert.True((await rig.Director.StartForSystemAsync(SystemId, Origin, 2173, "incursion:scene-race", DungeonWaveDirector.Lifetime)).Started);
        rig.Spawner.SceneUnavailable = true;

        await rig.RunDueAndDeliverAsync();

        var refused = Assert.Single(rig.Spawner.Batches).Ships;
        Assert.Single(rig.Spawner.Removed);
        Assert.Equal(refused, rig.Spawner.Removed);
        Assert.Empty(rig.Completions);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));

        rig.Spawner.SceneUnavailable = false;
        rig.Advance(TimeSpan.FromSeconds(15));
        await rig.RunDueAndDeliverAsync();

        Assert.Equal(2, rig.Spawner.Batches.Count);
        Assert.NotEmpty(rig.Spawner.Batches[1].Ships);
        Assert.Empty(rig.Completions);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
    }

    [PgFact]
    public async Task A_pilot_who_leaves_after_a_wave_came_has_that_wave_taken_out_by_the_sweep()
    {
        await using var rig = await WaveRig.CreateAsync();
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173);
        await rig.RunDueAndDeliverAsync();
        var ships = Assert.Single(rig.Spawner.Batches).Ships;

        // out of the system past the absence grace: the first sweep notes the absence, a later one ends the dungeon
        rig.Spawner.Present = false;
        rig.Advance(TimeSpan.FromSeconds(10));
        await rig.RunDueAndDeliverAsync();
        rig.Advance(DungeonWaveDirector.PilotAbsenceGrace);
        await rig.RunDueAndDeliverAsync();

        Assert.Equal(ships.OrderBy(id => id), rig.Spawner.Removed.OrderBy(id => id));
        Assert.Equal(new[] { "content.dungeon.abandoned" }, rig.Completions.Select(completion => completion.Topic).ToArray());
    }

    [PgFact]
    public async Task A_dungeon_that_runs_out_of_time_expires_and_its_NPCs_are_taken_out_by_the_sweep()
    {
        await using var rig = await WaveRig.CreateAsync();
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173);
        await rig.RunDueAndDeliverAsync();
        var ships = Assert.Single(rig.Spawner.Batches).Ships;

        rig.Advance(DungeonWaveDirector.Lifetime + TimeSpan.FromSeconds(1));
        await rig.RunDueAndDeliverAsync();
        rig.Advance(DungeonWaveDirector.Sweep);
        await rig.RunDueAndDeliverAsync();

        Assert.Equal(new[] { "content.dungeon.expired" }, rig.Completions.Select(completion => completion.Topic).ToArray());
        Assert.Equal(ships.OrderBy(id => id), rig.Spawner.Removed.OrderBy(id => id));
    }

    [PgFact]
    public async Task A_dungeon_whose_wave_names_no_pool_or_profile_of_the_authority_is_refused_and_nothing_starts()
    {
        await using var rig = await WaveRig.CreateAsync();

        var start = await rig.Director.StartAsync(Pilot, SystemId, Origin, 5610);

        Assert.False(start.Started);
        Assert.Contains("wave 1: no NPC pool or profile is named 'parity_drifter_dungeon_family' exactly", start.Refusal);
        Assert.Empty(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
    }

    [PgFact]
    public async Task A_pilot_who_is_not_in_space_in_the_system_cannot_start_a_dungeon_and_a_second_start_is_the_same_instance()
    {
        await using var rig = await WaveRig.CreateAsync();
        rig.Spawner.Present = false;
        Assert.Equal("the pilot is not in space in this system", (await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173)).Refusal);

        rig.Spawner.Present = true;
        Assert.True((await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173)).Started);
        var again = await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173);
        Assert.False(again.Started);
        Assert.Single(await rig.Content.ActiveByKindAsync(DungeonWaveDirector.Kind));
    }

    [PgFact]
    public async Task A_simulation_that_makes_fewer_NPCs_than_a_wave_asks_for_fails_the_dungeon_and_the_sweep_takes_out_those_made()
    {
        await using var rig = await WaveRig.CreateAsync();
        rig.Spawner.MakeAtMost = 5;
        await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173);

        await rig.RunDueAndDeliverAsync();
        rig.Advance(TimeSpan.FromSeconds(10));
        await rig.RunDueAndDeliverAsync();

        var failed = Assert.Single(rig.Completions);
        Assert.Equal("content.dungeon.failed", failed.Topic);
        Assert.Contains("wave 1: 5 of 8 NPCs were made", failed.PayloadJson);
        Assert.Equal(5, rig.Spawner.Removed.Count);
    }

    /// <summary>What the dungeon topics announce, in order.</summary>
    private sealed record Completion(string Topic, string PayloadJson);

    /// <summary>The NPC spawner the test plays: it records each batch the director asks for and makes ids of its own.</summary>
    private sealed class FakeSpawner : IDungeonNpcSpawner, IDungeonRoomActivity
    {
        public bool InRoom { get; set; } = true;
        public Dictionary<long, Func<Task>> Attacks { get; } = [];
        public Task<bool> IsNearAsync(long owner, int systemId, double[] point, double meters, CancellationToken token) => Task.FromResult(InRoom);
        public void WatchAttack(long shipId, Func<Task> attacked) => Attacks[shipId] = attacked;

        private readonly object _gate = new();
        private long _next = 4_300_000_000_000_000;

        public List<(int Amount, string Query, IReadOnlyList<long> Ships)> Batches { get; } = [];

        public List<double[]> Origins { get; } = [];

        public List<long> Removed { get; } = [];

        public bool Present { get; set; } = true;
        public int? ForgetSystem { get; set; }
        public Func<IReadOnlyList<long>, Task>? OnRestored { get; set; }

        private int _firstSceneBatch;
        private readonly List<int> _systems = [];

        public void ForgetScene() => _firstSceneBatch = Batches.Count;

        public long ShipIn(int systemId) => Batches[_systems.IndexOf(systemId)].Ships[0];

        public bool IsNpcTracked(int solarSystemId, long shipId)
        {
            lock (_gate)
                return ForgetSystem != solarSystemId && Batches.Skip(_firstSceneBatch).Any(batch => batch.Ships.Contains(shipId));
        }

        /// <summary>When set, each wave gets at most this many NPCs from the simulation.</summary>
        public int? MakeAtMost { get; set; }

        public bool SceneUnavailable { get; set; }
        public List<NpcSelection> Selections { get; } = [];

        public async Task<DungeonSpawnResult> SpawnAsync(int solarSystemId, double[] origin, NpcSelection selection, int amount,
            CancellationToken cancellationToken, Func<IReadOnlyList<long>, CancellationToken, Task<bool>>? register = null)
        {
            var count = SceneUnavailable ? 1 : MakeAtMost is { } limit ? Math.Min(limit, amount) : amount;
            List<long> ids;
            lock (_gate)
                ids = Enumerable.Range(0, register is null ? count : amount).Select(_ => ++_next).ToList();
            if (register is not null && !await register(ids, cancellationToken))
                return new([], null);
            var ships = ids.Take(count).ToList();
            lock (_gate)
            {
                _systems.Add(solarSystemId);
                Batches.Add((amount, selection.Name, ships));
                Selections.Add(selection);
                Origins.Add(origin);
            }
            if (register is not null && OnRestored is { } onRestored)
                await onRestored(ships);
            return new(ships, SceneUnavailable ? "NO_SCENE" : count < amount ? "the simulation refused the rest" : null, SceneUnavailable);
        }

        public bool HasPilotsInSystem(int solarSystemId) => Present;

        public bool IsPilotInSystem(long characterId, int solarSystemId) => Present;

        public void Remove(IReadOnlyList<long> shipIds)
        {
            lock (_gate)
            {
                Removed.AddRange(shipIds);
            }
        }
    }

    [PgFact]
    public async Task A_started_dungeon_is_a_deadspace_anchor_at_its_origin_in_its_system()
    {
        await using var rig = await WaveRig.CreateAsync();
        Assert.True((await rig.Director.StartAsync(Pilot, SystemId, Origin, 2173)).Started);

        // a mission pocket is positioned where its origin is: the observatory refuses that system, and no other
        var pocket = Assert.Single(await rig.Director.ActivePocketsAsync());
        Assert.Equal(SystemId, pocket.SolarSystemId);
        Assert.Equal(Origin, pocket.Origin);
    }

    /// <summary>The runtime over its own schemas, the director attached, a clock the test moves; a restart makes new runtime objects over the same records.</summary>
    private sealed class WaveRig : IAsyncDisposable
    {
        private readonly string[] _schemas;
        private readonly List<Completion> _completions = [];
        private long _now = 1_700_000_000_000;

        private readonly DungeonCatalog _catalog;

        private WaveRig(NpgsqlDataSource source, string[] schemas, DungeonCatalog catalog)
        {
            _catalog = catalog;
            Source = source;
            _schemas = schemas;
            Spawner = new FakeSpawner();
            Scheduler = new DurableScheduler(source, () => _now, null, schemas[0]);
            Bus = new EventBus(source, Scheduler, null, schemas[1], BusLog.Enqueue);
            Content = new ContentRuntime(source, Scheduler, Bus, schemas[2]);
            Director = NewDirector();
        }

        public NpgsqlDataSource Source { get; }
        public FakeSpawner Spawner { get; }

        /// <summary>What the bus says: a subscriber that threw is only told of here.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> BusLog { get; } = new();
        public DurableScheduler Scheduler { get; private set; }
        public List<string> SiteEvents { get; } = [];
        public EventBus Bus { get; private set; }
        public ContentRuntime Content { get; private set; }
        public DungeonWaveDirector Director { get; private set; }

        public IReadOnlyList<Completion> Completions
        {
            get
            {
                lock (_completions)
                {
                    return [.. _completions];
                }
            }
        }

        private SiteTemplate? SiteTemplate { get; init; }

        public static async Task<WaveRig> CreateAsync(SiteTemplate? site = null, DungeonCatalog? catalog = null)
        {
            var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
            var id = Guid.NewGuid().ToString("N")[..12];
            string[] schemas = ["wav_sch_" + id, "wav_evt_" + id, "wav_cnt_" + id, "wav_spc_" + id];
            await DurableScheduler.MigrateAsync(source, schemas[0]);
            await EventBus.MigrateAsync(source, schemas[1]);
            await ContentRuntime.MigrateAsync(source, schemas[2]);
            await DungeonWaveDirector.MigrateAsync(source, schemas[3]);
            var rig = new WaveRig(source, schemas, catalog ?? Catalog.Value) { SiteTemplate = site };
            await rig.AttachAsync();
            return rig;
        }

        private DungeonWaveDirector NewDirector() =>
            new(Source, Content, Scheduler, Bus, _catalog, Rules.Value, new NpcSelector(NpcAuthority.Load()), Spawner, _schemas[3],
                clock: () => DateTimeOffset.FromUnixTimeMilliseconds(_now)) { GateRadii = new Dictionary<long, double> { [17831] = 12_706, [12273] = 12_706, [24706] = 12_706, [23828] = 14_000, [35776] = 14_000, [93650] = 12_706 } };

        /// <summary>A system whose only sites are those of one template with rooms.</summary>
        public CosmicSiteDirector NewSites(SiteTemplate template) => new(Source, Content, Scheduler, new SiteTemplates([template]), new StarAnchor(),
            new SolarSystemCatalog([new SolarSystemInfo(SystemId, "Test", 1, 1, -0.5)])) { Rooms = new SiteRooms(Director) };

        private sealed class StarAnchor : ISiteAnchors
        {
            public Task<IReadOnlyList<SiteAnchor>> OfAsync(int solarSystemId, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<SiteAnchor>>([new SiteAnchor(1, [0, 0, 0])]);
        }

        public CosmicSiteDirector? Sites { get; private set; }

        private async Task AttachAsync()
        {
            Sites = SiteTemplate is { } template ? NewSites(template) : null;
            Sites?.Attach(Content, Bus);
            await Director.AttachAsync();
            Bus.Subscribe("test.site.record", ["mod.test.site"], (context, _) =>
            {
                SiteEvents.Add(context.Event.Json().GetProperty("state").GetString()!);
                return Task.CompletedTask;
            });
            Bus.Subscribe("test.waves.record", ["content.dungeon.completed", "content.dungeon.failed", "content.dungeon.abandoned", "content.dungeon.expired"], (context, _) =>
            {
                lock (_completions)
                {
                    _completions.Add(new Completion(context.Event.Topic, context.Event.PayloadJson));
                }
                return Task.CompletedTask;
            });
            await Content.AttachAsync();
            await Bus.PumpAsync();
        }

        public void Advance(TimeSpan span) => _now += (long)span.TotalMilliseconds;

        /// <summary>A host restarted over the same schemas: new runtime objects, the same records.</summary>
        public async Task RestartAsync()
        {
            Scheduler = new DurableScheduler(Source, () => _now, null, _schemas[0]);
            Bus = new EventBus(Source, Scheduler, null, _schemas[1]);
            Content = new ContentRuntime(Source, Scheduler, Bus, _schemas[2]);
            Director = NewDirector();
            await AttachAsync();
        }

        /// <summary>The NPCs are destroyed: the simulation announces each as <c>npc.killed</c>, with the ship that died.</summary>
        public async Task KillAsync(IEnumerable<long> ships)
        {
            foreach (var ship in ships)
            {
                await Bus.PublishAsync("npc.killed", new { shipId = ship, solarSystemId = SystemId, characterId = Pilot, typeId = 0, profile = "test" });
            }
            await RunDueAndDeliverAsync();
        }

        /// <summary>Runs the due jobs (the content's deadlines, the spawns, the sweep) and delivers what they publish, until nothing is left.</summary>
        public async Task RunDueAndDeliverAsync()
        {
            for (var round = 0; round < 6; round++)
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

        public async ValueTask DisposeAsync()
        {
            foreach (var schema in _schemas)
            {
                await using var command = Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
            await Source.DisposeAsync();
        }
    }
}
