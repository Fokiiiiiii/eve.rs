using Eve.Marshal;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class CombatLogoffRestoreTests
{
    [Fact]
    public async Task Combat_logoff_gate_keeps_waiters_on_the_same_ship_and_releases_the_key()
    {
        var locks = new CombatLogoffLocks();
        using var expiry = await locks.AcquireAsync(10, CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        var canceledRestore = locks.AcquireAsync(10, canceled.Token).AsTask();
        var login = locks.AcquireAsync(10, CancellationToken.None).AsTask();
        Assert.False(login.IsCompleted);
        using (await locks.AcquireAsync(11, CancellationToken.None))
            Assert.Equal(2, locks.Count);

        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRestore);
        expiry.Dispose();
        Task<CombatLogoffLocks.Lease> competingExpiry;
        using (await login)
        {
            competingExpiry = locks.AcquireAsync(10, CancellationToken.None).AsTask();
            Assert.False(competingExpiry.IsCompleted);
            Assert.Equal(1, locks.Count);
        }
        using (await competingExpiry)
            Assert.Equal(1, locks.Count);
        Assert.Equal(0, locks.Count);
    }

    [PgFact]
    public async Task Character_selection_shows_undocked_when_the_saved_ship_will_reenter_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var shipObject = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", shipObject, new PyLong(character.ShipId), PyBool.False);
        await rig.Space.OnCharacterLeavingAsync(session, character.CharacterId, CancellationToken.None);
        session.Close();

        var saved = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        var persisted = (await rig.Characters.GetAsync(character.CharacterId))!;
        var ship = await rig.Items.GetAsync(character.ShipId);
        var reenter = await rig.SessionAsync(character, 2);
        var location = await rig.Space.ReadSelectionLocationAsync(reenter, persisted, ship, CancellationToken.None);
        Assert.Null(location.Station);
        Assert.Equal(saved.SolarSystemId, location.System);
        var attributes = (await rig.Space.GetSessionAttributesAsync(reenter, character.CharacterId, CancellationToken.None))
            .ToDictionary(attribute => attribute.Name, attribute => attribute.Value);
        Assert.Equal(PyNone.Instance, attributes["stationid"]);
        Assert.Equal(new PyInt(location.System), attributes["solarsystemid"]);
        Assert.True(persisted.StationId > 0);
    }

    [PgTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_due_combat_logoff_hull_reenters_at_the_same_pose_whether_login_or_the_sweep_runs_first(
        bool sweepFirst, bool aggressionRenewed)
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var boundShip = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", boundShip, new PyLong(character.ShipId), PyBool.False);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var deadline = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        var aggression = deadline;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, aggression, 0, 0, Eve.Crimewatch.Flag.None, 0, system));

        session.Close();
        await rig.Space.QuiesceAsync();
        var pose = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal(SpaceItemKind.CombatLogoffShip, pose.Kind);
        Assert.Equal(deadline, pose.ExpiresAtMs);
        rig.Now = deadline;
        if (aggressionRenewed)
            aggression += Eve.Crimewatch.CombatState.PvpDurationMs;
        var previousMessages = rig.Sim.Heard.Count;
        if (sweepFirst)
            await rig.Space.ExpireCombatLogoffShipAsync(pose);

        var returning = await rig.SessionAsync(character, 2);
        var persistedCharacter = (await rig.Characters.GetAsync(character.CharacterId))!;
        var selection = await rig.Space.ReadSelectionLocationAsync(returning, persistedCharacter,
            await rig.Items.GetAsync(character.ShipId), CancellationToken.None);
        Assert.Null(selection.Station);
        Assert.Equal(system, selection.System);
        foreach (var (name, value) in await rig.Space.GetSessionAttributesAsync(returning, character.CharacterId, CancellationToken.None))
            returning.Set(name, value);

        var resolved = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal(aggressionRenewed ? SpaceItemKind.CombatLogoffShip : SpaceItemKind.ActiveShip, resolved.Kind);
        Assert.Equal(aggressionRenewed ? aggression : long.MaxValue, resolved.ExpiresAtMs);
        Assert.Equal(aggressionRenewed ? 0 : 1, rig.Sim.Heard.Skip(previousMessages).OfType<SimRemoveUnpilotedShip>().Count());

        await rig.Space.OnCharacterEnteredAsync(returning, character.CharacterId, CancellationToken.None);
        await rig.Space.ExpireCombatLogoffShipAsync(pose);
        var messages = rig.Sim.Heard.Skip(previousMessages).ToArray();
        var enter = Assert.Single(messages.OfType<SimEnter>(), item => item.Ship.ShipId == character.ShipId);
        Assert.Equal(pose.Position, enter.Position);
        Assert.Equal(pose.Direction, enter.Direction);
        Assert.Single(messages.OfType<SimRemoveUnpilotedShip>(), removal => removal.ShipId == character.ShipId);
        Assert.Null(await rig.SpaceItems.GetAsync(character.ShipId));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_preserves_damaged_ship_condition_when_loading_the_saved_pose_after_restart(bool combat)
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var boundShip = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", boundShip, new PyLong(character.ShipId), PyBool.False);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var deadline = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        if (combat)
            rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
                new Eve.Crimewatch.CombatState(0, deadline, 0, 0, Eve.Crimewatch.Flag.None, 0, system));
        var damage = new SimCondition(0.37, 0.42, 0.16, 0.58);
        rig.Sim.ConditionAnswer = damage;
        var expected = new Eve.Fitting.ShipCondition(0.37, 0.58, 0.16, 0.42, false);

        session.Close();
        await rig.Space.QuiesceAsync();
        var saved = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal(combat ? SpaceItemKind.CombatLogoffShip : SpaceItemKind.ActiveShip, saved.Kind);
        Assert.Equal(expected, await rig.Modules.ShipConditionAsync(character.ShipId));

        var freshSimulation = new FakeSim();
        freshSimulation.RemoveUnpilotedShipAnswer = command =>
            new SimRemoveUnpilotedShipReply(command.RequestId, command.Scene, command.ShipId, false, "SCENE_NOT_LOADED");
        using var restarted = new SpaceSessions(freshSimulation, rig.Ships, rig.Statics, rig.Stations, rig.Systems,
            () => rig.Now, spaceItems: rig.SpaceItems);
        if (combat)
            rig.Now = deadline;
        var returning = await rig.SessionAsync(character, 2);
        foreach (var (name, value) in await restarted.GetSessionAttributesAsync(returning, character.CharacterId, CancellationToken.None))
            returning.Set(name, value);
        await restarted.OnCharacterEnteredAsync(returning, character.CharacterId, CancellationToken.None);

        var enter = Assert.Single(freshSimulation.Heard.OfType<SimEnter>(), item => item.Ship.ShipId == character.ShipId);
        Assert.Equal(saved.Position, enter.Position);
        Assert.Equal(damage, enter.Ship.Condition);
        Assert.Equal(expected, await rig.Modules.ShipConditionAsync(character.ShipId));
    }

    [PgFact]
    public async Task A_resumed_CONCORD_response_resolves_an_offline_ship_after_the_host_restarts()
    {
        var waits = new List<(TimeSpan After, TaskCompletionSource Done)>();
        using var timers = new Eve.Scheduler.LocalTimers(delay: (after, token) =>
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (waits) waits.Add((after, done));
            return done.Task.WaitAsync(token);
        });
        var authority = Eve.Npc.NpcAuthority.Load();
        await using var rig = await Rig.CreateAsync(localTimers: timers, npcAuthority: authority);
        var character = await rig.NewCharacterAsync("Concord Restart Pilot");
        var session = await rig.SessionAsync(character, 1);
        var shipObject = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", shipObject,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var expiresAt = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, expiresAt, 0, long.MaxValue, Eve.Crimewatch.Flag.Criminal, 0, systemId));
        session.Close();
        await rig.Space.QuiesceAsync();
        var persisted = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        var snapshot = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(character.CharacterId));
        Assert.Equal(SpaceItemKind.CombatLogoffShip, persisted.Kind);
        Assert.Equal((character.CharacterId, (long)systemId, 3),
            (persisted.CharacterId, (long)persisted.SolarSystemId, persisted.Position.Count));
        Assert.True(persisted.ExpiresAtMs > rig.Now);
        Assert.Equal((persisted.ItemId, persisted.CharacterId, (long)systemId),
            (snapshot.Ship.Id, snapshot.Character.Id, snapshot.Character.SolarSystemId));
        Assert.Equal(persisted.ItemId, snapshot.Ship.Id);
        Assert.Equal((long?)persisted.ItemId, snapshot.Character.ShipId);
        Assert.Equal((long)systemId, snapshot.Ship.LocationId);
        Assert.Equal((long)systemId, snapshot.Character.SolarSystemId);
        Assert.Equal(CharacterShips.InSpaceFlag, snapshot.Ship.Flag);

        var restartLog = new List<string>();
        using var restarted = new SpaceSessions(
            rig.Sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems, () => rig.Now, restartLog.Add,
            localTimers: timers, spaceItems: rig.SpaceItems)
        {
            Npcs = rig.Space.Npcs,
            CrimewatchStateOf = rig.Space.CrimewatchStateOf,
        };
        Assert.NotNull(restarted.Npcs);
        var hydrate = typeof(SpaceSessions).GetMethod(
            "FindOfflineCombatLogoffShipAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var hydrated = await (Task<SpaceItem?>)hydrate.Invoke(
            restarted, [character.CharacterId, (long)systemId, 0L, CancellationToken.None])!;
        Assert.NotNull(hydrated);

        var handled = await restarted.RespondToCriminalAsync(character.CharacterId, systemId, attackerShipId: 0);
        Assert.True(handled,
            $"expires={persisted.ExpiresAtMs} now={rig.Now} characterShip={snapshot.Character.ShipId}; " +
            $"messages={string.Join(",", rig.Sim.Heard.Select(message => message.GetType().Name))}; " +
            $"logs={string.Join(" | ", restartLog)}");
        Assert.Equal(2, rig.Sim.Heard.OfType<SimSpawn>().Count());

        (TimeSpan After, TaskCompletionSource Done) punishment;
        lock (waits) punishment = Assert.Single(waits, wait => wait.After == TimeSpan.FromSeconds(15));
        punishment.Done.TrySetResult();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDestroy>().Any(destroy => destroy.ShipId == character.ShipId));
    }

    [PgFact]
    public async Task Destruction_during_combat_disconnect_settles_once_before_reentry()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await AmmoHostTests.ArmedInSpaceAsync(rig, loaded: true);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, rig.Now + 60_000, 0, 0, Eve.Crimewatch.Flag.None, 0, systemId));
        var losses = new List<ShipLoss>();
        rig.Space.ShipLost += losses.Add;
        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Space.ChargeWriter = async (owner, module, rounds) =>
        {
            writerStarted.SetResult();
            await writerGate.Task;
            await rig.Ships.SpendChargeAsync(owner, module, rounds);
        };
        rig.Sim.Say(new SimChargeSpent((ulong)session.SessionId, gun, 70));
        var destroyed = new SimDestroyed((ulong)session.SessionId, character.ShipId, 0,
            [120d, 240d, 360d], [0d, 0d, 1d], 47, 0, new SimWreckKind(26506, "Caldari Frigate Wreck", 3117));
        Task<IReadOnlyList<(string Name, PyValue Value)>>? selecting = null;
        try
        {
            await writerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Close();
            await Rig.UntilAsync(() => !rig.Space.IsInSpace(session));
            rig.Sim.Deliver(destroyed);
            rig.Sim.Deliver(destroyed);
            var reentering = await rig.SessionAsync(character, 2);
            selecting = rig.Space.GetSessionAttributesAsync(reentering, character.CharacterId, CancellationToken.None).AsTask();
        }
        finally
        {
            writerGate.TrySetResult();
        }
        var selected = await selecting!.WaitAsync(TimeSpan.FromSeconds(10));
        await rig.Space.QuiesceAsync();

        Assert.Contains(("stationid", PyNone.Instance), selected);
        Assert.Equal(character.ShipId, Assert.Single(losses).ShipId);
        var wreck = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        Assert.Null(await rig.Items.GetAsync(character.ShipId));
        Assert.Null(await rig.SpaceItems.GetAsync(character.ShipId));
        var replacement = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(character.CharacterId));
        Assert.Equal(CharacterShips.CapsuleTypeId, replacement.Ship.TypeId);
        Assert.Contains(selected, attribute => attribute == ("shipid", new PyLong(replacement.Ship.Id)));
        var pose = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(replacement.Ship.Id));
        Assert.Equal(destroyed.Position, pose.Position);
        Assert.Equal(systemId, pose.SolarSystemId);

        rig.Space.Dispose();
        var freshSim = new FakeSim();
        using var restarted = new SpaceSessions(freshSim, rig.Ships, rig.Statics, rig.Stations, rig.Systems,
            () => rig.Now, spaceItems: rig.SpaceItems);
        freshSim.Deliver(destroyed with { SessionId = (1UL << 61) + 1 });
        await restarted.QuiesceAsync();
        Assert.Equal(replacement.Ship.Id, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.NotNull(await rig.SpaceItems.GetAsync(wreck.WreckId));
        Assert.Empty(freshSim.Heard.OfType<SimPlaceWreck>());

        var returned = await rig.SessionAsync(character, 3);
        returned.Change([.. await restarted.GetSessionAttributesAsync(returned, character.CharacterId, CancellationToken.None)]);
        await restarted.OnCharacterEnteredAsync(returned, character.CharacterId, CancellationToken.None);
        Assert.Equal(replacement.Ship.Id, Assert.Single(freshSim.Heard.OfType<SimEnter>()).Ship.ShipId);
        Assert.Equal(replacement.Ship.Id, returned.GetInt("shipid"));
    }

    [PgFact]
    public async Task A_combat_logoff_ship_destroyed_after_a_host_restart_is_settled_as_a_ship_loss()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync("Logoff Victim");
        var session = await rig.SessionAsync(character, 1);
        var shipObject = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", shipObject,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var expiresAt = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, expiresAt, 0, 0, Eve.Crimewatch.Flag.None, 0, systemId));

        session.Close();
        await rig.Space.QuiesceAsync();
        Assert.Equal(SpaceItemKind.CombatLogoffShip,
            (await rig.SpaceItems.GetAsync(character.ShipId))?.Kind);
        rig.Space.Dispose();

        using var restarted = new SpaceSessions(
            rig.Sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems, () => rig.Now, spaceItems: rig.SpaceItems);
        rig.Sim.Deliver(new SimDestroyed(
            (1UL << 61) + 1, character.ShipId, 0, [120.0, 240.0, 360.0], [0.0, 0.0, 1.0], 47, 0));
        await restarted.QuiesceAsync();

        Assert.Null(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Null(await rig.Items.GetAsync(character.ShipId));
        var replacement = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(character.CharacterId));
        Assert.NotEqual(character.ShipId, replacement.Ship.Id);
        Assert.Equal(CharacterShips.CapsuleTypeId, replacement.Ship.TypeId);
        Assert.Equal(CharacterShips.InSpaceFlag, replacement.Ship.Flag);
        Assert.Equal(systemId, replacement.Character.SolarSystemId);
    }

    [PgFact]
    public async Task A_disconnected_combat_ship_remains_in_space_when_a_later_attack_extends_its_capsuleer_timer()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync("Timer Extension");
        var session = await rig.SessionAsync(character, 1);
        var shipObject = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", shipObject,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var originalUntil = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        var combat = new Eve.Crimewatch.CombatState(0, originalUntil, 0, 0, Eve.Crimewatch.Flag.None, 0, systemId);
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(combat);

        session.Close();
        await rig.Space.QuiesceAsync();
        Assert.Equal(originalUntil, (await rig.SpaceItems.GetAsync(character.ShipId))?.ExpiresAtMs);

        rig.Now = originalUntil;
        var extendedUntil = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        combat = combat with { PvpUntilMs = extendedUntil };
        await rig.Containers.SweepAsync();

        var retained = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal(SpaceItemKind.CombatLogoffShip, retained.Kind);
        Assert.Equal(extendedUntil, retained.ExpiresAtMs);
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimRemoveUnpilotedShip>(), removal =>
            removal.ShipId == character.ShipId);
    }

    [PgFact]
    public async Task A_fresh_system_restore_recreates_an_offline_combat_logoff_ship()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync("Offline Restore Pilot");
        var session = await rig.SessionAsync(character, 1);
        var shipObject = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", shipObject,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var expiresAt = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, expiresAt, 0, 0, Eve.Crimewatch.Flag.None, 0, systemId));

        session.Close();
        await rig.Space.QuiesceAsync();
        var persisted = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal(SpaceItemKind.CombatLogoffShip, persisted.Kind);

        rig.Containers.Dispose();
        rig.Space.Dispose();
        using var restartedSpace = new SpaceSessions(
            rig.Sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems, () => rig.Now, spaceItems: rig.SpaceItems);
        using var restartedContainers = new SpaceContainers(
            rig.Sim, rig.Ships, rig.Items, rig.SpaceItems, new Eve.Ships.PgWorkCycleLedger(rig.Source, rig.SpaceSchema),
            new EventBusFacts(rig.Events), rig.Statics, restartedSpace, () => rig.Now);
        var beforeRestore = rig.Sim.Heard.Count;
        await restartedContainers.RestoreAsync(systemId);

        var restored = Assert.Single(rig.Sim.Heard.Skip(beforeRestore).OfType<SimEnter>(), enter => enter.Ship.ShipId == character.ShipId);
        Assert.Equal(EnterHow.InSpace, restored.How);
        Assert.Equal(persisted.Position.Take(3), restored.Position);
        Assert.Equal(persisted.Direction.Take(3), restored.Direction);
        Assert.Equal(character.CharacterId, restored.Ship.CharacterId);
        Assert.Contains(rig.Sim.Heard.Skip(beforeRestore).OfType<SimLeave>(), leave =>
            leave.SessionId == restored.SessionId && leave.Why == LeaveWhy.Ejected);
    }

    [PgFact]
    public async Task Reentering_a_combat_logoff_ship_after_a_simulation_restart_ignores_the_unloaded_ball()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync("Restart Pilot");
        var session = await rig.SessionAsync(character, 1);
        var shipObject = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", shipObject,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var expiresAt = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, expiresAt, 0, 0, Eve.Crimewatch.Flag.None, 0, systemId));

        session.Close();
        await rig.Space.QuiesceAsync();

        var reconnecting = await rig.SessionAsync(character, 2);
        reconnecting.Set("stationid", PyNone.Instance);
        reconnecting.Set("stationid2", PyNone.Instance);
        reconnecting.Set("structureid", PyNone.Instance);
        reconnecting.Set("worldspaceid", PyNone.Instance);
        reconnecting.Set("solarsystemid", new PyInt(systemId));
        reconnecting.Set("solarsystemid2", new PyInt(systemId));
        reconnecting.Set("locationid", new PyInt(systemId));
        var persistedCharacter = (await rig.Characters.GetAsync(character.CharacterId))!;
        reconnecting.Set("constellationid", new PyInt(persistedCharacter.ConstellationId));
        reconnecting.Set("regionid", new PyInt(persistedCharacter.RegionId));
        reconnecting.Set("shipid", new PyLong(character.ShipId));
        rig.Sim.RemoveUnpilotedShipAnswer = removal =>
            new SimRemoveUnpilotedShipReply(removal.RequestId, removal.Scene, removal.ShipId, false, "SCENE_NOT_LOADED");

        await rig.Space.OnCharacterEnteredAsync(reconnecting, character.CharacterId, CancellationToken.None);

        Assert.Contains(rig.Sim.Heard.OfType<SimEnter>(), enter => enter.SessionId == (ulong)reconnecting.SessionId);
        Assert.Null(await rig.SpaceItems.GetAsync(character.ShipId));
    }

    [PgFact]
    public async Task Restoring_a_system_after_a_combat_logoff_expiry_keeps_the_ship_and_removes_its_unpiloted_ball()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync("Combat Logoff Pilot");
        var session = await rig.SessionAsync(character, 1);
        var shipObject = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", shipObject,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var expiresAt = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, expiresAt, 0, 0, Eve.Crimewatch.Flag.None, 0, systemId));

        session.Close();
        await rig.Space.QuiesceAsync();
        var persisted = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal(SpaceItemKind.CombatLogoffShip, persisted.Kind);

        rig.Now = expiresAt;
        rig.Sim.RemoveUnpilotedShipAnswer = removal =>
            new SimRemoveUnpilotedShipReply(removal.RequestId, removal.Scene, removal.ShipId, false, "SCENE_NOT_LOADED");
        await rig.Containers.RestoreAsync(systemId);

        var ship = Assert.IsType<Eve.Inventory.Item>(await rig.Items.GetAsync(character.ShipId));
        Assert.Equal((systemId, CharacterShips.InSpaceFlag), (ship.LocationId, ship.Flag));
        var active = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal((SpaceItemKind.ActiveShip, long.MaxValue), (active.Kind, active.ExpiresAtMs));
        Assert.Contains(rig.Sim.Heard.OfType<Eve.Space.SimRemoveUnpilotedShip>(), removal =>
            removal.ShipId == character.ShipId && removal.Scene.LocationId == systemId);
    }
}
