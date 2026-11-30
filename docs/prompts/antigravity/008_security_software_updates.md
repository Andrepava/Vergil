# VERGIL — Task 008: Security & Software Updates

## Objective

Complete the existing Security & Updates section with controlled Microsoft Defender operations and WinGet software update management.

Reuse existing privilege infrastructure, SQLite persistence, Activity Log and UI. Implement directly without reviewing unrelated components.

## 1. Microsoft Defender

Preserve the existing Defender and third-party antivirus status monitoring.

Implement:

- Manual protection status refresh.
- Manual security intelligence update using Update-MpSignature.
- Manual quick scan using Start-MpScan -ScanType QuickScan.
- Operation progress, results and refreshed protection information.

Use supported Windows APIs or trusted fixed Defender commands. Reuse the privileged helper only when required.

Revalidate Defender availability and protection mode before execution.

When Defender is inactive, passive, unavailable or replaced by third-party antivirus, disable unsupported actions and explain why.

Never enable Defender automatically, change antivirus configuration, add exclusions, disable protection or modify third-party antivirus settings.

Disclose that Defender scans may perform remediation according to existing Windows antivirus policies.

## 2. WinGet integration

Detect the installed Windows Package Manager and its capabilities.

Implement:

- Manual discovery of available software updates.
- Application name, package ID, installed version, available version and source.
- Individual and multiple package selection.
- Review of selected updates.
- Explicit confirmation before installation.
- Sequential execution and per-package results.
- Refresh of installed versions after completion.

Use documented WinGet interfaces and structured results where available. Handle localized output conservatively.

Run WinGet under the standard user's identity. Let trusted installers request their own UAC elevation when necessary.

Do not execute user-writable WinGet binaries or package installers through Vergil.Elevated.

Use exact package IDs, approved sources and reviewed target versions. Revalidate package identity and version before execution.

Do not use upgrade --all, force, silent installation, hash bypass, automatic license acceptance, custom manifests, automatic uninstall or reboot flags.

Respect package pins, installer prompts and existing Windows policies.

Handle missing WinGet, unavailable sources, ambiguous package identities, failed updates and restart requirements gracefully.

## 3. Execution safety

- No automatic scans or software updates.
- No preselected updates.
- No arbitrary executable paths or command arguments.
- Use typed allowlisted operations and validated parameters.
- Prevent overlapping incompatible operations.
- Keep monitoring and the UI responsive.
- Do not forcibly terminate active installers.
- Preserve the existing servicing lifecycle protections.
- Report actual progress when available; otherwise use indeterminate progress.
- Never classify ambiguous results as successful.

## 4. UI & persistence

Complete the existing Security & Updates page.

Keep antivirus status, software update selection and operation results clearly separated.

Show explicit review and confirmation before starting updates or Defender actions.

Disclose network access to Microsoft and software distribution sources.

Persist security and update operation results in SQLite and Activity Log.

Never transmit VERGIL telemetry or activity records externally.

## 5. Verification

Add focused tests for:

- Defender availability and third-party antivirus restrictions.
- WinGet package and argument validation.
- Exact package selection.
- Confirmation enforcement.
- Localized and ambiguous results.
- Failed updates and restart-required states.
- Unauthorized IPC rejection.
- Persistence of operation results.

Build the complete solution and run the test suite.

Perform standard-user runtime verification of Defender status and WinGet update discovery.

Use simulated execution for actual updates and Defender operations. Do not install software updates or execute antivirus scans automatically during development testing.

Republish affected elevated components and provide exact manual deployment instructions if needed.

Update only directly affected documentation.

## Constraints

- No automatic installations or scans.
- No arbitrary elevated commands.
- No antivirus configuration changes.
- No driver installation or PawnIO.
- No automatic restart.
- No weakening Windows security protections.
- No broad repository review.
- No parallel subagents.
- No unrelated refactoring.
- No commits or pushes.

Deliver a functional Security & Updates section and concise implementation, testing and deployment results.