using Eve.Corporations;
using Eve.Data;
using Eve.Host;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Structures;
using Eve.Universe;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Search_query_returns_group_keyed_result_lists_through_host_with_transport_kwargs()
    {
        var directory = new LookupSearchSources(
            Characters: _ => Task.FromResult<IReadOnlyList<LookupEntity>>([]),
            Corporations: _ => Task.FromResult<IReadOnlyList<LookupEntity>>([]),
            Alliances: _ => Task.FromResult<IReadOnlyList<LookupEntity>>([]),
            Factions: _ => Task.FromResult<IReadOnlyList<LookupEntity>>([]));
        Start(strictRpc: true, configure: registry =>
            registry.Register(new SearchQueryService(directory)));

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
            Packets.CallWithKwargs(open, 1, "search", "Query",
                new PyTuple([new PyStr("ALP"), new PyList([new PyInt(3), new PyInt(7)])]),
                Py.Dict(("exact", new PyInt(2)), ("machoVersion", new PyInt(1)))))));
        var decoded = MarshalCodec.Decode(Assert.IsType<Send>(await front.ReceiveAsync()).Payload);
        Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(decoded)).Type);

        var results = Assert.IsType<PyDict>(Result(decoded));
        Assert.Equal([3L, 7L], results.Entries.Select(entry => Assert.IsType<PyInt>(entry.Key).Value));
        Assert.All(results.Entries, entry => Assert.IsType<PyList>(entry.Value));
    }

    [Fact]
    public async Task People_and_places_search_returns_agent_ids_and_inlined_structure_rows()
    {
        const long structureId = 4_000_000_001;
        var empty = new LookupSearchSources(
            _ => Task.FromResult<IReadOnlyList<LookupEntity>>([]),
            _ => Task.FromResult<IReadOnlyList<LookupEntity>>([]),
            _ => Task.FromResult<IReadOnlyList<LookupEntity>>([]),
            _ => Task.FromResult<IReadOnlyList<LookupEntity>>([]));
        var service = new SearchQueryService(empty, [new LookupAgent(301, "Orbital Agent")],
            _ => ValueTask.FromResult<IReadOnlyList<LookupStructure>>([
                new(structureId, 35832, "Orbital Depot"), new(structureId + 1, 35832, "Remote Depot"),
            ]));

        var result = Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
        {
            Method = "Query",
            Args = [new PyStr("Orbital"), new PyList([new PyInt(1), new PyInt(13)])],
            Session = new ClientSession(),
        }));
        var decoded = Assert.IsType<PyDict>(MarshalCodec.Decode(MarshalCodec.Encode(result)));
        Assert.Equal(301, WireInteger(Assert.Single(Results(1).Items)));
        var row = Assert.Single(Results(13).Items);
        Assert.Equal(structureId, Assert.IsType<PyLong>(WireField(row, "structureID")).Value);
        Assert.Equal(35832, WireInteger(WireField(row, "typeID")));
        Assert.Equal("Orbital Depot", Assert.IsType<PyWString>(WireField(row, "itemName")).Value);

        PyList Results(int group) => Assert.IsType<PyList>(decoded.Entries.Single(entry => entry.Key == new PyInt(group)).Value);
    }

    [PgFact]
    public async Task Structure_name_search_reads_deployed_structures_and_excludes_destroyed_rows()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required.");
        var schema = $"search_s_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        try
        {
            await StructureStore.MigrateAsync(source, schema);
            await using (var seed = source.CreateCommand($"""
                INSERT INTO {schema}.structures (structure_id,type_id,solar_system_id,owner_corporation_id,name,destroyed_ms)
                VALUES (4000000001,35832,30000142,98000001,'Orbital Depot',0),
                       (4000000002,35832,30000142,98000001,'Destroyed Depot',1);
                """))
                await seed.ExecuteNonQueryAsync();

            var result = await new StructureStore(source, schema).SearchNamesAsync();
            Assert.Equal((4_000_000_001L, 35832, "Orbital Depot"), Assert.Single(result));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Corporation_search_uses_persisted_names_and_tickers_without_reading_war_eligibility()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required.");
        var schema = $"search_c_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        try
        {
            await CorporationStore.MigrateAsync(source, schema);
            await using (var seed = source.CreateCommand($"""
                INSERT INTO {schema}.owner_names (owner_id,name_key,ticker_key)
                VALUES (98000001,'orbital','active'),(98000002,'orbital npc','npc'),(98000003,'orbital former','former');
                INSERT INTO {schema}.corporations
                  (id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,lp_tax_rate,description,url,member_limit,created_ms,is_npc,deleted)
                VALUES (98000001,'Orbital Supply','ORB',0,0,0,0,0,0,'','',1,0,FALSE,FALSE),
                       (98000002,'Orbital NPC','ORB',0,0,0,0,0,0,'','',-1,0,TRUE,FALSE),
                       (98000003,'Orbital Former','ORB',0,0,0,0,0,0,'','',1,0,FALSE,TRUE);
                """))
                await seed.ExecuteNonQueryAsync();

            var corporations = new CorporationStore(source, null!, null!, null!, null!, () => 0, schema);
            var directory = new PersistenceLookupDirectory(null!, corporations, new SdeReader(source), new StationCatalog([]),
                (_, _) => throw new InvalidOperationException("Search does not use war eligibility."));
            var service = new SearchQueryService(directory);
            var group = new PyList([new PyInt(3)]);

            var byName = Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
            {
                Method = "Query", Args = [new PyStr("Orbital"), group], Kwargs = Py.Dict(("exact", new PyInt(1))),
                Session = new ClientSession(),
            }));
            Assert.Equal(new long[] { 98000002, 98000001 },
                Assert.IsType<PyList>(Assert.Single(byName.Entries).Value).Items.Select(WireInteger));

            var byTicker = Assert.IsType<PyList>(await service.CallAsync(new ServiceCall
            {
                Method = "QuickQuery", Args = [new PyStr("ORB"), group], Session = new ClientSession(),
                Kwargs = Py.Dict(("exact", new PyInt(3)), ("hideNPC", PyBool.True), ("onlyAltName", PyBool.True)),
            }));
            Assert.Equal(98000001, WireInteger(Assert.Single(byTicker.Items)));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
