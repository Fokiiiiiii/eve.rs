using Eve.Dogma;
using Eve.Inventory;

namespace Eve.Services.Ships;

/// <summary>An item as the client's inventory rows show it. The one place that says what quantity a single item, a blueprint copy or a plastic wrap has there.</summary>
public static class ItemRows
{
    public static ItemRow Of(Item item, int groupId, int categoryId) =>
        // A removed item has zero stack size in the client, even if it had been a singleton.
        new(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
            item.Quantity == 0 ? 0 : item.QuantityForClient(), groupId, categoryId);

    public static ItemRow Of(Item item, TypeDef? type) => Of(item, type?.GroupId ?? 0, type?.CategoryId ?? 0);

    public static ItemRow Of(Item item, ItemType? type) => Of(item, type?.GroupId ?? 0, type?.CategoryId ?? 0);

    public static ItemRow Of(Item item, DogmaStatic statics) => Of(item, statics.Type(item.TypeId));
}
