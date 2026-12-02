using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Maintenance;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Settings;
using Vergil.Desktop.Services;
using Vergil.Elevated;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Settings;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Targeted regression tests for TASK 011B-R2:
/// - R-011B-01-R2: Bounded servicing evidence search completeness &amp; uniqueness guarantees
/// - R-011B-03-R2a: Actual retained bounded control queue on repeated clear cancellation
/// - R-011B-03-R2b: Flush coalescing per-caller cancellation isolation &amp; monotonic ordering
/// - R-011B-05-R2: Startup registry value-kind verification during compensation
/// </summary>
public sealed class FinalCorrections011BR2Tests : IDisposable
{
    private const string TrustedOrigin = "https://app.vergil.local/index.html";
    private readonly string _tempDir;

    public FinalCorrections011BR2Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vergil-011br2-{Guid.NewGuid():N}");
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

    private string CreateDbPath(string name) => Path.Combine(_tempDir, name);

    // =========================================================================
    // R-011B-01-R2 — Incomplete Evidence Search Cannot Establish Uniqueness
    // =========================================================================

    [Fact]
    public void R011B01R2_CompleteBoundedSearchSingleMatch_MultipleMatchesWithinLimit_AndDirectJobIdLookup()
    {
        string dir = Path.Combine(_tempDir, "r2-ev-complete");
        Directory.CreateDirectory(dir);
        var protector = new PermissiveDirProtector(dir);

        // Create exactly 6 valid evidence files (hitting maxEvidenceFilesToScan = 6 completely with ZERO unexamined files).
        string targetJobId = MakeHexJobId(1);
        WriteEvidence(dir, targetJobId, "req-unique-6", PrivilegedOperations.MaintSfcScanNow, exitCode: 0);
        for (int i = 2; i <= 6; i++)
        {
            WriteEvidence(dir, MakeHexJobId(i), $"req-other-{i}", PrivilegedOperations.MaintSfcScanNow, exitCode: 0);
        }

        using var runner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: dir,
            externalServicingActiveCheck: () => false,
            directoryProtector: protector,
            applyRestrictiveCaptureFileAcl: false,
            maxEvidenceFilesToScan: 6,
            maxEvidenceEntriesToInspect: 16);

        // 1. Complete bounded search with exactly one matching record -> succeeds!
        ElevatedServicingEvidencePayload unique = runner.QueryServicingEvidence(
            PrivilegedOperations.MaintSfcScanNow, "req-unique-6", jobId: null);
        Assert.True(unique.Found);
        Assert.False(unique.Ambiguous);
        Assert.Equal(targetJobId, unique.JobId);

        // 2. Multiple matching records within the search limit -> rejected as ambiguous!
        WriteEvidence(dir, MakeHexJobId(2), "req-unique-6", PrivilegedOperations.MaintSfcScanNow, exitCode: 0);
        ElevatedServicingEvidencePayload multiple = runner.QueryServicingEvidence(
            PrivilegedOperations.MaintSfcScanNow, "req-unique-6", jobId: null);
        Assert.False(multiple.Found);
        Assert.True(multiple.Ambiguous);

        // 3. Direct lookup using a valid JobId works even when total files exceed scan limit!
        for (int i = 7; i <= 15; i++)
        {
            WriteEvidence(dir, MakeHexJobId(i), $"req-extra-{i}", PrivilegedOperations.MaintSfcScanNow, exitCode: 0);
        }
        ElevatedServicingEvidencePayload direct = runner.QueryServicingEvidence(
            PrivilegedOperations.MaintSfcScanNow, "req-extra-15", jobId: MakeHexJobId(15));
        Assert.True(direct.Found);
        Assert.False(direct.Ambiguous);
        Assert.Equal(MakeHexJobId(15), direct.JobId);
    }

    [Fact]
    public void R011B01R2_IncompleteSearchBeyondLimit_SecondMatchBeyondLimit_AndExcessiveMalformedNames_NeverClaimUniqueness()
    {
        // Case A: Single matching record followed by additional valid candidates beyond maxEvidenceFilesToScan (4).
        string dirA = Path.Combine(_tempDir, "r2-ev-beyond");
        Directory.CreateDirectory(dirA);
        WriteEvidence(dirA, MakeHexJobId(1), "req-first-match", PrivilegedOperations.MaintSfcScanNow, exitCode: 0);
        for (int i = 2; i <= 7; i++)
        {
            WriteEvidence(dirA, MakeHexJobId(i), $"req-unrelated-{i}", PrivilegedOperations.MaintSfcScanNow, exitCode: 0);
        }

        using var runnerA = new ElevatedDiagnosticRunner(
            servicingLogDirectory: dirA,
            externalServicingActiveCheck: () => false,
            directoryProtector: new PermissiveDirProtector(dirA),
            applyRestrictiveCaptureFileAcl: false,
            maxEvidenceFilesToScan: 4,
            maxEvidenceEntriesToInspect: 32);

        ElevatedServicingEvidencePayload incompleteA = runnerA.QueryServicingEvidence(
            PrivilegedOperations.MaintSfcScanNow, "req-first-match", jobId: null);
        Assert.False(incompleteA.Found);
        Assert.True(incompleteA.Ambiguous);
        Assert.Contains("bounded limit", incompleteA.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Verify MaintenanceService preserves PendingReconciliation when search is incomplete!
        string dbPath = CreateDbPath("r2-ev-incomplete.db");
        using var store = new SqlitePersistenceStore(dbPath);
        DurableServicingOperationRecord unknownJobRec = MakeServicingRecord(
            "inst-incomplete-ev", "req-first-match", ServicingReconciliationState.DispatchedUncertain,
            isResolved: false, dispatchedAtUtc: DateTimeOffset.UtcNow, jobId: null);
        Assert.True(store.SaveServicingOperationDurable(unknownJobRec).Succeeded);

        var directClient = new DirectRunnerEvidenceClient(runnerA);
        using MaintenanceService svc = DesktopHostComposition.CreateProductionMaintenanceService(
            directClient, null, store, null, new AlwaysAllowAuthorizer(),
            new ServicingOperationCoordinator(store));
        Assert.Single(svc.GetUnresolvedDetachedOperations());
        Assert.Single(store.QueryUnresolvedServicingOperations());

        // Case B: Matching record within limit + second matching record beyond limit -> MUST NOT return first match!
        WriteEvidence(dirA, MakeHexJobId(7), "req-first-match", PrivilegedOperations.MaintSfcScanNow, exitCode: 0);
        ElevatedServicingEvidencePayload secondBeyond = runnerA.QueryServicingEvidence(
            PrivilegedOperations.MaintSfcScanNow, "req-first-match", jobId: null);
        Assert.False(secondBeyond.Found);

        // Case C: Excessive malformed candidate filenames exceeding maxEvidenceEntriesToInspect (10) -> bounded & rejects uniqueness!
        string dirC = Path.Combine(_tempDir, "r2-ev-malformed");
        Directory.CreateDirectory(dirC);
        WriteEvidence(dirC, MakeHexJobId(1), "req-among-malformed", PrivilegedOperations.MaintSfcScanNow, exitCode: 0);
        for (int i = 0; i < 20; i++)
        {
            File.WriteAllText(Path.Combine(dirC, $"servicing-evidence-not-a-valid-hex-{i}.json"), "{}");
        }

        using var runnerC = new ElevatedDiagnosticRunner(
            servicingLogDirectory: dirC,
            externalServicingActiveCheck: () => false,
            directoryProtector: new PermissiveDirProtector(dirC),
            applyRestrictiveCaptureFileAcl: false,
            maxEvidenceFilesToScan: 10,
            maxEvidenceEntriesToInspect: 10);

        ElevatedServicingEvidencePayload malformedOverflow = runnerC.QueryServicingEvidence(
            PrivilegedOperations.MaintSfcScanNow, "req-among-malformed", jobId: null);
        Assert.False(malformedOverflow.Found);
        Assert.Contains("bounded limit", malformedOverflow.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Direct lookup with valid JobId still succeeds cleanly even amidst excessive malformed files!
        ElevatedServicingEvidencePayload directAmidMalformed = runnerC.QueryServicingEvidence(
            PrivilegedOperations.MaintSfcScanNow, "req-among-malformed", jobId: MakeHexJobId(1));
        Assert.True(directAmidMalformed.Found);
        Assert.Equal(MakeHexJobId(1), directAmidMalformed.JobId);
    }

    // =========================================================================
    // R-011B-03-R2a — Actual Bounded Control Queue Under Stalled Writer
    // =========================================================================

    [Fact]
    public async Task R011B03R2a_RepeatedSubmitAndCancelUnderStalledWriter_KeepsActualRetainedQueueBounded_AndNeverExecutesCancelledClears()
    {
        string dbPath = CreateDbPath("r2-bounded-clear-cancel.db");
        using var stallWriter = new ManualResetEventSlim(false);
        using var writerStalled = new ManualResetEventSlim(false);
        int blockOnce = 1;

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90,
            telemetryQueueCapacity: 8,
            reliableQueueCapacity: 16,
            controlQueueCapacity: 4,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref blockOnce, 0) == 1)
                {
                    writerStalled.Set();
                    stallWriter.Wait(TimeSpan.FromSeconds(10));
                }
            });

        // Seed records and stall the writer on the first activity write.
        Assert.True(store.TryRecordEvent(MakeEvent("SEED_SURVIVOR_1")).Succeeded);
        Assert.True(writerStalled.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(store.TryRecordEvent(MakeEvent("SEED_SURVIVOR_2")).Succeeded);

        // Repeatedly submit and cancel 25 clear requests while the writer is completely stalled!
        for (int i = 0; i < 25; i++)
        {
            ClearDataResult res = store.ClearActivityLog(timeout: TimeSpan.FromMilliseconds(25));
            Assert.False(res.Cleared);
            Assert.Equal(ClearOperationState.CancelledBeforeExecution, res.State);

            // Inspect ACTUAL retained linked-list count, admission counter, AND semaphore signal count!
            var diag = store.GetControlQueueDiagnosticsForTesting();
            Assert.Equal(0, diag.RetainedControlQueueCount);
            Assert.Equal(0, diag.PendingBoundedControlCount);
            Assert.True(diag.WorkSignalCount <= 1, $"Work signal count grew unexpectedly: {diag.WorkSignalCount}");
        }

        // Now fill the 4 actual bounded control slots with active durable writes -> 5th MUST be rejected, proving capacity is enforced cleanly.
        Task<PersistenceWriteResult>[] active = Enumerable.Range(0, 4)
            .Select(i => store.SaveServicingOperationDurableAsync(MakeServicingRecord(
                $"inst-cap-{i}", $"req-cap-{i}", ServicingReconciliationState.IntentPersisted, isResolved: false)))
            .ToArray();

        var fullDiag = store.GetControlQueueDiagnosticsForTesting();
        Assert.Equal(4, fullDiag.RetainedControlQueueCount);
        Assert.Equal(4, fullDiag.PendingBoundedControlCount);

        ClearDataResult rejected = store.ClearActivityLog(timeout: TimeSpan.FromMilliseconds(50));
        Assert.Equal(ClearOperationState.RejectedBeforeAdmission, rejected.State);

        // Release writer -> all 4 durable writes commit, NONE of the 25 cancelled clears execute, and both seeded events survive!
        stallWriter.Set();
        PersistenceWriteResult[] activeRes = await Task.WhenAll(active);
        Assert.All(activeRes, r => Assert.True(r.Succeeded));
        PersistenceFlushResult flushAfterRejection = await store.TryFlushAsync();
        Assert.False(flushAfterRejection.Succeeded); // Reflects the deliberate RejectedBeforeAdmission failure above.

        var emptyDiag = store.GetControlQueueDiagnosticsForTesting();
        Assert.Equal(0, emptyDiag.RetainedControlQueueCount);
        Assert.Equal(0, emptyDiag.PendingBoundedControlCount);

        ActivityLogPageResult page = store.QueryActivityEvents(new ActivityLogQuery(Range: "24h", PageSize: 20));
        Assert.Contains(page.Items, e => e.Title == "SEED_SURVIVOR_1");
        Assert.Contains(page.Items, e => e.Title == "SEED_SURVIVOR_2");

        // All reliable work drained cleanly on shutdown without timeout.
        PersistenceShutdownResult shutdown = await store.ShutdownAsync(TimeSpan.FromSeconds(5));
        Assert.False(shutdown.TimedOut);
        Assert.Equal(0, shutdown.UnflushedReliableCount);
    }

    // =========================================================================
    // R-011B-03-R2b — Flush Coalescing Correctness & Isolation
    // =========================================================================

    [Fact]
    public async Task R011B03R2b_CoalescedFlushes_IsolatePerCallerCancellation_AndPropagateFailureToAllNonCancelledCallers()
    {
        // Part A: Coalesced flushes at saturation — cancelling one caller MUST NOT cancel sibling callers,
        // and no caller receives premature acknowledgement before writes commit!
        string dbA = CreateDbPath("r2-flush-coalesce-ok.db");
        using var gateA = new ManualResetEventSlim(false);
        using var enteredA = new ManualResetEventSlim(false);
        int blockA = 1;
        int committedCountA = 0;

        using (var storeA = new SqlitePersistenceStore(
            dbA, 7, 90, 8, 32, controlQueueCapacity: 4,
            beforeOperationHook: op =>
            {
                if (op == "write:activity")
                {
                    if (Interlocked.Exchange(ref blockA, 0) == 1)
                    {
                        enteredA.Set();
                        gateA.Wait(TimeSpan.FromSeconds(5));
                    }
                    Interlocked.Increment(ref committedCountA);
                }
            }))
        {
            Assert.True(storeA.TryRecordEvent(MakeEvent("W0")).Succeeded);
            Assert.True(enteredA.Wait(TimeSpan.FromSeconds(5)));

            // Enqueue 4 distinct flushes separated by writes so _pendingFlushCount hits _controlQueueCapacity (4).
            var flushes = new List<Task<PersistenceFlushResult>>();
            for (int i = 1; i <= 4; i++)
            {
                Assert.True(storeA.TryRecordEvent(MakeEvent($"W{i}")).Succeeded);
                flushes.Add(storeA.TryFlushAsync());
            }

            // Now submit write W5 and 3 MORE flushes that coalesce onto the tail flush barrier!
            Assert.True(storeA.TryRecordEvent(MakeEvent("W5")).Succeeded);
            using var cancelCaller1 = new CancellationTokenSource();
            Task<PersistenceFlushResult> coalescedCancel = storeA.TryFlushAsync(cancelCaller1.Token);
            Task<PersistenceFlushResult> coalescedKeep1 = storeA.TryFlushAsync();
            Assert.True(storeA.TryRecordEvent(MakeEvent("W6")).Succeeded);
            Task<PersistenceFlushResult> coalescedKeep2 = storeA.TryFlushAsync();

            var diag = storeA.GetControlQueueDiagnosticsForTesting();
            Assert.Equal(4, diag.PendingFlushCount); // Proves actual coalescing occurred!

            // Cancel caller 1 BEFORE writer unblocks -> MUST cancel ONLY coalescedCancel!
            cancelCaller1.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coalescedCancel);

            // Sibling callers MUST NOT be cancelled or completed prematurely!
            Assert.False(coalescedKeep1.IsCompleted);
            Assert.False(coalescedKeep2.IsCompleted);

            gateA.Set();
            PersistenceFlushResult[] all = await Task.WhenAll(flushes.Concat([coalescedKeep1, coalescedKeep2]));
            Assert.All(all, r => Assert.True(r.Succeeded));
            Assert.Equal(7, Volatile.Read(ref committedCountA)); // W0..W6 all committed before coalescedKeep2 resolved!
        }

        // Part B: Writer failure reaches ALL non-cancelled callers sharing a coalesced flush barrier!
        string dbB = CreateDbPath("r2-flush-coalesce-fail.db");
        using var gateB = new ManualResetEventSlim(false);
        using var enteredB = new ManualResetEventSlim(false);
        int stepB = 0;

        using (var storeB = new SqlitePersistenceStore(
            dbB, 7, 90, 8, 32, controlQueueCapacity: 4,
            beforeOperationHook: op =>
            {
                if (op == "write:activity")
                {
                    int n = Interlocked.Increment(ref stepB);
                    if (n == 1)
                    {
                        enteredB.Set();
                        gateB.Wait(TimeSpan.FromSeconds(5));
                    }
                    else if (n == 2)
                    {
                        throw new IOException("Simulated writer failure for shared flush");
                    }
                }
            }))
        {
            Assert.True(storeB.TryRecordEvent(MakeEvent("B0")).Succeeded);
            Assert.True(enteredB.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(storeB.TryRecordEvent(MakeEvent("B1_FAILS")).Succeeded);

            // Both callers coalesce on identical barrier; cancel one, keep two!
            using var cancelOne = new CancellationTokenSource();
            Task<PersistenceFlushResult> c1 = storeB.TryFlushAsync(cancelOne.Token);
            Task<PersistenceFlushResult> k1 = storeB.TryFlushAsync();
            Task<PersistenceFlushResult> k2 = storeB.TryFlushAsync();

            Assert.Equal(1, storeB.GetControlQueueDiagnosticsForTesting().PendingFlushCount);
            cancelOne.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c1);

            gateB.Set();
            PersistenceFlushResult r1 = await k1.WaitAsync(TimeSpan.FromSeconds(5));
            PersistenceFlushResult r2 = await k2.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(r1.Succeeded);
            Assert.False(r2.Succeeded);
            Assert.Contains("Simulated writer failure", r1.Error ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("Simulated writer failure", r2.Error ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task R011B03R2b_InterleavedFlushWriteClearAndDurableServicing_PreservesMonotonicOrderWithoutInversion()
    {
        string dbPath = CreateDbPath("r2-flush-interleaved.db");
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        int blockFirst = 1;
        var executionOrder = new ConcurrentQueue<string>();

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90, 8, 32, controlQueueCapacity: 4,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref blockFirst, 0) == 1)
                {
                    entered.Set();
                    gate.Wait(TimeSpan.FromSeconds(5));
                }
                executionOrder.Enqueue(op);
            });

        // Hold writer on first write.
        Assert.True(store.TryRecordEvent(MakeEvent("PRE_CLEAR_0")).Succeeded);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        // Fill 3 of 4 flush slots BEFORE the clear so postFlush1 occupies the 4th (final) flush slot
        // after Clear + DurableWrite, and postFlush2 exercises saturation tail coalescing at capacity (4).
        var preClearFlushes = new List<Task<PersistenceFlushResult>>();
        for (int i = 1; i <= 3; i++)
        {
            Assert.True(store.TryRecordEvent(MakeEvent($"PRE_CLEAR_{i}")).Succeeded);
            preClearFlushes.Add(store.TryFlushAsync());
        }

        // Interleave a ClearActivity on a background thread (blocks waiting for writer), then a post-clear write,
        // a durable servicing write, and TWO post-clear flushes reaching flush saturation!
        Task<ClearDataResult> clearTask = Task.Run(() => store.ClearActivityLog(TimeSpan.FromSeconds(10)));
        // Wait until ClearActivity is admitted into _controlQueue.
        var swWait = System.Diagnostics.Stopwatch.StartNew();
        while (store.GetControlQueueDiagnosticsForTesting().PendingBoundedControlCount < 1 && swWait.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(10);
        }
        Assert.Equal(1, store.GetControlQueueDiagnosticsForTesting().PendingBoundedControlCount);

        Assert.True(store.TryRecordEvent(MakeEvent("POST_CLEAR_SURVIVOR")).Succeeded);
        Task<PersistenceWriteResult> durableTask = store.SaveServicingOperationDurableAsync(MakeServicingRecord(
            "inst-interleaved", "req-interleaved", ServicingReconciliationState.IntentPersisted, isResolved: false));

        // Tail flushes submitted AFTER Clear + Post-Clear Write + Durable Write MUST NOT invert into preClearFlushes!
        Task<PersistenceFlushResult> postFlush1 = store.TryFlushAsync();
        Assert.True(store.TryRecordEvent(MakeEvent("POST_CLEAR_SURVIVOR_2")).Succeeded);
        Task<PersistenceFlushResult> postFlush2 = store.TryFlushAsync(); // Coalesces into postFlush1 at tail (capacity 4)!
        Assert.Equal(4, store.GetControlQueueDiagnosticsForTesting().PendingFlushCount);

        // Release writer and verify strict monotonic execution & results!
        gate.Set();

        PersistenceFlushResult[] preRes = await Task.WhenAll(preClearFlushes);
        Assert.All(preRes, r => Assert.True(r.Succeeded));

        ClearDataResult clearRes = await clearTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(clearRes.Cleared);
        Assert.Equal(ClearOperationState.Committed, clearRes.State);

        PersistenceWriteResult durRes = await durableTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(durRes.Succeeded);

        PersistenceFlushResult pf1 = await postFlush1.WaitAsync(TimeSpan.FromSeconds(5));
        PersistenceFlushResult pf2 = await postFlush2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(pf1.Succeeded);
        Assert.True(pf2.Succeeded);

        // Verify post-clear writes survived, pre-clear writes did NOT resurrect, and durable record committed!
        ActivityLogPageResult page = store.QueryActivityEvents(new ActivityLogQuery(Range: "24h", PageSize: 50));
        Assert.DoesNotContain(page.Items, e => e.Title.StartsWith("PRE_CLEAR_", StringComparison.Ordinal));
        Assert.Contains(page.Items, e => e.Title == "POST_CLEAR_SURVIVOR");
        Assert.Contains(page.Items, e => e.Title == "POST_CLEAR_SURVIVOR_2");
        Assert.Single(store.QueryUnresolvedServicingOperations());
    }

    // =========================================================================
    // R-011B-03-R3 — Hard Upper Bound on Retained Flush Barriers
    // =========================================================================

    [Fact]
    public async Task R011B03R3_FlushCapacityHardBound_RepeatedClearFlushCancelUnderStalledWriter_NeverExceedsBoundAndAllowsShutdown()
    {
        const int controlCapacity = 4;
        const int iterations = 120;

        // Part A: Saturate flush capacity (4), then repeat >= 100 times:
        // enqueue Clear -> submit Flush behind Clear -> assert explicit rejection -> cancel Clear before execution.
        string dbPath = CreateDbPath("r3-flush-hard-bound.db");
        using var stallWriter = new ManualResetEventSlim(false);
        using var writerStalled = new ManualResetEventSlim(false);
        int stallNextWrite = 0;

        using (var store = new SqlitePersistenceStore(
            dbPath, 7, 90, 8, 64, controlQueueCapacity: controlCapacity,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref stallNextWrite, 0) == 1)
                {
                    writerStalled.Set();
                    stallWriter.Wait(TimeSpan.FromSeconds(15));
                }
            }))
        {
            // Seed activity records that must survive all cancelled clear attempts.
            Assert.True(store.TryRecordEvent(MakeEvent("R3_SEED_1")).Succeeded);
            Assert.True(store.TryRecordEvent(MakeEvent("R3_SEED_2")).Succeeded);
            Assert.True((await store.TryFlushAsync()).Succeeded);

            // Stall writer on the next write.
            Volatile.Write(ref stallNextWrite, 1);
            Assert.True(store.TryRecordEvent(MakeEvent("R3_BLOCKER")).Succeeded);
            Assert.True(writerStalled.Wait(TimeSpan.FromSeconds(5)));

            // Saturate flush capacity with 4 distinct flush barriers.
            var admittedFlushes = new List<Task<PersistenceFlushResult>>(controlCapacity);
            for (int i = 1; i <= controlCapacity; i++)
            {
                Assert.True(store.TryRecordEvent(MakeEvent($"R3_FLUSH_BARRIER_{i}")).Succeeded);
                admittedFlushes.Add(store.TryFlushAsync());
            }

            var satDiag = store.GetControlQueueDiagnosticsForTesting();
            Assert.Equal(controlCapacity, satDiag.PendingFlushCount);
            Assert.Equal(controlCapacity, satDiag.RetainedControlQueueCount);
            Assert.Equal(0, satDiag.PendingBoundedControlCount);

            // Repeat >= 100 cycles of: Enqueue Clear -> Submit Flush (rejected) -> Cancel Clear (physically unlinked).
            for (int iter = 0; iter < iterations; iter++)
            {
                using var clearCts = new CancellationTokenSource();
                Task<ClearDataResult> clearTask = Task.Run(() =>
                    store.ClearActivityLog(TimeSpan.FromSeconds(10), clearCts.Token));

                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (store.GetControlQueueDiagnosticsForTesting().PendingBoundedControlCount < 1
                    && sw.Elapsed < TimeSpan.FromSeconds(3))
                {
                    await Task.Yield();
                }

                var duringClearDiag = store.GetControlQueueDiagnosticsForTesting();
                Assert.Equal(1, duringClearDiag.PendingBoundedControlCount);
                Assert.Equal(controlCapacity, duringClearDiag.PendingFlushCount);
                Assert.Equal(controlCapacity + 1, duringClearDiag.RetainedControlQueueCount);

                // Tail is ClearActivity while _pendingFlushCount == controlCapacity:
                // safe coalescing is impossible, so flush admission MUST fail explicitly without enqueuing!
                PersistenceFlushResult rejected = await store.TryFlushAsync();
                Assert.False(rejected.Succeeded);
                Assert.Contains("saturated", rejected.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                if (iter == 0)
                {
                    await Assert.ThrowsAsync<PersistenceOperationException>(() => store.FlushAsync());
                }

                var afterRejectDiag = store.GetControlQueueDiagnosticsForTesting();
                Assert.Equal(controlCapacity, afterRejectDiag.PendingFlushCount);
                Assert.Equal(1, afterRejectDiag.PendingBoundedControlCount);
                Assert.Equal(controlCapacity + 1, afterRejectDiag.RetainedControlQueueCount);
                Assert.True(afterRejectDiag.WorkSignalCount <= 1);

                // Cancel queued Clear before execution and verify physical removal + strict bound.
                clearCts.Cancel();
                ClearDataResult clearRes = await clearTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(clearRes.Cleared);
                Assert.Equal(ClearOperationState.CancelledBeforeExecution, clearRes.State);

                var afterCancelDiag = store.GetControlQueueDiagnosticsForTesting();
                Assert.Equal(controlCapacity, afterCancelDiag.PendingFlushCount);
                Assert.Equal(0, afterCancelDiag.PendingBoundedControlCount);
                Assert.Equal(controlCapacity, afterCancelDiag.RetainedControlQueueCount);
                Assert.True(afterCancelDiag.RetainedControlQueueCount <= 2 * controlCapacity);
                Assert.True(afterCancelDiag.WorkSignalCount <= 1, $"WorkSignalCount exceeded binary bound: {afterCancelDiag.WorkSignalCount}");
            }

            // Release stalled writer: all 4 admitted flush barriers MUST complete cleanly.
            stallWriter.Set();

            PersistenceFlushResult[] admittedResults = await Task.WhenAll(admittedFlushes);
            Assert.All(admittedResults, r => Assert.True(r.Succeeded));

            var drainedDiag = store.GetControlQueueDiagnosticsForTesting();
            Assert.Equal(0, drainedDiag.RetainedControlQueueCount);
            Assert.Equal(0, drainedDiag.PendingFlushCount);
            Assert.Equal(0, drainedDiag.PendingBoundedControlCount);

            // Verify NONE of the 120 cancelled Clear requests executed (seeded events survived).
            ActivityLogPageResult page = store.QueryActivityEvents(new ActivityLogQuery(Range: "24h", PageSize: 50));
            Assert.Contains(page.Items, e => e.Title == "R3_SEED_1");
            Assert.Contains(page.Items, e => e.Title == "R3_SEED_2");
            Assert.Contains(page.Items, e => e.Title == "R3_FLUSH_BARRIER_4");

            // Verify capacity is fully recovered after drain.
            Assert.True(store.TryRecordEvent(MakeEvent("R3_POST_DRAIN")).Succeeded);
            Assert.True((await store.TryFlushAsync()).Succeeded);

            ClearDataResult realClear = store.ClearActivityLog(TimeSpan.FromSeconds(5));
            Assert.True(realClear.Cleared);
            Assert.Equal(ClearOperationState.Committed, realClear.State);

            PersistenceShutdownResult shutdownA = await store.ShutdownAsync(TimeSpan.FromSeconds(5));
            Assert.True(shutdownA.CleanShutdown);
        }

        // Part B: Shutdown remains admissible independently of BOTH flush AND bounded-control saturation,
        // reaching the exact documented maximum retained size of 2 * controlQueueCapacity + 1 (= 9).
        string dbPathB = CreateDbPath("r3-flush-shutdown-under-saturation.db");
        using var stallB = new ManualResetEventSlim(false);
        using var enteredB = new ManualResetEventSlim(false);
        int blockB = 1;

        using (var storeB = new SqlitePersistenceStore(
            dbPathB, 7, 90, 8, 64, controlQueueCapacity: controlCapacity,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref blockB, 0) == 1)
                {
                    enteredB.Set();
                    stallB.Wait(TimeSpan.FromSeconds(10));
                }
            }))
        {
            Assert.True(storeB.TryRecordEvent(MakeEvent("R3_B_BLOCKER")).Succeeded);
            Assert.True(enteredB.Wait(TimeSpan.FromSeconds(5)));

            // Saturate all 4 flush slots.
            var flushesB = new List<Task<PersistenceFlushResult>>(controlCapacity);
            for (int i = 1; i <= controlCapacity; i++)
            {
                Assert.True(storeB.TryRecordEvent(MakeEvent($"R3_B_F_{i}")).Succeeded);
                flushesB.Add(storeB.TryFlushAsync());
            }

            // Saturate all 4 bounded non-flush control slots.
            Task<PersistenceWriteResult>[] durableWritesB = Enumerable.Range(1, controlCapacity)
                .Select(i => storeB.SaveServicingOperationDurableAsync(MakeServicingRecord(
                    $"inst-r3-{i}", $"req-r3-{i}", ServicingReconciliationState.IntentPersisted, isResolved: false)))
                .ToArray();

            var fullSatDiag = storeB.GetControlQueueDiagnosticsForTesting();
            Assert.Equal(controlCapacity, fullSatDiag.PendingFlushCount);
            Assert.Equal(controlCapacity, fullSatDiag.PendingBoundedControlCount);
            Assert.Equal(2 * controlCapacity, fullSatDiag.RetainedControlQueueCount);

            // Another flush behind the saturated control queue MUST be rejected explicitly.
            PersistenceFlushResult rejectedB = await storeB.TryFlushAsync();
            Assert.False(rejectedB.Succeeded);
            Assert.Equal(2 * controlCapacity, storeB.GetControlQueueDiagnosticsForTesting().RetainedControlQueueCount);

            // Shutdown MUST still be admitted into the reserved +1 slot (total retained == 2 * 4 + 1 == 9).
            Task<PersistenceShutdownResult> shutdownTaskB = storeB.ShutdownAsync(TimeSpan.FromSeconds(10));

            var swShut = System.Diagnostics.Stopwatch.StartNew();
            while (storeB.GetControlQueueDiagnosticsForTesting().RetainedControlQueueCount < (2 * controlCapacity) + 1
                && swShut.Elapsed < TimeSpan.FromSeconds(3))
            {
                await Task.Yield();
            }

            var withShutdownDiag = storeB.GetControlQueueDiagnosticsForTesting();
            Assert.Equal((2 * controlCapacity) + 1, withShutdownDiag.RetainedControlQueueCount);
            Assert.True(withShutdownDiag.WorkSignalCount <= 1);

            // Release writer -> all admitted flushes, durable writes, and shutdown complete cleanly.
            stallB.Set();

            PersistenceFlushResult[] flushResultsB = await Task.WhenAll(flushesB);
            Assert.All(flushResultsB, r => Assert.True(r.Succeeded));

            PersistenceWriteResult[] durableResultsB = await Task.WhenAll(durableWritesB);
            Assert.All(durableResultsB, r => Assert.True(r.Succeeded));

            PersistenceShutdownResult shutdownB = await shutdownTaskB.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(shutdownB.CleanShutdown);
            Assert.False(shutdownB.TimedOut);
            Assert.Equal(0, shutdownB.UnflushedReliableCount);
        }
    }

    // =========================================================================
    // R-011B-05-R2 — Registry Value-Kind Comparison During Compensation
    // =========================================================================

    [Fact]
    public void R011B05R2_CompensationDetectsSameStringWithChangedValueKind_AndRestoresOriginalStringAndKindWhenUnchanged()
    {
        const string installRoot = @"C:\Program Files\VERGIL";
        const string exePath = @"C:\Program Files\VERGIL\Vergil.Desktop.exe";

        var backend = new KindAwareMemoryBackend();
        var registrar = new WindowsStartupRegistrar(
            currentExecutablePath: exePath,
            registryBackend: backend,
            approvedInstallRoots: [installRoot],
            fileExists: _ => true,
            containsReparsePoint: _ => false);

        string ownedBase = WindowsStartupRegistrar.BuildOwnedCommandLine(exePath, startMinimized: false);
        string ownedMinimized = WindowsStartupRegistrar.BuildOwnedCommandLine(exePath, startMinimized: true);

        // Case 1: Enable writes REG_SZ (String). External actor changes ONLY value kind to REG_EXPAND_SZ
        // while keeping the EXACT same string text -> Compensate MUST detect the kind change and refuse overwrite!
        StartupRegistrationUpdateResult applyRes = registrar.Apply(enable: true, startMinimized: false);
        Assert.True(applyRes.Succeeded);
        Assert.True(applyRes.FinalStateVerified);
        Assert.Equal(StartupRegistryValueKind.String, applyRes.AppliedValueKind);
        Assert.Equal(ownedBase, applyRes.AppliedRegistryValue);

        // Simulate external modification: SAME string, DIFFERENT kind (String -> ExpandString)!
        backend.Force("VERGIL", ownedBase, StartupRegistryValueKind.ExpandString);

        StartupRegistrationCompensationResult refused = registrar.Compensate(
            expectedCurrentValue: applyRes.AppliedRegistryValue,
            expectedCurrentValueKind: applyRes.AppliedValueKind,
            valueToRestore: applyRes.PreviousRegistryValue,
            valueToRestoreKind: applyRes.PreviousValueKind);

        Assert.False(refused.Compensated);
        Assert.True(refused.SkippedDueToConcurrentModification);
        Assert.False(refused.FinalStateVerified);
        Assert.Contains("value type changed independently", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        // External ExpandString entry MUST remain untouched!
        Assert.Equal(StartupRegistryValueKind.ExpandString, backend.GetValueWithKind("VERGIL").Kind);
        Assert.Equal(ownedBase, backend.GetValueWithKind("VERGIL").StringValue);

        // Also verify end-to-end through WebViewHostSecurity.HandleUpdateSettings when settings.Save fails
        // after an external String->ExpandString kind flip!
        backend.Force("VERGIL", null, StartupRegistryValueKind.None);
        var failingSettings = new MutatingBeforeFailSettingsStore(
            AppSettings.Default with { StartWithWindows = false },
            onBeforeThrow: () =>
            {
                // Flip the applied REG_SZ entry to REG_EXPAND_SZ with the exact same string before Save throws!
                string? applied = backend.GetValue("VERGIL");
                if (applied is not null)
                {
                    backend.Force("VERGIL", applied, StartupRegistryValueKind.ExpandString);
                }
            });

        var sec = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            settingsStore: failingSettings,
            startupRegistrar: registrar);

        string respJson = sec.HandleWebMessage(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"startWithWindows":true},"requestId":"r2-kind-comp"}""");
        using var doc = JsonDocument.Parse(respJson);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("value type changed independently", doc.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(StartupRegistryValueKind.ExpandString, backend.GetValueWithKind("VERGIL").Kind);

        // Case 2: Legitimate compensation where BOTH string AND kind match -> restores original string AND original kind!
        backend.Force("VERGIL", ownedBase, StartupRegistryValueKind.ExpandString);
        StartupRegistrationUpdateResult updateToMin = registrar.Apply(enable: true, startMinimized: true);
        Assert.True(updateToMin.Succeeded);
        Assert.Equal(ownedMinimized, updateToMin.AppliedRegistryValue);
        Assert.Equal(StartupRegistryValueKind.String, updateToMin.AppliedValueKind);
        Assert.Equal(ownedBase, updateToMin.PreviousRegistryValue);
        Assert.Equal(StartupRegistryValueKind.ExpandString, updateToMin.PreviousValueKind);

        StartupRegistrationCompensationResult restored = registrar.Compensate(
            expectedCurrentValue: updateToMin.AppliedRegistryValue,
            expectedCurrentValueKind: updateToMin.AppliedValueKind,
            valueToRestore: updateToMin.PreviousRegistryValue,
            valueToRestoreKind: updateToMin.PreviousValueKind);

        Assert.True(restored.Compensated);
        Assert.False(restored.SkippedDueToConcurrentModification);
        Assert.True(restored.FinalStateVerified);
        Assert.Equal(ownedBase, backend.GetValueWithKind("VERGIL").StringValue);
        Assert.Equal(StartupRegistryValueKind.ExpandString, backend.GetValueWithKind("VERGIL").Kind);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string MakeHexJobId(int n) => n.ToString("x32");

    private static void WriteEvidence(string dir, string jobId, string reqId, string op, int exitCode)
    {
        var rec = new ElevatedDiagnosticRunner.WorkerServicingEvidenceRecord(
            JobId: jobId,
            RequestId: reqId,
            Operation: op,
            State: "Completed",
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            ProcessId: 4000,
            ProcessCreationTime100ns: 133900000000000000L,
            ProcessCreationTimeUtc: DateTimeOffset.UtcNow,
            CaptureFileName: $"servicing-{jobId}.log",
            CaptureFileVolumeSerial: 1,
            CaptureFileIndex: 2,
            ExitCode: exitCode,
            StdOutExcerpt: "Windows Resource Protection did not find any integrity violations.",
            Error: null);
        File.WriteAllBytes(
            Path.Combine(dir, $"servicing-evidence-{jobId}.json"),
            JsonSerializer.SerializeToUtf8Bytes(rec, PrivilegedJson.SerializerOptions));
    }

    private static ActivityEventCreateRequest MakeEvent(string title) =>
        new(ActivityCategory.System, ActivitySeverity.Info, "test:011br2", title, "Desc", ActivityResult.Success);

    private static DurableServicingOperationRecord MakeServicingRecord(
        string instanceId,
        string requestId,
        ServicingReconciliationState state,
        bool isResolved,
        DateTimeOffset? dispatchedAtUtc = null,
        string? jobId = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new DurableServicingOperationRecord(
            OperationInstanceId: instanceId,
            RequestId: requestId,
            OperationId: MaintenanceOperationIds.SfcScanNow,
            PrivilegedOperation: PrivilegedOperations.MaintSfcScanNow,
            DisplayName: "System File Repair (SFC /scannow)",
            CreatedAtUtc: now,
            DispatchedAtUtc: dispatchedAtUtc,
            UpdatedAtUtc: now,
            JobId: jobId,
            ProcessId: null,
            ProcessCreationTime100ns: null,
            ProcessCreationTimeUtc: null,
            ExpectedExecutableName: "sfc.exe",
            CaptureFileReference: null,
            CaptureFileVolumeSerial: null,
            CaptureFileIndex: null,
            ReconciliationState: state,
            IsResolved: isResolved,
            TerminalStatus: null,
            ExitCode: null,
            TerminalEvidence: null,
            Reason: "Test");
    }

    private sealed class PermissiveDirProtector(string dir) : IServicingOutputDirectoryProtector
    {
        public VerifiedServicingDirectory EnsureAndValidateProtectedDirectory(string directory)
        {
            Directory.CreateDirectory(dir);
            var fs = new Win32ServicingDirectoryFileSystem();
            DirectoryHandleInspectionResult insp = fs.InspectDirectoryHandle(dir);
            return new VerifiedServicingDirectory(insp.CanonicalPath ?? Path.GetFullPath(dir), insp.VolumeSerialNumber, insp.FileIndex);
        }
    }

    private sealed class AlwaysAllowAuthorizer : IPrivilegedMutationAuthorizer
    {
        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences) => true;
    }

    private sealed class DirectRunnerEvidenceClient(ElevatedDiagnosticRunner runner) : IElevatedDiagnosticsClient
    {
        public bool IsElevatedHelperConnected => true;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = null; return true; }
        public bool TryQueryServicingEvidence(string targetOperation, string targetRequestId, string? jobId, out ElevatedServicingEvidencePayload? payload, out string? error)
        {
            payload = runner.QueryServicingEvidence(targetOperation, targetRequestId, jobId);
            error = payload.RejectionReason;
            return true;
        }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) => throw new InvalidOperationException("Not allowed");
    }

    private sealed class KindAwareMemoryBackend : IStartupRunKeyBackend
    {
        private readonly Dictionary<string, StartupRegistryValueSnapshot> _values = new(StringComparer.OrdinalIgnoreCase);

        public void Force(string name, string? value, StartupRegistryValueKind kind)
        {
            if (value is null || kind == StartupRegistryValueKind.None)
            {
                _values.Remove(name);
            }
            else
            {
                _values[name] = new StartupRegistryValueSnapshot(value, kind);
            }
        }

        public string? GetValue(string valueName) => GetValueWithKind(valueName).StringValue;

        public StartupRegistryValueSnapshot GetValueWithKind(string valueName) =>
            _values.TryGetValue(valueName, out var snap)
                ? snap
                : new StartupRegistryValueSnapshot(null, StartupRegistryValueKind.None);

        public void SetValue(string valueName, string commandLine) =>
            SetValueWithKind(valueName, commandLine, StartupRegistryValueKind.String);

        public void SetValueWithKind(string valueName, string commandLine, StartupRegistryValueKind kind) =>
            _values[valueName] = new StartupRegistryValueSnapshot(commandLine, kind);

        public void DeleteValue(string valueName) => _values.Remove(valueName);
    }

    private sealed class MutatingBeforeFailSettingsStore(AppSettings current, Action onBeforeThrow) : IAppSettingsStore
    {
        public string SettingsPath => "memory://settings.json";
        public bool RecoveredFromCorruption => false;
        public string? RecoveryWarning => null;
        public AppSettings GetCurrent() => current;
        public AppSettings Save(AppSettings settings)
        {
            onBeforeThrow();
            throw new IOException("Simulated settings.json write failure");
        }
    }
}
