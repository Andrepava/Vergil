# Task 011E-R2 — Packaging Exit Code & Recovery Identity

## 1. Baseline

- Project: VERGIL 0.1.0-alpha.
- Branch: `main`.
- Expected HEAD: `f0e4bad`.
- Working tree: contains the uncommitted 011E and 011E-R1 implementations.
- Release status: NO-GO.

Latest reported regression results:

- PowerShell 7: 75 passed.
- Windows PowerShell 5.1: 75 passed.
- Frontend behavioral tests: 18 passed.
- Managed xUnit: 368 passed (carried forward from 011E).
- Native C++: 128 passed (carried forward from 011E).

Preserve all existing changes.

Do not reset, restore, discard, commit, or push the current implementation.

## 2. Objective

Resolve the two concrete issues remaining after the cumulative static review of 011E and 011E-R1:

1. Incorrect PowerShell handling of npm process output and exit codes.
2. Insufficient binding between recovered installation content and the installation identity expected by the deployment transaction.

Reference documents:

- `docs/prompts/antigravity/011E_deployment_release_integrity.md`
- `docs/prompts/antigravity/011E-R1_deployment_recovery_release_provenance.md`
- `docs/audits/001_findings_assessment.md` — V-01 and V-09 only.

This is a targeted corrective task.

Do not perform another comprehensive deployment audit.

## 3. R1 — Native process output and exit-code isolation

Related finding: V-01 (P1).

Affected file:

`scripts/package-alpha-release.ps1`

### Observed defect

The npm execution wrapper contains logic equivalent to:

```powershell
& npm @NpmArgs
return $LASTEXITCODE
```

PowerShell functions emit success-stream output in addition to explicitly returned values.

When npm produces standard output, the caller may receive a collection containing process output and the exit code rather than a single numeric exit code.

Consequently, a successful `npm ci` or `npm run build` may be incorrectly treated as a failed operation.

The existing regression runner returns only scalar exit codes and does not reproduce this behavior.

### Required correction

- Ensure the native npm execution wrapper returns exactly one numeric exit code.
- Route process output separately from the returned exit code.
- Preserve useful build and dependency-restoration logs.
- Capture the actual process exit code immediately after execution.
- Correctly handle process launch failures.
- Preserve termination on genuine dependency-restoration or frontend-build failures.
- Preserve the required `npm ci` followed by `npm run build` sequence.
- Inspect other directly related native-process wrappers in the packaging script for the same concrete defect.
- Correct equivalent occurrences only where they affect the release workflow.

Do not suppress genuine errors or replace real exit-code checks with assumptions.

Preserve source-revision verification, clean-build behavior, manifest generation, and archive verification.

### Required regression coverage

1. A successful native process emits multiple standard-output lines and exits with code zero.
2. A failed native process emits output and exits with a nonzero code.
3. The wrapper returns exactly one numeric exit code in both cases.
4. Successful dependency restoration proceeds to the frontend build.
5. Failed dependency restoration prevents the frontend build.
6. Frontend build failures prevent successful packaging completion.
7. Process launch failure is correctly reported.

Exercise the actual production wrapper behavior using a harmless native-process fixture where practical.

A mocked runner returning only scalar integers is insufficient to demonstrate correction of this defect.

Validate compatibility with Windows PowerShell 5.1 and PowerShell 7.

## 4. R2 — Transaction-bound installation identity during recovery

Related finding: V-09 (P1).

Affected files:

- `scripts/Install-Vergil.ps1`
- `scripts/Uninstall-Vergil.ps1`
- Directly related deployment regression tests.

### Observed defect

When recovering an interrupted transaction with a recorded previous installation, an existing target directory and an absent backup can lead to the result:

`VerifiedIntactPreviousInstallation`

The target is checked for installation integrity, but its content inventory is not explicitly compared against the previously recorded installation inventory associated with that transaction.

A valid VERGIL installation is not necessarily the specific installation that should have been restored.

This distinction is especially important when previous and replacement installations share the same release version.

### Required correction

Use the existing durable stage and backup inventory sidecars as transaction-specific reference evidence.

Ensure that recovery distinguishes:

- The expected previous installation.
- The expected replacement installation.
- An unrelated or indeterminate installation state.

For an uncommitted upgrade:

- Verify that the backup, when present, matches the expected previous installation before treating it as the recoverable previous state.
- Verify that the restored target matches the expected previous installation before reporting successful restoration.
- If the backup is absent but the target exists, do not report `VerifiedIntactPreviousInstallation` solely because the target has a valid internal inventory.
- Require transaction-specific evidence that the target corresponds to the expected previous installation.

For a committed install or upgrade:

- Verify that the target matches the expected replacement inventory before deleting the remaining recoverable backup.
- Preserve the backup and journal if target identity or complete integrity cannot be established.

For interrupted uninstall:

- Preserve the recorded previous-content identity.
- Preserve the distinction between an originally complete installation and an originally incomplete but identifiable installation.
- Do not claim that missing or changed content has been restored when the restored state differs from the recorded previous state.

Use normalized relative paths and recorded SHA-256 hashes for identity comparison.

Do not rely solely on:

- Product ID.
- Installation path.
- Release version.
- Presence of core executables.
- A self-consistent internal inventory.

Two different builds with the same version must remain distinguishable.

Preserve existing support for explicitly authorized legacy installation handling.

If required transaction-specific evidence is missing, malformed, contradictory, or unavailable, preserve the journal and recoverable content rather than making an unsupported recovery-success claim.

### Transaction inventory constraints

- Preserve existing trusted-owner and ACL checks.
- Preserve exact transaction-path containment.
- Associate expected inventory evidence with the correct transaction and directory role.
- Do not silently substitute an internal inventory for contradictory transaction-specific evidence.
- Preserve the `CompleteIntegrity` versus `OwnershipOnly` distinction.
- Preserve safe cleanup of partially deleted committed backups.
- Preserve unexpected-content refusal.
- Preserve the shared deployment lock.

Prefer a small comparison helper and targeted call-site corrections.

Do not introduce a new transaction framework, database, or installation identity subsystem.

### Required regression coverage

1. Interrupted upgrade with valid previous target and absent backup.
2. Interrupted upgrade with absent backup and a valid replacement installation occupying the target path.
3. Previous and replacement installations have the same version but different content hashes.
4. Backup contains a different internally valid installation than the expected previous installation.
5. Restored target matches the expected previous inventory.
6. Committed replacement matches the expected stage inventory and permits verified backup cleanup.
7. Committed target is internally valid but differs from the expected replacement inventory; backup and journal are preserved.
8. Missing or invalid transaction inventory evidence prevents unsupported recovery-success reporting.
9. Interrupted uninstall preserves the expected previous-content identity, including an originally incomplete installation.
10. Installer and uninstaller apply equivalent recovery decisions.

Existing partial-cleanup, journal-preservation, rollback, and unexpected-content tests must continue to pass.

Use disposable controlled fixtures only.

## 5. Strict scope restrictions

Do not reopen previously accepted 011E-R1 corrections concerning:

- General installation ownership semantics.
- Modal accessibility.
- SQLite documentation.
- Unused PowerShell variables.

Do not reopen Tasks 011A–011D.

Do not modify application monitoring, diagnostics, maintenance, security, persistence, or privilege functionality.

The Recycle Bin `E_UNEXPECTED` reporting correction remains a separate pending task.

The GPU persistent-identity collision concern remains assigned to independent verification 012D.

Do not introduce new dependencies, unnecessary abstractions, speculative hardening, or optional refactoring.

## 6. Resource discipline

- Inspect only affected functions, consumers, and relevant regression tests.
- Reuse existing test infrastructure.
- Run targeted tests during implementation.
- Run one final applicable PowerShell regression cycle under each supported PowerShell environment, unless failures require another execution.
- Do not rebuild or retest unaffected application components.

Do not sacrifice correctness to reduce computational consumption.

## 7. Validation

Run:

- Updated deployment and packaging regression tests under Windows PowerShell 5.1.
- Updated deployment and packaging regression tests under PowerShell 7.
- Existing ACL equivalence tests under both PowerShell environments.
- PowerShell parser validation for modified scripts.

Managed, native, and frontend regression results may be carried forward if their code, configuration, and relevant inputs remain unchanged.

Clearly distinguish carried-forward results from newly executed tests.

Do not weaken existing regression assertions.

Do not install, upgrade, uninstall, or perform destructive tests against the actual user's installation.

Do not generate a final release package from the uncommitted working tree.

## 8. Completion report

Return one concise report in chat containing:

1. Baseline HEAD.
2. Exact changed files.
3. Native-process output and exit-code correction.
4. Transaction-bound identity comparison semantics.
5. Recovery decisions for previous, replacement, and indeterminate installations.
6. Regression tests added or updated.
7. Exact commands and results.
8. Carried-forward test results.
9. Remaining limitations or blockers.
10. Confirmation of existing functionality preservation.
11. Final working-tree status.

Do not save the implementation report in the repository.

Do not commit, push, package, install, uninstall, or start Task 012.

## 9. Definition of done

Successful npm execution cannot be misclassified because of emitted process output.

Actual process failures remain correctly detected.

Recovery cannot claim restoration of the previous installation merely because a different internally valid VERGIL installation exists.

Committed replacement identity is verified before removing recoverable previous content.

Indeterminate recovery preserves the journal and recoverable content.

Both corrections are demonstrated by targeted regression evidence.

No unrelated functionality is modified.

Stop after returning the implementation report.

Release status remains NO-GO.