using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Corporations;
using Eve.ReadSide;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Standing_history_and_composition_keep_client_wire_shapes_through_host_dispatch()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Timeout=1");
        var service = new StandingMgrService(new Eve.ReadSide.ReadSide(source), null!, () => FixedNowMs);
        Start(configure: registry => registry.Register(service));
        var (front, open) = await OpenFrontAsync();

        var transactions = Assert.IsType<PyList>(await HostRpcAsync(
            front, open, 1, "standingMgr", "GetStandingTransactions", new PyLong(500001), new PyLong(900001)));
        Assert.Empty(transactions.Items);

        var cached = Assert.IsType<PyObject>(await HostRpcAsync(
            front, open, 2, "standingMgr", "GetStandingCompositions", new PyLong(500001), new PyLong(980001)));
        Assert.Equal("carbon.common.script.net.objectCaching.CachedMethodCallResult", WireText(cached.Name));
        var payload = Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(cached.Args).Items[1]).Decoded!;
        var rowset = Assert.IsType<PyObjectEx>(payload);
        Assert.Equal(ObjectExKind.Ex2, rowset.Kind);
        Assert.Empty(rowset.List);
        Assert.Empty(rowset.Dict);
        var objectHeader = Assert.IsType<PyTuple>(rowset.Header);
        var classHeader = Assert.IsType<PyTuple>(objectHeader.Items[0]);
        Assert.Equal(new PyToken("carbon.common.script.sys.crowset.CRowset"), Assert.Single(classHeader.Items));
        var objectAttributes = Assert.IsType<PyDict>(objectHeader.Items[1]);
        var descriptorColumns = Assert.IsType<PyObjectEx>(objectAttributes.Entries.Single(entry =>
            WireText(entry.Key) == "header").Value);
        var fields = Descriptor.DescriptorColumns(descriptorColumns)!;
        Assert.Equal(["standing", "ownerID"], fields.Select(field =>
            WireText(Assert.IsType<PyTuple>(field).Items[0])).ToArray());
        Assert.Equal([5L, 3L], fields.Select(field =>
            WireInteger(Assert.IsType<PyTuple>(field).Items[1])).ToArray());
    }

    [Fact]
    public async Task Standing_history_uses_the_stored_delta_over_the_event_coefficient()
    {
        const long fromId = 500001;
        const long characterId = 900001;
        var service = new StandingMgrService(new TestReadSide(characterId), null!, () => FixedNowMs);
        var history = Assert.IsType<PyList>(await service.GetStandingTransactions(new ServiceCall
        {
            Method = "GetStandingTransactions",
            Args = [new PyInt(fromId), new PyInt(characterId)],
            Session = new ClientSession { CharacterId = characterId },
        }));
        Assert.Equal(0.005, Assert.IsType<PyReal>(WireField(Assert.Single(history.Items), "modification")).Value, 10);
    }

    [Fact]
    public async Task Standing_rowsets_and_history_use_client_consumed_wire_shapes_through_host_dispatch()
    {
        const long fromId = 500001;
        const long characterId = 900001;
        var reads = new TestReadSide(characterId);
        var service = new StandingMgrService(reads, null!, () => FixedNowMs);
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("charid", new PyLong(characterId));
            });
        var (front, open) = await OpenFrontAsync();

        var npc = Assert.IsType<PyObject>(await HostRpcAsync(front, open, 1, "standingMgr", "GetNPCNPCStandings"));
        Assert.Equal("eve.common.script.sys.rowset.Rowset", WireText(npc.Name));
        Assert.Equal(["fromID", "toID", "standing"], Header(npc));
        var npcLine = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyList>(WireField(npc, "lines")).Items));
        Assert.Equal([new PyInt(fromId), new PyInt(characterId), new PyReal(-2.5)], npcLine.Items);

        var character = Assert.IsType<PyObject>(await HostRpcAsync(front, open, 2, "standingMgr", "GetCharStandings"));
        Assert.Equal("eve.common.script.sys.rowset.Rowset", WireText(character.Name));
        Assert.Equal(["fromID", "standing"], Header(character));
        var characterLine = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyList>(WireField(character, "lines")).Items));
        Assert.Equal([new PyInt(fromId), new PyReal(2.5)], characterLine.Items);

        var transactions = Assert.IsType<PyList>(await HostRpcAsync(front, open, 3, "standingMgr",
            "GetStandingTransactions", new PyInt(fromId), new PyLong(characterId)));
        var transaction = Assert.Single(transactions.Items);
        Assert.Equal(new PyInt(12), WireField(transaction, "eventTypeID"));
        Assert.Equal(new PyLong(Eve.Services.Py.FileTimeFromUnixMs(FixedNowMs)), WireField(transaction, "eventDateTime"));
        Assert.Equal(0.005, Assert.IsType<PyReal>(WireField(transaction, "modification")).Value, 10);
        Assert.Equal(new PyInt(fromId), WireField(transaction, "fromID"));
        Assert.Equal(new PyInt(characterId), WireField(transaction, "toID"));
        Assert.Equal("Standing adjusted", Assert.IsType<PyWString>(WireField(transaction, "msg")).Value);
        Assert.Same(PyNone.Instance, WireField(transaction, "int_1"));

        var invalid = Assert.IsType<PyList>(await HostRpcAsync(front, open, 4, "standingMgr",
            "GetStandingTransactions", PyNone.Instance, new PyLong(characterId)));
        Assert.Empty(invalid.Items);

        var noComposition = Assert.IsType<PyObject>(await HostRpcAsync(front, open, 5, "standingMgr",
            "GetStandingCompositions", PyNone.Instance, new PyLong(980001)));
        Assert.Equal("carbon.common.script.net.objectCaching.CachedMethodCallResult", WireText(noComposition.Name));
        var noCompositionPayload = Assert.IsType<PySubStream>(
            Assert.IsType<PyTuple>(noComposition.Args).Items[1]).Decoded!;
        var noCompositionRowset = Assert.IsType<PyObjectEx>(noCompositionPayload);
        Assert.Equal(ObjectExKind.Ex2, noCompositionRowset.Kind);
        Assert.Empty(noCompositionRowset.List);
        Assert.Empty(noCompositionRowset.Dict);
    }

    [Fact]
    public async Task Standing_corporation_rows_use_the_host_route_and_ignore_macho_version_keyword()
    {
        const long characterId = 900001;
        const long corporationId = 980001;
        var reads = new TestReadSide(characterId);
        var service = new StandingMgrService(reads, null!, () => FixedNowMs);
        Start(
            configure: registry =>
            {
                registry.Register(service);
                registry.RegisterAlias("standing2", "standingMgr");
            },
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("charid", new PyLong(characterId));
                session.Set("corpid", new PyLong(corporationId));
            });
        var (front, open) = await OpenFrontAsync();
        var kwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
        ]);

        await front.SendAsync(new Packet(open.SessionId,
            MarshalCodec.Encode(Packets.CallWithKwargs(
                open, 1, "standingMgr", "GetCorpStandings", new PyTuple([]), kwargs))));
        var raw = MarshalCodec.Decode(Assert.IsType<Send>(await front.ReceiveAsync()).Payload);
        var corporation = Assert.IsType<PyObject>(Result(raw));

        Assert.Equal("eve.common.script.sys.rowset.Rowset", WireText(corporation.Name));
        Assert.Equal(["fromID", "standing"], Header(corporation));
        var line = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyList>(WireField(corporation, "lines")).Items));
        Assert.Equal([new PyInt(500001), new PyReal(1.5)], line.Items);
        Assert.Equal("standing.corporation", reads.LastQuery);
        Assert.Equal(corporationId, Assert.IsType<long>(Assert.Single(reads.LastArgs!)));

        var aliasRows = Assert.IsType<PyObject>(await HostRpcAsync(
            front, open, 2, "standing2", "GetCorpStandings"));
        Assert.Equal("eve.common.script.sys.rowset.Rowset", WireText(aliasRows.Name));
    }

    [Fact]
    public async Task Standing_history_above_512_rows_returns_through_host_dispatch()
    {
        const long fromId = 500001;
        const long characterId = 900001;
        var reads = new TestReadSide(characterId, transactionRows: 513);
        var service = new StandingMgrService(reads, null!, () => FixedNowMs);
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("charid", new PyLong(characterId));
            });
        var (front, open) = await OpenFrontAsync();

        var transactions = Assert.IsType<PyList>(await HostRpcAsync(front, open, 1, "standingMgr",
            "GetStandingTransactions", new PyInt(fromId), new PyLong(characterId)));

        Assert.Equal(513, transactions.Items.Count);
        Assert.Null(reads.LimitFor("standing.transactions"));
    }

    private static string[] Header(PyObject rowset) =>
        Assert.IsType<PyList>(WireField(rowset, "header")).Items.Select(WireText).ToArray();

    private sealed class TestReadSide(long characterId, int transactionRows = 1) : IRowsetReadSide
    {
        public string? LastQuery { get; private set; }
        public object?[]? LastArgs { get; private set; }
        public int? LimitFor(string name) => _queries[name].Limit;
        private readonly Dictionary<string, RowsetQuery> _queries = new(StringComparer.Ordinal);

        public void Register(RowsetQuery query) => _queries.Add(query.Name, query);

        public Task<RowSet> RowsAsync(string name, object?[]? args = null, CancellationToken cancellationToken = default)
        {
            object?[][] rows = name switch
            {
                "standing.npcNpc" => [[500001L, characterId, -2.5d]],
                "standing.character" => [[500001L, 2.5d]],
                "standing.corporation" => [[500001L, 1.5d]],
                "standing.transactions" => Enumerable.Range(0, transactionRows)
                    .Select(offset => new object?[]
                    {
                        FixedNowMs - offset, 5.0d, 5.05d,
                        "{\"eventTypeID\":12,\"modification\":0.01,\"msg\":\"Standing adjusted\"}",
                    }).ToArray(),
                _ => throw new KeyNotFoundException(name),
            };
            LastQuery = name;
            LastArgs = args;
            if (_queries[name].Limit is int limit)
            {
                rows = rows.Take(limit).ToArray();
            }
            return Task.FromResult(RowSet.FromRows(_queries[name], rows));
        }
    }
}
