using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Station;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Kiring_monochrome_setting_returns_a_boolean_through_the_registered_host_route()
    {
        var service = new KiringMgrService { MonochromeStyleEnabled = true };
        Start(configure: registry => registry.Register(service), strictRpc: true);
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        Assert.Equal(PyBool.True, await HostRpcAsync(front, open, 1, "kiringMgr", "IsMonochromeStyleEnabled"));
        service.MonochromeStyleEnabled = false;
        Assert.Equal(PyBool.False, await HostRpcAsync(front, open, 2, "kiringMgr", "IsMonochromeStyleEnabled"));
    }

    [Fact]
    public async Task Character_selection_indexes_the_map_security_rowset_by_system_before_character_entry()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Timeout=1");
        var service = SecurityMap(source);
        var registry = new ServiceRegistry();
        registry.Register(service);
        var registered = Assert.IsAssignableFrom<IService>(registry.Lookup("map"));
        Assert.True(registered.HasMethod("GetSecurityModifiedSystems"));
        var value = await registered.CallAsync(new ServiceCall
        {
            Session = new ClientSession { UserId = 7 },
            Method = "GetSecurityModifiedSystems",
            Args = [],
        });
        AssertSecurityChanges(MarshalCodec.Decode(MarshalCodec.Encode(value)));
    }

    [Fact]
    public async Task Map_security_modified_systems_returns_the_empty_indexable_client_rowset_through_the_host()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Timeout=1");
        var service = SecurityMap(source);
        Start(configure: registry => registry.Register(service), strictRpc: true);
        var (front, open) = await OpenFrontAsync();
        AssertSecurityChanges(await HostRpcAsync(front, open, 1, "map", "GetSecurityModifiedSystems"));
    }

    private static IService SecurityMap(NpgsqlDataSource source) =>
        new MapAccessGuardService(new IncursionAnomalyService(
            "map",
            _ => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
            (_, _) => ValueTask.FromResult<IReadOnlyList<JsonObject>>([]),
            fallback: new MapService(new Eve.ReadSide.ReadSide(source), () => FixedNowMs),
            nowUnixMs: () => FixedNowMs), _ => false);

    private static void AssertSecurityChanges(PyValue? value)
    {
        var result = Assert.IsType<PyObjectEx>(value);
        Assert.Equal(ObjectExKind.Ex2, result.Kind);
        var header = Assert.IsType<PyTuple>(result.Header).Items;
        Assert.Equal(new PyToken("carbon.common.script.sys.crowset.CRowset"),
            Assert.Single(Assert.IsType<PyTuple>(header[0]).Items));
        var entry = Assert.Single(Assert.IsType<PyDict>(header[1]).Entries);
        Assert.Equal("header", WireText(entry.Key));
        var columns = Descriptor.FromHeader(entry.Value).Columns;
        Assert.Equal(["solarSystemID", "security", "modifiedSecurity"], columns.Select(column => column.Name));
        Assert.Equal([3L, 5L, 5L], columns.Select(column => column.DbType));
        Assert.Empty(result.List);
        Assert.Empty(result.Dict);
    }

    [Fact]
    public async Task Multi_login_blocker_returns_the_boolean_that_gates_character_entry_through_the_host()
    {
        var service = new MultiLoginBlockerService(session =>
            session.CharacterId == 101 ? MultiLoginBlockerService.CloneGradeAlpha : 1);
        var opened = 0;
        Start(configure: registry => registry.Register(service), strictRpc: true, sessionOpened: session =>
        {
            opened++;
            session.UserId = opened;
            session.CharacterId = 100 + opened;
        });

        var firstFront = await Handshaken(await ConnectAsync());
        var firstOpen = Open();
        await firstFront.SendAsync(firstOpen);
        _ = await firstFront.ReceiveAsync();
        var secondFront = await Handshaken(await ConnectAsync());
        var secondOpen = Open();
        await secondFront.SendAsync(secondOpen);
        _ = await secondFront.ReceiveAsync();

        Assert.Same(PyBool.True,
            await HostRpcAsync(firstFront, firstOpen, 1, "multiLoginBlocker", "Login", new PyStr("shared-device")));
        Assert.Same(PyBool.False,
            await HostRpcAsync(secondFront, secondOpen, 1, "multiLoginBlocker", "Login", new PyStr("shared-device")));
    }
}
