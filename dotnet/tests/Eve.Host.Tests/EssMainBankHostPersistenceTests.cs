using System.Collections.Concurrent;
using System.Diagnostics;
using Eve.Data;
using Eve.Inventory;
using Eve.Host;
using Eve.Marshal;
using Eve.Macho;
using Eve.Services;
using Eve.Services.Space;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task A_reserve_bank_key_is_selected_from_the_pilots_current_ship()
    {
        const int typeId = 55914;
        const long pilotId = 140_000_001;
        const long shipId = 98_000_012;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "ess_keys_" + Guid.NewGuid().ToString("N")[..10];
        try
        {
            await PgItemStore.MigrateAsync(source, schema);
            var items = new PgItemStore(source, schema);
            await using var connection = await source.OpenConnectionAsync();
            long elsewhere;
            long first;
            long second;
            await using (var seed = await connection.BeginTransactionAsync())
            {
                elsewhere = await items.CreateAsync(connection, seed, new NewItem(typeId, pilotId, shipId + 1, ItemFlags.Cargo, 2, false));
                first = await items.CreateAsync(connection, seed, new NewItem(typeId, pilotId, shipId, ItemFlags.Cargo, 2, false));
                second = await items.CreateAsync(connection, seed, new NewItem(typeId, pilotId, shipId, ItemFlags.Cargo, 2, false));
                await seed.CommitAsync();
            }

            await using (var transaction = await connection.BeginTransactionAsync())
            {
                using var lookup = new Activity("reserve bank key lookup").Start();
                var commands = new ConcurrentQueue<string>();
                using var listener = new ActivityListener
                {
                    ShouldListenTo = activitySource => activitySource.Name == "Npgsql",
                    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                    ActivityStopped = activity =>
                    {
                        if (activity.ParentId == lookup.Id && activity.GetTagItem("db.query.text") is string sql)
                            commands.Enqueue(sql);
                    },
                };
                ActivitySource.AddActivityListener(listener);

                Assert.True(await CharacterServicesComposition.ConsumeEssKeyAsync(
                    items, connection, transaction, pilotId, shipId, typeId, CancellationToken.None));
                Assert.Contains("WHERE location_id = $1 AND owner_id = $2 ORDER BY id", commands.First());
                await transaction.CommitAsync();
            }

            Assert.Equal(2L, (await items.GetAsync(elsewhere))!.Quantity);
            Assert.Equal(1L, (await items.GetAsync(first))!.Quantity);
            Assert.Equal(2L, (await items.GetAsync(second))!.Quantity);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Ess_main_bank_calls_use_host_wire_and_persist_state_with_client_notifications()
    {
        const int systemId = 30_000_142;
        const long characterId = 140_000_001;
        const long shipId = 98_000_012;
        const long essId = 1_030_000_000_001;
        const long now = 1_700_000_000_000;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var walletSchema = "ew_" + suffix;
        var essSchema = "es_" + suffix;
        try
        {
            await PgWalletStore.MigrateAsync(source, walletSchema);
            await PgEssStore.MigrateAsync(source, essSchema);
            var store = new PgEssStore(
                source,
                new WalletTransactions(source, walletSchema),
                essSchema,
                holderOf: (_, holderCharacterId, _, _) => ValueTask.FromResult<EssHolder?>(
                    holderCharacterId == characterId ? new(true, true, 50, shipId) : null),
                consumeKey: (_, _, _, _, _, _) => ValueTask.FromResult(true),
                quadrantOf: _ => EssReserveKeys.All[0].Quadrant);
            await store.RegisterAsync(systemId, essId, ownerId: 98_000_001, now);
            await store.CreditAsync(systemId, 10_000, 2_000);
            const int secondSystemId = systemId + 1;
            await store.RegisterAsync(secondSystemId, essId + 1, ownerId: null, now);
            await store.CreditAsync(secondSystemId, 6_000, 500);

            var service = new EssMgrService(new EssMgrCallbacks(
                ReadSystemStateAsync: async (requestedSystemId, cancellationToken) =>
                {
                    var state = requestedSystemId == systemId
                        ? await store.ReadAsync(systemId, cancellationToken)
                        : null;
                    return state is null ? null : PgEssStore.ToClient(state);
                },
                ExecuteAsync: async (request, cancellationToken) => await store.ExecuteAsync(request, now, cancellationToken),
                ReadTheftsAsync: store.ReadClientTheftsAsync));
            Eve.Services.ClientSession? openedSession = null;
            Start(
                configure: registry =>
                {
                    registry.Register(service);
                    registry.Register(new DynamicResourceCacheMgrService(listSystems: store.ListAgencySystemsAsync));
                },
                sessionOpened: session =>
                {
                    openedSession = session;
                    session.CharacterId = characterId;
                    session.Set("solarsystemid2", new PyInt(systemId));
                    session.Set("shipid", new PyLong(shipId));
                });
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            await front.ReceiveAsync();
            Assert.NotNull(openedSession);

            var agency = Assert.IsType<PyDict>(await HostRpcAsync(
                front, open, 100, "dynamicResourceCacheMgr", "GetESSAgencyData"));
            Assert.Equal(2, agency.Entries.Count);
            var local = Assert.IsType<PyDict>(Assert.Single(agency.Entries, entry => entry.Key == new PyInt(systemId)).Value);
            Assert.Equal(new PyInt(10_000), Field(local, "mainValue"));
            Assert.Equal(new PyInt(2_000), Field(local, "reserveValue"));
            Assert.Same(PyBool.False, Field(local, "vaultOpen"));
            var remote = Assert.IsType<PyDict>(Assert.Single(agency.Entries, entry => entry.Key == new PyInt(secondSystemId)).Value);
            Assert.Equal(new PyInt(6_000), Field(remote, "mainValue"));
            Assert.Equal(new PyInt(500), Field(remote, "reserveValue"));

            long callId = 0;
            async Task<PyValue> Rpc(string method, params PyValue[] args)
            {
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                    Packets.Call(open, ++callId, "essMgr", method, args))));
                while (true)
                {
                    var reply = Assert.IsType<Send>(await front.ReceiveAsync());
                    var response = MarshalCodec.Decode(reply.Payload);
                    var packet = Assert.IsType<MachoPacket>(
                        MachoPacket.Decode(Assert.IsType<PyTuple>(Assert.IsType<PyObject>(response).Args)));
                    if (packet.Type == MachoMessage.CallRsp)
                    {
                        return Result(response)
                            ?? throw new Xunit.Sdk.XunitException($"{method} had no Host RPC result");
                    }
                    Assert.Contains(packet.Type, new[]
                    {
                        MachoMessage.Notification,
                        MachoMessage.SessionChangeNotification,
                        MachoMessage.SessionInitialStateNotification,
                    });
                }
            }

            async Task<PyTuple> AssertNotification(string name)
            {
                var sent = Assert.IsType<Send>(await front.ReceiveAsync());
                var fields = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(MarshalCodec.Decode(sent.Payload)).Args);
                var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(fields));
                Assert.Equal(MachoMessage.Notification, packet.Type);
                Assert.Equal(name, packet.Dest.BroadcastId);
                Assert.Equal("clientID", packet.Dest.IdType);
                var payload = Assert.IsType<PyTuple>(packet.Payload);
                var body = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(payload.Items[0]).Items[1]);
                var inner = Assert.IsType<PyTuple>(MarshalCodec.Decode(body.Value.ToArray()));
                return Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(inner.Items[1]).Items[1]);
            }

            var initial = Assert.IsType<PyDict>(await Rpc("GetDataForClientSolarSystem"));
            Assert.Equal(new PyInt(systemId), Field(initial, "solarSystemID"));
            Assert.Equal(new PyInt(10_000), Field(initial, "mainValue"));
            Assert.Equal(new PyInt(2_000), Field(initial, "reserveValue"));
            Assert.Empty(Assert.IsType<PyDict>(Field(initial, "mainBankLink")).Entries);
            Assert.Equal(new PyLong(DateTimeOffset.FromUnixTimeMilliseconds(now + EssRules.AutoPayIntervalMs).ToFileTime()),
                Field(initial, "nextScheduledAutopayment"));
            Assert.Equal(new PyLong(DateTimeOffset.FromUnixTimeMilliseconds(now).ToFileTime()),
                Field(initial, "lastAutopayment"));
            Assert.Same(PyBool.False, await Rpc("IsClientLinkedToReserveBank"));
            Assert.Empty(Assert.IsType<PyList>(await Rpc("GetMainBankTheftsForClientSolarSystem")).Items);
            Assert.Empty(Assert.IsType<PyList>(await Rpc("GetReserveBankTheftsForClientSolarSystem")).Items);

            Assert.Same(PyNone.Instance, await Rpc("AttemptLinkToMainBank"));
            var linkArgs = await AssertNotification("OnESSMainBankLinkNotification");
            Assert.Equal(new PyInt(systemId), linkArgs.Items[0]);
            var changedArgs = await AssertNotification("OnSystemESSDataChanged");
            Assert.Equal(new PyInt(systemId), changedArgs.Items[0]);
            var linkNotificationData = Assert.IsType<PyDict>(changedArgs.Items[1]);
            Assert.Equal(new PyLong(DateTimeOffset.FromUnixTimeMilliseconds(now + EssRules.AutoPayIntervalMs).ToFileTime()),
                Field(linkNotificationData, "nextScheduledAutopayment"));
            Assert.Equal(new PyLong(DateTimeOffset.FromUnixTimeMilliseconds(now).ToFileTime()),
                Field(linkNotificationData, "lastAutopayment"));
            var linked = await store.ReadAsync(systemId);
            Assert.NotNull(linked?.MainLink);
            Assert.Equal(characterId, linked!.MainLink!.CharacterId);
            Assert.Equal(shipId, linked.MainLink.ShipId);

            var payload = Assert.IsType<PyDict>(await Rpc("GetDataForClientSolarSystem"));
            var mainLink = Assert.IsType<PyDict>(Field(payload, "mainBankLink"));
            Assert.Equal(linked.MainLink.Id, T(Field(mainLink, "linkID")));
            Assert.Equal(new PyInt(characterId), Field(mainLink, "characterID"));
            Assert.Equal(new PyLong(DateTimeOffset.FromUnixTimeMilliseconds(now).ToFileTime()), Field(mainLink, "startedAt"));
            Assert.Equal(new PyLong(DateTimeOffset.FromUnixTimeMilliseconds(now + EssRules.LinkDurationMs).ToFileTime()),
                Field(mainLink, "completesAt"));

            Assert.Same(PyNone.Instance, await Rpc("AttemptLinkToMainBank"));
            var stillLinked = await store.ReadAsync(systemId);
            Assert.NotNull(stillLinked?.MainLink);
            Assert.Equal(linked.MainLink.Id, stillLinked!.MainLink!.Id);

            Assert.Same(PyNone.Instance, await Rpc("RequestMainBankUnlink"));
            var disconnectArgs = await AssertNotification("OnMainBankPlayerLinkDisconnected");
            var disconnect = Assert.IsType<PyDict>(disconnectArgs.Items[0]);
            Assert.Equal(new PyInt(systemId), Field(disconnect, "solarSystemID"));
            Assert.Equal(new PyInt(characterId), Field(disconnect, "characterID"));
            Assert.Equal(linked.MainLink.Id, T(Field(disconnect, "linkID")));
            Assert.Equal(new PyInt(0), Field(disconnect, "reason"));
            changedArgs = await AssertNotification("OnSystemESSDataChanged");
            Assert.Equal(new PyInt(systemId), changedArgs.Items[0]);
            Assert.Empty(Assert.IsType<PyDict>(Field(Assert.IsType<PyDict>(changedArgs.Items[1]), "mainBankLink")).Entries);
            var unlinked = await store.ReadAsync(systemId);
            Assert.Null(unlinked?.MainLink);
            Assert.Empty(Assert.IsType<PyList>(await Rpc("GetMainBankTheftsForClientSolarSystem")).Items);

            var reserveKey = EssReserveKeys.All[0];
            Assert.Same(PyNone.Instance, await Rpc("RequestUnlockReserveBank", new PyInt(reserveKey.KeyTypeId)));
            changedArgs = await AssertNotification("OnSystemESSDataChanged");
            var opened = await store.ReadAsync(systemId);
            Assert.Equal(reserveKey.TotalPulses, opened!.PulsesRemaining);
            Assert.Equal(new PyInt(reserveKey.TotalPulses),
                Field(Assert.IsType<PyDict>(changedArgs.Items[1]), "reserveBankPulsesRemaining"));

            Assert.Same(PyNone.Instance, await Rpc("AttemptLinkToReserveBank"));
            linkArgs = await AssertNotification("OnESSReserveBankLinkNotification");
            Assert.Equal(new PyInt(systemId), linkArgs.Items[0]);
            changedArgs = await AssertNotification("OnSystemESSDataChanged");
            Assert.Equal(new PyInt(systemId), changedArgs.Items[0]);
            Assert.True((await store.ReadAsync(systemId))!.ReserveLinked.Contains(characterId));
            Assert.Same(PyBool.True, await Rpc("IsClientLinkedToReserveBank"));

            Assert.Same(PyNone.Instance, await Rpc("RequestReserveBankUnlink"));
            var reserveDisconnect = await AssertNotification("OnReserveBankPlayerLinkDisconnected");
            var reserveDisconnectData = Assert.IsType<PyDict>(reserveDisconnect.Items[0]);
            Assert.Equal(new PyInt(systemId), Field(reserveDisconnectData, "solarSystemID"));
            Assert.Equal(new PyInt(characterId), Field(reserveDisconnectData, "characterID"));
            Assert.Equal(new PyInt(0), Field(reserveDisconnectData, "reason"));
            changedArgs = await AssertNotification("OnSystemESSDataChanged");
            Assert.Equal(new PyInt(systemId), changedArgs.Items[0]);
            Assert.False((await store.ReadAsync(systemId))!.ReserveLinked.Contains(characterId));
            Assert.Same(PyBool.False, await Rpc("IsClientLinkedToReserveBank"));
        }
        finally
        {
            foreach (var schema in new[] { walletSchema, essSchema })
            {
                await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await drop.ExecuteNonQueryAsync();
            }
        }
    }
}
