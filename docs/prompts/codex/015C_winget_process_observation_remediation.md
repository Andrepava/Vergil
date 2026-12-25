# VERGIL — Task 015C: WinGet Process Observation Remediation

## 1. Objective

Implement a targeted remediation of the Windows process observation defect investigated in Tasks 015A and 015B.

Prevent recoverable process termination transitions from unnecessarily establishing permanent historical uncertainty and requiring Windows reboot recovery.

Preserve all existing installer execution safety guarantees.

## 2. Confirmed runtime evidence

Task 015B produced the following results on the affected Windows host:

- 30 controlled test processes.
- 113 retained observations.
- 8 `ExitBeforeCreation` observations across 4 distinct processes.
- All 4 affected processes subsequently produced coherent termination evidence.

The affected observations shared these characteristics:

- `GetExitCodeProcess` succeeded and returned `0`.
- `GetProcessTimes` succeeded.
- Process creation identity matched.
- Raw exit FILETIME was `0x0000000000000000`.
- Independent process-object signaling reported `NotSignaled`.

Subsequent same-handle observations established:

- Exit code `0`.
- Matching process creation identity.
- Valid exit FILETIME.
- Signaled process object.

The first coherent follow-up observations occurred approximately 15.64–16.22 milliseconds after the anomalous samples.

This interval is observed evidence, not a prescribed timeout.

The results establish a reproducible native termination-state transition consistent with the previously reported VERGIL incidents.

The Epic Games incident also contained a disappearing descendant candidate, which remains a separate observation concern.

## 3. Baseline and preflight

- Original binary source: `3a502f6c6621bcb9b89de961b560f9e656eb5a10`
- Expected documentation baseline: `dd18909`
- Published release: `v0.1.0-alpha`

Verify branch, HEAD, and working tree status.

Preserve existing untracked investigation documents. Do not overwrite or remove user files.

Stop if unexpected production source changes are present.

## 4. Authorized implementation scope

### A. Native termination verification

Inspect and remediate both:

- `InspectSingleProcess`
- `ProbeChildProcessOnWindows`

Use trustworthy process-object termination signaling where available, rather than relying exclusively on the exit-code sentinel.

Ensure that:

- Process identity remains correlated using the established creation timestamp.
- Exit timestamps are accepted as terminal evidence only when termination has been reliably established.
- A nonzero or zero terminal exit code does not independently establish completed process termination.
- A legitimate terminal exit code of `259` is not automatically interpreted as indefinite execution.
- Synchronization access rights and handle lifetimes are handled correctly.
- Access denial, native API failure, or unavailable synchronization evidence never becomes presumed process absence.

Prefer verification using the same process handle.

### B. Bounded resolution of transient observations

Implement a bounded verification mechanism for contradictory process observations.

Where sufficient evidence exists, allow a transient termination state to resolve before classifying it as permanently unverifiable.

Requirements:

- No arbitrary fixed sleep followed by unconditional success.
- Avoid unnecessary blocking during ordinary active-process sampling.
- Use bounded waiting or repeated verification only where justified.
- Preserve process creation identity throughout verification.
- Recheck termination and timestamp coherence.
- Bound total observation overhead.
- Retain diagnostic evidence of the original and subsequent observations.

If the contradictory condition remains unresolved, preserve the existing conservative protection.

### C. Descendant discovery

Review the snapshot-to-probe race for disappearing process candidates.

Where previously established, trustworthy identity and lineage evidence can safely resolve a transient disappearance, avoid unnecessary permanent uncertainty.

Otherwise retain the existing incomplete-observation classification.

Never ignore an unknown disappearing process merely because it is no longer present.

Preserve traversal of surviving grandchildren and PID-reuse protections.

Do not introduce executable-name exemptions for application processes, console hosts, or installer workers.

If safe remediation of a descendant scenario requires a broader architectural change, document the remaining limitation rather than weakening the safety boundary.

### D. Durable evidence

Do not retrospectively erase historical uncertainty recorded by previous releases.

Preserve the existing R3/R4 recovery requirements and durable evidence merging.

Resolve recoverable contradictions before they are classified as permanently incomplete observations.

## 5. Out of scope

Do not implement:

- Batch-level reboot aggregation.
- WinGet reboot-result classification changes.
- Frontend or localization changes.
- Event-based process monitoring infrastructure.
- Unrelated refactoring.
- Release version changes.
- Deployment or packaging modifications.

These concerns belong to subsequent tasks.

## 6. Mandatory safety invariants

The remediation must not introduce:

- Overlapping installer execution.
- Automatic update retries.
- Forced process termination.
- Automatic Windows reboot.
- Recovery authorization bypass.
- Suppression of genuinely incomplete process evidence.
- Trust based exclusively on executable names, PID disappearance, or WinGet success output.

## 7. Required regression tests

Add deterministic regression coverage for:

1. Terminal exit code observed before process signaling, followed by coherent termination evidence.
2. Zero exit FILETIME during termination transition.
3. Invalid exit timestamp remaining invalid after bounded verification.
4. Active processes remaining active without unnecessary waiting.
5. Signaled process with legitimate exit code `259`.
6. Synchronization access denial and native API failures.
7. Process identity mismatch and PID reuse.
8. Previously known descendants terminating during observation.
9. Unknown descendants disappearing without sufficient identity or lineage evidence.
10. Surviving grandchildren.
11. Persistent uncertainty continuing to require the existing controlled recovery procedure.

Preserve all essential assertions of existing 011C-R3/R4 safety tests.

In particular, preserve:

`R4_04_SameBootAppRestart_WithIncompleteHistoricalObservation_CannotBypassRequiredWindowsReboot`

Run the relevant regression suites and the full managed Release regression where supported by the environment.

Do not perform live WinGet installations.

## 8. Deliverable

Return a concise implementation report including:

- Modified files.
- Remediation approach.
- Evidence explaining why the reproduced transition is handled correctly.
- Observation bounds and handle-access strategy.
- Regression tests added or updated.
- Executed test results.
- Remaining limitations.
- Final Git status.

Do not commit, push, create a release, or modify installed VERGIL.

Conclude with one of:

`IMPLEMENTATION COMPLETE — REVIEW REQUIRED`

`PARTIAL REMEDIATION — REVIEW REQUIRED`

`REMEDIATION BLOCKED — ADDITIONAL EVIDENCE REQUIRED`