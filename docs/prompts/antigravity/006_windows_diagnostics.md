# VERGIL — Task 006: Windows Diagnostics

## Objective

Implement the existing Windows Diagnostics section using the established privilege infrastructure, SQLite persistence and application UI.

Implement directly. Read only the files and requirements relevant to this task.

## 1. System diagnostics

Implement:

- Windows version, edition, build and installation information.
- System uptime and pending restart indicators.
- Read-only startup application inventory.
- Recent critical and error-level Windows Event Log entries.
- Unexpected shutdown and hardware error detection where supported.

Present documented findings without inventing health scores or treating every Windows error as a critical system problem.

## 2. Storage diagnostics

Reuse existing storage and SMART providers.

Implement:

- Physical drive health and SMART assessment.
- Logical volume capacity analysis.
- File system identification and dirty-bit status where supported.
- Read-only CHKDSK on explicitly selected, validated local volumes.

Do not use repair, dismount, offline scan or restart scheduling flags. Explain the limitations of read-only CHKDSK on active volumes.

## 3. Windows integrity diagnostics

Integrate the following fixed diagnostic operations:

- SFC /verifyonly
- DISM /Online /Cleanup-Image /CheckHealth
- DISM /Online /Cleanup-Image /ScanHealth
- DISM /Online /Cleanup-Image /AnalyzeComponentStore

Distinguish quick checks from comprehensive scans.

Never invoke SFC /scannow, DISM /RestoreHealth, component cleanup or any automatic repair during this task.

## 4. Battery and power diagnostics

Implement:

- Battery design capacity, full charge capacity and wear assessment.
- Battery cycle count where supported.
- Windows battery report generation using powercfg /batteryreport.
- Relevant Windows power and battery diagnostic events.

Reuse existing battery telemetry.

Handle desktop systems without batteries gracefully. Generate reports only in controlled VERGIL-owned locations, with optional explicit user export.

## 5. Diagnostic execution and privilege integration

Reuse Vergil.Launcher, Vergil.Elevated and authenticated IPC.

Extend the privileged operation allowlist with strictly typed diagnostic operations.

- Use standard privileges wherever sufficient.
- Request UAC only when required.
- Resolve trusted Windows executables using system APIs and absolute paths.
- Use fixed argument templates with strictly validated parameters.
- Never expose arbitrary commands, PowerShell scripts or executable paths through IPC.
- Prevent overlapping expensive diagnostic operations.
- Keep live monitoring and the UI responsive.
- Capture progress, duration, exit codes and bounded output.
- Support safe cancellation only where appropriate. Never forcibly terminate Windows servicing processes.
- Handle localized Windows output without falsely reporting successful diagnostics.

Do not redesign the existing privilege architecture.

## 6. Diagnostics UI and persistence

Activate the existing Diagnostics page and guided scan workflow.

Allow individual checks or user-selected groups of checks. No automatic scans and no expensive checks preselected.

Display:

- Not run
- Running
- Passed
- Findings detected
- Failed
- Cancelled
- Unavailable
- Inconclusive

Provide detailed findings, source, execution time, duration and recommendations where supported.

Persist diagnostic results through the existing SQLite infrastructure and register operation outcomes in Activity Log.

Never automatically execute suggested repairs.

## 7. Verification

Add focused tests for:

- Diagnostic operation allowlists.
- Invalid volume and argument rejection.
- Unauthorized privileged requests.
- Diagnostic result classification.
- Localized or ambiguous output.
- Persistence of diagnostic results.
- Error handling and safe cancellation behavior.

Build the frontend and complete solution. Run the existing test suite.

Perform standard-user runtime verification of safely available checks.

Publish updated elevated components and provide exact manual deployment instructions if required.

Do not automatically execute elevated or lengthy diagnostic scans.

Update only directly affected documentation.

## Constraints

- No automatic repairs.
- No filesystem modifications intended to repair errors.
- No forced dismounts or restart scheduling.
- No registry modifications.
- No driver installation or PawnIO.
- No arbitrary command execution.
- No changes to Windows security settings.
- No fabricated results.
- No broad repository review.
- No parallel subagents.
- No unrelated refactoring.
- No commits or pushes.

Deliver a functional Windows Diagnostics section with real results, persistent history and a concise implementation report.