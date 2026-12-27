using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The RPC service's fallback when no structure travel handler is supplied. The live direct jump, ACL, and group/bridge boundary are covered by
/// <see cref="StructureBeaconTravelTests"/>.
/// </summary>
public sealed class StructureTravelTests
{
    public static TheoryData<string> CynoBeaconMethods { get; } =
    [
        "CmdBridgeToStructureBeacon",
        "CmdGroupJumpToStructureBeacon",
        "CmdJumpToStructureBeacon",
    ];

    [Theory]
    [MemberData(nameof(CynoBeaconMethods))]
    public async Task An_unwired_cyno_beacon_call_fails_internally(string method)
    {
        var service = new StructureTravelRpcService("structureCynoBeaconMgr");
        Assert.True(service.HasMethod(method));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CallAsync(Call(method)).AsTask());
    }

    [Fact]
    public async Task A_wired_cyno_beacon_call_is_answered_by_its_backend_and_not_by_the_unwired_error()
    {
        var expected = new PyInt(1);
        var service = new StructureTravelRpcService("structureCynoBeaconMgr", _ => ValueTask.FromResult<PyValue>(expected));

        Assert.Same(expected, await service.CallAsync(Call("CmdJumpToStructureBeacon")));
    }

    [Fact]
    public void The_cyno_beacon_service_name_is_the_one_the_client_calls()
    {
        Assert.Equal("structureCynoBeaconMgr", new StructureTravelRpcService("structureCynoBeaconMgr").Name);
    }

    private static ServiceCall Call(string method) => new()
    {
        Method = method,
        Args = [new PyLong(123), new PyLong(30_000_142)],
        Session = new ClientSession(),
    };

}
