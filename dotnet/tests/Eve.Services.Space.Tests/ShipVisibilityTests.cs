using Eve.Marshal;
using Eve.Services;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class ShipVisibilityTests
{
    [Theory]
    [InlineData("AddBalls2")]
    [InlineData("SetState")]
    public void A_pilot_gets_ship_visibility_before_the_ballpark_update(string action)
    {
        const int system = 30_000_001;
        const long visibleShip = 200;
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var notified = false;
        var primed = new List<long>();
        var sink = new Sink(_ =>
        {
            Assert.Equal([visibleShip], primed);
            notified = true;
        });
        var viewer = new ClientSession(sink) { SessionId = 1, CharacterId = 10 };
        space.EnterPilotForTest(viewer, 10, 100, 587, system);
        space.BeforeShipsVisible = (recipient, shipId) =>
        {
            Assert.Same(viewer, recipient);
            Assert.False(notified);
            primed.Add(shipId);
        };

        PyDict Ship(long id, int category) => Py.Dict(("itemID", new PyLong(id)), ("categoryID", new PyInt(category)));
        var ship = Ship(visibleShip, 6);
        var wreck = Ship(300, 2);
        var argument = action == "SetState"
            ? Py.KeyVal(("slims", new PyList([new PyObject(new PyStr("foo.SlimItem"), ship), new PyObject(new PyStr("foo.SlimItem"), wreck)])))
            : Py.Tuple(new PyBytes(ReadOnlyMemory<byte>.Empty), new PyList([Py.Tuple(ship, PyNone.Instance), Py.Tuple(wreck, PyNone.Instance)]));
        var actions = new PyList([Py.Tuple(new PyInt(1), Py.Tuple(new PyStr(action), Py.Tuple(argument)))]);
        sim.Deliver(new SimNotify(1, "DoDestinyUpdate", "clientID", MarshalCodec.Encode(Py.Tuple(actions, PyBool.False))));

        Assert.True(notified);
    }
}
