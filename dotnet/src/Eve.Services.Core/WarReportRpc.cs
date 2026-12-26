using System.Text.Json.Nodes;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

public sealed record WarReportCallbacks(
    Func<long, CancellationToken, Task<WarReportWar?>> ReadWar,
    Func<long, WarReportWar, CancellationToken, Task<IReadOnlyList<WarReportLoss>>> ReadLosses,
    Func<long, long, int?, WarReportWar, long, int, CancellationToken, Task<IReadOnlyList<(long Id, JsonObject Record)>>> ReadKills);

public sealed record WarReportWar(PyValue War, PyValue Allies, long AttackerId, long DefenderId, long[] DefenderAllyIds);
public sealed record WarReportLoss(int GroupId, bool AttackerLoss, long Count, decimal Isk);

public sealed partial class WarStatisticMgrService
{
    private const int DefaultWarKillBatchSize = 250;

    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        var bound = new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid), new PyLong(CurrentFiletime()))));
        if (call.Arg(1) is not PyTuple { Items.Count: > 0 } nested || JsSemantics.StringValue(nested.Items[0]) is not { } method)
            return Py.Tuple(bound, PyNone.Instance);

        var args = nested.Items.Count > 1 ? nested.Items[1] : PyNone.Instance;
        var result = await ((IService)this).CallAsync(new ServiceCall
        {
            Method = method,
            Args = args switch { PyTuple tuple => tuple.Items, PyList list => list.Items, _ => [] },
            Kwargs = nested.Items.Count > 2 ? nested.Items[2] : PyNone.Instance,
            Session = call.Session,
            CallId = call.CallId,
            BoundObjectId = oid,
            BoundObjectParameters = call.Arg(0),
            Cancellation = call.Cancellation,
        });
        return Py.Tuple(bound, result);
    }

    [Method("GetBaseInfo")]
    public async ValueTask<PyValue> GetBaseInfo(ServiceCall call)
    {
        var id = PositiveInteger(call.BoundObjectParameters);
        if (id == 0 || reports is null || await reports.ReadWar(id, call.Cancellation) is not { } war)
            return PyNone.Instance;

        var losses = await reports.ReadLosses(id, war, call.Cancellation);
        var counts = new List<KeyValuePair<PyValue, PyValue>>();
        var costs = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var side in losses.GroupBy(loss => loss.AttackerLoss))
        {
            var killer = new PyLong(side.Key ? war.DefenderId : war.AttackerId);
            counts.Add(new(killer, Py.Number(side.Sum(loss => loss.Count))));
            costs.Add(new(killer, Py.Number((double)side.Sum(loss => loss.Isk))));
        }
        return Py.Tuple(war.War, new PyDict(counts), new PyDict(costs), war.Allies);
    }

    [Method("GetKillsByGroup")]
    public async ValueTask<PyValue> GetKillsByGroup(ServiceCall call)
    {
        var id = PositiveInteger(call.BoundObjectParameters);
        if (id == 0 || reports is null || await reports.ReadWar(id, call.Cancellation) is not { } war)
            return new PyDict([]);

        var losses = await reports.ReadLosses(id, war, call.Cancellation);
        return new PyDict([.. losses.Where(loss => loss.GroupId > 0).GroupBy(loss => loss.GroupId).Select(group =>
        {
            var attacker = group.Where(loss => loss.AttackerLoss).ToArray();
            var defender = group.Where(loss => !loss.AttackerLoss).ToArray();
            return new KeyValuePair<PyValue, PyValue>(new PyInt(group.Key), Py.Dict(
                ("attackerShipLoss", Py.Number(attacker.Sum(loss => loss.Count))),
                ("attackerIskLoss", Py.Number((double)attacker.Sum(loss => loss.Isk))),
                ("defenderShipLoss", Py.Number(defender.Sum(loss => loss.Count))),
                ("defenderIskLoss", Py.Number((double)defender.Sum(loss => loss.Isk)))));
        })]);
    }

    [Method("GetKills")]
    public async ValueTask<PyValue> GetKills(ServiceCall call)
    {
        var id = PositiveInteger(call.BoundObjectParameters);
        if (id == 0 || reports is null || await reports.ReadWar(id, call.Cancellation) is not { } war)
            return new PyList([]);

        var entity = PositiveInteger(call.Arg(0));
        int? shipClass = call.Arg(1) switch
        {
            PyInt { Value: >= 0 and <= int.MaxValue } value => (int)value.Value,
            PyLong { Value: >= 0 and <= int.MaxValue } value => (int)value.Value,
            _ => null,
        };
        var cursor = PositiveInteger(call.Kwarg("beforeKillID"));
        var requestedSize = PositiveInteger(call.Kwarg("limit"));
        var results = new List<PyValue>();
        // The stock client supplies neither paging argument and consumes the full list.
        while (true)
        {
            var batchSize = requestedSize == 0
                ? DefaultWarKillBatchSize
                : (int)Math.Min(DefaultWarKillBatchSize, requestedSize - results.Count);
            var page = await reports.ReadKills(id, entity, shipClass, war, cursor, batchSize, call.Cancellation);
            foreach (var (killId, record) in page)
            {
                record["killID"] ??= killId;
                results.Add(BuildKillmailPayload(record, CurrentFiletime()));
            }
            if (page.Count < batchSize || requestedSize > 0 && results.Count >= requestedSize)
                return new PyList(results);

            cursor = page[^1].Id;
        }
    }
}
