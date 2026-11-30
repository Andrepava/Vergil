# VERGIL — Task 007: Windows Maintenance

## Objective

Implement the existing Maintenance section using the established privilege infrastructure, SQLite persistence, diagnostics and UI.

Implement directly. Read only the files and requirements relevant to this task.

## 1. Temporary file cleanup

Implement a safe standard-user cleanup workflow:

- Preview eligible files, file count and estimated recoverable space.
- Restrict cleanup to explicitly allowlisted current-user temporary directories.
- Exclude active, locked, recently modified, protected and application-critical files.
- Exclude symbolic links, junctions, reparse points and hard-linked files.
- Validate canonical paths and filesystem object identity during preview and immediately before deletion.
- Prevent path traversal and filesystem race conditions. Use handle-based validation and deletion where necessary.
- Delete only the individually approved candidates, never recursively delete an entire directory.
- Skip files that changed after preview or cannot be safely validated.
- Report actual deleted bytes, skipped files and failures.

Never clean Windows system directories, personal documents, Downloads, browser profiles, registry entries or Prefetch.

Do not elevate temporary file cleanup.

## 2. Recycle Bin

Implement preview and emptying through documented Windows Shell APIs.

- Show item count and estimated recoverable space.
- Require explicit confirmation.
- Explain that emptying the Recycle Bin is irreversible.
- Operate under the current standard-user identity.
- Never empty automatically.

## 3. Windows maintenance and repair

Integrate only these fixed administrative operations:

- DISM /Online /Cleanup-Image /StartComponentCleanup
- DISM /Online /Cleanup-Image /RestoreHealth
- SFC /scannow

Reuse existing diagnostic results to present relevant recommendations.

Require individual review and explicit confirmation before execution. Explain the purpose, consequences, expected duration and possible restart requirements.

Never invoke /ResetBase, automatic restarts, forced disk repairs or arbitrary commands.

RestoreHealth may use Windows Update. Disclose this before execution.

## 4. Privileged execution and servicing lifecycle

Reuse Vergil.Launcher, Vergil.Elevated and authenticated IPC with strictly typed operation allowlists.

Before enabling servicing operations, resolve the existing JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE interaction with SFC and DISM child processes.

Ensure authorized servicing operations are not forcibly terminated by:

- Closing VERGIL.
- Switching monitoring modes.
- IPC disconnection.
- Worker or launcher shutdown.
- Application crashes.

Preserve privileged helper isolation and prevent new privileged requests after the desktop session ends.

Do not globally weaken process containment or permit arbitrary child-process execution.

Verify the lifecycle using harmless simulated servicing processes. Apply the same protection to existing diagnostic SFC/DISM operations.

If safe servicing lifecycle behavior cannot be established, leave the affected operations disabled and report the blocker.

Prevent overlapping servicing operations. Do not provide force-cancellation once servicing has started.

## 5. Maintenance UI

Activate the existing Maintenance page with a clear workflow:

1. Select operation.
2. Preview or review.
3. Explicit confirmation.
4. Execution and progress.
5. Result and details.

No destructive operations preselected.

Keep selection and execution states visually distinct. Show actual progress where available; otherwise use an indeterminate indicator.

Present completed, partially completed, failed, skipped and inconclusive results accurately.

Persist operation results and relevant events using SQLite and Activity Log.

Never automatically execute diagnostic recommendations.

## 6. Verification

Add focused tests for:

- Cleanup allowlists and path containment.
- Reparse points, hard links and changed files.
- Preview and confirmation enforcement.
- Locked-file handling.
- Unauthorized IPC and forbidden arguments.
- Non-overlapping servicing execution.
- Safe launcher/worker shutdown during simulated servicing.
- Persistence and result classification.

Use isolated temporary test directories and simulated command execution.

Build the complete solution and run the test suite.

Perform standard-user runtime verification of non-destructive previews.

Do not delete actual user files, empty the actual Recycle Bin or execute real Windows repairs during development testing.

Republish affected elevated components and provide exact manual deployment instructions.

Update only directly affected documentation.

## Constraints

- No automatic maintenance or repair.
- No arbitrary elevated commands.
- No registry cleaning.
- No Prefetch deletion.
- No service disabling.
- No forced process termination.
- No automatic restart.
- No additional drivers or PawnIO.
- No disabling Windows security protections.
- No broad repository review.
- No parallel subagents.
- No unrelated refactoring.
- No commits or pushes.

Deliver a functional, controlled Windows Maintenance section with concise implementation, verification and deployment results.