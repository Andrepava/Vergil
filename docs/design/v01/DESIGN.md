---
name: Technical Precision
colors:
  surface: '#10141a'
  surface-dim: '#10141a'
  surface-bright: '#353940'
  surface-container-lowest: '#0a0e14'
  surface-container-low: '#181c22'
  surface-container: '#1c2026'
  surface-container-high: '#262a31'
  surface-container-highest: '#31353c'
  on-surface: '#dfe2eb'
  on-surface-variant: '#c0c7d4'
  inverse-surface: '#dfe2eb'
  inverse-on-surface: '#2d3137'
  outline: '#8b919d'
  outline-variant: '#414752'
  surface-tint: '#a2c9ff'
  primary: '#a2c9ff'
  on-primary: '#00315c'
  primary-container: '#58a6ff'
  on-primary-container: '#003a6b'
  inverse-primary: '#0060aa'
  secondary: '#c1c7d0'
  on-secondary: '#2b3138'
  secondary-container: '#41474f'
  on-secondary-container: '#b0b5be'
  tertiary: '#67df70'
  on-tertiary: '#00390d'
  tertiary-container: '#40ba51'
  on-tertiary-container: '#004411'
  error: '#ffb4ab'
  on-error: '#690005'
  error-container: '#93000a'
  on-error-container: '#ffdad6'
  primary-fixed: '#d3e4ff'
  primary-fixed-dim: '#a2c9ff'
  on-primary-fixed: '#001c38'
  on-primary-fixed-variant: '#004882'
  secondary-fixed: '#dde3ec'
  secondary-fixed-dim: '#c1c7d0'
  on-secondary-fixed: '#161c23'
  on-secondary-fixed-variant: '#41474f'
  tertiary-fixed: '#83fc89'
  tertiary-fixed-dim: '#67df70'
  on-tertiary-fixed: '#002105'
  on-tertiary-fixed-variant: '#005317'
  background: '#10141a'
  on-background: '#dfe2eb'
  surface-variant: '#31353c'
typography:
  headline-lg:
    fontFamily: Geist
    fontSize: 20px
    fontWeight: '600'
    lineHeight: 28px
  headline-md:
    fontFamily: Geist
    fontSize: 16px
    fontWeight: '600'
    lineHeight: 24px
  headline-sm:
    fontFamily: Geist
    fontSize: 14px
    fontWeight: '600'
    lineHeight: 20px
  body-lg:
    fontFamily: Geist
    fontSize: 14px
    fontWeight: '400'
    lineHeight: 20px
  body-md:
    fontFamily: Geist
    fontSize: 13px
    fontWeight: '400'
    lineHeight: 18px
  body-sm:
    fontFamily: Geist
    fontSize: 12px
    fontWeight: '400'
    lineHeight: 16px
  metric-display:
    fontFamily: JetBrains Mono
    fontSize: 22px
    fontWeight: '600'
    lineHeight: 26px
  metric-value:
    fontFamily: JetBrains Mono
    fontSize: 13px
    fontWeight: '500'
    lineHeight: 16px
  metric-unit:
    fontFamily: JetBrains Mono
    fontSize: 11px
    fontWeight: '400'
    lineHeight: 14px
  label-md:
    fontFamily: Geist
    fontSize: 12px
    fontWeight: '500'
    lineHeight: 16px
  label-sm:
    fontFamily: JetBrains Mono
    fontSize: 10px
    fontWeight: '500'
    lineHeight: 14px
rounded:
  sm: 0.125rem
  DEFAULT: 0.25rem
  md: 0.375rem
  lg: 0.5rem
  xl: 0.75rem
  full: 9999px
spacing:
  gutter: 0.5rem
  margin: 0.75rem
  space-xs: 0.25rem
  space-sm: 0.375rem
  space-md: 0.5rem
  space-lg: 0.75rem
  space-xl: 1rem
---

## Brand & Style

This design system is engineered for professional Windows workstation utility, mission-critical infrastructure control, and hardware telemetry monitoring. The aesthetic departs entirely from hyper-stylized consumer hardware suites, avoiding neon glows, arbitrary RGB gradients, and decorative animations. 

The visual language is grounded in industrial computing, precision instrumentation, and modern desktop systems engineering:
- **Atmosphere:** Matte graphite surfaces, razor-thin structural borders, precise spatial economy, and clinical information hierarchy.
- **Audience:** Systems engineers, performance tuners, devops professionals, and power users demanding high data density without cognitive fatigue.
- **Design Movement:** Technical Minimalism crossed with utilitarian desktop engineering. Every pixel serves to communicate status, bandwidth, latency, thermals, or control state.

## Colors

The palette establishes an uncompromised dark environment optimized for prolonged monitoring sessions on multi-display workstation rigs. It uses high-contrast legibility pairings anchored by deep graphite and structural slate.

### Core Architecture
- **Canvas / Root Background:** `#0D1117` (Deep graphite matte)
- **Panel / Surface Background:** `#161B22` (Elevated surface for containers, toolbars, and inspection cards)
- **Interactive & Raised Surface:** `#21262D` (Hover tiers, active tab headers, and button backgrounds)
- **Borders & Separators:** `#30363D` (Subtle 1px structural framing, column dividers, and metric grid lines)

### Text & Telemetry Contrast
- **Primary Text:** `#E6EDF3` (Crisp, anti-aliased high-readability foreground for metrics and labels)
- **Secondary / Supporting Text:** `#8B949E` (Subdued metadata, dimensional units, and inactive statuses)
- **Muted Text / Disables:** `#484F58` (Ghost parameters, empty states, and disabled controls)

### Semantic & Hardware Telemetry Roles
- **Primary Accent / Selection:** `#58A6FF` (Focused states, primary actions, active pipeline toggles, and selection highlights)
- **Normal / Nominal Status:** `#3FB950` (Stable voltage, optimal clock rates, greenlight thermal states)
- **Warning / Throttle Status:** `#D29922` (Power ceiling limits, fan ramp alerts, transient packet drop)
- **Critical / Fault Status:** `#F85149` (Thermal throttling, rail voltage drop, bus failure, fatal crash triggers)

## Typography

Typography prioritizes information parsing speed, structural alignment, and tabular metric stability:

- **Primary Interface Font (`Geist`):** Delivers neutral, unembellished readability across menus, system trees, property labels, and dialog titles.
- **Hardware Telemetry Font (`JetBrains Mono`):** Applied to all numbers, tabular readouts, hexadecimal offsets, sensor arrays, memory addresses, and data axes. Monospaced widths guarantee zero optical shifting as values stream at sub-second refresh rates.
- **Tabular Figures (`tnum`):** Enforced across all numeric inputs and outputs.
- **Type Scale Discipline:** The system restricts scale variance to avoid wasting viewport real estate. Headings remain restrained (maximum 20px) to allocate maximum vertical space for telemetry and graphs.

## Layout & Spacing

The layout philosophy centers on a **compact multi-pane workstation layout**. The UI utilizes a split-pane, dockable grid structure typical of technical desktop applications.

### Spatial Model
- **Grid Layout:** Modular dock panes configured via 12-column subdivisions or dynamic split-views (sidebar, viewport panels, diagnostic drawer).
- **Density:** Compact layout tokens (`0.25rem` to `1rem`) maximize the telemetry visible without scrolling.
- **Gutters & Dividers:** 1px visual dividers embedded in `0.5rem` gutters prevent panels from blending into an amorphous dark canvas.
- **Adaptive Breakpoints:**
  - **Standard Desktop (1280px - 1440px):** 3-pane layout (Telemetry Sidebar, Main Visualizer/Charts, Core Specs/Details).
  - **Ultrawide / Multi-Window (> 1920px):** 4-6 pane concurrent monitoring matrices with dual-row real-time sparkline telemetry.
  - **Constrained / Overlay (< 1024px):** Single primary panel with collapsible collapsible accordion groups and tabbed diagnostic metrics.

## Elevation & Depth

This system avoids floating ambient drop shadows, translucent blurs, and pseudo-physical skeuomorphism. Depth is communicated strictly via **tonal stacking** and **crisp 1px boundary lines**.

- **Canvas Ground (Level 0):** `#0D1117` base chassis canvas.
- **Structural Containers (Level 1):** `#161B22` panels framed by continuous 1px `#30363D` borders.
- **Raised & Active Elements (Level 2):** `#21262D` for dropdown lists, contextual tooltips, flyout inspectors, and selected segment tracks.
- **Modal & Popover Overlays (Level 3):** `#161B22` panel with an intensified 1px border (`#8B949E` at 30% opacity) and an ambient, low-spread dark shadow (`0 8px 24px rgba(0, 0, 0, 0.6)`) to isolate active diagnostic prompts from background updates.
- **No RGB Bloom:** Telemetry indicators, status LEDs, and plot lines have zero outer blur or glow effects to preserve visual clarity.

## Shapes

The design uses a restrained, moderately squared profile (`roundedness: 1`):
- **Base Components (Inputs, Buttons, Badges):** `4px` (`rounded-sm` / `0.25rem`) radius. This gives an engineered, machined edge without harsh 90-degree corners.
- **Large Panels & Group Containers:** `6px` to `8px` (`0.375rem` to `0.5rem`) outer corners to contain internal metric grids smoothly.
- **Status Dots & Pill Identifiers:** Circular or small rounded tags strictly confined to short, fixed statuses.

## Components

### Buttons & Action Bars
- **Primary Action:** Solid `#21262D` background with 1px `#30363D` border, primary text `#E6EDF3`, shifting to `#30363D` on hover with a crisp 1px `#58A6FF` bottom accent rule.
- **Direct Accent Button:** Solid `#58A6FF` with `#0D1117` high-contrast bold typography for primary confirmations or firmware flushes.
- **Icon Utility Actions:** 28x28px or 24x24px borderless hitboxes with `#8B949E` stroke-based icons, transitioning to `#21262D` container fill and `#E6EDF3` icon stroke on interaction.

### Telemetry Cards & Metric Panels
- **Container Structure:** `#161B22` fill, 1px `#30363D` border. Header bars contain the metric group name (`label-sm`), current sampling rate, and status dot indicator.
- **Numeric Readouts:** Prominent `metric-display` figures in `#E6EDF3`, coupled immediately to a trailing unit (`metric-unit` in `#8B949E`, e.g., `4,812 MHz`, `1.248 V`, `68 °C`).

### Real-time Sparklines & Technical Charts
- **Canvas:** Matte surface matching panel background, dissected by hairline `#30363D` horizontal threshold intervals.
- **Waveforms:** 1.5px solid vector lines without area fills or glows. 
  - Primary hardware line: `#58A6FF`
  - Nominal line: `#3FB950`
  - Over-temperature or throttle limit threshold: Hairline dashed `#F85149`.
- **Crosshairs:** Tabular numeric flag anchored to pointer position with exact hardware timestamp and instantaneous reading.

### Data Tables & Hardware Sensor Lists
- **Rows:** Dense 28px row heights. Alternating row background omitted in favor of 1px border lines between cells (`#21262D`).
- **Cells:** Fixed-width tabular numeric data aligned to the right; hardware bus labels aligned to the left.
- **States:** Hovering a row highlights it with a subtle `#21262D` fill without altering border structure.

### Status Badges & Chips
- **Geometry:** 20px height, 4px border radius.
- **Nominal Badge:** Dark translucent green tint (`rgba(63, 185, 80, 0.12)`), 1px solid `rgba(63, 185, 80, 0.35)`, `#3FB950` monospaced label.
- **Warning Badge:** Dark translucent amber tint (`rgba(210, 153, 34, 0.12)`), 1px solid `rgba(210, 153, 34, 0.35)`, `#D29922` label.
- **Critical Badge:** Dark translucent red tint (`rgba(248, 81, 73, 0.12)`), 1px solid `rgba(248, 81, 73, 0.35)`, `#F85149` label.

### Inputs, Sliders & Precision Steppers
- **Text & Numeric Inputs:** `#0D1117` inset background, 1px `#30363D` border, focus indicator changing border to `#58A6FF` with zero glow.
- **Hardware Sliders (Clock/Power limits):** Track height of 3px in `#30363D`, active fill `#58A6FF`, scrubber handle is an unembellished 10x16px rectangle with a 2px radius and `#E6EDF3` solid surface.
- **Radio & Checkboxes:** 14x14px squared boxes (`rounded-sm`), 1px `#30363D` border, checked state fills with `#58A6FF` featuring a crisp 1.5px dark checkmark.