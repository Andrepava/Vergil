# VERGIL — Task 004D: Secure Launcher & Advanced Monitoring Completion

Complete the existing privilege infrastructure and enable real Advanced Monitoring.

Implement directly. Do not repeat previous audits.

## 1. Native secure launcher

Create a minimal native x64 C++ Win32 component named Vergil.Launcher.

- No CLR dependency.
- Administrator elevation through UAC.
- Minimal trusted native dependencies and secure DLL loading.
- Launch only the fixed, protected Vergil.Elevated.exe installation.
- Use CreateProcessW with an explicit executable path, protected working directory, validated arguments, no inherited handles and a clean allowlisted environment.
- Never inherit user-controlled CLR, profiler, JIT, diagnostic or DLL search overrides.
- Derive trusted system paths through Windows APIs.
- Reject untrusted paths, reparse points and malformed arguments.
- No arbitrary executable or command execution.

Check whether a suitable native compiler and Windows SDK are already installed. If unavailable, provide the exact official Microsoft Build Tools prerequisites and request manual installation. Do not install them automatically.

## 2. Integration

Replace the desktop's direct UAC launch of Vergil.Elevated with Vergil.Launcher.

Preserve the existing authenticated IPC, caller validation, operation allowlist, self-contained .NET deployment and shutdown behavior.

Remove direct worker elevation from the supported application workflow. Reject invalid launch contexts and fail closed.

Keep Standard Monitoring available when the launcher is missing, validation fails or UAC is denied.

## 3. Advanced monitoring completion

PawnIO must remain uninstalled.

Prioritize working telemetry using existing Windows and official vendor APIs:

- NVIDIA and AMD GPU temperature, frequency and power.
- SSD temperature and SMART attributes.
- Supported fan RPM.
- CPU temperature only if a documented, available interface can provide it without additional kernel drivers.

Identify the actual GPU vendor APIs used. Do not rely on unverified LibreHardwareMonitor paths that require PawnIO.

Preserve explicit GPU polling consent and honest unavailable states.

## 4. Verification and deployment

Build the complete solution and native launcher.

Add focused tests for clean child environment, fixed executable selection, argument validation, trusted deployment and unauthorized IPC rejection.

Publish a complete protected deployment bundle and provide safe manual administrator installation commands to replace the previous experimental helper.

Do not execute elevated binaries automatically.

Provide concise instructions for live verification of Advanced Monitoring, SSD, GPU, Defender, UAC denial and helper shutdown.

Update only directly affected documentation.

## Constraints

- No PawnIO installation.
- No additional kernel drivers.
- No permanent Windows service.
- No hardware tuning.
- No arbitrary privileged commands.
- No disabling security protections.
- No broad repository audit.
- No parallel subagents.
- No unrelated refactoring.
- No commits or pushes.

Deliver working privilege infrastructure and real advanced telemetry wherever supported. Report concrete blockers and residual security limitations. Do not claim completion based solely on successful compilation.