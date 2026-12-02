# Task 011C-R5 — Recycle Bin Functional Restoration

## 1. Baseline

- Project: VERGIL 0.1.0-alpha
- Branch: `main`
- Expected HEAD: `d046698`
- Expected working tree: clean
- Task 011C has been consolidated.
- Release status remains NO-GO.

## 2. Owner-authorized objective

Restore direct Recycle Bin emptying from VERGIL using the supported native Windows Shell operation and fresh native confirmation.

The project owner explicitly rejects unnecessary functional restrictions introduced solely to pursue theoretical zero risk.

VERGIL must remain a functional maintenance application, not merely a dashboard or a collection of shortcuts to Windows tools.

This task is a narrowly scoped functional restoration, not a reopening of the entire 011C audit.

## 3. Mandatory reference documents

Read the following documents, focusing exclusively on V-07 and applicable architectural constraints:

- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`
- `docs/SAFETY_GUARDRAILS.md`
- `docs/REQUIREMENTS.md`
- `docs/ARCHITECTURE.md`

V-07 explicitly permits native whole-bin confirmation with clearly defined live scope.

Implement that permitted alternative.

## 4. Implementation requirements

### R1 — Restore direct execution

Restore the ability to empty the current user's Recycle Bin directly from VERGIL through the supported Windows Shell API.

- Preserve standard-user execution.
- Preserve the existing read-only aggregate preview.
- Preserve the existing native Recycle Bin opening action as an optional alternative.
- Do not require the user to open File Explorer to perform the requested emptying operation.
- Do not introduce elevation, arbitrary filesystem deletion, or recursive deletion mechanisms.

### R2 — Explicit authorization of live scope

The preview is informational and must not be presented as a fixed inventory of the items that will be deleted.

Before execution, clearly explain that:

- The operation permanently empties the current live Recycle Bin.
- Contents may have changed since preview generation.
- Items added after the preview may also be removed.
- The operation is irreversible.

Require a fresh native Windows confirmation for the actual whole-bin operation.

Do not suppress the Windows Shell confirmation.

A frontend confirmation flag alone must not replace the required native confirmation.

### R3 — Accurate operation results

Use the documented native operation result and available post-operation observations to classify the outcome.

Distinguish successful completion, cancellation, failure, and indeterminate or partial outcomes where applicable.

- Never derive actual deletion counts or freed bytes from preview estimates.
- Never report zero deleted items solely because the original preview was empty.
- Never fabricate an exact deletion count or recovered space.
- Represent unavailable measurements explicitly.
- Preserve existing activity logging and persistence behavior.
- Do not report cancellation as successful completion.

### R4 — Interface consistency

Update the existing maintenance interface, operation metadata, and English/Italian translations as needed.

The primary Recycle Bin maintenance action must support direct emptying again.

Clearly distinguish:

- Estimated preview contents.
- Authorized live operation scope.
- Actual operation outcome.
- Opening the native Recycle Bin for individual inspection.

Preserve the current visual identity and component architecture.

## 5. Strict scope restrictions

Do not modify:

- WinGet execution, verification, or reconciliation.
- Temporary-file cleanup eligibility or execution.
- Defender functionality.
- Privilege architecture.
- IPC security policy.
- Unrelated persistence behavior.
- Hardware monitoring or diagnostics.
- Deployment or packaging.

Do not introduce a new Recycle Bin inventory subsystem, durable reconciliation framework, custom deletion engine, or unrelated abstraction.

Prefer the smallest supported implementation that satisfies V-07.

Do not disable or restrict existing functionality without explicit project-owner approval.

Do not perform speculative hardening or unrelated refactoring.

## 6. Required regression tests

Add or update targeted, version-controlled tests covering:

1. Direct Recycle Bin emptying remains available.
2. An empty preview followed by newly recycled items is handled through explicitly authorized live scope.
3. Changed contents with an unchanged item count do not produce false snapshot-based guarantees.
4. Native confirmation cannot be suppressed by the execution path.
5. Native cancellation does not produce a successful completion result.
6. Native failure or an indeterminate outcome is represented accurately.
7. Preview estimates are never reported as verified deletion measurements.
8. The native Recycle Bin opening alternative remains functional.
9. Existing temporary-file cleanup and WinGet functionality remain unaffected.

Use controlled fixtures and mocked native operations where appropriate.

Do not empty the project owner's real Recycle Bin during implementation or automated testing.

Actual destructive Windows integration testing is reserved for an explicitly authorized disposable environment.

Do not claim that mocked execution establishes actual Windows integration behavior.

## 7. Build and verification

Run:

- Relevant targeted regression tests.
- Full managed xUnit regression suite.
- Managed build.
- Frontend typecheck and build.

Run additional suites only if affected components require them.

Do not weaken existing tests merely to obtain passing results. Update assertions tied to the previous owner-rejected functional restriction where necessary, while preserving the original safety requirements.

## 8. Completion report

Return a concise implementation report in chat containing:

- Baseline HEAD.
- Exact changed files.
- Native API and confirmation behavior.
- Mapping of native outcomes to VERGIL operation results.
- Regression tests added or updated.
- Exact test commands and results.
- Remaining limitations.
- Working-tree status.

Report any concrete blocker instead of silently withholding the requested functionality.

Do not save the implementation report in the repository.

Do not commit, push, package, install, or start Task 011D.

Stop after completing this narrowly scoped task and return the report for review.

## 9. Definition of done

Direct Recycle Bin emptying is restored, the live whole-bin scope is explicitly authorized through native confirmation, and operation results do not misrepresent preview estimates as verified deletion evidence.

No unrelated functionality is removed or modified.

No further hardening is required unless a concrete defect prevents satisfaction of the original V-07 acceptance requirements.