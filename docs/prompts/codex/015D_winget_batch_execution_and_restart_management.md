# VERGIL — Task 015D: WinGet Batch Execution, Restart Management and Recovery UX

## 1. Objective

Remediate the batch execution, restart classification and recovery communication defects identified in Task 015A.

Allow verified, safely completed installations to proceed sequentially without unnecessary interruptions.

Aggregate deferrable Windows restart requirements and communicate them through a consolidated batch notification.

Preserve all existing installer execution and recovery safety guarantees, including the Task 015C process observation remediation.

## 2. Baseline

Verify the current branch, HEAD, working tree and committed Task 015C implementation.

Preserve existing investigation documents.

Task 015C has passed independent static review and 515 reported managed Release regression tests. Live WinGet acceptance remains outstanding.

Do not reopen the native process observation investigation or modify unrelated subsystems.

## 3. Authorized implementation scope

### A. Restart classification and batch continuation

Review:

- `WinGetOutputParser`
- `SecurityUpdateService`
- Relevant security update contracts
- Installed package version observation

Distinguish the following conditions explicitly:

| Condition | Required behavior |
|---|---|
| Verified successful installation | Continue |
| Successfully completed installer execution with demonstrably deferrable restart | Aggregate restart requirement and continue when safe |
| Restart required before installation can proceed | Stop batch and explain prerequisite |
| Restart already initiated | Stop further dispatch |
| Another installation already in progress | Stop further dispatch |
| Active or genuinely unverifiable installer activity | Preserve existing PendingReconciliation protection |
| Confirmed terminal execution with inconclusive package outcome | Report accurately and evaluate execution safety separately |

Verify the relevant WinGet and Windows Installer return-code semantics against authoritative Microsoft documentation.

Do not group restart initiation and deferrable restart requirements into an equivalent continuation decision.

Do not introduce automatic retries.

### B. Installation outcome integrity

Separate:

- Command outcome.
- Verified installer termination.
- Observed installed package version.
- Restart disposition.
- Batch continuation eligibility.

Ensure that parseable installed-version output from an unsuccessful query is not accepted as verified evidence.

A missing or mismatched installed version must not be reported as a verified installation.

Where a restart may legitimately be required before the new version becomes observable, represent the outcome accurately without falsely declaring completion.

Do not use version matching or exit code `0` to override unresolved installer activity.

### C. Restart text interpretation

Correct overly broad restart substring detection.

Explicitly test negative statements and application-only restart instructions, including:

- `No restart required.`
- `Restart the application.`
- `Nessun riavvio richiesto.`

Do not infer a Windows reboot requirement merely from ambiguous text.

Preserve conservative treatment of unrecognized outcomes.

### D. Consolidated batch reporting

Accumulate verified deferrable restart requirements throughout the batch.

At normal completion or early interruption, provide one consolidated summary containing:

- Verified successful updates.
- Failed, skipped and inconclusive outcomes.
- Pending reconciliation outcomes.
- Deferred Windows restart requirements.
- Prerequisite or initiated restart conditions.
- Packages withheld from execution.

Earlier restart requirements must remain visible if a subsequent update fails or becomes unresolved.

Ordinary deferrable restart notifications must not interrupt sequential execution.

Preserve individual operation history for inspection and troubleshooting.

Do not restart Windows automatically.

### E. Recovery UX and localization

Correct the recovery feedback defects identified in Task 015A.

Requirements:

- Clearly distinguish a Windows reboot required for installer completion from a Windows reboot required for safe lock recovery.
- Prominently communicate when a verified Windows reboot is required before recovery.
- Do not offer actionable recovery when backend eligibility is false or unavailable.
- Disable an already expanded recovery action if eligibility subsequently changes.
- Preserve native desktop authorization and fresh backend eligibility verification.
- Distinguish historical process observations from current activity.
- Preserve inconclusive historical installation outcomes following authorized lock removal.
- Provide equivalent English and Italian messages.

Prefer structured reason identifiers and parameters over fragile translation of arbitrary backend diagnostic strings.

Keep implementation consistent with the existing UI and bridge architecture.

## 4. Mandatory safety constraints

Preserve:

- Task 015C termination verification.
- Existing R3/R4 durable uncertainty guarantees.
- Exclusive installer execution.
- Standard-user WinGet execution.
- Package and executable identity validation.
- Native desktop authorization.
- Fresh backend verification before lock recovery.
- Durable state transitions.

Do not introduce:

- Forced installer termination.
- Automatic update retries or reboots.
- Concurrent installers.
- Unconditional lock removal.
- Executable-name exemptions.
- Retrospective clearing of historical uncertainty.
- Success classification based solely on WinGet exit code.

Do not attempt to solve persistent application descendants by weakening the observation policy. Document any remaining limitations for live acceptance.

## 5. Required regression tests

Add targeted regression coverage for:

1. Sequential execution of multiple verified successful installations.
2. Multiple deferrable restart requirements aggregated into one final batch notification.
3. Restart initiation preventing subsequent package dispatch.
4. Prerequisite restart preventing subsequent package dispatch.
5. Conflicting installer activity preventing subsequent package dispatch.
6. Genuine unresolved execution preserving existing recovery protection.
7. Earlier deferrable restart requirements remaining visible after later batch interruption.
8. Missing, mismatched or unsuccessfully queried installed-version evidence.
9. Negative reboot statements and application-only restart instructions.
10. EN/IT recovery feedback equivalence.
11. Recovery controls becoming disabled when eligibility changes.
12. Correct batch summary counts and withheld package reporting.

Preserve all essential assertions of existing 011C and 015C safety tests.

Run the relevant targeted tests, full managed Release regression, frontend regression and applicable real-browser accessibility/interaction tests.

Record actual execution results and explicitly identify any tests that cannot be executed.

## 6. Out of scope

- Native process observation redesign.
- Unrelated refactoring.
- New optional application features.
- Deployment and installer changes.
- Release versioning or packaging.
- Live software upgrades.
- Changes to installed VERGIL.

## 7. Deliverable

Return a concise implementation report containing:

- Verified baseline.
- Modified files.
- Implemented restart and batch continuation decision matrix.
- Outcome verification changes.
- Recovery UX and localization changes.
- Safety invariants preserved.
- Regression tests added or updated.
- Actual build and test results.
- Remaining limitations.
- Final Git status.

Do not commit, push, deploy or publish a release.

Conclude with one of:

`IMPLEMENTATION COMPLETE — REVIEW REQUIRED`

`PARTIAL REMEDIATION — REVIEW REQUIRED`

`REMEDIATION BLOCKED — ADDITIONAL EVIDENCE REQUIRED`