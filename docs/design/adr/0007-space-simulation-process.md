# ADR 0007: Space is a separate Rust process, `eve-sim`, that the service host commands over a link

- Status: accepted
- Date: 2026-09-29
- Decided by: the repository owner's direction (ADR 0001, `docs/project/README.md` "Simulation in Rust"); the details are the implementer's.

Simlink version 134 accepts the six sized NPC self-repair effect IDs (2192–2197) in the existing spawn identity record. The frame layout stays the same. The version change prevents a Host that sends these effects from using an older simulator that would reject the spawn.

Simlink version 135 adds the Host-only `npc.BeltOccupied` service notice inside the existing `ServiceNotify` envelope. Its tuple carries the solar system, ship, belt and belt position coordinates. The version gate prevents an older Host from forwarding the internal notice through its generic client notification path.

## Context

Slice S4 puts a character's ship in space: it undocks, the client is sent the solar system's balls and then the
changes to them, it flies, and it docks again. What the client observes (recorded from the reference with the
headless client, `oracle/fixtures/scenarios/undock.json`):

- `ship.Undock(shipID, ignoreContraband, onlineModules=)` answers a bound object and the client is sent, in one
  burst, `OnItemsChanged` (the ship's row, now in space), `OnMachoObjectDisconnect` for the objects bound to the
  station, the session change (`stationid` gone, `solarsystemid` and `solarsystemid2` set) and
  `OnInvulunOnUndockingUpdated`.
- The client then binds `beyonce` for the solar system and is sent `OnSetTimeDilation`, `DoSimClockRebase` and a
  series of `DoDestinyUpdate`: `AddBalls2` of its own ship, special effects and ball settings, a `SetState` with a
  ball for every station and celestial of the system (a buffer the destiny kernel decodes) with their slim items,
  then the ship's agility and top speed. `UpdateStateRequest` is answered by another `SetState`.
- From then on each command (`CmdSetSpeedFraction`, `CmdGotoDirection`, `CmdStop`, `CmdDock`) answers `None` and
  produces one `DoDestinyUpdate` with one action at the current stamp. The client integrates motion itself: the server
  says what changed, not where things are every tick.
- The destiny stamp is the sim clock in whole seconds; time dilation says how much slower than that the sim runs.

The wire encoding of balls, the motion integrator and their oracle fixtures exist (`crates/eve-destiny`). What does
not exist is the scene: which balls a system has, who is where, how commands change a ball, when a ship has docked.

## Decision

1. **The simulation is its own process**, `eve-sim` (Rust), started next to the host and the front. It owns scenes
   (one per solar system that has a player in it), their balls and the ships in them. It reads the static data from the SDE
   files (`EVE_SDE_DIR`), not from PostgreSQL, so it starts with nothing else running. A crash of the simulation
   does not take the network front or the host down (the reason ADR 0002 gives for separate processes).
2. **The host commands it and the host talks to the client.** The sim never touches a client connection. It hands the
   host what to send (`Notify`: a notification name, how it is addressed and the marshalled arguments) and the host
   wraps it in the session's own notification numbering, so the order the client sees is the one the host decides.
   The host owns the session, the database and every decision that is not about motion in space (may this ship
   undock, where does the character live after docking).
3. **The link is a Unix socket with the framing of ADR 0002** (`u32 length | u8 kind | body`, little endian, text
   `u16 length + UTF-8`, byte strings `u32 length + bytes`), versioned by `Hello`. One host per sim. A frame of one
   session is delivered in order.
4. **The host gives the sim numbers, not rules.** A ship enters a scene with what motion needs, worked out by dogma
   (ADR 0004): mass, radius, top speed, inertia (agility), warp speed, and what its slim item shows (names, ids,
   the modules). A change to them (skills, fitting) is another message. The sim does not know skills or modules.
5. **Base messages (version 2).** Every message of the host that has to be answered is answered by one of the simulation's;
   the rest are not. `oracle/fixtures/simlink/messages.json` holds the golden frames (`tools/dev/gen-simlink-fixtures.py`).

   | Kind | Code | Direction | Body |
   |---|---|---|---|
   | `Hello` | 1 | host -> sim | `u16 version` |
   | `HelloAck` | 2 | sim -> host | `u16 version`, `u32 pollHz` |
   | `Enter` | 3 | host -> sim | `u64 sessionId`, `i32 solarSystemId`, `u8 how` (0 undock, 1 already in space), `i64 stationId` (0 when not undocking), the ship's spec |
   | `EnterReply` | 13 | sim -> host | `u64 sessionId`, `u8 status` (0 done, 1 refused), text `reason` (empty when done) |
   | `Leave` | 4 | host -> sim | `u64 sessionId`, `u8 why` (0 docked, 1 logged off, 2 jumped, 3 ejected, 4 boarded, 5 combat logoff) |
   | `Bind` | 5 | host -> sim | `u64 sessionId`: the client bound the solar system's ballpark, send it the scene |
   | `UpdateState` | 6 | host -> sim | `u64 sessionId`: `UpdateStateRequest` |
   | `Command` | 7 | host -> sim | `u64 sessionId`, `u8 command` (1 speed fraction, 2 go in a direction, 3 stop, 4 dock, 5 follow a body `(id, range)`, 6 orbit a body `(id, distance)`, 7 align to a body `(id)`, 8 warp to a body `(id, range)`, 9 jump through a stargate `(gateId, leadsToGateId)`, the second 0 when the client does not say; internal 254 is the Host's `(stationId, allowed 0|1)` final docking decision), `u8 argc`, `f64 args[argc]` (ids travel as `f64` up to 2^53) |
   | `ShipSpec` | 8 | host -> sim | `u64 sessionId`, the ship's spec: new numbers for a ship in space |
   | `Notify` | 9 | sim -> host | `u64 sessionId`, text `name`, text `idType`, bytes `marshalledArgs` (a marshalled tuple of the arguments) |
   | `ServiceNotify` | 125 | sim -> host | `u64 sessionId`, text `service`, text `method`, bytes `marshalledArgs` (a marshalled tuple of method arguments) |
   | `Docked` | 10 | sim -> host | `u64 sessionId`, `i64 stationId`: the ship has arrived and the docking is done in space; the host moves the character |
   | `Refused` | 11 | sim -> host | `u64 sessionId`, `u8 command`, text `reason`: a command the scene cannot do (the host answers the client with the reason) |
   | `Accepted` | 12 | sim -> host | `u64 sessionId`, `u8 command`, `i64 at`: a command was accepted (`Dock` uses a FILETIME). Internal command 255 means the four-second docking delay elapsed; `at` is the pending station id and the Host must recheck eligibility before sending internal command 254. Normal `DoDestinyUpdate` notifications stay held for the next whole-second boundary; the reply stays immediate. |
   | `Approaching` | 14 | sim -> host | `u64 sessionId`, `u8 command`, `f64 distance`: a `Dock` could not be done from here, the ship now follows the station; the host answers the call with `DockingApproach` (the distance is metres off the station's surface). The scene retains that station as the pending dock target and accepts docking when the ship reaches range, after rechecking current eligibility. |
   | `Jumping` | 15 | sim -> host | `u64 sessionId`, `u8 command`, `i32 destinationSystem`, `i64 destinationGate`: a `Jump` was accepted (the jump-out effect was sent, sent after that update); the host queues the pilot for the system and answers the call |
   | `Jumped` | 16 | sim -> host | `u64 sessionId`, `i32 fromSystem`, `i64 fromGate`, `i32 toSystem`, `i64 toGate`: the ship has left the scene it was in and is in that of the other system, in front of `toGate`; the host moves the ship and the character and tells the client |

   The ship's spec is `i64 shipId`, `i64 characterId`, `i32 typeId`, `i32 groupId`, `i32 categoryId`, text `name`,
   `i64 ownerId`, `i32 corporationId`, `i32 allianceId`, `i32 warFactionId`, `f64 securityStatus`, `f64 radius`,
   `f64 mass`, `f64 maxVelocity`, `f64 agility`, `f64 warpSpeedAu`, `f64 shieldRechargeMs`, `u32 moduleCount` and per
   module `i64 itemId`, `i32 typeId`, `i32 flag`.

   The client's movement calls answer `None`, so the host does not wait for the sim; the sim still says what became of each command,
   after the update it made: `Accepted` (also for an order the ship already follows, which makes no update) or `Refused` (with why).
   The host needs that to end the undocking protection at the first movement that was accepted. A `Dock` is answered by `Accepted`,
   `Approaching` or `Refused`, and an `Enter` by `EnterReply`.

6. **The scene is a deterministic function of its inputs.** A scene has no clock: every call says what time it is (a
   FILETIME) and a ship's position and velocity are worked out from when they were last settled to that time with the
   carbon integrator (the ship eases towards the speed it is asked for). What the client is told is stamped with the
   destiny stamp (whole seconds of the Unix clock), never more than two ahead of the clock, as the reference does.
   Time dilation is reported and constant 1.0 until load says otherwise. With the same messages at the same times the
   sim emits the same bytes, which is what the differential tests check. A poll notices when the four-second docking delay expires and tells the Host with internal `Accepted` command 255; the ship leaves the scene only after the Host rechecks movement timers, module restrictions and structure access, then sends internal `Command` 254 with an allow decision (`pollHz` a second).

7. **Static data is built once per system** (`world`): the stations and celestials as rigid balls with their slim
   items, from the SDE. A scene copies them; nothing mutates them.

## Consequences

- Good: the sim can be run, tested and benchmarked without a database, a client or the host; a scene call is a
  Rust function of plain data; the protocol layer stays in the host, so one place numbers notifications.
- Bad: a notification travels sim -> host -> front -> client (two extra hops); at destiny's rate (a handful per
  second per pilot) this is small, and the front may take over the delivery later with the same message
  (`Notify` addressed to the front) if it shows in a profile.
- Bad: a third process to start and supervise. `tools/dev/run-eve-live.sh` starts it; a host that cannot reach it
  refuses `Undock` with a message rather than hang.
- The slice: undock, `beyonce` bind and state, `CmdSetSpeedFraction`, `CmdGotoDirection`, `CmdStop`, `CmdDock`
  (within the docking range; approaching a station from beyond it comes next). Warp, stargate jumps, targeting and combat, drones and NPCs come as later slices over
  the same link (new commands and new `Notify`s, not new mechanisms).

## Alternatives considered

- **The simulation inside the network front**: one process fewer and no extra hop, but the front would number the
  session's notifications too (`sn`), so two writers would share one sequence; and a scene crash would drop every
  connection. Revisit if the hops matter.
- **The simulation inside the host (C#)**: no link at all, but it gives up the tick's predictability (GC pauses)
  and the Rust destiny kernel already verified against the reference.
- **A library called through FFI**: fastest, but couples lifetimes and memory (ADR 0002 rejected the same for
  the front).

## Current SimLink kinds (protocol 121)

The current protocol version is 121 (`ProtocolVersion` in `dotnet/src/Eve.Space/SimCodec.cs` and `PROTOCOL_VERSION` in `crates/eve-space/src/link/mod.rs`; `Hello` and `HelloAck` carry it). A structure placement ends with the jump bridge destination solar system (i32, zero when unlinked or not a jump bridge). The kind codes are in `crates/eve-space/src/link/kind.rs`, and `oracle/fixtures/simlink/messages.json` holds frames for the kinds below.

Protocol 121 replaces the optional lock range modifier row in the ship spec with a u32 count of rows. Each row is i32 attribute ID, f64 basis, f64 floor, f64 cap, and a u32 count of f64 PostPercent source values. The simulation merges these sources with its cycling effects on lock range, maximum velocity, signature radius, scan resolution and the four sensor strengths. It uses up to eight modifiers per sign, as in the client's `stackingNurfedAttribute.py:12-13,97-100`. Effect movement numbers carry the same row list after mass, velocity and signature. `UpdateEffect` ends with a u8 presence flag and the movement numbers to restore at stop when present, so a fitting refresh updates the stop state even during the last cycle.

Protocol 120 extends only the ship refresh (kind 8) with an optional absolute capacitor charge in GJ (u8 presence then f64) and a u32 count of drone hull weapons keyed by drone item ID. Only an online payment replaces live charge. Ordinary refreshes preserve simulation charge and drone shot timers. `UpdateEffect` (kind 61) appends an optional action (u8 presence then the activation action) and f64 fallback capacitor cost. The simulation applies them together with duration, cost and weapon at the next cycle, retaining its round count.

Protocol 117 appends an `i64` loot fleet ID to `PlaceWreck`, including placements embedded in `EnsureAbyssalLootContainer`. Zero means the wreck has no fleet loot rights.

Protocol 119 appends an `i64` depleted-units count to `ModuleWorkResult` and to the drone work result, so each mining grant reports its own depletion of the rock, and ends `ShipSpec` with a counted list of compression facilities (`i32` type-list ID, `i32` range each).

Protocol 114 extends `Destroyed` with a u32 count and i64 character IDs from the NPC's grid at death, followed by the i32 solar-system ID, i64 FILETIME of the death and u8 flag for a ship registered by the simulation. The Host uses the snapshot for NPC bounty sharing and the system and time to identify a resident NPC's wreck across scene reloads.

Protocol 115 adds movement command 36 for `CmdGotoBookmark` (`movementFunctions.py:406`). The Host resolves an accessible bookmark in the pilot's own system and sends `[itemID]`, `[x, y, z]`, or `[itemID, x, y, z]`. The simulation follows a live item at zero range or uses the saved point when the item is unavailable, as in EveJS's `Handle_CmdGotoBookmark`.

Protocol 116 adds drone command 12. The Host sends the controller session, the aggression setting in the target field (0 for passive or 1 for aggressive), and an empty drone list. The simulation acknowledges it with empty drone results. The setting controls automatic retaliation; explicit orders are unaffected.

| Kinds | Messages | Introduced in protocol |
|---|---|---|
| 168 to 171 | `PlaceBattery`, `BatteryPlaced`, `BatteryTarget`, `BatteryTargets` | 102 |
| 180 to 183 | `PlaceForceField`, `ForceFieldPlaced`, `RemoveForceField`, `ForceFieldRemoved` | 104 |
| 184 to 185 | `SetForceFieldAccess`, `ShipForceFieldPassword` | 104 |
| 186 | `ShipForceFieldHarmonic` | 105 |
| 190 to 191 | `BatteryFire`, `BatteryFired` | 104 |
| 192 to 194 | `SentryPolicy`, `SentryBattery`, `SentryPilot` | 106 |
| 195 to 196 | `RemoveSpawnedShip`, `RemoveSpawnedShipReply` | 107 |

In version 107, `RemoveSpawnedShip` (195) carries a request ID (`u64`), solar system ID (`i32`), and ship ID (`i64`). The simulation resolves the ship in that system and uses normal departure to notify observers without creating a wreck. `RemoveSpawnedShipReply` (196) echoes the same identity and carries a flag byte (1 removed, 0 no eligible ship) after any departure notifications.

## Amendments

- Version 112: `DroneScooped` (39) appends the drone's live condition after the session and drone IDs, using the same four fractions as `Condition`. The Host commits armor and hull damage with the bay move before acknowledging the scoop. Both processes must use the same version.

- Drone launch inventory: the Host emits one `OnItemChange` for each committed row change after the simulation launch, including the source stack when it shrinks. EveJS schedules an additional launch inventory refresh (`droneRuntime.js`, `scheduleDroneWindowInventorySettle`); the V24 drone window already reloads from the first change to or from the bay (`dronesWindow.py`, `OnItemChange`). Graphical client behavior has not been tested.

- Version 111: remote drain (kind 3 within an effect) adds a boolean byte after the signature resolution. It carries the fitted module's effective `nosOverride` (SDE attribute 1945), which skips the comparison of source and target capacitor charge without changing the transfer limits. The Host and simulation must be upgraded together.

- 2026-09-29, modules: the message `Activate` (19: `session u64`, an effect: module id, module type, effect id, the effect's name in the destiny stream, the length of a cycle in ms, the capacitor a cycle takes, the cycles asked for, the target, the ship's mass, top speed and signature with the effect and without it (each present or not by a flag), and the values the client is told at the start and at the end, as `(item, attribute, value)`), answered under command 17 by `Accepted` or `Refused` (`ALREADY_ACTIVE`, `NOT_ENOUGH_CAPACITOR`, `BAD_EFFECT`), and the command 16 (`Deactivate`, the module's id: `Accepted` or `Refused` `NOT_ACTIVE`). The ship's spec carries the capacitor (its capacity in GJ and its recharge time in seconds). What an effect does to the ship is the host's to work out (dogma); the sim runs the time (`modules.rs`): the cycles, the capacitor's charge and what the client is sent at each moment (the module's and the ship's values, `OnGodmaShipEffect` at every cycle and when it ends, the `OnSpecialFX` and the ship's numbers in the destiny stream to the pilot and to those who watch). A stop asked for takes effect at the end of the cycle. `docs/reference/compat/DEVIATIONS.md` #32 to #35 say what differs from the reference.

- 2026-10-01, player turrets: the flags byte of an effect in `Activate` has a third bit (4): a turret follows the two lists of changed values, as the NPC
  weapons of a `Spawn` carry it (the type of the weapon, the effect the client plays, the damage of a shot as em, thermal, kinetic and explosive, the range, the
  falloff, the tracking and the signature resolution, all `f64` but the first two). The host works the turret out from the module after dogma (`ModulePackages`) and
  the sim shoots at the start of each cycle, as it does for an NPC. The sim answers a weapon aimed at what is not in the scene with `TARGET_NOT_FOUND` (before
  `TARGET_NOT_LOCKED`), and a weapon stops at once when the lock on its target goes, however it goes (the pilot lets go, the target leaves or is destroyed, a
  warp): the update, the values, `OnGodmaShipEffect` off and then `OnTarget lost`, the order of the recording of the reference's gun. A turret's `OnSpecialFX` carries
  the cycles asked for at its start and nothing at its stop. `docs/reference/compat/DEVIATIONS.md` #33 and #56 say what differs from the reference.

- 2026-10-01, version 2: the turret block of an effect and of an NPC weapon ends with the charge byte and `ChargeSpent` (27) is a message, so a frame of version 1 is not understood by version 2 and the other way round. `Hello` and `HelloAck` carry 2; a host and a simulation that do not agree on it do not talk (the host refuses a `HelloAck` of another version, the simulation closes a `Hello` of another version).

- 2026-10-01, ammunition: the turret of an effect (and of an NPC weapon) ends with a charge: a byte, and when it is 1 the type of the charge `i32`, the flag of the
  slot it sits in `i32`, the rounds it holds `i64` and the rounds a cycle burns `i64` (a turret that takes no charge has the byte 0). The client knows a loaded charge
  by `(ship, flag, type)`, so the sim tells the rounds in the slot as attribute 805 of that key. The sim spends the rounds of a turret after each shot (the first
  shot's after the shot), tells the host with the message `ChargeSpent` (27: `session u64, module i64, rounds left i64`, which the host keeps as the quantity of the
  charge item and drops at 0), refuses a gun that has fewer rounds than a cycle burns (`NO_AMMO`, the host's `NoCharges`) and stops a gun that has none for the next
  cycle with `OnGodmaShipEffect` off and the user error `NoCharges`. `docs/reference/compat/DEVIATIONS.md` #57 says what the reference does that this does not.

- 2026-09-29, targeting: commands 10 to 15 (`AddTarget`, `CancelAddTarget`, `RemoveTargets`, `ClearTargets`, `GetTargets`, `GetTargeters`; ids as
  the `f64` arguments) and the messages `Targets` (17: `session u64, command u8, pending u8, count u32, ids i64…`) and `TargetRefused` (18: `session u64,
  command u8, reason text, target type i32, desired range f64, actual distance f64`), which answer them (the host awaits by `(session, command)`, one
  order of a pilot at a time). The ship's spec carries what a lock depends on: `maxTargetRange`, `scanResolution`, `signatureRadius` (three more
  `f64` after the shield recharge) and `maxLockedTargets` (an `i32`, the lower of the ship's and the pilot's). The sim owns the locks (`targeting.rs`):
  a lock is asked for and answered as going; the poll has it when its time is up; a lock that can no longer be had is dropped (either ship warps,
  the range, the ship is gone) and one that is held is told as `OnTarget lost`. `OnTarget` and the damage state (`OnDamageStateChange` in a
  `DoDestinyUpdate`) travel as `Notify`. The sim keeps its own copy of the undocking protection (thirty seconds from the undock, ended by an accepted
  movement or a lock that was asked for) to refuse a lock on a protected ship; the host still tells the client when it ends. A refusal that carries
  the number of locks a ship may hold (`TARGET_LOCK_LIMIT_REACHED`) puts it in the place of the range. `docs/reference/compat/DEVIATIONS.md` #29 to #31 say what
  differs from the reference.

- 2026-09-29, other ships: a scene holds several pilots and each is the audience of the others. A pilot that has bound the ballpark keeps the
  set of ships it has been told of (`Pilot::sees`), brought into line with `visibility::can_see` when a ship comes, goes or is in warp
  (`crowd.rs`). What happens to a ship is told to whoever has it in view (`tell_all`): an order, the stop of a docking, the drop-out and the rest
  of a warp; the heading at a warp order and the warp when it starts are told to the watchers only (`tell_split`); `Enter` and `Leave` answer with the
  notifications for the others, and a poll takes a docked or jumped ship from their view. The first `AddBalls2` of a bind and the `SetState` list
  the ships in view in the order they came into the scene, the numbers follow for each. No message of the link changed: a `Notify` names the
  session it is for. `docs/reference/compat/DEVIATIONS.md` #23 (ambient ships), #27 and #28 say what differs from the reference.

- 2026-09-29, health: a ship's spec carries what it can take (`shieldCapacity`, `armorHP`, `structureHP` in points and the twelve resonances, em, thermal,
  kinetic and explosive for the shield, the armor and the hull, all from dogma) and what it has taken as four fractions (`damage`, `armorDamage`,
  `shieldCharge` and the capacitor's `charge`), after the locks' numbers and before the modules. The damage state a client is given for a ship
  (`AddBalls2`, `SetState`, `OnDamageStateChange`) is the ship's own now and no longer the constant of a whole ship. `Docked` carries the four
  fractions the ship has at that moment (the host keeps them with the ship); a jump moves the ship's health with it, inside the sim. Two commands: `Heal`
  (18: full shield, armor, hull and capacitor; the pilot is told the attributes that changed, the capacitor and, when something changed, everyone
  who sees the ship its damage state, and the answer, `Accepted`, comes last so that what the host tells after it is told after) and `GetCondition`
  (19, answered with the new message `Condition`, kind 20). A ship comes out of its station full-shielded and full-capacitored whatever the host says it
  had (the host says it so: the reference does). Damage itself has no message: it will be done by the effects the sim runs (weapons, missiles, NPCs), and
  `Scene::damage` is what they will call. The shield's charge is told to its pilot every half second while it recharges, as the capacitor's is
  (`docs/reference/compat/DEVIATIONS.md` #37).

  **Deaths and NPCs (S5c-3d).** A ship whose hull is gone is destroyed by the scene (`crates/eve-space/src/death.rs`): whoever has it in view is told to
  play the explosion and let go of the ball in one stamp (`TerminalPlayDestructionEffect` with effect 3, `RemoveBalls`, as recorded in
  `oracle/fixtures/scenarios/death.json`), it stops being a pilot, and it leaves a wreck (`wreck.rs`: a ball of kind wreck with the reference's slim
  item, in the ballpark of whoever can see the place, gone after two hours) that the scene makes itself for an NPC and the host makes for a player. New
  messages: `Destroyed` (kind 21, sim to host: the session, the ship, the wreck the scene made (0 for none), where and how the ship was, the ship that
  did it), `Spawn` (22, host to sim: an NPC with its ship, place, tree, reactions, weapons and wreck, answered with `SpawnReply`, 23) and `Destroy`
  (24, host to sim: destroy this ship). Nothing of an NPC is told to the host (nobody is there to hear it) but its destruction: `Destroyed` carries the NPC's session and ship and the ship that dealt the
  last of its hull, and the host, which made the NPC and knows what it was worth, pays that pilot the bounty (S5c-3d-7). A player's death is told too, and the session
  is no longer in space until the host brings it back.

- 2026-09-29, stargate jumps: command 9 and the messages `Jumping` (15) and `Jumped` (16). The sim owns the crossing: a `Jump` checks the gate
  (in this system, leading where the client says, within 2.5 km of the ship's surface), stops the ship and sends the jump-out effect with the `Stop`
  in one update; four seconds later (or three after the effect's stamp, if that is later) the scene gives the ship up (`Scene::due_jumps`) and the
  sim puts it in the scene of the other system (made when it has none, `Scene::arrive`) at a point in the 45° cone in front of the gate it comes out
  of, at rest, and says `Jumped`. The host then does what is the host's: the ship's item and the character's place in PostgreSQL
  (`CharacterShips.JumpAsync`), the notifications and the session change, in the reference's order. `Leave` with `why` 2 is not needed for a jump
  (the sim moves the ship itself); a ship that cannot be put in the other system stays where it was and the sim says `Refused` with
  `DESTINATION_UNAVAILABLE`. The ship binds the ballpark of the new system as any ship does; one that came through a gate is sent the ship, the
  state and the numbers (no undock priming). The queue of a system (`OnJumpQueueUpdate`) is made of characters, so it is the host's.
  `docs/reference/compat/DEVIATIONS.md` #23 to #26 say what differs from the reference.

- 2026-09-29, warp: command 8 (warp to a body). A warp is answered to the caller (the host awaits `Accepted` or `Refused` with `TARGET_NOT_FOUND`,
  `WARP_DISTANCE_TOO_CLOSE` or `IN_WARP`), and the ship's motion in warp is the sim's own: it aligns, enters warp, drops out and comes to rest,
  and tells the client at the reference's moments (`WarpTo` at once; two `SetBallMassive` two seconds before the dropout; `SetBallPosition`,
  `SetBallVelocity`, `SetSpeedFraction`, `Stop` at rest). What the scene worked out while a call came in is handed on with the next call or poll.
  The host's `CommandAsync` replaces `DockAsync`: any command the caller waits for is answered by its own code.

- 2026-09-29, approach and orders: commands 5 to 7 (follow, orbit, align), `Accepted` after every accepted command and `Approaching`
  (kind 14) for a dock from beyond the range. A ship that follows or orbits is steered stepwise (a quarter of a second at most) by where
  its body is (`crates/eve-space/src/motion.rs`); `docs/reference/compat/DEVIATIONS.md` #20 says how that differs from the client's own law. The
  The original `approach.json` trace (reference commit `b637d2a`) recorded a ship waiting for another request after reaching range. That is
  historical evidence for that reference build, not the current V24.01 transition: the client calls `CmdDock` once from `RealDock`, and EveJS
  261028.1 records station approaches being accepted on arrival. The scene now keeps the pending station target, rechecks current simulation
  eligibility at arrival, and enters the existing four-second acceptance flow; the Host still makes its final movement and access decision.
  The separate structure-docking RPC is unchanged.

- 2026-09-29, while building the slice: `Enter` names the solar system and `EnterReply` answers it (the host must know
  whether an undock worked before it answers the client); `Accepted` answers a `Dock` (the call's answer is the time);
  the ship's spec carries the shield recharge (the damage state shows a fifth of it) and a 64-bit owner; the 1 Hz tick
  became "time comes with each call" plus a poll, because the reference itself sends the state as it is at the moment of
  the call. The undock place was ours at first and is now the reference's: the sim takes the first undock point of the
  station type's table that suits the ship (`crates/eve-space/data/undock_points.json`, from the client's `graphicLocations`;
  `docs/reference/compat/DEVIATIONS.md` #15).

- 2026-10-02, version 3, cans: a pilot who jettisons cargo makes a can (an item of the host's) that the scene puts in space. `PlaceContainer` (28: `session u64`, `container_id i64`,
  the can's kind as a wreck's (`1`, the type `i32`, the name, the graphic `i32`), the radius `f64`, the launcher `i64`, the credit as in `PlaceWreck`, and the distance
  `f64`) puts the can that far ahead of the pilot's ship (never nearer than fifty metres), at rest, and those who see it are told in the reference's order: the ball
  (`AddBalls2`; the slim item of a can has no turn, and no `lootRights` until something is in it) and the effect that plays the jettison (`OnSpecialFX`
  `effects.Jettison`, played on the can), in one stamp; the host is answered with `ContainerPlaced` (29: `session u64`, `container_id i64`, the place and the way it
  lies as two vectors of `f64`), or `Refused` under the command code 28. `ChangeWreck` (30: `session u64` of the pilot who changed it, `wreck_id i64`, `is_empty u8`) tells whoever has a wreck or a can in
  view its slim item again (`OnSlimItemChange`, now with the loot rights) and answers the pilot's host with `Accepted` under the command code 30 after that, or `Refused` and `RemoveWreck` (31: `wreck_id i64`, `effect i32`) takes it out of space, playing the
  destruction effect first when `effect` is not 0 (the can that is emptied: 3). The command 20 (`Command`, the wreck's id) asks how far a wreck or a can is, from the
  centre of the pilot's ship to the surface of the wreck (what the reference measures the range of a container by), and is answered with `Measured` (32:
  `session u64`, `command u8`, a flag and the distance `f64` when there is a wreck). `Hello` and `HelloAck` carry 3. `oracle/fixtures/simlink/messages.json` holds the
  frames; `docs/reference/compat/DEVIATIONS.md` says what differs from the reference.

- 2026-10-02, what lies in space: the simulation keeps nothing between runs, so the host keeps what the scene is given that is an item of its own (a can, the wreck of a destroyed ship, a pilot's corpse): where it lies,
  its group, whose it is and until when, in its own schema (`space.space_items`). When a ship comes into a scene (an undock, a jump) the host sends `PlaceWreck` for what lies in that
  system and the simulation does not have (it remembers what it was given since the link was made, and forgets all of it when the link is lost), with `is_empty` as what is in the item says, and ends
  what has run out of time with `RemoveWreck`. A wreck made by the simulation for an NPC has no item and is not kept.

- 2026-10-03, version 4, the rounds of a gun that runs: the simulation keeps the rounds of a turret that fires a charge while it runs, so when a pilot loads or unloads the gun in space the host asks the simulation first.
  `AdjustCharge` (33: `request_id u64`, `session_id u64`, `module_id i64`, the kind of charge `i32`, an op `u8`: 0 add with the capacity `i64` and what the hold has `i64`, 1 remove with the quantity `i64`, 0 for all, and an unused `i64`)
  is answered with `ChargeAdjusted` (34: `request_id u64`, `running u8`, the rounds before `i64` and after `i64`): for a gun that does not exercised `running` is 0 and nothing was changed (the host has its rounds). Adding takes the gun up
  to the capacity and no more than the hold has, and only of the kind it fires; removing takes out what is asked, and a gun left with fewer rounds than a cycle spends stops at the end of its cycle with `NoCharges` and no shot.
  The answer follows every `ChargeSpent` the simulation told before it on the link, so the host orders what it does about the inventory with the counts (`ChargeSpentQueue.EnqueueWork`). `Hello` and `HelloAck` carry 4.
  `oracle/fixtures/simlink/messages.json` holds the frames; `docs/reference/compat/DEVIATIONS.md` #57 says what differs from the reference.
- 2026-10-04, version 5, the wreck of an NPC: `NpcIdentity` (the block of a spawn) ends with one more byte, `host_wreck` (0 or 1). A scene makes the wreck of an NPC that is destroyed as it did, with a transient id and nothing in it, unless the NPC asks for the host to make it: then
  the scene tells the explosion and takes the ship away, makes no wreck, and `Destroyed` carries wreck id 0 and the kind of wreck the ship leaves (what it does for a player's ship), so the host makes the item with what its loot table gave and puts it in space with `PlaceWreck`.
  A frame of version 4 is not understood by version 5 and the other way round (`Hello`, `HelloAck` carry 5). A ship (or a wreck or can that lies in the scene) can now be the target of `FollowBall`, `Orbit` and `AlignTo`.
  `oracle/fixtures/simlink/messages.json` holds the frames; `docs/reference/compat/DEVIATIONS.md` #106 says what differs from the reference.
  No frame changed for the loot window: a can's slim item (`OnSlimItemChange` after `ChangeWreck`) keeps `lootRights` once something has been in the can, also when it is emptied again (`loot.json`; `docs/reference/compat/DEVIATIONS.md` #107).
- 2026-10-05, version 6, an arrival at a belt: the simulation tells the host that a player's warp ended at an asteroid belt — `Arrived` (35: `session_id u64`, `belt_id i64`, the belt's position as three `f64`) — the belt the ship warped to, else the nearest within 250 km (plus the belt's radius) of where it stopped. The host decides whether anything lives there (belt rats, `docs/reference/compat/DEVIATIONS.md` #108) and places a group around the belt with `Spawn` and no anchor ship. `Hello` and `HelloAck` carry 6; `oracle/fixtures/simlink/messages.json` holds the frame. A rat's sensor now reaches 50 km at least (what it attacks at when that is more).
- 2026-10-06, version 7, what an effect does to the ship: `Effect` carries an optional `action` (flag bit 8 of the effect's flags byte, after the turret): `Repair` (tag 0: `layer u8` 0 shield / 1 armor / 2 structure, `when u8` 0 at the start of a cycle / 1 at its end, `amount f64`). The simulation applies it to the ship's health once for each cycle (`Health::repair`, never above the layer's maximum) and tells the pilot what it tells for damage; the host builds it from dogma (`docs/reference/compat/DEVIATIONS.md` #109). `Hello` and `HelloAck` carry 7; `oracle/fixtures/simlink/messages.json` holds an armor repairer and a shield booster.
- 2026-10-07, version 8, effects projected at a ship: `Action` tag 1 (`Remote`): `when u8` (0 at the start of a cycle, 1 at its end), `optimal f64`, `falloff f64`, the name the target's HUD gives the effect (`jam`, a text: `remoteArmorRepair`, `ewEnergyNeut`), then a kind `u8` and its numbers: 0 a repair of the target's layer (`layer u8`, `amount f64`), 1 a capacitor transfer (`amount f64`), 2 a neutralizer and 3 a nosferatu (`amount f64`, `signature_resolution f64`). An `Activate` of such an effect the simulation finds too far off is refused with `TargetRefused` under command 17 (reason `TARGET_OUT_OF_RANGE`, the farthest the effect reaches and how far the target is). `Hello` and `HelloAck` carry 8; `oracle/fixtures/simlink/messages.json` holds one of each kind (`docs/reference/compat/DEVIATIONS.md` #112).
- 2026-10-07, version 9, effects that last as long as the module runs: `Remote` kinds 4 to 7 after the kinds of version 8: 4 a web (`percent f64`, of the top speed, negative), 5 a target painter (`percent f64`, of the signature radius), 6 a sensor dampener (`range_percent f64`, `resolution_percent f64`, of the targeting range and the scan resolution) and 7 a warp scrambler or disruptor (`strength f64`, `blocks_mwd u8`). The simulation records each landing on the target and lets it lapse a cycle and a tick after the last, so there is no message to end one. `Hello` and `HelloAck` carry 9 (`docs/reference/compat/DEVIATIONS.md` #113).
- 2026-10-08, version 10, ECM: `Remote` kind 8 (`gravimetric f64`, `ladar f64`, `magnetometric f64`, `radar f64`: the jammer's strength for each kind of sensor), and a ship's spec ends with its sensors: `gravimetric`, `ladar`, `magnetometric`, `radar` strengths and `ecm_resistance` (five `f64`, after the modules). A jam is rolled by the simulation at the start of each cycle of the module and holds the target for a cycle and a tick; a jammed ship's locks are broken with the reason `target` and `TargetRefused` of command 17 says `TARGET_JAMMED` for a new one. `Hello` and `HelloAck` carry 10 (`docs/reference/compat/DEVIATIONS.md` #114).
- 2026-10-08, version 11, tracking disruptors: `Remote` kind 9 (`range_percent f64`, `falloff_percent f64`, `tracking_percent f64`: percentages of the optimal range, the falloff and the tracking speed of the turrets the target fires, negative for a disruptor). `Hello` and `HelloAck` carry 11 (`docs/reference/compat/DEVIATIONS.md` #115).
- 2026-10-09, version 12, smartbombs: `Action` tag 2 (`Smartbomb`): `range f64`, `damage` four `f64` (em, thermal, kinetic, explosive), `hurts_pilots u8`. The effect has no target (`target_id` 0); `Activate` of one the safety forbids with another pilot in its field is refused with `SafetyActivated`. `Hello` and `HelloAck` carry 12 (`docs/reference/compat/DEVIATIONS.md` #116).
- 2026-10-02, version 13, missiles: a turret ends with the missile it flies, a flag byte and, when set, `charge_type i32`, `group i32`, `name` (text), `radius`, `mass`, `agility`, `hit_points`, `max_velocity`, `flight_time_ms`, `explosion_radius`, `explosion_velocity`, `damage_reduction_factor`, `damage_reduction_sensitivity` (ten `f64`, in that order). A turret with a missile is a launcher: `Activate` of one whose target is further off than the missile flies (`max_velocity × flight_time`) is refused with `TargetRefused` (`TARGET_OUT_OF_RANGE`, the missile's range and the distance), and each cycle makes a missile entity in the scene (`docs/reference/compat/DEVIATIONS.md` #117). `Hello` and `HelloAck` carry 13.
- 2026-10-02, version 14, guidance disruptors: `Remote` kind 10 (`velocity_percent f64`, `delay_percent f64`, `aoe_velocity_percent f64`, `aoe_cloud_percent f64`: percentages of the speed, flight time, explosion velocity and explosion radius of the missiles the target launches, negative but for the radius). It lasts as long as the module runs, like kinds 4 to 7 and 9, and each missile the target launches while it lasts is made with the numbers left to it (`docs/reference/compat/DEVIATIONS.md` #118). `Hello` and `HelloAck` carry 14.
- 2026-10-02, version 16, drones fight where the reference has them fight: `LaunchDrone` carries `attack_range f64` after `orbit_distance` (the drone type's `entityAttackRange` (247), at least the weapon's optimal range): a drone is told it is fighting, and fires, inside it, and chases what runs out past it and the falloff (a drone that circles at its full speed cannot hold the 700 m it is told to, so the range of its weapon alone left it circling out of reach).
- 2026-10-02, version 15, drones: kinds 36 to 40. `LaunchDrone` (host to sim: `request_id u64`, `session_id u64` of the pilot whose ship controls the drone, the drone's ship as in `Spawn`, its weapon as in an NPC's identity, `graphic_id i32`, `orbit_distance f64`, `cruise_fraction f64`) is answered with `SpawnReply` (the session the drone is known by; a drone is a pilot of the scene under an NPC session, tied to its controller). `DroneCommand` (`session_id u64`, `command u8`: 1 engage, 2 return home, 3 return to the bay, 4 abandon; `target_id i64`; `u32` count and the drones' item ids) is answered with `DroneResults` (`session_id`, `command`, and for each drone its item id and the reason it did not take the order, empty when it did). `DroneScooped` (`session_id`, `drone_id`: a drone that was told to return to the bay came within 2,500 m of its ship and was taken in) and `DroneReleased` (`session_id`, `drone_id`, the position: the drone is out of the scene because it was abandoned or its controller left) tell the host what to do with the drone's item. A drone that is destroyed is told with `Destroyed` like any ship. `Hello` and `HelloAck` carry 15.
- 2026-10-26, version 82: `ServiceNotify` (125: `session_id u64`, `service` text, `method` text, `args` bytes containing a marshalled tuple) calls a method on a client-side service. The Host sends it as a Macho notification addressed to `ANY(service)` with the call tuple `(1, method, args)` and the session notification sequence. `target.FailLockTarget(targetID)` uses this path when the simulation cancels a pending lock because of range, warp, target loss, explicit clear or jammer changes; the client already clears the UI for an explicit `CancelAddTarget`, so that RPC does not echo the service notice. `Hello` and `HelloAck` carry 82; `oracle/fixtures/simlink/messages.json` holds the frame.
- 2026-11-16, version 100: `WarpExited` (165: `session_id u64`) tells the Host that the ship reached the simulated warp drop and may take new movement orders during its physical coast. The Host clears its `IsWarping` state on this internal message; it is not forwarded to the client. The scene accepts steering and a new warp during coasting, preserving the ship's integrated position and velocity. `Hello` and `HelloAck` carry 100, and the shared fixture covers the frame.
- 2026-11-17, version 101: `GetDeploymentBalls` (166: request ID and public scene key) returns client-visible live balls plus celestial warp-in points for deployment placement; `GetDeploymentBallsReply` (167) returns up to 8,192 `(item ID, type ID, position, radius, warp-in flag)` rows or a scene error. The query settles resident ships before reading their positions. Both sides reject private scenes and malformed/non-finite rows.
- Version 111 appends three warp attributes to each ship record after the optional stance: the effective `warpCapacitorNeed` (`f64`, GJ per kg per AU) and the passive dogma values for `warpBubbleImmune` (`u8`, 0 or 1) and `warpScrambleStatus` (`f64`). The simulation owns capacitor charge and applies the active nullifier and stabilizer actions separately. The shared SimLink fixtures cover both zero and nonzero values.
- Version 112 appends a boolean byte to `GetVisibleShips` (197). False reads the client ballpark as before. True reads pilot ships on the observer's current grid in the same scene for fleet broadcasts, without applying cloak or transient warp visibility. The reply is unchanged.
- 2026-11-18, version 102: POS batteries. `PlaceBattery` (168: `battery_id i64`, `solar_system_id i32`, `type_id i32`, `group_id i32`, text `display_name`,
  `holder_session u64` (0 for none), three `f64` position, `radius f64`, `scan_resolution f64`, `max_target_range f64`, `max_locked_targets i32`, `online u8`)
  places a battery in its system's scene, or updates it; it is answered by `BatteryPlaced` (169: `battery_id i64`, text `reason`, empty when the battery is in the scene).
  Going offline releases its locks and a change of holder releases them to the old holder, each told as `OnTargetOBO`. `BatteryTarget` (170: `request_id u64`,
  `battery_id i64`, `solar_system_id i32`, `order u8` 1 lock / 2 remove / 3 clear / 4 cancel, `target i64`) is answered by `BatteryTargets` (171: `request_id u64`,
  `battery_id i64`, text `reason` (empty when accepted), `pending u8`, `count u32`, `target i64`s). The battery has its own `Targeting` in the scene (`targeting/battery.rs`),
  independent of any pilot ship; its locks use the ship's refusals where they apply (selectability, untargetable groups, warp, range, the lock limit) and
  `lock_duration_ms` of the battery's scan resolution. The holder alone is told `OnTargetOBO` with `[what, battery, target or null, reason or null]` (`add`, `lost`, `clear`).
  `Hello` and `HelloAck` carry 102. The shared fixture frames were pending when this version was added; `messages.json` holds kinds 168 to 171 now (see the table above). Battery OBO through the Host (`AddTargetOBO` / `RemoveTargetOBO` in
  `Eve.Services.Dogma`) was the next slice at that version (done later on 2026-11-18; see `docs/project/pos-force-field-and-modules.md`).
- 2026-11-18, version 104: POS force field ball. `PlaceForceField` (180: `field_id i64`, `tower_id i64`, `solar_system_id i32`, `type_id i32`, `group_id i32`, `display_name` text, position as three `f64`, `radius f64`) puts an online control tower's force field in its system's scene as a deployable ball whose harmonic is the tower. `ForceFieldPlaced` (181: `field_id i64`, reason text) answers it: the same field, place and radius again changes nothing, a new id replaces the tower's field, and a radius that is not positive, or an id held by another tower's field, is refused. `RemoveForceField` (182: `tower_id i64`, `solar_system_id i32`) takes the field out and `ForceFieldRemoved` (183: `tower_id i64`, reason text) answers; a tower with no field in the scene is refused `FORCE_FIELD_NOT_IN_SPACE`. `Hello` and `HelloAck` carry 104. `tools/dev/gen-simlink-fixtures.py` has kinds 180 to 183 and version 104, but `oracle/fixtures/simlink/messages.json` was not regenerated in this change (history: it holds kinds 180 to 185 now, see the table above). The Host does not send these kinds yet, and admission, the boundary and the harmonic come in later slices (`docs/project/pos-force-field-and-modules.md`). Kinds 184 `SetForceFieldAccess` (`tower_id i64`, `solar_system_id i32`, corporation and alliance ids as `i32`, a flag byte each for the corporation and the alliance) and 185 `ShipForceFieldPassword` (`session_id u64`, `tower_id i64`, `solar_system_id i32`, a flag byte for a matching password) are added within version 104 and have no answer. A ship is admitted by its corporation, its alliance or a matching password and is stopped at the boundary otherwise (EVE.js `starbaseForceFieldBoundary.js`). The field's ball carries its tower as its harmonic and its slim item carries `forcefieldStartTime`; a stopped ship is told its correction (`SetSpeedFraction`, `Stop`, `SetBallPosition`, `SetBallVelocity`) and a changed harmonic as `SetBallHarmonic`, all in EVE.js's order and shape.
- 2026-11-18, version 104: battery fire. `BatteryFire` (190) starts or stops a battery's fire at a locked target and `BatteryFired` (191) answers it. The Host sends it for `Activate` and `Deactivate` on a battery's item id, and a start needs the battery online, a holder and a locked target.
- 2026-11-19, version 105: ship harmonic report. `ShipForceFieldHarmonic` (186: `session_id u64`, `ship_id i64`, `harmonic i64`) is the simulation's report of a pilot's ship harmonic: the tower of the admitted field the ship is inside, or -1 for none. It has no answer, and the simulation is the only source of the harmonic.
- 2026-11-19, version 106: sentry policy. `SentryPolicy` (192: `tower_id i64`, `solar_system_id i32`, an `online` flag byte, optional `standing` and `securityStatus` each as a flag byte then an `f64`, `war` and `highSecurity` flag bytes, `owner_corporation_id i64`, `owner_alliance_id i64`) sets a tower's stored policy. `SentryBattery` (193: `battery_id i64`, `solar_system_id i32`, `tower_id i64`) binds a battery to it, a tower id of 0 unbinds it. `SentryPilot` (194: `tower_id i64`, `solar_system_id i32`, `ship_id i64`, `corporation_id i64`, `alliance_id i64`, an optional `securityStatus`, `standing f64`, an `at_war` flag byte) carries what the Host knows of a pilot's ship toward the policy, and a ship id of 0 forgets the tower's pilots. None of the three has an answer. `Hello` and `HelloAck` carry 106.
- 2026-11-02, version 90: `Hello` and `HelloAck` carry 90. `ReadTournamentMetricsV2` (154) uses the existing metrics read identity; reply 155 retains the version 89 sample fields and adds an optional fighter member count immediately after each companion kind: a presence byte (0 absent, 1 present), followed when present by an `i32` in the range 0–64. Absent means unknown; present zero is a known empty squadron. Drones must leave the count absent. The count and companion identity come from the same scene sample. Kinds 148–153 retain their version 89 payload layouts; the version 89 golden fixtures remain historical vectors, while version 90 has independent positive and invalid vectors. The version handshake still requires matching host and simulator versions.
  Validation: a fresh version 90 simulator build, workspace all-target clippy with warnings denied, and formatting check passed. Rust v89 and v90 golden tests passed; a native scene test verified the sampled count through fighter damage and the known-zero death transition.
- 2026-11-02, version 89: tournament metrics register/read/release use kinds 148–153. The identity echoes request, public scene, match, generation, start and sorted roster; sample fields preserve unknown values. The frame payload limit is 1 MiB excluding the four-byte length prefix. Version 88 peers must be upgraded with the simulator; cutoff kinds 142–147 retain their layouts.
- 2026-11-01, version 87: `EnterPublicParticipant` (138) carries request ID, canonical D-form operation ID and a length-delimited complete `Enter` frame. Only a single nested `Enter` for a public scene using anchor or explicit-space entry is valid; nested 138, malformed lengths and trailing bytes are rejected. Reply 139 carries request ID and success or error. The simulator remembers the complete entry fingerprint in-process, checks resident session, ship and scene on replay, and orders its reply before scene notifications. Its receipt does not survive simulator restart. `Hello` and `HelloAck` carry 87.
- 2026-11-01, version 86: `QueryTournamentWreck` (132) and reply (133) carry request ID, public scene and item ID; the reply status is absent, present or error. `RemoveTournamentWreck` (134) adds the expected owner, launcher, type, center and radius; the simulator validates that live wreck before removal and reply 135 says absent, removed or error. `MovePublicParticipant` (136) carries request ID, operation ID text, session and ship IDs, source and destination public scene keys, an anchor flag, and (when not anchored) position and direction vectors. Reply 137 is a correlated success or error. The operation ID is a 36-character ASCII hexadecimal GUID in D form, case-insensitive for validation; receipts compare the exact supplied text, while the Host normalizes its IDs to lowercase D form. The zero GUID remains valid. Alternate GUID formats and whitespace are rejected. Receipts live only in the simulator process; they are not durable across restart. `Hello` and `HelloAck` carry 86, and the shared golden corpus covers these frames.
- 2026-11-01, version 85, public scene body lookup: `GetSceneBody` (126) carries `request_id u64`, public `scene` key and `item_id i64`; `GetSceneBodyReply` (127) echoes these and a status byte. Success carries `type_id`, `group_id`, `category_id` (i32), position (three f64) and empty error text; failure carries non-empty error text. The simulation resolves only loaded public scene bodies and explicitly reports an unloaded scene or missing body. Private scenes are refused. `Hello` and `HelloAck` carry 85. `EnsureTournamentBeacon` (128) supplies request ID, public scene, item and SDE-derived identity, name, position and radius; reply 129 reports success or an explicit error. Repeating an identical placement is idempotent; a conflicting identity is refused. `RemoveTournamentBeacon` (130) and reply 131 remove only this dedicated body kind, with an absent body treated as already removed. Radius must be positive and representable as a nonzero finite f32 because the Destiny rigid-ball wire carries f32; it is separate from the match arena boundary radius. The host must authorize and persist these operations before issuing them.
- 2026-10-30, version 84, wreck loot state: `ChangeWreck` (30) now carries two tri-state bytes after the wreck ID: `is_empty` and `abandoned` (0 false, 1 true, 2 unchanged). The host can persist released rights and tell the simulation to publish the abandoned bit in the slim item's `lootRights`; `None` keeps existing inventory-change messages unchanged. `Hello` and `HelloAck` carry 84; `oracle/fixtures/simlink/messages.json` holds both unchanged-field and abandonment frames.
