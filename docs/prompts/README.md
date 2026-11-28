# Prompt Engineering Archive

> **Planning Baseline:** November 28, 2026  
> **Scope:** Index and archival conventions for AI prompts used in the VERGIL project.

## Archival Conventions

All archived prompts in `docs/prompts/` follow these rules:

1. **Preserve original prompts verbatim**: Archived prompts must reflect the exact text used at the time of execution or proposal.
2. **Assign progressive identifiers**: Future prompts must use sequential numeric prefixes (e.g., `03_...`, `04_...`).
3. **Document significant prompt revisions separately**: Major iterations or refinements must be stored as distinct prompt files rather than overwriting earlier versions.
4. **Separate prompts from outputs and reviews**: AI-generated outputs, prototypes, and design reviews (such as files under `docs/design/` and `docs/reviews/`) must be stored separately from the original prompt files.
5. **Distinguish executed prompts from proposed prompts**: Never assume or mark a prompt as executed or validated unless execution is explicitly confirmed.
6. **No retrospective rewriting**: Do not edit or polish archived prompts after the fact to improve quality.
7. **Exclude sensitive information**: Never include private data, credentials, tokens, or sensitive system details in public documentation.

---

## Google Stitch Prompts (UI/UX Design & Prototyping)

| ID | Target AI Tool | Objective | Methodology | Execution Status | Prompt File | Design Output & Review |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `01` | Google Stitch | Initial Dashboard UI/UX design | C.A.S.P.E.R. | Executed *(archived & verified; initial design reviewed and requires refinement)* | [01_dashboard_initial.md](01_dashboard_initial.md) | [v01/](../design/v01/) / [DESIGN_REVIEW_01.md](../design/DESIGN_REVIEW_01.md) *(completed)* |
| `02` | Google Stitch | Dashboard refinement addressing visual hierarchy, typography, branding, information density, and safety constraints | Refinement iteration | Unconfirmed *(prompt archived & verified; execution not confirmed)* | [02_dashboard_refinement.md](02_dashboard_refinement.md) | Not yet imported |

---

## Google Antigravity Prompts (Technical & Documentation Tasks)

| ID | Target AI Tool | Objective | Methodology | Execution Status | Prompt File | Related Review |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `001` | Google Antigravity | Repository foundation initialization | T.A.G. | Executed *(confirmed completion report)* | [antigravity/001_repository_foundation.md](antigravity/001_repository_foundation.md) | N/A |
| `002` | Google Antigravity | Product foundation documentation | T.A.G. | Executed *(confirmed completion report)* | [antigravity/002_product_foundation.md](antigravity/002_product_foundation.md) | [001_product_specification_review.md](../reviews/001_product_specification_review.md) |
| `002B` | Google Antigravity | Product specifications consistency review and refinement | T.A.G. | Executed *(confirmed completion report)* | [antigravity/002B_specifications_review.md](antigravity/002B_specifications_review.md) | [001_product_specification_review.md](../reviews/001_product_specification_review.md) |

---

## Archive Status

- **Google Stitch prompt files**: Both original prompts ([01_dashboard_initial.md](01_dashboard_initial.md) and [02_dashboard_refinement.md](02_dashboard_refinement.md)) have been archived and verified.
- **Initial design iteration (`v01`)**: The initial Dashboard prototype has been imported into [docs/design/v01/](../design/v01/) (`DESIGN.md`, `code.html`, `screen.png`), and [DESIGN_REVIEW_01.md](../design/DESIGN_REVIEW_01.md) has been completed. The initial design is marked as reviewed and requiring refinement before final approval.
- **Second design iteration (`v02`)**: Execution status of [02_dashboard_refinement.md](02_dashboard_refinement.md) remains unconfirmed, and its corresponding design output has not yet been imported into the repository.
