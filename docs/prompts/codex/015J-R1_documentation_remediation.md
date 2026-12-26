# VERGIL — 015J-R1: Documentation and Release Evidence Remediation [Sanitized public derivative - 015J-R2]

## Objective

Resolve confirmed documentation and release-metadata findings from the 015J audit before the educational publication of VERGIL 0.1.1-alpha.

## Baseline

- Repository: `REPO_ROOT`
- Branch: `main`
- Expected HEAD: `10780313d4e3cba9aa15153832c4b1b5cae4e4ee`
- Audit: `docs/audits/015J_documentation_consistency_audit.md`

Archive this complete prompt as `docs/prompts/codex/015J-R1_documentation_remediation.md`.

## Authorized remediation

- J-01, J-03: distinguish the published 0.1.0-alpha release from the current 0.1.1-alpha candidate and document exact provenance, acceptance coverage and limitations.
- J-02: synchronize SQLite schema documentation with authoritative schema version 9. Update the obsolete PowerShell documentation assertion without weakening its validation.
- J-04: document actual WinGet selection, sequential execution, retry authorization, restart and reconciliation behavior.
- J-05: reconcile third-party dependency documentation with actual distributed components and distinguish direct dependency versions from shipped runtime versions.
- J-06: make license references resolvable in both repository and distributed package contexts. Prefer a self-contained notice containing the exact project license text if this avoids unnecessary deployment-layout changes.
- J-07, J-08, J-13: record available historical evidence, its scope and confirmed archival gaps. Do not fabricate missing records or execution results.
- J-09: document the established clean, isolated-checkout packaging and evidence-retention procedure.
- J-10: correct generated Markdown release-note fences.
- J-14: report machine-specific or potentially sensitive information that requires owner approval before publication. Preserve original historical records.

Defer J-11, J-12 and J-15. Preserve their findings and historical artifacts.

## Owner-observed acceptance evidence — 26 December 2026

Candidate: `10780313d4e3cba9aa15153832c4b1b5cae4e4ee`.

- 015I packaging and integrity: PASS.
- Existing installation upgrade: PASS.
- Previous Start Menu ACL anomaly did not recur; its root cause is not declared resolved.
- Standard-user application startup and historical data preservation: PASS.
- WinGet scanning, actionability, simplified historical outcomes and isolated retry review: PASS.
- Live integrity-block reproduction and restart/post-restart acceptance: not exercised.
- Temporary-file cleanup: PASS. A deliberately created eligible temporary file was deleted, while a protected VERGIL-prefixed test file and an unselected diagnostic log remained intact. Filesystem verification and activity-log outcome agreed.
- Recycle Bin and elevated servicing operations were not newly exercised.
- Antivirus compatibility without temporary exceptions is deferred.

Describe this as partial manual functional acceptance, explicitly tied to the tested candidate. Production release remains NO-GO. Educational alpha publication is planned but has not yet occurred.

## Constraints

- No production application code changes.
- No new features or security-policy changes.
- Preserve historical records and all existing candidates.
- No version bump.
- No installation, packaging, staging, commit or push.
- No automated antivirus changes.
- Do not silently redact or rewrite historical prompts.
- Do not claim execution or acceptance for unexercised cases.

Minimal packaging-metadata generation and documentation-validation fixture changes are authorized.

## Validation and deliverables

- Validate internal links, technical claims and Markdown formatting.
- Execute the relevant PowerShell documentation/deployment integrity tests under supported PowerShell hosts.
- Avoid unrelated full test-suite repetition.
- Provide a finding-by-finding remediation status.
- Identify any remaining publication blockers.
- Generate a cumulative review diff, including new remediation files, inside `Vergil Review/`.
- Report the recommended disposition of untracked artifacts and any publication-sensitive content.
- Provide final Git status and request independent review before commit.

Do not generate a new release candidate until remediation has been independently reviewed and committed.

> Publication note (015J-R2). This copy generalizes local paths and workspace references. The verbatim original is preserved privately. Historical instructions and observations belong to the original task.
