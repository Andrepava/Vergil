# Task 011F — Recycle Bin Outcome Correctness

## Baseline

- Project: VERGIL 0.1.0-alpha.
- Branch: `main`.
- Expected HEAD: `eb414e7`.
- Expected working tree: clean.
- Tasks 011A–011E and their corrective iterations are consolidated.
- Release status: NO-GO.

## Objective

Correct exclusively the residual Recycle Bin outcome-classification issue identified during Task 011C-R5 review.

Reference:

`docs/prompts/antigravity/011C-R5_recycle_bin_functional_restoration.md`

Do not reopen the original maintenance audit or any other remediation group.

## Observed defect

The existing implementation may classify an `E_UNEXPECTED` result from `SHEmptyRecycleBinW`, followed by a successful post-operation query reporting zero items, as `AlreadyEmpty` / `Skipped`.

A generic Shell failure followed by an empty Recycle Bin observation does not establish that the Recycle Bin was already empty before execution.

The post-operation observation establishes only the observed state after execution, not the cause or timing of that state.

## Required correction

- Inspect the directly affected Recycle Bin execution and outcome-classification logic.
- Do not interpret `E_UNEXPECTED` as proof that the Recycle Bin was already empty.
- Distinguish the Shell execution result from the independently observed post-operation state.
- Preserve the original HRESULT and any available post-operation evidence.
- Use an existing conservative failure or indeterminate outcome where appropriate.
- Do not report successful deletion, confirmed cancellation, or an already-empty initial state without sufficient evidence.
- Do not fabricate deleted-item counts or reclaimed-byte metrics.
- Preserve legitimate successful, cancelled, failed, and already-empty outcomes where supported by evidence.
- Maintain accurate English and Italian messages.

Prefer the smallest coherent correction compatible with the existing result contracts.

## Functional preservation

Preserve:

- Direct Recycle Bin emptying.
- Native Windows Shell confirmation.
- Explicit authorization of the live whole-bin scope.
- Standard-user execution.
- STA execution requirements.
- Native Recycle Bin opening as an alternative.
- Existing preview and post-operation observation behavior.

Do not disable direct emptying or introduce additional confirmation layers.

## Regression coverage

Add or update focused tests covering:

1. `E_UNEXPECTED` followed by a verified empty Recycle Bin.
2. `E_UNEXPECTED` followed by a nonempty Recycle Bin.
3. `E_UNEXPECTED` followed by unavailable post-operation observation.
4. Existing successful execution.
5. Existing confirmed cancellation.
6. Existing legitimate already-empty classification, where independently supported.

Verify that no unsupported deletion metrics or success claims are produced.

Use synthetic fixtures or existing test seams.

Do not empty the actual user's Recycle Bin.

## Validation

- Run targeted Recycle Bin regression tests.
- Run the full managed regression suite once after the correction.
- Run frontend typecheck and affected behavioral tests only if frontend code or contracts change.
- Do not rebuild or retest unaffected deployment and native launcher components.

Report exact commands, results, and remaining limitations.

## Strict scope

Do not modify unrelated maintenance operations, telemetry, GPU identity, persistence, security, privilege boundaries, deployment, packaging, or architecture.

Do not introduce unnecessary abstractions or dependencies.

Do not perform a comprehensive repository audit.

Do not commit, push, package, install, or start Task 012.

## Completion report

Return a concise report in chat containing:

- Baseline HEAD.
- Exact changed files.
- Previous and corrected outcome semantics.
- Regression tests added or updated.
- Exact test commands and results.
- Remaining limitations.
- Confirmation that direct Recycle Bin functionality remains intact.
- Final working-tree status.

Do not save the implementation report in the repository.

Stop after completing this narrowly scoped correction.

Release status remains NO-GO.