using Eve.Host;
using Eve.Inventory;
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
    public void Blueprint_state_changes_refresh_the_blueprint_cache_before_the_job_notice()
    {
        var sessions = new CharacterSessions();
        var owner = Session(1002, 5001, 0);
        sessions.Enter(1002, owner.Session);

        IndustryJobClientNotifications.Send(sessions,
            new IndustryJobChangedEvent(42001, 1002, 65001, 1002, 101, 1, "complete", BlueprintsChanged: true));

        Assert.Equal(["OnBlueprintsUpdated", "OnIndustryJob"], owner.Capture.Packets
            .Select(packet => MachoPacket.Decode(packet)?.Dest.BroadcastId));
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
        const long corporation = 5001, facility = 60_000_001, office = 70_000_001, backingLocation = 80_000_001;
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
            [new ItemRow(3, 34, corporation, backingLocation, 116, 100, 18, 4)],
            (_, _, character, _) => ValueTask.FromResult<IReadOnlyList<IndustryJobLocation>>(
                [new IndustryJobLocation(office, 116, backingLocation, corporation, CanView: character == 1002)]),
            default);

        Assert.Equal("OnItemsChanged", MachoPacket.Decode(Assert.Single(allowed.Capture.Packets))?.Dest.BroadcastId);
        var outputRows = Assert.IsType<PyList>(NotificationArgs(allowed.Capture.Packets[0]).Items[0]);
        AssertPackedRow(new ItemRow(3, 34, corporation, office, 116, 100, 18, 4), Assert.Single(outputRows.Items));
        Assert.Empty(denied.Capture.Packets);
    }

    [Fact]
    public async Task Personal_install_announces_partial_and_removed_material_stacks()
    {
        const long owner = 1002, station = 60_000_001;
        var sessions = new CharacterSessions();
        var member = Session(owner, 5001, 0);
        member.Session.Set("stationid", new PyLong(station));
        sessions.Enter(owner, member.Session);
        var change = new IndustryJobChangedEvent(
            1, owner, 2, owner, 1, 0, "install",
            FacilityId: station,
            InventoryChanges:
            [
                new(
                    new(10, 34, owner, station, 4, 24),
                    new(10, 34, owner, station, 4, 60)),
                new(
                    new(11, 35, 0, 0, 0, 0),
                    new(11, 35, owner, station, 4, 26)),
            ]);

        await IndustryJobClientNotifications.SendInventoryChangesAsync(
            sessions, change,
            new Dictionary<int, ItemType> { [34] = new(34, 8, 4), [35] = new(35, 9, 4) },
            (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<IndustryJobLocation>>([]),
            default);

        Assert.Equal(["OnItemChange", "OnItemChange"], member.Capture.Packets
            .Select(packet => MachoPacket.Decode(packet)?.Dest.BroadcastId));
        var partial = NotificationArgs(member.Capture.Packets[0]);
        AssertPackedRow(new ItemRow(10, 34, owner, station, 4, 24, 8, 4), partial.Items[0]);
        AssertPyDict(new PyDict([new(new PyInt(9), InventoryWire.Id(60))]), partial.Items[1]);

        var removed = NotificationArgs(member.Capture.Packets[1]);
        AssertPackedRow(new ItemRow(11, 35, 0, 0, 0, 0, 9, 4), removed.Items[0]);
        AssertPyDict(new PyDict([
            new(new PyInt(2), InventoryWire.Id(owner)),
            new(new PyInt(3), InventoryWire.Id(station)),
            new(new PyInt(4), new PyInt(4)),
            new(new PyInt(9), InventoryWire.Id(26)),
        ]), removed.Items[1]);
    }

    [Fact]
    public async Task Corporation_install_notifies_only_visible_hangar_members_using_the_office_location()
    {
        const long corporation = 5001, facility = 60_000_001, office = 70_000_001, backingLocation = 80_000_001;
        const int hangarFlag = 115;
        var sessions = new CharacterSessions();
        var allowed = Session(1002, corporation, 0);
        var denied = Session(1003, corporation, 0);
        foreach (var member in new[] { allowed, denied })
        {
            member.Session.Set("stationid", new PyLong(facility));
            sessions.Enter(member.Session.CharacterId!.Value, member.Session);
        }
        var change = new IndustryJobChangedEvent(
            1, corporation, 2, 1002, 1, 0, "corp-install",
            FacilityId: facility,
            InventoryChanges:
            [
                new(
                    new(20, 34, corporation, backingLocation, hangarFlag, 74),
                    new(20, 34, corporation, backingLocation, hangarFlag, 100)),
                new(
                    new(21, 35, 0, 0, 0, 0),
                    new(21, 35, corporation, backingLocation, hangarFlag, 10)),
            ]);

        await IndustryJobClientNotifications.SendInventoryChangesAsync(
            sessions, change,
            new Dictionary<int, ItemType> { [34] = new(34, 8, 4), [35] = new(35, 9, 4) },
            (_, _, characterId, _) => ValueTask.FromResult<IReadOnlyList<IndustryJobLocation>>(
                [new IndustryJobLocation(office, hangarFlag, backingLocation, corporation,
                    CanView: characterId == allowed.Session.CharacterId, CanTake: true, InventoryFlagId: hangarFlag)]),
            default);

        Assert.Equal(["OnItemChange", "OnItemChange"], allowed.Capture.Packets
            .Select(packet => MachoPacket.Decode(packet)?.Dest.BroadcastId));
        Assert.Empty(denied.Capture.Packets);

        var partial = NotificationArgs(allowed.Capture.Packets[0]);
        AssertPackedRow(new ItemRow(20, 34, corporation, office, hangarFlag, 74, 8, 4), partial.Items[0]);
        AssertPyDict(new PyDict([new(new PyInt(9), InventoryWire.Id(100))]), partial.Items[1]);

        var removed = NotificationArgs(allowed.Capture.Packets[1]);
        AssertPackedRow(new ItemRow(21, 35, 0, 0, 0, 0, 9, 4), removed.Items[0]);
        AssertPyDict(new PyDict([
            new(new PyInt(2), InventoryWire.Id(corporation)),
            new(new PyInt(3), InventoryWire.Id(office)),
            new(new PyInt(4), new PyInt(hangarFlag)),
            new(new PyInt(9), InventoryWire.Id(10)),
        ]), removed.Items[1]);
    }

    [Fact]
    public async Task Removed_singleton_uses_the_inventory_removal_shape_without_a_negative_quantity_change()
    {
        const long owner = 1002, station = 60_000_001;
        var sessions = new CharacterSessions();
        var member = Session(owner, 5001, 0);
        sessions.Enter(owner, member.Session);
        var change = new IndustryJobChangedEvent(
            1, owner, 2, owner, 101, 1, "complete",
            InventoryChanges:
            [new(new(30, 600, 0, 0, 0, 0), new(30, 600, owner, station, 4, -1))]);

        await IndustryJobClientNotifications.SendInventoryChangesAsync(
            sessions, change,
            new Dictionary<int, ItemType> { [600] = new(600, 18, 6) },
            (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<IndustryJobLocation>>([]),
            default);

        var args = NotificationArgs(Assert.Single(member.Capture.Packets));
        AssertPackedRow(new ItemRow(30, 600, 0, 0, 0, 0, 18, 6), args.Items[0]);
        AssertPyDict(new PyDict([
            new(new PyInt(2), InventoryWire.Id(owner)),
            new(new PyInt(3), InventoryWire.Id(station)),
            new(new PyInt(4), new PyInt(4)),
        ]), args.Items[1]);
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

    private static PyTuple NotificationArgs(PyValue packet)
    {
        var decoded = MachoPacket.Decode(packet)!;
        var call = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(decoded.Payload).Items.Single());
        var inner = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(call.Items[1]).Value));
        var eventCall = Assert.IsType<PyTuple>(inner.Items[1]);
        return Assert.IsType<PyTuple>(eventCall.Items[1]);
    }

    private static void AssertPackedRow(ItemRow expected, PyValue actual)
    {
        var actualRow = Assert.IsType<PyPackedRow>(actual);
        Assert.Equal(9, actualRow.Values.Count);
        Assert.Equal(expected.ItemId, Integer(actualRow.Values[0]));
        Assert.Equal(expected.TypeId, Integer(actualRow.Values[1]));
        Assert.Equal(expected.OwnerId, Integer(actualRow.Values[2]));
        Assert.Equal(expected.LocationId, Integer(actualRow.Values[3]));
        Assert.Equal(expected.Flag, Integer(actualRow.Values[4]));
        Assert.Equal(expected.Quantity, Integer(actualRow.Values[5]));
        Assert.Equal(expected.GroupId, Integer(actualRow.Values[6]));
        Assert.Equal(expected.CategoryId, Integer(actualRow.Values[7]));
        Assert.IsType<PyBytes>(actualRow.Values[8]);
    }

    private static void AssertPyDict(PyDict expected, PyValue actual)
    {
        var actualDict = Assert.IsType<PyDict>(actual);
        Assert.Equal(expected.Entries.Count, actualDict.Entries.Count);
        foreach (var entry in expected.Entries)
            Assert.Contains(actualDict.Entries, candidate =>
                Integer(candidate.Key) == Integer(entry.Key) && Integer(candidate.Value) == Integer(entry.Value));
    }

    private static long Integer(PyValue value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        _ => throw new InvalidOperationException("Expected an integer wire value."),
    };
}
