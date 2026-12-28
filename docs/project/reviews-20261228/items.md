# Inventory correctness review

**12 findings survived static review**, including two paths that can make goods disappear. Reviewed worktree revision `a54b463f`. No files changed.

## Entry points identified

| Area | Entry points |
|---|---|
| Inventory | `GetInventory`, `GetInventoryFromId`, `List`, `ListByFlags`, `GetContainerContents`, `GetCapacity`, `Add`, `MultiAdd`, `SplitStack`, `MultiMerge`, `StackAll` |
| Containers | `AssembleCargoContainer`, `TrashItems`, `BreakPlasticWrap`, `ALSCLockItems`, `ALSCUnlockItems`, `ALSCConfigSet` |
| Ships | `AssembleShip`, `Jettison`, `Drop`, `LaunchFromShip`, `LaunchFromContainer`, `LaunchShipOrContainerFromWreckOrContainer`, `Scoop`, `ScoopToFleetHangar`, `ScoopToInfrastructureHold`, `ScoopToMobileDepotHold`, `ScoopToSMA`, `BoardStoredShip` |
| Loot | `Add`, `MultiAdd`, `CmdAbandonLoot`, container expiry and restoration |
| Direct trade | `InitiateTrade`, `Add`, `MultiAdd`, `OfferMoney`, `MakeOffer`, `Abort`, disconnect cleanup, `RecoverOpenAsync` |
| Repackaging | `repackagingSvc.RepackageItems` |
| Asset safety | `MovePersonalAssetsToSafety`, `MoveCorpAssetsToSafety`, `MoveSafetyWrapToStructure`, `GetPriceForItems`, recovery through `Add` and `MultiAdd`, automatic delivery |
| Deliveries | `DeliverToCorpMember`, `DeliverToCorpHangar`, `structureDeliveries.Deliver`, `structureCargoDelivery.DropOffItems`, `JettisonStructureFuel` |
| Related transfers | `contractProxy.SplitStack`, `DepositPlexToVault`, `WithdrawPlexFromVault`, `ImportExportWithPlanet`, drone launch and scoop |

File references below are relative to `dotnet/src/` unless otherwise indicated.

## Findings

### 1. Expiry can delete an already scooped container and everything inside

**Severity — loses goods**

`Eve.Services.Space/SpaceContainers.cs:1058,1073,1263`  
`Eve.Ships/CharacterShips.Containers.cs:158–167`  
`Eve.Ships/CharacterShips.SpaceScoop.cs:127–157`

- **Sequence:** A pilot scoops a loaded ordinary container near expiry. The sweep reads its due record before the scoop commits. The scoop moves the container into cargo and removes its space record. The sweep subsequently obtains the inventory lock and recursively deletes the container.
- **Why:** `DueAsync` returns a snapshot. `RemoveContainerAsync` checks existence but never rechecks the current location or expiry. The restore path has the same problem. Secure-container expiry already performs a stronger check.
- **Repair:** Lock and reread the inventory and space records together, verify that the object remains in the expected system and is still expired, then delete both in one transaction.
- **Test:** Pause a scoop immediately before commit, start expiry, complete the scoop, then resume expiry. Assert that the container and its children survive in cargo.

### 2. Cancelling a trade can return goods to a deleted container

**Severity — loses goods**

`Eve.Trade/TradeAuthority.cs:256,549–564,591`  
`Eve.Ships/CharacterShips.Trash.cs:45–63`  
`Eve.Inventory/Items.cs:351–365`

- **Sequence:** Stage the last item from a hangar container into a trade. Trash the now-empty container. Cancel the trade or restart the host.
- **Why:** The trade remembers the original container ID. Trash checks current contents, while cancellation restores the recorded ID without confirming that the container still exists. The database has no foreign key on `items.location_id`. The resulting item has no reachable inventory root.
- **Repair:** Validate the original destination under lock during cancellation. Restore to the original owner's docked hangar when the original container no longer exists.
- **Test:** Extend `TradeAuthorityTests.cs:406` with deletion of the original container before both `AbortAsync` and `RecoverOpenAsync`. Assert that the item remains discoverable in the hangar.

### 3. Delivering a loaded ship leaves its contents behind under the previous owner

**Severity — wrong behaviour, stranded goods**

`Eve.Host/Persistence/Structures/StructureDeliveryBackend.cs:122–130,272–281`  
`Eve.Services.Inventory/InvBrokerService.cs:605–608`  
`Eve.Ships/ShipSnapshot.cs:160`

- **Sequence:** Deliver an assembled ship containing cargo and fitted modules to another character. The recipient retrieves the ship and opens its inventory.
- **Why:** Delivery changes ownership only on the hull. Inventory listing and ship loading select children belonging to the new owner. Repackaging also rejects the mixed-owner contents at `CharacterShips.cs:866–868`.
- **Repair:** Lock the complete item tree and transfer its eligible descendants in the same transaction, following the existing trade settlement approach.
- **Test:** Extend `StructureDeliveryBackendTests.cs:27` with a fitted ship containing cargo and a loaded container. Verify ownership, inventory visibility, fitting state and subsequent repackaging.

The same root-only transfer also appears in `CharacterShips.ScoopToSma.cs:46` and `CharacterShips.FleetHangar.cs:34–36`. Those paths need equivalent loaded-item coverage.

### 4. A ship launched from a maintenance bay cannot be scooped back through the real Rust simulation

**Severity — wrong behaviour**

`Eve.Services.Space/SpaceSessions.InventoryShips.cs:30–54`  
`Eve.Services.Space/SpaceSessions.ScoopToSma.cs:61–68`  
`crates/eve-space/src/sim/spawn.rs:697,1426`  
`crates/eve-space/src/scene/docking.rs:7–9`

- **Sequence:** Launch an assembled ship from a maintenance bay, approach it and select Scoop to Ship Maintenance Bay.
- **Why:** Launch registers the hull through `spawn_npc`. Scoop requests `RemoveUnpilotedShip`, which exclusively looks in `scene.unpiloted`. The launch path does not populate that collection. Existing scoop tests use a pilot-ejected ship.
- **Repair:** Use the removal operation corresponding to the actual placement mechanism. Remove the persisted launch record and placement cache entry upon successful recovery.
- **Test:** Exercise launch → scoop → relaunch → restart against the real Rust simulation. Assert one authoritative hull throughout.

The client action is confirmed by `celestialCheckers.py:1310–1318` and `menusvc.py:3331–3334`.

### 5. Cross-inventory merging skips the normal capacity calculation

**Severity — wrong behaviour**

`Eve.Services.Inventory/InvBrokerService.cs:1718–1735`  
`Eve.Inventory/Items.cs:739–772`

- **Sequence:** Drag a stack onto an existing matching stack in a nearly full ship hold.
- **Why:** `MultiMerge` calls the database merge operation directly. It never calculates the available volume. The normal move path performs this calculation at `CharacterShips.cs:552–555`.
- **Repair:** Apply the existing capacity calculation to incoming merge volume, accounting for the complete batch before mutation.
- **Test:** Verify full, partially available and exactly fitting holds, including multiple source stacks targeting the same hold.

The client explicitly handles capacity failures and offers a smaller quantity in `invControllers.py:327–374`.

### 6. Manual stack merging does nothing in space

**Severity — wrong behaviour**

`Eve.Services.Inventory/InvBrokerService.cs:1687–1696`  
`Eve.Services/ClientSession.cs:238–239`

- **Sequence:** Undock with two matching stacks in cargo and drag one onto the other.
- **Why:** `MultiMerge` requires a docked location before examining the destination. The client permits this operation aboard the active ship in space.
- **Repair:** Resolve the bound active ship independently of the docked-location requirement.
- **Test:** Repeat `InventoryServiceTests.cs:1215` after undocking and verify the persisted quantities.

Client evidence is `ui/shared/item.py:1072–1087`.

### 7. Corporation office Stack All and manual merging use the wrong inventory context

**Severity — wrong behaviour**

`Eve.Services.Inventory/InvBrokerService.cs:764–768,1690–1696,1783–1816`  
`Eve.Services.Inventory/InvBrokerService.CorporationOffice.cs:52–62`

- **Sequence:** Open a corporation division through its office ID. Select Stack All or drag matching stacks together.
- **Why:** Office listing represents station, office and folder rows through the office ID. `StackAll` selects the corporation owner only for `Kind.Hangar`. `MultiMerge` has no `Kind.CorporationOffice` destination.
- **Repair:** Resolve the current office and division through the existing office helpers for both operations, preserving the displayed office ID in resulting changes.
- **Test:** Bind with `GetInventoryFromId(officeID)` and exercise stacks stored under all three supported location representations.

`InventoryStackAllHostWireTests.cs:79` currently binds the station hangar. The client uses the office binding in `invControllers.py:856–864`.

### 8. Direct trade rejects ordinary corporation-office inventory rows

**Severity — wrong behaviour**

`Eve.Trade/TradeAuthority.cs:335–347`  
`Eve.Services.Station/TradeMgrService.cs:171–175,187–194`

- **Sequence:** Open a corporation division and drag an eligible item from that window into direct trade.
- **Why:** The client forwards the displayed office ID. Trade validation requires the source location to equal the station ID before consulting the corporation-office provider.
- **Repair:** Resolve the displayed office ID through the current office record before validating the stored inventory location.
- **Test:** Extend `MarketTradeHostWireTests.cs:1237` using the location returned by the actual office `List` response. Exercise both staging methods and cancellation.

### 9. Bulk drag-and-drop into an ordinary space container silently fails

**Severity — wrong behaviour**

`Eve.Services.Inventory/InvBrokerService.cs:2123–2163`  
`Eve.Services.Space/SpaceContainers.cs:569–582`

- **Sequence:** Open a nearby cargo container and drag two ordinary cargo stacks into it together.
- **Why:** Single-item `Add` supports this direction. The bulk handler accepts selected special containers and shared ships, then returns `None` for an ordinary container. The client `invCache.py:1060–1067` treats the completed call as successful.
- **Repair:** Route ordinary container deposits through a batch implementation using the existing container capacity and movement rules.
- **Test:** Extend `SpaceContainerTests.cs:515` with two stacks and verify both successful and insufficient-capacity outcomes.

### 10. Shift-drag cannot split a stack inside a docked container

**Severity — wrong behaviour**

`Eve.Ships/CharacterShips.Containers.cs:333,372–381`  
`Eve.Services.Inventory/InvBrokerService.cs:1994–2015`

- **Sequence:** Open a personal container, Shift-drag a ten-unit stack within the same container and choose three.
- **Why:** The client sends `Add` with identical source and destination locations. The container authority rejects identical locations before reaching its split logic.
- **Repair:** Allow a genuine partial split within the same compartment, preserving its owner, flag and total occupied volume.
- **Test:** Verify two stacks of seven and three units in the same container.

Client evidence is `container.py:928–945` and `invControllers.py:197–203,301–317`.

### 11. Structure delivery ignores eligible corporation-office items

**Severity — wrong behaviour**

`Eve.Host/Persistence/Structures/StructureDeliveryBackend.cs:124–130`

- **Sequence:** At a structure with a corporation office, select an eligible division item and use Deliver To.
- **Why:** The client offers this action for accessible corporation-office inventory. The backend selects only character-owned personal-hangar rows, silently skipping the selection.
- **Repair:** Resolve corporation-office sources through the existing office and inventory authority before committing the delivery.
- **Test:** Exercise the client-shaped request using a structure-office item, then verify the recipient inventory and delivery inbox.

The client contract is `itemCheckers.py:305–324` and `invItemFunctions.py:132–146`.

### 12. Personal structure deliveries cannot be trashed directly

**Severity — wrong behaviour**

`Eve.Ships/CharacterShips.Trash.cs:93`  
`Eve.Inventory/Items.cs:26`  
`Eve.Host/Persistence/Structures/StructureDeliveryBackend.cs:33`

- **Sequence:** Receive an ordinary item in structure deliveries and select Trash It.
- **Why:** Personal deliveries use flag `173`. The trash path checks `ItemFlags.Deliveries`, currently `184`, which the client identifies as corporation project deliveries.
- **Repair:** Distinguish personal deliveries from corporation project deliveries and use the correct flag in the personal trash path.
- **Test:** Deliver a normal stack through the registered structure service, then trash it directly from the recipient's deliveries inventory.

Client evidence is `inventorycommon/const.py:207,218` and `itemCheckers.py:890–896,1028–1029`.

## Coverage and verification

**No additional correctness fault established in the reviewed paths**

- Ordinary docked moves, station `SplitStack`, contract stack splitting and same-hold `StackAll`.
- Trade manifest validation, atomic item/ISK settlement and cancellation with an intact original location.
- Ship assembly, damaged-item repackaging checks, rig confirmation and normal cargo offloading.
- Ordinary Loot All capacity checks, wreck-container ownership transfer and secure-container expiry.
- Asset safety wrapping, timed delivery, recovery fees, partial recovery and receipt persistence.
- Personal cargo deposit, corporation-member stack delivery and structure fuel jettison.

**Incomplete coverage**

- Full fitting and drone lifecycle, customs taxation, PLEX replay, planetary transfers and contract settlement.
- All secure-container configuration combinations and specialized structure storage paths.
- Access-control bypass and deliberate duplication-exploit investigation.
- File history was limited to historical Git diff statistics and repository handoff records.

**Execution:** Both codebase-memory and Serena worked. The index reported changed metadata, so findings were checked against the worktree source. `git diff --check HEAD` passed and Git status was clean. No builds, tests, database operations, server launches or client launches were performed.