using Eve.Dogma;
using Eve.Inventory;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    public const double StructureFuelBayCapacity = 1_000_000;

    public static bool TryGetStructureFuelUnitVolume(DogmaStatic statics, TypeDef type, bool singleton, out double volume)
    {
        var raw = statics.AttributeId("volume") is { } attribute
            ? type.Attributes.GetValueOrDefault(attribute, 0)
            : 0;
        volume = ItemVolumes.Unit(type.TypeId, type.GroupId, singleton, raw, type.PackagedVolume);
        return double.IsFinite(volume) && volume > 0;
    }

    public static bool TryGetStructureFuelVolume(DogmaStatic statics, Item item, out double volume)
    {
        volume = 0;
        if (item.Quantity <= 0 || item.Singleton && item.TypeId == ItemVolumes.PlasticWrapTypeId ||
            statics.Type(item.TypeId) is not { } type ||
            !TryGetStructureFuelUnitVolume(statics, type, item.Singleton, out var unit))
            return false;
        volume = unit * (item.Singleton ? 1 : item.Quantity);
        return double.IsFinite(volume) && volume > 0;
    }

    public static bool TryGetStructureFuelUsedVolume(DogmaStatic statics, IEnumerable<Item> contents, out double volume)
    {
        volume = 0;
        foreach (var item in contents)
        {
            if (!TryGetStructureFuelVolume(statics, item, out var rowVolume))
                return false;
            volume += rowVolume;
            if (!double.IsFinite(volume))
                return false;
        }
        return true;
    }

    public static bool IsDockedStructureStorageFlag(int flag) =>
        flag is ItemFlags.StructureFuel or CargoFlag or FighterBayFlag;

    private static bool CanStoreInStructureBay(int flag, int hullTypeId, TypeDef? type) => flag switch
    {
        ItemFlags.StructureFuel => type?.GroupId == 1136 || type?.TypeId == (hullTypeId == 81826 ? 81143 : 16273),
        CargoFlag => type?.CategoryId == ChargeCategory,
        FighterBayFlag => type?.CategoryId == FighterCategory,
        _ => false,
    };

    public static double StructureFighterBayCapacity(DogmaStatic statics, int typeId) =>
        statics.AttributeId("fighterCapacity") is { } attribute
            ? statics.Type(typeId)?.Attributes.GetValueOrDefault(attribute) ?? 0
            : 0;
}
