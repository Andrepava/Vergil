# VERGIL — Task 015G: Approved Acceptance Candidate Preparation [Sanitized public derivative - 015J-R2]

## Objective

Prepare a new Windows x64 acceptance candidate from the approved, committed Task 015F and 015F-R1 implementation.

Independent review: PASS.

Previous managed test suite: 582 passed, 0 failed, 0 skipped.

This task is exclusively concerned with packaging, artifact integrity and acceptance preparation.

## Phase A — Preflight

- Verify the current branch, HEAD, Git status and approved commit.
- Confirm that Task 015F and 015F-R1 are committed.
- Inspect the established packaging workflow and its documented requirements.
- Determine the current application version from authoritative repository metadata.
- Preserve the existing untracked historical review report.
- Stop if unexpected source modifications or packaging prerequisites are detected.

## Phase B — Packaging

- Use the existing `scripts/package-alpha-release.ps1` workflow and its supported parameters.
- Generate the Windows x64 candidate from the approved committed source.
- Do not modify the application version, source code, packaging scripts or deployment configuration.
- Preserve existing historical artifacts.
- Do not bypass provenance, integrity or Git cleanliness requirements.
- Avoid redundant test executions unless required by the established packaging workflow.

## Phase C — Mandatory workspace organization

Repository root:

`REPO_ROOT`

External archive root:

`ARCHIVE_ROOT`

Respect the established artifact organization policy:

| Artifact | Authorized destination |
| --- | --- |
| Native packaging output | VERGIL/release/ |
| Archived candidate | ARCHIVE_ROOT/candidates/ |
| Extracted acceptance payload | ARCHIVE_ROOT/acceptance/ |
| Diagnostic evidence | ARCHIVE_ROOT/diagnostic-evidence/ |
| Application data backups | ARCHIVE_ROOT/data-backups/ |
| Historical releases | ARCHIVE_ROOT/legacy-releases/ |
| Final distributions | ARCHIVE_ROOT/distribution/ |

Create uniquely named candidate and acceptance directories containing the actual short commit ID and generation timestamp.

Do not create new VERGIL artifact directories directly under `WORKSPACE_ROOT`.

Do not relocate the three previously deferred Stage B artifacts.

Do not publish the acceptance candidate into the final distribution directory.

## Phase D — Integrity verification

Verify the generated candidate using the established release integrity mechanisms:

- Release provenance and committed source identity.
- Application version and target architecture.
- Package SHA-256.
- Internal checksum manifest.
- Extracted payload integrity.
- Required desktop, launcher, elevated worker and frontend components.
- Expected installation and uninstallation scripts.
- Absence of unintended development or sensitive artifacts.

Record exact file counts, package size and verification results.

Do not consider the candidate functionally accepted solely because packaging and integrity verification pass.

## Phase E — Prompt archival

Archive this complete prompt at:

`docs/prompts/codex/015G_approved_acceptance_candidate_preparation.md`

Sequence prompt archival appropriately to avoid invalidating package provenance or interfering with Git cleanliness requirements.

Do not commit the archived prompt automatically.

## Binding restrictions

- No source code remediation.
- No application version changes.
- No installation or uninstallation.
- No live WinGet updates.
- No reboot.
- No modifications to installed application files or persistent application data.
- No antivirus configuration changes.
- No changes to unrelated projects.
- No deletion or destruction of historical artifacts.
- No Git staging, commits or pushes.
- No expansion of the authorized scope.

Stop on unexpected conditions. Do not improvise corrective actions.

## Final report

Provide:

1. Candidate version, branch and exact source commit.
2. Packaging result.
3. Package filename, absolute path, size and SHA-256.
4. Acceptance payload absolute path.
5. File count and integrity verification results.
6. Evidence and archived prompt locations.
7. Final Git status.
8. Any errors, limitations or unresolved uncertainties.
9. Exact recommended commands for subsequent owner-controlled installation.

Stop after preparing and verifying the candidate.

Installation and live functional acceptance require separate owner authorization.

Minimize unnecessary token consumption.

---

Authorization granted to resume Task 015G using an isolated local checkout.

## Authorized source baseline

- Branch: `main`
- Commit: `8448ebc348a97ad21406be1742672c3dcddc8721`
- Version: `0.1.1-alpha`
- Target: `win-x64`

## Authorized procedure

1. Create a temporary independent local Git clone of the VERGIL repository without hardlinks, using a unique directory under `%TEMP%`.
2. Check out the exact approved commit and verify Git cleanliness.
3. Execute the established packaging workflow inside the isolated checkout without bypassing any packaging prerequisites.
4. Preserve the existing `release/` contents in the primary repository unchanged.
5. Archive and verify the resulting candidate and extracted acceptance payload under:
   - `ARCHIVE_ROOT\candidates\`
   - `ARCHIVE_ROOT\acceptance\`
6. Store diagnostic evidence under `VERGIL-archive\diagnostic-evidence\`.
7. Remove only the explicitly created temporary checkout after successful artifact transfer and integrity verification. Preserve it if execution fails.
8. Archive the original Task 015G prompt and this authorization in `docs/prompts/codex/015G_approved_acceptance_candidate_preparation.md` in the primary repository.

## Mandatory restrictions

- Preserve both existing untracked review reports.
- Preserve the existing `daae178` package.
- Do not modify the primary repository's tracked files.
- Do not alter source code, version metadata or packaging scripts.
- Do not change Git ignore rules or bypass cleanliness checks.
- Do not create additional top-level directories inside WORKSPACE_ROOT.
- No staging, commits, pushes or remote Git synchronization.
- No installation, live updates or system configuration changes.

All remaining Task 015G requirements and stop conditions remain binding.

Provide the complete final packaging report and confirm the integrity of the primary repository and its historical artifacts.

Proceed.

---

Authorization granted to resume Task 015G.

The newly appearing file:

`docs/prompts/codex/015E-A_release_candidate_version_preparation.md`

was intentionally added by the owner to restore missing historical documentation.

Preserve it alongside both existing review reports and incorporate it into the updated primary repository baseline.

Resume from the successfully generated and verified package associated with commit `8448ebc348a97ad21406be1742672c3dcddc8721`.

Do not rebuild.

Complete all remaining acceptance preparation, artifact archival, integrity verification, sensitive artifact inspection and prompt archival requirements.

All previously established workspace organization rules, restrictions and stop conditions remain binding.

Provide the final report and exact owner-controlled installation commands.

> Publication note (015J-R2). This copy generalizes local paths and workspace references. The verbatim original is preserved privately. Historical instructions and observations belong to the original task.
