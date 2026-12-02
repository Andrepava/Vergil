# TASK 011C-R4 — Durable Evidence Preservation

Expected HEAD: `97993151de81647a32d39a663bb821a9c7a5f318`.

Preserve all existing uncommitted changes.

Previous reported baseline: 336 passing managed tests.

## Confirmed residual defect

The cumulative source review identified one remaining evidence-preservation defect affecting interrupted WinGet recovery:

1. `ProcessTreeObservationIncomplete` exists on `DurableSoftwareUpdateOperationRecord` but is not persisted or restored by SQLite.
2. `DescendantEvidenceCorrupted` is represented by a sentinel only when the descendant list is empty. Corruption evidence can disappear when valid descendant identities are also present.
3. `ReconcileSoftwareUpdatesInternal` prioritizes SQLite records over matching in-memory records, potentially discarding newer uncertainty evidence after a failed durable write.

These conditions can incorrectly remove the reboot requirement for interrupted-update recovery.

## Required correction

Modify only the relevant persistence mapping and reconciliation merge behavior.

- Persist and restore both historical evidence flags explicitly.
- Preserve both flags monotonically until authorized terminal recovery.
- Preserve all valid descendant identities alongside corruption evidence.
- Add non-destructive migration handling for existing local development v7 databases.
- Merge matching unresolved durable and in-memory records conservatively, preserving known process identities and historical uncertainty.
- Never discard newer in-memory uncertainty merely because an older durable record exists.
- Preserve existing native confirmation, live-process verification, reboot requirements, and durable terminal commitment.

Do not introduce a new persistence architecture.

## Regression tests

Using actual isolated SQLite databases, verify:

- Round-trip persistence of `ProcessTreeObservationIncomplete`.
- Corruption flag preserved alongside valid descendant identities.
- Subsequent upserts cannot silently clear either historical flag.
- Same-boot application restart cannot bypass the required Windows reboot when historical evidence was incomplete.
- Confirmed subsequent Windows reboot still permits eligible user-assisted recovery.
- Failed durable observation write followed by reconciliation preserves newer in-memory uncertainty.

Run targeted tests and the full managed regression suite.

## Strict scope

- Direct WinGet updates remain enabled.
- Direct temporary-file cleanup remains enabled.
- No changes to candidate classification, UI, Defender, Recycle Bin, or WinGet executable verification.
- No additional security requirements.
- No architectural redesign.
- No real system maintenance or software updates.
- No installation, packaging, commit, or push.
- Do not begin Task 011D.

Report exact changed files, test commands, results, and remaining limitations in the conversation.

Leave changes uncommitted.

Stop after correcting this specific defect.