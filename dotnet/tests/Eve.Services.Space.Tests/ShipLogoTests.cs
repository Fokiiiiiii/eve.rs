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
        Assert.Equal((slot, 1), Assert.Single(await reloaded.FittingsAsync(ship, character, CancellationToken.None)));
        var notices = new NoticeHub();
        var subscriber = notices.Subscribe(null);
        subscriber.Character = character;
        ShipLogoGateway.Publish(notices, character, hull, 1, true);
        Assert.True(subscriber.Frames.Reader.TryRead(out _));
        Assert.True(await reloaded.ChangeEntitlementAsync(character, hull, 1, false, CancellationToken.None));
        Assert.Empty(await store.FittingsAsync(ship, character, CancellationToken.None));
        Assert.Equal((hull, 2), Assert.Single(await store.EntitlementsAsync(character, CancellationToken.None)));
    }
}
