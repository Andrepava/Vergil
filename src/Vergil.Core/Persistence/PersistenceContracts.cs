namespace Vergil.Core.Persistence;

public enum ActivityCategory
{
    System,
    Monitoring,
    Diagnostics,
    Maintenance,
    Security,
    Persistence
}

public enum ActivitySeverity
{
    Info,
    Warning,
    Critical
}

public enum ActivityResult
{
    Success,
    Denied,
    Failed,
    Warning,
    Info
}

public sealed record ActivityEventRecord(
    long Id,
    DateTimeOffset TimestampUtc,
    ActivityCategory Category,
    ActivitySeverity Severity,
    string EventType,
    string Title,
    string Description,
    ActivityResult Result,
    string? Details = null);

public sealed record ActivityEventCreateRequest(
    ActivityCategory Category,
    ActivitySeverity Severity,
    string EventType,
    string Title,
    string Description,
    ActivityResult Result,
    string? Details = null,
    DateTimeOffset? TimestampUtc = null);

public sealed record ActivityLogQuery(
    string? Keyword = null,
    string? Category = null,
    string? Severity = null,
    string? Range = "24h",
    int Page = 1,
    int PageSize = 25);

public sealed record ActivityLogPageResult(
    IReadOnlyList<ActivityEventRecord> Items,
    int TotalCount,
    int Page,
    int PageSize,
    int TotalPages,
    bool IsStorageAvailable,
    string? StorageError = null);

public sealed record PersistedTelemetrySample(
    DateTimeOffset TimestampUtc,
    string HardwareId,
    string HardwareName,
    string HardwareRole,
    string SensorId,
    string MetricType,
    double Value,
    string Unit,
    string DataSource);

public sealed record StorageStatistics(
    string DatabasePath,
    long DatabaseSizeBytes,
    int SchemaVersion,
    string JournalMode,
    bool IsHealthy,
    string? LastError,
    long TelemetrySampleCount,
    long TelemetryTickCount,
    long ActivityEventCount,
    DateTimeOffset? OldestTelemetryUtc,
    DateTimeOffset? NewestTelemetryUtc,
    DateTimeOffset? OldestActivityUtc,
    DateTimeOffset? NewestActivityUtc,
    int TelemetryRetentionDays,
    int ActivityRetentionDays,
    long DroppedTelemetryBatchCount = 0,
    long DroppedTelemetrySampleCount = 0,
    long FailedWriteCount = 0);

public enum ClearOperationState
{
    RejectedBeforeAdmission,
    Queued,
    CancelledBeforeExecution,
    InProgress,
    Committed,
    Failed,
    OutcomeIndeterminate
}

public sealed record ClearDataResult(
    string Target,
    bool Cleared,
    long DeletedRecords,
    string Message,
    ClearOperationState State = ClearOperationState.Failed);

public sealed record PersistenceFailureNotice(
    DateTimeOffset OccurredAtUtc,
    string OperationTag,
    string Message,
    bool WasQueueRejection,
    bool IsReliableWrite,
    long TotalFailedWriteCount);

public sealed record PersistenceHealthSnapshot(
    bool IsHealthy,
    string? LastError,
    long FailedWriteCount,
    long ReliableFailureCount,
    long DroppedTelemetryBatchCount,
    long DroppedTelemetrySampleCount,
    PersistenceShutdownResult? LastShutdownResult,
    IReadOnlyList<PersistenceFailureNotice> RecentFailures);

public sealed record ActivityExportQueryResult(
    bool Succeeded,
    IReadOnlyList<ActivityEventRecord> Items,
    int TotalMatchingCount,
    int AppliedLimit,
    bool IsTruncated,
    string? Error = null);

public sealed record ActivityExportResult(
    bool Exported,
    bool Canceled,
    string Format,
    string? FilePath,
    int ExportedCount,
    string Message,
    bool Failed = false,
    bool IsTruncated = false,
    int TotalMatchingCount = 0,
    int AppliedLimit = 0,
    string? Error = null);

public sealed class PersistenceOperationException : IOException
{
    public PersistenceOperationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed record PersistenceWriteResult(
    bool Succeeded,
    string? Error = null,
    bool QueueFull = false);

public sealed record PersistenceFlushResult(
    bool Succeeded,
    int FailedWriteCount,
    string? Error = null);

public sealed record PersistenceShutdownResult(
    bool CleanShutdown,
    bool TimedOut,
    int FailedWriteCount,
    int UnflushedReliableCount,
    long DroppedTelemetryBatches,
    string? Error = null);

public interface IActivityEventSink
{
    void RecordEvent(ActivityEventCreateRequest request);

    PersistenceWriteResult TryRecordEvent(ActivityEventCreateRequest request)
    {
        RecordEvent(request);
        return new PersistenceWriteResult(true);
    }
}

public interface IPersistenceStore : IActivityEventSink, IDisposable, IAsyncDisposable
{
    string DatabasePath { get; }
    bool IsHealthy { get; }
    string? LastError { get; }
    long DroppedTelemetryBatchCount { get; }
    long DroppedTelemetrySampleCount { get; }
    long FailedWriteCount { get; }
    PersistenceShutdownResult? LastShutdownResult { get; }

    /// <summary>
    /// Raised whenever a reliable write is rejected at admission, fails asynchronously during persistence,
    /// or a bounded control operation fails (R-011B-03). Subscribers MUST NOT write back into the persistence queue.
    /// </summary>
    event Action<PersistenceFailureNotice>? PersistenceFailureOccurred
    {
        add { }
        remove { }
    }

    PersistenceHealthSnapshot GetHealthSnapshot() => new(
        IsHealthy,
        LastError,
        FailedWriteCount,
        0,
        DroppedTelemetryBatchCount,
        DroppedTelemetrySampleCount,
        LastShutdownResult,
        Array.Empty<PersistenceFailureNotice>());

    void EnqueueTelemetryBatch(DateTimeOffset tickTimestampUtc, IReadOnlyList<PersistedTelemetrySample> samples);
    new PersistenceWriteResult TryRecordEvent(ActivityEventCreateRequest request);
    Task<PersistenceFlushResult> TryFlushAsync(CancellationToken cancellationToken = default);
    Task FlushAsync(CancellationToken cancellationToken = default);
    Task<PersistenceShutdownResult> ShutdownAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    Vergil.Core.Telemetry.TelemetryHistoryResponse QueryPersistedHistory(string range, DateTimeOffset? nowUtc = null);
    IReadOnlyList<Vergil.Core.Telemetry.HistorySamplePoint> LoadRecentHistoryPoints(TimeSpan window, DateTimeOffset? nowUtc = null);

    ActivityLogPageResult QueryActivityEvents(ActivityLogQuery query);
    IReadOnlyList<ActivityEventRecord> QueryActivityEventsForExport(ActivityLogQuery query, int maxRows = 10000);
    ActivityExportQueryResult QueryActivityEventsForExportDetailed(ActivityLogQuery query, int maxRows = 10000, CancellationToken cancellationToken = default);

    void RecordDiagnosticResult(Vergil.Core.Diagnostics.DiagnosticCheckResult result);
    PersistenceWriteResult TryRecordDiagnosticResult(Vergil.Core.Diagnostics.DiagnosticCheckResult result);
    IReadOnlyList<Vergil.Core.Diagnostics.DiagnosticCheckResult> QueryRecentDiagnosticResults(int maxRows = 50);

    void RecordMaintenanceResult(Vergil.Core.Maintenance.MaintenanceExecutionResult result);
    PersistenceWriteResult TryRecordMaintenanceResult(Vergil.Core.Maintenance.MaintenanceExecutionResult result);
    IReadOnlyList<Vergil.Core.Maintenance.MaintenanceExecutionResult> QueryRecentMaintenanceResults(int maxRows = 50);

    void RecordSecurityUpdateResult(Vergil.Core.Security.SecurityOperationResult result);
    PersistenceWriteResult TryRecordSecurityUpdateResult(Vergil.Core.Security.SecurityOperationResult result);
    IReadOnlyList<Vergil.Core.Security.SecurityOperationResult> QueryRecentSecurityUpdateResults(int maxRows = 50);

    Task<PersistenceWriteResult> SaveServicingOperationDurableAsync(
        Vergil.Core.Maintenance.DurableServicingOperationRecord record,
        CancellationToken cancellationToken = default);

    PersistenceWriteResult SaveServicingOperationDurable(
        Vergil.Core.Maintenance.DurableServicingOperationRecord record,
        CancellationToken cancellationToken = default);

    IReadOnlyList<Vergil.Core.Maintenance.DurableServicingOperationRecord> QueryUnresolvedServicingOperations();
    IReadOnlyList<Vergil.Core.Maintenance.DurableServicingOperationRecord> QueryRecentServicingOperations(int maxRows = 50);

    Task<PersistenceWriteResult> SaveSoftwareUpdateOperationDurableAsync(
        Vergil.Core.Security.DurableSoftwareUpdateOperationRecord record,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PersistenceWriteResult(false, "Durable software update persistence is not implemented by this store."));

    PersistenceWriteResult SaveSoftwareUpdateOperationDurable(
        Vergil.Core.Security.DurableSoftwareUpdateOperationRecord record,
        CancellationToken cancellationToken = default) =>
        new(false, "Durable software update persistence is not implemented by this store.");

    IReadOnlyList<Vergil.Core.Security.DurableSoftwareUpdateOperationRecord> QueryUnresolvedSoftwareUpdateOperations() =>
        Array.Empty<Vergil.Core.Security.DurableSoftwareUpdateOperationRecord>();

    IReadOnlyList<Vergil.Core.Security.DurableSoftwareUpdateOperationRecord> QueryRecentSoftwareUpdateOperations(int maxRows = 50) =>
        Array.Empty<Vergil.Core.Security.DurableSoftwareUpdateOperationRecord>();

    IReadOnlyList<Vergil.Core.Security.DurableSoftwareUpdateOperationRecord> QuerySoftwareUpdateOutcomes() =>
        QueryRecentSoftwareUpdateOperations(500);

    long RecordNotification(Vergil.Core.Notifications.AppNotification notification);
    IReadOnlyList<Vergil.Core.Notifications.AppNotification> QueryActiveNotifications(int maxRows = 100);
    void MarkNotificationsRead(long? notificationId = null);
    void DismissNotification(long notificationId);
    void ClearNotifications();

    StorageStatistics GetStorageStatistics();
    ClearDataResult ClearTelemetryHistory();
    ClearDataResult ClearTelemetryHistory(TimeSpan? timeout, CancellationToken cancellationToken = default) => ClearTelemetryHistory();
    // Admission happens before this method returns its task. The writer owns onCommitted,
    // including when the caller's deadline expires during an executing clear.
    Task<ClearDataResult> ClearTelemetryHistoryAsync(TimeSpan? timeout, CancellationToken cancellationToken, Action onCommitted);
    ClearDataResult ClearActivityLog();
    ClearDataResult ClearActivityLog(TimeSpan? timeout, CancellationToken cancellationToken = default) => ClearActivityLog();
    int EnforceRetention(DateTimeOffset? nowUtc = null);
}
