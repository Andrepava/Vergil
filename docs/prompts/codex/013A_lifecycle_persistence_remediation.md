# Task 013A — Lifecycle & Persistence Remediation

## 1. Baseline and authorization

Project: VERGIL 0.1.0-alpha.

Branch: main.

Expected starting HEAD:
6abe53e8aacab71b75ea3c23e40a08ab8e8765e2

Independent verification tasks 012A–012F are complete.

The project has entered its final corrective implementation phase.

Verify the starting revision and working-tree status. Existing untracked Codex prompt documents are permitted and must be preserved.

You are authorized to modify production code and regression tests within the assigned scope.

You are not authorized to commit, push, package, install, or deploy the application.

Global release status remains NO-GO.

## 2. Objective

Correct all six assigned findings through direct implementation.

This is an implementation task, not another audit.

The required result is working software with correct lifecycle coordination, reliable persistence, truthful operation outcomes, and preserved functional capabilities.

Do not conduct another comprehensive repository review.

Use the supplied findings as the implementation basis. Inspect only the necessary production paths, contracts, consumers, and regression tests.

## 3. Mandatory functional preservation

All existing intended functionality must remain operational.

Do not resolve defects by:

- Disabling maintenance operations.
- Removing selected-file cleanup.
- Removing history clearing.
- Disabling telemetry persistence.
- Disabling startup registration.
- Disabling WinGet reconciliation.
- Preventing users from leaving durably handed-off Windows servicing operations running.
- Hiding controls.
- Silently dropping accepted work.
- Weakening security or authorization requirements.
- Introducing disproportionate operational restrictions.

The application must remain responsive.

Temporary coordination while an accepted in-process operation completes is permitted, provided that normal exit remains available afterward.

A genuine platform limitation or unresolved functional conflict must be reported explicitly rather than addressed through unilateral feature removal.

Prefer the smallest coherent implementation.

## 4. Assigned findings

### IV-012B-01 — Persistence shutdown can be bypassed

Severity: P1.

The desktop can reach Application.Shutdown while deferred disposal and SQLite persistence draining remain incomplete.

Relevant baseline locations:

- WebViewBridgeDispatcher.cs:551,705
- MainWindow.xaml.cs:691
- ReliabilityCorrections011BR1Tests.cs:1012

Required correction:

Coordinate explicit application exit, active bridge handlers, service shutdown, and persistence draining.

Do not dispose resources still required by active handlers.

Do not report successful clean shutdown when persistence has not completed.

Keep the UI responsive during asynchronous shutdown coordination.

Ensure accepted writes are either durably completed or their unresolved state is explicitly represented.

Do not solve this by simply increasing an arbitrary timeout.

Coordinate this correction with IV-012F-01.

Required regression coverage:

- Idle application shutdown.
- Pending persistence writes.
- Bridge handler exceeding the previous drain timeout.
- Actual shutdown coordination rather than a fixture that artificially keeps the process alive.
- Explicit incomplete or unsuccessful persistence shutdown.
- Correct resource disposal ordering.

### IV-012B-02 — Failed telemetry clear loses dequeued samples

Severity: P2.

A failed telemetry-clear operation can discard samples already removed from the pending persistence queue, without accounting for the loss.

Relevant baseline locations:

- SqlitePersistenceStore.cs:1239,1352

Required correction:

Preserve or correctly process pending samples when a clear operation fails.

Maintain the intended ordering between accepted samples and clear operations.

A successful clear must retain its existing semantics.

Do not reintroduce deleted historical samples following a successful clear.

Do not silently lose samples following a failed clear.

Required regression coverage:

- Clear failure with queued samples.
- Successful clear with queued samples.
- Samples accepted after the clear boundary.
- Correct ordering and persistence accounting.
- No resurrection of successfully cleared history.

### IV-012B-03 — Late clear completion leaves session history inconsistent

Severity: P2.

A clear operation can initially return an indeterminate result and subsequently commit successfully, while session history remains stale.

Relevant baseline locations:

- SqlitePersistenceStore.cs:3645
- WebViewHostSecurity.cs:882

Required correction:

Associate session-history invalidation with the actual successful persistence commit, including late completion.

Do not invalidate history solely because a clear was requested.

Do not represent an indeterminate operation as successfully completed.

Maintain the existing distinction between confirmed success, failure, and uncertainty.

Preserve correct handling of samples accepted after the clear boundary.

Required regression coverage:

- Immediate successful clear.
- Failed clear.
- Initially indeterminate clear that subsequently commits.
- Initially indeterminate clear that subsequently fails.
- Consistency between session history and persisted history.
- Preservation of subsequent legitimate samples.

### IV-012B-04 — Unreadable startup registration is interpreted as disabled

Severity: P2.

An unreadable Windows startup registration can produce a false result that is subsequently persisted as a disabled user preference, even though the actual registration remains present.

Relevant baseline locations:

- WindowsStartupRegistrar.cs:219,254
- WebViewHostSecurity.cs:1530

Required correction:

Distinguish confirmed absence, confirmed registration, and unavailable or indeterminate registry evidence.

Do not overwrite a valid existing preference merely because registry inspection failed.

Report the operation outcome truthfully.

Preserve the ability to enable and disable startup registration directly.

Preserve registration ownership checks.

Required regression coverage:

- Existing enabled registration.
- Confirmed absent registration.
- Registry access failure.
- Failed registration modification.
- Preservation of the previous preference after an indeterminate result.
- Successful enable and disable operations.

### IV-012B-05 — Failed WinGet reconciliation read appears as an empty backlog

Severity: P2.

A persistence read failure can produce an empty unresolved-operation list and a misleading message stating that no unresolved WinGet operations remain.

Relevant baseline locations:

- SecurityUpdateService.cs:1303,1871,1914
- SoftwareUpdateReconciliation.cs:1047

Required correction:

Distinguish a successfully queried empty backlog from an unavailable backlog.

Propagate the failure or indeterminate state through the existing reconciliation and presentation paths.

Preserve the existing independent admission protections.

Keep WinGet reconciliation and update functionality operational.

Do not claim that recovery is complete when the relevant records could not be read.

Required regression coverage:

- Successful empty backlog.
- Successful nonempty backlog.
- Failed backlog read.
- Accurate user-facing reconciliation state.
- Successful recovery after persistence availability returns.

Do not implement the separate WinGet process-tracking or HRESULT findings assigned to subsequent remediation tasks.

### IV-012F-01 — Normal exit can interrupt accepted destructive work

Severity: P2. Release blocker.

MaintenanceService launches RunOperationAsync on the thread pool and returns Started before the operation finishes.

The bridge can report zero active handlers while selected-file deletion is still in progress.

MaintenanceService.Dispose does not wait for the accepted operation to complete.

Application shutdown can therefore close SQLite and terminate the application after approved files have been deleted but before the corresponding outcome is durably recorded.

Relevant baseline locations:

- MaintenanceService.cs:533,643,1452,2290
- WebViewBridgeDispatcher.cs:538
- MainWindow.xaml.cs:675

Required correction:

Register accepted in-process operations before returning acceptance.

Close admission appropriately when explicit application exit begins.

Asynchronously coordinate completion of accepted in-process destructive operations and submission of their final results before draining persistence.

Do not confuse completion of a bridge request with completion of the operation it initiated.

Keep the UI responsive.

For detached servicing or WinGet operations, preserve the ability to exit once their durable handoff is established.

Do not require the desktop application to remain open until all external Windows operations finish.

Preserve selected-file validation, existing confirmation requirements, deletion scope, and accurate result accounting.

Integrate this correction with IV-012B-01 rather than creating independent competing shutdown mechanisms.

Required regression coverage:

- Hold a disposable cleanup after the bridge response and before result submission.
- Request normal application exit.
- Verify that required persistence resources remain available.
- Verify asynchronous shutdown coordination.
- Verify that the actual deleted, skipped, and failed counts are durably recorded.
- Verify idle exit.
- Verify exit after an established durable servicing handoff.
- Verify that shutdown does not accept additional destructive work after admission has closed.

## 5. Original finding preservation

The assigned corrections must preserve the relevant guarantees introduced during 011B, particularly:

- V-12: Reliable persistence.
- V-24: Dispatcher shutdown and resource lifecycle.
- V-26: Correct export behavior.
- V-29: Startup settings consistency.

Consult the original requirements only where needed to understand an existing contract.

Do not reopen unrelated findings.

## 6. Implementation order

Use the following sequence unless concrete source dependencies require a different order:

1. Coordinate IV-012B-01 and IV-012F-01 as one lifecycle correction.
2. Coordinate IV-012B-02 and IV-012B-03 as one persistence-clear correction.
3. Correct IV-012B-04.
4. Correct IV-012B-05.
5. Execute focused regression verification.

Reuse existing abstractions where appropriate.

Avoid unnecessary new frameworks, dependencies, background services, or broad refactoring.

## 7. Verification requirements

Implement regression tests that exercise production behavior.

Where practical, establish that the regression reproduces the defect before the correction and passes afterward.

Execute focused tests covering the changed behavior and affected existing regressions.

Build the affected components where the environment permits.

Do not rely exclusively on source-string assertions, mocked success responses, or tests that reproduce the implementation's assumptions.

Do not weaken existing tests or replace meaningful assertions with permissive expectations.

If the execution environment prevents compilation or testing:

- Record the exact command and failure.
- Distinguish an environmental limitation from an implementation failure.
- Do not investigate sandbox limitations extensively.
- Do not substitute stale cached binaries as evidence.
- Do not claim successful verification.

Do not execute destructive operations against actual user files.

Use disposable controlled fixtures.

Do not run real Windows servicing operations or install real software updates during this task.

## 8. Resource discipline and checkpoints

Avoid unnecessary analysis and repeated file inspection.

After each implementation group, provide a concise visible checkpoint containing:

- Finding IDs addressed.
- Production files modified.
- Implementation summary.
- Regression tests added or updated.
- Verification completed.
- Outstanding work.

Ensure the working tree remains recoverable if the usage limit interrupts the session.

Do not commit automatically.

Do not start unrelated work.

If interrupted, subsequent execution must resume from the existing working tree and completed checkpoints rather than restarting the implementation.

## 9. Final report

Return a concise implementation report containing:

### A. Baseline and final working-tree status

Include the starting revision and all modified files.

### B. Finding-by-finding results

For every assigned finding, report:

- Finding ID.
- Actual correction.
- Relevant source locations.
- Regression coverage.
- Verification result.
- Status: CORRECTED AND VERIFIED, CORRECTED BUT NOT RUNTIME VERIFIED, PARTIALLY CORRECTED, or UNRESOLVED.

Do not omit any assigned finding.

### C. Functional preservation

Explicitly confirm, with evidence, whether the following capabilities remain operational:

- Selected-file cleanup.
- Normal application exit.
- Telemetry persistence.
- History clearing.
- Startup registration.
- WinGet reconciliation.
- Exit after durable external-operation handoff.

Identify any functional change or limitation.

### D. Test evidence

List the actual commands executed, results, and environmental blockers.

Distinguish newly executed tests from previously reported results.

### E. Remaining dependencies

Identify only relevant dependencies assigned to later remediation tasks.

### F. Conclusion

State whether all six assigned corrections have been implemented and whether the changes are ready for targeted review and owner-authorized consolidation.

Do not claim that the overall application is release-ready.

## 10. Restrictions

No feature removal or functional degradation.

No security weakening.

No unrelated architectural redesign.

No new comprehensive audit.

No automatic commit or push.

No package generation or deployment.

No modification of unrelated project files.

Do not begin Task 013B.

Stop after completing the implementation and returning the report.

Global release status remains NO-GO.