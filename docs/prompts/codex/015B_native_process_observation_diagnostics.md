# VERGIL — Task 015B: Native Process Observation Diagnostics

## Objective

Prepare a minimal, standalone Windows diagnostic procedure addressing the unresolved native timestamp anomaly identified in Task 015A.

Do not repeat the previous source investigation.

## Scope

Investigate the following reported condition:

`Exit time for PID ... precedes its creation time.`

Prepare a self-contained PowerShell 5.1 diagnostic script using controlled, short-lived test processes.

The diagnostic must reproduce the relevant observation sequence used by VERGIL and collect:

- Process identity and creation time.
- Raw native creation and exit FILETIME values.
- GetExitCodeProcess results.
- GetProcessTimes results.
- Process-object termination signaling, where available.
- Monotonic and UTC observation timestamps.
- Relevant native API errors.
- Subsequent bounded observations when contradictory evidence occurs.

Include a minimal scenario involving a known child process terminating during observation.

Use a bounded number of iterations and a limited execution duration.

## Restrictions

- Do not modify production code, existing tests, or repository files.
- Do not execute the diagnostic yet. Return it for independent review and owner execution.
- No administrative privileges.
- No real software installations or updates.
- No Windows configuration changes.
- No forced process termination.
- No deployment state access or manipulation.
- No commits or pushes.
- Preserve all existing 011C safety invariants.

## Deliverable

Return only:

1. A concise explanation of the diagnostic approach.
2. The complete standalone PowerShell diagnostic script.
3. Execution instructions.
4. Expected output and interpretation criteria.
5. Diagnostic limitations.

If the original anomaly cannot be reproduced, explicitly retain the root cause as unconfirmed.

Avoid unrelated analysis, architectural redesign, and repetition of Task 015A findings.

Conclude with:

`DIAGNOSTIC SCRIPT PREPARED — OWNER REVIEW REQUIRED`