using Eve.Characters;
using Eve.Corporations;
using Eve.Data;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterInfo;
using Eve.Sde;
using Eve.Universe;
using Npgsql;
using Xunit;

namespace Eve.Services.CharacterInfo.Tests;

public sealed class ConfigServicePgFactAttribute : FactAttribute
{
    public ConfigServicePgFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("EVE_PG_URL") is not { Length: > 0 })
            Skip = "EVE_PG_URL is not set";
    }
}

public sealed class ConfigServiceTests
{
    [Fact]
    public async Task Config_bulk_lookups_refuse_wrong_shapes()
    {
        var service = new ConfigService(null!, null!, null!, null!);
        var session = new ClientSession();
        foreach (var method in new Func<PyValue, ValueTask<PyValue>>[]
        {
            value => service.GetMultiOwnersEx(new ServiceCall { Method = "GetMultiOwnersEx", Args = [value], Session = session }),
            value => service.GetMultiCorpTickerNamesEx(new ServiceCall { Method = "GetMultiCorpTickerNamesEx", Args = [value], Session = session }),
            value => service.GetMultiAllianceShortNamesEx(new ServiceCall { Method = "GetMultiAllianceShortNamesEx", Args = [value], Session = session }),
            value => service.GetMultiLocationsEx(new ServiceCall { Method = "GetMultiLocationsEx", Args = [value], Session = session }),
        })
        {
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await method(PyNone.Instance));
        }
    }

    [Fact]
    public async Task Owner_lookup_keeps_known_and_unknown_integer_ids_when_other_values_are_invalid()
    {
        var service = new ConfigService(null!, null!, null!, null!,
            agentOwners: new Dictionary<long, AgentOwnerInfo> { [42] = new("Known", 1) },
            readCorporations: (_, _) => Task.FromResult<IReadOnlyList<Eve.Corporations.Corporation>>([]),
            readAlliances: (_, _) => Task.FromResult<IReadOnlyList<Eve.Corporations.Alliance>>([]),
            readCharacters: (_, _) => Task.FromResult<IReadOnlyList<Eve.Characters.Character>>([]));
        var result = await service.GetMultiOwnersEx(new ServiceCall
        {
            Method = "GetMultiOwnersEx", Session = new ClientSession(),
            Args = [new PyList([new PyInt(42), new PyInt(-1), new PyInt(0), new PyInt(99), new PyStr("bad")])],
        });
        var rows = Rows(result, ["ownerID", "ownerName", "typeID", "gender", "ownerNameID"]);
        Assert.Equal([42L, -1L, 0L, 99L], rows.Select(row => Integer(row[0])).ToArray());
        Assert.Equal("Known", Text(rows[0][1]));
        foreach (var row in rows.Skip(1))
        {
            Assert.Equal($"Item {Integer(row[0])}", Text(row[1]));
            Assert.Equal(0, Integer(row[2]));
            Assert.Equal(0, Integer(row[3]));
            Assert.Same(PyNone.Instance, row[4]);
        }
    }

    [Fact]
    public async Task Location_lookup_skips_invalid_values_and_preserves_zero_and_valid_rows()
    {
        var service = new ConfigService(null!, null!, new StationCatalog([Station(123, 1, 30000142)]), new SolarSystemCatalog([]));
        var result = await service.GetMultiLocationsEx(new ServiceCall
        {
            Method = "GetMultiLocationsEx", Session = new ClientSession(),
            Args = [new PyTuple([new PyInt(-1), new PyStr("bad"), new PyInt(0), new PyInt(123)])],
        });
        var rows = Rows(result, ["locationID", "locationName", "solarSystemID", "x", "y", "z", "locationNameID"]);
        Assert.Equal([0L, 123L], rows.Select(row => Integer(row[0])).ToArray());
    }

    [Fact]
    public void Station_solar_systems_by_owner_returns_sorted_owner_keyvals()
    {
        const long ownerId = 1001;
        var stations = new StationCatalog([
            Station(3, ownerId, 30000144),
            Station(1, ownerId, 30000142),
            Station(2, ownerId, 30000142),
            Station(4, 1002, 30000146),
            Station(5, ownerId, 0),
        ]);
        var service = new ConfigService(null!, null!, stations, null!);
        var result = Assert.IsType<PyList>(service.GetStationSolarSystemsByOwner(new ServiceCall
        {
            Method = "GetStationSolarSystemsByOwner",
            Args = [new PyInt(ownerId)],
            Session = new ClientSession(),
        }));

        Assert.True(((Eve.Services.IService)service).HasMethod("GetStationSolarSystemsByOwner"));
        Assert.Equal(2, result.Items.Count);
        var first = Assert.IsType<PyObject>(result.Items[0]);
        Assert.Equal(new PyStr("util.KeyVal"), first.Name);
        var firstFields = Fields(first);
        Assert.Equal(3, firstFields.Count);
        Assert.Equal(new PyInt(1001), firstFields["ownerID"]);
        Assert.Equal(new PyInt(30000142), firstFields["solarSystemID"]);
        Assert.Equal(new PyInt(2), firstFields["stationCount"]);
        var secondFields = Fields(Assert.IsType<PyObject>(result.Items[1]));
        Assert.Equal(3, secondFields.Count);
        Assert.Equal(new PyInt(1001), secondFields["ownerID"]);
        Assert.Equal(new PyInt(30000144), secondFields["solarSystemID"]);
        Assert.Equal(new PyInt(1), secondFields["stationCount"]);
        Assert.Empty(Assert.IsType<PyList>(service.GetStationSolarSystemsByOwner(new ServiceCall
        {
            Method = "GetStationSolarSystemsByOwner",
            Args = [new PyInt(0)],
            Session = new ClientSession(),
        })).Items);
    }

    [Fact]
    public async Task Agent_owners_return_their_SDE_row_fields()
    {
        const long agentId = 3008416;
        var service = new ConfigService(
            null!, null!, null!, null!,
            agentOwners: new Dictionary<long, AgentOwnerInfo>
            {
                [agentId] = new("Agent Example", 0),
            });

        var result = await service.GetMultiOwnersEx(Call("GetMultiOwnersEx", [agentId], new ClientSession()));
        var row = Assert.Single(Rows(result, ["ownerID", "ownerName", "typeID", "gender", "ownerNameID"]));

        Assert.Equal(agentId, Integer(row[0]));
        Assert.Equal("Agent Example", Text(row[1]));
        Assert.Equal(1373, Integer(row[2]));
        Assert.Equal(0, Integer(row[3]));
        Assert.Same(PyNone.Instance, row[4]);
    }

    [Fact]
    public async Task Structure_locations_use_the_persisted_name_and_recorded_EveJS_row_shape()
    {
        const long structureId = 1_000_000_000_001;
        const long unknownId = structureId + 1;
        var reads = 0;
        var service = new ConfigService(
            null!,
            null!,
            new StationCatalog([]),
            new SolarSystemCatalog([]),
            readStructureNames: (ids, _) =>
            {
                reads++;
                Assert.Equal([structureId, unknownId], ids);
                IReadOnlyDictionary<long, string> names = new Dictionary<long, string>
                {
                    [structureId] = "Stored Fortizar",
                };
                return Task.FromResult(names);
            });

        var result = await service.GetMultiLocationsEx(new ServiceCall
        {
            Method = "GetMultiLocationsEx",
            Args = [new PyList([new PyLong(structureId), new PyLong(unknownId)])],
            Session = new ClientSession(),
        });
        var row = Assert.Single(Rows(result,
            ["locationID", "locationName", "solarSystemID", "x", "y", "z", "locationNameID"]));

        Assert.Equal(structureId, Integer(row[0]));
        Assert.Equal("Stored Fortizar", Assert.IsType<PyWString>(row[1]).Value);
        Assert.Same(PyNone.Instance, row[2]);
        Assert.Equal(0d, Assert.IsType<PyReal>(row[3]).Value);
        Assert.Equal(0d, Assert.IsType<PyReal>(row[4]).Value);
        Assert.Equal(0d, Assert.IsType<PyReal>(row[5]).Value);
        Assert.Same(PyNone.Instance, row[6]);
        Assert.Equal(1, reads);
    }

    [ConfigServicePgFact]
    public async Task Owners_answer_characters_corporations_alliances_and_unknown_ids()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        CharacterNames.EnsureUnicodeSupport();
        var schema = $"cfg_owner_{Guid.NewGuid():N}"[..20];
        var charactersSchema = $"cfg_chr_{Guid.NewGuid():N}"[..20];
        try
        {
            await CorporationStore.MigrateAsync(source, schema);
            await PgCharacterStore.MigrateAsync(source, charactersSchema);
            await SeedCorporationsAsync(source, schema);
            var characters = new PgCharacterStore(source, charactersSchema);
            var corporations = new CorporationStore(source, characters, null!, null!, null!, () => 0, schema);
            var service = new ConfigService(characters, corporations, null!, null!);

            // a corporation, a live alliance, a deleted alliance and an id that is none of these
            long[] requested = [1400000001, 1500000001, 1500000002, 999999999];
            var rows = Rows(
                await service.GetMultiOwnersEx(Call("GetMultiOwnersEx", requested, new ClientSession())),
                ["ownerID", "ownerName", "typeID", "gender", "ownerNameID"]);
            Assert.Equal(requested, rows.Select(row => Integer(row[0])).ToArray());
            var corporation = rows[0];
            Assert.Equal("Test Corporation", Text(corporation[1]));
            Assert.Equal(2, Integer(corporation[2]));
            var alliance = rows[1];
            Assert.Equal("Test Alliance", Text(alliance[1]));
            Assert.Equal(16159, Integer(alliance[2]));
            Assert.Equal("Item 1500000002", Text(rows[2][1]));
            Assert.Equal("Item 999999999", Text(rows[3][1]));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE; DROP SCHEMA IF EXISTS {charactersSchema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [ConfigServicePgFact]
    public async Task Tickers_have_no_row_for_an_unknown_corporation()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = $"cfg_ticker_{Guid.NewGuid():N}"[..20];
        try
        {
            await CorporationStore.MigrateAsync(source, schema);
            await SeedCorporationsAsync(source, schema);
            var corporations = new CorporationStore(source, null!, null!, null!, null!, () => 0, schema);
            var service = new ConfigService(null!, corporations, null!, null!);

            var rows = Rows(
                await service.GetMultiCorpTickerNamesEx(Call("GetMultiCorpTickerNamesEx", [1400000001, 999999999], new ClientSession())),
                ["corporationID", "tickerName", "shape1", "shape2", "shape3", "color1", "color2", "color3"]);
            var row = Assert.Single(rows);
            Assert.Equal(1400000001, Integer(row[0]));
            Assert.Equal("TST", Text(row[1]));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [ConfigServicePgFact]
    public async Task Locations_carry_the_station_position_and_leave_unknown_ids_out()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var sde = new SdeReader(source);
        var stations = await StationCatalog.LoadAsync(sde);
        var solarSystems = await SolarSystemCatalog.LoadAsync(sde);
        var service = new ConfigService(null!, null!, stations, solarSystems);

        long[] requested = [0, 60000004, 30002780, 999999999];
        var rows = Rows(
            await service.GetMultiLocationsEx(Call("GetMultiLocationsEx", requested, new ClientSession())),
            ["locationID", "locationName", "solarSystemID", "x", "y", "z", "locationNameID"]);
        Assert.Equal([0L, 60000004L, 30002780L], rows.Select(row => (long)Integer(row[0])).ToArray());
        Assert.Equal(PyNone.Instance, rows[0][6]);
        var station = stations.Get(60000004)!;
        var stationRow = rows[1];
        Assert.Equal(station.Name, Assert.IsType<PyWString>(stationRow[1]).Value);
        Assert.Equal(station.SolarSystemId, Integer(stationRow[2]));
        Assert.Equal(station.X, Assert.IsType<PyReal>(stationRow[3]).Value);
        Assert.Equal(station.Y, Assert.IsType<PyReal>(stationRow[4]).Value);
        Assert.Equal(station.Z, Assert.IsType<PyReal>(stationRow[5]).Value);
        Assert.NotEqual(0d, station.X);
        var systemRow = rows[2];
        Assert.Equal(solarSystems.Get(30002780)!.Name, Assert.IsType<PyWString>(systemRow[1]).Value);
        Assert.Equal(0d, Assert.IsType<PyReal>(systemRow[3]).Value);
    }

    [Fact]
    public async Task Old_station_cache_and_location_lookups_share_the_historical_coordinates()
    {
        static string WireText(PyValue value) => Assert.IsType<string>(Eve.Macho.JsSemantics.StringValue(value));

        // EveJS services/config/oldStations.json, first and last rows. eveCfg.py:749-752 indexes by stationID.
        var service = new ConfigService(null!, null!, new StationCatalog([]), new SolarSystemCatalog([]));
        var session = new ClientSession();
        var result = service.GetOldStationData(Call("GetOldStationData", [], session));
        var cached = Assert.IsType<PyObject>(MarshalCodec.Decode(MarshalCodec.Encode(result)));
        Assert.Equal(ObjectCaching.ResultClass, WireText(cached.Name));
        var args = Assert.IsType<PyTuple>(cached.Args).Items;
        var options = Assert.IsType<PyDict>(args[0]).Entries.ToDictionary(e => WireText(e.Key), e => WireText(e.Value));
        Assert.Equal("run", options["versionCheck"]);
        var stream = Assert.IsType<PySubStream>(args[1]);
        var indexed = Assert.IsType<PyObjectEx>(stream.Decoded ?? MarshalCodec.Decode(stream.Raw));
        Assert.Equal(ObjectExKind.Ex2, indexed.Kind);
        var header = Assert.IsType<PyTuple>(indexed.Header).Items;
        Assert.Equal(new PyToken("carbon.common.script.sys.crowset.CIndexedRowset"), Assert.Single(Assert.IsType<PyTuple>(header[0]).Items));
        var fields = Assert.IsType<PyDict>(header[1]).Entries.ToDictionary(e => WireText(e.Key), e => e.Value);
        Assert.Equal("stationID", WireText(fields["columnName"]));
        Assert.Equal("stationID", WireText(fields["idName"]));
        var rows = indexed.Dict.ToDictionary(e => Integer(e.Key), e => Assert.IsType<PyPackedRow>(e.Value));
        Assert.Equal(1217, rows.Count);
        var row = rows[60014861];
        Assert.Equal(new[] { "stationID", "stationName", "x", "y", "z", "stationTypeID", "solarSystemID", "orbitID", "ownerID" },
            row.Descriptor.Columns.Select(c => c.Name));
        Assert.Equal(new long[] { 3, 130, 5, 5, 5, 3, 3, 3, 3 }, row.Descriptor.Columns.Select(c => c.DbType));
        Assert.Equal(60014861, Integer(row.Values[0]));
        Assert.Equal("JZV-F4 V - Moon 1", WireText(row.Values[1]));
        Assert.Equal(new PyReal(-3831800832000), row.Values[2]);
        Assert.Equal(new PyReal(744487280640), row.Values[3]);
        Assert.Equal(new PyReal(3836281282560), row.Values[4]);
        Assert.Equal(12242, Integer(row.Values[5]));
        Assert.Equal(30000325, Integer(row.Values[6]));
        Assert.Equal(0, Integer(row.Values[7]));
        Assert.Equal(1667598016, Integer(row.Values[8]));
        Assert.Equal(30000657, Integer(rows[61001146].Values[6]));

        var locations = Rows(await service.GetMultiLocationsEx(Call("GetMultiLocationsEx", [61001146, 60014861], session)),
            ["locationID", "locationName", "solarSystemID", "x", "y", "z", "locationNameID"]);
        Assert.Equal("S-E6ES III", WireText(locations[0][1]));
        Assert.Equal(30000657, Integer(locations[0][2]));
        Assert.Equal(new PyReal(-102478848000), locations[0][3]);
        Assert.Equal("JZV-F4 V - Moon 1", WireText(locations[1][1]));
        Assert.Equal(new PyReal(3836281282560), locations[1][5]);
    }

    [Fact]
    public async Task Average_market_prices_answer_each_sold_type_with_its_average_and_leave_unsold_types_out()
    {
        IReadOnlyDictionary<long, decimal> sales = new Dictionary<long, decimal> { [34] = 10m, [36] = 13.2m };
        var service = new ConfigService(null!, null!, null!, null!, _ => Task.FromResult(sales));

        var value = Assert.IsType<PyDict>(await service.GetAverageMarketPrices(new ServiceCall
        {
            Method = "GetAverageMarketPrices",
            Args = [],
            Session = new ClientSession(),
        }));
        Assert.Equal([34L, 36L], value.Entries.Select(entry => Integer(entry.Key)).ToArray());
        var entry = Fields((PyObject)value.Entries[1].Value);
        Assert.Equal(13.2d, Assert.IsType<PyReal>(entry["averagePrice"]).Value);
        Assert.Same(PyNone.Instance, entry["adjustedPrice"]);
    }

    private static async Task SeedCorporationsAsync(NpgsqlDataSource source, string schema)
    {
        await using var seed = source.CreateCommand($"""
            INSERT INTO {schema}.owner_names(owner_id,name_key,ticker_key)
            VALUES (1400000001,'test corporation','test-corp'),
                   (1500000001,'test alliance','test-alliance'),
                   (1500000002,'deleted alliance','deleted-alliance');
            INSERT INTO {schema}.corporations(
                id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,lp_tax_rate,
                description,url,member_limit,created_ms)
            VALUES (1400000001,'Test Corporation','TST',1,1,60000004,30000142,0,0,'','',10,0);
            INSERT INTO {schema}.alliances(
                id,name,short_name,description,url,executor_corporation_id,creator_corporation_id,
                creator_character_id,created_ms,founding_key,deleted)
            VALUES (1500000001,'Test Alliance','TAL','', '',1400000001,1400000001,1,0,'test-live',false),
                   (1500000002,'Deleted Alliance','DEL','', '',1400000001,1400000001,1,0,'test-deleted',true);
            """);
        await seed.ExecuteNonQueryAsync();
    }

    private static Station Station(long id, long ownerId, int systemId) =>
        new(id, 1531, $"Station {id}", ownerId, $"Owner {ownerId}", null, "", 0, 0,
            systemId, $"System {systemId}", 1, "Constellation", 1, "Region", 0.5, 0, 0);

    private static Dictionary<string, PyValue> Fields(PyObject value) =>
        Assert.IsType<PyDict>(value.Args).Entries.ToDictionary(
            entry => Assert.IsType<PyStr>(entry.Key).Value,
            entry => entry.Value,
            StringComparer.Ordinal);

    [ConfigServicePgFact]
    public async Task Client_cache_prime_rpc_shapes_cover_all_four_empires()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        CharacterNames.EnsureUnicodeSupport();
        var charactersSchema = $"cc_{Guid.NewGuid():N}"[..20];
        var corporationsSchema = $"cc_corp_{Guid.NewGuid():N}"[..20];
        var inventorySchema = $"cc_inv_{Guid.NewGuid():N}"[..20];
        try
        {
            await PgCharacterStore.MigrateAsync(source, charactersSchema);
            await CorporationStore.MigrateAsync(source, corporationsSchema);
            await Eve.Inventory.PgItemStore.MigrateAsync(source, inventorySchema);
            var items = new Eve.Inventory.PgItemStore(source, inventorySchema);
            var characters = new PgCharacterStore(source, charactersSchema);
            long characterId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                characterId = await characters.InsertAsync(connection, transaction,
                    new NewCharacter(1, "Config Cache Pilot", 1, 1, 1, 10, 35, 1373,
                        1000006, 500001, 60015249, 30100032, 20010001, 10001004, null, null));
                await transaction.CommitAsync();
            }

            // the NPC corporations are the SDE's npcCorporations, seeded the way the host seeds them at startup
            var sde = new SdeReader(source);
            var corporations = new CorporationStore(source, characters, null!, null!, null!, () => 0, corporationsSchema);
            await corporations.SeedNpcAsync(sde);
            var stations = await StationCatalog.LoadAsync(sde);
            var solarSystems = await SolarSystemCatalog.LoadAsync(sde);
            var dogma = await Eve.Dogma.DogmaStatic.LoadAsync(sde);
            var service = new ConfigService(characters, corporations, stations, solarSystems, items: items, dogma: dogma);
            var session = new ClientSession { SessionId = 1, ClientId = 2, CharacterId = characterId };
            long ownedShipId, foreignShipId;
            await using (var itemConnection = await source.OpenConnectionAsync())
            await using (var itemTransaction = await itemConnection.BeginTransactionAsync())
            {
                ownedShipId = await items.CreateAsync(itemConnection, itemTransaction,
                    new Eve.Inventory.NewItem(596, characterId, 60015249, 4, 1, true, "Cache Ship"));
                foreignShipId = await items.CreateAsync(itemConnection, itemTransaction,
                    new Eve.Inventory.NewItem(596, characterId + 1, 60015249, 4, 1, true, "Private Ship"));
                await itemTransaction.CommitAsync();
            }
            var dynamicRows = Rows(await service.GetMultiLocationsEx(Call("GetMultiLocationsEx", [ownedShipId, foreignShipId], session)),
                ["locationID", "locationName", "solarSystemID", "x", "y", "z", "locationNameID"]);
            var dynamicRow = Assert.Single(dynamicRows);
            Assert.Equal(ownedShipId, Integer(dynamicRow[0]));
            Assert.Equal("Cache Ship", Assert.IsType<PyWString>(dynamicRow[1]).Value);
            Assert.Equal(30100032, Integer(dynamicRow[2]));

            long[] corporationIds = [1000002, 1000006, 1000046, 1000063, 1000094];
            var ownerResult = await service.GetMultiOwnersEx(Call("GetMultiOwnersEx", [characterId, .. corporationIds], session));
            var owners = Rows(ownerResult,
                ["ownerID", "ownerName", "typeID", "gender", "ownerNameID"]);
            Assert.Equal(corporationIds.Length + 1, owners.Length);
            Assert.Equal(1373, Integer(owners.Single(row => Integer(row[0]) == characterId)[2]));
            foreach (var id in corporationIds)
            {
                var row = owners.Single(item => Integer(item[0]) == id);
                Assert.Equal(2, Integer(row[2]));
                Assert.False(string.IsNullOrWhiteSpace(Text(row[1])));
            }

            var tickerResult = await service.GetMultiCorpTickerNamesEx(Call("GetMultiCorpTickerNamesEx", corporationIds, session));
            var tickers = Rows(tickerResult,
                ["corporationID", "tickerName", "shape1", "shape2", "shape3", "color1", "color2", "color3"]);
            Assert.Equal(corporationIds.Length, tickers.Length);
            Assert.All(tickers, row => Assert.NotEqual("CORP", Text(row[1])));

            (long Station, int System)[] locations =
            [
                (60000004, 30002780), (60004480, 30003413),
                (60006100, 30002228), (60009034, 30002706),
            ];
            var requestedLocations = new long[] { 0L }.Concat(locations.SelectMany(location => new long[] { location.Station, location.System })).ToArray();
            var locationResult = await service.GetMultiLocationsEx(Call("GetMultiLocationsEx", requestedLocations, session));
            var locationRows = Rows(locationResult,
                ["locationID", "locationName", "solarSystemID", "x", "y", "z", "locationNameID"]);
            Assert.Equal(requestedLocations.Length, locationRows.Length);
            Assert.Equal(PyNone.Instance, locationRows.Single(row => Integer(row[0]) == 0)[6]);
            foreach (var (stationId, systemId) in locations)
            {
                var station = locationRows.Single(row => Integer(row[0]) == stationId);
                Assert.Equal(systemId, Integer(station[2]));
                Assert.DoesNotContain("Station ", Assert.IsType<PyWString>(station[1]).Value, StringComparison.Ordinal);
                var system = locationRows.Single(row => Integer(row[0]) == systemId);
                Assert.Equal(systemId, Integer(system[2]));
                Assert.DoesNotContain("System ", Assert.IsType<PyWString>(system[1]).Value, StringComparison.Ordinal);
            }
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {charactersSchema} CASCADE; DROP SCHEMA IF EXISTS {corporationsSchema} CASCADE; DROP SCHEMA IF EXISTS {inventorySchema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [ConfigServicePgFact]
    public async Task Alliance_short_names_return_a_client_rowset_and_ignore_deleted_or_unknown_ids()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = $"cfg_alliance_{Guid.NewGuid():N}"[..20];
        try
        {
            await CorporationStore.MigrateAsync(source, schema);
            await using (var seed = source.CreateCommand($"""
                INSERT INTO {schema}.owner_names(owner_id,name_key,ticker_key)
                VALUES (1400000001,'test corporation','test-corp'),
                       (1500000001,'test alliance','test-alliance'),
                       (1500000002,'deleted alliance','deleted-alliance');
                INSERT INTO {schema}.corporations(
                    id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,lp_tax_rate,
                    description,url,member_limit,created_ms)
                VALUES (1400000001,'Test Corporation','TST',1,1,60000004,30000142,0,0,'','',10,0);
                INSERT INTO {schema}.alliances(
                    id,name,short_name,description,url,executor_corporation_id,creator_corporation_id,
                    creator_character_id,created_ms,founding_key,deleted)
                VALUES (1500000001,'Test Alliance','TAL','', '',1400000001,1400000001,1,0,'test-live',false),
                       (1500000002,'Deleted Alliance','DEL','', '',1400000001,1400000001,1,0,'test-deleted',true);
                """))
                await seed.ExecuteNonQueryAsync();

            var store = new CorporationStore(source, null!, null!, null!, null!, () => 0, schema);
            var service = new ConfigService(null!, store, null!, null!);
            Assert.True(((Eve.Services.IService)service).HasMethod("GetMultiAllianceShortNamesEx"));

            var value = await service.GetMultiAllianceShortNamesEx(
                Call("GetMultiAllianceShortNamesEx", [1500000001, 1500000002, 1500000003, 1500000001], new ClientSession()));
            var rows = Rows(value, ["allianceID", "shortName"]);
            var row = Assert.Single(rows);
            Assert.Equal(1500000001, Integer(row[0]));
            Assert.Equal("TAL", Text(row[1]));

            // No row for the ids that are deleted or unknown: the reply is still the (header, rows) tuple the client's Prime unpacks
            // (cfg.py:584-598), an empty list would raise in _Prime (cfg.py:591-592).
            var empty = await service.GetMultiAllianceShortNamesEx(
                Call("GetMultiAllianceShortNamesEx", [1500000002, 1500000003], new ClientSession()));
            Assert.Empty(Rows(empty, ["allianceID", "shortName"]));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    private static ServiceCall Call(string method, IReadOnlyList<long> ids, ClientSession session) =>
        new()
        {
            Method = method,
            Args = [PyList.Of(ids.Select(id => (PyValue)new PyInt(id)).ToArray())],
            Session = session,
        };

    private static IReadOnlyList<PyValue>[] Rows(PyValue value, IReadOnlyList<string> expectedHeader)
    {
        var tupleSet = Assert.IsType<PyTuple>(value);
        var header = Assert.IsType<PyTuple>(tupleSet.Items[0]).Items.Select(Text).ToArray();
        Assert.Equal(expectedHeader, header);
        return Assert.IsType<PyTuple>(tupleSet.Items[1]).Items
            .Select(item => (IReadOnlyList<PyValue>)Assert.IsType<PyTuple>(item).Items)
            .ToArray();
    }

    private static long Integer(PyValue value) => Assert.IsType<PyInt>(value).Value;
    private static string Text(PyValue value) => Assert.IsType<PyStr>(value).Value;
    [Fact]
    public async Task Multi_owner_prime_accepts_501_unbatched_client_ids()
    {
        const int count = 501;
        var ids = Enumerable.Range(0, count).Select(index => 3_000_000L + index).ToArray();
        var agentOwners = ids.ToDictionary(id => id, id => new AgentOwnerInfo($"Agent {id}", id % 2));
        var service = new ConfigService(null!, null!, null!, null!, agentOwners: agentOwners);

        var rows = Rows(await service.GetMultiOwnersEx(Call("GetMultiOwnersEx", ids, new ClientSession())),
            ["ownerID", "ownerName", "typeID", "gender", "ownerNameID"]);

        Assert.Equal(count, rows.Length);
        Assert.Equal(ids[0], Integer(rows[0][0]));
        Assert.Equal(ids[^1], Integer(rows[^1][0]));
    }

}
