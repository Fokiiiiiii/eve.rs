# Public gateway definition and faction activity reads

The Host dispatched by the exact protobuf request name. The three requests were absent from the handlers composed in `HostComposition.cs`, so `PublicGatewayServer.cs:284-287` returned a 404 without a typed response. The client snapshot used here is the supplied V24.02 decompilation.

| Request | Client contract |
| --- | --- |
| `eve_public.achievement.definition.api.cdn.GetLatestRequest` | `achievement_system/client/repository/flatbuffer/content_provider.py:12-29` calls the shared provider. `achievement_system/client/repository/flatbuffer/repository.py:162-184` accepts an empty root with no categories or contribution methods. |
| `eve_public.cosmetic.character.title.definition.api.GetLatestRequest` | `cosmetics/client/character/title/repository/flatbuffer/content_provider.py:14-43` calls the shared provider with a language. `cosmetics/client/character/title/repository/flatbuffer/repository.py:62-69` reads a root with zero titles as an empty catalog. |
| `eve_public.faction.activity.GetSolarSystemScoresRequest` | `factionwarfare/activity/client/requestMessenger.py:22-37` expects a character-scoped 200 with the system identifier and zero or more scores. Its exception for status 404 becomes `RequestException` in `publicGateway/grpc/exceptions.py:15-21`. `eve/client/script/ui/services/fwAdvantageSvc.py:93-97` maps the scores by faction; `factionwarfare/advantageState.py:44-45` defaults missing scores to zero. |

The shared client provider rejects non-200 responses and follows the versioned checkpoint URL over HTTPS/1.1 on port 443 (`content/client/flatbuffer/provider.py:41-55,73-87,110-123`). Both definitions use an eve.rs version, a CRC of the generated empty FlatBuffer, and the existing gateway CDN URL convention. Deployments must make these checkpoint paths reachable at the advertised host on HTTPS port 443. The reference also returns checkpoints (`achievementGatewayService.js:366-376`), but serves its own populated catalogs. This Host publishes no localized definitions; existing title ownership and SDE title IDs are separate.

The reference uses the warzone's potential occupiers, zero contribution and its own terrain floors (`fwAdvantageGatewayService.js:77-90`). eve.rs uses the occupier and its occupation enemy from the existing faction warfare service, and returns zero contribution and terrain for each because it has no advantage state. LP pools and victory points are separate values. Systems outside the occupation store receive no score rows.

## Other unregistered reads

The archived Host log records `eve_public.achievement.showcase.api.GetCharacterScoreRequest` as unregistered (six occurrences in `host.err.prev.log`, e.g. line 206). The client sends it from `achievement_system/client/repository/message_bus/request_messenger.py:74-89`; the Achievements window's score widget uses it at `achievement_system/client/ui/window/navigation/score.py:59`.

The following are confirmed in client code and absent from Host registration. Their occurrence during a particular session depends on the feature, screen and cached state. They were not observed in the supplied unregistered-request log lines.

| Flow | Request types | Client request source |
| --- | --- | --- |
| Daily Goals, active list and details | `eve_public.dailygoal.api.GetAllCurrentRequest`, `eve_public.dailygoal.api.GetRequest` | `dailygoals/client/goalMessenger.py:61-74` |
| Corporation Goals, active and past lists | `eve_public.corporationgoal.api.GetActiveRequest`, `eve_public.corporationgoal.api.GetInactiveRequest` | `corporation/client/goals/goalMessenger.py:69-92` |
| PLEX wallet, transaction history and statistics | `eve_public.plex.vault.transaction.api.GetAllLoggedForUserRequest`, `eve_public.plex.vault.transaction.api.GetLogRequest`, `eve_public.plex.vault.transaction.api.GetStatisticsRequest` | `plex/client/message_bus/request_messenger.py:28,41,74` |
| Campaigns, pending rewards | `eve_public.campaign.api.GetAllUnredeemedRewardsRequest` | `campaigns/client/v1/messengers/campaigns_messenger.py:147-157` |
| Opportunities, freelance projects | `eve_public.freelance.project.api.GetAllBroadcastedRequest`, `eve_public.freelance.project.api.GetAllCommittedRequest`, `eve_public.freelance.project.api.GetAllUnredeemedRequest` | `jobboard/client/features/freelance_projects/provider.py:113-121` and `freelanceprojects/client/messenger.py:189,243,359` |
| Corporation Skill Plans list | `eve_public.corporation.skill.plan.GetAllRequest` | `skills/skillplan/grpc/message_bus/corpSkillPlanRequestsMessenger.py:34-36` |
