# Economy correctness review

**16 findings survived static review.** The most serious involve inaccessible PLEX, stranded auction escrow, incorrect insurance payouts and duplicate charges.

No files changed. No builds, tests, servers or clients were run.

## Entry points reviewed

| Area | Entry points |
|---|---|
| Wallet | `GetEntryTypes`, `GetTransactions`, `GetWalletDivisionsInfo`, `GetCashBalance`, `GiveCash`, `GiveCashFromCorpAccount`, `GetDefaultContactCost`, `SetContactCost` |
| PLEX | `DepositPlexToVault`, `WithdrawPlexFromVault`, balance and transaction gateway requests, store purchases, character creation and deletion |
| Market | `PlaceBuyOrder`, `PlaceMultiSellOrder`, `BuyMultipleItems`, `PlacePlexSellOrder`, `ModifyCharOrder`, `ModifyPlexCharOrder`, `CancelCharOrder`, order history, transaction and escrow reads, expiry, reconciliation, structure removal and character deletion |
| Contracts | `CreateContract`, `AcceptContract`, `CompleteContract`, `DeleteContract`, `DeleteMultipleContracts`, `PlaceBid`, `FinishAuction`, `SplitStack`, `GM_ExpireContract`, package opening, expiry and escrow reads |
| Bounties | `AddToBounty`, bounty and hunter queries, player killmail claims, NPC kill recording, scheduled payments, dynamic bounty updates and ESS settlement |
| Insurance | `GetInsurancePrice`, `GetInsurancePrices`, `GetContracts`, `GetContractForShip`, `InsureShip`, `UnInsureShip`, ownership invalidation and scheduled loss settlement |
| Loyalty points | Both balance queries, `ExchangeConcordLP`, both transfer methods, `GetAvailableOffersFromCorp`, both purchase methods, mission, incursion and faction warfare awards |
| Bills | `CharPayBill`, `PayCorporationBill`, both corporation bill queries, automatic payment settings, alliance bill queries and payments, office rent, maintenance and war renewal |
| Other financial paths | Direct trade, dividends, member grants, reprocessing, industry installation, planetary taxes, gate tolls and administrative balance commands |

File locations below are relative to `dotnet/src/`.

## Findings

### 1. Character deletion makes account-owned PLEX inaccessible

**Severity — loses goods or money**

`Eve.Characters/Characters.cs:117,432` · `Eve.Host/Composition/CharacterDeletionPurge.cs:61,85` · `Eve.Host/Hosting/HostComposition.cs:447`

- Deposit PLEX through character A. Delete A while character B remains on the account. Read the vault through B.
- Deletion preserves A's PLEX balance, but every account-owner lookup excludes deleted characters. The vault loses access to that balance without a corresponding withdrawal.
- **Repair:** Include historical account owners when resolving vault backing balances, independently of selectable characters.
- **Test:** Deposit 100 PLEX, delete A, restart, then withdraw all 100 through B. Verify the vault history reconciles.

### 2. Concurrent auction rejection can permanently strand both the bid and goods

**Severity — loses goods or money**

`Eve.Host/Persistence/Contracts/PersistenceContractWriteModel.cs:573–617,864` · `ContractExpiryJobs.cs:133,303,333`

- Open a corporation-assigned auction with no bids. A manager opens the rejection confirmation. Another member places a bid. The manager confirms rejection.
- Rejection locks the contract but never checks for an active bid. Status becomes `6`. Expiry ignores rejected contracts, auction claims exclude status `6`, and deletion refuses outstanding bids after expiry.
- The client hides rejection when a bid exists in `contractsDetailsWnd.py:210`, but an already-open confirmation can race the bid.
- **Repair:** Check active bids under the contract lock before committing rejection. Recover existing rejected auctions with live escrow.
- **Test:** Serialize both possible orders of rejection and bidding, advance beyond expiry, and verify that every asset remains recoverable.

### 3. A ship transferred through a contract can pay insurance to its former owner

**Severity — loses goods or money**

`Eve.Host/Hosting/HostComposition.cs:152,208` · `Composition/CharacterComposition.cs:279` · `Persistence/Insurance/PersistenceInsuranceWriteModel.cs:357–385`

- Insure an assembled ship, transfer it through an item-exchange contract, and destroy it under its new owner.
- Contracts use a separate `PgItemStore` without the insurance invalidator. Destruction deletes the ship before settlement. The settlement consequently has no live ownership row to compare and can credit the old policy owner.
- **Repair:** Wire ownership invalidation into the contract inventory path and validate the beneficiary against the persisted loss ownership.
- **Test:** Transfer an insured hull, restart, destroy it, and assert the former owner receives nothing while the new owner receives the applicable reimbursement.

### 4. Corporate market orders can deliver goods to a deleted character

**Severity — loses goods or money**

`Eve.Market/MarketTrading.cs:447–451,490,791–819,1043–1048`

- A trader places a resting corporate buy order. Delete the trader. Another player fills the order.
- Deletion closes orders by wallet owner, preserving corporate orders. Delivery uses the original acting character. Neither matching nor inventory transfer checks whether that character is still available.
- **Repair:** Resolve outstanding corporate orders whose delivery character is being deleted, including their escrow, within deletion processing.
- **Test:** Delete a corporate trader with a funded resting bid, restart and attempt a fill. Verify the corporation retains its money or receives accessible goods.

### 5. Replaying an LP store purchase charges and delivers twice

**Severity — doubles goods or money**

`Eve.Services.Wallet/LpStoreMgrService.cs:72–105` · `LpStorePurchases.cs:151–159,251–276`

- Submit the same purchase with the same session and call ID twice, with sufficient resources for both.
- Each invocation generates a fresh purchase UUID. The per-character semaphore serializes both purchases. The database primary key only protects the generated UUID.
- **Repair:** Persist the RPC identity and purchase terms alongside the existing purchase receipt. Return the committed result on matching replay.
- **Test:** Dispatch identical requests concurrently and after reconstructing the service. Assert one reward, one purchase row and one set of deductions.

### 6. Contract creation can charge the same request twice

**Severity — doubles goods or money**

`Eve.Services.Core/GameRpcServices.cs:261–292` · `Eve.Host/Persistence/Contracts/PersistenceContractWriteModel.cs:68–91,208–233`

- Submit an item-exchange request offering ISK for requested goods, with two available contract slots. Replay the identical RPC.
- The issuer lock protects the outstanding count. Each invocation creates a new contract ID, which also becomes a new wallet operation key.
- **Repair:** Store a creation receipt keyed by the original request identity and validated terms.
- **Test:** Replay a funded request-only exchange and verify one contract, one reward reservation and one fee charge.

### 7. Insurance replacement can debit the same premium twice

**Severity — doubles goods or money**

`Eve.Services.Core/InsuranceService.cs:494–525` · `Eve.Host/Persistence/Insurance/PersistenceInsuranceWriteModel.cs:174–206`

- Confirm replacement of an existing policy using `voidOld=True`. Replay that same request.
- Replacement bypasses the existing-policy guard. Each execution allocates another contract ID and therefore another premium operation key.
- **Repair:** Preserve the original RPC identity in the purchase command and persist its result atomically.
- **Test:** Replay one replacement twice and verify a single premium debit and replacement policy.

### 8. Delayed killmail processing can consume the wrong bounty pool

**Severity — loses goods or money**

`Eve.Host/Persistence/Killmails/PersistenceShipKillmailRecorder.cs:97–108` · `Eve.Services.Crimewatch/PlayerBountyKills.cs:77–93` · `Eve.Crimewatch/PlayerBountyStore.cs:170–195`

- Commit a ship loss. Delay killmail processing. Change the victim's corporation or place a new bounty before processing resumes.
- The claim reads current affiliations and current pool balances. The event already contains the original affiliations. The payout receipt prevents repeated settlement but cannot correct the first selection.
- **Repair:** Establish the bounty entitlement at loss time using the captured affiliations and eligible funds.
- **Test:** Change membership and add a bounty between loss and event consumption. Verify later funds and unrelated corporation pools remain untouched.

### 9. Completed auctions can retain reward escrow indefinitely

**Severity — loses goods or money**

`Eve.Host/Persistence/Contracts/PersistenceContractWriteModel.cs:99,210` · `ContractExpiryJobs.cs:106–110,204–258`

- Create a supported auction carrying positive reward escrow, place a bid and complete both claims.
- Creation reserves the reward. Settlement handles proceeds, sales tax and deposit but never reads or clears `reward_escrow`. The completed contract cannot be deleted afterward.
- `ContractReadModelTests.cs:1525–1548` already constructs such an auction and verifies deletion refunds it. Completion coverage uses zero reward.
- **Repair:** Reconcile outstanding reward escrow during terminal auction settlement, including existing completed records.
- **Test:** Complete the existing positive-reward fixture in both claim orders and verify zero remaining escrow.

### 10. Corporate market spending omits wallet-division Take authority

**Severity — wrong rights**

`Eve.Corporations/CorporationStore.cs:795–809` · `Eve.Market/MarketTrading.cs:332,661–663,729–734`

- Retain Trader permission while removing Take permission for the selected division. Place a corporate order or increase its reserved value.
- `MarketAuthorityAsync` checks Trader and the division number. The selected account survives role changes. Wallet settlement receives an already-resolved account.
- EveJS `marketProxyService.js:1879–1905` checks both permissions.
- **Repair:** Apply `CorporationRoles.CanTakeWalletDivision` when authorizing corporate expenditure.
- **Test:** Exercise placement and repricing with Trader alone, then with Take restored. Verify balances and escrow.

### 11. Corporate contract acceptance and bidding omit division authorization

**Severity — wrong rights**

`Eve.Services.Core/GameRpcServices.cs:393–404,433–447`

- A contract manager retains a selected wallet division after losing its Take permission. Accept a priced exchange, accept a collateralized courier contract or bid for the corporation.
- These paths validate the manager role and division range. Creation already performs the additional Take check at lines 229–232.
- **Repair:** Reuse the existing division authorization for each corporate debit.
- **Test:** Extend `ContractCorporateWalletDivisionHostTests` across all three operations, asserting unchanged inventory and balances without Take.

### 12. Local corporate contracts bypass hangar Take permission

**Severity — wrong rights**

`Eve.Host/Persistence/Contracts/PersistenceContractWriteModel.cs:141–152` · `Eve.Corporations/CorporationOffice.cs:16–19`

- Give a manager Query access but no Take access to a division. Create a contract while docked using goods from that division.
- Normal office inventory uses the station ID as its location. The conditional skips the Take check precisely for that storage layout. Remote creation and legacy office locations have additional checks.
- **Repair:** Validate Take for every offered corporate hangar item regardless of storage location.
- **Test:** Repeat the same creation against station, office and office-folder roots with Query-only permissions.

### 13. Ordinary members can forfeit corporate courier collateral

**Severity — wrong rights**

`Eve.Host/Persistence/Contracts/PersistenceContractWriteModel.cs:653–658,716–721`

- Accept a courier contract for a corporation. A member without Contract Manager authority submits the failure action before the deadline.
- Corporate membership alone makes `actorIsAcceptor` true. Failure transfers the collateral to the issuer.
- `contractsDetailsWnd.py:93–129` permits ordinary members to deliver corporate packages but reserves failure for authorized participants.
- **Repair:** Require the existing manager authority for corporate failure while preserving ordinary delivery.
- **Test:** Exercise both actions as an ordinary member and manager, checking custody and collateral.

### 14. Corporation bills bypass financial permissions

**Severity — wrong rights**

`Eve.Services.Corporations/BillMgrService.cs:74–82,98–105,118–151,172–203`

- An ordinary member reads payable and receivable bills. An accountant without division Take permission pays a bill or saves automatic payment settings against that division.
- Bill reads check membership. Payment and configuration check Accountant but omit the selected division's Take permission. The automatic worker subsequently uses the stored division.
- EveJS `billMgrService.js:253–255,267–298` checks these permissions. Alliance payments already enforce division Take in `CorporationStore.Alliance.cs:1945`.
- **Repair:** Apply the existing read-role and division authorization checks before returning bills or committing settings and payments.
- **Test:** Cover ordinary members, junior accountants, accountants without Take and authorized accountants.

### 15. ESS reserve rounding can block every subsequent payout

**Severity — wrong behaviour**

`Eve.Services.Space/Ess/PgEssStore.cs:507–535,559–569` · `EssMigrations/0001_ess.sql:13`

- Leave 1.01 ISK in the reserve with two linked pilots and a pulse large enough to empty it.
- Each share rounds to 0.51 ISK. The resulting reserve is −0.01 ISK. PostgreSQL rejects it, rolling back the entire tick. The unchanged pulse is retried repeatedly.
- Existing `PgEssStoreTests.cs:496` exercises evenly divisible payments.
- **Repair:** Divide integer cents and distribute the remainder deterministically.
- **Test:** Split 101 cents among two and three pilots. Verify exactly 101 cents credited, zero reserve and progression to the next pulse.

### 16. LP transfer replay can report failure after successful payment

**Severity — wrong behaviour**

`Eve.Wallet/Loyalty/LoyaltyPointStore.cs:127–148,244–257`

- Transfer 75 LP from a balance of 100. Replay the same transfer reference.
- The second invocation calculates a negative prospective balance and throws before consulting the journal's uniqueness constraint. The original payment remains committed.
- Existing replay tests use transfers small enough to remain affordable twice.
- **Repair:** Resolve the existing reference under the balance lock before checking affordability.
- **Test:** Replay both a 75% and a full-balance transfer. Assert one debit, one credit and the original successful outcome.

## Coverage and verification

**No surviving fault in the reviewed paths:** ordinary ISK transfer conservation, opposing direct-trade settlement, personal market escrow consumption and cancellation, auction outbid refunds, ordinary courier completion, repeated insurance loss settlement, NPC bounty tax settlement, CONCORD LP exchange, character bill payment and alliance bill renewal.

**Incomplete coverage:** exhaustive secondary wallet consumers, every industry and planetary tax recipient, every administrative operation, historical migration combinations, and complete per-commit history. History inspection was limited to Git change statistics and repository handoff records. The supplied client references also contain V24.02 build headers, so exact V24.01 equivalence remains unverified.

**Checks performed:** codebase-memory and Serena source inspection, selected database constraints, existing regression-test source, client and EveJS references, `git diff --check HEAD` and `git diff --stat HEAD`. Both Git checks were clean. No codebase-memory fallback was needed.

All findings are static. Runtime reproduction and database verification remain unperformed as requested.
## Note of the lead on this report
Findings 5, 6 and 7 assume that one RPC is delivered twice. The transport is TCP and the client gives every click a new call: check whether anything in the host or the gateway really delivers a call again. If nothing does, mark them "not true" and add no receipts. Start with 1, 2, 3, 4, 9, 15, then the wallet division checks 10 to 14 (use the refusals that the client knows for them), then 8 and 16.
