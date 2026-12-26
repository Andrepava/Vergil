# 015J-R2 — Publication privacy and unpublished history

**26 December 2026 · Independent review requested · Publication blocked**

The proposed public files have been sanitized. The unpublished commit still contains the original paths. The owner reports an independent PASS for 015J-R1. That verdict applies to R1 only. No commit, staging, history rewrite, packaging, installation or publication occurred in R2.

The [R2 request](../prompts/codex/015J-R2_publication_privacy_remediation.md) is archived verbatim. Earlier records labeled as derivatives preserve the original task context. Read the [R1 report](015J-R1_documentation_remediation.md) and its references to exposed paths as observations of the earlier files. The [release evidence](../RELEASE_STATUS.md) still identifies the actual 015I build and its partial manual acceptance. Educational publication of 0.1.1-alpha is pending. Production remains NO-GO.

## Files and scope

The initial scan found 24 occurrences of the owner's absolute profile prefix across ten files. A separate audit record described local placement indirectly. R2 also generalized the archive name in the build guide. These twelve files changed for privacy. Original line references below precede the derivative labels.

| Material | Original location | Public treatment |
| --- | --- | --- |
| 015G | `docs/prompts/codex/015G_approved_acceptance_candidate_preparation.md`, lines 35–55, 142–155 | Replace local roots and the named workspace, retain category and checkout instructions. |
| 015H | `docs/prompts/codex/015H_restart_notification_and_update_actionability.md`, lines 52–67 | Generalize the repository, archive and workspace roots. |
| 015H-R1 | `docs/prompts/codex/015H-R1_restart_guidance_and_outcome_cache_verification.md`, lines 33–35 | Generalize both roots and the named parent directory. |
| 015I | `docs/prompts/codex/015I_acceptance_candidate_preparation.md`, line 9 | Replace the checkout location. |
| 015J | `docs/prompts/codex/015J_documentation_consistency_audit.md`, line 11 | Replace the checkout location. |
| 015J-R1 | `docs/prompts/codex/015J-R1_documentation_remediation.md`, line 9 | Replace the checkout location. |
| Earlier audit | `docs/audits/015J_documentation_consistency_audit.md`, lines 15 and 162–172 | Generalize private map placement, archive relationship and deferred folder names. Preserve technical conclusions and artifact identities. |
| 015H review | `Vergil Review/VERGIL-015H-review-20261225-185622379.txt` | Sanitize embedded prompt sections. |
| 015H-R1 review | `Vergil Review/VERGIL-015H-R1-review-20261225-191248241.txt` | Sanitize both embedded prompts. |
| 015J-R1 review | `Vergil Review/VERGIL-015J-R1-review.txt` | Sanitize the embedded prompt and workspace reference. Retain the exact pre-R2 diff privately. |
| Startup registration fixture | `tests/Vergil.Tests/SettingsAndNotificationsTests.cs:403–404` | Use a synthetic demo profile and project parent. Keep both Debug and Release paths, target framework, executable and all rejection assertions. |
| Build guide | `docs/BUILD_AND_DEPLOYMENT.md`, isolated checkout step 4 | Use `ARCHIVE_ROOT` without changing the packaging procedure. |

The [prompt index](../prompts/README.md) explains the derivative convention. The six old prompts, original audit and three review snapshots carry explicit notices. Historical byte counts, blob references, validation and original task instructions describe the preserved versions. Use private originals for forensic comparison. The public review copies are reading material, unsuitable as patches.

## Preservation and verification

The workspace map's diagnostic-evidence category holds the private run `VERGIL-015J-R2-1078031-20261226-165146`. Keep that entire run outside Git, releases and shared review uploads.

- `preservation.json` records source and destination paths, sizes and SHA-256 for 23 originals, covering the 20 pre-existing modified or untracked paths and three additional tracked files. `index-original.json` covers the prompt index. All 24 byte copies were checked before changes. `originals/` preserves their relative names.
- `original-main.bundle` is a full private backup of the original main history through `1078031`. Its sole advertised head is the original local main. Bundle verification and SHA-256 checks passed. The bundle does not capture pending edits. The file inventories and review evidence cover those separately.
- The private 015J-R1 diff SHA-256 is `dbcab33bac5102d904ae549205820f865da0c7150ffc068df1816cd1cee05dd8`. All 20 pending paths were compared against the pre-R2 bytes or the expected privacy-only transformation. The schema fixture, notice text, release-note generator, application behavior, version and release evidence are preserved.
- `cumulative-exact.patch` privately captures the tracked changes relative to the original HEAD and the new or sanitized local review inputs as additions. `privacy-only.patch` records the R2 delta against the preserved pre-R2 state. The repository copy `Vergil Review/VERGIL-015J-R2-review.txt` generalizes removed lines too. It excludes itself, private files and unrelated untouched local records. The private evidence inventory records final checksums.

## Git exposure

A read-only `git ls-remote --symref` query on 26 December matched the local tracking ref. No fetch moved the boundary. Refresh the comparison before acting.

| Boundary | Identity | Finding |
| --- | --- | --- |
| Published main and local `origin/main` | `8448ebc348a97ad21406be1742672c3dcddc8721` | 46 reachable commits. Two owner-path literals in the startup fixture first appear in `efdd6399d1e8b297484b262fce578c0657037b57` and occur in 37 published snapshots, including the branch tip. |
| Published `v0.1.0-alpha` | Tag object `53d514457f904b56485039cb6e37e4d27c6fe782`, peeled commit `684ef8107ffed43b2cf61d7363aeeabbbba77e8d` | The tagged source includes the same fixture. No change to this tag or earlier commits is authorized. |
| Local main and original 015I source | `10780313d4e3cba9aa15153832c4b1b5cae4e4ee` | Sole unpublished commit, direct child of the published tip. Adds both exposed H prompts and inherits the two fixture strings. No intermediate unpublished commits or additional deleted-only matches were found. |
| Proposed replacement | **Unassigned** | Create only after independent review and explicit owner approval. No replacement SHA exists yet. |

A clean new snapshot cannot recall historical copies. The published parent remains readable and a comparison against it can display deleted lines. A new cleanup commit on top of the original local tip would also publish the exposed prompts. That sequence is blocked.

## Checks and limits

- Inspected the tracked and untracked non-ignored working files, each reachable commit tree, unique historical blobs, paths, commit messages and the release tag. The local object scan covered 47 commits and 846 file blobs. Four blobs matched, comprising two fixture revisions and two prompts. Checks included case and slash normalization, escaped separators, URI and HTML encoding, hexadecimal escapes, UTF-16 byte patterns, common short-name forms and candidate Base64 strings. Synthetic profiles, standard Windows locations, environment variables, repository paths, project attribution and legitimate build identifiers were retained.
- Compared image hashes and inspected the 15 unique PNGs across 23 files using local OCR and visual previews. The icon was reviewed visually. No exposed owner paths were identified. No image was edited. Small text and unusual encodings remain subject to the limits of visual and pattern inspection.
- Inspected the two primary staging ZIPs, three archived candidate ZIPs, the public distribution wrapper and root records for four archived acceptance extractions. No covered owner paths were identified. The runtime apphost debug path belongs to the upstream build environment. Raw owner logs, local inventories, ignored build outputs, backups and private evidence are excluded from publication. Do not copy them into release materials.
- The targeted Release test `StartupRegistrar_AcceptsStableInstallPath_AndRejectsBuildAndTempPaths` passed (1/1). Only the two input literals changed. No production source changed. Internal Markdown destinations and the reviewed working copies were checked separately from historical Git objects. The previously documented dashboard HTML placeholder remains outside this privacy task.

## Proposed procedure — approval required before execution

1. **Freeze and recheck.** After independent review and owner approval, query the live main and tags again. Compare to the table and verify the original tip has exactly the stated parent. Enumerate `git rev-list --reverse origin/main..main` against a freshly verified tracking ref. Stop on divergence, additional commits, publication of the original tip or an unexpected file change. Never rewrite a commit reachable from published refs.
2. **Protect the inputs.** Reverify the private bundle, its sole head and the recorded hashes. Restore it into an isolated, unshared verification repository with no push destination and confirm the original tree and parent. Capture a fresh private, hash-indexed copy of every pending tracked and untracked file, including the R2 review copy. Preserve the final diff, original R1 and R2 documents, validation evidence and all candidate sidecars. Keep the primary dirty checkout intact throughout reconstruction. If the baseline changed, take a new private bundle and obtain a fresh review.
3. **Reconstruct only the single unpublished change.** In a separate disposable repository based on the verified published tip, import the original commit from the private bundle for local comparison only. Replay its change without creating a commit. Before creating the first replacement, substitute the two reviewed H prompt derivatives and apply the two synthetic fixture literals inherited from the published baseline. Preserve the original feature changes, message and authorship. Confirm the candidate tree differs from the original tip only at those three paths. Do not include an original patch containing private removals. Create one replacement with the published tip as its sole parent.
4. **Account for provenance.** Record the real old and new full commit and tree IDs, parent, reviewed path differences and validation results in a private mapping. Compare the source and tests against the original tree and run the affected test again. Retain the old 015I source ID and hashes on all original evidence. A replacement tree has its own identity and cannot inherit package acceptance.
5. **Restore pending work deliberately.** Overlay the verified R1/R2 file copies by explicit relative path. Compare all pending hashes, including untracked historical records. Keep originals, private diffs, diagnostics and the bundle external. Review any local-only records separately before including them. Prepare follow-up changes only under separate commit authorization. No broad staging or automatic stash replay. Reconcile the primary workspace only after validating the isolated result and agreeing how to retain any remaining local work.
6. **Verify every outgoing snapshot.** Enumerate every commit in the live published-tip-to-proposed-tip range. For each, inspect the entire tree and blob contents, filenames, messages, embedded patches and generated documents with the same normalized scan, including files later removed. Review any changed visual assets. Compare the first replacement against the three-path allowlist, verify all R1/R2 deltas and check the original dirty tip is absent from proposed ancestry. Inspect any proposed release payload separately. Block on any unresolved owner-path match, missing evidence or unexpected change.
7. **Fast-forward gate.** Immediately before any separately authorized push, recheck the remote ID and require `git merge-base --is-ancestor <live-main> <approved-tip>` to succeed. Require the original unpublished SHA to fail the equivalent ancestry check. Check the explicit main-only refspec with a dry run, automatic tag following disabled, and no backup or private refs selected. If separately authorized, publish only the approved tip to `refs/heads/main` via a normal fast-forward. Never force, mirror or push all refs. Verify the advertised result and retain the private mapping. If any gate fails, stop and retain the original checkout and backups.

**Verdict.** Ready for independent review of the working copies and proposed procedure. Publication stays blocked until the approved replacement and every outgoing snapshot pass inspection. Existing published exposure is permanent under the present constraints.
