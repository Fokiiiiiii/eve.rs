using System.Data;
using System.Text.Json;
using Eve.Characters;
using Eve.Corporations;
using Eve.Inventory;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;

namespace Eve.Market;

public sealed class MarketError(string code,params (string Name,object Value)[] arguments) : Exception(code)
{
    public string Code { get; } = code;
    /// <summary>The named arguments of a client label (for example actualBrokerFeePerc of MktBrokersFeeUnexpected2); empty for a code without one.</summary>
    public IReadOnlyList<(string Name,object Value)> Arguments { get; } = arguments;
}
public sealed record MarketRequest(long ActorId,int TypeId,bool Buying,decimal Price,long Quantity,long StationId,
    int Duration = 0,int Range = -1,long MinimumVolume = 1,long? ItemId = null,bool UseCorporation = false,double? ExpectedBrokerFee = null);
public sealed record MarketOrderChange(MarketOwnedOrder Order,string Reason,IReadOnlyList<long> RecipientCharacterIds);
public sealed record MarketInventoryChange(long CharacterId,Item Before,Item? After)
{
    public long? OfficeId { get; init; }
}

public sealed record MarketReceipt(string OperationKey,long? OrderId,long FilledQuantity,decimal GrossAmount,
    IReadOnlyList<long> DeliveredItemIds,IReadOnlyList<WalletAccount> ChangedWallets)
{
    public IReadOnlyList<MarketOrderChange> ChangedOrders { get; init; } = [];
    public MarketOwnedOrder? ChangedOrder { get; init; }
    public string? ChangedOrderReason { get; init; }
    /// <summary>The transient, already-expired row that BuyMultipleItems returns for one immediate client line.</summary>
    public MarketOwnedOrder? ImmediateOrder { get; init; }
    /// <summary>The seller's inventory rows changed by placing or closing a sell order.</summary>
    public IReadOnlyList<MarketInventoryChange> InventoryChanges { get; init; } = [];

    /// <summary>The region and type books whose resting orders or fills changed; cached books for them are stale.</summary>
    public IReadOnlyList<TouchedBook> TouchedBooks { get; init; } = [];
}

public sealed record TouchedBook(int RegionId,int TypeId);

/// <summary>
/// Orders, receipts, custody and money share one transaction. Lock order: operation key, character and corporation, book, orders, wallet, then items.
/// </summary>
public sealed class MarketTrading(NpgsqlDataSource source,MarketStore store,PgCharacterStore characters,CorporationStore corporations,
    PgSkillStore skills,PgItemStore items,WalletTransactions wallets,StationCatalog stations,MarketTopology topology,Func<long> now,IMarketExpiryJobs expiryJobs)
{
    private sealed record MarketVenue(
        long Id,long OwnerId,long? FactionId,int TypeId,string Name,
        int SolarSystemId,int ConstellationId,int RegionId,bool IsStructure,double? BrokerTaxPercent)
    {
        public MarketLocation Location => new(Id,SolarSystemId,ConstellationId,RegionId);
        public WalletAccount? BrokerFeeRecipient => IsStructure ? new WalletAccount(OwnerId) : null;
        public static MarketVenue From(Station station) => new(station.Id,station.OwnerId,station.FactionId,station.TypeId,
            station.Name,station.SolarSystemId,station.ConstellationId,station.RegionId,false,null);
    }

    private string Schema => store.Schema;
    private const long EscrowBase = ItemCustody.MarketEscrowBase;
    private static long _lastImmediateBuyOrderId;
    public IMarketStructureDirectory? StructureDirectory { get; set; }
    public CorporationOfficeStore? OfficeStore { get; init; }

    /// <summary>
    /// Takes the goods of an owner that were given back at a structure which no longer exists to where the owner can reach them
    /// (asset safety), in the transaction that closed the order. The host decides whether the structure is gone.
    /// </summary>
    public Func<NpgsqlConnection,NpgsqlTransaction,MarketLocation,long,CancellationToken,Task>? ReturnFromGoneStructure { get; set; }

    /// <summary>Told about an order that could not be closed, or that no longer had the goods it sells.</summary>
    public Action<string>? OnProblem { get; init; }
    public long CandidateRowsLocked => Interlocked.Read(ref _candidateRowsLocked);
    private long _candidateRowsLocked;
    /// <summary>Maximum resting-order rows locked by one candidate read.</summary>
    public const int MatchBatchSize = 50;
    private sealed record HeldOrder(MarketOrder Row,long Actor,WalletAccount Wallet,long? ItemId,decimal Escrow,
        long SourceOwner,long SourceLocation,int SourceFlag);

    private sealed record CommandTerms(MarketRequest Request,WalletAccount Wallet);
    private static NpgsqlCommand Command(NpgsqlConnection c,NpgsqlTransaction tx,string sql,params object?[] values)
    {
        var command = new NpgsqlCommand(sql,c,tx);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value=value ?? DBNull.Value });
        return command;
    }
    private async Task<T> Write<T>(Func<NpgsqlConnection,NpgsqlTransaction,Task<T>> action,CancellationToken token)
    {
        for (var attempt=0;;attempt++)
        {
            await using var c = await source.OpenConnectionAsync(token);
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.Serializable,token);
            try { var result=await action(c,tx); await tx.CommitAsync(token); return result; }
            catch (PostgresException error) when (attempt<3 && error.SqlState is "40001" or "40P01")
            {
                await tx.RollbackAsync(CancellationToken.None);
                await Task.Delay(5*(attempt+1),token);
            }
        }
    }
    /// <summary>Factional warfare upgrade level from the caller's transaction; null means level 0.</summary>
    public Func<NpgsqlConnection,NpgsqlTransaction,long,long,CancellationToken,ValueTask<int>>? FactionWarfareUpgradeLevel { get; init; }
    public Func<long,CancellationToken,ValueTask<long>>? WarFactionId { get; init; }
    public Func<long,long,CancellationToken,Task<double>>? StandingToward { get; init; }

    private async Task<MarketContext> Context(NpgsqlConnection c,NpgsqlTransaction tx,long actor,MarketVenue venue,CancellationToken token)
    {
        var levels = (await skills.ForCharacterAsync(c,tx,actor,token)).ToDictionary(s => s.TypeId,s => s.Level);
        int Level(int id) => levels.GetValueOrDefault(id);
        var marketSkills=new MarketSkillLevels(Level(3443),Level(3444),Level(3446),Level(3447),Level(16595),Level(16596),Level(16597),
            Level(16598),Level(16594),Level(16622),Level(18580));
        var marketSolarSystem = venue.SolarSystemId;
        var warFaction = WarFactionId is null ? 0 : await WarFactionId(actor,token);
        var upgrade = FactionWarfareUpgradeLevel is null ? 0 : await FactionWarfareUpgradeLevel(c,tx,actor,venue.SolarSystemId,token);
        if (venue.IsStructure)
            return MarketRules.StructureContext(marketSkills,venue.BrokerTaxPercent,upgrade,(int)warFaction,marketSolarSystem);
        var factionStanding = StandingToward is null || venue.FactionId is not { } faction
            ? 0 : await StandingToward(actor,faction,token);
        var corpStanding = StandingToward is null ? 0 : await StandingToward(actor,venue.OwnerId,token);
        return MarketRules.Context(marketSkills,true,factionStanding,corpStanding,
            warFaction:(int)warFaction,solarSystem:marketSolarSystem,factionWarfareUpgradeLevel:upgrade,stationId:venue.Id);
    }

    private async Task<MarketVenue> ResolveVenueAsync(long actorId,long locationId,bool requireAccess,CancellationToken token,bool readBrokerTax = true) =>
        await FindVenueAsync(actorId,locationId,requireAccess,token,readBrokerTax) ?? throw new MarketError("MARKET_STATION_NOT_FOUND");

    /// <summary>The venue, or null when the structure is gone or has no market: an order there can still be closed.</summary>
    private async Task<MarketVenue?> FindVenueAsync(long actorId,long locationId,bool requireAccess,CancellationToken token,bool readBrokerTax = true)
    {
        if (stations.Get(locationId) is { } station)
            return MarketVenue.From(station);
        var directory=StructureDirectory;
        var structure=directory is null ? null : await directory.GetAsync(locationId,token);
        if (structure is null || structure.Id != locationId || structure.OwnerCorporationId <= 0 ||
            structure.Location.StationId != locationId || structure.Location.RegionId <= 0)
            return null;
        if (requireAccess && !await directory!.CanAccessMarketAsync(actorId,locationId,token))
            throw new MarketError("StructureMarketDenied",("structureName",structure.Name));
        var brokerTax=requireAccess && readBrokerTax ? await directory!.BrokerTaxPercentAsync(actorId,locationId,token) : null;
        return new MarketVenue(structure.Id,structure.OwnerCorporationId,null,structure.TypeId,structure.Name,
            structure.Location.SolarSystemId,structure.Location.ConstellationId,structure.Location.RegionId,true,brokerTax);
    }

    public async Task<MarketLocation> RequireMarketLocationAsync(long actorId,long locationId,CancellationToken token = default) =>
        (await ResolveVenueAsync(actorId,locationId,true,token,readBrokerTax:false)).Location;

    public async Task<IReadOnlySet<long>> VisibleLocationsAsync(long actorId, IEnumerable<long> locations, CancellationToken token)
    {
        var visible = new HashSet<long>();
        var structures = new HashSet<long>();
        foreach (var id in locations)
        {
            if (stations.Get(id) is not null) visible.Add(id);
            else if (id > 0) structures.Add(id);
        }
        if (structures.Count > 0 && StructureDirectory is { } directory)
            visible.UnionWith(await directory.AccessibleMarketsAsync(actorId, structures.ToArray(), token));
        return visible;
    }

    public async Task<bool> CanViewAtAsync(long actorId,long locationId,CancellationToken token = default)
    {
        if (stations.Get(locationId) is not null) return true;
        return StructureDirectory is { } directory && await directory.CanAccessMarketAsync(actorId,locationId,token);
    }

    /// <summary>
    /// Reads the book in (price, issue time, id) batches under FOR UPDATE and stops when filled; one final batch may contain unfilled rows.
    /// </summary>
    private async Task<(List<HeldOrder> Held,IReadOnlyList<MarketFillPlan> Fills)> MatchAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        long actorId,int typeId,bool buying,decimal priceLimit,long quantity,int range,MarketVenue venue,long time,CancellationToken token)
    {
        var walk=new MarketFillWalk(topology,typeId,buying,venue.Location,priceLimit,quantity,range,time);
        var held=new List<HeldOrder>();
        var visibility=new Dictionary<long,bool>();
        // When selling goods in a structure, only bids at that structure can take delivery.
        long? stationId=(buying ? range==MarketRules.RangeStation : venue.IsStructure) ? venue.Id : null;
        HeldOrder? cursor=null;
        while (!walk.Filled)
        {
            var batch=await CandidateBatchAsync(c,tx,typeId,buying,priceLimit,venue.RegionId,time,cursor,stationId,token);
            Interlocked.Add(ref _candidateRowsLocked,batch.Count);
            var goods=buying ? await EscrowedGoodsAsync(c,tx,batch,token) : null;
            // Biomass takes the book lock to close bids. Acquiring character locks here
            // would reverse that order.
            var liveBuyerIds=buying ? null : (await characters.GetLiveManyAsync(c,tx,batch
                .Where(order => !order.Row.IsNpc && order.Wallet.OwnerId != order.Actor)
                .Select(order => order.Actor),token,forShare:false)).Select(character => character.Id).ToHashSet();
            foreach (var order in batch)
            {
                if (liveBuyerIds is not null && !order.Row.IsNpc && order.Wallet.OwnerId != order.Actor && !liveBuyerIds.Contains(order.Actor))
                    continue;
                // A sell order without its goods cannot deliver; it must not keep the buyer from the sellers behind it.
                if (goods is not null && !order.Row.IsNpc && !HoldsGoods(order,goods.GetValueOrDefault(order.ItemId ?? 0))) continue;
                var locationId=order.Row.Location.StationId;
                if (!visibility.TryGetValue(locationId,out var canView))
                    visibility[locationId]=canView=await CanViewAtAsync(actorId,locationId,token);
                if (!canView) continue;
                held.Add(order);
                walk.Offer(order.Row);
            }
            if (batch.Count < MatchBatchSize) break;
            cursor=batch[^1];
        }
        return (held,walk.Fills);
    }

    private async Task<Dictionary<long,Item>> EscrowedGoodsAsync(NpgsqlConnection c,NpgsqlTransaction tx,IReadOnlyList<HeldOrder> orders,CancellationToken token)
    {
        var ids=orders.Where(order => !order.Row.IsNpc && order.ItemId is not null).Select(order => order.ItemId!.Value).ToArray();
        return ids.Length == 0 ? [] : (await items.GetManyAsync(c,tx,ids,forUpdate:false,cancellationToken:token)).ToDictionary(item => item.Id);
    }

    private static bool HoldsGoods(HeldOrder order,Item? goods) =>
        goods is not null && goods.TypeId == order.Row.TypeId && goods.OwnerId == order.SourceOwner &&
        goods.LocationId == EscrowBase+order.Row.Id && goods.Flag == ItemFlags.Hangar && goods.Quantity == order.Row.VolumeRemaining;

    private async Task<IReadOnlyList<HeldOrder>> CandidateBatchAsync(NpgsqlConnection c,NpgsqlTransaction tx,int typeId,bool buying,
        decimal priceLimit,int regionId,long time,HeldOrder? after,long? stationId,CancellationToken token)
    {
        var values=new List<object?> { regionId,typeId,!buying,time,priceLimit+(buying ? 0.0001m : -0.0001m) };
        var cursor="";
        if (after is { } last)
        {
            values.AddRange(new object?[] { last.Row.Price,last.Row.IssuedMs,last.Row.Id });
            // The range predicate starts the index at the cursor; the remaining predicate preserves book order.
            cursor=$"AND price {(buying ? ">=" : "<=")} $6 AND (price {(buying ? ">" : "<")} $6 OR (price = $6 AND (issued_ms > $7 OR (issued_ms = $7 AND id > $8))))";
        }
        var stationFilter="";
        if (stationId is { } location)
        {
            values.Add(location);
            stationFilter=$"AND station_id=${values.Count}";
        }
        await using var command=Command(c,tx,$"""
            SELECT {MarketStore.BookColumns},actor_id,wallet_owner_id,account_key,escrow_item_id,escrow_isk,source_owner_id,source_location_id,source_flag
            FROM {Schema}.orders WHERE region_id=$1 AND type_id=$2 AND bid=$3 AND state=0 AND vol_remaining>0
                AND (is_npc OR issued_ms+duration_days::bigint*86400000>$4)
                AND price {(buying ? "<=" : ">=")} $5 {stationFilter} {cursor}
            ORDER BY price {(buying ? "ASC" : "DESC")},issued_ms,id LIMIT {MatchBatchSize} FOR UPDATE
            """,values.ToArray());
        var result=new List<HeldOrder>();
        await using var reader=await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            result.Add(new(MarketStore.Read(reader),reader.IsDBNull(15) ? 0 : reader.GetInt64(15),
                new(reader.IsDBNull(16) ? 0 : reader.GetInt64(16),reader.IsDBNull(17) ? 1000 : reader.GetInt32(17)),
                reader.IsDBNull(18) ? null : reader.GetInt64(18),reader.GetDecimal(19),
                reader.IsDBNull(20) ? 0 : reader.GetInt64(20),reader.IsDBNull(21) ? 0 : reader.GetInt64(21),reader.IsDBNull(22) ? 4 : reader.GetInt32(22)));
        return result;
    }
    private async Task Adjust(NpgsqlConnection c,NpgsqlTransaction tx,WalletAccount account,decimal amount,long counterparty,int refType,
        string reason,long time,string key,long station,CancellationToken token)
    {
        if (amount != 0 && (await wallets.AdjustAsync(c,tx,account,amount,counterparty,refType,reason,time,key,"market:"+station,token,referenceId:station)).Replayed)
            throw new MarketError("MARKET_SETTLEMENT_RECONCILIATION_REQUIRED");
    }

    private async Task SettleBrokerFee(NpgsqlConnection c,NpgsqlTransaction tx,WalletAccount payer,decimal fee,MarketVenue venue,
        string reason,long time,string key,CancellationToken token)
    {
        if (fee==0) return;
        if (venue.BrokerFeeRecipient is { } recipient && recipient!=payer)
        {
            if ((await wallets.TransferAsync(c,tx,payer,recipient,fee,46,reason,time,key,"market:"+venue.Id,token,referenceId:venue.Id)).Replayed)
                throw new MarketError("MARKET_SETTLEMENT_RECONCILIATION_REQUIRED");
            return;
        }

        await Adjust(c,tx,payer,-fee,venue.OwnerId,46,reason,time,key,venue.Id,token);
        if (venue.IsStructure)
            await Adjust(c,tx,payer,fee,payer.OwnerId,46,reason,time,key+":credit",venue.Id,token);
    }

    private static bool HasCorporateHangarTakeRole(SessionRoles? roles, long stationId, int flag) =>
        Eve.Corporations.CorporationRoles.HasHangarAccess(roles, stationId, flag, take: true);

    private async Task<CorporationOffice?> OfficeHoldingAsync(NpgsqlConnection c,NpgsqlTransaction tx,MarketVenue station,
        long corporationId,long locationId,int flag,CancellationToken token) =>
        !station.IsStructure && ItemFlags.IsCorporationHangar(flag) && OfficeStore is { } offices &&
        await offices.GetAsync(c,tx,corporationId,station.Id,cancellationToken:token) is { } office &&
        office.HoldsLocation(locationId) ? office : null;

    private static MarketRequest ValidatePlacement(MarketRequest request,string operationKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        if (request.ExpectedBrokerFee is { } quote && !double.IsFinite(quote)) request=request with { ExpectedBrokerFee=null };
        if (request.Quantity is <= 0 or > int.MaxValue || request.MinimumVolume <= 0 || request.MinimumVolume > request.Quantity)
            throw new MarketError("MktInvalidMinVolumeCannotExceedQuantity");
        if (request.TypeId <= 0 || request.Price <= 0 || request.Price > (decimal)MarketRules.MaximumOrderPrice || request.Price != decimal.Round(request.Price,2))
            throw new MarketError("INVALID_MARKET_PRICE");
        if (request.Duration>0 && !MarketRules.IsTick(request.Price)) throw new MarketError("MARKET_PRICE_TICK");
        if (!MarketRules.IsAllowedDuration(request.Duration) || !MarketRules.IsAllowedBuyRange(request.Range)) throw new MarketError("INVALID_MARKET_DURATION_OR_RANGE");
        return request;
    }

    public Task<MarketReceipt> PlaceAsync(MarketRequest request,string operationKey,CancellationToken token = default,long dockedLocationId = 0,
        double priorSellValue = 0)
    {
        request=ValidatePlacement(request,operationKey);
        return Write((c,tx) => PlaceWithinTransactionAsync(c,tx,request,operationKey,token,
            dockedLocationId:dockedLocationId,priorSellValue:priorSellValue),token);
    }

    /// <summary>Places every immediate multi-buy line inside one serializable market transaction.</summary>
    public Task<IReadOnlyList<MarketReceipt>> PlaceBuyOrdersAsync(
        IReadOnlyList<(MarketRequest Request,string OperationKey)> requests,CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0) return Task.FromResult<IReadOnlyList<MarketReceipt>>([]);
        var prepared=requests.Select(line => (Request:ValidatePlacement(line.Request,line.OperationKey),line.OperationKey)).ToArray();
        if (prepared.Select(line => line.OperationKey).Distinct(StringComparer.Ordinal).Count() != prepared.Length)
            throw new ArgumentException("A multi-buy line must have its own operation key.",nameof(requests));
        var first=prepared[0].Request;
        if (prepared.Any(line => !line.Request.Buying || line.Request.ActorId != first.ActorId ||
            line.Request.StationId != first.StationId || line.Request.UseCorporation != first.UseCorporation))
            throw new MarketError("INVALID_MULTI_BUY_REQUEST");
        return Write(async (c,tx) =>
        {
            var receipts=new List<MarketReceipt>(prepared.Length);
            foreach (var line in prepared)
                receipts.Add(await PlaceWithinTransactionAsync(c,tx,line.Request,line.OperationKey,token,immediateMultiBuy:true));
            return (IReadOnlyList<MarketReceipt>)receipts;
        },token);
    }

    private async Task<MarketReceipt> PlaceWithinTransactionAsync(
        NpgsqlConnection c,NpgsqlTransaction tx,MarketRequest request,string operationKey,CancellationToken token,bool immediateMultiBuy = false,
        long dockedLocationId = 0,double priorSellValue = 0)
    {
        // A replay key must keep the same participants and terms; collisions are conflicts.
        await using (var guard = Command(c,tx,"SELECT pg_advisory_xact_lock(hashtextextended($1,0))","market:"+Schema+":command:"+operationKey))
            await guard.ExecuteNonQueryAsync(token);
        var actor = await characters.LockAndGetAsync(c,tx,request.ActorId,token) ?? throw new MarketError("CHARACTER_NOT_FOUND");
        var account=new WalletAccount(actor.Id);
        SessionRoles? corporationRoles=null;
        if(request.UseCorporation)
        {
            var authority=await corporations.MarketAuthorityAsync(c,tx,actor.Id,null,request.StationId,token,requireWalletTake:true);
            account=authority.Wallet;
            corporationRoles=authority.Roles;
        }
        var terms = new CommandTerms(request,account);
        var fingerprint = JsonSerializer.Serialize(terms);
        MarketReceipt? replay=null;
        await using (var prior = Command(c,tx,$"SELECT fingerprint,result::text FROM {Schema}.commands WHERE operation_key=$1",operationKey))
        await using (var reader = await prior.ExecuteReaderAsync(token))
            if (await reader.ReadAsync(token))
            {
                if (JsonSerializer.Deserialize<CommandTerms>(reader.GetString(0)) != terms) throw new MarketError("MARKET_OPERATION_CONFLICT");
                replay=JsonSerializer.Deserialize<MarketReceipt>(reader.GetString(1))!;
            }
        if (replay is not null)
        {
            if (immediateMultiBuy && replay.ImmediateOrder is null)
            {
                var venue = await ResolveVenueAsync(actor.Id,request.StationId,true,token);
                replay = replay with
                {
                    ImmediateOrder = ImmediateBuyOrder(request,actor.Id,account,venue.Location,now(),replay.FilledQuantity),
                };
                await using var update = Command(c,tx,$"UPDATE {Schema}.commands SET result=$2::jsonb WHERE operation_key=$1",
                    operationKey,JsonSerializer.Serialize(replay));
                await update.ExecuteNonQueryAsync(token);
            }
            return replay;
        }
        var station=await ResolveVenueAsync(actor.Id,request.StationId,true,token);
        if (request.Duration > 0 && station.IsStructure &&
            (StructureDirectory is not { } directory || !await directory.LockForOrderAsync(c,tx,station.Id,token)))
            throw new MarketError("MARKET_STATION_NOT_FOUND");
        var context = await Context(c,tx,actor.Id,station,token);
        var current = new MarketLocation(actor.StationId,actor.SolarSystemId,actor.ConstellationId,actor.RegionId);
        var location = station.Location;

        var duration = request.Duration;
        // The character's last station is retained after undock. Require the live docking location as well.
        var localBuy = request.Buying && dockedLocationId == location.StationId &&
            dockedLocationId == (actor.StructureId ?? actor.StationId);
        if (!localBuy && (!request.Buying || duration>0))
        {
            if (topology.OrderDistance(current,location) > (request.Buying ? context.Limits.BuyRange : context.Limits.SellRange))
                throw new MarketError("MARKET_REMOTE_SKILL_REQUIRED");
        }
        if (duration>0)
        {
            if (request.Buying && !localBuy && request.Range > context.Limits.Visibility)
                throw new MarketError("MARKET_VISIBILITY_REQUIRED");
            if (request.ExpectedBrokerFee is { } quoted && double.IsFinite(quoted) && Math.Abs(quoted-context.BrokerCommissionRate)>0.0001)
                throw new MarketError("MktBrokersFeeUnexpected2",("actualBrokerFeePerc",100*context.BrokerCommissionRate),("expectedBrokerFeePercentage",quoted));
            await using var count = Command(c,tx,$"SELECT count(*) FROM {Schema}.orders WHERE NOT is_npc AND actor_id=$1 AND state=0",actor.Id);
            if ((long)(await count.ExecuteScalarAsync(token))! >= context.Limits.Count) throw new MarketError("MARKET_ORDER_LIMIT");
        }

        await using (var bookLock = Command(c,tx,"SELECT pg_advisory_xact_lock(hashtextextended($1,0))",$"market:{Schema}:book:{station.RegionId}:{request.TypeId}"))
            await bookLock.ExecuteNonQueryAsync(token);
        var time = now();
        var (held,plans) = await MatchAsync(c,tx,actor.Id,request.TypeId,request.Buying,request.Price,request.Quantity,request.Range,station,time,token);
        var byId = held.ToDictionary(o => o.Row.Id);
        var makerRemaining = held.ToDictionary(o => o.Row.Id,o => o.Row.VolumeRemaining);
        var makerEscrow = held.ToDictionary(o => o.Row.Id,o => o.Escrow);
        var changedMakerIds = new HashSet<long>();
        var filledByPlan = plans.Sum(plan => plan.Quantity);
        var remaining = request.Quantity - filledByPlan;
        var openOrderValue = duration > 0 && remaining > 0 ? checked(request.Price * remaining) : 0m;
        var buyValue = request.Buying ? checked(request.Price * request.Quantity) : 0m;
        // The buy dialog uses the pilot's system. The sell dialog uses the inventory's market location.
        var taxed = duration > 0 && topology.IsSafeSec(request.Buying ? current.SolarSystemId : station.SolarSystemId);
        var securityTax = 0m;
        if (taxed)
        {
            securityTax = request.Buying
                ? MarketRules.ToWalletAmount(MarketRules.RoundIsk((double)buyValue * 0.05))
                : SellSecurityTax(priorSellValue + (double)request.Price * request.Quantity) - SellSecurityTax(priorSellValue);
        }
        var brokerFee = openOrderValue > 0 ? MarketRules.ToWalletAmount(MarketRules.BrokerFee(context, null, (double)openOrderValue).Amount) : 0m;
        var sccSurcharge = openOrderValue > 0 ? MarketRules.ToWalletAmount(MarketRules.SccSurcharge(context, null, (double)openOrderValue).Amount) : 0m;
        var accounts = plans.Where(p => !p.Order.IsNpc).Select(p => byId[p.Order.Id].Wallet).Append(account);
        if (brokerFee>0 && station.BrokerFeeRecipient is { } recipient)
        {
            await wallets.EnsureAsync(c,tx,recipient.OwnerId,token);
            accounts=accounts.Append(recipient);
        }
        var participants=accounts.Distinct().ToArray();
        var locked = await wallets.LockBalancesAsync(c,tx,participants,token);
        Item? stock = null;
        CorporationOffice? stockOffice = null;
        if (!request.Buying)
        {
            stock = request.ItemId is { } itemId ? await items.LockAndGetAsync(c,tx,itemId,token) : null;
            var personalStock=stock is not null && stock.OwnerId==actor.Id && stock.Flag==ItemFlags.Hangar && stock.LocationId==station.Id;
            if (stock is not null && stock.OwnerId==account.OwnerId)
                stockOffice=await OfficeHoldingAsync(c,tx,station,account.OwnerId,stock.LocationId,stock.Flag,token);
            var corpStock=stock is not null && stock.OwnerId==account.OwnerId &&
                HasCorporateHangarTakeRole(corporationRoles,station.Id,stock.Flag) &&
                (stock.LocationId==station.Id || stockOffice is not null);
            if (stock is null || stock.TypeId != request.TypeId || (!personalStock && !corpStock) || stock.Quantity < request.Quantity)
                throw new MarketError("MARKET_ITEM_CUSTODY_INVALID");
            if (stock.Singleton) throw new MarketError("MARKET_ITEM_ASSEMBLED", ("item", stock.TypeId));
        }
        if ((request.Buying || taxed) && locked[account] < buyValue + brokerFee + sccSurcharge + securityTax)
            throw new InsufficientFundsException(account.OwnerId);
        await Adjust(c,tx,account,-securityTax,1_000_125,194,"Market security tax",time,
            $"market:{Schema}:{operationKey}:security-tax",station.Id,token);
        var delivered = new List<long>();
        var grossTotal = 0m;
        var filled = 0L;
        var index = 0;
        foreach (var plan in plans)
        {
            var maker = byId[plan.Order.Id];
            var makerVolume = makerRemaining[maker.Row.Id];
            if (plan.Quantity <= 0 || plan.Quantity > makerVolume) throw new MarketError("MARKET_ESCROW_INCONSISTENT");
            var makerStation = await ResolveVenueAsync(actor.Id,maker.Row.Location.StationId,true,token);
            var makerAccount = maker.Row.IsNpc ? new WalletAccount(makerStation.OwnerId) : maker.Wallet;
            var makerActor = maker.Row.IsNpc ? makerStation.OwnerId : maker.Actor;
            var buyer = request.Buying ? actor.Id : makerActor;
            var seller = request.Buying ? makerActor : actor.Id;
            var sellerAccount = request.Buying ? makerAccount : account;
            var buyerAccount = request.Buying ? account : makerAccount;
            var destination = request.Buying ? makerStation : station; // buyer goods stay at the seller's station
            var sellerContext = request.Buying && !maker.Row.IsNpc ? await Context(c,tx,seller,makerStation,token) : context;
            var tax = request.Buying && maker.Row.IsNpc ? 0m : MarketRules.ToWalletAmount(MarketRules.SalesTax(sellerContext,(double)plan.GrossAmount));
            var key = $"market:{Schema}:{operationKey}:fill:{index}";
            var makerEscrowDelta = !request.Buying && !maker.Row.IsNpc ? checked(maker.Row.Price * plan.Quantity) : 0m;
            if (request.Buying)
            {
                if (maker.Row.IsNpc)
                    await Adjust(c,tx,account,-plan.GrossAmount,makerStation.OwnerId,2,"Market purchase",time,key+":purchase",destination.Id,token);
                else if (buyerAccount == sellerAccount)
                {
                    await Adjust(c,tx,account,-plan.GrossAmount,seller,2,"Market purchase",time,key+":purchase",destination.Id,token);
                    await Adjust(c,tx,account,plan.GrossAmount,buyer,2,"Market sale",time,key+":sale",destination.Id,token);
                }
                else if ((await wallets.TransferAsync(c,tx,buyerAccount,sellerAccount,plan.GrossAmount,2,"Market transaction",time,key+":transfer","market:"+destination.Id,token,referenceId:destination.Id)).Replayed)
                    throw new MarketError("MARKET_SETTLEMENT_RECONCILIATION_REQUIRED");
            }
            else
            {
                var makerEscrowRemaining=makerEscrow[maker.Row.Id];
                if (!maker.Row.IsNpc && makerEscrowRemaining != checked(maker.Row.Price*makerVolume))
                    throw new MarketError("MARKET_ESCROW_INCONSISTENT");
                await Adjust(c,tx,account,plan.GrossAmount,maker.Row.IsNpc ? makerStation.OwnerId : buyerAccount.OwnerId,2,"Market sale",time,key+":sale",destination.Id,token);
            }
            if (tax>0) await Adjust(c,tx,sellerAccount,-tax,destination.OwnerId,54,"Market transaction tax",time,key+":tax",destination.Id,token);
            var improvement = makerEscrowDelta - plan.GrossAmount;
            if (improvement > 0)
                await Adjust(c,tx,buyerAccount,improvement,makerStation.OwnerId,42,"Market price improvement refund",time,
                    key+":improvement",makerStation.Id,token);
            Item moved;
            if (request.Buying && maker.Row.IsNpc)
            {
                var id = await items.CreateAsync(c,tx,new NewItem(request.TypeId,actor.Id,destination.Id,ItemFlags.Hangar,plan.Quantity),token);
                moved = (await items.LockAndGetAsync(c,tx,id,token))!;
            }
            else
            {
                var from = request.Buying
                    ? maker.ItemId is { } escrowId ? await items.LockAndGetAsync(c,tx,escrowId,token) : null
                    : await items.LockAndGetAsync(c,tx,stock!.Id,token);
                if (from is null || from.TypeId != request.TypeId || from.Quantity < plan.Quantity ||
                    request.Buying && (from.Quantity != makerVolume || from.OwnerId != maker.SourceOwner ||
                        from.LocationId != EscrowBase+maker.Row.Id || from.Flag != ItemFlags.Hangar))
                    throw new MarketError("MARKET_ITEM_CUSTODY_INVALID");
                moved = await items.MoveStackAsync(c,tx,from,plan.Quantity,
                    !request.Buying && maker.Row.IsNpc ? makerStation.OwnerId : buyer,destination.Id,ItemFlags.Hangar,token);
                if (!request.Buying && maker.Row.IsNpc) await items.DeleteAsync(c,tx,moved.Id,token);
            }
            if (request.Buying || !maker.Row.IsNpc) delivered.Add(moved.Id);
            var remainingMaker = makerVolume-plan.Quantity;
            await using (var update = Command(c,tx,$"""
                UPDATE {Schema}.orders SET vol_remaining=vol_remaining-$2,
                    state=CASE WHEN vol_remaining-$2=0 AND NOT is_npc THEN 1 ELSE state END,
                    escrow_isk=escrow_isk-$3,escrow_item_id=CASE WHEN vol_remaining-$2=0 THEN NULL ELSE escrow_item_id END,
                    npc_filled_volume=npc_filled_volume+CASE WHEN is_npc THEN $2 ELSE 0 END,
                    last_state_change_ms=$4 WHERE id=$1 AND vol_remaining >= $2
                """,maker.Row.Id,plan.Quantity,makerEscrowDelta,time))
                if (await update.ExecuteNonQueryAsync(token)!=1) throw new MarketError("MARKET_ORDER_NOT_ACTIVE");
            makerRemaining[maker.Row.Id]=remainingMaker;
            makerEscrow[maker.Row.Id]-=makerEscrowDelta;
            changedMakerIds.Add(maker.Row.Id);
            await using (var history = Command(c,tx,$"""
                INSERT INTO {Schema}.fills(order_id,type_id,buyer_id,seller_id,buyer_wallet,seller_wallet,buyer_account,seller_account,
                    station_id,region_id,quantity,price,gross,tax,time_ms,operation_key,fill_index)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17)
                """,maker.Row.Id,request.TypeId,buyer,seller,buyerAccount.OwnerId,sellerAccount.OwnerId,buyerAccount.AccountKey,sellerAccount.AccountKey,
                destination.Id,station.RegionId,plan.Quantity,plan.Price,plan.GrossAmount,tax,time,operationKey,index))
                await history.ExecuteNonQueryAsync(token);
            filled += plan.Quantity; grossTotal += plan.GrossAmount; index++;
        }
        long? opened = null;
        if (duration>0 && remaining>0)
        {
            var value = openOrderValue;
            await SettleBrokerFee(c,tx,account,brokerFee,station,"Market broker fee",time,$"market:{Schema}:{operationKey}:broker",token);
            await Adjust(c,tx,account,-sccSurcharge,station.OwnerId,149,"Market provider tax",time,
                $"market:{Schema}:{operationKey}:scc",station.Id,token);
            if (request.Buying) await Adjust(c,tx,account,-value,station.OwnerId,42,"Market buy escrow",time,$"market:{Schema}:{operationKey}:escrow",station.Id,token);
            await using (var insert = Command(c,tx,$"""
                INSERT INTO {Schema}.orders(type_id,bid,price,vol_remaining,vol_entered,min_volume,range_value,station_id,solar_system_id,constellation_id,region_id,
                    issued_ms,duration_days,actor_id,wallet_owner_id,account_key,escrow_isk,source_owner_id,source_location_id,source_flag)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20) RETURNING id
                """,request.TypeId,request.Buying,request.Price,remaining,request.Quantity,
                request.Buying ? request.MinimumVolume : 1L,
                request.Buying ? request.Range : -1,station.Id,station.SolarSystemId,station.ConstellationId,station.RegionId,time,duration,
                actor.Id,account.OwnerId,account.AccountKey,request.Buying ? value : 0m,
                stock?.OwnerId ?? actor.Id,stock?.LocationId ?? station.Id,stock?.Flag ?? ItemFlags.Hangar))
                opened = (long)(await insert.ExecuteScalarAsync(token))!;
            await ScheduleExpiryAsync(c,tx,opened.Value,time,duration,token);
            if (!request.Buying)
            {
                var rest = await items.LockAndGetAsync(c,tx,stock!.Id,token) ?? throw new MarketError("MARKET_ITEM_CUSTODY_INVALID");
                var escrow = await items.MoveStackAsync(c,tx,rest,remaining,stock!.OwnerId,EscrowBase+opened.Value,ItemFlags.Hangar,token);
                await using var bind = Command(c,tx,$"UPDATE {Schema}.orders SET escrow_item_id=$2 WHERE id=$1",opened.Value,escrow.Id);
                await bind.ExecuteNonQueryAsync(token);
            }
        }
        var changes=new List<MarketOrderChange>();
        foreach (var makerId in plans.Select(plan=>plan.Order.Id).Where(changedMakerIds.Contains).Distinct())
        {
            var maker=byId[makerId];
            if (maker.Row.IsNpc) continue;
            var makerVolume=makerRemaining[makerId];
            var makerState=makerVolume==0 ? 1 : 0;
            var changedMaker=new MarketOwnedOrder(maker.Row with { VolumeRemaining=makerVolume },maker.Actor,
                maker.Wallet.OwnerId,maker.Wallet.AccountKey,makerEscrow[makerId],makerState,time);
            changes.Add(new(changedMaker,makerState==1 ? "Filled" : "PartialFill",
                await NoticeRecipientsAsync(c,tx,maker.Wallet.OwnerId,maker.Actor,maker.Row.Location.StationId,[],token)));
        }
        if (opened is { } openedId)
        {
            var openedRow=new MarketOrder(openedId,request.TypeId,request.Buying,request.Price,remaining,request.Quantity,
                request.Buying ? request.MinimumVolume : 1L,request.Buying ? request.Range : -1,location,time,duration);
            var openedEscrow=request.Buying ? checked(request.Price*remaining) : 0m;
            var created=new MarketOwnedOrder(openedRow,actor.Id,account.OwnerId,account.AccountKey,openedEscrow,0,time);
            changes.Add(new(created,"Created",await NoticeRecipientsAsync(c,tx,account.OwnerId,actor.Id,station.Id,[],token)));
        }
        IReadOnlyList<MarketInventoryChange> inventoryChanges=[];
        if (stock is { } originalStock)
        {
            var currentStock=await items.LockAndGetAsync(c,tx,originalStock.Id,token);
            if (currentStock != originalStock)
                inventoryChanges=[new(actor.Id,originalStock,currentStock) { OfficeId=stockOffice?.OfficeId }];
        }
        var receipt = new MarketReceipt(operationKey,opened,filled,grossTotal,delivered,participants) { ChangedOrders=changes,
            ImmediateOrder=immediateMultiBuy ? ImmediateBuyOrder(request,actor.Id,account,location,time,filled) : null,
            InventoryChanges=inventoryChanges,
            TouchedBooks=filled>0 || opened is not null ? [new TouchedBook(station.RegionId,request.TypeId)] : [] };
        await using (var finish = Command(c,tx,$"INSERT INTO {Schema}.commands(operation_key,fingerprint,time_ms,result) VALUES($1,$2,$3,$4::jsonb)",
            operationKey,fingerprint,time,JsonSerializer.Serialize(receipt))) await finish.ExecuteNonQueryAsync(token);
        return receipt;
    }

    private static decimal SellSecurityTax(double enteredValue)
    {
        var tax = enteredValue * 0.05;
        var cents = tax * 100;
        var wholeCents = Math.Floor(cents);
        var rounded = Math.Round(cents, MidpointRounding.AwayFromZero);
        // Python rounds the original float. Scaling it to cents can hide which side of a half-cent it was on.
        if (cents - wholeCents == 0.5 && Math.FusedMultiplyAdd(tax, 100, -cents) < 0)
            rounded--;
        return (decimal)rounded / 100m;
    }

    private static MarketOwnedOrder ImmediateBuyOrder(
        MarketRequest request,long actorId,WalletAccount account,MarketLocation location,long issuedMs,long filledQuantity)
    {
        var remaining=request.Quantity-filledQuantity;
        if (remaining < 0) throw new InvalidOperationException("A multi-buy receipt exceeded its requested quantity.");
        var id=NextImmediateBuyOrderId(issuedMs);
        var order=new MarketOrder(id,request.TypeId,true,request.Price,remaining,request.Quantity,request.MinimumVolume,
            request.Range,location,issuedMs,0);
        return new(order,actorId,account.OwnerId,account.AccountKey,checked(request.Price*remaining),2,issuedMs);
    }

    // Stored orders use the market schema's 1..99,999,999 sequence. This response-only range is generated from the
    // injected clock, as in EveJS; a process-local counter keeps concurrent lines distinct and the ID never persists as an order.
    private static long NextImmediateBuyOrderId(long nowMs)
    {
        var timeComponent=Math.Max(0,nowMs%1_000_000_000L);
        var candidate=8_000_000_000_000_000L+timeComponent*1_000L;
        while (true)
        {
            var current=Volatile.Read(ref _lastImmediateBuyOrderId);
            var next=Math.Max(candidate,checked(current+1));
            if (Interlocked.CompareExchange(ref _lastImmediateBuyOrderId,next,current)==current)
                return next;
        }
    }

    private sealed record ControlTerms(string Action,long ActorId,long OrderId);
    private async Task<(HeldOrder Order,int State)?> GetOrder(NpgsqlConnection c,NpgsqlTransaction tx,long id,bool locked,CancellationToken token)
    {
        await using var command=Command(c,tx,$"""
            SELECT {MarketStore.BookColumns},actor_id,wallet_owner_id,account_key,escrow_item_id,escrow_isk,source_owner_id,source_location_id,source_flag,state
            FROM {Schema}.orders WHERE id=$1
            """ + (locked ? " FOR UPDATE" : ""),id);
        await using var r=await command.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) return null;
        return (new HeldOrder(MarketStore.Read(r),r.IsDBNull(15) ? 0 : r.GetInt64(15),
            new(r.IsDBNull(16) ? 0 : r.GetInt64(16),r.IsDBNull(17) ? 1000 : r.GetInt32(17)),
            r.IsDBNull(18) ? null : r.GetInt64(18),r.GetDecimal(19),r.IsDBNull(20) ? 0 : r.GetInt64(20),
            r.IsDBNull(21) ? 0 : r.GetInt64(21),r.IsDBNull(22) ? 4 : r.GetInt32(22)),r.GetInt32(23));
    }

    public async Task<MarketReceipt> CancelAsync(long actorId,long orderId,string operationKey,CancellationToken token = default) =>
        (await CloseAsync(actorId,orderId,operationKey,CloseCause.Cancelled,token))!;

public Task<MarketReceipt> ModifyAsync(long actorId,long orderId,decimal newPrice,string operationKey,CancellationToken token = default,
        decimal? expectedPrice = null,long? expectedIssuedMs = null,long? expectedVolume = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        if (newPrice <= 0 || newPrice > (decimal)MarketRules.MaximumOrderPrice)
            throw new MarketError("INVALID_MARKET_PRICE");
        if (!MarketRules.IsTick(newPrice)) throw new MarketError("MARKET_PRICE_TICK");
        return Write(async (c,tx) =>
        {
            await using (var guard=Command(c,tx,"SELECT pg_advisory_xact_lock(hashtextextended($1,0))","market:"+Schema+":command:"+operationKey))
                await guard.ExecuteNonQueryAsync(token);
            var terms=new ControlTerms("modify:"+newPrice.ToString("0.00",System.Globalization.CultureInfo.InvariantCulture),actorId,orderId);
            await using (var prior=Command(c,tx,$"SELECT fingerprint,result::text FROM {Schema}.commands WHERE operation_key=$1",operationKey))
            await using (var r=await prior.ExecuteReaderAsync(token))
            {
                if (await r.ReadAsync(token))
                {
                    if (JsonSerializer.Deserialize<ControlTerms>(r.GetString(0)) != terms) throw new MarketError("MARKET_OPERATION_CONFLICT");
                    return JsonSerializer.Deserialize<MarketReceipt>(r.GetString(1))!;
                }
            }
            var actor=await characters.LockAndGetAsync(c,tx,actorId,token) ?? throw new MarketError("CHARACTER_NOT_FOUND");
            var initial=await GetOrder(c,tx,orderId,false,token) ?? throw new MarketError("MARKET_ORDER_NOT_FOUND");
            var first=initial.Order;
            if (first.Row.IsNpc) throw new MarketError("MARKET_ORDER_ACCESS_DENIED");
            if (first.Wallet.OwnerId != first.Actor &&
                (await corporations.MarketAuthorityAsync(c,tx,actorId,first.Wallet.AccountKey,first.Row.Location.StationId,token,requireWalletTake:true)).Wallet != first.Wallet)
                throw new MarketError("MARKET_ORDER_ACCESS_DENIED");
            if (first.Wallet.OwnerId == first.Actor && actor.Id != first.Actor) throw new MarketError("MARKET_ORDER_ACCESS_DENIED");
            await using (var bookLock=Command(c,tx,"SELECT pg_advisory_xact_lock(hashtextextended($1,0))",$"market:{Schema}:book:{first.Row.Location.RegionId}:{first.Row.TypeId}"))
                await bookLock.ExecuteNonQueryAsync(token);
            var current=await GetOrder(c,tx,orderId,true,token) ?? throw new MarketError("MARKET_ORDER_NOT_FOUND");
            var order=current.Order;
            if (order.Row.IsNpc) throw new MarketError("MARKET_ORDER_ACCESS_DENIED");
            var time=now();
            async Task<MarketReceipt> Save(MarketReceipt receipt)
            {
                await using var save=Command(c,tx,$"INSERT INTO {Schema}.commands(operation_key,fingerprint,time_ms,result) VALUES($1,$2,$3,$4::jsonb)",
                    operationKey,JsonSerializer.Serialize(terms),time,JsonSerializer.Serialize(receipt));
                await save.ExecuteNonQueryAsync(token);
                return receipt;
            }
            if (current.State != 0 || order.Row.VolumeRemaining <= 0 ||
                order.Row.Bid && order.Wallet.OwnerId != order.Actor &&
                (await characters.GetLiveManyAsync(c,tx,[order.Actor],token,forShare:false)).Count == 0)
                return await Save(new(operationKey,orderId,0,0m,[],[]));
            if ((decimal)order.Row.IssuedMs+order.Row.Duration*86400000L<=time)
                return await Save(new(operationKey,orderId,0,0m,[],[]));
            var station=await ResolveVenueAsync(actor.Id,order.Row.Location.StationId,true,token);
            // Check the quoted terms under the order lock before changing escrow or charging fees.
            if (expectedPrice is { } shownPrice && shownPrice != order.Row.Price ||
                expectedIssuedMs is { } shownIssued && shownIssued != order.Row.IssuedMs ||
                expectedVolume is { } shownVolume && shownVolume != order.Row.VolumeRemaining && order.Row.Price != newPrice)
                throw new MarketError("MARKET_ORDER_STALE");
            var context=await Context(c,tx,actor.Id,station,token);
            var location=new MarketLocation(actor.StationId,actor.SolarSystemId,actor.ConstellationId,actor.RegionId);
            if (topology.OrderDistance(location,station.Location) > context.Limits.ModifyRange)
                throw new MarketError("MARKET_REMOTE_SKILL_REQUIRED");
            if (order.Row.Price == newPrice) return await Save(new(operationKey,orderId,0,0m,[],[]));
            // Modification waits five minutes after the later of issue and last modification.
            var readyAt = Math.Max(order.Row.IssuedMs,await LastModifiedAsync(c,tx,orderId,token)) + MarketRules.ModificationDelayMs;
            if (time < readyAt) throw new MarketError("MARKET_MODIFY_TOO_SOON",("remainingSeconds",(readyAt-time+999)/1000));

            var oldVolume=order.Row.VolumeRemaining;
            var oldValue=checked(order.Row.Price*oldVolume);
            var newValue=checked(newPrice*oldVolume);
            var brokerFee=MarketRules.ToWalletAmount(MarketRules.BrokerFee(context,(double)oldValue,(double)newValue).Amount);
            if (order.Row.Bid && order.Escrow != oldValue || !order.Row.Bid && order.Escrow != 0m)
                throw new MarketError("MARKET_ESCROW_INCONSISTENT");
            var (opposing,fills)=await MatchAsync(c,tx,actor.Id,order.Row.TypeId,order.Row.Bid,newPrice,oldVolume,order.Row.Range,station,time,token);
            var byId=opposing.ToDictionary(o=>o.Row.Id);
            var makerRemaining=opposing.ToDictionary(o=>o.Row.Id,o=>o.Row.VolumeRemaining);
            var makerEscrow=opposing.ToDictionary(o=>o.Row.Id,o=>o.Escrow);
            var changedWallets=new HashSet<WalletAccount>{order.Wallet};
            if (brokerFee>0 && station.BrokerFeeRecipient is { } recipient)
            {
                await wallets.EnsureAsync(c,tx,recipient.OwnerId,token);
                changedWallets.Add(recipient);
            }
            foreach (var fill in fills)
                if (!fill.Order.IsNpc && (order.Row.Bid || fill.Order.Price > fill.Price))
                    changedWallets.Add(byId[fill.Order.Id].Wallet);
            await wallets.LockBalancesAsync(c,tx,changedWallets.OrderBy(wallet=>wallet.OwnerId).ThenBy(wallet=>wallet.AccountKey).ToArray(),token);
            Item? ownSellItem=null;
            if (!order.Row.Bid)
            {
                ownSellItem=order.ItemId is { } itemId ? await items.LockAndGetAsync(c,tx,itemId,token) : null;
                if (ownSellItem is null || ownSellItem.TypeId != order.Row.TypeId || ownSellItem.OwnerId != order.SourceOwner ||
                    ownSellItem.LocationId != EscrowBase+orderId || ownSellItem.Flag != ItemFlags.Hangar ||
                    ownSellItem.Quantity != oldVolume) throw new MarketError("MARKET_ITEM_CUSTODY_INVALID");
            }


            var reserveDelta=order.Row.Bid ? newValue-oldValue : 0m;
            var sccFee=MarketRules.ToWalletAmount(MarketRules.SccSurcharge(context,(double)oldValue,(double)newValue).Amount);
            await Adjust(c,tx,order.Wallet,-reserveDelta,station.OwnerId,42,
                reserveDelta > 0 ? "Market buy escrow increase" : "Market buy escrow refund",time,
                $"market:{Schema}:{operationKey}:reserve",station.Id,token);
            await SettleBrokerFee(c,tx,order.Wallet,brokerFee,station,"Market broker fee for modified order",time,
                $"market:{Schema}:{operationKey}:broker",token);
            await Adjust(c,tx,order.Wallet,-sccFee,station.OwnerId,149,"Market provider tax for modified order",time,
                $"market:{Schema}:{operationKey}:scc",station.Id,token);

            var delivered=new List<long>();
            var grossTotal=0m;
            var filled=0L;
            var remaining=oldVolume;
            var escrow=order.Row.Bid ? newValue : 0m;
            var sellerContexts=new Dictionary<(long CharacterId,long StationId),MarketContext>();
            async Task<MarketContext> SellerContext(long characterId,MarketVenue sellerStation)
            {
                var key=(characterId,sellerStation.Id);
                if (!sellerContexts.TryGetValue(key,out var sellerContext))
                    sellerContexts[key]=sellerContext=await Context(c,tx,characterId,sellerStation,token);
                return sellerContext;
            }
            var index=0;
            foreach (var plan in fills)
            {
                var maker=byId[plan.Order.Id];
                var makerVolume=makerRemaining[maker.Row.Id];
                if (plan.Quantity <= 0 || plan.Quantity > makerVolume)
                    throw new MarketError("MARKET_ESCROW_INCONSISTENT");
                var makerStation=await ResolveVenueAsync(actor.Id,maker.Row.Location.StationId,true,token);
                var makerActor=maker.Row.IsNpc ? makerStation.OwnerId : maker.Actor;
                var makerAccount=maker.Row.IsNpc ? new WalletAccount(makerStation.OwnerId) : maker.Wallet;
                var destination=order.Row.Bid ? makerStation : station;
                var buyer=order.Row.Bid ? order.Actor : makerActor;
                var seller=order.Row.Bid ? makerActor : order.Actor;
                var buyerAccount=order.Row.Bid ? order.Wallet : makerAccount;
                var sellerAccount=order.Row.Bid ? makerAccount : order.Wallet;
                var sellerContext=order.Row.Bid
                    ? (maker.Row.IsNpc ? context : await SellerContext(seller,makerStation))
                    : context;
                var tax=order.Row.Bid && maker.Row.IsNpc
                    ? 0m
                    : MarketRules.ToWalletAmount(MarketRules.SalesTax(sellerContext,(double)plan.GrossAmount));
                var key=$"market:{Schema}:{operationKey}:fill:{index}";
                var makerEscrowDelta = !order.Row.Bid && !maker.Row.IsNpc ? checked(maker.Row.Price * plan.Quantity) : 0m;

                if (order.Row.Bid)
                {
                    var limitCost=checked(newPrice*plan.Quantity);
                    if (limitCost < plan.GrossAmount) throw new MarketError("MARKET_ESCROW_INCONSISTENT");
                    if (!maker.Row.IsNpc)
                        await Adjust(c,tx,sellerAccount,plan.GrossAmount,buyerAccount.OwnerId,2,"Market sale",time,
                            key+":sale",destination.Id,token);
                    var improvement=limitCost-plan.GrossAmount;
                    if (improvement>0)
                        await Adjust(c,tx,order.Wallet,improvement,makerStation.OwnerId,42,"Market price improvement refund",time,
                            key+":improvement",makerStation.Id,token);
                    if (tax>0)
                        await Adjust(c,tx,sellerAccount,-tax,destination.OwnerId,54,"Market transaction tax",time,
                            key+":tax",destination.Id,token);

                    Item moved;
                    if (maker.Row.IsNpc)
                    {
                        var id=await items.CreateAsync(c,tx,new NewItem(order.Row.TypeId,order.Actor,destination.Id,ItemFlags.Hangar,plan.Quantity),token);
                        moved=await items.LockAndGetAsync(c,tx,id,token) ?? throw new MarketError("MARKET_ITEM_CUSTODY_INVALID");
                    }
                    else
                    {
                        var source=maker.ItemId is { } escrowId ? await items.LockAndGetAsync(c,tx,escrowId,token) : null;
                        if (source is null || source.TypeId != order.Row.TypeId || source.OwnerId != maker.SourceOwner ||
                            source.LocationId != EscrowBase+maker.Row.Id || source.Flag != ItemFlags.Hangar ||
                            source.Quantity != makerVolume) throw new MarketError("MARKET_ITEM_CUSTODY_INVALID");
                        moved=await items.MoveStackAsync(c,tx,source,plan.Quantity,order.Actor,destination.Id,ItemFlags.Hangar,token);
                    }
                    delivered.Add(moved.Id);
                }
                else
                {
                    var makerEscrowRemaining=makerEscrow[maker.Row.Id];
                    if (!maker.Row.IsNpc && makerEscrowRemaining != checked(maker.Row.Price*makerVolume))
                        throw new MarketError("MARKET_ESCROW_INCONSISTENT");
                    await Adjust(c,tx,order.Wallet,plan.GrossAmount,makerAccount.OwnerId,2,"Market sale",time,
                        key+":sale",destination.Id,token);
                    if (tax>0)
                        await Adjust(c,tx,order.Wallet,-tax,destination.OwnerId,54,"Market transaction tax",time,
                            key+":tax",destination.Id,token);
                    var improvement = makerEscrowDelta - plan.GrossAmount;
                    if (improvement > 0)
                        await Adjust(c,tx,buyerAccount,improvement,makerStation.OwnerId,42,"Market price improvement refund",time,
                            key+":improvement",makerStation.Id,token);

                    var source=order.ItemId is { } ownItemId ? await items.LockAndGetAsync(c,tx,ownItemId,token) : null;
                    if (source is null || source.TypeId != order.Row.TypeId || source.OwnerId != order.SourceOwner ||
                        source.LocationId != EscrowBase+order.Row.Id || source.Flag != ItemFlags.Hangar ||
                        source.Quantity != remaining) throw new MarketError("MARKET_ITEM_CUSTODY_INVALID");
                    var moved=await items.MoveStackAsync(c,tx,source,plan.Quantity,makerActor,destination.Id,ItemFlags.Hangar,token);
                    if (maker.Row.IsNpc) await items.DeleteAsync(c,tx,moved.Id,token);
                    else delivered.Add(moved.Id);
                }

                var remainingMaker=makerVolume-plan.Quantity;
                await using (var update=Command(c,tx,$"""
                    UPDATE {Schema}.orders SET vol_remaining=vol_remaining-$2,
                        state=CASE WHEN vol_remaining-$2=0 AND NOT is_npc THEN 1 ELSE state END,
                        escrow_isk=escrow_isk-$3,escrow_item_id=CASE WHEN vol_remaining-$2=0 THEN NULL ELSE escrow_item_id END,
                        npc_filled_volume=npc_filled_volume+CASE WHEN is_npc THEN $2 ELSE 0 END,
                        last_state_change_ms=$4 WHERE id=$1 AND vol_remaining >= $2
                    """,maker.Row.Id,plan.Quantity,makerEscrowDelta,time))
                    if (await update.ExecuteNonQueryAsync(token)!=1) throw new MarketError("MARKET_ORDER_NOT_ACTIVE");
                makerRemaining[maker.Row.Id]=remainingMaker;
                makerEscrow[maker.Row.Id]-=makerEscrowDelta;
                await using (var history=Command(c,tx,$"""
                    INSERT INTO {Schema}.fills(order_id,type_id,buyer_id,seller_id,buyer_wallet,seller_wallet,buyer_account,seller_account,
                        station_id,region_id,quantity,price,gross,tax,time_ms,operation_key,fill_index)
                    VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17)
                    """,maker.Row.Id,order.Row.TypeId,buyer,seller,buyerAccount.OwnerId,sellerAccount.OwnerId,buyerAccount.AccountKey,sellerAccount.AccountKey,
                    destination.Id,station.RegionId,plan.Quantity,plan.Price,plan.GrossAmount,tax,time,operationKey,index))
                    await history.ExecuteNonQueryAsync(token);
                remaining-=plan.Quantity;
                filled+=plan.Quantity;
                grossTotal+=plan.GrossAmount;
                if (order.Row.Bid) escrow-=checked(newPrice*plan.Quantity);
                index++;
            }

            var finalEscrow=order.Row.Bid ? newValue-checked(newPrice*filled) : 0m;
            if (escrow != finalEscrow || finalEscrow < 0) throw new MarketError("MARKET_ESCROW_INCONSISTENT");
            var state=remaining==0 ? 1 : 0;
            var changedRow=order.Row with { Price=newPrice,VolumeRemaining=remaining,IssuedMs=time };
            await using (var update=Command(c,tx,$"""
                UPDATE {Schema}.orders SET price=$2,vol_remaining=$3,state=CASE WHEN $3=0 THEN 1 ELSE state END,
                    escrow_isk=$4,escrow_item_id=CASE WHEN $3=0 THEN NULL ELSE escrow_item_id END,last_state_change_ms=$5,
                    issued_ms=$5,last_modified_ms=$5
                WHERE id=$1
                """,orderId,newPrice,remaining,finalEscrow,time))
                await update.ExecuteNonQueryAsync(token);
            await ScheduleExpiryAsync(c,tx,orderId,time,order.Row.Duration,token);
            var changedOrder=new MarketOwnedOrder(changedRow,order.Actor,order.Wallet.OwnerId,order.Wallet.AccountKey,
                finalEscrow,state,time);
            var reason=filled==0 ? "Modified" : remaining==0 ? "Filled" : "PartialFill";
            var changes=new List<MarketOrderChange>();
            foreach (var makerId in fills.Select(fill=>fill.Order.Id).Distinct())
            {
                var maker=byId[makerId];
                if (maker.Row.IsNpc) continue;
                var makerVolume=makerRemaining[makerId];
                var makerState=makerVolume==0 ? 1 : 0;
                var changedMaker=new MarketOwnedOrder(maker.Row with { VolumeRemaining=makerVolume },maker.Actor,
                    maker.Wallet.OwnerId,maker.Wallet.AccountKey,makerEscrow[makerId],makerState,time);
                changes.Add(new(changedMaker,makerState==1 ? "Filled" : "PartialFill",
                    await NoticeRecipientsAsync(c,tx,maker.Wallet.OwnerId,maker.Actor,maker.Row.Location.StationId,[],token)));
            }
            var recipients=await NoticeRecipientsAsync(c,tx,order.Wallet.OwnerId,order.Actor,station.Id,[actorId],token);
            changes.Add(new(changedOrder,reason,recipients));
            var receipt=new MarketReceipt(operationKey,orderId,filled,grossTotal,delivered,
                changedWallets.OrderBy(wallet=>wallet.OwnerId).ThenBy(wallet=>wallet.AccountKey).ToArray())
            {
                ChangedOrders=changes,
                ChangedOrder=changedOrder,
                ChangedOrderReason=reason,
                TouchedBooks=[new TouchedBook(station.RegionId,order.Row.TypeId)],
            };
            return await Save(receipt);
        },token);
    }

    /// <summary>Last modification time, or 0 if never modified; updates restart the order duration.</summary>
    private async Task<long> LastModifiedAsync(NpgsqlConnection c,NpgsqlTransaction tx,long orderId,CancellationToken token)
    {
        await using var command = Command(c,tx,$"SELECT last_modified_ms FROM {Schema}.orders WHERE id=$1",orderId);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    public async Task<IReadOnlyList<MarketOwnedOrder>> OwnerOrdersAsync(long actorId,bool corporation,bool includeHistory,CancellationToken token = default)
    {
        await using var c=await source.OpenConnectionAsync(token);
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.RepeatableRead,token);
        var character=await characters.LockAndGetAsync(c,tx,actorId,token) ?? throw new MarketError("CHARACTER_NOT_FOUND");
        var walletOwner=corporation ? character.CorporationId : character.Id;
        if (walletOwner <= 0)
        {
            await tx.CommitAsync(token);
            return [];
        }
        var orders=await store.OrdersForWalletAsync(actorId,walletOwner,includeHistory,token);
        await tx.CommitAsync(token);
        return orders;
    }

    /// <summary>Why the server closes an order; all but the pilot's own cancellation read as an expiry to the client.</summary>
    private enum CloseCause
    {
        Cancelled,
        Expired,
        /// <summary>The structure it was placed in, or the pilot who placed it, is gone: closed before its time.</summary>
        Orphaned,
        /// <summary>Its goods are not in escrow any more: closed when that still holds under the order's lock.</summary>
        GoodsMissing,
    }

    private Task<MarketReceipt?> CloseAsync(long actorId,long orderId,string operationKey,CloseCause cause,CancellationToken token) =>
        Write((c,tx) => CloseWithinTransactionAsync(c,tx,actorId,orderId,operationKey,cause,returnFromGone:true,token),token);

    private async Task<MarketReceipt?> CloseWithinTransactionAsync(NpgsqlConnection c,NpgsqlTransaction tx,long actorId,long orderId,
        string operationKey,CloseCause cause,bool returnFromGone,CancellationToken token)
    {
        var expired=cause != CloseCause.Cancelled;
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        await using (var guard=Command(c,tx,"SELECT pg_advisory_xact_lock(hashtextextended($1,0))","market:"+Schema+":command:"+operationKey))
            await guard.ExecuteNonQueryAsync(token);
        var terms=new ControlTerms(expired ? "expire" : "cancel",actorId,orderId);
        await using (var prior=Command(c,tx,$"SELECT fingerprint,result::text FROM {Schema}.commands WHERE operation_key=$1",operationKey))
        await using (var r=await prior.ExecuteReaderAsync(token))
        {
            if (await r.ReadAsync(token))
            {
                if (JsonSerializer.Deserialize<ControlTerms>(r.GetString(0)) != terms) throw new MarketError("MARKET_OPERATION_CONFLICT");
                // Expiry notices are delivered from the pending receipt; a replay is not another closure.
                return expired ? null : JsonSerializer.Deserialize<MarketReceipt>(r.GetString(1))!;
            }
        }
        var actor = !expired ? await characters.LockAndGetAsync(c,tx,actorId,token) ?? throw new MarketError("CHARACTER_NOT_FOUND") : null;
        var initial=await GetOrder(c,tx,orderId,false,token) ?? throw new MarketError("MARKET_ORDER_NOT_FOUND");
        if (!expired && initial.Order.Wallet.OwnerId != initial.Order.Actor &&
            (await corporations.MarketAuthorityAsync(c,tx,actorId,initial.Order.Wallet.AccountKey,initial.Order.Row.Location.StationId,token)).Wallet != initial.Order.Wallet)
            throw new MarketError("MARKET_ORDER_ACCESS_DENIED");
        await using (var bookLock=Command(c,tx,"SELECT pg_advisory_xact_lock(hashtextextended($1,0))",$"market:{Schema}:book:{initial.Order.Row.Location.RegionId}:{initial.Order.Row.TypeId}"))
            await bookLock.ExecuteNonQueryAsync(token);
        var current=await GetOrder(c,tx,orderId,true,token) ?? throw new MarketError("MARKET_ORDER_NOT_FOUND");
        var order=current.Order;
        if (!expired && (order.Row.IsNpc || order.Wallet.OwnerId == order.Actor && actor!.Id != order.Actor))
            throw new MarketError("MARKET_ORDER_ACCESS_DENIED");
        if (order.Row.IsNpc || current.State != 0) throw new MarketError("MARKET_ORDER_NOT_ACTIVE");
        var venue=await FindVenueAsync(expired ? 0 : actorId,order.Row.Location.StationId,!expired,token);
        var venueId=order.Row.Location.StationId;
        var nowMs=now();
        if (cause == CloseCause.Expired && (operationKey != ExpiryKey(orderId,order.Row.IssuedMs) ||
            (decimal)order.Row.IssuedMs + (decimal)order.Row.Duration*86400000 + MarketExpiry.GraceMs > nowMs))
            throw new MarketError("MARKET_ORDER_NOT_EXPIRED");
        await wallets.LockBalancesAsync(c,tx,[order.Wallet],token);
        var inventoryChanges=new List<MarketInventoryChange>();
        if (order.Row.Bid)
        {
            if (order.Escrow != checked(order.Row.Price*order.Row.VolumeRemaining)) throw new MarketError("MARKET_ESCROW_INCONSISTENT");
            await Adjust(c,tx,order.Wallet,order.Escrow,venue?.OwnerId ?? 0,42,"Market escrow refund",nowMs,
                $"market:{Schema}:{operationKey}:refund",venueId,token);
        }
        else
        {
            var item=order.ItemId is { } id ? await items.LockAndGetAsync(c,tx,id,token) : null;
            var intact=HoldsGoods(order,item);
            if (cause == CloseCause.GoodsMissing && intact) return null;
            if (!intact)
                OnProblem?.Invoke($"sell order {orderId} of type {order.Row.TypeId} held {(item?.LocationId == EscrowBase+orderId ? item.Quantity : 0)} of {order.Row.VolumeRemaining} when it closed");
            // An order that lost its goods still ends: what is left of them goes back.
            if (item is not null && item.LocationId == EscrowBase+orderId)
            {
                var returnLocation=order.SourceLocation;
                var returnFlag=order.SourceFlag;
                CorporationOffice? office=null;
                if (venue is { IsStructure: false } && ItemFlags.IsCorporationHangar(returnFlag) && OfficeStore is { } offices)
                {
                    office=await offices.GetAsync(c,tx,order.SourceOwner,venueId,forUpdate:true,cancellationToken:token);
                    if (office is null || !office.HoldsLocation(returnLocation))
                    {
                        office=null;
                        returnLocation=venueId;
                        returnFlag=CorporationOfficeStore.ImpoundedFlag;
                    }
                    else
                        returnLocation=office.HangarLocationId;
                }
                await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(c, tx);
                var moved=await items.MoveStackAsync(c,tx,item,item.Quantity,order.SourceOwner,returnLocation,returnFlag,token);
                if (venue is null && returnFromGone && ReturnFromGoneStructure is { } returnGoods)
                {
                    await returnGoods(c,tx,order.Row.Location,order.SourceOwner,token);
                    moved=await items.LockAndGetAsync(c,tx,moved.Id,token) ?? moved;
                }
                inventoryChanges.Add(new(order.Actor,item,moved) { OfficeId=office?.OfficeId });
            }
        }
        await using (var close=Command(c,tx,$"UPDATE {Schema}.orders SET state=$2,escrow_isk=0,escrow_item_id=NULL,last_state_change_ms=$3 WHERE id=$1",
            orderId,expired ? 2 : 3,nowMs))
            await close.ExecuteNonQueryAsync(token);
        await CancelExpiryAsync(c,tx,orderId,token);
        var state=expired ? 2 : 3;
        var reason=expired ? "Expiry" : "Cancelled";
        var closedOrder=new MarketOwnedOrder(order.Row,order.Actor,order.Wallet.OwnerId,order.Wallet.AccountKey,0m,state,nowMs);
        var recipients=await NoticeRecipientsAsync(c,tx,order.Wallet.OwnerId,order.Actor,venueId,[actorId],token);
        var result=new MarketReceipt(operationKey,orderId,0,0m,[],[order.Wallet])
        {
            InventoryChanges=inventoryChanges,
            ChangedOrders=[new(closedOrder,reason,recipients)],
            ChangedOrder=closedOrder,
            ChangedOrderReason=reason,
            TouchedBooks=[new TouchedBook(order.Row.Location.RegionId,order.Row.TypeId)],
        };
        await using (var save=Command(c,tx,$"INSERT INTO {Schema}.commands(operation_key,fingerprint,time_ms,result,expiry_notice_pending) VALUES($1,$2,$3,$4::jsonb,$5)",
            operationKey,JsonSerializer.Serialize(terms),nowMs,JsonSerializer.Serialize(result),expired))
            await save.ExecuteNonQueryAsync(token);
        return result;
    }

    /// <summary>
    /// Closes every open order at a structure that is gone, in the caller's transaction: the buyers get their ISK back and the sellers'
    /// goods go through <see cref="ReturnFromGoneStructure"/>, once for each owner. The notices go out with the next sweep.
    /// </summary>
    public async Task<int> CloseAtGoneStructureAsync(NpgsqlConnection c,NpgsqlTransaction tx,long structureId,CancellationToken token = default)
    {
        var orders=await OpenOrdersAsync(c,tx,"station_id=$1",structureId,token);
        var closed=await CloseOrphansAsync(c,tx,orders,token);
        if (ReturnFromGoneStructure is { } returnGoods)
            foreach (var owner in closed.Where(order => !order.Row.Bid).Select(order => order.SourceOwner).Distinct().Order())
                await returnGoods(c,tx,closed[0].Row.Location,owner,token);
        return closed.Count;
    }

    /// <summary>Closes personal orders and bids delivering to the pilot inside the deletion transaction.</summary>
    public async Task<int> CloseOfDeletedPilotAsync(NpgsqlConnection c,NpgsqlTransaction tx,long characterId,CancellationToken token = default) =>
        (await CloseOrphansAsync(c,tx,await OpenOrdersAsync(c,tx,"(wallet_owner_id=$1 OR (bid AND actor_id=$1))",characterId,token),
            token,requireCorporateBidRefund:true)).Count;

    private async Task<List<(long Id,long IssuedMs)>> OpenOrdersAsync(NpgsqlConnection c,NpgsqlTransaction tx,string predicate,long value,CancellationToken token)
    {
        await using var command=Command(c,tx,$"SELECT id,issued_ms FROM {Schema}.orders WHERE {predicate} AND NOT is_npc AND state=0 ORDER BY id",value);
        await using var r=await command.ExecuteReaderAsync(token);
        var orders=new List<(long,long)>();
        while (await r.ReadAsync(token)) orders.Add((r.GetInt64(0),r.GetInt64(1)));
        return orders;
    }

    private async Task<List<HeldOrder>> CloseOrphansAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        IReadOnlyList<(long Id,long IssuedMs)> orders,CancellationToken token,bool requireCorporateBidRefund = false)
    {
        const string savepoint="market_orphan";
        var closed=new List<HeldOrder>();
        foreach (var (id,issued) in orders)
        {
            await tx.SaveAsync(savepoint,token);
            var mustRefund=false;
            try
            {
                var order=(await GetOrder(c,tx,id,false,token))!.Value.Order;
                mustRefund=requireCorporateBidRefund && order.Row.Bid && order.Wallet.OwnerId != order.Actor;
                if (await CloseWithinTransactionAsync(c,tx,0,id,ExpiryKey(id,issued),CloseCause.Orphaned,returnFromGone:false,token) is not null)
                    closed.Add(order);
            }
            catch (Exception error) when (error is MarketError { Code: "MARKET_ORDER_NOT_ACTIVE" } ||
                !mustRefund && error is (MarketError or MoneyLimitException))
            {
                // If the order is still open, its expiry retries with the escrow intact.
                await tx.RollbackAsync(savepoint,token);
                OnProblem?.Invoke($"order {id} was not closed with its structure or pilot: {error.Message}");
            }
            await tx.ReleaseAsync(savepoint,token);
        }
        return closed;
    }

    /// <summary>Closes a sell order whose goods left the escrow. Null when it holds them after all, or is closed already.</summary>
    public async Task<MarketReceipt?> CloseWithoutGoodsAsync(long orderId,CancellationToken token = default)
    {
        if (await ExpiryStateAsync(orderId,token) is not { State: 0 } state) return null;
        try { return await CloseAsync(0,orderId,ExpiryKey(orderId,state.IssuedMs),CloseCause.GoodsMissing,token); }
        catch (MarketError error) when (error.Code is "MARKET_ORDER_NOT_ACTIVE") { return null; }
    }

    // The order remains terminal under the book and row locks, even if the expiry job runs again.
    // Placement keys have no equivalent guard, and an unacknowledged receipt is still an outbox entry.
    // The prefix prefilter is implied by the exact key and enables the partial cleanup index.
    public async Task PurgeExpiryReceiptsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long beforeMs, CancellationToken token)
    {
        await using var command = Command(connection, transaction, $"""
            DELETE FROM {Schema}.commands c USING {Schema}.orders o
            WHERE c.time_ms < $1 AND NOT c.expiry_notice_pending
              AND c.operation_key LIKE 'expiry:%'
              AND o.state = 2 AND NOT o.is_npc
              AND c.operation_key = 'expiry:' || o.id || ':' || o.issued_ms
              AND c.result->>'OrderId' = o.id::text
            """, beforeMs);
        await command.ExecuteNonQueryAsync(token);
    }

    private static string ExpiryKey(long orderId,long issuedMs) => $"expiry:{orderId}:{issuedMs}";

    public async Task<IReadOnlyList<string>> PendingExpiryNoticesAsync(CancellationToken token)
    {
        await using var query = source.CreateCommand($"SELECT operation_key FROM {Schema}.commands WHERE expiry_notice_pending ORDER BY time_ms,operation_key");
        var pending = new List<string>();
        await using var reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) pending.Add(reader.GetString(0));
        return pending;
    }

    public async Task PublishExpiryNoticeAsync(string key, Func<MarketReceipt,CancellationToken,Task> announce,CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var claim = Command(connection,transaction,
            $"SELECT result::text FROM {Schema}.commands WHERE operation_key=$1 AND expiry_notice_pending FOR UPDATE SKIP LOCKED",key);
        if (await claim.ExecuteScalarAsync(token) is not string json) return;
        var receipt = JsonSerializer.Deserialize<MarketReceipt>(json) ?? throw new InvalidDataException("Missing market expiry receipt.");
        await announce(receipt,token);
        await using var ack = Command(connection,transaction,$"UPDATE {Schema}.commands SET expiry_notice_pending=false WHERE operation_key=$1",key);
        await ack.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    /// <summary>Schedules expiry in the placing transaction; immediate orders do not rest.</summary>
    private async Task ScheduleExpiryAsync(NpgsqlConnection c,NpgsqlTransaction tx,long orderId,long issuedMs,int durationDays,CancellationToken token)
    {
        if (durationDays <= 0) return;
        await expiryJobs.ScheduleAsync(c,tx,orderId,issuedMs+durationDays*86400000L+MarketExpiry.GraceMs,token);
    }

    private async Task CancelExpiryAsync(NpgsqlConnection c,NpgsqlTransaction tx,long orderId,CancellationToken token)
    {
        await expiryJobs.CancelAsync(c,tx,orderId,token);
    }

    public async Task<(long IssuedMs,long ExpiresMs,int State)?> ExpiryStateAsync(long orderId,CancellationToken token = default)
    {
        await using var command=source.CreateCommand($"SELECT issued_ms,issued_ms+duration_days::bigint*86400000,state FROM {Schema}.orders WHERE id=$1");
        command.Parameters.Add(new NpgsqlParameter { Value=orderId });
        await using var r=await command.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) return null;
        return (r.GetInt64(0),r.GetInt64(1),Convert.ToInt32(r.GetValue(2)));
    }

    public async Task<MarketReceipt?> ExpireOrderAsync(long orderId,CancellationToken token = default)
    {
        if (await ExpiryStateAsync(orderId,token) is not { State: 0 } state) return null;
        try { return await CloseAsync(0,orderId,ExpiryKey(orderId,state.IssuedMs),CloseCause.Expired,token); }
        catch (MarketError error) when (error.Code is "MARKET_ORDER_NOT_FOUND" or "MARKET_ORDER_NOT_ACTIVE" or "MARKET_ORDER_NOT_EXPIRED") { return null; }
    }

    /// <summary>Resting orders whose expiry jobs must be restored after restart.</summary>
    public async Task<IReadOnlyList<(long OrderId,long ExpiresMs)>> OpenRestingExpiriesAsync(CancellationToken token = default)
    {
        var result=new List<(long OrderId,long ExpiresMs)>();
        await using var command=source.CreateCommand($"SELECT id,issued_ms+duration_days::bigint*86400000 FROM {Schema}.orders WHERE NOT is_npc AND state=0 AND duration_days>0 ORDER BY id");
        await using var r=await command.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add((r.GetInt64(0),r.GetInt64(1)));
        return result;
    }


    private async Task<long[]> NoticeRecipientsAsync(NpgsqlConnection c,NpgsqlTransaction tx,long walletOwnerId,long orderActor,long stationId,long[] acting,CancellationToken token)
    {
        var ids=new List<long> { orderActor };
        ids.AddRange(acting);
        if (walletOwnerId != orderActor)
            ids.AddRange(await corporations.MarketRightsHoldersAsync(c,tx,walletOwnerId,stationId,token));
        return [.. ids.Where(id => id > 0).Distinct()];
    }

    /// <summary>Over-cap refunds remain in escrow for retry when space is available.</summary>
    public async Task<IReadOnlyList<MarketReceipt>> ExpireDueAsync(CancellationToken token = default)
    {
        var ids=new List<(long Id,long Issued)>();
        await using (var command=source.CreateCommand($"SELECT id,issued_ms FROM {Schema}.orders WHERE NOT is_npc AND state=0 AND issued_ms+duration_days::bigint*86400000+{MarketExpiry.GraceMs} <= $1 ORDER BY id"))
        {
            command.Parameters.Add(new NpgsqlParameter { Value=now() });
            await using var r=await command.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) ids.Add((r.GetInt64(0),r.GetInt64(1)));
        }
        var receipts=new List<MarketReceipt>();
        foreach (var (id,issued) in ids)
        {
            try { if (await CloseAsync(0,id,ExpiryKey(id,issued),CloseCause.Expired,token) is { } closed) receipts.Add(closed); }
            catch (MoneyLimitException) { } // The intact escrow remains the durable pending refund.
            catch (MarketError error) when (error.Code is "MARKET_ORDER_NOT_ACTIVE" or "MARKET_ORDER_NOT_EXPIRED") { }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // One order that cannot be closed must not hold back the others; the next sweep tries it again.
                OnProblem?.Invoke($"order {id} did not expire: {error.GetType().Name}: {error.Message}");
            }
        }
        return receipts;
    }
}
