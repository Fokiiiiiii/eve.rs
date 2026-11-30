# V24.02 method sweep: EveJS and eve.rs

The same client swept both servers using separate, newly created characters.
Compare the actual request arguments and client consumers before interpreting
the raw diff. In particular, some bound calls use invalid contexts, and packet
lengths, list lengths and numeric representations can differ without changing
what the client sees. The matrix records observed differences rather than
asserting parity of the entire service.

## Confirmed changes

| RPC | Capture and client evidence | Change |
| --- | --- | --- |
| `corpRegistry.InsertInvitation` | An NPC corporation was refused as `CUSTOM_CORPORATION_REQUIRED` in the Host and surfaced as a runtime error. The corporation UI invokes the bound registry and can display the same `CrpAccessDenied` refusal that EveJS sent. | Map the domain refusal at the Host boundary. |
| `corpRegistry.SetAccountKey` | The sweep omitted the wallet division; the observed runtime error was `MEMBER_NOT_FOUND`. A pilot in an NPC corporation cannot switch divisions even when the wallet UI supplies one. EveJS sent `CrpAccessDenied`. | Preserve the authorization check and send a client readable refusal. |
| `officeManager.MachoBindObject` | The sweep called bind with no location. The office moniker normally supplies one; a missing or vanished location must refuse without a runtime error. | Send a UserError with a readable reason for missing and unknown locations. |
| `dynamicResourceCacheMgr.GetESSAgencyData` | The reply arrived about 19.5 seconds after the request, beyond the 8-second watchdog. The Agency reads `currentOutput`, `mainValue`, `reserveValue` and `vaultOpen` by system ID. | Project the persisted summary fields in one query instead of loading links and histories for every system. |
| `dynamicResourceCacheMgr.GetESSReserveBankKeys` | The reply arrived about 11.5 seconds after the request, just after the Agency response. The client iterates key type IDs for the current system. | Remove the preceding Agency bottleneck and avoid reading bank state if the ID or quadrant is absent. Accept both integer wire representations for a valid system ID. |
| `corpRegistry.GetCorpWelcomeMail` | The edit window reads the body, editor and edit date by name and invalidates its local cache on `OnCorporationWelcomeMailChanged`. | Persist the last editor and date alongside the body, return them in a KeyVal, and notify corporation members after the reply. |
| `corpRegistry.GetMemberTrackingInfoSimple` | The non-director client reads named row fields such as `characterID`, `title` and `lastOnline`. | Use the existing packed row descriptor and omit director-only values. |
| `charUnboundMgr.GetCharacterSelectionData` | The timer UI reads `trainingEnds` on each entry. The prior tuple of two `None` values is truthy and fails on the first entry. | Read the authenticated account's active extra slots and return one row per active timer, or an empty tuple. |
| `config.GetBlackListedPlanets` | The Agency uses membership to hide blocked planets. EveJS's `config/blacklistedPlanets.json` identifies its 180 IDs as a V24.02 Tranquility policy snapshot; the entries match the reference RPC. | Package the IDs as versioned policy data and return a Python set. |
| `loginCampaignManager.get_client_campaign_state` | Before character selection, the candidate returned `None` for a campaign that was available later in the session. The client caches the initial state. | Let authenticated accounts read their campaign state before selection; the write path still checks the selected character. |

Focused regression cases cover the bound corporation and office routes,
persisted Agency summaries on the wire, and the reserve key reply. Additional
cases cover the mission, faction warfare, industry and editor changes in the
table below. The build and tests were not run for this triage.

## A and C verdicts

- **Fixed**: a client visible defect addressed in this change.
- **Defect**: client impact established; no fix included.
- **Not a defect**: invalid sweep context, data difference, compatible shape,
  or reference behavior that the client does not require.
- **Cannot decide**: the consumer is known, but the captures do not establish
  equivalent inputs or gameplay state.

The A and C files contain **205** unique entries. The matrix has **18 fixed**,
**178 not defects**, and **9 cannot decide**. Of the 67 rows revisited here,
**11 are newly fixed**, **47 are not defects**, and **9 cannot be decided**.
The previously open GetMissionKeywords defect is also fixed. The table above
includes **4 additional fixes** outside A/C: three runtime errors and the Reserve
Bank Keys watchdog expiry. B (24 reverse mismatches) and D (81 different
refusals) were used to investigate the reported failures; the table does not
assign a verdict to every B/D entry.

Some shape diffs pair the wrong replies under the same method label. In those
cases the packet matching by connection and Macho call ID and the current
service contract take precedence. `None.` is the sweep label for a bound
method; the service is resolved from the bind when relevant.

File and line citations in the triage refer to the decompiled V24.02 client.
The dungeon editor list comes from the SDE only. The reference also lists
dungeons from its installed client catalog; that client-derived table is not
committed to this repository. Installed room layouts remain the source for room
selection.

### A — Reference returned, candidate refused

| Method | Verdict | Reason |
| --- | --- | --- |
| `None.CancelAddTarget` | Not a defect | Capture omits the target ID required by the client callsites in `targetMgr.py` and `menusvc.py`; the resulting refusal does not establish a valid-call failure. |
| `None.ClearTargets` | Cannot decide | The client clears targets through the ship's Dogma moniker and ignores the result (`eve/client/script/parklife/targetMgr.py:1419–1420`). The sweep does not establish a living ship in space when DeniedShipChanged was returned. |
| `None.ExecuteActions` | Not a defect | The `corpRegistry` callsite takes target IDs and actions; the captured empty tuple is malformed for this operation. |
| `None.FitFitting` | Not a defect | The fitting client supplies ship, type, items, location, and fitting options; the empty capture cannot validate a successful fitting request. |
| `None.GetBulletins` | Not a defect | The client caches and iterates the bulletin result (`eve/client/script/ui/services/corporation/base_corporation.py:889–894`). Candidate calls also succeeded after the session budget refusal. |
| `None.GetDamageForCrystals` | Not a defect | `inventorysvc.py` passes crystal IDs; the empty captured tuple is invalid input for the bulk lookup. |
| `None.GetMemberIDsByQuery` | Not a defect | The client supplies query text and search flags; the capture has no arguments and the candidate reports invalid corporation arguments. |
| `None.GetMembersByIds` | Not a defect | The client supplies member IDs; the empty captured tuple is invalid and cannot demonstrate a failure for an actual member lookup. |
| `None.GetTargeters` | Cannot decide | Target refresh iterates the targeters and emits notifications (`eve/client/script/environment/godma.py:2366–2367`). DeniedShipChanged was observed without evidence of an active in-space ship. |
| `None.GetTargets` | Cannot decide | Target refresh iterates target IDs (`eve/client/script/environment/godma.py:2362–2364`). The capture does not establish that the active in-space ship survived the session change. |
| `None.RemoveTarget` | Cannot decide | Unlock passes an ID from the current target set (`eve/client/script/parklife/targetMgr.py:1383–1386`). The sweep reused an object ID without establishing that the candidate had the corresponding locked target. |
| `None.RemoveTargets` | Not a defect | The client supplies a target-ID collection; the captured empty tuple is not a valid operation payload. |
| `None.SplitStack` | Not a defect | The client split-stack flow supplies station, item, quantity, ownership, and flag data; the captured empty tuple is malformed. |
| `None.UpdateMembers` | Not a defect | The client supplies updated member rows; the empty capture does not test a valid update request. |
| `None.UpdateTitles` | Not a defect | The client supplies title data; the empty capture cannot establish that a valid title update is rejected. |
| `RWManager.get_closest_rw_stations` | Not a defect | `lpStoreSvc.py` passes the current solar-system ID; the captured zero-argument call is malformed. |
| `abyssal_content_manager.generate_abyss_npc_spawn_report` | Not a defect | The candidate correctly returns a staff-only refusal for this QA/GM operation; the sweep runs as a normal character. |
| `agentMgr.MachoBindObject` | Not a defect | The agent moniker supplies the agent ID (`eve/common/script/net/eveMoniker.py:151–157`); matching nonempty binds succeeded. The definite refusal was on the argumentless probe. |
| `authentication.AmUnderage` | Not a defect | `antiaddiction.py` passes a JWT token; the zero-argument capture is invalid. |
| `authentication.SetLanguageID` | Not a defect | `gameui.py` passes the selected language ID; the zero-argument capture is invalid. |
| `bannedwords.check_search_words_allowed` | Not a defect | Client search flows pass the search text; the empty capture does not represent a valid moderation check. |
| `bannedwords.check_words_allowed` | Not a defect | Client editing flows pass the text being checked; the empty capture is malformed. |
| `bannedwords.fetch_regexes` | Not a defect | The client requests a regex type; the empty capture omits the required selector. |
| `bountyProxy.GMClearBountyCache` | Not a defect | This is a GM-only operation and the candidate's explicit unsupported-GM refusal is client-readable. |
| `bountyProxy.GMReimburseBounties` | Not a defect | This is a GM-only operation and the candidate's explicit unsupported-GM refusal is client-readable. |
| `charFittingMgr.DeleteFitting` | Not a defect | The client supplies owner and fitting IDs; the empty capture does not show that an existing fitting is rejected. |
| `charFittingMgr.DeleteManyFittings` | Not a defect | The client supplies owner-to-fitting-ID batches; the empty capture is invalid batch input. |
| `charFittingMgr.SaveManyFittings` | Not a defect | The client supplies fitting records; the empty capture is invalid batch input. |
| `charMgr.BlockOwners` | Not a defect | The address-book client passes owner IDs; the empty capture is not a valid block request. |
| `charMgr.DeleteContacts` | Not a defect | The address-book client passes contact IDs; the empty capture is malformed. |
| `charMgr.EditContactsRelationshipID` | Not a defect | The client passes contact IDs and a relationship ID; the empty capture cannot establish a valid-call failure. |
| `charMgr.SaveCharacterSetting` | Not a defect | The capture includes a valid `mailSettings` key/value call and the candidate results record an OK outcome. |
| `charMgr.UnblockOwners` | Not a defect | The address-book client passes blocked-owner IDs; the empty capture is not a valid unblock request. |
| `clientStatLogger.LogString` | Not a defect | The capture is empty while client callsites pass a log string; this sweep request is malformed. |
| `communityTrackMgr.get_instance_attributes_public` | Not a defect | The client passes a community instance ID; the empty capture omits the required identifier. |
| `config.GetLocationsLocal` | Not a defect | The query requires a list of identifiers; the empty capture is not a meaningful location lookup. |
| `config.GetMultiAllianceShortNamesEx` | Not a defect | The query requires alliance identifiers; the empty capture is malformed. |
| `config.GetPositionsEx` | Not a defect | The query requires item/position identifiers; the empty capture is malformed. |
| `contextualOfferMgr.TrackOfferBuyPress` | Not a defect | The client tracks an actual offer ID; the empty capture contains no offer to track. |
| `contextualOfferMgr.TrackOfferClosed` | Not a defect | The client tracks an actual offer ID; the empty capture contains no offer to track. |
| `contextualOfferMgr.TrackOfferDelivered` | Not a defect | The client tracks an actual offer ID; the empty capture contains no offer to track. |
| `contextualOfferMgr.TrackOfferPurchased` | Not a defect | The client tracks an actual offer ID; the empty capture contains no offer to track. |
| `contextualOfferMgr.TrackOfferPurchasedSeen` | Not a defect | The client tracks an actual offer ID; the empty capture contains no offer to track. |
| `contextualOfferMgr.TrackOfferSeen` | Not a defect | The client tracks an actual offer ID; the empty capture contains no offer to track. |
| `contractProxy.AcceptContract` | Not a defect | The client passes a contract ID and corporation flag; the empty capture tests no existing offer. |
| `contractProxy.CompleteContract` | Not a defect | The client passes a contract ID and completion status; the empty capture is malformed. |
| `contractProxy.CreateContract` | Not a defect | The client builds a structured contract request; the empty capture does not exercise valid contract terms. |
| `contractProxy.DeleteContract` | Not a defect | The client passes an existing contract ID; the empty capture does not establish a valid deletion failure. |
| `contractProxy.DeleteContractNotification` | Not a defect | The client passes a contract ID and ownership scope; the empty capture is malformed. |
| `contractProxy.DeleteMultipleContracts` | Not a defect | The client passes contract IDs; the empty capture contains no contracts to delete. |
| `contractProxy.DeleteNotification` | Not a defect | The client passes a contract ID and corporation flag; the empty capture is malformed. |
| `contractProxy.GM_ExpireContract` | Not a defect | The client callsite is an explicit GM action and the capture omits its contract ID; no ordinary-user behavior is implicated. |
| `contractProxy.GetContract` | Not a defect | Client callers pass a contract ID; the empty capture cannot test retrieval of a real contract. |
| `contractProxy.GetContractListForOwner` | Not a defect | Client callers pass owner and list filters; the empty capture does not request a valid list. |
| `contractProxy.SplitStack` | Not a defect | The contract client passes station/item/quantity and related fields; the empty capture is malformed. |
| `corpStationMgr.MachoBindObject` | Not a defect | The station moniker binds with the station ID (`eve/common/script/net/eveMoniker.py:104–111`). Both servers bound the captured station; the refusal was for missing bind parameters. |
| `corpmgr.GetAggressionSettingsForCorps` | Not a defect | The client passes corporation IDs; the empty capture is invalid and the candidate returns an argument refusal. |
| `custom_agency_provider.warp_to_content` | Not a defect | `customContentPiece.py` passes an agency-content ID; the zero-argument capture is malformed. |
| `eventLog.LogClientEvent` | Not a defect | Client event callsites send category, column names, and event values; the empty capture is malformed telemetry input. |
| `eventLog.LogClientStats` | Not a defect | The capture contains real login/stat packages, but this is telemetry without a client-visible gameplay effect; the refusal does not establish a broken client feature. |
| `facWarMgr.DonateLPsToSolarSystem` | Not a defect | The client passes LP amounts; the empty capture has no donation payload and the candidate's not-enlisted refusal matches the test character state. |
| `fighterMgr.CmdAbandonFighter` | Not a defect | The client passes a fighter ID; the empty capture has no fighter, and candidate refusal is consistent with no fighter in space. |
| `fighterMgr.CmdScoopAbandonedFighterFromSpace` | Not a defect | The client passes fighter and destination-flag IDs; the empty capture is not a valid scoop request. |
| `fighterMgr.ExecuteMovementCommandOnFighters` | Not a defect | The client passes fighter IDs and a movement command; the empty capture does not exercise a valid squadron command. |
| `fighterMgr.LoadFightersToTube` | Not a defect | The client passes fighter and tube IDs; the empty capture cannot test a valid load. |
| `fighterMgr.UnloadTubeToFighterBay` | Not a defect | The client passes a tube flag; the empty capture cannot test a valid unload. |
| `fleetMgr.ForceLeaveFleet` | Not a defect | The zero-argument call is valid, but capture repeats it until `SessionRpcBudgetExceeded`; the sweep does not show failure on a single normal leave action. |
| `hackingMgr.StartNewGameInstance` | Not a defect | The client callsite supplies analyzer/game parameters; the empty capture has no valid analyzer, while standalone practice requires QA role. |
| `home_station.reset_remote_change_time` | Not a defect | The candidate reports the intended QA-role restriction for a test-only reset operation. |
| `inSpaceCompressionMgr.CompressItemInSpace` | Not a defect | The client passes an item and compression facility; the empty capture does not identify an eligible item in the active ship. |
| `infoGatheringMgr.LogInfoEventsFromClient` | Not a defect | The client sends an event collection; the empty capture is invalid input for this telemetry call. |
| `ingamereport.report_exploit_abuse` | Not a defect | The client supplies report details; the empty capture is malformed and contains no user report. |
| `ingamereport.report_gambling` | Not a defect | The client supplies report details; the empty capture is malformed and contains no user report. |
| `ingamereport.report_inappropriate_character_name` | Not a defect | The client supplies a character ID and comments; the empty capture is malformed. |
| `ingamereport.report_inappropriate_language` | Not a defect | The client supplies character, comments, chat time/channel, and content; the empty capture is malformed. |
| `ingamereport.report_macro_use` | Not a defect | The client supplies a character ID and comments; the empty capture is malformed. |
| `ingamereport.report_offensive_mail` | Not a defect | The client supplies a character ID and comments; the empty capture is malformed. |
| `ingamereport.report_other` | Not a defect | The client supplies report details; the empty capture is malformed and contains no user report. |
| `ingamereport.report_questionable_transaction` | Not a defect | The client supplies a character ID and comments; the empty capture is malformed. |
| `invbroker.MachoBindObject` | Not a defect | The client supplies location and location group (`eve/common/script/net/eveMoniker.py:114–130`). The paired station binds worked; refusing an empty bind is compatible. |

### C — Different reply shape

| Method | Verdict | Reason |
| --- | --- | --- |
| `LPStoreMgr.GetAvailableOffersFromCorp` | Not a defect | The LP store reads requirement pairs by iteration and indexing; tuples retain both values. |
| `LPSvc.GetAllMyCharacterWalletLPBalances` | Not a defect | The wallet iterates the rows and reads row[0] and row[1]; both rowsets supply that interface. |
| `None.CanLeaveCurrentCorporation` | Not a defect | The corporation home only requests the leave decision for player corporations and uses the refusal reason to choose the action (`eve/client/script/ui/shared/neocom/corporation/corp_ui_home.py:95–101`). The probe compared NPC corporation memberships. |
| `None.GetAllInfo` | Cannot decide | The client primes ship state and applies optional character attribute overrides (`eve/client/script/environment/godma.py:2427–2449`). The captures have different ships and item IDs; the result does not establish that any applied override was incorrect. |
| `None.GetAvailableTurretSlots` | Not a defect | The tutorial and node graph consume a numeric count; a reference None is not the client contract. |
| `None.GetBoosters` | Not a defect | The actual skillHandler replies paired by connection and call ID are dictionaries; the dictionary-versus-bool diff is mispaired. |
| `None.GetCapacity` | Not a defect | Client consumes `used` and `capacity` numerically; int-to-float marshal differences remain arithmetic-compatible. |
| `None.GetCorpWelcomeMail` | Fixed | The edit window reads welcomeMail, characterID and changeDate as attributes; the previous string could not supply them. |
| `None.GetCorporation` | Not a defect | The registry answer is read as a named row (`eve/client/script/ui/services/corporation/bco_corporations.py:42–54`). The compared NPC corporations differ, and both rows have the same header, with text in Python str or unicode. |
| `None.GetEveOwners` | Not a defect | The one-row count difference is consistent with different character and corporation data; the collection is still iterable. |
| `None.GetInfoServiceDetails` | Not a defect | The information window iterates details.services; list and tuple both provide those entries. |
| `None.GetInfoWindowDataForChar` | Not a defect | The character info window accepts blank corporation data and only reads title fields when a result exists (`eve/client/script/ui/shared/info/characterInfoWindow.py:65–89`). The probed ID is not shared candidate character state. |
| `None.GetLabels` | Not a defect | The address book caches corporation labels as a mapping (`eve/client/script/ui/shared/neocom/addressBook/addressbookService.py:1015–1034`). Both empty mappings support the accesses here. |
| `None.GetLocationalRoles` | Not a defect | The director path checks membership in the returned collection (`eve/client/script/ui/services/corporation/bco_members.py:195–209`). The candidate role list can be used directly; the reference None from this probe could not. |
| `None.GetMemberTrackingInfoSimple` | Fixed | The non-director tracking screen reads member.characterID and other named fields; replies now contain packed rows with named columns. |
| `None.GetMembersPaged` | Not a defect | The reported difference is the number of membership rows, not the page envelope. |
| `None.GetMissionKeywords` | Fixed | The agent client merges the returned dictionary into the localization arguments (`eve/client/script/ui/station/agents/agents.py:612–620, 626–655`). Use mission and agent data for the dungeon and reward arguments and supply the named objective arguments for held missions. |
| `None.GetNumberOfPotentialCEOs` | Not a defect | The fresh-character lists differ in length; no container mismatch or eligible candidate loss is established. |
| `None.GetPriceForClone` | Not a defect | Client consumes clone price as a numeric cost; int-to-float representation alone does not change the value consumed. |
| `None.GetRecentKills` | Not a defect | The kill report sends a page size and offset and then iterates named kill IDs (`eve/client/script/ui/shared/neocom/corporation/corp_ui_killreports.py:76–91`). The sweep omitted both arguments; the candidate's later iterable reply is not required to carry the reference cache envelope. |
| `None.GetRecentLosses` | Not a defect | The loss report sends a page size and offset and then iterates named kill IDs (`eve/client/script/ui/shared/neocom/corporation/corp_ui_killreports.py:82–91`). The probe omitted both arguments; the cache wrapper is removed before the client sees rows. |
| `None.GetSecurityStatusTransactions` | Not a defect | The records are iterable in both replies; the sweep supplies no transaction data to show any missing client field. |
| `None.GetSharesByShareholder` | Not a defect | The client indexes both paths by corporationID (`eve/client/script/ui/services/corporation/bco_shares.py:29–38`). Both descriptors carry the index and share quantity; the candidate's additional column does not affect indexing. |
| `None.GetSkillHistory` | Not a defect | An empty list is iterable and the skill history panel does not access fields until it sees a row. |
| `None.GetStandingGainsForMission` | Fixed | The preview adds returned deltas to faction, corporation and agent standings (`evemissions/client/missioncontroller.py:217–235`; `eve/client/script/ui/services/standingsvc.py:228–242`). The old projection omitted basic completion gains, scaled fixed gains again, and could return an owner absent from the client dictionary. Preview the effects of the same terms used at completion. |
| `None.GetTitles` | Not a defect | The UI reads titles by titleID, titleName and their role fields (`eve/client/script/ui/services/corporation/bco_titles.py:62–70`; `eve/client/script/ui/shared/neocom/corporation/corp_ui_member_titles.py:772–808`). The extra corporationID is unused there; the zero-row snapshot is for an NPC corporation, and player corps have sixteen title slots. |
| `None.InitiateModuleRepairMany` | Not a defect | The three result sequences are unpacked positionally; the empty tuple/list distinction preserves this contract. |
| `None.ItemGetInfo` | Cannot decide | The client skips an absent item, otherwise applying its attributes and effects (`eve/client/script/environment/godma.py:1630–1635`). The probed ID is not established as the same live dogma item on both servers. |
| `None.List` | Not a defect | Inventory consumes List as an iterable of rows with itemID (`eve/client/script/environment/invCache.py:875–880`). The label mixes different inventory objects; the matched charMgr binds return iterable item rows on both servers. |
| `None.ListStations` | Not a defect | The global assets browser indexes by stationID (`eve/client/script/ui/shared/assetsWindow.py:441`; `eve/client/script/environment/invCache.py:831–840`). Both the packed and legacy rowsets support Index, and the later candidate calls returned the named fields. |
| `None.ValidateInstallJumpClone` | Not a defect | The installation result is an unpackable status and parameters pair in either sequence type. |
| `ProjectDiscovery.get_new_task` | Not a defect | The Project Discovery game uses task fields to load the drawing and image UI (`projectdiscovery/client/projects/covid/gameplaymodes/covidproject.py:222–241`). Python int and long support the same dimensions and counts; the task data comes from independently selected samples. |
| `ProjectDiscovery.get_player_statistics` | Not a defect | Both headers explicitly handle the player-not-in-database code with an initial score (`projectdiscovery/client/ui/projectdiscoveryheader.py:250–264`; `projectdiscovery/client/projects/subcellular/subcellularwindow.py:426–441`). A server without statistics can return this form. |
| `accessGroupBookmarkMgr.GetMyActiveBookmarks` | Not a defect | The client unpacks the pair of folder and bookmark collections; a list of two has the same unpacking behavior. |
| `accessGroupBookmarkMgr.SearchFoldersWithAdminAccess` | Not a defect | The panel iterates its accessible folder results; row count can differ with the account's folders. |
| `account.GetDefaultContactCost` | Not a defect | The consumer needs a cost value or the -1 sentinel; the candidate numeric value has the required type. |
| `account.GetTransactions` | Not a defect | The captures have different transaction counts for fresh characters; no column difference is reported. |
| `achievementTrackerMgr.GetCompletedAchievementsAndClientEventCount` | Not a defect | The missing keys are individual achievement and event records, which depend on character progress. |
| `agentMgr.GetAgents` | Not a defect | The client clones and indexes the table by column name (`eve/client/script/ui/station/agents/agents.py:89–100`). All indexed fields exist; row counts and additional columns are independent, and no agent consumer of the reference-only gender column was found in the agent, Agency or info paths. |
| `agentMgr.GetDisabledMissions` | Not a defect | The count of configured disabled missions can differ; neither side loses the collection contract. |
| `agentMgr.GetMessagesForEpicArcMissions` | Fixed | The epic arc controller looks up the journal message type and mission ID (`eve/client/script/ui/shared/epicArcs/epicArcController.py:68–75`). The candidate supplied empty maps despite the installed client data having those IDs. Populate the maps from the client mission export. |
| `alert.SendClientStackTraceAlert` | Not a defect | The diff is Python int versus long for a numeric identifier; both are valid Python integer values. |
| `authentication.AccruedTime` | Not a defect | The login history maps over sessions and unpacks three values (`eve/client/script/ui/login/antiaddiction.py:67–69, 118–125`). An empty tuple and a list of valid persisted sessions both satisfy the consumer. |
| `bountyProxy.GetBounties` | Not a defect | The bounty service supplies the target ID list (`eve/client/script/ui/shared/bountySvc.py:145–148`). The no-argument probe mixed different server records and did not exercise a positive target lookup. |
| `bountyProxy.GetBountiesAndKillRights` | Not a defect | The client sends both target lists and handles the paired results (`eve/client/script/ui/shared/bountySvc.py:300–306`). The sweep supplied neither list; numeric bounty values and independent owner lists do not establish a failure. |
| `calendarProxy.GetEventList` | Not a defect | The calendar extends its list only for non-None chunks, and empty chunks add nothing (`eve/client/script/ui/services/eveCalendarsvc.py:235–247`). The captured events were from independent calendars. |
| `charMgr.GetCharacterSettings` | Not a defect | characterSettingsSvc indexes, assigns and deletes by key; the candidate dict supports all three operations. |
| `charMgr.GetContactList` | Not a defect | The address book iterates addresses and blocked entries by field name (`eve/client/script/ui/shared/neocom/addressBook/addressbookService.py:222–238`). Both rowset classes provide these accesses. |
| `charMgr.GetOwnerNoteLabels` | Not a defect | The notepad reads label and noteID from the materialized Rowset rows; list versus tuple in Rowset.lines is internal. |
| `charMgr.GetPrivateInfo` | Not a defect | The member editor sends the member ID and reads private row fields (`eve/client/script/ui/shared/neocom/corporation/corp_dlg_edit_member.py:148–153, 278–288`). The argumentless probe is not an authorized member lookup. |
| `charMgr.GetPrivateInfoOnCorpChange` | Not a defect | The caller reads attributes from the decoded value; the cache envelope is unwrapped by the reference's RPC layer. |
| `charMgr.GetPublicInfo3` | Not a defect | Character info checks for None before reading the first public row (`eve/client/script/ui/shared/info/characterInfoWindow.py:65–71`). The request used an ID without a matching candidate character. |
| `charMgr.ListIncludingContainers` | Not a defect | The assets client opens a charMgr inventory moniker, then invokes ListIncludingContainers on it and iterates rows (`eve/client/script/environment/invCache.py:524, 882–887`). The None came from a direct unbound request; the bound route uses the registered inventory context. |
| `charUnboundMgr.GetCharacterInfo` | Not a defect | The petition window calls with no arguments before selection and iterates account characters (`eve/client/script/ui/shared/neocom/petitionWindow.py:56–64`). The candidate list satisfies that contract; the reference None would fail there. |
| `charUnboundMgr.GetCharacterSelectionData` | Fixed | The training counter dereferences trainingEnds on each entry; the reply now contains active timer rows, or an empty tuple. |
| `charUnboundMgr.GetQAStarterSystemIDs` | Not a defect | The QA selector can iterate both containers; available starter systems can differ by configuration. |
| `chatAuthenticationService.GetAuthenticationToken` | Not a defect | The XMPP client uses the returned credential when present and otherwise falls back to its local default (`xmppchatclient/xmppchatsvc.py:302, 317–323`). Capture pairing shows a string, not the unrelated dict in the diff. |
| `config.GetAllianceShortNamesEx` | Not a defect | The no-ID sweep receives an empty recordset on the candidate; there is no valid requested name to lose. |
| `config.GetAverageMarketPrices` | Not a defect | typeHelpers treats an absent price as None; sales averages and adjusted prices are independent, and both numeric types work. |
| `config.GetBlackListedPlanets` | Fixed | The Agency membership checks were missing 180 excluded planets; the V24.02 policy is supplied as a Python set. |
| `config.GetCorpTickerNamesEx` | Not a defect | An empty recordset for the no-ID request is usable by the config loader. |
| `config.GetLocationsEx` | Not a defect | The empty sweep request does not establish a missing valid location; clients can consume a recordset with no rows. |
| `config.GetMultiCorpTickerNamesEx` | Not a defect | The corporation ticker cache primes a batch and consumes rows by corporationID (`eve/common/script/sys/eveCfg.py:480`; `carbon/common/script/sys/cfg.py:501`). The missing row was for a player corporation that was not shared between servers. |
| `config.GetOwnersEx` | Not a defect | An empty set of owner rows is valid when no IDs are requested. |
| `config.GetPositionEx` | Not a defect | The zero-row position recordset does not imply a missing position when the request contains no valid ID. |
| `contractProxy.SearchContracts` | Not a defect | searchTime represents an integer duration or value; Python long preserves the integer rather than changing the record shape. |
| `corpmgr.GetCorporationIDForCharacter` | Not a defect | The character window checks the resulting corporation ID before showing a link; the contract picker supplies a target ID (`eve/client/script/ui/shared/info/characterInfoWindow.py:106–119`; `eve/client/script/ui/shared/neocom/contracts/createContractWnd.py:1205`). The compared player ID was not shared candidate state. |
| `corpmgr.GetCorporations` | Not a defect | The corporation client supplies the corporation ID and consumes a named row (`eve/client/script/ui/services/corporation/bco_corporations.py:42–59`). The argumentless probe selected different corporations with the same row fields. |
| `corpmgr.GetPublicInfo` | Not a defect | The info window supplies a corporation ID; friendly fire is read through a separate RPC (`eve/client/script/ui/shared/info/corporationInfoWindow.py:49`; `eve/client/script/ui/shared/info/infosvc.py:1242–1247`). This argumentless probe compared unrelated rows. |
| `corporationSvc.GetAllCorpMedals` | Not a defect | The medals service unpacks the two cached values (`eve/client/script/ui/services/medals.py:60–62`). The cache wrappers yield the method result before the UI unpacks it (`carbon/common/script/net/ServiceCallGPCS.py:262`). |
| `corporationSvc.GetEmploymentRecord` | Not a defect | The faction dashboard indexes a real pilot's employment history for a faction start date (`fwwarzone/client/dashboard/fwWarzoneDashboard.py:353`). The compared ID existed only in reference state, so its one history entry does not establish a missing candidate record. |
| `corporationSvc.GetMedalDetails` | Not a defect | The medal window supplies a medal ID and reads the first named info row (`eve/client/script/ui/shared/info/infoContentBase.py:1453–1456`). Both probes omitted the medal ID; the difference shown is the empty graphics rowset class. |
| `corporationSvc.GetMedalsReceived` | Not a defect | The client unpacks two iterables and reads fields of their rows; the graphics Rowset/CRowset distinction preserves iteration. |
| `corporationSvc.GetMyCorporationInfo` | Not a defect | No V24.02 consumer found after searching the full decompiled Python tree for GetMyCorporationInfo, including corporation, info windows and transport wrappers. |
| `dogmaIM.MachoBindObject` | Cannot decide | The client builds dogmaIM's location bind and primes instance-specific data (`eve/common/script/net/eveMoniker.py:29–37`; `eve/client/script/environment/godma.py:2401–2412`). The valid bind worked; ships and attributes differ, so the nested payload comparison does not establish an error. |
| `dungeon.DEGetArchetypes` | Not changed | The editor uses these options as filters (`eve/client/script/ui/inflight/dungeoneditor.py:196–200`). Archetypes known only from the client dungeon catalog are not listed: that table is client data and is not committed. Developer tool only. |
| `dungeon.DEGetDungeons` | Not changed | The editor uses dungeonNameID to render the list and localizes it on selection (`eve/client/script/ui/inflight/dungeoneditor.py:142–151, 224–225`). Dungeons without an SDE name id stay without one: the client catalog that has them is not committed. Developer tool only. |
| `dungeon.DEGetFactions` | Not a defect | The reported extra faction row is a reference-data difference; no required field mismatch is shown. |
| `dungeon.DEGetRoomObjectPaletteData` | Fixed | The editor builds its palette and type chooser from the tuple-keyed groups and type rows (`eve/client/script/ui/inflight/dungeoneditor.py:1102–1124, 1440–1459`). Build that dictionary from the SDE group and type catalogs. |
| `dungeonInstanceCacheMgr.GetIceBeltsCount` | Not a defect | The keys describe the current universe's ice sites and can differ across server instances. |
| `dungeonInstanceCacheMgr.GetOreAnomaliesCount` | Not a defect | The key difference describes which systems currently have ore anomalies. |
| `dungeonInstanceCacheMgr.GetSignatureInstances` | Not a defect | Signature maps depend on generated instances; the raw key differences do not show a wrong map contract. |
| `dungeonInstanceCacheMgr.GetTriglavianSiteInstances` | Not a defect | The current site set differs; the difference is not a missing field on an otherwise shared site. |
| `dynamicBountyMgr.GetOutputForClientSolarSystem` | Not a defect | The actual paired replies are (1.0, False); dynamicResourceSvc unpacks exactly those two values. |
| `dynamicResourceCacheMgr.GetDynamicResourceSettings` | Not a defect | The fields missing from the reference comparison are server tuning terms; no V24.02 client read of those fields was found. |
| `dynamicResourceCacheMgr.GetESSAgencyData` | Fixed | The reply was about 19.5 seconds late, past the watchdog; the existing four-field summary now uses one DB query. |
| `facWarMgr.GetCorpFactionalWarStatus` | Not a defect | Enlistment reads the status fields (`eve/client/script/ui/shared/factionalWarfare/enlistmentFlow/enlistmentUtil.py:111`). The paired unwrapped status, faction and start date are all None on both servers. |
| `facWarMgr.GetCorporationWarFactionID` | Not a defect | The faction client uses an optional numeric faction ID (`eve/client/script/ui/services/facWarSvc.py:85–95`). The captured ID belongs to reference corporation state; the reference cache wrapper itself does not establish a non-None client value. |
| `facWarMgr.GetFactionCorporations` | Not a defect | The wrapper takes a faction ID (`eve/client/script/ui/services/facWarSvc.py:97–98`). No higher-level consumer was found in the decompiled Python tree, and the sweep omitted the required ID. |
| `facWarMgr.GetStats_FactionInfo` | Not a defect | The UI reads counts by faction and attribute name (`fwwarzone/client/dashboard/statisticsController.py:55–73, 92`). The candidate provides those names; live member and system counts need not match across instances. |
| `facilityManager.GetFacilities` | Fixed | The industry client primes the facilities and computes tax from facility.tax (`eve/client/script/industry/facilitySvc.py:128–144`; `eve/client/script/industry/mixins.py:701–707`). Apply the NPC industry rate; numeric ID widths and list/tuple modifier sequences do not affect this consumer. |
| `facilityManager.GetFacility` | Fixed | The direct facility read primes the same tax field used in the job price (`eve/client/script/industry/facilitySvc.py:66–72`; `industry/job.py:450–456`). Use the same NPC rate as the listing and authoritative job calculation. |
| `facilityManager.GetFacilityLocations` | Not a defect | The same owner and item identifiers are returned as Python long instead of int, both exact integer types. |
| `facilityManager.GetFacilityTaxes` | Not a defect | FacilityTaxWindow explicitly renders None as the unset zero-rate UI value. |
| `fleetObjectHandler.MachoBindObject` | Not a defect | The fleet moniker passes session.fleetid or an explicit fleet ID (`eve/common/script/net/eveMoniker.py:205–208`). The reference's argumentless handle is not the valid client shape; the candidate bound its actual fleet. |
| `fleetObjectHandler.MachoResolveObject` | Cannot decide | Fleet resolution uses the fleet ID, and a None resolution fails on the caller (`eve/common/script/net/eveMoniker.py:205–208`; `carbon/common/script/net/moniker.py:232–241`). The probed fleet ID is not established to exist in candidate state; its actual fleet resolved. |
| `fwCharacterEnlistmentMgr.GetCorpAllowedEnlistmentFactions` | Fixed | The corporation home displays allowed militias and the enlistment UI rejects factions absent from a player corp's list (`eve/client/script/ui/shared/neocom/corporation/corp_ui_home.py:413–417`; `factionwarfare/client/enlistmentChecks.py:69–75`). Distinguish an unset list, which permits all six militias, from a saved empty list. |
| `fwCharacterEnlistmentMgr.GetMyEnlistment` | Not a defect | fwEnlistmentSvc unpacks three fields; a three-element list and tuple are equivalent for this caller. |
| `fwVictoryPointMgr.GetAllVictoryPointStates` | Not a defect | The consumer looks up one system, defaulting to None (`eve/client/script/ui/services/fwVictoryPointSvc.py:43–48`). Both maps carry VictoryPointState rows with the same fields; the set of recorded systems differs. |
| `fwVictoryPointMgr.GetLocalVictoryPointState` | Not a defect | fwVictoryPointSvc unpacks the system and point state; list and tuple satisfy it identically. |
| `fwWarzoneSolarsystem.GetAllWarzonesOccupationStates` | Fixed | The warzone map reads dateTaken and attackerID (`fwwarzone/client/dashboard/mapData.py:113–120`; `fwwarzone/client/dashboard/fwMapStar.py:78–89`). Return the client's OccupationState, including the persisted capture date when known. |
| `fwWarzoneSolarsystem.GetAllWarzonesOccupationStatesUncached` | Fixed | Debug reload repopulates the same map with the uncached endpoint (`fwwarzone/client/dashboard/warzoneMapPanel.py:301–305`; `fwwarzone/client/dashboard/fwMapStar.py:78–89`). Return the same OccupationState contract on both routes. |
| `home_station.get_home_station_candidates` | Not a defect | The outer tuple/list difference preserves the candidate and eligibility entries in order. |
| `i2.MachoResolveObject` | Not a defect | The dogma attribute tool sets location bind parameters (`eve/devtools/script/svc_dgmattr.py:256`). The moniker needs a node ID and raises if the result is None (`carbon/common/script/net/moniker.py:232–241`); the candidate supplies a node for the valid call. |
| `industryManager.GetJobCounts` | Not a defect | The industry job slot client reads counts with a default of zero (`eve/client/script/industry/industrySvc.py:242–245, 386`). Missing activity entries and explicitly zero counts render identically. |
| `insurgencySolarsystem.GetAllVisibleCampaigns` | Cannot decide | The client checks membership in coveredSolarsystemIDs to show the pirate faction in each affected system (`eve/client/script/ui/services/insurgencyCampaignSvc.py:92–103`). The campaign maps came from independent live states; the sweep does not establish the same spread at the same stage. |
| `insurgencySolarsystem.GetLocalCampaignClientSnapshot` | Not a defect | The campaign service unpacks a system ID and snapshot in the same two positions from either sequence. |
| `invbroker.GetAssetWorth` | Not a defect | The assets notifier unpacks two worth amounts from a bound inventory (`playerprogression/assetnetworthnotifier.py:55–57`; `eve/client/script/environment/invCache.py:894–896`). The direct probe's candidate tuple is the usable shape. |
| `invbroker.GetContainerContents` | Not a defect | The fitting window passes ship, location and system IDs (`eve/client/script/environment/fittingSvc.py:150`; `eve/client/script/ui/shared/info/shipInfoWindow.py:251`). The captured request did not identify any container. |
| `invbroker.IsMyItemAtDockableLocation` | Not a defect | The return is a boolean check; False and reference None are both false in client conditionals. |
| `invbroker.ListStationItems` | Not a defect | An empty item sequence is valid for a request with no matching station assets. |
| `invbroker.ListStations` | Not a defect | The asset browser uses a bound global inventory and indexes by stationID (`eve/client/script/environment/invCache.py:524, 831–840`; `eve/client/script/ui/shared/assetsWindow.py:441`). The None was on the direct reference probe; the candidate rowset supports the consumed contract. |
| `invbroker.ValidateItemListCanBeOpened` | Not a defect | invCache treats the result as an iterable of invalid item IDs and checks whether it is empty. |
| `keeper.GetLevelEditor` | Fixed | The content-role scenario manager calls the level editor and then invokes methods on the returned handle (`eve/client/script/parklife/scenarioMgr.py:90–109`; `eve/client/script/ui/inflight/dungeoneditor.py:327`). Give each authorized session a bound editor with the reference's room browsing contract. |
| `loginCampaignManager.get_client_campaign_state` | Fixed | The initial account-only read returned None despite an active campaign; the same account can now read the existing state before selection. |
| `machoNet.GetServiceInfo` | Not a defect | The client uses an optional placement map; absent keys use ordinary routing, which is appropriate for services placed on this Host. |
| `map.GetSecurityModifiedSystems` | Not a defect | The candidate Rowset supports Index('solarSystemID') and the client checks for a matching row before reading it. |
| `monolithTaskTrackerMgr.GetCompletedAchievementsAndClientEventCount` | Not a defect | The absent event and achievement keys are recorded progress for a different character, not fields on the envelope. |
| `notificationMgr.GetAllNotifications` | Not a defect | notificationSvc iterates notifications and reads the DTO attributes supplied by the candidate KeyVal entries. |
| `officeManager.GetMyCorporationsOffices` | Not a defect | The paired completed calls for the NPC corporation return an empty list; the client only iterates office rows. |
| `operationsManager.can_character_play_the_tutorial` | Not a defect | The actual paired calls return a boolean on both servers; the dict comparison is mispaired. |
| `paperDollServer.GetPaperDollPortraitDataFor` | Not a defect | The actual paired candidate calls return the expected (rows, extra) tuple, including for a pilot without a portrait. |
| `shipKillCounter.GetItemKillCountPlayer` | Not a defect | The client receives a numeric kill count after cache unwrapping; sending the count directly has the same client shape. |
| `standingMgr.GetCharStandings` | Not a defect | Character standing rows depend on faction and actions; the compared counts alone do not indicate a bad container. |
| `standingMgr.GetNPCNPCStandings` | Not a defect | The NPC standing tables have different row counts; float standings can be consumed by the same numeric client operations. |
