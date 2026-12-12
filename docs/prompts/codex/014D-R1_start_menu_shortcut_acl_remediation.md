# TASK 014D-R1 — Start Menu Shortcut ACL Provisioning and Transactional Recovery

## ROLE

Act as a senior Windows security and deployment engineer specializing in PowerShell, NTFS security descriptors, filesystem integrity, atomic publication and transactional installation recovery.

## CONTEXT

Project: VERGIL
Version: 0.1.0-alpha
Target: Windows 11 x64
Baseline commit: `db62b7e4390b1811a64e27493900bcdd4ed37e11`

Task 014B completed with 850 successful automated checks and zero failures. Task 014C generated and verified the official release candidate.

During Task 014D, installation on a real Windows 11 machine exposed a confirmed deployment defect.

Finding identifier: `014D-F01`

Finding title: Start Menu shortcut ACL provisioning and rollback failure.

Severity: HIGH — functional release blocker.

The installer created the following shortcut:

`C:\ProgramData\Microsoft\Windows\Start Menu\Programs\VERGIL.lnk`

The newly created shortcut inherited an ACE granting the current Windows user the access mask `0x00010040`.

The strict ACL validator rejected this ACE under the ApplicationOwned scope.

Observed security descriptor properties:

- Owner: BUILTIN\Administrators
- AreAccessRulesProtected: False
- Offending ACE: inherited
- Offending principal: current Windows user
- Access mask: 0x00010040

The installer subsequently failed its pre-commit verification. Automatic rollback removed the newly installed payload but failed to reconcile the shortcut because the same ACL validator rejected it.

The durable transaction remained in the following state:

- Operation: Install
- Phase: StageMovedToTarget
- Committed: False
- ShellStarted: True
- HadPrevious: False
- Previous shortcut: absent
- Expected shortcut: present
- Actual shortcut bytes exactly matched the transaction journal.

The machine has since been recovered successfully through controlled archival of the verified shortcut followed by the unmodified installer's official `-RecoverOnly` operation.

Recovery result:

`RolledBackIncompleteFreshInstall`

Post-recovery verification confirmed the absence of the transaction journal, incomplete installation and canonical Start Menu shortcut.

Do not perform any further recovery operations on the host.

## ACTION

Implement a narrowly scoped remediation for finding 014D-F01.

Inspect the relevant code in:

- `scripts/Install-Vergil.ps1`
- `scripts/Uninstall-Vergil.ps1`
- Existing ACL and deployment regression tests.

Relevant baseline installer locations:

- `Sync-VergilTransactionShell`, particularly shortcut creation and atomic publication around lines 1427–1438.
- `Test-VergilStartMenuShortcutOwnership`, around lines 1457–1500.
- Final pre-commit verification around line 2647.
- Transaction recovery around lines 1949–2289.

Confirm the root cause against the actual implementation before modifying code.

Ensure that transaction-created shortcuts and temporary shortcut artifacts receive appropriate protected security descriptors and trusted ownership before publication.

Ensure that shortcut creation, replacement, verification and recovery remain consistent with the existing strict security policy.

Consider the actual NTFS security descriptor behavior of file creation, same-volume moves and atomic file replacement. Do not assume that destination ACLs are automatically inherited, preserved or replaced in every publication scenario.

Ensure that interruption or failure during shortcut creation, ACL provisioning or atomic publication does not introduce an unrecoverable transaction-owned artifact.

Inspect the corresponding uninstallation and rollback implementation. Modify it only where technically necessary to resolve the same defect or maintain consistent transactional behavior.

## GUARDRAILS

- Do not reopen previously completed audits.
- Do not perform unrelated refactoring.
- Do not weaken the strict ACL or trusted-principal policies.
- Do not whitelist the current Windows user as a trusted principal.
- Do not introduce exceptions permitting forbidden write or deletion rights.
- Do not modify the Windows Start Menu parent directory ACL.
- Do not disable antivirus or Windows security protections.
- Do not remove or bypass Start Menu shortcut functionality.
- Do not use SkipStartMenuShortcut as a remediation.
- Do not weaken ownership, reparse-point, hard-link, content integrity or transaction identity checks.
- Do not manually modify the host deployment state.
- Do not install or uninstall VERGIL on the host.
- Do not modify the official baseline release archive or the extracted acceptance candidate.
- Do not modify user data.
- Do not commit, push or generate a new release package.

## REGRESSION REQUIREMENTS

Add focused regression coverage for the confirmed defect, including:

1. Shortcut creation beneath a parent directory with inherited ACLs incompatible with the ApplicationOwned policy.
2. Trusted ownership and protected ACL provisioning of transaction-created shortcut artifacts.
3. Successful strict ACL validation after atomic publication.
4. Replacement of an existing verified shortcut, accounting for NTFS replacement semantics.
5. Rollback and recovery following interruption during shortcut handling.
6. Rejection and preservation of unrelated or externally modified shortcuts.
7. Consistency with the uninstallation and recovery flows.

Tests must exercise real NTFS ACL behavior where required.

Tests that bypass ACL hardening or strict ACL validation must not be presented as evidence that the defect has been resolved.

Execute relevant non-destructive tests where the environment permits. If the sandbox cannot exercise the required Windows security behavior, explicitly report the limitation and provide exact PowerShell commands for independent execution on Windows.

## EXECUTION AND DELIVERABLES

Provide a structured implementation report containing:

1. Confirmed root cause.
2. Files modified.
3. Exact implementation changes and rationale.
4. Security invariants preserved.
5. Transactional behavior after remediation.
6. Regression tests added or updated.
7. Actual test results, including failures and environmental limitations.
8. Remaining Windows acceptance checks.
9. Any unresolved concerns.

Keep the implementation focused exclusively on finding 014D-F01.

Stop after implementation and reporting. Leave changes uncommitted for independent code review.