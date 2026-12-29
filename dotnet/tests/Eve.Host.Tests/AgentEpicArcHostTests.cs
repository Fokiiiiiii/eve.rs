using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task Epic_arc_status_reads_held_offers_and_persisted_progress()
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "epic_status_" + Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        try
        {
            await Eve.Agents.AgentMissionStore.MigrateAsync(source, schema);
            var store = new Eve.Agents.AgentMissionStore(source, schema);
            var arc = System.Text.Json.JsonDocument.Parse("""
                {"_key":9001,"name":{"en":"Fixture Arc"},"arcRestartInterval":129600,
                 "missions":[{"_key":9101,"agentID":5001,"nextMissions":[9102]},
                             {"_key":9102,"agentID":5002,"nextMissions":[]}]}
                """).RootElement.Clone();
            var catalog = MissionStaticCatalog.FromRows(3405148, [], [new Eve.Sde.SdeRow(9001, arc)],
                includeUnavailableArcs: true, siteStatus: new Dictionary<long, string> { [9101] = MissionSiteStatus.Generic, [9102] = MissionSiteStatus.Generic },
                includeGenericArcs: true);
            IService service = new EpicArcStatusService((agent, character, ct) =>
                CharacterServicesComposition.EpicArcStatusAsync(store, catalog, agent, character, now, ct));
            async Task<bool> Available(long character, long agent)
            {
                var session = new ClientSession();
                session.Set("charid", new PyLong(character));
                return await service.CallAsync(new ServiceCall
                {
                    Method = "AgentHasEpicMissionsForCharacter", Args = [new PyLong(agent)], Session = session,
                }) == PyBool.True;
            }
            Assert.True(await Available(42, 5001));
            Assert.False(await Available(42, 5002));
            await store.OfferAsync(43, 5001, new Eve.Agents.AgentMissionContent(9999, 0, "Fixture", "encounter", false), now, "other-offer");
            Assert.False(await Available(43, 5001));
            await store.OfferAsync(42, 5001, new Eve.Agents.AgentMissionContent(9101, 0, "Fixture", "encounter", false), now, "offer");
            Assert.True(await Available(42, 5001));
            await store.AcceptAsync(42, 5001, now, "accept");
            await store.MarkObjectiveCompletedAsync(42, 5001, now, "objective");
            await store.CompleteAsync(42, 5001, now, "complete");
            store = new Eve.Agents.AgentMissionStore(source, schema);
            Assert.False(await Available(42, 5001));
            Assert.True(await Available(42, 5002));
            Assert.False(await Available(43, 5002));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA {Eve.Data.Sql.QuoteSchema(schema)} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Agent_mgr_epic_arc_messages_preserve_the_nested_get_lookup_shape_through_host_rpc()
    {
        var messages = System.Text.Json.Nodes.JsonNode.Parse(
            """{"start":{"430001":"UI/Agent/EpicArc/Start","430002":123}}""")!.AsObject();
        var service = new AgentMissionService(
            (_, _) => ValueTask.FromResult<System.Text.Json.Nodes.JsonObject?>(null),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, System.Text.Json.Nodes.JsonObject>>(
                new Dictionary<long, System.Text.Json.Nodes.JsonObject>()),
            (_, _) => ValueTask.FromResult<System.Text.Json.Nodes.JsonArray?>(null),
            rpcCallbacks: new AgentMissionRpcCallbacks(
                ReadEpicArcMessages: _ => ValueTask.FromResult<System.Text.Json.Nodes.JsonObject?>(messages)));

        Start(strictRpc: true, configure: registry => registry.Register(service));
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        await front.ReceiveAsync();

        await front.SendAsync(new Packet(open.SessionId,
            MarshalCodec.Encode(Packets.Call(open, 1, "agentMgr", "GetMessagesForEpicArcMissions"))));
        var reply = Assert.IsType<Send>(await front.ReceiveAsync());

        var expected = new PyDict([
            new KeyValuePair<PyValue, PyValue>(
                new PyStr("start"),
                new PyDict([
                    new KeyValuePair<PyValue, PyValue>(new PyInt(430001), new PyStr("UI/Agent/EpicArc/Start")),
                    new KeyValuePair<PyValue, PyValue>(new PyInt(430002), new PyInt(123)),
                ])),
        ]);

        var cached = Assert.IsType<PyObject>(Result(MarshalCodec.Decode(reply.Payload)));
        Assert.Equal(ObjectCaching.ResultClass, Eve.Macho.JsSemantics.StringValue(cached.Name));
        var fields = Assert.IsType<PyTuple>(cached.Args).Items;
        Assert.Equal("never", Eve.Macho.JsSemantics.StringValue(Assert.Single(Assert.IsType<PyDict>(fields[0]).Entries,
            entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == "versionCheck").Value));
        Assert.Equal(MarshalCodec.Decode(MarshalCodec.Encode(expected)),
            Assert.IsType<PySubStream>(fields[1]).Decoded);
    }
}
