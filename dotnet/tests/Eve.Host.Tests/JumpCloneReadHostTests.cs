using Eve.Characters;
using Eve.Dogma;
using Eve.Host;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Ships;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public void Clone_bay_capacity_uses_the_piloted_ship_attribute_and_truncates_like_the_client()
    {
        const long characterId = 101, shipId = 102;
        const int shipType = 103, capacityAttribute = 979;
        var hull = new TypeDef(shipType, 1, 6, new Dictionary<int, double> { [capacityAttribute] = 6 }, []);
        var statics = new DogmaStatic([], [], [hull]);
        var character = new Character(characterId, 1, "", 0, 1, 1, 1, 1, 1373, 1, null, null,
            600_001, 600_001, 30_000_001, 20_000_001, 10_000_001, shipId, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(shipId, shipType, characterId, 600_001, ItemFlags.Hangar, 1, true, null);
        var world = new DogmaWorld(statics, characterId, shipId);
        world.Add(new DogmaItem(shipId, shipType, characterId, 600_001));
        world.SetValue(shipId, capacityAttribute, 10.5);
        var snapshot = new ShipSnapshot { Character = character, Ship = ship, Fitted = [], Skills = [], World = world };

        Assert.Equal(10, HostJumpCloneSpace.CloneBayOf(snapshot, hull).Capacity);
    }

    [Theory]
    [InlineData(10500, 10000)]
    [InlineData(10501, 10001)]
    [InlineData(100, 0)]
    public void Clone_bay_range_measures_between_both_ship_surfaces(double separation, double expected)
    {
        var first = new WarpCoordinates(1, 0, 0, 0) { Radius = 400 };
        var second = new WarpCoordinates(1, 0, separation, 0) { Radius = 100 };
        Assert.Equal(expected, HostJumpCloneSpace.SurfaceDistance(first, second));
        Assert.Null(HostJumpCloneSpace.SurfaceDistance(first, second with { SolarSystemId = 2 }));
    }

    [Fact]
    public async Task Jump_clone_reads_return_count_and_install_validation_labels_through_host()
    {
        var service = new JumpCloneService(() => FixedNowMs);
        Start(configure: registry => registry.Register(service));

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        await front.ReceiveAsync();
        var kwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
        ]);

        async Task<PyValue> Call(long id, string method)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, id, "jumpCloneSvc", method, new PyTuple([]), kwargs))));
            var reply = Assert.IsType<Send>(await front.ReceiveAsync());
            return Result(MarshalCodec.Decode(reply.Payload))!;
        }

        Assert.Equal(new PyInt(0), await Call(1, "GetNumClonesInPilotsStructure"));
        var expected = new PyList([
            new PyStr("UI/CharacterSheet/CharacterSheetWindow/JumpCloneScroll/JumpNotDockedError"),
        ]);
        Assert.Equal(MarshalCodec.Decode(MarshalCodec.Encode(expected)), await Call(2, "ValidateInstallJumpClone"));
    }
}
