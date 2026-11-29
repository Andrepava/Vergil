# VERGIL

**Hardware Monitoring & System Management**

> **Project Status:** Hardware Engine & Live Monitoring (Task 004 / 004B Audit) — Read-only standard-user hardware monitoring engine audited and integrated into the Dashboard and Hardware sections.  
> **Implementation Status:** **Dashboard** and **Hardware** (CPU, GPU, Memory, Storage, Cooling, Power, Network, Processes) display live telemetry collected strictly through standard Windows user-mode APIs (`asInvoker`). CPU package temperature/power (MSR/SMU), active GPU vendor polling, raw SMART IOCTLs, motherboard/EC fan probing, Diagnostics, Maintenance, Security & Updates, SQLite local persistence (`24h`/`7d` history & Activity Log), and Settings persistence remain **unavailable or unimplemented** and are explicitly marked as such.

## Overview

VERGIL is a local-first Windows desktop application designed to centralize hardware monitoring, system diagnostics, maintenance, security, and software updates.

The project originated as an educational Vibe Coding project during the Boolean AI Web Developer course.

## Technology Stack

- **Desktop Host**: C#, .NET 10 LTS, WPF, Microsoft WebView2 (`1.0.4370.26`)
- **Hardware Monitoring Engine**: Strictly standard-user Windows Native APIs (Kernel, Power, Battery Class Driver IOCTLs, DXGI, IP Helper routing, PDH Performance Counters, WMI, `DriveInfo`, `NetworkInterface`, `Process`), `System.Diagnostics.PerformanceCounter` (`10.0.15`), and `System.Management` (`10.0.2`) — zero kernel drivers and zero `LibreHardwareMonitorLib`/PawnIO access
- **Frontend**: React 19, TypeScript (strict), Vite 6, centralized CSS design tokens (`@fontsource/inter`, `@fontsource/jetbrains-mono`, `lucide-react`)
- **Automated Testing**: xUnit (`2.9.3`)
- **Planned Future Integrations**: SQLite persistence (`24h`/`7d` history and Activity Log), read-only Diagnostics, confirmed Maintenance workflows, Microsoft Defender / WinGet Security & Updates, and separate on-demand privilege elevation for operations that genuinely require administrator rights

## Safety & Standard-User Operation

- Runs strictly with standard Windows user privileges (`level="asInvoker"`).
- Does not install, load, or open kernel drivers (including PawnIO/WinRing0), register privileged services, allocate RWX probe stubs, modify Windows/BIOS/firmware settings, tune clocks/voltages/fans, terminate processes, or transmit telemetry externally.
- Missing, unsupported, or access-denied metrics (such as CPU package temperature/power under standard user privileges) are reported explicitly and are never substituted with zero or unrelated ACPI thermal zones.
- GPU monitoring uses passive Windows DXGI and PDH counters (`GPU Engine`, `GPU Adapter Memory`) so inactive dedicated GPUs on hybrid multi-GPU laptops are not woken by active vendor polling.
- Third-party license notices are preserved in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). See [Hardware Engine Validation Review (002)](docs/reviews/002_hardware_engine_validation.md) for full audit findings and runtime measurements.

## Build, Test & Launch Instructions

### Prerequisites

- Windows 10 or Windows 11 (x64)
- .NET 10 SDK
- Node.js and npm
- Microsoft Edge WebView2 Runtime

### Build, Test & Run

From the repository root:

```powershell
cd src/vergil-ui
npm ci
cd ../..
dotnet build Vergil.slnx -c Release
dotnet test Vergil.slnx -c Release --no-build
dotnet run --project src/Vergil.Desktop/Vergil.Desktop.csproj -c Release --no-build
```

For full architectural, telemetry data-source, privilege-limitation, and security-boundary details, see [Architecture](docs/ARCHITECTURE.md).

## Development Methodology

- Application code generated through AI-assisted Vibe Coding
- Human-led product decisions and requirements
- Structured Prompt Engineering
- Iterative design and development
- Human-supervised review and validation

### Tools Involved

- **ChatGPT**: Product planning, Prompt Engineering, and technical review
- **Google Stitch**: UI/UX design and prototyping
- **Google Antigravity**: Implementation and debugging
- **Git and GitHub**: Version control and project documentation

## Project Documentation

### Architecture & Foundational Specifications
- [Architecture](docs/ARCHITECTURE.md) — Technology stack, monitoring architecture, data sources, limitations, security boundaries, build/test results, and current status
- [Third-Party Notices](THIRD_PARTY_NOTICES.md) — Preserved license notices for .NET and frontend dependencies
- [Project Vision](docs/PROJECT_VISION.md) — Purpose, target audience, core principles, and visual identity
- [Requirements](docs/REQUIREMENTS.md) — Planned platform scope, application sections, and functional specifications
- [Safety Guardrails](docs/SAFETY_GUARDRAILS.md) — Prohibited actions and mandatory safety constraints
- [AI Workflow](docs/AI_WORKFLOW.md) — Human and AI responsibilities, prompting methodologies, and repository policies

### UI/UX Design & Prompt Archive
- [Consolidated Design Review (02)](docs/design/DESIGN_REVIEW_02.md) — Approved visual designs across all seven primary screens and implementation considerations
- [Design System](docs/design/DESIGN_SYSTEM.md) — Canonical visual identity, color palette, typography, shell rules, and token audit
- [Initial Dashboard Design Review (01)](docs/design/DESIGN_REVIEW_01.md) — Historical `v01` Dashboard prototype review
- [Prompt Engineering Archive](docs/prompts/README.md) — Index of Google Stitch (`01`–`13`) and Google Antigravity prompts
