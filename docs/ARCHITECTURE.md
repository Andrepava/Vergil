# Architecture

- **Baseline Date**: November 29, 2026
- **Current Stage**: Application Foundation (executable desktop shell; hardware monitoring, diagnostics, maintenance, security/updates, and local persistence remain unimplemented).

---

## 1. Technology Stack & Rationale

### Approved Core Stack

| Layer | Technology | Rationale |
| :--- | :--- | :--- |
| **Desktop Host** | **C# / .NET 10 LTS + WPF** | Native Windows 10/11 desktop lifecycle, standard-user execution (`asInvoker`), PerMonitorV2 DPI awareness, and clean boundary for future Windows/hardware APIs. |
| **Local UI Rendering** | **Microsoft WebView2** | Hardware-accelerated modern Chromium rendering inside WPF without requiring a separate browser window or shipping a full Electron runtime. |
| **Frontend UI** | **React + TypeScript (`strict`)** | Componentized interface architecture matching the seven approved UI/UX designs with compile-time type safety. |
| **Frontend Build & Assets** | **Vite + CSS Design Tokens (`@fontsource`, `lucide-react`)** | Fast reproducible local production bundles (`wwwroot/`) with bundled `Inter` and `JetBrains Mono` fonts and inline SVG graphics—no runtime CDN dependencies. |

### Planned Future Integrations (Not Yet Implemented)

- **LibreHardwareMonitor**: Read-only hardware sensor discovery and telemetry.
- **SQLite**: Local-first persistent storage for monitoring history, warnings, and activity logs.
- **Windows Native APIs**: System information, pending restart status, battery/power reports, and startup inspection.
- **Controlled PowerShell / CLI Operations**: Strictly allowlisted, user-confirmed diagnostics, maintenance, Defender, and WinGet workflows.
- **Separate Privilege Elevation Mechanism**: Isolated on-demand elevation for operations requiring administrator rights, keeping the desktop UI unprivileged.

---

## 2. Solution Structure

```text
VERGIL/
├── Vergil.slnx
└── src/
    ├── Vergil.Core/            # Shared contracts, domain models, and IPC message definitions
    ├── Vergil.Infrastructure/  # Future hardware, Windows OS, and SQLite integrations
    ├── Vergil.Desktop/         # Native WPF window, WebView2 host, lifecycle, and local asset hosting
    └── vergil-ui/              # React + TypeScript + Vite frontend and centralized CSS design tokens
```

### Component Responsibilities

- **`Vergil.Core`** (`net10.0`)
  - Defines `NavigationSection`, `SectionDescriptor`, `FeatureImplementationState`, `SubsystemCapability`, `ApplicationMetadata`, `IApplicationMetadataProvider`, and strictly typed `HostBridgeRequest` / `HostBridgeResponse` contracts.
  - Zero UI or OS-driver dependencies.
- **`Vergil.Infrastructure`** (`net10.0`)
  - Houses future hardware monitoring, Windows integration, and SQLite persistence implementations.
  - Currently provides `FoundationMetadataProvider`, which reports explicit `NotImplemented` states for unbuilt subsystems without fabricating readings.
- **`Vergil.Desktop`** (`net10.0-windows`, `UseWPF=true`)
  - Hosts `MainWindow` with native Windows dark titlebar integration (`DwmSetWindowAttribute`), resizing, minimizing, maximizing, and closing.
  - Checks Microsoft Edge WebView2 Runtime availability before initialization and renders a clear native fallback panel if the runtime or `wwwroot/index.html` is unavailable.
  - Stores WebView2 browser profile/cache state under `%LocalAppData%\VERGIL\WebView2`, keeping the repository and installation folder clean.
- **`vergil-ui`** (`React 19`, `TypeScript 5`, `Vite 6`)
  - Implements the centralized CSS tokens (`tokens.css`, `global.css`), inline geometric `V` SVG logo, `AppShell` (top bar, `Ctrl + K` quick jump, persistent 7-section sidebar), and all seven section views.
  - Compiles directly into `src/Vergil.Desktop/wwwroot/` (gitignored build artifact copied into `$(OutputPath)wwwroot/`).

---

## 3. Security Boundaries & Privilege Separation

### Host & WebView2 Hardening (`Vergil.Desktop`)

- **Standard User Privileges**: `app.manifest` enforces `level="asInvoker"`; the desktop application never requests administrator privileges at startup.
- **Local Virtual Host Mapping**: Compiled frontend assets are served strictly from `https://app.vergil.local/index.html` mapped to the application's local `wwwroot/` directory using `CoreWebView2HostResourceAccessKind.DenyCors`.
- **Navigation & Popup Restrictions**: `NavigationStarting` cancels any navigation outside `https://app.vergil.local/`; `NewWindowRequested` blocks popup windows and external tabs.
- **Disabled Capabilities**: `AreHostObjectsAllowed = false`, `AreDefaultScriptDialogsEnabled = false`, `AreDefaultContextMenusEnabled = false`, `AreBrowserAcceleratorKeysEnabled = false`, `IsStatusBarEnabled = false`, and `IsZoomControlEnabled = false`.
- **Content Security Policy**: `index.html` restricts `default-src`, `script-src`, `font-src`, and `connect-src` to `'self'`, blocking external network calls and runtime CDNs.
- **Strict IPC Allowlist**: `WebViewHostSecurity` verifies message origin (`https://app.vergil.local/`), validates JSON structure, and accepts only allowlisted actions (`app:getMetadata`, `app:navigationChanged`). No arbitrary native or shell command execution is exposed to JavaScript.

### Planned Privilege Separation

- Monitoring, UI rendering, navigation, and read-only inspection remain unprivileged inside `Vergil.Desktop`.
- Future operations that genuinely require elevation (such as `DISM`, `SFC`, or specific system maintenance tasks) will run through an explicit, separate elevation boundary only after user preview and confirmation.

---

## 4. Local-Only Runtime Architecture

- No mandatory accounts, cloud services, external telemetry, or background web servers.
- Production builds load precompiled HTML/JS/CSS and locally bundled `.woff2` fonts (`Inter`, `JetBrains Mono`) directly from `wwwroot/` without requiring Vite or Node.js at runtime.

---

## 5. Build & Launch Instructions

### Prerequisites

- Windows 10 or Windows 11 (x64)
- .NET 10 SDK (`10.0.404` or compatible .NET 10 SDK)
- Node.js & npm (for compiling `src/vergil-ui/`)
- Microsoft Edge WebView2 Runtime (Evergreen)

### Build Frontend Only

```powershell
cd src/vergil-ui
npm ci
npm run build
```

### Build Full Solution (.NET + Integrated Frontend Build)

```powershell
dotnet build Vergil.slnx -c Release
```

*(Building `Vergil.Desktop` automatically runs `npm run build` in `src/vergil-ui/` when `SkipFrontendBuild` is not `true` and copies `wwwroot/` into the desktop output directory.)*

### Launch Application

```powershell
dotnet run --project src/Vergil.Desktop/Vergil.Desktop.csproj -c Release --no-build
```

---

## 6. Current Implementation Status

- **Implemented**:
  - `.NET 10` modular solution (`Vergil.slnx`, `Vergil.Core`, `Vergil.Infrastructure`, `Vergil.Desktop`)
  - Hardened WPF + WebView2 desktop host with local virtual host mapping, fallback diagnostics, and typed JSON IPC
  - React + TypeScript + Vite frontend shell with centralized design tokens, local fonts, inline SVG branding, `Ctrl + K` quick jump, and seven navigable views
- **Unimplemented (Explicitly Disabled / Marked Unavailable)**:
  - Real-time hardware sensor discovery and polling (`LibreHardwareMonitor`)
  - Historical sampling and SQLite persistence
  - System diagnostics (`CHKDSK`, `DISM`, battery reports, startup/error inspection)
  - Maintenance workflows (previewed cleanup, Recycle Bin, `DISM`, `SFC`)
  - Security & Updates (`Microsoft Defender`, `WinGet`)
  - Localization switching (Italian strings), system tray background mode, and settings persistence

---

## 7. Remaining Technical Validation Requirements

- Hardware sensor coverage and power-management behavior (avoiding waking sleeping drives/GPUs) across Intel, AMD, and NVIDIA desktop/laptop configurations.
- Safe `CHKDSK` diagnostic command flags and side-effect verification on NTFS volumes.
- `DISM /Online /Cleanup-Image /StartComponentCleanup` and `SFC /scannow` execution, output parsing, and separate privilege elevation behavior.
- Canonical path validation, allowlists, and reparse-point safety tests before enabling file cleanup.
- Empirical validation of proposed `2s` UI refresh, `30s` historical sampling, and `7d`/`90d` SQLite retention overhead.
