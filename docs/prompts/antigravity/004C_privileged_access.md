# VERGIL — Task 004C: Privileged Access & Advanced Monitoring

## Task

Implement controlled administrative access and restore advanced hardware monitoring capabilities.

The project owner has approved a revision of the previous privilege restrictions. Administrative elevation and verified third-party monitoring drivers are now permitted under explicit user consent and controlled architectural boundaries.

Do not perform another full repository audit.

## Action

### 1. Privilege architecture

Create a separate native C# component named Vergil.Elevated.

- Keep WPF and WebView2 running as standard user.
- Request elevation through Windows UAC only when needed.
- Implement authenticated, access-controlled local IPC with strictly typed, allowlisted operations.
- Validate caller identity, message structure and operation parameters.
- Never expose arbitrary command execution.
- Use trusted executable and dependency locations protected against unprivileged modification before elevated runtime deployment.
- Support explicit shutdown and graceful fallback when elevation is denied.

Design this component for future reuse by hardware monitoring, diagnostics, Microsoft Defender and maintenance.

Do not implement maintenance operations yet.

### 2. Advanced hardware monitoring

Implement the actual sensor providers, prioritizing:

- CPU package temperature and power.
- GPU temperature, frequency, utilization and power.
- SSD temperature and supported SMART attributes.
- Fan RPM where safely supported.

Prefer documented Windows APIs and official vendor telemetry interfaces when sufficient.

Evaluate LibreHardwareMonitor and PawnIO for measurements requiring low-level hardware access.

LibreHardwareMonitor may be reintroduced exclusively within the dedicated sensor component after verifying its version, access mechanisms and configuration.

If PawnIO is required, identify the official distribution, compatible version, signature verification requirements and installation procedure. Stop short of installing or activating it without separate explicit human authorization.

Do not restore the previous zero-reading defect.

Reuse the existing telemetry contracts, validation pipeline, history service and React components.

### 3. Monitoring modes

Implement two selectable modes:

- Standard Monitoring: existing Windows API monitoring.
- Advanced Monitoring: explicitly authorized additional sensor access.

Standard mode remains the default.

Advanced mode must clearly explain privilege and driver requirements. Handle unavailable prerequisites, rejected elevation and unsupported hardware gracefully.

Avoid unnecessarily waking inactive dedicated GPUs. If active GPU polling may wake the device, disclose this behavior and require explicit opt-in.

### 4. First Windows security integration

Implement read-only Microsoft Defender status retrieval using supported Windows interfaces.

Use standard privileges where sufficient and the elevated component only where necessary.

Handle Defender disabled, passive, unavailable or replaced by a third-party antivirus without misleading protection indicators.

Do not launch scans, update signatures or modify antivirus configuration during this task.

### 5. Verification

Build the frontend and .NET solution.

Add focused tests covering:

- Privileged operation allowlist.
- Unauthorized IPC requests.
- Rejected elevation.
- Missing sensor prerequisites.
- Invalid hardware measurements.
- Standard-mode fallback.

Perform runtime verification only for approved and safely available access mechanisms. Use isolated tests for privileged operations that cannot yet be safely deployed.

### 6. Documentation

Update only the relevant privilege restrictions in SAFETY_GUARDRAILS.md and the affected architecture and dependency sections.

Record the project owner's approval of controlled elevation.

Do not rewrite existing documentation or repeat previous audits.

## Guardrails

- No parallel subagents.
- No automatic driver installation.
- No elevation of Antigravity or WebView2.
- No privileged execution from untrusted writable deployment locations.
- No custom kernel driver development.
- No hardware tuning, firmware changes or fan control.
- No arbitrary privileged commands.
- No disabling Windows security protections.
- No automatic repairs or maintenance.
- No fabricated telemetry.
- No unrelated refactoring.
- No commits or pushes.

## Goal

Deliver working controlled privilege infrastructure, advanced sensor integrations wherever safely available, and read-only Defender status monitoring.

Prioritize implementation over extensive analysis and documentation.

Report concise build results, implemented capabilities, measured sensor availability, and any specific prerequisite requiring human approval.