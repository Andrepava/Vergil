# VERGIL — Task 015F-R1: Temporal Lineage Filtering Verification and Conditional Remediation

## Context

Task 015F has passed 567 automated tests. Independent review identified one potential functional finding (015F-F01, P2).

The finding is not yet confirmed.

## Objective

Determine whether a snapshot candidate that is provably outside the original installer's temporal lineage can incorrectly mark process-tree observation as incomplete when its subsequent handle probe fails.

## Phase A — Investigation and reproduction

Inspect:

- `src/Vergil.Infrastructure/Security/SoftwareUpdateReconciliation.cs`
- `tests/Vergil.Tests/WinGetProcessObservation015FTests.cs`
- Relevant existing process observation and durable recovery tests.

Review the ordering of:

1. Snapshot creation identity validation.
2. Handle probing.
3. Observation uncertainty classification.
4. Temporal lineage and PID reuse guards.

Construct deterministic regression tests covering a candidate whose snapshot creation time places it unambiguously outside the verified original parent's lifetime, with the following probe outcomes:

- Access denied.
- Process disappearance.
- Snapshot-to-handle identity mismatch.

Include positive controls demonstrating that equivalent failures affecting temporally relevant descendants continue to propagate uncertainty.

Run these tests against the current implementation before changing production code.

## Decision gate

### Finding not confirmed

If all regression tests pass:

- Do not modify production code.
- Retain the regression tests if they provide meaningful additional coverage.
- Explain why the current implementation is correct.
- Report 015F-F01 as NOT CONFIRMED.

### Finding confirmed

If any regression test demonstrates unjustified observation uncertainty:

- Record the failing test and exact root cause.
- Apply the smallest necessary production correction.
- Ensure that candidates conclusively excluded by trusted temporal lineage evidence cannot contaminate observation uncertainty through irrelevant handle probe failures.
- Preserve conservative handling whenever temporal identity or lineage cannot be established conclusively.
- Verify that the regression tests fail before the correction and pass afterwards.

## Mandatory invariants

Preserve:

- Exact snapshot-to-handle creation identity correlation.
- PID reuse protection.
- Existing temporal boundary semantics, including equal-timestamp cases.
- Pinned process handle lifetime guarantees.
- Traversal of surviving descendants.
- Conservative treatment of genuinely inaccessible or unverifiable descendants.
- Persistent incomplete-observation evidence.
- Existing reboot and recovery authorization requirements.
- Existing sequential WinGet batch continuation policy.

Do not weaken safety checks to obtain passing tests.

## Scope restrictions

- No unrelated refactoring.
- No changes to the native snapshot parser or P/Invoke declarations.
- No changes to persistence schemas, recovery policy or frontend.
- No changes to packaging or deployment scripts.
- No installations, packaging or live software updates.
- No modifications to antivirus settings.
- No relocation of workspace artifacts.
- No Git staging, commits or pushes.
- Preserve all existing uncommitted Task 015F changes.

## Validation

1. Execute targeted regression tests.
2. Execute the complete existing automated test suite.
3. Run `git diff --check`.
4. Inspect the cumulative diff for unrelated modifications.

## Deliverables

Archive this prompt at:

`docs/prompts/codex/015F-R1_temporal_lineage_filtering_verification.md`

Provide a final report including:

- Finding verdict: CONFIRMED or NOT CONFIRMED.
- Root cause analysis.
- Pre-remediation regression results.
- Production changes, if any.
- Post-remediation regression results.
- Full test suite results.
- Preserved safety invariants.
- Modified and newly created files.
- Remaining limitations or uncertainties.

Stop after validation and reporting.

Independent review is required before committing or packaging.

Minimize unnecessary token consumption and do not expand the authorized scope.
