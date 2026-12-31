namespace Eve.Services.Core;

public sealed record ContractNeedsAttentionRow(long ContractId, int State);

public sealed record ContractInProgressRow(long ContractId, long StartStationId, long EndStationId, long Expires);

public sealed record ContractAssignedToMeRow(long ContractId, long IssuerId, long IssuerCorporationId = 0, long AssigneeId = 0, short Type = 0);

public sealed record ContractLoginInfo(
    IReadOnlyList<ContractNeedsAttentionRow> NeedsAttention,
    IReadOnlyList<ContractInProgressRow> InProgress,
    IReadOnlyList<ContractAssignedToMeRow> AssignedToMe);

public sealed record ContractEscrowSummary(decimal IskEscrow, decimal ItemsEscrow);

public sealed record ContractReadSnapshot(
    long ContractId,
    short Type,
    short Status,
    short Availability,
    long IssuerId,
    long IssuerCorporationId,
    bool IsCorporationIssued,
    long AssigneeId,
    long AcceptorId,
    long DateIssuedFileTime,
    long DateExpiredFileTime,
    long DateAcceptedFileTime,
    long DateCompletedFileTime,
    int NumDays,
    long StartStationId,
    long EndStationId,
    decimal Price,
    decimal Reward,
    decimal Collateral,
    string Title,
    string Description,
    IReadOnlyList<ContractReadItemSnapshot> Items,
    IReadOnlyList<ContractReadBidSnapshot> Bids,
    long StartSolarSystemId = 0,
    long StartRegionId = 0,
    long EndSolarSystemId = 0,
    long EndRegionId = 0,
    int StartStationDivision = 0,
    long IssuerWalletKey = 1000,
    long? AcceptorWalletKey = null,
    double Volume = 0);

public sealed record ContractReadItemSnapshot(
    long ItemId,
    int TypeId,
    long Quantity,
    bool InCrate,
    bool IsPackage,
    bool BlueprintCopy = false,
    int? BlueprintRuns = null,
    int MaterialEfficiency = 0,
    int TimeEfficiency = 0,
    long ParentId = 0,
    int Flag = 0);

public sealed record ContractReadBidSnapshot(long BidId, long BidderId, decimal Amount, long CreatedAtFileTime, bool IsCorporation);

public sealed record ContractReadBundle(IReadOnlyList<ContractReadSnapshot> Contracts);

public sealed record ContractDetailRead(
    ContractReadSnapshot Contract,
    long StartSolarSystemId,
    long StartRegionId,
    long EndSolarSystemId,
    long EndRegionId,
    long StartConstellationId,
    long EndConstellationId,
    string StartSolarSystemName,
    IReadOnlyList<int> ItemGroups,
    IReadOnlyList<int> ItemCategories,
    IReadOnlyList<int> ItemTypes);

public sealed record ContractSearchQuery(
    long CharacterId,
    long CorporationId,
    long AllianceId,
    int? Availability,
    int ContractType,
    long LocationId,
    long EndLocationId,
    long IssuerId,
    decimal? MinPrice,
    decimal? MaxPrice,
    decimal? MinReward,
    decimal? MaxReward,
    decimal? MinCollateral,
    decimal? MaxCollateral,
    decimal? MinVolume,
    decimal? MaxVolume,
    bool ExcludeTrade,
    bool ExcludeMultiple,
    bool ExcludeNoBuyout,
    string? Description,
    IReadOnlyList<int> ItemTypeIds,
    int ItemCategoryId,
    int ItemGroupId,
    string? ItemTypeName,
    IReadOnlyList<int> SecurityClasses,
    int SearchHint,
    int SortBy,
    int? SortDirection,
    bool HasExplicitSortBy,
    int StartNum);

public sealed record ContractSearchEntry(
    ContractReadSnapshot Contract,
    long StartSolarSystemId,
    long StartConstellationId,
    long StartRegionId,
    long EndSolarSystemId,
    long EndConstellationId,
    long EndRegionId,
    string StartSolarSystemName,
    string EndSolarSystemName,
    int StartStationDivision,
    long? IssuerWalletKey,
    long? AcceptorWalletKey,
    double Volume,
    IReadOnlyList<int> ItemTypeIds,
    IReadOnlyList<int> ItemGroupIds,
    IReadOnlyList<int> ItemCategoryIds,
    int BidCount = 0,
    decimal? CurrentBid = null);

public sealed record ContractSearchResult(IReadOnlyList<ContractSearchEntry> Contracts, int NumFound, long SearchTimeFileTime);

public interface IContractReadModel
{
    ValueTask<bool?> IsContractLocationAsync(long locationId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<bool?>(null);

    ValueTask<ContractDetailRead?> GetContractAsync(long contractId, CancellationToken cancellationToken);

    ValueTask<ContractReadSnapshot?> GetCourierContractFromItemIdAsync(long itemId, CancellationToken cancellationToken);

    ValueTask<ContractLoginInfo> GetLoginInfoAsync(
        long characterId,
        long corporationId,
        long allianceId,
        long nowFileTime,
        CancellationToken cancellationToken);

    ValueTask<ContractEscrowSummary> GetMyContractEscrowAsync(
        long characterId,
        long corporationId,
        CancellationToken cancellationToken);

    ValueTask<ContractEscrowSummary> GetMyContractEscrowAsync(long characterId, long corporationId,
        bool includeCorporateBids, CancellationToken cancellationToken) =>
        GetMyContractEscrowAsync(characterId, corporationId, cancellationToken);

    async ValueTask<(int Total, int External)> GetOutstandingCountsAsync(long characterId, long corporationId,
        bool forCorporation, long nowFileTime, CancellationToken cancellationToken)
    {
        var owner = forCorporation ? corporationId : characterId;
        var total = 0;
        var external = 0;
        long? after = null;
        while (true)
        {
            var page = await GetContractListForOwnerAsync(characterId, corporationId, owner, 0, 0,
                null, 100, after, nowFileTime, cancellationToken);
            foreach (var row in page.Contracts)
            {
                if (row.IsCorporationIssued != forCorporation ||
                    (forCorporation ? row.IssuerCorporationId : row.IssuerId) != owner)
                    continue;
                total++;
                if (row.AssigneeId == 0 || row.AssigneeId != row.IssuerCorporationId)
                    external++;
            }
            if (page.Contracts.Count < 100)
                return (total, external);
            after = page.Contracts[^1].ContractId;
        }
    }

    ValueTask<ContractReadBundle> GetMyBidsAsync(
        long characterId,
        long corporationId,
        bool forCorporation,
        long nowFileTime,
        CancellationToken cancellationToken);

    ValueTask<ContractReadBundle> GetContractListForOwnerAsync(
        long characterId,
        long corporationId,
        long ownerId,
        int status,
        int contractType,
        bool? issuedTo,
        int pageSize,
        long? startContractId,
        long nowFileTime,
        CancellationToken cancellationToken);

    ValueTask<ContractSearchResult> SearchContractsAsync(
        ContractSearchQuery query,
        long nowFileTime,
        CancellationToken cancellationToken);

    ValueTask<ContractReadBundle> GetMyCurrentContractListAsync(
        long characterId,
        long corporationId,
        bool isAccepted,
        bool forCorporation,
        long nowFileTime,
        CancellationToken cancellationToken);

    ValueTask<ContractReadBundle> GetMyExpiredContractListAsync(
        long characterId,
        long corporationId,
        bool forCorporation,
        long nowFileTime,
        CancellationToken cancellationToken);
}
