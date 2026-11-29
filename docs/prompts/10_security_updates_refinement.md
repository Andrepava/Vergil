# VERGIL — Security & Updates Refinement

Refine the existing Security & Updates screen without redesigning its layout.

The current visual design, panel organization, spacing and information density are approved.

Apply only the following corrections.

## 1. Navigation

- Highlight Security & Updates as the active sidebar item.
- Remove the active selection from Maintenance.
- Preserve the existing sidebar design.

## 2. Software Updates

- Replace the ambiguous "Select updates" action with "Select all".
- Allow deselecting all applications through a "Deselect all" action when appropriate.
- Keep individual application checkboxes unchecked by default.
- Disable the "Review selected" button when no applications are selected.
- Add clear, aligned column headers:
  - Application
  - Current version
  - Available version
- Include a compact "Check for updates" action to discover available software updates.

## 3. Recent activity

- Preserve the existing compact activity table.
- Ensure that all displayed events represent previously executed operations.
- Clearly distinguish successful execution from actual security findings.
- Do not display invented security assessments.

## 4. Microsoft Defender

- Preserve the existing panel layout and actions.
- Support unavailable or disabled Defender states without displaying misleading protection indicators.
- Require explicit user confirmation before updating signatures or starting a scan.

## Guardrails

- Do not change the canvas dimensions.
- Do not modify the approved typography, colors, branding or panel styling.
- Do not add unnecessary information, cards or decorative elements.
- Do not introduce automatic update installation.
- Do not preselect software updates.
- Preserve all existing VERGIL safety guardrails.

## Expected result

The same approved Security & Updates screen with corrected navigation, clearer update selection controls and improved table readability.

Apply targeted refinements only. Do not regenerate or redesign the entire interface.