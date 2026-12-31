using System.Buffers.Binary;
using Eve.Data;
using Eve.Macho;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services;
using Eve.Services.Planets;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task Gm_resource_layers_return_the_reference_harmonics_for_base_and_nuggets()
    {
        const long planetId = 40_486_618;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var service = new PlanetMgrService(source, null!, null!, new ConstantResourceField(), null!, null!, null!,
            () => FixedNowMs, (_, _) => Task.CompletedTask, _ => Task.CompletedTask, "unused");
        var session = new ClientSession { CharacterId = 90_081 };
        var nested = Py.Tuple(new PyStr("GMGetCompleteResource"), Py.Tuple(new PyInt(2268), new PyStr("base")), PyNone.Instance);
        var call = new ServiceCall { Method = "MachoBindObject", Session = session, Args = [new PyLong(planetId), nested] };

        session.Set("role", new PyLong(GameMasterRoles.Gml));
        Assert.Same(PyNone.Instance, Assert.IsType<PyTuple>(await service.MachoBindObject(call)).Items[1]);

        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        var reply = Assert.IsType<PyTuple>(await service.MachoBindObject(call));
        var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(reply.Items[1]).Args);
        Assert.Contains(fields.Entries, entry => entry.Key == new PyStr("numBands") && entry.Value == new PyInt(30));
        var data = Assert.IsType<PyBytes>(fields.Entries.Single(entry => entry.Key == new PyStr("data")).Value).Value.ToArray();
        Assert.Equal(30 * 30 * sizeof(float), data.Length);
        Assert.Equal(Math.Sqrt(4 * Math.PI) * 0.5, BinaryPrimitives.ReadSingleLittleEndian(data), 5);
        Assert.InRange(Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(sizeof(float)))), 0, 1e-5f);

        var nuggets = await service.GMGetCompleteResource(new ServiceCall
        {
            Method = "GMGetCompleteResource",
            Session = session,
            BoundObjectParameters = new PyLong(planetId),
            Args = [new PyInt(2268), new PyStr("nuggets")],
        });
        var nuggetFields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(nuggets).Args);
        Assert.Contains(nuggetFields.Entries, entry => entry.Key == new PyStr("numBands") && entry.Value == new PyInt(30));
        var nuggetData = Assert.IsType<PyBytes>(nuggetFields.Entries.Single(entry => entry.Key == new PyStr("data")).Value);
        Assert.Equal(data, nuggetData.Value.ToArray());
    }

    [PgFact]
    public async Task Gm_planet_distribution_returns_the_maps_used_by_the_client_for_the_requested_point()
    {
        const long planetId = 40_486_618;
        const int resource = 2268;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var field = new DeterministicResourceField();
        var service = new PlanetMgrService(source, null!, null!, field, null!, null!, null!,
            () => FixedNowMs, (_, _) => Task.CompletedTask, _ => Task.CompletedTask, "unused");
        var session = new ClientSession { CharacterId = 90_081 };
        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));

        async Task<PyDict> ReportAsync(double theta, double phi)
        {
            var nested = Py.Tuple(new PyStr("GMGetLocalDistributionReport"),
                Py.Tuple(new PyLong(planetId), Py.Tuple(new PyReal(theta), new PyReal(phi))), PyNone.Instance);
            var call = new ServiceCall { Method = "MachoBindObject", Session = session, Args = [new PyLong(planetId), nested] };
            return Assert.IsType<PyDict>(Assert.IsType<PyTuple>(await service.MachoBindObject(call)).Items[1]);
        }

        double ResourceValue(PyDict report, string layer)
        {
            var values = Assert.IsType<PyDict>(report.Entries.Single(entry => entry.Key == new PyStr(layer)).Value);
            Assert.Equal([2073L, 2267L, 2268L, 2270L, 2288L],
                values.Entries.Select(entry => Assert.IsType<PyInt>(entry.Key).Value).Order().ToArray());
            return Assert.IsType<PyReal>(values.Entries.Single(entry => entry.Key == new PyInt(resource)).Value).Value;
        }

        var first = await ReportAsync(0.25, 0.5);
        Assert.Equal(field.ValueAt(planetId, resource, 0.25, 0.5), ResourceValue(first, "base"));
        Assert.Equal(ResourceValue(first, "base"), ResourceValue(first, "raw"));
        Assert.Equal(ResourceValue(first, "raw"), ResourceValue(first, "final"));
        Assert.Equal(0, ResourceValue(first, "deplete"));
        Assert.Equal(PlanetSurvey.QualityOf(field, planetId, resource), ResourceValue(first, "quality"));

        var second = await ReportAsync(1.75, 2.5);
        Assert.Equal(field.ValueAt(planetId, resource, 1.75, 2.5), ResourceValue(second, "final"));
        Assert.NotEqual(ResourceValue(first, "final"), ResourceValue(second, "final"));
    }

    [Fact]
    public void Planet_resource_quality_samples_the_full_azimuth_and_only_valid_polar_angles()
    {
        Assert.Equal(PlanetRules.MaxResourceValue * 255 * 0.5,
            PlanetSurvey.QualityOf(new FarSideResourceField(), 1, 2268));
    }

    private sealed class FarSideResourceField : IResourceField
    {
        public double ValueAt(long planetId, int resourceTypeId, double theta, double phi)
        {
            Assert.InRange(theta, 0, Math.Tau);
            Assert.InRange(phi, 0, Math.PI);
            return theta > 1.5 * Math.PI ? PlanetRules.MaxResourceValue : 0;
        }
    }

    private sealed class ConstantResourceField : IResourceField
    {
        public double ValueAt(long planetId, int resourceTypeId, double theta, double phi) => 0.5;
    }

    [PgFact]
    public async Task Planet_program_preview_completes_with_one_database_connection()
    {
        const long planetId = 40_486_618;
        const long owner = 90_081;
        const long ecuId = 800_081;
        const int resource = 2_268;
        const double headRadius = 0.01;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        var connectionString = new NpgsqlConnectionStringBuilder(PgConnection.ForTest(url)) { MaxPoolSize = 1 };
        await using var source = NpgsqlDataSource.Create(connectionString.ConnectionString);
        var schema = "prip" + Guid.NewGuid().ToString("N")[..10];
        await PlanetStore.MigrateAsync(source, schema);
        try
        {
            var catalog = await PlanetCatalogLoader.LoadAsync(source);
            var body = Assert.IsType<PlanetBody>(await PlanetCatalogLoader.PlanetAsync(source, planetId));
            var store = new PlanetStore(source, schema);
            var field = new DeterministicResourceField();
            var colony = new Colony(catalog, field, planetId, body.TypeId, body.Radius, owner)
            {
                CurrentSimTime = Py.FileTimeFromUnixMs(FixedNowMs),
            };
            colony.Pins[ecuId] = new Pin { Id = ecuId, TypeId = 2_848, Kind = PinKind.Ecu, OwnerId = owner };
            var head = new Head(0, 1.0, 0.5);
            var competingEcu = ecuId + 1;
            colony.Pins[competingEcu] = new Pin
            {
                Id = competingEcu, TypeId = 2_848, Kind = PinKind.Ecu, OwnerId = owner,
                ProgramType = resource, State = 1, HeadRadius = headRadius, Heads = [head with { Latitude = 1.01 }],
                InstallTime = colony.CurrentSimTime - 2 * PlanetRules.Hour, LastRunTime = colony.CurrentSimTime - 2 * PlanetRules.Hour,
                ExpiryTime = colony.CurrentSimTime - PlanetRules.Hour, CycleTime = PlanetRules.Hour / 4, QtyPerCycle = 9,
            };
            colony.Pins[ecuId + 2] = new Pin { Id = ecuId + 2, TypeId = 2_473, Kind = PinKind.Processor, OwnerId = owner };
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await store.SaveAsync(connection, transaction, owner, planetId, ColonyDocument.From(colony), FixedNowMs);
                await transaction.CommitAsync();
            }

            var service = new PlanetMgrService(source, store, catalog, field, null!, null!, null!,
                () => FixedNowMs, (_, _) => Task.CompletedTask, _ => Task.CompletedTask, "unused");
            var surveyPins = await store.ReadProgramPinsAsync(owner, planetId, ecuId, resource, CancellationToken.None);
            Assert.Equal([ecuId, competingEcu], surveyPins!.Select(pin => pin.Id));
            var preview = colony.ProgramResult(ecuId, resource, [head], headRadius);
            var nested = Py.Tuple(new PyStr("GetProgramResultInfo"), Py.Tuple(new PyLong(ecuId), new PyInt(resource),
                new PyList([Py.Tuple(new PyInt(head.Id), new PyReal(head.Latitude), new PyReal(head.Longitude))]),
                new PyReal(headRadius)), PyNone.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var reply = Assert.IsType<PyTuple>(await service.MachoBindObject(new ServiceCall
            {
                Method = "MachoBindObject",
                Args = [new PyLong(planetId), nested],
                Session = new ClientSession { CharacterId = owner },
                Cancellation = timeout.Token,
            }));
            var expected = Py.Tuple(new PyInt(preview.MaxValue), new PyLong(preview.CycleTime), new PyInt(preview.NumCycles));
            Assert.Equal(expected, reply.Items[1]);

            var unsavedPin = Py.Tuple(new PyInt(1), new PyInt(1));
            var unsaved = Py.Tuple(new PyStr("GetProgramResultInfo"), Py.Tuple(unsavedPin, new PyInt(resource),
                new PyList([Py.Tuple(new PyInt(head.Id), new PyReal(head.Latitude), new PyReal(head.Longitude))]),
                new PyReal(headRadius)), PyNone.Instance);
            var unsavedReply = Assert.IsType<PyTuple>(await service.MachoBindObject(new ServiceCall
            {
                Method = "MachoBindObject",
                Args = [new PyLong(planetId), unsaved],
                Session = new ClientSession { CharacterId = owner },
                Cancellation = timeout.Token,
            }));
            Assert.Equal(expected, unsavedReply.Items[1]);
            Assert.Equal(3, (await store.ReadAsync(owner, planetId))!.Pins.Count);
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Planet_resource_info_returns_the_client_resource_set_through_the_registered_bound_host_wire()
    {
        const long planetId = 40_486_618;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "priw" + Guid.NewGuid().ToString("N")[..10];
        await PlanetStore.MigrateAsync(source, schema);
        try
        {
            var notifications = 0;
            var service = new PlanetMgrService(
                source,
                new PlanetStore(source, schema),
                new PlanetCatalog(new Dictionary<int, TypeInfo>(), new Dictionary<int, Schematic>()),
                new DeterministicResourceField(),
                null!, null!, null!, () => FixedNowMs,
                (_, _) => { notifications++; return Task.CompletedTask; },
                _ => { notifications++; return Task.CompletedTask; }, "unused");
            Start(configure: registry => registry.Register(service));

            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            var kwargs = new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
            ]);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                open, 1, "planetMgr", "MachoBindObject", new PyTuple([new PyLong(planetId), PyNone.Instance]), kwargs))));
            var bindReply = Assert.IsType<Send>(await front.ReceiveAsync());
            var bindResult = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(bindReply.Payload)));
            var bound = Assert.IsType<PySubStruct>(bindResult.Items[0]);
            var reference = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
            var objectId = Assert.IsType<string>(JsSemantics.StringValue(reference.Items[0]));

            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, 2, objectId, "GetPlanetResourceInfo", new PyTuple([]), kwargs))));
            var reply = Assert.IsType<Send>(await front.ReceiveAsync());
            var resources = Assert.IsType<PyDict>(Result(MarshalCodec.Decode(reply.Payload)));

            Assert.Equal(
                new long[] { 2_073, 2_267, 2_268, 2_270, 2_288 },
                resources.Entries.Select(entry => Assert.IsType<PyInt>(entry.Key).Value).Order().ToArray());
            Assert.All(resources.Entries, entry => Assert.IsType<PyReal>(entry.Value));

            async Task<PyValue> Scan(uint callId, int type, int oldBands, int newBands)
            {
                var info = Py.KeyVal(("resourceTypeID", new PyInt(type)), ("oldBand", new PyInt(oldBands)),
                    ("newBand", new PyInt(newBands)), ("proximity", new PyInt(4)), ("updateTime", new PyLong(0)));
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                    open, callId, objectId, "GetResourceData", Py.Tuple(info), kwargs))));
                var scanReply = Assert.IsType<Send>(await front.ReceiveAsync());
                var state = Assert.IsType<PyDict>(Assert.IsType<PyObject>(Result(MarshalCodec.Decode(scanReply.Payload))).Args);
                PyValue Field(string name) => state.Entries.Single(pair => JsSemantics.StringValue(pair.Key) == name).Value;
                Assert.Equal(new PyInt(4), Field("proximity"));
                Assert.Equal(new PyInt(Field("data") is PyNone ? oldBands : newBands), Field("numBands"));
                return Field("data");
            }

            var first = Assert.IsType<PyBytes>(await Scan(3, 2268, 0, 15)).Value.ToArray();
            var upgrade = Assert.IsType<PyBytes>(await Scan(4, 2268, 15, 30)).Value.ToArray();
            Assert.Equal(15 * 15 * sizeof(float), first.Length);
            Assert.Equal(30 * 30 * sizeof(float), upgrade.Length);
            Assert.Equal(first, upgrade[..first.Length]);
            var expected = ResourceHarmonics.Project(new DeterministicResourceField(), planetId, 2268, 15);
            for (var i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i], BinaryPrimitives.ReadSingleLittleEndian(first.AsSpan(i * sizeof(float))));
            Assert.Contains(expected.Skip(1), value => Math.Abs(value) > 0.01);
            Assert.Equal(first, Assert.IsType<PyBytes>(await Scan(5, 2268, 15, 15)).Value.ToArray());
            Assert.NotEqual(first, Assert.IsType<PyBytes>(await Scan(6, 2073, 0, 15)).Value.ToArray());
            Assert.IsType<PyNone>(await Scan(7, 1, 0, 15));
            Assert.Equal(0, notifications);
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
