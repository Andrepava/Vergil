# TASK 011C-R1 — Targeted Maintenance Safety Corrections

## 1. Baseline and scope

Project: VERGIL 0.1.0-alpha.

Branch: main.

Expected HEAD: `97993151de81647a32d39a663bb821a9c7a5f318`.

Preserve all existing uncommitted Task 011C changes.

Previous reported verification:

- Managed xUnit: 298 passed, 0 failed, 0 skipped.
- Managed build: 0 warnings, 0 errors.
- Frontend typecheck and production build: passed.

The targeted source review was favorable for V-07 and V-17.

Four residual findings require correction:

- R-011C-01 — P1: incorrect launch failure classification.
- R-011C-02 — P1: insufficient WinGet terminal evidence.
- R-011C-03 — P2: unknown antivirus product state.
- R-011C-04 — P1: insufficient temporary-file eligibility evidence.

Correct only these findings.

**Prefer reducing functionality and complexity over introducing additional architectural layers.**

Do not reopen V-07 or V-17.

Release decision remains NO-GO.

## 2. R-011C-01 — WinGet post-dispatch exception handling

Priority: P1.

Primary file: `SecurityUpdateService.cs`.

Affected method: `WindowsSecurityCommandRunner.RunProcessWithTracking`.

### Confirmed defect

The general exception handler can return `Started = false` after a process has already started.

This can incorrectly establish `ConfirmedLaunchFailure`, release operation protection, and permit subsequent package execution.

### Required correction

- Distinguish confirmed pre-dispatch failure from post-dispatch failure and uncertain dispatch.
- Never report confirmed launch failure merely because an exception occurred.
- Preserve captured process identity and observed descendant information on exceptional paths.
- Propagate communication and observation failures explicitly.
- Treat exceptions after entering an uncertain dispatch boundary conservatively.
- Do not depend exclusively on successful execution of the process-start callback to establish whether dispatch may have occurred.
- Preserve durable unresolved-operation protection.
- Stop the remaining update batch on indeterminate execution.
- Never forcibly terminate installer processes.

### Regression tests

Exercise the actual production runner with inert processes and narrowly scoped failure injection:

- Exception before process dispatch.
- Exception after process creation but before identity capture.
- Process-start callback failure.
- Exception during process tracking or output collection.
- Post-dispatch failure without a durable Running transition.
- No subsequent package dispatch after an indeterminate failure.

Do not test this exclusively by returning fabricated results from a mocked command runner.

## 3. R-011C-02 — Insufficient WinGet terminal evidence

Priority: P1.

Primary files:

- `SoftwareUpdateReconciliation.cs`
- `SecurityUpdateService.cs`
- Relevant security and persistence contracts.

### Confirmed defects

1. Failed process snapshots and inaccessible descendant processes can be omitted from discovery results rather than represented as uncertainty.
2. Post-exit processing does not consistently propagate `HasUnverifiableDescendant`.
3. Missing original process identity does not necessarily prevent reconciliation based solely on observed package version.
4. Stream-drain failures or timeouts can be converted into empty output without preserving the corresponding observation failure.
5. The current model may release protection without establishing that potentially active installer descendants have finished.

### Required correction

Preserve the distinction between:

- Confirmed process absence.
- Confirmed process exit.
- Active process.
- Unverifiable process.
- Incomplete process-tree observation.

Requirements:

- Propagate process enumeration failures and incomplete descendant inspection.
- Never treat inaccessible or unobserved descendants as confirmed absent.
- Preserve uncertainty when process identity cannot be established.
- Preserve observation failure information when redirected output cannot be collected.
- Never use matching installed package version alone as proof that an installer has finished.
- Never infer terminal completion solely from PID disappearance.
- Preserve known descendant identities across reconciliation and restart.
- Do not silently convert unreadable persisted descendant evidence into a trustworthy empty process list.
- Require trustworthy terminal evidence and successful durable terminal persistence before releasing operation protection.
- Ensure incompatible operations remain blocked across restart.
- Keep reconciliation read-only.
- Never automatically retry or terminate an installer.

### Architectural stopping rule

Do NOT attempt to develop a universal Windows installer lifecycle monitoring system.

Windows installers may delegate execution to services, COM servers, detached processes, or other mechanisms outside the observable WinGet process tree.

If the existing architecture cannot establish sufficiently trustworthy completion for a mutation path, WITHHOLD that mutation path.

If necessary:

- Retain read-only WinGet discovery and package information.
- Disable direct WinGet update execution.
- Provide a truthful manual alternative using an appropriate native or official interface, where available.
- Preserve existing unresolved records and reconciliation protections.
- Ensure withheld execution cannot be invoked through the host bridge.

Do not invent a successful terminal outcome or introduce an unrestricted manual override that clears unresolved protection.

A smaller, demonstrably conservative feature is preferable to a substantially more complex implementation based on incomplete evidence.

### Regression tests

- Process snapshot failure.
- Inaccessible previously observed descendant.
- Inaccessible newly discovered descendant.
- Missing root identity.
- Incomplete process-tree observation after launcher exit.
- Output collection failure or timeout.
- Matching target version while completion evidence remains uncertain.
- Unreadable persisted descendant information.
- Restart with unresolved or incomplete process evidence.
- Failed durable terminal persistence.
- Backend and host-bridge rejection of withheld mutation paths, if applicable.

Preserve previously established persistence queue bounds.

Do not introduce a new persistence subsystem.

## 4. R-011C-03 — Unknown antivirus product state

Priority: P2.

Primary files:

- `DefenderStatus.cs`
- `WindowsDefenderMonitor.cs`
- `ElevatedDefenderProvider.cs`
- `SecurityUpdateContracts.cs`

### Confirmed defect

Missing or invalid SecurityCenter2 `productState` values can fall back to `0u`.

The decoder then interprets this as a disabled product with up-to-date definitions.

Unknown information is incorrectly represented as a known state.

### Required correction

- Represent missing, malformed, unsupported, or unverifiable product state explicitly.
- Do not substitute zero for unavailable product-state evidence.
- Do not report unknown definition status as up to date.
- Prevent Defender actions when an unknown antivirus state could conceal conflicting active protection.
- Apply consistent behavior to standard-user and elevated read-only providers.
- Ensure frontend status presentation preserves uncertainty.
- Preserve native Windows Security as the manual alternative.
- Preserve the withholding of elevated Defender scan and signature-update fallbacks.

Do not introduce antivirus configuration or management functionality.

### Regression tests

- Null productState.
- Malformed productState.
- Unsupported state encoding.
- Unknown third-party product state while Defender reports active.
- Valid inactive product.
- Valid active product.
- Provider exceptions.
- No Defender mutation authorized on uncertain evidence.

## 5. R-011C-04 — Temporary-file deletion eligibility

Priority: P1.

Primary file: `SafeTempCleanupEngine.cs`.

### Confirmed defect

The following conditions do not establish that a file is disposable:

- FILE_ATTRIBUTE_TEMPORARY combined with a temporary extension.
- A recognized log filename combined with plain-text content.
- A recognized cache directory combined with a temporary extension.
- Absence of a known protected binary signature.

For example, a personal plain-text draft stored as `draft.tmp` with FILE_ATTRIBUTE_TEMPORARY may satisfy the current deletion eligibility policy.

The file can contain valuable user data despite satisfying all existing identity and handle protections.

### Required correction

Remove automatic deletion eligibility based on these insufficient indicators.

Do not attempt to solve the problem by extending the magic-byte denylist, adding filename patterns, or enumerating additional personal file formats.

Prefer a minimal, defensible deletion scope limited to artifacts whose disposability can be positively established.

Requirements:

- Preserve files of uncertain origin or purpose.
- Preserve personal plain-text files and application recovery data.
- Do not classify a file as orphaned solely because it is empty, old, or unlocked.
- Do not assume that a cache directory name establishes file provenance.
- Preserve existing handle-bound identity protections for any retained deletion path.
- Revalidate all applicable eligibility conditions immediately before deletion on the verified exclusive handle.
- Preserve complete candidate preview and exact approved-set execution.
- Preserve the 500-candidate maximum or reduce it.
- Never replace excluded candidates with unreviewed files during execution.

### Architectural stopping rule

If no useful automated deletion policy can satisfy these requirements without substantial new complexity:

- WITHHOLD direct temporary-file deletion.
- Retain useful read-only temporary-storage information where appropriate.
- Delegate cleanup to a fixed, appropriate native Windows storage-management interface.
- Clearly communicate that VERGIL does not delete files through the delegated action.
- Ensure no alternative host-bridge or backend execution path can bypass withholding.

Do not retain a destructive feature solely to preserve the existing feature count.

### Regression tests

Use isolated synthetic files only:

- Personal plain-text draft with Temporary attribute and .tmp extension.
- Personal content matching an accepted diagnostic log filename.
- Personal content inside a recognized cache directory.
- Unknown binary or application-specific recovery format.
- Empty file that is not demonstrably orphaned.
- File whose eligibility changes between preview and execution.
- Existing identity, hard-link, junction, and replacement protections for retained deletion paths.
- No direct deletion through backend or host bridge when functionality is withheld.

Never clean actual user temporary directories.

## 6. Scope restrictions

- No changes unrelated to these four findings.
- No reopening of V-07 or V-17.
- No broad architectural redesign.
- No new monitoring subsystem.
- No arbitrary command execution.
- No real Windows servicing operations.
- No real package installations or updates.
- No real Defender operations.
- No real user-file deletion.
- No forced installer termination.
- No startup registry modifications.
- No installation, uninstallation, or packaging.
- No commit, push, or tag.
- No Task 011D implementation.

Update existing tests only where their previous expectations conflict with the explicitly corrected safety contract.

Do not remove legitimate regression coverage or replace behavioral tests with source-string assertions.

## 7. Verification and completion

Run:

- Targeted regression tests for all four corrections.
- Full managed xUnit suite.
- Frontend typecheck and production build if affected.

Run native or PowerShell suites only if affected.

Report in the conversation:

- Exact modified files and source locations.
- Correction implemented for each residual finding.
- Functionality retained or withheld.
- Evidence required before releasing WinGet protection.
- Final temporary-file deletion policy.
- Tests added or legitimately adapted.
- Exact commands and passed/failed/skipped counts.
- Remaining limitations.
- Final working-tree status.

Do not create a separate implementation report document.

Do not claim independent acceptance or real-system validation.

Leave all changes uncommitted.

Stop after Task 011C-R1.

Release decision remains NO-GO.