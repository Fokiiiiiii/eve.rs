using Eve.Host;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

public sealed class IndustryJobNotificationWireTests
{
    private sealed class Capture : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(3, null)]
    [InlineData(101, 0)]
    public void Industry_job_change_broadcasts_six_client_arguments_to_installer_and_authorized_corporation_sessions(
        int status, int? successfulRuns)
    {
        var sessions = new CharacterSessions();
        var installer = Session(1002, 5001, 0);
        var factoryManager = Session(1003, 5001, 1024);
        var unrelatedMember = Session(1004, 5001, 1);
        sessions.Enter(1002, installer.Session);
        sessions.Enter(1003, factoryManager.Session);
        sessions.Enter(1004, unrelatedMember.Session);

        IndustryJobClientNotifications.Send(
            sessions,
            new IndustryJobChangedEvent(42001, 5001, 65001, 1002, status, successfulRuns, "industry-op-1"));

        var runs = successfulRuns is { } count ? (PyValue)new PyInt(count) : PyNone.Instance;
        AssertIndustryJobNotification(installer.Capture, 42001, 5001, 65001, 1002, status, runs);
        AssertIndustryJobNotification(factoryManager.Capture, 42001, 5001, 65001, 1002, status, runs);
        Assert.Empty(unrelatedMember.Capture.Packets);
    }

    [Fact]
    public void Service_transition_refreshes_the_facility_once_for_each_job_recipient()
    {
        var sessions = new CharacterSessions();
        var owner = Session(1002, 5001, 0);
        var other = Session(1003, 5001, 0);
        sessions.Enter(1002, owner.Session);
        sessions.Enter(1003, other.Session);
        var first = new IndustryJobChangedEvent(1, 1002, 3, 1002, 2, 0, "pause");

        IndustryJobClientNotifications.SendFacilityChange(sessions,
            new IndustryReadyJobs.FacilityJobsChanged(60_000_001, [first, first with { JobId = 2 }]));

        Assert.Equal(new[] { "OnFacilitiesUpdated", "OnIndustryJob", "OnIndustryJob" },
            owner.Capture.Packets.Select(packet => MachoPacket.Decode(packet)?.Dest.BroadcastId));
        Assert.Empty(other.Capture.Packets);
    }

    [Fact]
    public async Task Corporation_delivery_only_announces_output_to_a_member_who_can_view_the_destination()
    {
        const long corporation = 5001, facility = 60_000_001, destination = 70_000_001;
        var sessions = new CharacterSessions();
        var allowed = Session(1002, corporation, 0);
        var denied = Session(1003, corporation, 1024);
        foreach (var member in new[] { allowed, denied })
        {
            member.Session.Set("stationid", new PyLong(facility));
            sessions.Enter(member.Session.CharacterId!.Value, member.Session);
        }

        await IndustryJobClientNotifications.SendOutputsAsync(sessions,
            new IndustryJobChangedEvent(1, corporation, 2, 1003, 101, 1, "delivery", [3], facility),
            [new ItemRow(3, 34, corporation, destination, 116, 100, 18, 4)],
            (_, _, character, _) => ValueTask.FromResult<IReadOnlyList<IndustryJobLocation>>(
                [new IndustryJobLocation(facility, 116, destination, corporation, CanView: character == 1002)]),
            default);

        Assert.Equal("OnItemsChanged", MachoPacket.Decode(Assert.Single(allowed.Capture.Packets))?.Dest.BroadcastId);
        Assert.Empty(denied.Capture.Packets);
    }

    private static (ClientSession Session, Capture Capture) Session(long characterId, long corporationId, long role)
    {
        var capture = new Capture();
        var session = new ClientSession(capture)
        {
            UserId = 7,
            ClientId = characterId,
            CharacterId = characterId,
        };
        session.Set("corpid", new PyLong(corporationId));
        session.Set("corprole", new PyLong(role));
        return (session, capture);
    }

    private static void AssertIndustryJobNotification(
        Capture capture, long jobId, long ownerId, long blueprintId, long installerId, int status, PyValue successfulRuns)
    {
        var packet = MachoPacket.Decode(Assert.Single(capture.Packets))!;
        Assert.Equal(MachoMessage.Notification, packet.Type);
        Assert.Equal("OnIndustryJob", packet.Dest.BroadcastId);
        Assert.Equal("charid", packet.Dest.IdType);

        var call = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(packet.Payload).Items.Single());
        var inner = Assert.IsType<PyTuple>(
            MarshalCodec.Decode(Assert.IsType<PyBuffer>(call.Items[1]).Value));
        var eventCall = Assert.IsType<PyTuple>(inner.Items[1]);
        Assert.Equal(new PyInt(1), eventCall.Items[0]);
        Assert.Equal(new PyTuple([
            new PyInt(jobId), new PyInt(ownerId), new PyInt(blueprintId),
            new PyInt(installerId), new PyInt(status), successfulRuns,
        ]), eventCall.Items[1]);
    }
}
