# Deep check: seasonManager

## Whole-client calls and wire use

The client uses seasonManager only through seasons/client/seasonservice.py and monolith_task_tracker/client/eventHandler.py, with one Insider tooling call. Normal challenge and reward UI calls happen only after the client sees active season data.

| Method | V24 call and consumed reply |
|---|---|
| get_season_data_for_character | seasonservice.py:268-285. None means inactive, a list offers a choice, and a single object selects a track. |
| select_season(seasonID) | seasonservice.py:109-110,251-259. OnSeasonSelected carries the character ID, season and progress. |
| get_character_progress_by_character_id | seasonservice.py:99-100 and :284-285; KeyVal fields include character_id, season_id, seasonal_points, max_seasonal_points, seasonal_goals, next/last goal, challenges. |
| get_challenge(challengeID) | seasonservice.py:112-119 and infoPanels/infoPanelSeasons.py:155,178; cached challenge object or None. |
| get_max_active_challenges | seasonservice.py:130-131; numeric cap. |
| challenge_is_dormant(challengeID) | seasonservice.py:136-139 and contentPageSeasons.py:462-480; bool controls visibility. |
| get_challenge_expiration_date(challengeID) | seasonservice.py:141-142, challengeinfopanelprogressbar.py:58,107 and challengeEntry.py:119; nullable timestamp. |
| get_season_end_time | seasonservice.py:144-150; FILETIME used for countdown. |
| get_loot_table_by_typeID(typeID) | seasonservice.py:166-167; list of loot entries for next_seasonal_goal.reward_type_id. No active-season caller reaches it when progress has no next goal. |
| fill_up_and_return_challenges_for_character | seasonservice.py:364-365,377-378. The response itself replaces the challenge dictionary. |
| claim_challenge_rewards(challengeID, clickOrigin) | seasonservice.py:404-407 and challengeinfopanelprogressbar.py:127 / challengeEntry.py:229; return ignored, then UI refreshes. |
| claim_goal_reward(goalIndex) | seasonservice.py:553-555 and rewardIcon.py:335; bool gates client-side claimed state and OnSeasonalGoalClaimedInClient. |
| process_client_event(eventType, extra_data=..., amount=...) | monolith_task_tracker/client/eventHandler.py:107-119; called only when seasonService reports an active season and an interesting event. Reply ignored. |
| reload_fsd_data | eve/devtools/script/insider.py:1527-1528; developer-only reload action, bool reply is not used. |

The event request has a positional event type and the exact keyword names extra_data and amount. The season call at eventHandler.py:111-119 adds typeID. The operations call above it also supplies objectID.

## Host behavior and EveJS comparison

CoreServices.cs registers the same SeasonManagerService used by MissionComposition.cs. With no EVE_SEASON_FILE the service returns the inactive shapes. Existing single-object files still provide season metadata. Use the existing snake_case fields and FILETIME start_time and end_time. Configuring season_id 9012360 selects the Warpath mission track. An array of distinct choices with template_id 900128, season_id 900129 through 900131 and a shared time window enables election selection. Each choice supplies its own title, news, optional agency_card_hint and artwork. Use client-resolvable localization IDs for these fields.

The selection belongs to the character and run window. The mission owner credits ordinary security encounter turn-ins in the completion transaction. Warpath requires an empire agent and a bound dungeon. Election credit requires a selected candidate and a Gallente agent. GM completions and client-reported events give no credit. See warpathMissionCatalog.js:7-26, gallenteMissionCatalog.js:3-28, warpathMissionRuntime.js:34-61 and gallenteMissionRuntime.js:8-46.

MissionSeason.cs uses the six tiers and the election goal track in gallenteHistoricalRewards.json:6-26. The last mission tier repeats. Claiming locks the character progress row and writes the new points, receipt and account token in one transaction. Mission challenges without an item grant points only. Earned goals require a separate claim. The selected ship at 1,000 points follows campaignTrailCatalog.js:22-37,143-147. An expired Warpath run can deliver a pending reward while its definition is loaded.

Client notification handlers are in seasonservice.py:172-198,215-224,251-259,308-327 and redeemsvc.py:162-168. The election challenge texts use localizationClient.py:35-42 and campaignTrailPayloads.js:15-25. Claim order follows campaignTrailRuntime.js:206-229 and warpathMissionRuntime.js:104-119.

## Tests and limits

MissionSeasonTests exercises selection, notification order, challenge wire fields, retries, repeatable tiers, expiration and a simulated reconnect. StaffRpcRoleTests checks the dictionary returned by a configured season. MissionCompletionTransactionTests includes a PostgreSQL test for committed mission credit, concurrent claims, a reopened store and redeem tokens. The database test and graphical client flow remain unverified.

Gallente mining uses committed OreMinedEvent quantities and the SDE volume and system faction. The subscriber updates progress in the event transaction and publishes the result after commit. See gallenteMiningCatalog.js:5-36 and campaignTrailRuntime.js:182-203.

The other six election activities, event lifecycle automation, and migration of earlier runs across configuration changes remain open. The public campaign gateway is a separate feature. Its reference has no live objectives or reward inventory.
