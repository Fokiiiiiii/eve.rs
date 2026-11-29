using Eve.Corporations;
using Eve.Host;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Domain_and_argument_refusals_reach_the_client_while_unexpected_errors_are_logged()
    {
        var problems = new List<(string Message, Exception? Error)>();
        Start(
            configure: registry => registry.Register(new SweepFailureService()),
            onProblem: (message, error) => problems.Add((message, error)),
            sessionOpened: session => session.CharacterId = 42);
        using var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        async Task<Send> Call(int id, string service, string method, params PyValue[] args)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.Call(open, id, service, method, args))));
            return Assert.IsType<Send>(await front.ReceiveAsync());
        }

        var denied = await Call(1, "sweepFailureSvc", "Denied");
        AssertWrappedError(denied, MachoErrors.UserErrorClass, "CrpAccessDenied");
        AssertWrappedError(denied, MachoErrors.UserErrorClass, "UI/Corporations/AccessRestrictions/InsufficientRoles");
        AssertWrappedError(await Call(2, "sweepFailureSvc", "NameRequired"), MachoErrors.UserErrorClass, "EnterCorporationName");
        AssertWrappedError(await Call(3, "calendarMgr", "DeleteEvent"), MachoErrors.UserErrorClass,
            "Calendar RPC expected an integer argument.");
        AssertWrappedError(await Call(4, "tourneyMgr", "BanShip"), MachoErrors.UserErrorClass,
            "Invalid tournament ban submission.");
        Assert.Empty(problems);

        var unexpected = await Call(5, "sweepFailureSvc", "Unexpected");
        AssertWrappedError(unexpected, MachoErrors.RuntimeErrorClass, "sweepFailureSvc.Unexpected");
        Assert.IsType<ArgumentException>(Assert.Single(problems).Error);
    }

    private sealed class SweepFailureService : IService
    {
        public string Name => "sweepFailureSvc";
        public bool HasMethod(string method) => method is "Denied" or "NameRequired" or "Unexpected";
        public ValueTask<PyValue> CallAsync(ServiceCall call) => throw (call.Method switch
        {
            "Denied" => (Exception)new CorporationError("CORPORATION_ACCESS_DENIED"),
            "NameRequired" => new CorporationError("CORPORATION_NAME_REQUIRED"),
            _ => new ArgumentException("Unexpected internal argument error."),
        });
    }
}
