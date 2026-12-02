# TASK 011B-R2 — Final Targeted Corrections

## 1. Context

Project: VERGIL 0.1.0-alpha.

Branch: main.

Expected HEAD: d577315.

The working tree contains uncommitted Task 011B and Task 011B-R1 changes.

Preserve all existing valid corrections and regression tests.

The targeted source review of R1 identified four narrowly scoped residual defects.

Additionally, the project owner performed a development-mode visual smoke test in Standard Monitoring. No obvious visual regressions were reported except horizontal overflow in the notification panel header.

No real maintenance, diagnostic, or WinGet operations were tested during this smoke test.

Release decision remains NO-GO.

## 2. R-011B-01-R2 — Incomplete evidence search

**Priority: P2**

Primary file: `src/Vergil.Elevated/ElevatedDiagnosticRunner.cs`.

### Confirmed defect

QueryServicingEvidence searches up to 64 evidence files when JobId is unknown.

After reaching the scan limit, it can return a single matching record as unambiguous even though additional candidates were not examined.

An incomplete search cannot establish uniqueness.

### Required correction

- Preserve bounded evidence enumeration and parsing.
- Bound total enumeration work, including malformed candidate filenames.
- Distinguish an exhausted candidate set from a search interrupted by its limit.
- Never return a uniquely correlated result when uniqueness has not been established.
- Preserve PendingReconciliation when the search is incomplete or ambiguous.
- Preserve direct lookup by validated JobId.
- Do not introduce unrestricted directory scanning or arbitrary filesystem access.

### Regression tests

- Complete bounded search with exactly one matching record.
- Multiple matching records within the search limit.
- Matching record followed by additional candidates beyond the limit.
- Second matching record beyond the limit.
- Excessive malformed candidate filenames.
- Direct lookup using a valid JobId remains functional.

## 3. R-011B-03-R2a — Actual bounded control queue

**Priority: P1**

Primary file: `src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs`.

### Confirmed defect

When a queued clear request is cancelled before execution, its bounded-control admission counter is decremented immediately.

However, the cancelled work item remains physically queued until the writer dequeues it.

With a stalled writer, repeated admission and cancellation can therefore accumulate an unbounded number of cancelled work items.

### Required correction

- Enforce capacity against actual retained queue entries and associated resources.
- Either safely remove cancelled work items or retain their capacity reservation until physical removal.
- Preserve atomic cancellation-before-execution semantics.
- Cancelled clear requests must never execute afterward.
- Prevent unbounded accumulation of cancelled items or corresponding work signals.
- Preserve ordered control operations and reliable shutdown behavior.

### Regression tests

Use deterministic writer-stall synchronization.

Repeatedly submit and cancel clear requests while the writer cannot dequeue work.

Assert that:

- Actual retained queue size remains bounded.
- Admission counters remain consistent.
- Cancelled requests never execute.
- Capacity becomes available correctly.
- Existing flush, clear ordering, and shutdown tests remain passing.

Do not rely solely on checking the admission counter.

## 4. R-011B-03-R2b — Flush coalescing correctness

**Priority: P1**

Primary file: `src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs`.

### Confirmed defects

When the pending flush limit is reached, the implementation coalesces new flush requests into an existing queued item by updating its sequence number and sharing its TaskCompletionSource.

Each caller then registers cancellation against that shared TaskCompletionSource.

Consequently:

1. Cancellation by one caller can cancel other callers sharing the same flush.
2. Updating the sequence number of an already-enqueued item without preserving queue ordering can violate persistence barrier semantics.

### Required correction

- Ensure caller cancellation affects only that caller's wait.
- Never allow one caller to cancel a shared underlying persistence barrier.
- Preserve monotonic queue ordering across telemetry, reliable writes, flushes, clear operations, and durable servicing writes.
- Do not mutate an enqueued sequence number in a way that invalidates queue ordering.
- Coalesce flushes only when their required persistence guarantees are equivalent or correctly preserved.
- Never acknowledge a flush before the writes covered by its barrier have committed or their failures have been reported.
- Maintain bounded memory and explicit admission outcomes.
- Preserve reliable shutdown coordination.

Choose the smallest correct implementation compatible with the existing architecture.

### Regression tests

- Multiple flush callers sharing an underlying barrier, with one caller cancelled.
- Remaining callers receive their correct persistence result.
- Flush submissions at actual control-queue saturation.
- Interleaved flush, reliable write, clear, and durable servicing requests.
- No premature flush acknowledgement.
- No ordering inversion after coalescing.
- Writer failure correctly reaches all relevant non-cancelled callers.

Exercise the actual coalescing path, not merely admission of a single flush.

## 5. R-011B-05-R2 — Registry value-kind comparison

**Priority: P2**

Primary components:

- WindowsStartupRegistrar.cs
- SettingsContracts.cs
- WebViewHostSecurity.cs

### Confirmed defect

Compensation compares the current registry string against the expected applied string but does not consistently compare the expected applied registry value kind.

An independent change from REG_SZ to REG_EXPAND_SZ retaining the same string may therefore go undetected.

### Required correction

- Carry the expected applied registry value kind into compensation.
- Compare both string content and value kind before performing compensation.
- Preserve unrelated or independently modified values.
- Preserve final-state verification and original value-kind restoration.
- Retain the documented limitation concerning cross-process atomicity of standard Windows registry APIs.

Do not redesign startup registration.

### Regression tests

- Identical string but independently changed registry value kind.
- Compensation correctly refuses to overwrite the changed entry.
- Matching string and kind permit legitimate compensation.
- Successful compensation restores the expected original string and kind.

Use isolated registry backends only.

## 6. Minor UI correction — Notification header overflow

The project owner observed horizontal clipping in the notification panel header, particularly with the Italian translations.

The affected header contains:

- Notifications title.
- Unread notification counter.
- Mark all as read button.
- Clear all button.

The rightmost button extends beyond the available panel width.

### Required correction

Inspect the existing notification panel component and its CSS.

- Keep every header control within the panel boundaries.
- Prevent horizontal clipping and overflow.
- Allow the header controls to wrap or reorganize naturally when available width is insufficient.
- Preserve readable text and usable button sizes.
- Verify both Italian and English translations.
- Check normal and narrow supported viewport widths.
- Preserve the existing visual style and notification behavior.

Prefer a localized responsive layout correction.

Do not shorten translations merely to hide the layout defect. Do not redesign the notification panel or modify notification business logic.

Perform an actual rendered layout check if an appropriate frontend preview is available. Otherwise, explicitly report that visual verification remains pending.

## 7. Constraints

- Do not reopen Task 011A.
- Do not reopen R-011B-02, R-011B-04, or V-26 without a demonstrated dependency.
- Do not begin Task 011C.
- No unrelated features or architectural redesign.
- No real SFC, DISM, CHKDSK, Defender, or WinGet operations.
- No real startup registry modifications.
- No destructive testing against user data.
- No weakening of ACL or IPC protections.
- No automatic servicing retries or forced servicing termination.
- No installation, uninstallation, or release packaging.
- No Git commit, push, or publication.
- Preserve all legitimate previous regression coverage.

## 8. Verification

Previous reported baseline:

- Managed xUnit: 275 passed.
- Native C++: 128 passed.
- PowerShell 7.5: 53 passed.
- Windows PowerShell 5.1: 53 passed.
- Frontend typecheck and production build: passed.

Run the full managed regression suite and frontend typecheck and production build.

Run other suites if affected.

Report exact commands, passed/failed/skipped counts, warnings, and suites not rerun.

Distinguish deterministic regression tests from actual runtime and rendered UI verification.

## 9. Completion report

Provide a concise report in the conversation, not an additional repository document.

For each correction include:

- Implemented change.
- Changed files and exact source locations.
- New regression tests.
- Executed verification.
- Remaining limitations.

Include the notification layout correction and its visual verification status.

Leave all changes uncommitted.

Stop after Task 011B-R2.

The release decision remains NO-GO.

Proceed with targeted implementation and regression testing.