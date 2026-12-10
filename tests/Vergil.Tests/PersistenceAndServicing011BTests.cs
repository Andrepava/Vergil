using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Telemetry;
using Vergil.Infrastructure.Diagnostics;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Persistence;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Reproducible regression suite for Task 011B P1 findings:
/// - V-12: Reliable SQLite persistence, segregated queues, ordered clear/flush/shutdown, and schema v5->v6 migration.
/// - V-15: Durable servicing operation intent, restart reconciliation across all 7 interruption boundaries,
///         real Win32 PID+CreationTime inspection with inert processes, and concurrency-safe cross-service blocking.
/// </summary>
public sealed class PersistenceAndServicing011BTests : IDisposable
{
    private readonly string _tempDir;

    public PersistenceAndServicing011BTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vergil-011b-ps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private string CreateDbPath(string name) => Path.Combine(_tempDir, name);

    // =========================================================================
    // V-12 — Reliable SQLite Persistence & Ordered Control Operations
    // =========================================================================

    [Fact]
    public async Task V12_SaturatedTelemetryQueue_DropsOldestObservably_WithoutEvictingActivityOrOperationResults()
    {
        string dbPath = CreateDbPath("v12-sat-tel.db");
        using var writerGate = new ManualResetEventSlim(false);
        using var firstWriteEntered = new ManualResetEventSlim(false);
        int blockedOnce = 0;

        using var store = new SqlitePersistenceStore(
            dbPath,
            telemetryRetentionDays: 7,
            activityRetentionDays: 90,
            telemetryQueueCapacity: 8,
            reliableQueueCapacity: 256,
            controlQueueCapacity: 64,
            beforeOperationHook: op =>
            {
                if (op == "write:telemetry" && Interlocked.Exchange(ref blockedOnce, 1) == 0)
                {
                    firstWriteEntered.Set();
                    writerGate.Wait(TimeSpan.FromSeconds(5));
                }
            });

        DateTimeOffset t0 = DateTimeOffset.UtcNow;

        // First telemetry batch stalls writer so subsequent enqueues saturate the 8-slot telemetry queue.
        store.EnqueueTelemetryBatch(t0, [MakeSample(t0, 10)]);
        Assert.True(firstWriteEntered.Wait(TimeSpan.FromSeconds(5)));

        // Flood 40 telemetry batches into an 8-slot telemetry queue -> must drop oldest observably.
        for (int i = 1; i <= 40; i++)
        {
            DateTimeOffset ts = t0.AddSeconds(i);
            store.EnqueueTelemetryBatch(ts, [MakeSample(ts, 20 + i)]);
        }

        // Enqueue activity events AND diagnostic/maintenance/security operation results during saturation!
        for (int i = 0; i < 15; i++)
        {
            PersistenceWriteResult evRes = store.TryRecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.Maintenance,
                ActivitySeverity.Info,
                $"test:reliable:{i}",
                $"Reliable Event #{i}",
                "Must never be evicted by telemetry saturation.",
                ActivityResult.Success,
                TimestampUtc: t0.AddSeconds(i)));
            Assert.True(evRes.Succeeded, evRes.Error);
        }

        Assert.True(store.TryRecordDiagnosticResult(MakeDiagnosticResult("diag-sat-1", t0)).Succeeded);
        Assert.True(store.TryRecordMaintenanceResult(MakeMaintenanceResult("maint-sat-1", t0)).Succeeded);
        Assert.True(store.TryRecordSecurityUpdateResult(MakeSecurityResult("sec-sat-1", t0)).Succeeded);

        // Release stalled writer and flush.
        writerGate.Set();
        await store.FlushAsync();

        // Telemetry loss must be explicitly observable.
        Assert.True(store.DroppedTelemetryBatchCount >= 32, $"Expected >=32 dropped telemetry batches, got {store.DroppedTelemetryBatchCount}.");
        Assert.True(store.DroppedTelemetrySampleCount >= 32);
        StorageStatistics stats = store.GetStorageStatistics();
        Assert.Equal(store.DroppedTelemetryBatchCount, stats.DroppedTelemetryBatchCount);
        Assert.Equal(store.DroppedTelemetrySampleCount, stats.DroppedTelemetrySampleCount);

        // Zero eviction of activity events or operation results!
        ActivityLogPageResult events = store.QueryActivityEvents(new ActivityLogQuery(Range: "24h", PageSize: 50));
        Assert.Equal(15, events.TotalCount);
        Assert.Single(store.QueryRecentDiagnosticResults(10));
        Assert.Single(store.QueryRecentMaintenanceResults(10));
        Assert.Single(store.QueryRecentSecurityUpdateResults(10));
    }

    [Fact]
    public async Task V12_FlushRequest_WhileTelemetryQueueIsSaturated_NeverDroppedAndCompletesAccurately()
    {
        string dbPath = CreateDbPath("v12-flush-sat.db");
        using var writerGate = new ManualResetEventSlim(false);
        using var stalled = new ManualResetEventSlim(false);
        int blockOnce = 0;

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90,
            telemetryQueueCapacity: 4,
            reliableQueueCapacity: 128,
            controlQueueCapacity: 64,
            beforeOperationHook: op =>
            {
                if (op == "write:telemetry" && Interlocked.Exchange(ref blockOnce, 1) == 0)
                {
                    stalled.Set();
                    writerGate.Wait(TimeSpan.FromSeconds(5));
                }
            });

        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        store.EnqueueTelemetryBatch(t0, [MakeSample(t0, 1)]);
        Assert.True(stalled.Wait(TimeSpan.FromSeconds(5)));

        // Saturate telemetry, enqueue reliable record, enqueue flush, THEN saturate telemetry again AFTER flush!
        for (int i = 1; i <= 20; i++)
        {
            store.EnqueueTelemetryBatch(t0.AddSeconds(i), [MakeSample(t0.AddSeconds(i), i)]);
        }

        store.RecordEvent(new ActivityEventCreateRequest(
            ActivityCategory.System, ActivitySeverity.Info, "test:beforeFlush", "Before Flush", "Committed before flush.", ActivityResult.Success));

        Task<PersistenceFlushResult> flushTask = store.TryFlushAsync();

        for (int i = 21; i <= 40; i++)
        {
            store.EnqueueTelemetryBatch(t0.AddSeconds(i), [MakeSample(t0.AddSeconds(i), i)]);
        }

        writerGate.Set();
        PersistenceFlushResult flushResult = await flushTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(flushResult.Succeeded, flushResult.Error);
        Assert.Equal(0, flushResult.FailedWriteCount);

        ActivityLogPageResult page = store.QueryActivityEvents(new ActivityLogQuery(Keyword: "Before Flush", Range: "24h"));
        Assert.Equal(1, page.TotalCount);
    }

    [Fact]
    public async Task V12_WriterFailureWhileFlushIsPending_SurfacesFailureToCaller()
    {
        string dbPath = CreateDbPath("v12-writer-fail.db");
        using var stallGate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        int failNextActivity = 1;

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90,
            telemetryQueueCapacity: 16,
            reliableQueueCapacity: 64,
            controlQueueCapacity: 32,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref failNextActivity, 0) == 1)
                {
                    entered.Set();
                    stallGate.Wait(TimeSpan.FromSeconds(5));
                    throw new SqliteException("Simulated SQLITE_BUSY / disk I/O error", 5);
                }
            });

        store.RecordEvent(new ActivityEventCreateRequest(
            ActivityCategory.System, ActivitySeverity.Info, "test:fail", "Will Fail", "Injected failure", ActivityResult.Info));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        // Issue flush while the failing write is actively in flight / pending!
        Task flushTask = store.FlushAsync();
        stallGate.Set();

        PersistenceOperationException ex = await Assert.ThrowsAsync<PersistenceOperationException>(() => flushTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("SQLITE_BUSY", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(store.FailedWriteCount >= 1);

        // Subsequent healthy write & flush succeeds cleanly after transient failure clears.
        store.RecordEvent(new ActivityEventCreateRequest(
            ActivityCategory.System, ActivitySeverity.Info, "test:ok", "Recovered", "Write succeeds", ActivityResult.Success));
        await store.FlushAsync();
        Assert.True(store.IsHealthy);
    }

    [Fact]
    public async Task V12_ConcurrentWritesAndClearRequests_PreventPreClearResurrection_AndPreservePostClearRecords()
    {
        string dbPath = CreateDbPath("v12-clear-order.db");
        using var stallGate = new ManualResetEventSlim(false);
        using var stalled = new ManualResetEventSlim(false);
        int stallOnce = 1;

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90,
            telemetryQueueCapacity: 64,
            reliableQueueCapacity: 128,
            controlQueueCapacity: 64,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref stallOnce, 0) == 1)
                {
                    stalled.Set();
                    stallGate.Wait(TimeSpan.FromSeconds(5));
                }
            });

        DateTimeOffset t0 = DateTimeOffset.UtcNow;

        // Stall writer on first activity event.
        store.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "pre:act:0", "PRE_CLEAR_ACT_0", "Pre-clear", ActivityResult.Info, TimestampUtc: t0));
        Assert.True(stalled.Wait(TimeSpan.FromSeconds(5)));

        // Queue pre-clear activity events and pre-clear telemetry batches while writer is stalled.
        for (int i = 1; i <= 5; i++)
        {
            store.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, $"pre:act:{i}", $"PRE_CLEAR_ACT_{i}", "Pre-clear", ActivityResult.Info, TimestampUtc: t0.AddSeconds(i)));
            store.EnqueueTelemetryBatch(t0.AddSeconds(i), [MakeSample(t0.AddSeconds(i), 10 + i)]);
        }

        // Start ClearActivityLog and ClearTelemetryHistory concurrently on background tasks.
        Task<ClearDataResult> clearActTask = Task.Run(() => store.ClearActivityLog());
        Task<ClearDataResult> clearTelTask = Task.Run(() => store.ClearTelemetryHistory());

        // Give the clear requests a brief moment to enqueue their sequence barriers before post-clear writes.
        await Task.Delay(80);

        // Queue genuinely NEW post-clear activity & telemetry records AFTER the clear boundaries!
        store.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "post:act:1", "POST_CLEAR_ACT_1", "Post-clear", ActivityResult.Success, TimestampUtc: t0.AddMinutes(1)));
        store.EnqueueTelemetryBatch(t0.AddMinutes(1), [MakeSample(t0.AddMinutes(1), 99.5)]);

        // Unblock writer and wait for clears + flush.
        stallGate.Set();
        ClearDataResult clearActRes = await clearActTask.WaitAsync(TimeSpan.FromSeconds(5));
        ClearDataResult clearTelRes = await clearTelTask.WaitAsync(TimeSpan.FromSeconds(5));
        await store.FlushAsync();

        Assert.True(clearActRes.Cleared, clearActRes.Message);
        Assert.True(clearTelRes.Cleared, clearTelRes.Message);

        // Verify ZERO pre-clear activity records resurrected, while POST_CLEAR_ACT_1 remains valid!
        ActivityLogPageResult allEvents = store.QueryActivityEvents(new ActivityLogQuery(Range: "all", PageSize: 100));
        Assert.DoesNotContain(allEvents.Items, e => e.Title.StartsWith("PRE_CLEAR_ACT_", StringComparison.Ordinal));
        Assert.Contains(allEvents.Items, e => e.Title == "POST_CLEAR_ACT_1");

        // Verify ZERO pre-clear telemetry resurrected, while post-clear 99.5 sample remains valid!
        StorageStatistics stats = store.GetStorageStatistics();
        Assert.Equal(1, stats.TelemetrySampleCount);
        TelemetryHistoryResponse hist = store.QueryPersistedHistory("1h", t0.AddMinutes(2));
        Assert.Equal(99.5, hist.Stats["memory:utilization"].Max);
    }

    [Fact]
    public async Task V12_BoundedShutdownWithPendingWork_ReportsUncleanWhenStalledOrFailed_AndCleanWhenDrained()
    {
        // Case A: Stalled writer exceeds shutdown timeout -> bounded return, CleanShutdown == false, TimedOut == true!
        string stalledDbPath = CreateDbPath("v12-shutdown-stalled.db");
        using var unblockStall = new ManualResetEventSlim(false);
        using var enteredStall = new ManualResetEventSlim(false);

        var stalledStore = new SqlitePersistenceStore(
            stalledDbPath, 7, 90, 16, 64, 32,
            beforeOperationHook: op =>
            {
                if (op == "write:activity")
                {
                    enteredStall.Set();
                    unblockStall.Wait(TimeSpan.FromSeconds(10));
                }
            });

        try
        {
            stalledStore.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "s1", "Stall 1", "Blocks writer", ActivityResult.Info));
            Assert.True(enteredStall.Wait(TimeSpan.FromSeconds(5)));
            stalledStore.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "s2", "Pending 2", "Stuck in queue", ActivityResult.Info));

            var sw = Stopwatch.StartNew();
            PersistenceShutdownResult shutdownRes = await stalledStore.ShutdownAsync(TimeSpan.FromMilliseconds(250));
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown should be bounded, took {sw.Elapsed}.");
            Assert.False(shutdownRes.CleanShutdown);
            Assert.True(shutdownRes.TimedOut);
            Assert.True(shutdownRes.UnflushedReliableCount >= 1);
            Assert.Equal(shutdownRes, stalledStore.LastShutdownResult);
        }
        finally
        {
            unblockStall.Set();
            stalledStore.Dispose();
        }

        // Case B: Reliable write fails -> shutdown MUST NOT report clean shutdown!
        string failedDbPath = CreateDbPath("v12-shutdown-failed.db");
        using (var failedStore = new SqlitePersistenceStore(
            failedDbPath, 7, 90, 16, 64, 32,
            beforeOperationHook: op =>
            {
                if (op == "write:activity") throw new IOException("Simulated storage write failure");
            }))
        {
            failedStore.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "f1", "Fail 1", "Fails on write", ActivityResult.Info));
            PersistenceShutdownResult res = await failedStore.ShutdownAsync(TimeSpan.FromSeconds(2));
            Assert.False(res.CleanShutdown);
            Assert.False(res.TimedOut);
            Assert.True(res.FailedWriteCount >= 1);
        }

        // Case C: Healthy pending writes drain cleanly within timeout -> CleanShutdown == true and survive reopen!
        string healthyDbPath = CreateDbPath("v12-shutdown-clean.db");
        using (var cleanStore = new SqlitePersistenceStore(healthyDbPath))
        {
            cleanStore.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "c1", "Clean 1", "Drained on shutdown", ActivityResult.Success));
            PersistenceShutdownResult res = await cleanStore.ShutdownAsync(TimeSpan.FromSeconds(2));
            Assert.True(res.CleanShutdown, res.Error);
            Assert.False(res.TimedOut);
            Assert.Equal(0, res.FailedWriteCount);
            Assert.Equal(0, res.UnflushedReliableCount);
        }

        using (var reopened = new SqlitePersistenceStore(healthyDbPath))
        {
            ActivityLogPageResult page = reopened.QueryActivityEvents(new ActivityLogQuery(Keyword: "Clean 1", Range: "24h"));
            Assert.Equal(1, page.TotalCount);
        }
    }

    [Fact]
    public async Task V12_FailedCriticalPersistence_IsObservable_AndAcknowledgedDurableRecordsSurviveReopen()
    {
        // Part 1: Failed critical write is explicitly observed by caller.
        string failDbPath = CreateDbPath("v12-crit-fail.db");
        using (var failStore = new SqlitePersistenceStore(
            failDbPath, 7, 90, 16, 64, 32,
            beforeOperationHook: op =>
            {
                if (op == "write:servicing") throw new SqliteException("Simulated read-only DB", 8);
            }))
        {
            DurableServicingOperationRecord rec = MakeServicingRecord("inst-fail-1", "req-fail-1", ServicingReconciliationState.IntentPersisted, isResolved: false);
            PersistenceWriteResult res = await failStore.SaveServicingOperationDurableAsync(rec);
            Assert.False(res.Succeeded);
            Assert.Contains("read-only DB", res.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(failStore.QueryUnresolvedServicingOperations());
        }

        // Part 2: Acknowledged durable record is confirmed after closing and reopening SQLite!
        string goodDbPath = CreateDbPath("v12-crit-good.db");
        DurableServicingOperationRecord durableRec = MakeServicingRecord(
            "inst-good-1",
            "req-good-1",
            ServicingReconciliationState.RunningDetached,
            isResolved: false,
            jobId: "aaaa1111bbbb2222cccc3333dddd4444",
            pid: 42424,
            creationTime100ns: 133700000000000000L);

        using (var store1 = new SqlitePersistenceStore(goodDbPath))
        {
            PersistenceWriteResult ack = await store1.SaveServicingOperationDurableAsync(durableRec);
            Assert.True(ack.Succeeded, ack.Error);
        }

        using (var store2 = new SqlitePersistenceStore(goodDbPath))
        {
            IReadOnlyList<DurableServicingOperationRecord> loaded = store2.QueryUnresolvedServicingOperations();
            DurableServicingOperationRecord item = Assert.Single(loaded);
            Assert.Equal("inst-good-1", item.OperationInstanceId);
            Assert.Equal("req-good-1", item.RequestId);
            Assert.Equal("aaaa1111bbbb2222cccc3333dddd4444", item.JobId);
            Assert.Equal(42424, item.ProcessId);
            Assert.Equal(133700000000000000L, item.ProcessCreationTime100ns);
            Assert.Equal(ServicingReconciliationState.RunningDetached, item.ReconciliationState);
        }
    }

    [Fact]
    public async Task V12_ReliableQueueSaturation_RejectsIncomingWithoutEvictingEarlierRecords()
    {
        string dbPath = CreateDbPath("v12-rel-sat.db");
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        int blockOnce = 1;

        using var store = new SqlitePersistenceStore(
            dbPath, 7, 90,
            telemetryQueueCapacity: 8,
            reliableQueueCapacity: 3,
            controlQueueCapacity: 16,
            beforeOperationHook: op =>
            {
                if (op == "write:activity" && Interlocked.Exchange(ref blockOnce, 0) == 1)
                {
                    entered.Set();
                    gate.Wait(TimeSpan.FromSeconds(5));
                }
            });

        // 1st enters writer and blocks; next 3 fill the 3-slot reliable queue; 5th MUST be rejected without evicting earlier records.
        Assert.True(store.TryRecordEvent(MakeEvent("KEEP_0")).Succeeded);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(store.TryRecordEvent(MakeEvent("KEEP_1")).Succeeded);
        Assert.True(store.TryRecordEvent(MakeEvent("KEEP_2")).Succeeded);
        Assert.True(store.TryRecordEvent(MakeEvent("KEEP_3")).Succeeded);

        PersistenceWriteResult rejected = store.TryRecordEvent(MakeEvent("REJECT_4"));
        Assert.False(rejected.Succeeded);
        Assert.True(rejected.QueueFull);

        gate.Set();
        // Flush notices the rejected write failure.
        PersistenceFlushResult flushRes = await store.TryFlushAsync();
        Assert.False(flushRes.Succeeded);

        ActivityLogPageResult page = store.QueryActivityEvents(new ActivityLogQuery(Range: "24h", PageSize: 20));
        Assert.Equal(4, page.TotalCount);
        Assert.Contains(page.Items, e => e.Title == "KEEP_0");
        Assert.Contains(page.Items, e => e.Title == "KEEP_1");
        Assert.Contains(page.Items, e => e.Title == "KEEP_2");
        Assert.Contains(page.Items, e => e.Title == "KEEP_3");
        Assert.DoesNotContain(page.Items, e => e.Title == "REJECT_4");
    }

    [Fact]
    public void V12_SchemaMigration_FromV5ToV6_IsNonDestructive_AndPreservesExistingData()
    {
        string dbPath = CreateDbPath("v12-mig-v5-v6.db");
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Build an authentic schema v5 database manually.
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL, description TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES (1, '2026-11-30T00:00:00Z', 'v1');
                INSERT INTO schema_migrations VALUES (2, '2026-11-30T00:00:00Z', 'v2');
                INSERT INTO schema_migrations VALUES (3, '2026-11-30T00:00:00Z', 'v3');
                INSERT INTO schema_migrations VALUES (4, '2026-11-30T00:00:00Z', 'v4');
                INSERT INTO schema_migrations VALUES (5, '2026-11-30T00:00:00Z', 'v5');
                CREATE TABLE telemetry_sample_ticks (timestamp_ms INTEGER PRIMARY KEY, timestamp_utc TEXT NOT NULL);
                CREATE TABLE telemetry_samples (id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, timestamp_ms INTEGER NOT NULL, hardware_id TEXT NOT NULL, hardware_name TEXT NOT NULL, hardware_role TEXT NOT NULL, sensor_id TEXT NOT NULL, metric_type TEXT NOT NULL, value REAL NOT NULL, unit TEXT NOT NULL, data_source TEXT NOT NULL);
                CREATE TABLE activity_events (id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, timestamp_ms INTEGER NOT NULL, category TEXT NOT NULL, severity TEXT NOT NULL, event_type TEXT NOT NULL, title TEXT NOT NULL, description TEXT NOT NULL, result TEXT NOT NULL, details TEXT NULL);
                CREATE TABLE diagnostic_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, run_group_id TEXT NOT NULL, check_id TEXT NOT NULL, domain TEXT NOT NULL, display_name TEXT NOT NULL, status TEXT NOT NULL, started_at_utc TEXT NOT NULL, completed_at_utc TEXT NOT NULL, completed_at_ms INTEGER NOT NULL, duration_ms INTEGER NOT NULL, used_elevation INTEGER NOT NULL, exit_code INTEGER NULL, data_source TEXT NOT NULL, summary TEXT NOT NULL, findings_json TEXT NOT NULL, raw_output_excerpt TEXT NULL, report_file_path TEXT NULL);
                CREATE TABLE maintenance_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, operation_id TEXT NOT NULL, category TEXT NOT NULL, display_name TEXT NOT NULL, status TEXT NOT NULL, started_at_utc TEXT NOT NULL, completed_at_utc TEXT NOT NULL, completed_at_ms INTEGER NOT NULL, duration_ms INTEGER NOT NULL, used_elevation INTEGER NOT NULL, exit_code INTEGER NULL, deleted_file_count INTEGER NOT NULL, deleted_bytes INTEGER NOT NULL, skipped_count INTEGER NOT NULL, failed_count INTEGER NOT NULL, restart_recommended INTEGER NOT NULL, data_source TEXT NOT NULL, summary TEXT NOT NULL, details_json TEXT NOT NULL, raw_output_excerpt TEXT NULL);
                CREATE TABLE security_update_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, operation_kind TEXT NOT NULL, target_id TEXT NOT NULL, display_name TEXT NOT NULL, status TEXT NOT NULL, started_at_utc TEXT NOT NULL, completed_at_utc TEXT NOT NULL, completed_at_ms INTEGER NOT NULL, duration_ms INTEGER NOT NULL, used_elevation INTEGER NOT NULL, exit_code INTEGER NULL, installed_version_before TEXT NULL, target_version TEXT NULL, installed_version_after TEXT NULL, restart_required INTEGER NOT NULL, data_source TEXT NOT NULL, summary TEXT NOT NULL, details_json TEXT NOT NULL, raw_output_excerpt TEXT NULL);
                CREATE TABLE notifications (id INTEGER PRIMARY KEY AUTOINCREMENT, notification_key TEXT NOT NULL, title_key TEXT NOT NULL, message_key TEXT NOT NULL, parameters_json TEXT NOT NULL, category TEXT NOT NULL, severity TEXT NOT NULL, title TEXT NOT NULL, message TEXT NOT NULL, created_at_utc TEXT NOT NULL, created_at_ms INTEGER NOT NULL, is_read INTEGER NOT NULL DEFAULT 0, is_dismissed INTEGER NOT NULL DEFAULT 0);
                """;
            cmd.ExecuteNonQuery();

            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO activity_events (timestamp_utc,timestamp_ms,category,severity,event_type,title,description,result)
                VALUES (@ts,@ms,'System','Info','legacy:v5','Legacy V5 Event','Must survive migration','Success');
                INSERT INTO maintenance_runs VALUES
                (1,'cleanup:recycleBin','Cleanup','Recycle Bin','Completed',@ts,@ts,@ms,10,0,0,0,0,0,0,0,'Shell','Completed','[]',NULL),
                (2,'cleanup:tempFiles','Cleanup','Temp files','Completed',@ts,@ts,@ms,10,0,0,1,123,0,0,0,'Temp','Completed','[]',NULL);
                """;
            ins.Parameters.AddWithValue("@ts", now.ToString("O"));
            ins.Parameters.AddWithValue("@ms", now.ToUnixTimeMilliseconds());
            ins.ExecuteNonQuery();
        }

        // Open with SqlitePersistenceStore -> migrates cleanly to current schema without losing v5 rows.
        using var migrated = new SqlitePersistenceStore(dbPath);
        Assert.True(migrated.IsHealthy, migrated.LastError);
        Assert.Equal(SqlitePersistenceStore.CurrentSchemaVersion, migrated.GetStorageStatistics().SchemaVersion);

        ActivityLogPageResult events = migrated.QueryActivityEvents(new ActivityLogQuery(Keyword: "Legacy V5 Event", Range: "24h"));
        Assert.Equal(1, events.TotalCount);
        var historical = migrated.QueryRecentMaintenanceResults();
        Assert.False(Assert.Single(historical, r => r.OperationId == "cleanup:recycleBin").DeletionMetricsAvailable);
        var measured = Assert.Single(historical, r => r.OperationId == "cleanup:tempFiles");
        Assert.True(measured.DeletionMetricsAvailable);
        Assert.Equal(123, measured.DeletedBytes);
        Assert.Empty(migrated.QueryUnresolvedServicingOperations());
    }

    // =========================================================================
    // V-15 — Durable Servicing Operation Intent & Restart Reconciliation
    // =========================================================================

    [Fact]
    public void V15_PersistenceFailureBeforeDispatch_PreventsExecution()
    {
        string dbPath = CreateDbPath("v15-persist-fail.db");
        using var failingStore = new SqlitePersistenceStore(
            dbPath, 7, 90, 16, 64, 32,
            beforeOperationHook: op =>
            {
                if (op == "write:servicing") throw new IOException("Simulated disk full before dispatch");
            });

        var fakeClient = new ScriptedServicingElevatedClient();
        using var service = new MaintenanceService(
            fakeClient,
            persistenceStore: failingStore,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            requireDurableServicingPersistence: true);

        MaintenanceExecuteResponse resp = service.ExecuteOperation(new MaintenanceExecuteRequest(
            MaintenanceOperationIds.SfcScanNow,
            Confirmed: true));

        Assert.False(resp.Started);
        Assert.Contains("persist", resp.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fakeClient.StartScopedCalls); // Mutation was NEVER dispatched!
    }

    [Fact]
    public void V15_RestartBeforeDispatch_ReconcilesToConfirmedNotStarted_AndUnblocksOperations()
    {
        string dbPath = CreateDbPath("v15-restart-before-dispatch.db");
        using (var store = new SqlitePersistenceStore(dbPath))
        {
            // Simulate Boundary 1: IntentPersisted durably, DispatchedAtUtc == null, app crashed before dispatch.
            DurableServicingOperationRecord intentOnly = MakeServicingRecord(
                "inst-b1", "req-b1", ServicingReconciliationState.IntentPersisted, isResolved: false, dispatchedAtUtc: null);
            Assert.True(store.SaveServicingOperationDurable(intentOnly).Succeeded);
        }

        // Simulate desktop restart!
        using var restartedStore = new SqlitePersistenceStore(dbPath);
        var fakeClient = new ScriptedServicingElevatedClient();
        using var restartedService = new MaintenanceService(
            fakeClient,
            persistenceStore: restartedStore,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            requireDurableServicingPersistence: true);

        // Must be reconciled to ConfirmedNotStarted (resolved), zero automatic execution, and unblocked!
        Assert.Equal(0, fakeClient.StartScopedCalls);
        Assert.Empty(restartedService.GetUnresolvedDetachedOperations());
        Assert.Empty(restartedStore.QueryUnresolvedServicingOperations());

        DurableServicingOperationRecord reconciled = Assert.Single(restartedStore.QueryRecentServicingOperations(10));
        Assert.Equal(ServicingReconciliationState.ConfirmedNotStarted, reconciled.ReconciliationState);
        Assert.True(reconciled.IsResolved);
        Assert.Equal(MaintenanceOperationStatus.ConfirmedNotStarted, reconciled.TerminalStatus);
    }

    [Fact]
    public void V15_RestartAfterUncertainTransmission_RetainsPendingReconciliation_AndBlocksIncompatibleServicing()
    {
        string dbPath = CreateDbPath("v15-restart-uncertain-tx.db");
        DateTimeOffset now = DateTimeOffset.UtcNow;

        using (var store = new SqlitePersistenceStore(dbPath))
        {
            // Simulate Boundary 2: DispatchedAtUtc set, app crashed mid-transmission.
            DurableServicingOperationRecord dispatching = MakeServicingRecord(
                "inst-b2", "req-b2", ServicingReconciliationState.Dispatching, isResolved: false, dispatchedAtUtc: now);
            Assert.True(store.SaveServicingOperationDurable(dispatching).Succeeded);
        }

        using var restartedStore = new SqlitePersistenceStore(dbPath);
        var fakeClient = new ScriptedServicingElevatedClient();
        using var restartedService = new MaintenanceService(
            fakeClient,
            persistenceStore: restartedStore,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            requireDurableServicingPersistence: true);

        Assert.Equal(0, fakeClient.StartScopedCalls); // Never auto-retried!
        DetachedServicingReconciliationRecord unresolved = Assert.Single(restartedService.GetUnresolvedDetachedOperations());
        Assert.Equal(ServicingReconciliationState.PendingReconciliation, unresolved.ReconciliationState);

        // Incompatible servicing operation MUST be blocked after restart!
        MaintenanceExecuteResponse blocked = restartedService.ExecuteOperation(new MaintenanceExecuteRequest(
            MaintenanceOperationIds.DismRestoreHealth, Confirmed: true));
        Assert.False(blocked.Started);
        Assert.Contains("PendingReconciliation", blocked.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fakeClient.StartScopedCalls);
    }

    [Fact]
    public async Task V15_LostStartupAcknowledgement_PersistsPendingReconciliationAcrossRestart_WithoutRetry()
    {
        string dbPath = CreateDbPath("v15-lost-ack.db");
        var indeterminateClient = new ScriptedServicingElevatedClient
        {
            StartOutcome = PrivilegedOperationStartOutcome.Indeterminate,
            StartError = "IPC read timed out after request transmission."
        };

        using (var store1 = new SqlitePersistenceStore(dbPath))
        using (var svc1 = new MaintenanceService(
            indeterminateClient,
            persistenceStore: store1,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            requireDurableServicingPersistence: true))
        {
            MaintenanceExecuteResponse startResp = svc1.ExecuteOperation(new MaintenanceExecuteRequest(
                MaintenanceOperationIds.DismStartComponentCleanup, Confirmed: true));
            Assert.True(startResp.Started);

            await WaitUntilAsync(() => !svc1.GetStateSnapshot().Progress.IsRunning, TimeSpan.FromSeconds(5));
            Assert.Equal(1, indeterminateClient.StartScopedCalls); // Sent once, NEVER retried!
            Assert.Single(svc1.GetUnresolvedDetachedOperations());
            await store1.FlushAsync();
        }

        // Restart with a fresh store & service instance -> protection MUST still be active!
        using var store2 = new SqlitePersistenceStore(dbPath);
        var client2 = new ScriptedServicingElevatedClient();
        using var svc2 = new MaintenanceService(
            client2,
            persistenceStore: store2,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            requireDurableServicingPersistence: true);

        Assert.Single(svc2.GetUnresolvedDetachedOperations());
        MaintenanceExecuteResponse blocked = svc2.ExecuteOperation(new MaintenanceExecuteRequest(
            MaintenanceOperationIds.SfcScanNow, Confirmed: true));
        Assert.False(blocked.Started);
        Assert.Equal(0, client2.StartScopedCalls);
    }

    [Fact]
    public void V15_CrashAfterProcessCreationBeforeIdentityRecording_RetainsPending_AndRecoversWhenTrustedEvidenceAvailable()
    {
        string dbPath = CreateDbPath("v15-crash-before-pid.db");
        const string jobId = "11112222333344445555666677778888";

        using (var store = new SqlitePersistenceStore(dbPath))
        {
            // Boundary 3/4: Worker accepted job (JobId known), but desktop exited before PID was recorded.
            DurableServicingOperationRecord accepted = MakeServicingRecord(
                "inst-b4", "req-b4", ServicingReconciliationState.AcceptedPendingLaunch, isResolved: false,
                dispatchedAtUtc: DateTimeOffset.UtcNow, jobId: jobId, pid: null, creationTime100ns: null);
            Assert.True(store.SaveServicingOperationDurable(accepted).Succeeded);
        }

        // Restart 1 WITHOUT trusted worker evidence -> MUST retain PendingReconciliation!
        using (var store1 = new SqlitePersistenceStore(dbPath))
        using (var svc1 = new MaintenanceService(
            new ScriptedServicingElevatedClient(),
            persistenceStore: store1,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            requireDurableServicingPersistence: true))
        {
            DetachedServicingReconciliationRecord rec = Assert.Single(svc1.GetUnresolvedDetachedOperations());
            Assert.Equal(ServicingReconciliationState.PendingReconciliation, rec.ReconciliationState);
            Assert.Null(rec.DetachedProcessId);
        }

        // Restart 2 WITH trusted worker evidence providing inert process PID + CreationTime -> recovers active RunningDetached!
        using Process inert = StartInertProcess();
        try
        {
            Assert.True(WindowsServicingProcessInspector.TryReadCurrentProcessCreationTime(inert.Id, out long ctime100ns));
            var evidenceProvider = new StubEvidenceProvider(new ServicingTerminalEvidence(
                JobId: jobId,
                RequestId: "req-b4",
                PrivilegedOperation: PrivilegedOperations.MaintSfcScanNow,
                State: ServicingWorkerEvidenceState.Launched,
                ProcessId: inert.Id,
                ProcessCreationTime100ns: ctime100ns));

            using var store2 = new SqlitePersistenceStore(dbPath);
            // Update expected exe name to ping.exe for this inert fixture so real Win32 inspector verifies image too!
            DurableServicingOperationRecord existing = Assert.Single(store2.QueryUnresolvedServicingOperations());
            Assert.True(store2.SaveServicingOperationDurable(existing with { ExpectedExecutableName = "PING.EXE" }).Succeeded);

            using var svc2 = new MaintenanceService(
                new ScriptedServicingElevatedClient(),
                persistenceStore: store2,
                mutationAuthorizer: new AlwaysAllowAuthorizer(),
                processInspector: new WindowsServicingProcessInspector(requireSystem32ForServicingExecutables: false),
                evidenceProvider: evidenceProvider,
                requireDurableServicingPersistence: true);

            DetachedServicingReconciliationRecord active = Assert.Single(svc2.GetUnresolvedDetachedOperations());
            Assert.Equal(ServicingReconciliationState.RunningDetached, active.ReconciliationState);
            Assert.Equal(inert.Id, active.DetachedProcessId);
            Assert.Equal(ctime100ns, active.ProcessCreationTime100ns);
            Assert.False(inert.HasExited); // Never forcibly terminated!
        }
        finally
        {
            CleanupInertProcess(inert);
        }
    }

    [Fact]
    public void V15_RealWin32Inspector_DetectsMatchingRunningProcess_PidReuse_AndProcessDisappearanceWithoutTerminalEvidence()
    {
        var realInspector = new WindowsServicingProcessInspector(requireSystem32ForServicingExecutables: false);

        // 1. Matching PID + CreationTime + Image -> RunningDetached (Active), NOT killed!
        using Process inert = StartInertProcess();
        long realCtime;
        int realPid = inert.Id;
        try
        {
            Assert.True(WindowsServicingProcessInspector.TryReadCurrentProcessCreationTime(realPid, out realCtime));

            ServicingProcessInspectionResult match = realInspector.InspectProcess(realPid, realCtime, "PING.EXE");
            Assert.Equal(ServicingProcessInspectionStatus.RunningMatchingProcess, match.Status);

            // 2. PID reuse simulation: same live PID, DIFFERENT creation time -> PidReusedByDifferentProcess!
            ServicingProcessInspectionResult reusedByTime = realInspector.InspectProcess(realPid, realCtime - 10_000_000L, "PING.EXE");
            Assert.Equal(ServicingProcessInspectionStatus.PidReusedByDifferentProcess, reusedByTime.Status);

            // 3. PID reuse simulation: same live PID + creation time, DIFFERENT executable image -> PidReusedByDifferentProcess!
            ServicingProcessInspectionResult reusedByImage = realInspector.InspectProcess(realPid, realCtime, "dism.exe");
            Assert.Equal(ServicingProcessInspectionStatus.PidReusedByDifferentProcess, reusedByImage.Status);

            // Verify MaintenanceService reconciliation for PID reuse retains PendingReconciliation!
            string reuseDb = CreateDbPath("v15-pid-reuse.db");
            using (var store = new SqlitePersistenceStore(reuseDb))
            {
                DurableServicingOperationRecord rec = MakeServicingRecord(
                    "inst-reuse", "req-reuse", ServicingReconciliationState.RunningDetached, isResolved: false,
                    dispatchedAtUtc: DateTimeOffset.UtcNow, jobId: "aaaabbbbccccddddeeeeffff00001111",
                    pid: realPid, creationTime100ns: realCtime - 5_000_000L, expectedExe: "PING.EXE");
                Assert.True(store.SaveServicingOperationDurable(rec).Succeeded);

                using var svc = new MaintenanceService(
                    new ScriptedServicingElevatedClient(),
                    persistenceStore: store,
                    mutationAuthorizer: new AlwaysAllowAuthorizer(),
                    processInspector: realInspector,
                    requireDurableServicingPersistence: true);

                DetachedServicingReconciliationRecord reconciled = Assert.Single(svc.GetUnresolvedDetachedOperations());
                Assert.Equal(ServicingReconciliationState.PendingReconciliation, reconciled.ReconciliationState);
                Assert.Contains("reused", reconciled.Reason, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            CleanupInertProcess(inert);
        }

        // 4. Process disappeared without terminal evidence -> MUST retain PendingReconciliation (never infer completion!).
        string goneDb = CreateDbPath("v15-gone-no-evidence.db");
        using (var store = new SqlitePersistenceStore(goneDb))
        {
            DurableServicingOperationRecord goneRec = MakeServicingRecord(
                "inst-gone", "req-gone", ServicingReconciliationState.RunningDetached, isResolved: false,
                dispatchedAtUtc: DateTimeOffset.UtcNow, jobId: "99998888777766665555444433332222",
                pid: realPid, creationTime100ns: realCtime, expectedExe: "PING.EXE");
            Assert.True(store.SaveServicingOperationDurable(goneRec).Succeeded);

            using var svc = new MaintenanceService(
                new ScriptedServicingElevatedClient(),
                persistenceStore: store,
                mutationAuthorizer: new AlwaysAllowAuthorizer(),
                processInspector: realInspector,
                requireDurableServicingPersistence: true);

            DetachedServicingReconciliationRecord reconciled = Assert.Single(svc.GetUnresolvedDetachedOperations());
            Assert.Equal(ServicingReconciliationState.PendingReconciliation, reconciled.ReconciliationState);
            Assert.Contains("no longer running", reconciled.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Single(store.QueryUnresolvedServicingOperations());
        }
    }

    [Fact]
    public void V15_RecoveryWithTrustworthyTerminalEvidence_ResolvesOperation_AndRejectsAmbiguousLogContent()
    {
        // Part A: Incomplete/ambiguous log output with exit code 0 MUST NOT infer Completed -> retain PendingReconciliation!
        string ambigDb = CreateDbPath("v15-ambig-evidence.db");
        using (var store = new SqlitePersistenceStore(ambigDb))
        {
            DurableServicingOperationRecord rec = MakeServicingRecord(
                "inst-ambig", "req-ambig", ServicingReconciliationState.RunningDetached, isResolved: false,
                dispatchedAtUtc: DateTimeOffset.UtcNow, jobId: "abcdef0123456789abcdef0123456789",
                pid: 999999, creationTime100ns: 133700000000000000L);
            Assert.True(store.SaveServicingOperationDurable(rec).Succeeded);

            var ambiguousEvidence = new StubEvidenceProvider(new ServicingTerminalEvidence(
                JobId: "abcdef0123456789abcdef0123456789",
                RequestId: "req-ambig",
                PrivilegedOperation: PrivilegedOperations.MaintSfcScanNow,
                State: ServicingWorkerEvidenceState.Completed,
                ExitCode: 0,
                StdOut: "Beginning system scan... [incomplete truncated log without completion confirmation]"));

            using var svc = new MaintenanceService(
                new ScriptedServicingElevatedClient(),
                persistenceStore: store,
                mutationAuthorizer: new AlwaysAllowAuthorizer(),
                evidenceProvider: ambiguousEvidence,
                requireDurableServicingPersistence: true);

            DetachedServicingReconciliationRecord stillPending = Assert.Single(svc.GetUnresolvedDetachedOperations());
            Assert.Equal(ServicingReconciliationState.PendingReconciliation, stillPending.ReconciliationState);
            Assert.Single(store.QueryUnresolvedServicingOperations());
        }

        // Part B: Trustworthy complete terminal evidence resolves cleanly to Completed and unblocks servicing!
        string validDb = CreateDbPath("v15-valid-evidence.db");
        using (var store = new SqlitePersistenceStore(validDb))
        {
            DurableServicingOperationRecord rec = MakeServicingRecord(
                "inst-valid", "req-valid", ServicingReconciliationState.RunningDetached, isResolved: false,
                dispatchedAtUtc: DateTimeOffset.UtcNow, jobId: "fedcba9876543210fedcba9876543210",
                pid: 999998, creationTime100ns: 133700000000000000L);
            Assert.True(store.SaveServicingOperationDurable(rec).Succeeded);

            var validEvidence = new StubEvidenceProvider(new ServicingTerminalEvidence(
                JobId: "fedcba9876543210fedcba9876543210",
                RequestId: "req-valid",
                PrivilegedOperation: PrivilegedOperations.MaintSfcScanNow,
                State: ServicingWorkerEvidenceState.Completed,
                ExitCode: 0,
                StdOut: "Windows Resource Protection did not find any integrity violations."));

            using var svc = new MaintenanceService(
                new ScriptedServicingElevatedClient(),
                persistenceStore: store,
                mutationAuthorizer: new AlwaysAllowAuthorizer(),
                evidenceProvider: validEvidence,
                requireDurableServicingPersistence: true);

            Assert.Empty(svc.GetUnresolvedDetachedOperations());
            Assert.Empty(store.QueryUnresolvedServicingOperations());
            DurableServicingOperationRecord resolved = Assert.Single(store.QueryRecentServicingOperations(10));
            Assert.Equal(ServicingReconciliationState.Completed, resolved.ReconciliationState);
            Assert.True(resolved.IsResolved);
            Assert.Equal(0, resolved.ExitCode);
        }
    }

    [Fact]
    public async Task V15_ConcurrentIncompatibleOperationRequests_AndIncompatibleDiagnosticsWhilePending()
    {
        string dbPath = CreateDbPath("v15-concurrency-and-diag.db");
        using var store = new SqlitePersistenceStore(dbPath);
        var coordinator = new ServicingOperationCoordinator(store);
        using var releaseStart = new ManualResetEventSlim(false);
        using var startEntered = new ManualResetEventSlim(false);

        var slowClient = new ScriptedServicingElevatedClient
        {
            OnStartScoped = () =>
            {
                startEntered.Set();
                releaseStart.Wait(TimeSpan.FromSeconds(5));
            },
            StartOutcome = PrivilegedOperationStartOutcome.Indeterminate,
            StartError = "Simulated lost response after transmission"
        };

        using var monitoring = new StubMonitoringService();
        using var diagService = new DiagnosticsService(monitoring, slowClient, store, store, servicingCoordinator: coordinator);
        using var maintService = new MaintenanceService(
            slowClient,
            diagnosticsService: diagService,
            persistenceStore: store,
            activitySink: store,
            mutationAuthorizer: new AlwaysAllowAuthorizer(),
            servicingCoordinator: coordinator,
            requireDurableServicingPersistence: true);

        // Fire 6 concurrent incompatible servicing maintenance requests simultaneously!
        Task<MaintenanceExecuteResponse>[] parallelCalls = Enumerable.Range(0, 6)
            .Select(_ => Task.Run(() => maintService.ExecuteOperation(new MaintenanceExecuteRequest(
                MaintenanceOperationIds.SfcScanNow, Confirmed: true))))
            .ToArray();

        MaintenanceExecuteResponse[] responses = await Task.WhenAll(parallelCalls);
        Assert.Equal(1, responses.Count(r => r.Started));
        Assert.Equal(5, responses.Count(r => !r.Started));

        // While active, servicing diagnostics MUST also be blocked!
        Assert.True(startEntered.Wait(TimeSpan.FromSeconds(5)));
        DiagnosticRunStartResponse diagBlockedDuringRun = diagService.StartChecks(
            new DiagnosticRunStartRequest([DiagnosticCheckIds.IntegritySfcVerifyOnly]));
        Assert.False(diagBlockedDuringRun.Started);

        releaseStart.Set();
        await WaitUntilAsync(() => !maintService.GetStateSnapshot().Progress.IsRunning, TimeSpan.FromSeconds(5));
        await store.FlushAsync();

        // After entering PendingReconciliation, servicing diagnostics MUST STILL be blocked!
        DiagnosticRunStartResponse diagBlockedPending = diagService.StartChecks(
            new DiagnosticRunStartRequest([DiagnosticCheckIds.IntegrityDismCheckHealth]));
        Assert.False(diagBlockedPending.Started);
        Assert.Contains("PendingReconciliation", diagBlockedPending.Message, StringComparison.OrdinalIgnoreCase);

        // Non-servicing diagnostics MUST remain allowed!
        DiagnosticRunStartResponse nonServicingAllowed = diagService.StartChecks(
            new DiagnosticRunStartRequest([DiagnosticCheckIds.SystemInfo]));
        Assert.True(nonServicingAllowed.Started, nonServicingAllowed.Message);
        await WaitUntilAsync(() => !diagService.GetStateSnapshot().Progress.IsRunning, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task V15_HistoryClearingAndRetention_NeverRemoveUnresolvedSafetyRecords_AndRepeatedRestartsAreIdempotent()
    {
        string dbPath = CreateDbPath("v15-clear-and-restarts.db");
        DateTimeOffset veryOld = DateTimeOffset.UtcNow.AddDays(-365);

        using (var store = new SqlitePersistenceStore(dbPath, telemetryRetentionDays: 7, activityRetentionDays: 90))
        {
            // Insert one OLD unresolved record and one OLD resolved record.
            DurableServicingOperationRecord oldUnresolved = MakeServicingRecord(
                "inst-old-unres", "req-old-unres", ServicingReconciliationState.PendingReconciliation,
                isResolved: false, createdAtUtc: veryOld, dispatchedAtUtc: veryOld);
            DurableServicingOperationRecord oldResolved = MakeServicingRecord(
                "inst-old-res", "req-old-res", ServicingReconciliationState.Completed,
                isResolved: true, createdAtUtc: veryOld, dispatchedAtUtc: veryOld);

            Assert.True(store.SaveServicingOperationDurable(oldUnresolved).Succeeded);
            Assert.True(store.SaveServicingOperationDurable(oldResolved).Succeeded);

            // Clear BOTH activity log and telemetry history, AND enforce retention!
            Assert.True(store.ClearActivityLog().Cleared);
            Assert.True(store.ClearTelemetryHistory().Cleared);
            _ = store.EnforceRetention(DateTimeOffset.UtcNow);
            await store.FlushAsync();

            // Unresolved operational safety record MUST survive clear + retention; old resolved record was pruned!
            DurableServicingOperationRecord surviving = Assert.Single(store.QueryUnresolvedServicingOperations());
            Assert.Equal("inst-old-unres", surviving.OperationInstanceId);
            Assert.DoesNotContain(store.QueryRecentServicingOperations(20), r => r.OperationInstanceId == "inst-old-res");
        }

        // Repeated restart reconciliation (3 restarts in a row) -> zero duplicate executions, zero duplicate maintenance_runs rows!
        int initialMaintRows = 0;
        for (int restart = 1; restart <= 3; restart++)
        {
            using var restartedStore = new SqlitePersistenceStore(dbPath);
            var client = new ScriptedServicingElevatedClient();
            using var restartedSvc = new MaintenanceService(
                client,
                persistenceStore: restartedStore,
                mutationAuthorizer: new AlwaysAllowAuthorizer(),
                requireDurableServicingPersistence: true);

            Assert.Equal(0, client.StartScopedCalls);
            Assert.Single(restartedSvc.GetUnresolvedDetachedOperations());
            await restartedStore.FlushAsync();

            int count = restartedStore.QueryRecentMaintenanceResults(50).Count;
            if (restart == 1)
            {
                initialMaintRows = count;
            }
            else
            {
                Assert.Equal(initialMaintRows, count);
            }
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static PersistedTelemetrySample MakeSample(DateTimeOffset ts, double val) =>
        new(ts, "memory:0", "System Memory", "Memory", "memory:utilization", "Utilization", val, "%", "Test");

    private static ActivityEventCreateRequest MakeEvent(string title) =>
        new(ActivityCategory.System, ActivitySeverity.Info, "test:event", title, "Test description", ActivityResult.Success);

    private static DiagnosticCheckResult MakeDiagnosticResult(string runId, DateTimeOffset ts) =>
        new(0, runId, DiagnosticCheckIds.SystemInfo, DiagnosticDomain.System, "OS", DiagnosticCheckStatus.Passed,
            ts, ts, 10, false, 0, "Test", "OK", []);

    private static MaintenanceExecutionResult MakeMaintenanceResult(string opId, DateTimeOffset ts) =>
        new(0, opId, MaintenanceCategory.Cleanup, "Test Maint", MaintenanceOperationStatus.Completed,
            ts, ts, 10, false, 0, 1, 100, 0, 0, false, "Test", "OK", []);

    private static SecurityOperationResult MakeSecurityResult(string targetId, DateTimeOffset ts) =>
        new(0, SecurityOperationKind.WinGetPackageUpdate, targetId, "Test Pkg", SecurityOperationStatus.Completed,
            ts, ts, 10, false, 0, "1.0", "1.1", "1.1", false, "Test", "OK", []);

    private static DurableServicingOperationRecord MakeServicingRecord(
        string instanceId,
        string requestId,
        ServicingReconciliationState state,
        bool isResolved,
        DateTimeOffset? createdAtUtc = null,
        DateTimeOffset? dispatchedAtUtc = null,
        string? jobId = null,
        int? pid = null,
        long? creationTime100ns = null,
        string? expectedExe = "sfc.exe")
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
            ProcessCreationTimeUtc: creationTime100ns.HasValue ? DateTimeOffset.UtcNow : null,
            ExpectedExecutableName: expectedExe,
            CaptureFileReference: jobId is null ? null : $"servicing-{jobId}.log",
            CaptureFileVolumeSerial: null,
            CaptureFileIndex: null,
            ReconciliationState: state,
            IsResolved: isResolved,
            TerminalStatus: isResolved ? MaintenanceOperationStatus.Completed : null,
            ExitCode: isResolved ? 0 : null,
            TerminalEvidence: isResolved ? "Test terminal" : null,
            Reason: "Test record");
    }

    private static Process StartInertProcess()
    {
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Process proc = Process.Start(new ProcessStartInfo
        {
            FileName = pingExe,
            Arguments = "-n 12 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Unable to start inert ping.exe fixture.");
        return proc;
    }

    private static void CleanupInertProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: false);
                proc.WaitForExit(3000);
            }
        }
        catch { }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate() && sw.Elapsed < timeout)
        {
            await Task.Delay(25);
        }
        Assert.True(predicate(), "Timed out waiting for expected condition.");
    }

    private sealed class AlwaysAllowAuthorizer : IPrivilegedMutationAuthorizer
    {
        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences) => true;
    }

    private sealed class StubEvidenceProvider(ServicingTerminalEvidence? evidence) : IServicingReconciliationEvidenceProvider
    {
        public ServicingTerminalEvidence? TryGetTrustedEvidence(DurableServicingOperationRecord record) => evidence;
    }

    private sealed class ScriptedServicingElevatedClient : IElevatedDiagnosticsClient
    {
        private int _startScopedCalls;
        public int StartScopedCalls => Volatile.Read(ref _startScopedCalls);
        public PrivilegedOperationStartOutcome StartOutcome { get; set; } = PrivilegedOperationStartOutcome.NotStarted;
        public string? StartError { get; set; } = "Elevation unavailable in test fixture.";
        public Action? OnStartScoped { get; set; }

        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Test"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error) { payload = null; error = "Test"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error) { payload = null; error = "Test"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error) { payload = null; error = "Test"; return false; }

        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) =>
            StartScopedMutatingOperation(operation, null);

        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation, string? explicitRequestId)
        {
            Interlocked.Increment(ref _startScopedCalls);
            OnStartScoped?.Invoke();
            return new PrivilegedOperationStartResult(
                StartOutcome,
                operation,
                explicitRequestId ?? Guid.NewGuid().ToString("N"),
                DateTimeOffset.UtcNow,
                Session: null,
                Payload: null,
                Error: StartError,
                RequestTransmissionAttempted: StartOutcome != PrivilegedOperationStartOutcome.NotStarted);
        }
    }

    private sealed class StubMonitoringService : IHardwareMonitoringService
    {
        public MonitoringServiceState State => MonitoringServiceState.Running;
        public int SamplingIntervalMs => 2000;
        public event EventHandler<TelemetrySnapshotEnvelope>? SnapshotUpdated { add { } remove { } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public bool SetSamplingIntervalSeconds(int intervalSeconds) => true;
        public TelemetrySnapshotEnvelope? GetLatestSnapshot() => null;
        public ProcessTelemetry? GetLatestProcesses() => null;
        public TelemetryHistoryResponse GetHistory(string range) =>
            new(range, false, "Stub", DateTimeOffset.UtcNow, null, null, [], new Dictionary<string, MetricSessionStats>());
        public void ClearSessionHistory() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }
}
