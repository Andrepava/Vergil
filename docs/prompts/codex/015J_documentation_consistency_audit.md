# VERGIL — 015J: Documentation Consistency Audit [Sanitized public derivative - 015J-R2]

## Objective

Perform an evidence-based audit of VERGIL project documentation, historical prompts, reviews and workspace organization.

Identify inconsistencies, outdated information, missing records, unnecessary duplication and discrepancies between documented claims and the actual project state.

## Baseline

- Repository: `REPO_ROOT`
- Branch: `main`
- Expected HEAD: `10780313d4e3cba9aa15153832c4b1b5cae4e4ee`
- Version: `0.1.1-alpha`
- Task 015I: packaging completed successfully.
- Manual functional acceptance: currently in progress.

## Required procedure

1. Archive this complete prompt as `docs/prompts/codex/015J_documentation_consistency_audit.md`.
2. Consult `VERGIL-WORKSPACE-MAP.md` and verify the actual workspace organization.
3. Audit the README, project documentation, historical prompts, review reports and relevant release documentation.
4. Identify:
   - Incorrect or outdated technical statements.
   - Conflicting architectural or operational descriptions.
   - Unsupported security, validation or completion claims.
   - Missing prompts, reviews or references in the development history.
   - Incorrect versions, commit references or task statuses.
   - Broken internal documentation links.
   - Redundant documentation and obsolete instructions.
   - Inconsistencies between documented functionality and current implementation.
5. Inventory the existing untracked documentation and review artifacts, recommending their appropriate disposition without moving or staging them.
6. Cross-check findings against committed source, Git history and available validation evidence where necessary.

Distinguish historical statements that were accurate at the time from outdated statements presented as current facts.

## Constraints

- Audit only. Do not remediate findings.
- Do not modify existing documentation or source code.
- Do not delete, relocate or reorganize files.
- Do not stage, commit or push.
- Do not interact with the installed application, execute maintenance operations or modify system settings.
- Do not alter acceptance artifacts or previous release candidates.
- Do not unnecessarily repeat automated test suites.
- Preserve the ongoing manual functional acceptance as pending.

The only authorized new files are the archived prompt and the audit report, stored according to the established workspace organization.

## Deliverables

For each finding, provide:

- Unique finding ID.
- Priority and category.
- File path and relevant section or line.
- Supporting evidence.
- Explanation of the inconsistency.
- Recommended correction.

Distinguish confirmed defects from unverified suspicions and optional improvements.

Provide a prioritized remediation plan, but do not implement it.

Conclude with an overall assessment of documentation quality and traceability, the audit report path and final Git status.

> Publication note (015J-R2). This copy generalizes local paths and workspace references. The verbatim original is preserved privately. Historical instructions and observations belong to the original task.
