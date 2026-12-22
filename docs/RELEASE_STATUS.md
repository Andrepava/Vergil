# Release evidence and Task 014

**Production release decision: NO-GO. Educational alpha distribution: owner-approved and [published on GitHub](https://github.com/Andrepava/Vergil/releases/tag/v0.1.0-alpha).** The unsigned `0.1.0-alpha` Windows 11 x64 candidate completed limited acceptance as documented in the [final acceptance report](reviews/014D-final-acceptance.md).

## From findings to consolidated source

The original independent audit at `3908abd` recommended withholding the ZIP. The subsequent assessment recorded 31 findings: 28 confirmed at source level, two conditional and one partially confirmed. The original plan grouped the work into security, reliability, maintenance, telemetry and deployment. The 011 series implemented corrections, including a separate 011F Recycle Bin outcome correction. The 012 series independently verified the consolidated baseline at `6abe53e` and supplied the IV findings addressed below. The earlier plan's “Task 013” acceptance label predates the 013 corrective series and the Task 014 gate. [Audit](audits/001_independent_audit_report.md) · [Assessment](audits/001_findings_assessment.md) · [Original plan](audits/001_remediation_plan.md) · [012F verification scope](prompts/codex/012F_integration_final_assessment.md)

| Consolidated work | Finding lineage and review material | Production commit |
| --- | --- | --- |
| 013A lifecycle and persistence | IV-012B-01 through 05 and IV-012F-01. Shutdown, clear ordering, startup state and reconciliation reads. [Scope](prompts/codex/013A_lifecycle_persistence_remediation.md) · [Review diff](../Vergil%20Review/VERGIL-013A-review.txt) | `aa87c2d` |
| 013B security and privilege | IV-012A-01 through 07. Token, filesystem, launcher and IPC boundaries. [Scope](prompts/codex/013B_security_privilege_remediation.md) · [Review diff](../Vergil%20Review/VERGIL-013B-review.txt) | `a303e72` |
| 013C and R1 maintenance and updates | IV-012C-01 through 10. Cleanup, servicing, Defender, WinGet and process-exit evidence. [Scope](prompts/codex/013C_maintenance_updates_remediation.md) · [R1 review](../Vergil%20Review/VERGIL-013C-R1-review.txt) | `93b94dd` |
| 013D and R1 hardware acquisition | IV-012D-01 through 05 and 11. Device attribution, storage, battery and persistent identity. [Scope](prompts/codex/013D_hardware_acquisition_identity_remediation.md) · [R1 review](../Vergil%20Review/VERGIL-013D-R1-review.txt) | `fe04bd4` |
| 013E and R1 diagnostics and presentation | IV-012D-06 through 10. SFC output, GPU series and registry observation. [Scope](prompts/codex/013E_diagnostics_presentation_remediation.md) · [R1 review](../Vergil%20Review/VERGIL-013E-R1-review.txt) | `2a46957` |
| 013F and R1 deployment and release integrity | IV-012E-01 through 09. Includes managed publishing, package inventory and notices, transaction recovery and modal ownership. R-013F-01 and R-013F-02 address interrupted shortcut writes and package cleanup. [Scope](prompts/codex/013F_deployment_release_remediation.md) · [R1 scope](prompts/codex/013F-R1_interrupted_write_cleanup_recovery.md) · [R1 review](../Vergil%20Review/VERGIL-013F-R1-review.txt) | `12e8edf` |

The commits establish consolidation. Archived patches preserve what was submitted for review. The tree contains the correction fixtures, but a patch or a prompt requesting a test supplies no execution result.

## Recorded verification and its limits

- The early hardware validation recorded 33/33 managed tests passing. The Task 010 snapshot recorded 167/167 managed tests, 49/49 native tests and 16/16 frontend assertions, plus a short standard-user observation on one hybrid laptop. These are measurements of those revisions. [Hardware validation](reviews/002_hardware_engine_validation.md) · [Task 010 snapshot](ARCHITECTURE-task-010.md)
- The 011E-R2 baseline reported 75 PowerShell cases passing on each of Windows PowerShell 5.1 and PowerShell 7, and 18 frontend tests. The 368 managed and 128 native passes were explicitly carried forward. The archive does not establish a cumulative passing count for the 013F-R1 consolidation. [011E-R2 baseline](prompts/antigravity/011E-R2_packaging_exit_code_recovery_identity.md)
- The 013F-R1 record explicitly carries forward sandbox restrictions on junctions, hard links and browser verification. The deployed scripts, security policies and modal behavior require controlled Windows acceptance. The 013G checks supply no build, test-suite, deployment or live hardware result. [013F-R1 verification boundaries](prompts/codex/013F-R1_interrupted_write_cleanup_recovery.md)

## Acceptance coverage not fully established

| Area | Broader acceptance requirements (see final report for completed cases) |
| --- | --- |
| Candidate identity and distribution | Identify the exact source SHA, version, embedded assembly revisions, archive digest and provenance. Reconcile the actual packaged dependency inventory and notices, MSVC toolchain, static runtime and redistribution eligibility. Exercise the unsigned candidate with antivirus and SmartScreen protections active. |
| Installation and recovery | Clean install, upgrade, interrupted installation, rollback, repeat recovery and uninstall on disposable Windows systems. Exercise real ACLs, ownership, junctions and hard links, interrupted writes, shortcut ownership, account-specific startup state and preservation of unrelated files and user data. Cover supported PowerShell hosts. |
| Privilege and servicing | Standard-user launch, rejection of an elevated desktop, consent, UAC denial and approval, read-only Advanced Monitoring and operation-scoped access. Observe detached SFC/DISM and restart reconciliation. |
| Hardware and diagnostics | Compare measurements against independent evidence on representative Intel, AMD and NVIDIA systems, hybrid and single-GPU machines, storage controllers and battery configurations. Record missing sensors, uncertain device identity and limited diagnostic coverage. |
| Operations and persistence | Verify selected temporary-file cleanup, native Recycle Bin confirmation and outcomes, active/passive Defender, selected WinGet install and interrupted-update recovery. Exercise persistence, clear/export, startup, tray, shutdown and restart with pending work. |
| UI and accessibility | Walk all seven sections in English and Italian in the installed WebView2 host. Verify nested modal ownership, keyboard focus, Escape, focus restoration and assistive-technology behavior in the live UI. |

Record each executed, blocked or unexecuted case against the specific candidate and environment. These are the broader acceptance requirements from earlier remediation records. Consult the final acceptance report for completed cases. Unexecuted cases remain unverified.
