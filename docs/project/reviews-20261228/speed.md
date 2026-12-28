# Multiplayer hot-path correctness review

**17 findings survived source review.** The most serious are an inventory duplication race, a login deadlock, and a clone-jump settlement race.

## Entry points reviewed

| Area | Entry points |
|---|---|
| Network | `serve`, `connection`, `client_writer`, `HostLink`, `FrontConnection`, `SessionActor`, `FrontLifecycle` |
| Login and presence | `SelectCharacterID`, `RestoreAttributes`, `CharacterSessions.Enter/Leave`, `OnlineStatusNotifications` |
| Chat and gateway | `LocalChatGateway`, `NoticeHub`, `Notices/Consume`, XMPP session and room delivery |
| Simulation | `serve_session`, `Sim::handle_with_frame_len`, `Sim::poll`, `Scene::poll`, `SimClient` dispatch and request completion |
| Space operations | Fighter launch, recovery, abilities, drone recovery, module work cycles, command bursts, P.A.N.I.C., ship buffs, tethering, relocation and clone jumps |
| Scheduled work | Ghost sites, ESS, market expiry, tournament recovery, container expiry, Homefront, faction warfare, signal tracking |
| Shared infrastructure | `DurableScheduler`, `EventBus`, `GameStoreCache`, `OwnerSession`, `ChargeSpentQueue` |

File references below are relative to `dotnet/src/` or `crates/`.

## Findings

### 1. Recovering an abandoned fighter squadron can restore destroyed members

**Severity — loses or doubles goods**

`Eve.Services.Space/SpaceFighters.cs:720,841–843`  
`Eve.Ships/CharacterShips.Fighters.cs:265,300–305,329–341`

1. An abandoned squadron contains four fighters.
2. The simulation reports that only two survive. The Host schedules the quantity update on a detached task.
3. Another pilot scoops the squadron before that task obtains the item lock.
4. The scoop transfers all four fighters. The delayed update finds that the item is no longer in space and exits.

The transaction locks serialize the writes but permit the wrong order. Normal landing already accounts for remaining members at line 232.

**Repair:** Apply the latest confirmed surviving quantity inside the scoop transaction, coordinating outstanding size changes with recovery.

**Test:** Delay the size writer, scoop the damaged squadron, release the writer, and verify two fighters in the destination after restart. Repeat with another owner.

### 2. Failed character entry can deadlock local chat and subsequent logins

**Severity — stops the server's login and local-chat processing**

`Eve.Services/ClientSession.cs:210–225,488–510`  
`Eve.Services.CharacterSelect/CharUnboundMgrService.cs:445–477`  
`Eve.Host/PublicGateway/LocalChatGateway.cs:193–203,259–266`

1. Pilot A fails an entry hook after changing session attributes.
2. Rollback takes A's session lock and calls `Change` through `RestoreAttributes`.
3. Pilot B enters a system and holds the chat lock while reading every connected session's character ID.
4. B waits for A's session lock. A invokes `AttributesChanged` and waits for B's chat lock.

The outer lock in `RestoreAttributes` remains held during event delivery. The existing rollback test uses one session.

**Repair:** Complete attribute restoration under the session lock, then raise the accumulated change event outside it.

**Test:** Coordinate a failed selection and a simultaneous system entry with barriers. Verify both complete and the original session state is restored.

### 3. A slow clone jump can stall every simulation reply and reverse a committed relocation

**Severity — wrong behaviour**

`Eve.Space/SimClient.cs:292–295,594–609,976–989`  
`Eve.Services.Space/SpaceSessions.Relocation.cs:447–506`  
`Eve.Host/Composition/HostJumpCloneStore.cs:238–299`

The simulation accepts entry. Its only Host-side reader then awaits the clone settlement, including wallet operations, implant changes and a fresh ship load. If settlement commits but the callback exceeds the 20-second request deadline, the caller starts capsule recovery while the callback can still attach the pilot to space.

Unrelated simulation replies wait behind the same callback. Removing the pending request does not cancel an already-running settlement.

**Repair:** Separate receipt of the simulation answer from settlement completion. Preserve ordering for the affected session and prevent timeout recovery from racing committed settlement.

**Test:** Pause the callback after database commit, exceed the request deadline, and issue another pilot's movement request. Verify that the second pilot proceeds and the first pilot has one consistent location and settlement.

### 4. Reserve-bank rounding can prevent an ESS payout indefinitely

**Severity — wrong behaviour affecting money**

`Eve.Services.Space/Ess/PgEssStore.cs:504–535,558–569`  
`Eve.Services.Space/Ess/EssRules.cs:79`  
`Eve.Services.Space/Ess/EssMigrations/0001_ess.sql:13`

With 10.01 ISK remaining, two linked pilots and a pulse large enough to exhaust the bank, each share rounds to 5.01 ISK. The resulting reserve balance is −0.01 ISK.

The database rejects the update. All wallet changes roll back, the pulse remains due, and the scheduler repeats the failure while membership and balance remain unchanged.

**Repair:** Divide integer cents and distribute the remainder deterministically.

**Test:** Exercise odd-cent balances with two, three and six linked pilots. Verify conservation, successful completion and replay safety.

### 5. One slow pilot can cause unrelated pilots to lose their tether

**Severity — wrong behaviour**

`Eve.Services.Space/SpaceSessions.Tether.cs:12–13,55–115`  
`Eve.Host/Persistence/Structures/TetherAuthority.cs:42–67`  
`eve-space/src/scene/tether.rs:215–241`

The Host renews three-second leases through a global `Task.WhenAll` and schedules the next refresh one second after the entire batch finishes. One pilot's database operation taking over two seconds can therefore expire another pilot's successfully renewed lease.

The simulation explicitly removes expired policies. The existing renewal test covers one pilot.

**Repair:** Give each pilot an independent renewal deadline, maintain one outstanding refresh per pilot, and batch shared system data.

**Test:** Hold one pilot's authority lookup for five seconds while another remains eligible. Verify uninterrupted tethering for the second pilot.

### 6. Command-burst retries can apply the same cycle twice

**Severity — wrong behaviour**

`Eve.Services.Space/SpaceContainers.cs:1091–1099`  
`Eve.Services.Space/SpaceContainers.Work.cs:51–53,96–109`  
`Eve.Services.Space/SpaceContainers.Burst.cs:69–119`  
`eve-space/src/modules/mod.rs:401`

The simulation resends unanswered work after two seconds. Two Host tasks for the same burst can both read an absent ledger entry, apply buffs and announce the result before either records completion.

The ledger's `ON CONFLICT` overwrites the last record after the effects have already occurred. Only mining receives explicit ordering.

**Repair:** Serialize matching in-flight cycles by owner and cycle ID, and make the durable buff grant and completion record atomic.

**Test:** Block the first recipient save beyond two simulation seconds. Deliver the repeated cycle and verify one grant, one expiry timestamp and one `OnFleetBoosted` notification.

### 7. Ghost-site retries can overwrite a newer ship condition

**Severity — wrong behaviour**

`Eve.Host/Composition/SpaceComposition.cs:583–601`  
`Eve.Services.Space/Sites/SiteContainerHacks.cs:33–48`  
`eve-space/src/sim/dispatch.rs:1340–1364`

The simulation applies the explosion and caches its survivor conditions. If the Host transaction fails, a later repair can commit before the retry. The retry reads the new database revision and receives the old cached explosion result.

The revision check now succeeds because it compares against the newly read revision.

**Repair:** Associate the original condition revisions with the detonation operation and preserve them across retries.

**Test:** Fail persistence after the simulation applies damage, commit a repair, then replay the detonation. Verify that the repair survives.

### 8. Fighter ability charges and cooldowns can disappear after simulation loss

**Severity — wrong behaviour**

`Eve.Services.Space/SpaceFighters.cs:355–357,863–899`  
`Eve.Ships/CharacterShips.Fighters.cs:367–387`

An accepted ability queues a detached save. The save constructs its slot snapshot inside the background task. If `OnLost` clears `_slots` first, that task persists an empty snapshot.

The existing restart test explicitly waits for persistence before rebuilding, excluding this ordering.

**Repair:** Capture the immutable slot state synchronously and order saves per squadron. Drain pending writes during shutdown and recovery.

**Test:** Delay the save, lose the simulation connection, then resume persistence and rebuild. Verify the consumed charge and cooldown.

### 9. Tournament cleanup can retry forever after a simulation restart

**Severity — wrong behaviour**

`Eve.Host/Persistence/Tournaments/PersistenceTournamentMatches.CutoffIntents.cs:116–164`  
`Eve.Host/Persistence/Tournaments/PersistenceTournamentMatches.Metrics.cs:136–151`  
`eve-space/src/sim/dispatch.rs:751–771,833–847`

A fresh simulation starts with no scenes. A pending release for an unoccupied system receives an error or unavailable status. The Host keeps retrying, and the closing match retains the unique `system_id`.

The existing recovery test resets Host state while retaining the loaded simulation scene.

**Repair:** Make release idempotent across simulation lifetimes, preserving protection against late registration.

**Test:** Restart the simulation between registration and release without entering the system again. Verify cleanup completes and the system becomes available.

### 10. A stalled TCP client can remain connected after its queue is discarded

**Severity — wrong behaviour**

`eve-net/src/host.rs:259–274`  
`eve-net/src/server.rs:144–170,180–205`

When a client stops reading, its writer can block in `write_all`. Once the outbound queue fills, the Host-link reader removes its sender. The blocked writer cannot observe that removal, and the inbound relay can continue forwarding packets.

The existing slow-client test resumes reading before checking closure.

**Repair:** Signal connection cancellation directly when the outbound queue fails and make the writer participate in cancellation.

**Test:** Keep the client permanently unreadable and verify the Host receives `SessionClose` while healthy clients continue.

### 11. A saturated Host connection can silently discard the disconnect frame

**Severity — wrong behaviour**

`Eve.Host/HostServer.cs:558–601`

When the connection-wide outbound budget is exhausted, a failed send removes the session and posts a disconnect through the same exhausted queue. The second failure has no associated sink and returns silently.

The front can retain a connection whose Host actor has already disappeared. Existing tests cover the per-session byte budget.

**Repair:** Guarantee ordered delivery of lifecycle control frames or terminate the failed front link when delivery becomes impossible.

**Test:** Block the front writer, exhaust the aggregate budget across multiple sessions, then resume it and verify every removed session reaches a terminal state.

### 12. Concurrent buff reads and updates access an unprotected collection

**Severity — wrong behaviour**

`Eve.Services.Space/ShipBuffs.cs:16–21,72,115–120`  
`Eve.Dogma/BuffRegistry.cs:127–142`

A ship refresh enumerates buff collections through `EffectsOf` while another burst or expiry sweep mutates the same dictionaries and input lists. `EffectsOf` bypasses the lock used by the other accessors.

The per-pilot dogma semaphore does not protect burst application or the global sweep.

**Repair:** Materialize `EffectsOf` under the existing buff lock.

**Test:** Run overlapping applications, expiry sweeps and effect reads for the same ship, checking both exception-free execution and resulting effects.

### 13. Tether refresh repeatedly loads the complete structure directory

**Severity — slow**

`Eve.Host/Persistence/Structures/PersistenceStructureDirectoryReadModel.cs:302–319,870–892`  
`Eve.Structures/StructureStore.cs:494–515`  
`Eve.Services.Space/SpaceSessions.Tether.cs:79–95`

Every eligible pilot requests the complete structure table, including destroyed structures. Each qualifying structure can trigger another whole-directory load through docking authorization. Even pilots with no candidate structures subsequently load combat state and a full ship snapshot.

The existing system index cannot benefit the unrestricted directory query.

**Repair:** Read active structures by system once per refresh, batch docking-access checks, release the listing connection before further lookups and skip unnecessary ship work when candidates are empty.

**Test:** Count SQL operations for 100 pilots sharing a system and verify that global directory reads disappear.

### 14. ESS maintenance performs synchronized database work for every deployed system

**Severity — slow**

`Eve.Services.Space/Ess/PgEssStore.cs:145–165,389–429,461–493`  
`Eve.Host/Composition/EssComposition.cs:65–69,147–155`

New systems receive the same payout deadline. When it arrives, the scheduler processes each separately, opens a transaction, locks the system and reloads sovereignty data even when the main bank is empty.

Active reserve links also cause sequential simulation distance requests while holding the system row lock at lines 583–600.

**Repair:** Advance empty-bank deadlines in bulk, resolve sovereignty for funded systems together, and perform range observations outside the locked settlement section with final revalidation.

**Test:** Advance a large deployment to its common deadline and measure queries, lock duration and unrelated scheduler progress.

### 15. Normal logoff leaks one outbound budget per session

**Severity — slow**

`Eve.Host/HostServer.cs:299,392–397,551–582`

The first outbound packet creates a `_sessionQueueBudgets` entry. A normal `SessionClose` removes the session and completes its actor, but only Host-initiated `Disconnect` removes the budget.

Session IDs increase monotonically, so repeated logins accumulate entries throughout the front connection's lifetime.

**Repair:** Own the budget directly on `LinkSink`, allowing queued frames to retain it only until written.

**Test:** Open and normally close 10,000 sessions on one front connection. Verify budget storage returns to baseline.

### 16. Simulation replay caches retain completed operations indefinitely

**Severity — slow**

`eve-space/src/sim/mod.rs:122–124`  
`eve-space/src/sim/spawn.rs:918,1112,1196–1213`  
`eve-space/src/sim/dispatch.rs:1363`

Successful public movements retain fingerprints, public entries retain complete `Enter` records, and ghost detonations retain survivor vectors. Session departure and scene removal leave all three maps intact.

The Host exercises these paths through fleet filament travel, clone jumping and ghost-site jobs. Current tests establish replay correctness without testing retirement.

**Repair:** Retire records when their authoritative retry lifetime ends, retaining sufficient identity information to reject conflicting retries.

**Test:** Complete repeated movements and detonations, remove their sessions and scenes, then verify bounded retained state and valid outstanding replays.

### 17. Market startup performs one transaction per open order

**Severity — slow**

`Eve.Services.Market/MarketExpiryWorker.cs:48–63`  
`Eve.Scheduler/DurableScheduler.cs:99–106,127–145`

Every startup enumerates open resting orders and individually schedules each expiry. Even existing jobs incur a transaction and conflict update. Host startup awaits completion.

The existing restart tests establish recovery for individual orders.

**Repair:** Use a bulk missing-job insertion preserving the market's 100-attempt policy, existing expiry deadlines and running jobs.

**Test:** Restart with 10,000 existing orders and a small number of missing jobs. Verify bounded database round trips and restoration of exactly the missing jobs.

## Coverage and verification

**Read without identifying a surviving fault in the inspected path:** inbound session queue accounting, per-account lifecycle ordering, simulation read-command reply ordering, drone scoop completion tracking, ammunition batching, XMPP outbound cancellation, event publication horizons, GameStore flush locking and signal-tracker registration pruning.

**Not fully reached:** every individual gameplay RPC, all NPC and combat simulation internals, complete Homefront and faction-warfare settlement paths, every scheduler subscriber, and all cache implementations.

**Verification:** Used codebase-memory and Serena. The index showed stale metadata, so source locations were checked through Serena. Reviewed relevant existing tests, migrations, ADRs and historical Git diffs. Full commit-by-commit history was outside the permitted shell commands. The supplied client files inspected identify themselves as V24.02, so exact V24.01 compatibility remains unverified.

**No files changed.** Git status was clean and both diff checks passed. No builds, tests, database operations, servers, clients or network access were run. These findings are static-review conclusions awaiting the proposed regression tests.