using System.Text.Json.Nodes;
using Eve.Data;
using Eve.GameStore;
using Eve.Host;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public Task Sov_mgr_reads_and_skyhook_and_fuel_access_writes_round_trip_through_host_and_postgres() =>
        RunSovMgrRoundTripAsync(insufficientFunds: false);

    [PgFact]
    public Task Skyhook_acquisition_with_insufficient_funds_is_declined_and_goes_through_when_asked_again_once_funded() =>
        RunSovMgrRoundTripAsync(insufficientFunds: true);

    [PgFact]
    public Task Skyhook_acquisition_refunds_once_if_the_deployed_custody_does_not_match() =>
        RunSovMgrRoundTripAsync(insufficientFunds: false, custodyConflict: true);

    [PgFact]
    public Task Skyhook_acquisition_resumes_refund_after_interruption_without_retrying_custody() =>
        RunSovMgrRoundTripAsync(insufficientFunds: false, custodyConflict: true, interruption: RefundInterruption.AfterWalletCommit);

    [PgFact]
    public Task Skyhook_acquisition_recovers_a_legacy_pending_receipt_with_a_committed_refund() =>
        RunSovMgrRoundTripAsync(insufficientFunds: false, custodyConflict: true, interruption: RefundInterruption.LegacyPendingAfterWalletCommit);

    [PgFact]
    public Task Skyhook_acquisition_rpc_retry_completes_a_refund_interrupted_before_wallet_commit() =>
        RunSovMgrRoundTripAsync(insufficientFunds: false, custodyConflict: true, interruption: RefundInterruption.BeforeWalletCommit);

    [PgFact]
    public Task Skyhook_acquisition_uses_a_new_payment_after_a_refund() =>
        RunSovMgrRoundTripAsync(insufficientFunds: false, custodyConflict: true, acquireWithDifferentAccessList: true);

    [PgFact]
    public Task Skyhook_acquisition_keeps_the_new_payment_when_an_older_refund_resumes() =>
        RunSovMgrRoundTripAsync(insufficientFunds: false, custodyConflict: true, interruption: RefundInterruption.BeforeWalletCommit,
            acquireWithDifferentAccessList: true);

    [PgFact]
    public Task Skyhook_acquisition_preserves_a_payment_used_by_a_completed_overlapping_receipt() =>
        RunSovMgrRoundTripAsync(insufficientFunds: false, custodyConflict: true, interruption: RefundInterruption.AfterDebitBeforeCustody);

    private enum RefundInterruption { None, AfterDebitBeforeCustody, BeforeWalletCommit, AfterWalletCommit, LegacyPendingAfterWalletCommit }

    private async Task RunSovMgrRoundTripAsync(bool insufficientFunds, bool custodyConflict = false,
        RefundInterruption interruption = RefundInterruption.None, bool acquireWithDifferentAccessList = false)
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required.");
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var storeSchema = $"sov_rpc_{suffix}";
        var walletSchema = $"sov_wallet_{suffix}";
        const long systemId = 30_000_142;
        const long characterId = 90_000_001;
        const long corporationId = 98_000_001;
        const long allianceId = 99_000_001;
        const long hubId = 10_200_002;
        const long initialGroupId = 99_000_077;
        const long nextGroupId = 99_000_078;
        const long destroyedSkyhookId = 81_000_001;
        const long acquiredSkyhookId = 81_000_002;
        const long alliedSkyhookId = 81_000_003;

        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var store = new PersistenceStore(source, storeSchema);
        OwnerSession? owner = null;
        GameStoreCache? cache = null;
        try
        {
            await store.EnsureSchemaAsync();
            owner = await OwnerSession.StartAsync(
                store, PersistenceRoles.World, $"sov-rpc-{suffix}",
                new AcquireOptions(LeaseMs: 600_000), renewEvery: TimeSpan.FromHours(1));
            cache = new GameStoreCache(store, owner,
                new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
            await cache.RecoverAsync();
            await cache.LoadAsync("sovereignty");
            await cache.LoadAsync("accessGroups");

            var claimTime = DateTime.UtcNow.Subtract(TimeSpan.FromMinutes(5)).ToFileTimeUtc();
            var sovereignty = new JsonObject
            {
                ["systems"] = new JsonObject
                {
                    [systemId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["solarSystemID"] = systemId,
                        ["claimStructureID"] = 10_200_001,
                        ["infrastructureHubID"] = hubId,
                        ["corporationID"] = corporationId,
                        ["allianceID"] = allianceId,
                        ["claimTime"] = claimTime,
                        ["fuelAccessGroupID"] = initialGroupId,
                        ["structures"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["itemID"] = hubId,
                                ["typeID"] = 32226,
                                ["ownerID"] = corporationId,
                                ["corporationID"] = corporationId,
                                ["allianceID"] = allianceId,
                                ["solarSystemID"] = systemId,
                                ["defenseMultiplier"] = 1.25,
                                ["isCapital"] = true,
                            },
                        },
                    },
                },
                ["skyhooks"] = new JsonObject
                {
                    [destroyedSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["skyhookID"] = destroyedSkyhookId,
                        ["typeID"] = 81080,
                        ["solarSystemID"] = systemId,
                        ["planetID"] = 40_000_001,
                        ["corporationID"] = corporationId + 1,
                        ["allianceID"] = allianceId + 1,
                        ["productionActive"] = true,
                        ["resourceVersion"] = "destroy-test-v1",
                    },
                    [acquiredSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["skyhookID"] = acquiredSkyhookId,
                        ["typeID"] = 81080,
                        ["solarSystemID"] = systemId,
                        ["planetID"] = 40_000_002,
                        ["corporationID"] = corporationId + 1,
                        ["allianceID"] = allianceId + 1,
                        ["productionActive"] = true,
                        ["resourceVersion"] = "acquire-test-v1",
                        ["acquisitionPriceISK"] = 1_250m,
                        ["acquisitionWalletRefTypeID"] = 184,
                    },
                    [alliedSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["skyhookID"] = alliedSkyhookId,
                        ["typeID"] = 81080,
                        ["solarSystemID"] = systemId,
                        ["planetID"] = 40_000_003,
                        ["corporationID"] = corporationId + 2,
                        ["allianceID"] = allianceId,
                        ["productionActive"] = true,
                        ["resourceVersion"] = "allied-test-v1",
                    },
                },
            };
            var accessGroups = new JsonObject
            {
                [initialGroupId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = AccessGroup(characterId),
                [nextGroupId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                {
                    ["creatorID"] = characterId,
                    ["members"] = new JsonArray(),
                },
            };
            Assert.True(cache.Write("sovereignty", "/", sovereignty).Success);
            Assert.True(cache.Write("accessGroups", "/", accessGroups).Success);
            await cache.FlushTableAsync("sovereignty");
            await cache.FlushTableAsync("accessGroups");

            await PgWalletStore.MigrateAsync(source, walletSchema);
            var wallets = new PgWalletStore(source, walletSchema);
            var walletTransactions = new WalletTransactions(source, walletSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.OpenAsync(connection, transaction, corporationId, insufficientFunds ? 1_000m : 10_000_000m, 0);
                await transaction.CommitAsync();
            }

            var model = new PersistenceSovFwReadModel(
                async (table, cancellationToken) =>
                    await store.LoadTableAsync(table, createIfMissing: false, cancellationToken),
                (id, _) => Task.FromResult(id == characterId
                    ? new Eve.Relations.Affiliation(corporationId, allianceId, null)
                    : new Eve.Relations.Affiliation(0, null, null)));

            var refundInterrupted = false;

            async ValueTask<bool> ChargeSkyhooksAsync(
                IReadOnlyList<SovSkyhookAcquisitionCharge> charges,
                CancellationToken cancellationToken)
            {
                if (charges.Count == 0)
                    return true;
                var interrupt = !refundInterrupted && interruption is
                    (RefundInterruption.BeforeWalletCommit or RefundInterruption.AfterWalletCommit or RefundInterruption.LegacyPendingAfterWalletCommit) &&
                    charges.Any(charge => charge.IsRefund);
                if (interrupt && interruption == RefundInterruption.BeforeWalletCommit)
                {
                    refundInterrupted = true;
                    throw new IOException("Interrupted before the refund committed.");
                }
                await using var connection = await source.OpenConnectionAsync(cancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                foreach (var charge in charges)
                    await walletTransactions.AdjustAsync(
                        connection, transaction, charge.CorporationId, charge.IsRefund ? charge.AmountIsk : -charge.AmountIsk, 0,
                        charge.ReferenceTypeId, charge.IsRefund ? "Skyhook acquisition refund" : "Skyhook acquisition",
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), charge.OperationKey, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                if (interrupt)
                {
                    refundInterrupted = true;
                    throw new IOException("Interrupted after the refund committed.");
                }
                return true;
            }

            async ValueTask<bool> HasWalletOperationAsync(
                SovSkyhookAcquisitionCharge charge,
                CancellationToken cancellationToken)
            {
                await using var connection = await source.OpenConnectionAsync(cancellationToken);
                await using var command = new NpgsqlCommand(
                    $"SELECT EXISTS (SELECT 1 FROM \"{walletSchema}\".journal WHERE owner_id = $1 AND account_key = 1000 AND operation_key = $2)",
                    connection);
                command.Parameters.AddWithValue(charge.CorporationId);
                command.Parameters.AddWithValue(charge.OperationKey);
                return await command.ExecuteScalarAsync(cancellationToken) is true;
            }

            PersistenceSovFwWriteOperations CreateWriter() => new(
                table => cache.Read(table).Data as JsonObject ?? new JsonObject(),
                (table, path, data) => cache.Write(table, path, data),
                cache.FlushTableAsync,
                async (table, cancellationToken) =>
                    await store.LoadTableAsync(table, createIfMissing: false, cancellationToken),
                (call, requestedSystem, hub) => ValueTask.FromResult(
                    call.Session.CharacterId == characterId &&
                    (call.Session.GetInt("corpid") ?? call.Session.GetInt("corporationID")) == corporationId &&
                    requestedSystem == systemId && hub.CorporationId == corporationId && hub.AllianceId == allianceId),
                new SemaphoreSlim(1, 1),
                ChargeSkyhooksAsync,
                HasWalletOperationAsync);
            var writer = CreateWriter();
            if (custodyConflict)
                writer.CommitDeployedSkyhookAcquisitionAsync = (_, _, _, _, _) =>
                    interruption == RefundInterruption.AfterDebitBeforeCustody
                        ? throw new IOException("Interrupted after the debit and before custody committed.")
                        : Task.FromResult(false);
            var hubWrites = new SovHubWriteOperations(
                writer.CanManageHubAsync,
                writer.SetFuelAccessGroupAsync,
                writer.SaveUpgradeConfigurationAsync,
                writer.SelfDestructUpgradeAsync,
                writer.SaveWorkforceConfigurationAsync);
            var skyhookWrites = new SovSkyhookWriteOperations(
                writer.DestroySkyhooksAsync,
                writer.AcquireSkyhooksAsync);
            var sov = SovFwService.Create(model.ReadSnapshotAsync, model.IsOnLocalFuelAccessGroupAsync, hubWrites, skyhookWrites)
                .Single(service => service.Name == "sovMgr");

            void OpenSovSession(ClientSession session)
            {
                session.CharacterId = characterId;
                session.Set("charid", new PyLong(characterId));
                session.Set("corpid", new PyLong(corporationId));
                session.Set("allianceid", new PyLong(allianceId));
                session.Set("solarsystemid2", new PyLong(systemId));
            }

            Start(configure: registry => registry.Register(sov), sessionOpened: OpenSovSession);
            var (front, open) = await OpenFrontAsync();

            if (custodyConflict)
            {
                var request = new PyList([new PyLong(acquiredSkyhookId)]);
                var acquireBeforeRefund = acquireWithDifferentAccessList && interruption == RefundInterruption.BeforeWalletCommit;
                uint callId = 0;

                async Task AcquireWithDifferentAccessListAsync()
                {
                    writer.CommitDeployedSkyhookAcquisitionAsync = null;
                    var acquired = Assert.IsType<PyList>(await HostRpcAsync(front, open, ++callId, "sovMgr", "AcquireSkyhooks",
                        request, new PyLong(nextGroupId)));
                    Assert.Equal(new PyInt(acquiredSkyhookId), Assert.Single(acquired.Items));
                }

                if (interruption != RefundInterruption.None)
                {
                    var session = new ClientSession();
                    OpenSovSession(session);
                    await Assert.ThrowsAsync<IOException>(async () => await sov.CallAsync(new ServiceCall
                    {
                        Method = "AcquireSkyhooks",
                        Session = session,
                        Args = [request, new PyLong(initialGroupId)],
                    }));
                    var interrupted = await store.LoadTableAsync("sovereignty", createIfMissing: false);
                    var (receiptKey, receipt) = Assert.Single(interrupted["skyhookAcquisitionSettlements"]!.AsObject());
                    if (interruption == RefundInterruption.AfterDebitBeforeCustody)
                    {
                        Assert.Equal("pending", receipt!["state"]!.GetValue<string>());
                        await AcquireWithDifferentAccessListAsync();
                        writer.CommitDeployedSkyhookAcquisitionAsync = (_, _, _, _, _) => Task.FromResult(false);
                        await writer.ReplayPendingSkyhookAcquisitionsAsync(CancellationToken.None);
                        var journalAfterReplay = Assert.Single(await walletTransactions.JournalAsync(corporationId));
                        Assert.Equal(-1_250m, journalAfterReplay.Amount);
                        Assert.Equal(10_000_000m - 1_250m, (await wallets.GetAsync(corporationId))!.Isk);
                        var saved = await store.LoadTableAsync("sovereignty", createIfMissing: false);
                        Assert.Equal("refunded", saved["skyhookAcquisitionSettlements"]![receiptKey]!["state"]!.GetValue<string>());
                        var savedHook = saved["skyhooks"]![acquiredSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!;
                        Assert.Equal(nextGroupId, savedHook["accessListID"]!.GetValue<long>());
                        return;
                    }
                    Assert.Equal("refunding", receipt!["state"]!.GetValue<string>());
                    if (interruption == RefundInterruption.BeforeWalletCommit)
                    {
                        Assert.Equal(10_000_000m - 1_250m, (await wallets.GetAsync(corporationId))!.Isk);
                        Assert.Single(await walletTransactions.JournalAsync(corporationId));
                        if (acquireBeforeRefund)
                        {
                            await AcquireWithDifferentAccessListAsync();
                            Assert.Equal(10_000_000m - 2 * 1_250m, (await wallets.GetAsync(corporationId))!.Isk);
                        }
                        writer.CommitDeployedSkyhookAcquisitionAsync = (_, _, _, _, _) =>
                            throw new InvalidOperationException("Custody was retried while a refund was pending.");
                        Assert.Empty(Assert.IsType<PyList>(await HostRpcAsync(front, open, ++callId, "sovMgr", "AcquireSkyhooks",
                            request, new PyLong(initialGroupId))).Items);
                        Assert.Equal(10_000_000m - (acquireBeforeRefund ? 1_250m : 0m), (await wallets.GetAsync(corporationId))!.Isk);
                    }
                    if (interruption == RefundInterruption.LegacyPendingAfterWalletCommit)
                    {
                        receipt["state"] = "pending";
                        Assert.True(cache.Write("sovereignty", $"/skyhookAcquisitionSettlements/{receiptKey}", receipt).Success);
                        await cache.FlushTableAsync("sovereignty");
                    }
                }
                else
                {
                    Assert.Empty(Assert.IsType<PyList>(await HostRpcAsync(front, open, ++callId, "sovMgr", "AcquireSkyhooks",
                        request, new PyLong(initialGroupId))).Items);
                }

                var restarted = CreateWriter();
                restarted.CommitDeployedSkyhookAcquisitionAsync = (_, _, _, _, _) =>
                    throw new InvalidOperationException("Custody was retried after the refund committed.");
                await restarted.ReplayPendingSkyhookAcquisitionsAsync(CancellationToken.None);
                await restarted.ReplayPendingSkyhookAcquisitionsAsync(CancellationToken.None);
                Assert.Empty(Assert.IsType<PyList>(await HostRpcAsync(front, open, ++callId, "sovMgr", "AcquireSkyhooks",
                    request, new PyLong(initialGroupId))).Items);
                var refunded = await store.LoadTableAsync("sovereignty", createIfMissing: false);
                var original = Assert.Single(refunded["skyhookAcquisitionSettlements"]!.AsObject(), pair =>
                    pair.Value?["accessListID"]?.GetValue<long>() == initialGroupId).Value!;
                Assert.Equal("refunded", original["state"]!.GetValue<string>());
                var key = acquiredSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(acquireBeforeRefund ? corporationId : corporationId + 1, refunded["skyhooks"]![key]!["corporationID"]!.GetValue<long>());
                Assert.Equal(10_000_000m - (acquireBeforeRefund ? 1_250m : 0m), (await wallets.GetAsync(corporationId))!.Isk);
                Assert.Equal(1_250m, await wallets.LastIskChangeAsync(corporationId));

                if (acquireWithDifferentAccessList)
                {
                    if (!acquireBeforeRefund)
                        await AcquireWithDifferentAccessListAsync();
                    var replayed = Assert.IsType<PyList>(await HostRpcAsync(front, open, ++callId, "sovMgr", "AcquireSkyhooks",
                        request, new PyLong(nextGroupId)));
                    Assert.Equal(new PyInt(acquiredSkyhookId), Assert.Single(replayed.Items));
                    await restarted.ReplayPendingSkyhookAcquisitionsAsync(CancellationToken.None);
                    var saved = await store.LoadTableAsync("sovereignty", createIfMissing: false);
                    Assert.Equal(corporationId, saved["skyhooks"]![key]!["corporationID"]!.GetValue<long>());
                    Assert.Equal(nextGroupId, saved["skyhooks"]![key]!["accessListID"]!.GetValue<long>());
                    Assert.Equal(10_000_000m - 1_250m, (await wallets.GetAsync(corporationId))!.Isk);
                }

                var journal = await walletTransactions.JournalAsync(corporationId);
                Assert.Equal(acquireWithDifferentAccessList ? 3 : 2, journal.Count);
                var refund = Assert.Single(journal, entry => entry.Amount == 1_250m && entry.RefTypeId == 184);
                Assert.Single(journal, entry =>
                    entry.Amount == -1_250m && entry.RefTypeId == 184 && entry.OperationKey + ":refund" == refund.OperationKey);
                if (acquireWithDifferentAccessList)
                    Assert.Single(journal, entry =>
                        entry.Amount == -1_250m && entry.RefTypeId == 184 && entry.OperationKey + ":refund" != refund.OperationKey);
                return;
            }

            if (insufficientFunds)
            {
                var request = new PyList([new PyLong(acquiredSkyhookId)]);
                Assert.Equal(new PyList([]), await HostRpcAsync(front, open, 1, "sovMgr", "AcquireSkyhooks", request, new PyLong(initialGroupId)));
                var declined = await store.LoadTableAsync("sovereignty", createIfMissing: false);
                Assert.Equal("declined", Assert.Single(declined["skyhookAcquisitionSettlements"]!.AsObject()).Value!["state"]!.GetValue<string>());
                Assert.Equal(corporationId + 1, declined["skyhooks"]![acquiredSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["corporationID"]!.GetValue<long>());
                Assert.Equal(1_000m, (await wallets.GetAsync(corporationId))!.Isk);

                await using (var connection = await source.OpenConnectionAsync())
                await using (var transaction = await connection.BeginTransactionAsync())
                {
                    await walletTransactions.AdjustAsync(connection, transaction, corporationId, 10_000m, 0, 184,
                        "Test funding", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "test-funding");
                    await transaction.CommitAsync();
                }
                // The scheduled replay leaves a declined request alone: no charge is taken behind the corporation's back.
                await writer.ReplayPendingSkyhookAcquisitionsAsync(CancellationToken.None);
                Assert.Equal(11_000m, (await wallets.GetAsync(corporationId))!.Isk);
                // Asked again once funded, the same request goes through.
                var acquired = Assert.IsType<PyList>(await HostRpcAsync(front, open, 2, "sovMgr", "AcquireSkyhooks", request, new PyLong(initialGroupId)));
                Assert.Equal(acquiredSkyhookId, Assert.IsType<PyInt>(Assert.Single(acquired.Items)).Value);
                var afterRetry = await store.LoadTableAsync("sovereignty", createIfMissing: false);
                Assert.Equal("completed", Assert.Single(afterRetry["skyhookAcquisitionSettlements"]!.AsObject()).Value!["state"]!.GetValue<string>());
                Assert.Equal(corporationId, afterRetry["skyhooks"]![acquiredSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["corporationID"]!.GetValue<long>());
                Assert.True((await wallets.GetAsync(corporationId))!.Isk < 11_000m);
                return;
            }

            var localStructures = Assert.IsType<PyList>(
                await HostRpcAsync(front, open, 1, "sovMgr", "GetSovStructuresInfoForLocalSolarSystem"));
            var structure = Assert.IsType<PyObject>(Assert.Single(localStructures.Items));
            Assert.Equal(new PyInt(hubId), WireField(structure, "itemID"));
            Assert.Equal(new PyInt(32226), WireField(structure, "typeID"));
            Assert.Equal(new PyInt(systemId), WireField(structure, "solarSystemID"));

            var remoteStructures = Assert.IsType<PyList>(
                await HostRpcAsync(front, open, 2, "sovMgr", "GetSovStructuresInfoForSolarSystem", new PyLong(systemId)));
            Assert.Single(remoteStructures.Items);

            var claim = Assert.IsType<PyObjectEx>(
                await HostRpcAsync(front, open, 3, "sovMgr", "GetSystemSovereigntyInfo", new PyLong(systemId)));
            Assert.Equal(new PyToken("sovereignty.data_types.SovClaimInfo"),
                Assert.IsType<PyTuple>(claim.Header).Items[0]);

            var hubInfo = Assert.IsType<PyObjectEx>(
                await HostRpcAsync(front, open, 4, "sovMgr", "GetInfrastructureHubInfo", new PyLong(systemId)));
            Assert.Equal(new PyToken("sovereignty.data_types.SovHubInfo"),
                Assert.IsType<PyTuple>(hubInfo.Header).Items[0]);

            Assert.Equal(new PyInt(initialGroupId),
                await HostRpcAsync(front, open, 5, "sovMgr", "GetSovHubFuelAccessGroup", new PyLong(systemId)));
            Assert.Same(PyBool.True,
                await HostRpcAsync(front, open, 6, "sovMgr", "IsOnLocalSovHubFuelAccessGroup"));
            Assert.Same(PyNone.Instance,
                await HostRpcAsync(front, open, 7, "sovMgr", "SetSovHubFuelAccessGroup", new PyLong(systemId), new PyLong(nextGroupId)));
            Assert.Equal(new PyInt(nextGroupId),
                await HostRpcAsync(front, open, 8, "sovMgr", "GetSovHubFuelAccessGroup", new PyLong(systemId)));
            Assert.Same(PyNone.Instance,
                await HostRpcAsync(front, open, 9, "sovMgr", "SetSovHubFuelAccessGroup", new PyLong(systemId), PyNone.Instance));
            Assert.Same(PyNone.Instance,
                await HostRpcAsync(front, open, 10, "sovMgr", "GetSovHubFuelAccessGroup", new PyLong(systemId)));
            Assert.Same(PyNone.Instance,
                await HostRpcAsync(front, open, 11, "sovMgr", "SetSovHubFuelAccessGroup", new PyLong(systemId), new PyLong(initialGroupId)));

            Assert.Equal(new PyList([new PyInt(destroyedSkyhookId)]),
                await HostRpcAsync(front, open, 12, "sovMgr", "DestroySkyhooks",
                    new PyList([new PyLong(destroyedSkyhookId), new PyLong(alliedSkyhookId)])));
            Assert.Empty(Assert.IsType<PyList>(await HostRpcAsync(front, open, 15, "sovMgr", "AcquireSkyhooks",
                new PyList([new PyLong(alliedSkyhookId)]), new PyLong(initialGroupId))).Items);
            Assert.Equal(new PyList([new PyInt(acquiredSkyhookId)]),
                await HostRpcAsync(front, open, 13, "sovMgr", "AcquireSkyhooks",
                    new PyList([new PyLong(acquiredSkyhookId)]), new PyLong(initialGroupId)));
            Assert.Equal(new PyList([new PyInt(acquiredSkyhookId)]),
                await HostRpcAsync(front, open, 14, "sovMgr", "AcquireSkyhooks",
                    new PyList([new PyLong(acquiredSkyhookId)]), new PyLong(initialGroupId)));

            var persisted = await store.LoadTableAsync("sovereignty", createIfMissing: false);
            Assert.True(persisted["systems"]![systemId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["fuelAccessGroupID"]!.GetValue<long>() == initialGroupId);
            Assert.True(persisted["skyhooks"]![destroyedSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["destroyed"]!.GetValue<bool>());
            Assert.False(persisted["skyhooks"]![destroyedSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["productionActive"]!.GetValue<bool>());
            var allied = persisted["skyhooks"]![alliedSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!;
            Assert.True(allied["productionActive"]!.GetValue<bool>());
            Assert.Equal(corporationId + 2, allied["corporationID"]!.GetValue<long>());
            Assert.Equal(corporationId, persisted["skyhooks"]![acquiredSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["corporationID"]!.GetValue<long>());
            Assert.Equal(initialGroupId, persisted["skyhooks"]![acquiredSkyhookId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["accessListID"]!.GetValue<long>());
            Assert.Equal("completed", Assert.Single(persisted["skyhookAcquisitionSettlements"]!.AsObject().Select(entry => entry.Value!.AsObject()))["state"]!.GetValue<string>());
            Assert.Equal(9_998_750m, (await wallets.GetAsync(corporationId))!.Isk);
            Assert.Equal(-1_250m, await wallets.LastIskChangeAsync(corporationId));
            Assert.Same(PyNone.Instance,
                await HostRpcAsync(front, open, 15, "sovMgr", "GetSystemSovereigntyInfo", new PyLong(systemId + 1)));
            Assert.Same(PyNone.Instance,
                await HostRpcAsync(front, open, 16, "sovMgr", "GetInfrastructureHubInfo", new PyLong(systemId + 1)));
            Assert.Equal(new PyList([]),
                await HostRpcAsync(front, open, 17, "sovMgr", "GetSovStructuresInfoForSolarSystem", new PyLong(systemId + 1)));
            Assert.Same(PyNone.Instance,
                await HostRpcAsync(front, open, 18, "sovMgr", "GetSovHubFuelAccessGroup", new PyLong(systemId + 1)));
        }
        finally
        {
            if (cache is not null) await cache.DisposeAsync();
            if (owner is not null) await owner.DisposeAsync();
            await store.DisposeAsync();
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{storeSchema}\" CASCADE; DROP SCHEMA IF EXISTS \"{walletSchema}\" CASCADE",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static JsonObject AccessGroup(long memberId) => new()
    {
        ["creatorID"] = memberId,
        ["members"] = new JsonArray
        {
            new JsonObject { ["memberID"] = memberId, ["membershipType"] = 0 },
        },
    };
}
