# TASK 011B-R3 — Final Flush Queue Bound Correction

## 1. Context

Project: VERGIL 0.1.0-alpha.

Branch: main.

Expected HEAD: d577315.

Preserve all uncommitted 011B, R1, and R2 changes.

The R2 targeted source review was favorable except for one residual P1 defect concerning flush queue capacity.

All other previously reviewed corrections are outside the authorized scope.

## 2. Confirmed residual defect

Primary file:

`src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs`

Affected method: `TryFlushAsync`.

When `_pendingFlushCount` reaches `_controlQueueCapacity`, the current implementation can still enqueue another flush if the control queue tail is not a flush.

Combined with physical removal of cancelled Clear requests, this allows unbounded flush accumulation.

Reproduction scenario with a stalled writer and capacity of four:

1. Populate the queue with four distinct flush barriers.
2. Enqueue a Clear request.
3. Submit another flush. The tail is Clear, so a new flush is admitted beyond the flush capacity.
4. Cancel the queued Clear before execution.
5. Repeat steps 2–4.

Each repetition can increase the number of retained flush barriers without increasing the bounded non-flush control count.

The actual retained queue is therefore not guaranteed to remain bounded.

## 3. Required correction

Implement the smallest correct change to flush admission.

- Enforce an explicit hard upper bound on retained flush barriers.
- Preserve safe tail coalescing.
- If the flush capacity is exhausted and safe coalescing is impossible, return an explicit unsuccessful admission result.
- Never silently evict previously admitted work.
- Never falsely acknowledge persistence completion.
- Preserve per-caller cancellation isolation.
- Preserve monotonic control queue ordering.
- Preserve physical unlinking of cancelled Clear requests.
- Preserve the bounded binary writer signal.
- Preserve shutdown admission independently of flush saturation.
- Ensure all admitted barriers receive appropriate completion or failure results.

Do not increase queue capacity merely to hide the defect.

Document the actual maximum retained control queue size, including any reserved shutdown slot.

No new architectural abstraction is required.

## 4. Regression test

Add a deterministic regression test to:

`tests/Vergil.Tests/FinalCorrections011BR2Tests.cs`

Use an isolated temporary SQLite database and stall the writer through the existing synchronization fixture.

Exercise the exact combined scenario:

- Saturate the flush capacity using distinct barriers.
- Repeatedly enqueue a Clear request, submit a flush, and cancel the Clear before execution.
- Repeat for at least 100 iterations.
- Assert the actual retained queue size and pending flush count after every iteration.
- Verify explicit rejection when admission cannot occur safely.
- Verify that cancelled Clear requests never execute.
- Release the writer and verify that previously admitted flushes complete correctly.
- Verify that capacity becomes available again.
- Verify that shutdown remains admissible under saturation.

Preserve all existing regression tests, particularly the R2 coalescing and cancellation tests.

## 5. Scope restrictions

Only modify SqlitePersistenceStore.cs and the relevant regression tests.

- No unrelated corrections.
- No frontend changes.
- No registry changes.
- No IPC or privilege changes.
- No database schema changes.
- No real Windows maintenance operations.
- No installation or release packaging.
- No commit or push.

## 6. Verification and report

Run the new targeted regression test and the full managed regression suite.

Previous reported baseline: 281 passed, 0 failed, 0 skipped.

Report:

- Exact modified source locations.
- Final queue admission invariant.
- Maximum retained queue size.
- Regression test results.
- Full managed test results.
- Compiler warnings or errors.
- Final working-tree status.

Provide the report in the conversation only.

Leave all changes uncommitted.

Stop immediately after this correction.

Release decision remains NO-GO.