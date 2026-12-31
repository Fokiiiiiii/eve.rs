# V24 inventory RPC audit

The client calls were collected from eve-logic by matching remote service and moniker factories, inventory getters, assigned receivers, and forwarded bound calls. The comparison uses the registered Host services and their method declarations. Local wrapper methods such as `ListCargo`, `ListHardwareModules`, `SetSessionCheck`, and `OnItemChange` are not remote calls.

| Service and window | Registration checked |
| --- | --- |
| `invbroker` and bound objects · Inventory, Assets, Fitting | Inventory descriptors and bindings, reads and lists, item moves, stacking, splitting, labels, corporation delivery, fitting, Planetary Interaction import/export, and breaking courier packages. Added `TrashItems`, `AssembleCargoContainer`, and `ListFighterBay`. |
| `ship` · Ship hangar, Fitting, in-flight ship controls | Assembly, fitting and configuration, board and leave, undock, drop and jettison, launch and scoop, self-destruct, safe logoff, ejection, and ship fitting info and dirt. The full ship service is registered when the space provider is present. |
| `repairSvc` · Repair Shop | `GetRepairQuotes`, `RepairItemsInStation`, `RepairItemsInStructure`. |
| `repackagingSvc`, `reprocessingSvc` · Inventory Repackage and Reprocessing | `RepackageItems`, `GetQuotes`, `Reprocess`. The separate in-flight refinery call is listed below. |
| `industryManager`, `industryMonitor`, `blueprintManager`, `facilityManager` · Industry Jobs, Blueprints, Facilities | Job lookup, listing, counts, installation, completion and cancellation. Monitor connect and disconnect, blueprint data and limits, and facility lookup, modifiers, taxes and inventory locations are registered. |

## Calls checked against eve-logic

The inspected client files identify themselves as V24.02. Station and structure reprocessing already use `reprocessingSvc`. The separate flight context menu only tests for `groupReprocessingArray` (311), a starbase array, in `menucheckers/itemCheckers.py::OfferReprocess`. It has no ship path and no bound RPC was added for it.

| Service | Methods | Client entry point and implementation |
| --- | --- | --- |
| `invbroker` | `DepositPlexToVault`, `WithdrawPlexFromVault` | `plexVault.py`, `invControllers.py` and `sellMulti.py` pass an invoice and listen for a reference-specific result. Inventory and account wallet updates, the ledger entry and the successful request receipt share a transaction. Withdrawal targets the personal hangar, the active ship's cargo hold or the current direct trade. |
| Bound inventory | `ALSCConfigGet`, `ALSCConfigSet`, `ALSCLockItems`, `ALSCUnlockItems`, `ALSCLogGet`, `HasExistingPasswordSet`, `SetPassword`, `EnterPassword`, `RetrievePassword` | `menuFunctions.py`, `invItemFunctions.py`, `invCache.py` and `AuditLogSecureContainerLogViewer.py` define the prompts, item flags and log fields. General password authorization is tied to the character session and the stored password revision. PostgreSQL guards inventory mutations independently of the service that initiated them. See [DEVIATIONS.md](DEVIATIONS.md) for retrieval. |
| Bound inventory | `GetPriceForItems` | `invCache.py::AcceptPossibleRemovalTax` asks the wrap for the selected items. The bound quote for a stored wrap uses the same market price and rounding code as recovery and counts each selected subtree once. The existing delivery still releases the full wrap directly. Delivered-wrap drag-out and its confirmation window remain unverified and require a wrapped delivery and selected-item recovery flow. |
| Bound inventory | `ClearCharges` | `menu_charge.py` and `svc_slash.py` pass the fitted slot flag. `insider.py` gates the Charges menu on `ROLE_GML`. The RPC uses the authenticated account role, acts on the active ship and clears the fitted bank through the ammunition and Dogma paths. |

A PLEX transport retry reuses the receipt for the same account, session and Macho call ID. The client does not send an operation identifier that survives reconnects. Additional withdrawal destinations supported by client inventory controllers require their own destination integration.

The Host dispatch regressions cover secure container access and locks, concurrent PLEX replays, `ROLE_GML`, and a wrap quote compared with the recovery charge. PostgreSQL and graphical-client verification are pending. Coverage of every secondary route and runtime verification of the recorded audit actions are also pending.

## Trash wire behavior

`invItemFunctions.TrashInvItems` passes the selected item IDs and the station or immediate inventory ID. It consumes a list of FSD message keys. `dialog_handler.py` requires each key to be a string and the trash loop supplies no parameters. The server returns a `CannotTrashItem` key for each ordinary refusal and uses the existing typed `ItemLocked` RPC error when the dialog needs the item type. The batch leaves every row in place on refusal.

The local EveJS reference in `invBroker/trash.js` confirms the argument shape, `None` on success, and the local corporation Director and Take requirements. Personal assets can be trashed at a verified station or structure while the pilot is elsewhere. The office check still requires the current dock, and destruction still refuses an item with contents. It deletes the item rows in PostgreSQL and publishes the junk-location change after commit. Repeating a deletion of rows that are already gone emits no inventory change.

PostgreSQL regressions were added for deletion and assembly. PostgreSQL, restart, and graphical-client verification are pending.
