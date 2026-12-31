using System.IO.Compression;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [Fact]
    public async Task Welcome_join_submits_membership_message_inbox_and_next_id_to_one_atomic_write()
    {
        var writes = 0;
        var adapter = new PersistenceMailSendHostAdapter(_ => new JsonObject(),
            (_, _, _) => throw new InvalidOperationException("Unexpected separate write"),
            (_, _) => throw new InvalidOperationException("Cannot flush a failed write"),
            (_, _) => throw new NotSupportedException(), (_, _, _) => throw new NotSupportedException(),
            () => 0, (_, _) => throw new InvalidOperationException("Unexpected notification"),
            _ => throw new InvalidOperationException("Unexpected notification ID allocation"),
            writeObjectFields: (table, fields) =>
            {
                writes++;
                Assert.Equal("mail", table);
                Assert.Equal(2L, fields["/_meta/nextMessageID"].GetValue<long>());
                Assert.Equal(1, fields["/mailingLists/500"]["members"]!["42"]!.GetValue<int>());
                Assert.Equal("Body", fields["/messages/1"]["body"]!.GetValue<string>());
                Assert.Equal(32, fields["/mailboxes/42/statuses/1"]["statusMask"]!.GetValue<long>());
                throw new IOException("Simulated storage failure");
            });
        await Assert.ThrowsAsync<IOException>(() => adapter.JoinWithWelcomeAsync(500,
            new JsonObject { ["displayName"] = "List", ["members"] = new JsonObject { ["42"] = 1 } },
            42, "Subject", "Body", new ClientSession { CharacterId = 42 }, default));
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mail_body_and_inbox_are_enqueued_together_before_any_notice(bool serverMail)
    {
        var writes = 0;
        var adapter = new PersistenceMailSendHostAdapter(_ => new JsonObject(),
            (_, _, _) => throw new InvalidOperationException("Unexpected separate write"),
            (_, _) => throw new InvalidOperationException("Cannot flush a failed write"),
            (_, _) => throw new NotSupportedException(),
            (_, _, _) => Task.FromResult<PersistenceMailSendRecipients?>(
                new([43], "Sender", 2, new Dictionary<long, int> { [43] = 1 })),
            () => 1_800_000_000_000, (_, _) => throw new InvalidOperationException("Unexpected notification"),
            _ => throw new InvalidOperationException("Unexpected notification ID allocation"),
            sendMailSentNotification: (_, _, _) => throw new InvalidOperationException("Unexpected mail notice"),
            writeObjectFields: (table, fields) =>
            {
                writes++;
                Assert.Equal("mail", table);
                Assert.Equal(2L, fields["/_meta/nextMessageID"].GetValue<long>());
                Assert.Equal("Body", fields["/messages/1"]["body"]!.GetValue<string>());
                Assert.Equal(1, fields["/mailboxes/43/statuses/1"]["labelMask"]!.GetValue<int>());
                Assert.Equal(!serverMail, fields.ContainsKey("/mailboxes/42/statuses/1"));
                throw new IOException("Simulated storage failure");
            },
            sendServerMail: (_, _) => throw new InvalidOperationException("Unexpected server mail notice"));

        Task send = serverMail
            ? adapter.SendServerMailAsync(42, 43, "Subject", "Body", "test-operation", default)
            : adapter.SendAsync(new MailSendRequest(42, [43], null, null, "Subject", "Body", null, null),
                new ClientSession { CharacterId = 42 }, default);
        await Assert.ThrowsAsync<IOException>(() => send);
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Welcome_and_biomass_mail_refresh_the_mailbox_without_a_server_toast(bool biomass)
    {
        const long sender = 1_000_001;
        const long recipient = 43;
        var cache = new JsonObject();
        var persisted = new JsonObject();
        var delivered = new List<(long Recipient, PyValue[] Payload)>();
        var adapter = new PersistenceMailSendHostAdapter(
            table =>
            {
                Assert.Equal("mail", table);
                return cache;
            },
            (table, path, data) =>
            {
                Assert.Equal("mail", table);
                var parts = path!.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var parent = cache;
                foreach (var key in parts[..^1])
                {
                    if (parent[key] is null)
                        parent[key] = new JsonObject();
                    parent = Assert.IsType<JsonObject>(parent[key]);
                }
                parent[parts[^1]] = data!.DeepClone();
                return new Eve.GameStore.WriteResult(true, null);
            },
            (table, _) =>
            {
                Assert.Equal("mail", table);
                persisted = (JsonObject)cache.DeepClone();
                return Task.FromResult(1);
            },
            (table, _) =>
            {
                Assert.Equal("mail", table);
                return Task.FromResult(persisted);
            },
            (_, _, _) => throw new NotSupportedException(),
            () => 1_800_000_000_000,
            (_, _) => throw new InvalidOperationException("New mail popups are created by the client."),
            _ => throw new InvalidOperationException("New mail does not allocate a notification ID."),
            sendServerMail: (owner, payload) =>
            {
                var id = Assert.IsType<PyLong>(payload[0]).Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Assert.NotNull(persisted["mailboxes"]?["43"]?["statuses"]?[id]);
                delivered.Add((owner, payload));
            });

        async Task<long?> SendAsync() => biomass
            ? await adapter.SendCharacterBiomassMailAsync(42, "Pilot", sender, "Corporation", [recipient, 42, recipient], default)
            : await adapter.SendWelcomeMailAsync(sender, "Corporation", recipient, "Pilot", default);

        var messageId = await SendAsync();
        Assert.True(messageId > 0);
        Assert.Equal(messageId, await SendAsync());
        var (owner, args) = Assert.Single(delivered);
        Assert.Equal(recipient, owner);
        Assert.Equal(8, args.Length);
        Assert.Equal(new PyLong(messageId!.Value), args[0]);
        Assert.Equal(new PyLong(sender), args[1]);
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(1_800_000_000_000)), args[2]);
        Assert.Equal(new PyLong(recipient), Assert.Single(Assert.IsType<PyList>(args[3]).Items));
        Assert.IsType<PyNone>(args[4]);
        Assert.Equal(biomass ? (PyValue)new PyLong(sender) : PyNone.Instance, args[5]);
        Assert.Equal(new PyStr(biomass ? "Pilot has permanently died" : "Welcome to New Eden"), args[6]);
        Assert.Equal(new PyLong(0), args[7]);
    }

    [PgFact]
    public async Task Mail_contact_cost_requires_approval_and_the_unread_count_survives_relog()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var sender = await rig.CreateCharacterAsync();
        var recipient = await rig.CreateCharacterAsync();
        await rig.Characters.SetCorporationAsync(recipient, 1000044);
        var payer = OpenMailSession(rig, sender, 88_071);
        var receiver = OpenMailSession(rig, recipient, 88_072);
        var wallets = new Eve.Wallet.PgWalletStore(rig.Source, rig.WalletSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallets.OpenAsync(connection, transaction, sender, 100m, 0);
            await transaction.CommitAsync();
        }

        var account = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("account"));
        await account.CallAsync(new ServiceCall { Session = receiver, Method = "SetContactCost", Args = [new PyInt(25)] });

        var mail = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("mailMgr"));
        var args = new PyValue[]
        {
            new PyList([new PyLong(recipient)]), PyNone.Instance, PyNone.Instance,
            new PyStr("Message"), new PyStr("Body"), PyNone.Instance, PyNone.Instance,
        };

        var unapproved = new ServiceCall { Session = payer, Method = "SendMail", Args = args, CallId = new PyInt(1) };
        var confirmation = await Assert.ThrowsAsync<MachoWrappedException>(async () => await mail.CallAsync(unapproved));
        Assert.Equal("ContactCostNotApproved", confirmation.Error.UserErrorMessage);
        var confirmationPayload = Assert.IsType<PyObjectEx>(confirmation.Error.Payload);
        var confirmationArgs = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(confirmationPayload.Header).Items[1]);
        Assert.Equal(Py.Dict(("totalCost", new PyLong(25)), ("totalCostISK", new PyStr("25.00 ISK"))), confirmationArgs.Items[1]);
        Assert.Equal(100m, (await wallets.GetAsync(sender))!.Isk);
        Assert.Equal(0, await UnreadAsync());

        var approved = new ServiceCall
        {
            Session = payer, Method = "SendMail", Args = args, CallId = new PyInt(2),
            Kwargs = Py.Dict(("approvedCost", new PyLong(25))),
        };
        await account.CallAsync(new ServiceCall { Session = receiver, Method = "SetContactCost", Args = [new PyInt(125)] });
        var tooExpensive = new ServiceCall
        {
            Session = payer, Method = "SendMail", Args = args, CallId = new PyInt(2),
            Kwargs = Py.Dict(("approvedCost", new PyLong(125))),
        };
        var shortfall = await Assert.ThrowsAsync<MachoWrappedException>(async () => await mail.CallAsync(tooExpensive));
        Assert.Equal("NotEnoughMoney", shortfall.Error.UserErrorMessage);
        var shortfallPayload = Assert.IsType<PyObjectEx>(shortfall.Error.Payload);
        var shortfallArgs = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(shortfallPayload.Header).Items[1]);
        Assert.Equal(Py.Dict(("amount", Py.Number(125d)), ("balance", Py.Number(100d))), shortfallArgs.Items[1]);
        Assert.Equal(0, await UnreadAsync());
        await account.CallAsync(new ServiceCall { Session = receiver, Method = "SetContactCost", Args = [new PyInt(25)] });

        var messageId = Assert.IsType<PyLong>(await mail.CallAsync(approved));
        Assert.Equal(messageId, await mail.CallAsync(approved));
        Assert.Equal(75m, (await wallets.GetAsync(sender))!.Isk);

        await rig.RestartAsync();
        Assert.Equal(1, await UnreadAsync());
        var rejoined = OpenMailSession(rig, recipient, 88_073);
        var afterRestart = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("mailMgr"));
        Assert.IsType<PyBuffer>(await afterRestart.CallAsync(new ServiceCall
        {
            Session = rejoined, Method = "GetBody", Args = [messageId, PyBool.True],
        }));
        await rig.RestartAsync();
        Assert.Equal(0, await UnreadAsync());

        async Task<long> UnreadAsync()
        {
            var selection = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("charUnboundMgr"));
            var data = Assert.IsType<PyTuple>(await selection.CallAsync(new ServiceCall
            {
                Session = new ClientSession { UserId = 1 }, Method = "GetCharacterSelectionData", Args = [],
            }));
            var row = Assert.Single(Assert.IsType<PyList>(data.Items[2]).Items,
                value => Integer(Field(value, "characterID")) == recipient);
            return Integer(Field(row, "unreadMailCount"));
        }
    }

    [PgFact]
    public async Task Body_lookup_checks_the_receiving_mailbox_and_persists_its_read_bit()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var recipient = await rig.CreateCharacterAsync();
        var other = await rig.CreateCharacterAsync();
        var session = OpenMailSession(rig, recipient, 88_063);
        var otherSession = OpenMailSession(rig, other, 88_064);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var id = Integer(await SendMailFlowAsync(dispatcher, session, [recipient]));
        var message = new PyLong(id);
        Assert.Same(PyNone.Instance, await DispatchMailFlowAsync(dispatcher, otherSession, "mailMgr", "GetBody", message, PyBool.True));
        Assert.IsType<PyBuffer>(await DispatchMailFlowAsync(dispatcher, session, "mailMgr", "GetBody", message, PyBool.False));
        var before = await StatusAsync();
        Assert.Equal(0, before & 1);
        Assert.IsType<PyBuffer>(await DispatchMailFlowAsync(dispatcher, session, "mailMgr", "GetBody", message, PyBool.True));
        Assert.Equal(before | 1, await StatusAsync());
        await DispatchMailFlowAsync(dispatcher, session, "mailMgr", "DeleteMail", new PyList([message]));
        Assert.Same(PyNone.Instance, await DispatchMailFlowAsync(dispatcher, session, "mailMgr", "GetBody", message, PyBool.True));

        async Task<long> StatusAsync()
        {
            var sync = await DispatchMailFlowAsync(dispatcher, session, "mailMgr", "SyncMail", PyNone.Instance, new PyInt(0));
            return Integer(Field(Assert.Single(Assert.IsType<PyList>(Field(sync, "mailStatus")).Items,
                row => Integer(Field(row, "messageID")) == id), "statusMask"));
        }
    }

    [PgFact]
    public async Task Deleting_the_last_copy_and_restarting_does_not_reuse_a_cached_mail_id()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var session = OpenMailSession(rig, character, 88_061);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var deleted = Integer(await SendMailFlowAsync(dispatcher, session, [character]));
        await DispatchMailFlowAsync(dispatcher, session, "mailMgr", "DeleteMail", new PyList([new PyLong(deleted)]));
        Assert.Null((await ReadGameStoreTableAsync(rig, "mail"))["messages"]![deleted.ToString()]);

        await rig.RestartAsync();
        session = OpenMailSession(rig, character, 88_062);
        dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var current = Integer(await SendMailFlowAsync(dispatcher, session, [character]));
        Assert.True(current > deleted);
        var sync = await DispatchMailFlowAsync(dispatcher, session, "mailMgr", "SyncMail", new PyLong(deleted), new PyLong(deleted));
        Assert.Contains(Assert.IsType<PyList>(Field(sync, "newMail")).Items, row => Integer(Field(row, "messageID")) == current);
    }

    [PgFact]
    public async Task Sending_to_multiple_direct_recipients_validates_the_list_in_one_read()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var sender = await rig.CreateCharacterAsync();
        var session = OpenMailSession(rig, sender, 88_064);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var recipients = new List<long>();
        for (var i = 0; i < 8; i++) recipients.Add(await rig.CreateCharacterAsync());
        foreach (var count in new[] { 2, 8 })
        {
            var reads = 0;
            using var trace = new Activity("direct mail").Start();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.TraceId == trace.TraceId && activity.GetTagItem("db.query.text") is string sql &&
                        sql.Contains($"FROM {rig.CharactersSchema}.characters WHERE id = ANY($1)", StringComparison.Ordinal))
                        Interlocked.Increment(ref reads);
                },
            };
            ActivitySource.AddActivityListener(listener);
            var id = Integer(await SendMailFlowAsync(dispatcher, session, recipients.Take(count).ToArray()));
            Assert.True(id > 0);
            Assert.Equal(1, reads);
            var boxes = (await ReadGameStoreTableAsync(rig, "mail"))["mailboxes"]!;
            foreach (var recipient in recipients.Take(count))
                Assert.NotNull(boxes[recipient.ToString()]!["statuses"]![id.ToString()]);
        }
    }

    [PgFact]
    public async Task Mailing_list_create_is_durable_without_reading_the_mail_table_back()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var owner = await rig.CreateCharacterAsync();
        var session = OpenMailSession(rig, owner, 88_001);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var reads = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.query.text") is string sql &&
                    sql.StartsWith("SELECT key, doc::text FROM", StringComparison.Ordinal) &&
                    sql.Contains($"\"{rig.GameStoreSchema}\".\"mail\"", StringComparison.Ordinal))
                    Interlocked.Increment(ref reads);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var id = Integer(await DispatchMailFlowAsync(dispatcher, session, "mailingListsMgr", "Create",
            new PyWString("Test List"), new PyInt(1), new PyInt(1), new PyInt(0)));
        Assert.Equal(0, reads);
        var saved = await ReadGameStoreTableAsync(rig, "mail");
        Assert.Equal(owner, saved["mailingLists"]![id.ToString()]!["ownerID"]!.GetValue<long>());
        Assert.Equal(1, reads);
    }

    [PgFact]
    public async Task Mailing_list_join_delivers_welcome_mail_without_duplicate_server_notification_through_host_and_restart()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var owner = await rig.CreateCharacterAsync();
        var recipient = await rig.CreateCharacterAsync();
        var ownerSession = MailSession(owner, 88_001, new RecordingPacketSink());
        var recipientSink = new RecordingPacketSink();
        var recipientSession = MailSession(recipient, 88_002, recipientSink);
        rig.Sessions.Enter(owner, ownerSession);
        rig.Sessions.Enter(recipient, recipientSession);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);

        var create = await DispatchMailFlowAsync(dispatcher, ownerSession, "mailingListsMgr", "Create",
            new PyWString("Fleet Ops"), new PyInt(1), new PyInt(1), new PyInt(0));
        var listId = Integer(create);
        Assert.True(listId >= 500_000_000);
        var welcomeBody = "<b>" + new string('w', 9_993) + "</b>";
        Assert.Same(PyNone.Instance, await DispatchMailFlowAsync(dispatcher, ownerSession,
            "mailingListsMgr", "SaveWelcomeMail", new PyLong(listId), new PyWString("Welcome"), new PyWString(welcomeBody)));
        var savedWelcome = Assert.Single(Assert.IsType<PyList>(await DispatchMailFlowAsync(dispatcher, ownerSession,
            "mailingListsMgr", "GetWelcomeMail", new PyLong(listId))).Items);
        Assert.Equal(new PyStr(welcomeBody), Field(savedWelcome, "body"));

        var joined = await DispatchMailFlowAsync(dispatcher, recipientSession, "mailingListsMgr", "Join", new PyWString("fleet ops"));
        Assert.Equal(listId, Integer(Field(joined, "id")));
        Assert.Collection(Notifications(recipientSink),
            notification => Assert.Equal("OnMailSent", notification.Name));

        var sync = await DispatchMailFlowAsync(dispatcher, recipientSession, "mailMgr", "SyncMail", PyNone.Instance, new PyInt(0));
        var newMail = Assert.IsType<PyList>(Field(sync, "newMail"));
        var header = Assert.IsType<PyObject>(Assert.Single(newMail.Items));
        var messageId = Integer(Field(header, "messageID"));
        var statusRows = Assert.IsType<PyList>(Field(sync, "mailStatus"));
        Assert.Equal(32, Integer(Field(Assert.Single(statusRows.Items), "statusMask")));
        Assert.Equal(0, Integer(Field(Assert.Single(statusRows.Items), "labelMask")));
        Assert.Equal(new PyInt(listId), Field(header, "toListID"));
        Assert.Equal(new PyStr("Welcome"), Field(header, "title"));
        Assert.Single(Assert.IsType<PyList>(Field(sync, "mailStatus")).Items);

        var compressed = Assert.IsType<PyBuffer>(await DispatchMailFlowAsync(dispatcher, recipientSession,
            "mailMgr", "GetBody", new PyLong(messageId), PyBool.False));
        using var input = new MemoryStream(compressed.Value.ToArray());
        using var decompressor = new ZLibStream(input, CompressionMode.Decompress);
        using var body = new MemoryStream();
        await decompressor.CopyToAsync(body);
        Assert.Equal(welcomeBody, Encoding.UTF8.GetString(body.ToArray()));

        var notificationMgr = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("notificationMgr"));
        Assert.Empty(Assert.IsType<PyList>(await CallAsync(notificationMgr, "GetUnprocessed", recipientSession)).Items);

        var persistedMail = await ReadGameStoreTableAsync(rig, "mail");
        var savedMessage = Assert.IsType<System.Text.Json.Nodes.JsonObject>(persistedMail["messages"]?[messageId.ToString()]);
        Assert.Equal(listId, savedMessage["senderID"]!.GetValue<long>());
        Assert.Equal(listId, savedMessage["toListID"]!.GetValue<long>());
        Assert.Equal("Fleet Ops", savedMessage["senderName"]!.GetValue<string>());
        Assert.Equal(welcomeBody, savedMessage["body"]!.GetValue<string>());
        Assert.Equal(32, savedMessage["statusMask"]!.GetValue<long>());
        Assert.Equal(32, persistedMail["mailboxes"]![recipient.ToString()]!["statuses"]![messageId.ToString()]!["statusMask"]!.GetValue<long>());
        Assert.Equal(0, persistedMail["mailboxes"]![recipient.ToString()]!["statuses"]![messageId.ToString()]!["labelMask"]!.GetValue<int>());

        await rig.RestartAsync();
        ownerSession = MailSession(owner, 88_001, new RecordingPacketSink());
        recipientSession = MailSession(recipient, 88_002, recipientSink);
        rig.Sessions.Enter(owner, ownerSession);
        rig.Sessions.Enter(recipient, recipientSession);
        dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        joined = await DispatchMailFlowAsync(dispatcher, recipientSession, "mailingListsMgr", "Join", new PyWString("fleet ops"));
        Assert.Equal(listId, Integer(Field(joined, "id")));
        sync = await DispatchMailFlowAsync(dispatcher, recipientSession, "mailMgr", "SyncMail", PyNone.Instance, new PyInt(0));
        Assert.Single(Assert.IsType<PyList>(Field(sync, "newMail")).Items);
        Assert.Empty(Assert.IsType<PyList>(await CallAsync(
            Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("notificationMgr")), "GetUnprocessed", recipientSession)).Items);
        Assert.Single((await ReadGameStoreTableAsync(rig, "mail"))["messages"]!.AsObject());

        static ClientSession MailSession(long characterId, long sessionId, RecordingPacketSink sink)
        {
            var session = new ClientSession(sink) { SessionId = sessionId, ClientId = sessionId, CharacterId = characterId, UserId = 1 };
            session.Set("charid", new PyLong(characterId));
            return session;
        }
    }

    [PgFact]
    public async Task Mailing_list_send_welcome_mail_broadcasts_as_an_automated_list_message_through_host_and_restart()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var owner = await rig.CreateCharacterAsync();
        var recipient = await rig.CreateCharacterAsync();
        var ownerSink = new RecordingPacketSink();
        var recipientSink = new RecordingPacketSink();
        var ownerSession = MailSession(owner, 88_011, ownerSink);
        var recipientSession = MailSession(recipient, 88_012, recipientSink);
        rig.Sessions.Enter(owner, ownerSession);
        rig.Sessions.Enter(recipient, recipientSession);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);

        var listId = Integer(await DispatchMailFlowAsync(dispatcher, ownerSession,
            "mailingListsMgr", "Create", new PyWString("Ops"), new PyInt(1), new PyInt(1), new PyInt(0)));
        await DispatchMailFlowAsync(dispatcher, ownerSession, "mailingListsMgr", "SaveWelcomeMail",
            new PyLong(listId), new PyWString("Welcome"), new PyWString("Fleet briefing"));
        await DispatchMailFlowAsync(dispatcher, recipientSession, "mailingListsMgr", "Join", new PyWString("ops"));

        var response = await DispatchMailFlowAsync(dispatcher, ownerSession, "mailingListsMgr", "SendWelcomeMail",
            new PyLong(listId), new PyWString("Welcome"), new PyWString("Fleet briefing"));
        var manualMessageId = Integer(response);
        Assert.True(manualMessageId > 0);

        var persistedMail = await ReadGameStoreTableAsync(rig, "mail");
        var message = Assert.IsType<System.Text.Json.Nodes.JsonObject>(persistedMail["messages"]?[manualMessageId.ToString()]);
        Assert.Equal(listId, message["senderID"]!.GetValue<long>());
        Assert.Equal("Ops", message["senderName"]!.GetValue<string>());
        Assert.Equal(listId, message["toListID"]!.GetValue<long>());
        Assert.Equal(32, message["statusMask"]!.GetValue<long>());
        Assert.Empty(message["toCharacterIDs"]!.AsArray());
        foreach (var characterId in new[] { owner, recipient })
        {
            Assert.Equal(32, persistedMail["mailboxes"]![characterId.ToString()]!["statuses"]![manualMessageId.ToString()]!["statusMask"]!.GetValue<long>());
            Assert.Equal(0, persistedMail["mailboxes"]![characterId.ToString()]!["statuses"]![manualMessageId.ToString()]!["labelMask"]!.GetValue<int>());
        }

        var ownerSync = await DispatchMailFlowAsync(dispatcher, ownerSession, "mailMgr", "SyncMail", PyNone.Instance, new PyInt(0));
        var ownerStatus = Assert.IsType<PyList>(Field(ownerSync, "mailStatus"));
        Assert.Contains(ownerStatus.Items, row => Integer(Field(row, "messageID")) == manualMessageId &&
            Integer(Field(row, "statusMask")) == 32 && Integer(Field(row, "labelMask")) == 0);
        var ownerMailSent = Assert.Single(Notifications(ownerSink), notification => notification.Name == "OnMailSent");
        Assert.Equal(listId, Integer(ownerMailSent.Args[1]));
        Assert.Equal(32, Integer(ownerMailSent.Args[7]));

        var recipientMailSent = Notifications(recipientSink).Where(notification => notification.Name == "OnMailSent").ToArray();
        Assert.Equal(2, recipientMailSent.Length);
        Assert.Equal(listId, Integer(recipientMailSent[^1].Args[1]));
        Assert.Equal(32, Integer(recipientMailSent[^1].Args[7]));

        await rig.RestartAsync();
        ownerSession = MailSession(owner, 88_011, new RecordingPacketSink());
        recipientSession = MailSession(recipient, 88_012, new RecordingPacketSink());
        rig.Sessions.Enter(owner, ownerSession);
        rig.Sessions.Enter(recipient, recipientSession);
        dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var recipientMail = await DispatchMailFlowAsync(dispatcher, recipientSession, "mailMgr", "SyncMail", PyNone.Instance, new PyInt(0));
        Assert.Equal(2, Assert.IsType<PyList>(Field(recipientMail, "newMail")).Items.Count);
        Assert.Equal(2, (await ReadGameStoreTableAsync(rig, "mail"))["messages"]!.AsObject().Count);

        static ClientSession MailSession(long characterId, long sessionId, RecordingPacketSink sink)
        {
            var session = new ClientSession(sink) { SessionId = sessionId, ClientId = sessionId, CharacterId = characterId, UserId = 1 };
            session.Set("charid", new PyLong(characterId));
            return session;
        }
    }

    [PgFact]
    public async Task Muted_list_members_receive_announcements_without_an_inbox_label_and_cannot_post()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var owner = await rig.CreateCharacterAsync();
        var member = await rig.CreateCharacterAsync();
        var ownerSession = OpenMailSession(rig, owner, 88_021);
        var memberSession = OpenMailSession(rig, member, 88_022);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);

        var listId = Integer(await DispatchMailFlowAsync(dispatcher, ownerSession, "mailingListsMgr", "Create",
            new PyWString("Announcements"), new PyInt(1), new PyInt(0), new PyInt(0)));
        var joined = await DispatchMailFlowAsync(dispatcher, memberSession, "mailingListsMgr", "Join", new PyWString("announcements"));
        Assert.Equal(PyBool.True, Field(joined, "isMuted"));

        var listOnly = Integer(await SendMailFlowAsync(dispatcher, ownerSession, [], listId));
        var alsoDirect = Integer(await SendMailFlowAsync(dispatcher, ownerSession, [member], listId));
        Assert.True(listOnly > 0);
        Assert.True(alsoDirect > listOnly);
        Assert.Same(PyNone.Instance, await SendMailFlowAsync(dispatcher, memberSession, [], listId));
        Assert.Equal(0, await MailLabelAsync(dispatcher, memberSession, listOnly));
        Assert.Equal(1, await MailLabelAsync(dispatcher, memberSession, alsoDirect));
        var notice = Assert.Single(Notifications(Assert.IsType<RecordingPacketSink>(memberSession.Sink)),
            notification => notification.Name == "OnMailSent" && Integer(notification.Args[0]) == listOnly);
        Assert.Equal(listId, Integer(notice.Args[4]));
    }

    [PgFact]
    public async Task Corporation_and_alliance_mail_only_add_inbox_for_direct_recipients()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var sender = await rig.CreateCharacterAsync();
        var groupOnly = await rig.CreateCharacterAsync();
        var alsoDirect = await rig.CreateCharacterAsync();
        const long corporationId = CharacterHostRigCorporation;
        const long allianceId = 990_001_001;
        foreach (var pilot in new[] { sender, groupOnly, alsoDirect })
        {
            await rig.AddCorporationMemberAsync(pilot);
            await rig.Characters.SetCorporationAsync(pilot, corporationId);
        }
        async Task RunAsync(string sql, params object[] values)
        {
            await using var command = rig.Source.CreateCommand(sql);
            foreach (var value in values) command.Parameters.AddWithValue(value);
            await command.ExecuteNonQueryAsync();
        }
        await RunAsync($"INSERT INTO {rig.CorporationsSchema}.owner_names(owner_id, name_key, ticker_key) VALUES ($1, 'mail-label-alliance', 'MLA')", allianceId);
        await RunAsync($"INSERT INTO {rig.CorporationsSchema}.alliances(id,name,short_name,description,url,executor_corporation_id,creator_corporation_id,creator_character_id,created_ms,founding_key) VALUES ($1,'Mail Label Alliance','MLA','','',$2,$2,$3,0,'mail-label-alliance')", allianceId, corporationId, sender);
        await RunAsync($"INSERT INTO {rig.CorporationsSchema}.alliance_members(alliance_id,corporation_id,started_ms,chosen_executor_id) VALUES ($1,$2,0,$2)", allianceId, corporationId);
        await RunAsync($"UPDATE {rig.CorporationsSchema}.corporations SET ceo_id = $3, alliance_id = $1 WHERE id = $2", allianceId, corporationId, sender);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var senderSession = OpenMailSession(rig, sender, 88_031);
        var groupSession = OpenMailSession(rig, groupOnly, 88_032);
        var directSession = OpenMailSession(rig, alsoDirect, 88_033);

        foreach (var (organizationId, groupLabel) in new[] { (corporationId, 4), (allianceId, 8) })
        {
            var messageId = Integer(await SendMailFlowAsync(dispatcher, senderSession, [alsoDirect], organizationId: organizationId));
            Assert.True(messageId > 0);
            Assert.Equal(groupLabel, await MailLabelAsync(dispatcher, groupSession, messageId));
            Assert.Equal(groupLabel | 1, await MailLabelAsync(dispatcher, directSession, messageId));
            Assert.Equal(groupLabel | 2, await MailLabelAsync(dispatcher, senderSession, messageId));
        }
    }

    [PgFact]
    public async Task List_members_can_be_cleared_independently_of_the_default_and_operators_can_demote_themselves()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var owner = await rig.CreateCharacterAsync();
        var first = await rig.CreateCharacterAsync();
        var second = await rig.CreateCharacterAsync();
        var ownerSession = OpenMailSession(rig, owner, 88_041);
        var firstSession = OpenMailSession(rig, first, 88_042);
        var secondSession = OpenMailSession(rig, second, 88_043);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        const string name = "Operations";
        var listId = Integer(await DispatchMailFlowAsync(dispatcher, ownerSession, "mailingListsMgr", "Create",
            new PyStr(name), new PyInt(1), new PyInt(0), new PyInt(0)));
        var list = new PyLong(listId);
        foreach (var session in new[] { firstSession, secondSession })
        {
            var joined = await DispatchMailFlowAsync(dispatcher, session, "mailingListsMgr", "Join", new PyStr(name));
            Assert.Equal(PyBool.True, Field(joined, "isMuted"));
        }

        await ChangeRoleAsync(ownerSession, "SetMembersClear", first);
        AssertRoleNotice(firstSession, "OnMailingListSetClear");
        Assert.True(Integer(await SendMailFlowAsync(dispatcher, firstSession, [], listId)) > 0);
        await ChangeRoleAsync(ownerSession, "SetMembersOperator", first, second);
        await ChangeRoleAsync(firstSession, "SetMembersClear", first, second, owner);
        await ChangeRoleAsync(secondSession, "SetMembersMuted", second);
        AssertRoleNotice(secondSession, "OnMailingListSetMuted");
        AssertRoleNotice(firstSession, "OnMailingListSetClear", expectedCount: 2);

        await rig.RestartAsync();
        dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        foreach (var (pilot, muted, isOwner) in new[] { (first, false, false), (second, true, false), (owner, false, true) })
        {
            var session = OpenMailSession(rig, pilot, pilot);
            var joined = Assert.Single(Assert.IsType<PyDict>(await DispatchMailFlowAsync(dispatcher, session,
                "mailingListsMgr", "GetJoinedLists")).Entries).Value;
            Assert.Equal(PyValue.Of(muted), Field(joined, "isMuted"));
            Assert.Equal(PyBool.False, Field(joined, "isOperator"));
            Assert.Equal(PyValue.Of(isOwner), Field(joined, "isOwner"));
        }

        Task<PyValue> ChangeRoleAsync(ClientSession session, string method, params long[] targets) =>
            DispatchMailFlowAsync(dispatcher, session, "mailingListsMgr", method, list,
                new PyList([.. targets.Select(id => (PyValue)new PyLong(id))]));

        void AssertRoleNotice(ClientSession session, string method, int expectedCount = 1)
        {
            var notices = Notifications(Assert.IsType<RecordingPacketSink>(session.Sink))
                .Where(notification => notification.Name == method).ToArray();
            Assert.Equal(expectedCount, notices.Length);
            Assert.All(notices, notice => Assert.Equal(listId, Integer(Assert.Single(notice.Args))));
        }
    }

    [PgFact]
    public async Task Punctuation_distinguishes_list_names_even_when_a_saved_key_predates_the_fix()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var owner = await rig.CreateCharacterAsync();
        var member = await rig.CreateCharacterAsync();
        var ownerSession = OpenMailSession(rig, owner, 88_051);
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var hyphenated = Integer(await DispatchMailFlowAsync(dispatcher, ownerSession, "mailingListsMgr", "Create",
            new PyStr("Fleet-Ops")));
        Assert.True(hyphenated > 0);
        await using (var command = rig.Source.CreateCommand($"""
            UPDATE {rig.GameStoreSchema}.mail SET doc = jsonb_set(doc, ARRAY[$1::text, 'name'], '"fleetops"'::jsonb)
            WHERE key = 'mailingLists';
            """))
        {
            command.Parameters.AddWithValue(hyphenated);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        await rig.RestartAsync();
        ownerSession = OpenMailSession(rig, owner, 88_051);
        var memberSession = OpenMailSession(rig, member, 88_052);
        dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        var unhyphenated = Integer(await DispatchMailFlowAsync(dispatcher, ownerSession, "mailingListsMgr", "Create",
            new PyStr("FleetOps")));
        Assert.True(unhyphenated > 0);
        Assert.NotEqual(hyphenated, unhyphenated);

        foreach (var (input, id, key) in new[] { ("FLEET - OPS", hyphenated, "fleet-ops"), ("Fleet Ops", unhyphenated, "fleetops") })
        {
            var joined = await DispatchMailFlowAsync(dispatcher, memberSession, "mailingListsMgr", "Join", new PyStr(input));
            Assert.Equal(id, Integer(Field(joined, "id")));
            Assert.Equal(new PyStr(key), Field(joined, "name"));
        }
        var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("mailingListsMgr"));
        await Assert.ThrowsAsync<MachoWrappedException>(() => CallAsync(service, "Create", ownerSession, new PyStr("Fleet - Ops")));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(101L)]
    [InlineData(105L)]
    public async Task Mailing_list_expansion_reads_distinct_members_and_owner_in_one_batch(long ownerId)
    {
        var members = new JsonObject { ["102"] = 0, ["101"] = 1, ["103"] = 1, ["invalid"] = 1, ["0"] = 1 };
        var calls = new List<long[]>();
        using var cancellation = new CancellationTokenSource();

        var found = await CharacterServicesComposition.ResolveMailingListMembersAsync(
            members, ownerId, ReadCharactersAsync, cancellation.Token);

        Assert.Equal(ownerId == 105 ? new long[] { 102, 101, 103, 105 } : [102, 101, 103], Assert.Single(calls));
        Assert.Equal(ownerId == 105 ? new long[] { 102, 101, 105 } : [102, 101], found);

        Task<IReadOnlyList<Character>> ReadCharactersAsync(IEnumerable<long> ids, CancellationToken token)
        {
            Assert.Equal(cancellation.Token, token);
            var requested = ids.ToArray();
            calls.Add(requested);
            return Task.FromResult<IReadOnlyList<Character>>(
                [.. requested.Where(id => id is 101 or 102 or 105).Order().Select(id => new Character(
                    id, 0, string.Empty, 0, 0, 0, 0, 0, 0, 0, null, null, 0, 0, 0, 0, 0, null, default, null, null))]);
        }
    }

    private static ClientSession OpenMailSession(CharacterHostRig rig, long characterId, long sessionId)
    {
        var session = new ClientSession(new RecordingPacketSink())
        {
            SessionId = sessionId, ClientId = sessionId, CharacterId = characterId, UserId = 1,
        };
        session.Set("charid", new PyLong(characterId));
        rig.Sessions.Enter(characterId, session);
        return session;
    }

    private static Task<PyValue> SendMailFlowAsync(
        PacketDispatcher dispatcher, ClientSession session, long[] direct, long? listId = null, long? organizationId = null) =>
        DispatchMailFlowAsync(dispatcher, session, "mailMgr", "SendMail",
            new PyList([.. direct.Select(id => (PyValue)new PyLong(id))]),
            listId is { } list ? new PyLong(list) : PyNone.Instance,
            organizationId is { } organization ? new PyList([new PyLong(organization)]) : PyNone.Instance,
            new PyStr("Announcement"), new PyStr("Schedule update"), new PyInt(0), new PyInt(0));

    private static async Task<long> MailLabelAsync(PacketDispatcher dispatcher, ClientSession session, long messageId)
    {
        var result = await DispatchMailFlowAsync(dispatcher, session, "mailMgr", "SyncMail", PyNone.Instance, new PyInt(0));
        var rows = Assert.IsType<PyList>(Field(result, "mailStatus"));
        return Integer(Field(Assert.Single(rows.Items, row => Integer(Field(row, "messageID")) == messageId), "labelMask"));
    }

    private static async Task<PyValue> DispatchMailFlowAsync(
        PacketDispatcher dispatcher,
        ClientSession session,
        string service,
        string method,
        params PyValue[] arguments)
    {
        var callId = Interlocked.Increment(ref _nextMailFlowCallId);
        var source = new MachoAddress(AddressKind.Client, CallId: new PyLong(callId), ClientId: new PyInt(session.ClientId));
        var destination = MachoAddress.Any(service).Encode();
        var body = new PyTuple([PyNone.Instance, new PyStr(method), new PyTuple(arguments), new PyDict([])]);
        var payload = new PyTuple([new PyTuple([PyBool.True, new PySubStream(body)])]);
        var request = new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"), new PyTuple([
            new PyInt(MachoMessage.CallReq), source.Encode(), destination, new PyInt(7), payload, new PyDict([]),
            PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
            PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance]));
        var sink = Assert.IsType<RecordingPacketSink>(session.Sink);
        var before = sink.Sent.Count;
        Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), session));
        var packet = sink.Sent.Skip(before).Last(item => MailFlowPacketType(item) is MachoMessage.CallRsp or MachoMessage.ErrorResponse);
        Assert.Equal(MachoMessage.CallRsp, MailFlowPacketType(packet));
        var fields = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args).Items;
        return Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(fields[4]).Items[0]).Decoded!;
    }

    private static long MailFlowPacketType(PyValue packet) =>
        Assert.IsType<PyInt>(Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args).Items[0]).Value;

    private static long _nextMailFlowCallId = 92_000;
}
