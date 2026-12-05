# Task 012F — Final Integration Verification

## Baseline

- Project: VERGIL 0.1.0-alpha.
- Branch: main.
- Expected HEAD: 6abe53e8aacab71b75ea3c23e40a08ab8e8765e2.
- Tasks 011A–011F are consolidated.
- Independent verification tasks 012A–012E are complete.
- Global release status: NO-GO.

Verify the audited revision. Existing untracked verification prompts are permitted.

## Objective

Complete the independent verification phase through a narrowly scoped assessment of critical interactions between components.

This is NOT another comprehensive repository audit.

The project must now transition from analysis to corrective implementation and functional acceptance.

## Scope

Read the integration and final verification requirements in:

- docs/audits/001_remediation_plan.md
- docs/audits/001_findings_assessment.md

Inspect only essential cross-component interactions that were not adequately covered by the preceding verification groups:

1. Desktop authorization, elevated launcher, worker dispatch, and operation completion.
2. Maintenance and software update execution, durable persistence, shutdown, and restart recovery.
3. Hardware acquisition, transport, diagnostic interpretation, and presentation.
4. Deployment integrity, installed application startup, and privileged component availability.

Focus exclusively on concrete integration defects that could prevent normal operation, cause unintended system modifications or data loss, or produce materially incorrect results.

Do not repeat the five preceding subsystem audits.

## Existing findings

The preceding verification tasks produced:

- 012A: 7 additional findings.
- 012B: 5 additional findings.
- 012C: 10 additional findings.
- 012D: 11 additional findings.
- 012E: 9 additional findings.

Total: 42 additional findings.

Their detailed reports are retained by the project coordinator.

Do not reconstruct or rediscover these findings through repository-wide inspection.

Where a potential integration issue overlaps an existing subsystem defect, describe the dependency without unnecessarily duplicating the underlying finding.

The project coordinator will consolidate the complete finding register after this task.

## Mandatory functional preservation

All existing intended operational capabilities must be preserved.

Disabling, removing, hiding, or degrading functionality is not an acceptable correction.

Security and functional correctness are equally mandatory.

Every demonstrated defect must have an actionable correction that preserves the intended functionality without weakening security.

Do not recommend additional architecture or dependencies unless demonstrably necessary.

If a genuine technical limitation exists, identify a viable functional alternative. Do not independently authorize feature removal.

## Resource constraints

- Static inspection only.
- No builds.
- No test execution.
- No cached binary execution.
- No comprehensive repository scans.
- No exploratory hardening.
- No repeated subsystem verification.
- No investigation of MXC limitations.
- No speculative findings.

Inspect the minimum source necessary to establish the remaining integration properties.

After each completed integration area, provide a concise visible checkpoint containing the conclusion and essential source references.

If sufficient evidence already exists, conclude the relevant area without further inspection.

## Required output

Return one concise report containing:

### A. Baseline

Audited commit, working-tree status, and scope actually inspected.

### B. Integration assessment

For each of the four integration areas:

- Relevant source evidence.
- Concrete integration defect, if any.
- Existing subsystem dependencies.
- Remaining essential runtime verification.

### C. Additional findings

Only report genuinely distinct, demonstrated defects.

For each:

- ID using prefix IV-012F.
- Severity.
- Exact source location.
- Actual failure mechanism.
- Realistic impact.
- Minimum sufficient correction.
- Functional preservation requirements.
- Required regression coverage.
- Release blocker or non-blocking backlog candidate.

If no additional defects are established, state that explicitly.

### D. Remediation sequencing

Identify important dependencies between corrective implementation groups.

Recommend an efficient implementation order that minimizes repeated changes to the same components.

Do not produce a new architectural redesign or expand the project scope.

### E. Final acceptance

Identify the essential end-to-end checks required to demonstrate that VERGIL is installable, operational, stable, and reasonably safe under normal supported Windows conditions.

Successful static inspection is not equivalent to functional acceptance.

### F. Conclusion

State whether any outstanding integration-specific verification remains necessary before corrective implementation can begin.

The next phase is direct remediation by Codex, followed by controlled functional acceptance.

Do not recommend another comprehensive audit cycle.

## Restrictions

Do not modify code or tests.

Do not implement corrections yet.

Do not commit, push, package, install, upgrade, or uninstall.

Do not write reports or checkpoints to repository files.

Do not initiate another task.

Stop after returning the report.

Global release status remains NO-GO.