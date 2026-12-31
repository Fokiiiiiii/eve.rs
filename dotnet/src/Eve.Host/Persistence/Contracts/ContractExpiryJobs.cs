using System.Text.RegularExpressions;
using Eve.Inventory;
using Eve.Scheduler;
using Eve.Events;
using Eve.Wallet;
using Eve.Services.Core;
using Npgsql;

namespace Eve.Host.Persistence;

/// <summary>Settles outstanding contracts at their persisted expiry time.</summary>
public sealed class ContractExpiryJobs(
    NpgsqlDataSource source,
    PgItemStore items,
    WalletTransactions wallets,
    DurableScheduler scheduler,
    string schema = PersistenceContractReadModel.DefaultSchema,
    EventBus? events = null)
{
    public const string JobKind = "contracts.expire";
    private const long EscrowOwnerId = 1;
    private const long EscrowLocationBase = Eve.Inventory.ItemCustody.ContractEscrowBase;
    private const long FileTimeUnixEpoch = 116_444_736_000_000_000;
    private const long TicksPerMillisecond = 10_000;
    private const int ContractAuctionSoldRef = 67;
    private const int ContractSalesTaxRef = 73;
    private const int ContractDepositSalesTaxRef = 75;
    private const int ContractDepositRefundRef = 82;
    private readonly string _schema = Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$")
        ? schema
        : throw new ArgumentException("not a usable schema name", nameof(schema));

    private sealed record Payload(long ContractId);
    private sealed record ExpiredContract(
        long ContractId, short Type, long IssuerId, long IssuerCorporationId, bool CorporationIssued,
        long StartStationId, long ExpiredFileTime, decimal RewardEscrow, decimal Deposit,
        int IssuerWalletKey, int IssuerItemFlag, long WrapItemId, short Status, long AcceptedAtFileTime,
        int NumDays, long AcceptorId, bool AcceptorIsCorporation, decimal CollateralEscrow);

    public void Register() => scheduler.Register(JobKind, async (job, token) =>
    {
        var settlements = new List<WalletSettlement>();
        var settled = await SettleAsync(job.Payload<Payload>()!.ContractId, job.Connection, job.Transaction,
            job.NowMs, job.ScheduleAsync, settlements, token);
        if (settled || settlements.Count > 0)
            job.AfterCommit(_ =>
            {
                wallets.AnnounceSettlements([.. settlements]);
                if (settled) events?.Wake();
                return Task.CompletedTask;
            });
    });

    public static long ToUnixMs(long fileTime) => checked((fileTime - FileTimeUnixEpoch) / TicksPerMillisecond);

    public async Task ScheduleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long contractId, long expiredFileTime, CancellationToken cancellationToken)
    {
        await scheduler.ScheduleAsync(connection, transaction, new JobSpec(JobKind, ToUnixMs(expiredFileTime))
        {
            Key = contractId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Payload = new Payload(contractId),
        }, cancellationToken);
    }

    public Task<bool> CancelAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long contractId, CancellationToken cancellationToken) =>
        scheduler.CancelAsync(connection, transaction,
            JobKind, contractId.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken);

    public async Task<bool> SettleExpiredAsync(long contractId, long nowMs, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var settlements = new List<WalletSettlement>();
        var settled = await SettleAsync(contractId, connection, transaction, nowMs, null, settlements, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        wallets.AnnounceSettlements([.. settlements]);
        if (settled) events?.Wake();
        return settled;
    }

    public async Task<bool> ExpireNowAsync(long contractId, long nowMs, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var settlements = new List<WalletSettlement>();
        var settled = await SettleAsync(contractId, connection, transaction, nowMs, null, settlements, cancellationToken, force: true);
        if (settled) await CancelAsync(connection, transaction, contractId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        wallets.AnnounceSettlements([.. settlements]);
        if (settled) events?.Wake();
        return settled;
    }

    private Task<WalletSettlement> RefundAuctionRewardAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long contractId, long owner, int walletKey, decimal reward, long nowMs, CancellationToken cancellationToken) =>
        wallets.AdjustAsync(connection, transaction, new WalletAccount(owner, walletKey), reward, 0,
            PersistenceContractWriteModel.ContractRewardRefundRef, "Auction contract reward returned", nowMs,
            $"contract:{contractId}:auction:reward-return", $"contract:{contractId}", cancellationToken, referenceId: contractId);

    public async Task RecoverCompletedAuctionRewardsAsync(long nowMs, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            long contractId, owner;
            int walletKey;
            decimal reward;
            await using (var command = new NpgsqlCommand($"""
                SELECT contract_id, CASE WHEN is_corporation_issued THEN issuer_corporation_id ELSE issuer_id END,
                       issuer_wallet_account_key, reward_escrow
                FROM {_schema}.contract_records
                WHERE contract_type = 2 AND status = 4 AND reward_escrow > 0
                ORDER BY contract_id LIMIT 1 FOR UPDATE
                """, connection, transaction))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken)) return;
                contractId = reader.GetInt64(0); owner = reader.GetInt64(1);
                walletKey = reader.GetInt32(2); reward = reader.GetDecimal(3);
            }
            var settlement = await RefundAuctionRewardAsync(connection, transaction, contractId, owner, walletKey, reward, nowMs, cancellationToken);
            await using (var update = new NpgsqlCommand($"UPDATE {_schema}.contract_records SET reward_escrow = 0 WHERE contract_id = $1", connection, transaction))
            {
                update.Parameters.AddWithValue(contractId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            wallets.AnnounceSettlements([settlement]);
        }
    }

    public async Task<bool> ClaimAuctionAsync(long contractId, long nowMs, long characterId, long corporationId,
        bool isIssuer, bool hasCorpContractManager, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        short type, status, availability;
        long issuerId, issuerCorporationId, stationId, expired;
        bool corporationIssued;
        int issuerWalletKey, issuerItemFlag, auctionAccountingLevel;
        decimal deposit, rewardEscrow;
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_type, status, issuer_id, issuer_corporation_id, is_corporation_issued,
                   start_station_id, date_expired_filetime, issuer_wallet_account_key,
                   issuer_item_flag, deposit_isk, availability, auction_accounting_level, reward_escrow
            FROM {_schema}.contract_records WHERE contract_id = $1 FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new ContractUserErrorException("ConContractNotFound");
            type = reader.GetInt16(0); status = reader.GetInt16(1);
            issuerId = reader.GetInt64(2); issuerCorporationId = reader.GetInt64(3);
            corporationIssued = reader.GetBoolean(4); stationId = reader.GetInt64(5);
            expired = reader.GetInt64(6); issuerWalletKey = reader.GetInt32(7);
            issuerItemFlag = reader.GetInt32(8); deposit = reader.GetDecimal(9);
            availability = reader.GetInt16(10); auctionAccountingLevel = reader.GetInt16(11); rewardEscrow = reader.GetDecimal(12);
        }
        if (type != 2)
            throw new ContractUserErrorException("ConIllegalType");
        var ownsIssuer = corporationIssued
            ? corporationId == issuerCorporationId && hasCorpContractManager
            : characterId == issuerId;
        if (isIssuer ? !ownsIssuer : false)
            throw new ContractUserErrorException("ConContractNotAvailable");
        if (expired > Eve.Services.Py.FileTimeFromUnixMs(nowMs))
            throw new ContractUserErrorException("ConContractNotAvailable");
        if (status is not (0 or 2 or 3 or 4))
            throw new ContractUserErrorException("ConContractNotAvailable");

        long bidderId = 0;
        bool bidderIsCorporation = false;
        decimal amount = 0;
        var bidderWalletKey = 1000;
        await using (var command = new NpgsqlCommand($"""
            SELECT bidder_id, bidder_is_corporation, amount, wallet_account_key
            FROM {_schema}.contract_bids
            WHERE contract_id = $1 AND NOT is_refunded
            ORDER BY amount DESC, created_at_filetime DESC, bid_id DESC LIMIT 1
            FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                bidderId = reader.GetInt64(0);
                bidderIsCorporation = reader.GetBoolean(1);
                amount = reader.GetDecimal(2);
                bidderWalletKey = reader.GetInt32(3);
            }
        }
        var ownsWinner = bidderId > 0 && (bidderIsCorporation
            ? corporationId == bidderId && hasCorpContractManager
            : characterId == bidderId);
        decimal settledTax = 0m;
        if (status == 4)
        {
            if (isIssuer ? ownsIssuer : ownsWinner)
            {
                await transaction.CommitAsync(cancellationToken);
                return true;
            }
            throw new ContractUserErrorException("ConContractNotAvailable");
        }
        if (isIssuer ? (status is 2 or 4) : (!ownsWinner || status is 3 or 4))
        {
            await transaction.CommitAsync(cancellationToken);
            if (isIssuer ? status is 2 or 4 : ownsWinner && status is 3 or 4)
                return true;
            throw new ContractUserErrorException("ConContractNotAvailable");
        }

        var issuerOwner = corporationIssued ? issuerCorporationId : issuerId;
        var settlements = new List<WalletSettlement>();
        var nextStatus = (short)(status == 0 ? (isIssuer ? 2 : 3) : 4);
        if (bidderId == 0)
        {
            if (!isIssuer)
                throw new ContractUserErrorException("ConContractNotAvailable");
            var returnedItems = new List<long>();
            await using (var command = new NpgsqlCommand(
                $"SELECT item_id FROM {_schema}.contract_items WHERE contract_id = $1 AND in_crate ORDER BY item_id", connection, transaction))
            {
                command.Parameters.AddWithValue(contractId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) returnedItems.Add(reader.GetInt64(0));
            }
            await ContractContents.ReleaseAsync(items, _schema, connection, transaction, contractId, EscrowOwnerId, issuerOwner, cancellationToken);
            foreach (var itemId in returnedItems)
                await MoveAndNotifyAsync(connection, transaction, contractId, itemId, issuerOwner, stationId, issuerItemFlag, corporationIssued, cancellationToken);
            // Public auction deposits are forfeited when no bidder wins the auction.
            await using var returned = new NpgsqlCommand(
                $"UPDATE {_schema}.contract_items SET in_crate = false WHERE contract_id = $1 AND in_crate", connection, transaction);
            returned.Parameters.AddWithValue(contractId);
            await returned.ExecuteNonQueryAsync(cancellationToken);
            nextStatus = 4;
        }
        else if (isIssuer)
        {
            settledTax = ContractFeesCalculator.Calculate(type, availability, amount, 0m, 1440,
                0, auctionAccountingLevel, 1m).SalesTax;
            settledTax = Math.Min(settledTax, amount + deposit);
            var salesTaxFromSale = Math.Min(amount, settledTax);
            var salesTaxFromDeposit = Math.Max(0m, settledTax - amount);
            settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, issuerWalletKey),
                amount, bidderId, ContractAuctionSoldRef, "Contract auction sale proceeds", nowMs,
                $"contract:{contractId}:auction:seller-proceeds", $"contract:{contractId}", cancellationToken,
                referenceId: contractId));
            if (salesTaxFromSale > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, issuerWalletKey),
                    -salesTaxFromSale, bidderId, ContractSalesTaxRef, "Contract auction sales tax", nowMs,
                    $"contract:{contractId}:auction:sales-tax", $"contract:{contractId}", cancellationToken,
                    referenceId: contractId));
            if (deposit > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, issuerWalletKey),
                    deposit, bidderId, ContractDepositRefundRef, "Contract auction deposit returned", nowMs,
                    $"contract:{contractId}:auction:deposit-return", $"contract:{contractId}", cancellationToken,
                    referenceId: contractId));
            if (salesTaxFromDeposit > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, issuerWalletKey),
                    -salesTaxFromDeposit, bidderId, ContractDepositSalesTaxRef, "Contract auction deposit used for sales tax", nowMs,
                    $"contract:{contractId}:auction:deposit-sales-tax", $"contract:{contractId}", cancellationToken,
                    referenceId: contractId));
        }
        else
        {
            await ContractContents.ReleaseAsync(items, _schema, connection, transaction, contractId, EscrowOwnerId, bidderId, cancellationToken);
            var offeredItems = new List<long>();
            await using (var command = new NpgsqlCommand(
                $"SELECT item_id FROM {_schema}.contract_items WHERE contract_id = $1 AND in_crate ORDER BY item_id", connection, transaction))
            {
                command.Parameters.AddWithValue(contractId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) offeredItems.Add(reader.GetInt64(0));
            }
            foreach (var itemId in offeredItems)
                await MoveAndNotifyAsync(connection, transaction, contractId, itemId, bidderId, stationId,
                    bidderIsCorporation ? 62 : ItemFlags.Hangar, bidderIsCorporation, cancellationToken);
            await using var delivered = new NpgsqlCommand(
                $"UPDATE {_schema}.contract_items SET in_crate = false WHERE contract_id = $1 AND in_crate", connection, transaction);
            delivered.Parameters.AddWithValue(contractId);
            await delivered.ExecuteNonQueryAsync(cancellationToken);
        }

        if (nextStatus == 4 && rewardEscrow > 0)
            settlements.Add(await RefundAuctionRewardAsync(connection, transaction, contractId, issuerOwner, issuerWalletKey, rewardEscrow, nowMs, cancellationToken));

        await using (var update = new NpgsqlCommand($"""
            UPDATE {_schema}.contract_records
            SET status = $2, acceptor_id = $3, acceptor_is_corporation = $4, acceptor_wallet_account_key = $9,
                date_completed_filetime = CASE WHEN $2 = 4 THEN $5 ELSE date_completed_filetime END,
                deposit_isk = CASE WHEN $6 THEN 0 ELSE deposit_isk END,
                sales_tax_isk = CASE WHEN $7 THEN $8 ELSE sales_tax_isk END,
                reward_escrow = CASE WHEN $2 = 4 THEN 0 ELSE reward_escrow END
            WHERE contract_id = $1
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(contractId);
            update.Parameters.AddWithValue(nextStatus);
            update.Parameters.AddWithValue(bidderId);
            update.Parameters.AddWithValue(bidderIsCorporation);
            update.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(nowMs));
            update.Parameters.AddWithValue(isIssuer || bidderId == 0);
            update.Parameters.AddWithValue(bidderId > 0 && isIssuer);
            update.Parameters.AddWithValue(settledTax);
            update.Parameters.AddWithValue(bidderWalletKey);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        if (nextStatus == 4)
        {
            if (events is not null)
            {
                await events.PublishAsync(connection, transaction, ContractNotifications.Topic,
                    new ContractNotifications.Payload("OnContractCompleted", contractId,
                        corporationIssued ? 0 : issuerId, corporationIssued ? issuerCorporationId : 0, 0),
                    $"contract:{contractId}:auction:completed:issuer", cancellationToken);
                if (bidderId > 0)
                    await events.PublishAsync(connection, transaction, ContractNotifications.Topic,
                        new ContractNotifications.Payload("OnContractCompleted", contractId,
                            bidderIsCorporation ? 0 : bidderId, bidderIsCorporation ? bidderId : 0, 0),
                        $"contract:{contractId}:auction:completed:winner", cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
        wallets.AnnounceSettlements([.. settlements]);
        events?.Wake();
        return true;
    }

    private async Task<bool> SettleAsync(long contractId, NpgsqlConnection connection, NpgsqlTransaction transaction,
        long nowMs, Func<JobSpec, CancellationToken, Task<long>>? schedule, List<WalletSettlement> settlements, CancellationToken cancellationToken,
        bool force = false)
    {
        ExpiredContract contract;
        await using (var command = new NpgsqlCommand($"""
            SELECT contract_type, issuer_id, issuer_corporation_id, is_corporation_issued, start_station_id,
                   date_expired_filetime, reward_escrow, deposit_isk, issuer_wallet_account_key,
                   issuer_item_flag, plastic_wrap_item_id, status, date_accepted_filetime, num_days,
                   acceptor_id, acceptor_is_corporation, collateral_escrow
            FROM {_schema}.contract_records
            WHERE contract_id = $1 AND date_completed_filetime = 0
              AND (status = 0 OR ($2 AND contract_type = 3 AND status = 1)) FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            command.Parameters.AddWithValue(force);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return false;
            contract = new ExpiredContract(contractId, reader.GetInt16(0), reader.GetInt64(1), reader.GetInt64(2),
                reader.GetBoolean(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetDecimal(6), reader.GetDecimal(7),
                reader.GetInt32(8), reader.GetInt32(9), reader.GetInt64(10), reader.GetInt16(11), reader.GetInt64(12),
                reader.GetInt32(13), reader.GetInt64(14), reader.GetBoolean(15), reader.GetDecimal(16));
        }

        var nowFileTime = checked(FileTimeUnixEpoch + nowMs * TicksPerMillisecond);
        var acceptedCourier = contract.Status == 1;
        var deadlineFileTime = acceptedCourier
            ? checked(contract.AcceptedAtFileTime + (long)contract.NumDays * TimeSpan.TicksPerDay)
            : contract.ExpiredFileTime;
        if (!force && deadlineFileTime > nowFileTime)
        {
            if (schedule is not null)
                await schedule(new JobSpec(JobKind, ToUnixMs(deadlineFileTime))
                {
                    Key = contractId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Payload = new Payload(contractId),
                }, cancellationToken);
            return false;
        }

        if (contract.Type == 2)
        {
            // Finishing the auction remains a separate claim for each party.
            if (!force)
                return false;
            if (contract.ExpiredFileTime <= nowFileTime)
                return true;

            await using var endAuction = new NpgsqlCommand(
                $"UPDATE {_schema}.contract_records SET date_expired_filetime = $2 WHERE contract_id = $1", connection, transaction);
            endAuction.Parameters.AddWithValue(contractId);
            endAuction.Parameters.AddWithValue(nowFileTime - 1);
            return await endAuction.ExecuteNonQueryAsync(cancellationToken) == 1;
        }

        var issuerOwner = contract.CorporationIssued ? contract.IssuerCorporationId : contract.IssuerId;
        var escrowLocation = checked(EscrowLocationBase + contractId);
        if (acceptedCourier)
        {
            var wrap = await items.LockAndGetAsync(connection, transaction, contract.WrapItemId, cancellationToken);
            if (wrap is null || wrap.TypeId != 3468 || wrap.OwnerId != contract.AcceptorId)
                throw new InvalidOperationException($"Accepted courier {contractId} has no valid package.");
            var courierItems = new List<long>();
            await using (var command = new NpgsqlCommand($"SELECT item_id FROM {_schema}.contract_items WHERE contract_id = $1 AND in_crate ORDER BY item_id", connection, transaction))
            {
                command.Parameters.AddWithValue(contractId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) courierItems.Add(reader.GetInt64(0));
            }
            await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
            var locked = await items.LockManyAsync(connection, transaction, courierItems, cancellationToken);
            foreach (var itemId in courierItems)
            {
                var item = locked.GetValueOrDefault(itemId);
                if (item is null || item.OwnerId != EscrowOwnerId || item.LocationId != escrowLocation)
                    throw new InvalidOperationException($"Accepted courier {contractId} has invalid escrow contents.");
                await items.MoveToOwnerAsync(connection, transaction, itemId, contract.AcceptorId, wrap.LocationId,
                    wrap.Flag, cancellationToken);
                await ContractContents.SettleTreeAsync(items, connection, transaction, itemId, contract.AcceptorId, cancellationToken);
                await PublishItemChangeAsync(connection, transaction, contractId, contract.AcceptorId,
                    item with { OwnerId = contract.AcceptorId, LocationId = wrap.LocationId, Flag = wrap.Flag }, item,
                    contract.AcceptorIsCorporation, cancellationToken);
            }
            if (contract.CollateralEscrow > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, contract.IssuerWalletKey),
                    contract.CollateralEscrow, contract.AcceptorId, PersistenceContractWriteModel.ContractCollateralPayoutRef,
                    "Courier contract collateral paid to issuer", nowMs,
                    $"contract:{contractId}:courier:collateral-forfeit", $"contract:{contractId}", cancellationToken, referenceId: contractId));
            if (contract.RewardEscrow > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, contract.IssuerWalletKey),
                    contract.RewardEscrow, contract.AcceptorId, PersistenceContractWriteModel.ContractRewardRefundRef,
                    "Courier contract reward returned", nowMs,
                    $"contract:{contractId}:courier:reward-return", $"contract:{contractId}", cancellationToken, referenceId: contractId));
            await items.DeleteAsync(connection, transaction, contract.WrapItemId, cancellationToken);
            await PublishItemChangeAsync(connection, transaction, contractId, contract.AcceptorId,
                wrap with { OwnerId = 0, LocationId = 0, Flag = 0, Quantity = 0 }, wrap,
                contract.AcceptorIsCorporation, cancellationToken);
            await using (var completed = new NpgsqlCommand($"""
                UPDATE {_schema}.contract_records SET status = 7, date_completed_filetime = $2,
                    reward_escrow = 0, collateral_escrow = 0, plastic_wrap_item_id = 0
                WHERE contract_id = $1 AND status = 1
                """, connection, transaction))
            {
                completed.Parameters.AddWithValue(contractId);
                completed.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(nowMs));
                if (await completed.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
            }
            await using (var delivered = new NpgsqlCommand($"UPDATE {_schema}.contract_items SET in_crate = false WHERE contract_id = $1 AND in_crate", connection, transaction))
            {
                delivered.Parameters.AddWithValue(contractId);
                await delivered.ExecuteNonQueryAsync(cancellationToken);
            }
            await PublishNotificationAsync(connection, transaction, contract, "OnContractFailed", contractId, cancellationToken);
            if (events is not null)
            {
                var acceptor = contract.AcceptorIsCorporation
                    ? new ContractNotifications.Payload("OnContractFailed", contractId, 0, contract.AcceptorId, 0)
                    : new ContractNotifications.Payload("OnContractFailed", contractId, contract.AcceptorId, 0, 0);
                await events.PublishAsync(connection, transaction, ContractNotifications.Topic, acceptor,
                    $"contract:{contractId}:OnContractFailed:acceptor", cancellationToken);
            }
            return true;
        }
        var winningBid = contract.Type == 2 ? await ReadWinningBidAsync(connection, transaction, contractId, cancellationToken) : null;
        var offeredItems = new List<long>();
        await using (var command = new NpgsqlCommand($"SELECT item_id FROM {_schema}.contract_items WHERE contract_id = $1 AND in_crate ORDER BY item_id", connection, transaction))
        {
            command.Parameters.AddWithValue(contractId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) offeredItems.Add(reader.GetInt64(0));
        }

        if (winningBid is { } bid)
        {
            foreach (var itemId in offeredItems)
                await MoveAndNotifyAsync(connection, transaction, contractId, itemId, bid.BidderId, contract.StartStationId,
                    bid.IsCorporation ? 62 : 4, bid.IsCorporation, cancellationToken);
            settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, contract.IssuerWalletKey),
                bid.Amount, bid.BidderId, ContractAuctionSoldRef, "Contract auction settled at expiry", nowMs,
                $"contract:{contractId}:expiry:auction-payout", $"contract:{contractId}", cancellationToken, referenceId: contractId));
            if (contract.Deposit > 0)
                settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, contract.IssuerWalletKey),
                    contract.Deposit, 0, ContractDepositRefundRef, "Contract deposit returned", nowMs,
                    $"contract:{contractId}:expiry:deposit-return", $"contract:{contractId}", cancellationToken, referenceId: contractId));
            await using var delivered = new NpgsqlCommand($"UPDATE {_schema}.contract_items SET in_crate = false WHERE contract_id = $1 AND in_crate", connection, transaction);
            delivered.Parameters.AddWithValue(contractId);
            await delivered.ExecuteNonQueryAsync(cancellationToken);
            await using var completed = new NpgsqlCommand($"""
                UPDATE {_schema}.contract_records SET status = 4, acceptor_id = $2, date_accepted_filetime = $3,
                    date_completed_filetime = $3, reward_escrow = 0
                WHERE contract_id = $1 AND status = 0
                """, connection, transaction);
            completed.Parameters.AddWithValue(contractId);
            completed.Parameters.AddWithValue(bid.BidderId);
            completed.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(nowMs));
            await completed.ExecuteNonQueryAsync(cancellationToken);
            await PublishNotificationAsync(connection, transaction, contract, "OnContractCompleted", contractId, cancellationToken);
            return true;
        }

        foreach (var itemId in offeredItems)
            await MoveAndNotifyAsync(connection, transaction, contractId, itemId, issuerOwner, contract.StartStationId,
                contract.IssuerItemFlag, contract.CorporationIssued, cancellationToken);
        if (contract.Type == 3)
            foreach (var itemId in offeredItems)
                await ContractContents.SettleTreeAsync(items, connection, transaction, itemId, issuerOwner, cancellationToken);
        if (contract.Type == 1 && offeredItems.Count > 0)
            await ContractContents.ReleaseAsync(items, _schema, connection, transaction, contractId, EscrowOwnerId, issuerOwner, cancellationToken);
        if (contract.WrapItemId > 0)
            await items.DeleteAsync(connection, transaction, contract.WrapItemId, cancellationToken);
        if (contract.RewardEscrow > 0)
            settlements.Add(await wallets.AdjustAsync(connection, transaction, new WalletAccount(issuerOwner, contract.IssuerWalletKey),
                contract.RewardEscrow, 0, PersistenceContractWriteModel.ContractRewardRefundRef,
                "Contract reward returned at expiry", nowMs,
                $"contract:{contractId}:expiry:reward-return", $"contract:{contractId}", cancellationToken, referenceId: contractId));
        await using (var returned = new NpgsqlCommand($"UPDATE {_schema}.contract_items SET in_crate = false WHERE contract_id = $1 AND in_crate", connection, transaction))
        {
            returned.Parameters.AddWithValue(contractId);
            await returned.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var expired = new NpgsqlCommand($"""
            UPDATE {_schema}.contract_records SET date_completed_filetime = $2,
                date_expired_filetime = LEAST(date_expired_filetime, $2 - 1),
                reward_escrow = 0, plastic_wrap_item_id = 0
            WHERE contract_id = $1 AND status = 0
            """, connection, transaction))
        {
            expired.Parameters.AddWithValue(contractId);
            expired.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(nowMs));
            await expired.ExecuteNonQueryAsync(cancellationToken);
        }
        await PublishNotificationAsync(connection, transaction, contract, "OnContractFailed", contractId, cancellationToken);
        return true;
    }

    private async Task MoveAndNotifyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long contractId,
        long itemId, long ownerId, long locationId, int flag, bool corporation, CancellationToken cancellationToken)
    {
        var item = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if (item is null || item.OwnerId != EscrowOwnerId || item.LocationId != checked(EscrowLocationBase + contractId))
            throw new InvalidOperationException("Contract escrow item is missing.");
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        await items.MoveToOwnerAsync(connection, transaction, itemId, ownerId, locationId, flag, cancellationToken);
        await PublishItemChangeAsync(connection, transaction, contractId, ownerId,
            item with { OwnerId = ownerId, LocationId = locationId, Flag = flag }, item, corporation, cancellationToken);
    }

    private Task<long> PublishItemChangeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long contractId,
        long ownerId, Item after, Item before, bool corporation, CancellationToken cancellationToken) =>
        events is null ? Task.FromResult(0L) : events.PublishAsync(connection, transaction, ContractNotifications.Topic,
            new ContractNotifications.Payload("OnItemChange", contractId, corporation ? 0 : ownerId, corporation ? ownerId : 0, 0,
                new ContractNotifications.ItemChange(after.Id, after.TypeId, after.OwnerId, after.LocationId, after.Flag,
                    after.QuantityForClient(), before.OwnerId, before.LocationId, before.Flag,
                    before.QuantityForClient())),
            $"contract:{contractId}:OnItemChange:{ownerId}:{after.Id}", cancellationToken);

    private Task<long> PublishNotificationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ExpiredContract contract, string name, long contractId, CancellationToken cancellationToken) =>
        events is null ? Task.FromResult(0L) : events.PublishAsync(connection, transaction, ContractNotifications.Topic,
            new ContractNotifications.Payload(name, contractId, contract.CorporationIssued ? 0 : contract.IssuerId,
                contract.CorporationIssued ? contract.IssuerCorporationId : 0, 0),
            $"contract:{contractId}:{name}:expiry", cancellationToken);

    private async Task<WinningBid?> ReadWinningBidAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long contractId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT bidder_id, amount, bidder_is_corporation
            FROM {_schema}.contract_bids
            WHERE contract_id = $1 AND NOT is_refunded
            ORDER BY amount DESC, created_at_filetime DESC, bid_id DESC LIMIT 1 FOR UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue(contractId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new WinningBid(reader.GetInt64(0), reader.GetDecimal(1), reader.GetBoolean(2))
            : null;
    }

    private sealed record WinningBid(long BidderId, decimal Amount, bool IsCorporation);
}
