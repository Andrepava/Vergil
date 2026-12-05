using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Messaging;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Settings;
using Vergil.Desktop.Services;
using Vergil.Elevated;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Diagnostics;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Settings;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Targeted runtime regression tests for TASK 011B-R1:
/// - R-011B-01: Production reconciliation evidence recovery (V-15)
/// - R-011B-02: Terminal servicing states &amp; durable transitions (V-15)
/// - R-011B-03: Persistence queue guarantees, clear lifecycle, &amp; shutdown observability (V-12)
/// - R-011B-04: Background execution &amp; service lifetime teardown safety (V-24)
/// - R-011B-05: Startup registration consistency &amp; verified final state (V-29)
///
/// Uses isolated temporary SQLite databases, isolated directory/registry fixtures, inert child
/// processes, and real production dispatch/validation/composition components. Never invokes
/// real SFC/DISM/CHKDSK, real Defender actions, or real HKCU Run registry modifications.
/// </summary>
public sealed class ReliabilityCorrections011BR1Tests : IDisposable
{
    private const string TrustedOrigin = "https://app.vergil.local/index.html";
    private readonly string _tempDir;

    public ReliabilityCorrections011BR1Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vergil-011br1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private string CreateDbPath(string fileName) => Path.Combine(_tempDir, fileName);

    // =========================================================================
    // R-011B-01 — Production Reconciliation Evidence Recovery
    // =========================================================================

    [Fact]
    public void R011B01_ProductionComposition_SuppliesAuthenticatedEvidenceProvider_AndDoesNotTriggerUacOnStartup()
    {
        string dbPath = CreateDbPath("r011b01-prod-comp.db");
        string evidenceDir = Path.Combine(_tempDir, "servicing-prod");
        Directory.CreateDirectory(evidenceDir);

        string jobId = "11223344556677889900aabbccddeeff";
        string reqId = "req-prod-comp-1";

        using var runner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: evidenceDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: new TestPermissiveServicingDirectoryProtector(evidenceDir),
            applyRestrictiveCaptureFileAcl: false);

        WriteEvidenceJson(evidenceDir, new ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord(
            JobId: jobId,
            RequestId: reqId,
            Operation: PrivilegedOperations.MaintSfcScanNow,
            State: "Completed",
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            ProcessId: 4242,
            ProcessCreationTime100ns: 133800000000000000L,
            ProcessCreationTimeUtc: DateTimeOffset.UtcNow.AddSeconds(-5),
            CaptureFileName: $"servicing-{jobId}.log",
            CaptureFileVolumeSerial: 1,
            CaptureFileIndex: 2,
            ExitCode: 0,
            StdOutExcerpt: "Windows Resource Protection did not find any integrity violations.",
            Error: null));

        var ipcClient = new InProcessAuthenticatedReadOnlyEvidenceClient(runner, initiallyConnected: false, allowElevation: true);

        using var store = new SqlitePersistenceStore(dbPath);
        DurableServicingOperationRecord unresolved = MakeServicingRecord(
            "inst-prod-1", reqId, ServicingReconciliationState.RunningDetached, isResolved: false,
            dispatchedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-1), jobId: jobId, pid: 4242, creationTime100ns: 133800000000000000L);
        Assert.True(store.SaveServicingOperationDurable(unresolved).Succeeded);

        var coordinator = new ServicingOperationCoordinator(store);

        // Actual production composition used by MainWindow.xaml.cs!
        using MaintenanceService maintenance = DesktopHostComposition.CreateProductionMaintenanceService(
            elevatedClient: ipcClient,
            diagnosticsService: null,
            persistenceStore: store,
            notificationService: null,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            servicingCoordinator: coordinator,
            processInspector: new FixedProcessInspector(ServicingProcessInspectionStatus.ProcessNotFound));

        // 1. Production composition MUST wire ElevatedServicingEvidenceProvider.
        Assert.IsType<ElevatedServicingEvidenceProvider>(maintenance.EvidenceProvider);

        // 2. Startup MUST NEVER trigger UAC silently; record remains PendingReconciliation until user triggers recovery.
        Assert.Equal(0, ipcClient.EnsureElevatedCalls);
        Assert.Equal(0, ipcClient.MutatingStartCalls);
        Assert.Single(maintenance.GetUnresolvedDetachedOperations());

        // 3. Explicit user-initiated recovery triggers read-only authenticated query & resolves the operation!
        MaintenanceReconcileResponse reconcile = maintenance.ReconcileServicingOperations(allowInteractiveElevation: true);
        Assert.True(reconcile.Attempted);
        Assert.Equal(1, ipcClient.EnsureElevatedCalls);
        Assert.Equal(0, ipcClient.MutatingStartCalls);
        Assert.Equal(0, reconcile.RemainingUnresolvedCount);
        Assert.Equal(1, reconcile.ResolvedCount);
        Assert.Empty(maintenance.GetUnresolvedDetachedOperations());
        Assert.Empty(store.QueryUnresolvedServicingOperations());
    }

    [Fact]
    public void R011B01_AuthenticatedReadOnlyProtocol_RecoversWithMissingJobIdViaRequestId_AndWritesAcceptedPendingLaunchEvidence()
    {
        string dbPath = CreateDbPath("r011b01-missing-jobid.db");
        string evidenceDir = Path.Combine(_tempDir, "servicing-missing-jobid");
        Directory.CreateDirectory(evidenceDir);

        string jobId = "aabbccddeeff00112233445566778899";
        string reqId = "req-lost-jobid-42";

        using var runner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: evidenceDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: new TestPermissiveServicingDirectoryProtector(evidenceDir),
            detachedStarter: (_, _, _, _, _) => throw PreExecutionRejectionMarker.Create("Test pre-launch halt"),
            applyRestrictiveCaptureFileAcl: false);

        // Verify worker writes AcceptedPendingLaunch evidence immediately during StartJob (before background launch finishes).
        using var launchGate = new ManualResetEventSlim(false);
        using var enteredLaunch = new ManualResetEventSlim(false);
        string acceptedDir = Path.Combine(_tempDir, "servicing-accepted");
        Directory.CreateDirectory(acceptedDir);
        using var lifecycleRunner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: acceptedDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: new TestPermissiveServicingDirectoryProtector(acceptedDir),
            detachedStarter: (_, _, _, _, _) =>
            {
                enteredLaunch.Set();
                launchGate.Wait(TimeSpan.FromSeconds(5));
                throw PreExecutionRejectionMarker.Create("Controlled pre-launch abort");
            },
            applyRestrictiveCaptureFileAcl: false);

        ElevatedDiagnosticJobStartPayload startedJob = lifecycleRunner.StartJob(
            PrivilegedOperations.MaintSfcScanNow, volumeLetter: null, requestId: "req-accepted-lifecycle");
        string acceptedEvidenceFile = Path.Combine(acceptedDir, $"servicing-evidence-{startedJob.JobId}.json");
        Assert.True(File.Exists(acceptedEvidenceFile), "AcceptedPendingLaunch evidence must be written before process launch.");
        Assert.True(enteredLaunch.Wait(TimeSpan.FromSeconds(5)));
        ElevatedServicingEvidencePayload acceptedPayload = lifecycleRunner.QueryServicingEvidence(
            PrivilegedOperations.MaintSfcScanNow, "req-accepted-lifecycle", startedJob.JobId);
        Assert.True(acceptedPayload.Found);
        Assert.Equal("AcceptedPendingLaunch", acceptedPayload.State);
        launchGate.Set();

        // Now test recovery when durable SQLite record has JobId = null (crashed before JobId acknowledged),
        // correlating uniquely by (PrivilegedOperation, RequestId) through real HMAC-authenticated IPC!
        WriteEvidenceJson(evidenceDir, new ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord(
            JobId: jobId,
            RequestId: reqId,
            Operation: PrivilegedOperations.MaintDismRestoreHealth,
            State: "Completed",
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            ProcessId: 9001,
            ProcessCreationTime100ns: 133800000000000001L,
            ProcessCreationTimeUtc: DateTimeOffset.UtcNow.AddSeconds(-10),
            CaptureFileName: $"servicing-{jobId}.log",
            CaptureFileVolumeSerial: 7,
            CaptureFileIndex: 9,
            ExitCode: 0,
            StdOutExcerpt: "The restore operation completed successfully.\nThe operation completed successfully.",
            Error: null));

        var ipcClient = new InProcessAuthenticatedReadOnlyEvidenceClient(runner, initiallyConnected: true, allowElevation: true);

        using var store = new SqlitePersistenceStore(dbPath);
        // JobId is NULL (unknown) on the durable record!
        DurableServicingOperationRecord unknownJobIdRec = new(
            OperationInstanceId: "inst-no-jobid",
            RequestId: reqId,
            OperationId: MaintenanceOperationIds.DismRestoreHealth,
            PrivilegedOperation: PrivilegedOperations.MaintDismRestoreHealth,
            DisplayName: "Windows Image Repair (DISM /RestoreHealth)",
            CreatedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            DispatchedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            UpdatedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            JobId: null,
            ProcessId: null,
            ProcessCreationTime100ns: null,
            ProcessCreationTimeUtc: null,
            ExpectedExecutableName: "dism.exe",
            CaptureFileReference: null,
            CaptureFileVolumeSerial: null,
            CaptureFileIndex: null,
            ReconciliationState: ServicingReconciliationState.DispatchedUncertain,
            IsResolved: false,
            TerminalStatus: null,
            ExitCode: null,
            TerminalEvidence: null,
            Reason: "Crash before JobId acknowledgement.");
        Assert.True(store.SaveServicingOperationDurable(unknownJobIdRec).Succeeded);

        using MaintenanceService maintenance = DesktopHostComposition.CreateProductionMaintenanceService(
            elevatedClient: ipcClient,
            diagnosticsService: null,
            persistenceStore: store,
            notificationService: null,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            servicingCoordinator: new ServicingOperationCoordinator(store));

        // Because helper was already connected, reconciliation resolved it safely using RequestId correlation!
        Assert.Empty(maintenance.GetUnresolvedDetachedOperations());
        Assert.Empty(store.QueryUnresolvedServicingOperations());
        DurableServicingOperationRecord resolved = Assert.Single(store.QueryRecentServicingOperations(10));
        Assert.True(resolved.IsResolved);
        Assert.Equal(jobId, resolved.JobId);
        Assert.Equal(9001, resolved.ProcessId);
        Assert.Equal(ServicingReconciliationState.Completed, resolved.ReconciliationState);
        Assert.Equal(0, ipcClient.MutatingStartCalls);
    }

    [Fact]
    public void R011B01_CorrelationSecurityAndEvidenceValidation_RejectsInvalidMalformedAmbiguousOversizedAndUntrustedInputs()
    {
        string evidenceDir = Path.Combine(_tempDir, "servicing-sec-checks");
        Directory.CreateDirectory(evidenceDir);

        string secret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        int callerPid = Environment.ProcessId;

        using var runner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: evidenceDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: new TestPermissiveServicingDirectoryProtector(evidenceDir),
            applyRestrictiveCaptureFileAcl: false);

        var dispatcher = new PrivilegedRequestDispatcher(
            secret,
            callerPid,
            new RunnerBackedHandlers(runner),
            ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics);

        // 1. Malformed / traversal / arbitrary path identifiers MUST be rejected at IPC validation boundary!
        string[] badRequests =
        [
            SerializeSigned(secret, PrivilegedOperations.DiagQueryServicingEvidence, "q-1", targetOp: PrivilegedOperations.MaintSfcScanNow, targetReqId: @"..\secret.txt"),
            SerializeSigned(secret, PrivilegedOperations.DiagQueryServicingEvidence, "q-2", targetOp: PrivilegedOperations.MaintSfcScanNow, targetReqId: "valid-req", jobId: @"..\..\Windows\win.ini"),
            SerializeSigned(secret, PrivilegedOperations.DiagQueryServicingEvidence, "q-3", targetOp: PrivilegedOperations.DiagSfcVerifyOnly, targetReqId: "valid-req"),
            SerializeSigned(secret, PrivilegedOperations.DiagQueryServicingEvidence, "q-4", targetOp: PrivilegedOperations.MaintSfcScanNow, targetReqId: ""),
            SerializeSigned(secret, PrivilegedOperations.DiagQueryServicingEvidence, "q-5", targetOp: "", targetReqId: "valid-req")
        ];

        foreach (string raw in badRequests)
        {
            PrivilegedResponse resp = JsonSerializer.Deserialize<PrivilegedResponse>(
                dispatcher.HandleRawMessage(raw, callerPid), PrivilegedJson.DeserializerOptions)!;
            Assert.False(resp.Ok);
        }

        // 2. Read-only reconciliation scope MUST reject any mutating servicing operation!
        string mutatingOnReadOnly = SerializeSigned(secret, PrivilegedOperations.MaintSfcScanNow, "q-mut-1");
        PrivilegedResponse mutResp = JsonSerializer.Deserialize<PrivilegedResponse>(
            dispatcher.HandleRawMessage(mutatingOnReadOnly, callerPid), PrivilegedJson.DeserializerOptions)!;
        Assert.False(mutResp.Ok);
        Assert.Contains("scope", mutResp.Error, StringComparison.OrdinalIgnoreCase);

        // 3. Ambiguous correlation: two distinct evidence files sharing the same RequestId MUST be rejected!
        string dupReq = "req-ambiguous-99";
        WriteEvidenceJson(evidenceDir, new ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord(
            "11111111111111111111111111111111", dupReq, PrivilegedOperations.MaintSfcScanNow, "Completed",
            DateTimeOffset.UtcNow, 100, 1000, DateTimeOffset.UtcNow, null, null, null, 0,
            "Windows Resource Protection did not find any integrity violations.", null));
        WriteEvidenceJson(evidenceDir, new ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord(
            "22222222222222222222222222222222", dupReq, PrivilegedOperations.MaintSfcScanNow, "Completed",
            DateTimeOffset.UtcNow, 200, 2000, DateTimeOffset.UtcNow, null, null, null, 0,
            "Windows Resource Protection did not find any integrity violations.", null));

        ElevatedServicingEvidencePayload ambig = runner.QueryServicingEvidence(PrivilegedOperations.MaintSfcScanNow, dupReq, jobId: null);
        Assert.False(ambig.Found);
        Assert.True(ambig.Ambiguous);

        // 4. Invalid JSON & oversized (>64 KiB) evidence files MUST be rejected!
        string badJsonJob = "33333333333333333333333333333333";
        File.WriteAllText(Path.Combine(evidenceDir, $"servicing-evidence-{badJsonJob}.json"), "{not-valid-json");
        Assert.False(runner.QueryServicingEvidence(PrivilegedOperations.MaintSfcScanNow, "req-bad-json", badJsonJob).Found);

        string hugeJob = "44444444444444444444444444444444";
        File.WriteAllText(Path.Combine(evidenceDir, $"servicing-evidence-{hugeJob}.json"), new string('A', 70 * 1024));
        ElevatedServicingEvidencePayload hugeRes = runner.QueryServicingEvidence(PrivilegedOperations.MaintSfcScanNow, "req-huge", hugeJob);
        Assert.False(hugeRes.Found);
        Assert.Contains("exceeds maximum", hugeRes.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 5. Real Win32 handle-bound ACL check MUST reject user-owned untrusted evidence file when enforceTrustedAcl=true!
        string untrustedJob = "55555555555555555555555555555555";
        string untrustedPath = Path.Combine(evidenceDir, $"servicing-evidence-{untrustedJob}.json");
        WriteEvidenceJson(evidenceDir, new ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord(
            untrustedJob, "req-untrusted", PrivilegedOperations.MaintSfcScanNow, "Completed",
            DateTimeOffset.UtcNow, 300, 3000, DateTimeOffset.UtcNow, null, null, null, 0,
            "Windows Resource Protection did not find any integrity violations.", null));
        VerifiedServicingDirectory verifiedTestDir = new TestPermissiveServicingDirectoryProtector(evidenceDir).EnsureAndValidateProtectedDirectory(evidenceDir);
        VerifiedEvidenceFileReadResult aclCheck = Win32ServicingDirectoryFileSystem.ReadVerifiedEvidenceFile(
            untrustedPath, verifiedTestDir, 64 * 1024, enforceTrustedAcl: true);
        Assert.False(aclCheck.Succeeded);
        Assert.Contains("untrusted", aclCheck.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 6. Conflicting process identity (PID / CreationTime mismatch) MUST be rejected by MaintenanceService!
        string conflictDb = CreateDbPath("r011b01-conflict.db");
        using var conflictStore = new SqlitePersistenceStore(conflictDb);
        string conflictJob = "66666666666666666666666666666666";
        DurableServicingOperationRecord recWithPid = MakeServicingRecord(
            "inst-conflict", "req-conflict", ServicingReconciliationState.RunningDetached, isResolved: false,
            dispatchedAtUtc: DateTimeOffset.UtcNow, jobId: conflictJob, pid: 7777, creationTime100ns: 133800000000009999L);
        Assert.True(conflictStore.SaveServicingOperationDurable(recWithPid).Succeeded);

        WriteEvidenceJson(evidenceDir, new ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord(
            conflictJob, "req-conflict", PrivilegedOperations.MaintSfcScanNow, "Completed",
            DateTimeOffset.UtcNow,
            ProcessId: 8888, // Conflicting PID!
            ProcessCreationTime100ns: 133800000000009999L,
            ProcessCreationTimeUtc: DateTimeOffset.UtcNow,
            CaptureFileName: null, CaptureFileVolumeSerial: null, CaptureFileIndex: null,
            ExitCode: 0,
            StdOutExcerpt: "Windows Resource Protection did not find any integrity violations.",
            Error: null));

        var connectedClient = new InProcessAuthenticatedReadOnlyEvidenceClient(runner, initiallyConnected: true, allowElevation: true);
        using MaintenanceService svc = DesktopHostComposition.CreateProductionMaintenanceService(
            connectedClient, null, conflictStore, null, new AlwaysAllowAuthorizer(),
            new ServicingOperationCoordinator(conflictStore),
            new FixedProcessInspector(ServicingProcessInspectionStatus.ProcessNotFound));
        Assert.Single(svc.GetUnresolvedDetachedOperations());
        Assert.Single(conflictStore.QueryUnresolvedServicingOperations());
    }

    [Fact]
    public void R011B01_DeclinedElevationLeavesUnresolved_AndRepeatableInSessionRecoverySucceedsWithoutRetryOrKill()
    {
        string dbPath = CreateDbPath("r011b01-declined-repeat.db");
        string evidenceDir = Path.Combine(_tempDir, "servicing-repeat");
        Directory.CreateDirectory(evidenceDir);

        string jobId = "77777777777777777777777777777777";
        string reqId = "req-repeat-1";

        using var runner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: evidenceDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: new TestPermissiveServicingDirectoryProtector(evidenceDir),
            applyRestrictiveCaptureFileAcl: false);

        var ipcClient = new InProcessAuthenticatedReadOnlyEvidenceClient(runner, initiallyConnected: false, allowElevation: false);

        using var store = new SqlitePersistenceStore(dbPath);
        DurableServicingOperationRecord rec = MakeServicingRecord(
            "inst-rep", reqId, ServicingReconciliationState.PendingReconciliation, isResolved: false,
            dispatchedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-1), jobId: jobId, pid: 5555, creationTime100ns: 133800000000005555L);
        Assert.True(store.SaveServicingOperationDurable(rec).Succeeded);

        using MaintenanceService svc = DesktopHostComposition.CreateProductionMaintenanceService(
            ipcClient, null, store, null, new AlwaysAllowAuthorizer(),
            new ServicingOperationCoordinator(store),
            new FixedProcessInspector(ServicingProcessInspectionStatus.ProcessNotFound));

        // 1. User declines UAC -> remains safely unresolved.
        MaintenanceReconcileResponse first = svc.ReconcileServicingOperations(allowInteractiveElevation: true);
        Assert.Equal(1, first.RemainingUnresolvedCount);
        Assert.Single(svc.GetUnresolvedDetachedOperations());

        // 2. User approves UAC, but evidence file is still unavailable -> remains unresolved cleanly.
        ipcClient.AllowElevation = true;
        MaintenanceReconcileResponse second = svc.ReconcileServicingOperations(allowInteractiveElevation: true);
        Assert.Equal(1, second.RemainingUnresolvedCount);

        // 3. Protected terminal evidence arrives; repeating reconciliation in the same session resolves cleanly!
        WriteEvidenceJson(evidenceDir, new ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord(
            jobId, reqId, PrivilegedOperations.MaintSfcScanNow, "Completed",
            DateTimeOffset.UtcNow, 5555, 133800000000005555L, DateTimeOffset.UtcNow,
            null, null, null, 0,
            "Windows Resource Protection did not find any integrity violations.", null));

        MaintenanceReconcileResponse third = svc.ReconcileServicingOperations(allowInteractiveElevation: true);
        Assert.Equal(0, third.RemainingUnresolvedCount);
        Assert.Equal(1, third.ResolvedCount);
        Assert.Empty(svc.GetUnresolvedDetachedOperations());
        Assert.Empty(store.QueryUnresolvedServicingOperations());
        Assert.Equal(0, ipcClient.MutatingStartCalls);
    }

    // =========================================================================
    // R-011B-02 — Terminal Servicing States & Durable Transitions
    // =========================================================================

    [Fact]
    public async Task R011B02_ConfirmedPreLaunchRejection_ResolvesSafely_AndUnblocksSubsequentOperations()
    {
        string dbPath = CreateDbPath("r011b02-prelaunch.db");
        string evidenceDir = Path.Combine(_tempDir, "servicing-prelaunch");
        Directory.CreateDirectory(evidenceDir);

        using var runner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: evidenceDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: new TestPermissiveServicingDirectoryProtector(evidenceDir),
            detachedStarter: (_, _, _, _, _) => throw PreExecutionRejectionMarker.Create("Confirmed pre-launch failure: capture file conflict"),
            applyRestrictiveCaptureFileAcl: false);

        ElevatedDiagnosticJobStartPayload started = runner.StartJob(PrivilegedOperations.MaintSfcScanNow, null, "req-prelaunch");
        ElevatedDiagnosticJobStatusPayload polled = await PollUntilAsync(runner, started.JobId, s => s.IsCompleted || s.PendingReconciliation);
        Assert.True(polled.IsCompleted);
        Assert.False(polled.PendingReconciliation);
        Assert.True(polled.ConfirmedFailedBeforeLaunch);
        Assert.Null(polled.DetachedProcessId);

        // Verify MaintenanceService resolves ConfirmedFailedBeforeLaunch cleanly and unblocks servicing.
        using var store = new SqlitePersistenceStore(dbPath);
        var client = new ScriptedSinglePollClient(polled);
        using var svc = new MaintenanceService(
            client,
            persistenceStore: store,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            requireDurableServicingPersistence: true);

        MaintenanceExecuteResponse exec = svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: true));
        Assert.True(exec.Started);
        await WaitUntilAsync(() => !svc.GetStateSnapshot().Progress.IsRunning, TimeSpan.FromSeconds(5));

        Assert.Empty(svc.GetUnresolvedDetachedOperations());
        Assert.Empty(store.QueryUnresolvedServicingOperations());
        Assert.Equal(MaintenanceOperationStatus.Failed, svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.SfcScanNow].Status);
    }

    [Fact]
    public async Task R011B02_PostLaunchExceptionAndUnreadableExitCode_RetainPendingReconciliation_AndPreserveCaptureFile()
    {
        string evidenceDir = Path.Combine(_tempDir, "servicing-postlaunch");
        Directory.CreateDirectory(evidenceDir);
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        var protector = new TestPermissiveServicingDirectoryProtector(evidenceDir);
        VerifiedServicingDirectory verifiedDir = protector.EnsureAndValidateProtectedDirectory(evidenceDir);

        // Case A: Detached inert child launches, then its handle is closed/lost so WaitForExit/TryGetExitCode cannot read exit code.
        ServicingProcessLauncher.DetachedServicingHandle? launchedHandle = null;
        using var runner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: evidenceDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: protector,
            detachedStarter: (_, _, _, outDir, jid) =>
            {
                launchedHandle = ServicingProcessLauncher.StartForCaptureSharingTest(
                    pingExe,
                    "-n 1 127.0.0.1",
                    Environment.SystemDirectory,
                    outDir,
                    jid,
                    requireBreakawayFromJob: false,
                    applyRestrictiveFileAcl: false,
                    verifiedDirectory: verifiedDir);
                // Close handle immediately to simulate lost process handle / failed exit-code retrieval AFTER process creation!
                launchedHandle.ProcessHandle.Close();
                return launchedHandle;
            },
            applyRestrictiveCaptureFileAcl: false);

        ElevatedDiagnosticJobStartPayload job = runner.StartJob(PrivilegedOperations.MaintSfcScanNow, null, "req-lost-handle");
        ElevatedDiagnosticJobStatusPayload status = await PollUntilAsync(runner, job.JobId, s => s.PendingReconciliation || s.IsCompleted);

        // MUST retain PendingReconciliation (NEVER IsCompleted=true!), preserve PID & capture file!
        Assert.True(status.PendingReconciliation);
        Assert.False(status.IsCompleted);
        Assert.False(status.ConfirmedFailedBeforeLaunch);
        Assert.NotNull(status.DetachedProcessId);
        Assert.NotNull(status.CaptureFilePath);
        Assert.True(File.Exists(status.CaptureFilePath!), "Capture file MUST be preserved when exit status is unverified.");

        ElevatedServicingEvidencePayload ev = runner.QueryServicingEvidence(PrivilegedOperations.MaintSfcScanNow, "req-lost-handle", job.JobId);
        Assert.True(ev.Found);
        Assert.Equal("UncertainAfterLaunch", ev.State);
        Assert.Equal(status.DetachedProcessId, ev.ProcessId);

        // Case B: Unmarked exception inside detachedStarter (process creation cannot be excluded) -> PendingReconciliation!
        using var runner2 = new ElevatedDiagnosticRunner(
            servicingLogDirectory: evidenceDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: protector,
            detachedStarter: (_, _, _, _, _) => throw new IOException("Uncertain post-create metadata failure"),
            applyRestrictiveCaptureFileAcl: false);

        ElevatedDiagnosticJobStartPayload job2 = runner2.StartJob(PrivilegedOperations.MaintDismStartComponentCleanup, null, "req-uncertain-ex");
        ElevatedDiagnosticJobStatusPayload status2 = await PollUntilAsync(runner2, job2.JobId, s => s.PendingReconciliation || s.IsCompleted);
        Assert.True(status2.PendingReconciliation);
        Assert.False(status2.IsCompleted);
        Assert.False(status2.ConfirmedFailedBeforeLaunch);
    }

    [Fact]
    public async Task R011B02_WorkerErrorWithoutVerifiedTermination_LeavesOperationUnresolved_AndBlocksIncompatibleServicing()
    {
        string dbPath = CreateDbPath("r011b02-worker-error-no-exit.db");
        using var store = new SqlitePersistenceStore(dbPath);

        // Worker reports IsCompleted=true with an Error, ExitCode=null, and ConfirmedFailedBeforeLaunch=false.
        var ambiguousWorkerError = new ElevatedDiagnosticJobStatusPayload(
            JobId: "88888888888888888888888888888888",
            Operation: PrivilegedOperations.MaintSfcScanNow,
            IsCompleted: true,
            WasCancelled: false,
            IsServicingOperation: true,
            ExitCode: null,
            StdOut: null,
            StdErr: null,
            DurationMs: 250,
            Error: "Unexpected worker exception after launch",
            DetachedProcessId: 4321,
            ProcessCreationTime100ns: 133800000000004321L,
            ConfirmedFailedBeforeLaunch: false);

        var client = new ScriptedSinglePollClient(ambiguousWorkerError);
        var coord = new ServicingOperationCoordinator(store);
        using var svc = new MaintenanceService(
            client,
            persistenceStore: store,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            servicingCoordinator: coord,
            requireDurableServicingPersistence: true);

        MaintenanceExecuteResponse exec = svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: true));
        Assert.True(exec.Started);
        await WaitUntilAsync(() => !svc.GetStateSnapshot().Progress.IsRunning, TimeSpan.FromSeconds(5));

        // MUST NOT resolve as Failed; MUST retain PendingReconciliation and block subsequent servicing!
        Assert.Equal(MaintenanceOperationStatus.PendingReconciliation, svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.SfcScanNow].Status);
        Assert.Single(svc.GetUnresolvedDetachedOperations());
        Assert.Single(store.QueryUnresolvedServicingOperations());

        MaintenanceExecuteResponse blocked = svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.DismRestoreHealth, Confirmed: true));
        Assert.False(blocked.Started);
    }

    [Fact]
    public async Task R011B02_TerminalPersistenceFailure_KeepsProtectionActive_AndRecoveryCommitsOnceWithoutDuplicateHistory()
    {
        string dbPath = CreateDbPath("r011b02-term-persist-fail.db");
        int failTerminalWrites = 1; // Fail the next durable servicing write!

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90, 16, 16, 16,
            beforeOperationHook: op =>
            {
                if (op == "write:servicing" && Volatile.Read(ref failTerminalWrites) == 1)
                {
                    throw new IOException("Simulated transient disk failure during terminal servicing commit");
                }
            });

        // First seed an unresolved record while failure injection is disabled.
        Volatile.Write(ref failTerminalWrites, 0);
        string jobId = "99999999999999999999999999999999";
        DurableServicingOperationRecord rec = MakeServicingRecord(
            "inst-term-fail", "req-term-fail", ServicingReconciliationState.RunningDetached, isResolved: false,
            dispatchedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-1), jobId: jobId, pid: 1234, creationTime100ns: 133800000000001234L);
        Assert.True(store.SaveServicingOperationDurable(rec).Succeeded);

        var evidence = new StaticEvidenceProvider(new ServicingTerminalEvidence(
            JobId: jobId,
            RequestId: "req-term-fail",
            PrivilegedOperation: PrivilegedOperations.MaintSfcScanNow,
            State: ServicingWorkerEvidenceState.Completed,
            ProcessId: 1234,
            ProcessCreationTime100ns: 133800000000001234L,
            ExitCode: 0,
            StdOut: "Windows Resource Protection did not find any integrity violations."));

        // Enable failure injection right before reconciliation attempts to commit terminal state!
        Volatile.Write(ref failTerminalWrites, 1);

        var coord = new ServicingOperationCoordinator(store);
        using var svc = new MaintenanceService(
            new NeverCalledElevatedClient(),
            persistenceStore: store,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            servicingCoordinator: coord,
            processInspector: new FixedProcessInspector(ServicingProcessInspectionStatus.ProcessNotFound),
            evidenceProvider: evidence,
            requireDurableServicingPersistence: true);

        // Terminal commit failed -> incompatible servicing MUST STILL BE BLOCKED and zero history written yet!
        Assert.Single(svc.GetUnresolvedDetachedOperations());
        Assert.Single(store.QueryUnresolvedServicingOperations());
        Assert.False(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.DismRestoreHealth, Confirmed: true)).Started);
        await store.TryFlushAsync();
        Assert.Empty(store.QueryRecentMaintenanceResults(20));

        // Repeat reconciliation while still failing -> still zero history duplicates!
        svc.ReconcileDurableServicingOperations(allowInteractiveElevation: true);
        Assert.Single(svc.GetUnresolvedDetachedOperations());
        await store.TryFlushAsync();
        Assert.Empty(store.QueryRecentMaintenanceResults(20));

        // Now storage recovers -> reconciliation commits terminal state ONCE and records history ONCE!
        Volatile.Write(ref failTerminalWrites, 0);
        svc.ReconcileDurableServicingOperations(allowInteractiveElevation: true);
        svc.ReconcileDurableServicingOperations(allowInteractiveElevation: true); // Repeated call must be idempotent!
        await store.FlushAsync();

        Assert.Empty(svc.GetUnresolvedDetachedOperations());
        Assert.Empty(store.QueryUnresolvedServicingOperations());
        MaintenanceExecutionResult history = Assert.Single(store.QueryRecentMaintenanceResults(20));
        Assert.Equal(MaintenanceOperationStatus.Completed, history.Status);
    }

    [Fact]
    public async Task R011B02_ReconciliationCannotRaceWithActiveDispatch_AndMonotonicSqlRejectsStaleRegression()
    {
        string dbPath = CreateDbPath("r011b02-race-monotonic.db");
        using var store = new SqlitePersistenceStore(dbPath);

        using var afterIntentReached = new ManualResetEventSlim(false);
        using var releaseDispatch = new ManualResetEventSlim(false);

        var completedStatus = new ElevatedDiagnosticJobStatusPayload(
            JobId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            Operation: PrivilegedOperations.MaintSfcScanNow,
            IsCompleted: true,
            WasCancelled: false,
            IsServicingOperation: true,
            ExitCode: 0,
            StdOut: "Windows Resource Protection did not find any integrity violations.",
            StdErr: null,
            DurationMs: 50,
            DetachedProcessId: 6789,
            ProcessCreationTime100ns: 133800000000006789L);

        var client = new ScriptedSinglePollClient(completedStatus);
        using var svc = new MaintenanceService(
            elevatedClient: client,
            diagnosticsService: null,
            persistenceStore: store,
            activitySink: store,
            tempCleanupEngine: null,
            recycleBinProvider: null,
            notificationService: null,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            servicingCoordinator: new ServicingOperationCoordinator(store),
            processInspector: null,
            evidenceProvider: null,
            requireDurableServicingPersistence: true,
            servicingPhaseHook: phase =>
            {
                if (phase == "after-intent-before-dispatch")
                {
                    afterIntentReached.Set();
                    releaseDispatch.Wait(TimeSpan.FromSeconds(5));
                }
            });

        // Start operation; pauses right after IntentPersisted (DispatchedAtUtc IS NULL).
        MaintenanceExecuteResponse exec = svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: true));
        Assert.True(exec.Started);
        Assert.True(afterIntentReached.Wait(TimeSpan.FromSeconds(5)));

        // Invoke reconciliation right in the middle of active dispatch -> MUST NOT mark it ConfirmedNotStarted!
        svc.ReconcileDurableServicingOperations(allowInteractiveElevation: false);
        DurableServicingOperationRecord stillActive = Assert.Single(store.QueryUnresolvedServicingOperations());
        Assert.Equal(ServicingReconciliationState.IntentPersisted, stillActive.ReconciliationState);
        Assert.False(stillActive.IsResolved);

        // Allow dispatch to finish cleanly.
        releaseDispatch.Set();
        await WaitUntilAsync(() => !svc.GetStateSnapshot().Progress.IsRunning, TimeSpan.FromSeconds(5));
        Assert.Equal(MaintenanceOperationStatus.Completed, svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.SfcScanNow].Status);

        // Monotonic SQLite guard: attempting to regress the resolved row back to PendingReconciliation or IntentPersisted MUST be rejected!
        DurableServicingOperationRecord resolvedRow = Assert.Single(store.QueryRecentServicingOperations(10));
        Assert.True(resolvedRow.IsResolved);

        PersistenceWriteResult staleWrite = store.SaveServicingOperationDurable(resolvedRow with
        {
            ReconciliationState = ServicingReconciliationState.PendingReconciliation,
            IsResolved = false
        });
        Assert.False(staleWrite.Succeeded);

        DurableServicingOperationRecord afterStale = Assert.Single(store.QueryRecentServicingOperations(10));
        Assert.True(afterStale.IsResolved);
        Assert.Equal(ServicingReconciliationState.Completed, afterStale.ReconciliationState);
    }

    // =========================================================================
    // R-011B-03 — Persistence Queue Guarantees & Clear Lifecycle
    // =========================================================================

    [Fact]
    public async Task R011B03_ReliableRejectionAndAsyncFailureAreObservable_AndFailureCallbackCannotRecurse()
    {
        string dbPath = CreateDbPath("r011b03-observable-nonrecursive.db");
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        int blockFirst = 1;
        int failSecond = 0;

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90,
            telemetryQueueCapacity: 8,
            reliableQueueCapacity: 2,
            controlQueueCapacity: 8,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref blockFirst, 0) == 1)
                {
                    entered.Set();
                    gate.Wait(TimeSpan.FromSeconds(5));
                }
                else if (op == "write:diagnostic" && Interlocked.Exchange(ref failSecond, 0) == 1)
                {
                    throw new IOException("Simulated async writer failure on diagnostic result");
                }
            });

        var notices = new ConcurrentQueue<PersistenceFailureNotice>();
        int recursiveCallsAttempted = 0;
        store.PersistenceFailureOccurred += notice =>
        {
            notices.Enqueue(notice);
            // Deliberately attempt a recursive RecordEvent inside the failure callback -> MUST be suppressed!
            Interlocked.Increment(ref recursiveCallsAttempted);
            PersistenceWriteResult recRes = store.TryRecordEvent(MakeEvent("RECURSIVE_SHOULD_NOT_ENQUEUE"));
            Assert.False(recRes.Succeeded);
        };

        // 1. Fill reliable queue (1 active blocked + 2 queued = saturated).
        Assert.True(store.TryRecordEvent(MakeEvent("A0")).Succeeded);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(store.TryRecordEvent(MakeEvent("A1")).Succeeded);
        Assert.True(store.TryRecordEvent(MakeEvent("A2")).Succeeded);

        // Even legacy void RecordEvent / operation-result producer exposes rejection via PersistenceFailureOccurred + HealthSnapshot!
        store.RecordEvent(MakeEvent("REJECTED_OVERFLOW"));
        Assert.True(notices.TryDequeue(out PersistenceFailureNotice? rejNotice));
        Assert.True(rejNotice.WasQueueRejection);
        Assert.True(rejNotice.IsReliableWrite);
        Assert.Equal(1, recursiveCallsAttempted); // Proves ZERO infinite recursion!

        // 2. Release gate so queued records commit, then inject async writer failure on an accepted diagnostic write.
        gate.Set();
        _ = await store.TryFlushAsync();

        Interlocked.Exchange(ref failSecond, 1);
        PersistenceWriteResult acceptedDiag = store.TryRecordDiagnosticResult(new DiagnosticCheckResult(
            0, "run-1", DiagnosticCheckIds.SystemInfo, DiagnosticDomain.System, "OS", DiagnosticCheckStatus.Passed,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 10, false, 0, "Test", "OK", []));
        Assert.True(acceptedDiag.Succeeded); // Accepted for queueing...
        PersistenceFlushResult flushAfterFail = await store.TryFlushAsync();
        Assert.False(flushAfterFail.Succeeded); // ...but async failure is surfaced!

        PersistenceHealthSnapshot health = store.GetHealthSnapshot();
        Assert.False(health.IsHealthy);
        Assert.True(health.ReliableFailureCount >= 2);
        Assert.Contains(health.RecentFailures, f => !f.WasQueueRejection && f.Message.Contains("Simulated async writer failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task R011B03_ControlQueueEnforcesAdmissionLimits_WhileFlushAndShutdownRemainReliable()
    {
        string dbPath = CreateDbPath("r011b03-control-bounds.db");
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        int blockFirst = 1;

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90,
            telemetryQueueCapacity: 8,
            reliableQueueCapacity: 8,
            controlQueueCapacity: 4,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref blockFirst, 0) == 1)
                {
                    entered.Set();
                    gate.Wait(TimeSpan.FromSeconds(5));
                }
            });

        // Block the writer loop.
        Assert.True(store.TryRecordEvent(MakeEvent("HOLD_WRITER")).Succeeded);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        // Submit 4 durable control items (filling controlQueueCapacity = 4).
        Task<PersistenceWriteResult>[] admitted = new Task<PersistenceWriteResult>[4];
        for (int i = 0; i < 4; i++)
        {
            admitted[i] = store.SaveServicingOperationDurableAsync(MakeServicingRecord(
                $"inst-ctl-{i}", $"req-ctl-{i}", ServicingReconciliationState.IntentPersisted, isResolved: false));
        }

        // 5th control item (clear AND durable write) MUST be rejected before admission!
        ClearDataResult rejectedClear = store.ClearActivityLog(timeout: TimeSpan.FromMilliseconds(200));
        Assert.False(rejectedClear.Cleared);
        Assert.Equal(ClearOperationState.RejectedBeforeAdmission, rejectedClear.State);

        PersistenceWriteResult rejectedDurable = await store.SaveServicingOperationDurableAsync(MakeServicingRecord(
            "inst-ctl-overflow", "req-ctl-overflow", ServicingReconciliationState.IntentPersisted, isResolved: false));
        Assert.False(rejectedDurable.Succeeded);
        Assert.True(rejectedDurable.QueueFull);

        // Flush MUST STILL be admitted reliably even while bounded control slots are saturated!
        Task<PersistenceFlushResult> flushTask = store.TryFlushAsync();

        gate.Set();
        PersistenceWriteResult[] admittedResults = await Task.WhenAll(admitted);
        Assert.All(admittedResults, r => Assert.True(r.Succeeded));

        _ = await flushTask.WaitAsync(TimeSpan.FromSeconds(5));
        PersistenceShutdownResult shutdown = await store.ShutdownAsync(TimeSpan.FromSeconds(5));
        Assert.False(shutdown.TimedOut);
        Assert.Equal(0, shutdown.UnflushedReliableCount);
    }

    [Fact]
    public async Task R011B03_ClearCancelledBeforeExecutionNeverRunsLater_AndTimeoutDuringExecutionReportsIndeterminate()
    {
        // Part A: Queued clear cancelled BEFORE execution MUST NEVER delete records afterward!
        string dbA = CreateDbPath("r011b03-clear-cancel.db");
        using var holdWriterA = new ManualResetEventSlim(false);
        using var enteredWriteA = new ManualResetEventSlim(false);
        int blockWriteOnce = 1;

        using (var storeA = new SqlitePersistenceStore(
            dbA, 7, 90, 8, 8, 8,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref blockWriteOnce, 0) == 1)
                {
                    enteredWriteA.Set();
                    holdWriterA.Wait(TimeSpan.FromSeconds(5));
                }
            }))
        {
            // Seed a record and block the writer on it.
            Assert.True(storeA.TryRecordEvent(MakeEvent("MUST_SURVIVE_CANCELLED_CLEAR")).Succeeded);
            Assert.True(enteredWriteA.Wait(TimeSpan.FromSeconds(5)));

            // Submit clear with short timeout while writer is busy -> times out while Queued!
            ClearDataResult cancelledClear = storeA.ClearActivityLog(timeout: TimeSpan.FromMilliseconds(80));
            Assert.False(cancelledClear.Cleared);
            Assert.Equal(ClearOperationState.CancelledBeforeExecution, cancelledClear.State);

            // Release writer and flush completely -> cancelled clear MUST NOT execute later!
            holdWriterA.Set();
            await storeA.FlushAsync();

            ActivityLogPageResult page = storeA.QueryActivityEvents(new ActivityLogQuery(Range: "24h", PageSize: 20));
            Assert.Contains(page.Items, e => e.Title == "MUST_SURVIVE_CANCELLED_CLEAR");
        }

        // Part B: Clear that ALREADY started executing when caller deadline expires -> OutcomeIndeterminate (NOT CancelledBeforeExecution)!
        string dbB = CreateDbPath("r011b03-clear-inprogress.db");
        using var holdClearB = new ManualResetEventSlim(false);
        using var enteredClearB = new ManualResetEventSlim(false);

        using (var storeB = new SqlitePersistenceStore(
            dbB, 7, 90, 8, 8, 8,
            beforeOperationHook: op =>
            {
                if (op == "clear:activity")
                {
                    enteredClearB.Set();
                    holdClearB.Wait(TimeSpan.FromSeconds(5));
                }
            }))
        {
            Assert.True(storeB.TryRecordEvent(MakeEvent("ROW_BEFORE_CLEAR")).Succeeded);
            Assert.True(storeB.SaveServicingOperationDurable(MakeServicingRecord(
                "inst-survive-clear", "req-survive-clear", ServicingReconciliationState.PendingReconciliation, isResolved: false)).Succeeded);
            await storeB.FlushAsync();

            ClearDataResult timedOutInProgress = storeB.ClearActivityLog(timeout: TimeSpan.FromMilliseconds(150));
            Assert.True(enteredClearB.IsSet);
            Assert.False(timedOutInProgress.Cleared);
            Assert.Equal(ClearOperationState.OutcomeIndeterminate, timedOutInProgress.State);

            holdClearB.Set();
            await storeB.FlushAsync();

            // Unresolved servicing record MUST survive even after clear finishes!
            Assert.Single(storeB.QueryUnresolvedServicingOperations());
        }
    }

    [Fact]
    public async Task R011B03_ProductionTeardownPath_ObservesUncleanPersistenceShutdown()
    {
        string dbPath = CreateDbPath("r011b03-unclean-teardown.db");
        using var stallGate = new ManualResetEventSlim(false);
        using var stallEntered = new ManualResetEventSlim(false);

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90, 8, 8, 8,
            beforeOperationHook: op =>
            {
                if (op == "write:activity")
                {
                    stallEntered.Set();
                    stallGate.Wait(TimeSpan.FromSeconds(5));
                }
            });

        Assert.True(store.TryRecordEvent(MakeEvent("STALL_DURING_SHUTDOWN")).Succeeded);
        Assert.True(stallEntered.Wait(TimeSpan.FromSeconds(5)));

        var ui = new TestUiThreadDispatcher();
        var sec = new WebViewHostSecurity(new FoundationMetadataProvider(), persistenceStore: store, uiDispatcher: ui);
        using var bridge = new WebViewBridgeDispatcher(sec, ui, _ => { });

        PersistenceShutdownResult? observedUnclean = null;
        await DesktopHostComposition.ExecuteProductionExitAsync(
            bridge, null, [], store, res => observedUnclean = res,
            persistenceShutdownTimeout: TimeSpan.FromMilliseconds(150));

        stallGate.Set();
        Assert.True(observedUnclean?.TimedOut);
        Assert.NotNull(observedUnclean);
        Assert.False(observedUnclean!.CleanShutdown);
    }

    // =========================================================================
    // R-011B-04 — Background Execution & Service Lifetime Teardown
    // =========================================================================

    [Fact]
    public async Task R011B04_StalledNonCancellableProvider_DoesNotBlockTeardown_AndNeverAccessesDisposedServices()
    {
        string dbPath = CreateDbPath("r011b04-lifetime.db");
        using var store = new SqlitePersistenceStore(dbPath);
        using var handlerEntered = new ManualResetEventSlim(false);
        using var allowHandlerFinish = new ManualResetEventSlim(false);
        using var serviceDisposedSignal = new ManualResetEventSlim(false);

        var trackedService = new LifetimeTrackingSecurityService(
            onDiscover: () =>
            {
                handlerEntered.Set();
                allowHandlerFinish.Wait(TimeSpan.FromSeconds(5));
            },
            onDisposed: () => serviceDisposedSignal.Set());

        var ui = new TestUiThreadDispatcher();
        var delivered = new ConcurrentQueue<string>();
        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            persistenceStore: store,
            securityUpdateService: trackedService,
            uiDispatcher: ui);

        using var bridge = new WebViewBridgeDispatcher(security, ui, json => delivered.Enqueue(json));

        // Start a non-cancellable background read that uses trackedService.
        Task inFlight = ui.RunOnUi(() => bridge.DispatchAsync(
            TrustedOrigin,
            """{"action":"updates:discover","requestId":"r-noncancel"}"""));

        Assert.True(handlerEntered.Wait(TimeSpan.FromSeconds(5)));

        PersistenceShutdownResult? exit = null;
        Task exiting = DesktopHostComposition.ExecuteProductionExitAsync(
            bridge, null, [trackedService], store, result => exit = result);
        await Task.Delay(TimeSpan.FromMilliseconds(2150));
        Assert.False(exiting.IsCompleted);
        Assert.Null(exit);
        Assert.False(trackedService.IsDisposed);

        allowHandlerFinish.Set();
        await Task.WhenAll(inFlight, exiting).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(exit?.CleanShutdown);
        Assert.False(trackedService.AccessedAfterDispose);
        Assert.True(serviceDisposedSignal.IsSet);
        Assert.True(trackedService.IsDisposed);
        using var reopened = new SqlitePersistenceStore(dbPath);
        Assert.Contains(reopened.QueryActivityEvents(new ActivityLogQuery()).Items, e => e.EventType == "app:shutdown");

        // 4. Late WebView response after disposal MUST be suppressed.
        ui.DrainPosted();
        Assert.Empty(delivered);
    }

    [Fact]
    public async Task ExitWaitsForAcceptedSelectedCleanupAndDrainsItsActualResult()
    {
        string dbPath = CreateDbPath("cleanup-exit.db");
        using var store = new SqlitePersistenceStore(dbPath);
        string root = Directory.CreateDirectory(Path.Combine(_tempDir, "cleanup")).FullName;
        foreach (string name in new[] { "remove.tmp", "changed.tmp", "unselected.tmp" })
        {
            string path = Path.Combine(root, name);
            File.WriteAllText(path, "temporary content");
            File.SetAttributes(path, FileAttributes.Temporary);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        }

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool hold = false;
        var engine = new SafeTempCleanupEngine([root], clock: () =>
        {
            if (hold)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return DateTimeOffset.UtcNow;
        });
        using var service = new MaintenanceService(new NeverCalledElevatedClient(),
            persistenceStore: store, tempCleanupEngine: engine);
        var preview = service.GeneratePreview(MaintenanceOperationIds.TempFilesCleanup).TempPreview!;
        var selected = preview.SampleCandidates.Where(c => c.RelativeName != "unselected.tmp").Select(c => c.CandidateId).ToArray();
        Assert.Equal(2, selected.Length);
        File.AppendAllText(Path.Combine(root, "changed.tmp"), "changed");
        var ui = new TestUiThreadDispatcher();
        var host = new WebViewHostSecurity(new FoundationMetadataProvider(), maintenanceService: service);
        var responses = new ConcurrentQueue<string>();
        using var bridge = new WebViewBridgeDispatcher(host, ui, responses.Enqueue);
        hold = true;
        await bridge.DispatchAsync(TrustedOrigin, JsonSerializer.Serialize(new
        {
            action = "maintenance:execute", operationId = MaintenanceOperationIds.TempFilesCleanup,
            confirmed = true, previewId = preview.PreviewId, selectedCandidateIds = selected
        }));
        ui.DrainPosted();
        using var response = JsonDocument.Parse(Assert.Single(responses));
        Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        PersistenceShutdownResult? exit = null;
        Task exiting = DesktopHostComposition.ExecuteProductionExitAsync(bridge, service, [service], store, r => exit = r);
        try
        {
            Assert.Null(exit);
            Assert.False(exiting.IsCompleted);
            var rejected = service.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, true));
            Assert.False(rejected.Started);
            Assert.Contains("shutting down", rejected.Message);
            Assert.True(store.TryRecordEvent(MakeEvent("before-cleanup-finished")).Succeeded);
        }
        finally { release.Set(); }
        await exiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(exit?.CleanShutdown);
        Assert.False(File.Exists(Path.Combine(root, "remove.tmp")));
        Assert.True(File.Exists(Path.Combine(root, "unselected.tmp")));
        Assert.True(File.Exists(Path.Combine(root, "changed.tmp")));
        using var reopened = new SqlitePersistenceStore(dbPath);
        var outcome = Assert.Single(reopened.QueryRecentMaintenanceResults(10));
        Assert.Equal(1, outcome.DeletedFileCount);
        Assert.Equal(1, outcome.SkippedCount);
        Assert.Equal(0, outcome.FailedCount);
    }

    [Fact]
    public async Task ExitAfterDurableServicingHandoffLeavesUnresolvedRecord()
    {
        string dbPath = CreateDbPath("servicing-handoff.db");
        using var store = new SqlitePersistenceStore(dbPath);
        var running = new ElevatedDiagnosticJobStatusPayload("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", PrivilegedOperations.MaintSfcScanNow,
            IsCompleted: false, WasCancelled: false, IsServicingOperation: true, ExitCode: null,
            StdOut: null, StdErr: null, DurationMs: 100, DetachedProcessId: 1234, ProcessCreationTime100ns: 133800000000006789L);
        using var service = new MaintenanceService(new ScriptedSinglePollClient(running),
            persistenceStore: store, mutationAuthorizer: new AlwaysAllowAuthorizer(), requireDurableServicingPersistence: true);
        Assert.True(service.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, true)).Started);
        await WaitUntilAsync(() => store.QueryUnresolvedServicingOperations().Any(row =>
            row.ReconciliationState == ServicingReconciliationState.RunningDetached), TimeSpan.FromSeconds(5));
        var ui = new TestUiThreadDispatcher();
        using var bridge = new WebViewBridgeDispatcher(new WebViewHostSecurity(new FoundationMetadataProvider()), ui, _ => { });
        PersistenceShutdownResult? exit = null;
        await DesktopHostComposition.ExecuteProductionExitAsync(bridge, service, [service], store, r => exit = r)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(exit?.CleanShutdown);
        using var reopened = new SqlitePersistenceStore(dbPath);
        Assert.Equal(1234, Assert.Single(reopened.QueryUnresolvedServicingOperations()).ProcessId);
    }

    [Fact]
    public async Task IdleExitDrainsPendingWritesBeforeSignallingCompletion()
    {
        string dbPath = CreateDbPath("idle-exit.db");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var store = new SqlitePersistenceStore(dbPath, 7, 90, 8, 8, 8, beforeOperationHook: op =>
        {
            if (op == "write:activity") { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
        });
        Assert.True(store.TryRecordEvent(MakeEvent("idle-pending")).Succeeded);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var responsive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                var ui = new WpfUiThreadDispatcher(app.Dispatcher);
                using var bridge = new WebViewBridgeDispatcher(new WebViewHostSecurity(new FoundationMetadataProvider()), ui, _ => { });
                app.Startup += async (_, _) =>
                {
                    try
                    {
                        Task exit = DesktopHostComposition.ExecuteProductionExitAsync(bridge, null, [], store,
                            result => app.Shutdown(result.CleanShutdown ? 0 : 1));
                        ui.Post(() => responsive.TrySetResult());
                        await exit;
                    }
                    catch (Exception ex)
                    {
                        stopped.TrySetException(ex);
                        app.Shutdown(1);
                    }
                };
                stopped.TrySetResult(app.Run());
            }
            catch (Exception ex) { stopped.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            await responsive.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(TimeSpan.FromMilliseconds(2150));
            Assert.False(stopped.Task.IsCompleted);
        }
        finally { release.Set(); }
        Assert.Equal(0, await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        using var reopened = new SqlitePersistenceStore(dbPath);
        Assert.Contains(reopened.QueryActivityEvents(new ActivityLogQuery()).Items, e => e.Title == "idle-pending");
    }

    [Fact]
    public async Task R011B04_BackgroundAwaitingUiCallback_DoesNotDeadlockShutdown_AndQueuedWorkAndLateMutationsNeverStart()
    {
        string dbPath = CreateDbPath("r011b04-nodeadlock.db");
        using var store = new SqlitePersistenceStore(dbPath);
        using var shutdownUiCts = new CancellationTokenSource();
        using var dialogEntered = new ManualResetEventSlim(false);
        int lateMutationCount = 0;

        var ui = new TestUiThreadDispatcher();
        var delivered = new ConcurrentQueue<string>();

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            persistenceStore: store,
            selectExportDestination: (_, _) =>
            {
                // This runs on UI dispatcher; should NOT even execute once UI shutdown cancels InvokeAsync!
                return Path.Combine(_tempDir, "should-not-write.csv");
            },
            settingsStore: new CountingSettingsStore(Path.Combine(_tempDir, "r011b04-settings.json"), () => Interlocked.Increment(ref lateMutationCount)),
            uiDispatcher: ui);

        // Wrap dispatcher so InvokeAsync blocks until cancelled (simulating UI thread busy inside OnClosed!).
        var blockingUi = new BlockingInvokeUiDispatcher(ui, () => dialogEntered.Set());
        var blockingSecurity = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            persistenceStore: store,
            selectExportDestination: (_, _) => Path.Combine(_tempDir, "never.csv"),
            settingsStore: new CountingSettingsStore(Path.Combine(_tempDir, "r011b04-settings2.json"), () => Interlocked.Increment(ref lateMutationCount)),
            uiDispatcher: blockingUi);

        using var bridge = new WebViewBridgeDispatcher(blockingSecurity, blockingUi, json => delivered.Enqueue(json));

        // 1. Start export (blocks in background awaiting UI SaveFileDialog callback).
        _ = blockingUi.RunOnUi(() => bridge.DispatchAsync(
            TrustedOrigin,
            """{"action":"activity:export","format":"csv","range":"24h","requestId":"m-dlg"}"""));

        Assert.True(dialogEntered.Wait(TimeSpan.FromSeconds(5)));

        // 2. Queue a second mutation behind it (waiting on _mutationGate).
        _ = blockingUi.RunOnUi(() => bridge.DispatchAsync(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"language":"it"},"requestId":"m-queued"}"""));

        PersistenceShutdownResult? exit = null;
        Task exiting = blockingUi.RunOnUi(() => DesktopHostComposition.ExecuteProductionExitAsync(
            bridge, null, [], store, result => exit = result, shutdownUiCts.Cancel));
        await exiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(exit?.CleanShutdown);

        // 4. Submit another late mutation after shutdown -> MUST NOT execute!
        _ = bridge.DispatchAsync(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"language":"en"},"requestId":"m-late"}""");

        Assert.Equal(0, Volatile.Read(ref lateMutationCount));
        Assert.Empty(delivered);
    }

    // =========================================================================
    // R-011B-05 — Startup Registration Consistency & Verified Final State
    // =========================================================================

    [Fact]
    public void R011B05_EnableDisableAndCompensation_RequireVerifiedFinalState_AndRejectSilentMismatch()
    {
        const string installRoot = @"C:\Program Files\VERGIL";
        const string exePath = @"C:\Program Files\VERGIL\Vergil.Desktop.exe";

        // Backend simulates an external writer / silent modification during the read-write interval:
        // SetValue / DeleteValue returns without throwing, but the post-write observed value differs!
        var backend = new ScriptedStartupRegistryBackend();
        var registrar = new WindowsStartupRegistrar(
            currentExecutablePath: exePath,
            registryBackend: backend,
            approvedInstallRoots: [installRoot],
            fileExists: _ => true,
            containsReparsePoint: _ => false);

        // 1. Enable write succeeds at API call, but external actor immediately replaces value -> MUST NOT report success!
        backend.OnAfterSet = () => backend.ForceRaw("VERGIL", "\"C:\\External\\Hijack.exe\"", StartupRegistryValueKind.String);
        StartupRegistrationUpdateResult badEnable = registrar.Apply(enable: true, startMinimized: false);
        Assert.False(badEnable.Succeeded);
        Assert.True(badEnable.RegistryModified);
        Assert.False(badEnable.FinalStateVerified);
        Assert.Equal(1, backend.SetCalls); // Must NOT blindly overwrite again!
        Assert.Equal("\"C:\\External\\Hijack.exe\"", backend.GetValue("VERGIL"));

        // 2. Disable write succeeds at API call, but entry reappears immediately -> MUST NOT report success!
        backend.OnAfterSet = null;
        string ownedCmd = WindowsStartupRegistrar.BuildOwnedCommandLine(exePath, startMinimized: false);
        backend.ForceRaw("VERGIL", ownedCmd, StartupRegistryValueKind.String);
        backend.OnAfterDelete = () => backend.ForceRaw("VERGIL", ownedCmd, StartupRegistryValueKind.String);
        StartupRegistrationUpdateResult badDisable = registrar.Apply(enable: false, startMinimized: false);
        Assert.False(badDisable.Succeeded);
        Assert.True(badDisable.RegistryModified);
        Assert.False(badDisable.FinalStateVerified);
        Assert.Equal(1, backend.DeleteCalls);

        // 3. Compensation write accepted, but post-rollback state does not match expected restoration -> Compensated MUST be false!
        backend.OnAfterDelete = null;
        backend.ForceRaw("VERGIL", ownedCmd, StartupRegistryValueKind.String);
        backend.OnAfterDelete = () => backend.ForceRaw("VERGIL", "\"C:\\External\\Concurrent.exe\"", StartupRegistryValueKind.String);
        StartupRegistrationCompensationResult badComp = registrar.Compensate(expectedCurrentValue: ownedCmd, valueToRestore: null);
        Assert.False(badComp.Compensated);
        Assert.False(badComp.FinalStateVerified);

        // 4. Verified clean enable -> verified clean disable!
        backend.OnAfterDelete = null;
        backend.ForceRaw("VERGIL", null, StartupRegistryValueKind.None);
        StartupRegistrationUpdateResult goodEnable = registrar.Apply(enable: true, startMinimized: true);
        Assert.True(goodEnable.Succeeded);
        Assert.True(goodEnable.FinalStateVerified);
        Assert.True(goodEnable.Status.IsRegistered);
        Assert.True(goodEnable.Status.RegisteredStartMinimized);

        StartupRegistrationUpdateResult goodDisable = registrar.Apply(enable: false, startMinimized: false);
        Assert.True(goodDisable.Succeeded);
        Assert.True(goodDisable.FinalStateVerified);
        Assert.False(goodDisable.Status.IsRegistered);
    }

    [Fact]
    public void FailedStartupChangesPreservePreferenceWhenRegistryCannotBeRead()
    {
        const string root = @"C:\Program Files\VERGIL";
        string exe = Path.Combine(root, "Vergil.Desktop.exe");
        var backend = new ScriptedStartupRegistryBackend();
        var registrar = new WindowsStartupRegistrar(exe, backend, [root], _ => true, _ => false);
        string file = Path.Combine(_tempDir, "startup.json");
        var settings = new JsonAppSettingsStore(file);
        var host = new WebViewHostSecurity(new FoundationMetadataProvider(), settingsStore: settings, startupRegistrar: registrar);
        JsonDocument SetStartup(bool enable) => JsonDocument.Parse(host.HandleWebMessage(TrustedOrigin,
            JsonSerializer.Serialize(new { action = "settings:update", settings = new { startWithWindows = enable } })));

        Assert.False(registrar.GetStatus().IsRegistered);
        using var enabled = SetStartup(true);
        Assert.True(enabled.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(registrar.GetStatus().IsRegistered);
        backend.ThrowOnRead = new UnauthorizedAccessException("Cannot inspect Run key");
        using var unavailable = SetStartup(false);
        Assert.False(unavailable.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(new JsonAppSettingsStore(file).GetCurrent().StartWithWindows);
        Assert.Null(registrar.GetStatus().IsRegistered);
        Assert.Equal(0, backend.DeleteCalls);
        backend.ThrowOnRead = null;

        backend.OnDuringWrite = () => throw new UnauthorizedAccessException("Cannot modify Run key");
        using var rejected = SetStartup(false);
        Assert.False(rejected.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(new JsonAppSettingsStore(file).GetCurrent().StartWithWindows);
        Assert.True(registrar.GetStatus().IsRegistered);
        backend.OnDuringWrite = null;
        using var disabled = SetStartup(false);
        Assert.True(disabled.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(registrar.GetStatus().IsRegistered);
        Assert.False(new JsonAppSettingsStore(file).GetCurrent().StartWithWindows);
    }

    [Fact]
    public async Task R011B05_PreservesValueKindOnCompensation_PreservesForeignUnreadable_SerializesConcurrentUpdates_AndDetectsRestartDiscrepancy()
    {
        const string installRoot = @"C:\Program Files\VERGIL";
        const string exePath = @"C:\Program Files\VERGIL\Vergil.Desktop.exe";

        var backend = new ScriptedStartupRegistryBackend();
        var registrar = new WindowsStartupRegistrar(
            currentExecutablePath: exePath,
            registryBackend: backend,
            approvedInstallRoots: [installRoot],
            fileExists: _ => true,
            containsReparsePoint: _ => false);

        // 1. Preserve REG_EXPAND_SZ value kind across compensation!
        string ownedBase = WindowsStartupRegistrar.BuildOwnedCommandLine(exePath, startMinimized: false);
        backend.ForceRaw("VERGIL", ownedBase, StartupRegistryValueKind.ExpandString);

        StartupRegistrationUpdateResult enableMin = registrar.Apply(enable: true, startMinimized: true);
        Assert.True(enableMin.Succeeded);
        Assert.True(enableMin.FinalStateVerified);
        Assert.Equal(StartupRegistryValueKind.ExpandString, enableMin.PreviousValueKind);

        StartupRegistrationCompensationResult comp = registrar.Compensate(
            enableMin.AppliedRegistryValue,
            enableMin.PreviousRegistryValue,
            enableMin.PreviousValueKind);
        Assert.True(comp.Compensated);
        Assert.True(comp.FinalStateVerified);
        Assert.Equal(StartupRegistryValueKind.ExpandString, backend.GetValueWithKind("VERGIL").Kind);
        Assert.Equal(ownedBase, backend.GetValueWithKind("VERGIL").StringValue);

        // 2. Non-string (Other) & unreadable entries are preserved untouched.
        backend.ForceRaw("VERGIL", "<non-string:DWord>", StartupRegistryValueKind.Other);
        Assert.False(registrar.Apply(enable: true, startMinimized: false).Succeeded);
        Assert.False(registrar.Apply(enable: false, startMinimized: false).Succeeded);
        Assert.Equal(StartupRegistryValueKind.Other, backend.GetValueWithKind("VERGIL").Kind);

        backend.ThrowOnRead = new UnauthorizedAccessException("Access denied reading HKCU Run");
        StartupRegistrationUpdateResult unreadableRes = registrar.Apply(enable: true, startMinimized: false);
        Assert.False(unreadableRes.Succeeded);
        Assert.Equal(StartupEntryOwnership.Unreadable, unreadableRes.Status.EntryOwnership);
        backend.ThrowOnRead = null;

        // 3. Concurrent VERGIL-originated Apply calls are strictly serialized (max overlap == 1)!
        backend.ForceRaw("VERGIL", null, StartupRegistryValueKind.None);
        int activeWrites = 0;
        int maxOverlap = 0;
        backend.OnDuringWrite = () =>
        {
            int cur = Interlocked.Increment(ref activeWrites);
            int prev;
            do { prev = Volatile.Read(ref maxOverlap); }
            while (cur > prev && Interlocked.CompareExchange(ref maxOverlap, cur, prev) != prev);
            Thread.Sleep(25);
            Interlocked.Decrement(ref activeWrites);
        };

        Task[] concurrentApplies = Enumerable.Range(0, 6)
            .Select(i => Task.Run(() => registrar.Apply(enable: i % 2 == 0, startMinimized: i % 3 == 0)))
            .ToArray();
        await Task.WhenAll(concurrentApplies);
        Assert.Equal(1, maxOverlap);
        backend.OnDuringWrite = null;

        // 4. Restart discrepancy detection via WebViewHostSecurity.settings:get when settings=enabled but registry was externally removed.
        var settingsStore = new JsonAppSettingsStore(Path.Combine(_tempDir, "r011b05-settings.json"));
        settingsStore.Save(AppSettings.Default with { StartWithWindows = true });
        backend.ForceRaw("VERGIL", null, StartupRegistryValueKind.None);

        var sec = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            settingsStore: settingsStore,
            startupRegistrar: registrar);
        string respJson = sec.HandleWebMessage(TrustedOrigin, """{"action":"settings:get","requestId":"r-disc"}""");
        using var doc = JsonDocument.Parse(respJson);
        JsonElement startupStatus = doc.RootElement.GetProperty("payload").GetProperty("startupStatus");
        Assert.True(startupStatus.GetProperty("hasStateDiscrepancy").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("payload").GetProperty("warningMessage").GetString()));
    }

    // =========================================================================
    // Helpers & Fixtures
    // =========================================================================

    private static string SerializeSigned(
        string secret,
        string op,
        string reqId,
        string? jobId = null,
        string? targetOp = null,
        string? targetReqId = null)
    {
        PrivilegedRequest req = PrivilegedIpcAuthenticator.CreateSignedRequest(
            secret, op, reqId,
            jobId: jobId,
            targetOperation: targetOp,
            targetRequestId: targetReqId);
        return JsonSerializer.Serialize(req, PrivilegedJson.SerializerOptions);
    }

    private static void WriteEvidenceJson(string dir, ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord rec)
    {
        string path = Path.Combine(dir, $"servicing-evidence-{rec.JobId}.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(rec, PrivilegedJson.SerializerOptions));
    }

    private static DefenderStatus CreateDummyDefenderStatus() =>
        new(DateTimeOffset.UtcNow, DefenderProtectionState.Unavailable, "Test", null, null, null, null, null, null, null, null, null, null, [], "Test", false, null);

    private static ActivityEventCreateRequest MakeEvent(string title) =>
        new(ActivityCategory.System, ActivitySeverity.Info, "test:011br1", title, "Desc", ActivityResult.Success);

    private static DurableServicingOperationRecord MakeServicingRecord(
        string instanceId,
        string requestId,
        ServicingReconciliationState state,
        bool isResolved,
        DateTimeOffset? createdAtUtc = null,
        DateTimeOffset? dispatchedAtUtc = null,
        string? jobId = null,
        int? pid = null,
        long? creationTime100ns = null)
    {
        DateTimeOffset created = createdAtUtc ?? DateTimeOffset.UtcNow;
        return new DurableServicingOperationRecord(
            OperationInstanceId: instanceId,
            RequestId: requestId,
            OperationId: MaintenanceOperationIds.SfcScanNow,
            PrivilegedOperation: PrivilegedOperations.MaintSfcScanNow,
            DisplayName: "System File Repair (SFC /scannow)",
            CreatedAtUtc: created,
            DispatchedAtUtc: dispatchedAtUtc,
            UpdatedAtUtc: created,
            JobId: jobId,
            ProcessId: pid,
            ProcessCreationTime100ns: creationTime100ns,
            ProcessCreationTimeUtc: creationTime100ns.HasValue ? created : null,
            ExpectedExecutableName: "sfc.exe",
            CaptureFileReference: jobId is null ? null : $"servicing-{jobId}.log",
            CaptureFileVolumeSerial: null,
            CaptureFileIndex: null,
            ReconciliationState: state,
            IsResolved: isResolved,
            TerminalStatus: isResolved ? MaintenanceOperationStatus.Completed : null,
            ExitCode: isResolved ? 0 : null,
            TerminalEvidence: isResolved ? "Test" : null,
            Reason: "Test");
    }

    private static async Task<ElevatedDiagnosticJobStatusPayload> PollUntilAsync(
        ElevatedDiagnosticRunner runner,
        string jobId,
        Func<ElevatedDiagnosticJobStatusPayload, bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            ElevatedDiagnosticJobStatusPayload status = runner.PollJob(jobId);
            if (condition(status))
            {
                return status;
            }
            await Task.Delay(25);
        }
        return runner.PollJob(jobId);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            await Task.Delay(25);
        }
        Assert.True(condition(), "Timed out waiting for condition.");
    }

    private sealed class AlwaysAllowAuthorizer : IPrivilegedMutationAuthorizer
    {
        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences) => true;
    }

    private sealed class TestPermissiveServicingDirectoryProtector(string dir) : IServicingOutputDirectoryProtector
    {
        public VerifiedServicingDirectory EnsureAndValidateProtectedDirectory(string directory)
        {
            Directory.CreateDirectory(dir);
            var fs = new Win32ServicingDirectoryFileSystem();
            DirectoryHandleInspectionResult insp = fs.InspectDirectoryHandle(dir);
            return new VerifiedServicingDirectory(insp.CanonicalPath ?? Path.GetFullPath(dir), insp.VolumeSerialNumber, insp.FileIndex);
        }
    }

    private sealed class RunnerBackedHandlers(ElevatedDiagnosticRunner runner) : IElevatedOperationHandlers
    {
        public HelperCapabilitiesPayload GetCapabilities() => new(true, false, null, false, PrivilegedOperations.GetOperationsForScope(ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics));
        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans) =>
            new(DateTimeOffset.UtcNow, false, null, null, null, null, null, [], [], [], []);
        public DefenderStatus GetDefenderStatus() => CreateDummyDefenderStatus();
        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter) => runner.StartJob(operation, volumeLetter);
        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter, string? requestId) => runner.StartJob(operation, volumeLetter, requestId);
        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) => runner.PollJob(jobId);
        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) => runner.CancelJob(jobId);
        public ElevatedServicingEvidencePayload QueryServicingEvidence(string targetOperation, string targetRequestId, string? jobId) =>
            runner.QueryServicingEvidence(targetOperation, targetRequestId, jobId);
        public void RequestShutdown() { }
    }

    private sealed class InProcessAuthenticatedReadOnlyEvidenceClient : IElevatedDiagnosticsClient
    {
        private readonly string _secret = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        private readonly PrivilegedRequestDispatcher _dispatcher;
        private bool _connected;

        public bool AllowElevation { get; set; }
        public int EnsureElevatedCalls { get; private set; }
        public int MutatingStartCalls { get; private set; }

        public InProcessAuthenticatedReadOnlyEvidenceClient(
            ElevatedDiagnosticRunner runner,
            bool initiallyConnected,
            bool allowElevation)
        {
            _connected = initiallyConnected;
            AllowElevation = allowElevation;
            _dispatcher = new PrivilegedRequestDispatcher(
                _secret,
                Environment.ProcessId,
                new RunnerBackedHandlers(runner),
                ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics);
        }

        public bool IsElevatedHelperConnected => _connected;

        public bool EnsureElevatedForDiagnostics(out string? failureReason)
        {
            EnsureElevatedCalls++;
            if (!AllowElevation)
            {
                failureReason = "UAC declined by user.";
                return false;
            }
            _connected = true;
            failureReason = null;
            return true;
        }

        public bool TryQueryServicingEvidence(
            string targetOperation,
            string targetRequestId,
            string? jobId,
            out ElevatedServicingEvidencePayload? payload,
            out string? error)
        {
            payload = null;
            error = null;
            if (!_connected)
            {
                error = "Not connected.";
                return false;
            }

            string reqId = Guid.NewGuid().ToString("N");
            PrivilegedRequest signed = PrivilegedIpcAuthenticator.CreateSignedRequest(
                _secret,
                PrivilegedOperations.DiagQueryServicingEvidence,
                reqId,
                jobId: jobId,
                targetOperation: targetOperation,
                targetRequestId: targetRequestId);
            string rawReq = JsonSerializer.Serialize(signed, PrivilegedJson.SerializerOptions);
            string rawResp = _dispatcher.HandleRawMessage(rawReq, Environment.ProcessId);
            PrivilegedResponse? resp = JsonSerializer.Deserialize<PrivilegedResponse>(rawResp, PrivilegedJson.DeserializerOptions);
            if (resp is null || !PrivilegedIpcAuthenticator.VerifyResponseProof(_secret, resp, PrivilegedOperations.DiagQueryServicingEvidence, reqId, Environment.ProcessId))
            {
                error = "Invalid server HMAC proof.";
                return false;
            }

            if (!resp.Ok || string.IsNullOrWhiteSpace(resp.PayloadJson))
            {
                error = resp.Error;
                return false;
            }

            payload = JsonSerializer.Deserialize<ElevatedServicingEvidencePayload>(resp.PayloadJson, PrivilegedJson.DeserializerOptions);
            return payload is not null;
        }

        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            payload = null; error = "Not used"; return false;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            payload = null; error = "Not used"; return false;
        }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            payload = null; error = "Not used"; return false;
        }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation)
        {
            MutatingStartCalls++;
            throw new InvalidOperationException("Reconciliation MUST NEVER invoke mutating operations!");
        }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation, string? explicitRequestId)
        {
            MutatingStartCalls++;
            throw new InvalidOperationException("Reconciliation MUST NEVER invoke mutating operations!");
        }
    }

    private sealed class FixedProcessInspector(ServicingProcessInspectionStatus status) : IServicingProcessInspector
    {
        public ServicingProcessInspectionResult InspectProcess(int processId, long expectedCreationTime100ns, string? expectedExecutableName) =>
            new(status, processId, Detail: $"Simulated {status}");
    }

    private sealed class StaticEvidenceProvider(ServicingTerminalEvidence evidence) : IServicingReconciliationEvidenceProvider
    {
        public ServicingTerminalEvidence? TryGetTrustedEvidence(DurableServicingOperationRecord record) => evidence;
    }

    private sealed class NeverCalledElevatedClient : IElevatedDiagnosticsClient
    {
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Never"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error) { payload = null; error = "Never"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error) { payload = null; error = "Never"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error) { payload = null; error = "Never"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) => throw new InvalidOperationException("Unexpected call");
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation, string? explicitRequestId) => throw new InvalidOperationException("Unexpected call");
    }

    private sealed class ScriptedSinglePollClient(ElevatedDiagnosticJobStatusPayload statusPayload) : IElevatedDiagnosticsClient
    {
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Not used"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) => StartScopedMutatingOperation(operation, null);
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation, string? explicitRequestId)
        {
            string reqId = explicitRequestId ?? Guid.NewGuid().ToString("N");
            var startPayload = new ElevatedDiagnosticJobStartPayload(
                statusPayload.JobId,
                operation,
                IsServicingOperation: true,
                StartedAtUtc: DateTimeOffset.UtcNow,
                DetachedProcessStarted: statusPayload.DetachedProcessId.HasValue,
                DetachedProcessId: statusPayload.DetachedProcessId,
                ProcessCreationTime100ns: statusPayload.ProcessCreationTime100ns);
            return new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.Started,
                operation,
                reqId,
                DateTimeOffset.UtcNow,
                Session: new SinglePollSession(statusPayload),
                Payload: startPayload,
                RequestTransmissionAttempted: true);
        }

        private sealed class SinglePollSession(ElevatedDiagnosticJobStatusPayload status) : IElevatedScopedOperationSession
        {
            public ElevatedSessionScope Scope => ElevatedSessionScope.MaintenanceSfcScanNow;
            public bool TryPollJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
            {
                payload = status;
                error = null;
                return true;
            }
            public bool TryCancelJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
            {
                payload = new ElevatedDiagnosticCancelPayload(jobId, false, true, "Deferred");
                error = null;
                return true;
            }
            public void Dispose() { }
        }
    }

    private sealed class LifetimeTrackingSecurityService(Action onDiscover, Action onDisposed) : ISecurityUpdateService
    {
        private volatile bool _disposed;
        public bool IsDisposed => _disposed;
        public bool AccessedAfterDispose { get; private set; }

        public SecurityAndUpdatesStateSnapshot GetStateSnapshot() =>
            new(
                DefenderStatus: null,
                DefenderAvailability: new DefenderActionAvailability(false, false, "Test"),
                WinGetCapability: new WinGetCapabilityInfo(true, "1.0", "winget.exe", ["winget"]),
                LatestWinGetDiscovery: null,
                Progress: new SecurityOperationProgress(false, null, null, 0, 0, null, null, null),
                RecentResults: []);

        public DefenderStatus RefreshDefenderStatus() => CreateDummyDefenderStatus();

        public WinGetDiscoveryResult DiscoverWinGetUpdates()
        {
            if (_disposed) AccessedAfterDispose = true;
            onDiscover();
            // Access state right before returning to prove service was NOT disposed while handler ran!
            if (_disposed) AccessedAfterDispose = true;
            return new WinGetDiscoveryResult(
                DateTimeOffset.UtcNow,
                Succeeded: true,
                Capability: new WinGetCapabilityInfo(true, "1.0", "winget.exe", ["winget"]),
                Updates: [],
                UnknownVersionCount: 0,
                PinnedOrFilteredCount: 0,
                Summary: "Done");
        }

        public SecurityActionStartResponse StartDefenderAction(string actionId, bool confirmed) => new(false, "Not used");
        public SecurityActionStartResponse StartWinGetUpdates(IReadOnlyList<WinGetSelectedPackageRequest> packages, bool confirmed) => new(false, "Not used");

        public void Dispose()
        {
            _disposed = true;
            onDisposed();
        }
    }

    private sealed class TestUiThreadDispatcher : IUiThreadDispatcher
    {
        private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _posted = new();

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _uiThreadId;

        public T RunOnUi<T>(Func<T> func) => func();

        public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(cancellationToken);
            }

            if (CheckAccess())
            {
                return Task.FromResult(action());
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            _posted.Enqueue(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }
                try { tcs.TrySetResult(action()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return tcs.Task;
        }

        public void Post(Action action) => _posted.Enqueue(action);

        public void DrainPosted()
        {
            while (_posted.TryDequeue(out Action? act))
            {
                act();
            }
        }
    }

    private sealed class BlockingInvokeUiDispatcher(TestUiThreadDispatcher inner, Action onInvokeEntered) : IUiThreadDispatcher
    {
        public bool CheckAccess() => inner.CheckAccess();
        public T RunOnUi<T>(Func<T> func) => inner.RunOnUi(func);
        public void Post(Action action) => inner.Post(action);

        public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
        {
            onInvokeEntered();
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return tcs.Task;
        }
    }

    private sealed class CountingSettingsStore(string path, Action onSave) : IAppSettingsStore
    {
        private AppSettings _current = AppSettings.Default;
        public string SettingsPath => path;
        public bool RecoveredFromCorruption => false;
        public string? RecoveryWarning => null;
        public AppSettings GetCurrent() => _current;
        public AppSettings Save(AppSettings settings)
        {
            onSave();
            _current = settings;
            return _current;
        }
    }

    private sealed class ScriptedStartupRegistryBackend : IStartupRunKeyBackend
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, StartupRegistryValueSnapshot> _values = new(StringComparer.OrdinalIgnoreCase);

        public int SetCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public Exception? ThrowOnRead { get; set; }
        public Action? OnAfterSet { get; set; }
        public Action? OnAfterDelete { get; set; }
        public Action? OnDuringWrite { get; set; }

        public void ForceRaw(string name, string? val, StartupRegistryValueKind kind)
        {
            lock (_sync)
            {
                if (val is null || kind == StartupRegistryValueKind.None)
                {
                    _values.Remove(name);
                }
                else
                {
                    _values[name] = new StartupRegistryValueSnapshot(val, kind);
                }
            }
        }

        public string? GetValue(string valueName) => GetValueWithKind(valueName).StringValue;

        public StartupRegistryValueSnapshot GetValueWithKind(string valueName)
        {
            if (ThrowOnRead is not null) throw ThrowOnRead;
            lock (_sync)
            {
                return _values.TryGetValue(valueName, out var snap)
                    ? snap
                    : new StartupRegistryValueSnapshot(null, StartupRegistryValueKind.None);
            }
        }

        public void SetValue(string valueName, string commandLine) =>
            SetValueWithKind(valueName, commandLine, StartupRegistryValueKind.String);

        public void SetValueWithKind(string valueName, string commandLine, StartupRegistryValueKind kind)
        {
            OnDuringWrite?.Invoke();
            lock (_sync)
            {
                SetCalls++;
                _values[valueName] = new StartupRegistryValueSnapshot(commandLine, kind);
            }
            OnAfterSet?.Invoke();
        }

        public void DeleteValue(string valueName)
        {
            OnDuringWrite?.Invoke();
            lock (_sync)
            {
                DeleteCalls++;
                _values.Remove(valueName);
            }
            OnAfterDelete?.Invoke();
        }
    }
}
