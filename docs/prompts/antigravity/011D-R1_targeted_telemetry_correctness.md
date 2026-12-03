# Task 011D-R1 — Targeted Telemetry Correctness

## 1. Baseline

- Project: VERGIL 0.1.0-alpha
- Branch: `main`
- Expected HEAD: `a959cf6`
- Working tree: contains the uncommitted Task 011D implementation.
- Latest reported managed regression suite: 362 passed.
- Latest reported frontend behavioral suite: 7 passed.
- Release status: NO-GO.

Preserve all existing uncommitted 011D changes.

Do not reset, restore, discard, or independently commit the current implementation.

## 2. Objective

Correct four concrete issues identified during the targeted static review of Task 011D.

The overall 011D implementation remains the foundation for this correction.

This task does not authorize another comprehensive telemetry redesign, speculative security hardening, or functional restrictions.

Reference documents:

- `docs/prompts/antigravity/011D_telemetry_diagnostics.md`
- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`

## 3. Mandatory owner constraints

- Preserve existing application functionality.
- Correct demonstrated defects only.
- Prefer the smallest coherent correction.
- Do not introduce additional hardware drivers.
- Do not introduce unnecessary architectural abstractions or dependencies.
- Do not disable complete monitoring features because individual measurements or identities cannot be verified.
- Preserve established 011A, 011B, 011C, and 011C-R5 behavior.
- Do not pursue theoretical zero risk.

## 4. R1 — GPU identity and historical attribution

Related finding: V-19.

Priority: P2.

### Observed defect

`TelemetryPersistenceExtractor.BuildStableGpuHardwareId` permits LUID-based, unverified, and enumeration-derived identifiers to become persisted per-adapter history keys.

`GpuMonitor.BuildStableDeviceId` also permits enumeration-index fallback identities.

These identifiers can distinguish adapters during the current session but do not necessarily establish persistent physical device identity across restarts or hardware replacements.

### Required correction

- Explicitly distinguish verified persistent adapter identity from session-local identity.
- Preserve live monitoring and independent session history for adapters without verified persistent identity.
- Do not automatically associate historical records from previous sessions with an adapter identified only by an unverified LUID, enumeration index, display name, or role.
- Preserve persistent per-adapter history where sufficiently stable identity is established.
- Use consistent identity keys across inventory, live telemetry, session history, persistence, history queries, and frontend selection.
- Do not silently merge or reassign ambiguous historical records.
- Preserve existing legacy role-level history without presenting it as verified individual adapter history.

For session-local identities, either retain explicitly session-scoped persisted records or restrict cross-session association. Choose the simplest coherent solution compatible with the existing architecture.

Do not disable live GPU measurements or valid session charts.

Do not introduce a hardware fingerprinting subsystem.

### Required regression coverage

1. Verified persistent adapter identity retains its history across sessions.
2. An unverified LUID or enumeration index does not cause previous-session history to be attributed to replacement hardware.
3. Two identical adapters retain independent live and session histories.
4. Enumeration changes do not cross-attribute measurements.
5. Frontend selection uses identity keys consistent with the corresponding history source.
6. Existing legacy history remains preserved.

## 5. R2 — Partial multi-battery observation coverage

Related findings: V-20 and V-22.

Priority: P2.

### Observed defect

`BatteryMonitor.QueryAllBatteryIoctls` skips battery interfaces when opening the device, querying its tag, or obtaining its telemetry fails.

`BatteryMonitor.BuildTelemetry` subsequently uses the number of successfully returned readings to determine whether the system has one or multiple batteries.

`DiagnosticsService.EvaluateBatteryHealth` may therefore produce Passed when only one healthy battery was successfully observed on a system containing additional unreadable batteries.

Aggregate capacity, wear, and power measurements may also incorrectly represent only the successfully observed subset as the complete battery system.

### Required correction

- Distinguish detected battery interfaces from successfully observed battery measurements.
- Preserve explicit observation coverage when an individual battery cannot be queried.
- Distinguish incomplete enumeration from a confirmed complete enumeration where relevant.
- Preserve valid measurements from successfully observed batteries.
- Do not treat a partially observed multi-battery configuration as a verified single-battery configuration.
- Do not represent partial capacity or power aggregates as complete system-wide measurements.
- Keep valid system-wide GetSystemPowerStatus measurements available.
- Preserve relative-capacity semantics and compatible-operand ratio calculations.
- Ensure battery health returns Inconclusive when required battery health coverage is incomplete and no abnormal finding is confirmed.
- Preserve FindingsDetected when an observed battery has confirmed abnormal wear, even if another battery is unreadable.
- Preserve Passed for complete healthy observations.

Use the existing battery contracts and observation model wherever possible.

Do not introduce a new battery-management subsystem.

### Required regression coverage

1. Two detected batteries, one healthy and one unreadable: Inconclusive.
2. Two detected batteries, one abnormal and one unreadable: FindingsDetected.
3. Two detected batteries with complete healthy observations: Passed.
4. One confirmed battery with complete healthy observations: Passed.
5. Partial multi-battery coverage cannot produce misleading complete aggregate capacity, wear, or power values.
6. Valid system-wide charge and AC status remain available during partial coverage.
7. Existing absolute and relative battery unit tests remain valid.

Exercise observation failures at an appropriate acquisition boundary, rather than testing only a manually constructed final verdict.

## 6. R3 — NVMe MediaErrors precision disclosure

Related finding: V-11.

Priority: P3.

### Observed defect

The 128-bit NVMe MediaErrors counter is converted into a double during parsing and remains a double throughout transport and persistence.

The representation preserves magnitude and zero/nonzero classification but cannot guarantee exact integer precision for every valid 128-bit counter value.

### Required correction

- Preserve the existing typed MediaErrors propagation.
- Preserve correct zero/nonzero diagnostic interpretation.
- Do not present an approximate numeric representation as an exact integer count when precision is not guaranteed.
- Explicitly represent or disclose approximate precision for sufficiently large values wherever the counter is exposed as a numerical count.
- Ensure implementation documentation and completion reports accurately describe the actual numeric representation.

Prefer a minimal precision-awareness or presentation correction.

Do not introduce a SQLite schema migration, custom arbitrary-precision arithmetic system, or new persistence subsystem solely for this issue.

### Required regression coverage

1. Zero MediaErrors remains zero.
2. Ordinary nonzero counters retain correct diagnostic meaning.
3. A counter beyond the exact integer precision of double remains nonzero and is not represented as a guaranteed exact count.
4. A counter with a nonzero high 64-bit portion retains its warning semantics.

## 7. R4 — Preserve useful storage temperature findings

Related findings: V-11 and V-28.

Priority: Minor functional regression.

### Observed defect

Task 011D removes the previous diagnostic storage-temperature warning at 70 °C without replacing it with an appropriately qualified advisory.

Correcting unsupported universal hardware-limit claims does not require removing useful elevated-temperature observations.

### Required correction

- Preserve a useful elevated storage-temperature advisory within the existing diagnostic workflow.
- Clearly identify a generic or configurable threshold as an indicative advisory, not a verified device-specific failure limit.
- Do not classify a drive as failed solely because it exceeds a generic temperature threshold.
- Preserve verified device-reported thermal warnings, including applicable NVMe CriticalWarning evidence.
- Preserve configurable temperature notifications, cooldown, and hysteresis behavior.
- Avoid duplicate or contradictory temperature interpretations between diagnostics and notifications.

Reuse the existing threshold configuration where practical.

Do not introduce a hardware-specific thermal database or additional monitoring providers.

### Required regression coverage

1. Elevated temperature with no verified hardware-specific limit produces a useful advisory.
2. A generic threshold violation alone does not establish a hardware-critical condition.
3. Verified NVMe thermal warning evidence retains its appropriate severity.
4. Missing temperature data remains unavailable.
5. Existing temperature notification behavior remains functional.

## 8. Scope restrictions

Do not reopen or redesign:

- Privilege and IPC security architecture.
- Maintenance operations.
- Recycle Bin functionality.
- Temporary-file cleanup.
- WinGet installation and reconciliation.
- Defender functionality.
- Installer or release packaging.
- Unrelated telemetry collectors.
- Frontend architecture.

Do not perform a new comprehensive audit.

If a concrete implementation blocker is discovered within the four authorized corrections, report it explicitly.

Do not silently expand the remediation scope.

## 9. Validation

Add or update focused, version-controlled regression tests for the four corrections.

Run:

- Relevant targeted managed regression tests.
- Full managed xUnit suite.
- Managed build.
- Frontend typecheck and production build.
- Existing frontend behavioral regression suite.
- Additional targeted frontend tests if the changed behavior requires them.

Do not weaken existing tests merely to obtain passing results.

Distinguish synthetic fixtures from actual hardware observations.

Do not perform destructive maintenance operations or system-modifying integration tests.

Actual hardware acceptance remains within Task 013.

## 10. Completion report

Return a concise technical report in chat containing:

1. Baseline HEAD.
2. Per-correction implementation summary.
3. Exact changed files.
4. GPU identity and history-association semantics.
5. Battery discovery and observation-coverage semantics.
6. NVMe numeric precision handling.
7. Storage temperature advisory behavior.
8. Regression tests added or updated.
9. Exact build and test commands and results.
10. Remaining limitations.
11. Confirmation that existing functionality remains available.
12. Final working-tree status.

Do not save the implementation report in the repository.

Do not commit, push, package, install, or proceed to Task 011E.

## 11. Definition of done

The four identified issues are corrected through proportionate, reproducible changes.

Supported telemetry remains available.

Unverified GPU identities do not cause false cross-session attribution.

Partial battery observations cannot produce misleading complete-system health verdicts.

NVMe numeric precision is represented accurately.

Useful storage temperature advisories remain available without unsupported hardware-failure claims.

No unrelated functionality is removed or redesigned.

Stop after completing Task 011D-R1 and return the report for targeted review.