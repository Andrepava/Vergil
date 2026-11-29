# VERGIL — Diagnostics Layout Refinement

Redesign the current Diagnostics screen while strictly preserving the approved Dashboard V02 and refined Hardware CPU visual design system.

The current screen has incorrect page proportions, inconsistent alignment, missing panel boundaries, weak typography hierarchy and excessive visible information.

## Canvas and consistency

- Use exactly the same canvas dimensions and aspect ratio as the approved Hardware CPU screen.
- Preserve the existing sidebar width, title bar, logo, typography, colors and navigation spacing.
- Highlight Diagnostics, not Hardware, in the sidebar.
- Do not introduce a new visual design system.
- Do not increase the canvas height to accommodate content.

## Strict layout

Use a consistent grid with aligned margins and 16–20px gaps between panels.

The main content area must contain only the following elements:

### 1. Page header

A prominent "Diagnostics" heading and one short secondary description.

Remove numbered section labels such as "02 / SYSTEM INSPECTION".

### 2. System diagnostics panel

One full-width card containing:

- System diagnostics title.
- One short descriptive sentence.
- A clearly visible primary blue "Configure scan" button aligned to the right.

### 3. Diagnostic categories

Exactly four equally sized cards arranged in a balanced 2 × 2 grid:

- System
- Storage
- Windows Integrity
- Battery & Power

Each card must contain only:

- One icon.
- Category title.
- One short descriptive sentence.
- Compact status indicator.
- View details action.

Keep all cards aligned and use the same panel background, border, padding and corner radius as the approved Hardware screen.

Battery & Power remains conditional on supported hardware.

### 4. Recent results

One compact full-width panel containing a maximum of three recent diagnostic results.

Display only:

- Check name.
- Result.
- Timestamp.
- View all action.

Keep all technical output, command details, error descriptions and extended diagnostic results hidden by default.

## Visual constraints

- Inter typography.
- Clearly defined panel surfaces.
- Subtle borders.
- Consistent alignment.
- Readable text.
- Balanced vertical spacing.
- Visible button boundaries.
- Status colors consistent with the approved design system.
- No overlapping or clipped elements.
- No excessive uppercase text.
- No unnecessary decorative elements.

The complete overview must fit within the same viewport as the approved Hardware screen.

Preserve all existing functionality and safety requirements, but do not display every available feature simultaneously.

Apply progressive disclosure: detailed diagnostic information becomes visible only when explicitly requested.

Do not redesign other application sections or implement actual diagnostic functionality.

The result must look like another screen of the same application, not a separate design.