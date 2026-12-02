namespace Vergil.Core.Maintenance;

public enum MaintenanceCategory
{
    Cleanup,
    WindowsMaintenance,
    SystemRepair
}

public enum MaintenanceOperationStatus
{
    NotRun,
    PreviewReady,
    Running,
    Completed,
    PartiallyCompleted,
    Failed,
    Skipped,
    Unavailable,
    Inconclusive,
    /// <summary>
    /// Detached Windows servicing was started outside VERGIL's Job Object, but the IPC worker
    /// disconnected or shut down before completion could be observed. Never reported as Completed.
    /// Durable restart reconciliation depends on Task 011B persistence integration.
    /// </summary>
    PendingReconciliation
}

/// <summary>
/// Lifecycle contract capturing a detached Windows servicing operation whose startup or completion
/// remains unresolved after worker shutdown, disconnect, or indeterminate dispatch
/// (V-15 / R-011A-03; durable storage and cross-restart PID+CreationTime reconciliation in Task 011B).
/// </summary>
public sealed record DetachedServicingReconciliationRecord(
    string OperationId,
    string PrivilegedOperation,
    string? JobId,
    DateTimeOffset StartedAtUtc,
    int? DetachedProcessId,
    string? CaptureFilePath,
    string Reason,
    string? RequestId = null,
    bool StartupIndeterminate = false,
    DateTimeOffset? ProcessCreationTimeUtc = null);

public static class MaintenanceOperationIds
{
    public const string TempFilesCleanup = "cleanup:tempFiles";
    public const string RecycleBinEmpty = "cleanup:recycleBin";
    public const string DismStartComponentCleanup = "servicing:dismStartComponentCleanup";
    public const string DismRestoreHealth = "servicing:dismRestoreHealth";
    public const string SfcScanNow = "servicing:sfcScanNow";

    public static readonly IReadOnlySet<string> AllAllowed = new HashSet<string>(StringComparer.Ordinal)
    {
        TempFilesCleanup,
        RecycleBinEmpty,
        DismStartComponentCleanup,
        DismRestoreHealth,
        SfcScanNow
    };

    public static readonly IReadOnlySet<string> PreviewableOperations = new HashSet<string>(StringComparer.Ordinal)
    {
        TempFilesCleanup,
        RecycleBinEmpty
    };

    public static readonly IReadOnlySet<string> ServicingOperations = new HashSet<string>(StringComparer.Ordinal)
    {
        DismStartComponentCleanup,
        DismRestoreHealth,
        SfcScanNow
    };
}

public sealed record MaintenanceOperationDefinition(
    string OperationId,
    MaintenanceCategory Category,
    string DisplayName,
    string Purpose,
    string Consequences,
    string ExpectedDuration,
    bool RequiresElevation,
    bool IsServicingOperation,
    bool SupportsPreview,
    bool IsIrreversible,
    bool UsesWindowsUpdate,
    bool MayRequireRestart,
    string ExactCommandOrScope);

public sealed record TempFileCandidate(
    string CandidateId,
    string DirectoryLabel,
    string RelativeName,
    string CanonicalPath,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    uint VolumeSerial,
    ulong FileIndex);

public sealed record TempCleanupPreview(
    string PreviewId,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<string> ScannedRoots,
    int EligibleFileCount,
    long EstimatedRecoverableBytes,
    int ExcludedActiveOrRecentCount,
    int ExcludedLockedCount,
    int ExcludedReparseOrHardLinkCount,
    int ExcludedProtectedCount,
    IReadOnlyList<TempFileCandidate> SampleCandidates,
    IReadOnlyList<string> Notes);

public sealed record RecycleBinPreview(
    string PreviewId,
    DateTimeOffset CreatedAtUtc,
    long ItemCount,
    long EstimatedRecoverableBytes,
    bool IsAvailable,
    string? UnavailableReason = null);

public sealed record MaintenanceRecommendation(
    string OperationId,
    string Title,
    string Reason,
    string SourceDiagnosticCheckId,
    DateTimeOffset SourceCompletedAtUtc);

public sealed record MaintenanceExecutionResult(
    long Id,
    string OperationId,
    MaintenanceCategory Category,
    string DisplayName,
    MaintenanceOperationStatus Status,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    long DurationMs,
    bool UsedElevation,
    int? ExitCode,
    int DeletedFileCount,
    long DeletedBytes,
    int SkippedCount,
    int FailedCount,
    bool RestartRecommended,
    string DataSource,
    string Summary,
    IReadOnlyList<string> Details,
    string? RawOutputExcerpt = null);

public sealed record MaintenanceProgress(
    bool IsRunning,
    string? ActiveOperationId,
    string? ActiveOperationName,
    bool IsServicingOperation,
    int? ProgressPercent,
    string? StatusMessage,
    DateTimeOffset? StartedAtUtc);

public sealed record MaintenanceStateSnapshot(
    IReadOnlyList<MaintenanceOperationDefinition> Catalog,
    MaintenanceProgress Progress,
    TempCleanupPreview? LatestTempPreview,
    RecycleBinPreview? LatestRecycleBinPreview,
    IReadOnlyList<MaintenanceRecommendation> Recommendations,
    IReadOnlyDictionary<string, MaintenanceExecutionResult> LatestByOperationId,
    IReadOnlyList<MaintenanceExecutionResult> RecentResults);

public sealed record MaintenancePreviewResponse(
    bool Ok,
    string OperationId,
    string Message,
    TempCleanupPreview? TempPreview = null,
    RecycleBinPreview? RecycleBinPreview = null);

public sealed record MaintenanceExecuteRequest(
    string OperationId,
    bool Confirmed,
    string? PreviewId = null);

public sealed record MaintenanceExecuteResponse(
    bool Started,
    string OperationId,
    string Message);

public static class MaintenanceCatalog
{
    public static readonly IReadOnlyList<MaintenanceOperationDefinition> Definitions =
    [
        new(
            MaintenanceOperationIds.TempFilesCleanup,
            MaintenanceCategory.Cleanup,
            "Temporary Files Cleanup",
            "Safely removes old, unlocked temporary files from allowlisted current-user temporary directories after individual preview and handle-based identity revalidation.",
            "Deletes only individually previewed and validated temporary files under your user Temp directory. Active, recently modified (<15 min), locked, protected, reparse-point, and hard-linked files are automatically excluded. Personal files, Downloads, browser profiles, Windows folders, and Prefetch are never touched.",
            "Seconds (standard user)",
            RequiresElevation: false,
            IsServicingOperation: false,
            SupportsPreview: true,
            IsIrreversible: true,
            UsesWindowsUpdate: false,
            MayRequireRestart: false,
            ExactCommandOrScope: "Standard-user allowlisted %LOCALAPPDATA%\\Temp (handle-validated individual files only)"),

        new(
            MaintenanceOperationIds.RecycleBinEmpty,
            MaintenanceCategory.Cleanup,
            "Empty Recycle Bin",
            "Permanently empties deleted items from the current user's Windows Recycle Bin via documented Windows Shell APIs.",
            "IRREVERSIBLE: All items currently in your Recycle Bin will be permanently deleted and cannot be restored through Windows.",
            "Seconds (standard user)",
            RequiresElevation: false,
            IsServicingOperation: false,
            SupportsPreview: true,
            IsIrreversible: true,
            UsesWindowsUpdate: false,
            MayRequireRestart: false,
            ExactCommandOrScope: "Windows Shell API (SHQueryRecycleBinW / SHEmptyRecycleBinW, current user)"),

        new(
            MaintenanceOperationIds.DismStartComponentCleanup,
            MaintenanceCategory.WindowsMaintenance,
            "Component Store Cleanup (DISM /StartComponentCleanup)",
            "Removes superseded Windows update component versions from the WinSxS component store to reclaim disk space safely.",
            "Removes older superseded component versions while keeping service packs and uninstall metadata intact (/ResetBase is strictly prohibited). Once started, this Windows servicing operation cannot be forcibly cancelled and will finish safely even if VERGIL closes.",
            "2 to 10 minutes (elevated servicing)",
            RequiresElevation: true,
            IsServicingOperation: true,
            SupportsPreview: false,
            IsIrreversible: false,
            UsesWindowsUpdate: false,
            MayRequireRestart: false,
            ExactCommandOrScope: "System32\\dism.exe /Online /Cleanup-Image /StartComponentCleanup"),

        new(
            MaintenanceOperationIds.DismRestoreHealth,
            MaintenanceCategory.SystemRepair,
            "Windows Image Repair (DISM /RestoreHealth)",
            "Scans the Windows component store for corruption and repairs damaged image files using healthy source files.",
            "May connect to Windows Update to download healthy replacement system files (network usage). Once started, this Windows servicing operation cannot be forcibly cancelled and continues safely even if VERGIL closes. A manual restart may be needed afterward (VERGIL never restarts automatically).",
            "5 to 20 minutes (elevated servicing)",
            RequiresElevation: true,
            IsServicingOperation: true,
            SupportsPreview: false,
            IsIrreversible: false,
            UsesWindowsUpdate: true,
            MayRequireRestart: true,
            ExactCommandOrScope: "System32\\dism.exe /Online /Cleanup-Image /RestoreHealth"),

        new(
            MaintenanceOperationIds.SfcScanNow,
            MaintenanceCategory.SystemRepair,
            "System File Repair (SFC /scannow)",
            "Verifies integrity of all protected Windows system files and replaces corrupted files from the cached component store.",
            "Replaces corrupted protected Windows system files from the local WinSxS cache (run DISM /RestoreHealth first if component store corruption was detected). Once started, cannot be forcibly cancelled and completes safely even if VERGIL closes. A manual restart may be required to finalize repairs.",
            "3 to 10 minutes (elevated servicing)",
            RequiresElevation: true,
            IsServicingOperation: true,
            SupportsPreview: false,
            IsIrreversible: false,
            UsesWindowsUpdate: false,
            MayRequireRestart: true,
            ExactCommandOrScope: "System32\\sfc.exe /scannow")
    ];

    public static MaintenanceOperationDefinition? Find(string operationId) =>
        Definitions.FirstOrDefault(d => d.OperationId.Equals(operationId, StringComparison.Ordinal));
}

public interface IMaintenanceService : IDisposable
{
    MaintenanceStateSnapshot GetStateSnapshot();
    MaintenancePreviewResponse GeneratePreview(string operationId);
    MaintenanceExecuteResponse ExecuteOperation(MaintenanceExecuteRequest request);
}
