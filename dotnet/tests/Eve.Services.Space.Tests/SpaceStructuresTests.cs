using Eve.Dogma;
using Eve.Space;
using Eve.Structures;

namespace Eve.Services.Space.Tests;

/// <summary>
/// state, a record's state change reaches the simulation through the bus, and a hit is a state event of the record. The store, the timers and the bus
/// are the real ones; the simulation is the fake one.
/// </summary>
public sealed class SpaceStructuresTests
{
    private const int Astrahus = 35_832;
    private const int System = 30_100_032;
    private const long StructureId = 1_040_000_000_001;
    private const long Corporation = 98_000_001;
    private const long UnixEpochFileTime = 116_444_736_000_000_000L;

    private sealed class Rules : IStructureRulesSource
    {
        public StructureRules RulesOf(int typeId, int solarSystemId) =>
            new(StructureSize.Medium, SecurityBand.HighSec, true, 86_400_000L, 604_800_000L);
    }

    private static async Task<(StructureStore Store, StructureTimers Timers)> RecordsAsync(Rig rig)
    {
        await StructureStore.MigrateAsync(rig.Source, rig.StructureSchema);
        var store = new StructureStore(rig.Source, rig.StructureSchema);
        return (store, new StructureTimers(store, rig.Scheduler, rig.Events, new Rules(), () => 0.5));
    }

    /// <summary>A structure of the store in the given state (created, then given the snapshot).</summary>
    private static async Task SaveAsync(Rig rig, StructureStore store, long id, int system, StructureSnapshot snapshot,
        int typeId = Astrahus)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var created = new NewStructure(
            id, typeId, system, 1_000_000.0, 2_000.0, 3_000.0, 0.0, Corporation, 0, "Test Structure", "", 0,
            StructureTimes.DefaultReinforceWeekday, StructureTimes.DefaultReinforceHour);
        await store.CreateAsync(connection, transaction, created);
        await store.SaveAsync(connection, transaction, snapshot with { StructureId = id });
        await transaction.CommitAsync();
    }

    private static long NowMs(Rig rig) => rig.Now;

    [PgFact]
    public async Task A_system_puts_its_structures_in_space_with_the_static_vitals_and_the_record_state()
    {
        await using var rig = await Rig.CreateAsync();
        var (store, timers) = await RecordsAsync(rig);
        var now = NowMs(rig);
        await SaveAsync(rig, store, StructureId, System, new StructureSnapshot
        {
            State = StructureState.Anchoring, Upkeep = UpkeepState.LowPower, StateStartedMs = now, StateEndsMs = now + 3_600_000,
        });
        await SaveAsync(rig, store, StructureId + 1, System, new StructureSnapshot { State = StructureState.Unanchored });
        var structures = new SpaceStructures(rig.Sim, rig.Space, rig.Source, store, timers, rig.Statics);

        await structures.RestoreAsync(System);

        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>());
        var type = rig.Statics.Type(Astrahus)!;
        Assert.Equal(StructureId, placed.StructureId);
        Assert.Equal(type.GroupId, placed.GroupId);
        Assert.Equal(type.Attributes[263], placed.Health.ShieldCapacity);
        Assert.Equal(type.Attributes[265], placed.Health.ArmorHp);
        Assert.Equal(type.Attributes[9], placed.Health.StructureHp);
        Assert.Equal(type.Attributes[2034], placed.Health.PerSecondLimit[0]);
        Assert.Equal(12, placed.Health.Resonances.Count);
        Assert.Equal(StructureState.Anchoring, placed.Status.State);
        Assert.Equal(now * 10_000 + UnixEpochFileTime, placed.Status.Timer!.Value.Start);

        await structures.RestoreAsync(System + 1);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>());
    }

    [PgFact]
    public async Task A_restarted_scene_restores_the_Ansiblex_charge_revision_after_placement()
    {
        await using var rig = await Rig.CreateAsync();
        var (store, timers) = await RecordsAsync(rig);
        await SaveAsync(rig, store, StructureId, System,
            new StructureSnapshot { State = StructureState.ShieldVulnerable, Upkeep = UpkeepState.FullPower },
            StructureStore.AnsiblexJumpBridgeTypeId);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await store.SaveAnsiblexCapacitorAsync(connection, transaction, StructureId, 4_000, rig.Now, 7,
                CancellationToken.None);
            await transaction.CommitAsync();
        }

        var restarted = new SpaceStructures(rig.Sim, rig.Space, rig.Source,
            new StructureStore(rig.Source, rig.StructureSchema), timers, rig.Statics);
        await restarted.RestoreAsync(System);

        var messages = rig.Sim.Heard.Where(message => message is SimPlaceStructure or SimSetSlimField);
        Assert.Collection(messages,
            message => Assert.Equal(StructureId, Assert.IsType<SimPlaceStructure>(message).StructureId),
            message => Assert.Equal(new SimSetSlimField(StructureId, "component_jumpBridge", new SimSlimInt(7)), message));
    }

    [PgFact]
    public async Task A_state_change_of_the_record_reaches_the_simulation_through_the_bus()
    {
        await using var rig = await Rig.CreateAsync();
        var (store, timers) = await RecordsAsync(rig);
        var structures = new SpaceStructures(rig.Sim, rig.Space, rig.Source, store, timers, rig.Statics);
        structures.Subscribe(rig.Events);
        await rig.Events.PumpAsync();
        var now = NowMs(rig);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Events.PublishAsync(connection, transaction, StructureTimers.StateChangedTopic, new StructureStateChanged(
                StructureId, System, StructureState.ShieldVulnerable, UpkeepState.FullPower, new StructureTimerInfo(now, now + 3_600_000, 0), false, null, UnanchorEndsMs: now + StructureTimes.UnanchoringMs));
            await transaction.CommitAsync();
        }
        await rig.Events.PumpAsync();

        var set = Assert.Single(rig.Sim.Heard.OfType<SimSetStructureState>());
        Assert.Equal(System, set.SolarSystemId);
        Assert.Equal(StructureState.ShieldVulnerable, set.Status.State);
        Assert.Equal(now * 10_000 + UnixEpochFileTime, set.Status.Timer!.Value.Start);
        Assert.Equal(3_600_000L * 10_000, set.Status.Timer.Value.End - set.Status.Timer.Value.Start);
        Assert.Equal((now + StructureTimes.UnanchoringMs) * 10_000 + UnixEpochFileTime, set.Status.Unanchoring);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Events.PublishAsync(connection, transaction, StructureTimers.StateChangedTopic, new StructureStateChanged(
                StructureId, System, 0, 0, new StructureTimerInfo(0, 0, 0), false, "destroyed"));
            await transaction.CommitAsync();
        }
        await rig.Events.PumpAsync();
        var removed = Assert.Single(rig.Sim.Heard.OfType<SimRemoveStructure>());
        Assert.Equal(StructureId, removed.StructureId);
    }

    [PgTheory]
    [InlineData(StructureState.ShieldVulnerable, 0.63, 0.0, 0.0)]
    [InlineData(StructureState.ArmorVulnerable, 0.0, 0.42, 0.0)]
    [InlineData(StructureState.HullVulnerable, 0.0, 1.0, 0.38)]
    public async Task A_reloaded_structure_keeps_its_layers_cap_and_repair_deadline(int state, double shield, double armor, double hull)
    {
        await using var rig = await Rig.CreateAsync();
        var (store, timers) = await RecordsAsync(rig);
        await SaveAsync(rig, store, StructureId, System, new StructureSnapshot
        {
            State = state, StateStartedMs = rig.Now, Upkeep = UpkeepState.FullPower,
        });
        var structures = new SpaceStructures(rig.Sim, rig.Space, rig.Source, store, timers, rig.Statics);
        var sample = new SimStructureCheckpoint(state, rig.Now * 10_000 + UnixEpochFileTime,
            new SimCondition(hull, armor, shield, 1), 20, 30, 40);
        var hit = new SimStructureDamaged(StructureId, 0, true, Checkpoint: sample);
        rig.Sim.Deliver(Assert.IsType<SimStructureDamaged>(SimCodec.Decode(SimCodec.Encode(hit).AsMemory(4))));
        await rig.Space.QuiesceAsync();
        var paused = (await store.GetAsync(StructureId))!.Snapshot;
        Assert.Equal(rig.Now, paused.TimerPausedMs);
        Assert.True(paused.StateEndsMs > rig.Now);
        var restart = new SpaceStructures(rig.Sim, rig.Space, rig.Source, new StructureStore(rig.Source, rig.StructureSchema),
            timers, rig.Statics);
        await restart.RestoreAsync(System);
        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>());
        var decoded = Assert.IsType<SimPlaceStructure>(SimCodec.Decode(SimCodec.Encode(placed).AsMemory(4)));
        Assert.Equal(sample, decoded.Checkpoint);
        Assert.Equal(state, decoded.Status.State);
        Assert.Equal(paused.StateEndsMs * 10_000 + UnixEpochFileTime, decoded.Status.Timer!.Value.End);

        rig.Now = paused.StateEndsMs + 1;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var repair = await timers.ApplyAsync(connection, transaction, StructureId, new TimerDue());
        await transaction.CommitAsync();
        Assert.True(repair!.Repaired);
        await restart.RestoreAsync(System);
        var repaired = rig.Sim.Heard.OfType<SimPlaceStructure>().Last();
        Assert.Equal(StructureState.ShieldVulnerable, repaired.Status.State);
        Assert.Null(repaired.Checkpoint);
    }

    [PgFact]
    public async Task A_repair_waits_for_a_predeadline_hit_still_on_the_simulation_link()
    {
        await using var rig = await Rig.CreateAsync();
        var (store, timers) = await RecordsAsync(rig);
        timers.Register();
        var repairAt = rig.Now + StructureTimes.RepairMs;
        await SaveAsync(rig, store, StructureId, System, new StructureSnapshot
        {
            State = StructureState.ArmorVulnerable, Upkeep = UpkeepState.FullPower,
            StateStartedMs = rig.Now, StateEndsMs = repairAt,
        });
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await timers.EnsureScheduledAsync(connection, transaction);
            await transaction.CommitAsync();
        }
        _ = new SpaceStructures(rig.Sim, rig.Space, rig.Source, store, timers, rig.Statics);

        var hitAt = repairAt - 1;
        var checkpoint = new SimStructureCheckpoint(StructureState.ArmorVulnerable, hitAt * 10_000 + UnixEpochFileTime,
            new SimCondition(0, 0.4, 0, 1), 0, 300, 0);
        rig.Sim.SceneBodyRequested = request =>
        {
            Assert.Equal(StructureId, request.ItemId);
            Assert.Equal(SimSceneKey.SolarSystem(System), request.Scene);
            rig.Sim.SceneBodyRequested = null;
            rig.Sim.Deliver(new SimStructureDamaged(StructureId, 0, true, Checkpoint: checkpoint));
        };

        rig.Now = repairAt;
        await rig.Scheduler.RunDueAsync();
        await rig.Space.QuiesceAsync();
        var saved = Assert.IsType<StructureRecord>(await store.GetAsync(StructureId));
        Assert.Equal(StructureState.ArmorVulnerable, saved.Snapshot.State);
        Assert.Equal(hitAt, saved.Snapshot.TimerPausedMs);
        Assert.Equal(repairAt + StructureTimes.RepairResumeMs, saved.Snapshot.StateEndsMs);
        Assert.Null(rig.Sim.SceneBodyRequested);

        rig.Now = saved.Snapshot.StateEndsMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(StructureState.ShieldVulnerable, (await store.GetAsync(StructureId))!.Snapshot.State);
    }

    [PgFact]
    public async Task An_ordinary_hit_reaches_the_store_before_the_simulation_reconnects()
    {
        await using var rig = await Rig.CreateAsync();
        var (store, timers) = await RecordsAsync(rig);
        await SaveAsync(rig, store, StructureId, System, new StructureSnapshot
        {
            State = StructureState.ShieldVulnerable, StateStartedMs = rig.Now, Upkeep = UpkeepState.FullPower,
        });
        var structures = new SpaceStructures(rig.Sim, rig.Space, rig.Source, store, timers, rig.Statics);
        var checkpoint = new SimStructureCheckpoint(StructureState.ShieldVulnerable, rig.Now * 10_000 + UnixEpochFileTime,
            new SimCondition(0, 0, 0.98, 1), 20, 0, 0);
        rig.Sim.Deliver(new SimStructureDamaged(StructureId, 0, false, Checkpoint: checkpoint));
        rig.Sim.Lose();

        await structures.RestoreAsync(System);
        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>());
        Assert.Equal(checkpoint, placed.Checkpoint);
        Assert.Null(placed.Status.Timer);
    }

    [PgFact]
    public async Task A_hit_that_empties_the_shield_is_a_state_event_of_the_record_and_the_simulation_is_told_the_new_state()
    {
        await using var rig = await Rig.CreateAsync();
        var (store, timers) = await RecordsAsync(rig);
        var structures = new SpaceStructures(rig.Sim, rig.Space, rig.Source, store, timers, rig.Statics);
        structures.Subscribe(rig.Events);
        await rig.Events.PumpAsync();
        var now = NowMs(rig);
        await SaveAsync(rig, store, StructureId, System, new StructureSnapshot
        {
            State = StructureState.ShieldVulnerable, Upkeep = UpkeepState.FullPower, OnlineServices = 1, StateStartedMs = now,
        });

        await structures.DamageAsync(new SimStructureDamaged(StructureId, Depleted: 1, OverThreshold: true));
        await rig.Events.PumpAsync();

        var after = (await store.GetAsync(StructureId))!;
        Assert.Equal(StructureState.ArmorReinforce, after.Snapshot.State);
        var told = Assert.Single(rig.Sim.Heard.OfType<SimSetStructureState>());
        Assert.Equal(StructureState.ArmorReinforce, told.Status.State);
        Assert.NotNull(told.Status.Timer);

        // a hit on a structure the store does not have changes nothing
        await structures.DamageAsync(new SimStructureDamaged(StructureId + 99, Depleted: 1, OverThreshold: true));
        await rig.Events.PumpAsync();
        Assert.Single(rig.Sim.Heard.OfType<SimSetStructureState>());
    }

    [PgFact]
    public async Task A_damage_notice_the_simulation_sends_is_applied_to_the_record_through_the_received_message()
    {
        await using var rig = await Rig.CreateAsync();
        var (store, timers) = await RecordsAsync(rig);
        var structures = new SpaceStructures(rig.Sim, rig.Space, rig.Source, store, timers, rig.Statics);
        structures.Subscribe(rig.Events);
        await rig.Events.PumpAsync();
        var now = NowMs(rig);
        await SaveAsync(rig, store, StructureId, System, new StructureSnapshot
        {
            State = StructureState.ShieldVulnerable, Upkeep = UpkeepState.FullPower, OnlineServices = 1, StateStartedMs = now,
        });

        // the notice arrives as the link's receive loop delivers it; the host applies it in the background of the space sessions
        rig.Sim.Deliver(new SimStructureDamaged(StructureId, Depleted: 1, OverThreshold: true));

        var deadline = DateTime.UtcNow.AddSeconds(30);
        var after = (await store.GetAsync(StructureId))!;
        while (after.Snapshot.State == StructureState.ShieldVulnerable && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            after = (await store.GetAsync(StructureId))!;
        }
        Assert.Equal(StructureState.ArmorReinforce, after.Snapshot.State);
        await rig.Events.PumpAsync();
        var told = Assert.Single(rig.Sim.Heard.OfType<SimSetStructureState>());
        Assert.Equal(StructureState.ArmorReinforce, told.Status.State);
    }

    /// A large structure in low power: its shield's depletion makes its armor vulnerable (no reinforcement), and its armor's starts hull reinforcement.
    private sealed class LargeLowPowerRules : IStructureRulesSource
    {
        public StructureRules RulesOf(int typeId, int solarSystemId) =>
            new(StructureSize.Large, SecurityBand.HighSec, true, 86_400_000L, 604_800_000L);
    }

    [PgFact]
    public async Task Two_hits_that_empty_the_shield_then_the_armor_are_applied_in_the_order_the_simulation_sent_them()
    {
        await using var rig = await Rig.CreateAsync();
        await StructureStore.MigrateAsync(rig.Source, rig.StructureSchema);
        var store = new StructureStore(rig.Source, rig.StructureSchema);
        var timers = new StructureTimers(store, rig.Scheduler, rig.Events, new LargeLowPowerRules(), () => 0.5);
        var structures = new SpaceStructures(rig.Sim, rig.Space, rig.Source, store, timers, rig.Statics);
        structures.Subscribe(rig.Events);
        await rig.Events.PumpAsync();
        var now = NowMs(rig);
        await SaveAsync(rig, store, StructureId, System, new StructureSnapshot
        {
            State = StructureState.ShieldVulnerable, Upkeep = UpkeepState.LowPower, OnlineServices = 1, StateStartedMs = now,
        });

        // the simulation sends the shield's emptying, then the armor's: each is applied after the one before (the damage of a structure is ordered)
        rig.Sim.Deliver(new SimStructureDamaged(StructureId, Depleted: 1, OverThreshold: true));
        rig.Sim.Deliver(new SimStructureDamaged(StructureId, Depleted: 2, OverThreshold: true));
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if ((await store.GetAsync(StructureId))!.Snapshot.State == StructureState.HullReinforce)
                break;
            await Task.Delay(25);
        }

        Assert.Equal(StructureState.HullReinforce, (await store.GetAsync(StructureId))!.Snapshot.State);
    }
}
