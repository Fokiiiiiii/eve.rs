## Entry points reviewed

Protocol `130` has **110 inbound message variants** in `crates/eve-space/src/sim/dispatch.rs:614–951`.

| Area | Entry points |
|---|---|
| Transport and clock | `serve_hosts`, `serve_connection`, `read_hello`, `serve_session`, `Message::decode`, `Sim::handle_with_frame_len`, `Sim::poll`, `Scene::poll`, `Message::encode_into` |
| Sessions | `Hello`, `Enter`, `Leave`, `Bind`, `UpdateState`, `Spawn`, `Destroy`, `Respawn`, `ControlStructure`, `CrimewatchFlagActive`, `EmpireSentryOffense`, `GhostExplosion`, `DetonateGhostSite`, `IncursionPenalty`, `RemoveUnpilotedShip`, `RemoveSpawnedShip` |
| Movement and targeting | `Command` codes 1–16, 18–23, 25–28, 30–32, 34–39 and 254 |
| Scene queries and transfers | `GetSceneBody`, `GetVisibleShips`, `GetDeploymentBalls`, `EnterPublicParticipant`, `MovePublicParticipant` |
| Abyssal and AIR | `EnsureAbyssalScene`, `EnsureAirObject`, `EnsureAbyssalSceneObject`, `EnsureAbyssalRewardCache`, `EnsureAbyssalEnvironmentObject`, `EnsureAbyssalLootContainer`, `RefreshAbyssalNpc`, `MoveAbyssalParticipant`, `RebindAbyssalSession`, `RemoveAbyssalScene`, `EnsureAbyssalTracePublished`, `RemoveAbyssalTrace`, `RemoveAbyssalParticipant`, `GetAbyssalParticipantPose` |
| Fitting | `HeatProfile`, `ModuleOverheat`, `ModuleOffline`, `RackOverheat`, `Activate`, `StructureDamageCandidatesResult`, `StructureDamageCandidatesFieldResult`, `ModuleWorkResult`, `RemoteRepairCycleResult`, `AdjustCharge`, `UpdateEffect`, `BuffState`, `ShipSpec` |
| Companions | `LaunchDrone`, `LaunchFighter`, `FighterOrder`, `FighterGotoPoint`, `DroneCommand`, `DroneWorkResult` |
| Objects | `PlaceAsteroid`, `PlaceWreck`, `PlaceContainer`, `ChangeWreck`, `RemoveWreck`, `Deployed`, `RemoveDeployed`, `TractorWreck`, `PlaceProbe`, `RemoveProbe`, `PlaceDisruptor`, `SetDisruptorActive`, `PlaceInhibitor`, `PlaceObservatory`, `RemoteDecloakPing`, `SetSlimField` |
| Structures and travel | `PlaceStructure`, `RemoveStructure`, `SetStructureState`, `SetStructureMoonMiningState`, `UpsertMoonChunk`, `RemoveMoonChunk`, `PlaceWormhole`, `RemoveWormhole`, `PlaceCynoBeacon`, `RemoveCynoBeacon`, `PlaceControlTower`, `PlaceBattery`, `BatteryTarget`, `BatteryFire`, `PlaceForceField`, `RemoveForceField`, `SetForceFieldAccess`, `ShipForceFieldPassword`, `SentryPolicy`, `SentryBattery`, `SentryPilot`, `TetherPolicy` |
| Sites | `PlaceDeadspacePocket`, `PlaceAccelerationGate`, `PlaceCapturePoint`, `PlaceBattlefieldScoreboard`, `PlaceAnalysisBeacon`, `SetAnalysisBeaconState` |
| Tournament | `RegisterTournamentMetrics`, `ReadTournamentMetrics`, `ReadTournamentMetricsV2`, `ReleaseTournamentMetrics`, `RegisterTournamentCutoff`, `ReadTournamentCutoff`, `ReleaseTournamentCutoff`, `EnsureTournamentBeacon`, `RemoveTournamentBeacon`, `QueryTournamentWreck`, `RemoveTournamentWreck` |

## Findings

The following are static code findings. Rust paths below are relative to `crates/eve-space/src/`.

### 1. Releasing structure control discards ammunition consumption and destruction events

**Severity — loses or doubles goods or money**

`scene/session.rs:290`, `modules/activation.rs:1422`, `modules/cycle.rs:243`

- **Sequence:** A pilot fires a repeating gun with two rounds. Another pilot releases structure control just after the second shot becomes due and before the next poll. Teardown settles every pilot's modules and discards the returned events.
- **Why it survives:** The shot changes simulation state, but its final `ChargeSpent` never reaches `SpaceSessions.cs:1589`. `CharacterShips.Ammo.cs:1182` only updates inventory after receiving that count. A lethal shot can also lose `Destroyed`.
- **Repair:** Preserve settlement output before appending structure teardown events.
- **Test:** Release control precisely across the final shot. Assert one persisted ammunition deletion, one destruction settlement when lethal, and correct event order.

### 2. Returning from structure control loses the pilot's identity

**Severity — wrong rights**

`scene/docking.rs:190`, `scene/session.rs:249–272`, `scene/force_field.rs:178–202`

- **Sequence:** Board a structure from space, return to the original hull, then approach a force field admitting the pilot's corporation.
- **Why it survives:** Boarding clears character, corporation, alliance, faction and security fields. Release restores the physical hull with those fields still cleared. The Host restores session identifiers, but the normal release path sends no replacement ship specification.
- **Repair:** Restore the authoritative pilot identity before announcing the returned hull.
- **Test:** Extend `scene/tests.rs:5023` to verify restored identity, observer slim items and corporation-based field admission.

### 3. Overheated modules awaiting Host settlement can stall the simulation

**Severity — stops the server**

`scene/session.rs:945`, `scene/heat.rs:266`, `modules/activation.rs:1542–1567`, `modules/cycle.rs:93`

- **Sequence:** Start a mutadaptive repair cycle, request overload during that cycle, and reach its boundary with a cold rack.
- **Why it survives:** The repair records a pending Host response. Module scheduling skips that pending cycle, while heat scheduling keeps returning its original deadline. The synchronous poll cannot return to send the request or receive the answer. The inner module iteration guard does not cover this outer loop.
- **Repair:** Derive heat deadlines from unsettled cycle boundaries and exclude already processed pending cycles.
- **Test:** Combine `modules/tests.rs:1294` with an overload request. Verify that polling returns, emits one repair request and resumes after its matching answer.

### 4. A crowded deployment query aborts `eve-sim`

**Severity — stops the server**

`scene/abyssal_deployment.rs:7–85`, `sim/spawn.rs:750`, `link/payload.rs:570`

- **Sequence:** Populate a public system with more than 8,192 qualifying deployment entries, including celestial warp-in points, asteroids, wrecks and ships. Request structure anchoring.
- **Why it survives:** The collector returns every qualifying entry. The encoder asserts that at most 8,192 exist. `StructureComposition.cs:486` issues the query, and the persistence schema imposes no corresponding population bound. Release builds use `panic = "abort"`.
- **Repair:** Transfer the complete placement data in bounded IPC parts, preserving every collision candidate.
- **Test:** Round-trip 8,192 and 8,193 entries through both codecs and verify placement decisions against the complete population.

### 5. A late heat message disconnects every simulation session

**Severity — stops the server's active simulation**

`sim/dispatch.rs:1434–1470`, `crates/eve-sim/src/lib.rs:182`

- **Sequence:** Begin an overload request, destroy the pilot's ship while the Host awaits its fitting snapshot, then deliver the queued heat profile or overload command.
- **Why it survives:** `SpaceSessions.Modules.cs:1292–1308` performs asynchronous work before sending. Rust treats an absent pilot or obsolete fitting as a protocol error. That ends the shared connection and discards its entire `Sim`.
- **Repair:** Handle stale one-way updates locally. Preserve the existing link and valid pilot state.
- **Test:** Destroy one of two pilots, deliver its outstanding heat messages, then verify the second pilot can still issue commands on the same connection.

### 6. Large ballpark snapshots disconnect the shared Host link

**Severity — stops the server's active simulation**

`scene/session.rs:339–373`, `payload.rs:461–506`, `link/payload.rs:2327`

- **Sequence:** Accumulate enough visible ships and objects for the marshalled `SetState` notification to exceed 1 MiB. Bind or request a state refresh.
- **Why it survives:** Rust writes the complete notification as one frame. `SimClient.cs:220` rejects frames exceeding `SimCodec.MaxFrame`. Reconnection recreates simulation state.
- **Repair:** Support transport-level fragmentation and reassembly while preserving the single client-visible state and notification order.
- **Test:** Generate snapshots immediately below and above the frame boundary and verify uninterrupted binding.

### 7. A ship refresh can panic on invalid capacitor capacity

**Severity — stops the server**

`link/decode_message.rs:386`, `scene/session.rs:749`, `modules/mod.rs:833`

- **Sequence:** Enter with a valid capacitor, then refresh the ship with a negative or NaN capacitor capacity and no absolute charge override.
- **Why it survives:** The decoder validates several ship attributes but omits capacitor capacity. `Capacitor::respec` passes it directly to `clamp` as the upper bound. The C# encoder writes that field unchanged.
- **Repair:** Validate finite, nonnegative capacity before replacing live state.
- **Test:** Exercise both invalid capacities through encoded `ShipSpec` messages and verify the previous state survives.
  
The link-level failure is established. I did not establish a normal player fitting that generates these values.

### 8. A command from a third ship can erase a collision

**Severity — wrong behaviour**

`scene/movement.rs:32–37`, `scene/collision.rs:49–54,527–539`

- **Sequence:** Two fast ships cross between polls. A distant third pilot issues a movement command after the crossing but before the next poll.
- **Why it survives:** `settle_pilot` advances all ships, then limits collision resolution to the requesting pilot. The crossing pair loses its previous positions. The next poll cannot reconstruct their swept collision.
- **Repair:** Resolve collisions for every ship advanced over the interval.
- **Test:** Extend `scene/tests.rs:735` with an unrelated third-pilot command and compare against uninterrupted settlement.

### 9. Changing a drone order loses committed mining and salvage results

**Severity — wrong behaviour**

`drones/work.rs:278–292`, `drones/launch.rs:487–498,581–588`

- **Sequence:** A drone submits its final mining cycle. The Host commits depletion. Before its answer arrives, recall the drone or assign another rock.
- **Why it survives:** The result handler requires the original task and cycle to remain current. `CharacterShips.Cargo.cs:532–581` has already committed the stock change. The same issue affects completed salvage after the wreck has been deleted.
- **Repair:** Track outstanding grants independently of the drone's current order. Apply committed object changes exactly once without restarting the old task.
- **Test:** Delay a successful final grant across recall and retargeting. Verify depletion, observer updates and replay safety.

### 10. State refresh loses live drones and Abyssal traces

**Severity — wrong behaviour**

`payload.rs:378–381,505`, `scene/session.rs:481–511`, `crowd/abyssal_traces.rs:115–129`

- **Sequence:** Launch a drone and enter sight of an Abyssal trace. Issue `UpdateStateRequest`.
- **Why it survives:** `michelle.py:970–980` replaces the drone map and clears the ballpark. Rust supplies an empty drone rowset and omits traces from refreshed state. The visibility cache still considers the trace delivered.
- **Repair:** Populate snapshot drone rows from live drone state and reintroduce visible traces after `SetState`, as binding already does.
- **Test:** Refresh twice with an idle drone and a visible trace. Verify both remain usable without duplicates.

### 11. Abyssal reconnection leaves observers tracking the old session

**Severity — wrong behaviour**

`scene/abyssal.rs:626–655`, `crowd/ships.rs:129–135,192–206`

- **Sequence:** Two participants share a room. One reconnects under a new session and departs or dies before reconciliation.
- **Why it survives:** Rebinding moves the pilot and drone controller references but leaves other participants' `sees` sets keyed by the old session. Departure notifications look up the new session.
- **Repair:** Reuse `rekey_ship_in_views` during rebinding and invalidate the corresponding cached positions.
- **Test:** Rebind with a second bound observer, then destroy the reconnecting ship before polling. Verify exactly one removal.

### 12. Drone commands can wait 20 seconds for an answer that never arrives

**Severity — wrong behaviour**

`sim/dispatch.rs:1983–2004`

- **Sequence:** Submit a drone order while docking or destruction completes before the order reaches Rust.
- **Why it survives:** Commands 1–10 return an empty message vector when the session has disappeared. `SimClient.cs:1442` registers a pending answer with a 20-second default timeout.
- **Repair:** Complete the request using the existing per-drone `NOT_CONTROLLED` result already handled by `SpaceDrones.cs:638–649`.
- **Test:** Deliver each order after departure and assert one correlated reply with no outstanding request.

### 13. Structure observers retain removed deployables

**Severity — wrong behaviour**

`deployable.rs:683–725,795,1403,1474`

- **Sequence:** Control a structure, observe a nearby probe through reconciliation, then recall the probe.
- **Why it survives:** Reconciliation includes structure observers. Removal filters recipients through `pilots` alone. The deleted object cannot participate in later reconciliation.
- **Repair:** Use the same bound-observer membership for addition and removal.
- **Test:** Verify `RemoveBalls` reaches both a flying pilot and a docked structure controller exactly once. The client handler is `michelle.py:1334`.

### 14. Tractor release updates are silently discarded

**Severity — wrong behaviour**

`scene/movement.rs:129`, `tractor.rs:79–103,151–162`

- **Sequence:** Pull a wreck while another pilot watches, then log off the pulling ship.
- **Why it survives:** Orphan cleanup stops the wreck internally but discards the generated movement updates. The existing regression at `modules/tests.rs:3917` checks only internal ownership.
- **Repair:** Append the existing release output to the scene backlog.
- **Test:** Verify the observer receives the stop, zero velocity and speed changes following departure.

### 15. Removed structures can retain entire empty scenes

**Severity — slow**

`scene/session.rs:162,217`, `scene/structures.rs:320–323`, `scene/mod.rs:1508`

- **Sequence:** Take and release structure control, remove that structure, then let the last pilot leave.
- **Why it survives:** The lease generation survives permanent structure removal. The scene emptiness check requires the generation map to be empty, keeping the scene in every subsequent poll.
- **Repair:** Retire the removed structure's lease record when its physical identity is retired, preserving stale-request protection for existing structures.
- **Test:** Repeat control and permanent removal across systems and verify empty scenes are reclaimed.

### 16. Fighter movement accepts non-finite coordinates

**Severity — wrong behaviour**

`link/decode_message.rs:2670–2677`, `fighters.rs:255–275`

- **Sequence:** A fighter point order contains a non-finite coordinate. The Host forwards it and Rust replaces the fighter's course and broadcasts the point.
- **Why it survives:** `SpaceFighters.cs:1358–1379` checks numeric types and coordinate count. Neither endpoint checks finiteness. EveJS's `fighterRuntime.js:1174` does.
- **Repair:** Validate all coordinates before clearing the current task or changing course.
- **Test:** Cover NaN and both infinities on each axis. Preserve the previous course and emit no invalid movement.

### 17. Several common operations perform avoidable quadratic work

**Severity — slow**

| Location | Reproduction and cause | Smallest repair and proof |
|---|---|---|
| `scene/abyssal_deployment.rs:8,94` | Request deployment data or a public participant pose with N ships. Each resident invokes `settle_pilot`, which advances all N ships. | Settle the scene once per snapshot. Compare identical snapshots and count motion advances at N and 2N. |
| `scene/decloak.rs:45–89,121–131` | Place N cloaked ships outside each other's proximity range. Every poll scans all ships for every cloaked ship. | Query nearby spatial candidates and preserve nearest-trigger selection. Compare against exhaustive results across grid boundaries. |
| `drones/threats.rs:59–83`, `drones/launch.rs:189–195` | Assign many assisting drones during fleet combat. Each aggression scans every drone, and each following drone scans pilots for its designated character. | Build the character lookup and assistance groups once per pass. Compare target choices and lookup counts as fleet size doubles. |
| `tractor.rs:106–118` | Maintain N ships and N wrecks with no active tractors. Each moving ship scans every wreck. | Index active pulls by source or group them once per settlement. Verify unchanged movement with zero, one and multiple pulls. |

## Verification and coverage

**No files changed.** `git diff --check HEAD` passed, the tracked diff was empty, and the worktree remained detached. No builds, tests, database operations, server launches or client launches were performed.

I reviewed the current source, relevant regression tests, database migrations, Host callers, historical Git diff ranges and selected read-only client and EveJS references. Codebase-memory eventually returned `Transport closed`. I continued with Serena alone as instructed.

**Read without a surviving finding:** handshake replacement, frame-length handling, bounded scalar reads, the guarded public-entry `unwrap`, ordinary movement argument validation, docking confirmation correlation, public transfer replay checks, normal jump restoration, tournament cutoff correlation, module mining replay handling and structure-damage candidate identity checks.

**Incomplete coverage:** exhaustive NPC behaviour-tree paths, every individual module action, every placement subtype, all integer-overflow paths and every database-backed caller. Performance findings follow directly from loop structure. Runtime impact, graphical-client behaviour and database outcomes remain unverified.