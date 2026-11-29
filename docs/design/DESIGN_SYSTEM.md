# VERGIL Design System

- **Consolidation Date**: November 29, 2026
- **Status**: Approved visual design specification (derived from the seven approved Google Stitch reference screens; implementation pending).
- **Reference Layout Screen**: [Hardware (CPU)](hardware/screen.png) — serves as the primary reference for component proportions, spacing, and visual rhythm.

---

## 1. Visual Identity

- **Product Name**: `VERGIL`
- **Description**: `Hardware Monitoring & System Management`
- **Logo**: Original minimal geometric `V` symbol rendered as an inline flat steel-blue SVG (`#58A6FF` / primary accent), without external image dependencies.
- **Tone & Restraint**:
  - No marketing slogans or taglines.
  - No decorative gaming aesthetics, neon glows, or arbitrary health scores.
  - Professional, contemporary dark graphite desktop utility prioritizing clarity and practical utility.

---

## 2. Canonical Color Palette

All implementation styling must converge on the following canonical color tokens:

| Role | Hex Code | Intended Usage |
| :--- | :--- | :--- |
| **Background** | `#0D1117` | Main application canvas and base window surface |
| **Panel** | `#161B22` | Navigation sidebar, cards, structural panels, and elevated containers |
| **Border** | `#30363D` | 1px structural borders, dividers, table rules, and input outlines |
| **Primary Text** | `#E6EDF3` | Headings, active labels, primary metrics, and high-contrast content |
| **Secondary Text** | `#8B949E` | Supporting labels, units, timestamps, and inactive navigation items |
| **Accent** | `#58A6FF` | Primary actions, active focus states, selected controls, and primary chart series |
| **Normal** | `#3FB950` | Nominal status indicators and active monitoring state |
| **Warning** | `#D29922` | Elevated or attention-required states and warning badges |
| **Critical** | `#F85149` | Fault states, thermal throttling alerts, and destructive action borders |

> **Accessibility Rule**: Status and warning states must combine color with explicit text labels and/or icons; never rely on color alone.

---

## 3. Typography

- **Primary Interface Font**: `Inter`
  - Used for headings, navigation, section titles, body text, labels, and live Dashboard/Hardware numeric readouts.
  - Live numeric metrics must enforce tabular figures (`font-variant-numeric: tabular-nums`) to prevent horizontal layout jitter during updates.
  - Must include appropriate system `sans-serif` fallbacks.
- **Technical Monospace Font**: `JetBrains Mono`
  - Reserved for technical tables, timestamps, software version columns, and diagnostic/activity logs.
  - Must include appropriate `monospace` fallbacks.
- **Asset Delivery**: Prototypes reference Google Fonts CDNs (`fonts.googleapis.com`, `fonts.gstatic.com`); the final local-first application must bundle fonts and icons locally.

---

## 4. Application Shell & Layout Principles

- **Persistent Desktop Shell**:
  - Custom/clean top window bar displaying the `V` logo and `VERGIL`, quick search (`Ctrl + K`), notifications trigger, and window controls.
  - Persistent left navigation sidebar housing the seven approved sections: `Dashboard`, `Hardware`, `Diagnostics`, `Maintenance`, `Security & Updates`, `Activity Log`, and `Settings`, plus a minimal `Monitoring active` indicator at the bottom.
  - Consistent header hierarchy (`Page Title`, concise single-line subtitle, optional top-right section action or status).
- **Proportions & Spacing**:
  - [Hardware (CPU)](hardware/screen.png) establishes the reference proportions for card padding, section gaps, sub-navigation pill bars, chart containers, and border radii (`6px`–`8px` restrained corners).
  - Sidebar width and subtitle layout must accommodate `Hardware Monitoring & System Management` cleanly without truncation.
- **Progressive Disclosure**:
  - Keep the main `Dashboard` scannable with high-level cards, temperature history, active warnings, quick actions, and recent activity.
  - Place granular sensor readouts, per-core grids, advanced hardware details (via expandable accordions), and full event logs in dedicated sections.

---

## 5. Reported Inconsistencies in Exported Design Tokens

Inspection of the exported `DESIGN.md` and `code.html` files revealed the following token inconsistencies across Google Stitch artifacts (reported here without altering the original prototypes):

1. **`DESIGN.md` YAML Frontmatter vs. Prose Palette (All 7 Approved Screens)**
   - The seven approved screens share an identical `DESIGN.md` (`Obsidian Precision`) whose YAML frontmatter defines Material-style hex tokens (`#0b141c` surface/background, `#141c24` / `#182028` / `#222b33` containers, `#dae3ee` on-surface, `#a2c9ff` primary, `#67df70` mapped to `secondary`, `#fabc45` mapped to `tertiary`, `#ffb4ab` error), whereas the `## Colors` prose section in the same file specifies `#0D1117`, `#161B22`, `#1C2128`, `#30363D`, `#58A6FF`, `#3FB950`, `#D29922`, and `#F85149`.
2. **Primary Text Hex Variance**
   - The canonical palette specifies `#E6EDF3` for primary text, while `Obsidian Precision` `DESIGN.md` prose specifies `#F0F6FC` (and its YAML specifies `#dae3ee`).
3. **Divergent `tailwind.config` Usage Across `code.html` Exports**
   - [dashboard/v02/code.html](dashboard/v02/code.html), [hardware/code.html](hardware/code.html), and [diagnostics/code.html](diagnostics/code.html) use `#0D1117`, `#161B22`, `#1C2128`, and `#30363D` directly without the Material-3 `tailwind.config` block.
   - [maintenance/code.html](maintenance/code.html), [security/code.html](security/code.html), [activity/code.html](activity/code.html), and [settings/code.html](settings/code.html) include the Material-3 `tailwind.config` color block (`#0b141c`, `#141c24`, `#a2c9ff`, `#67df70`, etc.) in `<head>` alongside `#0D1117` / `#161B22` / `#30363D` classes in markup.
4. **Superseded `v01` Baseline (`dashboard/v01/DESIGN.md`)**
   - Retains the earlier `Technical Precision` specification (`Geist` font, `#10141a` YAML tokens, `4px` base corner radius) and is preserved solely as historical context.
5. **External CDN Dependencies in Prototypes**
   - All exported `code.html` prototypes reference external CDNs (`cdn.tailwindcss.com`, `fonts.googleapis.com`, `fonts.gstatic.com`) for rapid prototyping; these must be replaced with local assets during implementation.
