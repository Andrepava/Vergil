# Release evidence and acceptance

**27 December 2026 — GO for educational alpha distribution.** [0.1.1-alpha](https://github.com/Andrepava/Vergil/releases/tag/v0.1.1-alpha) is published. Final packaging and owner acceptance passed for the approved unsigned Windows 11 x64 candidate. See the [015L final acceptance report](reviews/015L_final_release_acceptance.md). Production use remains NO-GO.

## Which archive was tested?

The version and filename alone cannot identify a build. Match the complete source commit and SHA-256 with the intended archive through a trusted channel. All listed 0.1.1-alpha ZIPs are named `VERGIL-0.1.1-alpha-win-x64.zip`.

| Installer ZIP | Source commit | SHA-256 |
| --- | --- | --- |
| 0.1.0-alpha · 014D | `3a502f6c6621bcb9b89de961b560f9e656eb5a10` | `5cb3e2f8c0d563214d9e0e8d962632aad633c2103d4f8e9751960bc7157b80bc` |
| 0.1.1-alpha · earlier primary staging output | `daae17857db54c63cf07182cc80d6e1232b349dc` | `60d05d98cee168e8bae184fbbe6494c84281c773be17b7ed5579888f14ce3858` |
| 0.1.1-alpha · 015G | `8448ebc348a97ad21406be1742672c3dcddc8721` | `9f5692606acc73ffc2f37d6519550c477bfcacce1c7911f5759684eab5eac44b` |
| 0.1.1-alpha · 015I (historical) | `10780313d4e3cba9aa15153832c4b1b5cae4e4ee` | `4c0ae6cfbcd8b648cfd670d0dc438608826a05f0d185f88fe8ca8b24890775af` |
| **0.1.1-alpha · Final published release (015K/015L)** | `13db7e2ec70da9d34ef7f66624778a7ed82f0f77` | `d2d45582c5239775853ae15afecaecbcf4ac664980a81a96a8fe523722355930` |

The [014D report](reviews/014D-final-acceptance.md) covers the original installer. The local publication tag `v0.1.0-alpha` points to `684ef8107ffed43b2cf61d7363aeeabbbba77e8d` after documentation and licensing changes. The outer `VERGIL-0.1.0-alpha-win-x64-distribution.zip` has SHA-256 `7e8e9c9d8cc386a88a849a9c1d4c274d875d9b8474baa6d95862e81b7cbef3c1`.

## Historical 015I evidence and open cases

**Packaging and integrity passed.** The 015I records identify a clean clone of `main`, unsigned `win-x64`, built at `2026-12-26T14:51:12.3526183Z`. The ZIP contains 775 manifest entries plus `SHA256SUMS.txt` (776 files). The manifest digest is `9afe383e236f78cd97754895f6713a765df800ec7314faa2cf8dfcacf6f55db8`.

The owner archive holds the ZIP and sidecars under `candidates/VERGIL-candidate-1078031-20261226-155048/`, the extracted payload under `acceptance/VERGIL-acceptance-1078031-20261226-155048/` and the run records under `diagnostic-evidence/VERGIL-015I-1078031-20261226-155048/`. See `preflight.json`, `packaging.log`, `archive-verification.json`, `verification.json` and `final-status.json`. These local records describe packaging only. The pending status recorded then predates the following owner observations.

**Partial manual functional acceptance — owner observations, 26 December 2026, 015I only**

| Area | Observed result and limits |
| --- | --- |
| Existing installation | Upgrade passed. The previous Start Menu ACL anomaly did not recur. Its root cause remains open. |
| Desktop and data | Standard-user startup and preservation of historical data passed. |
| WinGet | Scanning, actionability, simplified historical outcomes and isolated retry review passed. Review alone establishes no retry execution or installation result. |
| Temporary-file cleanup | Passed. The selected eligible test file was deleted. The protected VERGIL-prefixed test file and unselected diagnostic log remained. Filesystem verification agreed with the activity log. |
| Unexercised paths | Live reproduction of an integrity block, restart and post-restart behavior were not exercised. Recycle Bin and elevated servicing were not newly exercised. |
| Endpoint protection | Antivirus compatibility without temporary exceptions is deferred. |

**Earlier observations.** The [015F baseline](prompts/codex/015F_winget_process_snapshot_race_and_recovery_policy_remediation.md) reports a renewed antivirus detection and an owner-configured exception on the earlier build. The 014D targeted scan applies only to its recorded environment. The [015H baseline](prompts/codex/015H_restart_notification_and_update_actionability.md) reports a 015G batch of 17 packages with nine verified, four failed, one ignored and three inconclusive, plus controlled recovery after verified reboot. That batch did not establish live restart disposition coverage. No present exception state or general antivirus compatibility is inferred.

**Historical 015I publication gate.** Independent review and commit of the documentation and packaging metadata must precede any new candidate. The existing 015I ZIP retains its original notes and notices. Verify a later archive against its own source, hashes, extracted notices and rendered instructions. Record its own acceptance scope and any owner-approved deferrals before publication. No 015I result transfers automatically.

## From findings to consolidated source

The original independent audit at `3908abd` recommended withholding the ZIP. The subsequent assessment recorded 31 findings: 28 confirmed at source level, two conditional and one partially confirmed. The original plan grouped the work into security, reliability, maintenance, telemetry and deployment. The 011 series implemented corrections, including a separate 011F Recycle Bin outcome correction. The 012 prompts identify `6abe53e` as the verification baseline. Later correction records reference the IV findings below. The earlier plan's “Task 013” acceptance label predates the 013 corrective series and the Task 014 gate. [Audit](audits/001_independent_audit_report.md) · [Assessment](audits/001_findings_assessment.md) · [Original plan](audits/001_remediation_plan.md) · [012F verification scope](prompts/codex/012F_integration_final_assessment.md)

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

## Historical evidence and archival gaps

| Stage | Available evidence | Limit |
| --- | --- | --- |
| 011C and 012 | The [011C-R1](prompts/antigravity/011C-R1_targeted_maintenance_safety_corrections.md) and [R2](prompts/antigravity/011C-R2_functional_restoration.md) prompts requested conversational reporting. [012F](prompts/codex/012F_integration_final_assessment.md) attributes 42 earlier findings to coordinator-held reports and forbids saving its report in the repository. | Separate 011C-R1/R2 diffs and full 012 reports were not located here. External retention is unverified. |
| 014 | [014D-R1](prompts/codex/014D-R1_start_menu_shortcut_acl_remediation.md) reports 850 successful 014B checks and a 014C candidate. The [R1 submission](../Vergil%20Review/VERGIL-014D-R1-review.txt) starts at `db62b7e`. [014D](reviews/014D-final-acceptance.md) records 488 managed, 27 frontend, one browser and two dashboard passes for `3a502f6`. | Separate 014B, 014C and base 014D prompts were not located. The earlier total cannot be assigned to the final installer. |
| 015A–C | [Investigation](prompts/codex/015A_winget_process_observation_investigation.md), [diagnostic request](prompts/codex/015B_native_process_observation_diagnostics.md) and [015C summary](prompts/codex/015C_winget_process_observation_remediation.md) describe 113 observations across 30 processes. `a4b4bc1` implements termination checks. | Raw observations and the returned diagnostic script were not found in the repository. A 015C review snapshot survives in the owner's deferred evidence folder. |
| 015D–E | [015D](prompts/codex/015D_winget_batch_execution_and_restart_management.md) precedes consolidation at `b93a7f1`. Its local review snapshot omits the SQLite store and one test file. Five of 11 destination blob prefixes differ. `82b0964` prepares 0.1.1-alpha. | 015F names 015D-R1 persistence and an 015E-B reliability requirement. Separate prompts and reviews for those IDs were not located. `daae178` isolates a native process regression. Its exact task attribution remains unverified. |
| 015F–I | [015F-R1](prompts/codex/015F-R1_temporal_lineage_filtering_verification.md) and 015F were consolidated at `8448ebc` for 015G. [015H-R1](prompts/codex/015H-R1_restart_guidance_and_outcome_cache_verification.md) and 015H were consolidated at `1078031` for 015I. | The 015D, F, F-R1, H and H-R1 prompts respectively report 515, 549, 567, 582 and 591 managed or automated passes at earlier stages. H-R1 also reports 35 frontend passes **before** its review. No final H-R1 suite total follows from 015I integrity checks. |

Missing local records do not establish that work was skipped. Preserve original submissions and link additional evidence only when its identity and scope are known.

## Broader acceptance coverage

| Area | Remaining coverage to evaluate per candidate |
| --- | --- |
| Candidate identity and distribution | Identify the exact source SHA, version, embedded assembly revisions, archive digest and provenance. Reconcile the actual packaged dependency inventory and notices, MSVC toolchain, static runtime and redistribution eligibility. Exercise the unsigned candidate with antivirus and SmartScreen protections active. |
| Installation and recovery | Clean install, upgrade, interrupted installation, rollback, repeat recovery and uninstall on disposable Windows systems. Exercise real ACLs, ownership, junctions and hard links, interrupted writes, shortcut ownership, account-specific startup state and preservation of unrelated files and user data. Cover supported PowerShell hosts. |
| Privilege and servicing | Standard-user launch, rejection of an elevated desktop, consent, UAC denial and approval, read-only Advanced Monitoring and operation-scoped access. Observe detached SFC/DISM and restart reconciliation. |
| Hardware and diagnostics | Compare measurements against independent evidence on representative Intel, AMD and NVIDIA systems, hybrid and single-GPU machines, storage controllers and battery configurations. Record missing sensors, uncertain device identity and limited diagnostic coverage. |
| Operations and persistence | Verify selected temporary-file cleanup, native Recycle Bin confirmation and outcomes, active/passive Defender, selected WinGet install and interrupted-update recovery. Exercise persistence, clear/export, startup, tray, shutdown and restart with pending work. |
| UI and accessibility | Walk all seven sections in English and Italian in the installed WebView2 host. Verify nested modal ownership, keyboard focus, Escape, focus restoration and assistive-technology behavior in the live UI. |

Record executed, blocked and unexecuted cases against the specific candidate and environment. Use the 015I observations for that historical ZIP, the [014D report](reviews/014D-final-acceptance.md) for 0.1.0-alpha, and the [015L report](reviews/015L_final_release_acceptance.md) for the published 0.1.1-alpha. Cases outside the recorded acceptance scope remain unverified.
