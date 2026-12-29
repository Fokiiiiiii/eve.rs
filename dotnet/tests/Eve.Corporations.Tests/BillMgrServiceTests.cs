using Eve.Corporations;
using Eve.Marshal;
using Eve.Macho;
using Eve.Services;
using Eve.Services.Corporations;

namespace Eve.Corporations.Tests;

public sealed class BillMgrServiceTests
{
    [Theory]
    [InlineData(60_000_001L)]
    [InlineData(9_000_000_000_001L)]
    public void Office_rent_identifies_the_rented_location(long stationId)
    {
        var service = new BillMgrService(null!, null!, null!, _ => 4, () => 0);
        var row = Assert.IsType<PyObject>(service.WireBill(new CorporationOfficeRentBill(1,2,3,stationId,10,0,0,0)));
        var fields = Assert.IsType<PyDict>(row.Args).Entries.ToDictionary(pair => Assert.IsType<PyStr>(pair.Key).Value, pair => pair.Value);
        Assert.Equal(new PyInt(26),fields["externalID"]);
        Assert.Equal(Py.Number(stationId),fields["externalID2"]);
    }

    [PgFact]
    public async Task Bill_manager_exposes_all_client_methods_and_receivable_bill_callback_shape()
    {
        await using var rig = await Rig.CreateAsync();
        long paidBill = 0;
        long payingCharacter = 0;
        var callbacks = new BillMgrRpcCallbacks(
            PayCharacterBillAsync: (billId, characterId, _) =>
            {
                paidBill = billId;
                payingCharacter = characterId;
                return ValueTask.FromResult(true);
            });
        var service = new BillMgrService(rig.Store, rig.OfficeStore, rig.Transactions, _ => 1000044, () => 0, callbacks);
        var methods = new[]
        {
            "CharPayBill", "GetAutomaticPaySettings", "GetCorporationBills", "GetCorporationBillsReceivable",
            "PayCorporationBill", "SendAutomaticPaySettings",
        };
        Assert.All(methods, method => Assert.True(service.HasMethod(method), method));

        var session = new ClientSession { CharacterId = 9002 };
        session.Set("corpid", new PyInt(9003));
        var receivable = Assert.IsType<PyList>(await service.CallAsync(Call("GetCorporationBillsReceivable", session)));
        Assert.Empty(receivable.Items);

        var result = await service.CallAsync(Call("CharPayBill", session, new PyInt(7001)));
        Assert.Same(PyNone.Instance, result);
        Assert.Equal((7001L, 9002L), (paidBill, payingCharacter));

        var billsWithoutCorporation = Assert.IsType<PyList>(
            await service.CallAsync(Call("GetCorporationBills", new ClientSession())));
        Assert.Empty(billsWithoutCorporation.Items);
    }

    [PgFact]
    public async Task Bill_access_requires_accounting_and_wallet_division_roles()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("T" + Guid.NewGuid().ToString("N")[..10]);
        var member = await rig.CharacterAsync("T" + Guid.NewGuid().ToString("N")[..10]);
        var corporation = await rig.Store.CreateAsync(founder, new("Bill Auth Corporation", "BAC", "", "", 0), "bill-auth");
        var application = await rig.Store.ApplyAsync(member, corporation.Id, "");
        await rig.Store.RespondAsync(founder, application, 6, "", "");
        await rig.Store.RespondAsync(member, application, 2, "", "");
        var reads = 0;
        var payments = 0;
        var service = new BillMgrService(rig.Store, rig.OfficeStore, rig.Transactions, _ => null, () => rig.Now,
            new BillMgrRpcCallbacks(
                GetCorporationBillsAsync: (_, _) => { reads++; return ValueTask.FromResult<IReadOnlyList<PyValue>>([new PyInt(1)]); },
                GetCorporationBillsReceivableAsync: (_, _) => { reads++; return ValueTask.FromResult<IReadOnlyList<PyValue>>([new PyInt(2)]); },
                PayCorporationBillAsync: async (_, _, _, _, _, _, token) =>
                {
                    await using var competing = await rig.Source.OpenConnectionAsync(token);
                    await using var competingTransaction = await competing.BeginTransactionAsync(token);
                    await using var timeout = new Npgsql.NpgsqlCommand("SET LOCAL lock_timeout = '100ms'", competing, competingTransaction);
                    await timeout.ExecuteNonQueryAsync(token);
                    await using var revoke = new Npgsql.NpgsqlCommand($"UPDATE {rig.CorporationSchema}.members SET roles=0 WHERE character_id=$1", competing, competingTransaction);
                    revoke.Parameters.AddWithValue(member);
                    var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => revoke.ExecuteNonQueryAsync(token));
                    Assert.Equal("55P03", error.SqlState);
                    await competingTransaction.RollbackAsync(token);
                    payments++;
                    return true;
                }));
        var session = new ClientSession { CharacterId = member };
        session.Set("corpid", new PyLong(corporation.Id));
        var settings = new PyDict([new(new PyLong(corporation.Id), new PyDict([
            new(new PyStr("divisionID"), new PyInt(1002)), new(new PyInt(2), PyBool.True),
        ]))]);
        async Task SetRoles(long mask)
        {
            await using var command = rig.Source.CreateCommand($"UPDATE {rig.CorporationSchema}.members SET roles=$2 WHERE character_id=$1");
            command.Parameters.AddWithValue(member);
            command.Parameters.AddWithValue(mask);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        async Task Denied(string method, params PyValue[] args)
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(async () => await service.CallAsync(Call(method, session, args)));
            Assert.Equal("CrpAccessDenied", error.Error.UserErrorMessage);
        }

        await Denied("GetCorporationBills");
        await Denied("GetCorporationBillsReceivable");
        Assert.Equal(0, reads);
        await SetRoles(CorporationRoles.JuniorAccountant);
        Assert.Single(Assert.IsType<PyList>(await service.CallAsync(Call("GetCorporationBills", session))).Items);
        Assert.Single(Assert.IsType<PyList>(await service.CallAsync(Call("GetCorporationBillsReceivable", session))).Items);
        await Denied("PayCorporationBill", new PyInt(123), new PyInt(1002));
        await Denied("SendAutomaticPaySettings", settings);

        await SetRoles(CorporationRoles.Accountant);
        await Denied("PayCorporationBill", new PyInt(123), new PyInt(1002));
        await Denied("SendAutomaticPaySettings", settings);
        Assert.Equal(0, payments);
        var unchanged = (await rig.OfficeStore.AutomaticPaySettingsAsync([corporation.Id]))[corporation.Id];
        Assert.Equal(1000, unchanged.DivisionId);
        Assert.Equal(Enumerable.Range(1, 5), unchanged.EnabledBillTypes.Keys.Order());
        Assert.All(unchanged.EnabledBillTypes.Values, enabled => Assert.False(enabled));

        await SetRoles(CorporationRoles.Accountant | CorporationRoles.WalletTakeRole(1002));
        Assert.IsType<PyNone>(await service.CallAsync(Call("SendAutomaticPaySettings", session, settings)));
        var absentOwnerId = 9_000_000_001L;
        var snapshot = await rig.OfficeStore.AutomaticPaySettingsAsync([corporation.Id, absentOwnerId, corporation.Id, 0]);
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(1002, snapshot[corporation.Id].DivisionId);
        Assert.True(snapshot[corporation.Id].EnabledBillTypes[2]);
        Assert.Equal(5, snapshot[corporation.Id].EnabledBillTypes.Count);
        Assert.Equal(1000, snapshot[absentOwnerId].DivisionId);
        Assert.Equal(5, snapshot[absentOwnerId].EnabledBillTypes.Count);
        Assert.All(snapshot[absentOwnerId].EnabledBillTypes.Values, enabled => Assert.False(enabled));
        Assert.Empty(await rig.OfficeStore.AutomaticPaySettingsAsync([0, -1]));
        Assert.IsType<PyNone>(await service.CallAsync(Call("PayCorporationBill", session, new PyInt(123), new PyInt(1002))));
        Assert.Equal(1, payments);
        await Denied("PayCorporationBill", new PyInt(123), new PyInt(1000));
        await SetRoles(CorporationRoles.Accountant | CorporationRoles.WalletTakeRole(1000) | CorporationRoles.WalletTakeRole(1002));
        await Denied("PayCorporationBill", new PyInt(123), new PyInt(9999));
        var invalidSettings = new PyDict([new(new PyLong(corporation.Id), new PyDict([
            new(new PyStr("divisionID"), new PyInt(9999)), new(new PyInt(2), PyBool.False),
        ]))]);
        await Denied("SendAutomaticPaySettings", invalidSettings);
        Assert.Equal(1002, (await rig.OfficeStore.AutomaticPaySettingsAsync([corporation.Id]))[corporation.Id].DivisionId);
        Assert.Equal(1, payments);
    }

    [PgFact]
    public async Task Bill_wallet_authority_is_locked_until_the_transaction_ends()
    {
        await using var rig = await Rig.CreateAsync();
        var actor = await rig.CharacterAsync("T" + Guid.NewGuid().ToString("N")[..10]);
        var corporation = await rig.Store.CreateAsync(actor, new("Bill Lock Corporation", "BLC", "", "", 0), "bill-lock");
        await using (var setup = rig.Source.CreateCommand($"UPDATE {rig.CorporationSchema}.corporations SET ceo_roles_suspended=true WHERE id=$1"))
        {
            setup.Parameters.AddWithValue(corporation.Id);
            await setup.ExecuteNonQueryAsync();
        }
        await using (var setup = rig.Source.CreateCommand($"UPDATE {rig.CorporationSchema}.members SET roles=$2 WHERE character_id=$1"))
        {
            setup.Parameters.AddWithValue(actor);
            setup.Parameters.AddWithValue(CorporationRoles.Accountant | CorporationRoles.WalletTakeRole(1002));
            await setup.ExecuteNonQueryAsync();
        }
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.True(await rig.Store.HasBillWalletAccessAsync(connection, transaction, actor, corporation.Id, [1002], [corporation.Id], default));
        await using (var competing = await rig.Source.OpenConnectionAsync())
        await using (var competingTransaction = await competing.BeginTransactionAsync())
        {
            await using var timeout = new Npgsql.NpgsqlCommand("SET LOCAL lock_timeout = '100ms'", competing, competingTransaction);
            await timeout.ExecuteNonQueryAsync();
            await using var revoke = new Npgsql.NpgsqlCommand($"UPDATE {rig.CorporationSchema}.members SET roles=$2 WHERE character_id=$1", competing, competingTransaction);
            revoke.Parameters.AddWithValue(actor);
            revoke.Parameters.AddWithValue(CorporationRoles.Accountant);
            var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => revoke.ExecuteNonQueryAsync());
            Assert.Equal("55P03", error.SqlState);
            await competingTransaction.RollbackAsync();
        }
        await transaction.CommitAsync();
        await using (var revoke = rig.Source.CreateCommand($"UPDATE {rig.CorporationSchema}.members SET roles=$2 WHERE character_id=$1"))
        {
            revoke.Parameters.AddWithValue(actor);
            revoke.Parameters.AddWithValue(CorporationRoles.Accountant);
            await revoke.ExecuteNonQueryAsync();
        }
        await using var recheck = await connection.BeginTransactionAsync();
        Assert.False(await rig.Store.HasBillWalletAccessAsync(connection, recheck, actor, corporation.Id, [1002], [corporation.Id], default));
    }

    private static ServiceCall Call(string method, ClientSession session, params PyValue[] args) => new()
    {
        Method = method,
        Args = args,
        Session = session,
    };
}
