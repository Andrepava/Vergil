# Task 011D — Telemetry & Diagnostic Correctness

## 1. Project baseline

- Project: VERGIL 0.1.0-alpha
- Repository: `https://github.com/Andrepava/Vergil`
- Branch: `main`
- Expected HEAD: `a959cf6`
- Expected working tree: clean
- Tasks 011A, 011B, 011C and 011C-R5 are consolidated.
- Latest reported managed regression suite: 346 passed, 0 failed, 0 skipped.
- Release status: NO-GO.

Verify the baseline before implementing changes.

## 2. Objective

Resolve the eight original audit findings assigned to Task 011D:

- V-11 — NVMe health evidence lost in transit.
- V-19 — Incorrect GPU identity attribution.
- V-20 — Unsupported battery measurement units.
- V-21 — Desired fan speed represented as measured RPM.
- V-22 — Missing evidence classified as a passing diagnostic.
- V-23 — Incorrect localized SFC classification.
- V-25 — Stale or mismatched historical data.
- V-28 — Hardware-independent thermal severity.

Ensure that every displayed, transported, persisted, and diagnostically interpreted measurement retains its correct physical, temporal, and device-specific meaning.

This is a targeted correctness remediation task, not a feature-development or architectural redesign phase.

## 3. Mandatory reference documents

Read:

- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`
- `docs/SAFETY_GUARDRAILS.md`
- `docs/REQUIREMENTS.md`
- `docs/ARCHITECTURE.md`

The findings assessment defines the minimum technical correction and acceptance requirements for each finding.

Original audit line numbers refer to the audited historical revision. Locate the corresponding implementation in the current consolidated baseline rather than assuming those line numbers remain valid.

Review the existing implementation before selecting a correction strategy.

## 4. Owner-mandated implementation principles

### Functional preservation

VERGIL must remain a fully functional hardware monitoring, diagnostic, maintenance, security, and software-update application.

Do not remove, disable, or unnecessarily restrict existing functionality without explicit project-owner approval.

In particular, preserve:

- Direct temporary-file cleanup.
- Direct Recycle Bin emptying with native confirmation.
- Direct WinGet software updates.
- Interrupted-update recovery.
- Standard and Advanced Monitoring.
- Existing diagnostic operations.
- Configurable thermal notifications.
- Session and persisted historical telemetry.

Correcting a misleading measurement is not a justification for disabling the entire associated monitoring feature.

Represent genuinely unavailable individual measurements as unavailable while retaining all valid observations and related functionality.

### Proportionality and scope control

- Correct demonstrated defects.
- Prefer the smallest coherent implementation that satisfies the acceptance requirements.
- Do not pursue theoretical zero risk.
- Do not introduce speculative hardening.
- Do not redesign unaffected subsystems.
- Do not introduce unnecessary abstraction layers, frameworks, or dependencies.
- Do not perform unrelated refactoring.
- Do not introduce additional kernel drivers or hardware tuning.
- Do not increase hardware polling unnecessarily.
- Preserve the local-first architecture and existing visual identity.
- Preserve established privilege and persistence guarantees.

If a concrete blocker requires a substantial architectural change or functional restriction, report it explicitly to the project owner rather than silently expanding the task.

## 5. Finding-specific implementation requirements

### V-11 — NVMe health evidence lost in transit

Severity: P1 — Blocking.

The original implementation loses CriticalWarning and AvailableSpare information during transport and incorrectly represents MediaErrors as ReadErrorsTotal.

The secondary assessment additionally identified incorrect PercentageUsed upper-bound handling and missing AvailableSpareThreshold propagation.

Required correction:

- Preserve typed NVMe health evidence across acquisition, IPC, monitoring, diagnostics, notifications, and persistence.
- Preserve CriticalWarning, AvailableSpare, AvailableSpareThreshold, MediaErrors, and PercentageUsed with their actual meanings.
- Retain explicit availability information for individual fields.
- Do not represent NVMe media errors as generic read-error totals.
- Evaluate controller-reported spare thresholds rather than inventing generic limits.
- Accept valid PercentageUsed values exceeding 100, including 255.
- Treat PercentageUsed as an endurance-consumption estimate, not proof of confirmed device failure.
- Distinguish partial health coverage from fully evaluated supported indicators.
- Preserve confirmed warnings even when other indicators are unavailable.
- Do not return an unqualified passing disk-health verdict when essential supported health evidence is missing.
- Preserve existing SATA and other non-NVMe monitoring functionality.

Required regression coverage:

1. Nonzero CriticalWarning.
2. Nonzero MediaErrors.
3. AvailableSpare below the controller-reported threshold.
4. PercentageUsed values of 100, 120, and 255.
5. Partial and unavailable health evidence.
6. Healthy supported NVMe evidence.
7. Correct end-to-end diagnostic classification and persisted evidence.

A parser-only test is insufficient. Exercise the actual downstream contracts and diagnostic interpretation.

Use the Microsoft NVME_HEALTH_INFO_LOG documentation referenced by the findings assessment.

### V-19 — Incorrect GPU identity attribution

Severity: P2.

The existing GPU matching and historical aggregation can associate different physical adapters through shared names, vendors, or integrated/dedicated roles.

Required correction:

- Carry a verified adapter identity through hardware collection, applicable privileged IPC, telemetry contracts, session history, SQLite persistence, history queries, and frontend rendering.
- Use supported identity information appropriate to the existing providers.
- Do not treat display names, vendor names, adapter roles, or enumeration indices alone as unique device identity.
- Prevent cross-device attribution when multiple matching adapters exist.
- Keep each adapter's measurements and historical statistics independent.
- Maintain correct associations when enumeration order changes.
- Prevent replacement hardware from inheriting another adapter's history without established identity.
- Preserve legacy history without falsely assigning ambiguous role-level records to individual physical devices.
- Preserve all valid live and historical GPU functionality.
- Do not wake sleeping adapters solely to obtain additional identity information.
- Do not add hardware drivers or replace existing supported vendor providers.

Required regression coverage:

1. Hybrid integrated/dedicated GPU configuration.
2. Two GPUs of the same vendor and role with different readings.
3. Identically named adapters.
4. Enumeration-order changes.
5. Device replacement.
6. Ambiguous provider associations.
7. Independent session and persisted histories.
8. Safe preservation and representation of legacy history.

Where identity cannot be established reliably, withhold only the ambiguous association, not the complete GPU monitoring feature.

### V-20 — Unsupported battery measurement units

Severity: P2.

The collector currently interprets battery capacities and rates as absolute physical measurements without sufficiently considering capability flags. Individual battery measurements may also be combined incorrectly with system-wide values.

Required correction:

- Honor BATTERY_CAPACITY_RELATIVE and applicable unknown-value indicators.
- Display absolute capacity and power units only when the underlying measurements support those units.
- Do not label relative capacities as mWh or relative rates as watts.
- Calculate wear, charge, and other ratios only from compatible measurements.
- Preserve the distinction between system-wide battery status and individual battery measurements.
- Preserve battery identity where detailed per-device measurements are available.
- Handle multiple batteries without combining unrelated operands.
- If complete multi-battery detail is unsupported, explicitly represent that limitation while retaining valid system-wide measurements.
- Preserve valid absolute-capacity monitoring and existing battery functionality.

Required regression coverage:

1. Absolute-capacity battery.
2. Relative-capacity battery.
3. Missing capacity information.
4. Unknown or unsupported rate values.
5. Multiple batteries with distinct measurements.
6. No battery present.
7. Compatible and incompatible ratio operands.

Use the BATTERY_INFORMATION and BATTERY_STATUS documentation referenced by the findings assessment.

Do not implement an unnecessarily complex battery-management subsystem.

### V-21 — Desired fan speed represented as measured RPM

Severity: P2.

Win32_Fan.DesiredSpeed represents a requested speed rather than an observed tachometer measurement.

Required correction:

- Remove desired-speed values from measured RPM telemetry.
- Preserve genuine measured tachometer readings.
- If desired speed is retained, represent it explicitly as a separate target value, never as measured RPM.
- Represent unsupported measured RPM as unavailable, not zero.
- Preserve adaptive interface behavior for unsupported cooling hardware.
- Do not introduce new drivers, fan-control features, or hardware tuning.

Required regression coverage:

1. Desired speed available without measured RPM.
2. Actual tachometer reading available.
3. Unsupported cooling hardware.
4. Correct adaptive interface visibility.

Use the Win32_Fan documentation referenced by the findings assessment.

### V-22 — Missing evidence classified as a passing diagnostic

Severity: P2.

Failed registry observations and missing battery health measurements can currently produce misleading passing diagnostic results.

Required correction:

- Track observation coverage separately from detected findings.
- Distinguish a successfully observed absent registry indicator from an inaccessible or failed registry observation.
- Return Inconclusive when required evidence is unavailable and no sufficient abnormal evidence establishes another appropriate result.
- Preserve confirmed abnormal findings even when other observations are incomplete.
- Do not interpret unavailable battery wear information as healthy battery wear.
- Preserve passing results for complete healthy observations.
- Preserve all existing diagnostic operations.

Required regression coverage:

1. Inaccessible registry indicators.
2. Partially available restart information.
3. Present battery with unavailable health data.
4. Complete healthy observations.
5. Confirmed abnormal observations.
6. Confirmed warnings alongside incomplete evidence.

Do not introduce a general-purpose diagnostic rule engine. Correct the existing diagnostic paths.

### V-23 — Incorrect localized SFC classification

Severity: P2.

The recognized German clean-result phrase contains a substring used by the positive corruption matcher.

Required correction:

- Eliminate overlapping clean and corruption classifications.
- Preserve correct recognition of existing supported languages.
- Establish explicit failure precedence.
- Represent conflicting or ambiguous evidence conservatively.
- Do not classify unknown localized output as confirmed healthy.
- Preserve the distinction between detected corruption, successful repair, unsuccessful repair, clean results, and inconclusive results where supported by existing contracts.
- Do not change SFC execution permissions or command templates.

Required regression coverage:

1. Recognized German clean result: `keine Integritätsverletzungen gefunden`.
2. Recognized German violation result.
3. Existing supported language fixtures.
4. Conflicting output.
5. Unknown localized output.
6. Nonzero exit codes.

Prefer targeted classifier corrections over a new localization or natural-language parsing framework.

### V-25 — Stale or mismatched historical data

Severity: P2.

Failed and out-of-order history requests can display unrelated historical ranges. Persisted Current values may represent earlier observations even when the latest sampling state is unavailable.

Required correction:

- Correlate history responses with the active request and selected range.
- Reject stale responses from previous requests, including repeated requests for the same range where relevant.
- Distinguish failed, empty, and unavailable historical ranges.
- Do not mark failed historical requests as successful or available.
- Do not display data from one selected range as though it belonged to another.
- Preserve actual measurement timestamps and freshness semantics.
- Do not relabel cached measurements as newly acquired observations.
- Calculate Current using the latest applicable sampling state.
- When the latest applicable sample is unavailable, Current must remain unavailable.
- Preserve earlier valid historical observations.
- If last-known valid values are displayed, label them explicitly and preserve their timestamps.
- Keep session and persisted history semantics consistent.
- Preserve the existing 011B queue, clear-ordering, persistence failure, and synchronization protections.

Required regression coverage:

1. Failed history request.
2. Legitimately empty history.
3. Out-of-order responses.
4. Rapid range switching.
5. Repeated requests for the same range.
6. Missing latest sample.
7. Retention of earlier valid observations without misrepresenting them as current.
8. Consistent session and persisted Current semantics.

Exercise the actual frontend request-correlation logic using reproducible tests where practical.

Source-string assertions alone are not sufficient evidence of correct asynchronous behavior.

### V-28 — Hardware-independent thermal severity

Severity: P2.

Existing configurable temperature thresholds and fixed offsets can produce Critical hardware-health notifications without establishing a device-specific operating limit.

Required correction:

- Preserve configurable temperature notifications.
- Preserve existing threshold settings and supported monitoring behavior.
- Distinguish user-defined threshold exceedance from verified hardware-critical conditions.
- Do not represent generic CPU, GPU, or storage thresholds as universal physical safety limits.
- Do not infer a Critical hardware-health condition solely from a configurable threshold plus a fixed offset.
- Use verified device-specific limits or device-reported critical thermal conditions where actually available.
- When device-specific limits are unknown, retain useful threshold notifications without making unsupported hardware-health claims.
- Preserve existing cooldown and hysteresis behavior.
- Do not introduce a speculative hardware-limit database, online lookup service, automatic corrective actions, or hardware tuning.

Required regression coverage:

1. User-defined threshold exceeded.
2. Identical temperatures on devices with different verified operating limits.
3. Unknown hardware-specific limits.
4. Verified device-reported critical thermal condition.
5. Existing notification cooldown.
6. Existing hysteresis behavior.

The objective is technically accurate notification semantics, not removal of useful thermal warnings.

## 6. Cross-component integration requirements

Trace affected measurements through their actual supported paths:

Acquisition → provider contracts → IPC where applicable → telemetry model → diagnostics and notifications → session history and persistence → frontend rendering.

Only modify layers relevant to the specific finding.

When changing shared contracts:

- Preserve compatibility across affected producers and consumers.
- Update managed and TypeScript contracts consistently.
- Preserve nullability and availability semantics.
- Update English and Italian translations where necessary.
- Preserve numeric precision and physical units.
- Avoid introducing fabricated zero values.

If SQLite schema changes are necessary:

- Use the existing migration mechanism.
- Preserve existing user data.
- Do not silently reassign ambiguous historical data.
- Do not delete historical records merely to simplify migration.
- Preserve 011B reliability guarantees and 011C durable operation records.
- Add appropriate migration and compatibility regression tests.

Do not introduce a new persistence architecture.

## 7. Explicitly excluded work

Do not reopen or redesign:

- 011A privilege and IPC security architecture.
- 011B persistence and reliability architecture.
- 011C maintenance and WinGet implementation.
- 011C-R5 Recycle Bin functional restoration.
- Defender classification or command execution.
- Installer, uninstaller, launcher, or release packaging.
- Unrelated CPU, memory, network, or process-monitoring behavior.
- Application-wide frontend architecture.

Shared contracts and existing IPC payloads may be changed only where required to transport correct telemetry evidence.

A minor Recycle Bin outcome-reporting issue identified during R5 review remains separately deferred for correction before Task 012. Do not mix it into this telemetry task.

Do not execute Tasks 011E, 012, or 013.

## 8. Regression and validation policy

Add targeted, version-controlled regression coverage for all eight findings.

Prefer deterministic fixtures and existing test infrastructure.

Where end-to-end evidence propagation is required, do not stop testing at isolated parsers or individual data structures.

Do not weaken existing tests to obtain passing results.

Existing assertions that encode demonstrated incorrect behavior may be corrected, provided the reason is explicitly documented.

Run:

- Targeted regression tests for all eight findings.
- Full managed xUnit regression suite.
- Managed build.
- Frontend typecheck.
- Frontend production build.
- Applicable frontend behavioral tests.

Run native C++ and PowerShell suites only if changes directly affect their components or contracts.

Do not add heavyweight test infrastructure solely for this remediation task.

Clearly distinguish:

- Passed.
- Failed.
- Skipped.
- Not executed.
- Unsupported environment.
- Mocked or simulated evidence.
- Actual hardware or Windows integration observations.

Do not claim real hardware accuracy based solely on synthetic fixtures.

Do not execute destructive maintenance operations, software installations, antivirus actions, or hardware-modifying operations as part of this task.

Actual hardware comparison and packaged application acceptance remain within Task 013.

## 9. Completion report

Return a concise but technically complete implementation report in chat.

Include:

1. Baseline HEAD and initial working-tree status.
2. Per-finding implementation summary for V-11, V-19, V-20, V-21, V-22, V-23, V-25, and V-28.
3. Root causes corrected.
4. Exact changed files grouped by finding or subsystem.
5. Shared contract and schema changes, if any.
6. Identity, availability, timestamp, and measurement semantics.
7. Legacy data handling.
8. Regression tests added or updated.
9. Exact build and test commands.
10. Passed, failed, skipped, and not-executed results.
11. Remaining limitations and hardware-specific unsupported cases.
12. Any functional changes or restrictions.
13. Any unresolved blocker.
14. Final working-tree status.

Explicitly confirm that previously consolidated maintenance functionality remains available.

Do not save the implementation report in the repository.

Do not commit, push, package, install, or proceed to Task 011E.

Stop after completing Task 011D and return the report for targeted review.

## 10. Definition of done

Task 011D is complete when:

- All eight original findings have targeted implementation corrections.
- Their documented acceptance requirements are covered by reproducible evidence.
- Supported hardware measurements retain correct device identity, physical units, availability, and temporal meaning.
- Diagnostic results accurately reflect both findings and observation coverage.
- Historical data cannot silently be attributed to the wrong adapter, range, or sampling state.
- Thermal notifications remain useful without unsupported hardware-critical claims.
- Existing functionality remains intact.
- Existing architectural and safety guarantees are preserved.
- No unrelated subsystem has been redesigned.
- No concrete blocking defect remains undisclosed.

Completion does not authorize public distribution.

Release status remains NO-GO until the approved remediation and final verification sequence is completed.