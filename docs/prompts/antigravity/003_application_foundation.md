# VERGIL — Task 003: Application Foundation

## Task

Initialize the software architecture and implement the first executable desktop application shell for VERGIL.

VERGIL is a local-first Windows desktop application for hardware monitoring, diagnostics, maintenance and system management.

The product requirements, safety guardrails and seven approved UI/UX prototypes are already documented in the repository.

## Action

### 1. Read project documentation

Before implementing anything, inspect:

- README.md
- docs/PROJECT_VISION.md
- docs/REQUIREMENTS.md
- docs/SAFETY_GUARDRAILS.md
- docs/AI_WORKFLOW.md
- docs/design/DESIGN_SYSTEM.md
- docs/design/DESIGN_REVIEW_02.md
- All seven approved design exports.

The approved requirements and consolidated design system take precedence over generated prototype HTML.

### 2. Technology stack

Use the following approved technical direction:

- C# and .NET 10 LTS.
- WPF for the native Windows desktop host.
- Microsoft WebView2 for local frontend rendering.
- React.
- TypeScript with strict type checking.
- Vite.
- CSS using centralized design tokens.

Future integrations, not to be implemented during this task:

- LibreHardwareMonitor.
- SQLite.
- Windows native APIs.
- Controlled PowerShell operations.
- Separate privilege elevation mechanism.

Verify installed SDKs and toolchain compatibility before scaffolding.

Use compatible stable dependencies and preserve dependency lock files.

Do not upgrade globally installed development tools without explicit authorization.

### 3. Solution structure

Create a maintainable solution with the following logical structure:

- Vergil.slnx
- src/Vergil.Desktop/
- src/Vergil.Core/
- src/Vergil.Infrastructure/
- src/vergil-ui/

Keep the architecture modular without introducing unnecessary abstractions.

Responsibilities:

Vergil.Desktop:
- Native desktop window.
- WebView2 initialization.
- Application lifecycle.
- Local frontend hosting.

Vergil.Core:
- Application contracts.
- Shared domain models.
- Future application services.

Vergil.Infrastructure:
- Future hardware monitoring integrations.
- Future Windows integrations.
- Future local persistence.

vergil-ui:
- React application.
- TypeScript.
- Reusable interface components.
- Navigation.
- Shared design tokens.
- Page layouts.

Do not create empty services or speculative interfaces for functionality that has not yet been designed.

### 4. Desktop host

Implement an executable WPF application that:

- Runs with standard user privileges.
- Hosts the compiled React frontend using WebView2.
- Loads packaged local frontend assets.
- Supports window resizing, minimizing, maximizing and closing.
- Handles missing WebView2 Runtime gracefully.
- Does not require a running Vite development server in production.
- Does not expose arbitrary native command execution.

Use secure local asset loading.

Restrict external navigation and unnecessary WebView2 capabilities.

Validate the origin and structure of any frontend-to-host messages.

Do not expose privileged host objects to JavaScript.

### 5. Frontend application shell

Implement the common VERGIL interface using the approved design system.

Include:

- Original geometric V branding.
- VERGIL product name.
- Hardware Monitoring & System Management description.
- Persistent navigation sidebar.
- Main content area.
- Consistent window controls or native window integration.
- Shared typography, spacing, colors and component styles.

Implement navigation between all seven sections:

1. Dashboard
2. Hardware
3. Diagnostics
4. Maintenance
5. Security & Updates
6. Activity Log
7. Settings

Create the page structure for all seven sections using their approved Stitch exports as visual references.

Prioritize the shared application shell and layout consistency.

Do not copy exported HTML indiscriminately.

Build reusable React components and centralized CSS tokens.

Use locally packaged graphical assets and fonts where available and permitted by their licenses.

No runtime CDN dependencies.

### 6. Unimplemented functionality

All hardware monitoring and system operation features remain unimplemented during this task.

- Display unavailable or not-yet-implemented states honestly.
- Do not present simulated hardware values as real readings.
- Disable diagnostic and maintenance execution controls.
- Disable security scan and update execution controls.
- Do not display fabricated operation history.
- Do not display invented protection or hardware health states.

If illustrative data is necessary for visual development, isolate it in an explicitly identified development-only preview mode.

### 7. Build integration

Configure a reproducible build process that:

- Installs frontend project dependencies.
- Compiles TypeScript.
- Builds the frontend using Vite.
- Makes the compiled frontend assets available to the desktop application.
- Builds the .NET solution.

The desktop application must be launchable without requiring a separate browser window.

### 8. Documentation

Create docs/ARCHITECTURE.md containing:

- Technology stack.
- Rationale for technology selection.
- Solution structure.
- Component responsibilities.
- Security boundaries.
- Planned privilege separation.
- Local-only runtime architecture.
- Build and launch instructions.
- Current implementation status.
- Remaining technical validation requirements.

Update README.md with accurate current development status and verified launch instructions.

Update .gitignore for relevant .NET and Node.js generated files.

Do not modify the original design exports or archived prompts.

### 9. Validation

Perform safe development verification:

- Restore project dependencies.
- Run the TypeScript compiler.
- Build the React frontend.
- Build the .NET solution.
- Check for compiler errors and warnings.
- Verify local frontend asset availability.
- Verify navigation if runtime testing is possible.

Do not claim successful runtime execution unless actually verified.

Report exact build and test results.

## Guardrails

- Preserve all approved VERGIL safety guardrails.
- Do not run the application with administrator privileges.
- Do not execute PowerShell maintenance scripts.
- Do not execute CHKDSK, SFC, DISM or Defender scans.
- Do not modify Windows settings.
- Do not register background services or startup entries.
- Do not install kernel drivers.
- Do not implement hardware tuning functionality.
- Do not implement system-modifying operations.
- Do not expose arbitrary shell command execution.
- Do not introduce cloud services or external telemetry.
- Do not transmit local system information.
- Do not modify files outside the workspace, except normal development dependency caches.
- Do not create commits or push to GitHub.

## Goal

Deliver the first buildable and launchable VERGIL desktop application shell with a modular React frontend, native WPF host, local WebView2 rendering and seven navigable application sections.

At completion, report:

- Created and modified files.
- Installed project dependencies and versions.
- Architecture decisions.
- Build results.
- Runtime verification results, if performed.
- Exact launch instructions.
- Known limitations.
- Remaining blockers.

Stop after completing this task.