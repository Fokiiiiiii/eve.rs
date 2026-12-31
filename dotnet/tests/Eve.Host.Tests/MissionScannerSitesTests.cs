using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Content;
using Eve.Data;
using Eve.Dungeons;
using Eve.Events;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space.Waves;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class MissionScannerSitesTests
{
    [Theory]
    [InlineData(4091, 32365, 32367, true, 0)]
    [InlineData(4092, 32366, 32369, false, 0)]
    [InlineData(3684, 30778, 30779, true, 0)]
    [InlineData(2054, 2595, 64880, false, 1)]
    [InlineData(2059, 27059, 27278, true, 2)]
    public void Hacking_mission_contents_resolve_to_rooms_in_the_installed_dungeon(
        int dungeonId, int objectiveTypeId, int containerTypeId, bool relic, int roomIndex)
    {
        var hack = Assert.IsType<CharacterServicesComposition.MissionHack>(
            CharacterServicesComposition.HackingObjective(dungeonId, objectiveTypeId));
        Assert.Equal((containerTypeId, objectiveTypeId, relic, roomIndex),
            (hack.ContainerTypeId, hack.RewardTypeId, hack.Relic, hack.RoomIndex));
        var dungeon = Assert.IsType<DungeonFound>(DungeonCatalog.LoadEmbedded().GetDungeon(dungeonId)).Dungeon;
        var gateRadii = dungeon.Gates.Select(gate => gate.TypeID).OfType<long>().Distinct()
            .ToDictionary(type => type, _ => 1000d);
        var layout = DungeonRoomLayout.Build(dungeon, [0, 0, 0], gateRadii);
        var room = Assert.Single(layout.Rooms, room => room.Index == roomIndex);
        if (roomIndex > 0)
            Assert.Contains(layout.Gates, gate => gate.DestinationRoomKey == room.Key);
    }

    [PgFact]
    public Task Accepted_training_anomaly_is_private_after_reopening_its_stores() =>
        AssertPrivateTrainingSiteAsync(4087, 0, 71);

    [PgFact]
    public Task Accepted_relic_training_signature_is_private_after_reopening_its_stores() =>
        AssertPrivateTrainingSiteAsync(4091, 1, 44);

    [PgFact]
    public Task Accepted_data_training_signature_is_private_after_reopening_its_stores() =>
        AssertPrivateTrainingSiteAsync(4092, 1, 45);

    private static async Task AssertPrivateTrainingSiteAsync(int dungeon, int map, int archetype)
    {
        const int system = 30_000_142;
        const long owner = 90_000_001;
        const long agent = 30_000_001;
        const long missionId = 5001;
        var time = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        double[] origin = [1e9, 2e9, 3e9];
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N");
        var missionSchema = $"mission_scan_{suffix}";
        var contentSchema = $"mission_scan_content_{suffix}";
        var schedulerSchema = $"mission_scan_scheduler_{suffix}";
        var eventSchema = $"mission_scan_event_{suffix}";
        try
        {
            await AgentMissionStore.MigrateAsync(source, missionSchema);
            await ContentRuntime.MigrateAsync(source, contentSchema);
            await DurableScheduler.MigrateAsync(source, schedulerSchema);
            await EventBus.MigrateAsync(source, eventSchema);
            var missions = new AgentMissionStore(source, missionSchema);
            await missions.OfferAsync(owner, agent, new AgentMissionContent(missionId, 0, "Training", "security", false),
                time, "scanner:offer");
            await missions.AcceptAsync(owner, agent, time, "scanner:accept");
            var accepted = Assert.Single(await missions.ReadAcceptedAsync(characterId: owner));
            long instanceId;
            await using (var scheduler = new DurableScheduler(source, time.ToUnixTimeMilliseconds, schema: schedulerSchema))
            {
                var content = new ContentRuntime(source, scheduler, new EventBus(source, scheduler, schema: eventSchema), contentSchema);
                await using var connection = await source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                var definition = new ContentDefinition(DungeonWaveDirector.Kind, "dungeon.scan-training", [new ObjectiveDef("stay", "manual")]);
                var pocket = new DungeonInstanceData(dungeon, system, origin, [], accepted.MissionKey);
                instanceId = (await content.StartSnapshotAsync(connection, transaction, definition, owner, pocket,
                    "training", 60_000, CancellationToken.None)).Id;
                Assert.True(await missions.BindDungeonAsync(connection, transaction, accepted, instanceId, CancellationToken.None));
                await transaction.CommitAsync();
            }

            var clock = time.ToUnixTimeMilliseconds();
            await using var restarted = new DurableScheduler(source, () => clock, schema: schedulerSchema);
            var restartedContent = new ContentRuntime(source, restarted, new EventBus(source, restarted, schema: eventSchema), contentSchema);
            JsonObject? legacyMission = null;
            JsonObject? legacyPocket = null;
            const long legacyId = 5_300_000_000_111;
            var projection = new MissionScannerSites(new AgentMissionStore(source, missionSchema), restartedContent,
                DungeonCatalog.LoadEmbedded(),
                _ => Task.FromResult<IReadOnlyDictionary<long, long>>(new Dictionary<long, long>()), () => clock,
                (_, _) => Task.FromResult(legacyMission), id => id == legacyId ? legacyPocket : null);

            var scanner = new IncursionAnomalyService("scanMgr",
                _ => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
                (_, _) => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
                readPrivateSites: async (character, solarSystem, token) =>
                    MissionScannerSites.TrackerState((int)solarSystem, await projection.ReadAsync((int)solarSystem, character, token)));

            async Task<PyDict> SiteMap(long character, int solarSystem)
            {
                var session = new ClientSession { CharacterId = character };
                session.Set("solarsystemid2", new PyInt(solarSystem));
                var state = Assert.IsType<PyList>(await scanner.CallAsync(new ServiceCall { Session = session, Method = "GetFullState", Args = [] }));
                return Assert.IsType<PyDict>(state.Items[map]);
            }

            // Signal tracker signatures use explicit long keys; anomalies use numeric integer keys.
            PyValue ExpectedSiteKey(long id) => map == 1 ? new PyLong(id) : new PyInt(id);

            var site = Assert.Single(await projection.ReadAsync(system, owner, default));
            Assert.Equal(archetype, site.ArchetypeId);
            Assert.Equal(origin, site.Position);
            var target = Assert.Single((await SiteMap(owner, system)).Entries);
            Assert.Equal(ExpectedSiteKey(instanceId), target.Key);
            var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(target.Value).Args);
            Assert.Equal(new PyInt(1), fields.Entries.Single(field => field.Key.Equals(new PyStr("difficulty"))).Value);
            var code = Assert.IsType<PyStr>(fields.Entries.Single(field => field.Key.Equals(new PyStr("targetID"))).Value);
            Assert.Matches("^[A-Z]{3}-[0-9]{3}$", code.Value);
            Assert.Empty((await SiteMap(owner + 1, system)).Entries);
            Assert.Empty((await SiteMap(owner, system + 1)).Entries);
            clock += 60_000;
            Assert.Empty((await SiteMap(owner, system)).Entries);

            legacyMission = new JsonObject
            {
                ["missionsByAgentID"] = new JsonObject
                {
                    ["30000002"] = new JsonObject { ["runtimeStatus"] = "accepted", ["dungeonInstanceID"] = legacyId },
                },
            };
            legacyPocket = new JsonObject
            {
                ["sourceDungeonID"] = dungeon, ["solarSystemID"] = system, ["lifecycleState"] = "active",
                ["instanceScope"] = "character", ["ownerCharacterID"] = owner,
                ["position"] = new JsonObject { ["x"] = origin[0], ["y"] = origin[1], ["z"] = origin[2] },
            };
            Assert.Equal(ExpectedSiteKey(legacyId), Assert.Single((await SiteMap(owner, system)).Entries).Key);
            Assert.Empty((await SiteMap(owner + 1, system)).Entries);
            legacyPocket["ownership"] = new JsonObject { ["visibilityScope"] = "private", ["missionOwnerCharacterID"] = owner + 1 };
            Assert.Empty((await SiteMap(owner, system)).Entries);
            Assert.Empty((await SiteMap(owner + 1, system)).Entries);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            foreach (var schema in new[] { missionSchema, contentSchema, schedulerSchema, eventSchema })
            {
                await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }
}
