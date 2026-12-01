namespace Eve.Services;

public interface IContractInventoryReader
{
    ValueTask<bool> CanCreateRemoteContractAsync(long stationId, long characterId, long corporationId,
        int? takeDivision, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<ItemRow>> GetContractDockableItemsAsync(
        ClientSession session, long stationId, bool forCorporation, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<ItemRow>> GetContractContainerItemsAsync(
        ClientSession session, long stationId, long containerId, bool forCorporation, int flagId,
        CancellationToken cancellationToken);
}
