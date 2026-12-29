using System.Text.Json;
using Eve.Corporations;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Wallet;
using Eve.Wallet;

namespace Eve.Corporations.Tests;

public sealed class AccountRpcTests
{
    [PgFact]
    public async Task Corporate_transfer_rechecks_revoked_division_authority_before_settlement()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Wallet Test Founder");
        var actor = await rig.CharacterAsync("Wallet Test Member");
        var recipient = await rig.CharacterAsync("Wallet Test Recipient");
        var corporation = await rig.Store.CreateAsync(founder,
            new NewCorporation("Wallet Test Corporation", "WLTST", "", "", 0m,
                Settings: JsonSerializer.SerializeToElement(new { shape1 = 1, color1 = 2 })), "wallet-auth-corp");
        var application = await rig.Store.ApplyAsync(actor, corporation.Id, "");
        await rig.Store.RespondAsync(founder, application, 6, "", "");
        await rig.Store.RespondAsync(actor, application, 2, "", "");
        const int key = 1001;
        var member = (await rig.Store.MemberAsync(actor))!;
        await rig.Store.UpdateMemberAsync(founder, member with { Masks = new RoleMasks(CorporationRoles.WalletTakeRole(key)) });
        var source = await rig.Store.WalletAccountAsync(actor, key, true);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await rig.Transactions.TransferAsync(connection, tx, new WalletAccount(founder), source, 100m, 10, "fund", rig.Now, "wallet-auth-fund", "test");
            await tx.CommitAsync();
        }
        var before = await rig.Transactions.AccountBalanceAsync(source);
        var recipientBefore = await rig.Transactions.AccountBalanceAsync(new WalletAccount(recipient));
        var journalBefore = (await rig.Transactions.JournalForAccountAsync(corporation.Id, key)).Count;
        await using (var revocation = await rig.Source.OpenConnectionAsync())
        await using (var tx = await revocation.BeginTransactionAsync())
        {
            await using var update = new Npgsql.NpgsqlCommand(
                $"UPDATE {rig.CorporationSchema}.members SET roles=0 WHERE character_id=$1", revocation, tx);
            update.Parameters.AddWithValue(actor);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
            await using var backend = new Npgsql.NpgsqlCommand("SELECT pg_backend_pid()", revocation, tx);
            var backendId = (int)(await backend.ExecuteScalarAsync())!;
            var transfer = rig.Store.TransferWalletAsync(actor, source, new WalletAccount(recipient), 10m, 10,
                "test", rig.Now, "wallet-auth-denied", "test");
            var blocked = false;
            for (var attempt = 0; attempt < 500 && !blocked; attempt++)
            {
                await using var query = rig.Source.CreateCommand(
                    "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE $1 = ANY(pg_blocking_pids(pid)))");
                query.Parameters.AddWithValue(backendId);
                blocked = (bool)(await query.ExecuteScalarAsync())!;
                if (!blocked) await Task.Delay(10);
            }
            Assert.True(blocked, "The transfer did not wait for the uncommitted role change.");
            await tx.CommitAsync();
            var denied = await Assert.ThrowsAsync<CorporationError>(() => transfer);
            Assert.Equal("CORPORATION_ACCESS_DENIED", denied.Code);
        }
        Assert.Equal(before, await rig.Transactions.AccountBalanceAsync(source));
        Assert.Equal(recipientBefore, await rig.Transactions.AccountBalanceAsync(new WalletAccount(recipient)));
        Assert.Equal(journalBefore, (await rig.Transactions.JournalForAccountAsync(corporation.Id, key)).Count);

        member = (await rig.Store.MemberAsync(actor))!;
        await rig.Store.UpdateMemberAsync(founder, member with { Masks = new RoleMasks(CorporationRoles.WalletTakeRole(key)) });
        await rig.Store.TransferWalletAsync(actor, source, new WalletAccount(recipient), 10m, 10, "test", rig.Now, "wallet-auth-allowed", "test");
        Assert.Equal(before - 10m, await rig.Transactions.AccountBalanceAsync(source));
        Assert.Equal(recipientBefore + 10m, await rig.Transactions.AccountBalanceAsync(new WalletAccount(recipient)));
    }

    [PgFact]
    public async Task GiveCash_transfers_between_character_wallets_and_returns_none()
    {
        await using var rig = await Rig.CreateAsync();
        var sender = await rig.CharacterAsync("GiveCash Sender");
        var recipient = await rig.CharacterAsync("GiveCash Recipient");
        var service = new AccountService(rig.Wallets, rig.Store, rig.Transactions);
        var senderBefore = (await rig.Wallets.GetAsync(sender))!.Isk;
        var recipientBefore = (await rig.Wallets.GetAsync(recipient))!.Isk;
        var changes = new List<WalletBalanceChange>();
        rig.Transactions.BalanceCommitted += changes.Add;

        var result = await service.GiveCash(new ServiceCall
        {
            Method = "GiveCash",
            Args = [Py.Number(recipient), new PyReal(125.75), new PyStr("private gift")],
            Session = new ClientSession { CharacterId = sender },
        });

        Assert.Equal(PyBool.True, result);
        Assert.Equal(senderBefore - 125.75m, (await rig.Wallets.GetAsync(sender))!.Isk);
        Assert.Equal(recipientBefore + 125.75m, (await rig.Wallets.GetAsync(recipient))!.Isk);
        Assert.Equal("private gift", Assert.Single(await rig.Transactions.JournalAsync(sender)).Reason);
        Assert.Equal(10, Assert.Single(await rig.Transactions.JournalAsync(sender)).RefTypeId);
        Assert.Equal(2, changes.Count);
    }

    [PgFact]
    public async Task GiveCash_to_a_corporation_does_not_return_private_balances_and_corp_transfer_uses_the_selected_division()
    {
        await using var rig = await Rig.CreateAsync();
        var actor = await rig.CharacterAsync("GiveCash Corporation CEO");
        var recipient = await rig.CharacterAsync("GiveCash Corp Recipient");
        var corporation = await rig.Store.CreateAsync(actor,
            new NewCorporation("GiveCash Test Corporation", "GCTST", "RPC test", "https://example.invalid", 0.05m,
                Settings: JsonSerializer.SerializeToElement(new { shape1 = 1, color1 = 2 })),
            $"givecash-rpc:{Guid.NewGuid():N}");
        var service = new AccountService(rig.Wallets, rig.Store, rig.Transactions);
        var session = new ClientSession { CharacterId = actor };
        session.Set("corporationID", Py.Number(corporation.Id));
        session.Set("corpid", Py.Number(corporation.Id));

        var personalBefore = (await rig.Wallets.GetAsync(actor))!.Isk;
        var longReason = await Assert.ThrowsAsync<MachoWrappedException>(() => service.GiveCash(new ServiceCall
        {
            Method = "GiveCash",
            Args = [Py.Number(corporation.Id), new PyReal(1), new PyStr(new string('x', 41))],
            Session = session,
        }).AsTask());
        Assert.Equal("WALLET_REASON_LIMIT_EXCEEDED", longReason.Error.UserErrorMessage);
        Assert.Equal(personalBefore, (await rig.Wallets.GetAsync(actor))!.Isk);
        var deposit = await service.GiveCash(new ServiceCall
        {
            Method = "GiveCash",
            Args = [Py.Number(corporation.Id), new PyReal(40.25)],
            Kwargs = new PyDict([
                new(new PyStr("toAccountKey"), new PyInt(1001)),
                new(new PyStr("reason"), new PyStr("corporation deposit")),
            ]),
            Session = session,
        });

        Assert.Equal(PyNone.Instance, deposit);
        Assert.Equal(personalBefore - 40.25m, (await rig.Wallets.GetAsync(actor))!.Isk);
        Assert.Equal(40.25m, await rig.Transactions.AccountBalanceAsync(new WalletAccount(corporation.Id, 1001)));

        var zeroDeposit = await service.GiveCash(new ServiceCall
        {
            Method = "GiveCash",
            Args = [Py.Number(corporation.Id), Py.Number(0)],
            Session = session,
        });
        Assert.Equal(PyNone.Instance, zeroDeposit);
        Assert.Equal(40.25m, await rig.Transactions.AccountBalanceAsync(new WalletAccount(corporation.Id, 1001)));

        var recipientBefore = (await rig.Wallets.GetAsync(recipient))!.Isk;
        var withdrawal = await service.GiveCashFromCorpAccount(new ServiceCall
        {
            Method = "GiveCashFromCorpAccount",
            Args = [Py.Number(recipient), new PyReal(12.25), new PyInt(1001), new PyStr("division transfer")],
            Session = session,
        });

        Assert.Equal(PyNone.Instance, withdrawal);
        Assert.Equal(28m, await rig.Transactions.AccountBalanceAsync(new WalletAccount(corporation.Id, 1001)));
        Assert.Equal(recipientBefore + 12.25m, (await rig.Wallets.GetAsync(recipient))!.Isk);
    }
}
