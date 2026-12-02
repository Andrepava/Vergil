# TASK 011B-R1 — Targeted Reliability Corrections

## 1. Context and baseline

Project: VERGIL 0.1.0-alpha.

Expected branch: main.

Expected HEAD: d577315.

The working tree contains the uncommitted Task 011B implementation.

Preserve all existing changes.

The source-level review of Task 011B identified five residual findings requiring correction before consolidation.

The V-26 export implementation received a favorable static review. Do not reopen it unless strictly necessary to address a confirmed regression.

Task 011A security controls remain mandatory.

Current release decision: NO-GO.

## 2. Authorized scope

Correct only:

- R-011B-01 — Missing production reconciliation evidence provider.
- R-011B-02 — Unverified terminal servicing states and ignored durable-write outcomes.
- R-011B-03 — Incomplete persistence queue guarantees.
- R-011B-04 — Background execution and service disposal races.
- R-011B-05 — Startup registration consistency and compensation.

Do not introduce unrelated features, dependencies, architectural redesigns, or speculative improvements.

## 3. R-011B-01 — Production reconciliation evidence recovery

**Priority: P1 — Blocking**

Affected finding: V-15.

Primary components:

- MaintenanceService.
- ServicingReconciliation.
- MainWindow.
- ElevatedHelperClient.
- PrivilegedRequestDispatcher.
- ElevatedDiagnosticRunner.
- Relevant privileged IPC contracts.

### Confirmed review finding

MaintenanceService accepts an optional IServicingReconciliationEvidenceProvider.

MainWindow does not provide a production implementation.

TryQueryValidatedTrustedEvidence returns null when the provider is absent.

Consequently, protected worker-side evidence may exist in ProgramData\VERGIL\servicing but remain inaccessible to the production desktop application.

This can leave servicing permanently blocked despite the availability of trustworthy terminal evidence.

### Required correction

Implement and wire an actual production reconciliation evidence provider.

Prefer a narrowly scoped, authenticated, read-only elevated evidence query through the existing privilege architecture.

Requirements:

- Preserve the protected servicing directory ACL policy.
- Never grant standard users write access to protected evidence.
- Never expose arbitrary elevated filesystem reads.
- Accept only strictly validated operation and correlation identifiers.
- Derive evidence locations internally from trusted fixed directories.
- Verify evidence-file ownership, ACL, canonical location, file identity, and reparse-point safety as appropriate.
- Bound evidence-file size, enumeration, parsing, and IPC duration.
- Require sufficient correlation to identify the original operation uniquely.
- Missing correlation identifiers must not act as unrestricted wildcards.
- Reject mismatched operation, RequestId, JobId, or conflicting process identity.
- Preserve authenticated IPC responses.
- Never allow evidence queries to execute servicing mutations.
- Never treat user-writable SQLite content as elevated authorization.
- Do not silently trigger UAC during application startup.
- Allow reconciliation during the current session and after restart through an explicit, user-understandable recovery path.
- Preserve PendingReconciliation when evidence is missing, inaccessible, invalid, ambiguous, or insufficient.

Review the worker-side evidence lifecycle.

The original report describes AcceptedPendingLaunch evidence, but the reviewed implementation primarily shows evidence writes after process creation and completion. Verify the actual implementation and align the evidence lifecycle with the durable state model.

Do not fabricate terminal evidence.

If no trustworthy terminal evidence can ever be recovered, retaining PendingReconciliation is acceptable. An unconditional bypass is not.

### Required regression tests

1. Production composition actually supplies the reconciliation provider.
2. Protected terminal evidence can be recovered through the authenticated read-only protocol.
3. Recovery resolves the correct durable operation.
4. Unknown or missing JobId can be handled safely through sufficient RequestId correlation.
5. Missing, mismatched, or ambiguous correlation is rejected.
6. Arbitrary paths and malformed identifiers are rejected.
7. Invalid, oversized, or untrusted evidence is rejected.
8. Declined elevation or unavailable evidence leaves the operation unresolved.
9. Reconciliation can be repeated safely during the current session.
10. No automatic mutation retry, unauthorized command execution, or servicing termination occurs.

Use inert operations and isolated protected fixtures.

## 4. R-011B-02 — Terminal servicing state and durable transitions

**Priority: P1 — Blocking**

Affected finding: V-15.

Primary files:

- ElevatedDiagnosticRunner.cs
- MaintenanceService.cs
- SqlitePersistenceStore.cs
- Relevant servicing contracts and tests.

### Confirmed review finding

ElevatedDiagnosticRunner can set IsCompleted=true after an exception.

MaintenanceService may interpret a terminal worker error without an exit code as:

- ReconciliationState = Failed
- IsResolved = true

An exception after detached process creation does not establish that the Windows servicing process has exited.

Additionally, SaveDurableRecordBestEffort ignores the persistence-write result.

### Required correction

Separate:

- Confirmed failure before process creation.
- Confirmed process termination with trustworthy exit evidence.
- Unexpected worker failure after process creation.
- Unknown execution or completion state.

Requirements:

- Never mark an operation resolved merely because the worker reported an exception.
- If process creation may have occurred and termination is unverified, retain PendingReconciliation.
- Do not infer non-execution solely from an absent returned process handle.
- Require trustworthy evidence before releasing incompatible-operation protection.
- Do not substitute fabricated exit codes or timestamps for unavailable observations.
- Preserve known process identity and correlation information after exceptions.
- Ensure durable transition failures are observable.
- Do not remove unresolved-operation protection until the required terminal transition has been committed successfully.
- Prevent stale or concurrent reconciliation writes from regressing the durable state machine.
- Ensure reconciliation cannot mark a currently dispatching operation as ConfirmedNotStarted.
- Ensure repeated reconciliation does not create duplicate history entries, including when a durable transition or history write fails.
- Preserve protected capture/evidence files when their deletion would remove the only available recovery information.
- Distinguish the observed process outcome from failure to persist that outcome.

Use the existing state model where possible.

### Required regression tests

1. Confirmed pre-launch rejection resolves safely.
2. Exception after inert child process creation leaves PendingReconciliation.
3. Lost process handle or failed exit-code retrieval does not resolve an uncertain operation.
4. Worker reports an error without sufficient terminal evidence: operation remains unresolved.
5. Terminal persistence failure keeps incompatible servicing blocked.
6. Subsequent successful reconciliation safely commits the terminal state.
7. Reconciliation cannot race with active dispatch and incorrectly resolve its intent.
8. Repeated reconciliation after persistence failure does not duplicate history.
9. Existing 011A startup-disposition and detached-process safety tests remain passing.

## 5. R-011B-03 — Persistence queue guarantees

**Priority: P1 — Blocking**

Affected finding: V-12.

Primary components:

- PersistenceContracts.
- SqlitePersistenceStore.
- Activity and operation-result producers.
- MainWindow persistence shutdown handling.

### Confirmed review findings

The implementation introduces explicit TryRecord results, but existing void Record methods discard those results.

Consequently, production callers may still be unaware that important records were rejected or failed to persist.

Control queue capacity enforcement is incomplete across flush, clear, retention, and shutdown work.

A clear request can time out at the caller while remaining queued for later execution.

### Required correction

Preserve the differentiated persistence lanes and monotonic ordering architecture.

#### Reliable records

- Trace production activity-event and operation-result producers.
- Ensure rejection and persistence failure are observable through an appropriate application-level failure mechanism.
- Distinguish accepted-for-queueing from durably committed.
- Do not silently discard critical records.
- Do not claim that a record was persisted merely because it was accepted by a queue.
- Avoid recursive persistence failure logging.
- Do not introduce indefinite producer blocking.
- Surface meaningful persistence health degradation to the application, not only internal counters.

#### Bounded control operations

- Apply explicit capacity and admission rules to every control operation.
- Keep flush and shutdown coordination reliable under saturation.
- Prevent unbounded memory growth from repeated control requests.
- Ensure rejected requests receive explicit results.
- Preserve control ordering and durable servicing barriers.
- Do not silently evict previously accepted reliable work.

#### Clear-operation timeout semantics

Implement a lifecycle that distinguishes:

- Rejected before admission.
- Queued but not started.
- Cancelled before execution.
- Execution in progress.
- Committed.
- Failed.
- Outcome indeterminate.

A clear request reported as cancelled or confirmed not executed must never execute afterward.

If execution has already begun and its outcome cannot be established within the caller deadline, report an indeterminate or still-running state rather than a definitive failure implying that no deletion occurred.

Ensure UI history clearing remains consistent with the actual database outcome.

Preserve unresolved servicing records.

#### Shutdown

Consume the actual PersistenceShutdownResult in production.

Do not suppress failed or incomplete persistence as a successful clean shutdown.

### Required regression tests

1. Production-style RecordEvent and operation-result producers expose queue rejection.
2. Accepted reliable work that subsequently fails is observable.
3. Failure reporting cannot recursively saturate the persistence queue.
4. Repeated control submissions cannot exceed configured admission limits.
5. Flush and shutdown remain reliable under saturation.
6. A queued clear cancelled before execution never deletes records later.
7. A clear timeout during execution does not produce a false definitive non-execution result.
8. Successful clear preserves post-clear writes and prevents pre-clear resurrection.
9. Unresolved servicing records survive all normal history-clearing and retention paths.
10. Unclean persistence shutdown is observable through the production shutdown path.

Use isolated temporary SQLite databases and deterministic synchronization fixtures.

## 6. R-011B-04 — Background execution and service lifetime

**Priority: P2 — Mandatory**

Affected finding: V-24.

Primary files:

- WebViewBridgeDispatcher.cs
- MainWindow.xaml.cs
- NativeDesktopMutationAuthorizer.cs
- WebViewHostSecurity.cs

### Confirmed review finding

WebViewBridgeDispatcher.Dispose waits synchronously for in-flight work for a bounded period.

When this period expires, MainWindow continues disposing underlying services.

Suppressing late WebView responses does not prevent already-running background handlers from accessing disposed services.

### Required correction

Complete the shutdown lifecycle without replacing the typed dispatcher architecture.

Requirements:

- Stop admitting new bridge work before teardown.
- Cancel queued requests before execution.
- Propagate cancellation to active handlers wherever supported.
- Prevent new mutations from starting after shutdown admission closes.
- Preserve native UI thread affinity.
- Avoid synchronously waiting on the UI thread for work that requires that same dispatcher.
- Ensure active handlers cannot access already-disposed dependencies.
- Define safe ownership and disposal behavior for non-cancellable providers.
- Preserve bounded, responsive shutdown.
- Do not forcibly terminate detached Windows servicing.
- Suppress late responses and callbacks after WebView disposal.
- Preserve durable reconciliation if servicing execution becomes uncertain.
- Verify that callbacks previously invoked from the UI thread remain thread-safe after background routing.

Do not solve the problem by introducing an indefinite shutdown wait or simply catching ObjectDisposedException.

### Required regression tests

1. A stalled provider cannot block UI teardown indefinitely.
2. A background operation awaiting a UI callback cannot deadlock shutdown.
3. Queued work is cancelled before execution.
4. Active non-cancellable work cannot access disposed dependencies.
5. No late mutation begins after shutdown admission closes.
6. Late UI callbacks and responses are suppressed safely.
7. Existing native authorization and bounded concurrency tests remain passing.

Distinguish deterministic dispatcher tests from actual interactive WPF validation.

## 7. R-011B-05 — Startup registration consistency

**Priority: P2 — Mandatory**

Affected finding: V-29.

Primary components:

- WindowsStartupRegistrar.
- Settings persistence.
- WebViewHostSecurity.

### Confirmed review finding

Ownership verification and compensation are implemented.

However, registry reads and subsequent modifications are separate operations, leaving a concurrent modification window.

Apply and Compensate may report success without requiring the final observed registry state to match the intended result.

### Required correction

- Preserve strict executable and argument ownership verification.
- Serialize VERGIL-originated startup changes.
- Revalidate the live value before modification where appropriate.
- Verify the actual resulting state after enable, disable, and compensation.
- Return success only when the requested final state is verified.
- Distinguish registry modification from successful final-state verification.
- Detect unexpected external modification and avoid blind additional writes.
- Preserve foreign and unreadable values.
- Preserve registry value type where relevant to legitimate compensation.
- Surface unresolved discrepancies between persisted settings and registry state.

Do not claim atomic compare-and-swap behavior unless the implementation genuinely provides it.

If Windows registry APIs cannot guarantee protection against arbitrary external writers within the read/write interval, document that limitation accurately. Implement reasonable mitigation without introducing unsupported or deprecated mechanisms merely to claim absolute atomicity.

### Required regression tests

1. Enable and disable success require verified final state.
2. Backend accepts a write but the final state differs: success is not reported.
3. External modification is detected before compensation.
4. External modification during the simulated read/write interval is handled conservatively.
5. Compensation success requires verified restoration.
6. Foreign, unexpected, and unreadable values are preserved.
7. Concurrent VERGIL-originated updates are serialized.
8. Settings and registry discrepancies remain observable after restart.

Use isolated registry backends.

Do not modify the real HKCU Run configuration.

## 8. Safety and scope constraints

All previous safety guardrails remain mandatory.

- No real SFC, DISM, CHKDSK, or Windows servicing operations.
- No real Defender actions.
- No antivirus configuration changes.
- No real startup registry modifications.
- No arbitrary elevated filesystem or command access.
- No weakening of ACL or IPC authentication protections.
- No forced termination of servicing processes.
- No destructive testing against user data.
- No installation or uninstallation.
- No release packaging.
- No Git commit, push, tag, or publication.
- No unrelated architectural changes.
- No weakening or removal of legitimate regression coverage.

Use inert processes, isolated temporary databases, protected test fixtures, and deterministic failure injection.

## 9. Verification

Previous reported baseline:

- Managed xUnit: 258 passed.
- Native C++: 128 passed.
- PowerShell 7.5: 53 passed.
- Windows PowerShell 5.1: 53 passed.
- Frontend typecheck and production build: passed.

Run the full managed regression suite.

Run frontend, native, and PowerShell suites where affected by the corrections.

Explicitly identify any suites not rerun.

For each residual finding, demonstrate that the new regression tests exercise the actual corrected production behavior or clearly identify the use of injected substitutes.

Do not use source-string assertions as the sole proof of runtime behavior.

Do not report unexecuted tests as passed.

## 10. Completion report

Provide a concise report in the conversation, not an additional repository document.

For each of the five findings include:

- Root cause.
- Implemented correction.
- Changed files and exact source locations.
- New regression tests.
- Executed verification.
- Remaining limitations.
- Proposed status.

Additionally confirm:

- The production reconciliation provider is actually connected.
- A worker exception cannot incorrectly release servicing protection.
- A cancelled queued clear cannot execute later.
- Active background work cannot access disposed services.
- Registry success requires verified final state.

Include exact build/test commands, passed/failed/skipped counts, warnings, and final working-tree status.

Do not declare independently verified or accepted status.

## 11. Stopping condition

Complete Task 011B-R1 only.

Leave all changes uncommitted.

Do not begin Task 011C.

Do not reopen previously consolidated findings without a demonstrated dependency.

The release decision remains NO-GO.

Proceed with targeted implementation and reproducible regression testing.