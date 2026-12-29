using Eve.Characters;
using Eve.Corporations;
using Eve.Events;
using Eve.Inventory;
using Eve.Services.Core;
using Eve.Structures;
using Npgsql;

namespace Eve.Host.Persistence.Structures;

/// <summary>
/// The items that a market order, an industry job or a raffle holds at a structure that is destroyed or unanchored. They are released
/// before the structure's items are handed over, or follow them when their order closes later.
/// </summary>
internal sealed class GoneStructureGoods(
    NpgsqlDataSource source,
    StructureStore structures,
    PgItemStore items,
    PgCharacterStore characters,
    CorporationStore corporations,
    Func<PersistenceStructureAssetSafetyReadModel> assetSafety,
    Func<IndustryReadyJobs?> industry,
    Func<Character, long?> npcHome,
    EventBus events,
    RaffleProxyStore? raffles,
    Func<long> now,
    Action<string> log)
{
    internal const string HomeMovedTopic = "structure.home_moved";
    internal sealed record HomeMoved(long[] CharacterIds);

    private const long CharacterOwnerMin = 140_000_000;
    private const long CharacterOwnerMaxExclusive = 200_000_000;

    /// <summary>Ends the jobs and raffles at the structure in the transaction that removes it, so that nothing there stays locked.</summary>
    public async Task ReleaseHeldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, CancellationToken cancellationToken)
    {
        var moved = await characters.MoveLostHomesAsync(connection, transaction, structureId, npcHome, cancellationToken);
        if (moved.Count > 0)
            await events.PublishInTransactionAsync(connection, transaction, HomeMovedTopic,
                new HomeMoved([.. moved]), $"structure:{structureId}", cancellationToken);
        if (industry() is { } jobs)
            await jobs.EndFacilityJobsAsync(connection, transaction, items, structureId, cancellationToken);
        if (raffles is not null)
            await raffles.EndAtLocationAsync(connection, transaction, structureId, now(), cancellationToken);
    }

    /// <summary>
    /// Moves an owner's items at a structure that no longer exists into asset safety, or to the owner's home station where there is no
    /// asset safety (a wormhole, Pochven). Does nothing while the structure stands.
    /// </summary>
    public async Task ReturnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, long ownerId, CancellationToken cancellationToken)
    {
        if (await structures.GetAsync(connection, transaction, structureId, false, cancellationToken) is not { Snapshot.DestroyedMs: > 0 } gone)
            return;
        var corporation = ownerId is < CharacterOwnerMin or >= CharacterOwnerMaxExclusive;
        var state = await assetSafety().WrapDestroyedOwnerAsync(connection, transaction, structureId, gone.SolarSystemId, ownerId, corporation, cancellationToken);
        if (state is AssetSafetyActionState.PersonalWrapCreated or AssetSafetyActionState.CorporationWrapCreated or AssetSafetyActionState.NoItemsToMove)
            return;
        var home = corporation
            ? (await corporations.GetAsync(ownerId, cancellationToken))?.StationId ?? 0
            : await characters.GetAsync(ownerId, cancellationToken) is { } pilot
                ? pilot.HomeStationId == structureId ? npcHome(pilot) ?? 0 : pilot.HomeStationId
                : 0;
        if (home <= 0 || home == structureId)
        {
            log($"the goods of owner {ownerId} stay at structure {structureId}, which is gone: {state}, and the owner has no home station");
            return;
        }
        foreach (var item in await items.InContainerAsync(connection, transaction, structureId, cancellationToken))
            if (item.OwnerId == ownerId && item.Flag != ItemFlags.RaffleEscrow)
                await items.RelocateAsync(connection, transaction, item.Id, home, ItemFlags.Hangar, cancellationToken, keepLock: false);
    }

    /// <summary>
    /// Hands over what is still at structures that went away earlier: before this was done in the removal itself, an unanchored structure
    /// kept the goods of its visitors. A second run finds nothing.
    /// </summary>
    public async Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<StructureRecord> all;
        await using (var read = await source.OpenConnectionAsync(cancellationToken))
            all = await structures.ListAsync(read, null, includeGone: true, cancellationToken);
        foreach (var structure in all)
        {
            if (structure.Snapshot.DestroyedMs <= 0) continue;
            var structureId = structure.Snapshot.StructureId;
            try
            {
                await using var connection = await source.OpenConnectionAsync(cancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await ReleaseHeldAsync(connection, transaction, structureId, cancellationToken);
                var owners = (await items.InContainerAsync(connection, transaction, structureId, cancellationToken))
                    .Select(item => item.OwnerId).Where(owner => owner > 0).Distinct().Order().ToArray();
                foreach (var owner in owners)
                    await ReturnAsync(connection, transaction, structureId, owner, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                if (owners.Length != 0)
                    log($"handed over the goods of {owners.Length} owners left at structure {structureId}, which is gone");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log($"the goods left at structure {structureId}, which is gone, were not handed over: {error.Message}");
            }
        }
    }
}
