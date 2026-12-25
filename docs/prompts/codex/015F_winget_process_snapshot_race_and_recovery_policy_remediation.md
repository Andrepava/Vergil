# VERGIL — Task 015F
## Process snapshot race investigation and recovery policy remediation

### Baseline

- Repository: VERGIL
- Branch: main
- Expected HEAD: daae17857db54c63cf07182cc80d6e1232b349dc
- Installed acceptance candidate: 0.1.1-alpha
- Previous published release: v0.1.0-alpha
- Managed Release regression baseline: 549 passing tests
- Preserve Tasks 015A through 015E and all existing investigation evidence.

### Live acceptance evidence

The 0.1.1-alpha candidate was successfully built, packaged,
verified and installed as an upgrade from 0.1.0-alpha.

The original database and settings were preserved byte-for-byte
before application launch. SQLite migration from schema 8 to 9
completed successfully.

The first live WinGet batch successfully updated:

- LibreOffice 26.8.3.1 -> 26.8.4.1
- Obsidian 1.12.7 -> 1.15.1

Automatic sequential continuation worked correctly.

Final summary:
- Verified: 2
- Failed: 0
- Skipped: 0
- Inconclusive: 0
- Pending reconciliation: 0
- Withheld: 0

However, a subsequent 18-package batch stopped on its first
package:

Package: Anysphere.Cursor
Installed version: 3.35.19
Target version: 3.36.4
Operation ID: f131f05df1e44dfbde5ac1423d7994f
Duration: approximately 43.5 seconds
WinGet exit code: 0
WinGet output: Installation successful ("Installazione riuscita")

Relevant diagnostic:

"Candidate descendant PID 13592 changed during enumeration."

The observation also recorded CursorUserSetup-x64-3.36.4.exe,
its temporary setup executable, conhost.exe and icacls.exe
during installer execution.

VERGIL persisted incomplete process-tree observation, entered
PendingReconciliation and withheld the remaining 17 packages.

Recovery now requires a verified Windows reboot.

No explicit Windows restart requirement was reported by WinGet.

Avast also repeated its previous suspicious-file detection.
The owner configured an antivirus exception during this
functional acceptance session. Antivirus compatibility remains
unresolved and outside this task's scope.

### Primary objective

Make normal Windows installer process churn compatible with
reliable sequential WinGet batch execution.

A successfully terminating installer must not unnecessarily
require Windows to restart merely because a transient process
observation anomaly occurred.

Do not confuse an actual installer restart requirement with
VERGIL's recovery reboot requirement caused by incomplete
historical process evidence.

### Phase 1 — Evidence-driven investigation

Inspect the current committed implementation, focusing on:

- SoftwareUpdateReconciliation.cs
- SecurityUpdateService.cs
- Existing 015C native observation regressions
- Existing R3/R4 durable recovery regressions

Locate the exact condition producing:

"Candidate descendant PID ... changed during enumeration."

Investigate the relationship between:

- The timestamp recorded before snapshot acquisition.
- Actual snapshot acquisition timing.
- Process creation FILETIME.
- Processes created during snapshot acquisition.
- PID reuse between snapshot acquisition and native inspection.
- Native process handle retention and creation identity.
- Snapshot enumeration and wall-clock precision.
- Durable propagation of incomplete observation.

Specific hypothesis:

A legitimate process may be created after the pre-snapshot
timestamp but before Windows captures the process snapshot.
Such a process may incorrectly be classified as having changed
identity during enumeration.

Treat this as a hypothesis, not an established root cause.

Determine whether the live Cursor finding can be reproduced
with deterministic regression coverage.

Do not simply move the timestamp check after enumeration,
remove the identity guard or assume that a missing process
means installation completion.

### Phase 2 — Targeted remediation

Implement the smallest justified correction if the underlying
defect is demonstrated.

The corrected observation policy must distinguish:

1. Legitimate process creation during snapshot acquisition.
2. Actual PID reuse or replacement.
3. Transient observation inconsistency that can be resolved
   through trustworthy additional native evidence.
4. Persistent uncertainty that cannot be safely resolved.
5. Active installer processes and descendants.
6. Confirmed terminal execution.

Use bounded verification where appropriate.

Additional verification must observe processes only.
It must not retry the installation.

Preserve process identity verification, native handle lifetime,
descendant traversal and durable evidence integrity.

Do not permanently record a transient contradiction as
irrecoverable observation uncertainty if trustworthy evidence
has already resolved that contradiction.

Conversely, do not erase genuinely incomplete historical
evidence merely because a later snapshot shows no active PID.

### Phase 3 — Recovery and batch behavior

Required behavior:

- Verified successful terminal installation: continue.
- Deferrable Windows restart requirement: aggregate and continue.
- Safe terminal installation with an unverified target version:
  report inconclusive and continue as permitted by Task 015D.
- Transient observation inconsistency: perform bounded
  read-only verification within the same Windows boot.
- Confirmed active installer: wait or retain protection.
- Genuine unresolved installation or process-tree uncertainty:
  retain protection and stop when safe continuation cannot
  be established.
- Required prerequisite restart or restart already initiated:
  stop when continuation is not safe.
- End of batch: present a single consolidated report and
  accumulated deferrable restart requirements.

Do not make Windows reboot the default answer to a recoverable
observation race.

Preserve the distinction between historical uncertainty and
current installer activity.

Do not automatically resume interrupted installation batches
after application restart, Windows reboot or startup.

Unstarted packages must remain accurately identified as
withheld, not running or failed.

Any subsequent updates require fresh package discovery,
validation and explicit user authorization.

### Safety invariants

Preserve:

- Task 015C process termination verification.
- Task 015D restart classification and batch reporting.
- Task 015D-R1 SQLite restart disposition persistence.
- R3/R4 durable uncertainty guarantees.
- Exclusive incompatible-operation protection.
- Standard-user WinGet execution.
- Exact package, source and version selection.
- Package pin enforcement.
- Trusted native recovery authorization.
- Fresh backend recovery eligibility checks.

Do not introduce:

- Forced process termination.
- Automatic installation retries or reboots.
- Silent installation or forced upgrade flags.
- Hash or signature verification bypasses.
- Global exceptions for installer executable names.
- Unconditional removal of durable update locks.
- Blind trust in exit code 0 or success output.
- Antivirus exclusions or detection evasion.

### Regression requirements

Add targeted tests for:

- Legitimate descendant creation during snapshot acquisition.
- Real PID replacement during enumeration.
- Descendant disappearance without trustworthy identity.
- Recoverable transient process observation inconsistency.
- Persistent unverifiable process state.
- Active or inaccessible installer descendants.
- Confirmed termination after bounded rechecking.
- Durable preservation of genuinely unresolved evidence.
- Same-boot recovery when and only when supported by
  sufficient trustworthy evidence.
- Continued sequential execution following resolved
  transient observation anomalies.
- Preservation of accumulated restart requirements.
- Correct withheld-package accounting on batch interruption.

Preserve and run existing safety regressions without weakening
their assertions.

Run the full managed Release suite twice with normal test
parallelism, following the 015E-B reliability requirement.

Run frontend validation only if frontend code is modified.

### Scope and resource constraints

This is targeted maintenance of an educational alpha.

Avoid unrelated refactoring, architecture replacement,
dependency upgrades and repeated repository-wide investigations.

If safe remediation cannot be justified by the evidence,
stop and report the blocker instead of weakening the policy
or generating speculative fixes.

Do not perform live WinGet upgrades or modify the installed
VERGIL instance.

Do not stage, commit, push, tag, package or release.

### Required deliverables

Provide:

1. Verified baseline.
2. Confirmed root cause, or clearly identified uncertainty.
3. Explanation of the minimal remediation.
4. Modified files.
5. Preserved safety invariants.
6. Actual regression results.
7. Remaining limitations.
8. Final Git status.

IMPLEMENTATION COMPLETE — REVIEW REQUIRED