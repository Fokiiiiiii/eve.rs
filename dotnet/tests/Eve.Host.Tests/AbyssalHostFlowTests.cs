using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Eve.Characters;
using Eve.Content;
using Eve.Data;
using Eve.Dogma;
using Eve.Events;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Skills;
using Eve.Space;
using Eve.Universe;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed partial class AbyssalHostFlowTests
{
    [RealAbyssalSimPgFact]
    public async Task Referee_travel_restores_real_space_origin_and_survives_bound_release()
    {
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_BINARY")!)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.Environment["EVE_SIM_LISTEN"] = "127.0.0.1:0";
        start.Environment["EVE_SDE_DIR"] = Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_SDE")!;
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Simulation failed to start.");
        var schema = "ref_" + Guid.NewGuid().ToString("N")[..10];
        try
        {
            string? endpoint = null; using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (await process.StandardError.ReadLineAsync(ready.Token) is { } line)
                if (line.StartsWith("eve-sim: listening on ", StringComparison.Ordinal)) { endpoint = line["eve-sim: listening on ".Length..]; break; }
            Assert.NotNull(endpoint); _ = process.StandardError.ReadToEndAsync(); _ = process.StandardOutput.ReadToEndAsync();
            await using var simulation = SimClient.ToTcpSocket(endpoint); simulation.Start();
            using var connected = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!simulation.IsConnected) await Task.Delay(20, connected.Token);
            await using var rig = await Rig.Create(simulation);
            rig.Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var run = await rig.CreateRun(enter: false); var session = await rig.ConnectPublic(run);
            var original = await rig.Space.PilotPoseAsync(session, CancellationToken.None);
            Assert.NotNull(original); Assert.NotNull(original.Value.Position);
            var ship = session.GetInt("shipid")!.Value;
            // This fitting-owned flag is outside simulator damage and must survive the conditional save.
            await new PgModuleStateStore(rig.Source,rig.Schemas[3]).SetShipConditionAsync(ship, ShipCondition.Full with { Incapacitated=true });
            // A second ship fires in the real simulator; do not seed damage in PostgreSQL.
            const ulong attackerSession = 987654321;
            var attacker = new SimShip(9988400001939, 140000801, 601, 237, 6, "Attacker", 140000801, 1000006,
                0, 0, 0, 47, 1163000, 339.25, 4.0185, 3, 860000, 29700, 660, 28, 4, 149.5, 55.25, []);
            Assert.Null(await simulation.EnterAsync(new SimEnter(attackerSession, SimSceneKey.SolarSystem(original.Value.SolarSystemId),
                EnterHow.InSpace, 0, attacker, [original.Value.Position[0] + 1000, original.Value.Position[1], original.Value.Position[2]], [0,0,1])));
            var initial = (await simulation.CommandAsync((ulong)session.SessionId, SimCommands.GetCondition, [], CancellationToken.None)).Condition!;
            var locking = await simulation.CommandAsync(attackerSession, SimCommands.AddTarget, [ship], CancellationToken.None);
            Assert.True(locking.Accepted, locking.Reason);
            using (var targetWait = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
            {
                while (!(await simulation.CommandAsync(attackerSession, SimCommands.GetTargets, [], targetWait.Token)).Targets.Contains(ship))
                    await Task.Delay(100, targetWait.Token);
            }
            var weapon = new SimEffect(9988400001940, 21857, 6731, "effects.Laser", 10000, 0, 1, ship, null, null, [], [],
                Turret: new SimTurret(21857, "effects.Laser", [100,0,0,0], 100000, 10000, 10, 40));
            var fired = await simulation.ActivateAsync(attackerSession, weapon);
            Assert.True(fired.Accepted, fired.Reason);
            SimCondition damaged;
            using (var damageWait = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                do
                {
                    damaged = (await simulation.CommandAsync((ulong)session.SessionId, SimCommands.GetCondition, [], damageWait.Token)).Condition!;
                    if (damaged.ShieldCharge < initial.ShieldCharge || damaged.ArmorDamage > initial.ArmorDamage || damaged.Damage > initial.Damage) break;
                    await Task.Delay(100, damageWait.Token);
                } while (true);
            }
            const int target = 30000144;
            var destinationEntries = 0;
            rig.Space.SystemEntered += system => { if (system == target) destinationEntries++; };
            var deployed = new PgDeployedStore(rig.Source, rig.Schemas[4]);
            await Eve.Host.Persistence.PersistenceTournamentArenas.MigrateAsync(rig.Source, schema);
            await Eve.Host.Persistence.PersistenceTournamentMatches.MigrateRefereeTravelAsync(rig.Source, schema);
            await Eve.Host.Persistence.PersistenceTournamentMatches.MigrateRefereeDirectionAsync(rig.Source, schema);
            await Eve.Host.Persistence.PersistenceTournamentMatches.MigrateRefereeMoveIdsAsync(rig.Source, schema);
            var arenas = new Eve.Host.Persistence.PersistenceTournamentArenas(rig.Source, rig.Sde, rig.Characters, rig.Items, deployed, rig.Foundations.Events, schema);
            await arenas.ImportIfMissingAsync(new Eve.Host.Persistence.TournamentArenaImport(target, run.Data.CreatorCharacterId,
                [new Eve.Host.Persistence.TournamentBeaconImport(10645, "Referee Arena", [1000,2000,3000], 5)]));
            var store = new Eve.Host.Persistence.PersistenceTournamentMatches(rig.Source, arenas, rig.Items, deployed,
                rig.Foundations.Events, simulation, rig.Sde, schema, rig.Foundations.Scheduler, rig.Sessions, space: rig.Space);
            var outbound = new TourneyRefTravelRequest(TourneyRefTravelOperation.TeleportToArena,target,"N=1:travel",session);
            var registry = new ServiceRegistry();
            rig.Space.Registry = registry;
            var beyonce = new BeyonceService(rig.Space, () => rig.Now);
            var bindParameters = Py.Tuple(new PyInt(original.Value.SolarSystemId), new PyInt(5));
            var bind = Assert.IsType<PyTuple>(await beyonce.MachoBindObject(new ServiceCall
            {
                Session = session, Method = "MachoBindObject", Args = [bindParameters, PyNone.Instance],
                Cancellation = CancellationToken.None,
            }));
            Assert.True(BoundObjects.TryRegistration(Assert.IsType<PySubStruct>(bind.Items[0]), out var ballpark));
            registry.RegisterBoundObjectForSession(ballpark.Oid, beyonce, session, ballpark.RefId);
            registry.RegisterBoundObjectParams(ballpark.Oid, bindParameters);
            Assert.Same(beyonce, registry.Lookup(ballpark.Oid, session));
            var statics = await DogmaStatic.LoadAsync(rig.Sde);
            using var containers = new SpaceContainers((ISimulation)rig.Simulator, rig.Ships, rig.Items, rig.SpaceItems,
                new PgWorkCycleLedger(rig.Source, rig.Schemas[4]), new EventBusFacts(rig.Foundations.Events), statics, rig.Space, () => rig.Now);
            var inventory = new Eve.Services.Inventory.InvBrokerService(rig.Items, new ItemTypeCatalog(rig.Sde), rig.Stations,
                rig.Ships, statics, () => rig.Now, containers);
            var nameBefore = (await rig.Items.GetAsync(ship))!.CustomName;
            rig.Simulator.DropNextPublicMoveReply = true;
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.RefTravelAsync(outbound,CancellationToken.None));
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await inventory.SetLabel(new ServiceCall
                { Session = session, Method = "SetLabel", Args = [InventoryWire.Id(ship), new PyStr("Pending rename")] }));
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await inventory.Add(new ServiceCall
                { Session = session, Method = "Add", Args = [] }));
            Assert.Equal(nameBefore, (await rig.Items.GetAsync(ship))!.CustomName);
            Assert.ThrowsAny<Exception>(() => rig.Space.Command(session,SimCommands.Stop));
            await Assert.ThrowsAnyAsync<Exception>(async () => await rig.Space.OrderAsync(session,TargetingOrder.Lock,[9988400001939],CancellationToken.None));
            rig.Now += 31000; // Expire the operation lease; the durable move ID must not change.
            await using (var failSave = rig.Source.CreateCommand($"""
                CREATE FUNCTION {rig.Schemas[3]}.reject_condition_save() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'injected condition save failure'; END $$;
                CREATE TRIGGER reject_condition_save BEFORE INSERT OR UPDATE ON {rig.Schemas[3]}.ship_condition_revision
                FOR EACH ROW EXECUTE FUNCTION {rig.Schemas[3]}.reject_condition_save();
                """)) await failSave.ExecuteNonQueryAsync();
            await Assert.ThrowsAnyAsync<Exception>(async () => await store.RefTravelAsync(outbound,CancellationToken.None));
            Assert.Equal(0, destinationEntries);
            Assert.Same(beyonce, registry.Lookup(ballpark.Oid, session));
            await using (var restoreSave = rig.Source.CreateCommand($"DROP TRIGGER reject_condition_save ON {rig.Schemas[3]}.ship_condition_revision"))
                await restoreSave.ExecuteNonQueryAsync();
            rig.Now += 31000;
            try { await store.RefTravelAsync(outbound,CancellationToken.None); }
            catch (Exception error) { throw new InvalidOperationException($"Outbound retry failed: {string.Join(" | ", rig.Problems)}", error); }
            Assert.DoesNotContain(ballpark.Oid, session.BoundOids);
            Assert.Null(registry.Lookup(ballpark.Oid, session));
            Assert.Equal(target,rig.Space.SolarSystemOf(session));
            Assert.Equal(1, destinationEntries);
            var afterMove = (await simulation.CommandAsync((ulong)session.SessionId, SimCommands.GetCondition, [], CancellationToken.None)).Condition!;
            Assert.True(afterMove.ShieldCharge <= damaged.ShieldCharge + 0.01, $"Shield healed during relocation: {damaged.ShieldCharge} -> {afterMove.ShieldCharge}");
            Assert.True(afterMove.ArmorDamage >= damaged.ArmorDamage - 0.001 && afterMove.Damage >= damaged.Damage - 0.001);
            await using (var row = rig.Source.CreateCommand($"SELECT original_system_id,ship_id,original_position,original_direction FROM {schema}.referee_travel"))
            await using (var reader = await row.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync()); Assert.Equal(original.Value.SolarSystemId,reader.GetInt32(0)); Assert.Equal(ship,reader.GetInt64(1));
                Assert.Equal(original.Value.Position,reader.GetFieldValue<double[]>(2)); Assert.Equal(original.Value.Direction,reader.GetFieldValue<double[]>(3));
            }
            await store.RefTravelAsync(outbound with { BoundObjectId="N=1:rebind" },CancellationToken.None);
            Assert.Equal(1, destinationEntries);
            await using (var row = rig.Source.CreateCommand($"SELECT original_system_id FROM {schema}.referee_travel"))
                Assert.Equal(original.Value.SolarSystemId,Convert.ToInt32(await row.ExecuteScalarAsync()));
            await store.RefTravelAsync(new TourneyRefTravelRequest(TourneyRefTravelOperation.TeleportToStation,target,"N=1:home",session),CancellationToken.None);
            var returned = await rig.Space.PilotPoseAsync(session,CancellationToken.None);
            Assert.NotNull(returned); Assert.Equal(original.Value.SolarSystemId,returned.Value.SolarSystemId);
            Assert.Equal(original.Value.Position,returned.Value.Position); Assert.Equal(original.Value.Direction,returned.Value.Direction); Assert.Equal(ship,session.GetInt("shipid"));
            var afterReturn = (await simulation.CommandAsync((ulong)session.SessionId, SimCommands.GetCondition, [], CancellationToken.None)).Condition!;
            Assert.True(afterReturn.ShieldCharge <= damaged.ShieldCharge + 0.02, $"Shield healed on return: {damaged.ShieldCharge} -> {afterReturn.ShieldCharge}");
            Assert.True(afterReturn.ArmorDamage >= damaged.ArmorDamage - 0.001 && afterReturn.Damage >= damaged.Damage - 0.001);
            await using (var persisted = rig.Source.CreateCommand($"SELECT shield_charge,armor_damage,damage,incapacitated FROM {rig.Schemas[3]}.ship_condition WHERE item_id=$1"))
            {
                persisted.Parameters.AddWithValue(ship); await using var reader = await persisted.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetDouble(0) <= damaged.ShieldCharge + 0.02);
                Assert.True(reader.GetDouble(1) >= damaged.ArmorDamage - 0.001 && reader.GetDouble(2) >= damaged.Damage - 0.001);
                Assert.True(reader.GetBoolean(3));
            }
            await using (var count = rig.Source.CreateCommand($"SELECT count(*) FROM {schema}.referee_travel")) Assert.Equal(0L,(long)(await count.ExecuteScalarAsync())!);

            // A second, docked character enters the real simulator; the proxy discards only its successful reply.
            var dockedRun = await rig.CreateRun(enter: false);
            const long stationId = 60003760;
            Assert.NotNull(rig.Stations.Get(stationId));
            var dockedCharacter = dockedRun.Data.CreatorCharacterId;
            var dockedShip = dockedRun.Data.CreatorShipId;
            await rig.Transaction(async (c, tx) =>
            {
                await rig.Characters.SetStationAsync(c, tx, dockedCharacter, stationId);
                await rig.Items.MoveAsync(c, tx, dockedShip, stationId, ItemFlags.Hangar);
            });
            var dockedSession = new ClientSession(new RecordingSink(rig.Order)) { SessionId = dockedCharacter + 100, ClientId = dockedCharacter + 200 };
            dockedSession.Set("charid", new PyLong(dockedCharacter)); dockedSession.Set("shipid", new PyLong(dockedShip));
            dockedSession.Set("stationid", new PyLong(stationId)); dockedSession.Set("stationid2", new PyLong(stationId));
            dockedSession.Set("solarsystemid2", new PyInt(30000142)); dockedSession.Set("locationid", new PyLong(stationId));
            rig.Simulator.DropNextEnterReply = true;
            var dockedOperation = Guid.NewGuid().ToString("D");
            var dockedRefusal = await rig.Space.RelocateAsync(dockedSession, target, [100000,200000,300000], [0,0,1], CancellationToken.None, dockedOperation);
            Assert.NotNull(dockedRefusal);
            var live = await simulation.GetAbyssalParticipantPoseAsync(new SimGetAbyssalParticipantPose(
                SimClient.NextRequestId(), SimSceneKey.SolarSystem(target), dockedShip), CancellationToken.None);
            Assert.Null(live.Error);
            var storedShip = (await rig.Items.GetAsync(dockedShip))!;
            Assert.Equal(target, storedShip.LocationId);
            Assert.Equal(CharacterShips.InSpaceFlag, storedShip.Flag);
            Assert.False(rig.Space.IsInSpace(dockedSession));
            Assert.Throws<MachoWrappedException>(() => rig.Space.Command(dockedSession, SimCommands.Stop));
            Assert.Null(await rig.Space.RelocateAsync(dockedSession, target, [100000,200000,300000], [0,0,1], CancellationToken.None, dockedOperation));
            Assert.True(rig.Space.IsInSpace(dockedSession));
            Assert.Null(await rig.Space.RelocateAsync(dockedSession, target, [100000,200000,300000], [0,0,1], CancellationToken.None, dockedOperation));
        }
        finally
        {
            await using var cleanupSource = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            await using var cleanup = cleanupSource.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
            if (!process.HasExited) process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync();
        }
    }

    [RealAbyssalSimPgFact]
    public async Task Saved_origin_gate_open_update_passes_the_real_rust_scene_guard()
    {
        var binary = Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_BINARY")!;
        var start = new System.Diagnostics.ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.Environment["EVE_SIM_LISTEN"] = "127.0.0.1:0";
        start.Environment["EVE_SDE_DIR"] = Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_SDE")!;
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("The test simulation did not start.");
        try
        {
            string? endpoint = null;
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (await process.StandardError.ReadLineAsync(ready.Token) is { } line)
                if (line.StartsWith("eve-sim: listening on ", StringComparison.Ordinal))
                { endpoint = line["eve-sim: listening on ".Length..]; break; }
            Assert.NotNull(endpoint);
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            await using var simulation = SimClient.ToTcpSocket(endpoint);
            simulation.Start();
            using var connected = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!simulation.IsConnected) await Task.Delay(20, connected.Token);
            await using var rig = await Rig.Create(simulation);
            rig.Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var run = await rig.CreateRun(shipDirection: new AbyssalPosition(1, 2, 3));
            var savedOrigin = run.Data.PrivateSceneOrigin ?? throw new InvalidOperationException("The test run must persist its private scene origin.");
            var sdeCenter = await rig.Reservation.ReadSystemCenterAsync(run.Data.SpaceLocationId, CancellationToken.None);
            Assert.NotEqual(sdeCenter, savedOrigin);
            await rig.Materialize(run, 1);
            var gate = run.Data.Rooms.Single(room => room.LocationId == 1).Entities
                .Single(entity => entity.Role == AbyssalEntityRole.Gate);
            var closed = Assert.Single(rig.Simulator.SceneObjects, item => item.Object.ItemId == gate.EntityId);
            Assert.False(closed.Object.IsOpen);
            await rig.Invoke("SetAbyssalGateOpenAsync", run, 1, true, CancellationToken.None);
            var opened = rig.Simulator.SceneObjects.Last(item => item.Object.ItemId == gate.EntityId);
            Assert.True(opened.Object.IsOpen);
            Assert.Equal(closed.Object.Direction, opened.Object.Direction);
            Assert.Empty(rig.Problems);
            _ = stderr;
            _ = stdout;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    [RealAbyssalSimPgFact]
    public async Task Real_sim_cleanup_confirms_live_npc_environment_and_reward_scene_removal_with_another_run_intact()
    {
        var binary = Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_BINARY")!;
        var start = new System.Diagnostics.ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.Environment["EVE_SIM_LISTEN"] = "127.0.0.1:0";
        start.Environment["EVE_SDE_DIR"] = Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_SDE")
            ?? throw new InvalidOperationException("Set EVE_ABYSSAL_SIM_SDE to the pinned test SDE.");
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("The test simulation did not start.");
        try
        {
            string? endpoint = null;
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (await process.StandardError.ReadLineAsync(ready.Token) is { } line)
                if (line.StartsWith("eve-sim: listening on ", StringComparison.Ordinal))
                { endpoint = line["eve-sim: listening on ".Length..]; break; }
            Assert.NotNull(endpoint);
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            await using var simulation = SimClient.ToTcpSocket(endpoint);
            var messages = new ConcurrentQueue<SimMessage>();
            simulation.Received += messages.Enqueue;
            simulation.Start();
            using var connected = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!simulation.IsConnected) await Task.Delay(20, connected.Token);
            await using var rig = await Rig.Create(simulation);
            rig.Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var publicSetup = await rig.CreateRun(enter: false);
            await rig.Transaction(async (connection, transaction) =>
            {
                foreach (var (typeId, flag) in new[] { (31378, 92), (31378, 93), (31372, 94) })
                    await rig.Items.CreateAsync(connection, transaction,
                        new Eve.Inventory.NewItem(typeId, publicSetup.Data.CreatorCharacterId, publicSetup.Data.CreatorShipId, flag, 1, true));
            });
            var publicSession = await rig.ConnectPublic(publicSetup);
            Assert.True(rig.Space.IsInSpace(publicSession));
            var publicPose = await rig.Space.GetAbyssalDeploymentPoseAsync(publicSetup.Data.CreatorShipId,
                SimSceneKey.SolarSystem((int)publicSetup.Data.SourceSolarSystemId));
            Assert.True(publicPose.Found, publicPose.Error);
            Assert.NotNull(publicPose.Deployment);
            await rig.Disconnect(publicSession);
            Assert.Equal(new[]
            {
                $"pilot {publicSetup.Data.CreatorCharacterId} entered space in system {publicSetup.Data.SourceSolarSystemId} (session {publicSession.SessionId})",
                $"pilot {publicSetup.Data.CreatorCharacterId} left space in system {publicSetup.Data.SourceSolarSystemId} (session {publicSession.SessionId}): position saved True",
            }, rig.Problems);
            rig.Problems.Clear();
            var run = await rig.CreateRun();
            var other = await rig.CreateRun();
            await rig.Materialize(run, 1);
            await rig.Materialize(other, 1);
            // A genuine nonempty Sim scene cannot pass the strict legacy empty-scene remover.
            Assert.NotNull(await simulation.RemoveAbyssalSceneAsync(new SimRemoveAbyssalScene(900_001,
                new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 1))));
            var npcId = run.Data.Rooms[0].Entities.First(entity => entity.Role == AbyssalEntityRole.Npc).EntityId;
            var before = await simulation.GetAbyssalParticipantPoseAsync(new SimGetAbyssalParticipantPose(900_003,
                new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 1), npcId));
            Assert.Equal("ABYSSAL_RESIDENT_NOT_A_PARTICIPANT", before.Error);
            await rig.Recover(run.InstanceId);
            await rig.Drain();
            Assert.Empty(rig.Problems);
            var after = await simulation.GetAbyssalParticipantPoseAsync(new SimGetAbyssalParticipantPose(900_004,
                new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 1), npcId));
            Assert.Equal("ABYSSAL_RESIDENT_SHIP_NOT_FOUND", after.Error);
            Assert.DoesNotContain(messages, message => message is SimDestroyed);
            foreach (var entity in run.Data.Rooms[0].Entities) Assert.Null(await rig.Items.GetAsync(entity.EntityId));
            Assert.Null(await rig.Items.GetAsync(run.Data.TraceItemId));
            Assert.NotNull(await simulation.RemoveAbyssalSceneAsync(new SimRemoveAbyssalScene(900_002,
                new SimSceneKey(other.Data.SpaceLocationId, other.InstanceId, 1))));
            foreach (var entity in other.Data.Rooms[0].Entities) Assert.NotNull(await rig.Items.GetAsync(entity.EntityId));
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            var simOutput = (await stderr) + (await stdout);
            Assert.DoesNotContain("invalid heat profile", simOutput, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    [PgFact]
    public async Task Terminal_cleanup_removes_only_its_scenes_reservations_and_unclaimed_rewards_and_replays_safely()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        var other = await rig.CreateRun();
        await rig.Materialize(run, 1);
        await rig.Materialize(other, 1);
        var ownScope = new RunSpaceItemScope(Guid.Parse(run.Data.ContentId), run.InstanceId, 1,
            run.Data.SpaceLocationId, run.Data.CreatorCharacterId);
        var scopedCan = await rig.Ships.CreateCanAsync(run.Data.CreatorCharacterId, run.Data.SpaceLocationId,
            runSpaceScope: ownScope);
        var otherCan = await rig.Ships.CreateCanAsync(other.Data.CreatorCharacterId, other.Data.SpaceLocationId,
            runSpaceScope: new RunSpaceItemScope(Guid.Parse(other.Data.ContentId), other.InstanceId, 1,
                other.Data.SpaceLocationId, other.Data.CreatorCharacterId));
        long canCargo = 0;
        long unknownItem = 0;
        long nestedCan = 0;
        long nestedCargo = 0;
        long claimedCanCargo = 0;
        var corporationId = (await rig.Characters.GetAsync(run.Data.CreatorCharacterId))!.CorporationId;
        await rig.Transaction(async (c, tx) =>
        {
            canCargo = await rig.Items.CreateAsync(c, tx, new NewItem(run.Data.FilamentTypeId, run.Data.CreatorCharacterId, scopedCan.Id, 0, 2));
            nestedCan = await rig.Items.CreateAsync(c, tx, new NewItem(CharacterShips.CargoContainerTypeId, corporationId,
                scopedCan.Id, 0, 1, Singleton: true));
            nestedCargo = await rig.Items.CreateAsync(c, tx, new NewItem(run.Data.FilamentTypeId, other.Data.CreatorCharacterId, nestedCan, 0, 2));
            claimedCanCargo = await rig.Items.CreateAsync(c, tx, new NewItem(run.Data.FilamentTypeId, other.Data.CreatorCharacterId, nestedCan, 0, 2));
            await rig.Items.MoveAsync(c, tx, claimedCanCargo, other.Data.CreatorShipId, ItemFlags.Cargo);
            unknownItem = await rig.Items.CreateAsync(c, tx, new NewItem(run.Data.FilamentTypeId, run.Data.CreatorCharacterId,
                run.Data.SpaceLocationId, CharacterShips.InSpaceFlag, 1));
        });
        var cache = run.Data.Rooms[0].Entities.First(value => value.Role == AbyssalEntityRole.Container);
        var destroyed = new AbyssalCacheDestroyedEvent(run.InstanceId, run.Data.ContentId, 1, cache.EntityId, cache.TypeId,
            [cache.Position.X, cache.Position.Y, cache.Position.Z], [0, 1, 0]);
        await rig.Publish(AbyssalCacheSettlementProcessor.DestroyedTopic, destroyed, "cache-before-cleanup");
        await rig.Drain();
        var receipt = System.Text.Json.JsonSerializer.Deserialize<AbyssalCacheReceipt>((await rig.Items.GetAsync(cache.EntityId))!.CustomInfo!,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var claimed = receipt.LootItemIds.First();
        await rig.Transaction((c, tx) => rig.Items.MoveAsync(c, tx, claimed, run.Data.CreatorShipId, ItemFlags.Cargo));
        var owned = run.Data.Rooms.SelectMany(room => room.Entities).Select(value => value.EntityId)
            .Append(run.Data.TraceItemId).Concat(receipt.LootItemIds.Where(id => id != claimed)).Append(receipt.WreckItemId!.Value)
            .Append(scopedCan.Id).Append(canCargo).Append(nestedCan).Append(nestedCargo).ToArray();
        rig.Simulator.BlockedCleanupScene = new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 2);
        await rig.Recover(run.InstanceId);
        await rig.Drain();
        Assert.NotNull(await rig.Items.GetAsync(cache.EntityId)); // A later scene refusal rolls back all inventory cleanup.
        Assert.NotNull(await rig.Items.GetAsync(run.Data.TraceItemId));
        rig.Simulator.BlockedCleanupScene = null;
        rig.Now += 10_000;
        await rig.Drain();
        Assert.Contains(rig.Simulator.LiveScenes, scene => scene.InstanceId == other.InstanceId);
        foreach (var entity in other.Data.Rooms[0].Entities) Assert.NotNull(await rig.Items.GetAsync(entity.EntityId));
        Assert.NotNull(await rig.Items.GetAsync(otherCan.Id));
        Assert.NotNull(await rig.Items.GetAsync(unknownItem)); // Same hidden system and owner is not run ownership proof.
        Assert.Equal(other.Data.CreatorShipId, (await rig.Items.GetAsync(claimedCanCargo))!.LocationId);
        foreach (var id in owned) Assert.Null(await rig.Items.GetAsync(id));
        Assert.NotNull(await rig.Items.GetAsync(claimed));
        Assert.DoesNotContain(rig.Simulator.LiveScenes, scene => scene.InstanceId == run.InstanceId);
        await rig.Invoke("ReconcileAbyssalStartupAsync", CancellationToken.None);
        await rig.Drain();
        // Startup recovery returns the second run, so use a new live run to check late replay isolation.
        var surviving = await rig.CreateRun();
        await rig.Materialize(surviving, 1);
        await rig.Publish(CharacterServicesComposition.AbyssalCleanupTopic, new AbyssalCleanupRequestedEvent(run.InstanceId, run.Data.ContentId), "cleanup-replay");
        await rig.Publish(AbyssalCacheSettlementProcessor.DestroyedTopic, destroyed, "late-cache");
        await rig.Drain();
        Assert.Contains(rig.Simulator.LiveScenes, scene => scene.InstanceId == surviving.InstanceId);
        foreach (var entity in surviving.Data.Rooms[0].Entities) Assert.NotNull(await rig.Items.GetAsync(entity.EntityId));
        Assert.Equal(run.Data.CreatorShipId, (await rig.Items.GetAsync(claimed))!.LocationId);
    }

    [PgFact]
    public async Task Expiry_cleanup_waits_for_real_death_receipt_then_removes_all_three_scenes()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        await rig.Materialize(run, 1);
        rig.Simulator.RemovalError = "TEST_DEATH_CLEANUP_PENDING";
        rig.Now = run.Data.RunExpiresAtMs!.Value + 1;
        await rig.Transaction(async (c, tx) => await rig.Runtime.ExpireIfDueAsync(c, tx, run.InstanceId));
        await rig.Drain();
        Assert.Null(Assert.Single((await rig.State(run.InstanceId)).Participants).DeathSettlementReceiptAtMs);
        Assert.Empty(rig.Simulator.RemovedScenes);
        foreach (var entity in run.Data.Rooms[0].Entities) Assert.NotNull(await rig.Items.GetAsync(entity.EntityId));
        rig.Simulator.RemovalError = null;
        rig.Now += 10_000;
        await rig.Recover(run.InstanceId);
        await rig.Drain();
        Assert.NotNull(Assert.Single((await rig.State(run.InstanceId)).Participants).DeathSettlementReceiptAtMs);
        Assert.Equal(3, rig.Simulator.RemovedScenes.Where(scene => scene.InstanceId == run.InstanceId).Distinct().Count());
        foreach (var entity in run.Data.Rooms[0].Entities) Assert.Null(await rig.Items.GetAsync(entity.EntityId));
        Assert.Null(await rig.Items.GetAsync(run.Data.TraceItemId));
        Assert.DoesNotContain(rig.Simulator.LiveScenes, scene => scene.InstanceId == run.InstanceId);
        Assert.DoesNotContain(await rig.Items.OwnedByAsync(run.Data.CreatorCharacterId), item => item.LocationId == run.Data.SpaceLocationId);
    }

    [PgFact]
    public async Task Late_room_spawn_entry_and_cache_intents_are_acknowledged_only_for_the_matching_settled_run()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        AbyssalRoomSpawnRequestedEvent? spawn = null;
        await rig.Transaction(async (c, tx) => spawn = await rig.Reservation.PrepareAsync(c, tx, run, 1));
        var entered = new AbyssalLocationEnteredEvent(run.InstanceId, run.Data.ContentId, run.Data.Tier,
            run.Data.SpaceLocationId, run.Data.CreatorCharacterId, 1, run.Data.Rooms[0].NebulaGraphicId, run.Data.Plan.Rooms[0].EnvironmentProfileId);
        await rig.Recover(run.InstanceId);
        await rig.Drain();
        Assert.Equal(new[] { 1, 2, 3 }, rig.Simulator.RemovedScenes
            .Where(scene => scene.InstanceId == run.InstanceId).Select(scene => scene.RoomIndex));
        Assert.NotNull((await rig.State(run.InstanceId)).TerminalCleanupCompletedAtMs);
        var session = new ClientSession(new RecordingSink(rig.Order));
        session.Set("charid", new PyLong(run.Data.CreatorCharacterId));
        rig.Sessions.Enter(run.Data.CreatorCharacterId, session); // No Pilot remains after full restart.
        rig.Problems.Clear();
        await rig.Publish(AbyssalContentRuntime.RoomSpawnRequestedTopic, spawn!, "old-spawn-replay");
        await rig.Publish(AbyssalContentRuntime.LocationEnteredTopic, entered, "old-entry-replay");
        await rig.Drain();
        Assert.Empty(rig.Problems);
        Assert.DoesNotContain(rig.Simulator.LiveScenes, scene => scene.InstanceId == run.InstanceId);
        foreach (var entity in run.Data.Rooms[0].Entities) Assert.Null(await rig.Items.GetAsync(entity.EntityId));
        var removalsBefore = rig.Simulator.RemovedScenes.Count;
        await rig.Publish(CharacterServicesComposition.AbyssalCleanupTopic,
            new AbyssalCleanupRequestedEvent(run.InstanceId, run.Data.ContentId, 1), "late-partial-cleanup");
        await rig.Drain();
        Assert.Equal(removalsBefore, rig.Simulator.RemovedScenes.Count);
        Assert.Empty(rig.Problems);
        // A changed UUID is an invalid intent, even though the referenced run is terminal.
        await rig.Publish(AbyssalContentRuntime.RoomSpawnRequestedTopic, spawn! with { ContentId = Guid.NewGuid().ToString("D") }, "bad-spawn");
        await rig.Drain();
        Assert.Contains(rig.Problems, problem => problem.Contains("does not match its persisted snapshot"));
    }

    [PgFact]
    public async Task Departed_room_cleanup_preserves_the_current_room_and_its_scoped_container()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        await rig.Materialize(run, 1);
        run = await rig.AdvanceToFinalRoom(run);
        await rig.Materialize(run, 3);
        var currentCan = await rig.Ships.CreateCanAsync(run.Data.CreatorCharacterId, run.Data.SpaceLocationId,
            runSpaceScope: new RunSpaceItemScope(Guid.Parse(run.Data.ContentId), run.InstanceId, 3,
                run.Data.SpaceLocationId, run.Data.CreatorCharacterId));
        await rig.Publish(CharacterServicesComposition.AbyssalCleanupTopic,
            new AbyssalCleanupRequestedEvent(run.InstanceId, run.Data.ContentId), "departed-rooms");
        await rig.Drain();
        foreach (var entity in run.Data.Rooms.Take(2).SelectMany(room => room.Entities))
            Assert.Null(await rig.Items.GetAsync(entity.EntityId));
        foreach (var entity in run.Data.Rooms[2].Entities)
            Assert.NotNull(await rig.Items.GetAsync(entity.EntityId));
        Assert.NotNull(await rig.Items.GetAsync(currentCan.Id));
        Assert.Contains(new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 3), rig.Simulator.LiveScenes);
        Assert.DoesNotContain(rig.Simulator.RemovedScenes, scene => scene.RoomIndex == 3);
        Assert.Empty(rig.Problems);
    }

    [PgFact]
    public async Task Inflight_materialization_serializes_with_terminal_recovery_and_cannot_resurrect_the_scene()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        rig.Simulator.SceneEnsureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Simulator.AllowSceneEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var materializing = rig.Materialize(run, 1);
        await rig.Simulator.SceneEnsureStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var recoveryStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = rig.Transaction(async (c, tx) =>
        {
            await using var pid = new NpgsqlCommand("SELECT pg_backend_pid()", c, tx);
            recoveryStarted.SetResult((int)(await pid.ExecuteScalarAsync())!);
            await rig.Runtime.RecoverAfterServerRestartAsync(c, tx, run.InstanceId);
        });
        try
        {
            var backend = await recoveryStarted.Task;
            var blocked = false;
            for (var attempt = 0; attempt < 250 && !recovery.IsCompleted; attempt++)
            {
                await using var command = rig.Source.CreateCommand("SELECT cardinality(pg_blocking_pids($1)) > 0");
                command.Parameters.AddWithValue(backend);
                if ((bool)(await command.ExecuteScalarAsync())!) { blocked = true; break; }
                await Task.Delay(20);
            }
            Assert.True(blocked, "Terminal recovery must wait for the in-flight content transaction.");
        }
        finally { rig.Simulator.AllowSceneEnsure.TrySetResult(); }
        await Task.WhenAll(materializing, recovery);
        await rig.Drain();
        Assert.DoesNotContain(rig.Simulator.LiveScenes, scene => scene.InstanceId == run.InstanceId);
        foreach (var entity in run.Data.Rooms[0].Entities) Assert.Null(await rig.Items.GetAsync(entity.EntityId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Materialize(run, 1));
        Assert.DoesNotContain(rig.Simulator.LiveScenes, scene => scene.InstanceId == run.InstanceId);
    }

    [PgFact]
    public async Task Active_invalid_spawn_intent_is_refused_without_allocating_a_future_room()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        await rig.Drain();
        var plan = run.Data.Plan.Rooms[1];
        var invalid = new AbyssalRoomSpawnRequestedEvent(run.InstanceId, run.Data.ContentId, run.Data.SpaceLocationId,
            2, run.Data.Tier, run.Data.WeatherType, plan.EnvironmentProfileId, [], plan.Loot)
        { EnvironmentObjects = plan.EnvironmentObjects, Artifacts = plan.Artifacts };
        await rig.Publish(AbyssalContentRuntime.RoomSpawnRequestedTopic, invalid, "invalid-future-room");
        await rig.Drain();
        Assert.Contains(rig.Problems, problem => problem.Contains("does not match its persisted snapshot"));
        Assert.DoesNotContain(rig.Simulator.LiveScenes, scene => scene.InstanceId == run.InstanceId && scene.RoomIndex == 2);
        Assert.False((await rig.State(run.InstanceId)).Rooms[1].SpawnPrepared);
    }

    [PgFact]
    public async Task Unentered_trace_expiry_cleans_already_absent_scenes_without_touching_its_source_ship()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun(enter: false);
        rig.Now = run.Data.TraceExpiresAtMs + 1;
        await rig.Transaction(async (c, tx) => await rig.Runtime.ExpireIfDueAsync(c, tx, run.InstanceId));
        await rig.Drain();
        Assert.Null(await rig.Items.GetAsync(run.Data.TraceItemId));
        Assert.NotNull(await rig.Items.GetAsync(run.Data.CreatorShipId));
        Assert.Equal(3, rig.Simulator.RemovedScenes.Distinct().Count());
        Assert.Empty(rig.Problems);
    }

    [PgFact]
    public async Task Deployment_and_entrance_retries_after_private_handoff_and_reconnect_use_the_existing_receipt()
    {
        await using var rig = await Rig.Create();
        var setup = await rig.CreateRun(enter: false);
        rig.Now = setup.Data.TraceExpiresAtMs + 1;
        await rig.Transaction(async (c, tx) => await rig.Runtime.ExpireIfDueAsync(c, tx, setup.InstanceId));
        await rig.Drain();
        var session = await rig.ConnectPublic(setup);
        var persistedCharacter = (await rig.Characters.GetAsync(setup.Data.CreatorCharacterId))!;
        var lastStationId = persistedCharacter.HomeStationId;
        await rig.Transaction((c, tx) => rig.Characters.SetStationAsync(c, tx, persistedCharacter.Id, lastStationId));
        rig.Simulator.Pose = [10, 20, 30];
        rig.Simulator.ShipDirection = [-1, -1, 1];
        long filament = 0;
        await rig.Transaction(async (c, tx) => filament = await rig.Items.CreateAsync(c, tx,
            new NewItem(setup.Data.FilamentTypeId, setup.Data.CreatorCharacterId, setup.Data.CreatorShipId, ItemFlags.Cargo, 2)));
        var deploy = new ServiceCall { Session = session, Method = "AbyssalEntranceDeployment", Args = [new PyLong(filament), new PyInt(1)] };
        session.Set("stationid", new PyInt(lastStationId));
        var dockedSessionError = await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.Service.CallAsync(deploy));
        Assert.Equal(AbyssalErrorAdapter.ClientError(22).Error.Payload, dockedSessionError.Error.Payload);
        session.Set("stationid", PyNone.Instance);
        await rig.Transaction(async (c, tx) => await rig.Items.MoveAsync(c, tx, setup.Data.CreatorShipId, lastStationId, ItemFlags.Hangar));
        var dockedShipError = await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.Service.CallAsync(deploy));
        Assert.Equal(AbyssalErrorAdapter.ClientError(5).Error.Payload, dockedShipError.Error.Payload);
        Assert.Equal(2, (await rig.Items.GetAsync(filament))!.Quantity);
        await rig.Transaction(async (c, tx) => await rig.Items.MoveAsync(c, tx, setup.Data.CreatorShipId, setup.Data.SourceSolarSystemId, CharacterShips.InSpaceFlag));
        await rig.Service.CallAsync(deploy);
        await rig.Drain();
        AbyssalParticipantRunBinding? binding = null;
        await rig.Transaction(async (c, tx) => binding = await rig.Runtime.FindActiveForParticipantAsync(c, tx, setup.Data.CreatorCharacterId, setup.Data.CreatorShipId));
        Assert.NotNull(binding);
        var run = binding.Run;
        var hiddenSdeCenter = await rig.Reservation.ReadSystemCenterAsync(run.Data.SpaceLocationId, CancellationToken.None);
        Assert.Contains(new[] { hiddenSdeCenter.X, hiddenSdeCenter.Y, hiddenSdeCenter.Z }, value => Math.Abs(value) > 1e15);
        var initialMove = Assert.Single(rig.Simulator.ParticipantMoves, move =>
            move.Source.InstanceId == 0 && move.Destination.InstanceId == run.InstanceId && move.Destination.RoomIndex == 1);
        Assert.All(initialMove.Position, value => Assert.InRange(Math.Abs(value), 0d, 1_000_000_000d));
        var privateOrigin = run.Data.PrivateSceneOrigin ?? throw new InvalidOperationException("A newly started run must persist its private scene origin.");
        Assert.Equal(new[] { privateOrigin.X, privateOrigin.Y, privateOrigin.Z }, initialMove.Position);
        var initialRoomScene = new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 1);
        var ensuredRoomScenes = rig.Simulator.EnsuredSceneSpecs.Where(spec => spec.Scene == initialRoomScene).ToArray();
        Assert.NotEmpty(ensuredRoomScenes);
        Assert.All(ensuredRoomScenes, spec => Assert.Equal(
            new[] { privateOrigin.X, privateOrigin.Y, privateOrigin.Z }, spec.Boundary.Center));
        var legacyOrigin = await rig.Reservation.ResolvePrivateSceneOriginAsync(
            run.Data with { PrivateSceneOrigin = null }, CancellationToken.None);
        Assert.Equal(hiddenSdeCenter, legacyOrigin);
        var roomEntities = run.Data.Rooms.Single(room => room.LocationId == 1).Entities;
        Assert.NotEmpty(roomEntities);
        var npcEntities = roomEntities.Where(entity => entity.Role == AbyssalEntityRole.Npc).ToArray();
        Assert.Equal(run.Data.Plan.Rooms.Single(room => room.LocationId == 1).NpcSpawns.Sum(spawn => spawn.Count), npcEntities.Length);
        Assert.NotEmpty(npcEntities);
        const double gridBoxMeters = 7_864_320.0;
        long GridIndex(double coordinate) => (long)Math.Floor(coordinate / gridBoxMeters);
        var playerCell = (GridIndex(initialMove.Position[0]), GridIndex(initialMove.Position[1]), GridIndex(initialMove.Position[2]));
        Assert.True(Math.BitIncrement(privateOrigin.X) - privateOrigin.X < 1e-6);
        Assert.True(Math.BitIncrement(privateOrigin.Y) - privateOrigin.Y < 1e-6);
        Assert.True(Math.BitIncrement(privateOrigin.Z) - privateOrigin.Z < 1e-6);
        Assert.All(npcEntities, entity => Assert.Equal(playerCell,
            (GridIndex(entity.Position.X), GridIndex(entity.Position.Y), GridIndex(entity.Position.Z))));
        Assert.All(roomEntities, entity =>
        {
            var cell = (GridIndex(entity.Position.X), GridIndex(entity.Position.Y), GridIndex(entity.Position.Z));
            Assert.Equal(playerCell, cell);
            Assert.All(new[] { entity.Position.X, entity.Position.Y, entity.Position.Z },
                value => Assert.InRange(Math.Abs(value), 0d, 1_000_000_000d));
        });
        Assert.All(npcEntities, entity =>
        {
            Assert.True(entity.Position.X - privateOrigin.X < 0);
            Assert.True(entity.Position.Y - privateOrigin.Y < 0);
            Assert.True(entity.Position.Z - privateOrigin.Z > 0);
        });
        Assert.Equal(new AbyssalPosition(10, 20, 30), run.Data.Participants.Single().Origin.ShipPosition);
        Assert.Equal(run.Data.SpaceLocationId, session.GetInt("solarsystemid"));
        Assert.Equal(1, (await rig.Items.GetAsync(filament))!.Quantity);
        var inspections = rig.Simulator.PublicPoseQueries;
        var moves = rig.Simulator.Moves;
        await rig.Service.CallAsync(deploy);
        await rig.Service.CallAsync(new ServiceCall { Session = session, Method = "AbyssalEntranceGateActivation", Args = [new PyLong(run.Data.TraceItemId)] });
        await rig.Drain();
        Assert.Equal(inspections, rig.Simulator.PublicPoseQueries);
        Assert.Equal(moves, rig.Simulator.Moves);
        Assert.Equal(1, (await rig.Items.GetAsync(filament))!.Quantity);
        await rig.Disconnect(session);
        var reconnected = await rig.Connect(run, sessionOffset: 1000);
        await rig.Service.CallAsync(new ServiceCall { Session = reconnected, Method = deploy.Method, Args = deploy.Args });
        await rig.Service.CallAsync(new ServiceCall { Session = reconnected, Method = "AbyssalEntranceGateActivation", Args = [new PyLong(run.Data.TraceItemId)] });
        await rig.Drain();
        Assert.Equal(inspections, rig.Simulator.PublicPoseQueries);
        Assert.Equal(moves, rig.Simulator.Moves);
        Assert.Equal(1, (await rig.Items.GetAsync(filament))!.Quantity);
    }

    [PgFact]
    public async Task Room_gate_retry_after_actual_transfer_and_reconnect_keeps_one_transition_and_rejects_foreign_markers()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        await rig.Drain();
        var session = await rig.Connect(run);
        await rig.Transaction(async (c, tx) =>
        {
            foreach (var npc in run.Data.Rooms[0].Entities.Where(entity => entity.Role == AbyssalEntityRole.Npc))
                await rig.Runtime.NpcDestroyedAsync(c, tx, new AbyssalNpcDestroyedRequest(run.InstanceId, 1, npc.EntityId));
        });
        var gate = run.Data.Rooms[0].Entities.Single(entity => entity.Role == AbyssalEntityRole.Gate);
        rig.Simulator.Pose = [gate.Position.X, gate.Position.Y, gate.Position.Z];
        var request = new ServiceCall { Session = session, Method = "AbyssalGateActivation", Args = [new PyLong(gate.EntityId)] };
        rig.ClientNotifications.Clear();
        await rig.Service.CallAsync(request);
        await rig.Drain();
        Assert.Equal(new[] { "OnExitingDungeon", "OnEnteringDungeonRoom" }, rig.ClientNotifications
            .Where(name => name is "OnExitingDungeon" or "OnEnteringDungeonRoom"));
        var transitioned = await rig.State(run.InstanceId);
        Assert.Equal(2, transitioned.CurrentRoomIndex);
        Assert.Equal(new AbyssalPosition(3_932_160, 3_932_160, 3_932_160), transitioned.PrivateSceneOrigin);
        Assert.All(transitioned.Rooms.Where(room => room.LocationId <= 2).SelectMany(room => room.Entities), entity => Assert.All(
            new[] { entity.Position.X, entity.Position.Y, entity.Position.Z },
            value => Assert.InRange(Math.Abs(value), 0d, 1_000_000_000d)));
        var transfer = Assert.Single(rig.Simulator.ParticipantMoves);
        Assert.False(transfer.PreserveSourcePose);
        Assert.Equal((1, 2), (transfer.Source.RoomIndex, transfer.Destination.RoomIndex));
        var entry = transitioned.PrivateSceneOrigin!;
        Assert.Equal(new[] { entry.X, entry.Y, entry.Z }, transfer.Position);
        Assert.Equal(1, rig.Simulator.Moves);
        await rig.Service.CallAsync(request);
        await rig.Drain();
        Assert.Equal(1, rig.Simulator.Moves);
        Assert.Single((await rig.State(run.InstanceId)).GateTransitions);
        var expiryBeforeReconnect = run.Data.RunExpiresAtMs;
        var contentId = run.Data.ContentId;
        var participantShipId = run.Data.CreatorShipId;
        var instanceExpiresBeforeReconnect = (await rig.Foundations.Content.GetAsync(run.InstanceId))!.ExpiresMs;
        await rig.Disconnect(session);
        var disconnected = await rig.State(run.InstanceId);
        Assert.Equal(AbyssalParticipantStatus.Disconnected, disconnected.Participants.Single().Status);

        var reconnected = await rig.Connect(run, sessionOffset: 1000);
        var rebound = await rig.State(run.InstanceId);
        Assert.Equal(AbyssalParticipantStatus.Disconnected, rebound.Participants.Single().Status);
        Assert.Equal(participantShipId, rebound.Participants.Single().ShipId);
        Assert.Equal(contentId, rebound.ContentId);
        Assert.Equal(expiryBeforeReconnect, rebound.RunExpiresAtMs);

        rig.ClientNotifications.Clear();
        var ready = new ServiceCall { Session = reconnected, Method = "ClientIsReady", Args = [] };
        await rig.Service.CallAsync(ready);
        var readyState = await rig.State(run.InstanceId);
        Assert.Equal(AbyssalParticipantStatus.Active, readyState.Participants.Single().Status);
        Assert.Equal(participantShipId, readyState.Participants.Single().ShipId);
        Assert.Equal(contentId, readyState.ContentId);
        Assert.Equal(expiryBeforeReconnect, readyState.RunExpiresAtMs);
        Assert.Equal(instanceExpiresBeforeReconnect, (await rig.Foundations.Content.GetAsync(run.InstanceId))!.ExpiresMs);
        await rig.Drain();
        Assert.Equal(1, rig.ClientNotifications.Count(name => name == "OnAddExpiryDurationForAbyssalContent"));
        await rig.Service.CallAsync(ready);
        await rig.Drain();
        Assert.Equal(1, rig.ClientNotifications.Count(name => name == "OnAddExpiryDurationForAbyssalContent"));

        await rig.Service.CallAsync(new ServiceCall { Session = reconnected, Method = request.Method, Args = request.Args });
        await rig.Drain();
        Assert.Equal(1, rig.Simulator.Moves);
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Service.CallAsync(new ServiceCall
        { Session = reconnected, Method = request.Method, Args = [new PyLong(gate.EntityId + 10_000_000)] }).AsTask());
        Assert.Single((await rig.State(run.InstanceId)).GateTransitions);

        var room2 = (await rig.State(run.InstanceId)).Rooms.Single(value => value.LocationId == 2);
        await rig.Transaction(async (c, tx) =>
        {
            foreach (var npc in room2.Entities.Where(entity => entity.Role == AbyssalEntityRole.Npc))
                await rig.Runtime.NpcDestroyedAsync(c, tx, new AbyssalNpcDestroyedRequest(run.InstanceId, 2, npc.EntityId));
        });
        await rig.Drain();
        var current = await rig.State(run.InstanceId);
        var gate2 = current.Rooms.Single(value => value.LocationId == 2).Entities.Single(entity => entity.Role == AbyssalEntityRole.Gate);
        rig.Simulator.Pose = [gate2.Position.X, gate2.Position.Y, gate2.Position.Z];
        await rig.Service.CallAsync(new ServiceCall { Session = reconnected, Method = request.Method, Args = [new PyLong(gate2.EntityId)] });
        await rig.Drain();
        var advanced = await rig.State(run.InstanceId);
        Assert.Equal(3, advanced.CurrentRoomIndex);
        Assert.Equal(2, advanced.GateTransitions.Count);
        var finalRoomTransfer = rig.Simulator.ParticipantMoves.Last();
        Assert.False(finalRoomTransfer.PreserveSourcePose);
        Assert.Equal((2, 3), (finalRoomTransfer.Source.RoomIndex, finalRoomTransfer.Destination.RoomIndex));
        Assert.Equal(transfer.Position, finalRoomTransfer.Position);
        foreach (var move in new[] { transfer, finalRoomTransfer })
        {
            var exit = advanced.Rooms.Single(value => value.LocationId == move.Destination.RoomIndex)
                .Entities.Single(value => value.Role == AbyssalEntityRole.Gate).Position;
            var delta = new[] { exit.X, exit.Y, exit.Z }.Zip(move.Position, (a, b) => a - b);
            Assert.True(Math.Sqrt(delta.Sum(distance => distance * distance)) > AbyssalTraceRange.MaximumSurfaceDistanceMeters);
        }
    }

    [PgFact]
    public async Task Room_transition_moves_survivor_when_first_recipient_dies_before_delivery()
    {
        await using var rig = await Rig.Create();
        const long fleetId = 8201;
        var run = await rig.CreateRun(mode: AbyssalGameMode.ThreeFrigates, fleetId: fleetId);
        var leader = Assert.Single(run.Data.Participants);
        var ally = (await rig.CreateRun(enter: false, shipTypeId: leader.ShipTypeId)).Data;
        await rig.Transaction(async (c, tx) =>
        {
            run = (await rig.Runtime.EnterAsync(c, tx, new AbyssalEnterRequest(run.InstanceId,
                new AbyssalParticipantAdmission(ally.CreatorCharacterId, ally.CreatorShipId, leader.ShipTypeId, "frigate",
                    fleetId, leader.Origin)))).State;
            var hidden = (await rig.Sde.ReadAsync("mapSolarSystems", [run.Data.SpaceLocationId])).Single().Doc;
            await rig.Characters.SetLocationAsync(c, tx, ally.CreatorCharacterId, run.Data.SpaceLocationId,
                hidden.GetProperty("constellationID").GetInt32(), hidden.GetProperty("regionID").GetInt32());
            await rig.Items.MoveAsync(c, tx, ally.CreatorShipId, run.Data.SpaceLocationId, CharacterShips.InSpaceFlag);
        });
        await rig.Drain();
        await rig.Connect(run, characterId: ally.CreatorCharacterId);
        await rig.Transaction(async (c, tx) =>
        {
            foreach (var npc in run.Data.Rooms[0].Entities.Where(entity => entity.Role == AbyssalEntityRole.Npc))
                run = (await rig.Runtime.NpcDestroyedAsync(c, tx, new AbyssalNpcDestroyedRequest(run.InstanceId, 1, npc.EntityId))).State;
            var gate = run.Data.Rooms[0].Entities.Single(entity => entity.Role == AbyssalEntityRole.Gate);
            run = (await rig.Runtime.ActivateRoomGateAsync(c, tx,
                new AbyssalRoomGateActivationRequest(run.InstanceId, 1, gate.EntityId, ally.CreatorCharacterId))).State;
            await rig.Runtime.ParticipantDestroyedAsync(c, tx,
                new AbyssalParticipantDestroyedRequest(run.InstanceId, leader.CharacterId, leader.ShipId, "ship-destroyed"));
        });
        await rig.Drain();
        var transfer = Assert.Single(rig.Simulator.ParticipantMoves, move => move.ShipId == ally.CreatorShipId);
        Assert.Equal((1, 2), (transfer.Source.RoomIndex, transfer.Destination.RoomIndex));
        Assert.DoesNotContain(rig.Simulator.ParticipantMoves, move => move.ShipId == leader.ShipId);
        await rig.Drain();
        Assert.Single(rig.Simulator.ParticipantMoves, move => move.ShipId == ally.CreatorShipId);
    }

    [PgFact]
    public async Task Committed_consumption_precedes_trace_publication_when_rpc_and_outbox_race()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        var participant = Assert.Single(run.Data.Participants);
        await rig.Drain();
        var session = new ClientSession(new RecordingSink(rig.Order)) { SessionId = 44, ClientId = 45 };
        session.Set("charid", new PyLong(participant.CharacterId));
        rig.Sessions.Enter(participant.CharacterId, session);
        var before = new Item(123, run.Data.FilamentTypeId, participant.CharacterId, participant.ShipId, ItemFlags.Cargo, 1, false, null);
        var traceRow = (await rig.Sde.ReadAsync("types", [AbyssalTraceFactory.TraceTypeId])).Single().Doc;
        var trace = AbyssalTraceFactory.Create(checked((int)participant.Origin.SolarSystemId), run.Data.TraceItemId,
            (int)run.Data.GameModeId, run.Data.FilamentTypeId, run.Data.Tier, run.Data.TraceExpiresAtMs,
            traceRow.GetProperty("radius").GetDouble(), [10, 20, 30], [0, 0, 1]);
        var request = new AbyssalTracePublishRequestedEvent(trace,
            new AbyssalFilamentConsumedEvent(run.Data.ContentId, participant.CharacterId, before, before with { LocationId = 6 }, 1979, 22));
        await rig.Publish(AbyssalRunAdmission.TracePublishRequestedTopic, request, "test-committed-deployment");
        await Task.WhenAll(rig.Drain(), rig.Invoke("PublishAbyssalDeploymentAsync", request, (ulong?)44, CancellationToken.None));
        Assert.Equal("OnItemChange", rig.Order[0]);
        Assert.Equal(1, rig.Order.Count(value => value == "OnItemChange"));
        Assert.Equal(2, rig.Order.Count(value => value == "TracePublish"));
        Assert.Empty(rig.Problems);
    }

    [PgFact]
    public async Task Expired_unentered_participant_is_settled_after_recovery_without_losing_the_origin_ship()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun(persistEntry: false);
        var participant = Assert.Single(run.Data.Participants);
        await rig.Drain();
        Assert.Empty(rig.Simulator.ParticipantMoves);

        rig.Now = run.Data.RunExpiresAtMs!.Value + 1;
        await rig.Transaction(async (connection, transaction) =>
            await rig.Runtime.ExpireIfDueAsync(connection, transaction, run.InstanceId));
        await rig.Recover(run.InstanceId);
        await rig.Drain();

        var settled = Assert.Single((await rig.State(run.InstanceId)).Participants);
        Assert.True(settled.ReturnedAtMs is not null, string.Join(Environment.NewLine, rig.Problems));
        Assert.Equal(AbyssalParticipantStatus.Returned, settled.Status);
        Assert.NotNull(settled.DeathSettlementReceiptAtMs);
        Assert.Null(settled.DestroyedAtMs);
        Assert.Empty(rig.Simulator.ParticipantMoves);
        var character = (await rig.Characters.GetAsync(participant.CharacterId))!;
        var ship = await rig.Items.GetAsync(participant.ShipId);
        Assert.Equal(participant.ShipId, character.ShipId);
        Assert.Equal(participant.Origin.SolarSystemId, character.SolarSystemId);
        Assert.NotNull(ship);
        Assert.Equal(participant.CharacterId, ship.OwnerId);
        Assert.Equal(participant.Origin.SolarSystemId, ship.LocationId);
        Assert.NotNull((await rig.State(run.InstanceId)).TerminalCleanupCompletedAtMs);
    }

    [PgFact]
    public async Task Expiry_reverses_an_abyssal_scene_move_if_entry_was_never_committed()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        await rig.Service.CallAsync(new ServiceCall
        {
            Session = session, Method = "AbyssalEntranceGateActivation", Args = [new PyLong(run.Data.TraceItemId)],
        });
        var joined = await rig.State(run.InstanceId);
        var participant = Assert.Single(joined.Participants);
        var origin = SimSceneKey.SolarSystem(checked((int)participant.Origin.SolarSystemId));
        var room = new SimSceneKey(joined.SpaceLocationId, run.InstanceId, 1);
        Assert.Null(await rig.Space.MoveAbyssalParticipantAsync(joined.ContentId, participant.ShipId,
            origin, room, [100, 200, 300], [0, 0, 1]));
        Assert.Equal(origin.LocationId, (await rig.Items.GetAsync(participant.ShipId))!.LocationId);

        rig.Now = joined.RunExpiresAtMs!.Value + 1;
        await rig.Transaction(async (connection, transaction) =>
            await rig.Runtime.ExpireIfDueAsync(connection, transaction, run.InstanceId));
        await rig.Recover(run.InstanceId);
        await rig.Drain();

        var settled = await rig.State(run.InstanceId);
        var returned = Assert.Single(settled.Participants);
        Assert.Equal(AbyssalParticipantStatus.Returned, returned.Status);
        Assert.Null(returned.DestroyedAtMs);
        var move = Assert.Single(rig.Simulator.ParticipantMoves, move => move.Source == room);
        Assert.Equal((origin, participant.ShipId), (move.Destination, move.ShipId));
        Assert.Equal((long?)origin.LocationId, session.GetInt("solarsystemid"));
        Assert.Equal(participant.ShipId, (await rig.Characters.GetAsync(participant.CharacterId))!.ShipId);
        Assert.NotNull(settled.TerminalCleanupCompletedAtMs);
    }

    [PgFact]
    public async Task Reconnect_completes_committed_entry_when_the_ship_never_reached_the_room()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun(persistEntry: false);
        var participant = Assert.Single(run.Data.Participants);
        await rig.Drain();
        Assert.Empty(rig.Simulator.ParticipantMoves);
        Assert.Equal(participant.Origin.SolarSystemId, (await rig.Characters.GetAsync(participant.CharacterId))!.SolarSystemId);
        rig.Simulator.RebindRefusal = "ABYSSAL_RESIDENT_SHIP_NOT_FOUND";

        var session = await rig.Connect(run);
        var move = Assert.Single(rig.Simulator.ParticipantMoves);
        Assert.Equal(SimSceneKey.SolarSystem(checked((int)participant.Origin.SolarSystemId)), move.Source);
        Assert.Equal(new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 1), move.Destination);
        Assert.Equal(run.Data.SpaceLocationId, (await rig.Items.GetAsync(participant.ShipId))!.LocationId);
        Assert.Equal(run.Data.SpaceLocationId, (await rig.Characters.GetAsync(participant.CharacterId))!.SolarSystemId);
        await rig.Service.CallAsync(new ServiceCall { Session = session, Method = "ClientIsReady", Args = [] });
        Assert.Contains("OnAbyssalLocationEntered", rig.ClientNotifications);
        Assert.Equal(run.Data.RunExpiresAtMs, (await rig.State(run.InstanceId)).RunExpiresAtMs);
        Assert.Single(rig.Simulator.ParticipantMoves);
    }

    [PgFact]
    public async Task An_entry_refused_while_the_ship_warps_is_retried_with_the_same_room()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun(persistEntry: false, prepareRoom: false);
        rig.Simulator.MoveRefusals = 1;
        rig.Simulator.RebindRefusal = "ABYSSAL_RESIDENT_SHIP_NOT_FOUND";

        await Assert.ThrowsAnyAsync<Exception>(() => rig.Connect(run));
        await rig.Connect(run, sessionOffset: 300);

        Assert.Equal(2, rig.Simulator.ParticipantMoves.Count);
        var room = (await rig.State(run.InstanceId)).Rooms[0];
        Assert.Equal(room.Entities.Where(entity => entity.Role == AbyssalEntityRole.Npc).Select(entity => entity.EntityId).Order(),
            rig.Simulator.Spawns.Select(spawn => spawn.Ship.ShipId).Distinct().Order());
        Assert.Equal(room.Entities.Where(entity => entity.Role == AbyssalEntityRole.Container).Select(entity => entity.EntityId).Order(),
            rig.Simulator.Caches.Select(cache => cache.Entity.ShipId).Distinct().Order());
    }

    [PgFact]
    public async Task Location_entry_retry_settles_first_placement_deaths_and_removes_the_room()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        rig.Simulator.MoveRefusals = 1;
        await rig.Service.CallAsync(new ServiceCall
        {
            Session = session, Method = "AbyssalEntranceGateActivation", Args = [new PyLong(run.Data.TraceItemId)],
        });
        await rig.Drain();
        var pending = Assert.Single(await rig.Foundations.Events.StatusAsync(), s => s.Name == "abyssal.client.location-entered");
        Assert.Contains("ABYSSAL_PARTICIPANT_IN_TRANSITION", pending.LastError);
        Assert.NotNull(pending.RetryAtMs);
        var npcId = rig.Simulator.Spawns.First().Ship.ShipId;
        var cache = rig.Simulator.Caches.First();

        rig.Now = pending.RetryAtMs.Value;
        await rig.Drain();
        Assert.Contains("OnAbyssalLocationEntered", rig.ClientNotifications);
        await rig.Transaction(async (c, tx) =>
            await rig.Runtime.NpcDestroyedAsync(c, tx, new AbyssalNpcDestroyedRequest(run.InstanceId, 1, npcId)));
        Assert.Contains(npcId, (await rig.State(run.InstanceId)).Rooms[0].DestroyedNpcIds);
        var destroyed = new AbyssalCacheDestroyedEvent(cache.Scene.InstanceId, cache.ContentId, cache.Scene.RoomIndex,
            cache.Entity.ShipId, cache.Entity.TypeId, cache.Position, cache.Direction);
        await rig.Publish(AbyssalCacheSettlementProcessor.DestroyedTopic, destroyed, "first-placement");
        await rig.Publish(AbyssalCacheSettlementProcessor.DestroyedTopic, destroyed, "destruction-replay");
        await rig.Drain();
        var wreck = Assert.Single(rig.Simulator.Wrecks);
        Assert.Equal(cache.Entity.ShipId, wreck.LauncherId);

        await rig.Disconnect(session);
        rig.Sessions.Leave(run.Data.CreatorCharacterId, session);
        await rig.Recover(run.InstanceId);
        await rig.Drain();
        Assert.NotNull((await rig.State(run.InstanceId)).TerminalCleanupCompletedAtMs);
        Assert.Empty(rig.Simulator.LiveScenes);
        Assert.Null(await rig.Items.GetAsync(wreck.WreckId));
        Assert.Empty(await rig.Foundations.Events.DeadLettersAsync());
        Assert.All(await rig.Foundations.Events.StatusAsync(), status => Assert.Equal(0, status.Failures));
    }

    [PgFact]
    public async Task Restart_after_the_final_gate_completes_the_pending_return_without_a_resident()
    {
        await using var rig = await Rig.Create();
        var run = await rig.AdvanceToFinalRoom(await rig.CreateRun());
        var gateId = run.Data.Rooms[2].Entities.Single(entity => entity.Role == AbyssalEntityRole.Gate).EntityId;
        await rig.Transaction(async (c, tx) => await rig.Runtime.EndGateActivationAsync(c, tx,
            new AbyssalEndGateActivationRequest(run.InstanceId, 3, gateId, run.Data.CreatorCharacterId)));
        Assert.Equal(AbyssalParticipantStatus.Returning, Assert.Single((await rig.State(run.InstanceId)).Participants).Status);

        await rig.Recover(run.InstanceId);
        await rig.Recover(run.InstanceId);
        await rig.Drain();

        var returned = Assert.Single((await rig.State(run.InstanceId)).Participants);
        Assert.Equal(AbyssalParticipantStatus.Returned, returned.Status);
        var saved = (await rig.SpaceItems.GetAsync(returned.ShipId))!;
        Assert.Equal(returned.Origin.SolarSystemId, saved.SolarSystemId);
        Assert.Equal(new[] { returned.Origin.ShipPosition.X, returned.Origin.ShipPosition.Y, returned.Origin.ShipPosition.Z }, saved.Position);
        Assert.Equal("completed", (await rig.Foundations.Content.GetAsync(run.InstanceId))!.State);
        Assert.Empty(rig.Simulator.ParticipantMoves);
        Assert.Single(rig.Simulator.Removals);
    }

    [PgFact]
    public async Task Combat_loss_queues_one_insurance_settlement_and_killmail_even_when_clone_delivery_retries()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        var participant = Assert.Single(run.Data.Participants);
        var killmails = new List<ShipKillmailEvent>();
        rig.Foundations.Events.Subscribe("test.abyssal.combat-loss", [ShipKillmailEvent.Topic], (context, _) =>
        {
            killmails.Add(context.Event.Payload<ShipKillmailEvent>()!);
            return Task.CompletedTask;
        });
        var npc = run.Data.Rooms[0].Entities.First(entity => entity.Role == AbyssalEntityRole.Npc);
        var combat = new AbyssalCombatLoss(ShipLossCause.Npc, npc.EntityId, 0, rig.Now, 40, [], null, []);
        rig.Simulator.RemovalError = "TEST_DEATH_DETACH_PENDING";
        await rig.Transaction(async (c, tx) => await rig.Runtime.ParticipantDestroyedAsync(c, tx,
            new AbyssalParticipantDestroyedRequest(run.InstanceId, participant.CharacterId, participant.ShipId, "ship-destroyed")
            {
                CombatLoss = System.Text.Json.JsonSerializer.SerializeToElement(combat,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            }));
        await rig.Drain();
        Assert.Null(await rig.Items.GetAsync(participant.ShipId));
        Assert.NotNull(await rig.Foundations.Scheduler.FindAsync(InsuranceSettlementJob.Kind, $"ship:{participant.ShipId}"));
        Assert.Null(Assert.Single((await rig.State(run.InstanceId)).Participants).DeathSettlementReceiptAtMs);

        rig.Simulator.RemovalError = null;
        rig.Now += 10_000;
        await rig.Drain();
        Assert.NotNull(Assert.Single((await rig.State(run.InstanceId)).Participants).DeathSettlementReceiptAtMs);
        var mail = Assert.Single(killmails);
        Assert.Equal((participant.ShipId, npc.EntityId, run.Data.SpaceLocationId), (mail.ShipId, mail.KillerShipId, mail.SolarSystemId));
        Assert.Single(await rig.Foundations.Scheduler.ListAsync(InsuranceSettlementJob.Kind));
    }

    [PgFact]
    public async Task Offline_restart_return_confirms_absence_and_commits_ship_character_pose_and_receipt()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        await rig.Recover(run.InstanceId);
        await rig.Drain();

        var state = await rig.State(run.InstanceId);
        var participant = Assert.Single(state.Participants);
        Assert.True(participant.Status == AbyssalParticipantStatus.Returned, string.Join("\n", rig.Problems));
        Assert.NotNull(participant.ReturnedAtMs);
        Assert.Equal(participant.Origin.SolarSystemId, (await rig.Characters.GetAsync(participant.CharacterId))!.SolarSystemId);
        var ship = (await rig.Items.GetAsync(participant.ShipId))!;
        Assert.Equal((participant.CharacterId, participant.Origin.LocationId, CharacterShips.InSpaceFlag),
            (ship.OwnerId, ship.LocationId, ship.Flag));
        var restore = (await rig.SpaceItems.GetAsync(ship.Id))!;
        Assert.Equal(participant.Origin.SolarSystemId, restore.SolarSystemId);
        Assert.Equal(new[] { participant.Origin.ShipPosition.X, participant.Origin.ShipPosition.Y, participant.Origin.ShipPosition.Z }, restore.Position);
        Assert.Single(rig.Simulator.Removals);
        Assert.Equal(0, rig.Simulator.Moves);
        Assert.Empty(rig.Problems);
    }

    [PgFact]
    public async Task Failed_space_detach_keeps_origin_receipt_and_authority_uncommitted_until_retry()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        rig.Simulator.RemovalError = "TEST_DETACH_FAILURE";
        await rig.Recover(run.InstanceId);
        await rig.Drain();
        var pending = Assert.Single((await rig.State(run.InstanceId)).Participants);
        Assert.Equal(AbyssalParticipantStatus.Returning, pending.Status);
        Assert.Null(pending.ReturnedAtMs);
        Assert.Equal(run.Data.SpaceLocationId, (await rig.Items.GetAsync(pending.ShipId))!.LocationId);
        rig.Simulator.RemovalError = null;
        rig.Now += 10_000;
        await rig.Drain();
        Assert.Equal(AbyssalParticipantStatus.Returned, Assert.Single((await rig.State(run.InstanceId)).Participants).Status);
    }

    [PgFact]
    public async Task Startup_selects_unsettled_or_uncleaned_runs_and_preserves_lethal_outcomes()
    {
        await using var rig = await Rig.Create();
        var cleaned = await rig.CreateRun();
        await rig.Recover(cleaned.InstanceId);
        await rig.Drain();
        Assert.Null(await rig.Items.GetAsync(cleaned.Data.TraceItemId));

        var failed = await rig.CreateRun();
        var expired = await rig.CreateRun();
        rig.Now += 10_000;
        var active = await rig.CreateRun();
        var unentered = await rig.CreateRun(enter: false);
        var intermediate = await rig.CreateRun();
        var p = Assert.Single(failed.Data.Participants);
        var capsulePilot = Assert.Single(intermediate.Data.Participants);
        await rig.Transaction(async (c, tx) =>
            await rig.Runtime.ParticipantDestroyedAsync(c, tx,
                new AbyssalParticipantDestroyedRequest(failed.InstanceId, p.CharacterId, p.ShipId, "test-destruction")));
        await rig.Transaction(async (c, tx) =>
            await rig.Runtime.ParticipantDestroyedAsync(c, tx,
                new AbyssalParticipantDestroyedRequest(intermediate.InstanceId, capsulePilot.CharacterId, capsulePilot.ShipId, "test-destruction")));
        var intermediateLoss = await rig.Ships.DestroyShipAsync(capsulePilot.CharacterId, capsulePilot.ShipId, null, "test-intermediate-capsule");
        var capsule = Assert.IsType<Item>(intermediateLoss?.Capsule);

        rig.Now = expired.Data.RunExpiresAtMs!.Value + 1;
        await rig.Transaction(async (c, tx) => await rig.Runtime.ExpireIfDueAsync(c, tx, expired.InstanceId));
        await rig.Transaction(async (c, tx) =>
        {
            var rows = await new AbyssalStartupReadModel(rig.Foundations.ContentSchema).ReadAsync(c, tx);
            Assert.DoesNotContain(rows, row => row.Id == cleaned.InstanceId);
            Assert.Contains(rows, row => row.Id == active.InstanceId && row.State == "active");
            Assert.Contains(rows, row => row.Id == failed.InstanceId && row.State == "failed");
            Assert.Contains(rows, row => row.Id == expired.InstanceId && row.State == "expired");
        });
        await rig.Invoke("RecoverStrandedShipsAsync");
        foreach (var run in new[] { active, failed, expired, intermediate })
        {
            var participant = Assert.Single(run.Data.Participants);
            var shipId = run.InstanceId == intermediate.InstanceId ? capsule.Id : participant.ShipId;
            var ship = Assert.IsType<Item>(await rig.Items.GetAsync(shipId));
            Assert.Equal(((long)run.Data.SpaceLocationId, CharacterShips.InSpaceFlag), (ship.LocationId, ship.Flag));
        }
        var publicCharacter = (await rig.Characters.GetAsync(unentered.Data.CreatorCharacterId))!;
        var recovered = Assert.IsType<Item>(await rig.Items.GetAsync(unentered.Data.CreatorShipId));
        Assert.Equal((publicCharacter.HomeStationId, (int)ItemFlags.Hangar), (recovered.LocationId, (int)recovered.Flag));

        await rig.Invoke("ReconcileAbyssalStartupAsync", CancellationToken.None);
        await rig.Drain();
        Assert.Equal(AbyssalParticipantStatus.Returned, Assert.Single((await rig.State(active.InstanceId)).Participants).Status);
        foreach (var id in new[] { failed.InstanceId, expired.InstanceId, intermediate.InstanceId })
        {
            var participant = Assert.Single((await rig.State(id)).Participants);
            Assert.NotNull(participant.DeathSettlementKey);
            Assert.NotNull(participant.DeathSettlementReceiptAtMs);
        }
    }

    [PgFact]
    public async Task Timeout_death_uses_real_ship_capsule_authority_and_restart_retry_keeps_one_rookie_ship()
    {
        foreach (var failCleanup in new[] { false, true })
        {
            await using var rig = await Rig.Create();
            var run = await rig.CreateRun();
            var original = Assert.Single(run.Data.Participants);
            rig.Now = run.Data.RunExpiresAtMs!.Value + 1;
            rig.Simulator.RemovalError = failCleanup ? "TEST_CLEANUP_FAILURE" : null;
            await rig.Transaction(async (c, tx) => await rig.Runtime.ExpireIfDueAsync(c, tx, run.InstanceId));
            await rig.Drain();
            var first = Assert.Single((await rig.State(run.InstanceId)).Participants);
            var character = (await rig.Characters.GetAsync(original.CharacterId))!;
            var rookieId = character.ShipId!.Value;
            Assert.NotEqual(original.ShipId, rookieId);
            Assert.Null(await rig.Items.GetAsync(original.ShipId));
            if (!failCleanup)
                Assert.True(first.Status == AbyssalParticipantStatus.Destroyed, string.Join(Environment.NewLine, rig.Problems));
            Assert.Equal(AbyssalDeathSettlementCause.RunExpired, first.DeathSettlementCause);
            Assert.Null(first.ReturnedAtMs);
            if (failCleanup)
            {
                Assert.Null(first.DeathSettlementReceiptAtMs);
                rig.Simulator.RemovalError = null;
                rig.Now += 10_000;
                await rig.Recover(run.InstanceId);
                await rig.Drain();
            }
            var final = Assert.Single((await rig.State(run.InstanceId)).Participants);
            Assert.True(final.DeathSettlementReceiptAtMs is not null, string.Join(Environment.NewLine, rig.Problems));
            Assert.Equal(rookieId, (await rig.Characters.GetAsync(original.CharacterId))!.ShipId);
            Assert.Equal(0, rig.Simulator.Moves);
            Assert.Equal(failCleanup ? 2 : 1, rig.Simulator.Removals.Count);
        }
    }

    [PgFact]
    public async Task Far_encounter_and_origin_conduits_are_rejected_through_host_rpc_without_mutation()
    {
        await using var rig = await Rig.Create();
        foreach (var final in new[] { false, true })
        {
            var run = await rig.CreateRun();
            if (final) run = await rig.AdvanceToFinalRoom(run);
            var session = await rig.Connect(run);
            rig.Simulator.Pose = [1e30, 0, 0];
            var marker = run.Data.Rooms.Single(room => room.LocationId == run.Data.CurrentRoomIndex).Entities
                .Single(entity => entity.Role == AbyssalEntityRole.Gate).EntityId;
            var before = (await rig.Foundations.Content.GetAsync(run.InstanceId))!.DataJson;
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.Service.CallAsync(new ServiceCall
            {
                Session = session,
                Method = final ? "AbyssalEndGateActivation" : "AbyssalGateActivation",
                Args = [new PyLong(marker)],
            }));
            Assert.Equal(before, (await rig.Foundations.Content.GetAsync(run.InstanceId))!.DataJson);
        }
        Assert.Equal(0, rig.Simulator.Moves);
    }

    [PgFact]
    public async Task Abyssal_gate_accepts_a_committed_follow_approach_to_the_exact_gate()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        await rig.Drain();
        var session = await rig.Connect(run);
        await rig.Transaction(async (c, tx) =>
        {
            foreach (var npc in run.Data.Rooms[0].Entities.Where(entity => entity.Role == AbyssalEntityRole.Npc))
                await rig.Runtime.NpcDestroyedAsync(c, tx, new AbyssalNpcDestroyedRequest(run.InstanceId, 1, npc.EntityId));
        });
        var gate = run.Data.Rooms[0].Entities.Single(entity => entity.Role == AbyssalEntityRole.Gate);
        var participant = run.Data.Participants.Single();
        var typeRows = await rig.Sde.ReadAsync("types", [gate.TypeId, participant.ShipTypeId]);
        var gateRadius = typeRows.Single(row => row.Key == gate.TypeId).Doc.GetProperty("radius").GetDouble();
        var shipRadius = typeRows.Single(row => row.Key == participant.ShipTypeId).Doc.GetProperty("radius").GetDouble();
        rig.Simulator.Pose = [gate.Position.X + 2_600 + gateRadius + shipRadius, gate.Position.Y, gate.Position.Z];
        var request = new ServiceCall { Session = session, Method = "AbyssalGateActivation", Args = [new PyLong(gate.EntityId)] };

        rig.Simulator.Following = new SimAbyssalFollowApproach(gate.EntityId + 1, 2_500, 100);
        var contentBefore = (await rig.Foundations.Content.GetAsync(run.InstanceId))!.DataJson;
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Service.CallAsync(request).AsTask());
        await rig.Drain();
        Assert.Equal(contentBefore, (await rig.Foundations.Content.GetAsync(run.InstanceId))!.DataJson);
        Assert.Equal(0, rig.Simulator.Moves);
        Assert.DoesNotContain("OnEnteringDungeonRoom", rig.ClientNotifications);

        rig.Simulator.Following = new SimAbyssalFollowApproach(gate.EntityId, 2_500, 100);

        await rig.Service.CallAsync(request);
        await rig.Drain();

        Assert.Equal(2, (await rig.State(run.InstanceId)).CurrentRoomIndex);
        Assert.Equal(1, rig.Simulator.Moves);
        Assert.Equal(new[] { "OnExitingDungeon", "OnEnteringDungeonRoom" }, rig.ClientNotifications
            .Where(name => name is "OnExitingDungeon" or "OnEnteringDungeonRoom"));
    }

    [PgFact]
    public async Task Final_exit_serializes_notices_session_handoff_and_finished_and_retry_does_not_repeat_exit()
    {
        await using var rig = await Rig.Create();
        var run = await rig.AdvanceToFinalRoom(await rig.CreateRun());
        Assert.Equal(new AbyssalPosition(3_932_160, 3_932_160, 3_932_160), run.Data.PrivateSceneOrigin);
        Assert.Equal(3, run.Data.Rooms.Count(room => room.SpawnPrepared));
        Assert.All(run.Data.Rooms.SelectMany(room => room.Entities), entity => Assert.All(
            new[] { entity.Position.X, entity.Position.Y, entity.Position.Z },
            value => Assert.InRange(Math.Abs(value), 0d, 1_000_000_000d)));
        await rig.Drain();
        var session = await rig.Connect(run);
        var gate = run.Data.Rooms.Single(room => room.LocationId == 3).Entities.Single(entity => entity.Role == AbyssalEntityRole.Gate);
        rig.Simulator.Pose = [gate.Position.X, gate.Position.Y, gate.Position.Z];
        rig.Order.Clear();
        await rig.Service.CallAsync(new ServiceCall { Session = session, Method = "AbyssalEndGateActivation", Args = [new PyLong(gate.EntityId)] });
        await rig.Service.CallAsync(new ServiceCall { Session = session, Method = "AbyssalEndGateActivation", Args = [new PyLong(gate.EntityId)] });
        Assert.Empty(rig.Order); // Both commits leave notification ordering to the same durable subscriber.
        await rig.Drain();
        Assert.Equal(new[] { "OnExitingDungeon", "OnAbyssalLocationExited", "SessionChange", "SimArrival", "OnAbyssalContentFinished" }, rig.Order);
        Assert.Equal(AbyssalParticipantStatus.Returned, Assert.Single((await rig.State(run.InstanceId)).Participants).Status);
        Assert.Empty(rig.Problems);
    }

    [PgFact]
    public async Task Reward_wreck_allows_other_participants_in_its_room_to_list_and_take_loot()
    {
        await using var rig = await Rig.Create();
        const long fleetId = 8201;
        var run = await rig.CreateRun(mode: AbyssalGameMode.ThreeFrigates, fleetId: fleetId);
        var creator = Assert.Single(run.Data.Participants);
        var ally = (await rig.CreateRun(enter: false, shipTypeId: creator.ShipTypeId)).Data;
        await rig.Transaction(async (c, tx) =>
        {
            run = (await rig.Runtime.EnterAsync(c, tx, new AbyssalEnterRequest(run.InstanceId,
                new AbyssalParticipantAdmission(ally.CreatorCharacterId, ally.CreatorShipId, creator.ShipTypeId, "frigate",
                    fleetId, creator.Origin)))).State;
            var hidden = (await rig.Sde.ReadAsync("mapSolarSystems", [run.Data.SpaceLocationId])).Single().Doc;
            await rig.Characters.SetLocationAsync(c, tx, ally.CreatorCharacterId, run.Data.SpaceLocationId,
                hidden.GetProperty("constellationID").GetInt32(), hidden.GetProperty("regionID").GetInt32());
            await rig.Items.MoveAsync(c, tx, ally.CreatorShipId, run.Data.SpaceLocationId, CharacterShips.InSpaceFlag);
        });
        await rig.Drain();
        var session = await rig.Connect(run, characterId: ally.CreatorCharacterId);
        var otherRun = await rig.CreateRun();
        var outsider = await rig.Connect(otherRun);
        var cache = run.Data.Rooms[0].Entities.First(entity => entity.Role == AbyssalEntityRole.Container);
        var request = new AbyssalCacheDestroyedEvent(run.InstanceId, run.Data.ContentId, 1, cache.EntityId,
            cache.TypeId, [cache.Position.X, cache.Position.Y, cache.Position.Z], [0, 0, 1]);
        await rig.Publish(AbyssalCacheSettlementProcessor.DestroyedTopic, request, "shared-reward");
        await rig.Drain();

        var wreck = (await rig.Items.GetAsync(Assert.Single(rig.Simulator.Wrecks).WreckId))!;
        Assert.Equal(creator.CharacterId, wreck.OwnerId);
        var statics = await DogmaStatic.LoadAsync(rig.Sde);
        using var containers = new SpaceContainers((ISimulation)rig.Simulator, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.Schemas[4]), new EventBusFacts(rig.Foundations.Events), statics, rig.Space, () => rig.Now);
        Assert.True(await containers.MayViewFromAsync(session, wreck, CancellationToken.None));
        Assert.False(await containers.MayViewFromAsync(outsider, wreck, CancellationToken.None));
        long single = 0, batch = 0;
        await rig.Transaction(async (c, tx) =>
        {
            single = await rig.Items.CreateAsync(c, tx, new NewItem(34, creator.CharacterId, wreck.Id, 0));
            batch = await rig.Items.CreateAsync(c, tx, new NewItem(34, creator.CharacterId, wreck.Id, 0));
        });
        Assert.NotNull(await containers.MoveAsync(session, single, wreck.Id, ally.CreatorShipId, null, CancellationToken.None));
        Assert.True(await containers.MoveAllAsync(session, [batch], wreck.Id, ally.CreatorShipId, CancellationToken.None));
        var empty = (await rig.Items.InContainerAsync(wreck.Id)).Count == 0;
        Assert.Collection(rig.Simulator.WreckChanges,
            first => Assert.Equal((wreck.Id, false), first),
            last => Assert.Equal((wreck.Id, empty), last));
        foreach (var id in new[] { single, batch })
        {
            var moved = (await rig.Items.GetAsync(id))!;
            Assert.Equal((ally.CreatorCharacterId, ally.CreatorShipId), (moved.OwnerId, moved.LocationId));
        }
    }

    [PgFact]
    public async Task Cache_rewards_require_durable_destruction_and_duplicate_events_do_not_duplicate_loot()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        var cache = run.Data.Rooms[0].Entities.Single(entity => entity.Role == AbyssalEntityRole.Container &&
            run.Data.Plan.Rooms[0].Artifacts.Any(artifact => artifact.Kind == AbyssalArtifactKind.MainCache && artifact.Key == entity.PlanKey));
        Assert.Equal(0, await rig.Contents(cache.EntityId));
        await rig.EnsureScene(run, 1);
        var request = new AbyssalCacheDestroyedEvent(run.InstanceId, run.Data.ContentId, 1, cache.EntityId,
            cache.TypeId, [cache.Position.X, cache.Position.Y, cache.Position.Z], [0, 0, 1]);
        await rig.Publish(AbyssalCacheSettlementProcessor.DestroyedTopic, request, "first");
        await rig.Drain();
        var meta = System.Text.Json.JsonSerializer.Deserialize<AbyssalCacheReceipt>((await rig.Items.GetAsync(cache.EntityId))!.CustomInfo!,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.NotNull(meta.DestroyedAtMs);
        Assert.NotNull(meta.WreckItemId);
        Assert.Equal(cache.TypeId == 47951 ? 48120 : 49692, (await rig.Items.GetAsync(meta.WreckItemId.Value))!.TypeId);
        var count = await rig.Contents(meta.WreckItemId.Value);
        Assert.Equal(run.Data.Plan.Rooms[0].Artifacts.Single(value => value.Key == cache.PlanKey).Loot
            .Sum(value => value.IsBlueprintCopy ? value.Count : value.Count > 0 ? 1 : 0), count);
        await rig.Publish(AbyssalCacheSettlementProcessor.DestroyedTopic, request, "duplicate");
        await rig.Drain();
        Assert.Equal(count, await rig.Contents(meta.WreckItemId.Value));
        Assert.Single(rig.Simulator.Wrecks);
        Assert.Empty(rig.Problems);
    }

    [PgFact]
    public async Task Room_materialization_publishes_saved_artifacts_environment_and_npcs_with_stable_scene_keys()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        await rig.Materialize(run, 1);
        var room = run.Data.Rooms[0];
        var plan = run.Data.Plan.Rooms[0];
        Assert.Equal(plan.Artifacts.Count, rig.Simulator.Caches.Count);
        Assert.Equal(plan.EnvironmentObjects.Count, rig.Simulator.EnvironmentObjects.Count);
        Assert.Equal(plan.NpcSpawns.Sum(value => value.Count), rig.Simulator.Spawns.Count);
        Assert.Empty(rig.Simulator.Wrecks);
        foreach (var artifact in plan.Artifacts)
        {
            var reserved = room.Entities.Single(value => value.PlanKey == artifact.Key);
            var published = rig.Simulator.Caches.Single(value => value.Entity.ShipId == reserved.EntityId);
            Assert.Equal((run.InstanceId, 1, artifact.TypeId), (published.Scene.InstanceId, published.Scene.RoomIndex, published.Entity.TypeId));
            Assert.Equal(new[] { reserved.Position.X, reserved.Position.Y, reserved.Position.Z }, published.Position);
            Assert.Equal(0, await rig.Contents(reserved.EntityId));
        }
        foreach (var environment in plan.EnvironmentObjects)
        {
            var reserved = room.Entities.Single(value => value.PlanKey == environment.Key);
            var published = rig.Simulator.EnvironmentObjects.Single(value => value.Object.Body.ItemId == reserved.EntityId);
            Assert.Equal(environment.TypeId, published.Object.Body.TypeId);
            Assert.Equal(new[] { 0d, 1d, 0d }, published.Object.Body.Direction);
            if (environment.PresentationRadiusMeters is { } radius)
                Assert.Equal(radius, published.Object.Body.Radius);
            Assert.Equal(new[] { reserved.Position.X, reserved.Position.Y, reserved.Position.Z }, published.Object.Body.Position);
        }
        await rig.Materialize(run, 1);
        Assert.Equal(plan.Artifacts.Count, rig.Simulator.Caches.Select(value => value.Entity.ShipId).Distinct().Count());
        Assert.Equal(plan.EnvironmentObjects.Count, rig.Simulator.EnvironmentObjects.Select(value => value.Object.Body.ItemId).Distinct().Count());
    }


    [PgFact]
    public async Task Sim_destroyed_room_npcs_record_the_room_and_open_its_gate_through_the_host_subscription()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun(shipDirection: new AbyssalPosition(1, 2, 3));
        await rig.Materialize(run, 1);
        var room = run.Data.Rooms.Single(value => value.LocationId == 1);
        var gate = room.Entities.Single(value => value.Role == AbyssalEntityRole.Gate);
        var closedGate = Assert.Single(rig.Simulator.SceneObjects, value => value.Object.ItemId == gate.EntityId);
        Assert.False(closedGate.Object.IsOpen);
        var npcs = room.Entities.Where(value => value.Role == AbyssalEntityRole.Npc).ToArray();
        Assert.NotEmpty(npcs);
        Assert.True(run.Data.SpaceLocationId > 3, "the test separates hidden system ID from room ordinal");

        var persistNpcDeath = typeof(CharacterServicesComposition)
            .GetMethod("PersistAbyssalNpcDestructionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<AbyssalNpcDestroyedNotice, CancellationToken, ValueTask>>(rig.Host);
        TaskCompletionSource<AbyssalNpcDestroyedNotice>? completion = null;
        rig.Space.AbyssalNpcDestroyedAsync = async (notice, cancellationToken) =>
        {
            try
            {
                await persistNpcDeath(notice, cancellationToken);
                completion?.TrySetResult(notice);
            }
            catch (Exception error)
            {
                completion?.TrySetException(error);
                throw;
            }
        };

        for (var index = 0; index < npcs.Length; index++)
        {
            var npc = npcs[index];
            var spawn = rig.Simulator.Spawns.Single(value => value.Ship.ShipId == npc.EntityId);
            Assert.Equal(new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 1), spawn.Scene);
            var destroyedNotice = new TaskCompletionSource<AbyssalNpcDestroyedNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
            completion = destroyedNotice;
            rig.Simulator.Deliver(new SimDestroyed(
                SpaceSessions.SimNpcSessionBase + (ulong)(index + 1),
                npc.EntityId,
                0,
                [npc.Position.X, npc.Position.Y, npc.Position.Z],
                [0, 0, 1],
                47.0,
                0,
                null,
                npc.TypeId,
                0));
            var notice = await destroyedNotice.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(
                (run.Data.SpaceLocationId, 1, npc.EntityId, npc.TypeId),
                (notice.LocationId, notice.RoomIndex, notice.EntityId, notice.TypeId));
        }

        var saved = await rig.State(run.InstanceId);
        var clearedRoom = saved.Rooms.Single(value => value.LocationId == 1);
        Assert.True(clearedRoom.Cleared);
        Assert.Equal(npcs.Select(value => value.EntityId).Order(), clearedRoom.DestroyedNpcIds.Order());

        var openedGate = rig.Simulator.SceneObjects.Last(value => value.Object.ItemId == gate.EntityId);
        Assert.Equal(new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, 1), openedGate.Object.Scene);
        Assert.True(openedGate.Object.IsOpen);
        Assert.Equal(closedGate.Object.Direction, openedGate.Object.Direction);
        Assert.Empty(rig.Problems);
    }

    [PgFact]
    public async Task Transient_npc_death_write_is_retried_and_opens_the_gate_without_reconnect()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        await rig.Materialize(run, 1);
        var room = run.Data.Rooms.Single(value => value.LocationId == 1);
        var npcs = room.Entities.Where(value => value.Role == AbyssalEntityRole.Npc).ToArray();
        Assert.NotEmpty(npcs);
        var gate = room.Entities.Single(value => value.Role == AbyssalEntityRole.Gate);
        var persist = typeof(CharacterServicesComposition)
            .GetMethod("PersistAbyssalNpcDestructionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<AbyssalNpcDestroyedNotice, CancellationToken, ValueTask>>(rig.Host);
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var written = 0;
        rig.Space.AbyssalNpcDestroyedAsync = async (notice, token) =>
        {
            if (notice.EntityId == npcs[0].EntityId)
            {
                if (Interlocked.Increment(ref attempts) == 1) throw new TimeoutException("Transient write failure");
                retrying.TrySetResult();
                await resume.Task.WaitAsync(token);
            }
            await persist(notice, token);
            if (notice.EntityId == npcs[0].EntityId) committed.TrySetResult();
            if (Interlocked.Increment(ref written) == npcs.Length) allCommitted.TrySetResult();
        };
        for (var index = 0; index < npcs.Length; index++)
        {
            var npc = npcs[index];
            rig.Simulator.Deliver(new SimDestroyed(SpaceSessions.SimNpcSessionBase + (ulong)(index + 1), npc.EntityId, 0,
                [npc.Position.X, npc.Position.Y, npc.Position.Z], [0, 0, 1], 47.0, 0, null, npc.TypeId, 0));
            if (index == 0)
            {
                await retrying.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(rig.Space.IsDungeonNpcTracked(run.Data.SpaceLocationId, npc.EntityId));
                resume.TrySetResult();
                await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        await allCommitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var saved = (await rig.State(run.InstanceId)).Rooms[0];
        Assert.True(saved.Cleared);
        Assert.Equal(npcs.Select(value => value.EntityId).Order(), saved.DestroyedNpcIds.Order());
        Assert.Equal(2, attempts);
        Assert.True(rig.Simulator.SceneObjects.Last(value => value.Object.ItemId == gate.EntityId).Object.IsOpen);
    }

    [PgFact]
    public async Task Cache_destruction_after_deadline_suppresses_rewards()
    {
        await using var rig = await Rig.Create();
        var run = await rig.CreateRun();
        var cache = run.Data.Rooms[0].Entities.Single(entity => entity.Role == AbyssalEntityRole.Container &&
            run.Data.Plan.Rooms[0].Artifacts.Any(artifact => artifact.Kind == AbyssalArtifactKind.MainCache && artifact.Key == entity.PlanKey));
        await rig.Drain();
        rig.Now = run.Data.RunExpiresAtMs!.Value + 1;
        await rig.Publish(AbyssalCacheSettlementProcessor.DestroyedTopic,
            new AbyssalCacheDestroyedEvent(run.InstanceId, run.Data.ContentId, 1, cache.EntityId, cache.TypeId,
                [cache.Position.X, cache.Position.Y, cache.Position.Z], [0, 0, 1]), "expired");
        await rig.Drain();
        var meta = System.Text.Json.JsonSerializer.Deserialize<AbyssalCacheReceipt>((await rig.Items.GetAsync(cache.EntityId))!.CustomInfo!,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.True(meta.Suppressed);
        Assert.Null(meta.WreckItemId);
        Assert.Empty(rig.Simulator.Wrecks);
        Assert.Equal(0, await rig.Contents(cache.EntityId));
        Assert.Empty(rig.Problems);
    }

    internal sealed class Rig : IAsyncDisposable
    {
        public required NpgsqlDataSource Source { get; init; }
        public required Foundations Foundations { get; init; }
        public required PgCharacterStore Characters { get; init; }
        public required PgItemStore Items { get; init; }
        public required PgSpaceItemStore SpaceItems { get; init; }
        public required AbyssalContentRuntime Runtime { get; init; }
        public required AbyssalStaticCatalog Catalog { get; init; }
        public required CreationCatalog Creation { get; init; }
        public required StationCatalog Stations { get; init; }
        public required SolarSystemCatalog Systems { get; init; }
        public required SdeReader Sde { get; init; }
        public required AbyssalRoomSpawnReservation Reservation { get; init; }
        public required CharacterServicesComposition Host { get; init; }
        public required SpaceSessions Space { get; init; }
        public required FlowSim Simulator { get; init; }
        public required CharacterSessions Sessions { get; init; }
        public required CharacterShips Ships { get; init; }
        public required AbyssalMgrService Service { get; init; }
        public required string[] Schemas { get; init; }
        public List<string> Order { get; } = [];
        public List<string> ClientNotifications { get; } = [];
        public List<string> MessageOrder { get; } = [];
        public List<string> Problems { get; } = [];
        public long Now { get; set; } = 1_790_000_000_000;

        public static async Task<Rig> Create(ISimulation? realSimulation = null, Func<DogmaStatic, Task<DogmaStatic>>? configureDogma = null)
        {
            var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
            var cs = new NpgsqlConnectionStringBuilder(PgConnection.ForTest(url));
            Assert.Equal(new NpgsqlConnectionStringBuilder(PgConnection.ToConnectionString(url)).Database, cs.Database);
            Assert.Matches(@"^eve(?:_p\d+)?$", cs.Database);
            var source = NpgsqlDataSource.Create(cs.ConnectionString);
            var suffix = Guid.NewGuid().ToString("N");
            var schemas = Enumerable.Range(0, 13).Select(index => $"abyss_hf_{index}_{suffix}").ToArray();
            await PgCharacterStore.MigrateAsync(source, schemas[0]);
            await PgItemStore.MigrateAsync(source, schemas[1]);
            await PgSkillStore.MigrateAsync(source, schemas[2]);
            await PgModuleStateStore.MigrateAsync(source, schemas[3]);
            await PgSpaceItemStore.MigrateAsync(source, schemas[4]);
            await Eve.Crimewatch.PgCrimewatchStore.MigrateAsync(source, schemas[10]);
            await using (var fleet = source.CreateCommand($"""
                CREATE SCHEMA {schemas[9]};
                CREATE TABLE {schemas[9]}.fleets (fleet_id bigint PRIMARY KEY);
                CREATE TABLE {schemas[9]}.fleet_members (
                    fleet_id bigint, character_id bigint UNIQUE, wing_id bigint, squad_id bigint,
                    role smallint, job smallint, accepts_fleet_warp boolean, accepts_conduit_jumps boolean,
                    accepts_fleet_regroups boolean, ship_type_id bigint, joined_at bigint NOT NULL DEFAULT 0);
                """)) await fleet.ExecuteNonQueryAsync();
            Rig? rig = null;
            var mapping = new Dictionary<string, string>
            {
                ["EVE_SCHEDULER_SCHEMA"] = schemas[5],
                ["EVE_EVENTS_SCHEMA"] = schemas[6],
                ["EVE_RELATIONS_SCHEMA"] = schemas[7],
                ["EVE_CONTENT_SCHEMA"] = schemas[8],
            };
            var foundations = await Foundations.CreateAsync(source, () => rig?.Now ?? 1_790_000_000_000,
                (key, fallback) => mapping.GetValueOrDefault(key, fallback), text => rig?.Problems.Add(text));
            var sde = new SdeReader(source);
            var statics = await DogmaStatic.LoadAsync(sde);
            if (configureDogma is not null)
                statics = await configureDogma(statics);
            var characters = new PgCharacterStore(source, schemas[0]);
            var items = new PgItemStore(source, schemas[1]);
            var spaces = new PgSpaceItemStore(source, schemas[4]);
            var itemTypes = new ItemTypeCatalog(sde);
            var creation = await CreationCatalog.LoadAsync(sde, (long?)null);
            var stations = await StationCatalog.LoadAsync(sde);
            var systems = await SolarSystemCatalog.LoadAsync(sde);
            var catalog = await AbyssalStaticCatalog.LoadAsync(sde);
            var ships = new CharacterShips(source, statics, characters, items,
                new PgSkillStore(source, schemas[2]), new PgModuleStateStore(source, schemas[3]));
            var simulation = DispatchProxy.Create<ISimulation, FlowSim>();
            var fake = (FlowSim)(object)simulation;
            fake.Inner = realSimulation;
            var sessions = new CharacterSessions();
            var space = new SpaceSessions(simulation, ships, statics, stations, systems,
                () => rig?.Now ?? 1_790_000_000_000, log: text => rig?.Problems.Add(text), spaceItems: spaces);
            space.AbyssalEnvironmentEffects = (_, _) => [];
            space.RookieShipOfRace = raceId => creation.Race(raceId)?.ShipTypeId;
            var runtime = new AbyssalContentRuntime(foundations.Content, foundations.Events, foundations.Scheduler);
            var loot = new AbyssalLootMaterializer(items, itemTypes, await AbyssalLootMaterializer.LoadBlueprintCategoryIdAsync(sde));
            var reservation = new AbyssalRoomSpawnReservation(sde, items, itemTypes, catalog, runtime);
            var host = (CharacterServicesComposition)RuntimeHelpers.GetUninitializedObject(typeof(CharacterServicesComposition));
            void Field(string name, object value) => typeof(CharacterServicesComposition).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, value);
            Field("source", source); Field("foundations", foundations); Field("sde", sde);
            Field("characters", characters); Field("items", items); Field("itemTypes", itemTypes);
            Field("spaceItemStore", spaces); Field("spaceSessions", space); Field("ships", ships); Field("dogma", statics);
            Field("catalog", creation); Field("stations", stations); Field("solarSystems", systems); Field("characterSessions", sessions);
            Field("abyssalRuntime", runtime); Field("abyssalCatalog", catalog);
            Field("fleetStore", new FleetStore(source, schemas[9]));
            Field("crimewatchStore", new Eve.Crimewatch.PgCrimewatchStore(source, schemas[10]));
            Field("dungeonReadModel", new PersistenceDungeonReadModel(
                (table, ct) => sde.ReadAsync(table, cancellationToken: ct), foundations.Content.ActiveByKindAsync,
                (_, _) => Task.FromResult(new System.Text.Json.Nodes.JsonObject()), () => rig!.Now));
            Field("abyssalDeathSettlement", new AbyssalDeathSettlementProcessor(
                ships, characters, items, itemTypes, creation, stations, foundations.Scheduler));
            Field("abyssalPublicationLock", new SemaphoreSlim(1, 1));
            Field("abyssalRoomSpawnReservation", reservation);
            Field("abyssalNotifications", new AbyssalNotificationAdapter(sessions));
            Field("abyssalCacheSettlement", new AbyssalCacheSettlementProcessor(items, itemTypes, sde,
                foundations.Content, foundations.Events, loot, () => rig!.Now));
            Field("abyssalDogmaEffectsByContentId", new ConcurrentDictionary<string, IReadOnlyList<EffectDef>>(StringComparer.Ordinal));
            var deploymentRules = await AbyssalDeploymentEligibility.LoadAsync(sde, itemTypes);
            Field("abyssalDeploymentEligibility", deploymentRules);
            Field("abyssalTraceRadius", (await sde.ReadAsync("types", [AbyssalTraceFactory.TraceTypeId])).Single().Doc.GetProperty("radius").GetDouble());
            Field("abyssalRunAdmission", new AbyssalRunAdmission(source, characters, items, itemTypes, catalog, runtime,
                foundations.Events, new AbyssalFilamentConsumer(items, itemTypes), deploymentRules,
                typeof(CharacterServicesComposition).GetMethod("ReadAbyssalDeploymentEligibilityAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .CreateDelegate<Func<AbyssalRunAdmissionRequest, CancellationToken, Task<AbyssalParticipantPoseResult>>>(host),
                await AbyssalLootMaterializer.LoadBlueprintCategoryIdAsync(sde),
                (await sde.ReadAsync("types", [AbyssalTraceFactory.TraceTypeId])).Single().Doc.GetProperty("radius").GetDouble(), () => rig!.Now));
            host.RegisterAbyssalReturnAndCacheHandlers();
            var handler = typeof(CharacterServicesComposition).GetMethod("HandleAbyssalRpcAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Func<ServiceCall, CancellationToken, ValueTask<PyValue>>>(host);
            rig = new Rig
            {
                Source = source,
                Foundations = foundations,
                Characters = characters,
                Items = items,
                SpaceItems = spaces,
                Runtime = runtime,
                Catalog = catalog,
                Creation = creation,
                Stations = stations,
                Systems = systems,
                Sde = sde,
                Reservation = reservation,
                Host = host,
                Space = space,
                Simulator = fake,
                Sessions = sessions,
                Service = new AbyssalMgrService(handler),
                Ships = ships,
                Schemas = schemas,
            };
            fake.Order = rig.Order;
            space.FindAbyssalReconnectAsync = typeof(CharacterServicesComposition).GetMethod("FindAbyssalReconnectAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Func<ClientSession, long, long, CancellationToken, Task<AbyssalReconnectBinding?>>>(host);
            space.ResumePendingAbyssalEntryAsync = typeof(CharacterServicesComposition).GetMethod("ResumePendingAbyssalEntryAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Func<ClientSession, ShipSnapshot, AbyssalReconnectBinding, CancellationToken, Task>>(host);
            space.AbyssalParticipantDisconnectedAsync = typeof(CharacterServicesComposition).GetMethod("PersistAbyssalDisconnectAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Func<AbyssalParticipantDisconnectedNotice, CancellationToken, ValueTask>>(host);
            await foundations.Content.AttachAsync();
            await foundations.Events.PumpAsync();
            rig.Problems.Clear();
            return rig;
        }

        public async Task<AbyssalRunState> CreateRun(bool enter = true, AbyssalPosition? shipDirection = null, int? shipTypeId = null,
            bool persistEntry = true, bool prepareRoom = true, AbyssalGameMode mode = AbyssalGameMode.SoloCruiser, long? fleetId = null)
        {
            var initialDirection = shipDirection ?? new AbyssalPosition(0, 0, 1);
            const int origin = 30000142;
            var system = (await Sde.ReadAsync("mapSolarSystems", [origin])).Single().Doc;
            var race = Creation.Races.First();
            var bloodline = Creation.Bloodlines.First(value => value.RaceId == race.Id);
            var school = CreationCatalog.Schools.First(value => value.RaceId == race.Id);
            var home = Stations.Get(Creation.StarterFor(school.CorporationId)!.StationId)!;
            var type = shipTypeId ?? Catalog.AllowedShipTypeIdsByMode[mode].Order().First();
            var filament = Catalog.FilamentsByTypeId.Values.First(value => value.Tier == 0);
            var shipRadius = (await Sde.ReadAsync("types", [type])).Single().Doc.GetProperty("radius").GetDouble();
            AbyssalRunState? run = null;
            await Transaction(async (c, tx) =>
            {
                var character = await Characters.InsertAsync(c, tx, new NewCharacter(1, "Host abyss " + Guid.NewGuid().ToString("N")[..12],
                    0, race.Id, bloodline.Id, 1, school.Id, CreationCatalog.CharacterTypeId(bloodline.Id), school.CorporationId,
                    null, home.Id, origin, system.GetProperty("constellationID").GetInt32(), system.GetProperty("regionID").GetInt32(), null, null));
                var ship = await Items.CreateAsync(c, tx, new NewItem(type, character, origin, CharacterShips.InSpaceFlag, 1, Singleton: true));
                await Characters.SetShipAsync(c, tx, character, ship);
                await Characters.SetStationAsync(c, tx, character, 0);
                var trace = await Items.CreateAsync(c, tx, new NewItem(AbyssalTraceFactory.TraceTypeId, 1, origin, CharacterShips.InSpaceFlag, 1, Singleton: true));
                var contentId = Guid.NewGuid().ToString("D");
                var hidden = Catalog.AbyssalSystemsById.Keys.Order().First();
                var plan = Catalog.CreatePlan(filament.TypeId, mode, trace, contentId, hidden);
                plan = await AbyssalLootPlanResolver.FreezeBlueprintCopiesAsync(plan, new ItemTypeCatalog(Sde),
                    await AbyssalLootMaterializer.LoadBlueprintCategoryIdAsync(Sde));
                var started = await Runtime.StartAsync(c, tx, new AbyssalStartRequest(trace, character, ship, fleetId,
                    mode, filament.TypeId, origin, origin, new AbyssalPosition(10, 20, 30), Now + 1_800_000, plan));
                await Items.SetCustomInfoAsync(c, tx, trace,
                    System.Text.Json.JsonSerializer.Serialize(new AbyssalTracePoseSnapshot(1, [10, 20, 30], [initialDirection.X, initialDirection.Y, initialDirection.Z]),
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
                if (!enter) { run = started.State; return; }
                var entered = await Runtime.EnterAsync(c, tx, new AbyssalEnterRequest(started.State.InstanceId,
                    new AbyssalParticipantAdmission(character, ship, type,
                        mode == AbyssalGameMode.ThreeFrigates ? "frigate" : "cruiser", fleetId,
                        new AbyssalParticipantOrigin(origin, origin, new AbyssalPosition(10, 20, 30), initialDirection, shipRadius))));
                if (prepareRoom) await Reservation.PrepareAsync(c, tx, entered.State, 1);
                if (persistEntry)
                {
                    var hiddenRow = (await Sde.ReadAsync("mapSolarSystems", [hidden])).Single().Doc;
                    await Characters.SetLocationAsync(c, tx, character, hidden, hiddenRow.GetProperty("constellationID").GetInt32(), hiddenRow.GetProperty("regionID").GetInt32());
                    await Items.MoveAsync(c, tx, ship, hidden, CharacterShips.InSpaceFlag);
                }
                run = await Runtime.FindByTraceItemIdAsync(c, tx, trace);
            });
            return run!;
        }

        public async Task<AbyssalRunState> AdvanceToFinalRoom(AbyssalRunState run)
        {
            for (var room = 1; room <= 3; room++)
            {
                await Transaction(async (c, tx) =>
                {
                    foreach (var npc in run.Data.Rooms.Single(value => value.LocationId == room).Entities.Where(value => value.Role == AbyssalEntityRole.Npc))
                        run = (await Runtime.NpcDestroyedAsync(c, tx, new AbyssalNpcDestroyedRequest(run.InstanceId, room, npc.EntityId))).State;
                    if (room < 3)
                    {
                        var gate = run.Data.Rooms.Single(value => value.LocationId == room).Entities.Single(value => value.Role == AbyssalEntityRole.Gate);
                        run = (await Runtime.ActivateRoomGateAsync(c, tx,
                            new AbyssalRoomGateActivationRequest(run.InstanceId, room, gate.EntityId, run.Data.CreatorCharacterId))).State;
                        await Reservation.PrepareAsync(c, tx, run, room + 1);
                        run = (await Runtime.FindByTraceItemIdAsync(c, tx, run.Data.TraceItemId))!;
                    }
                });
            }
            return run;
        }

        public async Task<ClientSession> Connect(AbyssalRunState run, long sessionOffset = 100, long? characterId = null)
        {
            var p = characterId is { } id ? run.Data.Participants.Single(item => item.CharacterId == id) : Assert.Single(run.Data.Participants);
            var session = new ClientSession(new RecordingSink(Order, ClientNotifications, MessageOrder))
            { SessionId = p.CharacterId + sessionOffset, ClientId = p.CharacterId + sessionOffset + 100 };
            session.Set("charid", new PyLong(p.CharacterId)); session.Set("shipid", new PyLong(p.ShipId));
            session.Set("solarsystemid", new PyInt(run.Data.SpaceLocationId));
            session.Set("solarsystemid2", new PyInt(run.Data.SpaceLocationId));
            session.Set("locationid", new PyInt(run.Data.SpaceLocationId));
            Sessions.Enter(p.CharacterId, session);
            await Space.OnCharacterEnteredAsync(session, p.CharacterId, CancellationToken.None);
            Order.Clear();
            return session;
        }

        public async Task<ClientSession> ConnectPublic(AbyssalRunState run, IReadOnlyList<double>? position = null)
        {
            var character = (await Characters.GetAsync(run.Data.CreatorCharacterId))!;
            var ship = (await Items.GetAsync(run.Data.CreatorShipId))!;
            var type = (await new ItemTypeCatalog(Sde).GetAsync(ship.TypeId))!;
            var radius = (await Sde.ReadAsync("types", [ship.TypeId])).Single().Doc.GetProperty("radius").GetDouble();
            await Transaction((c, tx) => SpaceItems.SaveAsync(c, tx, new SpaceItem(ship.Id, character.SolarSystemId,
                position ?? [10, 20, 30], [0, 0, 1], radius, type.GroupId, 0, character.Id, character.CorporationId, 0, 0, long.MaxValue)));
            var session = new ClientSession(new RecordingSink(Order, ClientNotifications, MessageOrder)) { SessionId = character.Id + 100, ClientId = character.Id + 200 };
            session.Set("charid", new PyLong(character.Id)); session.Set("shipid", new PyLong(ship.Id));
            session.Set("solarsystemid", new PyInt(character.SolarSystemId)); session.Set("solarsystemid2", new PyInt(character.SolarSystemId));
            session.Set("locationid", new PyInt(character.SolarSystemId));
            Sessions.Enter(character.Id, session);
            await Space.OnCharacterEnteredAsync(session, character.Id, CancellationToken.None);
            return session;
        }

        public async Task Disconnect(ClientSession session) =>
            await (Task)typeof(SpaceSessions).GetMethod("OnSessionClosedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Space, [session])!;

        public async Task Transaction(Func<NpgsqlConnection, NpgsqlTransaction, Task> action)
        {
            await using var c = await Source.OpenConnectionAsync();
            await using var tx = await c.BeginTransactionAsync();
            await action(c, tx);
            await tx.CommitAsync();
        }
        public Task Materialize(AbyssalRunState run, int ordinal) => Transaction((c, tx) =>
            Invoke("PrepareAndMaterializeAbyssalRoomAsync", c, tx, run, ordinal, CancellationToken.None));
        public async Task EnsureScene(AbyssalRunState run, int room)
        {
            var center = await Reservation.ResolvePrivateSceneOriginAsync(run.Data, CancellationToken.None);
            Assert.Null(await Space.EnsureAbyssalSceneAsync(new SimAbyssalSceneSpec(
                new SimSceneKey(run.Data.SpaceLocationId, run.InstanceId, room),
                new SimAbyssalEnvironmentProfile([], []),
                new SimAbyssalBoundaryProfile([center.X, center.Y, center.Z], 75000, 1000,
                    [new SimAbyssalBoundaryDamagePoint(0, 10.55), new SimAbyssalBoundaryDamagePoint(75000, 778.55)], 15000),
                DateTimeOffset.FromUnixTimeMilliseconds(run.Data.RunExpiresAtMs!.Value).ToFileTime()), []));
        }
        public Task Recover(long id) => Transaction(async (c, tx) => await Runtime.RecoverAfterServerRestartAsync(c, tx, id));
        public async Task<AbyssalRunData> State(long id) => (await Foundations.Content.GetAsync(id))!.Data<AbyssalRunData>()!;
        public Task Publish(string topic, object payload, string key) => Transaction(async (c, tx) => await Foundations.Events.PublishAsync(c, tx, topic, payload, key));
        public async Task Drain()
        {
            for (var attempt = 0; attempt < 30; attempt++)
                if ((await Foundations.Events.PumpAsync()).Delivered == 0) break;
        }
        public async Task<long> Contents(long id)
        {
            await using var command = Source.CreateCommand($"SELECT count(*) FROM {Schemas[1]}.items WHERE location_id=$1");
            command.Parameters.AddWithValue(id);
            return (long)(await command.ExecuteScalarAsync())!;
        }
        public async Task Invoke(string method, params object[] args)
        {
            var result = typeof(CharacterServicesComposition).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Host, args);
            await (Task)result!;
        }
        public async ValueTask DisposeAsync()
        {
            Space.Dispose();
            await Foundations.DisposeAsync();
            foreach (var schema in Schemas)
            {
                await using var command = Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
            await Source.DisposeAsync();
        }
    }

    public class FlowSim : DispatchProxy
    {
        public ISimulation? Inner { get; set; }
        public Action<SimCondition>? ConditionObserved { get; set; }
        private async Task<CommandReply> ObserveConditionAsync(ulong sessionId, byte code, double[] args, CancellationToken ct)
        {
            var reply = await Inner!.CommandAsync(sessionId, code, args, ct);
            if (reply.Condition is { } condition) ConditionObserved?.Invoke(condition);
            return reply;
        }
        public List<SimEnter> Enters { get; } = [];
        public string? RebindRefusal { get; set; }
        public List<SimEnterPublicParticipant> PublicEnters { get; } = [];
        public bool DropNextPublicMoveReply { get; set; }
        public bool DropNextEnterReply { get; set; }
        public bool HoldNextRemoteRepairResult { get; set; }
        public TaskCompletionSource<SimRemoteRepairCycleResult> HeldRemoteRepairResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseHeldRemoteRepairResult() => (Inner ?? throw new InvalidOperationException("No simulator"))
            .RemoteRepairCycleResult(HeldRemoteRepairResult.Task.GetAwaiter().GetResult());
        private static async Task<SimEnterPublicParticipantReply> DropEnterReplyAsync(ISimulation inner, SimEnterPublicParticipant entry, CancellationToken ct)
        {
            var reply = await inner.EnterPublicParticipantInOrderAsync(entry, _ => { }, ct);
            if (reply.Error is not null) throw new InvalidOperationException($"Real simulator refused fault-injected entry: {reply.Error}");
            throw new SimUnavailableException("Test lost a successful enter reply.");
        }
        private static async Task<SimMovePublicParticipantReply> DropMoveReplyAsync(ISimulation inner, SimMovePublicParticipant request, CancellationToken ct)
        {
            var actual = await inner.MovePublicParticipantInOrderAsync(request, _ => { }, ct);
            if (actual.Error is not null) throw new InvalidOperationException($"Real simulator refused fault-injected move: {actual.Error}");
            throw new SimUnavailableException("Test lost a successful public move reply.");
        }
        public List<SimRemoveAbyssalParticipant> Removals { get; } = [];
        public List<SimSceneKey> RemovedScenes { get; } = [];
        public HashSet<SimSceneKey> LiveScenes { get; } = [];
        public List<SimAbyssalSceneSpec> EnsuredSceneSpecs { get; } = [];
        public SimSceneKey? BlockedCleanupScene { get; set; }
        public TaskCompletionSource? SceneEnsureStarted { get; set; }
        public TaskCompletionSource? AllowSceneEnsure { get; set; }
        private static async Task<string?> AwaitSceneEnsureAsync(Task task) { await task; return null; }
        public List<SimPlaceWreck> Wrecks { get; } = [];
        public List<(long WreckId, bool Empty)> WreckChanges { get; } = [];
        public List<SimEnsureAbyssalRewardCache> Caches { get; } = [];
        public List<SimEnsureAbyssalEnvironmentObject> EnvironmentObjects { get; } = [];
        public List<SimSpawn> Spawns { get; } = [];
        public List<SimEnsureAbyssalSceneObject> SceneObjects { get; } = [];
        private Action<SimMessage>? _received;
        public void Deliver(SimMessage message) => _received?.Invoke(message);
        public List<string> Order { get; set; } = [];
        public string? RemovalError { get; set; }
        public IReadOnlyList<double> Pose { get; set; } = [0, 0, 0];
        public IReadOnlyList<double> ShipDirection { get; set; } = [0, 0, 1];
        public SimAbyssalFollowApproach? Following { get; set; }
        public int Moves { get; private set; }
        public int MoveRefusals { get; set; }
        public List<SimMoveAbyssalParticipant> ParticipantMoves { get; } = [];
        public int PublicPoseQueries { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(method);
            if (Inner is not null)
            {
                if (ConditionObserved is not null && method.Name == nameof(ISimulation.CommandAsync) && (byte)args![1]! == SimCommands.GetCondition)
                    return ObserveConditionAsync((ulong)args[0]!, (byte)args[1]!, (double[])args[2]!, (CancellationToken)args[3]!);
                if (method.Name == nameof(ISimulation.RemoteRepairCycleResult) && HoldNextRemoteRepairResult)
                {
                    HoldNextRemoteRepairResult = false;
                    HeldRemoteRepairResult.TrySetResult((SimRemoteRepairCycleResult)args![0]!);
                    return null;
                }
                if (method.Name == nameof(ISimulation.EnterAsync)) Enters.Add((SimEnter)args![0]!);
                if (method.Name == nameof(ISimulation.EnterPublicParticipantInOrderAsync)) PublicEnters.Add((SimEnterPublicParticipant)args![0]!);
                if (method.Name == nameof(ISimulation.EnterPublicParticipantInOrderAsync) && DropNextEnterReply)
                {
                    DropNextEnterReply = false;
                    return DropEnterReplyAsync(Inner, (SimEnterPublicParticipant)args![0]!, (CancellationToken)args[2]!);
                }
                if (method.Name == nameof(ISimulation.MovePublicParticipantInOrderAsync) && DropNextPublicMoveReply)
                {
                    DropNextPublicMoveReply = false;
                    return DropMoveReplyAsync(Inner, (SimMovePublicParticipant)args![0]!, (CancellationToken)args[2]!);
                }
                if (method.Name == nameof(ISimulation.EnsureAbyssalSceneObjectAsync))
                    SceneObjects.Add((SimEnsureAbyssalSceneObject)args![0]!);
                return method.Invoke(Inner, args);
            }
            if (method.Name == "get_IsConnected") return true;
            if (method.Name == "add_Received") { _received += (Action<SimMessage>)args![0]!; return null; }
            if (method.Name == "remove_Received") { _received -= (Action<SimMessage>)args![0]!; return null; }
            if (method.Name.StartsWith("add_") || method.Name.StartsWith("remove_")) return null;
            if (method.Name == nameof(ISimulation.RebindAbyssalSessionAsync)) return Task.FromResult(RebindRefusal);
            if (method.Name == "RemoveAbyssalParticipantAsync")
            {
                var request = (SimRemoveAbyssalParticipant)args![0]!;
                Removals.Add(request);
                return Task.FromResult(new SimRemoveAbyssalParticipantReply(request.RequestId, true, RemovalError));
            }
            if (method.Name == "GetAbyssalParticipantPoseAsync")
            {
                var request = (SimGetAbyssalParticipantPose)args![0]!;
                if (request.Scene.InstanceId == 0) PublicPoseQueries++;
                return Task.FromResult(new SimGetAbyssalParticipantPoseReply(request.RequestId, request.Scene, request.ShipId, Pose, ShipDirection, null)
                {
                    Deployment = request.Scene.InstanceId == 0 ? new SimAbyssalDeploymentSnapshot(false, false, false, false, false, []) : null,
                    Following = request.Scene.InstanceId == 0 ? null : Following,
                });
            }
            if (method.Name is "MoveAbyssalParticipantAsync" or "MoveAbyssalParticipantInOrderAsync")
            {
                Moves++;
                var move = (SimMoveAbyssalParticipant)args![0]!;
                ParticipantMoves.Add(move);
                if (MoveRefusals > 0)
                {
                    MoveRefusals--;
                    if (method.Name == "MoveAbyssalParticipantInOrderAsync")
                        ((Action<SimMoveAbyssalParticipantReply>)args[1]!)(new SimMoveAbyssalParticipantReply(move.RequestId, "ABYSSAL_PARTICIPANT_IN_TRANSITION"));
                    return Task.FromResult<string?>("ABYSSAL_PARTICIPANT_IN_TRANSITION");
                }
                if (method.Name == "MoveAbyssalParticipantInOrderAsync")
                    ((Action<SimMoveAbyssalParticipantReply>)args[1]!)(new SimMoveAbyssalParticipantReply(move.RequestId, null));
                Order.Add("SimArrival");
                return Task.FromResult<string?>(null);
            }
            if (method.Name == "EnsureAbyssalSceneAsync")
            {
                var spec = ((SimEnsureAbyssalScene)args![0]!).Spec;
                EnsuredSceneSpecs.Add(spec);
                LiveScenes.Add(spec.Scene);
                SceneEnsureStarted?.TrySetResult();
                return AllowSceneEnsure is { } allowed ? AwaitSceneEnsureAsync(allowed.Task) : Task.FromResult<string?>(null);
            }
            if (method.Name == "RemoveAbyssalSceneAsync")
            {
                var scene = ((SimRemoveAbyssalScene)args![0]!).Scene;
                if (BlockedCleanupScene == scene) return Task.FromResult<string?>("ABYSSAL_SCENE_OCCUPIED");
                LiveScenes.Remove(scene);
                RemovedScenes.Add(scene);
                return Task.FromResult<string?>(null);
            }
            if (method.Name == "RemoveAbyssalTraceAsync")
            {
                var request = (SimRemoveAbyssalTrace)args![0]!;
                return Task.FromResult(new SimRemoveAbyssalTraceReply(request.RequestId, SimAbyssalTraceStatus.AlreadyAbsent, 0, null));
            }
            if (method.Name == "EnsureAbyssalTracePublishedAsync")
            {
                var trace = (SimEnsureAbyssalTracePublished)args![0]!;
                Order.Add("TracePublish");
                return Task.FromResult(new SimEnsureAbyssalTracePublishedReply(trace.RequestId, SimAbyssalTraceStatus.Created, 1, true, null));
            }
            if (method.Name == "CommandAsync")
                return Task.FromResult(new CommandReply(true, 0, null) { Position = Pose, Direction = [0, 0, 1], Distance = 0 });
            if (method.Name == "SpawnAsync")
            {
                var spawn = (SimSpawn)args![0]!;
                Spawns.Add(spawn);
                return Task.FromResult(new SimSpawnReply(spawn.RequestId, null, null));
            }
            if (method.Name == "EnsureAbyssalSceneObjectAsync")
            {
                SceneObjects.Add((SimEnsureAbyssalSceneObject)args![0]!);
                return Task.FromResult<string?>(null);
            }
            if (method.Name == "EnsureAbyssalRewardCacheAsync")
            {
                Caches.Add((SimEnsureAbyssalRewardCache)args![0]!);
                return Task.FromResult<string?>(null);
            }
            if (method.Name == "EnsureAbyssalEnvironmentObjectAsync")
            {
                EnvironmentObjects.Add((SimEnsureAbyssalEnvironmentObject)args![0]!);
                return Task.FromResult<string?>(null);
            }
            if (method.Name == nameof(ISimulation.ChangeWreckAsync) && args is [_, long wreckId, bool empty, ..])
            {
                WreckChanges.Add((wreckId, empty));
                return Task.FromResult(new CommandReply(true, 0, null));
            }
            if (method.Name == "EnsureAbyssalLootContainerAsync")
            {
                Wrecks.Add(((SimEnsureAbyssalLootContainer)args![0]!).Container);
                return Task.FromResult<string?>(null);
            }
            if (method.ReturnType == typeof(Task<string>)) return Task.FromResult<string?>(null);
            if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (method.ReturnType == typeof(void)) return null;
            throw new NotSupportedException(method.Name);
        }
    }

    private sealed class RecordingSink(List<string> order, List<string>? notifications = null, List<string>? messageOrder = null) : IPacketSink
    {
        public void Send(PyValue packet)
        {
            if (packet is not PyObject obj || obj.Args is not PyTuple tuple) return;
            var fields = tuple.Items;
            if (fields[0] is PyInt { Value: MachoMessage.SessionChangeNotification })
            {
                order.Add("SessionChange");
                messageOrder?.Add("SessionChange");
                return;
            }
            if (fields[0] is not PyInt { Value: MachoMessage.Notification }) return;
            var address = MachoAddress.Decode(fields[2]);
            if (address.BroadcastId is { } broadcastId)
            {
                notifications?.Add(broadcastId);
                if (broadcastId is "OnItemChange" or "OnPvpTimerUpdate")
                    messageOrder?.Add(broadcastId);
            }
            if (address.BroadcastId is "OnItemChange" or "OnExitingDungeon" or "OnAbyssalLocationExited" or "OnAbyssalContentFinished")
                order.Add(address.BroadcastId);
        }
    }
}
