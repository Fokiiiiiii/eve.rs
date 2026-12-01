using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services.Dogma;
using Eve.Services.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>A gun that takes charges: what the host tells the simulation to fire (the damage of the charge, its rounds), the refusal of an empty gun, and the rounds the simulation says were spent.</summary>
public class AmmoHostTests
{
    private const int RailgunI = 10678, Antimatter = 222, GatlingPulseLaserI = 450, ImperialNavyMultifrequencyS = 23071, Slot = 28;

    /// <summary>A pilot in space whose slot 28 holds a 125mm Railgun I (online), loaded with antimatter when <paramref name="loaded"/>.</summary>
    internal static async Task<(ClientSession Session, Eve.Characters.Created Character, long Gun)> ArmedInSpaceAsync(Rig rig, bool loaded)
    {
        var character = await rig.NewCharacterAsync();
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, character.ShipId + 3, character.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var granted = (await rig.Ships.GrantAsync(character.CharacterId, RailgunI, 1, singleton: true))!.Single().After;
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, granted.Id, Rig.Station, character.ShipId, Slot, 1));
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.SetOnlineAsync(character.CharacterId, character.ShipId, granted.Id, true));
        if (loaded)
        {
            var ammunition = (await rig.Ships.GrantAsync(character.CharacterId, Antimatter, 500, singleton: false))!.Single().After;
            Assert.IsType<Eve.Ships.AmmoChanged>(await rig.Ships.LoadAmmoAsync(character.CharacterId, character.ShipId, [granted.Id], [ammunition.Id], Rig.Station));
        }
        var session = await rig.SessionAsync(character, 1);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Events.Of(session);
        return (session, character, granted.Id);
    }

    [PgFact]
    public async Task A_loaded_gun_is_started_with_its_charge_its_rounds_and_the_damage_of_the_charge()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await ArmedInSpaceAsync(rig, loaded: true);

        var answer = await rig.Space.ActivateAsync(session, gun, "projectileFired", 980050000105, 1000, CancellationToken.None);

        Assert.Equal(ModuleResult.Done, answer);
        var turret = Assert.IsType<SimTurret>(Assert.IsType<SimActivate>(rig.Sim.Heard.Last()).Effect.Turret);
        // a client (the account is not one named for reloads) has its gun stopped when its rounds are spent: the simulation does not park it
        Assert.Equal(new SimTurretCharge(Antimatter, Slot, 80, 1, Reloads: false), turret.Charge);
        // the shot is the damage of the charge (antimatter: 7 kinetic, 5 thermal) times the damage multiplier of the gun, none of it the gun's own
        var snapshot = (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!;
        var multiplier = snapshot.World.Get(gun, 64);
        Assert.Equal(Math.Round(5 * multiplier, 6), turret.RawDamage[1], 6);
        Assert.Equal(Math.Round(7 * multiplier, 6), turret.RawDamage[2], 6);
        Assert.True(turret.RawDamage[1] > 0 && turret.RawDamage[2] > 0 && turret.RawDamage[0] == 0 && turret.RawDamage[3] == 0, string.Join(",", turret.RawDamage));
        // antimatter halves the optimal range: the one the simulation is given and the client is told is the loaded gun's
        var told = rig.Sim.Heard.OfType<SimActivate>().Last().Effect.OnChanges.Single(c => c.AttributeId == 54);
        Assert.Equal(turret.OptimalRange, told.Value);
        Assert.Equal(snapshot.World.Get(gun, 54), turret.OptimalRange, 3);
    }

    [PgTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_ordinary_laser_crystal_loaded_docked_or_in_space_reaches_the_simulation_as_reusable(bool loadDocked)
    {
        const int MultifrequencyS = 246;
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, character.ShipId + 3, character.ShipId, Rig.Station, ItemFlags.Hangar, null));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new Eve.Skills.CharacterSkill(3303, 1, 0), new Eve.Skills.CharacterSkill(3300, 1, 0)]);
            await transaction.CommitAsync();
        }
        var laser = (await rig.Ships.GrantAsync(character.CharacterId, GatlingPulseLaserI, 1, singleton: true))!.Single().After;
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, laser.Id, Rig.Station, character.ShipId, Slot, 1));
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.SetOnlineAsync(character.CharacterId, character.ShipId, laser.Id, true));
        var stack = (await rig.Ships.GrantAsync(character.CharacterId, MultifrequencyS, 1, singleton: false))!.Single().After;
        var ammoLocation = loadDocked ? Rig.Station : character.ShipId;
        if (!loadDocked)
            Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, stack.Id, Rig.Station, character.ShipId, ItemFlags.Cargo, 1));

        var session = await rig.SessionAsync(character, 1);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (_, _) => Task.CompletedTask);
        rig.Registry.Register(new DogmaIMService(rig.Statics, rig.Ships, () => rig.Now,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null), space: rig.Space, modules: rig.Space, rounds: rig.Space, localTimers: timers));

        async Task<PyValue> DogmaCallAsync(string method, params PyValue[] args)
        {
            var place = session.DockedLocationId ?? session.GetInt("solarsystemid")!.Value;
            var reply = Assert.IsType<PyTuple>(await rig.RegisteredCallAsync(session, "dogmaIM", "MachoBindObject",
                Py.Tuple(new PyLong(place), new PyInt(session.DockedLocationId is null ? 5 : 15)),
                Py.Tuple(new PyStr(method), new PyTuple(args), PyNone.Instance)));
            return reply.Items[1];
        }

        async Task LoadAsync()
        {
            Assert.IsType<PyNone>(await DogmaCallAsync("LoadAmmo", new PyLong(character.ShipId),
                new PyLong(laser.Id), new PyList([new PyLong(stack.Id)]), new PyLong(ammoLocation)));
        }

        if (loadDocked)
            await LoadAsync();
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False);
        await rig.BindBeyonceAsync(session);
        if (!loadDocked)
        {
            Events.Of(session);
            await LoadAsync();
            await Rig.UntilAsync(() => Events.Of(session).Any(e => e.Name == "OnGodmaPrimeItem"));
        }

        var snapshot = (await rig.Ships.LoadAsync(character.CharacterId))!;
        var loaded = Assert.Single(snapshot.Charges);
        Assert.Equal((stack.Id, MultifrequencyS, Slot, 1L), (loaded.Id, loaded.TypeId, loaded.Flag, loaded.Quantity));
        Assert.Equal(new PyInt(1), await DogmaCallAsync("Activate", new PyLong(laser.Id), new PyStr("targetAttack"), new PyLong(980050000105), new PyInt(2)));
        var fired = Assert.Single(rig.Sim.Heard.OfType<SimActivate>());
        Assert.Equal(new SimTurretCharge(MultifrequencyS, Slot, 1, 0), fired.Effect.Turret!.Charge);
    }

    [PgFact]
    public async Task A_damageable_laser_crystal_keeps_its_round_and_is_worn_by_each_firing_cycle()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, character.ShipId + 3, character.ShipId, Rig.Station, ItemFlags.Hangar, null));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new Eve.Skills.CharacterSkill(3303, 1, 0), new Eve.Skills.CharacterSkill(3300, 1, 0)]);
            await transaction.CommitAsync();
        }
        var laser = (await rig.Ships.GrantAsync(character.CharacterId, GatlingPulseLaserI, 1, singleton: true))!.Single().After;
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, laser.Id, Rig.Station, character.ShipId, Slot, 1));
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.SetOnlineAsync(character.CharacterId, character.ShipId, laser.Id, true));
        var stack = (await rig.Ships.GrantAsync(character.CharacterId, ImperialNavyMultifrequencyS, 10, singleton: false))!.Single().After;
        Assert.IsType<Eve.Ships.AmmoChanged>(await rig.Ships.LoadAmmoAsync(character.CharacterId, character.ShipId, [laser.Id], [stack.Id], Rig.Station));
        var crystal = (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!.Charges.Single();

        var session = await rig.SessionAsync(character, 1);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Events.Of(session);

        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, laser.Id, "targetAttack", 980050000105, 1000, CancellationToken.None));
        var charge = Assert.IsType<SimTurret>(Assert.IsType<SimActivate>(rig.Sim.Heard.Last()).Effect.Turret).Charge!;

        // A laser crystal is a durable item, not a round spent by each cycle.
        Assert.Equal(0, charge.PerCycle);
        Assert.Equal(new SimCrystalWear(1, 0.00025, 1, 0), charge.CrystalWear);

        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, laser.Id, 1, crystal.TypeId, 0.00025));
        Item? worn = null;
        for (var attempt = 0; attempt < 100 && (worn = await rig.Items.GetAsync(crystal.Id))?.CustomInfo is null; attempt++)
        {
            await Task.Delay(50);
        }
        Assert.NotNull(worn?.CustomInfo);
        Assert.Equal(0.00025, double.Parse((await rig.Items.GetAsync(crystal.Id))!.CustomInfo!, System.Globalization.CultureInfo.InvariantCulture), 12);
        var snapshot = (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!;
        Assert.Equal(1, snapshot.Charges.Single().Quantity);
        Assert.Equal(0.00025, snapshot.World.Get(crystal.Id, 3), 12);

        // The simulator reports absolute wear so a duplicate cycle delivery cannot add it twice.
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, laser.Id, 1, crystal.TypeId, 0.00025));
        await Task.Delay(100);
        Assert.Equal("0.00025", (await rig.Items.GetAsync(crystal.Id))!.CustomInfo);

        var persist = rig.Space.CrystalWriter;
        var burnAttempts = 0;
        rig.Space.CrystalWriter = (owner, item, type, damage) =>
        {
            if (damage == 1.0 && Interlocked.Increment(ref burnAttempts) == 1)
                throw new IOException("temporary write failure");
            return persist(owner, item, type, damage);
        };
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, laser.Id, 0, crystal.TypeId, 1.0));
        for (var attempt = 0; attempt < 100 && await rig.Items.GetAsync(crystal.Id) is not null; attempt++)
        {
            await Task.Delay(50);
        }
        Assert.Null(await rig.Items.GetAsync(crystal.Id));
        Assert.Equal(2, burnAttempts);
        Assert.Empty((await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!.Charges);

        // A replay after an ambiguous commit must not burn a replacement of the same type.
        await using var inventory = await rig.Source.OpenConnectionAsync();
        await using var replacementTransaction = await inventory.BeginTransactionAsync();
        var replacement = await rig.Items.CreateAsync(inventory, replacementTransaction,
            new NewItem(crystal.TypeId, character.CharacterId, character.ShipId, Slot, 1));
        await replacementTransaction.CommitAsync();
        var replay = await rig.Ships.ApplyWeaponCrystalDamageAsync(character.CharacterId, crystal.Id, crystal.TypeId, 1.0);
        Assert.False(replay.Changed);
        Assert.NotNull(await rig.Items.GetAsync(replacement));
    }

    [PgFact]
    public async Task A_charge_capacity_at_a_binary_float_boundary_is_preserved_in_the_simulation()
    {
        static async Task<DogmaStatic> FloatingCapacityStatics(DogmaStatic statics)
        {
            await statics.EnsureTypesAsync([RailgunI, Antimatter], CancellationToken.None);
            var module = statics.Type(RailgunI)!;
            var moduleAttributes = module.Attributes.ToDictionary();
            moduleAttributes[AmmoRules.CapacityAttribute] = 0.6;
            var charge = statics.Type(Antimatter)!;
            var chargeAttributes = charge.Attributes.ToDictionary();
            chargeAttributes[AmmoRules.VolumeAttribute] = 0.05;
            return statics.WithFixtures([
                module with { Attributes = moduleAttributes },
                charge with { Attributes = chargeAttributes },
            ]);
        }

        await using var rig = await Rig.CreateAsync(staticsOverride: FloatingCapacityStatics);
        var (session, character, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var loaded = (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!;
        Assert.Equal(12, loaded.Charges.Single().Quantity);

        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, gun, "projectileFired", 980050000105, 1000, CancellationToken.None));
        var turret = Assert.IsType<SimTurret>(Assert.IsType<SimActivate>(rig.Sim.Heard.Last()).Effect.Turret);
        Assert.Equal(12, turret.Charge!.Rounds);
    }

    [PgFact]
    public async Task A_client_gun_whose_rounds_run_out_is_not_reloaded_by_the_host()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var dry = new List<SpentGun>();
        rig.Space.GunRanDry += dry.Add;

        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, gun, "projectileFired", 980050000105, 1000, CancellationToken.None));
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 0));

        Assert.Empty(dry);
        Assert.DoesNotContain(rig.Sim.Heard, message => message is SimAdjustCharge);
    }

    [PgFact]
    public async Task A_bot_account_named_for_reloads_has_its_gun_loaded_from_its_hold_when_the_rounds_run_out()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        rig.Space.AutoReloadUsers = new HashSet<long> { 34 };
        var dry = new List<SpentGun>();
        rig.Space.GunRanDry += dry.Add;

        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(session, gun, "projectileFired", 980050000105, 1000, CancellationToken.None));
        var turret = Assert.IsType<SimTurret>(Assert.IsType<SimActivate>(rig.Sim.Heard.Last()).Effect.Turret);
        Assert.Equal(new SimTurretCharge(Antimatter, Slot, 80, 1, Reloads: true), turret.Charge);
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 0));

        Assert.Equal([gun], dry.Select(spent => spent.ModuleId));
    }

    [PgFact]
    public async Task A_gun_with_nothing_in_it_is_refused_before_it_is_asked_for_a_target()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, gun) = await ArmedInSpaceAsync(rig, loaded: false);
        var heard = rig.Sim.Heard.Count;

        var answer = await rig.Space.ActivateAsync(session, gun, "projectileFired", 0, 1000, CancellationToken.None);

        Assert.Equal(ModuleResult.Refusal("NO_AMMO", RailgunI, "125mm Railgun I"), answer);
        Assert.Equal(heard, rig.Sim.Heard.Count);
    }

    [PgFact]
    public async Task The_rounds_the_simulation_says_are_spent_are_kept_and_the_last_one_takes_the_charge_away()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await ArmedInSpaceAsync(rig, loaded: true);

        async Task<long?> RoundsAsync() => (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!.Charges.SingleOrDefault()?.Quantity;
        async Task WaitForAsync(long? expected)
        {
            for (var i = 0; i < 100 && await RoundsAsync() != expected; i++)
            {
                await Task.Delay(50);
            }
            Assert.Equal(expected, await RoundsAsync());
        }

        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 79));
        await WaitForAsync(79);
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 0));
        await WaitForAsync(null);
    }

    /// <summary>The writing of the rounds spent is held until the test lets it go, and what was written is kept.</summary>
    private sealed class HeldWriter(Rig rig)
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(long Module, long Rounds)> Written { get; } = [];

        public async Task WriteAsync(long character, long module, long rounds)
        {
            Started.TrySetResult();
            await Gate.Task;
            lock (Written)
            {
                Written.Add((module, rounds));
            }
            await rig.Ships.SpendChargeAsync(character, module, rounds);
        }
    }

    [PgFact]

    public async Task A_ship_that_docks_is_not_moved_before_the_rounds_its_guns_spent_are_written()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var writer = new HeldWriter(rig);
        rig.Space.ChargeWriter = writer.WriteAsync;

        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 79));
        await writer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 78));
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station));
        await Task.Delay(700);
        Assert.Null(session.GetInt("stationid")); // the dock waits for all spent rounds to persist
        Assert.Empty(writer.Written);

        writer.Gate.SetResult();
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station);

        // Both reported snapshots are persisted in order; the docked ship keeps the final count.
        Assert.Equal([(gun, 79L), (gun, 78L)], writer.Written.ToArray());
        var snapshot = (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!;
        Assert.Equal(78, snapshot.Charges.Single().Quantity);
    }

    [PgFact]
    public async Task A_gun_is_started_with_the_rounds_it_has_left_and_not_the_rounds_it_had()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var writer = new HeldWriter(rig);
        rig.Space.ChargeWriter = writer.WriteAsync;
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 3));

        var started = rig.Space.ActivateAsync(session, gun, "projectileFired", 980050000105, 1000, CancellationToken.None);
        await Task.Delay(700);
        Assert.False(started.IsCompleted); // the order waits for the count
        writer.Gate.SetResult();
        Assert.Equal(ModuleResult.Done, await started);

        var heard = Assert.IsType<SimActivate>(rig.Sim.Heard.Last());
        Assert.Equal(3, heard.Effect.Turret!.Charge!.Rounds);
    }

    [PgFact]
    public async Task A_session_that_ends_has_its_rounds_written_before_its_ship_is_put_back_and_the_host_stopping_waits_for_them()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var writer = new HeldWriter(rig);
        rig.Space.ChargeWriter = writer.WriteAsync;
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 70));
        var system = (int)session.GetInt("solarsystemid")!.Value;

        session.Close();
        await Task.Delay(700);
        Assert.Null(await rig.SpaceItems.GetAsync(character.ShipId)); // disconnect waits for the rounds before saving the position
        writer.Gate.SetResult();
        await rig.Space.QuiesceAsync();
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((long)system, ship.LocationId);
        Assert.Equal(Eve.Ships.CharacterShips.InSpaceFlag, ship.Flag);
        Assert.Equal(system, (await rig.SpaceItems.GetAsync(character.ShipId))!.SolarSystemId);
        Assert.Equal(70, (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!.Charges.Single().Quantity);

        // and when the host stops
        var other = new HeldWriter(rig);
        rig.Space.ChargeWriter = other.WriteAsync;
        var second = await rig.NewCharacterAsync("Space Second", 2);
        Assert.NotNull(second);
        rig.Space.EnqueueForTest(777, character.CharacterId, gun, 60);
        var stopping = Task.Run(rig.Space.Dispose);
        await Task.Delay(700);
        Assert.False(stopping.IsCompleted);
        other.Gate.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains((gun, 60L), other.Written);
    }

    [PgFact]
    public async Task A_session_that_ends_keeps_its_ammo_spent_after_the_database_recovers_from_repeated_failures()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var attempts = 0;
        rig.Space.ChargeWriter = async (owner, module, rounds) =>
        {
            if (Interlocked.Increment(ref attempts) <= 4)
                throw new InvalidOperationException("temporary database outage");
            await rig.Ships.SpendChargeAsync(owner, module, rounds);
        };
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 70));

        session.Close();
        await rig.Space.QuiesceAsync();

        Assert.Equal(70, (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!.Charges.Single().Quantity);
        Assert.Equal(5, attempts);
    }

    [PgFact]
    public async Task A_session_close_waits_for_ammunition_persistence_after_the_queue_wait_limit()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Space.ChargeWriter = async (owner, module, rounds) =>
        {
            writerStarted.TrySetResult();
            await writerGate.Task;
            await rig.Ships.SpendChargeAsync(owner, module, rounds);
            writerFinished.TrySetResult();
        };
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 70));
        await writerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        session.Close();
        var closing = rig.Space.QuiesceAsync(TimeSpan.FromSeconds(25));
        await Task.Delay(TimeSpan.FromSeconds(16));
        var closeReturnedBeforeTheWrite = closing.IsCompleted;
        var roundsBeforeRelease = (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!.Charges.Single().Quantity;
        writerGate.TrySetResult();
        await writerFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await closing;

        Assert.False(closeReturnedBeforeTheWrite, "session close proceeded while the spent rounds were still pending");
        Assert.Equal(80, roundsBeforeRelease);
        Assert.Equal(70, (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!.Charges.Single().Quantity);
    }

    [PgFact]
    public async Task A_gun_activation_does_not_reload_stale_rounds_after_the_queue_wait_limit()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Space.ChargeWriter = async (owner, module, rounds) =>
        {
            writerStarted.TrySetResult();
            await writerGate.Task;
            await rig.Ships.SpendChargeAsync(owner, module, rounds);
            writerFinished.TrySetResult();
        };
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 70));
        await writerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var activation = rig.Space.ActivateAsync(session, gun, "projectileFired", 980050000105, 1000, CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(16));
        var activationReturnedBeforeTheWrite = activation.IsCompleted;
        var activationSentBeforeTheWrite = rig.Sim.Heard.OfType<SimActivate>().Any();
        writerGate.TrySetResult();
        await writerFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var answer = await activation.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(activationReturnedBeforeTheWrite, "activation read the charge before the spent rounds were persisted");
        Assert.False(activationSentBeforeTheWrite, "activation sent stale rounds to the simulation");
        Assert.Equal(ModuleResult.Done, answer);
        var request = Assert.IsType<SimActivate>(rig.Sim.Heard.Last());
        Assert.Equal(70, request.Effect.Turret!.Charge!.Rounds);
    }

    [PgFact]
    public async Task A_change_of_the_rounds_of_a_gun_that_runs_is_made_after_the_counts_told_before_the_answer_and_before_those_told_after_it()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, gun) = await ArmedInSpaceAsync(rig, loaded: true);
        var order = new List<string>();
        // writing a count takes a while, so what the simulation tells meanwhile is waiting on the lane together
        rig.Space.ChargeWriter = async (_, _, rounds) =>
        {
            await Task.Delay(150);
            lock (order)
            {
                order.Add($"count {rounds}");
            }
        };
        // the simulation told that the gun was down to 2 rounds, answered that it has 80 now, and went on shooting
        rig.Sim.AdjustAnswer = request =>
        {
            rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 2));
            return new SimChargeAdjusted(request.RequestId, true, 2, 80);
        };
        rig.Sim.AfterAnswer = _ => rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 79));

        var done = await rig.Space.AdjustAsync(
            session, gun, Antimatter, new Eve.Services.Ships.RoundsChange.Add(80, 100),
            rounds =>
            {
                lock (order)
                {
                    order.Add($"adjust {rounds.Before} to {rounds.After}");
                }
                return Task.FromResult(7);
            },
            CancellationToken.None);

        Assert.Equal(7, done);
        var request = Assert.IsType<SimAdjustCharge>(rig.Sim.Heard.Last());
        Assert.Equal((gun, Antimatter, new SimChargeOp.Add(80, 100)), (request.ModuleId, request.ChargeType, request.Op));
        await Rig.UntilAsync(() => { lock (order) { return order.Count == 3; } });
        lock (order)
        {
            Assert.Equal(["count 2", "adjust 2 to 80", "count 79"], order);
        }
    }

    [PgFact]
    public async Task A_gun_that_does_not_run_is_answered_so_and_a_pilot_who_is_not_in_space_has_no_gun_that_runs()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, gun) = await ArmedInSpaceAsync(rig, loaded: true);

        var idle = await rig.Space.AdjustAsync(session, gun, 0, new Eve.Services.Ships.RoundsChange.Remove(0), rounds => Task.FromResult(rounds), CancellationToken.None);
        Assert.Equal(Eve.Ships.GunRounds.Idle, idle);

        var heard = rig.Sim.Heard.Count;
        var stranger = await rig.SessionAsync(await rig.NewCharacterAsync("Space Stranger", 2), 99);
        var none = await rig.Space.AdjustAsync(stranger, gun, 0, new Eve.Services.Ships.RoundsChange.Remove(5), rounds => Task.FromResult(rounds), CancellationToken.None);
        Assert.Equal(Eve.Ships.GunRounds.Idle, none);
        Assert.Equal(heard, rig.Sim.Heard.Count); // the simulation is not asked about a ship it does not have
    }

    [PgFact]
    public async Task A_simulation_that_cannot_be_reached_fails_the_change_and_the_rounds_a_hold_was_short_of_are_taken_back()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, gun) = await ArmedInSpaceAsync(rig, loaded: true);

        rig.Space.GiveBack(session, gun, 60);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimAdjustCharge>().Any(a => a.Op is SimChargeOp.Remove { Quantity: 60 } && a.ModuleId == gun));

        rig.Sim.IsConnected = false;
        await Assert.ThrowsAsync<SimUnavailableException>(() => rig.Space.AdjustAsync(
            session, gun, Antimatter, new Eve.Services.Ships.RoundsChange.Add(80, 1), rounds => Task.FromResult(rounds), CancellationToken.None));
    }
}
