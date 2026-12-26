# .NET audit fixes (2026-12-26)

Verified findings of the 2026-12-26 audit of `dotnet/src` and what changed. Graphical-client checks remain open for all of them.

## Goods in custody and places that go away

- An item in the custody of an order, contract, trade or raffle can no longer be consumed, split, assembled or deleted by a request that only checks its owner (`Eve.Inventory/ItemCustody.cs`).
- A destroyed or unanchored structure closes its market orders, raffles and industry jobs first, then hands over what they held (`Eve.Host/Persistence/Structures/GoneStructureGoods.cs`). Goods left behind at structures that were already gone are handed over at start-up.
- A blueprint lock refuses the moves a pilot asks for, not the end of the place it lies in: destruction, asset safety and an unpaid office move it (`PgItemStore.RelocateAsync`). It keeps its lock and the corporation's list follows it; dropped as loot it is unlocked.
- Unanchoring gives visitors' goods to asset safety, or to a container in space where that is unavailable.
- Asset safety takes no goods while their owner is docked in the structure.
- Character deletion ends the pilot's orders and raffles before it removes the inventory.

## Sweeps that one failure stopped

Market expiry, raffle expiry, ESS payouts, corporation votes and rent bills handle each entry in a savepoint or transaction of its own, log a failure and go on. A sale without its goods is closed, a raffle without its prize refunds its tickets, an ESS payment without a payee stays in the bank and is retried.

## Trades, contracts and industry

- A direct trade stores what each pilot accepted; goods that changed since clear the acceptance (`Eve.Trade/Migrations/003_accepted_contents.sql`).
- Courier contracts take container contents into escrow with the package. Item exchanges hand over packaged stacks first and loaded assembled items last. The active ship cannot be offered.
- Jobs follow the client's run and duration limits without integer overflow, and an assembled item is never a material.

## Sessions, links and space

- Receipt keys of the New Eden Store, corporation shares, dividends, wars and recruitment, and alliance wars carry the session ID, because the client numbers its calls from the start again in every session.
- A burst of one-way simulation messages waits in a bounded backlog instead of cutting the link, and an unexpected failure in the read loop reconnects.
- ESS reserve links end when the pilot leaves the grid, docks or logs off (`0003_reserve_link_ship.sql`).
- `ResetLastCloneJumpTime` requires a staff or programmer role.
- Ship destruction reads the contents under row locks in the transaction that moves them.
- Customs offices accept goods only from a ship's hold and refuse exports over their capacity. A command center is consumed from the ship at the planet.
- An emptied container is removed only when it is still empty under its lock.

## Not repaired by these changes

Contents that were already lost with a destroyed courier package, courier contents already left in the issuer's name, goods already consumed out of custody, and industry jobs already installed with an overflowed duration stay as they are.
