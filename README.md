# VERGIL

**Hardware Monitoring & System Management for Windows 11 (`0.1.0-alpha` — Unsigned Educational Alpha)**

> **Release Status:** `0.1.0-alpha` (Unsigned Educational Alpha — Boolean AI Web Developer Project).  
> All seven application sections (**Dashboard**, **Hardware**, **Diagnostics**, **Maintenance**, **Security & Updates**, **Activity Log**, and **Settings**), local SQLite persistence, English/Italian localization, notifications, Windows system tray integration, and the two-stage privilege-separated elevation boundary are implemented.  
> **Important:** This is an **unsigned educational alpha** release. Neither the compiled binaries nor the PowerShell deployment scripts are Authenticode-signed. Release SHA-256 manifests verify integrity against accidental corruption or modification, **not** cryptographic publisher authenticity. It is **not** certified as production-ready and requires controlled verification under active antivirus protections (see [Unsigned Alpha & Antivirus Compatibility Notice](#unsigned-alpha--antivirus-compatibility-notice)).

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
| **Local Persistence** | `Microsoft.Data.Sqlite` (`10.0.0`) + `SQLitePCLRaw.lib.e_sqlite3` (`2.1.14`) — WAL mode, versioned schema v7 |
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
│  • Standard Monitoring (2s/5s/10s), SQLite WAL v7, Settings, Tray   │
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

# 3. Run C# xUnit regression suite
dotnet test Vergil.slnx -c Release --no-build

# 4. Run standard-user desktop app from build output (Standard Monitoring only)
dotnet run --project src/Vergil.Desktop/Vergil.Desktop.csproj -c Release --no-build
```

### Package the Unsigned `0.1.0-alpha` Release

`scripts/package-alpha-release.ps1` requires a **clean Git working tree** and consistent repository version metadata (`0.1.0-alpha` across `.csproj`, `package.json`, and `package-lock.json`). It rebuilds the native C++ launcher (`Vergil.Launcher.exe`), the React/TypeScript frontend (`wwwroot\`), and the self-contained `.NET 10` (`win-x64`) desktop and elevated components cleanly from the same recorded Git commit, embeds and verifies the commit revision in distributed VERGIL managed assemblies, writes `RELEASE_PROVENANCE.json` and `SHA256SUMS.txt`, verifies the generated ZIP archive against `SHA256SUMS.txt`, and records the final archive SHA-256 separately in `release\VERGIL-0.1.0-alpha-win-x64.zip.sha256` and `release\VERGIL-0.1.0-alpha-win-x64.provenance.json` (**does not install automatically**):

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-alpha-release.ps1
```

### Install or Upgrade (`C:\Program Files\VERGIL`)

Elevated features (Advanced Monitoring, administrative Diagnostics, Windows Servicing) require deployment under `C:\Program Files\VERGIL` with protected NTFS permissions.

1. Close any running VERGIL instance (`Install-Vergil.ps1` refuses to run while `Vergil.Desktop`, `Vergil.Launcher`, `Vergil.Elevated`, `sfc`, or `dism` are active; it does **not** kill running processes).
2. Extract `VERGIL-0.1.0-alpha-win-x64.zip`.
3. Optionally verify the archive hash against `VERGIL-0.1.0-alpha-win-x64.zip.sha256` (integrity check only; does not establish publisher authenticity for an unsigned release).
4. Open an **Administrator** Windows PowerShell prompt inside the extracted package folder and run:

```powershell
# Fresh install or verified in-place upgrade (preserves %LOCALAPPDATA%\VERGIL user data)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Vergil.ps1
```

**Actual deployment layout & safety behavior:**
- `Install-Vergil.ps1` verifies every file in the extracted package against `SHA256SUMS.txt`, flattens `Desktop\` directly into `C:\Program Files\VERGIL\` (so `Vergil.Desktop.exe`, `wwwroot\`, and `Assets\` live directly under `C:\Program Files\VERGIL\`), and deploys `Elevated\` (`Vergil.Launcher.exe` and self-contained `Vergil.Elevated.exe`) into `C:\Program Files\VERGIL\Elevated\`.
- It writes a persistent installation ownership inventory (`C:\Program Files\VERGIL\vergil-install-inventory.json`) bound to `C:\Program Files\VERGIL`, applies hardened NTFS ACLs (`Administrators` + `SYSTEM` Full Control; `Users` Read & Execute; `Administrators` owner), serializes deployment via an exclusive lock and durable recovery journal under `%ProgramData%\VERGIL\deployment\`, and creates/updates the `VERGIL.lnk` Start Menu shortcut only if absent or verified to point to `C:\Program Files\VERGIL\Vergil.Desktop.exe`.
- Upgrading refuses to overwrite unrelated protected directories, directories containing unexpected files, or directories with missing/invalid `vergil-install-inventory.json`. For pre-011E legacy VERGIL installations that lack `vergil-install-inventory.json` but contain a valid `SHA256SUMS.txt` matching every file present, use `-AllowLegacyMigration` after inspecting the directory.
- Optional supported parameters on `Install-Vergil.ps1`: `-SkipStartMenuShortcut`, `-AllowLegacyMigration`, `-RecoverOnly` (reconciles an interrupted deployment transaction without starting a new install).
- Existing `%LOCALAPPDATA%\VERGIL` user data (`vergil.db`, `settings.json`, WebView2 profile) is preserved untouched across upgrades.

### Uninstall

Close any running VERGIL instance first. Open an **Administrator** Windows PowerShell prompt and run:

```powershell
# Remove verified C:\Program Files\VERGIL installation, verified Start Menu shortcut,
# and verified current-account HKCU startup entry (always preserves %LOCALAPPDATA%\VERGIL)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\VERGIL\Uninstall-Vergil.ps1"
```

Supported parameters on `Uninstall-Vergil.ps1`: `-AllowLegacyUninstall` (only for pre-011E installations whose contents strictly match `SHA256SUMS.txt` with zero unexpected files) and `-RecoverOnly`. There is **no** `-RemoveUserData` switch: `Uninstall-Vergil.ps1` intentionally never deletes user-writable `%LOCALAPPDATA%\VERGIL` data from an elevated process.

**Optional standard-user local data & startup cleanup:**
- To optionally delete local settings, SQLite history, and WebView2 cache, open a **standard (non-elevated)** Windows PowerShell prompt and run:
  ```powershell
  Remove-Item -LiteralPath (Join-Path $env:LOCALAPPDATA 'VERGIL') -Recurse -Force
  ```
- If "Start VERGIL with Windows" was enabled under a standard user account different from the administrator account running `Uninstall-Vergil.ps1`, disable it inside **Settings -> General** before uninstalling, or verify that `HKCU:\Software\Microsoft\Windows\CurrentVersion\Run\VERGIL` points to `C:\Program Files\VERGIL\Vergil.Desktop.exe` before removing it (do not blindly remove an unverified `VERGIL` startup entry).

---

## 7. Local-First Architecture, Data Storage & Network Activity Disclosure

VERGIL follows a **local-first architecture** (application state and persistence stay local, and VERGIL itself sends no analytics, crash reports, or proprietary cloud requests), which is **not** the same as the complete absence of network traffic:

- **Telemetry & Activity Database**: `%LOCALAPPDATA%\VERGIL\vergil.db` (SQLite WAL mode, versioned schema v7).
  - Validated hardware telemetry persisted every 30 seconds (7-day automatic retention).
  - Structured Activity Log, Diagnostic runs, Maintenance runs, Security/Update runs, and local notifications (90-day retention).
  - Exportable to CSV/TXT/HTML and clearable from **Settings**.
- **Preferences**: `%LOCALAPPDATA%\VERGIL\settings.json` (versioned schema v1, atomic write-and-replace, automatic backup & reset on corruption).
- **Protected Deployment & Servicing State**: `%ProgramData%\VERGIL\deployment` (ACL-restricted transaction lock and recovery journal) and `%ProgramData%\VERGIL\servicing` (ACL-restricted servicing logs when elevated `SFC`/`DISM` runs).
- **Network Activity Disclosure**:
  - VERGIL's local WebView2 UI is served from a local virtual host (`https://app.vergil.local/`) with a restrictive CSP (`default-src 'self'; connect-src 'self'`), loads no remote CDNs, and performs no VERGIL-owned telemetry or background cloud polling.
  - **External network traffic DOES occur** when the user initiates supported Windows operations through official Windows components:
    - **WinGet Software Updates** (`winget upgrade` / `winget list` via Microsoft App Installer) contacts configured package repositories (such as the Microsoft/WinGet community catalog and vendor download URLs) to check for and download software updates.
    - **Microsoft Defender Security Intelligence Updates** (`Update-MpSignature`) contacts Microsoft Update / Defender definition servers when explicitly triggered.
    - **Windows Servicing** (`DISM /RestoreHealth`) may contact Windows Update to download healthy component repair files when explicitly triggered.
    - Standard OS-level Windows and Microsoft Edge WebView2 runtime maintenance/network checks remain governed by Windows itself.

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

## 10. Automated Verification Suites

VERGIL maintains version-controlled automated regression suites covering managed .NET services, native C++ launcher security checks, frontend behavioral logic, and PowerShell deployment/packaging integrity:

| Suite | Command / Target | Scope |
| :--- | :--- | :--- |
| **Frontend Typecheck, Build & Behavioral Tests** | `npm run typecheck`, `npm run build`, `node --test tests/*.test.ts` (`src/vergil-ui`) | TypeScript strict check, Vite production bundle, history/capability/localization/modal-accessibility behavioral logic |
| **Complete .NET Release Build & xUnit Suite** | `dotnet build Vergil.slnx -c Release` & `dotnet test Vergil.slnx -c Release --no-build` | Telemetry, persistence, maintenance, diagnostics, security, and privilege contracts |
| **Native C++ Launcher Tests** | `Vergil.Launcher.Tests.exe` | ACL, reparse, path, environment, job, and argument guards |
| **PowerShell Deployment & Packaging Suites** | `tests/PowerShell/*.Tests.ps1` | Shared ACL policy equivalence, packaging provenance & destination safety, installed-content ownership, and transactional recovery |

> **Scope Note:** Automated unit and fixture-based suites do not replace controlled real-world Windows installation, UAC elevation, live WebView2 keyboard/assistive-technology testing, or cross-hardware acceptance testing.

---

## 11. Remaining Unverified Functionality

The following scenarios have **not** been fully verified end-to-end across diverse hardware and remain open for manual user validation:

1. **Cross-Hardware Validation**: Testing on Intel/AMD/NVIDIA desktop towers, single-GPU systems, AMD Radeon (`atiadlxx.dll`) systems, and non-hybrid laptops (current live measurements come from a single hybrid multi-GPU Windows 11 laptop).
2. **Live Elevated Servicing & Destructive Operations**: Full live UAC-approved execution of `SFC /scannow`, `DISM /StartComponentCleanup`, `DISM /RestoreHealth`, Microsoft Defender Quick Scans/signature updates (on a machine where Defender is the active AV), and WinGet live package installations were intentionally not triggered during automated validation to avoid mutating the host system; their contracts, allowlists, previews, and guardrails are verified via automated tests.
3. **Interactive Packaged-Install Verification with Active Antivirus**: Manual installation of `VERGIL-0.1.0-alpha-win-x64` into `C:\Program Files\VERGIL` and interactive walkthrough under active real-time antivirus protections (see below).

---

## 12. Unsigned Alpha & Antivirus Compatibility Notice

- **Unsigned Binaries & Scripts**: `Vergil.Desktop.exe`, `Vergil.Launcher.exe`, `Vergil.Elevated.exe`, `Install-Vergil.ps1`, and `Uninstall-Vergil.ps1` in `0.1.0-alpha` are **not Authenticode-signed**. Windows SmartScreen or third-party antivirus heuristic shields (such as Avast Behavior Shield `IDP.Generic`) may prompt on or block unsigned local executables that invoke system utilities or elevation boundaries.
- **Integrity vs. Authenticity**: `SHA256SUMS.txt` and `VERGIL-0.1.0-alpha-win-x64.zip.sha256` detect accidental corruption or modification of the distributed files, but checksums alone do **not** provide cryptographic publisher authenticity for an unsigned release.
- **Prior Behavior Shield Investigation & Hardening**: During development, Avast Behavior Shield flagged `Vergil.Desktop.exe` when invoking WinGet via an indirect path; WinGet resolution was subsequently hardened to bind to the verified Microsoft App Installer package (`Microsoft.DesktopAppInstaller`). Because binaries remain unsigned, heuristic alerts can still occur on any Windows endpoint.
- **Manual Verification Guidance**: Verify packaged releases with antivirus protections **enabled**. **Do not** disable real-time protection or add blind antivirus exclusions to force execution; if a heuristic alert occurs, inspect the exact process/path reported and verify file hashes against `SHA256SUMS.txt`.

---

## 13. Transparent AI-Assisted Vibe Coding Workflow

VERGIL was created as an educational Vibe Coding project for the **Boolean AI Web Developer** course using human-led architecture, security oversight, and iterative validation paired with AI tooling:

- **Human Oversight & Verification**: Product direction, task decomposition (Tasks 001–010), strict safety/privilege boundaries, visual inspection of 22 live application screenshots to identify UX/localization/telemetry defects, antivirus behavior review, and final release approval.
- **ChatGPT**: Initial product specification, structured Prompt Engineering, safety guardrail definition, and task review prompts.
- **Google Stitch**: UI/UX exploration, dark-graphite visual design system, and all seven primary screen prototypes (`docs/design/`).
- **Google Antigravity (Gemini)**: End-to-end C#/.NET 10, native C++20 Win32 launcher, SQLite persistence, React/TypeScript frontend implementation, security hardening, automated regression test authoring, and release packaging.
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
