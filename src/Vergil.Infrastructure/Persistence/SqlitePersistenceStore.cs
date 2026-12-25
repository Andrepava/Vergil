using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Security;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Persistence;

/// <summary>
/// Local SQLite persistence store under %LOCALAPPDATA%\VERGIL\vergil.db.
/// Implements versioned migrations (through v8), WAL mode, parameterized queries,
/// segregated reliability classes (bounded lossy observable telemetry vs. non-evicting reliable
/// activity/operation records vs. ordered control/flush/clear/shutdown and durable servicing writes),
/// 7-day telemetry / 90-day activity retention, bounded downsampled history queries with missing-data
/// gap preservation, and explicit failure reporting (V-12, V-15, V-26).
/// </summary>
public sealed class SqlitePersistenceStore : IPersistenceStore
{
    public const int CurrentSchemaVersion = 9;
    public const int DefaultTelemetryRetentionDays = 7;
    public const int DefaultActivityRetentionDays = 90;
    public const int DefaultTelemetryQueueCapacity = 256;
    public const int DefaultReliableQueueCapacity = 2048;
    public const int DefaultControlQueueCapacity = 512;
    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DefaultSyncControlTimeout = TimeSpan.FromSeconds(15);

    private enum ControlWorkKind
    {
        Flush,
        ClearTelemetry,
        ClearActivity,
        DurableServicingWrite,
        DurableSoftwareUpdateWrite,
        Retention,
        Shutdown
    }

    private sealed record TelemetryWorkItem(
        long Seq,
        DateTimeOffset TickTimestampUtc,
        PersistedTelemetrySample[] Samples);

    private sealed record ReliableWorkItem(
        long Seq,
        string OperationTag,
        Action<SqlitePersistenceStore> Execute);

    private sealed class ControlWorkItem
    {
        public required long Seq { get; set; }
        public required ControlWorkKind Kind { get; init; }
        public TaskCompletionSource<PersistenceFlushResult>? FlushTcs { get; init; }
        public Action? OnClearCommitted { get; init; }
        public TaskCompletionSource<ClearDataResult>? ClearTcs { get; init; }
        public TaskCompletionSource<PersistenceWriteResult>? DurableWriteTcs { get; init; }
        public TaskCompletionSource<int>? RetentionTcs { get; init; }
        public TaskCompletionSource<bool>? ShutdownTcs { get; init; }
        public DurableServicingOperationRecord? ServicingRecord { get; init; }
        public DurableSoftwareUpdateOperationRecord? SoftwareUpdateRecord { get; init; }
        public DateTimeOffset RetentionNowUtc { get; init; }
        public ClearOperationState ClearState { get; set; } = ClearOperationState.Queued;
        public ClearDataResult? CompletedClearResult { get; set; }
        public bool CountedInBoundedControl { get; set; }
        public LinkedListNode<ControlWorkItem>? QueueNode { get; set; }
    }

    private const int MaxRecentFailures = 16;
    private static readonly AsyncLocal<bool> SuppressFailureCallbackRecursion = new();

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly int _telemetryRetentionDays;
    private readonly int _activityRetentionDays;
    private readonly int _telemetryQueueCapacity;
    private readonly int _reliableQueueCapacity;
    private readonly int _controlQueueCapacity;
    private readonly Action<string>? _beforeOperationHook;

    private readonly object _queueSync = new();
    private readonly Queue<TelemetryWorkItem> _telemetryQueue = new();
    private readonly Queue<ReliableWorkItem> _reliableQueue = new();
    private readonly LinkedList<ControlWorkItem> _controlQueue = new();
    private readonly Queue<PersistenceFailureNotice> _recentFailures = new();
    private readonly SemaphoreSlim _workSignal = new(0, 1);
    private readonly CancellationTokenSource _writerAbortCts = new();
    private readonly Task _writerLoopTask;
    private readonly object _statusSync = new();

    private long _nextSeq;
    private bool _acceptingWrites = true;
    private bool _shutdownRequested;
    private bool _writerExited;
    private bool _workSignalPending;
    private int _pendingBoundedControlCount;
    private int _pendingFlushCount;
    private int _failedWritesSinceLastFlush;
    private string? _lastFailureSinceLastFlush;
    private int _shutdownFailedWriteCount;
    private string? _shutdownLastError;
    private long _droppedTelemetryBatchCount;
    private long _droppedTelemetrySampleCount;
    private long _totalFailedWriteCount;
    private long _reliableFailureCount;
    private PersistenceShutdownResult? _lastShutdownResult;

    public event Action<PersistenceFailureNotice>? PersistenceFailureOccurred;

    public PersistenceHealthSnapshot GetHealthSnapshot()
    {
        lock (_statusSync)
        {
            return new PersistenceHealthSnapshot(
                IsHealthy: _isHealthy,
                LastError: _lastError,
                FailedWriteCount: Volatile.Read(ref _totalFailedWriteCount),
                ReliableFailureCount: Volatile.Read(ref _reliableFailureCount),
                DroppedTelemetryBatchCount: Volatile.Read(ref _droppedTelemetryBatchCount),
                DroppedTelemetrySampleCount: Volatile.Read(ref _droppedTelemetrySampleCount),
                LastShutdownResult: _lastShutdownResult,
                RecentFailures: _recentFailures.ToArray());
        }
    }

    internal (int RetainedControlQueueCount, int PendingBoundedControlCount, int PendingFlushCount, int WorkSignalCount) GetControlQueueDiagnosticsForTesting()
    {
        lock (_queueSync)
        {
            return (_controlQueue.Count, _pendingBoundedControlCount, _pendingFlushCount, _workSignal.CurrentCount);
        }
    }

    private void SignalWriterLocked()
    {
        if (!_workSignalPending)
        {
            _workSignalPending = true;
            _workSignal.Release();
        }
    }

    private void EnqueueControlItemLocked(ControlWorkItem item)
    {
        item.QueueNode = _controlQueue.AddLast(item);
        SignalWriterLocked();
    }

    private bool _isHealthy;
    private string? _lastError;
    private string _journalMode = "unknown";
    private int _schemaVersion;
    private DateTimeOffset _lastPersistenceErrorEventUtc = DateTimeOffset.MinValue;
    private int _disposed;

    public SqlitePersistenceStore(
        string? databasePath = null,
        int telemetryRetentionDays = DefaultTelemetryRetentionDays,
        int activityRetentionDays = DefaultActivityRetentionDays)
        : this(
            databasePath,
            telemetryRetentionDays,
            activityRetentionDays,
            DefaultTelemetryQueueCapacity,
            DefaultReliableQueueCapacity,
            DefaultControlQueueCapacity,
            beforeOperationHook: null)
    {
    }

    internal SqlitePersistenceStore(
        string? databasePath,
        int telemetryRetentionDays,
        int activityRetentionDays,
        int telemetryQueueCapacity,
        int reliableQueueCapacity,
        int controlQueueCapacity,
        Action<string>? beforeOperationHook)
    {
        _databasePath = string.IsNullOrWhiteSpace(databasePath)
            ? GetDefaultDatabasePath()
            : Path.GetFullPath(databasePath);
        _telemetryRetentionDays = Math.Max(1, telemetryRetentionDays);
        _activityRetentionDays = Math.Max(1, activityRetentionDays);
        _telemetryQueueCapacity = Math.Max(1, telemetryQueueCapacity);
        _reliableQueueCapacity = Math.Max(1, reliableQueueCapacity);
        _controlQueueCapacity = Math.Max(4, controlQueueCapacity);
        _beforeOperationHook = beforeOperationHook;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = false
        };
        _connectionString = builder.ToString();

        InitializeDatabase();
        _writerLoopTask = Task.Run(RunWriterLoopAsync);
    }

    public static string GetDefaultDatabasePath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VERGIL",
            "vergil.db");

    public string DatabasePath => _databasePath;

    public bool IsHealthy
    {
        get
        {
            lock (_statusSync) { return _isHealthy; }
        }
    }

    public string? LastError
    {
        get
        {
            lock (_statusSync) { return _lastError; }
        }
    }

    public long DroppedTelemetryBatchCount => Interlocked.Read(ref _droppedTelemetryBatchCount);
    public long DroppedTelemetrySampleCount => Interlocked.Read(ref _droppedTelemetrySampleCount);
    public long FailedWriteCount => Interlocked.Read(ref _totalFailedWriteCount);

    public PersistenceShutdownResult? LastShutdownResult
    {
        get
        {
            lock (_statusSync) { return _lastShutdownResult; }
        }
    }

    private void InitializeDatabase()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using SqliteConnection conn = OpenConfiguredConnection();
            ApplyMigrations(conn);

            lock (_statusSync)
            {
                _isHealthy = true;
                _lastError = null;
            }

            // Enforce retention cleanly on startup.
            _ = EnforceRetentionInternal(conn, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            RecordFailure("SQLite initialization failed", ex, attemptEventLog: false);
        }
    }

    private SqliteConnection OpenConfiguredConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            """;
        object? mode = pragmaCmd.ExecuteScalar();
        if (mode is string s && !string.IsNullOrWhiteSpace(s))
        {
            lock (_statusSync) { _journalMode = s.ToUpperInvariant(); }
        }

        return conn;
    }

    private void ApplyMigrations(SqliteConnection conn)
    {
        using (var createMeta = conn.CreateCommand())
        {
            createMeta.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    applied_at_utc TEXT NOT NULL,
                    description TEXT NOT NULL
                );
                """;
            createMeta.ExecuteNonQuery();
        }

        int currentVersion = 0;
        using (var verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
            currentVersion = Convert.ToInt32(verCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        if (currentVersion < 1)
        {
            using SqliteTransaction tx = conn.BeginTransaction();
            using var mig1 = conn.CreateCommand();
            mig1.Transaction = tx;
            mig1.CommandText = """
                CREATE TABLE IF NOT EXISTS telemetry_sample_ticks (
                    timestamp_ms INTEGER PRIMARY KEY,
                    timestamp_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS telemetry_samples (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp_utc TEXT NOT NULL,
                    timestamp_ms INTEGER NOT NULL,
                    hardware_id TEXT NOT NULL,
                    hardware_name TEXT NOT NULL,
                    hardware_role TEXT NOT NULL,
                    sensor_id TEXT NOT NULL,
                    metric_type TEXT NOT NULL,
                    value REAL NOT NULL,
                    unit TEXT NOT NULL,
                    data_source TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_telemetry_sensor_ts
                    ON telemetry_samples (sensor_id, timestamp_ms);

                CREATE INDEX IF NOT EXISTS idx_telemetry_ts
                    ON telemetry_samples (timestamp_ms);

                CREATE TABLE IF NOT EXISTS activity_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp_utc TEXT NOT NULL,
                    timestamp_ms INTEGER NOT NULL,
                    category TEXT NOT NULL,
                    severity TEXT NOT NULL,
                    event_type TEXT NOT NULL,
                    title TEXT NOT NULL,
                    description TEXT NOT NULL,
                    result TEXT NOT NULL,
                    details TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_activity_ts
                    ON activity_events (timestamp_ms DESC);

                CREATE INDEX IF NOT EXISTS idx_activity_cat_sev_ts
                    ON activity_events (category, severity, timestamp_ms DESC);
                """;
            mig1.ExecuteNonQuery();

            using var recordMig = conn.CreateCommand();
            recordMig.Transaction = tx;
            recordMig.CommandText = """
                INSERT INTO schema_migrations (version, applied_at_utc, description)
                VALUES (@ver, @ts, @desc);
                """;
            recordMig.Parameters.AddWithValue("@ver", 1);
            recordMig.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            recordMig.Parameters.AddWithValue("@desc", "Initial VERGIL telemetry history and activity log schema");
            recordMig.ExecuteNonQuery();

            tx.Commit();
            currentVersion = 1;
        }

        if (currentVersion < 2)
        {
            using SqliteTransaction tx = conn.BeginTransaction();
            using var mig2 = conn.CreateCommand();
            mig2.Transaction = tx;
            mig2.CommandText = """
                CREATE TABLE IF NOT EXISTS diagnostic_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    run_group_id TEXT NOT NULL,
                    check_id TEXT NOT NULL,
                    domain TEXT NOT NULL,
                    display_name TEXT NOT NULL,
                    status TEXT NOT NULL,
                    started_at_utc TEXT NOT NULL,
                    completed_at_utc TEXT NOT NULL,
                    completed_at_ms INTEGER NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    used_elevation INTEGER NOT NULL,
                    exit_code INTEGER NULL,
                    data_source TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    findings_json TEXT NOT NULL,
                    raw_output_excerpt TEXT NULL,
                    report_file_path TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_diag_completed
                    ON diagnostic_runs (completed_at_ms DESC);

                CREATE INDEX IF NOT EXISTS idx_diag_check_completed
                    ON diagnostic_runs (check_id, completed_at_ms DESC);
                """;
            mig2.ExecuteNonQuery();

            using var recordMig2 = conn.CreateCommand();
            recordMig2.Transaction = tx;
            recordMig2.CommandText = """
                INSERT INTO schema_migrations (version, applied_at_utc, description)
                VALUES (@ver, @ts, @desc);
                """;
            recordMig2.Parameters.AddWithValue("@ver", 2);
            recordMig2.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            recordMig2.Parameters.AddWithValue("@desc", "Add Windows diagnostic_runs persistence table and indexes");
            recordMig2.ExecuteNonQuery();

            tx.Commit();
            currentVersion = 2;
        }

        if (currentVersion < 3)
        {
            using SqliteTransaction tx = conn.BeginTransaction();
            EnsureMaintenanceRunsTable(conn, tx);

            using var recordMig3 = conn.CreateCommand();
            recordMig3.Transaction = tx;
            recordMig3.CommandText = """
                INSERT INTO schema_migrations (version, applied_at_utc, description)
                VALUES (@ver, @ts, @desc);
                """;
            recordMig3.Parameters.AddWithValue("@ver", 3);
            recordMig3.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            recordMig3.Parameters.AddWithValue("@desc", "Add Windows maintenance_runs persistence table and indexes");
            recordMig3.ExecuteNonQuery();

            tx.Commit();
            currentVersion = 3;
        }

        if (currentVersion < 4)
        {
            using SqliteTransaction tx = conn.BeginTransaction();
            EnsureSecurityUpdateRunsTable(conn, tx);

            using var recordMig4 = conn.CreateCommand();
            recordMig4.Transaction = tx;
            recordMig4.CommandText = """
                INSERT INTO schema_migrations (version, applied_at_utc, description)
                VALUES (@ver, @ts, @desc);
                """;
            recordMig4.Parameters.AddWithValue("@ver", 4);
            recordMig4.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            recordMig4.Parameters.AddWithValue("@desc", "Add security_update_runs persistence table and indexes");
            recordMig4.ExecuteNonQuery();

            tx.Commit();
            currentVersion = 4;
        }

        if (currentVersion < 5)
        {
            using SqliteTransaction tx = conn.BeginTransaction();
            using var mig5 = conn.CreateCommand();
            mig5.Transaction = tx;
            mig5.CommandText = """
                CREATE TABLE IF NOT EXISTS notifications (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    notification_key TEXT NOT NULL,
                    title_key TEXT NOT NULL,
                    message_key TEXT NOT NULL,
                    parameters_json TEXT NOT NULL,
                    category TEXT NOT NULL,
                    severity TEXT NOT NULL,
                    title TEXT NOT NULL,
                    message TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    created_at_ms INTEGER NOT NULL,
                    is_read INTEGER NOT NULL DEFAULT 0,
                    is_dismissed INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_notif_active_created
                    ON notifications (is_dismissed, created_at_ms DESC);
                """;
            mig5.ExecuteNonQuery();

            using var recordMig5 = conn.CreateCommand();
            recordMig5.Transaction = tx;
            recordMig5.CommandText = """
                INSERT INTO schema_migrations (version, applied_at_utc, description)
                VALUES (@ver, @ts, @desc);
                """;
            recordMig5.Parameters.AddWithValue("@ver", 5);
            recordMig5.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            recordMig5.Parameters.AddWithValue("@desc", "Add local notifications persistence table and index");
            recordMig5.ExecuteNonQuery();

            tx.Commit();
            currentVersion = 5;
        }

        if (currentVersion < 6)
        {
            using SqliteTransaction tx = conn.BeginTransaction();
            using var mig6 = conn.CreateCommand();
            mig6.Transaction = tx;
            mig6.CommandText = """
                CREATE TABLE IF NOT EXISTS servicing_operations (
                    operation_instance_id TEXT PRIMARY KEY,
                    request_id TEXT NOT NULL UNIQUE,
                    operation_id TEXT NOT NULL,
                    privileged_operation TEXT NOT NULL,
                    display_name TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    created_at_ms INTEGER NOT NULL,
                    dispatched_at_utc TEXT NULL,
                    updated_at_utc TEXT NOT NULL,
                    updated_at_ms INTEGER NOT NULL,
                    job_id TEXT NULL,
                    process_id INTEGER NULL,
                    process_creation_time_100ns INTEGER NULL,
                    process_creation_time_utc TEXT NULL,
                    expected_executable_name TEXT NULL,
                    capture_file_reference TEXT NULL,
                    capture_volume_serial INTEGER NULL,
                    capture_file_index INTEGER NULL,
                    reconciliation_state TEXT NOT NULL,
                    is_resolved INTEGER NOT NULL,
                    terminal_status TEXT NULL,
                    exit_code INTEGER NULL,
                    terminal_evidence TEXT NULL,
                    reason TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_servicing_ops_unresolved
                    ON servicing_operations (is_resolved, updated_at_ms DESC);

                CREATE INDEX IF NOT EXISTS idx_servicing_ops_request
                    ON servicing_operations (request_id);

                CREATE INDEX IF NOT EXISTS idx_servicing_ops_job
                    ON servicing_operations (job_id);
                """;
            mig6.ExecuteNonQuery();

            using var recordMig6 = conn.CreateCommand();
            recordMig6.Transaction = tx;
            recordMig6.CommandText = """
                INSERT INTO schema_migrations (version, applied_at_utc, description)
                VALUES (@ver, @ts, @desc);
                """;
            recordMig6.Parameters.AddWithValue("@ver", 6);
            recordMig6.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            recordMig6.Parameters.AddWithValue("@desc", "Add durable servicing_operations table for restart reconciliation (V-15)");
            recordMig6.ExecuteNonQuery();

            tx.Commit();
            currentVersion = 6;
        }

        if (currentVersion < 7)
        {
            using SqliteTransaction tx = conn.BeginTransaction();
            using var mig7 = conn.CreateCommand();
            mig7.Transaction = tx;
            mig7.CommandText = """
                CREATE TABLE IF NOT EXISTS software_update_operations (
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
                    reboot_evidence_established INTEGER NOT NULL DEFAULT 0,
                    descendant_evidence_corrupted INTEGER NOT NULL DEFAULT 0,
                    process_tree_observation_incomplete INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_sw_update_ops_unresolved
                    ON software_update_operations (is_resolved, updated_at_ms DESC);

                CREATE INDEX IF NOT EXISTS idx_sw_update_ops_package
                    ON software_update_operations (package_id, updated_at_ms DESC);
                """;
            mig7.ExecuteNonQuery();

            using var recordMig7 = conn.CreateCommand();
            recordMig7.Transaction = tx;
            recordMig7.CommandText = """
                INSERT INTO schema_migrations (version, applied_at_utc, description)
                VALUES (@ver, @ts, @desc);
                """;
            recordMig7.Parameters.AddWithValue("@ver", 7);
            recordMig7.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            recordMig7.Parameters.AddWithValue("@desc", "Add durable software_update_operations table for WinGet timeout and restart reconciliation (V-10 / 011C-R3)");
            recordMig7.ExecuteNonQuery();

            tx.Commit();
            currentVersion = 7;
        }

        if (currentVersion < 8)
        {
            using var tx = conn.BeginTransaction();
            // Some early v7 databases contain only the durable software-update tables.
            EnsureMaintenanceRunsTable(conn, tx);
            using var migration = conn.CreateCommand();
            migration.Transaction = tx;
            migration.CommandText = """
                ALTER TABLE maintenance_runs ADD COLUMN deletion_metrics_available INTEGER NULL;
                INSERT INTO schema_migrations(version, applied_at_utc, description)
                VALUES (8, @now, 'Preserve maintenance deletion metric availability');
                """;
            migration.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            migration.ExecuteNonQuery();
            tx.Commit();
            currentVersion = 8;
        }

        if (currentVersion < 9)
        {
            using var tx = conn.BeginTransaction();
            // Early v7 databases may lack the history table. Leave pre-migration dispositions NULL.
            EnsureSecurityUpdateRunsTable(conn, tx);
            using var migration = conn.CreateCommand();
            migration.Transaction = tx;
            migration.CommandText = """
                ALTER TABLE security_update_runs ADD COLUMN restart_disposition TEXT NULL;
                ALTER TABLE software_update_operations ADD COLUMN restart_disposition TEXT NULL;
                INSERT INTO schema_migrations(version, applied_at_utc, description)
                VALUES (9, @now, 'Preserve WinGet Windows restart dispositions');
                """;
            migration.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            migration.ExecuteNonQuery();
            tx.Commit();
            currentVersion = 9;
        }

        // Non-destructive column guard for any pre-R3 local v7 database created during 011C development.
        EnsureSoftwareUpdateRecoveryColumns(conn);

        lock (_statusSync)
        {
            _schemaVersion = currentVersion;
        }
    }

    private static void EnsureSecurityUpdateRunsTable(SqliteConnection conn, SqliteTransaction tx)
    {
        using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS security_update_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                operation_kind TEXT NOT NULL,
                target_id TEXT NOT NULL,
                display_name TEXT NOT NULL,
                status TEXT NOT NULL,
                started_at_utc TEXT NOT NULL,
                completed_at_utc TEXT NOT NULL,
                completed_at_ms INTEGER NOT NULL,
                duration_ms INTEGER NOT NULL,
                used_elevation INTEGER NOT NULL,
                exit_code INTEGER NULL,
                installed_version_before TEXT NULL,
                target_version TEXT NULL,
                installed_version_after TEXT NULL,
                restart_required INTEGER NOT NULL,
                data_source TEXT NOT NULL,
                summary TEXT NOT NULL,
                details_json TEXT NOT NULL,
                raw_output_excerpt TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_sec_completed
                ON security_update_runs (completed_at_ms DESC);

            CREATE INDEX IF NOT EXISTS idx_sec_target_completed
                ON security_update_runs (target_id, completed_at_ms DESC);
            """;
        command.ExecuteNonQuery();
    }

    private static void EnsureMaintenanceRunsTable(SqliteConnection conn, SqliteTransaction tx)
    {
        using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS maintenance_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                operation_id TEXT NOT NULL,
                category TEXT NOT NULL,
                display_name TEXT NOT NULL,
                status TEXT NOT NULL,
                started_at_utc TEXT NOT NULL,
                completed_at_utc TEXT NOT NULL,
                completed_at_ms INTEGER NOT NULL,
                duration_ms INTEGER NOT NULL,
                used_elevation INTEGER NOT NULL,
                exit_code INTEGER NULL,
                deleted_file_count INTEGER NOT NULL,
                deleted_bytes INTEGER NOT NULL,
                skipped_count INTEGER NOT NULL,
                failed_count INTEGER NOT NULL,
                restart_recommended INTEGER NOT NULL,
                data_source TEXT NOT NULL,
                summary TEXT NOT NULL,
                details_json TEXT NOT NULL,
                raw_output_excerpt TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_maint_completed
                ON maintenance_runs (completed_at_ms DESC);

            CREATE INDEX IF NOT EXISTS idx_maint_op_completed
                ON maintenance_runs (operation_id, completed_at_ms DESC);
            """;
        command.ExecuteNonQuery();
    }

    private static void EnsureSoftwareUpdateRecoveryColumns(SqliteConnection conn)
    {
        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(software_update_operations);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(1))
                {
                    existingCols.Add(reader.GetString(1));
                }
            }
        }

        if (existingCols.Count == 0)
        {
            return;
        }

        (string Col, string AlterSql)[] required =
        [
            ("boot_id", "ALTER TABLE software_update_operations ADD COLUMN boot_id INTEGER NULL;"),
            ("recovery_timestamp_utc", "ALTER TABLE software_update_operations ADD COLUMN recovery_timestamp_utc TEXT NULL;"),
            ("reboot_evidence_required", "ALTER TABLE software_update_operations ADD COLUMN reboot_evidence_required INTEGER NOT NULL DEFAULT 0;"),
            ("reboot_evidence_established", "ALTER TABLE software_update_operations ADD COLUMN reboot_evidence_established INTEGER NOT NULL DEFAULT 0;"),
            ("descendant_evidence_corrupted", "ALTER TABLE software_update_operations ADD COLUMN descendant_evidence_corrupted INTEGER NOT NULL DEFAULT 0;"),
            ("process_tree_observation_incomplete", "ALTER TABLE software_update_operations ADD COLUMN process_tree_observation_incomplete INTEGER NOT NULL DEFAULT 0;")
        ];

        foreach (var (col, sql) in required)
        {
            if (!existingCols.Contains(col))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = sql;
                alter.ExecuteNonQuery();
            }
        }
    }

    public void EnqueueTelemetryBatch(DateTimeOffset tickTimestampUtc, IReadOnlyList<PersistedTelemetrySample> samples)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        PersistedTelemetrySample[] copy = samples.Count == 0 ? Array.Empty<PersistedTelemetrySample>() : samples.ToArray();
        lock (_queueSync)
        {
            if (!_acceptingWrites || _writerExited)
            {
                return;
            }

            if (_telemetryQueue.Count >= _telemetryQueueCapacity)
            {
                TelemetryWorkItem dropped = _telemetryQueue.Dequeue();
                Interlocked.Increment(ref _droppedTelemetryBatchCount);
                Interlocked.Add(ref _droppedTelemetrySampleCount, dropped.Samples.Length);
            }

            long seq = ++_nextSeq;
            _telemetryQueue.Enqueue(new TelemetryWorkItem(seq, tickTimestampUtc, copy));
            SignalWriterLocked();
        }
    }

    public void RecordEvent(ActivityEventCreateRequest request)
    {
        _ = TryRecordEvent(request);
    }

    public PersistenceWriteResult TryRecordEvent(ActivityEventCreateRequest request)
    {
        if (request is null)
        {
            return new PersistenceWriteResult(false, "Activity event request is null.");
        }

        return EnqueueReliableWrite("write:activity", store => store.WriteActivityEventSync(request));
    }

    private PersistenceWriteResult EnqueueReliableWrite(string operationTag, Action<SqlitePersistenceStore> execute)
    {
        // R-011B-03: Guard against recursive persistence failure callbacks trying to re-enqueue writes.
        if (SuppressFailureCallbackRecursion.Value)
        {
            return new PersistenceWriteResult(false, "Skipped recursive persistence write inside a persistence failure callback.");
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return new PersistenceWriteResult(false, "Persistence store has been disposed.");
        }

        PersistenceFailureNotice? rejectionNotice = null;
        PersistenceWriteResult result;
        lock (_queueSync)
        {
            if (!_acceptingWrites || _writerExited)
            {
                string closedMsg = $"Persistence store is shutting down and rejected {operationTag}.";
                rejectionNotice = RecordWriteFailureLocked(operationTag, closedMsg, isReliableFailure: true, wasQueueRejection: true);
                RecordFailureMessageOnly(closedMsg);
                result = new PersistenceWriteResult(false, closedMsg);
            }
            else if (_reliableQueue.Count >= _reliableQueueCapacity)
            {
                // V-12 / R-011B-03: NEVER silently evict reliable activity or operation-result records!
                string msg = $"Reliable persistence queue is saturated ({_reliableQueueCapacity} pending items); incoming {operationTag} was rejected without evicting earlier records.";
                rejectionNotice = RecordWriteFailureLocked(operationTag, msg, isReliableFailure: true, wasQueueRejection: true);
                RecordFailureMessageOnly(msg);
                result = new PersistenceWriteResult(false, msg, QueueFull: true);
            }
            else
            {
                long seq = ++_nextSeq;
                _reliableQueue.Enqueue(new ReliableWorkItem(seq, operationTag, execute));
                SignalWriterLocked();
                result = new PersistenceWriteResult(true);
            }
        }

        if (rejectionNotice is not null)
        {
            NotifyPersistenceFailureNonRecursive(rejectionNotice);
        }

        return result;
    }

    public async Task<PersistenceFlushResult> TryFlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        TaskCompletionSource<PersistenceFlushResult>? tcs = null;
        bool awaitWriterShutdown = false;

        lock (_queueSync)
        {
            if (Volatile.Read(ref _disposed) != 0 && _writerExited)
            {
                int failed = _failedWritesSinceLastFlush;
                string? err = _lastFailureSinceLastFlush;
                return failed > 0
                    ? new PersistenceFlushResult(false, failed, err ?? "One or more persistence writes failed before disposal.")
                    : new PersistenceFlushResult(true, 0);
            }

            if (_writerExited)
            {
                return new PersistenceFlushResult(false, Math.Max(1, _failedWritesSinceLastFlush), _lastFailureSinceLastFlush ?? "Persistence writer loop terminated unexpectedly.");
            }

            if (_shutdownRequested)
            {
                // Shutdown is already queued; do not enqueue a Flush after Shutdown (which would never run).
                awaitWriterShutdown = true;
            }
            else
            {
                // R-011B-03-R2b / R-011B-03-R3: Enforce an explicit hard upper bound on retained flush barriers
                // while preserving strict monotonic sequence ordering and per-caller cancellation isolation.
                // Retained _controlQueue capacity invariant (hard upper bound = 2 * _controlQueueCapacity + 1):
                // - Bounded non-flush control items (Clear*, Retention, DurableServicingWrite): <= _controlQueueCapacity
                // - Retained Flush barriers (_pendingFlushCount):                               <= _controlQueueCapacity
                // - Reserved Shutdown slot (independent of flush/control saturation):           <= 1
                // Admission rules for Flush:
                // 1. If the TAIL of _controlQueue is already a Flush with identical barrier (Seq == _nextSeq), share it directly
                //    with zero sequence mutation and zero extra allocation.
                // 2. If _pendingFlushCount >= _controlQueueCapacity AND the TAIL of _controlQueue is a Flush, advancing that tail
                //    Flush's Seq to ++_nextSeq preserves strict monotonicity (no control item follows the tail) and covers all prior writes.
                // 3. If _pendingFlushCount >= _controlQueueCapacity and the TAIL is NOT a Flush (so safe coalescing would invert order
                //    across pending control work), reject admission explicitly without evicting or corrupting previously admitted work.
                // 4. Otherwise (_pendingFlushCount < _controlQueueCapacity), enqueue a new Flush barrier at the tail.
                ControlWorkItem? tailControl = _controlQueue.Last?.Value;
                if (tailControl is { Kind: ControlWorkKind.Flush, FlushTcs: not null } && tailControl.Seq == _nextSeq)
                {
                    tcs = tailControl.FlushTcs;
                }
                else if (_pendingFlushCount >= _controlQueueCapacity
                    && tailControl is { Kind: ControlWorkKind.Flush, FlushTcs: not null })
                {
                    tailControl.Seq = ++_nextSeq;
                    tcs = tailControl.FlushTcs;
                }
                else if (_pendingFlushCount >= _controlQueueCapacity)
                {
                    return new PersistenceFlushResult(
                        Succeeded: false,
                        FailedWriteCount: 0,
                        Error: $"Persistence flush queue is saturated ({_controlQueueCapacity} pending flush barriers) and safe tail coalescing is unavailable behind pending control work.");
                }
                else
                {
                    long seq = ++_nextSeq;
                    tcs = new TaskCompletionSource<PersistenceFlushResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var item = new ControlWorkItem
                    {
                        Seq = seq,
                        Kind = ControlWorkKind.Flush,
                        FlushTcs = tcs
                    };
                    EnqueueControlItemLocked(item);
                    _pendingFlushCount++;
                }
            }
        }

        if (awaitWriterShutdown)
        {
            await _writerLoopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_queueSync)
            {
                int failed = _shutdownFailedWriteCount;
                string? err = _shutdownLastError ?? _lastFailureSinceLastFlush;
                return failed > 0
                    ? new PersistenceFlushResult(false, failed, err ?? "One or more persistence writes failed before shutdown.")
                    : new PersistenceFlushResult(true, 0);
            }
        }

        // Per-caller cancellation isolation: NEVER cancel the shared FlushTcs; only cancel this caller's wait.
        return cancellationToken.CanBeCanceled
            ? await tcs!.Task.WaitAsync(cancellationToken).ConfigureAwait(false)
            : await tcs!.Task.ConfigureAwait(false);
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        PersistenceFlushResult res = await TryFlushAsync(cancellationToken).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            throw new PersistenceOperationException(
                res.Error ?? $"SQLite persistence flush detected {res.FailedWriteCount} failed write(s).");
        }
    }

    public Task<PersistenceWriteResult> SaveServicingOperationDurableAsync(
        DurableServicingOperationRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(new PersistenceWriteResult(false, "Persistence store has been disposed."));
        }

        TaskCompletionSource<PersistenceWriteResult> tcs;
        PersistenceFailureNotice? rejectionNotice = null;
        lock (_queueSync)
        {
            if (!_acceptingWrites || _writerExited)
            {
                return Task.FromResult(new PersistenceWriteResult(false, "Persistence store is shutting down and cannot persist servicing intent."));
            }

            if (_pendingBoundedControlCount >= _controlQueueCapacity)
            {
                string msg = $"Persistence control queue is saturated ({_controlQueueCapacity} pending items); critical servicing record could not be accepted.";
                rejectionNotice = RecordWriteFailureLocked("write:servicing", msg, isReliableFailure: true, wasQueueRejection: true);
                RecordFailureMessageOnly(msg);
                tcs = null!;
            }
            else
            {
                tcs = new TaskCompletionSource<PersistenceWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                long seq = ++_nextSeq;
                EnqueueControlItemLocked(new ControlWorkItem
                {
                    Seq = seq,
                    Kind = ControlWorkKind.DurableServicingWrite,
                    ServicingRecord = record,
                    DurableWriteTcs = tcs,
                    CountedInBoundedControl = true
                });
                _pendingBoundedControlCount++;
            }
        }

        if (rejectionNotice is not null)
        {
            NotifyPersistenceFailureNonRecursive(rejectionNotice);
            return Task.FromResult(new PersistenceWriteResult(false, rejectionNotice.Message, QueueFull: true));
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return tcs.Task;
        }

        return WaitWithCancellationAsync(tcs.Task, cancellationToken);
    }

    public PersistenceWriteResult SaveServicingOperationDurable(
        DurableServicingOperationRecord record,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _writerAbortCts.Token);
            timeoutCts.CancelAfter(DefaultSyncControlTimeout);
            return SaveServicingOperationDurableAsync(record, timeoutCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PersistenceWriteResult(false, "Durable servicing persistence was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return new PersistenceWriteResult(false, "Timed out waiting for durable servicing persistence acknowledgement.");
        }
        catch (Exception ex)
        {
            return new PersistenceWriteResult(false, $"Durable servicing persistence failed: {ex.Message}");
        }
    }

    public Task<PersistenceWriteResult> SaveSoftwareUpdateOperationDurableAsync(
        DurableSoftwareUpdateOperationRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(new PersistenceWriteResult(false, "Persistence store has been disposed."));
        }

        TaskCompletionSource<PersistenceWriteResult> tcs;
        PersistenceFailureNotice? rejectionNotice = null;
        lock (_queueSync)
        {
            if (!_acceptingWrites || _writerExited)
            {
                return Task.FromResult(new PersistenceWriteResult(false, "Persistence store is shutting down and cannot persist software update state."));
            }

            if (_pendingBoundedControlCount >= _controlQueueCapacity)
            {
                string msg = $"Persistence control queue is saturated ({_controlQueueCapacity} pending items); critical software update record could not be accepted.";
                rejectionNotice = RecordWriteFailureLocked("write:softwareUpdate", msg, isReliableFailure: true, wasQueueRejection: true);
                RecordFailureMessageOnly(msg);
                tcs = null!;
            }
            else
            {
                tcs = new TaskCompletionSource<PersistenceWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                long seq = ++_nextSeq;
                EnqueueControlItemLocked(new ControlWorkItem
                {
                    Seq = seq,
                    Kind = ControlWorkKind.DurableSoftwareUpdateWrite,
                    SoftwareUpdateRecord = record,
                    DurableWriteTcs = tcs,
                    CountedInBoundedControl = true
                });
                _pendingBoundedControlCount++;
            }
        }

        if (rejectionNotice is not null)
        {
            NotifyPersistenceFailureNonRecursive(rejectionNotice);
            return Task.FromResult(new PersistenceWriteResult(false, rejectionNotice.Message, QueueFull: true));
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return tcs.Task;
        }

        return WaitWithCancellationAsync(tcs.Task, cancellationToken);
    }

    public PersistenceWriteResult SaveSoftwareUpdateOperationDurable(
        DurableSoftwareUpdateOperationRecord record,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _writerAbortCts.Token);
            timeoutCts.CancelAfter(DefaultSyncControlTimeout);
            return SaveSoftwareUpdateOperationDurableAsync(record, timeoutCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PersistenceWriteResult(false, "Durable software update persistence was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return new PersistenceWriteResult(false, "Timed out waiting for durable software update persistence acknowledgement.");
        }
        catch (Exception ex)
        {
            return new PersistenceWriteResult(false, $"Durable software update persistence failed: {ex.Message}");
        }
    }

    private static async Task<PersistenceWriteResult> WaitWithCancellationAsync(
        Task<PersistenceWriteResult> task,
        CancellationToken cancellationToken)
    {
        var cancelTcs = new TaskCompletionSource<PersistenceWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration reg = cancellationToken.Register(() =>
            cancelTcs.TrySetResult(new PersistenceWriteResult(false, "Durable persistence operation cancelled before acknowledgement.")));
        Task<PersistenceWriteResult> completed = await Task.WhenAny(task, cancelTcs.Task).ConfigureAwait(false);
        return await completed.ConfigureAwait(false);
    }

    private async Task RunWriterLoopAsync()
    {
        try
        {
            while (true)
            {
                await _workSignal.WaitAsync(_writerAbortCts.Token).ConfigureAwait(false);
                lock (_queueSync)
                {
                    _workSignalPending = false;
                }

                while (true)
                {
                    (object? nextWork, List<TelemetryWorkItem>? supersededTelemetry) = DequeueNextOrderedWork();
                    if (nextWork is null)
                    {
                        break;
                    }

                    if (nextWork is ReliableWorkItem reliable)
                    {
                        try
                        {
                            _beforeOperationHook?.Invoke(reliable.OperationTag);
                            reliable.Execute(this);
                        }
                        catch (Exception ex)
                        {
                            HandleWriterItemFailure($"Reliable write '{reliable.OperationTag}' failed", ex, isReliableFailure: true);
                        }
                    }
                    else if (nextWork is TelemetryWorkItem telemetry)
                    {
                        ProcessTelemetryBatch(telemetry);
                    }
                    else if (nextWork is ControlWorkItem control)
                    {
                        bool exitLoop = ExecuteControlWorkItem(control, supersededTelemetry);
                        if (exitLoop)
                        {
                            return;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Abort requested after bounded shutdown timeout.
        }
        catch (Exception ex)
        {
            RecordFailure("Background SQLite writer loop terminated unexpectedly", ex, attemptEventLog: false);
            PersistenceFailureNotice notice;
            lock (_queueSync)
            {
                notice = RecordWriteFailureLocked("writer:loop", $"Writer loop crashed: {ex.Message}", isReliableFailure: true, wasQueueRejection: false);
            }
            NotifyPersistenceFailureNonRecursive(notice);
        }
        finally
        {
            FailRemainingControlItemsOnExit();
        }
    }

    private void ProcessTelemetryBatch(TelemetryWorkItem telemetry)
    {
        try
        {
            _beforeOperationHook?.Invoke("write:telemetry");
            WriteTelemetryBatchSync(telemetry.TickTimestampUtc, telemetry.Samples);
        }
        catch (Exception ex)
        {
            HandleWriterItemFailure("Telemetry batch write failed", ex, isReliableFailure: false);
        }
    }

    private (object? Work, List<TelemetryWorkItem>? SupersededTelemetry) DequeueNextOrderedWork()
    {
        lock (_queueSync)
        {
            while (true)
            {
                // Safety net: cancelled clears are physically unlinked immediately upon cancellation,
                // so any cancelled head encountered here is also discarded without executing.
                while (_controlQueue.First is { Value: { Kind: ControlWorkKind.ClearTelemetry or ControlWorkKind.ClearActivity, ClearState: ClearOperationState.CancelledBeforeExecution } })
                {
                    ControlWorkItem cancelled = DequeueControlLocked();
                    cancelled.ClearTcs?.TrySetResult(new ClearDataResult(
                        cancelled.Kind == ControlWorkKind.ClearTelemetry ? "telemetry" : "activity",
                        false,
                        0,
                        "Clear operation was cancelled before execution.",
                        ClearOperationState.CancelledBeforeExecution));
                }

                ControlWorkItem? ctrlHead = _controlQueue.First?.Value;
                bool hasControl = ctrlHead is not null;
                bool hasReliable = _reliableQueue.TryPeek(out ReliableWorkItem? relHead);
                bool hasTelemetry = _telemetryQueue.TryPeek(out TelemetryWorkItem? telHead);

                if (!hasControl && !hasReliable && !hasTelemetry)
                {
                    return (null, null);
                }

                if (hasControl && ctrlHead is not null)
                {
                    switch (ctrlHead.Kind)
                    {
                        case ControlWorkKind.DurableServicingWrite:
                        case ControlWorkKind.DurableSoftwareUpdateWrite:
                            // Critical servicing/update safety writes never wait behind lossy telemetry bursts.
                            return (DequeueControlLocked(), null);

                        case ControlWorkKind.ClearTelemetry:
                        {
                            // Drain reliable writes queued before the clear first, then supersede all pre-clear telemetry atomically.
                            if (hasReliable && relHead is not null && relHead.Seq < ctrlHead.Seq)
                            {
                                return (_reliableQueue.Dequeue(), null);
                            }

                            ControlWorkItem dequeued = DequeueControlLocked();
                            dequeued.ClearState = ClearOperationState.InProgress;
                            var superseded = new List<TelemetryWorkItem>();
                            while (_telemetryQueue.TryPeek(out TelemetryWorkItem? preClearTel) && preClearTel.Seq < dequeued.Seq)
                            {
                                superseded.Add(_telemetryQueue.Dequeue());
                            }
                            return (dequeued, superseded);
                        }

                        case ControlWorkKind.ClearActivity:
                        {
                            // Ensure all reliable writes queued before ClearActivity execute prior to DELETE so they cannot resurrect.
                            if (hasReliable && relHead is not null && relHead.Seq < ctrlHead.Seq)
                            {
                                return (_reliableQueue.Dequeue(), null);
                            }

                            ControlWorkItem dequeued = DequeueControlLocked();
                            dequeued.ClearState = ClearOperationState.InProgress;
                            return (dequeued, null);
                        }

                        case ControlWorkKind.Flush:
                        case ControlWorkKind.Retention:
                            if (hasReliable && relHead is not null && relHead.Seq < ctrlHead.Seq)
                            {
                                return (_reliableQueue.Dequeue(), null);
                            }
                            if (hasTelemetry && telHead is not null && telHead.Seq < ctrlHead.Seq)
                            {
                                return (_telemetryQueue.Dequeue(), null);
                            }
                            return (DequeueControlLocked(), null);

                        case ControlWorkKind.Shutdown:
                            // Prioritize draining all reliable writes ahead of lossy telemetry during bounded shutdown.
                            if (hasReliable && relHead is not null && relHead.Seq < ctrlHead.Seq)
                            {
                                return (_reliableQueue.Dequeue(), null);
                            }
                            if (hasTelemetry && telHead is not null && telHead.Seq < ctrlHead.Seq)
                            {
                                return (_telemetryQueue.Dequeue(), null);
                            }
                            return (DequeueControlLocked(), null);
                    }
                }

                // No blocking control barrier ahead: reliable writes always execute ahead of lossy telemetry.
                if (hasReliable)
                {
                    return (_reliableQueue.Dequeue(), null);
                }

                if (hasTelemetry)
                {
                    return (_telemetryQueue.Dequeue(), null);
                }

                return (null, null);
            }
        }
    }

    private ControlWorkItem DequeueControlLocked()
    {
        LinkedListNode<ControlWorkItem> first = _controlQueue.First!;
        ControlWorkItem item = first.Value;
        _controlQueue.RemoveFirst();
        item.QueueNode = null;
        if (item.CountedInBoundedControl)
        {
            item.CountedInBoundedControl = false;
            _pendingBoundedControlCount = Math.Max(0, _pendingBoundedControlCount - 1);
        }
        if (item.Kind == ControlWorkKind.Flush)
        {
            _pendingFlushCount = Math.Max(0, _pendingFlushCount - 1);
        }
        return item;
    }

    private bool ExecuteControlWorkItem(ControlWorkItem control, List<TelemetryWorkItem>? supersededTelemetry)
    {
        switch (control.Kind)
        {
            case ControlWorkKind.Flush:
            {
                int failedCount;
                string? failureError;
                lock (_queueSync)
                {
                    failedCount = _failedWritesSinceLastFlush;
                    failureError = _lastFailureSinceLastFlush;
                    _failedWritesSinceLastFlush = 0;
                    _lastFailureSinceLastFlush = null;
                }

                if (failedCount > 0)
                {
                    control.FlushTcs?.TrySetResult(new PersistenceFlushResult(
                        Succeeded: false,
                        FailedWriteCount: failedCount,
                        Error: failureError ?? $"Flush completed after {failedCount} write failure(s)."));
                }
                else
                {
                    control.FlushTcs?.TrySetResult(new PersistenceFlushResult(Succeeded: true, FailedWriteCount: 0));
                }
                return false;
            }

            case ControlWorkKind.ClearTelemetry:
            {
                ClearDataResult res = ExecuteClearTelemetrySync();
                if (res.Cleared && control.OnClearCommitted is not null)
                {
                    try { control.OnClearCommitted(); }
                    catch (Exception ex)
                    {
                        HandleWriterItemFailure("Session history invalidation after committed telemetry clear failed", ex, isReliableFailure: true);
                        res = res with { Message = $"{res.Message} Session history invalidation failed: {ex.Message}" };
                    }
                }
                PersistenceFailureNotice? failNotice = null;
                lock (_queueSync)
                {
                    control.ClearState = res.Cleared ? ClearOperationState.Committed : ClearOperationState.Failed;
                    control.CompletedClearResult = res;
                    if (!res.Cleared)
                    {
                        failNotice = RecordWriteFailureLocked("clear:telemetry", res.Message, isReliableFailure: true, wasQueueRejection: false);
                    }
                }
                if (failNotice is not null)
                {
                    NotifyPersistenceFailureNonRecursive(failNotice);
                }
                if (!res.Cleared && supersededTelemetry is not null)
                {
                    foreach (TelemetryWorkItem batch in supersededTelemetry) ProcessTelemetryBatch(batch);
                }
                control.ClearTcs?.TrySetResult(res);
                return false;
            }

            case ControlWorkKind.ClearActivity:
            {
                ClearDataResult res = ExecuteClearActivitySync();
                PersistenceFailureNotice? failNotice = null;
                lock (_queueSync)
                {
                    control.ClearState = res.Cleared ? ClearOperationState.Committed : ClearOperationState.Failed;
                    control.CompletedClearResult = res;
                    if (!res.Cleared)
                    {
                        failNotice = RecordWriteFailureLocked("clear:activity", res.Message, isReliableFailure: true, wasQueueRejection: false);
                    }
                }
                if (failNotice is not null)
                {
                    NotifyPersistenceFailureNonRecursive(failNotice);
                }
                control.ClearTcs?.TrySetResult(res);
                return false;
            }

            case ControlWorkKind.DurableServicingWrite:
            {
                PersistenceWriteResult writeRes = ExecuteUpsertServicingOperationSync(control.ServicingRecord!);
                PersistenceFailureNotice? failNotice = null;
                if (!writeRes.Succeeded)
                {
                    lock (_queueSync)
                    {
                        failNotice = RecordWriteFailureLocked("write:servicing", writeRes.Error ?? "Durable servicing write failed.", isReliableFailure: true, wasQueueRejection: false);
                    }
                    NotifyPersistenceFailureNonRecursive(failNotice);
                }
                control.DurableWriteTcs?.TrySetResult(writeRes);
                return false;
            }

            case ControlWorkKind.DurableSoftwareUpdateWrite:
            {
                PersistenceWriteResult writeRes = ExecuteUpsertSoftwareUpdateOperationSync(control.SoftwareUpdateRecord!);
                PersistenceFailureNotice? failNotice = null;
                if (!writeRes.Succeeded)
                {
                    lock (_queueSync)
                    {
                        failNotice = RecordWriteFailureLocked("write:softwareUpdate", writeRes.Error ?? "Durable software update write failed.", isReliableFailure: true, wasQueueRejection: false);
                    }
                    NotifyPersistenceFailureNonRecursive(failNotice);
                }
                control.DurableWriteTcs?.TrySetResult(writeRes);
                return false;
            }

            case ControlWorkKind.Retention:
            {
                int removed = ExecuteRetentionSync(control.RetentionNowUtc);
                control.RetentionTcs?.TrySetResult(removed);
                return false;
            }

            case ControlWorkKind.Shutdown:
            {
                control.ShutdownTcs?.TrySetResult(true);
                return true;
            }

            default:
                return false;
        }
    }

    private void FailRemainingControlItemsOnExit()
    {
        List<ControlWorkItem> remaining;
        string reason;
        lock (_queueSync)
        {
            _writerExited = true;
            remaining = new List<ControlWorkItem>(_controlQueue);
            foreach (ControlWorkItem c in remaining)
            {
                c.QueueNode = null;
            }
            _controlQueue.Clear();
            _pendingBoundedControlCount = 0;
            _pendingFlushCount = 0;
            reason = _lastFailureSinceLastFlush ?? _shutdownLastError ?? "SQLite persistence writer exited before completing pending control operations.";
        }

        foreach (ControlWorkItem item in remaining)
        {
            item.FlushTcs?.TrySetResult(new PersistenceFlushResult(false, 1, reason));
            item.ClearTcs?.TrySetResult(new ClearDataResult(
                item.Kind == ControlWorkKind.ClearTelemetry ? "telemetry" : "activity",
                false,
                0,
                reason,
                ClearOperationState.Failed));
            item.DurableWriteTcs?.TrySetResult(new PersistenceWriteResult(false, reason));
            item.RetentionTcs?.TrySetResult(0);
            item.ShutdownTcs?.TrySetResult(false);
        }
    }

    private PersistenceFailureNotice RecordWriteFailureLocked(
        string operationTag,
        string message,
        bool isReliableFailure,
        bool wasQueueRejection)
    {
        long totalFailed = Interlocked.Increment(ref _totalFailedWriteCount);
        if (isReliableFailure)
        {
            Interlocked.Increment(ref _reliableFailureCount);
        }

        _failedWritesSinceLastFlush++;
        _lastFailureSinceLastFlush = message;
        if (_shutdownRequested || isReliableFailure)
        {
            _shutdownFailedWriteCount++;
            _shutdownLastError = message;
        }

        var notice = new PersistenceFailureNotice(
            OccurredAtUtc: DateTimeOffset.UtcNow,
            OperationTag: operationTag,
            Message: message,
            WasQueueRejection: wasQueueRejection,
            IsReliableWrite: isReliableFailure,
            TotalFailedWriteCount: totalFailed);

        lock (_statusSync)
        {
            _recentFailures.Enqueue(notice);
            while (_recentFailures.Count > MaxRecentFailures)
            {
                _recentFailures.Dequeue();
            }
        }

        return notice;
    }

    private void NotifyPersistenceFailureNonRecursive(PersistenceFailureNotice notice)
    {
        Action<PersistenceFailureNotice>? handlers = PersistenceFailureOccurred;
        if (handlers is null)
        {
            return;
        }

        bool previous = SuppressFailureCallbackRecursion.Value;
        SuppressFailureCallbackRecursion.Value = true;
        try
        {
            foreach (Delegate d in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<PersistenceFailureNotice>)d)(notice);
                }
                catch
                {
                    // Failure observers must never crash the writer loop or producer.
                }
            }
        }
        finally
        {
            SuppressFailureCallbackRecursion.Value = previous;
        }
    }

    private void HandleWriterItemFailure(string context, Exception ex, bool isReliableFailure)
    {
        RecordFailure(context, ex, attemptEventLog: false);
        string msg = $"{context}: {ex.Message}";
        PersistenceFailureNotice notice;
        lock (_queueSync)
        {
            notice = RecordWriteFailureLocked(context, msg, isReliableFailure, wasQueueRejection: false);
        }
        NotifyPersistenceFailureNonRecursive(notice);
    }

    private void WriteTelemetryBatchSync(DateTimeOffset tickTimestampUtc, IReadOnlyList<PersistedTelemetrySample> samples)
    {
        using SqliteConnection conn = OpenConfiguredConnection();
        using SqliteTransaction tx = conn.BeginTransaction();

        long tickMs = tickTimestampUtc.ToUnixTimeMilliseconds();
        using (var tickCmd = conn.CreateCommand())
        {
            tickCmd.Transaction = tx;
            tickCmd.CommandText = """
                INSERT OR IGNORE INTO telemetry_sample_ticks (timestamp_ms, timestamp_utc)
                VALUES (@tsMs, @tsUtc);
                """;
            tickCmd.Parameters.AddWithValue("@tsMs", tickMs);
            tickCmd.Parameters.AddWithValue("@tsUtc", tickTimestampUtc.ToString("O"));
            tickCmd.ExecuteNonQuery();
        }

        if (samples.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO telemetry_samples (
                    timestamp_utc, timestamp_ms, hardware_id, hardware_name, hardware_role,
                    sensor_id, metric_type, value, unit, data_source)
                VALUES (
                    @tsUtc, @tsMs, @hwId, @hwName, @hwRole,
                    @sensorId, @metricType, @val, @unit, @src);
                """;

            var pTsUtc = cmd.Parameters.Add("@tsUtc", SqliteType.Text);
            var pTsMs = cmd.Parameters.Add("@tsMs", SqliteType.Integer);
            var pHwId = cmd.Parameters.Add("@hwId", SqliteType.Text);
            var pHwName = cmd.Parameters.Add("@hwName", SqliteType.Text);
            var pHwRole = cmd.Parameters.Add("@hwRole", SqliteType.Text);
            var pSensorId = cmd.Parameters.Add("@sensorId", SqliteType.Text);
            var pMetricType = cmd.Parameters.Add("@metricType", SqliteType.Text);
            var pVal = cmd.Parameters.Add("@val", SqliteType.Real);
            var pUnit = cmd.Parameters.Add("@unit", SqliteType.Text);
            var pSrc = cmd.Parameters.Add("@src", SqliteType.Text);
            cmd.Prepare();

            foreach (PersistedTelemetrySample s in samples)
            {
                if (!double.IsFinite(s.Value)) continue;

                pTsUtc.Value = s.TimestampUtc.ToString("O");
                pTsMs.Value = s.TimestampUtc.ToUnixTimeMilliseconds();
                pHwId.Value = s.HardwareId;
                pHwName.Value = s.HardwareName;
                pHwRole.Value = s.HardwareRole;
                // Pre-013D rows lack whole-inventory identity verification. Keep their stored keys intact.
                pSensorId.Value = VerifiedStorageSensorId(s.SensorId);
                pMetricType.Value = s.MetricType;
                pVal.Value = s.Value;
                pUnit.Value = s.Unit;
                pSrc.Value = s.DataSource;
                cmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
        MarkHealthy();
    }

    private void WriteActivityEventSync(ActivityEventCreateRequest req)
    {
        using SqliteConnection conn = OpenConfiguredConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        InsertActivityRow(conn, tx, req);
        tx.Commit();
        MarkHealthy();
    }

    private static void InsertActivityRow(SqliteConnection conn, SqliteTransaction? tx, ActivityEventCreateRequest req)
    {
        DateTimeOffset ts = req.TimestampUtc ?? DateTimeOffset.UtcNow;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO activity_events (
                timestamp_utc, timestamp_ms, category, severity, event_type,
                title, description, result, details)
            VALUES (
                @tsUtc, @tsMs, @cat, @sev, @type,
                @title, @desc, @res, @details);
            """;
        cmd.Parameters.AddWithValue("@tsUtc", ts.ToString("O"));
        cmd.Parameters.AddWithValue("@tsMs", ts.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@cat", req.Category.ToString());
        cmd.Parameters.AddWithValue("@sev", req.Severity.ToString());
        cmd.Parameters.AddWithValue("@type", req.EventType);
        cmd.Parameters.AddWithValue("@title", req.Title);
        cmd.Parameters.AddWithValue("@desc", req.Description);
        cmd.Parameters.AddWithValue("@res", req.Result.ToString());
        cmd.Parameters.AddWithValue("@details", (object?)req.Details ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<HistorySamplePoint> LoadRecentHistoryPoints(TimeSpan window, DateTimeOffset? nowUtc = null)
    {
        try
        {
            DateTimeOffset end = nowUtc ?? DateTimeOffset.UtcNow;
            long cutoffMs = (end - window).ToUnixTimeMilliseconds();
            long endMs = end.ToUnixTimeMilliseconds();

            using SqliteConnection conn = OpenConfiguredConnection();
            // All range queries share one WAL snapshot while new samples continue to arrive.
            using var readSnapshot = conn.BeginTransaction(deferred: true);

            // Load recent ticks so missing-data gaps are faithfully preserved across restarts.
            var ticks = new List<long>();
            using (var tickCmd = conn.CreateCommand())
            {
                tickCmd.CommandText = """
                    SELECT timestamp_ms
                    FROM telemetry_sample_ticks
                    WHERE timestamp_ms >= @cutoff AND timestamp_ms <= @end
                    ORDER BY timestamp_ms ASC
                    LIMIT 1800;
                    """;
                tickCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
                tickCmd.Parameters.AddWithValue("@end", endMs);
                using var reader = tickCmd.ExecuteReader();
                while (reader.Read())
                {
                    ticks.Add(reader.GetInt64(0));
                }
            }

            if (ticks.Count == 0)
            {
                return Array.Empty<HistorySamplePoint>();
            }

            var valuesByTick = new Dictionary<long, Dictionary<string, double>>();
            var gpuTempsByTick = new Dictionary<long, Dictionary<string, double?>>();
            var gpuUtilsByTick = new Dictionary<long, Dictionary<string, double?>>();
            var integratedAdapterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dedicatedAdapterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var valCmd = conn.CreateCommand())
            {
                valCmd.CommandText = """
                    SELECT timestamp_ms, sensor_id, hardware_id, hardware_role, value
                    FROM telemetry_samples
                    WHERE timestamp_ms >= @cutoff AND timestamp_ms <= @end
                      AND (
                        sensor_id IN (
                          'cpu:temperature:primary',
                          'cpu:utilization:total',
                          'gpu:integrated:temperature',
                          'gpu:integrated:utilization',
                          'gpu:dedicated:temperature',
                          'gpu:dedicated:utilization',
                          'memory:utilization'
                        )
                        OR sensor_id LIKE 'gpu:adapter:%:temperature'
                        OR sensor_id LIKE 'gpu:adapter:%:utilization'
                        OR sensor_id LIKE 'gpu:verified-adapter:%:temperature'
                        OR sensor_id LIKE 'gpu:verified-adapter:%:utilization'
                      )
                    ORDER BY timestamp_ms ASC;
                    """;
                valCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
                valCmd.Parameters.AddWithValue("@end", endMs);
                using var reader = valCmd.ExecuteReader();
                while (reader.Read())
                {
                    long tsMs = reader.GetInt64(0);
                    string sid = reader.GetString(1);
                    string hwId = reader.GetString(2);
                    string hwRole = reader.GetString(3);
                    double val = reader.GetDouble(4);

                    if (TryParseGpuAdapterSensorId(sid, out string adapterId, out string metricSuffix))
                    {
                        string keyId = !string.IsNullOrWhiteSpace(adapterId) ? adapterId : hwId;
                        // R1 (V-19): Never project session-local/unverified LUID or index keys from SQLite into cross-session adapter history.
                        if (!TelemetryPersistenceExtractor.IsVerifiedPersistentGpuHardwareId(keyId))
                        {
                            continue;
                        }
                        if (sid.StartsWith("gpu:adapter:", StringComparison.Ordinal)) keyId = LegacyGpuSeriesPrefix + keyId;
                        else if (hwRole.Equals("IntegratedGpu", StringComparison.OrdinalIgnoreCase)) integratedAdapterIds.Add(keyId);
                        else if (hwRole.Equals("DedicatedGpu", StringComparison.OrdinalIgnoreCase)) dedicatedAdapterIds.Add(keyId);

                        if (metricSuffix == "temperature")
                        {
                            if (!gpuTempsByTick.TryGetValue(tsMs, out var tMap))
                            {
                                tMap = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
                                gpuTempsByTick[tsMs] = tMap;
                            }
                            tMap[keyId] = val;
                        }
                        else if (metricSuffix == "utilization")
                        {
                            if (!gpuUtilsByTick.TryGetValue(tsMs, out var uMap))
                            {
                                uMap = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
                                gpuUtilsByTick[tsMs] = uMap;
                            }
                            uMap[keyId] = val;
                        }
                        continue;
                    }

                    if (!valuesByTick.TryGetValue(tsMs, out var dict))
                    {
                        dict = new Dictionary<string, double>(StringComparer.Ordinal);
                        valuesByTick[tsMs] = dict;
                    }
                    dict[sid] = val;
                }
            }

            string? singleIntegratedId = integratedAdapterIds.Count == 1 ? integratedAdapterIds.First() : null;
            string? singleDedicatedId = dedicatedAdapterIds.Count == 1 ? dedicatedAdapterIds.First() : null;

            // Select one source for the compatibility primary series across the whole hydrated window.
            string? primaryId = singleDedicatedId ?? singleIntegratedId
                ?? dedicatedAdapterIds.Concat(integratedAdapterIds).Order(StringComparer.Ordinal).FirstOrDefault()
                ?? gpuTempsByTick.Values.Concat(gpuUtilsByTick.Values).SelectMany(values => values.Keys)
                    .Order(StringComparer.Ordinal).FirstOrDefault();
            if (primaryId is null)
            {
                string role = valuesByTick.Values.Any(values => values.Keys.Any(k => k.StartsWith("gpu:dedicated:", StringComparison.Ordinal)))
                    ? "dedicated" : "integrated";
                primaryId = LegacyGpuSeriesPrefix + "role:" + role;
            }

            var result = new List<HistorySamplePoint>(ticks.Count + 8);
            const long gapThresholdMs = 90_000; // > 90s between 30s ticks indicates downtime / restart gap

            for (int i = 0; i < ticks.Count; i++)
            {
                long tsMs = ticks[i];
                if (i > 0 && tsMs - ticks[i - 1] > gapThresholdMs)
                {
                    // Explicit null gap marker prevents SVG lines from bridging across restarts/outages.
                    long gapMid = ticks[i - 1] + ((tsMs - ticks[i - 1]) / 2);
                    result.Add(new HistorySamplePoint(DateTimeOffset.FromUnixTimeMilliseconds(gapMid), null, null, null, null, null));
                }

                valuesByTick.TryGetValue(tsMs, out var map);
                gpuTempsByTick.TryGetValue(tsMs, out var tByDevice);
                gpuUtilsByTick.TryGetValue(tsMs, out var uByDevice);

                double? cpuT = GetOpt(map, "cpu:temperature:primary");
                double? cpuU = GetOpt(map, "cpu:utilization:total");
                // Keep hydrated legacy role rows separate from current-session role and device samples.
                foreach (var role in new[] { "integrated", "dedicated" })
                {
                    if (GetOpt(map, $"gpu:{role}:temperature") is double legacyTemp)
                        (tByDevice ??= new(StringComparer.OrdinalIgnoreCase))[LegacyGpuSeriesPrefix + "role:" + role] = legacyTemp;
                    if (GetOpt(map, $"gpu:{role}:utilization") is double legacyUtil)
                        (uByDevice ??= new(StringComparer.OrdinalIgnoreCase))[LegacyGpuSeriesPrefix + "role:" + role] = legacyUtil;
                }
                double? igpuT = singleIntegratedId is null ? null : tByDevice?.GetValueOrDefault(singleIntegratedId);
                double? igpuU = singleIntegratedId is null ? null : uByDevice?.GetValueOrDefault(singleIntegratedId);
                double? dgpuT = singleDedicatedId is null ? null : tByDevice?.GetValueOrDefault(singleDedicatedId);
                double? dgpuU = singleDedicatedId is null ? null : uByDevice?.GetValueOrDefault(singleDedicatedId);
                double? memU = GetOpt(map, "memory:utilization");

                double? primaryGpuT = tByDevice?.GetValueOrDefault(primaryId);
                double? primaryGpuU = uByDevice?.GetValueOrDefault(primaryId);

                result.Add(new HistorySamplePoint(
                    Timestamp: DateTimeOffset.FromUnixTimeMilliseconds(tsMs),
                    CpuTemperature: cpuT,
                    CpuUtilization: cpuU,
                    PrimaryGpuTemperature: primaryGpuT,
                    PrimaryGpuUtilization: primaryGpuU,
                    MemoryUtilization: memU,
                    IntegratedGpuTemperature: igpuT,
                    IntegratedGpuUtilization: igpuU,
                    DedicatedGpuTemperature: dgpuT,
                    DedicatedGpuUtilization: dgpuU,
                    GpuTemperaturesByDeviceId: tByDevice,
                    GpuUtilizationsByDeviceId: uByDevice));
            }

            return result;
        }
        catch (Exception ex)
        {
            RecordFailure("Failed to hydrate recent history from SQLite", ex, attemptEventLog: false);
            return Array.Empty<HistorySamplePoint>();
        }
    }

    public TelemetryHistoryResponse QueryPersistedHistory(string range, DateTimeOffset? nowUtc = null)
    {
        string normalized = (range ?? string.Empty).Trim().ToLowerInvariant();
        (TimeSpan duration, long bucketMs) = normalized switch
        {
            "5m" => (TimeSpan.FromMinutes(5), 30_000L),
            "15m" => (TimeSpan.FromMinutes(15), 30_000L),
            "1h" => (TimeSpan.FromHours(1), 60_000L),
            "24h" => (TimeSpan.FromHours(24), 5 * 60_000L),   // max ~288 buckets
            "7d" => (TimeSpan.FromDays(7), 30 * 60_000L),     // max ~336 buckets
            _ => (TimeSpan.Zero, 0L)
        };

        DateTimeOffset end = nowUtc ?? DateTimeOffset.UtcNow;
        if (duration <= TimeSpan.Zero)
        {
            return new TelemetryHistoryResponse(
                normalized, false, $"Unsupported historical range '{range}'.",
                end, null, null, Array.Empty<HistorySamplePoint>(),
                new Dictionary<string, MetricSessionStats>(StringComparer.Ordinal),
                IsPersisted: true);
        }

        try
        {
            long cutoffMs = (end - duration).ToUnixTimeMilliseconds();
            long endMs = end.ToUnixTimeMilliseconds();

            using SqliteConnection conn = OpenConfiguredConnection();
            // All range queries share one WAL snapshot while new samples continue to arrive.
            using var readSnapshot = conn.BeginTransaction(deferred: true);

            // 1. Discover latest tick timestamp in this window for exact V-25 Current semantics.
            long? latestTickMs = QueryLatestTickTimestampMs(conn, cutoffMs, endMs);

            // 2. Discover per-adapter GPU identities & legacy role-level history cleanly without cross-attribution (V-19).
            var gpuNamesByDeviceId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var gpuRolesByDeviceId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var adapterCmd = conn.CreateCommand())
            {
                adapterCmd.CommandText = """
                    SELECT hardware_id, hardware_name, hardware_role, sensor_id LIKE 'gpu:adapter:%' AS legacy, MAX(timestamp_ms)
                    FROM telemetry_samples
                    WHERE timestamp_ms >= @cutoff AND timestamp_ms <= @end
                      AND (sensor_id LIKE 'gpu:verified-adapter:%' OR sensor_id LIKE 'gpu:adapter:%')
                    GROUP BY hardware_id, hardware_role, legacy;
                    """;
                adapterCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
                adapterCmd.Parameters.AddWithValue("@end", endMs);
                using var reader = adapterCmd.ExecuteReader();
                while (reader.Read())
                {
                    string hwId = reader.GetString(0);
                    string hwName = reader.GetString(1);
                    string hwRole = reader.GetString(2);
                    // R1 (V-19): Only expose verified persistent hardware identities as cross-session per-adapter history.
                    if (TelemetryPersistenceExtractor.IsVerifiedPersistentGpuHardwareId(hwId))
                    {
                        if (reader.GetBoolean(3))
                            gpuNamesByDeviceId[LegacyGpuSeriesPrefix + hwId] = $"Unverified historical series ({hwName})";
                        else
                        {
                            gpuNamesByDeviceId[hwId] = hwName;
                            gpuRolesByDeviceId[hwId] = hwRole;
                        }
                    }
                }
            }

            var integratedAdapterIds = gpuRolesByDeviceId
                .Where(kv => kv.Value.Equals("IntegratedGpu", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            var dedicatedAdapterIds = gpuRolesByDeviceId
                .Where(kv => kv.Value.Equals("DedicatedGpu", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();

            string? singleIntegratedId = integratedAdapterIds.Count == 1 ? integratedAdapterIds[0] : null;
            string? singleDedicatedId = dedicatedAdapterIds.Count == 1 ? dedicatedAdapterIds[0] : null;

            bool hasLegacyIntegrated = HasSamplesForSensorPrefix(conn, "gpu:integrated:", cutoffMs, endMs);
            bool hasLegacyDedicated = HasSamplesForSensorPrefix(conn, "gpu:dedicated:", cutoffMs, endMs);
            bool hasLegacyRoleGpuHistory = hasLegacyIntegrated || hasLegacyDedicated;

            string? igpuName = hasLegacyIntegrated
                ? QueryLatestHardwareName(conn, "gpu:integrated:", cutoffMs, endMs)
                : singleIntegratedId is null ? null : gpuNamesByDeviceId[singleIntegratedId];
            string? dgpuName = hasLegacyDedicated
                ? QueryLatestHardwareName(conn, "gpu:dedicated:", cutoffMs, endMs)
                : singleDedicatedId is null ? null : gpuNamesByDeviceId[singleDedicatedId];
            // Select the compatibility primary series once per window for both metrics.
            string? primaryId = singleDedicatedId ?? singleIntegratedId
                ?? gpuNamesByDeviceId.Keys.Order(StringComparer.Ordinal).FirstOrDefault();
            string primaryKey = hasLegacyDedicated || singleDedicatedId is not null ? "gpu:dedicated"
                : hasLegacyIntegrated || singleIntegratedId is not null ? "gpu:integrated"
                : primaryId is not null ? $"gpu:adapter:{primaryId}" : "gpu:dedicated";
            string? primaryGpuName = primaryKey switch
            {
                "gpu:dedicated" => dgpuName,
                "gpu:integrated" => igpuName,
                _ => gpuNamesByDeviceId[primaryId!]
            };

            // 3. Query bucketed tick timestamps (preserving gaps when ticks are missing).
            var bucketList = new List<long>();
            using (var tickCmd = conn.CreateCommand())
            {
                tickCmd.CommandText = """
                    SELECT (timestamp_ms / @bucketMs) * @bucketMs AS b
                    FROM telemetry_sample_ticks
                    WHERE timestamp_ms >= @cutoff AND timestamp_ms <= @end
                    GROUP BY b
                    ORDER BY b ASC
                    LIMIT 500;
                    """;
                tickCmd.Parameters.AddWithValue("@bucketMs", bucketMs);
                tickCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
                tickCmd.Parameters.AddWithValue("@end", endMs);
                using var reader = tickCmd.ExecuteReader();
                while (reader.Read())
                {
                    bucketList.Add(reader.GetInt64(0));
                }
            }

            // 4. Query downsampled averages per bucket per sensor (core + legacy role + per-adapter GPU).
            var byBucket = new Dictionary<long, Dictionary<string, double>>();
            var gpuTempsByBucket = new Dictionary<long, Dictionary<string, double?>>();
            var gpuUtilsByBucket = new Dictionary<long, Dictionary<string, double?>>();
            using (var aggCmd = conn.CreateCommand())
            {
                aggCmd.CommandText = """
                    SELECT (timestamp_ms / @bucketMs) * @bucketMs AS b, sensor_id, AVG(value)
                    FROM telemetry_samples
                    WHERE timestamp_ms >= @cutoff AND timestamp_ms <= @end
                      AND (
                        sensor_id IN (
                          'cpu:temperature:primary',
                          'cpu:utilization:total',
                          'gpu:integrated:temperature',
                          'gpu:integrated:utilization',
                          'gpu:dedicated:temperature',
                          'gpu:dedicated:utilization',
                          'memory:utilization'
                        )
                        OR sensor_id LIKE 'gpu:adapter:%:temperature'
                        OR sensor_id LIKE 'gpu:adapter:%:utilization'
                        OR sensor_id LIKE 'gpu:verified-adapter:%:temperature'
                        OR sensor_id LIKE 'gpu:verified-adapter:%:utilization'
                      )
                    GROUP BY b, sensor_id
                    ORDER BY b ASC;
                    """;
                aggCmd.Parameters.AddWithValue("@bucketMs", bucketMs);
                aggCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
                aggCmd.Parameters.AddWithValue("@end", endMs);
                using var reader = aggCmd.ExecuteReader();
                while (reader.Read())
                {
                    long b = reader.GetInt64(0);
                    string sid = reader.GetString(1);
                    double avgVal = Math.Round(reader.GetDouble(2), 2);

                    if (TryParseGpuAdapterSensorId(sid, out string adapterId, out string metricSuffix))
                    {
                        if (!TelemetryPersistenceExtractor.IsVerifiedPersistentGpuHardwareId(adapterId))
                        {
                            continue;
                        }
                        if (sid.StartsWith("gpu:adapter:", StringComparison.Ordinal)) adapterId = LegacyGpuSeriesPrefix + adapterId;
                        if (metricSuffix == "temperature")
                        {
                            if (!gpuTempsByBucket.TryGetValue(b, out var tMap))
                            {
                                tMap = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
                                gpuTempsByBucket[b] = tMap;
                            }
                            tMap[adapterId] = avgVal;
                        }
                        else if (metricSuffix == "utilization")
                        {
                            if (!gpuUtilsByBucket.TryGetValue(b, out var uMap))
                            {
                                uMap = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
                                gpuUtilsByBucket[b] = uMap;
                            }
                            uMap[adapterId] = avgVal;
                        }
                        continue;
                    }

                    if (!byBucket.TryGetValue(b, out var map))
                    {
                        map = new Dictionary<string, double>(StringComparer.Ordinal);
                        byBucket[b] = map;
                    }
                    map[sid] = avgVal;
                }
            }

            // 5. Build points preserving missing-data gaps whenever buckets jump by > 2 * bucketMs.
            var points = new List<HistorySamplePoint>(bucketList.Count + 16);
            long gapThreshold = Math.Max(bucketMs * 2, 90_000L);

            for (int i = 0; i < bucketList.Count; i++)
            {
                long b = bucketList[i];
                if (i > 0 && (b - bucketList[i - 1]) > gapThreshold)
                {
                    long gapTs = bucketList[i - 1] + ((b - bucketList[i - 1]) / 2);
                    points.Add(new HistorySamplePoint(DateTimeOffset.FromUnixTimeMilliseconds(gapTs), null, null, null, null, null));
                }

                byBucket.TryGetValue(b, out var map);
                gpuTempsByBucket.TryGetValue(b, out var tByDevice);
                gpuUtilsByBucket.TryGetValue(b, out var uByDevice);

                double? cpuT = GetOpt(map, "cpu:temperature:primary");
                double? cpuU = GetOpt(map, "cpu:utilization:total");
                double? igpuT = hasLegacyIntegrated || singleIntegratedId is null
                    ? GetOpt(map, "gpu:integrated:temperature") : tByDevice?.GetValueOrDefault(singleIntegratedId);
                double? igpuU = hasLegacyIntegrated || singleIntegratedId is null
                    ? GetOpt(map, "gpu:integrated:utilization") : uByDevice?.GetValueOrDefault(singleIntegratedId);
                double? dgpuT = hasLegacyDedicated || singleDedicatedId is null
                    ? GetOpt(map, "gpu:dedicated:temperature") : tByDevice?.GetValueOrDefault(singleDedicatedId);
                double? dgpuU = hasLegacyDedicated || singleDedicatedId is null
                    ? GetOpt(map, "gpu:dedicated:utilization") : uByDevice?.GetValueOrDefault(singleDedicatedId);
                double? memU = GetOpt(map, "memory:utilization");

                points.Add(new HistorySamplePoint(
                    Timestamp: DateTimeOffset.FromUnixTimeMilliseconds(b),
                    CpuTemperature: cpuT,
                    CpuUtilization: cpuU,
                    PrimaryGpuTemperature: primaryKey switch
                    {
                        "gpu:dedicated" => dgpuT, "gpu:integrated" => igpuT, _ => tByDevice?.GetValueOrDefault(primaryId!)
                    },
                    PrimaryGpuUtilization: primaryKey switch
                    {
                        "gpu:dedicated" => dgpuU, "gpu:integrated" => igpuU, _ => uByDevice?.GetValueOrDefault(primaryId!)
                    },
                    MemoryUtilization: memU,
                    IntegratedGpuTemperature: igpuT,
                    IntegratedGpuUtilization: igpuU,
                    DedicatedGpuTemperature: dgpuT,
                    DedicatedGpuUtilization: dgpuU,
                    GpuTemperaturesByDeviceId: tByDevice,
                    GpuUtilizationsByDeviceId: uByDevice));
            }

            // 6. Compute exact statistics directly over raw valid persisted samples (V-19 per-adapter + V-25 latest-tick Current).
            var stats = new Dictionary<string, MetricSessionStats>(StringComparer.Ordinal)
            {
                ["cpu:temperature"] = QueryExactSensorStats(conn, "cpu:temperature:primary", "cpu:temperature", "°C", "CPU", cutoffMs, endMs, latestTickMs),
                ["cpu:utilization"] = QueryExactSensorStats(conn, "cpu:utilization:total", "cpu:utilization", "%", "CPU", cutoffMs, endMs, latestTickMs),
                ["memory:utilization"] = QueryExactSensorStats(conn, "memory:utilization", "memory:utilization", "%", "Memory", cutoffMs, endMs, latestTickMs)
            };

            foreach (var (deviceId, hwName) in gpuNamesByDeviceId)
            {
                string tempKey = TelemetryHistoryTracker.GetGpuAdapterSensorKey(deviceId, "temperature");
                string utilKey = TelemetryHistoryTracker.GetGpuAdapterSensorKey(deviceId, "utilization");
                stats[tempKey] = QueryExactSensorStats(conn, tempKey, tempKey, "°C", hwName, cutoffMs, endMs, latestTickMs, hardwareId: deviceId, isLegacyRoleAggregate: false);
                stats[utilKey] = QueryExactSensorStats(conn, utilKey, utilKey, "%", hwName, cutoffMs, endMs, latestTickMs, hardwareId: deviceId, isLegacyRoleAggregate: false);
            }

            // Preserve legacy role-level stats strictly as legacy aggregates without assigning them to individual physical devices.
            // If no legacy rows exist and strictly 1 physical adapter holds a role, expose its stats under the role key for single-GPU summary compatibility.
            stats["gpu:integrated:temperature"] = hasLegacyIntegrated
                ? QueryExactSensorStats(conn, "gpu:integrated:temperature", "gpu:integrated:temperature", "°C", igpuName, cutoffMs, endMs, latestTickMs, isLegacyRoleAggregate: true)
                : (singleIntegratedId is not null
                    ? stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(singleIntegratedId, "temperature")] with { SensorKey = "gpu:integrated:temperature" }
                    : new MetricSessionStats("gpu:integrated:temperature", "°C", null, null, null, null, 0, igpuName));

            stats["gpu:integrated:utilization"] = hasLegacyIntegrated
                ? QueryExactSensorStats(conn, "gpu:integrated:utilization", "gpu:integrated:utilization", "%", igpuName, cutoffMs, endMs, latestTickMs, isLegacyRoleAggregate: true)
                : (singleIntegratedId is not null
                    ? stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(singleIntegratedId, "utilization")] with { SensorKey = "gpu:integrated:utilization" }
                    : new MetricSessionStats("gpu:integrated:utilization", "%", null, null, null, null, 0, igpuName));

            stats["gpu:dedicated:temperature"] = hasLegacyDedicated
                ? QueryExactSensorStats(conn, "gpu:dedicated:temperature", "gpu:dedicated:temperature", "°C", dgpuName, cutoffMs, endMs, latestTickMs, isLegacyRoleAggregate: true)
                : (singleDedicatedId is not null
                    ? stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(singleDedicatedId, "temperature")] with { SensorKey = "gpu:dedicated:temperature" }
                    : new MetricSessionStats("gpu:dedicated:temperature", "°C", null, null, null, null, 0, dgpuName));

            stats["gpu:dedicated:utilization"] = hasLegacyDedicated
                ? QueryExactSensorStats(conn, "gpu:dedicated:utilization", "gpu:dedicated:utilization", "%", dgpuName, cutoffMs, endMs, latestTickMs, isLegacyRoleAggregate: true)
                : (singleDedicatedId is not null
                    ? stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(singleDedicatedId, "utilization")] with { SensorKey = "gpu:dedicated:utilization" }
                    : new MetricSessionStats("gpu:dedicated:utilization", "%", null, null, null, null, 0, dgpuName));

            stats["gpu:primary:temperature"] = stats[primaryKey + ":temperature"] with { SensorKey = "gpu:primary:temperature" };
            stats["gpu:primary:utilization"] = stats[primaryKey + ":utilization"] with { SensorKey = "gpu:primary:utilization" };

            return new TelemetryHistoryResponse(
                Range: normalized,
                IsAvailable: true,
                UnavailableReason: null,
                SessionStartedUtc: points.Count > 0 ? points[0].Timestamp : end,
                WindowStartUtc: points.Count > 0 ? points[0].Timestamp : null,
                WindowEndUtc: points.Count > 0 ? points[^1].Timestamp : null,
                Points: points,
                Stats: stats,
                IntegratedGpuName: igpuName,
                DedicatedGpuName: dgpuName,
                PrimaryGpuName: primaryGpuName,
                IsPersisted: true,
                GpuNamesByDeviceId: gpuNamesByDeviceId,
                HasLegacyRoleGpuHistory: hasLegacyRoleGpuHistory);
        }
        catch (Exception ex)
        {
            RecordFailure($"Persisted history query failed for '{normalized}'", ex, attemptEventLog: false);
            return new TelemetryHistoryResponse(
                Range: normalized,
                IsAvailable: false,
                UnavailableReason: $"Local SQLite database could not be read: {ex.Message}",
                SessionStartedUtc: end,
                WindowStartUtc: null,
                WindowEndUtc: null,
                Points: Array.Empty<HistorySamplePoint>(),
                Stats: new Dictionary<string, MetricSessionStats>(StringComparer.Ordinal),
                IsPersisted: true);
        }
    }

    private const string LegacyGpuSeriesPrefix = "unverified-history:";

    private static string VerifiedStorageSensorId(string sensorId) =>
        sensorId.StartsWith("gpu:adapter:", StringComparison.Ordinal)
            ? "gpu:verified-adapter:" + sensorId["gpu:adapter:".Length..]
            : sensorId;

    private static bool TryParseGpuAdapterSensorId(string sensorId, out string adapterId, out string metricSuffix)
    {
        string prefix = sensorId.StartsWith("gpu:verified-adapter:", StringComparison.Ordinal)
            ? "gpu:verified-adapter:" : "gpu:adapter:";
        adapterId = string.Empty;
        metricSuffix = string.Empty;
        if (!sensorId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        int lastColon = sensorId.LastIndexOf(':');
        if (lastColon <= prefix.Length || lastColon >= sensorId.Length - 1)
        {
            return false;
        }

        adapterId = sensorId.Substring(prefix.Length, lastColon - prefix.Length);
        metricSuffix = sensorId[(lastColon + 1)..];
        return !string.IsNullOrWhiteSpace(adapterId) && !string.IsNullOrWhiteSpace(metricSuffix);
    }

    private static bool HasSamplesForSensorPrefix(SqliteConnection conn, string sensorPrefix, long cutoffMs, long endMs)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1
            FROM telemetry_samples
            WHERE sensor_id LIKE @prefix AND timestamp_ms >= @cutoff AND timestamp_ms <= @end
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@prefix", sensorPrefix + "%");
        cmd.Parameters.AddWithValue("@cutoff", cutoffMs);
        cmd.Parameters.AddWithValue("@end", endMs);
        return cmd.ExecuteScalar() is not null;
    }

    private static long? QueryLatestTickTimestampMs(SqliteConnection conn, long cutoffMs, long endMs)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT MAX(timestamp_ms)
            FROM telemetry_sample_ticks
            WHERE timestamp_ms >= @cutoff AND timestamp_ms <= @end;
            """;
        cmd.Parameters.AddWithValue("@cutoff", cutoffMs);
        cmd.Parameters.AddWithValue("@end", endMs);
        object? raw = cmd.ExecuteScalar();
        return raw is long ts ? ts : null;
    }

    private static string? QueryLatestHardwareName(SqliteConnection conn, string sensorPrefix, long cutoffMs, long endMs)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT hardware_name
            FROM telemetry_samples
            WHERE sensor_id LIKE @prefix AND timestamp_ms >= @cutoff AND timestamp_ms <= @end
            ORDER BY timestamp_ms DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@prefix", sensorPrefix + "%");
        cmd.Parameters.AddWithValue("@cutoff", cutoffMs);
        cmd.Parameters.AddWithValue("@end", endMs);
        return cmd.ExecuteScalar() as string;
    }

    private static MetricSessionStats QueryExactSensorStats(
        SqliteConnection conn,
        string dbSensorId,
        string statsKey,
        string unit,
        string? hardwareName,
        long cutoffMs,
        long endMs,
        long? latestTickMs,
        string? hardwareId = null,
        bool isLegacyRoleAggregate = false)
    {
        string storageSensorId = hardwareId?.StartsWith(LegacyGpuSeriesPrefix, StringComparison.Ordinal) == true
            ? dbSensorId.Replace("gpu:adapter:" + LegacyGpuSeriesPrefix, "gpu:adapter:", StringComparison.Ordinal)
            : VerifiedStorageSensorId(dbSensorId);
        using var aggCmd = conn.CreateCommand();
        aggCmd.CommandText = """
            SELECT COUNT(*), MIN(value), AVG(value), MAX(value)
            FROM telemetry_samples
            WHERE sensor_id = @sid AND timestamp_ms >= @cutoff AND timestamp_ms <= @end;
            """;
        aggCmd.Parameters.AddWithValue("@sid", storageSensorId);
        aggCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
        aggCmd.Parameters.AddWithValue("@end", endMs);

        int count = 0;
        double? min = null, avg = null, max = null;
        using (var reader = aggCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                count = reader.GetInt32(0);
                if (count > 0)
                {
                    min = Math.Round(reader.GetDouble(1), 2);
                    avg = Math.Round(reader.GetDouble(2), 2);
                    max = Math.Round(reader.GetDouble(3), 2);
                }
            }
        }

        if (count == 0)
        {
            return new MetricSessionStats(statsKey, unit, null, null, null, null, 0, hardwareName, hardwareId, isLegacyRoleAggregate, null, null);
        }

        double? lastKnown = null;
        DateTimeOffset? lastKnownTimestamp = null;
        long? lastKnownMs = null;
        using (var lastCmd = conn.CreateCommand())
        {
            lastCmd.CommandText = """
                SELECT value, timestamp_ms
                FROM telemetry_samples
                WHERE sensor_id = @sid AND timestamp_ms >= @cutoff AND timestamp_ms <= @end
                ORDER BY timestamp_ms DESC
                LIMIT 1;
                """;
            lastCmd.Parameters.AddWithValue("@sid", storageSensorId);
            lastCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
            lastCmd.Parameters.AddWithValue("@end", endMs);
            using var reader = lastCmd.ExecuteReader();
            if (reader.Read())
            {
                double d = reader.GetDouble(0);
                long tsMs = reader.GetInt64(1);
                if (double.IsFinite(d))
                {
                    lastKnown = Math.Round(d, 2);
                    lastKnownMs = tsMs;
                    lastKnownTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(tsMs);
                }
            }
        }

        // V-25: Current reflects strictly the latest applicable sampling tick in the window.
        // If newer ticks exist after lastKnownMs without a valid sample for this sensor, Current is null,
        // while Min/Avg/Max/ValidSampleCount and LastKnownValue + LastKnownTimestampUtc remain preserved.
        double? current = lastKnown.HasValue
            && (!latestTickMs.HasValue || (lastKnownMs.HasValue && lastKnownMs.Value >= latestTickMs.Value))
            ? lastKnown
            : null;

        return new MetricSessionStats(
            statsKey,
            unit,
            current,
            min,
            avg,
            max,
            count,
            hardwareName,
            hardwareId,
            isLegacyRoleAggregate,
            lastKnown,
            lastKnownTimestamp);
    }

    public ActivityLogPageResult QueryActivityEvents(ActivityLogQuery query)
    {
        int page = Math.Max(1, query.Page);
        int pageSize = Math.Clamp(query.PageSize, 1, 100);

        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            var (whereClause, parameters) = BuildActivityWhereClause(query);

            int totalCount;
            using (var countCmd = conn.CreateCommand())
            {
                countCmd.CommandText = $"SELECT COUNT(*) FROM activity_events {whereClause};";
                AddParameters(countCmd, parameters);
                totalCount = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            int totalPages = totalCount == 0 ? 1 : (int)Math.Ceiling(totalCount / (double)pageSize);
            int safePage = Math.Min(page, totalPages);
            int offset = (safePage - 1) * pageSize;

            var items = new List<ActivityEventRecord>(pageSize);
            using (var listCmd = conn.CreateCommand())
            {
                listCmd.CommandText = $"""
                    SELECT id, timestamp_utc, category, severity, event_type, title, description, result, details
                    FROM activity_events
                    {whereClause}
                    ORDER BY timestamp_ms DESC, id DESC
                    LIMIT @limit OFFSET @offset;
                    """;
                AddParameters(listCmd, parameters);
                listCmd.Parameters.AddWithValue("@limit", pageSize);
                listCmd.Parameters.AddWithValue("@offset", offset);

                using var reader = listCmd.ExecuteReader();
                while (reader.Read())
                {
                    items.Add(ReadActivityRecord(reader));
                }
            }

            return new ActivityLogPageResult(items, totalCount, safePage, pageSize, totalPages, IsStorageAvailable: true);
        }
        catch (Exception ex)
        {
            RecordFailure("Activity log query failed", ex, attemptEventLog: false);
            return new ActivityLogPageResult(
                Array.Empty<ActivityEventRecord>(),
                0,
                page,
                pageSize,
                1,
                IsStorageAvailable: false,
                StorageError: ex.Message);
        }
    }

    public IReadOnlyList<ActivityEventRecord> QueryActivityEventsForExport(ActivityLogQuery query, int maxRows = 10000)
    {
        ActivityExportQueryResult detailed = QueryActivityEventsForExportDetailed(query, maxRows);
        return detailed.Items;
    }

    public ActivityExportQueryResult QueryActivityEventsForExportDetailed(
        ActivityLogQuery query,
        int maxRows = 10000,
        CancellationToken cancellationToken = default)
    {
        int capped = Math.Clamp(maxRows, 1, 50_000);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _beforeOperationHook?.Invoke("query:export");

            using SqliteConnection conn = OpenConfiguredConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            var (whereClause, parameters) = BuildActivityWhereClause(query);

            int totalMatchingCount;
            using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = $"SELECT COUNT(*) FROM activity_events {whereClause};";
                AddParameters(countCmd, parameters);
                totalMatchingCount = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var items = new List<ActivityEventRecord>(Math.Min(capped, Math.Max(0, totalMatchingCount)));
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"""
                    SELECT id, timestamp_utc, category, severity, event_type, title, description, result, details
                    FROM activity_events
                    {whereClause}
                    ORDER BY timestamp_ms DESC, id DESC
                    LIMIT @limit;
                    """;
                AddParameters(cmd, parameters);
                cmd.Parameters.AddWithValue("@limit", capped);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    items.Add(ReadActivityRecord(reader));
                }
            }

            tx.Commit();
            MarkHealthy();
            bool isTruncated = totalMatchingCount > items.Count;
            return new ActivityExportQueryResult(
                Succeeded: true,
                Items: items,
                TotalMatchingCount: totalMatchingCount,
                AppliedLimit: capped,
                IsTruncated: isTruncated,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure("Activity log export query failed", ex, attemptEventLog: false);
            return new ActivityExportQueryResult(
                Succeeded: false,
                Items: Array.Empty<ActivityEventRecord>(),
                TotalMatchingCount: 0,
                AppliedLimit: capped,
                IsTruncated: false,
                Error: ex.Message);
        }
    }

    public void RecordDiagnosticResult(DiagnosticCheckResult result)
    {
        _ = TryRecordDiagnosticResult(result);
    }

    public PersistenceWriteResult TryRecordDiagnosticResult(DiagnosticCheckResult result)
    {
        if (result is null)
        {
            return new PersistenceWriteResult(false, "Diagnostic result is null.");
        }

        return EnqueueReliableWrite("write:diagnostic", store => store.WriteDiagnosticResultSync(result));
    }

    private void WriteDiagnosticResultSync(DiagnosticCheckResult result)
    {
        using SqliteConnection conn = OpenConfiguredConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO diagnostic_runs (
                run_group_id, check_id, domain, display_name, status,
                started_at_utc, completed_at_utc, completed_at_ms, duration_ms,
                used_elevation, exit_code, data_source, summary,
                findings_json, raw_output_excerpt, report_file_path)
            VALUES (
                @groupId, @checkId, @domain, @name, @status,
                @startedUtc, @completedUtc, @completedMs, @durationMs,
                @usedElev, @exitCode, @source, @summary,
                @findingsJson, @rawOutput, @reportPath);
            """;
        cmd.Parameters.AddWithValue("@groupId", result.RunGroupId);
        cmd.Parameters.AddWithValue("@checkId", result.CheckId);
        cmd.Parameters.AddWithValue("@domain", result.Domain.ToString());
        cmd.Parameters.AddWithValue("@name", result.DisplayName);
        cmd.Parameters.AddWithValue("@status", result.Status.ToString());
        cmd.Parameters.AddWithValue("@startedUtc", result.StartedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@completedUtc", result.CompletedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@completedMs", result.CompletedAtUtc.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@durationMs", result.DurationMs);
        cmd.Parameters.AddWithValue("@usedElev", result.UsedElevation ? 1 : 0);
        cmd.Parameters.AddWithValue("@exitCode", result.ExitCode.HasValue ? result.ExitCode.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@source", result.DataSource);
        cmd.Parameters.AddWithValue("@summary", result.Summary);
        cmd.Parameters.AddWithValue("@findingsJson", JsonSerializer.Serialize(result.Findings));
        cmd.Parameters.AddWithValue("@rawOutput", (object?)result.RawOutputExcerpt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@reportPath", (object?)result.ReportFilePath ?? DBNull.Value);
        cmd.ExecuteNonQuery();

        tx.Commit();
        MarkHealthy();
    }

    public IReadOnlyList<DiagnosticCheckResult> QueryRecentDiagnosticResults(int maxRows = 50)
    {
        int capped = Math.Clamp(maxRows, 1, 500);
        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            var list = new List<DiagnosticCheckResult>(capped);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, run_group_id, check_id, domain, display_name, status,
                       started_at_utc, completed_at_utc, duration_ms, used_elevation,
                       exit_code, data_source, summary, findings_json, raw_output_excerpt, report_file_path
                FROM diagnostic_runs
                ORDER BY completed_at_ms DESC, id DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", capped);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long id = reader.GetInt64(0);
                string groupId = reader.GetString(1);
                string checkId = reader.GetString(2);
                DiagnosticDomain domain = Enum.TryParse<DiagnosticDomain>(reader.GetString(3), true, out var d) ? d : DiagnosticDomain.System;
                string name = reader.GetString(4);
                DiagnosticCheckStatus status = Enum.TryParse<DiagnosticCheckStatus>(reader.GetString(5), true, out var st) ? st : DiagnosticCheckStatus.Inconclusive;
                DateTimeOffset started = DateTimeOffset.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var sDt) ? sDt : DateTimeOffset.UtcNow;
                DateTimeOffset completed = DateTimeOffset.TryParse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cDt) ? cDt : DateTimeOffset.UtcNow;
                long durationMs = reader.GetInt64(8);
                bool usedElev = reader.GetInt64(9) != 0;
                int? exitCode = reader.IsDBNull(10) ? null : reader.GetInt32(10);
                string source = reader.GetString(11);
                string summary = reader.GetString(12);
                string findingsJson = reader.GetString(13);
                string? rawOut = reader.IsDBNull(14) ? null : reader.GetString(14);
                string? reportPath = reader.IsDBNull(15) ? null : reader.GetString(15);

                IReadOnlyList<DiagnosticFinding> findings;
                try
                {
                    findings = JsonSerializer.Deserialize<List<DiagnosticFinding>>(findingsJson) ?? [];
                }
                catch
                {
                    findings = [];
                }

                list.Add(new DiagnosticCheckResult(
                    id, groupId, checkId, domain, name, status, started, completed,
                    durationMs, usedElev, exitCode, source, summary, findings, rawOut, reportPath));
            }
            return list;
        }
        catch (Exception ex)
        {
            RecordFailure("Diagnostic results query failed", ex, attemptEventLog: false);
            return Array.Empty<DiagnosticCheckResult>();
        }
    }

    public void RecordMaintenanceResult(MaintenanceExecutionResult result)
    {
        _ = TryRecordMaintenanceResult(result);
    }

    public PersistenceWriteResult TryRecordMaintenanceResult(MaintenanceExecutionResult result)
    {
        if (result is null)
        {
            return new PersistenceWriteResult(false, "Maintenance result is null.");
        }

        return EnqueueReliableWrite("write:maintenance", store => store.WriteMaintenanceResultSync(result));
    }

    private void WriteMaintenanceResultSync(MaintenanceExecutionResult result)
    {
        using SqliteConnection conn = OpenConfiguredConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO maintenance_runs (
                operation_id, category, display_name, status,
                started_at_utc, completed_at_utc, completed_at_ms, duration_ms,
                used_elevation, exit_code, deleted_file_count, deleted_bytes,
                skipped_count, failed_count, restart_recommended,
                data_source, summary, details_json, raw_output_excerpt, deletion_metrics_available)
            VALUES (
                @opId, @cat, @name, @status,
                @startedUtc, @completedUtc, @completedMs, @durationMs,
                @usedElev, @exitCode, @delFiles, @delBytes,
                @skipped, @failed, @restart,
                @source, @summary, @detailsJson, @rawOut, @metrics);
            """;
        cmd.Parameters.AddWithValue("@opId", result.OperationId);
        cmd.Parameters.AddWithValue("@cat", result.Category.ToString());
        cmd.Parameters.AddWithValue("@name", result.DisplayName);
        cmd.Parameters.AddWithValue("@status", result.Status.ToString());
        cmd.Parameters.AddWithValue("@startedUtc", result.StartedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@completedUtc", result.CompletedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@completedMs", result.CompletedAtUtc.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@durationMs", result.DurationMs);
        cmd.Parameters.AddWithValue("@usedElev", result.UsedElevation ? 1 : 0);
        cmd.Parameters.AddWithValue("@exitCode", result.ExitCode.HasValue ? result.ExitCode.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@metrics", result.DeletionMetricsAvailable);
        cmd.Parameters.AddWithValue("@delFiles", result.DeletedFileCount);
        cmd.Parameters.AddWithValue("@delBytes", result.DeletedBytes);
        cmd.Parameters.AddWithValue("@skipped", result.SkippedCount);
        cmd.Parameters.AddWithValue("@failed", result.FailedCount);
        cmd.Parameters.AddWithValue("@restart", result.RestartRecommended ? 1 : 0);
        cmd.Parameters.AddWithValue("@source", result.DataSource);
        cmd.Parameters.AddWithValue("@summary", result.Summary);
        cmd.Parameters.AddWithValue("@detailsJson", JsonSerializer.Serialize(result.Details));
        cmd.Parameters.AddWithValue("@rawOut", (object?)result.RawOutputExcerpt ?? DBNull.Value);
        cmd.ExecuteNonQuery();

        tx.Commit();
        MarkHealthy();
    }

    public IReadOnlyList<MaintenanceExecutionResult> QueryRecentMaintenanceResults(int maxRows = 50)
    {
        int capped = Math.Clamp(maxRows, 1, 500);
        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            var list = new List<MaintenanceExecutionResult>(capped);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, operation_id, category, display_name, status,
                       started_at_utc, completed_at_utc, duration_ms, used_elevation,
                       exit_code, deleted_file_count, deleted_bytes, skipped_count, failed_count,
                       restart_recommended, data_source, summary, details_json, raw_output_excerpt, deletion_metrics_available
                FROM maintenance_runs
                ORDER BY completed_at_ms DESC, id DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", capped);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long id = reader.GetInt64(0);
                string opId = reader.GetString(1);
                MaintenanceCategory cat = Enum.TryParse<MaintenanceCategory>(reader.GetString(2), true, out var c) ? c : MaintenanceCategory.Cleanup;
                string name = reader.GetString(3);
                MaintenanceOperationStatus status = Enum.TryParse<MaintenanceOperationStatus>(reader.GetString(4), true, out var st) ? st : MaintenanceOperationStatus.Inconclusive;
                DateTimeOffset started = DateTimeOffset.TryParse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var sDt) ? sDt : DateTimeOffset.UtcNow;
                DateTimeOffset completed = DateTimeOffset.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cDt) ? cDt : DateTimeOffset.UtcNow;
                long durationMs = reader.GetInt64(7);
                bool usedElev = reader.GetInt64(8) != 0;
                int? exitCode = reader.IsDBNull(9) ? null : reader.GetInt32(9);
                int delFiles = reader.GetInt32(10);
                long delBytes = reader.GetInt64(11);
                int skipped = reader.GetInt32(12);
                int failed = reader.GetInt32(13);
                bool restart = reader.GetInt64(14) != 0;
                string source = reader.GetString(15);
                string summary = reader.GetString(16);
                string detailsJson = reader.GetString(17);
                string? rawOut = reader.IsDBNull(18) ? null : reader.GetString(18);

                IReadOnlyList<string> details;
                try
                {
                    details = JsonSerializer.Deserialize<List<string>>(detailsJson) ?? [];
                }
                catch
                {
                    details = [];
                }

                list.Add(new MaintenanceExecutionResult(
                    id, opId, cat, name, status, started, completed, durationMs, usedElev, exitCode,
                    delFiles, delBytes, skipped, failed, restart, source, summary, details, rawOut,
                    DeletionMetricsAvailable: reader.IsDBNull(19) ? opId != MaintenanceOperationIds.RecycleBinEmpty : reader.GetBoolean(19)));
            }
            return list;
        }
        catch (Exception ex)
        {
            RecordFailure("Maintenance results query failed", ex, attemptEventLog: false);
            return Array.Empty<MaintenanceExecutionResult>();
        }
    }

    public void RecordSecurityUpdateResult(SecurityOperationResult result)
    {
        _ = TryRecordSecurityUpdateResult(result);
    }

    public PersistenceWriteResult TryRecordSecurityUpdateResult(SecurityOperationResult result)
    {
        if (result is null)
        {
            return new PersistenceWriteResult(false, "Security update result is null.");
        }

        return EnqueueReliableWrite("write:security", store => store.WriteSecurityUpdateResultSync(result));
    }

    private void WriteSecurityUpdateResultSync(SecurityOperationResult result)
    {
        using SqliteConnection conn = OpenConfiguredConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO security_update_runs (
                operation_kind, target_id, display_name, status,
                started_at_utc, completed_at_utc, completed_at_ms, duration_ms,
                used_elevation, exit_code, installed_version_before, target_version,
                installed_version_after, restart_required, restart_disposition, data_source, summary,
                details_json, raw_output_excerpt)
            VALUES (
                @kind, @targetId, @name, @status,
                @startedUtc, @completedUtc, @completedMs, @durationMs,
                @usedElev, @exitCode, @verBefore, @verTarget,
                @verAfter, @restart, @restartDisposition, @source, @summary,
                @detailsJson, @rawOut);
            """;
        cmd.Parameters.AddWithValue("@kind", result.OperationKind.ToString());
        cmd.Parameters.AddWithValue("@targetId", result.TargetId);
        cmd.Parameters.AddWithValue("@name", result.DisplayName);
        cmd.Parameters.AddWithValue("@status", result.Status.ToString());
        cmd.Parameters.AddWithValue("@startedUtc", result.StartedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@completedUtc", result.CompletedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@completedMs", result.CompletedAtUtc.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@durationMs", result.DurationMs);
        cmd.Parameters.AddWithValue("@usedElev", result.UsedElevation ? 1 : 0);
        cmd.Parameters.AddWithValue("@exitCode", result.ExitCode.HasValue ? result.ExitCode.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@verBefore", (object?)result.InstalledVersionBefore ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@verTarget", (object?)result.TargetVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@verAfter", (object?)result.InstalledVersionAfter ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@restart", result.RestartRequired ? 1 : 0);
        cmd.Parameters.AddWithValue("@restartDisposition", result.RestartDisposition.ToString());
        cmd.Parameters.AddWithValue("@source", result.DataSource);
        cmd.Parameters.AddWithValue("@summary", result.Summary);
        cmd.Parameters.AddWithValue("@detailsJson", JsonSerializer.Serialize(result.Details));
        cmd.Parameters.AddWithValue("@rawOut", (object?)result.RawOutputExcerpt ?? DBNull.Value);
        cmd.ExecuteNonQuery();

        tx.Commit();
        MarkHealthy();
    }

    private static WindowsRestartDisposition ReadRestartDisposition(
        SqliteDataReader reader, int ordinal, bool restartRequired, int? exitCode)
    {
        if (!restartRequired) return WindowsRestartDisposition.None;
        // Only documented codes can disambiguate legacy rows. Never reinterpret old free text.
        if (reader.IsDBNull(ordinal)) return WinGetOutputParser.RestartFromExitCode(exitCode);

        return reader.GetString(ordinal) switch
        {
            nameof(WindowsRestartDisposition.Deferred) => WindowsRestartDisposition.Deferred,
            nameof(WindowsRestartDisposition.Prerequisite) => WindowsRestartDisposition.Prerequisite,
            nameof(WindowsRestartDisposition.Initiated) => WindowsRestartDisposition.Initiated,
            _ => WindowsRestartDisposition.None
        };
    }

    public IReadOnlyList<SecurityOperationResult> QueryRecentSecurityUpdateResults(int maxRows = 50)
    {
        int capped = Math.Clamp(maxRows, 1, 500);
        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            var list = new List<SecurityOperationResult>(capped);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, operation_kind, target_id, display_name, status,
                       started_at_utc, completed_at_utc, duration_ms, used_elevation,
                       exit_code, installed_version_before, target_version, installed_version_after,
                       restart_required, data_source, summary, details_json, raw_output_excerpt, restart_disposition
                FROM security_update_runs
                ORDER BY completed_at_ms DESC, id DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", capped);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long id = reader.GetInt64(0);
                SecurityOperationKind kind = Enum.TryParse<SecurityOperationKind>(reader.GetString(1), true, out var k) ? k : SecurityOperationKind.WinGetPackageUpdate;
                string targetId = reader.GetString(2);
                string name = reader.GetString(3);
                SecurityOperationStatus status = Enum.TryParse<SecurityOperationStatus>(reader.GetString(4), true, out var st) ? st : SecurityOperationStatus.Inconclusive;
                DateTimeOffset started = DateTimeOffset.TryParse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var sDt) ? sDt : DateTimeOffset.UtcNow;
                DateTimeOffset completed = DateTimeOffset.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cDt) ? cDt : DateTimeOffset.UtcNow;
                long durationMs = reader.GetInt64(7);
                bool usedElev = reader.GetInt64(8) != 0;
                int? exitCode = reader.IsDBNull(9) ? null : reader.GetInt32(9);
                string? verBefore = reader.IsDBNull(10) ? null : reader.GetString(10);
                string? verTarget = reader.IsDBNull(11) ? null : reader.GetString(11);
                string? verAfter = reader.IsDBNull(12) ? null : reader.GetString(12);
                bool restart = reader.GetInt64(13) != 0;
                string source = reader.GetString(14);
                string summary = reader.GetString(15);
                string detailsJson = reader.GetString(16);
                string? rawOut = reader.IsDBNull(17) ? null : reader.GetString(17);

                IReadOnlyList<string> details;
                try
                {
                    details = JsonSerializer.Deserialize<List<string>>(detailsJson) ?? [];
                }
                catch
                {
                    details = [];
                }

                list.Add(new SecurityOperationResult(
                    id, kind, targetId, name, status, started, completed, durationMs, usedElev, exitCode,
                    verBefore, verTarget, verAfter, restart, source, summary, details, rawOut)
                {
                    RestartDisposition = ReadRestartDisposition(reader, 18, restart, exitCode)
                });
            }
            return list;
        }
        catch (Exception ex)
        {
            RecordFailure("Security/update results query failed", ex, attemptEventLog: false);
            return Array.Empty<SecurityOperationResult>();
        }
    }

    private PersistenceWriteResult ExecuteUpsertServicingOperationSync(DurableServicingOperationRecord record)
    {
        try
        {
            _beforeOperationHook?.Invoke("write:servicing");
            using SqliteConnection conn = OpenConfiguredConnection();

            // Enforce synchronous=FULL for critical servicing safety records so acknowledged commits are durable.
            using (var syncCmd = conn.CreateCommand())
            {
                syncCmd.CommandText = "PRAGMA synchronous = FULL;";
                syncCmd.ExecuteNonQuery();
            }

            using SqliteTransaction tx = conn.BeginTransaction();

            // R-011B-02: Enforce monotonic durable state transitions inside the SQLite transaction so stale
            // or concurrent reconciliation writes can NEVER regress a resolved terminal state or an already-dispatched operation.
            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = """
                    SELECT reconciliation_state, is_resolved, dispatched_at_utc
                    FROM servicing_operations
                    WHERE operation_instance_id = @instanceId;
                    """;
                checkCmd.Parameters.AddWithValue("@instanceId", record.OperationInstanceId);
                using var existingReader = checkCmd.ExecuteReader();
                if (existingReader.Read())
                {
                    string existingStateStr = existingReader.GetString(0);
                    bool existingResolved = existingReader.GetInt64(1) != 0;
                    bool existingHasDispatch = !existingReader.IsDBNull(2);

                    if (existingResolved)
                    {
                        tx.Rollback();
                        string staleMsg = $"Rejected stale servicing state write for '{record.OperationInstanceId}': row is already resolved in state '{existingStateStr}' and cannot transition to '{record.ReconciliationState}'.";
                        return new PersistenceWriteResult(false, staleMsg);
                    }

                    if (Enum.TryParse<ServicingReconciliationState>(existingStateStr, true, out ServicingReconciliationState existingState))
                    {
                        bool illegalRegression =
                            ((existingHasDispatch || existingState != ServicingReconciliationState.IntentPersisted)
                                && record.ReconciliationState == ServicingReconciliationState.IntentPersisted)
                            || (existingState is ServicingReconciliationState.AcceptedPendingLaunch or ServicingReconciliationState.RunningDetached
                                && record.ReconciliationState is ServicingReconciliationState.Dispatching or ServicingReconciliationState.ConfirmedNotStarted)
                            || (existingState == ServicingReconciliationState.RunningDetached
                                && record.ReconciliationState == ServicingReconciliationState.AcceptedPendingLaunch);

                        if (illegalRegression)
                        {
                            tx.Rollback();
                            string regressMsg = $"Rejected stale servicing state regression for '{record.OperationInstanceId}': '{existingState}' -> '{record.ReconciliationState}'.";
                            return new PersistenceWriteResult(false, regressMsg);
                        }
                    }
                }
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO servicing_operations (
                    operation_instance_id, request_id, operation_id, privileged_operation, display_name,
                    created_at_utc, created_at_ms, dispatched_at_utc, updated_at_utc, updated_at_ms,
                    job_id, process_id, process_creation_time_100ns, process_creation_time_utc,
                    expected_executable_name, capture_file_reference, capture_volume_serial, capture_file_index,
                    reconciliation_state, is_resolved, terminal_status, exit_code, terminal_evidence, reason)
                VALUES (
                    @instanceId, @reqId, @opId, @privOp, @displayName,
                    @createdUtc, @createdMs, @dispatchedUtc, @updatedUtc, @updatedMs,
                    @jobId, @pid, @procCtime100ns, @procCtimeUtc,
                    @expectedExe, @captureRef, @captureVol, @captureIdx,
                    @state, @isResolved, @terminalStatus, @exitCode, @terminalEvidence, @reason)
                ON CONFLICT(operation_instance_id) DO UPDATE SET
                    dispatched_at_utc = COALESCE(excluded.dispatched_at_utc, servicing_operations.dispatched_at_utc),
                    updated_at_utc = excluded.updated_at_utc,
                    updated_at_ms = excluded.updated_at_ms,
                    job_id = COALESCE(excluded.job_id, servicing_operations.job_id),
                    process_id = COALESCE(excluded.process_id, servicing_operations.process_id),
                    process_creation_time_100ns = COALESCE(excluded.process_creation_time_100ns, servicing_operations.process_creation_time_100ns),
                    process_creation_time_utc = COALESCE(excluded.process_creation_time_utc, servicing_operations.process_creation_time_utc),
                    expected_executable_name = COALESCE(excluded.expected_executable_name, servicing_operations.expected_executable_name),
                    capture_file_reference = COALESCE(excluded.capture_file_reference, servicing_operations.capture_file_reference),
                    capture_volume_serial = COALESCE(excluded.capture_volume_serial, servicing_operations.capture_volume_serial),
                    capture_file_index = COALESCE(excluded.capture_file_index, servicing_operations.capture_file_index),
                    reconciliation_state = excluded.reconciliation_state,
                    is_resolved = excluded.is_resolved,
                    terminal_status = COALESCE(excluded.terminal_status, servicing_operations.terminal_status),
                    exit_code = COALESCE(excluded.exit_code, servicing_operations.exit_code),
                    terminal_evidence = COALESCE(excluded.terminal_evidence, servicing_operations.terminal_evidence),
                    reason = excluded.reason;
                """;
            cmd.Parameters.AddWithValue("@instanceId", record.OperationInstanceId);
            cmd.Parameters.AddWithValue("@reqId", record.RequestId);
            cmd.Parameters.AddWithValue("@opId", record.OperationId);
            cmd.Parameters.AddWithValue("@privOp", record.PrivilegedOperation);
            cmd.Parameters.AddWithValue("@displayName", record.DisplayName);
            cmd.Parameters.AddWithValue("@createdUtc", record.CreatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@createdMs", record.CreatedAtUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@dispatchedUtc", record.DispatchedAtUtc.HasValue ? record.DispatchedAtUtc.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@updatedUtc", record.UpdatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@updatedMs", record.UpdatedAtUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@jobId", (object?)record.JobId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@pid", record.ProcessId.HasValue ? record.ProcessId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@procCtime100ns", record.ProcessCreationTime100ns.HasValue ? record.ProcessCreationTime100ns.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@procCtimeUtc", record.ProcessCreationTimeUtc.HasValue ? record.ProcessCreationTimeUtc.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@expectedExe", (object?)record.ExpectedExecutableName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@captureRef", (object?)record.CaptureFileReference ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@captureVol", record.CaptureFileVolumeSerial.HasValue ? (long)record.CaptureFileVolumeSerial.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@captureIdx", record.CaptureFileIndex.HasValue ? unchecked((long)record.CaptureFileIndex.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("@state", record.ReconciliationState.ToString());
            cmd.Parameters.AddWithValue("@isResolved", record.IsResolved ? 1 : 0);
            cmd.Parameters.AddWithValue("@terminalStatus", record.TerminalStatus.HasValue ? record.TerminalStatus.Value.ToString() : DBNull.Value);
            cmd.Parameters.AddWithValue("@exitCode", record.ExitCode.HasValue ? record.ExitCode.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@terminalEvidence", (object?)record.TerminalEvidence ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@reason", (object?)record.Reason ?? DBNull.Value);
            cmd.ExecuteNonQuery();

            tx.Commit();
            MarkHealthy();
            return new PersistenceWriteResult(true);
        }
        catch (Exception ex)
        {
            RecordFailure("Durable servicing operation write failed", ex, attemptEventLog: false);
            return new PersistenceWriteResult(false, $"Durable servicing operation write failed: {ex.Message}");
        }
    }

    public IReadOnlyList<DurableServicingOperationRecord> QueryUnresolvedServicingOperations()
    {
        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            var list = new List<DurableServicingOperationRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT operation_instance_id, request_id, operation_id, privileged_operation, display_name,
                       created_at_utc, dispatched_at_utc, updated_at_utc,
                       job_id, process_id, process_creation_time_100ns, process_creation_time_utc,
                       expected_executable_name, capture_file_reference, capture_volume_serial, capture_file_index,
                       reconciliation_state, is_resolved, terminal_status, exit_code, terminal_evidence, reason
                FROM servicing_operations
                WHERE is_resolved = 0
                ORDER BY created_at_ms ASC, operation_instance_id ASC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadServicingOperationRecord(reader));
            }
            return list;
        }
        catch (Exception ex)
        {
            RecordFailure("Unresolved servicing operations query failed", ex, attemptEventLog: false);
            throw new PersistenceOperationException($"Failed to query unresolved servicing operations: {ex.Message}", ex);
        }
    }

    public IReadOnlyList<DurableServicingOperationRecord> QueryRecentServicingOperations(int maxRows = 50)
    {
        int capped = Math.Clamp(maxRows, 1, 500);
        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            var list = new List<DurableServicingOperationRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT operation_instance_id, request_id, operation_id, privileged_operation, display_name,
                       created_at_utc, dispatched_at_utc, updated_at_utc,
                       job_id, process_id, process_creation_time_100ns, process_creation_time_utc,
                       expected_executable_name, capture_file_reference, capture_volume_serial, capture_file_index,
                       reconciliation_state, is_resolved, terminal_status, exit_code, terminal_evidence, reason
                FROM servicing_operations
                ORDER BY updated_at_ms DESC, operation_instance_id DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", capped);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadServicingOperationRecord(reader));
            }
            return list;
        }
        catch (Exception ex)
        {
            RecordFailure("Recent servicing operations query failed", ex, attemptEventLog: false);
            return Array.Empty<DurableServicingOperationRecord>();
        }
    }

    private static DurableServicingOperationRecord ReadServicingOperationRecord(SqliteDataReader reader)
    {
        string instanceId = reader.GetString(0);
        string requestId = reader.GetString(1);
        string opId = reader.GetString(2);
        string privOp = reader.GetString(3);
        string displayName = reader.GetString(4);
        DateTimeOffset createdUtc = DateTimeOffset.TryParse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cDt)
            ? cDt
            : DateTimeOffset.UtcNow;
        DateTimeOffset? dispatchedUtc = reader.IsDBNull(6)
            ? null
            : (DateTimeOffset.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dDt) ? dDt : null);
        DateTimeOffset updatedUtc = DateTimeOffset.TryParse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var uDt)
            ? uDt
            : createdUtc;
        string? jobId = reader.IsDBNull(8) ? null : reader.GetString(8);
        int? pid = reader.IsDBNull(9) ? null : reader.GetInt32(9);
        long? procCtime100ns = reader.IsDBNull(10) ? null : reader.GetInt64(10);
        DateTimeOffset? procCtimeUtc = reader.IsDBNull(11)
            ? null
            : (DateTimeOffset.TryParse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var pDt) ? pDt : null);
        string? expectedExe = reader.IsDBNull(12) ? null : reader.GetString(12);
        string? captureRef = reader.IsDBNull(13) ? null : reader.GetString(13);
        uint? captureVol = reader.IsDBNull(14) ? null : unchecked((uint)reader.GetInt64(14));
        ulong? captureIdx = reader.IsDBNull(15) ? null : unchecked((ulong)reader.GetInt64(15));
        ServicingReconciliationState state = Enum.TryParse<ServicingReconciliationState>(reader.GetString(16), ignoreCase: true, out var parsedState)
            ? parsedState
            : ServicingReconciliationState.PendingReconciliation;
        bool isResolved = reader.GetInt64(17) != 0;
        MaintenanceOperationStatus? terminalStatus = reader.IsDBNull(18)
            ? null
            : (Enum.TryParse<MaintenanceOperationStatus>(reader.GetString(18), ignoreCase: true, out var parsedTerm) ? parsedTerm : null);
        int? exitCode = reader.IsDBNull(19) ? null : reader.GetInt32(19);
        string? terminalEvidence = reader.IsDBNull(20) ? null : reader.GetString(20);
        string? reason = reader.IsDBNull(21) ? null : reader.GetString(21);

        return new DurableServicingOperationRecord(
            OperationInstanceId: instanceId,
            RequestId: requestId,
            OperationId: opId,
            PrivilegedOperation: privOp,
            DisplayName: displayName,
            CreatedAtUtc: createdUtc,
            DispatchedAtUtc: dispatchedUtc,
            UpdatedAtUtc: updatedUtc,
            JobId: jobId,
            ProcessId: pid,
            ProcessCreationTime100ns: procCtime100ns,
            ProcessCreationTimeUtc: procCtimeUtc,
            ExpectedExecutableName: expectedExe,
            CaptureFileReference: captureRef,
            CaptureFileVolumeSerial: captureVol,
            CaptureFileIndex: captureIdx,
            ReconciliationState: state,
            IsResolved: isResolved,
            TerminalStatus: terminalStatus,
            ExitCode: exitCode,
            TerminalEvidence: terminalEvidence,
            Reason: reason);
    }

    private PersistenceWriteResult ExecuteUpsertSoftwareUpdateOperationSync(DurableSoftwareUpdateOperationRecord record)
    {
        try
        {
            _beforeOperationHook?.Invoke("write:softwareUpdate");
            using SqliteConnection conn = OpenConfiguredConnection();

            using (var syncCmd = conn.CreateCommand())
            {
                syncCmd.CommandText = "PRAGMA synchronous = FULL;";
                syncCmd.ExecuteNonQuery();
            }

            using SqliteTransaction tx = conn.BeginTransaction();

            // Enforce monotonic durable state transitions and monotonic preservation of historical uncertainty
            // flags and valid descendant identities so resolved rows cannot be overwritten and prior uncertainty
            // evidence (corrupted descendant history or incomplete process-tree observation) can never be cleared.
            IReadOnlyList<TrackedUpdateProcessIdentity> existingValidDescendants = Array.Empty<TrackedUpdateProcessIdentity>();
            bool existingDescendantCorrupted = false;
            bool existingObservationIncomplete = false;

            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = """
                    SELECT reconciliation_state, is_resolved, dispatched_at_utc,
                           descendant_processes_json, descendant_evidence_corrupted, process_tree_observation_incomplete
                    FROM software_update_operations
                    WHERE operation_instance_id = @instanceId;
                    """;
                checkCmd.Parameters.AddWithValue("@instanceId", record.OperationInstanceId);
                using var existingReader = checkCmd.ExecuteReader();
                if (existingReader.Read())
                {
                    string existingStateStr = existingReader.GetString(0);
                    bool existingResolved = existingReader.GetInt64(1) != 0;
                    bool existingHasDispatch = !existingReader.IsDBNull(2);

                    if (existingResolved)
                    {
                        tx.Rollback();
                        string staleMsg = $"Rejected stale software update state write for '{record.OperationInstanceId}': row is already resolved in state '{existingStateStr}' and cannot transition to '{record.ReconciliationState}'.";
                        return new PersistenceWriteResult(false, staleMsg);
                    }

                    if (Enum.TryParse<SoftwareUpdateReconciliationState>(existingStateStr, true, out SoftwareUpdateReconciliationState existingState))
                    {
                        bool illegalRegression =
                            ((existingHasDispatch || existingState != SoftwareUpdateReconciliationState.IntentPersisted)
                                && record.ReconciliationState == SoftwareUpdateReconciliationState.IntentPersisted)
                            || (existingState is SoftwareUpdateReconciliationState.Running
                                    or SoftwareUpdateReconciliationState.TimedOutPendingReconciliation
                                    or SoftwareUpdateReconciliationState.CommunicationOrObservationFailed
                                    or SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation
                                && record.ReconciliationState is SoftwareUpdateReconciliationState.Dispatching
                                    or SoftwareUpdateReconciliationState.ConfirmedLaunchFailure);

                        if (illegalRegression)
                        {
                            tx.Rollback();
                            string regressMsg = $"Rejected stale software update state regression for '{record.OperationInstanceId}': '{existingState}' -> '{record.ReconciliationState}'.";
                            return new PersistenceWriteResult(false, regressMsg);
                        }
                    }

                    string? existingRawDescJson = existingReader.IsDBNull(3) ? null : existingReader.GetString(3);
                    (existingValidDescendants, bool existingJsonCorrupted) = ParsePersistedDescendants(existingRawDescJson);
                    bool existingCorruptedCol = !existingReader.IsDBNull(4) && existingReader.GetInt64(4) != 0;
                    bool existingIncompleteCol = !existingReader.IsDBNull(5) && existingReader.GetInt64(5) != 0;

                    existingDescendantCorrupted = existingCorruptedCol || existingJsonCorrupted;
                    existingObservationIncomplete = existingIncompleteCol;
                }
            }

            (IReadOnlyList<TrackedUpdateProcessIdentity> incomingValidDescendants, bool incomingHasInvalidEntries) =
                SanitizeDescendants(record.DescendantProcesses);
            IReadOnlyList<TrackedUpdateProcessIdentity> mergedValidDescendants =
                MergeValidDescendants(existingValidDescendants, incomingValidDescendants);

            bool mergedDescendantCorrupted =
                record.DescendantEvidenceCorrupted || existingDescendantCorrupted || incomingHasInvalidEntries;
            bool mergedObservationIncomplete =
                record.ProcessTreeObservationIncomplete || existingObservationIncomplete;

            string descendantsJson = JsonSerializer.Serialize(mergedValidDescendants);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO software_update_operations (
                    operation_instance_id, batch_id, package_id, package_name, source,
                    installed_version_before, target_version, observed_installed_version_after,
                    created_at_utc, created_at_ms, dispatched_at_utc, updated_at_utc, updated_at_ms,
                    process_id, process_creation_time_100ns, process_creation_time_utc,
                    expected_executable_path, descendant_processes_json,
                    reconciliation_state, is_resolved, terminal_status, exit_code, restart_required,
                    terminal_evidence, reason,
                    boot_id, recovery_timestamp_utc, reboot_evidence_required, reboot_evidence_established,
                    descendant_evidence_corrupted, process_tree_observation_incomplete, restart_disposition)
                VALUES (
                    @instanceId, @batchId, @pkgId, @pkgName, @source,
                    @verBefore, @targetVer, @observedAfter,
                    @createdUtc, @createdMs, @dispatchedUtc, @updatedUtc, @updatedMs,
                    @pid, @procCtime100ns, @procCtimeUtc,
                    @expectedExe, @descendantsJson,
                    @state, @isResolved, @terminalStatus, @exitCode, @restartRequired,
                    @terminalEvidence, @reason,
                    @bootId, @recoveryTsUtc, @rebootReq, @rebootEst,
                    @descCorrupted, @obsIncomplete, @restartDisposition)
                ON CONFLICT(operation_instance_id) DO UPDATE SET
                    observed_installed_version_after = COALESCE(excluded.observed_installed_version_after, software_update_operations.observed_installed_version_after),
                    dispatched_at_utc = COALESCE(excluded.dispatched_at_utc, software_update_operations.dispatched_at_utc),
                    updated_at_utc = excluded.updated_at_utc,
                    updated_at_ms = excluded.updated_at_ms,
                    process_id = COALESCE(excluded.process_id, software_update_operations.process_id),
                    process_creation_time_100ns = COALESCE(excluded.process_creation_time_100ns, software_update_operations.process_creation_time_100ns),
                    process_creation_time_utc = COALESCE(excluded.process_creation_time_utc, software_update_operations.process_creation_time_utc),
                    expected_executable_path = COALESCE(excluded.expected_executable_path, software_update_operations.expected_executable_path),
                    descendant_processes_json = excluded.descendant_processes_json,
                    reconciliation_state = excluded.reconciliation_state,
                    is_resolved = excluded.is_resolved,
                    terminal_status = COALESCE(excluded.terminal_status, software_update_operations.terminal_status),
                    exit_code = COALESCE(excluded.exit_code, software_update_operations.exit_code),
                    restart_disposition = COALESCE(NULLIF(excluded.restart_disposition, 'None'), software_update_operations.restart_disposition),
                    restart_required = CASE WHEN excluded.restart_required <> 0 THEN 1 ELSE software_update_operations.restart_required END,
                    terminal_evidence = COALESCE(excluded.terminal_evidence, software_update_operations.terminal_evidence),
                    reason = excluded.reason,
                    boot_id = COALESCE(software_update_operations.boot_id, excluded.boot_id),
                    recovery_timestamp_utc = COALESCE(excluded.recovery_timestamp_utc, software_update_operations.recovery_timestamp_utc),
                    reboot_evidence_required = CASE WHEN excluded.reboot_evidence_required <> 0 THEN 1 ELSE software_update_operations.reboot_evidence_required END,
                    reboot_evidence_established = CASE WHEN excluded.reboot_evidence_established <> 0 THEN 1 ELSE software_update_operations.reboot_evidence_established END,
                    descendant_evidence_corrupted = CASE WHEN excluded.descendant_evidence_corrupted <> 0 THEN 1 ELSE software_update_operations.descendant_evidence_corrupted END,
                    process_tree_observation_incomplete = CASE WHEN excluded.process_tree_observation_incomplete <> 0 THEN 1 ELSE software_update_operations.process_tree_observation_incomplete END;
                """;
            cmd.Parameters.AddWithValue("@instanceId", record.OperationInstanceId);
            cmd.Parameters.AddWithValue("@batchId", record.BatchId);
            cmd.Parameters.AddWithValue("@pkgId", record.PackageId);
            cmd.Parameters.AddWithValue("@pkgName", record.PackageName);
            cmd.Parameters.AddWithValue("@source", record.Source);
            cmd.Parameters.AddWithValue("@verBefore", (object?)record.InstalledVersionBefore ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@targetVer", record.TargetVersion);
            cmd.Parameters.AddWithValue("@observedAfter", (object?)record.ObservedInstalledVersionAfter ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@createdUtc", record.CreatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@createdMs", record.CreatedAtUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@dispatchedUtc", record.DispatchedAtUtc.HasValue ? record.DispatchedAtUtc.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@updatedUtc", record.UpdatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@updatedMs", record.UpdatedAtUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@pid", record.ProcessId.HasValue ? record.ProcessId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@procCtime100ns", record.ProcessCreationTime100ns.HasValue ? record.ProcessCreationTime100ns.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@procCtimeUtc", record.ProcessCreationTimeUtc.HasValue ? record.ProcessCreationTimeUtc.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@expectedExe", (object?)record.ExpectedExecutablePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@descendantsJson", descendantsJson);
            cmd.Parameters.AddWithValue("@state", record.ReconciliationState.ToString());
            cmd.Parameters.AddWithValue("@isResolved", record.IsResolved ? 1 : 0);
            cmd.Parameters.AddWithValue("@terminalStatus", record.TerminalStatus.HasValue ? record.TerminalStatus.Value.ToString() : DBNull.Value);
            cmd.Parameters.AddWithValue("@exitCode", record.ExitCode.HasValue ? record.ExitCode.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@restartRequired", record.RestartRequired ? 1 : 0);
            cmd.Parameters.AddWithValue("@restartDisposition", record.RestartDisposition.ToString());
            cmd.Parameters.AddWithValue("@terminalEvidence", (object?)record.TerminalEvidence ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@reason", (object?)record.Reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@bootId", record.BootId.HasValue ? record.BootId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@recoveryTsUtc", record.RecoveryTimestampUtc.HasValue ? record.RecoveryTimestampUtc.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@rebootReq", record.RebootEvidenceRequired ? 1 : 0);
            cmd.Parameters.AddWithValue("@rebootEst", record.RebootEvidenceEstablished ? 1 : 0);
            cmd.Parameters.AddWithValue("@descCorrupted", mergedDescendantCorrupted ? 1 : 0);
            cmd.Parameters.AddWithValue("@obsIncomplete", mergedObservationIncomplete ? 1 : 0);
            cmd.ExecuteNonQuery();

            tx.Commit();
            MarkHealthy();
            return new PersistenceWriteResult(true);
        }
        catch (Exception ex)
        {
            RecordFailure("Durable software update operation write failed", ex, attemptEventLog: false);
            return new PersistenceWriteResult(false, $"Durable software update operation write failed: {ex.Message}");
        }
    }

    public IReadOnlyList<DurableSoftwareUpdateOperationRecord> QueryUnresolvedSoftwareUpdateOperations()
    {
        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            var list = new List<DurableSoftwareUpdateOperationRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT operation_instance_id, batch_id, package_id, package_name, source,
                       installed_version_before, target_version, observed_installed_version_after,
                       created_at_utc, dispatched_at_utc, updated_at_utc,
                       process_id, process_creation_time_100ns, process_creation_time_utc,
                       expected_executable_path, descendant_processes_json,
                       reconciliation_state, is_resolved, terminal_status, exit_code, restart_required,
                       terminal_evidence, reason,
                       boot_id, recovery_timestamp_utc, reboot_evidence_required, reboot_evidence_established,
                       descendant_evidence_corrupted, process_tree_observation_incomplete, restart_disposition
                FROM software_update_operations
                WHERE is_resolved = 0
                ORDER BY created_at_ms ASC, operation_instance_id ASC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadSoftwareUpdateOperationRecord(reader));
            }
            return list;
        }
        catch (Exception ex)
        {
            RecordFailure("Unresolved software update operations query failed", ex, attemptEventLog: false);
            throw new PersistenceOperationException($"Failed to query unresolved software update operations: {ex.Message}", ex);
        }
    }

    public IReadOnlyList<DurableSoftwareUpdateOperationRecord> QueryRecentSoftwareUpdateOperations(int maxRows = 50) =>
        ReadSoftwareUpdateHistory(Math.Clamp(maxRows, 1, 500));

    // The global recent-history limit can hide an outstanding restart or a package's last failure.
    public IReadOnlyList<DurableSoftwareUpdateOperationRecord> QuerySoftwareUpdateOutcomes() =>
        ReadSoftwareUpdateHistory(null);

    private IReadOnlyList<DurableSoftwareUpdateOperationRecord> ReadSoftwareUpdateHistory(int? limit)
    {
        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            var list = new List<DurableSoftwareUpdateOperationRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT operation_instance_id, batch_id, package_id, package_name, source,
                       installed_version_before, target_version, observed_installed_version_after,
                       created_at_utc, dispatched_at_utc, updated_at_utc,
                       process_id, process_creation_time_100ns, process_creation_time_utc,
                       expected_executable_path, descendant_processes_json,
                       reconciliation_state, is_resolved, terminal_status, exit_code, restart_required,
                       terminal_evidence, reason,
                       boot_id, recovery_timestamp_utc, reboot_evidence_required, reboot_evidence_established,
                       descendant_evidence_corrupted, process_tree_observation_incomplete, restart_disposition
                FROM software_update_operations
                """ + (limit.HasValue
                ? " ORDER BY updated_at_ms DESC, operation_instance_id DESC LIMIT @limit;"
                : """

                  WHERE is_resolved = 1 AND exit_code IS NOT NULL
                    AND reconciliation_state IN ('Completed', 'RestartRequired', 'Failed', 'Skipped', 'Inconclusive')
                  ORDER BY updated_at_ms DESC, operation_instance_id DESC;
                  """);
            if (limit.HasValue) cmd.Parameters.AddWithValue("@limit", limit.Value);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadSoftwareUpdateOperationRecord(reader));
            }
            return list;
        }
        catch (Exception ex)
        {
            RecordFailure("Recent software update operations query failed", ex, attemptEventLog: false);
            if (!limit.HasValue) throw;
            return Array.Empty<DurableSoftwareUpdateOperationRecord>();
        }
    }

    private static DurableSoftwareUpdateOperationRecord ReadSoftwareUpdateOperationRecord(SqliteDataReader reader)
    {
        string instanceId = reader.GetString(0);
        string batchId = reader.GetString(1);
        string pkgId = reader.GetString(2);
        string pkgName = reader.GetString(3);
        string source = reader.GetString(4);
        string? verBefore = reader.IsDBNull(5) ? null : reader.GetString(5);
        string targetVer = reader.GetString(6);
        string? observedAfter = reader.IsDBNull(7) ? null : reader.GetString(7);
        DateTimeOffset createdUtc = DateTimeOffset.TryParse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cDt)
            ? cDt
            : DateTimeOffset.UtcNow;
        DateTimeOffset? dispatchedUtc = reader.IsDBNull(9)
            ? null
            : (DateTimeOffset.TryParse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dDt) ? dDt : null);
        DateTimeOffset updatedUtc = DateTimeOffset.TryParse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var uDt)
            ? uDt
            : createdUtc;
        int? pid = reader.IsDBNull(11) ? null : reader.GetInt32(11);
        long? procCtime100ns = reader.IsDBNull(12) ? null : reader.GetInt64(12);
        DateTimeOffset? procCtimeUtc = reader.IsDBNull(13)
            ? null
            : (DateTimeOffset.TryParse(reader.GetString(13), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var pDt) ? pDt : null);
        string? expectedExe = reader.IsDBNull(14) ? null : reader.GetString(14);
        string? rawDescJson = reader.IsDBNull(15) ? null : reader.GetString(15);
        (IReadOnlyList<TrackedUpdateProcessIdentity> descendants, bool jsonDescendantCorrupted) =
            ParsePersistedDescendants(rawDescJson);

        SoftwareUpdateReconciliationState state = Enum.TryParse<SoftwareUpdateReconciliationState>(reader.GetString(16), ignoreCase: true, out var parsedState)
            ? parsedState
            : SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation;
        bool isResolved = reader.GetInt64(17) != 0;
        SecurityOperationStatus? terminalStatus = reader.IsDBNull(18)
            ? null
            : (Enum.TryParse<SecurityOperationStatus>(reader.GetString(18), ignoreCase: true, out var parsedTerm) ? parsedTerm : null);
        int? exitCode = reader.IsDBNull(19) ? null : reader.GetInt32(19);
        bool restartRequired = reader.GetInt64(20) != 0;
        string? terminalEvidence = reader.IsDBNull(21) ? null : reader.GetString(21);
        string? reason = reader.IsDBNull(22) ? null : reader.GetString(22);
        int? bootId = reader.FieldCount > 23 && !reader.IsDBNull(23) ? reader.GetInt32(23) : null;
        DateTimeOffset? recoveryTsUtc = reader.FieldCount > 24 && !reader.IsDBNull(24)
            ? (DateTimeOffset.TryParse(reader.GetString(24), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var rDt) ? rDt : null)
            : null;
        bool rebootReq = reader.FieldCount > 25 && !reader.IsDBNull(25) && reader.GetInt64(25) != 0;
        bool rebootEst = reader.FieldCount > 26 && !reader.IsDBNull(26) && reader.GetInt64(26) != 0;
        bool colDescendantCorrupted = reader.FieldCount > 27 && !reader.IsDBNull(27) && reader.GetInt64(27) != 0;
        bool processTreeObservationIncomplete = reader.FieldCount > 28 && !reader.IsDBNull(28) && reader.GetInt64(28) != 0;
        bool descendantEvidenceCorrupted = jsonDescendantCorrupted || colDescendantCorrupted;

        return new DurableSoftwareUpdateOperationRecord(
            OperationInstanceId: instanceId,
            BatchId: batchId,
            PackageId: pkgId,
            PackageName: pkgName,
            Source: source,
            InstalledVersionBefore: verBefore,
            TargetVersion: targetVer,
            ObservedInstalledVersionAfter: observedAfter,
            CreatedAtUtc: createdUtc,
            DispatchedAtUtc: dispatchedUtc,
            UpdatedAtUtc: updatedUtc,
            ProcessId: pid,
            ProcessCreationTime100ns: procCtime100ns,
            ProcessCreationTimeUtc: procCtimeUtc,
            ExpectedExecutablePath: expectedExe,
            DescendantProcesses: descendants,
            ReconciliationState: state,
            IsResolved: isResolved,
            TerminalStatus: terminalStatus,
            ExitCode: exitCode,
            RestartRequired: restartRequired,
            TerminalEvidence: terminalEvidence,
            Reason: reason,
            DescendantEvidenceCorrupted: descendantEvidenceCorrupted,
            ProcessTreeObservationIncomplete: processTreeObservationIncomplete,
            BootId: bootId,
            RecoveryTimestampUtc: recoveryTsUtc,
            RebootEvidenceRequired: rebootReq,
            RebootEvidenceEstablished: rebootEst,
            RestartDisposition: ReadRestartDisposition(reader, 29, restartRequired, exitCode));
    }

    private static (IReadOnlyList<TrackedUpdateProcessIdentity> Valid, bool Corrupted) ParsePersistedDescendants(string? rawDescJson)
    {
        if (rawDescJson is null)
        {
            return (Array.Empty<TrackedUpdateProcessIdentity>(), false);
        }

        try
        {
            List<TrackedUpdateProcessIdentity>? parsed = JsonSerializer.Deserialize<List<TrackedUpdateProcessIdentity>>(rawDescJson);
            if (parsed is null)
            {
                return (Array.Empty<TrackedUpdateProcessIdentity>(), true);
            }

            return SanitizeDescendants(parsed);
        }
        catch
        {
            // R-011C-02 / 011C-R4: NEVER silently convert unreadable persisted descendant evidence into a trustworthy empty list!
            return (Array.Empty<TrackedUpdateProcessIdentity>(), true);
        }
    }

    private static (IReadOnlyList<TrackedUpdateProcessIdentity> Valid, bool HasInvalidEntries) SanitizeDescendants(
        IReadOnlyList<TrackedUpdateProcessIdentity>? items)
    {
        if (items is null || items.Count == 0)
        {
            return (Array.Empty<TrackedUpdateProcessIdentity>(), false);
        }

        var valid = new List<TrackedUpdateProcessIdentity>(items.Count);
        bool hasInvalid = false;
        foreach (TrackedUpdateProcessIdentity item in items)
        {
            if (item is null || item.ProcessId <= 0 || item.CreationTime100ns <= 0)
            {
                hasInvalid = true;
            }
            else
            {
                valid.Add(item);
            }
        }

        return (valid, hasInvalid);
    }

    private static IReadOnlyList<TrackedUpdateProcessIdentity> MergeValidDescendants(
        IReadOnlyList<TrackedUpdateProcessIdentity> existing,
        IReadOnlyList<TrackedUpdateProcessIdentity> incoming)
    {
        if (existing.Count == 0) return incoming;
        if (incoming.Count == 0) return existing;

        var merged = new Dictionary<(int Pid, long CreationTime100ns), TrackedUpdateProcessIdentity>();
        foreach (TrackedUpdateProcessIdentity d in existing)
        {
            merged[(d.ProcessId, d.CreationTime100ns)] = d;
        }
        foreach (TrackedUpdateProcessIdentity d in incoming)
        {
            merged[(d.ProcessId, d.CreationTime100ns)] = d;
        }

        return merged.Values.ToList();
    }

    public StorageStatistics GetStorageStatistics()
    {
        long fileSize = ComputeTotalDatabaseBytes(_databasePath);
        long droppedBatches = DroppedTelemetryBatchCount;
        long droppedSamples = DroppedTelemetrySampleCount;
        long failedWrites = FailedWriteCount;
        string journal;
        int schemaVer;
        bool healthy;
        string? lastErr;
        lock (_statusSync)
        {
            journal = _journalMode;
            schemaVer = _schemaVersion;
            healthy = _isHealthy;
            lastErr = _lastError;
        }

        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            long sampleCount = ExecuteCount(conn, "SELECT COUNT(*) FROM telemetry_samples;");
            long tickCount = ExecuteCount(conn, "SELECT COUNT(*) FROM telemetry_sample_ticks;");
            long activityCount = ExecuteCount(conn, "SELECT COUNT(*) FROM activity_events;");
            var (oldTel, newTel) = ExecuteTimeBounds(conn, "telemetry_samples");
            var (oldAct, newAct) = ExecuteTimeBounds(conn, "activity_events");

            return new StorageStatistics(
                DatabasePath: _databasePath,
                DatabaseSizeBytes: fileSize,
                SchemaVersion: schemaVer,
                JournalMode: journal,
                IsHealthy: healthy,
                LastError: lastErr,
                TelemetrySampleCount: sampleCount,
                TelemetryTickCount: tickCount,
                ActivityEventCount: activityCount,
                OldestTelemetryUtc: oldTel,
                NewestTelemetryUtc: newTel,
                OldestActivityUtc: oldAct,
                NewestActivityUtc: newAct,
                TelemetryRetentionDays: _telemetryRetentionDays,
                ActivityRetentionDays: _activityRetentionDays,
                DroppedTelemetryBatchCount: droppedBatches,
                DroppedTelemetrySampleCount: droppedSamples,
                FailedWriteCount: failedWrites);
        }
        catch (Exception ex)
        {
            return new StorageStatistics(
                DatabasePath: _databasePath,
                DatabaseSizeBytes: fileSize,
                SchemaVersion: schemaVer,
                JournalMode: journal,
                IsHealthy: false,
                LastError: ex.Message,
                TelemetrySampleCount: 0,
                TelemetryTickCount: 0,
                ActivityEventCount: 0,
                OldestTelemetryUtc: null,
                NewestTelemetryUtc: null,
                OldestActivityUtc: null,
                NewestActivityUtc: null,
                TelemetryRetentionDays: _telemetryRetentionDays,
                ActivityRetentionDays: _activityRetentionDays,
                DroppedTelemetryBatchCount: droppedBatches,
                DroppedTelemetrySampleCount: droppedSamples,
                FailedWriteCount: failedWrites);
        }
    }

    public ClearDataResult ClearTelemetryHistory() =>
        ClearTelemetryHistory(DefaultSyncControlTimeout, CancellationToken.None);

    public ClearDataResult ClearTelemetryHistory(TimeSpan? timeout, CancellationToken cancellationToken = default) =>
        EnqueueAndWaitClearAsync(ControlWorkKind.ClearTelemetry, "telemetry", timeout ?? DefaultSyncControlTimeout, cancellationToken).GetAwaiter().GetResult();

    public Task<ClearDataResult> ClearTelemetryHistoryAsync(TimeSpan? timeout, CancellationToken cancellationToken, Action onCommitted) =>
        EnqueueAndWaitClearAsync(ControlWorkKind.ClearTelemetry, "telemetry", timeout ?? DefaultSyncControlTimeout, cancellationToken, onCommitted);

    public ClearDataResult ClearActivityLog() =>
        ClearActivityLog(DefaultSyncControlTimeout, CancellationToken.None);

    public ClearDataResult ClearActivityLog(TimeSpan? timeout, CancellationToken cancellationToken = default) =>
        EnqueueAndWaitClearAsync(ControlWorkKind.ClearActivity, "activity", timeout ?? DefaultSyncControlTimeout, cancellationToken).GetAwaiter().GetResult();

    private async Task<ClearDataResult> EnqueueAndWaitClearAsync(
        ControlWorkKind kind,
        string target,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action? onCommitted = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new ClearDataResult(target, false, 0, "Persistence store has been disposed.", ClearOperationState.RejectedBeforeAdmission);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new ClearDataResult(target, false, 0, $"Clear ({target}) was cancelled before admission.", ClearOperationState.CancelledBeforeExecution);
        }

        TimeSpan effectiveTimeout = timeout <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(50) : timeout;
        ControlWorkItem item;
        TaskCompletionSource<ClearDataResult> tcs;
        PersistenceFailureNotice? rejectionNotice = null;

        lock (_queueSync)
        {
            if (!_acceptingWrites || _writerExited)
            {
                return new ClearDataResult(target, false, 0, "Persistence store is shutting down and cannot clear data.", ClearOperationState.RejectedBeforeAdmission);
            }

            if (_pendingBoundedControlCount >= _controlQueueCapacity)
            {
                string msg = $"Persistence control queue is saturated ({_controlQueueCapacity} pending items); clear ({target}) rejected before admission.";
                rejectionNotice = RecordWriteFailureLocked($"clear:{target}", msg, isReliableFailure: true, wasQueueRejection: true);
                RecordFailureMessageOnly(msg);
                item = null!;
                tcs = null!;
            }
            else
            {
                tcs = new TaskCompletionSource<ClearDataResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                long seq = ++_nextSeq;
                item = new ControlWorkItem
                {
                    Seq = seq,
                    Kind = kind,
                    ClearTcs = tcs,
                    OnClearCommitted = onCommitted,
                    ClearState = ClearOperationState.Queued,
                    CountedInBoundedControl = true
                };
                EnqueueControlItemLocked(item);
                _pendingBoundedControlCount++;
            }
        }

        if (rejectionNotice is not null)
        {
            NotifyPersistenceFailureNonRecursive(rejectionNotice);
            return new ClearDataResult(target, false, 0, rejectionNotice.Message, ClearOperationState.RejectedBeforeAdmission);
        }

        try
        {
            return await tcs.Task.WaitAsync(effectiveTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (_queueSync)
            {
                // R-011B-03 / R-011B-03-R2a: Atomically cancel before execution AND physically unlink the node
                // from _controlQueue so cancelled items never accumulate unboundedly under a stalled writer.
                if (item.ClearState == ClearOperationState.Queued)
                {
                    item.ClearState = ClearOperationState.CancelledBeforeExecution;
                    if (item.QueueNode is not null && ReferenceEquals(item.QueueNode.List, _controlQueue))
                    {
                        _controlQueue.Remove(item.QueueNode);
                        item.QueueNode = null;
                    }
                    if (item.CountedInBoundedControl)
                    {
                        item.CountedInBoundedControl = false;
                        _pendingBoundedControlCount = Math.Max(0, _pendingBoundedControlCount - 1);
                    }
                    var cancelledResult = new ClearDataResult(
                        target,
                        Cleared: false,
                        DeletedRecords: 0,
                        Message: $"Clear ({target}) timed out or was cancelled before execution started and will not run.",
                        State: ClearOperationState.CancelledBeforeExecution);
                    item.CompletedClearResult = cancelledResult;
                    item.ClearTcs?.TrySetResult(cancelledResult);
                    return cancelledResult;
                }

                if (item.ClearState is ClearOperationState.Committed or ClearOperationState.Failed && item.CompletedClearResult is not null)
                {
                    return item.CompletedClearResult;
                }

                return new ClearDataResult(
                    target,
                    Cleared: false,
                    DeletedRecords: 0,
                    Message: $"Clear ({target}) is already executing in SQLite; final outcome is indeterminate within the caller deadline.",
                    State: ClearOperationState.OutcomeIndeterminate);
            }
        }
        catch (Exception ex)
        {
            return new ClearDataResult(target, false, 0, $"Failed to clear {target}: {ex.Message}", ClearOperationState.Failed);
        }
    }

    private ClearDataResult ExecuteClearTelemetrySync()
    {
        try
        {
            _beforeOperationHook?.Invoke("clear:telemetry");
            using SqliteConnection conn = OpenConfiguredConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            long deleted = 0;

            using (var cmd1 = conn.CreateCommand())
            {
                cmd1.Transaction = tx;
                cmd1.CommandText = "DELETE FROM telemetry_samples;";
                deleted += cmd1.ExecuteNonQuery();
            }
            using (var cmd2 = conn.CreateCommand())
            {
                cmd2.Transaction = tx;
                cmd2.CommandText = "DELETE FROM telemetry_sample_ticks;";
                cmd2.ExecuteNonQuery();
            }

            InsertActivityRow(conn, tx, new ActivityEventCreateRequest(
                ActivityCategory.Persistence,
                ActivitySeverity.Info,
                "persistence:cleared",
                "Hardware telemetry history cleared",
                $"Manually cleared {deleted} persisted hardware telemetry records from local VERGIL storage.",
                ActivityResult.Success));

            tx.Commit();
            MarkHealthy();
            return new ClearDataResult("telemetry", true, deleted, $"Cleared {deleted} persisted hardware telemetry records.", ClearOperationState.Committed);
        }
        catch (Exception ex)
        {
            RecordFailure("Failed to clear telemetry history", ex, attemptEventLog: false);
            return new ClearDataResult("telemetry", false, 0, $"Failed to clear telemetry history: {ex.Message}", ClearOperationState.Failed);
        }
    }

    private ClearDataResult ExecuteClearActivitySync()
    {
        try
        {
            _beforeOperationHook?.Invoke("clear:activity");
            using SqliteConnection conn = OpenConfiguredConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            long deleted;

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM activity_events;";
                deleted = cmd.ExecuteNonQuery();
            }

            InsertActivityRow(conn, tx, new ActivityEventCreateRequest(
                ActivityCategory.Persistence,
                ActivitySeverity.Info,
                "persistence:cleared",
                "Activity Log cleared",
                $"Manually cleared {deleted} persisted activity events from local VERGIL storage.",
                ActivityResult.Success));

            tx.Commit();
            MarkHealthy();
            return new ClearDataResult("activity", true, deleted, $"Cleared {deleted} persisted activity log events.", ClearOperationState.Committed);
        }
        catch (Exception ex)
        {
            RecordFailure("Failed to clear activity log", ex, attemptEventLog: false);
            return new ClearDataResult("activity", false, 0, $"Failed to clear activity log: {ex.Message}", ClearOperationState.Failed);
        }
    }

    public int EnforceRetention(DateTimeOffset? nowUtc = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        TaskCompletionSource<int> tcs;
        PersistenceFailureNotice? rejectionNotice = null;
        lock (_queueSync)
        {
            if (!_acceptingWrites || _writerExited)
            {
                return 0;
            }

            if (_pendingBoundedControlCount >= _controlQueueCapacity)
            {
                string msg = $"Persistence control queue is saturated ({_controlQueueCapacity} pending items); retention request rejected before admission.";
                rejectionNotice = RecordWriteFailureLocked("retention", msg, isReliableFailure: false, wasQueueRejection: true);
                RecordFailureMessageOnly(msg);
                tcs = null!;
            }
            else
            {
                tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                long seq = ++_nextSeq;
                EnqueueControlItemLocked(new ControlWorkItem
                {
                    Seq = seq,
                    Kind = ControlWorkKind.Retention,
                    RetentionNowUtc = nowUtc ?? DateTimeOffset.UtcNow,
                    RetentionTcs = tcs,
                    CountedInBoundedControl = true
                });
                _pendingBoundedControlCount++;
            }
        }

        if (rejectionNotice is not null)
        {
            NotifyPersistenceFailureNonRecursive(rejectionNotice);
            return 0;
        }

        try
        {
            return tcs.Task.WaitAsync(DefaultSyncControlTimeout).GetAwaiter().GetResult();
        }
        catch
        {
            return 0;
        }
    }

    private int ExecuteRetentionSync(DateTimeOffset nowUtc)
    {
        try
        {
            _beforeOperationHook?.Invoke("retention");
            using SqliteConnection conn = OpenConfiguredConnection();
            int removed = EnforceRetentionInternal(conn, nowUtc);
            MarkHealthy();
            return removed;
        }
        catch (Exception ex)
        {
            RecordFailure("Retention cleanup failed", ex, attemptEventLog: false);
            return 0;
        }
    }

    private int EnforceRetentionInternal(SqliteConnection conn, DateTimeOffset nowUtc)
    {
        long telemetryCutoffMs = nowUtc.AddDays(-_telemetryRetentionDays).ToUnixTimeMilliseconds();
        long activityCutoffMs = nowUtc.AddDays(-_activityRetentionDays).ToUnixTimeMilliseconds();
        int removed = 0;

        using SqliteTransaction tx = conn.BeginTransaction();

        using (var delSamples = conn.CreateCommand())
        {
            delSamples.Transaction = tx;
            delSamples.CommandText = "DELETE FROM telemetry_samples WHERE timestamp_ms < @cutoff;";
            delSamples.Parameters.AddWithValue("@cutoff", telemetryCutoffMs);
            removed += delSamples.ExecuteNonQuery();
        }

        using (var delTicks = conn.CreateCommand())
        {
            delTicks.Transaction = tx;
            delTicks.CommandText = "DELETE FROM telemetry_sample_ticks WHERE timestamp_ms < @cutoff;";
            delTicks.Parameters.AddWithValue("@cutoff", telemetryCutoffMs);
            delTicks.ExecuteNonQuery();
        }

        using (var delEvents = conn.CreateCommand())
        {
            delEvents.Transaction = tx;
            delEvents.CommandText = "DELETE FROM activity_events WHERE timestamp_ms < @cutoff;";
            delEvents.Parameters.AddWithValue("@cutoff", activityCutoffMs);
            removed += delEvents.ExecuteNonQuery();
        }

        using (var delDiags = conn.CreateCommand())
        {
            delDiags.Transaction = tx;
            delDiags.CommandText = "DELETE FROM diagnostic_runs WHERE completed_at_ms < @cutoff;";
            delDiags.Parameters.AddWithValue("@cutoff", activityCutoffMs);
            removed += delDiags.ExecuteNonQuery();
        }

        using (var delMaint = conn.CreateCommand())
        {
            delMaint.Transaction = tx;
            delMaint.CommandText = "DELETE FROM maintenance_runs WHERE completed_at_ms < @cutoff;";
            delMaint.Parameters.AddWithValue("@cutoff", activityCutoffMs);
            removed += delMaint.ExecuteNonQuery();
        }

        using (var delSec = conn.CreateCommand())
        {
            delSec.Transaction = tx;
            delSec.CommandText = "DELETE FROM security_update_runs WHERE completed_at_ms < @cutoff;";
            delSec.Parameters.AddWithValue("@cutoff", activityCutoffMs);
            removed += delSec.ExecuteNonQuery();
        }

        using (var delNotifs = conn.CreateCommand())
        {
            delNotifs.Transaction = tx;
            delNotifs.CommandText = "DELETE FROM notifications WHERE created_at_ms < @cutoff;";
            delNotifs.Parameters.AddWithValue("@cutoff", activityCutoffMs);
            removed += delNotifs.ExecuteNonQuery();
        }

        // V-15: NEVER remove unresolved operational safety records (is_resolved = 0) during retention cleanup!
        using (var delServicing = conn.CreateCommand())
        {
            delServicing.Transaction = tx;
            delServicing.CommandText = "DELETE FROM servicing_operations WHERE is_resolved = 1 AND updated_at_ms < @cutoff;";
            delServicing.Parameters.AddWithValue("@cutoff", activityCutoffMs);
            removed += delServicing.ExecuteNonQuery();
        }

        // V-10: NEVER remove unresolved software update safety records (is_resolved = 0) during retention cleanup!
        using (var delSwUpdate = conn.CreateCommand())
        {
            delSwUpdate.Transaction = tx;
            delSwUpdate.CommandText = "DELETE FROM software_update_operations WHERE is_resolved = 1 AND updated_at_ms < @cutoff;";
            delSwUpdate.Parameters.AddWithValue("@cutoff", activityCutoffMs);
            removed += delSwUpdate.ExecuteNonQuery();
        }

        tx.Commit();
        return removed;
    }

    public long RecordNotification(AppNotification notification)
    {
        if (notification is null || Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO notifications (
                    notification_key, title_key, message_key, parameters_json,
                    category, severity, title, message,
                    created_at_utc, created_at_ms, is_read, is_dismissed
                ) VALUES (
                    @key, @tkey, @mkey, @params,
                    @cat, @sev, @title, @msg,
                    @ts, @ms, @read, @dismissed
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("@key", notification.NotificationKey);
            cmd.Parameters.AddWithValue("@tkey", notification.TitleKey);
            cmd.Parameters.AddWithValue("@mkey", notification.MessageKey);
            cmd.Parameters.AddWithValue("@params", JsonSerializer.Serialize(notification.Parameters));
            cmd.Parameters.AddWithValue("@cat", notification.Category.ToString());
            cmd.Parameters.AddWithValue("@sev", notification.Severity.ToString());
            cmd.Parameters.AddWithValue("@title", notification.Title);
            cmd.Parameters.AddWithValue("@msg", notification.Message);
            cmd.Parameters.AddWithValue("@ts", notification.CreatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@ms", notification.CreatedAtUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@read", notification.IsRead ? 1 : 0);
            cmd.Parameters.AddWithValue("@dismissed", notification.IsDismissed ? 1 : 0);

            long id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            MarkHealthy();
            return id;
        }
        catch (Exception ex)
        {
            RecordFailure("Failed to persist notification", ex, attemptEventLog: false);
            return 0;
        }
    }

    public IReadOnlyList<AppNotification> QueryActiveNotifications(int maxRows = 100)
    {
        int clampedMax = Math.Clamp(maxRows, 1, 500);
        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, notification_key, title_key, message_key, parameters_json,
                       category, severity, title, message, created_at_utc, is_read, is_dismissed
                FROM notifications
                WHERE is_dismissed = 0
                ORDER BY created_at_ms DESC, id DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", clampedMax);

            var list = new List<AppNotification>();
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long id = reader.GetInt64(0);
                string key = reader.GetString(1);
                string titleKey = reader.GetString(2);
                string messageKey = reader.GetString(3);
                string paramsJson = reader.GetString(4);
                string catRaw = reader.GetString(5);
                string sevRaw = reader.GetString(6);
                string title = reader.GetString(7);
                string message = reader.GetString(8);
                string tsRaw = reader.GetString(9);
                bool isRead = reader.GetInt64(10) != 0;
                bool isDismissed = reader.GetInt64(11) != 0;

                Dictionary<string, string> parameters;
                try
                {
                    parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(paramsJson)
                        ?? new Dictionary<string, string>(StringComparer.Ordinal);
                }
                catch
                {
                    parameters = new Dictionary<string, string>(StringComparer.Ordinal);
                }

                _ = Enum.TryParse(catRaw, ignoreCase: true, out NotificationCategory category);
                _ = Enum.TryParse(sevRaw, ignoreCase: true, out NotificationSeverity severity);
                _ = DateTimeOffset.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset createdAt);

                list.Add(new AppNotification(
                    Id: id,
                    NotificationKey: key,
                    TitleKey: titleKey,
                    MessageKey: messageKey,
                    Parameters: parameters,
                    Category: category,
                    Severity: severity,
                    Title: title,
                    Message: message,
                    CreatedAtUtc: createdAt,
                    IsRead: isRead,
                    IsDismissed: isDismissed));
            }

            MarkHealthy();
            return list;
        }
        catch (Exception ex)
        {
            RecordFailure("Failed to query notifications", ex, attemptEventLog: false);
            return Array.Empty<AppNotification>();
        }
    }

    public void MarkNotificationsRead(long? notificationId = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            using var cmd = conn.CreateCommand();
            if (notificationId.HasValue)
            {
                cmd.CommandText = "UPDATE notifications SET is_read = 1 WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", notificationId.Value);
            }
            else
            {
                cmd.CommandText = "UPDATE notifications SET is_read = 1 WHERE is_dismissed = 0;";
            }
            cmd.ExecuteNonQuery();
            MarkHealthy();
        }
        catch (Exception ex)
        {
            RecordFailure("Failed to mark notification read", ex, attemptEventLog: false);
        }
    }

    public void DismissNotification(long notificationId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE notifications SET is_dismissed = 1, is_read = 1 WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", notificationId);
            cmd.ExecuteNonQuery();
            MarkHealthy();
        }
        catch (Exception ex)
        {
            RecordFailure("Failed to dismiss notification", ex, attemptEventLog: false);
        }
    }

    public void ClearNotifications()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            using SqliteConnection conn = OpenConfiguredConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE notifications SET is_dismissed = 1, is_read = 1 WHERE is_dismissed = 0;";
            cmd.ExecuteNonQuery();
            MarkHealthy();
        }
        catch (Exception ex)
        {
            RecordFailure("Failed to clear notifications", ex, attemptEventLog: false);
        }
    }

    private static (string WhereClause, List<(string Name, object Value)> Parameters) BuildActivityWhereClause(ActivityLogQuery query)
    {
        var clauses = new List<string>();
        var parameters = new List<(string, object)>();

        string range = (query.Range ?? "24h").Trim().ToLowerInvariant();
        TimeSpan? span = range switch
        {
            "24h" => TimeSpan.FromHours(24),
            "7d" => TimeSpan.FromDays(7),
            "90d" => TimeSpan.FromDays(90),
            "all" => null,
            _ => TimeSpan.FromHours(24)
        };
        if (span.HasValue)
        {
            clauses.Add("timestamp_ms >= @cutoffMs");
            parameters.Add(("@cutoffMs", (DateTimeOffset.UtcNow - span.Value).ToUnixTimeMilliseconds()));
        }

        if (!string.IsNullOrWhiteSpace(query.Category)
            && !query.Category.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("LOWER(category) = LOWER(@category)");
            parameters.Add(("@category", query.Category.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(query.Severity)
            && !query.Severity.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("LOWER(severity) = LOWER(@severity)");
            parameters.Add(("@severity", query.Severity.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            string escaped = query.Keyword.Trim()
                .Replace(@"\", @"\\", StringComparison.Ordinal)
                .Replace("%", @"\%", StringComparison.Ordinal)
                .Replace("_", @"\_", StringComparison.Ordinal);
            clauses.Add("(title LIKE @kw ESCAPE '\\' OR description LIKE @kw ESCAPE '\\' OR event_type LIKE @kw ESCAPE '\\' OR COALESCE(details, '') LIKE @kw ESCAPE '\\')");
            parameters.Add(("@kw", $"%{escaped}%"));
        }

        string where = clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses);
        return (where, parameters);
    }

    private static void AddParameters(SqliteCommand cmd, List<(string Name, object Value)> parameters)
    {
        foreach (var (name, val) in parameters)
        {
            cmd.Parameters.AddWithValue(name, val);
        }
    }

    private static ActivityEventRecord ReadActivityRecord(SqliteDataReader reader)
    {
        long id = reader.GetInt64(0);
        DateTimeOffset ts = DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;
        ActivityCategory cat = Enum.TryParse<ActivityCategory>(reader.GetString(2), ignoreCase: true, out var c) ? c : ActivityCategory.System;
        ActivitySeverity sev = Enum.TryParse<ActivitySeverity>(reader.GetString(3), ignoreCase: true, out var s) ? s : ActivitySeverity.Info;
        string evType = reader.GetString(4);
        string title = reader.GetString(5);
        string desc = reader.GetString(6);
        ActivityResult res = Enum.TryParse<ActivityResult>(reader.GetString(7), ignoreCase: true, out var r) ? r : ActivityResult.Info;
        string? details = reader.IsDBNull(8) ? null : reader.GetString(8);

        return new ActivityEventRecord(id, ts, cat, sev, evType, title, desc, res, details);
    }

    private static double? GetOpt(Dictionary<string, double>? map, string key) =>
        map is not null && map.TryGetValue(key, out double v) ? v : null;

    private static long ExecuteCount(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static (DateTimeOffset? Oldest, DateTimeOffset? Newest) ExecuteTimeBounds(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT MIN(timestamp_ms), MAX(timestamp_ms) FROM {tableName};";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return (null, null);
        }

        DateTimeOffset? oldest = reader.IsDBNull(0) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0));
        DateTimeOffset? newest = reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1));
        return (oldest, newest);
    }

    private static long ComputeTotalDatabaseBytes(string dbPath)
    {
        long total = 0;
        foreach (string candidate in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    total += new FileInfo(candidate).Length;
                }
            }
            catch
            {
                // Ignore transient file access issues.
            }
        }
        return total;
    }

    private void MarkHealthy()
    {
        lock (_statusSync)
        {
            _isHealthy = true;
            _lastError = null;
        }
    }

    private void RecordFailureMessageOnly(string message)
    {
        lock (_statusSync)
        {
            _isHealthy = false;
            _lastError = message;
        }
    }

    private void RecordFailure(string context, Exception ex, bool attemptEventLog)
    {
        string msg = $"{context}: {ex.Message}";
        bool shouldAttemptLog = false;
        lock (_statusSync)
        {
            _isHealthy = false;
            _lastError = msg;
            if (attemptEventLog && DateTimeOffset.UtcNow - _lastPersistenceErrorEventUtc >= TimeSpan.FromMinutes(5))
            {
                _lastPersistenceErrorEventUtc = DateTimeOffset.UtcNow;
                shouldAttemptLog = true;
            }
        }

        if (shouldAttemptLog)
        {
            try
            {
                using SqliteConnection conn = OpenConfiguredConnection();
                InsertActivityRow(conn, null, new ActivityEventCreateRequest(
                    ActivityCategory.Persistence,
                    ActivitySeverity.Warning,
                    "persistence:error",
                    "Local database write warning",
                    msg,
                    ActivityResult.Failed));
            }
            catch
            {
                // Recording unavailable; live monitoring remains uninterrupted.
            }
        }
    }

    public async Task<PersistenceShutdownResult> ShutdownAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        TimeSpan effectiveTimeout = timeout ?? DefaultShutdownTimeout;
        if (effectiveTimeout != Timeout.InfiniteTimeSpan && effectiveTimeout <= TimeSpan.Zero)
        {
            effectiveTimeout = TimeSpan.FromMilliseconds(100);
        }

        TaskCompletionSource<bool>? shutdownTcs = null;
        lock (_queueSync)
        {
            if (!_shutdownRequested)
            {
                _shutdownRequested = true;
                _acceptingWrites = false;
                if (!_writerExited)
                {
                    shutdownTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    long seq = ++_nextSeq;
                    EnqueueControlItemLocked(new ControlWorkItem
                    {
                        Seq = seq,
                        Kind = ControlWorkKind.Shutdown,
                        ShutdownTcs = shutdownTcs
                    });
                }
            }
        }

        bool timedOut = false;
        try
        {
            await _writerLoopTask.WaitAsync(effectiveTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            timedOut = true;
            try { _writerAbortCts.Cancel(); } catch { }
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { _writerAbortCts.Cancel(); } catch { }
        }
        catch
        {
            // Writer failure captured below.
        }

        int failedWrites;
        int unflushedReliable;
        string? err;
        lock (_queueSync)
        {
            failedWrites = _shutdownFailedWriteCount;
            unflushedReliable = _reliableQueue.Count
                + _controlQueue.Count(c => c.Kind is ControlWorkKind.DurableServicingWrite or ControlWorkKind.DurableSoftwareUpdateWrite or ControlWorkKind.ClearActivity or ControlWorkKind.ClearTelemetry);
            err = _shutdownLastError ?? _lastFailureSinceLastFlush;
        }

        if (timedOut && string.IsNullOrWhiteSpace(err))
        {
            err = $"SQLite persistence shutdown timed out after {effectiveTimeout.TotalMilliseconds:F0} ms with {unflushedReliable} unflushed reliable/control item(s).";
        }

        bool clean = !timedOut && failedWrites == 0 && unflushedReliable == 0;
        var result = new PersistenceShutdownResult(
            CleanShutdown: clean,
            TimedOut: timedOut,
            FailedWriteCount: failedWrites,
            UnflushedReliableCount: unflushedReliable,
            DroppedTelemetryBatches: DroppedTelemetryBatchCount,
            Error: clean ? null : err);

        lock (_statusSync)
        {
            _lastShutdownResult = result;
            if (!clean && !string.IsNullOrWhiteSpace(err))
            {
                _isHealthy = false;
                _lastError = err;
            }
        }

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ = await ShutdownAsync(DefaultShutdownTimeout).ConfigureAwait(false);
        if (_writerLoopTask.IsCompleted)
        {
            _writerAbortCts.Dispose();
            _workSignal.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _ = ShutdownAsync(DefaultShutdownTimeout).GetAwaiter().GetResult();
        }
        catch
        {
            // Bounded shutdown already captured error status.
        }
        finally
        {
            if (_writerLoopTask.IsCompleted)
            {
                _writerAbortCts.Dispose();
                _workSignal.Dispose();
            }
        }
    }
}
