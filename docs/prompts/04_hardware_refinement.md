# VERGIL — Hardware CPU Layout Refinement

Refine the current Hardware CPU screen.

The visual identity is appropriate, but the current layout is excessively cluttered, poorly organized and difficult to read. Text labels overlap, metrics are compressed together, and the available vertical space is used inefficiently.

Preserve the approved Dashboard V02 design system and application shell.

## Layout

Reorganize the CPU screen using the following strict vertical structure.

### Row 1 — Page header

- Hardware page title.
- Horizontal component navigation tabs:
  CPU, GPU, Memory, Storage, Cooling, Power, Network, Processes.
- Clearly highlight the selected CPU tab.
- Keep all navigation labels readable.
- Do not mix navigation tabs with hardware metrics.

### Row 2 — Processor identification

Display the processor model as a prominent heading.

Below it, display the physical core count and logical processor count as secondary information.

Do not include polling intervals, socket identifiers or advanced hardware specifications in this header.

### Row 3 — Primary metric cards

Create exactly four equally sized, clearly separated metric cards:

1. Temperature
2. Utilization
3. Frequency
4. Power

Each card must contain:

- A short label.
- One prominent numerical value with its unit.
- At most one short secondary description.

Use approximately 28–32px typography for primary numerical values.

Do not concatenate multiple metrics or place unrelated labels inside the same card.

### Row 4 — Temperature history

Create one full-width chart inside a clearly defined panel.

Include:

- Panel title.
- Time range selector.
- Current temperature.
- Minimum temperature.
- Average temperature.
- Maximum temperature.
- Readable temperature and time axes.

Ensure chart labels never overlap.

Do not use decorative data overlays or universal temperature warning thresholds.

### Row 5 — Core utilization

Create a separate full-width panel showing individual physical core utilization.

Use a compact grid of clearly labeled bars or small indicators.

The layout must accommodate different core counts dynamically.

Detailed per-core frequencies and logical processor statistics can be accessed through an expanded view.

### Row 6 — Advanced processor details

Create a collapsed expandable section named "Advanced processor details".

Place secondary technical information inside this section:

- Architecture.
- Socket.
- Cache information.
- Microcode revision.
- Instruction sets.
- Virtualization.
- Thermal throttling status.
- Thermal margin.
- Additional available CPU sensors.

Show advanced metrics only when supported by reliable hardware data.

Do not display the expanded technical details by default.

## Typography and spacing

- Inter as the primary interface font.
- JetBrains Mono only where necessary for technical data.
- Use readable body text, approximately 13–14px.
- Use consistent spacing between labels and numerical values.
- Use 16–24px internal panel padding.
- Use 16–20px gaps between major panels.
- Use subtle borders and consistent corner radii.
- Avoid excessive uppercase labels.
- Never allow overlapping, clipped or truncated text.
- Use the full available vertical space efficiently.

## Guardrails

- Preserve the existing VERGIL branding and sidebar.
- Preserve the approved color palette.
- Keep all monitoring functionality strictly read-only.
- Do not add hardware tuning controls.
- Do not invent sensor readings or health assessments.
- Remove implementation-related labels such as polling intervals.
- Use realistic illustrative data only.
- Preserve hardware-adaptive behavior.
- Do not generate the remaining Hardware tabs yet.

## Expected result

Generate a modern, clean and professionally structured CPU monitoring screen.

The interface should be immediately understandable, even to a user without advanced hardware knowledge.

Prioritize visual hierarchy, legibility, alignment and separation of information over maximum information density.

Use the approved Dashboard V02 as the primary visual quality reference.