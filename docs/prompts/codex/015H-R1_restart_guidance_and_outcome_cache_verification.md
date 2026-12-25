VERGIL — Task 015H-R1: Conditional restart guidance and outcome cache verification [Sanitized public derivative - 015J-R2]
Baseline and objective
Expected committed baseline: 8448ebc348a97ad21406be1742672c3dcddc8721. Task 015H is implemented but not committed; reported validation: 591 managed tests and 35 frontend tests passed. The independent review identified two potential P2 findings. Neither is to be treated as automatically confirmed.

Preserve all existing 015H changes, untracked prompts and review reports. Verify only the following findings. Do not reopen the WinGet engine or expand the task scope.
Finding 015H-F01 — Restart guidance while an installer is still active
Inspect SecurityPage.tsx, SecurityUpdateService.RestartNotices and the existing recovery/boot evidence.

Reproduce a mixed batch where:
1. An earlier package conclusively finishes with a deferred restart requirement.
2. A later package has a confirmed still-active installer descendant and the batch stops with unresolved reconciliation.
3. The consolidated restart notice is rendered after the batch stops.
Determine whether the UI gives immediate manual restart instructions despite positive evidence of an active installer. Assert that the outstanding restart requirement remains visible, but that immediate restart instructions do not encourage interrupting a confirmed active installation. Show appropriate guidance to wait/check installer status instead.

Include controls for a normal completed batch with deferred restart, a legitimate prerequisite stop, an installer-initiated restart, and unresolved historical evidence for which the existing verified recovery policy may require a reboot. Do not blanket-suppress restart/recovery guidance for all unresolved operations. Distinguish confirmed active installers from historical uncertainty with no currently observed active process. Use existing structured evidence; do not infer safety from absence of messages or from UI state alone. Never change the existing execution/stop/recovery authorization policy.
Finding 015H-F02 — Outcome cache consistency after reconciliation
Inspect the newly introduced _outcomes cache, LoadUpdateOutcomes, ApplySelectionPolicy, RestartNotices and the existing durable reconciliation transition paths.

Use deterministic persisted fixtures to determine whether a successfully reconciled operation that reaches an eligible terminal state is reflected immediately in the current service instance, before any application restart. Exercise the same path during startup reconciliation after cache hydration where applicable. Compare current-instance and reopened-instance selection policy and restart notices for the same persisted state. Verify that an older outcome cannot incorrectly remain authoritative after a newer eligible terminal outcome has been durably committed.

Include negative controls for unresolved or user-acknowledged historical uncertainty, rejected/failed durable transitions and unchanged historical records. Do not turn recovery acknowledgement into verified success, manufacture restart evidence, weaken failure handling or expose blocked packages. Preserve the existing authoritative filtering of records. If confirmed, synchronize only the necessary cache entries from successfully committed authoritative records, using the existing synchronization and persistence boundaries; avoid broad queries or cache redesign unless genuinely necessary and separately authorized.
Decision gate (independent for each finding)
- Inspect the real implementation and add deterministic regression tests against the current 015H state before changing production code.
- If a finding is NOT CONFIRMED, do not change production code for it. Keep meaningful additional coverage and explain why it is not reproducible.
- If CONFIRMED, record the failing test and exact root cause, apply the smallest necessary correction, and demonstrate that the same regression test now passes.
- Treat a finding that cannot be checked with available evidence as UNVERIFIED, not as PASS. Report the reason and stop rather than inventing a correction.
Safety and scope restrictions
- Preserve the validated 17-package batch behavior, exact process identity correlation, restart dispositions, durable uncertainty, recovery guards, native authorization, WinGet hash checks, pin handling and explicit separate retry confirmation.
- No restart or installer termination, no automatic retry/shutdown, no privileged restart pathway, no live WinGet operations, no packaging, no installation, no version change and no changes to antivirus settings.
- No unrelated refactoring, no new schema migration or background services, no changes to native snapshot parser, deployment scripts, privileged worker or host privilege boundaries. Do not weaken existing test assertions to pass.
- No Git staging, commits or pushes. Stop on unexpected conditions.
Workspace organization (binding)
Repository: REPO_ROOT. External archive: ARCHIVE_ROOT.

Archive this complete prompt at docs/prompts/codex/015H-R1_restart_guidance_and_outcome_cache_verification.md. Keep review diffs in Vergil Review/, review reports in docs/reviews/, source and tests in their existing locations, and generated external diagnostic evidence (only if needed) in ARCHIVE_ROOT/diagnostic-evidence/ under a unique task-specific directory. Existing packaging output remains in VERGIL/release/; candidate, acceptance, data backup, legacy release and final distribution artifacts stay in their designated VERGIL-archive categories. Do not relocate any existing files or deferred Stage B artifacts, and do not create new top-level VERGIL artifact directories under WORKSPACE_ROOT.
Validation and final report
Run focused regression tests, then the complete managed suite and relevant existing frontend validation workflow, including mounted UI tests for F01 and persistence/reconciliation tests for F02. Run git diff --check and inspect the cumulative 015H + 015H-R1 diff. Preserve the original 015H test coverage and report any limitations honestly.

For each finding report: CONFIRMED / NOT CONFIRMED / UNVERIFIED; pre-fix evidence; minimal change, if necessary; post-fix results. Include full test results, modified files, preserved safety invariants, prompt archive path, final Git status and exact commands to generate a uniquely named cumulative review artifact in Vergil Review/ including new relevant source/test files. Stop after validation. Independent review precedes committing or packaging.

Minimize unnecessary token consumption. Do not investigate unrelated issues.

> Publication note (015J-R2). This copy generalizes local paths and workspace references. The verbatim original is preserved privately. Historical instructions and observations belong to the original task.
