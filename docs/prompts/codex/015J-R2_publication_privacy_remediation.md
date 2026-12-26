# VERGIL — 015J-R2: Publication Privacy and Unpublished History Sanitization

## Objective

Remove personal filesystem paths and machine-specific directory information from all VERGIL material intended for public publication.

Preserve original historical evidence privately and prepare a controlled procedure to sanitize unpublished Git history before the release of `0.1.1-alpha`.

## Baseline

- Repository: current VERGIL repository.
- Branch: `main`.
- Expected HEAD: `10780313d4e3cba9aa15153832c4b1b5cae4e4ee`.
- 015J-R1: implemented and independently reviewed — PASS.
- J-14: owner-authorized privacy remediation.
- Published history must remain unchanged.
- Unpublished history must be sanitized before publication.

Archive this complete prompt as `docs/prompts/codex/015J-R2_publication_privacy_remediation.md`.

Consult the existing workspace map before creating private archival artifacts.

## Phase 1 — Privacy inventory

Audit tracked files and relevant untracked publication-intended artifacts, including:

- Project documentation.
- Historical prompts.
- Review reports and cumulative diffs.
- Test fixtures.
- Release and acceptance records.
- Screenshots and other visual documentation.

Identify personal usernames embedded in filesystem paths, absolute workspace locations and directory structures revealing the owner's computer organization.

Check normal, escaped and alternative path representations.

Distinguish genuine personal filesystem references from generic environment variables, synthetic fixtures and standard Windows system paths.

Do not unnecessarily remove technical information that does not expose the owner's filesystem structure.

## Phase 2 — Private preservation and public sanitization

1. Preserve original affected prompts, reports and review artifacts in the designated private archive outside the public repository.
2. Record their original paths, SHA-256 hashes and archival destinations in a private preservation inventory.
3. Produce sanitized public versions using repository-relative paths, generic environment variables or neutral placeholders such as `REPO_ROOT`, `WORKSPACE_ROOT`, `ARCHIVE_ROOT` and `%USERPROFILE%`.
4. Clearly identify sanitized historical records as public derivatives rather than verbatim originals.
5. Replace personal filesystem paths in test fixtures with synthetic equivalents without changing their intended behavior.
6. Review screenshots and other visual artifacts for exposed personal paths. Report any that cannot be safely sanitized within the authorized scope.
7. Ensure new prompts, reports and review artifacts do not reintroduce the information being removed.

Preserve all existing 015J-R1 changes.

Do not change production application behavior.

## Phase 3 — Unpublished Git history assessment

Identify the exact boundary between published and unpublished commits.

Inspect all unpublished commits for personal filesystem references, including references removed from the current working tree but retained in intermediate commits.

Distinguish:

- References present in the current working tree.
- References present in unpublished commits.
- References present in existing remote-tracking history.

Clearly identify whether the remote-tracking information is current or only locally cached.

## Phase 4 — Mandatory pre-publication history sanitization plan

Prepare a controlled procedure to rewrite only unpublished commits containing personal filesystem references.

The proposed procedure must:

- Preserve original unpublished commits in a private Git bundle outside the public repository.
- Preserve all application changes and pending 015J-R1 and 015J-R2 modifications.
- Preserve existing candidate provenance and historical validation evidence.
- Document original and replacement commit identities accurately.
- Verify that no personal filesystem paths remain in any unpublished commit intended for publication.
- Ensure publication can proceed through a normal fast-forward push.
- Exclude private backup references and unredacted artifacts from publication.

Do not execute the history rewrite yet. Present the procedure for independent review and owner approval.

Published commits must not be rewritten. No force-push is authorized.

## Validation

- Repeat the privacy scan after sanitization.
- Execute targeted tests affected by synthetic fixture changes.
- Validate internal links and documentation consistency.
- Verify private archival hashes.
- Confirm that no production application changes were introduced.
- Verify the preservation of all 015J-R1 work.

Avoid unrelated test-suite repetition.

## Review artifacts

Generate an exact cumulative review diff for independent review.

If that diff contains removed personal paths, preserve the unredacted version exclusively in the private archive. Create a clearly identified sanitized copy for the repository's review history.

Do not publish an unredacted diff that would reintroduce the exposure.

## Constraints

- No production code changes.
- No new functionality.
- No packaging or installation.
- No deletion of existing candidates or backups.
- No modification of antivirus settings.
- No Git history rewrite during this task.
- No staging, commit, push or force-push.
- No publication.
- No silent destruction or replacement of original historical evidence.

## Final report

Provide:

1. Inventory of sanitized files.
2. Private preservation and checksum verification results.
3. Validation results.
4. Any remaining privacy findings.
5. Assessment of existing published-history exposure.
6. Proposed unpublished-history remediation procedure.
7. Exact and sanitized review diff locations.
8. Final Git status.
9. Explicit readiness verdict for independent review.

Publication remains blocked until the working tree and all unpublished commits intended for pushing have been verified as free of the personal filesystem references covered by this task.
