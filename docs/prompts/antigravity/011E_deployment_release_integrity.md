# Task 011E — Deployment & Release Integrity

## 1. Baseline

- Project: VERGIL 0.1.0-alpha
- Branch: `main`
- Expected HEAD: `f0e4bad`
- Expected working tree: clean.
- Tasks 011A, 011B, 011C/R5, and 011D/R1/R2 are consolidated.
- Latest reported managed regression suite: 368 passed.
- Latest reported frontend behavioral suite: 12 passed.
- Release status: NO-GO.

Verify the baseline before implementation.

## 2. Objective and authoritative references

Address exclusively:

- V-01 — Release provenance.
- V-08 — Installed-content ownership.
- V-09 — Installation recovery.
- V-16 — Packaging destination safety.
- V-30 — Documentation and release interface consistency.
- V-31 — Localization and modal accessibility.

Read the relevant sections of:

- `docs/audits/001_findings_assessment.md` — Group E.
- `docs/audits/001_remediation_plan.md` — Task 011E.
- `docs/audits/001_independent_audit_report.md` — the six assigned findings only.
- Existing architectural and safety documentation only where directly relevant.

The findings assessment defines mandatory technical corrections and acceptance requirements.

## 3. Resource budget and execution discipline

The remaining weekly Gemini High quota is limited. Computational efficiency is an explicit project constraint.

- Do not scan or audit the entire repository.
- Inspect only relevant files and necessary dependencies.
- Reuse previously established repository knowledge.
- Group related findings to avoid repeated analysis.
- Do not perform speculative security investigations.
- Do not introduce optional improvements.
- Reuse existing helpers and regression infrastructure.
- Run targeted tests during implementation.
- Run one final applicable full regression cycle after all corrections, unless failures require another execution.
- Avoid repeatedly rebuilding unchanged components.
- Keep investigation notes and the completion report concise.
- Stop once the documented acceptance requirements are satisfied.

If a substantial blocker prevents completion, report the exact blocker and completed work instead of entering an open-ended investigation.

Resource constraints do not authorize bypassing mandatory safety requirements or weakening tests.

## 4. Owner-mandated constraints

Preserve the existing architecture, technology stack, visual identity, and supported functionality.

Do not disable or remove existing functionality without explicit owner approval.

Do not introduce a new installer framework, external service, hardware driver, or unnecessary dependency.

Preserve:

- Standard-user desktop execution.
- Native C++ elevation launcher.
- Isolated administrative worker.
- Existing privilege and IPC protections.
- Local SQLite persistence.
- Direct maintenance operations.
- Direct Recycle Bin emptying.
- Direct temporary-file cleanup.
- WinGet execution and recovery.
- Standard and Advanced Monitoring.
- English and Italian localization.

Correct demonstrated defects using the smallest coherent implementation.

## 5. Implementation group A — Packaging and build provenance

Related findings: V-01 (P1) and V-16 (P2).

Primary files:

- `scripts/package-alpha-release.ps1`
- `Vergil.slnx`
- `src/Vergil.Desktop/Vergil.Desktop.csproj`
- Existing native launcher build configuration.
- Existing frontend build configuration.

### V-01 — Release provenance

Required correction:

- Require a clean, identified Git revision for actual release packaging.
- Reject dirty or otherwise unverified build inputs.
- Build frontend, managed components, and native launcher from the same recorded revision.
- Prevent stale build outputs from entering the package.
- Do not accept a pre-existing launcher merely because its executable exists.
- Record the source commit, release version, relevant toolchain versions, and dependency versions.
- Generate a release manifest covering the expected distributed files and their SHA-256 hashes.
- Verify archive contents against the manifest, including unexpected or missing entries.
- Record the final archive SHA-256 separately from the archive itself.
- Preserve the existing release structure where practical.

Use the existing build tools and lockfiles. Do not introduce a new CI/CD platform or release-management system.

Acceptance coverage:

- Dirty build inputs rejected.
- Unverified build inputs rejected.
- Stale launcher rejected.
- Stale frontend and managed artifacts excluded.
- Components built from recorded inputs.
- Manifest verification detects missing, modified, and unexpected files.
- Candidate identification by commit, version, and SHA-256.

### V-16 — Packaging destination safety

Required correction:

- Validate release versions against a defined grammar compatible with `0.1.0-alpha`, or use an authoritative validated version source.
- Validate canonical output containment before creating or removing packaging artifacts.
- Reject unsafe or redirected filesystem ancestors.
- Reject reparse-point paths where they would invalidate containment.
- Restrict cleanup to verified VERGIL-generated artifacts.
- Preserve unrelated existing content.
- Do not perform broad recursive deletion based solely on a user-supplied version or output path.

Acceptance coverage:

- Malformed version.
- Unexpected output root.
- Redirected or reparse-point ancestor.
- Unrelated existing files preserved.
- Normal valid packaging destination.

Implement V-01 and V-16 together rather than repeatedly reviewing the same packaging script.

## 6. Implementation group B — Installation ownership and transactional recovery

Related findings: V-08 (P1) and V-09 (P1).

Primary files:

- `scripts/Install-Vergil.ps1`
- `scripts/Uninstall-Vergil.ps1`
- Existing deployment security helpers.
- Existing PowerShell regression harness.

### V-08 — Installed-content ownership

Required correction:

- Establish persistent installation identity and an inventory of VERGIL-owned installed content.
- Bind installation identity and inventory to the actual verified installation location.
- Protect installation metadata according to the existing trusted-owner and ACL policy established in 011A.
- Do not treat a protected directory as automatically owned by VERGIL.
- Verify installed-content ownership before replacement or removal.
- Preserve unexpected files or refuse the affected operation without deleting unrelated content.
- Do not silently adopt directories with missing, invalid, or unverifiable installation metadata.
- Define safe, documented handling for legacy installations.
- Verify Start Menu shortcut ownership and target before modifying or removing it.
- Do not overwrite or delete unrelated same-name shortcuts.
- Preserve existing user-data retention and explicit data-clearing semantics.

Choose a minimal persistent installation inventory compatible with the current PowerShell deployment architecture.

Acceptance coverage:

- Unrelated protected directory.
- Verified installation containing unexpected files.
- Missing installation inventory.
- Invalid installation inventory.
- Unrelated same-name shortcut.
- Valid fresh installation.
- Valid upgrade.
- Valid uninstall.
- Default preservation of user data.

### V-09 — Installation transaction and recovery

Required correction:

- Serialize installation, upgrade, recovery, and uninstallation through a shared deployment transaction lock.
- Maintain durable transaction-phase information sufficient to recover interrupted operations.
- Validate recorded transaction paths and ownership before acting on recovery state.
- Preserve a verified previous installation until the replacement is committed.
- Do not discard the only recoverable verified installation during an incomplete transaction.
- Ensure transaction-state transitions remain recoverable if the installer process terminates unexpectedly.
- Verify actual restoration before reporting rollback success.
- Distinguish successful committed installation from subsequent backup-cleanup failure.
- Preserve recoverable state when locked files or replacement failures prevent completion.
- Do not report success when the resulting installation state is indeterminate.
- Preserve the existing application privilege architecture and deployment ACL guarantees.

Use the existing directory staging and replacement design where practical.

A small durable transaction record and shared lock are acceptable. Do not build a general-purpose installer transaction framework.

Acceptance coverage:

- Interruption after each meaningful transaction phase.
- Concurrent install and uninstall.
- Locked files.
- Failed directory replacement.
- Failed rollback.
- Failed backup cleanup following successful commit.
- Recovery after process termination or restart.
- Verified restoration of the previous installation.
- Normal installation, upgrade, and removal.

Exercise recovery and failure paths through controlled disposable fixtures.

Do not install, upgrade, remove, or otherwise modify the actual user's VERGIL installation.

## 7. Implementation group C — Documentation and accessibility

Related findings: V-30 (P3) and V-31 (P3).

### V-30 — Documentation and release metadata

Primary files:

- `README.md`
- Existing installation and removal documentation.
- `src/vergil-ui/package.json`
- `src/vergil-ui/package-lock.json`
- Existing release version configuration.

Required correction:

- Align documented installation paths, parameters, process behavior, and uninstall instructions with the corrected implementation.
- Document actual user-data preservation and clearing behavior.
- Remove unsafe manual startup-registration removal instructions that do not verify ownership.
- Distinguish local-first architecture from absence of all network traffic.
- Accurately disclose network activity associated with supported Windows operations, including software updates.
- Align frontend and other relevant release version metadata.
- Clearly disclose unsigned release limitations.
- Avoid unsupported security, safety, and compatibility claims.
- Review distributed third-party dependencies and applicable redistribution notices.
- Include required license notices using the existing release documentation structure.
- Report unresolved redistribution requirements rather than assuming permission.

Do not rewrite unrelated documentation or expand marketing content.

Acceptance coverage:

- Documented paths and parameters match implementation.
- Network activity descriptions are accurate.
- Data preservation behavior is accurately documented.
- Version metadata is consistent.
- Required third-party notices are accounted for.
- Release instructions can be checked against the final package.

### V-31 — Localization and modal accessibility

Primary files:

- `src/vergil-ui/index.html`
- `src/vergil-ui/src/i18n/I18nContext.tsx`
- `src/vergil-ui/src/pages/SettingsPage.tsx`
- Directly affected confirmation-dialog components.

Required correction:

- Synchronize the document language with the selected application language.
- Support both English and Italian document-language metadata.
- Associate confirmation dialogs with their accessible titles and descriptions.
- Implement appropriate keyboard focus entry.
- Keep keyboard focus within active modal dialogs.
- Support keyboard-only confirmation and cancellation.
- Restore focus appropriately after dialog closure.
- Preserve explicit confirmation requirements for destructive operations.
- Do not trigger destructive actions merely through automatic initial focus.
- Preserve existing visual styling and interaction design.

Reuse existing components and frontend infrastructure. Do not introduce a new accessibility framework or redesign unrelated screens.

Acceptance coverage:

- English document language.
- Italian document language.
- Accessible dialog names and descriptions.
- Keyboard-only confirmation and cancellation.
- Focus entry, trapping, and restoration.
- Existing destructive-operation confirmation behavior preserved.

Actual packaged WebView verification remains a required controlled acceptance step in Task 013.

## 8. Regression and validation

Add focused, version-controlled regression coverage.

Extend the existing PowerShell harness instead of creating parallel test infrastructure.

Run:

1. Targeted packaging, installation-ownership, transaction, and recovery tests.
2. Applicable PowerShell regression suites under Windows PowerShell 5.1 and PowerShell 7 where available and supported.
3. Frontend typecheck, production build, and relevant behavioral tests.
4. Full managed xUnit suite once after implementation.
5. Native launcher build and applicable native regression tests where affected.

Validate clean build behavior without producing a final distribution artifact from the uncommitted remediation working tree.

Use disposable controlled fixtures to verify packaging validation and archive-integrity logic.

If an actual release archive requires the corrected implementation to be committed first, explicitly defer final archive generation and verification until owner-authorized consolidation and controlled release acceptance.

Do not bypass the clean-revision requirement to package uncommitted changes.

Record:

- Source baseline and uncommitted implementation status.
- Exact commands.
- Toolchain and environment.
- Passed, failed, skipped, not-executed, and unsupported results.
- Mocked versus actual integration evidence.
- Relevant limitations.

Do not present mocked installer operations as verified real-world Windows installation behavior.

Do not present source-string assertions as actual keyboard or rendered WebView accessibility tests.

Do not weaken existing regression tests.

## 9. Explicit exclusions

Do not reopen Tasks 011A, 011B, 011C, or 011D.

Do not modify unrelated application features.

Two previously recorded issues remain outside this task:

- Recycle Bin E_UNEXPECTED outcome-reporting imprecision: separate minor correction before Task 012.
- GPU persistent-identity collision concern: independent verification during Task 012D.

Do not resolve either issue opportunistically within 011E.

Do not start Task 012 or Task 013.

Do not commit, push, install, uninstall, publish, or distribute a release.

## 10. Completion report

Return one concise implementation report in chat containing:

- Baseline HEAD.
- Correction summary for each of the six findings.
- Exact changed files.
- Release provenance and manifest verification design.
- Installation ownership and legacy-installation policy.
- Transaction phases, locking, rollback, and recovery behavior.
- Documentation, version, license, and accessibility corrections.
- Regression tests added or updated.
- Exact build and test commands with results.
- Remaining limitations and deferred controlled integration tests.
- Unresolved blockers, if any.
- Confirmation that existing application functionality remains intact.
- Final working-tree status.

Do not save the implementation report in the repository.

## 11. Definition of done and mandatory stop

The implementation phase of Task 011E is complete when the six assigned findings have proportionate corrections and applicable reproducible regression evidence.

Installation and removal remain restricted to verified VERGIL-owned content.

Interrupted deployment has a defined recoverable state.

The packager rejects unverified inputs and unsafe destinations.

Documentation and release metadata accurately describe the implementation.

Localization and modal accessibility requirements are addressed.

No unrelated functionality is modified or disabled.

Final clean-revision package generation, independent verification, and controlled Windows acceptance remain explicitly pending where not yet authorized.

Stop after returning the implementation report.

Do not perform an additional comprehensive audit or optional improvement cycle.

Release status remains NO-GO.