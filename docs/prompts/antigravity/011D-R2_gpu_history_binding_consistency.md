# Task 011D-R2 — GPU History Binding Consistency

## 1. Baseline

- Project: VERGIL 0.1.0-alpha
- Branch: `main`
- Expected HEAD: `a959cf6`
- Working tree: contains the uncommitted Task 011D and 011D-R1 implementations.
- Latest reported managed regression suite: 366 passed, 0 failed, 0 skipped.
- Latest reported frontend behavioral suite: 8 passed.
- Release status: NO-GO.

Preserve all existing uncommitted changes.

Do not reset, restore, discard, or independently commit the current implementation.

## 2. Objective

Resolve only the two remaining GPU history consistency issues identified during the cumulative static review of 011D and 011D-R1.

This is a minimal corrective task, not another telemetry redesign or comprehensive remediation cycle.

Reference documents:

- `docs/prompts/antigravity/011D_telemetry_diagnostics.md`
- `docs/prompts/antigravity/011D-R1_targeted_telemetry_correctness.md`
- `docs/audits/001_findings_assessment.md` — V-19 and V-25 only.

## 3. R1 — GPU identity continuity and canonical history keys

Related finding: V-19.

### Observed issue

The current implementation distinguishes persistent GPU identities from session-local identities.

However, `GpuMonitor` can promote a session-local adapter identifier to a persistent identifier when advanced provider identity information becomes available during the session.

This can fragment the history of the same physical adapter across different keys.

Additionally, `TelemetryPersistenceExtractor.TryBuildVerifiedPersistentGpuHardwareId` independently reconstructs persistent identifiers, creating a potential inconsistency with the canonical identifier assigned by the monitoring layer.

### Required correction

- Preserve continuous, independent in-session history for the same reliably associated GPU.
- Prevent identity enrichment from unnecessarily splitting an adapter's existing session history.
- Ensure that inventory, live telemetry, session history, persistence, history queries, and frontend selection use consistent identity semantics.
- Do not independently reconstruct incompatible persistent keys in downstream consumers.
- Distinguish session identity from verified persistent identity where necessary, using the existing architecture.
- Preserve the exclusion of unverified session-local identifiers from cross-session physical-adapter attribution.
- Preserve verified persistent history across application restarts.
- Do not merge historical records based solely on display name, adapter role, vendor, or enumeration index.
- Preserve the separation of ambiguous legacy role-level history.
- Preserve live monitoring and session history when persistent identity cannot be established.

Choose the smallest coherent implementation.

A stable session identifier with separate optional persistent identity metadata is an acceptable approach, but do not introduce a new identity-management subsystem.

Do not migrate or merge historical records unless their association is reliably established.

### Required regression coverage

1. A GPU initially has only a session-local identity, then receives verified advanced-provider identity information.
2. Earlier and later valid measurements remain accessible as continuous session history for that same adapter.
3. Two identical adapters retain independent histories.
4. Disabling or re-enabling Advanced Monitoring does not unnecessarily fragment the history of a reliably associated adapter.
5. The persistence layer and history consumers use consistent canonical persistent keys.
6. Unverified adapters cannot inherit unrelated previous-session history.
7. Verified persistent adapters retain valid historical association across sessions.

## 4. R2 — Selected-range statistics isolation

Related finding: V-25.

### Observed issue

The frontend GPU history binding contains fallback logic equivalent to:

```typescript
const adapterTempStats =
    rangeStats[adapterTempStatKey]
    ?? sessionStats[adapterTempStatKey]
    ?? null;
```

This can select session statistics when statistics for the requested historical range are unavailable.

Inspect both `resolveSelectedGpuBinding` and the actual consuming components to establish whether the fallback reaches the rendered interface.

### Required correction

- Statistics presented for a selected historical range must originate from that range.
- Do not silently substitute session statistics when selected-range statistics are missing.
- Preserve session statistics when the interface explicitly requests or labels session statistics.
- Preserve current live telemetry independently of historical-range availability.
- Preserve legitimately empty, unavailable, loading, and failed range states.
- Preserve request correlation and stale-response rejection implemented in 011D.
- Preserve existing `Current` and `LastKnownValue` semantics.
- Apply consistent behavior to the affected GPU temperature and utilization statistics.
- Inspect the directly affected chart and statistics consumers for the same fallback behavior.

If the existing consumer already prevents a misleading fallback in a particular path, retain that behavior and demonstrate it with a targeted regression test rather than rewriting the component.

Do not redesign the frontend history architecture.

### Required regression coverage

1. A selected persisted range has no adapter statistics while session statistics exist.
2. A failed historical request does not display session statistics as historical results.
3. A legitimately empty historical range remains empty.
4. A valid selected-range response displays its own statistics.
5. Explicit session statistics remain available in their appropriate context.
6. Live GPU telemetry remains visible independently of historical-range availability.
7. Existing out-of-order response and rapid range-switching tests continue to pass.

Exercise the actual binding logic and its relevant consumer behavior, not merely source-string assertions.

## 5. Strict scope restrictions

Do not modify or reopen:

- NVMe health parsing or precision disclosure.
- Battery measurement units or observation coverage.
- Fan telemetry.
- SFC classification.
- Registry diagnostics.
- Storage temperature advisories.
- Thermal notification severity, cooldown, or hysteresis.
- Privilege architecture.
- Maintenance operations.
- Recycle Bin functionality.
- Temporary-file cleanup.
- WinGet execution or reconciliation.
- Defender functionality.
- Deployment or packaging.

Do not introduce:

- New hardware drivers.
- New persistence architecture.
- Unnecessary SQLite schema migrations.
- New external dependencies.
- Speculative hardening.
- Unrelated refactoring.
- Additional functionality restrictions.

Preserve all existing valid monitoring capabilities.

If an implementation blocker genuinely requires expanding the task, report it explicitly instead of silently expanding the scope.

## 6. Validation

Add or update only the targeted regression tests necessary to demonstrate the two corrections.

Run:

- Relevant targeted managed regression tests.
- Full managed xUnit regression suite.
- Managed build.
- Frontend typecheck.
- Frontend production build.
- Existing and updated frontend behavioral tests.

Do not weaken existing regression assertions.

Distinguish synthetic fixtures from actual hardware observations.

Do not execute destructive or system-modifying integration tests.

Actual hardware acceptance remains within Task 013.

## 7. Completion report

Return a concise technical report in chat containing:

1. Baseline HEAD.
2. Exact changed files.
3. GPU session and persistent identity semantics.
4. Behavior when advanced identity information becomes available during a session.
5. Canonical key consistency across affected layers.
6. Selected-range statistics behavior.
7. Regression tests added or updated.
8. Exact build and test commands and results.
9. Remaining limitations.
10. Confirmation that previously consolidated functionality remains intact.
11. Final working-tree status.

Do not save the implementation report in the repository.

Do not commit, push, package, install, or start Task 011E.

## 8. Definition of done

GPU identity enrichment does not unnecessarily fragment valid session history.

Persistent and session-local identities remain correctly separated.

Historical statistics cannot silently originate from a different selected range.

Existing live monitoring, valid historical telemetry, and all previously consolidated functionality remain available.

Both corrections are demonstrated by targeted regression tests.

No unrelated subsystem is modified or redesigned.

Stop after completing Task 011D-R2 and return the report for targeted review.