# Task 011E-R1 — Deployment Recovery & Release Provenance

## 1. Baseline

- Project: VERGIL 0.1.0-alpha.
- Branch: `main`.
- Expected HEAD: `f0e4bad`.
- Working tree: contains the uncommitted Task 011E implementation.
- Release status: NO-GO.

Latest reported regression results:

- Managed xUnit: 368 passed.
- Native C++: 128 passed.
- PowerShell 7: 70 passed.
- Windows PowerShell 5.1: 70 passed.
- Frontend behavioral tests: 17 passed.

Preserve all existing uncommitted changes.

Do not reset, restore, discard, or independently commit the current implementation.

## 2. Objective

Correct only the six issues identified during the targeted static review of Task 011E.

Reference documents:

- `docs/prompts/antigravity/011E_deployment_release_integrity.md`
- `docs/audits/001_findings_assessment.md` — Group E.
- `docs/audits/001_remediation_plan.md` — Task 011E.

This is a narrowly scoped corrective task, not a new deployment audit.

## 3. Resource constraints

The remaining weekly Gemini High quota is limited.

- Inspect only the directly affected functions, consumers, and tests.
- Do not reread the entire repository or repeat the original audit.
- Reuse the implementation and regression infrastructure introduced by 011E.
- Prefer small, coherent corrections.
- Do not introduce optional improvements.
- Run targeted tests during implementation.
- Run each applicable affected regression suite once after completing the corrections, unless failures require another execution.
- Do not rebuild unaffected native or managed components unnecessarily.
- Keep the final report concise.

Resource constraints do not authorize bypassing mandatory safety requirements.

## 4. R1 — Separate ownership verification from complete installation integrity

Related findings: V-08 and V-09, P1.

Affected files:

- `scripts/Install-Vergil.ps1`
- `scripts/Uninstall-Vergil.ps1`
- `tests/PowerShell/DeploymentReleaseIntegrity011E.Tests.ps1`

### Observed defect

`Test-VergilInstalledContentOwnership` and `Test-VergilUninstallContentOwnership` verify hashes for files actually present.

Although core executables are explicitly required, other inventory-declared files can be absent while the functions still return `Verified = $true`.

This is insufficient when the caller claims that a staged, committed, or restored installation has been completely verified.

### Required correction

Distinguish:

1. Ownership of existing content.
2. Complete integrity of an installation.

Complete installation verification must require:

- Every declared file to exist.
- Every declared file to match its recorded SHA-256 hash.
- No unexpected files or directories.
- Existing filesystem, ACL, ownership, and path-boundary checks to succeed.

Apply complete verification wherever the implementation claims:

- Successful staging.
- Successful installation or upgrade.
- Integrity of the previous recoverable installation.
- Successful rollback.
- Successful restoration during recovery.
- Verified committed installation.

A partially missing installation must not be reported as a completely verified installation.

Where appropriate, ownership-only verification may remain available for safe removal of known residual application content.

Do not unnecessarily prevent removal of an incomplete installation when every remaining object can still be established as VERGIL-owned.

Preserve unexpected-content refusal and existing user-data retention guarantees.

Do not introduce a new inventory format unless strictly necessary.

### Required regression coverage

- Complete valid installation passes integrity verification.
- Missing non-core DLL fails complete integrity verification.
- Missing frontend asset fails complete integrity verification.
- Modified declared file is rejected.
- Unexpected file remains protected.
- Incomplete restored installation cannot produce verified rollback success.
- Safe handling of partially missing but identifiable installation content.

## 5. R2 — Equivalent and recoverable deployment transaction handling

Related finding: V-09, P1.

Affected functions:

- `Invoke-VergilDeploymentRecoveryCore`
- `Invoke-VergilUninstallRecoveryCore`
- Directly related transaction, rollback, and transient-directory cleanup functions.

### Observed defects

Installer and uninstaller consume the same durable transaction journal but do not apply equivalent recovery conditions.

The uninstaller can report `CleanedInterruptedTransaction` and remove the journal without establishing that the previous installation remains available.

Some uninstaller recovery branches also remove failed or staging directories without applying equivalent ownership and filesystem validation.

### Required correction

Ensure equivalent recovery semantics regardless of whether recovery is initiated through the installer or uninstaller.

At minimum:

- Validate supported transaction operations and phases consistently.
- Validate canonical transaction paths consistently.
- Verify the expected installation state before claiming recovery success.
- If a previous installation was recorded but neither the target nor backup exists, report an indeterminate state and preserve the journal.
- When the backup is absent but the previous target remains, verify the expected previous installation before reporting recovery success.
- For committed installation or upgrade transactions, verify the committed target before deleting the remaining recoverable backup.
- For committed uninstall transactions, verify the expected removal state without deleting unrelated content.
- Preserve the only recoverable verified installation whenever restoration is incomplete or indeterminate.
- Apply consistent filesystem, ownership, ACL, and transaction-boundary validation before deleting staging, failed, or backup directories.
- Do not treat a matching directory-name prefix alone as sufficient authorization for destructive cleanup.
- Preserve unexpected content or refuse cleanup when ownership cannot be established.
- Keep the durable journal whenever required recovery or cleanup remains unresolved.

Ensure that interrupted cleanup remains recoverable even when a previous recursive removal has already deleted some verified files.

Distinguish incomplete cleanup from incomplete installation restoration.

Do not incorrectly require a partially deleted, committed-cleanup backup to satisfy complete installation integrity if its remaining contents can still be safely verified for removal.

Ensure that successful transaction commitment is recorded durably before subsequent cleanup, and that failures writing the commit record cannot produce contradictory rollback or committed-state reporting.

Retain the existing shared deployment lock and journal architecture.

A small shared helper or equivalent narrowly scoped correction is acceptable if needed to eliminate divergent recovery behavior.

Do not introduce a generic transaction framework.

### Required regression coverage

- Interrupted upgrade recovered through the installer.
- Interrupted upgrade recovered through the uninstaller.
- Interrupted uninstall recovered through either supported recovery entry point.
- Previous installation recorded but both target and backup missing.
- Backup absent while a valid previous target remains.
- Committed upgrade with missing or incomplete target and recoverable backup.
- Unsafe or unexpected content in transient directories.
- Interrupted rollback retains recoverable state.
- Partial post-commit backup cleanup followed by successful safe recovery.
- Journal-write failure at the commitment boundary.
- Existing concurrent deployment lock behavior preserved.

Use disposable fixtures only.

Do not execute deployment operations against the actual installed application or real user data.

## 6. R3 — Frontend dependency provenance

Related finding: V-01, P1.

Affected file:

- `scripts/package-alpha-release.ps1`

### Observed defect

A clean Git working tree does not establish that the ignored `node_modules` directory corresponds to `package-lock.json`.

Building directly with `npm run build` can therefore use stale or locally modified frontend dependencies.

### Required correction

- Restore frontend dependencies using `npm ci` from the committed lockfile before the release frontend build.
- Require successful dependency restoration before proceeding.
- Preserve existing clean frontend output handling.
- Record the actual relevant Node.js and npm versions.
- Preserve dependency-version reporting.
- Revalidate the source revision and working-tree cleanliness before finalizing a release candidate.
- Reject a changed source revision or newly dirty tracked/untracked release inputs.
- Preserve the existing clean-build, managed provenance, native rebuild, manifest, and ZIP verification mechanisms.

Do not introduce a new CI/CD system or dependency-management architecture.

### Required regression coverage

- Release build requires lockfile-based dependency restoration.
- Failed dependency restoration prevents release completion.
- Stale frontend dependency state is not accepted as verified build input.
- Source revision changed during packaging is rejected.
- Newly dirty release inputs are rejected.

Use focused fixtures or existing process-execution test seams.

Do not generate a final release archive from the uncommitted working tree.

## 7. R4 — Modal focus restoration

Related finding: V-31, P3.

Affected file:

- `src/vergil-ui/src/components/AccessibleModalDialog.tsx`

Inspect the directly related accessibility helper and tests only.

### Observed defect

The effect responsible for initial focus and focus restoration also depends on `disableDismiss`.

Changing the busy state while a dialog remains open can rerun effect cleanup and initialization, potentially replacing the original trigger reference.

### Required correction

- Associate original-trigger capture, initial focus, and focus restoration with the dialog's actual open/close lifecycle.
- Allow dismissal behavior to follow the current `disableDismiss` value without resetting the dialog focus lifecycle.
- Preserve keyboard focus trapping.
- Preserve non-destructive initial focus.
- Preserve Escape cancellation restrictions while an operation is busy.
- Restore focus to the appropriate original trigger after closure.
- Preserve current visual styling and confirmation semantics.

### Required regression coverage

- Dialog opens from an external trigger.
- Busy state changes while the dialog remains open.
- Busy state prevents dismissal where required.
- Focus lifecycle is not reinitialized merely because busy state changes.
- Dialog closure restores focus to the original appropriate trigger.
- Existing keyboard and localization behavior remains intact.

Do not redesign the accessibility implementation.

Live packaged WebView2 verification remains deferred to Task 013.

## 8. R5 — SQLite documentation accuracy

Related finding: V-30, P3.

The README still references SQLite schema v5.

Verify the current authoritative schema version in `SqlitePersistenceStore.cs`, expected to be v7 following earlier remediation.

Correct the outdated documentation references in the affected release documentation.

Do not modify the SQLite implementation, schema, migration logic, or persistence architecture.

## 9. R6 — Unused PowerShell test variable

Affected file:

`tests/PowerShell/DeploymentReleaseIntegrity011E.Tests.ps1`

PSScriptAnalyzer reports:

`PSUseDeclaredVarsMoreThanAssignments`

The variable `$rollbackMsg` receives the result of an existing `Assert-Throws` call but is never used.

Remove the unused assignment while preserving:

- Execution of `Assert-Throws`.
- Existing exception-message verification.
- Existing assertions on restored installation content.

Do not remove or weaken the regression test.

Do not initiate a repository-wide lint cleanup.

## 10. Explicit exclusions

Do not reopen:

- Tasks 011A, 011B, 011C, or 011D.
- Hardware monitoring or telemetry.
- GPU persistent identity.
- Recycle Bin functionality or E_UNEXPECTED classification.
- Temporary-file cleanup.
- WinGet.
- Defender.
- SQLite implementation.
- Privilege and IPC architecture.
- Unrelated frontend components.
- Third-party licensing investigations beyond existing documented limitations.

Preserve all previously consolidated functionality.

Do not introduce new dependencies, unnecessary abstractions, optional refactoring, or additional functionality restrictions.

## 11. Validation

Run the directly affected regression suites:

- Updated `DeploymentReleaseIntegrity011E.Tests.ps1` under PowerShell 7.
- Updated `DeploymentReleaseIntegrity011E.Tests.ps1` under Windows PowerShell 5.1.
- Existing ACL equivalence tests under both supported PowerShell environments.
- Frontend typecheck.
- Frontend production build.
- Existing and updated 011D/011E frontend behavioral tests.
- PSScriptAnalyzer verification of the corrected unused-variable warning, if the analyzer is available.

Managed xUnit and native launcher regression results may be carried forward from 011E if their implementation, configuration, and relevant build inputs remain unchanged.

Explicitly identify carried-forward results as not rerun during R1.

If managed or native components are modified, run the applicable affected build and regression suites.

Distinguish fixture-based tests from actual elevated deployment and packaged WebView2 observations.

Do not weaken existing tests.

Do not perform destructive or privileged integration testing against the actual user's installation.

## 12. Completion report

Return one concise report in chat containing:

1. Baseline HEAD.
2. Exact changed files.
3. Correction summary for R1–R6.
4. Ownership versus complete-integrity semantics.
5. Recovery behavior and journal preservation guarantees.
6. Frontend dependency restoration and source-revision verification.
7. Modal focus lifecycle behavior.
8. Regression tests added or updated.
9. Exact commands and results.
10. Tests carried forward rather than rerun.
11. Remaining limitations and blockers.
12. Confirmation that previously consolidated functionality remains intact.
13. Final working-tree status.

Do not save the implementation report in the repository.

Do not commit, push, package, install, uninstall, or start Task 012.

## 13. Definition of done and mandatory stop

Incomplete installations cannot be reported as completely verified.

Installer and uninstaller recovery apply equivalent safety and success conditions.

Unresolved recovery preserves the journal and recoverable verified content.

Release frontend dependencies are restored from the committed lockfile.

Release source provenance remains valid through packaging finalization.

Modal busy-state changes do not corrupt focus restoration.

Documentation and the unused-variable warning are corrected.

Targeted regression evidence demonstrates the corrections.

No unrelated subsystem is modified.

Stop after returning the implementation report.

Release status remains NO-GO.