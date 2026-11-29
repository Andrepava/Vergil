# VERGIL — Settings UI

## Context and audience

Design the Settings section of VERGIL, a professional local-first Windows desktop application for hardware monitoring and system management.

## Style and platform

Strictly reuse the approved VERGIL visual design system.

- Exactly the same canvas dimensions and aspect ratio as the approved Hardware CPU screen.
- Identical application shell, sidebar and title bar.
- Highlight Settings in the sidebar.
- Inter typography.
- Dark graphite surfaces and steel-blue accents.
- Consistent panel borders, padding and corner radii.
- Readable typography and aligned controls.
- No overlapping or clipped elements.

## Elements

### Page header

Display "Settings" with one short functional description.

### Secondary navigation

Create horizontal navigation tabs:

- General
- Monitoring
- Notifications
- Data & Storage
- About

Use the same secondary navigation style as the approved Hardware screen.

Generate only the General tab as the primary detailed screen.

### Appearance & language

Create one clearly defined panel containing:

- Application language: dropdown with English and Italian.
- Theme: Dark.

English is the default language.

Do not introduce additional themes in this design iteration.

### Startup & background behavior

Create one clearly defined panel containing three preference rows:

- Start with Windows — disabled by default.
- Minimize to system tray when closing the window — enabled by default.
- Start minimized — disabled by default.

Each preference row must contain:

- A concise setting name.
- One short explanatory sentence.
- An aligned toggle control.

Use consistent separators between preference rows.

### Other settings tabs

The remaining tabs will provide access to:

Monitoring:
- Monitoring refresh interval.
- Historical data sampling interval.
- Session statistics and persistent monitoring preferences.

Notifications:
- Windows desktop notifications.
- Hardware alerts.
- Diagnostic and maintenance notifications.

Data & Storage:
- Local data storage usage.
- Historical data retention.
- Activity log retention.
- Data and report export.

About:
- VERGIL product information.
- GitHub repository.
- License information.
- Vibe Coding development methodology.

Do not display the contents of these tabs on the General screen.

## Requirements

- All preferences must be stored locally.
- No user accounts or cloud synchronization.
- No subscriptions.
- No advertising.
- No external telemetry.
- No options to disable mandatory safety guardrails.
- No automatic system-modifying maintenance.
- No hardware tuning or firmware controls.
- No invented version numbers or license information.
- No unnecessary technical implementation labels.
- Preserve all approved VERGIL safety requirements.

## Expected output

Generate only the high-fidelity Settings screen with the General tab selected.

Use compact horizontal preference rows rather than oversized individual cards.

Prioritize readability, consistent alignment and visual simplicity.

The complete overview must fit within the same viewport as the approved VERGIL screens.

Do not redesign other application sections.

Do not implement actual settings persistence or backend functionality.