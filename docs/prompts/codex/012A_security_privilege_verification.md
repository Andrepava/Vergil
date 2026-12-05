# Task 012A — Independent Security & Privilege Verification

## 1. Role

Act as an independent security and software correctness reviewer.

You are reviewing VERGIL, a Windows 11 local-first desktop application developed through AI-assisted implementation.

You are not the implementation agent.

Your responsibility is to independently establish whether the security and privilege remediation requirements have been satisfied.

Do not assume that previous implementation reports, successful regression tests, or reviewer approvals establish correctness.

Equally, do not assume that the implementation is defective merely because it was AI-generated.

Base conclusions on reproducible evidence.

## 2. Baseline

- Project: VERGIL 0.1.0-alpha.
- Branch: `main`.
- Expected HEAD: `6abe53e`.
- Expected working tree: clean.
- Tasks 011A–011F: implemented, reviewed, and consolidated.
- Release status: NO-GO.

Verify the full commit hash and working-tree status before starting.

Do not change the audited revision.

## 3. Authoritative reference documents

Read:

- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`

Identify the original findings assigned to Task 011A and their exact remediation and acceptance requirements.

Read the relevant architectural specifications, safety guardrails, and 011A implementation prompts as necessary.

The original audit and findings assessment establish the verification requirements. Implementation prompts explain intended changes but do not constitute evidence of correctness.

## 4. Verification scope

Limit this task to Security & Privilege.

Inspect the directly relevant implementation and test paths concerning:

- Standard-user desktop execution.
- Explicit user-authorized administrative operations.
- Native elevated launcher.
- Trusted deployment validation.
- Windows filesystem ownership and ACL policy.
- Executable and dependency resolution.
- Reparse points, hard links, and unsafe path handling.
- Privileged worker isolation.
- IPC authentication, authorization, input validation, and command allowlisting.
- WebView2 trust boundaries and privileged-operation dispatch.
- Process arguments, environment handling, and executable launch constraints.
- Relevant timeout, cancellation, and process-lifetime protections.
- Security-boundary consistency across managed, native, and deployment components.

Derive the mandatory finding list directly from the authoritative audit documents rather than assuming these categories are exhaustive.

Inspect later remediation changes only where they interact with or could regress the security boundary established by 011A.

Do not independently audit unrelated telemetry, persistence, maintenance, deployment transaction correctness, or release provenance. Those domains have dedicated verification tasks.

However, report concrete cross-domain defects when they directly undermine the security boundary.

## 5. Verification methodology

For every assigned original finding:

1. Identify the original defect and required correction.
2. Locate the relevant implementation at the audited revision.
3. Trace the actual execution path, including relevant consumers and error handling.
4. Verify that the correction addresses the original failure mechanism.
5. Inspect relevant regression tests and their assertions.
6. Determine whether the tests exercise production behavior, synthetic fixtures, mocks, or source-level assumptions.
7. Identify concrete residual defects or regressions.
8. Assign an evidence-supported verification status.

Do not accept a test solely because it passes.

Check whether the tested conditions adequately represent the original failure.

Pay particular attention to inconsistencies between managed and native trust policies, failure paths that weaken authorization, and successful outcomes reported without sufficient security evidence.

## 6. Resource discipline

Use focused repository inspection.

- Read the authoritative requirements first.
- Identify relevant files and call paths before expanding the search.
- Avoid repeatedly reading the entire repository.
- Avoid duplicate test execution.
- Do not generate exhaustive file-by-file commentary.
- Run relevant focused verification suites once unless a failure requires investigation.
- Do not rerun unrelated regression suites merely to increase the total test count.

Do not sacrifice verification quality to reduce resource consumption.

If an important path cannot be verified within the available environment or scope, explicitly report the limitation.

## 7. Finding classification

Classify every original 011A finding as one of:

- VERIFIED RESOLVED: implementation and available evidence satisfy the required correction.
- PARTIALLY RESOLVED: the original failure mechanism is addressed only in part.
- UNRESOLVED: the original defect remains demonstrably present.
- NOT VERIFIED: available evidence is insufficient to establish the required correction.

For newly discovered issues, use:

- P0: critical security or destructive failure.
- P1: material security, authorization, or correctness defect requiring correction before release.
- P2: substantive defect requiring an evidence-based remediation decision.
- P3: limited defect with comparatively minor impact.

Keep separate categories for:

- Concrete defects.
- Environmental verification limitations.
- Accepted architectural limitations.
- Optional improvements.

Do not classify speculative attack scenarios, stylistic preferences, or theoretical hardening opportunities as demonstrated defects.

Each new finding must identify the applicable trust boundary, necessary preconditions, actual failure mechanism, realistic impact, and supporting source evidence.

## 8. Functional preservation

VERGIL is intended to perform useful, explicitly authorized system operations.

Security verification must not assume that the correct remediation is to remove every operation that carries inherent system-level risk.

Distinguish:

- Unauthorized or incorrectly scoped behavior.
- Correctly authorized functionality with inherent operational risk.
- Unsupported platform capabilities.
- User decisions made with accurate information.

Do not recommend disabling legitimate functionality merely to eliminate all theoretical risk.

Where a defect exists, describe the required security property and the smallest coherent correction.

## 9. Testing

Inspect and, where supported, execute the relevant:

- Managed security and privilege regression tests.
- Native launcher security tests.
- PowerShell ACL policy equivalence tests.
- Existing IPC and trust-boundary regression tests.

Use the actual version-controlled test infrastructure.

Record:

- Exact commands.
- Audited commit.
- Environment and privileges.
- Relevant toolchain versions.
- Passed, failed, and skipped counts.
- Tests not executed and reasons.
- Whether evidence is synthetic, fixture-based, or observed live.

Do not claim actual elevated integration verification from mocked tests.

Do not execute destructive system operations, modify the actual user's installation, change Windows security settings, disable antivirus protections, or intentionally invoke unauthorized privileged actions.

Use controlled disposable fixtures for safe validation.

Full packaged Windows acceptance remains assigned to Task 013.

## 10. Mandatory output

Return one structured report in chat.

### A. Verification baseline

- Full audited commit hash.
- Branch and working-tree status.
- Environment.
- Scope actually inspected.
- Tests executed.

### B. Original findings verification matrix

For every original finding assigned to 011A, provide:

- Finding ID.
- Original severity.
- Verification status.
- Implementation evidence with file paths and line numbers.
- Relevant regression evidence.
- Remaining limitations.
- Release-blocking status.

Do not omit original findings.

### C. New defects and regressions

For every concrete additional defect within scope:

- Unique finding ID using prefix `IV-012A`.
- Severity.
- Title.
- Affected files and exact source locations.
- Preconditions.
- Reproducible failure mechanism.
- Actual or realistically demonstrable impact.
- Required correction.
- Required regression coverage.

If no additional defects are established, state that explicitly.

### D. Test evidence

Provide exact commands, results, environment, and limitations.

### E. Security boundary assessment

Summarize:

- Verified authorization behavior.
- Verified privilege separation.
- Verified executable and filesystem trust properties.
- Unresolved or insufficiently verified security properties.
- Cross-domain concerns requiring follow-up in later verification tasks.

### F. Task verdict

Return exactly one scoped verdict:

- PASS
- PASS WITH RESERVATIONS
- FAIL
- INCONCLUSIVE

Explain the verdict using the actual findings.

A scoped PASS does not authorize public release.

## 11. Mandatory restrictions

This is an independent verification task, not a remediation task.

Do not:

- Modify application code.
- Modify existing tests.
- Change architecture.
- Implement suggested fixes.
- Commit or push.
- Generate a release package.
- Install or uninstall VERGIL.
- Start Task 012B.
- Save the report in the repository without explicit owner authorization.

Leave the audited source working tree unchanged.

Report any generated build or test artifacts that affect repository status.

Do not continue into another verification group.

Stop after returning the report.

Global release status remains NO-GO.