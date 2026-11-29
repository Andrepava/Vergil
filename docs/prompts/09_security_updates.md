# VERGIL — Security & Updates UI

## Context and audience

Design the Security & Updates section of VERGIL, a professional Windows desktop application for hardware monitoring and system management, intended for desktop and laptop users.

## Style and platform

Strictly reuse the approved Dashboard V02, Hardware CPU, Diagnostics and Maintenance design system.

- Exactly the same desktop canvas dimensions and aspect ratio.
- Identical application shell, sidebar and title bar.
- Highlight Security & Updates in the sidebar.
- Inter typography.
- Dark graphite surfaces and steel-blue accents.
- Clearly defined panel backgrounds and subtle borders.
- Consistent spacing, alignment and corner radii.
- No overlapping or clipped elements.

## Elements

Use the following strict vertical layout.

### Page header

Display "Security & Updates" with one short functional description.

### Security panel

One full-width panel containing Microsoft Defender information.

Display:

- Protection status
- Last signature update
- Last quick scan
- Two clear actions:
  - Update signatures
  - Quick scan

Keep the information compact and readable.

### Software updates panel

One full-width panel containing available software updates.

Display a compact list of up to four example applications with:

- Application name
- Current version
- Available version
- Selection checkbox

Include:

- "Select updates" action
- "Review selected" action

Do not imply automatic installation.

### Recent security and update activity

One compact full-width panel containing a short list of recent events.

Display only:

- Event name
- Result
- Timestamp
- View all action

## Requirements

- All update installations must require explicit user review and confirmation.
- Do not include automatic updates.
- Do not include driver installation.
- Do not include firewall tuning, registry cleaning, firmware updates or hardware tuning.
- Do not use security scores or arbitrary health percentages.
- Keep scan details and technical logs hidden by default.
- Preserve all VERGIL safety guardrails.

## Expected output

Generate only the high-fidelity Security & Updates overview screen.

Keep the entire overview within the same viewport as the approved Hardware, Diagnostics and Maintenance screens.

Prioritize readability, clear action placement and consistent visual hierarchy.

Do not implement actual security scans, update discovery or backend functionality.