VERGIL — Task 015H: Batch restart notification, understandable outcomes and update actionability [Sanitized public derivative - 015J-R2]
Baseline and acceptance evidence
The approved and installed Windows x64 acceptance candidate is VERGIL 0.1.1-alpha, source commit 8448ebc348a97ad21406be1742672c3dcddc8721 (Task 015F and 015F-R1 approved; 582 managed tests passed).

Task 015G packaging and payload integrity passed. Owner-controlled installation succeeded and preserved existing application data. The live WinGet acceptance batch processed all 17 selected packages: 9 verified, 4 failed, 1 ignored, 3 inconclusive, 0 pending verification, 0 not started. No premature batch interruption was observed. Controlled recovery of a previously interrupted operation also succeeded after verified reboot evidence.

The subsequent refresh reported 6 available updates (5 selectable; one ambiguous), compared with 18 before the batch. Three inconclusive installations disappeared from the offered-update list; this is not by itself proof of exact installed versions. Live coverage of restart dispositions is not established by this batch. Avast compatibility without temporary exceptions remains pending and is out of scope.
Objective
Improve the user experience of the existing, already validated WinGet workflow without redesigning its orchestration, process identity checks, security boundaries, recovery or deployment mechanisms.

Investigate the actual implementation first. Reuse existing restart dispositions, durable records, reconciliation and UI components wherever possible. Distinguish confirmed defects from missing or incomplete user-facing functionality. Do not assume a restart was required in the observed live batch without evidence.
A — Restart notification at the END of the batch (mandatory)
- When an update has a verified deferred restart requirement and continuing is safe, continue the batch according to the existing policy. Do not interrupt the batch or display a per-package restart modal merely because a restart is deferred.
- At the end of the batch, including a legitimate early terminal stop, show a clear, consolidated Italian notification if a restart is actually required. Distinguish a restart needed to complete updates from a prerequisite restart that prevented further execution, and a restart already initiated by Windows or an installer.
- Offer the user an explicit choice to restart now or later where an existing, appropriately authorized safe restart mechanism is available. If there is no such mechanism, display actionable instructions to restart Windows manually and allow postponement; do not introduce a new privileged execution path or undocumented shell command merely to provide a button.
- Never restart automatically, force a restart, or bypass user consent. Do not request a reboot solely because an update failed or its version could not be verified.
- Preserve the indication of an outstanding restart across closing/reopening VERGIL and application restarts. Do not mistake restarting the application for restarting Windows. Reuse the existing boot session evidence and durable operation state.
- Preserve existing safety distinctions and stop/continue semantics for deferred, prerequisite and initiated restart dispositions, genuine process-tree uncertainty, interrupted operations and failed updates. Do not weaken existing guards.
B — Understandable localized outcomes (mandatory)
In Operazioni di Sicurezza e Aggiornamento Recenti, make the primary status and Ultimo risultato concise, understandable, accurate Italian. Apply equivalent summaries in the relevant update and batch UI. Preserve raw WinGet exit codes, original output, technical diagnostics and historical evidence behind Ispeziona or the existing details UI. Do not rewrite or discard recorded evidence.

Use structured status/reason information already available rather than guessing from arbitrary localized output. Prefer clear fallback wording when the reason cannot be verified. Examples from the live acceptance:
Package / observed result	Suggested user-facing explanation
Logi Tune / WinRAR: 0x8A150010, no applicable installer	Nessun installer applicabile disponibile per questa installazione.
WeMod: 0x8A150011, installer hash mismatch	Installazione bloccata: verifica di integrità non superata.
Microsoft.PowerShell: 0x8A15002B, installer technology mismatch	L'aggiornamento richiede una reinstallazione manuale.
ODBC Driver 17: 0x80070020, file in use	Un file necessario è in uso da un altro processo. Riprovare dopo aver risolto il conflitto.
Python Launcher / rekordbox: successful WinGet output, multiple installed-version rows	Installazione segnalata riuscita; impossibile verificare univocamente la versione finale.
GameInput: requested 4.1.327, observed 4.1.327.0	Versione rilevata differente da quella richiesta; esito non completamente verificato.
Do not treat every different version string as equivalent; numeric version normalization is outside this task unless already supported by the established policy. Distinguish verified success, definitive failure, skipped/manual-action cases, terminal inconclusive results and unresolved safety-critical reconciliation. Do not misrepresent success or automatically unlock safety-critical operations.
C — Post-reboot feedback in Recent Operations (mandatory UX requirement, conditional on evidence)
- When VERGIL is next opened or the relevant view is refreshed after a genuine subsequent Windows reboot, use the existing boot-session evidence and reconciliation workflow to determine the status of relevant previously restart-pending updates.
- Show a concise, dismissible or appropriately scoped notice in Operazioni di Sicurezza e Aggiornamento Recenti, e.g. Riavvio di Windows verificato. If and only if the relevant updates have also been independently verified by the existing reconciliation policy, say that they were verified after the reboot. If they remain uncertain, state this explicitly and offer the existing status verification/recovery path where appropriate.
- Do not claim aggiornamenti consolidati merely because a reboot was observed. Do not convert an uncertain installation into verified success without evidence.
- Support the case in which the user does not open VERGIL immediately after restarting: the next normal launch can observe durable state and present the correct information. Do not add a background service, automatic startup registration, scheduled task, background polling after shutdown or any requirement for VERGIL to be running at reboot. Windows update completion must not depend on VERGIL being open.
- Avoid repeatedly showing stale or already acknowledged notifications. If verification requires an explicit user action under existing policy, display that action rather than bypassing the policy.
D — Available versus actionable updates (narrow follow-up from the live acceptance)
The refresh after the live batch still offered Logi Tune, WinRAR, PowerShell, WeMod, ODBC Driver and an already unselectable ambiguous Zoom version.
- Clearly distinguish a catalog-offered update from an update currently actionable through VERGIL. The UI must not imply that WinGet can install a package solely because it appears in the available list.
- Based on the latest authoritative recorded outcome for the same package identity, source and installed/target version where available, mark definitive no-applicable-installer and installer-technology-mismatch cases as currently unavailable for ordinary batch selection or requiring manual intervention. Do not include such rows automatically when selecting all actionable updates. Make the reason visible in the update list.
- Hash mismatch must remain an integrity failure; never force, bypass or ignore the hash check. Mark the failed attempt clearly and do not silently retry it as part of an ordinary repeated batch. Provide a deliberate, safe user-controlled recheck/retry path that still uses the normal integrity validation. Do not auto-uninstall/reinstall third-party software to resolve installer mismatch.
- Keep transient failures (such as a file in use) distinguishable as retryable; never automatically run an update again without explicit user approval. Maintain current protections for ambiguous versions and pinned packages.
- Do not permanently blacklist or silently hide a package. A changed package/source/version/availability or a deliberate new verification/retry must allow the status to be reevaluated. A catalog manifest can change even if the target version does not; a plain refresh must not falsely assume that a previous definitive failure has been resolved. Use existing durable records rather than adding a broad package-management subsystem.
- Keep counts and bulk selection consistent and honest: available, actionable, unavailable/blocked, excluded/ambiguous, and retryable as appropriate. Do not change the behavior of already validated successful batch execution.
Required investigation and minimal implementation
1. Verify branch, approved baseline and current Git status. Preserve all existing untracked review reports and archived prompts from Tasks 015D, 015E-A, 015F-R1 and 015G. If HEAD has advanced only through documentation commits, verify the approved implementation is unchanged; stop on unexpected source changes.
2. Locate the existing restart dispositions, per-operation and batch summary fields, localization, durable reconciliation/boot identity logic, and update selection UI. Identify any already implemented functionality that only needs wiring or presentation. Inspect current data contracts and tests before editing.
3. Implement the smallest cohesive correction addressing A–D, using existing structured evidence and state wherever possible. Preserve established UI style and accessibility. No unrelated refactoring. If a persistence schema migration, new privilege boundary, or new restart mechanism is genuinely required, report the narrow necessity and request separate owner authorization rather than inventing it.
4. Add targeted deterministic regression tests before/with implementation. Include both positive and negative controls for mixed batches with deferred restart at the end, prerequisite/initiated restart, no restart evidence, inactive/active uncertainty, close/reopen without a Windows reboot, genuine reboot with verified and unverified outcomes, delayed next launch, localized summaries/raw details, non-actionable versus retryable selection and re-evaluation of updated package identity. Validate frontend/backend contract consistency. Preserve historical evidence and previous safety tests without weakening assertions.
5. Run targeted tests, the complete managed test suite and the existing relevant frontend validation workflow (if available). Use existing inert/mocked fixtures; do not run actual WinGet upgrades or reboot Windows. Verify git diff --check, review the cumulative diff and report all relevant build/test limitations. Do not claim live acceptance for this task.
Permanent workspace organization (binding)
Repository: REPO_ROOT
External archive: ARCHIVE_ROOT
Artifact	Authorized destination
Source / tests	VERGIL/src/, VERGIL/tests/
Codex prompts	VERGIL/docs/prompts/codex/
Antigravity prompts	VERGIL/docs/prompts/antigravity/
Review diffs	VERGIL/Vergil Review/
Review reports	VERGIL/docs/reviews/
Packaging output	VERGIL/release/
Acceptance payloads	ARCHIVE_ROOT/acceptance/
Candidate packages	ARCHIVE_ROOT/candidates/
External diagnostic evidence (if needed)	ARCHIVE_ROOT/diagnostic-evidence/
Data backups	ARCHIVE_ROOT/data-backups/
Historical releases	ARCHIVE_ROOT/legacy-releases/
Final distributions	ARCHIVE_ROOT/distribution/
Archive this complete prompt verbatim in docs/prompts/codex/015H_restart_notification_and_update_actionability.md. Do not create additional VERGIL artifact directories directly under WORKSPACE_ROOT. Do not move or overwrite existing artifacts, historical reviews, previous prompts, the approved candidate, installed application data or the deferred Stage B items. Any new external evidence must use a uniquely named folder in the designated archive category.
Binding restrictions
- No changes to the established WinGet process snapshot parser, handle/identity correlation, privileged worker or trusted deployment controls unless expressly authorized in a separate task.
- No unsafe restart behavior, forced execution, bypassed hashes, automated uninstallation or automatic retries.
- No new background service, startup registration, scheduled task or unnecessary architectural layer.
- No packaging, installation, live updates, reboot, antivirus configuration changes, version bump, publication or release.
- No unrelated documentation audit, workspace relocation or Stage B cleanup.
- No Git staging, commits or pushes. Preserve the owner-controlled workflow.
- Stop on unexpected conditions; report the exact issue and request authorization where needed.
Final deliverables
Provide a concise report with: baseline and preflight; findings for A–D (existing / missing / corrected / deferred with justification); exact UX behavior and state transitions; implementation and all changed/new files; targeted test results and full managed/frontend validation results; preserved safety invariants; prompt archival path; external evidence paths if any; final Git status; and remaining acceptance limitations. Provide a command to generate a complete review artifact containing the tracked diff and relevant new untracked source/test files for independent review. Stop after validation. Independent review precedes any commit, packaging or live acceptance.

Minimize unnecessary token consumption and preserve the validated behavior of the 17-package batch.

> Publication note (015J-R2). This copy generalizes local paths and workspace references. The verbatim original is preserved privately. Historical instructions and observations belong to the original task.
