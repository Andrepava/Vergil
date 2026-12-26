# VERGIL documentation

For Windows 11 x64, [0.1.0-alpha](reviews/014D-final-acceptance.md) is the published educational release. **0.1.1-alpha remains unpublished.** Its 015I candidate received partial manual acceptance. Check [release evidence](RELEASE_STATUS.md) before selecting a package. Production remains NO-GO.

| Current reference | What it covers |
| --- | --- |
| [Architecture and privilege separation](ARCHITECTURE.md) | Desktop, local UI, managed services, launcher, worker, authenticated IPC and operation scopes |
| [Functionality and local data](OPERATIONS.md) | Measurements and their limits, diagnostics, maintenance, updates, history, privacy and shutdown |
| [Build and deployment](BUILD_AND_DEPLOYMENT.md) | Requirements, source builds, unsigned packaging, installation, upgrade, recovery and uninstall |
| [Release evidence and acceptance](RELEASE_STATUS.md) | Source and archive identities, 014D and 015I coverage, unresolved cases and historical evidence gaps |
| [Third-party notices](../THIRD_PARTY_NOTICES.md) | Dependency inventory, distributed license texts and outstanding redistribution review |

## Historical records

These are dated specifications, requests, source diffs, observations and reviews. Read their platform targets, planned capabilities, task numbers, measurements and conclusions in the context of the revision they describe.

The pre-013G project introduction includes the original development credits, antivirus observation and design gallery. From a checkout, use `git show cd4d667:README.md` to read that version.

| Collection | Contents |
| --- | --- |
| [Vision](PROJECT_VISION.md), [requirements](REQUIREMENTS.md), [safety guardrails](SAFETY_GUARDRAILS.md) and [AI workflow](AI_WORKFLOW.md) | Original planning decisions, constraints and development process. The workflow retains the earlier acceptance numbering. |
| [Task 010 architecture and verification snapshot](ARCHITECTURE-task-010.md) | Original architecture, build results and one-machine observations |
| [Independent audit](audits/001_independent_audit_report.md), [findings assessment](audits/001_findings_assessment.md) and [remediation plan](audits/001_remediation_plan.md) | Original findings register, assessment and proposed sequence |
| [Narrative reviews](reviews/), [013G documentation review](reviews/013G_documentation_review.md) and [archived code reviews](../Vergil%20Review/) | Early product and hardware validation reports, the documentation findings, and the original 011/013 and 014D-R1 review diffs. The diffs retain the original filenames and finding IDs. |
| [Prompt archive](prompts/README.md), [Antigravity tasks](prompts/antigravity/) and [Codex tasks](prompts/codex/) | Stitch design prompts, development instructions, independent verification and corrective iterations, including [Task 013G](prompts/codex/013G_documentation_consistency_alignment.md) |
| [Design system](design/DESIGN_SYSTEM.md), [first](design/DESIGN_REVIEW_01.md) and [consolidated](design/DESIGN_REVIEW_02.md) design reviews | Visual specification and screen-by-screen review. Browse the [organized Stitch exports](design/), [original Stitch tree](../stitch/) and [foundation-shell screenshots](screenshots/). The dashboard has two design iterations. |

Use the [preserved dashboard v01 screenshot](design/dashboard/v01/screen.png) to view that iteration. Its organized HTML export refers twice to a logo placeholder absent from the archive.
