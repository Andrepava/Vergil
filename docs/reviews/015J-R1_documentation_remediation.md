# 015J-R1 — Documentation remediation for independent review

**26 December 2026 · main · baseline `10780313d4e3cba9aa15153832c4b1b5cae4e4ee`**

The [release record](../RELEASE_STATUS.md) distinguishes the published 0.1.0-alpha from the unpublished 0.1.1-alpha. The owner reported partial manual functional acceptance of 015I after the 015J audit. The original audit and packaging records correctly preserve the earlier pending status. Production remains NO-GO.

Scope follows `docs/prompts/codex/015J-R1_documentation_remediation.md` and `docs/audits/015J_documentation_consistency_audit.md`. This is the author's handoff. Independent review is outstanding.

## Finding disposition

| ID | Status | Change or remaining limit |
| --- | --- | --- |
| J-01 | Addressed | [README](../../README.md), [index](../README.md), [build guide](../BUILD_AND_DEPLOYMENT.md) and release record separate the publication tag, original installer, distribution wrapper and three same-name 0.1.1-alpha ZIPs. |
| J-02 | Addressed | Both guides describe WAL and schema 9. [V-30.2](../../tests/PowerShell/DeploymentReleaseIntegrity011E.Tests.ps1) reads the [store constant](../../src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs) and checks both guides for agreement and conflicting schema labels. Existing deployment, network and notice checks remain in place. |
| J-03 | Addressed in documentation | The release record attributes 26 December observations only to 015I. The earlier ACL symptom did not recur. Root cause, live integrity-block and reboot paths, and antivirus compatibility without temporary exceptions remain open. |
| J-04 | Addressed | [Operations](../OPERATIONS.md) covers selection, isolated retry authorization, sequential dispatch, withheld items, restart guidance and boot evidence. Descriptions of implementation do not count as live results. |
| J-05 | Addressed for the inspected build | [Notices](../../THIRD_PARTY_NOTICES.md) separate NuGet inputs from the two hosts' published files. Desktop EventLog, PerformanceCounter and CodeDom use 10.0.16. Elevated CodeDom uses 10.0.2. Verify again on the next archive. |
| J-06 | Addressed in source | The notice embeds the exact [MIT license](../../LICENSE). The extraction fixture checks the text and rejects the previous sibling dependency. No layout change. |
| J-07 | Gap documented | The release history identifies the partial 015D submission and missing 015D-R1 and 015E-B records. No task ID was inferred for the native regression commit. |
| J-08 | Gap documented | Historical counts are attributed to prompts or the 014D report. Missing 014 inputs and the absence of an evidenced final 015H-R1 suite total remain explicit. |
| J-09 | Addressed | The build guide describes the isolated local clone, clean revision, preserved primary checkout, artifact destinations and verification before cleanup. |
| J-10 | Addressed in source | The [packager](../../scripts/package-alpha-release.ps1) emits three-backtick Markdown fences around each command. The only other template change describes the embedded license. |
| J-11 | Deferred | Workspace map corrections remain in 015J. |
| J-12 | Deferred | The historical dashboard v01 placeholder remains unresolved. The index retains its screenshot reference. |
| J-13 | Gap documented | The release history identifies conversational deliverables, coordinator-held reports and missing raw evidence. Availability outside the inspected records remains unknown. |
| J-14 | Reported, owner decision pending | See the publication review below. All pre-existing prompt and review text is preserved. |
| J-15 | Deferred | Design duplication and broader index reorganization remain unchanged. |

## Publication review and local records

**Owner approval is needed before exposing machine-specific records.** The following references identify where to review the originals without copying the profile name into this report.

- Tracked 015H lines 52–53 and 67, and 015H-R1 line 33 under `docs/prompts/codex/`, contain user-profile and workspace paths. Both timestamped 015H review diffs reproduce paths in their prompt sections. The local 015G, 015I, 015J and 015J-R1 prompts also include absolute paths. The cumulative diff includes the verbatim R1 prompt and must receive the same review.
- The [hardware report](002_hardware_engine_validation.md), [004B prompt](../prompts/antigravity/004b_hardware_audit.md), [Task 010 snapshot](../ARCHITECTURE-task-010.md) and [015A investigation](../prompts/codex/015A_winget_process_observation_investigation.md) describe hardware, OS or installed software. Review screenshots and any raw diagnostics separately before sharing. The 014D report and 015F/H prompts describe antivirus events and exception history. Preserve the compatibility limitation in public release guidance.
- Keep raw packaging logs, local inventories, backup data, shortcut evidence and diagnostics in their designated owner archive. A targeted text scan found profile references as well as demo paths, fixture identifiers and test email addresses. No private key header or common GitHub/AWS credential pattern was identified by that scan. This provides no comprehensive secret or image clearance.

**Recommended disposition.** Retain all nine pre-existing untracked files where found. Keep the 015E-A, 015G and 015I prompts as historical inputs. Preserve the 015J audit and its linked 015J prompt together. Keep the 015D and first 015H review diffs as intermediate submissions and 015F-R1 and 015H-R1 as subsequent review evidence. Consider these records for separate archival review after the owner decides public suitability. Retain the new R1 prompt, this report and the cumulative diff for independent review. No original requires rewriting.

## Validation scope

| Check | Windows PowerShell 5.1.26100.10248 | PowerShell 7.5.0 |
| --- | --- | --- |
| `V-30.*` version and documentation | 2 passed | 2 passed |
| `013F Distributed *` extracted notices and deployment scripts | 2 passed | 2 passed |
| `V-01.4 *` archive integrity including negative cases | 1 passed | 1 passed |
| Release-note template expansion in memory | Three complete command blocks parsed | Three complete command blocks parsed and rendered as Markdown |

The selected cases in `tests/PowerShell/DeploymentReleaseIntegrity011E.Tests.ps1` ran with `-CasePattern` and zero failures. Rejected modified, injected and missing fixture entries were expected. The template check parsed the command examples without executing them. No production application changes, full regression runs, installation, candidate generation or live acceptance were performed by R1.

Compared release hashes with local ZIPs, checked both host dependency manifests and frontend lockfile against the inventory, and checked schema and WinGet claims against committed source. Internal Markdown destinations and formatting were checked locally. External publication and antivirus state were outside this verification.

## Decision requested

Please independently review `Vergil Review/VERGIL-015J-R1-review.txt` against the stated baseline before any commit. It includes the eight tracked changes and the new R1 prompt and report. It excludes itself and all earlier untracked records.

**Publication remains pending.** Resolve the disclosure decision, review and commit the remediation before producing any replacement candidate. The existing ZIP still contains the original notices and notes. Verify the new package, redistribution evidence and release instructions against its exact revision. Record the owner's acceptance decision, outstanding cases and any deferrals against that archive before publication.
