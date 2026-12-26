using Eve.Characters;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.PublicGateway;

internal sealed class AchievementRewardGrants(PgCharacterStore characters, WalletTransactions wallets, PgSkillStore skills,
    PgItemStore items, ItemTypeCatalog itemTypes, CharacterSessions? sessions)
{
    // appConst.refAchievementMilestoneReward and refAchievementCategoryMilestoneReward.
    private const int MilestoneRefType = 198;
    private const int CategoryMilestoneRefType = 199;

    public bool Supports(AchievementReward reward) => reward.Quantity > 0 && reward.Kind switch
    {
        AchievementRewardKind.Isk => reward.Quantity <= WalletLimits.MaximumIsk,
        AchievementRewardKind.SkillPoints => true,
        AchievementRewardKind.Item => reward.ItemTypeId > 0,
        _ => false,
    };

    public async Task<Action> GrantAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        AchievementReward reward, short sourceKind, long nowMs, string operationKey, CancellationToken ct)
    {
        switch (reward.Kind)
        {
            case AchievementRewardKind.Isk:
                var refType = sourceKind == 1 ? MilestoneRefType : CategoryMilestoneRefType;
                await wallets.EnsureAsync(connection, transaction, characterId, ct);
                var balance = await wallets.AdjustAsync(connection, transaction, characterId, reward.Quantity, 0,
                    refType, "", nowMs, operationKey, ct);
                return () => wallets.AnnounceCommitted(new WalletBalanceChange(characterId, 1000, balance));
            case AchievementRewardKind.SkillPoints:
                var points = await skills.GrantFreeSkillPointsAsync(connection, transaction, characterId, reward.Quantity, ct);
                return () => sessions?.Of(characterId)?.SendNotification("OnFreeSkillPointsChanged", "charid", Py.Number(points));
            case AchievementRewardKind.Item:
                var character = await characters.LockAndGetAsync(connection, transaction, characterId, ct)
                    ?? throw new InvalidOperationException("The reward character no longer exists.");
                var place = character.StructureId is > 0 and var structure ? structure
                    : character.StationId > 0 ? character.StationId : character.HomeStationId;
                if (place <= 0)
                    throw new InvalidOperationException("The reward character has no delivery location.");
                var type = await itemTypes.GetAsync(reward.ItemTypeId, ct)
                    ?? throw new InvalidDataException($"The achievement item type {reward.ItemTypeId} does not exist.");
                var singleton = type.CategoryId is 6 or 9; // Ships and blueprints do not stack.
                var rows = new List<ItemRow>();
                for (var left = singleton ? reward.Quantity : 1; left > 0; left--)
                {
                    var quantity = singleton ? 1 : reward.Quantity;
                    var id = await items.CreateAsync(connection, transaction,
                        new NewItem(type.TypeId, characterId, place, ItemFlags.Hangar, quantity, singleton), ct);
                    rows.Add(new ItemRow(id, type.TypeId, characterId, place, ItemFlags.Hangar, singleton ? -1 : quantity,
                        type.GroupId, type.CategoryId));
                }
                return () =>
                {
                    var session = sessions?.Of(characterId);
                    foreach (var row in rows)
                        session?.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(row), new PyDict([]), PyNone.Instance);
                };
            default:
                throw new InvalidOperationException("The achievement reward has no grant.");
        }
    }
}
