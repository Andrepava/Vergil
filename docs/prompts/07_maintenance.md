# VERGIL — Maintenance UI

## Context and audience

Design the Maintenance section of VERGIL, a professional Windows desktop application for hardware monitoring and system management, intended for desktop and laptop users.

## Style and platform

Strictly reuse the approved Dashboard V02, Hardware CPU and refined Diagnostics design system.

- Exactly the same desktop canvas dimensions and aspect ratio.
- Identical application shell, sidebar and title bar.
- Highlight Maintenance in the sidebar.
- Inter typography.
- Dark graphite surfaces and steel-blue accents.
- Clearly defined panel backgrounds and subtle borders.
- Consistent spacing, alignment and corner radii.
- No overlapping or clipped elements.

## Elements

Use the following strict vertical layout.

### Page header

Display "Maintenance" with one short functional description.

### Guided maintenance

One compact full-width panel containing:

- Guided maintenance title.
- Short description.
- Primary blue "Configure" button aligned to the right.

### System Cleanup

One panel containing two operation rows:

- Temporary files — Preview.
- Recycle Bin — Review.

### Windows Maintenance

One panel containing:

- Component store cleanup — Review.

### System Repair

One panel containing two operation rows:

- Windows image repair (DISM) — Review.
- System file repair (SFC) — Review.

Each operation row must contain a concise title, an optional short description and a clearly aligned action button.

Use compact horizontal rows rather than large individual cards.

## Requirements

- All operations require explicit user review and confirmation before execution.
- Do not preselect maintenance operations.
- Clearly distinguish cleanup from repair.
- Use progressive disclosure for technical details, privilege requirements and operational effects.
- Keep confirmation dialogs and technical command output hidden by default.
- Do not include automatic optimization, registry cleaning, driver installation, firmware modification or hardware tuning.
- Do not use arbitrary health scores or invented performance improvements.
- Do not include "Fix everything" or "Optimize PC" buttons.
- Preserve all existing VERGIL safety guardrails.

## Expected output

Generate only the high-fidelity Maintenance overview screen.

Keep the entire overview within the same viewport as the approved Hardware and Diagnostics screens.

Prioritize clarity, consistent alignment and visual simplicity.

Do not implement actual maintenance commands or backend functionality.