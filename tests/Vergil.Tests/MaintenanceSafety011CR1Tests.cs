using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Maintenance;
using Vergil.Core.Messaging;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Security;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Targeted regression test suite for Task 011C-R1 residual safety corrections:
/// - R-011C-01: Production WindowsSecurityCommandRunner post-dispatch exception handling with real inert processes.
/// - R-011C-02: Process-tree observation completeness, stream-drain failure propagation, missing root identity,
///              corrupted persisted descendants, matching-version-while-uncertain, and withheld WinGet mutation path.
/// - R-011C-03: Explicit unknown antivirus productState representation (null, malformed, 0u, unsupported bitmasks).
/// - R-011C-04: Withheld direct temporary-file deletion, exclusion of insufficient heuristics, handle-bound
///              pre-deletion eligibility revalidation, and Windows Storage Settings delegation.
/// Operates strictly on isolated synthetic fixtures, temporary SQLite databases, and inert processes.
/// </summary>
public sealed class MaintenanceSafety011CR1Tests
{
    // =========================================================================
    // R-011C-01 — WinGet Post-Dispatch Exception Handling (Real Production Runner)
    // =========================================================================

    [Fact]
    public async Task R011C01_ExceptionBeforeProcessDispatch_IsClassifiedAsConfirmedLaunchFailure()
    {
        string dbPath = CreateTempDbPath("r011c01-pre-dispatch.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");

            var realRunner = new WindowsSecurityCommandRunner(
                identityResolver: new FixedTrustedIdentityResolver(pingExe),
                allowInertTestExecutable: true,
                beforeDispatchHook: () => throw new InvalidOperationException("Simulated pre-dispatch failure."));

            var hybrid = new ProductionRunnerBridge(realRunner, pingExe, ["-n", "1", "127.0.0.1"]);

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: hybrid,
                winGetOperationTimeout: TimeSpan.FromSeconds(5));

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates(
                [new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")],
                confirmed: true).Started);

            await WaitForSecurityIdleAsync(service);

            SecurityOperationResult res = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.Failed, res.Status);
            Assert.Equal(SoftwareUpdateReconciliationState.ConfirmedLaunchFailure, res.ReconciliationState);
            Assert.Empty(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Empty(store.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task R011C01_ExceptionAfterProcessCreationBeforeIdentityCapture_NeverConfirmedLaunchFailure_StopsBatch_AndDoesNotKillInertProcess()
    {
        string dbPath = CreateTempDbPath("r011c01-after-create.db");
        int? spawnedPid = null;
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");

            var realRunner = new WindowsSecurityCommandRunner(
                identityResolver: new FixedTrustedIdentityResolver(pingExe),
                allowInertTestExecutable: true,
                afterProcessCreatedBeforeIdentityHook: proc =>
                {
                    spawnedPid = proc.Id;
                    throw new InvalidOperationException("Simulated exception right after Process.Start before PID/creation-time capture.");
                });

            var hybrid = new ProductionRunnerBridge(realRunner, pingExe, ["-n", "12", "127.0.0.1"]);

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: hybrid,
                winGetOperationTimeout: TimeSpan.FromSeconds(5));

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates(
            [
                new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0"),
                new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")
            ], confirmed: true).Started);

            await WaitForSecurityIdleAsync(service);

            // Package 2 MUST NEVER start!
            Assert.Equal(1, hybrid.UpgradeCalls);

            // Operation MUST NOT be classified as ConfirmedLaunchFailure!
            SecurityOperationResult res = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.PendingReconciliation, res.Status);
            Assert.Equal(SoftwareUpdateReconciliationState.CommunicationOrObservationFailed, res.ReconciliationState);

            DurableSoftwareUpdateOperationRecord unresolved = Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
            Assert.Equal(SoftwareUpdateReconciliationState.CommunicationOrObservationFailed, unresolved.ReconciliationState);
            Assert.False(unresolved.IsResolved);

            // Real inert process MUST STILL BE RUNNING (VERGIL never kills processes!).
            Assert.NotNull(spawnedPid);
            using Process live = Process.GetProcessById(spawnedPid!.Value);
            Assert.False(live.HasExited, "Production runner must NEVER kill a process on post-dispatch exception!");

            // Subsequent incompatible update MUST be blocked.
            Assert.False(service.StartWinGetUpdates(
                [new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")],
                confirmed: true).Started);
        }
        finally
        {
            CleanupInertPid(spawnedPid);
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public void R011C01_ProcessStartCallbackFailure_PreservesCapturedIdentity_AndDoesNotKillInertProcess()
    {
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        int? spawnedPid = null;
        try
        {
            var realRunner = new WindowsSecurityCommandRunner(
                identityResolver: new FixedTrustedIdentityResolver(pingExe),
                allowInertTestExecutable: true);

            CommandExecutionOutput output = realRunner.RunProcessWithTracking(
                pingExe,
                ["-n", "12", "127.0.0.1"],
                TimeSpan.FromSeconds(5),
                onProcessStarted: (pid, _, _) =>
                {
                    spawnedPid = pid;
                    throw new IOException("Simulated onProcessStarted callback failure.");
                });

            Assert.True(output.Started);
            Assert.True(output.CommunicationFailed);
            Assert.False(output.LaunchUncertain);
            Assert.NotNull(output.ProcessId);
            Assert.NotNull(output.ProcessCreationTime100ns);
            Assert.Equal(spawnedPid, output.ProcessId);

            // Inert process must STILL be running (never killed on callback exception).
            using Process live = Process.GetProcessById(spawnedPid!.Value);
            Assert.False(live.HasExited);
        }
        finally
        {
            CleanupInertPid(spawnedPid);
        }
    }

    [Fact]
    public async Task R011C01_ExceptionDuringTrackingOrOutputCollection_AndPostDispatchFailureWithoutRunningTransition_StopBatch()
    {
        string dbPath = CreateTempDbPath("r011c01-output-and-no-running.db");
        try
        {
            // Part A: Exception during output collection in real production runner -> preserves Started=true, OutputObservationFailed=true, stops batch!
            int writeIndex = 0;
            using var store = new SqlitePersistenceStore(
                dbPath, 7, 90, 16, 64, 32,
                beforeOperationHook: op =>
                {
                    // Writes 1 (IntentPersisted) & 2 (Dispatching) succeed; Write 3 (Running inside onProcessStarted) FAILS!
                    // Write 4 (CommunicationOrObservationFailed) succeeds -> proves post-dispatch failure WITHOUT durable Running transition!
                    if (op == "write:softwareUpdate" && Interlocked.Increment(ref writeIndex) == 3)
                    {
                        throw new IOException("Simulated SQLite write error during Running transition.");
                    }
                });

            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var realRunner = new WindowsSecurityCommandRunner(
                identityResolver: new FixedTrustedIdentityResolver(cmdExe),
                allowInertTestExecutable: true,
                readStreamOverride: (_, _) => Task.FromException<string>(new IOException("Simulated stdout pipe read failure.")));

            var hybrid = new ProductionRunnerBridge(realRunner, cmdExe, ["/c", "echo", "ok"]);

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: hybrid,
                winGetOperationTimeout: TimeSpan.FromSeconds(5));

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates(
            [
                new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0"),
                new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")
            ], confirmed: true).Started);

            await WaitForSecurityIdleAsync(service);

            // Package 2 MUST NOT start!
            Assert.Equal(1, hybrid.UpgradeCalls);

            SecurityOperationResult res = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.PendingReconciliation, res.Status);
            Assert.Equal(SoftwareUpdateReconciliationState.CommunicationOrObservationFailed, res.ReconciliationState);

            DurableSoftwareUpdateOperationRecord unresolved = Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
            Assert.Equal(SoftwareUpdateReconciliationState.CommunicationOrObservationFailed, unresolved.ReconciliationState);
            Assert.NotNull(unresolved.ProcessId);
            Assert.NotNull(unresolved.ProcessCreationTime100ns);
            Assert.False(unresolved.IsResolved);

            // Subsequent update request remains blocked.
            Assert.False(service.StartWinGetUpdates(
                [new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")],
                confirmed: true).Started);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // R-011C-02 — Insufficient WinGet Terminal Evidence & Withholding
    // =========================================================================

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void HistoricalBootstrapper_RetainsSurvivingTree(bool reused, bool partial)
    {
        var inspector = new WindowsUpdateProcessInspector(
            () => new(!partial, [new(30, 20, "setup", 300), new(40, 30, "worker", 400), new(50, 20, "later", 500)], partial ? "Enumeration failed" : null),
            pid => new(true, true, true, pid * 10, null),
            (pid, _, _) => pid == 20 && reused
                ? new(UpdateProcessInspectionStatus.PidReusedByDifferentProcess, 450, null, "Reused")
                : new(UpdateProcessInspectionStatus.ProcessNotFound, null, null, "Exited"));
        var result = inspector.InspectProcessTree(10, 100, null, [new(20, 200, "bootstrap")]);
        Assert.Contains(result.ActiveDescendants!, p => p.ProcessId == 30);
        Assert.Contains(result.ActiveDescendants!, p => p.ProcessId == 40);
        Assert.Equal(!reused, result.ActiveDescendants!.Any(p => p.ProcessId == 50));
        Assert.Equal(partial, result.ProcessTreeObservationIncomplete);
    }

    [Fact]
    public void R013C01_ExitBetweenNativeObservations_RetainsSurvivingChild()
    {
        int parentPid = Environment.ProcessId; // Supplies a valid query handle. Both lifetime observations are controlled.
        int childPid = parentPid + 1;
        bool exited = false;
        bool timesAvailable = true;
        int terminalTime = 140;
        bool childPresent = true;

        bool ReadStatus(IntPtr handle, out uint code)
        {
            code = exited ? 0u : 259u;
            exited = true;
            return true;
        }

        bool ReadTimes(IntPtr handle, out FILETIME creation, out FILETIME exit, out FILETIME kernel, out FILETIME user)
        {
            creation = new() { dwLowDateTime = 100 };
            // A live timing sample can return a plausible, but undefined, exit time before the child was born.
            exit = new() { dwLowDateTime = exited ? terminalTime : 110 };
            exited = true;
            kernel = user = default;
            return timesAvailable;
        }

        var inspector = new WindowsUpdateProcessInspector(
            snapshotReaderOverride: () => new(true, childPresent ? [new(childPid, parentPid, "installer", 120)] : []),
            childProbeOverride: _ => new(true, true, true, 120, null),
            readExitCode: ReadStatus, readProcessTimes: ReadTimes,
            wait: (_, _) => exited ? 0u : 258u);

        var duringExit = inspector.InspectProcessTree(parentPid, 100, null);
        Assert.Equal(childPid, Assert.Single(duringExit.ActiveDescendants!).ProcessId);
        Assert.True(duringExit.HasAnyActiveOrUnverifiableProcess);

        var afterExit = inspector.InspectProcessTree(parentPid, 100, null);
        Assert.Equal(UpdateProcessInspectionStatus.ConfirmedProcessExited, afterExit.RootStatus);
        Assert.Equal(childPid, Assert.Single(afterExit.ActiveDescendants!).ProcessId);
        childPresent = false;
        Assert.False(inspector.InspectProcessTree(parentPid, 100, null).HasAnyActiveOrUnverifiableProcess);

        terminalTime = 0;
        Assert.Equal(UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable,
            inspector.InspectProcessTree(parentPid, 100, null).RootStatus);
        timesAvailable = false;
        Assert.Equal(UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable,
            inspector.InspectProcessTree(parentPid, 100, null).RootStatus);
    }

    [Fact]
    public void R011C02_ProcessSnapshotFailure_AndInaccessibleKnownOrNewlyDiscoveredDescendants_PropagatedAsUncertainty()
    {
        // 1. Process snapshot enumeration failure -> ObservationIncomplete & ProcessTreeObservationIncomplete = true!
        var snapFailInspector = new WindowsUpdateProcessInspector(
            snapshotReaderOverride: () => new WindowsUpdateProcessInspector.ProcessSnapshotReadResult(
                false, Array.Empty<WindowsUpdateProcessInspector.SnapshotProcessEntry>(), "Simulated CreateToolhelp32Snapshot failure (error 8)."),
            singleProcessOverride: (_, _, _) => new WindowsUpdateProcessInspector.SingleProcessInspectionOutcome(
                UpdateProcessInspectionStatus.ConfirmedProcessExited, 133000000000000000L, null, "Confirmed exited."));

        DescendantDiscoveryResult discFail = snapFailInspector.DiscoverActiveDescendants(1234, 133000000000000000L);
        Assert.True(discFail.ObservationIncomplete);
        Assert.Contains("CreateToolhelp32Snapshot", discFail.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        UpdateProcessInspectionResult treeSnapFail = snapFailInspector.InspectProcessTree(1234, 133000000000000000L, "winget.exe");
        Assert.Equal(UpdateProcessInspectionStatus.ConfirmedProcessExited, treeSnapFail.RootStatus);
        Assert.True(treeSnapFail.ProcessTreeObservationIncomplete);
        Assert.True(treeSnapFail.HasAnyActiveOrUnverifiableProcess);

        // 2. Inaccessible PREVIOUSLY OBSERVED descendant -> HasUnverifiableDescendant = true!
        var knownChild = new TrackedUpdateProcessIdentity(5555, 133000000000001000L, "setup.exe");
        var knownInaccessibleInspector = new WindowsUpdateProcessInspector(
            snapshotReaderOverride: () => new WindowsUpdateProcessInspector.ProcessSnapshotReadResult(
                true, Array.Empty<WindowsUpdateProcessInspector.SnapshotProcessEntry>()),
            singleProcessOverride: (pid, _, _) => pid == 5555
                ? new WindowsUpdateProcessInspector.SingleProcessInspectionOutcome(
                    UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable, null, null, "Access denied inspecting elevated child.")
                : new WindowsUpdateProcessInspector.SingleProcessInspectionOutcome(
                    UpdateProcessInspectionStatus.ConfirmedProcessExited, 133000000000000000L, null, "Root exited."));

        UpdateProcessInspectionResult treeKnownInacc = knownInaccessibleInspector.InspectProcessTree(
            1234, 133000000000000000L, "winget.exe", [knownChild]);
        Assert.True(treeKnownInacc.HasUnverifiableDescendant);
        Assert.True(treeKnownInacc.HasAnyActiveOrUnverifiableProcess);

        // 3. Inaccessible NEWLY DISCOVERED descendant (e.g. elevated child whose OpenProcess returns Access Denied)!
        var newInaccessibleInspector = new WindowsUpdateProcessInspector(
            snapshotReaderOverride: () => new WindowsUpdateProcessInspector.ProcessSnapshotReadResult(
                true, [new WindowsUpdateProcessInspector.SnapshotProcessEntry(6666, 1234, "msiexec.exe", 133000000000001000L)]),
            childProbeOverride: pid => pid == 6666
                ? new WindowsUpdateProcessInspector.ChildProcessProbeResult(
                    Exists: true, Accessible: false, IsStillActive: true, CreationTime100ns: null, ImagePath: null, Error: "Access denied (elevated installer)")
                : new WindowsUpdateProcessInspector.ChildProcessProbeResult(false, true, false, null, null),
            singleProcessOverride: (_, _, _) => new WindowsUpdateProcessInspector.SingleProcessInspectionOutcome(
                UpdateProcessInspectionStatus.ConfirmedProcessExited, 133000000000000000L, null, "Root exited."));

        UpdateProcessInspectionResult treeNewInacc = newInaccessibleInspector.InspectProcessTree(1234, 133000000000000000L, "winget.exe");
        Assert.True(treeNewInacc.HasUnverifiableDescendant);
        Assert.True(treeNewInacc.ProcessTreeObservationIncomplete);
        Assert.True(treeNewInacc.HasAnyActiveOrUnverifiableProcess);
    }

    [Fact]
    public async Task R011C02_IncompletePostExitObservation_AndStreamDrainTimeout_PropagatedAndStopBatch()
    {
        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        // 1. Stream-drain timeout (NEVER silently converted to empty output!)
        using var neverComplete = new ManualResetEventSlim(false);
        var drainTimeoutRunner = new WindowsSecurityCommandRunner(
            identityResolver: new FixedTrustedIdentityResolver(cmdExe),
            allowInertTestExecutable: true,
            readStreamOverride: async (_, _) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                return "late";
            },
            postExitStreamDrainWindow: TimeSpan.FromMilliseconds(120));

        CommandExecutionOutput drainOut = drainTimeoutRunner.RunProcessWithTracking(
            cmdExe, ["/c", "exit", "0"], TimeSpan.FromSeconds(5));
        Assert.True(drainOut.Started);
        Assert.True(drainOut.OutputObservationFailed);
        Assert.Contains("Timed out draining", drainOut.ObservationFailureDetail ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 2. Incomplete post-exit process-tree observation propagated through runner -> SecurityUpdateService stops batch!
        string dbPath = CreateTempDbPath("r011c02-postexit-incomplete.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            var incompleteInspector = new WindowsUpdateProcessInspector(
                snapshotReaderOverride: () => new WindowsUpdateProcessInspector.ProcessSnapshotReadResult(
                    false, Array.Empty<WindowsUpdateProcessInspector.SnapshotProcessEntry>(), "Snapshot failure after exit."),
                singleProcessOverride: (_, _, _) => new WindowsUpdateProcessInspector.SingleProcessInspectionOutcome(
                    UpdateProcessInspectionStatus.ConfirmedProcessExited, 133000000000000000L, null, "Exited."));

            var runnerWithIncompleteTree = new WindowsSecurityCommandRunner(
                identityResolver: new FixedTrustedIdentityResolver(cmdExe),
                processInspector: incompleteInspector,
                allowInertTestExecutable: true);

            var hybrid = new ProductionRunnerBridge(runnerWithIncompleteTree, cmdExe, ["/c", "echo", "Successfully installed"]);

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: hybrid,
                processInspector: incompleteInspector,
                packageVersionProvider: new StubVersionProvider("2.0.0"),
                winGetOperationTimeout: TimeSpan.FromSeconds(5));

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates(
            [
                new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0"),
                new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")
            ], confirmed: true).Started);

            await WaitForSecurityIdleAsync(service);

            Assert.Equal(1, hybrid.UpgradeCalls); // Package 2 never started!
            Assert.Equal(SecurityOperationStatus.PendingReconciliation, service.GetStateSnapshot().RecentResults[0].Status);
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public void R011C02_MissingRootIdentity_CorruptedPersistedDescendants_AndMatchingTargetVersion_PreserveProtectionAcrossRestart()
    {
        string dbPath = CreateTempDbPath("r011c02-reconcile-uncertainty.db");
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;

            // Seed real SQLite with 3 unresolved post-dispatch records:
            // (A) Missing original root identity (ProcessId = null, CreationTime = null)
            // (B) Corrupted/unreadable descendant_processes_json
            // (C) Valid PID + known descendant (process gone), while `winget list` returns exact TargetVersion "2.0.0"
            using (var store1 = new SqlitePersistenceStore(dbPath))
            {
                var missingRoot = new DurableSoftwareUpdateOperationRecord(
                    "op-missing-root", "b1", "Contoso.AppA", "App A", "winget", "1.0.0", "2.0.0", null,
                    now, now, now, ProcessId: null, ProcessCreationTime100ns: null, ProcessCreationTimeUtc: null,
                    ExpectedExecutablePath: @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe\winget.exe",
                    DescendantProcesses: Array.Empty<TrackedUpdateProcessIdentity>(),
                    ReconciliationState: SoftwareUpdateReconciliationState.Dispatching,
                    IsResolved: false, null, null, false, null, "Interrupted before PID capture.");

                var withCorruptDesc = missingRoot with
                {
                    OperationInstanceId = "op-corrupt-desc",
                    PackageId = "Contoso.AppB",
                    ProcessId = 44444,
                    ProcessCreationTime100ns = 133000000000000000L,
                    ReconciliationState = SoftwareUpdateReconciliationState.TimedOutPendingReconciliation
                };

                var knownChild = new TrackedUpdateProcessIdentity(88888, 133000000000005000L, "installer.exe");
                var matchingVersionUncertain = withCorruptDesc with
                {
                    OperationInstanceId = "op-match-uncertain",
                    PackageId = "Contoso.AppC",
                    DescendantProcesses = [knownChild]
                };

                Assert.True(store1.SaveSoftwareUpdateOperationDurable(missingRoot).Succeeded);
                Assert.True(store1.SaveSoftwareUpdateOperationDurable(withCorruptDesc).Succeeded);
                Assert.True(store1.SaveSoftwareUpdateOperationDurable(matchingVersionUncertain).Succeeded);
            }

            // Inject corrupt/unreadable JSON directly into descendant_processes_json for op-corrupt-desc.
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE software_update_operations SET descendant_processes_json = '{corrupted-json' WHERE operation_instance_id = 'op-corrupt-desc';";
                Assert.Equal(1, cmd.ExecuteNonQuery());
            }

            // Restart into new SqlitePersistenceStore + SecurityUpdateService!
            using (var store2 = new SqlitePersistenceStore(dbPath))
            {
                IReadOnlyList<DurableSoftwareUpdateOperationRecord> loaded = store2.QueryUnresolvedSoftwareUpdateOperations();
                Assert.Equal(3, loaded.Count);
                DurableSoftwareUpdateOperationRecord corruptLoaded = Assert.Single(loaded, r => r.OperationInstanceId == "op-corrupt-desc");
                Assert.True(corruptLoaded.DescendantEvidenceCorrupted, "Unreadable descendant JSON MUST NOT be silently converted to a trustworthy empty list!");

                var absentInspector = new WindowsUpdateProcessInspector(
                    snapshotReaderOverride: () => new WindowsUpdateProcessInspector.ProcessSnapshotReadResult(
                        true, Array.Empty<WindowsUpdateProcessInspector.SnapshotProcessEntry>()),
                    singleProcessOverride: (_, _, _) => new WindowsUpdateProcessInspector.SingleProcessInspectionOutcome(
                        UpdateProcessInspectionStatus.ProcessNotFound, null, null, "Process absent."));

                // Version provider reports exact TargetVersion "2.0.0" for ALL packages!
                using var service2 = new SecurityUpdateService(
                    new ActiveDefenderStub(),
                    new InertElevatedClient(),
                    persistenceStore: store2,
                    activitySink: store2,
                    commandRunner: new StubDiscoveryOnlyWinGetRunner(),
                    processInspector: absentInspector,
                    packageVersionProvider: new StubVersionProvider("2.0.0"));

                SoftwareUpdateReconcileResponse recon = service2.ReconcileSoftwareUpdates();
                Assert.True(recon.Attempted);
                // ALL 3 MUST REMAIN UNRESOLVED — neither missing root identity, nor corrupt descendants,
                // nor matching target version after interruption may release operation protection!
                Assert.Equal(3, recon.RemainingUnresolvedCount);
                Assert.Equal(0, recon.ResolvedCount);

                IReadOnlyList<DurableSoftwareUpdateOperationRecord> afterRecon = store2.QueryUnresolvedSoftwareUpdateOperations();
                Assert.Equal(3, afterRecon.Count);

                // Known descendant identity MUST be preserved across reconciliation and restart!
                DurableSoftwareUpdateOperationRecord preservedMatch = Assert.Single(afterRecon, r => r.OperationInstanceId == "op-match-uncertain");
                Assert.Single(preservedMatch.DescendantProcesses);
                Assert.Equal(88888, preservedMatch.DescendantProcesses[0].ProcessId);
                Assert.Equal("2.0.0", preservedMatch.ObservedInstalledVersionAfter);

                // Corrupted descendant flag MUST remain intact across reconciliation and restart!
                DurableSoftwareUpdateOperationRecord preservedCorrupt = Assert.Single(afterRecon, r => r.OperationInstanceId == "op-corrupt-desc");
                Assert.True(preservedCorrupt.DescendantEvidenceCorrupted);

                // Incompatible update requests remain blocked!
                Assert.True(service2.DiscoverWinGetUpdates().Succeeded);
                Assert.False(service2.StartWinGetUpdates(
                    [new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")],
                    confirmed: true).Started);
            }
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task R011C02_R2_ProductionWinGetExecution_EnabledWithoutBypass_ExecutesExactSelectionAndSupportsComplementaryStoreTool()
    {
        string dbPath = CreateTempDbPath("r011c-r2-winget-prod.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            var runner = new StubDiscoveryOnlyWinGetRunner();

            // Production public constructor (ZERO test-only bypass flags!)
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner,
                packageVersionProvider: new StubVersionProvider("2.0.0"));

            WinGetDiscoveryResult discovery = service.DiscoverWinGetUpdates();
            Assert.True(discovery.Succeeded);
            Assert.False(discovery.Capability.DirectExecutionWithheld);
            Assert.NotEmpty(discovery.Updates);

            string? launchedExe = null;
            IReadOnlyList<string>? launchedArgs = null;
            var nativeLauncher = new WindowsNativeToolLauncher(
                launchProcessOverride: (exe, args) => { launchedExe = exe; launchedArgs = args; return true; });

            var host = new WebViewHostSecurity(
                new FoundationMetadataProvider(),
                securityUpdateService: service,
                nativeToolLauncher: nativeLauncher);

            // Confirmed selected-package update succeeds through production host bridge!
            using (var bridgeDoc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                "{\"action\":\"updates:installSelected\",\"packages\":[{\"packageId\":\"Contoso.AppA\",\"source\":\"winget\",\"targetVersion\":\"2.0.0\"}],\"confirmed\":true}")))
            {
                Assert.True(bridgeDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(bridgeDoc.RootElement.GetProperty("payload").GetProperty("started").GetBoolean());
            }

            await WaitForSecurityIdleAsync(service);

            Assert.Equal(1, runner.UpgradeCalls);
            Assert.Equal(["upgrade", "--id", "Contoso.AppA", "--exact", "--source", "winget", "--version", "2.0.0"], runner.LastUpgradeArgs);
            SecurityOperationResult latest = Assert.Single(service.GetStateSnapshot().RecentResults);
            Assert.Equal(SecurityOperationStatus.Completed, latest.Status);
            Assert.Equal("2.0.0", latest.InstalledVersionAfter);
            Assert.Empty(store.QueryUnresolvedSoftwareUpdateOperations());

            // Read-only reconciliation remains available through host bridge!
            using (var reconDoc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                "{\"action\":\"updates:reconcile\"}")))
            {
                Assert.True(reconDoc.RootElement.GetProperty("ok").GetBoolean());
            }

            // Complementary allowlisted native tool (Microsoft Store Updates) remains available!
            using (var storeDoc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"microsoftStoreUpdates\"}")))
            {
                Assert.True(storeDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(storeDoc.RootElement.GetProperty("payload").GetProperty("opened").GetBoolean());
            }
            Assert.EndsWith(@"\explorer.exe", launchedExe!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(["ms-windows-store://downloadsandupdates"], launchedArgs);
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // R-011C-03 — Unknown Antivirus Product State
    // =========================================================================

    [Fact]
    public void R011C03_SecurityCenterProductState_HandlesNullMalformedZeroUnsupportedValidActiveAndInactive_Consistently()
    {
        // 1. Null productState -> Unknown / Unknown (NEVER false / true!)
        DecodedSecurityCenterProductState nullState = DefenderStatus.DecodeSecurityCenterProductStateValue(null);
        Assert.Equal(SecurityProductProtectionStatus.Unknown, nullState.ProtectionStatus);
        Assert.Equal(SecurityProductDefinitionStatus.Unknown, nullState.DefinitionStatus);
        Assert.Null(nullState.IsEnabled);
        Assert.Null(nullState.IsUpToDate);
        Assert.NotNull(nullState.ParseError);

        // 2. Malformed productState (string, negative int, boolean, 0u) -> Unknown / Unknown
        foreach (object malformed in new object[] { "not-a-number", -1, true, 0u, 0 })
        {
            DecodedSecurityCenterProductState bad = DefenderStatus.DecodeSecurityCenterProductStateValue(malformed);
            Assert.Equal(SecurityProductProtectionStatus.Unknown, bad.ProtectionStatus);
            Assert.Equal(SecurityProductDefinitionStatus.Unknown, bad.DefinitionStatus);
            Assert.Null(bad.IsEnabled);
            Assert.Null(bad.IsUpToDate);
        }

        // 3. Unsupported bitmask encodings -> Unknown (never fabricated Disabled or UpToDate!)
        foreach (uint unsupported in new[] { 0xFF061000u, 0x045000u, 0x041005u, 0x041200u })
        {
            DecodedSecurityCenterProductState unsup = DefenderStatus.DecodeSecurityCenterProductStateDetails(unsupported);
            Assert.Equal(SecurityProductProtectionStatus.Unknown, unsup.ProtectionStatus);
            Assert.Equal(SecurityProductDefinitionStatus.Unknown, unsup.DefinitionStatus);
            Assert.Null(unsup.IsEnabled);
            Assert.Null(unsup.IsUpToDate);
        }

        // Unsupported definition nibble with valid scanner nibble -> definitions MUST be Unknown (never UpToDate!)
        DecodedSecurityCenterProductState badDef = DefenderStatus.DecodeSecurityCenterProductStateDetails(0x041020u);
        Assert.Equal(SecurityProductProtectionStatus.Enabled, badDef.ProtectionStatus);
        Assert.Equal(SecurityProductDefinitionStatus.Unknown, badDef.DefinitionStatus);
        Assert.Null(badDef.IsUpToDate);

        // 4. Valid inactive products (real Windows 11 Defender 0x060100 = 393472, third-party 0x040000 = 262144)
        DecodedSecurityCenterProductState inactiveDef = DefenderStatus.DecodeSecurityCenterProductStateValue(393472u);
        Assert.Equal(SecurityProductProtectionStatus.Disabled, inactiveDef.ProtectionStatus);
        Assert.Equal(SecurityProductDefinitionStatus.UpToDate, inactiveDef.DefinitionStatus);
        Assert.False(inactiveDef.IsEnabled);
        Assert.True(inactiveDef.IsUpToDate);

        // 5. Valid active products (real Windows 11 Avast 0x041000 = 266240, Defender active out-of-date 0x061110 = 397584)
        DecodedSecurityCenterProductState activeAv = DefenderStatus.DecodeSecurityCenterProductStateValue(266240u);
        Assert.Equal(SecurityProductProtectionStatus.Enabled, activeAv.ProtectionStatus);
        Assert.Equal(SecurityProductDefinitionStatus.UpToDate, activeAv.DefinitionStatus);
        Assert.True(activeAv.IsEnabled);
        Assert.True(activeAv.IsUpToDate);

        DecodedSecurityCenterProductState activeOutOfDate = DefenderStatus.DecodeSecurityCenterProductStateValue(397584u);
        Assert.Equal(SecurityProductProtectionStatus.Enabled, activeOutOfDate.ProtectionStatus);
        Assert.Equal(SecurityProductDefinitionStatus.OutOfDate, activeOutOfDate.DefinitionStatus);
        Assert.True(activeOutOfDate.IsEnabled);
        Assert.False(activeOutOfDate.IsUpToDate);
    }

    [Fact]
    public void R011C03_UnknownThirdPartyProductStateWhileDefenderActive_AndProviderExceptions_BlockAllDefenderMutations()
    {
        // Build via shared factory used by BOTH WindowsDefenderMonitor and ElevatedDefenderProvider!
        RegisteredAntivirusProduct defenderActive = DefenderStatus.CreateRegisteredProductFromSecurityCenter(
            "Windows Defender",
            DefenderStatus.MicrosoftDefenderSecurityCenterGuid,
            "windowsdefender://",
            @"%ProgramFiles%\Windows Defender\MsMpEng.exe",
            397568u); // 0x061100

        RegisteredAntivirusProduct thirdPartyNullState = DefenderStatus.CreateRegisteredProductFromSecurityCenter(
            "Vendor AV Suite",
            "{22222222-3333-4444-5555-666666666666}",
            @"C:\Program Files\VendorAV\av.exe",
            null,
            rawProductState: null);

        Assert.Equal(SecurityProductProtectionStatus.Unknown, thirdPartyNullState.ProtectionStatus);
        Assert.Equal(SecurityProductDefinitionStatus.Unknown, thirdPartyNullState.DefinitionStatus);
        Assert.Null(thirdPartyNullState.IsEnabled);
        Assert.Null(thirdPartyNullState.IsUpToDate);

        // Unknown third-party product state while Defender reports Active -> MUST classify UnknownOrContradictory!
        var (state, _) = DefenderStatus.ClassifyState(
            serviceEnabled: true,
            antivirusEnabled: true,
            realTimeEnabled: true,
            runningMode: "Normal",
            registeredProducts: [defenderActive, thirdPartyNullState],
            securityCenterQuerySucceeded: true,
            defenderProviderQuerySucceeded: true);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, state);

        // Even if someone forcibly constructed a DefenderStatus with ProtectionState=Active + unknown product,
        // EvaluateDefenderAvailability MUST still block ALL Defender actions and keep elevated fallback withheld!
        var forcedActiveWithUnknown = new DefenderStatus(
            DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Forced", "Normal",
            true, true, true, true, true, "1.425.0.0", DateTimeOffset.UtcNow, null, null,
            [defenderActive, thirdPartyNullState], "Fixture", false, null,
            SecurityCenterQuerySucceeded: true, DefenderProviderQuerySucceeded: true);

        DefenderActionAvailability avail = SecurityUpdateValidator.EvaluateDefenderAvailability(forcedActiveWithUnknown);
        Assert.False(avail.CanUpdateSignatures);
        Assert.False(avail.CanRunQuickScan);
        Assert.False(avail.ElevatedFallbackAvailable);

        // End-to-end through WindowsDefenderMonitor + SecurityUpdateService: refuses Defender mutations!
        var monitor = new WindowsDefenderMonitor(dataSource: new StubDefenderWmiSource
        {
            DefenderOutcome = new DefenderWmiQueryOutcome(true, false, new DefenderWmiComputerStatusSnapshot(
                true, true, true, true, true, "Normal", "1.425.0.0", DateTimeOffset.UtcNow, null, null)),
            SecurityCenterOutcome = new SecurityCenterQueryOutcome(true, [defenderActive, thirdPartyNullState])
        });
        var elevated = new InertElevatedClient();
        using var secService = new SecurityUpdateService(monitor, elevated, commandRunner: new StubDiscoveryOnlyWinGetRunner());
        DefenderStatus live = secService.RefreshDefenderStatus();
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, live.ProtectionState);
        Assert.False(secService.StartDefenderAction(SecurityActionIds.DefenderQuickScan, confirmed: true).Started);
        Assert.False(secService.StartDefenderAction(SecurityActionIds.DefenderUpdateSignatures, confirmed: true).Started);
        Assert.Equal(0, elevated.StartCalls);

        // Provider exception -> Unavailable and all Defender mutations blocked!
        var throwingMonitor = new WindowsDefenderMonitor(dataSource: new StubDefenderWmiSource { ThrowAll = true });
        DefenderStatus exStatus = throwingMonitor.GetDefenderStatus();
        Assert.Equal(DefenderProtectionState.Unavailable, exStatus.ProtectionState);
        DefenderActionAvailability exAvail = SecurityUpdateValidator.EvaluateDefenderAvailability(exStatus);
        Assert.False(exAvail.CanRunQuickScan);
        Assert.False(exAvail.CanUpdateSignatures);
        Assert.False(exAvail.ElevatedFallbackAvailable);
    }

    // =========================================================================
    // R-011C-04 — Temporary-File Deletion Eligibility & Withholding
    // =========================================================================

    [Fact]
    public void R011C04_R2_ProductionTempCleanup_GeneratesUsefulCandidates_NeverAutoSelectsPlainTextTemp_AndPreservesProtectedFormats()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-r011c04-{Guid.NewGuid():N}");
        string fakeProfile = Path.Combine(sandbox, "UserProfile");
        string fakeLocalAppData = Path.Combine(fakeProfile, "AppData", "Local");
        string verifiedTempRoot = Path.Combine(fakeLocalAppData, "Temp");
        string cacheSubdir = Path.Combine(verifiedTempRoot, "WinGet");
        Directory.CreateDirectory(cacheSubdir);

        DateTime oldUtc = DateTime.UtcNow.AddHours(-4);

        try
        {
            // Contextual candidates discovered for explicit user review (NEVER auto-selected!)
            string plainTextDraftTmp = CreateOldFile(verifiedTempRoot, "draft.tmp", "Confidential personal manuscript draft.", oldUtc, FileAttributes.Temporary);
            string machineLog = CreateOldFile(verifiedTempRoot, "MSI1a2b3c.log", "=== Verbose MSI log ===\n", oldUtc);
            string cacheEntry = CreateOldFile(cacheSubdir, "catalog.cache", "winget-cache-payload", oldUtc);
            string emptyStub = CreateOldBytes(verifiedTempRoot, "placeholder.tmp", Array.Empty<byte>(), oldUtc);

            // Files that MUST remain strictly excluded from preview candidates
            string personalDocx = CreateOldFile(verifiedTempRoot, "contract.docx", "doc", oldUtc);
            string personalPdf = CreateOldBytes(verifiedTempRoot, "invoice.pdf", Encoding.ASCII.GetBytes("%PDF-1.7\n"), oldUtc);
            string disguisedPdfTmp = CreateOldBytes(verifiedTempRoot, "hidden.tmp", Encoding.ASCII.GetBytes("%PDF-1.7\nsecret"), oldUtc, FileAttributes.Temporary);
            string unknownBinary = CreateOldBytes(verifiedTempRoot, "app-state.rec", [0x91, 0x02, 0xFA, 0x77, 0x10, 0x20], oldUtc);
            string appRecovery = CreateOldFile(verifiedTempRoot, "doc.asd", "Word recovery payload", oldUtc);
            string unmarkedTmp = CreateOldFile(verifiedTempRoot, "unmarked-draft.tmp", "Plain text without Temporary attr", oldUtc);

            // Production SafeTempCleanupEngine (no test eligibility override!)
            var prodEngine = new SafeTempCleanupEngine(
                explicitTestRoots: null,
                minFileAge: TimeSpan.FromMinutes(15),
                clock: null,
                localAppDataOverride: () => fakeLocalAppData,
                userProfileOverride: () => fakeProfile,
                envTempOverride: () => null);

            var (preview, approved, _) = prodEngine.BuildPreview();
            Assert.False(preview.DirectDeletionWithheld);
            Assert.Equal(4, preview.EligibleFileCount);
            Assert.Equal(4, approved.Count);
            Assert.Equal(4, preview.SampleCandidates.Count);

            // CRITICAL (011C-R2): NO candidate — especially plain-text files with temporary extensions — is silently auto-selected!
            Assert.All(approved, c => Assert.False(c.DefaultSelected));
            Assert.Contains(approved, c => c.RelativeName.Equals("draft.tmp", StringComparison.OrdinalIgnoreCase) && !c.DefaultSelected);
            Assert.Contains(approved, c => c.RelativeName.Equals("MSI1a2b3c.log", StringComparison.OrdinalIgnoreCase) && !c.DefaultSelected);
            Assert.Contains(approved, c => c.RelativeName.Equals(@"WinGet\catalog.cache", StringComparison.OrdinalIgnoreCase) && !c.DefaultSelected);
            Assert.Contains(approved, c => c.RelativeName.Equals("placeholder.tmp", StringComparison.OrdinalIgnoreCase) && !c.DefaultSelected);

            // Protected personal, recovery, disguised, unknown, and unmarked files MUST NOT appear in approved candidates!
            Assert.DoesNotContain(approved, c => c.RelativeName.Equals("contract.docx", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(approved, c => c.RelativeName.Equals("invoice.pdf", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(approved, c => c.RelativeName.Equals("hidden.tmp", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(approved, c => c.RelativeName.Equals("app-state.rec", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(approved, c => c.RelativeName.Equals("doc.asd", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(approved, c => c.RelativeName.Equals("unmarked-draft.tmp", StringComparison.OrdinalIgnoreCase));

            foreach (string path in new[] { plainTextDraftTmp, machineLog, cacheEntry, emptyStub, personalDocx, personalPdf, disguisedPdfTmp, unknownBinary, appRecovery, unmarkedTmp })
            {
                Assert.True(File.Exists(path), $"Preview must never modify or delete files: {path}");
            }
        }
        finally
        {
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void R011C04_EligibilityChangeBetweenPreviewAndExecution_RevalidatedOnExclusiveHandle_WithHardLinkAndJunctionProtections()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-r011c04-reval-{Guid.NewGuid():N}");
        string tempRoot = Path.Combine(sandbox, "TempRoot");
        string outsideDir = Path.Combine(sandbox, "Outside");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(outsideDir);

        DateTime oldUtc = DateTime.UtcNow.AddHours(-3);
        string junctionPath = Path.Combine(tempRoot, "junction-escape");

        try
        {
            string becomesIneligible = CreateOldFile(tempRoot, "state-flip.tmp", "SAFE_TOKEN", oldUtc, FileAttributes.Temporary);
            string staysEligible = CreateOldFile(tempRoot, "stays-safe.tmp", "SAFE_TOKEN", oldUtc, FileAttributes.Temporary);
            string outsideTarget = CreateOldFile(outsideDir, "secret.tmp", "SAFE_TOKEN", oldUtc, FileAttributes.Temporary);
            string hardLink = Path.Combine(tempRoot, "hardlink.tmp");
            Assert.True(CreateHardLinkW(hardLink, outsideTarget, IntPtr.Zero));
            CreateDirectoryJunction(junctionPath, outsideDir);

            // Production SafeTempCleanupEngine (ZERO test eligibility override!)
            var engine = new SafeTempCleanupEngine(explicitTestRoots: [tempRoot], minFileAge: TimeSpan.FromMinutes(15));

            var (preview, approved, roots) = engine.BuildPreview();
            Assert.Equal(2, preview.EligibleFileCount); // hardlink and junction excluded!

            // Change eligibility between preview and execution by clearing FileAttributes.Temporary
            // while keeping VolumeSerial, FileIndex, Size, and LastWriteTimeUtc IDENTICAL!
            File.SetAttributes(becomesIneligible, FileAttributes.Normal);
            File.SetLastWriteTimeUtc(becomesIneligible, oldUtc);

            TempCleanupDeletionOutcome outcome = engine.DeleteApprovedCandidates(approved, roots);
            Assert.Equal(1, outcome.DeletedFileCount);
            Assert.Equal(1, outcome.SkippedCount);
            Assert.Equal(0, outcome.FailedCount);

            Assert.True(File.Exists(becomesIneligible), "File whose eligibility changed before execution MUST be skipped on exclusive-handle revalidation!");
            Assert.False(File.Exists(staysEligible));
            Assert.True(File.Exists(hardLink));
            Assert.True(File.Exists(outsideTarget));
        }
        finally
        {
            try { if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive: false); } catch { }
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(150)]
    [InlineData(500)]
    public async Task CleanupBridge_AdmitsFullReviewedSelection(int count)
    {
        string root = Directory.CreateTempSubdirectory("vergil-selection-").FullName;
        try
        {
            for (int i = 0; i < count; ++i)
                CreateOldFile(root, $"{i}.tmp", "", DateTime.UtcNow.AddDays(-2), FileAttributes.Temporary);
            using var service = new MaintenanceService(new InertElevatedClient(),
                tempCleanupEngine: new SafeTempCleanupEngine([root]));
            var host = new WebViewHostSecurity(new FoundationMetadataProvider(), maintenanceService: service);
            var preview = service.GeneratePreview(MaintenanceOperationIds.TempFilesCleanup).TempPreview!;
            string[] ids = preview.SampleCandidates.Select(c => c.CandidateId).ToArray();
            Assert.Equal(count, ids.Length);
            bool Submit(string[] selected, string action = "maintenance:execute", string padding = "")
            {
                string json = JsonSerializer.Serialize(new { action, operationId = "cleanup:tempFiles", confirmed = true,
                    previewId = preview.PreviewId, selectedCandidateIds = selected, padding });
                using var response = JsonDocument.Parse(host.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, json));
                return response.RootElement.GetProperty("ok").GetBoolean();
            }

            Assert.False(Submit(ids, "app:getMetadata"));
            Assert.False(Submit(ids, padding: new string('x', 20000)));
            Assert.False(Submit(Enumerable.Repeat(ids[0], 501).ToArray()));
            Assert.False(Submit([ids[0], ids[0]]));
            Assert.True(Submit(ids));
            await WaitForMaintenanceIdleAsync(service);
            Assert.Equal(count, service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.TempFilesCleanup].DeletedFileCount);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task R011C04_R2_ExplicitCandidateSelection_DeletesOnlySelected_LeavesUnselectedAndNewFiles_RejectsArbitraryPathsAndFakeIds()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-r011c04-bridge-{Guid.NewGuid():N}");
        string fakeProfile = Path.Combine(sandbox, "UserProfile");
        string fakeLocalAppData = Path.Combine(fakeProfile, "AppData", "Local");
        string verifiedTempRoot = Path.Combine(fakeLocalAppData, "Temp");
        Directory.CreateDirectory(verifiedTempRoot);
        DateTime oldUtc = DateTime.UtcNow.AddHours(-3);

        try
        {
            string selectedFile = CreateOldFile(verifiedTempRoot, "delete-me.tmp", new string('S', 512), oldUtc, FileAttributes.Temporary);
            string unselectedFile = CreateOldFile(verifiedTempRoot, "keep-me-draft.tmp", "Important draft user chose NOT to select.", oldUtc, FileAttributes.Temporary);
            string replacedSelectedFile = CreateOldFile(verifiedTempRoot, "replaced.tmp", "original-payload", oldUtc, FileAttributes.Temporary);

            var prodTempEngine = new SafeTempCleanupEngine(
                explicitTestRoots: null,
                minFileAge: TimeSpan.FromMinutes(15),
                clock: null,
                localAppDataOverride: () => fakeLocalAppData,
                userProfileOverride: () => fakeProfile,
                envTempOverride: () => null);

            using var maintService = new MaintenanceService(
                new InertElevatedClient(),
                tempCleanupEngine: prodTempEngine);

            MaintenancePreviewResponse preview = maintService.GeneratePreview(MaintenanceOperationIds.TempFilesCleanup);
            Assert.True(preview.Ok);
            Assert.NotNull(preview.TempPreview);
            Assert.False(preview.TempPreview!.DirectDeletionWithheld);
            Assert.Equal(3, preview.TempPreview.EligibleFileCount);

            TempFileCandidate candDelete = Assert.Single(preview.TempPreview.SampleCandidates, c => c.RelativeName.Equals("delete-me.tmp", StringComparison.OrdinalIgnoreCase));
            TempFileCandidate candReplaced = Assert.Single(preview.TempPreview.SampleCandidates, c => c.RelativeName.Equals("replaced.tmp", StringComparison.OrdinalIgnoreCase));

            string? launchedExe = null;
            IReadOnlyList<string>? launchedArgs = null;
            var nativeLauncher = new WindowsNativeToolLauncher(
                launchProcessOverride: (exe, args) => { launchedExe = exe; launchedArgs = args; return true; });

            var host = new WebViewHostSecurity(
                new FoundationMetadataProvider(),
                maintenanceService: maintService,
                nativeToolLauncher: nativeLauncher);

            // 1. Missing / empty selectedCandidateIds MUST be rejected!
            using (var emptyDoc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                $"{{\"action\":\"maintenance:execute\",\"operationId\":\"cleanup:tempFiles\",\"confirmed\":true,\"previewId\":\"{preview.TempPreview.PreviewId}\",\"selectedCandidateIds\":[]}}")))
            {
                Assert.False(emptyDoc.RootElement.GetProperty("ok").GetBoolean());
            }

            // 2. Arbitrary file paths supplied by frontend MUST be rejected!
            string escapedPath = selectedFile.Replace("\\", "\\\\");
            using (var pathDoc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                $"{{\"action\":\"maintenance:execute\",\"operationId\":\"cleanup:tempFiles\",\"confirmed\":true,\"previewId\":\"{preview.TempPreview.PreviewId}\",\"selectedCandidateIds\":[\"{escapedPath}\"]}}")))
            {
                Assert.False(pathDoc.RootElement.GetProperty("ok").GetBoolean());
            }

            // 3. Fabricated candidate ID (valid hex format, not in preview!) MUST be rejected!
            using (var fakeIdDoc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                $"{{\"action\":\"maintenance:execute\",\"operationId\":\"cleanup:tempFiles\",\"confirmed\":true,\"previewId\":\"{preview.TempPreview.PreviewId}\",\"selectedCandidateIds\":[\"DEADBEEF-0000000000000001\"]}}")))
            {
                Assert.False(fakeIdDoc.RootElement.GetProperty("ok").GetBoolean());
            }

            // Mutate replacedSelectedFile and create a brand-new eligible file AFTER preview!
            File.Delete(replacedSelectedFile);
            File.WriteAllText(replacedSelectedFile, "REPLACED-BY-USER-AFTER-PREVIEW");
            File.SetAttributes(replacedSelectedFile, FileAttributes.Temporary);
            File.SetLastWriteTimeUtc(replacedSelectedFile, oldUtc);
            string newFileAfterPreview = CreateOldFile(verifiedTempRoot, "arrived-after-preview.tmp", "brand-new", oldUtc, FileAttributes.Temporary);

            // 4. Execute with ONLY candDelete + candReplaced selected (leaving unselectedFile unselected!)
            using (var execDoc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                $"{{\"action\":\"maintenance:execute\",\"operationId\":\"cleanup:tempFiles\",\"confirmed\":true,\"previewId\":\"{preview.TempPreview.PreviewId}\",\"selectedCandidateIds\":[\"{candDelete.CandidateId}\",\"{candReplaced.CandidateId}\"]}}")))
            {
                Assert.True(execDoc.RootElement.GetProperty("ok").GetBoolean());
            }

            await WaitForMaintenanceIdleAsync(maintService);

            // Verified: ONLY candDelete was deleted (512 bytes); candReplaced was skipped; unselectedFile & newFileAfterPreview untouched!
            Assert.False(File.Exists(selectedFile));
            Assert.True(File.Exists(unselectedFile), "Unselected candidate MUST remain untouched!");
            Assert.True(File.Exists(replacedSelectedFile), "Replaced candidate MUST be skipped!");
            Assert.True(File.Exists(newFileAfterPreview), "Newly created file after preview MUST remain untouched!");

            MaintenanceExecutionResult res = maintService.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.TempFilesCleanup];
            Assert.Equal(MaintenanceOperationStatus.PartiallyCompleted, res.Status);
            Assert.Equal(1, res.DeletedFileCount);
            Assert.Equal(512, res.DeletedBytes);
            Assert.Equal(1, res.SkippedCount);
            Assert.Equal(0, res.FailedCount);

            // 5. Optional complementary Windows Storage Settings tool remains available!
            using (var openDoc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"storageSettings\"}")))
            {
                Assert.True(openDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(openDoc.RootElement.GetProperty("payload").GetProperty("opened").GetBoolean());
            }
            Assert.EndsWith(@"\explorer.exe", launchedExe!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(["ms-settings:storagesense"], launchedArgs);
        }
        finally
        {
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Helpers & Test Doubles
    // =========================================================================

    private static string CreateTempDbPath(string fileName)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vergil-011cr1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, fileName);
    }

    private static void CleanupDbPath(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            string? dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static void CleanupInertPid(int? pid)
    {
        if (!pid.HasValue) return;
        try
        {
            using var p = Process.GetProcessById(pid.Value);
            if (!p.HasExited) p.Kill();
        }
        catch { }
    }

    private static string CreateOldFile(string dir, string name, string content, DateTime utcTime, FileAttributes attrs = FileAttributes.Normal)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        if (attrs != FileAttributes.Normal) File.SetAttributes(path, attrs);
        File.SetLastWriteTimeUtc(path, utcTime);
        return path;
    }

    private static string CreateOldBytes(string dir, string name, byte[] bytes, DateTime utcTime, FileAttributes attrs = FileAttributes.Normal)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        if (attrs != FileAttributes.Normal) File.SetAttributes(path, attrs);
        File.SetLastWriteTimeUtc(path, utcTime);
        return path;
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetDir)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        proc.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
    }

    private static async Task WaitForSecurityIdleAsync(ISecurityUpdateService service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!service.GetStateSnapshot().Progress.IsRunning) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("Timed out waiting for SecurityUpdateService.");
    }

    private static async Task WaitForMaintenanceIdleAsync(IMaintenanceService service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!service.GetStateSnapshot().Progress.IsRunning) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("Timed out waiting for MaintenanceService.");
    }

    private sealed class FixedTrustedIdentityResolver(string exePath) : IWinGetIdentityResolver
    {
        public WinGetTrustedIdentityResult ResolveAndVerify() => new(
            true, exePath, "Fixture.AppInstaller_1.0.0.0_x64__8wekyb3d8bbwe",
            WinGetIdentityResolver.ExpectedPackageFamilyName, "v1.0.0.0",
            WinGetSignatureValidationStatus.ValidOfflineOnly, false, "Fixture");
    }

    private sealed class ProductionRunnerBridge(
        WindowsSecurityCommandRunner realRunner,
        string inertExe,
        string[] inertArgs) : ISecurityCommandRunner
    {
        private int _upgradeCalls;
        public int UpgradeCalls => Volatile.Read(ref _upgradeCalls);

        public string? ResolveWinGetExecutable() => inertExe;
        public string? TryReadInstalledWinGetPackageVersion() => "v1.29.380.0";

        public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout) =>
            RunProcessWithTracking(executablePath, arguments, timeout, null);

        public CommandExecutionOutput RunProcessWithTracking(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            Action<int, long, DateTimeOffset>? onProcessStarted = null)
        {
            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--disable-interactivity")
            {
                const string table =
                    "Name            Id            Version  Available  Source\n" +
                    "--------------------------------------------------------\n" +
                    "Contoso App A   Contoso.AppA  1.0.0    2.0.0      winget\n" +
                    "Contoso App B   Contoso.AppB  2.0.0    3.0.0      winget\n" +
                    "2 upgrades available.\n";
                return new CommandExecutionOutput(true, 0, table, string.Empty);
            }

            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--id")
            {
                Interlocked.Increment(ref _upgradeCalls);
                return realRunner.RunProcessWithTracking(inertExe, inertArgs, timeout, onProcessStarted);
            }

            return new CommandExecutionOutput(true, 0, "v1.29.380.0", string.Empty);
        }
    }

    private sealed class StubDiscoveryOnlyWinGetRunner : ISecurityCommandRunner
    {
        private int _upgradeCalls;
        public int UpgradeCalls => Volatile.Read(ref _upgradeCalls);
        public IReadOnlyList<string>? LastUpgradeArgs { get; private set; }

        public string? ResolveWinGetExecutable() => @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe\winget.exe";
        public string? TryReadInstalledWinGetPackageVersion() => "v1.29.380.0";

        public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--disable-interactivity")
            {
                const string table =
                    "Name            Id            Version  Available  Source\n" +
                    "--------------------------------------------------------\n" +
                    "Contoso App A   Contoso.AppA  1.0.0    2.0.0      winget\n" +
                    "1 upgrades available.\n";
                return new CommandExecutionOutput(true, 0, table, string.Empty);
            }

            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--id")
            {
                Interlocked.Increment(ref _upgradeCalls);
                LastUpgradeArgs = arguments.ToArray();
                return new CommandExecutionOutput(true, 0, "Successfully installed", string.Empty);
            }

            return new CommandExecutionOutput(true, 0, "v1.29.380.0", string.Empty);
        }
    }

    private sealed class StubVersionProvider(string version) : IWinGetPackageVersionProvider
    {
        public InstalledPackageVersionObservation QueryInstalledVersion(string winGetExecutablePath, string packageId, string source) =>
            new(true, true, version);
    }

    private sealed class ActiveDefenderStub : IDefenderStatusProvider
    {
        public DefenderStatus GetDefenderStatus() => new(
            DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal",
            true, true, true, true, true, "1.425.0.0", DateTimeOffset.UtcNow, null, null,
            [DefenderStatus.CreateRegisteredProductFromSecurityCenter("Windows Defender", DefenderStatus.MicrosoftDefenderSecurityCenterGuid, "windowsdefender://", null, 397568u)],
            "Stub", false);
    }

    private sealed class StubDefenderWmiSource : IDefenderWmiDataSource
    {
        public bool ThrowAll { get; set; }
        public DefenderWmiQueryOutcome DefenderOutcome { get; set; } = new(false, false, null, "Unavailable");
        public SecurityCenterQueryOutcome SecurityCenterOutcome { get; set; } = new(true, Array.Empty<RegisteredAntivirusProduct>());

        public SecurityCenterQueryOutcome QuerySecurityCenterProducts()
        {
            if (ThrowAll) throw new InvalidOperationException("Simulated SecurityCenter2 failure.");
            return SecurityCenterOutcome;
        }

        public DefenderWmiQueryOutcome QueryDefenderComputerStatus()
        {
            if (ThrowAll) throw new InvalidOperationException("Simulated Defender WMI failure.");
            return DefenderOutcome;
        }
    }

    private sealed class InertElevatedClient : IElevatedDiagnosticsClient
    {
        public int StartCalls { get; private set; }
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Inert"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        { StartCalls++; payload = null; error = "Inert"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        { payload = null; error = "Inert"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        { payload = null; error = "Inert"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation)
        { StartCalls++; return new(PrivilegedOperationStartOutcome.NotStarted, operation, "inert", DateTimeOffset.UtcNow, Error: "Inert"); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
