# Safety Guardrails

> **Planning Baseline:** November 28, 2026  
> **Status:** Mandatory design and implementation constraints. Safety constraints are requirements to be implemented and verified, not guarantees of absolute system safety.

VERGIL must not perform uncontrolled or destructive system modifications.

## Prohibited Functionality

The application must **never** implement or perform:

- Registry cleaning
- Windows service disabling
- Prefetch directory cleanup
- BIOS or firmware modification
- Overclocking
- Undervolting
- Hardware power or frequency limit modification
- Fan curve modification
- Automatic driver installation
- Process termination (both manual and automatic process termination through VERGIL are prohibited, aligned with read-only process monitoring in [Requirements](REQUIREMENTS.md))
- `DISM /ResetBase`
- Automatic disk repair, forced volume dismounts, or scheduled disk repairs
- System-modifying background maintenance
- External transmission of hardware telemetry
- Arbitrary command execution or commands constructed from unrestricted user input through the application interface

## Mandatory Safety Behavior

- **Read-only monitoring**: Hardware and process monitoring must remain strictly read-only.
- **Least privilege**: Administrator privileges must be requested only when required.
- **Explicit confirmation**: System-modifying operations require explicit user confirmation.
- **No preselection**: Maintenance actions must never be preselected for automatic execution.
- **Granular software updates**: Software updates must be individually selectable.
- **Transparent reporting**: Operations must report their outcome and errors.
- **Accurate sensor reporting**: Unsupported sensors must never produce fabricated readings.
- **No arbitrary scoring**: System health must not be represented through arbitrary numerical scores.
- **Contextual thermal alerts**: Thermal warnings must account for hardware-specific characteristics and be supported by reliable technical information.
- **Clear operation taxonomy**: Diagnostic, maintenance, and repair operations must be clearly distinguished.

## Preliminary File Cleanup Policy

- Use explicitly approved cleanup locations only.
- Validate canonical target paths before deletion.
- Never delete the cleanup root directory itself.
- Never follow symbolic links, junctions, or other reparse points.
- Skip locked or inaccessible files.
- Never force deletion by changing file ownership or permissions.
- Never delete personal documents, downloads, application installations, or arbitrary user directories.
- Never delete Windows Update caches or protected system directories through generic recursive cleanup.
- Display a preview before requesting confirmation.
- Revalidate deletion targets immediately before execution.
- Record skipped files, failures, and operation results.

The exact cleanup allowlist and implementation safeguards must be defined and tested before enabling the feature.

## Operational Restrictions

- Do not automatically restart or shut down the computer.
- Do not force-close applications.
- Do not schedule disk repairs.
- Do not force volume dismounts.
- Do not execute commands constructed from unrestricted user input.
- Do not automatically execute corrective actions in response to hardware warnings.
- Disable operational features whose safety requirements have not been validated.
