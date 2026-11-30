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
    int ActivityRetentionDays);

public sealed record ClearDataResult(
    string Target,
    bool Cleared,
    long DeletedRecords,
    string Message);

public sealed record ActivityExportResult(
    bool Exported,
    bool Canceled,
    string Format,
    string? FilePath,
    int ExportedCount,
    string Message);

public interface IActivityEventSink
{
    void RecordEvent(ActivityEventCreateRequest request);
}

public interface IPersistenceStore : IActivityEventSink, IDisposable, IAsyncDisposable
{
    string DatabasePath { get; }
    bool IsHealthy { get; }
    string? LastError { get; }

    void EnqueueTelemetryBatch(DateTimeOffset tickTimestampUtc, IReadOnlyList<PersistedTelemetrySample> samples);
    Task FlushAsync(CancellationToken cancellationToken = default);

    Vergil.Core.Telemetry.TelemetryHistoryResponse QueryPersistedHistory(string range, DateTimeOffset? nowUtc = null);
    IReadOnlyList<Vergil.Core.Telemetry.HistorySamplePoint> LoadRecentHistoryPoints(TimeSpan window, DateTimeOffset? nowUtc = null);

    ActivityLogPageResult QueryActivityEvents(ActivityLogQuery query);
    IReadOnlyList<ActivityEventRecord> QueryActivityEventsForExport(ActivityLogQuery query, int maxRows = 10000);

    void RecordDiagnosticResult(Vergil.Core.Diagnostics.DiagnosticCheckResult result);
    IReadOnlyList<Vergil.Core.Diagnostics.DiagnosticCheckResult> QueryRecentDiagnosticResults(int maxRows = 50);

    void RecordMaintenanceResult(Vergil.Core.Maintenance.MaintenanceExecutionResult result);
    IReadOnlyList<Vergil.Core.Maintenance.MaintenanceExecutionResult> QueryRecentMaintenanceResults(int maxRows = 50);

    void RecordSecurityUpdateResult(Vergil.Core.Security.SecurityOperationResult result);
    IReadOnlyList<Vergil.Core.Security.SecurityOperationResult> QueryRecentSecurityUpdateResults(int maxRows = 50);

    long RecordNotification(Vergil.Core.Notifications.AppNotification notification);
    IReadOnlyList<Vergil.Core.Notifications.AppNotification> QueryActiveNotifications(int maxRows = 100);
    void MarkNotificationsRead(long? notificationId = null);
    void DismissNotification(long notificationId);
    void ClearNotifications();

    StorageStatistics GetStorageStatistics();
    ClearDataResult ClearTelemetryHistory();
    ClearDataResult ClearActivityLog();
    int EnforceRetention(DateTimeOffset? nowUtc = null);
}
