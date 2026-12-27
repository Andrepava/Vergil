# VERGIL — 015K: Final Release Packaging

## Baseline

- Version: `0.1.1-alpha`
- Branch: `main`
- Approved HEAD: `13db7e2ec70da9d34ef7f66624778a7ed82f0f77`
- Outgoing commits: exactly two.
- 015J-R3: completed and manually verified.
- Three excluded historical records remain intentionally untracked.

## Objective

Produce the definitive Windows x64 release candidate from the approved committed source.

## Execution

1. Verify the approved HEAD and repository status.
2. Consult the existing packaging procedure, release documentation and approved acceptance evidence.
3. Build and package the release using the established production packaging workflow.
4. Ensure that untracked historical records, private evidence and personal paths are excluded from the distributable.
5. Verify package contents, version consistency, SHA-256 integrity and provenance.
6. Execute the established package integrity checks and appropriate non-destructive smoke tests.
7. Archive the prompt and verification evidence using established privacy-safe conventions.

If any mandatory prerequisite fails, stop and report the discrepancy.

## Constraints

- No production source changes.
- No new features or refactoring.
- No repeated 015J audits.
- No unnecessary full regression runs.
- No installation or modification of the currently installed VERGIL instance.
- No deletion of previous candidates.
- No Git commits, tags, push or publication.
- No antivirus bypass.

## Deliverables

Report:

- Overall PASS/FAIL verdict.
- Source commit and release version.
- Package location, filename and SHA-256.
- Package integrity and smoke-test results.
- Any remaining limitations.
- Final Git status.

Stop and await owner approval.
