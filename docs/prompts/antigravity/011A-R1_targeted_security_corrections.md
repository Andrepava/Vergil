# TASK 011A-R1 — Targeted Security Corrections

## 1. Context and baseline

Task 011A has been implemented but has not passed the secondary source-level review.

The current working tree contains the uncommitted Task 011A implementation.

Expected HEAD: b7de82f

Preserve all existing Task 011A changes and documentation.

Do not reset, restore, discard, or overwrite unrelated working-tree changes.

Current release decision: NO-GO.

## 2. Authorized scope

Correct only the following secondary review findings:

- R-011A-01 — Non-atomic servicing directory protection.
- R-011A-02 — Optional privileged mutation authorization.
- R-011A-03 — Indeterminate privileged operation startup.
- R-011A-04 — Incomplete ACL policy equivalence.

Additionally, complete the full-client shutdown regression coverage associated with V-14.

Preserve the existing Task 011A architecture and successful security controls.

Do not restart the entire implementation or perform unrelated refactoring.

## 3. R-011A-01 — Non-atomic servicing directory protection

**Priority: P1 — Blocking**

Affected original finding: V-05.

Primary file:

`src/Vergil.Elevated/ServicingOutputDirectoryProtector.cs`

### Review finding

The current implementation performs directory creation, pathname-based ACL application, and final handle verification as separate operations.

Existing directories initially undergo verification with `requireFullPolicy: false`.

This leaves an insufficiently protected interval between filesystem object creation or inspection and security configuration.

Final verification does not retroactively guarantee the safety of earlier pathname-based modifications.

### Required correction

- Create new protected directories with restrictive security descriptors supplied at creation time.
- Reject existing directories that do not satisfy the required ownership and ACL policy.
- Do not silently repair or take ownership of untrusted pre-existing objects.
- Bind security-sensitive inspection and modification to verified filesystem objects.
- Maintain object identity throughout the relevant directory validation and capture-file creation sequence.
- Prevent unsafe ancestor substitution or filesystem redirection.
- Handle concurrent directory creation conservatively.
- Fail closed whenever the required guarantees cannot be established.

Preserve exclusive servicing capture-file creation and restricted inherited handles.

Do not weaken the existing trusted-principal policy to accommodate test environments.

### Required regression tests

- Newly created directory receives restrictive permissions immediately.
- Existing correctly protected directory is accepted.
- Existing directory with trusted owner but unsafe ACL is rejected without modification.
- Untrusted directory is rejected without modification.
- Directory substitution during provisioning is rejected safely.
- Concurrent creation of an unexpected directory is rejected.
- Security configuration failure prevents servicing process startup.

Use controlled fixtures and deterministic failure injection.

## 4. R-011A-02 — Optional privileged mutation authorization

**Priority: P2 — Mandatory correction**

Affected original finding: V-13.

Primary files:

- `src/Vergil.Infrastructure/Maintenance/MaintenanceService.cs`
- `src/Vergil.Core/Contracts/IPrivilegeAndSecurityContracts.cs`

### Review finding

The native mutation authorization check is conditional on the authorizer being present.

The production desktop currently supplies an authorizer, but the service contract does not independently enforce fail-closed behavior.

Additionally, the default implementation of `IElevatedDiagnosticsClient.TryStartScopedMutatingOperation` falls back to diagnostic-session methods for test compatibility.

Production security contracts must not provide permissive fallback behavior solely to simplify test doubles.

### Required correction

- Make native authorization mandatory for privileged system-modifying maintenance operations.
- Reject execution when the authorizer is absent, unavailable, denies consent, or throws an exception.
- Preserve explicit native confirmation followed by dedicated operation-scoped UAC elevation.
- Remove the permissive default implementation of `TryStartScopedMutatingOperation`.
- Require explicit implementations of scoped mutation behavior.
- Update test doubles accordingly.
- Ensure no read-only session can be used as a fallback for privileged mutation.
- Preserve ordinary nonprivileged maintenance functionality.

### Required regression tests

- Missing authorizer.
- Authorizer denies consent.
- Authorizer throws an exception.
- Authorizer grants consent.
- Frontend confirmation without native authorization.
- Scoped session creation failure.
- Attempted fallback to an existing read-only session.
- Nonprivileged maintenance unaffected.

For every rejected authorization case, assert that no privileged mutation startup method is invoked.

## 5. R-011A-03 — Indeterminate privileged operation startup

**Priority: P1 — Blocking**

Affected original findings: V-13, V-15.

Primary files:

- `src/Vergil.Infrastructure/Privilege/ElevatedHelperClient.cs`
- `src/Vergil.Infrastructure/Privilege/ElevatedPipeTransport.cs`
- `src/Vergil.Infrastructure/Maintenance/MaintenanceService.cs`
- Relevant privileged operation contracts.

### Review finding

Task 011A introduces PendingReconciliation when communication is interrupted during polling of an acknowledged servicing operation.

However, the initial mutating request may reach the elevated worker and start servicing before its response is received.

A timeout, disconnection, cancellation, malformed response, or failed response authentication does not necessarily establish that servicing never started.

A boolean startup result cannot sufficiently represent these outcomes.

### Required correction

Introduce an explicit structured startup outcome distinguishing at least:

- NotStarted — sufficient evidence establishes that the operation was not started.
- Started — an authenticated and correlated response confirms startup.
- Indeterminate — the operation may have started, but its outcome cannot be established.

Requirements:

- Distinguish failures before request transmission from failures after transmission may have begun.
- Treat uncertain partial writes conservatively.
- Treat missing, invalid, unauthenticated, or mismatched startup responses as indeterminate whenever execution cannot be excluded.
- Do not automatically retry an indeterminate mutating operation.
- Map indeterminate startup to PendingReconciliation rather than Failed, Unavailable, or Completed.
- Retain the operation identity, request identifier, requested operation, timestamps, and available reconciliation evidence.
- Preserve nullable fields when the job identifier or detached process identity is unknown.
- Prevent additional incompatible servicing operations while an unresolved operation remains pending within the current application session.
- Do not forcibly terminate any potentially active servicing process.
- Ensure the interface accurately explains that the operation may still be running.

### Task 011B dependency

Durable operation-intent persistence and cross-restart reconciliation remain explicitly assigned to Task 011B.

Prepare compatible contracts without implementing the broader SQLite remediation.

Task 011B must eventually establish:

- Durable operation intent before dispatch.
- Process identity based on PID and creation time.
- Recovery when startup acknowledgement is lost.
- Recovery when process identity was never received.
- Safe handling of PID reuse.
- Blocking of incompatible operations after application restart.
- Reliable terminal-state reconciliation.

Do not infer successful servicing completion merely from process disappearance or incomplete capture output.

V-15 must remain open until durable reconciliation is implemented and independently verified.

### Required regression tests

- Failure before any request transmission.
- Uncertain partial request transmission.
- Worker receives the request but the response is lost.
- Worker starts an inert simulated operation before disconnecting.
- Startup response timeout.
- Invalid response authentication after dispatch.
- Response correlation mismatch after dispatch.
- Successful authenticated startup.
- Pending operation with unknown job identifier.
- Additional incompatible servicing operation blocked.
- No automatic retry of an indeterminate mutation.
- Pending state accurately represented in the interface and operation result.

## 6. R-011A-04 — ACL policy equivalence

**Priority: P2 — Mandatory verification and correction**

Affected original finding: V-03.

Primary files:

- `src/Vergil.Core/Privilege/TrustedPrincipalPolicy.cs`
- `src/Vergil.Infrastructure/Privilege/WindowsSecurityDescriptorReader.cs`
- `src/Vergil.Infrastructure/Privilege/TrustedDeploymentValidator.cs`
- `src/Vergil.Launcher/LauncherSecurity.cpp`
- `scripts/Install-Vergil.ps1`

### Review finding

Managed and native validators inspect raw security descriptors, while the installer uses managed PowerShell access-rule enumeration.

The current evidence does not establish equivalent behavior across all three implementations for unsupported or unusual ACE types.

### Required correction

Establish a common, documented security policy and verify equivalent decisions across managed, native, and installer validation.

Account explicitly for:

- Trusted and untrusted owners.
- Missing and NULL DACLs.
- Empty DACLs.
- Unsupported or ambiguous Allow ACE types.
- Explicit and inherited permissions.
- Inherit-only ACEs.
- Generic access masks.
- Individual-user and custom-group permissions.
- Application-owned directories.
- Legitimate Windows-managed ancestor exceptions.

Do not assume that high-level access-rule enumeration exposes every security-relevant ACE.

If installer validation cannot establish the necessary security properties through its current abstraction, use an appropriate supported descriptor inspection mechanism.

Add a version-controlled shared policy fixture matrix consumed by the relevant regression suites.

Any intentionally different behavior must have an explicit technical justification and must not weaken the application-owned security boundary.

Do not implement Task 011E installer transaction or packaging changes.

## 7. Additional V-14 regression coverage

Verify shutdown cancellation through the actual ElevatedHelperClient lifecycle, not only isolated framing or transport functions.

Required coverage:

- Client awaiting an unresponsive IPC peer.
- Disposal while a request is pending.
- Cancellation initiated before acquiring the relevant synchronization lock.
- No deadlock during disposal.
- Bounded shutdown duration.
- Deterministic resource cleanup.

Preserve existing bounded framing, peer verification, authentication, and response correlation.

## 8. Safety and implementation constraints

All Task 011A constraints remain active.

- No real Windows maintenance or repair operations.
- No real Defender scans or signature updates.
- No antivirus configuration changes.
- No installation or uninstallation.
- No kernel drivers.
- No destructive testing against real user data.
- No forced termination of active Windows servicing.
- No new distribution package.
- No unrelated features.
- No Git commit, push, tag, or publication.
- No weakening or removal of legitimate existing regression tests.

Use controlled temporary fixtures, mocked providers, injected failure paths, and inert processes.

When a required privileged integration test cannot be executed safely, explicitly report it as not executed.

## 9. Verification requirements

Run the applicable managed, native, frontend, and PowerShell validation suites.

All newly introduced regression tests must be version-controlled.

Record:

- Exact build and test commands.
- Passed, failed, and skipped results.
- Mocked versus real Windows API coverage.
- Previous tests retained or legitimately updated.
- Compiler warnings and errors.
- Remaining unexecuted integration tests.

Do not report syntax validation as functional installer testing.

Do not report successful compilation as evidence that security guarantees have been established.

## 10. Required implementation report

Provide a concise, evidence-based report covering each of the four R-011A findings individually.

For each finding include:

- Root cause.
- Implemented correction.
- Changed files and relevant line references.
- Regression tests added.
- Executed verification.
- Remaining limitations.
- Proposed status.

Separately report the additional V-14 shutdown test coverage.

Summarize:

- Complete test results.
- Changes introduced by this revision.
- Existing Task 011A controls preserved.
- Remaining Task 011B dependencies.
- Final working-tree status.

Do not declare findings independently verified or accepted.

## 11. Stopping condition

Complete Task 011A-R1 only.

Leave all modifications uncommitted.

Do not begin Task 011B.

Do not repeat the comprehensive pre-release audit.

Do not install or package VERGIL.

The release decision remains NO-GO.

Proceed with the targeted corrections and reproducible regression testing.