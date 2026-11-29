using Eve.Dogma;
using Eve.Inventory;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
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
