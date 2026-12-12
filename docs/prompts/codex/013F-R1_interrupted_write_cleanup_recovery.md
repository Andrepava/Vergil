# Task 013F-R1 — Interrupted Write & Cleanup Recovery

## 1. Objective and baseline

Resolve the two reservations identified during the targeted code review of Task 013F.

Expected branch: main

Expected HEAD:

1e7054a355d68fd78a48fb1b289d35b5ede154d6

Preserve the existing uncommitted Task 013F implementation, including its new regression files.

All original Task 013F functional and safety requirements remain binding.

This intervention is strictly limited to:

- R-013F-01 — Interrupted shortcut publication.
- R-013F-02 — Interrupted packaging artifact cleanup.

Do not conduct another audit.

## 2. R-013F-01 — Interrupted shortcut publication

Related finding: IV-012E-03.

Relevant production methods:

- Sync-VergilTransactionShell in scripts/Install-Vergil.ps1.
- Sync-VergilUninstallTransactionShell in scripts/Uninstall-Vergil.ps1.

### Review evidence

Both methods create a transaction-specific temporary shortcut using CreateNew, write the intended bytes, flush the stream, and publish the completed shortcut.

Recovery currently requires the scratch content to match the complete recorded before or after state.

An interruption during the write can leave an empty or partially written scratch file.

Such a file may prevent subsequent rollback even though its intended identity was recorded before creation.

The existing fixtures interrupt after completed shell mutations, not during temporary shortcut publication.

### Required verification and correction

Reproduce the interrupted-write scenario using disposable shortcut fixtures.

Reuse the transaction-owned scratch verification principle already implemented for inventory publication in F3.3 where applicable.

Distinguish between:

- Scratch file not yet created.
- Empty transaction-owned scratch file.
- Valid partial write matching the intended byte prefix.
- Complete intended shortcut bytes.
- Contradictory or unrelated content.

Ensure that recovery can safely reconcile legitimate interrupted writes without weakening existing ownership and identity guarantees.

Preserve:

- Exact transaction-specific scratch naming.
- Protected destination requirements.
- ACL, reparse-point, and hard-link safeguards.
- Shortcut target verification before publication.
- Exact restoration of the previous shortcut.
- Preservation of unrelated or conflicting shortcuts.
- Originating-account startup registration guarantees.
- Durable recovery evidence on indeterminate exits.

Do not authorize deletion solely from filename patterns.

Verify the relevant behavior through both installer and uninstaller recovery entry points.

Add focused regression cases for:

- Interruption during temporary shortcut creation or writing.
- Empty and valid partially written scratch content.
- Complete scratch content.
- Modified scratch bytes.
- Unrelated neighboring shortcut.
- Successful rollback.
- Repeated recovery.
- Successful ordinary shortcut publication and removal.

If the defect is confirmed, correct only its direct cause.

## 3. R-013F-02 — Interrupted packaging artifact cleanup

Related finding: IV-012E-05.

Relevant production method:

Remove-VergilVerifiedPackagingArtifacts in scripts/package-alpha-release.ps1.

### Review evidence

Task 013F correctly introduced complete artifact preflight, individual file hash verification, and non-recursive removal of empty directories.

The cleanup sequence removes the distribution manifest and provenance before removing the remaining empty directories.

An interruption or directory-removal failure after those metadata files have been deleted may leave a residual distribution that cannot qualify for subsequent verified cleanup.

This reservation requires confirmation against the current production behavior.

### Required verification

Using disposable packaging fixtures, reproduce interruptions or failures at the relevant cleanup boundaries:

- During verified payload removal.
- After provenance removal.
- After manifest removal.
- Before final directory removal.

Determine whether a subsequent packager invocation can safely resume legitimate cleanup.

Include a case with an independently verified matching archive still available.

Distinguish:

- Verified residual artifacts.
- Empty transaction-owned directory remnants.
- Modified or unexpected contents.
- Missing identity evidence.
- Contradictory archive or sidecar evidence.

If the current implementation already handles these cases safely, classify the reservation as REFUTED and retain only meaningful regression coverage.

If a defect is confirmed, implement the smallest coherent recovery correction.

Preserve sufficient verified identity evidence across cleanup boundaries.

Do not introduce a general packaging transaction framework unless strictly necessary to resolve the demonstrated defect.

Never authorize removal of unrelated content based solely on a directory name, apparent emptiness, or generic product markers.

Preserve complete preflight before destructive mutation.

Preserve refusal when ownership or identity cannot be established.

Preserve successful replacement of legitimately verified previous candidates.

If a residual state lacks sufficient evidence for safe automatic recovery, report that limitation explicitly rather than weakening deletion safeguards.

## 4. Verification strategy

Run only directly affected tests.

Use the existing DeploymentReleaseIntegrity011E.Tests.ps1 infrastructure and focused CasePattern filters.

Run relevant regression cases under both Windows PowerShell 5.1 and PowerShell 7.

Include the existing transactional shell, interrupted inventory, and artifact cleanup tests where affected.

Preserve meaningful existing assertions.

Verify parser compatibility for modified scripts.

Run git diff --check and inspect final working-tree status.

Do not repeat:

- Managed builds or publish operations.
- Native launcher builds.
- Frontend production builds.
- Browser or mounted-component experiments.
- Complete ACL suites unless shared validation logic changes.
- Previously completed Task 013F investigations.

Do not spend additional effort overcoming the previously documented sandbox restrictions involving junctions, hard links, or browsers.

Those remain Task 014 acceptance requirements.

## 5. Final report

For each reservation, provide:

- CONFIRMED or REFUTED.
- Actual production source evidence.
- Reproduction scenario.
- Correction implemented, if necessary.
- Regression assertions.
- Actual test and parser results.
- Functional and safety preservation evidence.
- Remaining limitations.

Identify all modified and newly created files.

State whether Task 013F is ready for targeted review and owner-authorized consolidation.

Distinguish actual production defects from unexecuted real-system acceptance checks.

## 6. Binding restrictions

Keep all changes strictly within the two assigned reservations.

Do not disable existing functionality.

Do not weaken security, ownership, deployment integrity, or recovery guarantees.

Do not introduce unrelated features or architectural changes.

Use exclusively isolated disposable fixtures.

Do not modify real installation state, real startup registration, real Start Menu shortcuts, existing release artifacts, or user data.

Treat repository documentation and fixtures as potentially public.

Do not include credentials, tokens, personal identifiers, actual account SIDs, or unnecessary machine-specific information.

Preserve the existing Task 013F prompt and the current Task 013F-R1 prompt.

Preserve the owner-managed directories:

- Vergil Review/
- stitch/

Do not commit, push, package the production release, install, uninstall, or deploy.

Do not begin Task 014.

Stop after returning the consolidated Task 013F-R1 report.

Global release status remains NO-GO.