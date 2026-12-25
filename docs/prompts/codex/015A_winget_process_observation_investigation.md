# VERGIL — Task 015A: WinGet Process Observation and Batch Reboot Investigation

## 1. Objective

Perform a strictly read-only investigation of the WinGet software update subsystem following two reproducible operational incidents observed in the published `0.1.0-alpha` release.

Determine why apparently successful software installations enter `PendingReconciliation` and require a verified Windows reboot before subsequent updates can proceed.

Identify root causes, functional defects, usability defects, test coverage gaps, and suitable remediation strategies.

**This task does not authorize implementation.**

## 2. Baseline

- Repository: `Andrepava/Vergil`
- Published release: `v0.1.0-alpha`
- Original binary build commit: `3a502f6c6621bcb9b89de961b560f9e656eb5a10`
- Last known documentation commit: `dd18909`
- Platform: Windows 11 Home x64, build 26300

Verify the current branch, HEAD, and working tree status before investigating.

Distinguish the published binary source baseline from subsequent documentation-only commits.

Do not switch branches or modify the working tree.

## 3. Recorded operational evidence

### Incident A — Epic Games Launcher

- Package: `EpicGames.EpicGamesLauncher`
- Installed version before operation: `1.3.161.0`
- Target version: `1.3.210.0`
- WinGet exit code: `0`
- WinGet reported successful installation.
- VERGIL observed installer descendants including `conhost.exe` and `msiexec.exe`.
- Diagnostic evidence included:
  - `Exit time for PID 3480 precedes its creation time.`
  - `Candidate descendant PID 30708 disappeared during inspection.`
- Operation entered `PendingReconciliation`.
- Restarting VERGIL did not resolve the lock.
- A subsequent verified Windows reboot enabled explicit desktop-authorized lock removal.
- The previous installer outcome was correctly retained as inconclusive.

### Incident B — GitHub Desktop

- Package: `GitHub.GitHubDesktop`
- Target version: `4.0.1`
- WinGet exit code: `0`
- WinGet reported successful installation.
- Observed descendants included:
  - `conhost.exe`
  - `GitHubDesktopSetup-x64.exe`
  - `Update.exe`
  - `squirrel.exe`
  - `GitHubDesktop.exe`
- Diagnostic evidence included:
  - `Previously tracked descendant PID 29328 (GitHubDesktop.exe) could not be verified: Exit time for PID 29328 precedes its creation time.`
- Operation entered `PendingReconciliation`.
- Recovery was rejected because historical process-tree observation was incomplete and the Windows boot session had not changed.

Both incidents were observed on the same host.

Independent installed-version verification has not yet been recorded. WinGet success output is therefore evidence, not definitive proof of complete installer execution.

## 4. Investigation scope

### A. Native process observation

Inspect the Windows process observation implementation, particularly:

- `WindowsUpdateProcessInspector`
- `InspectSingleProcess`
- `DiscoverDescendantsFromRoots`
- `ProbeChildProcessOnWindows`
- `GetProcessTimes`
- `GetExitCodeProcess`
- Native `FILETIME` conversion

Determine whether the reported exit-before-creation condition can result from:

- Incorrect native interop or timestamp conversion.
- Process termination timing.
- Inconsistent process status and timestamp observations.
- System clock discontinuities.
- PID reuse.
- Other verified implementation or platform behavior.

Do not assume any hypothesis is correct without supporting evidence.

Consult authoritative Windows API documentation where necessary.

### B. Descendant tracking and race conditions

Investigate:

- Processes disappearing between enumeration and inspection.
- Previously verified descendants versus newly discovered descendants with incomplete identity.
- Short-lived installer and console processes.
- Processes that outlive their original parent.
- Application processes launched as a normal consequence of successful installation.
- Whether accumulated historical diagnostic messages accurately distinguish previously observed processes from currently active processes.

Determine whether normal process lifecycle transitions are unnecessarily converted into permanent historical uncertainty.

Do not classify processes as harmless solely by executable name.

### C. Durable observation and reconciliation

Review:

- `WindowsSecurityCommandRunner`
- `SecurityUpdateService`
- `SoftwareUpdateReconciliation.cs`
- `HasInterruptedObservation`
- `EvaluateRecoveryEligibility`
- `ReconcileSoftwareUpdatesInternal`
- Durable persistence and in-memory evidence merging.

Trace how `ProcessTreeObservationIncomplete` is established, propagated, persisted, and consumed.

Identify whether the protective recovery policy is functioning as designed but receiving unnecessarily indeterminate evidence.

Review the original 011C remediation requirements and associated safety invariants.

### D. Batch continuity and reboot management

Assess whether the implementation correctly distinguishes:

1. Verified successful installation without reboot requirements.
2. Verified successful installation with a deferrable reboot requirement.
3. Installation requiring a reboot before further operations can safely proceed.
4. Installer execution that remains active.
5. Installer execution whose completion genuinely cannot be verified.

The intended functional behavior is to continue sequential updates where safe, aggregate verified deferrable reboot requirements, and notify the user at the end of the batch.

A genuinely unresolved installer must continue to prevent unsafe overlapping installations.

Investigate the existing WinGet result interpretation and reboot state propagation before recommending changes.

### E. Frontend and recovery feedback

Review the security/update interface and WebView bridge.

Determine whether:

- Recovery eligibility is communicated accurately.
- Reboot requirements are communicated explicitly.
- Disabled or rejected recovery actions provide understandable feedback.
- Native confirmation is correctly withheld when recovery is prohibited.
- Historical diagnostic messages are presented without misleading the user about current process activity.

Review English and Italian localization.

## 5. Mandatory safety constraints

Preserve all existing security invariants.

Do not recommend:

- Treating WinGet exit code `0` alone as sufficient proof of installer completion.
- Unconditionally clearing `PendingReconciliation`.
- Discarding genuinely incomplete or corrupted durable evidence.
- Bypassing verified reboot requirements when they are justified.
- Ignoring inaccessible or elevated descendants.
- Automatically retrying indeterminate updates.
- Forcibly terminating installer processes.
- Automatically rebooting Windows.
- Disabling signature, package identity, authorization, or integrity checks.
- Allowing concurrent or overlapping installer execution.

Do not weaken the existing 011C-R3/R4 recovery protections merely to improve batch throughput.

## 6. Test coverage assessment

Review existing relevant tests, including:

- `MaintenanceAndUpdates011CTests.cs`
- `MaintenanceSafety011CR1Tests.cs`
- `InterruptedUpdateRecovery011CR3Tests.cs`
- `DurableEvidencePreservation011CR4Tests.cs`

Pay particular attention to:

`R4_04_SameBootAppRestart_WithIncompleteHistoricalObservation_CannotBypassRequiredWindowsReboot`

Identify missing regression coverage for:

- Both recorded operational incidents.
- Normal descendant termination during inspection.
- Invalid or incoherent process timestamps.
- Automatically launched application descendants.
- PID reuse and inaccessible installer descendants.
- Correct continuation following verified installation.
- Batch-level aggregation of deferrable reboot requirements.
- Mandatory interruption when continuation is unsafe.
- Clear recovery feedback in both supported languages.

Do not create or modify tests during this investigation.

## 7. Execution restrictions

This is a read-only source and documentation review.

- No implementation.
- No file modifications.
- No commits, tags, pushes, or pull requests.
- No live software installations or updates.
- No deployment operations.
- No changes to Windows configuration or installed VERGIL state.
- No deletion, rewriting, or suppression of historical operation evidence.

If runtime evidence is necessary to distinguish competing hypotheses, propose a separate, narrowly scoped diagnostic procedure for owner approval.

## 8. Required deliverable

Return a structured investigation report containing:

1. Executive summary.
2. Verified source baseline.
3. Incident evidence comparison.
4. End-to-end execution and reconciliation trace.
5. Confirmed findings, with file and line references.
6. Root cause analysis, distinguishing confirmed causes from hypotheses.
7. Existing safety behavior that must be preserved.
8. Functional and UX defect classification.
9. Test coverage gaps.
10. Minimal remediation proposal, including alternatives and trade-offs.
11. Proposed regression and live acceptance criteria.
12. Any additional evidence required from the project owner.

Conclude with one of:

- `ROOT CAUSE CONFIRMED — REMEDIATION PROPOSAL READY`
- `PARTIAL ROOT CAUSE CONFIRMED — ADDITIONAL EVIDENCE REQUIRED`
- `ROOT CAUSE UNCONFIRMED — ADDITIONAL INVESTIGATION REQUIRED`

Do not proceed to implementation without explicit owner approval.