# TASK 011B — Persistence & Reliability

## 1. Context and baseline

Project: VERGIL 0.1.0-alpha.

Expected branch: main.

Expected HEAD: d577315.

Previous security implementation commit: abe090c.

The working tree must be clean before implementation begins.

Read the following project documents:

- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`
- `docs/SAFETY_GUARDRAILS.md`
- `docs/AI_WORKFLOW.md`

Inspect the current implementation rather than assuming that source locations from the original audit remain unchanged.

Task 011A has been consolidated following targeted source reviews. Preserve its security controls and regression tests.

Independent final acceptance remains pending.

Current release decision: NO-GO.

## 2. Authorized scope

Implement corrections for:

- V-12 — Reliable SQLite persistence and ordered control operations.
- V-24 — Nonblocking desktop and WebView request handling.
- V-26 — Truthful and transactional data exports.
- V-29 — Startup registration and settings consistency.
- V-15 — Durable servicing operation intent and restart reconciliation.

V-15 is the explicitly authorized continuation of Task 011A.

Do not reopen previously consolidated findings or begin Tasks 011C, 011D, or 011E.

## 3. V-12 — Reliable SQLite persistence

**Priority: P1 — Blocking**

Primary file:

`src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs`

Inspect all associated persistence contracts, producers, consumers, and shutdown paths.

### Problem

The original implementation uses a shared bounded channel with DropOldest behavior for different categories of persistence work.

Telemetry samples, activity events, operation results, and control requests do not have equivalent reliability requirements.

Queue saturation may silently discard important records or flush requests.

Database clearing performed outside the ordered writer pipeline may also allow previously queued records to reappear after clearing.

### Required correction

Separate persistence reliability requirements explicitly:

- Telemetry may be bounded and lossy when necessary, but data loss must be observable.
- Activity events and operation results must not be silently evicted.
- Critical reconciliation records must have explicit durable-write acknowledgement.
- Flush, clear, and shutdown requests must never be silently discarded.

Implement a reliable ordering model for writes and control operations.

Requirements:

- Bound memory consumption.
- Prevent queue saturation from causing indefinite waits.
- Surface persistence failures explicitly.
- Ensure flush completion reflects the relevant committed database state.
- Serialize clear operations with affected pending writes.
- Define clear ordering so records queued before a successful clear cannot reappear afterward.
- Permit genuinely new records generated after the clear boundary.
- Preserve database consistency during shutdown.
- Do not report successful persistence or clean shutdown if required writes failed.
- Handle database locks, writer exceptions, cancellation, and unavailable storage conservatively.
- Do not introduce synchronous database blocking on the WPF UI thread.

Preserve SQLite WAL, parameterized queries, retention policies, and existing data unless an explicit migration is necessary.

### Required regression tests

- Saturated telemetry queue.
- Activity events and operation results remain reliable during saturation.
- Flush request while the queue is saturated.
- Writer failure while a flush is pending.
- Concurrent writes and clear requests.
- No resurrection of pre-clear records.
- Post-clear records remain valid.
- Bounded shutdown with pending work.
- Failed critical persistence is observable by the caller.
- Reopening the database confirms acknowledged durable records.

Use isolated temporary databases and deterministic failure injection.

## 4. V-15 — Durable servicing reconciliation

**Priority: P1 — Blocking**

Primary components:

- MaintenanceService.
- ElevatedHelperClient.
- ElevatedDiagnosticRunner.
- ServicingProcessLauncher.
- Relevant persistence and privileged-operation contracts.

### Existing implementation

Task 011A introduced:

- Dedicated mutation-scoped elevated sessions.
- Authenticated IPC execution disposition.
- NotStarted, Started, and Indeterminate startup outcomes.
- PendingReconciliation operation status.
- In-memory unresolved servicing records.
- Detached Windows servicing process handling.

These controls must remain intact.

### Required correction

Implement durable reconciliation across desktop restarts, worker termination, communication loss, and interrupted startup.

Before dispatching a mutating servicing request, persist its operation intent durably.

If the required intent cannot be persisted, do not dispatch the mutation.

The durable record must include, where applicable:

- Unique operation identity.
- Request identifier.
- Requested allowlisted operation.
- Creation and dispatch timestamps.
- Job identifier.
- Process identifier.
- Process creation time.
- Verified capture-file identity or trusted reference.
- Current reconciliation state.
- Observed terminal evidence.

Unknown values must remain unknown rather than being fabricated.

Address every significant interruption boundary:

1. Intent persisted but dispatch has not begun.
2. Transmission started but delivery is uncertain.
3. Worker accepted the operation but has not created the process.
4. Process creation succeeded but process identity was not recorded or acknowledged.
5. Process is running when the desktop or worker exits.
6. Process completed but terminal evidence was not persisted.
7. Application restarts with unresolved records.

Process identity must not rely on PID alone.

Use PID plus creation time and appropriate trusted executable identity verification where available.

If additional worker-side durable evidence is required, store it within an appropriately protected boundary. Do not treat user-writable SQLite data as trusted authorization or allow it to supply arbitrary elevated filesystem paths or commands.

Requirements:

- Block incompatible servicing operations while unresolved execution cannot be excluded.
- Restore this protection after application restart.
- Apply compatible-operation checks across relevant maintenance and diagnostic entry points.
- Make the check and reservation concurrency-safe.
- Never automatically retry an indeterminate mutation.
- Never forcibly terminate active servicing.
- Do not infer completion merely because a PID no longer exists.
- Do not infer success solely from incomplete or ambiguous log content.
- Never classify PID reuse as the original process.
- Prevent history clearing or retention cleanup from silently removing unresolved operational safety records.
- Provide an accurate user-facing distinction between active, unresolved, completed, failed, and confirmed-not-started operations.

When trustworthy terminal evidence cannot be recovered, retain PendingReconciliation.

Do not implement an unconditional user override that bypasses unresolved-operation protection.

Document the exact state transitions, durable-write boundaries, and remaining limitations.

### Required regression tests

Use inert processes and temporary persistence fixtures.

Test:

- Persistence failure before dispatch prevents execution.
- Restart before dispatch.
- Restart after uncertain transmission.
- Lost startup acknowledgement.
- Crash after process creation but before identity recording.
- Recovery with matching PID and creation time.
- PID reuse.
- Process disappearance without terminal evidence.
- Recovery with trustworthy terminal evidence.
- Concurrent incompatible operation requests.
- Incompatible diagnostics while reconciliation remains pending.
- History clearing with unresolved records.
- Repeated restart reconciliation without duplicate execution.
- No automatic retry or forced termination.

## 5. V-24 — Nonblocking desktop request handling

**Priority: P2 — Mandatory**

Primary files:

- `src/Vergil.Desktop/MainWindow.xaml.cs`
- `src/Vergil.Desktop/Services/WebViewHostSecurity.cs`

### Problem

Several WebView actions execute synchronous work on the WPF dispatcher thread.

The original special-case dispatch logic relies on raw JSON substring matching.

### Required correction

- Parse and validate each incoming request through the existing trusted bridge boundary.
- Dispatch using validated, typed action identifiers.
- Move potentially blocking database, IPC, filesystem, provider, and discovery operations off the UI thread.
- Keep native dialogs and WebView interactions on the appropriate UI dispatcher.
- Preserve mandatory native mutation authorization and operation-scoped UAC.
- Bound background concurrency.
- Preserve ordering and exclusivity for state-changing requests.
- Prevent duplicate execution caused by concurrent requests.
- Implement safe cancellation and shutdown behavior.
- Prevent late results from accessing disposed UI components.
- Preserve existing origin, payload, navigation, and action-allowlist protections.

Do not simply wrap the entire bridge in unrestricted Task.Run calls.

### Required regression tests

- Slow provider does not block unrelated UI dispatch work.
- Invalid requests cannot reach background handlers.
- Typed routing does not rely on substring matching.
- Native confirmation uses the appropriate dispatcher.
- Concurrent mutating requests are safely serialized or rejected.
- Pending work is safely cancelled or drained on shutdown.
- Late responses after disposal are handled safely.

Distinguish automated dispatcher tests from actual WPF responsiveness measurements.

## 6. V-26 — Truthful and transactional exports

**Priority: P2 — Mandatory**

Primary components:

- SqlitePersistenceStore.
- WebViewHostSecurity.
- Existing export contracts and user-facing messages.

### Problem

A failed database query may be represented as an empty successful export.

Existing export files may be overwritten despite an unsuccessful source query.

Export limits may truncate results without explicit disclosure.

### Required correction

- Distinguish successful empty results from query failures.
- Represent export success, failure, cancellation, and truncation explicitly.
- Preserve existing destination files when source queries fail.
- Generate export content successfully before replacing a destination.
- Use an appropriate atomic replacement strategy with safe temporary-file cleanup.
- Report actual exported record counts.
- Disclose truncation and applicable limits.
- Preserve existing CSV, TXT, and HTML escaping and encoding protections.
- Report success only after destination writing or replacement succeeds.

Do not add unrelated export formats or telemetry features.

### Required regression tests

- Successful empty export.
- Database query failure.
- Existing destination preserved on failure.
- Destination write failure.
- Successful replacement.
- Truncated export accurately disclosed.
- Temporary-file cleanup.
- Existing escaping protections retained.

## 7. V-29 — Startup registration consistency

**Priority: P2 — Mandatory**

Primary files:

- `src/Vergil.Infrastructure/Settings/WindowsStartupRegistrar.cs`
- `src/Vergil.Desktop/Services/WebViewHostSecurity.cs`
- Relevant settings persistence components.

### Problem

The Windows startup registry entry and the persisted application setting may diverge if either side fails.

A registry entry using the expected value name is not necessarily owned by VERGIL.

### Required correction

- Verify startup-entry ownership using the expected application target and arguments.
- Never overwrite or remove unrelated registry entries.
- Preserve the standard-user HKCU startup model.
- Define consistent behavior when registration succeeds but settings persistence fails, and vice versa.
- Implement safe compensation or reconciliation where necessary.
- Do not blindly restore a registry value if it changed independently during the operation.
- Detect and report startup-state discrepancies after restart.
- Do not display successful activation when the requested state was not established.
- Surface unresolved failures rather than hiding them.

### Required regression tests

- Enable and disable success.
- Registry registration failure.
- Settings persistence failure.
- Compensation failure.
- Existing unrelated value with the same name.
- Unexpected registry modification during compensation.
- Restart with mismatched registry and settings state.
- Existing correctly owned startup entry.

Use injected registry providers or isolated test fixtures.

Do not modify the real Windows startup configuration during testing.

## 8. Implementation constraints

Preserve the architecture and safety controls established by Task 011A.

- No real SFC, DISM, CHKDSK, or Windows servicing operations.
- No real Defender actions.
- No antivirus configuration changes.
- No arbitrary command execution.
- No kernel drivers.
- No forced termination of servicing processes.
- No real user-data deletion.
- No installation or uninstallation.
- No release packaging.
- No unrelated features or architectural redesign.
- No Git commit, push, tag, or publication.
- No weakening of existing legitimate regression tests.

Prefer targeted, maintainable changes using existing dependencies.

Any database schema migration must be non-destructive, versioned, and tested against existing schema versions.

Do not silently reset databases to resolve migration problems.

## 9. Verification requirements

Run the full managed regression suite and all applicable frontend, native, and PowerShell validation suites.

Previous reported baseline:

- Managed xUnit: 225 passed.
- Native C++: 128 passed.
- PowerShell 7.5: 53 passed.
- Windows PowerShell 5.1: 53 passed.
- Frontend typecheck and production build: passed.

Preserve previous regression coverage.

Record exact commands, environment, passed/failed/skipped counts, warnings, errors, and suites not rerun.

Distinguish:

- Unit tests.
- Mocked failure injection.
- Actual SQLite integration tests.
- Actual Windows API tests.
- Unexecuted elevated integration tests.

Do not report compilation or mocked behavior as proof of end-to-end reliability.

## 10. Required implementation report

Provide a concise report in the conversation, not an additional repository document.

For each finding report:

- Root cause.
- Implemented correction.
- Changed files and exact source locations.
- New regression tests.
- Executed verification.
- Remaining limitations.
- Proposed status.

For V-15, additionally provide the persistence and reconciliation state-transition model, including interruption boundaries and how uncertainty is preserved.

Summarize test results and final working-tree status.

Do not declare independently verified or accepted status.

## 11. Stopping condition

Complete Task 011B only.

Leave all changes uncommitted.

Do not begin Task 011C.

Do not perform another comprehensive project audit.

The release decision remains NO-GO.

Proceed with implementation and reproducible regression testing.