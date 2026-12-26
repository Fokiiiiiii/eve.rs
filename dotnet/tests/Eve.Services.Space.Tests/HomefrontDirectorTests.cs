using Eve.Content;
using Eve.Data;
using Eve.Dungeons;
using Eve.Events;
using Eve.Marshal;
using Eve.Npc;
using Eve.Scheduler;
using Eve.Services.Space.Homefront;
using Eve.Services.Space.Sites;
using Eve.Services.Space.Waves;
using Eve.Ships;
using Eve.Universe;
using Npgsql;
using Xunit;

namespace Eve.Services.Space.Tests;

/// <summary>The Homefront operations over the real content runtime, scheduler and event bus; only the space (pilots, ships, rocks, messages) and the wallet are fakes.</summary>
public sealed class HomefrontDirectorTests
{
    private const int AmarrSystem = 30_000_001, ExordiumSystem = 30_000_002;
    private const long AmarrDungeon = 10312, CaldariDungeon = 10387;
    private const long Miner = 91, Wingman = 92, Stranger = 93;

    [Fact]
    public void A_gate_reward_is_the_row_of_the_number_of_pilots_and_exordium_pays_by_its_own_table()
    {
        var catalog = HomefrontCatalog.Load();
        Assert.Equal(24, catalog.Operations.Count());
        var operation = catalog.Of(AmarrDungeon)!;
        var table = catalog.RewardOf(operation, 1);
        Assert.Equal([0L, 4_915_200, 12_000_000, 0], new[] { 0, 1, 5, 11 }.Select(table.Each));
        Assert.True(catalog.RewardOf(operation, HomefrontCatalog.ExordiumRegionId).Each(5) < table.Each(5));
        Assert.Equal([0, 500_003, 500_003, 0], new[] { (0.4, 500_003), (0.5, 500_003), (0.9, 500_008), (0.9, 500_010) }.Select(system => HomefrontCatalog.EmpireOf(system.Item1, system.Item2)));
    }

    [Fact]
    public void Universal_operations_use_local_employers_and_all_transit_profiles_resolve()
    {
        var catalog = HomefrontCatalog.Load();
        var authority = NpcAuthority.Load();
        var traffic = catalog.Of(10705)!;
        Assert.All(traffic.Roles, role =>
        {
            Assert.NotEmpty(role.Profiles);
            Assert.All(role.Profiles, id => Assert.NotNull(authority.Profile(id)));
        });
        foreach (var family in catalog.Operations.Where(operation => operation.Universal))
        {
            var employers = new HashSet<long>();
            foreach (var empire in new[] { 500_001, 500_002, 500_003, 500_004 })
            {
                var reward = catalog.RewardOf(family, 1, empire);
                var local = catalog.RewardOf(family, HomefrontCatalog.ExordiumRegionId, empire);
                Assert.True(employers.Add(reward.CorporationId));
                Assert.Equal(reward.CorporationId, local.CorporationId);
                Assert.Equal(reward.Each(family.MaxPilots), local.Each(family.MaxPilots) * 2);
                Assert.True(reward.Each(family.MaxPilots) > 0);
                Assert.Equal(0, reward.Each(family.MaxPilots + 1));
            }
        }
    }

    [Fact]
    public void Every_operation_has_a_gate_a_finite_clock_and_a_payable_schedule()
    {
        var catalog = HomefrontCatalog.Load();
        var dungeons = DungeonCatalog.LoadEmbedded();
        var selector = new NpcSelector(NpcAuthority.Load());
        Assert.True(HomefrontRules.Playable.SetEquals(catalog.Operations.Select(op => op.Family)));
        foreach (var op in catalog.Operations)
        {
            var dungeon = Assert.IsType<DungeonFound>(dungeons.GetDungeon(op.DungeonId)).Dungeon;
            Assert.Contains(dungeon.Rooms, room => room.Key == op.RoomKey);
            Assert.NotEmpty(dungeon.Gates);
            var state = new HomefrontState { ElapsedMs = op.DurationMs };
            if (op.Family != HomefrontRules.ArtifactRecovery)
                Assert.NotNull(HomefrontRules.OutcomeOf(state, op));
            else
            {
                for (var wave = 1; wave <= HomefrontRules.FinalWave; wave++)
                {
                    Assert.NotNull(selector.SelectExact(dungeon.Waves.Single(w => w.WaveIndex == wave).SpawnQuery!));
                    foreach (var empire in new[] { 500_001, 500_002, 500_003, 500_004 })
                    {
                        var table = catalog.RewardOf(op, 1, empire);
                        var reward = catalog.WaveReward(table.CorporationId, wave);
                        Assert.Equal(table.CorporationId, reward.CorporationId);
                        Assert.All(Enumerable.Range(1, op.MaxPilots), count => Assert.True(reward.Each(count) > 0));
                        if (wave > 3)
                            Assert.True(reward.Each(1) > catalog.WaveReward(table.CorporationId, wave - 3).Each(1));
                    }
                }
            }
        }
        var research = catalog.Of(10713)!;
        Assert.Equal(30, research.SalvageTargets.Select(w => (w.Offset[0], w.Offset[1], w.Offset[2])).Distinct().Count());
        Assert.All(research.SalvageTargets, w => Assert.InRange(Math.Sqrt(w.Offset.Sum(x => x * x)), 1, research.PocketRadius));
    }

    [Fact]
    public void A_missing_final_kill_cannot_extend_the_dread_deadline_indefinitely()
    {
        var op = HomefrontCatalog.Load().Of(10320)!;
        var state = new HomefrontState { TargetId = 1, Shots = HomefrontRules.TotalShots, ElapsedMs = op.DurationMs };
        Assert.Null(HomefrontRules.OutcomeOf(state, op));
        state.ElapsedMs += 60_000;
        Assert.Equal(HomefrontRules.Deadline, HomefrontRules.OutcomeOf(state, op));
    }

    [Fact]
    public void Artifact_waves_require_each_current_rock_and_keep_the_escape_clock_across_restart()
    {
        var op = HomefrontCatalog.Load().Of(10346)!;
        Assert.Equal(12, op.Rocks.Count);
        var state = new HomefrontState();
        HomefrontRules.Start(state, op, 1, 1);
        Assert.Equal(90_000, state.PhaseEndMs);
        for (var wave = 1; wave <= 9; wave++)
        {
            state.ElapsedMs = state.PhaseEndMs;
            Assert.True(HomefrontRules.AdvanceArtifact(state));
            Assert.Equal(wave, state.Wave);
            Assert.NotNull(state.Weather);
            Assert.Equal((wave - 1) / 3 + 1, HomefrontRules.Stage(wave));
            Assert.Equal(wave <= 3 ? 180_000 : wave <= 6 ? 150_000 : 120_000, state.PhaseEndMs - state.ElapsedMs);
            state.ArtifactRocks = Enumerable.Range(1, 12).ToDictionary(i => (long)wave * 100 + i, _ => 30L);
            var tracking = HomefrontValues.Of(state, op, state.ElapsedMs);
            Assert.IsType<PyDict>(tracking.Entries.Single(pair => pair.Key == new PyStr("asteroid_target")).Value);
            Assert.False(HomefrontRules.MineArtifact(state, 1, Stranger, 0));
            foreach (var rock in state.ArtifactRocks.Keys.ToArray())
            {
                Assert.True(HomefrontRules.MineArtifact(state, rock, Miner, 20));
                Assert.False(HomefrontRules.MineArtifact(state, rock, Stranger, 22));
                Assert.True(HomefrontRules.MineArtifact(state, rock, Wingman, 0));
                Assert.False(HomefrontRules.MineArtifact(state, rock, Stranger, 0));
            }
            state.ElapsedMs = state.PhaseEndMs;
            Assert.False(HomefrontRules.AdvanceArtifact(state));
            Assert.Equal(wave < 9 ? "Cooldown" : "SuccessEscape", state.Phase);
            Assert.Null(HomefrontRules.OutcomeOf(state, op));
        }
        var restored = System.Text.Json.JsonSerializer.Deserialize<HomefrontState>(System.Text.Json.JsonSerializer.Serialize(state))!;
        restored.ElapsedMs += 60_000;
        Assert.Equal(HomefrontRules.Done, HomefrontRules.OutcomeOf(restored, op));
        Assert.Equal([Miner, Wingman], HomefrontRules.Recipients(restored, op, [Miner, Wingman, Stranger]));
        state = new HomefrontState { Phase = "Wave", Wave = 1, PhaseEndMs = 1, ElapsedMs = 1, ArtifactRocks = { [5] = 1 } };
        Assert.Equal(HomefrontRules.RocksLeft, HomefrontRules.OutcomeOf(state, op));
    }

    [Fact]
    public void Artifact_failure_keeps_the_field_until_evacuation_and_cannot_restart_or_pay()
    {
        var op = HomefrontCatalog.Load().Of(10346)!;
        var state = new HomefrontState { StartedMs = 1, Phase = "Wave", Wave = 1, PhaseEndMs = 10, ElapsedMs = 10, ArtifactRocks = { [7] = 1 } };
        Assert.True(HomefrontRules.WithinField([1, 2, 3], [1, 45_002, 3]));
        Assert.False(HomefrontRules.WithinField([1, 2, 3], [1, 45_003, 3]));
        Assert.False(HomefrontRules.AdvanceArtifact(state));
        Assert.True(HomefrontRules.FieldActive(state));
        Assert.Null(HomefrontRules.OutcomeOf(state, op));
        Assert.Equal(new PyStr("FailureTimeout"), HomefrontValues.Of(state, op, 10).Entries.Single(pair => pair.Key == new PyStr("dungeon_state")).Value);
        var restored = System.Text.Json.JsonSerializer.Deserialize<HomefrontState>(System.Text.Json.JsonSerializer.Serialize(state))!;
        Assert.True(HomefrontRules.MineArtifact(restored, 7, Miner, 0));
        Assert.False(HomefrontRules.FieldActive(restored));
        Assert.Empty(HomefrontRules.Recipients(restored, op, [Miner]));
        Assert.Equal(HomefrontRules.RocksLeft, HomefrontRules.OutcomeOf(restored, op));
        state.ElapsedMs = state.PhaseEndMs;
        Assert.False(HomefrontRules.AdvanceArtifact(state));
        Assert.Equal(HomefrontRules.RocksLeft, HomefrontRules.OutcomeOf(state, op));
    }

    [Fact]
    public void The_final_escape_brings_one_drifter_and_never_opens_another_wave()
    {
        var op = HomefrontCatalog.Load().Of(10346)!;
        var state = new HomefrontState { Phase = "SuccessEscape", Wave = 9, PhaseEndMs = 10, ElapsedMs = 10 };
        Assert.False(HomefrontRules.AdvanceArtifact(state));
        Assert.False(HomefrontRules.AdvanceArtifact(state));
        var ship = Assert.Single(state.Ships);
        Assert.Equal(77702, NpcAuthority.Load().Profile(ship.Role)!.ShipTypeId);
        Assert.Null(HomefrontRules.OutcomeOf(state, op));
        ship.ShipId = 999;
        Assert.True(HomefrontRules.Destroyed(state, op, ship.ShipId, []));
        Assert.Equal(HomefrontRules.Done, HomefrontRules.OutcomeOf(state, op));
        Assert.Equal(9, state.Wave);
    }

    [Fact]
    public void Cache_health_and_loot_survive_restart_and_destruction_is_consumed_once()
    {
        var op = HomefrontCatalog.Load().Of(10346)!;
        var state = new HomefrontState { Caches = [new HomefrontCache(101, 49661, [1, 2, 3], [new WreckContent(48121, 3, false)])] };
        var hit = new HomefrontChange(AmarrSystem, 101, Miner, 500, 1, new Eve.Space.SimCondition(0.5, 0, 0, 1));
        Assert.True(HomefrontRules.Changed(state, op, hit));
        var restored = System.Text.Json.JsonSerializer.Deserialize<HomefrontState>(System.Text.Json.JsonSerializer.Serialize(state))!;
        var cache = Assert.Single(restored.Caches);
        Assert.Equal(0.5, cache.Health.Damage);
        Assert.Equal(3, Assert.Single(cache.Loot).Quantity);
        Assert.True(HomefrontRules.Destroyed(restored, op, 101, [(Miner, 500)]));
        Assert.False(HomefrontRules.Destroyed(restored, op, 101, [(Miner, 500)]));
        Assert.True(cache.Destroyed);
        Assert.Empty(restored.Work);
    }

    [Fact]
    public void Research_requires_thirty_distinct_site_wrecks_and_pays_only_salvagers()
    {
        var op = HomefrontCatalog.Load().Of(10713)!;
        var state = new HomefrontState();
        HomefrontRules.Start(state, op, 1, 1);
        state.ResearchWrecks = [.. Enumerable.Range(1, 30).Select(i => (long)i)];
        var values = HomefrontValues.Of(state, op, 1);
        var target = Assert.IsType<PyDict>(values.Entries.Single(pair => pair.Key == new PyStr("target")).Value);
        Assert.Equal(new PyInt(op.SalvageTargets[0].TypeId), Assert.Single(target.Entries).Value);
        state.Ships[0].ShipId = 101;
        HomefrontRules.Destroyed(state, op, 101, [(Stranger, 5_000)]);
        state.Nodes.Single().ItemId = 102;
        Assert.True(HomefrontRules.Hack(state, state.Nodes.Single(), Stranger));
        Assert.False(HomefrontRules.Hack(state, state.Nodes.Single(), Stranger));
        Assert.True(HomefrontRules.Destroyed(state, op, 102, [(Stranger, 5_000)]));
        Assert.False(HomefrontRules.Destroyed(state, op, 102, [(Stranger, 5_000)]));
        Assert.Equal(new PyStr("Hacked"), HomefrontValues.Of(state, op, 1).Entries.Single(p => p.Key == new PyStr("dungeon_state")).Value);
        Assert.False(HomefrontRules.Salvaged(state, 31, Stranger));
        for (var i = 1; i <= 29; i++)
        {
            Assert.True(HomefrontRules.Salvaged(state, i, Miner));
            Assert.False(HomefrontRules.Salvaged(state, i, Stranger));
        }
        Assert.Null(HomefrontRules.OutcomeOf(state, op));
        var restored = System.Text.Json.JsonSerializer.Deserialize<HomefrontState>(System.Text.Json.JsonSerializer.Serialize(state))!;
        Assert.True(HomefrontRules.Salvaged(restored, 30, Wingman));
        Assert.Equal(HomefrontRules.Done, HomefrontRules.OutcomeOf(restored, op));
        Assert.Equal([Miner, Wingman], HomefrontRules.Recipients(restored, op, [Miner, Wingman, Stranger]));
        state.ElapsedMs = op.DurationMs;
        Assert.Equal(HomefrontRules.Deadline, HomefrontRules.OutcomeOf(state, op));
    }

    [Fact]
    public async Task Traffic_counts_distinct_civilians_and_only_live_smugglers_can_escape()
    {
        var op = HomefrontCatalog.Load().Of(10705)!;
        var state = new HomefrontState();
        HomefrontRules.Start(state, op, 1, 1);
        for (var i = 1; i <= 3; i++)
        {
            var civilian = new HomefrontShip { Role = HomefrontRules.Civilian, ShipId = i, LeavesMs = 90_000 };
            state.Ships.Add(civilian);
            Assert.True(HomefrontRules.Changed(state, op, new HomefrontChange(1, i, Miner, 0, 0, null)));
            HomefrontRules.Destroyed(state, op, i, [(Miner, 1_500)]);
            Assert.Equal(i, state.CiviliansHarmed);
        }
        state.Outcome = HomefrontRules.OutcomeOf(state, op);
        Assert.Equal(HomefrontRules.CivilianLoss, state.Outcome);
        Assert.Equal(new PyStr("FailureCivilians"), HomefrontValues.Of(state, op, 1).Entries.Single(p => p.Key == new PyStr("dungeon_state")).Value);
        Assert.Equal(6, state.Ships.Count(s => s.Role == "cutter"));
        Assert.Empty(HomefrontRules.Recipients(state, op, [Miner]));
        state = new HomefrontState { StartedMs = 1 };
        for (var i = 1; i <= 6; i++)
            state.Ships.Add(new HomefrontShip { Role = HomefrontRules.Smuggler, ShipId = i, LeavesMs = 90_000 });
        HomefrontRules.Destroyed(state, op, 1, [(Miner, 1_000)]);
        Assert.Equal([Miner], HomefrontRules.Recipients(state, op, [Miner]));
        state.ElapsedMs = 90_000;
        Assert.Equal(5, (await HomefrontRules.DepartAsync(state, _ => true, _ => Task.FromResult(true))).Count);
        Assert.Empty(await HomefrontRules.DepartAsync(state, _ => true, _ => Task.FromResult(true)));
        state.Outcome = HomefrontRules.OutcomeOf(state, op);
        Assert.Equal(HomefrontRules.EscapeLoss, state.Outcome);
        Assert.Equal(new PyStr("FailureSmugglers"), HomefrontValues.Of(state, op, 1).Entries.Single(p => p.Key == new PyStr("dungeon_state")).Value);
        Assert.Equal(HomefrontRules.Done, HomefrontRules.OutcomeOf(new HomefrontState { ElapsedMs = op.DurationMs }, op));
    }

    [Fact]
    public void A_rift_requires_five_simultaneously_drained_arrays_and_credits_only_effective_drain()
    {
        var op = HomefrontCatalog.Load().Of(10714)!;
        var state = new HomefrontState();
        HomefrontRules.Start(state, op, 1, 1);
        Assert.Equal(5, state.Arrays.Count);
        for (var i = 0; i < state.Arrays.Count; i++)
            state.Arrays[i].ItemId = i + 1;
        void Change(long item, long who, double fraction) =>
            Assert.True(HomefrontRules.Changed(state, op, new HomefrontChange(AmarrSystem, item, who, fraction, 1, Eve.Space.SimCondition.Full)));
        for (var id = 1; id <= 5; id++)
            Change(id, Miner, -1);
        Assert.Equal(HomefrontRules.Done, HomefrontRules.OutcomeOf(state, op));
        Change(1, Stranger, -1);
        Change(1, Wingman, 0.2);
        Assert.Null(HomefrontRules.OutcomeOf(state, op));
        Assert.Equal([Miner], HomefrontRules.Recipients(state, op, [Miner, Stranger, Wingman]));
        Assert.Equal(new PyReal(20), HomefrontValues.Of(state, op, 1).Entries.Single(p => p.Key == new PyStr("current_a")).Value);
        HomefrontRules.Recharge(state, 5_000);
        Assert.True(state.Arrays[0].Charge > 0.2);
        state.ElapsedMs = op.DurationMs;
        Assert.Equal(HomefrontRules.Deadline, HomefrontRules.OutcomeOf(state, op));
    }

    [Fact]
    public void Siege_and_lance_use_the_client_effects_and_the_remaining_operation_time()
    {
        var catalog = HomefrontCatalog.Load();
        var state = new HomefrontState { DreadId = 11, TargetId = 12, ElapsedMs = 15_000, SiegeUntilMs = 90_000 };
        foreach (var (id, empire) in new[] { (10320, "Amarr"), (10381, "Caldari"), (10383, "Gallente"), (10384, "Minmatar") })
        {
            var operation = catalog.Of(id)!;
            var fx = HomefrontValues.DreadEffects(state, operation, null, 50_000).ToArray();
            Assert.Equal(2, fx.Length);
            Assert.Equal(new PyStr("effects.SiegeMode"), fx[0][5]);
            Assert.Equal(new PyInt(75_000), fx[0][9]);
            Assert.Equal(new PyLong(12), fx[1][3]);
            Assert.Equal(new PyStr("effects.SuperWeaponLance" + empire), fx[1][5]);
            Assert.Equal(new PyInt(5_000), fx[1][9]);
            Assert.Empty(HomefrontValues.DreadEffects(state, operation, state.Shots, 50_000));
            Assert.Single(HomefrontValues.DreadEffects(state, operation, state.Shots - 1, 50_000));
        }
        state.SiegeUntilMs = null;
        var stop = Assert.Single(HomefrontValues.DreadEffects(state, catalog.Of(10320)!, 8, 50_000));
        Assert.Equal(new PyInt(0), stop[7]);
    }

    [Theory]
    [InlineData(10381)]
    [InlineData(10346)]
    public void The_room_landing_and_its_objectives_share_a_grid_even_near_a_grid_edge(long dungeonId)
    {
        const double gridSize = 7_864_320;
        var operation = HomefrontCatalog.Load().Of(dungeonId)!;
        var dungeon = ((DungeonFound)DungeonCatalog.LoadEmbedded().GetDungeon(dungeonId)).Dungeon;
        double[] candidate = [gridSize, 10_000, -1_000_000];
        var center = DungeonRoomLayout.Build(dungeon, candidate, new Dictionary<long, double>()).Room(operation.RoomKey)!.Anchor;
        candidate = [candidate[0] - center[0] + gridSize - 2, candidate[1] - center[1] - 2, candidate[2] - center[2] - gridSize + 2];

        var origin = HomefrontDirector.PlaceOnGrid(candidate, dungeon, operation);
        var room = DungeonRoomLayout.Build(dungeon, origin, new Dictionary<long, double>()).Room(operation.RoomKey)!;
        var offsets = operation.Rocks.Select(rock => rock.Offset)
            .Concat(operation.Objectives.Select(target => target.Offset));
        if (operation.DreadTypeId > 0)
            offsets = offsets.Append(operation.DreadOffset ?? [0, 0, 0]);
        var landingGrid = room.EntryPoint.Select(axis => Math.Floor(axis / gridSize)).ToArray();

        Assert.All(offsets, offset =>
            Assert.Equal(landingGrid, room.Anchor.Zip(offset, (axis, delta) => Math.Floor((axis + delta) / gridSize)).ToArray()));
    }

    [PgFact]
    public async Task A_gate_used_between_ticks_announces_both_rooms_and_the_initial_objective_values_in_order()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.DreadAssault);
        var (instance, state) = await rig.OperationAsync(AmarrSystem);
        var dungeon = ((DungeonFound)DungeonCatalog.LoadEmbedded().GetDungeon(state.DungeonId)).Dungeon;
        var layout = DungeonRoomLayout.Build(dungeon, state.Origin, rig.Director.GateRadii);
        var entry = layout.Rooms.Single(room => room.Index == 0);
        var objective = layout.Rooms.Single(room => room.Index == 1);

        await rig.Director.EnteredAsync(instance, Miner, CancellationToken.None, entry);
        var pocket = Assert.Single(await rig.Director.PocketsAsync(), candidate => candidate.InstanceId == instance);
        Assert.Single(rig.Space.Messages, message => message.CharacterId == Miner);
        rig.Director.GateArrived(Miner, pocket, entry, objective);
        Assert.Equal(2, rig.Space.Messages.Count(message => message.CharacterId == Miner));
        rig.Space.Pilots[AmarrSystem] = [new HomefrontPilot(Miner, objective.EntryPoint)];
        await rig.TickAsync();

        var messages = rig.Space.Messages.Where(message => message.CharacterId == Miner).ToArray();
        Assert.Collection(messages,
            entering =>
            {
                Assert.Equal(("OnEnteringDungeonRoom", "shipid"), (entering.Name, entering.IdType));
                Assert.Equal(new PyInt(entry.RoomId!.Value), entering.Args[1]);
                Assert.Empty(Assert.IsType<PyDict>(entering.Args[4]).Entries);
            },
            entering =>
            {
                Assert.Equal(("OnEnteringDungeonRoom", "shipid"), (entering.Name, entering.IdType));
                Assert.Equal(5, entering.Args.Length);
                Assert.Equal(new PyInt(state.DungeonId), entering.Args[0]);
                Assert.Equal(new PyInt(objective.RoomId!.Value), entering.Args[1]);
                Assert.Equal(objective.Anchor, Assert.IsType<PyTuple>(entering.Args[2]).Items.Select(value => Assert.IsType<PyReal>(value).Value).ToArray());
                Assert.Equal(new PyInt(instance), entering.Args[3]);
            },
            update =>
            {
                Assert.Equal(("OnDungeonValues", "charid"), (update.Name, update.IdType));
                Assert.Equal(new PyInt(state.DungeonId), update.Args[0]);
                Assert.Empty(Assert.IsType<PyDict>(messages[1].Args[4]).Entries);
                var values = Assert.IsType<PyDict>(update.Args[1]).Entries.ToDictionary(field => Assert.IsType<PyStr>(field.Key).Value, field => field.Value);
                var timer = Assert.IsType<PyDict>(values["timer"]).Entries.ToDictionary(field => Assert.IsType<PyStr>(field.Key).Value, field => Assert.IsType<PyLong>(field.Value).Value);
                Assert.Equal(1_200_000L * 10_000L, timer["end_time"] - timer["start_time"]);
                var target = Assert.IsType<PyDict>(values["charge_target"]).Entries.ToDictionary(field => Assert.IsType<PyStr>(field.Key).Value, field => Assert.IsType<PyInt>(field.Value).Value);
                Assert.Contains(target["item_id"], rig.Spawner.Alive);
                Assert.Equal((long)HomefrontCatalog.Load().Of(state.DungeonId)!.DreadTypeId, target["type_id"]);
            });
    }

    [PgFact]
    public async Task A_mined_out_rock_pays_once_those_who_took_part_and_are_there()
    {
        await using var rig = await HomefrontRig.CreateAsync();
        var (instance, state) = await rig.OperationAsync(AmarrSystem);
        Assert.Null(state.StartedMs);
        Assert.Empty(rig.Spawner.Alive);

        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        state = (await rig.OperationAsync(AmarrSystem)).State;
        Assert.NotNull(state.StartedMs);
        Assert.Equal(15, rig.Spawner.Alive.Count);
        Assert.Equal(rig.Spawner.Alive.Order(), state.Ships.Select(ship => ship.ShipId).Order());
        Assert.Equal(5_000, state.RockUnits);
        Assert.Contains(rig.Space.Told, told => told is (Miner, "OnEnteringDungeonRoom"));

        // the wingman shoots a hostile, which is replaced after its time; the stranger only watches
        var dead = state.Ships[0].ShipId;
        await rig.KillAsync(AmarrSystem, dead, Wingman, 5_000);
        await rig.TickAsync();
        Assert.Equal(14, rig.Spawner.Alive.Count);
        for (var step = 0; step < 6; step++)
            await rig.TickAsync();
        Assert.Equal(15, rig.Spawner.Alive.Count);

        await rig.MineAsync(AmarrSystem, state.RockId, Miner, 2_000);
        Assert.Empty(rig.Paid);
        await rig.MineAsync(AmarrSystem, state.RockId, Miner, 0);
        Assert.Equal([(Miner, 6_144_000L), (Wingman, 6_144_000L)], rig.Paid.Select(pay => (pay.CharacterId, pay.Amount)));
        Assert.All(rig.Paid, pay => Assert.Equal((1_000_082L, instance), (pay.CorporationId, pay.InstanceId)));
        Assert.Contains(rig.Space.Told, told => told is (Stranger, "OnIncomingTransmission"));

        // the hostiles and the rock are gone, nothing is paid again, and another operation takes the place
        await rig.TickAsync();
        Assert.Empty(rig.Spawner.Alive);
        Assert.Contains(instance, rig.Space.Removed);
        Assert.Equal(2, rig.Paid.Count);
        await rig.TickAsync(HomefrontDirector.Refill);
        Assert.NotEqual(instance, (await rig.OperationAsync(AmarrSystem)).Instance);
    }

    [PgFact]
    public async Task A_raid_is_complete_when_the_freight_of_four_haulers_is_in_the_container()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.Raid);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        Assert.Equal(11, rig.Spawner.Alive.Count);
        long Hauler(HomefrontState state) => Assert.Single(state.Ships, ship => ship.Role == HomefrontRules.Hauler).ShipId;
        var state = (await rig.OperationAsync(AmarrSystem)).State;
        var first = Hauler(state);
        Assert.NotEqual(0, state.ContainerId);

        // only a hauler's wreck has the freight
        Assert.Equal((HomefrontRules.FreightTypeId, 1L), Assert.Single((await rig.Director.CargoOfAsync(AmarrSystem, first, default)).Select(item => (item.TypeId, item.Quantity))));
        Assert.Empty(await rig.Director.CargoOfAsync(AmarrSystem, state.Ships.First(ship => ship.Role != HomefrontRules.Hauler).ShipId, default));

        var departure = Assert.Single(state.Ships, ship => ship.Role == HomefrontRules.Hauler).LeavesMs;
        Assert.Equal(HomefrontRules.HaulerStayMs, departure);
        rig.Space.TackledHaulers.Add(first);
        for (var step = 0; step < 17; step++)
            await rig.TickAsync();
        Assert.Contains(first, rig.Spawner.Alive);
        Assert.Empty(rig.Space.HaulerWarpChecks);
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(new[] { first, first }, rig.Space.HaulerWarpChecks);
        Assert.Contains(first, rig.Spawner.Alive);
        var held = (await rig.OperationAsync(AmarrSystem)).State;
        Assert.Equal(departure, Assert.Single(held.Ships, ship => ship.Role == HomefrontRules.Hauler).LeavesMs);

        rig.Space.TackledHaulers.Remove(first);
        await rig.TickAsync();
        Assert.DoesNotContain(first, rig.Spawner.Alive);
        Assert.Equal(0, Hauler((await rig.OperationAsync(AmarrSystem)).State));
        Assert.Equal(10, rig.Spawner.Alive.Count);
        for (var step = 0; step < 14; step++)
            await rig.TickAsync();
        Assert.Equal(10, rig.Spawner.Alive.Count);
        await rig.TickAsync();
        Assert.Equal(11, rig.Spawner.Alive.Count);

        // a hauler that is destroyed is replaced after the same time
        await rig.KillAsync(AmarrSystem, Hauler((await rig.OperationAsync(AmarrSystem)).State), Wingman, 5_000);
        for (var step = 0; step < 14; step++)
            await rig.TickAsync();
        Assert.Equal(0, Hauler((await rig.OperationAsync(AmarrSystem)).State));
        await rig.TickAsync();
        Assert.NotEqual(0, Hauler((await rig.OperationAsync(AmarrSystem)).State));

        rig.Space.Freight.Add((Miner, 3));
        await rig.TickAsync();
        Assert.Equal(3, (await rig.OperationAsync(AmarrSystem)).State.Delivered);
        Assert.Empty(rig.Paid);
        rig.Space.Freight.Add((Miner, 1));
        await rig.TickAsync();
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal([Miner, Wingman], rig.Paid.Select(pay => pay.CharacterId));
        Assert.Contains(instance, rig.Space.Removed);
        Assert.Empty(rig.Spawner.Alive);
    }

    [PgFact]
    public async Task An_operation_goes_on_after_a_restart_and_the_time_the_host_was_down_does_not_count()
    {
        await using var rig = await HomefrontRig.CreateAsync();
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner);
        await rig.TickAsync();
        await rig.TickAsync();
        var before = (await rig.OperationAsync(AmarrSystem)).State;
        await rig.MineAsync(AmarrSystem, before.RockId, Miner, 1_000);

        rig.Advance(TimeSpan.FromHours(2));
        rig.Spawner.Alive.Clear(); // the scene is made anew
        await rig.RestartAsync();
        await rig.TickAsync();

        var (same, after) = await rig.OperationAsync(AmarrSystem);
        Assert.Equal((instance, before.RockId, 1_000L), (same, after.RockId, after.RockUnits));
        Assert.InRange(after.ElapsedMs - before.ElapsedMs, 1, 2 * HomefrontRules.MaximumStepMs);
        Assert.Equal(15, rig.Spawner.Alive.Count);
        await rig.MineAsync(AmarrSystem, after.RockId, Miner, 0);
        Assert.Equal((Miner, 4_915_200L), Assert.Single(rig.Paid.Select(pay => (pay.CharacterId, pay.Amount))));
    }

    [PgFact]
    public async Task An_operation_left_alone_or_out_of_time_fails_and_pays_nobody()
    {
        await using var rig = await HomefrontRig.CreateAsync();
        var (left, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, left, Miner);
        await rig.TickAsync();
        rig.Space.Pilots.Clear();
        for (var step = 0; step < 14; step++)
            await rig.TickAsync();
        Assert.Equal(HomefrontRules.Abandoned, await rig.OutcomeAsync(left));

        var (late, state) = await rig.OperationAsync(ExordiumSystem);
        rig.Place(ExordiumSystem, late, Miner);
        await rig.TickAsync();
        await rig.MineAsync(ExordiumSystem, (await rig.OperationAsync(ExordiumSystem)).State.RockId, Miner, 1);
        for (var step = 0; step < 122 && await rig.OutcomeAsync(late) is null; step++)
            await rig.TickAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HomefrontRules.Deadline, await rig.OutcomeAsync(late));
        Assert.Empty(rig.Paid);
    }

    [PgFact]
    public async Task An_operation_is_the_fleets_of_its_first_pilot()
    {
        await using var rig = await HomefrontRig.CreateAsync();
        (rig.Fleets[Miner], rig.Fleets[Wingman]) = (5, 5);
        var (amarr, _) = await rig.OperationAsync(AmarrSystem);
        var (exordium, _) = await rig.OperationAsync(ExordiumSystem);
        foreach (var instance in new[] { amarr, exordium })
        {
            Assert.Null(await rig.Director.RefusalAsync(instance, Stranger, default));
            await rig.Director.EnteredAsync(instance, Miner, default);
            Assert.Null(await rig.Director.RefusalAsync(instance, Miner, default));
            Assert.Null(await rig.Director.RefusalAsync(instance, Wingman, default));
        }
        // in Exordium nobody else comes in; elsewhere one who does is a suspect, if the safety allows it
        Assert.NotNull(await rig.Director.RefusalAsync(exordium, Stranger, default));
        Assert.Null(await rig.Director.RefusalAsync(amarr, Stranger, default));
        await rig.Director.EnteredAsync(amarr, Wingman, default);
        Assert.Empty(rig.Suspects);
        await rig.Director.EnteredAsync(amarr, Stranger, default);
        Assert.Equal([Stranger], rig.Suspects);
        rig.SafetyOn = true;
        Assert.NotNull(await rig.Director.RefusalAsync(amarr, Stranger, default));
    }

    [Fact]
    public void Homefront_objectives_follow_the_operation_clock_and_only_credit_effective_work()
    {
        var catalog = HomefrontCatalog.Load();
        var authority = NpcAuthority.Load();
        foreach (var operation in catalog.Operations.Where(op => op.Family is "emergency_aid" or "suspicious_signal" or "dread_assault"))
        {
            Assert.True(operation.Target.TypeId > 0);
            Assert.All(operation.Roles.SelectMany(role => role.Profiles), id => Assert.Contains(authority.Profiles, p => p.Id == id));
        }
        var dreadTypes = catalog.Operations.Where(op => op.Family == HomefrontRules.DreadAssault).Select(op => op.DreadTypeId).ToArray();
        Assert.Equal(4, dreadTypes.Distinct().Count());
        Assert.All(dreadTypes, type => Assert.True(type > 0));
        var aid = catalog.Of(10238)!;
        var signal = catalog.Of(10309)!;
        var assault = catalog.Of(10320)!;
        var state = new HomefrontState { TargetId = 1 };
        HomefrontRules.Start(state, aid, 0, 0);
        state.ElapsedMs = 525_000;
        HomefrontRules.Progress(state, aid);
        HomefrontRules.Progress(state, aid);
        Assert.IsType<PyList>(Field("protect_target", aid));
        PyValue Field(string name, HomefrontOperation operation) =>
            HomefrontValues.Of(state, operation, state.ElapsedMs).Entries.Single(pair => pair.Key == new PyStr(name)).Value;
        Assert.Equal(8, state.Ships.Count(ship => ship.Role == "objectiveAttacker"));
        Assert.True(HomefrontRules.Changed(state, aid, new HomefrontChange(AmarrSystem, 1, 0, 0, 2, new Eve.Space.SimCondition(0, 0, 0.3, 1))));
        Assert.True(HomefrontRules.Changed(state, aid, new HomefrontChange(AmarrSystem, 1, 0, 0, 1, Eve.Space.SimCondition.Full)));
        Assert.Equal(0.3, state.Health.ShieldCharge);
        var change = SpaceSessions.DecodeObjectiveChange(MarshalCodec.Encode(Py.Tuple(new PyInt(AmarrSystem), new PyLong(1),
            new PyInt(Miner), new PyReal(999), new PyLong(3), new PyReal(0), new PyReal(0), new PyReal(0.5))));
        Assert.True(HomefrontRules.Changed(state, aid, change));
        Assert.Equal(0.5, state.Health.ShieldCharge);
        Assert.Empty(HomefrontRules.Recipients(state, aid, [Miner]));
        HomefrontRules.Repaired(state, aid, Miner, 1);
        Assert.Equal([Miner], HomefrontRules.Recipients(state, aid, [Miner]));
        state.ElapsedMs = aid.DurationMs;
        Assert.Equal(HomefrontRules.Done, HomefrontRules.OutcomeOf(state, aid));
        HomefrontRules.Destroyed(state, aid, 1, []);
        Assert.Equal(HomefrontRules.Lost, HomefrontRules.OutcomeOf(state, aid));

        state = new HomefrontState { TargetId = 1 };
        HomefrontRules.Start(state, signal, 0, 0);
        Assert.False(HomefrontRules.Vulnerable(state));
        foreach (var node in state.Nodes)
            Assert.True(HomefrontRules.Hack(state, node, Miner));
        Assert.True(HomefrontRules.Vulnerable(state));
        Assert.Equal(new PyStr("Vulnerable"), Field("dungeon_state", signal));
        Assert.IsType<PyDict>(Field("node_c_timer", signal));
        Assert.IsType<PyList>(Field("destroy_target", signal));
        Assert.False(HomefrontRules.Hack(state, state.Nodes[0], Stranger));
        state.ElapsedMs = 90_000;
        Assert.IsType<PyNone>(Field("node_c_timer", signal));
        Assert.False(HomefrontRules.Vulnerable(state));
        Assert.Equal([Miner], HomefrontRules.Recipients(state, signal, [Miner, Stranger]));
        Assert.True(HomefrontRules.Hack(state, state.Nodes[0], Wingman));
        Assert.False(HomefrontRules.Vulnerable(state));
        Assert.False(HomefrontRules.Destroyed(state, signal, 1, []));
        foreach (var node in state.Nodes.Skip(1))
            Assert.True(HomefrontRules.Hack(state, node, Miner));
        Assert.True(HomefrontRules.Changed(state, signal, new HomefrontChange(AmarrSystem, 1, Stranger, 600, 0, null)));
        Assert.True(HomefrontRules.Destroyed(state, signal, 1, [(Stranger, 600)]));
        Assert.Empty(HomefrontRules.Recipients(state, signal, [Stranger]));

        state = new HomefrontState { TargetId = 1, DreadId = 2 };
        HomefrontRules.Start(state, assault, 0, 0);
        for (var siege = 1; siege <= 3; siege++)
        {
            Assert.True(HomefrontRules.Changed(state, assault, change with { ItemId = 2, Amount = 30_001 }));
            Assert.Equal(30_000, state.Charge);
            Assert.Equal(new PyStr("Siege"), Field("dungeon_state", assault));
            Assert.IsType<PyReal>(Field("charge", assault));
            Assert.IsType<PyDict>(Field("siege_timer", assault));
            HomefrontRules.Transfer(state, Stranger, 1);
            state = System.Text.Json.JsonSerializer.Deserialize<HomefrontState>(System.Text.Json.JsonSerializer.Serialize(state))!;
            state.ElapsedMs += 10_000;
            HomefrontRules.Progress(state, assault);
            Assert.Equal((siege - 1) * 9 + 1, state.Shots);
            state.ElapsedMs += 80_000;
            HomefrontRules.Progress(state, assault);
            HomefrontRules.Progress(state, assault);
            Assert.Equal(9 * siege, state.Shots);
            Assert.Equal(0, state.Charge);
            Assert.Null(state.SiegeUntilMs);
        }
        Assert.Null(HomefrontRules.OutcomeOf(state, assault));
        Assert.Equal([Miner], HomefrontRules.Recipients(state, assault, [Miner, Stranger]));
        HomefrontRules.Destroyed(state, assault, 1, []);
        Assert.Equal(HomefrontRules.Done, HomefrontRules.OutcomeOf(state, assault));
        state = new HomefrontState { TargetId = 1, DreadId = 2, ElapsedMs = assault.DurationMs - 89_999, Shots = 18 };
        HomefrontRules.Transfer(state, Miner, 30_000);
        state.ElapsedMs += 90_000;
        HomefrontRules.Progress(state, assault);
        Assert.Equal(26, state.Shots);
        Assert.Equal(HomefrontRules.Deadline, HomefrontRules.OutcomeOf(state, assault));
        foreach (var operation in new[] { aid, signal, assault })
        {
            state = new HomefrontState { TargetId = 1, EmptySinceMs = 0, ElapsedMs = HomefrontRules.AbandonMs };
            Assert.Equal(HomefrontRules.Abandoned, HomefrontRules.OutcomeOf(state, operation));
            Assert.Contains(operation.Family, HomefrontRules.Playable);
        }
    }

    [PgFact]
    public async Task Emergency_aid_restores_the_damaged_asset_and_pays_its_repairer_only_if_it_survives()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.EmergencyAid);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        var target = (await rig.OperationAsync(AmarrSystem)).State.TargetId;
        Assert.Equal([target, target], rig.Space.AttackTargets);
        await rig.ChangeAsync(target, 0, 0, 0.2);
        await rig.SimulationObjectiveChangeAsync(target, Miner, 600, shield: 0.4);
        Assert.Equal(600, (await rig.OperationAsync(AmarrSystem)).State.Work[Miner].Repair);
        await rig.ChangeAsync(target, Stranger, 1, 0.41);
        rig.Spawner.Alive.Clear();
        rig.Space.Health.Clear();
        await rig.RestartAsync();
        await rig.TickAsync();
        Assert.Equal(0.41, rig.Space.Health[target].ShieldCharge);
        await rig.ChangeAsync(target, Miner, 400, 0.7);
        for (var i = 0; i < 53; i++)
            await rig.TickAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(8, (await rig.OperationAsync(AmarrSystem)).State.Ships.Count(ship => ship.Role == "objectiveAttacker"));
        Assert.All(rig.Space.AttackTargets, id => Assert.Equal(target, id));
        await rig.UntilEndAsync(instance);
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal(Miner, Assert.Single(rig.Paid).CharacterId);
        Assert.Empty(rig.Spawner.Alive);

        var (lost, _) = await rig.OperationAsync(ExordiumSystem);
        rig.Place(ExordiumSystem, lost, Wingman);
        await rig.TickAsync();
        await rig.KillAsync(ExordiumSystem, (await rig.OperationAsync(ExordiumSystem)).State.TargetId, 0, 1000);
        Assert.Equal(HomefrontRules.Lost, await rig.OutcomeAsync(lost));
        Assert.Single(rig.Paid);
        Assert.Empty(rig.Spawner.Alive);
    }

    [PgFact]
    public async Task Suspicious_signal_needs_overlapping_wins_and_the_exposed_base_must_be_destroyed()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.SuspiciousSignal);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        var state = (await rig.OperationAsync(AmarrSystem)).State;
        Assert.Equal(3, state.Nodes.Count);
        var first = (await rig.Director.FindNodeAsync(AmarrSystem, state.Nodes[0].ItemId, default))!;
        Assert.False(first.Relic);
        await rig.Director.SettleNodeAsync(first, Stranger, false, default);
        await rig.Director.SettleNodeAsync(first, Miner, true, default);
        Assert.Null(await rig.Director.FindNodeAsync(AmarrSystem, first.ItemId, default));
        rig.Spawner.Alive.Clear();
        await rig.RestartAsync();
        await rig.TickAsync();
        Assert.All(state.Nodes, node => Assert.Contains(node.ItemId, rig.Spawner.Alive));
        Assert.Null(await rig.Director.FindNodeAsync(AmarrSystem, first.ItemId, default));
        for (var i = 0; i < 9; i++)
            await rig.TickAsync(TimeSpan.FromSeconds(10));
        await rig.Director.SettleNodeAsync(first, Stranger, true, default);
        foreach (var node in state.Nodes)
        {
            var target = await rig.Director.FindNodeAsync(AmarrSystem, node.ItemId, default);
            Assert.NotNull(target);
            await rig.Director.SettleNodeAsync(target, Miner, true, default);
        }
        Assert.True(HomefrontRules.Vulnerable((await rig.OperationAsync(AmarrSystem)).State));
        Assert.Empty(rig.Paid);
        await rig.ChangeAsync(state.TargetId, 0, 0, 0);
        await rig.HitAsync(state.TargetId, Wingman, 1_000);
        rig.Spawner.Alive.Clear();
        await rig.RestartAsync();
        await rig.TickAsync();
        Assert.True(HomefrontRules.Vulnerable((await rig.OperationAsync(AmarrSystem)).State));
        Assert.Equal(0, rig.Space.Health[state.TargetId].ShieldCharge);
        await rig.KillAsync(AmarrSystem, state.TargetId, Miner, 349_000);
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal([Miner, Wingman], rig.Paid.Select(payment => payment.CharacterId));
        Assert.Empty(rig.Spawner.Alive);
        await rig.CheckTimeoutAsync();
    }

    [PgFact]
    public async Task Artifact_weather_changes_ship_speed_and_warp_checks_the_live_field()
    {
        await using var rig = await Rig.CreateAsync();
        var created = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(created);
        var binding = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", binding, new PyLong(created.ShipId), PyBool.False);
        await rig.BindBeyonceAsync(session);
        var system = checked((int)session.GetInt("solarsystemid2")!.Value);
        var catalog = await AbyssalStaticCatalog.LoadAsync(new Eve.Sde.SdeReader(rig.Source));
        var space = new HomefrontSpace(rig.Space, rig.Containers, rig.CharacterSessions, () => catalog);
        var state = new HomefrontState { SolarSystemId = system, Weather = "dark", Wave = 1, Phase = "Wave", ArtifactRocks = { [1] = 30 } };
        var baseline = (await rig.Ships.LoadAsync(created.CharacterId))!.World.Get(created.ShipId, 37);
        double Speed() => rig.Sim.Heard.OfType<Eve.Space.SimShipChanged>().Last(change => change.Ship.ShipId == created.ShipId).Ship.MaxVelocity;
        await space.SyncFieldAsync(1, state, [0, 0, 0], [new HomefrontPilot(created.CharacterId, [0, 0, 0])], default);
        Assert.True(Speed() > baseline);
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.WarpToPointAsync(session, 1_000_000, 0, 0, 0, default));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<Eve.Space.SimCommand>(), command => command.Code == Eve.Space.SimCommands.WarpToPoint);
        rig.Sim.PositionAnswers[created.ShipId] = [46_000, 0, 0];
        await rig.Space.WarpToPointAsync(session, 1_000_000, 0, 0, 0, default);
        Assert.Contains(rig.Sim.Heard.OfType<Eve.Space.SimCommand>(), command => command.Code == Eve.Space.SimCommands.WarpToPoint);
        state.Outcome = HomefrontRules.RocksLeft;
        await space.SyncFieldAsync(1, state, [0, 0, 0], [], default);
        Assert.Equal(baseline, Speed(), 6);
    }

    [PgFact]
    public async Task Operation_resources_restore_as_wrecks_and_rocks_and_the_cache_contains_the_saved_loot()
    {
        await using var rig = await Rig.CreateAsync();
        var abyssal = await AbyssalStaticCatalog.LoadAsync(new Eve.Sde.SdeReader(rig.Source));
        var space = new HomefrontSpace(rig.Space, rig.Containers, rig.CharacterSessions, () => abyssal);
        var catalog = HomefrontCatalog.Load();
        var state = new HomefrontState { SolarSystemId = AmarrSystem, Weather = "dark", Wave = 4 };
        var cache = Enumerable.Range(1, 20).Select(id => space.RollCache(state, id, [0, 0, 0])).First(item => item is not null)!;
        Assert.NotEmpty(cache.Loot);
        var wreck = new HomefrontObject(HomefrontRules.WreckType, cache.Offset) { Loot = cache.Loot };
        await using var connection = await rig.Source.OpenConnectionAsync();
        List<long> ids;
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            ids = await space.CreateResourcesAsync(connection, transaction, state, 123, [0, 0, 0],
                [catalog.Of(10713)!.SalvageTargets[0], catalog.Of(10346)!.Rocks[0], wreck], default);
            await transaction.CommitAsync();
        }
        await space.RestoreResourcesAsync(AmarrSystem);
        await rig.Containers.RestoreSiteResourcesAsync(AmarrSystem, [123]);
        Assert.Equal(new[] { ids[0], ids[2] }.Order(), rig.Sim.Heard.OfType<Eve.Space.SimPlaceWreck>().Select(item => item.WreckId).Order());
        Assert.All(rig.Sim.Heard.OfType<Eve.Space.SimPlaceAsteroid>(), rock => Assert.Equal(ids[1], rock.AsteroidId));
        Assert.Contains(rig.Sim.Heard.OfType<Eve.Space.SimPlaceAsteroid>(), rock => rock.AsteroidId == ids[1]);
        Assert.Equal(cache.Loot.Select(item => (item.TypeId, item.Quantity)).Order(),
            (await rig.Items.InContainerAsync(ids[2])).Select(item => (item.TypeId, item.Quantity)).Order());
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await space.RemoveObjectAsync(connection, transaction, AmarrSystem, 123);
            await transaction.CommitAsync();
        }
        Assert.Empty(await rig.SpaceItems.InSystemAsync(AmarrSystem));
        Assert.Empty(await rig.Items.InContainerAsync(ids[2]));
    }

    [PgFact]
    public async Task Research_places_existing_wrecks_after_the_first_placement_is_lost()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.SalvageResearch);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner);
        rig.Space.SkipNextResourcePlacement = true;

        await rig.TickAsync();
        var wrecks = (await rig.OperationAsync(AmarrSystem)).State.ResearchWrecks.ToArray();
        Assert.Equal(HomefrontRules.SalvageGoal, wrecks.Length);
        Assert.Empty(rig.Space.PlacedResources);

        await rig.TickAsync();
        Assert.Equal(wrecks.Order(), rig.Space.PlacedResources.Order());
        Assert.Equal(wrecks.Order(), (await rig.OperationAsync(AmarrSystem)).State.ResearchWrecks.Order());
        Assert.Equal(wrecks.Length, rig.Space.Resources.Count);
    }

    [PgFact]
    public async Task Research_restores_unclaimed_wrecks_and_pays_each_salvager_once()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.SalvageResearch);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        var state = (await rig.OperationAsync(AmarrSystem)).State;
        Assert.Equal(30, state.ResearchWrecks.Count);
        Assert.Equal(30, rig.Space.Resources.Count);
        var node = (await rig.Director.FindNodeAsync(AmarrSystem, state.Nodes.Single().ItemId, default))!;
        await rig.Director.SettleNodeAsync(node, Stranger, true, default);
        var wrecks = state.ResearchWrecks.ToArray();
        await rig.SalvageAsync(wrecks[0], Miner);
        await rig.SalvageAsync(wrecks[0], Stranger);
        await rig.RestartAsync();
        await rig.TickAsync();
        Assert.Equal(29, (await rig.OperationAsync(AmarrSystem)).State.ResearchWrecks.Count);
        Assert.Equal(30, rig.Space.Resources.Count);
        foreach (var wreck in wrecks.Skip(1))
            await rig.SalvageAsync(wreck, Wingman);
        await rig.SalvageAsync(wrecks[^1], Stranger);
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal([Miner, Wingman], rig.Paid.Select(p => p.CharacterId));
        Assert.Contains(instance, rig.Space.Removed);
        Assert.Empty(rig.Spawner.Alive);
        await rig.CheckTimeoutAsync();
    }

    [PgFact]
    public async Task Nine_artifact_settlements_survive_replays_and_the_drifter_does_not_pay_again()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.ArtifactRecovery);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner, Stranger);
        await rig.TickAsync();
        for (var wave = 1; wave <= 9; wave++)
        {
            var state = await rig.UntilPhaseAsync("Wave");
            Assert.Equal(wave, state.Wave);
            Assert.True(rig.Space.WarpBlocked);
            foreach (var rock in state.ArtifactRocks.Keys)
                await rig.MineAsync(AmarrSystem, rock, Miner, 0);
            await rig.MineAsync(AmarrSystem, state.RockOrder[0], Stranger, 0);
            await rig.TickAsync();
            Assert.False(rig.Space.WarpBlocked);
            if (wave == 1)
            {
                var caches = (await rig.OperationAsync(AmarrSystem)).State.Caches;
                Assert.Equal(12, caches.Count);
                await rig.KillAsync(AmarrSystem, caches[0].ItemId, Stranger, 1000);
                await rig.RestartAsync();
                await rig.TickAsync();
                Assert.Equal(state.Weather, (await rig.OperationAsync(AmarrSystem)).State.Weather);
                Assert.Single(rig.Space.Resources, item => item.Loot is not null);
                await rig.KillAsync(AmarrSystem, caches[0].ItemId, Stranger, 1000);
            }
            await rig.UntilPhaseAsync(wave == 9 ? "SuccessEscape" : "Cooldown");
            await rig.RestartAsync();
            Assert.Equal(wave, rig.Paid.Count);
            Assert.True(rig.Paid[^1].Amount > 0);
            Assert.Equal((Miner, wave), (rig.Paid[^1].CharacterId, rig.Paid[^1].Wave));
        }
        var final = await rig.UntilPhaseAsync("Drifter");
        var boss = Assert.Single(final.Ships, ship => ship.Role == HomefrontRules.Drifter);
        Assert.Contains(boss.ShipId, rig.Spawner.Alive);
        await rig.KillAsync(AmarrSystem, boss.ShipId, Miner, 1000);
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal(9, rig.Paid.Select(payment => payment.OperationKey).Distinct().Count());
        Assert.Single(rig.Space.Told, told => told is (Miner, "OnDungeonCompleted"));
        Assert.Empty(rig.Spawner.Alive);
        Assert.False(rig.Space.WarpBlocked);
    }

    [PgFact]
    public async Task A_missing_protected_asset_cannot_freeze_the_clock_or_earn_survival_pay()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.EmergencyAid);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner);
        await rig.TickAsync();
        var target = (await rig.OperationAsync(AmarrSystem)).State.TargetId;
        await rig.ChangeAsync(target, Miner, 1000);
        for (var i = 0; i < 65 && await rig.OutcomeAsync(instance) is null; i++)
        {
            rig.Spawner.Alive.Remove(target);
            await rig.TickAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(HomefrontRules.Deadline, await rig.OutcomeAsync(instance));
        Assert.Empty(rig.Paid);
    }

    [PgFact]
    public async Task An_artifact_wave_rechecks_the_placement_of_rocks_with_ore_on_the_next_tick()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.ArtifactRecovery);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner);
        await rig.TickAsync();
        var wave = await rig.UntilPhaseAsync("Wave");
        var rocks = wave.RockOrder.ToArray();
        Assert.Equal(rocks.Order(), rig.Space.RestoredResources.Last().Order());

        await rig.MineAsync(AmarrSystem, rocks[0], Miner, 0);
        await rig.TickAsync();

        Assert.Equal(rocks.Skip(1).Order(), rig.Space.RestoredResources.Last().Order());
    }

    [PgFact]
    public async Task An_unfinished_artifact_wave_times_out_after_restart_without_replacing_depleted_rocks()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.ArtifactRecovery);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner);
        await rig.TickAsync();
        for (var i = 0; i < 9; i++)
            await rig.TickAsync(TimeSpan.FromSeconds(10));
        var wave = (await rig.OperationAsync(AmarrSystem)).State;
        Assert.Equal(12, wave.ArtifactRocks.Count);
        Assert.NotEmpty(wave.Ships);
        var rock = wave.ArtifactRocks.Keys.First();
        await rig.MineAsync(AmarrSystem, rock, Miner, 0);
        await rig.RestartAsync();
        Assert.Equal(0, (await rig.OperationAsync(AmarrSystem)).State.ArtifactRocks[rock]);
        var failed = await rig.UntilPhaseAsync("FailureTimeout");
        Assert.True(rig.Space.WarpBlocked);
        foreach (var remaining in failed.ArtifactRocks.Keys.Where(id => id != rock))
            await rig.MineAsync(AmarrSystem, remaining, Miner, 0);
        await rig.UntilEndAsync(instance);
        Assert.False(rig.Space.WarpBlocked);
        Assert.Equal(HomefrontRules.RocksLeft, await rig.OutcomeAsync(instance));
        Assert.Empty(rig.Paid);
        Assert.Empty(rig.Spawner.Alive);
    }

    [PgFact]
    public async Task Traffic_keeps_its_manifest_after_restart_and_summons_cutters_once()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.TrafficStop);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner);
        await rig.TickAsync();
        var hauler = Assert.Single((await rig.OperationAsync(AmarrSystem)).State.Ships);
        var cargo = await rig.Director.CargoOfAsync(AmarrSystem, hauler.ShipId, default);
        Assert.Equal(hauler.Role == HomefrontRules.Smuggler ? 1 : 0, cargo.Count);
        await rig.HitAsync(hauler.ShipId, Miner, 1);
        await rig.HitAsync(hauler.ShipId, Miner, 1);
        rig.Spawner.Alive.Clear();
        await rig.RestartAsync();
        await rig.TickAsync();
        var state = (await rig.OperationAsync(AmarrSystem)).State;
        Assert.Equal(2, state.Ships.Count(ship => ship.Role == "cutter"));
        Assert.Contains(hauler.ShipId, rig.Spawner.Alive);
        Assert.Equal(cargo, await rig.Director.CargoOfAsync(AmarrSystem, hauler.ShipId, default));
        await rig.KillAsync(AmarrSystem, state.Ships.First(ship => ship.Role == "cutter").ShipId, Miner, 1_000);
        for (var step = 0; step < 62 && await rig.OutcomeAsync(instance) is null; step++)
        {
            foreach (var ship in (await rig.OperationAsync(AmarrSystem)).State.Ships.Where(ship => ship.Role == HomefrontRules.Smuggler))
                await rig.KillAsync(AmarrSystem, ship.ShipId, Miner, 1_000);
            await rig.TickAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal(Miner, Assert.Single(rig.Paid).CharacterId);
        Assert.Empty(rig.Spawner.Alive);
    }

    [PgFact]
    public async Task Rift_restores_the_same_arrays_and_pays_after_the_last_drain()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.StabilizeRift);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        Assert.Equal(instance, rig.Director.RepairInstance(Miner, Wingman, AmarrSystem));
        Assert.Null(rig.Director.RepairInstance(Miner, Wingman, ExordiumSystem));
        Assert.Null(rig.Director.RepairInstance(Miner, Miner, AmarrSystem));
        var arrays = (await rig.OperationAsync(AmarrSystem)).State.Arrays;
        Assert.Equal(5, arrays.Select(a => a.ItemId).Distinct().Count());
        await rig.ChangeAsync(arrays[4].ItemId, Miner, -1);
        rig.Spawner.Alive.Clear();
        await rig.RestartAsync();
        await rig.TickAsync();
        Assert.All(arrays, a => Assert.Contains(a.ItemId, rig.Spawner.Alive));
        Assert.Equal(0, (await rig.OperationAsync(AmarrSystem)).State.Arrays[4].Charge);
        foreach (var array in arrays.Take(4))
            await rig.ChangeAsync(array.ItemId, Wingman, -1);
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal([Miner, Wingman], rig.Paid.Select(payment => payment.CharacterId));
        Assert.Empty(rig.Spawner.Alive);
        await rig.CheckTimeoutAsync();
    }

    [PgFact]
    public async Task Dread_assault_resumes_a_siege_and_waits_for_the_last_shot_to_destroy_the_base()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.DreadAssault);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        var state = (await rig.OperationAsync(AmarrSystem)).State;
        Assert.Equal([state.DreadId, state.DreadId], rig.Space.AttackTargets);
        await rig.SimulationObjectiveChangeAsync(state.DreadId, Miner, 500, drain: -100);
        await rig.TickAsync();
        Assert.Equal(400, (await rig.OperationAsync(AmarrSystem)).State.Charge);
        var update = rig.Space.Messages.Last(message => message.CharacterId == Miner && message.Name == "OnDungeonValues");
        var values = Assert.IsType<PyDict>(update.Args[1]);
        Assert.Contains(values.Entries, entry => entry.Key == new PyStr("charge") && entry.Value == new PyReal(400));
        Assert.Contains(values.Entries, entry => entry.Key == new PyStr("capacitor_need") && entry.Value == new PyInt(30_000));
        for (var siege = 0; siege < 3; siege++)
        {
            await rig.ChangeAsync(state.DreadId, Wingman, 30_000);
            await rig.ChangeAsync(state.DreadId, Stranger, 1);
            for (var i = 0; i < 9; i++)
            {
                if (siege == 1 && i == 4)
                {
                    rig.Spawner.Alive.Clear();
                    await rig.RestartAsync();
                    await rig.TickAsync();
                    Assert.Equal(13, rig.Space.Shots);
                }
                await rig.TickAsync(TimeSpan.FromSeconds(10));
            }
            Assert.Equal((siege + 1) * 9, rig.Space.Shots);
            Assert.Empty(rig.Paid);
        }
        await rig.KillAsync(AmarrSystem, state.TargetId, 0, 0);
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal([Miner, Wingman], rig.Paid.Select(payment => payment.CharacterId));
        Assert.Empty(rig.Spawner.Alive);
        await rig.CheckTimeoutAsync();
    }

    private sealed class HomefrontRig : IAsyncDisposable
    {
        private static readonly DungeonCatalog Dungeons = DungeonCatalog.LoadEmbedded();
        private static readonly Dictionary<long, double> Radii = new() { [DungeonRoomLayout.AccelerationGateTypeId] = 12_706 };
        private readonly NpgsqlDataSource _source;
        private readonly string[] _schemas;
        private readonly HomefrontCatalog _catalog = HomefrontCatalog.Load();
        private long _now = 1_790_000_000_000;

        private HomefrontRig(NpgsqlDataSource source, string[] schemas) => (_source, _schemas) = (source, schemas);

        public FakeSpawner Spawner { get; } = new();
        public FakeSpace Space { get; } = new();
        public Dictionary<long, long> Fleets { get; } = [];
        public List<HomefrontPayment> Paid { get; } = [];
        public List<long> Suspects { get; } = [];
        public bool SafetyOn { get; set; }
        public HomefrontDirector Director { get; private set; } = null!;
        private DurableScheduler Scheduler { get; set; } = null!;
        private EventBus Bus { get; set; } = null!;
        private ContentRuntime Content { get; set; } = null!;

        private string _family = HomefrontRules.MetaliminalMeteoroid;

        public static async Task<HomefrontRig> CreateAsync(string family = HomefrontRules.MetaliminalMeteoroid)
        {
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            var id = Guid.NewGuid().ToString("N")[..12];
            string[] schemas = ["hf_sch_" + id, "hf_evt_" + id, "hf_cnt_" + id];
            await DurableScheduler.MigrateAsync(source, schemas[0]);
            await EventBus.MigrateAsync(source, schemas[1]);
            await ContentRuntime.MigrateAsync(source, schemas[2]);
            var rig = new HomefrontRig(source, schemas) { _family = family };
            await rig.RestartAsync();
            await rig.TickAsync(HomefrontDirector.Refill); // the first operations come with the first run of the population
            return rig;
        }

        /// <summary>New runtime objects over the same records.</summary>
        public async Task RestartAsync()
        {
            Scheduler = new DurableScheduler(_source, () => _now, null, _schemas[0]);
            Bus = new EventBus(_source, Scheduler, null, _schemas[1]);
            Content = new ContentRuntime(_source, Scheduler, Bus, _schemas[2]);
            var systems = new SolarSystemCatalog(
            [
                new SolarSystemInfo(AmarrSystem, "Amarr", 1, 10, 0.9, 500_003),
                new SolarSystemInfo(ExordiumSystem, "Exordium", 2, HomefrontCatalog.ExordiumRegionId, 0.9, 500_001),
                new SolarSystemInfo(30_000_003, "Low", 3, 11, 0.3, 500_002),
            ]);
            Space.Spawner = Spawner;
            Director = new HomefrontDirector(_source, Content, Scheduler, Bus, _catalog, Dungeons, systems, new StarAnchor(), new NpcSelector(NpcAuthority.Load()), Spawner, Space,
                message => throw new InvalidOperationException(message), new HashSet<string> { _family })
            {
                GateRadii = Radii,
                PayAsync = (_, _, payment, _) =>
                {
                    Assert.DoesNotContain(Paid, paid => paid.OperationKey == payment.OperationKey);
                    Paid.Add(payment);
                    return Task.FromResult<Action?>(null);
                },
                FleetOfAsync = (characterId, _) => Task.FromResult<long?>(Fleets.TryGetValue(characterId, out var fleet) ? fleet : null),
                ForbidsSuspectActAsync = (_, _) => Task.FromResult(SafetyOn),
                FlagSuspectAsync = (characterId, _, _) =>
                {
                    Suspects.Add(characterId);
                    return Task.CompletedTask;
                },
            };
            await Director.AttachAsync();
            await Content.AttachAsync();
            await RunDueAsync();
        }

        public void Advance(TimeSpan span) => _now += (long)span.TotalMilliseconds;

        public Task TickAsync() => TickAsync(HomefrontDirector.Tick);

        public async Task TickAsync(TimeSpan span)
        {
            Advance(span);
            await RunDueAsync();
        }

        private async Task RunDueAsync()
        {
            for (var round = 0; round < 10; round++)
            {
                var ran = await Scheduler.RunDueAsync();
                var delivered = (await Bus.PumpAsync()).Delivered;
                if (ran == 0 && delivered == 0)
                    return;
            }
        }

        public async Task<(long Instance, HomefrontState State)> OperationAsync(int system) => Assert.Single(await Director.ActiveAsync(system));

        public async Task<string?> OutcomeAsync(long instance) => (await Content.GetAsync(instance))!.Data<HomefrontState>()!.Outcome;

        /// <summary>Puts pilots into the operation room.</summary>
        public void Place(int system, long instance, params long[] pilots)
        {
            var state = Content.GetAsync(instance).GetAwaiter().GetResult()!.Data<HomefrontState>()!;
            var room = DungeonRoomLayout.Build(((DungeonFound)Dungeons.GetDungeon(state.DungeonId)).Dungeon, state.Origin, Radii).Room(_catalog.Of(state.DungeonId)!.RoomKey)!;
            Space.Pilots[system] = [.. pilots.Select(pilot => new HomefrontPilot(pilot, room.Anchor))];
        }

        public async Task KillAsync(int system, long shipId, long killer, double damage)
        {
            Spawner.Alive.Remove(shipId);
            await Bus.PublishAsync(ShipKillmailEvent.Topic, new ShipKillmailEvent(null, 0, 0, 0, shipId, 597, system, _now, damage, 1,
                [new ShipKillmailAttacker(killer, 0, 0, 0, 0, 0, 0, damage, null, 0)], []));
            await RunDueAsync();
        }

        public async Task UntilEndAsync(long instance)
        {
            for (var step = 0; step < 122 && await OutcomeAsync(instance) is null; step++)
                await TickAsync(TimeSpan.FromSeconds(10));
        }

        public async Task CheckTimeoutAsync()
        {
            var (late, _) = await OperationAsync(ExordiumSystem);
            Place(ExordiumSystem, late, Stranger);
            await TickAsync();
            await UntilEndAsync(late);
            Assert.Equal(HomefrontRules.Deadline, await OutcomeAsync(late));
            Assert.DoesNotContain(Paid, pay => pay.InstanceId == late);
            Assert.Empty(Spawner.Alive);
        }

        public async Task HitAsync(long id, long pilot, double amount)
        {
            await Bus.PublishAsync(HomefrontChange.Topic, new HomefrontChange(AmarrSystem, id, pilot, amount, 0, null));
            await RunDueAsync();
        }

        public async Task ChangeAsync(long id, long pilot, double amount, double shield = 1)
        {
            await Bus.PublishAsync(HomefrontChange.Topic, new HomefrontChange(AmarrSystem, id, pilot, amount, _now, new Eve.Space.SimCondition(0, 0, shield, 1)));
            await RunDueAsync();
        }

        public async Task SimulationObjectiveChangeAsync(long id, long pilot, double amount, double? drain = null, double shield = 1)
        {
            var sim = new FakeSim();
            using var sessions = new SpaceSessions(sim, null!, null!, null!, null!, () => _now) { Events = Bus };
            void Say(long source, double applied) => sim.Say(new Eve.Space.SimServiceNotify(
                SpaceSessions.SimNpcSessionBase + 1, "homefront", "ObjectiveChanged",
                MarshalCodec.Encode(Py.Tuple(new PyInt(AmarrSystem), new PyLong(id), new PyLong(source), new PyReal(applied),
                    new PyLong(_now), new PyReal(0), new PyReal(0), new PyReal(shield)))));
            Say(pilot, amount);
            if (drain is { } reduction)
                Say(0, reduction);
            await sessions.QuiesceAsync();
            await RunDueAsync();
        }

        public async Task<HomefrontState> UntilPhaseAsync(string phase)
        {
            for (var step = 0; step < 20; step++)
            {
                var state = (await OperationAsync(AmarrSystem)).State;
                if (state.Phase == phase)
                    return state;
                await TickAsync(TimeSpan.FromSeconds(10));
            }
            throw new InvalidOperationException($"Did not reach {phase}.");
        }

        public async Task SalvageAsync(long wreck, long pilot)
        {
            await Bus.PublishAsync(SalvageWreckedEvent.Topic, new SalvageWreckedEvent(pilot, AmarrSystem, 1, 2, MiningSource.Module,
                wreck, HomefrontRules.WreckType, CharacterShips.ResearchProduct, 0));
            await RunDueAsync();
        }

        public async Task MineAsync(int system, long rockId, long miner, long remaining)
        {
            await Bus.PublishAsync(OreMinedEvent.Topic, new OreMinedEvent(miner, 0, system, 1, 1, 1, 1, default, 1, "ore", 1, 0, 0, AsteroidId: rockId, AsteroidRemaining: remaining));
            await RunDueAsync();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var schema in _schemas)
            {
                await using var command = _source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await command.ExecuteNonQueryAsync();
            }
            await _source.DisposeAsync();
        }
    }

    private sealed class StarAnchor : ISiteAnchors
    {
        public Task<IReadOnlyList<SiteAnchor>> OfAsync(int solarSystemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SiteAnchor>>([]);
    }

    private sealed class FakeSpace : IHomefrontSpace
    {
        private long _next = 700;

        public Dictionary<int, IReadOnlyList<HomefrontPilot>> Pilots { get; } = [];
        public Dictionary<long, long> Rocks { get; } = [];
        public List<long> Removed { get; } = [];
        public List<(long CharacterId, long Quantity)> Freight { get; } = [];
        public List<(long CharacterId, string Name)> Told { get; } = [];
        public List<(long CharacterId, string Name, string IdType, PyValue[] Args)> Messages { get; } = [];

        public Task<IReadOnlyList<HomefrontPilot>> PilotsAsync(int solarSystemId, CancellationToken cancellationToken) =>
            Task.FromResult(Pilots.GetValueOrDefault(solarSystemId) ?? []);

        public FakeSpawner Spawner { get; set; } = null!;
        public List<long> AttackTargets { get; } = [];
        public Dictionary<long, Eve.Space.SimCondition> Health { get; } = [];
        public int Shots { get; private set; }

        public Task<List<long>> CreateResourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, HomefrontState state, long instanceId,
            double[] center, IReadOnlyList<HomefrontObject> objects, CancellationToken token)
        {
            Resources.AddRange(objects);
            return Task.FromResult(objects.Select(_ => ++_next).ToList());
        }

        public bool WarpBlocked { get; private set; }
        public List<HomefrontObject> Resources { get; } = [];

        public HomefrontCache? RollCache(HomefrontState state, long rock, double[] offset) =>
            new(0, 49661, offset, [new WreckContent(48121, 1, false)]);

        public Task SyncFieldAsync(long instanceId, HomefrontState state, double[] center, IReadOnlyList<HomefrontPilot> pilots, CancellationToken token)
        {
            WarpBlocked = state.Outcome is null && HomefrontRules.FieldActive(state);
            return Task.CompletedTask;
        }

        public List<IReadOnlyCollection<long>> RestoredResources { get; } = [];
        public HashSet<long> PlacedResources { get; } = [];
        public bool SkipNextResourcePlacement { get; set; }

        public Task RestoreResourcesAsync(int system, IReadOnlyCollection<long>? resourceIds = null)
        {
            if (SkipNextResourcePlacement)
            {
                SkipNextResourcePlacement = false;
                return Task.CompletedTask;
            }
            if (resourceIds is { Count: > 0 })
            {
                RestoredResources.Add(resourceIds);
                PlacedResources.UnionWith(resourceIds);
            }
            return Task.CompletedTask;
        }

        public bool DeathPending(long itemId) => false;

        public HashSet<long> TackledHaulers { get; } = [];
        public List<long> HaulerWarpChecks { get; } = [];

        public Task<bool> TryDepartHaulerAsync(int solarSystemId, long shipId, CancellationToken token)
        {
            HaulerWarpChecks.Add(shipId);
            if (TackledHaulers.Contains(shipId))
                return Task.FromResult(false);
            Spawner.Remove([shipId]);
            return Task.FromResult(true);
        }

        public void ForgetDepartedHaulers(IReadOnlyList<long> ids) { }

        public Task RemoveShipsAsync(IReadOnlyList<long> ids, CancellationToken token)
        {
            Spawner.Remove(ids);
            return Task.CompletedTask;
        }

        public Task<long> ReserveIdAsync(CancellationToken token) => Task.FromResult(++_next);

        public Task PlaceObjectivesAsync(HomefrontState state, HomefrontOperation operation, double[] center, CancellationToken token)
        {
            foreach (var cache in state.Caches)
                Spawner.Alive.Add(cache.ItemId);
            foreach (var ship in state.Ships.Where(ship => ship.Profile is not null))
                Spawner.Alive.Add(ship.ShipId);
            foreach (var array in state.Arrays)
                Spawner.Alive.Add(array.ItemId);
            if (state.TargetId > 0)
                Spawner.Alive.Add(state.TargetId);
            Health[state.TargetId] = state.Health;
            foreach (var node in state.Nodes)
                Spawner.Alive.Add(node.ItemId);
            if (state.DreadId > 0)
                Spawner.Alive.Add(state.DreadId);
            Shots = state.Shots;
            return Task.CompletedTask;
        }

        public Task<DungeonSpawnResult> AttackAsync(int system, long targetId, NpcSelection selection, int amount, CancellationToken token,
            Func<IReadOnlyList<long>, CancellationToken, Task<bool>> register)
        {
            AttackTargets.AddRange(Enumerable.Repeat(targetId, amount));
            return Spawner.SpawnAsync(system, [0, 0, 0], selection, amount, token, register);
        }

        public Task TrackTrafficAsync(HomefrontState state, double[] center, CancellationToken token)
        {
            foreach (var visitor in state.Ships.Where(ship => ship.Profile is not null))
                visitor.LeavesMs = visitor.DueMs + HomefrontRules.HaulerStayMs;
            return Task.CompletedTask;
        }

        public Task<double> SupportPerSecondAsync(long shipId, long arrayId, CancellationToken token) => Task.FromResult(0.01);


        public Task<long> PlaceRockAsync(int solarSystemId, long instanceId, int typeId, long quantity, double[] position)
        {
            if (!Rocks.TryGetValue(instanceId, out var rock))
                Rocks[instanceId] = rock = ++_next;
            return Task.FromResult(rock);
        }

        public Task<long> PlaceContainerAsync(int solarSystemId, long instanceId, int typeId, double[] position) => PlaceRockAsync(solarSystemId, instanceId, typeId, 1, position);

        public Task<IReadOnlyList<(long CharacterId, long Quantity)>> TakeFreightAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long containerId, int typeId,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<(long, long)> taken = [.. Freight];
            Freight.Clear();
            return Task.FromResult(taken);
        }

        public Task RemoveObjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, long instanceId)
        {
            Removed.Add(instanceId);
            return Task.CompletedTask;
        }

        public void Tell(long characterId, string notification, string idType, params PyValue[] arguments)
        {
            Told.Add((characterId, notification));
            Messages.Add((characterId, notification, idType, arguments));
        }
    }

    private sealed class FakeSpawner : IDungeonNpcSpawner
    {
        private long _next = 4_400_000_000_000_000;

        public HashSet<long> Alive { get; } = [];

        public async Task<DungeonSpawnResult> SpawnAsync(int solarSystemId, double[] origin, NpcSelection selection, int amount, CancellationToken cancellationToken,
            Func<IReadOnlyList<long>, CancellationToken, Task<bool>>? register = null)
        {
            var ships = Enumerable.Range(0, amount).Select(_ => ++_next).ToList();
            if (register is not null && !await register(ships, cancellationToken))
                return new([], null);
            Alive.UnionWith(ships);
            return new(ships, null);
        }

        public bool HasPilotsInSystem(int solarSystemId) => true;
        public bool IsPilotInSystem(long characterId, int solarSystemId) => false;
        public bool IsNpcTracked(int solarSystemId, long shipId) => Alive.Contains(shipId);
        public void Remove(IReadOnlyList<long> shipIds) => Alive.ExceptWith(shipIds);
    }
}
