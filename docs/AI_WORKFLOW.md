# AI Workflow

> **Planning Baseline:** November 28, 2026  
> **Status:** Approved development methodology for the VERGIL project.

VERGIL is an educational Vibe Coding project developed during the Boolean AI Web Developer course.

## Division of Responsibilities

### Human Responsibilities

- Product direction
- Requirement approval
- Safety constraint approval
- Visual design decisions
- Critical evaluation of AI-generated outputs
- Final acceptance of implementation results

### AI Responsibilities

- Structured technical assistance
- Prompt formulation
- UI/UX generation
- Code generation
- Debugging assistance
- Documentation assistance
- Technical review

## Prompt Engineering Methodologies

Methodologies introduced during the course and applied in this project:

- **C.A.S.P.E.R.** — used for UI/UX design and prototyping:
  - **C**ontext
  - **A**udience
  - **S**tyle
  - **P**latform
  - **E**lements
  - **R**equirements
- **T.A.G.** — used for structured technical tasks:
  - **T**ask
  - **A**ction
  - **G**oal

Both frameworks are supplemented with:

- Explicit guardrails and constraints
- Specific objectives and relevant context
- Task decomposition
- Clear completion criteria

## Development Cycle

1. Define the objective.
2. Establish requirements and constraints.
3. Prepare a structured prompt.
4. Generate an output using the appropriate AI tool.
5. Review the output.
6. Identify technical or design issues.
7. Refine the prompt or implementation.
8. Validate the result.
9. Document the iteration.
10. Create a Git commit.

## Documentation Policy

- Preserve prompts as actually used.
- Record significant project decisions and their motivations.
- Preserve relevant design iterations, including rejected prototypes.
- Distinguish human decisions from AI proposals.
- Distinguish planned, implemented, and validated functionality.
- Document issues and failed iterations.
- Maintain documentation throughout development.
- Avoid publishing raw conversations, personal data, or unauthorized course materials.

## Git Policy

- Create meaningful commits after significant milestones.
- Use descriptive commit messages.
- Do not commit local monitoring data, private credentials, or personal information.
- Do not create artificial historical commits.
- Do not commit or push without explicit authorization.

## Independent Audit and Controlled Remediation

### Audit baseline — December 1, 2026

Following the initial development phase, VERGIL underwent a comprehensive independent pre-release audit performed by OpenAI Codex using GPT-6.2-Astra with Extra High reasoning effort.

The audited source revision was:

`3908abdde341d86ab2b1633b1dd249f7f68d4bfa`

The audit identified 31 findings:

- P0 — Critical: 0
- P1 — High: 12
- P2 — Medium: 17
- P3 — Low: 2

The initial release decision was NO-GO.

ChatGPT subsequently performed a secondary source-level assessment through direct read-only GitHub access.

All 31 findings were examined:

- 28 confirmed source-level findings.
- 2 conditional risks.
- 1 partially independently confirmed finding.
- 0 rejected findings.

The secondary assessment did not execute application binaries, Windows operations, or regression tests.

### Audit documentation

The following documents preserve the audit methodology, original evidence, secondary assessment, and remediation strategy:

- `docs/prompts/codex/001_independent_pre_release_audit.md`
- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`

Original audit evidence must remain unchanged.

### Revised AI-assisted development workflow

During the remediation phase, this workflow takes precedence over earlier implementation and acceptance procedures where they conflict.

| Participant | Responsibility |
|---|---|
| ChatGPT | Technical assessment, remediation specifications, source review, acceptance criteria |
| Gemini / Antigravity | Implementation, regression tests, local builds, implementation reports |
| OpenAI Codex | Independent targeted verification and final comprehensive audit |
| Project owner | Scope approval, supervision, commit authorization, operational testing, release decision |

Every remediation task must follow this sequence:

1. Define the approved scope and baseline.
2. Establish technical acceptance criteria.
3. Implement targeted corrections.
4. Add version-controlled regression tests.
5. Execute applicable builds and tests.
6. Produce an implementation report.
7. Review source modifications and test quality.
8. Commit changes after project owner approval.
9. Perform independent verification.
10. Record acceptance or unresolved findings.

### Evidence requirements

Agent-reported success is not sufficient to close a finding.

Regression tests must be reproducible and version-controlled.

Static inspection, mocked execution, real integration testing, and manual acceptance testing must be explicitly distinguished.

Skipped or unexecuted tests must never be reported as passed.

### Remediation sequence

- 011A — Security & Privilege Hardening
- 011B — Persistence & Reliability
- 011C — Maintenance & Update Safety
- 011D — Telemetry & Diagnostic Correctness
- 011E — Deployment & Release Integrity
- 012 — Independent Final Verification
- 013 — Controlled Release Acceptance

No unrelated functionality may be introduced during remediation.

Features that cannot be implemented with sufficient safety and correctness must be restricted or withheld.

The existing release candidate remains in NO-GO status until the required remediation and verification gates have been satisfied.

VERGIL remains an educational, AI-assisted software development project. Final operational and distribution decisions remain under human control.