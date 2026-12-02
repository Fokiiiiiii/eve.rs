using Eve.Marshal;
using Eve.Services;
using Eve.Services.Corporations;

namespace Eve.Corporations.Tests;

public sealed class OrganizationContactsNotificationTests
{
    private sealed class PacketSink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    [PgFact]
    public Task Corporate_contact_edits_preserve_tenths_and_both_labels() => CheckContactEdits(false);

    [PgFact]
    public Task Alliance_contact_edits_preserve_tenths_and_both_labels() => CheckContactEdits(true);

    private static async Task CheckContactEdits(bool alliance)
    {
        await using var rig = await Rig.CreateAsync();
        var actor = await rig.CharacterAsync(Guid.NewGuid().ToString("N"),2_000_000_000m);
        var corp = await rig.Store.CreateAsync(actor,new("Contact Tests","CTEST","","",0),"contacts");
        long? allianceId = null;
        if (alliance)
        {
            await rig.SetSkillAsync(actor,Rig.EmpireControlSkillId,5);
            allianceId = (await rig.Store.CreateAllianceAsync(actor,new("Contact Alliance","CTALL","",""),"alliance")).Id;
        }
        var sessions = new CharacterSessions();
        var sender = NewSession(sessions,actor,501,corp.Id,allianceId);
        var peer = NewSession(sessions,actor+1,502,corp.Id,allianceId);
        IService Service(CorporationStore store) => alliance
            ? new AllianceRegistryService(store,rig.Characters,() => rig.Now,characterSessions:sessions)
            : new CorpRegistryService(store,rig.Characters,() => rig.Now,sessions);
        var service = Service(rig.Store);
        ValueTask<PyValue> Rpc(string method,params PyValue[] args) =>
            service.CallAsync(new ServiceCall { Session=sender.Session,Method=method,Args=args });
        var id = new PyInt(actor);
        var ids = new PyList([id]);
        async Task CheckStanding(string method,double standing)
        {
            await Rpc(method,id,new PyReal(standing));
            sender.Session.RunAfterResponse();
            var rows = Assert.IsType<PyList>(Arguments(Assert.Single(peer.Sink.Packets)).Items[1]);
            Assert.Equal(new PyReal(standing),Assert.IsType<PyTuple>(Assert.Single(rows.Items)).Items[1]);
            peer.Sink.Packets.Clear();
            var list = Assert.IsType<PyDict>(await Service(rig.ReopenStore()).CallAsync(
                new ServiceCall { Session=sender.Session,Method="GetContactList",Args=[] }));
            var row = Assert.IsType<PyObject>(Assert.Single(list.Entries).Value);
            var fields = Assert.IsType<PyDict>(row.Args);
            Assert.Equal(new PyReal(standing),fields.Entries.Single(entry => entry.Key == new PyStr("relationshipID")).Value);
        }

        await CheckStanding(alliance ? "AddAllianceContact" : "AddCorporateContact",5.5);
        var first = Assert.IsType<PyInt>(await Rpc("CreateLabel",new PyStr("First"),PyNone.Instance));
        var second = Assert.IsType<PyInt>(await Rpc("CreateLabel",new PyStr("Second"),PyNone.Instance));
        await Rpc("AssignLabels",ids,new PyInt(first.Value | second.Value));
        sender.Session.RunAfterResponse();
        peer.Sink.Packets.Clear();
        await CheckStanding(alliance ? "EditAllianceContact" : "EditCorporateContact",-2.5);
        var mask = alliance
            ? Assert.Single(await rig.ReopenStore().AllianceContactsAsync(allianceId!.Value)).LabelMask
            : Assert.Single(await rig.ReopenStore().CorporationContactsAsync(corp.Id)).LabelMask;
        Assert.Equal(first.Value | second.Value,mask);

        await Rpc("AssignLabels",ids,first);
        sender.Session.RunAfterResponse();
        Assert.Empty(peer.Sink.Packets);
        await Rpc("RemoveLabels",ids,first);
        sender.Session.RunAfterResponse();
        var labels = Assert.IsType<PyList>(Arguments(Assert.Single(peer.Sink.Packets)).Items[1]);
        var update = Assert.IsType<PyTuple>(Assert.Single(labels.Items));
        Assert.Equal(id,update.Items[0]);
        Assert.Same(PyNone.Instance,update.Items[1]);
        Assert.Equal(second,update.Items[2]);
    }

    [Fact]
    public void Contact_updates_are_sent_after_the_response_to_only_matching_corporate_and_alliance_sessions()
    {
        var sessions = new CharacterSessions();
        var corporationActor = NewSession(sessions, 101, 501, corporationId: 9001, allianceId: 8001);
        var corporationPeer = NewSession(sessions, 102, 502, corporationId: 9001, allianceId: 8001);
        var corporationOutsider = NewSession(sessions, 103, 503, corporationId: 9002, allianceId: 8002);
        var alliancePeer = NewSession(sessions, 104, 504, corporationId: 9003, allianceId: 8001);
        var call = new ServiceCall { Session = corporationActor.Session, Method = "AddCorporateContact", Args = [] };
        var updates = new (long ContactId, double? RelationshipId, long? LabelMask)[]
        {
            (7001, 5.5, null),
            (7002, null, null),
        };

        CorporationNotificationAdapter.OrganizationContactsUpdated(sessions, call, 9001, false, updates);
        Assert.Empty(corporationActor.Sink.Packets);
        Assert.Empty(corporationPeer.Sink.Packets);
        corporationActor.Session.RunAfterResponse();

        Assert.Equal("OnOrganizationContactsUpdated", Name(Assert.Single(corporationActor.Sink.Packets)));
        Assert.Equal("OnOrganizationContactsUpdated", Name(Assert.Single(corporationPeer.Sink.Packets)));
        Assert.Empty(corporationOutsider.Sink.Packets);
        Assert.Empty(alliancePeer.Sink.Packets);
        Assert.Equal("corpid", Address(Assert.Single(corporationActor.Sink.Packets)).IdType);
        Assert.Equal("corpid", Address(Assert.Single(corporationPeer.Sink.Packets)).IdType);
        var payload = Arguments(Assert.Single(corporationPeer.Sink.Packets));
        Assert.Equal(new PyInt(9001), payload.Items[0]);
        Assert.Equal(new PyList([
            new PyTuple([new PyInt(7001), new PyReal(5.5), PyNone.Instance]),
            new PyTuple([new PyInt(7002), PyNone.Instance, PyNone.Instance]),
        ]), payload.Items[1]);

        var allianceActor = NewSession(sessions, 105, 505, corporationId: 9003, allianceId: 8001);
        var allianceCall = new ServiceCall { Session = allianceActor.Session, Method = "EditContactsRelationshipID", Args = [] };
        CorporationNotificationAdapter.OrganizationContactsUpdated(sessions, allianceCall, 8001, true,
            [(7003, (double?)-2.5, (long?)null)]);
        allianceActor.Session.RunAfterResponse();

        Assert.Equal(2, corporationActor.Sink.Packets.Count);
        Assert.Equal(2, corporationPeer.Sink.Packets.Count);
        Assert.Equal("OnOrganizationContactsUpdated", Name(Assert.Single(allianceActor.Sink.Packets)));
        Assert.Equal("OnOrganizationContactsUpdated", Name(Assert.Single(alliancePeer.Sink.Packets)));
        Assert.Empty(corporationOutsider.Sink.Packets);
        Assert.Equal("OnOrganizationContactsUpdated", Name(corporationActor.Sink.Packets[1]));
        Assert.Equal("OnOrganizationContactsUpdated", Name(corporationPeer.Sink.Packets[1]));
        Assert.Equal("allianceid", Address(corporationActor.Sink.Packets[1]).IdType);
        Assert.Equal("allianceid", Address(corporationPeer.Sink.Packets[1]).IdType);
        Assert.Equal("allianceid", Address(Assert.Single(allianceActor.Sink.Packets)).IdType);
        Assert.Equal("allianceid", Address(Assert.Single(alliancePeer.Sink.Packets)).IdType);
        var alliancePayload = Arguments(Assert.Single(alliancePeer.Sink.Packets));
        Assert.Equal(new PyInt(8001), alliancePayload.Items[0]);
        Assert.Equal(new PyList([
            new PyTuple([new PyInt(7003), new PyReal(-2.5), PyNone.Instance]),
        ]), alliancePayload.Items[1]);
    }

    [Fact]
    public void Mutual_war_updates_reach_both_owners_after_the_response()
    {
        var sessions = new CharacterSessions();
        var actor = NewSession(sessions, 201, 601, corporationId: 9001, allianceId: 8001);
        var corporationPeer = NewSession(sessions, 202, 602, corporationId: 9001);
        var target = NewSession(sessions, 203, 603, corporationId: 9003, allianceId: 8003);
        var outsider = NewSession(sessions, 204, 604, corporationId: 9004, allianceId: 8004);
        var call = new ServiceCall { Session = actor.Session, Method = "SendInviteByPlayer", Args = [] };

        CorporationNotificationAdapter.MutualWarsUpdated(sessions, call, 9001, 8003);

        Assert.Empty(actor.Sink.Packets);
        Assert.Empty(corporationPeer.Sink.Packets);
        Assert.Empty(target.Sink.Packets);
        actor.Session.RunAfterResponse();

        foreach (var recipient in new[] { actor, corporationPeer, target })
        {
            var packet = Assert.Single(recipient.Sink.Packets);
            Assert.Equal("OnMutualWarsUpdated_Remote", Name(packet));
            Assert.Equal("clientID", Address(packet).IdType);
            Assert.Empty(Arguments(packet).Items);
        }
        Assert.Empty(outsider.Sink.Packets);
    }

    private static (ClientSession Session, PacketSink Sink) NewSession(
        CharacterSessions sessions, long characterId, long clientId, long corporationId, long? allianceId = null)
    {
        var sink = new PacketSink();
        var session = new ClientSession(sink) { CharacterId = characterId, ClientId = clientId };
        session.Set("corpid", new PyInt(corporationId));
        if (allianceId is { } id) session.Set("allianceid", new PyInt(id));
        sessions.Enter(characterId, session);
        return (session, sink);
    }

    private static string? Name(PyValue packet)
    {
        if (packet is not PyObject { Name: PyStr name, Args: PyTuple args } ||
            !name.Value.EndsWith("Notification", StringComparison.Ordinal)) return null;
        return Eve.Macho.MachoAddress.Decode(args.Items[2]).BroadcastId;
    }

    private static Eve.Macho.MachoAddress Address(PyValue packet) =>
        Eve.Macho.MachoAddress.Decode(Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args).Items[2]);

    private static PyTuple Arguments(PyValue packet)
    {
        var state = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args);
        var payload = Assert.IsType<PyTuple>(state.Items[4]);
        var envelope = Assert.IsType<PyTuple>(payload.Items[0]);
        var buffer = Assert.IsType<PyBuffer>(envelope.Items[1]);
        var decoded = Assert.IsType<PyTuple>(MarshalCodec.DecodeExact(buffer.Value));
        var call = Assert.IsType<PyTuple>(decoded.Items[1]);
        return Assert.IsType<PyTuple>(call.Items[1]);
    }
}
