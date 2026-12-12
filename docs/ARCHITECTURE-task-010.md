# Architecture

- **Baseline Date**: December 1, 2026
- **Current Stage**: Alpha Release Consolidation (`0.1.0-alpha`, Task 010) — Standard Monitoring (`asInvoker`) remains default and is never bypassed on startup; opt-in Advanced Monitoring, administrative diagnostics, confirmed Windows servicing, and fallback Defender actions elevate exclusively through native C++ `Vergil.Launcher` -> self-contained `Vergil.Elevated`; local SQLite (WAL, schema v5) persists 30-second hardware history (`24h`/`7d`), Activity Log (CSV/TXT/HTML export with render-time EN/IT localization), diagnostic runs, maintenance runs, security/update runs, and local notifications; persistent validated settings (`%LOCALAPPDATA%\VERGIL\settings.json`), complete EN/IT localization, mathematical decimal/binary display units, configurable 2s/5s/10s monitoring intervals, single-instance guard, optional installed-path-only HKCU startup registration, native Windows system tray integration with VERGIL branding, and reproducible unsigned `0.1.0-alpha` x64 release packaging (`scripts/package-alpha-release.ps1`, `Install-Vergil.ps1`, `Uninstall-Vergil.ps1`) are complete.

---

## 1. Technology Stack & Pinned Dependencies

### Approved Core Stack

| Layer | Technology | Rationale |
| :--- | :--- | :--- |
| **Desktop Host** | **C# / .NET 10 LTS + WPF** | Native Windows 10/11 desktop lifecycle, standard-user execution (`asInvoker`), PerMonitorV2 DPI awareness, and direct boundary to Windows native APIs. |
| **Local UI Rendering** | **Microsoft WebView2 (`1.0.4370.26`)** | Hardware-accelerated modern Chromium rendering inside WPF without requiring a separate browser window or shipping an Electron runtime. |
| **Standard Monitoring & Security** | **Standard-User Windows Native APIs + `System.Diagnostics.PerformanceCounter` (`10.0.15`) + `System.Management` (`10.0.2`)** | Default read-only standard-user hardware telemetry and read-only Microsoft Defender / SecurityCenter2 status without elevation or kernel drivers. |
| **Native Secure Launcher** | **`Vergil.Launcher` (x64 C++20 Win32, `/MT`, `/DEPENDENTLOADFLAG:0x800`, `requireAdministrator`)** | Zero-CLR UAC elevation boundary with KnownDLL-only static imports (`KERNEL32`, `ADVAPI32`, `SHELL32`, `ole32`). Verifies protected Program Files deployment, reparse points, NTFS ACLs, and fixed IPC arguments; launches fixed `Vergil.Elevated.exe` via `CreateProcessW` with `bInheritHandles = FALSE`, a clean allowlisted environment block, and a Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE \| JOB_OBJECT_LIMIT_BREAKAWAY_OK`) that contains the worker and non-servicing children while allowing ONLY authorized `SFC`/`DISM` servicing children launched with `CREATE_BREAKAWAY_FROM_JOB` to survive worker/launcher shutdown. |
| **Isolated Elevated Worker** | **`Vergil.Elevated` (self-contained `net10.0-windows` `win-x64`, `asInvoker`, `StartupHookSupport=false`)** | Launched exclusively by `Vergil.Launcher.exe` (enforces parent process identity, sanitized environment, `SetDefaultDllDirectories(APP_DIR \| SYSTEM32)`, and `[DefaultDllImportSearchPaths(System32)]`). Queries official System32 GPU vendor APIs (`nvml.dll`, `atiadlxx.dll`), documented Windows Storage WMI + NVMe SMART IOCTL, read-only Defender WMI, and fixed System32 diagnostic/servicing templates (`sfc.exe /verifyonly\|/scannow`, `dism.exe /CheckHealth\|/ScanHealth\|/AnalyzeComponentStore\|/StartComponentCleanup\|/RestoreHealth`, read-only `chkdsk.exe`, `fsutil.exe dirty query`) over authenticated Named Pipe IPC. Servicing processes launch detached via `ServicingProcessLauncher` (`CREATE_BREAKAWAY_FROM_JOB` + `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` + file-backed stdout/stderr in ACL-protected `ProgramData\VERGIL\servicing`). Never loaded into WPF/WebView2. |
| **Frontend UI** | **React 19 + TypeScript (`strict`)** | Componentized interface architecture matching the seven approved UI/UX designs with compile-time type safety. |
| **Frontend Build & Assets** | **Vite 6 + CSS Design Tokens (`@fontsource`, `lucide-react`)** | Reproducible local production bundles (`wwwroot/`) with locally bundled `Inter` and `JetBrains Mono` fonts and inline SVG graphics—no runtime CDN dependencies. |
| **Local Persistence** | **`Microsoft.Data.Sqlite` (`10.0.0`) + `SQLitePCLRaw.lib.e_sqlite3` (`2.1.14`)** | Standard-user WAL-mode SQLite database at `%LOCALAPPDATA%\VERGIL\vergil.db` with versioned `schema_migrations`, async serialized transactional writes, 7-day telemetry / 90-day activity retention, bounded downsampled `24h`/`7d` history, and safe CSV/TXT/HTML Activity Log exports. |
| **Automated Tests** | **xUnit (`2.9.3`) / `Microsoft.NET.Test.Sdk` (`17.13.0`)** | Isolated unit and regression tests using synthetic fixtures for SQLite persistence, retention, GPU attribution, safe exports, privileged allowlists, IPC auth, elevation fallback, metric-specific validation, Defender state classification, and WebView2 IPC security. |

### Controlled Elevation & Official Vendor API Note (Task 004D)

Following project owner approval (November 29, 2026), controlled administrative elevation is implemented exclusively through the two-stage boundary `Vergil.Launcher.exe` (native x64 C++ `requireAdministrator`, zero CLR) -> `Vergil.Elevated.exe` (self-contained `.NET 10` `win-x64`, `asInvoker`, `System.StartupHookProvider.IsSupported = false`) deployed inside an ACL-locked Program Files directory (`C:\Program Files\VERGIL\Elevated\`). `LibreHardwareMonitorLib` has been removed; advanced telemetry relies strictly on documented Windows APIs (Storage WMI `MSFT_StorageReliabilityCounter`, Win32 `IOCTL_STORAGE_QUERY_PROPERTY` NVMe SMART Log Page `0x02` & temperature, Defender WMI) and official signed GPU vendor libraries in `C:\Windows\System32` (`nvml.dll`, `atiadlxx.dll`), with PnP D0 sleep checks and explicit user opt-in. PawnIO remains uninstalled.

### Alpha Release Packaging (`0.1.0-alpha`, Task 010)

Reproducible unsigned x64 packaging is provided by `scripts/package-alpha-release.ps1` (emitting `release/VERGIL-0.1.0-alpha-win-x64/` and `VERGIL-0.1.0-alpha-win-x64.zip` with `SHA256SUMS.txt`, `RELEASE_NOTES.md`, `THIRD_PARTY_NOTICES.md`, `scripts/Install-Vergil.ps1`, and `scripts/Uninstall-Vergil.ps1`). Installation to `C:\Program Files\VERGIL` with hardened NTFS ACLs is always explicit and manual.

---

## 2. Solution Structure

```text
VERGIL/
├── Vergil.slnx
├── THIRD_PARTY_NOTICES.md
├── src/
│   ├── Vergil.Core/            # Shared contracts, telemetry/privilege/Defender models, TelemetryValidator, history tracker, monitoring scheduler
│   ├── Vergil.Infrastructure/  # Standard-user Windows native API collectors, Defender status monitor, trusted deployment & elevated IPC client
│   ├── Vergil.Launcher/        # Native x64 C++ Win32 UAC launcher (zero CLR, clean allowlisted env, fixed worker path)
│   ├── Vergil.Elevated/        # Isolated self-contained worker (asInvoker, authenticated Named Pipe server, official NVML/ADL2/NVMe SMART & Defender)
│   ├── Vergil.Desktop/         # Native WPF window (asInvoker), WebView2 host, hardened IPC security, local asset hosting
│   └── vergil-ui/              # React + TypeScript + Vite frontend and centralized CSS design tokens
└── tests/
    └── Vergil.Tests/           # Isolated xUnit automated & regression tests (synthetic fixtures)
```

### Component Responsibilities

- **`Vergil.Core`** (`net10.0`)
  - Defines strongly typed `TelemetryMetric`, `TelemetryValidator`, `MetricAvailabilityState` (`Available`, `Unsupported`, `AccessDenied`, `TemporarilyUnavailable`, `Stale`, `Error`), `HardwareInventory`, `TelemetrySnapshotEnvelope`, `ProcessTelemetry`, `TelemetryHistoryTracker`, `ProcessCpuCalculator`, `HardwareMonitoringService`, and allowlisted `HostBridgeActions` / `HostBridgeRequest` / `HostBridgeResponse` contracts.
  - Zero UI or OS-driver dependencies.
- **`Vergil.Infrastructure`** (`net10.0-windows`)
  - Implements `WindowsHardwareTelemetryProvider` and isolated subsystem monitors (`CpuMonitor`, `MemoryMonitor`, `GpuMonitor`, `StorageMonitor`, `CoolingMonitor`, `BatteryMonitor`, `NetworkMonitor`, `ProcessMonitor`).
  - Supplies updated `FoundationMetadataProvider` marking `Dashboard` and `Hardware` as `Available` while keeping unbuilt subsystems explicitly `NotImplemented`.
- **`Vergil.Desktop`** (`net10.0-windows`, `UseWPF=true`)
  - Owns a single `HardwareMonitoringService` instance for the entire desktop window lifetime, starting off the UI thread on load and disposing cleanly on close.
  - Hosts `MainWindow` with native Windows dark titlebar (`DwmSetWindowAttribute`), WebView2 runtime check and fallback UI, local virtual host mapping, and hardened `WebViewHostSecurity`.
- **`vergil-ui`** (`React 19`, `TypeScript 5`, `Vite 6`)
  - Maintains a single shared WebView2 telemetry subscription in `App.tsx` (zero duplicate polling or subscriptions across navigation).
  - Connects live telemetry into `DashboardPage` and all 8 `HardwarePage` views (`CPU`, `GPU`, `Memory`, `Storage`, `Cooling`, `Power`, `Network`, `Processes`).

---

## 3. Hardware Monitoring Architecture

### Sampling & Lifecycle Behavior

- **Separation of Discovery and Sampling**: `DiscoverInventory` runs once at startup (CPU topology via `GetLogicalProcessorInformationEx`, WMI processor/memory/disk/video metadata, DXGI adapter enumeration, battery presence) and is cached rather than repeated on every cycle.
- **Single Centralized 2-Second Loop**: `HardwareMonitoringService` runs on a background thread using `PeriodicTimer` (2000 ms default interval) guarded by a non-blocking `SemaphoreSlim(1, 1)` so sampling cycles never overlap.
- **Isolated Failure Handling**: Each hardware collector runs inside isolated error boundaries; individual sensor or subsystem failures increment `SensorErrorCount` and emit explicit `Availability` states (`Error`, `AccessDenied`, `Unsupported`, `TemporarilyUnavailable`) without terminating the loop or substituting missing values with zero.
- **Metric-Specific & Source-Specific Validation**: `TelemetryMetric.FromReading` and `TelemetryValidator` reject `null`, `NaN`, `Infinity`, out-of-range readings, `<= 1.0 °C` CPU temperature zero-fill artifacts, `<= 0.05 W` CPU package power zero-fill artifacts, and ACPI thermal zones masquerading as CPU package temperature, while preserving legitimate `0` readings for CPU utilization, network throughput, disk I/O, and idle battery rate.

### Data Sources & Read-Only Boundaries

| Subsystem | Data Sources Used | Guardrail & Privilege Limitations |
| :--- | :--- | :--- |
| **CPU** | `Win32_Processor`, `GetLogicalProcessorInformationEx` (physical cores vs. logical processors & L1/L2/L3 cache), `NtQuerySystemInformation` & `GetSystemTimes` (overall, per-core, per-logical utilization), `CallNtPowerInformation` + `% Processor Performance` (frequencies). | Direct CPU package temperature, RAPL package power, and thermal throttling MSRs/SMU require kernel-level access outside standard-user guardrails and are reported as `AccessDenied`. Unrelated Windows ACPI thermal zones are never substituted as CPU package temperature. |
| **Memory** | `GlobalMemoryStatusEx` (OS-visible, used, available in binary `GiB`, utilization %) and `Win32_PhysicalMemory` / `Win32_PhysicalMemoryArray` (installed physical total, SMBIOS `BankLabel` + `DeviceLocator`, capacity in `GiB`, DDR type, effective transfer rate in `MT/s`, form factor). | Serial numbers are intentionally excluded. SMBus DIMM SPD thermal probing is disabled. Physically installed memory and OS-visible memory are tracked separately. |
| **GPU** | `DXGI` (`CreateDXGIFactory1` / `EnumAdapters1` / `GetDesc1`) + `Win32_VideoController` (model, vendor, Integrated/Dedicated classification, LUID, dedicated VRAM vs. shared memory pool in `GiB`, driver version/date), and passive PDH counters (`GPU Engine`, `GPU Adapter Memory`). | **Passive-Only Default**: Active vendor GPU polling (`NVAPI`/`NVML`/`ADL`/`IGCL`) and `D3DKMTQueryAdapterInfo(KMTQAITYPE_ADAPTERPERFDATA)` are disabled so inactive dedicated GPUs on hybrid multi-GPU laptops remain asleep. Integrated and dedicated GPU limitations are reported distinctly without assuming battery presence means running on battery power. |
| **Storage** | `Win32_DiskDrive`, `MSFT_PhysicalDisk` (OS-level `HealthStatus`), `MSFT_StorageReliabilityCounter` (refreshed every 30s when accessible), `DriveInfo` (logical volumes in binary `GiB`), and `PhysicalDisk` PDH counters (live read/write in `MiB/s`). | Physical drives (decimal `GB`/`TB` + binary `GiB`) and logical volumes (binary `GiB`) are strictly separated. Windows-reported `Healthy` status is presented separately from SMART reliability telemetry availability, remaining-life wear estimates, and drive temperature. No raw `\\.\PhysicalDriveN` IOCTLs or disk repair commands are executed. |
| **Cooling** | Readable Windows `Thermal Zone Information` ACPI thermal zones (reported explicitly as platform ACPI zones, separate from CPU package temperature). | Motherboard Super I/O and embedded controller probing are permanently disabled; fan RPM sensors remain unavailable under standard-user read-only constraints. |
| **Battery & Power** | `GetSystemPowerStatus`, standard Windows Battery Class Driver IOCTLs (`IOCTL_BATTERY_QUERY_TAG`, `IOCTL_BATTERY_QUERY_INFORMATION`, `IOCTL_BATTERY_QUERY_STATUS`), and `Win32_Battery` metadata. | Battery panels appear only when battery hardware is detected. Design capacity, full charge capacity, wear %, and current charge state are reported distinctly without duplicating AC adapter labels; `CycleCount == 0` is reported `Unsupported` per Win32 specification. |
| **Network** | `System.Net.NetworkInformation.NetworkInterface` (`OperationalStatus`, link speed, `GetIPStatistics()` in `KiB/s` and `MiB`), `MSFT_NetAdapter` (`root\StandardCimv2` for language-independent physical vs. virtual classification), and `iphlpapi.dll` `GetIpForwardTable` (local IPv4 default-route primary interface selection). | Counter-only monitoring with manual interface selection; no packet inspection and zero external telemetry transmission. Physical and virtual adapters (e.g., Hyper-V/WSL) are clearly distinguished and never summed together to avoid double-counting. |
| **Processes** | `System.Diagnostics.Process.GetProcesses()` + `ProcessCpuCalculator` (CPU % from `TotalProcessorTime` deltas, PID reuse detection via `StartTime`, `WorkingSet64` in `MiB`/`GiB`). | Strictly read-only: no termination, suspension, command-line collection, or environment-variable collection. Processes whose CPU counters cannot be read report `AccessDenied` using neutral wording without assuming elevated/protected status. |

### Bounded Session History, Local SQLite Persistence & Statistics

- `TelemetryHistoryTracker` maintains a bounded in-memory circular buffer capped at `1,800` samples (1 hour at 2-second sampling) and hydrates pre-restart samples from SQLite on startup.
- `SqlitePersistenceStore` (`%LOCALAPPDATA%\VERGIL\vergil.db`, WAL mode, versioned `schema_migrations`) persists strictly validated CPU, Integrated GPU, Dedicated GPU, Memory, Storage, Network, and Battery metrics at 30-second intervals (7-day retention) and structured Activity Log events (90-day retention) via asynchronous serialized transactions.
- Supported historical ranges: **`5m`**, **`15m`**, **`1h`** (2-second session + hydrated persistence) and **`24h`**, **`7d`** (downsampled SQLite buckets with exact raw-sample `Current`/`Min`/`Avg`/`Max` stats and preserved missing-data gaps).
- Integrated and dedicated GPU series are tracked and attributed separately (`gpu:integrated:*` vs. `gpu:dedicated:*`) so multi-GPU readings and statistics are always bound to their exact hardware adapter.
- Rejects unavailable, non-finite, stale (`Availability == Stale` or age > 15s), non-monotonic/duplicate, and implausible temperature readings (`<= 1.0 °C` or ACPI thermal zone sources).

---

## 4. Security Boundaries & Privilege Separation

### Host & WebView2 Hardening (`Vergil.Desktop`)

- **Standard User Privileges**: `app.manifest` enforces `level="asInvoker"`; VERGIL never requests administrator privileges at startup.
- **Local Virtual Host Mapping**: Compiled frontend assets are served strictly from `https://app.vergil.local/index.html` mapped to local `wwwroot/` with `CoreWebView2HostResourceAccessKind.DenyCors`.
- **Navigation & Popup Restrictions**: `NavigationStarting` cancels any navigation outside `https://app.vergil.local/`; `NewWindowRequested` blocks popups and external tabs.
- **Disabled Capabilities**: `AreHostObjectsAllowed = false`, `AreDefaultScriptDialogsEnabled = false`, `AreDefaultContextMenusEnabled = false`, `AreBrowserAcceleratorKeysEnabled = false`, `IsStatusBarEnabled = false`, `IsZoomControlEnabled = false`.
- **Content Security Policy**: `index.html` restricts `default-src`, `script-src`, `font-src`, and `connect-src` to `'self'`, blocking external network calls and runtime CDNs.
- **Hardened IPC Allowlist (`WebViewHostSecurity`)**:
  - Verifies origin prefix (`https://app.vergil.local/`).
  - Enforces maximum inbound message size (`4,096` bytes) and sliding-window rate limiting (`40` requests per `10` seconds).
  - Validates JSON structure (`MaxDepth = 8`) and restricts inbound actions strictly to: `app:getMetadata`, `app:navigationChanged`, `telemetry:getSnapshot`, `telemetry:getHistory`, `telemetry:getProcesses`, `monitoring:getModeStatus`, `monitoring:setMode`, `security:getDefenderStatus`, `activity:query`, `activity:export`, `storage:getStats`, `storage:clearData`, `diagnostics:getState`, `diagnostics:startRun`, `diagnostics:cancelRun`, `diagnostics:exportBatteryReport`, `maintenance:getState`, `maintenance:preview`, `maintenance:execute`, `security:getState`, `security:runDefenderAction`, `updates:discover`, `updates:installSelected`, `settings:get`, `settings:update`, `notifications:get`, `notifications:markRead`, `notifications:dismiss`, `notifications:clearAll`, and `system:openNativeTool` (fixed allowlisted targets only: `volumeProperties` with validated local volume letter, `eventViewer`, `taskManagerStartup`, `windowsUpdate`).
  - Validates section, history-range, monitoring-mode, diagnostic check ID, local volume letter, maintenance operation ID, explicit confirmation flag, preview ID, WinGet exact package ID / approved source / target version, language (`en`/`it`), unit system (`binary`/`decimal`), monitoring interval (`2`/`5`/`10` s), and startup path eligibility parameters against explicit allowlists; rejects malformed or unauthorized requests.
  - Delivers live updates via structured JSON host-pushed `telemetry:snapshot`, `notifications:updated`, and `ui:openNotifications` events without exposing native host objects or command execution.

### Settings, Localization, Notifications & Desktop Integration (`Task 009`)

- **Persistent Settings (`JsonAppSettingsStore`)**: Stored at `%LOCALAPPDATA%\VERGIL\settings.json` using atomic write-and-replace, schema versioning (`v1`), safe defaults, threshold clamping, and corruption recovery (backs up corrupt files to `settings.corrupt-*.json` and resets cleanly). Advanced Monitoring is never persisted for auto-start.
- **Localization & Mathematical Unit Conversion**: Centralized EN/IT catalog (`src/vergil-ui/src/i18n/translations.ts`) with full key parity and locale-aware date/time/number formatting (`en-US`/`it-IT`). Canonical telemetry remains unchanged in SQLite; binary (`KiB`/`MiB`/`GiB`/`TiB`) vs. decimal (`KB`/`MB`/`GB`/`TB`) display applies exact `1024`/`1000` math.
- **Local Notifications (`NotificationService` + SQLite v5)**: Evaluates strictly `Available` and physically valid sensors for configurable CPU/GPU/SSD thermal thresholds, supported SMART warnings, low disk space, AC-disconnected low battery, monitoring state transitions, and operation completions with hysteresis (`5 °C` thermal, `3%` disk, `5%` battery) and cooldowns. Notifications are strictly informational and never auto-trigger repairs, scans, updates, or shutdown.
- **Single Instance, Startup & System Tray (`SingleInstanceGuard`, `WindowsStartupRegistrar`, `SystemTrayController`)**: Per-user named `Mutex` + activation event prevents duplicate instances and focuses the existing window; optional HKCU Run registration rejects development/build/temp/reparse-point paths and allows only verified installation directories; native tray icon provides Open, read-only monitoring mode status, Show notifications, and graceful Exit (disposing monitoring, shutting down `Vergil.Elevated` while preserving detached servicing, flushing SQLite, and removing the tray icon).

### Isolated Elevated Boundary (`Vergil.Launcher` -> `Vergil.Elevated`)

- **Two-Stage Native Boundary**: Only native C++ `Vergil.Launcher.exe` uses `level="requireAdministrator"`. `Vergil.Elevated.exe` uses `level="asInvoker"`, rejects direct execution not parented by `Vergil.Launcher.exe`, and verifies its sanitized environment (`CORECLR_ENABLE_PROFILING=0`, `DOTNET_EnableDiagnostics=0`, `DOTNET_MULTILEVEL_LOOKUP=0`, no `DOTNET_ROOT`/`DOTNET_STARTUP_HOOKS`/`CORECLR_PROFILER*`). `Vergil.Desktop.exe`, WebView2, and WinGet updates remain strictly `asInvoker` (WinGet is never executed through `Vergil.Elevated`).
- **Trusted Deployment Enforcement**: Both `TrustedDeploymentValidator` (desktop side) and `Vergil.Launcher.exe` (native side) block elevation unless `Vergil.Launcher.exe`, `Vergil.Elevated.exe`, and self-contained runtime files (`hostfxr.dll`, `hostpolicy.dll`, `coreclr.dll`, `Vergil.Elevated.runtimeconfig.json` with `System.StartupHookProvider.IsSupported = false`) reside in `C:\Program Files\VERGIL\Elevated\` without reparse points and with restrictive NTFS ACLs denying unprivileged write access.
- **Authenticated Local IPC & Safe Servicing Breakaway**: Uses a per-session Named Pipe with a strict `PipeSecurity` DACL (launching user SID + Administrators + SYSTEM), `GetNamedPipeClientProcessId` caller PID verification, a single-use owner-only NTFS session token file (never passed on CLI), constant-time token comparison, and a strict operation allowlist (`helper:ping`, `helper:shutdown`, `helper:getCapabilities`, `sensors:sampleAdvanced`, `security:getDefenderStatus`, `diagnostics:sfcVerifyOnly`, `diagnostics:dismCheckHealth`, `diagnostics:dismScanHealth`, `diagnostics:dismAnalyzeStore`, `diagnostics:chkdskReadOnly`, `diagnostics:queryVolumeDirtyBit`, `diagnostics:pollJob`, `diagnostics:cancelJob`, `maintenance:dismStartComponentCleanup`, `maintenance:dismRestoreHealth`, `maintenance:sfcScanNow`, `security:defenderUpdateSignatures`, `security:defenderQuickScan`). `Vergil.Launcher` configures its Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_BREAKAWAY_OK`, preserving containment for `Vergil.Elevated` and non-servicing children while allowing authorized `sfc.exe`/`dism.exe` processes launched via `CreateProcessW(CREATE_BREAKAWAY_FROM_JOB)` with file-backed stdout/stderr to finish safely even if VERGIL closes, disconnects, or crashes. Overlapping servicing is blocked both in-process and against active `sfc.exe`/`dism.exe` processes; no new privileged requests are accepted after the desktop session ends.

---

## 5. Build, Test & Verification Summary

Verified on Windows 11 (x64, `it-IT`) under standard user privileges (`Elevated: False`) for the `0.1.0-alpha` release:

- **TypeScript typecheck & Vite production build (`npm run typecheck && npm run build`)**: Passed (`0` errors; `1,655` modules bundled into `wwwroot/`; `16 / 16` TypeScript capability/localization assertions).
- **.NET Release build (`dotnet build Vergil.slnx -c Release`)**: Passed (`0` warnings, `0` errors; zero kernel-driver/PawnIO/LHM binaries in output).
- **C# xUnit regression suite (`dotnet test Vergil.slnx -c Release --no-build`)**: Passed (**167 / 167** tests, `0` failed, `0` skipped, ~5 s).
- **Native C++ launcher test suite (`Vergil.Launcher.Tests.exe`)**: Passed (**49 / 49** tests, `0` failed).
- **Standard-user runtime observation (30 s, single hybrid multi-GPU laptop, live `2s -> 5s -> 2s` interval switch, SQLite v5 WAL)**:
  - Sampling latency: `min = 30.1 ms`, `avg = 91.2 ms` (steady-state `~30 ms`), `max = 518.5 ms` (initial cold WMI/PDH cycle); average backend host CPU `0.35%`; Working Set `73.6 MiB`; Private Memory `32.9 MiB`.
  - Global-only CPU clock attribution verified (`3870 MHz` global, per-core `Unsupported`); CPU package temperature reported `AccessDenied`; hybrid GPU defaulted to passive-only (`2` adapters, zero active vendor polling); storage diagnostics returned `Inconclusive` (partial coverage — OS Healthy only, SMART unavailable); Defender detected `ReplacedByThirdParty` with scans/updates disabled; WinGet capability probe succeeded (`v1.29.380.0`) via verified Microsoft App Installer package binding.
  - Historical hardware engine validation measurements remain archived in [002_hardware_engine_validation.md](reviews/002_hardware_engine_validation.md).

---

## 6. Remaining Open Validation Items

- Cross-hardware validation on Intel/AMD/NVIDIA desktop towers, single-GPU systems, AMD Radeon (`atiadlxx.dll`), and non-hybrid laptops.
- Live UAC-approved servicing (`SFC`/`DISM`) and Defender/WinGet live update verification on dedicated test hardware.
- Manual user verification of the packaged unsigned `0.1.0-alpha` release under active antivirus protections without adding exclusions; Authenticode code signing for any future public distribution.
