using Eve.Corporations;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task Corporate_insurance_accepts_local_office_hulls_and_uses_the_purchase_wallet_for_payout()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        const long corporation = CharacterHostRigCorporation;
        const int walletKey = 1001;
        const int hullType = 587;
        const decimal openingBalance = 1_000_000m;
        var character = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(character);
        var roles = CorporationRoles.Accountant | CorporationRoles.WalletTakeRole(walletKey);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            UPDATE {rig.CorporationsSchema}.members SET roles = @roles WHERE character_id = @character;
            INSERT INTO {rig.WalletSchema}.balances (owner_id, account_key, isk, plex)
            VALUES (@corporation, 1000, 0, 0), (@corporation, @walletKey, @openingBalance, 0)
            ON CONFLICT (owner_id, account_key) DO UPDATE SET isk = EXCLUDED.isk;
            """, connection))
        {
            command.Parameters.AddWithValue("character", character);
            command.Parameters.AddWithValue("roles", roles);
            command.Parameters.AddWithValue("corporation", corporation);
            command.Parameters.AddWithValue("walletKey", walletKey);
            command.Parameters.AddWithValue("openingBalance", openingBalance);
            await command.ExecuteNonQueryAsync();
        }

        var folder = await rig.AddCorporationOfficeAsync(corporation);
        var office = Assert.IsType<CorporationOffice>(await new CorporationOfficeStore(rig.Source, rig.CorporationsSchema)
            .ActiveAtStationAsync(corporation, rig.Station));
        var directHull = await GiveItemAsync(rig, corporation, hullType, rig.Station, ItemFlags.CorpSAG1, true);
        var folderHull = await GiveItemAsync(rig, corporation, hullType, folder, ItemFlags.CorpSAG1, true);
        var officeHull = await GiveItemAsync(rig, corporation, hullType, office.OfficeId, ItemFlags.CorpSAG1, true);
        var nestedHull = await GiveItemAsync(rig, corporation, hullType, folderHull, ItemFlags.CorpSAG1, true);
        var session = new ClientSession { SessionId = character, CharacterId = character };
        session.Set("corpid", new PyLong(corporation));
        session.Set("corprole", new PyLong(roles));
        session.Set("stationid", new PyLong(rig.Station));
        var registry = rig.Registry.Lookup("corpRegistry")!;
        Task<PyValue> Call(IService service, string method, params PyValue[] args) =>
            service.CallAsync(new ServiceCall { Session = session, Method = method, Args = args }).AsTask();
        await Call(registry, "SetAccountKey", new PyInt(walletKey));
        var insurance = Assert.IsType<InsuranceService>(rig.Registry.Lookup("insuranceSvc"));
        var price = JsSemantics.ToNumber(await Call(insurance, "GetInsurancePrice", new PyInt(hullType)));
        var quote = Assert.Single(InsuranceQuotes.ForFullPayoutValue(checked((long)Math.Round(price * 100))),
            quote => quote.FractionPercent == 50);
        Task<PyValue> Purchase(long hull) =>
            Call(insurance, "InsureShip", new PyLong(hull), new PyReal(quote.PremiumCents / 100d), PyBool.True);

        foreach (var hull in new[] { directHull, folderHull, officeHull })
            Assert.Same(PyNone.Instance, await Purchase(hull));
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => Purchase(nestedHull));
        Assert.Equal("InsCouldNotFindItem", error.Error.UserErrorMessage);
        Assert.Equal(3, Assert.IsType<PyList>(await Call(insurance, "GetContracts", new PyInt(1))).Items.Count);
        Assert.Same(PyNone.Instance, await Call(insurance, "UnInsureShip", new PyLong(officeHull)));

        await Call(registry, "SetAccountKey", new PyInt(1000));
        var wallets = new WalletTransactions(rig.Source, rig.WalletSchema);
        var afterPremiums = openingBalance - 3 * quote.PremiumCents / 100m;
        Assert.Equal(afterPremiums, await wallets.AccountBalanceAsync(new WalletAccount(corporation, walletKey)));
        var settlement = await insurance.SettleShipLossAsync(
            new(folderHull, folderHull, Py.FileTimeFromUnixMs(rig.NowUnixMs), false, character, corporation, hullType),
            CancellationToken.None);
        Assert.Equal((InsuranceMutationStatus.Applied, quote.PayoutCents), (settlement.Status, settlement.AmountCents));
        Assert.Equal(afterPremiums + quote.PayoutCents / 100m,
            await wallets.AccountBalanceAsync(new WalletAccount(corporation, walletKey)));
        Assert.Equal(0m, await wallets.AccountBalanceAsync(new WalletAccount(corporation)));
    }

    [PgFact]
    public async Task Npc_office_inventory_lists_and_moves_division_items_and_notifies_only_allowed_observers()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        const long query = 1L << 20;
        const long take = 1L << 13;
        const int division = ItemFlags.CorpSAG1;
        const long corporation = CharacterHostRigCorporation;
        var mover = await rig.CreateCharacterAsync();
        var reader = await rig.CreateCharacterAsync();
        var denied = await rig.CreateCharacterAsync();
        foreach (var (character, roles) in new[] { (mover, query | take), (reader, query), (denied, 0L) })
        {
            await rig.AddCorporationMemberAsync(character);
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                $"UPDATE {rig.CorporationsSchema}.members SET roles_hq=$2 WHERE character_id=$1", connection);
            command.Parameters.Add(new NpgsqlParameter { Value = character });
            command.Parameters.Add(new NpgsqlParameter { Value = roles });
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var folderId = await rig.AddCorporationOfficeAsync(corporation);
        var office = Assert.IsType<CorporationOffice>(await new CorporationOfficeStore(rig.Source, rig.CorporationsSchema)
            .ActiveAtStationAsync(corporation, rig.Station));
        Assert.NotEqual(office.OfficeId, folderId);
        var ship = await GiveItemAsync(rig, mover, 587, rig.Station, ItemFlags.Hangar, singleton: true);
        await SetShipAsync(rig, mover, ship);
        var personal = await PutItemAsync(rig, mover, 34, rig.Station, ItemFlags.Hangar, 4, singleton: false);
        var shared = await PutItemAsync(rig, corporation, 34, folderId, division, 7, singleton: false);
        var otherDivision = await PutItemAsync(rig, corporation, 34, rig.Station, division + 1, 3, singleton: false);
        var store = new PgItemStore(rig.Source, rig.InventorySchema);

        (ClientSession Session, RecordingPacketSink Sink) Login(long character)
        {
            var sink = new RecordingPacketSink();
            var session = new ClientSession(sink) { CharacterId = character, ClientId = character, SessionId = character, UserId = 1 };
            session.Set("charid", InventoryWire.Id(character));
            session.Set("corpid", InventoryWire.Id(corporation));
            session.Set("stationid", InventoryWire.Id(rig.Station));
            rig.Sessions.Enter(character, session);
            return (session, sink);
        }

        var actor = Login(mover);
        var observer = Login(reader);
        var unauthorized = Login(denied);
        actor.Session.Set("shipid", InventoryWire.Id(ship));
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        long callId = 0;

        async Task<(long Type, PyValue Payload)> Call(
            (ClientSession Session, RecordingPacketSink Sink) client, string method, string? oid, PyValue[] args, int? flag = null,
            string service = "invbroker")
        {
            var source = new MachoAddress(AddressKind.Client,
                CallId: new PyLong(++callId), ClientId: InventoryWire.Id(client.Session.ClientId));
            var body = Py.Tuple(oid is null ? PyNone.Instance : new PyStr(oid), new PyStr(method), Py.Tuple(args),
                new PyDict(flag is { } value ? [new(new PyStr("flag"), new PyInt(value))] : []));
            var request = new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"), Py.Tuple(
                new PyInt(MachoMessage.CallReq), source.Encode(), MachoAddress.Any(oid is null ? service : "").Encode(),
                new PyInt(7), Py.Tuple(Py.Tuple(PyBool.True, new PySubStream(body))), new PyDict([]),
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance));
            var before = client.Sink.Sent.Count;
            Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), client.Session));
            var response = Assert.Single(client.Sink.Sent.Skip(before), packet =>
                ((PyTuple)((PyObject)packet).Args).Items[0] is PyInt { Value: MachoMessage.CallRsp or MachoMessage.ErrorResponse });
            var fields = ((PyTuple)((PyObject)response).Args).Items;
            var type = ((PyInt)fields[0]).Value;
            return (type, fields[4]);
        }

        static PyValue Result((long Type, PyValue Payload) response)
        {
            Assert.Equal(MachoMessage.CallRsp, response.Type);
            return Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(response.Payload).Items[0]).Decoded!;
        }

        static void Denied((long Type, PyValue Payload) response)
        {
            Assert.Equal(MachoMessage.ErrorResponse, response.Type);
            var error = Assert.IsType<PyTuple>(response.Payload);
            var payload = Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(error.Items[2]).Items[0]).Decoded!;
            Assert.Equal("CrpAccessDenied", new MachoError((int)Number(error.Items[1]), payload).UserErrorMessage);
        }

        async Task<string> Open((ClientSession Session, RecordingPacketSink Sink) client, long id, bool useId = true)
        {
            var reply = Result(await Call(client, useId ? "GetInventoryFromId" : "GetInventory", null,
                [InventoryWire.Id(id), new PyInt(0)]));
            var bind = Assert.IsType<PySubStream>(Assert.IsType<PySubStruct>(reply).Value);
            var bound = Assert.IsType<PyTuple>(bind.Decoded!);
            return Assert.IsType<string>(JsSemantics.StringValue(bound.Items[0]));
        }

        static long Number(PyValue value) => value switch
        {
            PyInt integer => integer.Value,
            _ => Assert.IsType<PyLong>(value).Value,
        };

        var officeOid = await Open(actor, office.OfficeId);
        var aliasOid = await Open(observer, folderId);
        var deniedOid = await Open(unauthorized, office.OfficeId);
        var personalOid = await Open(actor, 10004, useId: false);
        var readerPersonalOid = await Open(observer, 10004, useId: false);

        var officeItem = Assert.IsType<PyPackedRow>(Result(await Call(actor, "GetSelfInvItem", officeOid, [])));
        Assert.Equal(office.OfficeId, Number(officeItem.Values[0]));
        var listed = Assert.IsType<PyList>(Result(await Call(actor, "List", officeOid, [], division)));
        var row = Assert.IsType<PyPackedRow>(Assert.Single(listed.Items));
        Assert.Equal((shared, corporation, office.OfficeId, (long)division),
            (Number(row.Values[0]), Number(row.Values[2]), Number(row.Values[3]), Number(row.Values[4])));
        var aliasRows = Assert.IsType<PyList>(Result(await Call(observer, "List", aliasOid, [], division)));
        Assert.Equal(row, Assert.Single(aliasRows.Items));
        Assert.Equal(InventoryWire.EmptySet(), Result(await Call(unauthorized, "List", deniedOid, [], division)));
        Assert.Equal(InventoryWire.EmptySet(), Result(await Call(actor, "List", officeOid, [], division + 1)));

        await using (var blockedConnection = await rig.Source.OpenConnectionAsync())
        await using (var blockedTransaction = await blockedConnection.BeginTransactionAsync())
        {
            Assert.NotNull(await store.LockAndGetAsync(blockedConnection, blockedTransaction, shared));
            await using var pidQuery = new NpgsqlCommand("SELECT pg_backend_pid()", blockedConnection, blockedTransaction);
            var pid = (int)(await pidQuery.ExecuteScalarAsync())!;
            var pending = Call(actor, "Add", personalOid,
                [InventoryWire.Id(shared), InventoryWire.Id(office.OfficeId)], ItemFlags.Hangar);
            var blocked = false;
            for (var attempt = 0; attempt < 500 && !blocked; attempt++)
            {
                await using var queryBlocked = rig.Source.CreateCommand(
                    "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE $1 = ANY(pg_blocking_pids(pid)))");
                queryBlocked.Parameters.AddWithValue(pid);
                blocked = (bool)(await queryBlocked.ExecuteScalarAsync())!;
                if (!blocked) await Task.Delay(10);
            }
            Assert.True(blocked, "Withdrawal did not wait for the inventory row.");
            await using (var revoke = rig.Source.CreateCommand($"UPDATE {rig.CorporationsSchema}.members SET roles_hq=$2 WHERE character_id=$1"))
            {
                revoke.Parameters.AddWithValue(mover);
                revoke.Parameters.AddWithValue(query);
                await revoke.ExecuteNonQueryAsync();
            }
            await blockedTransaction.CommitAsync();
            Assert.Equal(MachoMessage.ErrorResponse, (await pending).Type);
            Assert.Equal((corporation, folderId, division, 7L),
                ((await store.GetAsync(shared))!.OwnerId, (await store.GetAsync(shared))!.LocationId,
                 (await store.GetAsync(shared))!.Flag, (await store.GetAsync(shared))!.Quantity));
            await using var restore = rig.Source.CreateCommand($"UPDATE {rig.CorporationsSchema}.members SET roles_hq=$2 WHERE character_id=$1");
            restore.Parameters.AddWithValue(mover);
            restore.Parameters.AddWithValue(query | take);
            await restore.ExecuteNonQueryAsync();
        }

        Denied(await Call(observer, "Add", readerPersonalOid,
            [InventoryWire.Id(shared), InventoryWire.Id(office.OfficeId)], ItemFlags.Hangar));
        Denied(await Call(actor, "Add", officeOid,
            [InventoryWire.Id(personal), InventoryWire.Id(rig.Station)], division + 1));
        Assert.Equal(mover, (await store.GetAsync(personal))!.OwnerId);

        Assert.Equal(personal, Number(Result(await Call(actor, "Add", officeOid,
            [InventoryWire.Id(personal), InventoryWire.Id(rig.Station)], division))));
        var deposited = (await store.GetAsync(personal))!;
        Assert.Equal((corporation, rig.Station, division, 4L),
            (deposited.OwnerId, deposited.LocationId, deposited.Flag, deposited.Quantity));
        var deposit = Assert.Single(Notifications(observer.Sink), evt => evt.Name == "OnItemChange");
        var depositRow = Assert.IsType<PyPackedRow>(deposit.Args[0]);
        Assert.Equal((personal, office.OfficeId), (Number(depositRow.Values[0]), Number(depositRow.Values[3])));
        Assert.Contains(Notifications(actor.Sink), evt => evt.Name == "OnItemChange"
            && evt.Args[0] is PyPackedRow moved && Number(moved.Values[0]) == personal && Number(moved.Values[3]) == office.OfficeId);

        var assembled = await PutItemAsync(rig, corporation, 21857, rig.Station, division, 1, singleton: true);
        var repackage = new PyDict([new(InventoryWire.Id(rig.Station),
            new PyList([Py.Tuple(InventoryWire.Id(assembled), InventoryWire.Id(office.OfficeId))]))]);
        Assert.Equal(PyNone.Instance, Result(await Call(observer, "RepackageItems", null, [repackage], service: "repackagingSvc")));
        Assert.True((await store.GetAsync(assembled))!.Singleton);
        observer.Sink.Sent.Clear();
        Assert.Equal(PyNone.Instance, Result(await Call(actor, "RepackageItems", null, [repackage], service: "repackagingSvc")));
        Assert.False((await store.GetAsync(assembled))!.Singleton);
        Assert.Equal(rig.Station, (await store.GetAsync(assembled))!.LocationId);
        Assert.Contains(Notifications(observer.Sink), evt => evt.Name == "OnItemChange"
            && evt.Args[0] is PyPackedRow packaged && Number(packaged.Values[0]) == assembled && Number(packaged.Values[3]) == office.OfficeId);

        var splitSource = await PutItemAsync(rig, corporation, 35, rig.Station, division, 7, singleton: false);
        observer.Sink.Sent.Clear();
        Assert.Equal(PyNone.Instance, Result(await Call(actor, "SplitStack", null,
            [InventoryWire.Id(rig.Station), InventoryWire.Id(splitSource), new PyInt(2), InventoryWire.Id(corporation)])));
        var splitRows = Notifications(observer.Sink).Where(evt => evt.Name == "OnItemChange")
            .Select(evt => Assert.IsType<PyPackedRow>(evt.Args[0])).ToArray();
        Assert.Equal(2, splitRows.Length);
        Assert.All(splitRows, splitRow => Assert.Equal(office.OfficeId, Number(splitRow.Values[3])));
        Assert.Equal(5, (await store.GetAsync(splitSource))!.Quantity);
        var splitId = Number(Assert.Single(splitRows, splitRow => Number(splitRow.Values[0]) != splitSource).Values[0]);
        Assert.Equal(2, (await store.GetAsync(splitId))!.Quantity);

        observer.Sink.Sent.Clear();
        var takeItems = new PyList([InventoryWire.Id(shared), InventoryWire.Id(personal), InventoryWire.Id(assembled),
            InventoryWire.Id(splitSource), InventoryWire.Id(splitId)]);
        Assert.Same(PyBool.True, Result(await Call(actor, "MultiAdd", personalOid,
            [takeItems, InventoryWire.Id(office.OfficeId)], ItemFlags.Hangar)));
        foreach (var id in new[] { shared, personal })
        {
            var taken = (await store.GetAsync(id))!;
            Assert.Equal((mover, rig.Station, ItemFlags.Hangar), (taken.OwnerId, taken.LocationId, taken.Flag));
            var removal = Assert.Single(Notifications(observer.Sink), evt => evt.Name == "OnItemChange"
                && evt.Args[0] is PyPackedRow removed && Number(removed.Values[0]) == id);
            var previous = Assert.IsType<PyDict>(removal.Args[1]);
            Assert.Equal(office.OfficeId, Number(Assert.Single(previous.Entries, field => field.Key.Equals(new PyInt(3))).Value));
        }
        Assert.DoesNotContain(Notifications(unauthorized.Sink), evt => evt.Name == "OnItemChange");
        Assert.Equal(corporation, (await store.GetAsync(otherDivision))!.OwnerId);
        Assert.Equal(InventoryWire.EmptySet(), Result(await Call(actor, "List", officeOid, [], division)));
    }
}
