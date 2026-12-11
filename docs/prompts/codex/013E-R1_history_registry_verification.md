# Task 013E-R1 — Targeted History and Registry Verification

## 1. Objective and baseline

Resolve the two reservations identified during the targeted code review of Task 013E.

Expected branch:

main

Expected HEAD:

2164becc0534c5adb23757f8b0799a772689c53b

Preserve the existing uncommitted Task 013E implementation, including both newly created source and test files.

All original Task 013E requirements remain binding.

Both reservations are verification gaps, not confirmed production defects.

Do not modify production code unless a concrete defect is established.

## 2. R-013E-01 — Restored GPU history consistency

Related finding: IV-012D-07.

Relevant production paths:

- SqlitePersistenceStore.LoadRecentHistoryPoints.
- TelemetryHistoryTracker.HydrateFromPersistedPoints.
- TelemetryHistoryTracker session-range queries.
- DashboardPage.tsx.
- TemperatureHistoryChart.tsx.

### Review observation

Restored legacy role measurements are assigned to explicit unverified-history:role: series.

The Dashboard constructs its displayed series from per-device historical points and legacy role statistics.

The existing managed fixture verifies history hydration, while the rendered Dashboard fixture verifies the persisted 24h range.

The combined restored-history and subsequent live-sampling path has not been explicitly demonstrated.

### Required verification

Trace the existing production path and construct a focused regression scenario containing:

- Restored legacy GPU role measurements.
- Restored verified history belonging to adapter A.
- Subsequent live observations belonging to replacement adapter B.
- Both adapters belonging to the same GPU role.
- A session-range history request.
- Rendering of the resulting Dashboard history.

Verify that:

- Legacy history remains explicitly identified as unverified.
- The same legacy population is not displayed twice under different series keys.
- Adapter A history is not attributed to adapter B.
- Live observations remain associated with their actual adapter.
- Graph points, labels, and associated statistics refer to the same measurement population.
- Missing observations remain gaps.
- Valid restored and live measurements remain accessible.

Reuse the existing managed and rendered Dashboard regression infrastructure.

If the current implementation satisfies these requirements, classify the reservation as REFUTED and retain the regression fixture without unnecessary production changes.

If a defect is reproduced, correct only its direct cause and verify the corrected behavior.

Preserve all Task 013D identity and Task 013E historical consistency guarantees.

## 3. R-013E-02 — Pending file deletion termination

Related finding: IV-012D-10.

Relevant production method:

DiagnosticsService.ClassifyPendingFileRenames.

### Review observation

PendingFileRenameOperations uses source/destination pairs, including an empty destination for deferred deletion.

The existing fixture covers deletion followed by rename, but does not explicitly cover deletion as the only or final operation.

The interaction between an empty destination and REG_MULTI_SZ termination requires focused verification.

### Required verification

Confirm the supported binary representation using authoritative Windows documentation or safe disposable evidence where necessary.

Reference:

https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-movefileexw

Add focused raw UTF-16 fixtures covering:

- A single deferred deletion.
- A rename followed by a deferred deletion.
- Multiple deferred deletions.
- A deletion followed by a rename.
- Valid empty registry data.
- A genuinely malformed or truncated source/destination sequence.

Distinguish documented or demonstrably valid termination formats from malformed data.

Do not assume that a particular NUL terminator count is required without supporting evidence.

Verify that legitimate deletion operations are recognized and counted correctly.

Verify that malformed data cannot be classified as confirmed absence.

Preserve independently confirmed pending-reboot findings and existing informational treatment of routine queued operations.

If the parser already behaves correctly, classify the reservation as REFUTED and add only the necessary regression fixtures.

If a defect is reproduced, implement the smallest evidence-supported correction.

Do not modify actual Windows servicing or pending-reboot registry values.

Do not schedule real file deletion operations.

Do not reboot.

## 4. Verification strategy

Do not repeat the original Task 013E investigation.

Do not reopen previously approved findings.

Run only the tests directly required for these two reservations and affected behavior.

Use the established MXC-compatible managed build and filtered test configuration.

Use freshly built artifacts.

Run the relevant rendered Dashboard and history tests.

Run the frontend production build if frontend production code changes.

Do not repeat the entire 45-test managed regression batch unless a concrete shared dependency justifies it.

Do not weaken existing regression assertions.

Run git diff --check and inspect the final working-tree status.

## 5. Final report

For each reservation, provide:

- CONFIRMED or REFUTED.
- Actual production source evidence.
- Regression scenario and assertions.
- Correction implemented, only if required.
- Modified and newly created files.
- Actual test and build results.
- Functional preservation evidence.
- Remaining verification limitations.

Explicitly state whether production code changes were necessary.

Distinguish unexecuted real-system acceptance from unresolved production defects.

State whether Task 013E is ready for targeted code review and owner-authorized consolidation.

## 6. Binding restrictions

Keep this intervention strictly limited to the two reservations.

Do not perform a new audit.

Do not introduce unrelated features or architectural changes.

Do not disable existing functionality.

Do not weaken security, persistence, or hardware identity guarantees.

Do not delete historical data.

Do not include credentials, personal identifiers, sensitive registry contents, or unnecessary machine-specific information in repository documentation or regression fixtures.

Preserve both Task 013E prompts.

Preserve the owner-managed untracked directories:

- Vergil Review/
- stitch/

Do not commit, push, package, install, or deploy.

Do not begin Task 013F.

Stop after returning the consolidated Task 013E-R1 report.

Global release status remains NO-GO.