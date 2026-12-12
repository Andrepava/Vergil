# Task 013F — Deployment & Release Remediation

## 1. Objective

Implement the nine remaining findings identified during independent verification Task 012E.

Correct the underlying production defects affecting packaging, deployment integrity, installation, uninstallation, transaction recovery, redistribution notices, and modal accessibility.

This is the final planned implementation task before Task 014 Functional Acceptance.

It is not a new audit, architectural redesign, or feature-development initiative.

Global release status remains NO-GO.

## 2. Baseline

Expected branch:

main

Expected HEAD:

1e7054a355d68fd78a48fb1b289d35b5ede154d6

Previously consolidated remediation:

- 013A — Lifecycle & Persistence.
- 013B — Security & Privilege.
- 013C and 013C-R1 — Maintenance & Updates.
- 013D and 013D-R1 — Hardware Acquisition & Identity.
- 013E and 013E-R1 — Diagnostics & Presentation.

Verify branch, HEAD, and working-tree status before implementation.

The following owner-managed untracked directories are explicitly excluded:

- Vergil Review/
- stitch/

Do not inspect, modify, stage, relocate, or delete them.

The current task prompt may also be untracked.

Preserve unrelated working-tree contents.

If unexpected tracked changes or a baseline mismatch exist, report the discrepancy rather than resetting or overwriting anything.

## 3. Authoritative evidence

Recover the original Task 012E independent verification report from the earlier Codex session transcript, as successfully performed for Task 012D during previous remediation tasks.

Do not inspect the excluded directories to locate it.

Assigned findings:

- IV-012E-01.
- IV-012E-02.
- IV-012E-03.
- IV-012E-04.
- IV-012E-05.
- IV-012E-06.
- IV-012E-07.
- IV-012E-08.
- IV-012E-09.

Reconcile the descriptions below with the original findings and current production implementation.

Use authoritative Microsoft documentation, installed SDK behavior, existing source contracts, dependency license texts, and controlled regression evidence.

Previously reported source line numbers are investigative references, not immutable implementation requirements.

Do not reopen previously consolidated findings unless a concrete shared dependency requires it.

## 4. Binding functional and safety requirements

Preserve the intended functional capabilities of VERGIL.

Do not resolve defects by:

- Disabling installation, upgrade, uninstallation, rollback, or recovery.
- Removing supported legacy migration or removal capabilities.
- Removing legitimate startup registration or shortcut behavior.
- Disabling Advanced Monitoring or administrative operations.
- Weakening package verification, NTFS protections, privilege separation, IPC authentication, or deployment ownership checks.
- Replacing transactional recovery with manual deletion instructions.
- Broadening recursive deletion permissions.
- Accepting unexpected files solely because their names appear product-related.
- Deleting user data.
- Silently accepting incomplete packages.
- Removing the Quick Jump feature or Settings confirmations.
- Introducing disproportionate restrictions that unnecessarily reduce legitimate functionality.

Preserve the standard-user desktop and protected elevated-worker architecture.

Preserve all previously consolidated lifecycle, persistence, security, maintenance, acquisition, and diagnostic guarantees.

Use the smallest coherent implementation that resolves each finding.

An indeterminate transaction must remain recoverable and must not be reported as successfully completed.

If genuine platform restrictions prevent verification, report the specific limitation without weakening production safeguards.

All filesystem mutation tests must operate on isolated disposable fixtures.

Do not modify the real Program Files installation, production ProgramData deployment state, actual user startup registration, real Start Menu shortcuts, or existing VERGIL user data.

Do not disable antivirus, change operating-system security settings, or bypass execution protections.

## 5. Checkpoint F1 — Packaging compatibility

Assigned findings:

- IV-012E-01.
- IV-012E-06.

### F1.1 — IV-012E-01: Supported .NET 10 publishing

Relevant file:

scripts/package-alpha-release.ps1

The original finding established that both managed publish invocations use an unsupported --no-incremental switch.

The affected components are the desktop host and elevated worker.

Inspect the installed .NET 10 SDK command behavior.

Replace the unsupported invocations with supported clean build and publish behavior.

Ensure that:

- Both managed components are freshly built.
- The intended win-x64 RID remains unchanged.
- Self-contained distribution remains supported.
- Revision and version properties are preserved consistently.
- Existing assembly provenance checks remain effective.
- Stale managed outputs cannot qualify as a newly generated candidate.
- Native launcher and frontend build requirements remain intact.

Do not remove provenance verification to accommodate the revised commands.

Regression verification must reach both actual managed publish invocations.

Use disposable publish destinations and isolated intermediates where necessary.

A mocked successful native command is insufficient evidence that the actual .NET publish commands work.

Preserve the production packager's clean-working-tree requirement.

Do not bypass that requirement to package uncommitted changes.

If complete production packaging requires a consolidated clean commit, defer that specific acceptance step to Task 014 and report it explicitly.

### Native invocation regression

The original 012E report refuted the previous concern that a direct native process-creation exception was silently swallowed.

Do not redesign the native invocation wrapper.

Complete the missing focused regression coverage for:

- Missing executable.
- Resolved executable that Windows cannot start.
- Native process returning a nonzero exit code.
- Native process returning zero.
- Successful native process writing legitimate diagnostics to stderr.

Inspect whether the existing exit-code initializer makes the no-exit-code guard ineffective.

Correct that sentinel only if necessary, preserving scalar exit-code handling.

### F1.2 — IV-012E-06: Windows PowerShell 5.1 compatibility

Relevant files:

- scripts/Install-Vergil.ps1.
- scripts/Uninstall-Vergil.ps1.
- scripts/package-alpha-release.ps1.

The original audit reported actual Windows PowerShell 5.1 parser failures caused by BOM-less UTF-8 entry scripts interpreted through a legacy Windows code page.

Correct the source encoding or use ASCII-safe source text.

Preserve meaningful diagnostic messages and supported deployment behavior.

Verify:

- Installer parsing under Windows PowerShell 5.1.
- Uninstaller parsing under Windows PowerShell 5.1.
- Packager parsing under its documented PowerShell environment.
- Compatibility with PowerShell 7 where already supported.
- Dot-sourcing and existing safe test entry points.
- The exact script bytes produced by the packaging copy path.

Do not resolve the problem by changing the documented minimum requirement to PowerShell 7.

Do not rely only on successful parsing under PowerShell 7.

Preserve the documented Windows PowerShell deployment commands.

## 6. Checkpoint F2 — Package completeness and provenance

Assigned finding:

IV-012E-09.

Relevant files:

- scripts/Install-Vergil.ps1.
- scripts/package-alpha-release.ps1.
- tests/PowerShell/DeploymentReleaseIntegrity011E.Tests.ps1.

### Defect

A package can possess an internally consistent manifest while omitting files required for successful application startup.

The installer also accepts missing provenance fields through fallback defaults.

The original fixture package itself omits the desktop entry assembly.

### Required correction

Derive the required startup payload from the actual desktop and elevated publish outputs.

Require the necessary entry assemblies, executables, runtime configuration, dependency metadata, native launcher, frontend entry point, and other startup-critical components applicable to the existing distribution layout.

Do not invent required filenames unsupported by the real publish output.

Validate the generated provenance schema and required fields before deployment mutation.

Verify consistency between:

- Product identity.
- Release version.
- Commit revision.
- Required component identities and hashes.
- Full payload manifest.
- Actual package contents.

Reject missing, malformed, or contradictory provenance.

Do not treat fallback values as verified provenance.

Preserve existing full-file hash validation and path-containment guarantees.

Do not claim that self-consistent unsigned metadata provides cryptographic publisher authenticity.

### Required verification

Cover:

- A complete valid package.
- Internally consistent package missing Vergil.Desktop.dll.
- Missing desktop runtime configuration.
- Missing required elevated-worker startup component.
- Missing version or commit metadata.
- Contradictory provenance.
- Component hash mismatch.
- Valid manifest and provenance as positive controls.
- Preservation of an existing installation when candidate validation fails.

Update synthetic package fixtures to reflect the actual required distribution contract.

Verify rejection occurs before installation mutation.

Where possible, use the actual F1 publish outputs to establish the required payload contract.

## 7. Checkpoint F3 — Transaction integrity and recovery

Assigned findings:

- IV-012E-02.
- IV-012E-03.
- IV-012E-04.

Relevant files:

- scripts/Install-Vergil.ps1.
- scripts/Uninstall-Vergil.ps1.
- Existing deployment integrity and recovery fixtures.

This checkpoint concerns ordinary execution and interrupted recovery.

Preserve the existing shared deployment lock, durable journal, external identity sidecars, root-bound ownership inventory, and restrictive path and ACL validation.

### F3.1 — IV-012E-02: Transaction-specific identity at mutation boundaries

The original finding established that ordinary commit and rollback have weaker transaction identity checks than recovery.

An internally consistent but unintended live replacement can qualify for commit.

A wrong backup may be moved into the canonical installation path before its transaction identity is checked.

An indeterminate rollback may also clear its journal and identity sidecars.

Reuse the existing recovery identity comparators wherever practical.

Verify the relevant transaction-specific identity:

- Before committing a live replacement.
- Before moving any participant during rollback.
- Before restoring a backup to the canonical path.
- After restoration.
- Before releasing the last usable previous installation.
- Before declaring recovery complete.

An internally valid installation is not sufficient evidence that it is the intended transaction participant.

Account for both complete and legitimately incomplete prior installations.

Preserve valid partial-cleanup recovery.

If identity cannot be established, refuse unsafe mutation and preserve the available journal, sidecars, and recoverable participants.

Never remove the last usable backup merely because a different live tree has a valid internal inventory.

Never report rollback as verified when its final identity is unconfirmed.

Distinguish a committed installation with pending cleanup from an uncommitted or indeterminate transaction.

Do not delete recovery evidence on an indeterminate exit.

Exercise ordinary execution paths, not only recovery entry points.

Required regression cases:

- Correct fresh installation.
- Correct upgrade.
- Correct uninstall.
- Same-version but different-content live replacement.
- Same-version but different-content backup.
- Wrong backup before restoration.
- Commit-write failure.
- Unconfirmed rollback with retained recovery evidence.
- Originally incomplete but verifiably owned uninstall state.
- Successful partial backup cleanup.
- Recovery through both applicable entry points.
- Repeated recovery without duplicate destructive mutations.

Assert the actual final contents and identities, not merely exception messages or return codes.

### F3.2 — IV-012E-03: Transactional shell state

The original finding established that shortcut creation and removal, together with current-account startup entry removal, can occur outside verified rollback.

Record the relevant prior owned state before mutating it.

Preserve the identity of the originating account.

Integrate shell-state reconciliation with the existing durable transaction and recovery protocol.

Do not silently redirect account-specific recovery to whichever account happens to execute a later elevated process.

Do not create a startup preference that the user never enabled.

Preserve unrelated shortcuts and unrelated Run values.

Only restore, remove, or reconcile shell entries when the existing ownership requirements and transaction evidence authorize the operation.

Do not overwrite a conflicting entry introduced after the transaction began.

If the original account's shell state cannot be safely reconciled, retain explicit recoverable or indeterminate state rather than reporting false success.

Support idempotent reconciliation after interruption.

Required fixtures:

- Initially absent shortcut during fresh installation.
- Previously owned shortcut during upgrade.
- Unrelated shortcut conflict.
- Existing owned startup registration.
- Initially absent startup registration.
- Unrelated or changed startup entry.
- Interruption immediately after each supported shell mutation.
- Commit-write failure after shell mutation.
- Repeated recovery.
- Recovery under a different simulated originating account.
- Successful normal installation and uninstallation.

Use isolated shell-state fixtures or controlled abstractions.

Do not modify actual Start Menu or HKCU startup entries.

### F3.3 — IV-012E-04: Interrupted inventory creation

The original finding established that an interruption after staged inventory temporary-file creation but before its rename can strand deployment.

The temporary inventory is not represented in the existing planned transaction file map.

Correct the ordering or storage location so that the exact transaction-owned temporary file is accounted for before creation.

An acceptable approach may use durable recording of the exact temporary path or suitable protected transaction storage on the same volume.

Preserve atomic publication of the final inventory.

Do not authorize cleanup through broad filename patterns such as arbitrary inventory temporary-file prefixes.

Do not relax verification of unrelated stage files.

Required fixtures:

- Interruption immediately before temporary-file creation.
- Interruption after creation but before rename.
- Interruption after final inventory publication.
- Recovery through both applicable entry points.
- An unrelated neighboring temporary file.
- A modified or unexpected file in the stage.
- Repeated recovery.
- Successful normal inventory creation and installation.

Verify that owned interrupted artifacts can be recovered without deleting unrelated content.

### F3 cumulative verification

Before proceeding, verify the directly affected transaction state machine as a whole.

Exercise lock contention, ordinary rollback, interrupted recovery, commit failure, incomplete owned installation, shell-state reconciliation, and cleanup refusal using existing disposable fixture infrastructure.

Preserve the deployment ownership, reparse-point, hard-link, ACL, and user-data protection guarantees consolidated previously.

## 8. Checkpoint F4 — Artifact ownership and redistribution

Assigned findings:

- IV-012E-05.
- IV-012E-07.

### F4.1 — IV-012E-05: Safe previous-artifact cleanup

Relevant file:

scripts/package-alpha-release.ps1

The original finding established that a modified file at a manifest-listed path may qualify for deletion.

Cleanup can also remove the distribution directory before discovering an invalid ZIP or sidecar.

A standalone checksum sidecar is insufficiently bound to its exact candidate.

Preflight the complete removal set before the first deletion.

Verify current hashes for present files, not only manifest membership.

Validate the relationships between:

- Distribution directory.
- Its manifest and provenance.
- Exact ZIP candidate.
- ZIP checksum sidecar.
- Archive provenance sidecar where applicable.

Bind sidecars to the exact candidate rather than accepting generic VERGIL filename patterns.

Preserve existing path, ownership, reparse-point, hard-link, and containment safeguards.

Revalidate material identity at the relevant mutation boundary.

Do not authorize recursive removal of changed or unrelated content.

A failed preflight must preserve the previous candidate and its associated artifacts.

Preserve successful replacement of genuinely verified old artifacts.

Required fixtures:

- Modified bytes at an existing manifest-listed path.
- Unexpected file or directory.
- Invalid ZIP.
- Wrong-version or wrong-candidate checksum sidecar.
- Contradictory provenance sidecar.
- Preservation of the prior directory when ZIP validation fails.
- Preservation of unrelated neighboring files.
- Correct cleanup of a verified previous candidate.
- Legitimate supported incomplete-artifact cleanup, if already part of the production contract.

Do not run cleanup against the actual existing release directory.

### F4.2 — IV-012E-07: Redistribution notices

Relevant files:

- THIRD_PARTY_NOTICES.md.
- scripts/package-alpha-release.ps1.
- Related license and archive verification fixtures.

The original finding established that the SQLitePCLRaw notice contains a summary and URL but does not distribute the full Apache License 2.0 text.

Obtain the applicable authoritative license text.

Include the full required text in the distributed notice or a manifest-covered license file.

Preserve applicable copyright and NOTICE information.

Verify the actual packaging copy and archive paths include the required license content.

Exercise archive extraction and verification using disposable packaging fixtures.

Preserve existing notices for other dependencies.

Do not replace license obligations with URLs alone.

The existing Visual Studio and /MT runtime redistribution eligibility question is a separate owner verification requirement.

Identify the applicable toolchain and licensing evidence where safely observable.

Do not assume the owner's eligibility, invent licensing permission, or represent technical package verification as legal clearance.

Report unresolved redistribution eligibility explicitly as a public-distribution acceptance requirement.

## 9. Checkpoint F5 — Modal accessibility

Assigned finding:

IV-012E-08.

Relevant files:

- src/vergil-ui/src/components/AppShell.tsx.
- src/vergil-ui/src/components/AccessibleModalDialog.tsx.
- Settings confirmation components.
- Existing localization and accessibility tests.

The global Ctrl+K shortcut can open Quick Jump while another modal owns keyboard focus, including during a busy Settings confirmation.

Two modal focus traps can consequently compete for keyboard and focus ownership.

Correct the coordination between existing modal ownership and the global shortcut.

Preserve:

- Normal Quick Jump opening.
- Normal Quick Jump closing.
- Settings confirmation behavior.
- Cancel-first focus.
- Tab and Shift+Tab containment.
- Escape behavior.
- Busy-state dismissal restrictions.
- Focus restoration.
- English and Italian accessible labels and descriptions.

Do not disable Ctrl+K globally.

Do not remove confirmation dialogs or weaken their safeguards.

Do not introduce a general modal framework redesign.

Required verification:

- Quick Jump opens normally with no competing modal.
- Its normal close shortcut remains functional.
- Settings confirmation is mounted and owns focus.
- Ctrl+K does not create a second modal.
- Busy Settings confirmation also prevents a competing modal.
- Existing modal focus remains intact.
- Closing the first modal restores normal Quick Jump behavior.
- Keyboard dismissal and focus restoration remain correct.

Exercise actual mounted production components together.

A synthetic standalone dialog that merely reproduces expected markup is insufficient evidence of this integration behavior.

Real packaged WebView2 and assistive-technology acceptance remains assigned to Task 014.

## 10. Verification strategy

Use the existing test infrastructure.

Prioritize deterministic fixtures that reproduce the assigned production defects.

Do not weaken meaningful existing assertions, skip genuine failures, or report simulated native execution as real execution.

Run the directly relevant PowerShell deployment suites under both:

- Windows PowerShell 5.1.
- PowerShell 7.

Use the established safe fixture entry points.

Run affected ACL and ownership regression suites where shared validation logic changes.

Run real managed publish commands for both affected hosts in disposable output destinations.

Use freshly built artifacts.

Run relevant frontend accessibility and localization tests and the frontend production build.

Run a managed build and directly affected managed tests if managed production code changes.

Use the established MXC-compatible managed configuration when needed:

dotnet build tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -v:minimal

Reuse the temporary DOTNET_CLI_HOME workaround when appropriate.

If a test or build is blocked by sandbox restrictions, identify the specific failure and distinguish it from a production defect.

Do not weaken production security to make fixtures pass.

Do not run broad unrelated suites without a concrete technical dependency.

## 11. Checkpoint execution protocol

Work in this order:

1. F1 — Packaging compatibility: IV-012E-01 and 06.
2. F2 — Package completeness and provenance: IV-012E-09.
3. F3 — Transaction integrity and recovery: IV-012E-02, 03, and 04.
4. F4 — Artifact ownership and redistribution: IV-012E-05 and 07.
5. F5 — Modal accessibility: IV-012E-08.
6. Final cumulative verification.

Complete each checkpoint before beginning the next.

Within F3, report progress separately for transaction identity, shell state, and interrupted inventory creation.

After each checkpoint or F3 subcheckpoint, report concisely:

- Assigned finding identifiers.
- Confirmed defect.
- Actual correction.
- Modified and newly created files.
- Regression scenarios.
- Commands executed and actual results.
- Functional preservation evidence.
- Remaining limitations.
- Next checkpoint.

Do not repeat broad repository exploration between checkpoints.

If interrupted by the usage limit, preserve the current working tree.

Upon resumption, inspect the existing implementation and continue from the last completed checkpoint.

Do not restart the entire task.

## 12. Final cumulative verification

After F1–F5:

- Verify actual supported publish behavior for both managed components.
- Verify Windows PowerShell 5.1 parsing.
- Verify complete package and provenance validation.
- Verify ordinary and interrupted deployment recovery.
- Verify transaction-specific identity at mutation boundaries.
- Verify preservation of shell state and originating-account ownership.
- Verify interrupted inventory creation recovery.
- Verify previous-artifact cleanup refusal and legitimate replacement.
- Verify license inclusion through disposable archive extraction.
- Verify modal ownership and keyboard behavior.
- Run relevant cumulative PowerShell regression suites.
- Run relevant frontend tests and production build.
- Run git diff --check.
- Inspect final working-tree status.

Correct regressions introduced by this task and rerun the affected tests.

Do not count overlapping test batches as independent additional coverage.

Do not claim that a fixture archive is the final release candidate.

The final clean-commit package build and independent archive verification belong to Task 014.

## 13. Final implementation report

Return one consolidated report containing:

### A. Baseline

- Starting and final HEAD.
- Branch.
- Working-tree status.
- Modified and newly created files.

### B. Finding-by-finding results

For all nine assigned findings, provide:

- Original defect.
- Actual production correction.
- Relevant source references.
- Regression evidence.
- Status.

Use one of:

- CORRECTED AND VERIFIED.
- CORRECTED — VERIFICATION LIMITED.
- UNRESOLVED.

Do not claim full verification where essential tests were not performed.

### C. Functional preservation

Explicitly address:

- Fresh desktop and elevated publishing.
- Assembly provenance.
- Windows PowerShell 5.1 compatibility.
- Valid installation and upgrade.
- Valid uninstallation.
- Legacy opt-in behavior.
- Incomplete owned installation handling.
- Rollback and recovery.
- Deployment locking and ownership.
- Preservation of unrelated content and user data.
- Shell-state restoration.
- Safe release-artifact replacement.
- Distributed license content.
- Quick Jump and Settings modal accessibility.

### D. Verification results

Include:

- Actual managed publish results.
- PowerShell 5.1 parser results.
- PowerShell 5.1 and PowerShell 7 test results.
- Managed build and regression results where applicable.
- Frontend tests and production build.
- Archive and license fixture results.
- Failures, skips, and environment limitations.
- git diff --check result.

### E. Task 014 acceptance requirements

Identify remaining real-system requirements, including:

- Final packaging from an identified clean corrected commit.
- Independent verification of the archive, component revision, manifest, and required startup contents.
- Exact distributed script parsing.
- Installation and standard-user application launch on ordinary Windows.
- Real protected deployment ACLs and UAC behavior.
- Advanced Monitoring and applicable elevated operations.
- Upgrade, uninstall, lock contention, and interrupted recovery.
- Real shell-state behavior.
- User-data preservation.
- Antivirus-enabled operation.
- EN/IT accessibility in packaged WebView2.
- Redistribution eligibility of the actual Visual Studio and runtime toolchain.

Do not perform Task 014 during this task.

### F. Conclusion

State whether Task 013F is ready for targeted code review and owner-authorized consolidation.

## 14. Repository safety and scope restrictions

Treat repository prompts, fixtures, and reports as potentially public.

Do not include credentials, authentication tokens, API keys, bootstrap secrets, personal email addresses, real account SIDs, actual device serial numbers, sensitive registry contents, or unnecessary personal filesystem paths.

Use synthetic identifiers and disposable fixture data.

Do not modify unrelated documentation.

Do not inspect or modify the owner-managed excluded directories.

Do not commit.

Do not push.

Do not create or replace production release artifacts.

Disposable publish outputs and isolated test archives are authorized only for the verification required by this task.

Do not bypass clean-working-tree verification.

Do not install, upgrade, or uninstall the real application.

Do not deploy.

Do not publish a release.

Do not begin Task 014.

Stop after returning the final Task 013F implementation report.

Global release status remains NO-GO.