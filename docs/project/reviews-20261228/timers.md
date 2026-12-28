# Correctness review

**13 faults survived static review.** The highest-impact cases involve paid work losing its completion job, ore appearing after refinery removal, and training continuing beyond an account’s entitlement.

No files changed. No builds, tests, database operations, servers or clients were run. `git diff --check` passed and the tracked worktree remained clean. I used both codebase-memory and Serena, checked historical diffs and consulted the local client and reference sources.

All file paths below are relative to `dotnet/src/`.

## Findings, worst first

### 1. Clock rollback can permanently strand paid work

**Severity — loses goods or money**

- `Eve.Scheduler/DurableScheduler.cs:364,439,482`
- `Eve.Host/PublicGateway/ShipSkinrSequenceJobs.cs:29–40`
- `Eve.Services.Planets/PosMgrOrbitals.cs:236`
- `Eve.Corporations/CorporationStore.ProjectProgress.cs:20`

**Reproduction.** Start a paid SKINR sequence, a gantry upgrade or a funded corporation project. Let the scheduler claim its deadline, then move the clock backward before handler execution.

Each handler returns successfully because its deadline is now in the future. The scheduler deletes the one-shot job. Previously committed payments, materials or reserved funds remain outstanding. Startup does not reconstruct these jobs from their corresponding records.

**Repair.** Recheck the claimed deadline immediately before dispatch and return premature claims to waiting without consuming an attempt.

**Test.** Move the injected clock backward between claim and execution. Verify that each job survives restart and settles exactly once when due.

### 2. An unanchored refinery can still produce mineable ore

**Severity — creates unearned goods**

- `Eve.Structures/MoonExtractions.cs:122–126,302–324`
- `Eve.Structures/StructureTimers.cs:139–147`
- `Eve.Services.Space/SpaceMoonFields.cs:119–124,193–205`

**Reproduction.** Start a long extraction, unanchor the refinery before chunk arrival, recover its hull and wait for natural fracture.

The extraction subscriber handles `"destroyed"` exclusively. Unanchoring emits `"unanchored"`. The retained structure record satisfies the field materializer’s checks, allowing inventory and asteroid creation after removal.

**Repair.** End open extractions in the structure-removal transaction for both removal reasons. Prevent subsequent fracture processing against removed structures.

**Test.** Complete unanchoring during an active extraction, restart and advance beyond natural decay. Assert zero generated rocks and zero outstanding extraction jobs.

### 3. A late MCT expiry can leave two queues training on one slot

**Severity — wrong rights**

- `Eve.Services.Skills/MultipleTrainingSlotExpiry.cs:88–106`
- `Eve.Skills/Training.cs:337–340`
- `Eve.Skills/CharacterTraining.cs:853–862`

**Reproduction.** Run two queues with one additional slot. Let that slot expire. Before the expiry worker runs, settle one character’s completed level through a normal skill read, advancing to the next queued level.

The expiry worker excludes that character because its current `ActiveStart` is later than the expiry. It counts one queue and pauses neither. Subsequent settlement does not recheck account capacity.

Existing tests cover delayed expiry and genuinely new queues, but miss this intervening level completion.

**Repair.** Reconcile entitlement expiry before advancing queues across the boundary. Distinguish continuous training from a newly started queue.

**Test.** Delay expiry, complete a level through `GetSkillQueue`, then run expiry and restart. Exactly one queue must remain active.

### 4. Late fuel exhaustion grants industry progress during downtime

**Severity — wrong behaviour**

- `Eve.Structures/StructureFuel.cs:401–418`
- `Eve.Structures/StructureTimers.cs:342–347`
- `Eve.Host/Persistence/Industry/IndustryReadyJobs.cs:71–83,165–168`

**Reproduction.** Fuel runs out at 01:00. A manufacturing, research or reaction job ends at 03:00. Restart at 04:00.

Fuel settlement calculates the correct 01:00 shortfall. The industry callback receives 04:00, so its pause query excludes the expired job. Readiness processing can also win the race independently.

**Repair.** Propagate the actual shortfall timestamp and settle outstanding facility fuel before readiness or delivery can advance affected jobs.

**Test.** Restart across both deadlines with both handler orders. Reopening the service must leave two hours of work.

### 5. Offlining a module erases overdue fuel charges

**Severity — wrong behaviour**

- `Eve.Structures/StructureFuel.cs:316–342`
- `Eve.Host/Persistence/Structures/StructureServiceModuleAuthority.cs:105–114`
- `Eve.Structures/StructureStore.ServiceModules.cs:97–105`

**Reproduction.** Leave a module online across several fuel deadlines while the scheduler is delayed. Take it offline before the fuel worker acquires the structure lock.

The offline transaction deletes its fuel-cycle record and recalculates the schedule. The eventual worker cannot recover the unpaid intervals. Existing tests run the fuel worker before offlining.

**Repair.** Settle elapsed fuel under the existing structure lock before deleting or replacing an online module’s cycle.

**Test.** Advance three hours without running jobs, offline the module, then drain the scheduler twice. Charge exactly three elapsed cycles.

### 6. POS assembly and laboratory jobs progress while offline

**Severity — wrong behaviour**

- `Eve.Services.Core/IndustryJobsService.cs:615–636`
- `Eve.Services.Space/SpaceContainers.ControlTowers.cs:507–511,540–542`
- `Eve.Host/Persistence/Industry/PersistenceIndustryJobOperations.Part2.cs:645–647`

**Reproduction.** Install a POS job, offline its array, wait beyond its original deadline, then online the array and deliver.

The read service displays `Paused`, while the stored job remains installed. POS jobs are explicitly excluded from Upwell service restoration. The reference’s `starbaseIndustryRuntime.js:123–149` invokes durable pause/resume processing.

`IndustryFacilityHostFlowTests.cs:634–645` checks the displayed pause and subsequently overwrites the deadline.

**Repair.** Persist POS pause and resume transitions alongside tower and module state changes, preserving remaining duration.

**Test.** Repeat the existing host scenario without editing the deadline directly. Include a restart during the outage.

### 7. A transient failure permanently stops scheduled POS production

**Severity — wrong behaviour**

- `Eve.Scheduler/DurableScheduler.cs:467–468`
- `Eve.Scheduler/JobContext.cs:23`
- `Eve.Services.Space/SpaceContainers.PosMgr.cs:623,648,681–682`

**Reproduction.** Configure two operating silos. Allow one scheduled transfer to fail transiently before commit. Let the scheduler retry normally.

Retry replaces `run_at_ms` with the backoff deadline. The handler compares that new timestamp against the unchanged persisted `NextCycleAtMs`, treats the retry as stale and returns successfully. No successor is scheduled.

The same timestamp substitution shifts subsequent tower fuel and incursion phase deadlines.

**Repair.** Preserve the original business deadline separately from the retry eligibility time.

**Test.** Fail the first transfer transaction, recover on retry and verify one inventory movement plus one successor at the intended deadline.

### 8. Delayed drill-offline events affect the wrong extraction

**Severity — wrong behaviour**

- `Eve.Structures/MoonExtractions.cs:116–120,387–395`
- `Eve.Structures/StructureTimers.cs:329–332`

**Reproduction.** Offline a drill shortly before arrival and delay event delivery until afterward. The extraction survives. Alternatively, offline an idle drill, online it, start a new extraction and then deliver the old offline event. The new extraction is cancelled.

The subscriber evaluates current time and currently open rows. It has no extraction identity or effective offline timestamp.

**Repair.** Settle the affected extraction in the service transition transaction, or bind the event to its effective time and extraction generation.

**Test.** Exercise both delayed-delivery orders, including event replay after restart.

### 9. Metenox harvest deadlines have no production behind them

**Severity — wrong behaviour**

- `Eve.Host/Composition/StructureAutoMoonMining.cs:61–83,139–155`
- `Eve.Host/Persistence/Structures/MoonResourceProfiles.cs:54–57`
- `Eve.Host/Persistence/Structures/PersistenceMarketStructureDirectory.cs:17–23`
- `Eve.Structures/StructureFuel.cs:421–430`

**Reproduction.** Deploy a Metenox at a valid mining point. Profile seeding accepts only Athanor and Tatara. With an imported profile, the window can display projected output and the next fuel deadline, but subsequent fuel cycles never consume mining reagents or deposit harvested materials.

The host test manually supplies the profile and eight output units. It never advances a harvest.

The client explicitly reads mining cycle duration, reagent consumption, remaining capacity and actual output in `auto_moon_miner_window.py:83–84,135–163`.

**Repair.** Include Metenox in the mining-profile authority and implement a persisted harvest deadline with transactional reagent consumption and capacity-checked output.

**Test.** Deploy through the normal entry point, supply fuel and reagents, advance a cycle, restart and replay. Verify exact inventory deltas.

### 10. An overdue unanchor can still be cancelled

**Severity — wrong behaviour**

- `Eve.Host/Persistence/Structures/StructureDeploymentAuthority.cs:91–109`
- `Eve.Structures/StructureStateMachine.cs:43,168–172`

**Reproduction.** Advance beyond the unanchor deadline while its worker is delayed. Submit `CancelUnanchor` before the worker runs.

Cancellation checks only whether a deadline exists. It clears the overdue deadline, preventing the removal and asset handoff. The reference explicitly checks completion due before cancellation.

**Repair.** Settle an already-due unanchor under the structure lock before accepting cancellation.

**Test.** Cancel one millisecond before, exactly at and one millisecond after the deadline. Only the first cancellation should preserve the structure.

### 11. Research projects retain their initial earning rate indefinitely

**Severity — wrong behaviour**

- `Eve.Services.Core/AgentDialogue.cs:479–487`
- `Eve.Agents/ResearchProjectStore.cs:51–52,140–152`
- `Eve.Host/Composition/AgentResearchJournalRows.cs:19–26`

**Reproduction.** Start research, improve Negotiation or the research specialty, then read the journal and purchase datacores.

The stored rate is calculated only at creation. Rebase updates the timestamp and remainder exclusively. Every subsequent calculation continues using the original rate.

The reference recalculates the rate during settlement in `researchRuntime.js:239–255,1015`.

**Repair.** Bank accrued points at the previous rate and persist the recalculated rate when the relevant inputs change.

**Test.** Change a qualifying skill halfway through a two-day project. Verify the two earning intervals separately, including after restart.

### 12. A backward clock subtracts earned research points

**Severity — wrong behaviour**

- `Eve.Agents/ResearchProjectStore.cs:51–52`
- `Eve.Host/Persistence/Agents/PersistenceAgentResearch.cs:73–80,98–99`

**Reproduction.** Purchase datacores, thereby rebasing the project. Move the clock behind that timestamp and reopen the research journal.

Negative elapsed time subtracts banked points and can produce a negative visible balance. The database constraint protects the stored remainder only. The reference handles this boundary at `researchRuntime.js:224`.

**Repair.** Clamp elapsed time to zero and prevent a purchase from moving the accrual anchor backward.

**Test.** Read and purchase before, at and after the saved anchor. Verify that time rollback cannot remove or duplicate accrued points.

### 13. Restart registration can duplicate recurring jobs

**Severity — wrong behaviour / slow**

- `Eve.Scheduler/DurableScheduler.cs:130–143,191–195,386–395`
- `Eve.Scheduler/Migrations/0001_jobs.sql:22`

**Reproduction.** Interrupt a recurring job after its claim commits. Restart while the old lease remains valid. Startup calls `EnsureRecurringAsync`, creating another pending row. Delay processing until both rows are eligible.

The unique index covers pending rows only. Both rows can be claimed together and invoke the handler. Completion-time deduplication occurs after handler execution.

**Repair.** Make recurring registration recognize existing pending and running instances atomically. Preserve normal explicit timer replacement semantics.

**Test.** Restart with an outstanding lease, repeat registration, then expire the lease. Assert one invocation and one future occurrence.

## Coverage

**Entry points reviewed without another surviving fault**

| Area | Entry points |
|---|---|
| Industry | Install replay, slot serialization, `GetJob`, `GetJobsByOwner`, `GetJobCounts`, `CompleteJob`, `CompleteManyJobs`, cancellation, blueprint locking and delivery |
| Research and reactions | ME/TE completion, copying, invention rolls, reaction output, research start limits and transactional datacore settlement |
| Planets | Colony simulation, network updates, processor routing, expedited transfers, customs transfers, launch placement retry, launch expiry and warp lookup |
| Moon mining | Extraction start, arrival, manual fracture, explosion, field creation, decay and repeated field seeding |
| Skills | Queue saves, ordinary settlement, history persistence, abort, learning-rate boundaries, booster lapse and expert-system expiry |
| Structures | Anchoring, reinforcement scheduling, repair progression, ordinary unanchor completion, fuel catch-up and service sharing |
| Scheduler | Transactional completion, row claiming, lease recovery, cancellation, retry backoff, local timers and ordinary recurrence |
| Additional jobs | Office rent, asset-safety scheduling, jump-bridge refund settlement, structure paintwork expiry, skyhook and mercenary-den settlement |

**Not fully reached:** all unrelated registered scheduler consumers, complete Entosis and sovereignty transitions, tournament recovery, the full market and contract expiry flows, and end-to-end Rust simulation effects. Legacy POS reactor and moon-harvester execution explicitly terminate in unavailable-authority paths.

The POS production restart deadline reset also exists in the reference implementation. I excluded that behaviour from the confirmed defects.

**Verification limits:** static analysis and historical snapshot comparisons only. None of the proposed regression tests were executed.