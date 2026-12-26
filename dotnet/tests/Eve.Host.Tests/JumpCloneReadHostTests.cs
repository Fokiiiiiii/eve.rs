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
    public void Clone_bay_requires_an_online_module_and_uses_the_live_hull_capacity()
    {
        const long characterId = 101, shipId = 102;
        const int shipType = 103, capacityAttribute = 979, vatType = 23735;
        const long bayId = 104;
        var hull = new TypeDef(shipType, 1, 6, new Dictionary<int, double> { [capacityAttribute] = 6, [982] = 1 }, []);
        var vat = new TypeDef(vatType, 1, 7, new Dictionary<int, double>(), []);
        var statics = new DogmaStatic([], [], [hull, vat]);
        var character = new Character(characterId, 1, "", 0, 1, 1, 1, 1, 1373, 1, null, null,
            600_001, 600_001, 30_000_001, 20_000_001, 10_000_001, shipId, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(shipId, shipType, characterId, 600_001, ItemFlags.Hangar, 1, true, null);
        var world = new DogmaWorld(statics, characterId, shipId);
        world.Add(new DogmaItem(shipId, shipType, characterId, 600_001));
        world.SetValue(shipId, capacityAttribute, 10.5);
        var bay = new Item(bayId, vatType, characterId, shipId, ItemFlags.HiSlot0, 1, true, null);
        world.Add(new DogmaItem(bayId, vatType, characterId, shipId));
        world.SetState(bayId, ItemState.Offline);
        var snapshot = new ShipSnapshot { Character = character, Ship = ship, Fitted = [bay], Skills = [], World = world };

        Assert.False(HostJumpCloneSpace.CloneBayOf(snapshot, hull).HasCloneVatBay);
        world.SetState(bayId, ItemState.Online);
        var online = HostJumpCloneSpace.CloneBayOf(snapshot, hull);
        Assert.True(online.HasCloneVatBay);
        Assert.Equal(10, online.Capacity);
    }

    [Fact]
    public async Task Clone_installation_cancels_through_the_host_when_the_bay_goes_offline()
    {
        var space = new CloneInstallSpace();
        var next = 0;
        Start(configure: registry => registry.Register(new JumpCloneService(() => FixedNowMs,
            spaceLink: new JumpCloneSpaceLink { Space = space })), sessionOpened: session =>
        {
            if (next++ == 0)
            {
                session.CharacterId = 900001;
                space.Captain = session;
            }
            else
            {
                session.CharacterId = 900002;
                space.Passenger = session;
            }
            session.Set("fleetid", new PyLong(20001));
        });

        var captain = await Handshaken(await ConnectAsync());
        var captainOpen = Open();
        await captain.SendAsync(captainOpen);
        _ = await captain.ReceiveAsync();
        var passenger = await Handshaken(await ConnectAsync());
        var passengerOpen = Open();
        await passenger.SendAsync(passengerOpen);
        _ = await passenger.ReceiveAsync();

        await captain.SendAsync(new Packet(captainOpen.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            captainOpen, 1, "jumpCloneSvc", "OfferShipCloneInstallation", new PyTuple([new PyLong(900002)]), MachoVersion()))));
        Assert.Same(PyNone.Instance, Result(MarshalCodec.Decode(Assert.IsType<Send>(await captain.ReceiveAsync()).Payload)));
        Assert.Equal("OnShipJumpCloneInstallationOffered", Envelope(Assert.IsType<Send>(await passenger.ReceiveAsync())).Dest.BroadcastId);
        space.BayOnline = false;

        await passenger.SendAsync(new Packet(passengerOpen.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            passengerOpen, 2, "jumpCloneSvc", "AcceptShipCloneInstallation", new PyTuple([]), MachoVersion()))));
        var refusal = Assert.IsType<Send>(await passenger.ReceiveAsync());
        Assert.Equal(MachoMessage.ErrorResponse, Envelope(refusal).Type);
        Assert.Contains("InviteClone1", System.Text.Encoding.ASCII.GetString(refusal.Payload.Span));
        Assert.Equal("OnShipJumpCloneInstallationCanceled", Envelope(Assert.IsType<Send>(await captain.ReceiveAsync())).Dest.BroadcastId);
    }

    private sealed class CloneInstallSpace : IJumpCloneSpace
    {
        public ClientSession? Captain { get; set; }
        public ClientSession? Passenger { get; set; }
        public bool BayOnline { get; set; } = true;

        public ValueTask<ShipCloneBay?> ActiveShipAsync(ClientSession session, CancellationToken token) =>
            ValueTask.FromResult<ShipCloneBay?>(ReferenceEquals(session, Captain)
                ? new ShipCloneBay(920001, true, BayOnline, 10, 10000)
                : new ShipCloneBay(920002, false, false, 0, 0));

        public ValueTask<double?> DistanceAsync(ClientSession first, long firstShipId, ClientSession second, long secondShipId,
            CancellationToken token) => ValueTask.FromResult<double?>(100);

        public ClientSession? SessionOf(long characterId) => characterId == Captain?.CharacterId ? Captain : Passenger;

        public ClientSession? PilotOf(long shipId) => shipId == 920001 ? Captain : Passenger;

        public ValueTask<StructureCloneBay?> StructureBayAsync(long characterId, long structureId, CancellationToken token) =>
            ValueTask.FromResult<StructureCloneBay?>(null);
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
