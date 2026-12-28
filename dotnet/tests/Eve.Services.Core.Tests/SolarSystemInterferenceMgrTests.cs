using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core.Tests;

public sealed class SolarSystemInterferenceMgrTests
{
    [Fact]
    public async Task Local_interference_reports_decayed_live_state_in_client_units()
    {
        const int systemId = 30_000_142;
        const long now = 1_700_000_000_000;
        var saved = new SolarSystemInterferenceReading(80, now - 9_000_000, 100, 90_000);
        var rows = new Dictionary<int, SolarSystemInterferenceReading> { [systemId] = saved };
        var service = new SolarSystemInterferenceMgrService(
            (requestedSystem, _) =>
            {
                Assert.Equal(systemId, requestedSystem);
                return ValueTask.FromResult<IReadOnlyDictionary<int, SolarSystemInterferenceReading>>(rows);
            }, () => now);
        var session = new ClientSession();
        session.Set("solarsystemid2", new PyInt(systemId));
        var call = new ServiceCall { Method = "GetLocalInterferenceState", Args = [], Session = session };

        async Task<IReadOnlyList<PyValue>> ReadFields()
        {
            var state = Assert.IsType<PyObjectEx>(await service.GetLocalInterferenceState(call));
            var header = Assert.IsType<PyTuple>(state.Header);
            Assert.Equal(
                new PyToken("solarsysteminterference.solarsystemInterferenceState.SolarsystemInterferenceState"),
                header.Items[0]);
            return Assert.IsType<PyTuple>(header.Items[1]).Items;
        }

        Assert.Equal<PyValue>(
            [new PyInt(7000), Py.FileTimeLong(Py.FileTimeFromUnixMs(now)), new PyInt(2800),
                new PyReal(25_200), new PyReal(10_000), new PyInt(0)],
            await ReadFields());
        Assert.Equal(80, rows[systemId].Level);

        rows.Clear();
        Assert.Equal<PyValue>(
            [new PyInt(0), Py.FileTimeLong(Py.FileTimeFromUnixMs(now)), new PyInt(2800),
                new PyReal(25_200), new PyReal(10_000), new PyInt(0)],
            await ReadFields());
    }
}
