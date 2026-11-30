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
persisted Agency summaries on the wire, and the reserve key reply. The tests
and build were not run for this change.

## A and C verdicts

- **Fixed**: a client visible defect addressed in this change.
- **Defect**: client impact established; no fix included.
- **Not a defect**: invalid sweep context, data difference, compatible shape,
  or reference behavior that the client does not require.
- **Unresolved**: the evidence does not yet establish the impact of the difference.

The A and C files contain **205** unique entries. The matrix has **6 fixed**,
**1 defect still open**, **131 not defects**, and **67 unresolved**. The table
above includes **4 additional fixes** outside A/C: three runtime errors and the
Reserve Bank Keys watchdog expiry. B (24 reverse mismatches) and D (81 different
refusals) were used to investigate the reported failures; the table does not
assign a verdict to every B/D entry.

Some shape diffs pair the wrong replies under the same method label. In those
cases the packet matching by connection and Macho call ID and the current
service contract take precedence. `None.` is the sweep label for a bound
method; the service is resolved from the bind when relevant.

### A — Reference returned, candidate refused

| Method | Verdict | Reason |
| --- | --- | --- |
| `None.CancelAddTarget` | Not a defect | Capture omits the target ID required by the client callsites in `targetMgr.py` and `menusvc.py`; the resulting refusal does not establish a valid-call failure. |
| `None.ClearTargets` | Unresolved | The no-argument call is valid and used by `gameui.py`/`targetMgr.py`, but the sweep does not establish an in-space ship state; `DeniedShipChanged` may be state-correct. |
| `None.ExecuteActions` | Not a defect | The `corpRegistry` callsite takes target IDs and actions; the captured empty tuple is malformed for this operation. |
| `None.FitFitting` | Not a defect | The fitting client supplies ship, type, items, location, and fitting options; the empty capture cannot validate a successful fitting request. |
| `None.GetBulletins` | Unresolved | This valid no-argument call hit the session budget during the sweep; no normal-rate failure was established. |
| `None.GetDamageForCrystals` | Not a defect | `inventorysvc.py` passes crystal IDs; the empty captured tuple is invalid input for the bulk lookup. |
| `None.GetMemberIDsByQuery` | Not a defect | The client supplies query text and search flags; the capture has no arguments and the candidate reports invalid corporation arguments. |
| `None.GetMembersByIds` | Not a defect | The client supplies member IDs; the empty captured tuple is invalid and cannot demonstrate a failure for an actual member lookup. |
| `None.GetTargeters` | Unresolved | The client reads targeters through DogmaLM, but this sweep does not establish a ship in space; `DeniedShipChanged` is inconclusive for the valid gameplay state. |
| `None.GetTargets` | Unresolved | Client UI paths read current targets, but the capture lacks a valid in-space ship context, so the candidate refusal cannot be judged against the required state. |
| `None.RemoveTarget` | Unresolved | The capture includes target ID from the other server's sweep and the client has a real unlock path, but it does not prove that the target/ship existed in the candidate's space state. |
| `None.RemoveTargets` | Not a defect | The client supplies a target-ID collection; the captured empty tuple is not a valid operation payload. |
| `None.SplitStack` | Not a defect | The client split-stack flow supplies station, item, quantity, ownership, and flag data; the captured empty tuple is malformed. |
| `None.UpdateMembers` | Not a defect | The client supplies updated member rows; the empty capture does not test a valid update request. |
| `None.UpdateTitles` | Not a defect | The client supplies title data; the empty capture cannot establish that a valid title update is rejected. |
| `RWManager.get_closest_rw_stations` | Not a defect | `lpStoreSvc.py` passes the current solar-system ID; the captured zero-argument call is malformed. |
| `abyssal_content_manager.generate_abyss_npc_spawn_report` | Not a defect | The candidate correctly returns a staff-only refusal for this QA/GM operation; the sweep runs as a normal character. |
| `agentMgr.MachoBindObject` | Unresolved | The capture contains agent IDs and the reference binds them, but the candidate reports unknown agents; the trace does not establish that these IDs are valid and available in candidate state. |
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
| `corpStationMgr.MachoBindObject` | Unresolved | The capture supplies station `60015249`, but candidate state/location and NPC-station eligibility are not confirmed; the bind refusal may reflect the test character's location. |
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
| `invbroker.MachoBindObject` | Unresolved | The capture contains inventory bind requests, but referenced item IDs and corresponding candidate inventory state are not shown to be equivalent to the reference character. |

### C — Different reply shape

| Method | Verdict | Reason |
| --- | --- | --- |
| `LPStoreMgr.GetAvailableOffersFromCorp` | Not a defect | The LP store reads requirement pairs by iteration and indexing; tuples retain both values. |
| `LPSvc.GetAllMyCharacterWalletLPBalances` | Not a defect | The wallet iterates the rows and reads row[0] and row[1]; both rowsets supply that interface. |
| `None.CanLeaveCurrentCorporation` | Unresolved | The UI reads the reason only on refusal; the diff does not establish that the candidate omitted a reason on a legitimate refusal. |
| `None.GetAllInfo` | Unresolved | Capture diff: $.args.shipModifiedCharAttribs: exp. str 'none', got object {'$object': 'util.KeyVal', 'args': {'$dict': [['activeEffects', {'$dict': []}],�c; $.args.shipState.0: missing key {'$long': 'value'}; $.args.shipState.1: missin; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetAvailableTurretSlots` | Not a defect | The tutorial and node graph consume a numeric count; a reference None is not the client contract. |
| `None.GetBoosters` | Not a defect | The actual skillHandler replies paired by connection and call ID are dictionaries; the dictionary-versus-bool diff is mispaired. |
| `None.GetCapacity` | Not a defect | Client consumes `used` and `capacity` numerically; int-to-float marshal differences remain arithmetic-compatible. |
| `None.GetCorpWelcomeMail` | Fixed | The edit window reads welcomeMail, characterID and changeDate as attributes; the previous string could not supply them. |
| `None.GetCorporation` | Unresolved | Capture diff: $.header.1.1[1]: exp. unicode {'$unicode': 'value'}, got str 'str'; $.header.1.1[2]: exp. unicode {'$unicode': 'value'}, got str 'str'; $.header.1.1[3]: exp. unicode {'$unicode': 'value'}, got str 'str'; $.header.1.1[10]; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetEveOwners` | Not a defect | The one-row count difference is consistent with different character and corporation data; the collection is still iterable. |
| `None.GetInfoServiceDetails` | Not a defect | The information window iterates details.services; list and tuple both provide those entries. |
| `None.GetInfoWindowDataForChar` | Unresolved | Capture diff: $: exp. object {'$object': 'util.KeyVal', 'args': {'$dict': [['allianceID', 'none'], ['corpID'�c, got str 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetLabels` | Unresolved | Capture diff: $: exp. objectex {'$objectex': {'$tuple': [{'$tuple': [{'$token': 'value'}]}, {'$dict': [['colum�c, got dict {'$dict': []}; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetLocationalRoles` | Unresolved | Capture diff: $: exp. str 'none', got list [{'$long': 'value'}, {'$long': 'value'}, {'$long': 'value'}, {'$long': 'value'}�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetMemberTrackingInfoSimple` | Fixed | The non-director tracking screen reads member.characterID and other named fields; replies now contain packed rows with named columns. |
| `None.GetMembersPaged` | Not a defect | The reported difference is the number of membership rows, not the page envelope. |
| `None.GetMissionKeywords` | Defect | The same epic-arc content request loses dungeon and reward arguments passed to the briefing formatter; the missing arguments can leave bad localization output. |
| `None.GetNumberOfPotentialCEOs` | Not a defect | The fresh-character lists differ in length; no container mismatch or eligible candidate loss is established. |
| `None.GetPriceForClone` | Not a defect | Client consumes clone price as a numeric cost; int-to-float representation alone does not change the value consumed. |
| `None.GetRecentKills` | Unresolved | Capture diff: $: exp. object {'$object': 'carbon.common.script.net.objectCaching.CachedMethodCallResult', 'a�c, got objectex {'$objectex': {'$tuple': [{'$tuple': [{'$token': 'value'}]}, {'$dict': [['heade�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetRecentLosses` | Unresolved | Capture diff: $: exp. object {'$object': 'carbon.common.script.net.objectCaching.CachedMethodCallResult', 'a�c, got objectex {'$objectex': {'$tuple': [{'$tuple': [{'$token': 'value'}]}, {'$dict': [['heade�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetSecurityStatusTransactions` | Not a defect | The records are iterable in both replies; the sweep supplies no transaction data to show any missing client field. |
| `None.GetSharesByShareholder` | Unresolved | Capture diff: $.header.1.header.header.1.0: tuple of 2 exp., 3 received; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetSkillHistory` | Not a defect | An empty list is iterable and the skill history panel does not access fields until it sees a row. |
| `None.GetStandingGainsForMission` | Unresolved | Capture diff: $: missing key int; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.GetTitles` | Unresolved | Capture diff: $.header.1.header.header.1.0: tuple of 11 exp., 10 received; $.dict: 16 items exp., 0 received; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.InitiateModuleRepairMany` | Not a defect | The three result sequences are unpacked positionally; the empty tuple/list distinction preserves this contract. |
| `None.ItemGetInfo` | Unresolved | Capture diff: $: exp. object {'$object': 'util.KeyVal', 'args': {'$dict': [['activeEffects', {'$dict': []}],�c, got str 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.List` | Unresolved | Capture diff: $: exp. objectex {'$objectex': {'$tuple': [{'$token': 'value'}, {'$tuple': [[{'$row': {'itemID':�c, got list [{'$row': {'itemID': 'int', 'typeID': 'int', 'ownerID': 'int', 'locationID': 'i�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.ListStations` | Unresolved | Capture diff: $: exp. objectex {'$objectex': {'$tuple': [{'$tuple': [{'$token': 'value'}]}, {'$dict': [['heade�c, got object {'$object': 'eve.common.script.sys.rowset.Rowset', 'args': {'$dict': [['RowClas�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `None.ValidateInstallJumpClone` | Not a defect | The installation result is an unpackable status and parameters pair in either sequence type. |
| `ProjectDiscovery.get_new_task` | Unresolved | Capture diff: $.assets.dimensions[0]: exp. str 'int', got long {'$long': 'value'}; $.assets.dimensions[1]: exp. str 'int', got long {'$long': 'value'}; $.classificationCount: exp. str 'int', got long {'$long': 'value'}; $.votes.avgSco; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `ProjectDiscovery.get_player_statistics` | Unresolved | Capture diff: $: missing key localMode; $: missing key project; $: missing key local; $: unexp. key code; $: unexp. key message; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `accessGroupBookmarkMgr.GetMyActiveBookmarks` | Not a defect | The client unpacks the pair of folder and bookmark collections; a list of two has the same unpacking behavior. |
| `accessGroupBookmarkMgr.SearchFoldersWithAdminAccess` | Not a defect | The panel iterates its accessible folder results; row count can differ with the account's folders. |
| `account.GetDefaultContactCost` | Not a defect | The consumer needs a cost value or the -1 sentinel; the candidate numeric value has the required type. |
| `account.GetTransactions` | Not a defect | The captures have different transaction counts for fresh characters; no column difference is reported. |
| `achievementTrackerMgr.GetCompletedAchievementsAndClientEventCount` | Not a defect | The missing keys are individual achievement and event records, which depend on character progress. |
| `agentMgr.GetAgents` | Unresolved | Capture diff: $.args: unexp. key columns; $.args.lines: 10053 items exp., 10966 received; $.args.lines[0]: 11 items exp., 17 received; $.args.lines[0][6]: 'int' exp., got 'bool'; $.args.lines[0][7]: 'int' exp., got 'bool'; $.args.line; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `agentMgr.GetDisabledMissions` | Not a defect | The count of configured disabled missions can differ; neither side loses the collection contract. |
| `agentMgr.GetMessagesForEpicArcMissions` | Unresolved | Capture diff: $.args.1: exp. object {'$object': 'carbon.common.script.net.cachedObject.CachedObject', 'args': {'$tu�c, got substream {'$substream': {'$dict': [['messages.epicMission.journalText.chapterTitle', {'$�c; $.args.2: exp. str '; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `alert.SendClientStackTraceAlert` | Not a defect | The diff is Python int versus long for a numeric identifier; both are valid Python integer values. |
| `authentication.AccruedTime` | Unresolved | Capture diff: $: exp. tuple {'$tuple': []}, got list [{'$tuple': [{'$long': 'value'}, {'$long': 'value'}, {'$long': 'value'}]}]; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `bountyProxy.GetBounties` | Unresolved | Capture diff: $: 11 items exp., 2 received; $[0].1.args.bounty: 'int' exp., got 'float'; $[1].1.args: missing key corporationID; $[1].1.args.bounty: 'int' exp., got 'float'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `bountyProxy.GetBountiesAndKillRights` | Unresolved | Capture diff: $.0: 11 items exp., 2 received; $.0[0].1.args.bounty: 'int' exp., got 'float'; $.0[1].1.args: missing key corporationID; $.0[1].1.args.bounty: 'int' exp., got 'float'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `calendarProxy.GetEventList` | Unresolved | Capture diff: $.0: 1 items exp., 0 received; $.1: exp. str 'none', got list []; $.2: exp. str 'none', got list []; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `charMgr.GetCharacterSettings` | Not a defect | characterSettingsSvc indexes, assigns and deletes by key; the candidate dict supports all three operations. |
| `charMgr.GetContactList` | Unresolved | Capture diff: $.args.addresses: exp. objectex {'$objectex': {'$tuple': [{'$tuple': [{'$token': 'value'}]}, {'$dict': [['heade�c, got object {'$object': 'eve.common.script.sys.rowset.Rowset', 'args': {'$dict': [['RowClas�c; $.args.blocke; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `charMgr.GetOwnerNoteLabels` | Not a defect | The notepad reads label and noteID from the materialized Rowset rows; list versus tuple in Rowset.lines is internal. |
| `charMgr.GetPrivateInfo` | Unresolved | Capture diff: $: exp. objectex {'$objectex': {'$tuple': [{'$tuple': [{'$token': 'value'}]}, {'$tuple': [['str'�c, got str 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `charMgr.GetPrivateInfoOnCorpChange` | Not a defect | The caller reads attributes from the decoded value; the cache envelope is unwrapped by the reference's RPC layer. |
| `charMgr.GetPublicInfo3` | Unresolved | Capture diff: $: exp. objectex {'$objectex': {'$tuple': [{'$tuple': [{'$token': 'value'}]}, {'$dict': [['heade�c, got str 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `charMgr.ListIncludingContainers` | Unresolved | Capture diff: $: exp. list [{'$row': {'itemID': 'int', 'typeID': 'int', 'ownerID': 'int', 'locationID': 'i�c, got str 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `charUnboundMgr.GetCharacterInfo` | Unresolved | A sweep call without a character ID does not establish whether the differing result changes the client lookup with a valid ID. |
| `charUnboundMgr.GetCharacterSelectionData` | Fixed | The training counter dereferences trainingEnds on each entry; the reply now contains active timer rows, or an empty tuple. |
| `charUnboundMgr.GetQAStarterSystemIDs` | Not a defect | The QA selector can iterate both containers; available starter systems can differ by configuration. |
| `chatAuthenticationService.GetAuthenticationToken` | Unresolved | Capture diff: $: exp. str 'none', got dict {'$dict': [['int', [{'$object': 'eve.common.script.sys.rowset.Rowset', 'args': �c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `config.GetAllianceShortNamesEx` | Not a defect | The no-ID sweep receives an empty recordset on the candidate; there is no valid requested name to lose. |
| `config.GetAverageMarketPrices` | Not a defect | typeHelpers treats an absent price as None; sales averages and adjusted prices are independent, and both numeric types work. |
| `config.GetBlackListedPlanets` | Fixed | The Agency membership checks were missing 180 excluded planets; the V24.02 policy is supplied as a Python set. |
| `config.GetCorpTickerNamesEx` | Not a defect | An empty recordset for the no-ID request is usable by the config loader. |
| `config.GetLocationsEx` | Not a defect | The empty sweep request does not establish a missing valid location; clients can consume a recordset with no rows. |
| `config.GetMultiCorpTickerNamesEx` | Unresolved | Capture diff: $.1: tuple of 1 exp., 0 received; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `config.GetOwnersEx` | Not a defect | An empty set of owner rows is valid when no IDs are requested. |
| `config.GetPositionEx` | Not a defect | The zero-row position recordset does not imply a missing position when the request contains no valid ID. |
| `contractProxy.SearchContracts` | Not a defect | searchTime represents an integer duration or value; Python long preserves the integer rather than changing the record shape. |
| `corpmgr.GetCorporationIDForCharacter` | Unresolved | Capture diff: $: 'int' exp., got 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `corpmgr.GetCorporations` | Unresolved | Capture diff: $.header.1.1[1]: exp. unicode {'$unicode': 'value'}, got str 'str'; $.header.1.1[2]: exp. unicode {'$unicode': 'value'}, got str 'str'; $.header.1.1[3]: exp. unicode {'$unicode': 'value'}, got str 'str'; $.header.1.1[7]:; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `corpmgr.GetPublicInfo` | Unresolved | Capture diff: $.args: missing key aggressionSettings; $.args: unexp. key friendlyFire; $.args.taxRate: 'int' exp., got 'float'; $.args.description: exp. unicode {'$unicode': 'value'}, got str 'str'; $.args.warFactionID: 'none' exp., g; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `corporationSvc.GetAllCorpMedals` | Unresolved | Capture diff: $.args.1: exp. object {'$object': 'carbon.common.script.net.cachedObject.CachedObject', 'args': {'$tu�c, got substream {'$substream': {'$tuple': [{'$objectex': {'$tuple': [{'$tuple': [{'$token': 'va�c; $.args.2: exp. str '; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `corporationSvc.GetEmploymentRecord` | Unresolved | Capture diff: $.args.lines: 1 items exp., 0 received; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `corporationSvc.GetMedalDetails` | Unresolved | Capture diff: $.args.graphics: exp. object {'$object': 'eve.common.script.sys.rowset.Rowset', 'args': {'$dict': [['RowClas�c, got objectex {'$objectex': {'$tuple': [{'$tuple': [{'$token': 'value'}]}, {'$dict': [['heade�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `corporationSvc.GetMedalsReceived` | Not a defect | The client unpacks two iterables and reads fields of their rows; the graphics Rowset/CRowset distinction preserves iteration. |
| `corporationSvc.GetMyCorporationInfo` | Unresolved | Capture diff: $: exp. str 'none', got object {'$object': 'util.KeyVal', 'args': {'$dict': [['allianceID', 'none'], ['allowWa�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `dogmaIM.MachoBindObject` | Unresolved | The characters, skills and live ships differ; compare named effect and attribute fields for the same fitted ship to establish impact. |
| `dungeon.DEGetArchetypes` | Unresolved | The tool returns fewer archetypes; the sweep does not establish which are required by a legitimate authoring flow. |
| `dungeon.DEGetDungeons` | Unresolved | Capture diff: $: 5653 items exp., 1517 received; $[0].args.dungeonNameID: 'int' exp., got 'none'; $[1].args.dungeonNameID: 'int' exp., got 'none'; $[2].args.dungeonNameID: 'int' exp., got 'none'; $[3].args.dungeonNameID: 'int' exp., g; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `dungeon.DEGetFactions` | Not a defect | The reported extra faction row is a reference-data difference; no required field mismatch is shown. |
| `dungeon.DEGetRoomObjectPaletteData` | Unresolved | Capture diff: $: missing key {'$tuple': ['int', 'str']}; $: missing key {'$tuple': ['int', {'$unicode': 'value'}]}; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `dungeonInstanceCacheMgr.GetIceBeltsCount` | Not a defect | The keys describe the current universe's ice sites and can differ across server instances. |
| `dungeonInstanceCacheMgr.GetOreAnomaliesCount` | Not a defect | The key difference describes which systems currently have ore anomalies. |
| `dungeonInstanceCacheMgr.GetSignatureInstances` | Not a defect | Signature maps depend on generated instances; the raw key differences do not show a wrong map contract. |
| `dungeonInstanceCacheMgr.GetTriglavianSiteInstances` | Not a defect | The current site set differs; the difference is not a missing field on an otherwise shared site. |
| `dynamicBountyMgr.GetOutputForClientSolarSystem` | Not a defect | The actual paired replies are (1.0, False); dynamicResourceSvc unpacks exactly those two values. |
| `dynamicResourceCacheMgr.GetDynamicResourceSettings` | Not a defect | The fields missing from the reference comparison are server tuning terms; no V24.02 client read of those fields was found. |
| `dynamicResourceCacheMgr.GetESSAgencyData` | Fixed | The reply was about 19.5 seconds late, past the watchdog; the existing four-field summary now uses one DB query. |
| `facWarMgr.GetCorpFactionalWarStatus` | Unresolved | Capture diff: $: class carbon.common.script.net.objectCaching.CachedMethodCallResult exp., got util.KeyVal; $.args: exp. tuple {'$tuple': [{'$dict': [['sessionInfo', 'str'], ['versionCheck', 'str']]}, {'$su�c, got dict {'$dict': [['fac; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `facWarMgr.GetCorporationWarFactionID` | Unresolved | Capture diff: $: exp. object {'$object': 'carbon.common.script.net.objectCaching.CachedMethodCallResult', 'a�c, got str 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `facWarMgr.GetFactionCorporations` | Unresolved | Capture diff: $: exp. str 'none', got list []; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `facWarMgr.GetStats_FactionInfo` | Unresolved | Capture diff: $: exp. object {'$object': 'carbon.common.script.net.objectCaching.CachedMethodCallResult', 'a�c, got dict {'$dict': [['int', {'$object': 'util.KeyVal', 'args': {'$dict': [['militiaMembe�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `facilityManager.GetFacilities` | Unresolved | Capture diff: $[0].args.tax: 'float' exp., got 'int'; $[0].args.ownerID: exp. str 'int', got long {'$long': 'value'}; $[0].args.activities.int.0: exp. tuple {'$tuple': []}, got list []; $[0].args.activities.int.1: exp. tuple {'$tuple'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `facilityManager.GetFacility` | Unresolved | Capture diff: $.args.tax: 'float' exp., got 'int'; $.args.ownerID: exp. str 'int', got long {'$long': 'value'}; $.args.activities.int.0: exp. tuple {'$tuple': []}, got list []; $.args.activities.int.1: exp. tuple {'$tuple': []}, got l; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `facilityManager.GetFacilityLocations` | Not a defect | The same owner and item identifiers are returned as Python long instead of int, both exact integer types. |
| `facilityManager.GetFacilityTaxes` | Not a defect | FacilityTaxWindow explicitly renders None as the unset zero-rate UI value. |
| `fleetObjectHandler.MachoBindObject` | Unresolved | Capture diff: $: exp. tuple {'$tuple': [{'$substruct': {'$substream': {'$tuple': ['str', {'$long': 'value'}�c, got str 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `fleetObjectHandler.MachoResolveObject` | Unresolved | Capture diff: $: 'int' exp., got 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `fwCharacterEnlistmentMgr.GetCorpAllowedEnlistmentFactions` | Unresolved | Capture diff: $: 6 items exp., 0 received; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `fwCharacterEnlistmentMgr.GetMyEnlistment` | Not a defect | fwEnlistmentSvc unpacks three fields; a three-element list and tuple are equivalent for this caller. |
| `fwVictoryPointMgr.GetAllVictoryPointStates` | Unresolved | Capture diff: shape differs (details empty in diff row); no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `fwVictoryPointMgr.GetLocalVictoryPointState` | Not a defect | fwVictoryPointSvc unpacks the system and point state; list and tuple satisfy it identically. |
| `fwWarzoneSolarsystem.GetAllWarzonesOccupationStates` | Unresolved | Capture diff: $.int.int: exp. objectex {'$objectex': {'$tuple': [{'$token': 'value'}, {'$tuple': ['int', 'str', ['int'�c, got object {'$object': 'util.KeyVal', 'args': {'$dict': [['adjacencyState', 'str'], ['occu�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `fwWarzoneSolarsystem.GetAllWarzonesOccupationStatesUncached` | Unresolved | Capture diff: $.int.int: exp. objectex {'$objectex': {'$tuple': [{'$token': 'value'}, {'$tuple': ['int', 'str', ['int'�c, got object {'$object': 'util.KeyVal', 'args': {'$dict': [['adjacencyState', 'str'], ['occu�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `home_station.get_home_station_candidates` | Not a defect | The outer tuple/list difference preserves the candidate and eligibility entries in order. |
| `i2.MachoResolveObject` | Unresolved | Capture diff: $: 'none' exp., got 'int'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `industryManager.GetJobCounts` | Unresolved | Capture diff: $: unexp. key int; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `insurgencySolarsystem.GetAllVisibleCampaigns` | Unresolved | Capture diff: $[0].header.1._coveredSolarsystemIDs.header.1.0: 18 items exp., 5 received; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `insurgencySolarsystem.GetLocalCampaignClientSnapshot` | Not a defect | The campaign service unpacks a system ID and snapshot in the same two positions from either sequence. |
| `invbroker.GetAssetWorth` | Unresolved | Capture diff: $: exp. str 'none', got tuple {'$tuple': ['int', 'int']}; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `invbroker.GetContainerContents` | Unresolved | Capture diff: $.args.lines: 1 items exp., 0 received; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `invbroker.IsMyItemAtDockableLocation` | Not a defect | The return is a boolean check; False and reference None are both false in client conditionals. |
| `invbroker.ListStationItems` | Not a defect | An empty item sequence is valid for a request with no matching station assets. |
| `invbroker.ListStations` | Unresolved | Capture diff: $: exp. str 'none', got object {'$object': 'eve.common.script.sys.rowset.Rowset', 'args': {'$dict': [['RowClas�c; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
| `invbroker.ValidateItemListCanBeOpened` | Not a defect | invCache treats the result as an iterable of invalid item IDs and checks whether it is empty. |
| `keeper.GetLevelEditor` | Unresolved | Capture diff: $: exp. substruct {'$substruct': {'$substream': {'$tuple': ['str', {'$long': 'value'}]}}}, got str 'none'; no verified client consumer found yet to establish whether this difference breaks or changes client behavior. |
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
