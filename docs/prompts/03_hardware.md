# VERGIL — Hardware Monitoring UI

## C — Context

Extend the existing VERGIL V02 desktop application design by creating the Hardware monitoring section.

Preserve the approved V02 visual identity, application shell, navigation sidebar, geometric V logo, typography, spacing, color palette and component styling.

The Hardware section provides detailed information about installed components and available sensors.

Unlike the Dashboard, this section is intended for in-depth technical analysis. However, information must remain organized, readable and visually balanced.

## A — Audience

Desktop and laptop users, PC enthusiasts, developers, IT professionals and users interested in understanding their computer's hardware behavior.

## S — Style

Strictly follow the existing V02 design system.

- Inter as the primary interface font.
- JetBrains Mono for technical tables and logs.
- Tabular numerical values.
- Dark graphite surfaces.
- Steel-blue accents.
- Subtle panel borders.
- Compact, readable charts.
- Consistent iconography.
- Moderate information density.
- Clear separation between primary and secondary information.

Do not redesign the existing application shell.

Avoid excessive cards, unnecessary technical jargon, decorative elements, marketing text and gaming aesthetics.

## P — Platform

Windows 10 and Windows 11 desktop application.

Support:

- Desktop computers.
- Laptop computers.
- Intel and AMD processors.
- Integrated and dedicated GPUs, including NVIDIA, AMD and Intel.
- Multiple GPUs and storage devices.
- Different available hardware sensors.
- Resizable desktop windows.

Use the existing V02 desktop dimensions and layout as the design reference.

## E — Elements

Create a secondary navigation system within the Hardware section using horizontal tabs:

- CPU
- GPU
- Memory
- Storage
- Cooling
- Power
- Network
- Processes

Each tab must provide a dedicated component-specific view rather than showing all hardware information on one screen.

For this design iteration, generate the CPU tab as the primary detailed screen.

### CPU overview

Display:

- Processor model.
- Physical core count.
- Logical processor count.
- Current temperature.
- Current utilization.
- Operating frequency.
- Power consumption when available.

Use four prominent but compact metric cards for temperature, utilization, frequency and power.

### Temperature history

Create a readable historical line chart.

Include:

- Current temperature.
- Minimum temperature.
- Average temperature.
- Maximum temperature.
- Time range selector: 5 min, 15 min, 1 hour, 24 hours and 7 days.

Do not introduce universal warning or critical temperature thresholds.

### Per-core monitoring

Create a compact visual representation of individual core utilization.

Support processors with different core counts.

The layout must adapt dynamically instead of assuming a fixed number of cores.

### Additional CPU information

Provide a compact technical details panel containing relevant available processor specifications and sensor readings.

Include thermal throttling status only when reliably detectable.

Secondary information must not compete visually with the primary metrics.

### Additional navigation behavior

The GPU and Storage tabs must support device selection when multiple devices are present.

Battery-specific information must appear only when compatible battery hardware is detected.

The Power section should adapt to available power-related capabilities.

## R — Requirements

All hardware metrics are conditional upon actual hardware presence, driver support, operating system support, permissions and reliable sensor availability.

- Never display fabricated readings.
- Never substitute unavailable data with zero.
- Distinguish unsupported, unavailable and temporarily inaccessible sensors.
- Hide hardware-specific sections when the relevant component is absent.
- Adapt layouts automatically to different hardware configurations.
- Use hardware-specific technical evidence for warning thresholds.
- Support real-time monitoring, historical data and session statistics.
- Keep the interface readable without excessive scrolling.

All hardware monitoring is strictly read-only.

Do not include:

- Overclocking controls.
- Undervolting controls.
- Clock or power limit modification.
- Fan curve controls.
- BIOS or firmware modification.
- Process termination.
- Automatic corrective actions.
- Arbitrary hardware health scores.

Preserve all existing VERGIL safety guardrails.

### Expected output

Generate a high-fidelity Hardware section showing the CPU monitoring tab, including the complete secondary navigation.

Maintain visual consistency with the approved V02 Dashboard.

Use realistic illustrative data only.

Do not implement actual operating system integrations or monitoring functionality.

Do not generate all remaining Hardware tabs yet. Establish a reusable layout that can be extended to them in subsequent iterations.