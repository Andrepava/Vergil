# TASK 011C — Maintenance & Updates

## 1. Context and baseline

Project: VERGIL 0.1.0-alpha.

Branch: main.

Tasks 011A and 011B have completed their targeted source reviews.

Before implementation:

- Verify that the Task 011B consolidation commit exists.
- Record the actual HEAD commit.
- Verify that the working tree is clean, except for this task prompt if already saved.
- Stop and report any unexpected baseline discrepancy.

Read:

- `docs/audits/001_independent_audit_report.md`
- `docs/audits/001_findings_assessment.md`
- `docs/audits/001_remediation_plan.md`
- `docs/SAFETY_GUARDRAILS.md`
- `docs/AI_WORKFLOW.md`

Inspect the current source implementation. Original audit line numbers may no longer correspond to the current code.

Preserve all security, IPC, persistence, reconciliation, and desktop lifecycle controls established by Tasks 011A and 011B.

Independent acceptance remains pending.

Release decision: NO-GO.

## 2. Authorized scope

Correct only:

- V-07 — Recycle Bin operation scope and truthful results.
- V-10 — WinGet timeout handling and durable update reconciliation.
- V-17 — Trusted WinGet executable and package identity.
- V-18 — Conservative Defender state classification.
- V-27 — Safe temporary-file cleanup eligibility.

Do not reopen previously consolidated findings unless a demonstrated dependency requires a narrowly scoped adjustment.

Do not begin Tasks 011D or 011E.

## 3. V-07 — Recycle Bin operation safety

**Priority: P1 — Blocking**

Primary components:

- WindowsRecycleBinProvider.
- MaintenanceService.
- MaintenancePage.
- Relevant maintenance contracts and translations.

### Problem

The existing Recycle Bin preview represents a snapshot of aggregate item counts and sizes.

The subsequent emptying operation may affect items added after that preview.

Furthermore, the implementation may report preview counts and sizes as actual deletion results, despite lacking verified per-item deletion evidence.

### Required correction

Prefer transferring the destructive action to the native Windows Recycle Bin interface rather than executing an irreversible aggregate purge directly from VERGIL.

Requirements:

- Preserve read-only Recycle Bin statistics where reliable.
- Make the distinction between estimated contents and confirmed deletion explicit.
- Never report preview counts or estimated bytes as verified deletion results.
- Remove any silent or confirmation-free aggregate purge path.
- Require explicit user interaction before destructive action.
- Do not interpret equal aggregate counts as proof that the underlying items are unchanged.
- Preserve the existing fixed native-tool allowlist.
- Do not introduce arbitrary shell commands or arbitrary filesystem access.

If VERGIL transfers control to a native Windows interface, report that the interface was opened, not that the Recycle Bin was emptied.

If a safe direct purge cannot be established, withhold the direct purge functionality.

### Regression tests

- Recycle Bin contents change after preview.
- Different items with identical aggregate counts and sizes.
- Empty Recycle Bin.
- Provider unavailable or query failure.
- Native interface launch failure.
- No false deletion-success result.
- No unauthorized direct purge through the host bridge.

Use injected providers and isolated fixtures.

Do not empty the real Recycle Bin.

## 4. V-10 — WinGet timeout and durable reconciliation

**Priority: P1 — Blocking**

Primary components:

- SecurityUpdateService.
- WinGet process-launching components.
- PersistenceContracts.
- SqlitePersistenceStore.
- Relevant update contracts and frontend state.

### Problem

A WinGet process may remain active after the application stops waiting for it.

The original implementation can classify this situation as failure and continue processing subsequent packages.

A timeout does not establish process termination or update failure.

### Required correction

Introduce an explicit execution and reconciliation state model for software updates.

Reuse the persistence and reliability infrastructure established in 011B where appropriate, without conflating WinGet updates with privileged Windows servicing operations.

Requirements:

- Persist update intent before dispatch.
- Prevent dispatch if required durable persistence fails.
- Correlate execution with exact package identifier, source, requested version, and unique operation identity.
- Record process identity and creation time when available.
- Distinguish confirmed launch failure, confirmed completion, timeout, communication failure, and indeterminate execution.
- Stop the update batch immediately when an operation becomes indeterminate.
- Do not start subsequent incompatible update operations while an earlier operation remains unresolved.
- Restore unresolved-operation protection after application restart.
- Never automatically retry an indeterminate update.
- Never forcibly terminate WinGet or its installer descendants.
- Do not infer completion solely from disappearance of the original WinGet PID.
- Account for installer processes that may outlive their launching process.
- Never use PID alone as process identity.
- Obtain fresh package-version evidence before reporting an installed version.
- Never substitute the requested target version for an unobserved installed version.
- Preserve uncertainty when reliable terminal evidence is unavailable.
- Provide an explicit, read-only reconciliation path.
- Preserve unresolved safety records during normal activity-log clearing and retention.
- Require durable terminal-state commitment before releasing incompatible-operation protection.

Retain exact package selection and explicit user confirmation.

Do not introduce automatic updates, bulk unattended updates, force flags, hash bypasses, or automatic acceptance of installer agreements.

If reliable reconciliation is not technically achievable for a particular execution path, fail closed or withhold that path.

### Regression tests

Use inert processes, isolated temporary databases, and injected package discovery providers.

Test:

- Confirmed launch failure.
- Successful terminal process execution.
- Timeout while an inert process remains active.
- No subsequent package starts after timeout.
- Lost process acknowledgement.
- Process disappearance without trustworthy terminal evidence.
- Installer descendant remains active after the launcher exits.
- PID reuse.
- Restart with unresolved update records.
- Initial durable persistence failure prevents dispatch.
- Terminal persistence failure preserves operation protection.
- Version discovery failure.
- Observed installed version differs from target.
- Successful reconciliation with trustworthy evidence.
- No automatic retry or forced process termination.
- Normal history clearing preserves unresolved update records.
- Concurrent incompatible update requests.

Any required database migration must be non-destructive, versioned, and tested.

## 5. V-17 — WinGet identity and trusted execution

**Priority: P2 — Mandatory**

Primary components:

- SecurityUpdateService.
- WinGet executable resolution.
- Existing Windows signature and package identity validation.

### Problem

The original implementation relies partly on executable alias resolution and publisher subject-string checks.

Validation of one executable target followed by execution through a separately resolved alias can weaken the relationship between verified identity and executed identity.

### Required correction

Inspect the supported Windows App Installer and WinGet deployment model.

Requirements:

- Establish trusted WinGet identity using appropriate supported Windows package or executable identity mechanisms.
- Do not rely solely on a filename or publisher subject substring.
- Preserve signature verification.
- Distinguish offline signature validation from revocation validation.
- Ensure the executable or activation mechanism used for execution corresponds to the verified identity.
- Avoid untrusted PATH-based executable resolution.
- Reject unexpected, ambiguous, or substituted executable targets.
- Preserve exact package identifier, source, and version arguments.
- Preserve the fixed argument-building model.
- Do not introduce arbitrary command execution.
- Keep the desktop running without administrative privileges.
- Never route WinGet through the VERGIL privileged servicing worker.

Do not bypass Windows application execution alias protections or modify protected App Installer files.

If a trusted executable or supported activation identity cannot be established, report WinGet unavailable rather than weakening verification.

Document genuine platform limitations instead of claiming unsupported guarantees.

### Regression tests

- Correct trusted WinGet identity.
- Invalid signature.
- Unexpected package or publisher identity.
- Similar publisher name does not pass identity verification.
- Alias target differs from the verified target.
- Unavailable App Installer.
- Ambiguous executable resolution.
- No fallback to an untrusted executable.
- Existing exact package selection remains intact.

Use injected identity providers and inert executables.

Do not install, update, replace, or tamper with the real WinGet executable.

## 6. V-18 — Conservative Defender state classification

**Priority: P2 — Mandatory**

Primary components:

- DefenderStatus.cs.
- WindowsDefenderMonitor.
- ElevatedDefenderProvider.
- SecurityUpdateContracts.
- SecurityUpdateService.

### Problem

The original classification can report Microsoft Defender as active before fully considering contradictory third-party antivirus information.

Product-name substring matching is also insufficient as a reliable security-product identity mechanism.

### Required correction

Distinguish:

- Defender active.
- Defender passive.
- Defender replaced by another antivirus.
- Defender unavailable.
- Unknown or contradictory security state.

Requirements:

- Use reliable Defender-specific status evidence.
- Use supported security-product identity information where available.
- Do not rely solely on product-name substring matching.
- Evaluate contradictory evidence before enabling operations.
- Treat incomplete or inconsistent status conservatively.
- Do not classify unknown state as active protection.
- Enable Defender actions only when their prerequisites are positively established.
- Preserve read-only security information.
- Preserve the 011A withholding of elevated Defender scan and signature-update fallbacks.
- Retain the native Windows Security interface as the safe manual alternative.
- Never disable, configure, replace, or bypass antivirus protection.

Ensure the frontend accurately communicates unavailable and uncertain states.

### Regression tests

- Defender active with consistent evidence.
- Defender passive.
- Active third-party antivirus.
- Contradictory Defender and third-party status.
- Missing provider data.
- Unknown product identity.
- Misleading product display name.
- Provider exceptions.
- No action enabled when prerequisites are uncertain.
- Elevated Defender actions remain withheld.

Use mocked security providers.

Do not execute real Defender scans, signature updates, or antivirus configuration changes.

## 7. V-27 — Temporary-file cleanup safety

**Priority: P2 — Mandatory**

Primary components:

- SafeTempCleanupEngine.
- MaintenanceService.
- Existing preview and confirmation contracts.
- Relevant frontend descriptions.

### Problem

The current cleanup eligibility model relies partly on protected-extension exclusions.

A denylist cannot establish that every remaining file is disposable.

Temporary directories may contain personal documents, archives, photographs, recovery files, or other important user data.

### Required correction

Implement conservative positive eligibility criteria for automatically removable temporary files.

Requirements:

- Restrict cleanup to verified, explicitly supported temporary locations.
- Do not trust environment-variable overrides alone to establish safe directory identity.
- Do not treat a directory named Temp or Tmp as automatically safe.
- Define explicit eligible temporary-file classes using meaningful contextual evidence.
- Treat file extensions as supplementary evidence, not proof of disposability.
- Preserve personal documents, photographs, archives, recovery files, and unknown file classes.
- Prefer skipping uncertain files over deleting them.
- Preserve the existing minimum-age protection.
- Preserve reparse-point, hard-link, canonical-path, and file-identity protections.
- Preserve handle-bound deletion.
- Preserve the prohibition against recursive deletion of arbitrary roots.
- Ensure execution is limited to the approved preview candidate set.
- Do not substitute newly discovered files after confirmation.
- Clearly disclose preview limits and exclusions.
- Report actual verified deletion counts and bytes, not estimates.
- Distinguish skipped, failed, and successfully deleted items.
- Do not increase privileges for temporary-file cleanup.

If a file class cannot be established as sufficiently safe for automated removal, exclude it.

If no useful eligibility policy can satisfy the project safety requirements, withhold automated deletion rather than broadening the allowlist without evidence.

### Regression tests

Use isolated temporary directories and synthetic files only.

Test:

- Eligible temporary files.
- Personal documents inside a temporary directory.
- Images and archives.
- Files with misleading temporary extensions.
- Unknown file classes.
- Redirected or unexpected temporary roots.
- Reparse points and junctions.
- Hard links.
- Candidate replaced between preview and execution.
- Newly created files after preview.
- Recent and locked files.
- Partial deletion failure.
- Accurate actual deletion statistics.
- Existing handle-bound identity protections remain passing.

Do not clean the real user's temporary directories.

## 8. Implementation constraints

Preserve the existing architecture and safety boundaries.

- No real SFC, DISM, or CHKDSK operations.
- No real Recycle Bin emptying.
- No deletion of actual user files.
- No real WinGet installation or update.
- No real antivirus actions or configuration changes.
- No forced termination of servicing or installer processes.
- No real startup registry modifications.
- No weakening of ACL, IPC, authentication, or native authorization protections.
- No arbitrary command execution.
- No kernel drivers.
- No installation or uninstallation of VERGIL.
- No release packaging.
- No Git commit, push, tag, or publication.
- No unrelated features or architectural redesign.
- No weakening of legitimate existing regression tests.

Prefer conservative, localized implementations.

Any withheld functionality must be accurately represented in the backend, frontend, and report.

## 9. Verification

Previous reported regression baseline:

- Managed xUnit: 282 passed.
- Native C++: 128 passed.
- PowerShell 7.5: 53 passed.
- Windows PowerShell 5.1: 53 passed.
- Frontend typecheck and production build: passed.

Run the full managed regression suite and applicable frontend validation.

Run native and PowerShell suites if affected.

Report exact commands, environment, passed/failed/skipped counts, warnings, and errors.

Identify suites not rerun.

Distinguish:

- Unit tests.
- Injected failure tests.
- Actual SQLite integration tests.
- Inert process integration tests.
- Actual Windows API verification.
- Unexecuted real-system acceptance tests.

Do not claim real-system safety based solely on mocked results.

## 10. Completion report

Provide a concise report in the conversation, not an additional repository document.

For each finding include:

- Root cause.
- Implemented correction.
- Changed files and exact source locations.
- New regression tests.
- Executed verification.
- Remaining limitations.
- Proposed implementation status.

For V-10, additionally provide the durable update state model, interruption boundaries, reconciliation mechanism, and conditions required to release incompatible-operation protection.

Explicitly identify any functionality withheld for safety.

Include final working-tree status and test results.

Do not declare independently verified or accepted status.

## 11. Stopping condition

Complete Task 011C only.

Leave all changes uncommitted.

Do not begin Task 011D.

Do not perform another comprehensive project audit.

Release decision remains NO-GO.

Proceed with implementation and reproducible regression testing.