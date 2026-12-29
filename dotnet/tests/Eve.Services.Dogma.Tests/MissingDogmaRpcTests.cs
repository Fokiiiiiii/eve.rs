using Eve.Dogma;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Dogma;
using Eve.Ships;
using Xunit;

namespace Eve.Services.Dogma.Tests;

public sealed class MissingDogmaRpcTests
{
    [Fact]
    public async Task Booster_use_forwards_the_requesting_session_to_the_inventory_authority()
    {
        var session = new ClientSession { CharacterId = 20 };
        session.Set("solarsystemid", new PyInt(30_000_001));
        session.Set("shipid", new PyLong(90_000_001));
        var called = false;
        var rpc = new PilotAugmentationRpc(null!, (actual, character, item, location, station, ship, _) =>
        {
            Assert.Same(session, actual);
            Assert.Equal(20, character);
            Assert.Equal(42, item);
            Assert.Equal(43, location);
            Assert.Null(station);
            Assert.Equal(90_000_001, ship);
            called = true;
            throw new InvalidOperationException();
        }, null!, null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.UseBoosterAsync(session, 20, 42, 43, default));
        Assert.True(called);
    }

    [Fact]
    public async Task GetLayerDamageValuesByItems_returns_an_empty_dict_without_a_bound_context()
    {
        var service = new DogmaIMService(new DogmaStatic([], [], []), null!, () => 0, null!);

        var result = await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "GetLayerDamageValuesByItems",
            Args = [PyValue.PythonSet([new PyLong(1990001455)])],
            Session = new ClientSession { CharacterId = 20 },
        });

        Assert.Empty(Assert.IsType<PyDict>(result).Entries);
    }

    [Fact]
    public async Task GetLayerDamageValuesByItems_returns_an_empty_dict_without_a_snapshot()
    {
        const long stationId = 600;
        var session = new ClientSession { CharacterId = 20 };
        session.Set("stationid", new PyInt(stationId));
        var service = new DogmaIMService(new DogmaStatic([], [], []), null!, () => 0, null!,
            snapshotProvider: (_, _) => ValueTask.FromResult<ShipSnapshot?>(null));
        var bind = Assert.IsType<PyTuple>(await service.MachoBindObject(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = [new PyTuple([new PyLong(stationId), new PyInt(5)]), PyNone.Instance],
            Session = session,
        }));
        var oid = Assert.IsType<string>(BoundObjects.ExtractName(bind.Items[0]));
        var request = MarshalCodec.Decode(MarshalCodec.Encode(PyValue.PythonSet([new PyLong(1990001455)])));

        var result = await service.GetLayerDamageValuesByItems(new ServiceCall
        {
            Method = "GetLayerDamageValuesByItems",
            BoundObjectId = oid,
            Args = [request],
            Session = session,
        });

        Assert.Empty(Assert.IsType<PyDict>(result).Entries);
    }

    [Fact]
    public async Task GetRequiredSkillLevels_returns_sorted_skill_ids_and_highest_duplicate_level()
    {
        const int typeId = 900001;
        var type = new TypeDef(typeId, 1, 1, new Dictionary<int, double>
        {
            [182] = 3300, [277] = 2,
            [183] = 3300, [278] = 5,
            [1285] = 500, [1286] = 3,
        }, []);
        var service = new DogmaIMService(new DogmaStatic([], [], [type]), null!, () => 0, null!);

        var result = await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "GetRequiredSkillLevels",
            Args = [new PyInt(typeId)],
            Session = new ClientSession(),
        });

        var skills = Assert.IsType<PyDict>(result);
        Assert.Equal(2, skills.Entries.Count);
        Assert.Contains(skills.Entries, pair => pair.Key == new PyInt(500) && pair.Value == new PyInt(3));
        Assert.Contains(skills.Entries, pair => pair.Key == new PyInt(3300) && pair.Value == new PyInt(5));
        Assert.True(((IService)service).HasMethod("GetRequiredSkillLevels"));
    }

    [Fact]
    public async Task CreateNewbieShip_uses_the_session_callback_and_returns_none()
    {
        var session = new ClientSession();
        session.Set("charid", new PyInt(20));
        session.Set("stationid", new PyInt(600));
        var callbackCalls = 0;
        var service = new DogmaIMService(new DogmaStatic([], [], []), null!, () => 0, null!,
            createNewbieShip: (actualSession, _) =>
            {
                Assert.Same(session, actualSession);
                Assert.Equal(20, actualSession.CharacterId);
                Assert.Equal(600, actualSession.GetInt("stationid"));
                callbackCalls++;
                return ValueTask.CompletedTask;
            });

        var result = await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "CreateNewbieShip",
            Args = [new PyInt(999), new PyInt(888)],
            Session = session,
        });

        Assert.IsType<PyNone>(result);
        Assert.Equal(1, callbackCalls);
        Assert.True(((IService)service).HasMethod("CreateNewbieShip"));
    }
}
