using Eve.Characters;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterInfo;
using Eve.Universe;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public void Combat_log_cursor_selects_older_matching_kill_ids_without_repeating_the_boundary()
    {
        var table = System.Text.Json.Nodes.JsonNode.Parse("""
            {"pending":{"23":{"victimCharacterID":4}},
             "records":{"3000000001":{"victimCharacterID":4},"99":{"victimCharacterID":4},
                        "98":{"victimCharacterID":5,"finalCharacterID":4},"333":{"victimCharacterID":5},
                        "23":{"victimCharacterID":5,"finalCharacterID":4},
                        "12":{"victimCharacterID":5,"finalCharacterID":4}}}
            """)!.AsObject();
        long[] Page(long before) => CharacterServicesComposition.RecentShipKillmailPage(table, 4, 2, before)
            .Cast<PyPackedRow>().Select(row => (long)JsSemantics.NumberValue(row.Fields().Single(field => field.Key == "killID").Value)).ToArray();
        Assert.Equal([3000000001L, 99L, 98L, 23L], Page(0));
        Assert.Equal([23L, 12L], Page(98));
        Assert.Equal([12L], Page(23));
        Assert.Empty(Page(12));
    }

    [Fact]
    public void Character_killmail_rows_keep_client_column_types_and_nulls_after_marshal_round_trip()
    {
        const long characterId = 900201;
        const long killTime = 133987654321000000;
        var table = System.Text.Json.Nodes.JsonNode.Parse("""
            {"records":{
              "123456":{
                "killID":123456,"solarSystemID":30000142,"victimCharacterID":900202,
                "victimCorporationID":1000123,"victimAllianceID":null,"victimFactionID":null,
                "victimShipTypeID":587,"finalCharacterID":900201,"finalCorporationID":98000001,
                "finalAllianceID":null,"finalFactionID":null,"finalShipTypeID":587,
                "finalWeaponTypeID":2488,"killBlob":"<doc/>","killTime":133987654321000000,
                "victimDamageTaken":321,"finalSecurityStatus":-0.5,"finalDamageDone":321,
                "moonID":null,"warID":null,"iskLost":123.45,"bountyClaimed":null,
                "loyaltyPoints":null,"iskDestroyed":45.67,"killRightSupplied":null,
                "items":[],"attackers":[],"killmailID":123456,"killmailTime":1699999999999
              },
              "123455":{"killID":123455,"victimCharacterID":900201,"victimCorporationID":98000001}
            }}
            """)!.AsObject();

        var response = CharacterServicesComposition.RecentShipKillmailPage(table, characterId, 25, 0);
        var decoded = Assert.IsType<PyList>(MarshalCodec.DecodeExact(MarshalCodec.Encode(new PyList(response))));
        var rows = decoded.Items.Select(Assert.IsType<PyPackedRow>).ToArray();
        Assert.Equal(2, rows.Length);
        var row = rows[0];
        var fields = row.Fields().ToDictionary(field => field.Key, field => field.Value);

        Assert.Equal(
            ["killID", "solarSystemID", "victimCharacterID", "victimCorporationID", "victimAllianceID",
             "victimFactionID", "victimShipTypeID", "finalCharacterID", "finalCorporationID", "finalAllianceID",
             "finalFactionID", "finalShipTypeID", "finalWeaponTypeID", "killBlob", "killTime", "victimDamageTaken",
             "finalSecurityStatus", "finalDamageDone", "moonID", "warID", "iskLost", "bountyClaimed",
             "loyaltyPoints", "iskDestroyed", "killRightSupplied"],
            row.Columns.Select(column => column.Name));
        Assert.Equal(
            [3L, 3L, 3L, 3L, 3L, 3L, 3L, 3L, 3L, 3L, 3L, 3L, 3L, 130L, 64L, 3L, 5L, 3L, 3L, 3L, 6L, 6L, 3L, 6L, 3L],
            row.Columns.Select(column => column.DbType));
        Assert.Equal(new PyInt(123456), fields["killID"]);
        Assert.Equal(new PyInt(900201), fields["finalCharacterID"]);
        Assert.Equal(new PyWString("<doc/>"), fields["killBlob"]);
        Assert.Equal(
            new System.Numerics.BigInteger(killTime),
            new System.Numerics.BigInteger(
                Assert.IsType<PyBigUnsigned>(fields["killTime"]).Bytes,
                isUnsigned: true,
                isBigEndian: false));
        Assert.Equal(new PyInt(321), fields["finalDamageDone"]);
        Assert.Equal(new PyReal(-0.5), fields["finalSecurityStatus"]);
        Assert.Equal(new PyReal(123.45), fields["iskLost"]);
        Assert.Equal(new PyReal(45.67), fields["iskDestroyed"]);
        Assert.Equal(new PyInt(900202), fields["victimCharacterID"]);
        Assert.Same(PyNone.Instance, fields["bountyClaimed"]);
        Assert.Same(PyNone.Instance, fields["loyaltyPoints"]);

        var lossFields = rows[1].Fields().ToDictionary(field => field.Key, field => field.Value);
        Assert.Equal(new PyInt(900201), lossFields["victimCharacterID"]);
        Assert.Same(PyNone.Instance, lossFields["finalCharacterID"]);
        Assert.Same(PyNone.Instance, lossFields["killBlob"]);
    }

    [Fact]
    public void Character_recent_kill_pages_exclude_npc_ship_victims()
    {
        const long characterId = 900201;
        var table = System.Text.Json.Nodes.JsonNode.Parse("""
            {"records":{
              "123457":{"killID":123457,"victimCharacterID":null,"victimCorporationID":1000123,"finalCharacterID":900201},
              "123456":{"killID":123456,"victimCharacterID":900202,"finalCharacterID":900201}
            }}
            """)!.AsObject();

        var rows = CharacterServicesComposition.RecentShipKillmailPage(table, characterId, 25, 0);

        var row = Assert.IsType<PyPackedRow>(Assert.Single(rows));
        Assert.Equal(new PyInt(123456), row.Fields().Single(field => field.Key == "killID").Value);
    }

    [Fact]
    public async Task Char_mgr_recent_kills_returns_client_filter_fields_over_the_registered_host_route()
    {
        const long characterId = 900201;
        var character = new Character(
            characterId, 1, "Killmail Pilot", 1, 2, 3, 4, 5, 1373, 1000006, 500001, null,
            60015249, 60015249, 30100032, 20010001, 10001004, null,
            new DateTimeOffset(2021, 2, 3, 4, 5, 6, TimeSpan.Zero), null, null);
        var killmail = Py.KeyVal(
            ("killID", new PyLong(123456)),
            ("finalCharacterID", new PyLong(characterId)),
            ("victimCharacterID", new PyLong(900202)));
        (long CharacterId, int PageSize, long StartIndex)? requestedPage = null;
        var service = new CharMgrService(
            characters: null!,
            homeStations: null!,
            readRecentShipKillmailPage: (id, pageSize, startIndex, _) =>
            {
                requestedPage = (id, pageSize, startIndex);
                return ValueTask.FromResult<IReadOnlyList<PyValue>>([killmail]);
            },
            readCharacterDescription: (_, _) => ValueTask.FromResult<string?>(null),
            writeCharacterDescription: (_, _, _) => ValueTask.CompletedTask,
            readCharacterSecurityStatus: (_, _) => ValueTask.FromResult(0d),
            readCharacterById: (id, _) =>
                ValueTask.FromResult<Character?>(id == characterId ? character : null));

        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session => session.CharacterId = characterId);
        using var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        var rows = Assert.IsType<PyList>(await CallOverHost(
            front, open, 1, "charMgr", "GetRecentShipKillsAndLosses",
            Py.Tuple(new PyInt(40), PyNone.Instance)));
        var row = Assert.IsType<PyObject>(Assert.Single(rows.Items));
        Assert.Equal(new PyLong(characterId), RpcCoverageWireField(row, "finalCharacterID"));
        Assert.Equal(new PyLong(900202), RpcCoverageWireField(row, "victimCharacterID"));
        Assert.Equal((characterId, 25, 0L), requestedPage);
    }
}
