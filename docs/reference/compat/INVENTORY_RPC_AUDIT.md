# V24 inventory RPC audit

The client calls were collected from eve-logic by matching remote service and moniker factories, inventory getters, assigned receivers, and forwarded bound calls. The comparison uses the registered Host services and their method declarations. Local wrapper methods such as `ListCargo`, `ListHardwareModules`, `SetSessionCheck`, and `OnItemChange` are not remote calls.

| Service and window | Registration checked |
| --- | --- |
| `invbroker` and bound objects · Inventory, Assets, Fitting | Inventory descriptors and bindings, reads and lists, item moves, stacking, splitting, labels, corporation delivery, fitting, Planetary Interaction import/export, and breaking courier packages. Added `TrashItems`, `AssembleCargoContainer`, and `ListFighterBay`. |
| `ship` · Ship hangar, Fitting, in-flight ship controls | Assembly, fitting and configuration, board and leave, undock, drop and jettison, launch and scoop, self-destruct, safe logoff, ejection, and ship fitting info and dirt. The full ship service is registered when the space provider is present. |
| `repairSvc` · Repair Shop | `GetRepairQuotes`, `RepairItemsInStation`, `RepairItemsInStructure`. |
| `repackagingSvc`, `reprocessingSvc` · Inventory Repackage and Reprocessing | `RepackageItems`, `GetQuotes`, `Reprocess`. The separate in-flight refinery call is listed below. |
| `industryManager`, `industryMonitor`, `blueprintManager`, `facilityManager` · Industry Jobs, Blueprints, Facilities | Job lookup, listing, counts, installation, completion and cancellation. Monitor connect and disconnect, blueprint data and limits, and facility lookup, modifiers, taxes and inventory locations are registered. |

## Unregistered calls

| Service | Methods | Client window or entry point |
| --- | --- | --- |
| `invbroker` | `DepositPlexToVault`, `WithdrawPlexFromVault` | PLEX Vault, inventory menu, and multi-sell. See `plexVault.py` and `sellMulti.py`. |
| Bound inventory | `ALSCConfigGet`, `ALSCConfigSet`, `ALSCLockItems`, `ALSCUnlockItems`, `ALSCLogGet`, `HasExistingPasswordSet`, `SetPassword`, `EnterPassword`, `RetrievePassword` | Secure and audit-log container configuration, lock/unlock actions, password prompts, and Audit Log window. See `menuFunctions.py`, `invItemFunctions.py`, `invCache.py` and `AuditLogSecureContainerLogViewer.py`. |
| Bound inventory | `GetPriceForItems` | Asset Safety Recovery Confirmation, where `invCache.py` requests the tax on selected items in a wrap. |
| Bound inventory | `Reprocess` | In-flight refinery/context menu, where `menusvc.py` calls the refinery inventory object. |
| Bound inventory | `ClearCharges` | Developer charge menu and slash commands. See `menu_charge.py` and `svc_slash.py`. |

## Trash wire behavior

`invItemFunctions.TrashInvItems` passes the selected item IDs and the station or immediate inventory ID. It consumes a list of FSD message keys. `dialog_handler.py` requires each key to be a string and the trash loop supplies no parameters. The server returns a `CannotTrashItem` key for each ordinary refusal and uses the existing typed `ItemLocked` RPC error when the dialog needs the item type. The batch leaves every row in place on refusal.

The local EveJS reference in `invBroker/trash.js` confirms the argument shape, `None` on success, and the local corporation Director and Take requirements. This implementation scopes destruction to the current docked location and refuses an item with contents. It deletes the item rows in PostgreSQL and publishes the junk-location change after commit. Repeating a deletion of rows that are already gone emits no inventory change.

PostgreSQL regressions were added for deletion and assembly. PostgreSQL, restart, and graphical-client verification are pending.
