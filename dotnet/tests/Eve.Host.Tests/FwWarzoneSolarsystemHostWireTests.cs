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
        Assert.Contains("0010_fw_occupation_dates", await FwStore.MigrateAsync(source, schema));
        var store = new FwStore(source, schema);
        var systemId = FwWarzones.SystemsOf(FwWarzones.AmarrMinmatar)[0];
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await store.SeedSystemsAsync(connection, transaction,
                [new FwSystem(systemId, FwWarzones.AmarrMinmatar, FwFactions.MinmatarRepublic, 0, 0, 0)]);
            await store.SetOccupierAsync(connection, transaction, systemId, FwFactions.AmarrEmpire, FixedNowMs);
            await store.AddAttackerPointsAsync(connection, transaction, systemId, 1, FixedNowMs + 60_000);
            await transaction.CommitAsync();
        }

        var factionWarfare = new FwService(store, new Eve.Wallet.LoyaltyPointStore(source, walletSchema), null!);
        var service = new FwWarzoneSolarsystemHostService(
            async cancellationToken =>
            {
                var occupied = await factionWarfare.OccupiedSystemsAsync(cancellationToken);
                return SovFwReadSnapshot.Empty with
                {
                    FwOccupationStates = occupied.Select(system =>
                        new FwOccupationRecord(system.WarzoneId, system.SolarSystemId, system.OccupierId, system.OccupiedSinceMs)).ToArray(),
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
        var occupation = FwOccupationArgs(local.Items[1]);
        Assert.Equal(new PyInt(FwFactions.AmarrEmpire), occupation[0]);
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(FixedNowMs)), occupation[4]);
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
                new(FwWarzones.AmarrMinmatar, amarrFrontline, FwFactions.AmarrEmpire, FixedNowMs),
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
        var frontline = FwOccupationArgs(FwGet(amarrStates, new PyInt(amarrFrontline)));
        Assert.Equal(new PyInt(FwFactions.AmarrEmpire), frontline[0]);
        Assert.Equal(new PyBytes("FL"u8.ToArray()), frontline[1]);
        Assert.Equal(new PyList([new PyInt(FwFactions.AmarrEmpire), new PyInt(FwFactions.MinmatarRepublic)]), frontline[2]);
        Assert.Equal(new PyInt(FwFactions.AngelCartel), frontline[3]);
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(FixedNowMs)), frontline[4]);
        Assert.Equal("FL", T(FwOccupationArgs(FwGet(amarrStates, new PyInt(minmatarFrontline)))[1]));
        Assert.Equal("SL", T(FwOccupationArgs(FwGet(amarrStates, new PyInt(amarrCommand)))[1]));
        Assert.Equal("BL", T(FwOccupationArgs(FwGet(amarrStates, new PyInt(amarrRearguard)))[1]));
        Assert.Same(PyNone.Instance, FwOccupationArgs(FwGet(amarrStates, new PyInt(amarrRearguard)))[4]);

        var uncached = Assert.IsType<PyDict>(await Call("GetAllWarzonesOccupationStatesUncached"));
        var uncachedAmarrStates = Assert.IsType<PyDict>(FwGet(uncached, new PyInt(FwWarzones.AmarrMinmatar)));
        Assert.Equal(amarrStates.Entries.Count, uncachedAmarrStates.Entries.Count);
        Assert.Equal("SL", T(FwOccupationArgs(FwGet(uncachedAmarrStates, new PyInt(amarrCommand)))[1]));
        Assert.Equal(FwGet(amarrStates, new PyInt(amarrFrontline)), FwGet(uncachedAmarrStates, new PyInt(amarrFrontline)));

        var local = Assert.IsType<PyTuple>(await Call("GetLocalOccupationState"));
        Assert.Equal(new PyInt(amarrFrontline), local.Items[0]);
        Assert.Equal("FL", T(FwOccupationArgs(local.Items[1])[1]));

        hostSession!.Set("solarsystemid2", new PyInt(30_000_146));
        var outsideWarzone = Assert.IsType<PyTuple>(await Call("GetLocalOccupationState"));
        Assert.Equal(new PyInt(30_000_146), outsideWarzone.Items[0]);
        Assert.Same(PyNone.Instance, outsideWarzone.Items[1]);
    }

    [Fact]
    public async Task Bunker_capture_notifies_affected_systems_with_the_same_occupation_as_the_rpc()
    {
        const long captured = 30_000_001, neighbor = captured + 1, secondHop = captured + 2, distant = captured + 3;
        var neighbors = new Dictionary<long, IReadOnlyCollection<long>>
        {
            [captured] = [neighbor], [neighbor] = [captured, secondHop],
            [secondHop] = [neighbor, distant], [distant] = [secondHop],
        };
        var systems = new[] { captured, neighbor, secondHop, distant }.Select(system =>
            new FwSystem(system, FwWarzones.AmarrMinmatar, FwFactions.MinmatarRepublic, 0, 0, FixedNowMs,
                OccupiedSinceMs: system == captured ? FixedNowMs : null)).ToArray();
        var snapshot = SovFwReadSnapshot.Empty with
        {
            FwOccupationStates = systems.Select(system =>
                new FwOccupationRecord(system.WarzoneId, system.SolarSystemId, system.OccupierId, system.OccupiedSinceMs)).ToArray(),
        };
        var service = new FwWarzoneSolarsystemHostService(
            _ => ValueTask.FromResult(snapshot),
            _ => ValueTask.FromResult<IReadOnlyDictionary<long, IReadOnlyCollection<long>>>(neighbors),
            _ => throw new InvalidOperationException());
        var sessions = new CharacterSessions();
        var observers = systems.Select(system =>
        {
            var sink = new OccupationNoticeSink();
            var session = new ClientSession(sink) { CharacterId = system.SolarSystemId };
            session.Set("solarsystemid2", new PyInt(system.SolarSystemId));
            sessions.Enter(system.SolarSystemId, session);
            return (SystemId: system.SolarSystemId, Session: session, Sink: sink);
        }).ToArray();

        CharacterServicesComposition.NotifyOccupationAfterCapture(sessions, captured, systems, neighbors);

        foreach (var (systemId, session, sink) in observers.Where(observer => observer.SystemId != distant))
        {
            var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(Assert.Single(sink.Packets)));
            Assert.Equal(MachoMessage.Notification, packet.Type);
            Assert.Equal("OnWarzoneOccupationStateUpdated", packet.Dest.BroadcastId);
            var envelope = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyTuple>(packet.Payload).Items));
            var body = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(envelope.Items[1]).Value));
            var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(body.Items[1]).Items[1]);
            var local = await service.GetLocalOccupationState(new ServiceCall { Session = session, Method = "GetLocalOccupationState", Args = [] });
            Assert.Equal(MarshalCodec.Decode(MarshalCodec.Encode(local)), args);
            Assert.Equal(new PyInt(systemId), args.Items[0]);
            Assert.Equal("BL", T(FwOccupationArgs(args.Items[1])[1]));
        }
        Assert.Empty(observers[^1].Sink.Packets);
    }

    private sealed class OccupationNoticeSink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private static IReadOnlyList<PyValue> FwOccupationArgs(PyValue state)
    {
        var obj = Assert.IsType<PyObjectEx>(state);
        Assert.Equal(ObjectExKind.Ex1, obj.Kind);
        var header = Assert.IsType<PyTuple>(obj.Header);
        Assert.Equal(new PyToken("factionwarfare.occupationState.OccupationState"), header.Items[0]);
        var args = Assert.IsType<PyTuple>(header.Items[1]).Items;
        Assert.Equal(5, args.Count);
        return args;
    }

    private static PyValue FwGet(PyDict dict, PyValue key) =>
        dict.Entries.Single(entry => entry.Key.Equals(key)).Value;
}
