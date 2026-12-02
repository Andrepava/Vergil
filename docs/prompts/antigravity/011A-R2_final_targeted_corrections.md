# TASK 011A-R2 — Final Targeted Corrections

## 1. Context and baseline

Project: VERGIL 0.1.0-alpha.

Expected branch: main.

Expected HEAD: b7de82f.

The working tree contains the uncommitted Task 011A and Task 011A-R1 implementations.

Preserve all existing changes.

The secondary source-level review of Task 011A-R1 produced favorable results for directory protection, mandatory native authorization, ACL policy equivalence, and full-client IPC shutdown coverage.

Two narrowly scoped issues remain.

Current release decision: NO-GO.

## 2. Authorized scope

Correct only:

- R-011A-03-R2 — Incorrect classification of negative IPC startup responses.
- R-011A-05 — Servicing capture-file sharing regression.

Do not reopen previously reviewed corrections unless strictly necessary to resolve these two issues.

Do not introduce unrelated features, architectural redesigns, dependencies, or refactoring.

## 3. R-011A-03-R2 — Negative IPC response classification

**Priority: P1 — Blocking**

Affected original findings: V-13 and V-15.

Primary files:

- `src/Vergil.Infrastructure/Privilege/ElevatedPipeTransport.cs`
- `src/Vergil.Elevated/PrivilegedRequestDispatcher.cs`
- `src/Vergil.Elevated/ElevatedDiagnosticRunner.cs`
- Relevant privileged operation contracts and regression tests.

### Confirmed review finding

`ClassifyScopedMutationStartExchange` currently classifies an authenticated negative response (`Ok=false`) as `NotStarted`.

However, `PrivilegedRequestDispatcher` catches exceptions across both operation invocation and response serialization.

Consequently, a negative authenticated response does not necessarily establish that the mutating operation was never accepted or started.

Response authenticity and execution-state certainty are separate properties.

### Required correction

- Return `NotStarted` only when sufficient evidence establishes that the mutation could not have been executed.
- Distinguish explicit pre-execution rejection from errors occurring after operation dispatch or acceptance.
- Treat uncertain post-dispatch errors as `Indeterminate`.
- Do not use free-text error messages as proof of non-execution.
- Ensure negative responses with missing or mismatched correlation cannot establish `NotStarted`.
- Ensure duplicate-request rejection cannot incorrectly imply that the original operation never started.
- Preserve response authentication and request correlation.
- Preserve the single-operation authorization scope and duplicate-execution prevention.
- Distinguish acknowledged job acceptance from confirmed detached process creation wherever relevant.
- Preserve the existing `PendingReconciliation` behavior and blocking of incompatible servicing operations.
- Never automatically retry an indeterminate mutation.
- Never forcibly terminate potentially active servicing processes.

Prefer the smallest reliable correction. A conservative classification of ambiguous negative responses as `Indeterminate` is acceptable.

Durable cross-restart reconciliation remains assigned to Task 011B.

### Required regression tests

1. Confirmed failure before request transmission returns `NotStarted`.
2. Authenticated and correlated rejection proven to precede execution returns `NotStarted`, if explicitly supported by the protocol.
3. Handler accepts or starts an inert simulated operation and then throws: result is `Indeterminate`.
4. Response construction or serialization fails after operation acceptance: result is `Indeterminate`.
5. Authenticated negative response with ambiguous execution state returns `Indeterminate`.
6. Negative response with missing or mismatched correlation cannot establish `NotStarted`.
7. Duplicate-request rejection does not establish non-execution of the original request.
8. Successful authenticated startup remains correctly classified.
9. Indeterminate startup produces `PendingReconciliation`, blocks incompatible servicing operations, and does not trigger an automatic retry.

Use inert simulated operations and deterministic failure injection.

## 4. R-011A-05 — Servicing capture-file sharing regression

**Priority: P2 — Mandatory correction**

Primary file:

`src/Vergil.Elevated/ServicingProcessLauncher.cs`

### Review finding

The servicing capture-file handle is created with access rights including:

- `GenericWrite`
- `DeleteAccess`
- `FileReadAttributes`

The subsequent capture-file reader uses `FileShare.ReadWrite` without `FileShare.Delete`.

Under Windows file-sharing semantics, a reader that does not permit delete sharing can conflict with an existing handle opened with DELETE access.

This may prevent capture-file reads while the detached servicing process holds its inherited handle.

### Required correction

Verify the actual behavior using a non-destructive Windows fixture.

Correct the access and sharing configuration so that:

- Capture output remains readable while an inert detached child process is actively writing.
- Existing exclusive `CREATE_NEW` behavior is preserved.
- Protected directory ownership and ACL validation remain intact.
- Capture-file identity and redirection protections remain intact.
- Only the intended handles are inherited.
- Safe handle-bound cleanup remains available for pre-launch failures.
- Existing files cannot be overwritten.
- Active servicing output is never deleted as part of failure cleanup.
- No additional access is granted to untrusted principals.

Choose the smallest technically justified correction.

Do not indiscriminately relax file-sharing restrictions. Distinguish file-sharing compatibility from filesystem authorization.

### Required regression tests

1. Create a capture file using the production capture-file configuration.
2. Launch an inert child process that inherits the intended output handle.
3. Read captured output before the child exits.
4. Verify that the child is still running during the successful read.
5. Verify subsequent output reads and final output after process exit.
6. Verify exclusive creation rejects existing capture files.
7. Verify safe cleanup on simulated pre-launch failure.
8. Verify existing directory security and process-containment regression tests remain passing.

A test that reads output only after the child exits is insufficient.

## 5. Safety constraints

All Task 011A and Task 011A-R1 safety constraints remain active.

- No real SFC, DISM, CHKDSK, or Windows servicing operations.
- No Defender scans or signature updates.
- No antivirus configuration changes.
- No installation or uninstallation.
- No destructive testing against real user data.
- No forced termination of active Windows servicing.
- No release packaging.
- No Git commit, push, tag, or publication.
- No weakening of existing security controls or legitimate tests.

Use isolated temporary fixtures and inert test processes.

## 6. Verification

Run the applicable regression suites and build validation.

Preserve the existing tests introduced by Task 011A and Task 011A-R1.

Previous reported baseline:

- Managed xUnit: 213 passed.
- Native C++: 128 passed.
- PowerShell 7.5: 53 passed.
- Windows PowerShell 5.1: 53 passed.
- Frontend typecheck and production build: passed.

Run the managed regression suite in full. Run native, PowerShell, and frontend validation where affected by the changes, and explicitly identify suites not rerun.

Do not report unexecuted tests as passed.

## 7. Completion report

Produce a concise report containing:

- Correction implemented for each of the two findings.
- Changed files and exact source locations.
- New regression tests.
- Exact build and test commands.
- Passed, failed, and skipped results.
- Remaining limitations.
- Final diff summary and working-tree status.

Explicitly confirm whether the capture file was successfully read while the inert detached child process remained active.

Do not declare independently verified or accepted status.

## 8. Stopping condition

Complete Task 011A-R2 only.

Leave all changes uncommitted.

Do not begin Task 011B.

V-15 remains open pending durable persistence and restart reconciliation.

The release decision remains NO-GO.

Proceed with the two targeted corrections and reproducible regression testing.