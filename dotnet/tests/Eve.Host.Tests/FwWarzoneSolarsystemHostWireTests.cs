using Eve.FactionWarfare;
using Eve.Host;
using Eve.Marshal;
using Eve.Macho;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task Registered_host_warzone_read_returns_occupation_persisted_in_postgres()
    {
        var connectionString = Eve.Data.PgConnection.ForTest(
            Environment.GetEnvironmentVariable("EVE_PG_URL") ?? throw new InvalidOperationException("EVE_PG_URL is required."));
        await using var source = Npgsql.NpgsqlDataSource.Create(connectionString);
        var schema = "fw_wire_" + Guid.NewGuid().ToString("N")[..12];
        var walletSchema = "wallet_wire_" + Guid.NewGuid().ToString("N")[..12];
        await FwStore.MigrateAsync(source, schema);
        var store = new FwStore(source, schema);
        var systemId = FwWarzones.SystemsOf(FwWarzones.AmarrMinmatar)[0];
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await store.SeedSystemsAsync(connection, transaction,
                [new FwSystem(systemId, FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire, 0, 0, 0)]);
            await transaction.CommitAsync();
        }

        var factionWarfare = new FwService(store, new Eve.Wallet.LoyaltyPointStore(source, walletSchema), null!);
        var service = new FwWarzoneSolarsystemHostService(
            async call =>
            {
                var occupied = await factionWarfare.OccupiedSystemsAsync(call.Cancellation);
                return SovFwReadSnapshot.Empty with
                {
                    FwOccupationStates = occupied.Select(system =>
                        new FwOccupationRecord(system.WarzoneId, system.SolarSystemId, system.OccupierId)).ToArray(),
                };
            },
            _ => ValueTask.FromResult<IReadOnlyDictionary<long, IReadOnlyCollection<long>>>(
                new Dictionary<long, IReadOnlyCollection<long>>()),
            _ => ValueTask.FromResult<IReadOnlyDictionary<long, long>>(new Dictionary<long, long>()));

        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session => session.Set("solarsystemid2", new PyInt(systemId)));
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();
        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
            Packets.Call(open, 1, "fwWarzoneSolarsystem", "GetLocalOccupationState", []))));
        var reply = Assert.IsType<Send>(await front.ReceiveAsync());
        var local = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(reply.Payload)));
        Assert.Equal(new PyInt(systemId), local.Items[0]);
        Assert.Equal(new PyInt(FwFactions.AmarrEmpire), FwGet(FwFields(local.Items[1]), "occupierID"));
    }

    [PgFact]
    public async Task Warzone_headquarters_RPC_reads_war_HQ_systems_when_the_SDE_has_no_legacy_faction_table()
    {
        var connectionString = Eve.Data.PgConnection.ForTest(
            Environment.GetEnvironmentVariable("EVE_PG_URL") ?? throw new InvalidOperationException("EVE_PG_URL is required."));
        await using var source = Npgsql.NpgsqlDataSource.Create(connectionString);
        var schema = "fw_hq_" + Guid.NewGuid().ToString("N")[..12];
        await using (var seed = source.CreateCommand($$$"""
            CREATE SCHEMA "{{{schema}}}";
            CREATE TABLE "{{{schema}}}"."mapSolarSystems" (ord bigint NOT NULL, key text PRIMARY KEY, doc jsonb NOT NULL);
            INSERT INTO "{{{schema}}}"."mapSolarSystems" VALUES
                (0, '30045324', '{"name":{"en":"Onnamon"}}'),
                (1, '30002055', '{"name":{"en":"Amo"}}'),
                (2, '30002974', '{"name":{"en":"Mehatoor"}}'),
                (3, '30003788', '{"name":{"en":"Intaki"}}'),
                (4, '30000145', '{"name":{"en":"New Caldari"}}');
            CREATE TABLE "{{{schema}}}"."factions" (ord bigint NOT NULL, key text PRIMARY KEY, doc jsonb NOT NULL);
            INSERT INTO "{{{schema}}}"."factions" VALUES (0, '500001', '{"solarSystemID":30000145}');
            """))
            await seed.ExecuteNonQueryAsync();
        try
        {
            var sde = new Eve.Sde.SdeReader(source, schema);
            Start(configure: registry => registry.Register(new FwWarzoneSolarsystemHostService(
                _ => throw new InvalidOperationException("Occupation data is not needed for headquarters."),
                _ => throw new InvalidOperationException("Adjacency data is not needed for headquarters."),
                cancellation => CharacterServicesComposition.LoadFwWarzoneHeadquartersAsync(sde, cancellation))));
            using var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.Call(open, 1, "fwWarzoneSolarsystem", "GetHQSystemIDs", []))));
            var reply = Assert.IsType<Send>(await front.ReceiveAsync());
            var headquarters = Assert.IsType<PyDict>(Result(MarshalCodec.Decode(reply.Payload)));
            Assert.Equal(4, headquarters.Entries.Count);
            Assert.Equal(new PyInt(30_045_324), FwGet(headquarters, new PyInt(FwFactions.CaldariState)));
            Assert.Equal(new PyInt(30_002_055), FwGet(headquarters, new PyInt(FwFactions.MinmatarRepublic)));
            Assert.Equal(new PyInt(30_002_974), FwGet(headquarters, new PyInt(FwFactions.AmarrEmpire)));
            Assert.Equal(new PyInt(30_003_788), FwGet(headquarters, new PyInt(FwFactions.GallenteFederation)));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"""DROP SCHEMA "{schema}" CASCADE""");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Faction_warfare_warzone_calls_use_real_host_wire_shapes_and_sde_adjacency_values()
    {
        const long amarrFrontline = 30_000_142;
        const long minmatarFrontline = 30_000_143;
        const long amarrCommand = 30_000_144;
        const long amarrRearguard = 30_000_145;
        var snapshot = SovFwReadSnapshot.Empty with
        {
            FwOccupationStates =
            [
                new(FwWarzones.AmarrMinmatar, amarrFrontline, FwFactions.AmarrEmpire),
                new(FwWarzones.AmarrMinmatar, minmatarFrontline, FwFactions.MinmatarRepublic),
                new(FwWarzones.AmarrMinmatar, amarrCommand, FwFactions.AmarrEmpire),
                new(FwWarzones.AmarrMinmatar, amarrRearguard, FwFactions.AmarrEmpire),
            ],
        };
        var neighbors = new Dictionary<long, IReadOnlyCollection<long>>
        {
            [amarrFrontline] = [minmatarFrontline, amarrCommand],
            [minmatarFrontline] = [amarrFrontline],
            [amarrCommand] = [amarrFrontline, amarrRearguard],
            [amarrRearguard] = [amarrCommand],
        };
        var service = new FwWarzoneSolarsystemHostService(
            _ => ValueTask.FromResult(snapshot),
            _ => ValueTask.FromResult<IReadOnlyDictionary<long, IReadOnlyCollection<long>>>(neighbors),
            _ => ValueTask.FromResult<IReadOnlyDictionary<long, long>>(new Dictionary<long, long>
            {
                [FwFactions.AmarrEmpire] = 30_002_974,
                [FwFactions.CaldariState] = 30_045_324,
                [FwFactions.GallenteFederation] = 30_003_788,
                [FwFactions.MinmatarRepublic] = 30_002_055,
            }));

        ClientSession? hostSession = null;
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session =>
            {
                hostSession = session;
                session.Set("solarsystemid2", new PyInt(amarrFrontline));
            });
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        long callId = 0;
        async Task<PyValue?> Call(string method, params PyValue[] args)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.Call(open, ++callId, "fwWarzoneSolarsystem", method, args))));
            var reply = Assert.IsType<Send>(await front.ReceiveAsync());
            return Result(MarshalCodec.Decode(reply.Payload));
        }

        var warzones = Assert.IsType<PyDict>(await Call("GetAllWarzones"));
        Assert.Equal(new PyList([new PyInt(FwFactions.AmarrEmpire), new PyInt(FwFactions.MinmatarRepublic)]),
            FwGet(warzones, new PyInt(FwWarzones.AmarrMinmatar)));
        var headquarters = Assert.IsType<PyDict>(await Call("GetHQSystemIDs"));
        Assert.Equal(new PyInt(30_002_974), FwGet(headquarters, new PyInt(FwFactions.AmarrEmpire)));

        var all = Assert.IsType<PyDict>(await Call("GetAllWarzonesOccupationStates"));
        var amarrStates = Assert.IsType<PyDict>(FwGet(all, new PyInt(FwWarzones.AmarrMinmatar)));
        Assert.Equal("FL", T(FwGet(FwFields(amarrStates, amarrFrontline), "adjacencyState")));
        Assert.Equal("FL", T(FwGet(FwFields(amarrStates, minmatarFrontline), "adjacencyState")));
        Assert.Equal("SL", T(FwGet(FwFields(amarrStates, amarrCommand), "adjacencyState")));
        Assert.Equal("BL", T(FwGet(FwFields(amarrStates, amarrRearguard), "adjacencyState")));

        var uncached = Assert.IsType<PyDict>(await Call("GetAllWarzonesOccupationStatesUncached"));
        var uncachedAmarrStates = Assert.IsType<PyDict>(FwGet(uncached, new PyInt(FwWarzones.AmarrMinmatar)));
        Assert.Equal(amarrStates.Entries.Count, uncachedAmarrStates.Entries.Count);
        Assert.Equal("SL", T(FwGet(FwFields(uncachedAmarrStates, amarrCommand), "adjacencyState")));

        var local = Assert.IsType<PyTuple>(await Call("GetLocalOccupationState"));
        Assert.Equal(new PyInt(amarrFrontline), local.Items[0]);
        Assert.Equal("FL", T(FwGet(FwFields(local.Items[1]), "adjacencyState")));

        hostSession!.Set("solarsystemid2", new PyInt(30_000_146));
        var outsideWarzone = Assert.IsType<PyTuple>(await Call("GetLocalOccupationState"));
        Assert.Equal(new PyInt(30_000_146), outsideWarzone.Items[0]);
        Assert.Same(PyNone.Instance, outsideWarzone.Items[1]);
    }

    private static PyDict FwFields(PyDict states, long systemId) =>
        FwFields(FwGet(states, new PyInt(systemId)));

    private static PyDict FwFields(PyValue state)
    {
        var obj = Assert.IsType<PyObject>(state);
        Assert.Equal("util.KeyVal", JsSemantics.StringValue(obj.Name));
        return Assert.IsType<PyDict>(obj.Args);
    }

    private static PyValue FwGet(PyDict dict, string key) =>
        dict.Entries.Single(entry => T(entry.Key) == key).Value;

    private static PyValue FwGet(PyDict dict, PyValue key) =>
        dict.Entries.Single(entry => entry.Key.Equals(key)).Value;
}
