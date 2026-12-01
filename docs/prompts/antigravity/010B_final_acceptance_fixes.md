# VERGIL — Task 010B: Final Acceptance Fixes

## Context

Task 010 completed successfully with 159 passing C# tests, 49 native launcher assertions and a packaged unsigned 0.1.0-alpha release.

Manual acceptance testing identified the following remaining issues.

Implement only the corrections below. Do not perform another general repository review.

## 1. Adaptive hardware interface

Make hardware views capability-aware.

- Hide permanently unsupported CPU temperature and package power cards.
- Hide temperature charts when the associated sensor is confirmed unsupported.
- Hide the entire fan RPM panel when no supported fan sensors are detected.
- Hide unsupported integrated GPU thermal, frequency, power and fan cards.
- Preserve working integrated GPU utilization and memory telemetry.
- Preserve working dedicated GPU telemetry and ACPI thermal zones.
- Reflow metric cards to avoid empty layout spaces.

Distinguish unsupported sensors from temporarily unavailable, sleeping, stale, permission-restricted or disabled sensors.

Do not hide supported sensors merely because they currently have no valid reading.

Preserve hardware providers and capability detection for other computers.

Expose unsupported sensor information in a compact expandable technical details panel.

Do not install drivers or introduce new hardware providers.

## 2. Diagnostic findings and native Windows tool navigation

Improve actionable diagnostic results.

For CHKDSK:

- Classify exit code 3 conservatively. Do not automatically interpret it as confirmed filesystem corruption.
- Distinguish incomplete checks, confirmed findings and inconclusive results.
- Preserve the final diagnostic output summary when bounded output capture is truncated.
- Include clear backup and follow-up recommendations when appropriate.
- Add an explicit action to open the corresponding volume's native Windows properties or error-checking interface.

Use supported Windows Shell APIs where available. If direct navigation to the Tools tab is unsupported, open the relevant volume properties or File Explorer and provide clear instructions.

Only accept validated local volume identifiers.

Use fixed, typed, allowlisted host navigation actions.

Never execute CHKDSK repair flags, arbitrary commands, forced dismounts or scheduled reboot repairs.

Where relevant, link other diagnostic findings to existing VERGIL maintenance reviews or appropriate native Windows tools.

Navigation must never automatically execute maintenance or repair operations.

## 3. Fix WinGet update installation

Manual acceptance testing confirmed successful WinGet discovery with Avast enabled and no VERGIL exclusions.

However, selecting one available update, reviewing it, checking explicit confirmation and pressing the final update button produced no visible execution or error.

Reproduce and trace only this execution path:

- SecurityPage confirmation button and click handler.
- Selected package payload.
- Host bridge request and validation.
- MainWindow dispatch.
- SecurityUpdateService execution.
- WinGet provenance validation.
- Process launch and progress reporting.
- Result persistence and Activity Log.

Identify and fix the concrete root cause.

Ensure the UI always displays a clear execution state or a localized rejection/error message.

Prevent duplicate submissions and misleading success states.

Preserve exact package ID, reviewed version, approved source, explicit confirmation and standard-user execution.

Preserve Microsoft signature and alias-to-package verification.

Do not weaken security checks to make installation succeed.

Use mocked process execution and focused integration tests to verify the complete confirmation-to-execution path.

Do not install actual software updates on the user's computer.

## 4. Residual localization

Complete remaining application-generated English strings displayed in Italian mode.

Focus on:

- Diagnostic check names, findings and historical summaries.
- Diagnostic execution and cancellation messages.
- Maintenance review and execution messages.
- WinGet review and confirmation panels.
- Network and installer disclosures.
- Validation and execution errors.
- Notification messages.

Preserve original Windows command output, application names, technical identifiers and recognized acronyms.

Do not modify historical SQLite records destructively.

Verify actual rendered components, not only dictionary key parity.

## 5. Focused regression verification

Add tests for:

- Capability-aware hardware rendering.
- Unsupported versus temporarily unavailable sensor states.
- CHKDSK exit code 3 classification.
- Preservation of final diagnostic summaries.
- Restricted native Windows tool navigation.
- WinGet confirmation-to-execution flow.
- Visible WinGet failure and progress states.
- Remaining localization coverage.

Run the complete frontend, C# and native launcher regression suites.

Rebuild and regenerate the existing 0.1.0-alpha release package and checksums.

Report exact deployed helper files requiring replacement, if any.

Update only directly affected release notes and documentation.

## Constraints

- No general code review.
- No architectural redesign.
- No additional drivers or PawnIO.
- No automatic repairs.
- No actual software installation during tests.
- No antivirus configuration changes.
- No antivirus evasion.
- No weakening of existing privilege or execution boundaries.
- No unrelated features.
- No parallel subagents.
- No commits or pushes.

Provide concise findings, root causes, implemented corrections, regression results and exact remaining manual acceptance steps.