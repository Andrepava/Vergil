# Task 012D — Focused Independent Telemetry & Diagnostics Verification

## 1. Baseline

- Project: VERGIL 0.1.0-alpha.
- Branch: `main`.
- Expected HEAD: `6abe53e8aacab71b75ea3c23e40a08ab8e8765e2`.
- Tasks 011A–011F are consolidated.
- Tasks 012A–012C are complete, with findings awaiting final remediation.
- Release status: NO-GO.

Verify the audited revision and working-tree status.

Existing untracked Codex prompt documents are permitted.

Do not modify the audited source revision.

## 2. Objective

Independently verify the original Telemetry & Diagnostics findings assigned to 011D, including corrective iterations 011D-R1 and 011D-R2.

The objective is a functional, reasonably safe, usable alpha release with trustworthy hardware measurements and diagnostic results.

Prioritize defects that can realistically cause:

- Incorrect hardware identification.
- Incorrect physical measurements or units.
- Misleading diagnostic conclusions.
- Contaminated or incorrectly attributed historical data.
- Unsupported hardware health warnings.
- Broken essential monitoring functionality.

The objective is not exhaustive hardware compatibility, theoretical perfection, or architectural redesign.

## 3. Authoritative references

Read the relevant sections of:

- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`

Verify the exact original requirements and acceptance criteria assigned to:

- V-11 — NVMe health evidence propagation and interpretation.
- V-19 — GPU identity and independent device histories.
- V-20 — Battery capacity, rate units, and aggregation.
- V-21 — Actual versus desired fan speed.
- V-22 — Diagnostic observation coverage.
- V-23 — Localized SFC output classification.
- V-25 — Historical data freshness and request correlation.
- V-28 — Contextual thermal notification severity.

Read the relevant 011D, 011D-R1, and 011D-R2 prompts only where necessary.

Previous implementation reports and approvals are not independent correctness evidence.

## 4. Verification scope

### A. NVMe health — V-11

Trace relevant NVMe health evidence from acquisition through privileged transport, monitoring, diagnostics, notifications, and persistence.

Verify:

- Preservation of CriticalWarning, AvailableSpare, AvailableSpareThreshold, MediaErrors, and PercentageUsed.
- Correct distinction between media errors and unrelated read-error metrics.
- Correct treatment of PercentageUsed values exceeding 100.
- Interpretation of available spare against the reported controller threshold.
- Accurate representation of partial and unavailable health evidence.
- Absence of unsupported healthy or passed diagnostic conclusions.
- Preservation of physically meaningful measurement semantics.

Do not require support for every storage controller or vendor-specific extension.

### B. GPU identity and history — V-19

Verify:

- Stable device identity throughout a monitoring session.
- Appropriate separation of session identity and verified persistent hardware identity.
- Independent telemetry histories for multiple adapters.
- Correct handling of identically named GPUs and multiple adapters sharing the same vendor or role.
- Appropriate handling of ambiguous or unverified identities.
- Correct frontend binding between the selected physical adapter and its historical data.
- No silent fallback to another adapter's history.

#### Mandatory existing reservation

During the 011D-R2 review, a specific residual identity-collision concern was identified.

The discovery path appears to detect duplicate candidate persistent IDs, while downstream identity reconstruction may independently derive the same persistent ID from raw inventory metadata.

This could allow two adapters to contribute telemetry to the same persistent history despite an earlier discovery-time collision decision.

Inspect the directly relevant paths in:

- `GpuMonitor.cs`
- `HardwareInventory.cs`
- `TelemetryPersistenceExtractor.cs`
- Relevant SQLite history queries.
- Frontend GPU identity and history-binding helpers.

Determine whether:

1. Discovery-time collision handling is preserved downstream.
2. Persistence can reconstruct an identity previously rejected or considered ambiguous.
3. Two distinct adapters can write to the same persistent history key.
4. Frontend inventory matching or index-based fallback can associate the wrong history with a device.

Treat this reservation as a hypothesis requiring source verification, not as an automatically confirmed defect.

If confirmed, describe the minimum sufficient correction preserving GPU monitoring and independent histories.

Do not require immutable hardware identity guarantees beyond what available platform evidence can realistically establish.

### C. Battery measurements — V-20

Verify:

- Correct interpretation of absolute and relative battery capacity capabilities.
- Accurate capacity and discharge/charge-rate units.
- Appropriate per-battery identity.
- Aggregation only where measurements are compatible.
- Correct handling of multiple batteries and partially unavailable observations.
- Absence of fabricated absolute energy or power measurements.

Distinguish unsupported battery measurements from broken battery monitoring.

### D. Fan measurements — V-21

Verify that:

- Desired or target fan speed is not represented as measured physical RPM.
- Actual RPM is reported only when supported by the acquisition source.
- Unavailable measurements remain unavailable.

Do not require new kernel drivers, hardware-control mechanisms, or vendor-specific integrations.

### E. Diagnostic observation coverage — V-22

Verify:

- Explicit distinction between a successful negative observation and a failed or unavailable observation.
- Correct handling of inaccessible restart indicators.
- Correct handling of unavailable battery health evidence.
- Inconclusive outcomes when essential diagnostic evidence is missing.
- Preservation of established warnings when other evidence is unavailable.

Do not accept a Passed result merely because no warning was successfully collected.

### F. Localized SFC classification — V-23

Verify:

- Mutually exclusive interpretation of clean, corrupted, repaired, and failed SFC outcomes.
- Correct treatment of the previously identified German clean-output substring collision.
- Appropriate handling of ambiguous or unsupported localized output.
- Regression assertions using representative independent output fixtures.

Do not attempt to implement or certify every possible Windows language.

### G. Historical data correctness — V-25

Verify:

- Correlation between history requests and the selected device, metric, and time range.
- Protection against stale or out-of-order responses.
- Correct distinction between failed queries and successful empty results.
- Consistency between displayed statistics and the selected historical dataset.
- Correct treatment of the latest observation versus an older last-known value.
- Absence of silent substitution with unrelated session or persisted data.

Inspect the actual chart and statistics consumers, not only isolated helper functions.

Do not reopen the general SQLite persistence audit.

### H. Thermal notification severity — V-28

Verify:

- Distinction between user-configured temperature thresholds and verified hardware operating limits.
- Appropriate use of warning and critical classifications.
- Absence of unsupported hardware danger or failure claims.
- Consistent notification behavior, including existing cooldown and hysteresis requirements.

Do not require a universal database of thermal limits for all hardware.

Preserve useful temperature monitoring and configurable notifications.

## 5. Existing cross-domain findings

Avoid duplicating findings established during 012A–012C.

In particular, account for:

- IV-012B-02: failed telemetry clear discards pending samples.
- IV-012B-03: late telemetry-clear commit leaves session history stale.
- IV-012B-01: application shutdown can bypass persistence drain.

Reference these IDs where relevant.

Do not reopen their complete implementation or count the same underlying defect twice.

Inspect cross-domain behavior only when necessary to establish a distinct telemetry or diagnostic consequence.

## 6. Verification method and resource discipline

This is a focused static verification.

For each original finding:

1. Identify the original failure mechanism.
2. Trace the relevant production execution path.
3. Determine whether the correction addresses that mechanism.
4. Inspect the relevant checked-in regression assertions.
5. Identify concrete residual defects or regressions.
6. Record a concise, evidence-supported conclusion.

Follow only directly relevant call paths.

Do not:

- Compile the application.
- Execute tests or cached binaries.
- Investigate MXC limitations.
- Perform comprehensive repository scans.
- Conduct exploratory hardware compatibility research.
- Perform unrelated architectural reviews.
- Repeatedly inspect the same implementation paths.
- Expand the scope to every sensor, chart, notification, or diagnostic operation.

Prioritize the eight original findings and the explicit V-19 reservation.

Inspect additional defects only when directly encountered along these paths.

Static inspection does not establish successful runtime execution.

Runtime acceptance will be performed separately in a suitable Windows environment.

## 7. Mandatory functional preservation

Functionality preservation is a binding project requirement.

Security, measurement correctness, and operational utility are mandatory.

Disabling an existing feature is not an acceptable remediation strategy.

Do not recommend:

- Removing hardware monitoring capabilities.
- Disabling supported sensor acquisition.
- Removing persistent telemetry history.
- Suppressing diagnostics to avoid correcting their classification.
- Eliminating configurable thermal notifications.
- Hiding functional controls to conceal implementation defects.
- Introducing disproportionate restrictions that render legitimate functionality unusable.
- Weakening existing security protections.

Preserve monitoring and history for devices whose identity and measurements can be established correctly.

Where a genuine platform limitation prevents a specific measurement from being obtained reliably, represent that measurement accurately as unavailable.

Do not confuse a genuinely unavailable sensor with an intentionally disabled monitoring feature.

Where a defect is established, propose a technically viable correction preserving the intended functionality.

Any unresolved conflict between correctness and functionality must be explicitly reported to the project owner.

## 8. Acceptance priorities

Distinguish between:

- Release blockers: materially incorrect measurements, misleading essential diagnostics, significant history corruption or misattribution, and broken essential monitoring functionality.
- Non-blocking defects: limited problems compatible with a documented alpha release.
- Runtime verification limitations.
- Genuine hardware or platform limitations.

Exclude speculative hardening, optional architectural improvements, and unsupported compatibility assumptions.

Do not automatically classify every P2 or P3 defect as release-blocking.

For each demonstrated defect, describe the minimum sufficient correction.

Codex will subsequently implement the accepted corrections. Make the findings actionable and reproducible.

## 9. Required output

Return one concise structured report in chat.

### A. Baseline

- Audited commit.
- Working-tree status.
- Scope actually inspected.
- Confirmation that no build or test was executed.

### B. Original findings

For every assigned 011D finding:

- Finding ID.
- Original severity.
- Status: VERIFIED RESOLVED, PARTIALLY RESOLVED, UNRESOLVED, or NOT VERIFIED.
- Relevant source paths and line numbers.
- Brief explanation of actual behavior.
- Relevant regression assertions.
- Remaining runtime verification requirements.
- Release-blocking status and justification.

Do not omit original findings.

### C. V-19 reservation assessment

Explicitly establish whether the previously identified persistent GPU identity-collision concern is:

- Confirmed.
- Partially confirmed.
- Refuted.
- Not verified.

Provide the actual execution path and source evidence.

If confirmed, include it once in the additional findings section.

### D. Additional concrete defects

For each justified new finding:

- ID using prefix `IV-012D`.
- Severity.
- Exact source evidence.
- Preconditions.
- Actual failure mechanism.
- Realistic user or system impact.
- Minimum required correction.
- Functional preservation requirements.
- Required regression coverage.
- Release blocker or non-blocking backlog candidate.

Reference existing findings rather than duplicating them.

### E. Functional capability assessment

Summarize source-level evidence for:

- CPU and GPU monitoring.
- Independent GPU histories.
- Storage health monitoring.
- Battery monitoring.
- Fan monitoring.
- Hardware diagnostics.
- Historical charts and statistics.
- Thermal notifications.

Distinguish implemented and apparently reachable functionality from concrete defects, platform-dependent availability, and runtime behavior not yet verified.

Do not claim comprehensive verification of unrelated capabilities.

### F. Controlled acceptance requirements

List only the essential runtime checks needed to establish that the reviewed telemetry and diagnostic features function correctly.

Identify checks requiring specific hardware configurations separately from those possible on an ordinary Windows computer.

Do not execute these checks.

### G. Verdict

Return exactly one scoped verdict:

- PASS
- PASS WITH RESERVATIONS
- FAIL
- INCONCLUSIVE

Justify the verdict using concrete findings.

Distinguish static verification from runtime acceptance.

## 10. Restrictions

Do not modify application code or tests.

Do not implement corrections yet.

Do not commit, push, package, install, or uninstall VERGIL.

Do not save the report in the repository.

Do not start Task 012E.

Leave the audited source revision unchanged.

Stop after returning the report.

Global release status remains NO-GO.