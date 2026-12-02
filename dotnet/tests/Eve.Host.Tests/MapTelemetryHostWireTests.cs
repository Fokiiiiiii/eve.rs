using System.Text;
using System.Text.Json.Nodes;
using Eve.Data;
using Eve.GameStore;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Station;
using Eve.Ships;
using Npgsql;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task Cross_system_clone_jump_adds_a_visit_without_adding_a_stargate_jump()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var account = await rig.CreateAccountAsync();
        var character = await rig.CreateCharacterAsync();
        var capsule = await GiveItemAsync(rig, character, CharacterShips.CapsuleTypeId, rig.Station, 4, singleton: true);
        await SetShipAsync(rig, character, capsule);
        await FundAsync(rig, character, 1_000_000m);

        var session = new ClientSession(new RecordingPacketSink()) { SessionId = 55_001, ClientId = 55_002, UserId = account };
        var characters = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("charUnboundMgr"));
        Assert.IsType<PyNone>(await CallAsync(characters, "SelectCharacterID", session, new PyLong(character)));
        var origin = session.GetInt("solarsystemid2");
        Assert.NotNull(origin);
        var stations = await Eve.Universe.StationCatalog.LoadAsync(new Eve.Sde.SdeReader(rig.Source));
        var destination = stations.All.OrderBy(station => station.Id).First(station => station.SolarSystemId != origin);
        var target = await rig.AddCloneAsync(character, destination.Id, "station", "Map test clone", []);
        var clones = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("jumpCloneSvc"));
        Assert.IsType<PyNone>(await BoundAsync(clones, session, "CloneJump",
            new PyLong(destination.Id), new PyLong(target), new PyReal(900_000), PyBool.False));

        var map = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("map"));
        var visits = Assert.IsType<PyList>(Field(await CallAsync(map, "GetSolarSystemVisits", session), "lines"));
        Assert.Contains(visits.Items, row => row is PyTuple tuple &&
            tuple.Items[1].Equals(new PyInt(destination.SolarSystemId)) && tuple.Items[2].Equals(new PyInt(1)));

        var response = Assert.IsType<PyObject>(await CallAsync(map, "GetHistory", session, new PyInt(1), new PyInt(1)));
        var payload = Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(response.Args).Items[1]);
        Assert.Empty(Assert.IsType<PyList>(Field(Assert.IsType<PyObject>(payload.Decoded), "lines")).Items);
    }

    [PgFact]
    public async Task Visited_systems_survive_logoff_and_only_the_deleted_characters_history_is_purged()
    {
        var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(pgUrl));
        var schema = "map_visits_" + Guid.NewGuid().ToString("N");
        await using var store = new PersistenceStore(source, schema);
        const long firstId = 90_001, secondId = 90_002, system = 30_000_142;
        const long now = 1_790_646_377_000;
        try
        {
            await store.EnsureSchemaAsync();
            await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, "map-visits");
            await using var cache = new GameStoreCache(store, owner,
                new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
            await cache.LoadAsync("mapTelemetry");
            var telemetry = new MapTelemetry(cache, () => now);
            var first = new ClientSession { CharacterId = firstId };
            first.Set("solarsystemid2", new PyInt(system));
            var second = new ClientSession { CharacterId = secondId };
            second.Set("solarsystemid2", new PyInt(system + 1));
            await telemetry.OnCharacterEnteredAsync(first, firstId, CancellationToken.None);
            await telemetry.OnCharacterEnteredAsync(second, secondId, CancellationToken.None);
            await telemetry.OnCharacterLeavingAsync(first, firstId, CancellationToken.None);
            first.ChangeLocally(("solarsystemid2", new PyInt(system + 2)));
            await cache.FlushTableAsync("mapTelemetry");

            IReadOnlyList<PyValue> ReadRows(long id) => Assert.IsType<PyList>(Field(telemetry.ReadVisits(id), "lines")).Items;
            Assert.Equal(new PyInt(system), Assert.IsType<PyTuple>(Assert.Single(ReadRows(firstId))).Items[1]);
            var purge = new CharacterPrivateStatePurge(cache, "agents", "bookmarks", "space");
            await purge.PurgeGameStoreAsync(firstId, CancellationToken.None);

            Assert.Empty(ReadRows(firstId));
            Assert.Equal(new PyInt(system + 1), Assert.IsType<PyTuple>(Assert.Single(ReadRows(secondId))).Items[1]);
            var persisted = await store.LoadTableAsync("mapTelemetry");
            Assert.Null(persisted["visitsByCharacterID"]!["90001"]);
            Assert.NotNull(persisted["visitsByCharacterID"]!["90002"]);
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Map_npc_kill_is_visible_after_commit_and_after_restarting_the_host()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        const int system = 30_000_142;
        var now = rig.NowUnixMs;
        var kill = new Eve.Services.Space.ShipKillmailEvent(null, 1_000_016, 0, 0, 2_800_000_002,
            16981, system, now, 1, 0, [], [], 0m);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await rig.Events.PublishOnceInTransactionAsync(connection, tx, Eve.Services.Space.ShipKillmailEvent.Topic,
                kill, $"ship:{kill.ShipId}");
            await tx.CommitAsync();
        }

        async Task<IReadOnlyList<PyValue>> Rows()
        {
            var map = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("map"));
            var response = Assert.IsType<PyObject>(await CallAsync(map, "GetHistory", new ClientSession(),
                new PyInt(3), new PyInt(1)));
            var payload = Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(response.Args).Items[1]);
            return Assert.IsType<PyList>(Field(Assert.IsType<PyObject>(payload.Decoded), "lines")).Items;
        }
        var rows = await Rows();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (rows.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            rows = await Rows();
        }
        var expected = Py.Tuple(new PyInt(system), new PyInt(1), new PyInt(1), new PyInt(0));
        Assert.Equal(expected, Assert.Single(rows));
        await rig.RestartAsync();
        Assert.Equal(expected, Assert.Single(await Rows()));
    }

    [PgFact]
    public async Task Map_agent_ranks_use_incoming_raw_standings_for_the_selected_character()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        const long character = 90_001;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {rig.RelationsSchema}.relations (kind, subject, object, value, since_ms, updated_ms)
            VALUES ('standing', 500001, $1, -2, 1, 1), ('standing', 1000001, $1, 5, 1, 1),
                   ('standing', 3000001, $1, 1, 1, 1), ('standing', $1, 3000002, 8, 1, 1)
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = character });
        await command.ExecuteNonQueryAsync();
        var map = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("map"));
        var result = await CallAsync(map, "GetMyExtraMapInfoAgents", new ClientSession { CharacterId = character });
        var rows = Assert.IsType<PyList>(Field(result, "lines")).Items;
        Assert.Collection(rows,
            row => Assert.Equal(Py.Tuple(new PyInt(500001), new PyReal(-0.2)), row),
            row => Assert.Equal(Py.Tuple(new PyInt(1000001), new PyReal(0.5)), row),
            row => Assert.Equal(Py.Tuple(new PyInt(3000001), new PyReal(0.1)), row));
    }
}

public partial class HostServerTests
{
    [Fact]
    public void Map_jump_history_keeps_a_quiet_destination_during_busy_traffic_until_the_exact_cutoff()
    {
        var state = MapTelemetryState.Empty();
        var now = FixedNowMs;
        state["jumpEvents"] = new JsonArray(new JsonObject { ["atMs"] = now - 3_600_000, ["toSolarSystemID"] = 1 });
        MapTelemetryState.MigrateJumpEvents(state, now);
        MapTelemetryState.MigrateJumpEvents(state, now);
        for (var i = 0; i < 10_000; i++)
            MapTelemetryState.RecordJump(state, 1, 3, 2, now - i);

        var reloaded = JsonNode.Parse(state.ToJsonString())!.AsObject();
        IReadOnlyList<PyValue> Rows(long end) => Assert.IsType<PyList>(WireField(
            Assert.IsType<PyObject>(MapTelemetryState.JumpHistory(reloaded, 1, end)), "lines")).Items;
        var rows = Rows(now);
        Assert.Equal(2, rows.Count);
        AssertTuple(Assert.IsType<PyTuple>(rows[0]), new PyInt(1), new PyInt(1), new PyInt(0), new PyInt(0));
        AssertTuple(Assert.IsType<PyTuple>(Assert.Single(Rows(now + 1))),
            new PyInt(2), new PyInt(10_000), new PyInt(0), new PyInt(0));
    }

    [Fact]
    public void Map_kill_history_separates_npc_entities_player_ships_and_capsules()
    {
        var now = FixedNowMs;
        var history = MapTelemetryState.KillHistory(
            [new(1, 10, 0, 0, now), new(1, 20, 100, 0, now), new(1, 30, 100, 0, now),
             new(1, 10, 100, 0, now), new(1, 40, 0, 0, now)],
            3, new Dictionary<long, int> { [10] = 11, [20] = 6, [30] = 6, [40] = 65 },
            new HashSet<long> { 30 }, new HashSet<long>());
        var rows = Assert.IsType<PyList>(WireField(Assert.IsType<PyObject>(history), "lines"));
        AssertTuple(Assert.IsType<PyTuple>(Assert.Single(rows.Items)),
            new PyInt(1), new PyInt(2), new PyInt(1), new PyInt(1));
    }

    [Fact]
    public void Map_kill_index_reads_only_the_window_and_prefers_committed_records()
    {
        var now = FixedNowMs;
        var index = new MapKillHistory();
        JsonObject Row(long at, int system) => new() { ["killTime"] = at, ["solarSystemID"] = system };
        var store = new JsonObject
        {
            ["pending"] = new JsonObject { ["1"] = Row(now, 2), ["2"] = Row(now, 3) },
            ["records"] = new JsonObject { ["1"] = Row(now - 86_400_001, 4), ["2"] = Row(now - 3_600_001, 5) }
        };
        index.Load(store, now);
        Assert.Empty(index.During(1, now));
        Assert.Equal(5, Assert.Single(index.During(24, now)).SystemId);
        var kill = new MapKill(6, 10, 0, 0, now);
        index.Record(3, kill, now);
        index.Record(3, kill, now);
        Assert.Equal(kill, Assert.Single(index.During(1, now)));
        Assert.Empty(index.During(24, now + 86_400_001));
    }

    [Fact]
    public async Task Map_beacon_membership_is_read_once_for_distinct_active_public_owners()
    {
        var now = FixedNowMs;
        var calls = 0;
        var counts = await MapTelemetryState.ActiveBeaconCountsAsync([
            Deployed(1, "cyno_field", 1, 10, now + 1),
            Deployed(2, "mobile_cyno_beacon", 1, 10, now + 1, now),
            Deployed(3, "cyno_field", 2, 20, now + 1),
            Deployed(4, "cyno_field", 2, 30, now),
            Deployed(5, "mobile_cyno_beacon", 1, 40, now + 2, now + 1),
            Deployed(6, "cyno_field", 32_000_001, 50, now + 1)], now, ids =>
            {
                calls++;
                Assert.Equal(new long[] { 10, 20 }, ids);
                return Task.FromResult<IReadOnlySet<long>>(new HashSet<long> { 10 });
            });
        Assert.Equal(1, calls);
        Assert.Equal(new KeyValuePair<long, int>(1, 2), Assert.Single(counts));
    }

    [Fact]
    public async Task Map_telemetry_and_beacons_keep_client_wire_shapes_through_registered_route()
    {
        const long characterId = 90_001;
        const long systemA = 30_000_142;
        const long systemB = 30_000_143;
        const long ownerId = 99_001;
        var now = FixedNowMs;
        var telemetry = MapTelemetryState.Empty();
        MapTelemetryState.RecordLocation(telemetry, characterId, systemA, now - 1_000);
        MapTelemetryState.RecordLocation(telemetry, characterId, systemA, now - 500);
        MapTelemetryState.RecordLocation(telemetry, characterId, 32_000_050, now - 250);
        MapTelemetryState.RecordJump(telemetry, characterId, systemA, systemB, now);
        MapTelemetryState.RecordLocation(telemetry, characterId, systemB, now);
        MapTelemetryState.RecordJump(telemetry, characterId, systemB, 32_000_050, now);

        var filetime = DateTimeOffset.FromUnixTimeMilliseconds(now).ToFileTime();
        var killmail = new JsonObject
        {
            ["killID"] = 1,
            ["killTime"] = filetime,
            ["solarSystemID"] = systemA,
            ["victimShipTypeID"] = 10,
            ["victimCharacterID"] = characterId,
            ["victimFactionID"] = 500_001,
        };
        var kills = new JsonObject
        {
            ["pending"] = new JsonObject { ["1"] = (JsonObject)killmail.DeepClone() },
            ["records"] = new JsonObject
            {
                ["1"] = killmail,
                ["2"] = new JsonObject
                {
                    ["killID"] = 2, ["killTime"] = filetime, ["solarSystemID"] = systemA,
                    ["victimShipTypeID"] = 11, ["victimFactionID"] = 500_001,
                },
                ["3"] = new JsonObject
                {
                    ["killID"] = 3, ["killTime"] = filetime, ["solarSystemID"] = systemA,
                    ["victimShipTypeID"] = 12, ["victimCharacterID"] = characterId,
                },
                ["4"] = new JsonObject
                {
                    ["killID"] = 4, ["killTime"] = filetime, ["solarSystemID"] = systemA,
                    ["victimShipTypeID"] = 13, ["victimCharacterID"] = characterId,
                },
                ["6"] = new JsonObject
                {
                    ["killID"] = 6, ["killTime"] = filetime, ["solarSystemID"] = systemA,
                    ["victimShipTypeID"] = 14, ["victimFactionID"] = 500_001,
                },
                ["5"] = new JsonObject
                {
                    ["killID"] = 5, ["killTime"] = now - 25L * 60 * 60 * 1000,
                    ["solarSystemID"] = systemA, ["victimShipTypeID"] = 10, ["victimCharacterID"] = characterId,
                },
            },
        };
        var typeCategories = new Dictionary<long, int>
        {
            [10] = 6,
            [11] = 6,
            [12] = 6,
            [13] = 65,
        };
        var capsuleTypes = new HashSet<long> { 12 };
        var killHistory = new MapKillHistory();
        killHistory.Load(kills, now);
        var factionIds = new HashSet<long> { 500_001 };
        var fields = new[]
        {
            Deployed(1, "cyno_field", (int)systemA, ownerId, now + 5_000),
            Deployed(2, "mobile_cyno_beacon", (int)systemA, ownerId, now + 5_000, now - 1),
            Deployed(3, "mobile_cyno_beacon", (int)systemA, ownerId, now + 5_000, now + 1),
            Deployed(4, "cyno_field", (int)systemA, 88_001, now + 5_000),
            Deployed(5, "cyno_field", 32_000_050, ownerId, now + 5_000),
            Deployed(6, "cyno_field", (int)systemA, ownerId, now - 1),
        };
        var fleetOwners = new HashSet<long> { ownerId };

        await using var source = NpgsqlDataSource.Create(
            "Host=127.0.0.1;Port=1;Database=eve;Username=postgres;Timeout=1;Pooling=false");
        var map = new MapService(new Eve.ReadSide.ReadSide(source), () => now)
        {
            ReadDataHook = async call =>
            {
                PyValue? value = call.Method switch
                {
                    "GetHistory" when Number(call.Arg(0)) == 1 =>
                        MapTelemetryState.JumpHistory(telemetry, Number(call.Arg(1)), now),
                    "GetHistory" when Number(call.Arg(0)) is 3 or 5 => MapTelemetryState.KillHistory(
                        killHistory.During(Number(call.Arg(1)), now), Number(call.Arg(0)),
                        typeCategories, capsuleTypes, factionIds),
                    "GetHistory" => MapTelemetryState.HistoryRows([]),
                    "GetSolarSystemVisits" => MapTelemetryState.SolarSystemVisits(
                        telemetry, call.Session.CharacterId ?? 0),
                    "GetBeaconCount" => new PyDict((await MapTelemetryState.ActiveBeaconCountsAsync(fields, now,
                        _ => Task.FromResult<IReadOnlySet<long>>(fleetOwners)))
                        .Select(entry => new KeyValuePair<PyValue, PyValue>(
                            new PyInt(entry.Key), new PyInt(entry.Value))).ToArray()),
                    "GetFacWarZoneInfo" => Py.KeyVal(
                        ("factionID", new PyInt(Number(call.Arg(0)))),
                        ("systemUpgradeLevel", new PyDict([]))),
                    _ => null,
                };
                return value;
            },
        };
        var route = new MapAccessGuardService(
            new IncursionAnomalyService(
                "map",
                _ => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
                (_, _) => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
                fallback: map,
                nowUnixMs: () => now),
            _ => false);

        Start(
            configure: registry => registry.Register(route),
            sessionOpened: session => session.CharacterId = characterId);
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        await front.ReceiveAsync();
        var kwargs = new PyDict([new(new PyStr("machoVersion"), new PyInt(1))]);
        uint callId = 0;

        async Task<PyValue?> Call(string method, params PyValue[] args)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                open, ++callId, "map", method, new PyTuple(args), kwargs))));
            var reply = Assert.IsType<Send>(await front.ReceiveAsync());
            Assert.Equal(MachoMessage.CallRsp, Message(reply));
            return Result(MarshalCodec.Decode(reply.Payload));
        }

        static long Number(PyValue value) => value switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => 0,
        };

        var defaultHistory = CachedRows(Assert.IsType<PyObject>(await Call("GetHistory")));
        Assert.Empty(Assert.IsType<PyList>(WireField(defaultHistory, "lines")).Items);

        var jumps = CachedRows(Assert.IsType<PyObject>(
            await Call("GetHistory", new PyInt(1), new PyInt(24))));
        AssertTuple(
            Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(WireField(jumps, "lines")).Items)),
            new PyInt(systemB), new PyInt(1), new PyInt(0), new PyInt(0));

        var killsByShip = CachedRows(Assert.IsType<PyObject>(
            await Call("GetHistory", new PyLong(3), new PyLong(24))));
        AssertTuple(
            Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(WireField(killsByShip, "lines")).Items)),
            new PyInt(systemA), new PyInt(2), new PyInt(1), new PyInt(1));

        var factionKills = CachedRows(Assert.IsType<PyObject>(
            await Call("GetHistory", new PyInt(5), new PyLong(24))));
        AssertTuple(
            Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(WireField(factionKills, "lines")).Items)),
            new PyInt(systemA), new PyInt(2), new PyInt(1), new PyInt(0));

        var visits = Assert.IsType<PyObject>(await Call("GetSolarSystemVisits"));
        Assert.Equal(
            new[] { "lastDateTime", "solarSystemID", "visits" },
            Assert.IsType<PyList>(WireField(visits, "header")).Items.Select(WireText).ToArray());
        var visitRows = Assert.IsType<PyList>(WireField(visits, "lines")).Items;
        Assert.Equal(2, visitRows.Count);
        AssertTuple(
            Assert.IsType<PyTuple>(visitRows[0]),
            new PyLong(filetime - 5_000_000), new PyInt(systemA), new PyInt(1));
        AssertTuple(
            Assert.IsType<PyTuple>(visitRows[1]),
            new PyLong(filetime), new PyInt(systemB), new PyInt(1));

        var beacons = Assert.IsType<PyDict>(await Call("GetBeaconCount"));
        Assert.Equal(new PyInt(2), Assert.Single(beacons.Entries).Value);
        Assert.Equal(new PyInt(systemA), Assert.Single(beacons.Entries).Key);

        Assert.Same(PyNone.Instance, await Call("GetDeadspaceComplexMap", PyNone.Instance));
        var zone = Assert.IsType<PyObject>(await Call("GetFacWarZoneInfo", new PyLong(500_001)));
        Assert.Equal(new PyInt(500_001), WireField(zone, "factionID"));
    }

    [Fact]
    public async Task Map_inside_abyssal_space_returns_the_reference_user_error_over_host_wire()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=eve;Username=postgres;Timeout=1;Pooling=false");
        var map = new MapService(new Eve.ReadSide.ReadSide(source), () => FixedNowMs);
        var route = new MapAccessGuardService(
            new IncursionAnomalyService(
                "map",
                _ => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
                (_, _) => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
                fallback: map,
                nowUnixMs: () => FixedNowMs),
            session =>
            {
                var systemId = session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;
                return systemId is >= 32_000_001 and <= 32_000_200;
            });
        Start(
            configure: registry => registry.Register(route),
            sessionOpened: session => session.Set("solarsystemid2", new PyInt(32_000_050)));
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        await front.ReceiveAsync();
        var kwargs = new PyDict([new(new PyStr("machoVersion"), new PyInt(1))]);
        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            open, 1, "map", "GetSolarSystemVisits", new PyTuple([]), kwargs))));

        var error = Assert.IsType<Send>(await front.ReceiveAsync());
        Assert.Equal(MachoMessage.ErrorResponse, Message(error));
        var wire = Encoding.Latin1.GetString(error.Payload.Span);
        Assert.Contains("CustomInfo", wire);
        Assert.Contains("info", wire);
        Assert.Contains("The map does not work inside Abyssal Deadspace.", wire);
    }

    private static void AssertTuple(PyTuple actual, params PyValue[] expected)
    {
        Assert.Equal(expected.Length, actual.Items.Count);
        for (var index = 0; index < expected.Length; index++)
            Assert.Equal(expected[index], actual.Items[index]);
    }

    private static DeployedRecord Deployed(
        long id, string kind, int systemId, long ownerId, long expiresAtMs, long activateAtMs = 0) =>
        new(id, kind, systemId, "field", 1, 1, [], 0, ownerId, 0, 0, 0, expiresAtMs, activateAtMs);

    private static PyObject CachedRows(PyObject cached)
    {
        var result = Assert.IsType<PyTuple>(cached.Args).Items;
        return Assert.IsType<PyObject>(Assert.IsType<PySubStream>(result[1]).Decoded);
    }

    private static int Message(Send send) =>
        Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(send.Payload))).Type;
}
