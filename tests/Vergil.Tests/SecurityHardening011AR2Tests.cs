using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Maintenance;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Elevated;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Privilege;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Targeted regression suite for Task 011A-R2:
/// - R-011A-03-R2: Negative IPC startup response classification (V-13, V-15)
/// - R-011A-05: Servicing capture-file sharing compatibility while detached child is actively writing (V-05)
/// </summary>
public sealed class SecurityHardening011AR2Tests
{
    private const string TestSecret = "A0B1C2D3E4F5061728394A5B6C7D8E9FA0B1C2D3E4F5061728394A5B6C7D8E9F";

    // =========================================================================
    // R-011A-03-R2 — Negative IPC startup response classification (9 scenarios)
    // =========================================================================

    [Fact]
    public void R011A03R2_01_ConfirmedFailureBeforeRequestTransmission_ReturnsNotStarted()
    {
        var exchange = new PipeExchangeResult(
            Succeeded: false,
            Response: null,
            VerifiedServerPid: 0,
            FailureStage: "pipe-connect: timed out waiting for Vergil.Elevated pipe server",
            RequestId: "req-before-tx-1",
            RequestTransmissionAttempted: false);

        PrivilegedOperationStartResult result = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintSfcScanNow,
            "req-before-tx-1",
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out bool shouldDispose);

        Assert.Equal(PrivilegedOperationStartOutcome.NotStarted, result.Outcome);
        Assert.False(result.RequestTransmissionAttempted);
        Assert.True(shouldDispose);
    }

    [Fact]
    public async Task R011A03R2_02_AuthenticatedCorrelatedPreExecutionRejection_ReturnsNotStarted()
    {
        // Use real ElevatedDiagnosticRunner with externalServicingActiveCheck = true so StartJob throws
        // PreExecutionRejectedException strictly BEFORE accepting the job or starting any process!
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-r2-preexec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var runner = new ElevatedDiagnosticRunner(
                servicingLogDirectory: tempDir,
                externalServicingActiveCheck: () => true,
                directoryProtector: new PassThroughProtector(),
                applyRestrictiveCaptureFileAcl: false);

            var handlers = new RunnerBackedHandlers(runner);
            var dispatcher = new PrivilegedRequestDispatcher(
                TestSecret,
                expectedCallerPid: Environment.ProcessId,
                handlers: handlers,
                sessionScope: ElevatedSessionScope.MaintenanceDismStartComponentCleanup,
                serverPid: Environment.ProcessId);

            PipeExchangeResult exchange = await SendThroughLivePipeDispatcherAsync(
                dispatcher,
                PrivilegedOperations.MaintDismStartComponentCleanup);

            Assert.True(exchange.Succeeded);
            Assert.NotNull(exchange.Response);
            Assert.False(exchange.Response!.Ok);
            Assert.Equal(PrivilegedExecutionDisposition.NotDispatched, exchange.Response.ExecutionDisposition);

            PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
                PrivilegedOperations.MaintDismStartComponentCleanup,
                exchange.RequestId!,
                DateTimeOffset.UtcNow,
                exchange,
                session: null,
                out bool shouldDispose);

            Assert.Equal(PrivilegedOperationStartOutcome.NotStarted, classified.Outcome);
            Assert.True(shouldDispose);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task R011A03R2_03_HandlerStartsInertOperationAndThenThrows_ReturnsIndeterminate()
    {
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Process? inertChild = null;

        try
        {
            var handlers = new CustomStartHandlers((_, _) =>
            {
                // Simulate a handler that launches an inert operation and THEN throws an exception!
                inertChild = Process.Start(new ProcessStartInfo
                {
                    FileName = pingExe,
                    Arguments = "-n 2 127.0.0.1",
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;
                throw new InvalidOperationException("Simulated fault after launching inert operation");
            });

            var dispatcher = new PrivilegedRequestDispatcher(
                TestSecret,
                expectedCallerPid: Environment.ProcessId,
                handlers: handlers,
                sessionScope: ElevatedSessionScope.MaintenanceSfcScanNow,
                serverPid: Environment.ProcessId);

            PipeExchangeResult exchange = await SendThroughLivePipeDispatcherAsync(
                dispatcher,
                PrivilegedOperations.MaintSfcScanNow);

            Assert.True(exchange.Succeeded);
            Assert.NotNull(exchange.Response);
            Assert.False(exchange.Response!.Ok);
            Assert.Equal(PrivilegedExecutionDisposition.Indeterminate, exchange.Response.ExecutionDisposition);

            PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
                PrivilegedOperations.MaintSfcScanNow,
                exchange.RequestId!,
                DateTimeOffset.UtcNow,
                exchange,
                session: null,
                out bool shouldDispose);

            Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
            Assert.True(shouldDispose);

            // Inert child must NOT have been killed; let it finish cleanly.
            Assert.NotNull(inertChild);
            Assert.True(inertChild!.WaitForExit(8000));
            Assert.Equal(0, inertChild.ExitCode);
        }
        finally
        {
            if (inertChild is not null)
            {
                try { if (!inertChild.HasExited) inertChild.Kill(); } catch { }
                inertChild.Dispose();
            }
        }
    }

    [Fact]
    public async Task R011A03R2_04_ResponseSerializationFailsAfterOperationAcceptance_ReturnsIndeterminate()
    {
        int acceptedCount = 0;
        var handlers = new CustomStartHandlers((op, _) =>
        {
            acceptedCount++;
            return new ElevatedDiagnosticJobStartPayload(
                "aaaa1111bbbb2222cccc3333dddd4444",
                op,
                IsServicingOperation: true,
                StartedAtUtc: DateTimeOffset.UtcNow,
                DetachedProcessStarted: false,
                DetachedProcessId: null);
        });

        // Deterministically inject a payload serialization failure AFTER _handlers.StartDiagnosticJob returns!
        var dispatcher = new PrivilegedRequestDispatcher(
            TestSecret,
            expectedCallerPid: Environment.ProcessId,
            handlers: handlers,
            sessionScope: ElevatedSessionScope.MaintenanceDismRestoreHealth,
            serverPid: Environment.ProcessId,
            payloadSerializer: _ => throw new JsonException("Simulated response payload serialization failure"));

        PipeExchangeResult exchange = await SendThroughLivePipeDispatcherAsync(
            dispatcher,
            PrivilegedOperations.MaintDismRestoreHealth);

        Assert.Equal(1, acceptedCount);
        Assert.True(exchange.Succeeded);
        Assert.NotNull(exchange.Response);
        Assert.False(exchange.Response!.Ok);
        Assert.Equal(PrivilegedExecutionDisposition.Indeterminate, exchange.Response.ExecutionDisposition);

        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintDismRestoreHealth,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out bool shouldDispose);

        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
        Assert.True(shouldDispose);
    }

    [Theory]
    [InlineData(PrivilegedExecutionDisposition.Unknown)]
    [InlineData(PrivilegedExecutionDisposition.Indeterminate)]
    [InlineData(PrivilegedExecutionDisposition.Accepted)]
    public void R011A03R2_05_AuthenticatedNegativeResponseWithAmbiguousDisposition_ReturnsIndeterminate_EvenIfErrorTextSaysNotStarted(
        PrivilegedExecutionDisposition disposition)
    {
        const string reqId = "req-ambig-1";
        const string op = PrivilegedOperations.MaintSfcScanNow;
        int pid = Environment.ProcessId;

        // Deliberately use free-text claiming "not started / rejected" to prove text is NEVER trusted!
        PrivilegedResponse resp = BuildSignedResponse(
            TestSecret,
            op,
            ok: false,
            requestId: reqId,
            error: "Operation rejected before execution (not started)",
            serverPid: pid,
            disposition: disposition);

        var exchange = new PipeExchangeResult(
            Succeeded: true,
            Response: resp,
            VerifiedServerPid: pid,
            FailureStage: null,
            RequestId: reqId,
            RequestTransmissionAttempted: true);

        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            op,
            reqId,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out bool shouldDispose);

        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
        Assert.True(shouldDispose);
    }

    [Fact]
    public void R011A03R2_06_NegativeResponseWithMissingOrMismatchedCorrelation_CannotEstablishNotStarted()
    {
        const string reqId = "req-corr-expected";
        const string op = PrivilegedOperations.MaintDismStartComponentCleanup;
        int pid = Environment.ProcessId;

        // Even when ExecutionDisposition == NotDispatched, missing or mismatched correlation MUST NOT return NotStarted!
        PrivilegedResponse[] badResponses =
        [
            // Missing RequestId (null)
            BuildSignedResponse(TestSecret, op, ok: false, requestId: null, error: "Rejected", serverPid: pid, disposition: PrivilegedExecutionDisposition.NotDispatched),
            // Mismatched RequestId
            BuildSignedResponse(TestSecret, op, ok: false, requestId: "req-other-999", error: "Rejected", serverPid: pid, disposition: PrivilegedExecutionDisposition.NotDispatched),
            // Unknown Operation
            BuildSignedResponse(TestSecret, "unknown", ok: false, requestId: reqId, error: "Rejected", serverPid: pid, disposition: PrivilegedExecutionDisposition.NotDispatched),
            // Mismatched Operation
            BuildSignedResponse(TestSecret, PrivilegedOperations.MaintSfcScanNow, ok: false, requestId: reqId, error: "Rejected", serverPid: pid, disposition: PrivilegedExecutionDisposition.NotDispatched),
            // Mismatched ServerPid
            BuildSignedResponse(TestSecret, op, ok: false, requestId: reqId, error: "Rejected", serverPid: pid + 100, disposition: PrivilegedExecutionDisposition.NotDispatched)
        ];

        foreach (PrivilegedResponse resp in badResponses)
        {
            var exchange = new PipeExchangeResult(
                Succeeded: true,
                Response: resp,
                VerifiedServerPid: pid,
                FailureStage: null,
                RequestId: reqId,
                RequestTransmissionAttempted: true);

            PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
                op,
                reqId,
                DateTimeOffset.UtcNow,
                exchange,
                session: null,
                out bool shouldDispose);

            Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
            Assert.True(shouldDispose);
        }
    }

    [Fact]
    public void R011A03R2_07_DuplicateRequestRejection_DoesNotEstablishNonExecutionOfOriginalRequest()
    {
        int startCalls = 0;
        var handlers = new CustomStartHandlers((op, _) =>
        {
            startCalls++;
            return new ElevatedDiagnosticJobStartPayload("1234567890abcdef1234567890abcdef", op, true, DateTimeOffset.UtcNow);
        });

        var dispatcher = new PrivilegedRequestDispatcher(
            TestSecret,
            expectedCallerPid: Environment.ProcessId,
            handlers: handlers,
            sessionScope: ElevatedSessionScope.MaintenanceSfcScanNow,
            serverPid: Environment.ProcessId);

        const string dupReqId = "dup-req-0001";
        string signedReq = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(TestSecret, PrivilegedOperations.MaintSfcScanNow, dupReqId),
            PrivilegedJson.SerializerOptions);

        // First dispatch executes once and succeeds.
        string firstRespJson = dispatcher.HandleRawMessage(signedReq, Environment.ProcessId);
        PrivilegedResponse firstResp = JsonSerializer.Deserialize<PrivilegedResponse>(firstRespJson, PrivilegedJson.DeserializerOptions)!;
        Assert.True(firstResp.Ok);
        Assert.Equal(PrivilegedExecutionDisposition.Accepted, firstResp.ExecutionDisposition);
        Assert.Equal(1, startCalls);

        // Duplicate request with the SAME RequestId is rejected (re-execution prevented),
        // AND its signed ExecutionDisposition is Indeterminate (NEVER NotDispatched)!
        string dupRespJson = dispatcher.HandleRawMessage(signedReq, Environment.ProcessId);
        PrivilegedResponse dupResp = JsonSerializer.Deserialize<PrivilegedResponse>(dupRespJson, PrivilegedJson.DeserializerOptions)!;
        Assert.False(dupResp.Ok);
        Assert.Equal(PrivilegedExecutionDisposition.Indeterminate, dupResp.ExecutionDisposition);
        Assert.Equal(1, startCalls); // Re-execution prevented!

        // Client classification of the duplicate rejection MUST be Indeterminate (never NotStarted!).
        var dupExchange = new PipeExchangeResult(
            Succeeded: true,
            Response: dupResp,
            VerifiedServerPid: Environment.ProcessId,
            FailureStage: null,
            RequestId: dupReqId,
            RequestTransmissionAttempted: true);

        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintSfcScanNow,
            dupReqId,
            DateTimeOffset.UtcNow,
            dupExchange,
            session: null,
            out _);

        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
    }

    [Fact]
    public async Task R011A03R2_08_SuccessfulAuthenticatedStartup_IsClassifiedAsStarted_AndDistinguishesJobAcceptance()
    {
        var handlers = new CustomStartHandlers((op, _) =>
            new ElevatedDiagnosticJobStartPayload(
                "00112233445566778899aabbccddeeff",
                op,
                IsServicingOperation: true,
                StartedAtUtc: DateTimeOffset.UtcNow,
                DetachedProcessStarted: false,
                DetachedProcessId: null));

        var dispatcher = new PrivilegedRequestDispatcher(
            TestSecret,
            expectedCallerPid: Environment.ProcessId,
            handlers: handlers,
            sessionScope: ElevatedSessionScope.MaintenanceDismStartComponentCleanup,
            serverPid: Environment.ProcessId);

        PipeExchangeResult exchange = await SendThroughLivePipeDispatcherAsync(
            dispatcher,
            PrivilegedOperations.MaintDismStartComponentCleanup);

        Assert.True(exchange.Succeeded);
        Assert.True(exchange.Response!.Ok);
        Assert.Equal(PrivilegedExecutionDisposition.Accepted, exchange.Response.ExecutionDisposition);

        var session = new StubScopedSession(ElevatedSessionScope.MaintenanceDismStartComponentCleanup);
        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintDismStartComponentCleanup,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: session,
            out bool shouldDispose);

        Assert.Equal(PrivilegedOperationStartOutcome.Started, classified.Outcome);
        Assert.False(shouldDispose);
        Assert.Same(session, classified.Session);
        Assert.NotNull(classified.Payload);
        Assert.Equal("00112233445566778899aabbccddeeff", classified.Payload!.JobId);
        Assert.False(classified.Payload.DetachedProcessStarted);
        Assert.Null(classified.Payload.DetachedProcessId);
    }

    [Fact]
    public async Task R011A03R2_09_IndeterminateNegativeResponse_ProducesPendingReconciliation_BlocksIncompatibleServicing_AndNoAutoRetry()
    {
        // End-to-end through real PrivilegedRequestDispatcher (serialization failure after acceptance)
        // -> ClassifyScopedMutationStartExchange -> MaintenanceService!
        var handlers = new CustomStartHandlers((op, _) =>
            new ElevatedDiagnosticJobStartPayload("abcdef1234567890abcdef1234567890", op, true, DateTimeOffset.UtcNow));

        var dispatcher = new PrivilegedRequestDispatcher(
            TestSecret,
            expectedCallerPid: Environment.ProcessId,
            handlers: handlers,
            sessionScope: ElevatedSessionScope.MaintenanceSfcScanNow,
            serverPid: Environment.ProcessId,
            payloadSerializer: _ => throw new InvalidOperationException("Simulated post-acceptance serialization error"));

        PipeExchangeResult exchange = await SendThroughLivePipeDispatcherAsync(
            dispatcher,
            PrivilegedOperations.MaintSfcScanNow);

        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintSfcScanNow,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out _);

        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);

        var elevatedClient = new SingleResultElevatedClient(classified);
        using var service = new MaintenanceService(
            elevatedClient,
            mutationAuthorizer: new AllowAllAuthorizer());

        MaintenanceExecuteResponse first = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: true));
        Assert.True(first.Started);

        await WaitForMaintenanceIdleAsync(service);

        // 1. Exactly one dispatch call (zero automatic retries!)
        Assert.Equal(1, elevatedClient.ScopedStartCalls);

        // 2. Result mapped strictly to PendingReconciliation
        MaintenanceExecutionResult latest = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.SfcScanNow];
        Assert.Equal(MaintenanceOperationStatus.PendingReconciliation, latest.Status);

        DetachedServicingReconciliationRecord rec = Assert.Single(service.GetUnresolvedDetachedOperations());
        Assert.True(rec.StartupIndeterminate);
        Assert.Equal(exchange.RequestId, rec.RequestId);

        // 3. Incompatible servicing operation blocked while pending!
        MaintenanceExecuteResponse blocked = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.DismRestoreHealth, Confirmed: true));
        Assert.False(blocked.Started);
        Assert.Contains("PendingReconciliation", blocked.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, elevatedClient.ScopedStartCalls);
    }

    // =========================================================================
    // R-011A-05 — Servicing capture-file sharing & live read regression tests
    // =========================================================================

    [Fact]
    public async Task R011A05_CaptureFileIsReadableWhileInertDetachedChildIsActivelyRunning_BlocksConcurrentWriters_AndPreservesExclusiveCreationAndPreLaunchCleanup()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-r011a05-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingExe));

        try
        {
            // 1-5. Launch a real inert child (ping.exe -n 4 127.0.0.1) using the PRODUCTION capture-file
            //      configuration (CREATE_NEW, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ, parent DELETE
            //      handle + narrowed write-only child handle + PROC_THREAD_ATTRIBUTE_HANDLE_LIST),
            //      read output BEFORE exit while verifying the child is STILL RUNNING, verify concurrent
            //      writers are blocked, verify incremental output growth, and verify final output after exit!
            bool ambientAllowsBreakaway = CanCurrentProcessBreakAwayFromAmbientJob();
            string capturePath;
            using (var detached = ambientAllowsBreakaway
                       ? ServicingProcessLauncher.StartDetached(
                           executablePath: pingExe,
                           arguments: "-n 4 127.0.0.1",
                           workingDirectory: Environment.SystemDirectory,
                           outputDirectory: tempDir,
                           jobId: "live01",
                           applyRestrictiveFileAcl: false)
                       : ServicingProcessLauncher.StartForCaptureSharingTest(
                           executablePath: pingExe,
                           arguments: "-n 4 127.0.0.1",
                           workingDirectory: Environment.SystemDirectory,
                           outputDirectory: tempDir,
                           jobId: "live01",
                           requireBreakawayFromJob: false,
                           applyRestrictiveFileAcl: false))
            {
                capturePath = detached.OutputFilePath;
                Assert.True(File.Exists(capturePath));

                // Poll for initial output BEFORE child exits!
                string liveOutputFirst = string.Empty;
                bool childStillRunningDuringFirstRead = false;
                var firstReadDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (DateTimeOffset.UtcNow < firstReadDeadline)
                {
                    string candidate = ServicingProcessLauncher.ReadBoundedCaptureFile(capturePath, isUtf16: false, maxChars: 4096);
                    if (!string.IsNullOrEmpty(candidate) && candidate.Contains("127.0.0.1", StringComparison.Ordinal))
                    {
                        childStillRunningDuringFirstRead = !detached.WaitForExit(0);
                        liveOutputFirst = candidate;
                        break;
                    }
                    await Task.Delay(50);
                }

                Assert.False(string.IsNullOrEmpty(liveOutputFirst), "Expected non-empty live capture output while child is running.");
                Assert.Contains("127.0.0.1", liveOutputFirst, StringComparison.Ordinal);
                Assert.True(childStillRunningDuringFirstRead, "Inert detached child process MUST still be running during the first successful live read!");

                // While the child is actively running, verify concurrent writer is STILL blocked by FileShareRead!
                Assert.Throws<IOException>(() =>
                {
                    using var blockedWriter = new FileStream(
                        capturePath,
                        FileMode.Open,
                        FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                });

                // Wait for subsequent output growth while child continues running (or completes cleanly).
                await Task.Delay(1200);
                string liveOutputSecond = ServicingProcessLauncher.ReadBoundedCaptureFile(capturePath, isUtf16: false, maxChars: 4096);
                Assert.True(
                    liveOutputSecond.Length >= liveOutputFirst.Length,
                    $"Expected subsequent live read ({liveOutputSecond.Length} chars) >= first read ({liveOutputFirst.Length} chars).");

                // Wait for clean child exit and verify final complete output!
                Assert.True(detached.WaitForExit(10_000), "Inert ping.exe child did not exit within 10s.");
                Assert.True(detached.TryGetExitCode(out int exitCode));
                Assert.Equal(0, exitCode);
            }

            string finalOutput = ServicingProcessLauncher.ReadBoundedCaptureFile(capturePath, isUtf16: false, maxChars: 8192);
            Assert.Contains("127.0.0.1", finalOutput, StringComparison.Ordinal);
            Assert.True(finalOutput.Length > 0);
            // Active servicing capture file MUST NOT be deleted after successful child launch/exit!
            Assert.True(File.Exists(capturePath));

            // 6. Exclusive CREATE_NEW creation rejects existing capture file without overwriting!
            string existingFile = Path.Combine(tempDir, "servicing-exist01.log");
            File.WriteAllText(existingFile, "DO-NOT-OVERWRITE");
            var existEx = Assert.Throws<InvalidOperationException>(() =>
                ServicingProcessLauncher.StartDetached(
                    executablePath: pingExe,
                    arguments: "-n 1 127.0.0.1",
                    workingDirectory: Environment.SystemDirectory,
                    outputDirectory: tempDir,
                    jobId: "exist01",
                    applyRestrictiveFileAcl: false));
            Assert.Contains("already exists", existEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("DO-NOT-OVERWRITE", File.ReadAllText(existingFile));

            // 7. Safe handle-bound cleanup on pre-launch CreateProcessW failure:
            //    Pass a non-existent executable so CreateFileW + DuplicateHandle + PROC_THREAD_ATTRIBUTE_HANDLE_LIST
            //    all succeed, CreateProcessW fails with ERROR_FILE_NOT_FOUND, and the pre-created empty capture file
            //    is unlinked by handle (SetFileInformationByHandle / FileDispositionInfo)!
            string missingExe = Path.Combine(Environment.SystemDirectory, $"vergil-nonexistent-{Guid.NewGuid():N}.exe");
            string failedCapturePath = Path.Combine(tempDir, "servicing-failclean01.log");
            Assert.ThrowsAny<Exception>(() =>
                ServicingProcessLauncher.StartForCaptureSharingTest(
                    executablePath: missingExe,
                    arguments: string.Empty,
                    workingDirectory: Environment.SystemDirectory,
                    outputDirectory: tempDir,
                    jobId: "failclean01",
                    requireBreakawayFromJob: ambientAllowsBreakaway,
                    applyRestrictiveFileAcl: false));
            Assert.False(File.Exists(failedCapturePath), "Pre-created capture file must be cleaned up by handle when CreateProcessW fails.");

            // 8. When ambient test runner denies breakaway, verify production StartDetached STILL fails closed
            //    AND cleans up its pre-created capture file by handle!
            if (!ambientAllowsBreakaway)
            {
                string breakawayFailCapture = Path.Combine(tempDir, "servicing-brkfail01.log");
                var brkEx = Assert.Throws<InvalidOperationException>(() =>
                    ServicingProcessLauncher.StartDetached(
                        executablePath: pingExe,
                        arguments: "-n 1 127.0.0.1",
                        workingDirectory: Environment.SystemDirectory,
                        outputDirectory: tempDir,
                        jobId: "brkfail01",
                        applyRestrictiveFileAcl: false));
                Assert.Contains("CREATE_BREAKAWAY_FROM_JOB", brkEx.Message, StringComparison.Ordinal);
                Assert.False(File.Exists(breakawayFailCapture), "Pre-created capture file must be cleaned up when breakaway is denied.");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static bool CanCurrentProcessBreakAwayFromAmbientJob()
    {
        if (!IsProcessInJob(Process.GetCurrentProcess().Handle, IntPtr.Zero, out bool inJob) || !inJob)
        {
            return true;
        }
        if (QueryInformationJobObject(
                IntPtr.Zero,
                9,
                out JobObjectExtendedLimitInformation info,
                System.Runtime.InteropServices.Marshal.SizeOf<JobObjectExtendedLimitInformation>(),
                out _))
        {
            return (info.BasicLimitInformation.LimitFlags & 0x00000800u /* JOB_OBJECT_LIMIT_BREAKAWAY_OK */) != 0;
        }
        return false;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(IntPtr hProcess, IntPtr hJob, out bool result);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr hJob, int infoClass, out JobObjectExtendedLimitInformation info, int cbInfo, out uint returnLength);

    // =========================================================================
    // Helpers & Test Doubles
    // =========================================================================

    private static async Task<PipeExchangeResult> SendThroughLivePipeDispatcherAsync(
        PrivilegedRequestDispatcher dispatcher,
        string operation)
    {
        var userSid = WindowsIdentity.GetCurrent().User!;
        var verifier = new WindowsPipeServerIdentityVerifier(
            expectedServerImagePath: Environment.ProcessPath,
            allowedOwnerSids: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userSid.Value },
            rejectSameProcessAsServer: false);

        string pipeName = $"vergil-elevated-r2-{Guid.NewGuid():N}";
        Task serverTask = Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync();
            IpcFrameReadResult frame = await PrivilegedIpcFraming.ReadFrameAsync(s, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(3));
            if (frame.Status != IpcFrameReadStatus.Ok || frame.Payload is null) return;
            string responseJson = dispatcher.HandleRawMessage(frame.Payload, Environment.ProcessId);
            await PrivilegedIpcFraming.WriteFrameAsync(s, responseJson, PrivilegedIpcFraming.MaxResponseBytes, TimeSpan.FromSeconds(3));
            await Task.Delay(80);
        });

        PipeExchangeResult exchange = await ElevatedPipeTransport.SendRequestAsync(
            pipeName,
            TestSecret,
            operation,
            verifier,
            readTimeout: TimeSpan.FromSeconds(3));

        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
        return exchange;
    }

    private static PrivilegedResponse BuildSignedResponse(
        string secret,
        string operation,
        bool ok,
        string? requestId,
        string? error = null,
        string? payloadJson = null,
        int? serverPid = null,
        PrivilegedExecutionDisposition disposition = PrivilegedExecutionDisposition.Unknown)
    {
        int pid = serverPid ?? Environment.ProcessId;
        string proof = PrivilegedIpcAuthenticator.ComputeResponseProof(
            secret, operation, ok, requestId, error, payloadJson, pid, disposition);
        return new PrivilegedResponse(operation, ok, requestId, error, payloadJson, pid, proof, disposition);
    }

    private static async Task WaitForMaintenanceIdleAsync(IMaintenanceService service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && service.GetStateSnapshot().Progress.IsRunning)
        {
            await Task.Delay(25);
        }
        Assert.False(service.GetStateSnapshot().Progress.IsRunning);
    }

    private sealed class PassThroughProtector : IServicingOutputDirectoryProtector
    {
        public VerifiedServicingDirectory EnsureAndValidateProtectedDirectory(string directory)
        {
            Directory.CreateDirectory(directory);
            return new VerifiedServicingDirectory(Path.GetFullPath(directory), 1, 1);
        }
    }

    private sealed class RunnerBackedHandlers(ElevatedDiagnosticRunner runner) : IElevatedOperationHandlers
    {
        public HelperCapabilitiesPayload GetCapabilities() => new(true, false, null, false, PrivilegedOperations.AllowedOperations.ToList());
        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans) =>
            new(DateTimeOffset.UtcNow, false, null, null, null, null, null, [], [], [], []);
        public DefenderStatus GetDefenderStatus() =>
            new(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal", true, true, true, true, true, null, null, null, null, [], "Fixture", true);
        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter) =>
            runner.StartJob(operation, volumeLetter);
        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) => runner.PollJob(jobId);
        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) => runner.CancelJob(jobId);
        public void RequestShutdown() { }
    }

    private sealed class CustomStartHandlers(Func<string, string?, ElevatedDiagnosticJobStartPayload> onStart) : IElevatedOperationHandlers
    {
        public HelperCapabilitiesPayload GetCapabilities() => new(true, false, null, false, PrivilegedOperations.AllowedOperations.ToList());
        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans) =>
            new(DateTimeOffset.UtcNow, false, null, null, null, null, null, [], [], [], []);
        public DefenderStatus GetDefenderStatus() =>
            new(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal", true, true, true, true, true, null, null, null, null, [], "Fixture", true);
        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter) =>
            onStart(operation, volumeLetter);
        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) =>
            new(jobId, PrivilegedOperations.MaintSfcScanNow, false, false, true, null, null, null, 10);
        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) =>
            new(jobId, false, true, "Deferred");
        public void RequestShutdown() { }
    }

    private sealed class StubScopedSession(ElevatedSessionScope scope) : IElevatedScopedOperationSession
    {
        public ElevatedSessionScope Scope => scope;
        public bool TryPollJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            payload = null;
            error = "Stub";
            return false;
        }
        public bool TryCancelJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            payload = new(jobId, false, true, "Deferred");
            error = null;
            return true;
        }
        public void Dispose() { }
    }

    private sealed class AllowAllAuthorizer : IPrivilegedMutationAuthorizer
    {
        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences) => true;
    }

    private sealed class SingleResultElevatedClient(PrivilegedOperationStartResult result) : IElevatedDiagnosticsClient
    {
        public int ScopedStartCalls { get; private set; }
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Not used"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            payload = null;
            error = "Not used";
            return false;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            payload = null;
            error = "Not used";
            return false;
        }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            payload = null;
            error = "Not used";
            return false;
        }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation)
        {
            ScopedStartCalls++;
            return result;
        }
    }
}
