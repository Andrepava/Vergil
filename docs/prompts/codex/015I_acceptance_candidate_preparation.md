# VERGIL — 015I: Acceptance Candidate Preparation [Sanitized public derivative - 015J-R2]

## Objective

Generate and validate a new VERGIL `0.1.1-alpha` Windows x64 acceptance candidate containing the approved 015H and 015H-R1 changes.

## Authorized baseline

- Repository: `REPO_ROOT`
- Branch: `main`
- Expected HEAD: `10780313d4e3cba9aa15153832c4b1b5cae4e4ee`
- Version: `0.1.1-alpha`

## Required procedure

1. Archive this prompt as `docs/prompts/codex/015I_acceptance_candidate_preparation.md`.
2. Verify the expected HEAD, branch, version and working tree status.
3. Consult `VERGIL-WORKSPACE-MAP.md` and the established 015G packaging procedure.
4. Preserve all existing untracked documentation and review artifacts.
5. Generate a new candidate using the established packaging pipeline and the authorized committed source.
6. Verify:
   - Package integrity.
   - SHA-256 manifest consistency.
   - Release provenance and source commit correspondence.
   - Version and target architecture.
   - Completeness of the expected payload.
   - Absence of unintended or temporary artifacts.
7. Preserve the previous candidate and follow the established workspace organization.

If the packaging procedure cannot operate safely with the current untracked files, stop and report the blocker.

## Constraints

- No production code changes.
- No version bump.
- No automatic installation.
- No modification of system or antivirus settings.
- No deletion, relocation or staging of existing untracked files.
- No commit or push.
- No weakening or bypassing of validation requirements.
- No unnecessary repetition of previously completed test suites; retain all mandatory packaging validation gates.

## Final report

Provide:

- Baseline verification.
- Packaging and validation results.
- Exact candidate path.
- Package SHA-256.
- Release provenance details.
- Payload verification results.
- Any warnings or unresolved anomalies.
- Final Git status.
- Explicit PASS or FAIL verdict for readiness for manual functional acceptance.

Do not proceed with installation or functional acceptance.

> Publication note (015J-R2). This copy generalizes local paths and workspace references. The verbatim original is preserved privately. Historical instructions and observations belong to the original task.
