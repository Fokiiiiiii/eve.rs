using System.Text.RegularExpressions;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Events;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Persistence;

/// <summary>Creates a personal or corporation contract and stages its offered items and ISK atomically.</summary>
public sealed partial class PersistenceContractWriteModel(
    NpgsqlDataSource source,
    PgItemStore items,
    WalletTransactions wallets,
    Func<long> nowUnixMs,
    string schema = PersistenceContractReadModel.DefaultSchema,
    ContractExpiryJobs? expiryJobs = null,
    EventBus? events = null,
    Eve.Corporations.CorporationOfficeStore? offices = null,
    string sdeSchema = Eve.Sde.SdeReader.DefaultSchema,
    Eve.Services.Inventory.CorporationHangarAccess? hangarAccess = null,
    Eve.Characters.PgCharacterStore? characters = null) : IContractWriteModel
{
    internal Func<int, bool>? IsAcademyType { get; set; }

    // inventoryrestrictions/common/checks.py:18-31. List 992 is covered by 142 (hulls)
    // and 337/36 (equipment). Check the locked items as well as the requested types.
    internal static void CheckAcademyItems(IEnumerable<int> types, Func<int, bool> isAcademyType)
    {
        var blocked = types.Where(isAcademyType).Distinct().Order().ToArray();
        if (blocked.Length > 0)
            throw new ContractUserErrorException("CannotTradeNonTradable",
                ("itemList", Py.Tuple(new PyInt(29), new PyList([.. blocked.Select(id => (PyValue)new PyInt(id))]))));
    }

    private const long EscrowOwnerId = 1;
    private const long EscrowLocationBase = Eve.Inventory.ItemCustody.ContractEscrowBase;
    private const int ContractBrokerFeeRef = 72;
    private const int ContractBrokerFeeCorporationRef = 80;
    private const int ContractSalesTaxRef = 73;
    private const int ContractDepositRef = 74;
    private const int ContractDepositCorporationRef = 81;
    private const int ContractAuctionBidRef = 63;
    private const int ContractAuctionBidRefundRef = 64;
    private const int ContractAuctionBidCorporationRef = 77;
    private const int ContractCollateralRef = 65;
    private const int ContractCollateralCorporationRef = 78;
    internal const int ContractRewardRefundRef = 66;
    private const int ContractRewardRef = 68;
    private const int ContractCollateralRefundRef = 69;
    internal const int ContractCollateralPayoutRef = 70;
    private const int ContractPriceRef = 71;
    private const int ContractPriceCorporationRef = 79;
    private const int ContractDepositRefundRef = 82;
    private const int ContractRewardAddedRef = 83;
    private const int ContractRewardAddedCorporationRef = 84;
    private readonly string _sdeSchema = Regex.IsMatch(sdeSchema, "^[a-z_][a-z0-9_]{0,62}$")
        ? sdeSchema : throw new ArgumentException("not a usable schema name", nameof(sdeSchema));
    private readonly string _schema = Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$")
        ? schema
        : throw new ArgumentException("not a usable schema name", nameof(schema));

    public ValueTask<CreatedContract> CreateItemExchangeAsync(
        CreateItemExchangeRequest request,
        CancellationToken cancellationToken) => CreateContractAsync(request, cancellationToken);

    public async ValueTask<CreatedContract> CreateContractAsync(
        CreateItemExchangeRequest request,
        CancellationToken cancellationToken) =>
        (await CreateContractsAsync(request, fittedShips: false, cancellationToken))[0];

    public ValueTask<IReadOnlyList<CreatedContract>> CreateFittedShipContractsAsync(
        CreateItemExchangeRequest request,
        CancellationToken cancellationToken) =>
        CreateContractsAsync(request, fittedShips: true, cancellationToken);

    private async ValueTask<IReadOnlyList<CreatedContract>> CreateContractsAsync(
        CreateItemExchangeRequest request, bool fittedShips, CancellationToken cancellationToken)
    {
        ContractCreationRules.ValidateItemExchangeTerms(request);
        if (fittedShips && (request.ContractType != 1 || request.Items.Count == 0 || request.Reward != 0 ||
            request.RequestedItems is { Count: > 0 } || request.Items.Any(item => item.Quantity != 1)))
            throw new ArgumentException("Invalid fitted ship contract terms.", nameof(request));
        var ownerId = request.IsCorporationIssued ? request.IssuerCorporationId : request.IssuerCharacterId;
        var nowMs = nowUnixMs();
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        var expiry = checked(nowFileTime + (long)request.ExpiryMinutes * TimeSpan.TicksPerMinute);

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // serialises creations for one issuer so the outstanding count cannot race past the limit
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue($"contract-limit:{(request.IsCorporationIssued ? "corporation" : "character")}:{ownerId}");
            await lockCommand.ExecuteScalarAsync(cancellationToken);
        }
        var internalAssignment = request.InternalAssignment ||
            request.AssigneeId > 0 && request.AssigneeId == request.IssuerCorporationId;
        var counts = await PersistenceContractReadModel.CountOutstandingAsync(connection, transaction, _schema,
            ownerId, request.IsCorporationIssued, nowFileTime, cancellationToken);
        var count = fittedShips ? request.Items.Count : 1;
        if (request.OutstandingLimit - (internalAssignment ? counts.Total : counts.External) < count)
            throw new ContractUserErrorException("ConTooManyContractsMax", ("max", new PyInt(request.OutstandingLimit)));

        var results = new List<CreatedContract>(count);
        var settlements = new List<WalletSettlement?>(count * 4);
        for (var index = 0; index < count; index++)
        {
            var contract = fittedShips ? request with { Items = [request.Items[index]] } : request;
            results.Add(await StageContractAsync(connection, transaction, contract, fittedShips, ownerId, internalAssignment,
                nowMs, nowFileTime, expiry, settlements, cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
        wallets.AnnounceSettlements([.. settlements]);
        events?.Wake();
        return results;
    }

    private async Task<CreatedContract> StageContractAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CreateItemExchangeRequest request, bool fittedShip,
        long ownerId, bool internalAssignment, long nowMs, long nowFileTime, long expiry,
        List<WalletSettlement?> settlements, CancellationToken cancellationToken)
    {
        long contractId;
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO {_schema}.contract_records
                (issuer_id, issuer_corporation_id, is_corporation_issued, acceptor_id, assignee_id,
                 contract_type, status, start_station_id, end_station_id, date_accepted_filetime,
                 date_expired_filetime, num_days, reward_escrow, reward_isk, created_at_filetime,
                 availability, price_isk, collateral_isk, creation_fee_isk, deposit_isk, sales_tax_isk,
                 title, description, issuer_wallet_account_key, issuer_item_flag, auction_accounting_level,
                 manifest_recorded, internal_assignment)
            VALUES ($1, $2, $3, 0, $4, $16, 0, $5, $17, 0, $6, $18, $7, $7, $8,
                    $9, $10, $19, $11, $12, $13, $14, $15, $20, $21, $22, true, $23)
            RETURNING contract_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(request.IssuerCharacterId);
            command.Parameters.AddWithValue(request.IssuerCorporationId);
            command.Parameters.AddWithValue(request.IsCorporationIssued);
            command.Parameters.AddWithValue(request.AssigneeId);
            command.Parameters.AddWithValue(request.StartStationId);
            command.Parameters.AddWithValue(expiry);
            command.Parameters.AddWithValue(request.Reward);
            command.Parameters.AddWithValue(nowFileTime);
            command.Parameters.AddWithValue((short)request.Availability);
            command.Parameters.AddWithValue(request.Price);
            command.Parameters.AddWithValue(request.BrokerFee);
            command.Parameters.AddWithValue(request.Deposit);
            command.Parameters.AddWithValue(request.SalesTax);
            command.Parameters.AddWithValue(request.Title);
            command.Parameters.AddWithValue(request.Description);
            command.Parameters.AddWithValue(request.ContractType);
            command.Parameters.AddWithValue(request.EndStationId);
            command.Parameters.AddWithValue(request.NumDays);
            command.Parameters.AddWithValue(request.Collateral);
            command.Parameters.AddWithValue(request.WalletAccountKey);
            command.Parameters.AddWithValue(request.StartStationDivision);
            command.Parameters.AddWithValue((short)request.AuctionAccountingLevel);
            command.Parameters.AddWithValue(internalAssignment);
            contractId = (long)(await command.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("contract insert returned no id"));
        }

        var escrowLocationId = checked(EscrowLocationBase + contractId);
        var division = request.StartStationDivision;
        var escrowItemIds = new List<long>(request.Items.Count);
        var courierItems = request.ContractType == 3 ? new List<Item>(request.Items.Count) : null;
        var office = request.IsCorporationIssued && offices is not null
            ? await offices.GetAsync(connection, transaction, ownerId, request.StartStationId, forUpdate: true, cancellationToken: cancellationToken)
            : null;
        bool? canTakeOfficeItems = null;
        if (characters is not null)
        {
            await Eve.Ships.CharacterShips.LockAsync(connection, transaction, request.IssuerCharacterId, cancellationToken);
            if ((await characters.LockAndGetAsync(connection, transaction, request.IssuerCharacterId, cancellationToken))?.ShipId is { } activeShipId
                && request.Items.Any(item => item.ItemId == activeShipId))
                throw new ContractUserErrorException("ConCannotTradeCurrentShip");
        }
        var locked = await items.LockManyAsync(connection, transaction, request.Items.Select(item => item.ItemId), cancellationToken);
        if (IsAcademyType is { } restricted)
            CheckAcademyItems(locked.Values.Where(item => item.OwnerId == ownerId).Select(item => item.TypeId)
                .Concat(request.RequestedItems?.Select(item => item.TypeId) ?? []), restricted);
        foreach (var offered in request.Items.OrderBy(item => item.ItemId))
        {
            var item = locked.GetValueOrDefault(offered.ItemId);
            if (item is null || item.OwnerId != ownerId || item.Flag != division)
                throw new ContractUserErrorException("ConNotInStation");

            var heldAtStart = item.LocationId == request.StartStationId ||
                request.IsCorporationIssued && office?.HoldsLocation(item.LocationId) == true;
            if (!heldAtStart || offered.Quantity > (item.Singleton ? 1 : item.Quantity) ||
                offered.Quantity <= 0 || item.Singleton && offered.Quantity != 1)
                throw new ContractUserErrorException("ConNotInStation");

            if (request.IsCorporationIssued || item.LocationId != request.StartStationId || division == ItemFlags.CorpDeliveries)
            {
                canTakeOfficeItems ??= hangarAccess is not null && await hangarAccess(request.IssuerCharacterId,
                    ownerId, request.StartStationId, division, Eve.Services.Inventory.CorporationHangarOperation.Take, cancellationToken);
                if (canTakeOfficeItems != true)
                    throw new ContractUserErrorException("CustomInfo",
                        ("info", new Eve.Marshal.PyStr("Contract creation requires take access to the item's corporation hangar division.")));
            }

            if (fittedShip && (!item.Singleton || !await IsShipTypeAsync(connection, transaction, item.TypeId, cancellationToken)))
                throw new ContractUserErrorException("ConMultiContractNotShip");

            Item moved;
            if (item.Singleton)
            {
                await items.MoveToOwnerAsync(connection, transaction, item.Id, EscrowOwnerId, escrowLocationId, 0, cancellationToken);
                moved = item with { OwnerId = EscrowOwnerId, LocationId = escrowLocationId, Flag = 0 };
            }
            else
                moved = await items.MoveStackAsync(connection, transaction, item, offered.Quantity,
                    EscrowOwnerId, escrowLocationId, 0, cancellationToken);
            var changed = moved.Id == item.Id ? moved : item with { Quantity = item.Quantity - offered.Quantity };
            await PublishItemChangeAsync(connection, transaction, contractId, ownerId, changed, item, cancellationToken,
                request.IsCorporationIssued);
            escrowItemIds.Add(moved.Id);
            courierItems?.Add(moved);
            if (request.ContractType is 1 or 2 or 3 && moved.Singleton)
                await ContractContents.StageAsync(items, _schema, connection, transaction, contractId, moved.Id, ownerId, EscrowOwnerId, cancellationToken, IsAcademyType);
            await using var itemCommand = new NpgsqlCommand($"""
                INSERT INTO {_schema}.contract_items (contract_id, item_id, type_id, quantity, in_crate, is_package)
                VALUES ($1, $2, $3, $4, true, $5)
                """, connection, transaction);
            itemCommand.Parameters.AddWithValue(contractId);
            itemCommand.Parameters.AddWithValue(moved.Id);
            itemCommand.Parameters.AddWithValue(moved.TypeId);
            itemCommand.Parameters.AddWithValue(moved.Singleton ? 1L : moved.Quantity);
            itemCommand.Parameters.AddWithValue(request.ContractType == 3);
            await itemCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (request.RequestedItems is { Count: > 0 } requested)
        {
            await using var requestCommand = new NpgsqlCommand($"""
                INSERT INTO {_schema}.contract_requested_items (contract_id, type_id, quantity)
                SELECT $1, type_id, quantity FROM unnest($2, $3) WITH ORDINALITY AS wanted(type_id, quantity, ordinal)
                ORDER BY ordinal
                """, connection, transaction);
            requestCommand.Parameters.AddWithValue(contractId);
            requestCommand.Parameters.AddWithValue(requested.Select(item => item.TypeId).ToArray());
            requestCommand.Parameters.AddWithValue(requested.Select(item => item.Quantity).ToArray());
            await requestCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (courierItems is not null)
        {
            var centiVolume = await CourierCentiVolumeAsync(connection, transaction, courierItems, cancellationToken)
                ?? throw new InvalidOperationException("Courier manifest has no valid inventory volume.");
            var wrapItemId = await items.CreateAsync(connection, transaction,
                new NewItem(ItemVolumes.PlasticWrapTypeId, EscrowOwnerId, escrowLocationId, 0, Quantity: -centiVolume, Singleton: true), cancellationToken);
            await using var wrapCommand = new NpgsqlCommand($"UPDATE {_schema}.contract_records SET plastic_wrap_item_id = $2, courier_volume = $3 WHERE contract_id = $1", connection, transaction);
            wrapCommand.Parameters.AddWithValue(contractId);
            wrapCommand.Parameters.AddWithValue(wrapItemId);
            wrapCommand.Parameters.AddWithValue(centiVolume / 100m);
            await wrapCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var wallet = new WalletAccount(ownerId, request.WalletAccountKey);
        var operationPrefix = $"contract:{contractId}:create";
        var rewardSettlement = await DebitAsync(wallet, request.Reward,
            request.IsCorporationIssued ? ContractRewardAddedCorporationRef : ContractRewardAddedRef,
            "Contract creation", $"{operationPrefix}:reward", contractId, nowMs, transaction, connection, cancellationToken);
        var brokerFeeSettlement = await DebitAsync(wallet, request.BrokerFee,
            request.IsCorporationIssued ? ContractBrokerFeeCorporationRef : ContractBrokerFeeRef,
            "Contract broker's fee", $"{operationPrefix}:broker", contractId, nowMs, transaction, connection, cancellationToken);
        var salesTaxSettlement = await DebitAsync(wallet, request.SalesTax, ContractSalesTaxRef,
            "Contract sales tax", $"{operationPrefix}:tax", contractId, nowMs, transaction, connection, cancellationToken);
        var depositSettlement = await DebitAsync(wallet, request.Deposit,
            request.IsCorporationIssued ? ContractDepositCorporationRef : ContractDepositRef,
            "Contract deposit", $"{operationPrefix}:deposit", contractId, nowMs, transaction, connection, cancellationToken);
        if (expiryJobs is not null)
            await expiryJobs.ScheduleAsync(connection, transaction, contractId, expiry, cancellationToken);
        await PublishNotificationAsync(connection, transaction, request.IssuerCharacterId, 0, 0,
            "OnContractCreated", contractId, cancellationToken);
        if (request.Availability is 1 or 2 or 3 && request.AssigneeId > 0)
            await PublishNotificationAsync(connection, transaction,
                request.Availability == 1 ? request.AssigneeId : 0,
                request.Availability == 2 ? request.AssigneeId : 0,
                request.Availability == 3 ? request.AssigneeId : 0,
                "OnContractAssigned", contractId, cancellationToken);
        settlements.AddRange([rewardSettlement, brokerFeeSettlement, salesTaxSettlement, depositSettlement]);
        return new CreatedContract(contractId, escrowItemIds);
    }

    private async Task<bool> IsShipTypeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int typeId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT g.doc->>'categoryID' = '6'
            FROM {_sdeSchema}.types t
            JOIN {_sdeSchema}.groups g ON g.key = t.doc->>'groupID'
            WHERE t.key = $1::text
            """, connection, transaction);
        command.Parameters.AddWithValue(typeId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private async Task<long?> CourierCentiVolumeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<Item> manifest, CancellationToken cancellationToken)
    {
        var types = new Dictionary<int, (int Group, double Volume)>();
        await using var command = new NpgsqlCommand($"""
            SELECT key::integer, (doc->>'groupID')::integer, COALESCE(NULLIF(doc->>'volume', '')::double precision, 0)
            FROM {_sdeSchema}.types WHERE key = ANY($1)
            """, connection, transaction);
        command.Parameters.AddWithValue(manifest.Select(item => item.TypeId).Distinct()
            .Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (!reader.IsDBNull(1)) types.Add(reader.GetInt32(0), (reader.GetInt32(1), reader.GetDouble(2)));
        decimal volume = 0;
        foreach (var item in manifest)
        {
            if (!types.TryGetValue(item.TypeId, out var type) || item is { Singleton: true, TypeId: ItemVolumes.PlasticWrapTypeId, Quantity: >= 0 })
                return null;
            volume += (decimal)ItemVolumes.Of(item, type.Group, type.Volume);
        }
        return Math.Max(1L, checked((long)Math.Round(volume * 100, MidpointRounding.AwayFromZero)));
    }

    public async ValueTask<AcceptedContract> AcceptItemExchangeAsync(long contractId, long characterId, long corporationId,
        long allianceId, bool acceptForCorporation, int acceptorWalletKey, CancellationToken cancellationToken)
    {
        if (contractId <= 0 || characterId <= 0 || corporationId <= 0 || allianceId < 0 || acceptorWalletKey is < 1000 or > 1006)
            throw new ArgumentOutOfRangeException(nameof(contractId));
        var acceptorId = acceptForCorporation ? corporationId : characterId;
        var acceptorFlag = acceptForCorporation ? ItemFlags.CorpDeliveries : ItemFlags.Hangar;
        var walletKey = acceptForCorporation ? acceptorWalletKey : 1000;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        short type, status, availability;
        long issuerId, issuerCorporationId, assigneeId, startStationId, endStationId, expired, existingAcceptorId, existingAcceptedAt;
        bool isCorporationIssued;
        int numDays;
        decimal price, reward, deposit;
        int issuerWalletKey, issuerFlag;
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_type, status, availability, issuer_id, issuer_corporation_id, is_corporation_issued,
                   assignee_id, start_station_id, end_station_id, date_expired_filetime, price_isk, reward_escrow,
                   issuer_wallet_account_key, issuer_item_flag, acceptor_id, date_accepted_filetime, num_days, deposit_isk
            FROM {_schema}.contract_records WHERE contract_id = $1 FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new ContractUserErrorException("ConContractNotFound");
            type = reader.GetInt16(0); status = reader.GetInt16(1); availability = reader.GetInt16(2);
            issuerId = reader.GetInt64(3); issuerCorporationId = reader.GetInt64(4); isCorporationIssued = reader.GetBoolean(5);
            assigneeId = reader.GetInt64(6); startStationId = reader.GetInt64(7); endStationId = reader.GetInt64(8);
            expired = reader.GetInt64(9); price = reader.GetDecimal(10); reward = reader.GetDecimal(11);
            issuerWalletKey = reader.GetInt32(12); issuerFlag = reader.GetInt32(13);
            existingAcceptorId = reader.GetInt64(14); existingAcceptedAt = reader.GetInt64(15); numDays = reader.GetInt32(16);
            deposit = reader.GetDecimal(17);
        }
        var nowMs = nowUnixMs();
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        if (type != 1) throw new ContractUserErrorException("ConIllegalType");
        if (status == 4 && existingAcceptorId == acceptorId)
        {
            await transaction.CommitAsync(cancellationToken);
            return new AcceptedContract(contractId, type, status, issuerId, issuerCorporationId, isCorporationIssued,
                existingAcceptorId, startStationId, endStationId, existingAcceptedAt, numDays);
        }
        if (status != 0 || expired < nowFileTime) throw new ContractUserErrorException("ConContractNotOutstanding");
        if (availability != 0 && assigneeId != characterId && assigneeId != corporationId && (allianceId == 0 || assigneeId != allianceId))
            throw new ContractUserErrorException("ConContractNotAvailable");
        if (issuerId == characterId || isCorporationIssued && acceptForCorporation && issuerCorporationId == acceptorId)
            throw new ContractUserErrorException("ConContractSameIssuerAndAcceptor");

        var requested = new List<(int TypeId, long Quantity)>();
        await using (var command = new NpgsqlCommand($"SELECT type_id, quantity FROM {_schema}.contract_requested_items WHERE contract_id = $1 ORDER BY type_id", connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) requested.Add((reader.GetInt32(0), reader.GetInt64(1)));
        }
        if (IsAcademyType is { } restricted)
            CheckAcademyItems(requested.Select(row => row.TypeId), restricted);
        var requestedMoves = new List<(Item Item, long Quantity)>();
        if (requested.Count > 0)
        {
            long? activeShipId = null;
            if (characters is not null)
            {
                await Eve.Ships.CharacterShips.LockAsync(connection, transaction, characterId, cancellationToken);
                activeShipId = (await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken))?.ShipId;
            }
            var candidates = await items.LockInLocationAsync(connection, transaction, startStationId, characterId, ItemFlags.Hangar,
                requested.Select(row => row.TypeId).ToArray(), cancellationToken);
            var remaining = requested.ToDictionary(row => row.TypeId, row => row.Quantity);
            // Packaged goods go first and an empty assembled item before a loaded one: the pilot is not told which one is taken.
            var loaded = new HashSet<long>();
            var blocked = new HashSet<long>();
            var blockedCargo = new List<(int RequestedType, int CargoType)>();
            foreach (var item in candidates.Where(item => item.Singleton && item.Id != activeShipId))
            {
                foreach (var child in await items.TreeAsync(connection, transaction, item.Id, cancellationToken))
                {
                    if (child.Id == item.Id || child.OwnerId != characterId) continue;
                    loaded.Add(item.Id);
                    if (IsAcademyType?.Invoke(child.TypeId) != true) continue;
                    blocked.Add(item.Id);
                    blockedCargo.Add((item.TypeId, child.TypeId));
                }
            }
            foreach (var item in candidates.OrderBy(item => item.Singleton).ThenBy(item => loaded.Contains(item.Id)).ThenBy(item => item.Id))
            {
                if (item.Id == activeShipId || blocked.Contains(item.Id) ||
                    !remaining.TryGetValue(item.TypeId, out var need) || need <= 0) continue;
                var quantity = item.Singleton ? 1 : Math.Min(need, item.Quantity);
                requestedMoves.Add((item, quantity));
                remaining[item.TypeId] = need - quantity;
            }
            var missing = remaining.FirstOrDefault(entry => entry.Value > 0);
            if (missing.Value > 0 && blockedCargo.Count > 0 && IsAcademyType is { } check)
                CheckAcademyItems(blockedCargo.Where(row => row.RequestedType == missing.Key).Select(row => row.CargoType), check);
            if (missing.Value > 0)
                throw new ContractUserErrorException("ConReturnItemsMissingNonSingleton",
                    ("example", Py.Tuple(new PyInt(4), new PyInt(missing.Key))),
                    ("station", new PyLong(startStationId)));
            var issuerOwner = isCorporationIssued ? issuerCorporationId : issuerId;
            foreach (var (item, quantity) in requestedMoves)
            {
                if (item.Singleton || quantity == item.Quantity)
                {
                    if (item.Singleton)
                        await ContractContents.TransferAsync(items, connection, transaction, item.Id, characterId, issuerOwner, cancellationToken, IsAcademyType);
                    await items.MoveToOwnerAsync(connection, transaction, item.Id, issuerOwner, startStationId, issuerFlag, cancellationToken);
                    var delivered = item with { OwnerId = issuerOwner, Flag = issuerFlag };
                    await PublishItemChangeAsync(connection, transaction, contractId, characterId, delivered, item, cancellationToken);
                    await PublishItemChangeAsync(connection, transaction, contractId, issuerOwner, delivered, item, cancellationToken, isCorporationIssued);
                }
                else
                {
                    var delivered = await items.MoveStackAsync(connection, transaction, item, quantity, issuerOwner,
                        startStationId, issuerFlag, cancellationToken);
                    await PublishItemChangeAsync(connection, transaction, contractId, characterId,
                        item with { Quantity = item.Quantity - quantity }, item, cancellationToken);
                    await PublishItemChangeAsync(connection, transaction, contractId, issuerOwner, delivered, null, cancellationToken, isCorporationIssued);
                }
            }
        }

        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        await ContractContents.ReleaseAsync(items, _schema, connection, transaction, contractId, EscrowOwnerId, acceptorId, cancellationToken);
        var offeredItems = new List<(long ItemId, int TypeId, long Quantity)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT item_id, type_id, quantity FROM {_schema}.contract_items WHERE contract_id = $1 ORDER BY item_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                offeredItems.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2)));
        }
        var escrowLocationId = checked(EscrowLocationBase + contractId);
        var locked = await items.LockManyAsync(connection, transaction, offeredItems.Select(row => row.Item1), cancellationToken);
        foreach (var (itemId, typeId, quantity) in offeredItems)
        {
            var offered = locked.GetValueOrDefault(itemId);
            if (offered is null || offered.OwnerId != EscrowOwnerId || offered.LocationId != escrowLocationId ||
                offered.TypeId != typeId || (offered.Singleton ? 1 : offered.Quantity) != quantity)
                throw new ContractUserErrorException("ConContractNotAvailable");
            await items.MoveToOwnerAsync(connection, transaction, itemId, acceptorId, startStationId, acceptorFlag, cancellationToken);
            var delivered = offered with { OwnerId = acceptorId, LocationId = startStationId, Flag = acceptorFlag };
            await PublishItemChangeAsync(connection, transaction, contractId, acceptorId, delivered, offered, cancellationToken, acceptForCorporation);
        }

        var issuerOwnerId = isCorporationIssued ? issuerCorporationId : issuerId;
        var issuerWallet = new WalletAccount(issuerOwnerId, issuerWalletKey);
        var acceptorWallet = new WalletAccount(acceptorId, walletKey);
        JournalEntry? acceptorBalance = null, issuerBalance = null;
        if (price > 0)
        {
            acceptorBalance = (await DebitSettlementAsync(connection, transaction, acceptorWallet, price, issuerOwnerId,
                acceptForCorporation ? ContractPriceCorporationRef : ContractPriceRef,
                "Contract price paid", nowMs, $"contract:{contractId}:accept:price-debit", $"contract:{contractId}",
                cancellationToken, referenceId: contractId)).Entries[0];
            issuerBalance = (await wallets.AdjustAsync(connection, transaction, issuerWallet,
                price, acceptorId, isCorporationIssued ? ContractPriceCorporationRef : ContractPriceRef,
                "Contract price received", nowMs, $"contract:{contractId}:accept:price-credit",
                $"contract:{contractId}", cancellationToken, referenceId: contractId)).Entries[0];
        }
        if (reward > 0)
            acceptorBalance = (await wallets.AdjustAsync(connection, transaction, acceptorWallet, reward, issuerOwnerId, ContractRewardRef,
                "Contract reward received", nowMs, $"contract:{contractId}:accept:reward", $"contract:{contractId}",
                cancellationToken, referenceId: contractId)).Entries[0];
        if (deposit > 0)
            issuerBalance = (await wallets.AdjustAsync(connection, transaction, issuerWallet, deposit, acceptorId,
                ContractDepositRefundRef, "Contract deposit returned", nowMs, $"contract:{contractId}:accept:deposit-return",
                $"contract:{contractId}", cancellationToken, referenceId: contractId)).Entries[0];
        await using (var command = new NpgsqlCommand($"UPDATE {_schema}.contract_items SET in_crate = false WHERE contract_id = $1 AND in_crate", connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var command = new NpgsqlCommand($"""
            UPDATE {_schema}.contract_records SET status = 4, acceptor_id = $2, date_accepted_filetime = $3,
                date_completed_filetime = $3, reward_escrow = 0, acceptor_is_corporation = $4, acceptor_wallet_account_key = $5
            WHERE contract_id = $1 AND status = 0
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId); command.Parameters.AddWithValue(acceptorId); command.Parameters.AddWithValue(nowFileTime);
            command.Parameters.AddWithValue(acceptForCorporation); command.Parameters.AddWithValue(walletKey);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new ContractUserErrorException("ConContractNotAvailable");
        }
        await PublishNotificationAsync(connection, transaction, issuerId, 0, 0,
            "OnContractAccepted", contractId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (acceptorBalance is not null)
            wallets.AnnounceCommitted(new WalletBalanceChange(acceptorBalance.OwnerId, acceptorBalance.AccountKey, acceptorBalance.Balance));
        if (issuerBalance is not null)
            wallets.AnnounceCommitted(new WalletBalanceChange(issuerBalance.OwnerId, issuerBalance.AccountKey, issuerBalance.Balance));
        events?.Wake();
        return new AcceptedContract(contractId, type, 4, issuerId, issuerCorporationId, isCorporationIssued, acceptorId,
            startStationId, endStationId, nowFileTime, 0);
    }

    public async ValueTask<AcceptedContract> AcceptContractAsync(long contractId, long characterId, long corporationId,
        long allianceId, bool acceptForCorporation, int acceptorWalletKey, long currentStationId, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand($"SELECT contract_type FROM {_schema}.contract_records WHERE contract_id = $1");
        command.Parameters.AddWithValue(contractId);
        var type = await command.ExecuteScalarAsync(cancellationToken);
        if (type is null) throw new ContractUserErrorException("ConContractNotFound");
        return (short)type switch
        {
            1 => await AcceptItemExchangeAsync(contractId, characterId, corporationId, allianceId, acceptForCorporation,
                acceptorWalletKey, cancellationToken),
            3 => await AcceptCourierAsync(contractId, characterId, corporationId, allianceId, acceptForCorporation,
                acceptorWalletKey, cancellationToken),
            _ => throw new ContractUserErrorException("ConIllegalType"),
        };
    }

    private async ValueTask<AcceptedContract> AcceptCourierAsync(long contractId, long characterId, long corporationId,
        long allianceId, bool acceptForCorporation, int acceptorWalletKey, CancellationToken cancellationToken)
    {
        if (contractId <= 0 || characterId <= 0 || corporationId <= 0 || allianceId < 0 || acceptorWalletKey is < 1000 or > 1006)
            throw new ArgumentOutOfRangeException(nameof(contractId));
        var acceptorId = acceptForCorporation ? corporationId : characterId;
        var acceptorFlag = acceptForCorporation ? 62 : 4;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        short type, status, availability;
        long issuerId, issuerCorporationId, assigneeId, startStationId, endStationId, expired, existingAcceptorId, existingAcceptedAt, wrapItemId;
        bool isCorporationIssued, existingAcceptorIsCorporation;
        decimal collateral;
        int issuerWalletKey, numDays, existingAcceptorWalletKey;
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_type, status, availability, issuer_id, issuer_corporation_id, is_corporation_issued,
                   assignee_id, start_station_id, end_station_id, date_expired_filetime, collateral_isk,
                   issuer_wallet_account_key, acceptor_id, date_accepted_filetime, plastic_wrap_item_id, acceptor_is_corporation,
                   acceptor_wallet_account_key, num_days
            FROM {_schema}.contract_records WHERE contract_id = $1 FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new ContractUserErrorException("ConContractNotFound");
            type = reader.GetInt16(0); status = reader.GetInt16(1); availability = reader.GetInt16(2);
            issuerId = reader.GetInt64(3); issuerCorporationId = reader.GetInt64(4); isCorporationIssued = reader.GetBoolean(5);
            assigneeId = reader.GetInt64(6); startStationId = reader.GetInt64(7); endStationId = reader.GetInt64(8);
            expired = reader.GetInt64(9); collateral = reader.GetDecimal(10); issuerWalletKey = reader.GetInt32(11);
            existingAcceptorId = reader.GetInt64(12); existingAcceptedAt = reader.GetInt64(13); wrapItemId = reader.GetInt64(14);
            existingAcceptorIsCorporation = reader.GetBoolean(15); existingAcceptorWalletKey = reader.GetInt32(16); numDays = reader.GetInt32(17);
        }
        var nowMs = nowUnixMs();
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        if (type != 3) throw new ContractUserErrorException("ConIllegalType");
        if (status == 1 && existingAcceptorId == acceptorId && existingAcceptorIsCorporation == acceptForCorporation &&
            existingAcceptorWalletKey == (acceptForCorporation ? acceptorWalletKey : 1000))
        {
            await transaction.CommitAsync(cancellationToken);
            return new AcceptedContract(contractId, type, status, issuerId, issuerCorporationId, isCorporationIssued,
                existingAcceptorId, startStationId, endStationId, existingAcceptedAt, 0);
        }
        if (status != 0 || expired < nowFileTime) throw new ContractUserErrorException("ConContractNotOutstanding");
        if (availability != 0 && assigneeId != characterId && assigneeId != corporationId && (allianceId == 0 || assigneeId != allianceId))
            throw new ContractUserErrorException("ConContractNotAvailable");
        if (issuerId == characterId || isCorporationIssued && acceptForCorporation && issuerCorporationId == acceptorId)
            throw new ContractUserErrorException("ConContractSameIssuerAndAcceptor");
        if (wrapItemId <= 0) throw new ContractUserErrorException("ConContractNotAvailable");
        var wrap = await items.LockAndGetAsync(connection, transaction, wrapItemId, cancellationToken);
        var escrowLocationId = checked(EscrowLocationBase + contractId);
        if (wrap is null || wrap.TypeId != 3468 || wrap.OwnerId != EscrowOwnerId || wrap.LocationId != escrowLocationId || !wrap.Singleton)
            throw new ContractUserErrorException("ConContractNotAvailable");
        await items.MoveToOwnerAsync(connection, transaction, wrapItemId, acceptorId, startStationId, acceptorFlag, cancellationToken);
        await PublishItemChangeAsync(connection, transaction, contractId, acceptorId,
            wrap with { OwnerId = acceptorId, LocationId = startStationId, Flag = acceptorFlag }, wrap, cancellationToken, acceptForCorporation);
        var acceptorWallet = new WalletAccount(acceptorId, acceptForCorporation ? acceptorWalletKey : 1000);
        WalletSettlement? collateralSettlement = null;
        if (collateral > 0)
            collateralSettlement = await DebitSettlementAsync(connection, transaction, acceptorWallet, collateral, isCorporationIssued ? issuerCorporationId : issuerId,
                acceptForCorporation ? ContractCollateralCorporationRef : ContractCollateralRef,
                "Courier contract collateral escrowed", nowMs, $"contract:{contractId}:courier:collateral-debit",
                $"contract:{contractId}", cancellationToken, referenceId: contractId);
        await using (var command = new NpgsqlCommand($"""
            UPDATE {_schema}.contract_records SET status = 1, acceptor_id = $2, date_accepted_filetime = $3,
                acceptor_is_corporation = $4, acceptor_wallet_account_key = $5, collateral_escrow = collateral_isk
            WHERE contract_id = $1 AND status = 0
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId); command.Parameters.AddWithValue(acceptorId);
            command.Parameters.AddWithValue(nowFileTime); command.Parameters.AddWithValue(acceptForCorporation);
            command.Parameters.AddWithValue(acceptForCorporation ? acceptorWalletKey : 1000);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new ContractUserErrorException("ConContractNotAvailable");
        }
        if (expiryJobs is not null)
            await expiryJobs.CancelAsync(connection, transaction, contractId, cancellationToken);
        await PublishNotificationAsync(connection, transaction, issuerId, 0, 0,
            "OnContractAccepted", contractId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        wallets.AnnounceSettlements(collateralSettlement);
        events?.Wake();
        return new AcceptedContract(contractId, type, 1, issuerId, issuerCorporationId, isCorporationIssued,
            acceptorId, startStationId, endStationId, nowFileTime, numDays);
    }

    public async ValueTask BreakPlasticWrapAsync(long wrapId, long characterId, long stationId, CancellationToken cancellationToken)
    {
        long contractId;
        await using (var connection = await source.OpenConnectionAsync(cancellationToken))
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_id FROM {_schema}.contract_records
            WHERE contract_type = 3 AND status = 1 AND plastic_wrap_item_id = $1
              AND acceptor_id = $2 AND NOT acceptor_is_corporation
            """, connection))
        {
            command.Parameters.AddWithValue(wrapId);
            command.Parameters.AddWithValue(characterId);
            if (await command.ExecuteScalarAsync(cancellationToken) is not long id)
                throw new ContractUserErrorException("ConContractNotAvailable");
            contractId = id;
        }
        await CompleteContractAsync(contractId, 7, characterId, 0, 0, stationId, false, cancellationToken, wrapId);
    }

    public ValueTask<bool> CompleteContractAsync(long contractId, int targetStatus, long characterId, long corporationId,
        long allianceId, long currentStationId, bool hasCorpContractManager, CancellationToken cancellationToken) =>
        CompleteContractAsync(contractId, targetStatus, characterId, corporationId, allianceId, currentStationId,
            hasCorpContractManager, cancellationToken, null);

    private async ValueTask<bool> CompleteContractAsync(long contractId, int targetStatus, long characterId, long corporationId,
        long allianceId, long currentStationId, bool hasCorpContractManager, CancellationToken cancellationToken, long? expectedWrapId)
    {
        if (contractId <= 0 || characterId <= 0 || (corporationId <= 0 && expectedWrapId is null) ||
            allianceId < 0 || targetStatus is not (4 or 6 or 7))
            throw new ContractUserErrorException("ConContractNotAvailable");
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (targetStatus == 6)
        {
            long expiredIssuerId, expiredIssuerCorporationId, assigneeId, expired;
            short expiredStatus;
            await using (var command = new NpgsqlCommand($"""
                SELECT status, issuer_id, issuer_corporation_id, assignee_id, date_expired_filetime
                FROM {_schema}.contract_records WHERE contract_id = $1 FOR UPDATE
                """, connection, transaction))
            {
                command.Parameters.AddWithValue(contractId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) throw new ContractUserErrorException("ConContractNotFound");
                expiredStatus = reader.GetInt16(0);
                expiredIssuerId = reader.GetInt64(1);
                expiredIssuerCorporationId = reader.GetInt64(2);
                assigneeId = reader.GetInt64(3);
                expired = reader.GetInt64(4);
            }
            var rejectedAt = Eve.Services.Py.FileTimeFromUnixMs(nowUnixMs());
            var assignedToActor = assigneeId == characterId ||
                hasCorpContractManager && assigneeId == corporationId ||
                hasCorpContractManager && allianceId > 0 && assigneeId == allianceId &&
                    expiredIssuerCorporationId == corporationId;
            if (expiredStatus != 0 || expired < rejectedAt || !assignedToActor)
                throw new ContractUserErrorException("ConContractNotAvailable");
            await using (var command = new NpgsqlCommand($"""
                UPDATE {_schema}.contract_records AS c SET status = 6, date_completed_filetime = $2
                WHERE c.contract_id = $1 AND c.status = 0
                  AND (c.contract_type <> 2 OR NOT EXISTS (
                      SELECT 1 FROM {_schema}.contract_bids AS b
                      WHERE b.contract_id = c.contract_id AND NOT b.is_refunded))
                """, connection, transaction))
            {
                command.Parameters.AddWithValue(contractId);
                command.Parameters.AddWithValue(rejectedAt);
                if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new ContractUserErrorException("ConContractNotAvailable");
            }
            await PublishNotificationAsync(connection, transaction, expiredIssuerId, 0, 0,
                "OnContractRejected", contractId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            events?.Wake();
            return true;
        }
        short type, status;
        long issuerId, issuerCorporationId, acceptorId, startStationId, endStationId, acceptedAt, wrapItemId;
        bool isCorporationIssued, acceptorIsCorporation;
        decimal rewardEscrow, collateralEscrow, deposit;
        int issuerWalletKey, issuerFlag, acceptorWalletKey, numDays;
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_type, status, issuer_id, issuer_corporation_id, is_corporation_issued, acceptor_id,
                   start_station_id, end_station_id, date_accepted_filetime, plastic_wrap_item_id,
                   acceptor_is_corporation, reward_escrow, collateral_escrow, deposit_isk,
                   issuer_wallet_account_key, issuer_item_flag, acceptor_wallet_account_key, num_days
            FROM {_schema}.contract_records WHERE contract_id = $1 FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new ContractUserErrorException("ConContractNotFound");
            type = reader.GetInt16(0); status = reader.GetInt16(1); issuerId = reader.GetInt64(2);
            issuerCorporationId = reader.GetInt64(3); isCorporationIssued = reader.GetBoolean(4); acceptorId = reader.GetInt64(5);
            startStationId = reader.GetInt64(6); endStationId = reader.GetInt64(7); acceptedAt = reader.GetInt64(8);
            wrapItemId = reader.GetInt64(9); acceptorIsCorporation = reader.GetBoolean(10); rewardEscrow = reader.GetDecimal(11);
            collateralEscrow = reader.GetDecimal(12); deposit = reader.GetDecimal(13); issuerWalletKey = reader.GetInt32(14);
            issuerFlag = reader.GetInt32(15); acceptorWalletKey = reader.GetInt32(16); numDays = reader.GetInt32(17);
        }
        var nowMs = nowUnixMs();
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        if (type != 3) throw new ContractUserErrorException("ConIllegalType");
        if (status == targetStatus)
        {
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        if (status != 1 || acceptorId <= 0 || wrapItemId <= 0) throw new ContractUserErrorException("ConContractNotAvailable");
        var actorOwnerId = acceptorIsCorporation ? corporationId : characterId;
        var actorIsAcceptor = actorOwnerId == acceptorId;
        var actorIsIssuer = isCorporationIssued ? corporationId == issuerCorporationId && hasCorpContractManager : characterId == issuerId;
        var deadline = checked(acceptedAt + (long)numDays * TimeSpan.TicksPerDay);
        if (targetStatus == 4 && !actorIsAcceptor) throw new ContractUserErrorException("ConContractNotAvailable");
        if (targetStatus == 7 && !(actorIsAcceptor && (!acceptorIsCorporation || hasCorpContractManager))
            && !(actorIsIssuer && nowFileTime > deadline))
            throw new ContractUserErrorException("ConContractNotAvailable");
        var wrap = await items.LockAndGetAsync(connection, transaction, wrapItemId, cancellationToken);
        if (wrap is not null && (wrap.TypeId != ItemVolumes.PlasticWrapTypeId || wrap.OwnerId != acceptorId))
            throw new ContractUserErrorException("ConContractNotAvailable");
        if (expectedWrapId is { } expected &&
            (wrapItemId != expected || acceptorIsCorporation ||
             wrap is not { Flag: ItemFlags.Hangar, Singleton: true } || wrap.LocationId != currentStationId))
            throw new ContractUserErrorException("ConContractNotAvailable");
        if (targetStatus == 4 && (wrap is null || currentStationId != endStationId || wrap.LocationId != endStationId))
            throw new ContractUserErrorException("ConContractNotAvailable");
        var issuerOwnerId = isCorporationIssued ? issuerCorporationId : issuerId;
        var destinationOwnerId = targetStatus == 4 ? issuerOwnerId : acceptorId;
        var escrowLocation = checked(EscrowLocationBase + contractId);
        var contentIds = new List<long>();
        await using (var command = new NpgsqlCommand($"SELECT item_id FROM {_schema}.contract_items WHERE contract_id = $1 AND in_crate ORDER BY item_id", connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) contentIds.Add(reader.GetInt64(0));
        }
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        foreach (var itemId in contentIds)
        {
            var content = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
            if (wrap is null)
            {
                if (content is { OwnerId: EscrowOwnerId } && content.LocationId == escrowLocation)
                    await ContractContents.DestroyTreeAsync(items, connection, transaction, itemId, cancellationToken);
                continue;
            }
            if (content is null || content.OwnerId != EscrowOwnerId || content.LocationId != escrowLocation)
                throw new ContractUserErrorException("ConContractNotAvailable");
            var destinationLocationId = targetStatus == 4 ? endStationId : wrap.LocationId;
            var destinationFlag = targetStatus == 4 ? issuerFlag : wrap.Flag;
            await items.MoveToOwnerAsync(connection, transaction, itemId, destinationOwnerId, destinationLocationId, destinationFlag, cancellationToken);
            await ContractContents.SettleTreeAsync(items, connection, transaction, itemId, destinationOwnerId, cancellationToken);
            await PublishItemChangeAsync(connection, transaction, contractId, destinationOwnerId,
                content with { OwnerId = destinationOwnerId, LocationId = destinationLocationId, Flag = destinationFlag }, content,
                cancellationToken, targetStatus == 4 ? isCorporationIssued : acceptorIsCorporation);
        }
        var acceptorWallet = new WalletAccount(acceptorId, acceptorIsCorporation ? acceptorWalletKey : 1000);
        var issuerWallet = new WalletAccount(issuerOwnerId, issuerWalletKey);
        var settlements = new List<WalletSettlement>();
        if (targetStatus == 4)
        {
            if (collateralEscrow > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, acceptorWallet, collateralEscrow, issuerOwnerId, ContractCollateralRefundRef,
                    "Courier contract collateral returned", nowMs, $"contract:{contractId}:courier:collateral-return", $"contract:{contractId}", cancellationToken, referenceId: contractId));
            if (rewardEscrow > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, acceptorWallet, rewardEscrow, issuerOwnerId, ContractRewardRef,
                    "Courier contract reward received", nowMs, $"contract:{contractId}:courier:reward", $"contract:{contractId}", cancellationToken, referenceId: contractId));
            if (deposit > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, issuerWallet, deposit, acceptorId, ContractDepositRefundRef,
                    "Courier contract deposit returned", nowMs, $"contract:{contractId}:courier:deposit-return", $"contract:{contractId}", cancellationToken, referenceId: contractId));
        }
        else
        {
            if (collateralEscrow > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, issuerWallet, collateralEscrow, acceptorId, ContractCollateralPayoutRef,
                    "Courier contract collateral paid to issuer", nowMs, $"contract:{contractId}:courier:collateral-forfeit", $"contract:{contractId}", cancellationToken, referenceId: contractId));
            if (rewardEscrow > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, issuerWallet, rewardEscrow, acceptorId, ContractRewardRefundRef,
                    "Courier contract reward returned", nowMs, $"contract:{contractId}:courier:reward-return", $"contract:{contractId}", cancellationToken, referenceId: contractId));
        }
        if (wrap is not null)
        {
            await items.DeleteAsync(connection, transaction, wrapItemId, cancellationToken);
            await PublishItemChangeAsync(connection, transaction, contractId, acceptorId,
                wrap with { OwnerId = 0, LocationId = 0, Flag = 0, Quantity = 0 }, wrap, cancellationToken, acceptorIsCorporation);
        }
        await using (var command = new NpgsqlCommand($"UPDATE {_schema}.contract_items SET in_crate = false WHERE contract_id = $1 AND in_crate", connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var command = new NpgsqlCommand($"""
            UPDATE {_schema}.contract_records SET status = $2, date_completed_filetime = $3,
                reward_escrow = 0, collateral_escrow = 0, plastic_wrap_item_id = 0
            WHERE contract_id = $1 AND status = 1
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId); command.Parameters.AddWithValue((short)targetStatus); command.Parameters.AddWithValue(nowFileTime);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new ContractUserErrorException("ConContractNotAvailable");
        }
        var notifyIssuer = targetStatus == 4 || actorIsAcceptor;
        await PublishNotificationAsync(connection, transaction,
            notifyIssuer ? issuerId : (acceptorIsCorporation ? 0 : acceptorId),
            !notifyIssuer && acceptorIsCorporation ? acceptorId : 0,
            0, targetStatus == 4 ? "OnContractCompleted" : "OnContractFailed", contractId, cancellationToken);
        if (expiryJobs is not null)
            await expiryJobs.CancelAsync(connection, transaction, contractId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        wallets.AnnounceSettlements([.. settlements]);
        events?.Wake();
        return true;
    }

    public async ValueTask<bool> DismissNotificationAsync(long contractId, long characterId, long corporationId,
        bool forCorporation, bool hasCorpContractManager, CancellationToken cancellationToken)
    {
        if (contractId <= 0 || characterId <= 0 || corporationId < 0 ||
            forCorporation && (corporationId <= 0 || !hasCorpContractManager))
            throw new ContractUserErrorException("ConContractNotAvailable");

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO {_schema}.contract_notice_dismissals
                (character_id, corporation_id, contract_id, for_corporation)
            SELECT $2, $3, c.contract_id, $4
            FROM {_schema}.contract_records AS c
            WHERE c.contract_id = $1 AND (
                ($4 AND ((c.is_corporation_issued AND c.issuer_corporation_id = $3) OR c.acceptor_id = $3))
                OR (NOT $4 AND ((NOT c.is_corporation_issued AND c.issuer_id = $2) OR c.acceptor_id = $2))
                OR ({PersistenceContractReadModel.AuctionWinnerStillToClaim} AND c.date_expired_filetime < $5
                    AND EXISTS (SELECT 1 FROM ({PersistenceContractReadModel.WinningBidSql(_schema)}) winner
                        WHERE winner.bidder_is_corporation = $4 AND winner.bidder_id = CASE WHEN $4 THEN $3 ELSE $2 END))
            )
            ON CONFLICT DO NOTHING
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            command.Parameters.AddWithValue(characterId);
            command.Parameters.AddWithValue(corporationId);
            command.Parameters.AddWithValue(forCorporation);
            command.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(nowUnixMs()));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var check = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {_schema}.contract_notice_dismissals
                WHERE character_id = $2 AND corporation_id = $3 AND contract_id = $1 AND for_corporation = $4
            )
            """, connection, transaction);
        check.Parameters.AddWithValue(contractId);
        check.Parameters.AddWithValue(characterId);
        check.Parameters.AddWithValue(corporationId);
        check.Parameters.AddWithValue(forCorporation);
        var dismissed = (bool)(await check.ExecuteScalarAsync(cancellationToken) ?? false);
        await transaction.CommitAsync(cancellationToken);
        return dismissed;
    }

    public async ValueTask<bool> FinishAuctionAsync(long contractId, long characterId, long corporationId,
        bool isIssuer, bool hasCorpContractManager, CancellationToken cancellationToken) =>
        await (expiryJobs ?? throw new InvalidOperationException("contract expiry jobs are not wired"))
            .ClaimAuctionAsync(contractId, nowUnixMs(), characterId, corporationId,
                isIssuer, hasCorpContractManager, cancellationToken);

    public ValueTask<bool> ExpireContractNowAsync(long contractId, CancellationToken cancellationToken) =>
        new((expiryJobs ?? throw new InvalidOperationException("contract expiry jobs are not wired"))
            .ExpireNowAsync(contractId, nowUnixMs(), cancellationToken));

    public async ValueTask<bool> DeleteContractAsync(long contractId, long characterId, long corporationId,
        bool hasCorpContractManager, CancellationToken cancellationToken)
    {
        if (contractId <= 0 || characterId <= 0 || corporationId < 0)
            throw new ArgumentOutOfRangeException(nameof(contractId));
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        short status, contractType;
        long issuerId, issuerCorporationId, startStationId, wrapItemId;
        bool corporationIssued;
        decimal rewardEscrow;
        int issuerWalletKey, issuerItemFlag;
        await using (var command = new NpgsqlCommand($"""
            SELECT status, contract_type, issuer_id, issuer_corporation_id, is_corporation_issued,
                   start_station_id, plastic_wrap_item_id, reward_escrow, issuer_wallet_account_key, issuer_item_flag
            FROM {_schema}.contract_records WHERE contract_id = $1 FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return false;
            status = reader.GetInt16(0); contractType = reader.GetInt16(1); issuerId = reader.GetInt64(2);
            issuerCorporationId = reader.GetInt64(3); corporationIssued = reader.GetBoolean(4);
            startStationId = reader.GetInt64(5); wrapItemId = reader.GetInt64(6); rewardEscrow = reader.GetDecimal(7);
            issuerWalletKey = reader.GetInt32(8); issuerItemFlag = reader.GetInt32(9);
        }
        var issuerOwner = corporationIssued ? issuerCorporationId : issuerId;
        if (corporationIssued ? corporationId != issuerCorporationId || !hasCorpContractManager : characterId != issuerId)
            throw new ContractUserErrorException("ConContractNotOutstanding");
        if (status == 5)
        {
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        if (status is not (0 or 6)) throw new ContractUserErrorException("ConContractNotOutstanding");

        if (contractType == 2)
        {
            await using var command = new NpgsqlCommand($"""
                SELECT EXISTS (SELECT 1 FROM {_schema}.contract_bids WHERE contract_id = $1)
                """, connection, transaction);
            command.Parameters.AddWithValue(contractId);
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
                throw new ContractUserErrorException("ConContractNotOutstanding");
        }
        var nowMs = nowUnixMs();
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        var settlements = new List<WalletSettlement>();

        var offered = new List<long>();
        await using (var command = new NpgsqlCommand($"SELECT item_id FROM {_schema}.contract_items WHERE contract_id = $1 AND in_crate ORDER BY item_id", connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) offered.Add(reader.GetInt64(0));
        }
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        var locked = await items.LockManyAsync(connection, transaction, offered, cancellationToken);
        foreach (var itemId in offered)
        {
            var item = locked.GetValueOrDefault(itemId);
            if (item is null || item.OwnerId != EscrowOwnerId || item.LocationId != checked(EscrowLocationBase + contractId))
                throw new InvalidOperationException("Contract escrow item is missing.");
            await items.MoveToOwnerAsync(connection, transaction, itemId, issuerOwner, startStationId, issuerItemFlag, cancellationToken);
            if (contractType == 3)
                await ContractContents.SettleTreeAsync(items, connection, transaction, itemId, issuerOwner, cancellationToken);
            await PublishItemChangeAsync(connection, transaction, contractId, issuerOwner,
                item with { OwnerId = issuerOwner, LocationId = startStationId, Flag = issuerItemFlag }, item, cancellationToken, corporationIssued);
        }
        if (contractType is 1 or 2 && offered.Count > 0)
            await ContractContents.ReleaseAsync(items, _schema, connection, transaction, contractId, EscrowOwnerId, issuerOwner, cancellationToken);
        if (contractType == 3 && wrapItemId > 0)
            await items.DeleteAsync(connection, transaction, wrapItemId, cancellationToken);
        if (rewardEscrow > 0)
            settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, issuerWalletKey), rewardEscrow,
                0, ContractRewardRefundRef, "Contract reward escrow refunded", nowMs,
                $"contract:{contractId}:delete:reward-refund", $"contract:{contractId}", cancellationToken, referenceId: contractId));
        await using (var command = new NpgsqlCommand($"UPDATE {_schema}.contract_items SET in_crate = false WHERE contract_id = $1 AND in_crate", connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var command = new NpgsqlCommand($"""
            UPDATE {_schema}.contract_records SET status = 5, date_completed_filetime = $2,
                reward_escrow = 0, collateral_escrow = 0, plastic_wrap_item_id = 0
            WHERE contract_id = $1 AND status IN (0, 6)
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId); command.Parameters.AddWithValue(nowFileTime);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new ContractUserErrorException("ConContractNotOutstanding");
        }
        if (expiryJobs is not null)
            await expiryJobs.CancelAsync(connection, transaction, contractId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        wallets.AnnounceSettlements([.. settlements]);
        events?.Wake();
        return true;
    }

    public async ValueTask<bool> PlaceBidAsync(long contractId, long characterId, long corporationId, long allianceId,
        bool bidForCorporation, int bidderWalletKey, decimal amount, CancellationToken cancellationToken)
    {
        if (contractId <= 0 || characterId <= 0 || corporationId <= 0 || allianceId < 0 ||
            bidderWalletKey is < 1000 or > 1006 || amount <= 0 || decimal.Round(amount, 2) != amount || decimal.Truncate(amount) != amount)
            throw new ArgumentOutOfRangeException(nameof(amount));
        var bidderId = bidForCorporation ? corporationId : characterId;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        short type, status, availability;
        long issuerId, issuerCorporationId, assigneeId, expired, currentAcceptor;
        bool isCorporationIssued;
        decimal startingPrice, buyoutPrice;
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_type, status, availability, issuer_id, issuer_corporation_id, is_corporation_issued,
                   assignee_id, date_expired_filetime, price_isk, collateral_isk, acceptor_id
            FROM {_schema}.contract_records WHERE contract_id = $1 FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new ContractUserErrorException("ConContractNotFound");
            type = reader.GetInt16(0); status = reader.GetInt16(1); availability = reader.GetInt16(2);
            issuerId = reader.GetInt64(3); issuerCorporationId = reader.GetInt64(4); isCorporationIssued = reader.GetBoolean(5);
            assigneeId = reader.GetInt64(6); expired = reader.GetInt64(7);
            startingPrice = reader.GetDecimal(8); buyoutPrice = reader.GetDecimal(9); currentAcceptor = reader.GetInt64(10);
        }
        var nowMs = nowUnixMs();
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        if (type != 2) throw new ContractUserErrorException("ConIllegalType");
        if (status == 4 && currentAcceptor == bidderId) return true;
        if (status != 0 || expired <= nowFileTime) throw new ContractUserErrorException("ConContractNotOutstanding");
        if (availability != 0 && assigneeId != characterId && assigneeId != corporationId && (allianceId == 0 || assigneeId != allianceId))
            throw new ContractUserErrorException("ConContractNotAvailable");
        if (issuerId == characterId || isCorporationIssued && bidForCorporation && issuerCorporationId == bidderId)
            throw new ContractUserErrorException("ConContractSameIssuerAndAcceptor");

        long previousBidId = 0, previousBidderId = 0;
        decimal previousAmount = 0;
        int previousWalletKey = 1000;
        bool previousForCorporation = false;
        await using (var command = new NpgsqlCommand($"""
            SELECT bid_id, bidder_id, amount, wallet_account_key, bidder_is_corporation
            FROM {_schema}.contract_bids WHERE contract_id = $1 AND NOT is_refunded
            ORDER BY amount DESC, created_at_filetime DESC, bid_id DESC LIMIT 1 FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                previousBidId = reader.GetInt64(0); previousBidderId = reader.GetInt64(1); previousAmount = reader.GetDecimal(2);
                previousWalletKey = reader.GetInt32(3); previousForCorporation = reader.GetBoolean(4);
            }
        }
        var sameBidder = previousBidId > 0 && previousBidderId == bidderId && previousForCorporation == bidForCorporation;
        var sameWallet = sameBidder && (!bidForCorporation || previousWalletKey == bidderWalletKey);
        if (sameWallet && previousAmount == amount)
            return await CommitBidReplayAsync(transaction, cancellationToken);
        var increment = Math.Max(decimal.Truncate(startingPrice * 0.1m), 1000m);
        var nextBid = previousAmount + increment;
        if (buyoutPrice > 0) nextBid = Math.Min(nextBid, buyoutPrice);
        var minimum = Math.Max(startingPrice, nextBid);
        if (amount < minimum || buyoutPrice > 0 && amount > buyoutPrice)
            throw new ContractUserErrorException("ConBidTooLow", ("minimum", new Eve.Marshal.PyLong((long)minimum)));
        var isBuyout = buyoutPrice > 0 && amount == buyoutPrice;
        var issuerOwner = isCorporationIssued ? issuerCorporationId : issuerId;
        var bidderWallet = new WalletAccount(bidderId, bidForCorporation ? bidderWalletKey : 1000);
        var settlements = new List<WalletSettlement>();
        if (previousBidId > 0 && !sameWallet)
        {
            settlements.Add(await wallets.AdjustAsync(connection, transaction,
                new WalletAccount(previousBidderId, previousForCorporation ? previousWalletKey : 1000), previousAmount,
                bidderId, ContractAuctionBidRefundRef, "Contract auction bid refunded", nowMs,
                $"contract:{contractId}:bid:{previousBidId}:refund", $"contract:{contractId}", cancellationToken,
                referenceId: contractId));
        }
        if (previousBidId > 0)
        {
            await using var refund = new NpgsqlCommand($"UPDATE {_schema}.contract_bids SET is_refunded = true WHERE bid_id = $1", connection, transaction);
            refund.Parameters.AddWithValue(previousBidId);
            await refund.ExecuteNonQueryAsync(cancellationToken);
        }
        var debit = sameWallet ? amount - previousAmount : amount;
        settlements.Add(await DebitSettlementAsync(connection, transaction, bidderWallet, debit, issuerOwner,
            bidForCorporation ? ContractAuctionBidCorporationRef : ContractAuctionBidRef,
            "Contract auction bid escrowed", nowMs,
            $"contract:{contractId}:bid:{Guid.NewGuid():N}", $"contract:{contractId}", cancellationToken, referenceId: contractId));
        long bidId;
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO {_schema}.contract_bids (contract_id, bidder_id, amount, created_at_filetime, bidder_is_corporation, wallet_account_key)
            VALUES ($1, $2, $3, $4, $5, $6) RETURNING bid_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId); command.Parameters.AddWithValue(bidderId); command.Parameters.AddWithValue(amount);
            command.Parameters.AddWithValue(nowFileTime); command.Parameters.AddWithValue(bidForCorporation);
            command.Parameters.AddWithValue(bidForCorporation ? bidderWalletKey : 1000);
            bidId = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("contract bid insert returned no id"));
        }
        if (isBuyout)
        {
            // The buyout ends bidding; each side still uses FinishAuction to
            // claim its proceeds or items, as the native auction flow does.
            await using (var closeAuction = new NpgsqlCommand($"UPDATE {_schema}.contract_records SET date_expired_filetime = $2 WHERE contract_id = $1 AND status = 0", connection, transaction))
            {
                closeAuction.Parameters.AddWithValue(contractId);
                closeAuction.Parameters.AddWithValue(nowFileTime - 1);
                if (await closeAuction.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new ContractUserErrorException("ConContractNotAvailable");
            }
            if (expiryJobs is not null)
                await expiryJobs.CancelAsync(connection, transaction, contractId, cancellationToken);
        }
        else
        {
            // EveJS's V24 auction policy leaves 15 minutes after every admitted bid.
            // Preserve a later existing deadline, and update the durable job with the row.
            var responseDeadline = checked(nowFileTime + TimeSpan.FromMinutes(15).Ticks);
            var auctionDeadline = Math.Max(expired, responseDeadline);
            if (auctionDeadline != expired)
            {
                await using var extend = new NpgsqlCommand($"UPDATE {_schema}.contract_records SET date_expired_filetime = $2 WHERE contract_id = $1 AND status = 0", connection, transaction);
                extend.Parameters.AddWithValue(contractId);
                extend.Parameters.AddWithValue(auctionDeadline);
                if (await extend.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new ContractUserErrorException("ConContractNotAvailable");
            }
            if (expiryJobs is not null)
                await expiryJobs.ScheduleAsync(connection, transaction, contractId, auctionDeadline, cancellationToken);
        }
        if (previousBidId > 0 && !sameBidder)
            await PublishNotificationAsync(connection, transaction, previousForCorporation ? 0 : previousBidderId,
                previousForCorporation ? previousBidderId : 0, 0, "OnContractOutbid", contractId, cancellationToken);
        if (isBuyout)
            await PublishNotificationAsync(connection, transaction, isCorporationIssued ? 0 : issuerId,
                isCorporationIssued ? issuerCorporationId : 0, 0, "OnContractBuyout", contractId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        wallets.AnnounceSettlements([.. settlements]);
        events?.Wake();
        return true;
    }

    public async ValueTask<bool> SplitStackAsync(long itemId, long quantity, long characterId, long corporationId,
        long stationId, bool forCorporation, int flag, CancellationToken cancellationToken)
    {
        if (itemId <= 0 || quantity <= 0 || characterId <= 0 || corporationId <= 0 || stationId <= 0)
            throw new ArgumentOutOfRangeException(nameof(itemId));
        if (forCorporation ? !ItemFlags.IsCorporationHangar(flag) : flag != ItemFlags.Hangar)
            throw new ContractUserErrorException("ConContractNotAvailable");
        if (forCorporation && (hangarAccess is null || !await hangarAccess(characterId, corporationId, stationId,
            flag, Eve.Services.Inventory.CorporationHangarOperation.Take, cancellationToken)))
            throw new ContractUserErrorException("ConNotInStation");

        var ownerId = forCorporation ? corporationId : characterId;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var office = forCorporation && offices is not null
            ? await offices.GetAsync(connection, transaction, corporationId, stationId,
                forUpdate: true, cancellationToken: cancellationToken)
            : null;
        var item = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if (item is null || item.OwnerId != ownerId || item.Flag != flag)
            throw new ContractUserErrorException("ConContractNotFound");
        if (item.LocationId != stationId &&
            (!forCorporation || office?.HoldsLocation(item.LocationId) != true))
            throw new ContractUserErrorException("ConNotInStation");
        if (item.Singleton || item.Quantity < quantity)
            throw new ContractUserErrorException("ConContractNotAvailable");
        try
        {
            var destination = forCorporation ? office?.HangarLocationId ?? stationId : stationId;
            var created = await items.MoveStackAsync(connection, transaction, item, quantity, ownerId, destination, flag, cancellationToken);
            if (events is not null && created.Id != item.Id)
            {
                var changes = new Eve.Ships.ItemChanged[]
                {
                    new(item with { Quantity = item.Quantity - quantity }, item.LocationId, item.Flag, item.Quantity),
                    new(created, 0, created.Flag, 0, item.OwnerId),
                };
                await events.PublishAsync(connection, transaction, ContractNotifications.SplitTopic,
                    new ContractNotifications.SplitPayload(characterId, changes), $"contract-split:{created.Id}", cancellationToken);
            }
        }
        catch (InvalidOperationException error) when (error.Message is "ITEM_CHANGED" or "ITEM_LOCKED")
        {
            throw new ContractUserErrorException("ConContractNotAvailable");
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async ValueTask<bool> CommitBidReplayAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private Task<long> PublishNotificationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long corporationId, long allianceId, string name, long contractId, CancellationToken cancellationToken) =>
        events is null ? Task.FromResult(0L) : events.PublishAsync(connection, transaction, ContractNotifications.Topic,
            new ContractNotifications.Payload(name, contractId, characterId, corporationId, allianceId),
            $"contract:{contractId}:{name}:{characterId}:{corporationId}:{allianceId}", cancellationToken);

    private Task<long> PublishItemChangeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long contractId, long characterId, Item after, Item? before, CancellationToken cancellationToken, bool forCorporation = false) =>
        events is null ? Task.FromResult(0L) : events.PublishAsync(connection, transaction, ContractNotifications.Topic,
            new ContractNotifications.Payload("OnItemChange", contractId, forCorporation ? 0 : characterId, forCorporation ? characterId : 0, 0,
                new ContractNotifications.ItemChange(after.Id, after.TypeId, after.OwnerId, after.LocationId, after.Flag,
                    after.QuantityForClient(), before?.OwnerId ?? 0, before?.LocationId ?? 0,
                    before?.Flag ?? 0, before?.QuantityForClient() ?? 0)),
            $"contract:{contractId}:OnItemChange:{characterId}:{after.Id}", cancellationToken);

    private async Task<WalletSettlement?> DebitAsync(WalletAccount wallet, decimal amount, int refType, string reason, string operationKey,
        long contractId, long nowMs, NpgsqlTransaction transaction, NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        if (amount <= 0) return null;
        return await wallets.AdjustAsync(connection, transaction, wallet, -amount, 0, refType,
            reason, nowMs, operationKey, $"contract:{contractId}", cancellationToken,
            referenceId: contractId);
    }

    private async Task<WalletSettlement> DebitSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        WalletAccount wallet, decimal amount, long counterparty, int refType, string reason, long nowMs,
        string operationKey, string correlationKey, CancellationToken cancellationToken, long referenceId)
    {
        try
        {
            return await wallets.AdjustAsync(connection, transaction, wallet, -amount, counterparty, refType,
                reason, nowMs, operationKey, correlationKey, cancellationToken, referenceId: referenceId);
        }
        catch (InsufficientFundsException)
        {
            var required = amount.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            throw new ContractUserErrorException("CustomInfo", ("info", new Eve.Marshal.PyStr(
                $"{reason} requires {required} ISK, but the wallet does not have enough funds.")));
        }
    }

}
