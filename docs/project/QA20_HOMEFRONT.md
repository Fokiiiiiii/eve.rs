# QA20 Homefront, tractor unit and undock investigation

## Homefront

The identifiers below come from the installed client's `dungeons`, `dungeonObjectives`, `objectiveChains`, `objectiveTypes` and `nodeGraphs` resources. The readable client code is from the supplied V24.02 decompilation. The corresponding Host layouts are in `Eve.Dungeons/Data/catalog/v1/dungeons-events.json`. The report did not capture dungeon notifications or prior client blackboard state. Occupied Industry, Convoy and Block the Broadcast are identified by their localized dungeon names. The Metaliminal row covers all four variants because the report did not identify its exact dungeon.

Every listed Homefront layout has one gate from its lobby and one objective room. The client puts the integer `room_id` from `OnEnteringDungeonRoom` into `dungeon_room_id`. The family graph sets the integer `lobby_room_id` from the dungeon definition. The common graph 669 checks those values at graph startup and after warp events, with a 0.1-second event group wait. A non-lobby room starts the in-dungeon objectives. The `lobby` objective (type 10, task 15) also observes the existing dungeon's `on_room_changed` and completes after warp. Its optional integer `gate_id` targets the authored object, separate from the runtime ball ID passed to `keeper.ActivateAccelerationGate`. The common gate step has no dependency on a target, timer or progress counter.

| QA site | Dungeon / objectives / chain / graph | Lobby → objective room | Entry object / gate object | First condition and value needed | Values sent by the Host once the operation starts | QA reached |
| --- | --- | --- | --- | --- | --- | --- |
| Block the Broadcast | 10367 / 3 / 40 / 648 | 29396 → 29344 | 1175513 / 1178464 | `dungeon_room_id != 29396`, with landed value 29344 | `Invulnerable` or `Vulnerable`, `timer`, `destroy_target` list, `node_a/b/c_target` maps and `node_a/b/c_timer` | Objective, timer and target |
| Stabilize Rift | 10714 / 23 / 72 / 828 | 29753 → 29754 | 1196013 / 1196019 | `dungeon_room_id != 29753`, with landed value 29754 | `Default`, `timer`, `current_a…e` floats, `target_a…e` maps, `max_charge=100`, `min_charge=0`, `charge_requirement=20`, display flag true | Objective, timer and target |
| Occupied Industry | 10381 / 7 / 42 / 657 | 29402 → 29356 | 1176411 / 1178470 | `dungeon_room_id != 29402`, with landed value 29356 | `Default` initially, `timer`, `destroy_target` list, `charge_target` map, `charge` float, `capacitor_need=30000`, `siege_timer=None` until siege | Gate remained |
| Convoy | 10373 / 2 / 38 / 641 | 29390 → 29350 | 1175891 / 1178457 | `dungeon_room_id != 29390`, with landed value 29350 | `Default`, `timer`, `protect_target` list | Gate remained on entry |
| Abyssal Artifact Recovery | 10346 / 8 / 43 / 658 | 29405 → 29317 | 1174334 / 1178473 | `dungeon_room_id != 29405`, with landed value 29317. The first running phase expects `dungeon_state="Default"` and `initial_timer`. | `Default`, `initial_timer`, integer `wave_number=0` and `wave_number_max=9`. `Wave` later supplies `wave_timer`, the target map and depletion totals. | Gate remained. Asteroids unobserved. |
| Salvage Research | 10713 / 22 / 71 / 827 | 29752 → 29751 | 1195967 / 1195992 | `dungeon_room_id != 29752`, with landed value 29751 | `Default`, `timer`, `salvaged_current=0`, `salvaged_goal=30`, `target` type map, `node_a_target` map | Gate remained. Wreck salvage returned loot. |
| Traffic Stop | 10705 / 21 / 70 / 826 | 29742 → 29743 | 1195733 / 1195748 | `dungeon_room_id != 29742`, with landed value 29743 | `Default`, `timer`, `friendly_fire_current=0`, `friendly_fire_max=3`, `escaped_current=0`, `escaped_max=5` | Gate remained |
| Metaliminal Meteoroid | 10312, 10387, 10388, 10389 / 4 / 41 / 651 | 29393 → 29280; 29395 → 29361; 29401 → 29362; 29406 → 29363 | 1173989 / 1178461; 1177157 / 1178465; 1177330 / 1178469; 1177409 / 1178474 | `dungeon_room_id` differs from the variant's lobby ID and equals its landed ID | `Default`, `timer`, `asteroid_target`, `ore_quantity_current`, `current_value=0`, `goal_value` from the selected ore quantity | Gate remained |
| Mining Fleet | No dungeon by this English name in the inspected client dungeon catalogue | — | — | No matched chain or condition | No Homefront payload keyed by that name | Absent from the QA Agency list |

The ninth implemented family is Raid. Its chain is 44, graph 661. The dungeon IDs are 10347, 10377, 10378 and 10379. The lobby IDs 29407–29410 lead to 29318 and 29352–29354, respectively. On entry the Host supplies a `timer`, `container_target`, `items_delivered=0` and `required_items=4`. QA20 did not report a Raid entry.

The Host sends room, instance and dungeon IDs as integer values. The room position is a three-float tuple. Before the operation starts, the lobby has an empty value map. Running states are strings, completion is a boolean, targets are dictionaries with integer `item_id` and `type_id` where a specific target exists, and timers are dictionaries of 64-bit FILETIME integers. Counter goals and counts use integers on the wire, including where the chain declares a numeric `floatType` parameter. These fields feed the running objective, after the lobby condition.

`DungeonRoomLayout.Build` places the lobby at the site origin and the second room about 1,000 km away. The landing point is 15 km from the second room's anchor. The director tests distance to the room anchor against a 250 km radius for every one of these variants. Those distances distinguish the rooms. The old gate path could seed the lobby before the first position sample but announced the destination through the director's five-second scheduler. The answered `SimAccepted` for an acceleration gate also bypassed the warp-tracking notification, letting scheduled sampling see an in-flight ship. With the lobby still current at the client's warp event, graph 669 evaluated the lobby branch. The two successful panels show that the running payload is usable. Their exact ordering and the failed pilots' prior room state were not captured.

The Host now tracks the accepted gate warp and announces the destination on `SimWarpExited`, before the normal dropout updates are forwarded. It seeds the lobby for a pilot who has no current room for the instance. A rejected or disrupted transit does not announce the destination. The recurring tick still starts the operation and publishes its actual targets and values. The regression checks the room transition before the next tick, with the running values arriving subsequently.

Client paths include `eve/client/script/parklife/dungeonTracking.py`, `objectives/client/objective_task/dungeon.py`, `evedungeons/client/data.py`, and node graph 669.

## Abyssal Artifact Recovery rocks

The preparation phase is 90 seconds after the operation starts. There are 12 Admixti Mutanite rocks per wave, type 77524, group 4568 (Mutanite), category 25 (Asteroid) in the 3396210 SDE. Their authored offsets are within 29.3 km of the anchor. The Host commits the items and poses at wave start, then queues `SimPlaceAsteroid`. The trigger is wave start, after the first pilot has arrived. The reference also has a 90-second preparation. The wave keeps its durable asteroids on a return visit while it is active.

Rust sends the asteroid as a ball and an `AddBalls2` slim item with the same type, group and category. A later bind includes visible rocks in `SetState`. A stationary pilot and the asteroid must share the 7,864,320 m public grid cell. Newly generated operation origins give the landing and rocks at least the required margin from a cell edge. An existing instance's origin is durable. The QA report did not record the pilot's grid cell, the time spent in the room, the slim items received or the Mutanite group setting in the selected Overview tab.

An empty Rust scene can be evicted while the Host still remembers its placed IDs. On system entry the Host now replays durable Mutanite placements, with Rust deduplicating repeated IDs in an existing scene. The regression checks that the same rock ID, position, quantity, group and category are submitted again on re-entry. A client retest must stay through the preparation timer and use an Overview tab that includes Mutanite, then check the next `AddBalls2` or `SetState` if the rocks are still missing.

## Mobile Tractor Unit

The cargo component opens `GetInventoryFromId(unitID, 0)`. Its `SpaceComponentInventory` lists `flagCargo=5`. The previous automatic move persisted `flag=0` and sent that flag in notifications. `InvBrokerService.List` filtered out the rows. The owner and location were valid and the capacity permits the moves. `invCache.List` caches even an empty result by flag, so closing and reopening the window may reuse the same inventory. Its `OnItemChange` handler processes the old and new locations and flags for cached inventories.

The automatic move stores flag 5, and a bound MTU projects existing flag-0 rows as cargo. The owner sessions in the system receive one post-commit `OnItemChange` per stack with the destination flag and location. The reference also uses the cargo flag. The test opens the inventory before tractor collection, checks a legacy row and checks each newly collected row and notification.

Client paths include `spacecomponents/client/components/cargobay.py`, `eve/client/script/ui/shared/inventory/invControllers.py` and `eve/client/script/environment/invCache.py`.

## Approach immediately after undock

`ShipApproach` calls `michelle.GetRemotePark().CmdFollowBall`. `GetRemotePark` can return `None` before the primary view creates its park and starts the asynchronous `InitializeRemoteBallpark` task. The reported exception occurs before an Approach packet is sent. The undock publishes the space session change in the RPC, and the initial `SetState` is sent during the subsequent `beyonce.MachoBindObject` before the bind response. `BeginLocationChange` is used when finishing docking. It does not hold the bind after a successful undock.

There is no fixed Host delay from the undock response to the bind request. That interval depends on client task and view scheduling and the RPCs, including the formations lookup. The old bind also waited for a per-system natural-belt lock, database reads, initial creation or replenishment and simulation writes before sending `SimBind`. Kill-mark lookup and simulation response remain variable. The Host now prepares the natural belts during successful undock before announcing the space session, and skips that preparation on the first bind when it succeeded. The bind retains its preparation path for other entries and for retry. This moves work earlier in the undock. A client may still issue Approach before starting the bind. The reference has no synchronous natural-belt setup in the bind path. QA20 did not capture timestamps for undock response, bind request or initial state, so it does not give a latency measurement in milliseconds.

Client paths include `eve/client/script/remote/michelle.py` and `eve/client/script/ui/services/menuSvcExtras/movementFunctions.py`.

## Retest fitting at a mobile depot

1. Put an unfitted module compatible with the ship and an empty slot in the active ship's cargo. Anchor your Mobile Depot and stay within 3,000 m of its surface until it is operational.
2. Right-click the depot and choose **Use Fitting Service**. In the active ship's fitting window, ensure fitting simulation is off.
3. Drag the actual module from **Ship Cargo** onto a compatible empty slot in the fitting window. For example, use an empty high slot for a module that fits one. Confirm the module appears in the slot and leaves cargo.

The depot menu opens `OpenFitting`. A real module dropped onto a slot goes through the slot controller's `OnDropData`, `FitModule` and `clientDogmaLocation.TryFit`. The active ship's bound inventory receives `invbroker.Add(moduleItemID, sourceLocationID, qty=1, flag=slotFlag)`. When dragging from Ship Cargo, `sourceLocationID` is the active ship ID. High slots start at 27. Use the slot explicitly to exercise this RPC.
