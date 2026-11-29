# VERGIL — Activity Log UI

## Context and audience

Design the Activity Log section of VERGIL, a professional local-first Windows desktop application for hardware monitoring and system management.

This section provides a centralized chronological history of monitoring events, diagnostic checks, maintenance operations, security actions and software updates.

## Style and platform

Strictly reuse the approved VERGIL design system.

- Exactly the same canvas dimensions and aspect ratio as the approved Hardware CPU screen.
- Identical application shell, sidebar and title bar.
- Highlight Activity Log in the sidebar.
- Inter typography.
- JetBrains Mono for timestamps and technical output where appropriate.
- Dark graphite surfaces and steel-blue accents.
- Consistent panel borders, spacing and corner radii.
- Readable typography and aligned controls.
- No overlapping or clipped elements.

## Elements

### Page header

Display:

- Activity Log heading.
- One short functional description.
- Export button aligned to the right.

### Filter toolbar

Create one compact horizontal toolbar containing:

- Search events input.
- Category dropdown.
- Severity dropdown.
- Date range selector.

Keep all controls aligned and visually consistent.

### Activity table

Create one large, clearly defined table occupying the main content area.

Use the following columns:

- Timestamp
- Category
- Event
- Severity
- Result
- Details action

Include approximately eight illustrative event rows.

Available event categories:

- Monitoring
- Diagnostics
- Maintenance
- Security
- Software Updates
- Application

Severity levels:

- Information
- Warning
- Critical

Operation results may include:

- Completed
- Failed
- Cancelled
- Issue detected
- Unavailable

Use subtle status colors and explicit text labels.

Keep severity and operation result conceptually separate.

### Event details

Provide access to detailed event information through a row action.

Technical command output, error messages and additional metadata must remain collapsed by default.

### Table footer

Display:

- Number of visible and matching events.
- Compact pagination controls.

## Requirements

- Display the newest events first.
- Support large event histories without overcrowding the interface.
- Keep all activity records stored locally.
- Support CSV, TXT and HTML export.
- Do not expose credentials or sensitive system information unnecessarily.
- Do not introduce automatic corrective actions.
- Do not include a one-click Clear All Logs action.
- Do not display invented system health scores.
- Preserve all existing VERGIL safety guardrails.

## Expected output

Generate only the high-fidelity Activity Log overview screen.

Use realistic illustrative event data.

Do not add charts, statistics cards, decorative elements or unnecessary technical terminology.

Keep the entire overview within the same viewport as the approved VERGIL screens.

Prioritize table readability, alignment, efficient filtering and visual consistency.

Do not implement backend functionality.