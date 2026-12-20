using Eve.Characters;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Dogma;
using Eve.Services.Space;
using Eve.Ships;
using Xunit;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Weapon_bank_rpcs_refresh_the_committed_simulation_membership_before_replying()
    {
        const long characterId = 42;
        const long shipId = 9988400002200;
        const long masterId = 9988400002220;
        const long slaveId = 9988400002221;
        const long secondMasterId = 9988400002222;
        const long secondSlaveId = 9988400002223;
        const long freeModuleId = 9988400002224;
        const int systemId = 30000142;
        var store = new RecordingWeaponBankStore();
        var publishedBanks = new List<IReadOnlyDictionary<long, IReadOnlyList<long>>>();
        const int weaponTypeId = 900001;
        const int shipTypeId = 900002;
        var statics = new DogmaStatic([], [],
        [
            new TypeDef(weaponTypeId, 53, 7, new Dictionary<int, double>(), [], "Fixture weapon"),
            new TypeDef(shipTypeId, 25, 6, new Dictionary<int, double>(), [], "Fixture ship"),
        ]);
        var character = new Character(characterId, 1, "Pilot", 0, 1, 1, 1, 1, 1373, 1, null, null,
            0, 600, systemId, 20000002, 10000002, shipId, DateTimeOffset.UnixEpoch, null, null);
        ShipSnapshot Snapshot()
        {
            var ship = new Item(shipId, shipTypeId, characterId, systemId, CharacterShips.InSpaceFlag, 1, true, null);
            var master = new Item(masterId, weaponTypeId, characterId, shipId, 27, 1, true, null);
            var slave = new Item(slaveId, weaponTypeId, characterId, shipId, 28, 1, true, null);
            var secondMaster = new Item(secondMasterId, weaponTypeId, characterId, shipId, 29, 1, true, null);
            var secondSlave = new Item(secondSlaveId, weaponTypeId, characterId, shipId, 30, 1, true, null);
            var freeModule = new Item(freeModuleId, weaponTypeId, characterId, shipId, 31, 1, true, null);
            var world = new DogmaWorld(statics, characterId, shipId);
            world.Add(new DogmaItem(shipId, shipTypeId, characterId, systemId));
            world.Add(new DogmaItem(masterId, weaponTypeId, characterId, shipId, 27, ItemState.Online));
            world.Add(new DogmaItem(slaveId, weaponTypeId, characterId, shipId, 28, ItemState.Online));
            world.Add(new DogmaItem(secondMasterId, weaponTypeId, characterId, shipId, 29, ItemState.Online));
            world.Add(new DogmaItem(secondSlaveId, weaponTypeId, characterId, shipId, 30, ItemState.Online));
            world.Add(new DogmaItem(freeModuleId, weaponTypeId, characterId, shipId, 31, ItemState.Online));
            return new ShipSnapshot
            {
                Character = character, Ship = ship, Fitted = [master, slave, secondMaster, secondSlave, freeModule], Skills = [], World = world,
                WeaponBanks = store.Banks,
            };
        }

        var sentShips = new List<Eve.Space.SimShip>();
        var modules = new RecordingModules
        {
            OnRefresh = _ =>
            {
                publishedBanks.Add(store.Banks);
                sentShips.Add(SimShips.Of(Snapshot(), statics));
            },
        };
        var service = new DogmaIMService(statics, null!, () => FixedNowMs, null!, space: modules, modules: modules,
            snapshotProvider: (_, _) => ValueTask.FromResult<ShipSnapshot?>(Snapshot()), weaponBankStore: store);
        var registry = new ServiceRegistry();
        registry.Register(service);
        var dispatcher = new PacketDispatcher(registry, () => FixedNowMs);
        var open = Open();
        var sink = new WeaponBankPacketSink();
        var session = new ClientSession(sink) { SessionId = (long)open.SessionId, ClientId = (long)open.ClientId, UserId = open.UserId };
        session.Set("charid", new PyInt(characterId));
        session.Set("solarsystemid", new PyInt(systemId));
        session.Set("shipid", new PyLong(shipId));

        async Task<PyValue> Dispatch(PyValue request)
        {
            sink.Packets.Clear();
            Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), session));
            var reply = Assert.Single(sink.Packets, packet => MachoPacket.Decode(packet)?.Type == MachoMessage.CallRsp);
            return Result(MarshalCodec.Decode(MarshalCodec.Encode(reply)))!;
        }

        var bind = await Dispatch(Packets.CallWithKwargs(
            open, 1, "dogmaIM", "MachoBindObject",
            new PyTuple([
                new PyTuple([new PyInt(systemId), new PyInt(5)]),
                new PyTuple([new PyStr("GetRequiredSkillLevels"), new PyTuple([new PyInt(weaponTypeId)]), PyNone.Instance]),
            ]),
            MachoVersion()));
        var bound = Assert.IsType<PyTuple>(bind).Items[0];
        var boundTuple = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(Assert.IsType<PySubStruct>(bound).Value).Decoded);
        var oid = System.Text.Encoding.UTF8.GetString(Assert.IsType<PyBytes>(boundTuple.Items[0]).Value.Span);

        Task<PyValue> Call(uint id, string method, params PyValue[] args) =>
            Dispatch(Packets.BoundCall(open, id, oid, method, new PyTuple(args), MachoVersion()));

        var linked = Assert.IsType<PyDict>(await Call(2, "LinkWeapons", new PyLong(shipId), new PyLong(masterId), new PyLong(slaveId), PyBool.True));
        var bank = Assert.Single(linked.Entries);
        Assert.Equal(new PyLong(masterId), bank.Key);
        Assert.Equal(new PyList([new PyLong(slaveId)]), bank.Value);
        Assert.Equal([masterId, slaveId], Assert.Single(sentShips).Modules.Where(module => module.BankMasterId == masterId).Select(module => module.ItemId));
        Assert.Equal([slaveId], Assert.Single(publishedBanks)[masterId]);
        var allInfo = Assert.IsType<PyObject>(new DogmaInfo(statics).GetAllInfo(Snapshot(), false, true, false, FixedNowMs, docked: false));
        var info = Assert.IsType<PyDict>(allInfo.Args);
        var shipState = Assert.IsType<PyTuple>(info.Entries.Single(entry => entry.Key == new PyStr("shipState")).Value);
        var stateBanks = Assert.IsType<PyDict>(shipState.Items[2]);
        Assert.Equal(linked, stateBanks);
        Assert.Equal(new PyLong(slaveId), await Call(3, "UnlinkModule", new PyLong(shipId), new PyLong(masterId)));
        Assert.Empty(publishedBanks[^1]);
        Assert.Empty(store.Banks);
        Assert.All(sentShips.Last().Modules, module => Assert.Equal(0L, module.BankMasterId));

        _ = await Call(4, "LinkWeapons", new PyLong(shipId), new PyLong(masterId), new PyLong(slaveId), PyBool.True);
        _ = await Call(5, "LinkWeapons", new PyLong(shipId), new PyLong(secondMasterId), new PyLong(secondSlaveId), PyBool.True);
        var merged = Assert.IsType<PyDict>(await Call(6, "MergeModuleGroups", new PyLong(shipId), new PyLong(masterId), new PyLong(secondMasterId)));
        Assert.Equal([masterId], merged.Entries.Select(entry => ((PyLong)entry.Key).Value));
        Assert.Equal(3, Assert.IsType<PyList>(Assert.Single(merged.Entries).Value).Items.Count);
        Assert.Equal(4, sentShips.Last().Modules.Count(module => module.BankMasterId == masterId));

        var peeledMap = Assert.IsType<PyDict>(await Call(7, "PeelAndLink", new PyLong(shipId), new PyLong(freeModuleId), new PyLong(masterId)));
        Assert.Contains(peeledMap.Entries, entry => entry.Key == new PyLong(freeModuleId) && Assert.IsType<PyList>(entry.Value).Items.Single() == new PyLong(slaveId));
        Assert.Equal(new PyLong(slaveId), await Call(8, "UnlinkModule", new PyLong(shipId), new PyLong(freeModuleId)));

        var allLinked = Assert.IsType<PyDict>(await Call(9, "LinkAllWeapons", new PyLong(shipId)));
        Assert.Equal([masterId], allLinked.Entries.Select(entry => ((PyLong)entry.Key).Value));
        Assert.Equal(4, Assert.IsType<PyList>(Assert.Single(allLinked.Entries).Value).Items.Count);
        Assert.Equal([slaveId, secondMasterId, secondSlaveId, freeModuleId], publishedBanks[^1][masterId]);
        Assert.All(sentShips.Last().Modules, module => Assert.Equal(masterId, module.BankMasterId));
        Assert.Empty(Assert.IsType<PyDict>(await Call(10, "UnlinkAllModules", new PyLong(shipId))).Entries);
        Assert.Empty(publishedBanks[^1]);
        Assert.Empty(store.Banks);
        Assert.All(sentShips.Last().Modules, module => Assert.Equal(0L, module.BankMasterId));

        _ = await Call(11, "LinkAllWeapons", new PyLong(shipId));
        Assert.Equal(PyNone.Instance, await Call(12, "DestroyWeaponBank", new PyLong(shipId), new PyLong(masterId)));
        Assert.Empty(store.Banks);
        Assert.Equal(11, sentShips.Count);
        Assert.Equal(11, publishedBanks.Count);
        Assert.Empty(publishedBanks[^1]);
        Assert.All(sentShips.Last().Modules, module => Assert.Equal(0L, module.BankMasterId));
    }

    private sealed class WeaponBankPacketSink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private sealed class RecordingWeaponBankStore : IWeaponBankStore
    {
        public IReadOnlyDictionary<long, IReadOnlyList<long>> Banks { get; private set; } = new Dictionary<long, IReadOnlyList<long>>();

        public Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> WeaponBanksAsync(long shipId, CancellationToken cancellationToken = default) => Task.FromResult(Banks);

        public Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> UpdateWeaponBanksAsync(
            long shipId,
            Func<IReadOnlyDictionary<long, IReadOnlyList<long>>, IReadOnlyDictionary<long, IReadOnlyList<long>>> update,
            CancellationToken cancellationToken = default)
        {
            Banks = update(Banks);
            return Task.FromResult(Banks);
        }
    }
}
