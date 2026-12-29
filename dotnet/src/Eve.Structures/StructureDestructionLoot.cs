namespace Eve.Structures;

/// <summary>
/// Quantum Core, in one Abandoned Container (SDE type 10167) at the structure's position. Its rigs are destroyed. The container is placed in space as an unanchor drop is.
/// </summary>
public static class StructureDestructionLoot
{
    public const int ContainerTypeId = StructureUnanchorDrop.FittingsContainerTypeId;

    private const string MarkerPrefix = "structure-destruction-loot:";

    /// <summary>The CustomInfo of the loot container: placement accepts only this marker for the structure.</summary>
    public static string ContainerMarker(long structureId) => MarkerPrefix + structureId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static bool IsContainer(int typeId, string? customInfo) =>
        typeId == ContainerTypeId && customInfo is not null && customInfo.StartsWith(MarkerPrefix, StringComparison.Ordinal)
        && long.TryParse(customInfo.AsSpan(MarkerPrefix.Length), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var structureId) && structureId > 0;
}
