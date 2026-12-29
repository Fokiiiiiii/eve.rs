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

internal sealed partial class CharacterServicesComposition
{
    private Eve.Services.Corporations.AllianceMaintenanceBillWorker? allianceMaintenanceBillWorker;
    private Eve.Services.Market.MarketExpiryWorker marketExpiry = default!;


    private async Task CorporationMigrations()
    {
        // Codex-owned corporation registration; keep combat/NPC construction in its own block below.
        corporationSchema = Env("EVE_CORPORATIONS_SCHEMA", Eve.Corporations.CorporationStore.DefaultSchema);
        await Eve.Corporations.CorporationStore.MigrateAsync(source, corporationSchema);
        await Eve.Corporations.CorporationOfficeStore.MigrateAsync(source, corporationSchema);
        corporationOfficeStore = new Eve.Corporations.CorporationOfficeStore(source, corporationSchema, foundations.Events);
    }

    async Task SetCorporationBlueprintLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long corporationId,
        long itemId,
        long typeId,
        long locationId,
        bool locked,
        CancellationToken cancellationToken)
    {
        var item = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        var type = item is null ? null : await itemTypes.GetAsync(item.TypeId, cancellationToken);
        var locationMatches = item is not null && item.LocationId == locationId;
        if (item is not null && !locationMatches && item.OwnerId == corporationId &&
            Eve.Inventory.ItemFlags.IsCorporationHangar(item.Flag))
        {
            locationMatches = (await corporationOfficeStore.ForCorporationAsync(corporationId, cancellationToken))
                .Any(office => office.HoldsLocation(locationId) && office.HoldsLocation(item.LocationId));
        }
        if (item is null || item.OwnerId != corporationId || item.TypeId != typeId ||
            !locationMatches || !Eve.Inventory.ItemFlags.IsCorporationHangar(item.Flag) ||
            !IsLockableBlueprint(item,type))
            throw new Eve.Corporations.CorporationError("CORPORATION_VOTE_BLUEPRINT_NOT_LOCKABLE");
        await items.SetBlueprintLockedAsync(connection, transaction, corporationId, itemId, locked, cancellationToken);
    }

    internal static bool IsLockableBlueprint(Eve.Inventory.Item item,Eve.Inventory.ItemType? type) =>
        item.Singleton && !item.BlueprintCopy && type?.CategoryId == 9;

    private async Task CorporationStores()
    {
        corporations = new Eve.Corporations.CorporationStore(source, characters, wallets, economyWallets, skills, now, corporationSchema,
            setBlueprintLock: SetCorporationBlueprintLockAsync, sde: sde, events: foundations.Events);
        items.LockedItemRelocated = async (connection, transaction, item, locationId, flag, keepsLock, token) =>
        {
            await corporations.LockedItemRelocatedAsync(connection, transaction, item.Id, locationId, keepsLock, token);
            if (keepsLock && industryReady is { } jobs)
                await jobs.BlueprintRelocatedAsync(connection, transaction, item.Id, locationId, flag, token);
        };
        corporations.ItemLockChanged += change => Eve.Services.Corporations.ItemLockingService.NotifyChanged(characterSessions, change);
        corporations.VoteCaseResolved += (corporationId, voteCaseId) =>
            Eve.Services.Corporations.VoteManagerService.NotifyResolved(characterSessions, corporationId, voteCaseId);
        corporationLogin = new Eve.Services.Corporations.CorporationLoginHook(corporations, characters, WarFactionSessionOfAsync, characterSessions);
        corporations.CeoVoteResolved += async (corporationId, change) =>
        {
            try
            {
                await Eve.Services.Corporations.VoteManagerService.NotifyCeoVoteResolvedAsync(
                    characterSessions, corporationLogin, corporationId, change);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"eve-host: CEO vote session refresh failed: {error.GetType().Name}");
            }
        };
        await corporations.SeedNpcAsync(sde);
        foundations.Scheduler.Register("corporation.pending-kicks",
            async (_, token) => await corporationLogin.ReconcilePendingKicksAsync(token));
        await foundations.Scheduler.EnsureRecurringAsync("corporation.pending-kicks", "reconcile", TimeSpan.FromSeconds(10));
        foundations.Scheduler.Register("corporation.votes.resolve",
            async (_, token) => await corporations.ResolveAllExpiredVotesAsync(token));
        await foundations.Scheduler.EnsureRecurringAsync(
            "corporation.votes.resolve", "resolve", TimeSpan.FromMinutes(1));
        marketSchema = Env("EVE_MARKET_SCHEMA", Eve.Market.MarketStore.DefaultSchema);
        await Eve.Market.MarketStore.MigrateAsync(source, marketSchema);
        market = new Eve.Market.MarketStore(source, marketSchema);
        await AdjustedPriceCacheSetupAsync();
        marketCatalog = await Eve.Market.MarketCatalog.LoadAsync(sde);
    }

    private async Task MarketSeed()
    {
        if (Env("EVE_MARKET_SEED", "auto") is "skip" or "off")
        {
            // CI and development: no fetch from CCP's ESI (minutes, and a load on it); the market starts with no NPC orders
            Console.Error.WriteLine("eve-host: native market v4 seed skipped (EVE_MARKET_SEED=skip)");
        }
        else if (!await market.HasSeedV4Async(build))
        {
            var typeIds = (await sde.ReadTypeSummariesAsync()).Where(type => type.TypeId > 0).Select(type => (long)type.TypeId).ToHashSet();
            var npcStationIds = stations.All.Select(station => station.Id).ToHashSet();
            var regionIds = stations.All.Select(station => (long)station.RegionId).Distinct().ToArray();
            var snapshotPath = Path.Combine(Path.GetTempPath(), $"eve.rs-market-seed-v4-{Guid.NewGuid():N}.jsonl");
            try
            {
                await using var snapshotFile = new FileStream(snapshotPath, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var esi = new HttpClient();
                var captured = await Eve.Market.MarketSeedV4.CaptureAsync(
                    esi, snapshotFile, regionIds, typeIds, npcStationIds, build, DateTimeOffset.FromUnixTimeMilliseconds(now()));
                await snapshotFile.FlushAsync();
                snapshotFile.Position = 0;
                var fingerprint = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(snapshotFile)).ToLowerInvariant();
                snapshotFile.Position = 0;
                var snapshot = Eve.Market.MarketSeedV4.Read(snapshotFile);
                var imported = await market.SeedNpcV4Async(
                    Eve.Market.MarketSeedV4.ToSeedsAsync(snapshot.Orders, stations),
                    fingerprint, checked((int)build), captured.CapturedAtUtc.ToUnixTimeMilliseconds(), now);
                if (imported == 0)
                {
                    Console.Error.WriteLine("eve-host: matching market v4 seed was imported by another host instance");
                }
                else
                {
                    var verified = await snapshot.Completion;
                    if (verified.RetainedOrderCount != captured.RetainedOrderCount || imported != captured.RetainedOrderCount)
                        throw new InvalidDataException("Market Seed v4 snapshot/import counts do not match.");
                    Console.Error.WriteLine($"eve-host: native market v4 seeded {imported} TQ NPC-station orders");
                }
            }
            finally
            {
                if (File.Exists(snapshotPath)) File.Delete(snapshotPath);
            }
        }
        else
        {
            Console.Error.WriteLine($"eve-host: native market v4 seed already loaded for SDE build {build}");
        }
        marketTopology = await Eve.Market.MarketTopology.LoadAsync(sde);
        marketTrading = new Eve.Market.MarketTrading(source, market, characters, corporations, skills, items, economyWallets, stations, marketTopology, now, new Eve.Services.Market.DurableExpiryJobs(foundations.Scheduler))
        {
            OnProblem = message => Console.Error.WriteLine($"eve-host: market: {message}"),
            OfficeStore = corporationOfficeStore,
            FactionWarfareUpgradeLevel = FactionWarfareUpgradeLevelAsync,
            WarFactionId = async (characterId, cancellationToken) => await WarFactionOfAsync(characterId, cancellationToken),
            StandingToward = (character, owner, token) => foundations.Relations.ValueAsync(
                Eve.Relations.RelationKinds.Standing.Name, owner, character, cancellationToken: token),
        };
        // M3: resting orders expire as durable jobs; the minute sweep and the restart reschedule are started with the market
        var marketNotifier = new Eve.Services.Market.MarketNotifier(economyWallets, characterSessions, items, itemTypes);
        // M8: the minute sweep runs the market's invariants (escrow, item custody, fill journal) and logs any mismatch
        marketExpiry = new Eve.Services.Market.MarketExpiryWorker(foundations.Scheduler, marketTrading, now, (receipt, _) => marketNotifier.PublishAsync(receipt),
            new Eve.Market.MarketReconciliation(source, marketSchema, walletSchema, inventorySchema),
            message => Console.Error.WriteLine($"eve-host: {message}"));
        await marketExpiry.StartAsync();
    }

    private Eve.Services.Corporations.AllianceSovereigntyTransferWorker? allianceSovereigntyTransferWorker;

    private async Task Alliances()
    {
        allianceAffiliationNotify = spaceSessions is null
            ? static (_, _) => Task.CompletedTask
            : spaceSessions.AffiliationChangedAsync;
        allianceDue = new Eve.Services.Corporations.AllianceApplicationDueWorker(
            corporations, characters, foundations.Scheduler, foundations.Relations, foundations.Events,
            allianceAffiliationNotify, characterSessions, ReadWarEligibilityAsync, ReadAllianceSovSnapshotAsync);
        await allianceDue.RegisterAsync();
        foundations.Events.Subscribe("corporation.alliance.capital.notify", [Eve.Corporations.CorporationStore.AllianceCapitalChangedTopic],
            (context, _) =>
            {
                var change = context.Event.Payload<Eve.Corporations.CorporationStore.AllianceCapitalChanged>()
                    ?? throw new InvalidOperationException("Alliance capital change event has no payload");
                context.AfterCommit(_ =>
                {
                    var data = Py.Tuple(Py.Number(change.AllianceId),
                        change.OldSystemId is { } previous ? Py.Number(previous) : PyNone.Instance,
                        change.NewSystemId is { } current ? Py.Number(current) : PyNone.Instance);
                    foreach (var session in characterSessions.All())
                        if (!session.IsClosed && session.CharacterId.HasValue)
                            session.SendNotification("OnCapitalSystemChanged", "clientID", data);
                    return Task.CompletedTask;
                });
                return Task.CompletedTask;
            });
        var capitalDue = new Eve.Services.Corporations.AllianceCapitalDueWorker(corporations,
            foundations.Scheduler, foundations.Events, ReadAllianceSovSnapshotAsync);
        await capitalDue.RegisterAsync();
        SubscribeWarEligibilityChanges(foundations.Events, structureStore, PrepareWarEligibilityNotificationAsync);
        var officeStore = new Eve.Corporations.CorporationOfficeStore(source, corporationSchema);
        var warInheritance = new Eve.Services.Corporations.AllianceWarInheritanceWorker(
            source, corporations, officeStore, foundations.Relations, foundations.Scheduler, now, characterSessions);
        await warInheritance.RegisterAsync();
        SubscribeWarInbox();
        warInheritance.SubscribeToHeadquartersLoss(foundations.Events, NotifyWarOwnersAsync);
        foundations.Events.Subscribe("war.headquarters.structure-removal", [Eve.Structures.StructureTimers.StateChangedTopic],
            async (context, token) =>
            {
                var change = context.Event.Payload<Eve.Structures.StructureStateChanged>();
                if (change?.Removal is not ("destroyed" or "unanchored")) return;
                var structure = await structureStore.GetAsync(context.Connection, context.Transaction,
                    change.StructureId, false, token);
                await warInheritance.HandleHeadquartersLossAsync(context, change.StructureId,
                    structure?.Name ?? change.StructureId.ToString(System.Globalization.CultureInfo.InvariantCulture), token);
            });
        allianceSovereigntyTransferWorker = new Eve.Services.Corporations.AllianceSovereigntyTransferWorker(
            corporations, foundations.Scheduler, now);
        await allianceSovereigntyTransferWorker.RegisterAsync();
        var maintenance = new Eve.Services.Corporations.AllianceMaintenanceBillWorker(
            corporations, officeStore, foundations.Scheduler, now);
        maintenance.NextDowntimeAtMs = at => DailyGoals.DailyGoalCatalog.PeriodAt(at).UntilMs;
        maintenance.CharacterSessions = characterSessions;
        maintenance.InheritAllianceWarsForClosureAsync = warInheritance.InheritForAllianceClosureAsync;
        maintenance.EndAllianceWarsAtClosureAsync = warInheritance.EndAllianceWarsAsync;
        allianceMaintenanceBillWorker = maintenance;
        await maintenance.RegisterAsync();
        allianceRegistry = new Eve.Services.Corporations.AllianceRegistryService(
            corporations, characters, now,
            scheduleAllianceApplication: allianceDue.ScheduleAcceptedAsync,
            wakeAllianceApplicationScheduler: allianceDue.Wake,
            relations: foundations.Relations,
            characterSessions: characterSessions,
            readSovSnapshot: ReadAllianceSovSnapshotAsync,
            readStaticOwners: ReadAllianceStaticOwnersAsync,
            validateWarHQ: (call, ownerId, structureId, token) =>
                structureDirectoryReadModel.IsValidWarHQAsync(call, ownerId, structureId, token),
            readWarEligibility: ReadWarEligibilityBatchAsync);
    }

    private async Task<Eve.Services.Corporations.AllianceSovSnapshot?> ReadAllianceSovSnapshotAsync(
        long allianceId,CancellationToken token)
    {
        var snapshot = await sovereigntyReadModel.ReadSnapshotAsync(token);
        var claims = snapshot.ClaimsBySolarSystemId.ToDictionary(
            pair => pair.Key,pair => pair.Value.AllianceId);
        var hubs = snapshot.HubsBySolarSystemId.ToDictionary(
            pair => pair.Key,pair => (pair.Value.AllianceId,pair.Value.HubId));
        var claimStructures = snapshot.ClaimsBySolarSystemId.ToDictionary(
            pair => pair.Key,pair => pair.Value.ClaimStructureId);
        var structures = snapshot.StructuresBySolarSystemId.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<Eve.Services.Corporations.AllianceSovStructure>)[.. pair.Value.Select(structure =>
            {
                var claim = snapshot.ClaimsBySolarSystemId.GetValueOrDefault(pair.Key);
                var hub = snapshot.HubsBySolarSystemId.GetValueOrDefault(pair.Key);
                return new Eve.Services.Corporations.AllianceSovStructure(
                    structure.ItemId,
                    structure.SolarSystemId,
                    structure.CorporationId ?? claim?.CorporationId ?? hub?.CorporationId,
                    structure.AllianceId ?? claim?.AllianceId ?? hub?.AllianceId,
                    structure.CampaignEventType,
                    structure.CampaignStartTimeFileTime,
                    structure.CampaignScoresByTeam,
                    structure.VulnerableStartTimeFileTime,
                    structure.VulnerableEndTimeFileTime,
                    structure.DefenseMultiplier);
            })]);
        var now = corporations.VoteNowFiletime;
        var nextVulnerability = snapshot.StructuresBySolarSystemId.Values
            .SelectMany(structures => structures)
            .Where(structure => structure.AllianceId == allianceId &&
                structure.VulnerableEndTimeFileTime is { } end && end > now)
            .Select(structure => structure.VulnerableEndTimeFileTime!.Value)
            .DefaultIfEmpty(0)
            .Min();
        return new Eve.Services.Corporations.AllianceSovSnapshot(
            claims,hubs,nextVulnerability > 0 ? nextVulnerability : null)
        {
            ClaimStructureIdsBySolarSystemId = claimStructures,
            StructuresBySolarSystemId = structures
        };
    }

    private async Task<IReadOnlyDictionary<long,Eve.Services.Corporations.AllianceOwnerLookupRecord>>
        ReadAllianceStaticOwnersAsync(IReadOnlyList<long> ownerIds, CancellationToken token)
    {
        if (ownerIds.Count == 0)
            return new Dictionary<long,Eve.Services.Corporations.AllianceOwnerLookupRecord>();
        var reader = new Eve.Sde.SdeReader(source);
        var result = new Dictionary<long,Eve.Services.Corporations.AllianceOwnerLookupRecord>();
        foreach (var row in await reader.ReadAsync("npcCharacters", ownerIds, token))
        {
            var name = row.Doc.TryGetProperty("name", out var nameValue)
                ? Eve.Sde.SdeReader.English(nameValue)
                : "";
            if (string.IsNullOrWhiteSpace(name)) continue;
            var gender = row.Doc.TryGetProperty("gender", out var genderValue) &&
                genderValue.ValueKind == System.Text.Json.JsonValueKind.True ? 1 : 0;
            result[row.Key] = new(row.Key, name,
                Eve.Services.Corporations.EveOwnerTypeIds.Character, gender);
        }
        foreach (var row in await reader.ReadAsync("factions", ownerIds, token))
        {
            var name = row.Doc.TryGetProperty("name", out var nameValue)
                ? Eve.Sde.SdeReader.English(nameValue)
                : "";
            if (string.IsNullOrWhiteSpace(name)) continue;
            result[row.Key] = new(row.Key, name, Eve.Services.Corporations.EveOwnerTypeIds.Faction, 0);
        }
        return result;
    }

    private async Task CorporationOffices()
    {
        var structureOffices = new StructureOfficeSites(source, structureStore, structureDirectoryReadModel, structureAssetSafetyReadModel, foundations.Scheduler);
        officeManager = new Eve.Services.Corporations.OfficeManagerService(
            corporationOfficeStore, corporations, characters, items,
            economyWallets,
            id => stations.Get(id) is { } station
                ? new Eve.Corporations.CorporationOfficeStation(
                    station.Id, station.TypeId, station.OwnerId, station.SolarSystemId, station.Security)
                : null,
            now,
            structureOffices,
            characterSessions,
            itemTypes);

        corporationOfficeStore.RenewalRentSource = structureOffices.RenewalRentAsync;
        var rentDue = new StructureOfficeRentDue(source, corporationOfficeStore, economyWallets, foundations.Scheduler, foundations.Events, structureOffices,
            items, characters, notificationMailbox ?? throw new InvalidOperationException("The notifications mailbox is wired before the offices."),
            characterSessions);
        rentDue.Register();
        rentDue.SubscribeClosures();
        await rentDue.EnsureOverdueAsync();

        await rentDue.CreditStationBillsAsync(id => stations.Get(id) is { } station ? (long?)station.OwnerId : null);
        skinCosmeticsCatalog = await ShipCosmeticsCatalog.LoadAsync(sde);
    }
}
