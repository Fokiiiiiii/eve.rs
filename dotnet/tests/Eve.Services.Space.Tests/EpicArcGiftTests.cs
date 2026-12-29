using System.Text.Json;
using Eve.Agents;
using Eve.Content;
using Eve.Data;
using Eve.Dungeons;
using Eve.Events;
using Eve.Host;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Npc;
using Eve.Relations;
using Eve.Scheduler;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Services.Space.Gates;
using Eve.Services.Space.Waves;
using Eve.Ships;
using Npgsql;
using Xunit;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The epic arc "Visions of Greatness" from its first agent to its end, on the production classes: the offer of each step, the items its accept hands over, the
/// crate opened and its frigate assembled and boarded, the site's waves and gates flown in that frigate, the turn-in and the arc's standings. Only the simulation is
/// a fake, and the kills are announced as it would announce them.
/// </summary>
public sealed class EpicArcGiftTests
{
    private static readonly (long Mission, long Agent)[] Arc =
    [
        (17188, 3020233), (17184, 3020235), (17190, 3020235), (17186, 3020237),
        (17187, 3020237), (17183, 3020234), (17189, 3020234), (17185, 3020236),
    ];

    // the kill steps: the crate the agent hands over and the frigate in it
    private static readonly Dictionary<long, (int Crate, int Frigate, long Dungeon)> Sites = new()
    {
        [17183] = (93640, 597, 14097), [17184] = (93641, 603, 14098), [17185] = (93642, 593, 14099), [17186] = (93643, 587, 14100),
    };

    [PgFact]
    public async Task Each_step_of_the_arc_can_be_completed_in_the_ship_its_agent_hands_over()
    {
        await using var arc = await ArcRig.CreateAsync();
        var character = arc.Character.CharacterId;

        foreach (var (missionId, agentId) in Arc)
        {
            var now = DateTimeOffset.UtcNow;
            var agent = arc.Agents[agentId];
            var station = agent.BaseLocationId!.Value;
            var session = await arc.DockedAtAsync(station);

            // talking to this agent ends the talk step that leads here
            await arc.Runtime.OnConversationAsync(character, agentId, together: true);
            var completed = await arc.Missions.ReadCompletedAsync(character);
            Assert.Equal(missionId, EpicArcOffers.Pick(arc.Catalog, agentId, completed, now, await arc.Missions.ReadFailedAsync(character)));

            var mission = arc.Catalog.Mission(missionId)!;
            await arc.Missions.OfferAsync(character, agentId,
                new AgentMissionContent(missionId, mission.NameId, mission.NameEn, "encounter", agent.ImportantMission), now, $"offer:{missionId}");
            var held = (await arc.HeldAsync(station)).Count;
            arc.Notices.Clear();
            await arc.Missions.AcceptAsync(character, agentId, now, $"accept:{missionId}");
            await arc.Missions.AcceptAsync(character, agentId, now, $"accept:{missionId}");

            if (!Sites.TryGetValue(missionId, out var site))
            {
                Assert.Empty(arc.Notices);
                Assert.Equal(held, (await arc.HeldAsync(station)).Count);
                continue;
            }

            var crate = Assert.Single(await arc.HeldAsync(station), item => item.TypeId == site.Crate);
            Assert.Equal((station, ItemFlags.Hangar, 1L), (crate.LocationId, crate.Flag, crate.Quantity));
            Assert.Equal(new ItemChanged(crate, 0, 0, 0), Assert.Single(arc.Notices));

            var frigateId = await arc.OpenAndBoardAsync(session, station, crate.Id, site.Frigate);
            await arc.Rig.Space.UndockAsync(session, null, CancellationToken.None);
            await arc.FlySiteAsync(session, site.Dungeon, agent);

            Assert.True((await arc.Missions.ReadAsync(character, agentId))!.ObjectiveCompleted, $"the objective of {missionId}");
            await arc.Rig.Space.DockAsync(session, station, CancellationToken.None);
            Assert.True((await arc.Runtime.OnMissionTurnInAsync(character, agentId)).HasValue, $"the turn-in of {missionId}");
            Assert.Equal(frigateId, session.GetInt("shipid"));
        }

        // the reward of the arc: the standing of each of the four empires, and the story starts over after its interval
        var done = await arc.Missions.ReadCompletedAsync(character);
        Assert.Equal(Arc.Select(step => step.Mission), done.OrderBy(item => item.CompletedAt).Select(item => item.MissionId));
        foreach (var faction in new long[] { 500001, 500002, 500003, 500004 })
            Assert.True((await arc.StandingAsync(faction)) > 0, $"standing with {faction}");
        Assert.Null(EpicArcOffers.Pick(arc.Catalog, Arc[0].Agent, done, DateTimeOffset.UtcNow, []));
        Assert.Equal(Arc[0].Mission, EpicArcOffers.Pick(arc.Catalog, Arc[0].Agent, done, DateTimeOffset.UtcNow.AddMinutes(129_601), []));
    }

    private sealed class ArcRig : IAsyncDisposable
    {
        private long _sessions = 1;
        private ClientSession? _session;

        public required Rig Rig { get; init; }
        public required Eve.Characters.Created Character { get; init; }
        public required MissionStaticCatalog Catalog { get; init; }
        public required Dictionary<long, AgentMissionAgentData> Agents { get; init; }
        public required AgentMissionStore Missions { get; init; }
        public required RelationStore Relations { get; init; }
        public required string RelationsSchema { get; init; }
        public required DungeonWaveDirector Director { get; init; }
        public required DurableScheduler Scheduler { get; init; }
        public required EventBus Bus { get; init; }
        public required string WavesSchema { get; init; }
        public required SpaceAccelerationGates Gates { get; init; }
        public MissionDungeonRuntime Runtime { get; private set; } = null!;
        public List<ItemChanged> Notices { get; } = [];

        public static async Task<ArcRig> CreateAsync()
        {
            var rig = await Rig.CreateAsync();
            rig.UseShipInventoryService();
            var character = await rig.NewCharacterAsync();
            var source = rig.Source;
            // the gates of a site take the frigates of one empire, and the pilot needs that empire's frigate skill to board one: all four
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                    [.. new[] { 3327, 3328, 3329, 3330, 3331 }.Select(skill => new Eve.Skills.CharacterSkill(skill, 1, 0))]);
                await transaction.CommitAsync();
            }
            var id = Guid.NewGuid().ToString("N")[..10];
            string[] schemas = [$"gift_sch_{id}", $"gift_evt_{id}", $"gift_cnt_{id}", $"gift_spc_{id}", $"gift_agt_{id}", $"gift_rel_{id}"];
            rig.KeepSchemas(schemas);
            await DurableScheduler.MigrateAsync(source, schemas[0]);
            await EventBus.MigrateAsync(source, schemas[1]);
            await ContentRuntime.MigrateAsync(source, schemas[2]);
            await DungeonWaveDirector.MigrateAsync(source, schemas[3]);
            await AgentMissionStore.MigrateAsync(source, schemas[4]);
            await RelationStore.MigrateAsync(source, schemas[5]);

            var sde = new SdeReader(source);
            var catalog = await MissionStaticCatalog.LoadAsync(new SdeReader(source, MissionStaticCatalog.DefaultSchema));
            var agents = AgentCatalog.Build(
                await sde.ReadAsync("npcCharacters"),
                await sde.ReadAsync("agentsInSpace"),
                station => rig.Stations.Get(station) is { } found ? new AgentStationPlace(found.TypeId, found.SolarSystemId) : null,
                system => rig.Systems.Get((int)system) is not null).ToDictionary(agent => agent.AgentId);

            var scheduler = new DurableScheduler(source, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, schemas[0]);
            var bus = new EventBus(source, scheduler, null, schemas[1]);
            var content = new ContentRuntime(source, scheduler, bus, schemas[2]);
            var gateRadius = (await sde.ReadAsync("types", [93650])).Single().Doc.GetProperty("radius").GetDouble();
            var director = new DungeonWaveDirector(source, content, scheduler, bus, DungeonCatalog.LoadEmbedded(), WaveRules.LoadEmbedded(),
                new NpcSelector(NpcAuthority.Load()), new SpaceDungeonNpcs(rig.Space), schemas[3]) { GateRadii = new Dictionary<long, double> { [93650] = gateRadius } };
            var gates = new SpaceAccelerationGates(director.ActivePocketsAsync, rig.Space.SolarSystemOf, director.ClearedRoomKeysAsync,
                async (session, token) =>
                {
                    if (rig.Space.ShipTypeIdOf(session) is not { } typeId) return null;
                    await rig.Statics.EnsureTypesAsync([typeId], token);
                    var row = (await sde.ReadAsync("types", [typeId], cancellationToken: token)).Single();
                    var race = row.Doc.TryGetProperty("raceID", out var value) ? value.GetInt32() : 0;
                    return new ShipClass(rig.Statics.Type(typeId)!.GroupId, race) { TypeId = typeId };
                },
                (session, gateId, point, token) => rig.Space.AccelerationGateTransitAsync(session, gateId, point, token),
                (_, _, _, _) => Task.CompletedTask,
                typeListOf: async (listId, token) => (await sde.ReadAsync("typeLists", [listId], token)).SingleOrDefault() is { } list ? SdeTypeList.Of(list.Doc) : null);

            var arc = new ArcRig
            {
                Rig = rig, Character = character, Catalog = catalog, Agents = agents, Gates = gates, Director = director, Scheduler = scheduler, Bus = bus,
                Missions = new AgentMissionStore(source, schemas[4], scheduler, bus),
                Relations = new RelationStore(source, scheduler, bus, schemas[5]),
                RelationsSchema = schemas[5], WavesSchema = schemas[3],
            };
            arc.Missions.Accepting = new MissionAgentGifts(rig.Items, new ItemTypeCatalog(sde), catalog.Mission, agents.GetValueOrDefault,
                (_, _) => 0, arc.Notices.Add).GrantAsync;
            arc.Runtime = arc.NewRuntime();
            director.MissionKeysStillNeeded = arc.Runtime.MissionKeysStillNeededAsync;
            await director.AttachAsync();
            bus.Subscribe("test.missions", ["content.dungeon.completed"], async (context, token) =>
            {
                using var document = JsonDocument.Parse(context.Event.PayloadJson);
                var root = document.RootElement;
                await arc.Runtime.OnDungeonOutcomeAsync("completed", root.GetProperty("owner").GetInt64(), root.GetProperty("definition").GetString()!,
                    root.GetProperty("instanceId").GetInt64(), token, root.GetProperty("data").GetProperty("missionKey").GetString());
            });
            await content.AttachAsync();
            await bus.PumpAsync();
            return arc;
        }

        private MissionDungeonRuntime NewRuntime()
        {
            var host = new SpaceMissionDungeonHost(
                Rig.Space.IsPilotInSystem,
                async (characterId, system, dungeonId, mission, token) =>
                {
                    var position = await Rig.Space.PositionOfAsync(_session!, _session!.GetInt("shipid")!.Value, token);
                    var start = await Director.StartAsync(characterId, system, [position!.Value.X + 20_000, position.Value.Y, position.Value.Z], dungeonId, token,
                        mission.MissionKey, (connection, transaction, instance, bound) => Missions.BindDungeonAsync(connection, transaction, mission, instance, bound));
                    return start.Started ? null : start.Refusal;
                },
                (_, _, _, _, _, _, _) => throw new InvalidOperationException("the arc pays no ISK"),
                (characterId, agentId, now, reference, standings, consume, _, _, token, _, _, _, _, deliveredMission) =>
                    CharacterServicesComposition.CompleteInTransactionAsync(Rig.Source, Missions, Relations, Rig.Items, characterId, agentId, now, reference,
                        standings, consume, token, deliveredMission: deliveredMission),
                (_, _, _, _, _) => throw new InvalidOperationException("the arc has no objective item"),
                (_, _, _) => Task.FromResult(0L),
                (_, _, _, _, _) => Task.FromResult(0L),
                _ => _session?.GetInt("shipid") ?? 0,
                (_, _, _, _, _, _, _) => throw new InvalidOperationException("the arc has no courier step"),
                (_, _, _, _) => Task.CompletedTask);
            return new MissionDungeonRuntime(Missions, Catalog, host,
                agentId => Agents.TryGetValue(agentId, out var agent) && agent.SolarSystemId is { } system
                    ? new MissionAgentPlace(system, agent.CorporationId, agent.BaseLocationId, agent.Level, agent.AgentTypeId, agent.MissionKind, agent.FactionId)
                    : null,
                () => DateTimeOffset.UtcNow);
        }

        /// <summary>The pilot and its ship at a station, as after flying there: a new session, docked.</summary>
        public async Task<ClientSession> DockedAtAsync(long stationId)
        {
            var shipId = _session?.GetInt("shipid") ?? Character.ShipId;
            var station = Rig.Stations.Get(stationId)!;
            var system = Rig.Systems.Get(station.SolarSystemId)!;
            await using (var connection = await Rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await Rig.Characters.SetShipAsync(connection, transaction, Character.CharacterId, shipId);
                await Rig.Characters.SetStationAsync(connection, transaction, Character.CharacterId, stationId);
                await Rig.Characters.SetLocationAsync(connection, transaction, Character.CharacterId, system.Id, system.ConstellationId, system.RegionId);
                await Rig.Items.MoveAsync(connection, transaction, shipId, stationId, ItemFlags.Hangar);
                await transaction.CommitAsync();
            }
            return _session = await Rig.SessionAsync(Character with { ShipId = shipId }, id: ++_sessions);
        }

        public Task<IReadOnlyList<Item>> HeldAsync(long location) => Rig.Items.InLocationAsync(location, Character.CharacterId);

        public async Task<long> OpenAndBoardAsync(ClientSession session, long station, long crateId, int frigateTypeId)
        {
            var crates = new CrateService(new PersistenceCrateServiceBackend(Rig.Source, Rig.Items, new ItemTypeCatalog(new SdeReader(Rig.Source)), Rig.Skills));
            await crates.CallAsync(new ServiceCall
            {
                Method = "ClaimLootFromCrateStack", Args = [new PyLong(crateId), new PyInt(1)], Session = session, CallId = new PyInt(1),
            });
            Assert.DoesNotContain(await HeldAsync(station), item => item.Id == crateId);
            var packaged = Assert.Single(await HeldAsync(station), item => item.TypeId == frigateTypeId && !item.Singleton);
            await Rig.Statics.EnsureTypesAsync([frigateTypeId]);
            var bound = await Rig.BindShipAsync(session);
            await Rig.ShipCallAsync(session, "AssembleShip", bound, new PyList([new PyLong(packaged.Id)]));
            var frigate = Assert.Single(await HeldAsync(station), item => item.TypeId == frigateTypeId && item.Singleton);
            await Rig.ShipCallAsync(session, "ActivateShip", bound, new PyLong(frigate.Id), new PyLong(session.GetInt("shipid")!.Value));
            Assert.Equal(frigate.Id, session.GetInt("shipid"));
            return frigate.Id;
        }

        /// <summary>Flies the site of the accepted mission: the waves of each room, then the gate to the next one, until the site is done.</summary>
        public async Task FlySiteAsync(ClientSession session, long dungeonId, AgentMissionAgentData agent)
        {
            Assert.Equal(1, await Runtime.SweepAsync());
            var pocket = Assert.Single(await Director.ActivePocketsAsync(), found => found.DungeonId == dungeonId);
            var layout = pocket.Layout!;
            var room = layout.Rooms[0].Key;
            var walked = new HashSet<string>(StringComparer.Ordinal) { room };
            var gateId = 0L;
            await DeliverAsync();
            while (true)
            {
                for (var wave = 0; wave < 10 && !(await Director.ClearedRoomKeysAsync(pocket.InstanceId)).Contains(room); wave++)
                    await KillAsync(session, pocket.InstanceId, (int)agent.SolarSystemId!.Value);
                Assert.Contains(room, await Director.ClearedRoomKeysAsync(pocket.InstanceId));
                // the site is done with its last wave, and its gates go with it: the rooms left behind are empty
                if (!(await Director.ActivePocketsAsync()).Any(found => found.InstanceId == pocket.InstanceId) ||
                    layout.Gates.SingleOrDefault(gate => gate.SourceRoomKey == room && !walked.Contains(gate.DestinationRoomKey)) is not { } next)
                    break;
                gateId = SpaceContainers.AccelerationGateDeployableId(pocket.InstanceId, next.GateIndex);
                Assert.IsType<PyNone>(await Gates.ActivateAsync(session, gateId, CancellationToken.None));
                room = next.DestinationRoomKey;
                walked.Add(room);
            }
            // every room with a wave was reached
            var dungeon = Assert.IsType<DungeonFound>(DungeonCatalog.LoadEmbedded().GetDungeon(dungeonId)).Dungeon;
            Assert.All(dungeon.Waves, wave => Assert.Contains(wave.RoomKey ?? layout.Rooms[0].Key, walked));
            Assert.True(gateId > 0);
            await DeliverAsync();
            Assert.DoesNotContain(await Director.ActivePocketsAsync(), found => found.InstanceId == pocket.InstanceId);
        }

        private async Task KillAsync(ClientSession session, long instanceId, int system)
        {
            var ships = new List<long>();
            await using (var command = Rig.Source.CreateCommand($"SELECT ship_id FROM {WavesSchema}.dungeon_wave_npcs WHERE instance_id = $1"))
            {
                command.Parameters.AddWithValue(instanceId);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) ships.Add(reader.GetInt64(0));
            }
            foreach (var ship in ships)
                await Bus.PublishAsync("npc.killed", new { shipId = ship, solarSystemId = system, characterId = Character.CharacterId, typeId = 0, profile = "test" });
            await DeliverAsync();
        }

        private async Task DeliverAsync()
        {
            for (var round = 0; round < 8; round++)
            {
                var ran = await Scheduler.RunDueAsync();
                var delivered = 0;
                for (var pumped = 1; pumped > 0; delivered += pumped)
                    pumped = (await Bus.PumpAsync()).Delivered;
                if (ran == 0 && delivered == 0) return;
            }
        }

        public async Task<double> StandingAsync(long faction)
        {
            await using var command = Rig.Source.CreateCommand(
                $"SELECT count(*) FROM {RelationsSchema}.relations WHERE kind = '{Eve.Relations.RelationKinds.Standing.Name}' AND (subject = $1 AND object = $2 OR subject = $2 AND object = $1)");
            command.Parameters.AddWithValue(faction);
            command.Parameters.AddWithValue(Character.CharacterId);
            return Convert.ToDouble(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public ValueTask DisposeAsync() => Rig.DisposeAsync();
    }
}
