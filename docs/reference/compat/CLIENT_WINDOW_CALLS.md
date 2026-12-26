# Client window calls and Host coverage

This audit uses the supplied client extraction, whose embedded paths identify V24.02. The project targets V24.01. The order estimates exposure from the UI path, starting with character selection and the station. There are no measured call frequencies. No reference process, game client or server was run.

## Ranked findings

**Built** means changed here with focused in-process coverage. **Already right** means the inspected client consumer accepts the observed source shape. **No data** means there is no authoritative source for the indicated result in the inspected Host. **Not reached** means the end-to-end path remains open. The inventory below distinguishes registration evidence from behavior. Calls without a result in this section or the twenty checks remain **not reached** for behavioral verification.

| Priority | Player action and call | State | Finding |
| --- | --- | --- | --- |
| 1 | Character selection, `map.GetSecurityModifiedSystems` | Built, no override data | The location label indexes three typed columns. The current server has no security overrides. The result now has the correct schema with zero rows. |
| 2 | Character selection, skills, station and contacts | Already right for the specific reads below | No additional shape mismatch was established in those consumers. Static service fields in `GetStation` are outside the fields verified here. |
| 3 | Saved fits, market history, industry jobs and fleet | Not reached | The three fitting managers, market proxy, job manager and fleet routes have source matches. No transaction, reconnect or notification sequence was exercised. |
| 4 | Chat member menu, `userSvc.ReportISKSpammer` | Built, database unverified | The live composition now supplies the same inbox writer as bot reports. Storage failure cannot acknowledge success. |
| 5 | Agency, `custom_agency_provider.get_content_data` | No data | `agency/client/custom_content.py` reads custom entries. `CoreServices.Create` accepts an optional provider, but the Host supplies no custom catalogue. No warp target can be derived from this list. |
| 6 | Map, corporation, alliance, sovereignty and structures | Not reached beyond the reads below | `DungeonRpc` wraps the map with the access guard and incursion provider. `ReadMapTelemetryRpcDataAsync` supplies visits, history, beacons, agent standings and weather. `ReadMapRpcDataAsync` supplies industry and sovereignty. Their empty fallbacks alone do not identify broken features. Fully qualified service attributes cover `warsInfoMgr` and `voteManager`. |
| 7 | Regional playtime notices, `userSvc.GetSessionPlaytimeMinutes` | Built | The regional UI formats elapsed whole minutes, even when no character is selected. Visibility depends on the region. |
| 8 | Feature eligibility, `userSvc.GetCreateDate` | Built, UI entry unconfirmed | The helper measures user age. The inspected source had no direct caller of `UserIsTooNew` beyond its definition. |
| 9 | Community track, `communityTrackMgr.get_instance_attributes_public` and `eve_public.communitytrack.api.GetRequest` | No data | The legacy lookup has no Host population path for its instance dictionary. The messenger has no matching handler. No instance-to-definition progress was inferred. |
| 10 | Aura Guidance, `eve_public.ai.assistant.chat.api.QueryRequest` | No data | `auraguidance/client/messenger.py` expects an answer provider. None was found in Host composition. |
| 11 | Omega offers, `store.offer.api.GetAllByTagRequest` and `GetRequest`, product and category reads | Not reached, missing pricing | `offer_provider_svc.py` requests the real-money catalogue. Store 9 in `new-eden-store.v1.json` has tags and product references but empty offer pricing for the Omega entries checked. The card reads currency and price. The standalone category and product calls remain missing. |
| 12 | Targeted offers, `store.targetaudience.offer.api.ListRequest` and `GetRequest` | No data | No audience assignments were found. Generic store entries do not identify an eligible account. |
| 13 | Drone menu, `GetEntityAccess().CmdUnanchor` | Not reached | `menusvc.py:534`, `droneCheckers.py:34,102` and `droneFunctions.py:165` require an actively controlled unanchoring drone and a selected target. No matching Host method or verified obtainable drone and target flow was found. |

## Twenty login and station reads

These are high-exposure candidates selected from initialization, refresh and docked-window paths. The shapes describe the value after normal cache unwrapping. Where Python accepts several numeric representations, the table describes the server's encoding. Numeric type tolerance is not evidence of the retail marshal opcode. Source checks do not prove live rendering.

| # | Call | Consumer and shape checked | State |
| --- | --- | --- | --- |
| 1 | `authentication.AmUnderage` | `antiaddiction.py:209` reads a bool. Host uses the authenticated account's age flag. | Already right |
| 2 | `authentication.AccruedTime` | `antiaddiction.py:67,120,213` iterates a list of three-long tuples, session ID and start/end ticks. An active row ends at the read time. | Already right |
| 3 | `charUnboundMgr.GetCharacterSelectionData` | `charselData.py:31-65,91-123,185-222` unpacks a tuple of account list, training tuple, character list and wars list. Account KeyVal has integer slot counts, user name, long creation time and nullable long subscription expiry. Training rows expose `trainingEnds`. Character KeyVals include nullable location and training fields, real balance and change, integer SP and long times. War rows group by `characterID`. | Already right |
| 4 | `charUnboundMgr.GetCharOmegaDowngradeStatus` | `characterSelection.py:301` branches on a bool from stored subscription expiry. | Already right |
| 5 | `survey.GetActiveSurveyID` | `surveySvc.py:68-86` and `characterSelection.py:219` accept a configured positive integer or None. | Already right |
| 6 | `map.GetSecurityModifiedSystems` | `characterSlots.py:1014` calls `Index('solarSystemID')` on a CRowset, then reads `security` and `modifiedSecurity`. Column types are I4, R8 and R8. | Built |
| 7 | `multiLoginBlocker.Login` | `characterSelection.py:624` uses a bool to decide whether to show the blocker. | Already right |
| 8 | `charUnboundMgr.SelectCharacterID` | `characterSelection.py:713` uses a session change. Success returns None after entry hooks and deferred session notifications. | Already right |
| 9 | `subscriptionMgr.GetCloneGrade` | `clone_grade_svc.py:125` caches the integer grade. | Already right |
| 10 | `charMgr.GetCharacterSettings` | `characterSettingsSvc.py:33` indexes a dict by setting key. Missing keys raise KeyError locally. | Already right |
| 11 | `skillMgr2.GetMySkillHandler` | `skillsvc.py:130` retains a Moniker with a four-element tuple of service, None, owner ID and None. | Already right |
| 12 | `skillHandler.GetSkills` | `skillsvc.py:136,283,732` reads a dict keyed by integer type ID with skill objects exposing trained SP. | Already right |
| 13 | `skillHandler.GetAttributes` | `skillsvc.py:224` iterates integer attribute IDs and numeric effective values. | Already right |
| 14 | `skillHandler.GetSkillQueueAndFreePoints` | `skillQueueSvc.py:106-126,1101` unpacks a list of KeyVals and integer free SP. Entries have integer type, level, position, start/destination SP and nullable long start/end times. | Already right |
| 15 | `userSvc.GetMultiCharactersTrainingSlots` | `skillQueueSvc.py:848-864` calls `.items()` on a dictionary of integer slot to long expiry. | Already right |
| 16 | `map.GetStationInfo` | `uisvc.py:269` indexes a cached Rowset by `stationID`. `mapFilterServices.py:22` reads integer station, system, owner and operation IDs. | Already right |
| 17 | `stationSvc.GetStationItemBits` | `station/base.py:575-583` builds a Row from four integers ordered owner, item, operation, station type. None when undocked. | Already right |
| 18 | `station.GetGuests` | `station/base.py:99-105` converts a list of four-integer tuples to a local dictionary. `dockedUI/guests.py:95` reads that dictionary. | Already right |
| 19 | `charMgr.GetContactList` | `addressbookService.py:207-238` reads KeyVal rowsets `addresses` (contactID, inWatchlist, relationshipID, labelMask) and `blocked` (senderID). | Already right |
| 20 | `onlineStatus.GetInitialState` | `onlineStatus.py:79` indexes a CRowset by `contactID` with I4 and bool columns. | Already right |

## Repairs and checks

### Character selection security

The original query selected one column with an unconditional false predicate. A location without an override should have no modifier icon. No visible failure on such a location was reproduced. The missing schema mattered for the index and any future override rows. The supplied reference `mapService.js` uses an unindexed packed rowset, as required by the client's `crowset.py:46`. `MapService` now reuses the descriptor from `SecurityMgrService`, preserving the separate indexed reply for `securityMgr`. No synthetic rows, state changes or notifications are involved.

The focused registry and codec test is `Character_selection_indexes_the_map_security_rowset_by_system_before_character_entry`. The existing Host transport test now goes through the map fallback without injecting a canned reply. To check in the client, open character selection, refresh the slots and inspect the location text and client log for indexing errors. A non-empty modifier badge remains unverified.

### Account age and playtime

The new-feature helper could classify a new character on an old account as a new user. `newFeatures/newFeatureNotify.py:90` subtracts the returned FILETIME from the current time. The reference `userService.js:1259` reads character creation time. Host now reads the same account directory as character selection and retains the existing legacy fallback when the account has no usable date. To check, compare the call before selecting a character and after switching characters on an account with different creation dates. The long timestamp must stay the same. A visible banner alone cannot prove the helper ran.

Regional playtime text stayed at zero because the response was constant, as in `userService.js:1269`. `regionalui/utils.py:13` expects whole minutes. `ClientSession` now measures elapsed monotonic time from Host session creation. It survives a character switch in the same session and starts over on reconnect. This read needs no write or additional notification. Check the next enabled regional notice after a minute and compare it with a fresh connection. Neither read changes the accrued-time history.

Focused checks are `User_service_reports_account_age_and_elapsed_minutes_across_character_changes` and `User_svc_exposes_the_complete_reference_surface_and_uses_account_reads`. The full registration test `Registered_login_reads_use_the_account_and_the_unindexed_security_descriptor` requires PostgreSQL.

### Chat spam reporting

The client marks a sender locally and ignores the RPC result. The previous default returned false without a report. The reference `userService.js:1252` logs the target. The Host now awaits the existing in-game inbox insert, storing the authenticated reporter, target, channel and evidence in client order. The database migration adds the report method and type to the existing checks. Self-reporting and malformed evidence fail before submission. Without a writer the default remains false. There is no client notice or automatic moderation action. Each accepted submission creates a report. The client suppresses repeats in its session, and the wire request has no retry identifier.

The focused test `Chat_spam_reports_wait_for_storage_and_preserve_the_channel_and_messages` checks a missing writer, storage failure, invalid submissions, numeric and text channels, empty evidence and Unicode. `Registered_spam_report_survives_restart_with_the_original_evidence` requires PostgreSQL. To check manually, use the chat member menu on a different sender, confirm the report and verify that the open reports inbox contains the same channel and newest-first messages after restart. A local marker alone is insufficient. See `chat/client/member_list_entry.py:322` and `chat/client/chat_service.py:178-204`.

## Inventory method and limits

The 760 RPC candidates below are grouped by access path and method. R denotes a remote service, P a proxy and B a bound-object accessor. The scan followed literal service names, direct calls, unambiguous assignments, selected service properties, passed method references and common moniker factories. It also expanded the three owner scopes of `fittingSvc.py:GetFittingMgr`. The same method reached by separate paths can appear more than once. Dynamic dispatch, indirect aliases and dead wrappers can cause omissions or false positives. The inventory excludes recognized staff tools, separate work areas and intentional exclusions described in [DEVIATIONS.md](DEVIATIONS.md).

* **Attribute** links the service and method attributes to a class named in Host or core composition. **Alias** follows the registration of `monolithTaskTrackerMgr` as `achievementTrackerMgr`.
* **Manual** means the service and method names occur in a common implementation file. This is weaker evidence than validating the handler and provider. **Missing** means no matching route was located.
* The registration paths are `Eve.Host/Hosting/HostComposition.cs`, `Eve.Host/Rpc/CharacterServiceList.cs`, the corresponding domain RPC lists, and `Eve.Services.Core/CoreServices.cs`. `DungeonRpc` provides the nested map path. `station` aliases `stationSvc`. Bound skill calls go through `skillMgr2`. The inventory is a static cross-check, not a runtime registry dump.

### Public gateway

The 65 request types below use the package from the client protobuf descriptor. Combine the namespace and request with a dot. **Handler** indicates a matching gateway handler in the source, subject to configuration and data availability. Examples include `ClientReadGateway`, `DefinitionGateway`, `SkillPlanGateway`, `LocalChatGateway` and `DailyGoalGateway`. The two definition feeds require configured assets. A successful gameplay path was not inferred from the handler name.

| Namespace | Requests | Host |
| --- | --- | --- |
| `eve_public.achievement.api` | `GetRequest` | Handler |
| `eve_public.achievement.category.api` | `GetRequest` | Handler |
| `eve_public.achievement.reward.api` | `ClaimRequest`, `GetUnclaimedRequest` | Handler |
| `eve_public.achievement.showcase.api` | `GetCharacterScoreRequest` | Handler |
| `eve_public.ai.assistant.chat.api` | `QueryRequest` | Missing |
| `eve_public.character.skill.plan.milestone` | `CreateRequest`, `DeleteRequest`, `GetAllRequest` | Handler |
| `eve_public.character.skill.plan` | `CreateRequest`, `DeleteRequest`, `GetActiveRequest`, `GetAllRequest`, `GetRequest`, `GetSharedRequest`, `SetActiveRequest`, `SetDescriptionRequest`, `SetNameRequest`, `SetSkillRequirementsRequest` | Handler |
| `eve_public.chat.local.api` | `BroadcastMessageRequest`, `GetMembershipListRequest` | Handler |
| `eve_public.communitytrack.api` | `GetRequest` | Missing |
| `eve_public.corporation.skill.plan.milestone` | `CreateRequest`, `DeleteRequest`, `GetAllRequest` | Handler |
| `eve_public.corporation.skill.plan` | `CreateRequest`, `DeleteRequest`, `GetAllRequest`, `GetRequest`, `GetSharedRequest`, `SetCategoryRequest`, `SetDescriptionRequest`, `SetNameRequest`, `SetSkillRequirementsRequest` | Handler |
| `eve_public.cosmetic.character.title.api` | `EquipRequest`, `GetEquippedForCharacterRequest`, `GetOwnedRequest`, `UnequipRequest` | Handler |
| `eve_public.dailygoal.api` | `GetAllCurrentRequest`, `GetAllWithRewardsRequest`, `GetRequest`, `PayForCompletionRequest`, `RedeemRequest` | Handler |
| `eve_public.faction.activity` | `GetSolarSystemScoresRequest` | Handler |
| `eve_public.sovereignty.mercenaryden.activity.api` | `GetAllRequest`, `GetCapacityRequest`, `GetForMercenaryDenRequest`, `StartRequest` | Handler |
| `eve_public.sovereignty.mercenaryden.api` | `GetAllOwnedRequest`, `GetAsOwnerRequest`, `GetMaximumForCharacterRequest` | Handler |
| `eve_public.sovereignty.resource.planet.api` | `GetAllDefinitionsRequest`, `GetDefinitionsVersionRequest` | Handler |
| `eve_public.stargate.lock.api` | `GetRequest`, `GetRestrictedSystemsRequest` | Handler |
| `eve_public.store.category.api` | `GetRequest` | Missing |
| `eve_public.store.offer.api` | `GetAllByTagRequest`, `GetRequest` | Missing |
| `eve_public.store.product.api` | `GetRequest` | Missing |
| `eve_public.store.targetaudience.offer.api` | `GetRequest`, `ListRequest` | Missing |
| `eve_public.user.license.api` | `GetRequest` | Handler |
| `eve_public.achievement.definition.api.cdn` | `GetLatestRequest` | Handler |
| `eve_public.cosmetic.character.title.definition.api` | `GetLatestRequest` | Handler |
| `eve_public.space.api.cdn` | `GetUpdateRequest` | Handler |

### Login and character selection

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| P | machoNet | Attribute | `GetClusterGameStatisticsForClient`, `GetTime` |
| P | pingService | Attribute | `Ping` |
| R | activityMgr | Attribute | `ActivitySeen`, `GetActivitiesPopState`, `GetActivityBadgeStatuses`, `SetActivitiesPopState` |
| R | authentication | Attribute | `AccruedTime`, `AmUnderage`, `SetLanguageID` |
| R | cache | Attribute | `GetServerVersionAndBuild` |
| R | charUnboundMgr | Attribute | `CancelCharacterDeletePrepare`, `CreateCharacterWithDoll`, `DeleteCharacter`, `GetCharOmegaDowngradeStatus`, `GetCharacterSelectionData`, `GetNumCharacters`, `GetValidRandomName`, `PrepareCharacterForDelete`, `SelectCharacterID`, `UpdateCharacterBloodline`, `UpdateCharacterGender`, `ValidateNameEx` |
| R | loginCampaignManager | Manual | `claim_reward`, `get_client_campaign_state` |
| R | loginRewardFacilities | Attribute | `get_my_clone_grade` |
| R | machoNet | Attribute | `GetServiceInfo` |
| R | map | Attribute | `GetSecurityModifiedSystems` |
| R | milestoneMgr | Attribute | `ClaimRewards`, `ProcessCharacterLogon` |
| R | monolithTaskTrackerMgr | Alias | `GetCompletedAchievementsAndClientEventCount`, `HasEverWarped`, `UpdateClientAchievmentsAndCounters` |
| R | multiLoginBlocker | Attribute | `Login` |
| R | seasonalLoginCampaignManager | Manual | `claim_reward`, `get_active_campaign`, `get_claim_history` |
| R | subscriptionMgr | Attribute | `GetCloneGrade`, `GetSubscriptionTime` |
| R | survey | Attribute | `ClaimSurveyRewards`, `GetActiveSurveyID`, `PerformSurveyChecks` |
| R | userSvc | Attribute | `ActivateCharacterReSculpt`, `ActivateMultiTraining`, `ActivateSoulboundMultiTraining`, `ClaimRedeemTokens`, `GetCreateDate`, `GetMultiCharactersTrainingSlots`, `GetRedeemTokens`, `GetSessionPlaytimeMinutes`, `GetUpdatedMultiCharacterTraining`, `GetUserToken`, `InvalidateMultiCharacterTrainingCache`, `ReverseRedeem`, `TrashRedeemTokens`, `UserLogOffCharacter` |

### Station, character and skills

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| B | GetCorpStationManager | Attribute | `DoStandingCheckForStationService`, `MoveCorpHQHere` |
| B | GetInventoryFromId | Attribute | `GetCapacity`, `GetItem`, `ImportExportWithPlanet`, `List`, `ListByFlags`, `MultiAdd` |
| B | GetInventoryMgr | Attribute | `GetDamageForCrystals`, `IsMyItemAtDockableLocation` |
| B | GetInventory | Attribute | `GetItem`, `List`, `ListStationItems`, `ListStations` |
| B | GetSkillHandler | Attribute | `AbortTraining`, `ApplyFreeSkillPoints`, `CharStartTrainingSkill`, `CheckInjectionConstraints`, `CombineSkillInjector`, `ExtractSkills`, `GetAllSkills`, `GetAttributes`, `GetBoosters`, `GetDiminishedSpFromInjectors`, `GetFreeSkillPoints`, `GetImplants`, `GetRespecInfo`, `GetSkillChangesForISIS`, `GetSkillHistory`, `GetSkillPoints`, `GetSkillQueueAndFreePoints`, `GetSkills`, `InjectSkillpoints`, `PurchaseSkills`, `SplitSkillInjector` |
| R | alphaInjectorMgr | Attribute | `GetNextAvailableInjection` |
| R | charMgr | Attribute | `AddContact`, `AddOwnerNote`, `BlockOwners`, `DeleteCharacterSetting`, `DeleteContacts`, `EditContactsRelationshipID`, `EditOwnerNote`, `GetCharacterCreationDate`, `GetCharacterDescription`, `GetCharacterSettings`, `GetContactList`, `GetHomeStationRow`, `GetNote`, `GetOrganizationInfoForCharacters`, `GetOwnerNote`, `GetOwnerNoteLabels`, `GetPaperdollState`, `GetPrivateInfo`, `GetPrivateInfoOnCorpChange`, `GetPublicInfo`, `GetPublicInfo3`, `GetRecentShipKillsAndLosses`, `GetSettingsInfo`, `LogSettings`, `RemoveOwnerNote`, `SaveCharacterSetting`, `SetActivityStatus`, `SetCharacterDescription`, `SetNote`, `UnblockOwners` |
| R | characterEnergyMgr | Manual | `GetMyEnergyState` |
| R | expertSystemMgr | Attribute | `ConsumeExpertSystem`, `GetMyExpertSystems`, `RemoveMyExpertSystem` |
| R | home_station | Attribute | `get_home_station`, `get_home_station_candidates`, `get_next_remote_change_time`, `self_destruct_clone`, `set_home_station` |
| R | insuranceSvc | Attribute | `GetInsurancePrice`, `GetInsurancePrices` |
| R | invbroker | Attribute | `GetItemDescriptor` |
| R | jumpTimers | Attribute | `GetTimers` |
| R | nonDiminishingInjectionMgr | Attribute | `GetAvailableNonDiminishingInjections` |
| R | notificationMgr | Manual | `DeleteAllNotifications`, `DeleteGroupNotifications`, `DeleteNotifications`, `GetAllNotifications`, `GetByGroupID`, `GetUnprocessed`, `LogNotificationInteraction`, `MarkAllAsProcessed`, `MarkAsProcessed`, `MarkGroupAsProcessed` |
| R | onlineStatus | Attribute | `GetInitialState`, `GetOnlineStatus` |
| R | paperDollServer | Manual | `GetMyPaperDollData`, `GetPaperDollData`, `GetPaperDollDataBatch`, `GetPaperDollPortraitDataFor`, `UpdateExistingCharacterFull`, `UpdateExistingCharacterLimited` |
| R | sharedSettingsMgr | Attribute | `GetStoredSharedSetting`, `StoreSettingLinkAndGetID` |
| R | skillMgr2 | Attribute | `GetMySkillHandler` |
| R | stationSvc | Attribute | `GetAllianceSystems`, `GetStation`, `GetStationItemBits`, `GetSystemsForAlliance` |
| R | station | Attribute | `GetGuests` |
| R | trademgr | Attribute | `InitiateTrade`, `List` |

### Fitting and ship controls

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| B | GetDogmaLM | Attribute | `Activate`, `AddTarget`, `AddTargetOBO`, `CancelAddTarget`, `ChangeDroneSettings`, `ClearTargets`, `Deactivate`, `DestroyImplant`, `GetAllInfo`, `GetTargeters`, `GetTargets`, `InitiateModuleRepair`, `InitiateModuleRepairMany`, `InjectImplant`, `InjectSkillIntoBrain`, `ItemGetInfo`, `Overload`, `OverloadRack`, `RemoveTarget`, `RemoveTargetOBO`, `RemoveTargets`, `StopModuleRepair`, `StopOverload`, `StopOverloadRack`, `UseBooster` |
| B | GetShipAccess | Attribute | `AssembleShip`, `Drop`, `GetDirtTimestamp`, `GetShipConfiguration`, `LaunchDrones`, `LeaveShip`, `ResetDirtTimestamp`, `SafeLogoff`, `SetShipPassword` |
| B | GetStationDogmaLocation | Attribute | `DestroyWeaponBank`, `LinkAllWeapons`, `LinkWeapons`, `LoadAmmo`, `MergeModuleGroups`, `PeelAndLink`, `SetModuleOnline`, `TakeModuleOffline`, `UnlinkAllModules`, `UnlinkModule`, `UnloadAmmo` |
| R | allianceFittingMgr | Attribute | `DeleteFitting`, `DeleteManyFittings`, `GetFittings`, `SaveFitting`, `SaveManyFittings`, `UpdateFitting`, `UpdateNameAndDescription` |
| R | charFittingMgr | Attribute | `DeleteFitting`, `DeleteManyFittings`, `GetFittings`, `SaveFitting`, `SaveManyFittings`, `UpdateFitting`, `UpdateNameAndDescription` |
| R | corpFittingMgr | Attribute | `DeleteFitting`, `DeleteManyFittings`, `GetFittings`, `SaveFitting`, `SaveManyFittings`, `UpdateFitting`, `UpdateNameAndDescription` |
| R | dynamicItemService | Manual | `CreateDynamicItem`, `GetDynamicItemInfo` |
| R | ship | Attribute | `GetShipFittingInfo` |

### Market reads

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| P | marketProxy | Attribute | `GetHistoryForManyTypeIDs`, `GetNewPriceHistory`, `GetOldPriceHistory`, `GetRegionBest`, `StartupCheck` |

### Industry and mining

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| R | autoMoonMining | Attribute | `RequestMiningCycleOutput`, `RequestMiningDetails` |
| R | blueprintManager | Attribute | `GetBlueprintData`, `GetBlueprintDataByOwner`, `GetLimits` |
| R | characterMiningLedger | Manual | `GetCharacterLogs` |
| R | corpMiningLedger | Manual | `GetObserverLedger`, `GetObserversWithMiningEvents` |
| R | facilityManager | Manual | `GetFacilities`, `GetFacilitiesByID`, `GetFacility`, `GetFacilityLocations`, `GetFacilityTaxes`, `GetMaxActivityModifiers`, `SetFacilityTaxes` |
| R | industryManager | Manual | `CancelJob`, `CompleteJob`, `CompleteManyJobs`, `GetJob`, `GetJobCounts`, `GetJobsByOwner`, `InstallJob` |
| R | industryMonitor | Manual | `ConnectJob`, `DisconnectJob` |
| R | moonExtractions | Manual | `CancelExtraction`, `FractureChunkWithStructure`, `GetExtractionAndEventIDFromStructureID`, `GetExtractionsForCorp`, `GetMoonResourcesForStructure`, `StartNewExtraction` |

### Fleet

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| P | fleetProxy | Attribute | `AddFleetFinderAdvert`, `ApplyToJoinFleet`, `GetAvailableFleetAds`, `GetMyFleetFinderAdvert`, `RemoveFleetFinderAdvert`, `UpdateAdvertAllowedEntities`, `UpdateAdvertInfo`, `UpdateFleetAdvertWithNewLeader` |
| R | fleetMgr | Attribute | `AddToWatchlist`, `BroadcastToBubble`, `BroadcastToSystem`, `ForceLeaveFleet`, `RegisterForDamageUpdates`, `RemoveFromWatchlist` |
| R | fleetObjectHandler | Attribute | `ChangeSquadName`, `ChangeWingName`, `CreateFleet`, `CreateSquad`, `CreateWing`, `DeleteSquad`, `DeleteWing`, `DisbandFleet`, `GetFleetComposition`, `GetFleetID`, `GetFleetMaxSize`, `GetInitState`, `GetJoinRequests`, `GetMotd`, `GetWings`, `Init`, `KickMember`, `LeaveFleet`, `LoadFleetSetup`, `MakeLeader`, `MassMoveMembers`, `MoveMember`, `RejectJoinRequest`, `SendBroadcast`, `SetAcceptsConduitJumpsValue`, `SetAcceptsRegroupValue`, `SetAutoJoinSquadID`, `SetFleetMaxSize`, `SetMotdEx`, `SetOptions`, `SetTakesFleetWarp`, `UpdateMemberInfo` |

### Chat and reports

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| P | XmppChatMgr | Attribute | `EnsureResourceWarsChannelExists`, `GrantChannelOwnership` |
| R | chatAuthenticationService | Attribute | `GetAuthenticationToken` |
| R | ingamereport | Attribute | `report_exploit_abuse`, `report_gambling`, `report_inappropriate_character_name`, `report_inappropriate_language`, `report_macro_use`, `report_other`, `report_questionable_transaction` |
| R | userSvc | Attribute | `ReportBot`, `ReportISKSpammer` |

### Agency and exploration

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| R | agentMgr | Manual | `GetAgents`, `GetCompletedCareerAgentIDs`, `GetDisabledMissions`, `GetMessagesForEpicArcMissions`, `GetMyEpicArcStatus`, `GetMyJournalDetails`, `GetPlausibleMissionIDs`, `GetSolarSystemOfAgent` |
| R | custom_agency_provider | Attribute | `get_content_data` |
| R | dungeonExplorationMgr | Attribute | `GetMyEscalatingPathDetails` |
| R | dungeonInstanceCacheMgr | Manual | `GetBulwarkMiningSiteCounts`, `GetCombatAnomaliesCount`, `GetCombatAnomalyInstances`, `GetFactionWarfareBattlefieldInstances`, `GetFactionWarfareInstances`, `GetHomefrontSiteInstances`, `GetIceBeltInstances`, `GetIceBeltsCount`, `GetOreAnomaliesCount`, `GetOreAnomaliesCountInRange`, `GetOreAnomalyInstances`, `GetSignatureInstances`, `GetTriglavianSiteInstances` |
| R | epicArcStatus | Attribute | `AgentHasEpicMissionsForCharacter` |
| R | taleMgr | Manual | `GetGlobalWorldEventTales`, `get_active_tales_by_template` |

### Map

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| R | config | Attribute | `GetStationSolarSystemsByOwner` |
| R | map | Attribute | `GetAllRoamingWeatherSystems`, `GetBeaconCount`, `GetCurrentSovData`, `GetDeadspaceAgentsMap`, `GetEdencomFortressSystems`, `GetEdencomMinorVictorySystems`, `GetFacWarZoneInfo`, `GetHistory`, `GetIndustryCostModifier`, `GetIndustryJobsOverLast24Hours`, `GetMyExtraMapInfo`, `GetMyExtraMapInfoAgents`, `GetRecentSovActivity`, `GetSolarSystemVisits`, `GetStationCount`, `GetStationInfo`, `GetTriglavianMinorVictorySystems` |
| R | map | Manual | `GetIncursionGlobalReport`, `GetSystemsInIncursions` |
| R | securityMgr | Attribute | `get_modified_systems` |

### Corporation

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| B | GetCorpRegistry | Attribute | `AddBulletin`, `AddCorporateContact`, `AddCorporation`, `ApplyToJoinAlliance`, `AssignLabels`, `CanBeKickedOut`, `CanLeaveCurrentCorporation`, `CharGetAllyBaseCost`, `CreateAlliance`, `CreateLabel`, `DeclareWarAgainst`, `DeleteAllianceApplication`, `DeleteBulletin`, `DeleteLabel`, `DeleteTitle`, `DoesMyCorpAcceptStructures`, `EditContactsRelationshipID`, `EditCorporateContact`, `EditLabel`, `ExecuteActions`, `GetAggressionSettings`, `GetAllianceApplications`, `GetApplications`, `GetBulletins`, `GetCorporateContacts`, `GetCorporation`, `GetEveOwners`, `GetInfoWindowDataForChar`, `GetLabels`, `GetMember`, `GetMemberIDsByQuery`, `GetMemberIDsWithMoreThanAvgShares`, `GetMemberTrackingInfo`, `GetMemberTrackingInfoSimple`, `GetMembersByIds`, `GetMembersPaged`, `GetMyApplications`, `GetMyOldApplications`, `GetNumberOfPotentialCEOs`, `GetOldApplications`, `GetPendingAutoKicks`, `GetRecentKills`, `GetRecentLosses`, `GetShareholders`, `GetSharesByShareholder`, `GetStructureReinforceDefault`, `GetSuggestedAllianceShortNames`, `GetSuggestedTickerNames`, `GetTitles`, `InsertApplication`, `InsertInvitation`, `KickOutMember`, `KickOutMembers`, `MoveCompanyShares`, `MovePrivateShares`, `PayoutDividend`, `RegisterNewAggressionSettings`, `RemoveCorporateContacts`, `RemoveLabels`, `ResignFromCEO`, `SetAccountKey`, `SetStructureReinforceDefault`, `UpdateApplicationOffer`, `UpdateBulletinOrder`, `UpdateCorporation`, `UpdateCorporationAbilities`, `UpdateDivisionNames`, `UpdateLogo`, `UpdateMember`, `UpdateMembers`, `UpdateTitle`, `UpdateTitles` |
| P | corpRecProxy | Attribute | `CreateRecruitmentAd`, `DeleteRecruitmentAd`, `GetRecruiters`, `GetRecruitmentAd`, `GetRecruitmentAdsByCorpID`, `GetRecruitmentAdsForCorporation`, `SearchCorpAds`, `UpdateRecruitmentAd` |
| R | billMgr | Manual | `CharPayBill`, `GetAutomaticPaySettings`, `GetCorporationBills`, `GetCorporationBillsReceivable`, `PayCorporationBill`, `SendAutomaticPaySettings` |
| R | corpmgr | Attribute | `AuditMember`, `GetAggressionSettings`, `GetAggressionSettingsForCorps`, `GetAssetInventory`, `GetAssetInventoryForLocation`, `GetCorporationIDForCharacter`, `GetCorporations`, `GetPublicInfo`, `SearchAssets` |
| R | corporationSvc | Attribute | `CreateMedal`, `GetAllCorpMedals`, `GetCorpInfo`, `GetEmployementRecordAndCharacterTransfers`, `GetEmploymentRecord`, `GetMedalDetails`, `GetMedalsReceived`, `GetRecipientsOfMedal`, `GiveMedalToCharacters`, `SetMedalStatus` |
| R | itemLocking | Attribute | `GetItemsByLocation`, `GetLockedItemLocations` |
| R | voteManager | Attribute | `ActivateSanctionedAction`, `CanRunForCEO`, `CanViewVotes`, `GetCorpSanctionedActions`, `GetVoteCase`, `GetVoteCaseOptions`, `GetVoteCasesByCorporation`, `GetVotes`, `InsertVote`, `InsertVoteCase` |

### Alliance and wars

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| B | GetWarStatistic | Attribute | `GetBaseInfo`, `GetKills`, `GetKillsByGroup` |
| R | allianceRegistry | Attribute | `GetAlliance`, `GetAllianceMembers`, `GetAllianceMembersOlderThan`, `GetAlliancePublicInfo`, `GetDaysInAlliance`, `GetEmploymentRecord`, `GetRankedAlliances` |
| R | mutualWarInviteMgr | Attribute | `GetPendingInvitesForSession`, `IsCorpInvitesBlockedPlayer`, `RespondToInviteByPlayer`, `SendInviteByPlayer`, `SetInvitesBlockedByPlayer`, `WithdrawInviteByPlayer` |
| R | peaceTreatyMgr | Attribute | `GetPeaceTreatiesForSession` |
| R | warsInfoMgr | Attribute | `GetPublicWarInfo`, `GetTop50`, `GetWarsByOwnerID`, `GetWarsByOwners`, `GetWarsForStructure`, `GetWarsRequiringAssistance` |

### Sovereignty

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| R | devIndexManager | Attribute | `GetAllDevelopmentIndices` |

### Structures

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| B | GetPOSMgr | Attribute | `AnchorStructure`, `AssumeStructureControl`, `RelinquishStructureControl`, `SetTowerPassword` |
| R | posMgr | Attribute | `GetControlTowers` |
| R | structureCynoBeaconMgr | Manual | `CmdBridgeToStructureBeacon`, `CmdGroupJumpToStructureBeacon`, `CmdJumpToStructureBeacon` |
| R | structureDirectory | Manual | `GetJumpBridgesWithMyAccess`, `GetNearbyJumpBridges`, `GetStructureDescription`, `SetStructureDescription` |
| R | structureDocking | Manual | `Dock`, `Undock` |
| R | structureGuests | Manual | `GetGuests` |
| R | structureHangarViewMgr | Manual | `GetMyHangarViewState` |
| R | structureJumpBridgeMgr | Manual | `CmdJumpThroughStructureStargate`, `GetJbStructureDestination`, `GetLinkedStructure` |
| R | structureSettings | Manual | `CharacterCheckService`, `CharacterGetService`, `CharacterGetServices`, `CharacterHasService`, `CharacterHasSetting` |
| R | structureVulnerability | Manual | `UpdateReinforceTimesFromClient` |

### Other windows and in-space actions

| Path | Service or accessor | Evidence | Methods |
| --- | --- | --- | --- |
| B | GetBallPark | Attribute | `UpdateStateRequest` |
| B | GetEntityAccess | Attribute | `CmdAbandonDrone`, `CmdAssist`, `CmdEngage`, `CmdGuard`, `CmdMineRepeatedly`, `CmdReconnectToDrones`, `CmdReturnBay`, `CmdReturnHome`, `CmdSalvage` |
| B | GetEntityAccess | Missing | `CmdUnanchor` |
| B | GetPlanetOrbitalRegistry | Attribute | `GetSettingsInfo`, `GetTaxRate`, `UpdateSettings` |
| B | GetPlanet | Attribute | `GetCommandPinsForPlanet`, `GetExtractorsForPlanet`, `GetFullNetworkForOwner`, `GetPlanetInfo`, `GetPlanetResourceInfo`, `GetProgramResultInfo`, `GetResourceData`, `UserAbandonPlanet`, `UserLaunchCommodities`, `UserTransferCommodities`, `UserUpdateNetwork` |
| P | bountyProxy | Manual | `AddToBounty`, `CancelSellKillRight`, `GetBounties`, `GetBountiesAndKillRights`, `GetKillRightsOnCharacters`, `GetMyBounties`, `GetMyKillRights`, `GetTopAllianceBounties`, `GetTopAllianceBountyHunters`, `GetTopCorpBounties`, `GetTopCorporationBountyHunters`, `GetTopPilotBounties`, `GetTopPilotBountyHunters`, `SearchAllianceBounties`, `SearchCharBounties`, `SearchCorpBounties`, `SellKillRight` |
| P | raffleProxy | Attribute | `AmIBanned`, `AwardItem`, `BuyRandomTickets`, `BuyTicket`, `CreateRaffle`, `FilteredGrab`, `GetActiveHistoricPrices`, `GetCreatedParticipated`, `GetMyActiveTickets`, `GetMyRaffleHistory`, `GetRaffle`, `Grab`, `SubscribeToRaffle`, `SubscribeToTickets`, `UnSubscribeFromTickets`, `UnsubscribeFromRaffle` |
| P | search | Manual | `Query`, `QuickQuery` |
| R | ProjectDiscovery | Manual | `get_is_player_entitled_to_tutorial_reward`, `get_maximum_bonus_samples`, `get_new_task`, `get_player_analysis_kredits`, `get_player_state`, `get_player_statistics`, `get_project_id`, `get_remaining_bonus_samples`, `get_total_needed_xp`, `get_tutorial_completion_status`, `get_tutorial_level`, `get_tutorial_xp_reward`, `give_tutorial_rewards`, `increase_tutorial_level`, `is_enabled`, `new_training_task`, `post_classification`, `skip_tutorial` |
| R | RWManager | Manual | `get_closest_rw_stations`, `solarsystem_contains_rw_instances` |
| R | abyssalMgr | Manual | `AbyssalEndGateActivation`, `AbyssalEntranceDeployment`, `AbyssalEntranceGateActivation`, `AbyssalGateActivation`, `ClientIsReady` |
| R | beyonce | Attribute | `GetCynoJammerState`, `GetFormations` |
| R | browserLockdownSvc | Attribute | `GetDefaultHomePage`, `GetFlaggedSitesHash`, `GetFlaggedSitesList`, `IsBrowserInLockdown` |
| R | communityTrackMgr | Attribute | `get_instance_attributes_public` |
| R | contextualOfferMgr | Attribute | `TrackOfferBuyPress`, `TrackOfferClosed`, `TrackOfferDelivered`, `TrackOfferPurchased`, `TrackOfferPurchasedSeen`, `TrackOfferSeen` |
| R | dynamicBountyMgr | Attribute | `GetOutputForClientSolarSystem` |
| R | dynamicResourceCacheMgr | Manual | `GetDBSMapData`, `GetDynamicResourceSettings`, `GetESSAgencyData`, `GetESSReserveBankKeys`, `GetESSSystemDetails` |
| R | encodedItems | Attribute | `DecodeItem` |
| R | essMgr | Attribute | `AttemptLinkToMainBank`, `AttemptLinkToReserveBank`, `GetDataForClientSolarSystem`, `GetMainBankTheftsForClientSolarSystem`, `GetReserveBankTheftsForClientSolarSystem`, `IsClientLinkedToReserveBank`, `RequestMainBankUnlink`, `RequestReserveBankUnlink`, `RequestUnlockReserveBank` |
| R | facWarMgr | Manual | `CheckForRankChange`, `GetAllianceWarFactionID`, `GetCharacterRankInfo`, `GetCorpFactionalWarStatus`, `GetCorporationWarFactionID`, `GetFactionCorporations`, `GetFactionMilitiaCorporation`, `GetMyCharacterRankInfo`, `GetMyCharacterRankOverview`, `GetStats_Alliance`, `GetStats_Character`, `GetStats_Corp`, `GetStats_FactionInfo`, `GetStats_Militia`, `GetStats_TopAndAllKillsAndVPs`, `JoinFactionAsAlliance`, `JoinFactionAsCharacter`, `JoinFactionAsCorporation`, `LeaveFactionAsAlliance`, `LeaveFactionAsCorporation`, `WithdrawJoinFactionAsAlliance`, `WithdrawJoinFactionAsCorporation`, `WithdrawLeaveFactionAsAlliance`, `WithdrawLeaveFactionAsCorporation` |
| R | fighterMgr | Attribute | `CmdAbandonFighter`, `CmdActivateAbilitySlots`, `CmdDeactivateAbilitySlots`, `CmdScoopAbandonedFighterFromSpace`, `ExecuteMovementCommandOnFighters`, `GetFightersForShip`, `LaunchFightersFromTubes`, `LoadFightersToTube`, `RecallFightersToTubes`, `UnloadTubeToFighterBay` |
| R | fwCharacterEnlistmentMgr | Manual | `CreateMyDirectEnlistment`, `GetCorpAllowedEnlistmentFactions`, `GetMyDirectEnlistmentCooldownTimestamp`, `GetMyDirectEnlistmentDate`, `GetMyEnlistment`, `RemoveMyDirectEnlistment`, `SetMyCorpAllowedEnlistmentFactions` |
| R | fwVictoryPointMgr | Manual | `GetAllVictoryPointStates`, `GetLocalVictoryPointState` |
| R | fwWarzoneSolarsystem | Attribute | `GetAllWarzones`, `GetAllWarzonesOccupationStates`, `GetAllWarzonesOccupationStatesUncached`, `GetHQSystemIDs`, `GetLocalOccupationState` |
| R | hackingMgr | Manual | `ClickedOnTile`, `QuitHackingAttempt`, `StartNewGameInstance`, `UsedUtilityElement`, `UsedUtilityElementOnVirus` |
| R | inSpaceCompressionMgr | Attribute | `CompressItemInSpace` |
| R | killRightMgr | Attribute | `ActivateKillRight`, `BuyKillRight` |
| R | lookupSvc | Manual | `LookupEvePlayerCharacters`, `LookupKnownLocationsByGroup`, `LookupNoneNPCAccountOwners`, `LookupOwners`, `LookupPCOwners`, `LookupWarableCorporationsOrAlliances` |
| R | miningScanMgr | Attribute | `perform_scan` |
| R | overviewPresetMgr | Manual | `GetStoredPreset`, `StoreLinkAndGetID` |
| R | planetMgr | Attribute | `DeleteLaunch`, `GetMyLaunchesDetails`, `GetPlanetsForChar` |
| R | pvpFilamentMgr | Manual | `AbyssalPVPEndGateActivation`, `GetActiveEvents`, `GetAllEvents`, `GetCharacterStatistics`, `GetLeaderboard`, `GetMostRecentEvent`, `GetNextEventDate`, `JoinPVPQueue`, `LeavePVPQueue` |
| R | randomJumpMgr | Manual | `ActivateRandomJumpFilament` |
| R | repackagingSvc | Attribute | `RepackageItems` |
| R | rewardMgr | Manual | `GetDelayedRewardsByGroupIDs`, `GetRewardLPLogs` |
| R | scanMgr | Manual | `GetSystemScanMgr`, `SignalTrackerRegister` |
| R | shipCasterLandingPadMgr | Manual | `GetAllLandingPads`, `GetFactionLandingPads` |
| R | shipCasterLauncherMgr | Manual | `GetFactionsWithShipcaster` |
| R | shipKillCounter | Attribute | `GetItemKillCountPlayer` |
| R | shipStanceMgr | Attribute | `SetShipStance` |
| R | shipcasterTravelMgr | Manual | `CmdJumpThroughShipcaster` |
| R | solarsystemInterferenceMgr | Attribute | `GetAllInterferenceBands`, `GetLocalInterferenceState` |
| R | standingMgr | Attribute | `GetCharStandings`, `GetNPCNPCStandings`, `GetStandingCompositions`, `GetStandingTransactions` |
| R | starterShipcasterTravelMgr | Manual | `CanCharacterJump`, `CmdJumpThroughStarterShipcaster` |
| R | storeManager | Manual | `buy_offer`, `can_purchase_offer`, `get_categories`, `get_offers`, `get_products` |
| R | superWeaponMgr | Attribute | `ActivateSinglePointTargetedModule`, `ActivateSlashModule` |
| R | warpVectorMgr | Manual | `UseVector` |
| R | wormholeMgr | Manual | `GetWormholePolarization`, `WormholeJump` |
