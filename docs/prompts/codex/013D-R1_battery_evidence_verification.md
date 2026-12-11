# Task 013D-R1 — Targeted Battery Evidence Verification and Correction

## 1. Objective

Resolve the three reservations identified during the independent code review of Task 013D.

This is a narrowly scoped follow-up to the completed implementation, not a new audit.

Expected HEAD:

d7fcfadc649d762ff2c13125986f6efd466e4713

Preserve the existing uncommitted Task 013D implementation.

The original Task 013D requirements remain binding.

## 2. Scope restrictions

Do not repeat the completed GPU, NVMe, or storage temperature investigations.

Do not reopen approved findings.

Do not introduce unrelated features or architectural changes.

Preserve all supported battery monitoring capabilities, independently valid measurements, existing security guarantees, and persistence behavior.

Only investigate the three reservations below and their directly affected dependencies.

## 3. R-013D-01 — Incomplete WMI battery coverage

Related finding: IV-012D-04.

Relevant methods:

- BatteryMonitor.ReadWmiBatteries.
- BatteryMonitor.JoinWmiBatteries.
- BatteryMonitor.BuildInventory.
- BatteryMonitor.BuildTelemetry.

### Review observation

Individual WMI acquisition failures are caught without explicitly carrying the failure into the resulting enumeration coverage.

JoinWmiBatteries determines observed pack coverage from the returned rows.

Consequently, a provider acquisition failure may conceal missing battery observations and allow a partially observed battery population to be treated as complete.

### Required investigation

Determine whether missing provider rows, partial enumeration, or a mismatch between known battery count and observed battery count can produce incorrectly complete aggregate capacity or wear measurements.

Distinguish:

- Successful acquisition with no applicable observations.
- Unsupported optional properties.
- Unavailable or failed provider acquisition.
- Confirmed incomplete battery-pack coverage.

Do not treat every unavailable optional metric as evidence that an entire pack is missing.

### Required correction if confirmed

Carry sufficient acquisition and coverage evidence into the battery enumeration and aggregation logic.

Prevent system-wide derived capacity or wear from being calculated over an incorrectly complete subset of known battery packs.

Preserve independently valid per-pack measurements and system-level observations.

Do not unnecessarily suppress valid aggregate measurements when complete compatible evidence is available.

### Regression requirements

Cover:

- Known two-pack system with only one observed pack after an acquisition failure.
- Partial enumeration followed by provider failure.
- Missing optional metric without loss of otherwise established pack coverage.
- Complete compatible multipack acquisition as a positive control.
- Preservation of independently valid per-pack measurements.

## 4. R-013D-02 — Stale battery inventory after acquisition recovery

Related finding: IV-012D-05.

Relevant methods:

- BatteryMonitor.Sample.
- BatteryMonitor.BuildInventory.
- WindowsHardwareTelemetryProvider.
- HardwareMonitoringService.

### Review observation

BatteryMonitor.Sample currently reuses the existing inventory when the resolved presence state matches the previous presence state.

This may prevent recovered or changed battery metadata from reaching the current inventory when the system-level presence flag remains true.

### Required investigation

Verify whether the following transitions can leave stale inventory:

- Battery presence initially confirmed, but detailed pack acquisition unavailable.
- Detailed provider acquisition subsequently succeeds.
- Detected battery count changes while system-level presence remains true.
- Previously unavailable compatible capacity metadata becomes available.

### Required correction if confirmed

Refresh the relevant inventory information when material battery evidence changes, even if the boolean presence state remains unchanged.

Preserve bounded retry behavior.

Do not introduce unnecessary expensive metadata queries on every sampling cycle.

Do not replace valid inventory observations with fabricated values.

Ensure recovered inventory is propagated through the actual monitoring lifecycle.

### Regression requirements

Cover:

- Initially present battery with unavailable detailed metadata.
- Subsequent successful acquisition without restarting VERGIL.
- Changed battery count while system-level presence remains true.
- Consistency between inventory and telemetry following recovery.
- Continued correct confirmed-absence and unknown-presence behavior.
- Bounded metadata acquisition.

## 5. R-013D-03 — Native battery rate with unknown units

Related finding: IV-012D-04.

Relevant methods:

- BatteryMonitor.ParseIoctlStructures.
- BatteryMonitor.BuildTelemetry.

### Review observation

The implementation introduces UnitsKnown, but the per-device PowerRate metric availability condition does not explicitly require UnitsKnown.

The reviewed diff does not contain the complete native rate conversion branch.

This reservation is not yet a confirmed defect.

### Required investigation

Inspect the complete production rate acquisition and conversion path.

Determine whether a successful BATTERY_STATUS observation combined with an unsuccessful BATTERY_INFORMATION observation can produce an absolute watt measurement despite unavailable capacity-unit semantics.

Verify the relevant Windows battery interface definitions.

### Required correction if confirmed

Require appropriate unit evidence before converting or exposing an absolute power rate.

Apply the requirement consistently to per-pack and aggregate rate measurements.

Preserve valid absolute power rates, relative-capacity observations, charge direction, and other independently supported measurements.

If the production implementation already prevents the incorrect behavior, provide the exact source evidence and a focused regression fixture instead of making unnecessary production changes.

### Regression requirements

Cover:

- Battery information unavailable, battery status available, positive native rate.
- Battery information unavailable, battery status available, negative native rate.
- Supported absolute rate as a positive control.
- Relative-capacity pack.
- Unsupported rate sentinel.
- Preservation of independently valid charge-state evidence.

## 6. Verification

Establish whether each reservation is confirmed or refuted using actual production code.

Where practical, demonstrate the failing behavior before correction.

Run only the tests directly relevant to these reservations and affected existing battery behavior.

Use the established MXC-compatible managed build and filtered test configuration.

Use freshly built artifacts.

Run relevant frontend tests and the frontend production build only if frontend code is modified.

Do not repeat the complete Task 013D regression suite unless a concrete shared dependency makes it necessary.

Run git diff --check.

Do not weaken existing regression assertions.

## 7. Final report

For each reservation, provide:

- CONFIRMED or REFUTED.
- Actual production evidence.
- Correction implemented, if required.
- Modified files and relevant source references.
- Regression tests and actual results.
- Functional preservation evidence.
- Remaining limitations.

Include the final managed build result, focused test results, and working-tree status.

Distinguish verification limitations from unresolved production defects.

Return a concise consolidated report in the session.

Do not perform a new general audit.

Do not include credentials, real battery identifiers, personal filesystem paths, account identifiers, or other sensitive machine information in repository documentation or fixtures.

Preserve the owner-managed untracked directories.

Do not commit, push, package, install, or deploy.

Do not begin Task 013E.

Stop after returning the Task 013D-R1 report.

Global release status remains NO-GO.