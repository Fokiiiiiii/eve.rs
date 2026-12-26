using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// An NPC that is destroyed leaves a wreck the host makes: an item in the solar system that holds what its loot table gave, put in space where the ship was with the pilot who dealt the
/// last blow as the one who may take it.
/// </summary>
public class NpcLootHostTests
{
    private static readonly SimWreckKind FrigateWreck = new(26506, "Caldari Frigate Wreck", 3117);
    private static readonly double[] Place = [1000.5, -20.25, 300];
    private static readonly double[] Facing = [0, 1, 0];

    [PgFact]
    public async Task The_killers_rules_scale_the_wreck_and_gross_bounty_once()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var system = session.GetInt("solarsystemid")!.Value;
        rig.Space.BountyMultiplier = (id, place) => id == character.CharacterId && place == system ? 2m : 1m;
        rig.Space.NpcWrecks!.LootMultiplier = (id, place) => id == character.CharacterId && place == system ? 1.5m : 1m;
        var spawn = await SpawnAsync(rig, session);
        rig.Sim.Say(Destroyed(spawn, character.ShipId));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any() && rig.Bounties.PendingAsync().Result.Count == 1);
        var wreck = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        Assert.Equal(10, Assert.Single(await rig.Items.InContainerAsync(wreck.WreckId)).Quantity);
        Assert.Equal(30_000m, Assert.Single(await rig.Bounties.PendingAsync()).Amount);
    }

    [PgFact]
    public async Task Placed_profiles_use_the_requested_position_and_cleanup_survives_lost_memory()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var profile = rig.Space.Npcs!.Authority.Profiles.First(p => p.ShipTypeId == 23245).Id;
        Assert.Null(await rig.Space.PlaceNpcAsync("test", system, "missing", Place, false, default));
        var ship = (await rig.Space.PlaceNpcAsync("test", system, profile, Place, false, default))!.Value;
        Assert.Equal(Place, rig.Sim.Heard.OfType<SimSpawn>().Single(s => s.Ship.ShipId == ship).Position);
        Assert.False(await rig.Space.RemovePlacedNpcAsync("another", ship, default));
        Assert.True(await rig.Space.RemovePlacedNpcAsync("test", ship, default));
        Assert.False(await rig.Space.RemovePlacedNpcAsync("test", ship, default));
        var second = (await rig.Space.PlaceNpcAsync("test", system, profile, Place, true, default))!.Value;
        Assert.NotEqual(Place, rig.Sim.Heard.OfType<SimSpawn>().Single(s => s.Ship.ShipId == second).Position.ToArray());
        await rig.Space.RestorePlacementCleanupAsync(rig.Scheduler);
        await rig.Scheduler.RunDueAsync();
        Assert.Contains(rig.Sim.Heard.OfType<SimRemoveSpawnedShip>(), r => r.ShipId == second);
        Assert.Empty(await rig.Bounties.PlacementsAsync(default));
    }

    private static async Task<(Rig Rig, Eve.Characters.Created Character, ClientSession Session)> InSpaceAsync(bool npcLoot = true)
    {
        var rig = await Rig.CreateAsync(npcLoot: npcLoot);
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Events.Of(session);
        return (rig, character, session);
    }

    private static async Task<SimSpawn> SpawnAsync(Rig rig, ClientSession session)
    {
        var report = await rig.Space.SpawnNpcsAsync(session, "Blood Visionary", 1, CancellationToken.None);
        Assert.Null(report.Error);
        return rig.Sim.Heard.OfType<SimSpawn>().Last();
    }

    /// <summary>The scene made no wreck (its id is 0): what the host is told of an NPC that asked for its wreck to be the host\'s.</summary>
    private static SimDestroyed Destroyed(SimSpawn spawn, long killerShip, long wreck = 0) =>
        new(1UL << 62, spawn.Ship.ShipId, wreck, Place, Facing, 47, killerShip, FrigateWreck);

    [PgFact]
    public async Task A_Pochven_gate_Damavik_leaves_one_lootable_wreck_even_if_the_death_is_replayed()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        await rig.UseBusAsync();
        var system = rig.Systems.Systems.First(row => row.RegionId == Pochven.PochvenRules.RegionId);
        Assert.Null(await rig.Space.RelocateAsync(session, system.Id, null, null, CancellationToken.None));
        var kill = new SimDestroyed(SpaceSessions.SimNpcSessionBase + 2, 980_100_000_002, 0, Place, Facing, 34, character.ShipId,
            new SimWreckKind(48373, "Triglavian Frigate Wreck", 3117), 52182, Pochven.PochvenRules.TriglavianCorporationId,
            SolarSystemId: system.Id, OccurredAtFiletime: Py.FileTimeFromUnixMs(rig.Now), SimulationOwned: true);

        rig.Sim.Say(kill);
        rig.Sim.Say(kill);
        for (var attempt = 0; attempt < 400 && !rig.Sim.Heard.OfType<SimPlaceWreck>().Any(); attempt++)
        {
            await rig.Bus!.PumpAsync();
            await Task.Delay(10);
        }

        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        Assert.False(placed.IsEmpty);
        Assert.Equal(character.CharacterId, placed.Credit.CharacterId);
        var loot = Assert.Single(await rig.Items.InContainerAsync(placed.WreckId));
        Assert.Equal((48121, 1L), (loot.TypeId, loot.Quantity));
    }

    [PgFact]
    public async Task An_npc_asks_for_its_wreck_to_be_the_hosts_only_when_the_host_has_loot_to_put_in_it()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        Assert.True((await SpawnAsync(rig, session)).Identity.HostWreck);

        var (plain, _, plainSession) = await InSpaceAsync(npcLoot: false);
        await using var __ = plain;
        Assert.False((await SpawnAsync(plain, plainSession)).Identity.HostWreck);
    }

    [PgFact]
    public async Task The_wreck_is_an_item_of_the_pilot_who_dealt_the_last_blow_with_what_the_table_gave_and_it_is_put_in_space_where_the_ship_was()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.Ships.SalvageRewardRoll = () => 0.99;
        var system = session.GetInt("solarsystemid")!.Value;
        var spawn = await SpawnAsync(rig, session);

        rig.Sim.Say(Destroyed(spawn, c.ShipId));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());

        var placed = rig.Sim.Heard.OfType<SimPlaceWreck>().Single();
        var wreck = (await rig.Items.GetAsync(placed.WreckId))!;
        Assert.Equal((FrigateWreck.TypeId, c.CharacterId, (long)system, 0, true), (wreck.TypeId, wreck.OwnerId, wreck.LocationId, wreck.Flag, wreck.Singleton));
        var held = Assert.Single(await rig.Items.InContainerAsync(wreck.Id));
        // the dice come out 0: the first type of the pool, the least of the quantities
        Assert.Equal((222, c.CharacterId, ItemFlags.Hangar, 7L, false), (held.TypeId, held.OwnerId, held.Flag, held.Quantity, held.Singleton));

        var character = (await rig.Characters.GetAsync(c.CharacterId))!;
        Assert.Equal((system, 186, spawn.Ship.ShipId, false), (placed.Scene.LocationId, placed.GroupId, placed.LauncherId, placed.IsEmpty));
        Assert.Equal(FrigateWreck, placed.Kind);
        Assert.Equal(new SimCredit(c.CharacterId, character.CorporationId, character.AllianceId ?? 0, character.FactionId ?? 0), placed.Credit);
        Assert.Equal(Place, placed.Position);
        Assert.Equal(Facing, placed.Direction);
        Assert.Equal(47.0, placed.Radius);
        Assert.NotNull(await rig.SpaceItems.GetAsync(placed.WreckId));
        var rewards = await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(placed.WreckId);
        Assert.NotNull(rewards);
        Assert.NotEmpty(rewards!);
        Assert.All(rewards!, reward => Assert.Equal("Salvaged Materials", rig.Statics.GroupName(rig.Statics.Type(reward.TypeId)!.GroupId)));
    }

    [PgFact]
    public async Task An_npc_wreck_can_be_restored_without_the_placement_listener_that_used_to_save_its_pose()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var spawn = await SpawnAsync(rig, session);
        rig.Space.FleetIdOfAsync = (_, _) => Task.FromResult<long?>(42);
        rig.Containers.Dispose();

        rig.Sim.Say(Destroyed(spawn, character.ShipId));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());
        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        var saved = Assert.IsType<Eve.Ships.SpaceItem>(await rig.SpaceItems.GetAsync(placed.WreckId));
        Assert.Equal(rig.Now + (long)SpaceContainers.CanLifetime.TotalMilliseconds, saved.ExpiresAtMs);

        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems, () => rig.Now);
        using var containers = new SpaceContainers(sim, rig.Ships, rig.Items, rig.SpaceItems,
            new Eve.Ships.PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events),
            rig.Statics, space, () => rig.Now);
        await containers.RestoreAsync(placed.Scene.LocationId);

        var restored = Assert.Single(sim.Heard.OfType<SimPlaceWreck>());
        Assert.Equal(placed.WreckId, restored.WreckId);
        Assert.Equal(placed.Credit, restored.Credit);
        Assert.Equal(42, restored.LootFleetId);
        Assert.Equal(placed.LauncherId, restored.LauncherId);
        Assert.Equal(Place, restored.Position);
        Assert.Equal(Facing, restored.Direction);
        Assert.Equal(47.0, restored.Radius);
        Assert.False(restored.IsEmpty);
        Assert.Single(await rig.Items.InContainerAsync(restored.WreckId));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_npc_wreck_allows_a_member_of_the_recorded_fleet_to_loot(bool takeAll)
    {
        var (rig, killer, session) = await InSpaceAsync();
        await using var cleanup = rig;
        var looter = await rig.NewCharacterAsync($"Test {Guid.NewGuid().ToString("N")[..8]}");
        var killerCorporation = (await rig.Characters.GetAsync(killer.CharacterId))!.CorporationId;
        await rig.Characters.SetCorporationAsync(looter.CharacterId, killerCorporation + 1);
        var looterSession = await rig.SessionAsync(looter, 2);
        var oid = await rig.BindShipAsync(looterSession);
        await rig.ShipCallAsync(looterSession, "Undock", oid, new PyLong(looter.ShipId), PyBool.False);
        await rig.BindBeyonceAsync(looterSession);
        rig.Sim.MeasureAnswer = 100;
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(killer.CharacterId);
        rig.Space.FleetIdOfAsync = store.FleetIdForCharacterAsync;
        var spawn = await SpawnAsync(rig, session);
        rig.Sim.Say(Destroyed(spawn, killer.ShipId));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());
        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        var loot = Assert.Single(await rig.Items.InContainerAsync(placed.WreckId));
        Assert.Equal(fleetId, placed.LootFleetId);

        async Task TakeAsync()
        {
            if (takeAll)
                Assert.True(await rig.Containers.MoveAllAsync(looterSession, [loot.Id], placed.WreckId,
                    looter.ShipId, CancellationToken.None));
            else
                Assert.NotNull(await rig.Containers.MoveAsync(looterSession, loot.Id, placed.WreckId,
                    looter.ShipId, null, CancellationToken.None));
        }

        var error = await Assert.ThrowsAsync<MachoWrappedException>(TakeAsync);
        Assert.Equal("SafetyActivated", error.Error.UserErrorMessage);
        Assert.True(await store.InviteAsync(fleetId, killer.CharacterId, looter.CharacterId,
            FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
        Assert.NotNull(await store.JoinAsync(fleetId, looter.CharacterId));
        await TakeAsync();
        Assert.Equal(looter.ShipId, (await rig.Items.GetAsync(loot.Id))!.LocationId);
    }

    [PgFact]
    public async Task A_module_dropped_by_an_npc_is_packaged_in_the_host_made_wreck()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.LootTable = new Eve.Npc.LootTable(
            "test_module_loot", "rule", 1, 1, 0, false, false, null, null,
            [new Eve.Npc.LootSelector("module", "", "special", [], [], [], [], 1, 1, 1)], true);
        var spawn = await SpawnAsync(rig, session);

        rig.Sim.Say(Destroyed(spawn, c.ShipId));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());

        var placed = rig.Sim.Heard.OfType<SimPlaceWreck>().Single();
        var dropped = Assert.Single(await rig.Items.InContainerAsync(placed.WreckId));
        Assert.Equal((3296, c.CharacterId, ItemFlags.Hangar, 1L, false),
            (dropped.TypeId, dropped.OwnerId, dropped.Flag, dropped.Quantity, dropped.Singleton));
    }

    [PgFact]
    public async Task A_table_that_gives_nothing_leaves_an_empty_wreck_and_the_pilot_is_still_paid_the_bounty()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        rig.Ships.SalvageRewardRoll = () => 0.0;
        rig.LootTable = null;
        var spawn = await SpawnAsync(rig, session);

        rig.Sim.Say(Destroyed(spawn, c.ShipId));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any() && rig.Bounties.PendingAsync().Result.Count == 1);

        var placed = rig.Sim.Heard.OfType<SimPlaceWreck>().Single();
        Assert.True(placed.IsEmpty);
        Assert.Empty(await rig.Items.InContainerAsync(placed.WreckId));
        var rewards = await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(placed.WreckId);
        Assert.NotNull(rewards);
        Assert.Empty(rewards!);
        Assert.Contains(Events.Of(session), e => e.Name == "OnBountyAddedToPayout");
    }

    [PgFact]
    public async Task A_wreck_nobody_may_claim_belongs_to_the_npcs_corporation_and_has_no_credit()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        var spawn = await SpawnAsync(rig, session);

        rig.Sim.Say(Destroyed(spawn, 0));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any());

        var placed = rig.Sim.Heard.OfType<SimPlaceWreck>().Single();
        Assert.Equal(new SimCredit(0, 0, 0, 0), placed.Credit);
        Assert.Equal(spawn.Ship.CorporationId, (int)(await rig.Items.GetAsync(placed.WreckId))!.OwnerId);
    }

    [PgFact]
    public async Task The_types_the_loot_is_drawn_from_are_read_once_and_a_read_that_failed_is_made_again_by_the_next_kill()
    {
        await using var rig = await Rig.CreateAsync();
        var reads = 0;
        var wrecks = new NpcWrecks(
            _ => rig.LootTable,
            async () =>
            {
                await Task.Yield();
                return ++reads == 1 ? throw new IOException("the database was away") : new Eve.Npc.NpcLoot(Rig.LootPool);
            },
            rig.Ships, () => 0);

        await Assert.ThrowsAsync<IOException>(() => wrecks.LeaveAsync(FrigateWreck.TypeId, "t", 1_000_125, 30100032));
        var made = await wrecks.LeaveAsync(FrigateWreck.TypeId, "t", 1_000_125, 30100032);
        await wrecks.LeaveAsync(FrigateWreck.TypeId, "t", 1_000_125, 30100032);

        Assert.Single(made.Contents);
        Assert.Equal(2, reads);
    }

    [PgFact]
    public async Task A_wreck_the_scene_made_is_left_as_it_is()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var spawn = await SpawnAsync(rig, session);

        rig.Sim.Say(Destroyed(spawn, c.ShipId, wreck: 4_300_000_000_000_001));
        await Rig.UntilAsync(() => rig.Bounties.PendingAsync().Result.Count == 1);

        Assert.Empty(rig.Sim.Heard.OfType<SimPlaceWreck>());
    }
}
