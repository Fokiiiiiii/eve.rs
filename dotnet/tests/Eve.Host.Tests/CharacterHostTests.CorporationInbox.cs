using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Npgsql;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task Corporation_tax_change_notifies_the_actor_and_other_members_over_registered_wire()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var actor = await rig.CreateCharacterAsync();
        var member = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(actor);
        await rig.AddCorporationMemberAsync(member);
        await using (var command = rig.Source.CreateCommand(
            $"UPDATE {rig.CorporationsSchema}.corporations SET ceo_id = $1, tax_rate = 0.075 WHERE id = $2"))
        {
            command.Parameters.AddWithValue(actor);
            command.Parameters.AddWithValue(CharacterHostRigCorporation);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var actorSink = new RecordingPacketSink();
        var memberSink = new RecordingPacketSink();
        var actorSession = new ClientSession(actorSink) { SessionId = 82_001, ClientId = 82_001, CharacterId = actor, UserId = 1 };
        var memberSession = new ClientSession(memberSink) { SessionId = 82_002, ClientId = 82_002, CharacterId = member, UserId = 1 };
        foreach (var session in new[] { actorSession, memberSession })
        {
            session.Set("corpid", new PyInt(CharacterHostRigCorporation));
            rig.Sessions.Enter(session.CharacterId!.Value, session);
        }

        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var open = new SessionOpen(82_001, 82_001, 1, 0, "127.0.0.1", "EN", "GB");
        var kwargs = Py.Dict(("machoVersion", new PyInt(1)));
        var binding = Assert.IsType<PyTuple>(await DispatchAsync(Packets.CallWithKwargs(
            open, 1, "corpRegistry", "MachoBindObject", Py.Tuple(new PyInt(CharacterHostRigCorporation), PyNone.Instance), kwargs)));
        var reference = Assert.IsType<PyTuple>(
            Assert.IsType<PySubStream>(Assert.IsType<PySubStruct>(binding.Items[0]).Value).Decoded);
        var objectId = Assert.IsType<string>(JsSemantics.StringValue(reference.Items[0]));
        var arguments = Py.Tuple(new PyWString(""), new PyWString(""), new PyReal(0), new PyInt(0), new PyReal(0));

        Assert.Same(PyNone.Instance, await DispatchAsync(
            Packets.BoundCall(open, 2, objectId, "UpdateCorporation", arguments, kwargs)));
        await rig.Events.PumpAsync();

        foreach (var sink in new[] { actorSink, memberSink })
        {
            var notifications = Notifications(sink);
            Assert.Contains(notifications, notice => notice.Name == "OnCorporationChanged");
            var tax = Assert.Single(notifications, notice => notice.Name == "OnNotificationReceived");
            Assert.Equal(new PyInt(19), tax.Args[1]);
            Assert.Equal(new PyInt(CharacterHostRigCorporation), tax.Args[2]);
            AssertTaxData(tax.Args[4]);
        }

        Assert.Same(PyNone.Instance, await DispatchAsync(
            Packets.BoundCall(open, 3, objectId, "UpdateCorporation", arguments, kwargs)));
        var roundsToZero = Py.Tuple(new PyWString(""), new PyWString(""), new PyReal(0.00000000001),
            new PyInt(0), new PyReal(0));
        Assert.Same(PyNone.Instance, await DispatchAsync(
            Packets.BoundCall(open, 4, objectId, "UpdateCorporation", roundsToZero, kwargs)));
        await rig.Events.PumpAsync();

        var inbox = Assert.IsType<PyList>(await DispatchAsync(Packets.CallWithKwargs(
            open, 5, "notificationMgr", "GetAllNotifications", Py.Tuple(new PyInt(0)), kwargs)));
        var row = Assert.Single(inbox.Items, notice => Field(notice, "typeID").Equals(new PyInt(19)));
        Assert.Equal(new PyInt(actor), Field(row, "receiverID"));
        AssertTaxData(Field(row, "data"));
        Assert.Single(Notifications(memberSink), notice => notice.Name == "OnNotificationReceived");

        static void AssertTaxData(PyValue data)
        {
            Assert.Equal(new PyInt(CharacterHostRigCorporation), Field(data, "corpID"));
            Assert.Equal(7.5, JsNumber.ValueToNumber(Field(data, "oldTaxRate")));
            Assert.Equal(0.0, JsNumber.ValueToNumber(Field(data, "newTaxRate")));
        }

        async Task<PyValue> DispatchAsync(PyValue request)
        {
            var before = actorSink.Sent.Count;
            Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), actorSession));
            var response = Assert.Single(actorSink.Sent.Skip(before), packet => MachoPacket.Decode(packet)?.Type == MachoMessage.CallRsp);
            var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(response));
            return Assert.IsType<PySubStream>(Assert.Single(Assert.IsType<PyTuple>(packet.Payload).Items)).Decoded!;
        }
    }
}
