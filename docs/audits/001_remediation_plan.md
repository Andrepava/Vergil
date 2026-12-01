# VERGIL — Pre-Release Remediation Plan

## 1. Project baseline

| Field | Value |
|---|---|
| Project | VERGIL |
| Target release | 0.1.0-alpha |
| Date | 2026-12-01 |
| Audited commit | 3908abdde341d86ab2b1633b1dd249f7f68d4bfa |
| Original findings | 31 |
| Current release decision | NO-GO |
| Remediation status | Pending |

### Reference documents

- `docs/prompts/codex/001_independent_pre_release_audit.md`
- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/SAFETY_GUARDRAILS.md`
- `docs/REQUIREMENTS.md`
- `docs/ARCHITECTURE.md`

The findings assessment defines the technical correction and acceptance requirements for each individual finding.

## 2. Objective

Resolve the independently identified defects and establish sufficient reproducible evidence to support a new release decision.

This remediation phase is not a feature development phase.

The existing architecture, visual identity, technology stack, and local-first philosophy must be preserved unless a narrowly scoped architectural change is necessary to resolve a verified defect.

## 3. Mandatory constraints

- No unrelated feature development.
- No new hardware monitoring drivers.
- No hardware tuning functionality.
- No arbitrary command execution.
- No automatic corrective actions.
- No weakening of privilege boundaries.
- No antivirus disabling or security exclusions.
- No forced termination of active Windows servicing.
- No fabricated hardware readings.
- No unsupported success or security claims.
- No destructive testing against real user data.
- No public distribution before final acceptance.
- No weakening of tests to obtain passing results.

When a feature cannot be implemented with sufficient safety and correctness, it must be restricted or withheld rather than presented as fully supported.

## 4. Remediation sequence

| Task | Group | Findings | Count |
|---|---|---|---:|
| 011A | Security & Privilege Hardening | V-02, V-03, V-04, V-05, V-06, V-13, V-14, V-15 | 8 |
| 011B | Persistence & Reliability | V-12, V-24, V-26, V-29 | 4 |
| 011C | Maintenance & Update Safety | V-07, V-10, V-17, V-18, V-27 | 5 |
| 011D | Telemetry & Diagnostic Correctness | V-11, V-19, V-20, V-21, V-22, V-23, V-25, V-28 | 8 |
| 011E | Deployment & Release Integrity | V-01, V-08, V-09, V-16, V-30, V-31 | 6 |
| 012 | Independent Final Verification | All findings | 31 |
| 013 | Controlled Release Acceptance | Final candidate | — |

The sequence prioritizes privilege boundaries and persistence integrity before operations that depend on those guarantees.

## 5. Task 011A — Security & Privilege Hardening

### Scope

- Standard-user desktop enforcement.
- Consistent deployment ownership and ACL validation.
- Secure IPC bootstrap token lifecycle.
- Protected servicing capture directories.
- Verified Defender command provenance.
- Bidirectional IPC endpoint authentication.
- Response correlation and duplicate request protection.
- Bounded IPC messages and deadlines.
- Fail-closed process containment.
- Detached servicing lifecycle and recovery contracts.

### Required outcome

The administrative execution boundary must not silently degrade when a security control fails.

If elevated Defender command provenance cannot be sufficiently established, elevated Defender actions must be withheld.

Durable servicing reconciliation may require integration with Task 011B. Any unresolved cross-task dependency must remain explicitly open.

### Acceptance gate

- Relevant C# and native C++ regression tests are version-controlled.
- Security failure paths are explicitly exercised.
- Existing allowlisted operations remain supported where safe.
- Elevated features cannot start when required protection checks fail.
- Independent targeted review completed.

## 6. Task 011B — Persistence & Reliability

### Scope

- SQLite write queue integrity.
- Reliable synchronization and flush behavior.
- Ordered data clearing.
- Explicit persistence failure reporting.
- Background execution of appropriate slow operations.
- Accurate activity export results.
- Registry and settings consistency.
- Durable operation-state persistence required by servicing and update reconciliation.

### Required outcome

Operational records must not disappear silently, previously cleared records must not reappear, and unresolved operations must not be reported as completed.

### Acceptance gate

- Queue saturation and stalled-writer regression tests.
- Database failure and recovery tests.
- Concurrent clear and write tests.
- Export failure and truncation tests.
- Startup registration compensation and ownership tests.
- UI responsiveness verification.
- Completion of applicable Task 011A persistence dependencies.

## 7. Task 011C — Maintenance & Update Safety

### Scope

- Recycle Bin authorization and result accuracy.
- WinGet timeout and lifecycle reconciliation.
- WinGet package provenance and execution binding.
- Conservative Defender availability classification.
- Restrictive temporary-file cleanup eligibility.
- Complete and transparent cleanup candidate review.

### Required outcome

Every destructive or system-modifying operation must remain within its explicitly authorized scope.

Incomplete or indeterminate operations must not permit unsafe overlapping actions.

### Feature restrictions

- Recycle Bin emptying may be delegated to native Windows functionality if exact authorization cannot be established.
- Elevated Defender operations remain unavailable when provider provenance is uncertain.
- Ambiguous cleanup candidates must remain untouched.
- Unresolved WinGet installations must prevent additional VERGIL-managed installations.

### Acceptance gate

- Controlled destructive-operation fixtures.
- Changed-preview regression tests.
- Personal-document preservation tests.
- WinGet timeout and restart-reconciliation tests.
- Contradictory antivirus status tests.
- Existing handle-based deletion safeguards preserved.

## 8. Task 011D — Telemetry & Diagnostic Correctness

### Scope

- Complete NVMe health evidence propagation.
- Correct NVMe endurance and available-spare semantics.
- Stable GPU identity and independent device histories.
- Battery capacity and rate units.
- Actual versus desired fan speed.
- Diagnostic observation coverage.
- Localized SFC output classification.
- Historical data freshness and request correlation.
- Contextual thermal notification severity.

### Required outcome

Every displayed or persisted measurement must retain its correct physical, temporal, and device-specific meaning.

Unavailable measurements must remain unavailable.

A diagnostic result must not claim successful verification when essential evidence is missing.

### Acceptance gate

- End-to-end NVMe health fixtures.
- Multiple same-role GPU fixtures.
- Relative-capacity and multi-battery fixtures.
- Desired-speed versus measured-speed fixtures.
- Partial diagnostic coverage tests.
- Localized SFC regression fixtures.
- Failed and out-of-order historical response tests.
- Thermal threshold semantics tests.
- Safe handling of existing persisted data.

## 9. Task 011E — Deployment & Release Integrity

### Scope

- Clean and traceable release builds.
- Managed, native, and frontend build provenance.
- Installed-product identity and inventory.
- Safe handling of unknown installation contents.
- Installer and uninstaller transaction serialization.
- Durable upgrade and rollback recovery.
- Safe packaging output paths.
- Documentation accuracy.
- Version metadata consistency.
- Localization and modal accessibility.
- Third-party distribution notices.

### Required outcome

A release artifact must be attributable to an identified clean source revision.

Installation, upgrade, and removal must remain restricted to verified VERGIL-owned content.

### Acceptance gate

- Version-controlled PowerShell regression harness.
- Malformed packaging input tests.
- Unrelated directory and shortcut preservation tests.
- Concurrent installer and uninstaller tests.
- Interrupted upgrade and rollback tests.
- Clean frontend, managed, and native builds.
- Documented toolchain and dependency versions.
- Accurate release instructions.
- Third-party license and dependency review.
- Complete release archive integrity verification.

The final distribution package must not be generated from a dirty working tree or reused unverified binaries.

## 10. Standard implementation workflow

Every remediation task follows the same controlled sequence:

1. Establish the exact task baseline.
2. Review relevant findings and source evidence.
3. Define implementation scope and acceptance criteria.
4. Implement targeted corrections.
5. Add reproducible regression tests.
6. Run applicable build and test commands.
7. Review changed files and potential regressions.
8. Produce an implementation report.
9. Create a dedicated Git commit after owner approval.
10. Perform independent targeted verification.
11. Record acceptance or return the task for correction.

Do not proceed to an unrelated remediation group while an unresolved blocking dependency remains undocumented.

If an independent review requires additional changes, preserve the original implementation commit and record subsequent corrections separately.

## 11. Test evidence requirements

All newly introduced regression tests must be stored in the repository.

Each test report must record:

- Source commit.
- Test command.
- Environment and toolchain.
- Number of tests executed.
- Passed, failed, and skipped results.
- Relevant failure output.
- Environmental prerequisites.
- Whether mocks or real integrations were used.

Conditional prerequisites must produce explicit skipped or unsupported outcomes rather than silent successful returns.

Source-string assertions must not be described as rendered frontend tests.

Mocked process execution must not be described as actual Windows integration testing.

Temporary assertions may support investigation but cannot replace version-controlled regression coverage.

## 12. Agent responsibilities

### ChatGPT

- Technical assessment and remediation planning.
- Targeted implementation specifications.
- Source-level verification.
- Review of regression coverage.
- Identification of unsupported claims and unresolved risks.
- Release acceptance recommendations.

### Google Antigravity / Gemini

- Repository implementation.
- Targeted source modifications.
- Regression test development.
- Controlled local builds and test execution.
- Detailed implementation reports.

### OpenAI Codex

- Independent targeted verification of remediation changes.
- Final comprehensive independent release review.

Targeted reviews should use appropriate reasoning effort. Maximum reasoning effort is reserved for security-sensitive investigations and the final comprehensive audit.

### Project owner

- Approve implementation scope.
- Authorize commits and operational testing.
- Supervise local development.
- Approve feature restrictions and residual limitations.
- Make the final release decision.

No agent may independently authorize public distribution.

## 13. Implementation report format

Each implementation report must include:

- Task identifier.
- Baseline commit.
- Findings addressed.
- Root causes corrected.
- Changed files.
- Architectural decisions.
- Regression tests added.
- Build and test results.
- Remaining limitations.
- Cross-task dependencies.
- Features restricted or withheld.
- Operations deliberately not executed.
- Recommended verification steps.

Avoid unsupported claims such as completely secure, production-ready, fully compatible, or guaranteed safe.

## 14. Finding closure policy

Each finding progresses through the following states:

OPEN → IN IMPLEMENTATION → IMPLEMENTED → INDEPENDENTLY VERIFIED → ACCEPTED

Alternative states:

- BLOCKED
- REJECTED IMPLEMENTATION
- FEATURE WITHHELD
- DEFERRED WITH EXPLICIT ACCEPTANCE

An implementation report does not automatically close a finding.

A deferred finding must have a documented rationale, residual impact, and explicit owner acceptance.

Blocking findings cannot be bypassed merely by accepting their risk. The affected unsafe functionality must be corrected or withheld.

## 15. Task 012 — Independent final verification

Perform a new independent review of the consolidated implementation.

The review must assess:

- Closure evidence for all 31 original findings.
- Additional findings introduced during remediation.
- Regression test quality and reproducibility.
- Cross-component security boundaries.
- Runtime lifecycle and error handling.
- Installer and uninstaller safety.
- Data integrity.
- Measurement correctness.
- Release build provenance.
- Dependency and redistribution requirements.

The reviewer must distinguish static evidence from executed tests and observed runtime behavior.

The final review must provide a new GO, CONDITIONAL GO, or NO-GO recommendation.

## 16. Task 013 — Controlled release acceptance

After sufficient independent verification, validate the newly generated release candidate in a controlled Windows environment.

Minimum acceptance coverage:

- Fresh installation.
- Upgrade from a verified installation.
- Failed upgrade and recovery.
- Standard-user launch.
- Elevated-launch rejection.
- Advanced Monitoring authorization and shutdown.
- Hardware measurement comparison.
- Local persistence and data clearing.
- Maintenance operations using disposable fixtures.
- Security and update lifecycle behavior.
- Application shutdown and restart.
- English and Italian interface behavior.
- Uninstallation and user-data preservation.

Privileged, destructive, and interruption testing must use appropriate disposable environments or virtual-machine snapshots.

Unsupported hardware configurations and tests that cannot be executed must remain explicitly documented.

The final candidate must be identified by its source commit, release version, archive SHA-256, and test evidence. Any subsequent code or package change invalidates the corresponding acceptance evidence until reverified.

## 17. Remediation progress register

| Task | Findings | Implementation | Verification | Acceptance |
|---|---:|---|---|---|
| 011A | 8 | Pending | Pending | Pending |
| 011B | 4 | Pending | Pending | Pending |
| 011C | 5 | Pending | Pending | Pending |
| 011D | 8 | Pending | Pending | Pending |
| 011E | 6 | Pending | Pending | Pending |
| 012 | 31 | N/A | Pending | Pending |
| 013 | Final candidate | Pending | Pending | Pending |

Findings accepted: 0/31.

## 18. Current release decision

**NO-GO**

The existing release archive remains rejected.

Implementation begins with Task 011A only, after explicit project owner approval.

This remediation plan does not authorize installation or public distribution of the current release candidate.