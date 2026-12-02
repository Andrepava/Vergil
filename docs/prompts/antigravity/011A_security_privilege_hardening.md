# TASK 011A — Security & Privilege Hardening

## 1. Role

Act as a senior Windows systems engineer specializing in C#, .NET, native C++, Windows security boundaries, authenticated IPC, NTFS security, process lifecycle management, and regression testing.

You are implementing a narrowly scoped remediation task following an independent pre-release audit.

This is not a new feature development task.

## 2. Baseline

Project: VERGIL

Target release: 0.1.0-alpha

Expected current branch: main

Expected baseline commit: b7de82f

Original audited source commit:

3908abdde341d86ab2b1633b1dd249f7f68d4bfa

Current release decision: NO-GO

Before implementation:

- Verify the repository branch and HEAD.
- Inspect the working tree.
- Confirm that no unexpected source changes exist.
- Allow the newly saved Task 011A prompt as an expected documentation-only working-tree change.
- Do not overwrite or discard existing user changes.
- Report any unexpected baseline discrepancy before proceeding.

## 3. Mandatory reference documents

Read and understand:

- README.md
- docs/ARCHITECTURE.md
- docs/REQUIREMENTS.md
- docs/SAFETY_GUARDRAILS.md
- docs/AI_WORKFLOW.md
- docs/audits/001_independent_audit_report.md
- docs/audits/001_findings_assessment.md
- docs/audits/001_remediation_plan.md
- docs/prompts/codex/001_independent_pre_release_audit.md

The findings assessment and remediation plan define the approved correction requirements.

Treat the original audit report as immutable historical evidence.

## 4. Authorized scope

Implement corrections for the following findings only:

- V-02
- V-03
- V-04
- V-05
- V-06
- V-13
- V-14
- V-15

Do not implement unrelated remediation groups.

Changes to shared contracts and test infrastructure are permitted only when necessary to resolve these findings.

Preserve the existing application architecture wherever possible.

## 5. Non-negotiable safety constraints

- The desktop host and WebView2 interface must remain non-elevated.
- Administrative elevation must remain explicit and user-authorized through the dedicated native launcher.
- Do not introduce arbitrary command execution.
- Do not weaken existing ACL, filesystem, IPC, or process security checks.
- Do not introduce kernel drivers.
- Do not install or activate monitoring drivers.
- Do not modify antivirus configuration.
- Do not create antivirus exclusions.
- Do not execute real Defender scans or signature updates.
- Do not execute real SFC, DISM, CHKDSK, or Windows repair operations.
- Do not modify real Windows startup registrations.
- Do not install or uninstall VERGIL on the host.
- Do not perform destructive testing against real user data.
- Do not terminate active Windows servicing processes.
- Do not package a new distribution archive.
- Do not commit, push, tag, or publish repository changes.

Use isolated temporary fixtures, injected dependencies, mocked providers, and non-destructive test processes where appropriate.

Tests requiring privileged or disposable Windows environments must be documented and explicitly marked as not executed when those environments are unavailable.

## 6. V-02 — Enforce standard-user desktop execution

Inspect:

- src/Vergil.Desktop/app.manifest
- src/Vergil.Desktop/App.xaml.cs
- src/Vergil.Desktop/MainWindow.xaml.cs

The asInvoker execution level does not guarantee non-elevated execution.

Implement reliable process-token inspection.

Reject elevated desktop execution before initializing application services, including:

- SQLite persistence.
- Settings persistence.
- Hardware monitoring.
- WebView2.
- Maintenance services.
- Security and update services.
- Elevated helper infrastructure.

Fail closed if the required token security state cannot be established.

Provide an appropriate localized or clearly understandable error message instructing the user to relaunch VERGIL from a standard-user context.

Do not attempt automatic privilege reduction through undocumented or unreliable mechanisms.

Required regression coverage:

- Standard non-elevated token.
- Elevated administrator token.
- Token inspection failure.
- Rejection before service initialization.
- Existing standard-user startup behavior.

## 7. V-03 — Unify trusted deployment security policy

Inspect:

- TrustedDeploymentValidator.cs
- LauncherSecurity.cpp
- Relevant installer ACL and ownership validation functions.

Define a consistent security policy covering:

- Trusted ownership.
- Write and modification permissions.
- Delete and delete-child permissions.
- Ownership modification.
- DACL modification.
- Reparse-point restrictions.
- Relevant directory ancestors.
- Privileged executable and runtime dependencies.

Replace insufficient principal denylists with an appropriately restrictive trusted-principal policy.

Account for the legitimate security configuration of Windows-managed ancestors without weakening the application-owned deployment boundary.

Do not assume that the current user is the only potentially untrusted principal.

Reject unsafe, ambiguous, unsupported, or unreadable security descriptors.

Managed and native validators must enforce equivalent security guarantees.

If installer changes are necessary for policy consistency, restrict those changes to the relevant security policy. Do not implement the broader installer transaction remediation assigned to Task 011E.

Required regression coverage:

- Trusted ownership.
- Untrusted ownership.
- Explicit write permissions for an unrelated user.
- Custom-group write permissions.
- Unsafe ancestor permissions.
- Writable privileged dependency.
- Unexpected reparse point.
- Security descriptor inspection failure.
- Valid protected deployment.

## 8. V-04 — Secure bootstrap token lifecycle

Inspect:

- ElevatedHelperClient.cs
- LauncherSecurity.cpp
- Vergil.Elevated/Program.cs
- Relevant bootstrap and IPC contracts.

Correct the existing pathname-based validation, reading, and deletion sequence.

Requirements:

- Establish restrictive access permissions before exposing token contents.
- Bind validation and bounded reading to the same verified filesystem object.
- Reject oversized, malformed, redirected, or otherwise unsafe token objects.
- Avoid privileged deletion through a mutable user-controlled pathname.
- Implement safe token cleanup under the appropriate security identity.
- Preserve cryptographically secure session-token generation.
- Never record authentication secrets in logs or reports.
- Preserve supported split-token and alternate-administrator elevation scenarios.

Do not claim filesystem-race protection unless the implemented object lifecycle actually establishes that guarantee.

Required regression coverage:

- Valid token.
- Invalid token format.
- Oversized token.
- Changed object identity.
- Reparse-point or unsupported object rejection.
- Failed token permission setup.
- Cleanup failure.
- Failed bootstrap without unintended filesystem modification.

## 9. V-05 — Protect Windows servicing output capture

Inspect:

- ElevatedDiagnosticRunner.cs
- ServicingProcessLauncher.cs
- Relevant servicing log path resolution and installer protection.

Establish a verified, protected servicing output directory.

Requirements:

- Validate relevant filesystem ancestors.
- Verify trusted ownership and ACL policy.
- Reject unsafe redirection.
- Fail closed on directory protection failures.
- Create output capture files exclusively.
- Prevent unintended overwrite of existing files.
- Retain explicit inherited-handle restrictions.
- Preserve safe continuation of legitimate Windows servicing processes.

Remove production behavior that ignores security failures merely to accommodate unprivileged tests.

Use dependency injection or isolated test fixtures instead.

Required regression coverage:

- Valid protected directory.
- Unsafe directory ancestor.
- Untrusted ownership.
- ACL application failure.
- Existing output file collision.
- Output capture creation failure.
- No servicing process startup following a failed security precondition.

## 10. V-06 — Establish Defender command provenance

Inspect:

- ElevatedDiagnosticRunner.cs
- LauncherSecurity.cpp
- Relevant Defender provider and security operation contracts.

The fixed System32 PowerShell executable and sanitized environment are necessary positive controls, but they do not independently establish the identity of resolved PowerShell commands.

Do not rely solely on unqualified command names, NoProfile, or sanitized PATH as proof of command-provider authenticity.

If a sufficiently verified, supported command-provider mechanism can be established, implement it with fail-closed behavior.

Otherwise, withhold elevated Defender signature updates and elevated Defender scans.

Withholding elevated Defender fallback is an explicitly permitted remediation outcome.

Requirements:

- Preserve read-only Defender status functionality where safe.
- Do not modify Windows security policy.
- Do not enable Defender automatically.
- Clearly communicate unavailable elevated operations.
- Reject disabled operations at the backend, not only in the frontend.
- Document the exact limitations and required Windows integration tests.

Required regression coverage:

- Verified provider availability, if implemented.
- Unverified or unavailable provider.
- Rejected elevated Defender operation.
- Correct capability reporting.
- Standard monitoring unaffected.

Do not execute actual Defender commands during testing.

## 11. V-13 — Strengthen IPC identity and authorization

Inspect:

- ElevatedHelperClient.cs
- ElevatedPipeServer.cs
- PrivilegedRequestDispatcher.cs
- PrivilegedContracts.cs
- LauncherSecurity.cpp
- Native launcher process lifecycle.

Preserve existing positive controls, including fixed operation allowlisting, validated parameters, session tokens, and caller PID checks.

Strengthen the IPC protocol to establish:

- Verified launching desktop identity.
- Verified server or worker identity.
- Appropriate binding between process identity and IPC endpoint.
- Request-response correlation.
- Expected operation matching.
- Protection against duplicate execution of mutating requests.
- Explicit authorization scope.

Do not treat syntactically valid PID or SID parameters as sufficient proof of process provenance.

Do not treat a frontend-provided confirmation boolean as independent evidence of user authorization for privileged mutations.

Read-only monitoring or diagnostic authorization must not silently expand into authorization for unrelated system-modifying actions.

Define a narrowly scoped authorization mechanism that preserves explicit user consent.

If secure authorization requires withholding an affected operation, report the restriction rather than weakening the security model.

Do not introduce a general-purpose privileged command interface.

Required regression coverage:

- Correct endpoint identity.
- Unexpected client identity.
- Unexpected server identity.
- Incorrect request identifier.
- Incorrect response operation.
- Duplicate mutating request.
- Unauthenticated request.
- Disallowed operation.
- Read-only session attempting a mutating operation.
- Expired or terminated session.

## 12. V-14 — Bound IPC messages and deadlines

Inspect:

- ElevatedPipeServer.cs
- ElevatedHelperClient.cs
- PrivilegedContracts.cs

Replace unbounded message reads with a bounded protocol that rejects excessive input during reception rather than after complete allocation.

Requirements:

- Explicit request and response size limits.
- Early peer verification before processing request bodies.
- Bounded connection deadlines.
- Bounded read and write deadlines.
- Cancellation-aware lifecycle.
- Deterministic handling of malformed and incomplete frames.
- Safe handling of peer disconnection.
- No indefinite blocking of monitoring or application shutdown.

Choose separate request and response limits where justified by the existing telemetry payload sizes.

Document the limits and rationale.

Avoid introducing deadlocks through lock-held waits or incompatible cancellation behavior.

Required regression coverage:

- Valid request and response.
- Oversized request.
- Oversized response.
- Incomplete frame.
- Unresponsive peer.
- Unexpected peer.
- Disconnected peer.
- Cancellation.
- Shutdown while IPC is pending.

## 13. V-15 — Enforce fail-closed process containment

Inspect:

- src/Vergil.Launcher/main.cpp
- Native launcher security helpers.
- ElevatedDiagnosticRunner.cs
- ServicingProcessLauncher.cs
- Relevant maintenance lifecycle contracts.

Require successful process containment before the elevated worker begins executing.

Validate outcomes of:

- Job Object creation.
- Job Object configuration.
- Suspended process creation.
- Process assignment.
- Thread resumption.
- Process lifecycle operations.

If a required containment operation fails, safely dispose of the incomplete worker startup and associated resources.

Never resume an uncontained worker.

Preserve the intended distinction between:

- Contained worker and ordinary child processes.
- Explicitly authorized detached Windows servicing operations.

Do not forcibly terminate active servicing operations.

### Cross-task dependency

Durable persistence and restart reconciliation of detached servicing operations may depend on Task 011B.

Implement the security and lifecycle contracts required by Task 011A.

Where durable reconciliation cannot be completed without broader persistence modifications:

- Document the exact dependency.
- Preserve safe pending or indeterminate operation semantics.
- Do not falsely report successful completion.
- Keep the relevant finding open.
- Specify the implementation and acceptance requirements for Task 011B.

Do not prematurely implement unrelated persistence remediation.

Required regression coverage:

- Job Object creation failure.
- Job Object configuration failure.
- Process assignment failure.
- Worker resumption failure.
- Successful contained worker lifecycle.
- Resource cleanup after failed startup.
- Safe detached servicing lifecycle using non-destructive fixtures.
- Unresolved operation state after worker shutdown.

## 14. Regression testing requirements

Add all new regression tests to version-controlled repository test projects or dedicated test directories.

Existing C# and native C++ test coverage must remain intact.

Do not:

- Delete legitimate failing tests.
- Relax assertions to obtain passing results.
- Replace behavioral tests with source-string checks.
- Silently return from tests when prerequisites are missing.
- Report mocked execution as real Windows integration testing.
- Report unexecuted tests as passed.

Use explicit skipped or unsupported outcomes for environmental limitations.

Ensure that native regression tests are independently buildable and executable.

Run applicable managed, native, and frontend validation when relevant to the modifications.

Record exact commands, toolchain versions, results, failures, and skipped tests.

If a test fails, investigate and correct the underlying issue rather than changing the expected outcome without technical justification.

## 15. Implementation quality requirements

- Prefer narrowly scoped, maintainable corrections.
- Preserve existing public behavior wherever safe.
- Keep security policy centralized where practical.
- Avoid duplicated and contradictory validation logic.
- Use deterministic cleanup and resource management.
- Preserve typed IPC contracts.
- Treat failures as explicit states.
- Preserve English and Italian localization for changed user-facing behavior.
- Do not introduce unnecessary external dependencies.
- Do not introduce new compiler warnings.
- Do not weaken security to preserve unsupported configurations.

Where Windows-specific behavior is uncertain, consult authoritative Microsoft documentation and distinguish documented guarantees from assumptions.

## 16. Required implementation report

At completion, produce a detailed report containing:

### Baseline

- Actual starting commit.
- Initial working-tree status.
- Baseline discrepancies, if any.

### Finding-by-finding results

For each of V-02, V-03, V-04, V-05, V-06, V-13, V-14, and V-15:

- Original root cause.
- Implemented correction.
- Changed source files.
- Relevant code locations.
- Regression tests added.
- Executed verification.
- Unexecuted verification.
- Residual limitations.
- Cross-task dependencies.
- Proposed finding status.

Allowed proposed statuses:

- IMPLEMENTED
- PARTIALLY IMPLEMENTED
- FEATURE WITHHELD
- BLOCKED

Do not declare independently verified or accepted status.

### Test evidence

- Exact build commands.
- Exact test commands.
- Toolchain and environment.
- Passed, failed, and skipped counts.
- Relevant failure output.
- Mocked versus real integration coverage.
- Native test coverage.

### Safety evidence

- Operations deliberately not executed.
- Security boundaries preserved.
- Features restricted or withheld.
- Remaining Windows integration requirements.

### Repository summary

- Complete list of modified and newly created files.
- Diff summary.
- Unexpected changes, if any.
- Final working-tree status.

### Recommendation

Explain whether the implementation is ready for independent targeted review.

Do not claim that VERGIL is ready for installation or public distribution.

## 17. Final stopping condition

Complete Task 011A only.

Leave all implementation changes uncommitted for project owner review.

Do not begin Task 011B.

Do not create a release archive.

Do not install VERGIL.

Do not publish anything.

The current release decision remains NO-GO.

Proceed with the authorized implementation and reproducible regression testing.