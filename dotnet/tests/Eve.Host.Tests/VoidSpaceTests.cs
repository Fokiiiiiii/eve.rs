using System.Text.Json;
using Eve.Content;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Xunit;

namespace Eve.Host.Tests;

public sealed class VoidSpaceTests
{
    [PgFact]
    public async Task Jump_consumes_once_and_a_single_room_survives_disconnect_death_expiry_and_restart()
    {
        await using var rig = await AbyssalRunAdmissionTests.AdmissionRig.Create();
        var runtime = new AbyssalContentRuntime(rig.Content, rig.Bus, rig.Scheduler);
        var store = new PgItemStore(rig.Source, rig.ItemSchema);
        var consumer = new AbyssalFilamentConsumer(store, new ItemTypeCatalog(new SdeReader(rig.Source)));
        await rig.Ready();
        var origin = new AbyssalParticipantOrigin(30000142, 30000142, new(20, 4, 5), new(0, 0, 1), 20);
        var pilot = new AbyssalParticipantAdmission(43, 301, 603, "void", null, origin);
        var room = new AbyssalRoomPlan(1, [new(904, 1)], [], [], "sample")
        {
            NebulaGraphicId = 901,
            EnvironmentObjects =
            [
                new("exit", 901, new(30, 0, 0), new(0, 0, 0), "gate", "test"),
                new("leader", 904, new(10, 0, 0), new(0, 0, 0), "npc", "test"),
            ],
        };
        var plan = new AbyssalRunPlan(1, "test", 901, 1, [room])
        {
            SpaceLocationId = 34_000_001, VoidSpace = new(123, 321, "leader", [603]),
        };
        await using var c = await rig.Source.OpenConnectionAsync();
        foreach (var ending in new[] { "exit", "death", "restart", "expiry" })
        {
            await using var tx = await c.BeginTransactionAsync();
            var key = await store.CreateAsync(c, tx, new NewItem(777, pilot.CharacterId, pilot.ShipId, ItemFlags.Cargo, 2, false));
            var request = new AbyssalStartRequest(key + 10000, pilot.CharacterId, pilot.ShipId, null, AbyssalGameMode.SoloCruiser,
                777, origin.SolarSystemId, origin.LocationId, origin.ShipPosition, rig.Now + 60000, plan);
            var stack = (await store.LockAndGetAsync(c, tx, key))!;
            var entered = await AbyssalRunAdmission.EnterVoidSpaceAsync(c, tx, runtime, consumer, stack, request, [pilot], default);
            var id = entered.State.InstanceId;
            Assert.Equal(rig.Now + 1_800_000, entered.State.Data.RunExpiresAtMs);
            await runtime.PrepareRoomSpawnAsync(c, tx, new(id, 1,
                [new(61, 901, AbyssalEntityRole.Gate, new(30, 0, 0)) { PlanKey = "exit" },
                 new(62, 904, AbyssalEntityRole.Npc, new(10, 0, 0)) { PlanKey = "leader" }]));
            await tx.CommitAsync();

            await using var next = await c.BeginTransactionAsync();
            var retry = await AbyssalRunAdmission.EnterVoidSpaceAsync(c, next, runtime, consumer,
                (await store.LockAndGetAsync(c, next, key))!, request, [pilot], default);
            Assert.Equal(AbyssalOperationStatus.AlreadyApplied, retry.Status);
            Assert.Equal(1, (await store.LockAndGetAsync(c, next, key))!.Quantity);
            var attempt = new AbyssalEndGateActivationRequest(id, 1, 61, pilot.CharacterId);
            var locked = await Assert.ThrowsAsync<AbyssalRuleException>(() => runtime.EndGateActivationAsync(c, next, attempt));
            Assert.Equal(AbyssalRuleCode.GateLocked, locked.Code);
            await runtime.DisconnectAsync(c, next, id, pilot.CharacterId);
            var replay = await runtime.ReconnectAsync(c, next, pilot.CharacterId, pilot.ShipId);
            Assert.Equal(entered.State.Data.RunExpiresAtMs, replay.State.Data.RunExpiresAtMs);
            if (ending == "expiry")
            {
                rig.Now = replay.State.Data.RunExpiresAtMs!.Value;
                var expired = await runtime.RecoverAfterServerRestartAsync(c, next, id);
                Assert.Equal("expired", expired.State.ContentState);
                Assert.Equal(AbyssalDeathSettlementCause.RunExpired, expired.State.Data.Participants.Single().DeathSettlementCause);
            }
            else if (ending == "death")
            {
                var death = await runtime.ParticipantDestroyedAsync(c, next, new(id, pilot.CharacterId, pilot.ShipId, "ship-destroyed"));
                Assert.Equal(AbyssalDeathSettlementCause.ShipDestroyed, death.State.Data.Participants.Single().DeathSettlementCause);
                Assert.Equal("failed", death.State.ContentState);
            }
            else
            {
                if (ending == "exit")
                {
                    await runtime.NpcDestroyedAsync(c, next, new(id, 1, 62));
                    var exit = await runtime.EndGateActivationAsync(c, next, attempt);
                    Assert.Equal(AbyssalExitMode.FinalGate, exit.State.Data.ExitMode);
                }
                else
                {
                    var recovered = await runtime.RecoverAfterServerRestartAsync(c, next, id);
                    Assert.Equal(AbyssalExitMode.ServerRestart, recovered.State.Data.ExitMode);
                }
                var returned = await runtime.RecordOriginReturnAsync(c, next, new(id, pilot.CharacterId));
                Assert.Equal(origin, returned.State.Data.Participants.Single().Origin);
                Assert.Equal(ending == "exit" ? "completed" : "abandoned", returned.State.ContentState);
            }
            await next.CommitAsync();
        }
    }

    [Fact]
    public void Room_is_relative_to_entry_and_only_the_command_ship_locks_the_conduit()
    {
        var source = JsonSerializer.SerializeToElement(new
        {
            entryObjectID = 17,
            rooms = new Dictionary<int, object>
            {
                [71] = new
                {
                    objects = new[]
                    {
                        new { objectID = 17, typeID = 101, position = new { x = 20, y = 3, z = 6 } },
                        new { objectID = 18, typeID = VoidSpaceCatalog.ExitGate, position = new { x = 30, y = 4, z = 2 } },
                        new { objectID = 19, typeID = 103, position = new { x = 5, y = 3, z = 5 } },
                        new { objectID = 20, typeID = 104, position = new { x = 8, y = 4, z = 1 } },
                    }.ToDictionary(row => row.objectID)
                }
            }
        });
        var catalog = new VoidSpaceCatalog(JsonSerializer.SerializeToElement(new
        {
            encounters = new Dictionary<int, object>
            {
                [42] = new { dungeonIDs = new[] { 81 }, numberOfPlayers = 2, nebulaGraphicIDs = new[] { 710 }, validShipTypeListID = 37 }
            },
            dungeons = new Dictionary<int, JsonElement> { [81] = source }
        }));
        var encounter = catalog.Load(42);
        Assert.Equal((81, 2, 710, 37), (encounter.Dungeon, encounter.Maximum, encounter.Nebula, encounter.List));
        var unknown = Assert.Throws<InvalidOperationException>(() => catalog.Load(43));
        Assert.Equal("The Void Space encounter data is missing.", unknown.Message);
        var missing = Assert.Throws<InvalidOperationException>(() => new VoidSpaceCatalog(default).Load(42));
        Assert.Equal("The Void Space encounter data is missing.", missing.Message);
        var room = encounter.Room;
        Assert.Equal(71, room.Id);
        Assert.Equal(new AbyssalPosition(10, 1, -4), room.Objects.Single(o => o.TypeId == VoidSpaceCatalog.ExitGate).Offset);
        Assert.DoesNotContain(room.Objects, o => o.TypeId == 101);
        Assert.Throws<InvalidDataException>(() => VoidSpaceCatalog.ReadRoom(JsonSerializer.SerializeToElement(new { entryObjectID = 17 })));

        AbyssalSpaceEntity[] entities =
        [
            new(1, 103, AbyssalEntityRole.Npc, new(0, 0, 1)) { PlanKey = "19" },
            new(2, 104, AbyssalEntityRole.Npc, new(1, 0, 0)) { PlanKey = "20" },
        ];
        Assert.False(AbyssalContentRuntime.RoomCleared("19", entities, [2]));
        Assert.True(AbyssalContentRuntime.RoomCleared("19", entities, [1]));
        Assert.False(AbyssalContentRuntime.RoomCleared("missing", entities, [1, 2]));
        Assert.False(AbyssalContentRuntime.RoomCleared(null, entities, [1]));
        Assert.True(AbyssalContentRuntime.RoomCleared(null, [], []));
    }

    [Fact]
    public void Admission_checks_ship_exclusions_fleet_roles_and_pickup_range()
    {
        var list = SdeTypeList.Of(JsonSerializer.SerializeToElement(new { includedGroupIDs = new[] { 33 }, excludedTypeIDs = new[] { 5 } }));
        Assert.True(list.Names(4, 33, 6));
        Assert.False(list.Names(5, 33, 6));
        VoidSpaceCatalog.CheckFleet(2, 2, true);
        VoidSpaceCatalog.CheckFleet(1, 1, false);
        var full = Assert.Throws<MachoWrappedException>(() => VoidSpaceCatalog.CheckFleet(2, 3, true));
        Assert.Equal("VoidSpaceJumpError", full.Error.UserErrorMessage);
        Assert.Throws<MachoWrappedException>(() => VoidSpaceCatalog.CheckFleet(2, 2, false));
        Assert.True(VoidSpaceCatalog.InRange(new(0, 0, 0), new(0, 6000, 0)));
        Assert.False(VoidSpaceCatalog.InRange(new(0, 0, 0), new(1, 6000, 0)));
        Assert.Throws<MachoWrappedException>(() => VoidSpaceCatalog.CheckShip(list, 5, 33, 6, 42));
        VoidSpaceCatalog.CheckShip(list, 4, 33, 6, 42);
    }
}
