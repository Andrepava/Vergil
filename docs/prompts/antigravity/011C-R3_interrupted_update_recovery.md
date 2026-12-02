# TASK 011C-R3 — Interrupted Update Recovery

## 1. Baseline and owner approval

Project: VERGIL 0.1.0-alpha.

Branch: main.

Expected HEAD: `97993151de81647a32d39a663bb821a9c7a5f318`.

Preserve all existing uncommitted 011C, 011C-R1, and 011C-R2 changes.

Previous reported verification:

- Full managed regression suite: 311 passed.
- Targeted 011C regression suites: 28 passed.
- Managed build: zero warnings and errors.
- Frontend typecheck and production build: passed.

The project owner explicitly approves a narrowly scoped, user-confirmed recovery mechanism for interrupted WinGet operations.

Direct WinGet updates and direct temporary-file cleanup must remain enabled in production.

## 2. Objective

Prevent a single interrupted WinGet operation from permanently disabling subsequent software updates within VERGIL.

Provide a controlled recovery mechanism without claiming that the interrupted update completed successfully.

Reuse the existing reconciliation, persistence, process inspection, host bridge, and confirmation infrastructure.

Do not introduce a new architectural subsystem.

## 3. Recovery eligibility

Introduce an explicit user-facing action:

**Acknowledge and Clear Interrupted Update Lock**

The recovery action must:

- Apply only to an existing unresolved WinGet operation.
- Be unavailable while a WinGet update batch is actively executing.
- Require fresh backend reconciliation immediately before authorization.
- Reject recovery while any correlated root or descendant process remains active.
- Reject recovery while any known live correlated process remains inaccessible or unverifiable.
- Preserve PID-reuse protection.
- Never rely on cached frontend eligibility alone.
- Never use an observed matching package version as proof that an interrupted installer has finished.
- Serialize recovery against concurrent update execution and reconciliation.

Missing process identity or corrupted historical process evidence must not be interpreted as confirmed process absence.

For these cases, permit user-assisted recovery after a positively established Windows reboot subsequent to the interrupted execution, provided no known conflicting installer activity remains.

Reuse supported Windows boot-session evidence or equivalent reliable OS information. Do not rely solely on application restart or elapsed wall-clock time.

Never initiate an automatic reboot.

If reboot evidence cannot be established reliably, retain the lock and explain the reason.

Do not attempt to build a universal Windows installer detection system.

## 4. Explicit user confirmation

The recovery interface must clearly explain:

- The previous update was interrupted or its outcome could not be established.
- The package may have been fully updated, partially updated, or left unchanged.
- Clearing the lock does not repair, complete, roll back, or retry the previous update.
- The user must verify that the previous installer is no longer running.
- Windows may still require a restart or manual installer follow-up.
- Recovery permits subsequent user-authorized update operations.

Require explicit confirmation through the existing trusted desktop confirmation mechanism for this state-changing operation.

Include the affected package identity and operation identifier in the confirmation context.

Do not treat a frontend checkbox alone as sufficient authorization.

Do not require unnecessary typed phrases or additional confirmation screens.

## 5. Durable recovery state

Introduce a distinct terminal reconciliation state:

`UserAcknowledgedLockCleared`

Requirements:

- Never classify this state as Completed.
- Never fabricate an installer exit code.
- Never fabricate an observed installed version.
- Preserve the original operation identity and available interruption evidence.
- Record the recovery timestamp and reason.
- Record whether Windows reboot evidence was required and established.
- Preserve the distinction between installer outcome and recovery outcome.
- Commit the terminal recovery state durably to SQLite before releasing operation protection.
- If durable persistence fails, retain the unresolved protection.
- Record a truthful activity-log event.
- Ensure activity-log write failures are observable through existing persistence failure reporting.
- Prevent stale transitions from overwriting the terminal recovery record.

The durable recovery record is the authoritative evidence of lock removal.

Do not introduce distributed transactions or a new persistence mechanism.

After successful recovery, allow subsequent explicitly authorized updates through the existing production workflow.

Never automatically resume or retry the interrupted package or batch.

## 6. Backend and frontend integration

Use the existing typed host bridge and bounded dispatcher infrastructure.

Requirements:

- Fixed allowlisted recovery action.
- Strict payload validation.
- Exact unresolved operation correlation.
- Existing native confirmation and authorization boundaries.
- Backend eligibility enforcement independent of frontend state.
- Protection against duplicate and concurrent recovery requests.
- Clear English and Italian messages.
- Visible recovery eligibility and rejection reasons.
- Refresh update state after successful recovery.

Avoid unrelated UI redesign.

## 7. Targeted regression tests

Use isolated SQLite databases, injected process and boot-session evidence, and inert processes where applicable.

Verify:

1. Successful user-authorized recovery when tracked processes are confirmed inactive.
2. Recovery rejected while the original WinGet process is active.
3. Recovery rejected while a tracked installer descendant is active.
4. Recovery rejected when a known live process cannot be verified.
5. Missing or corrupted process identity without confirmed subsequent Windows reboot preserves the lock.
6. Confirmed subsequent Windows reboot permits eligible user-assisted recovery.
7. Application restart alone does not satisfy the reboot requirement.
8. User cancellation leaves the lock unchanged.
9. Durable recovery persistence failure leaves the lock unchanged.
10. Concurrent update and recovery requests cannot bypass protection.
11. Recovered records are never reported as Completed.
12. Subsequent authorized updates become available after successful durable recovery.
13. No automatic retry, installer termination, or reboot occurs.
14. Unauthorized, fabricated, or stale operation identifiers are rejected.

Prefer parameterized tests where appropriate.

Preserve legitimate existing regression coverage.

## 8. Scope restrictions

- Do not reopen V-07, V-17, V-18, or V-27.
- Do not modify the restored temporary-file cleanup workflow.
- Do not disable direct WinGet updates.
- Do not weaken existing process inspection or persistence protections.
- No arbitrary command execution.
- No real software installation or updates.
- No real antivirus or servicing operations.
- No forced process termination.
- No real user-file deletion.
- No automatic reboot.
- No architectural redesign.
- No installation, packaging, commit, push, or tag.
- No Task 011D implementation.

If an unrelated issue is discovered, report it without modifying unrelated components.

## 9. Verification and stopping condition

Run:

- Targeted interrupted-update recovery tests.
- Full managed xUnit regression suite.
- Frontend typecheck and production build.

Run native or PowerShell suites only if affected.

Provide a concise completion report in the conversation containing:

- Implemented recovery behavior.
- Exact modified files and source locations.
- Recovery eligibility and rejection conditions.
- Windows reboot evidence mechanism.
- Durable state-transition behavior.
- Tests added or adapted.
- Exact verification commands and results.
- Remaining limitations.
- Final working-tree status.

Do not create a separate implementation report document.

Do not perform another comprehensive project audit.

Leave all changes uncommitted.

Stop after Task 011C-R3.

Release decision remains NO-GO.