# Server operations

Run one PostgreSQL-backed Host per scheduler schema. Set `EVE_OPS_PIPE` to a unique local pipe name in both the Host and operator environments before startup. Leaving it unset disables the pipe. Only processes running as the Host OS user should have access to that account. They have full operator rights.

Use `dotnet eve-host.dll --ops COMMAND ARGUMENTS` from the binary directory. In the game use `/COMMAND ARGUMENTS` with the account roles below. IDs are decimal. Times are UTC in `yyyy-MM-ddTHH:mm:ssZ` format. Replace the uppercase placeholders.

| Access | Commands |
| --- | --- |
| CLI only | `createaccount NAME`, `passwd NAME` |
| CLI only | `marketdiff SNAPSHOT`, `backupcheck DUMP` |
| ADMIN or GMH | `incursions`, `economy [DAYS]`, `players [DAYS]` |
| QA, GMH or ADMIN | `boostsov SYSTEM_ID` (the in-game command defaults to the current system) |
| GMH, ADMIN or QA | `mutatemax [ITEM_ID]` (maximum mutation for the active ship's fitted modules and drone bay) |
| GMH, ADMIN or QA | `clipfit` (in-game only: creates the ship fitting on the player's clipboard in the current ship hangar) |
| ADMIN or ACCOUNTMANAGEMENT | `accounts [SEARCH]`, `account ID` |
| ADMIN | `grant ID ROLE+ROLE`, `revoke ID ROLE+ROLE` |
| ADMIN or BANNING | `ban ID [until UTC] REASON`, `unban ID`, `bans` |
| ADMIN | `stop UTC REASON`, `restart UTC REASON`, `cancelstop`, `maintenance on\|off` |
| ADMIN | `audit [actor=ID] [character=ID] [command=NAME] [target=TEXT] [since=UTC] [before=ROW_ID]` |
| ADMIN or GMH | `announce all MESSAGE`, `announce system ID MESSAGE`, `announce corp ID MESSAGE`, `reports [open\|done]`, `report ID open\|done` |
| Staff | `pilots`, `status` |
| PETITIONEE | `petitions`, `petition ID`, `answer ID TEXT`, `closepetition ID` |

Enter one password line on standard input when creating an account or changing its password. Interactive input is hidden. Do not include a password in arguments. Leave `EVE_DEV_SKIP_PASSWORD` off. Use the role names accepted by `EVE_GM_ACCOUNTS` without the `ROLE_` prefix. Startup grants are reapplied on every start. Role changes disconnect the account to refresh session permissions. Bans disconnect immediately and expire at the specified instant, or remain until lifted.

The audit records the command, target, result and actor. Actor 0 denotes the local CLI (`cli.ban`, for example) or startup (`startup.grant`). Game commands include the leading slash. Filters combine with AND. Use the last row ID as `before` for the next 100 records.

Maintenance gates new logins for this process. Existing sessions stay connected. Staff means ADMIN, CONTENT, GML, GMH, QA or EXT_GM1 through EXT_GM4. Status counts outbox events still needed by at least one matching subscriber and reports due, running and failed jobs.

A planned stop survives a Host restart. Cancel it before scheduling a replacement. Pilots receive the reason and deadline on scheduling and character entry, then reminders at the remaining one-hour, fifteen-minute and five-minute marks. The client runs the final countdown. Exit 0 stops the stack. Exit 75 requests a restart from `tools/server/start-server.sh` or `tools/windows/start-server.ps1`.

Select a character and open My Petitions to submit a General request. Staff can use the Support queue or the commands above. Private comments are staff-only. Public replies remain in the thread after closure. CLI replies have no character sender.

## Staff web console

The PostgreSQL-backed Host can also serve a small, standalone console. It is off by default and independent of `EVE_OPS_PIPE`. Set `EVE_OPS_WEB_PORT=8181` before starting the Host and open `http://127.0.0.1:8181/login`. An empty port disables the listener. Valid ports are 1 through 65535.

The default bind address is IPv4 loopback. Set `EVE_OPS_WEB_ADDRESS` to a literal IP address to change it. For a non-loopback address the Host prints a warning and sets Secure cookies. Put a TLS reverse proxy in front of the HTTP listener, forward the whole site at the root of a dedicated origin and allow only that proxy to reach the listener. Use HTTPS in the browser.

Sign in with an existing account holding a Staff role as defined above. Development password bypass and automatic account creation never apply to the console. Failed attempts for the same account are serialized and delayed. The server keeps sessions in memory for 30 minutes, checks bans and role changes on every request and discards the session on sign-out or Host restart. The sign-in form expires after five minutes.

The overview shows the Host build, uptime, distinct online accounts, connected sessions, stop plan and scheduler counts including failed jobs. The command permissions above also apply in the console.

- Search accounts by exact numeric ID or case-insensitive name fragment. Grant or revoke roles by name. Staff with BANNING access can also manage bans on the Active bans page.
- Use Operations to announce, schedule a stop or restart, cancel the plan or toggle maintenance. Enter UTC dates and announcement targets in the command formats above.
- Open a petition thread to read, reply or close it. Web replies have no character sender. Filter bot reports by state and mark a report open or done.
- Filter the staff action log with the same arguments as `audit`. Web commands record the signed-in account and a `web.` prefix, for example `command=web.ban`. Read results and petition reply text are excluded from the log.

Account creation, password changes and file operations including backup verification remain CLI-only.

## Reports and backup verification

Use an absolute path on the Host for both file commands. The operator pipe is local to the Host user.

- `marketdiff` reads a complete Market Seed v4 JSONL snapshot for the installed SDE. It stages orders in a transaction-local table, preserves local fills in the estimate, and reports additions, updates, retirements, identity conflicts and up to 20 examples. It leaves the order book and seed record untouched. The startup importer remains separate.
- `incursions` shows up to 100 active incursions in phase deadline order. Times are Unix milliseconds. Influence is the enemy fraction stored by the director.
- `economy` groups gross ISK credits and debits by UTC date and journal reference type. Transfers appear on both sides. It returns the first 1,000 groups, newest day first. Free-text journal reasons are excluded.
- `players` counts distinct connected accounts now, accounts online during each UTC day, and new accounts. Overlapping sessions count once per day. An unclosed session left by a crash counts only on its start date unless still connected. Both daily reports default to seven days including today and accept 1 through 31.
- `backupcheck` requires a trusted PostgreSQL custom-format dump, `pg_restore` on the Host path, a single PostgreSQL host and permission to create a database. It connects to the maintenance database, creates a unique database from `template0`, restores without ownership or ACLs, and compares accounts, characters, inventory items, balances, journal entries, orders, petitions and messages, plus the migration names of their schemas. Comparison uses read-only snapshots. Activity after the dump can cause differences. Only the generated database with the recorded PostgreSQL object ID is eligible for removal. Capture the Host standard error log for this operation's audit so verification does not write to the live database.

## In-game staff actions

The six war controls use the bound `warRegistry` and require GML. The two parties can change declaration and finish times. Joining uses the caller's alliance or corporation. New defender contracts use the existing four-hour wait and fourteen-day term. Activation starts defense early, extension adds the requested duration up to the war end, and deactivation removes the ally. The RPCs publish `OnWarChanged` after commit.

`/boostsov` raises the military and industrial indices of a claimed system with a hub to the existing maximum. It leaves claim age and activity gains intact. The client refreshes its local index cache on `OnSolarSystemDevIndexChanged`. The PROGRAMMER map menu reads hub workforce settings and computed link state, including local reserves, from the two workforce gateway reads. These diagnostics do not configure or move workforce.

`/tr <me|characterID|character name> <systemID|system name|stationID|structureID|characterID|itemID|pos=x,y,z|x y z|offset=x,y,z>` relocates the caller or a selected pilot. Station and deployed structure IDs are docking destinations; other item IDs resolve to a place in space. NPC station moves check the simulator's dock-size rules and leave an oversized ship in space outside the station. Add `offset=x,y,z` after a station, structure or item destination to move to a point relative to it. `noblock` is accepted and ignored.

The staff contracts come from `warEntry.py` (433–495), `warAllyEntry.py` (141–151), `war_cso.py` (260–288), `publicQaToolsClient.py` (20–34), `sovSvc.py` (129–135), `mapMarkerSovHub.py` (96–127) and `sovereignty/workforce/client/external_messenger.py`. The client lists `/boostsov` without defining its effect. The server uses its existing public QA roles and `SovIndexRules`. Defender timings follow the normal contract in `WarRegistryNegotiations.cs`. The workforce reads use the client protobuf definitions and the active skyhook and transit behavior of EveJS `sovModernState.js` and `sovWorkforceNetwork.js`.

### Dungeon revisions

The keeper binding requires the content role and the same user, character and session on every call.
After `GetLevelEditor`, bind and select an installed dungeon with `EditDungeon(dungeonID, roomID=...)`.
The following bound methods extend the calls in `parklife/scenarioMgr.py`. The supplied client's
`_SaveBall` does not send the edited values. A tool must submit the complete layout explicitly.

* `SaveRoom(json)` validates and saves a new immutable revision and returns its number. The JSON uses
  the [combat site design](design/MODDING.md#authored-combat-sites) in camel case. Supply all five arrays.
* `LoadRevision(number)` returns the number and JSON and selects that draft for play. Omit the number
  to select the published revision. A null response means the shipped layout is selected.
* `PublishRevision(number)` selects a saved layout for subsequent starts. `RestoreShipped()` removes
  that choice. Neither rewrites a running dungeon or deletes saved revisions.
* `PlayDungeon(dungeonID, roomID=..., godmode=1)` protects the test ship from damage for this run.
  Reset or release the binding to stop the run. The simulation also expires protection at the time limit.

Example layout with a group that appears on entry and one triggered by its defeat:

```json
{
  "rooms": [{"id":1,"name":"Entry"}],
  "objects": [{"id":2,"typeId":1231,"roomId":1,"position":{"x":5000,"y":0,"z":0}}],
  "gates": [],
  "groups": [
    {"roomId":1,"query":"npc_hostiles","count":2},
    {"roomId":1,"query":"npc_hostiles","count":1,"trigger":"wave_cleared","prerequisite":1}
  ],
  "loot": []
}
```

### Reloading season metadata

Set `EVE_SEASON_FILE` to a JSON file when starting the host. Use UTC FILETIME ticks and client localization
IDs. With the QA role, use Insider's `seasonManager.reload_fsd_data` after replacing the file.
A successful reload returns true. A read or validation failure leaves the previous snapshot active and
reports the reason. With no configured file the method returns false. Clients see changes on the next fetch.
This configures season metadata and limits. It does not create challenges, grant rewards or change login campaigns.

```json
{
  "season_id":1, "template_id":1, "title":1, "news":2,
  "start_time":134116992000000000, "end_time":134432352000000000,
  "max_active_challenges":0, "max_seasonal_points":100
}
```

Use actual message and template IDs from the installed client. Optional fields are `background_no_logo`,
`navigation_card_picture_path`, `content_card_picture_path` and `is_auto_claim_enabled`.

## Compatibility

The client contract comes from `machobase.py` (PasswordHash), `machoNet.py` (connection refusal and shutdown), `gameui.py` (OnServerMessage and shutdown timer), and `petition.py` and `petitionWindow.py` (lists, replies and creation). The supplied client sources identify V24.02. The local inbox replaces the disabled creation path in EveJS `services/support/petitionerService.js`. Announcements use the client server-message dialog instead of EveJS chat broadcasts. Validate localization and the full flow on the target V24.01 client before deployment.
