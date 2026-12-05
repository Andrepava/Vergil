# Task 013B — Security & Privilege Remediation

## 1. Baseline and authorization

Project: VERGIL 0.1.0-alpha.

Branch: main.

Expected starting HEAD:

aa87c2d0eb8484aa4367119109976c1ac809201d

Task 013A has been implemented, reviewed, and consolidated.

Independent verification tasks 012A–012F are complete.

Verify the starting revision and working-tree status. Existing untracked Codex prompt documents are permitted and must be preserved.

You are authorized to modify production code and regression tests within the assigned scope.

Do not commit, push, package, install, or deploy.

Global release status remains NO-GO.

## 2. Objective

Directly implement corrections for all seven assigned IV-012A findings.

This is an implementation task, not another audit.

Preserve the operational capabilities of the existing standard-user desktop, elevated launcher, privileged worker, authenticated IPC, Advanced Monitoring, and scoped Windows servicing operations.

Use the supplied findings as the implementation basis. Inspect only the necessary production paths, contracts, consumers, and regression tests.

## 3. Binding functional and security requirements

Security and functional correctness are equally mandatory.

Do not resolve defects by:

- Disabling privileged operations.
- Removing Advanced Monitoring.
- Removing authenticated IPC capabilities.
- Replacing direct operations with external shortcuts.
- Rejecting otherwise supported Windows accounts or legitimate filesystem paths unnecessarily.
- Restricting supported installations merely to avoid correcting validation defects.
- Disabling Windows servicing.
- Weakening ACLs, authentication, operation authorization, deployment trust, or native confirmation.
- Suppressing errors or returning misleading success states.
- Introducing disproportionate operational restrictions.

Every correction must preserve the intended functionality.

Use the smallest coherent implementation.

When native Windows behavior, structures, constants, or API semantics are involved, verify them against authoritative Microsoft documentation or installed SDK definitions.

Do not derive regression expectations solely from the existing implementation.

If a genuine technical limitation prevents the current approach from working, identify a viable functional alternative and report the conflict explicitly.

Do not independently authorize feature removal.

## 4. Implementation block B1 — Deployment trust consistency

### IV-012A-01 — Inconsistent hard-link validation

Severity: P2.

The installer rejects multiply linked elevated dependencies, while the managed runtime validator and native launcher accept them.

Relevant original baseline locations:

- scripts/Install-Vergil.ps1:490
- LauncherSecurity.cpp:306,479
- TrustedDeploymentValidator.cs:246

Required correction:

Align the relevant trust-validation rules across the installer, managed runtime, and native launcher.

Validate the actual opened filesystem object where appropriate.

Preserve existing ownership, ACL, canonical-path, and reparse-point protections.

Do not weaken installer trust requirements to make the validators agree.

Do not reject ordinary verified installations.

Required regression coverage:

- Ordinary trusted single-link dependency.
- Multiply linked dependency.
- Existing unsafe ownership or ACL cases.
- Consistent decisions across all three validation paths.

Do not reopen the separate deployment transaction and packaging findings assigned to 013F.

Provide checkpoint B1 before continuing.

## 5. Implementation block B2 — Bootstrap identity, cleanup, and legitimate paths

### IV-012A-02 — Bootstrap creation identity is not preserved across handoff

Severity: P2.

The desktop creates the bootstrap token and establishes its filesystem identity, but the original identity is not conveyed to the launcher for comparison against the subsequently opened object.

Relevant original baseline locations:

- BootstrapTokenStore.cs:171
- ElevatedHelperClient.cs:714
- Launcher/main.cpp:132
- LauncherSecurity.cpp:1130
- Associated launcher regression fixture near line 357.

Required correction:

Carry the creation-time filesystem identity through the desktop-to-launcher handoff.

Compare the expected identity against the object actually opened by the launcher before accepting the bootstrap token.

Preserve the existing restrictive ACL, handle-bound reading, authenticated handshake, operation scope, and cleanup protections.

Do not replace the authentication mechanism or introduce a new privileged service.

Required regression coverage:

- Original token with matching identity.
- Replacement object at the same path.
- Incorrect expected identity.
- Existing malformed token and authentication failures.
- Successful legitimate bootstrap and session establishment.

### IV-012A-03 — Failed bootstrap creation can leave a protected token artifact

Severity: P2.

After CREATE_NEW succeeds, a metadata, write, or flush failure can leave the created token file behind.

Relevant original baseline locations:

- BootstrapTokenStore.cs:131,166,173
- ElevatedHelperClient.cs:695

Required correction:

Maintain ownership of the newly created token until successful creation is committed.

On creation failure, perform safe cleanup of the exact owned object using the appropriate existing handle-based protections.

Preserve the original failure outcome.

Do not delete an unrelated replacement object.

Do not weaken token directory or file ACLs.

Required regression coverage:

- Successful token creation.
- Metadata failure after creation.
- Write failure.
- Flush failure.
- Cleanup failure reported truthfully.
- Protection against deleting unrelated content.

### IV-012A-05 — Legitimate user profile paths can be rejected

Severity: P2.

The bootstrap path validators can reject legal Windows paths containing apostrophes, ampersands, or harmless double-dot substrings within a path component.

Relevant original baseline locations:

- BootstrapTokenStore.cs:92
- LauncherSecurity.cpp:139,225,940

Required correction:

Validate actual Windows path semantics, canonical containment, and component boundaries.

Distinguish legitimate filename characters and harmless substrings from actual traversal or unsafe path forms.

Maintain correct process argument handling and quoting.

Preserve existing restrictions against unsafe locations, reparse points, alternate streams, and other prohibited path forms.

Do not introduce shell-based command execution.

Required regression coverage:

- Ordinary profile path.
- Apostrophe in a legitimate component.
- Ampersand in a legitimate component.
- Harmless double-dot substring within a component.
- Actual traversal component.
- Out-of-scope canonical path.
- Existing unsafe path and argument cases.

Provide checkpoint B2 before continuing.

## 6. Implementation block B3 — Supported Windows identities

### IV-012A-04 — Valid Entra ID user SID rejected

Severity: P1.

The launcher relies on an S-1-5 prefix assumption that excludes valid S-1-12-1 user identities.

Relevant original baseline locations:

- LauncherSecurity.cpp:202,888,1234
- ElevatedHelperClient.cs:688

Required correction:

Use supported Windows SID parsing and validation semantics rather than an incomplete textual prefix assumption.

Preserve comparison against the authenticated live caller identity.

Do not accept arbitrary well-formed SIDs as proof of authorization.

Preserve operation-specific authorization and token ownership requirements.

Support legitimate local, domain, and Entra ID user identities.

Required regression coverage:

- Valid local account SID.
- Valid domain account SID.
- Valid Entra ID account SID.
- Malformed SID.
- Well-formed SID that does not match the authenticated caller.
- Existing unauthorized caller cases.

If an actual Entra ID Windows account is unavailable, distinguish deterministic parser and identity tests from real account acceptance.

Provide checkpoint B3 before continuing.

## 7. Implementation block B4 — Process lifecycle and servicing admission

### IV-012A-06 — Failed worker job assignment has unverified cleanup

Severity: P2.

When assignment of a suspended worker to its job object fails, termination and wait results can be ignored.

Relevant original baseline locations:

- LauncherSecurity.cpp:1415
- LauncherTests.cpp:471

Required correction:

Preserve the suspended-start and job-assignment security model.

Never resume a worker after failed required job assignment.

Verify and accurately represent termination and wait outcomes.

Perform safe resource cleanup and expose uncertainty if termination cannot be established.

Do not report verified cleanup when the process state remains unknown.

Preserve successful worker startup and normal session shutdown.

Required regression coverage:

- Successful job assignment and worker startup.
- Assignment failure followed by confirmed termination.
- Termination failure.
- Wait failure or unconfirmed process termination.
- No worker resume following failed assignment.
- Accurate failure reporting.

### IV-012A-07 — Unavailable servicing-conflict evidence interpreted as absence

Severity: P2.

A servicing process enumeration exception can be interpreted as no conflict, permitting overlapping SFC or DISM operations.

Relevant original baseline locations:

- ElevatedDiagnosticRunner.cs:140,210,983
- MaintenanceTests.cs:265

Required correction:

Distinguish verified absence of conflicting servicing processes from confirmed conflicts and unavailable enumeration evidence.

Do not dispatch a new servicing operation when required conflict evidence is unavailable.

Return an accurate, actionable outcome.

Preserve normal SFC and DISM execution when valid evidence establishes admission eligibility.

Do not disable direct servicing or impose unrelated permanent restrictions.

Required regression coverage:

- Verified absence of conflict followed by normal dispatch.
- Confirmed active conflicting servicing process.
- Enumeration failure with zero new child-process starts.
- Successful retry after valid evidence returns.
- Existing detached servicing behavior.

### Preserve Task 013A

These changes must remain compatible with the consolidated lifecycle implementation:

- Closure of operation admission during explicit exit.
- Completion of accepted in-process destructive operations.
- Exit after an established durable servicing handoff.
- Truthful reconciliation and persistence outcomes.
- Correct resource disposal ordering.

Do not reintroduce the previous premature shutdown behavior.

Verify that normal session disposal after durable handoff is consistent with the intended detached servicing process lifetime.

Do not perform actual SFC or DISM servicing during this task.

Provide checkpoint B4 before final verification.

## 8. Original security guarantees

Preserve the original requirements associated with:

- V-02: Standard-user desktop and elevation handling.
- V-03: Trusted deployment validation.
- V-04: Secure bootstrap token lifecycle.
- V-05: Protected servicing output.
- V-06: Defender command provenance.
- V-13: Bidirectional IPC authentication.
- V-14: Bounded IPC framing and cancellation.
- V-15: Privileged process lifecycle.

The previously withheld elevated Defender fallback will be addressed explicitly in Task 013C.

Do not expand this task into Defender implementation or another general security audit.

Do not remove or further restrict existing Defender capabilities.

## 9. Verification and resource discipline

Implement focused regression tests against production behavior.

Use authoritative expected values for Windows API behavior.

Where practical and inexpensive, demonstrate the original defect and the corrected behavior.

Do not repeatedly compile separate copies of the baseline unless necessary to distinguish a suspected regression.

Do not weaken existing assertions.

Do not replace meaningful production behavior tests with source-string checks.

Batch related test cases and avoid unnecessary repeated full-suite execution.

### Known managed build configuration

Task 013A successfully used the following command under MXC after the standard build failed with MSB4184 due to registry access restrictions:

dotnet build tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -v:minimal

Focused managed tests used:

dotnet test tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -p:SkipFrontendBuild=true --verbosity minimal --filter $filter

Reuse this configuration where applicable.

For changed native launcher code, build and execute the relevant native regression tests where the environment permits.

Do not use stale native or managed binaries as verification evidence.

### Known baseline test limitations

Task 013A reproduced these four broader-suite failures on freshly built baseline code:

- R011C04_EligibilityChange
- R011C01_ExceptionAfterProcessCreation
- Recovery02_RejectedWhileOriginal
- Recovery03_RejectedWhileTracked

These remain open verification limitations, not automatically accepted defects or confirmed sandbox-only failures.

Do not spend resources re-investigating these unrelated failures during 013B.

### Environment limitations

MXC may prevent production ACL, live IPC, process, or elevation fixtures from completing.

If blocked:

- Record the exact command and failure.
- Distinguish environmental limitations from implementation failures.
- Preserve the required security controls.
- Do not weaken production ACLs to make a test pass.
- Do not conduct extensive sandbox troubleshooting.
- Identify the minimum remaining controlled Windows acceptance test.

No real UAC-dependent maintenance, installation, or destructive operation may be executed.

Use disposable controlled fixtures.

## 10. Mandatory checkpoints and interruption recovery

After each implementation block B1–B4, immediately provide a concise visible checkpoint containing:

- Finding IDs addressed.
- Production files modified.
- Actual implementation completed.
- Tests added or updated.
- Verification commands and results.
- Outstanding work.
- Any remaining functional or security limitation.

Keep the working tree recoverable.

Do not leave knowingly incomplete changes without identifying them.

If the usage limit interrupts the session, resume from the existing working tree and completed checkpoints.

Do not restart the entire task.

Do not repeat completed implementation or verification.

## 11. Final report

Return one concise implementation report.

### A. Baseline and working tree

Starting revision, final revision, and all modified files.

### B. Finding-by-finding results

For each of the seven assigned findings:

- Finding ID.
- Actual correction.
- Relevant source locations.
- Regression coverage.
- Verification evidence.
- Status: CORRECTED AND VERIFIED, CORRECTED BUT NOT RUNTIME VERIFIED, PARTIALLY CORRECTED, or UNRESOLVED.

### C. Functional preservation

Explicitly assess preservation of:

- Standard-user desktop operation.
- Elevated helper startup.
- Advanced Monitoring.
- Authenticated IPC.
- Supported Windows user identities.
- Legitimate profile paths.
- Direct servicing execution.
- Durable detached servicing and normal desktop exit.

Distinguish source-level preservation, deterministic regression evidence, and genuine end-to-end Windows verification.

### D. Test evidence

Actual commands executed, results, and environmental blockers.

Distinguish newly executed tests from previously reported results.

### E. Remaining dependencies

Report only dependencies relevant to subsequent remediation and controlled acceptance.

### F. Conclusion

State whether all seven findings have been corrected and whether the changes are ready for targeted review and owner-authorized consolidation.

Do not claim overall release readiness.

## 12. Restrictions

No functional degradation.

No security weakening.

No unrelated architectural redesign.

No comprehensive audit.

No automatic commit or push.

No package generation, installation, or deployment.

No modification of unrelated project files.

Do not begin Task 013C.

Stop after completing the implementation and returning the report.

Global release status remains NO-GO.