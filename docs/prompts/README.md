# Prompt Engineering Archive

The tables below catalogue the early design and foundation work. For the full series, browse the [Antigravity development and remediation prompts](antigravity/) and [Codex verification and remediation prompts](codex/), including [Task 013G](codex/013G_documentation_consistency_alignment.md). Use the [documentation index](../README.md) for current behavior and release status.

> **Consolidation Baseline:** November 29, 2026  
> **Scope:** Index and archival conventions for AI prompts used in the VERGIL project.

## Archival Conventions

**Public copies from 015J-R2.** A prompt marked “Sanitized public derivative” preserves the request with local filesystem references generalized. Its verbatim original and checksum are retained privately. `REPO_ROOT`, `WORKSPACE_ROOT` and `ARCHIVE_ROOT` identify the repository, workspace and private archive without specifying their locations. Historical instructions about verbatim archiving apply to the preserved originals.

The following conventions apply to the original records:

1. **Preserve original prompts verbatim**: Archived prompts must reflect the exact text used at the time of execution or proposal.
2. **Assign progressive identifiers**: Future prompts must use sequential numeric prefixes (e.g., `03_...`, `04_...`).
3. **Document significant prompt revisions separately**: Major iterations or refinements must be stored as distinct prompt files rather than overwriting earlier versions.
4. **Separate prompts from outputs and reviews**: AI-generated outputs, prototypes, and design reviews (such as files under `docs/design/` and `docs/reviews/`) must be stored separately from the original prompt files.
5. **Distinguish executed prompts from proposed prompts**: Never assume or mark a prompt as executed or validated unless execution is explicitly confirmed.
6. **No retrospective rewriting**: Do not edit or polish archived prompts after the fact to improve quality.
7. **Exclude sensitive information**: Never include private data, credentials, tokens, or sensitive system details in public documentation.

---

## Google Stitch Prompts (UI/UX Design & Prototyping)

| ID | Screen / Scope | Target AI Tool | Objective | Methodology | Execution Status | Prompt File | Design Output & Review |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `01` | Dashboard (`v01`) | Google Stitch | Initial Dashboard UI/UX design and visual system | C.A.S.P.E.R. | Executed *(superseded by `v02`)* | [01_dashboard_initial.md](01_dashboard_initial.md) | [dashboard/v01/](../design/dashboard/v01/) / [DESIGN_REVIEW_01.md](../design/DESIGN_REVIEW_01.md) |
| `02` | Dashboard (`v02`) | Google Stitch | Dashboard refinement (typography, branding, visual hierarchy, density, safety constraints) | Refinement iteration | Executed *(approved visual reference)* | [02_dashboard_refinement.md](02_dashboard_refinement.md) | [dashboard/v02/](../design/dashboard/v02/) / [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `03` | Hardware | Google Stitch | Initial Hardware monitoring UI (CPU reference & sub-navigation) | C.A.S.P.E.R. | Executed *(superseded by `04`; intermediate export not retained)* | [03_hardware.md](03_hardware.md) | [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `04` | Hardware | Google Stitch | Hardware CPU layout refinement (metric cards, thermal history, core utilization, expandable details) | Refinement iteration | Executed *(approved visual reference)* | [04_hardware_refinement.md](04_hardware_refinement.md) | [hardware/](../design/hardware/) / [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `05` | Diagnostics | Google Stitch | Initial System Diagnostics UI | C.A.S.P.E.R. | Executed *(superseded by `06`; intermediate export not retained)* | [05_diagnostics.md](05_diagnostics.md) | [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `06` | Diagnostics | Google Stitch | Diagnostics layout refinement (alignment, panel boundaries, hierarchy, information density) | Refinement iteration | Executed *(approved visual reference)* | [06_diagnostics_refinement.md](06_diagnostics_refinement.md) | [diagnostics/](../design/diagnostics/) / [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `07` | Maintenance | Google Stitch | Initial Maintenance UI | Structured UI prompt *(Context & audience, Style & platform, Elements, Requirements)* | Executed *(superseded by `08`; intermediate export not retained)* | [07_maintenance.md](07_maintenance.md) | [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `08` | Maintenance | Google Stitch | Maintenance refinement (canvas parity with Hardware CPU, typography, spacing, review controls) | Refinement iteration | Executed *(approved visual reference)* | [08_maintenance_refinement.md](08_maintenance_refinement.md) | [maintenance/](../design/maintenance/) / [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `09` | Security & Updates | Google Stitch | Initial Security & Updates UI | Structured UI prompt *(Context & audience, Style & platform, Elements, Requirements)* | Executed *(superseded by `10`; intermediate export not retained)* | [09_security_updates.md](09_security_updates.md) | [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `10` | Security & Updates | Google Stitch | Security & Updates refinement (navigation, update selection, version columns) | Refinement iteration | Executed *(approved visual reference)* | [10_security_updates_refinement.md](10_security_updates_refinement.md) | [security/](../design/security/) / [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `11` | Activity Log | Google Stitch | Activity Log UI (filters, chronological log, separate severity and result columns) | Structured UI prompt *(Context & audience, Style & platform, Elements, Requirements)* | Executed *(approved on first iteration)* | [11_activity.md](11_activity.md) | [activity/](../design/activity/) / [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `12` | Settings | Google Stitch | Initial Settings UI | Structured UI prompt *(Context & audience, Style & platform, Elements, Requirements)* | Executed *(superseded by `13`; intermediate export not retained)* | [12_settings.md](12_settings.md) | [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |
| `13` | Settings | Google Stitch | Settings refinement (simplified terminology, removed invented implementation indicators) | Refinement iteration | Executed *(approved visual reference)* | [13_settings_refinement.md](13_settings_refinement.md) | [settings/](../design/settings/) / [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) |

---

## Google Antigravity Prompts (Technical & Documentation Tasks)

| ID | Target AI Tool | Objective | Methodology | Execution Status | Prompt File | Related Review |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `001` | Google Antigravity | Repository foundation initialization | T.A.G. | Executed *(confirmed completion report)* | [antigravity/001_repository_foundation.md](antigravity/001_repository_foundation.md) | N/A |
| `002` | Google Antigravity | Product foundation documentation | T.A.G. | Executed *(confirmed completion report)* | [antigravity/002_product_foundation.md](antigravity/002_product_foundation.md) | [001_product_specification_review.md](../reviews/001_product_specification_review.md) |
| `002B` | Google Antigravity | Product specifications consistency review and refinement | T.A.G. | Executed *(confirmed completion report)* | [antigravity/002B_specifications_review.md](antigravity/002B_specifications_review.md) | [001_product_specification_review.md](../reviews/001_product_specification_review.md) |
| `003` | Google Antigravity | Application foundation shell (WPF + WebView2 + React + TypeScript) | Structured prompt | Executed *(recorded in Git commit `f5cc183`)* | [antigravity/003_application_foundation.md](antigravity/003_application_foundation.md) | N/A |
| `004` | Google Antigravity | Hardware monitoring engine & live Dashboard/Hardware integration | Phased execution prompt | Executed *(subsequently audited in `004B`)* | [antigravity/004_hardware_engine.md](antigravity/004_hardware_engine.md) | [002_hardware_engine_validation.md](../reviews/002_hardware_engine_validation.md) |
| `004B` | Google Antigravity | Hardware monitoring audit, safety remediation, and measurement corrections | T.A.G. + Guardrails | Executed *(built, regression-tested, and standard-user runtime observed)* | [antigravity/004b_hardware_audit.md](antigravity/004b_hardware_audit.md) | [002_hardware_engine_validation.md](../reviews/002_hardware_engine_validation.md) |

---

## Archive Status

- **Google Stitch UI/UX phase complete**: All 13 Stitch prompts (`01` through `13`) have been executed, archived verbatim, and mapped to the seven approved screen designs documented in [DESIGN_REVIEW_02.md](../design/DESIGN_REVIEW_02.md) and [DESIGN_SYSTEM.md](../design/DESIGN_SYSTEM.md).
- **Prototype retention**: The initial Dashboard prototype ([dashboard/v01/](../design/dashboard/v01/)) is retained alongside [DESIGN_REVIEW_01.md](../design/DESIGN_REVIEW_01.md) as the baseline iteration; intermediate rejected prototypes for other sections were intentionally not all retained to reduce documentation overhead.
