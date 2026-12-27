using System.Text;
using Eve.Host.Tests;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class ContactEditHostWireTests
{
    [PgFact]
    public async Task A_recipient_block_suppresses_add_and_edit_notices_without_suppressing_contact_changes()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var sender = new ClientSession { CharacterId = await rig.CreateCharacterAsync(), UserId = 1 };
        var sink = new Sink();
        var recipient = new ClientSession { CharacterId = await rig.CreateCharacterAsync(), UserId = 1, Sink = sink };
        rig.Sessions.Enter(recipient.CharacterId!.Value, recipient);
        var senderId = new PyLong(sender.CharacterId!.Value);
        var recipientId = new PyLong(recipient.CharacterId.Value);
        var charMgr = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("charMgr"));
        var notificationMgr = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("notificationMgr"));
        async Task<PyValue> Call(IService service, ClientSession session, string method, params PyValue[] args) =>
            await service.CallAsync(new ServiceCall { Method = method, Session = session, Args = args });
        var initialPackets = sink.Packets.Count;

        await Call(charMgr, recipient, "BlockOwners", new PyList([senderId]));
        await Call(charMgr, sender, "AddContact", recipientId, new PyInt(5), PyBool.False, PyBool.True, new PyStr("Contact request"));
        await Call(charMgr, sender, "EditContact", recipientId, new PyInt(10), PyBool.False, PyBool.True, new PyStr("Contact edit"));
        Assert.Equal(initialPackets, sink.Packets.Count);
        Assert.Empty(Assert.IsType<PyList>(await Call(notificationMgr, recipient, "GetAllNotifications")).Items);
        var contacts = await Call(charMgr, sender, "GetContactList");
        Assert.Equal(Py.Rowset(["contactID", "inWatchlist", "relationshipID", "labelMask"],
            [new PyList([new PyInt(recipient.CharacterId.Value), new PyInt(0), new PyInt(10), new PyInt(0)])]),
            Field(contacts, "addresses"));

        await Call(charMgr, recipient, "UnblockOwners", new PyList([senderId]));
        await Call(charMgr, sender, "EditContact", recipientId, new PyInt(5), PyBool.False, PyBool.True, new PyStr("Contact edit"));
        Assert.Equal(initialPackets + 1, sink.Packets.Count);
        Assert.Single(Assert.IsType<PyList>(await Call(notificationMgr, recipient, "GetAllNotifications")).Items);
    }

    [PgFact]
    public async Task EditContact_persists_type_90_and_routes_the_client_notification_to_the_recipient()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var senderId = await rig.CreateCharacterAsync();
        var recipientId = await rig.CreateCharacterAsync();
        var sink = new Sink();
        var recipient = new ClientSession { CharacterId = recipientId, UserId = 1, Sink = sink };
        rig.Sessions.Enter(recipientId, recipient);
        var charMgr = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("charMgr"));

        var result = await charMgr.CallAsync(new ServiceCall
        {
            Method = "EditContact",
            Session = new ClientSession { CharacterId = senderId, UserId = 1 },
            Args = [new PyLong(recipientId), new PyInt(10), PyBool.False, PyBool.True, new PyStr("Updated relationship")],
        });

        Assert.Same(PyNone.Instance, result);
        var notification = Assert.IsType<PyObject>(Assert.Single(sink.Packets));
        Assert.Equal(new PyStr(ClientNotification.ClassName), notification.Name);
        var packet = Assert.IsType<PyTuple>(notification.Args).Items;
        Assert.Equal(new PyInt(MachoMessage.Notification), packet[0]);
        Assert.Equal(new PyInt(1), packet[3]);
        var destination = MachoAddress.Decode(packet[2]);
        Assert.Equal(AddressKind.Broadcast, destination.Kind);
        Assert.Equal("OnNotificationReceived", destination.BroadcastId);
        Assert.Equal("clientID", destination.IdType);
        Assert.Equal(14, packet.Count);
        var machoEnvelope = Assert.IsType<PyTuple>(packet[4]);
        var machoPayload = Assert.IsType<PyTuple>(Assert.Single(machoEnvelope.Items));
        Assert.Equal(new PyInt(0), machoPayload.Items[0]);
        var encodedPayload = Assert.IsType<PyBuffer>(machoPayload.Items[1]);
        var notificationCall = Assert.IsType<PyTuple>(MarshalCodec.Decode(encodedPayload.Value.ToArray()));
        Assert.Equal(new PyInt(0), notificationCall.Items[0]);
        var invocation = Assert.IsType<PyTuple>(notificationCall.Items[1]);
        Assert.Equal(new PyInt(1), invocation.Items[0]);
        var notificationArgs = Assert.IsType<PyTuple>(invocation.Items[1]).Items;
        Assert.Equal(5, notificationArgs.Count);
        Assert.IsType<PyInt>(notificationArgs[0]);
        Assert.Equal(new PyInt(90), notificationArgs[1]);
        Assert.Equal(new PyInt(senderId), notificationArgs[2]);
        Assert.IsType<PyLong>(notificationArgs[3]);
        var notificationData = Assert.IsType<PyDict>(notificationArgs[4]);
        Assert.Equal(new PyInt(10), Field(notificationData, "level"));
        Assert.Equal(new PyBytes(Encoding.UTF8.GetBytes("Updated relationship")), Field(notificationData, "message"));
        var sequence = Assert.IsType<PyDict>(packet[5]);
        Assert.Equal(new PyInt(0), Field(sequence, "sn"));
        var notificationMgr = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("notificationMgr"));
        var rows = Assert.IsType<PyList>(await notificationMgr.CallAsync(new ServiceCall
        {
            Method = "GetAllNotifications",
            Args = [],
            Session = recipient,
        }));
        var row = Assert.Single(rows.Items);
        Assert.Equal(new PyInt(90), Field(row, "typeID"));
        Assert.Equal(new PyInt(senderId), Field(row, "senderID"));
        Assert.Equal(new PyInt(recipientId), Field(row, "receiverID"));
        var data = Assert.IsType<PyDict>(Field(row, "data"));
        Assert.Equal(new PyInt(10), Field(data, "level"));
        Assert.Equal(new PyStr("Updated relationship"), Field(data, "message"));
    }

    [PgFact]
    public async Task Player_contact_and_fleet_invite_fees_require_approval_before_delivery()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var senderId = await rig.CreateCharacterAsync();
        var recipientId = await rig.CreateCharacterAsync();
        var otherId = await rig.CreateCharacterAsync();
        await rig.Characters.SetCorporationAsync(recipientId, 1000044);
        await rig.Characters.SetCorporationAsync(otherId, 1000044);
        var sender = new ClientSession { CharacterId = senderId, UserId = 1 };
        var recipientSink = new Sink();
        var recipient = new ClientSession { CharacterId = recipientId, UserId = 1, Sink = recipientSink };
        var otherSink = new Sink();
        var other = new ClientSession { CharacterId = otherId, UserId = 1, Sink = otherSink };
        rig.Sessions.Enter(recipientId, recipient);
        rig.Sessions.Enter(otherId, other);
        var wallet = new Eve.Wallet.PgWalletStore(rig.Source, rig.WalletSchema);
        var transactions = new Eve.Wallet.WalletTransactions(rig.Source, rig.WalletSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallet.OpenAsync(connection, transaction, senderId, 100m, 0);
            await transaction.CommitAsync();
        }

        IService Service(string name) => Assert.IsAssignableFrom<IService>(rig.Registry.Lookup(name));
        await Service("account").CallAsync(new ServiceCall { Method = "SetContactCost", Session = recipient, Args = [new PyInt(25)] });
        await Service("account").CallAsync(new ServiceCall { Method = "SetContactCost", Session = other, Args = [new PyInt(10)] });

        var charMgr = Service("charMgr");
        Task<PyValue> Contact(int approvedCost) => charMgr.CallAsync(new ServiceCall
        {
            Method = "AddContact", Session = sender, CallId = new PyInt(1),
            Args = [new PyLong(recipientId), new PyInt(5), PyBool.False, PyBool.True, new PyStr("Contact notice")],
            Kwargs = Py.Dict(("approvedCost", new PyInt(approvedCost))),
        }).AsTask();
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => Contact(0));
        Assert.Equal("ContactCostNotApproved", error.Error.UserErrorMessage);
        Assert.Equal(new PyLong(25), Field(ErrorArguments(error), "totalCost"));
        Assert.Empty(recipientSink.Packets);
        Assert.Equal(100m, (await wallet.GetAsync(senderId))!.Isk);
        await Contact(25);
        await Contact(25);
        Assert.Single(recipientSink.Packets);

        var fleet = Service("fleetObjectHandler");
        var binding = await fleet.CallAsync(new ServiceCall { Method = "CreateFleet", Session = sender, Args = [] });
        var oid = Assert.IsType<PySubStruct>(binding);
        var bound = Assert.IsType<PySubStream>(oid.Value);
        var token = Assert.IsType<PyTuple>(bound.Decoded).Items[0];
        var objectId = Assert.IsType<PyStr>(token).Value;
        Task<PyValue> Invite(string method, PyValue candidates, int approvedCost) => fleet.CallAsync(new ServiceCall
        {
            Method = method, Session = sender, BoundObjectId = objectId, CallId = new PyInt(2),
            Args = [candidates, PyNone.Instance, PyNone.Instance, PyNone.Instance],
            Kwargs = Py.Dict(("approvedCost", new PyInt(approvedCost))),
        }).AsTask();
        error = await Assert.ThrowsAsync<MachoWrappedException>(() => Invite("Invite", new PyLong(otherId), 0));
        Assert.Equal("ContactCostNotApproved", error.Error.UserErrorMessage);
        Assert.Equal(new PyLong(10), Field(ErrorArguments(error), "totalCost"));
        var invitees = new PyList([new PyLong(recipientId), new PyLong(otherId)]);
        error = await Assert.ThrowsAsync<MachoWrappedException>(() => Invite("MassInvite", invitees, 0));
        Assert.Equal("ContactCostNotApprovedForMany", error.Error.UserErrorMessage);
        var rows = Assert.IsType<PyList>(Field(ErrorArguments(error), "costNotApprovedFor"));
        Assert.Equal([new PyLong(25), new PyLong(10)], rows.Items.Select(row => Field(row, "totalCost")));
        Assert.Single(recipientSink.Packets);
        Assert.Empty(otherSink.Packets);
        Assert.Equal(75m, (await wallet.GetAsync(senderId))!.Isk);
        var invited = Assert.IsType<PyList>(await Invite("MassInvite", invitees, 35));
        Assert.Equal<PyValue>(invitees.Items, invited.Items);
        Assert.Equal(2, recipientSink.Packets.Count);
        Assert.Single(otherSink.Packets);
        await Invite("MassInvite", invitees, 35);

        Assert.Equal(40m, (await wallet.GetAsync(senderId))!.Isk);
        var journal = (await transactions.JournalAsync(senderId)).Where(entry => entry.RefTypeId == 35);
        Assert.Equal(3, journal.Count());
        Assert.Equal(2, journal.Count(entry => entry.ReferenceId == recipientId && entry.Amount == -25m));
        Assert.Single(journal, entry => entry.ReferenceId == otherId && entry.Amount == -10m);

        static PyDict ErrorArguments(MachoWrappedException error) =>
            Assert.IsType<PyDict>(Assert.IsType<PyTuple>(
                Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header).Items[1]).Items[1]);
    }

    private static PyValue Field(PyValue keyVal, string key)
    {
        var entries = keyVal switch
        {
            PyObject obj => Assert.IsType<PyDict>(obj.Args).Entries,
            PyDict dict => dict.Entries,
            _ => throw new Xunit.Sdk.XunitException($"Expected a dictionary, got {keyVal.GetType().Name}"),
        };
        return entries.Single(entry => entry.Key switch
        {
            PyStr text => text.Value == key,
            PyBytes bytes => bytes.Value.Span.SequenceEqual(Encoding.UTF8.GetBytes(key)),
            _ => false,
        }).Value;
    }

    private static IEnumerable<string> Strings(PyValue value)
    {
        if (value is PyStr str) yield return str.Value;
        if (value is PyObject obj)
            foreach (var nestedText in Strings(obj.Args)) yield return nestedText;
        if (value is PyTuple tuple)
            foreach (var item in tuple.Items)
                foreach (var nestedText in Strings(item)) yield return nestedText;
        if (value is PyList list)
            foreach (var item in list.Items)
                foreach (var nestedText in Strings(item)) yield return nestedText;
        if (value is PyBuffer buffer)
            foreach (var nestedText in Strings(MarshalCodec.Decode(buffer.Value))) yield return nestedText;
    }

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }
}
