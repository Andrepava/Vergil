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
    Cancelled,
    Skipped,
    Unavailable,
    Inconclusive,
    /// <summary>
    /// Detached Windows servicing was started outside VERGIL's Job Object, or its startup/completion
    /// could not be verified after worker shutdown, disconnect, or restart. Never reported as Completed.
    /// </summary>
    PendingReconciliation,

    /// <summary>
    /// Operation was confirmed not to have started (for example, application restarted before dispatch
    /// began, UAC was declined, or worker returned an authenticated correlated NotDispatched disposition).
    /// </summary>
    ConfirmedNotStarted,

    /// <summary>
    /// VERGIL withheld direct destructive execution and transferred control to an allowlisted native
    /// Windows interface (for example, Windows Recycle Bin). No items were deleted by VERGIL itself.
    /// </summary>
    DelegatedToNativeInterface
}

/// <summary>
/// Explicit durable lifecycle state machine for Windows servicing operations (V-15).
/// </summary>
public enum ServicingReconciliationState
{
    /// <summary>Intent durably persisted in SQLite strictly before dispatch began.</summary>
    IntentPersisted,

    /// <summary>Dispatch boundary entered; transmission to elevated worker may be in flight.</summary>
    Dispatching,

    /// <summary>Transmission was attempted but no authenticated correlated startup confirmation or rejection arrived.</summary>
    DispatchedUncertain,

    /// <summary>Worker accepted the job and returned JobId, but detached process identity is not yet recorded.</summary>
    AcceptedPendingLaunch,

    /// <summary>Detached servicing process is confirmed actively running (matching PID + creation time + image).</summary>
    RunningDetached,

    /// <summary>Execution cannot be excluded and trustworthy terminal evidence has not been recovered.</summary>
    PendingReconciliation,

    /// <summary>Resolved with trustworthy terminal evidence establishing successful completion.</summary>
    Completed,

    /// <summary>Resolved with trustworthy terminal evidence establishing failure.</summary>
    Failed,

    /// <summary>Resolved with trustworthy terminal evidence whose servicing output was inconclusive.</summary>
    Inconclusive,

    /// <summary>Confirmed never dispatched or rejected strictly before execution.</summary>
    ConfirmedNotStarted
}

public static class ServicingReconciliationStateExtensions
{
    public static bool IsUnresolved(this ServicingReconciliationState state) => state is
        ServicingReconciliationState.IntentPersisted
        or ServicingReconciliationState.Dispatching
        or ServicingReconciliationState.DispatchedUncertain
        or ServicingReconciliationState.AcceptedPendingLaunch
        or ServicingReconciliationState.RunningDetached
        or ServicingReconciliationState.PendingReconciliation;
}

/// <summary>
/// Durable SQLite record for Windows servicing operation intent, execution identity, and restart reconciliation (V-15).
/// Unknown fields remain null rather than being fabricated.
/// </summary>
public sealed record DurableServicingOperationRecord(
    string OperationInstanceId,
    string RequestId,
    string OperationId,
    string PrivilegedOperation,
    string DisplayName,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? DispatchedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? JobId,
    int? ProcessId,
    long? ProcessCreationTime100ns,
    DateTimeOffset? ProcessCreationTimeUtc,
    string? ExpectedExecutableName,
    string? CaptureFileReference,
    uint? CaptureFileVolumeSerial,
    ulong? CaptureFileIndex,
    ServicingReconciliationState ReconciliationState,
    bool IsResolved,
    MaintenanceOperationStatus? TerminalStatus,
    int? ExitCode,
    string? TerminalEvidence,
    string? Reason);

/// <summary>
/// Lifecycle contract capturing a detached Windows servicing operation whose startup or completion
/// remains active or unresolved after worker shutdown, disconnect, indeterminate dispatch, or restart (V-15).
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
    DateTimeOffset? ProcessCreationTimeUtc = null,
    string? OperationInstanceId = null,
    long? ProcessCreationTime100ns = null,
    ServicingReconciliationState ReconciliationState = ServicingReconciliationState.PendingReconciliation);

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
    string ExactCommandOrScope,
    bool DelegatesToNativeInterface = false,
    bool DirectExecutionWithheld = false,
    string? NativeToolTarget = null);

public sealed record TempFileCandidate(
    string CandidateId,
    string DirectoryLabel,
    string RelativeName,
    string CanonicalPath,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    uint VolumeSerial,
    ulong FileIndex,
    string EligibilityClass = "VerifiedTemporaryArtifact",
    bool DefaultSelected = false);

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
    IReadOnlyList<string> Notes,
    int ExcludedUnclassifiedOrPersonalCount = 0,
    bool IsTruncated = false,
    int PreviewCandidateLimit = 500,
    int OmittedEligibleCount = 0,
    bool DirectDeletionWithheld = false,
    int ObservedFileCount = 0,
    long ObservedTotalBytes = 0);

public sealed record RecycleBinPreview(
    string PreviewId,
    DateTimeOffset CreatedAtUtc,
    long ItemCount,
    long EstimatedRecoverableBytes,
    bool IsAvailable,
    string? UnavailableReason = null,
    bool IsSnapshotEstimate = true,
    bool DirectPurgeWithheld = false,
    string? SnapshotDisclaimer = null);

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
    string? RawOutputExcerpt = null,
    ServicingReconciliationState? ReconciliationState = null,
    bool DeletionMetricsAvailable = true);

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
    IReadOnlyList<MaintenanceExecutionResult> RecentResults,
    IReadOnlyList<DetachedServicingReconciliationRecord>? UnresolvedServicingOperations = null);

public sealed record MaintenancePreviewResponse(
    bool Ok,
    string OperationId,
    string Message,
    TempCleanupPreview? TempPreview = null,
    RecycleBinPreview? RecycleBinPreview = null);

public sealed record MaintenanceExecuteRequest(
    string OperationId,
    bool Confirmed,
    string? PreviewId = null,
    IReadOnlyList<string>? SelectedCandidateIds = null);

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
            "Discovers candidate temporary artifacts in verified %LOCALAPPDATA%\\Temp for explicit user inspection and selection, then permanently removes only the selected files after handle-bound revalidation.",
            "IRREVERSIBLE DELETION: Temporary locations may contain useful user data; contextual indicators (temporary attributes, recognized cache folders, diagnostic log patterns, and content checks) do not prove a file has no personal value. Review and explicitly select only the candidates you want deleted (max 500 per preview). Protected document, media, archive, executable, and recovery formats, plus recent (<15 min), locked, reparse-point, and hard-linked files are automatically excluded.",
            "Seconds (standard user)",
            RequiresElevation: false,
            IsServicingOperation: false,
            SupportsPreview: true,
            IsIrreversible: true,
            UsesWindowsUpdate: false,
            MayRequireRestart: false,
            ExactCommandOrScope: "Verified %LOCALAPPDATA%\\Temp only (explicitly user-selected preview candidates, handle-validated individual files, max 500 per preview)",
            DelegatesToNativeInterface: false,
            DirectExecutionWithheld: false,
            NativeToolTarget: Vergil.Core.Messaging.NativeWindowsToolTargets.StorageSettings),

        new(
            MaintenanceOperationIds.RecycleBinEmpty,
            MaintenanceCategory.Cleanup,
            "Empty Windows Recycle Bin",
            "Displays an informational point-in-time Recycle Bin estimate and permanently empties the current user's live Windows Recycle Bin through the native Windows Shell API with fresh native confirmation.",
            "IRREVERSIBLE LIVE OPERATION: Permanently empties the current live Recycle Bin for your user account. Preview counts and byte totals are informational estimates only — contents may have changed since preview generation, and items added after the preview will also be permanently removed. A fresh native Windows Shell confirmation dialog is always required before deletion begins, and exact deleted counts/freed bytes are not reported by Windows Shell.",
            "Seconds (standard user · native Windows confirmation)",
            RequiresElevation: false,
            IsServicingOperation: false,
            SupportsPreview: true,
            IsIrreversible: true,
            UsesWindowsUpdate: false,
            MayRequireRestart: false,
            ExactCommandOrScope: "Live current-user Windows Recycle Bin via standard-user Shell32 SHEmptyRecycleBinW with native Windows confirmation enabled (SHERB_NOCONFIRMATION never used); optional native Recycle Bin inspection via explorer.exe shell:RecycleBinFolder",
            DelegatesToNativeInterface: false,
            DirectExecutionWithheld: false,
            NativeToolTarget: Vergil.Core.Messaging.NativeWindowsToolTargets.RecycleBin),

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

public sealed record MaintenanceReconcileResponse(
    bool Attempted,
    int RemainingUnresolvedCount,
    int ResolvedCount,
    string Message);

public interface IMaintenanceService : IDisposable
{
    MaintenanceStateSnapshot GetStateSnapshot();
    MaintenancePreviewResponse GeneratePreview(string operationId);
    MaintenanceExecuteResponse ExecuteOperation(MaintenanceExecuteRequest request);

    /// <summary>
    /// Explicitly reconciles unresolved servicing operations (including optional read-only elevated
    /// protected evidence lookup when <paramref name="allowInteractiveElevation"/> is true).
    /// Never triggers servicing mutations, retries, or forced termination (R-011B-01).
    /// </summary>
    MaintenanceReconcileResponse ReconcileServicingOperations(bool allowInteractiveElevation = true) =>
        new(false, 0, 0, "Servicing reconciliation is not supported by this maintenance service.");
}
