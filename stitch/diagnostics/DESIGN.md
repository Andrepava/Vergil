---
name: Obsidian Precision
colors:
  surface: '#0b141c'
  surface-dim: '#0b141c'
  surface-bright: '#313a43'
  surface-container-lowest: '#060f16'
  surface-container-low: '#141c24'
  surface-container: '#182028'
  surface-container-high: '#222b33'
  surface-container-highest: '#2d363e'
  on-surface: '#dae3ee'
  on-surface-variant: '#c0c7d4'
  inverse-surface: '#dae3ee'
  inverse-on-surface: '#29313a'
  outline: '#8b919d'
  outline-variant: '#414752'
  surface-tint: '#a2c9ff'
  primary: '#a2c9ff'
  on-primary: '#00315c'
  primary-container: '#58a6ff'
  on-primary-container: '#003a6b'
  inverse-primary: '#0060aa'
  secondary: '#67df70'
  on-secondary: '#00390d'
  secondary-container: '#27a640'
  on-secondary-container: '#00320a'
  tertiary: '#fabc45'
  on-tertiary: '#422c00'
  tertiary-container: '#d29922'
  on-tertiary-container: '#4d3500'
  error: '#ffb4ab'
  on-error: '#690005'
  error-container: '#93000a'
  on-error-container: '#ffdad6'
  primary-fixed: '#d3e4ff'
  primary-fixed-dim: '#a2c9ff'
  on-primary-fixed: '#001c38'
  on-primary-fixed-variant: '#004882'
  secondary-fixed: '#83fc89'
  secondary-fixed-dim: '#67df70'
  on-secondary-fixed: '#002105'
  on-secondary-fixed-variant: '#005317'
  tertiary-fixed: '#ffdeaa'
  tertiary-fixed-dim: '#fabc45'
  on-tertiary-fixed: '#271900'
  on-tertiary-fixed-variant: '#5f4100'
  background: '#0b141c'
  on-background: '#dae3ee'
  surface-variant: '#2d363e'
typography:
  headline-xl:
    fontFamily: Inter
    fontSize: 32px
    fontWeight: '600'
    lineHeight: 40px
  headline-lg:
    fontFamily: Inter
    fontSize: 24px
    fontWeight: '600'
    lineHeight: 32px
  headline-md:
    fontFamily: Inter
    fontSize: 18px
    fontWeight: '500'
    lineHeight: 26px
  metric-display:
    fontFamily: Inter
    fontSize: 28px
    fontWeight: '600'
    lineHeight: 32px
  metric-label:
    fontFamily: Inter
    fontSize: 11px
    fontWeight: '500'
    lineHeight: 14px
  body-md:
    fontFamily: Inter
    fontSize: 13px
    fontWeight: '400'
    lineHeight: 20px
  body-sm:
    fontFamily: Inter
    fontSize: 12px
    fontWeight: '400'
    lineHeight: 16px
  mono-data:
    fontFamily: JetBrains Mono
    fontSize: 12px
    fontWeight: '400'
    lineHeight: 18px
  mono-label:
    fontFamily: JetBrains Mono
    fontSize: 11px
    fontWeight: '500'
    lineHeight: 14px
rounded:
  sm: 0.25rem
  DEFAULT: 0.5rem
  md: 0.75rem
  lg: 1rem
  xl: 1.5rem
  full: 9999px
spacing:
  gutter: 1rem
  gutter-compact: 0.5rem
  margin: 1.5rem
  space-xs: 0.25rem
  space-sm: 0.5rem
  space-md: 0.75rem
  space-lg: 1rem
  space-xl: 1.5rem
---

## Brand & Style

This design system delivers a focused, high-performance desktop environment tailored for power users, systems engineers, and workstation enthusiasts. Drawing inspiration from modern developer and productivity tools like Linear and Raycast, the aesthetic balances functional density with visual calm. 

Key attributes:
- **Restrained Minimalism:** Dark matte surfaces reject the aggressive neon, heavy glows, and skeuomorphic dials common to gaming utilities.
- **Instrument-Grade Clarity:** Information hierarchy elevates real-time hardware telemetry into glanceable metrics through precise typography and careful spatial distribution.
- **Engineered Calm:** Visual noise is suppressed through low-contrast framing and monochromatic UI architecture, allowing critical health states and alerts to surface immediately without competition.

## Colors

The palette employs a deeply layered dark scale anchored by matte dark graphite:

- **Canvas Background (`#0D1117`):** Base canvas layer for global windows and primary shells.
- **Surface Level 1 (`#161B22`):** Primary card surfaces, navigation panels, and structural groupings.
- **Surface Level 2 (`#1C2128`):** Raised interactive elements, hover states, context menus, and inline wells.
- **Subtle Border (`#30363D`):** 1px structural strokes used consistently across containers, separators, and inputs.
- **Text & Foreground:**
  - Primary: `#F0F6FC` (high-readability figures, active labels, primary headers)
  - Secondary/Muted: `#8B949E` (units of measurement, static labels, inactive navigation)
- **Status & Accents:**
  - Primary Accent (`#58A6FF`): Focused active states, primary selections, and cursor highlights.
  - Normal/Success (`#3FB950`): Nominal thermal/voltage states, nominal service health.
  - Warning (`#D29922`): Throttle warnings, elevated capacity thresholds.
  - Critical (`#F85149`): Thermal throttling, hardware fault triggers, hardware disconnects.

## Typography

Typography prioritizes scannability and structural alignment:
- **Inter** handles all structural UI labels, titles, and real-time numeric telemetry. All metric displays must enforce OpenType tabular figures (`font-variant-numeric: tabular-nums`) to prevent horizontal jitter during rapid frequency and load updates.
- **JetBrains Mono** is reserved exclusively for event logs, raw hex addresses, memory maps, CLI output, and structured telemetry tables.
- Text uses natural title and sentence casing; uppercase styling is restricted strictly to micro labels, status badges, and hardware units (`MHZ`, `GB`, `WATTS`).

## Layout & Spacing

The layout model follows a structured desktop pane system:
- **Grid Architecture:** 12-column variable fluid grid within modular workbench panes. Modules snap to 4px and 8px baseline rhythm increments.
- **Window Padding:** Canvas borders maintain a default `margin` of 24px (`1.5rem`), reducible to 16px (`1rem`) in dense multi-window viewports.
- **Pane Separation:** Split views and master-detail layouts use `gutter-compact` (8px) or `gutter` (16px) with 1px border lines to clearly delineate zones without unnecessary gutter expansion.
- **Component Padding:** Metric tiles and hardware cards prioritize compact vertical rhythm (`space-md`) with horizontal breathing space (`space-lg`) to balance information density.

## Elevation & Depth

This system avoids blurred colored drop shadows and simulated light sources in favor of architectural border containment and planar tonal elevation:

- **Flat Layer Hierarchy:**
  - Base window canvas: `#0D1117`
  - Modular cards & panels: `#161B22` with a 1px solid stroke in `#30363D`
  - Overlays & Popovers: `#1C2128` with a 1px solid stroke in `#30363D`
- **Floating Modals & Command Palettes:** High-priority floating windows (e.g., global search or sensor configurations) introduce a crisp, deep shadow: `0 16px 32px rgba(0, 0, 0, 0.45)`, paired with a `#30363D` structural border.
- **No Diffusion Halos:** Telemetry status indicators rely strictly on crisp color-coded glyphs and labels rather than fuzzy glow effects.

## Shapes

The geometric framework is tuned between 6px and 8px corners to maintain an intentional, sharp software tool aesthetic:
- **Panels and Cards:** 8px corner radii (`rounded-lg`), delivering soft structure without pill-shaped curvature.
- **Buttons, Inputs, and Badges:** 6px corner radii for tight visual containment.
- **Status Dots & Radios:** Full circular shapes (9999px) strictly for circular state indicators.

## Components

### Buttons
- **Primary:** Background `#58A6FF`, text `#0D1117`, font-weight 500, corner radius 6px. Hover: `#79B8FF`.
- **Secondary / Default:** Background `#161B22`, border 1px solid `#30363D`, text `#F0F6FC`. Hover: `#1C2128`, border color `#8B949E`.
- **Destructive:** Background transparent, border 1px solid `#F85149`, text `#F85149`. Hover: Background rgba(248, 81, 73, 0.1).

### Metric Cards
- Background `#161B22`, border 1px solid `#30363D`, corner radius 8px, padding 16px.
- Internal arrangement: Micro header label in secondary text `#8B949E` with optional mini status indicator; prominent number value in `#F0F6FC` (`Inter`, tabular-nums); footer containing historical delta sparkline or min/max threshold range.

### Chips & Badges
- Background `#1C2128`, border 1px solid `#30363D`, corner radius 4px to 6px, padding 2px 8px.
- Status variants map directly to semantic colors (e.g., warning badge uses `#D29922` text with `rgba(210, 153, 34, 0.12)` background).

### Form Inputs & Selectors
- Background `#0D1117`, border 1px solid `#30363D`, corner radius 6px, height 32px, text `#F0F6FC`.
- Focus state: Border color transitions to `#58A6FF` with no outer glow rings.

### Checkboxes & Radios
- Size: 14px by 14px.
- Unchecked: Background `#161B22`, border 1px solid `#30363D`.
- Checked: Background `#58A6FF`, border 1px solid `#58A6FF`, inner icon or dot rendered in `#0D1117`.

### Log & Telemetry Tables
- Header row: Surface `#161B22`, border-bottom 1px solid `#30363D`, text uppercase `mono-label` in `#8B949E`.
- Data rows: Alternating row surfaces (`#0D1117` / `#12161D`), typography `mono-data`, cell padding 6px 12px.