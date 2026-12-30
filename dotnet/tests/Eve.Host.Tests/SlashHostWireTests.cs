using Eve.Identity;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Slash_command_is_dispatched_through_the_registered_host_with_macho_version()
    {
        var service = new Eve.Services.Slash.SlashService(
            new Eve.Services.Slash.ShipHealthCommands(null!, null!, () => FixedNowMs));
        Start(
            configure: registry => registry.Register(service),
            strictRpc: true,
            sessionOpened: session => session.Set("accountRole", new PyLong(GameMasterRoles.Gml)));
        var (front, open) = await OpenFrontAsync();
        var kwargs = new PyDict([new(new PyStr("machoVersion"), new PyInt(1))]);

        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            open, 1, "slash", "SlashCmd", new PyTuple([new PyStr("/heal 123456")]), kwargs))));

        var reply = Assert.IsType<Send>(await front.ReceiveAsync());
        Assert.Equal("Select a character before using /heal.", T(Result(MarshalCodec.Decode(reply.Payload))));
    }


    [Fact]
    public async Task Slash_unexpected_failure_is_reported_once_before_a_non_refusal_reply_and_audit_records_it()
    {
        var problems = new List<(string Message, Exception? Error)>();
        Exception? auditFailure = null;
        var service = new Eve.Services.Slash.SlashService(
            new Eve.Services.Slash.ShipHealthCommands(null!, null!, () => FixedNowMs),
            audit: async (_, _, _, action) =>
            {
                try
                {
                    return await action();
                }
                catch (Exception error)
                {
                    auditFailure = error;
                    throw;
                }
            });
        Assert.True(service.TryAdd("failure", (_, _) =>
            throw new InvalidOperationException("Sequence contains no elements.")));
        Start(
            configure: registry => registry.Register(service),
            onProblem: (message, error) => problems.Add((message, error)),
            sessionOpened: session => session.Set("accountRole", new PyLong(GameMasterRoles.Admin)));
        var (front, open) = await OpenFrontAsync();
        var kwargs = new PyDict([new(new PyStr("machoVersion"), new PyInt(1))]);

        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            open, 1, "slash", "SlashCmd", new PyTuple([new PyStr("/failure")]), kwargs))));

        var reply = Assert.IsType<Send>(await front.ReceiveAsync());
        var wire = System.Text.Encoding.ASCII.GetString(reply.Payload.Span);
        Assert.Contains("Command failed. Check its result before retrying.", wire);
        Assert.DoesNotContain("Sequence contains no elements.", wire);
        Assert.Matches(@"^slash\.SlashCmd \[[0-9a-fA-F]+\]: InvalidOperationException: Sequence contains no elements\.$",
            Assert.Single(problems).Message);
        Assert.IsType<InvalidOperationException>(problems[0].Error);
        Assert.IsType<InvalidOperationException>(auditFailure);
    }
}
