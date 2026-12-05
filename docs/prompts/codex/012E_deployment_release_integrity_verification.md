# Task 012E — Focused Independent Deployment & Release Integrity Verification

## 1. Baseline

- Project: VERGIL 0.1.0-alpha.
- Branch: `main`.
- Expected HEAD: `6abe53e8aacab71b75ea3c23e40a08ab8e8765e2`.
- Tasks 011A–011F are consolidated.
- Tasks 012A–012D are complete, with findings awaiting final remediation.
- Release status: NO-GO.

Verify the audited revision and working-tree status.

Existing untracked Codex prompt documents are permitted.

Do not modify the audited source revision.

## 2. Objective

Independently verify the original Deployment & Release Integrity findings assigned to 011E, including corrective iterations 011E-R1 and 011E-R2.

The objective is to produce a functional, reasonably safe, installable, upgradable, and removable alpha release.

Prioritize concrete defects that could cause:

- Installation of stale, inconsistent, or unintended binaries.
- Modification or deletion of unrelated files.
- Loss of an existing installation or user data.
- Incorrect upgrade or rollback behavior.
- Broken installation or uninstallation.
- Incorrect release provenance.
- Materially misleading deployment outcomes.

This is not an exhaustive installer security audit or an architectural redesign.

## 3. Authoritative references

Read the relevant sections of:

- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`

Verify the exact requirements and acceptance criteria for:

- V-01 — Release build provenance and artifact integrity.
- V-08 — Installation ownership and inventory.
- V-09 — Deployment serialization and durable recovery.
- V-16 — Packaging path and cleanup safety.
- V-30 — Release documentation and distribution requirements.
- V-31 — Localization and modal accessibility.

Consult the 011E, 011E-R1, and 011E-R2 prompts only where necessary.

Previous implementation reports and reviewer approvals are not independent correctness evidence.

## 4. Verification scope

### A. Release provenance — V-01

Inspect the relevant packaging script and build configuration.

Verify:

- Clean and identifiable source revision requirements.
- Managed, native, and frontend components built from the intended revision.
- Prevention of stale artifact inclusion.
- Frontend dependency installation from the lockfile.
- Native command exit-code handling.
- Correct version metadata and provenance recording.
- Manifest completeness and archive integrity.
- Rejection of incomplete or inconsistent release candidates.

Verify actual control flow rather than relying solely on source-string assertions.

Do not build or package the application.

#### Mandatory existing reservation

During the 011E-R2 review, a residual concern was identified in the native command wrapper.

The wrapper resets LASTEXITCODE and temporarily allows native error output without terminating execution.

Determine whether an existing command that cannot actually start can be incorrectly interpreted as successful.

Distinguish:

- Command not found.
- Command found but process creation fails.
- Command starts and returns a nonzero exit code.
- Command starts and returns zero.

Inspect whether the existing regression fixtures distinguish these cases.

Treat this reservation as a hypothesis requiring source verification.

If confirmed, propose the smallest correction that preserves legitimate build output and accurate process failure propagation.

### B. Installation ownership — V-08

Inspect the installer and uninstaller ownership-validation paths.

Verify:

- Persistent product identity and installation inventory.
- Binding between inventory and the actual installation directory.
- Protection against unrelated same-name directories.
- Handling of unexpected files and invalid or missing inventories.
- Start Menu shortcut ownership.
- Explicit and safe legacy migration.
- Preservation of user data by default.
- Appropriate distinction between content ownership and complete installation integrity.

Do not repeat the entire security and ACL audit.

Reference IV-012A-01 for the previously identified hard-link policy discrepancy rather than counting it again.

### C. Deployment transactions and recovery — V-09

Inspect the production installation, upgrade, uninstallation, and recovery paths.

Verify:

- Shared deployment serialization.
- Durable transaction state.
- Validated transaction paths.
- Correct ordering of journal updates and filesystem mutations.
- Preservation of the previous installation until the replacement is committed.
- Verification of restored installation identity.
- Recovery after process interruption.
- Correct distinction between committed deployment and incomplete backup cleanup.
- Accurate reporting of failed or indeterminate rollback.
- Preservation of transaction-specific identity evidence.

#### Mandatory existing reservation

During the 011E-R2 review, a residual concern remained regarding ordinary deployment paths.

Recovery was updated to compare transaction-specific expected inventories and actual file hashes.

However, some ordinary precommit, rollback, and backup-cleanup paths appeared to rely on internally consistent installation inventories rather than the specific identities recorded for the transaction.

Determine whether:

1. Normal installation verifies the intended replacement before commit.
2. Normal rollback verifies the expected previous installation before and after restoration.
3. Backup cleanup is bound to the transaction-owned content.
4. A different but internally consistent installation can be accepted as the expected transaction participant.
5. The ordinary execution and recovery paths enforce equivalent relevant identity guarantees.

Treat this reservation as a hypothesis requiring source verification.

Do not reopen unrelated deployment behavior.

### D. Packaging paths and cleanup — V-16

Verify:

- Release version validation.
- Canonical output path construction.
- Containment within the intended release directory.
- Relevant reparse-point and ancestor validation.
- Safe handling of existing artifacts.
- Prevention of deletion outside verified release artifact scope.

Inspect only directly relevant cleanup and path-validation decisions.

Do not conduct exploratory filesystem attack research.

### E. Documentation and distribution — V-30

Verify that the current documentation accurately describes:

- Supported installation and uninstallation commands.
- Actual installation locations.
- Supported script parameters.
- User-data retention and removal behavior.
- Network-dependent operations.
- Unsigned-release limitations.
- Relevant dependency and redistribution notices.

Identify material discrepancies that could mislead users or prevent distribution.

Do not perform an exhaustive external dependency licensing investigation.

Document any genuine licensing verification requirement separately from implementation defects.

### F. Localization and accessibility — V-31

Verify:

- Document language follows the selected application language.
- Modal dialogs expose appropriate accessible names and descriptions.
- Keyboard navigation and focus management.
- Appropriate initial focus for destructive confirmations.
- Focus restoration.
- Correct behavior when dismissal is temporarily unavailable.

Inspect the directly relevant components and checked-in assertions.

Do not expand this task into a comprehensive accessibility audit.

## 5. Existing cross-domain findings

Avoid duplicating findings established during 012A–012D.

In particular:

- IV-012A-01 concerns installer/runtime hard-link policy divergence.
- Previously identified privilege, persistence, maintenance, and telemetry defects remain assigned to their existing verification groups.

Reference existing finding IDs where relevant.

Only report a distinct deployment-specific defect when its failure mechanism or consequence is materially different.

## 6. Resource discipline and mandatory checkpoints

This is a focused static verification.

For each of the six original findings:

1. Read the original requirement.
2. Trace the relevant production path.
3. Inspect the associated regression assertions.
4. Establish whether the original defect remains.
5. Identify directly related concrete residual defects.
6. Record the minimum sufficient correction.

Do not:

- Compile the application.
- Execute tests or cached binaries.
- Generate release artifacts.
- Investigate MXC limitations.
- Perform comprehensive repository scans.
- Conduct exploratory hardening analysis.
- Repeatedly inspect the same source paths.
- Expand the scope beyond the assigned requirements and explicit reservations.

Do not spend resources proving theoretical attack scenarios that lack a concrete source-level failure mechanism.

### Mandatory incremental checkpoint

After completing each original finding, immediately provide a short visible checkpoint in the conversation.

Each checkpoint must include:

- Finding ID.
- Static verification status.
- Concrete residual defects, if any.
- Essential source locations.
- Remaining runtime verification requirement.
- Release-blocking disposition.

Do not wait until all six findings have been inspected before reporting these results.

Keep checkpoints concise.

If the usage limit interrupts this task, completed checkpoints must remain sufficient to resume without repeating completed inspections.

No checkpoint files may be written to the repository.

## 7. Mandatory functional preservation

Functionality preservation is a binding project requirement.

Security, correctness, and operational utility are equally mandatory.

Disabling functionality is not an acceptable remediation strategy.

Do not recommend:

- Removing installation or upgrade capabilities.
- Disabling uninstallation.
- Eliminating legitimate recovery operations.
- Removing direct maintenance features from distributed builds.
- Restricting normal supported installations merely to avoid correcting deployment defects.
- Hiding controls or substituting documentation for working functionality.
- Weakening security protections to restore functionality.

Where a defect is established, propose a technically viable correction that preserves the intended operational capability.

Do not introduce a new installer framework, additional services, dependencies, or architectural layers unless demonstrably necessary.

If a genuine technical limitation prevents the current approach from working, identify a functional alternative.

Any unresolved conflict between functionality and safety must be explicitly reported to the project owner.

Codex will subsequently implement the accepted corrections. Make every finding actionable.

## 8. Acceptance priorities

Distinguish:

- Release blockers: concrete risks of data loss, unrelated filesystem modification, broken deployment, incorrect release artifacts, or materially misleading recovery.
- Non-blocking defects compatible with a documented alpha release.
- Runtime verification limitations.
- Genuine platform or distribution limitations.

Do not automatically classify every P2 or P3 defect as release-blocking.

Exclude stylistic preferences, speculative hardening, and optional architectural improvements.

Recommend the minimum sufficient correction.

## 9. Final report

After completing the incremental checkpoints, return one concise final report.

### A. Baseline

- Audited commit.
- Working-tree status.
- Scope actually inspected.
- Confirmation that no build or test was executed.

### B. Original findings

For every assigned 011E finding:

- Finding ID.
- Original severity.
- Status: VERIFIED RESOLVED, PARTIALLY RESOLVED, UNRESOLVED, or NOT VERIFIED.
- Relevant source paths and line numbers.
- Brief implementation and regression evidence.
- Remaining runtime verification requirements.
- Release-blocking disposition.

### C. Existing reservations

Explicitly assess both 011E-R2 reservations:

- Native command launch-failure handling.
- Transaction-specific identity enforcement during ordinary deployment.

Classify each as confirmed, partially confirmed, refuted, or not verified.

Include confirmed defects only once in the additional findings section.

### D. Additional concrete defects

For each justified new finding:

- ID using prefix `IV-012E`.
- Severity.
- Exact source evidence.
- Preconditions.
- Actual failure mechanism.
- Realistic impact.
- Minimum required correction.
- Functional preservation requirements.
- Required regression coverage.
- Release blocker or non-blocking backlog candidate.

### E. Functional deployment assessment

Summarize source-level evidence for:

- Release packaging.
- Clean installation.
- Upgrade.
- Interrupted deployment recovery.
- Rollback.
- Uninstallation.
- User-data preservation.
- Packaged application startup prerequisites.

Distinguish implemented behavior from concrete defects and runtime behavior not yet verified.

### F. Controlled acceptance requirements

List only essential runtime checks needed for the eventual Task 013.

Do not execute them.

### G. Verdict

Return exactly one scoped verdict:

- PASS
- PASS WITH RESERVATIONS
- FAIL
- INCONCLUSIVE

Justify the verdict using concrete findings.

Static verification is not successful runtime acceptance.

## 10. Restrictions

Do not modify application code or tests.

Do not implement corrections yet.

Do not commit, push, package, install, upgrade, or uninstall VERGIL.

Do not execute actual deployment operations.

Do not save reports or checkpoints in the repository.

Do not start Task 012F.

Leave the audited source revision unchanged.

Stop after returning the report.

Global release status remains NO-GO.