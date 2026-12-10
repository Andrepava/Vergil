# Task 013C — Maintenance & Updates Remediation

## 1. Baseline and authorization

Project: VERGIL 0.1.0-alpha.

Branch: main.

Expected starting HEAD:

7f7c7a379b325d4cdea237acecf0591e70c335b9

Tasks 013A and 013B have been implemented, reviewed, and consolidated.

Previous independent verification tasks are complete.

Verify the starting revision and working-tree status.

The current task prompt may exist as an untracked document. Preserve it.

You are authorized to modify production code and regression tests within the assigned scope.

Do not commit, push, package, install, or deploy.

Global release status remains NO-GO.

## 2. Objective

Directly implement corrections for all ten IV-012C findings and restore the previously withheld elevated Windows Defender operations associated with V-06.

This is an implementation task, not another audit.

The required result is reliable, functional maintenance and security-update capability, with truthful outcomes, correct recovery, and preserved security guarantees.

Inspect only the production paths, contracts, consumers, and tests necessary to implement the assigned corrections.

## 3. Binding functional preservation requirements

All intended operational capabilities must remain available.

Do not resolve defects by:

- Disabling direct WinGet updates.
- Removing interrupted-update recovery.
- Disabling direct Recycle Bin operations.
- Removing selected-file temporary cleanup.
- Reducing the supported 500-candidate cleanup selection limit.
- Removing Windows Defender scan or signature-update capabilities.
- Substituting external application shortcuts for direct operations.
- Hiding controls.
- Returning misleading success or cancellation states.
- Weakening authorization, executable provenance, deployment trust, or process security.
- Introducing disproportionate permanent operational restrictions.

Use the smallest coherent implementation.

Maintain existing native confirmations and operation-specific authorization.

Temporary refusal based on genuinely unavailable required safety evidence is permitted when accompanied by an accurate explanation and a viable retry path.

Where a genuine technical limitation prevents the current approach from working, identify a functional alternative.

Do not independently authorize feature removal.

Verify Windows constants, HRESULT values, API semantics, executable provenance requirements, and command behavior against authoritative Microsoft documentation, official Microsoft source, or installed SDK definitions.

Do not derive expected test values exclusively from the implementation being corrected.

## 4. Implementation block C1 — WinGet result interpretation and executable trust

### IV-012C-01 — Incorrect WinGet HRESULT mappings

Severity: P1. Release blocker.

The independent verification identified incorrect mappings for WinGet return codes, including values reported as installation success requiring restart despite representing errors, and a hash-mismatch code interpreted as concurrent installation.

Relevant original baseline locations:

- WinGetOutputParser.cs:35
- SecurityUpdateService.cs:2737
- SecurityAndUpdatesTests.cs:167

Required correction:

Verify the relevant HRESULT definitions against authoritative Microsoft WinGet documentation or official source definitions.

Independently verify the meanings of:

- 0x8A15003A
- 0x8A150039
- 0x8A150011
- Actual reboot-related outcomes.
- Actual concurrent-installation outcomes.
- Other constants directly affected by the existing classification table.

Correct the affected result mappings.

Distinguish:

- Confirmed successful installation.
- Installation success requiring a restart.
- Restart required before installation can proceed.
- Policy restrictions.
- Integrity or hash failures.
- Concurrent installation.
- Operational failure.
- Unknown or indeterminate outcomes.

Ensure classifications propagate correctly into batch execution, durable operation records, recovery, and user-facing results.

Do not treat an unrecognized nonzero result as success.

Preserve legitimate successful direct updates.

Required regression coverage:

- Literal authoritative HRESULT values independent of production constants.
- Successful installation.
- Successful installation requiring restart.
- Restart required before installation.
- Policy restriction.
- Hash mismatch.
- Concurrent installation.
- Unknown nonzero result.
- Correct durable and batch-level outcomes.

### IV-012C-10 — Cached trust verification accepts hard signature failures

Severity: P2. Public-distribution blocker.

The cached WinGet trust-verification path can classify unexpected nonzero trust results as ValidOfflineOnly, including definitive certificate-revocation failures.

Relevant original baseline locations:

- WinGetIdentityVerifier.cs:657,229

Required correction:

Distinguish genuine offline revocation-check unavailability from definitive signature, certificate, or trust failures.

Use authoritative Windows trust constants and API semantics.

Allow existing offline verification behavior only when the available evidence satisfies the established trust requirements.

Do not treat arbitrary nonzero trust results as acceptable offline evidence.

Do not accept a revoked certificate, invalid signature, or other definitive trust failure.

Preserve legitimate signed WinGet discovery and execution, including supported offline verification.

Required regression coverage:

- Valid signature and trust chain.
- Legitimate offline verification limitation.
- Definitively revoked certificate.
- Invalid signature.
- Unexpected trust failure.
- Correct propagation into WinGet executable eligibility.

Provide checkpoint C1 before continuing.

## 5. Implementation block C2 — Process tracking and durable update recovery

### IV-012C-02 — Surviving installer descendants can escape tracking

Severity: P1. Release blocker.

An observed installer bootstrapper can exit between process samples while its descendants remain active.

The current tracking logic can lose those descendants because only currently active known parents are considered.

Process32NextW failures can also be interpreted as successful completion of enumeration.

Relevant original baseline locations:

- SecurityUpdateService.cs:641
- SoftwareUpdateReconciliation.cs:121,549

Required correction:

Preserve relevant observed process relationships across sampling intervals.

Use process creation identity and appropriate temporal bounds to distinguish legitimate descendants from unrelated PID reuse.

When the available evidence cannot establish complete process tracking, preserve explicit uncertainty.

Do not interpret failed or incomplete enumeration as proof that no installer remains.

Prevent subsequent queued updates from starting while unresolved conflicting installation evidence remains.

Preserve ordinary sequential WinGet batch execution.

Do not forcibly terminate Windows installers.

Required regression coverage:

- Bootstrapper remains active.
- Bootstrapper exits while a descendant survives.
- Multiple levels of descendants.
- PID reuse or incompatible creation identity.
- Process enumeration failure.
- Incomplete enumeration after partial observations.
- Queued second update remains undispatched while conflict evidence is unresolved.
- Normal continuation after trustworthy terminal evidence.

### IV-012C-03 — Process evidence is not durably preserved during execution

Severity: P1. Release blocker.

Observed child-process identities and incomplete-tracking evidence are persisted only after the runner returns.

Unexpected desktop interruption can therefore lose relevant installer activity and allow inappropriate same-boot recovery.

Relevant original baseline locations:

- SecurityUpdateService.cs:591,1783,2446,2486

Required correction:

Persist materially relevant process identities and tracking uncertainty as they are established during operation execution.

Reuse the existing durable update record and persistence architecture where possible.

Distinguish verified terminal evidence from interruption or incomplete observation.

Prevent unsafe same-boot recovery when essential process evidence is missing or unreliable.

Retain the existing explicit reboot-evidence requirement where appropriate.

Preserve owner-authorized recovery when trustworthy evidence permits it.

Integrate this correction with IV-012C-02 rather than implementing a separate competing tracking mechanism.

Preserve the Task 013A lifecycle guarantees:

- Accepted operations retain required resources.
- Durable handoff permits appropriate desktop exit.
- Unavailable persistence evidence remains explicit.
- Recovery does not automatically retry software installation.
- Unknown backlog state is not represented as a confirmed empty backlog.

Required regression coverage:

- Incremental durable process observation.
- Durable representation of incomplete process tracking.
- Simulated interruption before the runner returns.
- Reopening SQLite and recovering previously observed identities.
- Unsafe same-boot recovery rejection.
- Valid recovery after appropriate terminal or reboot evidence.
- Normal update completion.
- No regression of Task 013A persistence and shutdown behavior.

Do not execute real package installations.

Use disposable controlled process fixtures.

Provide checkpoint C2 before continuing.

## 6. Implementation block C3 — Unambiguous update selection

### IV-012C-04 — Package selection is ambiguous across sources and versions

Severity: P2. Release blocker.

The same package ID can occur with different sources or target versions.

The frontend can select multiple entries through the same identifier, while the backend deduplicates by package ID and may execute an unintended candidate.

Relevant original baseline locations:

- SecurityPage.tsx:268,1168
- SecurityUpdateService.cs:1230

Required correction:

Carry an unambiguous update identity across discovery, frontend selection, bridge validation, backend admission, and execution.

Include the package ID, source identity, and intended target version where required.

Preserve the exact user-selected candidate.

Explicitly reject conflicting or ambiguous requests instead of silently choosing the first matching package.

Ensure actual WinGet arguments correspond to the validated selection.

Preserve individual and batch update functionality.

Maintain trusted executable selection and existing authorization requirements.

Required regression coverage:

- Identical package IDs from different sources.
- Identical package IDs with different target versions.
- Independent frontend selection.
- Exact validated backend candidate.
- Correct source and version arguments.
- Duplicate or conflicting request rejection.
- Forged or stale candidate rejection.
- Ordinary single-package and batch updates.

Provide checkpoint C3 before continuing.

## 7. Implementation block C4 — Recycle Bin and temporary-file cleanup

### IV-012C-05 — Recycle Bin metric availability is lost after restart

Severity: P3.

DeletionMetricsAvailable is not preserved through SQLite storage and reconstruction.

An unavailable measurement can consequently be displayed as a measured result after restart.

Relevant original baseline locations:

- SqlitePersistenceStore.cs:2581,2668
- MaintenanceContracts.cs:255
- MaintenancePage.tsx:917

Required correction:

Persist and reconstruct the deletion-metric availability state accurately.

Preserve correct interpretation of existing historical records.

Do not invent deletion counts or recovered byte totals.

Maintain measured temporary-file cleanup results.

If a database migration is necessary, make it non-destructive and compatible with existing user data.

Required regression coverage:

- Recycle Bin result with unavailable deletion metrics.
- SQLite write, close, reopen, and readback.
- Existing legacy records.
- Temporary-file cleanup with measured deletion metrics.
- Correct presentation of unavailable versus measured values.

### IV-012C-06 — S_FALSE is incorrectly classified as user cancellation

Severity: P3.

The Recycle Bin provider interprets a bare S_FALSE result as confirmed user cancellation without sufficient supporting evidence.

Relevant original baseline locations:

- WindowsRecycleBinProvider.cs:195
- MaintenanceAndUpdates011CTests.cs:205

Required correction:

Verify SHEmptyRecycleBin and HRESULT semantics against authoritative Windows references.

Do not classify an ambiguous nonfailure result as confirmed user cancellation unless the evidence supports that interpretation.

Use the existing post-operation evidence where appropriate.

Preserve explicit cancellation codes and accurate failure outcomes.

Preserve direct Recycle Bin execution, native confirmation, and previous 011F guarantees.

Required regression coverage:

- Confirmed successful emptying.
- Explicit cancellation.
- Bare S_FALSE with different post-operation observations.
- E_UNEXPECTED.
- Already-empty or unavailable pre/post evidence.
- Accurate indeterminate outcome where success cannot be established.

Do not empty the real user Recycle Bin during verification.

Use controlled provider fixtures.

### IV-012C-07 — Bridge payload limit prevents supported cleanup selections

Severity: P2. Mandatory functional correction.

The temporary-file cleanup engine supports up to 500 selected candidates.

The existing generic bridge payload limit can reject legitimate selections well below that maximum.

Relevant original baseline locations:

- SafeTempCleanupEngine.cs:759
- hostBridge.ts:429
- WebViewHostSecurity.cs:28,1196

Required correction:

Allow legitimate selections up to the existing supported 500-candidate limit.

Use an appropriately bounded action-specific payload allowance or another compact, validated representation.

Do not remove the general bridge payload protection.

Do not increase unrelated action limits unnecessarily.

Preserve:

- Exact candidate identity.
- Preview ownership and freshness.
- Candidate-count restrictions.
- Selected-file-only deletion.
- Candidate eligibility revalidation.
- Protection against modified or substituted files.
- Task 013A shutdown coordination.

Do not reduce the selection limit, silently split requests into independently destructive operations, or replace explicit selection with indiscriminate cleanup.

Required regression coverage:

- Ordinary small selection.
- Valid selection of 150 candidates.
- Valid selection of 500 candidates.
- Selection above the supported maximum.
- Oversized malformed payload.
- Forged candidate IDs.
- Duplicate IDs and invalid selection data.
- Existing payload limits for unrelated bridge actions.
- Preservation of unselected and modified files.

Provide checkpoint C4 before continuing.

## 8. Implementation block C5 — Windows Defender correctness and functional restoration

### IV-012C-08 — Defender status can misrepresent unavailable or contradictory evidence

Severity: P2.

Unavailable WMI evidence can be interpreted as inactive Defender when a third-party antivirus is registered.

Conflicting observations can also be collapsed into a misleading definitive status.

Relevant original baseline locations:

- DefenderStatus.cs:358,439
- WindowsDefenderMonitor.cs:301

Required correction:

Preserve distinct observations for:

- Microsoft Defender availability.
- Confirmed Defender protection state.
- Third-party antivirus registration.
- Unavailable evidence.
- Contradictory evidence.

Do not infer a definitive protection state from an unrelated registration or an unavailable query.

Preserve accurate status reporting and the existing legitimate security operations.

Required regression coverage:

- Active Defender.
- Confirmed inactive Defender.
- Unavailable WMI evidence.
- Registered third-party antivirus.
- Contradictory observations.
- Accurate user-facing unknown or conflicting state.
- Recovery after evidence becomes available.

### IV-012C-09 — Access-denied guidance recommends an unavailable elevated path

Severity: P3.

The application can instruct users to approve an elevated launcher operation even though the corresponding elevated fallback was withheld.

Relevant original baseline locations:

- SecurityUpdateService.cs:2211
- WinGetOutputParser.cs:466
- SecurityAndUpdatesTests.cs:95

Required correction:

Ensure operation guidance corresponds to an actual supported execution path.

Do not recommend an elevation path that cannot perform the requested operation.

Preserve normal direct execution and accurate refusal guidance.

Coordinate this correction with the Defender restoration below.

Required regression coverage:

- Ordinary successful direct operation.
- Access-denied outcome.
- Supported authorized elevated fallback where applicable.
- Accurate guidance when elevation cannot resolve the operation.
- UAC denial without unintended execution.

### V-06 — Restore previously withheld elevated Defender operations

Mandatory owner requirement, additional to the ten IV-012C findings.

Earlier remediation withheld the elevated Windows Defender Quick Scan and signature-update fallback because executable provenance had not been adequately established.

The owner explicitly requires these operational capabilities to be restored through a safe, technically viable implementation.

Do not merely remove the withheld-state flag or relax executable validation.

Inspect the original V-06 requirements and existing Defender execution paths.

Required correction:

Implement secure, directly operational elevated fallback for:

- Microsoft Defender Quick Scan.
- Microsoft Defender security-intelligence/signature update.

Establish command provenance using authoritative Microsoft-supported Windows Defender mechanisms.

If using a native executable:

- Resolve the legitimate Microsoft Defender executable through trustworthy Windows evidence.
- Verify its identity and appropriate protected deployment properties.
- Prevent execution of arbitrary, substituted, or user-controlled binaries.
- Use fixed, operation-specific arguments.
- Do not use shell interpretation or user-supplied command strings.

Alternatively, use an appropriate supported Microsoft Defender API or management mechanism when it provides equivalent functionality and trustworthy operation-specific authorization.

Preserve the existing standard-user direct execution path where supported.

Use operation-specific elevation only when appropriate.

Integrate the restored operations with:

- Desktop authorization and native confirmation.
- The authenticated launcher and worker session.
- Strict operation and session-scope allowlists.
- Truthful progress and completion outcomes.
- Existing security status and activity recording.
- Task 013A lifecycle and persistence guarantees.
- Task 013B bootstrap, identity, and process-containment guarantees.

Do not add capabilities to disable antivirus protection, modify Defender exclusions, weaken real-time protection, execute arbitrary commands, or change unrelated security settings.

Handle genuine platform restrictions, managed antivirus policies, unavailable Defender components, and third-party antivirus configurations truthfully.

Do not claim an operation succeeded merely because a process was started.

Required regression coverage:

- Legitimate Defender operation resolution.
- Trusted operation-specific command or API dispatch.
- Rejection of untrusted or substituted executables where applicable.
- Rejection of unrelated operations and arguments.
- Standard-user execution where supported.
- Authorized elevated fallback.
- UAC denial.
- Accurate operational failure and completion.
- Unavailable Defender component or restricted policy.
- Preservation of authentication and containment.
- Accurate activity and result recording.

Use inert or controlled providers during this task.

Do not execute an actual Defender scan, signature download, or modification of antivirus settings without separate owner authorization.

Actual elevated Defender execution belongs to controlled functional acceptance.

If the current implementation approach cannot safely support these operations, provide a concrete viable alternative and implement it where possible within the existing architecture.

Do not close this requirement by leaving both features disabled.

Provide checkpoint C5 before final verification.

## 9. Original guarantees and earlier remediation

Preserve the relevant original requirements for:

- V-06: Defender command provenance.
- V-07: Safe maintenance operations.
- V-10: Reliable update execution and recovery.
- V-17: Trusted WinGet executable binding.
- V-18: Accurate security status.
- V-27: Safe selected-file cleanup.

Preserve Tasks 013A and 013B.

Consult original audit and remediation requirements only when necessary to resolve an existing contract.

Do not reopen unrelated findings.

## 10. Verification and resource discipline

Implement focused regression tests against production behavior.

Use authoritative independent expected values for Windows constants and API semantics.

Do not weaken existing assertions.

Do not perform repeated full-suite runs after every small modification.

Batch related verification work.

Reproduce baseline defects separately only where necessary to establish the behavior or distinguish a suspected regression.

Use the previously successful MXC managed build configuration:

dotnet build tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -v:minimal

Focused managed tests:

dotnet test tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -p:SkipFrontendBuild=true --verbosity minimal --filter $filter

Run affected frontend tests and TypeScript/Vite build after relevant frontend modifications.

If launcher changes are necessary for the Defender restoration, rebuild and verify the affected native code.

Task 013B established that direct rc and MSVC cl compilation with the project hardening flags can succeed when MSBuild SDK registry discovery is blocked.

Do not use stale binaries as evidence.

### Previously documented acceptance limitations

Do not unnecessarily investigate or repeat the following unrelated environment-sensitive fixtures:

- Directory junction creation.
- Full bootstrap-token ACL lifecycle under MXC.
- Live Advanced Monitoring disposal fixture.
- Previously recorded baseline process-observation failures.

However, if a directly relevant fixture fails following an assigned correction, assess its actual significance.

Record exact failures and distinguish confirmed implementation defects from unverified environment limitations.

Do not weaken production security or functional requirements to obtain passing tests.

No real WinGet installations, user-file deletion, Recycle Bin emptying, Windows servicing, or Defender modifications are authorized.

## 11. Mandatory checkpoints and interruption recovery

This task may exceed a single usage window.

After each implementation block C1–C5, immediately provide a concise visible checkpoint containing:

- Finding IDs addressed.
- Production files modified.
- Actual implementation completed.
- Tests added or updated.
- Verification commands and results.
- Outstanding work.
- Any remaining functional or security limitation.

Prioritize leaving each completed block coherent and recoverable.

If interrupted:

- Preserve the existing working tree.
- Resume from the last completed checkpoint.
- Do not restart the entire task.
- Do not repeat completed verification without a concrete reason.
- Complete unfinished work before starting another block.

Do not commit automatically.

## 12. Final report

Return one concise implementation report.

### A. Baseline and working tree

Starting revision, final revision, all modified files, and all newly created files.

### B. Finding-by-finding results

For each of the ten IV-012C findings:

- Finding ID.
- Actual correction.
- Relevant source locations.
- Regression coverage.
- Verification evidence.
- Status: CORRECTED AND VERIFIED, CORRECTED BUT NOT RUNTIME VERIFIED, PARTIALLY CORRECTED, or UNRESOLVED.

### C. Defender functional restoration

Report V-06 separately.

Identify:

- Actual implementation mechanism.
- Command or API provenance.
- Authorization and session scope.
- Standard-user and elevated execution paths.
- Regression evidence.
- Remaining real Windows acceptance requirements.
- Whether both Quick Scan and signature update are operationally reachable.

Do not classify restoration as completed if the functionality remains withheld.

### D. Functional preservation

Explicitly assess preservation of:

- Individual and batch WinGet updates.
- Accurate update classification.
- Interrupted-update recovery.
- Normal desktop exit.
- Direct Recycle Bin operations.
- Selected-file cleanup.
- Supported 500-candidate selections.
- Defender Quick Scan.
- Defender signature update.
- Existing security and authorization guarantees.

Distinguish production-path preservation, controlled runtime evidence, and actual Windows operation acceptance.

### E. Test evidence

List actual commands, newly executed results, and environmental blockers.

### F. Conclusion

State whether all ten findings and the Defender restoration requirement have been implemented.

Identify any unfinished requirement explicitly.

State whether the changes are ready for targeted review and owner-authorized consolidation.

Do not claim overall release readiness.

## 13. Restrictions

No functional degradation.

No security weakening.

No unrelated architectural redesign.

No comprehensive audit.

No automatic commit or push.

No packaging, installation, or deployment.

No unauthorized real system maintenance.

Do not begin Task 013D.

Stop after completing the implementation and returning the report.

Global release status remains NO-GO.