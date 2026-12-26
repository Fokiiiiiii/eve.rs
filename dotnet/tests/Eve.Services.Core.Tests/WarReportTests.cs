using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Services.Core;
using Xunit;

namespace Eve.Services.Core.Tests;

public sealed class WarReportTests
{
    [Fact]
    public async Task Bound_war_report_uses_the_war_id_and_returns_totals_and_filtered_kill_rows()
    {
        var seen = new List<long>();
        var service = new WarStatisticMgrService(reports: new WarReportCallbacks(
            (id, _) =>
            {
                seen.Add(id);
                return Task.FromResult<WarReportWar?>(new(new PyInt(81), new PyDict([]), 100, 200, []));
            },
            (_, _, _) => Task.FromResult<IReadOnlyList<WarReportLoss>>([new(25, false, 2, 70m), new(25, true, 1, 15m)]),
            (warId, owner, shipClass, _, before, limit, _) =>
            {
                Assert.Equal(81L, warId);
                Assert.Equal(100L, owner);
                Assert.Equal(0, shipClass);
                Assert.Equal(45L, before);
                Assert.Equal(1, limit);
                return Task.FromResult<IReadOnlyList<(long Id, JsonObject Record)>>(
                    [(44L, new JsonObject { ["killTime"] = 100_000_000_000_000_000L })]);
            }));

        ServiceCall Call(string method, PyValue[] args, PyValue? kwargs = null) => new()
        {
            Method = method, Args = args, Session = new ClientSession(),
            BoundObjectParameters = new PyInt(81), Kwargs = kwargs ?? PyNone.Instance,
        };
        var bound = Assert.IsType<PyTuple>(await ((IService)service).CallAsync(Call("MachoBindObject",
            [new PyInt(81), Py.Tuple(new PyStr("GetBaseInfo"), Py.Tuple(), new PyDict([]))])));
        Assert.IsType<PySubStruct>(bound.Items[0]);
        var info = Assert.IsType<PyTuple>(bound.Items[1]);
        Assert.Equal(new PyInt(81), info.Items[0]);
        Assert.Contains(Assert.IsType<PyDict>(info.Items[1]).Entries, pair => pair.Key == new PyLong(100) && pair.Value == new PyInt(2));
        var groups = Assert.IsType<PyDict>(await service.GetKillsByGroup(Call("GetKillsByGroup", [])));
        Assert.Equal(new PyInt(25), Assert.Single(groups.Entries).Key);
        var kills = Assert.IsType<PyList>(await service.GetKills(Call("GetKills", [new PyInt(100), new PyInt(0)],
            Py.Dict(("beforeKillID", new PyLong(45)), ("limit", new PyInt(1))))));
        Assert.IsType<PyObject>(Assert.Single(kills.Items));
        Assert.Equal([81L, 81L, 81L], seen);
    }
}
