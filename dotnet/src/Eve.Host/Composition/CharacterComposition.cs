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
    private const string ExpertSystemLapsedTopic = "skills.expert-system.lapsed";
    private sealed record ExpertSystemLapsed(long CharacterId, int TypeId, long ExpiresAtMs);

    private async Task ItemMutationsOmegaTraining()
    {
        // the abyssal mutation authority (ADR 0016): the mutaplasmid catalog of the static data, the item store and its provenance, the event bus
        itemMutations = new Eve.Inventory.Mutation.ItemMutationService(
            source, items, items.Mutations, await Eve.Inventory.Mutation.MutatorCatalog.LoadAsync(sde), dogma, new BusItemMutationEvents(foundations.Events), now);
        learningBonus = new PilotLearningBonus(dogma, characters, items, skills, now);
        expertSystems = new ExpertSystems(await ExpertSystemCatalog.LoadAsync(sde), new PgExpertSystemStore(source, skillsSchema), now);
        training = new CharacterTraining(
            source, skillCatalog, skills, new PgTrainingStore(source, skillsSchema),
            new TrainingSettings
            {
                Speed = double.Parse(Env("EVE_SKILL_TRAINING_SPEED", "1"), System.Globalization.CultureInfo.InvariantCulture),
                HasOmega = account => omega.Resolve(new PyInt(account)).HasLicense,
                HasOmegaAt = (account, atFileTime) => omega.StoredExpiry(new PyInt(account)) > atFileTime,
                OmegaTrainingHistory = account => omega.TrainingHistory(new PyInt(account))
                    .Select(frame => new TrainingEntitlementFrame(frame.FromFileTime, frame.ExpiryFileTime)).ToArray(),
                // each running extra queue (Multiple Character Training) lets one more of the account's characters train
                AdditionalTrainingSlots = account => accounts.ActiveTrainingSlotCount(checked((uint)account), DateTimeOffset.FromUnixTimeMilliseconds(now())),
                Attribute = skills.LearningAttribute,
                // implants and active boosters add to the learning attributes the rate reads (dogma's modifiers)
                LearningBonus = (character, attribute) => learningBonus.Of(character, attribute),
                LearningBonusAt = (character, attribute, atFileTime) => learningBonus.At(character, attribute, atFileTime),
                RateBoundaries = (character, account, start, end) =>
                {
                    _ = account;
                    return learningBonus.BoundariesBetween(character, start, end);
                },
                RefreshLearningBonus = (character, token) => learningBonus.RefreshAsync(character, token),
                RefreshLearningBonusAt = (character, atFileTime, token) => learningBonus.RefreshAtAsync(character, atFileTime, token),
            },
            now);
        pilotImplants = new PilotImplants(source, dogma, characters, items, skills, training,
            accountId => omega.Resolve(new PyInt(accountId)).HasLicense);
    }

        static bool ContactWatchlisted(JsonNode? node)
        {
            if (node is not JsonValue value)
                return false;
            return value.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => double.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && number != 0,
                JsonValueKind.String => value.GetValue<string>() is "1" or "true",
                _ => false,
            };
        }

        ValueTask<IReadOnlyCollection<long>> ReadWatchlistAsync(long characterId, CancellationToken cancellationToken) =>
            ReadWatchlistAsync(characterId, cancellationToken, mailCache.Read, mailStore.ReadRowAsync);

        internal static async ValueTask<IReadOnlyCollection<long>> ReadWatchlistAsync(long characterId, CancellationToken cancellationToken,
            Func<string, string, ReadResult> readCache, Func<string, string, CancellationToken, Task<string?>> readRow)
        {
            var keyId = characterId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var cached = readCache("characters", $"/{keyId}/personalContacts");
            var contacts = cached.Data;
            if (cached.ErrorMsg == "TABLE_NOT_FOUND")
            {
                var json = await readRow("characters", keyId, cancellationToken);
                contacts = json is not null && JsonNode.Parse(json) is JsonObject row ? row["personalContacts"] : null;
            }
            var ids = new HashSet<long>();
            if (contacts is JsonObject byId)
            {
                foreach (var (key, value) in byId)
                {
                    if (value is JsonObject row && ContactWatchlisted(row["inWatchlist"]))
                    {
                        var id = long.TryParse(row["contactID"]?.ToString(), System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture, out var storedId) ? storedId :
                            long.TryParse(key, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var keyedId) ? keyedId : 0;
                        if (id > 0) ids.Add(id);
                    }
                }
            }
            else if (contacts is JsonArray rows)
            {
                foreach (var row in rows.OfType<JsonObject>())
                {
                    if (ContactWatchlisted(row["inWatchlist"]) &&
                        long.TryParse(row["contactID"]?.ToString(), System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0)
                        ids.Add(id);
                }
            }
            return ids;
        }

    private Task PrepareCharacterHelpers()
    {
            // The service re-reads saved contacts for both sides of its mutual-watchlist check.
        // the combat timers and flags: kept in crimewatch's schema, told to the clients as they change (Eve.Services.Crimewatch)
        securityStatusOf = (id, token) => foundations.Relations.ValueAsync(Eve.Relations.RelationKinds.SecurityStatus.Name, id, Eve.Relations.RelationStore.World, 0, null, null, token);
        return Task.CompletedTask;
    }

    private async Task TrainingSkillsAndCreation()
    {
        announcer = new TrainingAnnouncer(training, skillCatalog, characterSessions, dogmaSync, now, localTimers: foundations.LocalTimers)
        {
            ExpertSystems = expertSystems,
        };
        announcer.Attach();
        multipleTrainingExpiry = new MultipleTrainingSlotExpiry(
            foundations.Scheduler, training, announcer, characterSessions,
            async (accountId, token) => [.. (await characters.ForAccountAsync(checked((int)accountId), token)).Select(c => c.Id)],
            async (accountId, token) =>
            {
                if (accounts is not Eve.Identity.PgAccountDirectory pgAccounts)
                    return Array.Empty<(long AccountId, DateTimeOffset EndsAt)>();
                if (accountId is { } id)
                    return (await pgAccounts.TrainingSlotsAsync(checked((uint)id), token))
                        .Values.Select(endsAt => (id, endsAt)).ToArray();
                return (await pgAccounts.TrainingSlotExpiriesAsync(token))
                    .Select(slot => (AccountId: (long)slot.AccountId, slot.EndsAt))
                    .ToArray();
            });
        multipleTrainingExpiry.Register();
        await multipleTrainingExpiry.ReconcileSavedSlotsAsync(CancellationToken.None);
        readAugmentations = SkillHandlerService.CreateAugmentationReader(items, dogma, skills, now);
        await mailStore.EnsureTableAsync("skillTradingState");
        skillHandler = new SkillHandlerService(
            skills, skillCatalog, training, characters, items, dogma, announcer, now, readAugmentations,
            walletTransactions: economyWallets,
            isAlphaClone: accountId => !omega.Resolve(new PyInt(accountId)).HasLicense,
            expertSystems: clusterOptions.ExpertSystemsEnabled ? expertSystems : null,
            skillPurchaseEnabled: clusterOptions.SkillPurchaseEnabled)
        {
            NonDiminishingInjections = (connection, transaction, character, quantity, token) =>
                PersistenceCharacterRpcReadModel.UseNonDiminishingInjectionsAsync(
                    mailStore, mailStoreOwner.Fence, connection, transaction, character, quantity, token),
        };
        foundations.Events.Subscribe("skills.expert-system.lapse-inbox", [ExpertSystemLapsedTopic], async (context, token) =>
        {
            var lapse = context.Event.Payload<ExpertSystemLapsed>()!;
            await notificationMailbox!.WriteNotificationsAsync(0, 253, 4, [lapse.CharacterId],
                $"expert-expired:{lapse.TypeId}:{lapse.ExpiresAtMs}", new JsonObject { ["typeID"] = lapse.TypeId }, token, context);
        });
        expertSystemMgr = new Eve.Services.Skills.ExpertSystemMgrService(expertSystems, skills, skillCatalog, items, source, characterSessions, dogmaSync, dogma,
            async (connection, transaction, characterId, typeId, expiresAtMs, token) =>
            {
                await foundations.Events.PublishOnceInTransactionAsync(connection, transaction, ExpertSystemLapsedTopic,
                    new ExpertSystemLapsed(characterId, typeId, expiresAtMs), $"{characterId}:{typeId}:{expiresAtMs}", token);
            }, expertSystemsEnabled: clusterOptions.ExpertSystemsEnabled);
        // a skill booster ends at its expiry: a durable job per activation (SkillBoosterLapse)
        boosterLapse = new Eve.Services.Skills.SkillBoosterLapse(foundations.Scheduler, skills, items, source, training, announcer, characters, characterSessions, now);
        skillHandler.BoosterLapse = boosterLapse;
        boosterLapse.Register();
        // installed expert systems lapse on their own: the expiry runs as a recurring job of the durable scheduler
        foundations.Scheduler.Register("skills.expert-systems.expire", async (_, token) => await expertSystemMgr.ExpireDueAsync(token));
        await foundations.Scheduler.EnsureRecurringAsync("skills.expert-systems.expire", "expire", TimeSpan.FromSeconds(10));
        startingWallet = new StartingWallet(
            decimal.Parse(Env("EVE_START_ISK", "100000"), System.Globalization.CultureInfo.InvariantCulture),
            long.Parse(Env("EVE_START_PLEX", "2222"), System.Globalization.CultureInfo.InvariantCulture));
        Console.Error.WriteLine($"eve-host: characters in PostgreSQL, schemas {characterSchema}, {inventorySchema}, {skillsSchema} and {walletSchema}; {stations.Count} stations; dogma of {dogma.AttributeCount} attributes and {dogma.EffectCount} effects; static data build {build}; new characters start at {(startStation is { } id ? $"station {id}" : "their school's headquarters")}");
        creation = new CharacterCreation(
            source, characters, items, skills, skillCatalog, wallets, startingWallet, catalog, modules,
            newCharacterExperienceMode == "tutorial", newCharacterExperienceMode,
            (connection, transaction, characterId, corporationId, token) => foundations.Relations.SetAsync(
                connection, transaction, Eve.Relations.RelationKinds.CorporationMember.Name, characterId, corporationId, 1,
                "corporation membership", cancellationToken: token));
    }

    /// <summary>The login milestone: its progress in the characters schema, its timer in this process. One instance serves the entry hook and the service.</summary>
    private MilestoneMgrService? milestoneMgr;
    private MilestoneMgrService MilestoneManager => milestoneMgr ??= new MilestoneMgrService(
        new Eve.Characters.LoginMilestoneStore(source, characterSchema, economyWallets),
        foundations.LocalTimers, now, milestoneElapsedMs ?? (() => Environment.TickCount64));

    /// <summary>The achievement tracker of each character (the characters schema).</summary>
    private Eve.Services.Skills.SkillBoosterLapse boosterLapse = default!;
    private AchievementTrackerStore? achievementTracker;
    private AchievementTrackerStore AchievementTracker => achievementTracker ??= new AchievementTrackerStore(source, characterSchema);

    /// <summary>The Project Discovery tutorial of each character (the characters schema).</summary>
    private Eve.Characters.ProjectDiscoveryTutorialStore? projectDiscoveryTutorials;
    private Eve.Characters.ProjectDiscoveryTutorialStore ProjectDiscoveryTutorials => projectDiscoveryTutorials ??= new Eve.Characters.ProjectDiscoveryTutorialStore(source, characterSchema);

    private Eve.Characters.ProjectDiscoveryTaskPinStore? projectDiscoveryTaskPins;
    private Eve.Characters.ProjectDiscoveryTaskPinStore ProjectDiscoveryTaskPins => projectDiscoveryTaskPins ??= new Eve.Characters.ProjectDiscoveryTaskPinStore(source, characterSchema);

    /// <summary>The tutorial the client's Project Discovery reads: a character with no stored tutorial has not started (the service default).</summary>
    private async ValueTask<ProjectDiscoveryPlayerState?> ReadProjectDiscoveryStateAsync(long characterId, CancellationToken cancellationToken)
    {
        var tutorial = await ProjectDiscoveryTutorials.ReadAsync(characterId, cancellationToken);
        var xp = await ProjectDiscoveryTutorials.ReadExperienceAsync(characterId, cancellationToken);
        var analysisKredits = await ProjectDiscoveryTutorials.ReadAnalysisKreditsAsync(characterId, cancellationToken);
        var rank = Math.Floor((1 + Math.Sqrt(1 + xp / 12.5)) / 2);
        return tutorial is null && xp == 0 && analysisKredits == 0 ? null : new ProjectDiscoveryPlayerState(Rank: rank, Experience: xp, AnalysisKredits: analysisKredits, FinishedTutorial: tutorial?.Finished ?? false, TutorialLevel: tutorial?.Level ?? 0);
    }

    private async ValueTask<ProjectDiscoveryPlayerState?> TransitionProjectDiscoveryTutorialAsync(long characterId, string action, CancellationToken cancellationToken)
    {
        var tutorial = await ProjectDiscoveryTutorials.TransitionAsync(characterId, action, now(), cancellationToken);
        var xp = await ProjectDiscoveryTutorials.ReadExperienceAsync(characterId, cancellationToken);
        var analysisKredits = await ProjectDiscoveryTutorials.ReadAnalysisKreditsAsync(characterId, cancellationToken);
        return new ProjectDiscoveryPlayerState(Rank: Math.Floor((1 + Math.Sqrt(1 + xp / 12.5)) / 2), Experience: xp, AnalysisKredits: analysisKredits, FinishedTutorial: tutorial.Finished, TutorialLevel: tutorial.Level);
    }

    private ValueTask FixProjectDiscoveryTaskIdAsync(long characterId, long? taskId, CancellationToken cancellationToken) =>
        new(ProjectDiscoveryTaskPins.SetAsync(characterId, taskId, now(), cancellationToken));

    private async Task EconomyAndInsurance()
    {
        economyWallets = new WalletTransactions(source, walletSchema);
        economyAnnouncer = new WalletAnnouncer(economyWallets, characterSessions);
        loyaltyPoints = new LoyaltyPointStore(source, walletSchema, foundations.Events);
        // the loyalty store offers: ESI's official offers, refreshed daily; EVE_LP_STORE_SEED=skip answers what is stored and calls nothing
        lpStoreCache = new Eve.Wallet.LpStoreOfferCache(
            new Eve.Wallet.LpStoreOfferStore(source, walletSchema),
            Env("EVE_LP_STORE_SEED", "auto") == "skip" ? null : new Eve.Wallet.EsiLpStoreOffers(lpStoreHttp, Eve.Wallet.EsiLpStoreOffers.DefaultBase),
            () => DateTimeOffset.UtcNow,
            message => Console.Error.WriteLine($"eve-host: lp store: {message}"));
        lpStorePurchases = new Eve.Services.Wallet.LpStorePurchases(source, walletSchema, economyWallets, loyaltyPoints, items,
            (typeId, token) => itemTypes.GetAsync(typeId, token), lpStoreCache, progress: ProjectDiscoveryTutorials)
        {
            GrantEmblem = shipLogos is { } logos ? PurchaseShipEmblem(logos) : null,
        };
        loyaltyAnnouncer = new LoyaltyPointAnnouncer(loyaltyPoints, characterSessions);
        dailyGoals = new DailyGoals.DailyGoalService(source, characterSchema, DailyGoals.DailyGoalCatalog.FromSetting(Env("EVE_DAILY_GOAL_MONTHLY_ITEM_REWARDS", "")), now, characters,
            economyWallets, loyaltyPoints, skills, items, itemTypes, characterSessions, account => omega.Resolve(new PyInt(account)).HasLicense,
            message => Console.Error.WriteLine($"eve-host: {message}"))
        {
            Notify = (character, notice, goal, progress) => PublicGateway.DailyGoalGateway.Publish(notices, character, notice, goal, progress),
        };
        TellNewDay();
        // the clients read their goals again when the day of the goals changes
        void TellNewDay() => foundations.LocalTimers.Set("daily-goals.new-day", TimeSpan.FromMilliseconds(DailyGoals.DailyGoalCatalog.PeriodAt(now()).UntilMs - now()), async () =>
        {
            TellNewDay();
            foreach (var character in characterSessions.CharacterIds())
                await PublicGateway.DailyGoalGateway.PublishNewDayAsync(notices, dailyGoals, character);
        });
        insuranceReadModel = new PersistenceInsuranceReadModel(source, mailStore, itemTypes);
        var insuranceNotices = new InsuranceContractNotifications(foundations.Scheduler);
        insuranceWriteModel = new PersistenceInsuranceWriteModel(
            source, items, mailStore, mailStoreOwner.Fence, economyWallets, insuranceReadModel,
            (recipientId, shipId, amount, defaultPayout, lossId, token) =>
                mailSendWriter.WriteInsurancePayoutNotificationAsync(
                    recipientId, shipId, amount, defaultPayout, lossId, token),
            now, corporationOfficeStore, insuranceNotices);
        items.ShipInsuranceInvalidator = insuranceWriteModel;
        await insuranceWriteModel.MigrateLegacyRowsAsync();
        InsuranceSettlementJob.Register(foundations.Scheduler, insuranceWriteModel.SettleDurableLossAsync);
        // the mail writer is composed later: read it when a notice is delivered
        insuranceNotices.Register(insuranceWriteModel.QueueExpiredNoticeAsync,
            (notice, token) => mailSendWriter.WriteInsuranceContractNotificationAsync(notice, token));
        insuranceService = new Eve.Services.Core.InsuranceService(
            insuranceReadModel, now, insuranceWriteModel,
            async (characterId, corporationId, cancellationToken) =>
                await corporations.HasRoleAsync(characterId, corporationId,
                    Eve.Corporations.CorporationRoles.Accountant, cancellationToken) ||
                await corporations.HasRoleAsync(characterId, corporationId,
                    Eve.Corporations.CorporationRoles.JuniorAccountant, cancellationToken));
        storeRuntime = new PersistenceNewEdenStoreRuntime(
            source, mailStore, mailStoreOwner.Fence, wallets, characters, items, skills, itemTypes,
            characterSessions, now, accounts,
            (typeName, payload, accountId) => notices.Publish(typeName, payload, account: accountId));
        // a slot's end pauses the queues it no longer covers: the job is scheduled with the grant (multipleTrainingExpiry is set by TrainingSkillsAndCreation)
        storeRuntime.ScheduleSlotExpiry = (connection, transaction, accountId, endsAt, token) =>
            multipleTrainingExpiry.ScheduleAsync(connection, transaction, accountId, endsAt, token);
    }

    private async Task CharacterEntryHooks()
    {
        publicQaSlashService = null;
        jumpCloneSpace.CloneDeletedNotification = mailSendWriter.WriteJumpCloneDeletedNotificationAsync;
        foundations.Events.Subscribe("character.jump_clone_loss_notice", [CloneLostTopic], async (context, token) =>
        {
            var loss = context.Event.Payload<CloneLoss>()!;
            await notificationMailbox!.WriteNotificationsAsync(loss.DestroyerId, loss.CharacterId == loss.DestroyerId ? 56 : 57,
                4, [loss.CharacterId], $"jump-clone-deleted:{loss.CharacterId}:{loss.CloneId}",
                PersistenceMailSendHostAdapter.CloneData(loss.CharacterId, loss.DestroyerId, loss.ImplantTypeIds), token, context);
            context.AfterCommit(_ =>
            {
                if (loss.StructureId > 0 && characterSessions.Of(loss.CharacterId) is { } session)
                {
                    session.SendNotification("OnJumpCloneCacheInvalidated", "clientID");
                    session.SendNotification("OnStationJumpCloneCacheInvalidated", "clientID",
                        new PyLong(loss.StructureId), new PyLong(loss.CharacterId));
                }
                return Task.CompletedTask;
            });
        });
        Eve.Host.ProjectDiscovery.ProjectDiscoveryParticipationRewards? participationRewards = null;
        Eve.Host.ProjectDiscovery.SubcellTrainingCatalog? trainingCatalog = null;
        var catalogPath = Env("EVE_PROJECT_DISCOVERY_TRAINING_CATALOG", "");
        if (catalogPath.Length > 0)
        {
            if (Env("EVE_PROJECT_DISCOVERY_MODE", "scientific-replay") != "disabled" && !(Env("EVE_PROJECT_DISCOVERY_MODE", "scientific-replay") == "remote" && Env("EVE_PROJECT_DISCOVERY_REMOTE_PROTOCOL", "covid") == "subcellular"))
                throw new InvalidOperationException("A Subcellular catalog requires a disabled or Subcellular remote provider.");
            trainingCatalog = await Eve.Host.ProjectDiscovery.SubcellTrainingCatalog.LoadAsync(source, characterSchema, catalogPath, now: now);
        }
        long? tutorialRewardXp = null;
        var rewardPolicy = Env("EVE_PROJECT_DISCOVERY_TUTORIAL_REWARD_POLICY", "disabled");
        if (rewardPolicy == "subcell-levels")
        {
            if (Env("EVE_PROJECT_DISCOVERY_MODE", "scientific-replay") != "disabled" && !(Env("EVE_PROJECT_DISCOVERY_MODE", "scientific-replay") == "remote" && Env("EVE_PROJECT_DISCOVERY_REMOTE_PROTOCOL", "covid") == "subcellular"))
                throw new InvalidOperationException("Subcellular participation policy requires a disabled or Subcellular remote provider.");
            long xp = long.Parse(Env("EVE_PROJECT_DISCOVERY_TUTORIAL_XP", ""), System.Globalization.CultureInfo.InvariantCulture);
            if (xp <= 0) throw new InvalidOperationException("Invalid Project Discovery tutorial XP policy.");
            tutorialRewardXp = xp;
            participationRewards = new(source, characterSchema, economyWallets, xp, 0, 0, now);
        }
        else if (rewardPolicy == "exoplanet-local-finish")
        {
            if (Env("EVE_PROJECT_DISCOVERY_MODE", "scientific-replay") != "disabled" && !(Env("EVE_PROJECT_DISCOVERY_MODE", "scientific-replay") == "remote" && Env("EVE_PROJECT_DISCOVERY_REMOTE_PROTOCOL", "covid") == "exoplanet"))
                throw new InvalidOperationException("Exoplanet participation requires a disabled or Exoplanet remote provider.");
            int crateType = int.Parse(Env("EVE_PROJECT_DISCOVERY_TUTORIAL_CRATE_TYPE", ""), System.Globalization.CultureInfo.InvariantCulture);
            int refType = int.Parse(Env("EVE_PROJECT_DISCOVERY_TUTORIAL_WALLET_REF_TYPE", ""), System.Globalization.CultureInfo.InvariantCulture);
            var crate = crateType > 0 ? await itemTypes.GetAsync(crateType) : null;
            if (crate is null || refType <= 0)
                throw new InvalidOperationException("Exoplanet tutorial requires a valid SDE crate type and wallet reference type.");
            tutorialRewardXp = 900;
            participationRewards = new(source, characterSchema, economyWallets, 900, 250000m, refType, now, "exoplanet-local-finish", items, crate);
        }
        else if (rewardPolicy != "disabled") throw new InvalidOperationException("Unsupported Project Discovery tutorial reward policy.");
        async ValueTask<ProjectDiscoveryPlayerState?> TransitionParticipationAsync(ServiceCall call, string action)
        {
            long character = call.Session.CharacterId.GetValueOrDefault();
            long account = call.Session.UserId.GetValueOrDefault();
            var ct = call.Cancellation;
            if (rewardPolicy == "exoplanet-local-finish" && action == "increase")
            {
                await ProjectDiscoveryTutorials.MarkFinishedAsync(character, now(), ct);
                return await ReadProjectDiscoveryStateAsync(character, ct);
            }
            if (rewardPolicy == "subcell-levels" && action == "increase")
            {
                if (trainingCatalog is null) throw Eve.Services.MachoErrors.ThrowUserError("PROJECT_DISCOVERY_TRAINING_UNAVAILABLE");
                if (account <= 0) throw Eve.Services.MachoErrors.ThrowUserError("PROJECT_DISCOVERY_TRAINING_UNAVAILABLE");
                await trainingCatalog.AdvanceAsync(character, account, ct);
                return await ReadProjectDiscoveryStateAsync(character, ct);
            }
            if (rewardPolicy == "subcell-levels" && action == "reset" && trainingCatalog is not null)
            {
                await trainingCatalog.ResetAsync(character, ct);
                return await ReadProjectDiscoveryStateAsync(character, ct);
            }
            return await TransitionProjectDiscoveryTutorialAsync(character, action, ct);
        }
        var warNegotiationStore = new Eve.Corporations.WarNegotiationStore(source, corporationSchema);
        gameRpcCallbacks = new Eve.Services.Core.GameRpcCallbacks(
            ReadEpicArcStatus: (agent, character, ct) => EpicArcStatusAsync(agentMissionStore, agentMissionStatic, agent, character, DateTimeOffset.FromUnixTimeMilliseconds(now()), ct),
            ReadSharedSettings: () => mailCache.Read("sharedSettings", "/").Data as JsonObject,
                    ReadOverviewPresets: () => mailCache.Read("overviewSharedPresets", "/").Data as JsonObject,
                    WriteOverviewPresets: state => mailCache.Write("overviewSharedPresets", "/", state).Success,
            WriteSharedSettingsAsync: async (state, cancellationToken) =>
            {
                var write = mailCache.Write("sharedSettings", "/", state);
                if (!write.Success)
                    return false;
                await mailCache.FlushTableAsync("sharedSettings", cancellationToken);
                return true;
            },
            SetShipStanceAsync: SetShipStanceAsync,
            ReadInterferenceAsync: ReadInterferenceAsync,
            ReadKillmailAsync: ReadKillmailAsync,
            WarReports: new Eve.Host.Persistence.Killmails.WarReportReadModel(mailStore, foundations.Relations, sde).Callbacks,
            ReadMiningScanResultsAsync: spaceSessions is null
                ? null
                : new Eve.Host.MiningScanRpcReadModel(spaceSessions, items, spaceItemStore, dogma).ReadAsync,
            ReadPeaceTreaties: async (ownerId, cancellationToken) =>
            {
                var nowFiletime = DateTimeOffset.FromUnixTimeMilliseconds(now()).ToFileTime();
                var treaties = await warNegotiationStore.PeaceTreatiesForOwnerAsync(ownerId, nowFiletime, cancellationToken);
                static Eve.Services.Core.PeaceTreaty Row(Eve.Corporations.PeaceTreatyRecord treaty, long otherOwnerId) => new(
                    otherOwnerId, treaty.ExpiryDateTime, treaty.PeaceReason, treaty.WarId, 0, null);
                return new Eve.Services.Core.PeaceTreatySnapshot(
                    [.. treaties.Where(treaty => treaty.OwnerId == ownerId).Select(treaty => Row(treaty, treaty.OtherOwnerId))],
                    [.. treaties.Where(treaty => treaty.OtherOwnerId == ownerId).Select(treaty => Row(treaty, treaty.OwnerId))]);
            },
            PublicQaTools: new Eve.Services.Core.PublicQaToolsRpcCallbacks(
                // Every command checks its own roles behind this door.
                IsStaff: Eve.Services.Core.PublicQaToolsServerService.HasStaffAccountRole,
                CanGiveItemForMultifitAsync: (request, _) => ValueTask.FromResult(publicQaSlashService?.Items is not null &&
                    request.Session.CharacterId is > 0 && request.Session.DockedLocationId is > 0),
                MoveMeToAsync: async (request, token) =>
                {
                    if (publicQaSlashService is null || spaceSessions is null || request.Arguments.Count != 1 ||
                        Eve.Macho.JsSemantics.StringValue(request.Arguments[0])?.Trim() is not { Length: > 0 } destination)
                        throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Select a valid QA destination.")));
                    await publicQaSlashService.SlashCmd(new ServiceCall
                    {
                        Method = "SlashCmd", Args = [new PyStr($"/moveme {destination}")],
                        Session = request.Session, CallId = request.CallId, Cancellation = token,
                    });
                },
                SlashCmdAsync: async (request, cancellationToken) =>
                {
                    if (publicQaSlashService is null)
                        return null;
                    return await publicQaSlashService.SlashCmd(new ServiceCall
                    {
                        Method = "SlashCmd",
                        Args = request.Arguments,
                        Kwargs = request.KeywordArguments,
                        Session = request.Session,
                        CallId = request.CallId,
                        Cancellation = cancellationToken,
                    });
                }),
            JumpClones: new HostJumpCloneStore(new Eve.Characters.PgJumpCloneStore(source, characterSchema), source, skills, economyWallets, wallets,
                characters, items, dogma, stations, structureStore, solarSystems, boosterLapse, training),
            ReadProjectDiscoveryState: ReadProjectDiscoveryStateAsync,
            TransitionProjectDiscoveryTutorialCall: TransitionParticipationAsync,
            NewProjectDiscoveryTrainingTask: trainingCatalog is null ? null : trainingCatalog.IssueAsync,
            ReadProjectDiscoveryProjectId: trainingCatalog is null ? null : () => trainingCatalog.ProjectId,
            FixProjectDiscoveryTaskId: FixProjectDiscoveryTaskIdAsync,
            ReadProjectDiscoveryRewardEntitlement: participationRewards is null ? null : participationRewards.IsEntitledAsync,
            GrantProjectDiscoveryReward: participationRewards is null ? null : participationRewards.GrantAsync,
            AnnounceProjectDiscoveryRewardWallet: participationRewards is null ? null : participationRewards.Announce,
            AnnounceProjectDiscoveryRewardItem: participationRewards is null ? null : participationRewards.AnnounceItem,
            ReadProjectDiscoveryTutorialXpReward: tutorialRewardXp is { } configuredXp ? () => configuredXp : null,
            JumpCloneSpace: jumpCloneSpace);

        stationGuestLedger = new Eve.Services.Station.StationGuestLedger();
        if (spaceSessions is not null)
            characterEntryHooks.Add(spaceSessions);
        mapTelemetry = new MapTelemetry(mailCache, now, message => Console.Error.WriteLine($"eve-host: {message}"));
        if (spaceSessions is not null)
        {
            spaceSessions.StargateTraversed += mapTelemetry.RecordJump;
            spaceSessions.StargateTraversed += (character, _, _) => _ = dailyGoals.RecordAsync(character, DailyGoals.GoalActivity.Jump);
        }
        characterEntryHooks.Add(mapTelemetry);
        characterEntryHooks.Add(new SkillsLoginHook(training, skillCatalog, characters, characterSessions, announcer, now));
        characterEntryHooks.Add(MilestoneManager);
        characterEntryHooks.Add(corporationLogin);
        var fleetLifecycle = new FleetObjectService(fleetStore, now, sessionForCharacter: FleetSessionForCharacter)
        {
            OnlineCharacters = characterSessions,
        };
        await fleetLifecycle.RecoverOnStartupAsync();
        characterEntryHooks.Add(new FleetLoginHook(fleetLifecycle.RemoveDisconnectedMemberAsync,
            fleetLifecycle.ClearStaleFleetOnLoginAsync, fleetLifecycle.MarkDisconnectedAsync));
        const string reconnectSweep = "fleet.reconnect.sweep";
        foundations.Scheduler.Register(reconnectSweep, (_, token) => fleetLifecycle.SweepExpiredReconnectsAsync(token));
        await foundations.Scheduler.EnsureRecurringAsync(reconnectSweep, "sweep", TimeSpan.FromSeconds(5));
        characterEntryHooks.Add(dogmaSync);
        characterEntryHooks.Add(new SubscriptionExpiry(omega, foundations.LocalTimers, async (session, characterId) =>
        {
            var before = await skills.ForCharacterAsync(characterId);
            if (!session.IsClosed && session.CharacterId == characterId)
                await dogmaSync.CloneGradeLapsedAsync(session, characterId, before);
        }));
        var guests = new Eve.Services.Station.GuestLoginHook(characterSessions, stationGuestLedger);
        jumpCloneSpace.DockedLocationChanged = guests.OnLocationChanged;
        characterEntryHooks.Add(guests);
        if (spaceSessions is not null)
            spaceSessions.DockedLocationChanged = guests.OnLocationChanged;
    }
}
