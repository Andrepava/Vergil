# Design Review 01 — Initial Dashboard Prototype (`dashboard/v01`)

- **Date**: November 28, 2026
- **Tool**: Google Stitch
- **Methodology**: C.A.S.P.E.R.
- **Objective**: Generate the initial visual design system and Dashboard for VERGIL.
- **Status**: Historical prototype preserved; **requires refinement before final design approval**.

## Referenced Artifacts

- **Initial Design Prompt**: [01_dashboard_initial.md](../prompts/01_dashboard_initial.md)
- **Refinement Prompt (Next Iteration)**: [02_dashboard_refinement.md](../prompts/02_dashboard_refinement.md)
- **Exported Design System**: [DESIGN.md](dashboard/v01/DESIGN.md)
- **Exported Prototype Markup**: [code.html](dashboard/v01/code.html)
- **Exported Visual Render**: [screen.png](dashboard/v01/screen.png)

---

## 1. Human Design Review

### Positive Findings

- Good overall application concept.
- Appropriate dark graphite and blue color palette.
- Useful general navigation structure (all seven planned sections present in the left sidebar).
- Promising foundation for a unified system management application.

### Negative Findings

- Outdated visual appearance.
- Excessive information density on the main Dashboard.
- Confusing Dashboard organization.
- Inadequate rendered typography.
- Outdated logo design.

---

## 2. Technical Review Verification

The following points were previously reported by ChatGPT during technical review and independently checked against [DESIGN.md](dashboard/v01/DESIGN.md), [code.html](dashboard/v01/code.html), and [screen.png](dashboard/v01/screen.png).

### Verified Findings (Confirmed in Exported Files)

1. **Missing or incorrectly loaded font resources — Verified**
   - [DESIGN.md](dashboard/v01/DESIGN.md) specifies `Geist` for interface typography and `JetBrains Mono` for telemetry values and small labels.
   - [code.html](dashboard/v01/code.html) only loads `Material Symbols Outlined` via Google Fonts (`fonts.googleapis.com`) and does **not** load `Geist` or `JetBrains Mono` via `<link>` or `@font-face`.
   - In [screen.png](dashboard/v01/screen.png), the rendered UI falls back to a default serif font across headings, labels, and numerical readouts.

2. **Inadequate font fallback configuration — Verified**
   - In [code.html](dashboard/v01/code.html) (`tailwind.config`), every `fontFamily` token is defined as a single-item array (`["Geist"]` or `["JetBrains Mono"]`) with no `sans-serif`, `system-ui`, or `monospace` fallback stack.

3. **External logo image dependency — Verified**
   - The original export of [code.html](dashboard/v01/code.html) referenced an external `https://lh3.googleusercontent.com/aida/...` image URL for both the title bar and sidebar logos rather than a local or inline SVG asset.
   - In [screen.png](dashboard/v01/screen.png), both logo `<img>` elements failed to load and render as broken-image placeholders displaying the `VERGIL Icon` alt text.
   - *(Publication sanitization)*: Because public accessibility and the absence of opaque session/service identifiers in that external Google Stitch/AIDA asset URL could not be established, both occurrences of the URL in [code.html](dashboard/v01/code.html) were replaced with the non-sensitive placeholder `sanitized-external-logo-placeholder.png` prior to the initial public commit. All other historical design defects and original content remain unmodified, and the original unmodified export is retained locally outside the repository.

4. **Inconsistencies with approved product specifications and safety guardrails — Verified**
   - **Prohibited hardware/firmware controls in design system ([DESIGN.md](dashboard/v01/DESIGN.md))**: Describes target users as *"performance tuners"*, references *"firmware flushes"* for primary accent buttons, and specifies *"Hardware Sliders (Clock/Power limits)"*. Firmware modification and hardware power/frequency limit changes are prohibited by [Safety Guardrails](../SAFETY_GUARDRAILS.md).
   - **Fabricated version and account elements ([code.html](dashboard/v01/code.html), [screen.png](dashboard/v01/screen.png))**: Displays invented version strings (`v1.4.2 local-first`, `v1.4`) and a user profile avatar icon despite VERGIL having no user accounts and no released version.
   - **Arbitrary health percentages & universal temperature ceiling**: Storage rows display invented `S.M.A.R.T. STATE` percentages (`100%`, `99%`), and the thermal chart displays a universal `CRITICAL CEILING 80°C` line across CPU, GPU, and NVMe series.
   - **Unapproved maintenance event & sensor mismatch**: The activity table shows an unapproved `"Trim optimization dispatched"` maintenance event, the status bar reports a `1000ms` (`1.0s`) poll rate instead of the proposed `2s` interval in [Requirements](../REQUIREMENTS.md), and the Network card embeds `Desktop ATX PSU Rails` (`+12V`, `+5V`, `+3.3V`) telemetry.
   - **Layout clipping and palette token drift**: In [code.html](dashboard/v01/code.html), `<main>` uses an undefined `pt-22` utility class below fixed headers, causing the top system meta strip and the top edge of the quick-actions strip to clip underneath the fixed header in [screen.png](dashboard/v01/screen.png). Additionally, [DESIGN.md](dashboard/v01/DESIGN.md) YAML tokens (`#10141a`, `#a2c9ff`, `#67df70`) differ from the prose palette (`#0D1117`, `#58A6FF`, `#3FB950`).

5. **Excessive technical terminology in the user interface — Verified**
   - [code.html](dashboard/v01/code.html) and [screen.png](dashboard/v01/screen.png) expose implementation-heavy and overly technical labels such as `HOST MONITORING SYSTEM`, `Daemon Status`, `Local IPC`, `local IPC socket`, `Security & Daemon Nominal`, `Integrated Thermal Telemetry Matrix`, `Acoustic / Fan`, `Sequential I/O batch`, and `LVL 0/1/2`.

### Observations That Cannot Be Independently Confirmed

- **Prompt-to-output provenance**: While [01_dashboard_initial.md](../prompts/01_dashboard_initial.md) contains the `C.A.S.P.E.R.` prompt and human confirmation links it to `dashboard/v01`, Google Stitch's server-side execution log is not stored in the repository, so exact runtime generation steps cannot be independently verified from static files alone.
- **Interactive behavior and non-Dashboard views**: All sidebar links in [code.html](dashboard/v01/code.html) point to `#` and only sample data is present; multi-page navigation, hardware adaptability across configurations, localization switching, and live monitoring behavior cannot be verified from this static export.
- **Second design iteration (`v02`)**: Execution status and visual output of [02_dashboard_refinement.md](../prompts/02_dashboard_refinement.md) cannot be evaluated because the second design iteration has not yet been imported into the repository.

---

## 3. Resulting Design Decisions

The following decisions were approved for the refinement iteration:

- Adopt a more contemporary, understated professional desktop visual style.
- Use `Inter` as the primary interface font (with proper sans-serif fallbacks and tabular numerals for live metrics).
- Reserve `JetBrains Mono` for technical tables and logs.
- Replace the logo with an original minimal geometric `V` symbol.
- Implement the logo as an inline SVG rather than an external image dependency.
- Reduce Dashboard information density.
- Move detailed hardware metrics (frequencies, power/PSU rails, S.M.A.R.T. details, network metrics, extensive logs) into dedicated sections.
- Improve visual hierarchy and spacing.
- Remove unnecessary technical terminology (e.g., daemon status, IPC transport, polling interval labels, and artificial matrix headings).
- Preserve the approved product scope and [Safety Guardrails](../SAFETY_GUARDRAILS.md).
- Preserve the original dark graphite and steel-blue color palette.
- Do not introduce marketing slogans or taglines.

---

## 4. Outcome

- `dashboard/v01` ([DESIGN.md](dashboard/v01/DESIGN.md), [code.html](dashboard/v01/code.html), [screen.png](dashboard/v01/screen.png)) is preserved unchanged as a historical prototype.
- Final design approval is **withheld** pending refinement.
- The second design iteration ([02_dashboard_refinement.md](../prompts/02_dashboard_refinement.md)) has **not yet been imported** into the repository.
