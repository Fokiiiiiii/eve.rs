using System.Text;
using Eve.Characters;
using Eve.Corporations;
using Eve.Data;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Corporations;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task Npc_corporation_recruitment_and_wallet_refusals_are_client_user_errors()
    {
        const int corporationId = 1_000_044;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var corpSchema = "hnpc_c_" + suffix;
        var characterSchema = "hnpc_h_" + suffix;
        try
        {
            await CorporationStore.MigrateAsync(source, corpSchema);
            await PgCharacterStore.MigrateAsync(source, characterSchema);
            var characters = new PgCharacterStore(source, characterSchema);
            var store = new CorporationStore(source, characters, new PgWalletStore(source, "wallet"),
                new WalletTransactions(source, "wallet"), new PgSkillStore(source, "skills"), () => FixedNowMs, corpSchema);
            long characterId;
            long inviteeId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using var corporation = new NpgsqlCommand($"""
                    INSERT INTO {corpSchema}.owner_names(owner_id,name_key,ticker_key,is_npc)
                    VALUES({corporationId},'npc test corp','NTC',true);
                    INSERT INTO {corpSchema}.corporations
                        (id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,lp_tax_rate,description,url,member_limit,is_npc,created_ms)
                    VALUES({corporationId},'NPC Test Corp','NTC',0,0,0,0,0,0,'','',-1,true,0)
                    """, connection, transaction);
                await corporation.ExecuteNonQueryAsync();
                characterId = await characters.InsertAsync(connection, transaction, Pilot(1, corporationId));
                inviteeId = await characters.InsertAsync(connection, transaction, Pilot(2, corporationId));
                await transaction.CommitAsync();
            }

            Start(configure: registry => registry.Register(new CorpRegistryService(store, characters, () => FixedNowMs)),
                sessionOpened: session => session.CharacterId = characterId);
            var (front, open) = await OpenFrontAsync();
            var bind = Assert.IsType<PyTuple>(await HostRpcAsync(
                front, open, 1, "corpRegistry", "MachoBindObject", new PyInt(corporationId), PyNone.Instance));
            var reference = Assert.IsType<PyTuple>(
                Assert.IsType<PySubStream>(Assert.IsType<PySubStruct>(bind.Items[0]).Value).Decoded);
            var objectId = Encoding.UTF8.GetString(Assert.IsType<PyBytes>(reference.Items[0]).Value.Span);

            async Task AssertDenied(int callId, string method, params PyValue[] args)
            {
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                    open, callId, objectId, method, new PyTuple(args), TransportKwargs()))));
                var reply = Assert.IsType<Send>(await front.ReceiveAsync());
                AssertWrappedError(reply, MachoErrors.UserErrorClass, "CrpAccessDenied");
                AssertWrappedError(reply, MachoErrors.UserErrorClass, "UI/Corporations/AccessRestrictions/InsufficientRoles");
            }

            await AssertDenied(2, "InsertInvitation", new PyInt(inviteeId));
            await AssertDenied(3, "SetAccountKey", new PyStr("cash2"));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {corpSchema} CASCADE; DROP SCHEMA IF EXISTS {characterSchema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }

        static NewCharacter Pilot(int accountId, int corporationId) => new(
            accountId, Guid.NewGuid().ToString("N")[..16], 0, 1, 1, 1, 11, 1376, corporationId, null,
            60000001, 30000001, 20000001, 10000001, null, null);
    }
}
