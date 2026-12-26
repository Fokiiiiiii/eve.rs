using System.Text.Json;
using Eve.Content;
using Eve.Crimewatch;
using Eve.Data;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Space;
using static Eve.Host.VoidSpaceCatalog;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private readonly VoidSpaceCatalog voidSpace = VoidSpaceCatalog.Installed();

    private async ValueTask<PyValue?> HandleVoidSpaceAsync(ServiceCall call, CancellationToken ct)
    {
        if (spaceSessions is null) return null;
        switch (call.Method)
        {
            case "ClientIsReady":
                if (spaceSessions.SolarSystemOf(call.Session) is >= 34_000_000 and <= 34_999_999)
                    await HandleAbyssalClientIsReadyAsync(call.Session, ct);
                return PyNone.Instance;
            case "VoidSpaceEndGateActivation":
                return await ActivateAbyssalEndGateAsync(call, ct);
            case "VoidSpacePlayerJump":
                break;
            default:
                return null;
        }

        var pilot = call.Session.CharacterId ?? throw Error(21);
        var itemId = PositiveAbyssalRpcId(call.Arg(0));
        var type = PositiveAbyssalRpcId(call.Arg(1));
        if (itemId <= 0) throw Error(6);
        if (type is <= 0 or > int.MaxValue) throw Error(2, new PyLong(pilot));
        var encounter = voidSpace.Load((int)type);
        var row = (await sde.ReadAsync("typeLists", [encounter.List], ct)).SingleOrDefault() ?? throw Unavailable();
        var allowed = SdeTypeList.Of(row.Doc);
        try
        {
            var first = await AdmitAsync(null);
            var plan = await PlanVoidSpaceAsync(encounter, first, ct);
            await Task.Delay(TimeSpan.FromSeconds(8), ct);
            await AdmitAsync(plan, first);
            foundations.Events.Wake();
            return PyNone.Instance;
        }
        catch (AbyssalRuleException)
        {
            throw Error(22);
        }

        async Task<List<AbyssalParticipantAdmission>> AdmitAsync(AbyssalRunPlan? plan,
            List<AbyssalParticipantAdmission>? original = null)
        {
            var space = spaceSessions ?? throw Error(21);
            var session = call.Session;
            if (session.DockedLocationId is > 0) throw Error(16, new PyLong(pilot));
            var system = space.SolarSystemOf(session) ?? throw Error(21);
            if (system is >= 34_000_000 and <= 34_999_999) throw Error(30);
            if (abyssalCatalog.AbyssalSystemsById.ContainsKey(system)) throw Error(1, new PyLong(pilot));
            if (system == 30_100_000) throw Error(31);
            await using var connection = await source.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            if (plan is not null)
                await Sql.ScalarAsync(connection, tx, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))",
                    ct, $"abyssal:placement:system:{system}");
            long? fleetId = null;
            long[] roster = [pilot];
            if (encounter.Maximum > 1)
            {
                fleetId = await fleetStore.FleetIdForCharacterAsync(pilot, ct) ?? throw Error(23);
                var members = await fleetStore.LockMembersInTransactionAsync(connection, tx, fleetId.Value, ct);
                var leader = members.SingleOrDefault(m => m.CharacterId == pilot) ?? throw Error(23);
                CheckFleet(encounter.Maximum, members.Count, FleetStore.HasBossJob(leader.Job));
                roster = [.. members.Select(m => m.CharacterId).Order()];
            }

            foreach (var id in roster)
                await abyssalRuntime.AcquireAdmissionLockAsync(connection, tx, id, fleetId, ct);
            var crew = new List<AbyssalParticipantAdmission>();
            foreach (var id in roster)
            {
                if (await abyssalRuntime.FindAdmissionConflictAsync(connection, tx, id, fleetId, itemId, ct) is not null)
                    throw Error(10, new PyLong(id));
                var client = characterSessions.Of(id);
                if (client is null || id == pilot && client != session || !space.IsInPublicSystem(client, system))
                    throw Error(25, new PyLong(id), new PyInt(PickupRange));
                var shipId = space.ShipIdOf(client) ?? throw Error(21);
                var character = await characters.LockAndGetAsync(connection, tx, id, ct);
                var ship = await items.LockAndGetAsync(connection, tx, shipId, ct);
                if (character?.ShipId != shipId || character.SolarSystemId != system || ship is null ||
                    ship.OwnerId != id || ship.LocationId != system || ship.Flag != CharacterShips.InSpaceFlag ||
                    !ship.Singleton || ship.Quantity != 1 || space.ShipTypeIdOf(client) != ship.TypeId)
                    throw Error(21);
                var hull = await itemTypes.GetAsync(ship.TypeId, ct) ?? throw Error(21);
                CheckShip(allowed, ship.TypeId, hull.GroupId, hull.CategoryId, id);
                var pose = await space.GetAbyssalDeploymentPoseAsync(shipId, SimSceneKey.SolarSystem(system), ct);
                if (!pose.Found || pose.ShipId != shipId || pose.Scene != SimSceneKey.SolarSystem(system) ||
                    pose.Deployment is not { } state || pose.Position.Count != 3 || pose.Direction.Count != 3)
                    throw Error(21);
                var who = new PyLong(id);
                if (pose.SessionChanging || space.IsSessionChanging(client)) throw Error(10, who);
                if (pose.SelfDestructPending) throw Error(18, who);
                if (pose.Tethered) throw Error(19, who);
                if (state.Cloaked) throw Error(15, who);
                if (state.UndockInvulnerable || space.IsInvulnerable(client)) throw Error(17, who);
                if (state.Warping) throw Error(14, who);
                if (state.WarpScrambled) throw Error(20, who);
                if (state.CynoActive) throw Error(22);
                if (space.CommandBurstSourceInForceFieldAsync is { } inside && await inside(client, shipId, system, ct))
                    throw Error(13, who);
                if ((await crimewatchRuntime.StateOfAsync(id, ct)).PvpUntilMs > foundations.Scheduler.Now) throw Error(8, who);
                if (await crimewatchStore.SafetyOfAsync(connection, tx, id, ct) == SafetyLevel.Full) throw Error(9, who);
                if (await dungeonReadModel.ReadCurrentDungeonAsync(id, shipId, system,
                    pose.Position[0], pose.Position[1], pose.Position[2], false, ct) is { } dungeon && dungeon is not PyNone)
                    throw Error(12, who);
                if (await abyssalDeploymentEligibility.NearbyBlockerAsync(shipId, state, ct) is { } blocker)
                    throw Error(7, new PyInt(blocker), who);
                var radius = (await sde.ReadAsync("types", [ship.TypeId], ct)).Single().Doc.GetProperty("radius").GetDouble();
                var origin = new AbyssalParticipantOrigin(system, system,
                    new(pose.Position[0], pose.Position[1], pose.Position[2]),
                    new(pose.Direction[0], pose.Direction[1], pose.Direction[2]), radius);
                crew.Add(new(id, shipId, ship.TypeId, "void", fleetId, origin));
            }
            var owner = crew.Single(p => p.CharacterId == pilot);
            foreach (var member in crew)
                if (!InRange(owner.Origin.ShipPosition, member.Origin.ShipPosition))
                    throw Error(25, new PyLong(member.CharacterId), new PyInt(PickupRange));
            var key = await items.LockAndGetAsync(connection, tx, itemId, ct) ?? throw Error(6);
            var keyType = await itemTypes.GetAsync(key.TypeId, ct) ?? throw Error(2, new PyLong(pilot));
            // Expired event keys are eligible only through a matching installed encounter.
            if (key.TypeId != type || keyType.GroupId is not (4743 or 4776)) throw Error(2, new PyLong(pilot));
            if (key.OwnerId != pilot) throw Error(3, new PyLong(pilot));
            if (key.LocationId != owner.ShipId || key.Flag != ItemFlags.Cargo) throw Error(5, new PyInt(key.TypeId));
            if (key.Quantity < 1) throw Error(11);
            if (plan is null) return crew;

            if (original is null || original.Count != crew.Count ||
                !original.Zip(crew).All(pair => (pair.First with { Origin = pair.Second.Origin }) == pair.Second &&
                    pair.First.Origin.SolarSystemId == system))
                throw Error(10, new PyLong(pilot));
            var position = owner.Origin.ShipPosition;
            var direction = owner.Origin.ShipDirection;
            // The public trace uses the single-use entrance presentation. Nobody can join through it.
            const AbyssalGameMode traceMode = AbyssalGameMode.SoloCruiser;
            await abyssalDeploymentEligibility.ValidatePersistedTracesAsync(items, connection, tx,
                new(pilot, owner.ShipId, itemId, traceMode, fleetId, system, position, direction), ct, voidSpace: true);
            var traceId = await items.CreateAsync(connection, tx,
                new NewItem(AbyssalTraceFactory.TraceTypeId, AbyssalTraceFactory.TraceOwnerId, system,
                    CharacterShips.InSpaceFlag, 1, Singleton: true), ct);
            var deadline = foundations.Scheduler.Now + AbyssalContentRuntime.VoidDurationMs;
            var trace = AbyssalTraceFactory.Create(system, traceId, (int)traceMode, key.TypeId, plan.Tier, deadline,
                abyssalTraceRadius, [position.X, position.Y, position.Z], [direction.X, direction.Y, direction.Z]);
            var run = (await AbyssalRunAdmission.EnterVoidSpaceAsync(connection, tx, abyssalRuntime,
                new AbyssalFilamentConsumer(items, itemTypes), key,
                new(traceId, pilot, owner.ShipId, fleetId, traceMode, key.TypeId, system, system, position, deadline, plan), crew, ct)).State;
            await abyssalRoomSpawnReservation.PrepareAsync(connection, tx, run, 1, ct);
            var consumed = new AbyssalFilamentConsumedEvent(run.Data.ContentId, pilot, key,
                key.Quantity == 1 ? key with { LocationId = 6 } : key with { Quantity = key.Quantity - 1 },
                4743, keyType.CategoryId);
            await items.SetCustomInfoAsync(connection, tx, traceId, JsonSerializer.Serialize(
                new AbyssalTracePoseSnapshot(1, trace.Position, trace.Direction) { Trace = trace, Consumption = consumed }, TracePoseJson), ct);
            await foundations.Events.PublishAsync(connection, tx, AbyssalRunAdmission.TracePublishRequestedTopic,
                new AbyssalTracePublishRequestedEvent(trace, consumed), $"abyssal:{traceId}:trace-publish", ct);
            await tx.CommitAsync(ct);
            return crew;
        }
    }
}
