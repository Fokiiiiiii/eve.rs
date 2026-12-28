using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

sealed class PersistenceInsuranceWriteModel(
    NpgsqlDataSource source,
    PgItemStore items,
    PersistenceStore store,
    OwnerFence ownerFence,
    WalletTransactions wallets,
    Eve.Services.Core.IInsuranceReadModel readModel,
    Func<long, long, decimal, bool, long, CancellationToken, Task> notifyInsurancePayout,
    Func<long> nowUnixMs,
    Eve.Corporations.CorporationOfficeStore? offices = null,
    InsuranceContractNotifications? notices = null) : Eve.Services.Core.IInsuranceWriteModel, Eve.Inventory.IShipInsuranceInvalidator
{
    internal const string Table = "insuranceContracts";
    private const string ContractsRow = "contractsByShipID";
    internal static readonly string ContractPrefix = ContractsRow + GameStoreTables.RowKeySeparator;
    private const string LastContractRow = "lastContractID";
    private const string ExpirationMigrationRow = "expirationNoticesScheduled";
    private const string SettlementTable = "insuranceSettlements";
    private const int InsuranceRefType = 19;
    private const long PendInsuranceCorporationId = 1_000_113;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal static string ContractKey(long shipId) => ContractPrefix + Key(shipId);

    private async Task<JsonObject?> ReadObjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, string key, CancellationToken token) =>
        await store.ReadRowAsync(connection, transaction, table, key, token) is { } json
            ? JsonNode.Parse(json)!.AsObject() : null;

    // Older writers stored whole groups. Keep the same precedence as RowCodec.Assemble:
    // an existing individual row wins over the legacy group entry.
    internal async Task MigrateLegacyRowsAsync()
    {
        await store.EnsureTableAsync(Table);
        await store.EnsureTableAsync(SettlementTable);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await LockInsuranceContractsAsync(connection, transaction, CancellationToken.None);
        foreach (var group in new[] { ContractsRow, "settlementsByLossID" })
        {
            var target = group == ContractsRow ? Table : SettlementTable;
            var prefix = group == ContractsRow ? ContractPrefix : "";
            await using var split = new NpgsqlCommand($"""
                INSERT INTO "{store.Schema}"."{target}" (key, doc)
                SELECT $1 || entry.key, entry.value FROM "{store.Schema}"."{Table}" AS legacy,
                    LATERAL jsonb_each(legacy.doc) AS entry
                WHERE legacy.key = $2 ON CONFLICT (key) DO NOTHING
                """, connection, transaction);
            split.Parameters.AddWithValue(prefix);
            split.Parameters.AddWithValue(group);
            await split.ExecuteNonQueryAsync();
        }
        List<RowUpsert> initialCounter = [];
        if (await store.ReadRowAsync(connection, transaction, Table, LastContractRow) is null)
        {
            // Only the first migration scans existing policy IDs. Purchases advance this row
            // under the same advisory lock and transaction as the premium debit.
            await using var ids = new NpgsqlCommand($"""
                SELECT doc->>'contractID' FROM "{store.Schema}"."{Table}"
                WHERE starts_with(key, $1) AND doc ? 'contractID'
                """, connection, transaction);
            ids.Parameters.AddWithValue(ContractPrefix);
            long highest = 0;
            await using var reader = await ids.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                if (!reader.IsDBNull(0) && long.TryParse(reader.GetString(0),
                        System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id))
                    highest = Math.Max(highest, id);
            initialCounter.Add(new RowUpsert(LastContractRow, Key(highest)));
        }
        await store.ApplyChangesAsync(connection, transaction, Table, initialCounter, [ContractsRow, "settlementsByLossID"], ownerFence);
        await using var ownerIndex = new NpgsqlCommand($"""
            CREATE INDEX IF NOT EXISTS insurance_contracts_owner ON "{store.Schema}"."{Table}"
                ({PersistenceInsuranceReadModel.OwnerIdSql}, {PersistenceInsuranceReadModel.CorporationOwnerSql})
            """, connection, transaction);
        await ownerIndex.ExecuteNonQueryAsync();
        if (notices is not null && await store.ReadRowAsync(connection, transaction, Table, ExpirationMigrationRow) is null)
        {
            var expirations = new List<(InsuranceContractNotice Notice, long Expires)>();
            await using (var policies = new NpgsqlCommand($"""
                SELECT key, doc::text FROM "{store.Schema}"."{Table}"
                WHERE starts_with(key, $1) AND COALESCE(NULLIF(doc->>'status', ''), 'active') ~* '^active$'
                """, connection, transaction))
            {
                policies.Parameters.AddWithValue(ContractPrefix);
                await using var reader = await policies.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var key = reader.GetString(0);
                    if (JsonNode.Parse(reader.GetString(1)) is JsonObject row &&
                        Contract(row, long.TryParse(key.AsSpan(ContractPrefix.Length), out var shipId) ? shipId : 0)
                            is { EndDateFileTime: > 0 } contract)
                        expirations.Add((Notice(contract, row, InsuranceContractNotice.Expired), contract.EndDateFileTime));
                }
            }
            await notices.RestoreExpirationsAsync(connection, transaction, expirations);
            await store.ApplyChangesAsync(connection, transaction, Table, [new RowUpsert(ExpirationMigrationRow, "true")], [], ownerFence);
        }
        await transaction.CommitAsync();
    }

    public async ValueTask<Eve.Services.Core.InsuranceMutationResult> InsureShipAsync(
        Eve.Services.Core.InsurancePurchaseCommand command,
        CancellationToken cancellationToken)
    {
        if (command.ShipId <= 0 || command.PremiumCents <= 0 ||
            command.StartDateFileTime <= 0 || command.EndDateFileTime <= command.StartDateFileTime ||
            !command.Actor.IsDocked || command.Actor.CharacterId <= 0 ||
            (command.IsCorporation && !CanInsureForCorporation(command.Actor)))
            return Result(Eve.Services.Core.InsuranceMutationStatus.InvalidRequest);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            if (!command.IsCorporation && command.Actor.ActiveShipId > 0)
                await CharacterShips.LockAsync(connection, transaction, command.Actor.CharacterId, cancellationToken);
            var ship = await items.LockAndGetAsync(connection, transaction, command.ShipId, cancellationToken);
            var ownerKind = command.IsCorporation
                ? Eve.Services.Core.InsuranceOwnerKind.Corporation
                : Eve.Services.Core.InsuranceOwnerKind.Character;
            var ownerId = command.IsCorporation ? command.Actor.CorporationId : command.Actor.CharacterId;
            if (ship is not { Singleton: true } || ship.OwnerId != ownerId || !CorrectHangar(command.IsCorporation, ship.Flag) ||
                !await AtInsuranceLocationAsync(connection, transaction, ship, command.Actor, cancellationToken, allowActiveShipCargo: true))
                return Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible, ownerId);

            await LockInsuranceContractsAsync(connection, transaction, cancellationToken);
            var prices = await readModel.GetInsurancePricesCentsAsync([ship.TypeId], cancellationToken);
            if (!prices.TryGetValue(ship.TypeId, out var fullPayoutCents) || fullPayoutCents <= 0 ||
                Eve.Services.Core.InsuranceQuotes.ForPremium(fullPayoutCents, command.PremiumCents) is not { } quote)
                return Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible, ownerId);

            var shipKey = ContractKey(command.ShipId);
            var current = await ReadObjectAsync(connection, transaction, Table, shipKey, cancellationToken);
            var currentContract = Contract(current, command.ShipId);
            if (ActiveAt(currentContract, command.StartDateFileTime) && !command.ReplaceExisting)
                return Result(Eve.Services.Core.InsuranceMutationStatus.AlreadyInsured, currentContract!.OwnerId);

            var counter = await store.ReadRowAsync(connection, transaction, Table, LastContractRow, cancellationToken)
                ?? throw new InvalidDataException("Missing insurance contract counter.");
            var lastId = JsonNode.Parse(counter)!.GetValue<long>();
            if (lastId == long.MaxValue)
                return Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible, ownerId);
            var contractId = lastId + 1;
            var account = new WalletAccount(ownerId,
                command.IsCorporation ? WalletKey(command.Actor.CorporationWalletKey) : 1000);
            var purchased = new JsonObject
            {
                ["contractID"] = contractId,
                ["shipID"] = command.ShipId,
                ["typeID"] = ship.TypeId,
                ["ownerID"] = ownerId,
                ["ownerKind"] = ownerKind == Eve.Services.Core.InsuranceOwnerKind.Corporation ? "corporation" : "character",
                ["fraction"] = quote.FractionPercent / 100d,
                ["payoutCents"] = quote.PayoutCents,
                ["startDate"] = command.StartDateFileTime,
                ["endDate"] = command.EndDateFileTime,
                ["status"] = "active",
            };
            if (command.IsCorporation)
            {
                purchased["corpAccountKey"] = account.AccountKey;
                purchased["insuredByCharacterID"] = command.Actor.CharacterId;
            }

            var balance = await AdjustInsuranceWalletAsync(
                connection, transaction, account, -command.PremiumCents / 100m, "Insurance premium",
                $"insurance:premium:{command.ShipId}:{contractId}", cancellationToken, referenceId: -command.ShipId);
            await store.ApplyChangesAsync(
                connection, transaction, Table,
                [new RowUpsert(shipKey, purchased.ToJsonString()), new RowUpsert(LastContractRow, Key(contractId))],
                [], ownerFence, cancellationToken);
            if (notices is not null)
            {
                if (current is not null && NeedsExpirationNotice(current, currentContract, command.StartDateFileTime))
                    await notices.ScheduleAsync(connection, transaction, Notice(currentContract!, current, InsuranceContractNotice.Expired),
                        cancellationToken);
                var issued = new InsuranceContractNotice(contractId, ship.Id, ship.TypeId,
                    command.Actor.CharacterId, InsuranceContractNotice.Issued);
                await notices.ScheduleAsync(connection, transaction, issued, cancellationToken);
                await notices.ScheduleAsync(connection, transaction, issued with { NotificationType = InsuranceContractNotice.Expired },
                    cancellationToken, command.EndDateFileTime);
            }
            await transaction.CommitAsync(cancellationToken);
            wallets.AnnounceCommitted(new WalletBalanceChange(ownerId, account.AccountKey, balance));
            notices?.Wake();
            return Result(Eve.Services.Core.InsuranceMutationStatus.Applied, ownerId, command.PremiumCents);
        }
        catch (Eve.Wallet.InsufficientFundsException error)
        {
            if (error.AvailableBalance is not { } balance)
                throw new InvalidOperationException("Insurance wallet debits must report the locked balance.", error);
            return Result(Eve.Services.Core.InsuranceMutationStatus.InsufficientFunds,
                error.OwnerId, command.PremiumCents, balance);
        }
        catch (Exception error) when (error is Eve.Wallet.WalletNotFoundException or
                                      Eve.Wallet.MoneyLimitException or
                                      Eve.Wallet.WalletOperationConflictException)
        {
            return Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<Eve.Services.Core.InsuranceMutationResult> UnInsureShipAsync(
        Eve.Services.Core.InsuranceCancellationCommand command,
        CancellationToken cancellationToken)
    {
        if (command.ShipId <= 0 || command.RequestedAtFileTime <= 0 || !command.Actor.IsDocked || command.Actor.CharacterId <= 0)
            return Result(Eve.Services.Core.InsuranceMutationStatus.InvalidRequest);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var ship = await items.LockAndGetAsync(connection, transaction, command.ShipId, cancellationToken);
            if (ship is null || !await AtInsuranceLocationAsync(connection, transaction, ship, command.Actor, cancellationToken))
                return Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible);

            await LockInsuranceContractsAsync(connection, transaction, cancellationToken);
            var key = ContractKey(command.ShipId);
            var row = await ReadObjectAsync(connection, transaction, Table, key, cancellationToken);
            if (row is null || Contract(row, command.ShipId) is not { } contract)
                return Result(Eve.Services.Core.InsuranceMutationStatus.NoActiveContract);
            if (string.Equals(contract.Status, "void", StringComparison.OrdinalIgnoreCase))
                return Result(Eve.Services.Core.InsuranceMutationStatus.AlreadyApplied, contract.OwnerId);
            if (!ActiveAt(contract, command.RequestedAtFileTime))
                return Result(Eve.Services.Core.InsuranceMutationStatus.NoActiveContract, contract.OwnerId);
            if (contract.OwnerKind == Eve.Services.Core.InsuranceOwnerKind.Character &&
                contract.OwnerId != command.Actor.CharacterId ||
                contract.OwnerKind == Eve.Services.Core.InsuranceOwnerKind.Corporation &&
                (contract.OwnerId != command.Actor.CorporationId || !CanInsureForCorporation(command.Actor)))
                return Result(Eve.Services.Core.InsuranceMutationStatus.NotAuthorized, contract.OwnerId);

            row["status"] = "void";
            await store.ApplyChangesAsync(
                connection, transaction, Table,
                [new RowUpsert(key, row.ToJsonString())], [], ownerFence, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Result(Eve.Services.Core.InsuranceMutationStatus.Applied, contract.OwnerId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<Eve.Services.Core.InsuranceMutationResult> SettleShipLossAsync(
        Eve.Services.Core.InsuranceLossSettlementRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SettleDurableLossAsync(request, cancellationToken);
        }
        catch (Exception error) when (error is Eve.Wallet.WalletNotFoundException or
                                      Eve.Wallet.MoneyLimitException or Eve.Wallet.WalletOperationConflictException)
        {
            return Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible);
        }
    }

    private readonly record struct Settlement(InsuranceMutationResult Result, long RecipientId = 0, long ShipId = 0, bool DefaultPayout = false);

    internal async ValueTask<Eve.Services.Core.InsuranceMutationResult> SettleDurableLossAsync(
        Eve.Services.Core.InsuranceLossSettlementRequest request, CancellationToken cancellationToken)
    {
        if (request.LossId <= 0 || request.ShipId <= 0 || request.LossDateFileTime <= 0)
            return Result(Eve.Services.Core.InsuranceMutationStatus.InvalidRequest);

        Settlement settlement;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            settlement = await CommitAsync();
        }
        finally
        {
            _gate.Release();
        }
        await NotifyPayoutAsync(settlement.RecipientId, settlement.ShipId, settlement.Result.AmountCents,
            settlement.DefaultPayout, request.LossId, cancellationToken);
        return settlement.Result;

        async ValueTask<Settlement> CommitAsync()
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var ship = await items.LockAndGetAsync(connection, transaction, request.ShipId, cancellationToken);
            await LockInsuranceContractsAsync(connection, transaction, cancellationToken);
            var lossKey = Key(request.LossId);
            if (await ReadObjectAsync(connection, transaction, SettlementTable, lossKey, cancellationToken) is { } settled)
            {
                var result = Result(Eve.Services.Core.InsuranceMutationStatus.AlreadyApplied,
                    Number(settled["ownerID"]), Number(settled["amountCents"]));
                var recipientId = Number(settled["notificationCharacterID"]);
                if (recipientId <= 0) recipientId = request.FinalOwnerId;
                var savedShipId = Number(settled["shipID"]);
                if (savedShipId <= 0) savedShipId = request.ShipId;
                var wasDefaultPayout = settled["defaultPayout"] is JsonValue defaultNode &&
                    defaultNode.TryGetValue<bool>(out var savedDefaultPayout)
                        ? savedDefaultPayout
                        : Number(settled["contractID"]) <= 0;
                await transaction.CommitAsync(cancellationToken);
                return new(result, recipientId, savedShipId, wasDefaultPayout);
            }

            var shipKey = ContractKey(request.ShipId);
            var contractRow = await ReadObjectAsync(connection, transaction, Table, shipKey, cancellationToken);
            var contract = Contract(contractRow, request.ShipId);
            // The loss job normally runs after the hull has been removed from inventory.
            var typeId = ship?.TypeId ?? (request.ShipTypeId > 0 ? request.ShipTypeId : contract?.TypeId ?? 0);
            if (typeId <= 0)
                return new(Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible));
            var lossOwnerId = request.FinalOwnerId > 0 ? request.FinalOwnerId : request.FinalOwnerCorporationId;
            var ownerId = lossOwnerId > 0 ? lossOwnerId : ship?.OwnerId ?? 0;
            // A corporation's policy pays the corporation that lost the hull, not the pilot named with it.
            if (contract is { OwnerKind: InsuranceOwnerKind.Corporation } && contract.OwnerId == request.FinalOwnerCorporationId)
                ownerId = contract.OwnerId;
            if (contract is not null && (contract.OwnerId != ownerId || ship is not null &&
                (ship.OwnerId != contract.OwnerId ||
                 !CorrectHangar(contract.OwnerKind == InsuranceOwnerKind.Corporation, ship.Flag))))
                contract = null;
            var defaultPayout = contract is null || request.IsConcordDestruction ||
                !ActiveAt(contract, request.LossDateFileTime);
            var payoutCents = defaultPayout ? 0 : Number(contractRow?["payoutCents"]);
            if (payoutCents <= 0)
            {
                var prices = await readModel.GetInsurancePricesCentsAsync([typeId], cancellationToken);
                if (!prices.TryGetValue(typeId, out var fullPayoutCents) || fullPayoutCents <= 0)
                    return new(Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible));
                payoutCents = Eve.Services.Core.InsuranceQuotes.PayoutForLoss(
                    fullPayoutCents, contract, request.LossDateFileTime, request.IsConcordDestruction);
            }
            var notificationCharacterId = request.FinalOwnerId > 0 ? request.FinalOwnerId :
                contract?.OwnerKind == Eve.Services.Core.InsuranceOwnerKind.Character ? contract.OwnerId : 0;
            if (payoutCents > 0 && ownerId <= 0)
                return new(Result(Eve.Services.Core.InsuranceMutationStatus.NotEligible));

            var account = new WalletAccount(ownerId, !defaultPayout && contract is { OwnerKind: InsuranceOwnerKind.Corporation }
                ? WalletKey(Number(contractRow?["corpAccountKey"])) : 1000);
            decimal balance = 0;
            if (payoutCents > 0)
                balance = await AdjustInsuranceWalletAsync(
                    connection, transaction, account, payoutCents / 100m, "Insurance payout",
                    $"insurance:payout:{request.LossId}", cancellationToken, referenceId: typeId);

            if (contractRow is not null)
            {
                if (notices is not null && NeedsExpirationNotice(contractRow, contract, request.LossDateFileTime))
                    await notices.ScheduleAsync(connection, transaction, Notice(contract!, contractRow, InsuranceContractNotice.Expired),
                        cancellationToken);
                contractRow["status"] = !defaultPayout && payoutCents > 0 ? "paid" : "void";
                await store.ApplyChangesAsync(connection, transaction, Table,
                    [new RowUpsert(shipKey, contractRow.ToJsonString())], [], ownerFence, cancellationToken);
            }
            var receipt = new JsonObject
            {
                ["lossID"] = request.LossId,
                ["shipID"] = request.ShipId,
                ["ownerID"] = ownerId,
                ["amountCents"] = payoutCents,
                ["isConcordDestruction"] = request.IsConcordDestruction,
                ["settledAtFiletime"] = checked(116444736000000000L + nowUnixMs() * 10_000L),
                ["contractID"] = contract?.ContractId ?? 0,
                ["notificationCharacterID"] = notificationCharacterId,
                ["defaultPayout"] = defaultPayout,
            };
            await store.ApplyChangesAsync(
                connection, transaction, SettlementTable,
                [new RowUpsert(lossKey, receipt.ToJsonString())], [], ownerFence, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (payoutCents > 0)
                wallets.AnnounceCommitted(new WalletBalanceChange(ownerId, account.AccountKey, balance));
            notices?.Wake();
            return new(Result(Eve.Services.Core.InsuranceMutationStatus.Applied, ownerId, payoutCents),
                notificationCharacterId, request.ShipId, defaultPayout);
        }
    }



    private Task NotifyPayoutAsync(
        long recipientId, long shipId, long amountCents, bool defaultPayout, long lossId, CancellationToken cancellationToken) =>
        amountCents > 0
            ? notifyInsurancePayout(recipientId, shipId, amountCents / 100m, defaultPayout, lossId, cancellationToken)
            : Task.CompletedTask;

    public async ValueTask InvalidateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long itemId,
        Eve.Inventory.ShipContractInvalidationReason reason,
        CancellationToken cancellationToken)
    {
        var insuranceReason = reason switch
        {
            Eve.Inventory.ShipContractInvalidationReason.Repackaged => Eve.Services.Core.InsuranceInvalidationReason.Repackaged,
            Eve.Inventory.ShipContractInvalidationReason.OwnerChanged => Eve.Services.Core.InsuranceInvalidationReason.OwnerChanged,
            Eve.Inventory.ShipContractInvalidationReason.CorporationHangar => Eve.Services.Core.InsuranceInvalidationReason.PlacedInCorporationHangar,
            _ => (Eve.Services.Core.InsuranceInvalidationReason?)null,
        };
        if (itemId <= 0 || insuranceReason is not { } mappedReason) return;

        // The inventory mutation already holds the item row lock. Avoid taking the
        // policy counter lock while the caller may still need to lock more items.
        await InvalidateShipInTransactionAsync(
            connection,
            transaction,
            new Eve.Services.Core.InsuranceInvalidationRequest(
                itemId, mappedReason, Py.FileTimeFromUnixMs(nowUnixMs())),
            cancellationToken);
    }

    private static async Task LockInsuranceContractsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        const long lockId = 0x455645494E535552L;
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction)
        {
            Parameters = { new() { Value = lockId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async ValueTask<Eve.Services.Core.InsuranceMutationResult> InvalidateShipInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Eve.Services.Core.InsuranceInvalidationRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ShipId <= 0 || request.InvalidatedAtFileTime <= 0 ||
            !Enum.IsDefined(request.Reason) ||
            (request.Reason == Eve.Services.Core.InsuranceInvalidationReason.Boarded &&
             (request.ActorCharacterId <= 0 || request.ActorCorporationId is null)))
            return Result(Eve.Services.Core.InsuranceMutationStatus.InvalidRequest);

        var key = ContractKey(request.ShipId);
        var row = await ReadObjectAsync(connection, transaction, Table, key, cancellationToken);
        if (row is null || Contract(row, request.ShipId) is not { } contract)
            return Result(Eve.Services.Core.InsuranceMutationStatus.NoActiveContract);
        if (!string.Equals(contract.Status, "active", StringComparison.OrdinalIgnoreCase))
            return Result(Eve.Services.Core.InsuranceMutationStatus.AlreadyApplied, contract.OwnerId);

        var shouldInvalidate = request.Reason switch
        {
            Eve.Services.Core.InsuranceInvalidationReason.Repackaged => true,
            Eve.Services.Core.InsuranceInvalidationReason.OwnerChanged => true,
            Eve.Services.Core.InsuranceInvalidationReason.PlacedInCorporationHangar =>
                contract.OwnerKind == Eve.Services.Core.InsuranceOwnerKind.Character,
            Eve.Services.Core.InsuranceInvalidationReason.Boarded =>
                contract.OwnerKind == Eve.Services.Core.InsuranceOwnerKind.Corporation &&
                request.ActorCorporationId != contract.OwnerId,
            _ => false,
        };
        if (!shouldInvalidate)
            return Result(Eve.Services.Core.InsuranceMutationStatus.AlreadyApplied, contract.OwnerId);

        if (notices is not null)
        {
            if (NeedsExpirationNotice(row, contract, request.InvalidatedAtFileTime))
                await notices.ScheduleAsync(connection, transaction, Notice(contract, row, InsuranceContractNotice.Expired), cancellationToken);
            else if (!ExpiredAt(contract, request.InvalidatedAtFileTime))
                await notices.ScheduleAsync(connection, transaction,
                    Notice(contract, row, InsuranceContractNotice.Invalidated, request.Reason == InsuranceInvalidationReason.Repackaged ? 3 : 1),
                    cancellationToken);
        }
        row["status"] = "void";
        row["invalidatedAt"] = request.InvalidatedAtFileTime;
        row["invalidationReason"] = request.Reason.ToString();
        await store.ApplyChangesAsync(
            connection, transaction, Table,
            [new RowUpsert(key, row.ToJsonString())], [], ownerFence, cancellationToken);
        return Result(Eve.Services.Core.InsuranceMutationStatus.Applied, contract.OwnerId);
    }

    public async ValueTask<Eve.Services.Core.InsuranceMutationResult> InvalidateShipAsync(
        Eve.Services.Core.InsuranceInvalidationRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ShipId <= 0 || request.InvalidatedAtFileTime <= 0 ||
            !Enum.IsDefined(request.Reason) ||
            (request.Reason == Eve.Services.Core.InsuranceInvalidationReason.Boarded &&
             (request.ActorCharacterId <= 0 || request.ActorCorporationId is null)))
            return Result(Eve.Services.Core.InsuranceMutationStatus.InvalidRequest);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await items.LockAndGetAsync(connection, transaction, request.ShipId, cancellationToken);
            await LockInsuranceContractsAsync(connection, transaction, cancellationToken);
            var result = await InvalidateShipInTransactionAsync(connection, transaction, request, cancellationToken);
            if (result.Status == Eve.Services.Core.InsuranceMutationStatus.Applied)
            {
                await transaction.CommitAsync(cancellationToken);
                notices?.Wake();
            }
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Eve.Services.Core.InsuranceMutationResult Result(
        Eve.Services.Core.InsuranceMutationStatus status, long ownerId = 0, long amountCents = 0,
        decimal availableBalanceIsk = 0m) =>
        new(status, ownerId, amountCents, availableBalanceIsk);

    private static bool CanInsureForCorporation(Eve.Services.Core.InsuranceActorSnapshot actor) =>
        actor.CorporationId > 0 &&
        (actor.CorporationRoleMask &
            (Eve.Corporations.CorporationRoles.Accountant | Eve.Corporations.CorporationRoles.JuniorAccountant)) != 0;

    private async ValueTask<bool> AtInsuranceLocationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Item ship, InsuranceActorSnapshot actor,
        CancellationToken cancellationToken, bool allowActiveShipCargo = false)
    {
        if (ship.LocationId <= 0)
            return false;
        var dockedLocation = actor.StationId > 0 ? actor.StationId : actor.StructureId;
        if (ship.OwnerId == actor.CharacterId)
        {
            if (ship.Flag == ItemFlags.Hangar && (ship.LocationId == actor.StationId || ship.LocationId == actor.StructureId))
                return true;
            return allowActiveShipCargo && ship.Flag == CharacterShips.CargoFlag &&
                ship.LocationId == actor.ActiveShipId && ship.Id != actor.ActiveShipId &&
                await items.LockAndGetAsync(connection, transaction, actor.ActiveShipId, cancellationToken) is
                    { Singleton: true, Flag: ItemFlags.Hangar } carrier &&
                carrier.OwnerId == actor.CharacterId && carrier.LocationId == dockedLocation;
        }
        if (actor.CorporationId <= 0 || ship.OwnerId != actor.CorporationId || !ItemFlags.IsCorporationHangar(ship.Flag))
            return false;
        if (ship.LocationId == actor.StationId || ship.LocationId == actor.StructureId)
            return true;
        return offices is not null && dockedLocation > 0 &&
            await offices.GetAsync(connection, transaction, actor.CorporationId, dockedLocation,
                cancellationToken: cancellationToken) is { } office &&
            office.HoldsLocation(ship.LocationId);
    }

    private static int WalletKey(long key) => key is >= 1000 and <= 1006 ? (int)key : 1000;

    private async Task<decimal> AdjustInsuranceWalletAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, WalletAccount account,
        decimal amount, string reason, string operationKey, CancellationToken cancellationToken, long referenceId)
    {
        if (account.AccountKey == 1000)
            return await wallets.AdjustAsync(connection, transaction, account.OwnerId, amount, PendInsuranceCorporationId,
                InsuranceRefType, reason, nowUnixMs(), operationKey, cancellationToken, referenceId: referenceId);
        var settlement = await wallets.AdjustAsync(connection, transaction, account, amount, PendInsuranceCorporationId,
            InsuranceRefType, reason, nowUnixMs(), operationKey, "insurance", cancellationToken, referenceId: referenceId);
        return settlement.Entries[0].Balance;
    }

    private static bool CorrectHangar(bool corporationInsurance, int flag) =>
        Eve.Inventory.ItemFlags.IsCorporationHangar(flag) == corporationInsurance;

    private static Eve.Services.Core.InsuranceContractSnapshot? Contract(JsonObject? row, long fallbackShipId)
    {
        if (row is null)
            return null;
        var shipId = Number(row["shipID"]);
        if (shipId <= 0) shipId = fallbackShipId;
        var ownerKind = string.Equals(Text(row["ownerKind"]), "corporation", StringComparison.OrdinalIgnoreCase)
            ? Eve.Services.Core.InsuranceOwnerKind.Corporation
            : Eve.Services.Core.InsuranceOwnerKind.Character;
        var ownerId = Number(row["ownerID"]);
        var typeId = Number(row["typeID"]);
        if (shipId <= 0 || ownerId <= 0 || typeId <= 0)
            return null;
        return new Eve.Services.Core.InsuranceContractSnapshot(
            Number(row["contractID"]), shipId, typeId, ownerId, ownerKind,
            NumberDouble(row["fraction"]), Number(row["startDate"]), Number(row["endDate"]),
            Text(row["status"]) is { Length: > 0 } status ? status : "active");
    }

    private static bool ActiveAt(Eve.Services.Core.InsuranceContractSnapshot? contract, long fileTime) =>
        fileTime > 0 && contract is { ShipId: > 0, TypeId: > 0, OwnerId: > 0 } &&
        Enum.IsDefined(contract.OwnerKind) && contract.Fraction > 0 && contract.Fraction <= 1 &&
        string.Equals(contract.Status, "active", StringComparison.OrdinalIgnoreCase) &&
        contract.StartDateFileTime > 0 && contract.StartDateFileTime <= fileTime && contract.EndDateFileTime > fileTime;

    private static bool ExpiredAt(InsuranceContractSnapshot? contract, long fileTime) =>
        contract is { EndDateFileTime: > 0 } && contract.EndDateFileTime <= fileTime &&
        ActiveAt(contract, contract.EndDateFileTime - 1);

    private static bool NeedsExpirationNotice(JsonObject row, InsuranceContractSnapshot? contract, long fileTime) =>
        ExpiredAt(contract, fileTime) &&
        !(row["expirationNoticeQueued"] is JsonValue marker && marker.TryGetValue<bool>(out var queued) && queued);

    private static InsuranceContractNotice Notice(InsuranceContractSnapshot contract, JsonObject row, int notificationType,
        int? reason = null) =>
        new(contract.ContractId, contract.ShipId, contract.TypeId,
            contract.OwnerKind == InsuranceOwnerKind.Character ? contract.OwnerId : Number(row["insuredByCharacterID"]),
            notificationType, reason);

    internal async Task QueueExpiredNoticeAsync(InsuranceContractNotice notice, CancellationToken token)
    {
        if (notices is null)
            return;
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        // A committed hull loss has its own job and uses the actual destruction time to determine coverage.
        if (await items.LockAndGetAsync(connection, transaction, notice.ShipId, token) is null)
            return;
        await LockInsuranceContractsAsync(connection, transaction, token);
        var key = ContractKey(notice.ShipId);
        var row = await ReadObjectAsync(connection, transaction, Table, key, token);
        var contract = Contract(row, notice.ShipId);
        if (row is null || contract?.ContractId != notice.ContractId ||
            !NeedsExpirationNotice(row, contract, Py.FileTimeFromUnixMs(nowUnixMs())))
            return;
        row["expirationNoticeQueued"] = true;
        await store.ApplyChangesAsync(connection, transaction, Table, [new RowUpsert(key, row.ToJsonString())], [], ownerFence, token);
        await notices.ScheduleAsync(connection, transaction, notice, token);
        await transaction.CommitAsync(token);
        notices.Wake();
    }

    private static long Number(JsonNode? value) =>
        long.TryParse(value?.ToString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static double NumberDouble(JsonNode? value) =>
        double.TryParse(value?.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : 0;

    private static string Text(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : "";

    private static string Key(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
