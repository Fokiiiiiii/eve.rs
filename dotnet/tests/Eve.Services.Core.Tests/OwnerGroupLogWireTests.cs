using Eve.AccessGroups;
using Eve.Marshal;

namespace Eve.Services.Core.Tests;

public sealed class OwnerGroupLogWireTests
{
    [Fact]
    public void Creation_log_round_trips_with_enumerable_columns_and_nullable_fields()
    {
        var entry = new AccessLogEntry(1, 90000001, AccessGroupChanges.Created, 0, null, null, null, null, 1800000000123);
        var row = Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(OwnerGroupManagerService.LogPayload(entry))));
        var fields = row.Fields().ToDictionary();

        Assert.Equal(new[] { "logDate", "actionID", "characterID", "ownerID", "oldMembershipType", "newMembershipType", "oldText", "newText" },
            row.Columns.Select(column => column.Name));
        Assert.Equal(Py.FileTimeFromUnixMs(entry.LoggedMs), Assert.IsType<PyLong>(fields["logDate"]).Value);
        Assert.Equal(entry.CharacterId, Assert.IsType<PyInt>(fields["characterID"]).Value);
        Assert.Equal(AccessGroupChanges.Created, Assert.IsType<PyInt>(fields["actionID"]).Value);
        Assert.Equal(0, Assert.IsType<PyInt>(fields["ownerID"]).Value);
        foreach (var name in new[] { "oldMembershipType", "newMembershipType", "oldText", "newText" })
            Assert.IsType<PyNone>(fields[name]);
    }
}
