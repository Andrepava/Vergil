# VERGIL

**Hardware Monitoring & System Management for Windows 11 (`0.1.0-alpha` — Unsigned Educational Alpha)**

> **Release Status:** `0.1.0-alpha` (Unsigned Educational Alpha — Boolean AI Web Developer Final Project).  
> All seven application sections (**Dashboard**, **Hardware**, **Diagnostics**, **Maintenance**, **Security & Updates**, **Activity Log**, and **Settings**), local SQLite persistence, English/Italian localization, notifications, Windows system tray integration, and the two-stage privilege-separated elevation boundary are implemented and verified against automated regression tests.  
> **Important:** This is an **unsigned educational alpha** release. It is **not** code-signed, **not** certified as production-ready, and requires manual verification under active antivirus protections (see [Unsigned Alpha & Antivirus Compatibility Notice](#unsigned-alpha--antivirus-compatibility-notice)).

---

## 1. Project Purpose & Functionality

VERGIL is a local-first Windows desktop utility that consolidates live hardware monitoring, read-only system diagnostics, explicitly confirmed Windows maintenance, Microsoft Defender & WinGet software update management, persistent local activity auditing, and desktop notifications inside a dark-graphite interface.

### Implemented Sections

1. **Dashboard**: Real-time summary cards (CPU, GPU, Memory, Storage, Network, Battery/Power), hybrid GPU acquisition mode indicator derived strictly from per-adapter telemetry, interactive historical chart (`5m`, `15m`, `1h`, `24h`, `7d`) with raw-sample `Min`/`Avg`/`Max` stats and explicit missing-data gap disclosure, quick jump (`Ctrl+K`), and active monitoring mode banner.
2. **Hardware**: Eight dedicated read-only views — **CPU** (topology, cache, per-core utilization, honest global vs. per-core clock attribution), **GPU** (separate integrated and dedicated adapter series, VRAM/shared memory, passive DXGI/PDH vs. opt-in vendor polling), **Memory** (SMBIOS physical modules vs. OS-visible memory), **Storage** (physical drives with decimal/binary capacity and SMART reliability vs. logical volumes and live I/O), **Cooling** (ACPI thermal zones with clear hardware limitations), **Power/Battery** (design vs. full charge capacity, wear, AC/discharge state), **Network** (physical vs. virtual adapters, link speed in `Mbps`/`Gbps`, live throughput), and **Processes** (read-only CPU/memory top list).
3. **Diagnostics**: Reorganized into **Overview** (Quick Standard Diagnostics + 4 category summary cards), **Custom Checks** (System Info & Pending Restart, Startup Inventory, Event Log Critical/Error analysis, Storage Health & SMART, Read-Only `CHKDSK`, Volume Dirty Bit, `SFC /verifyonly`, `DISM /CheckHealth` / `/ScanHealth` / `/AnalyzeComponentStore`, Battery Report export, with a sticky execution bar), and **History** (persisted runs with expandable findings and raw Windows output).
4. **Maintenance**: Separated into **Available Operations** and **History**, with a dedicated **Review & Explicit Confirmation** workflow for every operation:
   - **Temporary File Cleanup** (standard-user, allowlisted user temp directories only, handle-validated, symlink/junction/hardlink-safe, individual-file preview before deletion).
   - **Windows Servicing Operations** (`DISM /StartComponentCleanup`, `DISM /RestoreHealth`, `SFC /scannow`) with explicit scope, consequence disclosures, administrative elevation confirmation, and detached execution safety.
5. **Security & Updates**:
   - **Microsoft Defender**: Protection status and third-party antivirus detection; manual status refresh, security intelligence update (`Update-MpSignature`), and Quick Scan (`Start-MpScan -ScanType QuickScan`). Unsupported actions are disabled automatically when Defender is inactive, passive, or replaced by third-party antivirus.
   - **WinGet Software Updates**: Standard-user update discovery bound directly to the verified Microsoft-signed App Installer (`Microsoft.DesktopAppInstaller`) execution path, explicit per-package selection, and user-confirmed installation. Never runs elevated through `Vergil.Elevated`.
6. **Activity Log**: Filterable, searchable local event history persisted in SQLite (90-day retention), render-time EN/IT localization of known event types while preserving stored records and raw technical details, and safe CSV, TXT, and HTML export.
7. **Settings, Notifications & System Integration**:
   - Persistent validated preferences (`%LOCALAPPDATA%\VERGIL\settings.json`) with atomic writes and corruption recovery.
   - Complete **English (default)** and **Italian** localization across all views, modals, tooltips, Activity Log entries, notifications, and system tray menus.
   - Mathematical **Binary (`KiB`/`MiB`/`GiB`/`TiB`)** vs. **Decimal (`KB`/`MB`/`GB`/`TB`)** display unit conversion without mutating stored canonical telemetry; network link speeds remain explicitly in bits (`Mbps`/`Gbps`).
   - Configurable live monitoring intervals (`2s`, `5s`, `10s`; default `2s`).
   - Configurable local notifications with hysteresis and cooldowns (strictly informational), single-instance guard, optional installed-path-only Windows startup registration, SQLite database health/retention inspection and clearing controls, and native Windows system tray integration with custom VERGIL branding.

---

## 2. Visual Identity & Design References

The UI follows a dark-graphite design system prototyped in **Google Stitch** and refined across seven primary screens. The images below are the approved Stitch design reference mockups stored in the repository (containing synthetic placeholder data and zero personal information):

| Dashboard (`v02` Reference) | Hardware Reference |
| :---: | :---: |
| ![Dashboard Design Reference](docs/design/dashboard/v02/screen.png) | ![Hardware Design Reference](docs/design/hardware/screen.png) |

| Diagnostics Reference | Maintenance Reference |
| :---: | :---: |
| ![Diagnostics Design Reference](docs/design/diagnostics/screen.png) | ![Maintenance Design Reference](docs/design/maintenance/screen.png) |

| Security & Updates Reference | Activity Log Reference |
| :---: | :---: |
| ![Security Design Reference](docs/design/security/screen.png) | ![Activity Log Design Reference](docs/design/activity/screen.png) |

| Settings Reference | Design System & Review Docs |
| :---: | :--- |
| ![Settings Design Reference](docs/design/settings/screen.png) | See [Design System](docs/design/DESIGN_SYSTEM.md) and [Consolidated Design Review (02)](docs/design/DESIGN_REVIEW_02.md) for palette tokens, typography (`Inter` + `JetBrains Mono`), and layout specifications. |

---

## 3. Technology Stack

| Layer | Technology & Pinned Versions |
| :--- | :--- |
| **Desktop Host** | C#, .NET 10 LTS (`net10.0-windows`), WPF, Microsoft WebView2 (`1.0.4370.26`), `asInvoker` |
| **Standard Telemetry & OS APIs** | Windows Native APIs (Kernel, Power, Battery Class Driver IOCTLs, DXGI, IP Helper, PDH, WMI, `DriveInfo`, `NetworkInterface`), `System.Diagnostics.PerformanceCounter` (`10.0.15`), `System.Management` (`10.0.2`) |
| **Native UAC Launcher** | `Vergil.Launcher` — x64 C++20 Win32 (`/MT`, `/DEPENDENTLOADFLAG:0x800`, `requireAdministrator`, zero CLR, KnownDLL-only imports) |
| **Isolated Elevated Worker** | `Vergil.Elevated` — self-contained `.NET 10` (`win-x64`, `asInvoker`, `System.StartupHookProvider.IsSupported=false`), official System32 `nvml.dll` / `atiadlxx.dll`, Storage WMI + NVMe SMART IOCTL, fixed System32 `sfc.exe`/`dism.exe`/`chkdsk.exe`/`fsutil.exe` templates |
| **Frontend UI** | React 19, TypeScript (strict), Vite 6, locally bundled `@fontsource/inter`, `@fontsource/jetbrains-mono`, `lucide-react` |
| **Local Persistence** | `Microsoft.Data.Sqlite` (`10.0.0`) + `SQLitePCLRaw.lib.e_sqlite3` (`2.1.14`) — WAL mode, versioned schema v5 |
| **Automated Testing** | xUnit (`2.9.3`), `Microsoft.NET.Test.Sdk` (`17.13.0`), native C++ `Vergil.Launcher.Tests.exe` |

Third-party license notices are preserved in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

---

## 4. Architecture & Privilege Separation

VERGIL strictly separates standard-user execution from opt-in administrative operations:

```text
┌──────────────────────────────────────────────────────────────────────┐
│ Vergil.Desktop.exe (WPF + WebView2, standard user: asInvoker)       │
│  • Local virtual host https://app.vergil.local/ (strict CSP, no CDN)│
│  • Allowlisted WebView2 JSON IPC (size-capped, rate-limited)        │
│  • Standard Monitoring (2s/5s/10s), SQLite WAL v5, Settings, Tray   │
│  • Standard-user Temp Cleanup & Microsoft-signed WinGet updates     │
└───────────────────────────────┬──────────────────────────────────────┘
                                │ Opt-in UAC only (TrustedDeploymentValidator)
                                ▼
┌──────────────────────────────────────────────────────────────────────┐
│ C:\Program Files\VERGIL\Elevated\Vergil.Launcher.exe                │
│  • Native x64 C++20 Win32 (requireAdministrator, zero CLR)          │
│  • Validates Program Files path, reparse points, NTFS ACLs, args    │
│  • Launches fixed Vergil.Elevated.exe with clean allowlisted env    │
│  • Job Object: KILL_ON_JOB_CLOSE | BREAKAWAY_OK                     │
└───────────────────────────────┬──────────────────────────────────────┘
                                │ Authenticated Named Pipe IPC
                                │ (DACL + Caller PID + single-use token file)
                                ▼
┌──────────────────────────────────────────────────────────────────────┐
│ C:\Program Files\VERGIL\Elevated\Vergil.Elevated.exe                │
│  • Self-contained .NET 10 win-x64 (asInvoker, no StartupHooks)      │
│  • Verifies parent Vergil.Launcher.exe identity & sanitized env     │
│  • Opt-in NVML/ADL2 GPU polling (D0 sleep-checked), NVMe SMART      │
│  • Fixed System32 SFC/DISM/CHKDSK/fsutil & Defender fallback        │
│  • SFC/DISM servicing launches detached (CREATE_BREAKAWAY_FROM_JOB) │
└──────────────────────────────────────────────────────────────────────┘
```

- **Standard Monitoring is Always Default**: VERGIL starts strictly as `asInvoker`. Advanced Monitoring is **never** persisted to auto-start on boot or application restart.
- **Trusted Deployment Enforcement**: Both `TrustedDeploymentValidator` and native `Vergil.Launcher.exe` refuse elevation unless elevated binaries live under `C:\Program Files\VERGIL\Elevated\` without reparse points and with restrictive NTFS ACLs blocking unprivileged write/delete/ACL modification.
- **Detached Servicing Safety**: Confirmed `SFC /scannow`, `DISM /StartComponentCleanup`, and `DISM /RestoreHealth` jobs launch detached from the launcher Job Object (`CREATE_BREAKAWAY_FROM_JOB`) with file-backed output under ACL-protected `ProgramData\VERGIL\servicing` so closing or disconnecting VERGIL never abruptly terminates an active Windows servicing operation.

For detailed component and security-boundary specifications, see [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## 5. Supported Platform

- **Operating System**: Windows 11 (64-bit / `x64`)
- **UI Runtime**: Microsoft Edge WebView2 Evergreen Runtime (preinstalled on Windows 11)
- **Privileges**: Standard Windows user account for daily monitoring, persistence, diagnostics preview, temp cleanup, and WinGet updates; Administrator UAC approval only when the user explicitly opts into Advanced Monitoring or an administrative diagnostic/maintenance/Defender action.

---

## 6. Build, Packaging, Installation, Upgrade & Uninstallation

### Build & Test from Source

**Prerequisites**: Windows 11 x64, .NET 10 SDK, Node.js (LTS) + npm, Visual Studio 2022/2026 C++ Build Tools (for rebuilding `Vergil.Launcher.exe` and `Vergil.Launcher.Tests.exe`).

```powershell
# 1. Install frontend dependencies
Push-Location src/vergil-ui
npm ci
Pop-Location

# 2. Build Release solution (includes TypeScript typecheck + Vite frontend bundle)
dotnet build Vergil.slnx -c Release

# 3. Run C# regression suite (167 tests)
dotnet test Vergil.slnx -c Release --no-build

# 4. Run standard-user desktop app from build output (Standard Monitoring only)
dotnet run --project src/Vergil.Desktop/Vergil.Desktop.csproj -c Release --no-build
```

### Package the Unsigned `0.1.0-alpha` Release

Produces `release\VERGIL-0.1.0-alpha-win-x64\` and `release\VERGIL-0.1.0-alpha-win-x64.zip` with `Desktop\`, `Elevated\` (`Vergil.Launcher.exe` + self-contained `Vergil.Elevated`), install/uninstall scripts, notices, release notes, and `SHA256SUMS.txt` (**does not install automatically**):

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\package-alpha-release.ps1
```

### Install or Upgrade (`C:\Program Files\VERGIL`)

Elevated features (Advanced Monitoring, administrative Diagnostics, Windows Servicing) require deployment under `C:\Program Files\VERGIL` with protected NTFS permissions.

1. Extract `VERGIL-0.1.0-alpha-win-x64.zip` (or open `release\VERGIL-0.1.0-alpha-win-x64\`).
2. Verify `SHA256SUMS.txt` if desired.
3. Open an **Administrator PowerShell** terminal and run:

```powershell
# Fresh install or in-place upgrade (stops running Vergil.Desktop, preserves %LOCALAPPDATA%\VERGIL data)
powershell -ExecutionPolicy Bypass -File .\Install-Vergil.ps1
```

`Install-Vergil.ps1` copies `Desktop\` to `C:\Program Files\VERGIL\Desktop\` and `Elevated\` to `C:\Program Files\VERGIL\Elevated\`, applies hardened NTFS ACLs (`Administrators` + `SYSTEM` Full Control; `Users` Read & Execute; `Administrators` owner), and creates a Start Menu shortcut. Upgrading in place preserves `%LOCALAPPDATA%\VERGIL\vergil.db` and `settings.json`.

### Uninstall

Open an **Administrator PowerShell** terminal in the package directory and run:

```powershell
# Remove installed binaries, Start Menu shortcut, and HKCU startup registration (preserves local data)
powershell -ExecutionPolicy Bypass -File .\Uninstall-Vergil.ps1

# Optional: also remove %LOCALAPPDATA%\VERGIL (SQLite DB + settings) and %ProgramData%\VERGIL
powershell -ExecutionPolicy Bypass -File .\Uninstall-Vergil.ps1 -RemoveUserData
```

---

## 7. Local Data Storage & Privacy

VERGIL is **100% local-first**:

- **Telemetry & Activity Database**: `%LOCALAPPDATA%\VERGIL\vergil.db` (SQLite WAL mode, versioned schema v5).
  - Validated hardware telemetry persisted every 30 seconds (7-day automatic retention).
  - Structured Activity Log, Diagnostic runs, Maintenance runs, Security/Update runs, and local notifications (90-day retention).
  - Exportable to CSV/TXT/HTML and clearable from **Settings**.
- **Preferences**: `%LOCALAPPDATA%\VERGIL\settings.json` (versioned schema v1, atomic write-and-replace, automatic backup & reset on corruption).
- **Servicing Logs (when elevated servicing runs)**: `%ProgramData%\VERGIL\servicing` (ACL-restricted).
- **Zero External Telemetry**: VERGIL makes no cloud API calls, sends no analytics/crash reports, loads no remote CDNs (enforced by WebView2 strict CSP and local host mapping), and inspects zero network packet payloads. The only external network traffic occurs if the user explicitly triggers Microsoft Defender signature updates or WinGet package updates via official Windows components.

---

## 8. Safety Principles

- **Standard-User Default**: Never auto-elevates on launch, never persists Advanced Monitoring across restarts.
- **Zero Kernel Drivers**: Never installs, bundles, or loads unsigned or vulnerable kernel drivers (no PawnIO, no WinRing0, no `LibreHardwareMonitorLib`).
- **No Unattended System Modifications**: Never automatically cleans temporary files, runs `SFC`/`DISM`, modifies registry/BIOS/power plans, adjusts fans/clocks/voltages, terminates processes, changes antivirus settings, or installs updates.
- **Preview & Explicit Confirmation**: Temporary cleanup previews exact file candidates and recoverable space before deletion; Windows servicing and software updates require explicit user confirmation.
- **Truthful Reporting**: Missing, unsupported, or access-denied hardware sensors are displayed explicitly and excluded from averages/charts—never replaced with `0` or unrelated ACPI thermal zones.

---

## 9. Known Hardware & Runtime Limitations

- **CPU Package Temperature, RAPL Power & Thermal Throttling**: Windows does not expose MSR/SMU CPU package sensors to standard user-mode APIs without a kernel driver. Because VERGIL refuses to bundle kernel drivers (such as PawnIO/WinRing0), these sensors report `AccessDenied` / unavailable in Standard Mode (and may remain unavailable in Advanced Mode depending on platform ACPI/firmware support). Unrelated motherboard ACPI zones are never relabeled as CPU package temperature.
- **Per-Core CPU Frequencies**: On systems where Windows exposes only the global `_Total` `% Processor Performance` counter (or uniform platform clocks), VERGIL reports the global CPU frequency honestly and marks individual per-core clocks as unsupported rather than duplicating one value across every core.
- **Motherboard & Embedded Controller Fan RPM**: Super I/O and EC probing require kernel/port-I/O access outside VERGIL's safety boundary; fan RPM sensors are generally unavailable.
- **Hybrid Multi-GPU Laptops**: Passive DXGI/PDH monitoring is active by default so sleeping discrete GPUs remain in D3 power-saving state. Opt-in Advanced Monitoring queries official System32 `nvml.dll` / `atiadlxx.dll` only after verifying PnP D0 active power state, so sleeping dGPUs report `TemporarilyUnavailable` instead of waking on every poll.
- **Storage Health vs. Full SMART**: Windows OS `MSFT_PhysicalDisk.HealthStatus` (`Healthy`) alone does **not** prove full SMART verification. When SMART reliability telemetry is unavailable (common in Standard Mode or behind certain storage/NVMe controllers), Diagnostics explicitly reports **Inconclusive / Partial Coverage** rather than a green full pass.
- **Microsoft Defender with Third-Party Antivirus**: When a third-party antivirus (e.g., Avast) manages active protection, Defender signature updates and Quick Scans are disabled with an explanation; VERGIL never alters third-party antivirus configuration.

---

## 10. Automated Test Results & Runtime Measurements

Verified on Windows 11 x64 (`it-IT`, standard user `Elevated: False`, hybrid multi-GPU laptop) prior to packaging `0.1.0-alpha`:

### Build & Regression Suites

| Suite | Command / Target | Result |
| :--- | :--- | :--- |
| **Frontend Typecheck & Bundle** | `npm run typecheck && npm run build` (`src/vergil-ui`) | **Passed** (`0` errors; `1,655` modules bundled; `16 / 16` TS capability/localization assertions) |
| **Complete .NET Release Build** | `dotnet build Vergil.slnx -c Release` | **Passed** (`0` warnings, `0` errors) |
| **C# xUnit Regression Suite** | `dotnet test Vergil.slnx -c Release --no-build` | **167 / 167 passed** (`0` failed, `0` skipped, ~5 s) |
| **Native C++ Launcher Tests** | `Vergil.Launcher.Tests.exe` (ACL, reparse, path, env, job/argument guards) | **49 / 49 passed** (`0` failed) |

### 30-Second Standard-User Runtime Observation (Backend Monitoring & SQLite Host)

Measured in an isolated 30-second standard-user validation run (`Standard Monitoring`, live interval transitions `2s -> 5s -> 2s`, SQLite WAL schema v5):

- **Monitoring Default**: `Standard` (`asInvoker`, zero elevation prompts)
- **Sampling Latency**: `min = 30.1 ms`, `avg = 91.2 ms` (steady-state `~30 ms`), `max = 518.5 ms` (initial cold WMI/PDH sample)
- **Host Process Overhead**: `0.35%` average CPU; `73.6 MiB` Working Set; `32.9 MiB` Private Memory *(note: the full desktop WPF + WebView2 Chromium UI adds ~80–120 MiB Working Set in interactive use)*
- **Telemetry & Guardrail Checks Verified Live**:
  - Global-only CPU clock attribution (`3870 MHz` global, per-core marked `Unsupported` — zero duplication)
  - CPU package temperature reported `AccessDenied` (never fabricated as `0 °C`)
  - Hybrid GPU detected (`2` adapters, passive-only default, zero active vendor polling)
  - Storage diagnostic returned `Inconclusive` (partial coverage — OS Healthy only, SMART unavailable)
  - Isolated temporary cleanup preview enumerated safe candidate without deleting real system files
  - Defender status detected `ReplacedByThirdParty` (`canQuickScan = False`, `canSigUpdate = False`)
  - WinGet capability probe succeeded (`v1.29.380.0`) via verified Microsoft App Installer package binding
  - SQLite v5 WAL healthy (`94,208` bytes, persisted telemetry samples + activity events)

---

## 11. Remaining Unverified Functionality

The following scenarios have **not** been fully verified end-to-end across diverse hardware and remain open for manual user validation:

1. **Cross-Hardware Validation**: Testing on Intel/AMD/NVIDIA desktop towers, single-GPU systems, AMD Radeon (`atiadlxx.dll`) systems, and non-hybrid laptops (current live measurements come from a single hybrid multi-GPU Windows 11 laptop).
2. **Live Elevated Servicing & Destructive Operations**: Full live UAC-approved execution of `SFC /scannow`, `DISM /StartComponentCleanup`, `DISM /RestoreHealth`, Microsoft Defender Quick Scans/signature updates (on a machine where Defender is the active AV), and WinGet live package installations were intentionally not triggered during automated validation to avoid mutating the host system; their contracts, allowlists, previews, and guardrails are verified via automated tests.
3. **Interactive Packaged-Install Verification with Active Antivirus**: Manual installation of `VERGIL-0.1.0-alpha-win-x64` into `C:\Program Files\VERGIL` and interactive walkthrough under active real-time antivirus protections (see below).

---

## 12. Unsigned Alpha & Antivirus Compatibility Notice

- **Unsigned Binaries**: `Vergil.Desktop.exe`, `Vergil.Launcher.exe`, and `Vergil.Elevated.exe` in `0.1.0-alpha` are **not Authenticode-signed**. Windows SmartScreen or third-party antivirus heuristic shields (such as Avast Behavior Shield `IDP.Generic`) may flag newly built unsigned executables that invoke system utilities or elevation boundaries.
- **Prior Behavior Shield Investigation & Fix**: During Task 008 development, Avast Behavior Shield flagged `Vergil.Desktop.exe` when clicking *Check for updates*. Investigation confirmed the WinGet execution path had launched an indirect/unverified path; the implementation was hardened to bind WinGet directly to the verified Microsoft-signed App Installer package (`Microsoft.DesktopAppInstaller`), with full regression coverage.
- **Manual Verification Guidance**: Verify the packaged `0.1.0-alpha` release manually with your antivirus protections **enabled**. **Do not** disable real-time protection or add blind antivirus exclusions to force execution; if a heuristic alert occurs, inspect the exact process/path reported and verify hashes against `SHA256SUMS.txt`.

---

## 13. Transparent AI-Assisted Vibe Coding Workflow

VERGIL was created as an educational Vibe Coding project for the **Boolean AI Web Developer** course using human-led architecture, security oversight, and iterative validation paired with AI tooling:

- **Human Oversight & Verification**: Product direction, task decomposition (Tasks 001–010), strict safety/privilege boundaries, visual inspection of 22 live application screenshots to identify UX/localization/telemetry defects, antivirus behavior review, and final release approval.
- **ChatGPT**: Initial product specification, structured Prompt Engineering, safety guardrail definition, and task review prompts.
- **Google Stitch**: UI/UX exploration, dark-graphite visual design system, and all seven primary screen prototypes (`docs/design/`).
- **Google Antigravity (Gemini)**: End-to-end C#/.NET 10, native C++20 Win32 launcher, SQLite persistence, React/TypeScript frontend implementation, security hardening, automated regression test authoring (`159` C# + `49` C++ tests), runtime benchmarking, and release packaging.
- **Git & GitHub**: Version control, prompt archive, architectural specifications, and audit history.

---

## 14. Additional Documentation

- [Architecture & Security Boundaries](docs/ARCHITECTURE.md)
- [Project Vision](docs/PROJECT_VISION.md)
- [Requirements](docs/REQUIREMENTS.md)
- [Safety Guardrails](docs/SAFETY_GUARDRAILS.md)
- [AI Workflow](docs/AI_WORKFLOW.md)
- [Design System](docs/design/DESIGN_SYSTEM.md) & [Design Review (02)](docs/design/DESIGN_REVIEW_02.md)
- [Hardware Engine Validation Review (002)](docs/reviews/002_hardware_engine_validation.md)
- [Prompt Engineering Archive](docs/prompts/README.md)
- [Third-Party Notices](THIRD_PARTY_NOTICES.md)
