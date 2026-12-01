# VERGIL — Task 010: Final Validation, UX Refinement & Alpha Release

## Objective

Finalize VERGIL for its first educational alpha release.

Tasks 001–009 are implemented. The latest reported baseline is 159 passing C# regression tests and a clean Release build.

A manual visual review of 22 application screenshots identified specific functional, localization and usability defects.

Implement the corrections below sequentially. Preserve the existing architecture, functionality, security boundaries and Stitch-derived visual identity.

This is a consolidation task, not a redesign or general repository audit.

## Phase 1 — Targeted functional corrections

1. Correct the Dashboard Passive GPU Mode indicator. Derive the displayed mode from actual per-adapter telemetry and active vendor polling state. Distinguish hybrid hardware configuration from current acquisition mode.

2. Verify per-core CPU frequency attribution. If only a global frequency is available, display it as such. Never present duplicated global measurements as independently measured core frequencies.

3. Correct sensor availability explanations across CPU, GPU and Cooling views. Missing CPU package temperature, package power and fan RPM must not be attributed to standard-user privileges when Advanced Monitoring is already active. Clearly explain actual limitations.

4. Preserve separate integrated and dedicated GPU sensor series and hardware identities.

5. Correct the duplicated physical storage capacity display, currently showing values such as "953.9 GiB (953.9 GiB)".

6. Apply mathematically correct decimal/binary unit conversion consistently across Dashboard, Hardware, processes, network throughput, database size and applicable operation results. Preserve canonical stored values and distinguish bits from bytes.

7. Apply locale-aware numeric formatting consistently, including chart statistics, CPU frequencies, percentages and disk throughput.

8. Ensure diagnostic results distinguish completed checks, partial coverage and unavailable measurements. Standard Windows storage health must never imply complete SMART verification.

9. Verify chart current/minimum/average/maximum attribution, timestamps, missing-data gaps and available history ranges. Do not fabricate readings or extrapolate unavailable history.

10. Correct misleading technical terminology, including NVAPI versus NVML where applicable. Verify descriptions against actual implemented providers.

Do not introduce new hardware providers or install PawnIO.

## Phase 2 — Complete English and Italian localization

The current Italian implementation translates navigation, page headers and most settings, but leaves substantial portions of the application in English.

Complete localization across every existing page and component:

- Dashboard and all metric cards.
- All eight Hardware views.
- Diagnostics.
- Maintenance.
- Security & Updates.
- Activity Log.
- Settings.
- Notification center.
- System tray.
- Confirmation dialogs, filters, table headers, empty states, tooltips, badges and errors.

Translate application-generated dynamic messages using stable identifiers and parameters where practical.

Preserve original Windows command output, hardware model names, product names, technical identifiers and recognized acronyms such as CPU, GPU, SSD, SMART, NVML and ACPI.

Use natural Italian terminology. Avoid unnecessary literal translations of technical terms.

Existing historical database records must remain intact. Localize known historical events at rendering time where possible and preserve original details.

Verify actual component coverage, not merely translation dictionary key parity.

English remains the default language for new installations.

## Phase 3 — UX and visual consistency

Preserve the established dark graphite design system, typography, sidebar, colors, spacing conventions and metric-card identity.

### Diagnostics

Reorganize the existing Diagnostics page into three clear views:

- Overview.
- Custom checks.
- History.

The overview should provide a clear quick-standard-diagnostics entry point and four category summaries.

The custom checks view must support existing individual selection, categories, administrative requirements, volume selection, execution progress and cancellation restrictions.

The history view must display persisted diagnostic results and expandable technical details.

Keep selection and execution states distinct. Provide an accessible execution button without requiring users to scroll back to the top.

Show understandable summaries first and technical details on demand.

Do not automatically run any diagnostic operation.

### Maintenance

Separate available operations from maintenance history.

Preserve System Cleanup, Windows Maintenance and System Repair categories.

Replace confusing duplicate Preview/Review buttons with one clear initial action leading to a dedicated preview or review panel.

Display estimated recoverable space, affected scope, exclusions, consequences and required privileges.

Ensure the user is automatically brought to the relevant review panel.

Preserve explicit confirmation, fresh preview validation, filesystem safety protections and all servicing lifecycle restrictions.

Do not introduce one-click destructive cleanup or automatic repairs.

### Remaining interface refinements

- Restore dark design-system styling for all buttons, especially Settings.
- Visually distinguish destructive actions without relying exclusively on color.
- Restore useful database health, retention, sample-count and history-range information from Task 005.
- Improve use of horizontal space at maximized desktop sizes.
- Ensure layouts remain usable in smaller windows and with longer Italian labels.
- Standardize button hierarchy, disabled states, badges, checkboxes and spacing.
- Avoid inconsistent or misleading status indicators.
- Preserve progressive disclosure for technical details.
- Apply the existing VERGIL logo to the native window, executable, taskbar and tray.

Do not replace the existing visual identity or rebuild the frontend from scratch.

## Phase 4 — Final runtime validation

Perform targeted verification of existing functionality.

Verify:

- Standard-user startup and explicit Advanced Monitoring authorization.
- Denied UAC fallback and clean elevated helper shutdown.
- Standard mode after application restart.
- CPU/GPU/storage telemetry and truthful sensor availability.
- Persistent settings and language switching.
- Correct decimal/binary unit conversions.
- Monitoring intervals of 2, 5 and 10 seconds.
- SQLite history restoration and schema v5 compatibility.
- Activity Log filtering and exports.
- Notification center, tray behavior and graceful exit.
- Single-instance enforcement.
- Startup registration eligibility from a stable installation path.
- Standard-user diagnostic operations.
- Non-destructive maintenance previews.
- Defender status and third-party antivirus restrictions.
- WinGet update discovery and review workflow.

Use isolated test data for destructive operations.

Verify administrative diagnostic and servicing execution through existing automated tests and controlled simulations. Do not run real repairs, empty the user's Recycle Bin, install software updates or execute Defender scans automatically.

Measure actual idle and background resource consumption over a representative runtime interval. Report CPU usage, memory consumption, sampling duration and database behavior. Distinguish working set from private memory where available.

Run the complete frontend, C# and native launcher regression suites.

Report any failed, skipped or unverified checks explicitly.

### Antivirus compatibility

Previous Avast Behavior Shield detections occurred during WinGet discovery and an Antigravity PowerShell operation.

WinGet executable provenance and discovery execution defects were subsequently corrected.

Do not assume these detections were confirmed false positives.

Do not modify antivirus settings, create exclusions, disable protections, obfuscate binaries or attempt antivirus evasion.

Final antivirus compatibility must be manually verified by the user with all protections active and without VERGIL exclusions.

If blocked, report the limitation rather than circumventing it.

## Phase 5 — Alpha release packaging

Set the application version consistently to 0.1.0-alpha.

Prepare a reproducible Windows 11 x64 distribution containing:

- VERGIL Desktop.
- Required frontend assets.
- Required runtime dependencies.
- Native Vergil.Launcher.
- Self-contained Vergil.Elevated.
- Third-party notices and required license files.

Provide a documented installation, upgrade and uninstallation mechanism.

Preserve the existing protected Program Files deployment requirement for privileged components, restrictive ACLs and trusted dependency loading.

Never install or execute elevated components from user-writable deployment locations.

The desktop application must always start as a standard user.

Installation must not automatically register Windows startup, launch Advanced Monitoring, install drivers, enable maintenance operations or alter Windows security settings.

Provide safe handling of existing installations and explicit choices regarding retention or deletion of VERGIL-owned local data during uninstallation.

Do not delete unrelated user files or interrupt active Windows servicing operations.

Prepare release artifacts without installing them automatically.

Clearly identify the release as unsigned if no trusted signing certificate is available.

## Phase 6 — Final documentation

Finalize README.md for the Boolean AI Web Developer educational submission.

Include:

- Project purpose and functionality.
- Screenshots or existing design references without personal data.
- Technology stack.
- Architecture and privilege separation.
- Build and installation instructions.
- Supported Windows platform.
- Local data storage and privacy behavior.
- Safety principles.
- Known hardware and runtime limitations.
- Automated test results.
- Remaining unverified functionality.
- Unsigned alpha release and antivirus compatibility limitations.
- Transparent explanation of the AI-assisted vibe coding workflow.

Credit the actual tools used for design, implementation, technical guidance and iterative validation.

Update only relevant existing documentation and third-party notices.

## Final constraints

- No new features.
- No architectural redesign.
- No general repository audit.
- No additional drivers or PawnIO.
- No automatic elevation, repair, cleanup, scans or updates.
- No arbitrary command execution.
- No weakening of existing security boundaries.
- No antivirus configuration changes.
- No parallel subagents.
- No unrelated refactoring.
- No automatic installation.
- No commits or pushes.

Work sequentially through these phases.

Prioritize correctness, security and usability over cosmetic improvements.

Deliver a concise final report containing implemented corrections, build results, regression results, runtime measurements, known limitations, release artifact paths and exact manual verification or deployment instructions.

Do not claim production readiness or complete security certification.