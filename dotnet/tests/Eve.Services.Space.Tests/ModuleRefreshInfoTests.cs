using Eve.Characters;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Dogma;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class ModuleRefreshInfoTests
{
    [Fact]
    public async Task Public_space_entry_uses_destination_weather_before_registering_the_pilot()
    {
        const int pulsarSystem = 31_000_003, otherSystem = 31_000_004, rifter = 587, pulsar = 30844;
        const int shieldCapacity = 263, shieldMultiplier = 146;
        const long pilot = 1, shipId = 2;
        var shield = new EffectDef(3992, "systemShieldHP", EffectDef.System,
            [new Modifier(ModifierFunc.Item, "shipID", Operation.PostMul, shieldCapacity, shieldMultiplier)]);
        var statics = new DogmaStatic([], [shield],
        [
            new TypeDef(rifter, 25, 6, new Dictionary<int, double> { [shieldCapacity] = 450 }, []),
            new TypeDef(pulsar, 920, 2, new Dictionary<int, double> { [shieldMultiplier] = 1.3 }, [shield.Id]),
        ]);
        var world = new DogmaWorld(statics, pilot, shipId);
        world.Add(new DogmaItem(shipId, rifter, pilot, otherSystem));
        var character = new Character(pilot, 1, string.Empty, 0, 1, 1, 1, 1, 1373, 1, null, null,
            0, 0, otherSystem, 0, 0, shipId, DateTimeOffset.UnixEpoch, null, null);
        var snapshot = new ShipSnapshot
        {
            Character = character, Ship = new Item(shipId, rifter, pilot, otherSystem, 0, 1, true, null),
            Fitted = [], Skills = [], World = world,
        };
        var effect = Assert.IsType<EffectDef>(SystemEnvironment.EffectOf(statics, pulsar));
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, statics, null!, null!, () => 0);
        space.SystemEnvironment = system => system == pulsarSystem ? [effect] : [];

        await space.SyncBuffsAsync(world, shipId, CancellationToken.None, enteringPublicSystem: pulsarSystem);
        Assert.Equal(585, SimShips.VitalsOf(snapshot).ShieldCapacity);

        await space.SyncBuffsAsync(world, shipId, CancellationToken.None, enteringPublicSystem: otherSystem);
        Assert.Equal(450, SimShips.VitalsOf(snapshot).ShieldCapacity);
    }

    [Fact]
    public async Task Both_dogma_refreshes_report_the_current_cycle_until_the_simulation_ends_it()
    {
        const int system = 30_000_001, shipType = 601, moduleType = 21857, effectId = 6731;
        const long characterId = 100, shipId = 101, moduleId = 102, targetId = 103;
        const long firstCycle = 134_000_000_000_000_000, secondCycle = firstCycle + 40_000_000;
        var character = new Character(characterId, 1, string.Empty, 0, 1, 1, 1, 1, 1373, 1, null, null,
            600_001, 600_001, system, 20_000_001, 10_000_001, shipId, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(shipId, shipType, characterId, system, 0, 1, true, null);
        var module = new Item(moduleId, moduleType, characterId, shipId, 19, 1, true, null);
        var statics = new DogmaStatic([], [], []);
        var world = new DogmaWorld(statics, characterId, shipId);
        world.Add(ItemDogma.Of(module, characterId, shipId, module.Flag, ItemState.Online));
        var snapshot = new ShipSnapshot { Character = character, Ship = ship, Fitted = [module], Skills = [], World = world };
        var session = new ClientSession { SessionId = 1, CharacterId = characterId };
        session.Set("shipid", InventoryWire.Id(shipId));
        session.Set("solarsystemid", new PyInt(system));
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, statics, null!, null!, () => 0);
        space.EnterPilotForTest(session, characterId, shipId, shipType, system);
        var service = new DogmaIMService(statics, null!, () => 0,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null), space: space, modules: space,
            snapshotProvider: (_, _) => ValueTask.FromResult<ShipSnapshot?>(snapshot));
        var bind = Assert.IsType<PyTuple>(await service.MachoBindObject(new ServiceCall
        {
            Session = session, Method = "MachoBindObject", Args = [Py.Tuple(new PyInt(system), new PyInt(5)), PyNone.Instance],
        }));
        var oid = Assert.IsType<string>(BoundObjects.ExtractName(bind.Items[0]));

        var environment = Py.Tuple(InventoryWire.Id(moduleId), InventoryWire.Id(characterId), InventoryWire.Id(shipId),
            InventoryWire.Id(targetId), PyNone.Instance, Py.Tuple(), new PyInt(effectId), PyNone.Instance);
        void Report(long started, double duration, bool active) =>
            sim.Say(new SimNotify((ulong)session.SessionId, "OnGodmaShipEffect", "clientID",
                MarshalCodec.Encode(Py.Tuple(InventoryWire.Id(moduleId), new PyInt(effectId), new PyLong(started),
                    new PyInt(active ? 1 : 0), new PyInt(active ? 1 : 0), environment, new PyLong(started),
                    new PyReal(duration), new PyInt(5), PyNone.Instance))));

        static PyValue Field(PyValue row, string name) => Assert.IsType<PyDict>(Assert.IsType<PyObject>(row).Args)
            .Entries.Single(entry => Assert.IsType<PyStr>(entry.Key).Value == name).Value;
        async Task CheckRefreshesAsync(long? started, double duration)
        {
            var itemInfo = await service.ItemGetInfo(new ServiceCall
            {
                Session = session, Method = "ItemGetInfo", BoundObjectId = oid, Args = [InventoryWire.Id(moduleId)],
            });
            var allInfo = await service.GetAllInfo(new ServiceCall
            {
                Session = session, Method = "GetAllInfo", BoundObjectId = oid, Args = [PyBool.False, PyBool.True, PyBool.False],
            });
            var shipInfo = Assert.IsType<PyDict>(Field(allInfo, "shipInfo"));
            var moduleInfo = shipInfo.Entries.Single(entry => Equals(entry.Key, InventoryWire.Id(moduleId))).Value;
            foreach (var info in new[] { itemInfo, moduleInfo })
            {
                var effects = Assert.IsType<PyDict>(Field(info, "activeEffects")).Entries;
                Assert.Contains(effects, entry => Equals(entry.Key, new PyInt(BuiltInEffects.Online)));
                if (started is { } time)
                {
                    var cycle = Assert.IsType<PyTuple>(effects.Single(entry => Equals(entry.Key, new PyInt(effectId))).Value);
                    Assert.Equal(10, cycle.Items.Count);
                    Assert.Equal(environment.Items.Take(7), cycle.Items.Take(7));
                    Assert.Equal(new PyLong(time), cycle.Items[7]);
                    Assert.Equal(new PyReal(duration), cycle.Items[8]);
                    Assert.Equal(new PyInt(5), cycle.Items[9]);
                }
                else
                {
                    Assert.Single(effects);
                }
            }
        }

        Report(firstCycle, 4000, true);
        await CheckRefreshesAsync(firstCycle, 4000);
        Report(secondCycle, 3800.5, true);
        await CheckRefreshesAsync(secondCycle, 3800.5);
        Report(secondCycle, 3800.5, false);
        await CheckRefreshesAsync(null, 0);
    }
}
