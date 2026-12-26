# VERGIL — 015J-R3: Sanitized History Reconstruction

## Objective

Execute the approved 015J-R2 unpublished-history reconstruction procedure in an isolated repository and consolidate the independently reviewed documentation and privacy changes.

## Authorization

The owner approves creation of sanitized replacement commits exclusively in an isolated repository.

No modification of the primary repository's branch history and no publication are authorized during this task.

## Procedure

1. Archive this prompt.
2. Reverify the published boundary at `8448ebc348a97ad21406be1742672c3dcddc8721`, original local HEAD `10780313d4e3cba9aa15153832c4b1b5cae4e4ee`, private bundle and preserved 015J-R1/R2 evidence.
3. Follow the independently approved reconstruction procedure in `docs/reviews/015J-R2_publication_privacy_remediation.md`.
4. Create the sanitized replacement for the single unpublished feature commit, preserving its functional changes and original commit message.
5. Verify that only the three approved privacy-related paths differ from the original feature commit.
6. Incorporate the reviewed 015J-R1/R2 documentation, test fixture, packaging-metadata and sanitized historical records in a separate Conventional Commit:

   `docs(release): reconcile release evidence and sanitize publication records`

7. Include only explicitly inventoried and privacy-reviewed artifacts. Do not indiscriminately stage all workspace contents. Preserve private originals outside Git.
8. Verify every outgoing commit snapshot against the privacy requirements and confirm that the original unpublished commit is absent from the proposed ancestry.
9. Confirm that the proposed branch remains a normal fast-forward continuation of the published branch.

## Validation

- Verify commit and tree identities.
- Verify preservation of all application functionality and reviewed changes.
- Execute only the affected targeted fixture regression.
- Check privacy, diff consistency and repository cleanliness.
- Preserve original candidate provenance.
- Report any antivirus interference without bypassing protections.

Do not repeat full test suites or previous audits.

## Constraints

- No changes to the primary repository's branch or pending work.
- No packaging or installation.
- No production code changes.
- No rewriting published history.
- No push or force-push.
- No deletion of previous candidates or private evidence.
- No unnecessary additional remediation.

## Final report

Provide the replacement commit SHA, consolidated documentation commit SHA, isolated repository path, outgoing-history verification results, targeted regression result and the exact proposed procedure for safely aligning the primary repository.

Stop after verification and request owner approval for primary repository alignment.
