using Eve.Identity;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host.Tests;

/// <summary>A new account is Omega until 2100, the stored end time is the answer of every path, and an operator's earlier end lapses it.</summary>
public class SubscriptionTransitionsTests
{
    private const long Now = 1_700_000_000_000L;

    private sealed class Packets : IPacketSink
    {
        public List<string> Sent { get; } = [];
        public List<string> Notifications { get; } = [];

        public void Send(PyValue packet)
        {
            Sent.Add(Convert.ToHexStringLower(MarshalCodec.Encode(packet)));
            if (packet is not PyObject outer)
                return;
            var state = ((PyTuple)outer.Args).Items;
            if (state[0] is not PyInt { Value: MachoMessage.Notification })
                return;
            var address = ((PyTuple)((PyObject)state[2]).Args).Items;
            if (JsSemantics.StringValue(address[1]) is { } name)
                Notifications.Add(name);
        }

        public bool Announced(string notification) =>
            Sent.Any(packet => packet.Contains(Convert.ToHexStringLower(System.Text.Encoding.ASCII.GetBytes(notification)), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_account_is_stored_until_2100_and_an_operator_lapse_is_announced_to_its_session()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var login = await directory.LoginAsync(new LoginAttempt("newbie", new byte[] { 1 }, "en", "127.0.0.1"), CancellationToken.None);
        var accountId = Assert.IsType<LoggedIn>(login).AccountId;
        Assert.Equal(SubscriptionPolicy.NewAccountSubscriptionEnd, directory.SubscriptionEndsAt(accountId));

        var store = new AccountOmegaStore(directory);
        var omega = new OmegaLicenses(store, () => Now);
        var subscriptions = CoreServices.Create(store, () => Now).Single(service => service.Name == "subscriptionMgr");
        var sink = new Packets();
        var session = new ClientSession(sink) { SessionId = 9 };
        session.Set("userid", new PyLong(accountId));

        Assert.Equal(new PyInt(1), await subscriptions.CallAsync(new ServiceCall { Method = "GetCloneGrade", Args = [], Session = session }));
        Assert.Empty(sink.Sent);

        SubscriptionTransitions.SetSubscriptionEnd(
            directory, omega, [session], accountId, DateTimeOffset.FromUnixTimeMilliseconds(1_600_000_000_000L),
            new Eve.Host.PublicGateway.NoticeHub());

        Assert.True(sink.Announced("OnSubscriptionChangedServer"));
        Assert.True(sink.Announced("OnSubscriptionTimeUpdateServer"));
        Assert.Equal(new[] { "OnSubscriptionTimeUpdateServer", "OnSubscriptionChangedServer" }, sink.Notifications);
        Assert.False(omega.Resolve(new PyLong(accountId)).HasLicense);
        Assert.Equal(new PyInt(0), await subscriptions.CallAsync(new ServiceCall { Method = "GetCloneGrade", Args = [], Session = session }));
    }

    [Fact]
    public async Task A_subscription_end_change_publishes_a_targeted_user_license_notice()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var accountId = Assert.IsType<LoggedIn>(await directory.LoginAsync(
            new LoginAttempt("gateway-notice-one", new byte[] { 1 }, "en", "127.0.0.1"), CancellationToken.None)).AccountId;
        var otherAccountId = Assert.IsType<LoggedIn>(await directory.LoginAsync(
            new LoginAttempt("gateway-notice-two", new byte[] { 2 }, "en", "127.0.0.1"), CancellationToken.None)).AccountId;
        var now = DateTimeOffset.FromUnixTimeSeconds(4_000_000_000);
        var licenses = new OmegaLicenses(new AccountOmegaStore(directory), () => now.ToUnixTimeMilliseconds());
        var notices = new Eve.Host.PublicGateway.NoticeHub();
        var recipient = notices.Subscribe(accountId);
        var other = notices.Subscribe(otherAccountId);
        var newEnd = DateTimeOffset.FromUnixTimeSeconds(4_102_531_200);

        SubscriptionTransitions.SetSubscriptionEnd(directory, licenses, [], accountId, newEnd, notices);

        Assert.True(recipient.Frames.Reader.TryRead(out var frame));
        Assert.False(other.Frames.Reader.TryRead(out _));
        var envelope = Eve.Host.PublicGateway.ProtoReader.Fields(frame!.AsMemory(5));
        var any = Eve.Host.PublicGateway.ProtoReader.Fields(envelope.Single(field => field.Number == 5).Bytes);
        Assert.Equal("type.evetech.net/eve_public.user.license.api.ExpiryDateExtendedNotice",
            System.Text.Encoding.UTF8.GetString(any.Single(field => field.Number == 1).Bytes.Span));
        var target = Eve.Host.PublicGateway.ProtoReader.Fields(envelope.Single(field => field.Number == 6).Bytes);
        Assert.Equal((ulong)accountId << 1, target.Single(field => field.Number == 3).Scalar); // sint32
    }
}
