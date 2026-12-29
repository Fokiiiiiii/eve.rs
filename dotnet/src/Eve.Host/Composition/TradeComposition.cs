using Eve.Trade;
using Eve.Corporations;
using Eve.Inventory;
using Eve.Services.Inventory;
using Npgsql;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private TradeAuthority tradeAuthority = default!;
    private Eve.Market.AdjustedPriceCache adjustedPrices = default!;
    private static readonly System.Net.Http.HttpClient adjustedPriceHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private const string AdjustedPriceRefreshJob = "market.adjusted-prices.refresh";

    /// <summary>
    /// The ESI adjusted prices (tax and job cost input), in the market schema, refreshed at most once a day. EVE_ADJUSTED_PRICE_SEED=skip
    /// answers what is stored and calls nothing (CI, development); a type with no stored price has none, and none is invented.
    /// </summary>
    private async Task AdjustedPriceCacheSetupAsync()
    {
        var esi = Env("EVE_ADJUSTED_PRICE_SEED", "auto") is "skip" or "off"
            ? null
            : new Eve.Market.EsiAdjustedPrices(adjustedPriceHttp, Eve.Market.EsiAdjustedPrices.DefaultBase);
        adjustedPrices = new Eve.Market.AdjustedPriceCache(new Eve.Market.AdjustedPriceStore(source, marketSchema), esi, () => now(), msg => Console.Error.WriteLine("eve-host: " + msg));
        if (esi is null)
            return;

        await adjustedPrices.RefreshAsync();
        foundations.Scheduler.Register(AdjustedPriceRefreshJob, (_, token) => adjustedPrices.RefreshAsync(token));
        await foundations.Scheduler.EnsureRecurringAsync(AdjustedPriceRefreshJob, "refresh", adjustedPrices.MaxAge);
    }

    /// <summary>
    /// The direct-trade store (schema <c>trade</c>). A trade left open by a stopped host is ended first: its items go back to where they were,
    /// because no pilot is connected to continue it.
    /// </summary>
    private async Task TradeAuthorityStore()
    {
        var schema = Env("EVE_TRADE_SCHEMA", TradeAuthority.DefaultSchema);
        await TradeAuthority.MigrateAsync(source, schema);
        tradeAuthority = new TradeAuthority(source, items, economyWallets, wallets, now, schema, itemTypes,
            TakeFromCorporationOfficeAsync, DisplayCorporationOfficeAsync);
        var ended = await tradeAuthority.RecoverOpenAsync();
        if (ended.Count > 0)
            Console.Error.WriteLine($"eve-host: {ended.Count} direct trade(s) left open by a stopped host were ended and their items returned");
    }

    private async Task<long?> TakeFromCorporationOfficeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long dockedLocation, long requestedLocation, Item item, CancellationToken token)
    {
        if (item.Flag is < ItemFlags.CorpSAG1 or > ItemFlags.CorpSAG7 || item.BlueprintLocked || requestedLocation <= 0 ||
            await ReadInventoryOfficeAsync(connection, transaction, item.OwnerId, dockedLocation, token) is not { } office ||
            !office.HoldsLocation(requestedLocation) || !office.HoldsLocation(item.LocationId) ||
            !await corporations.HasHangarAccessAsync(connection, transaction, characterId, item.OwnerId,
                dockedLocation, item.Flag, take: true, token) ||
            await corporations.IsItemLockedAsync(connection, transaction, item.OwnerId, item.Id, token))
            return null;

        return office.OfficeId;
    }

    private async Task<long?> DisplayCorporationOfficeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long corporationId, long dockedLocation, long storedLocation, CancellationToken token) =>
        await ReadInventoryOfficeAsync(connection, transaction, corporationId, dockedLocation, token) is { } office &&
        office.HoldsLocation(storedLocation) ? office.OfficeId : null;

    private async Task<CorporationOffice?> ReadInventoryOfficeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long corporationId, long dockedLocation, CancellationToken token)
    {
        if (await corporationOfficeStore.GetAsync(connection, transaction, corporationId, dockedLocation,
            cancellationToken: token) is not { } office || office.ExpiresAtMs <= now())
            return null;

        var folder = (await items.GetManyAsync(connection, transaction, [office.OfficeFolderId], forUpdate: false, token)).SingleOrDefault();
        return folder is { TypeId: CorporationOfficeStore.OfficeFolderTypeId, Flag: ItemFlags.Hangar } &&
            folder.OwnerId == corporationId && folder.LocationId == dockedLocation ? office : null;
    }
}
