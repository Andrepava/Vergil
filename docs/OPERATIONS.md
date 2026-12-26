# Functionality and local data

## What the hardware views measure

The Dashboard summarizes the latest samples. Hardware provides CPU, GPU, memory, storage, cooling, power, network and process views. Standard Monitoring uses Windows APIs without installing a kernel driver. The following limits apply even on a supported Windows 11 x64 system. [Windows collectors](../src/Vergil.Infrastructure/Hardware/) · [Advanced sensor providers](../src/Vergil.Elevated/)

| View | Interpreting a reading |
| --- | --- |
| CPU and cooling | Topology, load and clock evidence depend on Windows counters. A global clock remains global. ACPI zone temperatures describe the zone. CPU package temperature, package power, throttling and fan RPM can remain unavailable. |
| GPU | Standard acquisition uses passive adapter and performance-counter data. Advanced Monitoring can query NVIDIA NVML or AMD ADL when available. Device matching and power-state evidence affect attribution. A sleeping adapter may have no sample. |
| Memory | OS-visible physical memory and firmware-reported installed modules answer different questions. Missing module information limits the inventory. |
| Storage | Logical volume usage and I/O are separate from physical disk identity and reliability. Controller or driver limitations can hide SMART/NVMe fields. A healthy OS status alone supplies only partial diagnostic coverage. |
| Battery | Pack identity, capacity units and compatible design/full-charge evidence govern wear estimates. Relative capacities do not establish mWh or watts. A missing, ambiguous or unreadable pack can leave the result inconclusive. |
| Network and processes | Link speed is in bits per second. Throughput is measured separately. Adapter selection and per-process CPU readings depend on available counters and process identity. Process inspection is read-only. |

An `Available` metric carries a validated value, including zero where meaningful. `Unsupported` identifies an unsupported measurement, `AccessDenied` reports a permissions limit and `TemporarilyUnavailable` describes a missing current reading. `Stale` and `Error` distinguish old or failed observations. Missing readings leave gaps. [Metric contract](../src/Vergil.Core/Telemetry/TelemetryMetric.cs)

Live sampling supports 2, 5 and 10 seconds, with a 2-second default. The 5-minute, 15-minute and 1-hour charts use bounded session history. The 24-hour and 7-day views query downsampled SQLite history. A selected GPU uses its session identity for short ranges and a verified persistent identity for device-specific long ranges. Older unverified or role-level series cannot establish measurements for the currently named adapter. [Monitoring service](../src/Vergil.Core/Services/HardwareMonitoringService.cs) · [GPU history selection](../src/vergil-ui/src/utils/historyRequestController.ts)

## Diagnostics, maintenance and updates

| Action | Scope and result |
| --- | --- |
| Quick and custom diagnostics | System information, restart indicators, startup inventory, event logs, storage and battery checks. A generated Windows battery report can be exported. Access failures or missing evidence can produce a partial or inconclusive result. Run history retains findings and available Windows output. |
| Administrative diagnostics | Fixed read-only CHKDSK and volume dirty-bit queries, SFC `/verifyonly`, DISM `/CheckHealth`, `/ScanHealth` and `/AnalyzeComponentStore`. SFC classification considers qualified and localized output as well as the exit code. |
| Temporary-file cleanup | Preview up to 500 eligible files under the current user's verified Local AppData Temp folder. Select files and confirm. The engine rechecks identity, contents, containment and link status on an exclusive handle. Changed, locked, protected or unidentified files are skipped. The root and directories are preserved. |
| Recycle Bin | Review the current user's bin, then request emptying through Windows Shell with its native confirmation. VERGIL checks the Shell result and queries the resulting state. Cancellation, remaining items, or failed verification affect the reported outcome. Observing an empty bin afterwards alone cannot establish what VERGIL deleted. |
| Windows servicing | DISM `/StartComponentCleanup`, DISM `/RestoreHealth` and SFC `/scannow` each require review, native consent and operation-specific elevation. A durably handed-off Windows process may continue after exit. The next session reconciles evidence before allowing conflicting work. |
| Microsoft Defender | Inspect status and protection provider. An eligible active Defender installation supports a confirmed intelligence update or Quick Scan. Standard-user fixed PowerShell commands are attempted first. On access denial the user can authorize a scoped worker to call the fixed local Defender WMI method. Completion depends on provider evidence. Passive or replaced Defender restricts actions. |
| WinGet | Discover updates using the verified Microsoft App Installer executable. Review the selected versions and sources before confirming. WinGet starts as the standard user. Package installers may request their own UI or privileges. VERGIL respects pins and leaves source agreements to the user. |

Implementation references are the [diagnostic service](../src/Vergil.Infrastructure/Diagnostics/DiagnosticsService.cs), [SFC classifier](../src/Vergil.Core/Diagnostics/SfcEvidence.cs), [cleanup engine](../src/Vergil.Infrastructure/Maintenance/SafeTempCleanupEngine.cs), [Recycle Bin provider](../src/Vergil.Infrastructure/Maintenance/WindowsRecycleBinProvider.cs), and [security and update service](../src/Vergil.Infrastructure/Security/SecurityUpdateService.cs).

### WinGet selection, retries and recovery

1. **Check for updates.** The offered count includes entries you cannot currently select. Ambiguous matches and pins are excluded. Unavailable outcome history can block selection. An in-use result can remain selectable for a later attempt. Close the affected application before trying again.
2. **Review a batch.** Select 1–20 eligible items. Select All takes up to 20 actionable entries. The host checks each package ID, source and exact target version against the reviewed discovery snapshot. Refresh and review again if the list has changed.
3. **Review a separate retry.** A matching previous integrity failure, unavailable installer or inapplicable update can remove an entry from normal selection. Where Retry is offered, review that item alone and confirm again. The host checks the associated previous operation ID. This authorizes one new attempt with the existing integrity checks. No automatic retry occurs.
4. **Read the batch summary.** Installations run sequentially. An ordinary failure can allow the next item to proceed. A busy installer, uncertain process termination or blocking restart can stop the batch. Withheld entries never started. Pending entries need reconciliation. An inconclusive result means VERGIL could not verify the outcome. Disappearance from the list alone cannot prove installation of the requested version.

**Restart guidance.** A deferred restart can wait until the batch ends. A prerequisite restart blocks further execution. If an installer has initiated a restart, or an installer is still active, the UI withholds manual restart instructions. Otherwise, when prompted, restart Windows manually or postpone the reminder. VERGIL does not initiate a reboot. Historical results describe earlier attempts. Current notices use boot evidence and can offer another version check after restart.

**Interrupted work.** Wait for active installers to finish, then use the reconciliation control. Missing process identity or incomplete evidence can require proof of a later Windows boot for safe recovery, even when WinGet requested no restart. Reopening VERGIL cannot satisfy that requirement. Recovery rechecks eligibility and requires native confirmation when offered. Refresh and explicitly authorize any further installations. Withheld entries do not resume automatically.

See the [selection and batch limits](../src/Vergil.Core/Security/SecurityUpdateContracts.cs), [selection rules](../src/vergil-ui/src/utils/winGetSelection.ts), [restart and recovery UI](../src/vergil-ui/src/pages/SecurityPage.tsx) and [process checks](../src/Vergil.Infrastructure/Security/SoftwareUpdateReconciliation.cs). [Release evidence](RELEASE_STATUS.md) identifies which paths were exercised live.

## Preferences, privacy and shutdown

- **Activity and history.** The SQLite database at `%LOCALAPPDATA%\VERGIL\vergil.db` uses WAL mode and schema version 9. The version 8 migration records whether deletion totals were available. Version 9 adds nullable `restart_disposition` fields to `security_update_runs` and `software_update_operations`. Older rows may lack this detail. The default persistence interval is 30 seconds. Retention defaults are seven days for telemetry and 90 days for activity, completed run history and notifications. Unresolved servicing and update records have separate lifecycles. [SQLite store](../src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs)
- **Clearing and exporting.** Settings provides separate controls for telemetry and Activity Log. A committed telemetry clear coordinates stored samples with session history. Clearing activity deletes activity events, leaving operation histories and reconciliation records in their respective tables. Activity exports support CSV, TXT and HTML with filtering and truncation reporting. Exports and raw Windows output can reveal machine or package details. Review them before sharing. [Host actions](../src/Vergil.Desktop/Services/WebViewHostSecurity.cs) · [Activity exporter](../src/Vergil.Core/Persistence/ActivityLogExporter.cs)
- **Settings and notifications.** Preferences are stored in `%LOCALAPPDATA%\VERGIL\settings.json`. Options include English/Italian, decimal/binary units, sampling interval and local informational notifications. Startup is opt-in and tied to the verified installed desktop path and the user's Run entry. An unreadable registration is an unknown state. [Settings and startup](../src/Vergil.Infrastructure/Settings/) · [Notifications](../src/Vergil.Infrastructure/Notifications/NotificationService.cs)
- **Window and process lifetime.** Closing to the tray can keep monitoring active. Explicit Exit coordinates accepted work, active bridge handlers, service shutdown and the persistence writer. Durable servicing handoff and unresolved WinGet work have distinct recovery paths. If completion cannot be established, the operation can remain pending or inconclusive. [Window lifecycle](../src/Vergil.Desktop/MainWindow.xaml.cs) · [Bridge dispatcher](../src/Vergil.Desktop/Services/WebViewBridgeDispatcher.cs)
- **Data boundaries.** The WebView2 profile is local. Protected deployment state and servicing output are under `%ProgramData%\VERGIL`. The UI loads local assets. Windows Update, Defender and WinGet may contact external services during requested operations. OS and WebView2 runtime maintenance are governed by Windows. [Deployment and removal](BUILD_AND_DEPLOYMENT.md)

## Safety boundaries

VERGIL does not bundle or install kernel drivers, modify BIOS or
firmware settings, adjust hardware clocks, voltages or fan curves,
terminate monitored processes, or execute arbitrary user-supplied
commands.

Hardware monitoring remains read-only. System-modifying operations
require explicit user confirmation. Notifications do not automatically
trigger maintenance, repairs, updates, or system restarts.
