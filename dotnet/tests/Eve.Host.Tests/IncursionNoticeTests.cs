using System.Text.Json.Nodes;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Xunit;

namespace Eve.Host.Tests;

public sealed class IncursionNoticeTests
{
    [Fact]
    public async Task Incursion_notices_follow_entry_progress_final_encounter_and_removal()
    {
        const int system = 30000142;
        IReadOnlyList<JsonObject> reports = [];
        var sessions = new CharacterSessions();
        var notices = new IncursionNotices(sessions, (_, _) => Task.FromResult(reports), _ => { });
        var localPackets = new Sink();
        var otherPackets = new Sink();
        var local = CreateSession(sessions, localPackets, 101, system);
        var other = CreateSession(sessions, otherPackets, 102, system + 1);
        await notices.OnCharacterEnteredAsync(local, 101, CancellationToken.None);
        await notices.OnCharacterEnteredAsync(other, 102, CancellationToken.None);
        Assert.Empty(localPackets.Packets);

        reports = [JsonNode.Parse("""
            {"taleID":12,"templateClassID":2,"incursedSystems":[30000142],"influence":0.0,"lastUpdated":1000,"hasFinalEncounter":false}
            """)!.AsObject()];
        await notices.OnChangedAsync([system], null, CancellationToken.None);
        reports[0]["influence"] = 0.5;
        reports[0]["lastUpdated"] = 1100L;
        await notices.OnChangedAsync([system], null, CancellationToken.None);
        reports[0]["hasFinalEncounter"] = true;
        await notices.OnChangedAsync([system], null, CancellationToken.None);
        Assert.Equal(Enumerable.Repeat("OnInfluenceUpdate", 3), otherPackets.Packets.Select(NotificationName));

        other.ChangeLocally(("solarsystemid2", new PyInt(system)));
        Assert.Equal("OnTaleData", NotificationName(otherPackets.Packets[^1]));
        reports = [];
        await notices.OnChangedAsync([system], 12, CancellationToken.None);

        Assert.Equal(["OnTaleData", "OnInfluenceUpdate", "OnInfluenceUpdate", "OnTaleData", "OnInfluenceUpdate", "OnTaleRemove"],
            localPackets.Packets.Select(NotificationName));
        Assert.Equal(["OnInfluenceUpdate", "OnInfluenceUpdate", "OnInfluenceUpdate", "OnTaleData", "OnTaleRemove"], otherPackets.Packets.Select(NotificationName));
        var progress = NotificationArguments(localPackets.Packets[2]);
        Assert.Equal(12, Assert.IsType<PyInt>(progress[0]).Value);
        var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(progress[1]).Args).Entries;
        var influence = Assert.Single(fields, field => JsSemantics.StringValue(field.Key) == "influence");
        Assert.Equal(0.5, Assert.IsType<PyReal>(influence.Value).Value);
        Assert.Equal(12, Assert.IsType<PyInt>(NotificationArguments(localPackets.Packets[^1])[0]).Value);
    }

    [Fact]
    public async Task Global_influence_notifications_only_include_affected_tales_and_not_beacon_changes()
    {
        IReadOnlyList<JsonObject> reports = [];
        var sessions = new CharacterSessions();
        var notices = new IncursionNotices(sessions, (_, _) => Task.FromResult(reports), _ => { });
        var outsidePackets = new Sink();
        var outside = CreateSession(sessions, outsidePackets, 101, 30000145);
        await notices.OnCharacterEnteredAsync(outside, 101, CancellationToken.None);
        reports = [
            JsonNode.Parse("""
                {"taleID":12,"templateClassID":2,"incursedSystems":[30000142,30000143],"influence":0.5,"lastUpdated":1000,"hasFinalEncounter":false}
                """)!.AsObject(),
            JsonNode.Parse("""
                {"taleID":13,"templateClassID":2,"incursedSystems":[30000144],"influence":0.8,"lastUpdated":1000,"hasFinalEncounter":false}
                """)!.AsObject(),
        ];
        await notices.OnChangedAsync([30000142, 30000143], null, CancellationToken.None);
        var packet = Assert.Single(outsidePackets.Packets);
        Assert.Equal("OnInfluenceUpdate", NotificationName(packet));
        Assert.Equal(12, Assert.IsType<PyInt>(NotificationArguments(packet)[0]).Value);
        await notices.OnChangedAsync([30000142], null, CancellationToken.None, influenceChanged: false);
        Assert.Single(outsidePackets.Packets);
    }

    private static ClientSession CreateSession(CharacterSessions sessions, Sink sink, int character, int system)
    {
        var session = new ClientSession(sink);
        session.Set("charid", new PyInt(character));
        session.Set("solarsystemid2", new PyInt(system));
        sessions.Enter(character, session);
        return session;
    }

    private static string NotificationName(PyValue packet)
    {
        var notification = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args);
        var destination = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(notification.Items[2]).Args);
        return JsSemantics.StringValue(destination.Items[1]) ?? throw new InvalidOperationException("The notification has no name.");
    }

    private static IReadOnlyList<PyValue> NotificationArguments(PyValue packet)
    {
        var notification = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args);
        var envelope = Assert.IsType<PyTuple>(notification.Items[4]);
        var payload = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(envelope.Items[0]).Items[1]);
        var call = Assert.IsType<PyTuple>(MarshalCodec.DecodeExact(payload.Value));
        return Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(call.Items[1]).Items[1]).Items;
    }

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];

        public void Send(PyValue packet) => Packets.Add(packet);
    }
}
