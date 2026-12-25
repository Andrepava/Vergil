using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Messaging;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Security;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Targeted regression suite for Task 011C-R3 — Interrupted Update Recovery.
/// Uses isolated temporary SQLite databases, injected process/boot-session/confirmation providers,
/// and inert findstr.exe processes. Performs zero real software updates, forced process terminations,
/// or system reboots.
/// </summary>
public sealed class InterruptedUpdateRecovery011CR3Tests
{
    private const string TrustedWinGetExe = @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.24.0.0_x64__8wekyb3d8bbwe\winget.exe";

    // =========================================================================
    // 1, 11, 13. Successful user-authorized recovery when tracked processes are confirmed inactive;
    //            never Completed, never fabricates exit code or installed version, preserves evidence,
    //            records activity event, blocks stale overwrites, and performs no retry/kill/reboot.
    // =========================================================================

    [Fact]
    public async Task Recovery01_ConfirmedInactiveProcesses_DurablyCommitsUserAcknowledgedLockCleared_NeverCompleted_BlocksStaleOverwrite_AndLogsActivity()
    {
        string dbPath = CreateTempDbPath("r3-inactive-success.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset interruptedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-inactive-001",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: interruptedAt,
                processId: 424242,
                creation100ns: 133800000000000000L,
                bootId: 100,
                state: SoftwareUpdateReconciliationState.TimedOutPendingReconciliation,
                reason: "WinGet timed out during upgrade.");
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var inspector = new StubProcessInspector(pid => new UpdateProcessInspectionResult(
                RootStatus: UpdateProcessInspectionStatus.ProcessNotFound,
                ProcessId: pid,
                ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(),
                Detail: "Original PID 424242 and all tracked descendants are not running."));
            var bootProvider = new FixedBootSessionProvider(new WindowsBootSessionInfo(
                IsAvailable: true,
                BootTimeUtc: interruptedAt.AddHours(-2),
                BootId: 100,
                Source: "TestBootSession"));
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            var runner = new CountingWinGetCommandRunner();
            var versionProvider = new FixedPackageVersionProvider("2.0.0");

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner,
                processInspector: inspector,
                packageVersionProvider: versionProvider,
                mutationAuthorizer: authorizer,
                bootSessionProvider: bootProvider);

            // Confirm lock is active initially and matching package version alone did not clear it.
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            IReadOnlyList<DurableSoftwareUpdateOperationRecord> snapshotOps = service.GetStateSnapshot().UnresolvedWinGetOperations!;
            Assert.True(snapshotOps[0].RecoveryEligible);

            InterruptedUpdateRecoveryResponse resp = service.AcknowledgeAndClearInterruptedUpdateLock(
                "op-inactive-001",
                confirmed: true);

            Assert.True(resp.Cleared);
            Assert.False(resp.CancelledByUser);
            Assert.Equal("op-inactive-001", resp.OperationInstanceId);
            Assert.Equal("Contoso.AppA", resp.PackageId);
            Assert.False(resp.RebootEvidenceRequired);
            Assert.False(resp.RebootEvidenceEstablished);

            // Trusted native confirmation was invoked with exact operation & package identity.
            Assert.Equal(1, authorizer.RecoveryConfirmCalls);
            Assert.Equal("op-inactive-001", authorizer.LastOperationInstanceId);
            Assert.Equal("Contoso.AppA", authorizer.LastPackageId);
            Assert.Equal("2.0.0", authorizer.LastTargetVersion);

            // Unresolved lock removed both in memory and in SQLite.
            Assert.Empty(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Empty(store.QueryUnresolvedSoftwareUpdateOperations());

            // Verify durable terminal record in SQLite.
            DurableSoftwareUpdateOperationRecord persisted = Assert.Single(store.QueryRecentSoftwareUpdateOperations(10));
            Assert.Equal("op-inactive-001", persisted.OperationInstanceId);
            Assert.Equal(SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared, persisted.ReconciliationState);
            Assert.True(persisted.IsResolved);
            Assert.Equal(SecurityOperationStatus.Inconclusive, persisted.TerminalStatus);
            Assert.NotEqual(SecurityOperationStatus.Completed, persisted.TerminalStatus);
            Assert.Null(persisted.ExitCode); // Never fabricated!
            Assert.Null(persisted.ObservedInstalledVersionAfter); // Never fabricated!
            Assert.NotNull(persisted.RecoveryTimestampUtc);
            Assert.False(persisted.RebootEvidenceRequired);
            Assert.False(persisted.RebootEvidenceEstablished);
            Assert.Contains("UserAcknowledgedLockCleared", persisted.TerminalEvidence ?? string.Empty);

            // Truthful activity-log event recorded (flush before intentionally triggering a stale-write rejection).
            await store.FlushAsync();
            ActivityLogPageResult activity = store.QueryActivityEvents(new ActivityLogQuery(Category: "security", PageSize: 20));
            Assert.Contains(activity.Items, e =>
                e.EventType == "winget:interruptedUpdateLockCleared"
                && e.Details is not null
                && e.Details.Contains("op-inactive-001", StringComparison.Ordinal)
                && e.Details.Contains("Inconclusive", StringComparison.Ordinal));

            // Stale transition MUST NOT overwrite committed terminal recovery record.
            PersistenceWriteResult staleAttempt = store.SaveSoftwareUpdateOperationDurable(
                unresolved with { UpdatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(5), ReconciliationState = SoftwareUpdateReconciliationState.Running, IsResolved = false });
            Assert.False(staleAttempt.Succeeded);
            Assert.Empty(store.QueryUnresolvedSoftwareUpdateOperations());

            // Recent operation result must NEVER report Completed and must preserve null exit code/version.
            SecurityOperationResult latestResult = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.Inconclusive, latestResult.Status);
            Assert.NotEqual(SecurityOperationStatus.Completed, latestResult.Status);
            Assert.Equal(SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared, latestResult.ReconciliationState);
            Assert.Null(latestResult.ExitCode);
            Assert.Null(latestResult.InstalledVersionAfter);

            using var reopened = new SecurityUpdateService(new ActiveDefenderStub(), new InertElevatedClient(),
                persistenceStore: store, commandRunner: runner);
            var history = reopened.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.Inconclusive, history.Status);
            Assert.Equal(SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared, history.ReconciliationState);

            // No automatic retry occurred!
            Assert.Equal(0, runner.UpgradeCalls);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 2 & 13. Recovery rejected while original WinGet process (inert findstr.exe) is active;
    //         process is NEVER forcibly terminated.
    // =========================================================================

    [Fact]
    public void Recovery02_RejectedWhileOriginalProcessIsActive_AndNeverTerminatesInertProcess()
    {
        string dbPath = CreateTempDbPath("r3-active-root.db");
        Process? inertRoot = null;
        try
        {
            inertRoot = StartInertInputReader();
            var realInspector = new WindowsUpdateProcessInspector();
            long creation100ns = inertRoot.StartTime.ToFileTimeUtc();
            DateTimeOffset creationUtc = DateTimeOffset.FromFileTime(creation100ns).ToUniversalTime();

            using var store = new SqlitePersistenceStore(dbPath);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-active-root",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: creationUtc,
                processId: inertRoot.Id,
                creation100ns: creation100ns,
                bootId: 100,
                expectedExecutablePath: Path.Combine(Environment.SystemDirectory, "findstr.exe"));
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: realInspector,
                mutationAuthorizer: authorizer);

            InterruptedUpdateRecoveryResponse resp = service.AcknowledgeAndClearInterruptedUpdateLock("op-active-root", confirmed: true);

            Assert.False(resp.Cleared);
            Assert.False(resp.CancelledByUser);
            Assert.Equal(UpdateRecoveryReason.InstallerActive, resp.RecoveryReason);
            Assert.Contains("still running", resp.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, authorizer.RecoveryConfirmCalls); // Rejected BEFORE prompting user!
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
            Assert.False(inertRoot.HasExited); // NEVER forcibly terminated!
        }
        finally
        {
            SafeCleanupInertProcess(inertRoot);
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 3 & 13. Recovery rejected while tracked installer descendant (inert findstr.exe) is active;
    //         descendant is NEVER forcibly terminated.
    // =========================================================================

    [Fact]
    public void Recovery03_RejectedWhileTrackedDescendantIsActive_AndNeverTerminatesDescendant()
    {
        string dbPath = CreateTempDbPath("r3-active-descendant.db");
        Process? inertChild = null;
        try
        {
            inertChild = StartInertInputReader();
            var realInspector = new WindowsUpdateProcessInspector();
            long childCreation100ns = inertChild.StartTime.ToFileTimeUtc();
            DateTimeOffset childCreationUtc = DateTimeOffset.FromFileTime(childCreation100ns).ToUniversalTime();

            var trackedChild = new TrackedUpdateProcessIdentity(
                ProcessId: inertChild.Id,
                CreationTime100ns: childCreation100ns,
                ExecutableName: "findstr.exe",
                ImagePath: Path.Combine(Environment.SystemDirectory, "findstr.exe"));

            using var store = new SqlitePersistenceStore(dbPath);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-active-child",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: childCreationUtc.AddSeconds(-5),
                processId: 499999, // Root already exited
                creation100ns: childCreation100ns - 50_000_000L,
                bootId: 100,
                descendants: [trackedChild]);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: realInspector,
                mutationAuthorizer: authorizer);

            InterruptedUpdateRecoveryResponse resp = service.AcknowledgeAndClearInterruptedUpdateLock("op-active-child", confirmed: true);

            Assert.False(resp.Cleared);
            Assert.Contains("still active", resp.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, authorizer.RecoveryConfirmCalls);
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
            Assert.False(inertChild.HasExited); // NEVER forcibly terminated!
        }
        finally
        {
            SafeCleanupInertProcess(inertChild);
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 4. Recovery rejected when a known live correlated process cannot be verified.
    // =========================================================================

    [Theory]
    [InlineData(UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable, false, false)]
    [InlineData(UpdateProcessInspectionStatus.ProcessNotFound, true, false)]
    [InlineData(UpdateProcessInspectionStatus.ProcessNotFound, false, true)]
    public void Recovery04_RejectedWhenKnownLiveProcessCannotBeVerified(
        UpdateProcessInspectionStatus rootStatus,
        bool hasUnverifiableDescendant,
        bool snapshotIncomplete)
    {
        string dbPath = CreateTempDbPath($"r3-unverifiable-{rootStatus}-{hasUnverifiableDescendant}-{snapshotIncomplete}.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-5);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-unverifiable-001",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: now,
                processId: 51515,
                creation100ns: 133800000000000000L,
                bootId: 100);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var inspector = new StubProcessInspector(pid => new UpdateProcessInspectionResult(
                RootStatus: rootStatus,
                ProcessId: pid,
                ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(),
                HasUnverifiableDescendant: hasUnverifiableDescendant,
                Detail: "Simulated access-denied or incomplete live process observation.",
                ProcessTreeObservationIncomplete: snapshotIncomplete));
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: inspector,
                mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(new WindowsBootSessionInfo(true, now.AddHours(-1), 100, "Test")));

            InterruptedUpdateRecoveryResponse resp = service.AcknowledgeAndClearInterruptedUpdateLock("op-unverifiable-001", confirmed: true);

            Assert.False(resp.Cleared);
            Assert.Equal(0, authorizer.RecoveryConfirmCalls);
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 5. Missing or corrupted process identity without confirmed subsequent Windows reboot preserves lock.
    // =========================================================================

    [Theory]
    [InlineData("missing_pid", true)]
    [InlineData("corrupted_descendants", true)]
    [InlineData("missing_pid", false)]
    [InlineData("corrupted_descendants", false)]
    public void Recovery05_MissingOrCorruptedProcessEvidence_WithoutConfirmedReboot_PreservesLock(
        string corruptionMode,
        bool bootEvidenceAvailable)
    {
        string dbPath = CreateTempDbPath($"r3-missing-no-reboot-{corruptionMode}-{bootEvidenceAvailable}.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset interruptedAt = DateTimeOffset.UtcNow.AddHours(-2);

            DurableSoftwareUpdateOperationRecord unresolved = corruptionMode == "missing_pid"
                ? CreateUnresolvedRecord(
                    operationInstanceId: "op-missing-001",
                    packageId: "Contoso.AppA",
                    targetVersion: "2.0.0",
                    createdAtUtc: interruptedAt,
                    processId: null,
                    creation100ns: null,
                    bootId: 200)
                : CreateUnresolvedRecord(
                    operationInstanceId: "op-missing-001",
                    packageId: "Contoso.AppA",
                    targetVersion: "2.0.0",
                    createdAtUtc: interruptedAt,
                    processId: 61616,
                    creation100ns: 133800000000000000L,
                    bootId: 200);

            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            if (corruptionMode == "corrupted_descendants")
            {
                CorruptDescendantJsonInSqlite(dbPath, "op-missing-001");
            }

            WindowsBootSessionInfo currentBoot = bootEvidenceAvailable
                ? new WindowsBootSessionInfo(true, interruptedAt.AddHours(-1), 200, "SameBootSession")
                : new WindowsBootSessionInfo(false, null, null, "Unavailable", "Kernel boot time unavailable.");

            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(currentBoot));

            var op = Assert.Single(service.GetStateSnapshot().UnresolvedWinGetOperations!);
            Assert.False(op.RecoveryEligible);
            Assert.Equal(UpdateRecoveryReason.RebootRequired, op.RecoveryReason);
            InterruptedUpdateRecoveryResponse resp = service.AcknowledgeAndClearInterruptedUpdateLock("op-missing-001", confirmed: true);
            Assert.Equal(UpdateRecoveryReason.RebootRequired, resp.RecoveryReason);

            Assert.False(resp.Cleared);
            Assert.True(resp.RebootEvidenceRequired);
            Assert.False(resp.RebootEvidenceEstablished);
            Assert.Contains("reboot", resp.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, authorizer.RecoveryConfirmCalls);
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 6. Confirmed subsequent Windows reboot permits eligible user-assisted recovery.
    // =========================================================================

    [Theory]
    [InlineData("missing_pid")]
    [InlineData("corrupted_descendants")]
    public void Recovery06_ConfirmedSubsequentWindowsReboot_PermitsUserAssistedRecovery(string corruptionMode)
    {
        string dbPath = CreateTempDbPath($"r3-reboot-confirmed-{corruptionMode}.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset interruptedAt = DateTimeOffset.UtcNow.AddHours(-2);

            DurableSoftwareUpdateOperationRecord unresolved = corruptionMode == "missing_pid"
                ? CreateUnresolvedRecord(
                    operationInstanceId: "op-reboot-001",
                    packageId: "Contoso.AppA",
                    targetVersion: "2.0.0",
                    createdAtUtc: interruptedAt,
                    processId: null,
                    creation100ns: null,
                    bootId: 200)
                : CreateUnresolvedRecord(
                    operationInstanceId: "op-reboot-001",
                    packageId: "Contoso.AppA",
                    targetVersion: "2.0.0",
                    createdAtUtc: interruptedAt,
                    processId: 71717,
                    creation100ns: 133800000000000000L,
                    bootId: 200);

            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            if (corruptionMode == "corrupted_descendants")
            {
                CorruptDescendantJsonInSqlite(dbPath, "op-reboot-001");
            }

            // Positively established subsequent Windows reboot: BootId incremented (201 > 200) and BootTimeUtc > interruptedAt.
            var postRebootBoot = new WindowsBootSessionInfo(
                IsAvailable: true,
                BootTimeUtc: interruptedAt.AddMinutes(30),
                BootId: 201,
                Source: "NtQuerySystemInformation+PrefetchBootId");

            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(postRebootBoot));

            DurableSoftwareUpdateOperationRecord snapshotOp = Assert.Single(service.GetStateSnapshot().UnresolvedWinGetOperations!);
            Assert.True(snapshotOp.RecoveryEligible);
            Assert.True(snapshotOp.RebootEvidenceRequired);
            Assert.True(snapshotOp.RebootEvidenceEstablished);

            var notice = Assert.Single(service.GetStateSnapshot().WinGetRestartNotices!);
            Assert.True(notice.RebootVerified);
            Assert.Equal(snapshotOp.OperationInstanceId, notice.OperationInstanceId);
            Assert.False(service.ReconcileSoftwareUpdates(notice.OperationInstanceId).Attempted);
            Assert.Single(service.GetStateSnapshot().UnresolvedWinGetOperations!);

            InterruptedUpdateRecoveryResponse resp = service.AcknowledgeAndClearInterruptedUpdateLock("op-reboot-001", confirmed: true);

            Assert.True(resp.Cleared);
            Assert.True(resp.RebootEvidenceRequired);
            Assert.True(resp.RebootEvidenceEstablished);
            Assert.Equal(1, authorizer.RecoveryConfirmCalls);
            Assert.True(authorizer.LastRebootRequired);
            Assert.True(authorizer.LastRebootEstablished);
            Assert.Empty(service.GetStateSnapshot().WinGetRestartNotices!);

            DurableSoftwareUpdateOperationRecord persisted = Assert.Single(store.QueryRecentSoftwareUpdateOperations(10));
            Assert.Equal(SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared, persisted.ReconciliationState);
            Assert.Equal(SecurityOperationStatus.Inconclusive, persisted.TerminalStatus);
            Assert.True(persisted.RebootEvidenceRequired);
            Assert.True(persisted.RebootEvidenceEstablished);
            Assert.NotNull(persisted.RecoveryTimestampUtc);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 7. Application restart alone (same boot session, even after hours) does NOT satisfy reboot requirement.
    // =========================================================================

    [Fact]
    public void Recovery07_AppRestartAloneInSameBootSession_DoesNotSatisfyRebootRequirement()
    {
        string dbPath = CreateTempDbPath("r3-app-restart-only.db");
        try
        {
            DateTimeOffset bootTime = DateTimeOffset.UtcNow.AddDays(-2);
            DateTimeOffset interruptedAt = DateTimeOffset.UtcNow.AddDays(-1); // 24 hours elapsed, same OS boot!
            var sameBootProvider = new FixedBootSessionProvider(new WindowsBootSessionInfo(
                IsAvailable: true,
                BootTimeUtc: bootTime,
                BootId: 300,
                Source: "SameWindowsBootSession"));

            using (var store1 = new SqlitePersistenceStore(dbPath))
            {
                var unresolved = CreateUnresolvedRecord(
                    operationInstanceId: "op-restart-only",
                    packageId: "Contoso.AppA",
                    targetVersion: "2.0.0",
                    createdAtUtc: interruptedAt,
                    processId: null,
                    creation100ns: null,
                    bootId: 300);
                Assert.True(store1.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);
            }

            // Simulate full application restart with fresh SqlitePersistenceStore + fresh SecurityUpdateService, SAME Windows boot session.
            using var store2 = new SqlitePersistenceStore(dbPath);
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var restartedService = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store2,
                activitySink: store2,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: sameBootProvider);

            InterruptedUpdateRecoveryResponse resp = restartedService.AcknowledgeAndClearInterruptedUpdateLock("op-restart-only", confirmed: true);

            Assert.False(resp.Cleared);
            Assert.True(resp.RebootEvidenceRequired);
            Assert.False(resp.RebootEvidenceEstablished);
            Assert.Equal(0, authorizer.RecoveryConfirmCalls);
            Assert.Single(restartedService.GetUnresolvedSoftwareUpdateOperations());
            Assert.Single(store2.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 8. User cancellation (or missing native authorizer) leaves lock unchanged.
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recovery08_UserCancellationOrMissingAuthorizer_LeavesLockUnchanged(bool hasAuthorizer)
    {
        string dbPath = CreateTempDbPath($"r3-cancel-{hasAuthorizer}.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-3);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-cancel-001",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: now,
                processId: 81818,
                creation100ns: 133800000000000000L,
                bootId: 100);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var authorizer = hasAuthorizer ? new RecordingMutationAuthorizer(approveRecovery: false) : null;
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(new WindowsBootSessionInfo(true, now.AddHours(-1), 100, "Test")));

            InterruptedUpdateRecoveryResponse resp = service.AcknowledgeAndClearInterruptedUpdateLock("op-cancel-001", confirmed: true);

            Assert.False(resp.Cleared);
            Assert.Equal(hasAuthorizer, resp.CancelledByUser);
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 9. Durable recovery persistence failure leaves lock unchanged; activity-log write failure is observable.
    // =========================================================================

    [Fact]
    public void Recovery09_DurablePersistenceFailure_RetainsLock_AndActivityWriteFailureIsObservable()
    {
        string dbPath = CreateTempDbPath("r3-persist-fail.db");
        try
        {
            using var innerStore = new SqlitePersistenceStore(dbPath);
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-3);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-persist-001",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: now,
                processId: 91919,
                creation100ns: 133800000000000000L,
                bootId: 100);
            Assert.True(innerStore.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var faultyStore = new InterceptingPersistenceStore(
                innerStore,
                failRecoveryCommit: true,
                failActivityWrites: false);

            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: faultyStore,
                activitySink: faultyStore,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(new WindowsBootSessionInfo(true, now.AddHours(-1), 100, "Test")));

            // Part A: Durable recovery commit fails -> lock MUST be retained!
            InterruptedUpdateRecoveryResponse failedCommitResp = service.AcknowledgeAndClearInterruptedUpdateLock("op-persist-001", confirmed: true);
            Assert.False(failedCommitResp.Cleared);
            Assert.Equal(UpdateRecoveryReason.PersistenceFailed, failedCommitResp.RecoveryReason);
            Assert.Contains("durably commit", failedCommitResp.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Single(innerStore.QueryUnresolvedSoftwareUpdateOperations());

            // Part B: Durable recovery commit succeeds, but activity-log write fails -> failure is observable!
            faultyStore.FailRecoveryCommit = false;
            faultyStore.FailActivityWrites = true;

            InterruptedUpdateRecoveryResponse clearedWithActivityWarn = service.AcknowledgeAndClearInterruptedUpdateLock("op-persist-001", confirmed: true);
            Assert.True(clearedWithActivityWarn.Cleared);
            Assert.True(clearedWithActivityWarn.AuditWriteFailed);
            Assert.Contains("activity-log", clearedWithActivityWarn.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(faultyStore.ActivityWriteFailureObserved);
            Assert.Empty(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Empty(innerStore.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 10. Concurrent update and recovery requests cannot bypass protection.
    // =========================================================================

    [Fact]
    public async Task Recovery10_ConcurrentUpdateAndRecovery_AreSerializedAndCannotBypassProtection()
    {
        string dbPath = CreateTempDbPath("r3-concurrency.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-3);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-concurrent-001",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: now,
                processId: 92929,
                creation100ns: 133800000000000000L,
                bootId: 100);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            using var enteredConfirm = new ManualResetEventSlim(false);
            using var releaseConfirm = new ManualResetEventSlim(false);
            var blockingAuthorizer = new BlockingMutationAuthorizer(enteredConfirm, releaseConfirm, approve: true);
            var runner = new CountingWinGetCommandRunner();

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner,
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                mutationAuthorizer: blockingAuthorizer,
                bootSessionProvider: new FixedBootSessionProvider(new WindowsBootSessionInfo(true, now.AddHours(-1), 100, "Test")));

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);

            // Launch recovery on background thread; pause inside native confirmation dialog.
            Task<InterruptedUpdateRecoveryResponse> recoveryTask1 = Task.Run(() =>
                service.AcknowledgeAndClearInterruptedUpdateLock("op-concurrent-001", confirmed: true));

            Assert.True(enteredConfirm.Wait(TimeSpan.FromSeconds(5)));

            // Concurrent duplicate recovery MUST be rejected immediately.
            InterruptedUpdateRecoveryResponse concurrentRecovery =
                service.AcknowledgeAndClearInterruptedUpdateLock("op-concurrent-001", confirmed: true);
            Assert.False(concurrentRecovery.Cleared);

            // Concurrent WinGet update MUST be rejected immediately while recovery is in progress.
            SecurityActionStartResponse concurrentUpdate = service.StartWinGetUpdates(
                [new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")],
                confirmed: true);
            Assert.False(concurrentUpdate.Started);
            Assert.Equal(0, runner.UpgradeCalls);

            // Release confirmation and verify first recovery finishes cleanly.
            releaseConfirm.Set();
            InterruptedUpdateRecoveryResponse finalRecovery = await recoveryTask1;
            Assert.True(finalRecovery.Cleared);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 12. Subsequent authorized updates succeed after durable recovery.
    // =========================================================================

    [Fact]
    public async Task Recovery12_SubsequentAuthorizedUpdate_SucceedsAfterDurableRecovery()
    {
        string dbPath = CreateTempDbPath("r3-subsequent-update.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-5);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-prior-001",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: now,
                processId: 93939,
                creation100ns: 133800000000000000L,
                bootId: 100);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var runner = new CountingWinGetCommandRunner();
            var versionProvider = new FixedPackageVersionProvider("2.0.0");
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner,
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                packageVersionProvider: versionProvider,
                mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(new WindowsBootSessionInfo(true, now.AddHours(-1), 100, "Test")));

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);

            // Before recovery: subsequent update is strictly blocked.
            SecurityActionStartResponse blocked = service.StartWinGetUpdates(
                [new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")],
                confirmed: true);
            Assert.False(blocked.Started);
            Assert.Equal(0, runner.UpgradeCalls);

            // Recover with explicit user confirmation.
            InterruptedUpdateRecoveryResponse recovered = service.AcknowledgeAndClearInterruptedUpdateLock("op-prior-001", confirmed: true);
            Assert.True(recovered.Cleared);
            Assert.Equal(0, runner.UpgradeCalls); // Recovery NEVER auto-retries!

            // After durable recovery: subsequent explicitly authorized update succeeds!
            SecurityActionStartResponse started = service.StartWinGetUpdates(
                [new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")],
                confirmed: true);
            Assert.True(started.Started);

            await WaitForSecurityIdleAsync(service);

            Assert.Equal(1, runner.UpgradeCalls);
            SecurityOperationResult latest = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.Completed, latest.Status);
            Assert.Equal("Contoso.AppA", latest.TargetId);
            Assert.Equal("2.0.0", latest.InstalledVersionAfter);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // 14. Unauthorized, fabricated, malformed, or stale operation IDs rejected at backend & host bridge.
    // =========================================================================

    [Theory]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("nonexistent-op-id", true)]
    [InlineData("../escape", true)]
    [InlineData("op-valid-001", false)]
    public void Recovery14_UnauthorizedFabricatedOrMalformedIdentifiers_RejectedAtBackendAndHostBridge(
        string operationInstanceId,
        bool confirmed)
    {
        string dbPath = CreateTempDbPath($"r3-reject-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-2);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-valid-001",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: now,
                processId: 94949,
                creation100ns: 133800000000000000L,
                bootId: 100);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(new WindowsBootSessionInfo(true, now.AddHours(-1), 100, "Test")));

            // Host bridge validation check.
            var hostSecurity = new WebViewHostSecurity(
                new FoundationMetadataProvider(),
                securityUpdateService: service);

            string payload = JsonSerializer.Serialize(new
            {
                action = HostBridgeActions.RecoverInterruptedSoftwareUpdate,
                operationInstanceId,
                confirmed,
                requestId = "req-r3-14"
            });

            string rawResp = hostSecurity.HandleWebMessage("https://vergil.local/index.html", payload);
            using JsonDocument doc = JsonDocument.Parse(rawResp);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());

            // Backend also rejects directly.
            InterruptedUpdateRecoveryResponse directResp = service.AcknowledgeAndClearInterruptedUpdateLock(operationInstanceId, confirmed);
            Assert.False(directResp.Cleared);

            Assert.Equal(0, authorizer.RecoveryConfirmCalls);
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public void Recovery14B_StaleAlreadyResolvedOperationId_Rejected_AndDispatcherClassifiesAsBackgroundMutating()
    {
        Assert.Equal(
            BridgeExecutionLane.BackgroundMutating,
            WebViewBridgeDispatcher.ClassifyExecutionLane(HostBridgeActionKind.RecoverInterruptedSoftwareUpdate));

        string dbPath = CreateTempDbPath("r3-stale-id.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-2);
            var unresolved = CreateUnresolvedRecord(
                operationInstanceId: "op-stale-001",
                packageId: "Contoso.AppA",
                targetVersion: "2.0.0",
                createdAtUtc: now,
                processId: 95959,
                creation100ns: 133800000000000000L,
                bootId: 100);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolved).Succeeded);

            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, pid, ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(), Detail: "Not running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(new WindowsBootSessionInfo(true, now.AddHours(-1), 100, "Test")));

            Assert.True(service.AcknowledgeAndClearInterruptedUpdateLock("op-stale-001", confirmed: true).Cleared);

            // Second attempt with the now-stale already-resolved operation ID MUST be rejected without re-prompting.
            InterruptedUpdateRecoveryResponse second = service.AcknowledgeAndClearInterruptedUpdateLock("op-stale-001", confirmed: true);
            Assert.False(second.Cleared);
            Assert.Equal(1, authorizer.RecoveryConfirmCalls);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public void Recovery15_LiveWindowsBootSessionProvider_ReadsKernelBootTime_AndDoesNotConfirmRebootInCurrentSession()
    {
        var provider = new WindowsBootSessionProvider();
        WindowsBootSessionInfo boot = provider.GetCurrentBootSession();

        Assert.True(boot.IsAvailable);
        Assert.NotNull(boot.BootTimeUtc);
        Assert.True(boot.BootTimeUtc!.Value <= DateTimeOffset.UtcNow.AddMinutes(1));

        var currentSessionRecord = CreateUnresolvedRecord(
            operationInstanceId: "op-live-boot",
            packageId: "Contoso.AppA",
            targetVersion: "2.0.0",
            createdAtUtc: DateTimeOffset.UtcNow,
            processId: null,
            creation100ns: null,
            bootId: boot.BootId);

        Assert.False(WindowsBootSessionProvider.IsConfirmedSubsequentReboot(currentSessionRecord, boot, out string detail));
        Assert.False(string.IsNullOrWhiteSpace(detail));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WinGet015HR1_ReconciliationPreservesAuthoritativeHistory(bool atStartup)
    {
        string path = CreateTempDbPath("015hr1-history.db");
        try
        {
            using var store = new SqlitePersistenceStore(path);
            var now = DateTimeOffset.UtcNow.AddMinutes(-10);
            var interrupted = CreateUnresolvedRecord("interrupted", "Contoso.AppA", "2.0.0", now,
                424242, 133800000000000000L, 100,
                state: SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation) with { ExitCode = 3010 };
            var failure = interrupted with
            {
                OperationInstanceId = "blocked", UpdatedAtUtc = now.AddMinutes(-1), CreatedAtUtc = now.AddMinutes(-2),
                DispatchedAtUtc = now.AddMinutes(-2), IsResolved = true, ExitCode = unchecked((int)0x8A150011),
                ReconciliationState = SoftwareUpdateReconciliationState.Failed, TerminalStatus = SecurityOperationStatus.Failed
            };
            var deferred = failure with
            {
                OperationInstanceId = "deferred", PackageId = "Contoso.AppB", ExitCode = 3010,
                ReconciliationState = SoftwareUpdateReconciliationState.RestartRequired,
                TerminalStatus = SecurityOperationStatus.RestartRequired, RestartRequired = true,
                RestartDisposition = WindowsRestartDisposition.Deferred
            };
            var intent = CreateUnresolvedRecord("intent", "Contoso.AppA", "2.0.0", now, null, null, 100,
                state: SoftwareUpdateReconciliationState.IntentPersisted) with { DispatchedAtUtc = null };
            Assert.True(store.SaveSoftwareUpdateOperationDurable(failure).Succeeded);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(deferred).Succeeded);
            void SeedPending()
            {
                Assert.True(store.SaveSoftwareUpdateOperationDurable(intent).Succeeded);
                Assert.True(store.SaveSoftwareUpdateOperationDurable(interrupted).Succeeded);
            }
            var runner = new CountingWinGetCommandRunner();
            SecurityUpdateService Open() => new(new ActiveDefenderStub(), new InertElevatedClient(),
                persistenceStore: store, commandRunner: runner,
                processInspector: new StubProcessInspector(pid => new(UpdateProcessInspectionStatus.ProcessNotFound, pid)),
                packageVersionProvider: new FixedPackageVersionProvider("2.0.0"),
                mutationAuthorizer: new RecordingMutationAuthorizer(approveRecovery: true),
                bootSessionProvider: new FixedBootSessionProvider(new(true, now.AddHours(-1), 100, "fixture")));
            if (atStartup) SeedPending();
            using var service = Open();
            if (!atStartup)
            {
                SeedPending();
                Assert.Equal(1, service.ReconcileSoftwareUpdates().ResolvedCount);
            }
            Assert.Equal(SoftwareUpdateReconciliationState.ConfirmedLaunchFailure,
                store.QueryRecentSoftwareUpdateOperations().Single(r => r.OperationInstanceId == "intent").ReconciliationState);
            Assert.Equal(0, service.ReconcileSoftwareUpdates().ResolvedCount);
            var remaining = Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Equal("2.0.0", remaining.ObservedInstalledVersionAfter);
            Assert.False(remaining.IsResolved);
            void CheckHistory(SecurityUpdateService instance)
            {
                var row = Assert.Single(instance.DiscoverWinGetUpdates().Updates);
                Assert.False(row.Selectable);
                Assert.Equal(WinGetOutcomeReason.Integrity, row.SelectionReason);
                Assert.Equal("blocked", row.RetryOperationId);
                Assert.Equal(new WinGetRestartNotice("deferred", "Contoso.AppB", "2.0.0",
                    WindowsRestartDisposition.Deferred, false), Assert.Single(instance.GetStateSnapshot().WinGetRestartNotices!));
                Assert.Equal(["blocked", "deferred"], store.QuerySoftwareUpdateOutcomes().Select(r => r.OperationInstanceId).Order());
            }
            CheckHistory(service);
            using (var pending = Open()) CheckHistory(pending);
            Assert.True(service.AcknowledgeAndClearInterruptedUpdateLock("interrupted", confirmed: true).Cleared);
            var acknowledged = store.QueryRecentSoftwareUpdateOperations().Single(r => r.OperationInstanceId == "interrupted");
            Assert.Equal(SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared, acknowledged.ReconciliationState);
            Assert.Equal(3010, acknowledged.ExitCode);
            Assert.False(acknowledged.RestartRequired);
            Assert.False(store.SaveSoftwareUpdateOperationDurable(deferred with { OperationInstanceId = "interrupted" }).Succeeded);
            CheckHistory(service);
            using var reopened = Open();
            CheckHistory(reopened);
            Assert.Equal(0, runner.UpgradeCalls);
        }
        finally { CleanupDbPath(path); }
    }

    // =========================================================================
    // Test helpers & isolated stubs
    // =========================================================================

    private static DurableSoftwareUpdateOperationRecord CreateUnresolvedRecord(
        string operationInstanceId,
        string packageId,
        string targetVersion,
        DateTimeOffset createdAtUtc,
        int? processId,
        long? creation100ns,
        int? bootId,
        string? expectedExecutablePath = null,
        IReadOnlyList<TrackedUpdateProcessIdentity>? descendants = null,
        SoftwareUpdateReconciliationState state = SoftwareUpdateReconciliationState.TimedOutPendingReconciliation,
        string? reason = null) =>
        new(
            OperationInstanceId: operationInstanceId,
            BatchId: "batch-r3",
            PackageId: packageId,
            PackageName: "Contoso App A",
            Source: "winget",
            InstalledVersionBefore: "1.0.0",
            TargetVersion: targetVersion,
            ObservedInstalledVersionAfter: null,
            CreatedAtUtc: createdAtUtc,
            DispatchedAtUtc: createdAtUtc.AddSeconds(1),
            UpdatedAtUtc: createdAtUtc.AddSeconds(5),
            ProcessId: processId,
            ProcessCreationTime100ns: creation100ns,
            ProcessCreationTimeUtc: creation100ns.HasValue ? DateTimeOffset.FromFileTime(creation100ns.Value) : null,
            ExpectedExecutablePath: expectedExecutablePath ?? TrustedWinGetExe,
            DescendantProcesses: descendants ?? Array.Empty<TrackedUpdateProcessIdentity>(),
            ReconciliationState: state,
            IsResolved: false,
            TerminalStatus: null,
            ExitCode: null,
            RestartRequired: false,
            TerminalEvidence: null,
            Reason: reason ?? "Interrupted before trustworthy terminal evidence was observed.",
            BootId: bootId);

    private static void CorruptDescendantJsonInSqlite(string dbPath, string operationInstanceId)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE software_update_operations SET descendant_processes_json = '{corrupt_json' WHERE operation_instance_id = @id;";
        cmd.Parameters.AddWithValue("@id", operationInstanceId);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    private static Process StartInertInputReader()
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "findstr.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("fixture"); // Wait for input until the fixture releases the pipe.
        Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start inert findstr.exe.");
        return proc;
    }

    private static void SafeCleanupInertProcess(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    private static async Task WaitForSecurityIdleAsync(SecurityUpdateService service)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (!service.GetStateSnapshot().Progress.IsRunning)
            {
                return;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException("Timed out waiting for SecurityUpdateService to become idle.");
    }

    private static string CreateTempDbPath(string fileName)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vergil-tests-011cr3", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, fileName);
    }

    private static void CleanupDbPath(string dbPath)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            string? dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch { }
    }

    private sealed class ActiveDefenderStub : IDefenderStatusProvider
    {
        public DefenderStatus GetDefenderStatus() => new(
            CapturedAtUtc: DateTimeOffset.UtcNow,
            ProtectionState: DefenderProtectionState.Active,
            Summary: "Microsoft Defender active.",
            RunningMode: "Normal",
            ServiceEnabled: true,
            AntivirusEnabled: true,
            RealTimeProtectionEnabled: true,
            BehaviorMonitorEnabled: true,
            TamperProtected: true,
            SignatureVersion: "1.400.0.0",
            SignatureLastUpdatedUtc: DateTimeOffset.UtcNow,
            LastQuickScanUtc: DateTimeOffset.UtcNow,
            LastFullScanUtc: null,
            RegisteredProducts: Array.Empty<RegisteredAntivirusProduct>(),
            DataSource: "Stub",
            UsedElevatedAccess: false,
            UnavailableReason: null,
            SecurityCenterQuerySucceeded: true,
            DefenderProviderQuerySucceeded: true);
    }

    private sealed class InertElevatedClient : IElevatedDiagnosticsClient
    {
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Inert"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        { payload = null; error = "Inert"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        { payload = null; error = "Inert"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        { payload = null; error = "Inert"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) =>
            new(PrivilegedOperationStartOutcome.NotStarted, operation, "inert", DateTimeOffset.UtcNow, Error: "Inert");
    }

    private sealed class StubProcessInspector : IUpdateProcessInspector
    {
        private readonly Func<int, UpdateProcessInspectionResult> _inspect;

        public StubProcessInspector(Func<int, UpdateProcessInspectionResult> inspect) => _inspect = inspect;

        public UpdateProcessInspectionResult InspectProcessTree(
            int rootProcessId,
            long rootCreationTime100ns,
            string? expectedExecutableName,
            IReadOnlyList<TrackedUpdateProcessIdentity>? knownDescendants = null) =>
            _inspect(rootProcessId);

        public DescendantDiscoveryResult DiscoverActiveDescendants(
            int rootProcessId,
            long rootCreationTime100ns) =>
            new(Array.Empty<TrackedUpdateProcessIdentity>());
    }

    private sealed class FixedBootSessionProvider : IWindowsBootSessionProvider
    {
        private readonly WindowsBootSessionInfo _info;
        public FixedBootSessionProvider(WindowsBootSessionInfo info) => _info = info;
        public WindowsBootSessionInfo GetCurrentBootSession() => _info;
    }

    private sealed class FixedPackageVersionProvider : IWinGetPackageVersionProvider
    {
        private readonly string _version;
        public FixedPackageVersionProvider(string version) => _version = version;
        public InstalledPackageVersionObservation QueryInstalledVersion(string winGetExecutablePath, string packageId, string source) =>
            new(true, true, _version);
    }

    private sealed class RecordingMutationAuthorizer : IPrivilegedMutationAuthorizer
    {
        private readonly bool _approveRecovery;
        public int RecoveryConfirmCalls { get; private set; }
        public string? LastOperationInstanceId { get; private set; }
        public string? LastPackageId { get; private set; }
        public string? LastTargetVersion { get; private set; }
        public bool LastRebootRequired { get; private set; }
        public bool LastRebootEstablished { get; private set; }

        public RecordingMutationAuthorizer(bool approveRecovery) => _approveRecovery = approveRecovery;

        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences) => false;

        public bool ConfirmInterruptedUpdateRecovery(
            string operationInstanceId,
            string packageId,
            string packageName,
            string targetVersion,
            bool rebootEvidenceRequired,
            bool rebootEvidenceEstablished,
            string? bootSessionDetail = null)
        {
            RecoveryConfirmCalls++;
            LastOperationInstanceId = operationInstanceId;
            LastPackageId = packageId;
            LastTargetVersion = targetVersion;
            LastRebootRequired = rebootEvidenceRequired;
            LastRebootEstablished = rebootEvidenceEstablished;
            return _approveRecovery;
        }
    }

    private sealed class BlockingMutationAuthorizer : IPrivilegedMutationAuthorizer
    {
        private readonly ManualResetEventSlim _entered;
        private readonly ManualResetEventSlim _release;
        private readonly bool _approve;

        public BlockingMutationAuthorizer(ManualResetEventSlim entered, ManualResetEventSlim release, bool approve)
        {
            _entered = entered;
            _release = release;
            _approve = approve;
        }

        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences) => false;

        public bool ConfirmInterruptedUpdateRecovery(
            string operationInstanceId,
            string packageId,
            string packageName,
            string targetVersion,
            bool rebootEvidenceRequired,
            bool rebootEvidenceEstablished,
            string? bootSessionDetail = null)
        {
            _entered.Set();
            _release.Wait(TimeSpan.FromSeconds(10));
            return _approve;
        }
    }

    private sealed class CountingWinGetCommandRunner : ISecurityCommandRunner
    {
        private int _upgradeCalls;
        public int UpgradeCalls => Volatile.Read(ref _upgradeCalls);

        public string? ResolveWinGetExecutable() => TrustedWinGetExe;
        public string? TryReadInstalledWinGetPackageVersion() => "v1.24.0";

        public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            if (arguments.Count >= 1 && arguments[0] == "--version")
            {
                return new CommandExecutionOutput(true, 0, "v1.24.0", string.Empty);
            }

            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--disable-interactivity")
            {
                string table =
                    "Name             Id             Version  Available  Source\n" +
                    "----------------------------------------------------------\n" +
                    "Contoso App A    Contoso.AppA   1.0.0    2.0.0      winget\n";
                return new CommandExecutionOutput(true, 0, table, string.Empty);
            }

            return new CommandExecutionOutput(true, 0, string.Empty, string.Empty);
        }

        public CommandExecutionOutput RunProcessWithTracking(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            Action<int, long, DateTimeOffset>? onProcessStarted = null)
        {
            Interlocked.Increment(ref _upgradeCalls);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            onProcessStarted?.Invoke(12345, now.ToFileTime(), now);
            return new CommandExecutionOutput(
                Started: true,
                ExitCode: 0,
                StdOut: "Successfully installed",
                StdErr: string.Empty,
                ProcessId: 12345,
                ProcessCreationTime100ns: now.ToFileTime(),
                ProcessCreationTimeUtc: now,
                ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(),
                ExecutedImagePath: executablePath);
        }
    }

    private sealed class InterceptingPersistenceStore : IPersistenceStore
    {
        private readonly IPersistenceStore _inner;
        public bool FailRecoveryCommit { get; set; }
        public bool FailActivityWrites { get; set; }
        public bool ActivityWriteFailureObserved { get; private set; }

        public InterceptingPersistenceStore(IPersistenceStore inner, bool failRecoveryCommit, bool failActivityWrites)
        {
            _inner = inner;
            FailRecoveryCommit = failRecoveryCommit;
            FailActivityWrites = failActivityWrites;
        }

        public string DatabasePath => _inner.DatabasePath;
        public bool IsHealthy => _inner.IsHealthy;
        public string? LastError => _inner.LastError;
        public long DroppedTelemetryBatchCount => _inner.DroppedTelemetryBatchCount;
        public long DroppedTelemetrySampleCount => _inner.DroppedTelemetrySampleCount;
        public long FailedWriteCount => _inner.FailedWriteCount;
        public PersistenceShutdownResult? LastShutdownResult => _inner.LastShutdownResult;

        public void EnqueueTelemetryBatch(DateTimeOffset tickTimestampUtc, IReadOnlyList<PersistedTelemetrySample> samples) =>
            _inner.EnqueueTelemetryBatch(tickTimestampUtc, samples);

        public void RecordEvent(ActivityEventCreateRequest request) => _ = TryRecordEvent(request);

        public PersistenceWriteResult TryRecordEvent(ActivityEventCreateRequest request)
        {
            if (FailActivityWrites)
            {
                ActivityWriteFailureObserved = true;
                return new PersistenceWriteResult(false, "Simulated SQLite activity-log write failure.");
            }
            return _inner.TryRecordEvent(request);
        }

        public Task<PersistenceFlushResult> TryFlushAsync(CancellationToken cancellationToken = default) => _inner.TryFlushAsync(cancellationToken);
        public Task FlushAsync(CancellationToken cancellationToken = default) => _inner.FlushAsync(cancellationToken);
        public Task<PersistenceShutdownResult> ShutdownAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => _inner.ShutdownAsync(timeout, cancellationToken);
        public TelemetryHistoryResponse QueryPersistedHistory(string range, DateTimeOffset? nowUtc = null) => _inner.QueryPersistedHistory(range, nowUtc);
        public IReadOnlyList<HistorySamplePoint> LoadRecentHistoryPoints(TimeSpan window, DateTimeOffset? nowUtc = null) => _inner.LoadRecentHistoryPoints(window, nowUtc);
        public ActivityLogPageResult QueryActivityEvents(ActivityLogQuery query) => _inner.QueryActivityEvents(query);
        public IReadOnlyList<ActivityEventRecord> QueryActivityEventsForExport(ActivityLogQuery query, int maxRows = 10000) => _inner.QueryActivityEventsForExport(query, maxRows);
        public ActivityExportQueryResult QueryActivityEventsForExportDetailed(ActivityLogQuery query, int maxRows = 10000, CancellationToken cancellationToken = default) => _inner.QueryActivityEventsForExportDetailed(query, maxRows, cancellationToken);
        public void RecordDiagnosticResult(DiagnosticCheckResult result) => _inner.RecordDiagnosticResult(result);
        public PersistenceWriteResult TryRecordDiagnosticResult(DiagnosticCheckResult result) => _inner.TryRecordDiagnosticResult(result);
        public IReadOnlyList<DiagnosticCheckResult> QueryRecentDiagnosticResults(int maxRows = 50) => _inner.QueryRecentDiagnosticResults(maxRows);
        public void RecordMaintenanceResult(MaintenanceExecutionResult result) => _inner.RecordMaintenanceResult(result);
        public PersistenceWriteResult TryRecordMaintenanceResult(MaintenanceExecutionResult result) => _inner.TryRecordMaintenanceResult(result);
        public IReadOnlyList<MaintenanceExecutionResult> QueryRecentMaintenanceResults(int maxRows = 50) => _inner.QueryRecentMaintenanceResults(maxRows);
        public void RecordSecurityUpdateResult(SecurityOperationResult result) => _inner.RecordSecurityUpdateResult(result);
        public PersistenceWriteResult TryRecordSecurityUpdateResult(SecurityOperationResult result) => _inner.TryRecordSecurityUpdateResult(result);
        public IReadOnlyList<SecurityOperationResult> QueryRecentSecurityUpdateResults(int maxRows = 50) => _inner.QueryRecentSecurityUpdateResults(maxRows);
        public Task<PersistenceWriteResult> SaveServicingOperationDurableAsync(DurableServicingOperationRecord record, CancellationToken cancellationToken = default) => _inner.SaveServicingOperationDurableAsync(record, cancellationToken);
        public PersistenceWriteResult SaveServicingOperationDurable(DurableServicingOperationRecord record, CancellationToken cancellationToken = default) => _inner.SaveServicingOperationDurable(record, cancellationToken);
        public IReadOnlyList<DurableServicingOperationRecord> QueryUnresolvedServicingOperations() => _inner.QueryUnresolvedServicingOperations();
        public IReadOnlyList<DurableServicingOperationRecord> QueryRecentServicingOperations(int maxRows = 50) => _inner.QueryRecentServicingOperations(maxRows);

        public PersistenceWriteResult SaveSoftwareUpdateOperationDurable(DurableSoftwareUpdateOperationRecord record, CancellationToken cancellationToken = default)
        {
            if (FailRecoveryCommit && record.ReconciliationState == SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared)
            {
                return new PersistenceWriteResult(false, "Simulated SQLite durable recovery commit failure.");
            }
            return _inner.SaveSoftwareUpdateOperationDurable(record, cancellationToken);
        }

        public Task<PersistenceWriteResult> SaveSoftwareUpdateOperationDurableAsync(DurableSoftwareUpdateOperationRecord record, CancellationToken cancellationToken = default) =>
            Task.FromResult(SaveSoftwareUpdateOperationDurable(record, cancellationToken));

        public IReadOnlyList<DurableSoftwareUpdateOperationRecord> QueryUnresolvedSoftwareUpdateOperations() => _inner.QueryUnresolvedSoftwareUpdateOperations();
        public IReadOnlyList<DurableSoftwareUpdateOperationRecord> QueryRecentSoftwareUpdateOperations(int maxRows = 50) => _inner.QueryRecentSoftwareUpdateOperations(maxRows);

        public long RecordNotification(AppNotification notification) => _inner.RecordNotification(notification);
        public IReadOnlyList<AppNotification> QueryActiveNotifications(int maxRows = 100) => _inner.QueryActiveNotifications(maxRows);
        public void MarkNotificationsRead(long? notificationId = null) => _inner.MarkNotificationsRead(notificationId);
        public void DismissNotification(long notificationId) => _inner.DismissNotification(notificationId);
        public void ClearNotifications() => _inner.ClearNotifications();

        public StorageStatistics GetStorageStatistics() => _inner.GetStorageStatistics();
        public ClearDataResult ClearTelemetryHistory() => _inner.ClearTelemetryHistory();
        public ClearDataResult ClearTelemetryHistory(TimeSpan? timeout, CancellationToken cancellationToken = default) => _inner.ClearTelemetryHistory(timeout, cancellationToken);
        public Task<ClearDataResult> ClearTelemetryHistoryAsync(TimeSpan? timeout, CancellationToken cancellationToken, Action onCommitted) =>
            _inner.ClearTelemetryHistoryAsync(timeout, cancellationToken, onCommitted);
        public ClearDataResult ClearActivityLog() => _inner.ClearActivityLog();
        public ClearDataResult ClearActivityLog(TimeSpan? timeout, CancellationToken cancellationToken = default) => _inner.ClearActivityLog(timeout, cancellationToken);
        public int EnforceRetention(DateTimeOffset? nowUtc = null) => _inner.EnforceRetention(nowUtc);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
