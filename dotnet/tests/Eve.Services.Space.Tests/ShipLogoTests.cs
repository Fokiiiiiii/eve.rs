using Eve.Host;
using Eve.Inventory;
using Eve.Sde;
using Eve.Marshal;
using Eve.Space;
using Eve.Host.Persistence;
using Eve.Host.PublicGateway;

namespace Eve.Services.Space.Tests;

public sealed class ShipLogoTests
{
    [PgFact]
    public async Task Entitlements_control_fittings_and_revocation_survives_a_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "logo_" + Guid.NewGuid().ToString("N")[..12];
        rig.KeepSchemas([schema]);
        await PgShipSkinrStore.MigrateAsync(rig.Source, schema);
        var created = await rig.NewCharacterAsync();
        var (character, ship) = (created.CharacterId, created.ShipId);
        var hull = (await rig.Items.GetAsync(ship))!.TypeId;
        const int slot = 64;
        var store = new PgShipLogoStore(rig.Source, rig.Items, schema);
        Assert.False(await store.SetAsync(character, ship, slot, 1, CancellationToken.None));
        Assert.True(await store.ChangeEntitlementAsync(character, hull, 1, true, CancellationToken.None));
        Assert.False(await store.ChangeEntitlementAsync(character, hull, 1, true, CancellationToken.None));
        Assert.True(await store.ChangeEntitlementAsync(character, hull, 2, true, CancellationToken.None));
        Assert.False(await store.SetAsync(character + 1, ship, slot, 1, CancellationToken.None));
        Assert.True(await store.SetAsync(character, ship, slot, 1, CancellationToken.None));

        var reloaded = new PgShipLogoStore(rig.Source, rig.Items, schema);
        rig.Space.ReadShipLogos = reloaded.FittingsAsync;
        var session = await rig.SessionAsync(created);
        await rig.ShipCallAsync(session, "Undock", await rig.BindShipAsync(session), new PyLong(ship), PyBool.False);
        await rig.Space.QuiesceAsync();
        SimSlimTuple LastLogos() => Assert.IsType<SimSlimTuple>(rig.Sim.Heard.OfType<SimSetSlimField>()
            .Last(field => field.ItemId == ship && field.FieldName == "cosmeticsItems").Value);
        Assert.Equal(new SimSlimInt(1), Assert.Single(LastLogos().Items));
        Assert.Equal((slot, 1), Assert.Single(await reloaded.FittingsAsync(ship, character, CancellationToken.None)));
        var notices = new NoticeHub();
        var subscriber = notices.Subscribe(null);
        subscriber.Character = character;
        ShipLogoGateway.Publish(notices, character, hull, 1, true);
        Assert.True(subscriber.Frames.Reader.TryRead(out _));
        var handlers = new Dictionary<string, GatewayHandler>();
        new ShipLogoGateway(reloaded, rig.Characters, new ItemTypeCatalog(new SdeReader(rig.Source)), rig.CharacterSessions, notices, rig.Space)
            .Register(handlers);
        var location = new ProtoWriter();
        location.Message(1, SkillPlanWire.EncodeTypeId(ship));
        location.Uint(2, slot);
        var fitting = new ProtoWriter();
        fitting.Message(1, location.ToArray());
        await Send("eve_public.cosmetic.ship.logo.ClearRequest", fitting);
        Assert.Empty(LastLogos().Items);
        var appearance = new ProtoWriter();
        appearance.Message(2, []);
        fitting.Message(2, appearance.ToArray());
        await Send("eve_public.cosmetic.ship.logo.DisplayRequest", fitting);
        Assert.Equal(new SimSlimInt(1), Assert.Single(LastLogos().Items));

        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        var entitlement = new ProtoWriter();
        entitlement.Message(1, SkillPlanWire.EncodeTypeId(character));
        entitlement.Message(2, SkillPlanWire.EncodeTypeId(hull));
        var request = new ProtoWriter();
        request.Message(1, entitlement.ToArray());
        // Simulate the revoke committing before the session receives its refreshed fittings.
        Assert.True(await store.ChangeEntitlementAsync(character, hull, 1, false, CancellationToken.None));
        Assert.Empty(await store.FittingsAsync(ship, character, CancellationToken.None));
        Assert.Equal(new SimSlimInt(1), Assert.Single(LastLogos().Items));

        await Send("eve_public.entitlement.character.ship.admin.corplogo.RevokeRequest", request);
        Assert.Empty(LastLogos().Items);

        async Task Send(string method, ProtoWriter payload)
        {
            var reply = await handlers[method](new GatewayRequest([], method, payload.ToArray(), character), CancellationToken.None);
            Assert.Equal(200u, reply.StatusCode);
        }
        Assert.Equal((hull, 2), Assert.Single(await store.EntitlementsAsync(character, CancellationToken.None)));
    }
}
