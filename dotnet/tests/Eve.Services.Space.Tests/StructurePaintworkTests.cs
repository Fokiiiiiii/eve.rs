using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Corporations;
using Eve.Host.Persistence;
using Eve.Host.PublicGateway;
using Eve.Marshal;
using Eve.Structures;
using Eve.Wallet;

namespace Eve.Services.Space.Tests;

public sealed class StructurePaintworkTests
{
    private const string Licence = "eve_public.cosmetic.structure.paintwork.license.api.";
    private const string Paint = "eve_public.cosmetic.structure.paintwork.api.";
    private const int SystemId = 30_000_021;
    private const long StructureId = 1_000_002_000_001;
    private const long Issuer = 1_000_419;

    [PgFact]
    public async Task Paintwork_debits_the_corporation_once_and_can_be_read_then_revoked_after_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var (corpsSchema, structsSchema, paintSchema) = ($"pc_{suffix}", $"ps_{suffix}", $"pp_{suffix}");
        var loyaltySchema = "pl_" + suffix;
        rig.KeepSchemas([corpsSchema, structsSchema, paintSchema, loyaltySchema]);
        await PgWalletStore.MigrateAsync(rig.Source, loyaltySchema);
        await CorporationStore.MigrateAsync(rig.Source, corpsSchema);
        await StructureStore.MigrateAsync(rig.Source, structsSchema);
        await PgShipSkinrStore.MigrateAsync(rig.Source, paintSchema);
        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills, () => rig.Now, corpsSchema);
        var structures = new StructureStore(rig.Source, structsSchema);
        var loyalty = new LoyaltyPointStore(rig.Source, loyaltySchema);
        var created = await rig.NewCharacterAsync();
        var character = created.CharacterId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, tx, character, [new Eve.Skills.CharacterSkill(3363, 1, 1_000)]); // Corporation Management
            await rig.WalletTransactions.AdjustAsync(connection, tx, character, 1_000_000_000m, 0, 10, "", rig.Now, "paint-corp-funding");
            await tx.CommitAsync();
        }
        var corporation = await corporations.CreateAsync(character, new NewCorporation("Paintwork Test", "PNT", "", "", 0), "found:paint");
        var wallet = new LoyaltyHolder(LoyaltyHolderKind.Corporation, corporation.Id);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await structures.ImportAsync(connection, tx, new JsonObject
            {
                [StructureId.ToString(CultureInfo.InvariantCulture)] = new JsonObject
                {
                    ["typeID"] = 35_832, ["solarSystemID"] = SystemId, ["ownerCorpID"] = corporation.Id,
                    ["services"] = new JsonObject { ["1"] = 1 },
                },
            }, rig.Now);
            await tx.CommitAsync();
        }

        var session = await rig.SessionAsync(created);
        session.Set("solarsystemid2", new PyInt(SystemId));
        var notices = new NoticeHub();
        var subscription = notices.Subscribe(null);
        subscription.Character = character;
        var handlers = Open();
        var slot = new ProtoWriter();
        slot.Uint(1, 2);
        var colors = new ProtoWriter();
        colors.Message(5, slot.ToArray());
        var issue = new ProtoWriter();
        issue.Message(1, colors.ToArray());
        issue.Message(2, Id(30 * 86400));
        issue.Message(3, Id(StructureId));
        Assert.Equal(402u, (await Ask(Licence + "Issue", issue)).StatusCode);

        var get = new ProtoWriter();
        get.Message(1, Id(StructureId));
        get.Message(2, Id(SystemId));
        Assert.Equal(404u, (await Ask(Paint + "Get", get)).StatusCode);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await loyalty.ApplyAsync(connection, tx, wallet, Issuer, 2000, "Test funding", "paint-funding");
            await tx.CommitAsync();
        }
        var correlation = Guid.NewGuid().ToByteArray(bigEndian: true);
        var purchase = await Ask(Licence + "Issue", issue, correlation);
        Assert.Equal(200u, purchase.StatusCode);
        Assert.True(subscription.Frames.Reader.TryRead(out _));

        handlers = Open();
        var replay = await Ask(Licence + "Issue", issue, correlation);
        Assert.Equal(200u, replay.StatusCode);
        Assert.Equal(purchase.Payload, replay.Payload);
        Assert.Equal(new LoyaltyPointBalance(Issuer, 1000), Assert.Single(await loyalty.ReadAsync(wallet)));
        Assert.False(subscription.Frames.Reader.TryRead(out _));
        var after = await Ask(Paint + "Get", get);
        Assert.Equal(200u, after.StatusCode);
        Assert.Single(SkillPlanWire.Messages((await Ask(Paint + "GetAllInSolarSystem", new ProtoWriter())).Payload, 1));
        var layout = SkillPlanWire.Message(after.Payload, 2)!.Value;
        Assert.Equal(2L, SkillPlanWire.VarintOf(SkillPlanWire.Message(layout, 5)!.Value, 1));
        Assert.Single(SkillPlanWire.Messages((await Ask(Licence + "GetAllOwnedByCorporation", new ProtoWriter())).Payload, 1));

        var revoke = new ProtoWriter();
        revoke.Message(1, SkillPlanWire.Message(after.Payload, 1)!.Value.ToArray());
        Assert.Equal(200u, (await Ask(Licence + "Revoke", revoke)).StatusCode);
        Assert.True(subscription.Frames.Reader.TryRead(out _));
        Assert.Equal(404u, (await Ask(Paint + "Get", get)).StatusCode);

        var afterRevocation = await Ask(Licence + "Issue", issue, correlation);
        Assert.Equal(200u, afterRevocation.StatusCode);
        Assert.Equal(purchase.Payload, afterRevocation.Payload);
        Assert.Equal(404u, (await Ask(Paint + "Get", get)).StatusCode);

        Dictionary<string, GatewayHandler> Open()
        {
            var routes = new Dictionary<string, GatewayHandler>();
            new StructurePaintworkGateway(rig.Source, paintSchema, structures, corporations, loyalty,
                rig.CharacterSessions, notices, () => rig.Now, 1000).Register(routes);
            return routes;
        }

        async Task<GatewayAnswer> Ask(string name, ProtoWriter payload, byte[]? correlation = null) =>
            await handlers[name + "Request"](new GatewayRequest(correlation ?? Guid.NewGuid().ToByteArray(bigEndian: true),
                name + "Request", payload.ToArray(), character), CancellationToken.None);
        static byte[] Id(long id) => SkillPlanWire.EncodeTypeId(id);
    }
}
