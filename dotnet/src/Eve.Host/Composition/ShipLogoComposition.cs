using Eve.Host.Persistence;
using Eve.Inventory;
using Eve.Services.Slash;
using Eve.Services.Wallet;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private Func<NpgsqlConnection, NpgsqlTransaction, LpStorePurchaseRequest, ItemType, CancellationToken, Task<Action?>> PurchaseShipEmblem(PgShipLogoStore logos)
    {
        var typeNames = new ItemTypeNames(sde);
        return Purchase;

        async Task<Action?> Purchase(NpgsqlConnection connection, NpgsqlTransaction transaction, LpStorePurchaseRequest request, ItemType reward, CancellationToken token)
        {
            const string corporation = " Corporation Emblem";
            const string alliance = " Alliance Emblem";
            var (suffix, kind) = reward.Name.EndsWith(corporation, StringComparison.Ordinal) ? (corporation, 1)
                : reward.Name.EndsWith(alliance, StringComparison.Ordinal) ? (alliance, 2) : ("", 0);
            if (kind == 0 || request.NumberOfOffers != 1)
                throw new LpStorePurchaseRefusedException("INVALID_QUANTITY");

            var hullName = reward.Name[..^suffix.Length];
            var hulls = (await typeNames.ExactAsync(hullName, token))
                .Where(type => type.Published && type.CategoryId == 6 && string.Equals(type.Name, hullName, StringComparison.Ordinal)).ToArray();
            if (hulls is not [var hull])
                throw new LpStorePurchaseRefusedException("ITEM_GRANT_FAILED");
            if (!await logos.ChangeEntitlementAsync(connection, transaction, request.CharacterId, hull.TypeId, kind, true, token))
                throw new LpStorePurchaseRefusedException("OFFER_NOT_FOUND");
            return () => PublicGateway.ShipLogoGateway.Publish(notices, request.CharacterId, hull.TypeId, kind, true);
        }
    }
}
