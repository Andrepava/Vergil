# Design Review 02 — Consolidated UI/UX Design Review

- **Date**: November 29, 2026
- **Tool**: Google Stitch
- **Scope**: Consolidation of all seven primary VERGIL desktop screens, reviewed and approved as visual references by the project owner.
- **Status**: Visual design phase **completed** (reference prototypes approved; technical architecture, implementation, and functional validation remain pending).

## Related Documents

- **Initial Dashboard Review (`v01`)**: [DESIGN_REVIEW_01.md](DESIGN_REVIEW_01.md)
- **Consolidated Design System**: [DESIGN_SYSTEM.md](DESIGN_SYSTEM.md)
- **Prompt Archive Index**: [docs/prompts/README.md](../prompts/README.md)

---

## 1. Approved Screen Designs & Iteration Decisions

All seven primary application sections have exported reference artifacts (`DESIGN.md`, `code.html`, `screen.png`) stored in their respective directories under `docs/design/`.

> **Prototype Retention Note**: Aside from the initial Dashboard baseline ([dashboard/v01/](dashboard/v01/)), intermediate rejected prototypes from earlier iterations (for Hardware, Diagnostics, Maintenance, Security & Updates, and Settings) were intentionally not all retained in the repository to reduce documentation overhead.

### 1.1 Dashboard
- **Approved Output**: [dashboard/v02/DESIGN.md](dashboard/v02/DESIGN.md) | [dashboard/v02/code.html](dashboard/v02/code.html) | [dashboard/v02/screen.png](dashboard/v02/screen.png)
- **Historical Baseline**: [dashboard/v01/](dashboard/v01/) (reviewed in [DESIGN_REVIEW_01.md](DESIGN_REVIEW_01.md))
- **Prompts**: [01_dashboard_initial.md](../prompts/01_dashboard_initial.md), [02_dashboard_refinement.md](../prompts/02_dashboard_refinement.md)
- **Key Decisions**:
  - Replaced missing/fallback serif typography with `Inter` (with tabular numerals) and `JetBrains Mono` for logs/timestamps.
  - Replaced broken external logo URLs with an inline geometric steel-blue `V` SVG logo and removed user profile/account UI.
  - Improved visual hierarchy and reduced Dashboard density to four primary overview cards (`CPU`, `GPU`, `Memory`, `Storage`), one prominent `Temperature history` chart, active warning banner, `Quick actions`, and `Recent activity`.

### 1.2 Hardware
- **Approved Output**: [hardware/DESIGN.md](hardware/DESIGN.md) | [hardware/code.html](hardware/code.html) | [hardware/screen.png](hardware/screen.png)
- **Prompts**: [03_hardware.md](../prompts/03_hardware.md), [04_hardware_refinement.md](../prompts/04_hardware_refinement.md)
- **Key Decisions**:
  - Established the refined `CPU` view as the layout and component-proportion reference across the application.
  - Separated primary metrics (`Temperature`, `Utilization`, `Frequency`, `Power`) into four uncluttered cards.
  - Structured the view with a dedicated `Temperature history` chart (`Current`, `Min`, `Avg`, `Max`), a `Core utilization` grid (`16 Physical Cores` with toggle to logical processors), and a collapsed expandable `Advanced processor details` panel for progressive disclosure.
  - Preserved horizontal section sub-navigation (`CPU`, `GPU`, `Memory`, `Storage`, `Cooling`, `Power`, `Network`, `Processes`).

### 1.3 Diagnostics
- **Approved Output**: [diagnostics/DESIGN.md](diagnostics/DESIGN.md) | [diagnostics/code.html](diagnostics/code.html) | [diagnostics/screen.png](diagnostics/screen.png)
- **Prompts**: [05_diagnostics.md](../prompts/05_diagnostics.md), [06_diagnostics_refinement.md](../prompts/06_diagnostics_refinement.md)
- **Key Decisions**:
  - Corrected page proportions, alignment, and 1px panel boundaries to match the approved `Dashboard` and `Hardware` shell.
  - Reduced visible information density into a clear scan action banner (`Configure scan`), a 2×2 grid of diagnostic domain cards (`System`, `Storage`, `Windows Integrity`, `Battery & Power`), and a `Recent diagnostic results` summary table.

### 1.4 Maintenance
- **Approved Output**: [maintenance/DESIGN.md](maintenance/DESIGN.md) | [maintenance/code.html](maintenance/code.html) | [maintenance/screen.png](maintenance/screen.png)
- **Prompts**: [07_maintenance.md](../prompts/07_maintenance.md), [08_maintenance_refinement.md](../prompts/08_maintenance_refinement.md)
- **Key Decisions**:
  - Aligned canvas proportions, typography, and spacing with the approved `Hardware` (`CPU`) reference screen.
  - Organized operations into explicit groups (`Guided maintenance`, `System Cleanup`, `Windows Maintenance`, `System Repair`) with explicit `Preview` / `Review` action buttons and no preselected or automatic system modifications.

### 1.5 Security & Updates
- **Approved Output**: [security/DESIGN.md](security/DESIGN.md) | [security/code.html](security/code.html) | [security/screen.png](security/screen.png)
- **Prompts**: [09_security_updates.md](../prompts/09_security_updates.md), [10_security_updates_refinement.md](../prompts/10_security_updates_refinement.md)
- **Key Decisions**:
  - Corrected sidebar navigation state and panel layout parity without changing core section grouping.
  - Separated `Microsoft Defender` status/actions (`Update signatures`, `Quick scan`), `Software Updates` discovery/selection (`Check for updates`, `Select all`, `Review selected`), and `Recent activity`.
  - Refined the software update list with explicit opt-in checkboxes (unchecked by default) and dedicated `Current Version` and `Available Version` columns.

### 1.6 Activity Log
- **Approved Output**: [activity/DESIGN.md](activity/DESIGN.md) | [activity/code.html](activity/code.html) | [activity/screen.png](activity/screen.png)
- **Prompt**: [11_activity.md](../prompts/11_activity.md)
- **Key Decisions**:
  - Approved on the first iteration without requiring a refinement prompt.
  - Provides keyword search, `Category`, `Severity`, and time-range filters, `Export log` menu, pagination, and a structured table featuring separate `Severity` and `Result` columns alongside `Timestamp`, `Category`, `Event`, and `Action` (`Details`).

### 1.7 Settings
- **Approved Output**: [settings/DESIGN.md](settings/DESIGN.md) | [settings/code.html](settings/code.html) | [settings/screen.png](settings/screen.png)
- **Prompts**: [12_settings.md](../prompts/12_settings.md), [13_settings_refinement.md](../prompts/13_settings_refinement.md)
- **Key Decisions**:
  - Simplified technical terminology and removed invented implementation/version indicators from the interface.
  - Retained the five preference tabs (`General`, `Monitoring`, `Notifications`, `Data & Storage`, `About`), clean local-first wording (`All preferences are stored locally.`), and clear controls for language, theme, startup, and window-close tray behavior.

---

## 2. Implementation Considerations (Separate from Approved Visual Decisions)

While the visual layouts above are approved as design references, the exported Stitch HTML/CSS artifacts remain static prototypes containing sample data and minor residual prototype artifacts. The following technical and safety requirements must be enforced during implementation (without modifying the approved visual identity):

1. **Cross-screen consistency**: Standardize typography scales, spacing, sidebar label width (avoiding subtitle truncation seen in several prototype screenshots, e.g., `Hardware Monitoring & System ...`), and control sizes across all seven screens using [DESIGN_SYSTEM.md](DESIGN_SYSTEM.md).
2. **Hardware-adaptive layouts**: Dynamically adapt cards, tabs, and sections to the detected desktop or laptop hardware (e.g., multiple GPUs, multiple physical drives, available thermal/fan sensors).
3. **Accurate chart rendering**: Implement real, continuous data rendering for temperature/utilization charts and fix static SVG prototype artifacts (such as the early-terminating GPU curve in `dashboard/v02` and overlapping `40°C` / `0m` axis labels in `hardware`).
4. **Conditional battery information**: Display battery and power metrics only when compatible battery hardware is detected; hide or omit desktop-inapplicable battery panels cleanly.
5. **Explicit handling of unavailable sensor data**: Display unsupported or unreadable sensors as explicitly unavailable; never fabricate readings or substitute missing values with `0`.
6. **Clear distinction between diagnostic findings and operation results**: Keep read-only diagnostic observations (`Diagnostics`) visually and semantically distinct from user-confirmed maintenance/repair outcomes (`Maintenance`, `Activity Log`).
7. **Explicit confirmation before system-modifying operations**: Every cleanup, repair (`DISM`, `SFC`), Defender scan/update, or WinGet package installation must present a preview/review step and require explicit user confirmation, with no preselected actions.
8. **Remove fabricated system states and prototype remnants**: Do not carry over static sample/prototype labels such as `Trim optimization completed` or `Hardware polling: 1000ms` / `Local IPC` in [dashboard/v02/code.html](dashboard/v02/code.html), `• ENGINE READY` in [diagnostics/code.html](diagnostics/code.html), `SFC /verifyonly` in [activity/code.html](activity/code.html), or `"persistent background daemon execution"` in [settings/code.html](settings/code.html) unless backed by validated requirements and real system state.
9. **No universal thermal warning thresholds**: Replace static illustrative chart ceilings or fixed drive thresholds with hardware-specific thermal thresholds grounded in reliable technical data.
10. **Progressive disclosure of technical information**: Keep the Dashboard scannable while placing detailed per-sensor metrics, frequencies, S.M.A.R.T. tables, processes, and advanced processor details inside dedicated views and expandable sections.
11. **Local font and graphical assets**: Bundle `Inter`, `JetBrains Mono`, icon assets, and styling locally in the final desktop application instead of loading external CDNs (`fonts.googleapis.com`, `fonts.gstatic.com`, `cdn.tailwindcss.com`), preserving offline local-first operation.
12. **Clear application exit action when running in the system tray**: When *"Minimize to system tray when closing the window"* is enabled, provide an explicit and accessible way to exit VERGIL completely (e.g., via the system tray menu and/or application UI).
