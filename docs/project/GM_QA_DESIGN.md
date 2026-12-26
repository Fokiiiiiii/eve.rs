# GM and QA tooling: design

## Purpose
Headless tests and QA runs need the same game-master actions a human GM uses in the client: give standing, skills, items, ISK and LP, spawn ships and NPCs, and drive agents and planets. The commands are the EveJS chat commands (the QA team's habit), served by the slash service (`Eve.Services.Slash`) to sessions that hold a staff role.

## Access
- The slash catalog and dispatch use the same role mask per registration. Staff roles come from `accountRole` at login. The bare `/` reports the commands available to the caller as the client's catalog UserError.
- `EVE_GM_ACCOUNTS=user=ROLE+ROLE,...` still ORs the named bits into existing account rows at startup. Accounts are created on first login. A configured account that has a legacy `Staff` bit retains access to the built-in commands it previously used, including cross-character commands. This compatibility access lasts while the account is configured. Mod commands keep their existing slash and chat access rules.
- Public QA slash dispatch accepts `/giveitem` with the same asset-grant permission as direct slash dispatch. `/mycharid` returns the selected character's ID to that session. Public QA dispatch rejects other commands without forwarding them to the ordinary slash catalog.
- `QA` protects jump-clone cooldown resets, starter system listings, season reload requests, Abyssal editor requests and node-graph QA operations. `CONTENT` protects the five dungeon editor catalog methods. `TOURNAMENT` protects camera data and referee setup queries. `GML` protects SKIN license admin operations. `PETITIONEE` protects queue, claim, close, escalation, staff replies and staff log calls. Participant ship rules and the general petition and SKIN reads remain available to players.
- `charUnboundMgr.ToggleValidation` accepts `PROGRAMMER`, `QA`, `GML` or `CONTENT` and uses the login role. A refused slash command returns `Command requires a game master role.`.

### Slash roles

Each row accepts any one listed role. `ADMIN` can run every built-in command.

| Commands | Other accepted roles |
|---|---|
| `/heal` | GML, HEALSELF, TOURNAMENT |
| `/repair`, `/repairmodules` | GML, HEALSELF |
| `/dmg`, `/deathtest`, `/suicide`, `/asteroid` | GML, QA |
| `/giveitem`, `/ship`, `/giveme`, `/addisk`, `/setisk`, `/addlp`, `/setlp`, `/setstanding`, `/fullstandings`, `/maxagentstandings`, `/killright`, `/skillscopy` | GMH |
| `/isk`, `/wallet`, `/lp`, `/bp` lookups | GML, GMH |
| `/bp <blueprint typeID>` | GMH |
| `/create` | WORLDMOD |
| `/createitem`, `/copyship`, `/entity`, `/structure` | WORLDMOD, GMH |
| `/fit`, `/unfit`, `/online`, `/load`, `/unload`, `/getshipsetup`, `/pi` | GML, WORLDMOD, GMH |
| `/tr` | GML, WORLDMOD, GMH. Moving another pilot requires GMH or ADMIN. |
| `/solar`, `/tele`, `/warpto` | GML, WORLDMOD |
| `/spawn`, `/spawnn`, `/unspawn` | WORLDMOD, SPAWN, GMH |
| `/npc`, `/nuke`, `/extraction`, `/skyhook` | QA, WORLDMOD, GMH |
| `/giveskill`, `/removeskill`, `/givestarterskills` | QA, GMH. Changing another pilot requires GMH or ADMIN. |
| `/randomizeskills`, `/agent`, `/fw` | QA, GMH |
| `/ess` | GML, QA, GMH |
| `/dogmaupdate` | PROGRAMMER, GML |

### Audit storage

Potentially mutating staff slash commands, jump-clone resets and staff SKIN-license actions insert one row per invocation in `staff_action_audit` in the PostgreSQL identity schema. The row records account ID, character ID, time, command, target or arguments, and result. The same row records the returned wire value or failure after execution. A row left at `started` has an unconfirmed outcome, for example after interruption between the gameplay operation and the audit update.

## Command set (slices G1 to G7)
| Command | Served by | Notes |
|---|---|---|
| `/isk [me] <amount>`, `/wallet`, `/setisk` | `IskCommands` | Journal reference 3 (the client's `refGMCashTransfer`) |
| `/setstanding`, `/fullstandings`, `/maxagentstandings` | `StandingCommands` | Rows subject = owner, object = character (DEVIATIONS G2, G4) |
| `/lp`, `/addlp`, `/setlp` | `LoyaltyCommands` | Per corporation; the LP store announces each change |
| `/ship`, `/giveme`, `/giveitem`, `/fit`, `/unfit`, `/giveskill`, `/npc`, `/dmg`, `/heal`, `/repair`, `/deathtest`, `/suicide` | the existing command classes | `/heal` without arguments mends the active ship; `/heal <ownedModuleID>` mends only that module in the hangar or on the character's active ship in space; `/heal <entityID> 0` is refused because no general space-entity destruction owner is wired |
| `/npc <n> <hull> still` | `NpcCommands` (the word `still` is removed from the arguments) | the NPCs get no top speed, so they hold their place (DEVIATIONS #64) |
| `/solar <system>`, `/tele <character>` | `TeleportCommands` over `SpaceSessions.RelocateAsync` | the relocation of a pilot (DEVIATIONS G8) |
| `/tr <me\|characterID> <destination>` | `TeleportCommands.TrAsync` | the system, a pilot's place, `pos=`, `offset=` (DEVIATIONS G14) |
| `/bp help\|list\|jobs\|lookup`, `/bp <blueprint typeID>` | `IndustryCommands`, `ItemCommands` and the SDE | List owned prints/jobs, look up a print type, or grant one original blueprint to the caller's station hangar. |
| `/warpto <itemID>` | `TeleportCommands.WarpToAsync` over `SpaceSessions.ItemPlaceAsync` | a pilot in space to 2 500 m off an item (DEVIATIONS G17) |
| `/agent offers`, `offer`, `accept`, `quit`, `complete`, `reset` | `AgentCommands` over `HostAgentControl` | the caller's own missions through the client's path (DEVIATIONS G9) |
| `/missioncomplete` | not built | EveJS marks placeholder objectives; eve.rs has no placeholder mission (DEVIATIONS G9) |
| `/fw enlist <faction>`, `/fw leave`, `/fw vp <points>` | `FwCommands` over `HostFwControl` | the caller's corporation and system (DEVIATIONS G10) |
| `/pi list`, `/pi commodity`, `/pi command` | `PiCommands` over `HostPiControl` | the caller's planets, pins named from `list` (DEVIATIONS G10) |
| `/create`, `/createitem` | `ItemCommands` | Return an item ID. Docked grants reach the station hangar. In-flight grants reach the active cargo hold. Docked hulls are packaged for assembly. |
| `/load <me or shipID> <type> [quantity]`, `/unload <me or shipID> <all or item>` | `ItemCommands` | Load grants into the target ship's cargo hold and returns a list of IDs. Unload moves cargo to the hangar when docked and jettisons it through the normal cargo operation in space. |
| `/fit <me or shipID> <type> [quantity] [flag=N]`, `/online` | `ItemCommands` | Docked fitting supports an explicit fitted slot. A charge with a slot uses the fitted module's ammo loader. Online changes currently apply to the active ship. |
| `/getshipsetup <shipID or me>`, `/copyship <activeShipID> 1` | `ItemCommands` and `CharacterShips` | Return legacy `DNA:` for the fitting, or copy the docked active hull and its inventory contents into the hangar. |
| `/spawn`, `/spawnn`, `/unspawn`, `/nuke` | `SpawnCommands` over `ISpaceSpawns` | ship hulls in space around the pilot (DEVIATIONS G18) |
| `/givestarterskills`, `/randomizeskills`, `/skillscopy` | `SkillBulkCommands` over the skill store | the race's starting set, a random level per published skill, a copy of one pilot's skills to another (DEVIATIONS G20) |
| `/dogmaupdate` | `DogmaUpdateCommands` over `DogmaStatic.ReloadAsync` | the dogma tables re-read from the SDE and swapped in (DEVIATIONS G21) |
| `/killright <target> [owner]` | `KillRightCommands` over the crimewatch runtime | a kill right through the crimewatch store, the owner told (DEVIATIONS G22) |
| `/asteroid rewards` | `AsteroidCommands` over `SpaceContainers.RocksInSystemAsync` | the rocks of the pilot's system with their ore and units (DEVIATIONS G23) |
| `/skyhook state <id> <state>` | `SkyhookCommands` over `PersistenceSkyhookStateWriter` | an orbital skyhook's state in the sovereignty table (DEVIATIONS G24) |
| `/entity deploy <amount> <type>` | `EntityCommands` over `ISpaceSpawns` | entity-category NPC hulls in space around the pilot (DEVIATIONS G25) |
| `/structure state|timer|deploytimer|unanchor|abandontimer` | `StructureGmCommands` over `StructureGmAuthority`, `StructureTimers`, and `StructureStore` | V24 structure menu states and durable timers; WORLDMOD, GMH or ADMIN is required |
| `/extraction advance mid|stop|ready|decay [structureID]` | `StructureGmCommands` over `StructureGmAuthority` and `MoonExtractions` | V24 moon schedule controls; phase times, durable jobs, and `OnMoonExtractionUpdate` move together |
| `/pi program` | not built | the forced install needs the client's own inputs (DEVIATIONS G10) |

## GM and QA screen (client InsiderWnd)
The client's dedicated screen is the Insider window (`eve/devtools/script/insider.py`, `InsiderWnd` and `InsiderService`). Its toolbar menus are gated by the session role (`session.role`, which the server sets to the account bits plus the base bits at character selection, `CharUnboundMgrService`): Tools, Macro, Ship, Charges, Drones, Implants need ROLE_GML; QA and UI need ROLE_QA; Tournament needs ROLE_TOURNAMENT. Most entries are client-local (windows, render and debug toggles, `GetMacros` reads the insider files). The server-facing calls are below. The seven `node_graph.qa_*` RPCs also require `QA` at the server entry before the sim callback; the two `process_client_*` methods retain their client-message contract.

| Menu entry | Remote call (client code) | eve.rs |
|---|---|---|
| Tools, Macro entries, Ship/Drone/Charge helpers, UI links to `/heal`, `/tr`, `/warpto`, `/nuke`, `/entity deploy`, `/structure`, `/extraction advance` | `RemoteSvc('slash').SlashCmd(text)` | `/heal` accepts an owned module ID; structure and extraction actions use the command roles above |
| Tournament, reload FSD pickle | `RemoteSvc('localizationServer').ReloadFSDPickle()` | served (`CoreCompatibilityServiceAdapters`) |
| Standings tool (channel) | `slash.SlashCmd('/setstanding "<owner id>" <character id> <value> "<reason>"')` | served; owner-first form accepted |
| Map and system tools | `RemoteSvc('stationSvc').GetSolarSystem`, `RemoteSvc('lookupSvc').LookupLocationsByGroup` | served |
| Season, scanner tracker | `RemoteSvc('seasonManager')`, `RemoteSvc('scanMgr').SignalTrackerRegister()` | The QA season reload request returns false. Scanner behavior is unverified. |

Slash commands the screen and its helper service send (`eve/devtools/script/svc_slash.py`, `menusvc.py`, `insider.py`). Served means registered in `SlashService`:

| Command | Served |
|---|---|
| `heal`, `repair` | yes; no argument mends the active ship, one owned module ID mends only that module. The `/heal <entityID> 0` destroy form is refused without a matching entity-destruction owner. |
| `giveskill` | yes |
| `setstanding` | yes (owner-first form added in G12) |
| `removeskill` | yes (G13) |
| `online` | yes (G16: the active ship, DEVIATIONS G16) |
| `givestarterskills`, `randomizeskills`, `skillscopy` | yes (G20) |
| `tr` (teleport a pilot, to a system or to a position) | yes (G14; runtime entity and bookmark destinations not served, DEVIATIONS G14) |
| `warpto` | yes (G17, celestials and pilot ships of the system; DEVIATIONS G17) |
| `spawn`, `spawnn`, `unspawn`, `nuke` | yes (G18: ship hulls only, DEVIATIONS G18) |
| `load`, `unload` | Cargo item grants and docked unloading, respectively (DEVIATIONS G19). |
| `entity deploy` | yes (G25: entity category, DEVIATIONS G25) |
| `skyhook state` | yes (G24: the client's five states and unknown, DEVIATIONS G24) |
| `structure state`, `timer`, `deploytimer`, `unanchor`, `abandontimer` | yes (the V24 structure menu; `StructureGmAuthority`) |
| `extraction advance mid|stop|ready|decay` | yes (the V24 moon schedule menu; durable phase/job updates and `OnMoonExtractionUpdate`) |
| `create`, `createitem` | Return an inventory item ID. |
| `getshipsetup`, `copyship` | Legacy DNA and docked hull/inventory copying. |
| `repairmodules` | Repairs fitted modules on the active ship. |
| `bp` | yes (G15: `help`, `list`, `jobs`, `lookup`; DEVIATIONS G15) |
| `dogmaupdate` | yes (G21) |
| `killright` | yes (G22) |
| `asteroid rewards` | yes (G23: the rocks of the pilot's system) |

Every command listed above is registered or explicitly refused. A word that no command serves still answers `Unknown command`, so the screen shows an error rather than a fake success. The native `/heal <entityID> 0` and broad `/unspawn <entityID>` operations still need general Space entity lifecycle owners; existing `/unspawn` only removes hulls created by eve.rs' `/spawn` commands.

## Principles
- Words and semantics come from EveJS (`services/chat/chatCommands.js` and its command modules). Where EveJS lacks a thing, the client contract (eve-logic) and the real game decide, and the choice is recorded in DEVIATIONS.
- Every command runs in its own database transaction and announces the change after commit. A command that changes nothing says so and sends nothing.
- No refusal without a basis: a refusal is a usage check, a client error key, or a rule the game imposes (for example a balance below zero).

## Tests
- Unit tests on the parsers and the messages (`SlashCatalogTests`, `IskCommandTests` parsing).
- Database-backed tests on the rig (`Rig` in `Eve.Services.Dogma.Tests`): a real character, real stores in throwaway schemas, the slash service as the host builds it. Each command has a success, a refusal and a repeat.
- Planet and identity calls are tested against the store (`GmPlanetStoreTests`, `RoleGrantTests`).
- The relocation: `RelocationTests` (database-backed, the fake simulation of the space tests) and `TeleportCommandTests` (no database); the anchor placement in the scene tests (`a_relocation_*`).
- The agent missions: `AgentCommandTests` (no database), the reset in `AgentMissionStoreTests` and the GM completion in `MissionDungeonRuntimeTests` (database-backed).
- The faction and planet helpers: `FwDatabaseTests` (database-backed) for the enlistment and the victory points, `FwCommandTests` and `PiCommandTests` (no database).
- The walks: `tools/headless-client/tests/gm.py` seeds ISK and standings through the same commands on both servers; the psql seeds that have no command are listed in DEVIATIONS G11.
- The G20 to G25 tests: `SkillBulkCommandTests`, `DogmaUpdateCommandTests`, `KillRightCommandTests`, `EntityCommandTests` and `SkyhookCommandTests` (Dogma tests, database-backed where the store is real); `AsteroidCommandTests` (no database) and `AsteroidRockTests` (the space rig's stores); `SkyhookStateWriterTests` (Host tests, an in-memory sovereignty table).
- The Insider walk: `tools/headless-client/tests/test_insider_gm_live.py` sends the Insider's calls on both servers; its transcripts are compared through the MITM (docs/project/MITM_COMPARE.md, section "Insider walk").
- Lanes: database tests run under the database's lock (`flock /tmp/eve-heavy-eve_p2.lock`) with `--blame-hang-timeout 120s`, one lane at a time.

## Open
- `/missioncomplete` is not built (no placeholder mission exists; DEVIATIONS G9). `/pi program` is not built (DEVIATIONS G10).
- The Insider walk against EVE.js is run and compared (MITM_COMPARE.md). Its remaining differences include `/solar` reply text (EVE.js includes the gate name; eve.rs does not) and skill-not-found suggestion wording (DEVIATIONS G26). Both servers place the pilot beside the destination system’s first stargate.

## ESS link hull grant (owner decision Q-15, 2026-10-19)

The role-gated /ess grant command selects the first published ship in SDE type list 231 (ESSLinkableShips) and grants it to the docked staff character's station hangar. /ess link submits the normal AttemptLinkToMainBank RPC, so the ESS store still checks the active ship, system, range, and link state. The pinned official SDE has no active ESS link module type; the grant uses the owner-approved hull-list fallback and does not create a module item. Reserve-bank pulse shares settle to division 1 of each linked pilot's corporation wallet. System keys use the quadrant mapped from the system's SDE region. `PgEssStoreTests` passed 12/12 on `eve_p4`, covering balance, journal, repeat-tick idempotency and key-duration expiry. The conditional p4 headless walk passed its docked and in-space cases: main-bank link completion and theft, reserve-key consumption from active ship cargo, reserve payout to the linked pilots' corporation, and link expiry.
