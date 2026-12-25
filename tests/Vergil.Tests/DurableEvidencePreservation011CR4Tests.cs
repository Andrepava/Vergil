using System.Text.Json;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Telemetry;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Security;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Targeted regression suite for Task 011C-R4 — Durable Evidence Preservation.
/// Uses isolated temporary SQLite databases and deterministic stubs to verify:
/// 1. Round-trip persistence of ProcessTreeObservationIncomplete (including pre-R4 v7 migration).
/// 2. DescendantEvidenceCorrupted preserved alongside valid descendant identities.
/// 3. Monotonic preservation: subsequent upserts cannot clear either historical uncertainty flag.
/// 4. Same-boot application restart cannot bypass required Windows reboot when historical observation was incomplete.
/// 5. Confirmed subsequent Windows reboot still permits eligible user-assisted recovery.
/// 6. Failed durable observation write followed by reconciliation preserves newer in-memory uncertainty and descendants.
/// </summary>
public sealed class DurableEvidencePreservation011CR4Tests
{
    private const string TrustedWinGetExe = @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.24.0.0_x64__8wekyb3d8bbwe\winget.exe";

    [Fact]
    public void ReconciliationReportsUnavailableUntilDurableBacklogCanBeReadAgain()
    {
        string dbPath = CreateTempDbPath("backlog-read.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            var coordinator = new SoftwareUpdateCoordinator(store);
            using var service = new SecurityUpdateService(new ActiveDefenderStub(), new InertElevatedClient(),
                persistenceStore: store, commandRunner: new CountingWinGetCommandRunner(), updateCoordinator: coordinator,
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(
                    UpdateProcessInspectionStatus.RunningMatchingProcess, pid, ActiveDescendants: [])));
            var host = new WebViewHostSecurity(new FoundationMetadataProvider(), securityUpdateService: service);
            JsonDocument Reconcile() => JsonDocument.Parse(host.HandleWebMessage(WebViewHostSecurity.EntryPointUrl,
                """{"action":"updates:reconcile"}"""));
            string? ReadBacklogError()
            {
                using var state = JsonDocument.Parse(host.HandleWebMessage(WebViewHostSecurity.EntryPointUrl,
                    """{"action":"security:getState"}"""));
                return state.RootElement.GetProperty("payload").GetProperty("winGetBacklogReadError").GetString();
            }
            using var empty = Reconcile();
            Assert.True(empty.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(0, empty.RootElement.GetProperty("payload").GetProperty("remainingUnresolvedCount").GetInt32());

            var record = CreateUnresolvedRecord("unseen-record", DateTimeOffset.UtcNow, 74000, 133800000000000000L, null);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(record).Succeeded);
            using var conn = new SqliteConnection($"Data Source={dbPath}");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE software_update_operations RENAME TO unavailable_operations";
            cmd.ExecuteNonQuery();
            using var unavailable = Reconcile();
            Assert.False(unavailable.RootElement.GetProperty("ok").GetBoolean());
            string message = unavailable.RootElement.GetProperty("error").GetString()!;
            Assert.Contains("Unable to read unresolved WinGet operations", message);
            Assert.Equal(message, ReadBacklogError());
            Assert.Equal(JsonValueKind.Null, unavailable.RootElement.GetProperty("payload").GetProperty("remainingUnresolvedCount").ValueKind);
            Assert.False(coordinator.TryReserveUpdate("blocked", out _, out string? reason));
            Assert.Contains("Unable to read", reason);
            Assert.Contains("Unable to read", service.AcknowledgeAndClearInterruptedUpdateLock(record.OperationInstanceId, true).Message);

            cmd.CommandText = "ALTER TABLE unavailable_operations RENAME TO software_update_operations";
            cmd.ExecuteNonQuery();
            using var restored = Reconcile();
            Assert.True(restored.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, restored.RootElement.GetProperty("payload").GetProperty("remainingUnresolvedCount").GetInt32());
            Assert.Null(ReadBacklogError());
            Assert.Equal(record.OperationInstanceId, Assert.Single(service.GetStateSnapshot().UnresolvedWinGetOperations!).OperationInstanceId);
        }
        finally { CleanupDbPath(dbPath); }
    }

    [Fact]
    public void R4_01_ProcessTreeObservationIncomplete_RoundTripsThroughSqlite_AndNonDestructivelyMigratesLegacyV7()
    {
        string dbPath = CreateTempDbPath("r4-roundtrip-incomplete.db");
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);

            // Part A: Fresh v7 store persists and restores ProcessTreeObservationIncomplete across reopen.
            using (var store1 = new SqlitePersistenceStore(dbPath))
            {
                var record = CreateUnresolvedRecord(
                    operationInstanceId: "op-r4-incomplete-001",
                    createdAtUtc: now,
                    processId: 41414,
                    creation100ns: 133800000000000000L,
                    bootId: 400,
                    processTreeObservationIncomplete: true);

                Assert.True(store1.SaveSoftwareUpdateOperationDurable(record).Succeeded);
            }

            using (var store2 = new SqlitePersistenceStore(dbPath))
            {
                DurableSoftwareUpdateOperationRecord unresolved = Assert.Single(store2.QueryUnresolvedSoftwareUpdateOperations());
                Assert.Equal("op-r4-incomplete-001", unresolved.OperationInstanceId);
                Assert.True(unresolved.ProcessTreeObservationIncomplete);
                Assert.False(unresolved.DescendantEvidenceCorrupted);

                DurableSoftwareUpdateOperationRecord recent = Assert.Single(store2.QueryRecentSoftwareUpdateOperations(10));
                Assert.True(recent.ProcessTreeObservationIncomplete);
            }

            // Part B: Non-destructive migration of an existing pre-R4 local v7 database missing the two new columns.
            string legacyDbPath = CreateTempDbPath("r4-legacy-v7.db");
            try
            {
                CreatePreR4V7DatabaseWithLegacySentinelRow(legacyDbPath, "op-r4-legacy-001", now);

                using var migratedStore = new SqlitePersistenceStore(legacyDbPath);
                DurableSoftwareUpdateOperationRecord migrated = Assert.Single(migratedStore.QueryUnresolvedSoftwareUpdateOperations());
                Assert.Equal("op-r4-legacy-001", migrated.OperationInstanceId);
                Assert.True(migrated.DescendantEvidenceCorrupted);
                Assert.False(migrated.ProcessTreeObservationIncomplete);

                // Verify new columns exist and persist updates cleanly on the migrated v7 database.
                Assert.True(migratedStore.SaveSoftwareUpdateOperationDurable(migrated with
                {
                    UpdatedAtUtc = now.AddMinutes(1),
                    ProcessTreeObservationIncomplete = true
                }).Succeeded);

                DurableSoftwareUpdateOperationRecord updated = Assert.Single(migratedStore.QueryUnresolvedSoftwareUpdateOperations());
                Assert.True(updated.DescendantEvidenceCorrupted);
                Assert.True(updated.ProcessTreeObservationIncomplete);
            }
            finally
            {
                CleanupDbPath(legacyDbPath);
            }
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public void R4_02_DescendantEvidenceCorrupted_IsPreservedAlongsideValidDescendantIdentities()
    {
        string dbPath = CreateTempDbPath("r4-corrupted-with-valid-descendants.db");
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);
            var validChild1 = new TrackedUpdateProcessIdentity(
                ProcessId: 52001,
                CreationTime100ns: 133800000100000000L,
                ExecutableName: "setup-child-1.exe",
                ImagePath: @"C:\Temp\setup-child-1.exe");
            var validChild2 = new TrackedUpdateProcessIdentity(
                ProcessId: 52002,
                CreationTime100ns: 133800000200000000L,
                ExecutableName: "setup-child-2.exe",
                ImagePath: @"C:\Temp\setup-child-2.exe");

            using (var store1 = new SqlitePersistenceStore(dbPath))
            {
                var record = CreateUnresolvedRecord(
                    operationInstanceId: "op-r4-mixed-001",
                    createdAtUtc: now,
                    processId: 52000,
                    creation100ns: 133800000000000000L,
                    bootId: 400,
                    descendants: [validChild1],
                    descendantEvidenceCorrupted: true);

                Assert.True(store1.SaveSoftwareUpdateOperationDurable(record).Succeeded);

                // Subsequent observation adds a second valid descendant while passing DescendantEvidenceCorrupted = false.
                Assert.True(store1.SaveSoftwareUpdateOperationDurable(record with
                {
                    UpdatedAtUtc = now.AddSeconds(30),
                    DescendantProcesses = [validChild2],
                    DescendantEvidenceCorrupted = false
                }).Succeeded);
            }

            // Reopen from disk and confirm BOTH valid descendants AND corruption flag survived!
            using var store2 = new SqlitePersistenceStore(dbPath);
            DurableSoftwareUpdateOperationRecord reloaded = Assert.Single(store2.QueryUnresolvedSoftwareUpdateOperations());
            Assert.True(reloaded.DescendantEvidenceCorrupted);
            Assert.Equal(2, reloaded.DescendantProcesses.Count);
            Assert.Contains(reloaded.DescendantProcesses, d => d.ProcessId == 52001 && d.CreationTime100ns == 133800000100000000L);
            Assert.Contains(reloaded.DescendantProcesses, d => d.ProcessId == 52002 && d.CreationTime100ns == 133800000200000000L);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public void R4_03_SubsequentUpserts_CannotSilentlyClearEitherHistoricalUncertaintyFlag()
    {
        string dbPath = CreateTempDbPath("r4-monotonic-flags.db");
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-8);
            var validChild = new TrackedUpdateProcessIdentity(
                ProcessId: 63001,
                CreationTime100ns: 133800000500000000L,
                ExecutableName: "msiexec.exe",
                ImagePath: @"C:\Windows\System32\msiexec.exe");

            using var store = new SqlitePersistenceStore(dbPath);
            var initial = CreateUnresolvedRecord(
                operationInstanceId: "op-r4-monotonic-001",
                createdAtUtc: now,
                processId: 63000,
                creation100ns: 133800000000000000L,
                bootId: 400,
                descendants: [validChild],
                descendantEvidenceCorrupted: true,
                processTreeObservationIncomplete: true);

            Assert.True(store.SaveSoftwareUpdateOperationDurable(initial).Succeeded);

            // Attempt to overwrite both flags back to false and empty descendants.
            var attemptedClear = initial with
            {
                UpdatedAtUtc = now.AddMinutes(1),
                ReconciliationState = SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation,
                DescendantProcesses = Array.Empty<TrackedUpdateProcessIdentity>(),
                DescendantEvidenceCorrupted = false,
                ProcessTreeObservationIncomplete = false
            };
            Assert.True(store.SaveSoftwareUpdateOperationDurable(attemptedClear).Succeeded);

            DurableSoftwareUpdateOperationRecord persisted = Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
            Assert.True(persisted.DescendantEvidenceCorrupted);
            Assert.True(persisted.ProcessTreeObservationIncomplete);
            Assert.Single(persisted.DescendantProcesses);
            Assert.Equal(63001, persisted.DescendantProcesses[0].ProcessId);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public void R4_04_SameBootAppRestart_WithIncompleteHistoricalObservation_CannotBypassRequiredWindowsReboot()
    {
        string dbPath = CreateTempDbPath("r4-same-boot-restart-incomplete.db");
        try
        {
            DateTimeOffset bootTime = DateTimeOffset.UtcNow.AddHours(-6);
            DateTimeOffset interruptedAt = DateTimeOffset.UtcNow.AddHours(-2);
            var sameBootProvider = new FixedBootSessionProvider(new WindowsBootSessionInfo(
                IsAvailable: true,
                BootTimeUtc: bootTime,
                BootId: 500,
                Source: "SameBootSession"));

            // Session 1: persist operation with valid root PID AND ProcessTreeObservationIncomplete = true.
            using (var store1 = new SqlitePersistenceStore(dbPath))
            {
                var record = CreateUnresolvedRecord(
                    operationInstanceId: "op-r4-restart-001",
                    createdAtUtc: interruptedAt,
                    processId: 74000,
                    creation100ns: 133800000000000000L,
                    bootId: 500,
                    processTreeObservationIncomplete: true);
                Assert.True(store1.SaveSoftwareUpdateOperationDurable(record).Succeeded);
            }

            // Session 2 (simulated app restart in same Windows boot session): live process inspector reports ProcessNotFound!
            using var store2 = new SqlitePersistenceStore(dbPath);
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var restartedService = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store2,
                activitySink: store2,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(
                    RootStatus: UpdateProcessInspectionStatus.ProcessNotFound,
                    ProcessId: pid,
                    ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(),
                    Detail: "Root PID 74000 is no longer running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: sameBootProvider);

            // Recovery MUST STILL REQUIRE A WINDOWS REBOOT and reject on same boot!
            DurableSoftwareUpdateOperationRecord snapOp = Assert.Single(restartedService.GetStateSnapshot().UnresolvedWinGetOperations!);
            Assert.True(snapOp.ProcessTreeObservationIncomplete);
            Assert.True(snapOp.RebootEvidenceRequired);
            Assert.False(snapOp.RebootEvidenceEstablished);
            Assert.False(snapOp.RecoveryEligible);

            InterruptedUpdateRecoveryResponse resp = restartedService.AcknowledgeAndClearInterruptedUpdateLock(
                "op-r4-restart-001",
                confirmed: true);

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R4_015C_OnlyUnresolvedTransitionRequiresRebootAfterCleanFollowUp(bool resolves)
    {
        string dbPath = CreateTempDbPath("r4-transition.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            int root = Environment.ProcessId + 1;
            var record = CreateUnresolvedRecord("op-transition", DateTimeOffset.UtcNow.AddHours(-1), root, 100, 500);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(record).Succeeded);
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            bool candidatePresent = true;
            bool signaled = false;
            // Use the test process for a valid handle only. Script the 015B native transition.
            var inspector = new WindowsUpdateProcessInspector(
                snapshotReaderOverride: () => new(true, candidatePresent ? [new(Environment.ProcessId, root, "worker", 200)] : []),
                singleProcessOverride: (_, _, _) => new(UpdateProcessInspectionStatus.ProcessNotFound, null, null, "Root gone."),
                readExitCode: (IntPtr _, out uint code) => { code = 0; return true; },
                readProcessTimes: (IntPtr _, out FILETIME creation, out FILETIME exit, out FILETIME kernel, out FILETIME user) =>
                {
                    creation = new() { dwLowDateTime = 200 };
                    exit = new() { dwLowDateTime = signaled && resolves ? 300 : 0 };
                    kernel = user = default;
                    return true;
                },
                wait: (_, timeout) =>
                {
                    signaled = timeout != 0;
                    return signaled ? 0u : 258u;
                });
            using var service = new SecurityUpdateService(new ActiveDefenderStub(), new InertElevatedClient(),
                persistenceStore: store, commandRunner: new CountingWinGetCommandRunner(),
                processInspector: inspector, mutationAuthorizer: authorizer,
                bootSessionProvider: new FixedBootSessionProvider(new(true, DateTimeOffset.UtcNow.AddHours(-4), 500, "Same boot")));

            var persisted = Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
            Assert.Equal(!resolves, persisted.ProcessTreeObservationIncomplete);
            Assert.Contains("NotSignaled code=0", persisted.Reason);
            Assert.Contains("-> Signaled code=0", persisted.Reason);
            candidatePresent = false;
            service.ReconcileSoftwareUpdates();
            var current = Assert.Single(service.GetStateSnapshot().UnresolvedWinGetOperations!);
            Assert.Equal(!resolves, current.ProcessTreeObservationIncomplete);
            Assert.Equal(!resolves, current.RebootEvidenceRequired);
            Assert.Equal(resolves, current.RecoveryEligible);
            if (!resolves)
            {
                var response = service.AcknowledgeAndClearInterruptedUpdateLock(record.OperationInstanceId, confirmed: true);
                Assert.False(response.Cleared);
                Assert.True(response.RebootEvidenceRequired);
                Assert.False(response.RebootEvidenceEstablished);
            }
            Assert.Equal(0, authorizer.RecoveryConfirmCalls);
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally { CleanupDbPath(dbPath); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R4_015F_EmptyFollowUpCannotRepairSnapshotIdentityMismatch(bool replaced)
    {
        string dbPath = CreateTempDbPath("r4-snapshot.db");
        try
        {
            var record = CreateUnresolvedRecord("op-snapshot", DateTimeOffset.UtcNow.AddHours(-1), 10, 100, 500);
            var boot = new FixedBootSessionProvider(new(true, DateTimeOffset.UtcNow.AddHours(-4), 500, "Same boot"));
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            bool present = true;
            var inspector = new WindowsUpdateProcessInspector(
                () => new(true, present ? [new(20, 10, "setup.exe", 200)] : []),
                _ => new(true, true, false, replaced ? 201 : 200, null, ExitTime100ns: 250),
                (_, _, _) => new(UpdateProcessInspectionStatus.ConfirmedProcessExited, 100, null, "Root exited", 300));
            SecurityUpdateService StartService(SqlitePersistenceStore store) =>
                new(new ActiveDefenderStub(), new InertElevatedClient(), persistenceStore: store,
                    commandRunner: new CountingWinGetCommandRunner(), processInspector: inspector,
                    mutationAuthorizer: authorizer, bootSessionProvider: boot);

            using (var first = new SqlitePersistenceStore(dbPath))
            {
                Assert.True(first.SaveSoftwareUpdateOperationDurable(record).Succeeded);
                using var service = StartService(first);
                var row = Assert.Single(first.QueryUnresolvedSoftwareUpdateOperations());
                Assert.Equal(replaced, row.ProcessTreeObservationIncomplete);
                Assert.False(row.RestartRequired);
            }

            present = false;
            using var reopened = new SqlitePersistenceStore(dbPath);
            using var restarted = StartService(reopened);
            var pending = Assert.Single(restarted.GetUnresolvedSoftwareUpdateOperations());
            Assert.Equal(replaced, pending.ProcessTreeObservationIncomplete);
            Assert.Equal(replaced, pending.RebootEvidenceRequired);
            Assert.Equal(!replaced, pending.RecoveryEligible);
            Assert.Equal(0, authorizer.RecoveryConfirmCalls);
            var response = restarted.AcknowledgeAndClearInterruptedUpdateLock(record.OperationInstanceId, confirmed: true);
            Assert.Equal(!replaced, response.Cleared);
            Assert.Equal(replaced ? 0 : 1, authorizer.RecoveryConfirmCalls);
            var saved = Assert.Single(reopened.QueryRecentSoftwareUpdateOperations());
            Assert.Equal(replaced, saved.ProcessTreeObservationIncomplete);
            Assert.Equal(!replaced, saved.IsResolved);
            if (!replaced) Assert.Equal(SecurityOperationStatus.Inconclusive, saved.TerminalStatus);
        }
        finally { CleanupDbPath(dbPath); }
    }

    [Fact]
    public void R4_05_ConfirmedSubsequentWindowsReboot_PermitsUserAssistedRecovery_ForPersistedIncompleteObservation()
    {
        string dbPath = CreateTempDbPath("r4-reboot-permits-incomplete.db");
        try
        {
            DateTimeOffset interruptedAt = DateTimeOffset.UtcNow.AddHours(-2);

            using (var store1 = new SqlitePersistenceStore(dbPath))
            {
                var record = CreateUnresolvedRecord(
                    operationInstanceId: "op-r4-reboot-001",
                    createdAtUtc: interruptedAt,
                    processId: 75000,
                    creation100ns: 133800000000000000L,
                    bootId: 500,
                    processTreeObservationIncomplete: true);
                Assert.True(store1.SaveSoftwareUpdateOperationDurable(record).Succeeded);
            }

            // Subsequent Windows boot session (BootId 501 > 500, BootTimeUtc > interruptedAt).
            var postRebootProvider = new FixedBootSessionProvider(new WindowsBootSessionInfo(
                IsAvailable: true,
                BootTimeUtc: interruptedAt.AddMinutes(25),
                BootId: 501,
                Source: "SubsequentWindowsBootSession"));

            using var store2 = new SqlitePersistenceStore(dbPath);
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store2,
                activitySink: store2,
                commandRunner: new CountingWinGetCommandRunner(),
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(
                    RootStatus: UpdateProcessInspectionStatus.ProcessNotFound,
                    ProcessId: pid,
                    ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(),
                    Detail: "Root PID not running after reboot.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: postRebootProvider);

            InterruptedUpdateRecoveryResponse resp = service.AcknowledgeAndClearInterruptedUpdateLock(
                "op-r4-reboot-001",
                confirmed: true);

            Assert.True(resp.Cleared);
            Assert.True(resp.RebootEvidenceRequired);
            Assert.True(resp.RebootEvidenceEstablished);
            Assert.Equal(1, authorizer.RecoveryConfirmCalls);
            Assert.Empty(service.GetUnresolvedSoftwareUpdateOperations());

            DurableSoftwareUpdateOperationRecord terminal = Assert.Single(store2.QueryRecentSoftwareUpdateOperations(10));
            Assert.Equal(SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared, terminal.ReconciliationState);
            Assert.Equal(SecurityOperationStatus.Inconclusive, terminal.TerminalStatus);
            Assert.True(terminal.IsResolved);
            Assert.True(terminal.ProcessTreeObservationIncomplete);
            Assert.True(terminal.RebootEvidenceRequired);
            Assert.True(terminal.RebootEvidenceEstablished);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task R4_06_FailedDurableObservationWrite_FollowedByReconciliation_PreservesNewerInMemoryUncertainty()
    {
        string dbPath = CreateTempDbPath("r4-failed-write-reconcile-merge.db");
        try
        {
            using var innerStore = new SqlitePersistenceStore(dbPath);
            DateTimeOffset bootTime = DateTimeOffset.UtcNow.AddHours(-3);
            var sameBootProvider = new FixedBootSessionProvider(new WindowsBootSessionInfo(
                IsAvailable: true,
                BootTimeUtc: bootTime,
                BootId: 600,
                Source: "SameBootSession"));

            var observedChild = new TrackedUpdateProcessIdentity(
                ProcessId: 88002,
                CreationTime100ns: 133800000900000000L,
                ExecutableName: "installer-child.exe",
                ImagePath: @"C:\Temp\installer-child.exe");

            // Fail durable writes AFTER the initial Running row is persisted so SQLite holds an OLDER clean Running row
            // (ProcessTreeObservationIncomplete = false, DescendantProcesses = []), while in-memory state holds the NEWER
            // uncertain state (ProcessTreeObservationIncomplete = true + observedChild).
            var flakyStore = new FailAfterRunningPersistenceStore(innerStore);
            var runner = new IncompleteObservationWinGetRunner(rootPid: 88001, child: observedChild);
            var authorizer = new RecordingMutationAuthorizer(approveRecovery: true);

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: flakyStore,
                activitySink: flakyStore,
                commandRunner: runner,
                processInspector: new StubProcessInspector(pid => new UpdateProcessInspectionResult(
                    RootStatus: UpdateProcessInspectionStatus.ProcessNotFound,
                    ProcessId: pid,
                    ActiveDescendants: Array.Empty<TrackedUpdateProcessIdentity>(),
                    Detail: "Process no longer running.")),
                mutationAuthorizer: authorizer,
                bootSessionProvider: sameBootProvider);

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates(
                [new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")],
                confirmed: true).Started);

            await WaitForSecurityIdleAsync(service);

            // Verify SQLite still only has the older Running record WITHOUT ProcessTreeObservationIncomplete or child!
            DurableSoftwareUpdateOperationRecord rawSqliteBeforeReconcile = Assert.Single(innerStore.QueryUnresolvedSoftwareUpdateOperations());
            Assert.Equal(SoftwareUpdateReconciliationState.Running, rawSqliteBeforeReconcile.ReconciliationState);
            Assert.False(rawSqliteBeforeReconcile.ProcessTreeObservationIncomplete);
            Assert.Empty(rawSqliteBeforeReconcile.DescendantProcesses);

            // Verify in-memory record captured the newer uncertainty and descendant.
            DurableSoftwareUpdateOperationRecord inMemBeforeReconcile = Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.True(inMemBeforeReconcile.ProcessTreeObservationIncomplete);
            Assert.Contains(inMemBeforeReconcile.DescendantProcesses, d => d.ProcessId == 88002);

            // Now run reconciliation (even while writes remain flaky OR once storage recovers):
            // older SQLite row MUST NOT shadow newer in-memory uncertainty or descendant!
            flakyStore.FailNonRunningWrites = false;
            SoftwareUpdateReconcileResponse reconcileResp = service.ReconcileSoftwareUpdates();
            Assert.Equal(1, reconcileResp.RemainingUnresolvedCount);

            DurableSoftwareUpdateOperationRecord afterReconcile = Assert.Single(service.GetStateSnapshot().UnresolvedWinGetOperations!);
            Assert.True(afterReconcile.ProcessTreeObservationIncomplete);
            Assert.Contains(afterReconcile.DescendantProcesses, d => d.ProcessId == 88002);
            Assert.True(afterReconcile.RebootEvidenceRequired);
            Assert.False(afterReconcile.RebootEvidenceEstablished);
            Assert.False(afterReconcile.RecoveryEligible);

            // Recovery in the same boot session MUST remain blocked because merged ProcessTreeObservationIncomplete was preserved!
            InterruptedUpdateRecoveryResponse recoverResp = service.AcknowledgeAndClearInterruptedUpdateLock(
                afterReconcile.OperationInstanceId,
                confirmed: true);
            Assert.False(recoverResp.Cleared);
            Assert.True(recoverResp.RebootEvidenceRequired);
            Assert.False(recoverResp.RebootEvidenceEstablished);
            Assert.Equal(0, authorizer.RecoveryConfirmCalls);

            // And now that SQLite writes are healthy again, the merged uncertainty & descendant were persisted durably!
            DurableSoftwareUpdateOperationRecord persistedAfterReconcile = Assert.Single(innerStore.QueryUnresolvedSoftwareUpdateOperations());
            Assert.True(persistedAfterReconcile.ProcessTreeObservationIncomplete);
            Assert.Contains(persistedAfterReconcile.DescendantProcesses, d => d.ProcessId == 88002);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // Helpers & isolated stubs
    // =========================================================================

    private static void CreatePreR4V7DatabaseWithLegacySentinelRow(string dbPath, string instanceId, DateTimeOffset createdAtUtc)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE schema_migrations (
                version INTEGER PRIMARY KEY,
                applied_at_utc TEXT NOT NULL,
                description TEXT NOT NULL
            );
            INSERT INTO schema_migrations (version, applied_at_utc, description)
            VALUES (7, @ts, 'Legacy pre-R4 v7 schema');

            CREATE TABLE software_update_operations (
                operation_instance_id TEXT PRIMARY KEY,
                batch_id TEXT NOT NULL,
                package_id TEXT NOT NULL,
                package_name TEXT NOT NULL,
                source TEXT NOT NULL,
                installed_version_before TEXT NULL,
                target_version TEXT NOT NULL,
                observed_installed_version_after TEXT NULL,
                created_at_utc TEXT NOT NULL,
                created_at_ms INTEGER NOT NULL,
                dispatched_at_utc TEXT NULL,
                updated_at_utc TEXT NOT NULL,
                updated_at_ms INTEGER NOT NULL,
                process_id INTEGER NULL,
                process_creation_time_100ns INTEGER NULL,
                process_creation_time_utc TEXT NULL,
                expected_executable_path TEXT NULL,
                descendant_processes_json TEXT NOT NULL DEFAULT '[]',
                reconciliation_state TEXT NOT NULL,
                is_resolved INTEGER NOT NULL,
                terminal_status TEXT NULL,
                exit_code INTEGER NULL,
                restart_required INTEGER NOT NULL DEFAULT 0,
                terminal_evidence TEXT NULL,
                reason TEXT NULL,
                boot_id INTEGER NULL,
                recovery_timestamp_utc TEXT NULL,
                reboot_evidence_required INTEGER NOT NULL DEFAULT 0,
                reboot_evidence_established INTEGER NOT NULL DEFAULT 0
            );

            INSERT INTO software_update_operations (
                operation_instance_id, batch_id, package_id, package_name, source,
                installed_version_before, target_version, observed_installed_version_after,
                created_at_utc, created_at_ms, dispatched_at_utc, updated_at_utc, updated_at_ms,
                process_id, process_creation_time_100ns, process_creation_time_utc,
                expected_executable_path, descendant_processes_json,
                reconciliation_state, is_resolved, terminal_status, exit_code, restart_required,
                terminal_evidence, reason, boot_id)
            VALUES (
                @id, 'batch-legacy', 'Contoso.AppA', 'Contoso App A', 'winget',
                '1.0.0', '2.0.0', NULL,
                @ts, @ms, @ts, @ts, @ms,
                91000, 133800000000000000, @ts,
                @exe, '__CORRUPTED_DESCENDANT_EVIDENCE__',
                'IndeterminatePendingReconciliation', 0, NULL, NULL, 0,
                NULL, 'Legacy corrupted descendant sentinel row', 400);
            """;
        cmd.Parameters.AddWithValue("@id", instanceId);
        cmd.Parameters.AddWithValue("@ts", createdAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@ms", createdAtUtc.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@exe", TrustedWinGetExe);
        cmd.ExecuteNonQuery();
    }

    private static DurableSoftwareUpdateOperationRecord CreateUnresolvedRecord(
        string operationInstanceId,
        DateTimeOffset createdAtUtc,
        int? processId,
        long? creation100ns,
        int? bootId,
        IReadOnlyList<TrackedUpdateProcessIdentity>? descendants = null,
        bool descendantEvidenceCorrupted = false,
        bool processTreeObservationIncomplete = false) =>
        new(
            OperationInstanceId: operationInstanceId,
            BatchId: "batch-r4",
            PackageId: "Contoso.AppA",
            PackageName: "Contoso App A",
            Source: "winget",
            InstalledVersionBefore: "1.0.0",
            TargetVersion: "2.0.0",
            ObservedInstalledVersionAfter: null,
            CreatedAtUtc: createdAtUtc,
            DispatchedAtUtc: createdAtUtc.AddSeconds(1),
            UpdatedAtUtc: createdAtUtc.AddSeconds(5),
            ProcessId: processId,
            ProcessCreationTime100ns: creation100ns,
            ProcessCreationTimeUtc: creation100ns.HasValue ? DateTimeOffset.FromFileTime(creation100ns.Value) : null,
            ExpectedExecutablePath: TrustedWinGetExe,
            DescendantProcesses: descendants ?? Array.Empty<TrackedUpdateProcessIdentity>(),
            ReconciliationState: SoftwareUpdateReconciliationState.TimedOutPendingReconciliation,
            IsResolved: false,
            TerminalStatus: null,
            ExitCode: null,
            RestartRequired: false,
            TerminalEvidence: null,
            Reason: "Interrupted before trustworthy terminal evidence was observed.",
            DescendantEvidenceCorrupted: descendantEvidenceCorrupted,
            ProcessTreeObservationIncomplete: processTreeObservationIncomplete,
            BootId: bootId);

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
        string dir = Path.Combine(Path.GetTempPath(), "vergil-tests-011cr4", Guid.NewGuid().ToString("N"));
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
            DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal",
            true, true, true, true, true, "1.400.0.0", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null,
            Array.Empty<RegisteredAntivirusProduct>(), "Stub", false, null, true, true);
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

    private sealed class StubProcessInspector(Func<int, UpdateProcessInspectionResult> inspect) : IUpdateProcessInspector
    {
        public UpdateProcessInspectionResult InspectProcessTree(
            int rootProcessId,
            long rootCreationTime100ns,
            string? expectedExecutableName,
            IReadOnlyList<TrackedUpdateProcessIdentity>? knownDescendants = null) =>
            inspect(rootProcessId);

        public DescendantDiscoveryResult DiscoverActiveDescendants(int rootProcessId, long rootCreationTime100ns) =>
            new(Array.Empty<TrackedUpdateProcessIdentity>());
    }

    private sealed class FixedBootSessionProvider(WindowsBootSessionInfo info) : IWindowsBootSessionProvider
    {
        public WindowsBootSessionInfo GetCurrentBootSession() => info;
    }

    private sealed class RecordingMutationAuthorizer(bool approveRecovery) : IPrivilegedMutationAuthorizer
    {
        public int RecoveryConfirmCalls { get; private set; }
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
            return approveRecovery;
        }
    }

    private sealed class CountingWinGetCommandRunner : ISecurityCommandRunner
    {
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
    }

    private sealed class IncompleteObservationWinGetRunner(int rootPid, TrackedUpdateProcessIdentity child) : ISecurityCommandRunner
    {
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
            DateTimeOffset now = DateTimeOffset.UtcNow;
            onProcessStarted?.Invoke(rootPid, now.ToFileTime(), now);
            return new CommandExecutionOutput(
                Started: true,
                ExitCode: 0,
                StdOut: string.Empty,
                StdErr: string.Empty,
                LaunchError: "Simulated process snapshot failure during timeout.",
                TimedOut: true,
                ProcessId: rootPid,
                ProcessCreationTime100ns: now.ToFileTime(),
                ProcessCreationTimeUtc: now,
                ActiveDescendants: [child],
                ExecutedImagePath: executablePath,
                ProcessTreeObservationIncomplete: true);
        }
    }

    private sealed class FailAfterRunningPersistenceStore(IPersistenceStore inner) : IPersistenceStore
    {
        public bool FailNonRunningWrites { get; set; } = true;

        public string DatabasePath => inner.DatabasePath;
        public bool IsHealthy => inner.IsHealthy;
        public string? LastError => inner.LastError;
        public long DroppedTelemetryBatchCount => inner.DroppedTelemetryBatchCount;
        public long DroppedTelemetrySampleCount => inner.DroppedTelemetrySampleCount;
        public long FailedWriteCount => inner.FailedWriteCount;
        public PersistenceShutdownResult? LastShutdownResult => inner.LastShutdownResult;

        public void EnqueueTelemetryBatch(DateTimeOffset tickTimestampUtc, IReadOnlyList<PersistedTelemetrySample> samples) =>
            inner.EnqueueTelemetryBatch(tickTimestampUtc, samples);
        public void RecordEvent(ActivityEventCreateRequest request) => inner.RecordEvent(request);
        public PersistenceWriteResult TryRecordEvent(ActivityEventCreateRequest request) => inner.TryRecordEvent(request);
        public Task<PersistenceFlushResult> TryFlushAsync(CancellationToken cancellationToken = default) => inner.TryFlushAsync(cancellationToken);
        public Task FlushAsync(CancellationToken cancellationToken = default) => inner.FlushAsync(cancellationToken);
        public Task<PersistenceShutdownResult> ShutdownAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => inner.ShutdownAsync(timeout, cancellationToken);
        public TelemetryHistoryResponse QueryPersistedHistory(string range, DateTimeOffset? nowUtc = null) => inner.QueryPersistedHistory(range, nowUtc);
        public IReadOnlyList<HistorySamplePoint> LoadRecentHistoryPoints(TimeSpan window, DateTimeOffset? nowUtc = null) => inner.LoadRecentHistoryPoints(window, nowUtc);
        public ActivityLogPageResult QueryActivityEvents(ActivityLogQuery query) => inner.QueryActivityEvents(query);
        public IReadOnlyList<ActivityEventRecord> QueryActivityEventsForExport(ActivityLogQuery query, int maxRows = 10000) => inner.QueryActivityEventsForExport(query, maxRows);
        public ActivityExportQueryResult QueryActivityEventsForExportDetailed(ActivityLogQuery query, int maxRows = 10000, CancellationToken cancellationToken = default) => inner.QueryActivityEventsForExportDetailed(query, maxRows, cancellationToken);
        public void RecordDiagnosticResult(DiagnosticCheckResult result) => inner.RecordDiagnosticResult(result);
        public PersistenceWriteResult TryRecordDiagnosticResult(DiagnosticCheckResult result) => inner.TryRecordDiagnosticResult(result);
        public IReadOnlyList<DiagnosticCheckResult> QueryRecentDiagnosticResults(int maxRows = 50) => inner.QueryRecentDiagnosticResults(maxRows);
        public void RecordMaintenanceResult(MaintenanceExecutionResult result) => inner.RecordMaintenanceResult(result);
        public PersistenceWriteResult TryRecordMaintenanceResult(MaintenanceExecutionResult result) => inner.TryRecordMaintenanceResult(result);
        public IReadOnlyList<MaintenanceExecutionResult> QueryRecentMaintenanceResults(int maxRows = 50) => inner.QueryRecentMaintenanceResults(maxRows);
        public void RecordSecurityUpdateResult(SecurityOperationResult result) => inner.RecordSecurityUpdateResult(result);
        public PersistenceWriteResult TryRecordSecurityUpdateResult(SecurityOperationResult result) => inner.TryRecordSecurityUpdateResult(result);
        public IReadOnlyList<SecurityOperationResult> QueryRecentSecurityUpdateResults(int maxRows = 50) => inner.QueryRecentSecurityUpdateResults(maxRows);
        public Task<PersistenceWriteResult> SaveServicingOperationDurableAsync(DurableServicingOperationRecord record, CancellationToken cancellationToken = default) => inner.SaveServicingOperationDurableAsync(record, cancellationToken);
        public PersistenceWriteResult SaveServicingOperationDurable(DurableServicingOperationRecord record, CancellationToken cancellationToken = default) => inner.SaveServicingOperationDurable(record, cancellationToken);
        public IReadOnlyList<DurableServicingOperationRecord> QueryUnresolvedServicingOperations() => inner.QueryUnresolvedServicingOperations();
        public IReadOnlyList<DurableServicingOperationRecord> QueryRecentServicingOperations(int maxRows = 50) => inner.QueryRecentServicingOperations(maxRows);

        public PersistenceWriteResult SaveSoftwareUpdateOperationDurable(DurableSoftwareUpdateOperationRecord record, CancellationToken cancellationToken = default)
        {
            if (FailNonRunningWrites
                && record.ReconciliationState is SoftwareUpdateReconciliationState.TimedOutPendingReconciliation
                    or SoftwareUpdateReconciliationState.CommunicationOrObservationFailed
                    or SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation)
            {
                return new PersistenceWriteResult(false, "Simulated transient SQLite failure when persisting post-dispatch observation.");
            }
            return inner.SaveSoftwareUpdateOperationDurable(record, cancellationToken);
        }

        public Task<PersistenceWriteResult> SaveSoftwareUpdateOperationDurableAsync(DurableSoftwareUpdateOperationRecord record, CancellationToken cancellationToken = default) =>
            Task.FromResult(SaveSoftwareUpdateOperationDurable(record, cancellationToken));

        public IReadOnlyList<DurableSoftwareUpdateOperationRecord> QueryUnresolvedSoftwareUpdateOperations() => inner.QueryUnresolvedSoftwareUpdateOperations();
        public IReadOnlyList<DurableSoftwareUpdateOperationRecord> QueryRecentSoftwareUpdateOperations(int maxRows = 50) => inner.QueryRecentSoftwareUpdateOperations(maxRows);

        public long RecordNotification(AppNotification notification) => inner.RecordNotification(notification);
        public IReadOnlyList<AppNotification> QueryActiveNotifications(int maxRows = 100) => inner.QueryActiveNotifications(maxRows);
        public void MarkNotificationsRead(long? notificationId = null) => inner.MarkNotificationsRead(notificationId);
        public void DismissNotification(long notificationId) => inner.DismissNotification(notificationId);
        public void ClearNotifications() => inner.ClearNotifications();

        public StorageStatistics GetStorageStatistics() => inner.GetStorageStatistics();
        public ClearDataResult ClearTelemetryHistory() => inner.ClearTelemetryHistory();
        public ClearDataResult ClearTelemetryHistory(TimeSpan? timeout, CancellationToken cancellationToken = default) => inner.ClearTelemetryHistory(timeout, cancellationToken);
        public Task<ClearDataResult> ClearTelemetryHistoryAsync(TimeSpan? timeout, CancellationToken cancellationToken, Action onCommitted) =>
            inner.ClearTelemetryHistoryAsync(timeout, cancellationToken, onCommitted);
        public ClearDataResult ClearActivityLog() => inner.ClearActivityLog();
        public ClearDataResult ClearActivityLog(TimeSpan? timeout, CancellationToken cancellationToken = default) => inner.ClearActivityLog(timeout, cancellationToken);
        public int EnforceRetention(DateTimeOffset? nowUtc = null) => inner.EnforceRetention(nowUtc);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
