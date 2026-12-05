# Task 012C — Focused Independent Maintenance & Updates Verification

## 1. Baseline

- Project: VERGIL 0.1.0-alpha.
- Branch: `main`.
- Expected HEAD: `6abe53e8aacab71b75ea3c23e40a08ab8e8765e2`.
- Tasks 011A–011F are consolidated.
- Tasks 012A and 012B are complete, with findings awaiting final remediation.
- Release status: NO-GO.

Verify the audited revision and working-tree status.

Existing untracked Codex prompt documents are permitted. Do not modify the audited source revision.

## 2. Objective

Independently verify the original Maintenance & Updates findings assigned to 011C, including the subsequent corrective iterations and the Recycle Bin corrections consolidated through 011F.

The objective is a functional, reasonably safe, usable alpha release.

The objective is not theoretical perfection, exhaustive hardening, or architectural redesign.

Prioritize concrete defects affecting:

- Unauthorized or incorrectly scoped system modifications.
- Unintended deletion or data loss.
- Incorrect software update execution.
- Unsafe or misleading recovery behavior.
- Broken essential maintenance functionality.
- Materially misleading operation results.

## 3. Authoritative references

Read the relevant sections of:

- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`

Verify the exact original requirements and acceptance criteria for:

- V-07 — Recycle Bin operation scope and outcome correctness.
- V-10 — WinGet update execution and recovery.
- V-17 — WinGet executable provenance.
- V-18 — Antivirus status interpretation.
- V-27 — Temporary file cleanup.

Inspect the relevant 011C corrective iterations, 011C-R5, and 011F where necessary to understand the intended remediation.

Implementation reports and prior approvals are not independent evidence of correctness.

## 4. Verification scope

### A. Recycle Bin

Verify:

- Explicit authorization of the live whole-bin scope.
- Native Windows Shell confirmation.
- Direct emptying functionality.
- Correct distinction between preview estimates and actual execution scope.
- Correct handling of items arriving after preview.
- Successful, cancelled, failed, and inconclusive outcomes.
- Conservative E_UNEXPECTED and unsupported AlreadyEmpty classification.
- Absence of fabricated deletion measurements.

Verify that the corrections consolidated in 011F address the previously identified outcome-classification defect.

### B. WinGet updates

Verify:

- Direct update execution.
- Correct package selection and operation scope.
- Executable identity and provenance validation.
- Explicit user authorization.
- Concurrency protection.
- Durable update intent and execution state.
- Timeout and interrupted-operation handling.
- Manual recovery and lock-clear behavior.
- Preservation of process observation evidence.
- Accurate distinction between verified completion, failure, uncertainty, and user-acknowledged recovery.

Prioritize actual execution correctness and recoverability.

Do not reopen the entire persistence or privilege audit.

### C. Antivirus status

Verify:

- Correct representation of available and unavailable provider evidence.
- Handling of contradictory or incomplete antivirus information.
- Absence of unsupported healthy or protected classifications.
- Accurate presentation of supported capabilities.

Distinguish unavailable platform capabilities from functionality disabled as a remediation shortcut.

### D. Temporary file cleanup

Verify:

- Explicit candidate selection and user authorization.
- Binding between reviewed candidates and actual deletion targets.
- Approved filesystem scope.
- Handle-based identity verification.
- Relevant reparse-point and replacement protections.
- Preservation of unrelated files.
- Accurate reporting of deletion, failure, and skipped outcomes.

Verify that direct temporary file cleanup remains operational rather than being replaced by delegation to external tools.

## 5. Existing cross-domain findings

Avoid duplicating findings already identified in previous verification groups.

In particular, account for:

- IV-012A-07: unavailable servicing-conflict inspection treated as permission to proceed.
- IV-012B-05: WinGet reconciliation reporting an empty unresolved backlog after a durable database read failure.

Reference these existing finding IDs where relevant.

Do not independently investigate their complete implementation again unless necessary to establish a distinct maintenance-specific consequence.

Do not count the same underlying defect twice.

## 6. Verification method and resource discipline

This is a focused static verification.

For each original finding:

1. Identify the original failure mechanism.
2. Trace the relevant production execution path.
3. Determine whether the remediation addresses that mechanism.
4. Inspect the relevant checked-in regression assertions.
5. Identify concrete residual defects or regressions.
6. Record a concise, evidence-supported conclusion.

Follow only directly relevant call paths.

Do not:

- Compile the application.
- Execute test suites or cached binaries.
- Investigate MXC limitations.
- Perform comprehensive repository scans.
- Conduct exploratory hardening analysis.
- Repeatedly inspect the same implementation paths.
- Expand the scope to unrelated components.

Static inspection does not establish successful runtime execution.

Runtime acceptance will be performed separately in a suitable Windows environment.

## 7. Mandatory functional preservation

Functionality preservation is a binding project requirement.

Security and functional correctness are equally mandatory.

Disabling an existing feature is not an acceptable remediation strategy.

Do not recommend:

- Removing direct maintenance operations.
- Replacing functional operations with external Windows tool shortcuts.
- Converting operational features into read-only functionality.
- Hiding or disabling controls to avoid correcting their implementation.
- Introducing disproportionate restrictions that render legitimate operations unusable.
- Weakening existing security protections to restore functionality.

Where a defect is established, identify a correction that preserves the intended operational capability.

If a genuine platform limitation prevents the current implementation from operating correctly, identify the limitation and propose a technically viable alternative that preserves functional utility.

Do not independently authorize feature removal or functional degradation.

Any unresolved conflict between safety and functionality must be explicitly reported to the project owner.

## 8. Acceptance priorities

Distinguish between:

- Release blockers: concrete unacceptable safety risks, unintended data loss, broken essential functionality, or materially misleading operation results.
- Non-blocking defects: limited problems compatible with a documented alpha release.
- Runtime verification limitations.
- Genuine platform limitations.

Exclude speculative hardening opportunities and optional architectural improvements.

Do not automatically classify every P2 or P3 defect as release-blocking.

Report additional defects only when directly encountered within the assigned execution paths and supported by concrete source evidence.

For every demonstrated defect, describe the minimum sufficient correction while preserving functionality.

Codex will subsequently be responsible for implementing the accepted corrections. Make the findings actionable and reproducible.

## 9. Required output

Return one concise structured report in chat.

### A. Baseline

- Audited commit.
- Working-tree status.
- Scope actually inspected.
- Confirmation that no build or test was executed.

### B. Original findings

For every assigned 011C finding:

- Finding ID.
- Original severity.
- Status: VERIFIED RESOLVED, PARTIALLY RESOLVED, UNRESOLVED, or NOT VERIFIED.
- Relevant source paths and line numbers.
- Brief explanation of the actual behavior.
- Relevant regression assertions.
- Remaining runtime verification requirements.
- Release-blocking status and justification.

Do not omit original findings.

### C. Additional concrete defects

For each justified new finding:

- ID using prefix `IV-012C`.
- Severity.
- Exact source evidence.
- Preconditions.
- Actual failure mechanism.
- Realistic user or system impact.
- Minimum required correction.
- Functional preservation requirements.
- Required regression coverage.
- Release blocker or non-blocking backlog candidate.

Reference existing 012A and 012B findings instead of duplicating them.

### D. Functional capability assessment

Summarize the source-level evidence for:

- Direct Recycle Bin emptying.
- Direct temporary file cleanup.
- Direct WinGet updates.
- Interrupted-update recovery.
- Administrative maintenance operations.
- Antivirus status reporting.

For each capability, distinguish:

- Implemented and apparently reachable.
- Concrete functional defect.
- Platform-dependent availability.
- Runtime behavior not yet verified.

Do not claim operational success solely from source inspection.

### E. Controlled acceptance requirements

List only the essential runtime checks required to establish that the reviewed maintenance and update features operate correctly and safely.

Do not execute these operations during this task.

### F. Verdict

Return exactly one scoped verdict:

- PASS
- PASS WITH RESERVATIONS
- FAIL
- INCONCLUSIVE

Justify the verdict using concrete findings.

Distinguish static verification from runtime acceptance.

## 10. Restrictions

Do not modify application code or tests.

Do not implement corrections yet.

Do not commit, push, package, install, or uninstall VERGIL.

Do not perform actual maintenance, deletion, antivirus, or software update operations.

Do not save the report in the repository.

Do not start Task 012D.

Leave the audited source revision unchanged.

Stop after returning the report.

Global release status remains NO-GO.