# VERGIL — System Diagnostics UI

## C — Context

Extend the existing VERGIL desktop application by designing the Diagnostics section.

Use the approved Dashboard V02 and refined Hardware CPU screen as strict visual references.

VERGIL centralizes hardware monitoring, system diagnostics and Windows maintenance in a local-first application.

The Diagnostics section identifies potential system problems without automatically performing repairs or maintenance.

## A — Audience

Desktop and laptop users, PC enthusiasts, developers, IT professionals and users with limited technical knowledge.

Diagnostic results must be understandable without requiring advanced Windows administration knowledge.

## S — Style

Preserve the established VERGIL design system:

- Existing application shell and sidebar.
- Existing geometric V logo.
- Inter typography.
- JetBrains Mono for technical results and logs.
- Dark graphite surfaces.
- Steel-blue primary accent.
- Consistent panel borders and corner radii.
- Clear visual hierarchy.
- Comfortable spacing.
- Progressive disclosure of technical information.

Do not redesign the existing interface.

Avoid overlapping text, excessive information density, unnecessary technical jargon, oversized cards and decorative elements.

## P — Platform

Windows 10 and Windows 11.

Desktop and laptop computers.

Resizable desktop application windows.

Local-first operation without accounts or mandatory cloud services.

## E — Elements

### 1. Page header

Display the page title "Diagnostics" and a short functional description.

### 2. General diagnostic workflow

Create a prominent but compact panel containing:

- System diagnostics heading.
- Short description of the diagnostic workflow.
- Last diagnostic execution timestamp.
- Configure scan button.

The Configure scan button opens a selection dialog showing available diagnostic checks.

Clearly display estimated duration when known, privilege requirements and potential system effects.

Do not automatically start maintenance or repair operations.

### 3. Diagnostic categories

Create a balanced two-column layout with four clearly separated category panels.

System:
- Windows system information.
- Pending restart detection.
- Startup program inspection.
- Recent system errors.

Storage:
- Physical disk health.
- Available SMART information.
- Disk capacity analysis.
- Supported file system diagnostic checks.

Windows Integrity:
- System file verification without automatic repair.
- Windows image health analysis.
- Component store analysis.

Battery & Power:
- Battery report.
- Battery capacity and wear information.
- Available power-related diagnostic events.

Each category panel should contain:

- A clear category title.
- A short description.
- Latest diagnostic status.
- Last execution timestamp, when available.
- A View details button.

Display Battery & Power only when the relevant hardware or diagnostic capabilities are available.

### 4. Recent diagnostic results

Create a compact table containing:

- Diagnostic check name.
- Result.
- Execution timestamp.
- Access to detailed results.

Use clear status labels:

- Not scanned
- Running
- Completed
- Attention required
- Issue detected
- Failed
- Unavailable

Do not use arbitrary health percentages or global system health scores.

A completed diagnostic operation does not necessarily mean that no issues were detected.

### 5. Detailed diagnostic results

Provide an expandable or dedicated detail view containing:

- Diagnostic check description.
- Execution status.
- Detected findings.
- Technical output.
- Error details, when applicable.
- Export report action.
- Link to the relevant Maintenance section when appropriate.

Never automatically trigger corrective actions.

Keep technical command output collapsed by default.

### 6. Running state

Provide a visual state for an ongoing diagnostic workflow containing:

- Current diagnostic operation.
- Completed checks.
- Remaining checks.
- Elapsed time.
- Progress indicator when measurable.

Use an indeterminate progress indicator when exact progress cannot be calculated.

Do not fabricate percentages or estimated completion times.

## R — Requirements

Preserve all approved VERGIL safety guardrails.

- Diagnostics and maintenance must remain clearly separated.
- General diagnostic workflows must contain only validated non-modifying checks.
- Checks with potential system-modifying side effects must be excluded from the general diagnostic workflow until their behavior has been validated.
- Never initiate automatic repairs.
- Never schedule disk repairs.
- Never force volume dismounts.
- Never restart the computer automatically.
- Administrator privileges must be requested only when necessary.
- Clearly explain permission requirements and operational effects.
- Never present missing or unavailable diagnostic data as successful results.
- Never fabricate diagnostic findings.
- Hardware-specific functionality must adapt to available capabilities.
- No registry cleaning, firmware controls, overclocking or hardware tuning.

Use realistic illustrative diagnostic data for the prototype only.

## Expected output

Generate a high-fidelity Diagnostics overview screen.

Maintain strong visual consistency with the approved Dashboard and Hardware CPU screens.

Prioritize readability, clear action placement, consistent status indicators and intuitive access to detailed diagnostic results.

Do not generate the Maintenance section yet.

Do not implement actual Windows commands, diagnostic execution or backend functionality.