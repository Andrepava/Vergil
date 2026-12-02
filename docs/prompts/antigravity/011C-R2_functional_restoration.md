# TASK 011C-R2 — Functional Restoration and Proportionate Safety

## 1. Owner decision and revised acceptance criteria

Project: VERGIL 0.1.0-alpha.

Branch: main.

Expected HEAD: `97993151de81647a32d39a663bb821a9c7a5f318`.

Preserve the existing uncommitted 011C and 011C-R1 changes.

Previous reported baseline: 311 managed tests passed, zero failures, zero skipped.

The project owner explicitly rejects the production withholding of direct WinGet updates and temporary-file cleanup introduced in Task 011C-R1.

VERGIL is an integrated hardware monitoring, diagnostic, and system maintenance application. It must not regress into a hardware monitoring dashboard with links to native Windows tools.

The revised safety principle is:

**VERGIL is responsible for the correctness, integrity, authorization, and declared scope of its operations. The user is responsible for informed decisions made within that scope.**

Absolute elimination of all risks associated with authorized user decisions or third-party software is not an achievable acceptance requirement.

Preserve meaningful functionality while preventing unauthorized actions, unintended system modifications, uncontrolled execution, and misleading results.

Do not disable existing functionality as a substitute for correcting its implementation.

Any remaining proposal to withhold functionality requires explicit project-owner approval.

## 2. Authorized scope

Restore production functionality for:

- Direct WinGet updates.
- Direct temporary-file cleanup.

Preserve the legitimate safety corrections introduced in 011C and 011C-R1.

Do not reopen V-07 or V-17.

Preserve R-011C-03 antivirus-state corrections.

Do not start Task 011D.

## 3. Restore production WinGet execution

Restore the existing selected-package update workflow through the production backend, host bridge, and frontend.

Preserve:

- Verified Microsoft App Installer executable identity.
- Exact package ID, source, and requested version.
- Explicit user confirmation.
- Fixed argument construction.
- Standard-user desktop execution.
- Durable update intent before dispatch.
- Process identity and available descendant tracking.
- Explicit pre-dispatch, post-dispatch, and uncertain-dispatch classifications.
- Propagation of process inspection and output observation failures.
- Durable unresolved-operation protection.
- Accurate reporting of observed package versions.

Remove production withholding gates introduced in R1.

Do not implement production functionality by enabling a test-only bypass.

### Normal execution

Use the documented WinGet execution contract and observable results.

When WinGet returns a confirmed terminal exit code, output collection succeeds, process observation is not known to be incomplete, no tracked installer descendants remain active or unverifiable, and required durable persistence succeeds, permit the corresponding terminal result.

Distinguish:

- WinGet-reported success.
- Observed installed package version.
- Confirmed failure.
- Restart required.
- Inconclusive or indeterminate outcome.

Do not represent successful WinGet execution as proof that every possible third-party installer side effect has been verified.

Do not substitute requested versions for observed versions.

A matching installed version is supporting evidence, not universal proof of installer completion.

### Interrupted or uncertain execution

On timeout, lost acknowledgement, incomplete process inspection, unexpected post-dispatch exception, or surviving installer activity:

- Stop the remaining update batch.
- Preserve the unresolved operation record.
- Block conflicting update execution.
- Never automatically retry.
- Never forcibly terminate WinGet or installer descendants.
- Clearly communicate the uncertainty and appropriate manual follow-up.

Reuse the existing read-only reconciliation mechanism.

Do not construct a universal installer monitoring system or require complete visibility into every Windows service or COM server.

If existing evidence cannot resolve a particular interrupted operation, retain the unresolved record and explain the limitation.

If an explicit user-assisted recovery mechanism is needed to prevent permanent feature lockout, propose the narrowest technically reasonable mechanism in the completion report for owner approval.

Do not silently clear unresolved records or fabricate terminal evidence.

Normal verified operations must remain available in production when no unresolved conflict exists.

## 4. Restore production temporary-file cleanup

Restore direct temporary-file deletion through the existing production workflow.

The objective is a controlled cleanup operation within verified current-user temporary storage, not automatic determination of whether every file has subjective value.

### Protected execution boundary

Retain:

- Strict verified LocalApplicationData\Temp scope.
- Rejection of arbitrary TEMP/TMP environment overrides.
- Canonical path containment.
- Reparse-point and junction protection.
- Hard-link protection.
- Protected system, executable, configuration, document, archive, and recovery-file exclusions.
- Minimum file age.
- Active and locked file exclusions.
- Exclusive handle-bound identity verification.
- Handle-bound deletion.
- Standard-user execution.
- No recursive directory deletion.
- Maximum 500 preview candidates per operation.

### Candidate classification and explicit selection

Restore a conservative candidate-discovery policy based on the existing temporary-artifact categories.

Treat temporary attributes, recognized cache locations, filename patterns, extensions, and content inspection as contextual indicators only.

Do not claim that these indicators prove a file has no personal value.

Retain meaningful exclusions for known personal and recovery formats.

Expose the complete candidate list, including:

- Relative path.
- File size.
- Last modification time.
- Candidate classification.
- Explicit selection control.

Candidates of uncertain value must not be automatically selected.

The user must be able to inspect and explicitly select eligible candidates.

Before execution, communicate that temporary locations may contain useful data and that permanent deletion is irreversible.

Require explicit confirmation of the selected file set.

The backend must independently validate candidate identifiers against the current approved preview.

Never trust arbitrary paths supplied by the frontend.

Never delete an unselected candidate, a newly discovered file, or a replacement file.

Never silently expand the approved deletion scope.

### Execution

Revalidate each selected candidate immediately before deletion, using the same verified exclusive file handle.

Recheck applicable eligibility, identity, containment, age, size, modification timestamp, attributes, and link count.

If any mandatory protection fails, skip the file.

Report actual successful deletions, skipped files, failures, and bytes removed.

Do not report estimated preview totals as actual deletion results.

Remove the unconditional production withholding and eligibility rejection introduced in R1.

Do not implement production functionality by enabling test-only eligibility overrides.

Retain native Windows Storage Settings as an optional complementary tool, not a replacement for VERGIL cleanup.

## 5. Preserve previous safety corrections

Maintain all valid 011C-R1 improvements concerning:

- Post-dispatch exception classification.
- Incomplete process observation.
- Corrupted persisted descendant evidence.
- Durable state-transition protection.
- Unknown antivirus product states.
- Prevention of Defender actions under conflicting evidence.
- Existing privilege and IPC boundaries.
- Persistence queue bounds.
- Existing native Windows tool allowlists.

Do not restore previously unsafe execution paths.

Do not introduce a new security or persistence architecture.

Prefer targeted modifications using existing components.

## 6. Regression tests

### WinGet

Test normal production-enabled execution using injected inert runners and isolated persistence.

Verify:

- Successful selected-package execution.
- Exact arguments and verified executable identity.
- Confirmed failure before dispatch.
- Post-dispatch exception.
- Timeout with a running inert process.
- Batch interruption.
- Unverifiable descendant evidence.
- Missing process identity.
- Observed version mismatch.
- Failed durable persistence.
- Restart with unresolved operations.
- No automatic retry or forced process termination.
- Production execution is enabled without test-only bypass flags.

### Temporary-file cleanup

Use isolated synthetic fixtures.

Verify:

- Production eligibility policy generates useful candidates.
- Explicitly selected eligible candidates are deleted.
- Unselected candidates remain untouched.
- Protected personal and recovery formats remain excluded.
- Plain-text files with temporary extensions are not silently selected.
- Arbitrary paths and fabricated candidate IDs are rejected.
- Newly created files after preview remain untouched.
- Replaced files are rejected.
- Changed eligibility is revalidated on the exclusive handle.
- Hard links and junctions remain protected.
- Locked and recent files remain excluded.
- Partial failure produces truthful statistics.
- Production deletion does not require test-only bypass flags.

Preserve existing regression coverage except assertions that explicitly require the now-rejected blanket production withholding.

Replace those assertions with behavioral tests for authorized execution and safety boundaries.

## 7. Restrictions

- No actual user temporary-directory cleanup.
- No real software installation or updates.
- No real Defender operations.
- No real Windows servicing operations.
- No forced installer termination.
- No arbitrary command execution.
- No elevated temporary-file deletion.
- No changes to unrelated functionality.
- No installation, packaging, commit, push, or tag.
- No Task 011D implementation.

## 8. Verification and stopping condition

Run targeted regression tests, full managed regression suite, frontend typecheck, and production build.

Report:

- Exact modified files and source locations.
- Restored production execution paths.
- Preserved safety protections.
- Remaining risks and limitations.
- Exact WinGet terminal and reconciliation criteria.
- Final cleanup selection and deletion policy.
- Tests added or adapted.
- Passed, failed, and skipped test counts.
- Final working-tree status.

Report any unresolved design decision requiring owner approval.

Do not create a separate implementation report document.

Do not claim independent acceptance or real-system validation.

Leave changes uncommitted.

Release decision remains NO-GO.

Stop after Task 011C-R2.