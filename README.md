# VERGIL

**Hardware Monitoring & System Management**

> **Project Status:** Application Foundation (Task 006) — Executable WPF + WebView2 + React desktop shell implemented.  
> **Implementation Status:** All seven UI sections are navigable in the desktop shell. Hardware monitoring, diagnostics, maintenance, security/updates, and local persistence remain **unimplemented** and are explicitly disabled or shown as unavailable.

## Overview

VERGIL is a local-first Windows desktop application designed to centralize hardware monitoring, system diagnostics, maintenance, security, and software updates.

The project originated as an educational Vibe Coding project during the Boolean AI Web Developer course.

## Technology Stack (Application Foundation)

- **Desktop Host**: C#, .NET 10 LTS, WPF, Microsoft WebView2
- **Frontend**: React, TypeScript (strict), Vite, centralized CSS design tokens
- **Planned Future Integrations**: LibreHardwareMonitor, SQLite, Windows native APIs, controlled PowerShell operations, and a separate privilege elevation mechanism

## Build & Launch Instructions

### Prerequisites

- Windows 10 or Windows 11
- .NET 10 SDK
- Node.js and npm
- Microsoft Edge WebView2 Runtime

### Build & Run

From the repository root:

```powershell
cd src/vergil-ui
npm ci
cd ../..
dotnet build Vergil.slnx -c Release
dotnet run --project src/Vergil.Desktop/Vergil.Desktop.csproj -c Release --no-build
```

For full architectural, security-boundary, and build details, see [Architecture](docs/ARCHITECTURE.md).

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
- [Architecture](docs/ARCHITECTURE.md) — Technology stack, solution structure, security boundaries, build/launch guide, and current status
- [Project Vision](docs/PROJECT_VISION.md) — Purpose, target audience, core principles, and visual identity
- [Requirements](docs/REQUIREMENTS.md) — Planned platform scope, application sections, and functional specifications
- [Safety Guardrails](docs/SAFETY_GUARDRAILS.md) — Prohibited actions and mandatory safety constraints
- [AI Workflow](docs/AI_WORKFLOW.md) — Human and AI responsibilities, prompting methodologies, and repository policies

### UI/UX Design & Prompt Archive
- [Consolidated Design Review (02)](docs/design/DESIGN_REVIEW_02.md) — Approved visual designs across all seven primary screens and implementation considerations
- [Design System](docs/design/DESIGN_SYSTEM.md) — Canonical visual identity, color palette, typography, shell rules, and token audit
- [Initial Dashboard Design Review (01)](docs/design/DESIGN_REVIEW_01.md) — Historical `v01` Dashboard prototype review
- [Prompt Engineering Archive](docs/prompts/README.md) — Index of Google Stitch (`01`–`13`) and Google Antigravity prompts
