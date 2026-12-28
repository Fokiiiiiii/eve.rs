# Correctness review

## Entry points examined

| Area | Entry points |
|---|---|
| Combat | Module activation, targeting, damage reports, ammunition consumption, NPC aggression, CONCORD punishment, `SimDestroyed` |
| Ship and capsule death | `SelfDestruct`, `AbortSelfDestruct`, scheduled destruction, `/suicide`, active and abandoned ship destruction, capsule replacement, `self_destruct_clone` |
| Ship changes | `Eject`, `Board`, `BoardStoredShip`, `LeaveShip`, `ScoopToSMA`, maintenance-bay launches, structure control and release |
| Structure death | `SimStructureDamaged`, reinforcement timers, destruction, unanchoring, asset safety, starbase destruction, sovereignty hub self-destruction |
| Logout | `SafeLogoff`, `AbortSafeLogoff`, character logoff, socket closure, combat-logoff expiry and restoration |
| Travel | Stargates, wormholes, cynosural jumps, bridges, conduit jumps, Ansiblex, shipcasters, acceleration gates |
| Docking | `CmdDock`, structure docking, docking approval and completion, station and structure undocking |
| Recovery | Character selection, space re-entry, simulation connection loss, Host shutdown, startup ship recovery, Abyssal reconciliation, expiry and refund jobs |

**18 findings survived static review.** The most serious is a reproducible path that deletes a previously docked ship and everything aboard it.

File references use worktree-relative filenames and one-based line numbers.

## Findings — worst first

### 1. Structure control schedules the pilot's ship for deletion

**Severity — loses goods**

`StructureControlBackend.cs:198`, `SpaceSessions.Movement.cs:183–195`, `PgSpaceItemStore.cs:27–32`, `SpaceContainers.cs:1056–1075`, `CharacterShips.Containers.cs:149–168`

- **Sequence.** Board a structure from space, return to the original ship, dock, and wait 24 hours. The recurring expiry sweep deletes the ship and recursively deletes its contents.
- **Why it survives.** The boarding position defaults to `ContainerOrWreck` with a finite expiry. Returning and docking leave that row intact. Expiry checks neither the current location nor whether the item is an active ship.
- **Repair.** Store the boarding pose as a non-expiring active ship, remove it on return, and validate inventory location and item kind before destructive expiry. Handle existing rows safely.
- **Test.** Extend `StructureControlBackendTests:522` through docking, advance the clock past 24 hours, run both sweep and restoration, and verify the hull, fittings and cargo remain.

### 2. A combat-logged ship can be boarded or scooped by another character

**Severity — wrong rights / loses goods**

`SpaceSessions.cs:2117–2125`, `SpaceSessions.Ships.cs:455–489`, `SpaceSessions.ScoopToSma.cs:28–68`, `CharacterShips.Space.cs:585–611`, `CharacterShips.ScoopToSma.cs:31–50`

- **Sequence.** A pilot disconnects during combat. Another nearby pilot boards the retained hull or scoops it into a maintenance bay.
- **Why it survives.** Combat-logoff hulls and genuinely abandoned hulls share `_ejectedShips`. Neither operation excludes `CombatLogoff`. The database checks location and ownership but never verifies that another character still has the hull selected. The original character retains a stale `ship_id`.
- **Repair.** Restrict recovery to genuinely abandoned hulls and verify active ownership under the inventory transaction. Apply the same protection to structure-control hulls.
- **Test.** Exercise both RPCs before and after a Host restart with an offline active hull. Verify ownership, contents, active ship and insurance remain consistent.

### 3. Two simultaneous boardings can claim the same hull

**Severity — wrong rights / loses goods**

`SpaceSessions.Ships.cs:459–515`, `CharacterShips.Space.cs:585–611`, `0001_characters.sql:26`

- **Sequence.** Two eligible capsule pilots begin boarding the same abandoned ship before either completes. Both pass the availability check. Their transactions then run consecutively against the same hull.
- **Why it survives.** The target row lock serializes writes, but boarding leaves the target in the same system and flag. The second transaction accepts the newly owned hull. There is no unique active-ship constraint.
- **Repair.** Consume the abandonment record atomically and recheck the expected owner and absence of another active pilot under lock.
- **Test.** Synchronize two boarding requests immediately before persistence. Assert exactly one succeeds and only one character references the hull.

### 4. Startup recovery breaks pending Abyssal deaths and returns

**Severity — loses goods / wrong behaviour**

`CharacterServicesComposition.cs:114,141`, `ShipComposition.cs:61–68`, `CharacterShips.Space.cs:743–773`, `AbyssalDeathSettlementProcessor.cs:76–135`, `CharacterServicesComposition.AbyssalFlows.cs:414–432`

- **Sequence.** Stop the Host with an active Abyssal participant, or after a lethal settlement request but before settlement. Restart with a valid previous station.
- **Why it survives.** Generic recovery moves the active hull into its station hangar before Abyssal reconciliation runs. The return handler requires a ship in space. Death settlement requires the original hull or replacement capsule in the Abyssal system. Both reject the recovered hangar state.
- **Repair.** Exclude unresolved Abyssal participants, including intermediate capsules, from generic recovery until their durable settlement completes.
- **Test.** Run the production startup sequence against active, expired, destroyed and intermediate-capsule participants. Existing `AbyssalHostFlowTests:949,991` invoke reconciliation without the preceding generic recovery.

### 5. Disconnect creates a window in which ship destruction is discarded

**Severity — loses or restores goods incorrectly**

`SpaceSessions.cs:1508–1557,2070–2125,2152–2159`

- **Sequence.** Disconnect during combat. Pause cleanup after `_pilots` removal while charge writes drain. Deliver the lethal simulation report before `_ejectedShips` registration.
- **Why it survives.** Neither owner lookup matches. The incoming session is still the original player session, outside the synthetic-session fallback. Rust has already removed the hull.
- **Repair.** Preserve a discoverable owner throughout the transition and serialize destruction, logoff and re-entry for that hull.
- **Test.** Block the charge writer, disconnect, deliver destruction, then release it. Verify exactly one loss, replacement and wreck across restart.

### 6. A simulation failure can recover a ship already destroyed in combat

**Severity — loses or restores goods incorrectly**

`SpaceSessions.cs:513–524,1508–1519,1908–1938`, `SpaceSessions.Death.cs:532–573,723–739`, `CharacterShips.Death.cs:78–84`

- **Sequence.** Receive `SimDestroyed`, delay its background settlement, then lose the simulation connection. Allow emergency docking to commit first.
- **Why it survives.** Death and emergency docking run independently. Docking moves the hull into a hangar, so destruction subsequently returns `null`. An abrupt Host stop before death persistence also leaves no durable destruction request.
- **Repair.** Record destruction before scheduling competing recovery, exclude dying hulls from emergency docking, and replay unfinished destruction on startup.
- **Test.** Force both operation orders and restart after receipt but before settlement. `PlayerDeathTests:34` currently accepts the original hull surviving failed settlement.

### 7. Offline capsule destruction is silently ignored

**Severity — wrong behaviour / goods retained incorrectly**

`SpaceSessions.Death.cs:243–326,811–858`, `CharacterShips.Death.cs:243–245`

- **Sequence.** Lose a ship, disconnect in its capsule while the combat timer remains active, then have the retained capsule destroyed.
- **Why it survives.** Offline destruction uses `DestroyAbandonedShipAsync`, which explicitly rejects an active capsule. The normal implant removal, clone activation, corpse and killmail transaction never runs.
- **Repair.** Route offline active capsule loss through the existing capsule destruction authority, with durable offline settlement.
- **Test.** Destroy a combat-logged capsule with destructible implants, both before and after restart. Verify one new ship, one corpse, implant removal and one loss report.

### 8. Ordinary ejection leaves the abandoned hull without a durable position

**Severity — loses access to goods**

`SpaceSessions.Ships.cs:290–352`, `CharacterShips.Space.cs:543–571`, `ShipComposition.cs:61–68`, `SpaceContainers.cs:1210,1305–1328`

- **Sequence.** Eject from an ordinary fitted ship, then restart the Host or simulation before boarding it again.
- **Why it survives.** Ejection persists the replacement ship and keeps the abandoned hull in inventory, but records its position only in memory. Startup recovery follows the character's new active ship. Scene restoration enumerates saved space rows.
- **Repair.** Persist the abandoned hull's pose in the ejection transaction and consume it during boarding, scooping or destruction.
- **Test.** Extend `SpaceServiceTests:719` with a fresh Host and simulation between ejection and boarding.

### 9. Hull collapse during ejection can miss its destruction settlement

**Severity — loses goods / wrong behaviour**

`SpaceSessions.Ships.cs:308–349`, `SpaceSessions.Death.cs:404–419`, `scene/docking.rs:168–227`, `sim/dispatch.rs:1377–1415`

- **Sequence.** Eject from a damaged hull whose remaining hit points depend on pilot bonuses. Rust receives leave, destroy and respawn in that order.
- **Why it survives.** The Host registers the abandoned hull only after receiving the respawn acknowledgement. Rust reports destruction first, using a synthetic session. The fallback finds no combat-logoff row.
- **Repair.** Register the committed abandoned hull before sending its destruction command, with cleanup on failed handoff.
- **Test.** Change `SpaceServiceTests:893` to deliver destruction before respawn acknowledgement with Rust's synthetic session ID. The current test delivers it afterward using the original session.

### 10. An interrupted Ansiblex payment can become impossible to refund

**Severity — loses money and fuel**

`StructureJumpBridgeTravel.cs:63–119,303–317`, `WalletTransactions.Corporate.cs:186`

- **Sequence.** Accept a paid jump, let the receiving corporation spend the fee, then interrupt the jump before arrival.
- **Why it survives.** The corporation receives spendable money immediately. Refund requires that same division to repay it. Insufficient funds roll back the entire refund transaction, including fuel restoration. Scheduler retries cannot replenish the wallet.
- **Repair.** Reserve the pilot's payment until arrival and credit the corporation in the arrival transaction.
- **Test.** Extend `StructureJumpBridgeTravelHostWireTests:554` through restart and repeated refund attempts with the corporation balance remaining zero. That test already demonstrates the unpaid refund.

### 11. Destroying a structure strands its docked pilots

**Severity — wrong behaviour / loses access to goods**

`StructureTimers.cs:110–148`, `StructureDestructionLootAuthority.cs:72–78`, `PersistenceStructureAssetSafetyReadModel.Part2.cs:561–594`, `SpaceSessions.cs:906–936`

- **Sequence.** Dock a ship at an Upwell structure, log off, destroy the structure, then select the character.
- **Why it survives.** Asset safety moves the active hull inside a wrap. Structure removal handles installed jump clones but leaves the character's dock and active-ship references intact. Login cannot resolve the destroyed structure or treat the wrapped ship as a valid public-space ship.
- **Repair.** Reconcile docked characters and their active ships during removal, under the same structure lock, and repair previously stranded records on startup.
- **Test.** Destroy an occupied structure with online and offline pilots. Restart, select each character, and verify a valid location and accessible ship.

### 12. Combat-logoff expiry produces different results depending on sweep timing

**Severity — wrong behaviour**

`SpaceSessions.cs:873–895,1100–1106`, `SpaceSessions.Logoff.cs:60–89`, `SpaceContainers.cs:1253–1257`

- **Sequence.** Reconnect just after the saved combat deadline, before the periodic sweep. Repeat with the sweep running first.
- **Why it survives.** Login rejects the expired row, deletes it and recovers the ship to a station. The sweep instead checks for extended aggression and preserves the ship's space position. Login bypasses that check and can leave the simulation's offline hull behind.
- **Repair.** Resolve due combat-logoff rows through the same locked expiry operation before character-selection validation.
- **Test.** Exercise both orders with and without an extended aggression timer. Assert identical location and exactly one simulation hull.

### 13. Logging off discards ship damage received in space

**Severity — wrong behaviour**

`SpaceSessions.cs:1989–2045`, `ShipSnapshot.cs:165`, `SimShips.cs:130`, `SpaceSessions.Relocation.cs:617–631`

- **Sequence.** Undock with intact armor and hull, take damage, log off normally, then reconnect.
- **Why it survives.** Logout saves position and direction without sampling the current ship condition. Re-entry constructs the ship from the previously stored condition. Ordinary docking and relocation already persist condition separately.
- **Repair.** Save the authoritative condition with the departure position, using the existing revision-aware condition writer.
- **Test.** Compare armor and hull damage before logout, after reconnect, after combat-logoff expiry and after restart.

### 14. Maintenance-bay ship changes leave duplicate simulation hulls

**Severity — wrong behaviour**

`SpaceSessions.InventoryShips.cs:25–48`, `SpaceSessions.BoardStored.cs:39–60`, `CharacterShips.Space.cs:720–730`, `npc.rs:202–227`, `death.rs:237–270`

- **Sequence.** Launch a ship from a maintenance bay and board it, or board a stored ship while flying another non-capsule hull.
- **Why it survives.** Launched hulls are inserted as NPC sessions, while respawn reuses only entries in Rust's `unpiloted` map. Conversely, `BoardStoredShip` sends a departure that leaves the previous hull in space even though inventory placed it inside the bay. Boarding also leaves the previous launch pose persisted.
- **Repair.** Make the simulation consume the actual launched entity and remove the old hull when it was stored. Consume the launch pose transactionally.
- **Test.** Run `SpaceContainerTests:1367` and `BoardStoredShipHostTests:49` against Rust, checking entity counts, positions and restart restoration.

### 15. Cold destination systems reject valid structure jumps

**Severity — wrong behaviour**

`SpaceSessions.CynoJump.cs:43–52,420–426`, `SpaceComposition.cs:356`, `SpaceStructures.cs:75–94`, `scene/jump.rs:538–565`, `sim/spawn.rs:1750–1764`

- **Sequence.** Restart the simulation. Jump through an Ansiblex into a system whose destination structure has not been placed since restart.
- **Why it survives.** Destination preparation places the ESS and wormholes. Ordinary structure restoration runs on system entry, but Rust requires the destination body before it can complete entry. Persisted cynosural beacons have a similar dependency.
- **Repair.** Materialize and confirm the required destination structure or beacon before requesting travel.
- **Test.** Use an initially empty destination scene. The existing Rust Ansiblex test inserts the destination manually, while the Host test injects `SimJumped`.

### 16. Starter shipcaster use survives an interrupted departure

**Severity — wrong behaviour**

`ShipcasterTravel.cs:146–173`, `PgShipcasterStore.cs:325–394`, `0030_shipcasters.sql:49–57`

- **Sequence.** Stop the Host after the starter claim commits but before the simulation accepts the request. Restart and query eligibility.
- **Why it survives.** Both eligibility queries treat any claim row as used, including state `0`. Only the live exception handler releases that state. Successful command acknowledgement also marks use before confirmed arrival.
- **Repair.** Recover unfinished claims on startup and settle use with confirmed arrival.
- **Test.** Interrupt independently after claim, acknowledgement and arrival. Verify that only completed travel consumes the entitlement.

The same service also caches accepted travel by source system at `ShipcasterTravel.cs:66–78`. Returning to that system in the same session can replay an old success without issuing another jump. Tie replay to the outstanding reservation, as Ansiblex already does.

### 17. Ordinary wrecks disappear after scene eviction

**Severity — loses access to goods**

`SpaceContainers.cs:103–106,1137–1152,1221–1228`, `scene/mod.rs:1493–1520`, `sim/spawn.rs:1196–1213`

- **Sequence.** Leave a loot-bearing wreck in a system with no other scene-retaining objects. Have the last pilot leave, then return before expiry.
- **Why it survives.** Rust can discard the scene while wrecks remain. The Host retains `_placed` until connection loss. Restoration skips ordinary finite-lifetime wrecks already in that cache.
- **Repair.** Invalidate placement records on scene eviction or verify presence before skipping restoration.
- **Test.** Extend `SpaceContainerTests:596` with scene eviction while keeping the simulation connection alive. Verify the same wreck and cargo return once.

### 18. Capsule corpses can become permanently unreachable after a stop

**Severity — wrong behaviour**

`CharacterShips.Death.cs:438–455,525–528`, `SpaceSessions.Death.cs:844–885`, `SpaceContainers.cs:1137–1188`

- **Sequence.** Commit capsule death, then stop the Host before the asynchronous corpse position write completes.
- **Why it survives.** The corpse inventory item commits with death. Its position and expiry are written later by `KeepAsync`. Startup has no position from which to reconstruct the missing row.
- **Repair.** Save the corpse's space row in the existing capsule-death transaction, following the player-wreck pattern.
- **Test.** Interrupt immediately after commit. Restart and verify one scoopable corpse with the original position and expiry.

## Entry points where the examined logic held

- **Ordinary ship death.** Inventory-tree locking, escape-bay survivor selection, wreck placement records, insurance scheduling and killmail publication share the death transaction.
- **Online capsule death.** Implant removal, training adjustment, replacement ship and clone-location changes share a transaction.
- **NPC death.** The durable NPC death subscriber couples wreck contents, bounty accounting and killmail publication after the initial event is recorded.
- **Stargates and wormholes.** The examined arrival paths settle toll reservations or wormhole mass changes with the stored ship movement.
- **Jump drives and conduits.** Spool consumption competes transactionally with refunds. Group jumps wait for all arrival receipts before committing.
- **Normal docking.** Final access and combat-policy checks run before the docking decision. Successful docking persists the supplied ship condition.
- **Structure destruction.** The examined timer, loot, installed-clone removal and event-publication paths share the structure transaction.

These are static conclusions limited to the paths described.

## Not fully reached

Complete AIR tutorial recovery, tournament settlement, every drone and fighter loss path, every special deployable, all structure-service side effects, and every combat effect and damage source. Full historical commit-message and patch review was also outside the permitted shell operations. I checked available project history records, graph change relationships and historical Git diff statistics.

## Verification

- Used both codebase-memory and Serena. Confirmed source locations against this worktree because the index was older. No fallback was needed.
- Read the relevant database migrations, existing regression tests and selected external client and EveJS references.
- `git diff --check HEAD` passed. The tracked diff is empty.
- No files changed, builds, tests, database operations, server launches, network access or commits. Runtime reproduction remains unverified.