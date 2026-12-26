# VERGIL 015J — Documentation consistency audit [Sanitized public derivative - 015J-R2]

**26 December 2026 · main · `10780313d4e3cba9aa15153832c4b1b5cae4e4ee` · Windows x64 · 0.1.1-alpha**

**015I packaging passed. Manual functional acceptance is in progress and remains pending.** The educational publication decision recorded for 0.1.0-alpha covers a different binary. Production remains NO-GO. This audit makes no new release decision.

The most consequential risk is selecting an older archive or applying its acceptance results to the current build. Three ZIPs have the same 0.1.1-alpha filename. The README and operations guide also describe the previous SQLite schema, and a documentation test enforces that obsolete value.

## Basis and limits

- [Archived instructions](../prompts/codex/015J_documentation_consistency_audit.md). The initial branch, HEAD and version matched the requested baseline. Both index and tracked worktree matched HEAD. Local `origin/main` pointed at `8448ebc`. No fetch or remote publication check was performed.
- Examined the README, notices, current guides, dated requirements and workflow, design references, original audit trilogy, four narrative reviews and prompt archive. HEAD contains 114 Markdown files, including 104 under `docs/`. The 75 tracked prompts comprise 13 design, 35 Antigravity and 27 Codex prompts, excluding the index. Also examined the seven local records listed below.
- Checked local inline Markdown destinations against the case-sensitive Git tree, decoding escaped paths and allowing tracked directories. Examined historical references, patch headers, appended tests, commit changes, version metadata, source and deployment scripts. Indexed all 31 tracked review files and four local review files. Compared selected closing revisions with Git blobs. Coverage of historical patches focused on provenance and scope.
- Read existing release metadata, selected extracted package files and diagnostic records. Recomputed the ZIP digests below and the 015I manifest digest. File counts and per-file verification outcomes come from the retained checks. No application, deployment, maintenance, build, packaging or test suite ran. No installed state, live database, backup contents or antivirus configuration was inspected.
- Paths below are repository-relative unless qualified. **Map** means `VERGIL-WORKSPACE-MAP.md`. **Archive** means `ARCHIVE_ROOT`. **I** denotes `diagnostic-evidence/VERGIL-015I-1078031-20261226-155048/` there, **G** denotes `diagnostic-evidence/VERGIL-015G-8448ebc-20261225-174502/`, and **Payload** denotes `acceptance/VERGIL-acceptance-1078031-20261226-155048/`. Task IDs used as prompt references identify the unique file with that prefix in `docs/prompts/codex/`, unless otherwise specified.

## Candidate evidence

| Version and context | Source | Location of ZIP | Recomputed SHA-256 |
| --- | --- | --- | --- |
| 0.1.0-alpha, 014D installer | `3a502f6` | `release/` and Archive `distribution/VERGIL-public-0.1.0-alpha/` | `5cb3e2f8c0d563214d9e0e8d962632aad633c2103d4f8e9751960bc7157b80bc` |
| 0.1.1-alpha, earlier staging | `daae178` | `release/` | `60d05d98cee168e8bae184fbbe6494c84281c773be17b7ed5579888f14ce3858` |
| 0.1.1-alpha, 015G | `8448ebc` | Archive `candidates/VERGIL-candidate-8448ebc-20261225-174502/` | `9f5692606acc73ffc2f37d6519550c477bfcacce1c7911f5759684eab5eac44b` |
| **0.1.1-alpha, 015I** | **`1078031`** | Archive `candidates/VERGIL-candidate-1078031-20261226-155048/` | `4c0ae6cfbcd8b648cfd670d0dc438608826a05f0d185f88fe8ca8b24890775af` |

The installer name is `VERGIL-<version>-win-x64.zip`. Each row agrees with the adjacent provenance. The first digest applies to the inner installer, distinct from the distribution wrapper. The local tag `v0.1.0-alpha` resolves to `684ef81`. The diff from `3a502f6` through that tag and `dd18909` contains only documentation and licensing changes. The 014D report in the public folder matches the tracked report byte for byte.

**015I verification.** I `preflight.json`, `packaging-exit.txt`, `packaging.log` (last section), `archive-verification.json`, `verification.json` and `final-status.json` document a clean temporary clone, exit 0, unsigned `win-x64`, 775 manifest entries and 776 ZIP/extracted files including the manifest. Payload `SHA256SUMS.txt` hashes to `9afe383e236f78cd97754895f6713a765df800ec7314faa2cf8dfcacf6f55db8`. The ZIP checksum sidecar also agrees. The recorded 12 changed and 763 unchanged manifest entries relative to 015G sum to 775. The results list a temporary-path warning, blocked esbuild postinstall, Vite chunk size and unsigned status. The heuristic scan's two matches were attributed to locale data. This supports package integrity within the recorded checks. It establishes neither publisher identity nor antivirus clearance. The record says `functionalAcceptance: pending` and `installedByTask: false`.

## Findings

P1 affects candidate selection, acceptance interpretation or the data contract. P2 affects operational guidance, publication evidence or reproducibility. P3 affects navigation or archival clarity. A confirmed gap describes the material available here. It does not establish that work was skipped.

### Confirmed defects and evidence gaps

#### J-01 · P1 · Release status and candidate identity

**Where.** `README.md:3,12`, `docs/README.md:3,10`, `docs/RELEASE_STATUS.md:1–7,26–37`, `docs/BUILD_AND_DEPLOYMENT.md:3,28–48`.

**Evidence and impact.** The linked publication is explicitly 0.1.0-alpha. The build guide calls “the candidate” published, then defaults to 0.1.1-alpha and shows a local ZIP that currently identifies `daae178`. The tracked status guide ends at 014. Managed project versions, `src/vergil-ui/package.json:4`, `package-lock.json:3,9`, `src/Vergil.Launcher/Vergil.Launcher.rc:7–8,29` and `scripts/package-alpha-release.ps1:22` agree on the new version. See the four distinct identities above. The publication link itself is consistent with the older release.

**Recommendation.** Separate the published distribution, development version and active acceptance candidate in all four entry points. Identify 015I by full source SHA, ZIP digest and pending gate. Label local staging examples as build-specific. Keep the 014D decision attached to its original installer.

#### J-02 · P1 · SQLite schema and validation

**Where.** `README.md:9–10`, `docs/OPERATIONS.md:36`, `tests/PowerShell/DeploymentReleaseIntegrity011E.Tests.ps1:798–805`.

**Evidence and impact.** Both guides say schema 8. V-30.2 explicitly requires the v8 wording at line 804. `src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs:25,633–676` declares 9. The v8 step preserves deletion metric availability. The v9 step adds nullable `restart_disposition` to `security_update_runs` and `software_update_operations`. Commit `b93a7f1` introduced the change. The 015F prompt, lines 16–21, also reports an earlier live 8→9 migration. A documentation-only version correction would conflict with the fixture.

**Recommendation.** Describe WAL separately from schema version and explain 7→8→9. In a coordinated change, have the fixture compare current documentation with the authoritative version. Preserve `docs/reviews/013G_documentation_review.md:31,80` as accurate period evidence.

#### J-03 · P1 · Acceptance and antivirus evidence

**Where.** `docs/RELEASE_STATUS.md:3,28–37`, `docs/reviews/014D-final-acceptance.md:45–75`, 015F prompt lines 53–67, 015H prompt lines 2–7, I `verification.json` (final fields).

**Evidence and impact.** The December 22 observation applied to 014D and explicitly disclaimed future compatibility. The later 015F baseline reports a repeat detection and an owner-configured exception. The 015H baseline still leaves compatibility without temporary exceptions open. Its 015G batch processed 17 packages, with 9 verified, 4 failed, 1 ignored and 3 inconclusive. It did not establish live restart coverage. Neither these limitations nor the new gate is visible in the current release summary. No observation here establishes the present exception state.

**Recommendation.** Add a dated candidate-by-candidate limitations record. Carry forward unresolved antivirus compatibility and restart coverage. Distinguish owner observations, packaging checks and new manual results. Leave 015I pending and retain the original 014D verdict.

#### J-04 · P2 · WinGet operating instructions

**Where.** `README.md:5`, `docs/OPERATIONS.md:30,39,49–51`.

**Evidence and impact.** Individual selection remains accurate, but the guide stops at generic recovery advice. `src/Vergil.Core/Security/SecurityUpdateContracts.cs:313,440–441` limits batches to 1–20. `src/vergil-ui/src/utils/winGetSelection.ts:8–23` distinguishes offered, actionable, excluded, blocked and retryable items. `src/Vergil.Infrastructure/Security/SecurityUpdateService.cs:1372–1382,1830–1832,3134–3167` implements sequential execution, recovery evidence and separate outcomes including withheld packages. `src/vergil-ui/src/pages/SecurityPage.tsx:262–276,590–606,1394–1419` conditions manual restart advice and exposes post-reboot checks.

**Recommendation.** Explain selection limits, verified versus inconclusive results, withheld versus failed items, and separately authorized retries. Distinguish deferred, prerequisite and installer-initiated restarts from reboot evidence needed for recovery. Describe waiting for active installers and rechecking after reboot. Avoid implying that VERGIL automatically restarts Windows.

#### J-05 · P2 · Distributed component inventory

**Where.** `THIRD_PARTY_NOTICES.md:7–22` and Payload copy, `src/Vergil.Infrastructure/Vergil.Infrastructure.csproj:20–22`, Payload `RELEASE_PROVENANCE.json` under `dependencies.nugetDirect`.

**Evidence and impact.** The inventory labels EventLog and PerformanceCounter 10.0.15 and CodeDom 10.0.2. The first pair matches the project pins. Payload `Desktop/Vergil.Desktop.deps.json:752,842–865` places all three under the WindowsDesktop 10.0.16 runtime pack. Their desktop DLL ProductVersion fields start with 10.0.16. `Elevated/Vergil.Elevated.deps.json:759–769` and its CodeDom DLL confirm 10.0.2 there. One “resolved version” column conflates dependency inputs and shipped files.

**Recommendation.** Record direct package constraints and published runtime components separately by host. Reconcile both dependency manifests with binary metadata before distribution. This establishes an inventory mismatch only.

#### J-06 · P2 · Package-local license link

**Where.** Payload `THIRD_PARTY_NOTICES.md:3`, `scripts/package-alpha-release.ps1:1284,1399–1418`, `docs/reviews/014D-final-acceptance.md:77–79`.

**Evidence and impact.** The relative MIT link resolves in the repository and the older public wrapper. The 015I root has two directories and six files, with no sibling `LICENSE`. The unchanged notice therefore has a broken link in the extracted candidate. The historical public wrapper includes its own license.

**Recommendation.** Decide which distribution layer provides the project license and make links resolve in every intended reading context. Check staged links alongside inventory in future packaging. Preserve the existing candidate unchanged. No legal determination is made here.

#### J-07 · P2 · Missing task references and partial review coverage

**Where.** 015F prompt lines 192 and 234–235, `Vergil Review/VERGIL-015D-review.txt:1–30,298–299,1687`, `docs/prompts/codex/`, `Vergil Review/`.

**Evidence and impact.** The prompt explicitly names 015D-R1 SQLite persistence and an 015E-B reliability requirement. Neither has a separately identifiable prompt or review in these directories or the reachable Git path history. The 015D snapshot has 11 diff blocks plus the browser fixture. Compared with `b93a7f1`, it omits the SQLite store and `tests/Vergil.Tests/MaintenanceAndUpdates011CTests.cs`. Five of its 11 destination blob prefixes differ, including `SecurityUpdateService.cs` (`f184b2b` versus `e4022a1`). The added fixture text matches. Commit `daae178` isolates a native process regression, but the commit message supplies no task ID.

**Recommendation.** Preserve 015D as an intermediate submission. Seek original 015D-R1 and 015E-B records or index their absence. Link the confirmed SQLite change to `b93a7f1`. Mark the precise scope of 015E-B and its possible association with `daae178` unverified until supported.

#### J-08 · P2 · Historical validation provenance

**Where.** `docs/prompts/codex/014D-R1_start_menu_shortcut_acl_remediation.md:10–16`, `docs/reviews/014D-final-acceptance.md:3–36`, 015D line 19, 015F lines 8–12, 015F-R1 line 5, 015H line 3, 015H-R1 line 3, `docs/RELEASE_STATUS.md:18–24`.

**Evidence and impact.** 014D-R1 names 014B (850 checks) and 014C (candidate generation). No matching 014B, 014C or base 014D prompts were found. Archive `candidates/VERGIL-candidate-db62b7e-20261212-173406/` contains a candidate for the R1 baseline. The final report instead identifies `3a502f6` and records 488 managed, 27 frontend, one browser and two dashboard passes. Those are different scopes. Later prompts report 515, 549, 567, 582 and 591 managed or automated passes at successive stages, plus 35 frontend passes at the pre-R1 015H stage. Neither a request nor a patch supplies the underlying execution logs. The 015I record verifies packaging and contains no final 015H-R1 suite total.

**Recommendation.** Index original run evidence by revision, suite, environment and scope if available. Label unsupported totals as reported baselines. Do not sum them, carry them forward to HEAD or infer a failed run. Reference the final 014D report separately from its missing task inputs.

#### J-09 · P2 · Packaging procedure and evidence retention

**Where.** `docs/BUILD_AND_DEPLOYMENT.md:26–43`, `scripts/package-alpha-release.ps1:718–729`, 015G lines 126–146, 015I lines 16–30, I `preflight.json` and `final-status.json`.

**Evidence and impact.** The standard instructions correctly require a clean checkout. Running them in the primary tree with the preserved untracked records would fail that gate. The approved isolated-checkout procedure and archive destinations are absent from the guide and reside in local prompts. The 015I preflight records both the untracked primary files and clean clone. Clean provenance is consistent with those facts.

**Recommendation.** Add a workspace-specific reference explaining how to identify the approved clean commit, retain existing artifacts, distinguish staging from candidate storage and associate evidence with the ZIP. Keep the clean-tree check. Treat old task authorizations as historical.

#### J-10 · P3 · Generated release-note formatting

**Where.** `scripts/package-alpha-release.ps1:1429–1431,1439–1441,1447–1449`, Payload `RELEASE_NOTES.md:30–32,40–42,48–50`.

**Evidence and impact.** Four source backticks in the interpolated PowerShell string become two in each generated delimiter. These fail to form Markdown fenced blocks, obscuring the boundary between the language label and commands, including optional local data removal.

**Recommendation.** Emit valid fences and inspect the rendered notes in a future packaging check. Keep removal clearly separate from standard uninstall.

#### J-11 · P3 · Workspace map accuracy and navigation

**Where.** Map lines 16, 78, 185, 510, 514 and 563–595. Compare `docs/README.md:13–26`.

**Evidence and impact.** The map points to nonexistent Section 8 for uncertainties. They are in Section 6. The tree capitalizes `004B_hardware_audit.md` where Git stores `004b_hardware_audit.md`. The frontend summary says TypeScript 5.8. The declared range starts at `^5.8.3`, but `src/vergil-ui/package-lock.json:1779–1780` resolves 5.9.3 even at `daae178`. The map groups safety guardrails with authoritative documentation while the index designates the original planning documents historical.

**Recommendation.** Correct the section and filename in a new map revision, distinguish declared ranges from locked versions and identify which references govern current behavior. Retain the dated snapshot.

#### J-12 · P3 · Historical design asset

**Where.** `docs/design/dashboard/v01/code.html:58,75`, `docs/README.md:28`, `docs/reviews/013G_documentation_review.md` G-14.

**Evidence and impact.** Both local references to `sanitized-external-logo-placeholder.png` are unresolved. This is an already disclosed defect of the historical HTML export. The dashboard screenshot exists. No current application resource failure follows from this observation.

**Recommendation.** Keep the screenshot as the viewing reference and preserve the original export. Carry the limitation into any future gallery.

### Unverified questions

#### J-13 · P2 · Availability of independent review outputs

**Where.** `docs/prompts/codex/012F_integration_final_assessment.md:41–58,157–161`, `docs/RELEASE_STATUS.md:7–18`, Antigravity 011C-R1 lines 296–308 and 011C-R2 lines 270–284, 015B “Deliverable”, 015C lines 11–35.

**Evidence and impact.** 012F attributes 42 earlier findings to coordinator-held reports and forbids writing its own report to the repository. The correction table maps their IDs and the integration finding. Standalone 011C-R1/R2 diffs are absent between the base and R3 snapshots, but the prompts requested conversational reporting. 015B requested a returned script. 015C summarizes 113 observations across 30 processes without the raw capture in the reviewed records. Whether those originals survive elsewhere is unknown.

**Recommendation.** Add custodial references or explicit “conversation only / unavailable” entries if ownership can be established. Do not reconstruct original prompts, presume missing review work or treat these absences as violations.

#### J-14 · P2 · Publication review of machine-specific paths

**Where.** `docs/prompts/README.md:10–18`, 015G lines 35–55, 015H lines 52–53, 015H-R1 line 33, 015I line 9, 015J line 11, and the 015H and R1 review files at lines 1600–1601 and 1882 respectively.

**Evidence and impact.** User-profile paths occur in committed prompt text and are repeated in local review artifacts. The archive calls for both verbatim preservation and exclusion of private details. The paths are confirmed. Their sensitivity, publication approval and external exposure are unverified. A profile path alone is no evidence of credential leakage.

**Recommendation.** Review public suitability before any future publication. Preserve originals and record any separately approved public treatment without silently rewriting the historical inputs.

### Optional improvements

#### J-15 · P3 · Duplicate design material and archive navigation

**Where.** `stitch/`, `docs/design/`, `docs/README.md:21–28`, `docs/prompts/README.md:3,42–58`, `Vergil Review/VERGIL-013G-review.txt:2,742`.

**Evidence and impact.** SHA-256 comparison matched 23 of 24 original Stitch files to organized copies. The v01 HTML differs. Fourteen DESIGN.md files across both trees share a digest. The two trees serve archival and browsing roles. The early prompt index stops at 004B by design. Later diffs lack a unified submission-to-commit index. For example, 013G README and Operations destination prefixes differ from `35ef854` even though the Task 010 blob matches.

**Recommendation.** Designate the organized tree for browsing, retain the original exports, and add a compact task → prompt → submitted diff → commit → result index. Mark superseded submissions and intentionally omitted intermediate prototypes. Avoid deleting evidence on the basis of matching hashes.

## Workspace and preservation inventory

Map §§1–3, 5–6 match the repository and six external categories. The 25 December metadata (`daae178`, ahead five, pending 015F, 32 local review files) describes that inspection. Commit `8448ebc` consolidated 015F/R1 and `1078031` consolidated 015H/R1. The repository now has 35 local review files. `screenshots vergil/` remains empty, `docs/screenshots/` has seven captures and `release/` remains ignored. The map is outside the checkout. Its installed-state section was excluded from reinspection.

Under Archive, `candidates/` has three candidate directories, `acceptance/` four extracted packages, `diagnostic-evidence/` the G and I records plus a 015G shortcut record, `data-backups/` one backup directory, `legacy-releases/` one older release directory and `distribution/` the public wrapper, ZIP and checksum. The Stage A journal and manifest remain at the archive root. These later additions explain the differences from the map's dated counts.

The following external artifacts remain expressly deferred under Map lines 568–574 and 015G line 57. Leave them in place.

| External artifact | Recorded purpose and eventual category |
| --- | --- |
| `DEFERRED_EVIDENCE/` | Contains `VERGIL-015C-review.txt`, referenced in the 015D diff at line 12. Its three destination headers and appended test correspond to `a4b4bc1`. Record as external evidence under the deferred diagnostic category. |
| `DEFERRED_ACCEPTANCE/` | Earlier extracted acceptance package, deferred acceptance category |
| `DEFERRED_BACKUP/` | Earlier data backup, deferred data-backups category |

### Seven pre-existing untracked paths

All seven SHA-256 values matched I `preserved-after.csv`. The table gives future disposition only. No path was moved or staged.

| Exact path | Bytes | Evidence and recommended disposition |
| --- | ---: | --- |
| `docs/prompts/codex/015E-A_release_candidate_version_preparation.md` | 866 | Keep as the restored prompt. 015G lines 167–175 document owner restoration. Its `b93a7f1` starting point and 0.1.1-alpha target align with `82b0964`. |
| `docs/prompts/codex/015G_approved_acceptance_candidate_preparation.md` | 7,282 | Keep the request and both resumptions together. Index against `8448ebc` and G `verification.json` (PASS). |
| `docs/prompts/codex/015I_acceptance_candidate_preparation.md` | 2,071 | Keep as the packaging request. Link to I evidence and pending manual gate separately. |
| `Vergil Review/VERGIL-015D-review.txt` | 111,234 | Retain as intermediate, explicitly annotate the coverage limits in J-07 in a future index. |
| `Vergil Review/VERGIL-015F-R1-review.txt` | 47,052 | Retain as review evidence. Five destination blob prefixes match `8448ebc`, and the test appended after line 676 matches the sixth source/test path. |
| `Vergil Review/VERGIL-015H-review-20261225-185622379.txt` | 107,579 | Retain as pre-R1. Seven of 17 destination prefixes differ from HEAD. Preserve the timestamp to distinguish it from the revision. |
| `Vergil Review/VERGIL-015H-R1-review-20261225-191248241.txt` | 136,316 | Retain as the later submission. Its `8448ebc` baseline and all 18 destination prefixes align with HEAD (16 source/test paths and two prompts). Execution evidence is separate. |

### Checks that did not reveal a current defect

- All 305 local inline Markdown references checked across the tracked tree and pre-existing local prompts resolved with exact Git casing. This excludes external URLs, plain-text historical instructions and links in generated packages. J-06 and J-12 cover separate contexts.
- `docs/ARCHITECTURE.md:3–20` agrees with `Vergil.slnx`, the three host manifests at line 8, `WebViewHostSecurity.cs:25–27` and the launcher/worker split. `FoundationMetadataProvider.cs:13–46` describes seven sections. The 500-file review cap agrees with `SafeTempCleanupEngine.cs:39`. These are static checks of implementation descriptions.
- The 31-finding assessment (28 confirmed, two conditional, one partial) agrees with `docs/audits/001_findings_assessment.md:65–77`. The six 013A–F commit mappings in `docs/RELEASE_STATUS.md:11–16` resolve to the corresponding changes. The Task 010 snapshot retains the exact `cd4d667:docs/ARCHITECTURE.md` blob. The earlier acceptance numbering in `docs/AI_WORKFLOW.md:164–173`, 013G's pre-014 verdict and 0.1.0-alpha mock fixtures are historical.
- The early 33/33 and Task 010 167/167, 49/49 and 16/16 figures match `docs/reviews/002_hardware_engine_validation.md:80` and `docs/ARCHITECTURE-task-010.md:135–138`. The 011E-R2 prompt baseline explicitly carries forward managed and native counts. No current cumulative count follows.

## Prioritized remediation plan

1. **Before relying on acceptance results**, address J-01 and J-03 together. Publish a candidate matrix in the status guide and point the entry pages to it. Require a clear version, commit, digest and scope on each evidence row. Preserve pending cases.
2. **At the next coordinated documentation and fixture change**, address J-02 and J-04. Compare the stated schema with the store and check the WinGet instructions against both the UI and backend. Keep live evidence separate.
3. **Before preparing a future distribution**, address J-05, J-06, J-09 and J-10. Check host-specific inventory, links, rendered notes and candidate provenance on the new output. Keep previous candidates immutable.
4. **Before publishing additional history**, review J-14, reconcile J-07, J-08 and J-13 with the owner-held records, and index the seven files above by scope. Mark unavailable records explicitly.
5. **During routine documentation maintenance**, address J-11 and J-12 and consider J-15. Preserve dated evidence and the deferred workspace exceptions.

## Overall assessment and final Git status

The architecture and historical release record are generally reliable. Traceability is strong from a named ZIP back to its source, weaker from a task identifier to review coverage and an executed validation result. The current guides lag the 015 series in ways that affect candidate selection, data migration and recovery decisions. **015I packaging passed. Manual functional acceptance remains pending.**

Report path — `docs/audits/015J_documentation_consistency_audit.md`.

Final local status — `## main...origin/main [ahead 1]` at the full HEAD above. No staged changes, no tracked modifications, nine untracked files. Seven are listed in the inventory. The following two additions complete the inventory.

```text
?? docs/audits/015J_documentation_consistency_audit.md
?? docs/prompts/codex/015J_documentation_consistency_audit.md
```

No findings were remediated. No files were staged, committed, pushed, relocated or deleted.

> Publication note (015J-R2). This copy generalizes local paths and workspace references. The verbatim original is preserved privately. Historical instructions and observations belong to the original task.
